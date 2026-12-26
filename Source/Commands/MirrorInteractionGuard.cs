using System.Reflection;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

public enum MirrorAccessKind : byte
{
    Allowed = 0,
    ViewOnly = 1,
    Disabled = 2
}

public readonly record struct MirrorInteractionDecision(
    MirrorAccessKind Access,
    DefDegradationReason Reason,
    string LocalizedReason)
{
    public static MirrorInteractionDecision Allowed { get; } = new(MirrorAccessKind.Allowed, DefDegradationReason.None, string.Empty);
    public bool CanMutate => Access == MirrorAccessKind.Allowed;
}

/// <summary>
/// Unified client-side pre-execution interaction filter and Host-side authoritative re-validator (Task 4: T4-03).
/// Ensures Gizmos, hotkeys, right-click float menus, mixed selections, windows, designators, ordered jobs,
/// trades, universal relays, and delayed remote prompts obey identical compatibility rules with zero world side effects.
/// </summary>
public static class MirrorInteractionGuard
{
    private static readonly FieldInfo? DialogBillConfigBillField =
        typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static readonly object ToastGate = new();
    private static string _lastToastText = string.Empty;
    private static long _lastToastMs = long.MinValue;
    private static bool _windowGuardRegistered;

    internal static Action<string>? ToastSinkOverrideForTest { get; set; }

    /// <summary>
    /// Non-mutating read-only wrapper for standard <see cref="Command"/>s on degraded selections.
    /// Never modifies the underlying shared <see cref="Command"/> or <see cref="Designator"/> instance.
    /// </summary>
    internal sealed class ReadOnlyCommandProxy : Command
    {
        public Command Original { get; }

        public ReadOnlyCommandProxy(Command source, string reason)
        {
            Original = source;
            defaultLabel = source.Label;
            defaultDesc = source.Desc;
            icon = source.icon;
            iconProportions = source.iconProportions;
            iconTexCoords = source.iconTexCoords;
            iconDrawScale = source.iconDrawScale;
            iconAngle = source.iconAngle;
            defaultIconColor = source.IconDrawColor;
            Order = source.Order;
            groupKey = 0;
            groupable = false;
            hotKey = null;
            disabled = true;
            disabledReason = reason;
        }

        public override void ProcessInput(Event ev)
        {
            if (!string.IsNullOrEmpty(disabledReason))
                NotifyBlockedOnce(disabledReason);
        }
    }

    /// <summary>
    /// Replaces custom non-core <see cref="Gizmo"/> subclasses that override <c>GizmoOnGUI</c> directly
    /// (which may mutate state during draw) with a safe read-only info card.
    /// </summary>
    internal sealed class ReadOnlyCustomGizmoCard : Gizmo
    {
        private readonly string _title;
        private readonly string _reason;

        public ReadOnlyCustomGizmoCard(Gizmo source, string title, string reason)
        {
            Order = source.Order;
            _title = string.IsNullOrWhiteSpace(title) ? "RimCoop_CompatValueUnavailable".Translate().ToString() : title;
            _reason = reason;
        }

        public override float GetWidth(float maxWidth) => Mathf.Min(75f, maxWidth);

        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
        {
            var rect = new Rect(topLeft.x, topLeft.y, GetWidth(maxWidth), Height);
            Widgets.DrawWindowBackground(rect);
            Widgets.DrawBoxSolidWithOutline(
                rect.ContractedBy(2f),
                new Color(0.14f, 0.15f, 0.18f, 0.75f),
                new Color(0.55f, 0.50f, 0.32f, 0.75f),
                1);

            var prevFont = Text.Font;
            var prevAnchor = Text.Anchor;
            var prevColor = GUI.color;
            try
            {
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = new Color(0.75f, 0.75f, 0.78f, 0.95f);
                Widgets.Label(rect.ContractedBy(4f), _title);
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
            }

            TooltipHandler.TipRegion(rect, $"{_title}\n{_reason}");
            if (Widgets.ButtonInvisible(rect))
            {
                NotifyBlockedOnce(_reason);
                return new GizmoResult(GizmoState.Clear);
            }
            return new GizmoResult(GizmoState.Clear);
        }
    }

    public static void EnsureWindowHookRegistered()
    {
        if (_windowGuardRegistered) return;
        _windowGuardRegistered = true;
        WindowLifecycleHub.RegisterAddPrefix("MirrorInteractionGuard.WindowOpen", ShouldAllowWindowOpen);
    }

    public static void ResetClientState()
    {
        lock (ToastGate)
        {
            _lastToastText = string.Empty;
            _lastToastMs = long.MinValue;
        }
    }

