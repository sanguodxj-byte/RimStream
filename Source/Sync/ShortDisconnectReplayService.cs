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
    ResumeRequestFullSnapshot = 9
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

public readonly record struct ReplayJournalFrame(
    long StateSeq,
    long TimestampMs,
    int MapId,
    PacketType InnerType,
    byte[] RawPayload);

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
/// T2-03: Short-disconnect historical state-frame delta replay service.
/// Retains time- and byte-bounded raw (pre-LZ4) reliable state frames on Host, re-encodes missing frames
/// cleanly through the new TCP connection's fresh StatefulFrameCodec dictionary on same-room reconnect,
/// verifies world/map/sequence/no-pending-tx invariants, and requires a 0-mismatch T2-01 post-catchup
/// integrity digest check before re-enabling client control (falling back cleanly to full snapshot otherwise).
/// </summary>
public sealed class ShortDisconnectReplayService
{
    public const long MaxRetentionWindowMs = 30_000;
    public const int MaxRetainedFrames = 8_192;
    public const int MaxRetainedBytes = 32 * 1024 * 1024;
    public const int MaxCatchupRepairEntities = 64;
    public const int MaxCatchupRepairPayloadBytes = 4 * 1024 * 1024;
    public const long ResumeOfferGraceTimeoutMs = 1_500;

    private readonly Queue<ReplayJournalFrame> _journal = new();
    private readonly Dictionary<int, long> _awaitingOfferPeersSinceMs = new();
    private readonly Dictionary<int, (int MapId, long TargetSeq, long StartedAtMs, long SentBytes, bool RepairAttempted)> _catchingUpPeers = new();
    private readonly Dictionary<int, Guid> _hostPeerResumeKeys = new();
    private readonly HashSet<Guid> _interruptedTradeResumeKeys = new();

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

    public static ShortDisconnectReplayService Shared { get; } = new();

    public long CurrentHostStateSeq => _currentStateSeq;
    public long OldestAvailableStateSeq => _journal.Count > 0 ? _journal.Peek().StateSeq : _currentStateSeq + 1;
    public long JournalBaseStateSeq => _journalBaseSeq;
    public long BufferedJournalBytes => _bufferedBytes;
    public int BufferedJournalFrames => _journal.Count;
    public long PeakBufferedBytes { get; private set; }
    public int PeakBufferedFrames { get; private set; }

    public long ClientLastContiguousStateSeq => _clientLastContiguousSeq;
    public long ClientWorldRevision => _clientWorldRevision;
    public bool HasResumableClientTicket => _pendingResumeTicket != null;
    public bool IsClientCatchingUp => _clientCatchupInProgress;

    // Telemetry
    public long ResumeOffersEvaluated { get; private set; }
    public long ResumeSucceededCount { get; private set; }
    public long ResumeFallbackCount { get; private set; }
    public long CatchupInPlaceRepairsSent { get; private set; }
    public ReplayFallbackReason LastFallbackReason { get; private set; }
    public long LastResumeTransferredBytes { get; private set; }
    public double LastResumeDurationMs { get; private set; }

    public void ResetAll()
    {
        _journal.Clear();
        _awaitingOfferPeersSinceMs.Clear();
        _catchingUpPeers.Clear();
        _hostPeerResumeKeys.Clear();
        _interruptedTradeResumeKeys.Clear();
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
        LastFallbackReason = ReplayFallbackReason.None;
        LastResumeTransferredBytes = 0;
        LastResumeDurationMs = 0;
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
        _bufferedBytes = 0;
        _journalBaseSeq = _currentStateSeq;
    }

    public void NotifyHostMapTopologyChanged(int newSingleMapIdOrNegativeIfMulti)
    {
        _mapTopologyGen++;
        _boundSingleMapId = newSingleMapIdOrNegativeIfMulti;
        _journal.Clear();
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
            return seq;
        }

        byte[] copy = rawPayload.ToArray();
        while (_journal.Count >= MaxRetainedFrames || (_journal.Count > 0 && _bufferedBytes + copy.Length > MaxRetainedBytes))
        {
            var evicted = _journal.Dequeue();
            _bufferedBytes -= evicted.RawPayload.Length;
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
        _catchingUpPeers.Remove(peerId);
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

    internal string LastVerificationFailureDetail { get; private set; } = string.Empty;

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
        Func<Map, IReadOnlyList<EntityIntegrityDiff>, (bool Sent, int ExtraBytes)>? trySendOnePassCatchupRepair = null)
    {
        if (payload.Length < 1) return false;
        var kind = (ReplayResumeWireKind)payload[0];

        if (kind == ReplayResumeWireKind.ResumeRequestFullSnapshot)
        {
            if (_awaitingOfferPeersSinceMs.Remove(peer.PeerId))
                fallbackToFullSnapshot(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid);
            return false;
        }

        if (kind == ReplayResumeWireKind.ResumeOffer)
        {
            _awaitingOfferPeersSinceMs.Remove(peer.PeerId);
            ResumeOffersEvaluated++;
            PruneExpiredFrames(nowMs);
            bool hadInterruptedTrade = peer.ResumeKey != Guid.Empty && _interruptedTradeResumeKeys.Remove(peer.ResumeKey);

            if (!TryDecodeOffer(payload, out var offer))
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);

            if (!isPeerApproved)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.NotApproved, sendToPeer, fallbackToFullSnapshot);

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

