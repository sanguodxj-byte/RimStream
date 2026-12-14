using RimStream.Core;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using Verse;

namespace RimStream.Mirror;

/// <summary>
/// Bridges M1 RimStreamSession with native RimWorld Scribe cold-snapshot export (host)
/// and native Game load into ProgramState.Playing / UIRoot_Play (mirror client).
/// Enforces two safety invariants:
/// 1. Mod-list match (M1 handshake) is strictly separate from full-world snapshot disclosure approval.
/// 2. Mirror-client simulation lockdown binds strictly to the loaded mirror Verse.Game instance,
///    never freezing a normal single-player or dialing-in Game.
/// </summary>
public static class MirrorWorldBootstrap
{
    private const string MirrorSaveTokenPrefix = "__rimstream_mirror_";

    private static readonly SnapshotSender Sender = new();
    private static readonly SnapshotReceiver Receiver = new();
    private static readonly HashSet<int> PendingDisclosurePeers = new();
    private static readonly HashSet<int> ApprovedWaitingPeers = new();
    private readonly record struct SentSnapshot(Guid Id, long Revision, int Tick, byte[] Hash);
    private static readonly Dictionary<int, SentSnapshot> Snapshots = new();
    private static long _worldRevision;
    private static readonly HashSet<int> SnapshotStartedPeers = new();
    private static readonly HashSet<int> ReadyPeers = new();
    private static readonly Queue<IncomingPacket> DeferredDeltas = new();
    private const int MaxDeferredBytes = 32 * 1024 * 1024;
    private const int MaxDeferredPackets = 4096;
    private static int _deferredBytes;
    private static Game? _hostWorld;

    private static bool _initialized;
    private static volatile bool _isLoadingMirror;
    [ThreadStatic] private static string? _resolvedLoadToken;
    private static volatile bool _resyncPending;
    private static long _nextSnapshotRetryMs;
    private static int _snapshotGeneration;
    private static SnapshotEndPayload? _loadedSnapshot;
    private static int _readyGeneration;
    internal static bool IsReplayingDeferredUpdates { get; private set; }
    private static string? _pendingSaveToken;
    private static string? _pendingTempFile;

    private static readonly System.Reflection.FieldInfo? LetterStackLettersField =
        typeof(LetterStack).GetField("letters", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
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

    public static bool IsMirrorWorldReady => IsCurrentGameMirror && RimStreamSession.IsClientAuthenticated &&
        _readyGeneration != 0 && _readyGeneration == RimStreamSession.ClientConnection?.ActiveGeneration;

    internal static bool CanPublish(int peerId) => SnapshotStartedPeers.Contains(peerId);

    internal static bool CanControl(int peerId) => ReadyPeers.Contains(peerId) && !_resyncPending;

    internal static bool HasSnapshotSession(int peerId) =>
        Snapshots.ContainsKey(peerId) || ApprovedWaitingPeers.Contains(peerId);

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        Receiver.SnapshotCompleted += OnClientSnapshotCompleted;
        Receiver.SnapshotFailed += RetrySnapshot;

        RimStreamSession.HostPeerAuthenticated += OnHostPeerAuthenticated;
        RimStreamSession.HostPeerDisconnected += OnHostPeerDisconnected;

        RimStreamSession.ClientAuthenticated += OnClientAuthenticated;
        RimStreamSession.ClientDisconnected += OnClientDisconnected;
        RimStreamSession.ClientPacketReceived += OnClientPacketReceived;
    }

    /// <summary>
    /// Called on the Unity main thread from UIRoot_UIRootOnGUI_Postfix to pace chunk sending.
    /// </summary>
    public static void Tick()
    {
        if (RimStreamSession.IsHost)
        {
            UpdateHostWorld();
            if (_resyncPending)
            {
                _resyncPending = false;
                ExecuteResyncAllReadyPeers();
            }
            RetryApprovedSnapshots();
            PumpTransfers();
        }
        else if (_loadedSnapshot is { } snapshot)
            FinishClientCatchup(snapshot);
    }

