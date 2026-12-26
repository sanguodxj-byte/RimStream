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

namespace RimCoop.Commands;

/// <summary>
/// Generic G3 synchronizer for non-Pawn ThingComp edits performed inside any vanilla or Mod ITab
/// (including multi-select ITabs and Widgets.Dropdown FloatMenus opened from ITabs).
/// Captures Scribe field changes only on interactive GUI events and applies single-ThingComp
/// in-place refreshes without tearing down sibling comps or triggering PostDeSpawn/PostSpawnSetup.
/// </summary>
public static class GenericITabCompSync
{
    private readonly record struct CompTargetRef(int MapId, int ThingId);

    private sealed record TargetSnapshot(CompTargetRef Target, List<ExposableDiffSession.ModCompSnap> Comps,
        List<ExposableDiffSession.ModHediffSnap>? Hediffs);

    private sealed class ZoneSnapshot(int mapId, int zoneId, string beforeXml)
    {
        public int MapId { get; } = mapId;
        public int ZoneId { get; } = zoneId;
        public string BeforeXml { get; } = beforeXml;
    }

    private sealed record ZoneTargetRef(int MapId, int ZoneId);

    private sealed record WorldObjectSnapshot(int WorldObjectId, string TypeFullName, string ShortName, string BeforeXml);

    internal sealed record ForcedApparelSnapshot(Pawn Pawn, Apparel[] BeforeItems, string BeforeCsv, bool IsClient);

    private sealed record DropdownCaptureTarget(
        CompTargetRef[] Things,
        ZoneTargetRef? Zone,
        bool CaptureGlobalComps = false,
        int WorldObjectId = -1,
        CompTargetRef? ForcedApparelPawn = null);

    private sealed record FillTabState(
        bool IsClient,
        List<TargetSnapshot> Snapshots,
        ZoneSnapshot? ZoneSnap = null,
        List<ExposableDiffSession.GlobalCompSnap>? GlobalComps = null,
        WorldObjectSnapshot? WorldObjSnap = null,
        ForcedApparelSnapshot? ForcedApparelSnap = null);

    private sealed class InspectTabHubFrameState
    {
        public FillTabState? GenericState;
        public ColonyStateSync.BillTabBeforeState BillsState;
        public bool HasBillsState;
        public (Pawn? Pawn, MedicalCareCategory MedCare, bool SelfTend, bool IsClient) HealthCareState;
        public bool HasHealthCareState;
        public ForcedApparelSnapshot? GearForcedApparelState;
        public (CompHoldingPlatformTarget? Comp, int Packed, bool IsClient) EntityState;
        public bool HasEntityState;
        public ColonyStateSync.VisitorTabBeforeState VisitorState;
        public bool HasVisitorState;
        public (Thing? Studiable, CompStudiable? Comp, bool Enabled, bool IsClient) StudyNotesState;
        public bool HasStudyNotesState;
        public (Pawn? Pawn, int Packed, bool IsClient) TrainingFlagsState;
        public bool HasTrainingFlagsState;
        public (Pawn? Pawn, bool AwaitingExecution, bool IsClient) CharacterGuiltState;
        public bool HasCharacterGuiltState;
        public (List<(Pawn Pawn, bool BeCarried)>? Entries, bool IsClient) CaravanHealthState;
        public bool HasCaravanHealthState;
        public bool SetDirectDropTab;
        public bool SetFormingCaravanTab;
    }

