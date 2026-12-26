using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Mirror;

/// <summary>
/// Bridges M1 RimCoopSession with native RimWorld Scribe cold-snapshot export (host)
/// and native Game load into ProgramState.Playing / UIRoot_Play (mirror client).
/// Enforces two safety invariants:
/// 1. Mod-list match (M1 handshake) is strictly separate from full-world snapshot disclosure approval.
/// 2. Mirror-client simulation lockdown binds strictly to the loaded mirror Verse.Game instance,
///    never freezing a normal single-player or dialing-in Game.
/// </summary>
public static class MirrorWorldBootstrap
{
    private const string MirrorSaveTokenPrefix = "__rimcoop_mirror_";
    public const int LiveSnapshotChunksPerPump = 24;

    private static readonly SnapshotSender Sender = new();
    private static readonly SnapshotReceiver Receiver = new();
    private static readonly HashSet<int> PendingDisclosurePeers = new();
    private static readonly HashSet<int> ApprovedWaitingPeers = new();
    private readonly record struct SentSnapshot(Guid Id, long HostEpoch, long Revision, int Tick, byte[] Hash);
    private static readonly Dictionary<int, SentSnapshot> Snapshots = new();
    private static readonly Dictionary<Guid, SentSnapshot> SnapshotsByResumeKey = new();
    private static long _worldRevision;
    private static readonly HashSet<int> SnapshotStartedPeers = new();
    private static readonly HashSet<int> ReadyPeers = new();
    private static readonly Queue<IncomingPacket> DeferredDeltas = new();
    private const int MaxDeferredBytes = 64 * 1024 * 1024;
    private const int MaxDeferredPackets = 16384;
    private static int _deferredBytes;
    private static int _deferredTickSyncCount;
    private static long _deferredDrainStartedMs;
    private static bool _hostAutoPausedForSync;
    private static bool _hostUserOverrodeAutoPause;
    private static TimeSpeed _hostSpeedBeforeSyncPause = TimeSpeed.Normal;
    private static Game? _hostWorld;
    private static bool _hostWorldChanging;

    private static bool _initialized;
    private static volatile bool _isLoadingMirror;
    [ThreadStatic] private static string? _resolvedLoadToken;
    private static volatile bool _resyncPending;
    private static readonly HashSet<int> PendingIncrementalMapIds = new();
    private static long _nextSnapshotRetryMs;
    private static int _snapshotGeneration;
    private static SnapshotEndPayload? _loadedSnapshot;
    private static int _readyGeneration;
    internal static bool IsReplayingDeferredUpdates { get; private set; }
    private static string? _pendingSaveToken;
    private static string? _pendingTempFile;
    private static CompletedSnapshot? _queuedSnapshotToLoad;
    private static readonly object LoadTokenLock = new();
    private static readonly Dictionary<string, string> ActiveLoadTokenPaths = new(StringComparer.Ordinal);
    private static readonly List<string> DeferredTempFilesToDelete = new();

