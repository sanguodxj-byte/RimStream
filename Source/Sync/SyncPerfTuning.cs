using System.Diagnostics;

namespace RimCoop.Sync;

/// <summary>
/// T7-09: Load severity tier computed solely from host runtime telemetry.
/// Never modifies player TimeSpeed.
/// </summary>
public enum SyncLoadTier : byte
{
    Idle = 0,
    Normal = 1,
    Elevated = 2,
    Heavy = 3
}

/// <summary>
/// T7-09: Runtime telemetry snapshot fed into <see cref="LoadAdaptiveBudgetController"/>.
/// Nullable / NaN / negative fields denote missing metrics and trigger safe fixed-budget fallback.
/// </summary>
public readonly record struct LoadTelemetrySample(
    long NowMs,
    int PawnCount,
    double MainThreadSyncMs,
    double ActualTps,
    double TargetTps,
    long OldestBacklogAgeMs,
    long MaxHealthyPeerQueuedBytes,
    int SlowPeerCount,
    int TotalPeerCount,
    bool HasMetrics)
{
    public static LoadTelemetrySample Missing(long nowMs, int pawnCount) =>
        new(nowMs, pawnCount, double.NaN, double.NaN, double.NaN, -1L, -1L, 0, 0, HasMetrics: false);
}

/// <summary>
/// T7-09: Slewed, hysteresis-stabilized sync budget output.
/// Always preserves hard minimum floors and max-wait ceilings for reliable updates,
/// targeted repairs, and integrity verification.
/// </summary>
public readonly record struct SyncBudgetSnapshot(
    SyncLoadTier Tier,
    bool IsFallbackFixedBudget,
    bool SingleSlowPeerOnly,
    long PoseIntervalMs,
    long DistantPoseIntervalMs,
    long MapDrawIntervalMs,
    int DirtyScanMaxEntitiesPerFrame,
    double DirtyScanBudgetMs,
    int RefreshBatchLimit,
    double RefreshBudgetMs,
    int MinReliableRefreshesPerFrame,
    int MinTargetedRepairsPerCycle,
    long MaxReliableWaitMs,
    long MaxRepairWaitMs,
    long MaxVerifyWaitMs);

/// <summary>
/// T7-09: Hysteresis-stabilized load-adaptive sync budget controller.
/// Distinguishes global host load from a single slow peer, limits rate of change (slewing),
/// and guarantees zero starvation of reliable updates, repairs, and background verification.
/// </summary>
public sealed class LoadAdaptiveBudgetController
{
    public const double ElevatedSyncMsEnter = 3.5;
    public const double ElevatedSyncMsExit = 2.0;
    public const double HeavySyncMsEnter = 7.0;
    public const double HeavySyncMsExit = 4.5;
    public const double IdleSyncMsEnter = 1.0;
    public const double IdleSyncMsExit = 1.6;

    public const double ElevatedTpsRatioEnter = 0.85;
    public const double ElevatedTpsRatioExit = 0.92;
    public const double HeavyTpsRatioEnter = 0.65;
    public const double HeavyTpsRatioExit = 0.78;

    public const long ElevatedBacklogMsEnter = 500;
    public const long ElevatedBacklogMsExit = 250;
    public const long HeavyBacklogMsEnter = 1500;
    public const long HeavyBacklogMsExit = 750;

    public const long GlobalQueueBytesEnter = 512 * 1024;
    public const long GlobalQueueBytesExit = 256 * 1024;

    public const long MinTierDwellMs = 600;
    public const long MaxPoseSlewStepMs = 20;
    public const long MaxMapDrawSlewStepMs = 25;
    public const int MaxDirtyEntitySlewStep = 4;

    public const int HardMinReliableRefreshesPerFrame = 8;
    public const int HardMinTargetedRepairsPerCycle = 2;
    public const long HardMaxReliableWaitMs = 250;
    public const long HardMaxRepairWaitMs = 2000;
    public const long HardMaxVerifyWaitMs = 5000;

