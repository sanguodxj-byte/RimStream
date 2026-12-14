using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimStream.Sync;

/// <summary>
/// Host-side generic delta publisher. Captures live world mutations (ticks, pawn poses,
/// spawned/despawned Things via generic Scribe, grid deltas, designations, visual events)
/// and broadcasts compact batches to authenticated Mirror Clients.
/// </summary>
public sealed class HostSyncPublisher
{
    private static readonly FieldInfo? PatherMovingField =
        typeof(Pawn_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherDestinationField =
        typeof(Pawn_PathFollower).GetField("destination", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherPeModeField =
        typeof(Pawn_PathFollower).GetField("peMode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchCurrentProjField =
        typeof(ResearchManager).GetField("currentProj", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchProgressField =
        typeof(ResearchManager).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchTechprintsField =
        typeof(ResearchManager).GetField("techprints", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchAnomalyKnowledgeField =
        typeof(ResearchManager).GetField("anomalyKnowledge", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherMovingField =
        typeof(Caravan_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    internal static readonly FieldInfo? CaravanPatherPausedField =
        typeof(Caravan_PathFollower).GetField("paused", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherDestTileField =
        typeof(Caravan_PathFollower).GetField("destTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherNextTileField =
        typeof(Caravan_PathFollower).GetField("nextTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostLeftField =
        typeof(Caravan_PathFollower).GetField("nextTileCostLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostTotalField =
        typeof(Caravan_PathFollower).GetField("nextTileCostTotal", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? TransporterTraveledPctField =
        typeof(TravellingTransporters).GetField("traveledPct", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ZoneHiddenField =
        typeof(Zone).GetField("hidden", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CompAssignableUninstalledPawnsField =
        typeof(CompAssignableToPawn).GetField("uninstalledAssignedPawns", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly Dictionary<Type, PropertyInfo?> CustomPawnAnglePropCache = new();
    private static readonly Dictionary<Type, bool> StatefulModCompTypeCache = new();
    private static readonly Dictionary<Type, bool> ParameterlessWindowCtorCache = new();
    private static readonly Dictionary<Type, (FieldInfo PatherField, PropertyInfo MovingProp)?> CustomWorldPatherCache = new();
    private static readonly Dictionary<Type, FieldInfo?> CustomWorldTraveledPctCache = new();

    public const byte PassiveModHudScope = 3;
    public const string PassiveModHudEntryKey = "__RimStream.PassiveModHudWindows__";
    public const long CoreSubstatePollIntervalMs = 150;

    private readonly record struct PawnPathDestSnapshot(bool Moving, short DestX, short DestZ, byte PeMode);
    private readonly record struct WorkProgressSnapshot(int MapId, float X, float Z, int QuantizedPct, float OffsetZ, bool AlwaysShow);

    private readonly Dictionary<int, PawnPoseEntry> _lastPawnPoses = new();
    private readonly Dictionary<int, PawnPathDestSnapshot> _lastPawnPathDests = new();
    private readonly Dictionary<int, WorkProgressSnapshot> _lastWorkProgressBars = new();
    private readonly HashSet<int> _seenWorkProgressBarKeys = new();
    private readonly List<int> _staleWorkProgressBarKeys = new();
    private readonly object _gridGate = new();
    private Dictionary<int, List<GridDeltaEntry>> _pendingGrids = new();
    private Dictionary<int, List<GridDeltaEntry>> _spareGrids = new();
    private bool _hasPendingGrids;
    private readonly Dictionary<int, Dictionary<(short X, short Z, GridDeltaKind Kind), int>> _pendingGridCoalesceIndex = new();
    private readonly Dictionary<int, List<DesignationDeltaEntry>> _pendingDesignations = new();
    private readonly Dictionary<int, List<VisualEventEntry>> _pendingVisuals = new();
    private readonly Dictionary<int, Dictionary<int, HashSet<int>>> _peerMissedPosePawns = new();
    private readonly HashSet<int> _activePeerIdsScratch = new();
    private readonly List<int> _stalePeerIdsScratch = new();
    private readonly HashSet<int> _spawnedPawnIdsScratch = new();
    private readonly HashSet<int> _congestedPosePeersScratch = new();
    private readonly List<PawnPoseEntry> _peerCatchupPosesScratch = new(64);
    private readonly List<int> _staleMissedPawnIdsScratch = new(16);
    private readonly Queue<(int MapId, Thing Thing)> _pendingSpawns = new();
    private readonly Queue<(int MapId, Thing Thing)> _pendingRefreshes = new();
    private readonly HashSet<(int MapId, int ThingId)> _pendingRefreshKeys = new();
    private readonly Dictionary<(int MapId, int ThingId), ulong> _lastRefreshHash = new();
    private readonly Dictionary<(int MapId, int ThingId), ulong> _lastCoreStructSig = new();
    private readonly Dictionary<(int MapId, int ThingId), ulong> _lastPawnTradeInvSig = new();
    private readonly record struct PatientSample(int CarrierId, int Tick, int LastActiveTick, ulong Hash);
    private readonly Dictionary<(int MapId, int PawnId), PatientSample> _patients = new();
    private readonly HashSet<(int MapId, int PawnId)> _observedPatients = new();
    private readonly HashSet<(int MapId, MapSubstateKind Kind)> _pendingMapSubstates = new();
    private readonly Dictionary<(int MapId, MapSubstateKind Kind), ulong> _lastSubstateHash = new();
    private readonly Dictionary<(int MapId, MapSubstateKind Kind), ulong> _lastPolledCoreSubstateSig = new();
    private readonly Dictionary<(int MapId, MapSubstateKind Kind), long> _lastSubstateSentMs = new();
    private readonly ModComponentBaselines _componentBaselines = new();
    private readonly Dictionary<string, int> _lastResearchProgressBits = new(StringComparer.Ordinal);
    private string? _lastResearchCurProjDefName;
    private ulong _lastResearchStructuralSig;
    private bool _hasResearchBaseline;
    private long _lastFullResearchSyncMs;
    private ulong _lastWorldObjectsMoveSig;
    private bool _hasWorldObjectsMoveSig;
    private ulong _lastWorldObjectsMovePayloadHash;
    private bool _hasWorldObjectsMovePayloadHash;
    private bool _worldObjectsFullSyncPending;
    private string? _lastPublishedPassiveModHuds;
    private string _latestPolledPassiveModHuds = string.Empty;
    private long _lastCoreSubstatePollMs;
    private readonly record struct CachedThingXmlEntry(
        string Xml,
        ulong Hash,
        int HostTick,
        long CapturedMs,
        short PosX,
        short PosZ,
        byte Rot4,
        int StackCount);

    private readonly Dictionary<(int MapId, int ThingId), CachedThingXmlEntry> _cachedDirtyScanXml = new();
    private readonly Dictionary<(int MapId, int ThingId), CachedThingXmlEntry> _inspectSerializeCache = new();
    private readonly Dictionary<(int MapId, int ThingId), long> _lastDirtyScanMsByThing = new();
    private readonly Queue<ThingDespawnMessage> _pendingDespawns = new();
    private readonly Queue<string> _recentSpawns = new();
    private readonly List<AuthenticatedPeer> _publishPeersScratch = new(8);
    private const int MaxRecentSpawnLogs = 16;

    private int _dirtyScanMapIndex;
    private int _dirtyScanThingIndex;
    private long _dirtyScanFrameWindowMs;
    private int _dirtyScanFrameEvaluated;
    private double _dirtyScanFrameElapsedMs;
    private int _lastImmediatePoseHostTick = -1;
    private long _lastImmediatePoseFlushMs;
    private int _lastPublishedTick = -1;
    private byte _lastPublishedSpeed = byte.MaxValue;
    private int _lastPublishedMapId = int.MinValue;
    private long _lastPoseFlushMs;
    private long _lastTickFlushMs;
    private long _lastWorldObjectsCheckMs;
    private long _lastWorldObjectsPulseMs;
    private long _lastModComponentsPulseMs;
    private long _lastWorkProgressPollMs;
    private bool _forcePoseFlush;
    private bool _hadMovingWorldObjectsLastPulse;
    private bool _isFlushingLifecycle;

    public int SpawnsEnqueued { get; private set; }
    public int SpawnsSent { get; private set; }
    public int SpawnsSkipped { get; private set; }
    public int SpawnsSerializeFailed { get; private set; }
    public int DespawnsSent { get; private set; }
    public int PosesBatchesSent { get; private set; }
    public int PoseSendSucceeded { get; private set; }
    public int PoseSendDropped { get; private set; }
    public int SubstatesSent { get; private set; }
    public int SubstatesDeduplicated { get; private set; }
    public int SubstatesEncodeFailed { get; private set; }
    public int RefreshesDeduplicated { get; private set; }
    public int DirtyScanEvaluated { get; private set; }
    public int DirtyScanTriggered { get; private set; }
    public int DirtyScanXmlReused { get; private set; }
    public int InspectSerializeCacheHits { get; private set; }
    public int WorldObjectMoveChecks { get; private set; }
    public int WorldObjectMoveDeltasSent { get; private set; }
    public int ResearchDeltasSent { get; private set; }
    public int ReliableQueueOverflows { get; private set; }
    public int RefreshesDropped { get; private set; }
    public int DespawnsDropped { get; private set; }
    public int GridDeltasDropped { get; private set; }
    public int DesignationsDropped { get; private set; }
    public long CurrentPoseIntervalMs { get; private set; } = PoseIntervalMs;
    public string RecentSpawnsSummary => _recentSpawns.Count == 0 ? "none" : string.Join("; ", _recentSpawns);

    public const long PoseIntervalMs = 33; // ~30 Hz baseline pawn pose sync
    public const long TickKeepaliveMs = 250;
    public const long WorkProgressPollIntervalMs = 200; // ~5 Hz progress bar sync
    public const long ModComponentsPulseMs = 1500;
    public const long DirtyScanCooldownMs = 750;
    public const double DirtyScanBudgetMs = 1.0;
    public const int DirtyScanMaxEntitiesPerFrame = 12;
    public const long SharedFrameBudgetWindowMs = 16;
    public const long InspectSerializeCacheTtlMs = 50;
    public const string ModComponentDiffPrefix = "DIFF:";
    public const string WorldObjectMovePrefix = "WORLDMOVE:";
    public const string ResearchDeltaPrefix = "RESDELTA:";
    public const long ResearchFullReconcileIntervalMs = 15_000;
    public const long SubstateCoalesceMs = SyncPerfTuning.SubstateCoalesceMs;

    /// <summary>
    /// Item 18: Adaptive pose publish interval based on total spawned pawn count
    /// to keep bandwidth and CPU bounded on large late-game colonies.
    /// </summary>
    public static long ComputeAdaptivePoseIntervalMs(int pawnCount) =>
        SyncPerfTuning.ComputeAdaptivePoseIntervalMs(pawnCount);

    public static ulong ComputeFnv1a64(string text) =>
        SyncPerfTuning.ComputeFnv1a64(text);

    public static int QuantizeWorkProgress(float progress) =>
        Math.Clamp((int)MathF.Round(Math.Clamp(progress, 0f, 1f) * 50f), 0, 50);

    public void Reset() => ResetPublisher(newWorld: true);

    private void ResetPublisher(bool newWorld)
    {
        _lastPawnPoses.Clear();
        _lastPawnPathDests.Clear();
        _lastWorkProgressBars.Clear();
        _seenWorkProgressBarKeys.Clear();
        _staleWorkProgressBarKeys.Clear();
        _lastWorkProgressPollMs = 0;
        lock (_gridGate)
        {
            _pendingGrids.Clear();
            _spareGrids.Clear();
            _pendingGridCoalesceIndex.Clear();
            _hasPendingGrids = false;
        }
        _pendingDesignations.Clear();
        _pendingVisuals.Clear();
        _peerMissedPosePawns.Clear();
        _activePeerIdsScratch.Clear();
        _stalePeerIdsScratch.Clear();
        _spawnedPawnIdsScratch.Clear();
        _congestedPosePeersScratch.Clear();
        _peerCatchupPosesScratch.Clear();
        _staleMissedPawnIdsScratch.Clear();
        _pendingSpawns.Clear();
        _pendingRefreshes.Clear();
        _pendingRefreshKeys.Clear();
        _lastRefreshHash.Clear();
        _lastCoreStructSig.Clear();
        _lastPawnTradeInvSig.Clear();
        // After delivery no job points to the patient. A same-world snapshot
        // must keep the remaining follow-up window, including its original deadline.
        if (newWorld) _patients.Clear();
        _observedPatients.Clear();
        _pendingMapSubstates.Clear();
        _lastSubstateHash.Clear();
        if (newWorld) _failedSubstates.Clear();
        _lastPolledCoreSubstateSig.Clear();
        _lastSubstateSentMs.Clear();
        _componentBaselines.Clear();
        _lastResearchProgressBits.Clear();
        _lastResearchCurProjDefName = null;
        _lastResearchStructuralSig = 0;
        _hasResearchBaseline = false;
        _lastFullResearchSyncMs = 0;
        _lastWorldObjectsMoveSig = 0;
        _hasWorldObjectsMoveSig = false;
        _lastWorldObjectsMovePayloadHash = 0;
        _hasWorldObjectsMovePayloadHash = false;
        _worldObjectsFullSyncPending = false;
        _lastPublishedPassiveModHuds = null;
        _latestPolledPassiveModHuds = string.Empty;
        _lastCoreSubstatePollMs = 0;
        _cachedDirtyScanXml.Clear();
        _inspectSerializeCache.Clear();
        _lastDirtyScanMsByThing.Clear();
        _dirtyScanMapIndex = 0;
        _dirtyScanThingIndex = 0;
        _dirtyScanFrameWindowMs = 0;
        _dirtyScanFrameEvaluated = 0;
        _dirtyScanFrameElapsedMs = 0;
        _lastImmediatePoseHostTick = -1;
        _lastImmediatePoseFlushMs = 0;
        _pendingDespawns.Clear();
        _recentSpawns.Clear();
        _lastPublishedTick = -1;
        _lastPublishedSpeed = byte.MaxValue;
        _lastPublishedMapId = int.MinValue;
        _lastWorldObjectsCheckMs = 0;
        _lastWorldObjectsPulseMs = 0;
        _lastModComponentsPulseMs = 0;
        _forcePoseFlush = false;
        _hadMovingWorldObjectsLastPulse = false;
        _publishPeersScratch.Clear();
        SpawnsEnqueued = 0;
        SpawnsSent = 0;
        SpawnsSkipped = 0;
        SpawnsSerializeFailed = 0;
        DespawnsSent = 0;
        PosesBatchesSent = 0;
        PoseSendSucceeded = 0;
        PoseSendDropped = 0;
        SubstatesSent = 0;
        SubstatesDeduplicated = 0;
        SubstatesEncodeFailed = 0;
        RefreshesDeduplicated = 0;
        DirtyScanEvaluated = 0;
        DirtyScanTriggered = 0;
        DirtyScanXmlReused = 0;
        InspectSerializeCacheHits = 0;
        WorldObjectMoveChecks = 0;
        WorldObjectMoveDeltasSent = 0;
        ResearchDeltasSent = 0;
        ReliableQueueOverflows = 0;
        RefreshesDropped = 0;
        DespawnsDropped = 0;
        GridDeltasDropped = 0;
        DesignationsDropped = 0;
        CurrentPoseIntervalMs = PoseIntervalMs;
    }

    public static bool IsSyncableThing(Thing? thing)
    {
        // PLAY-41: Transient Projectiles (which carry HasThingIDNumber == true in BaseProjectile) and Motes
        // must never be Scribe-spawned onto Mirror Client where TickManager does not tick Things; visual
        // flight is handled exclusively via VisualEventKind.ProjectileLaunch + ClientVisualTicker.
        return thing?.def != null &&
               thing.def.HasThingIDNumber &&
               thing.thingIDNumber >= 0 &&
               thing is not Projectile &&
               thing is not Mote &&
               thing.def.category != ThingCategory.Projectile &&
               thing.def.category != ThingCategory.Mote;
    }

    public const int MaxPendingSpawns = 8192;
    public const int MaxPendingRefreshes = 8192;
    public const int MaxPendingDespawns = 16384;
    public const int MaxPendingDesignationsPerMap = 16384;
    public const int MaxPendingGridDeltasPerMap = 131072;

    public static bool IsCoalescibleGridKind(GridDeltaKind kind) =>
        kind is GridDeltaKind.Snow or GridDeltaKind.Fog or GridDeltaKind.Roof;

    public void NotifyThingSpawned(Thing thing, Map map)
    {
        if (!ShouldPublish || !IsSyncableThing(thing) || map == null) return;
        if (_pendingSpawns.Count < MaxPendingSpawns)
        {
            _pendingSpawns.Enqueue((map.uniqueID, thing));
            SpawnsEnqueued++;
        }
        else
        {
            SpawnsSkipped++;
            RecordReliableQueueOverflow("spawns", MaxPendingSpawns);
        }
    }

    public void NotifyThingRefreshed(Thing thing, Map map) =>
        NotifyThingRefreshedInternal(thing, map, preserveDirtyScanCache: false);

    private void NotifyThingRefreshedInternal(Thing thing, Map map, bool preserveDirtyScanCache)
    {
        if (!ShouldPublish || !IsSyncableThing(thing) || map == null) return;
        var key = (map.uniqueID, thing.thingIDNumber);
        if (!preserveDirtyScanCache)
        {
            _cachedDirtyScanXml.Remove(key);
            _inspectSerializeCache.Remove(key);
        }
        if (_pendingRefreshKeys.Contains(key)) return;
        if (_pendingRefreshes.Count >= MaxPendingRefreshes)
        {
            RefreshesDropped++;
            RecordReliableQueueOverflow("refreshes", MaxPendingRefreshes);
            return;
        }
        if (_pendingRefreshKeys.Add(key))
        {
            _pendingRefreshes.Enqueue((map.uniqueID, thing));
        }
    }

    internal void NotifyWorldMovementChanged()
    {
        if (ShouldPublish) _pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
    }

    public void NotifyMapSubstateDirty(Map? map, MapSubstateKind kind)
    {
        if (!ShouldPublish) return;
        int mapId = map?.uniqueID ?? -1;
        if (kind == MapSubstateKind.WorldObjects)
        {
            _worldObjectsFullSyncPending = true;
            _pendingMapSubstates.Add((-1, MapSubstateKind.WorldPawns));
        }
        _pendingMapSubstates.Add((mapId, kind));
    }

    public void NotifyThingDespawned(Thing thing, Map map, DestroyMode mode)
    {
        if (!ShouldPublish || !IsSyncableThing(thing) || map == null) return;
        _lastPawnPoses.Remove(thing.thingIDNumber);
        _lastPawnPathDests.Remove(thing.thingIDNumber);
        RemovePawnFromMissedPoses(map.uniqueID, thing.thingIDNumber);
        _lastRefreshHash.Remove((map.uniqueID, thing.thingIDNumber));
        _cachedDirtyScanXml.Remove((map.uniqueID, thing.thingIDNumber));
        _inspectSerializeCache.Remove((map.uniqueID, thing.thingIDNumber));
        _lastCoreStructSig.Remove((map.uniqueID, thing.thingIDNumber));
        _lastPawnTradeInvSig.Remove((map.uniqueID, thing.thingIDNumber));
        _patients.Remove((map.uniqueID, thing.thingIDNumber));
        _lastDirtyScanMsByThing.Remove((map.uniqueID, thing.thingIDNumber));
        if (_pendingDespawns.Count < MaxPendingDespawns)
        {
            _pendingDespawns.Enqueue(new ThingDespawnMessage(RimStreamSession.HostEpoch, map.uniqueID, thing.thingIDNumber, (byte)mode));
        }
        else
        {
            DespawnsDropped++;
            RecordReliableQueueOverflow("despawns", MaxPendingDespawns);
        }
    }

    public void NotifyGridChanged(Map map, IntVec3 cell, GridDeltaKind kind, string defName = "", float floatValue = 0f, bool boolValue = false)
    {
        // Preview and generation workers can run the same engine callbacks for
        // transient maps, including maps sharing an ID with a live game map.
        if (map == null || map.uniqueID < 0 || !ShouldPublish || !Current.Game.Maps.Contains(map)) return;
        EnqueueGridDeltaCore(map.uniqueID, (short)cell.x, (short)cell.z, kind, defName, floatValue, boolValue);
    }

    internal void EnqueueGridDeltaCore(int mapId, short x, short z, GridDeltaKind kind, string defName = "", float floatValue = 0f, bool boolValue = false)
    {
        lock (_gridGate)
        {
            _hasPendingGrids = true;
            AppendGridDelta(mapId, x, z, kind, defName, floatValue, boolValue);
        }
    }

    private void AppendGridDelta(int mapId, short x, short z, GridDeltaKind kind, string defName, float floatValue, bool boolValue)
    {
        if (!_pendingGrids.TryGetValue(mapId, out var list))
        {
            list = new List<GridDeltaEntry>(64);
            _pendingGrids[mapId] = list;
        }

        var entry = new GridDeltaEntry(x, z, kind, defName, floatValue, boolValue);
        if (IsCoalescibleGridKind(kind))
        {
            if (!_pendingGridCoalesceIndex.TryGetValue(mapId, out var indexByKey))
            {
                indexByKey = new Dictionary<(short X, short Z, GridDeltaKind Kind), int>(64);
                _pendingGridCoalesceIndex[mapId] = indexByKey;
            }
            var key = (x, z, kind);
            if (indexByKey.TryGetValue(key, out int existingIdx) && existingIdx >= 0 && existingIdx < list.Count)
            {
                list[existingIdx] = entry;
                return;
            }
            if (list.Count < MaxPendingGridDeltasPerMap)
            {
                indexByKey[key] = list.Count;
                list.Add(entry);
            }
            else
            {
                GridDeltasDropped++;
                RecordReliableQueueOverflow("gridDeltas", MaxPendingGridDeltasPerMap);
            }
            return;
        }

        if (list.Count < MaxPendingGridDeltasPerMap)
        {
            list.Add(entry);
        }
        else
        {
            GridDeltasDropped++;
            RecordReliableQueueOverflow("gridDeltas", MaxPendingGridDeltasPerMap);
        }
    }

    public void NotifyDesignationChanged(Map map, Designation des, bool isAdd)
    {
        if (!ShouldPublish || map == null || des?.def == null) return;
        var cell = des.target.HasThing ? des.target.Thing.Position : des.target.Cell;
        int targetId = des.target.HasThing ? des.target.Thing.thingIDNumber : -1;
        string colorDefName = des.colorDef?.defName ?? string.Empty;
        EnqueueDesignationDeltaCore(
            map.uniqueID,
            new DesignationDeltaEntry(isAdd, des.def.defName, (short)cell.x, (short)cell.z, targetId, colorDefName));
    }

    internal void EnqueueDesignationDeltaCore(int mapId, DesignationDeltaEntry entry)
    {
        if (!_pendingDesignations.TryGetValue(mapId, out var list))
        {
            list = new List<DesignationDeltaEntry>(32);
            _pendingDesignations[mapId] = list;
        }
        if (list.Count < MaxPendingDesignationsPerMap)
        {
            list.Add(entry);
        }
        else
        {
            DesignationsDropped++;
            RecordReliableQueueOverflow("designations", MaxPendingDesignationsPerMap);
        }
    }

    private void RecordReliableQueueOverflow(string queueName, int cap)
    {
        ReliableQueueOverflows++;
        MirrorWorldBootstrap.ResyncAllReadyPeers();
        if (ReliableQueueOverflows <= 4 || ReliableQueueOverflows % 256 == 0)
            Log.Warning($"[RimStream.Sync.Host] Reliable pending queue '{queueName}' reached cap={cap} (totalOverflows={ReliableQueueOverflows}).");
    }

    private void RemovePawnFromMissedPoses(int mapId, int pawnId)
    {
        if (_peerMissedPosePawns.Count == 0) return;
        foreach (var peerEntry in _peerMissedPosePawns)
        {
            if (peerEntry.Value.TryGetValue(mapId, out var missedSet))
                missedSet.Remove(pawnId);
        }
    }

    public void NotifyVisualEvent(Map map, VisualEventEntry entry)
    {
        if (!ShouldPublish || map == null) return;
        if (!_pendingVisuals.TryGetValue(map.uniqueID, out var list))
        {
            list = new List<VisualEventEntry>(32);
            _pendingVisuals[map.uniqueID] = list;
        }
        if (list.Count < SyncWireCodec.MaxVisualEventsPerBatch)
            list.Add(entry);
    }

    public void HandleInspectRefreshRequest(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!ShouldPublish || Current.Game == null) return;
        if (!SyncWireCodec.TryDecodeInspectRefreshRequest(payload, out var req)) return;
        if (req.HostEpoch != RimStreamSession.HostEpoch) return;

        Map? map = FindMapById(req.MapId);
        if (map == null) return;

        Thing? found = FindThingById(map, req.ThingId);
        if (found == null || !found.Spawned) return;

        if (found is Pawn pawn)
        {
            SendPawnInspectSync(peer, map, pawn);
            return;
        }

        int curTick = Current.Game.tickManager?.TicksGame ?? 0;
        long nowMs = Environment.TickCount64;
        var cacheKey = (map.uniqueID, found.thingIDNumber);
        short fx = (short)found.Position.x;
        short fz = (short)found.Position.z;
        byte fRot = found.Rotation.AsByte;
        int fStack = found.stackCount;

        string xml;
        if (_inspectSerializeCache.TryGetValue(cacheKey, out var cached) &&
            cached.HostTick == curTick &&
            nowMs - cached.CapturedMs < InspectSerializeCacheTtlMs &&
            cached.PosX == fx &&
            cached.PosZ == fz &&
            cached.Rot4 == fRot &&
            cached.StackCount == fStack)
        {
            xml = cached.Xml;
            InspectSerializeCacheHits++;
        }
        else
        {
            if (!ThingScribeSerializer.TrySerializeThing(found, out xml)) return;
            if (_inspectSerializeCache.Count >= 64)
                _inspectSerializeCache.Clear();
            _inspectSerializeCache[cacheKey] = new CachedThingXmlEntry(
                xml,
                0UL,
                curTick,
                nowMs,
                fx,
                fz,
                fRot,
                fStack);
        }

        SendIncrementalCatalogForThing(peer, found, RimStreamSession.HostEpoch);
        var msg = new ThingScribeMessage(
            RimStreamSession.HostEpoch,
            map.uniqueID,
            found.thingIDNumber,
            fx,
            fz,
            fRot,
            xml);
        RimStreamSession.TrySendToPeer(peer.PeerId, PacketType.ThingRefreshScribe, SyncWireCodec.EncodeThingScribe(msg), dropIfFull: true);
    }

    public void FlushFrame(long nowMs) => FlushFrame(nowMs, drainLifecycle: false);

    internal void FlushBeforeSnapshot(long nowMs) => FlushFrame(nowMs, drainLifecycle: true);

    public void RequestImmediateFlush() => RequestImmediateFlushAt(Environment.TickCount64);

    internal void RequestImmediateFlushAt(long nowMs)
    {
        if (!ShouldPublish) return;
        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
        if (curTick != _lastImmediatePoseHostTick || nowMs - _lastImmediatePoseFlushMs >= CurrentPoseIntervalMs)
            _forcePoseFlush = true;
        FlushFrame(nowMs, drainLifecycle: false);
    }

    /// <summary>
    /// Drains queued Thing despawns, spawns, and refreshes before out-of-band WorldEventSync packets
    /// (letters, modal dialogs, quests) are transmitted so LookTargets / cross-references to newly
    /// spawned Things resolve without warnings on Mirror Clients.
    /// </summary>
    internal void FlushPendingLifecycleBeforeWorldEvent()
    {
        if (_isFlushingLifecycle || !ShouldPublish || Current.Game == null) return;
        if (_pendingDespawns.Count == 0 && _pendingSpawns.Count == 0 && _pendingRefreshes.Count == 0)
            return;

        _isFlushingLifecycle = true;
        try
        {
            var allPeers = RimStreamSession.GetAuthenticatedPeersSnapshot();
            if (allPeers.Count == 0) return;

            var readyPeers = new List<AuthenticatedPeer>(allPeers.Count);
            for (int i = 0; i < allPeers.Count; i++)
            {
                if (MirrorWorldBootstrap.CanPublish(allPeers[i].PeerId))
                    readyPeers.Add(allPeers[i]);
            }
            if (readyPeers.Count == 0) return;

            long epoch = RimStreamSession.HostEpoch;
            FlushThingDespawns(readyPeers, _pendingDespawns.Count);
            FlushThingSpawns(readyPeers, epoch, _pendingSpawns.Count);
            FlushThingRefreshes(readyPeers, epoch, _pendingRefreshes.Count);
        }
        finally
        {
            _isFlushingLifecycle = false;
        }
    }

    private void FlushFrame(long nowMs, bool drainLifecycle)
    {
        if (!ShouldPublish || Current.Game == null) return;
        _publishPeersScratch.Clear();
        var allPeers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < allPeers.Count; i++)
        {
            if (MirrorWorldBootstrap.CanPublish(allPeers[i].PeerId))
                _publishPeersScratch.Add(allPeers[i]);
        }
        if (_publishPeersScratch.Count == 0)
        {
            if (drainLifecycle) ResetPublisher(newWorld: false);
            return;
        }

        long epoch = RimStreamSession.HostEpoch;
        FlushTickSync(_publishPeersScratch, epoch, nowMs);
        FlushThingDespawns(_publishPeersScratch, drainLifecycle ? _pendingDespawns.Count : 64);
        FlushThingSpawns(_publishPeersScratch, epoch, drainLifecycle ? _pendingSpawns.Count : 16);
        if (!drainLifecycle) ScanModThingsForDirtyState(nowMs);
        FlushThingRefreshes(_publishPeersScratch, epoch, drainLifecycle ? _pendingRefreshes.Count : 32);
        PollCoreSubstateVersions(nowMs, _publishPeersScratch, force: drainLifecycle);
        CheckMovingWorldObjects(nowMs);
        CheckStatefulModComponents(nowMs, force: drainLifecycle);
        FlushMapSubstates(_publishPeersScratch, epoch, nowMs, force: drainLifecycle);
        FlushGridDeltas(_publishPeersScratch, epoch);
        FlushDesignationDeltas(_publishPeersScratch, epoch);

        int totalPawns = CountSpawnedPawns();
        CurrentPoseIntervalMs = ComputeAdaptivePoseIntervalMs(totalPawns);
        if (_forcePoseFlush || nowMs - _lastPoseFlushMs >= CurrentPoseIntervalMs)
        {
            _forcePoseFlush = false;
            _lastPoseFlushMs = nowMs;
            _lastImmediatePoseFlushMs = nowMs;
            _lastImmediatePoseHostTick = Current.Game.tickManager?.TicksGame ?? 0;
            FlushPawnPoses(_publishPeersScratch, epoch);
        }

        if (!drainLifecycle) PollWorkProgressBars(nowMs);
        FlushVisualEvents(_publishPeersScratch, epoch);
    }

    private static bool ShouldPublish =>
        RimStreamSession.IsHost &&
        RimStreamSession.HostEpoch > 0 &&
        RimStreamSession.AuthenticatedPeerCount > 0 &&
        Current.ProgramState == ProgramState.Playing &&
        Current.Game != null &&
        !MirrorSyncRuntime.IsApplyingRemote;

    internal static byte ComputeEffectiveSyncedTimeSpeed(TimeSpeed curTimeSpeed, bool isEffectivelyPaused)
    {
        return (byte)(isEffectivelyPaused ? TimeSpeed.Paused : curTimeSpeed);
    }

    private void FlushTickSync(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs)
    {
        var tm = Current.Game.tickManager;
        if (tm == null) return;

        int ticks = tm.TicksGame;
        // PLAY-15: Reflect effective pause state (including WindowStack.WindowsForcePause from Dialog_NodeTree /
        // Dialog_FoxContact / trade modals) so Client's bottom-right time-speed HUD never shows 1x while frozen.
        byte speed = ComputeEffectiveSyncedTimeSpeed(tm.CurTimeSpeed, tm.Paused);
        int curMapId = Current.Game.CurrentMap?.uniqueID ?? -1;

        if (ticks == _lastPublishedTick && speed == _lastPublishedSpeed && curMapId == _lastPublishedMapId &&
            nowMs - _lastTickFlushMs < TickKeepaliveMs)
            return;

        _lastPublishedTick = ticks;
        _lastPublishedSpeed = speed;
        _lastPublishedMapId = curMapId;
        _lastTickFlushMs = nowMs;

        byte[] encoded = SyncWireCodec.EncodeTickSync(new TickSyncMessage(epoch, ticks, speed, curMapId));
        Broadcast(peers, PacketType.TickSync, encoded, dropIfFull: true);
    }

    private void FlushPawnPoses(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
    {
        int hostTick = Current.Game.tickManager?.TicksGame ?? 0;
        var maps = Current.Game.Maps;
        if (maps == null) return;

        PruneDisconnectedPeerMissedPoses(peers);

        var changed = new List<PawnPoseEntry>(64);
        foreach (var map in maps)
        {
            if (map?.mapPawns == null) continue;
            changed.Clear();
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count && changed.Count < SyncWireCodec.MaxPosesPerBatch; i++)
            {
                var pawn = pawns[i];
                if (pawn == null || !pawn.Spawned) continue;

                var pose = CapturePawnPose(pawn);
                TrackAndEmitPawnPathDest(map, pawn, (pose.Flags & PawnPoseFlags.Moving) != 0);
                if (_lastPawnPoses.TryGetValue(pawn.thingIDNumber, out var prev) && prev == pose)
                    continue;

                _lastPawnPoses[pawn.thingIDNumber] = pose;
                changed.Add(pose);
            }

            _congestedPosePeersScratch.Clear();
            if (changed.Count > 0)
            {
                byte[] encoded = SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(epoch, map.uniqueID, hostTick, changed));
                bool anySent = false;
                for (int p = 0; p < peers.Count; p++)
                {
                    int peerId = peers[p].PeerId;
                    if (RimStreamSession.TrySendToPeer(peerId, PacketType.PawnPoseBatch, encoded, dropIfFull: true))
                    {
                        PoseSendSucceeded++;
                        anySent = true;
                        ClearMissedPosesForPeer(peerId, map.uniqueID, changed);
                    }
                    else
                    {
                        PoseSendDropped++;
                        _congestedPosePeersScratch.Add(peerId);
                        RecordMissedPosesForPeer(peerId, map.uniqueID, changed);
                    }
                }
                if (anySent)
                    PosesBatchesSent++;
            }

            if (_peerMissedPosePawns.Count > 0)
            {
                _spawnedPawnIdsScratch.Clear();
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p != null && p.Spawned)
                        _spawnedPawnIdsScratch.Add(p.thingIDNumber);
                }
                FlushMissedPawnPosesForMap(peers, map.uniqueID, _spawnedPawnIdsScratch, epoch, hostTick);
            }
        }
    }

    private void PruneDisconnectedPeerMissedPoses(IReadOnlyList<AuthenticatedPeer> peers)
    {
        if (_peerMissedPosePawns.Count == 0) return;
        _activePeerIdsScratch.Clear();
        for (int i = 0; i < peers.Count; i++)
            _activePeerIdsScratch.Add(peers[i].PeerId);

        _stalePeerIdsScratch.Clear();
        foreach (int peerId in _peerMissedPosePawns.Keys)
        {
            if (!_activePeerIdsScratch.Contains(peerId))
                _stalePeerIdsScratch.Add(peerId);
        }
        for (int i = 0; i < _stalePeerIdsScratch.Count; i++)
            _peerMissedPosePawns.Remove(_stalePeerIdsScratch[i]);
    }

    internal void RecordMissedPosesForPeer(int peerId, int mapId, IReadOnlyList<PawnPoseEntry> missed)
    {
        if (!_peerMissedPosePawns.TryGetValue(peerId, out var byMap))
        {
            byMap = new Dictionary<int, HashSet<int>>();
            _peerMissedPosePawns[peerId] = byMap;
        }
        if (!byMap.TryGetValue(mapId, out var set))
        {
            set = new HashSet<int>();
            byMap[mapId] = set;
        }
        for (int i = 0; i < missed.Count; i++)
            set.Add(missed[i].ThingId);
    }

    internal void ClearMissedPosesForPeer(int peerId, int mapId, IReadOnlyList<PawnPoseEntry> delivered)
    {
        if (!_peerMissedPosePawns.TryGetValue(peerId, out var byMap) ||
            !byMap.TryGetValue(mapId, out var set))
        {
            return;
        }
        for (int i = 0; i < delivered.Count; i++)
            set.Remove(delivered[i].ThingId);
        if (set.Count == 0)
        {
            byMap.Remove(mapId);
            if (byMap.Count == 0)
                _peerMissedPosePawns.Remove(peerId);
        }
    }

    private void FlushMissedPawnPosesForMap(IReadOnlyList<AuthenticatedPeer> peers, int mapId, HashSet<int> spawnedPawnIds, long epoch, int hostTick)
    {
        for (int p = 0; p < peers.Count; p++)
        {
            int peerId = peers[p].PeerId;
            if (_congestedPosePeersScratch.Contains(peerId))
                continue;
            if (!_peerMissedPosePawns.TryGetValue(peerId, out var byMap) ||
                !byMap.TryGetValue(mapId, out var missedSet) ||
                missedSet.Count == 0)
            {
                continue;
            }

            _peerCatchupPosesScratch.Clear();
            _staleMissedPawnIdsScratch.Clear();
            foreach (int pawnId in missedSet)
            {
                if (_lastPawnPoses.TryGetValue(pawnId, out var latestPose) &&
                    spawnedPawnIds.Contains(pawnId))
                {
                    if (_peerCatchupPosesScratch.Count < SyncWireCodec.MaxPosesPerBatch)
                        _peerCatchupPosesScratch.Add(latestPose);
                }
                else
                {
                    _staleMissedPawnIdsScratch.Add(pawnId);
                }
            }

            for (int i = 0; i < _staleMissedPawnIdsScratch.Count; i++)
                missedSet.Remove(_staleMissedPawnIdsScratch[i]);

            if (_peerCatchupPosesScratch.Count > 0)
            {
                byte[] catchupEncoded = SyncWireCodec.EncodePawnPoseBatch(
                    new PawnPoseBatchMessage(epoch, mapId, hostTick, _peerCatchupPosesScratch));
                if (RimStreamSession.TrySendToPeer(peerId, PacketType.PawnPoseBatch, catchupEncoded, dropIfFull: true))
                {
                    PoseSendSucceeded++;
                    PosesBatchesSent++;
                    for (int i = 0; i < _peerCatchupPosesScratch.Count; i++)
                        missedSet.Remove(_peerCatchupPosesScratch[i].ThingId);
                }
                else
                {
                    PoseSendDropped++;
                }
            }

            if (missedSet.Count == 0)
            {
                byMap.Remove(mapId);
                if (byMap.Count == 0)
                    _peerMissedPosePawns.Remove(peerId);
            }
        }
    }

    private void TrackAndEmitPawnPathDest(Map map, Pawn pawn, bool moving)
    {
        PawnPathDestSnapshot snap;
        if (moving && pawn.pather != null &&
            PatherDestinationField?.GetValue(pawn.pather) is LocalTargetInfo dest &&
            dest.IsValid)
        {
            byte peMode = PatherPeModeField?.GetValue(pawn.pather) is PathEndMode mode
                ? (byte)mode
                : (byte)PathEndMode.OnCell;
            snap = new PawnPathDestSnapshot(true, (short)dest.Cell.x, (short)dest.Cell.z, peMode);
        }
        else
        {
            snap = new PawnPathDestSnapshot(false, (short)pawn.Position.x, (short)pawn.Position.z, 0);
        }

        if (_lastPawnPathDests.TryGetValue(pawn.thingIDNumber, out var prev) && prev == snap)
            return;

        _lastPawnPathDests[pawn.thingIDNumber] = snap;
        NotifyVisualEvent(
            map,
            new VisualEventEntry(
                VisualEventKind.PawnPathDest,
                pawn.thingIDNumber.ToString(CultureInfo.InvariantCulture),
                snap.DestX,
                snap.DestZ,
                snap.Moving ? 1f : 0f,
                snap.PeMode));
    }

    private void PollWorkProgressBars(long nowMs)
    {
        if (nowMs - _lastWorkProgressPollMs < WorkProgressPollIntervalMs)
            return;
        _lastWorkProgressPollMs = nowMs;

        var maps = Current.Game?.Maps;
        if (maps == null) return;

        var progressBarDef = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_ProgressBar");
        if (progressBarDef == null) return;

        _seenWorkProgressBarKeys.Clear();
        for (int m = 0; m < maps.Count; m++)
        {
            var map = maps[m];
            var motes = map?.listerThings?.ThingsOfDef(progressBarDef);
            if (map == null || motes == null) continue;

            for (int i = 0; i < motes.Count; i++)
            {
                if (motes[i] is not MoteProgressBar { Spawned: true } bar) continue;

                int barKey = RuntimeHelpers.GetHashCode(bar);
                _seenWorkProgressBarKeys.Add(barKey);

                float clamped = Math.Clamp(bar.progress, 0f, 1f);
                int q = QuantizeWorkProgress(clamped);
                float x = bar.exactPosition.x;
                float z = bar.exactPosition.z;
                var snap = new WorkProgressSnapshot(map.uniqueID, x, z, q, bar.offsetZ, bar.alwaysShow);

                if (_lastWorkProgressBars.TryGetValue(barKey, out var prev) &&
                    prev.MapId == snap.MapId &&
                    prev.QuantizedPct == snap.QuantizedPct &&
                    prev.AlwaysShow == snap.AlwaysShow &&
                    MathF.Abs(prev.X - snap.X) <= 0.15f &&
                    MathF.Abs(prev.Z - snap.Z) <= 0.15f &&
                    MathF.Abs(prev.OffsetZ - snap.OffsetZ) <= 0.05f)
                {
                    continue;
                }

                _lastWorkProgressBars[barKey] = snap;
                NotifyVisualEvent(
                    map,
                    new VisualEventEntry(
                        VisualEventKind.WorkProgress,
                        SyncWireCodec.PackWorkProgress(barKey, bar.offsetZ),
                        x,
                        z,
                        clamped,
                        bar.alwaysShow ? (byte)1 : (byte)0));
            }
        }

        if (_lastWorkProgressBars.Count > _seenWorkProgressBarKeys.Count)
        {
            _staleWorkProgressBarKeys.Clear();
            foreach (var kv in _lastWorkProgressBars)
            {
                if (!_seenWorkProgressBarKeys.Contains(kv.Key))
                    _staleWorkProgressBarKeys.Add(kv.Key);
            }

            for (int i = 0; i < _staleWorkProgressBarKeys.Count; i++)
            {
                int key = _staleWorkProgressBarKeys[i];
                var prev = _lastWorkProgressBars[key];
                _lastWorkProgressBars.Remove(key);
                var map = FindMapById(prev.MapId);
                if (map != null)
                {
                    NotifyVisualEvent(
                        map,
                        new VisualEventEntry(
                            VisualEventKind.WorkProgress,
                            SyncWireCodec.PackWorkProgress(key, prev.OffsetZ),
                            prev.X,
                            prev.Z,
                            -1f,
                            0));
                }
            }
            _staleWorkProgressBarKeys.Clear();
        }
    }

    private static PawnPoseEntry CapturePawnPose(Pawn pawn)
    {
        bool moving = false;
        IntVec3 nextCell = pawn.Position;
        float progress = 0f;

        if (pawn.pather != null)
        {
            moving = PatherMovingField?.GetValue(pawn.pather) is true;
            if (moving)
            {
                nextCell = pawn.pather.nextCell;
                float movePct = pawn.pather.MovePercentage;
                if (movePct > 0f)
                {
                    progress = Math.Clamp(movePct, 0f, 1f);
                }
                else
                {
                    float total = pawn.pather.nextCellCostTotal;
                    progress = total > 0.0001f ? Math.Clamp(1f - (pawn.pather.nextCellCostLeft / total), 0f, 1f) : 0f;
                }
            }
        }

        PawnPoseFlags flags = PawnPoseFlags.None;
        if (moving) flags |= PawnPoseFlags.Moving;
        if (pawn.Drafted) flags |= PawnPoseFlags.Drafted;
        if (pawn.Downed) flags |= PawnPoseFlags.Downed;
        if (pawn.Dead) flags |= PawnPoseFlags.Dead;

        UnityEngine.Vector3 drawPos;
        if (pawn.GetType() == typeof(Pawn) && pawn.Drawer?.tweener != null)
        {
            pawn.Drawer.tweener.PreDrawPosCalculation();
            drawPos = pawn.Drawer.tweener.TweenedPos;
        }
        else
        {
            drawPos = pawn.DrawPos;
        }
        float headingDeg = TryGetCustomPawnAngle(pawn, out float customAngle)
            ? customAngle
            : (pawn.pather != null ? pawn.pather.lastMoveDirection : pawn.Rotation.AsAngle);

        return new PawnPoseEntry(
            pawn.thingIDNumber,
            (short)pawn.Position.x,
            (short)pawn.Position.z,
            (short)nextCell.x,
            (short)nextCell.z,
            pawn.Rotation.AsByte,
            drawPos.x,
            drawPos.z,
            headingDeg,
            progress,
            flags);
    }

    private void FlushThingSpawns(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int budget)
    {
        while (budget-- > 0 && _pendingSpawns.Count > 0)
        {
            var (mapId, thing) = _pendingSpawns.Dequeue();
            if (thing == null || !thing.Spawned || thing.Map == null || thing.Map.uniqueID != mapId)
            {
                SpawnsSkipped++;
                string skipDef = thing?.def?.defName ?? "null";
                string reason = thing == null ? "null" : !thing.Spawned ? "notSpawned" : thing.Map == null ? "nullMap" : $"mapMismatch({thing.Map.uniqueID}!={mapId})";
                RecordRecentSpawn($"skip:{skipDef}#{thing?.thingIDNumber ?? -1}({reason})");
                Log.Message($"[RimStream.Sync.Host] ThingSpawn skipped def={skipDef} id={thing?.thingIDNumber ?? -1} reason={reason}");
                continue;
            }
            if (!ThingScribeSerializer.TrySerializeThing(thing, out string xml))
            {
                SpawnsSerializeFailed++;
                RecordRecentSpawn($"serFail:{thing.def?.defName ?? "?"}#{thing.thingIDNumber}@({thing.Position.x},{thing.Position.z})");
                continue;
            }

            short px = (short)thing.Position.x;
            short pz = (short)thing.Position.z;
            SendIncrementalCatalogForThing(peers, thing, epoch);
            var msg = new ThingScribeMessage(
                epoch,
                mapId,
                thing.thingIDNumber,
                px,
                pz,
                thing.Rotation.AsByte,
                xml);
            Broadcast(peers, PacketType.ThingSpawnScribe, SyncWireCodec.EncodeThingScribe(msg), dropIfFull: false);
            if (thing is Pawn)
            {
                // Ensure a fresh PawnPoseBatch is always emitted AFTER ThingSpawnScribe is sent,
                // even if >16 spawns delayed this Pawn to a later frame after an earlier FlushPawnPoses.
                _lastPawnPoses.Remove(thing.thingIDNumber);
                _lastPawnPathDests.Remove(thing.thingIDNumber);
                _forcePoseFlush = true;
            }
            SpawnsSent++;
            string defName = thing.def?.defName ?? "?";
            RecordRecentSpawn($"sent:{defName}#{thing.thingIDNumber}x{thing.stackCount}@({px},{pz})");
            Log.Message($"[RimStream.Sync.Host] ThingSpawn sent def={defName} id={thing.thingIDNumber} stack={thing.stackCount} pos=({px},{pz}) map={mapId} peers={peers.Count}");
        }
    }

    private void FlushThingRefreshes(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int budget)
    {
        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
        while (budget-- > 0 && _pendingRefreshes.Count > 0)
        {
            var (mapId, thing) = _pendingRefreshes.Dequeue();
            var key = (mapId, thing?.thingIDNumber ?? -1);
            _pendingRefreshKeys.Remove(key);
            if (thing == null || !thing.Spawned || thing.Map == null || thing.Map.uniqueID != mapId)
            {
                _cachedDirtyScanXml.Remove(key);
                continue;
            }

            short tx = (short)thing.Position.x;
            short tz = (short)thing.Position.z;
            byte tRot = thing.Rotation.AsByte;
            int tStack = thing.stackCount;

            string xml;
            ulong xmlHash;
            if (_cachedDirtyScanXml.Remove(key, out var cached) &&
                cached.HostTick == curTick &&
                cached.PosX == tx &&
                cached.PosZ == tz &&
                cached.Rot4 == tRot &&
                cached.StackCount == tStack)
            {
                xml = cached.Xml;
                xmlHash = cached.Hash;
                DirtyScanXmlReused++;
            }
            else
            {
                if (!ThingScribeSerializer.TrySerializeThing(thing, out xml))
                    continue;
                xmlHash = ComputeFnv1a64(xml);
            }

            if (_lastRefreshHash.TryGetValue(key, out ulong prevHash) && prevHash == xmlHash)
            {
                RefreshesDeduplicated++;
                continue;
            }

            SendIncrementalCatalogForThing(peers, thing, epoch);
            var msg = new ThingScribeMessage(
                epoch,
                mapId,
                thing.thingIDNumber,
                tx,
                tz,
                tRot,
                xml);
            try
            {
                byte[] encoded = SyncWireCodec.EncodeThingScribe(msg);
                int sent = BroadcastCount(peers, PacketType.ThingRefreshScribe, encoded, dropIfFull: false);
                if (sent > 0)
                    _lastRefreshHash[key] = xmlHash;
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimStream] Skipped oversized or invalid ThingRefreshScribe id={thing.thingIDNumber} (map={mapId}, chars={xml.Length}): {ex.Message}");
            }
        }
    }

    private void CheckMovingWorldObjects(long nowMs)
    {
        if (nowMs - _lastWorldObjectsCheckMs < 1000) return;
        _lastWorldObjectsCheckMs = nowMs;
        WorldObjectMoveChecks++;
        var wo = Find.World?.worldObjects;
        if (wo == null) return;

        bool hasMoving = wo.TravellingTransporters is { Count: > 0 };
        if (!hasMoving && wo.AllWorldObjects != null)
        {
            var all = wo.AllWorldObjects;
            for (int i = 0; i < all.Count; i++)
            {
                if (IsWorldObjectMoving(all[i]))
                {
                    hasMoving = true;
                    break;
                }
            }
        }

        if (hasMoving)
        {
            // PERF-01: While world objects are moving without structural change, enqueue a lightweight
            // movement-only WorldObjects update without forcing WorldPawns or full WorldObjectsHolder Scribe.
            _lastWorldObjectsPulseMs = nowMs;
            if (ShouldPublish)
                _pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
        }
        else if (_hadMovingWorldObjectsLastPulse)
        {
            // Moving object stopped/arrived: trigger full WorldPawns + WorldObjects reconciliation.
            _lastWorldObjectsPulseMs = nowMs;
            NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        }
        _hadMovingWorldObjectsLastPulse = hasMoving;
    }

    public static bool IsWorldObjectMoving(WorldObject? worldObj)
    {
        if (worldObj == null)
            return false;

        var type = worldObj.GetType();
        if (type.Assembly != typeof(WorldObject).Assembly)
        {
            if (!CustomWorldPatherCache.TryGetValue(type, out var patherAccessor))
            {
                patherAccessor = ResolveCustomWorldPather(type);
                CustomWorldPatherCache[type] = patherAccessor;
            }

            if (patherAccessor is var (patherField, movingProp))
            {
                try
                {
                    object? pather = patherField.GetValue(worldObj);
                    return pather != null && movingProp.GetValue(pather) is true;
                }
                catch
                {
                    return false;
                }
            }

            if (!CustomWorldTraveledPctCache.TryGetValue(type, out var traveledField))
            {
                traveledField = ResolveCustomTraveledPctField(type);
                CustomWorldTraveledPctCache[type] = traveledField;
            }

            if (traveledField != null)
            {
                try
                {
                    if (traveledField.GetValue(worldObj) is float pct && pct > 0f && pct < 1f)
                        return true;
                }
                catch
                {
                }
            }
        }

        if (worldObj is Caravan caravan && caravan.pather != null)
        {
            try
            {
                if (caravan.pather.Moving)
                    return true;
            }
            catch
            {
                if (CaravanPatherMovingField?.GetValue(caravan.pather) is true)
                    return true;
            }
        }

        return false;
    }

    private static (FieldInfo PatherField, PropertyInfo MovingProp)? ResolveCustomWorldPather(Type worldObjType)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (Type? cur = worldObjType; cur != null && cur != typeof(WorldObject) && cur != typeof(object); cur = cur.BaseType)
        {
            var fields = cur.GetFields(Flags | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                if (f.FieldType == typeof(Caravan_PathFollower))
                    continue;
                if (!f.Name.Contains("pather", StringComparison.OrdinalIgnoreCase) &&
                    !f.FieldType.Name.Contains("PathFollower", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var movingProp = f.FieldType.GetProperty("Moving", Flags);
                if (movingProp != null && movingProp.PropertyType == typeof(bool) && movingProp.CanRead)
                    return (f, movingProp);
            }
        }
        return null;
    }

    private static FieldInfo? ResolveCustomTraveledPctField(Type worldObjType)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (Type? cur = worldObjType; cur != null && cur != typeof(WorldObject) && cur != typeof(object); cur = cur.BaseType)
        {
            var f = cur.GetField("traveledPct", Flags | BindingFlags.DeclaredOnly);
            if (f != null && f.FieldType == typeof(float))
                return f;
        }
        return null;
    }

    private void PollCoreSubstateVersions(long nowMs, IReadOnlyList<AuthenticatedPeer> peers, bool force)
    {
        if (!force && nowMs - _lastCoreSubstatePollMs < CoreSubstatePollIntervalMs)
            return;
        _lastCoreSubstatePollMs = nowMs;

        void CheckKey(int mapId, MapSubstateKind kind, ulong sig)
        {
            var key = (mapId, kind);
            if (!_lastPolledCoreSubstateSig.TryGetValue(key, out ulong prev))
            {
                _lastPolledCoreSubstateSig[key] = sig;
                return;
            }
            if (prev != sig)
            {
                _lastPolledCoreSubstateSig[key] = sig;
                NotifyMapSubstateDirty(mapId >= 0 ? FindMapById(mapId) : null, kind);
            }
        }

        if (Find.ResearchManager != null)
            CheckKey(-1, MapSubstateKind.Research, ComputeResearchSignature(Find.ResearchManager));

        if (Find.WorldObjects != null)
        {
            // PERF-01: Separate structural changes (object add/remove/faction/caravan membership)
            // from pure movement/tile progress updates so travel does not dirty WorldPawns.
            CheckKey(-1, MapSubstateKind.WorldObjects, ComputeWorldObjectsStructureSignature(Find.WorldObjects));
            ulong moveSig = ComputeWorldObjectsMovementSignature(Find.WorldObjects);
            if (!_hasWorldObjectsMoveSig)
            {
                _lastWorldObjectsMoveSig = moveSig;
                _hasWorldObjectsMoveSig = true;
            }
            else if (_lastWorldObjectsMoveSig != moveSig)
            {
                _lastWorldObjectsMoveSig = moveSig;
                if (ShouldPublish)
                    _pendingMapSubstates.Add((-1, MapSubstateKind.WorldObjects));
            }
        }

        if (Find.WorldPawns != null)
            CheckKey(-1, MapSubstateKind.WorldPawns, ComputeWorldPawnsSignature(Find.WorldPawns));

        if (Find.IdeoManager != null)
            CheckKey(-1, MapSubstateKind.Ideos, ComputeIdeosSignature(Find.IdeoManager));

        if (Find.World?.gameConditionManager != null)
            CheckKey(-1, MapSubstateKind.WorldConditions, ComputeConditionsSignature(Find.World.gameConditionManager));

        // PLAY-11: Detect passive non-core Mod GameUI HUD windows (e.g. SuperSword.BloodmoonClockHUD) mounted via Tick
        _latestPolledPassiveModHuds = CollectActivePassiveModHudPayload(Find.WindowStack?.Windows);
        if (!string.Equals(_latestPolledPassiveModHuds, _lastPublishedPassiveModHuds ?? string.Empty, StringComparison.Ordinal))
        {
            _pendingMapSubstates.Add((-1, MapSubstateKind.ModComponents));
        }

        var maps = Current.Game?.Maps;
        if (maps == null) return;
        _observedPatients.Clear();
        for (int i = 0; i < maps.Count; i++)
        {
            var m = maps[i];
            if (m == null) continue;
            int id = m.uniqueID;
            if (m.zoneManager != null)
                CheckKey(id, MapSubstateKind.Zones, ComputeZonesSignature(m.zoneManager));
            if (m.areaManager != null)
                CheckKey(id, MapSubstateKind.Areas, ComputeAreasSignature(m.areaManager));
            if (m.weatherManager != null)
                CheckKey(id, MapSubstateKind.Weather, ComputeWeatherSignature(m.weatherManager));
            if (m.gameConditionManager != null)
                CheckKey(id, MapSubstateKind.GameConditions, ComputeConditionsSignature(m.gameConditionManager));
            if (m.lordManager != null)
                CheckKey(id, MapSubstateKind.Lords, ComputeLordsSignature(m.lordManager));
            if (m.passingShipManager != null)
                CheckKey(id, MapSubstateKind.PassingShips, ComputePassingShipsSignature(m.passingShipManager));
            PollSpawnedPawnTradeAndInventory(m, peers);
        }
        foreach (var key in _patients.Keys)
            if (!_observedPatients.Contains(key)) _patients.Remove(key);
    }

    private void PollSpawnedPawnTradeAndInventory(Map map, IReadOnlyList<AuthenticatedPeer> peers)
    {
        var pawns = map.mapPawns?.AllPawnsSpawned;
        if (pawns == null) return;
        int mapId = map.uniqueID;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p == null || !p.Spawned) continue;
            var key = (mapId, p.thingIDNumber);
            ulong sig = ComputePawnTradeInventorySignature(p);
            bool known = _lastPawnTradeInvSig.TryGetValue(key, out ulong prev);
            _lastPawnTradeInvSig[key] = sig;
            if (known ? prev != sig : p.carryTracker?.CarriedThing != null ||
                (p.trader != null && p.mindState?.wantsToTradeWithColony == true))
                NotifyThingRefreshed(p, map);

            if (p.carryTracker?.CarriedThing is Pawn patient)
                PollPatientHealth(map, patient, p.thingIDNumber, peers, active: true);
            else if (p.CurJob?.targetA.Thing is Pawn { Spawned: true, Downed: true } target &&
                     target != p && target.Map == map)
                PollPatientHealth(map, target, -1, peers, active: true);
            if (_patients.ContainsKey(key))
                PollPatientHealth(map, p, -1, peers, active: false);
        }
    }

    // Follow an active job's downed target through pickup and delivery. After the
    // last interaction, hand back to selection-driven inspection after 600 ticks.
    private void PollPatientHealth(Map map, Pawn patient, int carrierId, IReadOnlyList<AuthenticatedPeer> peers, bool active)
    {
        var key = (map.uniqueID, patient.thingIDNumber);
        int tick = Current.Game.tickManager.TicksGame;
        bool known = _patients.TryGetValue(key, out var previous);
        int lastActive = active ? tick : previous.LastActiveTick;
        if (active || tick - lastActive < 600) _observedPatients.Add(key);
        // The reliable carrier refresh must introduce its passenger first.
        if (carrierId >= 0 && _pendingRefreshKeys.Contains((map.uniqueID, carrierId))) return;
        if (known && previous.CarrierId == carrierId && previous.Tick == tick)
        {
            if (active && previous.LastActiveTick != tick)
                _patients[key] = previous with { LastActiveTick = tick };
            return;
        }
        if (patient.health?.hediffSet is not { } health ||
            !ThingScribeSerializer.TrySerializeExposable(health, out string xml)) return;
        ulong hash = ComputeFnv1a64(xml);
        if (!known || previous.CarrierId != carrierId || previous.Hash != hash)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(xml) > SyncWireCodec.MaxXmlBytes) return;
            var msg = new PawnInspectSyncMessage(RimStreamSession.HostEpoch, map.uniqueID,
                patient.thingIDNumber, "", Array.Empty<PawnNeedEntry>(), xml, "", "", HealthOnlyCarrierId: carrierId);
            SendIncrementalCatalogForThing(peers, patient, msg.HostEpoch);
            Broadcast(peers, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(msg), dropIfFull: false);
        }
        _patients[key] = new PatientSample(carrierId, tick, lastActive, hash);
    }

    internal static ulong ComputePawnTradeInventorySignature(Pawn? p)
    {
        if (p == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, p.mindState?.wantsToTradeWithColony == true ? 1UL : 0UL);
        Mix(ref h, ComputeFnv1a64(p.trader?.traderKind?.defName ?? string.Empty));
        if (p.carryTracker?.CarriedThing is { } carried)
        {
            Mix(ref h, (uint)carried.thingIDNumber);
            Mix(ref h, (uint)carried.stackCount);
        }

        var inv = p.inventory;
        if (inv != null)
        {
            Mix(ref h, inv.UnloadEverything ? 1UL : 0UL);
            var container = inv.innerContainer;
            if (container != null)
            {
                Mix(ref h, (ulong)container.Count);
                for (int i = 0; i < container.Count; i++)
                {
                    var item = container[i];
                    if (item == null) continue;
                    Mix(ref h, (ulong)(uint)item.thingIDNumber);
                    Mix(ref h, (ulong)(uint)item.stackCount);
                    Mix(ref h, (ulong)(uint)item.HitPoints);
                }
            }
        }

        return h;
    }

    internal static ulong ComputeLordsSignature(Verse.AI.Group.LordManager? lm)
    {
        var lords = lm?.lords;
        if (lords == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, (ulong)lords.Count);
        for (int i = 0; i < lords.Count; i++)
        {
            var lord = lords[i];
            if (lord == null) continue;
            Mix(ref h, (ulong)(uint)lord.loadID);
            Mix(ref h, (ulong)(uint)(lord.faction?.loadID ?? -1));
            Mix(ref h, ComputeFnv1a64(lord.LordJob?.GetType().FullName ?? string.Empty));
            Mix(ref h, ComputeFnv1a64(lord.CurLordToil?.GetType().FullName ?? string.Empty));
            if (lord.ownedPawns != null)
            {
                Mix(ref h, (ulong)lord.ownedPawns.Count);
                for (int p = 0; p < lord.ownedPawns.Count; p++)
                {
                    var pawn = lord.ownedPawns[p];
                    if (pawn != null)
                        Mix(ref h, (ulong)(uint)pawn.thingIDNumber);
                }
            }
            if (lord.ownedBuildings != null)
            {
                Mix(ref h, (ulong)lord.ownedBuildings.Count);
                for (int b = 0; b < lord.ownedBuildings.Count; b++)
                {
                    var bld = lord.ownedBuildings[b];
                    if (bld != null)
                        Mix(ref h, (ulong)(uint)bld.thingIDNumber);
                }
            }
            if (lord.extraForbiddenThings != null)
            {
                Mix(ref h, (ulong)lord.extraForbiddenThings.Count);
                for (int t = 0; t < lord.extraForbiddenThings.Count; t++)
                {
                    var th = lord.extraForbiddenThings[t];
                    if (th != null)
                        Mix(ref h, (ulong)(uint)th.thingIDNumber);
                }
            }
        }
        return h;
    }

    internal static ulong ComputePassingShipsSignature(PassingShipManager? psm)
    {
        var ships = psm?.passingShips;
        if (ships == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, (ulong)ships.Count);
        for (int i = 0; i < ships.Count; i++)
        {
            var s = ships[i];
            if (s == null) continue;
            string uid = string.Empty;
            try { uid = s.GetUniqueLoadID(); } catch { }
            Mix(ref h, ComputeFnv1a64(uid));
            Mix(ref h, s.Departed ? 1UL : 0UL);
            if (s is IThingHolder holder)
            {
                ThingOwner? held = null;
                try { held = holder.GetDirectlyHeldThings(); } catch { }
                if (held != null)
                {
                    Mix(ref h, (ulong)held.Count);
                    for (int t = 0; t < held.Count; t++)
                    {
                        var item = held[t];
                        if (item == null) continue;
                        Mix(ref h, (ulong)(uint)item.thingIDNumber);
                        Mix(ref h, (ulong)(uint)item.stackCount);
                    }
                }
            }
        }
        return h;
    }

    /// <summary>
    /// PLAY-50: Lightweight FNV-1a signature over <see cref="IdeoManager"/> covering active/completed
    /// <see cref="RitualObligation"/>s (such as colonist funeral obligations added on death), role assignments,
    /// precept IDs, and Fluid Ideology development points so Client sees ritual gizmos and role updates live.
    /// </summary>
    internal static ulong ComputeIdeosSignature(IdeoManager? im)
    {
        var ideos = im?.IdeosListForReading;
        if (im == null || ideos == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, im.classicMode ? 1UL : 0UL);
        Mix(ref h, (ulong)ideos.Count);
        for (int i = 0; i < ideos.Count; i++)
        {
            var ideo = ideos[i];
            if (ideo == null) continue;
            Mix(ref h, (ulong)(uint)ideo.id);
            Mix(ref h, ComputeFnv1a64(ideo.name ?? string.Empty));
            Mix(ref h, ideo.Fluid ? 1UL : 0UL);
            if (ideo.development != null)
                Mix(ref h, (ulong)(uint)ideo.development.points);

            var precepts = ideo.PreceptsListForReading;
            if (precepts == null) continue;
            Mix(ref h, (ulong)precepts.Count);
            for (int p = 0; p < precepts.Count; p++)
            {
                var precept = precepts[p];
                if (precept == null) continue;
                Mix(ref h, (ulong)(uint)precept.Id);
                Mix(ref h, ComputeFnv1a64(precept.def?.defName ?? string.Empty));
                if (precept is Precept_Ritual ritual)
                {
                    Mix(ref h, (ulong)(uint)ritual.lastFinishedTick);
                    var active = ritual.activeObligations;
                    Mix(ref h, (ulong)(active?.Count ?? 0));
                    if (active != null)
                    {
                        for (int a = 0; a < active.Count; a++)
                        {
                            var ob = active[a];
                            if (ob == null) continue;
                            Mix(ref h, (ulong)(uint)ob.ID);
                            if (ob.targetA.HasThing && ob.targetA.Thing != null)
                                Mix(ref h, (ulong)(uint)ob.targetA.Thing.thingIDNumber);
                        }
                    }
                    Mix(ref h, (ulong)(ritual.completedObligations?.Count ?? 0));
                }
                else if (precept is Precept_Role role)
                {
                    foreach (var chosen in role.ChosenPawns())
                    {
                        if (chosen != null)
                            Mix(ref h, (ulong)(uint)chosen.thingIDNumber);
                    }
                }
            }
        }
        return h;
    }

    internal static ulong ComputeResearchSignature(ResearchManager? rm)
    {
        if (rm == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        var curProj = ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef;
        Mix(ref h, curProj != null ? (ulong)(uint)ComputeFnv1a64(curProj.defName ?? string.Empty) : 0UL);
        Mix(ref h, rm.gravEngineInspected ? 1UL : 0UL);

        if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            Mix(ref h, (ulong)prog.Count);
            ulong xorAcc = 0UL;
            ulong sumAcc = 0UL;
            foreach (var kv in prog)
            {
                if (kv.Key == null) continue;
                ulong entry = ComputeFnv1a64(kv.Key.defName ?? string.Empty) ^
                              ((ulong)(uint)BitConverter.SingleToInt32Bits(kv.Value) * 2654435761UL);
                xorAcc ^= entry;
                sumAcc = unchecked(sumAcc + entry);
            }
            Mix(ref h, xorAcc);
            Mix(ref h, sumAcc);
        }

        if (ResearchTechprintsField?.GetValue(rm) is Dictionary<ResearchProjectDef, int> tech)
        {
            Mix(ref h, (ulong)tech.Count);
            ulong xorAcc = 0UL;
            ulong sumAcc = 0UL;
            foreach (var kv in tech)
            {
                if (kv.Key == null) continue;
                ulong entry = ComputeFnv1a64(kv.Key.defName ?? string.Empty) ^ ((ulong)(uint)kv.Value * 2246822519UL);
                xorAcc ^= entry;
                sumAcc = unchecked(sumAcc + entry);
            }
            Mix(ref h, xorAcc);
            Mix(ref h, sumAcc);
        }

        if (ResearchAnomalyKnowledgeField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> know)
        {
            Mix(ref h, (ulong)know.Count);
            ulong xorAcc = 0UL;
            foreach (var kv in know)
            {
                if (kv.Key == null) continue;
                xorAcc ^= ComputeFnv1a64(kv.Key.defName ?? string.Empty) ^
                          ((ulong)(uint)BitConverter.SingleToInt32Bits(kv.Value) * 3266489917UL);
            }
            Mix(ref h, xorAcc);
        }

        return h;
    }

    internal static ulong ComputeResearchStructuralSignature(ResearchManager? rm)
    {
        if (rm == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, rm.gravEngineInspected ? 1UL : 0UL);

        // Track finished project transitions as structural so completion always triggers full Scribe.
        if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            ulong finishedCount = 0UL;
            ulong finishedXor = 0UL;
            foreach (var kv in prog)
            {
                var def = kv.Key;
                if (def == null) continue;
                if (def.baseCost > 0f && kv.Value >= def.baseCost)
                {
                    finishedCount++;
                    finishedXor ^= ComputeFnv1a64(def.defName ?? string.Empty);
                }
            }
            Mix(ref h, finishedCount);
            Mix(ref h, finishedXor);
        }

        if (ResearchTechprintsField?.GetValue(rm) is Dictionary<ResearchProjectDef, int> tech)
        {
            Mix(ref h, (ulong)tech.Count);
            ulong xorAcc = 0UL;
            ulong sumAcc = 0UL;
            foreach (var kv in tech)
            {
                if (kv.Key == null) continue;
                ulong entry = ComputeFnv1a64(kv.Key.defName ?? string.Empty) ^ ((ulong)(uint)kv.Value * 2246822519UL);
                xorAcc ^= entry;
                sumAcc = unchecked(sumAcc + entry);
            }
            Mix(ref h, xorAcc);
            Mix(ref h, sumAcc);
        }

        if (ResearchAnomalyKnowledgeField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> know)
        {
            Mix(ref h, (ulong)know.Count);
            ulong xorAcc = 0UL;
            foreach (var kv in know)
            {
                if (kv.Key == null) continue;
                xorAcc ^= ComputeFnv1a64(kv.Key.defName ?? string.Empty) ^
                          ((ulong)(uint)BitConverter.SingleToInt32Bits(kv.Value) * 3266489917UL);
            }
            Mix(ref h, xorAcc);
        }

        return h;
    }

    internal static bool TryBuildResearchDeltaPayload(
        ResearchManager? rm,
        string? prevCurProjDefName,
        IReadOnlyDictionary<string, int> prevProgressBits,
        out string payload,
        out bool hasChange)
    {
        payload = string.Empty;
        hasChange = false;
        if (rm == null) return false;

        string curDefName = (ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef)?.defName ?? string.Empty;
        bool curChanged = !string.Equals(curDefName, prevCurProjDefName ?? string.Empty, StringComparison.Ordinal);

        var sb = new System.Text.StringBuilder(128);
        sb.Append(ResearchDeltaPrefix);
        sb.Append(curDefName);

        int changedEntries = 0;
        if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            foreach (var kv in prog)
            {
                string? defName = kv.Key?.defName;
                if (string.IsNullOrEmpty(defName)) continue;
                int bits = BitConverter.SingleToInt32Bits(kv.Value);
                if (!prevProgressBits.TryGetValue(defName, out int prevBits) || prevBits != bits)
                {
                    sb.Append('\n');
                    sb.Append(defName);
                    sb.Append('=');
                    sb.Append(bits.ToString(CultureInfo.InvariantCulture));
                    changedEntries++;
                }
            }

            // If any previously tracked key was removed from progress dictionary, fall back to full sync.
            if (prevProgressBits.Count > prog.Count)
                return false;
        }

        hasChange = curChanged || changedEntries > 0;
        if (hasChange)
            payload = sb.ToString();
        return true;
    }

    private void SnapshotResearchBaseline(ResearchManager rm, ulong structSig, long nowMs)
    {
        _lastResearchStructuralSig = structSig;
        _lastResearchCurProjDefName = (ResearchCurrentProjField?.GetValue(rm) as ResearchProjectDef)?.defName ?? string.Empty;
        _lastResearchProgressBits.Clear();
        if (ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            foreach (var kv in prog)
            {
                string? defName = kv.Key?.defName;
                if (!string.IsNullOrEmpty(defName))
                    _lastResearchProgressBits[defName] = BitConverter.SingleToInt32Bits(kv.Value);
            }
        }
        _hasResearchBaseline = true;
        _lastFullResearchSyncMs = nowMs;
    }

    internal static ulong ComputeWorldPawnsSignature(WorldPawns? wp)
    {
        var all = wp?.AllPawnsAliveOrDead;
        if (all == null) return 0UL;
        ulong count = 0UL;
        ulong xorAcc = 0UL;
        ulong sumAcc = 0UL;
        for (int i = 0; i < all.Count; i++)
        {
            var p = all[i];
            if (p == null) continue;
            count++;
            ulong v = (ulong)(uint)p.thingIDNumber * 2654435761UL;
            xorAcc ^= v;
            sumAcc = unchecked(sumAcc + v);
        }
        ulong h = 14695981039346656037UL;
        h = (h ^ count) * 1099511628211UL;
        h = (h ^ xorAcc) * 1099511628211UL;
        h = (h ^ sumAcc) * 1099511628211UL;
        return h;
    }

    internal static ulong ComputeWorldObjectsStructureSignature(WorldObjectsHolder? wo)
    {
        var all = wo?.AllWorldObjects;
        if (all == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, (ulong)all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            var o = all[i];
            if (o == null) continue;
            Mix(ref h, (ulong)(uint)o.ID);
            Mix(ref h, ComputeFnv1a64(o.def?.defName ?? string.Empty));
            Mix(ref h, (ulong)(uint)(o.Faction?.loadID ?? -1));
            if (o is Caravan caravan && caravan.pawns != null)
            {
                var pawns = caravan.PawnsListForReading;
                Mix(ref h, (ulong)pawns.Count);
                for (int p = 0; p < pawns.Count; p++)
                {
                    var pawn = pawns[p];
                    if (pawn != null)
                        Mix(ref h, (ulong)(uint)pawn.thingIDNumber);
                }
            }
        }
        return h;
    }

    internal static ulong ComputeWorldObjectsMovementSignature(WorldObjectsHolder? wo)
    {
        var all = wo?.AllWorldObjects;
        if (all == null) return 0UL;
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        for (int i = 0; i < all.Count; i++)
        {
            var o = all[i];
            if (o == null) continue;
            Mix(ref h, (ulong)(uint)o.ID);
            Mix(ref h, (ulong)(uint)(o.Tile.Valid ? o.Tile.tileId : -1));
            bool moving = IsWorldObjectMoving(o);
            Mix(ref h, moving ? 1UL : 0UL);
            if (o is Caravan c && c.pather != null)
            {
                Mix(ref h, CaravanPatherPausedField?.GetValue(c.pather) is true ? 1UL : 0UL);
                if (CaravanPatherDestTileField?.GetValue(c.pather) is PlanetTile dt)
                    Mix(ref h, (ulong)(uint)(dt.Valid ? dt.tileId : -1));
                if (CaravanPatherNextTileField?.GetValue(c.pather) is PlanetTile nt)
                    Mix(ref h, (ulong)(uint)(nt.Valid ? nt.tileId : -1));
                if (CaravanPatherCostLeftField?.GetValue(c.pather) is float cl)
                    Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(cl));
                if (CaravanPatherCostTotalField?.GetValue(c.pather) is float ct)
                    Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(ct));
                if (c.GetType().Assembly == typeof(WorldObject).Assembly && c.tweener != null)
                {
                    var tweenedPos = c.tweener.TweenedPos;
                    Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(tweenedPos.x));
                    Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(tweenedPos.y));
                    Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(tweenedPos.z));
                }
            }
            else if (TryReadWorldObjectTraveledPct(o, out float pct))
            {
                Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(pct));
            }
        }
        return h;
    }

    private static bool TryReadWorldObjectTraveledPct(WorldObject wo, out float pct)
    {
        pct = 0f;
        if (wo is TravellingTransporters && TransporterTraveledPctField?.GetValue(wo) is float tp)
        {
            pct = tp;
            return true;
        }
        var type = wo.GetType();
        if (type.Assembly != typeof(WorldObject).Assembly)
        {
            if (!CustomWorldTraveledPctCache.TryGetValue(type, out var field))
            {
                field = ResolveCustomTraveledPctField(type);
                CustomWorldTraveledPctCache[type] = field;
            }
            if (field != null && field.GetValue(wo) is float cp)
            {
                pct = cp;
                return true;
            }
        }
        return false;
    }

    private static (int TileId, int LayerId) ExtractPlanetTile(PlanetTile pt)
    {
        if (!pt.Valid) return (-1, 0);
        int layer = Find.World?.grid != null ? (pt.Layer?.LayerID ?? 0) : 0;
        return (pt.tileId, layer);
    }

    /// <summary>
    /// PERF-01: Encodes compact movement-only deltas for moving/tile-positioned world objects.
    /// Returns false if a moving mod WorldObject uses an unrecognized custom pather (falling back to full Scribe).
    /// </summary>
    internal static bool TryBuildWorldObjectMovePayload(WorldObjectsHolder? wo, out string payload)
    {
        payload = string.Empty;
        var all = wo?.AllWorldObjects;
        if (all == null) return false;

        var sb = new System.Text.StringBuilder(160);
        sb.Append(WorldObjectMovePrefix);
        int entries = 0;

        for (int i = 0; i < all.Count; i++)
        {
            var o = all[i];
            if (o == null) continue;

            bool isVanillaCaravan = o is Caravan && o.GetType().Assembly == typeof(WorldObject).Assembly;
            bool isTransporter = o is TravellingTransporters;
            bool isMoving = isVanillaCaravan && o is Caravan vc && vc.pather != null
                ? (CaravanPatherMovingField?.GetValue(vc.pather) is true)
                : IsWorldObjectMoving(o);

            // If a mod WorldObject is moving via a custom pather (not vanilla Caravan_PathFollower and not traveledPct),
            // fall back to full WorldObjects Scribe so custom pather state stays authoritative.
            if (isMoving && !isVanillaCaravan && !isTransporter && !TryReadWorldObjectTraveledPct(o, out _))
                return false;

            if (!isMoving && !isVanillaCaravan && !isTransporter)
                continue;

            var (tileId, layerId) = ExtractPlanetTile(o.Tile);
            int destTileId = -1;
            int destLayerId = 0;
            int nextTileId = -1;
            int nextLayerId = 0;
            int costLeftBits = 0;
            int costTotalBits = 0;
            int traveledPctBits = BitConverter.SingleToInt32Bits(float.NaN);
            Vector3 vanillaCaravanTweenedPos = default;
            bool hasVanillaCaravanTweenedPos = false;

            if (isVanillaCaravan && o is Caravan caravan && caravan.pather != null)
            {
                if (CaravanPatherDestTileField?.GetValue(caravan.pather) is PlanetTile dt)
                    (destTileId, destLayerId) = ExtractPlanetTile(dt);
                if (CaravanPatherNextTileField?.GetValue(caravan.pather) is PlanetTile nt)
                    (nextTileId, nextLayerId) = ExtractPlanetTile(nt);
                if (CaravanPatherCostLeftField?.GetValue(caravan.pather) is float cl)
                    costLeftBits = BitConverter.SingleToInt32Bits(cl);
                if (CaravanPatherCostTotalField?.GetValue(caravan.pather) is float ct)
                    costTotalBits = BitConverter.SingleToInt32Bits(ct);
                if (caravan.tweener != null)
                {
                    vanillaCaravanTweenedPos = caravan.tweener.TweenedPos;
                    hasVanillaCaravanTweenedPos = true;
                }
            }
            else if (TryReadWorldObjectTraveledPct(o, out float pct))
            {
                traveledPctBits = BitConverter.SingleToInt32Bits(pct);
            }

            sb.Append('\n');
            sb.Append(o.ID.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(tileId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(layerId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(isMoving ? '1' : '0').Append('|')
              .Append(destTileId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(destLayerId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(nextTileId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(nextLayerId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(costLeftBits.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(costTotalBits.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(traveledPctBits.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(isMoving && o is Caravan c && CaravanPatherPausedField?.GetValue(c.pather) is true ? '1' : '0');
            if (hasVanillaCaravanTweenedPos)
            {
                // WORLDMOVE clients do not tick Caravan_Tweener. Send the host's rendered position
                // as bit-exact optional tail fields so world icons continue to move authoritatively.
                sb.Append('|').Append(BitConverter.SingleToInt32Bits(vanillaCaravanTweenedPos.x).ToString(CultureInfo.InvariantCulture))
                  .Append('|').Append(BitConverter.SingleToInt32Bits(vanillaCaravanTweenedPos.y).ToString(CultureInfo.InvariantCulture))
                  .Append('|').Append(BitConverter.SingleToInt32Bits(vanillaCaravanTweenedPos.z).ToString(CultureInfo.InvariantCulture));
            }
            entries++;
        }

        if (entries == 0)
            return false;

        payload = sb.ToString();
        return true;
    }

    private static ulong ComputeWorldObjectsSignature(WorldObjectsHolder wo) =>
        ComputeWorldObjectsStructureSignature(wo);

    private static ulong ComputeZonesSignature(ZoneManager zm)
    {
        var zones = zm.AllZones;
        if (zones == null) return 0UL;
        ulong h = 14695981039346656037UL;
        h ^= (ulong)zones.Count;
        h *= 1099511628211UL;
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (z == null) continue;
            h ^= (ulong)(uint)z.ID;
            h *= 1099511628211UL;
            h ^= (ulong)(uint)z.CellCount;
            h *= 1099511628211UL;
            h ^= ZoneHiddenField?.GetValue(z) is true ? 1UL : 0UL;
            h *= 1099511628211UL;
            if (!string.IsNullOrEmpty(z.label))
            {
                h ^= ComputeFnv1a64(z.label);
                h *= 1099511628211UL;
            }
            if (z is IPlantToGrowSettable grower)
            {
                string pName = grower.GetPlantDefToGrow()?.defName ?? string.Empty;
                h ^= ComputeFnv1a64(pName);
                h *= 1099511628211UL;
            }
        }
        return h;
    }

    private static ulong ComputeAreasSignature(AreaManager am)
    {
        var areas = am.AllAreas;
        if (areas == null) return 0UL;
        ulong h = 14695981039346656037UL;
        h ^= (ulong)areas.Count;
        h *= 1099511628211UL;
        for (int i = 0; i < areas.Count; i++)
        {
            var a = areas[i];
            if (a == null) continue;
            h ^= (ulong)(uint)a.ID;
            h *= 1099511628211UL;
            h ^= (ulong)(uint)a.TrueCount;
            h *= 1099511628211UL;
        }
        return h;
    }

    private static ulong ComputeWeatherSignature(WeatherManager wm)
    {
        ulong h = 14695981039346656037UL;
        h ^= wm.curWeather != null ? ComputeFnv1a64(wm.curWeather.defName ?? string.Empty) : 0UL;
        h *= 1099511628211UL;
        h ^= wm.lastWeather != null ? ComputeFnv1a64(wm.lastWeather.defName ?? string.Empty) : 0UL;
        h *= 1099511628211UL;
        return h;
    }

    private static ulong ComputeConditionsSignature(GameConditionManager gcm)
    {
        var conds = gcm.ActiveConditions;
        if (conds == null) return 0UL;
        ulong h = 14695981039346656037UL;
        h ^= (ulong)conds.Count;
        h *= 1099511628211UL;
        for (int i = 0; i < conds.Count; i++)
        {
            var c = conds[i];
            if (c == null) continue;
            h ^= c.def != null ? ComputeFnv1a64(c.def.defName ?? string.Empty) : 0UL;
            h *= 1099511628211UL;
            h ^= c.Permanent ? 1UL : 0UL;
            h *= 1099511628211UL;
        }
        return h;
    }

    internal static bool IsPassiveModHudWindow(Window? win)
    {
        if (win == null) return false;
        if (win.layer != WindowLayer.GameUI) return false;
        if (win.forcePause || win.absorbInputAroundWindow || win.closeOnAccept || win.closeOnCancel)
            return false;
        if (win is MainTabWindow or FloatMenu or Dialog_NodeTree or ImmediateWindow or Page)
            return false;

        var type = win.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type) || type.Assembly == typeof(HostSyncPublisher).Assembly)
            return false;

        if (!ParameterlessWindowCtorCache.TryGetValue(type, out bool hasCtor))
        {
            hasCtor = type.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null) != null;
            ParameterlessWindowCtorCache[type] = hasCtor;
        }
        return hasCtor;
    }

    internal static string CollectActivePassiveModHudPayload(IList<Window>? windows)
    {
        if (windows == null || windows.Count == 0)
            return string.Empty;

        List<string>? names = null;
        for (int i = 0; i < windows.Count; i++)
        {
            var win = windows[i];
            if (!IsPassiveModHudWindow(win)) continue;
            string? fullName = win.GetType().FullName;
            if (string.IsNullOrEmpty(fullName)) continue;
            names ??= new List<string>(2);
            if (!names.Contains(fullName))
                names.Add(fullName);
        }
        if (names == null || names.Count == 0)
            return string.Empty;
        if (names.Count > 1)
            names.Sort(StringComparer.Ordinal);
        return string.Join("\n", names);
    }

    private void CheckStatefulModComponents(long nowMs, bool force)
    {
        if (!force && nowMs - _lastModComponentsPulseMs < ModComponentsPulseMs)
            return;

        _lastModComponentsPulseMs = nowMs;
        if (HasAnyStatefulModGlobalComponent() ||
            !string.IsNullOrEmpty(_latestPolledPassiveModHuds) ||
            !string.IsNullOrEmpty(_lastPublishedPassiveModHuds))
        {
            _pendingMapSubstates.Add((-1, MapSubstateKind.ModComponents));
        }

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m != null && HasAnyStatefulModMapComponent(m))
                    _pendingMapSubstates.Add((m.uniqueID, MapSubstateKind.ModComponents));
            }
        }
    }

    private static bool TryGetCustomPawnAngle(Pawn pawn, out float angle)
    {
        angle = 0f;
        var type = pawn.GetType();
        if (type == typeof(Pawn)) return false;

        if (!CustomPawnAnglePropCache.TryGetValue(type, out var prop))
        {
            var candidate = type.GetProperty("Angle", BindingFlags.Instance | BindingFlags.Public);
            prop = candidate != null && candidate.PropertyType == typeof(float) && candidate.CanRead && candidate.CanWrite
                ? candidate
                : null;
            CustomPawnAnglePropCache[type] = prop;
        }
        if (prop == null) return false;

        try
        {
            if (prop.GetValue(pawn) is float f && !float.IsNaN(f) && !float.IsInfinity(f))
            {
                angle = f;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool IsStatefulModComponentType(Type? compType, Type baseType)
    {
        if (compType == null || !ThingScribeSerializer.IsNonCoreModType(compType))
            return false;

        if (StatefulModCompTypeCache.TryGetValue(compType, out bool cached))
            return cached;

        var exposeMethod = compType.GetMethod("ExposeData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        bool stateful = exposeMethod?.DeclaringType is { } decl &&
                        decl != baseType &&
                        ThingScribeSerializer.IsNonCoreModType(decl);
        StatefulModCompTypeCache[compType] = stateful;
        return stateful;
    }

    private static bool HasAnyStatefulModGlobalComponent()
    {
        var gameComps = Current.Game?.components;
        if (gameComps != null)
        {
            for (int i = 0; i < gameComps.Count; i++)
            {
                if (gameComps[i] != null && IsStatefulModComponentType(gameComps[i].GetType(), typeof(GameComponent)))
                    return true;
            }
        }

        var worldComps = Current.Game?.World?.components;
        if (worldComps != null)
        {
            for (int i = 0; i < worldComps.Count; i++)
            {
                if (worldComps[i] != null && IsStatefulModComponentType(worldComps[i].GetType(), typeof(WorldComponent)))
                    return true;
            }
        }

        return false;
    }

    private static bool HasAnyStatefulModMapComponent(Map map)
    {
        var mapComps = map.components;
        if (mapComps == null) return false;
        for (int i = 0; i < mapComps.Count; i++)
        {
            if (mapComps[i] != null && IsStatefulModComponentType(mapComps[i].GetType(), typeof(MapComponent)))
                return true;
        }
        return false;
    }

    internal static bool TryEncodeModComponentDelta(
        string? previousXml,
        string currentXml,
        bool forceFull,
        out string wireXml)
    {
        if (!forceFull && string.Equals(previousXml, currentXml, StringComparison.Ordinal))
        {
            wireXml = string.Empty;
            return false;
        }

        if (!forceFull &&
            !string.IsNullOrEmpty(previousXml) &&
            ThingScribeSerializer.TryBuildSnapshotDiff(previousXml, currentXml, out string diffXml) &&
            !string.IsNullOrEmpty(diffXml) &&
            diffXml.Length + ModComponentDiffPrefix.Length < currentXml.Length)
        {
            wireXml = ModComponentDiffPrefix + diffXml;
            return true;
        }

        wireXml = currentXml;
        return true;
    }

    internal static bool IsDirtyScanCandidate(Thing? thing)
    {
        if (thing == null || thing is Pawn || !thing.Spawned || !IsSyncableThing(thing))
            return false;

        if (thing is IThingHolder && thing is not Corpse)
            return true;

        if (ThingScribeSerializer.IsNonCoreModType(thing.GetType()))
            return true;

        if (thing is ThingWithComps twc && twc.AllComps != null)
        {
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (comp != null &&
                    (comp is CompHibernatable ||
                     comp is IThingHolder ||
                     comp is CompAssignableToPawn ||
                     ThingScribeSerializer.IsNonCoreModType(comp.GetType())))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool HasNonCoreModTypeOrComp(Thing? thing)
    {
        if (thing == null) return false;
        if (ThingScribeSerializer.IsNonCoreModType(thing.GetType()))
            return true;
        if (thing is ThingWithComps twc && twc.AllComps != null)
        {
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (comp != null && ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                    return true;
            }
        }
        return false;
    }

    internal static ulong ComputeCoreContainerAndHibernatableSignature(Thing thing)
    {
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        static void MixHolder(ref ulong hash, IThingHolder holder)
        {
            ThingOwner? owner = null;
            try { owner = holder.GetDirectlyHeldThings(); } catch { }
            if (owner == null)
            {
                Mix(ref hash, 0UL);
                return;
            }
            Mix(ref hash, (ulong)(uint)owner.Count);
            for (int i = 0; i < owner.Count; i++)
            {
                var item = owner[i];
                if (item == null) continue;
                Mix(ref hash, (ulong)(uint)item.thingIDNumber);
                Mix(ref hash, (ulong)(uint)item.stackCount);
            }
        }

        if (thing is IThingHolder directHolder)
            MixHolder(ref h, directHolder);

        // PLAY-53: Track Core/DLC Building_Bed mode & CompAssignableToPawn owner mutations so pure vanilla
        // beds, thrones, meditation spots, graves, and caskets trigger delta refreshes without mod comps.
        if (thing is Building_Bed bed)
        {
            Mix(ref h, (ulong)(uint)bed.ForOwnerType);
            Mix(ref h, bed.Medical ? 1UL : 0UL);
        }

        if (thing is ThingWithComps twc && twc.AllComps != null)
        {
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (comp is CompHibernatable hib)
                {
                    Mix(ref h, (ulong)(hib.State?.shortHash ?? 0));
                }
                if (comp is IThingHolder compHolder)
                {
                    MixHolder(ref h, compHolder);
                }
                if (comp is CompAssignableToPawn assignable)
                {
                    var assigned = assignable.AssignedPawnsForReading;
                    int assignedCount = assigned?.Count ?? 0;
                    Mix(ref h, (ulong)(uint)assignedCount);
                    for (int p = 0; p < assignedCount; p++)
                        Mix(ref h, (ulong)(uint)(assigned![p]?.thingIDNumber ?? 0));

                    var uninstalled = CompAssignableUninstalledPawnsField?.GetValue(assignable) as List<Pawn>;
                    int uninstalledCount = uninstalled?.Count ?? 0;
                    Mix(ref h, (ulong)(uint)uninstalledCount);
                    for (int p = 0; p < uninstalledCount; p++)
                        Mix(ref h, (ulong)(uint)(uninstalled![p]?.thingIDNumber ?? 0));
                }
            }
        }

        return h;
    }

    private void ScanModThingsForDirtyState(long nowMs)
    {
        var maps = Current.Game?.Maps;
        if (maps == null || maps.Count == 0) return;

        if (_dirtyScanFrameWindowMs == 0 || nowMs - _dirtyScanFrameWindowMs >= SharedFrameBudgetWindowMs)
        {
            _dirtyScanFrameWindowMs = nowMs;
            _dirtyScanFrameEvaluated = 0;
            _dirtyScanFrameElapsedMs = 0;
        }
        if (_dirtyScanFrameEvaluated >= DirtyScanMaxEntitiesPerFrame ||
            _dirtyScanFrameElapsedMs >= DirtyScanBudgetMs)
        {
            return;
        }

        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
        var sw = Stopwatch.StartNew();
        int visitedSteps = 0;
        const int MaxScanStepsPerFrame = 256;

        try
        {
            while (_dirtyScanFrameEvaluated < DirtyScanMaxEntitiesPerFrame &&
                   visitedSteps < MaxScanStepsPerFrame &&
                   (_dirtyScanFrameElapsedMs + sw.Elapsed.TotalMilliseconds) < DirtyScanBudgetMs)
            {
                if (_dirtyScanMapIndex >= maps.Count)
                    _dirtyScanMapIndex = 0;

                var map = maps[_dirtyScanMapIndex];
                var allThings = map?.listerThings?.AllThings;
                if (map == null || allThings == null || allThings.Count == 0)
                {
                    _dirtyScanMapIndex = (_dirtyScanMapIndex + 1) % maps.Count;
                    _dirtyScanThingIndex = 0;
                    visitedSteps++;
                    continue;
                }

                if (_dirtyScanThingIndex >= allThings.Count)
                {
                    _dirtyScanThingIndex = 0;
                    _dirtyScanMapIndex = (_dirtyScanMapIndex + 1) % maps.Count;
                    visitedSteps++;
                    continue;
                }

                var thing = allThings[_dirtyScanThingIndex++];
                visitedSteps++;

                if (!IsDirtyScanCandidate(thing))
                    continue;

                var key = (map.uniqueID, thing.thingIDNumber);
                if (_pendingRefreshKeys.Contains(key))
                    continue;

                if (_lastDirtyScanMsByThing.TryGetValue(key, out long lastScanMs) &&
                    nowMs - lastScanMs < DirtyScanCooldownMs)
                {
                    continue;
                }

                _lastDirtyScanMsByThing[key] = nowMs;
                _dirtyScanFrameEvaluated++;
                DirtyScanEvaluated++;

                if (!HasNonCoreModTypeOrComp(thing))
                {
                    ulong structSig = ComputeCoreContainerAndHibernatableSignature(thing);
                    if (_lastCoreStructSig.TryGetValue(key, out ulong prevSig))
                    {
                        if (prevSig != structSig)
                        {
                            _lastCoreStructSig[key] = structSig;
                            NotifyThingRefreshed(thing, map);
                            DirtyScanTriggered++;
                        }
                    }
                    else
                    {
                        _lastCoreStructSig[key] = structSig;
                    }
                    continue;
                }

                if (!ThingScribeSerializer.TrySerializeThing(thing, out string xml))
                    continue;

                ulong hash = ComputeFnv1a64(xml);
                if (_lastRefreshHash.TryGetValue(key, out ulong prevHash))
                {
                    if (prevHash != hash)
                    {
                        _cachedDirtyScanXml[key] = new CachedThingXmlEntry(
                            xml,
                            hash,
                            curTick,
                            nowMs,
                            (short)thing.Position.x,
                            (short)thing.Position.z,
                            thing.Rotation.AsByte,
                            thing.stackCount);
                        NotifyThingRefreshedInternal(thing, map, preserveDirtyScanCache: true);
                        DirtyScanTriggered++;
                    }
                }
                else
                {
                    _lastRefreshHash[key] = hash;
                }
            }
        }
        finally
        {
            _dirtyScanFrameElapsedMs += sw.Elapsed.TotalMilliseconds;
        }
    }

    private bool TryBuildModComponentsPayload(int mapId, bool forceFull, ModComponentBaselines.Batch commit, out string xml)
    {
        xml = string.Empty;
        var entries = commit.Entries;

        void TryAppend(byte scope, IExposable? comp, Type baseType)
        {
            if (comp == null || entries.Count >= SyncWireCodec.MaxModComponentsPerBundle)
                return;
            var type = comp.GetType();
            if (!IsStatefulModComponentType(type, baseType))
                return;
            string? typeName = type.FullName;
            if (string.IsNullOrEmpty(typeName) || !ThingScribeSerializer.TrySerializeExposable(comp, out string cXml))
                return;

            commit.Add(scope, typeName, cXml);
        }

        if (mapId < 0)
        {
            var gameComps = Current.Game?.components;
            if (gameComps != null)
            {
                for (int i = 0; i < gameComps.Count && entries.Count < SyncWireCodec.MaxModComponentsPerBundle; i++)
                    TryAppend(0, gameComps[i], typeof(GameComponent));
            }

            var worldComps = Current.Game?.World?.components;
            if (worldComps != null)
            {
                for (int i = 0; i < worldComps.Count && entries.Count < SyncWireCodec.MaxModComponentsPerBundle; i++)
                    TryAppend(1, worldComps[i], typeof(WorldComponent));
            }

            string hudPayload = CollectActivePassiveModHudPayload(Find.WindowStack?.Windows);
            _latestPolledPassiveModHuds = hudPayload;
            bool hudChanged = _lastPublishedPassiveModHuds == null
                ? !string.IsNullOrEmpty(hudPayload)
                : !string.Equals(_lastPublishedPassiveModHuds, hudPayload, StringComparison.Ordinal);
            if (entries.Count < SyncWireCodec.MaxModComponentsPerBundle &&
                (hudChanged || (forceFull && !string.IsNullOrEmpty(hudPayload))))
            {
                commit.Huds = hudPayload;
                string wireHudPayload = string.IsNullOrEmpty(hudPayload) ? "<none/>" : hudPayload;
                entries.Add(new ModComponentStateEntry(PassiveModHudScope, PassiveModHudEntryKey, wireHudPayload));
            }
        }
        else
        {
            var map = FindMapById(mapId);
            var mapComps = map?.components;
            if (mapComps != null)
            {
                for (int i = 0; i < mapComps.Count && entries.Count < SyncWireCodec.MaxModComponentsPerBundle; i++)
                    TryAppend(2, mapComps[i], typeof(MapComponent));
            }
        }

        commit.Finish();
        if (entries.Count == 0) return false;
        xml = SyncWireCodec.PackModComponentsXml(entries);
        return !string.IsNullOrEmpty(xml);
    }

    private static int CountSpawnedPawns()
    {
        var maps = Current.Game?.Maps;
        if (maps == null) return 0;
        int total = 0;
        for (int i = 0; i < maps.Count; i++)
            total += maps[i]?.mapPawns?.AllPawnsSpawnedCount ?? 0;
        return total;
    }

    // Quest rewards can reference newly generated world pawns before the periodic roster poll.
    // Publish the same Scribe graph over the chunk-capable substate channel before its letters.
    internal bool PublishQuests(long nowMs)
    {
        if (!ShouldPublish || Find.WorldPawns == null || Find.TransportShipManager == null) return false;
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot()
            .Where(p => MirrorWorldBootstrap.CanPublish(p.PeerId)).ToArray();
        if (peers.Length == 0) return false;
        FlushPendingLifecycleBeforeWorldEvent();
        var key = (-1, MapSubstateKind.WorldPawns);
        ulong sig = ComputeWorldPawnsSignature(Find.WorldPawns);
        bool includePawns = _pendingMapSubstates.Contains(key) ||
            !_lastPolledCoreSubstateSig.TryGetValue(key, out var previous) || previous != sig;
        if (!ThingScribeSerializer.TrySerializeExposable(new ThingScribeSerializer.QuestSnapshot(includePawns), out var xml))
            return false;
        try
        {
            var msg = new MapSubstateScribeMessage(RimStreamSession.HostEpoch, -1, MapSubstateKind.Quests, xml);
            if (SendSubstate(peers, SyncWireCodec.EncodeMapSubstateScribe(msg)) == 0) return false;
            SubstatesSent++;
            if (includePawns)
            {
                _pendingMapSubstates.Remove(key);
                _lastSubstateHash.Remove(key);
                _lastPolledCoreSubstateSig[key] = sig;
                _lastSubstateSentMs[key] = nowMs;
            }
            return true;
        }
        catch (InvalidDataException ex)
        {
            SubstatesEncodeFailed++;
            Log.Warning($"[RimStream] Quest snapshot requires full resync: {ex.Message}");
            MirrorWorldBootstrap.ResyncAllReadyPeers();
            return false;
        }
    }

    private void FlushMapSubstates(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs, bool force)
    {
        if (_pendingMapSubstates.Count == 0) return;
        var items = _pendingMapSubstates.ToArray();
        Array.Sort(items, static (a, b) =>
        {
            static int Order(MapSubstateKind k) => k switch
            {
                MapSubstateKind.WorldPawns => 0,
                MapSubstateKind.Ideos or MapSubstateKind.Quests => 1,
                _ => 2
            };
            return Order(a.Kind).CompareTo(Order(b.Kind));
        });

        for (int i = 0; i < items.Length; i++)
        {
            var key = items[i];
            var (mapId, kind) = key;
            if (!force &&
                _lastSubstateSentMs.TryGetValue(key, out long lastSent) &&
                nowMs - lastSent < SubstateCoalesceMs)
            {
                continue;
            }
            _pendingMapSubstates.Remove(key);

            string xml;
            ModComponentBaselines.Batch? commit = null;
            ulong? pendingHash = null;
            bool isWorldMoveDelta = false;
            ulong pendingWorldMoveHash = 0;
            bool isResearchDelta = false;
            bool isFullResearchSync = false;
            ulong pendingResearchStructSig = 0;
            if (kind == MapSubstateKind.ModComponents)
            {
                commit = new ModComponentBaselines.Batch(_componentBaselines, mapId, nowMs, force);
                if (!TryBuildModComponentsPayload(mapId, force, commit, out xml))
                {
                    SubstatesDeduplicated++;
                    continue;
                }
            }
            else if (kind == MapSubstateKind.WorldObjects && !force && !_worldObjectsFullSyncPending &&
                     Find.WorldObjects != null &&
                     TryBuildWorldObjectMovePayload(Find.WorldObjects, out string movePayload))
            {
                ulong moveHash = ComputeFnv1a64(movePayload);
                if (_hasWorldObjectsMovePayloadHash && _lastWorldObjectsMovePayloadHash == moveHash)
                {
                    SubstatesDeduplicated++;
                    continue;
                }
                xml = movePayload;
                isWorldMoveDelta = true;
                pendingWorldMoveHash = moveHash;
            }
            else if (kind == MapSubstateKind.Research && Find.ResearchManager != null)
            {
                var rm = Find.ResearchManager;
                ulong structSig = ComputeResearchStructuralSignature(rm);
                bool canSendDelta = !force &&
                                    _hasResearchBaseline &&
                                    structSig == _lastResearchStructuralSig &&
                                    (nowMs - _lastFullResearchSyncMs < ResearchFullReconcileIntervalMs);
                if (canSendDelta &&
                    TryBuildResearchDeltaPayload(rm, _lastResearchCurProjDefName, _lastResearchProgressBits, out string deltaPayload, out bool hasChange))
                {
                    if (!hasChange)
                    {
                        SubstatesDeduplicated++;
                        continue;
                    }
                    xml = deltaPayload;
                    isResearchDelta = true;
                    pendingResearchStructSig = structSig;
                }
                else
                {
                    if (!ThingScribeSerializer.TrySerializeExposable(rm, out xml)) continue;
                    ulong xmlHash = ComputeFnv1a64(xml);
                    if (!force && _lastSubstateHash.TryGetValue(key, out ulong prevHash) && prevHash == xmlHash)
                    {
                        SubstatesDeduplicated++;
                        continue;
                    }
                    pendingHash = xmlHash;
                    isFullResearchSync = true;
                    pendingResearchStructSig = structSig;
                }
            }
            else
            {
                IExposable? target = kind switch
                {
                    MapSubstateKind.Zones => FindMapById(mapId)?.zoneManager,
                    MapSubstateKind.Areas => FindMapById(mapId)?.areaManager,
                    MapSubstateKind.Research => Find.ResearchManager,
                    MapSubstateKind.Weather => FindMapById(mapId)?.weatherManager,
                    MapSubstateKind.GameConditions => FindMapById(mapId)?.gameConditionManager,
                    MapSubstateKind.WorldConditions => Find.World?.gameConditionManager,
                    MapSubstateKind.WorldPawns => Find.WorldPawns,
                    MapSubstateKind.WorldObjects => Find.WorldObjects,
                    MapSubstateKind.Lords => FindMapById(mapId)?.lordManager,
                    MapSubstateKind.PassingShips => FindMapById(mapId)?.passingShipManager,
                    MapSubstateKind.Ideos => Find.IdeoManager,
                    _ => null
                };
                if (target == null) continue;
                if (!ThingScribeSerializer.TrySerializeExposable(target, out xml)) continue;

                ulong xmlHash = ComputeFnv1a64(xml);
                if (!force && _lastSubstateHash.TryGetValue(key, out ulong prevHash) && prevHash == xmlHash)
                {
                    SubstatesDeduplicated++;
                    continue;
                }
                pendingHash = xmlHash;
            }

            try
            {
                if (_failedSubstates.TryGetValue(key, out var failed) && failed == ComputeFnv1a64(xml))
                    continue;
                var msg = new MapSubstateScribeMessage(epoch, mapId, kind, xml);
                byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(msg);
                int sent = SendSubstate(peers, encoded);
                if (sent > 0)
                {
                    if (commit != null)
                    {
                        commit.Commit();
                        if (commit.Huds != null) _lastPublishedPassiveModHuds = commit.Huds;
                    }
                    if (pendingHash.HasValue)
                        _lastSubstateHash[key] = pendingHash.Value;
                    if (kind == MapSubstateKind.WorldObjects)
                    {
                        if (isWorldMoveDelta)
                        {
                            _lastWorldObjectsMovePayloadHash = pendingWorldMoveHash;
                            _hasWorldObjectsMovePayloadHash = true;
                            WorldObjectMoveDeltasSent++;
                        }
                        else
                        {
                            _worldObjectsFullSyncPending = false;
                            _hasWorldObjectsMovePayloadHash = false;
                        }
                    }
                    else if (kind == MapSubstateKind.Research && Find.ResearchManager != null)
                    {
                        if (isResearchDelta)
                        {
                            SnapshotResearchBaseline(Find.ResearchManager, pendingResearchStructSig, _lastFullResearchSyncMs);
                            ResearchDeltasSent++;
                        }
                        else if (isFullResearchSync)
                        {
                            SnapshotResearchBaseline(Find.ResearchManager, pendingResearchStructSig, nowMs);
                        }
                    }
                    _lastSubstateSentMs[key] = nowMs;
                    _failedSubstates.Remove(key);
                    SubstatesSent++;
                }
                else if (peers.Count > 0)
                {
                    _pendingMapSubstates.Add(key);
                }
            }
            catch (Exception ex)
            {
                SubstatesEncodeFailed++;
                // Keep the last delivered baseline intact. Recover via a fresh snapshot
                // once per failed version rather than reloading every poll.
                ulong failedHash = ComputeFnv1a64(xml);
                if (!_failedSubstates.TryGetValue(key, out var previous) || previous != failedHash)
                {
                    _failedSubstates[key] = failedHash;
                    MirrorWorldBootstrap.ResyncAllReadyPeers();
                }
                _lastSubstateSentMs[key] = nowMs;
                Log.Warning($"[RimStream] Skipped oversized or invalid MapSubstate '{kind}' (map={mapId}, chars={xml.Length}): {ex.Message}");
            }
        }
    }

    private readonly Dictionary<(int, MapSubstateKind), ulong> _failedSubstates = new();

    private static int SendSubstate(IReadOnlyList<AuthenticatedPeer> peers, byte[] encoded)
    {
        if (encoded.Length <= SyncWireCodec.MaxXmlBytes)
            return BroadcastCount(peers, PacketType.MapSubstateScribe, encoded, dropIfFull: false);

        var remaining = new List<AuthenticatedPeer>(peers);
        foreach (var chunk in SubstateTransfer.Split(encoded))
        {
            for (int i = remaining.Count - 1; i >= 0; i--)
            {
                int id = remaining[i].PeerId;
                if (RimStreamSession.TrySendToPeer(id, PacketType.MapSubstateChunk, chunk)) continue;
                RimStreamSession.HostServer?.DisconnectPeer(id);
                remaining.RemoveAt(i);
            }
            if (remaining.Count == 0) break;
        }
        return remaining.Count;
    }

    private static void SendPawnInspectSync(AuthenticatedPeer peer, Map map, Pawn pawn)
    {
        var msg = CapturePawnInspect(map, pawn);
        SendIncrementalCatalogForThing(peer, pawn, RimStreamSession.HostEpoch);
        RimStreamSession.TrySendToPeer(peer.PeerId, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(msg), dropIfFull: true);
    }

    internal static void PublishPawnCorrection(Map map, Pawn pawn, int? onlyPeer)
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot()
            .Where(p => (!onlyPeer.HasValue || p.PeerId == onlyPeer.Value) && MirrorWorldBootstrap.CanPublish(p.PeerId)).ToArray();
        if (peers.Length == 0) return;
        var msg = CapturePawnInspect(map, pawn);
        SendIncrementalCatalogForThing(peers, pawn, RimStreamSession.HostEpoch);
        Broadcast(peers, PacketType.PawnInspectSync, SyncWireCodec.EncodePawnInspectSync(msg), dropIfFull: false);
    }

    private static PawnInspectSyncMessage CapturePawnInspect(Map map, Pawn pawn)
    {
        string jobReport = string.Empty;
        try { jobReport = pawn.GetJobReport() ?? string.Empty; } catch { }

        var needs = new List<PawnNeedEntry>(8);
        var allNeeds = pawn.needs?.AllNeeds;
        if (allNeeds != null)
        {
            for (int i = 0; i < allNeeds.Count && needs.Count < 64; i++)
            {
                var n = allNeeds[i];
                if (n?.def != null)
                    needs.Add(new PawnNeedEntry(n.def.defName, n.CurLevel));
            }
        }

        string hediffXml = string.Empty;
        if (pawn.health?.hediffSet != null)
            ThingScribeSerializer.TrySerializeExposable(pawn.health.hediffSet, out hediffXml);

        string equipXml = string.Empty;
        if (pawn.equipment != null)
            ThingScribeSerializer.TrySerializeExposable(pawn.equipment, out equipXml);

        string apparelXml = string.Empty;
        if (pawn.apparel != null)
            ThingScribeSerializer.TrySerializeExposable(pawn.apparel, out apparelXml);

        string abilitiesXml = string.Empty;
        if (pawn.abilities != null)
            ThingScribeSerializer.TrySerializeExposable(pawn.abilities, out abilitiesXml);

        string entropyXml = string.Empty;
        if (pawn.psychicEntropy != null)
            ThingScribeSerializer.TrySerializeExposable(pawn.psychicEntropy, out entropyXml);

        List<PawnCustomCompEntry>? customComps = null;
        var allComps = pawn.AllComps;
        if (allComps != null)
        {
            for (int i = 0; i < allComps.Count && (customComps?.Count ?? 0) < SyncWireCodec.MaxPawnCustomComps; i++)
            {
                var comp = allComps[i];
                if (comp == null || !ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                    continue;
                string typeFullName = ComponentIdentity.Key(comp);
                if (string.IsNullOrEmpty(typeFullName)) continue;
                if (!ThingScribeSerializer.TrySerializeThingComp(comp, out string compXml))
                    continue;
                customComps ??= new List<PawnCustomCompEntry>(4);
                customComps.Add(new PawnCustomCompEntry(i, typeFullName, compXml));
            }
        }

        return new PawnInspectSyncMessage(
            RimStreamSession.HostEpoch,
            map.uniqueID,
            pawn.thingIDNumber,
            jobReport,
            needs,
            hediffXml,
            equipXml,
            apparelXml,
            abilitiesXml,
            entropyXml,
            customComps);
    }

    private void RecordRecentSpawn(string entry)
    {
        if (_recentSpawns.Count >= MaxRecentSpawnLogs)
            _recentSpawns.Dequeue();
        _recentSpawns.Enqueue(entry);
    }

    private void FlushThingDespawns(IReadOnlyList<AuthenticatedPeer> peers, int budget)
    {
        while (budget-- > 0 && _pendingDespawns.Count > 0)
        {
            var msg = _pendingDespawns.Dequeue();
            Broadcast(peers, PacketType.ThingDespawn, SyncWireCodec.EncodeThingDespawn(msg), dropIfFull: false);
            DespawnsSent++;
        }
    }

    internal static IEnumerable<IReadOnlyList<GridDeltaEntry>> SliceGridDeltaBatches(IReadOnlyList<GridDeltaEntry> all)
    {
        if (all == null || all.Count == 0)
            yield break;

        if (all.Count <= SyncWireCodec.MaxGridDeltasPerBatch)
        {
            yield return all;
            yield break;
        }

        for (int offset = 0; offset < all.Count; offset += SyncWireCodec.MaxGridDeltasPerBatch)
        {
            int count = Math.Min(SyncWireCodec.MaxGridDeltasPerBatch, all.Count - offset);
            var chunk = new GridDeltaEntry[count];
            for (int i = 0; i < count; i++)
                chunk[i] = all[offset + i];
            yield return chunk;
        }
    }

    internal static IEnumerable<IReadOnlyList<DesignationDeltaEntry>> SliceDesignationDeltaBatches(IReadOnlyList<DesignationDeltaEntry> all)
    {
        if (all == null || all.Count == 0)
            yield break;

        if (all.Count <= SyncWireCodec.MaxDesignationsPerBatch)
        {
            yield return all;
            yield break;
        }

        for (int offset = 0; offset < all.Count; offset += SyncWireCodec.MaxDesignationsPerBatch)
        {
            int count = Math.Min(SyncWireCodec.MaxDesignationsPerBatch, all.Count - offset);
            var chunk = new DesignationDeltaEntry[count];
            for (int i = 0; i < count; i++)
                chunk[i] = all[offset + i];
            yield return chunk;
        }
    }

    // Detach a whole generation before encoding. Writers can coalesce the next frame
    // without changing a list held by the encoder or blocking on network I/O.
    internal Dictionary<int, List<GridDeltaEntry>>? TakeGridDeltas()
    {
        lock (_gridGate)
        {
            if (!_hasPendingGrids) return null;
            _hasPendingGrids = false;
            (_pendingGrids, _spareGrids) = (_spareGrids, _pendingGrids);
            foreach (var list in _pendingGrids.Values) list.Clear();
            foreach (var index in _pendingGridCoalesceIndex.Values) index.Clear();
            return _spareGrids;
        }
    }

    private void FlushGridDeltas(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
    {
        var outgoing = TakeGridDeltas();
        if (outgoing == null) return;
        foreach (var kv in outgoing)
        {
            if (kv.Value.Count == 0) continue;
            foreach (var chunk in SliceGridDeltaBatches(kv.Value))
            {
                SendIncrementalCatalogForGrid(peers, chunk, epoch);
                byte[] encoded = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(epoch, kv.Key, chunk));
                Broadcast(peers, PacketType.GridDelta, encoded, dropIfFull: false);
            }
        }
    }

    private void FlushDesignationDeltas(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
    {
        if (_pendingDesignations.Count == 0) return;
        foreach (var kv in _pendingDesignations)
        {
            if (kv.Value.Count == 0) continue;
            foreach (var chunk in SliceDesignationDeltaBatches(kv.Value))
            {
                byte[] encoded = SyncWireCodec.EncodeDesignationDeltaBatch(new DesignationDeltaBatchMessage(epoch, kv.Key, chunk));
                Broadcast(peers, PacketType.DesignationDelta, encoded, dropIfFull: false);
            }
            kv.Value.Clear();
        }
    }

    private void FlushVisualEvents(IReadOnlyList<AuthenticatedPeer> peers, long epoch)
    {
        if (_pendingVisuals.Count == 0) return;
        foreach (var kv in _pendingVisuals)
        {
            if (kv.Value.Count == 0) continue;
            byte[] encoded = SyncWireCodec.EncodeVisualEventBatch(new VisualEventBatchMessage(epoch, kv.Key, kv.Value));
            Broadcast(peers, PacketType.VisualEventBatch, encoded, dropIfFull: true);
            kv.Value.Clear();
        }
    }

    private static void SendIncrementalCatalogForThing(AuthenticatedPeer peer, Thing thing, long epoch)
    {
        if (HostDefCatalogBuilder.TryBuildIncrementalForThing(peer, thing, epoch, out var payload) && payload != null)
        {
            RimStreamSession.TrySendToPeer(peer.PeerId, PacketType.DefCatalogSync, DefCatalogCodec.Encode(payload), dropIfFull: false);
        }
    }

    private static void SendIncrementalCatalogForThing(IReadOnlyList<AuthenticatedPeer> peers, Thing thing, long epoch)
    {
        for (int i = 0; i < peers.Count; i++)
        {
            if (!peers[i].Compatibility.IsExactMatch)
                SendIncrementalCatalogForThing(peers[i], thing, epoch);
        }
    }

    private static void SendIncrementalCatalogForGrid(IReadOnlyList<AuthenticatedPeer> peers, IReadOnlyList<GridDeltaEntry> changes, long epoch)
    {
        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Compatibility.IsExactMatch) continue;
            if (HostDefCatalogBuilder.TryBuildIncrementalForGridChanges(peer, changes, epoch, out var payload) && payload != null)
            {
                RimStreamSession.TrySendToPeer(peer.PeerId, PacketType.DefCatalogSync, DefCatalogCodec.Encode(payload), dropIfFull: false);
            }
        }
    }

    private static void Broadcast(IReadOnlyList<AuthenticatedPeer> peers, PacketType type, byte[] payload, bool dropIfFull)
    {
        BroadcastCount(peers, type, payload, dropIfFull);
    }

    private static int BroadcastCount(IReadOnlyList<AuthenticatedPeer> peers, PacketType type, byte[] payload, bool dropIfFull)
    {
        int sent = 0;
        for (int i = 0; i < peers.Count; i++)
        {
            int peerId = peers[i].PeerId;
            if (RimStreamSession.TrySendToPeer(peerId, type, payload, dropIfFull))
            {
                sent++;
            }
            else if (!dropIfFull)
            {
                RimStreamSession.HostServer?.DisconnectPeer(peerId);
            }
        }
        return sent;
    }

    private static Map? FindMapById(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingById(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);
}
