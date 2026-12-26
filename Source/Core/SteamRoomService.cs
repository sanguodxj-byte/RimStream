using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RimCoop.Net;
using Steamworks;
using Verse;
using Verse.Steam;

namespace RimCoop.Core;

public enum SteamLobbyVisibility
{
    FriendsOnly = 0,
    Public = 1,
    InviteOnly = 2
}

public sealed record SteamRoomEntry(
    ulong LobbyId,
    ulong HostSteamId,
    string RoomName,
    string HostName,
    ushort ProtocolVersion,
    string GameVersion,
    int ModCount,
    string FingerprintShort,
    int MemberCount,
    int MemberLimit,
    bool HasPassword = false)
{
    public bool IsCompatibleProtocol => ProtocolVersion == HandshakeCodec.CurrentProtocolVersion;
}

/// <summary>
/// Manages Steam Matchmaking Lobbies, Friend Invites, Rich Presence, and SteamNetworkingSockets
/// P2P/SDR relay connections wrapped as full-duplex Streams for RimCoop's existing transport layer.
/// </summary>
public static class SteamRoomService
{
    public const int VirtualPort = 27480;
    public const int MaxSteamMessageBytes = 256 * 1024;
    public const int DefaultSendBufferBytes = 8 * 1024 * 1024;
    public const int DefaultSendRateMinBytesPerSec = 2 * 1024 * 1024;
    public const int DefaultSendRateMaxBytesPerSec = 16 * 1024 * 1024;
    public const int DefaultTimeoutMs = 15_000;
    public const int MaxLobbyListResults = 50;

    internal const string KeyTag = "rimcoop_tag";
    internal const string KeyTagValue = "RimCoop";
    internal const string KeyProto = "rimcoop_proto";
    internal const string KeyRoomId = "rimcoop_room";
    internal const string KeyRoomName = "rimcoop_name";
    internal const string KeyHostName = "rimcoop_host";
    internal const string KeyGameVersion = "rimcoop_gver";
    internal const string KeyModCount = "rimcoop_mods";
    internal const string KeyFingerprint = "rimcoop_fp";
    internal const string KeyLocked = "rimcoop_lock";
    internal const string JoinArgPrefix = "+rimcoop_join";

    private static readonly object Gate = new();
    private static bool _callbacksRegistered;
    private static bool _relayInitialized;
    private static bool _cliJoinChecked;
    private static bool _testUnavailable;

    private static Callback<SteamNetConnectionStatusChangedCallback_t>? _connStatusCb;
    private static Callback<GameLobbyJoinRequested_t>? _lobbyJoinReqCb;
    private static Callback<GameRichPresenceJoinRequested_t>? _richPresenceJoinCb;
    private static CallResult<LobbyCreated_t>? _lobbyCreatedCr;
    private static CallResult<LobbyMatchList_t>? _lobbyListCr;
    private static CallResult<LobbyEnter_t>? _lobbyEnterCr;

    private static HSteamListenSocket _listenSocket = new(0);
    private static ulong _activeHostLobbyId;
    private static ulong _activeClientLobbyId;
    private static Guid _activeHostRoomId;
    private static string _activeHostRoomTitle = string.Empty;
    private static string _activeHostGameVersion = string.Empty;
    private static string _activeHostFingerprint = string.Empty;
    private static int _activeHostModCount;
    private static int _activeHostMaxPlayers = 8;
    private static bool _activeHostHasPassword;
    private static SteamLobbyVisibility _activeHostVisibility = SteamLobbyVisibility.FriendsOnly;
    private static Action<SteamRelayStream, ulong>? _onIncomingPeer;
    private static string _lastHostStatus = string.Empty;
    private static string _lastError = string.Empty;

    private static readonly ConcurrentDictionary<uint, ulong> PendingAcceptedRemoteIds = new();
    private static readonly ConcurrentDictionary<uint, TaskCompletionSource<bool>> PendingClientConnects = new();
    private static readonly ConcurrentDictionary<uint, SteamRelayStream> ActiveStreams = new();
    private static readonly ConcurrentDictionary<uint, string> ConnectFailureReasons = new();

    private static TaskCompletionSource<(bool Ok, ulong LobbyId, string Error)>? _pendingLobbyCreate;
    private static TaskCompletionSource<(bool Ok, ulong OwnerSteamId, string Error)>? _pendingLobbyEnter;

    private static volatile bool _isRefreshingRooms;
    private static volatile string _lastRefreshError = string.Empty;
    private static IReadOnlyList<SteamRoomEntry> _discoveredRooms = Array.Empty<SteamRoomEntry>();
    private static ulong _pendingAutoJoinLobbyId;
    private static ulong _pendingAutoJoinHostSteamId;
    private static long _lastRoomRefreshTickMs;

    public static bool IsSteamAvailable
    {
        get
        {
            if (_testUnavailable)
                return false;
            try
            {
                return SteamManager.Initialized && IsSteamUserLoggedOnNoInline();
            }
            catch
            {
                return false;
            }
        }
    }