            if (offer.HadPendingOperations || hasActivePeerTradeOnHost || hadInterruptedTrade)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PendingOperationsAtDisconnect, sendToPeer, fallbackToFullSnapshot);

            // Check contiguous sequence availability
            long minValidLastSeq = _journal.Count > 0 ? _journal.Peek().StateSeq - 1 : _journalBaseSeq;
            if (offer.LastSeq < _journalBaseSeq || offer.LastSeq < minValidLastSeq || offer.LastSeq > _currentStateSeq)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);

            var missingFrames = new List<ReplayJournalFrame>();
            foreach (var f in _journal)
            {
                if (f.StateSeq > offer.LastSeq)
                    missingFrames.Add(f);
            }

            // verify strict contiguity (offer.LastSeq + 1 .. _currentStateSeq)
            long expectedSeq = offer.LastSeq + 1;
            for (int i = 0; i < missingFrames.Count; i++)
            {
                if (missingFrames[i].StateSeq != expectedSeq)
                    return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                expectedSeq++;
            }
            if (expectedSeq - 1 != _currentStateSeq)
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);

            long startedStamp = Stopwatch.GetTimestamp();
            long sentBytes = 0;

            byte[] beginWire = EncodeBegin(_boundHostEpoch, _boundWorldRevision, hostSingleMap.uniqueID, offer.LastSeq + 1, _currentStateSeq, missingFrames.Count);
            if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, beginWire))
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
            sentBytes += beginWire.Length;

            for (int i = 0; i < missingFrames.Count; i++)
            {
                byte[] frameWire = EncodeFrame(missingFrames[i]);
                if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, frameWire))
                    return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                sentBytes += frameWire.Length;
            }

            byte[] verifyWire = EncodeVerifyRequest(_boundHostEpoch, hostSingleMap.uniqueID, _currentStateSeq);
            if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, verifyWire))
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
            sentBytes += verifyWire.Length;

            _catchingUpPeers[peer.PeerId] = (hostSingleMap.uniqueID, _currentStateSeq, startedStamp, sentBytes, RepairAttempted: false);
            return true;
        }

        if (kind == ReplayResumeWireKind.ResumeVerifyReport)
        {
            if (!_catchingUpPeers.Remove(peer.PeerId, out var pending))
            {
                LastVerificationFailureDetail = $"No active catch-up session for peer {peer.PeerId}";
                return false;
            }

            if (hostSingleMap == null || hostSingleMap.Disposed || hostSingleMap.uniqueID != pending.MapId ||
                !SectorIntegrityReconciler.TryDecodeDigestReport(payload[1..], out var report) || report == null)
            {
                LastVerificationFailureDetail =
                    $"Invalid map/report: host={hostSingleMap?.uniqueID}, pending={pending.MapId}, epoch={_boundHostEpoch}, rev={_boundWorldRevision}";
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
            }

            var diffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostSingleMap, report, _boundHostEpoch, _boundWorldRevision, peer.PeerId);
            if (diffs.Count > 0)
            {
                const IntegrityMismatchFlags CatchupRepairableMask =
                    IntegrityMismatchFlags.ComponentValueDrift | IntegrityMismatchFlags.PawnHealthDrift;
                if (!pending.RepairAttempted &&
                    trySendOnePassCatchupRepair != null &&
                    diffs.Count <= MaxCatchupRepairEntities &&
                    diffs.All(static d => d.Flags != IntegrityMismatchFlags.None &&
                                          (d.Flags & ~CatchupRepairableMask) == 0 &&
                                          d.HostThing is { Spawned: true }))
                {
                    var (repairSent, repairBytes) = trySendOnePassCatchupRepair(hostSingleMap, diffs);
                    if (repairSent)
                    {
                        byte[] reverifyWire = EncodeVerifyRequest(_boundHostEpoch, hostSingleMap.uniqueID, _currentStateSeq);
                        if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, reverifyWire))
                            return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                        CatchupInPlaceRepairsSent++;
                        _catchingUpPeers[peer.PeerId] = (
                            pending.MapId,
                            _currentStateSeq,
                            pending.StartedAtMs,
                            pending.SentBytes + repairBytes + reverifyWire.Length,
                            RepairAttempted: true);
                        return true;
                    }
                }

                LastVerificationFailureDetail = "Detected: " + string.Join(", ", diffs.Take(8).Select(d => $"{d.ThingId}:{d.Flags}"));
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.PostCatchupIntegrityMismatch, sendToPeer, fallbackToFullSnapshot);
            }

            LastVerificationFailureDetail = string.Empty;
            long finalSeq = pending.TargetSeq;
            long extraSentBytes = 0;
            if (_currentStateSeq > pending.TargetSeq)
            {
                long expectedTail = pending.TargetSeq + 1;
                foreach (var f in _journal)
                {
                    if (f.StateSeq <= pending.TargetSeq) continue;
                    if (f.StateSeq != expectedTail)
                        return RejectAndFallback(peer.PeerId, ReplayFallbackReason.HistoryGapOrBaselineInvalid, sendToPeer, fallbackToFullSnapshot);
                    byte[] tailWire = EncodeFrame(f);
                    if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, tailWire))
                        return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);
                    extraSentBytes += tailWire.Length;
                    expectedTail++;
                }
                finalSeq = _currentStateSeq;
            }

            byte[] doneWire = EncodeCompleted(_boundHostEpoch, finalSeq, currentPermissionsByte);
            if (!sendToPeer(peer.PeerId, PacketType.ReplayResumeSync, doneWire))
                return RejectAndFallback(peer.PeerId, ReplayFallbackReason.TransportSendFailed, sendToPeer, fallbackToFullSnapshot);

            LastResumeTransferredBytes = pending.SentBytes + extraSentBytes + doneWire.Length;
            LastResumeDurationMs = Stopwatch.GetElapsedTime(pending.StartedAtMs).TotalMilliseconds;
            LastFallbackReason = ReplayFallbackReason.None;
            ResumeSucceededCount++;
            promotePeerReady(peer.PeerId);
            return true;
        }

        return false;
    }

    public bool HandlePacketOnClient(
        long expectedEpoch,
        ReadOnlySpan<byte> payload,
        Action<IncomingPacket> applyReplayedInnerPacket,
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
                bool revChanged = _clientWorldRevision != rev;
                _clientWorldRevision = rev;
                _clientSingleMapId = mapId;
                _clientMapTopologyGen = topoGen;
                if (revChanged || seq > _clientLastContiguousSeq)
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
                _ = r.ReadInt64(); // fromSeq
                _ = r.ReadInt64(); // toSeq
                _ = r.ReadInt32(); // count
                if (epoch != expectedEpoch) return false;
                _clientCatchupInProgress = true;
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
                applyReplayedInnerPacket(new IncomingPacket(0, innerType, innerBytes, len));
                if (seq == _clientLastContiguousSeq + 1 || seq > _clientLastContiguousSeq)
                    _clientLastContiguousSeq = seq;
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
                if (epoch != expectedEpoch) return false;
                var map = EntityLookup.FindMap(mapId);
                var digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(map, SectorIntegrityReconciler.AllSectorsIndex);
                var report = new SectorDigestReport(
                    epoch,
                    _clientWorldRevision,
                    mapId,
                    SectorIntegrityReconciler.AllSectorsIndex,
                    Math.Max(_clientLastContiguousSeq, targetSeq),
                    IsReverify: false,
                    digests);
                byte[] reportBody = SectorIntegrityReconciler.EncodeDigestReport(report);
                byte[] wire = new byte[1 + reportBody.Length];
                wire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReport;
                Buffer.BlockCopy(reportBody, 0, wire, 1, reportBody.Length);
                return sendToHost(PacketType.ReplayResumeSync, wire);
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
                _clientLastContiguousSeq = Math.Max(_clientLastContiguousSeq, finalSeq);
                _pendingResumeTicket = null;
                _clientCatchupInProgress = false;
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
                onResumeRejected(reason);
                return true;
            }
        }

        return false;
    }

    private bool RejectAndFallback(
        int peerId,
        ReplayFallbackReason reason,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int, ReplayFallbackReason> fallbackToFullSnapshot)
    {
        LastFallbackReason = reason;
        ResumeFallbackCount++;
        using var ms = new MemoryStream(12);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeRejectedFallback);
        w.Write(_boundHostEpoch);
        w.Write((byte)reason);
        sendToPeer(peerId, PacketType.ReplayResumeSync, ms.ToArray());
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

    private static byte[] EncodeVerifyRequest(long epoch, int mapId, long targetSeq)
    {
        using var ms = new MemoryStream(24);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)ReplayResumeWireKind.ResumeVerifyRequest);
        w.Write(epoch);
        w.Write(mapId);
        w.Write(targetSeq);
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
