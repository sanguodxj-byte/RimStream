using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace RimCoop.Net;

public sealed class AuthenticatedPeer
{
    public int PeerId { get; }
    public Guid ClientNonce { get; }
    internal Guid ResumeKey { get; }
    public string PlayerName { get; private set; }
    public long AuthenticatedAtMs { get; }
    public long LastSeenMs { get; internal set; }
    public long LastRttMs { get; internal set; }
    public double LastRttPreciseMs { get; internal set; }
    internal long LastPingSentMs { get; set; }
    private readonly (uint Seq, long SentTimestamp)[] _pingSentTimestamps = new (uint, long)[16];
    public ModManifest? Manifest { get; }
    public ModCompatibilityReport Compatibility { get; }

    internal void RecordPingSent(uint seq, long nowMs, long sentTimestamp)
    {
        LastPingSentMs = nowMs;
        _pingSentTimestamps[seq & 15] = (seq, sentTimestamp);
    }

    internal bool TryGetPingSentTimestamp(uint seq, out long sentTimestamp)
    {
        var slot = _pingSentTimestamps[seq & 15];
        if (slot.Seq == seq && slot.SentTimestamp > 0)
        {
            sentTimestamp = slot.SentTimestamp;
            return true;
        }
        sentTimestamp = 0;
        return false;
    }

    public AuthenticatedPeer(
        int peerId,
        Guid clientNonce,
        string playerName,
        long authenticatedAtMs,
        Guid resumeKey = default,
        ModManifest? manifest = null,
        ModCompatibilityReport? compatibility = null)
    {
        PeerId = peerId;
        ClientNonce = clientNonce;
        ResumeKey = resumeKey;
        PlayerName = playerName;
        AuthenticatedAtMs = authenticatedAtMs;
        LastSeenMs = authenticatedAtMs;
        Manifest = manifest;
        Compatibility = compatibility ?? ModCompatibilityReport.ExactMatch;
    }

    internal bool TryUpdatePlayerName(string? newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return false;
        string clean = PackageContentStamp.TruncateUtf8(newName.Trim(), HandshakeCodec.MaxPlayerNameBytes);
        if (clean.Length == 0 || string.Equals(PlayerName, clean, StringComparison.Ordinal))
            return false;
        PlayerName = clean;
        return true;
    }
}

public enum ClientHandshakePhase
{
    Disconnected = 0,
    Connecting = 1,
    WaitingWelcome = 2,
    Authenticated = 3,
    Rejected = 4
}

public sealed class HostHandshakeCoordinator
{
    public const int DefaultMaxPeers = 16;
    public const long DefaultHandshakeTimeoutMs = 10_000;
    public const long DefaultPingIntervalMs = 1_000;

    private readonly Dictionary<int, long> _pendingSinceMs = new();
    private readonly Dictionary<int, AuthenticatedPeer> _authenticated = new();
    private readonly HashSet<int> _rejectedPeers = new();
    private readonly HashSet<int> _onlineScratch = new();
    private readonly List<int> _staleScratch = new();
    private readonly Dictionary<Guid, byte> _approvedResumeKeys = new();
    private readonly Queue<Guid> _approvalOrder = new();
    private const int MaxRememberedApprovals = 256;
    private readonly long _pingIntervalMs;
    private uint _pingSeq;
    private string _requiredPasswordHash = string.Empty;

    public Guid ServerId { get; }
    public long HostEpoch { get; private set; }

    public long RotateEpoch(long minNextEpoch)
    {
        HostEpoch = Math.Max(HostEpoch + 1, minNextEpoch);
        return HostEpoch;
    }
    public ModManifest HostManifest { get; private set; }
    public int MaxPeers { get; }
    public long HandshakeTimeoutMs { get; }

    public int AuthenticatedCount => _authenticated.Count;
    public bool HasRoomPassword => !string.IsNullOrEmpty(_requiredPasswordHash);