    public static void NotifyBlockedOnce(string? localizedReason)
    {
        if (string.IsNullOrWhiteSpace(localizedReason)) return;
        long now = Environment.TickCount64;
        lock (ToastGate)
        {
            if (string.Equals(_lastToastText, localizedReason, StringComparison.Ordinal) &&
                now - _lastToastMs < 1200)
            {
                return;
            }
            _lastToastText = localizedReason;
            _lastToastMs = now;
        }

        if (ToastSinkOverrideForTest != null)
        {
            ToastSinkOverrideForTest(localizedReason);
            return;
        }

        if (UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing && LanguageDatabase.activeLanguage != null)
        {
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message(localizedReason, MessageTypeDefOf.RejectInput, historical: false));
        }
    }

    // ==================== Client Target & Selection Evaluation ====================

    public static MirrorInteractionDecision EvaluateClientEntity(Thing? thing)
    {
        if (thing?.def == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return MirrorInteractionDecision.Allowed;

        if (MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog)
        {
            return new MirrorInteractionDecision(
                MirrorAccessKind.ViewOnly,
                DefDegradationReason.CatalogPending,
                "RimCoop_CompatCatalogPending".Translate());
        }

        if (MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(thing.def, out var defInfo))
        {
            return new MirrorInteractionDecision(
                MirrorAccessKind.ViewOnly,
                defInfo.Reason,
                FormatActionDisabledReason(defInfo.Reason, defInfo.SourcePackageName));
        }

        int mapId = thing.MapHeld?.uniqueID ?? -1;
        var mode = MirrorCompatibilityRegistry.GetClientEntityDisplayMode(mapId, thing.thingIDNumber, thing.def.defName);
        if (mode != MirrorDisplayMode.FullNative)
        {
            var reason = mode == MirrorDisplayMode.PendingCatalog
                ? DefDegradationReason.CatalogPending
                : DefDegradationReason.MissingPackage;
            return new MirrorInteractionDecision(
                MirrorAccessKind.ViewOnly,
                reason,
                FormatActionDisabledReason(reason, null));
        }

        if (thing.Stuff != null && MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(thing.Stuff, out var stuffInfo))
        {
            return new MirrorInteractionDecision(
                MirrorAccessKind.ViewOnly,
                stuffInfo.Reason,
                FormatActionDisabledReason(stuffInfo.Reason, stuffInfo.SourcePackageName));
        }

        return MirrorInteractionDecision.Allowed;
    }

    public static MirrorInteractionDecision EvaluateClientWorldObject(WorldObject? worldObject)
    {
        if (worldObject?.def == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return MirrorInteractionDecision.Allowed;

        if (MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(worldObject.def, out var info))
        {
            return new MirrorInteractionDecision(
                MirrorAccessKind.ViewOnly,
                info.Reason,
                FormatActionDisabledReason(info.Reason, info.SourcePackageName));
        }
        return MirrorInteractionDecision.Allowed;
    }

    public static string SafeTranslateFormat(string key, string fallbackFormat, params object[] args)
    {
        if (args == null || args.Length == 0)
            return LanguageDatabase.activeLanguage == null ? fallbackFormat : key.Translate().ToString();

        if (LanguageDatabase.activeLanguage == null)
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, fallbackFormat, args);

        var named = new NamedArgument[args.Length];
        for (int i = 0; i < args.Length; i++)
            named[i] = new NamedArgument(args[i], null);
        return key.Translate(named).ToString();
    }

    public static string FormatActionDisabledReason(DefDegradationReason reason, string? packageName)
    {
        bool hasPkg = !string.IsNullOrWhiteSpace(packageName);
        return reason switch
        {
            DefDegradationReason.CatalogPending => SafeTranslateFormat("RimCoop_CompatCatalogPending", "Waiting for mod compatibility catalog"),
            DefDegradationReason.VersionMismatch => SafeTranslateFormat("RimCoop_CompatActionDisabledVersionDiff", "Action disabled: mod version differs ({0})", hasPkg ? packageName! : "Mod"),
            _ => hasPkg
                ? SafeTranslateFormat("RimCoop_CompatActionDisabledMissingMod", "Action disabled: missing mod ({0})", packageName!)
                : SafeTranslateFormat("RimCoop_CompatActionDisabledMissingModGeneric", "Action disabled: missing required mod")
        };
    }

    // ==================== Client Gizmo Grid Pre-Draw Filtering (T4-03 Bullet 1) ====================

    public static void FilterClientGizmoGridBeforeDraw(ref IEnumerable<Gizmo>? gizmos)
    {
        if (gizmos == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return;

        MirrorInteractionDecision worstDecision = MirrorInteractionDecision.Allowed;
        int validSelected = 0;
        int degradedSelected = 0;

        if (WorldRendererUtility.WorldSelected)
        {
            var worldSel = Find.WorldSelector?.SelectedObjects;
            if (worldSel == null || worldSel.Count == 0) return;
            for (int i = 0; i < worldSel.Count; i++)
            {
                var dec = EvaluateClientWorldObject(worldSel[i]);
                if (!dec.CanMutate)
                {
                    degradedSelected++;
                    worstDecision = dec;
                }
                else
                {
                    validSelected++;
                }
            }
        }
        else
        {
            var mapSel = Find.Selector?.SelectedObjectsListForReading;
            if (mapSel == null || mapSel.Count == 0) return;
            for (int i = 0; i < mapSel.Count; i++)
            {
                if (mapSel[i] is Thing t)
                {
                    var dec = EvaluateClientEntity(t);
                    if (!dec.CanMutate)
                    {
                        degradedSelected++;
                        worstDecision = dec;
                    }
                    else
                    {
                        validSelected++;
                    }
                }
                else
                {
                    validSelected++;
                }
            }
        }

        if (degradedSelected == 0)
            return;

        bool isMixed = validSelected > 0;
        string blockReason = isMixed
            ? "RimCoop_CompatActionDisabledMixedSelection".Translate().ToString()
            : worstDecision.LocalizedReason;

        var sourceList = gizmos as IList<Gizmo> ?? gizmos.ToList();
        var filtered = new List<Gizmo>(sourceList.Count);
        for (int i = 0; i < sourceList.Count; i++)
        {
            var g = sourceList[i];
            if (g == null) continue;
            if (g is ReadOnlyCommandProxy or ReadOnlyCustomGizmoCard)
            {
                filtered.Add(g);
                continue;
            }

            if (g is Designator des && UniversalIntentPatches.IsClientLocalReadOnlyDesignator(des))
            {
                filtered.Add(g);
                continue;
            }

            if (HasCustomNonCoreGizmoOnGui(g))
            {
                string title = (g as Command)?.Label ?? g.GetType().Name;
                filtered.Add(new ReadOnlyCustomGizmoCard(g, title, blockReason));
                continue;
            }

            if (g is Command cmd)
            {
                // Mixed selection: standard core/splittable commands remain clickable and will filter out
                // read-only targets with an explicit skip message in TryFilterClientCommandTargets;
                // non-splittable custom mod commands are disabled cleanly across mixed selection.
                if (isMixed && CanSafelySplitMixedSelectionCommand(cmd))
                {
                    filtered.Add(cmd);
                    continue;
                }
                filtered.Add(new ReadOnlyCommandProxy(cmd, blockReason));
                continue;
            }

            filtered.Add(new ReadOnlyCustomGizmoCard(g, g.GetType().Name, blockReason));
        }

        gizmos = filtered;
    }

    private static bool HasCustomNonCoreGizmoOnGui(Gizmo g)
    {
        var type = g.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type))
            return false;
        var m = type.GetMethod(nameof(Gizmo.GizmoOnGUI), BindingFlags.Instance | BindingFlags.Public);
        return m != null && ThingScribeSerializer.IsNonCoreModType(m.DeclaringType ?? type);
    }

    private static bool CanSafelySplitMixedSelectionCommand(Command cmd)
    {
        if (cmd is Designator) return false;
        if (UniversalGizmoInteractionObserver.IsStatefulModCommand(cmd)) return false;
        return !ThingScribeSerializer.IsNonCoreModType(cmd.GetType());
    }

    // ==================== Client Input Gates (Command, FloatMenu, Designator, Window, Job) ====================

    public static bool TryFilterOrBlockClientCommand(
        Command? cmd,
        Map? map,
        int[] selectedIds,
        out int[] effectiveIds)
    {
        effectiveIds = selectedIds;
        if (cmd == null) return false;
        if (cmd is ReadOnlyCommandProxy proxy)
        {
            NotifyBlockedOnce(proxy.disabledReason);
            return false;
        }
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        if (WorldRendererUtility.WorldSelected)
        {
            var worldSel = Find.WorldSelector?.SelectedObjects;
            if (worldSel == null || worldSel.Count == 0) return true;
            var validWorldIds = new List<int>(worldSel.Count);
            int skippedWorld = 0;
            string firstReason = string.Empty;
            for (int i = 0; i < worldSel.Count; i++)
            {
                var wo = worldSel[i];
                if (wo == null) continue;
                var dec = EvaluateClientWorldObject(wo);
                if (!dec.CanMutate)
                {
                    skippedWorld++;
                    if (firstReason.Length == 0) firstReason = dec.LocalizedReason;
                }
                else
                {
                    validWorldIds.Add(wo.ID);
                }
            }
            if (skippedWorld == 0) return true;
            if (validWorldIds.Count == 0 || !CanSafelySplitMixedSelectionCommand(cmd))
            {
                NotifyBlockedOnce(validWorldIds.Count == 0 ? firstReason : "RimCoop_CompatActionDisabledMixedSelection".Translate());
                return false;
            }
            effectiveIds = validWorldIds.ToArray();
            NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatMixedSelectionSkipped", "Skipped {0} read-only object(s)", skippedWorld));
            return true;
        }

        if (map == null || selectedIds == null || selectedIds.Length == 0)
            return true;

        var valid = new List<int>(selectedIds.Length);
        int skipped = 0;
        string reason = string.Empty;
        for (int i = 0; i < selectedIds.Length; i++)
        {
            var thing = EntityLookup.FindThingOnMap(map, selectedIds[i]);
            if (thing == null) continue;
            var dec = EvaluateClientEntity(thing);
            if (!dec.CanMutate)
            {
                skipped++;
                if (reason.Length == 0) reason = dec.LocalizedReason;
            }
            else
            {
                valid.Add(selectedIds[i]);
            }
        }

        if (skipped == 0)
            return true;

        if (valid.Count == 0 || !CanSafelySplitMixedSelectionCommand(cmd))
        {
            NotifyBlockedOnce(valid.Count == 0 ? reason : "RimCoop_CompatActionDisabledMixedSelection".Translate());
            return false;
        }

        effectiveIds = valid.ToArray();
        NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatMixedSelectionSkipped", "Skipped {0} read-only object(s)", skipped));
        return true;
    }

    public static bool CanPeerTargetOnHost(int peerId, int mapId, int cellX, int cellZ, int targetThingId, bool checkBlockingCellEntities = true)
    {
        if (peerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;
        if (mapId < 0)
            return true;

        var map = EntityLookup.FindMap(mapId);
        if (map == null)
            return false;

        if (targetThingId >= 0)
        {
            var targetThing = EntityLookup.FindThingOnMap(map, targetThingId);
            if (targetThing != null && !CanPeerMutateEntityOnHost(peerId, targetThing))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                return false;
            }
        }

        var cell = new IntVec3(cellX, 0, cellZ);
        if (cell.InBounds(map) && !CanPeerTargetCellOnHost(peerId, map, cell, checkBlockingCellEntities))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        return true;
    }

    public static bool CanPeerExecuteColonyOrderOnHost(int peerId, Map map, Gameplay.ColonyOrder order)
    {
        if (peerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;

        var cell = new IntVec3(order.X, 0, order.Z);
        if (!CanPeerTargetCellOnHost(peerId, map, cell, checkBlockingEntities: true))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (order is Gameplay.ColonyOrder.MovePawn move)
        {
            var pawn = EntityLookup.FindThingOnMap(map, move.PawnId);
            if (pawn != null && !CanPeerMutateEntityOnHost(peerId, pawn))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                return false;
            }
        }
        else if (order is Gameplay.ColonyOrder.CancelWall cancel)
        {
            var target = EntityLookup.FindThingOnMap(map, cancel.BlueprintId);
            if (target != null && !CanPeerMutateEntityOnHost(peerId, target))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                return false;
            }
        }

        return true;
    }

    public static bool CanPeerExecuteDesignatorOnHost(int peerId, Map map, Designator designator, in DesignatorInvokePayload p)
    {
        if (peerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;

        if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, designator.GetType()) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (designator is Designator_Place place && place.PlacingDef is Def placeDef &&
            MirrorPartialStateGuard.ClassifyDefOnHost(peerId, placeDef) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (!string.IsNullOrEmpty(p.StuffDefName))
        {
            var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(p.StuffDefName);
            if (stuff != null && MirrorPartialStateGuard.ClassifyDefOnHost(peerId, stuff) != DefDegradationReason.None)
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                return false;
            }
        }

        if (p.TargetThingId >= 0)
        {
            var target = EntityLookup.FindThingOnMap(map, p.TargetThingId);
            if (target != null && !CanPeerMutateEntityOnHost(peerId, target))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                return false;
            }
        }

        return true;
    }

    public static bool TryFilterOrBlockClientSelectionIds(
        int mapId,
        int[]? selectedIds,
        bool allowSplit,
        out int[] effectiveIds)
    {
        effectiveIds = selectedIds ?? Array.Empty<int>();
        if (effectiveIds.Length == 0 || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        if (mapId < 0)
        {
            var allWo = Find.WorldObjects?.AllWorldObjects;
            if (allWo == null) return true;
            var validWo = new List<int>(effectiveIds.Length);
            int skippedWo = 0;
            string reasonWo = string.Empty;
            for (int i = 0; i < effectiveIds.Length; i++)
            {
                int id = effectiveIds[i];
                WorldObject? wo = null;
                for (int j = 0; j < allWo.Count; j++)
                {
                    if (allWo[j] != null && allWo[j].ID == id) { wo = allWo[j]; break; }
                }
                var dec = EvaluateClientWorldObject(wo);
                if (!dec.CanMutate)
                {
                    skippedWo++;
                    if (reasonWo.Length == 0) reasonWo = dec.LocalizedReason;
                }
                else
                {
                    validWo.Add(id);
                }
            }
            if (skippedWo == 0) return true;
            if (validWo.Count == 0 || !allowSplit)
            {
                NotifyBlockedOnce(validWo.Count == 0 ? reasonWo : "RimCoop_CompatActionDisabledMixedSelection".Translate());
                return false;
            }
            effectiveIds = validWo.ToArray();
            NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatMixedSelectionSkipped", "Skipped {0} read-only object(s)", skippedWo));
            return true;
        }

        var map = EntityLookup.FindMap(mapId);
        if (map == null) return true;
        var valid = new List<int>(effectiveIds.Length);
        int skipped = 0;
        string firstReason = string.Empty;
        for (int i = 0; i < effectiveIds.Length; i++)
        {
            var t = EntityLookup.FindThingOnMap(map, effectiveIds[i]);
            var dec = EvaluateClientEntity(t);
            if (!dec.CanMutate)
            {
                skipped++;
                if (firstReason.Length == 0) firstReason = dec.LocalizedReason;
            }
            else
            {
                valid.Add(effectiveIds[i]);
            }
        }
        if (skipped == 0) return true;
        if (valid.Count == 0 || !allowSplit)
        {
            NotifyBlockedOnce(valid.Count == 0 ? firstReason : "RimCoop_CompatActionDisabledMixedSelection".Translate());
            return false;
        }
        effectiveIds = valid.ToArray();
        NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatMixedSelectionSkipped", "Skipped {0} read-only object(s)", skipped));
        return true;
    }

    public static bool TryFilterOrBlockClientFloatMenu(
        int mapId,
        int[]? pawnIds,
        int targetThingId,
        int cellX,
        int cellZ,
        out int[] effectivePawnIds)
    {
        effectivePawnIds = pawnIds ?? Array.Empty<int>();
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        if (mapId < 0)
        {
            if (targetThingId >= 0)
            {
                var targetWo = EntityLookup.FindUniqueWorldObject(targetThingId);
                var targetWoDec = EvaluateClientWorldObject(targetWo);
                if (!targetWoDec.CanMutate)
                {
                    NotifyBlockedOnce(targetWoDec.LocalizedReason);
                    return false;
                }
            }
            if (effectivePawnIds.Length == 0)
                return true;

            var validWorldActors = new List<int>(effectivePawnIds.Length);
            int skippedWorldActors = 0;
            string firstWorldReason = string.Empty;
            for (int i = 0; i < effectivePawnIds.Length; i++)
            {
                var actorWo = EntityLookup.FindUniqueWorldObject(effectivePawnIds[i]);
                var actorDec = EvaluateClientWorldObject(actorWo);
                if (!actorDec.CanMutate)
                {
                    skippedWorldActors++;
                    if (firstWorldReason.Length == 0) firstWorldReason = actorDec.LocalizedReason;
                }
                else
                {
                    validWorldActors.Add(effectivePawnIds[i]);
                }
            }
            if (skippedWorldActors == 0) return true;
            if (validWorldActors.Count == 0)
            {
                NotifyBlockedOnce(firstWorldReason);
                return false;
            }
            effectivePawnIds = validWorldActors.ToArray();
            return true;
        }

        var map = EntityLookup.FindMap(mapId);
        if (map == null) return true;

        if (MirrorPlaceholderRenderer.TryFindMarkerAtCell(mapId, new IntVec3(cellX, 0, cellZ), out var marker))
        {
            NotifyBlockedOnce(MirrorPlaceholderRenderer.FormatReasonText(marker.Reason, marker.SourcePackageName));
            return false;
        }

        if (targetThingId > 0)
        {
            var targetThing = EntityLookup.FindThingOnMap(map, targetThingId);
            var targetDec = EvaluateClientEntity(targetThing);
            if (!targetDec.CanMutate)
            {
                NotifyBlockedOnce(targetDec.LocalizedReason);
                return false;
            }
        }

        if (effectivePawnIds.Length == 0)
            return true;

        var validPawns = new List<int>(effectivePawnIds.Length);
        int skipped = 0;
        string firstReason = string.Empty;
        for (int i = 0; i < effectivePawnIds.Length; i++)
        {
            var p = EntityLookup.FindThingOnMap(map, effectivePawnIds[i]);
            var dec = EvaluateClientEntity(p);
            if (!dec.CanMutate)
            {
                skipped++;
                if (firstReason.Length == 0) firstReason = dec.LocalizedReason;
            }
            else
            {
                validPawns.Add(effectivePawnIds[i]);
            }
        }

        if (skipped == 0) return true;
        if (validPawns.Count == 0)
        {
            NotifyBlockedOnce(firstReason);
            return false;
        }

        effectivePawnIds = validPawns.ToArray();
        NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatMixedSelectionSkipped", "Skipped {0} read-only object(s)", skipped));
        return true;
    }

    public static bool ShouldAllowClientDesignator(
        Designator? designator,
        Map? map,
        Thing? targetThing,
        IReadOnlyList<IntVec3>? cells)
    {
        if (designator == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;
        if (UniversalIntentPatches.IsClientLocalReadOnlyDesignator(designator))
            return true;

        if (designator is Designator_Build buildDes && buildDes.PlacingDef != null &&
            MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(buildDes.PlacingDef, out var placeInfo))
        {
            NotifyBlockedOnce(FormatActionDisabledReason(placeInfo.Reason, placeInfo.SourcePackageName));
            return false;
        }

        if (targetThing != null)
        {
            var dec = EvaluateClientEntity(targetThing);
            if (!dec.CanMutate)
            {
                NotifyBlockedOnce(dec.LocalizedReason);
                return false;
            }
        }

        if (map != null && cells != null)
        {
            for (int i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                if (MirrorPlaceholderRenderer.TryFindMarkerAtCell(map.uniqueID, c, out _))
                {
                    NotifyBlockedOnce(SafeTranslateFormat("RimCoop_CompatPlaceholderCellUnknown", "Cell ({0}, {1}) occupied by unloaded mod object", c.x, c.z));
                    return false;
                }
                if (c.InBounds(map) && map.thingGrid != null)
                {
                    var thingsAt = map.thingGrid.ThingsListAtFast(c);
                    for (int t = 0; t < thingsAt.Count; t++)
                    {
                        var th = thingsAt[t];
                        if (th == null || th is Filth or Mote) continue;
                        var dec = EvaluateClientEntity(th);
                        if (!dec.CanMutate && designator.CanDesignateThing(th).Accepted)
                        {
                            NotifyBlockedOnce(dec.LocalizedReason);
                            return false;
                        }
                    }
                }
            }
        }

        return true;
    }

    public static bool ShouldAllowClientOrderedJob(Pawn? pawn, Job? job)
    {
        if (pawn == null || job == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        var pawnDec = EvaluateClientEntity(pawn);
        if (!pawnDec.CanMutate)
        {
            NotifyBlockedOnce(pawnDec.LocalizedReason);
            return false;
        }

        int mapId = pawn.Map?.uniqueID ?? -1;
        if (!CheckJobTarget(mapId, job.targetA) ||
            !CheckJobTarget(mapId, job.targetB) ||
            !CheckJobTarget(mapId, job.targetC))
        {
            return false;
        }

        if (job.bill?.recipe != null && MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(job.bill.recipe, out var recInfo))
        {
            NotifyBlockedOnce(FormatActionDisabledReason(recInfo.Reason, recInfo.SourcePackageName));
            return false;
        }

        return true;
    }

    private static bool CheckJobTarget(int mapId, LocalTargetInfo target)
    {
        if (!target.IsValid) return true;
        if (target.HasThing)
        {
            var dec = EvaluateClientEntity(target.Thing);
            if (!dec.CanMutate)
            {
                NotifyBlockedOnce(dec.LocalizedReason);
                return false;
            }
        }
        else if (mapId >= 0 && MirrorPlaceholderRenderer.TryFindMarkerAtCell(mapId, target.Cell, out var marker))
        {
            NotifyBlockedOnce(MirrorPlaceholderRenderer.FormatReasonText(marker.Reason, marker.SourcePackageName));
            return false;
        }
        return true;
    }

    public static bool ShouldAllowClientMapTargetConfirmation(int mapId, int cellX, int cellZ, int targetThingId)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        if (mapId >= 0 && MirrorPlaceholderRenderer.TryFindMarkerAtCell(mapId, new IntVec3(cellX, 0, cellZ), out var marker))
        {
            NotifyBlockedOnce(MirrorPlaceholderRenderer.FormatReasonText(marker.Reason, marker.SourcePackageName));
            return false;
        }

        if (mapId >= 0 && targetThingId > 0)
        {
            var map = EntityLookup.FindMap(mapId);
            var targetThing = map != null ? EntityLookup.FindThingOnMap(map, targetThingId) : null;
            var dec = EvaluateClientEntity(targetThing);
            if (!dec.CanMutate)
            {
                NotifyBlockedOnce(dec.LocalizedReason);
                return false;
            }
        }
        return true;
    }

    public static bool ShouldAllowWindowOpen(Window? window)
    {
        if (window == null || !MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (!MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return true;

        if (window is Dialog_BillConfig billDialog)
        {
            var bill = DialogBillConfigBillField?.GetValue(billDialog) as Bill;
            if (bill?.billStack?.billGiver is Thing giverThing &&
                MirrorPartialStateGuard.IsClientBillStackReadOnly(giverThing, bill.billStack, out _, out string summary))
            {
                MirrorCompatibilityRegistry.RecordClientRejectedWrite();
                NotifyBlockedOnce(summary);
                return false;
            }
            return true;
        }

        if (window is Dialog_Trade)
        {
            if (TradeSession.playerNegotiator != null)
            {
                var negDec = EvaluateClientEntity(TradeSession.playerNegotiator);
                if (!negDec.CanMutate)
                {
                    NotifyBlockedOnce(negDec.LocalizedReason);
                    return false;
                }
            }
            if (TradeSession.trader is Thing traderThing)
            {
                var trDec = EvaluateClientEntity(traderThing);
                if (!trDec.CanMutate)
                {
                    NotifyBlockedOnce(trDec.LocalizedReason);
                    return false;
                }
            }
            else if (TradeSession.trader is WorldObject traderWo)
            {
                var woDec = EvaluateClientWorldObject(traderWo);
                if (!woDec.CanMutate)
                {
                    NotifyBlockedOnce(woDec.LocalizedReason);
                    return false;
                }
            }
            return true;
        }

        if (ThingScribeSerializer.IsNonCoreModType(window.GetType()))
        {
            var boundThing = UniversalConfigDialogRelay.TryExtractUniqueBoundThingWithComps(window);
            if (boundThing != null)
            {
                var dec = EvaluateClientEntity(boundThing);
                if (!dec.CanMutate)
                {
                    NotifyBlockedOnce(dec.LocalizedReason);
                    return false;
                }
            }
            var boundWo = UniversalConfigDialogRelay.TryExtractUniqueBoundWorldObject(window);
            if (boundWo != null)
            {
                var woDec = EvaluateClientWorldObject(boundWo);
                if (!woDec.CanMutate)
                {
                    NotifyBlockedOnce(woDec.LocalizedReason);
                    return false;
                }
            }
        }

        return true;
    }

    // ==================== Host Authoritative Re-Validation (T4-03 Bullet 3) ====================

    public static bool CanPeerMutateEntityOnHost(int peerId, Thing? thing)
    {
        if (peerId <= 0 || thing == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;

        if (thing.def != null && MirrorPartialStateGuard.ClassifyDefOnHost(peerId, thing.def) != DefDegradationReason.None)
            return false;

        if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, thing.GetType()) != DefDegradationReason.None)
            return false;

        if (thing.Stuff != null && MirrorPartialStateGuard.ClassifyDefOnHost(peerId, thing.Stuff) != DefDegradationReason.None)
            return false;

        // Check enclosing container hierarchy (e.g. item held inside a missing-mod transporter/casket/pawn).
        IThingHolder? holder = thing.ParentHolder;
        int depth = 0;
        while (holder != null && holder is not Map && depth++ < 8)
        {
            if (holder is Thing holderThing)
            {
                if (holderThing.def != null && MirrorPartialStateGuard.ClassifyDefOnHost(peerId, holderThing.def) != DefDegradationReason.None)
                    return false;
                if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, holderThing.GetType()) != DefDegradationReason.None)
                    return false;
                holder = holderThing.ParentHolder;
            }
            else if (holder is ThingComp holderComp)
            {
                if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, holderComp.GetType()) != DefDegradationReason.None)
                    return false;
                holder = holderComp.parent?.ParentHolder;
            }
            else if (holder is WorldObject holderWo)
            {
                if (!CanPeerMutateWorldObjectOnHost(peerId, holderWo))
                    return false;
                break;
            }
            else
            {
                holder = (holder as ThingOwner)?.Owner;
            }
        }

        return true;
    }

    public static bool CanPeerMutateWorldObjectOnHost(int peerId, WorldObject? worldObject)
    {
        if (peerId <= 0 || worldObject == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;
        if (worldObject.def != null && MirrorPartialStateGuard.ClassifyDefOnHost(peerId, worldObject.def) != DefDegradationReason.None)
            return false;
        if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, worldObject.GetType()) != DefDegradationReason.None)
            return false;
        return true;
    }

    public static bool CanPeerTargetCellOnHost(int peerId, Map? map, IntVec3 cell, bool checkBlockingEntities = true)
    {
        if (peerId <= 0 || map == null || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;
        if (!cell.InBounds(map))
            return false;

        if (!checkBlockingEntities || map.thingGrid == null)
            return true;

        var things = map.thingGrid.ThingsListAtFast(cell);
        for (int i = 0; i < things.Count; i++)
        {
            var t = things[i];
            if (t == null || t is Filth or Mote) continue;
            // If an entity occupies/blocks this cell on Host and the peer lacks its mod, reject blind placement/interaction on it.
            if ((t is Building or Pawn || t.def?.passability == Traversability.Impassable) &&
                !CanPeerMutateEntityOnHost(peerId, t))
            {
                return false;
            }
        }
        return true;
    }

    public static bool CanPeerExecuteTradeOnHost(int peerId, ITrader? trader, Pawn? negotiator, IReadOnlyList<TradeItemDelta>? items)
    {
        if (peerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;

        if (negotiator != null && !CanPeerMutateEntityOnHost(peerId, negotiator))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }
        if (trader is Thing traderThing && !CanPeerMutateEntityOnHost(peerId, traderThing))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }
        if (trader is WorldObject traderWo && !CanPeerMutateWorldObjectOnHost(peerId, traderWo))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }
        if (trader != null && MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, trader.GetType()) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (items != null)
        {
            var colThings = trader?.ColonyThingsWillingToBuy(negotiator);
            var traderThings = trader?.Goods;
            for (int i = 0; i < items.Count; i++)
            {
                var ord = items[i];
                if (ord.CountToTransfer == 0) continue;
                if (!string.IsNullOrEmpty(ord.DefName))
                {
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(ord.DefName);
                    if (td == null || MirrorPartialStateGuard.ClassifyDefOnHost(peerId, td) != DefDegradationReason.None)
                    {
                        MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                        return false;
                    }
                }
                if (ord.ThingId >= 0)
                {
                    if (colThings != null)
                    {
                        foreach (var ct in colThings)
                        {
                            if (ct != null && ct.thingIDNumber == ord.ThingId && !CanPeerMutateEntityOnHost(peerId, ct))
                            {
                                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                                return false;
                            }
                        }
                    }
                    if (traderThings != null)
                    {
                        foreach (var tt in traderThings)
                        {
                            if (tt != null && tt.thingIDNumber == ord.ThingId && !CanPeerMutateEntityOnHost(peerId, tt))
                            {
                                MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                                return false;
                            }
                        }
                    }
                }
            }
        }

        return true;
    }

    public static bool CanPeerInvokeRelayMethodOnHost(int peerId, MethodBase method, object? target, object?[]? args)
    {
        if (peerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId))
            return true;

        if (method.DeclaringType != null &&
            MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, method.DeclaringType) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (!IsRelayObjectCompatibleForPeer(peerId, target))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
            return false;
        }

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (!IsRelayObjectCompatibleForPeer(peerId, args[i]))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsRelayObjectCompatibleForPeer(int peerId, object? obj)
    {
        if (obj == null) return true;
        if (obj is Thing t) return CanPeerMutateEntityOnHost(peerId, t);
        if (obj is ThingComp tc)
        {
            if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, tc.GetType()) != DefDegradationReason.None)
                return false;
            return tc.parent == null || CanPeerMutateEntityOnHost(peerId, tc.parent);
        }
        if (obj is WorldObject wo) return CanPeerMutateWorldObjectOnHost(peerId, wo);
        if (obj is Def d) return MirrorPartialStateGuard.ClassifyDefOnHost(peerId, d) == DefDegradationReason.None;
        return MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, obj.GetType()) == DefDegradationReason.None;
    }
}
