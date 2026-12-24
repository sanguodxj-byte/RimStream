using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using GlobalCompSnap = RimCoop.Commands.ExposableDiffSession.GlobalCompSnap;

namespace RimCoop.Commands;

/// <summary>
/// Unified <see cref="WindowStack.TryRemove"/> &amp; <see cref="WindowStack.Add"/> dispatch hub,
/// hash-deduplicated <see cref="IExposable"/> config-dialog sync relay, and ARCH-U8 generic
/// single-Pawn non-core Mod appearance/comp window close diff relay.
/// </summary>
public static class UniversalConfigDialogRelay
{
    private sealed class FactionSnap(
        int loadId,
        string name,
        Color color,
        string factionDefName,
        byte leaderNameKind,
        string leaderFirst,
        string leaderNick,
        string leaderLast,
        List<FactionRelationEntry> relations)
    {
        public int LoadId { get; } = loadId;
        public string Name { get; set; } = name;
        public Color Color { get; set; } = color;
        public string FactionDefName { get; set; } = factionDefName;
        public byte LeaderNameKind { get; set; } = leaderNameKind;
        public string LeaderFirst { get; set; } = leaderFirst;
        public string LeaderNick { get; set; } = leaderNick;
        public string LeaderLast { get; set; } = leaderLast;
        public List<FactionRelationEntry> Relations { get; set; } = relations;
    }

    private sealed class PawnWindowSnapshot(
        int mapId,
        int pawnId,
        string appearancePayload,
        List<ExposableDiffSession.ModCompSnap> comps,
        List<ExposableDiffSession.ModHediffSnap> hediffs)
    {
        public int MapId { get; } = mapId;
        public int PawnId { get; } = pawnId;
        public string AppearancePayload { get; set; } = appearancePayload;
        public List<ExposableDiffSession.ModCompSnap> Comps { get; } = comps;
        public List<ExposableDiffSession.ModHediffSnap> Hediffs { get; } = hediffs;
    }

    private sealed class ThingWindowSnapshot(
        int mapId,
        int thingId,
        List<ExposableDiffSession.ModCompSnap> comps)
    {
        public int MapId { get; } = mapId;
        public int ThingId { get; } = thingId;
        public List<ExposableDiffSession.ModCompSnap> Comps { get; } = comps;
    }

    private sealed class WorldObjectWindowSnapshot(
        int worldObjectId,
        string typeFullName,
        string shortName,
        string beforeXml)
    {
        public int WorldObjectId { get; } = worldObjectId;
        public string TypeFullName { get; } = typeFullName;
        public string ShortName { get; } = shortName;
        public string BeforeXml { get; set; } = beforeXml;
    }

    private sealed class GlobalPanelWindowSnapshot(
        int mapId,
        string researchDefName,
        bool useWorkPriorities,
        List<GlobalCompSnap> components,
        List<FactionSnap> factions)
    {
        public int MapId { get; } = mapId;
        public string ResearchDefName { get; set; } = researchDefName;
        public bool UseWorkPriorities { get; set; } = useWorkPriorities;
        public List<GlobalCompSnap> Components { get; } = components;
        public List<FactionSnap> Factions { get; } = factions;
    }

    internal const int MaxFactionRelationsPerPayload = 256;

    private sealed class InfoCardGuiltSnapshot(Pawn pawn, bool awaitingExecution)
    {
        public Pawn Pawn { get; } = pawn;
        public bool AwaitingExecution { get; set; } = awaitingExecution;
    }

    private static readonly FieldInfo? InfoCardThingField =
        typeof(Dialog_InfoCard).GetField("thing", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SettlementCachedMatField =
        typeof(Settlement).GetField("cachedMat", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FactionRelationsField =
        typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<string, Func<Window, bool, bool>> CloseHandlersByKey = new(StringComparer.Ordinal);
    private static readonly List<Func<Window, bool, bool>> CloseHandlers = new();
    private static readonly Dictionary<(ColonyStateActionKind Kind, int MapId, string DefName), ulong> LastConfigHash = new();
    private static readonly Dictionary<(ColonyStateActionKind Kind, int MapId, string DefName), long> ConfigRevisions = new();
    private static readonly HashSet<string> AutoSlaughterAllowedTags = new(StringComparer.Ordinal) { "configs" };
    private static readonly HashSet<string> PolicyApparelAllowedTags = new(StringComparer.Ordinal) { "outfits", "nextOutfitId", "apparelPolicies", "nextPolicyId", "policies" };
    private static readonly HashSet<string> PolicyFoodAllowedTags = new(StringComparer.Ordinal) { "foodRestrictions", "nextFoodRestrictionId", "foodPolicies", "nextPolicyId", "policies" };
    private static readonly HashSet<string> PolicyDrugAllowedTags = new(StringComparer.Ordinal) { "policies", "nextPolicyId", "drugPolicies" };
    private static readonly HashSet<string> PolicyReadingAllowedTags = new(StringComparer.Ordinal) { "readingPolicies", "nextReadingPolicyId", "policies", "nextPolicyId" };
    private static readonly Dictionary<Type, FieldInfo[]> PawnFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> ThingFieldCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> WorldObjectFieldCache = new();
    private static readonly ConditionalWeakTable<Window, PawnWindowSnapshot> PawnWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, ThingWindowSnapshot> ThingWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, WorldObjectWindowSnapshot> WorldObjectWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, GlobalPanelWindowSnapshot> GlobalPanelWindowSnapshots = new();
    private static readonly ConditionalWeakTable<Window, InfoCardGuiltSnapshot> InfoCardGuiltSnapshots = new();
    private static readonly List<System.WeakReference<Window>> ActiveTrackedWindows = new();
    private static bool _patched;
    internal static Action<bool, int, ColonyStateActionKind, int, int, string, string>? TestEmitOverride;

    public static void EnsurePatched(Harmony harmony)
    {
        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("UniversalConfigDialogRelay.Add", WindowStack_Add_Postfix);
        WindowLifecycleHub.RegisterRemovePostfix("UniversalConfigDialogRelay.Remove", WindowStack_TryRemove_Postfix);
        UniversalWindowSideEffectRelay.EnsurePatched(harmony);

        if (_patched) return;
        _patched = true;
    }

    internal static void RegisterCloseHandler(string key, Func<Window, bool, bool> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(handler);
        if (CloseHandlersByKey.ContainsKey(key)) return;
        CloseHandlersByKey[key] = handler;
        CloseHandlers.Add(handler);
    }

    private sealed record SpectatorExposableSnap(int MapId, IExposable Target, string BeforeXml);
    private sealed record ExposableOpenHashSnap(ulong BeforeHash, string DefName, ColonyStateActionKind Kind, int MapId);

    private static readonly List<Func<Window, (int MapId, IExposable? Target, ColonyStateActionKind Kind, string DefName)?>> ExposableResolvers = new();
    private static readonly ConditionalWeakTable<Window, SpectatorExposableSnap> SpectatorExposableSnapshots = new();
    private static readonly ConditionalWeakTable<Window, ExposableOpenHashSnap> ExposableOpenHashes = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> TransferableListFieldCache = new();

    private static bool HasTransferableOneWayListField(Type winType) =>
        TransferableListFieldCache.GetOrAdd(winType, static t =>
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type? cur = t; cur != null && cur != typeof(Window) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(Flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    var ft = fields[i].FieldType;
                    if (typeof(IList<TransferableOneWay>).IsAssignableFrom(ft) ||
                        typeof(IList<Transferable>).IsAssignableFrom(ft))
                    {
                        return true;
                    }
                }
            }
            return false;
        });

    internal static bool TryCaptureSpectatorExposableSnapshot(Window? window)
    {
        if (window == null) return false;
        if (window is Dialog_BillConfig billDlg)
        {
            var bill = ColonyStateSync.DialogBillConfigBillField?.GetValue(billDlg) as Bill;
            var stack = bill?.billStack;
            if (stack != null && ThingScribeSerializer.TrySerializeExposable(stack, out string billXml))
            {
                int billMapId = (stack.billGiver as Thing)?.MapHeld?.uniqueID ?? -1;
                SpectatorExposableSnapshots.Remove(window);
                SpectatorExposableSnapshots.Add(window, new SpectatorExposableSnap(billMapId, stack, billXml));
                return true;
            }
            return false;
        }
        if (GlobalAndDlcDialogSync.TryCaptureSpectatorSnapshot(window))
            return true;

        for (int i = 0; i < ExposableResolvers.Count; i++)
        {
            var resolved = ExposableResolvers[i](window);
            if (!resolved.HasValue || resolved.Value.Target == null) continue;
            if (ThingScribeSerializer.TrySerializeExposable(resolved.Value.Target, out string xml))
            {
                SpectatorExposableSnapshots.Remove(window);
                SpectatorExposableSnapshots.Add(window, new SpectatorExposableSnap(resolved.Value.MapId, resolved.Value.Target, xml));
                return true;
            }
            return false;
        }
        return false;
    }

