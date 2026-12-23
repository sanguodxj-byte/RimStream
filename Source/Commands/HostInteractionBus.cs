using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

// Only registered operations are addressable. No method names, callbacks or object graphs on the wire.
internal readonly record struct InteractionOrder(string Action, int MapId, int OwnerId = 0,
    int SourceId = 0, int MemberId = 0, int Expected = 0, string Key = "", int X = -1, int Z = -1);

internal enum InteractionResult : byte { Rejected, Complete, Unknown }

internal sealed class InteractionLedger(
    Action? flush = null,
    Action<Map, HostMutationChangeSet?, HostMutationCapture>? publisher = null,
    Action<int, Map, IReadOnlyList<EntityIntegrityDiff>>? repairer = null)
{
    private readonly Dictionary<int, long> last = new();
    private readonly HostTransactionCoordinator coordinator = new();
    private readonly HostMutationReceiptCache receipts = new();
    private readonly List<Pending> waiting = new();
    private readonly Action<Map, HostMutationChangeSet?, HostMutationCapture> publish = publisher ?? HostMutationPublisher.Publish;
    private readonly Action<int, Map, IReadOnlyList<EntityIntegrityDiff>> repair = repairer ?? HostMutationPublisher.Repair;
    private sealed record Pending(int Peer, long Request, long Until, Func<bool> Settled, Func<bool, bool> Refresh,
        object? Resource, int? ReleaseTick, Func<bool>? Invalidated, HostTransactionCoordinator.Lease? Lease,
        Func<bool>? Verify = null, Action<InteractionResult>? Completion = null,
        long HostEpoch = 0, Guid PlayerIdentity = default, string Action = "", string Key = "");
    internal int Count => waiting.Count;
    internal int MutationReceiptCount => receipts.Count;
    internal int PendingReceiptCount => receipts.PendingCount;
    internal string LastDenialReason { get; private set; } = string.Empty;

    internal HostMutationQueryResult QueryOperation(long hostEpoch, Guid playerIdentity, string action, string key,
        long now, int rebindReplyPeer = 0)
    {
        if (!receipts.TryQuery(hostEpoch, playerIdentity, action, key, now, out var query))
            return HostMutationQueryResult.NotFound;
        if (query.State == HostMutationQueryState.Pending && rebindReplyPeer > 0)
            RebindPendingReplyPeer(hostEpoch, playerIdentity, action, key, rebindReplyPeer, requestId: null);
        return query;
    }

    private void RebindPendingReplyPeer(long hostEpoch, Guid playerIdentity, string action, string key,
        int newPeer, long? requestId)
    {
        if (hostEpoch <= 0 || playerIdentity == Guid.Empty || newPeer <= 0) return;
        receipts.RebindReplyPeer(hostEpoch, playerIdentity, action, key, newPeer);
        for (int i = 0; i < waiting.Count; i++)
        {
            var item = waiting[i];
            if (item.HostEpoch != hostEpoch || item.PlayerIdentity != playerIdentity ||
                !string.Equals(item.Action, action, StringComparison.Ordinal) ||
                !string.Equals(item.Key, key, StringComparison.Ordinal))
                continue;
            waiting[i] = item with { Peer = newPeer, Request = requestId ?? item.Request };
        }
    }

    // Claim before entering native code. Exceptions after a partial effect must never cause a retry.
    internal bool Claim(int peer, long request)
    {
        if (peer <= 0 || request <= last.GetValueOrDefault(peer) || waiting.Count >= 128) return false;
        last[peer] = request;
        return true;
    }

    internal bool IsBusy(object resource) => waiting.Any(p => ReferenceEquals(p.Resource, resource));

    internal void Watch(int peer, long request, long now, Func<bool> settled, Action refresh,
        object? resource = null, int? releaseTick = null, Func<bool>? invalidated = null,
        HostTransactionCoordinator.Lease? lease = null, Func<bool>? verify = null,
        Action<InteractionResult>? completion = null) =>
        Watch(peer, request, now, settled, complete => { if (complete) refresh(); return true; }, resource, releaseTick, invalidated, lease, verify, completion);

    internal void Watch(int peer, long request, long now, Func<bool> settled, Func<bool, bool> refresh,
        object? resource = null, int? releaseTick = null, Func<bool>? invalidated = null,
        HostTransactionCoordinator.Lease? lease = null, Func<bool>? verify = null,
        Action<InteractionResult>? completion = null,
        long hostEpoch = 0, Guid playerIdentity = default, string action = "", string key = "") =>
        waiting.Add(new(peer, request, now + 60_000, settled, refresh, resource, releaseTick, invalidated, lease, verify, completion,
            hostEpoch, playerIdentity, action, key));

    // Null means the native timer owns the reservation and the eventual receipt.
    internal InteractionResult? Execute(int peer, long id, long now, TransactionResource[]? resources,
        Func<HostInteractionBus.Outcome> run)
    {
        var lease = coordinator.Acquire(resources);
        if (lease == null) return InteractionResult.Rejected;
        try
        {
            var result = run();
            if (!result.Accepted) return result.IsUnknown ? InteractionResult.Unknown : InteractionResult.Rejected;
            if (result.Settled == null)
            {
                result.Refresh?.Invoke();
                return InteractionResult.Complete;
            }
            Watch(peer, id, now, result.Settled, () =>
            {
                result.Refresh?.Invoke();
                flush?.Invoke();
            }, result.Resource, result.ReleaseTick, result.Invalidated, lease);
            lease = null;
            return null;
        }
        finally { lease?.Dispose(); }
    }

    /// <summary>Two independent host resolutions, one atomic lease, then at most one native commit.</summary>
    internal InteractionResult? ExecutePlanned(int peer, long id, long now, Map map, string action,
        string confirmation, bool deduplicate, Func<HostMutationPlan> prepare, int gameTick = 0) =>
        ExecutePlanned(peer, id, now, map, action, confirmation, deduplicate, prepare, gameTick, hostEpoch: 0, playerIdentity: Guid.Empty);

    /// <summary>
    /// Identity-scoped variant: when <paramref name="playerIdentity"/> is non-empty and <paramref name="hostEpoch"/> is positive,
    /// idempotency receipts survive disconnect/reconnect across PeerId changes for the same authenticated room player.
    /// </summary>
    internal InteractionResult? ExecutePlanned(int peer, long id, long now, Map map, string action,
        string confirmation, bool deduplicate, Func<HostMutationPlan> prepare, int gameTick,
        long hostEpoch, Guid playerIdentity)
    {
        LastDenialReason = string.Empty;
        if (deduplicate && string.IsNullOrWhiteSpace(confirmation)) return Reject("confirmation-missing");
        bool useAuthenticatedScope = hostEpoch > 0 && playerIdentity != Guid.Empty;
        if (deduplicate)
        {
            if (useAuthenticatedScope)
            {
                if (receipts.TryGet(hostEpoch, playerIdentity, action, confirmation, now, out var authKnown, out var authReason))
                {
                    if (authKnown == null)
                        RebindPendingReplyPeer(hostEpoch, playerIdentity, action, confirmation, peer, id);
                    else if (authKnown == InteractionResult.Rejected && !string.IsNullOrEmpty(authReason))
                        LastDenialReason = authReason;
                    return authKnown;
                }
            }
            else if (receipts.TryGet(peer, action, confirmation, now, out var known))
            {
                return known;
            }
        }
        var initial = prepare();
        if (initial.StructuralError() is { } initialError) return Reject(initialError);
        var lease = coordinator.Acquire(initial.Resources.ToArray());
        if (lease == null) return Reject("resource-busy");
        bool begun = false, leaseTransferred = false;
        int completionOnce = 0;
        void CompleteReceipt(InteractionResult outcome, long completedAt, string reason = "")
        {
            if (!begun || System.Threading.Interlocked.Exchange(ref completionOnce, 1) != 0) return;
            if (useAuthenticatedScope)
                receipts.Complete(hostEpoch, playerIdentity, action, confirmation, outcome, completedAt, reason);
            else
                receipts.Complete(peer, action, confirmation, outcome, completedAt, reason);
        }
        try
        {
            // A provider may observe a replacement while another provider re-enters this ledger. Nothing is written yet.
            var current = prepare();
            if (current.StructuralError() is { } currentError) return Reject(currentError);
            if (!initial.SameContract(current)) return Reject("plan-changed");
            if (current.ValidateNow() is { Length: > 0 } reason) return Reject(reason);
            var scope = current.Changes?.Invoke();
            var capture = HostMutationCapture.Capture(scope);
            int? releaseTick = current.Settled == null ? null : checked(gameTick + current.MaxGameTicks);
            if (deduplicate)
            {
                bool started = useAuthenticatedScope
                    ? receipts.Begin(hostEpoch, playerIdentity, peer, action, confirmation, now)
                    : receipts.Begin(peer, action, confirmation, now);
                if (!started) return Reject("receipt-cache-full");
            }
            begun = deduplicate;

            HostMutationCommitResult committed;
            try { committed = current.Commit(); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.MutationCommit", ex);
                committed = HostMutationCommitResult.Unknown;
            }

            if (committed.State == HostMutationCommitState.NotCommitted)
            {
                CompleteReceipt(InteractionResult.Rejected, now, "native-not-committed");
                return Reject("native-not-committed");
            }

            if (committed.State == HostMutationCommitState.Committed && current.Settled != null)
            {
                Watch(peer, id, now, current.Settled,
                    admitRepair => Reconcile(peer, map, current, capture, admitRepair),
                    releaseTick: releaseTick, invalidated: current.Invalidated, lease: lease,
                    verify: () => Verify(current),
                    completion: result =>
                    {
                        string completeReason = result == InteractionResult.Unknown ? "reconcile-required" : string.Empty;
                        CompleteReceipt(result, Environment.TickCount64, completeReason);
                    },
                    hostEpoch: useAuthenticatedScope ? hostEpoch : 0,
                    playerIdentity: useAuthenticatedScope ? playerIdentity : Guid.Empty,
                    action: action,
                    key: confirmation);
                leaseTransferred = true;
                return null;
            }

            bool invalidated = current.Invalidated?.Invoke() == true;
            bool verified = committed.State == HostMutationCommitState.Committed && !invalidated && Verify(current);
            var result = verified ? InteractionResult.Complete : InteractionResult.Unknown;
            string resultReason = verified
                ? string.Empty
                : (invalidated ? "invalidated" : (committed.State == HostMutationCommitState.Unknown ? "reconcile-required" : "verify-failed"));
            // Refresh the actual host state even when uncertain, but only admit repair evidence for a verified commit.
            if (!Reconcile(peer, map, current, capture, admitRepair: verified))
            {
                result = InteractionResult.Unknown;
                resultReason = "publish-failed";
            }
            // Cache only the final outcome: a publication failure must never replay as success.
            CompleteReceipt(result, now, resultReason);
            return result;
        }
        catch
        {
            CompleteReceipt(InteractionResult.Unknown, now, "exception-after-begin");
            throw;
        }
        finally { if (!leaseTransferred) lease?.Dispose(); }

        InteractionResult Reject(string reason)
        {
            LastDenialReason = reason;
            return InteractionResult.Rejected;
        }
    }

    private bool Verify(HostMutationPlan plan)
    {
        try { return plan.VerifyResult?.Invoke() != false; }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.MutationVerify", ex);
            return false;
        }
    }

    private bool Reconcile(int peer, Map map, HostMutationPlan plan, HostMutationCapture capture, bool admitRepair)
    {
        bool published = true;
        HostMutationChangeSet? changes = null;
        try
        {
            changes = plan.Changes?.Invoke();
            publish(map, changes, capture);
        }
        catch (Exception ex)
        {
            published = false;
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.MutationRefresh", ex);
        }
        finally
        {
            try { flush?.Invoke(); }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "Interaction.MutationFlush", ex); }
        }
        try
        {
            if (published && admitRepair && changes is { Repairs.Count: > 0 })
                repair(peer, map, changes.Repairs);
        }
        catch (Exception ex)
        {
            published = false;
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.MutationRepair", ex);
        }
        return published;
    }

    internal void Pump(long now, Action<int, long, InteractionResult> reply, int gameTick = 0)
    {
        if (waiting.Count == 0) return;
        foreach (var pending in waiting.ToArray())
        {
            var result = InteractionResult.Unknown;
            try
            {
                bool invalidated = pending.Invalidated?.Invoke() == true;
                if (!invalidated && pending.Settled())
                {
                    if (pending.Verify?.Invoke() != false) result = InteractionResult.Complete;
                }
                else if (!invalidated)
                {
                    // A wall-clock timeout ends the receipt, never an outstanding game timer.
                    if (pending.ReleaseTick is int limit && gameTick < limit)
                    {
                        if (pending.Peer > 0 && now >= pending.Until)
                        {
                            int index = waiting.IndexOf(pending);
                            if (index >= 0) waiting[index] = pending with { Peer = 0 };
                            reply(pending.Peer, pending.Request, InteractionResult.Unknown);
                        }
                        continue;
                    }
                    if (pending.ReleaseTick == null && now < pending.Until) continue;
                }
            }
            catch (Exception ex)
            {
                result = InteractionResult.Unknown;
                SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.Delayed", ex);
            }
            waiting.Remove(pending);
            pending.Lease?.Dispose();
            bool published;
            try
            {
                published = pending.Refresh(result == InteractionResult.Complete);
            }
            catch (Exception ex)
            {
                published = false;
                SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.DelayedRefresh", ex);
            }
            // A publication failure must downgrade both the cached receipt and client reply to Unknown.
            if (!published) result = InteractionResult.Unknown;
            pending.Completion?.Invoke(result);
            if (pending.Peer > 0) reply(pending.Peer, pending.Request, result);
        }
    }

    internal void Disconnect(int peer)
    {
        last.Remove(peer);
        // Legacy peer-only receipts become Unknown so a recycled PeerId cannot inherit them.
        // Authenticated same-room player receipts survive disconnect; only their old ReplyPeer is cleared.
        receipts.Disconnect(peer, Environment.TickCount64);
        // A native timer survives its requester. Keep the reservation and refresh the
        // other mirrors on completion, but never reply to a recycled connection ID.
        // Authenticated waiting entries also retain their single-shot Completion callback
        // so late settlement finalizes the original receipt once without replying to the old PeerId.
        for (int i = waiting.Count - 1; i >= 0; i--)
        {
            var item = waiting[i];
            if (item.Peer != peer) continue;
            if (item.PlayerIdentity != Guid.Empty)
            {
                waiting[i] = item with { Peer = 0 };
                continue;
            }
            item.Completion?.Invoke(InteractionResult.Unknown);
            if (item.Resource == null && item.Lease == null) waiting.RemoveAt(i);
            else waiting[i] = item with { Peer = 0, Completion = null };
        }
    }

    internal void Clear() { last.Clear(); waiting.Clear(); coordinator.Reset(); receipts.Clear(); }
}

