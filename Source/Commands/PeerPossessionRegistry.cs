using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Declarative adapter contract for third-party direct-control / avatar / RPG possession mods
/// that expose a local static possessed-pawn singleton. Registered providers contain zero hard
/// compile-time mod references while <see cref="PeerPossessionRegistry"/> manages multi-peer
/// ownership, snapshot load isolation, per-peer Host context rotation, and choice-prompt routing.
/// </summary>
public interface IPossessionContextProvider
{
    string ProviderId { get; }
    int? GetLocalPossessedPawnId();
    void SyncLocalPeerPossession(int? assignedPawnId);
    IDisposable? EnterHostPeerScope(int peerId, int? possessedPawnId, bool unmaskGizmoQuery);
    void ActivateHostPeerPawnState(int peerId, Pawn pawn);
    void TickHostPeer(int peerId, Pawn pawn);
    void ReleaseHostPeerPawnState(int peerId, Pawn? pawn);
    bool OwnsFloatingHudCommand(Map map, Pawn possessedPawn, Command cmd);
    void ApplySharedIntSet(string key, IReadOnlyCollection<int> values);
    void ApplyForcedInteractionChoiceScope(int choiceCode, Action action);
    IDisposable? EnterHostSnapshotScrubScope() => null;
    void UpdateClientBeforePhysics(long nowMs) { }
}

public sealed record StaticPossessionBindingSpec(
    string ProviderId,
    Type StateType,
    Type AvatarType,
    string AvatarStaticFieldName,
    string AvatarPawnFieldName,
    string? LastAvatarPawnFieldName = null,
    string? DrawingGizmosFlagFieldName = null,
    string? CameraLockNullableFieldName = null,
    string? SetAvatarMethodName = null,
    string? ClearAvatarMethodName = null,
    string? AvatarTickMethodName = null,
    string? CleanupPawnMethodName = null,
    string? SharedPawnSetFieldName = null,
    string? ForcedInteractionFieldName = null,
    string? SkipDialogFieldName = null,
    string? AvatarInteractingDoorFieldName = null,
    string? AvatarDrawGizmosMethodName = null,
    string? AvatarGizmoBoundsFieldName = null);

internal enum PossessionRequestKind : byte
{
    ClaimPawn = 1,
    ReleasePawn = 2,
    ToggleSharedInt = 3,
    PromptReply = 4
}

public readonly record struct PossessionPromptWire(
    long PromptId,
    int MapId,
    int InitiatorPawnId,
    int RecipientPawnId,
    string InitiatorLabel,
    string RecipientLabel,
    string InteractionDefName);

/// <summary>
/// R637 Funnel 4: Engine-level per-peer inhabited/possessed pawn ownership registry (<c>PeerId &lt;-&gt; PawnId</c>).
/// Isolates Host-scribed <c>World.ExposeData</c> static possession singletons on Mirror Clients, rotates
/// per-peer possession context during Host remote command/AI/tick execution so multiple peers can simultaneously
/// inhabit distinct pawns, and routes blocking social choice prompts targeting a possessed pawn to its owning peer.
/// </summary>
public sealed class PeerPossessionRegistry
{
    public const int HostPeerId = 0;
    public const string ChannelPossessionReq = "rimcoop.r637.possession_req";
    public const string ChannelPossessionSync = "rimcoop.r637.possession_sync";
    public const string ChannelPossessionPrompt = "rimcoop.r637.possession_prompt";

    private const int MaxSharedIntSets = 16;
    private const int MaxEntriesPerSharedSet = 512;
    private const int MaxPendingPrompts = 16;
    private const long PromptTimeoutMs = 60_000L;

    public static PeerPossessionRegistry Shared { get; } = new();