    public static ulong LocalSteamId
    {
        get
        {
            if (!IsSteamAvailable) return 0;
            try { return GetLocalSteamIdNoInline(); }
            catch { return 0; }
        }
    }

    public static string LocalPersonaName
    {
        get
        {
            if (!IsSteamAvailable) return string.Empty;
            try { return GetLocalPersonaNameNoInline(); }
            catch { return string.Empty; }
        }
    }

    public static ulong ActiveHostLobbyId => Volatile.Read(ref _activeHostLobbyId);
    public static ulong ActiveClientLobbyId => Volatile.Read(ref _activeClientLobbyId);
    public static bool IsHostingLobby => ActiveHostLobbyId != 0 || _listenSocket.m_HSteamListenSocket != 0;
    public static bool IsRefreshingRooms => _isRefreshingRooms;
    public static string LastHostStatus { get { lock (Gate) return _lastHostStatus; } }
    public static string LastError { get { lock (Gate) return _lastError; } }
    public static string LastRefreshError => _lastRefreshError;
    public static long LastRoomRefreshTickMs => Volatile.Read(ref _lastRoomRefreshTickMs);

    public static IReadOnlyList<SteamRoomEntry> DiscoveredRooms
    {
        get { lock (Gate) return _discoveredRooms; }
    }

    internal static void SetTestUnavailable(bool unavailable) => _testUnavailable = unavailable;

    public static void Pump()
    {
        if (!IsSteamAvailable)
            return;

        EnsureCallbacksNoInline();
        PumpActiveStreams();
        CheckStartupJoinArgsOnce();

        ulong joinLobby = Interlocked.Exchange(ref _pendingAutoJoinLobbyId, 0);
        ulong joinHost = Interlocked.Exchange(ref _pendingAutoJoinHostSteamId, 0);
        if ((joinLobby != 0 || joinHost != 0) &&
            PlayDataLoader.Loaded &&
            UnityData.IsInMainThread &&
            !LongEventHandler.AnyEventNowOrWaiting)
        {
            if (joinLobby != 0)
            {
                Log.Message($"[RimCoop.Steam] Auto-joining invited Steam lobby {joinLobby}.");
                RimCoopSession.StartSteamClientByLobby(joinLobby);
            }
            else if (joinHost != 0)
            {
                Log.Message($"[RimCoop.Steam] Auto-joining invited Steam host {joinHost}.");
                RimCoopSession.StartSteamClientByHostId(joinHost);
            }
        }
    }

    public static bool TryStartHost(
        Guid roomId,
        string roomTitle,
        string gameVersion,
        string modFingerprint,
        int modCount,
        int maxPlayers,
        SteamLobbyVisibility visibility,
        Action<SteamRelayStream, ulong> onIncomingPeer,
        out string failureReason,
        bool hasPassword = false)
    {
        ArgumentNullException.ThrowIfNull(onIncomingPeer);
        if (!IsSteamAvailable)
        {
            failureReason = "Steam is not running or not signed in.";
            SetLastError(failureReason);
            return false;
        }

        try
        {
            return TryStartHostCoreNoInline(
                roomId,
                roomTitle,
                gameVersion,
                modFingerprint,
                modCount,
                Math.Clamp(maxPlayers, 2, 16),
                visibility,
                hasPassword,
                onIncomingPeer,
                out failureReason);
        }
        catch (Exception ex)
        {
            StopHost();
            failureReason = ex.Message;
            SetLastError(failureReason);
            return false;
        }
    }

    public static void UpdateHostLobbyLockState(bool hasPassword)
    {
        lock (Gate) _activeHostHasPassword = hasPassword;
        ulong lobbyId = ActiveHostLobbyId;
        if (lobbyId == 0 || !IsSteamAvailable)
            return;
        try
        {
            SetLobbyLockedFlagNoInline(lobbyId, hasPassword);
        }
        catch
        {
        }
    }