    public event Action<AuthenticatedPeer>? PeerAuthenticated;
    public event Action<AuthenticatedPeer>? PeerFirstRttMeasured;
    public event Action<int, RejectPayload>? PeerRejected;
    public event Action<int>? PeerDisconnected;
    public event Action<AuthenticatedPeer, IncomingPacket>? PacketReceived;

    public HostHandshakeCoordinator(
        Guid serverId,
        long hostEpoch,
        ModManifest hostManifest,
        int maxPeers = DefaultMaxPeers,
        long handshakeTimeoutMs = DefaultHandshakeTimeoutMs,
        long pingIntervalMs = DefaultPingIntervalMs,
        string? roomPassword = null)
    {
        if (serverId == Guid.Empty) throw new ArgumentException("ServerId must be non-empty.", nameof(serverId));
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        ArgumentNullException.ThrowIfNull(hostManifest);

        ServerId = serverId;
        HostEpoch = hostEpoch;
        HostManifest = hostManifest;
        MaxPeers = Math.Max(1, maxPeers);
        HandshakeTimeoutMs = Math.Max(500, handshakeTimeoutMs);
        _pingIntervalMs = Math.Max(250, pingIntervalMs);
        _requiredPasswordHash = HandshakeCodec.ComputePasswordHashHex(roomPassword);
    }

    public void SetRoomPassword(string? roomPassword)
    {
        _requiredPasswordHash = HandshakeCodec.ComputePasswordHashHex(roomPassword);
    }