internal static class HostInteractionBus
{
    internal sealed record Outcome(bool Accepted, Func<bool>? Settled = null, Action? Refresh = null,
        object? Resource = null, int? ReleaseTick = null, Func<bool>? Invalidated = null, bool IsUnknown = false)
    {
        internal static readonly Outcome Denied = new(false);
        internal static readonly Outcome Done = new(true);
        internal static readonly Outcome Uncertain = new(false, IsUnknown: true);
    }

    private const string RequestChannel = "rimcoop.interaction.v1", ReplyChannel = "rimcoop.interaction.result.v1";
    private const string QueryChannel = "rimcoop.interaction.query.v1", QueryReplyChannel = "rimcoop.interaction.query.result.v1";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Handler(Func<int, Map, InteractionOrder, Outcome>? Run,
        Func<int, Map, InteractionOrder, TransactionResource[]>? Resources, Type? Provider,
        Func<int, Map, InteractionOrder, HostMutationPlan>? Plan = null, bool Deduplicate = false);
    private static readonly Dictionary<string, Handler> Handlers = new(StringComparer.Ordinal);
    internal static IEnumerable<(string Key, Type? Provider)> Registrations =>
        Handlers.Select(item => (item.Key, item.Value.Provider));
    internal static IEnumerable<Type> UnavailableInputs =>
        WindowInputs.Where(x => x.Value == null).Select(x => x.Key)
            .Concat(TargetCommands.Where(x => x.Value == null).Select(x => x.Key));
    private static readonly Dictionary<Type, Func<Window, Dialog_MessageBox, Action?>> Confirmations = new();
    private static readonly Dictionary<Type, Action<Command>?> TargetCommands = new();
    private static readonly Dictionary<Type, Action<Window>?> WindowInputs = new();
    private static readonly HashSet<string> DraftActions = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Func<int, InteractionOrder, Guid>> AssignmentResolvers = new(StringComparer.Ordinal);
    internal const int StandardKeyLimit = 160;
    internal const int DraftKeyLimit = 4096;
    private static int KeyLimit(string action) => DraftActions.Contains(action) ? DraftKeyLimit : StandardKeyLimit;