    public static void StopHost()
    {
        try
        {
            if (_callbacksRegistered || ActiveHostLobbyId != 0 || _listenSocket.m_HSteamListenSocket != 0)
                StopHostCoreNoInline();
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Steam] Error stopping Steam host: {ex.Message}");
        }
    }

    public static void LeaveClientLobby()
    {
        ulong lobbyId = Interlocked.Exchange(ref _activeClientLobbyId, 0);
        if (lobbyId == 0)
            return;
        try
        {
            LeaveLobbyNoInline(lobbyId);
        }
        catch
        {
        }
    }

    public static bool OpenInviteOverlay()
    {
        ulong lobbyId = ActiveHostLobbyId;
        if (lobbyId == 0 || !IsSteamAvailable)
            return false;
        try
        {
            OpenInviteOverlayNoInline(lobbyId);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Steam] Failed to open Steam invite overlay: {ex.Message}");
            return false;
        }
    }

    public static void RequestRoomList()
    {
        if (!IsSteamAvailable)
        {
            _lastRefreshError = "Steam unavailable";
            return;
        }
        try
        {
            EnsureCallbacksNoInline();
            RequestRoomListCoreNoInline();
        }
        catch (Exception ex)
        {
            _isRefreshingRooms = false;
            _lastRefreshError = ex.Message;
        }
    }

    public static async Task<(SteamRelayStream Stream, ulong HostSteamId, string Label)> ConnectToLobbyAsync(
        ulong lobbyId,
        CancellationToken ct)
    {
        if (lobbyId == 0)
            throw new InvalidOperationException("Invalid Steam lobby ID.");
        if (!IsSteamAvailable)
            throw new InvalidOperationException("Steam is not running or not signed in.");

        EnsureCallbacksNoInline();
        EnsureRelayAccessNoInline();

        var (ok, ownerSteamId, error) = await JoinLobbyAsyncNoInline(lobbyId, ct).ConfigureAwait(false);
        if (!ok || ownerSteamId == 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Failed to join Steam lobby." : error);

        ulong myId = LocalSteamId;
        if (myId != 0 && ownerSteamId == myId)
            throw new InvalidOperationException("Cannot connect to a Steam lobby hosted by the same Steam account.");

        Interlocked.Exchange(ref _activeClientLobbyId, lobbyId);
        string roomLabel = TryReadLobbyLabelNoInline(lobbyId, ownerSteamId);
        var stream = await ConnectToHostSteamIdCoreAsync(ownerSteamId, ct).ConfigureAwait(false);
        return (stream, ownerSteamId, roomLabel);
    }

    public static async Task<(SteamRelayStream Stream, ulong HostSteamId, string Label)> ConnectToHostSteamIdAsync(
        ulong hostSteamId,
        CancellationToken ct)
    {
        if (hostSteamId == 0)
            throw new InvalidOperationException("Invalid host Steam ID.");
        if (!IsSteamAvailable)
            throw new InvalidOperationException("Steam is not running or not signed in.");

        EnsureCallbacksNoInline();
        EnsureRelayAccessNoInline();

        ulong myId = LocalSteamId;
        if (myId != 0 && hostSteamId == myId)
            throw new InvalidOperationException("Cannot connect to the same Steam account.");

        var stream = await ConnectToHostSteamIdCoreAsync(hostSteamId, ct).ConfigureAwait(false);
        return (stream, hostSteamId, $"Steam {hostSteamId}");
    }

    internal static bool IsIndividualSteamId(ulong rawId)
    {
        if (rawId == 0) return false;
        // High 4 bits of AccountType (bits 52..55): 1 = Individual user, 8 = Chat/Lobby
        uint accountType = (uint)((rawId >> 52) & 0xFu);
        return accountType == 1u;
    }

    internal static bool IsLobbySteamId(ulong rawId)
    {
        if (rawId == 0) return false;
        uint accountType = (uint)((rawId >> 52) & 0xFu);
        return accountType == 8u;
    }

    internal static bool TryParseSteamJoinArg(string? raw, out ulong lobbyId)
    {
        lobbyId = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string s = raw.Trim();
        if (ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong direct) && direct > 0)
        {
            lobbyId = direct;
            return true;
        }
        string[] parts = s.Split([' ', '\t', '='], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if ((parts[i].Equals(JoinArgPrefix, StringComparison.OrdinalIgnoreCase) ||
                 parts[i].Equals("+connect_lobby", StringComparison.OrdinalIgnoreCase) ||
                 parts[i].Equals("-rimcoop-steam-lobby", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < parts.Length &&
                ulong.TryParse(parts[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) &&
                parsed > 0)
            {
                lobbyId = parsed;
                return true;
            }
        }
        return false;
    }

    private static void CheckStartupJoinArgsOnce()
    {
        if (_cliJoinChecked) return;
        _cliJoinChecked = true;
        try
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a.Equals(JoinArgPrefix, StringComparison.OrdinalIgnoreCase) ||
                     a.Equals("+connect_lobby", StringComparison.OrdinalIgnoreCase) ||
                     a.Equals("-rimcoop-steam-lobby", StringComparison.OrdinalIgnoreCase)) &&
                    i + 1 < args.Length &&
                    ulong.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong lobbyId) &&
                    lobbyId > 0)
                {
                    Interlocked.Exchange(ref _pendingAutoJoinLobbyId, lobbyId);
                    return;
                }
                if (a.StartsWith("-rimcoop-steam-host=", StringComparison.OrdinalIgnoreCase) &&
                    ulong.TryParse(a["-rimcoop-steam-host=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out ulong hostId) &&
                    hostId > 0)
                {
                    Interlocked.Exchange(ref _pendingAutoJoinHostSteamId, hostId);
                    return;
                }
            }
        }
        catch
        {
        }
    }

    private static void SetLastError(string msg)
    {
        lock (Gate) _lastError = msg ?? string.Empty;
    }

    // ---- Steamworks-isolated helpers (NoInlining prevents early type/DLL load when Steam is absent) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSteamUserLoggedOnNoInline() => SteamUser.BLoggedOn();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong GetLocalSteamIdNoInline() => SteamUser.GetSteamID().m_SteamID;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string GetLocalPersonaNameNoInline() => SteamFriends.GetPersonaName() ?? string.Empty;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveLobbyNoInline(ulong lobbyId) => SteamMatchmaking.LeaveLobby(new CSteamID(lobbyId));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenInviteOverlayNoInline(ulong lobbyId) => SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(lobbyId));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetLobbyLockedFlagNoInline(ulong lobbyId, bool hasPassword) =>
        SteamMatchmaking.SetLobbyData(new CSteamID(lobbyId), KeyLocked, hasPassword ? "1" : "0");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureRelayAccessNoInline()
    {
        if (_relayInitialized) return;
        SteamNetworkingUtils.InitRelayNetworkAccess();
        _relayInitialized = true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SteamNetworkingConfigValue_t[] BuildNetworkingOptions() =>
    [
        MakeInt32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, DefaultSendBufferBytes),
        MakeInt32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, DefaultSendRateMinBytesPerSec),
        MakeInt32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, DefaultSendRateMaxBytesPerSec),
        MakeInt32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutInitial, DefaultTimeoutMs),
        MakeInt32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected, DefaultTimeoutMs)
    ];

    private static SteamNetworkingConfigValue_t MakeInt32Option(ESteamNetworkingConfigValue key, int value) =>
        new()
        {
            m_eValue = key,
            m_eDataType = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
            m_val = new SteamNetworkingConfigValue_t.OptionValue { m_int32 = value }
        };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureCallbacksNoInline()
    {
        lock (Gate)
        {
            if (_callbacksRegistered) return;
            _connStatusCb = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnConnectionStatusChanged);
            _lobbyJoinReqCb = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
            _richPresenceJoinCb = Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoinRequested);
            _lobbyCreatedCr = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _lobbyListCr = CallResult<LobbyMatchList_t>.Create(OnLobbyMatchList);
            _lobbyEnterCr = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
            _callbacksRegistered = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryStartHostCoreNoInline(
        Guid roomId,
        string roomTitle,
        string gameVersion,
        string modFingerprint,
        int modCount,
        int maxPlayers,
        SteamLobbyVisibility visibility,
        bool hasPassword,
        Action<SteamRelayStream, ulong> onIncomingPeer,
        out string failureReason)
    {
        StopHostCoreNoInline();
        EnsureCallbacksNoInline();
        EnsureRelayAccessNoInline();

        var opts = BuildNetworkingOptions();
        var listen = SteamNetworkingSockets.CreateListenSocketP2P(VirtualPort, opts.Length, opts);
        if (listen == HSteamListenSocket.Invalid)
        {
            failureReason = "Failed to open Steam relay listen socket.";
            SetLastError(failureReason);
            return false;
        }

        lock (Gate)
        {
            _listenSocket = listen;
            _activeHostRoomId = roomId;
            _activeHostRoomTitle = string.IsNullOrWhiteSpace(roomTitle) ? LocalPersonaName : roomTitle.Trim();
            _activeHostGameVersion = gameVersion ?? string.Empty;
            _activeHostFingerprint = string.IsNullOrEmpty(modFingerprint) ? string.Empty : modFingerprint[..Math.Min(12, modFingerprint.Length)];
            _activeHostModCount = modCount;
            _activeHostMaxPlayers = maxPlayers;
            _activeHostVisibility = visibility;
            _activeHostHasPassword = hasPassword;
            _onIncomingPeer = onIncomingPeer;
            _lastError = string.Empty;
            _lastHostStatus = "Creating Steam lobby...";
            _pendingLobbyCreate = new TaskCompletionSource<(bool, ulong, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        ELobbyType lobbyType = visibility switch
        {
            SteamLobbyVisibility.Public => ELobbyType.k_ELobbyTypePublic,
            SteamLobbyVisibility.InviteOnly => ELobbyType.k_ELobbyTypePrivate,
            _ => ELobbyType.k_ELobbyTypeFriendsOnly
        };

        var call = SteamMatchmaking.CreateLobby(lobbyType, maxPlayers + 1);
        _lobbyCreatedCr!.Set(call);

        Log.Message($"[RimCoop.Steam] Hosting Steam lobby (visibility={visibility}, maxPlayers={maxPlayers}, virtualPort={VirtualPort}).");
        failureReason = string.Empty;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StopHostCoreNoInline()
    {
        ulong lobbyId = Interlocked.Exchange(ref _activeHostLobbyId, 0);
        HSteamListenSocket listen;
        TaskCompletionSource<(bool, ulong, string)>? pendingCreate;
        lock (Gate)
        {
            listen = _listenSocket;
            _listenSocket = new HSteamListenSocket(0);
            _onIncomingPeer = null;
            _lastHostStatus = string.Empty;
            pendingCreate = _pendingLobbyCreate;
            _pendingLobbyCreate = null;
        }
        pendingCreate?.TrySetResult((false, 0, "Host stopped."));

        if (lobbyId != 0)
        {
            try { SteamMatchmaking.LeaveLobby(new CSteamID(lobbyId)); } catch { }
            try { SteamFriends.ClearRichPresence(); } catch { }
        }
        if (listen != HSteamListenSocket.Invalid)
        {
            try { SteamNetworkingSockets.CloseListenSocket(listen); } catch { }
        }

        foreach (var kv in ActiveStreams.ToArray())
        {
            if (ActiveStreams.TryRemove(kv.Key, out var stream))
                stream.MarkClosedFromCallback();
        }
        PendingAcceptedRemoteIds.Clear();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RequestRoomListCoreNoInline()
    {
        _isRefreshingRooms = true;
        _lastRefreshError = string.Empty;
        SteamMatchmaking.AddRequestLobbyListStringFilter(KeyTag, KeyTagValue, ELobbyComparison.k_ELobbyComparisonEqual);
        SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
        SteamMatchmaking.AddRequestLobbyListResultCountFilter(MaxLobbyListResults);
        var call = SteamMatchmaking.RequestLobbyList();
        _lobbyListCr!.Set(call);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(bool Ok, ulong OwnerSteamId, string Error)> JoinLobbyAsyncNoInline(ulong lobbyId, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<(bool, ulong, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            _pendingLobbyEnter?.TrySetCanceled();
            _pendingLobbyEnter = tcs;
        }

        var call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
        _lobbyEnterCr!.Set(call);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return (false, 0, "Timed out joining Steam lobby.");
        }
        finally
        {
            lock (Gate)
            {
                if (ReferenceEquals(_pendingLobbyEnter, tcs))
                    _pendingLobbyEnter = null;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string TryReadLobbyLabelNoInline(ulong lobbyId, ulong ownerSteamId)
    {
        try
        {
            var id = new CSteamID(lobbyId);
            string roomName = SteamMatchmaking.GetLobbyData(id, KeyRoomName);
            if (!string.IsNullOrWhiteSpace(roomName))
                return roomName;
            string hostName = SteamMatchmaking.GetLobbyData(id, KeyHostName);
            if (!string.IsNullOrWhiteSpace(hostName))
                return hostName;
        }
        catch
        {
        }
        return $"Steam {ownerSteamId}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<SteamRelayStream> ConnectToHostSteamIdCoreAsync(ulong hostSteamId, CancellationToken ct)
    {
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(hostSteamId);
        var opts = BuildNetworkingOptions();

        var conn = SteamNetworkingSockets.ConnectP2P(ref identity, VirtualPort, opts.Length, opts);
        if (conn == HSteamNetConnection.Invalid)
            throw new InvalidOperationException("Failed to initiate Steam relay connection.");

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingClientConnects[conn.m_HSteamNetConnection] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
        try
        {
            bool connected = await tcs.Task.ConfigureAwait(false);
            if (!connected)
            {
                ConnectFailureReasons.TryRemove(conn.m_HSteamNetConnection, out string? reason);
                try { SteamNetworkingSockets.CloseConnection(conn, 1000, "Connect failed", bEnableLinger: false); } catch { }
                throw new IOException(string.IsNullOrWhiteSpace(reason) ? "Steam relay connection closed." : reason);
            }

            var stream = new SteamRelayStream(conn, hostSteamId, isHostSide: false);
            ActiveStreams[conn.m_HSteamNetConnection] = stream;
            return stream;
        }
        catch
        {
            PendingClientConnects.TryRemove(conn.m_HSteamNetConnection, out _);
            ConnectFailureReasons.TryRemove(conn.m_HSteamNetConnection, out _);
            if (!ActiveStreams.ContainsKey(conn.m_HSteamNetConnection))
            {
                try { SteamNetworkingSockets.CloseConnection(conn, 1000, "Connect aborted", bEnableLinger: false); } catch { }
            }
            throw;
        }
        finally
        {
            PendingClientConnects.TryRemove(conn.m_HSteamNetConnection, out _);
        }
    }

    // ---- Steam callbacks ----

    private static void OnLobbyCreated(LobbyCreated_t data, bool ioFailure)
    {
        TaskCompletionSource<(bool, ulong, string)>? pending;
        lock (Gate) pending = _pendingLobbyCreate;

        if (ioFailure || data.m_eResult != EResult.k_EResultOK || data.m_ulSteamIDLobby == 0)
        {
            string err = ioFailure ? "Steam lobby creation IO failure." : $"Steam lobby creation failed ({data.m_eResult}).";
            lock (Gate)
            {
                _lastError = err;
                _lastHostStatus = err;
                _pendingLobbyCreate = null;
            }
            Log.Warning($"[RimCoop.Steam] {err}");
            pending?.TrySetResult((false, 0, err));
            return;
        }

        ulong lobbyId = data.m_ulSteamIDLobby;
        Interlocked.Exchange(ref _activeHostLobbyId, lobbyId);

        string hostName = PackageContentStamp.TruncateUtf8(RimCoopSession.LocalPlayerName, 64);
        string roomName;
        string gameVersion;
        string fp;
        string modCount;
        string roomIdHex;
        bool hasPassword;
        lock (Gate)
        {
            roomName = PackageContentStamp.TruncateUtf8(string.IsNullOrWhiteSpace(_activeHostRoomTitle) ? hostName : _activeHostRoomTitle, 64);
            gameVersion = _activeHostGameVersion;
            fp = _activeHostFingerprint;
            modCount = _activeHostModCount.ToString(CultureInfo.InvariantCulture);
            roomIdHex = _activeHostRoomId.ToString("N");
            hasPassword = _activeHostHasPassword;
            _lastHostStatus = $"Lobby {lobbyId}";
            _lastError = string.Empty;
            _pendingLobbyCreate = null;
        }

        var steamLobby = new CSteamID(lobbyId);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyTag, KeyTagValue);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyProto, HandshakeCodec.CurrentProtocolVersion.ToString(CultureInfo.InvariantCulture));
        SteamMatchmaking.SetLobbyData(steamLobby, KeyRoomId, roomIdHex);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyRoomName, roomName);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyHostName, hostName);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyGameVersion, gameVersion);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyModCount, modCount);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyFingerprint, fp);
        SteamMatchmaking.SetLobbyData(steamLobby, KeyLocked, hasPassword ? "1" : "0");
        SteamMatchmaking.SetLobbyJoinable(steamLobby, true);

        SteamFriends.SetRichPresence("connect", $"{JoinArgPrefix} {lobbyId}");
        SteamFriends.SetRichPresence("status", string.IsNullOrWhiteSpace(roomName) ? "RimCoop" : roomName);

        Log.Message($"[RimCoop.Steam] Steam lobby published: id={lobbyId}, name='{roomName}', visibility={_activeHostVisibility}.");
        pending?.TrySetResult((true, lobbyId, string.Empty));
    }

    private static void OnLobbyMatchList(LobbyMatchList_t data, bool ioFailure)
    {
        _isRefreshingRooms = false;
        Volatile.Write(ref _lastRoomRefreshTickMs, Environment.TickCount64);

        if (ioFailure)
        {
            _lastRefreshError = "Steam lobby search IO failure.";
            return;
        }

        var results = new List<SteamRoomEntry>((int)Math.Min(data.m_nLobbiesMatching, MaxLobbyListResults));
        for (int i = 0; i < data.m_nLobbiesMatching && i < MaxLobbyListResults; i++)
        {
            var id = SteamMatchmaking.GetLobbyByIndex(i);
            if (!string.Equals(SteamMatchmaking.GetLobbyData(id, KeyTag), KeyTagValue, StringComparison.Ordinal))
                continue;

            ushort proto = ushort.TryParse(SteamMatchmaking.GetLobbyData(id, KeyProto), NumberStyles.None, CultureInfo.InvariantCulture, out ushort p) ? p : (ushort)0;
            int modCount = int.TryParse(SteamMatchmaking.GetLobbyData(id, KeyModCount), NumberStyles.None, CultureInfo.InvariantCulture, out int m) ? m : 0;
            string roomName = SteamMatchmaking.GetLobbyData(id, KeyRoomName);
            string hostName = SteamMatchmaking.GetLobbyData(id, KeyHostName);
            string gameVer = SteamMatchmaking.GetLobbyData(id, KeyGameVersion);
            string fp = SteamMatchmaking.GetLobbyData(id, KeyFingerprint);
            bool hasPassword = string.Equals(SteamMatchmaking.GetLobbyData(id, KeyLocked), "1", StringComparison.Ordinal);
            int members = SteamMatchmaking.GetNumLobbyMembers(id);
            int limit = SteamMatchmaking.GetLobbyMemberLimit(id);
            ulong owner = SteamMatchmaking.GetLobbyOwner(id).m_SteamID;

            if (string.IsNullOrWhiteSpace(roomName))
                roomName = string.IsNullOrWhiteSpace(hostName) ? id.m_SteamID.ToString(CultureInfo.InvariantCulture) : hostName;

            results.Add(new SteamRoomEntry(id.m_SteamID, owner, roomName, hostName, proto, gameVer, modCount, fp, members, limit, hasPassword));
        }

        results.Sort(static (a, b) =>
        {
            int compat = b.IsCompatibleProtocol.CompareTo(a.IsCompatibleProtocol);
            if (compat != 0) return compat;
            return b.MemberCount.CompareTo(a.MemberCount);
        });

        lock (Gate) _discoveredRooms = results;
        _lastRefreshError = string.Empty;
    }

    private static void OnLobbyEntered(LobbyEnter_t data, bool ioFailure)
    {
        TaskCompletionSource<(bool, ulong, string)>? pending;
        lock (Gate)
        {
            pending = _pendingLobbyEnter;
            _pendingLobbyEnter = null;
        }
        if (pending == null) return;

        if (ioFailure)
        {
            pending.TrySetResult((false, 0, "Steam lobby join IO failure."));
            return;
        }
        if (data.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
        {
            var resp = (EChatRoomEnterResponse)data.m_EChatRoomEnterResponse;
            pending.TrySetResult((false, 0, $"Unable to enter Steam lobby ({resp})."));
            return;
        }
        ulong owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(data.m_ulSteamIDLobby)).m_SteamID;
        pending.TrySetResult((true, owner, string.Empty));
    }

    private static void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t data)
    {
        if (data.m_steamIDLobby.m_SteamID != 0)
        {
            Interlocked.Exchange(ref _pendingAutoJoinLobbyId, data.m_steamIDLobby.m_SteamID);
            Log.Message($"[RimCoop.Steam] Received Steam lobby invite request: {data.m_steamIDLobby.m_SteamID}.");
        }
    }

    private static void OnRichPresenceJoinRequested(GameRichPresenceJoinRequested_t data)
    {
        if (TryParseSteamJoinArg(data.m_rgchConnect, out ulong lobbyId))
        {
            Interlocked.Exchange(ref _pendingAutoJoinLobbyId, lobbyId);
            Log.Message($"[RimCoop.Steam] Received Steam rich-presence join request: {lobbyId}.");
        }
    }

    private static void OnConnectionStatusChanged(SteamNetConnectionStatusChangedCallback_t data)
    {
        uint key = data.m_hConn.m_HSteamNetConnection;
        var state = data.m_info.m_eState;
        bool isHostIncoming = _listenSocket != HSteamListenSocket.Invalid && data.m_info.m_hListenSocket == _listenSocket;

        if (isHostIncoming && state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting)
        {
            ulong remoteSteamId = data.m_info.m_identityRemote.GetSteamID64();
            if (RimCoopSession.HostPeerCount >= _activeHostMaxPlayers)
            {
                SteamNetworkingSockets.CloseConnection(data.m_hConn, 1002, "Room is full", bEnableLinger: false);
                return;
            }
            EResult accept = SteamNetworkingSockets.AcceptConnection(data.m_hConn);
            if (accept != EResult.k_EResultOK)
            {
                Log.Warning($"[RimCoop.Steam] AcceptConnection failed ({accept}) for SteamID {remoteSteamId}.");
                SteamNetworkingSockets.CloseConnection(data.m_hConn, 1003, "Accept failed", bEnableLinger: false);
                return;
            }
            PendingAcceptedRemoteIds[key] = remoteSteamId;
            return;
        }

        if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
        {
            if (PendingClientConnects.TryRemove(key, out var clientTcs))
            {
                clientTcs.TrySetResult(true);
                return;
            }

            if (isHostIncoming && PendingAcceptedRemoteIds.TryRemove(key, out ulong remoteSteamId))
            {
                Action<SteamRelayStream, ulong>? handler;
                lock (Gate) handler = _onIncomingPeer;
                if (handler == null)
                {
                    SteamNetworkingSockets.CloseConnection(data.m_hConn, 1001, "Host stopped", bEnableLinger: false);
                    return;
                }
                var stream = new SteamRelayStream(data.m_hConn, remoteSteamId, isHostSide: true);
                ActiveStreams[key] = stream;
                Log.Message($"[RimCoop.Steam] Accepted Steam relay peer {remoteSteamId}.");
                handler(stream, remoteSteamId);
            }
            return;
        }

        if (state is ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
            or ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally)
        {
            string reason = data.m_info.m_szEndDebug ?? state.ToString();
            PendingAcceptedRemoteIds.TryRemove(key, out _);
            if (PendingClientConnects.TryRemove(key, out var clientTcs))
            {
                ConnectFailureReasons[key] = reason;
                clientTcs.TrySetResult(false);
            }
            if (ActiveStreams.TryRemove(key, out var stream))
            {
                stream.MarkClosedFromCallback();
            }
            else
            {
                try { SteamNetworkingSockets.CloseConnection(data.m_hConn, 1000, "Cleanup", bEnableLinger: false); } catch { }
            }
        }
    }

    internal static void RemoveActiveStream(uint connKey) => ActiveStreams.TryRemove(connKey, out _);

    private static void PumpActiveStreams()
    {
        if (ActiveStreams.IsEmpty)
            return;
        foreach (var kv in ActiveStreams)
        {
            kv.Value.PumpFromMainThread();
        }
    }
}