    private static void RetryApprovedSnapshots()
    {
        if (ApprovedWaitingPeers.Count == 0 || Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null)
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
        Sender.Pump(static (peerId, type, payload) =>
        {
            if (!RimStreamSession.TrySendToPeer(peerId, type, payload)) return false;
            if (type == PacketType.WorldSnapshotBegin) SnapshotStartedPeers.Add(peerId);
            return true;
        });
    }

    /// <summary>
    /// Explicitly grants full-world snapshot disclosure permission to an authenticated peer
    /// and queues the Scribe snapshot immediately if the host is in a live Playing map.
    /// </summary>
    public static bool ApprovePeerSnapshotDisclosure(int peerId)
    {
        if (!RimStreamSession.IsHost || !PendingDisclosurePeers.Contains(peerId)) return false;
        var peer = RimStreamSession.GetAuthenticatedPeersSnapshot().FirstOrDefault(p => p.PeerId == peerId);
        if (peer == null) return false;
        PendingDisclosurePeers.Remove(peerId);
        StartApprovedSnapshot(peer);
        return true;
    }

    public static IReadOnlyCollection<int> GetPendingDisclosurePeersSnapshot()
    {
        return PendingDisclosurePeers.ToArray();
    }

    public static int ApproveAllPendingPeers()
    {
        if (!RimStreamSession.IsHost || PendingDisclosurePeers.Count == 0) return 0;
        var pendingIds = PendingDisclosurePeers.ToArray();
        var authPeers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        var toQueue = new List<int>(pendingIds.Length);
        for (int i = 0; i < pendingIds.Length; i++)
        {
            var peer = authPeers.FirstOrDefault(p => p.PeerId == pendingIds[i]);
            if (peer == null) continue;
            PendingDisclosurePeers.Remove(peer.PeerId);
            RimStreamSession.RememberApproval(peer);
            toQueue.Add(peer.PeerId);
        }
        if (toQueue.Count == 0) return 0;
        QueueSharedSnapshotForPeers(toQueue);
        return toQueue.Count;
    }

    /// <summary>
    /// Item 13: Re-streams an authoritative full-world snapshot to all already-approved ready peers
    /// (e.g., when a new dynamic map is created by a caravan encounter, quest site, or Odyssey Gravship).
    /// </summary>
    public static void ResyncAllReadyPeers()
    {
        if (!RimStreamSession.IsHost) return;
        Interlocked.Increment(ref _worldRevision);
        _resyncPending = true;
    }

    private static void ExecuteResyncAllReadyPeers()
    {
        if (!RimStreamSession.IsHost || LongEventHandler.AnyEventNowOrWaiting || Current.ProgramState != ProgramState.Playing)
        {
            _resyncPending = true;
            return;
        }
        var ready = ReadyPeers.ToArray();
        if (ready.Length == 0) return;
        for (int i = 0; i < ready.Length; i++)
        {
            ReadyPeers.Remove(ready[i]);
            SnapshotStartedPeers.Remove(ready[i]);
        }
        QueueSharedSnapshotForPeers(ready);
    }