    private SyncLoadTier _tier = SyncLoadTier.Normal;
    private long _lastTierChangeMs = long.MinValue;
    private long _currentPoseIntervalMs = 33;
    private long _currentMapDrawIntervalMs = 50;
    private int _currentDirtyScanEntities = 12;
    private double _currentDirtyScanBudgetMs = 1.0;
    private int _currentRefreshBatchLimit = 32;

    public SyncLoadTier CurrentTier => _tier;
    public int TierTransitionCount { get; private set; }

    public void Reset()
    {
        _tier = SyncLoadTier.Normal;
        _lastTierChangeMs = long.MinValue;
        _currentPoseIntervalMs = 33;
        _currentMapDrawIntervalMs = 50;
        _currentDirtyScanEntities = 12;
        _currentDirtyScanBudgetMs = 1.0;
        _currentRefreshBatchLimit = 32;
        TierTransitionCount = 0;
    }

    public SyncBudgetSnapshot Evaluate(in LoadTelemetrySample sample)
    {
        long basePoseMs = SyncPerfTuning.ComputeAdaptivePoseIntervalMs(sample.PawnCount);

        if (!sample.HasMetrics ||
            double.IsNaN(sample.MainThreadSyncMs) ||
            double.IsInfinity(sample.MainThreadSyncMs) ||
            sample.MainThreadSyncMs < 0.0)
        {
            return new SyncBudgetSnapshot(
                Tier: SyncLoadTier.Normal,
                IsFallbackFixedBudget: true,
                SingleSlowPeerOnly: false,
                PoseIntervalMs: basePoseMs,
                DistantPoseIntervalMs: Math.Max(basePoseMs * 2, 100),
                MapDrawIntervalMs: 50,
                DirtyScanMaxEntitiesPerFrame: 12,
                DirtyScanBudgetMs: 1.0,
                RefreshBatchLimit: 32,
                RefreshBudgetMs: SyncPerfTuning.RefreshBudgetMs,
                MinReliableRefreshesPerFrame: HardMinReliableRefreshesPerFrame,
                MinTargetedRepairsPerCycle: HardMinTargetedRepairsPerCycle,
                MaxReliableWaitMs: HardMaxReliableWaitMs,
                MaxRepairWaitMs: HardMaxRepairWaitMs,
                MaxVerifyWaitMs: HardMaxVerifyWaitMs);
        }

        bool singleSlowPeerOnly = sample.TotalPeerCount > 1 &&
                                  sample.SlowPeerCount > 0 &&
                                  sample.SlowPeerCount < sample.TotalPeerCount &&
                                  sample.MaxHealthyPeerQueuedBytes < GlobalQueueBytesEnter;

        bool hasTps = !double.IsNaN(sample.ActualTps) &&
                      !double.IsNaN(sample.TargetTps) &&
                      sample.TargetTps > 0.0;
        double tpsRatio = hasTps ? sample.ActualTps / sample.TargetTps : 1.0;

        bool globalQueueHeavy = !singleSlowPeerOnly && sample.MaxHealthyPeerQueuedBytes >= GlobalQueueBytesEnter * 2;
        bool globalQueueElevated = !singleSlowPeerOnly && sample.MaxHealthyPeerQueuedBytes >= GlobalQueueBytesEnter;
        bool globalQueueClear = sample.MaxHealthyPeerQueuedBytes < 0 || sample.MaxHealthyPeerQueuedBytes <= GlobalQueueBytesExit;

        bool enterHeavy = sample.MainThreadSyncMs >= HeavySyncMsEnter ||
                          (hasTps && tpsRatio <= HeavyTpsRatioEnter) ||
                          sample.OldestBacklogAgeMs >= HeavyBacklogMsEnter ||
                          globalQueueHeavy;

        bool exitHeavy = sample.MainThreadSyncMs <= HeavySyncMsExit &&
                         (!hasTps || tpsRatio >= HeavyTpsRatioExit) &&
                         (sample.OldestBacklogAgeMs < 0 || sample.OldestBacklogAgeMs <= HeavyBacklogMsExit) &&
                         globalQueueClear;

        bool enterElevated = sample.MainThreadSyncMs >= ElevatedSyncMsEnter ||
                             (hasTps && tpsRatio <= ElevatedTpsRatioEnter) ||
                             sample.OldestBacklogAgeMs >= ElevatedBacklogMsEnter ||
                             globalQueueElevated;

        bool exitElevated = sample.MainThreadSyncMs <= ElevatedSyncMsExit &&
                            (!hasTps || tpsRatio >= ElevatedTpsRatioExit) &&
                            (sample.OldestBacklogAgeMs < 0 || sample.OldestBacklogAgeMs <= ElevatedBacklogMsExit) &&
                            globalQueueClear;

        bool enterIdle = sample.MainThreadSyncMs <= IdleSyncMsEnter &&
                         (!hasTps || tpsRatio >= 0.98) &&
                         sample.OldestBacklogAgeMs >= 0 && sample.OldestBacklogAgeMs <= 50 &&
                         globalQueueClear &&
                         !singleSlowPeerOnly;

        bool exitIdle = sample.MainThreadSyncMs >= IdleSyncMsExit ||
                        (hasTps && tpsRatio < 0.95) ||
                        sample.OldestBacklogAgeMs > 150 ||
                        globalQueueElevated;

        SyncLoadTier desired = _tier;
        switch (_tier)
        {
            case SyncLoadTier.Idle:
                if (enterHeavy) desired = SyncLoadTier.Heavy;
                else if (enterElevated) desired = SyncLoadTier.Elevated;
                else if (exitIdle) desired = SyncLoadTier.Normal;
                break;
            case SyncLoadTier.Normal:
                if (enterHeavy) desired = SyncLoadTier.Heavy;
                else if (enterElevated) desired = SyncLoadTier.Elevated;
                else if (enterIdle) desired = SyncLoadTier.Idle;
                break;
            case SyncLoadTier.Elevated:
                if (enterHeavy) desired = SyncLoadTier.Heavy;
                else if (exitElevated) desired = SyncLoadTier.Normal;
                break;
            case SyncLoadTier.Heavy:
                if (exitHeavy) desired = enterElevated ? SyncLoadTier.Elevated : SyncLoadTier.Normal;
                break;
        }

        bool dwellElapsed = _lastTierChangeMs == long.MinValue || sample.NowMs - _lastTierChangeMs >= MinTierDwellMs;
        if (desired != _tier && dwellElapsed)
        {
            _tier = desired;
            _lastTierChangeMs = sample.NowMs;
            TierTransitionCount++;
        }

        (long targetPose, long targetDistantPose, long targetMapDraw, int targetDirty, double targetDirtyMs, int targetRefresh) = _tier switch
        {
            SyncLoadTier.Idle => (basePoseMs, Math.Max(basePoseMs * 2, 100), 50L, 24, 1.8, 48),
            SyncLoadTier.Normal => (basePoseMs, Math.Max(basePoseMs * 3, 150), 50L, 12, 1.0, 32),
            SyncLoadTier.Elevated => (Math.Max(basePoseMs, 66L), Math.Max(basePoseMs * 4, 250), 100L, 8, 0.75, 24),
            _ => (Math.Max(basePoseMs, 125L), Math.Max(basePoseMs * 6, 400), 200L, 4, 0.5, 16)
        };

        _currentPoseIntervalMs = Slew(_currentPoseIntervalMs, targetPose, MaxPoseSlewStepMs);
        _currentMapDrawIntervalMs = Slew(_currentMapDrawIntervalMs, targetMapDraw, MaxMapDrawSlewStepMs);
        _currentDirtyScanEntities = (int)Slew(_currentDirtyScanEntities, targetDirty, MaxDirtyEntitySlewStep);
        _currentDirtyScanBudgetMs = targetDirtyMs;
        _currentRefreshBatchLimit = Math.Max(HardMinReliableRefreshesPerFrame, targetRefresh);

        return new SyncBudgetSnapshot(
            Tier: _tier,
            IsFallbackFixedBudget: false,
            SingleSlowPeerOnly: singleSlowPeerOnly,
            PoseIntervalMs: Math.Max(33L, _currentPoseIntervalMs),
            DistantPoseIntervalMs: Math.Max(_currentPoseIntervalMs, targetDistantPose),
            MapDrawIntervalMs: Math.Max(50L, _currentMapDrawIntervalMs),
            DirtyScanMaxEntitiesPerFrame: Math.Max(4, _currentDirtyScanEntities),
            DirtyScanBudgetMs: Math.Max(0.5, _currentDirtyScanBudgetMs),
            RefreshBatchLimit: Math.Max(HardMinReliableRefreshesPerFrame, _currentRefreshBatchLimit),
            RefreshBudgetMs: _tier == SyncLoadTier.Heavy ? 1.0 : SyncPerfTuning.RefreshBudgetMs,
            MinReliableRefreshesPerFrame: HardMinReliableRefreshesPerFrame,
            MinTargetedRepairsPerCycle: HardMinTargetedRepairsPerCycle,
            MaxReliableWaitMs: HardMaxReliableWaitMs,
            MaxRepairWaitMs: HardMaxRepairWaitMs,
            MaxVerifyWaitMs: HardMaxVerifyWaitMs);
    }

