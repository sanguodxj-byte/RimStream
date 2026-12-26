using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace RimCoop.Sync;

/// <summary>
/// ClientSyncApplier coordinator: owns client interpolation/inspect/deferral state, Reset & NotifyMapRemoved lifecycle, packet router, and tick/weather sync.
/// </summary>
public enum ClientApplyOutcome : byte
{
    Applied = 0,
    AlreadyAtTarget = 1,
    Deferred = 2,
    MissingDependency = 3,
    DegradedPlaceholder = 4,
    Failed = 5
}

public readonly record struct ClientApplyResult(
    ClientApplyOutcome Outcome,
    int MapId = -1,
    int ThingId = -1,
    string? Reason = null)
{
    public bool IsLiveSuccess =>
        Outcome is ClientApplyOutcome.Applied or ClientApplyOutcome.AlreadyAtTarget;

    public bool CanAdvanceWatermark =>
        Outcome is ClientApplyOutcome.Applied
            or ClientApplyOutcome.AlreadyAtTarget
            or ClientApplyOutcome.DegradedPlaceholder;

    public bool CanRecordEntitySequence =>
        Outcome is ClientApplyOutcome.Applied
            or ClientApplyOutcome.AlreadyAtTarget;
}

public sealed partial class ClientSyncApplier
{
    private readonly Dictionary<int, Pawn> _stagedArrivals = new();
    private readonly SortedDictionary<long, (ClientApplyOutcome Outcome, int MapId, int ThingId)> _unresolvedStateSeqs = new();
    private readonly Dictionary<(int MapId, int ThingId), List<long>> _deferredRefreshSeqByEntity = new();
    private readonly SortedSet<long> _appliedPendingContiguousSeqs = new();
    private long _highestPeerWatermarkSeq;

    public long LastReceivedStateSeq { get; private set; }
    public long LastContiguousAppliedStateSeq { get; private set; }
    public long LastVerifiedStateSeq { get; private set; }
    public ClientApplyResult LastApplyResult { get; private set; } = new(ClientApplyOutcome.AlreadyAtTarget);
    public int UnresolvedStateSeqCount => _unresolvedStateSeqs.Count;

    public void ResetStateSeqWatermarks()
    {
        _unresolvedStateSeqs.Clear();
        _deferredRefreshSeqByEntity.Clear();
        _appliedPendingContiguousSeqs.Clear();
        _highestPeerWatermarkSeq = 0;
        LastReceivedStateSeq = 0;
        LastContiguousAppliedStateSeq = 0;
        LastVerifiedStateSeq = 0;
        LastApplyResult = new(ClientApplyOutcome.AlreadyAtTarget);
    }

    public void RecordStateSeqOutcome(long seq, ClientApplyResult result)
    {
        LastApplyResult = result;
        if (seq <= 0) return;
        if (seq > LastReceivedStateSeq)
            LastReceivedStateSeq = seq;

        if (result.CanAdvanceWatermark)
        {
            _unresolvedStateSeqs.Remove(seq);
            if (seq <= LastContiguousAppliedStateSeq)
                return;
            _appliedPendingContiguousSeqs.Add(seq);
            DrainAppliedPendingSeqs();
        }
        else
        {
            _appliedPendingContiguousSeqs.Remove(seq);
            _unresolvedStateSeqs[seq] = (result.Outcome, result.MapId, result.ThingId);
            if (result.Outcome == ClientApplyOutcome.Deferred && result.MapId >= 0 && result.ThingId >= 0)
            {
                var entityKey = (result.MapId, result.ThingId);
                if (!_deferredRefreshSeqByEntity.TryGetValue(entityKey, out var seqList))
                {
                    seqList = new List<long>(2);
                    _deferredRefreshSeqByEntity[entityKey] = seqList;
                }
                if (!seqList.Contains(seq))
                    seqList.Add(seq);
            }
        }
    }

    public void ResolveDeferredEntitySeq(int mapId, int thingId, ClientApplyResult result)
    {
        LastApplyResult = result;
        if (!_deferredRefreshSeqByEntity.Remove((mapId, thingId), out var seqList) || seqList.Count == 0)
            return;
        if (result.CanAdvanceWatermark)
        {
            for (int i = 0; i < seqList.Count; i++)
            {
                long seq = seqList[i];
                _unresolvedStateSeqs.Remove(seq);
                if (seq > LastContiguousAppliedStateSeq)
                    _appliedPendingContiguousSeqs.Add(seq);
            }
            DrainAppliedPendingSeqs();
        }
        else
        {
            var restoreKey = (mapId, thingId);
            for (int i = 0; i < seqList.Count; i++)
                _unresolvedStateSeqs[seqList[i]] = (result.Outcome, mapId, thingId);
            _deferredRefreshSeqByEntity[restoreKey] = seqList;
        }
    }

    public void AdvanceContiguousAppliedFromWatermark(long peerWatermarkSeq)
    {
        if (peerWatermarkSeq <= 0) return;
        if (peerWatermarkSeq > LastReceivedStateSeq)
            LastReceivedStateSeq = peerWatermarkSeq;
        if (peerWatermarkSeq > _highestPeerWatermarkSeq)
            _highestPeerWatermarkSeq = peerWatermarkSeq;
        long target = peerWatermarkSeq;
        if (FirstBlockingUnresolvedSeq() is long blocker && blocker <= target)
            target = blocker - 1;
        if (target > LastContiguousAppliedStateSeq)
        {
            LastContiguousAppliedStateSeq = target;
            DrainAppliedPendingSeqs();
        }
    }

    public void RecordVerifiedStateSeq(long verifiedSeq)
    {
        if (verifiedSeq <= 0) return;
        long capped = Math.Min(verifiedSeq, LastContiguousAppliedStateSeq);
        if (capped > LastVerifiedStateSeq)
            LastVerifiedStateSeq = capped;
    }