    private static readonly FieldInfo? InteractionsTrackerPawnField =
        typeof(Pawn_InteractionsTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private readonly object _gate = new();
    private readonly Dictionary<int, int> _pawnByPeer = new();
    private readonly Dictionary<int, int> _peerByPawn = new();
    private readonly Dictionary<string, HashSet<int>> _sharedIntSets = new(StringComparer.Ordinal);
    private readonly List<IPossessionContextProvider> _providers = new();
    private readonly HashSet<string> _choiceInteractionDefNames = new(StringComparer.Ordinal)
    {
        "RomanceAttempt",
        "MarriageProposal"
    };

    private sealed record PendingInteractionPrompt(
        long PromptId,
        int OwnerPeerId,
        int MapId,
        int InitiatorPawnId,
        int RecipientPawnId,
        string InteractionDefName,
        long CreatedAtMs);

    private readonly Dictionary<long, PendingInteractionPrompt> _pendingPrompts = new();
    private long _nextPromptId = 1;
    private static bool _channelsRegistered;
    private static bool _patched;

    [ThreadStatic] private static int _hostScopeDepth;
    [ThreadStatic] private static int _activeHostScopePeerId;
    [ThreadStatic] private static bool _replayingPromptInteraction;
    [ThreadStatic] private static int _suppressClientRequestDepth;

    public Func<bool>? TestIsHostOverride { get; set; }
    public Func<bool>? TestIsClientOverride { get; set; }
    public Func<int>? TestLocalPeerIdOverride { get; set; }
    public Func<int, bool>? TestCanControlPeerOverride { get; set; }
    public Func<string, byte[], bool>? TestSendToHostOverride { get; set; }
    public Action<string, byte[]>? TestBroadcastOverride { get; set; }
    public Action<int, string, byte[]>? TestSendToPeerOverride { get; set; }
    public Func<int, int, Pawn?>? TestPawnResolverOverride { get; set; }
    public Action<PossessionPromptWire>? TestPromptClientDisplayOverride { get; set; }

    public int ActiveHostScopePeerId => _hostScopeDepth > 0 ? _activeHostScopePeerId : HostPeerId;
    public bool IsInRemoteHostPeerScope => _hostScopeDepth > 0 && _activeHostScopePeerId > 0;
    public static bool IsSuppressingClientRequests => _suppressClientRequestDepth > 0;

    internal bool EffectiveIsHost => TestIsHostOverride?.Invoke() ?? RimCoopSession.IsHost;
    internal bool EffectiveIsClient => TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
    internal int EffectiveLocalPeerId => TestLocalPeerIdOverride?.Invoke()
        ?? (EffectiveIsClient ? Math.Max(1, RimCoopSession.LocalPeerId) : HostPeerId);

    public static void EnsureChannelsRegistered()
    {
        if (_channelsRegistered) return;
        _channelsRegistered = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelPossessionReq, Shared.HandleRequestOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelPossessionSync, Shared.HandleSyncOnClient);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelPossessionPrompt, Shared.HandlePromptOnClient);
    }

    public static void ApplyAll(Harmony harmony)
    {
        EnsureChannelsRegistered();
        if (_patched) return;
        _patched = true;

        var pawnTick = AccessTools.DeclaredMethod(typeof(Pawn), "Tick") ?? AccessTools.Method(typeof(Pawn), "Tick");
        if (pawnTick != null)
        {
            harmony.Patch(
                pawnTick,
                prefix: new HarmonyMethod(typeof(PeerPossessionRegistry), nameof(Pawn_Tick_HostPossessionScope_Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(PeerPossessionRegistry), nameof(Pawn_Tick_HostPossessionScope_Finalizer)) { priority = Priority.Last });
        }

        var doSingleTick = AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick));
        if (doSingleTick != null)
        {
            harmony.Patch(
                doSingleTick,
                postfix: new HarmonyMethod(typeof(PeerPossessionRegistry), nameof(TickManager_DoSingleTick_HostPossession_Postfix)));
        }

        var tryInteract = AccessTools.Method(
            typeof(Pawn_InteractionsTracker),
            nameof(Pawn_InteractionsTracker.TryInteractWith),
            new[] { typeof(Pawn), typeof(InteractionDef) });
        if (tryInteract != null)
        {
            harmony.Patch(
                tryInteract,
                prefix: new HarmonyMethod(typeof(PeerPossessionRegistry), nameof(Pawn_InteractionsTracker_TryInteractWith_Prefix)) { priority = Priority.First });
        }
    }

    public void RegisterProvider(IPossessionContextProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        EnsureChannelsRegistered();
        lock (_gate)
        {
            for (int i = _providers.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_providers[i].ProviderId, provider.ProviderId, StringComparison.Ordinal))
                    _providers.RemoveAt(i);
            }
            _providers.Add(provider);
        }
    }

    public void RegisterChoiceInteractionDefName(string interactionDefName)
    {
        if (string.IsNullOrWhiteSpace(interactionDefName)) return;
        lock (_gate)
        {
            _choiceInteractionDefNames.Add(interactionDefName.Trim());
        }
    }

    public void ResetSessionState()
    {
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            _pawnByPeer.Clear();
            _peerByPawn.Clear();
            _sharedIntSets.Clear();
            _pendingPrompts.Clear();
            providers = _providers.ToArray();
        }
        using (EnterSuppressClientRequestScope())
        {
            for (int i = 0; i < providers.Length; i++)
            {
                try { providers[i].SyncLocalPeerPossession(null); }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, $"PeerPossessionRegistry.Reset.{providers[i].ProviderId}", ex);
                }
            }
        }
    }

    internal void ResetForTest()
    {
        lock (_gate)
        {
            _pawnByPeer.Clear();
            _peerByPawn.Clear();
            _sharedIntSets.Clear();
            _pendingPrompts.Clear();
            _providers.Clear();
            _choiceInteractionDefNames.Clear();
            _choiceInteractionDefNames.Add("RomanceAttempt");
            _choiceInteractionDefNames.Add("MarriageProposal");
            _nextPromptId = 1;
        }
        TestIsHostOverride = null;
        TestIsClientOverride = null;
        TestLocalPeerIdOverride = null;
        TestCanControlPeerOverride = null;
        TestSendToHostOverride = null;
        TestBroadcastOverride = null;
        TestSendToPeerOverride = null;
        TestPawnResolverOverride = null;
        TestPromptClientDisplayOverride = null;
    }

    internal static IDisposable EnterSuppressClientRequestScope() => new SuppressClientReqScope();

    /// <summary>
    /// Temporarily clears local Host static possession singletons (<c>Avatar</c> / <c>lastAvatarPawn</c>)
    /// while capturing a network world snapshot for Mirror Clients so Host-local possession is never
    /// scribed into network snapshots. Restores Host's local fields immediately upon disposal.
    /// </summary>
    public IDisposable? EnterHostSnapshotScrubScope()
    {
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (_providers.Count == 0)
                return null;
            providers = _providers.ToArray();
        }

        List<IDisposable>? scopes = null;
        for (int i = 0; i < providers.Length; i++)
        {
            try
            {
                var scope = providers[i].EnterHostSnapshotScrubScope();
                if (scope != null)
                    (scopes ??= new List<IDisposable>(providers.Length)).Add(scope);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.RemoteApply,
                    $"PeerPossessionRegistry.SnapshotScrub.{providers[i].ProviderId}",
                    ex);
            }
        }

        if (scopes == null || scopes.Count == 0)
            return null;
        return scopes.Count == 1 ? scopes[0] : new CompositeDisposableScope(scopes);
    }

    private sealed class CompositeDisposableScope : IDisposable
    {
        private readonly List<IDisposable> _scopes;
        private bool _disposed;
        public CompositeDisposableScope(List<IDisposable> scopes) => _scopes = scopes;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = _scopes.Count - 1; i >= 0; i--)
            {
                try { _scopes[i].Dispose(); }
                catch { }
            }
        }
    }

    private sealed class SuppressClientReqScope : IDisposable
    {
        private bool _disposed;
        public SuppressClientReqScope() => _suppressClientRequestDepth++;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _suppressClientRequestDepth = Math.Max(0, _suppressClientRequestDepth - 1);
        }
    }

    public bool TryGetPossessedPawnId(int peerId, out int pawnId)
    {
        lock (_gate)
            return _pawnByPeer.TryGetValue(peerId, out pawnId);
    }

    public bool TryGetControllingPeer(int pawnId, out int peerId)
    {
        if (pawnId < 0)
        {
            peerId = -1;
            return false;
        }
        lock (_gate)
            return _peerByPawn.TryGetValue(pawnId, out peerId);
    }

    public bool IsPossessedByAnyPeer(int pawnId) => TryGetControllingPeer(pawnId, out _);

    public bool IsPossessedByOtherPeer(int pawnId, int requestingPeerId) =>
        TryGetControllingPeer(pawnId, out int ownerPeer) && ownerPeer != requestingPeerId;

    public bool IsLocallyPossessed(int pawnId)
    {
        if (pawnId < 0) return false;
        int localPeer = EffectiveLocalPeerId;
        if (TryGetPossessedPawnId(localPeer, out int assigned))
            return assigned == pawnId;

        IPossessionContextProvider[] providers;
        lock (_gate)
            providers = _providers.ToArray();
        for (int i = 0; i < providers.Length; i++)
        {
            if (providers[i].GetLocalPossessedPawnId() == pawnId)
                return true;
        }
        return false;
    }

    public int? GetLocallyPossessedPawnId()
    {
        int localPeer = EffectiveLocalPeerId;
        if (TryGetPossessedPawnId(localPeer, out int assigned) && assigned >= 0)
            return assigned;

        IPossessionContextProvider[] providers;
        lock (_gate)
            providers = _providers.ToArray();
        for (int i = 0; i < providers.Length; i++)
        {
            if (providers[i].GetLocalPossessedPawnId() is { } pid && pid >= 0)
                return pid;
        }
        return null;
    }

    public Pawn? GetLocallyPossessedPawn(Map? preferredMap = null)
    {
        if (GetLocallyPossessedPawnId() is not { } pawnId || pawnId < 0)
            return null;
        return ResolvePawn(preferredMap?.uniqueID ?? -1, pawnId);
    }

    public IReadOnlyDictionary<int, int> GetPossessionSnapshot()
    {
        lock (_gate)
            return new Dictionary<int, int>(_pawnByPeer);
    }

    public IReadOnlyCollection<int> GetSharedIntSetSnapshot(string key)
    {
        if (string.IsNullOrEmpty(key)) return Array.Empty<int>();
        lock (_gate)
            return _sharedIntSets.TryGetValue(key, out var set) ? set.ToArray() : Array.Empty<int>();
    }

    public bool TryResolveFloatingHudGizmoOwner(Map? map, Command? cmd, out int ownerPawnId)
    {
        ownerPawnId = -1;
        if (map == null || cmd == null) return false;
        if (GetLocallyPossessedPawn(map) is not { Spawned: true } possessedPawn || possessedPawn.Map != map)
            return false;

        IPossessionContextProvider[] providers;
        lock (_gate)
            providers = _providers.ToArray();
        for (int i = 0; i < providers.Length; i++)
        {
            try
            {
                if (providers[i].OwnsFloatingHudCommand(map, possessedPawn, cmd))
                {
                    ownerPawnId = possessedPawn.thingIDNumber;
                    return true;
                }
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, $"PeerPossessionRegistry.HudOwner.{providers[i].ProviderId}", ex);
            }
        }
        return false;
    }

    /// <summary>
    /// Invoked after Mirror Client finishes loading a world snapshot so Host-scribed static possession
    /// singletons (e.g. <c>World.ExposeData</c> trailing fields) are immediately scrubbed and rebound
    /// solely to this client's own <see cref="EffectiveLocalPeerId"/> slot.
    /// </summary>
    public void OnClientMirrorWorldLoaded()
    {
        if (!EffectiveIsClient) return;
        int localPeer = EffectiveLocalPeerId;
        int? myAssigned = TryGetPossessedPawnId(localPeer, out int pid) ? pid : null;
        ApplyLocalPossessionToProviders(myAssigned);
    }

    public void UpdateClientPossessionFrameBeforePhysics(long nowMs)
    {
        if (!EffectiveIsClient) return;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (_providers.Count == 0)
                return;
            providers = _providers.ToArray();
        }
        for (int i = 0; i < providers.Length; i++)
        {
            try { providers[i].UpdateClientBeforePhysics(nowMs); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, $"PeerPossessionRegistry.ClientPrePhysics.{providers[i].ProviderId}", ex);
            }
        }
    }

    public void OnHostPeerAuthenticated(int peerId)
    {
        if (!EffectiveIsHost || peerId <= 0) return;
        byte[] payload = EncodeSyncPayload();
        SendToPeer(peerId, ChannelPossessionSync, payload);
    }

    public bool TryClaimPawnOnHost(int peerId, int pawnId, out string rejectReason)
    {
        rejectReason = string.Empty;
        if (peerId < 0 || pawnId < 0)
        {
            rejectReason = "InvalidPeerOrPawn";
            return false;
        }
        if (peerId > 0 && !CanPeerControlOnHost(peerId))
        {
            rejectReason = "SpectatorCannotPossess";
            return false;
        }

        Pawn? targetPawn = ResolvePawn(-1, pawnId);
        if (targetPawn != null)
        {
            if (IsPawnDeadDestroyedOrMental(targetPawn))
            {
                rejectReason = "PawnUnavailable";
                return false;
            }
            if (TestPawnResolverOverride == null &&
                Faction.OfPlayerSilentFail != null &&
                !ColonyStateSync.CanPlayerOrderPawn(targetPawn))
            {
                rejectReason = "PawnNotPlayerControllable";
                return false;
            }
        }

        int? previousPawnForPeer = null;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (_peerByPawn.TryGetValue(pawnId, out int existingOwner) && existingOwner != peerId)
            {
                rejectReason = "PawnAlreadyPossessedByOtherPeer";
                return false;
            }
            if (_pawnByPeer.TryGetValue(peerId, out int oldPawn))
            {
                if (oldPawn == pawnId)
                {
                    providers = Array.Empty<IPossessionContextProvider>();
                }
                else
                {
                    previousPawnForPeer = oldPawn;
                    _peerByPawn.Remove(oldPawn);
                    _pawnByPeer[peerId] = pawnId;
                    _peerByPawn[pawnId] = peerId;
                    providers = _providers.ToArray();
                }
            }
            else
            {
                _pawnByPeer[peerId] = pawnId;
                _peerByPawn[pawnId] = peerId;
                providers = _providers.ToArray();
            }
        }

        if (previousPawnForPeer is { } prevId && providers.Length > 0)
        {
            Pawn? prevPawn = ResolvePawn(-1, prevId);
            for (int i = 0; i < providers.Length; i++)
            {
                try { providers[i].ReleaseHostPeerPawnState(peerId, prevPawn); }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, $"PeerPossessionRegistry.ReleaseOld.{providers[i].ProviderId}", ex);
                }
            }
        }

        if (peerId == HostPeerId)
        {
            ApplyLocalPossessionToProviders(pawnId);
        }
        else if (targetPawn != null)
        {
            IPossessionContextProvider[] allProviders;
            lock (_gate)
                allProviders = _providers.ToArray();
            for (int i = 0; i < allProviders.Length; i++)
            {
                try { allProviders[i].ActivateHostPeerPawnState(peerId, targetPawn); }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, $"PeerPossessionRegistry.Activate.{allProviders[i].ProviderId}", ex);
                }
            }
        }

        BroadcastPossessionSyncFromHost();
        return true;
    }

    public bool ReleasePeerOnHost(int peerId, bool broadcast = true)
    {
        int removedPawnId;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (!_pawnByPeer.Remove(peerId, out removedPawnId))
                return false;
            _peerByPawn.Remove(removedPawnId);
            providers = _providers.ToArray();
        }

        Pawn? pawn = ResolvePawn(-1, removedPawnId);
        for (int i = 0; i < providers.Length; i++)
        {
            try { providers[i].ReleaseHostPeerPawnState(peerId, pawn); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, $"PeerPossessionRegistry.Release.{providers[i].ProviderId}", ex);
            }
        }

        if (peerId == HostPeerId)
            ApplyLocalPossessionToProviders(null);

        if (broadcast)
            BroadcastPossessionSyncFromHost();
        return true;
    }

    public bool RevokePawnOnHost(int pawnId, bool broadcast = true)
    {
        int ownerPeer;
        lock (_gate)
        {
            if (!_peerByPawn.TryGetValue(pawnId, out ownerPeer))
                return false;
        }
        return ReleasePeerOnHost(ownerPeer, broadcast);
    }

    public bool ToggleSharedIntMemberOnHost(int peerId, string key, int memberId, bool? explicitContains = null)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 64) return false;
        if (peerId > 0 && !CanPeerControlOnHost(peerId)) return false;

        int[] snapshot;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (!_sharedIntSets.TryGetValue(key, out var set))
            {
                if (_sharedIntSets.Count >= MaxSharedIntSets) return false;
                set = new HashSet<int>();
                _sharedIntSets[key] = set;
            }
            bool targetState = explicitContains ?? !set.Contains(memberId);
            if (targetState)
            {
                if (set.Count >= MaxEntriesPerSharedSet && !set.Contains(memberId))
                    return false;
                set.Add(memberId);
            }
            else
            {
                set.Remove(memberId);
            }
            snapshot = set.ToArray();
            providers = _providers.ToArray();
        }

        ApplySharedSetToProviders(providers, key, snapshot);
        BroadcastPossessionSyncFromHost();
        return true;
    }

    public bool RequestClaimFromClient(int pawnId)
    {
        if (_suppressClientRequestDepth > 0 || pawnId < 0) return false;
        if (!EffectiveIsClient) return false;
        if (TestCanControlPeerOverride == null && CoopPresenceManager.IsLocalSpectator) return false;

        using var ms = new MemoryStream(16);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)PossessionRequestKind.ClaimPawn);
        w.Write(pawnId);
        w.Flush();
        return SendToHost(ChannelPossessionReq, ms.ToArray());
    }

    public bool RequestReleaseFromClient()
    {
        if (_suppressClientRequestDepth > 0 || !EffectiveIsClient) return false;
        if (TestCanControlPeerOverride == null && CoopPresenceManager.IsLocalSpectator) return false;

        byte[] bytes = [1, (byte)PossessionRequestKind.ReleasePawn];
        return SendToHost(ChannelPossessionReq, bytes);
    }

    public bool RequestSharedIntToggleFromClient(string key, int memberId, bool? explicitContains = null)
    {
        if (_suppressClientRequestDepth > 0 || !EffectiveIsClient || string.IsNullOrWhiteSpace(key) || key.Length > 64)
            return false;
        if (TestCanControlPeerOverride == null && CoopPresenceManager.IsLocalSpectator) return false;

        using var ms = new MemoryStream(32);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)PossessionRequestKind.ToggleSharedInt);
        w.Write(key);
        w.Write(memberId);
        byte mode = explicitContains.HasValue ? (explicitContains.Value ? (byte)1 : (byte)0) : (byte)2;
        w.Write(mode);
        w.Flush();
        return SendToHost(ChannelPossessionReq, ms.ToArray());
    }

    public bool SendPromptReplyFromClient(long promptId, int choiceCode)
    {
        if (promptId <= 0 || choiceCode is < 0 or > 2) return false;
        using var ms = new MemoryStream(16);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)PossessionRequestKind.PromptReply);
        w.Write(promptId);
        w.Write((byte)choiceCode);
        w.Flush();
        return SendToHost(ChannelPossessionReq, ms.ToArray());
    }

    public IDisposable EnterHostPeerContext(int peerId, bool unmaskGizmoQuery = false)
    {
        if (!EffectiveIsHost || peerId <= 0)
            return NoOpDisposable.Instance;

        int? assignedPawnId = TryGetPossessedPawnId(peerId, out int pid) ? pid : null;
        IPossessionContextProvider[] providers;
        lock (_gate)
            providers = _providers.ToArray();

        if (providers.Length == 0)
            return new HostPeerContextScope(peerId, null);

        var handles = new List<IDisposable>(providers.Length);
        for (int i = 0; i < providers.Length; i++)
        {
            try
            {
                if (providers[i].EnterHostPeerScope(peerId, assignedPawnId, unmaskGizmoQuery) is { } h)
                    handles.Add(h);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, $"PeerPossessionRegistry.EnterScope.{providers[i].ProviderId}", ex);
            }
        }
        return new HostPeerContextScope(peerId, handles);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class HostPeerContextScope : IDisposable
    {
        private readonly int _prevPeerId;
        private readonly List<IDisposable>? _handles;
        private bool _disposed;

        public HostPeerContextScope(int peerId, List<IDisposable>? handles)
        {
            _prevPeerId = _activeHostScopePeerId;
            _activeHostScopePeerId = peerId;
            _hostScopeDepth++;
            _handles = handles;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_handles != null)
            {
                for (int i = _handles.Count - 1; i >= 0; i--)
                {
                    try { _handles[i].Dispose(); }
                    catch { /* isolate provider cleanup */ }
                }
            }
            _hostScopeDepth = Math.Max(0, _hostScopeDepth - 1);
            _activeHostScopePeerId = _hostScopeDepth > 0 ? _prevPeerId : HostPeerId;
        }
    }

    internal void TickRemotePeersOnHost()
    {
        if (!EffectiveIsHost) return;
        KeyValuePair<int, int>[] entries;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            if (_pawnByPeer.Count == 0 || _providers.Count == 0) return;
            entries = _pawnByPeer.ToArray();
            providers = _providers.ToArray();
        }

        for (int i = 0; i < entries.Length; i++)
        {
            int peerId = entries[i].Key;
            int pawnId = entries[i].Value;
            Pawn? pawn = ResolvePawn(-1, pawnId);
            if (pawn == null || pawn.Destroyed || pawn.health?.Dead == true)
            {
                ReleasePeerOnHost(peerId, broadcast: true);
                continue;
            }
            if (peerId <= 0)
                continue;

            using (EnterHostPeerContext(peerId, unmaskGizmoQuery: false))
            {
                for (int p = 0; p < providers.Length; p++)
                {
                    try { providers[p].TickHostPeer(peerId, pawn); }
                    catch (Exception ex)
                    {
                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, $"PeerPossessionRegistry.TickPeer.{providers[p].ProviderId}", ex);
                    }
                }
            }
        }
    }

    private static void Pawn_Tick_HostPossessionScope_Prefix(Pawn __instance, out IDisposable? __state)
    {
        __state = null;
        if (__instance == null || !Shared.EffectiveIsHost) return;
        if (Shared.TryGetControllingPeer(__instance.thingIDNumber, out int ownerPeer) && ownerPeer > 0)
            __state = Shared.EnterHostPeerContext(ownerPeer, unmaskGizmoQuery: false);
    }

    private static Exception? Pawn_Tick_HostPossessionScope_Finalizer(IDisposable? __state, Exception? __exception)
    {
        __state?.Dispose();
        return __exception;
    }

    private static void TickManager_DoSingleTick_HostPossession_Postfix()
    {
        if (Shared.EffectiveIsHost)
            Shared.TickRemotePeersOnHost();
    }

    private static bool Pawn_InteractionsTracker_TryInteractWith_Prefix(
        Pawn_InteractionsTracker __instance,
        Pawn? recipient,
        InteractionDef? intDef,
        ref bool __result)
    {
        if (_replayingPromptInteraction || recipient == null || intDef == null || !Shared.EffectiveIsHost)
            return true;

        Pawn? initiator = InteractionsTrackerPawnField?.GetValue(__instance) as Pawn;
        if (initiator == null) return true;

        if (!Shared.ShouldRouteInteractionPromptToRemotePeer(initiator, recipient, intDef.defName, out int ownerPeer))
            return true;

        if (Shared.TryQueueRemoteInteractionPromptOnHost(ownerPeer, initiator, recipient, intDef.defName))
        {
            __result = true;
            return false;
        }
        return true;
    }

    internal bool ShouldRouteInteractionPromptToRemotePeer(Pawn initiator, Pawn recipient, string? interactionDefName, out int ownerPeer)
    {
        ownerPeer = -1;
        if (initiator == null || recipient == null || string.IsNullOrEmpty(interactionDefName))
            return false;
        lock (_gate)
        {
            if (!_choiceInteractionDefNames.Contains(interactionDefName))
                return false;
            if (!_peerByPawn.TryGetValue(recipient.thingIDNumber, out ownerPeer) || ownerPeer <= 0)
                return false;
        }
        return true;
    }

    internal bool TryQueueRemoteInteractionPromptOnHost(int ownerPeer, Pawn initiator, Pawn recipient, string interactionDefName)
    {
        long nowMs = Environment.TickCount64;
        long promptId;
        int mapId = recipient.MapHeld?.uniqueID ?? initiator.MapHeld?.uniqueID ?? -1;
        lock (_gate)
        {
            PruneExpiredPromptsLocked(nowMs);
            if (_pendingPrompts.Count >= MaxPendingPrompts)
                return false;
            promptId = _nextPromptId++;
            _pendingPrompts[promptId] = new PendingInteractionPrompt(
                promptId,
                ownerPeer,
                mapId,
                initiator.thingIDNumber,
                recipient.thingIDNumber,
                interactionDefName,
                nowMs);
        }

        string initiatorLabel = SafePawnLabel(initiator);
        string recipientLabel = SafePawnLabel(recipient);
        byte[] wire = EncodePromptWire(new PossessionPromptWire(
            promptId,
            mapId,
            initiator.thingIDNumber,
            recipient.thingIDNumber,
            initiatorLabel,
            recipientLabel,
            interactionDefName));
        SendToPeer(ownerPeer, ChannelPossessionPrompt, wire);
        return true;
    }

    private static string SafePawnLabel(Pawn pawn)
    {
        try { return pawn.Name?.ToStringShort ?? pawn.def?.defName ?? $"Pawn#{pawn.thingIDNumber}"; }
        catch { return $"Pawn#{pawn.thingIDNumber}"; }
    }

    private void PruneExpiredPromptsLocked(long nowMs)
    {
        if (_pendingPrompts.Count == 0) return;
        List<long>? expired = null;
        foreach (var kv in _pendingPrompts)
        {
            if (nowMs - kv.Value.CreatedAtMs > PromptTimeoutMs)
                (expired ??= new List<long>(4)).Add(kv.Key);
        }
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
                _pendingPrompts.Remove(expired[i]);
        }
    }

    internal void HandleRequestOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!EffectiveIsHost || peerId <= 0 || packet.Data == null || packet.Data.Length < 2)
            return;
        if (!CanPeerControlOnHost(peerId))
            return;

        try
        {
            using var ms = new MemoryStream(packet.Data, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            if (r.ReadByte() != 1) return;
            var kind = (PossessionRequestKind)r.ReadByte();
            switch (kind)
            {
                case PossessionRequestKind.ClaimPawn:
                {
                    if (ms.Length - ms.Position < 4) return;
                    int pawnId = r.ReadInt32();
                    _ = TryClaimPawnOnHost(peerId, pawnId, out _);
                    break;
                }
                case PossessionRequestKind.ReleasePawn:
                {
                    _ = ReleasePeerOnHost(peerId, broadcast: true);
                    break;
                }
                case PossessionRequestKind.ToggleSharedInt:
                {
                    string key = r.ReadString();
                    int memberId = r.ReadInt32();
                    byte mode = r.ReadByte();
                    bool? explicitContains = mode switch { 0 => false, 1 => true, _ => null };
                    _ = ToggleSharedIntMemberOnHost(peerId, key, memberId, explicitContains);
                    break;
                }
                case PossessionRequestKind.PromptReply:
                {
                    long promptId = r.ReadInt64();
                    int choiceCode = r.ReadByte();
                    ApplyPromptReplyOnHost(peerId, promptId, choiceCode);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.AuthoritativeExecution, "PeerPossessionRegistry.HandleRequestOnHost", ex);
        }
    }

    private void ApplyPromptReplyOnHost(int peerId, long promptId, int choiceCode)
    {
        if (choiceCode is < 0 or > 2) return;
        PendingInteractionPrompt? pending;
        IPossessionContextProvider[] providers;
        lock (_gate)
        {
            PruneExpiredPromptsLocked(Environment.TickCount64);
            if (!_pendingPrompts.TryGetValue(promptId, out pending) || pending.OwnerPeerId != peerId)
                return;
            _pendingPrompts.Remove(promptId);
            providers = _providers.ToArray();
        }

        Pawn? initiator = ResolvePawn(pending.MapId, pending.InitiatorPawnId);
        Pawn? recipient = ResolvePawn(pending.MapId, pending.RecipientPawnId);
        var intDef = DefDatabase<InteractionDef>.GetNamedSilentFail(pending.InteractionDefName);
        if (initiator?.interactions == null || recipient == null || intDef == null)
            return;

        using (EnterHostPeerContext(peerId, unmaskGizmoQuery: false))
        {
            Action execute = () =>
            {
                bool prev = _replayingPromptInteraction;
                _replayingPromptInteraction = true;
                try
                {
                    initiator.interactions.TryInteractWith(recipient, intDef);
                }
                finally
                {
                    _replayingPromptInteraction = prev;
                }
            };

            if (providers.Length > 0)
            {
                providers[0].ApplyForcedInteractionChoiceScope(choiceCode, execute);
            }
            else
            {
                execute();
            }
        }
    }

    internal void HandleSyncOnClient(CustomModSyncPayload packet)
    {
        if (packet.Data == null || packet.Data.Length < 3) return;
        try
        {
            using var ms = new MemoryStream(packet.Data, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            if (r.ReadByte() != 1) return;

            int pairCount = r.ReadUInt16();
            if (pairCount > 128) return;
            var pairs = new List<(int PeerId, int PawnId)>(pairCount);
            for (int i = 0; i < pairCount; i++)
            {
                int pid = r.ReadInt32();
                int pawnId = r.ReadInt32();
                if (pid >= 0 && pawnId >= 0)
                    pairs.Add((pid, pawnId));
            }

            int setCount = ms.Position < ms.Length ? r.ReadByte() : 0;
            if (setCount > MaxSharedIntSets) return;
            var sets = new Dictionary<string, int[]>(setCount, StringComparer.Ordinal);
            for (int s = 0; s < setCount; s++)
            {
                string key = r.ReadString();
                int len = r.ReadUInt16();
                if (len > MaxEntriesPerSharedSet) return;
                var vals = new int[len];
                for (int j = 0; j < len; j++)
                    vals[j] = r.ReadInt32();
                if (!string.IsNullOrEmpty(key))
                    sets[key] = vals;
            }

            IPossessionContextProvider[] providers;
            lock (_gate)
            {
                _pawnByPeer.Clear();
                _peerByPawn.Clear();
                for (int i = 0; i < pairs.Count; i++)
                {
                    _pawnByPeer[pairs[i].PeerId] = pairs[i].PawnId;
                    _peerByPawn[pairs[i].PawnId] = pairs[i].PeerId;
                }
                _sharedIntSets.Clear();
                foreach (var kv in sets)
                    _sharedIntSets[kv.Key] = new HashSet<int>(kv.Value);
                providers = _providers.ToArray();
            }

            int localPeer = EffectiveLocalPeerId;
            int? myAssigned = TryGetPossessedPawnId(localPeer, out int myPawnId) ? myPawnId : null;
            ApplyLocalPossessionToProviders(myAssigned);
            foreach (var kv in sets)
                ApplySharedSetToProviders(providers, kv.Key, kv.Value);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "PeerPossessionRegistry.HandleSyncOnClient", ex);
        }
    }

    internal void HandlePromptOnClient(CustomModSyncPayload packet)
    {
        if (packet.Data == null || !TryDecodePromptWire(packet.Data, out var prompt))
            return;

        if (TestPromptClientDisplayOverride != null)
        {
            TestPromptClientDisplayOverride(prompt);
            return;
        }

        if (Find.WindowStack == null) return;
        string title = $"{prompt.InitiatorLabel} -> {prompt.RecipientLabel} ({prompt.InteractionDefName})";
        string acceptText = LanguageDatabase.activeLanguage != null && "Accept".CanTranslate() ? "Accept".Translate().ToString() : "Accept";
        string rejectText = LanguageDatabase.activeLanguage != null && "RejectLetter".CanTranslate() ? "RejectLetter".Translate().ToString() : "Reject";
        var dialog = new Dialog_MessageBox(
            title,
            acceptText,
            () => SendPromptReplyFromClient(prompt.PromptId, choiceCode: 1),
            rejectText,
            () => SendPromptReplyFromClient(prompt.PromptId, choiceCode: 2),
            title: null,
            buttonADestructive: false,
            acceptAction: () => SendPromptReplyFromClient(prompt.PromptId, choiceCode: 1),
            cancelAction: () => SendPromptReplyFromClient(prompt.PromptId, choiceCode: 0));
        dialog.forcePause = false;
        Find.WindowStack.Add(dialog);
    }

    public void BroadcastPossessionSyncFromHost()
    {
        if (!EffectiveIsHost) return;
        byte[] wire = EncodeSyncPayload();
        if (TestBroadcastOverride != null)
        {
            TestBroadcastOverride(ChannelPossessionSync, wire);
            return;
        }
        CommandSessionBridge.BroadcastCustomModToClients(ChannelPossessionSync, wire);
    }

    internal byte[] EncodeSyncPayload()
    {
        KeyValuePair<int, int>[] pairs;
        KeyValuePair<string, int[]>[] sets;
        lock (_gate)
        {
            pairs = _pawnByPeer.ToArray();
            sets = _sharedIntSets.Select(kv => new KeyValuePair<string, int[]>(kv.Key, kv.Value.ToArray())).ToArray();
        }

        using var ms = new MemoryStream(64 + pairs.Length * 8);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((ushort)Math.Min(pairs.Length, 128));
        for (int i = 0; i < pairs.Length && i < 128; i++)
        {
            w.Write(pairs[i].Key);
            w.Write(pairs[i].Value);
        }
        w.Write((byte)Math.Min(sets.Length, MaxSharedIntSets));
        for (int s = 0; s < sets.Length && s < MaxSharedIntSets; s++)
        {
            w.Write(sets[s].Key);
            int[] arr = sets[s].Value;
            int len = Math.Min(arr.Length, MaxEntriesPerSharedSet);
            w.Write((ushort)len);
            for (int j = 0; j < len; j++)
                w.Write(arr[j]);
        }
        w.Flush();
        return ms.ToArray();
    }

    internal static byte[] EncodePromptWire(in PossessionPromptWire p)
    {
        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write(p.PromptId);
        w.Write(p.MapId);
        w.Write(p.InitiatorPawnId);
        w.Write(p.RecipientPawnId);
        w.Write(p.InitiatorLabel ?? string.Empty);
        w.Write(p.RecipientLabel ?? string.Empty);
        w.Write(p.InteractionDefName ?? string.Empty);
        w.Flush();
        return ms.ToArray();
    }

    internal static bool TryDecodePromptWire(byte[] data, out PossessionPromptWire prompt)
    {
        prompt = default;
        if (data == null || data.Length < 22) return false;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            if (r.ReadByte() != 1) return false;
            long promptId = r.ReadInt64();
            int mapId = r.ReadInt32();
            int initId = r.ReadInt32();
            int recId = r.ReadInt32();
            string initLabel = r.ReadString();
            string recLabel = r.ReadString();
            string defName = r.ReadString();
            if (promptId <= 0 || initId < 0 || recId < 0 || string.IsNullOrEmpty(defName))
                return false;
            prompt = new PossessionPromptWire(promptId, mapId, initId, recId, initLabel, recLabel, defName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyLocalPossessionToProviders(int? assignedPawnId)
    {
        IPossessionContextProvider[] providers;
        lock (_gate)
            providers = _providers.ToArray();

        using (EnterSuppressClientRequestScope())
        {
            for (int i = 0; i < providers.Length; i++)
            {
                try { providers[i].SyncLocalPeerPossession(assignedPawnId); }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, $"PeerPossessionRegistry.SyncLocal.{providers[i].ProviderId}", ex);
                }
            }
        }
    }

    private static void ApplySharedSetToProviders(IPossessionContextProvider[] providers, string key, IReadOnlyCollection<int> values)
    {
        using (EnterSuppressClientRequestScope())
        {
            for (int i = 0; i < providers.Length; i++)
            {
                try { providers[i].ApplySharedIntSet(key, values); }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, $"PeerPossessionRegistry.SharedSet.{providers[i].ProviderId}", ex);
                }
            }
        }
    }

    private static bool IsPawnDeadDestroyedOrMental(Pawn pawn) =>
        pawn.Destroyed ||
        pawn.health?.Dead == true ||
        pawn.mindState?.mentalStateHandler?.InMentalState == true;

    private bool CanPeerControlOnHost(int peerId)
    {
        if (TestCanControlPeerOverride != null)
            return TestCanControlPeerOverride(peerId);
        return PeerPermissionManager.Shared.CanControl(peerId) && MirrorWorldBootstrap.CanControl(peerId);
    }

    private Pawn? ResolvePawn(int preferredMapId, int pawnId)
    {
        if (TestPawnResolverOverride != null)
            return TestPawnResolverOverride(preferredMapId, pawnId);
        return EntityLookup.FindPawnEverywhere(preferredMapId, pawnId);
    }

    private bool SendToHost(string channel, byte[] data)
    {
        if (TestSendToHostOverride != null)
            return TestSendToHostOverride(channel, data);
        return CommandSessionBridge.SendCustomModToHost(channel, data);
    }

    private void SendToPeer(int peerId, string channel, byte[] data)
    {
        if (TestSendToPeerOverride != null)
        {
            TestSendToPeerOverride(peerId, channel, data);
            return;
        }
        CommandSessionBridge.SendCustomModToPeer(peerId, RimCoopSession.HostEpoch, channel, data);
    }
}

