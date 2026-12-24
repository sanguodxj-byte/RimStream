using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RimCoop.Net;

public enum RoomConnectionMode : byte
{
    DirectPlainTcp = 1,
    EncryptedDirectTls = 2,
    SteamRelay = 3
}

public enum RoomConnectFailureCode : byte
{
    None = 0,
    SteamUnavailable = 1,
    RoomNotFoundOrClosed = 2,
    TlsCertificatePinMismatch = 3,
    IdentityVerificationFailed = 4,
    TransportConnectFailed = 5,
    HandshakeRejected = 6
}

public sealed record RoomConnectResult(
    bool Succeeded,
    RoomConnectionMode AttemptedMode,
    RoomConnectFailureCode FailureCode,
    string UserFacingMessage,
    WelcomePayload? Welcome = null,
    int AssignedPeerId = 0);

public sealed record RoomInviteDescriptor(
    Guid RoomId,
    RoomConnectionMode Mode,
    string HostEndpoint,
    ulong SteamLobbyId,
    ulong HostSteamId,
    string PinnedCertSha256Hex,
    string InviteTokenHex,
    long ExpiresAtUnixMs)
{
    public const string UriScheme = "rimcoop";

    public string ToInviteUri()
    {
        var q = new List<string>(8)
        {
            $"room={RoomId:N}",
            $"mode={(byte)Mode}",
            $"exp={ExpiresAtUnixMs}"
        };
        if (!string.IsNullOrWhiteSpace(HostEndpoint))
            q.Add($"ep={Uri.EscapeDataString(HostEndpoint)}");
        if (SteamLobbyId != 0)
            q.Add($"lobby={SteamLobbyId}");
        if (HostSteamId != 0)
            q.Add($"hostSteam={HostSteamId}");
        if (!string.IsNullOrWhiteSpace(PinnedCertSha256Hex))
            q.Add($"pin={PinnedCertSha256Hex.ToUpperInvariant()}");
        if (!string.IsNullOrWhiteSpace(InviteTokenHex))
            q.Add($"tok={InviteTokenHex.ToUpperInvariant()}");
        return $"{UriScheme}://join?{string.Join("&", q)}";
    }

    public static bool TryParseInviteUri(string? uriText, out RoomInviteDescriptor? invite, out string error)
    {
        invite = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(uriText))
        {
            error = "Invite link is empty.";
            return false;
        }
        if (!Uri.TryCreate(uriText.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, UriScheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "join", StringComparison.OrdinalIgnoreCase))
        {
            error = "Unsupported invite URI format (expected rimcoop://join?...).";
            return false;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string rawQuery = uri.Query.TrimStart('?');
        foreach (string part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq];
            string v = Uri.UnescapeDataString(part[(eq + 1)..]);
            map[k] = v;
        }

        if (!map.TryGetValue("room", out string? roomRaw) || !Guid.TryParse(roomRaw, out Guid roomId) || roomId == Guid.Empty)
        {
            error = "Invite URI is missing a valid room identifier.";
            return false;
        }
        if (!map.TryGetValue("mode", out string? modeRaw) || !byte.TryParse(modeRaw, out byte modeByte) ||
            !Enum.IsDefined(typeof(RoomConnectionMode), modeByte))
        {
            error = "Invite URI specifies an unknown connection mode.";
            return false;
        }
        long exp = map.TryGetValue("exp", out string? expRaw) && long.TryParse(expRaw, out long parsedExp) ? parsedExp : 0;
        ulong lobby = map.TryGetValue("lobby", out string? lobbyRaw) && ulong.TryParse(lobbyRaw, out ulong parsedLobby) ? parsedLobby : 0;
        ulong hostSteam = map.TryGetValue("hostSteam", out string? hsRaw) && ulong.TryParse(hsRaw, out ulong parsedHs) ? parsedHs : 0;
        string ep = map.TryGetValue("ep", out string? epRaw) ? epRaw : string.Empty;
        string pin = map.TryGetValue("pin", out string? pinRaw) ? pinRaw.Trim().ToUpperInvariant() : string.Empty;
        string tok = map.TryGetValue("tok", out string? tokRaw) ? tokRaw.Trim().ToUpperInvariant() : string.Empty;

        var mode = (RoomConnectionMode)modeByte;
        if (mode == RoomConnectionMode.EncryptedDirectTls && (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)))
        {
            error = "Encrypted TLS invite is missing a valid 64-hex SHA-256 certificate pin.";
            return false;
        }
        if (mode is RoomConnectionMode.DirectPlainTcp or RoomConnectionMode.EncryptedDirectTls && string.IsNullOrWhiteSpace(ep))
        {
            error = "Direct invite is missing host endpoint.";
            return false;
        }
        if (mode == RoomConnectionMode.SteamRelay && (lobby == 0 || hostSteam == 0))
        {
            error = "Steam relay invite is missing lobby or host Steam ID.";
            return false;
        }

        invite = new RoomInviteDescriptor(roomId, mode, ep, lobby, hostSteam, pin, tok, exp);
        return true;
    }
}

