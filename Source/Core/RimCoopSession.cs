using System.Net;
using RimCoop.Mirror;
using RimCoop.Net;
using Verse;

namespace RimCoop.Core;

public enum RimCoopRole
{
    Off,
    Host,
    Client
}

public enum RimCoopTransportMode
{
    Steam = 0,
    DirectTcp = 1
}

public static class RimCoopSession
{
    static RimCoopSession()
    {
        PeerPermissionManager.Shared.PermissionsChanged += (id, permissions) =>
            _hostHandshake?.UpdatePermissions(id, (byte)permissions);
    }

    private static readonly object Gate = new();
    private static long _epochCounter;

    private static HostHandshakeCoordinator? _hostHandshake;
    private static ClientHandshakeCoordinator? _clientHandshake;
    private static ModManifest? _cachedLocalManifest;
    private static bool _hostNeedsDefsHash;
    private static bool _clientNeedsDefsHash;
    private static Guid _preservedClientResumeKey;
    private static string _preservedClientEndpoint = string.Empty;
    private static string _activeHostPassword = string.Empty;
    private static string _lastClientPassword = string.Empty;
    private static string _lastClientPasswordEndpoint = string.Empty;
    private static long _lastClientConnectInitiatedMs;
    public const long InFlightConnectDebounceMs = 3_000L;
    private static int _testSimulatedClientOutboundDelayMs;
    private static Task _testDelayedSendChain = Task.CompletedTask;
    private static readonly object TestDelayGate = new();
    private static bool _runInBackgroundOverridden;
    private static bool _restoreRunInBackgroundToFalse;

    public static RimCoopRole Role { get; private set; } = RimCoopRole.Off;
    public static RimCoopTransportMode ActiveTransportMode { get; private set; } = RimCoopTransportMode.Steam;
    public static StreamHostServer? HostServer { get; private set; }
    public static StreamClientConnection? ClientConnection { get; private set; }
    public static ulong ActiveSteamLobbyId => IsHost ? SteamRoomService.ActiveHostLobbyId : SteamRoomService.ActiveClientLobbyId;
    public static ulong LastSteamLobbyId { get; private set; }
    public static ulong LastSteamHostId { get; private set; }
    public static string LastSteamRoomLabel { get; private set; } = string.Empty;

    public static bool IsHost => Role == RimCoopRole.Host && HostServer != null;
    public static bool IsMirrorClient => Role == RimCoopRole.Client && ClientConnection != null;

    public static Guid ServerId => _hostHandshake?.ServerId ?? _clientHandshake?.CurrentWelcome?.ServerId ?? Guid.Empty;
    public static long HostEpoch => _hostHandshake?.HostEpoch ?? _clientHandshake?.CurrentWelcome?.HostEpoch ?? 0;