public readonly record struct PlacedGizmoSlot(
    float UnscaledX,
    float UnscaledY,
    float UnscaledWidth,
    float UnscaledHeight);

public sealed record AvatarCornerGizmoLayoutPlan(
    float EffectiveScale,
    float MaxRowWidthUnscaled,
    Rect ScreenBounds,
    Rect ContentBoundsUnscaled,
    bool RequiresScroll,
    IReadOnlyList<PlacedGizmoSlot> RegularSlots,
    IReadOnlyList<PlacedGizmoSlot> ShrunkSlots);

/// <summary>
/// Pure viewport-safe layout solver for corner-anchored floating avatar gizmo panels.
/// Respects wide status/bar gizmos (e.g. 140..212px resource bars), clears top-right HUD pills and bottom main tabs,
/// reserves vertical space for pinned Needs panels, dynamically widens columns when non-shrinkable mod gizmos
/// (such as spell grids) exceed 4-column height, gently compacts scale if needed, and falls back to a clipped
/// scroll viewport for extreme gizmo counts so 0 pixels ever overflow any screen edge.
/// </summary>
public static class AvatarCornerGizmoLayout
{
    public const float GizmoHeight = 75f;
    public const float GizmoSpacing = 8f;
    public const float ShrunkSpacing = 3f;
    public const float SectionGap = 12f;
    public const float SideScreenMargin = 10f;
    public const float TopHudSafeMargin = 42f;
    public const float BottomMainTabsSafeMargin = 55f;