public sealed record DiscoveredRoomSummary(
    Guid RoomId,
    string RoomTitle,
    ulong SteamLobbyId,
    ulong HostSteamId,
    string GameVersion,
    int PlayerCount,
    int MaxPlayers);

/// <summary>
/// Pluggable Steam Lobby & Relay transport interface.
/// Default RuntimeSteamworksProbeBackend inspects an already-initialized Steamworks runtime via reflection
/// without ever calling SteamAPI.Init() or mutating global Steam state.
/// </summary>
public interface ISteamRoomRelayBackend
{
    bool IsSteamAvailable { get; }
    ulong LocalSteamId { get; }
    IReadOnlyList<DiscoveredRoomSummary> DiscoverRooms();
    bool TryPublishLobby(Guid roomId, string roomTitle, string gameVersion, int maxPlayers, out ulong lobbyId);
    void UnpublishLobby(ulong lobbyId);
    bool TryOpenRelayDuplex(ulong lobbyId, ulong hostSteamId, ulong clientSteamId, out Stream? clientStream, out string failureReason);
}

public sealed class RuntimeSteamworksProbeBackend : ISteamRoomRelayBackend
{
    public static RuntimeSteamworksProbeBackend Shared { get; } = new();

    public bool IsSteamAvailable
    {
        get
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var sm = asm.GetType("Verse.Steam.SteamManager", throwOnError: false);
                    if (sm != null)
                    {
                        var prop = sm.GetProperty("Initialized", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (prop?.GetValue(null) is bool init)
                            return init;
                    }
                }
            }
            catch
            {
            }
            return false;
        }
    }

    public ulong LocalSteamId => 0;

    public IReadOnlyList<DiscoveredRoomSummary> DiscoverRooms() => Array.Empty<DiscoveredRoomSummary>();

    public bool TryPublishLobby(Guid roomId, string roomTitle, string gameVersion, int maxPlayers, out ulong lobbyId)
    {
        lobbyId = 0;
        return false;
    }

    public void UnpublishLobby(ulong lobbyId) { }

    public bool TryOpenRelayDuplex(ulong lobbyId, ulong hostSteamId, ulong clientSteamId, out Stream? clientStream, out string failureReason)
    {
        clientStream = null;
        failureReason = IsSteamAvailable
            ? "Steam networking relay socket could not be established."
            : "Steam client or Steamworks runtime is unavailable.";
        return false;
    }
}

/// <summary>
/// Bounded thread-safe in-memory full-duplex stream pair used by Steam Relay framing and isolated transport tests.
/// </summary>
public sealed class DuplexMemoryPipe : IDisposable
{
    private sealed class SimplexPipeStream : Stream
    {
        private readonly BlockingCollection<byte[]> _inbound;
        private readonly BlockingCollection<byte[]> _outbound;
        private byte[]? _curReadChunk;
        private int _curReadOffset;
        private volatile bool _closed;

        public SimplexPipeStream(BlockingCollection<byte[]> inbound, BlockingCollection<byte[]> outbound)
        {
            _inbound = inbound;
            _outbound = outbound;
        }