    private void DrainAppliedPendingSeqs()
    {
        while (true)
        {
            long next = LastContiguousAppliedStateSeq + 1;
            if (FirstBlockingUnresolvedSeq() is long blocker && blocker <= next)
                break;
            if (_appliedPendingContiguousSeqs.Remove(next) ||
                (_highestPeerWatermarkSeq >= next))
            {
                LastContiguousAppliedStateSeq = next;
                continue;
            }
            break;
        }
        while (_appliedPendingContiguousSeqs.Count > 0 && _appliedPendingContiguousSeqs.Min <= LastContiguousAppliedStateSeq)
            _appliedPendingContiguousSeqs.Remove(_appliedPendingContiguousSeqs.Min);
    }

    private long SafeAppliedSequence(long received) =>
        UnresolvedStateSeqCount == 0 ? received : Math.Min(received, LastContiguousAppliedStateSeq);

    // A newer authoritative state supersedes the buffered refresh only after it was
    // applied. Keep failed or unrelated work available for the normal retry path.
    private void CompleteSupersededRefresh(int mapId, int thingId, ClientApplyResult result)
    {
        if (!result.IsLiveSuccess) return;
        if (_deferredSuppressedRefreshes.TryGetValue(thingId, out var pending) && pending.Msg.MapId == mapId)
        {
            _deferredSuppressedRefreshes.Remove(thingId);
            RefreshesDeferredDiscarded++;
        }
        if (_deferredRefreshSeqByEntity.ContainsKey((mapId, thingId)))
            ResolveDeferredEntitySeq(mapId, thingId, result);
    }

    private long EffectiveEntitySeqForRecord()
    {
        long replaySeq = ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq;
        if (UnresolvedStateSeqCount > 0)
            return Math.Min(LastContiguousAppliedStateSeq, replaySeq);
        return replaySeq + 1;
    }

    private void ClearUnresolvedSeqsForRemovedMap(int mapId)
    {
        List<(int MapId, int ThingId)>? entityKeysToRemove = null;
        foreach (var kv in _deferredRefreshSeqByEntity)
        {
            if (kv.Key.MapId == mapId)
                (entityKeysToRemove ??= new List<(int, int)>()).Add(kv.Key);
        }
        if (entityKeysToRemove != null)
        {
            for (int i = 0; i < entityKeysToRemove.Count; i++)
            {
                var key = entityKeysToRemove[i];
                ResolveDeferredEntitySeq(
                    key.MapId,
                    key.ThingId,
                    new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget, key.MapId, key.ThingId, "mapRemoved"));
            }
        }