    private static long Slew(long current, long target, long maxStep)
    {
        if (current < target) return Math.Min(target, current + maxStep);
        if (current > target) return Math.Max(target, current - maxStep);
        return current;
    }
}

/// <summary>
/// T7-11: Per-peer viewport state derived from CoopPresenceManager.PeerPresenceEntry.
/// </summary>
public readonly record struct PeerViewportSample(
    int PeerId,
    int MapId,
    float CameraX,
    float CameraZ,
    int SelectedThingId,
    long LastSeenMs,
    float HalfExtentCells = PeerViewportScheduler.DefaultHalfExtentCells);

/// <summary>
/// T7-11: Per-peer presentation scheduling metrics for replaceable visual/pose payloads.
/// Never applies to entity lifecycle (spawn/despawn), health, jobs, references, or reliable state.
/// </summary>
public readonly record struct PeerViewportMetrics(
    int PeerId,
    long FullRatePosesSent,
    long DistantPosesSent,
    long DistantPosesDeferred,
    long EstimatedBytesSaved,
    long BaselineRefreshesTriggered,
    long StaleFallbacks);

/// <summary>
/// T7-11: Viewport-prioritized scheduler for replaceable presentation data (PawnPoseEntry / MapDrawStream).
/// Full-rate for selected, combat/drafted/downed, and in-viewport entities.
/// Reduced cadence for off-screen distant replaceable poses.
/// Conservative full-rate fallback when viewport sample is missing or stale.
/// Immediate baseline refresh on map switch, camera jump, distant selection, or congestion clear.
/// </summary>
public sealed class PeerViewportScheduler
{
    public const float DefaultHalfExtentCells = 48f;
    public const float CameraJumpThresholdCells = 24f;
    public const long DefaultPresenceTtlMs = 5000;
    public const int EstimatedBytesPerPoseEntry = 36;

