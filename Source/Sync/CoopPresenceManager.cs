using System.Globalization;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.Sync;

public enum CoopPausePolicy : byte
{
    FreeControl = 0,
    PausePriority = 1,
    CoopPause = 2
}

[Flags]
public enum CoopPauseReason : int
{
    None = 0,
    PlayerPaused = 1 << 0,
    StartupWaiting = 1 << 1,
    PeerDisconnected = 1 << 2,
    EngineForced = 1 << 3
}

public readonly record struct UnreadyMemberInfo(
    int PeerId,
    string Name,
    CoopPauseReason Reason,
    long WaitRemainingMs,
    bool LoadFailed = false);

public readonly record struct CoopPauseSnapshot(
    CoopPausePolicy Policy,
    CoopPauseReason ActiveReasons,
    bool IsPausedByCoordinator,
    bool HasSavedSpeed,
    TimeSpeed SavedSpeedBeforePause,
    bool ManualSpeedOverridePending,
    int ActiveWaitPeerCount,
    int ActiveHoldPeerCount,
    IReadOnlyList<UnreadyMemberInfo> UnreadyMembers,
    string ReasonSummary);

public readonly record struct ChatMessageEntry(
    int SenderPeerId,
    string SenderName,
    string Text,
    long ReceivedMs,
    long Sequence = 0,
    long UtcUnixMs = 0);

public readonly record struct MapPingEntry(
    int SenderPeerId,
    string SenderName,
    int MapId,
    float PosX,
    float PosZ,
    long ExpiresMs,
    string Label = "");

public readonly record struct PeerPresenceEntry(
    int PeerId,
    string Name,
    int MapId,
    float CameraX,
    float CameraZ,
    int SelectedThingId,
    long LastSeenMs);

public readonly record struct PeerCursorEntry(
    int PeerId,
    string Name,
    int MapId,
    float PrevX,
    float PrevZ,
    float TargetX,
    float TargetZ,
    bool IsLeftDown,
    long UpdatedMs,
    bool IsRightDown = false,
    bool IsDragging = false,
    float DragStartX = 0f,
    float DragStartZ = 0f,
    string ActionLabel = "");

public readonly record struct VirtualCursorSnapshot(
    bool Active,
    bool IsScreenSpace,
    int MapId,
    float CurrentX,
    float CurrentY,
    float TargetX,
    float TargetY,
    bool IsLeftDown,
    bool IsRightDown,
    bool IsDragging,
    float DragStartX,
    float DragStartY,
    string Label);

/// <summary>
/// Item 17: In-game co-op chat, map ping markers, teammate camera/selection presence,
/// and live teammate map mouse cursors (小蓝房-style remote cursors).
/// </summary>
public static class CoopPresenceManager
{
    public const int MaxChatHistory = 128;
    public const long PingDurationMs = 6000;
    public const long PresenceIntervalMs = 500;
    public const long PresenceTtlMs = 5000;
    public const long RosterIntervalMs = 1000;
    public const long CursorIntervalMs = 80;
    public const long VirtualCursorBroadcastIntervalMs = 50;
    public const long CursorKeepaliveMs = 1000;
    public const long CursorTtlMs = 4000;
    public const float CursorMoveThreshold = 0.08f;
    public const int CursorFlagLeftDown = 1;
    public const int CursorFlagRightDown = 2;
    public const int CursorFlagDragging = 4;

    private struct VirtualCursorState
    {
        public bool Active;
        public bool IsScreenSpace;
        public int MapId;
        public float StartX;
        public float StartY;
        public float TargetX;
        public float TargetY;
        public long StartedMs;
        public long DurationMs;
        public long ExpiresMs;
        public bool IsLeftDown;
        public bool IsRightDown;
        public bool IsDragging;
        public float DragStartX;
        public float DragStartY;
        public string Label;
    }

    private readonly record struct VirtualClickRipple(
        bool IsScreenSpace,
        int MapId,
        float X,
        float Y,
        bool IsRightClick,
        long StartedMs,
        long DurationMs);

    private static readonly List<ChatMessageEntry> ChatHistory = new(MaxChatHistory);
    private static long _chatSeq;
    private static readonly List<MapPingEntry> ActivePings = new(16);
    private static readonly Dictionary<int, PeerPresenceEntry> PeerPresences = new(8);
    private static readonly Dictionary<int, PeerCursorEntry> PeerCursors = new(8);
    private static readonly List<RosterPlayerEntry> RemoteRoster = new(16);
    private static readonly List<VirtualClickRipple> VirtualRipples = new(12);
    private static VirtualCursorState _virtualCursor;
    private static readonly Color[] PeerPalette =
    {
        new(1.00f, 0.84f, 0.28f, 1f), // Peer 0 (Host): Gold
        new(0.32f, 0.78f, 1.00f, 1f), // Peer 1: Sky Blue
        new(0.36f, 0.90f, 0.54f, 1f), // Peer 2: Emerald
        new(1.00f, 0.48f, 0.44f, 1f), // Peer 3: Coral
        new(0.76f, 0.56f, 1.00f, 1f), // Peer 4: Violet
        new(1.00f, 0.68f, 0.30f, 1f), // Peer 5: Amber
    };

    private static long _lastPresenceSentMs;
    private static long _lastRosterSentMs;
    private static bool _rosterDirty;
    private static long _lastCursorSentMs;
    private static int _lastCursorMapId = -1;
    private static float _lastCursorX = float.NaN;
    private static float _lastCursorZ = float.NaN;
    private static bool _lastCursorLeftDown;
    private static int _lastCursorFlags;
    private static string _lastCursorMeta = string.Empty;
    private static Texture2D? _cachedCursorTex;
    private static bool _cursorTexResolved;

    // T7-08: Coordinated pause, startup ready, and bounded disconnect wait state.
    public const int DefaultDisconnectWaitSeconds = 30;
    public const int MaxDisconnectWaitSeconds = 300;
    private static readonly HashSet<int> DesignatedWaitPeers = new();
    private static readonly HashSet<int> ReadyPeers = new();
    private static readonly HashSet<int> PlayerPauseHolds = new();
    private static readonly HashSet<int> FailedLoadPeers = new();
    private static readonly HashSet<int> VoluntaryLeavePeers = new();
    private static readonly Dictionary<int, (string Name, long ExpiresMs)> DisconnectWaits = new();
    private static CoopPausePolicy _pausePolicy = CoopPausePolicy.FreeControl;
    private static bool _waitForDesignatedOnStart = true;
    private static int _disconnectWaitTimeoutSeconds = DefaultDisconnectWaitSeconds;
    private static bool _engineForcedPause;
    private static bool _isPausedByCoordinator;
    private static bool _hasSavedSpeed;
    private static TimeSpeed _savedSpeedBeforePause = TimeSpeed.Normal;
    private static bool _manualSpeedOverride;

    public static CoopPausePolicy PausePolicy
    {
        get => _pausePolicy;
        set => _pausePolicy = Enum.IsDefined(typeof(CoopPausePolicy), value)
            ? value
            : CoopPausePolicy.FreeControl;
    }

    public static bool WaitForDesignatedOnStart
    {
        get => _waitForDesignatedOnStart;
        set => _waitForDesignatedOnStart = value;
    }

    public static int DisconnectWaitTimeoutSeconds
    {
        get => _disconnectWaitTimeoutSeconds;
        set => _disconnectWaitTimeoutSeconds = Math.Clamp(value, 0, MaxDisconnectWaitSeconds);
    }

    public static bool ShowRemoteCursors { get; set; } = true;
    public static bool ShowLocalVirtualCursor { get; set; } = true;
    public static bool ShowRemotePresenceHighlights { get; set; } = true;
    public static IReadOnlyList<ChatMessageEntry> RecentChat => ChatHistory;
    public static long LatestChatSequence => _chatSeq;
    public static event Action<ChatMessageEntry>? ChatReceived;
    public static event Action<MapPingEntry>? PingReceived;
    public static IReadOnlyList<MapPingEntry> Pings => ActivePings;
    public static IReadOnlyDictionary<int, PeerPresenceEntry> Presences => PeerPresences;
    public static IReadOnlyDictionary<int, PeerCursorEntry> Cursors => PeerCursors;

    internal static bool IsPeerSpectatorInRoster(int peerId)
    {
        if (peerId <= 0) return false;
        for (int i = 0; i < RemoteRoster.Count; i++)
        {
            if (RemoteRoster[i].PeerId == peerId)
                return RemoteRoster[i].IsSpectator;
        }
        return false;
    }

    internal static bool? LocalSpectatorOverrideForTest;
    public static bool IsLocalSpectator => LocalSpectatorOverrideForTest ?? IsPeerSpectatorInRoster(RimCoopSession.LocalPeerId);