    public static AvatarCornerGizmoLayoutPlan Solve(
        int corner,
        float screenWidth,
        float screenHeight,
        float avatarUiScale,
        int pinnedNeedsCount,
        IReadOnlyList<float> regularDesiredWidths,
        int shrunkCount,
        float shrunkSize = 38.5f,
        float topHudClearanceY = TopHudSafeMargin)
    {
        int regCount = regularDesiredWidths?.Count ?? 0;
        if (regCount == 0 && shrunkCount <= 0)
        {
            return new AvatarCornerGizmoLayoutPlan(
                0.85f,
                332f,
                Rect.zero,
                Rect.zero,
                RequiresScroll: false,
                Array.Empty<PlacedGizmoSlot>(),
                Array.Empty<PlacedGizmoSlot>());
        }

        float safeScreenW = Math.Max(320f, screenWidth);
        float safeScreenH = Math.Max(240f, screenHeight);
        float clampedAvatarScale = Math.Clamp(float.IsFinite(avatarUiScale) ? avatarUiScale : 1f, 0.5f, 1.5f);
        int safeNeeds = Math.Clamp(pinnedNeedsCount, 0, 12);

        // GizmoCorner: 0 = TopRight, 1 = BottomRight, 2 = BottomLeft, 3 = TopLeft
        int normCorner = ((corner % 4) + 4) % 4;
        bool isTop = normCorner is 0 or 3;
        bool isRight = normCorner is 0 or 1;

        float effectiveTopHudMargin = Math.Clamp(
            float.IsFinite(topHudClearanceY) ? Math.Max(TopHudSafeMargin, topHudClearanceY) : TopHudSafeMargin,
            TopHudSafeMargin,
            safeScreenH * 0.35f);
        float needsReserveTopOrBottom = safeNeeds > 0 ? (safeNeeds * 40f * clampedAvatarScale + 45f) : 0f;
        float topSafeY = isTop
            ? effectiveTopHudMargin
            : effectiveTopHudMargin + (safeNeeds > 0 ? (safeNeeds * 40f * clampedAvatarScale + 20f) : 0f);
        float bottomSafeY = isTop
            ? safeScreenH - 48f - needsReserveTopOrBottom
            : safeScreenH - BottomMainTabsSafeMargin;

        float availHeightScreen = Math.Max(110f, bottomSafeY - topSafeY);
        float maxHorizontalScreenBudget = Math.Clamp(safeScreenW * 0.46f, 290f, Math.Max(290f, safeScreenW - 2f * SideScreenMargin));

        float baseScale = 0.85f * clampedAvatarScale;
        float minCompactScale = Math.Max(0.48f, 0.58f * clampedAvatarScale);

        float widestDesired = GizmoHeight;
        for (int i = 0; i < regCount; i++)
        {
            float w = regularDesiredWidths![i];
            if (float.IsFinite(w) && w > widestDesired)
                widestDesired = w;
        }

        // Phase 1: Try baseScale starting at classic 4 columns (332f), expanding horizontally up to maxHorizontalScreenBudget.
        float maxScreenRowLimitAtBase = (safeScreenW - 2f * SideScreenMargin) / baseScale;
        float minRowWidthForWidestAtBase = Math.Min(widestDesired, maxScreenRowLimitAtBase);
        float budgetUnscaledAtBase = Math.Max(minRowWidthForWidestAtBase, Math.Min(maxScreenRowLimitAtBase, maxHorizontalScreenBudget / baseScale));
        float defaultFourColWidth = Math.Max((GizmoHeight + GizmoSpacing) * 4f - GizmoSpacing, minRowWidthForWidestAtBase);

        for (int cols = 4; cols <= 12; cols++)
        {
            float candidateRowW = cols == 4
                ? defaultFourColWidth
                : Math.Max(minRowWidthForWidestAtBase, (GizmoHeight + GizmoSpacing) * cols - GizmoSpacing);
            if (candidateRowW > budgetUnscaledAtBase + 0.5f && cols > 4)
                candidateRowW = budgetUnscaledAtBase;

            MeasureRows(regularDesiredWidths!, shrunkCount, shrunkSize, candidateRowW, out float usedW, out float usedH);
            if (usedH * baseScale <= availHeightScreen + 0.5f && usedW * baseScale <= safeScreenW - 2f * SideScreenMargin + 0.5f)
            {
                return BuildPlacedPlan(
                    isTop, isRight, safeScreenW, topSafeY, bottomSafeY, availHeightScreen,
                    baseScale, candidateRowW, requiresScroll: false,
                    regularDesiredWidths!, shrunkCount, shrunkSize);
            }

            if (candidateRowW >= budgetUnscaledAtBase - 0.5f)
                break;
        }

        // Phase 2: Gently compact scale within [minCompactScale, baseScale) using full horizontal budget.
        for (float scale = baseScale - 0.04f; scale >= minCompactScale - 0.001f; scale -= 0.04f)
        {
            float clampedScale = Math.Max(minCompactScale, scale);
            float maxScreenLimit = (safeScreenW - 2f * SideScreenMargin) / clampedScale;
            float rowW = Math.Min(maxScreenLimit, Math.Max(Math.Min(widestDesired, maxScreenLimit), maxHorizontalScreenBudget / clampedScale));
            MeasureRows(regularDesiredWidths!, shrunkCount, shrunkSize, rowW, out float usedW, out float usedH);
            if (usedH * clampedScale <= availHeightScreen + 0.5f && usedW * clampedScale <= safeScreenW - 2f * SideScreenMargin + 0.5f)
            {
                return BuildPlacedPlan(
                    isTop, isRight, safeScreenW, topSafeY, bottomSafeY, availHeightScreen,
                    clampedScale, rowW, requiresScroll: false,
                    regularDesiredWidths!, shrunkCount, shrunkSize);
            }
            if (clampedScale <= minCompactScale + 0.001f)
                break;
        }

        // Phase 3: Extreme gizmo count / low-res fallback -> clipped scroll viewport within [topSafeY, bottomSafeY].
        const float ScrollbarGutterScreen = 20f;
        float scrollBudgetScreen = Math.Max(220f, maxHorizontalScreenBudget - ScrollbarGutterScreen);
        float scrollMaxLimit = (safeScreenW - 2f * SideScreenMargin - ScrollbarGutterScreen) / minCompactScale;
        float scrollRowW = Math.Min(scrollMaxLimit, Math.Max(Math.Min(widestDesired, scrollMaxLimit), scrollBudgetScreen / minCompactScale));
        return BuildPlacedPlan(
            isTop, isRight, safeScreenW, topSafeY, bottomSafeY, availHeightScreen,
            minCompactScale, scrollRowW, requiresScroll: true,
            regularDesiredWidths!, shrunkCount, shrunkSize);
    }

    private static void MeasureRows(
        IReadOnlyList<float> regularWidths,
        int shrunkCount,
        float shrunkSize,
        float maxRowWidth,
        out float maxUsedWidth,
        out float totalHeight)
    {
        maxUsedWidth = 0f;
        totalHeight = 0f;

        if (regularWidths.Count > 0)
        {
            int rows = 1;
            float curRow = 0f;
            for (int i = 0; i < regularWidths.Count; i++)
            {
                float w = SanitizeItemWidth(regularWidths[i], maxRowWidth);
                if (curRow > 0f && curRow + GizmoSpacing + w > maxRowWidth + 0.01f)
                {
                    if (curRow > maxUsedWidth) maxUsedWidth = curRow;
                    rows++;
                    curRow = w;
                }
                else
                {
                    curRow = curRow > 0f ? curRow + GizmoSpacing + w : w;
                }
            }
            if (curRow > maxUsedWidth) maxUsedWidth = curRow;
            totalHeight += rows * GizmoHeight + (rows - 1) * GizmoSpacing;
        }

        if (shrunkCount > 0)
        {
            float sSize = Math.Clamp(shrunkSize, 24f, maxRowWidth);
            if (regularWidths.Count > 0)
                totalHeight += SectionGap;

            int sRows = 1;
            float curRow = 0f;
            for (int i = 0; i < shrunkCount; i++)
            {
                if (curRow > 0f && curRow + ShrunkSpacing + sSize > maxRowWidth + 0.01f)
                {
                    if (curRow > maxUsedWidth) maxUsedWidth = curRow;
                    sRows++;
                    curRow = sSize;
                }
                else
                {
                    curRow = curRow > 0f ? curRow + ShrunkSpacing + sSize : sSize;
                }
            }
            if (curRow > maxUsedWidth) maxUsedWidth = curRow;
            totalHeight += sRows * sSize + (sRows - 1) * ShrunkSpacing;
        }
    }