    private sealed class PeerTrack
    {
        public int LastMapId = int.MinValue;
        public float LastCameraX = float.NaN;
        public float LastCameraZ = float.NaN;
        public int LastSelectedThingId = -1;
        public bool WasCongested;
        public bool BaselineRefreshPending;
        public readonly Dictionary<int, long> LastDistantPoseSentMs = new();
        public readonly Dictionary<(int MapId, int PawnId), PawnPoseEntry> DeferredPoses = new();
        public long FullRatePosesSent;
        public long DistantPosesSent;
        public long DistantPosesDeferred;
        public long EstimatedBytesSaved;
        public long BaselineRefreshesTriggered;
        public long StaleFallbacks;
    }

    private readonly Dictionary<int, PeerTrack> _tracks = new();

    public double LastFilterOverheadMs { get; private set; }

    public void Reset()
    {
        _tracks.Clear();
        LastFilterOverheadMs = 0.0;
    }

    public void RemovePeer(int peerId) => _tracks.Remove(peerId);

    public void RemovePawn(int mapId, int pawnId)
    {
        if (_tracks.Count == 0) return;
        var key = (mapId, pawnId);
        foreach (var track in _tracks.Values)
        {
            track.DeferredPoses.Remove(key);
            track.LastDistantPoseSentMs.Remove(pawnId);
        }
    }