    internal static bool ApplyRemoteRoster(IReadOnlyList<RosterPlayerEntry> roster, int? localPeerIdOverride = null)
    {
        int localId = localPeerIdOverride ?? RimCoopSession.LocalPeerId;
        bool wasSpectator = IsPeerSpectatorInRoster(localId);
        RemoteRoster.Clear();
        for (int i = 0; i < roster.Count; i++)
            RemoteRoster.Add(roster[i]);
        bool isNowSpectator = IsPeerSpectatorInRoster(localId);
        if (wasSpectator && !isNowSpectator)
        {
            RimCoop.Commands.UniversalConfigDialogRelay.ResetSessionTracking();
            RimCoop.Commands.GlobalAndDlcDialogSync.ResetSessionTracking();
            RimCoop.Commands.UniversalFilterRelay.ResetSessionTracking();
            return true;
        }
        if (!wasSpectator && isNowSpectator)
        {
            RimCoop.Commands.UniversalConfigDialogRelay.HandleLocalDemotedToSpectator();
        }
        return false;
    }

    public static void Reset()
    {
        ChatHistory.Clear();
        _chatSeq = 0;
        ActivePings.Clear();
        PeerPresences.Clear();
        PeerCursors.Clear();
        RemoteRoster.Clear();
        VirtualRipples.Clear();
        _virtualCursor = default;
        _lastPresenceSentMs = 0;
        _lastRosterSentMs = 0;
        _rosterDirty = false;
        _lastCursorSentMs = 0;
        _lastCursorMapId = -1;
        _lastCursorX = float.NaN;
        _lastCursorZ = float.NaN;
        _lastCursorLeftDown = false;
        _lastCursorFlags = 0;
        _lastCursorMeta = string.Empty;
        ResetPauseCoordinator();
        UI.RimCoopPingOverlay.ResetGesture();
        UI.RimCoopStatusHud.ResetTransientState();
    }

    public static void ResetPauseCoordinator(bool resetPolicy = true)
    {
        DesignatedWaitPeers.Clear();
        ReadyPeers.Clear();
        PlayerPauseHolds.Clear();
        FailedLoadPeers.Clear();
        VoluntaryLeavePeers.Clear();
        DisconnectWaits.Clear();
        _engineForcedPause = false;
        _isPausedByCoordinator = false;
        _hasSavedSpeed = false;
        _savedSpeedBeforePause = TimeSpeed.Normal;
        _manualSpeedOverride = false;
        if (resetPolicy)
        {
            _pausePolicy = CoopPausePolicy.FreeControl;
            _waitForDesignatedOnStart = true;
            _disconnectWaitTimeoutSeconds = DefaultDisconnectWaitSeconds;
        }
    }

    public static void SetPeerDesignatedForWait(int peerId, bool designated, bool isSpectator = false)
    {
        if (peerId < 0) return;
        if (designated)
        {
            // Spectators never block startup or disconnect wait.
            if (isSpectator)
            {
                DesignatedWaitPeers.Remove(peerId);
                return;
            }
            DesignatedWaitPeers.Add(peerId);
            VoluntaryLeavePeers.Remove(peerId);
        }
        else
        {
            DesignatedWaitPeers.Remove(peerId);
            DisconnectWaits.Remove(peerId);
            FailedLoadPeers.Remove(peerId);
        }
    }

    public static bool IsPeerDesignatedForWait(int peerId) => DesignatedWaitPeers.Contains(peerId);

    public static void SetPeerReady(int peerId, bool ready)
    {
        if (peerId < 0) return;
        if (ready)
        {
            ReadyPeers.Add(peerId);
            DisconnectWaits.Remove(peerId);
            FailedLoadPeers.Remove(peerId);
            VoluntaryLeavePeers.Remove(peerId);
        }
        else
        {
            ReadyPeers.Remove(peerId);
        }
    }

    public static void NotifyPeerLoadFailed(int peerId)
    {
        if (peerId < 0) return;
        ReadyPeers.Remove(peerId);
        if (DesignatedWaitPeers.Contains(peerId))
            FailedLoadPeers.Add(peerId);
    }

    public static void SetPlayerPauseHold(int peerId, bool paused)
    {
        if (peerId < 0) return;
        if (paused)
            PlayerPauseHolds.Add(peerId);
        else
            PlayerPauseHolds.Remove(peerId);
    }

    public static bool HasPlayerPauseHold(int peerId) => PlayerPauseHolds.Contains(peerId);

    public static void NotifyPeerVoluntaryLeave(int peerId)
    {
        if (peerId < 0) return;
        PlayerPauseHolds.Remove(peerId);
        DesignatedWaitPeers.Remove(peerId);
        ReadyPeers.Remove(peerId);
        FailedLoadPeers.Remove(peerId);
        DisconnectWaits.Remove(peerId);
        VoluntaryLeavePeers.Add(peerId);
    }

    public static void HostReleasePeerWait(int peerId)
    {
        if (peerId < 0) return;
        PlayerPauseHolds.Remove(peerId);
        DisconnectWaits.Remove(peerId);
        FailedLoadPeers.Remove(peerId);
        DesignatedWaitPeers.Remove(peerId);
        _rosterDirty = true;
    }

    public static void HostReleaseAllWaits()
    {
        PlayerPauseHolds.Clear();
        DisconnectWaits.Clear();
        FailedLoadPeers.Clear();
        DesignatedWaitPeers.Clear();
        _rosterDirty = true;
    }

    public static void NotifyManualSpeedChange(TimeSpeed newSpeed)
    {
        if (!_isPausedByCoordinator && !_hasSavedSpeed)
            return;

        _manualSpeedOverride = true;
        if (newSpeed != TimeSpeed.Paused)
            _savedSpeedBeforePause = newSpeed;
    }

    public static void SetEngineForcedPause(bool forced)
    {
        _engineForcedPause = forced;
    }

    public static bool SyncPauseState(
        long nowMs,
        TimeSpeed currentSpeed,
        bool engineForcedPause,
        out TimeSpeed? desiredSpeed)
    {
        desiredSpeed = null;
        PruneExpiredDisconnectWaits(nowMs);
        _engineForcedPause = engineForcedPause;

        CoopPauseReason active = ComputeActivePauseReasons(nowMs);
        if (active != CoopPauseReason.None)
        {
            if (!_isPausedByCoordinator && currentSpeed != TimeSpeed.Paused)
            {
                _savedSpeedBeforePause = currentSpeed;
                _hasSavedSpeed = true;
                _manualSpeedOverride = false;
            }
            _isPausedByCoordinator = true;
            if (currentSpeed != TimeSpeed.Paused)
                desiredSpeed = TimeSpeed.Paused;
            return true;
        }

        if (_isPausedByCoordinator)
        {
            _isPausedByCoordinator = false;
            if (!engineForcedPause && !_manualSpeedOverride && _hasSavedSpeed && currentSpeed == TimeSpeed.Paused)
                desiredSpeed = _savedSpeedBeforePause;
            _hasSavedSpeed = false;
            _manualSpeedOverride = false;
        }
        return false;
    }

    public static CoopPauseSnapshot GetPauseSnapshot(long? nowOverrideMs = null)
    {
        long nowMs = nowOverrideMs ?? Environment.TickCount64;
        PruneExpiredDisconnectWaits(nowMs);

        var unready = new List<UnreadyMemberInfo>();
        CoopPauseReason active = CoopPauseReason.None;

        if (_pausePolicy != CoopPausePolicy.FreeControl && _engineForcedPause)
            active |= CoopPauseReason.EngineForced;

        if (_pausePolicy != CoopPausePolicy.FreeControl && PlayerPauseHolds.Count > 0)
        {
            active |= CoopPauseReason.PlayerPaused;
            foreach (int pid in PlayerPauseHolds)
            {
                unready.Add(new UnreadyMemberInfo(pid, ResolvePauseMemberName(pid), CoopPauseReason.PlayerPaused, 0L));
            }
        }

        if (_pausePolicy == CoopPausePolicy.CoopPause)
        {
            if (_waitForDesignatedOnStart)
            {
                foreach (int pid in DesignatedWaitPeers)
                {
                    if (DisconnectWaits.ContainsKey(pid) || ReadyPeers.Contains(pid) || VoluntaryLeavePeers.Contains(pid))
                        continue;
                    if (IsPeerSpectatorInRoster(pid))
                        continue;
                    active |= CoopPauseReason.StartupWaiting;
                    unready.Add(new UnreadyMemberInfo(
                        pid,
                        ResolvePauseMemberName(pid),
                        CoopPauseReason.StartupWaiting,
                        0L,
                        LoadFailed: FailedLoadPeers.Contains(pid)));
                }
            }

            foreach (var kv in DisconnectWaits)
            {
                long remaining = Math.Max(0L, kv.Value.ExpiresMs - nowMs);
                if (remaining <= 0L) continue;
                active |= CoopPauseReason.PeerDisconnected;
                unready.Add(new UnreadyMemberInfo(
                    kv.Key,
                    string.IsNullOrWhiteSpace(kv.Value.Name) ? ResolvePauseMemberName(kv.Key) : kv.Value.Name,
                    CoopPauseReason.PeerDisconnected,
                    remaining));
            }
        }

        unready.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
        string summary = BuildPauseReasonSummary(active, unready);

        return new CoopPauseSnapshot(
            _pausePolicy,
            active,
            _isPausedByCoordinator,
            _hasSavedSpeed,
            _savedSpeedBeforePause,
            _manualSpeedOverride,
            DesignatedWaitPeers.Count,
            PlayerPauseHolds.Count,
            unready,
            summary);
    }