    internal static long RotateHostEpoch()
    {
        lock (Gate)
        {
            if (_hostHandshake == null) return 0;
            long candidate = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _epochCounter + 1);
            _epochCounter = _hostHandshake.RotateEpoch(candidate);
            return _epochCounter;
        }
    }
    public static int LocalPeerId => _clientHandshake?.CurrentWelcome?.AssignedPeerId ?? 0;
    public static int HostPort => HostServer?.Port ?? 0;
    public static int HostPeerCount => HostServer?.PeerCount ?? 0;
    public static int AuthenticatedPeerCount => _hostHandshake?.AuthenticatedCount ?? 0;
    public static bool IsHostPasswordProtected => _hostHandshake?.HasRoomPassword == true;
    public static string ActiveHostPassword
    {
        get { lock (Gate) return _activeHostPassword; }
    }

    public static void SetHostRoomPassword(string? password)
    {
        string clean = (password ?? string.Empty).Trim();
        if (clean.Length > HandshakeCodec.MaxRoomPasswordChars)
            clean = clean[..HandshakeCodec.MaxRoomPasswordChars];
        bool isSteamHost;
        lock (Gate)
        {
            _activeHostPassword = clean;
            _hostHandshake?.SetRoomPassword(clean);
            isSteamHost = IsHost && ActiveTransportMode == RimCoopTransportMode.Steam;
        }
        if (isSteamHost)
            SteamRoomService.UpdateHostLobbyLockState(clean.Length > 0);
    }

    public static ClientHandshakePhase ClientHandshakePhase => _clientHandshake?.Phase ?? ClientHandshakePhase.Disconnected;
    public static RejectPayload? LastReject => _clientHandshake?.LastReject;
    public static long ClientRttMs => _clientHandshake?.LastRttMs ?? 0;
    public static double ClientRttPreciseMs => _clientHandshake?.LastRttPreciseMs ?? 0.0;
    public static long ClientMainThreadLagMs => _clientHandshake?.LastMainThreadLagMs ?? 0;
    internal static bool SendImmediateClientPing() =>
        ClientConnection is { } conn && _clientHandshake is { } hs && hs.SendPingNow(conn, NetClock.NowMs);
    internal static string CurrentWelcomeManifestHash => _clientHandshake?.CurrentWelcome?.ManifestHash ?? string.Empty;
    internal static Guid CurrentClientResumeKey => _clientHandshake?.ResumeKey ?? _preservedClientResumeKey;
    internal static int TestSimulatedClientRttMs => Volatile.Read(ref _testSimulatedClientOutboundDelayMs) * 2;
    public static string ClientTargetEndpoint { get; private set; } = string.Empty;
    public static string LastClientHost { get; private set; } = string.Empty;
    public static int LastClientPort { get; private set; }
    public static bool IsClientAuthenticated => _clientHandshake is { IsAuthenticated: true } handshake &&
        ClientConnection is { InboxOverflowed: false } client && handshake.BoundGeneration == client.ActiveGeneration;
    public static bool IsClientConnected => ClientConnection?.IsConnected == true;

    public static string ClientStatus
    {
        get
        {
            if (_clientHandshake is { } ch)
            {
                if (ch.Phase == ClientHandshakePhase.Rejected && ch.LastReject is { } rej)
                    return $"Rejected ({rej.Reason})";
                if (ch.Phase == ClientHandshakePhase.Authenticated)
                    return $"Authenticated ({ch.LastRttMs} ms)";
                if (ch.Phase == ClientHandshakePhase.WaitingWelcome)
                    return "Handshaking...";
            }
            return ClientConnection?.StatusText ?? "Disconnected";
        }
    }

    // M2 / M3 / M4 main-thread dispatch hooks (invoked from TickNetwork on Unity main thread).
    public static event Action<AuthenticatedPeer>? HostPeerAuthenticated;
    public static event Action<int, RejectPayload>? HostPeerRejected;
    public static event Action<int>? HostPeerDisconnected;
    public static event Action<AuthenticatedPeer, IncomingPacket>? HostPacketReceived;

    internal static event Action? NetworkPumped;

    public static event Action<WelcomePayload>? ClientAuthenticated;
    public static event Action<RejectPayload>? ClientRejected;
    public static event Action<int>? ClientDisconnected;
    public static event Action<WelcomePayload, IncomingPacket>? ClientPacketReceived;

    public static ModManifest CaptureLocalModManifest()
    {
        bool canCaptureDefs = PlayDataLoader.Loaded && UnityData.IsInMainThread;
        lock (Gate)
        {
            if (_cachedLocalManifest != null)
            {
                if (!string.IsNullOrEmpty(_cachedLocalManifest.DefsHash) || !canCaptureDefs)
                    return _cachedLocalManifest;
                string refreshedDefsHash = ManifestScan.CaptureLocalDefsHash();
                _cachedLocalManifest = _cachedLocalManifest.WithDefsHash(refreshedDefsHash);
                return _cachedLocalManifest;
            }
        }

        string gameVersion = RimWorld.VersionControl.CurrentVersionStringWithRev ?? string.Empty;
        var running = LoadedModManager.RunningModsListForReading;
        var mods = new List<ModEntry>(running?.Count ?? 0);
        if (running != null)
        {
            foreach (var mod in running)
            {
                if (mod == null) continue;
                string[] folders = mod.foldersToLoadDescendingOrder?.ToArray() ?? [mod.RootDir];
                Guid[] modules = mod.assemblies?.loadedAssemblies != null
                    ? mod.assemblies.loadedAssemblies.Select(a => a.ManifestModule.ModuleVersionId).ToArray()
                    : Array.Empty<Guid>();
                var source = new PackageSource(mod.PackageId ?? string.Empty, mod.Name ?? string.Empty, mod.RootDir, folders, modules);
                mods.Add(PackageContentStamp.MeasureFast(source));
            }
        }
        string defsHash = canCaptureDefs
            ? ManifestScan.CaptureLocalDefsHash()
            : string.Empty;
        var manifest = new ModManifest(gameVersion, mods, defsHash);
        lock (Gate)
        {
            _cachedLocalManifest ??= manifest;
            return _cachedLocalManifest;
        }
    }

    internal static void InvalidateManifestCache()
    {
        lock (Gate)
        {
            _cachedLocalManifest = null;
        }
    }

    private static string? _localPlayerNameOverride;

    public static string LocalPlayerName => GetLocalPlayerName();

    public static void SetLocalPlayerNameOverride(string? name)
    {
        string? clean = string.IsNullOrWhiteSpace(name)
            ? null
            : PackageContentStamp.TruncateUtf8(name.Trim(), HandshakeCodec.MaxPlayerNameBytes);
        if (string.Equals(_localPlayerNameOverride, clean, StringComparison.Ordinal))
            return;
        _localPlayerNameOverride = clean;
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    public static void ClearLocalPlayerNameOverride()
    {
        if (_localPlayerNameOverride == null)
            return;
        _localPlayerNameOverride = null;
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    public static string NormalizePlayerName(string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            string trimmed = PackageContentStamp.TruncateUtf8(candidate.Trim(), HandshakeCodec.MaxPlayerNameBytes);
            if (trimmed.Length > 0)
                return trimmed;
        }
        string env = string.IsNullOrWhiteSpace(Environment.UserName) ? "Player" : Environment.UserName.Trim();
        return PackageContentStamp.TruncateUtf8(env, HandshakeCodec.MaxPlayerNameBytes);
    }

    private static string GetLocalPlayerName()
    {
        if (!string.IsNullOrWhiteSpace(_localPlayerNameOverride))
            return _localPlayerNameOverride!;
        return NormalizePlayerName(UI.RimCoopMod.Settings?.PlayerName);
    }

    internal static void ClearPreservedClientResumeState()
    {
        lock (Gate)
        {
            _preservedClientResumeKey = Guid.Empty;
            _preservedClientEndpoint = string.Empty;
        }
    }

    internal static void SetTestSimulatedClientRttMs(int simulatedRttMs)
    {
        int clampedRtt = Math.Clamp(simulatedRttMs, 0, 1_000);
        Volatile.Write(ref _testSimulatedClientOutboundDelayMs, clampedRtt / 2);
    }

    public static void StartHost(int port, bool loopbackOnly = false, string? roomPassword = null)
    {
        lock (Gate)
        {
            _preservedClientResumeKey = Guid.Empty;
            _preservedClientEndpoint = string.Empty;
            StopAllLocked(preserveClientMirrorResume: false);
            try
            {
                string cleanPassword = (roomPassword ?? string.Empty).Trim();
                if (cleanPassword.Length > HandshakeCodec.MaxRoomPasswordChars)
                    cleanPassword = cleanPassword[..HandshakeCodec.MaxRoomPasswordChars];

                var manifest = CaptureLocalModManifest();
                var bindAddr = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
                HostServer = new StreamHostServer(port, bindAddr);

                var serverId = Guid.NewGuid();
                long epoch = NextHostEpoch();
                _hostNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new HostHandshakeCoordinator(serverId, epoch, manifest, roomPassword: cleanPassword);
                coordinator.PeerAuthenticated += OnHostPeerAuthenticated;
                coordinator.PeerFirstRttMeasured += OnHostPeerFirstRttMeasured;
                coordinator.PeerRejected += OnHostPeerRejected;
                coordinator.PeerDisconnected += OnHostPeerDisconnected;
                coordinator.PacketReceived += OnHostPacketReceived;

                _hostHandshake = coordinator;
                _activeHostPassword = cleanPassword;
                ActiveTransportMode = RimCoopTransportMode.DirectTcp;
                Role = RimCoopRole.Host;
                Log.Message($"[RimCoop] Host started on {bindAddr}:{HostServer.Port} (epoch={epoch}, locked={coordinator.HasRoomPassword}, mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked(preserveClientMirrorResume: false);
                throw;
            }
        }
    }

    public static void StartSteamHost(
        string roomTitle = "",
        SteamLobbyVisibility visibility = SteamLobbyVisibility.FriendsOnly,
        int maxPlayers = 8,
        bool alsoListenTcp = false,
        int tcpPort = 0,
        bool loopbackOnly = false,
        string? roomPassword = null)
    {
        lock (Gate)
        {
            _preservedClientResumeKey = Guid.Empty;
            _preservedClientEndpoint = string.Empty;
            StopAllLocked(preserveClientMirrorResume: false);
            try
            {
                if (!SteamRoomService.IsSteamAvailable)
                    throw new InvalidOperationException("Steam is not running or not signed in.");

                string cleanPassword = (roomPassword ?? string.Empty).Trim();
                if (cleanPassword.Length > HandshakeCodec.MaxRoomPasswordChars)
                    cleanPassword = cleanPassword[..HandshakeCodec.MaxRoomPasswordChars];

                var manifest = CaptureLocalModManifest();
                var bindAddr = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
                var server = new StreamHostServer(startTcpListener: alsoListenTcp, port: tcpPort, bindAddress: bindAddr);
                HostServer = server;

                var serverId = Guid.NewGuid();
                long epoch = NextHostEpoch();
                _hostNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new HostHandshakeCoordinator(serverId, epoch, manifest, roomPassword: cleanPassword);
                coordinator.PeerAuthenticated += OnHostPeerAuthenticated;
                coordinator.PeerFirstRttMeasured += OnHostPeerFirstRttMeasured;
                coordinator.PeerRejected += OnHostPeerRejected;
                coordinator.PeerDisconnected += OnHostPeerDisconnected;
                coordinator.PacketReceived += OnHostPacketReceived;

                string effectiveTitle = string.IsNullOrWhiteSpace(roomTitle)
                    ? LocalPlayerName
                    : roomTitle.Trim();

                if (!SteamRoomService.TryStartHost(
                        serverId,
                        effectiveTitle,
                        manifest.GameVersion,
                        manifest.FingerprintHex,
                        manifest.ActiveMods.Count,
                        maxPlayers,
                        visibility,
                        (steamStream, remoteSteamId) =>
                        {
                            int acceptedId = server.AcceptExternalStream(steamStream, () => steamStream.IsOpen, remoteSteamId);
                            if (acceptedId <= 0)
                                steamStream.Dispose();
                        },
                        out string failure,
                        hasPassword: coordinator.HasRoomPassword))
                {
                    throw new InvalidOperationException(failure);
                }

                _hostHandshake = coordinator;
                _activeHostPassword = cleanPassword;
                ActiveTransportMode = RimCoopTransportMode.Steam;
                Role = RimCoopRole.Host;
                Log.Message($"[RimCoop] Steam host started (visibility={visibility}, maxPlayers={maxPlayers}, locked={coordinator.HasRoomPassword}, epoch={epoch}, mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked(preserveClientMirrorResume: false);
                throw;
            }
        }
    }

    public static void StartSteamClientByLobby(ulong lobbyId, string? roomLabel = null, string? roomPassword = null)
    {
        if (lobbyId == 0)
            throw new ArgumentOutOfRangeException(nameof(lobbyId), "Lobby ID must be non-zero.");
        string label = string.IsNullOrWhiteSpace(roomLabel) ? $"Steam {lobbyId}" : roomLabel.Trim();
        StartSteamClientCore($"steam:{lobbyId}", label, lobbyId, hostSteamId: 0, roomPassword,
            async ct =>
            {
                var (stream, ownerId, resolvedLabel) = await SteamRoomService.ConnectToLobbyAsync(lobbyId, ct).ConfigureAwait(false);
                LastSteamHostId = ownerId;
                if (!string.IsNullOrWhiteSpace(resolvedLabel))
                    LastSteamRoomLabel = resolvedLabel;
                return (stream, () => stream.IsOpen, resolvedLabel);
            });
    }

    public static void StartSteamClientByHostId(ulong hostSteamId, string? roomLabel = null, string? roomPassword = null)
    {
        if (hostSteamId == 0)
            throw new ArgumentOutOfRangeException(nameof(hostSteamId), "Host Steam ID must be non-zero.");
        string label = string.IsNullOrWhiteSpace(roomLabel) ? $"Steam {hostSteamId}" : roomLabel.Trim();
        StartSteamClientCore($"steamid:{hostSteamId}", label, lobbyId: 0, hostSteamId, roomPassword,
            async ct =>
            {
                var (stream, resolvedOwner, resolvedLabel) = await SteamRoomService.ConnectToHostSteamIdAsync(hostSteamId, ct).ConfigureAwait(false);
                LastSteamHostId = resolvedOwner;
                return (stream, () => stream.IsOpen, resolvedLabel);
            });
    }

    private static string ResolveClientJoinPasswordLocked(string targetEndpoint, string? explicitPassword)
    {
        if (explicitPassword != null)
        {
            string clean = explicitPassword.Trim();
            if (clean.Length > HandshakeCodec.MaxRoomPasswordChars)
                clean = clean[..HandshakeCodec.MaxRoomPasswordChars];
            _lastClientPassword = clean;
            _lastClientPasswordEndpoint = targetEndpoint;
            return clean;
        }
        if (string.Equals(_lastClientPasswordEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase))
            return _lastClientPassword;
        return string.Empty;
    }

    private static void StartSteamClientCore(
        string targetEndpoint,
        string roomLabel,
        ulong lobbyId,
        ulong hostSteamId,
        string? roomPassword,
        Func<CancellationToken, Task<(Stream Stream, Func<bool>? IsConnected, string ConnectedLabel)>> connector)
    {
        lock (Gate)
        {
            if (!SteamRoomService.IsSteamAvailable)
                throw new InvalidOperationException("Steam is not running or not signed in.");

            long nowMs = NetClock.NowMs;
            if (roomPassword == null && ShouldIgnoreDuplicateInFlightConnectLocked(targetEndpoint, nowMs))
                return;

            string effectivePassword = ResolveClientJoinPasswordLocked(targetEndpoint, roomPassword);

            bool sameMirrorSessionEndpoint =
                MirrorWorldBootstrap.IsCurrentGameMirror &&
                _preservedClientResumeKey != Guid.Empty &&
                string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase);

            if (!sameMirrorSessionEndpoint && Role == RimCoopRole.Off)
                Sync.ShortDisconnectReplayService.Shared.ClearClientState();

            StopAllLocked(preserveClientMirrorResume: sameMirrorSessionEndpoint || (Role == RimCoopRole.Client &&
                MirrorWorldBootstrap.IsCurrentGameMirror &&
                string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase)));

            try
            {
                bool reuseResumeKey =
                    MirrorWorldBootstrap.IsCurrentGameMirror &&
                    _preservedClientResumeKey != Guid.Empty &&
                    string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase);
                Guid resumeKey = reuseResumeKey ? _preservedClientResumeKey : Guid.NewGuid();

                var manifest = CaptureLocalModManifest();
                _clientNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new ClientHandshakeCoordinator(
                    manifest,
                    GetLocalPlayerName(),
                    resumeKey: resumeKey,
                    roomPassword: effectivePassword);
                coordinator.Authenticated += OnClientAuthenticated;
                coordinator.Rejected += OnClientRejected;
                coordinator.Disconnected += OnClientDisconnected;
                coordinator.PacketReceived += OnClientPacketReceived;

                _clientHandshake = coordinator;
                _preservedClientResumeKey = resumeKey;
                _preservedClientEndpoint = targetEndpoint;
                ClientConnection = new StreamClientConnection(roomLabel, connector);
                ClientTargetEndpoint = targetEndpoint;
                LastSteamLobbyId = lobbyId;
                LastSteamHostId = hostSteamId;
                LastSteamRoomLabel = roomLabel;
                ActiveTransportMode = RimCoopTransportMode.Steam;
                Role = RimCoopRole.Client;
                _lastClientConnectInitiatedMs = nowMs;
                Log.Message($"[RimCoop] Connecting via Steam ({targetEndpoint}, mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked(preserveClientMirrorResume: false);
                throw;
            }
        }
    }

    public static void StartClient(string host, int port, string? roomPassword = null)
    {
        lock (Gate)
        {
            string trimmedHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            string targetEndpoint = $"{trimmedHost}:{port}";
            long nowMs = NetClock.NowMs;
            if (roomPassword == null && ShouldIgnoreDuplicateInFlightConnectLocked(targetEndpoint, nowMs))
                return;

            string effectivePassword = ResolveClientJoinPasswordLocked(targetEndpoint, roomPassword);

            bool sameMirrorSessionEndpoint =
                MirrorWorldBootstrap.IsCurrentGameMirror &&
                _preservedClientResumeKey != Guid.Empty &&
                string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase);

            if (!sameMirrorSessionEndpoint && Role == RimCoopRole.Off)
            {
                Sync.ShortDisconnectReplayService.Shared.ClearClientState();
            }

            StopAllLocked(preserveClientMirrorResume: sameMirrorSessionEndpoint || (Role == RimCoopRole.Client &&
                MirrorWorldBootstrap.IsCurrentGameMirror &&
                string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase)));

            try
            {
                bool reuseResumeKey =
                    MirrorWorldBootstrap.IsCurrentGameMirror &&
                    _preservedClientResumeKey != Guid.Empty &&
                    string.Equals(_preservedClientEndpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase);
                Guid resumeKey = reuseResumeKey ? _preservedClientResumeKey : Guid.NewGuid();

                var manifest = CaptureLocalModManifest();
                _clientNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new ClientHandshakeCoordinator(
                    manifest,
                    GetLocalPlayerName(),
                    resumeKey: resumeKey,
                    roomPassword: effectivePassword);
                coordinator.Authenticated += OnClientAuthenticated;
                coordinator.Rejected += OnClientRejected;
                coordinator.Disconnected += OnClientDisconnected;
                coordinator.PacketReceived += OnClientPacketReceived;

                _clientHandshake = coordinator;
                _preservedClientResumeKey = resumeKey;
                _preservedClientEndpoint = targetEndpoint;
                ClientConnection = new StreamClientConnection(trimmedHost, port);
                ClientTargetEndpoint = targetEndpoint;
                LastClientHost = trimmedHost;
                LastClientPort = port;
                ActiveTransportMode = RimCoopTransportMode.DirectTcp;
                Role = RimCoopRole.Client;
                _lastClientConnectInitiatedMs = nowMs;
                Log.Message($"[RimCoop] Connecting to {trimmedHost}:{port} (mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked(preserveClientMirrorResume: false);
                throw;
            }
        }
    }

    public static bool TrySendToPeer(int peerId, PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        var server = HostServer;
        var handshake = _hostHandshake;
        if (server == null || handshake == null || !handshake.TryGetAuthenticatedPeer(peerId, out _))
            return false;
        return server.TrySendToPeer(peerId, type, payload, dropIfFull);
    }

    public static bool TrySendToHost(PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        var client = ClientConnection;
        var handshake = _clientHandshake;
        if (client == null || handshake == null || !IsClientAuthenticated ||
            (PacketDescriptor.RequiresMirrorReady(type) && !MirrorWorldBootstrap.IsMirrorWorldReady))
            return false;
        int generation = handshake.BoundGeneration;
        int outboundDelayMs = Volatile.Read(ref _testSimulatedClientOutboundDelayMs);
        if (outboundDelayMs > 0 &&
            type is PacketType.ClientCommand or PacketType.DesignatorInvoke or PacketType.ColonyStateAction
                or PacketType.GizmoInvoke or PacketType.FloatMenuInvoke or PacketType.CustomModSync)
        {
            if (client.ActiveGeneration != generation || client.InboxOverflowed)
                return false;
            byte[] copy = payload.ToArray();
            lock (TestDelayGate)
            {
                _testDelayedSendChain = _testDelayedSendChain.ContinueWith(async _ =>
                {
                    await Task.Delay(outboundDelayMs).ConfigureAwait(false);
                    client.TrySendOn(generation, type, copy, dropIfFull);
                }, TaskScheduler.Default).Unwrap();
            }
            return true;
        }
        return client.TrySendOn(generation, type, payload, dropIfFull);
    }

    public static IReadOnlyList<AuthenticatedPeer> GetAuthenticatedPeersSnapshot()
    {
        return _hostHandshake?.GetAuthenticatedPeersSnapshot() ?? Array.Empty<AuthenticatedPeer>();
    }

    internal static bool HasResumeApproval(AuthenticatedPeer peer) => _hostHandshake?.HasResumeApproval(peer) == true;

    internal static void RememberApproval(AuthenticatedPeer peer) => _hostHandshake?.RememberApproval(peer, (byte)PeerPermissionManager.Shared.GetPermissions(peer.PeerId));

    internal static void ClearResumeApprovals() => _hostHandshake?.ClearResumeApprovals();

    public static void StopAll()
    {
        lock (Gate)
        {
            StopAllLocked();
        }
    }

    public static double LastNetworkPumpMs { get; private set; }

    public static void TickNetwork()
    {
        if (!PlayDataLoader.Loaded)
            return;

        Sync.ThingScribeSerializer.ScribeSaveObservedHook ??= FrameHitchMonitor.RecordScribeSave;
        Sync.ThingScribeSerializer.ScribeLoadObservedHook ??= FrameHitchMonitor.RecordScribeLoad;
        SyncRunInBackgroundPolicy();
        EnsureLoadedDefsHashes();
        SteamRoomService.Pump();
        Mirror.TolerantMirrorScribePatches.PumpGraphicRecovery();

        long nowMs = NetClock.NowMs;

        long pumpStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        using var lookup = Role == RimCoopRole.Off ? null : EntityLookup.BeginBatch();
        var server = HostServer;
        var hostHandshake = _hostHandshake;
        if (server != null)
        {
            server.Stats.TickWindow();
            hostHandshake?.Pump(server, nowMs);
        }

        var client = ClientConnection;
        var clientHandshake = _clientHandshake;
        if (client != null && !MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            client.Stats.TickWindow();
            clientHandshake?.Pump(client, nowMs);
        }
        if (Role != RimCoopRole.Off && !MirrorWorldBootstrap.IsMirrorWorldLoading)
            NetworkPumped?.Invoke();
        LastNetworkPumpMs = System.Diagnostics.Stopwatch.GetElapsedTime(pumpStarted).TotalMilliseconds;
        FrameHitchMonitor.RecordNetworkPump(LastNetworkPumpMs);
    }

    private static void SyncRunInBackgroundPolicy()
    {
        if (!UnityData.IsInMainThread)
            return;
        try
        {
            bool sessionActive = Role != RimCoopRole.Off;
            if (sessionActive)
            {
                if (!UnityEngine.Application.runInBackground)
                {
                    if (!_runInBackgroundOverridden)
                    {
                        _runInBackgroundOverridden = true;
                        _restoreRunInBackgroundToFalse = true;
                    }
                    UnityEngine.Application.runInBackground = true;
                }
            }
            else if (_runInBackgroundOverridden)
            {
                _runInBackgroundOverridden = false;
                if (_restoreRunInBackgroundToFalse && !Prefs.RunInBackground)
                    UnityEngine.Application.runInBackground = false;
                _restoreRunInBackgroundToFalse = false;
            }
        }
        catch
        {
        }
    }

    private static void EnsureLoadedDefsHashes()
    {
        if (!_hostNeedsDefsHash && !_clientNeedsDefsHash)
            return;
        if (!UnityData.IsInMainThread || !PlayDataLoader.Loaded)
            return;

        string defsHash = CaptureLocalModManifest().DefsHash;
        lock (Gate)
        {
            if (_hostNeedsDefsHash && _hostHandshake != null)
            {
                _hostHandshake.UpdateHostDefsHash(defsHash);
                _hostNeedsDefsHash = false;
            }
            if (_clientNeedsDefsHash && _clientHandshake != null)
            {
                _clientHandshake.UpdateLocalDefsHash(defsHash);
                _clientNeedsDefsHash = false;
            }
        }
    }

    private static long NextHostEpoch()
    {
        long candidate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (candidate <= _epochCounter) candidate = _epochCounter + 1;
        _epochCounter = candidate;
        return candidate;
    }

    public static bool KickPeer(int peerId)
    {
        if (!IsHost || HostServer == null) return false;
        _hostHandshake?.RevokeResumeApproval(peerId);
        PeerPermissionManager.Shared.RemovePeer(peerId);
        HostServer.DisconnectPeer(peerId);
        Log.Message($"[RimCoop] Host kicked peer {peerId}.");
        return true;
    }

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        var permissions = _hostHandshake?.ApprovedPermissions(peer);
        PeerPermissionManager.Shared.RegisterPeer(peer.PeerId,
            permissions.HasValue ? (PeerPermissions)permissions.Value : PeerPermissions.Default);
        Sync.CoopPresenceManager.NotifyRosterChanged();
        Log.Message($"[RimCoop] Peer {peer.PeerId} authenticated (nonce={peer.ClientNonce:N}).");
        Log.Message($"[RimCoop.ModCompat] peer={peer.PeerId} handshake={peer.Compatibility.Summary} " +
            $"hostFp={_hostHandshake?.HostManifest.FingerprintHex} clientFp={peer.Manifest?.FingerprintHex}");
        HostPeerAuthenticated?.Invoke(peer);
    }

    private static void OnHostPeerFirstRttMeasured(AuthenticatedPeer _)
    {
        Sync.CoopPresenceManager.NotifyRosterChanged();
    }

    private static void OnHostPeerRejected(int peerId, RejectPayload reject)
    {
        Log.Warning($"[RimCoop] Rejected peer {peerId}: {reject.Reason} - {reject.Detail}");
        HostPeerRejected?.Invoke(peerId, reject);
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        bool wasReady = MirrorWorldBootstrap.IsPeerReady(peerId);
        bool hadActiveTrade = Commands.ColonyStateSync.HasActivePeerTrade(peerId);
        Sync.ShortDisconnectReplayService.Shared.NotifyHostPeerDisconnecting(
            peerId,
            wasReady,
            hadActiveTrade,
            Environment.TickCount64);
        PeerPermissionManager.Shared.RemovePeer(peerId);
        Sync.CoopPresenceManager.RemovePeer(peerId);
        Sync.CoopPresenceManager.NotifyRosterChanged();
        Log.Message($"[RimCoop] Peer {peerId} disconnected (wasReady={wasReady}, activeTrade={hadActiveTrade}, interruptedUnresolvedTradeAtDisconnect={hadActiveTrade}).");
        HostPeerDisconnected?.Invoke(peerId);
    }

    private static void OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet)
    {
        if (packet.Type == PacketType.WorldSnapshotReady)
            MirrorWorldBootstrap.HandleSnapshotReady(peer.PeerId, packet.Payload);
        else if (packet.Type == PacketType.ReplayResumeSync ||
                 MirrorWorldBootstrap.CanControl(peer.PeerId) ||
                 (MirrorWorldBootstrap.HasSnapshotSession(peer.PeerId) && packet.Type is PacketType.ClientCommand or PacketType.CommandAck or PacketType.TradeExecuteRequest))
            HostPacketReceived?.Invoke(peer, packet);
    }

    private static void OnClientAuthenticated(WelcomePayload welcome)
    {
        Log.Message($"[RimCoop] Handshake accepted by host (epoch={welcome.HostEpoch}, peerId={welcome.AssignedPeerId}).");
        ClientAuthenticated?.Invoke(welcome);
    }

    private static void OnClientRejected(RejectPayload reject)
    {
        Log.Warning($"[RimCoop] Rejected by host: {reject.Reason} - {reject.Detail}");
        ClientRejected?.Invoke(reject);
    }

    private static void OnClientDisconnected(int generation)
    {
        MirrorWorldBootstrap.NotifyClientDisconnectingBeforeReset(Environment.TickCount64);
        Log.Message($"[RimCoop] Disconnected from host (gen={generation}).");
        ClientDisconnected?.Invoke(generation);
    }

    private static void OnClientPacketReceived(WelcomePayload welcome, IncomingPacket packet)
    {
        if (!MirrorWorldBootstrap.TryDeferWorldUpdate(packet))
            ClientPacketReceived?.Invoke(welcome, packet);
    }

    internal static void ReplayWorldUpdate(IncomingPacket packet)
    {
        if (IsClientAuthenticated && _clientHandshake?.CurrentWelcome is { } welcome)
            ClientPacketReceived?.Invoke(welcome, packet);
    }

    internal static bool ShouldIgnoreDuplicateInFlightConnect(
        RimCoopRole currentRole,
        bool hasReject,
        bool isClientConnected,
        string? currentStatusText,
        string? currentTargetEndpoint,
        string requestedTargetEndpoint,
        long lastInitiatedMs,
        long nowMs)
    {
        if (currentRole != RimCoopRole.Client || hasReject || isClientConnected)
            return false;
        if (string.IsNullOrEmpty(currentTargetEndpoint) ||
            !string.Equals(currentTargetEndpoint, requestedTargetEndpoint, StringComparison.OrdinalIgnoreCase))
            return false;
        if (lastInitiatedMs <= 0 || nowMs < lastInitiatedMs || nowMs - lastInitiatedMs >= InFlightConnectDebounceMs)
            return false;
        return currentStatusText != null && currentStatusText.StartsWith("Connecting", StringComparison.Ordinal);
    }

    private static bool ShouldIgnoreDuplicateInFlightConnectLocked(string targetEndpoint, long nowMs) =>
        ClientConnection is { } conn &&
        ShouldIgnoreDuplicateInFlightConnect(
            Role,
            hasReject: LastReject != null,
            isClientConnected: conn.IsConnected,
            currentStatusText: conn.StatusText,
            currentTargetEndpoint: ClientTargetEndpoint,
            requestedTargetEndpoint: targetEndpoint,
            lastInitiatedMs: _lastClientConnectInitiatedMs,
            nowMs: nowMs);

    private static void StopAllLocked(bool preserveClientMirrorResume = true)
    {
        _lastClientConnectInitiatedMs = 0;
        _hostNeedsDefsHash = false;
        _clientNeedsDefsHash = false;
        _activeHostPassword = string.Empty;

        bool wasClient = Role == RimCoopRole.Client;
        if (wasClient && preserveClientMirrorResume && !Sync.ShortDisconnectReplayService.Shared.HasResumableClientTicket)
        {
            MirrorWorldBootstrap.NotifyClientDisconnectingBeforeReset(Environment.TickCount64);
        }

        bool keepClientMirrorResume =
            preserveClientMirrorResume &&
            MirrorWorldBootstrap.IsCurrentGameMirror &&
            Sync.ShortDisconnectReplayService.Shared.HasResumableClientTicket;

        if (keepClientMirrorResume)
        {
            if (_clientHandshake != null)
                _preservedClientResumeKey = _clientHandshake.ResumeKey;
            if (!string.IsNullOrEmpty(ClientTargetEndpoint))
                _preservedClientEndpoint = ClientTargetEndpoint;
            Commands.CommandSessionBridge.SuspendClientForResume();
            PeerPermissionManager.Shared.Reset();
            Sync.MirrorSyncRuntime.SuspendClientForResume();
            MirrorWorldBootstrap.SuspendClientForResume();
        }
        else
        {
            if (!preserveClientMirrorResume || !MirrorWorldBootstrap.IsCurrentGameMirror)
            {
                _preservedClientResumeKey = Guid.Empty;
                _preservedClientEndpoint = string.Empty;
            }
            Commands.CommandSessionBridge.ResetSession();
            PeerPermissionManager.Shared.Reset();
            Sync.MirrorSyncRuntime.ResetAll();
            MirrorWorldBootstrap.ResetSession();
        }

        if (_hostHandshake != null)
        {
            _hostHandshake.PeerAuthenticated -= OnHostPeerAuthenticated;
            _hostHandshake.PeerFirstRttMeasured -= OnHostPeerFirstRttMeasured;
            _hostHandshake.PeerRejected -= OnHostPeerRejected;
            _hostHandshake.PeerDisconnected -= OnHostPeerDisconnected;
            _hostHandshake.PacketReceived -= OnHostPacketReceived;
            _hostHandshake = null;
        }
        if (_clientHandshake != null)
        {
            _clientHandshake.Authenticated -= OnClientAuthenticated;
            _clientHandshake.Rejected -= OnClientRejected;
            _clientHandshake.Disconnected -= OnClientDisconnected;
            _clientHandshake.PacketReceived -= OnClientPacketReceived;
            _clientHandshake = null;
        }
        if (HostServer != null)
        {
            SteamRoomService.StopHost();
            HostServer.Dispose();
            HostServer = null;
        }
        else if (SteamRoomService.IsHostingLobby)
        {
            SteamRoomService.StopHost();
        }
        if (ClientConnection != null)
        {
            if (!keepClientMirrorResume)
                SteamRoomService.LeaveClientLobby();
            ClientConnection.Dispose();
            ClientConnection = null;
        }
        ClientTargetEndpoint = string.Empty;
        Role = RimCoopRole.Off;
    }
}