    public void PruneDisconnectedPeers(HashSet<int> activePeerIds)
    {
        if (_tracks.Count == 0) return;
        List<int>? stale = null;
        foreach (int peerId in _tracks.Keys)
        {
            if (!activePeerIds.Contains(peerId))
                (stale ??= new List<int>()).Add(peerId);
        }
        if (stale != null)
        {
            for (int i = 0; i < stale.Count; i++)
                _tracks.Remove(stale[i]);
        }
    }

    public void RecordCongestionState(int peerId, bool isCongested)
    {
        var track = GetOrCreate(peerId);
        if (track.WasCongested && !isCongested)
        {
            track.BaselineRefreshPending = true;
            track.BaselineRefreshesTriggered++;
        }
        track.WasCongested = isCongested;
    }

    public bool ConsumeBaselineRefresh(int peerId)
    {
        if (!_tracks.TryGetValue(peerId, out var track) || !track.BaselineRefreshPending)
            return false;
        track.BaselineRefreshPending = false;
        return true;
    }

    public bool UpdateViewportAndDetectJump(in PeerViewportSample sample, long nowMs, long ttlMs = DefaultPresenceTtlMs)
    {
        var track = GetOrCreate(sample.PeerId);
        bool fresh = sample.LastSeenMs > 0 && nowMs - sample.LastSeenMs <= ttlMs &&
                     !float.IsNaN(sample.CameraX) && !float.IsInfinity(sample.CameraX) &&
                     !float.IsNaN(sample.CameraZ) && !float.IsInfinity(sample.CameraZ);
        if (!fresh)
        {
            track.StaleFallbacks++;
            return false;
        }

        bool mapSwitched = track.LastMapId != int.MinValue && track.LastMapId != sample.MapId;
        bool cameraJumped = !float.IsNaN(track.LastCameraX) &&
                            (MathF.Abs(sample.CameraX - track.LastCameraX) >= CameraJumpThresholdCells ||
                             MathF.Abs(sample.CameraZ - track.LastCameraZ) >= CameraJumpThresholdCells);
        bool selectionChanged = sample.SelectedThingId > 0 && sample.SelectedThingId != track.LastSelectedThingId;

        track.LastMapId = sample.MapId;
        track.LastCameraX = sample.CameraX;
        track.LastCameraZ = sample.CameraZ;
        track.LastSelectedThingId = sample.SelectedThingId;

        if (mapSwitched || cameraJumped || selectionChanged)
        {
            track.BaselineRefreshPending = true;
            track.BaselineRefreshesTriggered++;
            track.LastDistantPoseSentMs.Clear();
        }
        return true;
    }

