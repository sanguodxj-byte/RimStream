using System.Diagnostics;
using System.Text;
using RimCoop.Core;
using RimCoop.Net;
using Verse;

namespace RimCoop.Sync;

public enum ReplayResumeWireKind : byte
{
    ResumeOffer = 1,
    ResumeAcceptedBegin = 2,
    ResumeFrame = 3,
    ResumeVerifyRequest = 4,
    ResumeVerifyReport = 5,
    ResumeCompleted = 6,
    ResumeRejectedFallback = 7,
    StateSeqWatermark = 8,
    ResumeRequestFullSnapshot = 9,
    ResumeVerifyReportChunk = 10,
    ResumeCoalescedFrame = 11
}

public enum ReplayFallbackReason : byte
{
    None = 0,
    NotApproved = 1,
    ServerOrEpochMismatch = 2,
    WorldRevisionMismatch = 3,
    ResumeWindowExpired = 4,
    MapTopologyChangedOrMultiMap = 5,
    PendingOperationsAtDisconnect = 6,
    HistoryGapOrBaselineInvalid = 7,
    TransportSendFailed = 8,
    PostCatchupIntegrityMismatch = 9
}

public enum ReplaySendFailureKind : byte
{
    None = 0,
    QueueFullBackpressure = 1,
    PeerDisconnected = 2,
    SendBudgetTimeout = 3,
    SendRejected = 4
}

public readonly record struct ReplayQueueSnapshot(
    int HighPriorityDepth,
    int NormalDepth,
    long QueuedBytes,
    bool IsConnected,
    bool CanEnqueueReliable,
    bool Known)
{
    public static ReplayQueueSnapshot UnknownConnected => new(0, 0, 0, true, true, false);
}

public readonly record struct ReplayJournalFrame(
    long StateSeq,
    long TimestampMs,
    int MapId,
    PacketType InnerType,
    byte[] RawPayload);

public readonly record struct CoalescedReplayPlanItem(
    ReplayJournalFrame Frame,
    long CoveredFromSeq,
    long CoveredThroughSeq,
    bool IsCoalesced,
    int SupersededCount);

public sealed record ReplayDiagnosticsSnapshot(
    long HistoryGapCount,
    long HistoryEvictedByCount,
    long HistoryEvictedByBytes,
    long HistoryEvictedByAge,
    long HistoryResetOversizeFrameCount,
    long SendQueueBackpressureCount,
    long SendRejectedCount,
    long SendDisconnectedCount,
    long SendTimeoutCount,
    int LastObservedHighPriorityDepth,
    int LastObservedNormalDepth,
    long LastObservedQueuedBytes,
    ReplaySendFailureKind LastSendFailureKind,
    long VerificationFailedCount,
    long CoalescedFramesSavedCount,
    long CoalescedBatchesSentCount,
    double LastResumeDurationMs,
    double MaxResumeDurationMs,
    long LastResumeTransferredBytes,
    long TotalResumeTransferredBytes,
    ReplayFallbackReason LastFallbackReason);

public sealed record ClientResumeTicket(
    Guid ServerId,
    long HostEpoch,
    long WorldRevision,
    Guid SnapshotId,
    int SingleMapId,
    int MapTopologyGeneration,
    long LastContiguousStateSeq,
    bool HadPendingOperations,
    long DisconnectedAtMs);

/// <summary>
/// T2-03 / T6-07: Short-disconnect historical state-frame delta replay service.
/// Retains time- and byte-bounded raw (pre-LZ4) reliable state frames on Host, re-encodes missing frames
/// cleanly through the new TCP connection's fresh StatefulFrameCodec dictionary on same-room reconnect,
/// verifies world/map/sequence/no-pending-tx invariants, pumps frames under per-peer frame/byte budgets
/// with queue-full cursor retention and round-robin fairness, coalesces only provably self-contained
/// contiguous same-object refreshes with explicit covered sequence ranges, and requires a 0-mismatch
/// T2-01 post-catchup integrity digest check before re-enabling client control.
/// </summary>
public sealed class ShortDisconnectReplayService
{
    public const long MaxRetentionWindowMs = 30_000;
    public const int MaxRetainedFrames = 8_192;
    public const int MaxRetainedBytes = 32 * 1024 * 1024;
    public const int MaxCatchupRepairEntities = 64;
    public const int MaxCatchupRepairPayloadBytes = 4 * 1024 * 1024;
    public const long ResumeOfferGraceTimeoutMs = 1_500;

    public const int DefaultFramesPerPumpPerPeer = 32;
    public const int DefaultBytesPerPumpPerPeer = 256 * 1024;
    public const long DefaultMaxCatchupDurationMs = 15_000;

    private enum CatchupPhase : byte
    {
        SendingInitialBegin = 0,
        SendingInitialFrames = 1,
        SendingInitialVerifyRequest = 2,
        AwaitingVerifyReport = 3,
        SendingTailBeforeRepair = 4,
        SendingTailBeforeComplete = 5,
        SendingCompleted = 6,
        SendingRepairFrames = 7
    }

    private sealed class CatchupSession
    {
        public int PeerId;
        public int MapId;
        public long FromSeq;
        public long TargetSeq;
        public long LastSentSeq;
        public long StartedAtMs;
        public long StartedStamp;
        public long LastProgressMs;
        public long SentBytes;
        public bool RepairAttempted;
        public byte PermissionsByte;
        public CatchupPhase Phase;
        public List<CoalescedReplayPlanItem> Plan = new();
        public int PlanIndex;
        public bool AllowCoalescing = true;
        public Func<Map, IReadOnlyList<EntityIntegrityDiff>, (bool Sent, int ExtraBytes)>? PendingRepairCallback;
        public Map? PendingRepairMap;
        public List<EntityIntegrityDiff>? PendingRepairDiffs;
    }

    private readonly Queue<ReplayJournalFrame> _journal = new();
    private readonly Dictionary<int, long> _awaitingOfferPeersSinceMs = new();
    private readonly Dictionary<int, CatchupSession> _catchingUpPeers = new();
    private readonly List<int> _roundRobinOrder = new();
    private int _roundRobinCursor;
    private readonly SectorIntegrityReconciler.DigestReportReassembler _digestReassembler = new();
    private readonly Dictionary<int, Guid> _hostPeerResumeKeys = new();
    private readonly HashSet<Guid> _interruptedTradeResumeKeys = new();
    private readonly Dictionary<ReplayFallbackReason, long> _fallbackReasonCounts = new();

    private Guid _boundServerId;
    private long _boundHostEpoch;
    private long _boundWorldRevision;
    private int _boundSingleMapId = -1;
    private int _mapTopologyGen = 1;
    private long _journalBaseSeq;
    private long _currentStateSeq;
    private long _bufferedBytes;
    private bool _hasEverHadReadyPeer;
    private long _hostResumeWindowUntilMs;

    // Client-side tracking
    private Guid _clientServerId;
    private long _clientHostEpoch;
    private long _clientWorldRevision;
    private Guid _clientSnapshotId;
    private int _clientSingleMapId = -1;
    private int _clientMapTopologyGen = 1;
    private long _clientLastContiguousSeq;
    private ClientResumeTicket? _pendingResumeTicket;
    private bool _clientCatchupInProgress;
    private bool _clientCatchupHasGap;

    public static ShortDisconnectReplayService Shared { get; } = new();

    public long CurrentHostStateSeq => _currentStateSeq;
    public long OldestAvailableStateSeq => _journal.Count > 0 ? _journal.Peek().StateSeq : _currentStateSeq + 1;
    public long JournalBaseStateSeq => _journalBaseSeq;
    public long BufferedJournalBytes => _bufferedBytes;
    public int BufferedJournalFrames => _journal.Count;
    public long PeakBufferedBytes { get; private set; }
    public int PeakBufferedFrames { get; private set; }
    public int ActiveCatchupPeerCount => _catchingUpPeers.Count;

    public long ClientLastContiguousStateSeq => _clientLastContiguousSeq;
    public long ClientWorldRevision => _clientWorldRevision;
    public bool HasResumableClientTicket => _pendingResumeTicket != null;
    public bool IsClientCatchingUp => _clientCatchupInProgress;
    public bool ClientCatchupHasGap => _clientCatchupHasGap;

    // Telemetry
    private long _lastSuppressedVerifyLogMs;

    public long ResumeOffersEvaluated { get; private set; }
    public long ResumeSucceededCount { get; private set; }
    public long ResumeFallbackCount { get; private set; }
    public long CatchupInPlaceRepairsSent { get; private set; }
    public long PostCatchupSoftDriftAcceptedCount { get; private set; }
    public ReplayFallbackReason LastFallbackReason { get; private set; }
    public long LastResumeTransferredBytes { get; private set; }
    public long TotalResumeTransferredBytes { get; private set; }
    public double LastResumeDurationMs { get; private set; }
    public double MaxResumeDurationMs { get; private set; }