        public override bool CanRead => !_closed;
        public override bool CanWrite => !_closed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_closed || buffer.Length == 0) return 0;
            while (_curReadChunk == null || _curReadOffset >= _curReadChunk.Length)
            {
                try
                {
                    if (!_inbound.TryTake(out _curReadChunk, millisecondsTimeout: 5000))
                        return 0;
                    _curReadOffset = 0;
                }
                catch (InvalidOperationException)
                {
                    return 0;
                }
            }
            int take = Math.Min(buffer.Length, _curReadChunk.Length - _curReadOffset);
            _curReadChunk.AsSpan(_curReadOffset, take).CopyTo(buffer);
            _curReadOffset += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(ReadAsyncCore(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsyncCore(buffer.AsMemory(offset, count), cancellationToken);

        private async Task<int> ReadAsyncCore(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (_closed || buffer.Length == 0) return 0;
            return await Task.Run(() =>
            {
                while (!_closed && !cancellationToken.IsCancellationRequested)
                {
                    if (_curReadChunk == null || _curReadOffset >= _curReadChunk.Length)
                    {
                        try
                        {
                            if (!_inbound.TryTake(out _curReadChunk, millisecondsTimeout: 100, cancellationToken))
                            {
                                if (_inbound.IsCompleted) return 0;
                                continue;
                            }
                            _curReadOffset = 0;
                        }
                        catch (OperationCanceledException)
                        {
                            return 0;
                        }
                        catch (InvalidOperationException)
                        {
                            return 0;
                        }
                    }
                    int take = Math.Min(buffer.Length, _curReadChunk.Length - _curReadOffset);
                    _curReadChunk.AsSpan(_curReadOffset, take).CopyTo(buffer.Span);
                    _curReadOffset += take;
                    return take;
                }
                return 0;
            }, cancellationToken).ConfigureAwait(false);
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_closed) throw new ObjectDisposedException(nameof(SimplexPipeStream));
            if (buffer.Length == 0) return;
            try
            {
                _outbound.Add(buffer.ToArray());
            }
            catch (InvalidOperationException ex)
            {
                throw new IOException("Relay pipe closed.", ex);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_closed)
            {
                _closed = true;
                try { _outbound.CompleteAdding(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    private readonly BlockingCollection<byte[]> _aToB = new(1024);
    private readonly BlockingCollection<byte[]> _bToA = new(1024);

    public Stream ClientEnd { get; }
    public Stream HostEnd { get; }

    public DuplexMemoryPipe()
    {
        ClientEnd = new SimplexPipeStream(_bToA, _aToB);
        HostEnd = new SimplexPipeStream(_aToB, _bToA);
    }

    public void Dispose()
    {
        ClientEnd.Dispose();
        HostEnd.Dispose();
    }
}

/// <summary>
/// T2-06: Phased room discovery, Steam relay, encrypted TLS direct stream, and direct TCP gateway.
/// Enforces:
/// 1. Explicit transport mode selection & clear failure codes with ZERO silent downgrade on TLS/Steam failure.
/// 2. Ephemeral ECDSA P-256 TLS certificate pinning + HMAC-SHA256 room token / Steam identity verification.
/// 3. Strict reuse of HostHandshakeCoordinator snapshot approval & permissions (unapproved peers NEVER obtain world snapshots).
/// 4. Clean disconnect recovery with fresh StatefulFrameCodec 64 KiB LZ4 dictionaries and preserved approval/permissions.
/// </summary>
public sealed class SecureRoomHostGateway : IDisposable
{
    private const byte AuthMagic = 0xA6;
    private const byte AuthOk = 0x01;
    private const byte AuthFail = 0x02;

    private sealed class PeerSession(Stream stream, StatefulFrameCodec encoder, StatefulFrameCodec decoder, ulong verifiedSteamId)
    {
        public Stream Stream { get; } = stream;
        public StatefulFrameCodec Encoder { get; } = encoder;
        public StatefulFrameCodec Decoder { get; } = decoder;
        public ulong VerifiedSteamId { get; } = verifiedSteamId;
        public object SendGate { get; } = new();
        public bool Disposed { get; set; }
    }

    private readonly object _gate = new();
    private readonly byte[] _inviteSecret;
    private readonly X509Certificate2 _tlsCertificate;
    private readonly string _certPinSha256Hex;
    private readonly ISteamRoomRelayBackend _steamBackend;
    private readonly Dictionary<int, PeerSession> _peers = new();
    private readonly HashSet<int> _explicitlyApprovedSnapshotPeers = new();
    private TcpListener? _directListener;
    private TcpListener? _tlsListener;
    private CancellationTokenSource? _acceptCts;
    private int _nextPeerId;
    private ulong _publishedLobbyId;

    public Guid RoomId { get; }
    public HostHandshakeCoordinator Handshake { get; }
    public string CertificatePinSha256Hex => _certPinSha256Hex;
    public string InviteTokenHex { get; }
    public int DirectTcpPort { get; private set; }
    public int EncryptedTlsPort { get; private set; }
    public ulong PublishedSteamLobbyId => _publishedLobbyId;
    public bool RequireInviteTokenOnDirectModes { get; set; } = true;
    public bool AllowAutomaticSnapshotDisclosure { get; set; }

    public SecureRoomHostGateway(
        Guid roomId,
        long hostEpoch,
        ModManifest hostManifest,
        ISteamRoomRelayBackend? steamBackend = null)
    {
        RoomId = roomId == Guid.Empty ? Guid.NewGuid() : roomId;
        _steamBackend = steamBackend ?? RuntimeSteamworksProbeBackend.Shared;
        Handshake = new HostHandshakeCoordinator(RoomId, hostEpoch, hostManifest);
        _inviteSecret = RandomNumberGenerator.GetBytes(32);
        InviteTokenHex = Convert.ToHexString(_inviteSecret);
        _tlsCertificate = CreateEphemeralSelfSignedTlsCertificate(RoomId);
        _certPinSha256Hex = Convert.ToHexString(SHA256.HashData(_tlsCertificate.RawData));
    }

    public void StartDirectListeners(int plainTcpPort = 0, int encryptedTlsPort = 0)
    {
        _acceptCts = new CancellationTokenSource();

        _directListener = new TcpListener(IPAddress.Loopback, plainTcpPort);
        _directListener.Start();
        DirectTcpPort = ((IPEndPoint)_directListener.LocalEndpoint).Port;

        _tlsListener = new TcpListener(IPAddress.Loopback, encryptedTlsPort);
        _tlsListener.Start();
        EncryptedTlsPort = ((IPEndPoint)_tlsListener.LocalEndpoint).Port;

        _ = AcceptLoopAsync(_directListener, useTls: false, _acceptCts.Token);
        _ = AcceptLoopAsync(_tlsListener, useTls: true, _acceptCts.Token);
    }

    public bool TryEnableSteamLobby(string roomTitle, int maxPlayers, out string failureMessage)
    {
        if (!_steamBackend.IsSteamAvailable)
        {
            failureMessage = "Steam client is unavailable; Steam Lobby/Relay was not enabled (use Encrypted Direct TLS or Direct TCP).";
            return false;
        }
        if (!_steamBackend.TryPublishLobby(RoomId, roomTitle, Handshake.HostManifest.GameVersion, maxPlayers, out _publishedLobbyId) ||
            _publishedLobbyId == 0)
        {
            failureMessage = "Failed to publish Steam Lobby via Steamworks.";
            return false;
        }
        failureMessage = string.Empty;
        return true;
    }

    public RoomInviteDescriptor CreateInvite(RoomConnectionMode mode, TimeSpan ttl)
    {
        long exp = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeMilliseconds();
        return mode switch
        {
            RoomConnectionMode.EncryptedDirectTls => new RoomInviteDescriptor(
                RoomId, mode, $"127.0.0.1:{EncryptedTlsPort}", 0, 0, _certPinSha256Hex, InviteTokenHex, exp),
            RoomConnectionMode.DirectPlainTcp => new RoomInviteDescriptor(
                RoomId, mode, $"127.0.0.1:{DirectTcpPort}", 0, 0, string.Empty, InviteTokenHex, exp),
            RoomConnectionMode.SteamRelay => new RoomInviteDescriptor(
                RoomId, mode, string.Empty, _publishedLobbyId, _steamBackend.LocalSteamId, string.Empty, InviteTokenHex, exp),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }

    /// <summary>
    /// Accepts an incoming Steam Relay stream opened by the Steam backend and validates identity + M1 handshake.
    /// </summary>
    public Task AcceptSteamRelayStreamAsync(Stream hostRelayStream, ulong expectedRemoteSteamId, CancellationToken ct = default) =>
        Task.Run(() => HandleIncomingStreamAsync(hostRelayStream, useTls: false, requireToken: true, expectedRemoteSteamId, ct), ct);

    /// <summary>
    /// Enforces existing RimCoop snapshot disclosure approval & permission rules:
    /// passing TLS, Steam Relay, invite token, and M1 mod-list handshake NEVER grants world snapshot access without approval!
    /// </summary>
    public bool ApprovePeerSnapshotDisclosure(int peerId, byte initialPermissions = 7)
    {
        if (!Handshake.TryGetAuthenticatedPeer(peerId, out var peer) || peer == null)
            return false;
        lock (_gate)
            _explicitlyApprovedSnapshotPeers.Add(peerId);
        Handshake.RememberApproval(peer, initialPermissions);
        return true;
    }

    public void UpdatePeerPermissions(int peerId, byte permissions) =>
        Handshake.UpdatePermissions(peerId, permissions);

    public byte? GetEffectivePeerPermissions(int peerId)
    {
        if (!Handshake.TryGetAuthenticatedPeer(peerId, out var peer) || peer == null)
            return null;
        return Handshake.ApprovedPermissions(peer);
    }

    public bool CanDiscloseWorldSnapshot(int peerId, out string denialReason)
    {
        if (!Handshake.TryGetAuthenticatedPeer(peerId, out var peer) || peer == null)
        {
            denialReason = "Peer is not authenticated.";
            return false;
        }
        bool approved;
        lock (_gate)
            approved = _explicitlyApprovedSnapshotPeers.Contains(peerId);

        if (AllowAutomaticSnapshotDisclosure || approved || Handshake.HasResumeApproval(peer))
        {
            denialReason = string.Empty;
            return true;
        }

        denialReason = "Awaiting explicit Host snapshot disclosure approval.";
        return false;
    }

    public bool TryRequestWorldSnapshotBytes(int peerId, ReadOnlySpan<byte> hostAuthoritativeSnapshot, out byte[] disclosedSnapshot, out string denialReason)
    {
        disclosedSnapshot = Array.Empty<byte>();
        if (!CanDiscloseWorldSnapshot(peerId, out denialReason))
            return false;
        disclosedSnapshot = hostAuthoritativeSnapshot.ToArray();
        return true;
    }

    public void DisconnectPeer(int peerId)
    {
        PeerSession? entry;
        bool found;
        lock (_gate)
        {
            found = _peers.Remove(peerId, out entry);
            _explicitlyApprovedSnapshotPeers.Remove(peerId);
        }
        if (found && entry != null)
        {
            Handshake.RemoveExternalAuthenticatedPeer(peerId);
            try { entry.Stream.Dispose(); } catch { }
            lock (entry.SendGate)
            {
                if (!entry.Disposed)
                {
                    entry.Disposed = true;
                    entry.Encoder.Dispose();
                    entry.Decoder.Dispose();
                }
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, bool useTls, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            tcp.NoDelay = true;
            _ = Task.Run(() => HandleIncomingStreamAsync(tcp.GetStream(), useTls, RequireInviteTokenOnDirectModes, expectedSteamId: 0, ct), ct);
        }
    }

    private async Task HandleIncomingStreamAsync(
        Stream rawStream,
        bool useTls,
        bool requireToken,
        ulong expectedSteamId,
        CancellationToken ct)
    {
        Stream activeStream = rawStream;
        var encoder = new StatefulFrameCodec();
        var decoder = new StatefulFrameCodec();
        int peerId = Interlocked.Increment(ref _nextPeerId);
        try
        {
            if (useTls)
            {
                var ssl = new SslStream(rawStream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _tlsCertificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12
                }, ct).ConfigureAwait(false);
                activeStream = ssl;
            }

            // Mutual room-token & identity challenge-response before M1 Hello/Welcome
            byte[] challenge = RandomNumberGenerator.GetBytes(32);
            byte[] challengeFrame = new byte[2 + 16 + 32];
            challengeFrame[0] = AuthMagic;
            challengeFrame[1] = requireToken ? (byte)1 : (byte)0;
            RoomId.ToByteArray().CopyTo(challengeFrame, 2);
            challenge.CopyTo(challengeFrame, 18);
            await activeStream.WriteAsync(challengeFrame, ct).ConfigureAwait(false);

            byte[] resp = await ReadExactAsync(activeStream, 1 + 8 + 32, ct).ConfigureAwait(false);
            if (resp[0] != AuthMagic)
            {
                await activeStream.WriteAsync(new[] { AuthFail }, ct).ConfigureAwait(false);
                return;
            }

            ulong claimedSteamId = BinaryPrimitives.ReadUInt64LittleEndian(resp.AsSpan(1, 8));
            ReadOnlySpan<byte> clientMac = resp.AsSpan(9, 32);

            bool identityOk = true;
            if (expectedSteamId != 0 && claimedSteamId != expectedSteamId)
                identityOk = false;

            if (identityOk && requireToken)
            {
                byte[] expectedMac = ComputeAuthHmac(_inviteSecret, RoomId, challenge, claimedSteamId);
                if (!CryptographicOperations.FixedTimeEquals(clientMac, expectedMac))
                    identityOk = false;
            }

            if (!identityOk)
            {
                await activeStream.WriteAsync(new[] { AuthFail }, ct).ConfigureAwait(false);
                return;
            }
            await activeStream.WriteAsync(new[] { AuthOk }, ct).ConfigureAwait(false);

            // Read M1 Hello frame and process via HostHandshakeCoordinator
            var (helloType, helloPayload) = await SecureStreamFraming.ReadPacketAsync(activeStream, decoder, ct).ConfigureAwait(false);
            if (helloType != PacketType.Hello || !HandshakeCodec.TryDecodeHello(helloPayload, out var hello) || hello == null)
                return;

            if (!ModManifest.EvaluateCompatibility(Handshake.HostManifest, hello.Manifest, out var rejectReason, out string rejectDetail, out var report))
            {
                byte[] rejBytes = HandshakeCodec.EncodeReject(new RejectPayload(rejectReason, rejectDetail));
                await SecureStreamFraming.WritePacketAsync(activeStream, PacketType.Reject, rejBytes, encoder, ct).ConfigureAwait(false);
                return;
            }

            long nowMs = Environment.TickCount64;
            var welcome = Handshake.RegisterExternalAuthenticatedPeer(peerId, hello, report, nowMs);
            await SecureStreamFraming.WritePacketAsync(activeStream, PacketType.Welcome, HandshakeCodec.EncodeWelcome(welcome), encoder, ct).ConfigureAwait(false);
            var session = new PeerSession(activeStream, encoder, decoder, claimedSteamId);
            lock (_gate)
                _peers[peerId] = session;
        }
        catch
        {
            Handshake.RemoveExternalAuthenticatedPeer(peerId);
            encoder.Dispose();
            decoder.Dispose();
            try { activeStream.Dispose(); } catch { }
        }
    }

    public bool TrySendPacketToPeer(int peerId, PacketType type, ReadOnlySpan<byte> payload)
    {
        PeerSession? entry;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerId, out entry) || entry == null)
                return false;
        }
        try
        {
            lock (entry.SendGate)
            {
                if (entry.Disposed)
                    return false;
                SecureStreamFraming.WritePacketSync(entry.Stream, type, payload, entry.Encoder);
            }
            return true;
        }
        catch
        {
            DisconnectPeer(peerId);
            return false;
        }
    }

    internal static byte[] ComputeAuthHmac(byte[] secret, Guid roomId, ReadOnlySpan<byte> challenge, ulong steamId)
    {
        byte[] msg = new byte[16 + challenge.Length + 8];
        roomId.ToByteArray().CopyTo(msg, 0);
        challenge.CopyTo(msg.AsSpan(16));
        BinaryPrimitives.WriteUInt64LittleEndian(msg.AsSpan(16 + challenge.Length, 8), steamId);
        return HMACSHA256.HashData(secret, msg);
    }

    private static X509Certificate2 CreateEphemeralSelfSignedTlsCertificate(Guid roomId)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=RimCoop-Room-{roomId:N}", ecdsa, HashAlgorithmName.SHA256);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7));
        // Export and reload as EphemeralKeySet/Exportable PKCS#12 so Windows SChannel SslStream can access the private key cleanly
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        cert.Dispose();
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.Exportable);
    }

    internal static async Task<byte[]> ReadExactAsync(Stream stream, int length, CancellationToken ct)
    {
        byte[] buf = new byte[length];
        int off = 0;
        while (off < length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(off, length - off), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Stream closed during secure room framing.");
            off += n;
        }
        return buf;
    }

    public void Dispose()
    {
        try { _acceptCts?.Cancel(); } catch { }
        try { _directListener?.Stop(); } catch { }
        try { _tlsListener?.Stop(); } catch { }
        if (_publishedLobbyId != 0)
            _steamBackend.UnpublishLobby(_publishedLobbyId);

        int[] ids;
        lock (_gate)
            ids = _peers.Keys.ToArray();
        for (int i = 0; i < ids.Length; i++)
            DisconnectPeer(ids[i]);

        _tlsCertificate.Dispose();
        _acceptCts?.Dispose();
    }
}

public sealed class SecureRoomClientConnector : IDisposable
{
    private const byte AuthMagic = 0xA6;
    private const byte AuthOk = 0x01;