    public void FilterPosesForPeer(
        int peerId,
        int mapId,
        IReadOnlyList<PawnPoseEntry> changedPoses,
        in PeerViewportSample? viewportSample,
        IReadOnlySet<int>? combatPawnIds,
        long nowMs,
        long distantCadenceMs,
        List<PawnPoseEntry> dest,
        out List<int>? deferredPawnIds,
        long ttlMs = DefaultPresenceTtlMs)
    {
        long t0 = Stopwatch.GetTimestamp();
        dest.Clear();
        deferredPawnIds = null;
        var track = GetOrCreate(peerId);

        if (viewportSample is not { } sample || !UpdateViewportAndDetectJump(sample, nowMs, ttlMs))
        {
            // Missing or stale viewport sample -> conservative full-rate fallback!
            for (int i = 0; i < changedPoses.Count; i++)
            {
                dest.Add(changedPoses[i]);
                track.DeferredPoses.Remove((mapId, changedPoses[i].ThingId));
            }
            if (track.DeferredPoses.Count > 0)
            {
                List<(int MapId, int PawnId)>? flushed = null;
                foreach (var kv in track.DeferredPoses)
                {
                    if (kv.Key.MapId != mapId) continue;
                    dest.Add(kv.Value);
                    (flushed ??= new List<(int, int)>()).Add(kv.Key);
                }
                if (flushed != null)
                {
                    for (int f = 0; f < flushed.Count; f++)
                        track.DeferredPoses.Remove(flushed[f]);
                }
            }
            track.FullRatePosesSent += dest.Count;
            LastFilterOverheadMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return;
        }

        bool forceBaseline = sample.MapId == mapId && ConsumeBaselineRefresh(peerId);
        float halfExt = Math.Max(16f, sample.HalfExtentCells);

        for (int i = 0; i < changedPoses.Count; i++)
        {
            var p = changedPoses[i];
            bool isPriority = forceBaseline ||
                              p.ThingId == sample.SelectedThingId ||
                              (p.Flags & (PawnPoseFlags.Drafted | PawnPoseFlags.Downed | PawnPoseFlags.Dead)) != 0 ||
                              (combatPawnIds != null && combatPawnIds.Contains(p.ThingId)) ||
                              (sample.MapId == mapId &&
                               MathF.Abs(p.DrawX - sample.CameraX) <= halfExt &&
                               MathF.Abs(p.DrawZ - sample.CameraZ) <= halfExt);

            if (isPriority)
            {
                dest.Add(p);
                track.FullRatePosesSent++;
                track.LastDistantPoseSentMs[p.ThingId] = nowMs;
                track.DeferredPoses.Remove((mapId, p.ThingId));
            }
            else if (!track.LastDistantPoseSentMs.TryGetValue(p.ThingId, out long lastSent) ||
                     nowMs - lastSent >= Math.Max(66L, distantCadenceMs))
            {
                dest.Add(p);
                track.DistantPosesSent++;
                track.LastDistantPoseSentMs[p.ThingId] = nowMs;
                track.DeferredPoses.Remove((mapId, p.ThingId));
            }
            else
            {
                track.DistantPosesDeferred++;
                track.EstimatedBytesSaved += EstimatedBytesPerPoseEntry;
                track.DeferredPoses[(mapId, p.ThingId)] = p;
                (deferredPawnIds ??= new List<int>(8)).Add(p.ThingId);
            }
        }
        LastFilterOverheadMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>
    /// Appends previously deferred distant poses on <paramref name="mapId"/> that are now due
    /// (distant cadence elapsed, baseline pending, or became priority/in-viewport/combat).
    /// </summary>
    public void CollectDueDeferredPoses(
        int peerId,
        int mapId,
        in PeerViewportSample? viewportSample,
        IReadOnlySet<int>? combatPawnIds,
        long nowMs,
        long distantCadenceMs,
        List<PawnPoseEntry> dest,
        long ttlMs = DefaultPresenceTtlMs)
    {
        if (!_tracks.TryGetValue(peerId, out var track) || track.DeferredPoses.Count == 0)
            return;

        bool hasFresh = viewportSample is { } sample &&
                        sample.LastSeenMs > 0 && nowMs - sample.LastSeenMs <= ttlMs &&
                        !float.IsNaN(sample.CameraX) && !float.IsInfinity(sample.CameraX) &&
                        !float.IsNaN(sample.CameraZ) && !float.IsInfinity(sample.CameraZ);

        bool forceBaseline = hasFresh && viewportSample!.Value.MapId == mapId && ConsumeBaselineRefresh(peerId);
        float halfExt = hasFresh ? Math.Max(16f, viewportSample!.Value.HalfExtentCells) : DefaultHalfExtentCells;
        long cadence = Math.Max(66L, distantCadenceMs);

        List<(int MapId, int PawnId)>? flushed = null;
        foreach (var kv in track.DeferredPoses)
        {
            if (kv.Key.MapId != mapId) continue;
            var p = kv.Value;
            bool isPriority = !hasFresh || forceBaseline ||
                              p.ThingId == viewportSample!.Value.SelectedThingId ||
                              (p.Flags & (PawnPoseFlags.Drafted | PawnPoseFlags.Downed | PawnPoseFlags.Dead)) != 0 ||
                              (combatPawnIds != null && combatPawnIds.Contains(p.ThingId)) ||
                              (viewportSample.Value.MapId == mapId &&
                               MathF.Abs(p.DrawX - viewportSample.Value.CameraX) <= halfExt &&
                               MathF.Abs(p.DrawZ - viewportSample.Value.CameraZ) <= halfExt);
            bool due = isPriority ||
                       !track.LastDistantPoseSentMs.TryGetValue(p.ThingId, out long lastSent) ||
                       nowMs - lastSent >= cadence;
            if (!due) continue;

            dest.Add(p);
            track.LastDistantPoseSentMs[p.ThingId] = nowMs;
            if (isPriority) track.FullRatePosesSent++;
            else track.DistantPosesSent++;
            (flushed ??= new List<(int, int)>()).Add(kv.Key);
        }

        if (flushed != null)
        {
            for (int i = 0; i < flushed.Count; i++)
                track.DeferredPoses.Remove(flushed[i]);
        }
    }

    public PeerViewportMetrics GetMetrics(int peerId)
    {
        if (!_tracks.TryGetValue(peerId, out var t))
            return new PeerViewportMetrics(peerId, 0, 0, 0, 0, 0, 0);
        return new PeerViewportMetrics(
            peerId,
            t.FullRatePosesSent,
            t.DistantPosesSent,
            t.DistantPosesDeferred,
            t.EstimatedBytesSaved,
            t.BaselineRefreshesTriggered,
            t.StaleFallbacks);
    }

    private PeerTrack GetOrCreate(int peerId)
    {
        if (!_tracks.TryGetValue(peerId, out var track))
        {
            track = new PeerTrack();
            _tracks[peerId] = track;
        }
        return track;
    }
}

/// <summary>
/// Item 18: Pure C# bandwidth and performance tuning helpers for large late-game colonies
/// (adaptive pawn pose publish cadence and FNV-1a XML deduplication hashing).
/// </summary>
public static class SyncPerfTuning
{
    internal const double RefreshBudgetMs = 1.5;
    internal const double ComponentBudgetMs = 1;
    internal const int ComponentBatchLimit = 12;
    public const long SubstateCoalesceMs = 150;
    public const long WorldPawnsSubstateCoalesceMs = 8000;
    public const long HeavyCasketDirtyScanCooldownMs = 6000;

    public static long ComputeAdaptivePoseIntervalMs(int pawnCount)
    {
        if (pawnCount <= 25) return 33;
        if (pawnCount <= 60) return 50;
        if (pawnCount <= 120) return 80;
        return 125;
    }

    public static ulong ComputeFnv1a64(string text)
    {
        ulong hash = 14695981039346656037UL;
        if (string.IsNullOrEmpty(text)) return hash;
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