    private static string Loc(string key, string fallback)
    {
        if (LanguageDatabase.activeLanguage == null || !key.CanTranslate())
            return fallback;
        return key.Translate().ToString();
    }

    private static string LocFmt(string key, string fallbackFormat, params object[] args)
    {
        string template = LanguageDatabase.activeLanguage != null && key.CanTranslate()
            ? key.Translate().ToString()
            : fallbackFormat;
        return string.Format(template, args);
    }

    public static string FormatPausePolicy(CoopPausePolicy policy) => policy switch
    {
        CoopPausePolicy.PausePriority => Loc("RimCoop_PausePolicy_PausePriority", "Pause Priority"),
        CoopPausePolicy.CoopPause => Loc("RimCoop_PausePolicy_CoopPause", "Co-op Pause"),
        _ => Loc("RimCoop_PausePolicy_FreeControl", "Free Control")
    };

    public static string FormatPauseReasons(CoopPauseReason reasons)
    {
        if (reasons == CoopPauseReason.None)
            return Loc("RimCoop_PauseReason_Running", "Running");
        var parts = new List<string>(4);
        if ((reasons & CoopPauseReason.EngineForced) != 0) parts.Add(Loc("RimCoop_PauseReason_EngineForced", "Engine Forced"));
        if ((reasons & CoopPauseReason.PlayerPaused) != 0) parts.Add(Loc("RimCoop_PauseReason_PlayerPaused", "Player Paused"));
        if ((reasons & CoopPauseReason.StartupWaiting) != 0) parts.Add(Loc("RimCoop_PauseReason_StartupWaiting", "Waiting Ready"));
        if ((reasons & CoopPauseReason.PeerDisconnected) != 0) parts.Add(Loc("RimCoop_PauseReason_PeerDisconnected", "Peer Disconnected"));
        return string.Join(" · ", parts);
    }

    private static CoopPauseReason ComputeActivePauseReasons(long nowMs)
    {
        if (_pausePolicy == CoopPausePolicy.FreeControl)
            return CoopPauseReason.None;

        CoopPauseReason active = CoopPauseReason.None;
        if (_engineForcedPause)
            active |= CoopPauseReason.EngineForced;
        if (PlayerPauseHolds.Count > 0)
            active |= CoopPauseReason.PlayerPaused;

        if (_pausePolicy == CoopPausePolicy.CoopPause)
        {
            if (_waitForDesignatedOnStart)
            {
                foreach (int pid in DesignatedWaitPeers)
                {
                    if (DisconnectWaits.ContainsKey(pid) || ReadyPeers.Contains(pid) || VoluntaryLeavePeers.Contains(pid))
                        continue;
                    if (IsPeerSpectatorInRoster(pid))
                        continue;
                    active |= CoopPauseReason.StartupWaiting;
                    break;
                }
            }

            foreach (var kv in DisconnectWaits)
            {
                if (kv.Value.ExpiresMs > nowMs)
                {
                    active |= CoopPauseReason.PeerDisconnected;
                    break;
                }
            }
        }

        return active;
    }