        List<long>? orphanSeqs = null;
        foreach (var kv in _unresolvedStateSeqs)
        {
            if (kv.Value.MapId == mapId)
                (orphanSeqs ??= new List<long>()).Add(kv.Key);
        }
        if (orphanSeqs != null)
        {
            for (int i = 0; i < orphanSeqs.Count; i++)
            {
                long seq = orphanSeqs[i];
                _unresolvedStateSeqs.Remove(seq);
                if (seq > LastContiguousAppliedStateSeq)
                    _appliedPendingContiguousSeqs.Add(seq);
            }
            DrainAppliedPendingSeqs();
        }
    }

    private long? FirstBlockingUnresolvedSeq()
    {
        foreach (long seq in _unresolvedStateSeqs.Keys)
            return seq;
        return null;
    }
    public int ReferenceBatchesApplied { get; private set; }
    public int LordRefreshesApplied { get; private set; }
    private static readonly FieldInfo? CurTimeSpeedField =
        typeof(TickManager).GetField("curTimeSpeed", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherMovingField =
        typeof(Pawn_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherDestinationField =
        typeof(Pawn_PathFollower).GetField("destination", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherPeModeField =
        typeof(Pawn_PathFollower).GetField("peMode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PlayerSettingsAllowedAreasField =
        typeof(Pawn_PlayerSettings).GetField("allowedAreas", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FactionIdeosPrimaryField =
        typeof(FactionIdeosTracker).GetField("primaryIdeo", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FactionIdeosMinorField =
        typeof(FactionIdeosTracker).GetField("ideosMinor", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnIdeoField =
        typeof(Pawn_IdeoTracker).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnPreviousIdeosField =
        typeof(Pawn_IdeoTracker).GetField("previousIdeos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnBabyIdeoExposureField =
        typeof(Pawn_IdeoTracker).GetField("babyIdeoExposure", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PreceptRoleMultiChosenPawnsCacheField =
        typeof(Precept_RoleMulti).GetField("chosenPawnsCache", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompStyleableSourcePreceptField =
        typeof(CompStyleable).GetField("sourcePrecept", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogBillConfigBillField =
        typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BillLoadIdField =
        typeof(Bill).GetField("loadID", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogRenameBillField =
        typeof(Dialog_Rename<Bill_Production>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogRenamePolicyField =
        typeof(Dialog_Rename<Policy>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogRenameAreaField =
        typeof(Dialog_Rename<Area>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogAreaColorPickerField =
        typeof(Dialog_AllowedAreaColorPicker).GetField("area", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogManageApparelPolicyField =
        typeof(Dialog_ManagePolicies<ApparelPolicy>).GetField("policyInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogManageFoodPolicyField =
        typeof(Dialog_ManagePolicies<FoodPolicy>).GetField("policyInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogManageDrugPolicyField =
        typeof(Dialog_ManagePolicies<DrugPolicy>).GetField("policyInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogManageReadingPolicyField =
        typeof(Dialog_ManagePolicies<ReadingPolicy>).GetField("policyInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogRenameZoneField =
        typeof(Dialog_Rename<Zone>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogRenameStorageField =
        typeof(Dialog_Rename<IRenameable>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogReformIdeoField =
        typeof(Dialog_ReformIdeo).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogReformIdeoNewIdeoField =
        typeof(Dialog_ReformIdeo).GetField("newIdeo", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogEditIdeoStyleItemsField =
        typeof(Dialog_EditIdeoStyleItems).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? DialogEditIdeoStyleItemsEditModeField =
        typeof(Dialog_EditIdeoStyleItems).GetField("editMode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CachedMovePercentageField =
        typeof(Pawn_PathFollower).GetField("cachedMovePercentage", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CachedWillCollideField =
        typeof(Pawn_PathFollower).GetField("cachedWillCollideNextCell", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LastMovedTickField =
        typeof(Pawn_PathFollower).GetField("lastMovedTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? TweenerPosField =
        typeof(PawnTweener).GetField("tweenedPos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DynamicDrawThingsField =
        typeof(DynamicDrawManager).GetField("drawThings", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly FieldInfo? AreaDrawerField =
        typeof(Area).GetField("drawer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchCurrentProjField =
        typeof(ResearchManager).GetField("currentProj", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchProgressField =
        typeof(ResearchManager).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherMovingField =
        typeof(Caravan_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravshipControllerLandingMarkerField =
        typeof(WorldComponent_GravshipController).GetField("landingMarker", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GravshipControllerMoveDesignatorField =
        typeof(WorldComponent_GravshipController).GetField("moveDesignator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherDestTileField =
        typeof(Caravan_PathFollower).GetField("destTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherNextTileField =
        typeof(Caravan_PathFollower).GetField("nextTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostLeftField =
        typeof(Caravan_PathFollower).GetField("nextTileCostLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostTotalField =
        typeof(Caravan_PathFollower).GetField("nextTileCostTotal", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanTweenerPosField =
        typeof(Caravan_Tweener).GetField("tweenedPos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanTweenerLastTickSpringPosField =
        typeof(Caravan_Tweener).GetField("lastTickSpringPos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? TransporterTraveledPctField =
        typeof(TravellingTransporters).GetField("traveledPct", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorldObjectTileField =
        typeof(WorldObject).GetField("tile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? TooltipGiverListGiversField =
        typeof(TooltipGiverList).GetField("givers", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompAssignableAssignedPawnsField =
        typeof(CompAssignableToPawn).GetField("assignedPawns", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompAssignableUninstalledAssignedPawnsField =
        typeof(CompAssignableToPawn).GetField("uninstalledAssignedPawns", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnPlayerSettingsMasterField =
        typeof(Pawn_PlayerSettings).GetField("master", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly HashSet<Thing> TooltipGiverSeenScratch = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<Type, FieldInfo?> CustomWorldTraveledPctCache = new();
    private static readonly ConcurrentDictionary<Type, Action<object>?> PreFinalizeInitInvokerCache = new();
    private static readonly ConcurrentDictionary<Type, bool> ComponentOverridesFinalizeInitCache = new();
    private static readonly ConcurrentDictionary<Type, bool> ComponentFinalizeInitMutatesDynamicDefsCache = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> GizmoScanFieldsCache = new();
    private static readonly Dictionary<string, Window> SyncedPassiveModHudWindows = new(StringComparer.Ordinal);
    private static readonly HashSet<string> FaultedPassiveModHudTypes = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ClientDismissedPassiveHudTypes = new(StringComparer.Ordinal);

    private readonly MirrorPawnInterpolator _poseInterpolator = new();
    private readonly Dictionary<int, Pawn> _pawnLookupScratch = new(32);
    private readonly Dictionary<int, string> _liveJobReports = new(16);
    private readonly Dictionary<int, (string HediffXml, string EquipXml, string ApparelXml)> _lastPawnInspectXml = new(16);
    private readonly Dictionary<int, (ulong AbilitiesHash, ulong EntropyHash, ulong SkillsHash, ulong MemoriesHash)> _lastPawnExtraInspectHash = new(16);
    private readonly Dictionary<(int PawnId, int CompIndex), ulong> _lastPawnCustomCompHash = new(32);
    private readonly List<(double T, float X, float Z, bool Moving)> _motionTrace = new();
    private int _tracePawnId = -1;
    public int MotionTraceRollbacks { get; private set; }
    public int MotionTraceFrames { get; private set; }
    private long _lastInspectRequestMs;
    private int _lastRequestedThingId = -1;
    private readonly Dictionary<int, long> _inspectSuppressUntilMs = new();
    private readonly Dictionary<int, (ThingScribeMessage Msg, Thing? CapturedTarget, PawnInspectSyncMessage? Patient)> _deferredSuppressedRefreshes = new();
    private readonly List<int> _expiredDeferredRefreshIdsScratch = new();
    private readonly HashSet<int> _dirtyResourceMapIds = new();
    private long _lastResourceRefreshMs;
    private readonly Queue<string> _recentSpawns = new();
    private const int MaxRecentSpawnLogs = 16;

    public int SpawnsReceived { get; private set; }
    public int SpawnsDeserializeFailed { get; private set; }
    public int SpawnsApplied { get; private set; }
    public int SpawnsDropped { get; private set; }
    public int DespawnsApplied { get; private set; }
    public int PosesApplied { get; private set; }
    public int RefreshesDeferred { get; private set; }
    public int RefreshesDeferredApplied { get; private set; }
    public int RefreshesDeferredDiscarded { get; private set; }
    public int WorldObjectMoveDeltasApplied { get; private set; }
    public int ResearchDeltasApplied { get; private set; }
    public int DeferredSuppressedCount => _deferredSuppressedRefreshes.Count;
    public int DeferredRefreshEntitySeqCount => _deferredRefreshSeqByEntity.Count;
    public int StagedArrivalsCount => _stagedArrivals.Count;
    public int PendingWorkReservationsCount => _pendingWork.Count;
    public static int GasGridApplies { get; internal set; }
    public static double LastGasGridScribeMs { get; internal set; }
    public static double MaxGasGridScribeMs { get; internal set; }
    public static double LastGasGridMeshMs { get; internal set; }
    public static double MaxGasGridMeshMs { get; internal set; }
    public static int LastGasGridDirtyCells { get; internal set; }
    public double LastWorldRefsApplyMs { get; internal set; }
    public double MaxWorldRefsApplyMs { get; internal set; }
    public double LastLordsApplyMs { get; internal set; }
    public double MaxLordsApplyMs { get; internal set; }
    public double PeakSubstateApplyMs { get; internal set; }
    public string PeakSubstateApplyKind { get; internal set; } = string.Empty;
    public string RecentSpawnsSummary => _recentSpawns.Count == 0 ? "none" : string.Join("; ", _recentSpawns);
    public static int RoomTempPawnsScanned { get; private set; }
    public static int RoomTempPawnsInvalidated { get; private set; }
    public static int RoomTempThoughtsRecomputed { get; private set; }

    public const long InspectRefreshIntervalMs = 120;
    public const long ResourceRefreshIntervalMs = 150;

    private readonly SubstateTransfer _substates = new();
    private readonly Dictionary<int, (string Payload, long RetryAt, int Attempts)> _pendingWork = new();

    internal readonly MapVisualReceiver MapVisuals = new();

    public void Reset()
    {
        UI.MirrorPlaceholderRenderer.ClearAll();
        _stagedArrivals.Clear();
        ResetStateSeqWatermarks();
        ReferenceBatchesApplied = 0;
        LordRefreshesApplied = 0;
        GasGridApplies = 0;
        LastGasGridScribeMs = 0;
        MaxGasGridScribeMs = 0;
        LastGasGridMeshMs = 0;
        MaxGasGridMeshMs = 0;
        LastGasGridDirtyCells = 0;
        LastWorldRefsApplyMs = 0;
        MaxWorldRefsApplyMs = 0;
        LastLordsApplyMs = 0;
        MaxLordsApplyMs = 0;
        PeakSubstateApplyMs = 0;
        PeakSubstateApplyKind = string.Empty;
        MapVisuals.Reset();
        _substates.Reset();
        _pendingWork.Clear();
        _lastInspectRequestMs = 0;
        _lastRequestedThingId = -1;
        _inspectSuppressUntilMs.Clear();
        _deferredSuppressedRefreshes.Clear();
        _expiredDeferredRefreshIdsScratch.Clear();
        _dirtyResourceMapIds.Clear();
        _lastResourceRefreshMs = 0;
        _recentSpawns.Clear();
        _pawnLookupScratch.Clear();
        _liveJobReports.Clear();
        _lastPawnInspectXml.Clear();
        _lastPawnExtraInspectHash.Clear();
        _lastPawnCustomCompHash.Clear();
        _poseInterpolator.Clear();
        _motionTrace.Clear();
        _tracePawnId = -1;
        MotionTraceRollbacks = 0;
        MotionTraceFrames = 0;
        SpawnsReceived = 0;
        SpawnsDeserializeFailed = 0;
        SpawnsApplied = 0;
        SpawnsDropped = 0;
        DespawnsApplied = 0;
        PosesApplied = 0;
        RefreshesDeferred = 0;
        RefreshesDeferredApplied = 0;
        RefreshesDeferredDiscarded = 0;
        WorldObjectMoveDeltasApplied = 0;
        ResearchDeltasApplied = 0;
        ResetRoomTemperatureThoughtDiagnostics();
        ThingScribeSerializer.ClearRecentlyDespawnedPawns();
        ClearSyncedPassiveModHudWindows();
        FaultedPassiveModHudTypes.Clear();
        ClientDismissedPassiveHudTypes.Clear();
        AppliedModComponentFingerprints.Clear();
        Commands.UniversalConfigDialogRelay.ResetSessionTracking();
        Commands.GlobalAndDlcDialogSync.ResetSessionTracking();
        Commands.UniversalFilterRelay.ResetSessionTracking();
        SectorIntegrityReconciler.Shared.ClearClientState();
        TargetedIntegrityRepairer.Shared.ClearClientState();
    }

    public void NotifyMapRemoved(int mapId)
    {
        _pendingWork.Remove(mapId);
        _dirtyResourceMapIds.Remove(mapId);
        if (_deferredSuppressedRefreshes.Count > 0)
        {
            List<int>? toRemove = null;
            foreach (var (thingId, deferred) in _deferredSuppressedRefreshes)
            {
                bool matchesMsg = deferred.Msg.XmlPayload != null && deferred.Msg.MapId == mapId;
                bool matchesPatient = deferred.Patient is { } p && p.MapId == mapId;
                if (matchesMsg || matchesPatient)
                    (toRemove ??= new List<int>()).Add(thingId);
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    int thingId = toRemove[i];
                    _deferredSuppressedRefreshes.Remove(thingId);
                    _inspectSuppressUntilMs.Remove(thingId);
                    RefreshesDeferredDiscarded++;
                }
            }
        }
        ClearUnresolvedSeqsForRemovedMap(mapId);
        MapVisuals.RemoveMap(mapId);
        MapVisuals.Expire(Environment.TickCount64);
        ClientVisualTicker.PruneRemovedMapId(mapId);
        RuntimeStateProviders.NotifyScopedMapRemoved(mapId);
        SectorIntegrityReconciler.Shared.NotifyMapRemoved(mapId);
        UI.MirrorPlaceholderRenderer.RemoveMap(mapId);
        Commands.MirrorPartialStateGuard.ClearMap(mapId);
    }

    public bool TryGetLiveJobReport(int pawnId, out string report)
    {
        return _liveJobReports.TryGetValue(pawnId, out report!) && !string.IsNullOrEmpty(report);
    }

    public void SuppressInspectRefresh(int thingId, long durationMs = 350)
    {
        if (thingId < 0 || durationMs <= 0) return;
        // A rejected edit may return the same authoritative health state as the last poll.
        if (_lastPawnInspectXml.TryGetValue(thingId, out var inspect))
            _lastPawnInspectXml[thingId] = (string.Empty, inspect.EquipXml, inspect.ApparelXml);
        long until = Environment.TickCount64 + durationMs;
        if (!_inspectSuppressUntilMs.TryGetValue(thingId, out long prev) || until > prev)
            _inspectSuppressUntilMs[thingId] = until;
    }

    public void ClearInspectSuppression(int thingId)
    {
        if (thingId < 0) return;
        _inspectSuppressUntilMs.Remove(thingId);
        if (_deferredSuppressedRefreshes.Remove(thingId, out var deferred))
            TryApplyDeferredRefresh(deferred.Msg, deferred.CapturedTarget, deferred.Patient);
    }

    public void DiscardDeferredRefreshAndClearSuppression(int thingId)
    {
        if (thingId < 0) return;
        _inspectSuppressUntilMs.Remove(thingId);
        if (_deferredSuppressedRefreshes.Remove(thingId, out var deferred))
        {
            RefreshesDeferredDiscarded++;
            ResolveDeferredEntitySeq(
                deferred.Msg.MapId,
                deferred.Msg.ThingId,
                new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget, deferred.Msg.MapId, deferred.Msg.ThingId, "supersededByAuthoritativeAction"));
        }
    }

    internal bool IsInspectSuppressed(int thingId, long nowMs)
    {
        if (!_inspectSuppressUntilMs.TryGetValue(thingId, out long until)) return false;
        if (nowMs < until) return true;
        _inspectSuppressUntilMs.Remove(thingId);
        return false;
    }

    public void FlushExpiredDeferredRefreshes(long nowMs)
    {
        if (_deferredSuppressedRefreshes.Count == 0) return;
        _expiredDeferredRefreshIdsScratch.Clear();
        foreach (int thingId in _deferredSuppressedRefreshes.Keys)
        {
            if (!IsInspectSuppressed(thingId, nowMs))
                _expiredDeferredRefreshIdsScratch.Add(thingId);
        }

        for (int i = 0; i < _expiredDeferredRefreshIdsScratch.Count; i++)
        {
            int thingId = _expiredDeferredRefreshIdsScratch[i];
            if (_deferredSuppressedRefreshes.Remove(thingId, out var deferred))
                TryApplyDeferredRefresh(deferred.Msg, deferred.CapturedTarget, deferred.Patient);
        }
    }

    public void TickInspectRefresh(long nowMs)
    {
        if (!RimCoopSession.IsMirrorClient || !RimCoopSession.IsClientAuthenticated) return;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;

        FlushExpiredDeferredRefreshes(nowMs);

        var selected = Find.Selector?.SingleSelectedThing;
        if (selected == null || !selected.Spawned || selected.Map == null)
        {
            _lastRequestedThingId = -1;
            return;
        }
        if (IsInspectSuppressed(selected.thingIDNumber, nowMs)) return;

        long interval = selected is Pawn ? 250 : InspectRefreshIntervalMs;
        bool selectionChanged = selected.thingIDNumber != _lastRequestedThingId;
        if (!selectionChanged && nowMs - _lastInspectRequestMs < interval) return;

        _lastInspectRequestMs = nowMs;
        _lastRequestedThingId = selected.thingIDNumber;

        var req = new InspectRefreshRequestMessage(RimCoopSession.HostEpoch, selected.Map.uniqueID, selected.thingIDNumber);
        RimCoopSession.TrySendToHost(PacketType.InspectRefreshRequest, SyncWireCodec.EncodeInspectRefreshRequest(req), dropIfFull: true);
    }

    public void TickUiMaintenance(long nowMs)
    {
        TolerantMirrorScribePatches.PumpGraphicRecovery();
        if (_pendingWork.Count != 0 && MirrorWorldBootstrap.IsCurrentGameMirror && Current.ProgramState == ProgramState.Playing)
        {
            foreach (var (id, item) in _pendingWork)
            {
                if (nowMs < item.RetryAt) continue;
                _pendingWork.Remove(id);
                if (FindMapById(id) is { } map)
                    MirrorSyncRuntime.RunAsRemoteApply(() => ApplyWorkReservations(map, item.Payload, item.Attempts));
                break;
            }
        }
        if (Current.ProgramState == ProgramState.Playing && Current.Game != null)
        {
            FlushExpiredDeferredRefreshes(nowMs);
            if (MirrorWorldBootstrap.IsMirrorWorldReady)
            {
                SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                    null,
                    nowMs,
                    ShortDisconnectReplayService.Shared.ClientWorldRevision,
                    SafeAppliedSequence(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq),
                    id => IsInspectSuppressed(id, nowMs),
                    static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes));
            }
        }
        if (_dirtyResourceMapIds.Count == 0 || nowMs - _lastResourceRefreshMs < ResourceRefreshIntervalMs) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing) return;
        _lastResourceRefreshMs = nowMs;
        foreach (int dirtyMapId in _dirtyResourceMapIds)
            FindMapById(dirtyMapId)?.resourceCounter?.UpdateResourceCounts();
        _dirtyResourceMapIds.Clear();
    }

    public bool HandlePacket(long expectedEpoch, IncomingPacket packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            if (packet.Type == PacketType.ThingSpawnScribe)
            {
                SpawnsDropped++;
                RecordRecentSpawn($"drop:notReady(mirror={MirrorWorldBootstrap.IsCurrentGameMirror},state={Current.ProgramState})");
                Log.Warning($"[RimCoop.Sync.Client] Dropped ThingSpawnScribe before apply: isMirror={MirrorWorldBootstrap.IsCurrentGameMirror} state={Current.ProgramState}");
            }
            return false;
        }

        try
        {
            return HandlePacketCore(expectedEpoch, packet);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.RemoteApply,
                $"ClientSyncApplier.HandlePacket.{packet.Type}",
                ex,
                $"wireBytes={packet.WireBytes}");
            return false;
        }
    }

    private bool HandlePacketCore(long expectedEpoch, IncomingPacket packet)
    {
        ClientApplyResult outcome = HandlePacketCoreWithOutcome(expectedEpoch, packet);
        LastApplyResult = outcome;
        // Live delivery can accept work queued for retry or safely skip an ambiguous
        // component. Replay still requires actual application before advancing.
        return outcome.CanAdvanceWatermark ||
            (packet.Type is PacketType.MapSubstateScribe or PacketType.MapSubstateChunk &&
             outcome.Outcome is ClientApplyOutcome.Deferred or ClientApplyOutcome.MissingDependency &&
             outcome.Reason is "reservationQueued" or "componentUnavailable");
    }

    internal ClientApplyResult HandlePacketCoreWithOutcome(long expectedEpoch, IncomingPacket packet)
    {
        switch (packet.Type)
        {
            case PacketType.TickSync:
                if (SyncWireCodec.TryDecodeTickSync(packet.Payload, out var tickMsg) && tickMsg.HostEpoch == expectedEpoch)
                {
                    ApplyTickSync(tickMsg);
                    return new ClientApplyResult(ClientApplyOutcome.Applied);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "tickDecodeOrEpoch");

            case PacketType.PawnPoseBatch:
                if (SyncWireCodec.TryDecodePawnPoseBatch(packet.Payload, out var poseMsg) && poseMsg != null && poseMsg.HostEpoch == expectedEpoch)
                {
                    ApplyPawnPoseBatch(poseMsg);
                    return new ClientApplyResult(ClientApplyOutcome.Applied, poseMsg.MapId);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "poseDecodeOrEpoch");

            case PacketType.ThingSpawnScribe:
                if (SyncWireCodec.TryDecodeThingScribe(packet.Payload, out var spawnMsg) && spawnMsg != null && spawnMsg.HostEpoch == expectedEpoch)
                {
                    var res = ApplyThingSpawn(spawnMsg);
                    CompleteSupersededRefresh(spawnMsg.MapId, spawnMsg.ThingId, res);
                    if (res.CanRecordEntitySequence)
                    {
                        TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(
                            spawnMsg.MapId,
                            spawnMsg.ThingId,
                            EffectiveEntitySeqForRecord());
                    }
                    return res;
                }
                SpawnsDropped++;
                RecordRecentSpawn($"drop:decodeOrEpoch(len={packet.Payload.Length})");
                Log.Warning($"[RimCoop.Sync.Client] Dropped ThingSpawnScribe: decode or epoch mismatch (len={packet.Payload.Length}, expectedEpoch={expectedEpoch})");
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "spawnDecodeOrEpoch");

            case PacketType.ThingDespawn:
                if (SyncWireCodec.TryDecodeThingDespawn(packet.Payload, out var despawnMsg) && despawnMsg.HostEpoch == expectedEpoch)
                {
                    var res = ApplyThingDespawn(despawnMsg);
                    if (res.CanRecordEntitySequence)
                    {
                        TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(
                            despawnMsg.MapId,
                            despawnMsg.ThingId,
                            EffectiveEntitySeqForRecord());
                    }
                    return res;
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "despawnDecodeOrEpoch");

            case PacketType.ThingRefreshScribe:
                if (SyncWireCodec.TryDecodeThingScribe(packet.Payload, out var refreshMsg) && refreshMsg != null && refreshMsg.HostEpoch == expectedEpoch)
                {
                    var res = ApplyThingRefresh(refreshMsg);
                    CompleteSupersededRefresh(refreshMsg.MapId, refreshMsg.ThingId, res);
                    if (res.CanRecordEntitySequence)
                    {
                        TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(
                            refreshMsg.MapId,
                            refreshMsg.ThingId,
                            EffectiveEntitySeqForRecord());
                    }
                    else if (res.Outcome == ClientApplyOutcome.Deferred)
                    {
                        long pendingSeq = Math.Max(LastReceivedStateSeq + 1, ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq + 1);
                        RecordStateSeqOutcome(pendingSeq, res);
                    }
                    return res;
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "refreshDecodeOrEpoch");

            case PacketType.GridDelta:
                if (SyncWireCodec.TryDecodeGridDeltaBatch(packet.Payload, out var gridMsg) && gridMsg != null && gridMsg.HostEpoch == expectedEpoch)
                {
                    return ApplyGridDeltaBatch(gridMsg);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "gridDecodeOrEpoch");

            case PacketType.DesignationDelta:
                if (SyncWireCodec.TryDecodeDesignationDeltaBatch(packet.Payload, out var desMsg) && desMsg != null && desMsg.HostEpoch == expectedEpoch)
                {
                    return ApplyDesignationDeltaBatch(desMsg);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "designationDecodeOrEpoch");

            case PacketType.MapVisualFrame:
                return MapVisuals.Receive(packet.Payload, expectedEpoch, Environment.TickCount64)
                    ? new ClientApplyResult(ClientApplyOutcome.Applied)
                    : new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "mapVisualReceive");

            case PacketType.VisualEventBatch:
                if (SyncWireCodec.TryDecodeVisualEventBatch(packet.Payload, out var visMsg) && visMsg != null && visMsg.HostEpoch == expectedEpoch)
                {
                    return ApplyVisualEventBatch(visMsg);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "visualEventDecodeOrEpoch");

            case PacketType.MapSubstateChunk:
                if (!_substates.Accept(packet.Payload, out var complete))
                {
                    _substates.Reset();
                    RimCoopSession.ClientConnection?.Reconnect();
                    return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "substateChunkRejected");
                }
                if (complete == null)
                    return new ClientApplyResult(ClientApplyOutcome.Applied, Reason: "substateChunkAccepted");
                if (!SyncWireCodec.TryDecodeMapSubstateScribe(complete, out var assembled) ||
                    assembled == null || assembled.HostEpoch != expectedEpoch)
                {
                    RimCoopSession.ClientConnection?.Reconnect();
                    return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "substateAssembledDecodeOrEpoch");
                }
                if (assembled.MapId >= 0 && FindMapById(assembled.MapId) == null)
                    return new ClientApplyResult(ClientApplyOutcome.MissingDependency, assembled.MapId, Reason: "substateMissingMap");
                return ApplyMapSubstateScribe(assembled);

            case PacketType.MapSubstateScribe:
                if (SyncWireCodec.TryDecodeMapSubstateScribe(packet.Payload, out var subMsg) && subMsg != null && subMsg.HostEpoch == expectedEpoch)
                {
                    if (subMsg.MapId >= 0 && FindMapById(subMsg.MapId) == null)
                        return new ClientApplyResult(ClientApplyOutcome.MissingDependency, subMsg.MapId, Reason: "substateMissingMap");
                    return ApplyMapSubstateScribe(subMsg);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "substateDecodeOrEpoch");

            case PacketType.PawnInspectSync:
                if (SyncWireCodec.TryDecodePawnInspectSync(packet.Payload, out var pawnInspectMsg) && pawnInspectMsg != null && pawnInspectMsg.HostEpoch == expectedEpoch)
                {
                    var res = ApplyPawnInspectSync(pawnInspectMsg);
                    if (res.CanRecordEntitySequence)
                    {
                        TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(
                            pawnInspectMsg.MapId,
                            pawnInspectMsg.PawnId,
                            EffectiveEntitySeqForRecord());
                    }
                    return res;
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "pawnInspectDecodeOrEpoch");

            case PacketType.StateIntegritySync:
                return HandleStateIntegritySyncOnClient(expectedEpoch, packet.Payload)
                    ? new ClientApplyResult(ClientApplyOutcome.Applied)
                    : new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "stateIntegritySync");

            case PacketType.ReplayResumeSync:
                return HandleReplayResumeSyncOnClient(expectedEpoch, packet.Payload)
                    ? new ClientApplyResult(ClientApplyOutcome.Applied)
                    : new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "replayResumeSync");

            case PacketType.PlaceholderMarkerSync:
                if (PlaceholderMarkerCodec.TryDecode(packet.Payload, out var markerBatch) &&
                    markerBatch != null &&
                    markerBatch.HostEpoch == expectedEpoch)
                {
                    UI.MirrorPlaceholderRenderer.ApplyWireBatch(
                        markerBatch,
                        static (mId, tId) => FindMapById(mId) is { } m && FindThingById(m, tId) is { Spawned: true });
                    return new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, markerBatch.MapId);
                }
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "placeholderDecodeOrEpoch");

            default:
                return new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "unknownPacketType");
        }
    }

    private bool HandleStateIntegritySyncOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!SectorIntegrityReconciler.TryPeekWireKind(payload, out var kind))
            return false;

        long nowMs = Environment.TickCount64;
        if (kind == StateIntegrityWireKind.ProbeRequest &&
            SectorIntegrityReconciler.TryDecodeProbeRequest(payload, out var probe) &&
            probe != null && probe.HostEpoch == expectedEpoch)
        {
            long clientWorldRev = ShortDisconnectReplayService.Shared.ClientWorldRevision;
            long clientAppliedSeq = SafeAppliedSequence(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq);
            bool sent = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                probe,
                nowMs,
                clientWorldRev,
                clientAppliedSeq,
                id => IsInspectSuppressed(id, nowMs),
                static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes));
            if (sent && SectorIntegrityReconciler.Shared.LastCompletedClientProbe is { } completed)
            {
                SectorIntegrityReconciler.Shared.TrySendClientSubstateDigest(
                    EntityLookup.FindMap(completed.MapId),
                    completed.HostEpoch,
                    clientWorldRev,
                    completed.SectorIndex,
                    clientAppliedSeq,
                    static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes));
            }
            return sent;
        }

        if (kind == StateIntegrityWireKind.RepairBatch &&
            TargetedIntegrityRepairer.TryDecodeRepairBatch(payload, out var batch) &&
            batch != null && batch.HostEpoch == expectedEpoch)
        {
            long appliedSeq = ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq;
            bool repaired = TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                batch,
                expectedEpoch,
                ShortDisconnectReplayService.Shared.ClientWorldRevision,
                ref appliedSeq,
                static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes),
                maxConfirmedStateSeq: SafeAppliedSequence(long.MaxValue));
            if (repaired && appliedSeq > 0)
            {
                long safeSeq = SafeAppliedSequence(appliedSeq);
                if (safeSeq > 0)
                    Commands.Task3Session.NotifyAuthoritativeStateApplied(batch.MapId, safeSeq);
            }
            return repaired;
        }

        if (kind == StateIntegrityWireKind.CompFieldForensicsRequest &&
            SectorIntegrityReconciler.TryDecodeForensicsRequest(payload, out var fReq) &&
            fReq != null && fReq.HostEpoch == expectedEpoch)
        {
            long clientWorldRev = ShortDisconnectReplayService.Shared.ClientWorldRevision;
            long clientAppliedSeq = SafeAppliedSequence(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq);
            if (clientWorldRev != fReq.WorldRevision || clientAppliedSeq < fReq.RequiredStateSeq)
                return false;
            var fMap = FindMapById(fReq.MapId);
            var fThing = fMap != null ? FindThingById(fMap, fReq.ThingId) : null;
            var fRep = SectorIntegrityReconciler.CaptureCompFieldForensics(
                fThing,
                expectedEpoch,
                clientWorldRev,
                fReq.MapId,
                clientAppliedSeq,
                fReq.NonCoreOnly);
            return RimCoopSession.TrySendToHost(PacketType.StateIntegritySync, SectorIntegrityReconciler.EncodeForensicsReport(fRep));
        }

        return false;
    }

    private bool HandleReplayResumeSyncOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        long nowMs = Environment.TickCount64;
        bool handled = ShortDisconnectReplayService.Shared.HandlePacketOnClient(
            expectedEpoch,
            payload,
            inner => ApplyReplayedInnerPacket(expectedEpoch, inner),
            static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes),
            () => MirrorWorldBootstrap.MarkClientResumedReady(expectedEpoch),
            _ => MirrorWorldBootstrap.NotifyClientResumeRejectedOnClient());

        if (handled && payload.Length > 0 && (ReplayResumeWireKind)payload[0] == ReplayResumeWireKind.StateSeqWatermark)
        {
            long clientWorldRev = ShortDisconnectReplayService.Shared.ClientWorldRevision;
            long rawWatermarkSeq = ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq;
            AdvanceContiguousAppliedFromWatermark(rawWatermarkSeq);
            long effectiveAppliedSeq = SafeAppliedSequence(rawWatermarkSeq);
            if (UnresolvedStateSeqCount == 0)
                Commands.Task3Session.NotifyAuthoritativeStateApplied(-1, effectiveAppliedSeq);
            bool flushed = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                null,
                nowMs,
                clientWorldRev,
                effectiveAppliedSeq,
                id => IsInspectSuppressed(id, nowMs),
                static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes));
            if (flushed && SectorIntegrityReconciler.Shared.LastCompletedClientProbe is { } completed)
            {
                RecordVerifiedStateSeq(effectiveAppliedSeq);
                SectorIntegrityReconciler.Shared.TrySendClientSubstateDigest(
                    EntityLookup.FindMap(completed.MapId),
                    completed.HostEpoch,
                    clientWorldRev,
                    completed.SectorIndex,
                    effectiveAppliedSeq,
                    static (pt, bytes) => RimCoopSession.TrySendToHost(pt, bytes));
            }
        }
        return handled;
    }

    internal bool ApplyReplayedInnerPacket(long expectedEpoch, IncomingPacket inner)
    {
        if (inner.Type == PacketType.ColonyStateAction)
        {
            if (inner.Payload.Length == 0)
            {
                LastApplyResult = new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "emptyColonyStatePayload");
                return false;
            }
            LastApplyResult = Commands.ColonyStateSync.ApplyClientAction(expectedEpoch, inner.Payload);
            return LastApplyResult.CanAdvanceWatermark;
        }
        if (inner.Type == PacketType.WorldEventSync)
        {
            if (inner.Payload.Length == 0)
            {
                LastApplyResult = new ClientApplyResult(ClientApplyOutcome.Failed, Reason: "emptyWorldEventPayload");
                return false;
            }
            LastApplyResult = WorldEventSync.ApplyClientEvent(expectedEpoch, inner.Payload);
            return LastApplyResult.CanAdvanceWatermark;
        }
        var outcome = HandlePacketCoreWithOutcome(expectedEpoch, inner);
        LastApplyResult = outcome;
        return outcome.CanAdvanceWatermark;
    }

    private static void ApplyTickSync(TickSyncMessage msg)
    {
        var tm = Current.Game?.tickManager;
        if (tm == null) return;
        int prevTick = tm.TicksGame;
        var speed = (TimeSpeed)msg.TimeSpeed;
        int targetTick = Commands.UniversalDirectMotionRelay.ResolveMonotonicTickSyncTarget(prevTick, msg.TicksGame, speed);
        if (targetTick != prevTick)
            tm.DebugSetTicksGame(targetTick);
        CurTimeSpeedField?.SetValue(tm, speed);
        Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, targetTick.TicksToSeconds());
        RefreshMirrorTileTemperatures(prevTick, targetTick);
        AdvanceMirrorWeatherAges(prevTick, targetTick);
    }

    /// <summary>
    /// Mirror Client suppresses <see cref="WeatherManager.WeatherManagerTick"/>, so <see cref="WeatherManager.curWeatherAge"/>
    /// would stay stuck at 0 after a weather transition (<see cref="WeatherManager.TransitionLerpFactor"/> == 0,
    /// <see cref="WeatherManager.CurWeatherPerceived"/> stuck on <c>lastWeather</c>). Advancing <c>curWeatherAge</c>
    /// in lockstep with Host's <c>TicksGame</c> keeps weather HUD, rain/snow rate, and sky lerp synced at zero wire cost.
    /// </summary>
    internal static void AdvanceMirrorWeatherAges(int prevTick, int newTick)
    {
        int delta = newTick - prevTick;
        if (delta <= 0) return;
        var maps = Current.Game?.Maps;
        if (maps == null) return;
        for (int i = 0; i < maps.Count; i++)
        {
            var wm = maps[i]?.weatherManager;
            if (wm == null) continue;
            long nextAge = (long)wm.curWeatherAge + delta;
            wm.curWeatherAge = nextAge >= int.MaxValue ? int.MaxValue : (int)nextAge;
        }
    }

    internal void PurgePawnCustomCompHash(int pawnId)
    {
        if (_lastPawnCustomCompHash.Count == 0) return;
        List<(int PawnId, int CompIndex)>? toRemove = null;
        foreach (var k in _lastPawnCustomCompHash.Keys)
        {
            if (k.PawnId == pawnId)
                (toRemove ??= new List<(int, int)>(4)).Add(k);
        }
        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                _lastPawnCustomCompHash.Remove(toRemove[i]);
        }
    }

    internal void InvalidatePawnInspectXmlCache(int pawnId)
    {
        _lastPawnInspectXml.Remove(pawnId);
        if (_lastPawnCustomCompHash.Count > 0)
        {
            List<(int, int)>? stale = null;
            foreach (var key in _lastPawnCustomCompHash.Keys)
            {
                if (key.PawnId == pawnId)
                {
                    stale ??= new List<(int, int)>(8);
                    stale.Add(key);
                }
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    _lastPawnCustomCompHash.Remove(stale[i]);
            }
        }
    }

    /// <summary>
    /// Mirror Client suppresses <see cref="RimWorld.Planet.World.WorldTick"/> so <see cref="RimWorld.Planet.TileTemperaturesComp"/>
    /// never advances its 60-tick outdoor/seasonal temperature cache on its own. Refreshing it deterministically when Host
    /// advances ticks (or when game/world conditions change) keeps outdoor temperature HUD and thermal alerts synced with Host.
    /// </summary>
    internal static bool SyncOutdoorRoomTemperatures(Map? map, float outdoorTemp)
    {
        if (map?.regionGrid?.AllRooms is not { } rooms || !float.IsFinite(outdoorTemp))
            return false;

        bool changed = false;
        for (int i = 0; i < rooms.Count; i++)
        {
            var room = rooms[i];
            if (room == null || !room.UsesOutdoorTemperature || room.TempTracker == null)
                continue;
            if (Mathf.Abs(room.Temperature - outdoorTemp) > 0.01f)
            {
                room.Temperature = outdoorTemp;
                changed = true;
            }
        }
        return changed;
    }

    internal static void RefreshMirrorTileTemperatures(int prevTick, int newTick, bool forceClear = false)
    {
        var tileTemps = Current.Game?.World?.tileTemperatures;
        if (tileTemps == null) return;
        try
        {
            if (forceClear || newTick < prevTick)
                tileTemps.ClearCaches();
            tileTemps.WorldComponentTick();
            if (forceClear || newTick / 60 != prevTick / 60 || newTick < prevTick)
            {
                var maps = Current.Game?.Maps;
                if (maps != null)
                {
                    bool showOverlay = Find.PlaySettings?.showTemperatureOverlay == true;
                    for (int i = 0; i < maps.Count; i++)
                    {
                        var map = maps[i];
                        if (map?.mapTemperature == null) continue;
                        if (showOverlay)
                            map.mapTemperature.Drawer?.SetDirty();
                        if (SyncOutdoorRoomTemperatures(map, map.mapTemperature.OutdoorTemp))
                        {
                            MarkOutdoorRoomTempThoughtsIfNeeded(map, map.mapTemperature.OutdoorTemp);
                        }
                    }
                }
            }
        }
        catch
        {
        }
    }
    private const int BatchThingIndexThreshold = 4;

    private static Map? FindMapById(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingById(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);

    private Dictionary<int, Pawn> BuildPawnLookup(Map map)
    {
        _pawnLookupScratch.Clear();
        var pawns = map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p != null) _pawnLookupScratch[p.thingIDNumber] = p;
        }
        return _pawnLookupScratch;
    }
}