    private static readonly System.Reflection.FieldInfo? LetterStackLettersField =
        typeof(LetterStack).GetField("letters", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? SaverSaveStreamField =
        typeof(ScribeSaver).GetField("saveStream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? SaverWriterField =
        typeof(ScribeSaver).GetField("writer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? GravshipCutsceneInProgressField =
        typeof(WorldComponent_GravshipController).GetField("cutsceneInProgress",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? GravshipControllerIsTakeoffField =
        typeof(WorldComponent_GravshipController).GetField("isTakeoff",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? GravshipControllerMapHasGravAnchorField =
        typeof(WorldComponent_GravshipController).GetField("mapHasGravAnchor",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? GravshipControllerMapField =
        typeof(WorldComponent_GravshipController).GetField("map",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? LongEventCurrentField =
        typeof(LongEventHandler).GetField("currentEvent",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? LongEventQueueField =
        typeof(LongEventHandler).GetField("eventQueue",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? QueuedEventDoAsyncField =
        LongEventCurrentField?.FieldType.GetField("doAsynchronously",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? QueuedEventEnumeratorField =
        LongEventCurrentField?.FieldType.GetField("eventActionEnumerator",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? QueuedEventTextKeyField =
        LongEventCurrentField?.FieldType.GetField("eventTextKey",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    private static Map? _hostGravshipTakeoffAnchoredMap;
    private static System.WeakReference<Game>? _activeMirrorGame;

    /// <summary>
    /// Host policy: when false (default), M1 mod-list authentication does NOT automatically
    /// disclose the full world Scribe snapshot; the host must explicitly approve each peer
    /// via <see cref="ApprovePeerSnapshotDisclosure"/> or provide <see cref="SnapshotDisclosureAuthorizer"/>.
    /// </summary>
    public static bool AllowAutomaticSnapshotDisclosure { get; set; }

    /// <summary>
    /// Optional host predicate to authorize full-world snapshot disclosure for an authenticated peer.
    /// </summary>
    public static Func<AuthenticatedPeer, bool>? SnapshotDisclosureAuthorizer { get; set; }

    public static bool IsMirrorWorldLoading => _isLoadingMirror;
    public static bool IsReceivingSnapshot => Receiver.IsReceiving;
    public static float SnapshotProgress01 => Receiver.Progress01;
    public static int PendingHostTransfers => Sender.ActiveTransferCount;
    public static int ApprovedWaitingPeerCount => ApprovedWaitingPeers.Count;
    private static long _suppressHostSyncStartedToastUntilMs;

    public static bool IsHostSyncingPeers
    {
        get
        {
            GetHostSyncBannerState(out bool streaming, out bool waitingLoad, out _, out _);
            return streaming || waitingLoad;
        }
    }

    internal static void EvaluateHostSyncAutoPauseState(
        bool enabled,
        bool isSyncing,
        bool inLivePlaying,
        bool isCurrentlyPaused,
        TimeSpeed currentSpeed,
        ref bool autoPausedByUs,
        ref bool userOverrodeDuringSync,
        ref TimeSpeed savedSpeed,
        out TimeSpeed? newSpeedToApply)
    {
        newSpeedToApply = null;
        if (!inLivePlaying)
        {
            autoPausedByUs = false;
            userOverrodeDuringSync = false;
            return;
        }
        if (!isSyncing)
        {
            userOverrodeDuringSync = false;
            if (autoPausedByUs)
            {
                autoPausedByUs = false;
                if (isCurrentlyPaused)
                    newSpeedToApply = savedSpeed > TimeSpeed.Paused ? savedSpeed : TimeSpeed.Normal;
            }
            return;
        }
        if (!enabled)
        {
            if (autoPausedByUs)
            {
                autoPausedByUs = false;
                if (isCurrentlyPaused)
                    newSpeedToApply = savedSpeed > TimeSpeed.Paused ? savedSpeed : TimeSpeed.Normal;
            }
            return;
        }
        if (autoPausedByUs)
        {
            if (!isCurrentlyPaused)
            {
                autoPausedByUs = false;
                userOverrodeDuringSync = true;
            }
            return;
        }
        if (!userOverrodeDuringSync && !isCurrentlyPaused)
        {
            savedSpeed = currentSpeed > TimeSpeed.Paused ? currentSpeed : TimeSpeed.Normal;
            autoPausedByUs = true;
            newSpeedToApply = TimeSpeed.Paused;
        }
    }

    private static void UpdateHostSyncAutoPause(bool forceSyncing = false)
    {
        if (!RimCoopSession.IsHost || !PlayDataLoader.Loaded || !UnityData.IsInMainThread)
            return;
        bool inLivePlaying = Current.ProgramState == ProgramState.Playing && Current.Game?.tickManager != null;
        bool isSyncing = forceSyncing || IsHostSyncingPeers;
        bool enabled = UI.RimCoopMod.Settings?.AutoPauseHostDuringSync ?? true;
        var tm = inLivePlaying ? Current.Game!.tickManager : null;
        bool isPaused = tm?.Paused ?? false;
        TimeSpeed curSpeed = tm?.CurTimeSpeed ?? TimeSpeed.Paused;

        EvaluateHostSyncAutoPauseState(
            enabled,
            isSyncing,
            inLivePlaying,
            isPaused,
            curSpeed,
            ref _hostAutoPausedForSync,
            ref _hostUserOverrodeAutoPause,
            ref _hostSpeedBeforeSyncPause,
            out TimeSpeed? newSpeed);

        if (newSpeed.HasValue && tm != null && tm.CurTimeSpeed != newSpeed.Value)
        {
            tm.CurTimeSpeed = newSpeed.Value;
        }
    }

    public static void GetHostSyncBannerState(
        out bool isStreaming,
        out bool isWaitingPeerLoad,
        out float progress01,
        out int syncingPeerCount)
    {
        isStreaming = false;
        isWaitingPeerLoad = false;
        progress01 = 0f;
        syncingPeerCount = 0;

        if (!RimCoopSession.IsHost)
            return;

        int streamingCount = 0;
        int waitingLoadCount = 0;
        float progressSum = 0f;

        foreach (int peerId in ApprovedWaitingPeers)
        {
            streamingCount++;
            syncingPeerCount++;
        }

        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < authPeers.Count; i++)
        {
            int peerId = authPeers[i].PeerId;
            if (ApprovedWaitingPeers.Contains(peerId))
                continue;

            if (Sender.TryGetPeerProgress01(peerId, out float peerProg))
            {
                streamingCount++;
                syncingPeerCount++;
                progressSum += peerProg;
            }
            else if (Snapshots.ContainsKey(peerId) && !ReadyPeers.Contains(peerId))
            {
                waitingLoadCount++;
                syncingPeerCount++;
                progressSum += 1f;
            }
        }

        if (syncingPeerCount <= 0)
            return;

        if (streamingCount > 0)
        {
            isStreaming = true;
            progress01 = Math.Clamp(progressSum / syncingPeerCount, 0f, 1f);
        }
        else if (waitingLoadCount > 0)
        {
            isWaitingPeerLoad = true;
            progress01 = 1f;
        }
    }

    internal static void SuppressNextHostSyncStartedToast(long durationMs = 1500)
    {
        _suppressHostSyncStartedToastUntilMs = Environment.TickCount64 + Math.Max(0, durationMs);
    }

    private static string ResolveHostPeerDisplayName(int peerId)
    {
        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < authPeers.Count; i++)
        {
            if (authPeers[i].PeerId == peerId)
            {
                string name = authPeers[i].PlayerName;
                return string.IsNullOrWhiteSpace(name) ? $"#{peerId}" : name;
            }
        }
        return $"#{peerId}";
    }

    private static void NotifyHostSyncStartedForPeers(IReadOnlyList<int> peerIds)
    {
        if (peerIds == null || peerIds.Count == 0)
            return;
        long nowMs = Environment.TickCount64;
        if (nowMs < _suppressHostSyncStartedToastUntilMs)
            return;
        _suppressHostSyncStartedToastUntilMs = nowMs + 800;
        if (!PlayDataLoader.Loaded || !UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing)
            return;

        string msg = peerIds.Count == 1
            ? "RimCoop_HostSyncStartedMsg".Translate(ResolveHostPeerDisplayName(peerIds[0])).ToString()
            : "RimCoop_HostSyncMultiStartedMsg".Translate(peerIds.Count).ToString();
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message(msg, MessageTypeDefOf.NeutralEvent, historical: false));
    }

    private static void NotifyHostSyncCompletedForPeer(int peerId)
    {
        if (!PlayDataLoader.Loaded || !UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing)
            return;
        string displayName = ResolveHostPeerDisplayName(peerId);
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_HostSyncCompletedMsg".Translate(displayName), MessageTypeDefOf.PositiveEvent, historical: false));
    }
    internal static bool IsHostTrackingCurrentGame => _hostWorld != null && ReferenceEquals(_hostWorld, Current.Game);

    /// <summary>
    /// Identifies the loaded mirror even while its network session is disconnected or recovering.
    /// </summary>
    public static bool IsCurrentGameMirror
    {
        get
        {
            var current = Current.Game;
            if (current == null) return false;
            return _activeMirrorGame != null &&
                   _activeMirrorGame.TryGetTarget(out var bound) &&
                   ReferenceEquals(bound, current);
        }
    }

    public static bool IsMirrorWorldReady => IsCurrentGameMirror && RimCoopSession.IsClientAuthenticated &&
        _readyGeneration != 0 && _readyGeneration == RimCoopSession.ClientConnection?.ActiveGeneration;

    internal static long CurrentWorldRevision => Interlocked.Read(ref _worldRevision);

    internal static bool IsPeerReady(int peerId) => ReadyPeers.Contains(peerId);

    internal static bool CanPublish(int peerId) => SnapshotStartedPeers.Contains(peerId);

    internal static bool CanControl(int peerId) => ReadyPeers.Contains(peerId) && !_resyncPending && PendingIncrementalMapIds.Count == 0;

    internal static bool HasSnapshotSession(int peerId) =>
        Snapshots.ContainsKey(peerId) || ApprovedWaitingPeers.Contains(peerId);

    internal static bool TryGetPredictionScope(int peerId, long hostEpoch, int mapId, out PredictionScope scope)
    {
        scope = default;
        if (mapId < 0 || hostEpoch != RimCoopSession.HostEpoch || !ReadyPeers.Contains(peerId) ||
            !Snapshots.TryGetValue(peerId, out var snapshot) ||
            snapshot.HostEpoch != hostEpoch ||
            snapshot.Revision != Interlocked.Read(ref _worldRevision))
            return false;
        scope = new(hostEpoch, snapshot.Id, mapId, snapshot.Tick);
        return true;
    }

    internal static int[] GetPredictionReadyPeerIds() => ReadyPeers.ToArray();

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        Receiver.SnapshotCompleted += OnClientSnapshotCompleted;
        Receiver.SnapshotFailed += RetrySnapshot;

        RimCoopSession.HostPeerAuthenticated += OnHostPeerAuthenticated;
        RimCoopSession.HostPeerDisconnected += OnHostPeerDisconnected;

        RimCoopSession.ClientAuthenticated += OnClientAuthenticated;
        RimCoopSession.ClientDisconnected += OnClientDisconnected;
        RimCoopSession.ClientPacketReceived += OnClientPacketReceived;

        SweepStaleSnapshotTempFiles(Path.GetTempPath(), TimeSpan.FromMinutes(10));
    }

    /// <summary>
    /// Called on the Unity main thread from UIRoot_UIRootOnGUI_Postfix to pace chunk sending.
    /// </summary>
    public static void Tick()
    {
        if (RimCoopSession.IsHost)
        {
            UpdateHostWorld();
            TrackHostAnchoredGravshipTakeoff();
            if (_resyncPending)
            {
                _resyncPending = false;
                ExecuteResyncAllReadyPeers();
            }
            else if (PendingIncrementalMapIds.Count > 0)
            {
                ExecuteIncrementalAddMapsForReadyPeers();
            }
            var expiredResumeOffers = ShortDisconnectReplayService.Shared.CollectExpiredAwaitingOfferPeers(Environment.TickCount64);
            if (expiredResumeOffers != null)
            {
                for (int i = 0; i < expiredResumeOffers.Count; i++)
                    FallbackToFullSnapshotForPeer(expiredResumeOffers[i], "ResumeOfferTimeout");
            }
            var expiredDigestPeers = ShortDisconnectReplayService.Shared.CollectExpiredDigestChunkPeers(Environment.TickCount64);
            if (expiredDigestPeers != null)
            {
                for (int i = 0; i < expiredDigestPeers.Count; i++)
                    FallbackToFullSnapshotForPeer(expiredDigestPeers[i], "DigestChunkAssemblyTimeout");
            }
            ShortDisconnectReplayService.Shared.PumpCatchups(
                Environment.TickCount64,
                static (pid, pt, bytes) => RimCoopSession.TrySendToPeer(pid, pt, bytes, dropIfFull: false),
                PromoteResumedPeerReady,
                static (pid, reason) => FallbackToFullSnapshotForPeer(pid, reason.ToString()),
                ProbeReplayQueueSnapshot,
                IsHostPeerConnected);
            RetryApprovedSnapshots();
            PumpTransfers();
            UpdateHostSyncAutoPause();
        }
        else
        {
            if (ShouldStopAbandonedMirrorClient(
                    RimCoopSession.IsMirrorClient,
                    _activeMirrorGame != null,
                    IsCurrentGameMirror,
                    _isLoadingMirror,
                    LongEventHandler.AnyEventNowOrWaiting,
                    Receiver.IsReceiving,
                    _queuedSnapshotToLoad != null,
                    Current.ProgramState))
            {
                ClearMirrorGameBinding();
                RimCoopSession.StopAll();
                return;
            }
            if (!RimCoopSession.IsMirrorClient &&
                _activeMirrorGame != null &&
                !_isLoadingMirror &&
                !LongEventHandler.AnyEventNowOrWaiting &&
                (Current.ProgramState != ProgramState.Playing || !IsCurrentGameMirror))
            {
                ClearMirrorGameBinding();
            }
            PumpClientMirrorLoadQueue();
            if (_loadedSnapshot is { } snapshot)
                FinishClientCatchup(snapshot);
        }
    }

    internal static bool ShouldStopAbandonedMirrorClient(
        bool isMirrorClient,
        bool hasActiveMirrorBinding,
        bool isCurrentGameMirror,
        bool isMirrorWorldLoading,
        bool anyLongEventNowOrWaiting,
        bool isReceivingSnapshot,
        bool hasQueuedSnapshot,
        ProgramState programState)
    {
        if (!isMirrorClient || !hasActiveMirrorBinding)
            return false;
        if (isMirrorWorldLoading || anyLongEventNowOrWaiting || isReceivingSnapshot || hasQueuedSnapshot)
            return false;
        return programState != ProgramState.Playing || !isCurrentGameMirror;
    }

    private static bool IsGravshipCutsceneActive =>
        PlayDataLoader.Loaded && ModsConfig.OdysseyActive && WorldComponent_GravshipController.CutsceneInProgress;

    internal static void ResetGravshipCutsceneState()
    {
        if (!PlayDataLoader.Loaded || !ModsConfig.OdysseyActive)
            return;
        bool wasInCutscene = WorldComponent_GravshipController.CutsceneInProgress;
        GravshipCutsceneInProgressField?.SetValue(null, false);
        if (wasInCutscene)
        {
            if (Current.Game?.World != null && Find.GravshipController is { } gc)
                gc.landingMap = null;
            if (Current.Root?.uiRoot?.screenshotMode is { } sm)
                sm.Active = false;
        }
    }

    internal static bool ShouldDeferNativeMirrorLoad(bool anyLongEventActive, bool isLoadingMirror) =>
        anyLongEventActive || isLoadingMirror;

    internal static bool IsNonBlockingVisualLongEvent(
        bool isLoadingMirror,
        ProgramState programState,
        int queuedEventCount,
        bool hasCurrentEvent,
        bool currentDoAsynchronously,
        bool currentHasEnumerator,
        string? currentEventTextKey) =>
        !isLoadingMirror &&
        programState == ProgramState.Playing &&
        queuedEventCount == 0 &&
        hasCurrentEvent &&
        !currentDoAsynchronously &&
        currentHasEnumerator &&
        string.Equals(currentEventTextKey, "GeneratingPlanet", StringComparison.Ordinal);

    private static bool HasBlockingLongEventForClientCatchup()
    {
        if (!LongEventHandler.AnyEventNowOrWaiting)
            return false;
        if (_isLoadingMirror || Current.ProgramState != ProgramState.Playing)
            return true;

        try
        {
            object? current = LongEventCurrentField?.GetValue(null);
            int queueCount = LongEventQueueField?.GetValue(null) is System.Collections.ICollection q ? q.Count : -1;
            if (current == null || queueCount < 0)
                return true;

            bool doAsync = QueuedEventDoAsyncField?.GetValue(current) is true;
            bool hasEnum = QueuedEventEnumeratorField?.GetValue(current) != null;
            string? textKey = QueuedEventTextKeyField?.GetValue(current) as string;
            if (IsNonBlockingVisualLongEvent(_isLoadingMirror, Current.ProgramState, queueCount, true, doAsync, hasEnum, textKey))
                return false;
        }
        catch
        {
            return true;
        }
        return true;
    }

    internal static bool ShouldHoldClientCatchup(
        bool isLoadingMirror,
        bool anyLongEventActive,
        bool isReceivingNewSnapshot,
        bool hasQueuedSnapshot) =>
        isLoadingMirror || anyLongEventActive || isReceivingNewSnapshot || hasQueuedSnapshot;

    private static void PumpClientMirrorLoadQueue()
    {
        if (ShouldDeferNativeMirrorLoad(LongEventHandler.AnyEventNowOrWaiting, _isLoadingMirror))
            return;

        DrainDeferredTempFiles();

        if (_queuedSnapshotToLoad is not { } queued)
            return;
        _queuedSnapshotToLoad = null;
        if (!RimCoopSession.IsMirrorClient || queued.HostEpoch != RimCoopSession.HostEpoch)
            return;
        StartNativeMirrorLoad(queued);
    }

    private static void RetryApprovedSnapshots()
    {
        if (ApprovedWaitingPeers.Count == 0 || !CanCaptureHostWorld)
            return;
        long now = Environment.TickCount64;
        if (now < _nextSnapshotRetryMs) return;
        _nextSnapshotRetryMs = now + 1000;
        var waiting = ApprovedWaitingPeers.ToArray();
        ApprovedWaitingPeers.Clear();
        QueueSharedSnapshotForPeers(waiting);
    }

    private static void PumpTransfers()
    {
        bool hadActiveTransfers = Sender.ActiveTransferCount > 0;
        Sender.PumpPaced(static (peerId, type, payload) =>
        {
            if (!RimCoopSession.TrySendToPeer(peerId, type, payload)) return false;
            if (type == PacketType.WorldSnapshotBegin)
            {
                SnapshotStartedPeers.Add(peerId);
                MirrorSyncRuntime.HostPublisher.NotifySnapshotStarted();
            }
            return true;
        }, static peerId => RimCoopSession.HostServer?.CanStreamSnapshot(peerId) == true,
        maxChunksPerPeer: LiveSnapshotChunksPerPump);
        if (hadActiveTransfers && Sender.ActiveTransferCount == 0)
            ReclaimPostSnapshotGarbageBeforeGameplay();
    }

    /// <summary>
    /// Explicitly grants full-world snapshot disclosure permission to an authenticated peer
    /// and queues the Scribe snapshot immediately if the host is in a live Playing map.
    /// </summary>
    public static bool ApprovePeerSnapshotDisclosure(int peerId)
    {
        if (!RimCoopSession.IsHost || !PendingDisclosurePeers.Contains(peerId)) return false;
        var peer = RimCoopSession.GetAuthenticatedPeersSnapshot().FirstOrDefault(p => p.PeerId == peerId);
        if (peer == null) return false;
        PendingDisclosurePeers.Remove(peerId);
        RimCoopSession.RememberApproval(peer);
        StartApprovedSnapshot(peer);
        NotifyHostSyncStartedForPeers(new[] { peerId });
        return true;
    }

    public static IReadOnlyCollection<int> GetPendingDisclosurePeersSnapshot()
    {
        return PendingDisclosurePeers.ToArray();
    }

    public static int ApproveAllPendingPeers()
    {
        if (!RimCoopSession.IsHost || PendingDisclosurePeers.Count == 0) return 0;
        var pendingIds = PendingDisclosurePeers.ToArray();
        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        var toQueue = new List<int>(pendingIds.Length);
        for (int i = 0; i < pendingIds.Length; i++)
        {
            var peer = authPeers.FirstOrDefault(p => p.PeerId == pendingIds[i]);
            if (peer == null) continue;
            PendingDisclosurePeers.Remove(peer.PeerId);
            RimCoopSession.RememberApproval(peer);
            toQueue.Add(peer.PeerId);
        }
        if (toQueue.Count == 0) return 0;
        QueueSharedSnapshotForPeers(toQueue);
        NotifyHostSyncStartedForPeers(toQueue);
        return toQueue.Count;
    }

    /// <summary>
    /// Item 13: Re-streams an authoritative full-world snapshot to all already-approved ready peers
    /// (e.g., when a new dynamic map is created by a caravan encounter, quest site, or Odyssey Gravship).
    /// </summary>
    public static void ResyncAllReadyPeers()
    {
        if (!RimCoopSession.IsHost) return;
        Interlocked.Increment(ref _worldRevision);
        PendingIncrementalMapIds.Clear();
        _resyncPending = true;
    }

    public static void RequestIncrementalAddMapForReadyPeers(int mapId)
    {
        if (!RimCoopSession.IsHost || mapId < 0) return;
        Interlocked.Increment(ref _worldRevision);
        if (!_resyncPending)
            PendingIncrementalMapIds.Add(mapId);
    }

    private static void ExecuteResyncAllReadyPeers()
    {
        if (!RimCoopSession.IsHost || LongEventHandler.AnyEventNowOrWaiting || Current.ProgramState != ProgramState.Playing)
        {
            _resyncPending = true;
            return;
        }
        PendingIncrementalMapIds.Clear();
        var ready = ReadyPeers.ToArray();
        if (ready.Length == 0) return;
        for (int i = 0; i < ready.Length; i++)
        {
            ReadyPeers.Remove(ready[i]);
            SnapshotStartedPeers.Remove(ready[i]);
        }
        UpdateHostSyncAutoPause(forceSyncing: true);
        NotifyHostSyncStartedForPeers(ready);
        QueueSharedSnapshotForPeers(ready);
    }

    private static void ExecuteIncrementalAddMapsForReadyPeers()
    {
        if (!RimCoopSession.IsHost || !CanCaptureHostWorld)
            return;

        int[] requestedIds = PendingIncrementalMapIds.ToArray();
        PendingIncrementalMapIds.Clear();
        var ready = ReadyPeers.ToArray();
        if (ready.Length == 0 || requestedIds.Length == 0)
            return;

        var maps = Current.Game?.Maps;
        if (maps == null || maps.Count <= 1)
        {
            _resyncPending = true;
            ExecuteResyncAllReadyPeers();
            return;
        }

        var requestedSet = new HashSet<int>(requestedIds);
        var baseMaps = new List<Map>(maps.Count);
        var addedMaps = new List<Map>(requestedIds.Length);
        for (int i = 0; i < maps.Count; i++)
        {
            var m = maps[i];
            if (m == null || m.Disposed) continue;
            if (requestedSet.Contains(m.uniqueID))
            {
                if (m.wasSpawnedViaGravShipLanding)
                {
                    _resyncPending = true;
                    ExecuteResyncAllReadyPeers();
                    return;
                }
                addedMaps.Add(m);
            }
            else
            {
                baseMaps.Add(m);
            }
        }

        if (addedMaps.Count == 0 || baseMaps.Count == 0)
        {
            _resyncPending = true;
            ExecuteResyncAllReadyPeers();
            return;
        }

        // Flush pending mutations on pre-existing maps & incremental WorldReferences (new WorldPawns,
        // FactionRelations, Ideos, Relationships) to currently active peers BEFORE streaming <rimcoopAddMap>,
        // while discarding redundant per-thing spawn packets queued during MapGenerator for addedMaps.
        UpdateHostSyncAutoPause(forceSyncing: true);
        for (int i = 0; i < addedMaps.Count; i++)
            MirrorSyncRuntime.HostPublisher.DiscardPendingForAddedMapBeforeIncrementalSnapshot(addedMaps[i].uniqueID);
        MirrorSyncRuntime.HostPublisher.FlushBeforeSnapshot(Environment.TickCount64);

        for (int i = 0; i < ready.Length; i++)
        {
            ReadyPeers.Remove(ready[i]);
            SnapshotStartedPeers.Remove(ready[i]);
        }
        NotifyHostSyncStartedForPeers(ready);

        long revision = Interlocked.Read(ref _worldRevision);
        if (!TryCaptureHostIncrementalAddMapSnapshot(baseMaps, addedMaps, out byte[] rawXmlBytes, out int hostTick, out var linkedPortals))
        {
            Log.Warning("[RimCoop.Mirror] Incremental AddMap capture failed; falling back to full world snapshot.");
            QueueSharedSnapshotForPeers(ready);
            return;
        }

        if (linkedPortals is { Count: > 0 })
        {
            for (int i = 0; i < linkedPortals.Count; i++)
            {
                var lp = linkedPortals[i];
                if (lp.Spawned && lp.Map != null)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(lp, lp.Map);
            }
        }

        MirrorSyncRuntime.HostPublisher.SeedReferenceBaselineFromCurrentWorld();
        byte[] wireBytes = SnapshotProtocol.CompressPayloadForWire(rawXmlBytes);
        byte[] sha256 = SnapshotProtocol.ComputeSha256(wireBytes);
        Log.Message($"[RimCoop.Mirror] Captured incremental AddMap snapshot (maps=[{string.Join(",", addedMaps.Select(static m => m.uniqueID))}], portals={linkedPortals?.Count ?? 0}, raw={rawXmlBytes.Length:N0} B -> wire={wireBytes.Length:N0} B, tick={hostTick}) for {ready.Length} peer(s).");

        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        List<int>? queuedPeers = null;
        for (int i = 0; i < ready.Length; i++)
        {
            int peerId = ready[i];
            if (TryQueueCapturedSnapshotForPeer(peerId, authPeers, wireBytes, sha256, hostTick, revision))
                (queuedPeers ??= new List<int>(ready.Length)).Add(peerId);
            else
                ApprovedWaitingPeers.Add(peerId);
        }

        if (queuedPeers != null && queuedPeers.Count > 0)
        {
            PumpTransfers();
            RequeuePeersMissingSnapshotBegin(queuedPeers);
        }
    }

    internal static bool TryCaptureHostIncrementalAddMapSnapshot(
        IReadOnlyList<Map> baseMaps,
        IReadOnlyList<Map> addedMaps,
        out byte[] snapshotBytes,
        out int hostTick,
        out List<MapPortal>? linkedPortals)
    {
        snapshotBytes = Array.Empty<byte>();
        hostTick = 0;
        linkedPortals = null;
        if (!CanCaptureHostWorld || Current.Game?.World?.worldObjects == null || baseMaps.Count == 0 || addedMaps.Count == 0)
            return false;

        Sync.ThingScribeSerializer.NormalizeAllAuthoritativePawnsForSyncOnHost();

        try
        {
            var game = Current.Game;
            hostTick = Find.TickManager?.TicksGame ?? 0;
            string baseMapIdsCsv = string.Join(",", baseMaps.Select(static m => m.uniqueID.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            string addedMapIdsCsv = string.Join(",", addedMaps.Select(static m => m.uniqueID.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            int currentMapId = game.CurrentMap?.uniqueID ?? -1;
            var addedList = new List<Map>(addedMaps);
            var addedMapSet = new HashSet<Map>(addedMaps, ReferenceEqualityComparer.Instance);

            var addedParents = new HashSet<RimWorld.Planet.MapParent>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < addedMaps.Count; i++)
            {
                if (addedMaps[i]?.info?.parent is { } mp)
                    addedParents.Add(mp);
            }

            List<RimWorld.Planet.PocketMapParent>? addedPocketMapParents = null;
            if (game.World.pocketMaps is { Count: > 0 } worldPocketMaps && addedParents.Count > 0)
            {
                for (int i = 0; i < worldPocketMaps.Count; i++)
                {
                    var pmp = worldPocketMaps[i];
                    if (pmp != null && addedParents.Contains(pmp))
                        (addedPocketMapParents ??= new List<RimWorld.Planet.PocketMapParent>()).Add(pmp);
                }
            }
            if (addedPocketMapParents == null)
            {
                foreach (var parent in addedParents)
                {
                    if (parent is RimWorld.Planet.PocketMapParent pmp)
                        (addedPocketMapParents ??= new List<RimWorld.Planet.PocketMapParent>()).Add(pmp);
                }
            }

            List<string>? portalLinks = null;
            List<MapPortal>? foundLinkedPortals = null;
            for (int m = 0; m < baseMaps.Count; m++)
            {
                var bm = baseMaps[m];
                if (bm?.listerBuildings == null) continue;
                void ScanBuildings(IReadOnlyList<Building>? buildings)
                {
                    if (buildings == null) return;
                    for (int b = 0; b < buildings.Count; b++)
                    {
                        if (buildings[b] is MapPortal portal &&
                            portal.PocketMap is { } pm &&
                            addedMapSet.Contains(pm))
                        {
                            (foundLinkedPortals ??= new List<MapPortal>()).Add(portal);
                            string spec = string.Join("|",
                                bm.uniqueID.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                portal.thingIDNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                pm.uniqueID.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                (portal.exit?.thingIDNumber ?? -1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            (portalLinks ??= new List<string>()).Add(spec);
                        }
                    }
                }
                ScanBuildings(bm.listerBuildings.allBuildingsColonist);
                ScanBuildings(bm.listerBuildings.allBuildingsNonColonist);
            }
            linkedPortals = foundLinkedPortals;

            int initialCap = Math.Clamp(addedList.Count * 12 * 1024 * 1024, 4 * 1024 * 1024, 64 * 1024 * 1024);
            using var memoryStream = new MemoryStream(capacity: initialCap);
            if (!TryInitInMemorySnapshotSaving(Scribe.saver, memoryStream, "rimcoopAddMap"))
                return false;

            try
            {
                ScribeMetaHeaderUtility.WriteMetaHeader();
                Scribe_Values.Look<string>(ref baseMapIdsCsv!, "baseMapIds");
                Scribe_Values.Look<string>(ref addedMapIdsCsv!, "addedMapIds");
                Scribe_Values.Look(ref hostTick, "hostTick");
                Scribe_Values.Look(ref currentMapId, "currentMapId", -1);
                UniqueIDsManager? uids = game.uniqueIDsManager;
                Scribe_Deep.Look(ref uids, "uniqueIDsManager");
                RimWorld.Planet.WorldObjectsHolder? worldObjects = game.World.worldObjects;
                Scribe_Deep.Look(ref worldObjects, "worldObjects");
                if (addedPocketMapParents is { Count: > 0 })
                    Scribe_Collections.Look(ref addedPocketMapParents, "addedPocketMapParents", LookMode.Deep);
                if (portalLinks is { Count: > 0 })
                    Scribe_Collections.Look(ref portalLinks, "portalLinks", LookMode.Value);
                using (new FullThingSaveScope())
                    Scribe_Collections.Look(ref addedList, "addedMaps", LookMode.Deep);
            }
            finally
            {
                Scribe.saver.FinalizeSaving();
            }

            snapshotBytes = memoryStream.ToArray();
            return snapshotBytes.Length > 0 && snapshotBytes.Length <= SnapshotProtocol.MaxSnapshotBytes;
        }
        catch (Exception ex)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
                Scribe.saver.ForceStop();
            Log.Warning($"[RimCoop.Mirror] Failed to capture incremental AddMap snapshot: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Resolves our internal mirror save token to the isolated temp snapshot path so
    /// GenFilePaths.FilePathForSavedGame never touches the user's Saves directory.
    /// </summary>
    internal static bool TryResolvePendingSnapshotPath(string fileName, out string resolvedPath)
    {
        string? mappedPath = null;
        bool isCurrentPending = false;
        lock (LoadTokenLock)
        {
            if (!string.IsNullOrEmpty(fileName) && ActiveLoadTokenPaths.TryGetValue(fileName, out mappedPath))
            {
                isCurrentPending = _isLoadingMirror && string.Equals(fileName, _pendingSaveToken, StringComparison.Ordinal);
            }
        }

        if (!string.IsNullOrEmpty(mappedPath))
        {
            _resolvedLoadToken = fileName;
            resolvedPath = mappedPath;
            if (isCurrentPending)
            {
                // A native load can also return early without throwing or running FinalizeInit.
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    if (_isLoadingMirror && _pendingSaveToken == fileName)
                    {
                        Log.Warning("[RimCoop.Mirror] Native load ended before Game.FinalizeInit.");
                        _isLoadingMirror = false;
                        GenScene.GoToMainMenu();
                    }
                });
            }
            return true;
        }

        resolvedPath = string.Empty;
        return false;
    }

    // InitNewGame enters Playing before StartedNewGame callbacks finish on the loading
    // thread. Do not flush or start the shared Scribe writer during that interval.
    private static bool CanCaptureHostWorld =>
        UnityData.IsInMainThread && !LongEventHandler.AnyEventNowOrWaiting &&
        Scribe.mode == LoadSaveMode.Inactive && Current.ProgramState == ProgramState.Playing &&
        Current.Game?.CurrentMap != null &&
        !IsGravshipCutsceneActive;

    internal static bool CanCaptureHostWorldForCutsceneState(bool cutsceneInProgress) => !cutsceneInProgress;

    /// <summary>
    /// Exports Current.Game using RimWorld's native ScribeSaver directly into an in-memory buffer
    /// (zero temp disk I/O, immune to temp-drive exhaustion, never touching the user's Saves directory)
    /// and returns its compact UTF-8 XML bytes.
    /// </summary>
    public static bool TryCaptureHostGameSnapshot(out byte[] snapshotBytes, out int hostTick)
    {
        snapshotBytes = Array.Empty<byte>();
        hostTick = 0;

        if (!CanCaptureHostWorld)
        {
            return false;
        }

        Sync.ThingScribeSerializer.NormalizeAllAuthoritativePawnsForSyncOnHost();

        string? fallbackTempPath = null;
        var stackLetters = Find.LetterStack != null
            ? LetterStackLettersField?.GetValue(Find.LetterStack) as IList<Letter>
            : null;
        var withheldLetters = TemporarilyWithholdUnarchivedLetters(
            stackLetters,
            Find.Archive?.ArchivablesListForReading);
        using var withheldOrphanPawns = Sync.SnapshotPawnCollections.TemporarilyWithholdOrphanPawnRefsForHostSnapshot(Current.Game);
        using var scrubbedPossession = Commands.PeerPossessionRegistry.Shared.EnterHostSnapshotScrubScope();
        try
        {
            hostTick = Find.TickManager?.TicksGame ?? 0;
            int mapCount = Math.Max(1, Current.Game?.Maps?.Count ?? 1);
            int initialCapacity = Math.Clamp(mapCount * 32 * 1024 * 1024, 32 * 1024 * 1024, 128 * 1024 * 1024);
            using var memoryStream = new MemoryStream(capacity: initialCapacity);
            bool inMemory = TryInitInMemorySnapshotSaving(Scribe.saver, memoryStream, "savegame");
            if (!inMemory)
            {
                fallbackTempPath = Path.Combine(Path.GetTempPath(), $"rimcoop_host_snap_{Guid.NewGuid():N}.rws");
                Scribe.saver.InitSaving(fallbackTempPath, "savegame");
            }
            try
            {
                ScribeMetaHeaderUtility.WriteMetaHeader();
                Game? game = Current.Game;
                using (new FullThingSaveScope())
                    Scribe_Deep.Look(ref game, "game");
            }
            finally
            {
                Scribe.saver.FinalizeSaving();
            }

            snapshotBytes = inMemory ? memoryStream.ToArray() : File.ReadAllBytes(fallbackTempPath!);
            return snapshotBytes.Length > 0 && snapshotBytes.Length <= SnapshotProtocol.MaxSnapshotBytes;
        }
        catch (Exception ex)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
                Scribe.saver.ForceStop();
            Log.Error($"[RimCoop.Mirror] Failed to capture host game snapshot: {ex}");
            return false;
        }
        finally
        {
            RestoreWithheldLetters(stackLetters, withheldLetters);
            if (fallbackTempPath != null)
                TryDeleteFile(fallbackTempPath);
        }
    }

    internal static bool TryInitInMemorySnapshotSaving(ScribeSaver? saver, MemoryStream stream, string documentElementName)
    {
        if (saver == null || stream == null || string.IsNullOrEmpty(documentElementName) ||
            SaverSaveStreamField == null || SaverWriterField == null)
        {
            return false;
        }
        if (Scribe.mode != LoadSaveMode.Inactive)
            return false;
        if (saver.CurPath != null)
            saver.ForceStop();

        try
        {
            Scribe.mode = LoadSaveMode.Saving;
            SaverSaveStreamField.SetValue(saver, stream);
            var settings = new System.Xml.XmlWriterSettings
            {
                Indent = false,
                NewLineHandling = System.Xml.NewLineHandling.None
            };
            var writer = System.Xml.XmlWriter.Create(stream, settings);
            SaverWriterField.SetValue(saver, writer);
            writer.WriteStartDocument();
            saver.EnterNode(documentElementName);
            return true;
        }
        catch
        {
            saver.ForceStop();
            throw;
        }
    }

    internal static int SweepStaleSnapshotTempFiles(string directory, TimeSpan minAge, DateTime? utcNow = null)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return 0;

        DateTime cutoff = (utcNow ?? DateTime.UtcNow) - minAge;
        int removed = 0;
        string[] patterns = { "rimcoop_host_snap_*.rws", $"{MirrorSaveTokenPrefix}*.rws" };
        foreach (string pattern in patterns)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                continue;
            }
            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                try
                {
                    if (File.GetLastWriteTimeUtc(file) <= cutoff)
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
                catch (Exception) { }
            }
        }
        return removed;
    }

    /// <summary>
    /// PLAY-14: Third-party mods (such as Better GC) sometimes call <c>LetterStack.ReceiveLetter(letter)</c>
    /// followed by <c>Find.Archive.Remove(letter)</c>, leaving a reference-only entry in <c>LetterStack.letters</c>
    /// that is not deep-saved by <see cref="Archive"/> and triggers a vanilla Scribe warning on snapshot capture.
    /// Temporarily withholds any unarchived letter during snapshot save and restores it at its original index.
    /// </summary>
    internal static List<(int Index, Letter Letter)>? TemporarilyWithholdUnarchivedLetters(
        IList<Letter>? stackLetters,
        IList<IArchivable>? archivables)
    {
        if (stackLetters == null || stackLetters.Count == 0 || archivables == null)
            return null;

        HashSet<IArchivable>? archivedSet = null;
        List<(int Index, Letter Letter)>? withheld = null;
        for (int i = stackLetters.Count - 1; i >= 0; i--)
        {
            var letter = stackLetters[i];
            if (letter == null) continue;
            archivedSet ??= new HashSet<IArchivable>(archivables);
            if (!archivedSet.Contains(letter))
            {
                withheld ??= new List<(int Index, Letter Letter)>();
                withheld.Add((i, letter));
                stackLetters.RemoveAt(i);
            }
        }
        return withheld;
    }

    internal static void RestoreWithheldLetters(
        IList<Letter>? stackLetters,
        List<(int Index, Letter Letter)>? withheld)
    {
        if (stackLetters == null || withheld == null || withheld.Count == 0)
            return;

        // withheld was collected back-to-front; restore front-to-back so original indices match
        for (int i = withheld.Count - 1; i >= 0; i--)
        {
            var (idx, letter) = withheld[i];
            int clamped = Math.Clamp(idx, 0, stackLetters.Count);
            stackLetters.Insert(clamped, letter);
        }
    }

    // Verse uses this flag in both branches of Map.ExposeData. Full records keep the
    // original ThingID before cross-reference resolution, without patching the save API.
    internal readonly struct FullThingSaveScope : IDisposable
    {
        private readonly bool _previous;
        public FullThingSaveScope()
        {
            _previous = Scribe.saver.savingForDebug;
            Scribe.saver.savingForDebug = true;
        }
        public void Dispose() => Scribe.saver.savingForDebug = _previous;
    }

    private static bool IsPeerAuthorizedForSnapshotDisclosure(AuthenticatedPeer peer) =>
        AllowAutomaticSnapshotDisclosure ||
        RimCoopSession.HasResumeApproval(peer) ||
        (SnapshotDisclosureAuthorizer?.Invoke(peer) == true);

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        if (!RimCoopSession.IsHost || RimCoopSession.HostEpoch <= 0) return;
        UpdateHostWorld();
        ShortDisconnectReplayService.Shared.NotifyHostPeerAuthenticated(peer.PeerId, peer.ResumeKey);

        bool hasResumeApproval = RimCoopSession.HasResumeApproval(peer);
        bool disclosed = IsPeerAuthorizedForSnapshotDisclosure(peer);

        string displayName = string.IsNullOrWhiteSpace(peer.PlayerName) ? $"#{peer.PeerId}" : peer.PlayerName;
        if (disclosed)
        {
            long nowMs = Environment.TickCount64;
            if (hasResumeApproval && ShortDisconnectReplayService.Shared.HasActiveResumeWindow(nowMs))
            {
                HostSyncPublisher.SyncHostReplayWorldBinding();
                ShortDisconnectReplayService.Shared.RegisterAwaitingResumeOfferPeer(peer.PeerId, nowMs);
                return;
            }

            StartApprovedSnapshot(peer);
            _suppressHostSyncStartedToastUntilMs = Environment.TickCount64 + 800;
            if (PlayDataLoader.Loaded && UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing)
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_HostPeerJoinedMsg".Translate(displayName), MessageTypeDefOf.PositiveEvent, historical: false));
            }
            return;
        }

        PendingDisclosurePeers.Add(peer.PeerId);
        if (UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing)
        {
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_HostPeerWaitingMsg".Translate(displayName), MessageTypeDefOf.NeutralEvent, historical: false));
        }
        Log.Message($"[RimCoop.Mirror] Peer {peer.PeerId} passed mod-list handshake; awaiting explicit full-world snapshot disclosure approval.");
    }

    private static void StartApprovedSnapshot(AuthenticatedPeer peer)
    {
        if (!IsPeerAuthorizedForSnapshotDisclosure(peer))
        {
            ApprovedWaitingPeers.Remove(peer.PeerId);
            PendingDisclosurePeers.Add(peer.PeerId);
            return;
        }
        RimCoopSession.RememberApproval(peer);
        if (!TryQueueSnapshotForPeer(peer.PeerId))
            ApprovedWaitingPeers.Add(peer.PeerId);
    }

    private static void QueueSharedSnapshotForPeers(IReadOnlyList<int> peerIds)
    {
        if (peerIds.Count == 0) return;
        if (!CanCaptureHostWorld)
        {
            ApprovedWaitingPeers.UnionWith(peerIds);
            return;
        }
        UpdateHostSyncAutoPause(forceSyncing: true);
        MirrorSyncRuntime.HostPublisher.FlushBeforeSnapshot(Environment.TickCount64);
        long revision = Interlocked.Read(ref _worldRevision);
        if (!TryCaptureHostGameSnapshot(out byte[] rawBytes, out int hostTick))
        {
            Log.Warning($"[RimCoop.Mirror] Shared snapshot capture failed for {peerIds.Count} peer(s).");
            for (int i = 0; i < peerIds.Count; i++)
                ApprovedWaitingPeers.Add(peerIds[i]);
            return;
        }
        MirrorSyncRuntime.HostPublisher.SeedReferenceBaselineFromCurrentWorld();

        byte[] bytes = SnapshotProtocol.CompressPayloadForWire(rawBytes);
        byte[] sha256 = SnapshotProtocol.ComputeSha256(bytes);
        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        List<int>? queuedPeers = null;
        for (int i = 0; i < peerIds.Count; i++)
        {
            int peerId = peerIds[i];
            if (TryQueueCapturedSnapshotForPeer(peerId, authPeers, bytes, sha256, hostTick, revision))
                (queuedPeers ??= new List<int>(peerIds.Count)).Add(peerId);
            else
                ApprovedWaitingPeers.Add(peerId);
        }

        if (queuedPeers != null && queuedPeers.Count > 0)
        {
            PumpTransfers();
            RequeuePeersMissingSnapshotBegin(queuedPeers);
        }
    }

    internal static int RequeuePeersMissingSnapshotBegin(IReadOnlyList<int> queuedPeers)
    {
        int requeued = 0;
        for (int i = 0; i < queuedPeers.Count; i++)
        {
            int peerId = queuedPeers[i];
            if (!SnapshotStartedPeers.Contains(peerId))
            {
                Sender.CancelPeer(peerId);
                Snapshots.Remove(peerId);
                ApprovedWaitingPeers.Add(peerId);
                requeued++;
            }
        }
        return requeued;
    }

    private static bool TryQueueSnapshotForPeer(int peerId)
    {
        if (!CanCaptureHostWorld) return false;
        UpdateHostSyncAutoPause(forceSyncing: true);
        MirrorSyncRuntime.HostPublisher.FlushBeforeSnapshot(Environment.TickCount64);
        long revision = Interlocked.Read(ref _worldRevision);
        if (!TryCaptureHostGameSnapshot(out byte[] rawBytes, out int hostTick))
        {
            Log.Warning($"[RimCoop.Mirror] Snapshot capture failed for peer {peerId}.");
            return false;
        }
        MirrorSyncRuntime.HostPublisher.SeedReferenceBaselineFromCurrentWorld();

        byte[] bytes = SnapshotProtocol.CompressPayloadForWire(rawBytes);
        rawBytes = Array.Empty<byte>();
        byte[] sha256 = SnapshotProtocol.ComputeSha256(bytes);
        var authPeers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        bool queued = TryQueueCapturedSnapshotForPeer(peerId, authPeers, bytes, sha256, hostTick, revision);
        bytes = Array.Empty<byte>();
        if (!queued)
            return false;

        PumpTransfers();
        if (!SnapshotStartedPeers.Contains(peerId))
        {
            Sender.CancelPeer(peerId);
            Snapshots.Remove(peerId);
            return false;
        }
        return true;
    }

    private static bool TryQueueCapturedSnapshotForPeer(
        int peerId,
        IReadOnlyList<AuthenticatedPeer> authPeers,
        byte[] bytes,
        byte[] sha256,
        int hostTick, long revision)
    {
        var peer = authPeers.FirstOrDefault(p => p.PeerId == peerId);
        if (peer != null && !peer.Compatibility.IsExactMatch)
        {
            var prepared = HostDefCatalogBuilder.PrepareInitialCatalogForPeer(peer, RimCoopSession.HostEpoch);
            byte[] encodedCatalog = DefCatalogCodec.Encode(prepared.Payload);
            if (!RimCoopSession.TrySendToPeer(peerId, PacketType.DefCatalogSync, encodedCatalog))
            {
                MirrorCompatibilityRegistry.RecordHostCatalogRetry(peerId);
                Log.Warning($"[RimCoop.Mirror] Failed to send DefCatalogSync to peer {peerId} (baseline uncommitted for retry).");
                return false;
            }
            HostDefCatalogBuilder.CommitPreparedCatalog(prepared);
            Log.Message($"[RimCoop.Mirror] Sent DefCatalogSync ({encodedCatalog.Length:N0} B, missingMods={prepared.Payload.MissingModNames.Count}, entries={prepared.Payload.Entries.Count}) to peer {peerId}.");
        }
        else
        {
            HostDefCatalogBuilder.ClearPeer(peerId);
            MirrorCompatibilityRegistry.ClearHostPeer(peerId);
        }

        var id = Sender.QueueSnapshot(peerId, RimCoopSession.HostEpoch, hostTick, bytes, sha256);
        var sentSnapshot = new SentSnapshot(id, RimCoopSession.HostEpoch, revision, hostTick, sha256);
        Snapshots[peerId] = sentSnapshot;
        var authPeer = authPeers.FirstOrDefault(p => p.PeerId == peerId);
        if (authPeer != null && authPeer.ResumeKey != Guid.Empty)
            SnapshotsByResumeKey[authPeer.ResumeKey] = sentSnapshot;
        Log.Message($"[RimCoop.Mirror] Queued world snapshot ({bytes.Length:N0} B, tick={hostTick}) for peer {peerId}.");
        return true;
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        Sender.CancelPeer(peerId);
        HostDefCatalogBuilder.ClearPeer(peerId);
        MirrorCompatibilityRegistry.ClearHostPeer(peerId);
        MirrorSyncRuntime.HostPublisher.ClearPeerCompatibilityQueue(peerId);
        PendingDisclosurePeers.Remove(peerId);
        ApprovedWaitingPeers.Remove(peerId);
        Snapshots.Remove(peerId);
        SnapshotStartedPeers.Remove(peerId);
        ReadyPeers.Remove(peerId);
        UpdateHostSyncAutoPause();
    }

    internal static void HandleSnapshotReady(int peerId, ReadOnlySpan<byte> payload)
    {
        if (Sender.HasPendingSnapshot(peerId) || !Snapshots.TryGetValue(peerId, out var sent)) return;
        if (!SnapshotProtocol.TryDecodeEnd(payload, out var ready) || ready.HostEpoch != RimCoopSession.HostEpoch ||
            ready.SnapshotId != sent.Id || ready.HostTick != sent.Tick || !ready.Sha256.AsSpan().SequenceEqual(sent.Hash)) return;
        if (sent.Revision != Interlocked.Read(ref _worldRevision))
        {
            // Finish the old transfer before starting another native load for this peer.
            Snapshots.Remove(peerId);
            ReadyPeers.Remove(peerId);
            SnapshotStartedPeers.Remove(peerId);
            ApprovedWaitingPeers.Add(peerId);
            _nextSnapshotRetryMs = 0;
            return;
        }
        if (!ReadyPeers.Add(peerId)) return;
        UpdateHostSyncAutoPause();
        MirrorSyncRuntime.HostPublisher.SendCurrentTickSyncToPeer(peerId);
        HostSyncPublisher.SyncHostReplayWorldBinding();
        ShortDisconnectReplayService.Shared.NotifyHostPeerReady(peerId);
        RimCoopSession.TrySendToPeer(peerId, PacketType.ReplayResumeSync, ShortDisconnectReplayService.Shared.EncodeHostWatermark());
        WorldEventSync.SendActiveHostDialogsToPeer(peerId);
        WorldEventSync.SendUnarchivedHostLettersToPeer(peerId);
        NotifyHostSyncCompletedForPeer(peerId);
    }

    internal static void HandleReplayResumeOnHost(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!RimCoopSession.IsHost || RimCoopSession.HostEpoch <= 0)
            return;

        long nowMs = Environment.TickCount64;
        if (payload.Length > 0 &&
            (ReplayResumeWireKind)payload[0] is ReplayResumeWireKind.ResumeOffer
                or ReplayResumeWireKind.ResumeVerifyReport
                or ReplayResumeWireKind.ResumeVerifyReportChunk)
        {
            MirrorSyncRuntime.HostPublisher.FlushForReplayResume(nowMs);
        }

        HostSyncPublisher.SyncHostReplayWorldBinding();
        var maps = Current.Game?.Maps;
        int mapCount = maps?.Count ?? 0;
        Map? singleMap = mapCount == 1 ? maps![0] : null;
        bool isApproved = IsPeerAuthorizedForSnapshotDisclosure(peer);
        byte perms = (byte)PeerPermissionManager.Shared.GetPermissions(peer.PeerId);

        bool handled = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
            peer,
            payload,
            nowMs,
            isApproved,
            Commands.ColonyStateSync.HasActivePeerTrade(peer.PeerId),
            mapCount,
            singleMap,
            perms,
            static (pid, pt, bytes) => RimCoopSession.TrySendToPeer(pid, pt, bytes, dropIfFull: false),
            PromoteResumedPeerReady,
            static (pid, reason) => FallbackToFullSnapshotForPeer(pid, reason.ToString()),
            (map, diffs) => MirrorSyncRuntime.HostPublisher.TrySendOnePassCatchupRepairs(peer.PeerId, map, diffs, nowMs),
            static (map, residualDiffs) =>
            {
                for (int i = 0; i < residualDiffs.Count; i++)
                {
                    if (residualDiffs[i].HostThing is { Spawned: true } ht)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(ht, map);
                }
            },
            ProbeReplayQueueSnapshot,
            IsHostPeerConnected);

        if (!handled &&
            isApproved &&
            payload.Length >= 9 &&
            (ReplayResumeWireKind)payload[0] == ReplayResumeWireKind.ResumeRequestFullSnapshot &&
            Snapshots.ContainsKey(peer.PeerId) &&
            !ReadyPeers.Contains(peer.PeerId))
        {
            FallbackToFullSnapshotForPeer(peer.PeerId, "ClientIncrementalFallbackToFullSnapshot");
        }
    }

    private static readonly System.Reflection.FieldInfo? StreamPeerHighQueueField =
        typeof(StreamPeer).GetField("_highPriorityQueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? StreamPeerNormalQueueField =
        typeof(StreamPeer).GetField("_normalQueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? StreamPeerQueuedBytesField =
        typeof(StreamPeer).GetField("_queuedWireBytes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static StreamPeer? FindHostStreamPeer(int peerId)
    {
        var server = RimCoopSession.HostServer;
        if (server == null) return null;
        foreach (var p in server.GetPeersSnapshot())
        {
            if (p.PeerId == peerId)
                return p;
        }
        return null;
    }

    private static bool IsHostPeerConnected(int peerId)
    {
        var peer = FindHostStreamPeer(peerId);
        return peer != null && peer.IsConnected;
    }

    private static ReplayQueueSnapshot ProbeReplayQueueSnapshot(int peerId)
    {
        var peer = FindHostStreamPeer(peerId);
        if (peer == null)
            return new ReplayQueueSnapshot(0, 0, 0, IsConnected: false, CanEnqueueReliable: false, Known: true);

        bool connected = peer.IsConnected;
        bool canEnqueue = connected && peer.CanEnqueue(dropIfFull: false);
        int hiDepth = 0;
        int normDepth = 0;
        long queuedBytes = 0;
        bool known = false;
        try
        {
            if (StreamPeerHighQueueField?.GetValue(peer) is System.Collections.ICollection hi)
            {
                hiDepth = hi.Count;
                known = true;
            }
            if (StreamPeerNormalQueueField?.GetValue(peer) is System.Collections.ICollection norm)
            {
                normDepth = norm.Count;
                known = true;
            }
            if (StreamPeerQueuedBytesField?.GetValue(peer) is long qb)
            {
                queuedBytes = qb;
                known = true;
            }
        }
        catch
        {
            known = false;
        }

        return new ReplayQueueSnapshot(hiDepth, normDepth, queuedBytes, connected, canEnqueue, known);
    }

    internal static void PromoteResumedPeerReady(int peerId)
    {
        if (!RimCoopSession.IsHost) return;
        var peer = RimCoopSession.GetAuthenticatedPeersSnapshot().FirstOrDefault(p => p.PeerId == peerId);
        if (peer == null) return;
        if (!IsPeerAuthorizedForSnapshotDisclosure(peer))
        {
            ApprovedWaitingPeers.Remove(peerId);
            ReadyPeers.Remove(peerId);
            PendingDisclosurePeers.Add(peerId);
            return;
        }

        PendingDisclosurePeers.Remove(peerId);
        ApprovedWaitingPeers.Remove(peerId);
        RimCoopSession.RememberApproval(peer);
        if (peer.ResumeKey != Guid.Empty &&
            SnapshotsByResumeKey.TryGetValue(peer.ResumeKey, out var prevSent) &&
            prevSent.HostEpoch == RimCoopSession.HostEpoch &&
            prevSent.Revision == Interlocked.Read(ref _worldRevision))
        {
            Snapshots[peerId] = prevSent;
        }
        SnapshotStartedPeers.Add(peerId);
        bool newlyReady = ReadyPeers.Add(peerId);
        UpdateHostSyncAutoPause();
        ShortDisconnectReplayService.Shared.NotifyHostPeerReady(peerId);
        RimCoopSession.TrySendToPeer(peerId, PacketType.ReplayResumeSync, ShortDisconnectReplayService.Shared.EncodeHostWatermark());
        MirrorSyncRuntime.HostPublisher.ForceImmediateTickAndPoseFlush(Environment.TickCount64);
        WorldEventSync.SendActiveHostDialogsToPeer(peerId);
        WorldEventSync.SendUnarchivedHostLettersToPeer(peerId);
        if (newlyReady)
            NotifyHostSyncCompletedForPeer(peerId);
    }

    internal static void FallbackToFullSnapshotForPeer(int peerId, string reason)
    {
        if (!RimCoopSession.IsHost) return;
        var peer = RimCoopSession.GetAuthenticatedPeersSnapshot().FirstOrDefault(p => p.PeerId == peerId);
        if (peer == null) return;

        ShortDisconnectReplayService.Shared.RemovePeer(peerId);
        Sender.CancelPeer(peerId);
        Snapshots.Remove(peerId);
        SnapshotStartedPeers.Remove(peerId);
        ReadyPeers.Remove(peerId);

        if (!IsPeerAuthorizedForSnapshotDisclosure(peer))
        {
            ApprovedWaitingPeers.Remove(peerId);
            PendingDisclosurePeers.Add(peerId);
            Log.Message($"[RimCoop.Mirror] Peer {peerId} snapshot fallback blocked ({reason}); awaiting explicit full-world snapshot disclosure approval.");
            return;
        }

        Log.Message($"[RimCoop.Mirror] Peer {peerId} falling back to full world snapshot ({reason}).");
        StartApprovedSnapshot(peer);
        NotifyHostSyncStartedForPeers(new[] { peerId });
    }

    public const int MaxSinglePeerAutoRecoveries = 3;

    public static bool TryRequestSinglePeerSnapshotResync(int peerId, string reason)
    {
        if (!RimCoopSession.IsHost || peerId <= 0) return false;
        int attempts = MirrorCompatibilityRegistry.RecordHostSinglePeerRecovery(peerId, reason);
        if (attempts > MaxSinglePeerAutoRecoveries)
        {
            Log.Warning($"[RimCoop.ModCompat] Peer {peerId} exceeded single-peer recovery cap ({MaxSinglePeerAutoRecoveries}): {reason}. Isolating peer without whole-room reload.");
            return false;
        }
        FallbackToFullSnapshotForPeer(peerId, $"single-peer-recovery#{attempts}:{reason}");
        return true;
    }

    private static void UpdateHostWorld()
    {
        var world = Current.Game;
        if (!_hostWorldChanging && ReferenceEquals(_hostWorld, world)) return;

        // A save load passes through several transient Game instances. Drop peers once when the
        // committed world goes away, then wait for the new world to settle before committing it.
        bool stable = world != null && UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing &&
                      !LongEventHandler.AnyEventNowOrWaiting;
        if (_hostWorld == null && !_hostWorldChanging)
        {
            if (stable) _hostWorld = world;
            return;
        }

        if (!_hostWorldChanging)
        {
            _hostWorldChanging = true;
            ResetHostState();
            Commands.CommandSessionBridge.ResetSession();
            RimCoopSession.RotateHostEpoch();
            foreach (var peer in RimCoopSession.GetAuthenticatedPeersSnapshot())
                RimCoopSession.HostServer?.DisconnectPeer(peer.PeerId);
        }

        if (!stable) return;
        _hostWorld = world;
        _hostWorldChanging = false;
    }

    internal static bool ShouldResyncAnchoredGravshipTakeoff(
        bool cutsceneInProgress,
        bool hasTrackedAnchoredMap,
        bool anchoredMapStillAlive,
        bool resyncAlreadyPending,
        int readyPeerCount) =>
        !cutsceneInProgress && hasTrackedAnchoredMap && anchoredMapStillAlive && !resyncAlreadyPending && readyPeerCount > 0;

    private static void TrackHostAnchoredGravshipTakeoff()
    {
        if (!PlayDataLoader.Loaded || !ModsConfig.OdysseyActive || Current.ProgramState != ProgramState.Playing)
        {
            _hostGravshipTakeoffAnchoredMap = null;
            return;
        }

        bool inCutscene = WorldComponent_GravshipController.CutsceneInProgress;
        if (inCutscene)
        {
            if (Current.Game?.World != null && Find.GravshipController is { } gc &&
                GravshipControllerIsTakeoffField?.GetValue(gc) is true &&
                GravshipControllerMapHasGravAnchorField?.GetValue(gc) is true &&
                GravshipControllerMapField?.GetValue(gc) is Map takeoffMap)
            {
                _hostGravshipTakeoffAnchoredMap = takeoffMap;
            }
            return;
        }

        if (_hostGravshipTakeoffAnchoredMap is { } anchoredMap)
        {
            _hostGravshipTakeoffAnchoredMap = null;
            bool mapStillAlive = !anchoredMap.Disposed && Current.Game?.Maps?.Contains(anchoredMap) == true;
            if (ShouldResyncAnchoredGravshipTakeoff(false, true, mapStillAlive, _resyncPending, ReadyPeers.Count))
            {
                ResyncAllReadyPeers();
            }
        }
    }

    private static void ResetHostState()
    {
        _hostGravshipTakeoffAnchoredMap = null;
        _hostAutoPausedForSync = false;
        _hostUserOverrodeAutoPause = false;
        _hostSpeedBeforeSyncPause = TimeSpeed.Normal;
        Sender.CancelAll();
        HostDefCatalogBuilder.ResetAll();
        MirrorCompatibilityRegistry.ClearAllHostState();
        PendingDisclosurePeers.Clear();
        ApprovedWaitingPeers.Clear();
        _nextSnapshotRetryMs = 0;
        _suppressHostSyncStartedToastUntilMs = 0;
        Snapshots.Clear();
        SnapshotsByResumeKey.Clear();
        _resyncPending = false;
        PendingIncrementalMapIds.Clear();
        Interlocked.Exchange(ref _worldRevision, 0);
        SnapshotStartedPeers.Clear();
        ReadyPeers.Clear();
        RimCoopSession.ClearResumeApprovals();
        ShortDisconnectReplayService.Shared.ResetAll();
        MirrorSyncRuntime.HostPublisher.Reset();
        Commands.UniversalConfigDialogRelay.ResetSessionTracking();
        Commands.GlobalAndDlcDialogSync.ResetSessionTracking();
        Commands.UniversalFilterRelay.ResetSessionTracking();
        Commands.UniversalWindowSideEffectRelay.ResetSessionTracking();
        Commands.UniversalGizmoInteractionObserver.ResetSessionTracking();
        WorldEventSync.Reset();
    }

    internal static void ResetSession()
    {
        if (IsCurrentGameMirror) MirrorDesignatorGuard.Reset();
        ResetHostState();
        _hostWorld = null;
        _hostWorldChanging = false;
        if (!IsCurrentGameMirror)
            MirrorSurrogateDefRegistry.ClearAll();
        ResetClientTransfer();
        ResetGravshipCutsceneState();
    }

    internal static void SuspendClientForResume()
    {
        if (IsCurrentGameMirror) MirrorDesignatorGuard.Reset();
        ResetClientTransfer();
        ResetGravshipCutsceneState();
    }

    internal static void NotifyClientDisconnectingBeforeReset(long nowMs)
    {
        bool isMirrorLive = IsCurrentGameMirror && Current.ProgramState == ProgramState.Playing && Current.Game != null;
        var maps = Current.Game?.Maps;
        int mapCount = maps?.Count ?? 0;
        int singleMapId = mapCount == 1 && maps![0] != null && !maps[0].Disposed ? maps[0].uniqueID : -1;
        bool hadPendingOps = Commands.ClientCommandOutbox.Shared.InFlightCount > 0 || Commands.ColonyStateSync.HasPendingTrade;
        ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(isMirrorLive, mapCount, singleMapId, hadPendingOps, nowMs);
    }

    private static void OnClientAuthenticated(WelcomePayload welcome)
    {
        MirrorDesignatorGuard.Reset();
        ResetClientTransfer();
        string localFp = RimCoopSession.CaptureLocalModManifest().FingerprintHex;
        bool isAsymmetric = !string.IsNullOrEmpty(welcome.ManifestHash) &&
                            !string.Equals(welcome.ManifestHash, localFp, StringComparison.OrdinalIgnoreCase);
        _snapshotGeneration = RimCoopSession.ClientConnection?.ActiveGeneration ?? 0;
        Receiver.BindEpoch(welcome.HostEpoch);

        long nowMs = Environment.TickCount64;
        if (ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, nowMs, out byte[] offerWire))
        {
            RimCoopSession.TrySendToHost(PacketType.ReplayResumeSync, offerWire);
        }
        else
        {
            MirrorCompatibilityRegistry.BeginClientSession(welcome.HostEpoch, isAsymmetric);
            RimCoopSession.TrySendToHost(
                PacketType.ReplayResumeSync,
                ShortDisconnectReplayService.EncodeRequestFullSnapshot(welcome.HostEpoch));
        }
    }

    internal static void MarkClientResumedReady(long expectedEpoch)
    {
        if (!RimCoopSession.IsMirrorClient || !RimCoopSession.IsClientAuthenticated || !IsCurrentGameMirror)
            return;
        if (RimCoopSession.HostEpoch != expectedEpoch)
            return;

        _snapshotGeneration = RimCoopSession.ClientConnection?.ActiveGeneration ?? 0;
        _readyGeneration = _snapshotGeneration;
        _loadedSnapshot = null;
        ModCompatRelayBridge.SuppressRenderDrivenTickSchedulers();
        ClientSyncApplier.RefreshMirrorTileTemperatures(0, Current.Game?.tickManager?.TicksGame ?? 0, forceClear: true);
    }

    internal static void NotifyClientResumeRejectedOnClient()
    {
        long epoch = RimCoopSession.HostEpoch;
        string hostManifestHash = RimCoopSession.CurrentWelcomeManifestHash;
        string localFp = RimCoopSession.CaptureLocalModManifest().FingerprintHex;
        bool isAsymmetric = !string.IsNullOrEmpty(hostManifestHash) &&
                            !string.Equals(hostManifestHash, localFp, StringComparison.OrdinalIgnoreCase);
        if (epoch > 0)
            MirrorCompatibilityRegistry.BeginClientSession(epoch, isAsymmetric);
        else
            MirrorCompatibilityRegistry.ClearClientState();
        UI.MirrorPlaceholderRenderer.ClearAll();
        Commands.MirrorPartialStateGuard.ResetClientState();
        Commands.MirrorInteractionGuard.ResetClientState();
        Commands.Task3Session.ResetClient();
        ShortDisconnectReplayService.Shared.ClearClientState();
        MirrorSyncRuntime.ClientApplier.Reset();
        ThingScribeSerializer.ResetSessionState();
        ClientVisualTicker.Reset();
        WorldEventSync.Reset();
    }

    private static void OnClientDisconnected(int generation)
    {
        MirrorDesignatorGuard.Reset();
        ResetClientTransfer();
    }

    private static void OnClientPacketReceived(WelcomePayload welcome, IncomingPacket packet)
    {
        if (packet.Type == PacketType.DefCatalogSync)
        {
            if (DefCatalogCodec.TryDecode(packet.Payload, out var catalog) &&
                catalog != null &&
                catalog.HostEpoch == welcome.HostEpoch)
            {
                MirrorSurrogateDefRegistry.ApplyCatalog(catalog);
            }
            return;
        }
        if (packet.Type == PacketType.WorldSnapshotBegin)
        {
            SupersedePendingClientCatchup();
            ShortDisconnectReplayService.Shared.ClearClientState();
            if (!IsCurrentGameMirror)
            {
                MirrorSyncRuntime.ClientApplier.Reset();
                ClientVisualTicker.Reset();
                WorldEventSync.Reset();
            }
        }
        if (packet.Type is PacketType.WorldSnapshotBegin or PacketType.WorldSnapshotChunk or PacketType.WorldSnapshotEnd)
        {
            Receiver.HandlePacket(packet.Type, packet.Payload);
        }
    }

    private static void EnqueueDeferredDelta(IncomingPacket packet)
    {
        DeferredDeltas.Enqueue(packet);
        _deferredBytes += packet.Payload.Length;
        if (packet.Type == PacketType.TickSync)
            _deferredTickSyncCount++;
    }

    internal static bool TryDeferWorldUpdate(IncomingPacket packet)
    {
        if (packet.Type == PacketType.DefCatalogSync)
        {
            if (_isLoadingMirror || _queuedSnapshotToLoad != null || _loadedSnapshot.HasValue)
            {
                if (DeferredDeltas.Count >= MaxDeferredPackets || packet.Payload.Length > MaxDeferredBytes - _deferredBytes)
                {
                    RetrySnapshot("Snapshot catch-up exceeded buffer limits.");
                    return true;
                }
                EnqueueDeferredDelta(packet);
                return true;
            }
            return false;
        }

        if (IsMirrorWorldReady || !PacketDescriptor.ShouldDeferDuringSnapshotLoad(packet.Type))
            return false;

        if (Receiver.IsReceiving || _isLoadingMirror || _queuedSnapshotToLoad != null || _loadedSnapshot.HasValue)
        {
            if (DeferredDeltas.Count >= MaxDeferredPackets || packet.Payload.Length > MaxDeferredBytes - _deferredBytes)
            {
                RetrySnapshot("Snapshot catch-up exceeded buffer limits.");
                return true;
            }
            EnqueueDeferredDelta(packet);
        }
        return true;
    }

    private static void OnClientSnapshotCompleted(CompletedSnapshot snapshot)
    {
        if (!RimCoopSession.IsMirrorClient || snapshot.HostEpoch != RimCoopSession.HostEpoch)
            return;
        Task3Session.OnSnapshotCompleted(snapshot);

        if (ShouldDeferNativeMirrorLoad(LongEventHandler.AnyEventNowOrWaiting, _isLoadingMirror))
        {
            _queuedSnapshotToLoad = snapshot;
            Log.Message($"[RimCoop.Mirror] Deferring native mirror load for snapshot {snapshot.SnapshotId:N} until active LongEvent completes.");
            return;
        }

        StartNativeMirrorLoad(snapshot);
    }

    internal static int DrainDeferredDefCatalogsBeforeSnapshotLoad(long snapshotHostEpoch)
    {
        int count = DeferredDeltas.Count;
        if (count == 0) return 0;

        int applied = 0;
        for (int i = 0; i < count; i++)
        {
            var pkt = DeferredDeltas.Dequeue();
            if (pkt.Type == PacketType.DefCatalogSync)
            {
                _deferredBytes = Math.Max(0, _deferredBytes - pkt.Payload.Length);
                if (DefCatalogCodec.TryDecode(pkt.Payload, out var catalog) &&
                    catalog != null &&
                    catalog.HostEpoch == snapshotHostEpoch)
                {
                    MirrorSurrogateDefRegistry.ApplyCatalog(catalog);
                    applied++;
                }
            }
            else
            {
                DeferredDeltas.Enqueue(pkt);
            }
        }
        return applied;
    }

    internal readonly record struct LocalPlaySettingsVisualSnapshot(
        bool ShowRoofOverlay,
        bool ShowBeauty,
        bool ShowRoomStats,
        bool ShowTemperatureOverlay,
        bool ShowZones,
        bool ShowColonistBar,
        bool ShowFertilityOverlay,
        bool ShowTerrainAffordanceOverlay,
        bool ShowPollutionOverlay,
        bool ShowVacuumOverlay,
        bool ShowLearningHelper,
        bool LockNorthUp,
        bool UsePlanetDayNightSystem,
        bool ShowImportantExpandingIcons,
        bool ShowBasesExpandingIcons,
        bool ShowExpandingLandmarks,
        bool ShowWorldFeatures);

    private static LocalPlaySettingsVisualSnapshot? _preservedClientVisualPlaySettings;

    internal readonly record struct PreservedClientResyncViewState(
        long HostEpoch,
        HashSet<int> PreviousMapIds,
        int PreviousCurrentMapId,
        bool WasWorldSelected,
        IntVec3? PreviousCameraCell);

    private static PreservedClientResyncViewState? _preservedClientResyncView;

    internal static Map? ResolvePostResyncClientTargetMap(
        IReadOnlyList<Map>? loadedMaps,
        Map? snapshotCurrentMap,
        IReadOnlySet<int>? previousMapIds,
        int previousCurrentMapId,
        bool wasWorldSelected,
        out bool enteredNewlyAddedMap)
    {
        enteredNewlyAddedMap = false;
        if (loadedMaps == null || loadedMaps.Count == 0 || previousMapIds == null || previousMapIds.Count == 0)
            return snapshotCurrentMap;

        Map? newlyAddedWorldMap = null;
        for (int i = 0; i < loadedMaps.Count; i++)
        {
            var m = loadedMaps[i];
            if (m != null && !m.Disposed && !previousMapIds.Contains(m.uniqueID) && !m.IsPocketMap)
                newlyAddedWorldMap = m;
        }

        if (wasWorldSelected && newlyAddedWorldMap != null)
        {
            enteredNewlyAddedMap = true;
            return newlyAddedWorldMap;
        }

        if (!wasWorldSelected && previousCurrentMapId >= 0)
        {
            for (int i = 0; i < loadedMaps.Count; i++)
            {
                var m = loadedMaps[i];
                if (m != null && !m.Disposed && m.uniqueID == previousCurrentMapId)
                    return m;
            }
        }

        return snapshotCurrentMap;
    }

    internal static LocalPlaySettingsVisualSnapshot CaptureLocalVisualPlaySettings(PlaySettings ps) =>
        new(
            ps.showRoofOverlay,
            ps.showBeauty,
            ps.showRoomStats,
            ps.showTemperatureOverlay,
            ps.showZones,
            ps.showColonistBar,
            ps.showFertilityOverlay,
            ps.showTerrainAffordanceOverlay,
            ps.showPollutionOverlay,
            ps.showVacuumOverlay,
            ps.showLearningHelper,
            ps.lockNorthUp,
            ps.usePlanetDayNightSystem,
            ps.showImportantExpandingIcons,
            ps.showBasesExpandingIcons,
            ps.showExpandingLandmarks,
            ps.showWorldFeatures);

    internal static void ApplyLocalVisualPlaySettings(PlaySettings ps, in LocalPlaySettingsVisualSnapshot snap)
    {
        ps.showRoofOverlay = snap.ShowRoofOverlay;
        ps.showBeauty = snap.ShowBeauty;
        ps.showRoomStats = snap.ShowRoomStats;
        ps.showTemperatureOverlay = snap.ShowTemperatureOverlay;
        ps.showZones = snap.ShowZones;
        ps.showColonistBar = snap.ShowColonistBar;
        ps.showFertilityOverlay = snap.ShowFertilityOverlay;
        ps.showTerrainAffordanceOverlay = snap.ShowTerrainAffordanceOverlay;
        ps.showPollutionOverlay = snap.ShowPollutionOverlay;
        ps.showVacuumOverlay = snap.ShowVacuumOverlay;
        ps.showLearningHelper = snap.ShowLearningHelper;
        ps.lockNorthUp = snap.LockNorthUp;
        ps.usePlanetDayNightSystem = snap.UsePlanetDayNightSystem;
        ps.showImportantExpandingIcons = snap.ShowImportantExpandingIcons;
        ps.showBasesExpandingIcons = snap.ShowBasesExpandingIcons;
        ps.showExpandingLandmarks = snap.ShowExpandingLandmarks;
        ps.showWorldFeatures = snap.ShowWorldFeatures;
    }

    internal static bool IsIncrementalAddMapSnapshotXml(ReadOnlySpan<byte> utf8Xml)
    {
        if (utf8Xml.Length < 20)
            return false;
        int scanLen = Math.Min(utf8Xml.Length, 256);
        return System.Text.Encoding.UTF8.GetString(utf8Xml[..scanLen]).Contains("<rimcoopAddMap>", StringComparison.Ordinal);
    }

    private static void RequestFullSnapshotFallbackOnClient(long hostEpoch, string reason)
    {
        Log.Warning($"[RimCoop.Mirror] Incremental sub-map apply falling back to full world snapshot: {reason}");
        _loadedSnapshot = null;
        _queuedSnapshotToLoad = null;
        _isLoadingMirror = false;
        if (hostEpoch > 0 &&
            RimCoopSession.TrySendToHost(
                PacketType.ReplayResumeSync,
                ShortDisconnectReplayService.EncodeRequestFullSnapshot(hostEpoch)))
        {
            return;
        }
        RetrySnapshot($"Incremental sub-map fallback could not request full snapshot ({reason}).");
    }

    private static bool TryApplyIncrementalAddMapSnapshot(CompletedSnapshot snapshot, byte[] rawXmlBytes)
    {
        if (!IsCurrentGameMirror ||
            Current.ProgramState != ProgramState.Playing ||
            Current.Game?.World == null ||
            Current.Game.Maps == null ||
            Scribe.mode != LoadSaveMode.Inactive ||
            LongEventHandler.AnyEventNowOrWaiting)
        {
            RequestFullSnapshotFallbackOnClient(snapshot.HostEpoch, "client_not_in_live_mirror_playing_state");
            return true;
        }

        DrainDeferredDefCatalogsBeforeSnapshotLoad(snapshot.HostEpoch);

        bool wasWorldSelected = false;
        try { wasWorldSelected = RimWorld.Planet.WorldRendererUtility.WorldSelected; }
        catch { wasWorldSelected = false; }

        int prevCurrentMapId = Current.Game.CurrentMap?.uniqueID ?? -1;
        var prevMapIds = new HashSet<int>(Current.Game.Maps.Count);
        for (int i = 0; i < Current.Game.Maps.Count; i++)
        {
            var em = Current.Game.Maps[i];
            if (em != null && !em.Disposed)
                prevMapIds.Add(em.uniqueID);
        }

        long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[] dataToLoad = rawXmlBytes;
        bool requiresSanitize = MirrorSurrogateDefRegistry.RequiresSnapshotXmlSanitization;
        SanitizeReport? sanitizeReport = null;
        if (requiresSanitize)
        {
            dataToLoad = MirrorXmlSanitizer.SanitizeXmlBytesWithReport(
                rawXmlBytes,
                MirrorSurrogateDefRegistry.CreateSanitizerContext(),
                out sanitizeReport);
        }

        List<Map> attachedMaps = new();
        int snapshotCurrentMapId = -1;
        string failureReason = string.Empty;
        bool applied = false;

        _isLoadingMirror = true;
        MirrorClientPatches.BeginSuppressMirrorSignals();
        try
        {
            MirrorSyncRuntime.RunAsRemoteApply(() =>
            {
                applied = ThingScribeSerializer.TryApplyIncrementalAddMapPayload(
                    dataToLoad,
                    requiresSanitize,
                    Current.Game.Maps,
                    out attachedMaps,
                    out snapshotCurrentMapId,
                    out failureReason,
                    static (prePawn, targetMap) =>
                    {
                        ClientSyncApplier.RemoveDuplicatePawnOutsideTargetMap(prePawn, targetMap);
                        TolerantMirrorScribePatches.SanitizePawn(prePawn);
                        ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(prePawn);
                    });
            });
        }
        finally
        {
            MirrorClientPatches.EndSuppressMirrorSignals();
            _isLoadingMirror = false;
        }

        if (!applied || attachedMaps.Count == 0)
        {
            RequestFullSnapshotFallbackOnClient(snapshot.HostEpoch, string.IsNullOrEmpty(failureReason) ? "apply_failed" : failureReason);
            return true;
        }

        if (sanitizeReport != null)
        {
            MirrorCompatibilityRegistry.StageClientSnapshotReport(snapshot.HostEpoch, snapshot.SnapshotId, sanitizeReport);
            if (MirrorCompatibilityRegistry.TryCommitStagedSnapshotReport(snapshot.HostEpoch, snapshot.SnapshotId, out var committedSeeds))
            {
                int defaultMapId = attachedMaps[0].uniqueID;
                UI.MirrorPlaceholderRenderer.CommitRemovedSeeds(
                    defaultMapId,
                    committedSeeds,
                    static (mId, tId) => Core.EntityLookup.FindMap(mId) is { } m && Core.EntityLookup.FindThingOnMap(m, tId) is { Spawned: true });
            }
        }

        for (int mIdx = 0; mIdx < attachedMaps.Count; mIdx++)
        {
            var m = attachedMaps[mIdx];
            var allPawns = m.mapPawns?.AllPawns;
            if (allPawns != null)
            {
                for (int pIdx = 0; pIdx < allPawns.Count; pIdx++)
                {
                    var p = allPawns[pIdx];
                    if (p == null) continue;
                    ClientSyncApplier.RebindReplacedPawnReferences(p);
                    MirrorSyncRuntime.ClientApplier.InitializeRuntimeSpawnedPawnOnMainThread(p, m);
                    if (p.RaceProps?.Humanlike == true && p.ideo?.Ideo != null)
                        ThingScribeSerializer.TryRecacheIdeoBelieverCount(p.ideo.Ideo, isHost: false);
                }
            }
            var allThings = m.listerThings?.AllThings;
            if (allThings != null)
            {
                for (int tIdx = 0; tIdx < allThings.Count; tIdx++)
                {
                    var t = allThings[tIdx];
                    if (t != null)
                        ClientSyncApplier.CaptureEntityConfirmedBaselines(m.uniqueID, t);
                }
            }
        }

        Find.ColonistBar?.MarkColonistsDirty();
        MirrorUpdatePolicy.BindLoadedMirrorGame(Current.Game);

        Map? snapshotCurMap = null;
        for (int i = 0; i < Current.Game.Maps.Count; i++)
        {
            var cand = Current.Game.Maps[i];
            if (cand != null && !cand.Disposed && cand.uniqueID == snapshotCurrentMapId)
            {
                snapshotCurMap = cand;
                break;
            }
        }
        var targetMap = ResolvePostResyncClientTargetMap(
            Current.Game.Maps,
            snapshotCurMap ?? Current.Game.CurrentMap,
            prevMapIds,
            prevCurrentMapId,
            wasWorldSelected,
            out bool enteredNewlyAddedMap);
        if (targetMap != null && !targetMap.Disposed && Current.Game.Maps.Contains(targetMap))
        {
            if (!ReferenceEquals(Current.Game.CurrentMap, targetMap))
                Current.Game.CurrentMap = targetMap;
            if (enteredNewlyAddedMap)
            {
                try
                {
                    CameraJumper.TryHideWorld();
                    var freeColonists = targetMap.mapPawns?.FreeColonistsSpawned;
                    if (freeColonists is { Count: > 0 } && freeColonists[0] != null)
                        Find.CameraDriver?.JumpToCurrentMapLoc(freeColonists[0].Position);
                }
                catch { }
            }
        }

        if (Current.Game.tickManager != null && snapshot.HostTick > Current.Game.tickManager.TicksGame)
            Current.Game.tickManager.DebugSetTicksGame(snapshot.HostTick);

        Commands.Task3Session.BindSnapshotScopeForTest(snapshot.HostEpoch, snapshot.SnapshotId, snapshot.HostTick);
        _loadedSnapshot = new SnapshotEndPayload(snapshot.HostEpoch, snapshot.SnapshotId, snapshot.HostTick, snapshot.Sha256);
        FrameHitchMonitor.NotifyDiscontinuity();

        double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedTs).TotalMilliseconds;
        Log.Message($"[RimCoop.Mirror] Attached incremental sub-map(s) [{string.Join(",", attachedMaps.Select(static m => m.uniqueID))}] in {elapsedMs:F1} ms (wire={snapshot.Data.Length:N0} B, raw={rawXmlBytes.Length:N0} B, tick={snapshot.HostTick}).");
        FinishClientCatchup(_loadedSnapshot.Value);
        return true;
    }

    private static void StartNativeMirrorLoad(CompletedSnapshot snapshot)
    {
        if (!SnapshotProtocol.TryDecompressWirePayload(snapshot.Data, out byte[] rawSnapshotData))
        {
            RetrySnapshot($"Failed to decompress snapshot {snapshot.SnapshotId:N} ({snapshot.Data.Length:N0} B).");
            return;
        }

        if (IsIncrementalAddMapSnapshotXml(rawSnapshotData))
        {
            TryApplyIncrementalAddMapSnapshot(snapshot, rawSnapshotData);
            return;
        }

        MirrorSyncRuntime.ClientApplier.Reset();
        ClientVisualTicker.Reset();
        WorldEventSync.Reset();

        if (Current.Game?.playSettings is { } existingPs)
            _preservedClientVisualPlaySettings = CaptureLocalVisualPlaySettings(existingPs);
        _preservedClientResyncView = null;
        if (IsCurrentGameMirror && Current.Game?.Maps is { Count: > 0 } existingMaps)
        {
            var prevMapIds = new HashSet<int>(existingMaps.Count);
            for (int i = 0; i < existingMaps.Count; i++)
            {
                var em = existingMaps[i];
                if (em != null && !em.Disposed)
                    prevMapIds.Add(em.uniqueID);
            }
            if (prevMapIds.Count > 0)
            {
                bool wasWorld = false;
                try { wasWorld = RimWorld.Planet.WorldRendererUtility.WorldSelected; }
                catch { wasWorld = false; }

                int prevCurId = Current.Game.CurrentMap?.uniqueID ?? -1;
                IntVec3? prevCamCell = null;
                if (!wasWorld && prevCurId >= 0)
                {
                    try
                    {
                        if (Find.CameraDriver is { } cd)
                            prevCamCell = cd.MapPosition;
                    }
                    catch { prevCamCell = null; }
                }
                _preservedClientResyncView = new PreservedClientResyncViewState(
                    snapshot.HostEpoch,
                    prevMapIds,
                    prevCurId,
                    wasWorld,
                    prevCamCell);
            }
        }
        CleanupPendingTempFile();
        DrainDeferredDefCatalogsBeforeSnapshotLoad(snapshot.HostEpoch);
        string token = $"{MirrorSaveTokenPrefix}{snapshot.SnapshotId:N}";
        string tempPath = Path.Combine(Path.GetTempPath(), $"{token}.rws");
        try
        {
            byte[] dataToLoad = rawSnapshotData;
            if (MirrorSurrogateDefRegistry.RequiresSnapshotXmlSanitization)
            {
                dataToLoad = MirrorXmlSanitizer.SanitizeXmlBytesWithReport(
                    rawSnapshotData,
                    MirrorSurrogateDefRegistry.CreateSanitizerContext(),
                    out var sanitizeReport);
                var stats = sanitizeReport.Stats;
                MirrorCompatibilityRegistry.StageClientSnapshotReport(snapshot.HostEpoch, snapshot.SnapshotId, sanitizeReport);
                Log.Message($"[RimCoop.Mirror] Sanitized snapshot XML ({rawSnapshotData.Length:N0} -> {dataToLoad.Length:N0} B): grids={stats.GridsRemapped}, classesRewritten={stats.MissingClassesRewritten}, elemsRemoved={stats.MissingElementsRemoved}, nulled={stats.MissingStandaloneNulled}, dictPruned={stats.DictEntriesPruned}, listPruned={stats.UnsafeListItemsPruned}, partsPruned={stats.BodyPartsPruned}, layersPruned={stats.PlanetLayersPruned}, records={sanitizeReport.Records.Count}, markers={sanitizeReport.RemovedMarkers.Count}.");
            }
            File.WriteAllBytes(tempPath, dataToLoad);
            lock (LoadTokenLock)
            {
                _pendingSaveToken = token;
                _pendingTempFile = tempPath;
                ActiveLoadTokenPaths[token] = tempPath;
            }
            _loadedSnapshot = new SnapshotEndPayload(snapshot.HostEpoch, snapshot.SnapshotId, snapshot.HostTick, snapshot.Sha256);
            MirrorDesignatorGuard.Reset();
            _isLoadingMirror = true;

            Log.Message($"[RimCoop.Mirror] Verified snapshot {snapshot.SnapshotId:N} (wire={snapshot.Data.Length:N0} B -> xml={dataToLoad.Length:N0} B, tick={snapshot.HostTick}); loading native mirror Game.");
            GameDataSaveLoader.LoadGame(token);
        }
        catch (Exception ex)
        {
            _isLoadingMirror = false;
            CleanupPendingTempFile();
            RetrySnapshot($"Failed to initiate native mirror load: {ex}");
        }
    }

    internal static bool NotifyMirrorLoadStartingFinalizeInit(Game? loadingGame)
    {
        if (!_isLoadingMirror || _pendingSaveToken == null || _resolvedLoadToken != _pendingSaveToken)
            return false;
        if (loadingGame != null && ReferenceEquals(loadingGame, Current.Game))
        {
            _activeMirrorGame = new System.WeakReference<Game>(loadingGame);
            return true;
        }
        return false;
    }

    internal static void NotifyMirrorLoadFinished(Game? loadedGame)
    {
        if (!_isLoadingMirror || _pendingSaveToken == null || _resolvedLoadToken != _pendingSaveToken)
            return;

        if (loadedGame != null && ReferenceEquals(loadedGame, Current.Game))
        {
            _activeMirrorGame = new System.WeakReference<Game>(loadedGame);
            if (_preservedClientVisualPlaySettings is { } savedVisuals && loadedGame.playSettings is { } loadedPs)
                ApplyLocalVisualPlaySettings(loadedPs, savedVisuals);
            if (_loadedSnapshot is { } snapMeta)
            {
                Commands.Task3Session.BindSnapshotScopeForTest(snapMeta.HostEpoch, snapMeta.SnapshotId, snapMeta.HostTick);
                if (MirrorCompatibilityRegistry.TryCommitStagedSnapshotReport(snapMeta.HostEpoch, snapMeta.SnapshotId, out var committedSeeds))
                {
                    int defaultMapId = loadedGame.CurrentMap?.uniqueID
                        ?? (loadedGame.Maps is { Count: > 0 } maps && maps[0] != null ? maps[0].uniqueID : 0);
                    UI.MirrorPlaceholderRenderer.CommitRemovedSeeds(
                        defaultMapId,
                        committedSeeds,
                        static (mId, tId) => Core.EntityLookup.FindMap(mId) is { } m && Core.EntityLookup.FindThingOnMap(m, tId) is { Spawned: true });
                }
            }
            TolerantMirrorScribePatches.TryEmitOneTimeCompatJoinSummary();
            if (_preservedClientResyncView is { } savedView && savedView.HostEpoch == RimCoopSession.HostEpoch)
            {
                var targetMap = ResolvePostResyncClientTargetMap(
                    loadedGame.Maps,
                    loadedGame.CurrentMap,
                    savedView.PreviousMapIds,
                    savedView.PreviousCurrentMapId,
                    savedView.WasWorldSelected,
                    out bool enteredNewlyAddedMap);
                if (targetMap != null && !ReferenceEquals(loadedGame.CurrentMap, targetMap))
                {
                    loadedGame.CurrentMap = targetMap;
                }
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    if (!ReferenceEquals(Current.Game, loadedGame) || Current.ProgramState != ProgramState.Playing)
                        return;
                    try
                    {
                        if (targetMap != null && !targetMap.Disposed && loadedGame.Maps.Contains(targetMap))
                        {
                            if (!ReferenceEquals(loadedGame.CurrentMap, targetMap))
                                loadedGame.CurrentMap = targetMap;
                            if (enteredNewlyAddedMap)
                            {
                                CameraJumper.TryHideWorld();
                                var freeColonists = targetMap.mapPawns?.FreeColonistsSpawned;
                                if (freeColonists is { Count: > 0 } && freeColonists[0] != null)
                                    Find.CameraDriver?.JumpToCurrentMapLoc(freeColonists[0].Position);
                            }
                            else if (!savedView.WasWorldSelected &&
                                     savedView.PreviousCameraCell is { IsValid: true } camCell &&
                                     camCell.InBounds(targetMap))
                            {
                                Find.CameraDriver?.JumpToCurrentMapLoc(camCell);
                            }
                        }
                        if (savedView.WasWorldSelected && !enteredNewlyAddedMap)
                        {
                            CameraJumper.TryShowWorld();
                        }
                    }
                    catch { /* best-effort local camera/view restore */ }
                });
            }
        }
        _preservedClientVisualPlaySettings = null;
        _preservedClientResyncView = null;

        _isLoadingMirror = false;
        CleanupPendingTempFile();
        ReclaimPostSnapshotGarbageBeforeGameplay();
    }

    private static void ReclaimPostSnapshotGarbageBeforeGameplay()
    {
        if (!PlayDataLoader.Loaded)
            return;
        // Use non-blocking background Gen-2 GC rather than synchronous LOH CompactOnce so
        // 500+ mod heaps never suffer multi-second Stop-The-World freezes during snapshot streaming/load.
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
        FrameHitchMonitor.NotifyDiscontinuity();
    }

    internal static void SupersedePendingClientCatchup()
    {
        _readyGeneration = 0;
        _loadedSnapshot = null;
        _queuedSnapshotToLoad = null;
        _deferredTickSyncCount = 0;
        _deferredDrainStartedMs = 0;
        if (DeferredDeltas.Count == 0)
        {
            _deferredBytes = 0;
            return;
        }

        // Discard world-delta packets queued for the superseded snapshot/topology, while preserving
        // any DefCatalogSync already delivered ahead of the incoming WorldSnapshotBegin.
        int count = DeferredDeltas.Count;
        int retainedBytes = 0;
        for (int i = 0; i < count; i++)
        {
            var pending = DeferredDeltas.Dequeue();
            if (pending.Type == PacketType.DefCatalogSync)
            {
                DeferredDeltas.Enqueue(pending);
                retainedBytes += pending.Payload.Length;
            }
        }
        _deferredBytes = retainedBytes;
    }

    private static long _lastFinishCatchupDiagMs;

    private static string DescribeCurrentLongEventForDiag()
    {
        if (!LongEventHandler.AnyEventNowOrWaiting)
            return "none";
        try
        {
            object? current = LongEventCurrentField?.GetValue(null);
            int queueCount = LongEventQueueField?.GetValue(null) is System.Collections.ICollection q ? q.Count : -1;
            if (current == null)
                return $"null(queue={queueCount})";
            string textKey = QueuedEventTextKeyField?.GetValue(current) as string ?? "<null>";
            bool doAsync = QueuedEventDoAsyncField?.GetValue(current) is true;
            bool hasEnum = QueuedEventEnumeratorField?.GetValue(current) != null;
            return $"key={textKey},async={doAsync},enum={hasEnum},queue={queueCount}";
        }
        catch
        {
            return "err";
        }
    }

    private static void LogFinishCatchupDiag(string reason, SnapshotEndPayload snapshot)
    {
        long nowMs = Environment.TickCount64;
        if (_lastFinishCatchupDiagMs != 0 && nowMs - _lastFinishCatchupDiagMs < 5_000)
            return;
        _lastFinishCatchupDiagMs = nowMs;
        int activeGen = RimCoopSession.ClientConnection?.ActiveGeneration ?? -1;
        Log.Message(
            $"[RimCoop.Mirror] FinishClientCatchup blocked ({reason}): " +
            $"isLoadingMirror={_isLoadingMirror}, AnyEventNowOrWaiting={LongEventHandler.AnyEventNowOrWaiting} [{DescribeCurrentLongEventForDiag()}], " +
            $"IsReceiving={Receiver.IsReceiving}, hasQueuedSnapshot={_queuedSnapshotToLoad != null}, " +
            $"ProgramState={Current.ProgramState}, DeferredDeltas={DeferredDeltas.Count}, " +
            $"snapshotGen={_snapshotGeneration}, ActiveGen={activeGen}, " +
            $"snapshotEpoch={snapshot.HostEpoch}, sessionEpoch={RimCoopSession.HostEpoch}, " +
            $"isMirror={IsCurrentGameMirror}, auth={RimCoopSession.IsClientAuthenticated}");
    }

    internal static bool ShouldSkipSupersededTickSync(PacketType type, int remainingDeferredTickSyncCount) =>
        type == PacketType.TickSync && remainingDeferredTickSyncCount > 0;

    internal static double ComputeDeferredDrainBudgetMs(int backlog, long elapsedSinceDrainStartMs)
    {
        double baseBudget = backlog >= 1024 ? 20.0 : (backlog >= 256 ? 12.0 : 6.0);
        if (elapsedSinceDrainStartMs < 2000)
            return baseBudget;
        double extra = Math.Min(16.0, ((elapsedSinceDrainStartMs - 2000) / 1000.0) * 4.0);
        return Math.Min(36.0, baseBudget + extra);
    }

    private static void FinishClientCatchup(SnapshotEndPayload snapshot)
    {
        if (ShouldHoldClientCatchup(_isLoadingMirror, HasBlockingLongEventForClientCatchup(), Receiver.IsReceiving, _queuedSnapshotToLoad != null)
            || Current.ProgramState != ProgramState.Playing)
        {
            LogFinishCatchupDiag("hold_or_not_playing", snapshot);
            return;
        }
        if (!IsCurrentGameMirror || !RimCoopSession.IsClientAuthenticated ||
            _snapshotGeneration != RimCoopSession.ClientConnection?.ActiveGeneration || snapshot.HostEpoch != RimCoopSession.HostEpoch)
        {
            LogFinishCatchupDiag("context_or_generation_mismatch_reset", snapshot);
            ResetClientTransfer();
            return;
        }

        int backlog = DeferredDeltas.Count;
        if (backlog > 0)
        {
            long nowMs = Environment.TickCount64;
            if (_deferredDrainStartedMs == 0)
                _deferredDrainStartedMs = nowMs;
            int maxPacketsPerFrame = backlog >= 1024 ? 512 : 128;
            double budgetMs = ComputeDeferredDrainBudgetMs(backlog, Math.Max(0L, nowMs - _deferredDrainStartedMs));
            int drained = 0;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            IsReplayingDeferredUpdates = true;
            try
            {
                while (drained < maxPacketsPerFrame && DeferredDeltas.TryDequeue(out var packet))
                {
                    drained++;
                    _deferredBytes = Math.Max(0, _deferredBytes - packet.Payload.Length);
                    if (packet.Type == PacketType.TickSync && _deferredTickSyncCount > 0)
                        _deferredTickSyncCount--;
                    if (ShouldSkipSupersededTickSync(packet.Type, _deferredTickSyncCount))
                        continue;
                    RimCoopSession.ReplayWorldUpdate(packet);
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds >= budgetMs)
                        break;
                }
            }
            finally
            {
                IsReplayingDeferredUpdates = false;
            }
            if (DeferredDeltas.Count > 0)
            {
                LogFinishCatchupDiag("draining_deferred_deltas", snapshot);
                return;
            }
            _deferredDrainStartedMs = 0;
            _deferredTickSyncCount = 0;
        }

        if (!RimCoopSession.TrySendToHost(PacketType.WorldSnapshotReady, SnapshotProtocol.EncodeEnd(snapshot)))
        {
            LogFinishCatchupDiag("send_ready_failed_retry", snapshot);
            RetrySnapshot("Could not acknowledge snapshot.");
            return;
        }
        _readyGeneration = _snapshotGeneration;
        _loadedSnapshot = null;
        ModCompatRelayBridge.SuppressRenderDrivenTickSchedulers();
        var readyMaps = Current.Game?.Maps;
        int singleMapId = readyMaps is { Count: 1 } && readyMaps[0] != null && !readyMaps[0].Disposed
            ? readyMaps[0].uniqueID
            : -1;
        ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(
            RimCoopSession.ServerId,
            snapshot.HostEpoch,
            ShortDisconnectReplayService.Shared.ClientWorldRevision,
            snapshot.SnapshotId,
            singleMapId,
            mapTopologyGen: 1,
            baselineStateSeq: ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq);
        ClientSyncApplier.RefreshMirrorTileTemperatures(0, Current.Game?.tickManager?.TicksGame ?? 0, forceClear: true);
        if (readyMaps != null)
        {
            for (int m = 0; m < readyMaps.Count; m++)
                ClientVisualTicker.StepPawnRecentMemories(readyMaps[m]?.mapPawns?.AllHumanlikeSpawned);
        }
    }

    private static void RetrySnapshot(string reason)
    {
        Log.Warning($"[RimCoop.Mirror] Retrying snapshot: {reason}");
        ResetClientTransfer();
        RimCoopSession.ClientConnection?.Reconnect();
    }

    private static void ResetClientTransfer()
    {
        Receiver.Reset();
        _readyGeneration = 0;
        _snapshotGeneration = 0;
        _loadedSnapshot = null;
        _queuedSnapshotToLoad = null;
        DeferredDeltas.Clear();
        _deferredBytes = 0;
        _deferredTickSyncCount = 0;
        _deferredDrainStartedMs = 0;
        _isLoadingMirror = false;
        CleanupPendingTempFile(deferIfLongEventActive: true);
    }

    internal static void ClearMirrorGameBinding()
    {
        _activeMirrorGame = null;
        _preservedClientVisualPlaySettings = null;
        RimCoopSession.ClearPreservedClientResumeState();
        ShortDisconnectReplayService.Shared.ClearClientState();
        MirrorSurrogateDefRegistry.ClearAll();
        MirrorCompatibilityRegistry.ClearClientState();
        UI.MirrorPlaceholderRenderer.ClearAll();
        Commands.MirrorPartialStateGuard.ResetClientState();
        Commands.MirrorInteractionGuard.ResetClientState();
        Commands.Task3Session.ResetClient();
        ResetGravshipCutsceneState();
    }

    private static void CleanupPendingTempFile(bool deferIfLongEventActive = false)
    {
        _resolvedLoadToken = null;
        string? oldToken;
        string? oldFile;
        bool defer = deferIfLongEventActive && LongEventHandler.AnyEventNowOrWaiting;
        lock (LoadTokenLock)
        {
            oldToken = _pendingSaveToken;
            oldFile = _pendingTempFile;
            _pendingSaveToken = null;
            _pendingTempFile = null;
            if (!defer && !string.IsNullOrEmpty(oldToken))
                ActiveLoadTokenPaths.Remove(oldToken);
        }
        if (oldFile != null)
        {
            if (defer)
                DeferredTempFilesToDelete.Add(oldFile);
            else
                TryDeleteFile(oldFile);
        }
    }

    private static void DrainDeferredTempFiles()
    {
        if (DeferredTempFilesToDelete.Count == 0)
            return;
        for (int i = 0; i < DeferredTempFilesToDelete.Count; i++)
            TryDeleteFile(DeferredTempFilesToDelete[i]);
        DeferredTempFilesToDelete.Clear();
        lock (LoadTokenLock)
        {
            if (_pendingSaveToken == null)
                ActiveLoadTokenPaths.Clear();
            else
            {
                string keep = _pendingSaveToken;
                string? keepPath = _pendingTempFile;
                ActiveLoadTokenPaths.Clear();
                if (!string.IsNullOrEmpty(keepPath))
                    ActiveLoadTokenPaths[keep] = keepPath;
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception) { }
    }
}