    private static AvatarCornerGizmoLayoutPlan BuildPlacedPlan(
        bool isTop,
        bool isRight,
        float screenWidth,
        float topSafeY,
        float bottomSafeY,
        float availHeightScreen,
        float scale,
        float maxRowWidth,
        bool requiresScroll,
        IReadOnlyList<float> regularWidths,
        int shrunkCount,
        float shrunkSize)
    {
        MeasureRows(regularWidths, shrunkCount, shrunkSize, maxRowWidth, out float usedWidthUnscaled, out float usedHeightUnscaled);

        var regSlots = regularWidths.Count > 0 ? new PlacedGizmoSlot[regularWidths.Count] : Array.Empty<PlacedGizmoSlot>();
        var shrunkSlots = shrunkCount > 0 ? new PlacedGizmoSlot[shrunkCount] : Array.Empty<PlacedGizmoSlot>();

        if (requiresScroll)
        {
            // Local coordinates inside scroll content [0..usedWidthUnscaled, 0..usedHeightUnscaled] (top-down inside scroll view).
            float rightAnchorLocal = usedWidthUnscaled;
            float curY = 0f;
            if (regularWidths.Count > 0)
            {
                float rowUsed = 0f;
                for (int i = 0; i < regularWidths.Count; i++)
                {
                    float w = SanitizeItemWidth(regularWidths[i], maxRowWidth);
                    if (rowUsed > 0f && rowUsed + GizmoSpacing + w > maxRowWidth + 0.01f)
                    {
                        curY += GizmoHeight + GizmoSpacing;
                        rowUsed = 0f;
                    }
                    float x = isRight
                        ? rightAnchorLocal - rowUsed - w
                        : rowUsed;
                    regSlots[i] = new PlacedGizmoSlot(x, curY, w, GizmoHeight);
                    rowUsed += w + GizmoSpacing;
                }
                curY += GizmoHeight;
            }

            if (shrunkCount > 0)
            {
                float sSize = Math.Clamp(shrunkSize, 24f, maxRowWidth);
                if (regularWidths.Count > 0)
                    curY += SectionGap;
                float rowUsed = 0f;
                for (int i = 0; i < shrunkCount; i++)
                {
                    if (rowUsed > 0f && rowUsed + ShrunkSpacing + sSize > maxRowWidth + 0.01f)
                    {
                        curY += sSize + ShrunkSpacing;
                        rowUsed = 0f;
                    }
                    float x = isRight
                        ? rightAnchorLocal - rowUsed - sSize
                        : rowUsed;
                    shrunkSlots[i] = new PlacedGizmoSlot(x, curY, sSize, sSize);
                    rowUsed += sSize + ShrunkSpacing;
                }
            }

            const float ScrollbarGutterScreen = 20f;
            float viewportW = Math.Min(screenWidth - 2f * SideScreenMargin, usedWidthUnscaled * scale + ScrollbarGutterScreen);
            float viewportH = Math.Min(availHeightScreen, usedHeightUnscaled * scale);
            float viewportX = isRight ? (screenWidth - SideScreenMargin - viewportW) : SideScreenMargin;
            float viewportY = isTop ? topSafeY : (bottomSafeY - viewportH);

            return new AvatarCornerGizmoLayoutPlan(
                scale,
                maxRowWidth,
                new Rect(viewportX, viewportY, viewportW, viewportH),
                new Rect(0f, 0f, usedWidthUnscaled, usedHeightUnscaled),
                RequiresScroll: true,
                regSlots,
                shrunkSlots);
        }

        // Direct unscaled coordinates under GUI.matrix = scale * Prefs.UIScale.
        float anchorXUnscaled = isRight
            ? (screenWidth - SideScreenMargin) / scale
            : SideScreenMargin / scale;
        float startYUnscaled = isTop
            ? topSafeY / scale
            : (bottomSafeY / scale) - GizmoHeight;
        float rowStepReg = isTop ? (GizmoHeight + GizmoSpacing) : -(GizmoHeight + GizmoSpacing);

        float minXScreen = screenWidth;
        float maxXScreen = 0f;
        float minYScreen = bottomSafeY;
        float maxYScreen = topSafeY;

        float yCursor = startYUnscaled;
        if (regularWidths.Count > 0)
        {
            float rowUsed = 0f;
            for (int i = 0; i < regularWidths.Count; i++)
            {
                float w = SanitizeItemWidth(regularWidths[i], maxRowWidth);
                if (rowUsed > 0f && rowUsed + GizmoSpacing + w > maxRowWidth + 0.01f)
                {
                    yCursor += rowStepReg;
                    rowUsed = 0f;
                }
                float x = isRight
                    ? anchorXUnscaled - rowUsed - w
                    : anchorXUnscaled + rowUsed;
                regSlots[i] = new PlacedGizmoSlot(x, yCursor, w, GizmoHeight);

                minXScreen = Math.Min(minXScreen, x * scale);
                maxXScreen = Math.Max(maxXScreen, (x + w) * scale);
                minYScreen = Math.Min(minYScreen, yCursor * scale);
                maxYScreen = Math.Max(maxYScreen, (yCursor + GizmoHeight) * scale);

                rowUsed += w + GizmoSpacing;
            }
        }

        if (shrunkCount > 0)
        {
            float sSize = Math.Clamp(shrunkSize, 24f, maxRowWidth);
            float rowStepShrunk = isTop ? (sSize + ShrunkSpacing) : -(sSize + ShrunkSpacing);
            if (regularWidths.Count == 0)
            {
                yCursor = isTop ? (topSafeY / scale) : ((bottomSafeY / scale) - sSize);
            }
            else
            {
                yCursor = isTop
                    ? (yCursor + GizmoHeight + SectionGap)
                    : (yCursor - SectionGap - sSize);
            }

            float rowUsed = 0f;
            for (int i = 0; i < shrunkCount; i++)
            {
                if (rowUsed > 0f && rowUsed + ShrunkSpacing + sSize > maxRowWidth + 0.01f)
                {
                    yCursor += rowStepShrunk;
                    rowUsed = 0f;
                }
                float x = isRight
                    ? anchorXUnscaled - rowUsed - sSize
                    : anchorXUnscaled + rowUsed;
                shrunkSlots[i] = new PlacedGizmoSlot(x, yCursor, sSize, sSize);

                minXScreen = Math.Min(minXScreen, x * scale);
                maxXScreen = Math.Max(maxXScreen, (x + sSize) * scale);
                minYScreen = Math.Min(minYScreen, yCursor * scale);
                maxYScreen = Math.Max(maxYScreen, (yCursor + sSize) * scale);

                rowUsed += sSize + ShrunkSpacing;
            }
        }

        Rect bounds = new(minXScreen, minYScreen, Math.Max(0f, maxXScreen - minXScreen), Math.Max(0f, maxYScreen - minYScreen));
        return new AvatarCornerGizmoLayoutPlan(
            scale,
            maxRowWidth,
            bounds,
            new Rect(0f, 0f, usedWidthUnscaled, usedHeightUnscaled),
            RequiresScroll: false,
            regSlots,
            shrunkSlots);
    }

    private static float SanitizeItemWidth(float rawWidth, float maxRowWidth)
    {
        float w = float.IsFinite(rawWidth) && rawWidth > 1f ? rawWidth : GizmoHeight;
        return Math.Clamp(w, 24f, Math.Max(GizmoHeight, maxRowWidth));
    }
}

/// <summary>
/// Generalized soft-reflection possession provider driven purely by <see cref="StaticPossessionBindingSpec"/>.
/// Supports any mod using a static Avatar/Controller singleton without third-party compile-time references.
/// </summary>
public sealed class DeclarativeStaticPossessionProvider : IPossessionContextProvider
{
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly StaticPossessionBindingSpec _spec;
    private readonly FieldInfo? _avatarField;
    private readonly FieldInfo? _avatarPawnField;
    private readonly FieldInfo? _lastAvatarPawnField;
    private readonly FieldInfo? _drawingGizmosFlagField;
    private readonly FieldInfo? _cameraLockField;
    private readonly FieldInfo? _sharedPawnSetField;
    private readonly FieldInfo? _forcedInteractionField;
    private readonly FieldInfo? _skipDialogField;
    private readonly FieldInfo? _avatarInteractingDoorField;
    private readonly FieldInfo? _avatarGizmoBoundsField;
    private readonly FieldInfo? _avatarCachedGizmosField;
    private readonly FieldInfo? _avatarLastGizmoSourceField;
    private readonly FieldInfo? _avatarLastGizmoCacheFrameField;
    private readonly FieldInfo? _avatarMoveInputField;
    private readonly PropertyInfo? _controlsFrozenProp;
    private readonly FieldInfo? _modSettingsStaticField;
    private readonly FieldInfo? _settingsAvatarUiScaleField;
    private readonly FieldInfo? _settingsGizmoCornerField;
    private readonly FieldInfo? _settingsPinnedNeedsField;
    private readonly MethodInfo? _isPawnInVehicleMethod;
    private readonly MethodInfo? _setAvatarMethod;
    private readonly MethodInfo? _clearAvatarMethod;
    private readonly MethodInfo? _avatarTickMethod;
    private readonly MethodInfo? _cleanupPawnMethod;
    private readonly MethodInfo? _drawPlayerGizmosMethod;
    private readonly MethodInfo? _updateInputMethod;
    private readonly ConstructorInfo? _avatarPawnCtor;
    private readonly ConstructorInfo? _avatarEmptyCtor;

    private static readonly FieldInfo? DrawnHotKeysField =
        typeof(GizmoGridDrawer).GetField("drawnHotKeys", AllStatic);
    private static readonly Dictionary<Type, bool> ShrinkableAbilityTypeCache = new();

    private readonly Dictionary<int, object> _remotePeerAvatars = new();
    private readonly HashSet<int> _lastObservedHostSharedSet = new();
    private bool _inInternalSetOrClear;
    private int _trackedClientDoorId = -1;
    private long _trackedClientDoorWaitStartMs;
    private Vector2 _gizmoScrollPosition;

    private static DeclarativeStaticPossessionProvider? _activeHarmonyInstance;
    private static bool _testUpdateInputPatched;
    private static Vector3 _testMoveInputVector;
    private static long _testMoveInputExpiresMs;

    public string ProviderId => _spec.ProviderId;

    public DeclarativeStaticPossessionProvider(StaticPossessionBindingSpec spec, Harmony? harmony = null)
    {
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _avatarField = _spec.StateType.GetField(_spec.AvatarStaticFieldName, AllStatic);
        _avatarPawnField = _spec.AvatarType.GetField(_spec.AvatarPawnFieldName, AllInstance);
        _lastAvatarPawnField = !string.IsNullOrEmpty(_spec.LastAvatarPawnFieldName)
            ? _spec.StateType.GetField(_spec.LastAvatarPawnFieldName, AllStatic)
            : null;
        _drawingGizmosFlagField = !string.IsNullOrEmpty(_spec.DrawingGizmosFlagFieldName)
            ? _spec.StateType.GetField(_spec.DrawingGizmosFlagFieldName, AllStatic)
            : null;
        _cameraLockField = !string.IsNullOrEmpty(_spec.CameraLockNullableFieldName)
            ? _spec.StateType.GetField(_spec.CameraLockNullableFieldName, AllStatic)
            : null;
        _sharedPawnSetField = !string.IsNullOrEmpty(_spec.SharedPawnSetFieldName)
            ? _spec.StateType.GetField(_spec.SharedPawnSetFieldName, AllStatic)
            : null;
        _forcedInteractionField = !string.IsNullOrEmpty(_spec.ForcedInteractionFieldName)
            ? _spec.StateType.GetField(_spec.ForcedInteractionFieldName, AllStatic)
            : null;
        _skipDialogField = !string.IsNullOrEmpty(_spec.SkipDialogFieldName)
            ? _spec.StateType.GetField(_spec.SkipDialogFieldName, AllStatic)
            : null;
        _avatarInteractingDoorField = !string.IsNullOrEmpty(_spec.AvatarInteractingDoorFieldName)
            ? _spec.AvatarType.GetField(_spec.AvatarInteractingDoorFieldName, AllInstance)
            : null;
        _avatarGizmoBoundsField = !string.IsNullOrEmpty(_spec.AvatarGizmoBoundsFieldName)
            ? _spec.AvatarType.GetField(_spec.AvatarGizmoBoundsFieldName, AllInstance)
            : null;
        _avatarCachedGizmosField = _spec.AvatarType.GetField("_cachedGizmos", AllInstance);
        _avatarLastGizmoSourceField = _spec.AvatarType.GetField("_lastGizmoSource", AllInstance);
        _avatarLastGizmoCacheFrameField = _spec.AvatarType.GetField("_lastGizmoCacheFrame", AllInstance);
        _avatarMoveInputField = _spec.AvatarType.GetField("moveInput", AllInstance);
        _controlsFrozenProp = _spec.StateType.GetProperty("ControlsFrozen", AllStatic);

        var modAsm = _spec.AvatarType.Assembly;
        var modClass = modAsm.GetType($"{_spec.AvatarType.Namespace}.PerspectiveShiftMod");
        _modSettingsStaticField = modClass?.GetField("settings", AllStatic);
        if (_modSettingsStaticField != null)
        {
            var settingsType = _modSettingsStaticField.FieldType;
            _settingsAvatarUiScaleField = settingsType.GetField("avatarUIScale", AllInstance);
            _settingsGizmoCornerField = settingsType.GetField("gizmoCorner", AllInstance);
            _settingsPinnedNeedsField = settingsType.GetField("pinnedNeeds", AllInstance);
        }
        var modCompatType = modAsm.GetType($"{_spec.AvatarType.Namespace}.ModCompatibility");
        _isPawnInVehicleMethod = modCompatType != null
            ? AccessTools.Method(modCompatType, "IsPawnInVehicle")
            : null;

        _setAvatarMethod = !string.IsNullOrEmpty(_spec.SetAvatarMethodName)
            ? AccessTools.Method(_spec.StateType, _spec.SetAvatarMethodName)
            : null;
        _clearAvatarMethod = !string.IsNullOrEmpty(_spec.ClearAvatarMethodName)
            ? AccessTools.Method(_spec.StateType, _spec.ClearAvatarMethodName)
            : null;
        _avatarTickMethod = !string.IsNullOrEmpty(_spec.AvatarTickMethodName)
            ? AccessTools.Method(_spec.AvatarType, _spec.AvatarTickMethodName)
            : null;
        _cleanupPawnMethod = !string.IsNullOrEmpty(_spec.CleanupPawnMethodName)
            ? AccessTools.Method(_spec.StateType, _spec.CleanupPawnMethodName)
            : null;
        _drawPlayerGizmosMethod = !string.IsNullOrEmpty(_spec.AvatarDrawGizmosMethodName)
            ? AccessTools.Method(_spec.AvatarType, _spec.AvatarDrawGizmosMethodName, Type.EmptyTypes)
            : null;
        _updateInputMethod = AccessTools.Method(_spec.AvatarType, "UpdateInput", Type.EmptyTypes);

        _avatarPawnCtor = _spec.AvatarType.GetConstructor(AllInstance, binder: null, new[] { typeof(Pawn) }, modifiers: null);
        _avatarEmptyCtor = _spec.AvatarType.GetConstructor(AllInstance, binder: null, Type.EmptyTypes, modifiers: null);

        if (harmony != null)
            InstallMethodHooks(harmony);
    }