    public static bool VerifyPasswordHash(string requiredHashHex, string providedHashHex)
    {
        if (string.IsNullOrEmpty(requiredHashHex))
            return true;
        if (string.IsNullOrEmpty(providedHashHex) ||
            requiredHashHex.Length != 64 ||
            providedHashHex.Length != 64 ||
            !requiredHashHex.All(char.IsAsciiHexDigit) ||
            !providedHashHex.All(char.IsAsciiHexDigit))
        {
            return false;
        }
        byte[] expected = Convert.FromHexString(requiredHashHex);
        byte[] actual = Convert.FromHexString(providedHashHex);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public bool TryGetAuthenticatedPeer(int peerId, out AuthenticatedPeer? peer)
    {
        return _authenticated.TryGetValue(peerId, out peer);
    }

    public IReadOnlyList<AuthenticatedPeer> GetAuthenticatedPeersSnapshot()
    {
        return _authenticated.Values.ToArray();
    }

    public void UpdateHostDefsHash(string defsHash)
    {
        HostManifest = HostManifest.WithDefsHash(defsHash);
    }

    internal bool HasResumeApproval(AuthenticatedPeer peer) => _approvedResumeKeys.ContainsKey(peer.ResumeKey);

    internal byte? ApprovedPermissions(AuthenticatedPeer peer) =>
        _approvedResumeKeys.TryGetValue(peer.ResumeKey, out byte value) ? value : null;

    internal void UpdatePermissions(int peerId, byte permissions)
    {
        if (_authenticated.TryGetValue(peerId, out var peer) && HasResumeApproval(peer))
            _approvedResumeKeys[peer.ResumeKey] = permissions;
    }

    internal void RememberApproval(AuthenticatedPeer peer, byte permissions = 0)
    {
        if (peer.ResumeKey == Guid.Empty || !_approvedResumeKeys.TryAdd(peer.ResumeKey, permissions)) return;
        _approvalOrder.Enqueue(peer.ResumeKey);
        if (_approvalOrder.Count > MaxRememberedApprovals)
            _approvedResumeKeys.Remove(_approvalOrder.Dequeue());
    }

    internal void RevokeResumeApproval(int peerId)
    {
        if (_authenticated.TryGetValue(peerId, out var peer) && peer.ResumeKey != Guid.Empty)
        {
            _approvedResumeKeys.Remove(peer.ResumeKey);
            // Re-approval must not inherit an old FIFO entry.
            for (int i = _approvalOrder.Count; i > 0; i--)
            {
                var key = _approvalOrder.Dequeue();
                if (key != peer.ResumeKey) _approvalOrder.Enqueue(key);
            }
        }
    }

    internal void ClearResumeApprovals()
    {
        _approvedResumeKeys.Clear();
        _approvalOrder.Clear();
    }

    internal WelcomePayload RegisterExternalAuthenticatedPeer(
        int peerId,
        HelloPayload hello,
        ModCompatibilityReport compatibility,
        long nowMs)
    {
        var welcome = new WelcomePayload(
            HandshakeCodec.CurrentProtocolVersion,
            ServerId,
            HostEpoch,
            peerId,
            HostManifest.GameVersion,
            nowMs,
            hello.ClientNonce,
            hello.Manifest.FingerprintHex);

        var peer = new AuthenticatedPeer(
            peerId,
            hello.ClientNonce,
            hello.PlayerName,
            nowMs,
            hello.ResumeKey,
            hello.Manifest,
            compatibility);
        lock (_authenticated)
        {
            _authenticated[peerId] = peer;
        }
        PeerAuthenticated?.Invoke(peer);
        return welcome;
    }

    internal void RemoveExternalAuthenticatedPeer(int peerId)
    {
        bool removed;
        lock (_authenticated)
        {
            removed = _authenticated.Remove(peerId);
        }
        if (removed)
            PeerDisconnected?.Invoke(peerId);
    }

    public int Pump(StreamHostServer server, long nowMs, int maxPackets = 256)
    {
        SyncOnlinePeers(server, nowMs);

        while (server.TryDequeueKeepaliveTouch(out int touchedPeerId))
        {
            if (_authenticated.TryGetValue(touchedPeerId, out var touchedPeer))
                touchedPeer.LastSeenMs = nowMs;
        }

        while (server.TryDequeueReceivedPong(out var hpong))
        {
            if (!_authenticated.TryGetValue(hpong.PeerId, out var authedPeer) ||
                !HandshakeCodec.TryDecodePingPong(hpong.Payload, out var pong))
            {
                continue;
            }

            if (authedPeer.TryGetPingSentTimestamp(pong.Sequence, out long sentTs) &&
                hpong.ReceivedTimestamp >= sentTs)
            {
                ApplyPeerPongSample(authedPeer, nowMs, NetClock.ElapsedMs(sentTs, hpong.ReceivedTimestamp));
            }
            else
            {
                bool sameClock = hpong.ReceivedAtMs >= pong.TimestampMs &&
                                 nowMs >= hpong.ReceivedAtMs &&
                                 nowMs - hpong.ReceivedAtMs < 10_000;
                long rtt = sameClock ? (hpong.ReceivedAtMs - pong.TimestampMs) : (nowMs - pong.TimestampMs);
                ApplyPeerPongSample(authedPeer, nowMs, rtt);
            }
        }

        int inboxCount = server.InboxStats.Count;
        double budgetMs = inboxCount >= 32 ? 6.0 : (inboxCount >= 8 ? 4.0 : 3.0);
        int processed = 0;
        long started = Stopwatch.GetTimestamp();
        while (processed < maxPackets &&
               (processed == 0 || Stopwatch.GetElapsedTime(started).TotalMilliseconds < budgetMs) &&
               server.TryDequeue(out var packet) && packet != null)
        {
            processed++;
            HandlePacket(server, packet, nowMs);
        }

        foreach (var authedPeer in _authenticated.Values)
        {
            if (authedPeer.LastPingSentMs == 0 || nowMs - authedPeer.LastPingSentMs >= _pingIntervalMs)
                SendPingToPeer(server, authedPeer, nowMs);
        }

        CheckHandshakeTimeouts(server, nowMs);
        return processed;
    }

    private bool SendPingToPeer(StreamHostServer server, AuthenticatedPeer peer, long nowMs)
    {
        uint seq = ++_pingSeq;
        peer.RecordPingSent(seq, nowMs, NetClock.Timestamp);
        return server.TrySendToPeer(
            peer.PeerId,
            PacketType.Ping,
            HandshakeCodec.EncodePingPong(new PingPongPayload(seq, nowMs)),
            dropIfFull: false);
    }

    private void ApplyPeerPongSample(AuthenticatedPeer peer, long nowMs, double preciseRttMs)
    {
        peer.LastSeenMs = nowMs;
        if (preciseRttMs < 0.0 || preciseRttMs >= 60_000.0)
            return;
        bool wasUnmeasured = peer.LastRttMs <= 0;
        peer.LastRttPreciseMs = preciseRttMs;
        peer.LastRttMs = Math.Max(1L, (long)Math.Round(preciseRttMs));
        if (wasUnmeasured)
            PeerFirstRttMeasured?.Invoke(peer);
    }

    private void SyncOnlinePeers(StreamHostServer server, long nowMs)
    {
        _onlineScratch.Clear();
        foreach (var peer in server.GetPeersSnapshot())
        {
            if (!peer.IsConnected) continue;
            _onlineScratch.Add(peer.PeerId);
            if (!_authenticated.ContainsKey(peer.PeerId) &&
                !_pendingSinceMs.ContainsKey(peer.PeerId) &&
                !_rejectedPeers.Contains(peer.PeerId))
            {
                _pendingSinceMs[peer.PeerId] = nowMs;
            }
        }

        _staleScratch.Clear();
        foreach (int id in _pendingSinceMs.Keys)
        {
            if (!_onlineScratch.Contains(id)) _staleScratch.Add(id);
        }
        foreach (int id in _staleScratch) _pendingSinceMs.Remove(id);

        _staleScratch.Clear();
        foreach (int id in _rejectedPeers)
        {
            if (!_onlineScratch.Contains(id)) _staleScratch.Add(id);
        }
        foreach (int id in _staleScratch) _rejectedPeers.Remove(id);

        _staleScratch.Clear();
        foreach (int id in _authenticated.Keys)
        {
            if (!_onlineScratch.Contains(id)) _staleScratch.Add(id);
            else server.SetPeerKeepaliveAuthenticated(id, true);
        }
        foreach (int id in _staleScratch)
        {
            _authenticated.Remove(id);
            PeerDisconnected?.Invoke(id);
        }
    }

    private void HandlePacket(StreamHostServer server, IncomingPacket packet, long nowMs)
    {
        if (_rejectedPeers.Contains(packet.PeerId)) return;

        if (packet.Type == PacketType.Hello)
        {
            HandleHello(server, packet, nowMs);
            return;
        }

        if (packet.Type == PacketType.Ping)
        {
            if (HandshakeCodec.TryDecodePingPong(packet.Payload, out var ping))
            {
                if (_authenticated.TryGetValue(packet.PeerId, out var authedPeer))
                {
                    authedPeer.LastSeenMs = nowMs;
                }
                server.TrySendToPeer(packet.PeerId, PacketType.Pong, HandshakeCodec.EncodePingPong(ping));
            }
            return;
        }

        if (packet.Type == PacketType.Pong)
        {
            if (_authenticated.TryGetValue(packet.PeerId, out var authedPeer) &&
                HandshakeCodec.TryDecodePingPong(packet.Payload, out var pong))
            {
                ApplyPeerPongSample(authedPeer, nowMs, nowMs - pong.TimestampMs);
            }
            return;
        }

        if (!_authenticated.TryGetValue(packet.PeerId, out var peer))
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.UnauthenticatedPacket,
                $"Received {packet.Type} before Hello handshake completed.");
            return;
        }