/// <summary>
/// Thread-safe full-duplex Stream wrapping a reliable ordered SteamNetworkingSockets HSteamNetConnection.
/// Chunks writes to MaxSteamMessageBytes and releases native SteamNetworkingMessage_t buffers deterministically.
/// </summary>
public sealed class SteamRelayStream : Stream
{
    private readonly HSteamNetConnection _conn;
    private readonly ulong _remoteSteamId;
    private readonly bool _isHostSide;
    private readonly object _sendLock = new();
    private readonly object _recvLock = new();
    private readonly Queue<byte[]> _rxQueue = new();
    private readonly nint[] _receivePtrs = new nint[16];
    private readonly SemaphoreSlim _rxSignal = new(0, 1);
    private int _rxSignalPending;
    private long _lastRxTickMs;
    private byte[]? _currentChunk;
    private int _currentOffset;
    private int _closed;

    public ulong RemoteSteamId => _remoteSteamId;
    public bool IsHostSide => _isHostSide;
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    internal SteamRelayStream(HSteamNetConnection conn, ulong remoteSteamId, bool isHostSide)
    {
        _conn = conn;
        _remoteSteamId = remoteSteamId;
        _isHostSide = isHostSide;
    }

    public override bool CanRead => IsOpen;
    public override bool CanWrite => IsOpen;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
        if (!IsOpen) return;
        try { SteamNetworkingSockets.FlushMessagesOnConnection(_conn); } catch { }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            int copied = CopyAvailable(buffer);
            if (copied > 0) return copied;
            if (!IsOpen) return 0;
            if (!PumpReceiveOnce())
            {
                long sinceRx = Environment.TickCount64 - Volatile.Read(ref _lastRxTickMs);
                if (sinceRx >= 0 && sinceRx <= 20)
                {
                    Thread.SpinWait(64);
                    if (PumpReceiveOnce())
                        continue;
                }
                try
                {
                    _rxSignal.Wait(1);
                }
                finally
                {
                    Interlocked.Exchange(ref _rxSignalPending, 0);
                }
            }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int copied = CopyAvailable(buffer.Span);
            if (copied > 0) return copied;
            if (!IsOpen) return 0;
            if (!PumpReceiveOnce())
            {
                long sinceRx = Environment.TickCount64 - Volatile.Read(ref _lastRxTickMs);
                if (sinceRx >= 0 && sinceRx <= 25)
                {
                    await Task.Yield();
                    if (PumpReceiveOnce())
                        continue;
                }
                try
                {
                    await _rxSignal.WaitAsync(1, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref _rxSignalPending, 0);
                }
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return;
        if (!IsOpen) throw new IOException("Steam relay connection is closed.");

        lock (_sendLock)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                if (!IsOpen) throw new IOException("Steam relay connection closed during write.");
                int chunk = Math.Min(SteamRoomService.MaxSteamMessageBytes, buffer.Length - offset);
                SendChunkReliable(buffer.Slice(offset, chunk));
                offset += chunk;
            }
            try { SteamNetworkingSockets.FlushMessagesOnConnection(_conn); } catch { }
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private unsafe void SendChunkReliable(ReadOnlySpan<byte> chunk)
    {
        const int sendFlags = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_NoNagle;
        long deadlineMs = Environment.TickCount64 + 30_000;
        fixed (byte* ptr = chunk)
        {
            while (true)
            {
                if (!IsOpen)
                    throw new IOException("Steam relay connection closed.");

                EResult res = SteamNetworkingSockets.SendMessageToConnection(
                    _conn, (nint)ptr, (uint)chunk.Length, sendFlags, out _);

                if (res == EResult.k_EResultOK)
                    return;

                if (res == EResult.k_EResultLimitExceeded && Environment.TickCount64 < deadlineMs)
                {
                    try { SteamNetworkingSockets.FlushMessagesOnConnection(_conn); } catch { }
                    Thread.Sleep(2);
                    continue;
                }

                MarkClosedFromCallback();
                throw new IOException($"Steam SendMessageToConnection failed ({res}).");
            }
        }
    }