    private static void PruneExpiredDisconnectWaits(long nowMs)
    {
        if (DisconnectWaits.Count == 0) return;
        List<int>? expired = null;
        foreach (var kv in DisconnectWaits)
        {
            if (kv.Value.ExpiresMs <= nowMs)
            {
                expired ??= new List<int>();
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
                DisconnectWaits.Remove(expired[i]);
        }
    }

    private static string ResolvePauseMemberName(int peerId)
    {
        if (peerId == 0) return RimCoopSession.IsHost ? RimCoopSession.LocalPlayerName : Loc("RimCoop_TagHost", "Host");
        if (PeerPresences.TryGetValue(peerId, out var pres) && !string.IsNullOrWhiteSpace(pres.Name))
            return pres.Name;
        for (int i = 0; i < RemoteRoster.Count; i++)
        {
            if (RemoteRoster[i].PeerId == peerId && !string.IsNullOrWhiteSpace(RemoteRoster[i].Name))
                return RemoteRoster[i].Name;
        }
        return LocFmt("RimCoop_PlayerFallback", "Peer {0}", peerId);
    }

    private static string BuildPauseReasonSummary(CoopPauseReason active, List<UnreadyMemberInfo> unready)
    {
        if (active == CoopPauseReason.None)
            return string.Empty;

        string head = FormatPauseReasons(active);
        if (unready.Count == 0)
            return head;

        var items = new List<string>(unready.Count);
        for (int i = 0; i < unready.Count; i++)
        {
            var m = unready[i];
            if (m.Reason == CoopPauseReason.PeerDisconnected)
            {
                int secs = (int)Math.Ceiling(m.WaitRemainingMs / 1000.0);
                items.Add(LocFmt("RimCoop_PauseMember_Disconnected", "{0} ({1}s)", m.Name, secs));
            }
            else if (m.LoadFailed)
            {
                items.Add(LocFmt("RimCoop_PauseMember_LoadFailed", "{0} (load failed)", m.Name));
            }
            else if (m.Reason == CoopPauseReason.StartupWaiting)
            {
                items.Add(LocFmt("RimCoop_PauseMember_Loading", "{0} (loading)", m.Name));
            }
            else
            {
                items.Add(LocFmt("RimCoop_PauseMember_Paused", "{0} (paused)", m.Name));
            }
        }
        return LocFmt("RimCoop_PauseSummary_Format", "{0}: {1}", head, string.Join(", ", items));
    }

    public static float SmoothStep01(float t)
    {
        float c = Mathf.Clamp01(t);
        return c * c * (3f - 2f * c);
    }

    public static string FormatCursorMetadata(bool isDragging, float dragStartX, float dragStartZ, string? actionLabel = null)
    {
        string cleanLabel = string.IsNullOrWhiteSpace(actionLabel) ? string.Empty : actionLabel.Trim().Replace("|", " ");
        if (isDragging && !float.IsNaN(dragStartX) && !float.IsInfinity(dragStartX) &&
            !float.IsNaN(dragStartZ) && !float.IsInfinity(dragStartZ))
        {
            string coords = string.Format(CultureInfo.InvariantCulture, "D:{0:F2},{1:F2}", dragStartX, dragStartZ);
            return string.IsNullOrEmpty(cleanLabel) ? coords : $"{coords}|{cleanLabel}";
        }
        return string.IsNullOrEmpty(cleanLabel) ? string.Empty : $"|{cleanLabel}";
    }

    public static void ParseCursorMetadata(
        string? text,
        out bool hasDragStart,
        out float dragStartX,
        out float dragStartZ,
        out string actionLabel)
    {
        hasDragStart = false;
        dragStartX = 0f;
        dragStartZ = 0f;
        actionLabel = string.Empty;
        if (string.IsNullOrEmpty(text))
            return;

        int sep = text.IndexOf('|');
        string head = sep >= 0 ? text.Substring(0, sep) : text;
        if (sep >= 0 && sep + 1 < text.Length)
            actionLabel = text.Substring(sep + 1).Trim();

        if (head.StartsWith("D:", StringComparison.Ordinal) && head.Length > 4)
        {
            int comma = head.IndexOf(',', 2);
            if (comma > 2 && comma + 1 < head.Length &&
                float.TryParse(head.AsSpan(2, comma - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out float dx) &&
                float.TryParse(head.AsSpan(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float dz) &&
                !float.IsNaN(dx) && !float.IsInfinity(dx) && !float.IsNaN(dz) && !float.IsInfinity(dz))
            {
                hasDragStart = true;
                dragStartX = dx;
                dragStartZ = dz;
            }
        }
    }

    /// <summary>
    /// Smoothly moves and holds a local virtual cursor in RimWorld map world coordinates.
    /// Automatically overrides the outgoing CoopEventKind.Cursor stream so remote peers see the live AI pointer &amp; drag box.
    /// </summary>
    public static void SetVirtualCursorMap(
        int mapId,
        float targetX,
        float targetZ,
        int durationMs = 320,
        bool isLeftDown = false,
        bool isRightDown = false,
        bool isDragging = false,
        float dragStartX = float.NaN,
        float dragStartZ = float.NaN,
        int ttlMs = 6000,
        string? label = null,
        long? nowOverrideMs = null)
    {
        if (float.IsNaN(targetX) || float.IsInfinity(targetX) || float.IsNaN(targetZ) || float.IsInfinity(targetZ))
            return;

        long nowMs = nowOverrideMs ?? Environment.TickCount64;
        float startX = targetX - 1.4f;
        float startZ = targetZ + 0.9f;

        if (_virtualCursor.Active && nowMs <= _virtualCursor.ExpiresMs)
        {
            EvaluateVirtualCursorXY(_virtualCursor, nowMs, out float curX, out float curY);
            if (!_virtualCursor.IsScreenSpace && (_virtualCursor.MapId == mapId || _virtualCursor.MapId < 0))
            {
                startX = curX;
                startZ = curY;
            }
            else if (_virtualCursor.IsScreenSpace && TryProjectUiToMap(curX, curY, out float projX, out float projZ))
            {
                startX = projX;
                startZ = projZ;
            }
        }
        else if (Find.CameraDriver != null)
        {
            var cam = Find.CameraDriver.MapPosition;
            float dx = cam.x - targetX;
            float dz = cam.z - targetZ;
            float dist = Mathf.Sqrt(dx * dx + dz * dz);
            if (dist > 0.25f && dist < 14f)
            {
                startX = cam.x;
                startZ = cam.z;
            }
        }

        int clampedDur = Math.Clamp(durationMs, 0, 5000);
        int clampedTtl = Math.Clamp(ttlMs, Math.Max(500, clampedDur + 400), 30000);
        float dsx = isDragging ? (float.IsNaN(dragStartX) ? startX : dragStartX) : 0f;
        float dsz = isDragging ? (float.IsNaN(dragStartZ) ? startZ : dragStartZ) : 0f;

        _virtualCursor = new VirtualCursorState
        {
            Active = true,
            IsScreenSpace = false,
            MapId = mapId,
            StartX = startX,
            StartY = startZ,
            TargetX = targetX,
            TargetY = targetZ,
            StartedMs = nowMs,
            DurationMs = clampedDur,
            ExpiresMs = nowMs + clampedTtl,
            IsLeftDown = isLeftDown || isDragging,
            IsRightDown = isRightDown,
            IsDragging = isDragging,
            DragStartX = dsx,
            DragStartY = dsz,
            Label = label?.Trim() ?? string.Empty
        };
        _lastCursorSentMs = 0;
    }

    /// <summary>
    /// Smoothly moves and holds a local virtual cursor in RimWorld IMGUI screen coordinates (top-down UI space).
    /// Drawn above MainTabs and dialogs via Root_OnGUI_Postfix.
    /// </summary>
    public static void SetVirtualCursorScreen(
        float uiX,
        float uiY,
        int durationMs = 280,
        bool isLeftDown = false,
        bool isRightDown = false,
        bool isDragging = false,
        float dragStartX = float.NaN,
        float dragStartY = float.NaN,
        int ttlMs = 6000,
        string? label = null,
        long? nowOverrideMs = null)
    {
        if (float.IsNaN(uiX) || float.IsInfinity(uiX) || float.IsNaN(uiY) || float.IsInfinity(uiY))
            return;

        long nowMs = nowOverrideMs ?? Environment.TickCount64;
        float startX = Math.Max(8f, uiX - 64f);
        float startY = Math.Max(8f, uiY - 40f);

        if (_virtualCursor.Active && nowMs <= _virtualCursor.ExpiresMs)
        {
            EvaluateVirtualCursorXY(_virtualCursor, nowMs, out float curX, out float curY);
            if (_virtualCursor.IsScreenSpace)
            {
                startX = curX;
                startY = curY;
            }
            else if (TryProjectMapToUi(curX, curY, out float projX, out float projY))
            {
                startX = projX;
                startY = projY;
            }
        }

        int clampedDur = Math.Clamp(durationMs, 0, 5000);
        int clampedTtl = Math.Clamp(ttlMs, Math.Max(500, clampedDur + 400), 30000);
        float dsx = isDragging ? (float.IsNaN(dragStartX) ? startX : dragStartX) : 0f;
        float dsy = isDragging ? (float.IsNaN(dragStartY) ? startY : dragStartY) : 0f;

        _virtualCursor = new VirtualCursorState
        {
            Active = true,
            IsScreenSpace = true,
            MapId = Current.Game?.CurrentMap?.uniqueID ?? -1,
            StartX = startX,
            StartY = startY,
            TargetX = uiX,
            TargetY = uiY,
            StartedMs = nowMs,
            DurationMs = clampedDur,
            ExpiresMs = nowMs + clampedTtl,
            IsLeftDown = isLeftDown || isDragging,
            IsRightDown = isRightDown,
            IsDragging = isDragging,
            DragStartX = dsx,
            DragStartY = dsy,
            Label = label?.Trim() ?? string.Empty
        };
        _lastCursorSentMs = 0;
    }

    public static void TriggerVirtualClick(
        bool isScreenSpace,
        int mapId,
        float x,
        float y,
        bool isRightClick = false,
        bool playSound = true,
        int rippleDurationMs = 420,
        long? nowOverrideMs = null)
    {
        if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
            return;

        long nowMs = nowOverrideMs ?? Environment.TickCount64;
        if (VirtualRipples.Count >= 12)
            VirtualRipples.RemoveAt(0);
        VirtualRipples.Add(new VirtualClickRipple(
            isScreenSpace,
            mapId,
            x,
            y,
            isRightClick,
            nowMs,
            Math.Clamp(rippleDurationMs, 120, 1500)));

        if (_virtualCursor.Active)
        {
            _virtualCursor.IsLeftDown = !isRightClick;
            _virtualCursor.IsRightDown = isRightClick;
            _virtualCursor.ExpiresMs = Math.Max(_virtualCursor.ExpiresMs, nowMs + 2500);
            _lastCursorSentMs = 0;
        }

        if (playSound && Current.ProgramState != ProgramState.MapInitializing)
        {
            try
            {
                var sdef = isRightClick ? SoundDefOf.Tick_Tiny : SoundDefOf.Click;
                sdef?.PlayOneShotOnCamera();
            }
            catch
            {
                // Ignore sound errors in headless unit test environments.
            }
        }
    }

    public static void ClearVirtualCursor()
    {
        _virtualCursor = default;
    }

    public static VirtualCursorSnapshot GetVirtualCursorSnapshot(long? nowOverrideMs = null)
    {
        long nowMs = nowOverrideMs ?? Environment.TickCount64;
        if (!_virtualCursor.Active || nowMs > _virtualCursor.ExpiresMs)
            return default;

        EvaluateVirtualCursorXY(_virtualCursor, nowMs, out float curX, out float curY);
        return new VirtualCursorSnapshot(
            Active: true,
            IsScreenSpace: _virtualCursor.IsScreenSpace,
            MapId: _virtualCursor.MapId,
            CurrentX: curX,
            CurrentY: curY,
            TargetX: _virtualCursor.TargetX,
            TargetY: _virtualCursor.TargetY,
            IsLeftDown: _virtualCursor.IsLeftDown,
            IsRightDown: _virtualCursor.IsRightDown,
            IsDragging: _virtualCursor.IsDragging,
            DragStartX: _virtualCursor.DragStartX,
            DragStartY: _virtualCursor.DragStartY,
            Label: _virtualCursor.Label);
    }

    public static bool TryGetVirtualCursorMapSample(
        long nowMs,
        int activeMapId,
        out float worldX,
        out float worldZ,
        out bool isLeftDown,
        out bool isRightDown,
        out bool isDragging,
        out float dragStartX,
        out float dragStartZ,
        out string actionLabel)
    {
        worldX = 0f;
        worldZ = 0f;
        isLeftDown = false;
        isRightDown = false;
        isDragging = false;
        dragStartX = 0f;
        dragStartZ = 0f;
        actionLabel = string.Empty;

        if (!_virtualCursor.Active || nowMs > _virtualCursor.ExpiresMs)
            return false;

        EvaluateVirtualCursorXY(_virtualCursor, nowMs, out float curX, out float curY);
        isLeftDown = _virtualCursor.IsLeftDown;
        isRightDown = _virtualCursor.IsRightDown;
        actionLabel = _virtualCursor.Label;

        if (!_virtualCursor.IsScreenSpace)
        {
            if (_virtualCursor.MapId >= 0 && activeMapId >= 0 && _virtualCursor.MapId != activeMapId)
                return false;
            worldX = curX;
            worldZ = curY;
            isDragging = _virtualCursor.IsDragging;
            dragStartX = _virtualCursor.DragStartX;
            dragStartZ = _virtualCursor.DragStartY;
            return true;
        }

        if (TryProjectUiToMap(curX, curY, out float projX, out float projZ))
        {
            worldX = projX;
            worldZ = projZ;
            if (_virtualCursor.IsDragging && TryProjectUiToMap(_virtualCursor.DragStartX, _virtualCursor.DragStartY, out float dsx, out float dsz))
            {
                isDragging = true;
                dragStartX = dsx;
                dragStartZ = dsz;
            }
            return true;
        }

        return false;
    }

    private static void EvaluateVirtualCursorXY(in VirtualCursorState st, long nowMs, out float curX, out float curY)
    {
        if (st.DurationMs <= 0 || nowMs >= st.StartedMs + st.DurationMs)
        {
            curX = st.TargetX;
            curY = st.TargetY;
            return;
        }
        float rawT = (nowMs - st.StartedMs) / (float)st.DurationMs;
        float t = SmoothStep01(rawT);
        curX = Mathf.Lerp(st.StartX, st.TargetX, t);
        curY = Mathf.Lerp(st.StartY, st.TargetY, t);
    }

    private static bool TryProjectUiToMap(float uiX, float uiY, out float worldX, out float worldZ)
    {
        worldX = 0f;
        worldZ = 0f;
        try
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Camera == null || WorldRendererUtility.WorldRendered)
                return false;
            // Verse.UI.UIToMapPosition expects bottom-up UI coordinates (MousePositionOnUI).
            Vector3 world = Verse.UI.UIToMapPosition(uiX, Verse.UI.screenHeight - uiY);
            if (float.IsNaN(world.x) || float.IsInfinity(world.x) || float.IsNaN(world.z) || float.IsInfinity(world.z))
                return false;
            worldX = world.x;
            worldZ = world.z;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryProjectMapToUi(float worldX, float worldZ, out float uiX, out float uiY)
    {
        uiX = 0f;
        uiY = 0f;
        try
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Camera == null || WorldRendererUtility.WorldRendered)
                return false;
            Vector2 ui = new Vector3(worldX, 0f, worldZ).MapToUIPosition();
            if (float.IsNaN(ui.x) || float.IsInfinity(ui.x) || float.IsNaN(ui.y) || float.IsInfinity(ui.y))
                return false;
            uiX = ui.x;
            uiY = ui.y;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void NotifyRosterChanged()
    {
        _rosterDirty = true;
    }

    public static void NotifyLocalPlayerNameChanged()
    {
        _rosterDirty = true;
        _lastPresenceSentMs = 0;
        _lastCursorSentMs = 0;
        if (RimCoopSession.IsMirrorClient && RimCoopSession.IsClientAuthenticated && RimCoopSession.HostEpoch > 0)
        {
            var renamePresence = new CoopEventPayload(
                RimCoopSession.HostEpoch,
                CoopEventKind.Presence,
                RimCoopSession.LocalPeerId,
                -1,
                0f,
                0f,
                -1,
                RimCoopSession.LocalPlayerName,
                string.Empty);
            RimCoopSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(renamePresence), dropIfFull: true);
        }
    }

    public static IReadOnlyList<RosterPlayerEntry> GetPlayerRosterSnapshot()
    {
        if (RimCoopSession.IsHost)
        {
            return BuildHostRosterSnapshot();
        }

        if (RimCoopSession.IsMirrorClient)
        {
            if (RemoteRoster.Count > 0)
            {
                int localId = RimCoopSession.LocalPeerId;
                long localRtt = Math.Max(0L, RimCoopSession.ClientRttMs);
                var copy = new List<RosterPlayerEntry>(RemoteRoster.Count);
                for (int i = 0; i < RemoteRoster.Count; i++)
                {
                    var e = RemoteRoster[i];
                    if (e.PeerId == localId && localRtt > 0 && e.RttMs == 0)
                        e = e with { RttMs = localRtt };
                    copy.Add(e);
                }
                return copy;
            }

            var fallback = new List<RosterPlayerEntry>(2 + PeerPresences.Count)
            {
                new(0, "Host", 0L, true, false, true)
            };
            int myPeerId = RimCoopSession.LocalPeerId;
            if (myPeerId > 0)
            {
                fallback.Add(new RosterPlayerEntry(
                    myPeerId,
                    RimCoopSession.LocalPlayerName,
                    Math.Max(0L, RimCoopSession.ClientRttMs),
                    false,
                    false,
                    MirrorWorldBootstrap.IsMirrorWorldReady));
            }
            foreach (var kv in PeerPresences)
            {
                int pid = kv.Key;
                if (pid == 0 || pid == myPeerId) continue;
                fallback.Add(new RosterPlayerEntry(
                    pid,
                    string.IsNullOrWhiteSpace(kv.Value.Name) ? $"Peer {pid}" : kv.Value.Name,
                    0L,
                    false,
                    false,
                    true));
            }
            fallback.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
            return fallback;
        }

        return Array.Empty<RosterPlayerEntry>();
    }

    private static List<RosterPlayerEntry> BuildHostRosterSnapshot()
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        var list = new List<RosterPlayerEntry>(1 + peers.Count)
        {
            new(0, RimCoopSession.LocalPlayerName, 0L, true, false, true)
        };

        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            string name = !string.IsNullOrWhiteSpace(peer.PlayerName) ? peer.PlayerName : $"Peer {peer.PeerId}";
            list.Add(new RosterPlayerEntry(
                peer.PeerId,
                name,
                Math.Max(0L, peer.LastRttMs),
                false,
                PeerPermissionManager.Shared.IsSpectator(peer.PeerId),
                MirrorWorldBootstrap.CanPublish(peer.PeerId)));
        }

        list.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
        return list;
    }