    internal static void RegisterAssignmentResolver(string action, Func<int, InteractionOrder, Guid> resolver)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentNullException.ThrowIfNull(resolver);
        AssignmentResolvers[action] = resolver;
    }

    // Reserve the entry point even if an optional provider failed to bind. Never
    // fall back to a native client-side mutation on a partially supported version.
    internal static void RegisterTargetCommand(Type type, Action<Command>? start) => TargetCommands[type] = start;
    internal static bool OwnsTargetCommand(Command cmd) => TargetCommands.ContainsKey(cmd.GetType());
    internal static bool HandleTargetCommand(Command cmd)
    {
        if (!TargetCommands.TryGetValue(cmd.GetType(), out var start)) return false;
        try
        {
            if (start != null && !cmd.Disabled && MirrorWorldBootstrap.IsMirrorWorldReady && !CoopPresenceManager.IsLocalSpectator)
                start(cmd);
            else Notify(InteractionResult.Rejected);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.Target", ex);
            Notify(InteractionResult.Rejected);
        }
        return true;
    }

    internal static void RegisterWindowInput(Type window, Action<Window>? handle) => WindowInputs[window] = handle;
    internal static void MarkWindowReplaced(Type window) => WindowInputs.Remove(window);
    internal static void BeforeWindowInput(Window window)
    {
        if (WindowSettlementSession.BeforeInput(window)) return;
        if (!WindowInputs.TryGetValue(window.GetType(), out var handle) ||
            UnityEngine.Event.current is not { } ev || !(ev.isMouse || ev.isKey)) return;
        if (ev.isKey && ev.keyCode == UnityEngine.KeyCode.Escape) return;
        try
        {
            if (handle != null) { handle(window); return; }
        }
        catch (Exception ex)
        {
            WindowInputs[window.GetType()] = null;
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.WindowInput", ex);
        }
        if (ev.type == UnityEngine.EventType.MouseDown) Notify(InteractionResult.Rejected);
        ev.Use();
    }
    private sealed record PendingRequest(InteractionOrder Order, long Until, Action? Success,
        Action<Guid>? Assignment = null, Action<InteractionResult>? Failure = null);
    private static readonly Dictionary<long, PendingRequest> Pending = new();
    private static readonly InteractionLedger Ledger = new(() => MirrorSyncRuntime.HostPublisher.RequestImmediateFlush());
    private static long nextId;
    private static bool wired;

    internal static bool IsBusy(object resource) => Ledger.IsBusy(resource);

    internal static bool TryPayQuoted(int quoted, int current, Func<bool> pay) =>
        quoted > 0 && quoted == current && pay();

    internal static void Register(string key, Func<int, Map, InteractionOrder, Outcome> handle, bool draft = false,
        Func<int, Map, InteractionOrder, TransactionResource[]>? resources = null, Type? provider = null)
    {
        if (Utf8.GetByteCount(key) is < 1 or > 64) throw new ArgumentException(nameof(key));
        Handlers.Add(key, new(handle, resources ?? ((_, map, _) => [new(key, map.uniqueID)]),
            provider ?? handle.Method.DeclaringType));
        if (draft) DraftActions.Add(key);
        EnsureWired();
    }

    internal static void RegisterPlanned(string key, Func<int, Map, InteractionOrder, HostMutationPlan> prepare,
        Type? provider = null, bool deduplicate = true, bool draft = false)
    {
        if (Utf8.GetByteCount(key) is < 1 or > 64) throw new ArgumentException(nameof(key));
        ArgumentNullException.ThrowIfNull(prepare);
        Handlers.Add(key, new(null, null, provider ?? prepare.Method.DeclaringType, prepare, deduplicate));
        if (draft) DraftActions.Add(key);
        EnsureWired();
    }

    private static void EnsureWired()
    {
        if (wired) return;
        wired = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(RequestChannel, Receive);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(QueryChannel, ReceiveQuery);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ReplyChannel, ReceiveReply);
        RimCoopSession.NetworkPumped += Pump;
        RimCoopSession.HostPeerDisconnected += Ledger.Disconnect;
        RimCoopSession.ClientDisconnected += _ => Pending.Clear();
        CommandSessionBridge.SessionReset += Reset;
    }

    internal static void RegisterConfirmation(Type window, Func<Window, Dialog_MessageBox, Action?> bind) =>
        Confirmations[window] = bind;

    internal static void BindConfirmation(Window parent, Dialog_MessageBox box)
    {
        if (Confirmations.Count == 0 || box.buttonAAction == null) return;
        for (Type? type = parent.GetType(); type != null; type = type.BaseType)
        {
            if (!Confirmations.TryGetValue(type, out var bind)) continue;
            try
            {
                if (bind(parent, box) is { } replacement)
                {
                    var game = Current.Game;
                    long epoch = RimCoopSession.HostEpoch;
                    int generation = RimCoopSession.ClientConnection?.ActiveGeneration ?? 0;
                    ReplaceConfirmation(box, () =>
                    {
                        if (!ReferenceEquals(game, Current.Game) || epoch != RimCoopSession.HostEpoch ||
                            generation != RimCoopSession.ClientConnection?.ActiveGeneration ||
                            !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
                            !parent.IsOpen) { Notify(InteractionResult.Rejected); return; }
                        replacement();
                    });
                }
            }
            catch (Exception ex)
            {
                ReplaceConfirmation(box, () => Notify(InteractionResult.Rejected));
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.Bind", ex);
            }
            return;
        }
    }

    internal static void ReplaceConfirmation(Dialog_MessageBox box, Action submit)
    {
        bool sent = false;
        void Once() { if (sent) return; sent = true; submit(); }
        if (box.acceptAction == box.buttonAAction) box.acceptAction = Once;
        box.buttonAAction = Once;
    }

    internal static byte[] Encode(long request, InteractionOrder order)
    {
        if (request <= 0 || order.MapId < 0 || Utf8.GetByteCount(order.Action) is < 1 or > 64 ||
            Utf8.GetByteCount(order.Key) > KeyLimit(order.Action)) throw new InvalidDataException();
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Utf8);
        w.Write(request);
        w.Write(order.Action); w.Write(order.MapId); w.Write(order.OwnerId); w.Write(order.SourceId);
        w.Write(order.MemberId); w.Write(order.Expected); w.Write(order.Key); w.Write(order.X); w.Write(order.Z);
        return stream.ToArray();
    }

    internal static bool TryRead(byte[] data, out long request, out InteractionOrder order)
    {
        request = 0; order = default;
        if (data.Length is < 39 or > 4216) return false;
        try
        {
            using var stream = new MemoryStream(data, false);
            using var r = new BinaryReader(stream, Utf8);
            request = r.ReadInt64();
            order = new(r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(),
                r.ReadInt32(), r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadInt32());
            return request > 0 && order.MapId >= 0 && stream.Position == stream.Length &&
                Utf8.GetByteCount(order.Action) is > 0 and <= 64 && Utf8.GetByteCount(order.Key) <= KeyLimit(order.Action);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException) { return false; }
    }

    internal static bool Submit(InteractionOrder order, Action? success = null, Action<Guid>? assignment = null, Action<InteractionResult>? failure = null)
    {
        if (string.IsNullOrEmpty(order.Action) || order.Key == null ||
            !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
            order.MapId < 0 || Utf8.GetByteCount(order.Key) > KeyLimit(order.Action) ||
            !Handlers.ContainsKey(order.Action) || Pending.Count >= 32 || Pending.Values.Any(p => p.Order == order) ||
            assignment != null && !AssignmentResolvers.ContainsKey(order.Action))
        {
            Notify(InteractionResult.Rejected);
            return false;
        }
        long request = ++nextId;
        if (!CommandSessionBridge.SendCustomModToHost(RequestChannel, Encode(request, order)))
        {
            Notify(InteractionResult.Rejected);
            return false;
        }
        Pending.Add(request, new(order, Environment.TickCount64 + 65_000, success, assignment, failure));
        return true;
    }

    internal static bool TryResolveAuthenticatedIdentity(int peer, out long hostEpoch, out Guid playerIdentity)
    {
        hostEpoch = RimCoopSession.HostEpoch;
        playerIdentity = Guid.Empty;
        if (hostEpoch <= 0 || peer <= 0) return false;
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < peers.Count; i++)
        {
            if (peers[i].PeerId != peer) continue;
            if (peers[i].ResumeKey == Guid.Empty) return false;
            playerIdentity = peers[i].ResumeKey;
            return true;
        }
        return false;
    }

    internal static bool TryQueryForPeer(int peer, string action, string key, out HostMutationQueryResult query,
        long? nowMs = null)
    {
        query = HostMutationQueryResult.NotFound;
        if (!RimCoopSession.IsHost || !MirrorWorldBootstrap.CanControl(peer) ||
            !PeerPermissionManager.Shared.CanControl(peer) ||
            !TryResolveAuthenticatedIdentity(peer, out long hostEpoch, out Guid playerIdentity))
            return false;
        query = Ledger.QueryOperation(hostEpoch, playerIdentity, action, key, nowMs ?? Environment.TickCount64, rebindReplyPeer: peer);
        return true;
    }

    internal static byte[] EncodeQuery(long request, string action, string key)
    {
        if (request <= 0 || Utf8.GetByteCount(action) is < 1 or > 64 || Utf8.GetByteCount(key) is < 1 or > DraftKeyLimit)
            throw new InvalidDataException();
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Utf8);
        w.Write(request);
        w.Write(action);
        w.Write(key);
        return stream.ToArray();
    }

    internal static bool TryReadQuery(byte[] data, out long request, out string action, out string key)
    {
        request = 0;
        action = string.Empty;
        key = string.Empty;
        if (data.Length is < 10 or > 4200) return false;
        try
        {
            using var stream = new MemoryStream(data, false);
            using var r = new BinaryReader(stream, Utf8);
            request = r.ReadInt64();
            action = r.ReadString();
            key = r.ReadString();
            return request > 0 && stream.Position == stream.Length &&
                Utf8.GetByteCount(action) is > 0 and <= 64 &&
                Utf8.GetByteCount(key) is > 0 and <= DraftKeyLimit;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException) { return false; }
    }

    internal static byte[] EncodeQueryReply(long request, HostMutationQueryResult query)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Utf8);
        w.Write(request);
        w.Write((byte)query.State);
        w.Write(query.Reason ?? string.Empty);
        return stream.ToArray();
    }

    internal static bool TryDecodeQueryReply(byte[] data, out long request, out HostMutationQueryState state,
        out InteractionResult? result, out string reason)
    {
        request = 0;
        state = HostMutationQueryState.NotFound;
        result = null;
        reason = string.Empty;
        if (data.Length is < 10 or > 256) return false;
        try
        {
            using var stream = new MemoryStream(data, false);
            using var r = new BinaryReader(stream, Utf8);
            request = r.ReadInt64();
            byte rawState = r.ReadByte();
            reason = r.ReadString();
            if (request <= 0 || rawState > (byte)HostMutationQueryState.Unknown || stream.Position != stream.Length)
                return false;
            state = (HostMutationQueryState)rawState;
            result = state switch
            {
                HostMutationQueryState.Complete => InteractionResult.Complete,
                HostMutationQueryState.Rejected => InteractionResult.Rejected,
                HostMutationQueryState.Unknown => InteractionResult.Unknown,
                _ => null
            };
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException) { return false; }
    }

    private static void ReceiveQuery(int peer, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || packet.HostEpoch != RimCoopSession.HostEpoch ||
            !TryReadQuery(packet.Data, out long id, out string action, out string key)) return;
        if (!TryQueryForPeer(peer, action, key, out var query))
            return;
        CommandSessionBridge.SendCustomModToPeer(peer, RimCoopSession.HostEpoch, QueryReplyChannel, EncodeQueryReply(id, query));
    }

    private static void Receive(int peer, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || packet.HostEpoch != RimCoopSession.HostEpoch ||
            !TryRead(packet.Data, out long id, out var order)) return;
        if (!MirrorWorldBootstrap.CanControl(peer) || !PeerPermissionManager.Shared.CanControl(peer) ||
            !Ledger.Claim(peer, id)) { Reply(peer, id, InteractionResult.Rejected); return; }
        TryResolveAuthenticatedIdentity(peer, out long hostEpoch, out Guid playerIdentity);
        var status = InteractionResult.Rejected;
        try
        {
            if (Handlers.TryGetValue(order.Action, out var handler) &&
                EntityLookup.FindMap(order.MapId) is { Disposed: false } map &&
                Current.ProgramState == ProgramState.Playing && Scribe.mode == LoadSaveMode.Inactive)
            {
                using var context = RemoteActionContext.Enter(map, Array.Empty<object>());
                if (context != null)
                {
                    var result = handler.Plan == null
                        ? Ledger.Execute(peer, id, Environment.TickCount64, handler.Resources!(peer, map, order),
                            () => handler.Run!(peer, map, order))
                        : Ledger.ExecutePlanned(peer, id, Environment.TickCount64, map, order.Action, order.Key,
                            handler.Deduplicate, () => handler.Plan(peer, map, order), Current.Game?.tickManager?.TicksGame ?? 0,
                            hostEpoch, playerIdentity);
                    if (result == null) return;
                    status = result.Value;
                }
            }
        }
        catch (Exception ex)
        {
            status = InteractionResult.Unknown;
            SyncFaultTracker.RecordCritical(SyncFaultCategory.AuthoritativeExecution, "Interaction.Execute", ex);
        }
        Guid? assignment = null;
        if (status == InteractionResult.Complete && AssignmentResolvers.TryGetValue(order.Action, out var resolveAssignment))
        {
            var operationId = resolveAssignment(peer, order);
            if (operationId != Guid.Empty) assignment = operationId;
        }
        Reply(peer, id, status, assignment);
    }

    private static void Reply(int peer, long id, InteractionResult result, Guid? assignment = null)
    {
        int length = assignment is { } ? 25 : 9;
        var bytes = new byte[length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, id);
        bytes[8] = assignment is { } ? (byte)3 : (byte)result;
        if (assignment is { } operationId) operationId.TryWriteBytes(bytes.AsSpan(9, 16));
        CommandSessionBridge.SendCustomModToPeer(peer, RimCoopSession.HostEpoch, ReplyChannel, bytes);
    }

    private static void ReceiveReply(CustomModSyncPayload packet)
    {
        if (packet.HostEpoch != RimCoopSession.HostEpoch) return;
        if (WindowSettlementSession.TryDecodeAssignmentReply(packet.Data, out long assignedRequest, out Guid operationId))
        {
            if (!Pending.Remove(assignedRequest, out var binding)) return;
            if (binding.Assignment == null || !AssignmentResolvers.ContainsKey(binding.Order.Action)) return;
            try { binding.Assignment(operationId); }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Interaction.WindowAssignment", ex); }
            return;
        }
        if (packet.Data.Length != 9 || packet.Data[8] > (byte)InteractionResult.Unknown) return;
        long id = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(packet.Data);
        if (!Pending.Remove(id, out var request)) return;
        var result = (InteractionResult)packet.Data[8];
        if (result != InteractionResult.Complete) { if (request.Failure != null) try { request.Failure(result); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Interaction.FailureUI", ex); } else Notify(result); return; }
        try { request.Success?.Invoke(); }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Interaction.ReceiptUI", ex);
        }
    }

    internal static void Notify(InteractionResult result) =>
        UI.RimCoopStatusHud.NotifyToast((result == InteractionResult.Unknown
            ? "RimCoop_InteractionUnknown" : "RimCoop_InteractionRejected").Translate());

    private static void Pump()
    {
        long now = Environment.TickCount64;
        if (RimCoopSession.IsHost && Scribe.mode == LoadSaveMode.Inactive)
            Ledger.Pump(now, (peer, request, result) => Reply(peer, request, result), Current.Game?.tickManager?.TicksGame ?? 0);
        if (Pending.Count == 0) return;
        foreach (var pair in Pending)
        {
            if (now < pair.Value.Until || !Pending.Remove(pair.Key)) continue;
            if (pair.Value.Failure == null) { Notify(InteractionResult.Unknown); continue; }
            try { pair.Value.Failure(InteractionResult.Unknown); }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Interaction.TimeoutUI", ex); }
        }
    }

    internal static void Reset() { Ledger.Clear(); Pending.Clear(); }
}