    private readonly ISteamRoomRelayBackend _steamBackend;
    private readonly Guid _resumeKey;
    private readonly object _streamGate = new();
    private Stream? _activeStream;
    private StatefulFrameCodec? _encoder;
    private StatefulFrameCodec? _decoder;

    public string PlayerName { get; }
    public ModManifest LocalManifest { get; }
    public RoomConnectionMode? ActiveMode { get; private set; }
    public WelcomePayload? CurrentWelcome { get; private set; }
    public int ConnectionGeneration { get; private set; }

    public SecureRoomClientConnector(
        string playerName,
        ModManifest localManifest,
        ISteamRoomRelayBackend? steamBackend = null,
        Guid resumeKey = default)
    {
        PlayerName = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
        LocalManifest = localManifest ?? throw new ArgumentNullException(nameof(localManifest));
        _steamBackend = steamBackend ?? RuntimeSteamworksProbeBackend.Shared;
        _resumeKey = resumeKey == Guid.Empty ? Guid.NewGuid() : resumeKey;
    }

    public async Task<RoomConnectResult> ConnectViaInviteUriAsync(string inviteUri, ulong localSteamIdOverride = 0, CancellationToken ct = default)
    {
        if (!RoomInviteDescriptor.TryParseInviteUri(inviteUri, out var invite, out string err) || invite == null)
        {
            return new RoomConnectResult(
                false,
                RoomConnectionMode.DirectPlainTcp,
                RoomConnectFailureCode.IdentityVerificationFailed,
                err);
        }
        return await ConnectAsync(invite, localSteamIdOverride, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects strictly using the requested RoomConnectionMode.
    /// NEVER silently downgrades SteamRelay or EncryptedDirectTls to unencrypted DirectPlainTcp!
    /// </summary>
    public async Task<RoomConnectResult> ConnectAsync(
        RoomInviteDescriptor invite,
        ulong localSteamIdOverride = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invite);
        CloseCurrentStream();

        if (invite.ExpiresAtUnixMs > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > invite.ExpiresAtUnixMs)
        {
            return new RoomConnectResult(
                false,
                invite.Mode,
                RoomConnectFailureCode.IdentityVerificationFailed,
                "Room invite has expired; request a fresh invite from Host.");
        }

        Stream? rawStream = null;
        var encoder = new StatefulFrameCodec();
        var decoder = new StatefulFrameCodec();
        try
        {
            ulong claimedSteamId = localSteamIdOverride != 0 ? localSteamIdOverride : _steamBackend.LocalSteamId;

            if (invite.Mode == RoomConnectionMode.SteamRelay)
            {
                if (!_steamBackend.IsSteamAvailable)
                {
                    encoder.Dispose();
                    decoder.Dispose();
                    return new RoomConnectResult(
                        false,
                        invite.Mode,
                        RoomConnectFailureCode.SteamUnavailable,
                        "Steam is unavailable; cannot connect via Steam Relay (no automatic fallback to unencrypted direct mode).");
                }
                if (!_steamBackend.TryOpenRelayDuplex(invite.SteamLobbyId, invite.HostSteamId, claimedSteamId, out rawStream, out string relayErr) ||
                    rawStream == null)
                {
                    encoder.Dispose();
                    decoder.Dispose();
                    return new RoomConnectResult(
                        false,
                        invite.Mode,
                        RoomConnectFailureCode.RoomNotFoundOrClosed,
                        string.IsNullOrWhiteSpace(relayErr) ? "Steam Lobby or Relay session unavailable." : relayErr);
                }
            }
            else
            {
                if (!IPEndPoint.TryParse(invite.HostEndpoint, out var ep))
                {
                    encoder.Dispose();
                    decoder.Dispose();
                    return new RoomConnectResult(
                        false,
                        invite.Mode,
                        RoomConnectFailureCode.TransportConnectFailed,
                        $"Invalid direct host endpoint '{invite.HostEndpoint}'.");
                }

                var tcp = new TcpClient { NoDelay = true };
                try
                {
                    await tcp.ConnectAsync(ep.Address, ep.Port, ct).ConfigureAwait(false);
                    rawStream = tcp.GetStream();
                }
                catch (Exception ex)
                {
                    tcp.Dispose();
                    encoder.Dispose();
                    decoder.Dispose();
                    return new RoomConnectResult(
                        false,
                        invite.Mode,
                        RoomConnectFailureCode.TransportConnectFailed,
                        $"Direct TCP connection to {invite.HostEndpoint} failed: {ex.Message}");
                }
            }

            Stream activeStream = rawStream;
            if (invite.Mode == RoomConnectionMode.EncryptedDirectTls)
            {
                string expectedPin = invite.PinnedCertSha256Hex.Trim().ToUpperInvariant();
                bool pinFailed = false;
                var ssl = new SslStream(
                    rawStream,
                    leaveInnerStreamOpen: false,
                    (_, cert, _, _) =>
                    {
                        if (cert == null) { pinFailed = true; return false; }
                        string actualPin = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                        if (!CryptographicOperations.FixedTimeEquals(
                                Encoding.ASCII.GetBytes(actualPin),
                                Encoding.ASCII.GetBytes(expectedPin)))
                        {
                            pinFailed = true;
                            return false;
                        }
                        return true;
                    });

                try
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = $"RimCoop-Room-{invite.RoomId:N}",
                        EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12
                    }, ct).ConfigureAwait(false);
                    activeStream = ssl;
                }
                catch (Exception ex)
                {
                    ssl.Dispose();
                    encoder.Dispose();
                    decoder.Dispose();
                    return new RoomConnectResult(
                        false,
                        invite.Mode,
                        pinFailed ? RoomConnectFailureCode.TlsCertificatePinMismatch : RoomConnectFailureCode.TransportConnectFailed,
                        pinFailed
                            ? "TLS certificate SHA-256 pin mismatch; refused connection without downgrading."
                            : $"TLS handshake failed: {ex.Message}");
                }
            }