    internal static bool TryRestoreSpectatorExposableSnapshot(Window? window)
    {
        if (window == null)
            return false;
        if (GlobalAndDlcDialogSync.TryRestoreSpectatorSnapshot(window))
            return true;
        if (!SpectatorExposableSnapshots.TryGetValue(window, out var snap))
            return false;
        SpectatorExposableSnapshots.Remove(window);
        if (!ThingScribeSerializer.TrySerializeExposable(snap.Target, out string afterXml) ||
            string.Equals(afterXml, snap.BeforeXml, StringComparison.Ordinal))
        {
            return false;
        }
        Map? map = snap.MapId >= 0 ? EntityLookup.FindMap(snap.MapId) : null;
        bool restored = false;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (snap.Target is IdeoManager)
            {
                restored = ClientSyncApplier.TryRefreshIdeoManagerInPlace(snap.BeforeXml, map, isHost: false);
            }
            else
            {
                restored = ThingScribeSerializer.TryRefreshExposableInPlace(snap.Target, snap.BeforeXml, map);
                if (restored)
                {
                    if (snap.Target is AreaManager areaMgr && map != null)
                    {
                        var areas = areaMgr.AllAreas;
                        if (areas != null)
                        {
                            for (int i = 0; i < areas.Count; i++)
                                (ClientSyncApplier.AreaDrawerField?.GetValue(areas[i]) as CellBoolDrawer)?.SetDirty();
                        }
                        ClientSyncApplier.ReconcilePawnAreaReferences(map);
                    }
                    else if (snap.Target is OutfitDatabase)
                        ClientSyncApplier.ReconcilePawnPolicyReferences("apparel");
                    else if (snap.Target is FoodRestrictionDatabase)
                        ClientSyncApplier.ReconcilePawnPolicyReferences("food");
                    else if (snap.Target is DrugPolicyDatabase)
                        ClientSyncApplier.ReconcilePawnPolicyReferences("drug");
                    else if (snap.Target is ReadingPolicyDatabase)
                        ClientSyncApplier.ReconcilePawnPolicyReferences("reading");
                }
            }
        });
        return restored;
    }

    private static bool IsOpenGenericSubclass(Type? type, Type openGeneric)
    {
        for (Type? cur = type; cur != null && cur != typeof(Window) && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.IsGenericType && cur.GetGenericTypeDefinition() == openGeneric)
                return true;
        }
        return false;
    }

    private static bool IsMutableIdeoStyleItemsDialog(Dialog_EditIdeoStyleItems styleDlg) =>
        ClientSyncApplier.DialogEditIdeoStyleItemsEditModeField?.GetValue(styleDlg) is IdeoEditMode mode &&
        mode != IdeoEditMode.None;

    internal static bool IsSpectatorDemotionClosingWindow(Window? window)
    {
        if (window == null) return false;
        if (window is Dialog_Trade
            or Dialog_FormCaravan
            or Dialog_SplitCaravan
            or Dialog_LoadTransporters
            or Dialog_EnterPortal
            or Dialog_BillConfig
            or Dialog_MedicalDefaults
            or Dialog_RewardPrefsConfig
            or Dialog_RechargeSettings
            or Dialog_ReformIdeo
            or Dialog_EditPrecept
            or Dialog_EditIdeoDescription
            or Dialog_ChooseIdeoSymbols
            or Dialog_ChooseMemes
            or Dialog_EditDeity
            or Dialog_CreateXenotype
            or Dialog_StylingStation
            or Dialog_CreateXenogerm
            or Dialog_ChangeDryadCaste
            or Dialog_GlowerColorPicker
            or Dialog_AssignBuildingOwner
            or Dialog_AssignCaravanDrugPolicies
            or Dialog_SelectXenogerm
            or Dialog_GiveName
            or Dialog_NamePawn
            or Dialog_ManageAreas)
        {
            return true;
        }

        if (window is Dialog_EditIdeoStyleItems styleDlg && IsMutableIdeoStyleItemsDialog(styleDlg))
            return true;

        var wt = window.GetType();
        if (IsOpenGenericSubclass(wt, typeof(Dialog_Rename<>)) ||
            IsOpenGenericSubclass(wt, typeof(Dialog_ManagePolicies<>)))
        {
            return true;
        }

        return ColonyStateSync.IsTradeSessionWindow(window)
            || SpectatorExposableSnapshots.TryGetValue(window, out _)
            || GlobalAndDlcDialogSync.HasSpectatorSnapshot(window);
    }

    internal static int HandleLocalDemotedToSpectator(IList<Window>? windowsOverride = null)
    {
        try { Find.Targeter?.StopTargeting(); } catch (Exception faultEx1) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch1", faultEx1); }
        try { Find.WorldTargeter?.StopTargeting(); } catch (Exception faultEx2) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch2", faultEx2); }
        try { Find.DesignatorManager?.Deselect(); } catch (Exception faultEx3) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch3", faultEx3); }
        try { if (Find.WorldRoutePlanner is { Active: true } rp) rp.Stop(); } catch (Exception faultEx4) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch4", faultEx4); }
        try { if (TradeSession.Active) TradeSession.Close(); } catch (Exception faultEx5) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch5", faultEx5); }
        try { ColonyStateSync.ResetTradeSession(); } catch (Exception faultEx6) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch6", faultEx6); }

        var ws = Find.WindowStack;
        var liveWindows = windowsOverride ?? ws?.Windows;
        if (liveWindows == null || liveWindows.Count == 0)
            return 0;

        var toClose = new List<Window>();
        for (int i = 0; i < liveWindows.Count; i++)
        {
            var w = liveWindows[i];
            if (IsSpectatorDemotionClosingWindow(w))
                toClose.Add(w);
        }

        int closed = 0;
        for (int i = 0; i < toClose.Count; i++)
        {
            var w = toClose[i];
            GlobalAndDlcDialogSync.TryRestoreSpectatorSnapshot(w);
            TryRestoreSpectatorExposableSnapshot(w);
            if (windowsOverride != null)
            {
                if (windowsOverride.Remove(w))
                    closed++;
            }
            else if (ws != null && ws.IsOpen(w))
            {
                try
                {
                    if (ws.TryRemove(w, doCloseSound: false))
                        closed++;
                }
                catch (Exception faultEx7) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch7", faultEx7); }
            }
        }
        return closed;
    }

    internal static void CaptureExposableOpenBaseline(Window? window)
    {
        if (window == null) return;
        for (int i = 0; i < ExposableResolvers.Count; i++)
        {
            var resolved = ExposableResolvers[i](window);
            if (!resolved.HasValue || resolved.Value.Target == null) continue;
            if (ThingScribeSerializer.TrySerializeExposable(resolved.Value.Target, out string xml))
            {
                string keyDef = resolved.Value.DefName ?? string.Empty;
                ulong hash = ComputeConfigHash(resolved.Value.Kind, resolved.Value.MapId, keyDef, xml);
                ExposableOpenHashes.Remove(window);
                ExposableOpenHashes.Add(window, new ExposableOpenHashSnap(hash, keyDef, resolved.Value.Kind, resolved.Value.MapId));
                return;
            }
            return;
        }
    }

    internal static void RegisterExposable<TWindow>(
        string key,
        Func<TWindow, (int MapId, IExposable? Target, ColonyStateActionKind Kind, string DefName)> resolver)
        where TWindow : Window
    {
        ArgumentNullException.ThrowIfNull(resolver);
        if (!CloseHandlersByKey.ContainsKey(key))
        {
            ExposableResolvers.Add(window => window is TWindow typed ? resolver(typed) : null);
        }
        RegisterCloseHandler(key, (window, isClient) =>
        {
            if (window is not TWindow typed) return false;
            var (mapId, target, kind, defName) = resolver(typed);
            if (target == null) return true;
            if (isClient && Sync.CoopPresenceManager.IsLocalSpectator)
            {
                TryRestoreSpectatorExposableSnapshot(window);
                return true;
            }
            if (!ThingScribeSerializer.TrySerializeExposable(target, out string xml)) return true;

            string keyDef = defName ?? string.Empty;
            ulong hash = ComputeConfigHash(kind, mapId, keyDef, xml);
            var cacheKey = (kind, mapId, keyDef);
            bool hasOpenBaseline = ExposableOpenHashes.TryGetValue(window, out var openSnap) &&
                                   openSnap.Kind == kind &&
                                   openSnap.MapId == mapId &&
                                   string.Equals(openSnap.DefName, keyDef, StringComparison.Ordinal);
            if (hasOpenBaseline)
            {
                if (openSnap!.BeforeHash == hash)
                {
                    ExposableOpenHashes.Remove(window);
                    return true;
                }
            }
            else if (LastConfigHash.TryGetValue(cacheKey, out ulong prev) && prev == hash)
            {
                return true;
            }

            if (!EmitStateAction(isClient, mapId, kind, 0, 0, keyDef, xml))
                return false;

            if (hasOpenBaseline)
                ExposableOpenHashes.Remove(window);
            LastConfigHash[cacheKey] = hash;
            return true;
        });
    }

    internal static ulong ComputeConfigHash(ColonyStateActionKind kind, int mapId, string? defName, string xml) =>
        SyncPerfTuning.ComputeFnv1a64($"{mapId}|{(int)kind}|{defName ?? string.Empty}|{xml}");

    internal static void RecordAppliedConfigHash(ColonyStateActionKind kind, int mapId, string? defName, string xml)
    {
        if (string.IsNullOrEmpty(xml)) return;
        string keyDef = defName ?? string.Empty;
        LastConfigHash[(kind, mapId, keyDef)] = ComputeConfigHash(kind, mapId, keyDef, xml);
    }

    internal static void ResetSessionTracking()
    {
        LastConfigHash.Clear();
        ConfigRevisions.Clear();
    }

    internal static long GetConfigRevision(ColonyStateActionKind kind, int mapId, string? defName) =>
        ConfigRevisions.TryGetValue((kind, mapId, defName ?? string.Empty), out long rev) ? rev : 0L;

    /// <summary>
    /// T6-08b/08c shared restricted-config edit pipeline for migrated pure-config domains:
    /// <see cref="ColonyStateActionKind.AutoSlaughterScribe"/> and <see cref="ColonyStateActionKind.PolicyDatabaseScribe"/>.
    /// Enforces unambiguous target location, scope/permission checks, DTD-free schema validation
    /// (rejecting unknown fields, root Class mismatch, and invisible entry loss), revision advancement,
    /// unicast correction on Host reject, and confirmed baseline capture/restore on Client.
    /// </summary>
    internal static bool TryExecuteRestrictedConfig(
        in ColonyStateActionPayload act,
        bool isHost,
        int sourcePeerId,
        out bool handled,
        out string rejectReason)
    {
        rejectReason = string.Empty;
        if (!RestrictedConfigCatalog.IsMigratedToSharedPipeline(act.Kind))
        {
            handled = false;
            return false;
        }
        handled = true;

        if (act.TargetId != 0 || act.IntParam != 0)
        {
            rejectReason = "AmbiguousTargetOrScope";
            if (isHost && sourcePeerId > 0)
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        IExposable? target = null;
        Map? mapCtx = null;
        IReadOnlySet<string>? allowedTags = null;
        SanitizeHolderKind holderKind = SanitizeHolderKind.Global;
        int holderId = 0;
        MirrorDataDomain domain = MirrorDataDomain.StorageFilter;

        if (act.Kind == ColonyStateActionKind.AutoSlaughterScribe)
        {
            mapCtx = ColonyStateSync.FindMap(act.MapId);
            target = mapCtx?.autoSlaughterManager;
            allowedTags = AutoSlaughterAllowedTags;
            holderKind = SanitizeHolderKind.Map;
            holderId = act.MapId;
        }
        else if (act.Kind == ColonyStateActionKind.PolicyDatabaseScribe)
        {
            if (act.MapId != -1)
            {
                rejectReason = "AmbiguousMapId";
                if (isHost && sourcePeerId > 0)
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                return false;
            }
            (target, allowedTags) = act.DefName switch
            {
                "apparel" => ((IExposable?)Current.Game?.outfitDatabase, PolicyApparelAllowedTags),
                "food" => (Current.Game?.foodRestrictionDatabase, PolicyFoodAllowedTags),
                "drug" => (Current.Game?.drugPolicyDatabase, PolicyDrugAllowedTags),
                "reading" => (Current.Game?.readingPolicyDatabase, PolicyReadingAllowedTags),
                _ => (null, null)
            };
        }

        if (target == null || allowedTags == null)
        {
            rejectReason = "TargetNotFound";
            return false;
        }

        string liveXml = string.Empty;
        ThingScribeSerializer.TrySerializeExposable(target, out liveXml);

        if (!MirrorPartialStateGuard.ValidateRestrictedConfigXml(
                isHost ? sourcePeerId : 0, act, target, liveXml, allowedTags, out rejectReason))
        {
            if (isHost && sourcePeerId > 0)
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                MirrorPartialStateGuard.SendUnicastConfigCorrection(sourcePeerId, act, liveXml);
            }
            else if (!isHost)
            {
                MirrorPartialStateGuard.TryRestoreConfirmedClientBaseline(act.MapId, holderKind, holderId, domain, target, mapCtx);
            }
            return false;
        }

        if (!ThingScribeSerializer.TryRefreshExposableInPlace(target, act.XmlPayload, mapCtx))
        {
            rejectReason = "RefreshFailed";
            if (isHost && sourcePeerId > 0)
                MirrorPartialStateGuard.SendUnicastConfigCorrection(sourcePeerId, act, liveXml);
            else if (!isHost)
                MirrorPartialStateGuard.TryRestoreConfirmedClientBaseline(act.MapId, holderKind, holderId, domain, target, mapCtx);
            return false;
        }

        if (act.Kind == ColonyStateActionKind.AutoSlaughterScribe)
        {
            mapCtx!.autoSlaughterManager.Notify_ConfigChanged();
        }
        else if (act.Kind == ColonyStateActionKind.PolicyDatabaseScribe)
        {
            ClientSyncApplier.ReconcilePawnPolicyReferences(act.DefName);
        }

        string keyDef = act.DefName ?? string.Empty;
        var revKey = (act.Kind, act.MapId, keyDef);
        ConfigRevisions[revKey] = ConfigRevisions.TryGetValue(revKey, out long prevRev) ? prevRev + 1 : 1L;
        RecordAppliedConfigHash(act.Kind, act.MapId, keyDef, act.XmlPayload);
        if (!isHost)
        {
            MirrorPartialStateGuard.CaptureConfirmedClientBaselineXml(act.MapId, holderKind, holderId, domain, act.XmlPayload);
        }
        return true;
    }

    public static bool EmitStateAction(
        bool isClient,
        int mapId,
        ColonyStateActionKind kind,
        int targetId,
        int intParam,
        string defName,
        string xml = "") =>
        ColonyStateSync.EmitStateAction(isClient, mapId, kind, targetId, intParam, defName, xml);

    // ==================== ARCH-U8: Pawn Appearance Window Codec & Binding ====================

    public static string EncodePawnAppearancePayload(
        byte nameKind,
        string firstOrSingle,
        string nick,
        string last,
        string hairDefName,
        Color hairColor)
    {
        using var ms = new MemoryStream(128);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write(nameKind);
            w.Write(firstOrSingle ?? string.Empty);
            w.Write(nick ?? string.Empty);
            w.Write(last ?? string.Empty);
            w.Write(hairDefName ?? string.Empty);
            w.Write(hairColor.r);
            w.Write(hairColor.g);
            w.Write(hairColor.b);
            w.Write(hairColor.a);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    public static bool TryDecodePawnAppearancePayload(
        string payload,
        out byte nameKind,
        out string firstOrSingle,
        out string nick,
        out string last,
        out string hairDefName,
        out Color hairColor)
    {
        nameKind = 0;
        firstOrSingle = string.Empty;
        nick = string.Empty;
        last = string.Empty;
        hairDefName = string.Empty;
        hairColor = Color.white;
        if (string.IsNullOrWhiteSpace(payload)) return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(payload); }
        catch (Exception faultEx8) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch8", faultEx8); return false; }

        try
        {
            using var ms = new MemoryStream(raw);
            using var r = new BinaryReader(ms, System.Text.Encoding.UTF8);
            byte ver = r.ReadByte();
            if (ver != 1) return false;
            nameKind = r.ReadByte();
            if (nameKind > 2) return false;
            firstOrSingle = r.ReadString();
            nick = r.ReadString();
            last = r.ReadString();
            hairDefName = r.ReadString();
            float cr = r.ReadSingle();
            float cg = r.ReadSingle();
            float cb = r.ReadSingle();
            float ca = r.ReadSingle();
            if (float.IsNaN(cr) || float.IsNaN(cg) || float.IsNaN(cb) || float.IsNaN(ca))
                return false;
            hairColor = new Color(cr, cg, cb, ca);
            return ms.Position == ms.Length;
        }
        catch (Exception faultEx10)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch10", faultEx10);
            return false;
        }
    }

    internal static Pawn? TryExtractUniqueBoundPawn(Window? window)
    {
        if (window == null) return null;
        var fields = GetPawnFields(window.GetType());
        Pawn? found = null;
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(window) is not Pawn p) continue;
            if (found == null) found = p;
            else if (!ReferenceEquals(found, p)) return null;
        }
        return found;
    }

    internal static ThingWithComps? TryExtractUniqueBoundThingWithComps(Window? window)
    {
        if (window == null) return null;
        var fields = GetThingOrCompFields(window.GetType());
        ThingWithComps? found = null;
        for (int i = 0; i < fields.Length; i++)
        {
            object? val = fields[i].GetValue(window);
            ThingWithComps? twc = val as ThingWithComps ?? (val as ThingComp)?.parent;
            if (twc == null || twc is Pawn) continue;
            if (found == null) found = twc;
            else if (!ReferenceEquals(found, twc)) return null;
        }
        return found;
    }

    internal static WorldObject? TryExtractUniqueBoundWorldObject(Window? window)
    {
        if (window == null) return null;
        var winType = window.GetType();
        if (HasTransferableOneWayListField(winType)) return null;
        var fields = GetWorldObjectFields(winType);
        WorldObject? anyFound = null;
        WorldObject? nonCoreFound = null;
        bool hasCoreWorldObject = false;
        for (int i = 0; i < fields.Length; i++)
        {
            object? val = fields[i].GetValue(window);
            WorldObject? wo = val as WorldObject ?? (val as WorldObjectComp)?.parent;
            if (wo == null) continue;
            if (anyFound == null) anyFound = wo;
            else if (!ReferenceEquals(anyFound, wo)) return null;
            if (ThingScribeSerializer.IsNonCoreModType(wo.GetType()))
                nonCoreFound = wo;
            else
                hasCoreWorldObject = true;
        }
        if (hasCoreWorldObject) return null;
        return nonCoreFound;
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        if (act.Kind == ColonyStateActionKind.ModGlobalComponentScribe)
            return TryApplyGlobalComponentScribe(act, isHost, sourcePeerId);

        if (act.Kind != ColonyStateActionKind.PawnAppearanceWindowSync) return false;
        if (act.MapId < 0 || act.TargetId < 0) return false;
        if (!TryDecodePawnAppearancePayload(
                act.XmlPayload,
                out byte nameKind,
                out string firstOrSingle,
                out string nick,
                out string last,
                out string hairDefName,
                out Color hairColor))
        {
            return false;
        }

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;
        if (ColonyStateSync.FindThingOnMap(map, act.TargetId) is not Pawn pawn) return false;
        if (isHost && sourcePeerId > 0 && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, pawn))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }

        if (nameKind == 1 && !string.IsNullOrEmpty(firstOrSingle))
        {
            pawn.Name = new NameSingle(firstOrSingle);
        }
        else if (nameKind == 2 && !string.IsNullOrEmpty(firstOrSingle) && !string.IsNullOrEmpty(last))
        {
            pawn.Name = new NameTriple(firstOrSingle, nick, last);
        }

        if (pawn.story != null)
        {
            if (!string.IsNullOrEmpty(hairDefName))
            {
                var hd = DefDatabase<HairDef>.GetNamedSilentFail(hairDefName);
                if (hd != null) pawn.story.hairDef = hd;
            }
            pawn.story.HairColor = hairColor;
        }

        pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        return true;
    }

    internal readonly record struct FactionRelationEntry(
        int OtherFactionLoadId,
        int BaseGoodwill,
        FactionRelationKind Kind);

    internal readonly record struct FactionMetaPayload(
        string Name,
        Color Color,
        string FactionDefName,
        byte LeaderNameKind,
        string LeaderFirst,
        string LeaderNick,
        string LeaderLast,
        IReadOnlyList<FactionRelationEntry> Relations);

    internal static string EncodeFactionMetaPayload(string name, Color color)
    {
        using var ms = new MemoryStream(64);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write(name ?? string.Empty);
            w.Write(color.r);
            w.Write(color.g);
            w.Write(color.b);
            w.Write(color.a);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static string EncodeFactionMetaPayload(in FactionMetaPayload meta)
    {
        var rels = meta.Relations ?? Array.Empty<FactionRelationEntry>();
        int count = Math.Min(rels.Count, MaxFactionRelationsPerPayload);
        using var ms = new MemoryStream(128 + count * 9);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)2);
            w.Write(meta.Name ?? string.Empty);
            w.Write(meta.Color.r);
            w.Write(meta.Color.g);
            w.Write(meta.Color.b);
            w.Write(meta.Color.a);
            w.Write(meta.FactionDefName ?? string.Empty);
            w.Write(meta.LeaderNameKind);
            w.Write(meta.LeaderFirst ?? string.Empty);
            w.Write(meta.LeaderNick ?? string.Empty);
            w.Write(meta.LeaderLast ?? string.Empty);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                w.Write(rels[i].OtherFactionLoadId);
                w.Write(Math.Clamp(rels[i].BaseGoodwill, -100, 100));
                w.Write((byte)rels[i].Kind);
            }
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    internal static bool TryDecodeFactionMetaPayload(string payload, out string name, out Color color)
    {
        name = string.Empty;
        color = Color.white;
        if (!TryDecodeFactionMetaPayload(payload, out FactionMetaPayload meta))
            return false;
        name = meta.Name;
        color = meta.Color;
        return true;
    }

    internal static bool TryDecodeFactionMetaPayload(string payload, out FactionMetaPayload meta)
    {
        meta = default;
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > ColonyStateProtocol.MaxXmlBytes / 2)
            return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(payload); }
        catch (Exception faultEx9) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch9", faultEx9); return false; }

        try
        {
            using var ms = new MemoryStream(raw);
            using var r = new BinaryReader(ms, System.Text.Encoding.UTF8);
            byte ver = r.ReadByte();
            if (ver != 1 && ver != 2) return false;
            string name = r.ReadString();
            float cr = r.ReadSingle();
            float cg = r.ReadSingle();
            float cb = r.ReadSingle();
            float ca = r.ReadSingle();
            if (!float.IsFinite(cr) || !float.IsFinite(cg) || !float.IsFinite(cb) || !float.IsFinite(ca))
                return false;
            var color = new Color(cr, cg, cb, ca);

            if (ver == 1)
            {
                if (ms.Position != ms.Length) return false;
                meta = new FactionMetaPayload(
                    name,
                    color,
                    string.Empty,
                    0,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    Array.Empty<FactionRelationEntry>());
                return true;
            }

            string defName = r.ReadString();
            byte leaderKind = r.ReadByte();
            if (leaderKind > 2) return false;
            string leaderFirst = r.ReadString();
            string leaderNick = r.ReadString();
            string leaderLast = r.ReadString();
            int relCount = r.ReadInt32();
            if (relCount < 0 || relCount > MaxFactionRelationsPerPayload) return false;
            var rels = relCount == 0 ? Array.Empty<FactionRelationEntry>() : new FactionRelationEntry[relCount];
            for (int i = 0; i < relCount; i++)
            {
                int otherId = r.ReadInt32();
                int goodwill = r.ReadInt32();
                byte kindByte = r.ReadByte();
                if (kindByte > (byte)FactionRelationKind.Ally) return false;
                if (goodwill < -100 || goodwill > 100) return false;
                rels[i] = new FactionRelationEntry(otherId, goodwill, (FactionRelationKind)kindByte);
            }
            if (ms.Position != ms.Length) return false;

            meta = new FactionMetaPayload(
                name,
                color,
                defName,
                leaderKind,
                leaderFirst,
                leaderNick,
                leaderLast,
                rels);
            return true;
        }
        catch (Exception faultEx11)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "UniversalConfigDialogRelay.Catch11", faultEx11);
            return false;
        }
    }

    private static bool TryApplyGlobalComponentScribe(in ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        // Scope: 0=GameComponent, 1=WorldComponent, 2=MapComponent, 3=WorldObject,
        //        4=PlaySettings.useWorkPriorities, 5=FactionMeta, 6=WindowIncident, 7=WindowDropPod/Spawn, 8=WindowLaunchThingsOfType
        if (RestrictedConfigCatalog.IsNonConfigModGlobalScope(act.IntParam))
            return UniversalWindowSideEffectRelay.TryApplySideEffectScope(act, isHost);

        switch (act.IntParam)
        {
            case (int)ModGlobalComponentScope.PlaySettingsUseWorkPriorities:
            {
                if (Current.Game?.playSettings == null) return false;
                ColonyStateSync.ApplyUseWorkPriorities(Current.Game.playSettings, act.TargetId != 0);
                return true;
            }
            case (int)ModGlobalComponentScope.FactionMeta:
            {
                if (act.TargetId < 0) return false;
                if (!TryDecodeFactionMetaPayload(act.XmlPayload, out FactionMetaPayload meta))
                    return false;
                var factions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
                if (factions == null) return false;
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f != null && f.loadID == act.TargetId)
                    {
                        ApplyFactionMetaToLive(f, meta, factions);
                        return true;
                    }
                }
                return false;
            }
        }

        if (!GenericITabCompSync.TryDecodeThingCompXmlPayload(act.XmlPayload, out string typeFullName, out string diffXml))
            return false;
        if (act.IntParam != 3 && !LocalUiScribeFilter.StripLocalUiFieldsFromDiff(diffXml, out diffXml))
            return true;

        Map? mapCtx = act.IntParam == 2 ? ColonyStateSync.FindMap(act.MapId) : null;
        IExposable? targetExposable;
        if (act.IntParam == 3)
        {
            var worldObject = EntityLookup.FindUniqueWorldObject(act.TargetId);
            if (worldObject == null || worldObject.GetType().FullName != typeFullName ||
                !ThingScribeSerializer.IsNonCoreModType(worldObject.GetType())) return false;
            targetExposable = worldObject;
        }
        else
        {
            targetExposable = ComponentIdentity.ResolveModComponent(act.IntParam, mapCtx, typeFullName);
            if (targetExposable == null) return false;
        }
        if (!isHost && act.IntParam != 3 &&
            OpenComponentSnapshots(act.IntParam, act.MapId, typeFullName, targetExposable) is { } snapshots)
        {
            if (!GenericITabCompSync.TryMergeEdit(act, false, sourcePeerId, typeFullName, snapshots[^1].BeforeXml,
                    diffXml, out var authoritative)) return false;
            return RebaseComponentWindows(snapshots, authoritative, mapCtx);
        }
        if (!ThingScribeSerializer.TrySerializeExposable(targetExposable, out string liveXml)) return false;
        if (isHost && sourcePeerId > 0 &&
            (DynamicDefinitionLifecycle.IsManaged(targetExposable) ||
             !MirrorPartialStateGuard.ValidateHostGlobalComponentWrite(sourcePeerId, targetExposable, liveXml, diffXml)))
        {
            GenericITabCompSync.SendUnicastCompOrHediffCorrection(act, sourcePeerId, typeFullName, liveXml);
            return false;
        }
        if (!GenericITabCompSync.TryMergeEdit(act, isHost, sourcePeerId, typeFullName, liveXml, diffXml, out string mergedXml)) return false;
        if (isHost && sourcePeerId > 0 &&
            !MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(sourcePeerId, liveXml, mergedXml, mapCtx))
        {
            GenericITabCompSync.SendUnicastCompOrHediffCorrection(act, sourcePeerId, typeFullName, liveXml);
            return false;
        }
        if (string.Equals(liveXml, mergedXml, StringComparison.Ordinal)) return true;
        bool applied = act.IntParam == 3
            ? ThingScribeSerializer.TryRefreshExposableInPlace(targetExposable, mergedXml, mapCtx)
            : ClientSyncApplier.TryRefreshModComponentPreservingGizmos(targetExposable, mergedXml, mapCtx);
        if (applied && isHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(
                act.IntParam == 2 ? mapCtx : null,
                act.IntParam == 3 ? MapSubstateKind.WorldObjects : MapSubstateKind.ModComponents);
        }
        return applied;
    }

    internal static bool DispatchWindowCloseForTest(Window? window, bool isClient)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || window == null) return false;
        for (int i = 0; i < CloseHandlers.Count; i++)
        {
            if (CloseHandlers[i](window, isClient))
                return true;
        }
        return false;
    }

    internal static void ResetForTest()
    {
        CloseHandlersByKey.Clear();
        CloseHandlers.Clear();
        ExposableResolvers.Clear();
        ExposableOpenHashes.Clear();
        LastConfigHash.Clear();
        ConfigRevisions.Clear();
        TestEmitOverride = null;
        ActiveTrackedWindows.Clear();
        UniversalWindowSideEffectRelay.ResetForTest();
        _patched = false;
    }

    internal static void ApplyFactionMetaToLive(Faction f, in FactionMetaPayload meta, IReadOnlyList<Faction>? allFactions = null)
    {
        Color prevColor = f.color ?? (f.def != null ? f.Color : Color.white);
        string prevDefName = f.def?.defName ?? string.Empty;

        f.Name = meta.Name;
        f.color = meta.Color;
        bool visualChanged = !ColorsBitEqual(prevColor, meta.Color);

        if (!string.IsNullOrEmpty(meta.FactionDefName) &&
            !string.Equals(prevDefName, meta.FactionDefName, StringComparison.Ordinal))
        {
            var newDef = DefDatabase<FactionDef>.GetNamedSilentFail(meta.FactionDefName);
            if (newDef != null)
            {
                f.def = newDef;
                visualChanged = true;
            }
        }

        if (f.leader != null && meta.LeaderNameKind != 0)
        {
            if (meta.LeaderNameKind == 1 && !string.IsNullOrEmpty(meta.LeaderFirst))
            {
                f.leader.Name = new NameSingle(meta.LeaderFirst);
            }
            else if (meta.LeaderNameKind == 2 && !string.IsNullOrEmpty(meta.LeaderFirst) && !string.IsNullOrEmpty(meta.LeaderLast))
            {
                f.leader.Name = new NameTriple(meta.LeaderFirst, meta.LeaderNick, meta.LeaderLast);
            }
        }

        if (meta.Relations is { Count: > 0 } && allFactions != null)
        {
            for (int i = 0; i < meta.Relations.Count; i++)
            {
                var relEntry = meta.Relations[i];
                if (relEntry.OtherFactionLoadId == f.loadID) continue;
                Faction? other = null;
                for (int j = 0; j < allFactions.Count; j++)
                {
                    if (allFactions[j] != null && allFactions[j].loadID == relEntry.OtherFactionLoadId)
                    {
                        other = allFactions[j];
                        break;
                    }
                }
                if (other == null) continue;

                int clampedGoodwill = Math.Clamp(relEntry.BaseGoodwill, -100, 100);
                var relAB = FindDirectFactionRelation(f, other);
                if (relAB != null)
                {
                    relAB.baseGoodwill = clampedGoodwill;
                    relAB.kind = relEntry.Kind;
                }
                var relBA = FindDirectFactionRelation(other, f);
                if (relBA != null)
                {
                    relBA.baseGoodwill = clampedGoodwill;
                    relBA.kind = relEntry.Kind;
                }
            }
        }

        if (visualChanged && SettlementCachedMatField != null)
        {
            var settlements = Current.Game?.World?.worldObjects?.Settlements;
            if (settlements != null)
            {
                for (int i = 0; i < settlements.Count; i++)
                {
                    var s = settlements[i];
                    if (s != null && ReferenceEquals(s.Faction, f))
                    {
                        SettlementCachedMatField.SetValue(s, null);
                    }
                }
            }
        }
    }

    private static void WindowStack_Add_Postfix(Window __0)
    {
        if (__0 == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool isReadyMirrorClient = MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady;
        if (!isReadyMirrorClient && !ColonyStateSync.CanBroadcastFromHost) return;
        var winType = __0.GetType();
        if (winType.Assembly == typeof(UniversalConfigDialogRelay).Assembly) return;
        if (isReadyMirrorClient)
        {
            TryCaptureSpectatorExposableSnapshot(__0);
        }
        CaptureExposableOpenBaseline(__0);
        if (__0 is Dialog_NamePawn)
        {
            RenameAndAnimalSync.CaptureNamePawnSnapshot(__0);
        }
        if (__0 is Dialog_InfoCard infoCard)
        {
            TrySnapshotInfoCardGuilt(infoCard);
            return;
        }
        if (__0 is Dialog_BillConfig)
        {
            SnapshotGlobalPanel(__0);
            return;
        }
        if (!ThingScribeSerializer.IsNonCoreModType(winType)) return;
        if (typeof(ImmediateWindow).IsAssignableFrom(winType) ||
            typeof(FloatMenu).IsAssignableFrom(winType) ||
            typeof(Dialog_NodeTree).IsAssignableFrom(winType) ||
            typeof(Dialog_MessageBox).IsAssignableFrom(winType) ||
            typeof(Dialog_Slider).IsAssignableFrom(winType) ||
            UniversalTransferableRelay.IsRegisteredCargoWindow(winType) ||
            (isReadyMirrorClient && UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(winType)))
            return;

        // ARCH-U17: Non-core MainTabWindow -> snapshot stateful global/world/map components + Research + PlaySettings
        if (typeof(MainTabWindow).IsAssignableFrom(winType))
        {
            SnapshotGlobalPanel(__0);
            return;
        }

        if (__0.layer != WindowLayer.Dialog) return;
        if (!IsEligibleBoundPawnWindow(winType)) return;
        if (ColonyStateSync.FindChoiceLetterField(__0) != null) return;
        SnapshotEntityAndGlobalDialog(__0);
    }

    internal static void TrackDialogOpenForTest(Window window) => SnapshotEntityAndGlobalDialog(window);

    internal static void TrackInfoCardOpenForTest(Dialog_InfoCard infoCard) => TrySnapshotInfoCardGuilt(infoCard);

    private static void TrySnapshotInfoCardGuilt(Dialog_InfoCard infoCard)
    {
        if (InfoCardThingField?.GetValue(infoCard) is Pawn { guilt: not null } pawn)
        {
            InfoCardGuiltSnapshots.Remove(infoCard);
            InfoCardGuiltSnapshots.Add(infoCard, new InfoCardGuiltSnapshot(pawn, pawn.guilt.awaitingExecution));
        }
    }

    private static void FlushInfoCardGuiltDiff(Window window, bool isClient, bool advanceBaseline)
    {
        if (!InfoCardGuiltSnapshots.TryGetValue(window, out var icSnap)) return;
        if (icSnap.Pawn.guilt == null || icSnap.Pawn.guilt.awaitingExecution == icSnap.AwaitingExecution) return;
        int mapId = icSnap.Pawn.MapHeld?.uniqueID ?? -1;
        bool sent = EmitStateAction(
            isClient,
            mapId,
            ColonyStateActionKind.PawnMedicalCareUpdate,
            icSnap.Pawn.thingIDNumber,
            icSnap.Pawn.guilt.awaitingExecution ? 1 : 0,
            "awaitingExecution",
            string.Empty);
        if (sent && advanceBaseline)
            icSnap.AwaitingExecution = icSnap.Pawn.guilt.awaitingExecution;
    }

    private static PawnWindowSnapshot CapturePawnWindowSnapshot(Window window, Pawn pawn)
    {
        var comps = ExposableDiffSession.CaptureThingComps(pawn, nonCoreOnly: true);
        var hediffs = ExposableDiffSession.CapturePawnHediffs(pawn, nonCoreOnly: true);
        var snap = new PawnWindowSnapshot(
            pawn.Map.uniqueID,
            pawn.thingIDNumber,
            EncodePawnAppearanceFromPawn(pawn),
            comps,
            hediffs);
        PawnWindowSnapshots.Remove(window);
        PawnWindowSnapshots.Add(window, snap);
        return snap;
    }

    internal static void EnsureTrackedBoundPawnCurrent(Window? window, bool isClient)
    {
        if (window == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!PawnWindowSnapshots.TryGetValue(window, out var snap)) return;

        var currentPawn = TryExtractUniqueBoundPawn(window);
        if (currentPawn == null || !currentPawn.Spawned || currentPawn.Map == null)
            return;

        if (currentPawn.Map.uniqueID == snap.MapId && currentPawn.thingIDNumber == snap.PawnId)
            return;

        FlushPawnWindowDiff(snap, isClient, advanceBaseline: false);
        CapturePawnWindowSnapshot(window, currentPawn);
    }

    private static void SnapshotEntityAndGlobalDialog(Window window)
    {
        // 1. ARCH-U8 + ARCH-U15: Unique bound Pawn (appearance + non-core ThingComps + non-core Hediffs)
        var pawn = TryExtractUniqueBoundPawn(window);
        if (pawn != null && pawn.Spawned && pawn.Map != null)
        {
            CapturePawnWindowSnapshot(window, pawn);
            TrackActiveWindow(window);
        }
        else
        {
            // 2. ARCH-U15: Unique bound non-Pawn ThingWithComps / ThingComp -> snapshot ThingComps
            var thing = TryExtractUniqueBoundThingWithComps(window);
            if (thing != null && thing.Spawned && thing.Map != null && thing.AllComps != null && thing.AllComps.Count > 0)
            {
                var comps = ExposableDiffSession.CaptureThingComps(thing, nonCoreOnly: false);
                if (comps.Count > 0)
                {
                    ThingWindowSnapshots.Remove(window);
                    ThingWindowSnapshots.Add(window, new ThingWindowSnapshot(thing.Map.uniqueID, thing.thingIDNumber, comps));
                    TrackActiveWindow(window);
                }
            }
            else
            {
                // 3. ARCH-U15: Unique bound non-core WorldObject -> snapshot Exposable XML
                var wo = TryExtractUniqueBoundWorldObject(window);
                if (wo != null && ThingScribeSerializer.TrySerializeExposable(wo, out string woXml))
                {
                    WorldObjectWindowSnapshots.Remove(window);
                    WorldObjectWindowSnapshots.Add(window, new WorldObjectWindowSnapshot(
                        wo.ID,
                        wo.GetType().FullName ?? wo.GetType().Name,
                        wo.GetType().Name,
                        woXml));
                    TrackActiveWindow(window);
                }
            }
        }

        // 4. M2 + ARCH-U17: Always also snapshot stateful global/world/map components alongside entity snapshots
        // so hybrid Pawn+Global dialogs (e.g. spellforge/progression UIs mutating both a Pawn's ThingComp and a
        // global GameComponent) emit both non-overlapping diffs cleanly without dropping global mutations.
        SnapshotGlobalPanel(window);
    }

    private static void WindowStack_TryRemove_Postfix(Window window, bool __result)
    {
        if (!__result || MirrorSyncRuntime.IsApplyingRemote || window == null) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;

        UntrackActiveWindow(window);

        for (int i = 0; i < CloseHandlers.Count; i++)
        {
            if (CloseHandlers[i](window, isClient))
            {
                PawnWindowSnapshots.Remove(window);
                ThingWindowSnapshots.Remove(window);
                WorldObjectWindowSnapshots.Remove(window);
                GlobalPanelWindowSnapshots.Remove(window);
                return;
            }
        }

        FlushTrackedWindowDiffs(window, isClient, advanceBaseline: false);
        PawnWindowSnapshots.Remove(window);
        ThingWindowSnapshots.Remove(window);
        WorldObjectWindowSnapshots.Remove(window);
        GlobalPanelWindowSnapshots.Remove(window);
        InfoCardGuiltSnapshots.Remove(window);
    }

    internal static bool IsWindowTracked(Window? window) =>
        window != null &&
        (PawnWindowSnapshots.TryGetValue(window, out _) ||
         ThingWindowSnapshots.TryGetValue(window, out _) ||
         WorldObjectWindowSnapshots.TryGetValue(window, out _) ||
         GlobalPanelWindowSnapshots.TryGetValue(window, out _) ||
         InfoCardGuiltSnapshots.TryGetValue(window, out _));

    internal static void FlushTrackedWindowDiffs(Window? window, bool advanceBaseline)
    {
        if (window == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost)
        {
            if (TestEmitOverride == null) return;
            isClient = true;
        }

        FlushTrackedWindowDiffs(window, isClient, advanceBaseline);
    }

    internal static void FlushAllActiveTrackedWindowDiffs(bool advanceBaseline = true)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || ActiveTrackedWindows.Count == 0)
            return;

        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win) || win == null || !IsWindowTracked(win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            FlushTrackedWindowDiffs(win, advanceBaseline);
        }
    }

    private static void FlushTrackedWindowDiffs(Window window, bool isClient, bool advanceBaseline)
    {
        if (isClient && Sync.CoopPresenceManager.IsLocalSpectator)
            return;
        if (isClient && UniversalWindowSideEffectRelay.ConsumeBlockedMirrorAuthoritativeQuestGen(window))
        {
            if (GlobalPanelWindowSnapshots.TryGetValue(window, out var rollbackSnap))
            {
                for (int i = 0; i < rollbackSnap.Components.Count; i++)
                {
                    var cSnap = rollbackSnap.Components[i];
                    if (ThingScribeSerializer.TrySerializeExposable(cSnap.Instance, out string curXml) &&
                        !string.Equals(curXml, cSnap.BeforeXml, StringComparison.Ordinal))
                    {
                        var targetMap = cSnap.Scope == 2 ? ColonyStateSync.FindMap(cSnap.MapId) : null;
                        ClientSyncApplier.TryRefreshModComponentPreservingGizmos(cSnap.Instance, cSnap.BeforeXml, targetMap);
                    }
                }
            }
            return;
        }
        EnsureTrackedBoundPawnCurrent(window, isClient);
        // Flush global/world/map components (e.g. dynamic Def registries such as GameComponent_Spellforge)
        // BEFORE Pawn/Thing/WorldObject snapshots so LookMode.Def references resolve on Host.
        if (GlobalPanelWindowSnapshots.TryGetValue(window, out var gSnap))
        {
            FlushGlobalPanelDiff(gSnap, isClient, advanceBaseline);
        }

        if (PawnWindowSnapshots.TryGetValue(window, out var snap))
        {
            FlushPawnWindowDiff(snap, isClient, advanceBaseline);
        }
        else if (ThingWindowSnapshots.TryGetValue(window, out var tSnap))
        {
            FlushThingWindowDiff(tSnap, isClient, advanceBaseline);
        }
        else if (WorldObjectWindowSnapshots.TryGetValue(window, out var woSnap))
        {
            FlushWorldObjectWindowDiff(woSnap, isClient, advanceBaseline);
        }

        FlushInfoCardGuiltDiff(window, isClient, advanceBaseline);
    }

    internal static void SimulateModWindowGuiFrameForTest(Window modWindow, Action guiCallback) =>
        UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(modWindow, guiCallback);

    internal static bool InvokeGenSpawnPrefixForTest(
        Thing newThing,
        IntVec3 loc,
        Map map,
        Rot4 rot,
        WipeMode wipeMode,
        bool forbidLeavings,
        out Thing result) =>
        UniversalWindowSideEffectRelay.InvokeGenSpawnPrefixForTest(newThing, loc, map, rot, wipeMode, forbidLeavings, out result);

    internal static bool InvokeLaunchThingsPrefixForTest(ThingDef resDef, int debt, Map map, TradeShip? trader = null) =>
        UniversalWindowSideEffectRelay.InvokeLaunchThingsPrefixForTest(resDef, debt, map, trader);

    private static void FlushPawnWindowDiff(PawnWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var map = ColonyStateSync.FindMap(snap.MapId);
        if (map == null || ColonyStateSync.FindThingOnMap(map, snap.PawnId) is not Pawn pawn || !pawn.Spawned)
            return;

        string afterAppearance = EncodePawnAppearanceFromPawn(pawn);
        if (!string.Equals(snap.AppearancePayload, afterAppearance, StringComparison.Ordinal))
        {
            bool sent = EmitStateAction(
                isClient,
                snap.MapId,
                ColonyStateActionKind.PawnAppearanceWindowSync,
                snap.PawnId,
                0,
                pawn.def?.defName ?? string.Empty,
                afterAppearance);
            if (sent)
            {
                if (isClient)
                    MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
                if (advanceBaseline)
                    snap.AppearancePayload = afterAppearance;
            }
        }

        ExposableDiffSession.FlushThingCompsDiff(snap.MapId, pawn, snap.Comps, isClient, advanceBaseline, nonCoreOnlyOnPawn: true);
        ExposableDiffSession.FlushPawnHediffsDiff(snap.MapId, pawn, snap.Hediffs, isClient, advanceBaseline, detectAddedNonCoreHediffs: true);
    }

    private static void FlushThingWindowDiff(ThingWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var map = ColonyStateSync.FindMap(snap.MapId);
        if (map == null || ColonyStateSync.FindThingOnMap(map, snap.ThingId) is not ThingWithComps thing || !thing.Spawned)
            return;

        ExposableDiffSession.FlushThingCompsDiff(snap.MapId, thing, snap.Comps, isClient, advanceBaseline, nonCoreOnlyOnPawn: false);
    }

    private static void FlushWorldObjectWindowDiff(WorldObjectWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        var matched = EntityLookup.FindUniqueWorldObject(snap.WorldObjectId);
        if (matched == null || matched.GetType().FullName != snap.TypeFullName) return;
        if (!ThingScribeSerializer.TrySerializeExposable(matched, out string afterXml)) return;
        if (string.Equals(snap.BeforeXml, afterXml, StringComparison.Ordinal)) return;
        if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(snap.BeforeXml, afterXml, out string diffXml)) return;

        string encoded = GenericITabCompSync.EncodeThingCompXmlPayload(snap.TypeFullName, diffXml);
        if (encoded.Length > ColonyStateProtocol.MaxXmlBytes / 2) return;

        bool sent = EmitStateAction(
            isClient,
            -1,
            ColonyStateActionKind.ModGlobalComponentScribe,
            snap.WorldObjectId,
            3, // WorldObject scope
            snap.ShortName,
            encoded);
        if (sent && advanceBaseline)
            snap.BeforeXml = afterXml;
    }

    private static void SnapshotGlobalPanel(Window window)
    {
        var curMap = Current.Game?.CurrentMap;
        int curMapId = curMap?.uniqueID ?? -1;
        var comps = ExposableDiffSession.CaptureGlobalComps(curMap);

        var factions = new List<FactionSnap>();
        var allFactions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
        if (allFactions != null)
        {
            for (int i = 0; i < allFactions.Count; i++)
            {
                var f = allFactions[i];
                if (f == null) continue;
                factions.Add(BuildFactionSnap(f, allFactions));
            }
        }

        string researchDef = Current.Game?.researchManager?.GetProject()?.defName ?? string.Empty;
        bool useWorkPrio = Current.Game?.playSettings?.useWorkPriorities ?? false;

        GlobalPanelWindowSnapshots.Remove(window);
        GlobalPanelWindowSnapshots.Add(window, new GlobalPanelWindowSnapshot(curMapId, researchDef, useWorkPrio, comps, factions));
        TrackActiveWindow(window);
    }

    internal static void SnapshotGlobalPanelForTest(Window window) => SnapshotGlobalPanel(window);

    private static bool ColorsBitEqual(Color a, Color b)
    {
        return BitConverter.SingleToInt32Bits(a.r) == BitConverter.SingleToInt32Bits(b.r) &&
               BitConverter.SingleToInt32Bits(a.g) == BitConverter.SingleToInt32Bits(b.g) &&
               BitConverter.SingleToInt32Bits(a.b) == BitConverter.SingleToInt32Bits(b.b) &&
               BitConverter.SingleToInt32Bits(a.a) == BitConverter.SingleToInt32Bits(b.a);
    }

    private static void FlushGlobalPanelDiff(GlobalPanelWindowSnapshot snap, bool isClient, bool advanceBaseline)
    {
        string afterResearch = Current.Game?.researchManager?.GetProject()?.defName ?? string.Empty;
        if (!string.Equals(snap.ResearchDefName, afterResearch, StringComparison.Ordinal))
        {
            if (EmitStateAction(isClient, -1, ColonyStateActionKind.ResearchProject, -1, 0, afterResearch) && advanceBaseline)
                snap.ResearchDefName = afterResearch;
        }

        var playSettings = Current.Game?.playSettings;
        if (playSettings != null && playSettings.useWorkPriorities != snap.UseWorkPriorities)
        {
            bool sentPlay = EmitStateAction(
                isClient,
                -1,
                ColonyStateActionKind.PlaySettingsToggleSync,
                0,
                ColonyStateSync.PackPlaySettingsFlags(playSettings),
                string.Empty);
            if (sentPlay && advanceBaseline)
                snap.UseWorkPriorities = playSettings.useWorkPriorities;
        }

        for (int i = 0; i < snap.Components.Count; i++)
        {
            var cSnap = snap.Components[i];
            if (!cSnap.TryBuildEdit(out string afterXml, out string encoded)) continue;

            bool sentComp = EmitStateAction(
                isClient,
                cSnap.MapId,
                ColonyStateActionKind.ModGlobalComponentScribe,
                0,
                cSnap.Scope,
                cSnap.ShortName,
                encoded);
            if (sentComp && advanceBaseline)
                cSnap.BeforeXml = afterXml;
        }

        if (snap.Factions.Count > 0)
        {
            var allFactions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
            if (allFactions != null)
            {
                for (int i = 0; i < snap.Factions.Count; i++)
                {
                    var fSnap = snap.Factions[i];
                    Faction? live = null;
                    for (int j = 0; j < allFactions.Count; j++)
                    {
                        var cand = allFactions[j];
                        if (cand != null && cand.loadID == fSnap.LoadId)
                        {
                            live = cand;
                            break;
                        }
                    }
                    if (live == null) continue;

                    var curSnap = BuildFactionSnap(live, allFactions);
                    var changedRels = CollectChangedFactionRelations(fSnap.Relations, curSnap.Relations);
                    bool metaSame =
                        string.Equals(fSnap.Name, curSnap.Name, StringComparison.Ordinal) &&
                        ColorsBitEqual(fSnap.Color, curSnap.Color) &&
                        string.Equals(fSnap.FactionDefName, curSnap.FactionDefName, StringComparison.Ordinal) &&
                        fSnap.LeaderNameKind == curSnap.LeaderNameKind &&
                        string.Equals(fSnap.LeaderFirst, curSnap.LeaderFirst, StringComparison.Ordinal) &&
                        string.Equals(fSnap.LeaderNick, curSnap.LeaderNick, StringComparison.Ordinal) &&
                        string.Equals(fSnap.LeaderLast, curSnap.LeaderLast, StringComparison.Ordinal) &&
                        changedRels.Count == 0;
                    if (metaSame)
                    {
                        continue;
                    }

                    var metaPayload = new FactionMetaPayload(
                        curSnap.Name,
                        curSnap.Color,
                        curSnap.FactionDefName,
                        curSnap.LeaderNameKind,
                        curSnap.LeaderFirst,
                        curSnap.LeaderNick,
                        curSnap.LeaderLast,
                        changedRels);
                    string payload = EncodeFactionMetaPayload(metaPayload);
                    bool sentFaction = EmitStateAction(
                        isClient,
                        -1,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        fSnap.LoadId,
                        5, // FactionMeta scope
                        "FactionMeta",
                        payload);
                    if (!sentFaction)
                        continue;

                    // Synchronize symmetric relation baseline on counterpart FactionSnap so changing
                    // relation(A,B) emits one Scope=5 packet instead of echoing from B as well.
                    if (changedRels.Count > 0)
                    {
                        for (int r = 0; r < changedRels.Count; r++)
                        {
                            SyncCounterpartRelationBaseline(snap.Factions, fSnap.LoadId, changedRels[r]);
                        }
                    }

                    if (advanceBaseline)
                    {
                        fSnap.Name = curSnap.Name;
                        fSnap.Color = curSnap.Color;
                        fSnap.FactionDefName = curSnap.FactionDefName;
                        fSnap.LeaderNameKind = curSnap.LeaderNameKind;
                        fSnap.LeaderFirst = curSnap.LeaderFirst;
                        fSnap.LeaderNick = curSnap.LeaderNick;
                        fSnap.LeaderLast = curSnap.LeaderLast;
                        fSnap.Relations = curSnap.Relations;
                    }
                }
            }
        }
    }

    private static FactionSnap BuildFactionSnap(Faction f, IReadOnlyList<Faction> allFactions)
    {
        Color fColor = f.color ?? (f.def != null ? f.Color : Color.white);
        string defName = f.def?.defName ?? string.Empty;
        byte leaderKind = 0;
        string lFirst = string.Empty, lNick = string.Empty, lLast = string.Empty;
        if (f.leader?.Name is NameSingle ns)
        {
            leaderKind = 1;
            lFirst = ns.Name ?? string.Empty;
        }
        else if (f.leader?.Name is NameTriple nt)
        {
            leaderKind = 2;
            lFirst = nt.First ?? string.Empty;
            lNick = nt.Nick ?? string.Empty;
            lLast = nt.Last ?? string.Empty;
        }

        var rels = new List<FactionRelationEntry>();
        if (FactionRelationsField?.GetValue(f) is List<FactionRelation> rawRels)
        {
            for (int i = 0; i < rawRels.Count; i++)
            {
                var rel = rawRels[i];
                var other = rel?.other;
                if (rel == null || other == null || ReferenceEquals(other, f) || other.loadID == f.loadID) continue;
                rels.Add(new FactionRelationEntry(other.loadID, Math.Clamp(rel.baseGoodwill, -100, 100), rel.kind));
            }
        }

        return new FactionSnap(f.loadID, f.Name ?? string.Empty, fColor, defName, leaderKind, lFirst, lNick, lLast, rels);
    }

    private static FactionRelation? FindDirectFactionRelation(Faction source, Faction target)
    {
        if (FactionRelationsField?.GetValue(source) is not List<FactionRelation> list)
            return null;
        for (int i = 0; i < list.Count; i++)
        {
            var rel = list[i];
            if (rel != null && (ReferenceEquals(rel.other, target) || (rel.other != null && rel.other.loadID == target.loadID)))
                return rel;
        }
        return null;
    }

    private static List<FactionRelationEntry> CollectChangedFactionRelations(
        List<FactionRelationEntry> before,
        List<FactionRelationEntry> after)
    {
        var changed = new List<FactionRelationEntry>();
        for (int i = 0; i < after.Count; i++)
        {
            var cur = after[i];
            bool matched = false;
            for (int j = 0; j < before.Count; j++)
            {
                if (before[j].OtherFactionLoadId == cur.OtherFactionLoadId)
                {
                    matched = true;
                    if (before[j].BaseGoodwill != cur.BaseGoodwill || before[j].Kind != cur.Kind)
                        changed.Add(cur);
                    break;
                }
            }
            if (!matched)
                changed.Add(cur);
        }
        return changed;
    }

    private static void SyncCounterpartRelationBaseline(
        List<FactionSnap> allSnaps,
        int sourceFactionId,
        FactionRelationEntry updated)
    {
        for (int i = 0; i < allSnaps.Count; i++)
        {
            var otherSnap = allSnaps[i];
            if (otherSnap.LoadId != updated.OtherFactionLoadId) continue;
            for (int j = 0; j < otherSnap.Relations.Count; j++)
            {
                if (otherSnap.Relations[j].OtherFactionLoadId == sourceFactionId)
                {
                    otherSnap.Relations[j] = new FactionRelationEntry(sourceFactionId, updated.BaseGoodwill, updated.Kind);
                    return;
                }
            }
            otherSnap.Relations.Add(new FactionRelationEntry(sourceFactionId, updated.BaseGoodwill, updated.Kind));
            return;
        }
    }

    // ==================== Open-Window Remote Refresh Rebase (Prevents Stale Rollback) ====================

    public static bool HasActiveWindowSnapshots => ActiveTrackedWindows.Count > 0;

    // Newest first. The oldest baseline predates edits a nested panel may already show.
    internal static List<GlobalCompSnap>? OpenComponentSnapshots(int scope, int mapId, string key, IExposable instance)
    {
        List<GlobalCompSnap>? snapshots = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (!GlobalPanelWindowSnapshots.TryGetValue(win, out var gSnap)) continue;
            for (int j = 0; j < gSnap.Components.Count; j++)
            {
                var cs = gSnap.Components[j];
                if (ReferenceEquals(cs.Instance, instance) && cs.Scope == scope && (scope != 2 || cs.MapId == mapId) &&
                    string.Equals(cs.Key, key, StringComparison.Ordinal))
                {
                    (snapshots ??= new()).Add(cs);
                    break;
                }
            }
        }
        return snapshots;
    }

    public static bool RefreshRemoteGlobalComponentWithWindowRebase(
        int scope,
        int mapId,
        string typeFullName,
        IExposable comp,
        string remoteXml,
        Map? targetMap)
    {
        if (OpenComponentSnapshots(scope, mapId, typeFullName, comp) is { } snapshots)
            return RebaseComponentWindows(snapshots, remoteXml, targetMap);
        return DynamicDefinitionLifecycle.Rebase(comp, () =>
            ClientSyncApplier.TryRefreshModComponentPreservingGizmos(comp, remoteXml, targetMap));
    }

    internal static bool RebaseComponentWindows(List<GlobalCompSnap> snapshots, string remoteXml, Map? targetMap)
    {
        string newBaseline = snapshots[^1].BeforeXml;
        var component = snapshots[^1].Instance;
        if (!DynamicDefinitionLifecycle.Rebase(component, () =>
            RebaseLiveExposableAgainstOpenBaseline(component, remoteXml, targetMap, ref newBaseline))) return false;
        foreach (var snapshot in snapshots) snapshot.BeforeXml = newBaseline;
        return true;
    }

    public static bool RefreshRemotePawnCustomCompWithWindowRebase(
        int mapId,
        Pawn pawn,
        int compIndex,
        string compTypeFullName,
        string remoteXml,
        Map? targetMap)
    {
        if (pawn == null || string.IsNullOrWhiteSpace(compTypeFullName) || string.IsNullOrWhiteSpace(remoteXml))
            return false;

        var comp = ComponentIdentity.Resolve(pawn, compTypeFullName, compIndex);
        if (comp == null || !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
            return false;

        List<ExposableDiffSession.ModCompSnap>? matches = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (!PawnWindowSnapshots.TryGetValue(win, out var snap) ||
                snap.MapId != mapId || snap.PawnId != pawn.thingIDNumber)
                continue;

            for (int c = 0; c < snap.Comps.Count; c++)
            {
                var cs = snap.Comps[c];
                if (string.Equals(cs.TypeFullName, compTypeFullName, StringComparison.Ordinal) ||
                    ReferenceEquals(cs.Resolve(pawn), comp))
                {
                    (matches ??= new()).Add(cs);
                    break;
                }
            }
        }

        if (matches == null || matches.Count == 0)
            return ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawn, compIndex, compTypeFullName, remoteXml, targetMap);

        string newBaseline = matches[^1].BeforeXml;
        if (!RebaseLiveExposableAgainstOpenBaseline(new ThingScribeSerializer.ThingCompExposableProxy(comp), remoteXml, targetMap, ref newBaseline))
            return false;

        for (int i = 0; i < matches.Count; i++)
            matches[i].BeforeXml = newBaseline;
        return true;
    }

    public static bool RefreshRemotePawnHediffSetWithWindowRebase(
        int mapId,
        Pawn pawn,
        string remoteHediffSetXml,
        Map? targetMap)
    {
        if (pawn?.health?.hediffSet == null || string.IsNullOrEmpty(remoteHediffSetXml))
            return false;

        List<PawnWindowSnapshot>? openSnaps = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (PawnWindowSnapshots.TryGetValue(win, out var snap) &&
                snap.MapId == mapId && snap.PawnId == pawn.thingIDNumber && snap.Hediffs.Count > 0)
            {
                (openSnaps ??= new()).Add(snap);
            }
        }

        if (openSnaps == null || openSnaps.Count == 0)
            return ThingScribeSerializer.TryRefreshExposableInPlace(pawn.health.hediffSet, remoteHediffSetXml, targetMap);

        // Capture unsent local diffs per tracked Hediff loadID BEFORE overwriting hediffSet with Host XML.
        var localDiffsByLoadId = new Dictionary<int, (string TypeFullName, string LocalDiff)>();
        var preHediffs = pawn.health.hediffSet.hediffs;
        if (preHediffs != null)
        {
            for (int s = openSnaps.Count - 1; s >= 0; s--)
            {
                var snap = openSnaps[s];
                for (int h = 0; h < snap.Hediffs.Count; h++)
                {
                    var hs = snap.Hediffs[h];
                    if (localDiffsByLoadId.ContainsKey(hs.LoadId)) continue;
                    for (int k = 0; k < preHediffs.Count; k++)
                    {
                        var liveH = preHediffs[k];
                        if (liveH != null && liveH.loadID == hs.LoadId &&
                            string.Equals(liveH.GetType().FullName ?? liveH.GetType().Name, hs.TypeFullName, StringComparison.Ordinal) &&
                            ThingScribeSerializer.TrySerializeExposable(liveH, out string preXml) &&
                            !string.Equals(preXml, hs.BeforeXml, StringComparison.Ordinal) &&
                            ThingScribeSerializer.TryBuildExposableTopLevelDiff(hs.BeforeXml, preXml, out string localDiff))
                        {
                            localDiffsByLoadId[hs.LoadId] = (hs.TypeFullName, localDiff);
                            break;
                        }
                    }
                }
            }
        }

        if (!ThingScribeSerializer.TryRefreshExposableInPlace(pawn.health.hediffSet, remoteHediffSetXml, targetMap))
            return false;

        var postHediffs = pawn.health.hediffSet.hediffs;
        if (postHediffs != null)
        {
            var rebasedHostXmlByLoadId = new Dictionary<int, string>();
            for (int k = 0; k < postHediffs.Count; k++)
            {
                var liveH = postHediffs[k];
                if (liveH == null) continue;
                bool tracked = false;
                for (int s = 0; s < openSnaps.Count && !tracked; s++)
                {
                    var hsList = openSnaps[s].Hediffs;
                    for (int h = 0; h < hsList.Count; h++)
                    {
                        if (hsList[h].LoadId == liveH.loadID) { tracked = true; break; }
                    }
                }
                if (!tracked) continue;
                if (!ThingScribeSerializer.TrySerializeExposable(liveH, out string remoteHXml)) continue;
                rebasedHostXmlByLoadId[liveH.loadID] = remoteHXml;

                if (localDiffsByLoadId.TryGetValue(liveH.loadID, out var pending) &&
                    string.Equals(liveH.GetType().FullName ?? liveH.GetType().Name, pending.TypeFullName, StringComparison.Ordinal) &&
                    ThingScribeSerializer.TryMergeExposableTopLevelDiff(remoteHXml, pending.LocalDiff, out string mergedXml) &&
                    !string.Equals(mergedXml, remoteHXml, StringComparison.Ordinal))
                {
                    ThingScribeSerializer.TryRefreshExposableInPlace(liveH, mergedXml, targetMap);
                }
            }

            for (int s = 0; s < openSnaps.Count; s++)
            {
                var hsList = openSnaps[s].Hediffs;
                for (int h = 0; h < hsList.Count; h++)
                {
                    if (rebasedHostXmlByLoadId.TryGetValue(hsList[h].LoadId, out string? hostXml) && hostXml != null)
                        hsList[h].BeforeXml = hostXml;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Refreshes non-core Hediff baselines on open tracked pawn dialogs after a remote mutation
    /// so open dialogs do not echo the applied change back as a local edit.
    /// </summary>
    public static void SyncOpenPawnHediffBaselines(Pawn? pawn)
    {
        if (pawn?.health?.hediffSet == null || ActiveTrackedWindows.Count == 0)
            return;

        int pawnId = pawn.thingIDNumber;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        List<ExposableDiffSession.ModHediffSnap>? fresh = null;

        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (!PawnWindowSnapshots.TryGetValue(win, out var snap))
                continue;
            if (snap.PawnId != pawnId || (mapId >= 0 && snap.MapId != mapId))
            {
                if (!ReferenceEquals(TryExtractUniqueBoundPawn(win), pawn) || !pawn.Spawned || pawn.Map == null)
                    continue;
                CapturePawnWindowSnapshot(win, pawn);
                continue;
            }

            fresh ??= ExposableDiffSession.CapturePawnHediffs(pawn, nonCoreOnly: true);
            snap.Hediffs.Clear();
            for (int j = 0; j < fresh.Count; j++)
            {
                var item = fresh[j];
                snap.Hediffs.Add(new ExposableDiffSession.ModHediffSnap(
                    item.LoadId, item.TypeFullName, item.DefName, item.BeforeXml));
            }
        }
    }

    public static bool RefreshRemoteThingWithWindowRebase(
        Map map,
        Thing existing,
        string remoteThingXml)
    {
        if (existing is not ThingWithComps twc || ActiveTrackedWindows.Count == 0)
            return ThingScribeSerializer.TryRefreshThingInPlace(existing, remoteThingXml, map);

        List<ThingWindowSnapshot>? openSnaps = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (ThingWindowSnapshots.TryGetValue(win, out var snap) &&
                snap.MapId == map.uniqueID && snap.ThingId == twc.thingIDNumber && snap.Comps.Count > 0)
            {
                (openSnaps ??= new()).Add(snap);
            }
        }

        if (openSnaps == null || openSnaps.Count == 0)
            return ThingScribeSerializer.TryRefreshThingInPlace(existing, remoteThingXml, map);

        var localDiffsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int s = openSnaps.Count - 1; s >= 0; s--)
        {
            var comps = openSnaps[s].Comps;
            for (int c = 0; c < comps.Count; c++)
            {
                var cs = comps[c];
                if (localDiffsByKey.ContainsKey(cs.TypeFullName)) continue;
                if (cs.Resolve(twc) is { } liveComp &&
                    ThingScribeSerializer.TrySerializeThingComp(liveComp, out string preXml) &&
                    !string.Equals(preXml, cs.BeforeXml, StringComparison.Ordinal) &&
                    ThingScribeSerializer.TryBuildExposableTopLevelDiff(cs.BeforeXml, preXml, out string localDiff))
                {
                    localDiffsByKey[cs.TypeFullName] = localDiff;
                }
            }
        }

        if (!ThingScribeSerializer.TryRefreshThingInPlace(existing, remoteThingXml, map))
            return false;

        var hostXmlByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int s = 0; s < openSnaps.Count; s++)
        {
            var comps = openSnaps[s].Comps;
            for (int c = 0; c < comps.Count; c++)
            {
                var cs = comps[c];
                if (!hostXmlByKey.TryGetValue(cs.TypeFullName, out string? hostXml))
                {
                    if (cs.Resolve(twc) is { } liveComp &&
                        ThingScribeSerializer.TrySerializeThingComp(liveComp, out string remoteCompXml))
                    {
                        hostXml = remoteCompXml;
                        hostXmlByKey[cs.TypeFullName] = remoteCompXml;
                        if (localDiffsByKey.TryGetValue(cs.TypeFullName, out string? localDiff) &&
                            ThingScribeSerializer.TryMergeExposableTopLevelDiff(remoteCompXml, localDiff, out string mergedXml) &&
                            !string.Equals(mergedXml, remoteCompXml, StringComparison.Ordinal))
                        {
                            ThingScribeSerializer.TryRefreshExposableInPlace(
                                new ThingScribeSerializer.ThingCompExposableProxy(liveComp), mergedXml, map);
                        }
                    }
                }
                if (hostXml != null)
                    cs.BeforeXml = hostXml;
            }
        }
        return true;
    }

    public static bool RefreshRemoteWorldObjectsWithWindowRebase(
        WorldObjectsHolder holder,
        string remoteWorldObjectsXml,
        Map? targetMap)
    {
        if (ActiveTrackedWindows.Count == 0)
            return ThingScribeSerializer.TryRefreshWorldObjectsInPlace(holder, remoteWorldObjectsXml, targetMap);

        List<WorldObjectWindowSnapshot>? openSnaps = null;
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var win))
            {
                ActiveTrackedWindows.RemoveAt(i);
                continue;
            }
            if (WorldObjectWindowSnapshots.TryGetValue(win, out var snap))
                (openSnaps ??= new()).Add(snap);
        }

        if (openSnaps == null || openSnaps.Count == 0)
            return ThingScribeSerializer.TryRefreshWorldObjectsInPlace(holder, remoteWorldObjectsXml, targetMap);

        var localDiffsById = new Dictionary<int, (string TypeFullName, string LocalDiff)>();
        for (int s = openSnaps.Count - 1; s >= 0; s--)
        {
            var snap = openSnaps[s];
            if (localDiffsById.ContainsKey(snap.WorldObjectId)) continue;
            var wo = EntityLookup.FindUniqueWorldObject(snap.WorldObjectId);
            if (wo != null && !wo.Destroyed &&
                string.Equals(wo.GetType().FullName ?? wo.GetType().Name, snap.TypeFullName, StringComparison.Ordinal) &&
                ThingScribeSerializer.TrySerializeExposable(wo, out string preXml) &&
                !string.Equals(preXml, snap.BeforeXml, StringComparison.Ordinal) &&
                ThingScribeSerializer.TryBuildExposableTopLevelDiff(snap.BeforeXml, preXml, out string localDiff))
            {
                localDiffsById[snap.WorldObjectId] = (snap.TypeFullName, localDiff);
            }
        }

        if (!ThingScribeSerializer.TryRefreshWorldObjectsInPlace(holder, remoteWorldObjectsXml, targetMap))
            return false;

        var hostXmlById = new Dictionary<int, string>();
        for (int s = 0; s < openSnaps.Count; s++)
        {
            var snap = openSnaps[s];
            if (!hostXmlById.TryGetValue(snap.WorldObjectId, out string? hostXml))
            {
                var wo = EntityLookup.FindUniqueWorldObject(snap.WorldObjectId);
                if (wo != null && !wo.Destroyed &&
                    string.Equals(wo.GetType().FullName ?? wo.GetType().Name, snap.TypeFullName, StringComparison.Ordinal) &&
                    ThingScribeSerializer.TrySerializeExposable(wo, out string remoteWoXml))
                {
                    hostXml = remoteWoXml;
                    hostXmlById[snap.WorldObjectId] = remoteWoXml;
                    if (localDiffsById.TryGetValue(snap.WorldObjectId, out var pending) &&
                        ThingScribeSerializer.TryMergeExposableTopLevelDiff(remoteWoXml, pending.LocalDiff, out string mergedXml) &&
                        !string.Equals(mergedXml, remoteWoXml, StringComparison.Ordinal))
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(wo, mergedXml, targetMap);
                    }
                }
            }
            if (hostXml != null)
                snap.BeforeXml = hostXml;
        }
        return true;
    }

    internal static bool RebaseLiveExposableAgainstOpenBaseline(
        IExposable comp,
        string remoteXml,
        Map? targetMap,
        ref string baselineXml) =>
        ExposableDiffSession.RebaseLiveExposableAgainstOpenBaseline(comp, remoteXml, targetMap, ref baselineXml);

    private static void TrackActiveWindow(Window window)
    {
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var existing))
                ActiveTrackedWindows.RemoveAt(i);
            else if (ReferenceEquals(existing, window))
                return;
        }
        ActiveTrackedWindows.Add(new System.WeakReference<Window>(window));
    }

    private static void UntrackActiveWindow(Window window)
    {
        for (int i = ActiveTrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!ActiveTrackedWindows[i].TryGetTarget(out var existing) || ReferenceEquals(existing, window))
                ActiveTrackedWindows.RemoveAt(i);
        }
    }

    private static string EncodePawnAppearanceFromPawn(Pawn pawn)
    {
        byte kind = 0;
        string first = string.Empty, nick = string.Empty, last = string.Empty;
        if (pawn.Name is NameSingle ns)
        {
            kind = 1;
            first = ns.Name ?? string.Empty;
        }
        else if (pawn.Name is NameTriple nt)
        {
            kind = 2;
            first = nt.First ?? string.Empty;
            nick = nt.Nick ?? string.Empty;
            last = nt.Last ?? string.Empty;
        }

        string hairDef = pawn.story?.hairDef?.defName ?? string.Empty;
        Color hairColor = pawn.story?.HairColor ?? Color.white;
        return EncodePawnAppearancePayload(kind, first, nick, last, hairDef, hairColor);
    }

    private static bool IsEligibleBoundPawnWindow(Type winType)
    {
        if (!ThingScribeSerializer.IsNonCoreModType(winType)) return false;
        if (typeof(MainTabWindow).IsAssignableFrom(winType) ||
            typeof(ImmediateWindow).IsAssignableFrom(winType) ||
            typeof(FloatMenu).IsAssignableFrom(winType) ||
            typeof(Dialog_NodeTree).IsAssignableFrom(winType) ||
            typeof(Dialog_MessageBox).IsAssignableFrom(winType) ||
            typeof(Dialog_Slider).IsAssignableFrom(winType))
            return false;

        for (Type? t = winType; t != null && t != typeof(Window); t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dialog_Rename<>))
                return false;
        }
        return true;
    }

    private static FieldInfo[] GetPawnFields(Type winType)
    {
        if (!PawnFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(Pawn).IsAssignableFrom(declared[i].FieldType))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            PawnFieldCache[winType] = fields;
        }
        return fields;
    }

    private static FieldInfo[] GetThingOrCompFields(Type winType)
    {
        if (!ThingFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    var ft = declared[i].FieldType;
                    if ((typeof(ThingWithComps).IsAssignableFrom(ft) && !typeof(Pawn).IsAssignableFrom(ft)) ||
                        typeof(ThingComp).IsAssignableFrom(ft))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            ThingFieldCache[winType] = fields;
        }
        return fields;
    }

    private static FieldInfo[] GetWorldObjectFields(Type winType)
    {
        if (!WorldObjectFieldCache.TryGetValue(winType, out var fields))
        {
            var list = new List<FieldInfo>();
            for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    var ft = declared[i].FieldType;
                    if (typeof(WorldObject).IsAssignableFrom(ft) || typeof(WorldObjectComp).IsAssignableFrom(ft))
                        list.Add(declared[i]);
                }
            }
            fields = list.ToArray();
            WorldObjectFieldCache[winType] = fields;
        }
        return fields;
    }
}
