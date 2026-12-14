using HarmonyLib;
using RimStream.Core;
using RimStream.Sync;
using RimWorld;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Host-side native RimWorld 1.7 executors for M4 Phase-2 universal intent funnels:
/// FloatMenuInvoke (33), GizmoInvoke (34), and DesignatorInvoke (35).
/// Zero per-item or per-mod whitelists: resolves live host Things/Gizmos/Designators generically.
/// </summary>
public static class NativeUniversalExecutors
{
    private static readonly AccessTools.FieldRef<Targeter, Action<LocalTargetInfo>?> TargetAction =
        AccessTools.FieldRefAccess<Targeter, Action<LocalTargetInfo>?>("action");
    private static readonly AccessTools.FieldRef<Targeter, Func<LocalTargetInfo, bool>?> TargetValidator =
        AccessTools.FieldRefAccess<Targeter, Func<LocalTargetInfo, bool>?>("targetValidator");
    private static readonly AccessTools.FieldRef<Targeter, TargetingParameters?> TargetParameters =
        AccessTools.FieldRefAccess<Targeter, TargetingParameters?>("targetParams");
    private static readonly Func<object, object> CloneDesignator =
        AccessTools.MethodDelegate<Func<object, object>>(AccessTools.Method(typeof(object), "MemberwiseClone"));

    public static void InstallInto(UniversalIntentRouter router)
    {
        ArgumentNullException.ThrowIfNull(router);
        router.FloatMenuExecutor = ExecuteFloatMenu;
        router.GizmoExecutor = ExecuteGizmo;
        router.DesignatorExecutor = ExecuteDesignator;
    }

    public static void ExecuteFloatMenu(int peerId, FloatMenuInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        var map = FindMap(p.MapId);
        if (map == null) return;

        var cell = new IntVec3(p.ClickCellX, 0, p.ClickCellZ);
        if (!cell.InBounds(map)) return;

        var pawns = new List<Pawn>(p.SelectedPawnIds.Length);
        for (int i = 0; i < p.SelectedPawnIds.Length; i++)
        {
            if (FindThingOnMap(map, p.SelectedPawnIds[i]) is Pawn pawn && pawn.Spawned)
                pawns.Add(pawn);
        }
        if (pawns.Count != p.SelectedPawnIds.Length) return;

        try
        {
            using var context = RemoteActionContext.Enter(map, pawns, mouseButton: 1);
            if (context == null) return;
            var options = FloatMenuMakerMap.GetOptions(pawns, cell.ToVector3Shifted(), out _);
            if (options == null || options.Count == 0) return;

            var matched = IntentIdentity.MatchOption(options, p.OptionLabel, p.OptionKey, p.LanguageKey);
            if (matched != null && !matched.Disabled && matched.action != null)
            {
                var prevJobIds = new int[pawns.Count];
                for (int i = 0; i < pawns.Count; i++)
                    prevJobIds[i] = pawns[i].CurJob?.loadID ?? -1;

                using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, p.SelectedPawnIds, sourceFloatMenu: p);
                try
                {
                    matched.action();
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }

                if (peerId > 0)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var curJob = pawns[i].CurJob;
                        if (curJob != null && curJob.loadID >= 0 && curJob.loadID != prevJobIds[i])
                            ColonyStateSync.TrackRemoteOrderedTradeJob(pawns[i], curJob.loadID, peerId, curJob.def?.defName);
                    }
                }

                if (!RemotePromptBridge.LastCaptureIntercepted)
                {
                    var thingsAtCell = map.thingGrid?.ThingsListAtFast(cell);
                    if (thingsAtCell != null)
                    {
                        for (int i = 0; i < thingsAtCell.Count; i++)
                        {
                            var t = thingsAtCell[i];
                            if (t != null && t.Spawned && t.Map != null && t is not Pawn)
                                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] FloatMenuInvoke from peer {peerId} failed: {ex.Message}");
        }
    }