    // T6-07a: Distinct diagnostic counters (never conflate queue backpressure/disconnect with history capacity)
    public long HistoryGapCount { get; private set; }
    public long HistoryEvictedByCount { get; private set; }
    public long HistoryEvictedByBytes { get; private set; }
    public long HistoryEvictedByAge { get; private set; }
    public long HistoryResetOversizeFrameCount { get; private set; }
    public long SendQueueBackpressureCount { get; private set; }
    public long SendRejectedCount { get; private set; }
    public long SendDisconnectedCount { get; private set; }
    public long SendTimeoutCount { get; private set; }
    public int LastObservedHighPriorityDepth { get; private set; }
    public int LastObservedNormalDepth { get; private set; }
    public long LastObservedQueuedBytes { get; private set; }
    public ReplaySendFailureKind LastSendFailureKind { get; private set; }
    public long VerificationFailedCount { get; private set; }
    public long CoalescedFramesSavedCount { get; private set; }
    public long CoalescedBatchesSentCount { get; private set; }

    public bool EnableSafeCoalescing { get; set; } = true;

    public ReplayDiagnosticsSnapshot GetDiagnosticsSnapshot() => new(
        HistoryGapCount,
        HistoryEvictedByCount,
        HistoryEvictedByBytes,
        HistoryEvictedByAge,
        HistoryResetOversizeFrameCount,
        SendQueueBackpressureCount,
        SendRejectedCount,
        SendDisconnectedCount,
        SendTimeoutCount,
        LastObservedHighPriorityDepth,
        LastObservedNormalDepth,
        LastObservedQueuedBytes,
        LastSendFailureKind,
        VerificationFailedCount,
        CoalescedFramesSavedCount,
        CoalescedBatchesSentCount,
        LastResumeDurationMs,
        MaxResumeDurationMs,
        LastResumeTransferredBytes,
        TotalResumeTransferredBytes,
        LastFallbackReason);

    public long GetFallbackReasonCount(ReplayFallbackReason reason) =>
        _fallbackReasonCounts.TryGetValue(reason, out long count) ? count : 0;

    public string FormatDiagnosticsSummary() =>
        $"ReplayDiag[histGap={HistoryGapCount}, evictCnt={HistoryEvictedByCount}, evictBytes={HistoryEvictedByBytes}, evictAge={HistoryEvictedByAge}, oversize={HistoryResetOversizeFrameCount}; " +
        $"sendBackpressure={SendQueueBackpressureCount}, sendReject={SendRejectedCount}, sendDisc={SendDisconnectedCount}, sendTimeout={SendTimeoutCount}, " +
        $"qHi={LastObservedHighPriorityDepth}, qNorm={LastObservedNormalDepth}, qBytes={LastObservedQueuedBytes}, lastSendFail={LastSendFailureKind}; " +
        $"verifyFail={VerificationFailedCount}, coalescedSaved={CoalescedFramesSavedCount}, coalescedBatches={CoalescedBatchesSentCount}; " +
        $"lastDurMs={LastResumeDurationMs:F1}, maxDurMs={MaxResumeDurationMs:F1}, lastBytes={LastResumeTransferredBytes}, fallback={LastFallbackReason}]";

    public void ResetAll()
    {
        _journal.Clear();
        _awaitingOfferPeersSinceMs.Clear();
        _catchingUpPeers.Clear();
        _roundRobinOrder.Clear();
        _roundRobinCursor = 0;
        _digestReassembler.ResetAll();
        _hostPeerResumeKeys.Clear();
        _interruptedTradeResumeKeys.Clear();
        _fallbackReasonCounts.Clear();
        _boundServerId = Guid.Empty;
        _boundHostEpoch = 0;
        _boundWorldRevision = 0;
        _boundSingleMapId = -1;
        _mapTopologyGen = 1;
        _journalBaseSeq = 0;
        _currentStateSeq = 0;
        _bufferedBytes = 0;
        _hasEverHadReadyPeer = false;
        _hostResumeWindowUntilMs = 0;
        PeakBufferedBytes = 0;
        PeakBufferedFrames = 0;

        ClearClientState();
        ResumeOffersEvaluated = 0;
        ResumeSucceededCount = 0;
        ResumeFallbackCount = 0;
        CatchupInPlaceRepairsSent = 0;
        PostCatchupSoftDriftAcceptedCount = 0;
        LastFallbackReason = ReplayFallbackReason.None;
        LastResumeTransferredBytes = 0;
        TotalResumeTransferredBytes = 0;
        LastResumeDurationMs = 0;
        MaxResumeDurationMs = 0;

        HistoryGapCount = 0;
        HistoryEvictedByCount = 0;
        HistoryEvictedByBytes = 0;
        HistoryEvictedByAge = 0;
        HistoryResetOversizeFrameCount = 0;
        SendQueueBackpressureCount = 0;
        SendRejectedCount = 0;
        SendDisconnectedCount = 0;
        SendTimeoutCount = 0;
        LastObservedHighPriorityDepth = 0;
        LastObservedNormalDepth = 0;
        LastObservedQueuedBytes = 0;
        LastSendFailureKind = ReplaySendFailureKind.None;
        VerificationFailedCount = 0;
        CoalescedFramesSavedCount = 0;
        CoalescedBatchesSentCount = 0;
        EnableSafeCoalescing = true;
        LastPendingOpsUnackedCommands = false;
        LastPendingOpsActiveTrade = false;
        LastPendingOpsInterruptedUnresolvedTrade = false;
        LastVerificationFailureDetail = string.Empty;
    }

    public void ClearClientState()
    {
        _clientServerId = Guid.Empty;
        _clientHostEpoch = 0;
        _clientWorldRevision = 0;
        _clientSnapshotId = Guid.Empty;
        _clientSingleMapId = -1;
        _clientMapTopologyGen = 1;
        _clientLastContiguousSeq = 0;
        _pendingResumeTicket = null;
        _clientCatchupInProgress = false;
        _clientCatchupHasGap = false;
    }

    // ==================== Host Journal Management ====================

    public void BindHostWorld(Guid serverId, long hostEpoch, long worldRevision, int singleMapId)
    {
        if (_boundServerId == serverId &&
            _boundHostEpoch == hostEpoch &&
            _boundWorldRevision == worldRevision &&
            _boundSingleMapId == singleMapId)
        {
            return;
        }

        bool mapChanged = _boundSingleMapId != -1 && _boundSingleMapId != singleMapId;
        _boundServerId = serverId;
        _boundHostEpoch = hostEpoch;
        _boundWorldRevision = worldRevision;
        _boundSingleMapId = singleMapId;
        if (mapChanged)
            _mapTopologyGen++;

        _journal.Clear();
        _digestReassembler.ResetAll();
        _bufferedBytes = 0;
        _journalBaseSeq = _currentStateSeq;
    }

    public void NotifyHostMapTopologyChanged(int newSingleMapIdOrNegativeIfMulti)
    {
        _mapTopologyGen++;
        _boundSingleMapId = newSingleMapIdOrNegativeIfMulti;
        _journal.Clear();
        _digestReassembler.ResetAll();
        _bufferedBytes = 0;
        _journalBaseSeq = _currentStateSeq;
    }

    public static bool IsReplayableStatePacket(PacketType type) =>
        type is PacketType.ThingSpawnScribe
            or PacketType.ThingDespawn
            or PacketType.ThingRefreshScribe
            or PacketType.GridDelta
            or PacketType.DesignationDelta
            or PacketType.MapSubstateScribe
            or PacketType.MapSubstateChunk
            or PacketType.ColonyStateAction
            or PacketType.WorldEventSync
            or PacketType.PawnInspectSync;

    /// <summary>
    /// T6-07c: All structural, transactional, world-event, grid, designation, substate, and inspect packets
    /// act as strict order boundaries that cannot be merged across.
    /// </summary>
    public static bool IsOrderBoundaryPacket(PacketType type) =>
        type != PacketType.ThingRefreshScribe;

    public long AppendHostStateFrame(PacketType type, int mapId, ReadOnlySpan<byte> rawPayload, long nowMs)
    {
        if (!IsReplayableStatePacket(type))
            return _currentStateSeq;

        PruneExpiredFrames(nowMs);
        long seq = ++_currentStateSeq;

        // If a single frame exceeds half the entire journal cap, invalidate prior contiguous history cleanly
        if (rawPayload.Length > MaxRetainedBytes / 2)
        {
            _journal.Clear();
            _bufferedBytes = 0;
            _journalBaseSeq = seq;
            HistoryResetOversizeFrameCount++;
            return seq;
        }

        byte[] copy = rawPayload.ToArray();
        while (_journal.Count >= MaxRetainedFrames || (_journal.Count > 0 && _bufferedBytes + copy.Length > MaxRetainedBytes))
        {
            bool evictedForCount = _journal.Count >= MaxRetainedFrames;
            var evicted = _journal.Dequeue();
            _bufferedBytes -= evicted.RawPayload.Length;
            if (evictedForCount)
                HistoryEvictedByCount++;
            else
                HistoryEvictedByBytes++;
        }

        _journal.Enqueue(new ReplayJournalFrame(seq, nowMs, mapId, type, copy));
        _bufferedBytes += copy.Length;
        if (_bufferedBytes > PeakBufferedBytes) PeakBufferedBytes = _bufferedBytes;
        if (_journal.Count > PeakBufferedFrames) PeakBufferedFrames = _journal.Count;
        return seq;
    }