    private static readonly DropdownOptionTagTable<DropdownCaptureTarget> DropdownTargetsByOption = new();
    private static FieldInfo? _closureInspectTabField;
    private static CompTargetRef[]? _activeDropdownCaptureTargets;
    private static ZoneTargetRef? _activeDropdownCaptureZone;
    private static bool _activeDropdownCaptureGlobalComps;
    private static int _activeDropdownCaptureWorldObjectId = -1;
    private static CompTargetRef? _activeDropdownCaptureForcedApparelPawn;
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
            Log.Warning("[RimCoop.Commands] Could not resolve InspectTabBase.DoTabGUI ImmediateWindow closure; falling back to base FillTab.");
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
            SendUnicastCompOrHediffCorrection(act, sourcePeerId, typeName, liveXml);
        }
        return false;
    }

    internal static void SendUnicastCompOrHediffCorrection(
        in ColonyStateActionPayload act,
        int sourcePeerId,
        string typeName,
        string liveXml)
    {
        if (sourcePeerId <= 0) return;
        string payload = EncodeThingCompXmlPayload(typeName, "CORRECTION:" + liveXml);
        if (System.Text.Encoding.UTF8.GetByteCount(payload) <= ColonyStateProtocol.MaxXmlBytes)
        {
            var reply = act with { Sequence = 0, XmlPayload = payload };
            if (!RimCoopSession.TrySendToPeer(sourcePeerId, RimCoop.Net.PacketType.ColonyStateAction,
                    ColonyStateProtocol.EncodeColonyStateAction(reply)))
                RimCoopSession.HostServer?.DisconnectPeer(sourcePeerId);
        }
        else
        {
            RimCoopSession.HostServer?.DisconnectPeer(sourcePeerId);
        }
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
        if (twc is Pawn && !ThingScribeSerializer.IsSyncablePawnInspectComp(comp))
            return false;

        if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string liveXml))
            return false;
        if (isHost && sourcePeerId > 0 &&
            !MirrorPartialStateGuard.ValidateHostCompOrHediffWrite(sourcePeerId, twc, comp, liveXml, diffXml))
        {
            SendUnicastCompOrHediffCorrection(act, sourcePeerId, compTypeFullName, liveXml);
            return false;
        }
        if (!TryMergeEdit(act, isHost, sourcePeerId, compTypeFullName, liveXml, diffXml, out string mergedXml))
            return false;
        if (isHost && sourcePeerId > 0 &&
            !MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(sourcePeerId, liveXml, mergedXml, map))
        {
            SendUnicastCompOrHediffCorrection(act, sourcePeerId, compTypeFullName, liveXml);
            return false;
        }
        if (string.Equals(liveXml, mergedXml, StringComparison.Ordinal)) return true;

        if (twc is Pawn pawnTarget)
            return ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawnTarget, act.IntParam, compTypeFullName, mergedXml, map);

        bool refreshed = ThingScribeSerializer.TryRefreshThingCompInPlace(comp, mergedXml, map);
        if (refreshed && comp is CompGenepackContainer genepackContainer)
            ReconcileGenepackTargetContainers(map, genepackContainer, notifyHostRefresh: isHost);
        return refreshed;
    }

    internal static void ReconcileGenepackTargetContainers(Map map, CompGenepackContainer container, bool notifyHostRefresh = false)
    {
        ThingScribeSerializer.ReconcileGenepackTargetContainers(
            map,
            container,
            notifyHostRefresh
                ? gp =>
                {
                    if (gp.Spawned)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(gp, map);
                }
                : null);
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
                h.def?.defName != act.DefName || !ExposableDiffSession.IsModStatefulHediff(h))
                return false;
            target = h;
        }

        if (diffXml.StartsWith("FULL:", StringComparison.Ordinal))
        {
            // FULL is a creation notice. Never overwrite a sibling with the same def,
            // or load a stale creation over an already-live instance.
            if (target != null) return false;
            if (isHost && sourcePeerId > 0 && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, pawn))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                return false;
            }
            string fullXml = diffXml.Substring(5);
            var hediffType = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(hediffTypeFullName);
            if (isHost && sourcePeerId > 0 &&
                (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(sourcePeerId, hediffType) != DefDegradationReason.None ||
                 MirrorPartialStateGuard.ClassifyDefOnHost(sourcePeerId, DefDatabase<HediffDef>.GetNamedSilentFail(act.DefName)) != DefDegradationReason.None ||
                 !MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(sourcePeerId, null, fullXml, map)))
            {
                MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                return false;
            }
            bool allowedHediffType = hediffType != null && !hediffType.IsAbstract &&
                typeof(Hediff).IsAssignableFrom(hediffType) &&
                (ThingScribeSerializer.IsNonCoreModType(hediffType) || hediffType == typeof(HediffWithComps));
            if (!allowedHediffType)
                return false;
            if (Activator.CreateInstance(hediffType!, nonPublic: true) is not Hediff created)
                return false;
            if (!ThingScribeSerializer.TryRefreshExposableInPlace(created, fullXml, map))
                return false;
            created.pawn = pawn;
            if (created.def == null && !string.IsNullOrEmpty(act.DefName))
                created.def = DefDatabase<HediffDef>.GetNamedSilentFail(act.DefName);
            if (created.def?.defName != act.DefName || created.loadID != act.IntParam ||
                created.def.hediffClass != hediffType ||
                (!ExposableDiffSession.IsModStatefulHediff(created) && !ExposableDiffSession.IsModStatefulHediffDef(created.def)))
                return false;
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
        if (isHost && sourcePeerId > 0 &&
            !MirrorPartialStateGuard.ValidateHostCompOrHediffWrite(sourcePeerId, pawn, target, liveXml, diffXml))
        {
            SendUnicastCompOrHediffCorrection(act, sourcePeerId, hediffTypeFullName, liveXml);
            return false;
        }
        if (!TryMergeEdit(act, isHost, sourcePeerId, hediffTypeFullName, liveXml, diffXml, out string mergedXml))
            return false;
        if (isHost && sourcePeerId > 0 &&
            !MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(sourcePeerId, liveXml, mergedXml, map))
        {
            SendUnicastCompOrHediffCorrection(act, sourcePeerId, hediffTypeFullName, liveXml);
            return false;
        }
        if (string.Equals(liveXml, mergedXml, StringComparison.Ordinal)) return true;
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

        if (tab is ITab_Bills || tab is ITab_Pawn_Health)
        {
            ColonyStateSync.SetActiveBillDropdownGiver(ColonyStateSync.ResolveBillsTabGiver(tab));
            if (ColonyStateSync.TryBeginBillsTabCapture(tab, out var billsBefore))
            {
                frame ??= new InspectTabHubFrameState();
                frame.BillsState = billsBefore;
                frame.HasBillsState = true;
            }
        }

        if (tab is ITab_Pawn_Health && TryBeginHealthTabCareCapture(out var healthCareBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.HealthCareState = healthCareBefore;
            frame.HasHealthCareState = true;
        }

        if (tab is ITab_Pawn_Gear && TryBeginGearForcedApparelCapture(out var gearForcedBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.GearForcedApparelState = gearForcedBefore;
            _activeDropdownCaptureForcedApparelPawn = new CompTargetRef(
                gearForcedBefore!.Pawn.MapHeld?.uniqueID ?? -1,
                gearForcedBefore.Pawn.thingIDNumber);
        }

        if (tab is ITab_Entity && ColonyStateSync.TryBeginEntityTabCapture(out var entityBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.EntityState = entityBefore;
            frame.HasEntityState = true;
        }

        if (tab is ITab_Pawn_Visitor && ColonyStateSync.TryBeginVisitorTabCapture(out var visitorBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.VisitorState = visitorBefore;
            frame.HasVisitorState = true;
        }

        if (tab is ITab_StudyNotes && TryBeginStudyNotesCapture(out var studyBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.StudyNotesState = studyBefore;
            frame.HasStudyNotesState = true;
        }

        if (tab is ITab_Pawn_Training && TryBeginTrainingFlagsCapture(out var trainBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.TrainingFlagsState = trainBefore;
            frame.HasTrainingFlagsState = true;
        }

        if (tab is ITab_Pawn_Character && TryBeginCharacterGuiltCapture(out var guiltBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.CharacterGuiltState = guiltBefore;
            frame.HasCharacterGuiltState = true;
        }

        if (tab is WITab_Caravan_Health && TryBeginCaravanHealthCapture(out var caravanHealthBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.CaravanHealthState = caravanHealthBefore;
            frame.HasCaravanHealthState = true;
        }

        if (tab is ITab_ContentsBooks or ITab_ContentsOutfitStand && MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            frame ??= new InspectTabHubFrameState();
            frame.SetDirectDropTab = true;
            ContainerFishingPortalSync.SetActiveDirectDropTab((ITab_ContentsBase)tab);
        }

        if (tab is ITab_Pawn_FormingCaravan fcTab && MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            frame ??= new InspectTabHubFrameState();
            frame.SetFormingCaravanTab = true;
            ContainerFishingPortalSync.SetActiveFormingCaravanTab(fcTab);
        }

        if (!IsExcludedITabType(tab.GetType()) && TryBeginGenericFillTabCapture(tab, out var genericBefore))
        {
            frame ??= new InspectTabHubFrameState();
            frame.GenericState = genericBefore;
        }

        __state = frame;
    }

    private static void InspectTabBase_DoTabGuiClosure_Postfix(InspectTabHubFrameState? __state)
    {
        _activeDropdownCaptureTargets = null;
        _activeDropdownCaptureZone = null;
        _activeDropdownCaptureGlobalComps = false;
        _activeDropdownCaptureWorldObjectId = -1;
        _activeDropdownCaptureForcedApparelPawn = null;
        ColonyStateSync.RestoreActiveBillDropdownTarget(null);
        if (__state == null)
            return;

        if (__state.SetDirectDropTab)
            ContainerFishingPortalSync.ClearActiveDirectDropTab();
        if (__state.SetFormingCaravanTab)
            ContainerFishingPortalSync.ClearActiveFormingCaravanTab();

        if (MirrorSyncRuntime.IsApplyingRemote)
            return;

        if (__state.HasBillsState)
            ColonyStateSync.EndBillsTabCapture(__state.BillsState);

        if (__state.HasHealthCareState)
            EndHealthTabCareCapture(__state.HealthCareState);

        if (__state.GearForcedApparelState != null)
            EndForcedApparelCapture(__state.GearForcedApparelState);

        if (__state.HasEntityState)
            ColonyStateSync.EndEntityTabCapture(__state.EntityState);

        if (__state.HasVisitorState)
            ColonyStateSync.EndVisitorTabCapture(__state.VisitorState);

        if (__state.HasStudyNotesState)
            EndStudyNotesCapture(__state.StudyNotesState);

        if (__state.HasTrainingFlagsState)
            EndTrainingFlagsCapture(__state.TrainingFlagsState);

        if (__state.HasCharacterGuiltState)
            EndCharacterGuiltCapture(__state.CharacterGuiltState);

        if (__state.HasCaravanHealthState)
            EndCaravanHealthCapture(__state.CaravanHealthState);

        if (__state.GenericState != null)
            PublishDiffs(__state.GenericState);
    }

    private static bool TryBeginHealthTabCareCapture(out (Pawn? Pawn, MedicalCareCategory MedCare, bool SelfTend, bool IsClient) state)
    {
        state = default;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        var sel = Find.Selector?.SingleSelectedThing;
        Pawn? pawn = (sel as Corpse)?.InnerPawn ?? sel as Pawn;
        if (pawn?.playerSettings == null) return false;
        ColonyStateSync.ClearOverviewTabHandledFlags();
        state = (pawn, pawn.playerSettings.medCare, pawn.playerSettings.selfTend, isClient);
        return true;
    }

    internal static void EndHealthTabCareCapture((Pawn? Pawn, MedicalCareCategory MedCare, bool SelfTend, bool IsClient) state)
    {
        try
        {
            var pawn = state.Pawn;
            if (pawn?.playerSettings == null || MirrorSyncRuntime.IsApplyingRemote) return;
            bool selfTendChanged = pawn.playerSettings.selfTend != state.SelfTend;
            bool medCareChanged = pawn.playerSettings.medCare != state.MedCare;
            if (!selfTendChanged && !medCareChanged) return;

            if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
            {
                if (selfTendChanged) pawn.playerSettings.selfTend = state.SelfTend;
                if (medCareChanged) pawn.playerSettings.medCare = state.MedCare;
                return;
            }

            if (selfTendChanged && ColonyStateSync.OverviewTabHandledSelfTendPawnId != pawn.thingIDNumber)
                ColonyStateSync.EmitPawnSelfTendChange(pawn, pawn.playerSettings.selfTend, state.IsClient);
            if (medCareChanged && ColonyStateSync.OverviewTabHandledMedCarePawnId != pawn.thingIDNumber)
                ColonyStateSync.EmitPawnMedicalCareChange(pawn, pawn.playerSettings.medCare, state.IsClient);
        }
        finally
        {
            ColonyStateSync.ClearOverviewTabHandledFlags();
        }
    }

    internal static string FormatForcedApparelIdsCsv(IReadOnlyList<Apparel>? list)
    {
        if (list == null || list.Count == 0) return string.Empty;
        var ids = new List<int>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var ap = list[i];
            if (ap != null && !ap.Destroyed && !ids.Contains(ap.thingIDNumber))
                ids.Add(ap.thingIDNumber);
        }
        if (ids.Count == 0) return string.Empty;
        ids.Sort();
        return string.Join(",", ids);
    }

    internal static bool TryCaptureForcedApparelSnapshot(Pawn? pawn, bool isClient, out ForcedApparelSnapshot? snap)
    {
        snap = null;
        var forced = pawn?.outfits?.forcedHandler?.ForcedApparel;
        if (pawn == null || forced == null) return false;
        var items = forced.Count > 0 ? forced.ToArray() : Array.Empty<Apparel>();
        snap = new ForcedApparelSnapshot(pawn, items, FormatForcedApparelIdsCsv(items), isClient);
        return true;
    }

    private static bool TryBeginGearForcedApparelCapture(out ForcedApparelSnapshot? state)
    {
        state = null;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        var sel = Find.Selector?.SingleSelectedThing;
        Pawn? pawn = (sel as Corpse)?.InnerPawn ?? sel as Pawn;
        return TryCaptureForcedApparelSnapshot(pawn, isClient, out state);
    }

    internal static void EndForcedApparelCapture(ForcedApparelSnapshot? snap)
    {
        if (snap?.Pawn?.outfits?.forcedHandler?.ForcedApparel is not { } forced || MirrorSyncRuntime.IsApplyingRemote)
            return;
        string afterCsv = FormatForcedApparelIdsCsv(forced);
        if (string.Equals(afterCsv, snap.BeforeCsv, StringComparison.Ordinal))
            return;
        if (snap.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            RestoreForcedApparel(forced, snap.BeforeItems);
            return;
        }
        int mapId = snap.Pawn.MapHeld?.uniqueID ?? -1;
        bool sent = ColonyStateSync.EmitStateAction(
            snap.IsClient, mapId, ColonyStateActionKind.PawnMedicalCareUpdate,
            snap.Pawn.thingIDNumber, 0, "forcedApparelIds", afterCsv);
        if (snap.IsClient && !sent)
        {
            RestoreForcedApparel(forced, snap.BeforeItems);
            NotifyClientSendFailed();
        }
    }

    private static void RestoreForcedApparel(List<Apparel> target, IReadOnlyList<Apparel> before)
    {
        target.Clear();
        for (int i = 0; i < before.Count; i++)
        {
            if (before[i] != null) target.Add(before[i]);
        }
    }

    private static void NotifyClientSendFailed() => ColonyStateSync.NotifyClientSendFailed();

    private static bool TryBeginStudyNotesCapture(out (Thing? Studiable, CompStudiable? Comp, bool Enabled, bool IsClient) state)
    {
        state = default;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        var sel = Find.Selector?.SingleSelectedThing;
        Thing? studiable = (sel as Building_HoldingPlatform)?.HeldPawn ?? sel;
        var comp = studiable?.TryGetComp<CompStudiable>();
        if (studiable == null || comp == null) return false;
        state = (studiable, comp, comp.studyEnabled, isClient);
        return true;
    }

    internal static void EndStudyNotesCapture((Thing? Studiable, CompStudiable? Comp, bool Enabled, bool IsClient) state)
    {
        if (state.Studiable == null || state.Comp == null || state.Comp.studyEnabled == state.Enabled) return;
        if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            state.Comp.studyEnabled = state.Enabled;
            return;
        }
        int mapId = state.Studiable.MapHeld?.uniqueID ?? -1;
        bool sent = ColonyStateSync.EmitStateAction(
            state.IsClient, mapId, ColonyStateActionKind.PawnMedicalCareUpdate,
            state.Studiable.thingIDNumber, state.Comp.studyEnabled ? 1 : 0, "studyEnabled");
        if (state.IsClient && !sent)
        {
            state.Comp.studyEnabled = state.Enabled;
            NotifyClientSendFailed();
        }
    }

    private static bool TryBeginTrainingFlagsCapture(out (Pawn? Pawn, int Packed, bool IsClient) state)
    {
        state = default;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        if (Find.Selector?.SingleSelectedThing is not Pawn pawn || pawn.playerSettings == null) return false;
        int packed = PackTrainingFlags(pawn.playerSettings);
        state = (pawn, packed, isClient);
        return true;
    }

    internal static void EndTrainingFlagsCapture((Pawn? Pawn, int Packed, bool IsClient) state)
    {
        if (state.Pawn?.playerSettings == null) return;
        int after = PackTrainingFlags(state.Pawn.playerSettings);
        if (after == state.Packed) return;
        if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            state.Pawn.playerSettings.followDrafted = (state.Packed & 1) != 0;
            state.Pawn.playerSettings.followFieldwork = (state.Packed & 2) != 0;
            state.Pawn.playerSettings.animalForage = (state.Packed & 4) != 0;
            state.Pawn.playerSettings.animalDig = (state.Packed & 8) != 0;
            return;
        }
        int mapId = state.Pawn.MapHeld?.uniqueID ?? -1;
        bool sent = ColonyStateSync.EmitStateAction(
            state.IsClient, mapId, ColonyStateActionKind.PawnMedicalCareUpdate,
            state.Pawn.thingIDNumber, after, "trainingFlags");
        if (state.IsClient && !sent)
        {
            state.Pawn.playerSettings.followDrafted = (state.Packed & 1) != 0;
            state.Pawn.playerSettings.followFieldwork = (state.Packed & 2) != 0;
            state.Pawn.playerSettings.animalForage = (state.Packed & 4) != 0;
            state.Pawn.playerSettings.animalDig = (state.Packed & 8) != 0;
            NotifyClientSendFailed();
        }
    }

    private static int PackTrainingFlags(Pawn_PlayerSettings ps) =>
        (ps.followDrafted ? 1 : 0) |
        (ps.followFieldwork ? 2 : 0) |
        (ps.animalForage ? 4 : 0) |
        (ps.animalDig ? 8 : 0);

    private static bool TryBeginCharacterGuiltCapture(out (Pawn? Pawn, bool AwaitingExecution, bool IsClient) state)
    {
        state = default;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        if (Find.Selector?.SingleSelectedThing is not Pawn pawn || pawn.guilt == null) return false;
        state = (pawn, pawn.guilt.awaitingExecution, isClient);
        return true;
    }

    internal static void EndCharacterGuiltCapture((Pawn? Pawn, bool AwaitingExecution, bool IsClient) state)
    {
        if (state.Pawn?.guilt == null || state.Pawn.guilt.awaitingExecution == state.AwaitingExecution) return;
        if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
        {
            state.Pawn.guilt.awaitingExecution = state.AwaitingExecution;
            return;
        }
        int mapId = state.Pawn.MapHeld?.uniqueID ?? -1;
        bool sent = ColonyStateSync.EmitStateAction(
            state.IsClient, mapId, ColonyStateActionKind.PawnMedicalCareUpdate,
            state.Pawn.thingIDNumber, state.Pawn.guilt.awaitingExecution ? 1 : 0, "awaitingExecution");
        if (state.IsClient && !sent)
        {
            state.Pawn.guilt.awaitingExecution = state.AwaitingExecution;
            NotifyClientSendFailed();
        }
    }

    private static bool TryBeginCaravanHealthCapture(out (List<(Pawn Pawn, bool BeCarried)>? Entries, bool IsClient) state)
    {
        state = default;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return false;
        var ev = Event.current;
        if (ev == null || ev.type is not (EventType.MouseDown or EventType.MouseUp or EventType.MouseDrag or EventType.KeyDown or EventType.KeyUp or EventType.Used))
            return false;
        if (Find.WorldSelector?.SingleSelectedObject is not Caravan caravan) return false;
        var pawns = caravan.PawnsListForReading;
        if (pawns == null || pawns.Count == 0) return false;

        var list = new List<(Pawn, bool)>(pawns.Count);
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p?.health != null)
                list.Add((p, p.health.beCarriedByCaravanIfSick));
        }
        if (list.Count == 0) return false;
        state = (list, isClient);
        return true;
    }

    private static void EndCaravanHealthCapture((List<(Pawn Pawn, bool BeCarried)>? Entries, bool IsClient) state)
    {
        if (state.Entries == null) return;
        bool sendFailed = false;
        for (int i = 0; i < state.Entries.Count; i++)
        {
            var (pawn, before) = state.Entries[i];
            if (pawn?.health == null || pawn.health.beCarriedByCaravanIfSick == before) continue;
            if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
            {
                pawn.health.beCarriedByCaravanIfSick = before;
                continue;
            }
            bool sent = ColonyStateSync.EmitStateAction(
                state.IsClient, -1, ColonyStateActionKind.PawnMedicalCareUpdate,
                pawn.thingIDNumber, pawn.health.beCarriedByCaravanIfSick ? 1 : 0, "beCarriedIfSick");
            if (state.IsClient && !sent)
            {
                pawn.health.beCarriedByCaravanIfSick = before;
                sendFailed = true;
            }
        }
        if (sendFailed) NotifyClientSendFailed();
    }

    private static bool TryBeginGenericFillTabCapture(InspectTabBase tab, out FillTabState? state)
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

        bool isNonCoreTab = ThingScribeSerializer.IsNonCoreModType(tab.GetType());
        // Container item-list tabs (e.g. AdaptiveStorage.ContentsITab, LWM DeepStorage) inspect/scroll
        // hundreds of stored items and never mutate global GameComponents; skipping CaptureGlobalComps
        // prevents full-world GameComponent Scribe scans on every click/scroll inside large containers.
        bool captureGlobalComps = isNonCoreTab && tab is not ITab_ContentsBase && ev!.type != EventType.ScrollWheel;
        var targets = CaptureSelectedTargets();
        ZoneSnapshot? zoneSnap = CaptureSelectedZone();
        var snapshots = targets.Length > 0 ? CaptureSnapshots(targets) : new List<TargetSnapshot>(0);
        List<ExposableDiffSession.GlobalCompSnap>? globalComps = captureGlobalComps
            ? ExposableDiffSession.CaptureGlobalComps(Current.Game?.CurrentMap)
            : null;
        WorldObjectSnapshot? worldObjSnap = isNonCoreTab && tab is WITab
            ? CaptureSelectedNonCoreWorldObject()
            : null;

        bool hasGlobals = globalComps != null && globalComps.Count > 0;
        if (snapshots.Count == 0 && zoneSnap == null && !hasGlobals && worldObjSnap == null)
            return false;

        state = new FillTabState(isClient, snapshots, zoneSnap, globalComps, worldObjSnap);
        _activeDropdownCaptureTargets = targets;
        _activeDropdownCaptureZone = zoneSnap != null ? new ZoneTargetRef(zoneSnap.MapId, zoneSnap.ZoneId) : null;
        _activeDropdownCaptureGlobalComps = captureGlobalComps;
        _activeDropdownCaptureWorldObjectId = worldObjSnap?.WorldObjectId ?? -1;
        return true;
    }

    private static WorldObjectSnapshot? CaptureSelectedNonCoreWorldObject()
    {
        var wo = Find.World?.UI?.selector?.SingleSelectedObject;
        if (wo == null || wo.Destroyed || !ThingScribeSerializer.IsNonCoreModType(wo.GetType()))
            return null;
        if (!ThingScribeSerializer.TrySerializeExposable(wo, out string xml))
            return null;
        return new WorldObjectSnapshot(wo.ID, wo.GetType().FullName ?? wo.GetType().Name, wo.GetType().Name, xml);
    }

    private static WorldObjectSnapshot? CaptureNonCoreWorldObjectById(int worldObjectId)
    {
        var wo = EntityLookup.FindUniqueWorldObject(worldObjectId);
        if (wo == null || wo.Destroyed || !ThingScribeSerializer.IsNonCoreModType(wo.GetType()))
            return null;
        if (!ThingScribeSerializer.TrySerializeExposable(wo, out string xml))
            return null;
        return new WorldObjectSnapshot(wo.ID, wo.GetType().FullName ?? wo.GetType().Name, wo.GetType().Name, xml);
    }

    internal static void SetActiveDropdownTarget(ThingWithComps? target)
    {
        if (target?.Map != null && target.Spawned)
            _activeDropdownCaptureTargets = new[] { new CompTargetRef(target.Map.uniqueID, target.thingIDNumber) };
        else
            _activeDropdownCaptureTargets = null;

        if (target is Pawn pawn && pawn.outfits?.forcedHandler != null)
            _activeDropdownCaptureForcedApparelPawn = new CompTargetRef(pawn.MapHeld?.uniqueID ?? -1, pawn.thingIDNumber);
        else
            _activeDropdownCaptureForcedApparelPawn = null;
    }

    internal static void SetActiveDropdownTargets(IReadOnlyList<Pawn>? pawns, int limit = 128)
    {
        if (pawns == null || pawns.Count == 0 || limit <= 0)
        {
            _activeDropdownCaptureTargets = null;
            return;
        }
        int count = Math.Min(pawns.Count, limit);
        List<CompTargetRef>? list = null;
        for (int i = 0; i < count; i++)
        {
            var p = pawns[i];
            if (p?.Map != null && p.Spawned)
                (list ??= new List<CompTargetRef>(count)).Add(new CompTargetRef(p.Map.uniqueID, p.thingIDNumber));
        }
        _activeDropdownCaptureTargets = list is { Count: > 0 } ? list.ToArray() : null;
    }

    internal static void ClearActiveDropdownTarget()
    {
        _activeDropdownCaptureTargets = null;
        _activeDropdownCaptureZone = null;
        _activeDropdownCaptureGlobalComps = false;
        _activeDropdownCaptureWorldObjectId = -1;
        _activeDropdownCaptureForcedApparelPawn = null;
        ColonyStateSync.RestoreActiveBillDropdownTarget(null);
    }

    private static void WindowStack_Add_Postfix(Window __0)
    {
        var targets = _activeDropdownCaptureTargets;
        var zoneTarget = _activeDropdownCaptureZone;
        bool captureGlobals = _activeDropdownCaptureGlobalComps;
        int worldObjId = _activeDropdownCaptureWorldObjectId;
        var forcedPawn = _activeDropdownCaptureForcedApparelPawn;
        if ((targets == null || targets.Length == 0) && zoneTarget == null && !captureGlobals && worldObjId < 0 && !forcedPawn.HasValue) return;
        if (__0 is not FloatMenu menu) return;

        var options = DropdownOptionCapture.Options(menu);
        if (options == null || options.Count == 0) return;

        DropdownTargetsByOption.Tag(options,
            new DropdownCaptureTarget(targets ?? Array.Empty<CompTargetRef>(), zoneTarget, captureGlobals, worldObjId, forcedPawn));
    }

    internal static object? BeginDropdownOptionCapture(FloatMenuOption? option)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || option == null || option.Disabled) return null;
        if (!DropdownTargetsByOption.TryGet(option, out var capture))
            return null;
        if (capture.Things.Length == 0 && capture.Zone == null && !capture.CaptureGlobalComps &&
            capture.WorldObjectId < 0 && !capture.ForcedApparelPawn.HasValue)
            return null;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost && UniversalConfigDialogRelay.TestEmitOverride == null) return null;
        if (isClient && !MirrorWorldBootstrap.IsMirrorWorldReady && UniversalConfigDialogRelay.TestEmitOverride == null) return null;

        var snapshots = capture.Things.Length > 0 ? CaptureSnapshots(capture.Things) : new List<TargetSnapshot>();
        ZoneSnapshot? zoneSnap = capture.Zone != null ? CaptureZoneById(capture.Zone.MapId, capture.Zone.ZoneId) : null;
        List<ExposableDiffSession.GlobalCompSnap>? globalComps = capture.CaptureGlobalComps
            ? ExposableDiffSession.CaptureGlobalComps(Current.Game?.CurrentMap)
            : null;
        WorldObjectSnapshot? worldObjSnap = capture.WorldObjectId >= 0
            ? CaptureNonCoreWorldObjectById(capture.WorldObjectId)
            : null;
        ForcedApparelSnapshot? forcedApparelSnap = null;
        if (capture.ForcedApparelPawn is { } fp)
        {
            var fpPawn = EntityLookup.FindPawnEverywhere(fp.MapId, fp.ThingId);
            TryCaptureForcedApparelSnapshot(fpPawn, isClient || UniversalConfigDialogRelay.TestEmitOverride != null && !isHost, out forcedApparelSnap);
        }
        bool hasGlobals = globalComps != null && globalComps.Count > 0;
        if (snapshots.Count == 0 && zoneSnap == null && !hasGlobals && worldObjSnap == null && forcedApparelSnap == null) return null;

        return new FillTabState(
            isClient || (UniversalConfigDialogRelay.TestEmitOverride != null && !isHost),
            snapshots, zoneSnap, globalComps, worldObjSnap, forcedApparelSnap);
    }

    private static ZoneSnapshot? CaptureZoneById(int mapId, int zoneId)
    {
        var map = ColonyStateSync.FindMap(mapId);
        var zones = map?.zoneManager?.AllZones;
        if (zones == null) return null;
        for (int i = 0; i < zones.Count; i++)
        {
            if (zones[i] != null && zones[i].ID == zoneId)
            {
                return ThingScribeSerializer.TrySerializeExposable(zones[i], out string xml)
                    ? new ZoneSnapshot(mapId, zoneId, xml)
                    : null;
            }
        }
        return null;
    }

    internal static void EndDropdownOptionCapture(object? stateObj)
    {
        if (stateObj is not FillTabState state || MirrorSyncRuntime.IsApplyingRemote) return;
        PublishDiffs(state);
    }

    private static bool PublishDiffs(FillTabState state)
    {
        bool anyEmitted = false;
        if (state.ForcedApparelSnap != null)
            EndForcedApparelCapture(state.ForcedApparelSnap);

        if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
            return false;

        foreach (var snap in state.Snapshots)
        {
            var map = ColonyStateSync.FindMap(snap.Target.MapId);
            if (map == null || ColonyStateSync.FindThingOnMap(map, snap.Target.ThingId) is not ThingWithComps twc ||
                !twc.Spawned) continue;

            ExposableDiffSession.FlushThingCompsDiff(snap.Target.MapId, twc, snap.Comps, state.IsClient,
                advanceBaseline: false);
            anyEmitted = true;
            if (twc is Pawn pawn && snap.Hediffs is { Count: > 0 } hediffs)
            {
                ExposableDiffSession.FlushPawnHediffsDiff(snap.Target.MapId, pawn, hediffs, state.IsClient,
                    advanceBaseline: false, detectAddedNonCoreHediffs: false);
                anyEmitted = true;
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
                if (ColonyStateSync.EmitStateAction(
                        state.IsClient,
                        zSnap.MapId,
                        ColonyStateActionKind.FishingZoneSettings,
                        zSnap.ZoneId,
                        0,
                        "ZoneScribe",
                        EncodeThingCompXmlPayload(liveZone.GetType().FullName!, diffXml)))
                {
                    anyEmitted = true;
                }
            }
        }

        if (state.GlobalComps != null)
        {
            for (int i = 0; i < state.GlobalComps.Count; i++)
            {
                var gc = state.GlobalComps[i];
                if (!gc.TryBuildEdit(out _, out string encoded)) continue;
                if (ColonyStateSync.EmitStateAction(
                        state.IsClient,
                        gc.MapId,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        0,
                        gc.Scope,
                        gc.ShortName,
                        encoded))
                {
                    anyEmitted = true;
                }
            }
        }

        if (state.WorldObjSnap is { } woSnap)
        {
            var matched = EntityLookup.FindUniqueWorldObject(woSnap.WorldObjectId);
            if (matched != null && !matched.Destroyed &&
                string.Equals(matched.GetType().FullName ?? matched.GetType().Name, woSnap.TypeFullName, StringComparison.Ordinal) &&
                ThingScribeSerializer.TrySerializeExposable(matched, out string afterXml) &&
                !string.Equals(woSnap.BeforeXml, afterXml, StringComparison.Ordinal) &&
                ThingScribeSerializer.TryBuildExposableTopLevelDiff(woSnap.BeforeXml, afterXml, out string diffXml))
            {
                string encoded = EncodeThingCompXmlPayload(woSnap.TypeFullName, diffXml);
                if (encoded.Length <= ColonyStateProtocol.MaxXmlBytes / 2)
                {
                    if (ColonyStateSync.EmitStateAction(
                        state.IsClient,
                        -1,
                        ColonyStateActionKind.ModGlobalComponentScribe,
                        woSnap.WorldObjectId,
                        3, // WorldObject scope
                        woSnap.ShortName,
                        encoded))
                    {
                        anyEmitted = true;
                    }
                }
            }
        }
        return anyEmitted;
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

    private static List<TargetSnapshot> CaptureSnapshots(CompTargetRef[] targets)
    {
        var snapshots = new List<TargetSnapshot>(targets.Length);
        foreach (var target in targets)
        {
            var map = ColonyStateSync.FindMap(target.MapId);
            if (map == null || ColonyStateSync.FindThingOnMap(map, target.ThingId) is not ThingWithComps twc ||
                !twc.Spawned) continue;

            var comps = ExposableDiffSession.CaptureThingComps(twc, nonCoreOnly: twc is Pawn);
            var hediffs = twc is Pawn pawn ? ExposableDiffSession.CapturePawnHediffs(pawn, nonCoreOnly: true) : null;
            if (comps.Count != 0 || hediffs is { Count: > 0 })
                snapshots.Add(new(target, comps, hediffs));
        }
        return snapshots;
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

        if (typeof(ITab_PenAutoCut).IsAssignableFrom(tabType) ||
            typeof(ITab_PenFood).IsAssignableFrom(tabType) ||
            typeof(ITab_ContentsGenepackHolder).IsAssignableFrom(tabType))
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