        peer.LastSeenMs = nowMs;
        PacketReceived?.Invoke(peer, packet);
    }

    private void HandleHello(StreamHostServer server, IncomingPacket packet, long nowMs)
    {
        if (_authenticated.ContainsKey(packet.PeerId))
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.MalformedHandshake,
                "Duplicate Hello received after authentication.");
            return;
        }

        if (packet.Payload.Length >= sizeof(ushort) &&
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Payload) != HandshakeCodec.CurrentProtocolVersion)
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.ProtocolVersionMismatch,
                $"Protocol version mismatch (host={HandshakeCodec.CurrentProtocolVersion}).");
            return;
        }

        if (!HandshakeCodec.TryDecodeHello(packet.Payload, out var hello) || hello == null)
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.MalformedHandshake,
                "Malformed Hello handshake payload.");
            return;
        }

        if (!VerifyPasswordHash(_requiredPasswordHash, hello.RoomPasswordHash))
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.InvalidPassword,
                string.IsNullOrEmpty(hello.RoomPasswordHash)
                    ? "Room requires a password."
                    : "Incorrect room password.");
            return;
        }

        if (_authenticated.Count >= MaxPeers)
        {
            RejectAndDisconnect(server, packet.PeerId, RejectReason.ServerBusy,
                $"Host peer capacity reached ({MaxPeers}).");
            return;
        }

        if (!ModManifest.EvaluateCompatibility(HostManifest, hello.Manifest, out var reason, out string detail, out var compatibility))
        {
            RejectAndDisconnect(server, packet.PeerId, reason, detail);
            return;
        }

        var welcome = new WelcomePayload(
            HandshakeCodec.CurrentProtocolVersion,
            ServerId,
            HostEpoch,
            packet.PeerId,
            HostManifest.GameVersion,
            nowMs,
            hello.ClientNonce,
            hello.Manifest.FingerprintHex);
        _pendingSinceMs.Remove(packet.PeerId);
        if (!server.TrySendToPeer(packet.PeerId, PacketType.Welcome, HandshakeCodec.EncodeWelcome(welcome)))
        {
            server.DisconnectPeer(packet.PeerId);
            return;
        }

        var peer = new AuthenticatedPeer(
            packet.PeerId,
            hello.ClientNonce,
            hello.PlayerName,
            nowMs,
            hello.ResumeKey,
            hello.Manifest,
            compatibility);
        _authenticated.Add(packet.PeerId, peer);
        server.SetPeerKeepaliveAuthenticated(packet.PeerId, true);
        SendPingToPeer(server, peer, nowMs);
        PeerAuthenticated?.Invoke(peer);
    }

    private void CheckHandshakeTimeouts(StreamHostServer server, long nowMs)
    {
        if (_pendingSinceMs.Count == 0) return;
        _staleScratch.Clear();
        foreach (var kv in _pendingSinceMs)
        {
            if (nowMs - kv.Value >= HandshakeTimeoutMs)
            {
                _staleScratch.Add(kv.Key);
            }
        }
        foreach (int peerId in _staleScratch)
        {
            RejectAndDisconnect(server, peerId, RejectReason.HandshakeTimeout,
                $"Hello handshake timed out after {HandshakeTimeoutMs} ms.");
        }
    }

    private void RejectAndDisconnect(StreamHostServer server, int peerId, RejectReason reason, string detail)
    {
        server.SetPeerKeepaliveAuthenticated(peerId, false);
        _pendingSinceMs.Remove(peerId);
        _rejectedPeers.Add(peerId);
        var reject = new RejectPayload(reason, detail);
        server.TrySendToPeer(peerId, PacketType.Reject, HandshakeCodec.EncodeReject(reject));
        server.DisconnectPeer(peerId, flushPending: true);
        PeerRejected?.Invoke(peerId, reject);
    }
}