    private void InstallMethodHooks(Harmony harmony)
    {
        _activeHarmonyInstance = this;
        if (_setAvatarMethod != null)
        {
            harmony.Patch(
                _setAvatarMethod,
                prefix: new HarmonyMethod(typeof(DeclarativeStaticPossessionProvider), nameof(StaticSetAvatar_Prefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(DeclarativeStaticPossessionProvider), nameof(StaticSetAvatar_Postfix)));
        }
        if (_clearAvatarMethod != null)
        {
            harmony.Patch(
                _clearAvatarMethod,
                prefix: new HarmonyMethod(typeof(DeclarativeStaticPossessionProvider), nameof(StaticClearAvatar_Prefix)) { priority = Priority.First });
        }
        if (_drawPlayerGizmosMethod != null && _avatarGizmoBoundsField != null)
        {
            harmony.Patch(
                _drawPlayerGizmosMethod,
                prefix: new HarmonyMethod(typeof(DeclarativeStaticPossessionProvider), nameof(StaticDrawPlayerGizmos_Prefix)) { priority = Priority.First });
        }
    }

    private object? CreateAvatarInstance(Pawn pawn)
    {
        if (_avatarPawnCtor != null)
            return _avatarPawnCtor.Invoke(new object[] { pawn });
        if (_avatarEmptyCtor != null && _avatarPawnField != null)
        {
            object obj = _avatarEmptyCtor.Invoke(null);
            _avatarPawnField.SetValue(obj, pawn);
            return obj;
        }
        return null;
    }

    private Pawn? ReadPawnFromAvatar(object? avatar) =>
        avatar != null && _avatarPawnField != null ? _avatarPawnField.GetValue(avatar) as Pawn : null;

    public int? GetLocalPossessedPawnId()
    {
        if (_avatarField == null) return null;
        Pawn? pawn = ReadPawnFromAvatar(_avatarField.GetValue(null));
        return pawn is { thingIDNumber: >= 0 } ? pawn.thingIDNumber : null;
    }

    public void SyncLocalPeerPossession(int? assignedPawnId)
    {
        if (_avatarField == null) return;

        if (!PeerPossessionRegistry.Shared.EffectiveIsClient)
        {
            if (assignedPawnId == null)
                _remotePeerAvatars.Clear();
            return;
        }

        // On Mirror Client: bind local Avatar directly without running Host-only job/Lord mutations,
        // and scrub any Host-scribed World.ExposeData singleton when assignedPawnId is null or differs.
        object? curAvatar = _avatarField.GetValue(null);
        Pawn? curPawn = ReadPawnFromAvatar(curAvatar);
        if (assignedPawnId is not { } targetId || targetId < 0)
        {
            if (curAvatar != null)
            {
                _inInternalSetOrClear = true;
                try
                {
                    _avatarField.SetValue(null, null);
                    _cameraLockField?.SetValue(null, null);
                    RestoreNormalCameraConfigIfCustom();
                }
                finally
                {
                    _inInternalSetOrClear = false;
                }
            }
            return;
        }

        if (curPawn != null && curPawn.thingIDNumber == targetId)
            return;

        Pawn? targetPawn = PeerPossessionRegistry.Shared.TestPawnResolverOverride != null
            ? PeerPossessionRegistry.Shared.TestPawnResolverOverride(-1, targetId)
            : EntityLookup.FindPawnEverywhere(Find.CurrentMap?.uniqueID ?? -1, targetId);
        if (targetPawn == null)
        {
            _avatarField.SetValue(null, null);
            RestoreNormalCameraConfigIfCustom();
            return;
        }

        object? newAvatar = CreateAvatarInstance(targetPawn);
        _avatarField.SetValue(null, newAvatar);
        _lastAvatarPawnField?.SetValue(null, targetPawn);
        _cameraLockField?.SetValue(null, null);
    }

    private static void RestoreNormalCameraConfigIfCustom()
    {
        var driver = Find.CameraDriver;
        if (driver?.config == null) return;
        Type cfgType = driver.config.GetType();
        if (ThingScribeSerializer.IsNonCoreModType(cfgType))
            driver.config = new CameraMapConfig_Normal();
    }

    public IDisposable? EnterHostPeerScope(int peerId, int? possessedPawnId, bool unmaskGizmoQuery)
    {
        if (_avatarField == null || peerId <= 0)
            return null;

        object? savedHostAvatar = _avatarField.GetValue(null);
        bool savedDrawingFlag = _drawingGizmosFlagField?.GetValue(null) is true;

        object? peerAvatar = null;
        if (possessedPawnId is { } pid && pid >= 0)
        {
            if (!_remotePeerAvatars.TryGetValue(peerId, out peerAvatar) ||
                ReadPawnFromAvatar(peerAvatar)?.thingIDNumber != pid)
            {
                Pawn? p = PeerPossessionRegistry.Shared.TestPawnResolverOverride != null
                    ? PeerPossessionRegistry.Shared.TestPawnResolverOverride(-1, pid)
                    : EntityLookup.FindPawnEverywhere(-1, pid);
                if (p != null)
                {
                    peerAvatar = CreateAvatarInstance(p);
                    if (peerAvatar != null)
                        _remotePeerAvatars[peerId] = peerAvatar;
                }
            }
        }

        _avatarField.SetValue(null, peerAvatar);
        if (unmaskGizmoQuery && _drawingGizmosFlagField != null)
            _drawingGizmosFlagField.SetValue(null, true);

        return new SavedStaticScope(this, peerId, savedHostAvatar, savedDrawingFlag, unmaskGizmoQuery);
    }

    public IDisposable? EnterHostSnapshotScrubScope()
    {
        if (_avatarField == null && _lastAvatarPawnField == null)
            return null;

        object? savedAvatar = _avatarField?.GetValue(null);
        object? savedLastPawn = _lastAvatarPawnField?.GetValue(null);
        if (savedAvatar == null && savedLastPawn == null)
            return null;

        _avatarField?.SetValue(null, null);
        _lastAvatarPawnField?.SetValue(null, null);
        return new HostSnapshotScrubScope(this, savedAvatar, savedLastPawn);
    }

    private sealed class HostSnapshotScrubScope : IDisposable
    {
        private readonly DeclarativeStaticPossessionProvider _owner;
        private readonly object? _savedAvatar;
        private readonly object? _savedLastPawn;
        private bool _disposed;

        public HostSnapshotScrubScope(
            DeclarativeStaticPossessionProvider owner,
            object? savedAvatar,
            object? savedLastPawn)
        {
            _owner = owner;
            _savedAvatar = savedAvatar;
            _savedLastPawn = savedLastPawn;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._avatarField?.SetValue(null, _savedAvatar);
            _owner._lastAvatarPawnField?.SetValue(null, _savedLastPawn);
        }
    }

    private sealed class SavedStaticScope : IDisposable
    {
        private readonly DeclarativeStaticPossessionProvider _owner;
        private readonly int _peerId;
        private readonly object? _savedHostAvatar;
        private readonly bool _savedDrawingFlag;
        private readonly bool _changedDrawingFlag;
        private bool _disposed;

        public SavedStaticScope(
            DeclarativeStaticPossessionProvider owner,
            int peerId,
            object? savedHostAvatar,
            bool savedDrawingFlag,
            bool changedDrawingFlag)
        {
            _owner = owner;
            _peerId = peerId;
            _savedHostAvatar = savedHostAvatar;
            _savedDrawingFlag = savedDrawingFlag;
            _changedDrawingFlag = changedDrawingFlag;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Persist any Avatar instance reassigned during remote SetAvatar/ClearAvatar before restoring Host's slot.
            object? afterPeerAvatar = _owner._avatarField?.GetValue(null);
            if (afterPeerAvatar != null && PeerPossessionRegistry.Shared.TryGetPossessedPawnId(_peerId, out int expectedPid) &&
                _owner.ReadPawnFromAvatar(afterPeerAvatar)?.thingIDNumber == expectedPid)
            {
                _owner._remotePeerAvatars[_peerId] = afterPeerAvatar;
            }
            if (_changedDrawingFlag && _owner._drawingGizmosFlagField != null)
                _owner._drawingGizmosFlagField.SetValue(null, _savedDrawingFlag);
            _owner._avatarField?.SetValue(null, _savedHostAvatar);
            _owner.PollAndBroadcastHostSharedSetIfChanged();
        }
    }

    public void ActivateHostPeerPawnState(int peerId, Pawn pawn)
    {
        if (peerId <= 0 || pawn == null || _avatarField == null)
            return;

        if (_remotePeerAvatars.TryGetValue(peerId, out var existing) && ReadPawnFromAvatar(existing) == pawn)
            return;

        object? savedHostAvatar = _avatarField.GetValue(null);
        object? savedLastPawn = _lastAvatarPawnField?.GetValue(null);
        _inInternalSetOrClear = true;
        try
        {
            _avatarField.SetValue(null, existing);
            if (_setAvatarMethod != null)
            {
                var parms = _setAvatarMethod.GetParameters();
                object?[] args = parms.Length == 2 ? [pawn, false] : [pawn];
                _setAvatarMethod.Invoke(null, args);
                object? created = _avatarField.GetValue(null);
                if (created != null)
                    _remotePeerAvatars[peerId] = created;
            }
            else
            {
                object? created = CreateAvatarInstance(pawn);
                if (created != null)
                    _remotePeerAvatars[peerId] = created;
            }
        }
        finally
        {
            _inInternalSetOrClear = false;
            _avatarField.SetValue(null, savedHostAvatar);
            if (_lastAvatarPawnField != null && savedLastPawn != null)
                _lastAvatarPawnField.SetValue(null, savedLastPawn);
        }
    }

    public void TickHostPeer(int peerId, Pawn pawn)
    {
        if (peerId <= 0 || _avatarTickMethod == null) return;
        PollAndBroadcastHostSharedSetIfChanged();
        if (_remotePeerAvatars.TryGetValue(peerId, out var peerAvatar) && peerAvatar != null)
        {
            _avatarTickMethod.Invoke(peerAvatar, null);
        }
    }

    public void ReleaseHostPeerPawnState(int peerId, Pawn? pawn)
    {
        if (peerId <= 0) return;
        _remotePeerAvatars.Remove(peerId, out var removedAvatar);
        if (pawn == null || _cleanupPawnMethod == null || _avatarField == null)
            return;

        object? savedHostAvatar = _avatarField.GetValue(null);
        try
        {
            _avatarField.SetValue(null, removedAvatar);
            _cleanupPawnMethod.Invoke(null, new object[] { pawn });
        }
        finally
        {
            _avatarField.SetValue(null, savedHostAvatar);
        }
    }

    public bool OwnsFloatingHudCommand(Map map, Pawn possessedPawn, Command cmd)
    {
        if (possessedPawn == null || cmd == null || !possessedPawn.Spawned)
            return false;

        // Fast O(1) check against the active Avatar's cached gizmo list so commands only emitted when temporarily
        // selected in Find.Selector (such as mod spell bars) match by exact reference without re-querying GetGizmos().
        object? curAvatar = _avatarField?.GetValue(null);
        if (curAvatar != null &&
            ReferenceEquals(ReadPawnFromAvatar(curAvatar), possessedPawn) &&
            _avatarCachedGizmosField?.GetValue(curAvatar) is IEnumerable<Gizmo> cachedList)
        {
            foreach (var g in cachedList)
            {
                if (g is not Command candidate) continue;
                if (ReferenceEquals(candidate, cmd))
                    return true;
                if (candidate.GetType() == cmd.GetType() &&
                    string.Equals(candidate.Label, cmd.Label, StringComparison.Ordinal) &&
                    Math.Abs(candidate.Order - cmd.Order) < 0.01f)
                {
                    return true;
                }
            }
        }

        bool prevFlag = _drawingGizmosFlagField?.GetValue(null) is true;
        var selList = Find.Selector?.SelectedObjectsListForReading;
        List<object>? savedSelection = null;
        bool swappedSelection = false;
        if (selList != null && !selList.Contains(possessedPawn))
        {
            savedSelection = new List<object>(selList);
            selList.Clear();
            selList.Add(possessedPawn);
            swappedSelection = true;
        }
        try
        {
            _drawingGizmosFlagField?.SetValue(null, true);
            foreach (var g in possessedPawn.GetGizmos())
            {
                if (g is not Command candidate) continue;
                if (ReferenceEquals(candidate, cmd))
                    return true;
                if (candidate.GetType() == cmd.GetType() &&
                    string.Equals(candidate.Label, cmd.Label, StringComparison.Ordinal) &&
                    Math.Abs(candidate.Order - cmd.Order) < 0.01f)
                {
                    return true;
                }
            }
        }
        finally
        {
            _drawingGizmosFlagField?.SetValue(null, prevFlag);
            if (swappedSelection && selList != null && savedSelection != null)
            {
                selList.Clear();
                selList.AddRange(savedSelection);
            }
        }
        return false;
    }

    public static bool ShouldReleaseClientInteractingDoor(
        bool doorDestroyedOrUnspawned,
        bool slowsPawns,
        bool canOpen,
        bool isOpen,
        int ticksTillFullyOpened,
        int pawnToDoorDistSqCells,
        long elapsedWaitMs)
    {
        if (doorDestroyedOrUnspawned || !slowsPawns || !canOpen || pawnToDoorDistSqCells > 4)
            return true;
        if (isOpen && ticksTillFullyOpened <= 0)
            return true;
        // If Host has not replicated openInt=true within 450 ms (e.g. brief tap or packet race), release so movement
        // never deadlocks; holding WASD into the door will cleanly re-request opening on the next frame.
        if (!isOpen && elapsedWaitMs >= 450L)
            return true;
        if (elapsedWaitMs >= 2400L)
            return true;
        return false;
    }

    public void UpdateClientBeforePhysics(long nowMs)
    {
        if (!PeerPossessionRegistry.Shared.EffectiveIsClient || _avatarField == null || _avatarInteractingDoorField == null)
            return;

        object? avatar = _avatarField.GetValue(null);
        Pawn? pawn = ReadPawnFromAvatar(avatar);
        if (avatar == null || pawn == null)
        {
            _trackedClientDoorId = -1;
            return;
        }

        if (_avatarInteractingDoorField.GetValue(avatar) is not Building_Door door)
        {
            _trackedClientDoorId = -1;
            return;
        }

        if (_trackedClientDoorId != door.thingIDNumber)
        {
            _trackedClientDoorId = door.thingIDNumber;
            _trackedClientDoorWaitStartMs = nowMs;
        }

        long elapsedMs = Math.Max(0L, nowMs - _trackedClientDoorWaitStartMs);
        bool invalid = door.Destroyed || !door.Spawned || !pawn.Spawned || door.Map == null || door.Map != pawn.Map;
        int distSq = invalid ? 999 : (pawn.Position - door.Position).LengthHorizontalSquared;
        bool canOpen = !invalid && door.PawnCanOpen(pawn);
        bool slows = !invalid && door.SlowsPawns;
        bool isOpen = !invalid && door.Open;
        int ticksLeft = invalid ? 0 : door.TicksTillFullyOpened;

        if (ShouldReleaseClientInteractingDoor(invalid, slows, canOpen, isOpen, ticksLeft, distSq, elapsedMs))
        {
            _avatarInteractingDoorField.SetValue(avatar, null);
            _trackedClientDoorId = -1;
            return;
        }

        // Keep client prediction lease alive while waiting at the door threshold so incoming PawnPoseBatch
        // packets never rubber-band physicsPosition or tweenedPos mid-open.
        if (pawn.Map != null)
        {
            Vector3 drawPos = pawn.Drawer?.tweener?.TweenedPos ?? pawn.DrawPos;
            UniversalDirectMotionRelay.RecordClientDirectMotion(
                pawn.Map.uniqueID,
                pawn.thingIDNumber,
                drawPos.x,
                drawPos.z,
                pawn.Position.x,
                pawn.Position.z,
                (byte)(pawn.Rotation.AsByte & 0x3),
                DirectMotionFlags.DoorApproach,
                nowMs);
        }
    }

    public void ApplySharedIntSet(string key, IReadOnlyCollection<int> values)
    {
        if (_sharedPawnSetField == null || !string.Equals(key, _spec.SharedPawnSetFieldName, StringComparison.Ordinal))
            return;
        if (_sharedPawnSetField.GetValue(null) is not HashSet<int> set)
        {
            set = new HashSet<int>();
            _sharedPawnSetField.SetValue(null, set);
        }
        set.Clear();
        foreach (int v in values)
            set.Add(v);
        _lastObservedHostSharedSet.Clear();
        foreach (int v in values)
            _lastObservedHostSharedSet.Add(v);
    }

    public void ApplyForcedInteractionChoiceScope(int choiceCode, Action action)
    {
        if (_forcedInteractionField == null || _skipDialogField == null)
        {
            action();
            return;
        }

        object? prevOutcome = _forcedInteractionField.GetValue(null);
        object? prevSkip = _skipDialogField.GetValue(null);
        try
        {
            // ForcedInteractionOutcome enum: 0 = None, 1 = ForceAccept, 2 = ForceReject
            object enumVal = Enum.ToObject(_forcedInteractionField.FieldType, Math.Clamp(choiceCode, 0, 2));
            _forcedInteractionField.SetValue(null, enumVal);
            _skipDialogField.SetValue(null, true);
            action();
        }
        finally
        {
            _skipDialogField.SetValue(null, prevSkip ?? false);
            if (prevOutcome != null)
                _forcedInteractionField.SetValue(null, prevOutcome);
        }
    }

    internal void PollAndBroadcastHostSharedSetIfChanged()
    {
        if (!PeerPossessionRegistry.Shared.EffectiveIsHost || _sharedPawnSetField == null)
            return;
        if (_sharedPawnSetField.GetValue(null) is not HashSet<int> liveSet)
            return;
        if (liveSet.SetEquals(_lastObservedHostSharedSet))
            return;

        _lastObservedHostSharedSet.Clear();
        foreach (int id in liveSet)
            _lastObservedHostSharedSet.Add(id);

        // Sync differences into PeerPossessionRegistry and broadcast once.
        string key = _spec.SharedPawnSetFieldName!;
        var currentReg = PeerPossessionRegistry.Shared.GetSharedIntSetSnapshot(key);
        var currentHash = new HashSet<int>(currentReg);
        bool anyChanged = false;
        foreach (int added in _lastObservedHostSharedSet)
        {
            if (!currentHash.Contains(added))
            {
                PeerPossessionRegistry.Shared.ToggleSharedIntMemberOnHost(PeerPossessionRegistry.HostPeerId, key, added, explicitContains: true);
                anyChanged = true;
            }
        }
        foreach (int removed in currentHash)
        {
            if (!_lastObservedHostSharedSet.Contains(removed))
            {
                PeerPossessionRegistry.Shared.ToggleSharedIntMemberOnHost(PeerPossessionRegistry.HostPeerId, key, removed, explicitContains: false);
                anyChanged = true;
            }
        }
        if (!anyChanged)
            PeerPossessionRegistry.Shared.BroadcastPossessionSyncFromHost();
    }

    private static bool StaticSetAvatar_Prefix(Pawn? __0, ref bool __1)
    {
        var inst = _activeHarmonyInstance;
        if (inst == null || inst._inInternalSetOrClear || __0 == null)
            return true;

        if (PeerPossessionRegistry.Shared.EffectiveIsClient)
        {
            if (!PeerPossessionRegistry.IsSuppressingClientRequests)
                PeerPossessionRegistry.Shared.RequestClaimFromClient(__0.thingIDNumber);
            return false;
        }

        if (PeerPossessionRegistry.Shared.EffectiveIsHost)
        {
            int activePeer = PeerPossessionRegistry.Shared.ActiveHostScopePeerId;
            if (activePeer > 0)
                __1 = false; // Suppress remote peer "Control Taken" toast on Host's screen.

            if (!PeerPossessionRegistry.Shared.TryClaimPawnOnHost(activePeer, __0.thingIDNumber, out _))
            {
                if (activePeer == 0)
                    MirrorInteractionGuard.NotifyBlockedOnce($"{__0.LabelShort} is already controlled by another player.");
                return false;
            }
        }
        return true;
    }

    private static void StaticSetAvatar_Postfix()
    {
        var inst = _activeHarmonyInstance;
        if (inst == null || inst._inInternalSetOrClear || !PeerPossessionRegistry.Shared.EffectiveIsHost)
            return;

        int activePeer = PeerPossessionRegistry.Shared.ActiveHostScopePeerId;
        if (activePeer > 0 && inst._avatarField?.GetValue(null) is { } created)
        {
            inst._remotePeerAvatars[activePeer] = created;
        }
    }

    private static bool StaticClearAvatar_Prefix()
    {
        var inst = _activeHarmonyInstance;
        if (inst == null || inst._inInternalSetOrClear)
            return true;

        if (PeerPossessionRegistry.Shared.EffectiveIsClient)
        {
            if (!PeerPossessionRegistry.IsSuppressingClientRequests)
            {
                PeerPossessionRegistry.Shared.RequestReleaseFromClient();
                return false;
            }
            return true;
        }

        if (PeerPossessionRegistry.Shared.EffectiveIsHost)
        {
            int activePeer = PeerPossessionRegistry.Shared.ActiveHostScopePeerId;
            if (activePeer > 0)
            {
                // Do not let remote ClearAvatar reset Host's CameraDriver.config or Cursor.visible!
                PeerPossessionRegistry.Shared.ReleasePeerOnHost(activePeer, broadcast: true);
                inst._avatarField?.SetValue(null, null);
                return false;
            }
            PeerPossessionRegistry.Shared.ReleasePeerOnHost(PeerPossessionRegistry.HostPeerId, broadcast: true);
        }
        return true;
    }

    private Thing ResolveGizmoSourceThing(Pawn pawn)
    {
        if (_isPawnInVehicleMethod != null)
        {
            try
            {
                object?[] args = [pawn, null, false, false];
                if (_isPawnInVehicleMethod.Invoke(null, args) is true &&
                    args[1] is Pawn vehicle &&
                    vehicle.Spawned)
                {
                    return vehicle;
                }
            }
            catch
            {
                // Ignore optional vehicle reflection mismatch and fall back to pawn.
            }
        }
        return pawn;
    }

    private void ReadAvatarUiSettings(Pawn pawn, out float avatarUiScale, out int gizmoCorner, out int activePinnedNeedsCount)
    {
        avatarUiScale = 1f;
        gizmoCorner = 0; // TopRight
        activePinnedNeedsCount = 0;

        object? settings = _modSettingsStaticField?.GetValue(null);
        if (settings != null)
        {
            if (_settingsAvatarUiScaleField?.GetValue(settings) is float s && float.IsFinite(s))
                avatarUiScale = Math.Clamp(s, 0.5f, 1.5f);
            if (_settingsGizmoCornerField?.GetValue(settings) is { } cornerEnum)
                gizmoCorner = Convert.ToInt32(cornerEnum);
            if (pawn.needs?.AllNeeds is { Count: > 0 } allNeeds &&
                _settingsPinnedNeedsField?.GetValue(settings) is ICollection<string> pinned &&
                pinned.Count > 0)
            {
                for (int i = 0; i < allNeeds.Count; i++)
                {
                    string? defName = allNeeds[i]?.def?.defName;
                    if (!string.IsNullOrEmpty(defName) && pinned.Contains(defName))
                        activePinnedNeedsCount++;
                }
            }
        }
    }

    private static bool IsShrinkableAbilityGizmo(Gizmo gizmo)
    {
        if (gizmo is not Command cmd)
            return false;
        if (cmd.shrinkable || cmd is Command_Ability)
            return true;

        Type type = cmd.GetType();
        lock (ShrinkableAbilityTypeCache)
        {
            if (ShrinkableAbilityTypeCache.TryGetValue(type, out bool cached))
                return cached;

            bool isAbility = false;
            for (Type? cur = type; cur != null && cur != typeof(Command); cur = cur.BaseType)
            {
                if (string.Equals(cur.Name, "Command_Ability", StringComparison.Ordinal))
                {
                    isAbility = true;
                    break;
                }
            }
            ShrinkableAbilityTypeCache[type] = isAbility;
            return isAbility;
        }
    }

    private static bool StaticDrawPlayerGizmos_Prefix(object? __instance)
    {
        var inst = _activeHarmonyInstance;
        if (inst == null || __instance == null || inst._avatarGizmoBoundsField == null)
            return true;

        if (Event.current != null && Event.current.type == EventType.Layout)
            return false;

        Pawn? pawn = inst.ReadPawnFromAvatar(__instance);
        if (pawn == null)
            return true;

        Thing source = inst.ResolveGizmoSourceThing(pawn);
        List<Gizmo>? cachedGizmos = inst._avatarCachedGizmosField?.GetValue(__instance) as List<Gizmo>;
        Thing? lastSource = inst._avatarLastGizmoSourceField?.GetValue(__instance) as Thing;
        int lastFrame = inst._avatarLastGizmoCacheFrameField?.GetValue(__instance) is int lf ? lf : -999;

        if (cachedGizmos == null || !ReferenceEquals(source, lastSource) || Time.frameCount - lastFrame >= 30)
        {
            bool prevDrawingFlag = inst._drawingGizmosFlagField?.GetValue(null) is true;
            var selList = Find.Selector?.SelectedObjectsListForReading;
            List<object>? savedSelection = null;
            bool swappedSelection = false;
            if (selList != null && !selList.Contains(source))
            {
                savedSelection = new List<object>(selList);
                selList.Clear();
                selList.Add(source);
                swappedSelection = true;
            }

            try
            {
                inst._drawingGizmosFlagField?.SetValue(null, true);
                cachedGizmos = source.GetGizmos().Where(static g => g != null).Distinct().OrderBy(static g => g.Order).ToList();
                inst._avatarCachedGizmosField?.SetValue(__instance, cachedGizmos);
                inst._avatarLastGizmoSourceField?.SetValue(__instance, source);
                inst._avatarLastGizmoCacheFrameField?.SetValue(__instance, Time.frameCount);
            }
            finally
            {
                inst._drawingGizmosFlagField?.SetValue(null, prevDrawingFlag);
                if (swappedSelection && selList != null && savedSelection != null)
                {
                    selList.Clear();
                    selList.AddRange(savedSelection);
                }
            }
        }

        var visibleRegular = new List<Gizmo>(cachedGizmos.Count);
        for (int i = 0; i < cachedGizmos.Count; i++)
        {
            var g = cachedGizmos[i];
            if (g != null && g.Visible)
                visibleRegular.Add(g);
        }

        if (visibleRegular.Count == 0)
        {
            inst._avatarGizmoBoundsField.SetValue(__instance, Rect.zero);
            return false;
        }

        // Extract shrinkable Command_Ability items when gizmos span > 2 four-column rows and > 1 shrinkable ability exists.
        var shrunkAbilities = new List<Command>();
        {
            int estRows = 1;
            float rowUsed = 0f;
            const float FourColMaxW = (AvatarCornerGizmoLayout.GizmoHeight + AvatarCornerGizmoLayout.GizmoSpacing) * 4f;
            for (int i = 0; i < visibleRegular.Count; i++)
            {
                var g = visibleRegular[i];
                if (IsShrinkableAbilityGizmo(g))
                    shrunkAbilities.Add((Command)g);
                float w = Math.Max(24f, g.GetWidth(360f));
                if (rowUsed > 0f && rowUsed + w > FourColMaxW)
                {
                    estRows++;
                    rowUsed = 0f;
                }
                rowUsed += w + AvatarCornerGizmoLayout.GizmoSpacing;
            }
            if (estRows <= 2 || shrunkAbilities.Count <= 1)
            {
                shrunkAbilities.Clear();
            }
            else
            {
                for (int i = 0; i < shrunkAbilities.Count; i++)
                    visibleRegular.Remove(shrunkAbilities[i]);
            }
        }

        // Probe real desired width with generous maxWidth (360f) so wide bars like Gizmo_ManaBar (212px),
        // Gizmo_EnergyShieldStatus (140px), and Gizmo_Slider (160px) report their true rendered width instead of 75px!
        var desiredWidths = new float[visibleRegular.Count];
        for (int i = 0; i < visibleRegular.Count; i++)
        {
            float probed = visibleRegular[i].GetWidth(360f);
            desiredWidths[i] = float.IsFinite(probed) && probed > 1f ? probed : AvatarCornerGizmoLayout.GizmoHeight;
        }

        float shrunkSize = shrunkAbilities.Count > 0 ? shrunkAbilities[0].GetShrunkSize : 38.5f;
        inst.ReadAvatarUiSettings(pawn, out float avatarUiScale, out int gizmoCorner, out int pinnedNeedsCount);
        int normCorner = ((gizmoCorner % 4) + 4) % 4;
        float topHudClearanceY = UI.RimCoopStatusHud.GetTopCornerClearanceY(isRightCorner: normCorner is 0 or 1);

        var plan = AvatarCornerGizmoLayout.Solve(
            gizmoCorner,
            Verse.UI.screenWidth,
            Verse.UI.screenHeight,
            avatarUiScale,
            pinnedNeedsCount,
            desiredWidths,
            shrunkAbilities.Count,
            shrunkSize,
            topHudClearanceY);

        if (DrawnHotKeysField?.GetValue(null) is HashSet<KeyCode> hotKeys)
            hotKeys.Clear();

        bool controlsFrozen = inst._controlsFrozenProp?.GetValue(null) is true;
        bool suppressHotkeys = controlsFrozen ||
                               (Find.Selector != null && Find.Selector.NumSelected > 0 && !Find.Selector.IsSelected(pawn));

        Gizmo? interactedGizmo = null;
        Event? interactEvent = null;
        Gizmo? floatMenuGizmo = null;
        bool isFirst = true;

        Matrix4x4 savedMatrix = GUI.matrix;
        float guiScale = plan.EffectiveScale * Prefs.UIScale;
        GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(guiScale, guiScale, 1f));
        bool openedScroll = false;
        try
        {
            if (plan.RequiresScroll)
            {
                Rect outRectUnscaled = new(
                    plan.ScreenBounds.x / plan.EffectiveScale,
                    plan.ScreenBounds.y / plan.EffectiveScale,
                    plan.ScreenBounds.width / plan.EffectiveScale,
                    plan.ScreenBounds.height / plan.EffectiveScale);
                Widgets.BeginScrollView(outRectUnscaled, ref inst._gizmoScrollPosition, plan.ContentBoundsUnscaled, showScrollbars: true);
                openedScroll = true;
            }

            for (int i = 0; i < visibleRegular.Count; i++)
            {
                Gizmo item = visibleRegular[i];
                PlacedGizmoSlot slot = plan.RegularSlots[i];
                Command? cmd = item as Command;
                KeyBindingDef? savedHotKey = null;
                if (cmd != null && suppressHotkeys)
                {
                    savedHotKey = cmd.hotKey;
                    cmd.hotKey = null;
                }

                GizmoResult result;
                try
                {
                    var parms = new GizmoRenderParms { isFirst = isFirst };
                    result = item.GizmoOnGUI(
                        new Vector2(slot.UnscaledX, slot.UnscaledY),
                        Math.Max(AvatarCornerGizmoLayout.GizmoHeight, slot.UnscaledWidth),
                        parms);
                }
                finally
                {
                    if (cmd != null && suppressHotkeys)
                        cmd.hotKey = savedHotKey;
                }

                GenUI.AbsorbClicksInRect(new Rect(slot.UnscaledX, slot.UnscaledY, slot.UnscaledWidth, slot.UnscaledHeight));
                if (result.State == GizmoState.Interacted ||
                    (result.State == GizmoState.OpenedFloatMenu && !item.RightClickFloatMenuOptions.Any()))
                {
                    interactedGizmo = item;
                    interactEvent = result.InteractEvent;
                }
                else if (result.State == GizmoState.OpenedFloatMenu)
                {
                    floatMenuGizmo = item;
                }
                isFirst = false;
            }

            for (int i = 0; i < shrunkAbilities.Count; i++)
            {
                Command item = shrunkAbilities[i];
                PlacedGizmoSlot slot = plan.ShrunkSlots[i];
                KeyBindingDef? savedHotKey = null;
                if (suppressHotkeys)
                {
                    savedHotKey = item.hotKey;
                    item.hotKey = null;
                }

                GizmoResult result;
                try
                {
                    var parms = new GizmoRenderParms { isFirst = isFirst };
                    result = item.GizmoOnGUIShrunk(
                        new Vector2(slot.UnscaledX, slot.UnscaledY),
                        slot.UnscaledWidth,
                        parms);
                }
                finally
                {
                    if (suppressHotkeys)
                        item.hotKey = savedHotKey;
                }

                GenUI.AbsorbClicksInRect(new Rect(slot.UnscaledX, slot.UnscaledY, slot.UnscaledWidth, slot.UnscaledHeight));
                if (result.State == GizmoState.Interacted ||
                    (result.State == GizmoState.OpenedFloatMenu && !item.RightClickFloatMenuOptions.Any()))
                {
                    interactedGizmo = item;
                    interactEvent = result.InteractEvent;
                }
                else if (result.State == GizmoState.OpenedFloatMenu)
                {
                    floatMenuGizmo = item;
                }
                isFirst = false;
            }
        }
        finally
        {
            if (openedScroll)
                Widgets.EndScrollView();
            GUI.matrix = savedMatrix;
        }

        inst._avatarGizmoBoundsField.SetValue(__instance, plan.ScreenBounds);

        if (interactedGizmo != null)
        {
            interactedGizmo.ProcessInput(interactEvent);
            Event.current?.Use();
        }
        else if (floatMenuGizmo != null)
        {
            List<FloatMenuOption> opts = floatMenuGizmo.RightClickFloatMenuOptions.ToList();
            if (opts.Count > 0)
                Find.WindowStack?.Add(new FloatMenu(opts));
            Event.current?.Use();
        }

        return false;
    }

