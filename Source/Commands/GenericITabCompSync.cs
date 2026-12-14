using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Generic G3 synchronizer for non-Pawn ThingComp edits performed inside any vanilla or Mod ITab
/// (including multi-select ITabs and Widgets.Dropdown FloatMenus opened from ITabs).
/// Captures Scribe field changes only on interactive GUI events and applies single-ThingComp
/// in-place refreshes without tearing down sibling comps or triggering PostDeSpawn/PostSpawnSetup.
/// </summary>
public static class GenericITabCompSync
{
    private readonly record struct CompTargetRef(int MapId, int ThingId);

    private sealed record CompSnapshot(
        int MapId,
        int ThingId,
        int CompIndex,
        string CompTypeFullName,
        string BeforeXml);

    private sealed record HediffSnapshot(
        int MapId,
        int PawnId,
        int HediffLoadId,
        string HediffTypeFullName,
        string HediffDefName,
        string BeforeXml);

    private sealed class ZoneSnapshot(int mapId, int zoneId, string beforeXml)
    {
        public int MapId { get; } = mapId;
        public int ZoneId { get; } = zoneId;
        public string BeforeXml { get; } = beforeXml;
    }

    private sealed class FillTabState
    {
        public bool IsClient { get; }
        public List<CompSnapshot> Snapshots { get; }
        public List<HediffSnapshot> Hediffs { get; }
        public ZoneSnapshot? ZoneSnap { get; }

        public FillTabState(bool isClient, List<CompSnapshot> snapshots, List<HediffSnapshot> hediffs, ZoneSnapshot? zoneSnap = null)
        {
            IsClient = isClient;
            Snapshots = snapshots;
            Hediffs = hediffs;
            ZoneSnap = zoneSnap;
        }
    }

    private sealed class InspectTabHubFrameState
    {
        public FillTabState? GenericState;
        public ColonyStateSync.BillTabBeforeState BillsState;
        public bool HasBillsState;
        public (CompHoldingPlatformTarget? Comp, int Packed) EntityState;
        public bool HasEntityState;
    }

    private static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>?> FloatMenuOptionsRef =
        AccessTools.FieldRefAccess<FloatMenu, List<FloatMenuOption>?>("options");

    private static readonly ConditionalWeakTable<FloatMenuOption, CompTargetRef[]> DropdownTargetsByOption = new();
    private static FieldInfo? _closureInspectTabField;
    private static CompTargetRef[]? _activeDropdownCaptureTargets;
    private static bool _patched;

    private static readonly Type[] ExcludedTabBaseTypes =
    [
        typeof(ITab_Storage),
        typeof(ITab_Bills),
        typeof(ITab_PenBase),
        typeof(ITab_Entity),
        typeof(ITab_ContentsBase),
        typeof(ITab_Pawn_Gear),
        typeof(ITab_Pawn_Health),
        typeof(ITab_Pawn_Needs),
        typeof(ITab_Pawn_Character),
        typeof(ITab_Pawn_Social),
        typeof(ITab_Pawn_Training),
        typeof(ITab_Pawn_Log),
        typeof(ITab_Pawn_Visitor),
        typeof(ITab_Pawn_FormingCaravan),
        typeof(ITab_Pawn_Feeding)
    ];