public sealed class ClientHandshakeCoordinator
{
    public const long DefaultPingIntervalMs = 1_000;

    private ModManifest _localManifest;
    private readonly string _playerName;
    private readonly Guid _clientNonce;
    private readonly Guid _resumeKey;
    private readonly string _roomPasswordHash;
    private readonly long _pingIntervalMs;
    private uint _pingSeq;
    private long _lastPingSentMs;
    private readonly (uint Seq, long SentTimestamp)[] _pingSentTimestamps = new (uint, long)[16];

    public Guid ResumeKey => _resumeKey;
    public ClientHandshakePhase Phase { get; private set; } = ClientHandshakePhase.Connecting;
    public int BoundGeneration { get; private set; }
    public WelcomePayload? CurrentWelcome { get; private set; }
    public RejectPayload? LastReject { get; private set; }
    public long LastRttMs { get; private set; }
    public double LastRttPreciseMs { get; private set; }
    public long LastMainThreadLagMs { get; private set; }

    public bool IsAuthenticated => Phase == ClientHandshakePhase.Authenticated && CurrentWelcome != null;

    public void UpdateLocalDefsHash(string defsHash)
    {
        _localManifest = _localManifest.WithDefsHash(defsHash);
    }

    public event Action<WelcomePayload>? Authenticated;
    public event Action<RejectPayload>? Rejected;
    public event Action<int>? Disconnected;
    public event Action<WelcomePayload, IncomingPacket>? PacketReceived;