    internal static bool TryArmTestMoveInput(Vector3 moveInput, long durationMs, out string detail)
    {
        var inst = _activeHarmonyInstance;
        if (inst == null || inst._avatarField == null || inst._avatarMoveInputField == null || inst._updateInputMethod == null)
        {
            detail = "No active DeclarativeStaticPossessionProvider with UpdateInput/moveInput binding.";
            return false;
        }

        if (durationMs <= 0 || moveInput.sqrMagnitude <= 0.0001f)
        {
            _testMoveInputExpiresMs = 0;
            _testMoveInputVector = Vector3.zero;
            detail = "Cleared test moveInput override.";
            return true;
        }

        if (!_testUpdateInputPatched)
        {
            var h = new Harmony("sanguodxj.rimcoop.test.possessioninput");
            h.Patch(
                inst._updateInputMethod,
                postfix: new HarmonyMethod(typeof(DeclarativeStaticPossessionProvider), nameof(TestUpdateInput_Postfix)));
            _testUpdateInputPatched = true;
        }

        _testMoveInputVector = moveInput.sqrMagnitude > 1f ? moveInput.normalized : moveInput;
        _testMoveInputExpiresMs = Environment.TickCount64 + Math.Clamp(durationMs, 16L, 15_000L);
        detail = $"Armed test moveInput=({_testMoveInputVector.x:F2},{_testMoveInputVector.z:F2}) for {durationMs}ms.";
        return true;
    }