    /// <summary>
    /// Universal Layer 1: Resolves the single compiler-generated ImmediateWindow delegate method inside
    /// <see cref="InspectTabBase.DoTabGUI"/> that wraps every <c>FillTab()</c> invocation across vanilla,
    /// DLCs, and all 200+ Workshop Mods — replacing 100+ per-subclass <c>ITab.FillTab</c> patches plus
    /// separate <c>ITab_Bills.FillTab</c> and <c>ITab_Entity.FillTab</c> patches with 1 Harmony patch.
    /// </summary>
    internal static MethodInfo? ResolveInspectTabGuiClosureMethod(out FieldInfo? tabInstanceField)
    {
        tabInstanceField = null;
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var nested in typeof(InspectTabBase).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        {
            FieldInfo? candidateField = null;
            foreach (var f in nested.GetFields(Flags))
            {
                if (typeof(InspectTabBase).IsAssignableFrom(f.FieldType))
                {
                    candidateField = f;
                    break;
                }
            }
            if (candidateField == null) continue;

            foreach (var m in nested.GetMethods(Flags))
            {
                if (m.ReturnType == typeof(void) &&
                    m.GetParameters().Length == 0 &&
                    m.Name.Contains("DoTabGUI", StringComparison.Ordinal))
                {
                    tabInstanceField = candidateField;
                    return m;
                }
            }
        }
        return null;
    }

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var closureMethod = ResolveInspectTabGuiClosureMethod(out var tabField);
        if (closureMethod != null && tabField != null)
        {
            _closureInspectTabField = tabField;
            harmony.Patch(
                closureMethod,
                prefix: new HarmonyMethod(typeof(GenericITabCompSync), nameof(InspectTabBase_DoTabGuiClosure_Prefix)),
                postfix: new HarmonyMethod(typeof(GenericITabCompSync), nameof(InspectTabBase_DoTabGuiClosure_Postfix)));
        }
        else
        {
            Log.Warning("[RimStream.Commands] Could not resolve InspectTabBase.DoTabGUI ImmediateWindow closure; falling back to base FillTab.");
        }

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("GenericITabCompSync.DropdownTag", WindowStack_Add_Postfix);
    }

    public static string EncodeThingCompXmlPayload(string compTypeFullName, string diffXml)
    {
        if (string.IsNullOrWhiteSpace(compTypeFullName))
            throw new ArgumentException("Component type name required.", nameof(compTypeFullName));
        if (string.IsNullOrWhiteSpace(diffXml))
            throw new ArgumentException("Diff XML required.", nameof(diffXml));
        return compTypeFullName + "\n" + diffXml;
    }

    public static bool TryDecodeThingCompXmlPayload(string xmlPayload, out string compTypeFullName, out string diffXml)
    {
        compTypeFullName = string.Empty;
        diffXml = string.Empty;
        if (string.IsNullOrEmpty(xmlPayload)) return false;

        int sep = xmlPayload.IndexOf('\n');
        if (sep <= 0 || sep + 1 >= xmlPayload.Length) return false;

        compTypeFullName = xmlPayload[..sep].Trim();
        diffXml = xmlPayload[(sep + 1)..];
        return !string.IsNullOrEmpty(compTypeFullName) && !string.IsNullOrWhiteSpace(diffXml);
    }

    // The host checks edit versions. Mirrors apply host results even when the
    // local optimistic copy has advanced. A conflict returns the authoritative
    // snapshot only to the editing peer, never to other peers.
    internal static bool TryMergeEdit(in ColonyStateActionPayload act, bool isHost, int sourcePeerId,
        string typeName, string liveXml, string delta, out string mergedXml)
    {
        const string correction = "CORRECTION:";
        if (delta.StartsWith(correction, StringComparison.Ordinal))
        {
            mergedXml = isHost ? string.Empty : delta[correction.Length..];
            return mergedXml.Length != 0;
        }
        if (ThingScribeSerializer.TryMergeFields(liveXml, delta, isHost, out mergedXml,
            preserveHediffIdentity: act.Kind == ColonyStateActionKind.PawnHediffScribe))
            return true;

        if (isHost && sourcePeerId > 0)
        {
            string payload = EncodeThingCompXmlPayload(typeName, correction + liveXml);
            if (System.Text.Encoding.UTF8.GetByteCount(payload) <= ColonyStateProtocol.MaxXmlBytes)
            {
                var reply = act with { Sequence = 0, XmlPayload = payload };
                if (!RimStreamSession.TrySendToPeer(sourcePeerId, RimStream.Net.PacketType.ColonyStateAction,
                        ColonyStateProtocol.EncodeColonyStateAction(reply)))
                    RimStreamSession.HostServer?.DisconnectPeer(sourcePeerId);
            }
            else
                RimStreamSession.HostServer?.DisconnectPeer(sourcePeerId);
        }
        return false;
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        if (act.Kind == ColonyStateActionKind.PawnHediffScribe)
            return TryApplyHediffAction(act, isHost, sourcePeerId);
        if (act.Kind != ColonyStateActionKind.ThingCompScribe) return false;
        if (act.MapId < 0 || act.TargetId < 0 || act.IntParam < 0) return false;
        if (!TryDecodeThingCompXmlPayload(act.XmlPayload, out string compTypeFullName, out string diffXml))
            return false;

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        var thing = ColonyStateSync.FindThingOnMap(map, act.TargetId);
        if (thing is not ThingWithComps twc) return false;

        var comp = ComponentIdentity.Resolve(twc, compTypeFullName, act.IntParam);
        if (comp == null) return false;
        if (twc is Pawn && !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
            return false;

        if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string liveXml))
            return false;
        if (!TryMergeEdit(act, isHost, sourcePeerId, compTypeFullName, liveXml, diffXml, out string mergedXml))
            return false;

        if (twc is Pawn pawnTarget)
            return ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawnTarget, act.IntParam, compTypeFullName, mergedXml, map);

        return ThingScribeSerializer.TryRefreshThingCompInPlace(comp, mergedXml, map);
    }

    private static bool TryApplyHediffAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        if (act.MapId < 0 || act.TargetId < 0) return false;
        if (!TryDecodeThingCompXmlPayload(act.XmlPayload, out string hediffTypeFullName, out string diffXml))
            return false;

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        if (ColonyStateSync.FindThingOnMap(map, act.TargetId) is not Pawn pawn || pawn.health?.hediffSet == null)
            return false;

        var hediffs = pawn.health.hediffSet.hediffs;
        if (hediffs == null) return false;

        if (act.IntParam < 0 || string.IsNullOrWhiteSpace(act.DefName)) return false;
        Hediff? target = null;
        foreach (var h in hediffs)
        {
            if (h == null || h.loadID != act.IntParam) continue;
            if (target != null || h.GetType().FullName != hediffTypeFullName ||
                h.def?.defName != act.DefName || !ThingScribeSerializer.IsNonCoreModType(h.GetType()))
                return false;
            target = h;
        }

        if (diffXml.StartsWith("FULL:", StringComparison.Ordinal))
        {
            // FULL is a creation notice. Never overwrite a sibling with the same def,
            // or load a stale creation over an already-live instance.
            if (target != null) return false;
            string fullXml = diffXml.Substring(5);
            var hediffType = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(hediffTypeFullName);
            if (hediffType == null || hediffType.IsAbstract || !typeof(Hediff).IsAssignableFrom(hediffType) ||
                !ThingScribeSerializer.IsNonCoreModType(hediffType))
                return false;
            if (Activator.CreateInstance(hediffType, nonPublic: true) is not Hediff created)
                return false;
            if (!ThingScribeSerializer.TryRefreshExposableInPlace(created, fullXml, map))
                return false;
            created.pawn = pawn;
            if (created.def == null && !string.IsNullOrEmpty(act.DefName))
                created.def = DefDatabase<HediffDef>.GetNamedSilentFail(act.DefName);
            if (created.def?.defName != act.DefName || created.loadID != act.IntParam ||
                created.def.hediffClass != hediffType) return false;
            // A mirror's allocator can lag the host. The host sends back its resulting set.
            if (isHost && Current.Game?.uniqueIDsManager is { } ids)
                created.loadID = ids.GetNextHediffID();
            pawn.health.AddHediff(created, created.Part);
            pawn.health.hediffSet.DirtyCache();
            return true;
        }

        if (target == null) return false;

        if (!ThingScribeSerializer.TrySerializeExposable(target, out string liveXml))
            return false;
        if (!TryMergeEdit(act, isHost, sourcePeerId, hediffTypeFullName, liveXml, diffXml, out string mergedXml))
            return false;
        if (!ThingScribeSerializer.TryRefreshExposableInPlace(target, mergedXml, map))
            return false;

        pawn.health.hediffSet.DirtyCache();
        return true;
    }

    private static void InspectTabBase_DoTabGuiClosure_Prefix(object __instance, out InspectTabHubFrameState? __state)
    {
        __state = null;
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null || _closureInspectTabField == null)
            return;

        if (_closureInspectTabField.GetValue(__instance) is not InspectTabBase tab)
            return;

        InspectTabHubFrameState? frame = null;

        if (tab is ITab_Bills billsTab && ColonyStateSync.TryBeginBillsTabCapture(billsTab, out var billsBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.BillsState = billsBefore;
            frame.HasBillsState = true;
        }

        if (tab is ITab_Entity && ColonyStateSync.TryBeginEntityTabCapture(out var entityBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.EntityState = entityBefore;
            frame.HasEntityState = true;
        }

        if (!IsExcludedITabType(tab.GetType()) && TryBeginGenericFillTabCapture(out var genericBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.GenericState = genericBefore;
        }

        __state = frame;
    }

    private static void InspectTabBase_DoTabGuiClosure_Postfix(InspectTabHubFrameState? __state)
    {
        _activeDropdownCaptureTargets = null;
        if (__state == null || MirrorSyncRuntime.IsApplyingRemote)
            return;

        if (__state.HasBillsState)
            ColonyStateSync.EndBillsTabCapture(__state.BillsState);

        if (__state.HasEntityState)
            ColonyStateSync.EndEntityTabCapture(__state.EntityState);

        if (__state.GenericState != null)
            PublishDiffs(__state.GenericState);
    }

    private static bool TryBeginGenericFillTabCapture(out FillTabState? state)
    {
        state = null;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return false;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return false;

        var ev = Event.current;
        bool interactive = ev != null && ev.type is EventType.MouseDown
            or EventType.MouseUp
            or EventType.MouseDrag
            or EventType.KeyDown
            or EventType.KeyUp
            or EventType.ScrollWheel
            or EventType.Used;
        if (!interactive) return false;

        var targets = CaptureSelectedTargets();
        ZoneSnapshot? zoneSnap = CaptureSelectedZone();
        if (targets.Length == 0 && zoneSnap == null) return false;

        var (snapshots, hediffs) = CaptureSnapshots(targets);
        if (snapshots.Count == 0 && hediffs.Count == 0 && zoneSnap == null) return false;

        state = new FillTabState(isClient, snapshots, hediffs, zoneSnap);
        _activeDropdownCaptureTargets = targets;
        return true;
    }

    private static void WindowStack_Add_Postfix(Window __0)
    {
        if (_activeDropdownCaptureTargets is not { Length: > 0 } targets) return;
        if (__0 is not FloatMenu menu) return;

        var options = FloatMenuOptionsRef(menu);
        if (options == null || options.Count == 0) return;

        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            if (opt == null) continue;
            DropdownTargetsByOption.Remove(opt);
            DropdownTargetsByOption.Add(opt, targets);
        }
    }

    internal static object? BeginDropdownOptionCapture(FloatMenuOption? option)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || option == null || option.Disabled) return null;
        if (!DropdownTargetsByOption.TryGetValue(option, out var targets) || targets.Length == 0)
            return null;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return null;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady) return null;

        var (snapshots, hediffs) = CaptureSnapshots(targets);
        if (snapshots.Count == 0 && hediffs.Count == 0) return null;

        return new FillTabState(isClient, snapshots, hediffs);
    }

    internal static void EndDropdownOptionCapture(object? stateObj)
    {
        if (stateObj is not FillTabState state || MirrorSyncRuntime.IsApplyingRemote) return;
        PublishDiffs(state);
    }

    private static void PublishDiffs(FillTabState state)
    {
        for (int i = 0; i < state.Snapshots.Count; i++)
        {
            var snap = state.Snapshots[i];
            var map = ColonyStateSync.FindMap(snap.MapId);
            if (map == null) continue;

            if (ColonyStateSync.FindThingOnMap(map, snap.ThingId) is not ThingWithComps twc ||
                !twc.Spawned)
                continue;

            var comps = twc.AllComps;
            if (comps == null || snap.CompIndex < 0 || snap.CompIndex >= comps.Count)
                continue;

            var comp = comps[snap.CompIndex];
            if (comp == null || ComponentIdentity.Resolve(twc, snap.CompTypeFullName, snap.CompIndex) != comp)
                continue;
            if (twc is Pawn && !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                continue;

            if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string afterXml))
                continue;
            if (string.Equals(snap.BeforeXml, afterXml, StringComparison.Ordinal))
                continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(snap.BeforeXml, afterXml, out string diffXml))
                continue;

            string encodedPayload = EncodeThingCompXmlPayload(snap.CompTypeFullName, diffXml);
            if (encodedPayload.Length > ColonyStateProtocol.MaxXmlBytes / 2)
                continue;

            string shortName = comp.GetType().Name;
            if (state.IsClient)
            {
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(twc.thingIDNumber, 350);
                ColonyStateSync.SendClientStateAction(
                    snap.MapId,
                    ColonyStateActionKind.ThingCompScribe,
                    snap.ThingId,
                    snap.CompIndex,
                    shortName,
                    encodedPayload);
            }
            else if (ColonyStateSync.CanBroadcastFromHost)
            {
                ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                    RimStreamSession.HostEpoch,
                    snap.MapId,
                    0,
                    ColonyStateActionKind.ThingCompScribe,
                    snap.ThingId,
                    snap.CompIndex,
                    shortName,
                    encodedPayload));
            }
        }

        for (int i = 0; i < state.Hediffs.Count; i++)
        {
            var hSnap = state.Hediffs[i];
            var map = ColonyStateSync.FindMap(hSnap.MapId);
            if (map == null) continue;
            if (ColonyStateSync.FindThingOnMap(map, hSnap.PawnId) is not Pawn pawn || !pawn.Spawned || pawn.health?.hediffSet?.hediffs == null)
                continue;

            Hediff? targetHediff = null;
            var hediffs = pawn.health.hediffSet.hediffs;
            for (int k = 0; k < hediffs.Count; k++)
            {
                var h = hediffs[k];
                if (h != null &&
                    h.loadID == hSnap.HediffLoadId &&
                    string.Equals(h.GetType().FullName, hSnap.HediffTypeFullName, StringComparison.Ordinal))
                {
                    targetHediff = h;
                    break;
                }
            }
            if (targetHediff == null) continue;
            if (!ThingScribeSerializer.TrySerializeExposable(targetHediff, out string afterXml)) continue;
            if (string.Equals(hSnap.BeforeXml, afterXml, StringComparison.Ordinal)) continue;
            if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(hSnap.BeforeXml, afterXml, out string diffXml)) continue;

            string encodedPayload = EncodeThingCompXmlPayload(hSnap.HediffTypeFullName, diffXml);
            if (encodedPayload.Length > ColonyStateProtocol.MaxXmlBytes / 2) continue;

            if (state.IsClient)
            {
                MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
                ColonyStateSync.SendClientStateAction(
                    hSnap.MapId,
                    ColonyStateActionKind.PawnHediffScribe,
                    hSnap.PawnId,
                    hSnap.HediffLoadId,
                    hSnap.HediffDefName,
                    encodedPayload);
            }
            else if (ColonyStateSync.CanBroadcastFromHost)
            {
                ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                    RimStreamSession.HostEpoch,
                    hSnap.MapId,
                    0,
                    ColonyStateActionKind.PawnHediffScribe,
                    hSnap.PawnId,
                    hSnap.HediffLoadId,
                    hSnap.HediffDefName,
                    encodedPayload));
            }
        }

        if (state.ZoneSnap is { } zSnap)
        {
            var map = ColonyStateSync.FindMap(zSnap.MapId);
            var zones = map?.zoneManager?.AllZones;
            Zone? liveZone = null;
            if (zones != null)
            {
                for (int i = 0; i < zones.Count; i++)
                {
                    if (zones[i] != null && zones[i].ID == zSnap.ZoneId) { liveZone = zones[i]; break; }
                }
            }
            if (liveZone != null &&
                ThingScribeSerializer.TrySerializeExposable(liveZone, out string afterXml) &&
                !string.Equals(zSnap.BeforeXml, afterXml, StringComparison.Ordinal) &&
                ThingScribeSerializer.TryBuildExposableTopLevelDiff(zSnap.BeforeXml, afterXml, out string diffXml))
            {
                ColonyStateSync.EmitStateAction(
                    state.IsClient,
                    zSnap.MapId,
                    ColonyStateActionKind.FishingZoneSettings,
                    zSnap.ZoneId,
                    0,
                    "ZoneScribe",
                    EncodeThingCompXmlPayload(liveZone.GetType().FullName!, diffXml));
            }
        }
    }

    private static ZoneSnapshot? CaptureSelectedZone()
    {
        var zone = Find.Selector?.SelectedZone;
        if (zone?.Map == null) return null;
        if (!ThingScribeSerializer.TrySerializeExposable(zone, out string xml)) return null;
        return new ZoneSnapshot(zone.Map.uniqueID, zone.ID, xml);
    }

    private static CompTargetRef[] CaptureSelectedTargets()
    {
        var selected = Find.Selector?.SelectedObjectsListForReading;
        if (selected == null || selected.Count == 0) return Array.Empty<CompTargetRef>();

        var result = new List<CompTargetRef>(Math.Min(selected.Count, UniversalIntentProtocol.MaxSelectedIds));
        for (int i = 0; i < selected.Count && result.Count < UniversalIntentProtocol.MaxSelectedIds; i++)
        {
            if (selected[i] is ThingWithComps twc && twc.Spawned && twc.Map != null)
            {
                result.Add(new CompTargetRef(twc.Map.uniqueID, twc.thingIDNumber));
            }
        }
        return result.ToArray();
    }

    private static (List<CompSnapshot> Comps, List<HediffSnapshot> Hediffs) CaptureSnapshots(CompTargetRef[] targets)
    {
        var list = new List<CompSnapshot>(targets.Length * 3);
        var hediffList = new List<HediffSnapshot>();
        for (int i = 0; i < targets.Length; i++)
        {
            var tRef = targets[i];
            var map = ColonyStateSync.FindMap(tRef.MapId);
            if (map == null) continue;

            if (ColonyStateSync.FindThingOnMap(map, tRef.ThingId) is not ThingWithComps twc ||
                !twc.Spawned)
                continue;

            bool isPawn = twc is Pawn;
            var comps = twc.AllComps;
            if (comps != null)
            {
                for (int c = 0; c < comps.Count; c++)
                {
                    var comp = comps[c];
                    if (comp == null) continue;
                    if (isPawn && !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                        continue;
                    if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string xml))
                        continue;
                    string typeName = ComponentIdentity.Key(comp);
                    list.Add(new CompSnapshot(tRef.MapId, tRef.ThingId, c, typeName, xml));
                }
            }

            if (twc is Pawn pawn && pawn.health?.hediffSet?.hediffs is { } hediffs)
            {
                for (int h = 0; h < hediffs.Count; h++)
                {
                    var hediff = hediffs[h];
                    if (hediff == null || !ThingScribeSerializer.IsNonCoreModType(hediff.GetType()))
                        continue;
                    if (!ThingScribeSerializer.TrySerializeExposable(hediff, out string hXml))
                        continue;
                    string hTypeName = hediff.GetType().FullName ?? hediff.GetType().Name;
                    hediffList.Add(new HediffSnapshot(
                        tRef.MapId,
                        tRef.ThingId,
                        hediff.loadID,
                        hTypeName,
                        hediff.def?.defName ?? string.Empty,
                        hXml));
                }
            }
        }
        return (list, hediffList);
    }

    public static bool IsExcludedITabType(Type tabType)
    {
        ArgumentNullException.ThrowIfNull(tabType);
        if (ThingScribeSerializer.IsNonCoreModType(tabType))
        {
            // Non-core mod ITabs deriving from ITab_ContentsBase that do NOT override FillTab
            // are pure vanilla container tabs already covered by ContainerFishingPortalSync.
            // Non-core mod ITabs that declare their own FillTab (e.g., Hospitality.ITab_Pawn_Guest,
            // Rimatomics.ITab_FuelStorage, Rimefeller.ITab_ResourceConsole, VPE ITab_Pawn_Psycasts)
            // are allowed so custom mod ThingComp / Hediff mutations inside FillTab sync automatically.
            if (typeof(ITab_ContentsBase).IsAssignableFrom(tabType) &&
                AccessTools.DeclaredMethod(tabType, "FillTab") == null)
            {
                return true;
            }
            return false;
        }

        if (typeof(ITab_PenAutoCut).IsAssignableFrom(tabType))
            return false;

        if (tabType.Name.StartsWith("ITab_Pawn_", StringComparison.Ordinal))
            return true;

        for (int i = 0; i < ExcludedTabBaseTypes.Length; i++)
        {
            if (ExcludedTabBaseTypes[i].IsAssignableFrom(tabType))
                return true;
        }
        return false;
    }
}