    public ClientHandshakeCoordinator(
        ModManifest localManifest,
        string playerName = "",
        Guid? clientNonce = null,
        long pingIntervalMs = DefaultPingIntervalMs,
        Guid? resumeKey = null,
        string? roomPassword = null)
    {
        ArgumentNullException.ThrowIfNull(localManifest);
        _localManifest = localManifest;
        _playerName = playerName ?? string.Empty;
        _clientNonce = clientNonce is { } g && g != Guid.Empty ? g : Guid.NewGuid();
        _resumeKey = resumeKey is { } rk && rk != Guid.Empty ? rk : Guid.NewGuid();
        _roomPasswordHash = HandshakeCodec.ComputePasswordHashHex(roomPassword);
        _pingIntervalMs = Math.Max(250, pingIntervalMs);
    }

    public int Pump(StreamClientConnection client, long nowMs, int maxPackets = 256)
    {
        if (Phase == ClientHandshakePhase.Rejected) return 0;

        int activeGen = client.ObserveGeneration(BoundGeneration, out var terminalReject);
        if (terminalReject != null)
        {
            HandlePacket(client, terminalReject, nowMs);
            return 1;
        }
        if (activeGen == 0)
        {
            if (BoundGeneration != 0)
            {
                int oldGen = BoundGeneration;
                BoundGeneration = 0;
                CurrentWelcome = null;
                LastRttMs = 0;
                LastRttPreciseMs = 0.0;
                LastMainThreadLagMs = 0;
                Phase = ClientHandshakePhase.Connecting;
                Disconnected?.Invoke(oldGen);
            }
            return 0;
        }

        if (activeGen != BoundGeneration)
        {
            if (BoundGeneration != 0)
            {
                int oldGen = BoundGeneration;
                CurrentWelcome = null;
                Disconnected?.Invoke(oldGen);
            }
            BoundGeneration = activeGen;
            CurrentWelcome = null;
            LastReject = null;
            LastRttMs = 0;
            LastRttPreciseMs = 0.0;
            LastMainThreadLagMs = 0;
            Phase = ClientHandshakePhase.WaitingWelcome;
            _lastPingSentMs = nowMs;

            var hello = new HelloPayload(
                HandshakeCodec.CurrentProtocolVersion,
                _clientNonce,
                _playerName,
                _localManifest,
                _resumeKey,
                _roomPasswordHash);
            client.TrySendOn(BoundGeneration, PacketType.Hello, HandshakeCodec.EncodeHello(hello));
        }

        // Drain high-priority Ping/Pong control frames first so socket-arrival RTT is never inflated by
        // multi-hundred-ms MapSubstateScribe / RepairBatch packets sitting in the main business inbox.
        while (client.TryDequeueControl(out var ctrl))
        {
            if (ctrl.Packet.PeerId != BoundGeneration) continue;
            if (ctrl.Packet.Type == PacketType.Pong)
            {
                if (HandshakeCodec.TryDecodePingPong(ctrl.Packet.Payload, out var pong))
                {
                    var slot = _pingSentTimestamps[pong.Sequence & 15];
                    if (slot.Seq == pong.Sequence && slot.SentTimestamp > 0 && ctrl.ReceivedTimestamp >= slot.SentTimestamp)
                    {
                        double preciseRtt = NetClock.ElapsedMs(slot.SentTimestamp, ctrl.ReceivedTimestamp);
                        if (preciseRtt >= 0.0 && preciseRtt < 60_000.0)
                        {
                            LastRttPreciseMs = preciseRtt;
                            LastRttMs = Math.Max(1L, (long)Math.Round(preciseRtt));
                        }
                        double lagMs = NetClock.ElapsedMs(ctrl.ReceivedTimestamp, NetClock.Timestamp);
                        LastMainThreadLagMs = lagMs > 0.0 ? (long)Math.Round(lagMs) : 0L;
                    }
                    else
                    {
                        bool sameClock = ctrl.ReceivedAtMs >= pong.TimestampMs &&
                                         nowMs >= ctrl.ReceivedAtMs &&
                                         nowMs - ctrl.ReceivedAtMs < 10_000;
                        long rtt = sameClock ? (ctrl.ReceivedAtMs - pong.TimestampMs) : (nowMs - pong.TimestampMs);
                        if (rtt >= 0 && rtt < 60_000)
                        {
                            LastRttMs = Math.Max(1L, rtt);
                            LastRttPreciseMs = rtt;
                        }
                        LastMainThreadLagMs = sameClock ? Math.Max(0, nowMs - ctrl.ReceivedAtMs) : 0;
                    }
                }
                continue;
            }
            HandlePacket(client, ctrl.Packet, nowMs);
        }

        int backlog = client.InboxCount;
        int minPackets = backlog >= 1024 ? 64 : (backlog >= 256 ? 24 : (backlog >= 64 ? 12 : 4));
        int effectiveMaxPackets = Math.Max(maxPackets, minPackets * 4);
        double budgetMs = backlog >= 1024 ? 14.0 : (backlog >= 256 ? 6.0 : 2.5);
        // R627 / R630: Always guarantee >= 1 packet of forward progress per frame and block additional
        // heavy MapSubstateScribe / RepairBatch packets once budgetMs or hardFrameCapMs is reached, while
        // allowing lightweight (< 4 KiB) tail frames (e.g. PawnPoseBatch, IntentResult, CommandReceipt)
        // to drain in the same frame in strict FIFO stream order without waiting an extra 16.7 ms VSync frame.
        double hardFrameCapMs = backlog >= 1024 ? 16.0 : (backlog >= 256 ? 10.0 : 5.0);
        double lightTailCapMs = hardFrameCapMs + 3.0;
        static bool IsHeavyBulkClientPacket(IncomingPacket pkt) =>
            pkt.Type is not (PacketType.WorldSnapshotBegin or PacketType.WorldSnapshotChunk or PacketType.WorldSnapshotEnd) &&
            (pkt.Type is PacketType.MapSubstateScribe or PacketType.MapSubstateChunk or PacketType.StateIntegritySync ||
             (pkt.Payload != null && pkt.Payload.Length >= 4096));

        int processed = 0;
        long started = Stopwatch.GetTimestamp();
        while (processed < effectiveMaxPackets)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (processed > 0 && elapsedMs >= lightTailCapMs)
                break;
            if ((processed > 0 && elapsedMs >= hardFrameCapMs) ||
                (processed >= minPackets && elapsedMs >= budgetMs))
            {
                if (!client.TryPeek(out var nextPkt) || nextPkt == null || IsHeavyBulkClientPacket(nextPkt))
                    break;
            }
            if (!client.TryDequeue(out var packet) || packet == null)
                break;
            processed++;
            // Strict generation isolation: discard stale frames from any previous TCP generation.
            if (packet.PeerId != BoundGeneration) continue;
            HandlePacket(client, packet, nowMs);
            // SnapshotEnd may have scheduled an asynchronous native load. Yield to the
            // main loop so no further frames can mutate or abort that load mid-pump.
            if (Phase == ClientHandshakePhase.Rejected || packet.Type == PacketType.WorldSnapshotEnd) break;
        }