            // Mutual room-token & identity challenge-response
            byte[] challengeFrame = await SecureRoomHostGateway.ReadExactAsync(activeStream, 2 + 16 + 32, ct).ConfigureAwait(false);
            if (challengeFrame[0] != AuthMagic)
                throw new InvalidDataException("Invalid room auth header.");
            bool tokenRequired = challengeFrame[1] != 0;
            var serverRoomId = new Guid(challengeFrame.AsSpan(2, 16));
            if (serverRoomId != invite.RoomId)
            {
                activeStream.Dispose();
                encoder.Dispose();
                decoder.Dispose();
                return new RoomConnectResult(
                    false,
                    invite.Mode,
                    RoomConnectFailureCode.IdentityVerificationFailed,
                    "Connected host RoomId does not match invite.");
            }

            byte[] secretBytes = tokenRequired && invite.InviteTokenHex.Length == 64 && invite.InviteTokenHex.All(char.IsAsciiHexDigit)
                ? Convert.FromHexString(invite.InviteTokenHex)
                : new byte[32];
            byte[] mac = SecureRoomHostGateway.ComputeAuthHmac(secretBytes, serverRoomId, challengeFrame.AsSpan(18, 32), claimedSteamId);

            byte[] authResp = new byte[1 + 8 + 32];
            authResp[0] = AuthMagic;
            BinaryPrimitives.WriteUInt64LittleEndian(authResp.AsSpan(1, 8), claimedSteamId);
            mac.CopyTo(authResp.AsSpan(9, 32));
            await activeStream.WriteAsync(authResp, ct).ConfigureAwait(false);