    /// <summary>
    /// Resolves our internal mirror save token to the isolated temp snapshot path so
    /// GenFilePaths.FilePathForSavedGame never touches the user's Saves directory.
    /// </summary>
    internal static bool TryResolvePendingSnapshotPath(string fileName, out string resolvedPath)
    {
        if (_isLoadingMirror &&
            !string.IsNullOrEmpty(_pendingSaveToken) &&
            !string.IsNullOrEmpty(_pendingTempFile) &&
            string.Equals(fileName, _pendingSaveToken, StringComparison.Ordinal))
        {
            _resolvedLoadToken = fileName;
            resolvedPath = _pendingTempFile;
            // A native load can also return early without throwing or running FinalizeInit.
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (_isLoadingMirror && _pendingSaveToken == fileName)
                {
                    Log.Warning("[RimStream.Mirror] Native load ended before Game.FinalizeInit.");
                    GenScene.GoToMainMenu();
                }
            });
            return true;
        }

        resolvedPath = string.Empty;
        return false;
    }

    /// <summary>
    /// Exports Current.Game using RimWorld's native ScribeSaver into an isolated temp file
    /// (never touching the user's Saves directory) and returns its UTF-8 XML bytes.
    /// </summary>
    public static bool TryCaptureHostGameSnapshot(out byte[] snapshotBytes, out int hostTick)
    {
        snapshotBytes = Array.Empty<byte>();
        hostTick = 0;

        if (!UnityData.IsInMainThread || Scribe.mode != LoadSaveMode.Inactive || LongEventHandler.AnyEventNowOrWaiting ||
            Current.ProgramState != ProgramState.Playing ||
            Current.Game == null ||
            Current.Game.CurrentMap == null)
        {
            return false;
        }

        string tempPath = Path.Combine(Path.GetTempPath(), $"rimstream_host_snap_{Guid.NewGuid():N}.rws");
        var stackLetters = Find.LetterStack != null
            ? LetterStackLettersField?.GetValue(Find.LetterStack) as IList<Letter>
            : null;
        var withheldLetters = TemporarilyWithholdUnarchivedLetters(
            stackLetters,
            Find.Archive?.ArchivablesListForReading);
        try
        {
            hostTick = Find.TickManager?.TicksGame ?? 0;
            Scribe.saver.InitSaving(tempPath, "savegame");
            try
            {
                ScribeMetaHeaderUtility.WriteMetaHeader();
                Game game = Current.Game;
                using (new FullThingSaveScope())
                    Scribe_Deep.Look(ref game, "game");
            }
            finally
            {
                Scribe.saver.FinalizeSaving();
            }

            snapshotBytes = File.ReadAllBytes(tempPath);
            return snapshotBytes.Length > 0 && snapshotBytes.Length <= SnapshotProtocol.MaxSnapshotBytes;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimStream.Mirror] Failed to capture host game snapshot: {ex}");
            return false;
        }
        finally
        {
            RestoreWithheldLetters(stackLetters, withheldLetters);
            TryDeleteFile(tempPath);
        }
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

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        if (!RimStreamSession.IsHost || RimStreamSession.HostEpoch <= 0) return;
        UpdateHostWorld();

        bool disclosed = AllowAutomaticSnapshotDisclosure ||
                         RimStreamSession.HasResumeApproval(peer) ||
                         (SnapshotDisclosureAuthorizer?.Invoke(peer) == true);

        string displayName = string.IsNullOrWhiteSpace(peer.PlayerName) ? $"#{peer.PeerId}" : peer.PlayerName;
        if (disclosed)
        {
            StartApprovedSnapshot(peer);
            if (UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing)
            {
                Messages.Message("RimStream_HostPeerJoinedMsg".Translate(displayName), MessageTypeDefOf.PositiveEvent, historical: false);
            }
            return;
        }

        PendingDisclosurePeers.Add(peer.PeerId);
        if (UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing)
        {
            Messages.Message("RimStream_HostPeerWaitingMsg".Translate(displayName), MessageTypeDefOf.NeutralEvent, historical: false);
        }
        Log.Message($"[RimStream.Mirror] Peer {peer.PeerId} passed mod-list handshake; awaiting explicit full-world snapshot disclosure approval.");
    }

    private static void StartApprovedSnapshot(AuthenticatedPeer peer)
    {
        RimStreamSession.RememberApproval(peer);
        if (!TryQueueSnapshotForPeer(peer.PeerId))
            ApprovedWaitingPeers.Add(peer.PeerId);
    }

    private static void QueueSharedSnapshotForPeers(IReadOnlyList<int> peerIds)
    {
        if (peerIds.Count == 0) return;
        MirrorSyncRuntime.HostPublisher.FlushBeforeSnapshot(Environment.TickCount64);
        long revision = Interlocked.Read(ref _worldRevision);
        if (!TryCaptureHostGameSnapshot(out byte[] bytes, out int hostTick))
        {
            Log.Warning($"[RimStream.Mirror] Host is not in a live Playing map yet; cannot queue shared snapshot for {peerIds.Count} peer(s).");
            for (int i = 0; i < peerIds.Count; i++)
                ApprovedWaitingPeers.Add(peerIds[i]);
            return;
        }

        byte[] sha256 = SnapshotProtocol.ComputeSha256(bytes);
        var authPeers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        bool anyQueued = false;
        for (int i = 0; i < peerIds.Count; i++)
        {
            int peerId = peerIds[i];
            if (TryQueueCapturedSnapshotForPeer(peerId, authPeers, bytes, sha256, hostTick, revision))
                anyQueued = true;
            else
                ApprovedWaitingPeers.Add(peerId);
        }

        if (anyQueued)
            PumpTransfers();
    }

    private static bool TryQueueSnapshotForPeer(int peerId)
    {
        MirrorSyncRuntime.HostPublisher.FlushBeforeSnapshot(Environment.TickCount64);
        long revision = Interlocked.Read(ref _worldRevision);
        if (!TryCaptureHostGameSnapshot(out byte[] bytes, out int hostTick))
        {
            Log.Warning($"[RimStream.Mirror] Host is not in a live Playing map yet; cannot queue snapshot for peer {peerId}.");
            return false;
        }

        byte[] sha256 = SnapshotProtocol.ComputeSha256(bytes);
        var authPeers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        if (!TryQueueCapturedSnapshotForPeer(peerId, authPeers, bytes, sha256, hostTick, revision))
            return false;

        PumpTransfers();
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
            var catalog = HostDefCatalogBuilder.BuildInitialCatalogForPeer(peer, RimStreamSession.HostEpoch);
            byte[] encodedCatalog = DefCatalogCodec.Encode(catalog);
            if (!RimStreamSession.TrySendToPeer(peerId, PacketType.DefCatalogSync, encodedCatalog))
            {
                Log.Warning($"[RimStream.Mirror] Failed to send DefCatalogSync to peer {peerId}.");
                return false;
            }
            Log.Message($"[RimStream.Mirror] Sent DefCatalogSync ({encodedCatalog.Length:N0} B, missingMods={catalog.MissingModNames.Count}, entries={catalog.Entries.Count}) to peer {peerId}.");
        }
        else
        {
            HostDefCatalogBuilder.ClearPeer(peerId);
        }

        var id = Sender.QueueSnapshot(peerId, RimStreamSession.HostEpoch, hostTick, bytes, sha256);
        Snapshots[peerId] = new SentSnapshot(id, revision, hostTick, sha256);
        Log.Message($"[RimStream.Mirror] Queued world snapshot ({bytes.Length:N0} B, tick={hostTick}) for peer {peerId}.");
        return true;
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        Sender.CancelPeer(peerId);
        HostDefCatalogBuilder.ClearPeer(peerId);
        PendingDisclosurePeers.Remove(peerId);
        ApprovedWaitingPeers.Remove(peerId);
        Snapshots.Remove(peerId);
        SnapshotStartedPeers.Remove(peerId);
        ReadyPeers.Remove(peerId);
    }

    internal static void HandleSnapshotReady(int peerId, ReadOnlySpan<byte> payload)
    {
        if (Sender.HasPendingSnapshot(peerId) || !Snapshots.TryGetValue(peerId, out var sent)) return;
        if (!SnapshotProtocol.TryDecodeEnd(payload, out var ready) || ready.HostEpoch != RimStreamSession.HostEpoch ||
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
        WorldEventSync.SendActiveHostDialogsToPeer(peerId);
    }

    private static void UpdateHostWorld()
    {
        var world = Current.Game;
        if (ReferenceEquals(_hostWorld, world)) return;
        bool replacedWorld = _hostWorld != null;
        _hostWorld = world;
        if (!replacedWorld) return;

        ResetHostState();
        RimStreamSession.RotateHostEpoch();
        foreach (var peer in RimStreamSession.GetAuthenticatedPeersSnapshot())
            RimStreamSession.HostServer?.DisconnectPeer(peer.PeerId);
    }

    private static void ResetHostState()
    {
        Sender.CancelAll();
        HostDefCatalogBuilder.ResetAll();
        PendingDisclosurePeers.Clear();
        ApprovedWaitingPeers.Clear();
        _nextSnapshotRetryMs = 0;
        Snapshots.Clear();
        _resyncPending = false;
        Interlocked.Exchange(ref _worldRevision, 0);
        SnapshotStartedPeers.Clear();
        ReadyPeers.Clear();
        RimStreamSession.ClearResumeApprovals();
        MirrorSyncRuntime.HostPublisher.Reset();
    }

    internal static void ResetSession()
    {
        ResetHostState();
        _hostWorld = null;
        if (!IsCurrentGameMirror)
            MirrorSurrogateDefRegistry.ClearAll();
        ResetClientTransfer();
    }

    private static void OnClientAuthenticated(WelcomePayload welcome)
    {
        ResetClientTransfer();
        _snapshotGeneration = RimStreamSession.ClientConnection?.ActiveGeneration ?? 0;
        Receiver.BindEpoch(welcome.HostEpoch);
    }

    private static void OnClientDisconnected(int generation)
    {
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
            _readyGeneration = 0;
            MirrorSyncRuntime.ClientApplier.Reset();
            ClientVisualTicker.Reset();
        }
        if (packet.Type is PacketType.WorldSnapshotBegin or PacketType.WorldSnapshotChunk or PacketType.WorldSnapshotEnd)
            Receiver.HandlePacket(packet.Type, packet.Payload);
    }

    internal static bool TryDeferWorldUpdate(IncomingPacket packet)
    {
        if (packet.Type == PacketType.DefCatalogSync)
        {
            if (_isLoadingMirror || _loadedSnapshot.HasValue)
            {
                if (DeferredDeltas.Count >= MaxDeferredPackets || packet.Payload.Length > MaxDeferredBytes - _deferredBytes)
                {
                    RetrySnapshot("Snapshot catch-up exceeded buffer limits.");
                    return true;
                }
                DeferredDeltas.Enqueue(packet);
                _deferredBytes += packet.Payload.Length;
                return true;
            }
            return false;
        }

        if (IsMirrorWorldReady || !PacketDescriptor.ShouldDeferDuringSnapshotLoad(packet.Type))
            return false;

        if (Receiver.IsReceiving || _isLoadingMirror || _loadedSnapshot.HasValue)
        {
            if (DeferredDeltas.Count >= MaxDeferredPackets || packet.Payload.Length > MaxDeferredBytes - _deferredBytes)
            {
                RetrySnapshot("Snapshot catch-up exceeded buffer limits.");
                return true;
            }
            DeferredDeltas.Enqueue(packet);
            _deferredBytes += packet.Payload.Length;
        }
        return true;
    }

    private static void OnClientSnapshotCompleted(CompletedSnapshot snapshot)
    {
        if (!RimStreamSession.IsMirrorClient || snapshot.HostEpoch != RimStreamSession.HostEpoch)
            return;

        CleanupPendingTempFile();
        string token = $"{MirrorSaveTokenPrefix}{snapshot.SnapshotId:N}";
        string tempPath = Path.Combine(Path.GetTempPath(), $"{token}.rws");
        try
        {
            byte[] dataToLoad = snapshot.Data;
            if (MirrorSurrogateDefRegistry.HasActiveCatalog)
            {
                dataToLoad = MirrorXmlSanitizer.SanitizeXmlBytes(
                    snapshot.Data,
                    MirrorSurrogateDefRegistry.CreateSanitizerContext(),
                    out var stats);
                Log.Message($"[RimStream.Mirror] Sanitized snapshot XML ({snapshot.Data.Length:N0} -> {dataToLoad.Length:N0} B): grids={stats.GridsRemapped}, classesRewritten={stats.MissingClassesRewritten}, elemsRemoved={stats.MissingElementsRemoved}, nulled={stats.MissingStandaloneNulled}, dictPruned={stats.DictEntriesPruned}, listPruned={stats.UnsafeListItemsPruned}, partsPruned={stats.BodyPartsPruned}, layersPruned={stats.PlanetLayersPruned}.");
            }
            File.WriteAllBytes(tempPath, dataToLoad);
            _pendingSaveToken = token;
            _pendingTempFile = tempPath;
            _loadedSnapshot = new SnapshotEndPayload(snapshot.HostEpoch, snapshot.SnapshotId, snapshot.HostTick, snapshot.Sha256);
            _isLoadingMirror = true;

            Log.Message($"[RimStream.Mirror] Verified snapshot {snapshot.SnapshotId:N} ({dataToLoad.Length:N0} B, tick={snapshot.HostTick}); loading native mirror Game.");
            GameDataSaveLoader.LoadGame(token);
        }
        catch (Exception ex)
        {
            _isLoadingMirror = false;
            CleanupPendingTempFile();
            RetrySnapshot($"Failed to initiate native mirror load: {ex}");
        }
    }

    internal static void NotifyMirrorLoadFinished(Game? loadedGame)
    {
        if (!_isLoadingMirror || _pendingSaveToken == null || _resolvedLoadToken != _pendingSaveToken ||
            loadedGame == null || !ReferenceEquals(loadedGame, Current.Game) || !_loadedSnapshot.HasValue)
            return;

        _activeMirrorGame = new System.WeakReference<Game>(loadedGame);

        _isLoadingMirror = false;
        CleanupPendingTempFile();
    }

    private static void FinishClientCatchup(SnapshotEndPayload snapshot)
    {
        if (_isLoadingMirror || LongEventHandler.AnyEventNowOrWaiting || Current.ProgramState != ProgramState.Playing) return;
        if (!IsCurrentGameMirror || !RimStreamSession.IsClientAuthenticated ||
            _snapshotGeneration != RimStreamSession.ClientConnection?.ActiveGeneration || snapshot.HostEpoch != RimStreamSession.HostEpoch)
        {
            ResetClientTransfer();
            return;
        }

        int budget = 128;
        IsReplayingDeferredUpdates = true;
        try
        {
            while (budget-- > 0 && DeferredDeltas.TryDequeue(out var packet))
            {
                _deferredBytes -= packet.Payload.Length;
                RimStreamSession.ReplayWorldUpdate(packet);
            }
        }
        finally
        {
            IsReplayingDeferredUpdates = false;
        }
        if (DeferredDeltas.Count > 0) return;

        if (!RimStreamSession.TrySendToHost(PacketType.WorldSnapshotReady, SnapshotProtocol.EncodeEnd(snapshot)))
        {
            RetrySnapshot("Could not acknowledge snapshot.");
            return;
        }
        _readyGeneration = _snapshotGeneration;
        _loadedSnapshot = null;
    }

    private static void RetrySnapshot(string reason)
    {
        Log.Warning($"[RimStream.Mirror] Retrying snapshot: {reason}");
        ResetClientTransfer();
        RimStreamSession.ClientConnection?.Reconnect();
    }

    private static void ResetClientTransfer()
    {
        Receiver.Reset();
        _readyGeneration = 0;
        _snapshotGeneration = 0;
        _loadedSnapshot = null;
        DeferredDeltas.Clear();
        _deferredBytes = 0;
        _isLoadingMirror = false;
        CleanupPendingTempFile();
    }

    internal static void ClearMirrorGameBinding()
    {
        _activeMirrorGame = null;
        MirrorSurrogateDefRegistry.ClearAll();
    }

    private static void CleanupPendingTempFile()
    {
        _resolvedLoadToken = null;
        _pendingSaveToken = null;
        if (_pendingTempFile != null)
        {
            TryDeleteFile(_pendingTempFile);
            _pendingTempFile = null;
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