    public void PruneExpiredFrames(long nowMs)
    {
        while (_journal.Count > 0 && nowMs - _journal.Peek().TimestampMs > MaxRetentionWindowMs)
        {
            var evicted = _journal.Dequeue();
            _bufferedBytes -= evicted.RawPayload.Length;
            HistoryEvictedByAge++;
        }
    }

    public byte[] EncodeHostWatermark()
    {
        using var ms = new MemoryStream(40);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.StateSeqWatermark);
        w.Write(_boundHostEpoch);
        w.Write(_boundWorldRevision);
        w.Write(_boundSingleMapId);
        w.Write(_mapTopologyGen);
        w.Write(_currentStateSeq);
        return ms.ToArray();
    }

    // ==================== Client Baseline & Disconnect Ticket ====================

    public void RecordClientBaselineFromSnapshot(
        Guid serverId,
        long hostEpoch,
        long worldRevision,
        Guid snapshotId,
        int singleMapId,
        int mapTopologyGen,
        long baselineStateSeq)
    {
        _clientServerId = serverId;
        _clientHostEpoch = hostEpoch;
        _clientWorldRevision = worldRevision;
        _clientSnapshotId = snapshotId;
        _clientSingleMapId = singleMapId;
        _clientMapTopologyGen = mapTopologyGen;
        _clientLastContiguousSeq = baselineStateSeq;
        _pendingResumeTicket = null;
        _clientCatchupInProgress = false;
        _clientCatchupHasGap = false;
    }

    public void CaptureClientDisconnectTicket(bool isMirrorGameLive, int activeMapCount, int singleMapId, bool hadPendingOperations, long nowMs)
    {
        if (!isMirrorGameLive || _clientHostEpoch <= 0 || _clientServerId == Guid.Empty)
        {
            _pendingResumeTicket = null;
            return;
        }

        int effectiveMapId = activeMapCount == 1 ? singleMapId : -1;
        _pendingResumeTicket = new ClientResumeTicket(
            _clientServerId,
            _clientHostEpoch,
            _clientWorldRevision,
            _clientSnapshotId,
            effectiveMapId,
            _clientMapTopologyGen,
            _clientLastContiguousSeq,
            hadPendingOperations,
            nowMs);
    }

    public bool TryBuildClientResumeOffer(WelcomePayload welcome, long nowMs, out byte[] offerWire)
    {
        offerWire = Array.Empty<byte>();
        if (_pendingResumeTicket is not { } ticket)
            return false;

        long disconnectedMs = Math.Max(0, nowMs - ticket.DisconnectedAtMs);
        using var ms = new MemoryStream(80);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeOffer);
        w.Write(ticket.ServerId.ToByteArray());
        w.Write(ticket.HostEpoch);
        w.Write(ticket.WorldRevision);
        w.Write(ticket.SnapshotId.ToByteArray());
        w.Write(ticket.SingleMapId);
        w.Write(ticket.MapTopologyGeneration);
        w.Write(ticket.LastContiguousStateSeq);
        w.Write(ticket.HadPendingOperations);
        w.Write(disconnectedMs);
        offerWire = ms.ToArray();
        _clientCatchupInProgress = welcome.ServerId == ticket.ServerId && welcome.HostEpoch == ticket.HostEpoch;
        return true;
    }

    // ==================== Host Offer Evaluation & Replay Execution ====================

    public bool HasActiveResumeWindow(long nowMs) =>
        _hasEverHadReadyPeer && nowMs <= _hostResumeWindowUntilMs;

    public bool IsPeerAwaitingOrCatchingUp(int peerId) =>
        _awaitingOfferPeersSinceMs.ContainsKey(peerId) || _catchingUpPeers.ContainsKey(peerId);

    public void NotifyHostPeerAuthenticated(int peerId, Guid resumeKey)
    {
        if (resumeKey != Guid.Empty)
            _hostPeerResumeKeys[peerId] = resumeKey;
    }

    public void NotifyHostPeerReady(int peerId)
    {
        _hasEverHadReadyPeer = true;
        if (_hostPeerResumeKeys.TryGetValue(peerId, out var rk))
            _interruptedTradeResumeKeys.Remove(rk);
    }

    public void NotifyHostPeerDisconnecting(int peerId, bool wasReady, bool hadActivePeerTrade, long nowMs)
    {
        if (wasReady)
        {
            _hasEverHadReadyPeer = true;
            _hostResumeWindowUntilMs = nowMs + MaxRetentionWindowMs;
        }
        if (hadActivePeerTrade && _hostPeerResumeKeys.TryGetValue(peerId, out var rk) && rk != Guid.Empty)
        {
            _interruptedTradeResumeKeys.Add(rk);
        }
        _hostPeerResumeKeys.Remove(peerId);
        RemovePeer(peerId);
    }

    public static byte[] EncodeRequestFullSnapshot(long hostEpoch)
    {
        using var ms = new MemoryStream(12);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeRequestFullSnapshot);
        w.Write(hostEpoch);
        return ms.ToArray();
    }

    public void RegisterAwaitingResumeOfferPeer(int peerId, long nowMs) =>
        _awaitingOfferPeersSinceMs[peerId] = nowMs;

    public void RemovePeer(int peerId)
    {
        _awaitingOfferPeersSinceMs.Remove(peerId);
        if (_catchingUpPeers.Remove(peerId))
            _roundRobinOrder.Remove(peerId);
        _digestReassembler.ResetPeer(peerId);
    }

    public List<int>? CollectExpiredAwaitingOfferPeers(long nowMs)
    {
        if (_awaitingOfferPeersSinceMs.Count == 0) return null;
        List<int>? expired = null;
        foreach (var (peerId, sinceMs) in _awaitingOfferPeersSinceMs)
        {
            if (nowMs - sinceMs >= ResumeOfferGraceTimeoutMs)
                (expired ??= new()).Add(peerId);
        }
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
                _awaitingOfferPeersSinceMs.Remove(expired[i]);
        }
        return expired;
    }

    public List<int>? CollectExpiredDigestChunkPeers(long nowMs, long timeoutMs = SectorIntegrityReconciler.DigestChunkTimeoutMs)
    {
        var expired = _digestReassembler.CollectExpiredPeers(nowMs, timeoutMs);
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
                RemovePeer(expired[i]);
        }
        return expired;
    }

    internal bool TryGetCatchingUpPeerState(
        int peerId,
        out (int MapId, long TargetSeq, long LastSentSeq, long StartedAtMs, long SentBytes, bool RepairAttempted) state)
    {
        if (_catchingUpPeers.TryGetValue(peerId, out var session))
        {
            state = (session.MapId, session.TargetSeq, session.LastSentSeq, session.StartedStamp, session.SentBytes, session.RepairAttempted);
            return true;
        }
        state = default;
        return false;
    }

    internal string LastVerificationFailureDetail { get; private set; } = string.Empty;
    internal bool LastPendingOpsUnackedCommands { get; private set; }
    internal bool LastPendingOpsActiveTrade { get; private set; }
    internal bool LastPendingOpsInterruptedUnresolvedTrade { get; private set; }

    private void TrackCatchupSession(CatchupSession session)
    {
        if (!_catchingUpPeers.ContainsKey(session.PeerId))
            _roundRobinOrder.Add(session.PeerId);
        _catchingUpPeers[session.PeerId] = session;
    }

    private void RemoveCatchupSession(int peerId)
    {
        if (_catchingUpPeers.Remove(peerId))
            _roundRobinOrder.Remove(peerId);
    }

    public bool HandlePacketOnHost(
        AuthenticatedPeer peer,
        ReadOnlySpan<byte> payload,
        long nowMs,
        bool isPeerApproved,
        bool hasActivePeerTradeOnHost,
        int hostActiveMapCount,
        Map? hostSingleMap,
        byte currentPermissionsByte,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int> promotePeerReady,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot,
        Func<Map, IReadOnlyList<EntityIntegrityDiff>, (bool Sent, int ExtraBytes)>? trySendOnePassCatchupRepair = null,
        Action<Map, IReadOnlyList<EntityIntegrityDiff>>? onPostPass2NonStructuralDrift = null,
        Func<int, ReplayQueueSnapshot>? queueProbe = null,
        Func<int, bool>? isPeerConnected = null,
        int maxFramesPerPump = DefaultFramesPerPumpPerPeer,
        int maxBytesPerPump = DefaultBytesPerPumpPerPeer,
        long maxCatchupDurationMs = DefaultMaxCatchupDurationMs)
    {
        if (payload.Length < 1) return false;
        var kind = (ReplayResumeWireKind)payload[0];

        if (kind == ReplayResumeWireKind.ResumeRequestFullSnapshot)
        {
            if (_awaitingOfferPeersSinceMs.Remove(peer.PeerId))
            {
                if (!isPeerApproved)
                    return RejectWithoutSnapshotFallback(peer.PeerId, ReplayFallbackReason.NotApproved, sendToPeer);
                fallbackToFullSnapshot(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid);
            }
            return false;
        }

        if (kind == ReplayResumeWireKind.ResumeOffer)
        {
            _awaitingOfferPeersSinceMs.Remove(peer.PeerId);
            ResumeOffersEvaluated++;
            PruneExpiredFrames(nowMs);
            bool hadInterruptedTrade = peer.ResumeKey != Guid.Empty && _interruptedTradeResumeKeys.Remove(peer.ResumeKey);

            if (!isPeerApproved)
                return RejectWithoutSnapshotFallback(peer.PeerId, ReplayFallbackReason.NotApproved, sendToPeer);

            if (!TryDecodeOffer(payload, out var offer))
            {
                HistoryGapCount++;
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
            }

            if (offer.ServerId != _boundServerId || offer.HostEpoch != _boundHostEpoch)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.ServerOrEpochMismatch, sendToPeer, fallbackToFullSnapshot);

            if (offer.WorldRevision != _boundWorldRevision)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.WorldRevisionMismatch, sendToPeer, fallbackToFullSnapshot);

            if (offer.DisconnectedMs > MaxRetentionWindowMs)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.ResumeWindowExpired, sendToPeer, fallbackToFullSnapshot);

            if (hostActiveMapCount != 1 || hostSingleMap == null || hostSingleMap.Disposed ||
                offer.SingleMapId < 0 || offer.SingleMapId != hostSingleMap.uniqueID ||
                offer.MapTopologyGen != _mapTopologyGen)
            {
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.MapTopologyChangedOrMultiMap, sendToPeer, fallbackToFullSnapshot);
            }

            LastPendingOpsUnackedCommands = offer.HadPendingOperations;
            LastPendingOpsActiveTrade = hasActivePeerTradeOnHost;
            LastPendingOpsInterruptedUnresolvedTrade = hadInterruptedTrade;
            if (offer.HadPendingOperations || hasActivePeerTradeOnHost || hadInterruptedTrade)
            {
                LastVerificationFailureDetail =
                    $"PendingOperationsAtDisconnect: clientPendingOps={offer.HadPendingOperations}, hostActiveTrade={hasActivePeerTradeOnHost}, hostInterruptedTrade={hadInterruptedTrade}";
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PendingOperationsAtDisconnect, sendToPeer, fallbackToFullSnapshot);
            }

            if (!TryBuildContiguousPlan(offer.LastSeq, _currentStateSeq, EnableSafeCoalescing, out var plan))
            {
                HistoryGapCount++;
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
            }

            var session = new CatchupSession
            {
                PeerId = peer.PeerId,
                MapId = hostSingleMap.uniqueID,
                FromSeq = offer.LastSeq + 1,
                TargetSeq = _currentStateSeq,
                LastSentSeq = offer.LastSeq,
                StartedAtMs = nowMs,
                StartedStamp = Stopwatch.GetTimestamp(),
                LastProgressMs = nowMs,
                SentBytes = 0,
                RepairAttempted = false,
                PermissionsByte = currentPermissionsByte,
                Phase = CatchupPhase.SendingInitialBegin,
                Plan = plan,
                PlanIndex = 0,
                AllowCoalescing = EnableSafeCoalescing
            };
            TrackCatchupSession(session);

            return PumpSingleSession(
                session,
                nowMs,
                sendToPeer,
                promotePeerReady,
                fallbackToFullSnapshot,
                queueProbe,
                isPeerConnected,
                maxFramesPerPump,
                maxBytesPerPump,
                maxCatchupDurationMs);
        }

        if (kind == ReplayResumeWireKind.ResumeVerifyReport)
        {
            if (!SectorIntegrityReconciler.TryDecodeDigestReport(payload[1..], out var report) || report == null)
            {
                VerificationFailedCount++;
                LastVerificationFailureDetail =
                    $"Invalid report payload: epoch={_boundHostEpoch}, rev={_boundWorldRevision}";
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
            }

            if (_catchingUpPeers.TryGetValue(peer.PeerId, out var reportSession))
                reportSession.LastProgressMs = nowMs;

            return EvaluateCompletedVerifyReportOnHost(
                peer,
                report,
                hostSingleMap,
                currentPermissionsByte,
                nowMs,
                sendToPeer,
                promotePeerReady,
                fallbackToFullSnapshot,
                trySendOnePassCatchupRepair,
                onPostPass2NonStructuralDrift,
                queueProbe,
                isPeerConnected,
                maxFramesPerPump,
                maxBytesPerPump,
                maxCatchupDurationMs);
        }

        if (kind == ReplayResumeWireKind.ResumeVerifyReportChunk)
        {
            if (!SectorIntegrityReconciler.TryDecodeDigestReportChunk(payload[1..], out var chunk) || chunk == null)
            {
                _digestReassembler.ResetPeer(peer.PeerId);
                VerificationFailedCount++;
                LastVerificationFailureDetail = $"Invalid digest chunk payload for peer {peer.PeerId}";
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
            }

            var status = _digestReassembler.AddChunk(
                peer.PeerId,
                chunk,
                payload.Length,
                nowMs,
                out var completedReport,
                out string asmReason);

            if (status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.Pending ||
                status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.DuplicateIgnored)
            {
                if (status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.Pending &&
                    _catchingUpPeers.TryGetValue(peer.PeerId, out var chunkSession))
                {
                    chunkSession.LastProgressMs = nowMs;
                }
                return true;
            }

            if (status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.Rejected || completedReport == null)
            {
                VerificationFailedCount++;
                LastVerificationFailureDetail = $"Digest chunk assembly failed: {asmReason}";
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
            }

            if (_catchingUpPeers.TryGetValue(peer.PeerId, out var completedChunkSession))
                completedChunkSession.LastProgressMs = nowMs;

            return EvaluateCompletedVerifyReportOnHost(
                peer,
                completedReport,
                hostSingleMap,
                currentPermissionsByte,
                nowMs,
                sendToPeer,
                promotePeerReady,
                fallbackToFullSnapshot,
                trySendOnePassCatchupRepair,
                onPostPass2NonStructuralDrift,
                queueProbe,
                isPeerConnected,
                maxFramesPerPump,
                maxBytesPerPump,
                maxCatchupDurationMs);
        }

        return false;
    }

    /// <summary>
    /// T6-07b: Advances pending catch-up sessions in round-robin order under per-peer frame and byte budgets.
    /// When a peer's send queue is temporarily full, its exact cursor is retained and retried on later pumps.
    /// </summary>
    public int PumpCatchups(
        long nowMs,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int> promotePeerReady,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot,
        Func<int, ReplayQueueSnapshot>? queueProbe = null,
        Func<int, bool>? isPeerConnected = null,
        int maxFramesPerPeer = DefaultFramesPerPumpPerPeer,
        int maxBytesPerPeer = DefaultBytesPerPumpPerPeer,
        long maxCatchupDurationMs = DefaultMaxCatchupDurationMs)
    {
        if (_roundRobinOrder.Count == 0)
            return 0;

        int total = _roundRobinOrder.Count;
        int start = _roundRobinCursor % total;
        var snapshot = new List<int>(total);
        for (int i = 0; i < total; i++)
            snapshot.Add(_roundRobinOrder[(start + i) % total]);

        _roundRobinCursor = (start + 1) % total;

        int pumped = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            int peerId = snapshot[i];
            if (!_catchingUpPeers.TryGetValue(peerId, out var session))
                continue;
            if (session.Phase == CatchupPhase.AwaitingVerifyReport)
                continue;

            pumped++;
            PumpSingleSession(
                session,
                nowMs,
                sendToPeer,
                promotePeerReady,
                fallbackToFullSnapshot,
                queueProbe,
                isPeerConnected,
                maxFramesPerPeer,
                maxBytesPerPeer,
                maxCatchupDurationMs);
        }
        return pumped;
    }

    private void RecordQueueSnapshot(ReplayQueueSnapshot q)
    {
        if (!q.Known) return;
        LastObservedHighPriorityDepth = q.HighPriorityDepth;
        LastObservedNormalDepth = q.NormalDepth;
        LastObservedQueuedBytes = q.QueuedBytes;
    }

    private bool PumpSingleSession(
        CatchupSession session,
        long nowMs,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int> promotePeerReady,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot,
        Func<int, ReplayQueueSnapshot>? queueProbe,
        Func<int, bool>? isPeerConnected,
        int maxFramesPerPump,
        int maxBytesPerPump,
        long maxCatchupDurationMs)
    {
        int peerId = session.PeerId;
        if (isPeerConnected != null && !isPeerConnected(peerId))
        {
            SendDisconnectedCount++;
            LastSendFailureKind = ReplaySendFailureKind.PeerDisconnected;
            RemoveCatchupSession(peerId);
            _digestReassembler.ResetPeer(peerId);
            return false;
        }

        bool postVerifyCompleting = session.Phase is CatchupPhase.SendingTailBeforeComplete or CatchupPhase.SendingCompleted;
        long stalledElapsedMs = nowMs - Math.Max(session.StartedAtMs, session.LastProgressMs);
        long hardWallCeilingMs = Math.Max(maxCatchupDurationMs * 2, MaxRetentionWindowMs);
        if (stalledElapsedMs >= maxCatchupDurationMs ||
            (!postVerifyCompleting && nowMs - session.StartedAtMs >= hardWallCeilingMs))
        {
            SendTimeoutCount++;
            LastSendFailureKind = ReplaySendFailureKind.SendBudgetTimeout;
            return RejectAndFallback(peerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
        }

        int frameBudget = Math.Max(1, maxFramesPerPump);
        int byteBudget = Math.Max(1, maxBytesPerPump);
        int framesSent = 0;
        int bytesSent = 0;

        bool TryEnqueueWithBackpressure(byte[] wire, bool isCoalesced, int supersededCount, long throughSeq)
        {
            if (queueProbe != null)
            {
                var q = queueProbe(peerId);
                RecordQueueSnapshot(q);
                if (!q.IsConnected)
                {
                    SendDisconnectedCount++;
                    LastSendFailureKind = ReplaySendFailureKind.PeerDisconnected;
                    RemoveCatchupSession(peerId);
                    _digestReassembler.ResetPeer(peerId);
                    return false;
                }
                if (!q.CanEnqueueReliable)
                {
                    SendQueueBackpressureCount++;
                    LastSendFailureKind = ReplaySendFailureKind.QueueFullBackpressure;
                    return false;
                }
            }

            bool ok = sendToPeer(peerId, PacketType.ReplayResumeSync, wire);
            if (!ok)
            {
                if (isPeerConnected != null && !isPeerConnected(peerId))
                {
                    SendDisconnectedCount++;
                    LastSendFailureKind = ReplaySendFailureKind.PeerDisconnected;
                    RemoveCatchupSession(peerId);
                    _digestReassembler.ResetPeer(peerId);
                    return false;
                }
                // Treat enqueue failure on a live peer as queue-full backpressure when queue probe says full or unknown;
                // only classify as SendRejected if queueProbe explicitly confirmed capacity was available.
                if (queueProbe != null)
                {
                    var after = queueProbe(peerId);
                    RecordQueueSnapshot(after);
                    if (!after.IsConnected)
                    {
                        SendDisconnectedCount++;
                        LastSendFailureKind = ReplaySendFailureKind.PeerDisconnected;
                        RemoveCatchupSession(peerId);
                        _digestReassembler.ResetPeer(peerId);
                        return false;
                    }
                    if (!after.CanEnqueueReliable)
                    {
                        SendQueueBackpressureCount++;
                        LastSendFailureKind = ReplaySendFailureKind.QueueFullBackpressure;
                        return false;
                    }
                    SendRejectedCount++;
                    LastSendFailureKind = ReplaySendFailureKind.SendRejected;
                    return false;
                }
                SendQueueBackpressureCount++;
                LastSendFailureKind = ReplaySendFailureKind.QueueFullBackpressure;
                return false;
            }

            session.SentBytes += wire.Length;
            session.LastProgressMs = nowMs;
            bytesSent += wire.Length;
            framesSent++;
            if (isCoalesced)
            {
                CoalescedBatchesSentCount++;
                CoalescedFramesSavedCount += supersededCount;
            }
            if (throughSeq > session.LastSentSeq)
                session.LastSentSeq = throughSeq;
            return true;
        }

        while (session.Phase != CatchupPhase.AwaitingVerifyReport)
        {
            if (session.Phase == CatchupPhase.SendingInitialBegin)
            {
                byte[] beginWire = EncodeBegin(
                    _boundHostEpoch,
                    _boundWorldRevision,
                    session.MapId,
                    session.FromSeq,
                    session.TargetSeq,
                    session.Plan.Count);
                if (!TryEnqueueWithBackpressure(beginWire, false, 0, session.LastSentSeq))
                {
                    if (!_catchingUpPeers.ContainsKey(peerId))
                        return false;
                    if (LastSendFailureKind == ReplaySendFailureKind.SendRejected)
                        return RejectAndFallback(peerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                    return true; // cursor preserved for next pump
                }
                session.Phase = CatchupPhase.SendingInitialFrames;
                continue;
            }

            if (session.Phase is CatchupPhase.SendingInitialFrames
                or CatchupPhase.SendingRepairFrames
                or CatchupPhase.SendingTailBeforeRepair
                or CatchupPhase.SendingTailBeforeComplete)
            {
                while (session.PlanIndex < session.Plan.Count)
                {
                    if (framesSent >= frameBudget || (bytesSent > 0 && bytesSent >= byteBudget))
                        return true; // budget reached; preserve cursor cleanly for next fair pump

                    var item = session.Plan[session.PlanIndex];
                    byte[] wire = item.IsCoalesced
                        ? EncodeCoalescedFrame(item)
                        : EncodeFrame(item.Frame);

                    if (bytesSent > 0 && bytesSent + wire.Length > byteBudget)
                        return true; // preserve cursor before exceeding byte budget

                    if (!TryEnqueueWithBackpressure(wire, item.IsCoalesced, item.SupersededCount, item.CoveredThroughSeq))
                    {
                        if (!_catchingUpPeers.ContainsKey(peerId))
                            return false;
                        if (LastSendFailureKind == ReplaySendFailureKind.SendRejected)
                            return RejectAndFallback(peerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                        return true; // queue full; cursor preserved at PlanIndex
                    }

                    session.PlanIndex++;
                }

                if (session.Phase is CatchupPhase.SendingInitialFrames or CatchupPhase.SendingRepairFrames)
                {
                    session.Phase = CatchupPhase.SendingInitialVerifyRequest;
                    continue;
                }

                if (session.Phase == CatchupPhase.SendingTailBeforeRepair)
                {
                    long preRepairSeq = session.LastSentSeq;
                    bool repairSent = false;
                    int repairBytes = 0;
                    if (session.PendingRepairCallback != null &&
                        session.PendingRepairMap != null &&
                        session.PendingRepairDiffs is { Count: > 0 })
                    {
                        (repairSent, repairBytes) = session.PendingRepairCallback(session.PendingRepairMap, session.PendingRepairDiffs);
                    }
                    session.PendingRepairCallback = null;
                    session.PendingRepairMap = null;
                    session.PendingRepairDiffs = null;

                    if (repairSent)
                        CatchupInPlaceRepairsSent++;
                    session.SentBytes += repairBytes;

                    long nextTargetSeq = _currentStateSeq;
                    if (nextTargetSeq < preRepairSeq)
                    {
                        HistoryGapCount++;
                        return RejectAndFallback(peerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                    }

                    session.TargetSeq = nextTargetSeq;
                    session.RepairAttempted = true;

                    if (nextTargetSeq > preRepairSeq)
                    {
                        if (!TryBuildContiguousPlan(preRepairSeq, nextTargetSeq, allowCoalescing: false, out var repairTailPlan))
                        {
                            HistoryGapCount++;
                            return RejectAndFallback(peerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                        }
                        session.Plan = repairTailPlan;
                        session.PlanIndex = 0;
                        session.Phase = CatchupPhase.SendingRepairFrames;
                        continue;
                    }

                    session.LastSentSeq = nextTargetSeq;
                    session.Phase = CatchupPhase.SendingInitialVerifyRequest;
                    continue;
                }

                if (session.Phase == CatchupPhase.SendingTailBeforeComplete)
                {
                    // Check if even more frames were appended while draining the tail
                    if (_currentStateSeq > session.LastSentSeq)
                    {
                        if (!TryBuildContiguousPlan(session.LastSentSeq, _currentStateSeq, session.AllowCoalescing, out var extraPlan))
                        {
                            HistoryGapCount++;
                            return RejectAndFallback(peerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                        }
                        session.Plan = extraPlan;
                        session.PlanIndex = 0;
                        continue;
                    }
                    session.Phase = CatchupPhase.SendingCompleted;
                    continue;
                }
            }

            if (session.Phase == CatchupPhase.SendingInitialVerifyRequest)
            {
                byte[] verifyWire = EncodeVerifyRequest(_boundHostEpoch, session.MapId, session.TargetSeq, isRepairReverify: session.RepairAttempted);
                if (!TryEnqueueWithBackpressure(verifyWire, false, 0, session.LastSentSeq))
                {
                    if (!_catchingUpPeers.ContainsKey(peerId))
                        return false;
                    if (LastSendFailureKind == ReplaySendFailureKind.SendRejected)
                        return RejectAndFallback(peerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                    return true; // cursor preserved
                }
                session.Phase = CatchupPhase.AwaitingVerifyReport;
                return true;
            }

            if (session.Phase == CatchupPhase.SendingCompleted)
            {
                byte[] doneWire = EncodeCompleted(_boundHostEpoch, session.LastSentSeq, session.PermissionsByte);
                if (!TryEnqueueWithBackpressure(doneWire, false, 0, session.LastSentSeq))
                {
                    if (!_catchingUpPeers.ContainsKey(peerId))
                        return false;
                    if (LastSendFailureKind == ReplaySendFailureKind.SendRejected)
                        return RejectAndFallback(peerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                    return true; // cursor preserved
                }

                RemoveCatchupSession(peerId);
                LastVerificationFailureDetail = string.Empty;
                LastResumeTransferredBytes = session.SentBytes;
                TotalResumeTransferredBytes += session.SentBytes;
                double durMs = Stopwatch.GetElapsedTime(session.StartedStamp).TotalMilliseconds;
                LastResumeDurationMs = durMs;
                if (durMs > MaxResumeDurationMs) MaxResumeDurationMs = durMs;
                LastFallbackReason = ReplayFallbackReason.None;
                LastSendFailureKind = ReplaySendFailureKind.None;
                ResumeSucceededCount++;
                promotePeerReady(peerId);
                return true;
            }
        }

        return true;
    }

    private bool EvaluateCompletedVerifyReportOnHost(
        AuthenticatedPeer peer,
        SectorDigestReport report,
        Map? hostSingleMap,
        byte currentPermissionsByte,
        long nowMs,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int> promotePeerReady,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot,
        Func<Map, IReadOnlyList<EntityIntegrityDiff>, (bool Sent, int ExtraBytes)>? trySendOnePassCatchupRepair,
        Action<Map, IReadOnlyList<EntityIntegrityDiff>>? onPostPass2NonStructuralDrift,
        Func<int, ReplayQueueSnapshot>? queueProbe,
        Func<int, bool>? isPeerConnected,
        int maxFramesPerPump,
        int maxBytesPerPump,
        long maxCatchupDurationMs)
    {
        if (!_catchingUpPeers.TryGetValue(peer.PeerId, out var session))
        {
            LastVerificationFailureDetail = $"No active catch-up session for peer {peer.PeerId}";
            return false;
        }

        // Ignore late reports belonging to an earlier verification round or unexpected pass-2 flags before repair.
        if ((session.RepairAttempted && !report.IsReverify) ||
            (!session.RepairAttempted && report.IsReverify))
        {
            LastVerificationFailureDetail =
                $"Stale/mismatched verify report ignored for peer {peer.PeerId} (reportSeq={report.AppliedStateSeq}, isReverify={report.IsReverify}, targetSeq={session.TargetSeq}, repairAttempted={session.RepairAttempted})";
            return false;
        }

        // If the client responds to the *current* verification round with a sequence strictly behind TargetSeq,
        // the client hit a replay gap or failed to apply a frame. Do not deadlock in AwaitingVerifyReport:
        // fall back cleanly to a full snapshot.
        if (report.AppliedStateSeq < session.TargetSeq)
        {
            VerificationFailedCount++;
            LastVerificationFailureDetail =
                $"Client verify report behind target for peer {peer.PeerId} (reportSeq={report.AppliedStateSeq}, isReverify={report.IsReverify}, targetSeq={session.TargetSeq}, repairAttempted={session.RepairAttempted})";
            Log.Warning($"[RimCoop.Mirror] Replay catch-up gap detected for peer {peer.PeerId}: {LastVerificationFailureDetail}; falling back to full snapshot.");
            return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
        }

        if (hostSingleMap == null || hostSingleMap.Disposed || hostSingleMap.uniqueID != session.MapId)
        {
            VerificationFailedCount++;
            LastVerificationFailureDetail =
                $"Invalid map/context: host={hostSingleMap?.uniqueID}, pending={session.MapId}, epoch={_boundHostEpoch}, rev={_boundWorldRevision}";
            return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
        }

        var eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
            hostSingleMap,
            report,
            _boundHostEpoch,
            _boundWorldRevision,
            peer.PeerId,
            expectedSectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
            expectedAppliedStateSeq: session.TargetSeq);

        if (eval.Status is DigestReportEvaluationStatus.InvalidReport or DigestReportEvaluationStatus.IncomparableContext)
        {
            VerificationFailedCount++;
            LastVerificationFailureDetail = $"Uncomparable/invalid replay report: {eval.Reason}";
            return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
        }

        var diffs = eval.Diffs;
        if (eval.Status == DigestReportEvaluationStatus.ValidWithDiffs || diffs.Count > 0)
        {
            List<EntityIntegrityDiff>? suppressedDiffs = null;
            List<EntityIntegrityDiff>? activeDiffs = null;
            for (int i = 0; i < diffs.Count; i++)
            {
                var d = diffs[i];
                if (TargetedIntegrityRepairer.Shared.IsSuppressedNonStructuralDrift(
                        peer.PeerId, session.MapId, d.ThingId, d.Flags, nowMs, d.HostThing))
                {
                    (suppressedDiffs ??= new List<EntityIntegrityDiff>()).Add(d);
                }
                else
                {
                    (activeDiffs ??= new List<EntityIntegrityDiff>(diffs.Count)).Add(d);
                }
            }

            if (suppressedDiffs is { Count: > 0 } && (nowMs - _lastSuppressedVerifyLogMs >= 5_000 || _lastSuppressedVerifyLogMs == 0))
            {
                _lastSuppressedVerifyLogMs = nowMs;
                string ignoredSummary = string.Join(
                    ", ",
                    suppressedDiffs.Take(8).Select(d => $"{d.ThingId}:{d.Flags}(comps={TargetedIntegrityRepairer.DescribeNonCoreComps(d.HostThing)})"));
                Log.Message($"[RimCoop.Mirror] Replay verify ignored {suppressedDiffs.Count} suppressed non-structural drift entity(ies) for peer {peer.PeerId}: {ignoredSummary}");
            }

            if (activeDiffs is { Count: > 0 })
            {
                diffs = activeDiffs;
                bool hasMidVerifyHostTail = _currentStateSeq > session.LastSentSeq;
                List<EntityIntegrityDiff>? repairableDiffs = null;
                if (!session.RepairAttempted)
                {
                    for (int i = 0; i < diffs.Count; i++)
                    {
                        var d = diffs[i];
                        if (TargetedIntegrityRepairer.IsThrottleableInPlaceDrift(d.HostThing, d.Flags) &&
                            d.HostThing is { Spawned: true })
                        {
                            (repairableDiffs ??= new List<EntityIntegrityDiff>(diffs.Count)).Add(d);
                        }
                    }
                }

                bool allDiffsDirectlyRepairable =
                    repairableDiffs != null &&
                    repairableDiffs.Count == diffs.Count &&
                    repairableDiffs.Count <= MaxCatchupRepairEntities;

                if (!session.RepairAttempted &&
                    (hasMidVerifyHostTail || (allDiffsDirectlyRepairable && trySendOnePassCatchupRepair != null)))
                {
                    if (!TryBuildContiguousPlan(session.LastSentSeq, _currentStateSeq, session.AllowCoalescing, out var tailPlan))
                    {
                        HistoryGapCount++;
                        return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                    }

                    session.Plan = tailPlan;
                    session.PlanIndex = 0;
                    session.PendingRepairCallback = repairableDiffs is { Count: > 0 } && repairableDiffs.Count <= MaxCatchupRepairEntities ? trySendOnePassCatchupRepair : null;
                    session.PendingRepairMap = hostSingleMap;
                    session.PendingRepairDiffs = repairableDiffs;
                    session.Phase = CatchupPhase.SendingTailBeforeRepair;

                    return PumpSingleSession(
                        session,
                        nowMs,
                        sendToPeer,
                        promotePeerReady,
                        fallbackToFullSnapshot,
                        queueProbe,
                        isPeerConnected,
                        maxFramesPerPump,
                        maxBytesPerPump,
                        maxCatchupDurationMs);
                }

                if (session.RepairAttempted &&
                    onPostPass2NonStructuralDrift != null &&
                    diffs.Count <= MaxCatchupRepairEntities &&
                    diffs.All(static d =>
                        TargetedIntegrityRepairer.IsThrottleableInPlaceDrift(d.HostThing, d.Flags) &&
                        d.HostThing is { Spawned: true }))
                {
                    PostCatchupSoftDriftAcceptedCount++;
                    string softSummary = string.Join(
                        ", ",
                        diffs.Take(8).Select(d =>
                            $"{d.ThingId}:{d.Flags}(comps={TargetedIntegrityRepairer.DescribeNonCoreComps(d.HostThing)})"));
                    Log.Message($"[RimCoop.Mirror] Replay pass-2 accepted {diffs.Count} pure non-structural drift entity(ies) for peer {peer.PeerId} and scheduled post-resume refresh: {softSummary}");
                    onPostPass2NonStructuralDrift(hostSingleMap, diffs);
                }
                else
                {
                    VerificationFailedCount++;
                    LastVerificationFailureDetail = "Detected: " + string.Join(
                        ", ",
                        diffs.Take(8).Select(d =>
                            $"{d.ThingId}:{d.Flags}(comps={TargetedIntegrityRepairer.DescribeNonCoreComps(d.HostThing)},fields={SectorIntegrityReconciler.DescribeCompDigestFields(d.HostThing, nonCoreOnly: d.HostThing is Pawn, maxEntries: 6)})"));
                    Log.Warning($"[RimCoop.Mirror] Replay PostCatchupIntegrityMismatch for peer {peer.PeerId}: {LastVerificationFailureDetail}");
                    return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
                }
            }
        }

        // Valid zero-diff match (or accepted post-pass-2 soft drift) — drain any remaining tail frames under budget then send Completed.
        if (!TryBuildContiguousPlan(session.LastSentSeq, _currentStateSeq, session.AllowCoalescing, out var finalPlan))
        {
            HistoryGapCount++;
            return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
        }

        session.PermissionsByte = currentPermissionsByte;
        session.Plan = finalPlan;
        session.PlanIndex = 0;
        session.Phase = finalPlan.Count > 0 ? CatchupPhase.SendingTailBeforeComplete : CatchupPhase.SendingCompleted;

        return PumpSingleSession(
            session,
            nowMs,
            sendToPeer,
            promotePeerReady,
            fallbackToFullSnapshot,
            queueProbe,
            isPeerConnected,
            maxFramesPerPump,
            maxBytesPerPump,
            maxCatchupDurationMs);
    }

    private bool TryBuildContiguousPlan(
        long afterSeq,
        long throughSeq,
        bool allowCoalescing,
        out List<CoalescedReplayPlanItem> plan)
    {
        plan = new List<CoalescedReplayPlanItem>();
        if (throughSeq <= afterSeq)
            return true;

        long minValidLastSeq = _journal.Count > 0 ? _journal.Peek().StateSeq - 1 : _journalBaseSeq;
        if (afterSeq < _journalBaseSeq || afterSeq < minValidLastSeq || afterSeq > _currentStateSeq)
            return false;

        var rawFrames = new List<ReplayJournalFrame>();
        long expectedSeq = afterSeq + 1;
        foreach (var f in _journal)
        {
            if (f.StateSeq <= afterSeq) continue;
            if (f.StateSeq > throughSeq) break;
            if (f.StateSeq != expectedSeq)
                return false;
            rawFrames.Add(f);
            expectedSeq++;
        }

        if (expectedSeq - 1 != throughSeq)
            return false;

        plan = BuildCoalescedReplayPlan(rawFrames, allowCoalescing);
        return true;
    }

    /// <summary>
    /// T6-07c: Coalesces only adjacent, strictly contiguous, provably self-contained ThingRefreshScribe frames
    /// targeting the exact same (MapId, ThingId). Spawns, despawns, container transfers, cross-object references,
    /// transactions, world events, grids, designations, substates, and inspect frames are strict order boundaries.
    /// </summary>
    internal static List<CoalescedReplayPlanItem> BuildCoalescedReplayPlan(
        IReadOnlyList<ReplayJournalFrame> orderedContiguousFrames,
        bool allowCoalescing)
    {
        var result = new List<CoalescedReplayPlanItem>(orderedContiguousFrames.Count);
        int i = 0;
        while (i < orderedContiguousFrames.Count)
        {
            var current = orderedContiguousFrames[i];
            if (!allowCoalescing || !TryGetCoalescableRefreshKey(current, out var key))
            {
                result.Add(new CoalescedReplayPlanItem(current, current.StateSeq, current.StateSeq, false, 0));
                i++;
                continue;
            }

            int j = i + 1;
            while (j < orderedContiguousFrames.Count)
            {
                var next = orderedContiguousFrames[j];
                if (next.StateSeq != orderedContiguousFrames[j - 1].StateSeq + 1)
                    break;
                if (!TryGetCoalescableRefreshKey(next, out var nextKey))
                    break;
                if (nextKey.MapId != key.MapId || nextKey.ThingId != key.ThingId)
                    break;
                j++;
            }

            var last = orderedContiguousFrames[j - 1];
            int count = j - i;
            result.Add(new CoalescedReplayPlanItem(
                last,
                current.StateSeq,
                last.StateSeq,
                IsCoalesced: count > 1,
                SupersededCount: count - 1));
            i = j;
        }
        return result;
    }

    internal static bool TryGetCoalescableRefreshKey(in ReplayJournalFrame frame, out (int MapId, int ThingId) key)
    {
        key = default;
        if (IsOrderBoundaryPacket(frame.InnerType))
            return false;
        if (!SyncWireCodec.TryDecodeThingScribe(frame.RawPayload, out var msg) || msg == null || msg.ThingId <= 0)
            return false;
        if (!IsSelfContainedRefreshXml(msg.XmlPayload, msg.ThingId))
            return false;
        key = (msg.MapId, msg.ThingId);
        return true;
    }

    private static bool IsSelfContainedRefreshXml(string? xml, int thingId)
    {
        if (string.IsNullOrEmpty(xml))
            return false;

        // Container transfer / ownership / nested holding markers act as strict order boundaries.
        string[] forbiddenMarkers =
        {
            "parentHolder",
            "holdingOwner",
            "innerContainer",
            "carriedThing",
            "inventory",
            "equipment",
            "apparel",
            "tmpHeld",
            "linkedTarget",
            "reference"
        };

        for (int i = 0; i < forbiddenMarkers.Length; i++)
        {
            if (xml.IndexOf(forbiddenMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
        }

        // Reject any explicit cross-object reference value (e.g. Thing_123, Pawn_456, Map_1, Faction_2, Bill_3, WorldObject_4).
        string selfIdSuffix = thingId.ToString();
        string[] refPrefixes = { "Thing_", "Pawn_", "Map_", "WorldObject_", "Faction_", "Bill_" };
        for (int i = 0; i < refPrefixes.Length; i++)
        {
            int idx = xml.IndexOf(refPrefixes[i], StringComparison.Ordinal);
            while (idx >= 0)
            {
                int valStart = idx + refPrefixes[i].Length;
                int valEnd = valStart;
                while (valEnd < xml.Length && char.IsDigit(xml[valEnd]))
                    valEnd++;
                if (valEnd > valStart)
                {
                    string num = xml.Substring(valStart, valEnd - valStart);
                    if (!string.Equals(num, selfIdSuffix, StringComparison.Ordinal))
                        return false;
                }
                idx = xml.IndexOf(refPrefixes[i], valEnd, StringComparison.Ordinal);
            }
        }

        return true;
    }

    public bool HandlePacketOnClient(
        long expectedEpoch,
        ReadOnlySpan<byte> payload,
        Action<IncomingPacket> applyReplayedInnerPacket,
        Func<PacketType, byte[], bool> sendToHost,
        Action onResumeCompletedReady,
        Action<ReplayFallbackReason> onResumeRejected) =>
        HandlePacketOnClient(
            expectedEpoch,
            payload,
            pkt =>
            {
                applyReplayedInnerPacket(pkt);
                return true;
            },
            sendToHost,
            onResumeCompletedReady,
            onResumeRejected);

    public bool HandlePacketOnClient(
        long expectedEpoch,
        ReadOnlySpan<byte> payload,
        Func<IncomingPacket, bool> applyReplayedInnerPacket,
        Func<PacketType, byte[], bool> sendToHost,
        Action onResumeCompletedReady,
        Action<ReplayFallbackReason> onResumeRejected)
    {
        if (payload.Length < 1) return false;
        var kind = (ReplayResumeWireKind)payload[0];

        switch (kind)
        {
            case ReplayResumeWireKind.StateSeqWatermark:
            {
                if (payload.Length < 33) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long epoch = r.ReadInt64();
                long rev = r.ReadInt64();
                int mapId = r.ReadInt32();
                int topoGen = r.ReadInt32();
                long seq = r.ReadInt64();
                if (epoch != expectedEpoch) return false;
                bool epochChanged = _clientHostEpoch != epoch;
                bool revChanged = epochChanged || _clientWorldRevision != rev;
                if (epochChanged)
                {
                    MirrorSyncRuntime.ClientApplier.ResetStateSeqWatermarks();
                    TargetedIntegrityRepairer.Shared.ClearClientState();
                    SectorIntegrityReconciler.Shared.ClearClientState();
                }
                _clientHostEpoch = epoch;
                _clientWorldRevision = rev;
                _clientSingleMapId = mapId;
                _clientMapTopologyGen = topoGen;
                if (!_clientCatchupInProgress && (revChanged || seq > _clientLastContiguousSeq))
                    _clientLastContiguousSeq = seq;
                return true;
            }

            case ReplayResumeWireKind.ResumeAcceptedBegin:
            {
                if (payload.Length < 37) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long epoch = r.ReadInt64();
                long rev = r.ReadInt64();
                int mapId = r.ReadInt32();
                long fromSeq = r.ReadInt64();
                _ = r.ReadInt64(); // toSeq
                _ = r.ReadInt32(); // count
                if (epoch != expectedEpoch) return false;
                if (fromSeq > _clientLastContiguousSeq + 1)
                {
                    _clientCatchupHasGap = true;
                    return false;
                }
                _clientCatchupInProgress = true;
                _clientCatchupHasGap = false;
                _clientWorldRevision = rev;
                _clientSingleMapId = mapId;
                return true;
            }

            case ReplayResumeWireKind.ResumeFrame:
            {
                if (payload.Length < 14) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long seq = r.ReadInt64();
                var innerType = (PacketType)r.ReadByte();
                int len = r.ReadInt32();
                if (len < 0 || len > FrameCodec.MaxRawPayloadBytes || ms.Length - ms.Position != len)
                    return false;
                byte[] innerBytes = r.ReadBytes(len);
                if (seq <= _clientLastContiguousSeq)
                    return true; // Duplicate frame; apply at most once
                if (seq > _clientLastContiguousSeq + 1)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay frame gap on client: got seq={seq}, lastContiguous={_clientLastContiguousSeq}, innerType={innerType}, len={len}");
                    return false; // Out-of-order/gap; refuse to jump sequence
                }
                bool appliedOk;
                try
                {
                    appliedOk = applyReplayedInnerPacket(new IncomingPacket(0, innerType, innerBytes, len));
                }
                catch (Exception ex)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay frame apply exception on client: seq={seq}, innerType={innerType}, len={len}, err={ex.GetType().Name}: {ex.Message}");
                    return false;
                }
                if (!appliedOk)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay frame apply returned false on client: seq={seq}, innerType={innerType}, len={len}");
                    return false;
                }
                _clientLastContiguousSeq = seq;
                return true;
            }

            case ReplayResumeWireKind.ResumeCoalescedFrame:
            {
                if (payload.Length < 22) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long coveredFromSeq = r.ReadInt64();
                long throughSeq = r.ReadInt64();
                var innerType = (PacketType)r.ReadByte();
                int len = r.ReadInt32();
                if (throughSeq < coveredFromSeq ||
                    innerType != PacketType.ThingRefreshScribe ||
                    len < 0 || len > FrameCodec.MaxRawPayloadBytes ||
                    ms.Length - ms.Position != len)
                {
                    _clientCatchupHasGap = true;
                    return false;
                }
                byte[] innerBytes = r.ReadBytes(len);
                if (throughSeq <= _clientLastContiguousSeq)
                    return true; // Duplicate covered range; apply at most once
                if (coveredFromSeq > _clientLastContiguousSeq + 1)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay coalesced frame gap on client: from={coveredFromSeq}, through={throughSeq}, lastContiguous={_clientLastContiguousSeq}, innerType={innerType}, len={len}");
                    return false; // Gap before covered range; refuse to jump sequence
                }
                bool appliedOk;
                try
                {
                    appliedOk = applyReplayedInnerPacket(new IncomingPacket(0, innerType, innerBytes, len));
                }
                catch (Exception ex)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay coalesced frame apply exception on client: from={coveredFromSeq}, through={throughSeq}, innerType={innerType}, len={len}, err={ex.GetType().Name}: {ex.Message}");
                    return false;
                }
                if (!appliedOk)
                {
                    _clientCatchupHasGap = true;
                    Log.Warning($"[RimCoop.Mirror] Replay coalesced frame apply returned false on client: from={coveredFromSeq}, through={throughSeq}, innerType={innerType}, len={len}");
                    return false;
                }
                _clientLastContiguousSeq = throughSeq;
                return true;
            }

            case ReplayResumeWireKind.ResumeVerifyRequest:
            {
                if (payload.Length < 21) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long epoch = r.ReadInt64();
                int mapId = r.ReadInt32();
                long targetSeq = r.ReadInt64();
                bool isReverify = ms.Length - ms.Position >= 1 && r.ReadBoolean();
                if (epoch != expectedEpoch) return false;
                var map = EntityLookup.FindMap(mapId);
                var digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex);
                long reportedSeq = _clientLastContiguousSeq;
                var report = new SectorDigestReport(
                    epoch,
                    _clientWorldRevision,
                    mapId,
                    SectorIntegrityReconciler.AllSectorsIndex,
                    reportedSeq,
                    IsReverify: isReverify,
                    digests);

                if (digests.Count <= SectorIntegrityReconciler.MaxEntitiesPerDigestPage)
                {
                    byte[] reportBody = SectorIntegrityReconciler.EncodeDigestReport(report);
                    if (reportBody.Length <= SectorIntegrityReconciler.MaxDigestPageWireBytes)
                    {
                        byte[] wire = new byte[1 + reportBody.Length];
                        wire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReport;
                        Buffer.BlockCopy(reportBody, 0, wire, 1, reportBody.Length);
                        return sendToHost(PacketType.ReplayResumeSync, wire);
                    }
                }

                var chunks = SectorIntegrityReconciler.PartitionDigestReportIntoChunks(report, reportRoundId: isReverify ? (targetSeq ^ (1L << 62)) : targetSeq);
                for (int i = 0; i < chunks.Count; i++)
                {
                    byte[] chunkBody = SectorIntegrityReconciler.EncodeDigestReportChunk(chunks[i]);
                    byte[] wire = new byte[1 + chunkBody.Length];
                    wire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReportChunk;
                    Buffer.BlockCopy(chunkBody, 0, wire, 1, chunkBody.Length);
                    if (!sendToHost(PacketType.ReplayResumeSync, wire))
                        return false;
                }
                return true;
            }

            case ReplayResumeWireKind.ResumeCompleted:
            {
                if (payload.Length < 18) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long epoch = r.ReadInt64();
                long finalSeq = r.ReadInt64();
                _ = r.ReadByte(); // permissions
                if (epoch != expectedEpoch) return false;
                if (_clientCatchupHasGap || _clientLastContiguousSeq < finalSeq)
                {
                    _clientCatchupHasGap = true;
                    return false;
                }
                _pendingResumeTicket = null;
                _clientCatchupInProgress = false;
                _clientCatchupHasGap = false;
                onResumeCompletedReady();
                return true;
            }

            case ReplayResumeWireKind.ResumeRejectedFallback:
            {
                if (payload.Length < 10) return false;
                using var ms = new MemoryStream(payload.ToArray(), writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                long epoch = r.ReadInt64();
                var reason = (ReplayFallbackReason)r.ReadByte();
                if (epoch != expectedEpoch) return false;
                _pendingResumeTicket = null;
                _clientCatchupInProgress = false;
                _clientCatchupHasGap = false;
                onResumeRejected(reason);
                return true;
            }
        }

        return false;
    }

    private bool RejectWithoutSnapshotFallback(
        int peerId,
        ReplayFallbackReason reason,
        Func<int, PacketType, byte[], bool> sendToPeer)
    {
        RemoveCatchupSession(peerId);
        _digestReassembler.ResetPeer(peerId);
        LastFallbackReason = reason;
        ResumeFallbackCount++;
        _fallbackReasonCounts[reason] = GetFallbackReasonCount(reason) + 1;
        using var ms = new MemoryStream(12);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeRejectedFallback);
        w.Write(_boundHostEpoch);
        w.Write((byte)reason);
        sendToPeer(peerId, PacketType.ReplayResumeSync, ms.ToArray());
        return false;
    }

    private bool RejectAndFallback(
        int peerId,
        ReplayFallbackReason reason,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot)
    {
        RejectWithoutSnapshotFallback(peerId, reason, sendToPeer);
        fallbackToFullSnapshot(peerId, reason);
        return false;
    }

    private static bool TryDecodeOffer(
        ReadOnlySpan<byte> payload,
        out (Guid ServerId, long HostEpoch, long WorldRevision, Guid SnapshotId, int SingleMapId, int MapTopologyGen, long LastSeq, bool HadPendingOperations, long DisconnectedMs) offer)
    {
        offer = default;
        if (payload.Length < 74) return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            _ = r.ReadByte();
            var serverId = new Guid(r.ReadBytes(16));
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            var snapId = new Guid(r.ReadBytes(16));
            int mapId = r.ReadInt32();
            int topo = r.ReadInt32();
            long lastSeq = r.ReadInt64();
            bool pendingOps = r.ReadBoolean();
            long discMs = r.ReadInt64();
            if (ms.Position != ms.Length) return false;
            offer = (serverId, epoch, rev, snapId, mapId, topo, lastSeq, pendingOps, discMs);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ShortDisconnectReplayService.DecodeOffer", ex);
            return false;
        }
    }

    private static byte[] EncodeBegin(long epoch, long rev, int mapId, long fromSeq, long toSeq, int count)
    {
        using var ms = new MemoryStream(40);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeAcceptedBegin);
        w.Write(epoch);
        w.Write(rev);
        w.Write(mapId);
        w.Write(fromSeq);
        w.Write(toSeq);
        w.Write(count);
        return ms.ToArray();
    }

    internal static byte[] EncodeReplayFrameForPeer(ReplayJournalFrame frame) => EncodeFrame(frame);

    internal static byte[] EncodeCoalescedReplayFrameForPeer(CoalescedReplayPlanItem item) => EncodeCoalescedFrame(item);

    private static byte[] EncodeFrame(ReplayJournalFrame frame)
    {
        using var ms = new MemoryStream(16 + frame.RawPayload.Length);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeFrame);
        w.Write(frame.StateSeq);
        w.Write((byte)frame.InnerType);
        w.Write(frame.RawPayload.Length);
        w.Write(frame.RawPayload);
        return ms.ToArray();
    }

    private static byte[] EncodeCoalescedFrame(CoalescedReplayPlanItem item)
    {
        using var ms = new MemoryStream(24 + item.Frame.RawPayload.Length);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeCoalescedFrame);
        w.Write(item.CoveredFromSeq);
        w.Write(item.CoveredThroughSeq);
        w.Write((byte)item.Frame.InnerType);
        w.Write(item.Frame.RawPayload.Length);
        w.Write(item.Frame.RawPayload);
        return ms.ToArray();
    }

    private static byte[] EncodeVerifyRequest(long epoch, int mapId, long targetSeq, bool isRepairReverify = false)
    {
        using var ms = new MemoryStream(24);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeVerifyRequest);
        w.Write(epoch);
        w.Write(mapId);
        w.Write(targetSeq);
        if (isRepairReverify)
            w.Write(true);
        return ms.ToArray();
    }

    private static byte[] EncodeCompleted(long epoch, long finalSeq, byte perms)
    {
        using var ms = new MemoryStream(20);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeCompleted);
        w.Write(epoch);
        w.Write(finalSeq);
        w.Write(perms);
        return ms.ToArray();
    }
}