            byte[] verdict = await SecureRoomHostGateway.ReadExactAsync(activeStream, 1, ct).ConfigureAwait(false);
            if (verdict[0] != AuthOk)
            {
                activeStream.Dispose();
                encoder.Dispose();
                decoder.Dispose();
                return new RoomConnectResult(
                    false,
                    invite.Mode,
                    RoomConnectFailureCode.IdentityVerificationFailed,
                    "Room token or Steam/player identity verification failed.");
            }

            // Run M1 Hello -> Welcome / Reject over the authenticated stream with fresh StatefulFrameCodec
            var hello = new HelloPayload(
                HandshakeCodec.CurrentProtocolVersion,
                Guid.NewGuid(),
                PlayerName,
                LocalManifest,
                _resumeKey);
            await SecureStreamFraming.WritePacketAsync(activeStream, PacketType.Hello, HandshakeCodec.EncodeHello(hello), encoder, ct).ConfigureAwait(false);

            var (replyType, replyPayload) = await SecureStreamFraming.ReadPacketAsync(activeStream, decoder, ct).ConfigureAwait(false);
            if (replyType == PacketType.Reject && HandshakeCodec.TryDecodeReject(replyPayload, out var rej) && rej != null)
            {
                activeStream.Dispose();
                encoder.Dispose();
                decoder.Dispose();
                return new RoomConnectResult(
                    false,
                    invite.Mode,
                    RoomConnectFailureCode.HandshakeRejected,
                    $"{rej.Reason}: {rej.Detail}");
            }