    public static void RemovePeer(int peerId)
    {
        HandlePeerDisconnected(peerId, Environment.TickCount64);
    }

    public static void HandlePeerDisconnected(int peerId, long nowMs)
    {
        string cachedName = ResolvePauseMemberName(peerId);
        PeerPresences.Remove(peerId);
        PeerCursors.Remove(peerId);
        PlayerPauseHolds.Remove(peerId);

        if (VoluntaryLeavePeers.Remove(peerId))
        {
            DisconnectWaits.Remove(peerId);
            DesignatedWaitPeers.Remove(peerId);
            ReadyPeers.Remove(peerId);
            FailedLoadPeers.Remove(peerId);
            return;
        }

        bool wasDesignated = DesignatedWaitPeers.Contains(peerId);
        bool isSpec = IsPeerSpectatorInRoster(peerId);
        if (_pausePolicy == CoopPausePolicy.CoopPause &&
            _disconnectWaitTimeoutSeconds > 0 &&
            wasDesignated &&
            !isSpec)
        {
            DisconnectWaits[peerId] = (cachedName, nowMs + _disconnectWaitTimeoutSeconds * 1000L);
        }
        else
        {
            DisconnectWaits.Remove(peerId);
            FailedLoadPeers.Remove(peerId);
        }
    }