        if (Phase == ClientHandshakePhase.Authenticated && nowMs - _lastPingSentMs >= _pingIntervalMs)
        {
            SendPingNow(client, nowMs);
        }

        return processed;
    }

    internal bool SendPingNow(StreamClientConnection client, long nowMs)
    {
        if (Phase != ClientHandshakePhase.Authenticated || BoundGeneration == 0)
            return false;
        _lastPingSentMs = nowMs;
        uint seq = ++_pingSeq;
        _pingSentTimestamps[seq & 15] = (seq, NetClock.Timestamp);
        return client.TrySendOn(BoundGeneration, PacketType.Ping, HandshakeCodec.EncodePingPong(new PingPongPayload(seq, nowMs)), dropIfFull: false);
    }

    private void HandlePacket(StreamClientConnection client, IncomingPacket packet, long nowMs)
    {
        switch (packet.Type)
        {
            case PacketType.Welcome:
                if (Phase != ClientHandshakePhase.WaitingWelcome) return;
                if (!HandshakeCodec.TryDecodeWelcome(packet.Payload, out var welcome) ||
                    welcome == null ||
                    welcome.ProtocolVersion != HandshakeCodec.CurrentProtocolVersion ||
                    welcome.HelloNonce != _clientNonce ||
                    !string.Equals(welcome.ManifestHash, _localManifest.FingerprintHex, StringComparison.OrdinalIgnoreCase))
                {
                    var malformed = new RejectPayload(RejectReason.MalformedHandshake,
                        "Received invalid or incompatible Welcome from host.");
                    LastReject = malformed;
                    Phase = ClientHandshakePhase.Rejected;
                    client.StopReconnecting("Rejected: Invalid Welcome");
                    Rejected?.Invoke(malformed);
                    return;
                }
                CurrentWelcome = welcome;
                Phase = ClientHandshakePhase.Authenticated;
                _lastPingSentMs = nowMs;
                client.SetKeepaliveAuthenticated(BoundGeneration, true);
                SendPingNow(client, nowMs);
                Authenticated?.Invoke(welcome);
                return;

            case PacketType.Reject:
                client.SetKeepaliveAuthenticated(BoundGeneration, false);
                var reject = HandshakeCodec.TryDecodeReject(packet.Payload, out var decoded) && decoded != null
                    ? decoded
                    : new RejectPayload(RejectReason.MalformedHandshake, "Rejected by host.");
                LastReject = reject;
                CurrentWelcome = null;
                Phase = ClientHandshakePhase.Rejected;
                client.StopReconnecting($"Rejected: {reject.Reason}");
                Rejected?.Invoke(reject);
                return;

            case PacketType.Ping:
                if (HandshakeCodec.TryDecodePingPong(packet.Payload, out var ping))
                {
                    client.TrySendOn(BoundGeneration, PacketType.Pong, HandshakeCodec.EncodePingPong(ping), dropIfFull: false);
                }
                return;

            case PacketType.Pong:
                if (HandshakeCodec.TryDecodePingPong(packet.Payload, out var pong))
                {
                    long rtt = nowMs - pong.TimestampMs;
                    if (rtt >= 0 && rtt < 60_000)
                    {
                        LastRttMs = Math.Max(1L, rtt);
                        LastRttPreciseMs = rtt;
                    }
                }
                return;

            default:
                if (Phase == ClientHandshakePhase.Authenticated && CurrentWelcome != null)
                {
                    PacketReceived?.Invoke(CurrentWelcome, packet);
                }
                return;
        }
    }
}