            if (replyType != PacketType.Welcome || !HandshakeCodec.TryDecodeWelcome(replyPayload, out var welcome) || welcome == null)
            {
                activeStream.Dispose();
                encoder.Dispose();
                decoder.Dispose();
                return new RoomConnectResult(
                    false,
                    invite.Mode,
                    RoomConnectFailureCode.HandshakeRejected,
                    "Malformed Welcome response from Host.");
            }

            _activeStream = activeStream;
            _encoder = encoder;
            _decoder = decoder;
            ActiveMode = invite.Mode;
            CurrentWelcome = welcome;
            ConnectionGeneration++;
            return new RoomConnectResult(
                true,
                invite.Mode,
                RoomConnectFailureCode.None,
                $"Connected via {invite.Mode} (gen={ConnectionGeneration}, peerId={welcome.AssignedPeerId}).",
                welcome,
                welcome.AssignedPeerId);
        }
        catch (Exception ex)
        {
            try { rawStream?.Dispose(); } catch { }
            encoder.Dispose();
            decoder.Dispose();
            return new RoomConnectResult(
                false,
                invite.Mode,
                RoomConnectFailureCode.TransportConnectFailed,
                $"Connection failed: {ex.Message}");
        }
    }

    public async Task<(PacketType Type, byte[] Payload)> ReceivePacketAsync(CancellationToken ct = default)
    {
        if (_activeStream == null || _decoder == null)
            throw new InvalidOperationException("Not connected.");
        return await SecureStreamFraming.ReadPacketAsync(_activeStream, _decoder, ct).ConfigureAwait(false);
    }

    public void CloseCurrentStream()
    {
        Stream? stream;
        StatefulFrameCodec? enc;
        StatefulFrameCodec? dec;
        lock (_streamGate)
        {
            stream = _activeStream;
            _activeStream = null;
            enc = _encoder;
            _encoder = null;
            dec = _decoder;
            _decoder = null;
            ActiveMode = null;
            CurrentWelcome = null;
        }
        try { stream?.Dispose(); } catch { }
        enc?.Dispose();
        dec?.Dispose();
    }

    public void Dispose() => CloseCurrentStream();
}