    private int CopyAvailable(Span<byte> dest)
    {
        lock (_recvLock)
        {
            if (_currentChunk == null || _currentOffset >= _currentChunk.Length)
            {
                if (_rxQueue.Count == 0)
                    return 0;
                _currentChunk = _rxQueue.Dequeue();
                _currentOffset = 0;
            }
            int take = Math.Min(dest.Length, _currentChunk.Length - _currentOffset);
            _currentChunk.AsSpan(_currentOffset, take).CopyTo(dest);
            _currentOffset += take;
            return take;
        }
    }

    private void SignalRxAvailable()
    {
        if (Interlocked.Exchange(ref _rxSignalPending, 1) == 0)
        {
            try { _rxSignal.Release(); } catch { }
        }
    }

    internal void PumpFromMainThread()
    {
        if (!IsOpen) return;
        try { PumpReceiveOnce(); } catch { }
    }

    private bool PumpReceiveOnce()
    {
        if (!IsOpen) return false;
        bool enqueuedAny = false;
        lock (_recvLock)
        {
            if (!IsOpen) return false;
            int received = SteamNetworkingSockets.ReceiveMessagesOnConnection(_conn, _receivePtrs, _receivePtrs.Length);
            if (received < 0)
            {
                MarkClosedFromCallback();
                return false;
            }
            if (received == 0) return false;

            for (int i = 0; i < received; i++)
            {
                nint ptr = _receivePtrs[i];
                _receivePtrs[i] = nint.Zero;
                if (ptr == nint.Zero) continue;
                try
                {
                    var msg = SteamNetworkingMessage_t.FromIntPtr(ptr);
                    if (msg.m_cbSize > 0 && msg.m_pData != nint.Zero)
                    {
                        byte[] copy = new byte[msg.m_cbSize];
                        Marshal.Copy(msg.m_pData, copy, 0, msg.m_cbSize);
                        _rxQueue.Enqueue(copy);
                        enqueuedAny = true;
                    }
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(ptr);
                }
            }
        }
        if (enqueuedAny)
        {
            Volatile.Write(ref _lastRxTickMs, Environment.TickCount64);
            SignalRxAvailable();
        }
        return enqueuedAny;
    }

    internal void MarkClosedFromCallback()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        SteamRoomService.RemoveActiveStream(_conn.m_HSteamNetConnection);
        SignalRxAvailable();
        try { SteamNetworkingSockets.CloseConnection(_conn, 1000, "RimCoop closed", bEnableLinger: false); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        MarkClosedFromCallback();
        base.Dispose(disposing);
    }
}