    private static void TestUpdateInput_Postfix(object? __instance)
    {
        long exp = _testMoveInputExpiresMs;
        if (exp <= 0)
            return;
        if (Environment.TickCount64 > exp)
        {
            _testMoveInputExpiresMs = 0;
            return;
        }
        var inst = _activeHarmonyInstance;
        if (inst?._avatarMoveInputField != null && __instance != null)
        {
            inst._avatarMoveInputField.SetValue(__instance, _testMoveInputVector);
        }
    }

    internal static bool TryCaptureActiveAvatarDiagnostics(
        out int pawnId,
        out string pawnLabel,
        out IntVec3 cell,
        out Vector3 drawPos,
        out int interactingDoorId,
        out Rect gizmoBounds)
    {
        pawnId = -1;
        pawnLabel = string.Empty;
        cell = IntVec3.Invalid;
        drawPos = Vector3.zero;
        interactingDoorId = -1;
        gizmoBounds = Rect.zero;

        var inst = _activeHarmonyInstance;
        if (inst?._avatarField == null)
            return false;

        object? avatar = inst._avatarField.GetValue(null);
        Pawn? pawn = inst.ReadPawnFromAvatar(avatar);
        if (avatar == null || pawn == null)
            return false;

        pawnId = pawn.thingIDNumber;
        pawnLabel = pawn.LabelShortCap ?? string.Empty;
        cell = pawn.Position;
        drawPos = pawn.Drawer?.tweener?.TweenedPos ?? pawn.DrawPos;
        if (inst._avatarInteractingDoorField?.GetValue(avatar) is Thing doorThing)
            interactingDoorId = doorThing.thingIDNumber;
        if (inst._avatarGizmoBoundsField?.GetValue(avatar) is Rect rect)
            gizmoBounds = rect;
        return true;
    }
}