internal static class SecureStreamFraming
{
    public static async Task WritePacketAsync(Stream stream, PacketType type, ReadOnlyMemory<byte> payload, StatefulFrameCodec encoder, CancellationToken ct)
    {
        byte[] frame = encoder.Encode(type, payload.Span, out int wireBytes);
        await stream.WriteAsync(frame.AsMemory(0, wireBytes), ct).ConfigureAwait(false);
    }

    public static void WritePacketSync(Stream stream, PacketType type, ReadOnlySpan<byte> payload, StatefulFrameCodec encoder)
    {
        byte[] frame = encoder.Encode(type, payload, out int wireBytes);
        stream.Write(frame, 0, wireBytes);
    }

    public static async Task<(PacketType Type, byte[] Payload)> ReadPacketAsync(Stream stream, StatefulFrameCodec decoder, CancellationToken ct)
    {
        byte[] hdr = await SecureRoomHostGateway.ReadExactAsync(stream, FrameCodec.HeaderSize, ct).ConfigureAwait(false);
        int bodyLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4));
        if (bodyLen < 0 || bodyLen > FrameCodec.MaxRawPayloadBytes + 1024)
            throw new InvalidDataException($"Invalid RimCoop frame body length ({bodyLen}) on secure stream.");
        byte typeByte = hdr[4];
        var type = (PacketType)typeByte;
        if (!PacketDescriptor.TryGet(type, out _))
            throw new InvalidDataException($"Undefined RimCoop packet type ({typeByte}) on secure stream.");
        byte flags = hdr[5];
        FrameCodec.ValidateFlags(flags);
        byte[] body = bodyLen > 0 ? await SecureRoomHostGateway.ReadExactAsync(stream, bodyLen, ct).ConfigureAwait(false) : Array.Empty<byte>();
        byte[] raw = decoder.DecodeBody(flags, body);
        return (type, raw);
    }
}