    public static string SanitizeChatText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        string cleaned = text.Replace("\r", string.Empty).Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (cleaned.Length == 0)
            return string.Empty;
        return PackageContentStamp.TruncateUtf8(cleaned, CoopProtocol.MaxTextBytes);
    }

    public static List<ChatMessageEntry> GetChatSnapshot(long sinceSequence = 0, int limit = MaxChatHistory)
    {
        int clampedLimit = Math.Clamp(limit, 1, MaxChatHistory);
        var result = new List<ChatMessageEntry>(Math.Min(ChatHistory.Count, clampedLimit));
        for (int i = 0; i < ChatHistory.Count; i++)
        {
            var entry = ChatHistory[i];
            if (entry.Sequence > sinceSequence)
                result.Add(entry);
        }
        if (result.Count > clampedLimit)
            result.RemoveRange(0, result.Count - clampedLimit);
        return result;
    }

    public static void SendChat(string text)
    {
        TrySendChat(text, out _);
    }

    public static bool TrySendChat(string text, out string error)
    {
        string trimmed = SanitizeChatText(text);
        if (trimmed.Length == 0)
        {
            error = "Chat message is empty.";
            return false;
        }

        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0)
        {
            error = "Not in an active RimCoop multiplayer session.";
            return false;
        }

        string senderName = RimCoopSession.LocalPlayerName;
        if (RimCoopSession.IsHost)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Chat, 0, -1, 0f, 0f, -1, senderName, trimmed);
            RecordChat(msg);
            BroadcastFromHost(msg, excludePeerId: -1);
            error = string.Empty;
            return true;
        }

        if (RimCoopSession.IsMirrorClient)
        {
            if (!RimCoopSession.IsClientAuthenticated)
            {
                error = "Client is not authenticated yet.";
                return false;
            }
            var msg = new CoopEventPayload(epoch, CoopEventKind.Chat, RimCoopSession.LocalPeerId, -1, 0f, 0f, -1, senderName, trimmed);
            if (!RimCoopSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: false))
            {
                error = "Failed to send chat packet to host.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        error = "Not in an active RimCoop multiplayer session.";
        return false;
    }

    public static void SendMapPing(Map? map, IntVec3 cell, string? label = null)
    {
        if (map == null || !cell.InBounds(map)) return;
        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0) return;

        string cleanLabel = string.IsNullOrWhiteSpace(label) ? string.Empty : label.Trim();
        if (cleanLabel.Length > 48) cleanLabel = cleanLabel[..48];

        string senderName = RimCoopSession.LocalPlayerName;
        if (RimCoopSession.IsHost)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Ping, 0, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, -1, senderName, cleanLabel);
            ApplyPingLocally(msg);
            BroadcastFromHost(msg, excludePeerId: -1);
        }
        else if (RimCoopSession.IsMirrorClient && RimCoopSession.IsClientAuthenticated)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Ping, RimCoopSession.LocalPeerId, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, -1, senderName, cleanLabel);
            RimCoopSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: true);
        }
    }

    public static void TickOnMainThread(long nowMs)
    {
        PruneExpired(nowMs);

        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0) return;

        bool isHost = RimCoopSession.IsHost && RimCoopSession.AuthenticatedPeerCount > 0;
        if (isHost && (_rosterDirty || nowMs - _lastRosterSentMs >= RosterIntervalMs))
        {
            _rosterDirty = false;
            _lastRosterSentMs = nowMs;
            string packedRoster = CoopProtocol.PackRoster(BuildHostRosterSnapshot());
            var rosterMsg = new CoopEventPayload(
                epoch,
                CoopEventKind.Roster,
                0,
                -1,
                0f,
                0f,
                -1,
                RimCoopSession.LocalPlayerName,
                packedRoster);
            BroadcastFromHost(rosterMsg, excludePeerId: -1);
        }

        if (Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;

        bool isClient = RimCoopSession.IsMirrorClient && MirrorWorldBootstrap.IsMirrorWorldReady;
        if (!isHost && !isClient) return;

        var map = Current.Game.CurrentMap;
        string localName = RimCoopSession.LocalPlayerName;
        int localPeerId = isHost ? 0 : RimCoopSession.LocalPeerId;

        // 1. Live map mouse cursor broadcast (prefers active virtual AI cursor at 20 Hz; falls back to OS mouse at 12.5 Hz)
        bool hasVirtualCursor = TryGetVirtualCursorMapSample(
            nowMs,
            map.uniqueID,
            out float vWorldX,
            out float vWorldZ,
            out bool vLeftDown,
            out bool vRightDown,
            out bool vDragging,
            out float vDragStartX,
            out float vDragStartZ,
            out string vActionLabel);
        long sendInterval = hasVirtualCursor ? VirtualCursorBroadcastIntervalMs : CursorIntervalMs;

        if (!WorldRendererUtility.WorldRendered && nowMs - _lastCursorSentMs >= sendInterval)
        {
            Vector3 mouseWorld = hasVirtualCursor ? new Vector3(vWorldX, 0f, vWorldZ) : Verse.UI.MouseMapPosition();
            if (!float.IsNaN(mouseWorld.x) && !float.IsInfinity(mouseWorld.x) &&
                !float.IsNaN(mouseWorld.z) && !float.IsInfinity(mouseWorld.z))
            {
                bool leftDown = hasVirtualCursor ? vLeftDown : Input.GetMouseButton(0);
                bool rightDown = hasVirtualCursor ? vRightDown : Input.GetMouseButton(1);
                bool dragging = hasVirtualCursor && vDragging;
                int flags = (leftDown ? CursorFlagLeftDown : 0) |
                            (rightDown ? CursorFlagRightDown : 0) |
                            (dragging ? CursorFlagDragging : 0);
                string meta = hasVirtualCursor
                    ? FormatCursorMetadata(dragging, vDragStartX, vDragStartZ, vActionLabel)
                    : string.Empty;

                bool moved = _lastCursorMapId != map.uniqueID ||
                             float.IsNaN(_lastCursorX) ||
                             Math.Abs(mouseWorld.x - _lastCursorX) >= CursorMoveThreshold ||
                             Math.Abs(mouseWorld.z - _lastCursorZ) >= CursorMoveThreshold ||
                             leftDown != _lastCursorLeftDown ||
                             flags != _lastCursorFlags ||
                             !string.Equals(meta, _lastCursorMeta, StringComparison.Ordinal) ||
                             nowMs - _lastCursorSentMs >= CursorKeepaliveMs;
                if (moved)
                {
                    _lastCursorSentMs = nowMs;
                    _lastCursorMapId = map.uniqueID;
                    _lastCursorX = mouseWorld.x;
                    _lastCursorZ = mouseWorld.z;
                    _lastCursorLeftDown = leftDown;
                    _lastCursorFlags = flags;
                    _lastCursorMeta = meta;

                    var cursorMsg = new CoopEventPayload(
                        epoch,
                        CoopEventKind.Cursor,
                        localPeerId,
                        map.uniqueID,
                        mouseWorld.x,
                        mouseWorld.z,
                        flags,
                        localName,
                        meta);

                    if (isHost)
                        BroadcastFromHost(cursorMsg, excludePeerId: -1);
                    else
                        RimCoopSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(cursorMsg), dropIfFull: true);
                }
            }
        }

        // 2. Camera & selection presence broadcast (2 Hz)
        if (nowMs - _lastPresenceSentMs < PresenceIntervalMs) return;

        _lastPresenceSentMs = nowMs;
        var camPos = Find.CameraDriver != null ? Find.CameraDriver.MapPosition : map.Center;
        int selId = Find.Selector?.SingleSelectedThing?.thingIDNumber ?? -1;

        var msg = new CoopEventPayload(
            epoch,
            CoopEventKind.Presence,
            localPeerId,
            map.uniqueID,
            camPos.x,
            camPos.z,
            selId,
            localName,
            string.Empty);

        if (isHost)
            BroadcastFromHost(msg, excludePeerId: -1);
        else
            RimCoopSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: true);
    }

    public static void HandleOnHost(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || !CoopProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != RimCoopSession.HostEpoch) return;

        if (!string.IsNullOrWhiteSpace(msg.SenderName) && peer.TryUpdatePlayerName(msg.SenderName))
        {
            NotifyRosterChanged();
        }
        string senderName = !string.IsNullOrWhiteSpace(peer.PlayerName)
            ? peer.PlayerName
            : (!string.IsNullOrWhiteSpace(msg.SenderName) ? msg.SenderName : $"Peer {peer.PeerId}");
        var stamped = msg with { SenderPeerId = peer.PeerId, SenderName = senderName };

        switch (stamped.Kind)
        {
            case CoopEventKind.Chat:
                if (!PeerPermissionManager.Shared.CanChat(peer.PeerId) || string.IsNullOrWhiteSpace(stamped.Text))
                    return;
                RecordChat(stamped);
                BroadcastFromHost(stamped, excludePeerId: -1);
                break;

            case CoopEventKind.Ping:
                if (!PeerPermissionManager.Shared.CanPing(peer.PeerId))
                    return;
                if (!ApplyPingLocally(stamped))
                    return;
                BroadcastFromHost(stamped, excludePeerId: -1);
                break;

            case CoopEventKind.Presence:
                RecordPresence(stamped);
                BroadcastFromHost(stamped, excludePeerId: peer.PeerId);
                break;

            case CoopEventKind.Cursor:
                RecordCursor(stamped);
                BroadcastFromHost(stamped, excludePeerId: peer.PeerId);
                break;
        }
    }

    public static void HandleOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || !CoopProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != expectedEpoch) return;

        switch (msg.Kind)
        {
            case CoopEventKind.Chat:
                RecordChat(msg);
                break;

            case CoopEventKind.Ping:
                ApplyPingLocally(msg);
                break;

            case CoopEventKind.Presence:
                if (msg.SenderPeerId != RimCoopSession.LocalPeerId)
                    RecordPresence(msg);
                break;

            case CoopEventKind.Cursor:
                if (msg.SenderPeerId != RimCoopSession.LocalPeerId)
                    RecordCursor(msg);
                break;

            case CoopEventKind.Roster:
                if (CoopProtocol.TryUnpackRoster(msg.Text, out var roster))
                    ApplyRemoteRoster(roster);
                break;
        }
    }

    private static void RecordChat(in CoopEventPayload msg)
    {
        string cleanText = SanitizeChatText(msg.Text);
        if (cleanText.Length == 0)
            return;
        if (ChatHistory.Count >= MaxChatHistory)
            ChatHistory.RemoveAt(0);
        var entry = new ChatMessageEntry(
            msg.SenderPeerId,
            UI.RimCoopChatOverlay.ResolvePlayerDisplayName(msg.SenderPeerId, msg.SenderName),
            cleanText,
            Environment.TickCount64,
            ++_chatSeq,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        ChatHistory.Add(entry);
        ChatReceived?.Invoke(entry);
    }

    internal const int MaxActivePings = 32;

    internal static bool TryValidatePingTarget(int mapId, float posX, float posZ, out Map? map, out IntVec3 cell)
    {
        map = null;
        cell = IntVec3.Invalid;
        if (!float.IsFinite(posX) || !float.IsFinite(posZ))
            return false;
        if (Current.ProgramState != ProgramState.Playing)
            return false;
        map = EntityLookup.FindMap(mapId);
        if (map == null)
            return false;
        cell = new IntVec3(Mathf.FloorToInt(posX), 0, Mathf.FloorToInt(posZ));
        return cell.InBounds(map);
    }

    internal static bool ApplyPingLocally(in CoopEventPayload msg)
    {
        if (!TryValidatePingTarget(msg.MapId, msg.PosX, msg.PosZ, out Map? map, out IntVec3 cell) || map == null)
            return false;

        long nowMs = Environment.TickCount64;
        for (int i = ActivePings.Count - 1; i >= 0; i--)
        {
            if (ActivePings[i].ExpiresMs <= nowMs)
                ActivePings.RemoveAt(i);
        }
        while (ActivePings.Count >= MaxActivePings)
            ActivePings.RemoveAt(0);

        string cleanLabel = string.IsNullOrWhiteSpace(msg.Text) ? string.Empty : msg.Text.Trim();
        string senderName = UI.RimCoopChatOverlay.ResolvePlayerDisplayName(msg.SenderPeerId, msg.SenderName);
        var entry = new MapPingEntry(msg.SenderPeerId, senderName, msg.MapId, msg.PosX, msg.PosZ, nowMs + PingDurationMs, cleanLabel);
        ActivePings.Add(entry);
        PingReceived?.Invoke(entry);

        if (PlayDataLoader.Loaded && UnityData.IsInMainThread)
        {
            var pingX = msg.PosX;
            var pingZ = msg.PosZ;
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            {
                if (FleckDefOf.FeedbackGoto != null && map.flecks != null)
                    FleckMaker.Static(new Vector3(pingX, 0f, pingZ), map, FleckDefOf.FeedbackGoto, 2.5f);
                SoundDefOf.Click?.PlayOneShotOnCamera();
                string pingMsg = string.IsNullOrEmpty(cleanLabel)
                    ? "RimCoop_CoopPinged".Translate(senderName, cell.x, cell.z)
                    : "RimCoop_CoopPingedLabeled".Translate(senderName, cell.x, cell.z, cleanLabel);
                Messages.Message(pingMsg, new TargetInfo(cell, map), MessageTypeDefOf.NeutralEvent, historical: false);
            });
        }
        return true;
    }

    internal static bool TryGetRemotePeerSelectingThing(int mapId, int thingId, long nowMs, out PeerPresenceEntry peer)
    {
        peer = default;
        if (thingId <= 0 || PeerPresences.Count == 0)
            return false;

        int localPeerId = RimCoopSession.IsHost ? 0 : RimCoopSession.LocalPeerId;
        foreach (var kv in PeerPresences)
        {
            if (kv.Key == localPeerId) continue;
            var pres = kv.Value;
            if (pres.MapId == mapId && pres.SelectedThingId == thingId && nowMs - pres.LastSeenMs <= PresenceTtlMs)
            {
                peer = pres;
                return true;
            }
        }
        return false;
    }

    private static void RecordPresence(in CoopEventPayload msg)
    {
        PeerPresences[msg.SenderPeerId] = new PeerPresenceEntry(
            msg.SenderPeerId,
            msg.SenderName,
            msg.MapId,
            msg.PosX,
            msg.PosZ,
            msg.TargetId,
            Environment.TickCount64);
    }

    private static void RecordCursor(in CoopEventPayload msg)
    {
        long nowMs = Environment.TickCount64;
        float prevX = msg.PosX;
        float prevZ = msg.PosZ;
        if (PeerCursors.TryGetValue(msg.SenderPeerId, out var existing) && existing.MapId == msg.MapId)
        {
            float t = Mathf.Clamp01((nowMs - existing.UpdatedMs) / (float)CursorIntervalMs);
            prevX = Mathf.Lerp(existing.PrevX, existing.TargetX, t);
            prevZ = Mathf.Lerp(existing.PrevZ, existing.TargetZ, t);
        }

        ParseCursorMetadata(msg.Text, out bool hasDragStart, out float dragStartX, out float dragStartZ, out string actionLabel);
        bool isDragging = ((msg.TargetId & CursorFlagDragging) != 0) && hasDragStart;

        PeerCursors[msg.SenderPeerId] = new PeerCursorEntry(
            msg.SenderPeerId,
            string.IsNullOrWhiteSpace(msg.SenderName) ? $"Peer {msg.SenderPeerId}" : msg.SenderName,
            msg.MapId,
            prevX,
            prevZ,
            msg.PosX,
            msg.PosZ,
            (msg.TargetId & CursorFlagLeftDown) != 0,
            nowMs,
            (msg.TargetId & CursorFlagRightDown) != 0,
            isDragging,
            dragStartX,
            dragStartZ,
            actionLabel);
    }

    /// <summary>
    /// Renders interpolated teammate mouse cursors, live drag-selection boxes, selection highlights,
    /// and colored name badges on the active map.
    /// Invoked from MapInterface.MapInterfaceOnGUI_BeforeMainTabs (Repaint pass only).
    /// </summary>
    public static void DrawRemoteCursorsOnGUI()
    {
        if (!ShowRemoteCursors && !ShowRemotePresenceHighlights) return;
        if (PeerCursors.Count == 0 && PeerPresences.Count == 0) return;
        if (Event.current == null || Event.current.type != EventType.Repaint) return;
        if (Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;
        if (WorldRendererUtility.WorldRendered) return;

        Map activeMap = Current.Game.CurrentMap;
        int activeMapId = activeMap.uniqueID;
        long nowMs = Environment.TickCount64;
        Texture2D? cursorTex = ResolveCursorTexture();

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;

            // 1. Subtle teammate selection highlights on map (from PeerPresences)
            if (ShowRemotePresenceHighlights && PeerPresences.Count > 0)
            {
                foreach (var kv in PeerPresences)
                {
                    var pres = kv.Value;
                    if (pres.MapId != activeMapId || pres.SelectedThingId <= 0) continue;
                    long ageMs = nowMs - pres.LastSeenMs;
                    if (ageMs > PresenceTtlMs) continue;

                    Thing? selThing = EntityLookup.FindThingOnMap(activeMap, pres.SelectedThingId);
                    if (selThing == null || !selThing.Spawned) continue;

                    Vector2 selUi = selThing.DrawPos.MapToUIPosition();
                    if (selUi.x < -60f || selUi.y < -60f || selUi.x > Verse.UI.screenWidth + 60f || selUi.y > Verse.UI.screenHeight + 60f)
                        continue;

                    float alpha = ageMs > PresenceTtlMs - 1000
                        ? Mathf.Clamp01((PresenceTtlMs - ageMs) / 1000f)
                        : 0.85f;
                    Color peerColor = GetPeerColor(pres.PeerId);
                    float boxSize = Mathf.Clamp(Verse.UI.CurUICellSize() * 1.15f, 26f, 68f);
                    var selRect = new Rect(selUi.x - boxSize * 0.5f, selUi.y - boxSize * 0.5f, boxSize, boxSize);

                    GUI.color = new Color(peerColor.r, peerColor.g, peerColor.b, 0.10f * alpha);
                    Widgets.DrawBoxSolid(selRect, GUI.color);
                    GUI.color = new Color(peerColor.r, peerColor.g, peerColor.b, 0.78f * alpha);
                    Widgets.DrawBox(selRect, 2);

                    // Draw compact owner tag above selection unless their cursor badge is already right next to it
                    bool cursorNearby = false;
                    if (PeerCursors.TryGetValue(pres.PeerId, out var pCur) && pCur.MapId == activeMapId && nowMs - pCur.UpdatedMs <= CursorTtlMs)
                    {
                        Vector2 curUi = new Vector3(pCur.TargetX, 0f, pCur.TargetZ).MapToUIPosition();
                        cursorNearby = (curUi - selUi).sqrMagnitude < 52f * 52f;
                    }

                    if (!cursorNearby && !string.IsNullOrWhiteSpace(pres.Name))
                    {
                        Vector2 tsz = Text.CalcSize(pres.Name);
                        float bw = Mathf.Clamp(tsz.x + 8f, 24f, 120f);
                        var tagRect = new Rect(selRect.center.x - bw * 0.5f, selRect.y - 19f, bw, 17f);
                        Widgets.DrawBoxSolid(tagRect, new Color(0.08f, 0.09f, 0.12f, 0.70f * alpha));
                        GUI.color = new Color(peerColor.r, peerColor.g, peerColor.b, 0.90f * alpha);
                        Widgets.DrawBox(tagRect, 1);
                        Widgets.Label(new Rect(tagRect.x + 4f, tagRect.y, tagRect.width - 6f, tagRect.height), pres.Name);
                    }
                }
            }

            // 2. Remote teammate live map cursors & live drag-selection boxes
            if (ShowRemoteCursors && PeerCursors.Count > 0)
            {
                foreach (var kv in PeerCursors)
                {
                    var cur = kv.Value;
                    if (cur.MapId != activeMapId) continue;

                    long ageMs = nowMs - cur.UpdatedMs;
                    if (ageMs > CursorTtlMs) continue;

                    float alpha = ageMs > CursorTtlMs - 1000
                        ? Mathf.Clamp01((CursorTtlMs - ageMs) / 1000f)
                        : 1f;

                    float lerpT = Mathf.Clamp01(ageMs / (float)CursorIntervalMs);
                    float wx = Mathf.Lerp(cur.PrevX, cur.TargetX, lerpT);
                    float wz = Mathf.Lerp(cur.PrevZ, cur.TargetZ, lerpT);

                    Vector2 uiPos = new Vector3(wx, 0f, wz).MapToUIPosition();
                    Color peerColor = GetPeerColor(cur.PeerId);
                    peerColor.a = alpha;

                    if (cur.IsDragging)
                    {
                        Vector2 startUi = new Vector3(cur.DragStartX, 0f, cur.DragStartZ).MapToUIPosition();
                        DrawDragBox(startUi, uiPos, peerColor, alpha);
                    }

                    if (uiPos.x < -40f || uiPos.y < -40f || uiPos.x > Verse.UI.screenWidth + 40f || uiPos.y > Verse.UI.screenHeight + 40f)
                        continue;

                    string badgeText = string.IsNullOrEmpty(cur.ActionLabel)
                        ? cur.Name
                        : $"{cur.Name} · {cur.ActionLabel}";
                    DrawCursorPointerAndBadge(uiPos, peerColor, alpha, cur.IsLeftDown, cur.IsRightDown, badgeText, cursorTex);
                }
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    /// <summary>
    /// Renders the local AI virtual cursor, drag box, and click ripples above all RimWorld windows/tabs.
    /// Invoked from MirrorClientPatches.Root_OnGUI_Postfix (Repaint pass only, zero extra Harmony hooks).
    /// </summary>
    public static void DrawVirtualCursorOverlayOnGUI()
    {
        if (!ShowLocalVirtualCursor) return;
        if (!_virtualCursor.Active && VirtualRipples.Count == 0) return;
        if (Event.current == null || Event.current.type != EventType.Repaint) return;

        long nowMs = Environment.TickCount64;
        if (_virtualCursor.Active && nowMs > _virtualCursor.ExpiresMs)
            _virtualCursor.Active = false;

        for (int i = VirtualRipples.Count - 1; i >= 0; i--)
        {
            if (nowMs - VirtualRipples[i].StartedMs >= VirtualRipples[i].DurationMs)
                VirtualRipples.RemoveAt(i);
        }

        if (!_virtualCursor.Active && VirtualRipples.Count == 0) return;

        int localPeerId = RimCoopSession.IsHost ? 0 : (RimCoopSession.IsMirrorClient ? Math.Max(1, RimCoopSession.LocalPeerId) : 0);
        Color localColor = GetPeerColor(localPeerId);
        Texture2D? cursorTex = ResolveCursorTexture();
        int activeMapId = Current.Game?.CurrentMap?.uniqueID ?? -1;

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;

            // 1. Click ripples
            for (int i = 0; i < VirtualRipples.Count; i++)
            {
                var rip = VirtualRipples[i];
                float progress = Mathf.Clamp01((nowMs - rip.StartedMs) / (float)Math.Max(1L, rip.DurationMs));
                Vector2 ripUi;
                if (rip.IsScreenSpace)
                {
                    ripUi = new Vector2(rip.X, rip.Y);
                }
                else
                {
                    if (rip.MapId >= 0 && activeMapId >= 0 && rip.MapId != activeMapId) continue;
                    if (!TryProjectMapToUi(rip.X, rip.Y, out float rx, out float ry)) continue;
                    ripUi = new Vector2(rx, ry);
                }

                float radius = Mathf.Lerp(7f, 28f, SmoothStep01(progress));
                float alpha = (1f - progress) * 0.9f;
                Color ripCol = rip.IsRightClick
                    ? new Color(1.00f, 0.56f, 0.34f, alpha)
                    : new Color(localColor.r, localColor.g, localColor.b, alpha);
                var ripRect = new Rect(ripUi.x - radius, ripUi.y - radius, radius * 2f, radius * 2f);
                GUI.color = new Color(ripCol.r, ripCol.g, ripCol.b, alpha * 0.18f);
                Widgets.DrawBoxSolid(ripRect, GUI.color);
                GUI.color = ripCol;
                Widgets.DrawBox(ripRect, 2);
            }

            // 2. Local virtual cursor + active drag box
            if (_virtualCursor.Active)
            {
                long remMs = _virtualCursor.ExpiresMs - nowMs;
                float alpha = remMs < 800 ? Mathf.Clamp01(remMs / 800f) : 1f;
                EvaluateVirtualCursorXY(_virtualCursor, nowMs, out float curX, out float curY);

                Vector2 uiPos;
                bool hasStart = false;
                Vector2 startUi = default;

                if (_virtualCursor.IsScreenSpace)
                {
                    uiPos = new Vector2(curX, curY);
                    if (_virtualCursor.IsDragging)
                    {
                        hasStart = true;
                        startUi = new Vector2(_virtualCursor.DragStartX, _virtualCursor.DragStartY);
                    }
                }
                else
                {
                    if (_virtualCursor.MapId >= 0 && activeMapId >= 0 && _virtualCursor.MapId != activeMapId)
                        return;
                    if (!TryProjectMapToUi(curX, curY, out float ux, out float uy))
                        return;
                    uiPos = new Vector2(ux, uy);
                    if (_virtualCursor.IsDragging && TryProjectMapToUi(_virtualCursor.DragStartX, _virtualCursor.DragStartY, out float sx, out float sy))
                    {
                        hasStart = true;
                        startUi = new Vector2(sx, sy);
                    }
                }

                if (hasStart)
                    DrawDragBox(startUi, uiPos, localColor, alpha);

                if (uiPos.x >= -40f && uiPos.y >= -40f && uiPos.x <= Verse.UI.screenWidth + 40f && uiPos.y <= Verse.UI.screenHeight + 40f)
                {
                    string ownerName = RimCoopSession.LocalPlayerName;
                    string badgeText = string.IsNullOrEmpty(_virtualCursor.Label)
                        ? ownerName
                        : $"{ownerName} · {_virtualCursor.Label}";
                    DrawCursorPointerAndBadge(uiPos, localColor, alpha, _virtualCursor.IsLeftDown, _virtualCursor.IsRightDown, badgeText, cursorTex);
                }
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawDragBox(Vector2 startUi, Vector2 endUi, Color peerColor, float alpha)
    {
        float xMin = Mathf.Min(startUi.x, endUi.x);
        float yMin = Mathf.Min(startUi.y, endUi.y);
        float w = Mathf.Max(8f, Mathf.Abs(endUi.x - startUi.x));
        float h = Mathf.Max(8f, Mathf.Abs(endUi.y - startUi.y));
        var dragRect = new Rect(xMin, yMin, w, h);
        GUI.color = new Color(peerColor.r, peerColor.g, peerColor.b, 0.14f * alpha);
        Widgets.DrawBoxSolid(dragRect, GUI.color);
        GUI.color = new Color(peerColor.r, peerColor.g, peerColor.b, 0.85f * alpha);
        Widgets.DrawBox(dragRect, 2);
    }

    private static void DrawCursorPointerAndBadge(
        Vector2 uiPos,
        Color peerColor,
        float alpha,
        bool isLeftDown,
        bool isRightDown,
        string badgeText,
        Texture2D? cursorTex)
    {
        bool pressed = isLeftDown || isRightDown;
        float iconSize = pressed ? 26f : 22f;
        var iconRect = new Rect(uiPos.x, uiPos.y, iconSize, iconSize);
        Color drawCol = isRightDown && !isLeftDown
            ? new Color(1.00f, 0.62f, 0.36f, alpha)
            : new Color(peerColor.r, peerColor.g, peerColor.b, alpha);

        if (cursorTex != null)
        {
            GUI.color = new Color(0f, 0f, 0f, 0.58f * alpha);
            GUI.DrawTexture(new Rect(iconRect.x + 1.5f, iconRect.y + 1.5f, iconRect.width, iconRect.height), cursorTex);
            GUI.color = drawCol;
            GUI.DrawTexture(iconRect, cursorTex);
        }
        else
        {
            Widgets.DrawBoxSolid(new Rect(uiPos.x - 4f, uiPos.y - 4f, 8f, 8f), drawCol);
        }

        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            Vector2 textSize = Text.CalcSize(badgeText);
            float badgeW = Mathf.Clamp(textSize.x + 10f, 24f, 168f);
            var badgeRect = new Rect(uiPos.x + iconSize - 2f, uiPos.y + 4f, badgeW, 18f);
            Widgets.DrawBoxSolid(badgeRect, new Color(0.08f, 0.09f, 0.12f, 0.76f * alpha));
            GUI.color = drawCol;
            Widgets.DrawBox(badgeRect, 1);
            Widgets.Label(new Rect(badgeRect.x + 4f, badgeRect.y, badgeRect.width - 6f, badgeRect.height), badgeText);
        }
    }

    public static Color GetPeerColor(int peerId)
    {
        int idx = Math.Abs(peerId) % PeerPalette.Length;
        return PeerPalette[idx];
    }

    private static Texture2D? ResolveCursorTexture()
    {
        if (!_cursorTexResolved)
        {
            _cursorTexResolved = true;
            _cachedCursorTex = ContentFinder<Texture2D>.Get("UI/Cursors/CursorCustom", reportFailure: false);
        }
        return _cachedCursorTex;
    }

    private static void BroadcastFromHost(in CoopEventPayload msg, int excludePeerId)
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0) return;
        byte[] encoded = CoopProtocol.Encode(msg);
        bool dropIfFull = msg.Kind == CoopEventKind.Presence || msg.Kind == CoopEventKind.Cursor;
        for (int i = 0; i < peers.Count; i++)
        {
            int peerId = peers[i].PeerId;
            if (peerId == excludePeerId) continue;
            if (MirrorWorldBootstrap.CanPublish(peerId))
                RimCoopSession.TrySendToPeer(peerId, PacketType.CoopEvent, encoded, dropIfFull: dropIfFull);
        }
    }

    private static void PruneExpired(long nowMs)
    {
        for (int i = ActivePings.Count - 1; i >= 0; i--)
        {
            if (ActivePings[i].ExpiresMs <= nowMs)
                ActivePings.RemoveAt(i);
        }

        if (PeerPresences.Count > 0)
        {
            var expired = new List<int>();
            foreach (var kv in PeerPresences)
            {
                if (nowMs - kv.Value.LastSeenMs > PresenceTtlMs)
                    expired.Add(kv.Key);
            }
            for (int i = 0; i < expired.Count; i++)
                PeerPresences.Remove(expired[i]);
        }

        if (PeerCursors.Count > 0)
        {
            var expired = new List<int>();
            foreach (var kv in PeerCursors)
            {
                if (nowMs - kv.Value.UpdatedMs > CursorTtlMs)
                    expired.Add(kv.Key);
            }
            for (int i = 0; i < expired.Count; i++)
                PeerCursors.Remove(expired[i]);
        }
    }
}