    public static void ExecuteGizmo(int peerId, GizmoInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        var map = FindMap(p.MapId);
        if (map == null) return;

        var selectedThingIds = p.SelectedThingIds ?? Array.Empty<int>();
        var things = new List<Thing>(selectedThingIds.Length);
        for (int i = 0; i < selectedThingIds.Length; i++)
        {
            var t = FindThingOnMap(map, selectedThingIds[i]);
            if (t != null && t.Spawned) things.Add(t);
        }

        Zone? selectedZone = null;
        if (things.Count == 0 && p.SelectedZoneId >= 0)
        {
            selectedZone = map.zoneManager?.AllZones?.FirstOrDefault(z => z != null && z.ID == p.SelectedZoneId);
            if (selectedZone == null) return;
        }
        else if (things.Count != selectedThingIds.Length || things.Count == 0)
        {
            return;
        }

        var target = LocalTargetInfo.Invalid;
        if (p.HasTarget)
        {
            if (p.TargetThingId >= 0)
            {
                var targetThing = FindThingOnMap(map, p.TargetThingId);
                if (targetThing == null || !targetThing.Spawned) return;
                target = new LocalTargetInfo(targetThing);
            }
            else
            {
                var targetCell = new IntVec3(p.TargetCellX, 0, p.TargetCellZ);
                if (!targetCell.InBounds(map)) return;
                target = new LocalTargetInfo(targetCell);
            }
        }

        try
        {
            IEnumerable<object> selection = selectedZone != null
                ? new object[] { selectedZone }
                : things;
            using var context = RemoteActionContext.Enter(map, selection, mouseButton: p.IsRightClick ? 1 : 0);
            if (context == null) return;

            var matchedCmds = new List<Command>(Math.Max(1, things.Count));
            void Include(Command? command)
            {
                // Target and context-menu paths still consume enabled commands only.
                if (command != null && (!(p.HasTarget || p.IsRightClick) || !command.Disabled))
                    matchedCmds.Add(command);
            }
            if (selectedZone != null) Include(FindCommand(selectedZone, p));
            else foreach (var thing in things) Include(FindCommand(thing, p));
            if (matchedCmds.Count == 0) return;

            if (p.IsRightClick)
            {
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, selectedThingIds, p);
                try
                {
                    ExecuteRightClickGizmoOption(matchedCmds, p);
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }
            }
            else if (p.HasTarget)
            {
                matchedCmds[0].ProcessInput(context.Input);
            }
            else
            {
                var captureScope = RemotePromptBridge.EnterHostCapture(peerId, p.HostEpoch, map.uniqueID, selectedThingIds, p);
                try
                {
                    if (!ReplayGroup(matchedCmds, context.Input)) return;
                }
                finally
                {
                    RemotePromptBridge.FinishCaptureScope(captureScope);
                }
            }

            if (p.HasTarget) ApplyTarget(Find.Targeter, map, target);

            // If ProcessInput opened a FloatMenu or Dialog_Slider for the client, hold off on refreshing
            // until the client confirms its choice.
            if (!RemotePromptBridge.LastCaptureIntercepted)
            {
                if (selectedZone != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
                }
                else
                {
                    for (int i = 0; i < things.Count; i++)
                    {
                        var t = things[i];
                        if (t != null && t.Spawned && t.Map != null)
                        {
                            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] GizmoInvoke '{p.GizmoLabel}' from peer {peerId} failed: {ex.Message}");
        }
    }

    // Mirrors the ordinary click branch of 1.7 GizmoGridDrawer. Matching callback
    // identities alone cannot distinguish multiple separate groups on the same selection.
    internal static bool ReplayGroup(List<Command> commands, UnityEngine.Event input)
    {
        if (commands.Count == 0) return false;
        if (commands.Count > 1) commands = commands.OrderBy(c => c.Order).ToList();
        var first = commands[0];
        for (int i = 1; i < commands.Count; i++)
        {
            if (!first.GroupsWith(commands[i])) return false;
            first.MergeWith(commands[i]);
        }

        var primary = commands.Find(c => !c.Disabled);
        if (primary == null) return false;
        if (primary is Command_Toggle toggle && commands.Count > 1 &&
            toggle.isActive() == toggle.activateIfAmbiguous)
        {
            foreach (var member in commands)
            {
                if (member is Command_Toggle { Disabled: false } other &&
                    other.isActive() != toggle.activateIfAmbiguous)
                {
                    primary = other;
                    break;
                }
            }
        }

        var group = new List<Gizmo>(commands);
        foreach (var member in group)
        {
            if (member != primary && !member.Disabled && primary.InheritInteractionsFrom(member))
                member.ProcessInput(input);
        }
        primary.ProcessInput(input);
        primary.ProcessGroupInput(input, group);
        return true;
    }

    private static void ExecuteRightClickGizmoOption(List<Command> matchedCmds, GizmoInvokePayload p)
    {
        Command primary = matchedCmds[0];
        var combined = new List<FloatMenuOption>();
        foreach (var opt in primary.RightClickFloatMenuOptions)
        {
            if (opt != null) combined.Add(opt);
        }

        for (int i = 1; i < matchedCmds.Count; i++)
        {
            Command other = matchedCmds[i];
            if (!primary.InheritFloatMenuInteractionsFrom(other)) continue;

            foreach (var otherOpt in other.RightClickFloatMenuOptions)
            {
                if (otherOpt == null) continue;
                FloatMenuOption? existing = null;
                for (int j = 0; j < combined.Count; j++)
                {
                    if (string.Equals(combined[j].Label, otherOpt.Label, StringComparison.Ordinal) &&
                        IntentIdentity.OptionKey(combined[j]) == IntentIdentity.OptionKey(otherOpt))
                    {
                        existing = combined[j];
                        break;
                    }
                }

                if (existing == null)
                {
                    combined.Add(otherOpt);
                }
                else if (!otherOpt.Disabled)
                {
                    if (!existing.Disabled && existing.action != null && otherOpt.action != null)
                    {
                        Action prevAction = existing.action;
                        Action nextAction = otherOpt.action;
                        existing.action = () =>
                        {
                            prevAction();
                            nextAction();
                        };
                    }
                    else if (existing.Disabled)
                    {
                        combined[combined.IndexOf(existing)] = otherOpt;
                    }
                }
            }
        }

        var targetOpt = IntentIdentity.MatchOption(combined, p.RightClickOptionLabel, p.OptionKey, p.LanguageKey);
        if (targetOpt != null && !targetOpt.Disabled && targetOpt.action != null)
        {
            targetOpt.action();
        }
    }

    private static Command? FindCommand(Thing thing, GizmoInvokePayload request)
    {
        return MatchIdentifiedCommand(EnumerateThingGizmos(thing), request);
    }

    private static Command? FindCommand(Zone zone, GizmoInvokePayload request)
    {
        return MatchIdentifiedCommand(zone.GetGizmos(), request);
    }

    /// <summary>
    /// Mirrors Verse.GizmoGridDrawer.DrawGizmoGridFor by collecting both thing.GetGizmos() and
    /// Find.ReverseDesignatorDatabase reverse-designation gizmos (Cancel, Deconstruct, Uninstall,
    /// Claim, Hunt, Harvest, Cut, Upgrade, etc.).
    /// </summary>
    private static IEnumerable<Gizmo?> EnumerateThingGizmos(Thing thing)
    {
        foreach (var gizmo in thing.GetGizmos())
            yield return gizmo;

        var reverseDb = Find.ReverseDesignatorDatabase;
        var allDesignators = reverseDb?.AllDesignators;
        if (allDesignators == null) yield break;

        for (int i = 0; i < allDesignators.Count; i++)
        {
            var des = allDesignators[i];
            if (des == null) continue;
            Command_Action? reverseGizmo = null;
            try
            {
                reverseGizmo = des.CreateReverseDesignationGizmo(thing);
            }
            catch
            {
            }
            if (reverseGizmo != null)
                yield return reverseGizmo;
        }
    }

    internal static Command? MatchIdentifiedCommand(IEnumerable<Gizmo?> gizmos, GizmoInvokePayload request)
    {
        if (request.CommandKey == 0)
            return MatchCommand(gizmos, request.GizmoTypeName, request.GizmoLabel, request.GizmoOrder);

        var candidates = gizmos.OfType<Command>().Where(c => c.GetType().FullName == request.GizmoTypeName &&
            IntentIdentity.CommandKey(c) == request.CommandKey).ToArray();
        var match = MatchCommand(candidates, request.GizmoTypeName, request.GizmoLabel, request.GizmoOrder);
        if (match != null) return match;
        // A translated label is only dispensable with a unique matching callback and order.
        return candidates.Length == 1 && !HasSemanticQualifier(request.GizmoLabel) &&
            !HasSemanticQualifier(candidates[0].Label) && IntentIdentity.Translated(request.LanguageKey, IntentIdentity.Language) &&
            Math.Abs(candidates[0].Order - request.GizmoOrder) <= 0.01f ? candidates[0] : null;
    }

    internal static Command? MatchCommand(IEnumerable<Gizmo?> gizmos, string gizmoTypeName, string gizmoLabel, float gizmoOrder)
    {
        if (gizmos == null || string.IsNullOrEmpty(gizmoTypeName))
            return null;

        var sameType = new List<Command>();
        foreach (var gizmo in gizmos)
        {
            if (gizmo is not Command command) continue;
            string typeName = command.GetType().FullName ?? command.GetType().Name;
            if (string.Equals(typeName, gizmoTypeName, StringComparison.Ordinal))
                sameType.Add(command);
        }
        if (sameType.Count == 0)
            return null;

        // Tier 1: Exact match on Label or defaultLabel.
        Command? exactMatch = null;
        float exactBestDelta = float.PositiveInfinity;
        bool exactAmbiguous = false;
        for (int i = 0; i < sameType.Count; i++)
        {
            var cmd = sameType[i];
            string label = cmd.Label ?? cmd.defaultLabel ?? string.Empty;
            string defLabel = cmd.defaultLabel ?? string.Empty;
            if (!string.Equals(label, gizmoLabel, StringComparison.Ordinal) &&
                !string.Equals(defLabel, gizmoLabel, StringComparison.Ordinal))
                continue;

            float delta = Math.Abs(cmd.Order - gizmoOrder);
            if (delta < exactBestDelta)
            {
                exactMatch = cmd;
                exactBestDelta = delta;
                exactAmbiguous = false;
            }
            else if (delta == exactBestDelta)
            {
                exactAmbiguous = true;
            }
        }
        if (exactMatch != null)
            return exactAmbiguous ? null : exactMatch;

        // Tier 2: Normalized dynamic label fallback (handles changing counters/cooldowns/percentages
        // between Client click and Host execution, e.g. "Reload (12/20)" vs "Reload (13/20)").
        string reqNorm = NormalizeDynamicGizmoLabel(gizmoLabel);
        if (!string.IsNullOrEmpty(reqNorm))
        {
            Command? normMatch = null;
            float normBestDelta = float.PositiveInfinity;
            bool normAmbiguous = false;
            for (int i = 0; i < sameType.Count; i++)
            {
                var cmd = sameType[i];
                string cmdNorm = NormalizeDynamicGizmoLabel(cmd.Label ?? cmd.defaultLabel ?? string.Empty);
                if (!string.Equals(cmdNorm, reqNorm, StringComparison.Ordinal))
                    continue;

                float delta = Math.Abs(cmd.Order - gizmoOrder);
                if (delta > 0.01f)
                    continue;

                if (delta < normBestDelta)
                {
                    normMatch = cmd;
                    normBestDelta = delta;
                    normAmbiguous = false;
                }
                else if (delta == normBestDelta)
                {
                    normAmbiguous = true;
                }
            }
            if (normMatch != null)
                return normAmbiguous ? null : normMatch;
        }

        // Tier 3: Unique concrete non-generic Command subclass at the exact same Order
        // (e.g. Command_SetPlantToGrow whose entire label is the currently selected plant name).
        if (!IsGenericCommandTypeName(gizmoTypeName))
        {
            Command? uniqueCustom = null;
            for (int i = 0; i < sameType.Count; i++)
            {
                var cmd = sameType[i];
                if (Math.Abs(cmd.Order - gizmoOrder) > 0.01f)
                    continue;
                if (uniqueCustom != null)
                    return null;
                uniqueCustom = cmd;
            }
            if (uniqueCustom != null && !HasSemanticQualifier(gizmoLabel) &&
                !HasSemanticQualifier(uniqueCustom.Label))
                return uniqueCustom;
        }

        return null;
    }

    private static bool HasSemanticQualifier(string? label) =>
        NormalizeDynamicGizmoLabel(label).AsSpan().IndexOfAny("(（[【:：") >= 0;

    internal static string NormalizeDynamicGizmoLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return string.Empty;

        string s = label.Trim();
        int split = s.LastIndexOfAny(new[] { '(', '（', '[', '【', ':', '：' });
        if (split <= 0) return s;
        char close = s[split] switch { '(' => ')', '（' => '）', '[' => ']', '【' => '】', _ => '\0' };
        if (close != '\0' && s[^1] != close) return s;
        var suffix = s.AsSpan(split + 1);
        if (close != '\0') suffix = suffix[..^1];
        suffix = suffix.Trim();
        bool hasDigit = false, counter = false;
        foreach (char ch in suffix)
        {
            if (char.IsAsciiDigit(ch)) hasDigit = true;
            else if (ch is '/' or '%' or '％') counter = true;
            else if (ch is not ('.' or ',' or ' ')) return s;
        }
        // Bare numbers can identify a recipe/tier. Keep them as part of its identity.
        return hasDigit && counter ? s[..split].TrimEnd() : s;
    }

    private static bool IsGenericCommandTypeName(string typeName)
    {
        return string.Equals(typeName, "Verse.Command_Action", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_Toggle", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_Target", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_VerbTarget", StringComparison.Ordinal) ||
               string.Equals(typeName, "Verse.Command_SetTargetFuelLevel", StringComparison.Ordinal);
    }

    internal static bool IsMeleeTargetingSource(ITargetingSource? source)
    {
        if (source == null) return false;
        if (source is Verb_MeleeAttack) return true;
        if (source is Verb verb) return verb.verbProps?.IsMeleeAttack == true;
        try
        {
            return source.IsMeleeAttack;
        }
        catch
        {
            return false;
        }
    }

    internal static LocalTargetInfo ResolveTargetingSourceTarget(ITargetingSource? source, Map? map, LocalTargetInfo target)
    {
        if (source == null || !target.IsValid) return LocalTargetInfo.Invalid;
        if (!IsMeleeTargetingSource(source)) return target;

        if (target.HasThing)
        {
            var t = target.Thing;
            return t != null && !t.Destroyed && t.Spawned && t != source.Caster
                ? target
                : LocalTargetInfo.Invalid;
        }

        if (map?.thingGrid != null && target.Cell.InBounds(map))
        {
            var list = map.thingGrid.ThingsListAtFast(target.Cell);
            if (list != null)
            {
                Thing? fallbackThing = null;
                for (int i = 0; i < list.Count; i++)
                {
                    var candidate = list[i];
                    if (candidate == null || candidate.Destroyed || !candidate.Spawned || candidate == source.Caster)
                        continue;
                    if (candidate.def?.category is not (ThingCategory.Pawn or ThingCategory.Building or ThingCategory.Item or ThingCategory.Plant))
                        continue;
                    var candidateTarget = new LocalTargetInfo(candidate);
                    if (!source.ValidateTarget(candidateTarget))
                        continue;
                    if (candidate is Pawn)
                        return candidateTarget;
                    fallbackThing ??= candidate;
                }
                if (fallbackThing != null)
                    return new LocalTargetInfo(fallbackThing);
            }
        }

        // PLAY-57: Verb.OrderForceTarget creates JobDefOf.AttackMelee whenever IsMeleeAttack is true;
        // a cell-only LocalTargetInfo leaves targetA.Thing == null and crashes FollowAndMeleeAttack.
        return LocalTargetInfo.Invalid;
    }

    private static void ApplyTarget(Targeter targeter, Map map, LocalTargetInfo target)
    {
        if (!targeter.IsTargeting) return;
        try
        {
            if (targeter.targetingSource is { } source)
            {
                target = ResolveTargetingSourceTarget(source, map, target);
                if (!target.IsValid || !source.ValidateTarget(target)) return;
                source.OrderForceTarget(target);
            }
            else
            {
                var action = TargetAction(targeter);
                var parameters = TargetParameters(targeter);
                if (action == null || parameters == null || !parameters.CanTarget(target.ToTargetInfo(map))) return;
                if (TargetValidator(targeter) is { } validate && !validate(target)) return;
                action(target);
            }
        }
        finally
        {
            targeter.StopTargeting();
        }
    }

    public static void ExecuteDesignator(int peerId, DesignatorInvokePayload p)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        var map = FindMap(p.MapId);
        if (map == null) return;

        Area? prevSelectedArea = null;
        bool swappedArea = false;

        try
        {
            var selection = new List<object>();
            foreach (int id in p.SelectedThingIds ?? Array.Empty<int>())
            {
                var thing = FindThingOnMap(map, id);
                if (thing == null || !thing.Spawned) return;
                selection.Add(thing);
            }
            if (p.SelectedZoneId >= 0)
            {
                var zone = map.zoneManager.AllZones.FirstOrDefault(zone => zone.ID == p.SelectedZoneId);
                if (zone == null) return;
                selection.Add(zone);
            }
            using var context = RemoteActionContext.Enter(map, selection);
            if (context == null) return;
            var designator = ResolveDesignator(p);
            if (designator == null) return;
            if (designator is Designator_AreaAllowed)
            {
                var area = map.areaManager?.AllAreas?.FirstOrDefault(a => a.ID == p.SelectedAreaId);
                if (area == null) return;
                prevSelectedArea = Designator_AreaAllowed.selectedArea;
                Designator_AreaAllowed.selectedArea = area;
                swappedArea = true;
            }

            if (p.TargetThingId >= 0)
            {
                var target = FindThingOnMap(map, p.TargetThingId);
                if (target != null && designator.CanDesignateThing(target).Accepted)
                {
                    designator.DesignateThing(target);
                    if (target.Spawned && target.Map != null && target is not Pawn)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, target.Map);
                    }
                }
                return;
            }

            if (p.Cells.Length == 0) return;

            var validCells = new List<IntVec3>(p.Cells.Length);
            for (int i = 0; i < p.Cells.Length; i++)
            {
                var c = new IntVec3(p.Cells[i].X, 0, p.Cells[i].Z);
                if (c.InBounds(map) && designator.CanDesignateCell(c).Accepted)
                {
                    validCells.Add(c);
                }
            }
            if (validCells.Count == 0) return;

            if (validCells.Count == 1 && !p.IsMultiCell)
                designator.DesignateSingleCell(validCells[0]);
            else
                designator.DesignateMultiCell(validCells);

            // Generic post-designator refresh for in-place ThingComp mutations across affected cells.
            for (int i = 0; i < validCells.Count; i++)
            {
                var list = map.thingGrid?.ThingsListAtFast(validCells[i]);
                if (list == null) continue;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j] is ThingWithComps twc && twc.Spawned && twc.Map != null && twc is not Pawn)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(twc, twc.Map);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] DesignatorInvoke '{p.DesignatorTypeName}' from peer {peerId} failed: {ex.Message}");
        }
        finally
        {
            if (swappedArea)
            {
                Designator_AreaAllowed.selectedArea = prevSelectedArea;
            }
        }
    }

    private static Designator? ResolveDesignator(DesignatorInvokePayload p)
    {
        var designator = FindRegisteredDesignator(p);
        if (string.IsNullOrEmpty(p.BuildDefName))
        {
            if (designator != null &&
                (designator is Designator_Paint || designator is Designator_Plan_Add) &&
                !string.IsNullOrEmpty(p.StuffDefName))
            {
                var colorDef = DefDatabase<ColorDef>.GetNamedSilentFail(p.StuffDefName);
                if (colorDef != null)
                {
                    designator = (Designator)CloneDesignator(designator);
                    Traverse.Create(designator).Field("colorDef").SetValue(colorDef);
                }
            }
            return designator;
        }
        if (designator == null && p.DesignatorTypeName == typeof(Designator_Build).FullName)
        {
            var buildable = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(p.BuildDefName)
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail(p.BuildDefName)
                ?? DefDatabase<BuildableDef>.GetNamedSilentFail(p.BuildDefName);
            if (buildable == null) return null;
            designator = new Designator_Build(buildable);
        }
        else if (designator == null && TryCreateInstallDesignator(p) is { } installDesignator)
        {
            designator = installDesignator;
        }
        else if (designator is Designator_Place)
        {
            designator = (Designator)CloneDesignator(designator);
        }

        if (designator is not Designator_Place placement) return null;
        if (placement is Designator_Build build && placement.PlacingDef is ThingDef { MadeFromStuff: true } thingDef)
        {
            var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(p.StuffDefName);
            if (stuff == null || !GenStuff.AllowedStuffsFor(thingDef).Contains(stuff)) return null;
            build.SetStuffDef(stuff);
        }
        Traverse.Create(placement).Field("placingRot").SetValue(new Rot4(p.Rotation));
        return placement;
    }

    /// <summary>
    /// PLAY-48: Transient <see cref="Designator_Install"/> (and mod subclasses for installing MinifiedThing or
    /// reinstalling Buildings) are created dynamically by <c>Thing.GetGizmos()</c> rather than registered in
    /// <see cref="ReverseDesignatorDatabase"/> or <see cref="DesignationCategoryDef"/>. When invoked inside
    /// <see cref="RemoteActionContext"/> (which restores the client's selected MinifiedThing/Building into
    /// <c>Find.Selector</c>), instantiating the install designator binds <c>PlacingDef</c> to that selected thing.
    /// </summary>
    internal static bool IsInstallDesignatorType(Type? desType) =>
        desType != null && !desType.IsAbstract && typeof(Designator_Install).IsAssignableFrom(desType);

    internal static Designator_Install? TryCreateInstallDesignator(
        DesignatorInvokePayload p,
        Func<Type, Designator_Install?>? factory = null)
    {
        if (string.IsNullOrEmpty(p.DesignatorTypeName)) return null;
        Type? desType = p.DesignatorTypeName == typeof(Designator_Install).FullName
            ? typeof(Designator_Install)
            : (Type.GetType(p.DesignatorTypeName, throwOnError: false) ?? GenTypes.GetTypeInAnyAssembly(p.DesignatorTypeName));
        if (!IsInstallDesignatorType(desType))
            return null;

        Designator_Install? instance;
        try
        {
            instance = factory != null
                ? factory(desType!)
                : Activator.CreateInstance(desType!, nonPublic: true) as Designator_Install;
        }
        catch
        {
            return null;
        }

        var placingDef = instance?.PlacingDef;
        if (instance == null || placingDef == null)
            return null;
        if (!string.IsNullOrEmpty(p.BuildDefName) &&
            !string.Equals(placingDef.defName, p.BuildDefName, StringComparison.Ordinal))
        {
            return null;
        }

        return instance;
    }

    private static Designator? FindRegisteredDesignator(DesignatorInvokePayload p)
    {
        var reverseDb = Find.ReverseDesignatorDatabase;
        if (reverseDb != null)
        {
            foreach (var d in reverseDb.AllDesignators)
            {
                if (MatchDesignator(d, p) is { } match) return match;
            }
        }

        // Search all Architect designation categories
        var categories = DefDatabase<DesignationCategoryDef>.AllDefsListForReading;
        if (categories != null)
        {
            for (int i = 0; i < categories.Count; i++)
            {
                var resolved = categories[i]?.AllResolvedDesignators;
                if (resolved == null) continue;
                for (int j = 0; j < resolved.Count; j++)
                {
                    if (MatchDesignator(resolved[j], p) is { } match) return match;
                }
            }
        }

        return null;
    }

    private static Designator? MatchDesignator(Designator? candidate, DesignatorInvokePayload p)
    {
        if (candidate == null) return null;
        if (candidate.GetType().FullName == p.DesignatorTypeName &&
            (candidate as Designator_Place)?.PlacingDef?.defName == (p.BuildDefName.Length == 0 ? null : p.BuildDefName))
            return candidate;
        if (candidate is Designator_Dropdown dropdown)
        {
            foreach (var item in dropdown.Elements)
            {
                if (MatchDesignator(item, p) is { } match) return match;
            }
        }
        return null;
    }

    private static Map? FindMap(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingOnMap(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);
}
