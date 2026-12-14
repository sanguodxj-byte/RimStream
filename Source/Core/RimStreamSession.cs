using System.Net;
using RimStream.Mirror;
using RimStream.Net;
using Verse;

namespace RimStream.Core;

public enum RimStreamRole
{
    Off,
    Host,
    Client
}

public static class RimStreamSession
{
    static RimStreamSession()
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

    public static RimStreamRole Role { get; private set; } = RimStreamRole.Off;
    public static StreamHostServer? HostServer { get; private set; }
    public static StreamClientConnection? ClientConnection { get; private set; }

    public static bool IsHost => Role == RimStreamRole.Host && HostServer != null;
    public static bool IsMirrorClient => Role == RimStreamRole.Client && ClientConnection != null;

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
    public static ClientHandshakePhase ClientHandshakePhase => _clientHandshake?.Phase ?? ClientHandshakePhase.Disconnected;
    public static RejectPayload? LastReject => _clientHandshake?.LastReject;
    public static long ClientRttMs => _clientHandshake?.LastRttMs ?? 0;
    public static string ClientTargetEndpoint { get; private set; } = string.Empty;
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

    public static string LocalPlayerName => GetLocalPlayerName();

    private static string GetLocalPlayerName()
    {
        string raw = string.IsNullOrWhiteSpace(Environment.UserName) ? "Player" : Environment.UserName.Trim();
        return PackageContentStamp.TruncateUtf8(raw, HandshakeCodec.MaxPlayerNameBytes);
    }

    public static void StartHost(int port, bool loopbackOnly = false)
    {
        lock (Gate)
        {
            StopAllLocked();
            try
            {
                var manifest = CaptureLocalModManifest();
                var bindAddr = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
                HostServer = new StreamHostServer(port, bindAddr);

                var serverId = Guid.NewGuid();
                long epoch = NextHostEpoch();
                _hostNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new HostHandshakeCoordinator(serverId, epoch, manifest);
                coordinator.PeerAuthenticated += OnHostPeerAuthenticated;
                coordinator.PeerRejected += OnHostPeerRejected;
                coordinator.PeerDisconnected += OnHostPeerDisconnected;
                coordinator.PacketReceived += OnHostPacketReceived;

                _hostHandshake = coordinator;
                Role = RimStreamRole.Host;
                Log.Message($"[RimStream] Host started on {bindAddr}:{HostServer.Port} (epoch={epoch}, mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked();
                throw;
            }
        }
    }

    public static void StartClient(string host, int port)
    {
        lock (Gate)
        {
            StopAllLocked();
            try
            {
                string trimmedHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
                var manifest = CaptureLocalModManifest();
                _clientNeedsDefsHash = string.IsNullOrEmpty(manifest.DefsHash);
                var coordinator = new ClientHandshakeCoordinator(manifest, GetLocalPlayerName());
                coordinator.Authenticated += OnClientAuthenticated;
                coordinator.Rejected += OnClientRejected;
                coordinator.Disconnected += OnClientDisconnected;
                coordinator.PacketReceived += OnClientPacketReceived;

                _clientHandshake = coordinator;
                ClientConnection = new StreamClientConnection(trimmedHost, port);
                ClientTargetEndpoint = $"{trimmedHost}:{port}";
                Role = RimStreamRole.Client;
                Log.Message($"[RimStream] Connecting to {trimmedHost}:{port} (mods={manifest.ActiveMods.Count}, fp={manifest.FingerprintHex[..12]}).");
            }
            catch
            {
                StopAllLocked();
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
        return client.TrySendOn(handshake.BoundGeneration, type, payload, dropIfFull);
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

    public static void TickNetwork()
    {
        if (!PlayDataLoader.Loaded)
            return;

        EnsureLoadedDefsHashes();

        long nowMs = Environment.TickCount64;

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
        if (Role != RimStreamRole.Off && !MirrorWorldBootstrap.IsMirrorWorldLoading)
            NetworkPumped?.Invoke();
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
        Log.Message($"[RimStream] Host kicked peer {peerId}.");
        return true;
    }

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        var permissions = _hostHandshake?.ApprovedPermissions(peer);
        PeerPermissionManager.Shared.RegisterPeer(peer.PeerId,
            permissions.HasValue ? (PeerPermissions)permissions.Value : PeerPermissions.Default);
        Sync.CoopPresenceManager.NotifyRosterChanged();
        Log.Message($"[RimStream] Peer {peer.PeerId} authenticated (nonce={peer.ClientNonce:N}).");
        Log.Message($"[RimStream.ModCompat] peer={peer.PeerId} handshake={peer.Compatibility.Summary} " +
            $"hostFp={_hostHandshake?.HostManifest.FingerprintHex} clientFp={peer.Manifest?.FingerprintHex}");
        HostPeerAuthenticated?.Invoke(peer);
    }

    private static void OnHostPeerRejected(int peerId, RejectPayload reject)
    {
        Log.Warning($"[RimStream] Rejected peer {peerId}: {reject.Reason} - {reject.Detail}");
        HostPeerRejected?.Invoke(peerId, reject);
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        PeerPermissionManager.Shared.RemovePeer(peerId);
        Sync.CoopPresenceManager.RemovePeer(peerId);
        Sync.CoopPresenceManager.NotifyRosterChanged();
        Log.Message($"[RimStream] Peer {peerId} disconnected.");
        HostPeerDisconnected?.Invoke(peerId);
    }

    private static void OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet)
    {
        if (packet.Type == PacketType.WorldSnapshotReady)
            MirrorWorldBootstrap.HandleSnapshotReady(peer.PeerId, packet.Payload);
        else if (MirrorWorldBootstrap.CanControl(peer.PeerId) ||
                 (MirrorWorldBootstrap.HasSnapshotSession(peer.PeerId) && packet.Type is PacketType.ClientCommand or PacketType.CommandAck or PacketType.TradeExecuteRequest))
            HostPacketReceived?.Invoke(peer, packet);
    }

    private static void OnClientAuthenticated(WelcomePayload welcome)
    {
        Log.Message($"[RimStream] Handshake accepted by host (epoch={welcome.HostEpoch}, peerId={welcome.AssignedPeerId}).");
        ClientAuthenticated?.Invoke(welcome);
    }

    private static void OnClientRejected(RejectPayload reject)
    {
        Log.Warning($"[RimStream] Rejected by host: {reject.Reason} - {reject.Detail}");
        ClientRejected?.Invoke(reject);
    }

    private static void OnClientDisconnected(int generation)
    {
        Log.Message($"[RimStream] Disconnected from host (gen={generation}).");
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

    private static void StopAllLocked()
    {
        _hostNeedsDefsHash = false;
        _clientNeedsDefsHash = false;
        Commands.CommandSessionBridge.ResetSession();
        PeerPermissionManager.Shared.Reset();
        Sync.CoopPresenceManager.Reset();
        MirrorWorldBootstrap.ResetSession();
        if (_hostHandshake != null)
        {
            _hostHandshake.PeerAuthenticated -= OnHostPeerAuthenticated;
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
            HostServer.Dispose();
            HostServer = null;
        }
        if (ClientConnection != null)
        {
            ClientConnection.Dispose();
            ClientConnection = null;
        }
        ClientTargetEndpoint = string.Empty;
        Role = RimStreamRole.Off;
    }
}
