using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;

namespace RimCoop.Commands
{
    internal static class AsyncServiceOwnershipChecks
    {
        internal static void Run(Action<string, Action> test)
        {
            test("ownership classification and invalid paid mutation registration", () =>
            {
                var dispatcher = new AsyncServiceDispatcher();
                int localCalls = 0;
                dispatcher.RegisterLocalService("local.read", request =>
                {
                    localCalls++;
                    return Task.FromResult(ImmutableServiceResult.Success(request.CopyPayload()));
                });
                var offline = dispatcher.BeginOnMainThread("local.read", new byte[] { 4 });
                Equal(AsyncServiceOutcome.Success, offline.Task.Result.Outcome, "local read is not coupled to a session");
                SequenceEqual(new byte[] { 4 }, offline.Task.Result.Data, "local payload");
                Assert(dispatcher.BeginOnMainThread("local.read", new byte[] { 1 }, true).Task.IsFaulted, "local mutation must not execute");
                dispatcher.DisconnectClient();
                Assert(dispatcher.BeginOnMainThread("local.read", new byte[] { 7 }).Task.Result.Outcome == AsyncServiceOutcome.Success, "offline remains usable");
                Assert(localCalls == 2, "local-only query runs without a network session");
                Assert(!dispatcher.RegisterHostService("bad.local", new AsyncServiceRegistration(
                AsyncServiceOwnership.LocalQuery, (_, _) => null!)), "null local service rejected");
                Assert(!dispatcher.RegisterHostService("bad.cost", new AsyncServiceRegistration(
                    AsyncServiceOwnership.HostReadOnly, (_, _) => Task.FromResult(ImmutableServiceResult.Success()), MayIncurCost: true)),
                    "cost cannot masquerade as a background free read");
                Assert(!dispatcher.RegisterHostService("bad.mutation", new AsyncServiceRegistration(
                    AsyncServiceOwnership.HostMutation, (_, _) => Task.FromResult(ImmutableServiceResult.Success()))),
                    "unpermissioned mutation rejected");
            });

            test("two immutable services concurrent duplicate and version isolation", () =>
            {
                var pair = new Pair();
                int reads = 0, writes = 0;
                pair.Host.RegisterHostService("read", new(AsyncServiceOwnership.HostReadOnly, async (request, _) =>
                {
                    Interlocked.Increment(ref reads);
                    byte[] payload = request.CopyPayload();
                    await Task.Yield();
                    return ImmutableServiceResult.Success(payload);
                }, ExecuteOnMainThread: false));
                pair.Host.RegisterHostService("write", new(AsyncServiceOwnership.HostMutation, async (request, _) =>
                {
                    writes++;
                    byte[] payload = request.CopyPayload();
                    await Task.Yield();
                    return ImmutableServiceResult.Success(payload);
                }, 1, true));
                byte[] input = { 1, 2, 3 };
                var first = pair.Client.BeginOnMainThread("read", input, now: 1);
                input[0] = 99;
                var duplicate = pair.Client.BeginOnMainThread("read", new byte[] { 1, 2, 3 }, now: 2);
                Assert(first.RequestNonce == duplicate.RequestNonce && first.RequestId == duplicate.RequestId, "one in-flight nonce per business operation");
                Assert(pair.Requests.Count == 1, "duplicate did not transmit or charge twice");
                Assert(pair.DispatchRequests(2), "main-thread admission");
                Assert(pair.Host.AcceptHostRequestOnMainThread((byte[])pair.Requests[0].Data.Clone(), pair.Caller, 2), "transport replay accepted as replay");
                Assert(pair.Host.Started == 1, "replay did not re-enter service");
                Await(pair, first.Task);
                Equal(AsyncServiceOutcome.Success, first.Task.Result.Outcome, "read succeeded with frozen input");
                SequenceEqual(new byte[] { 1, 2, 3 }, first.Task.Result.Data, "caller payload mutation cannot change transport");
                Equal(AsyncServiceOutcome.Success, duplicate.Task.Result.Outcome, "shared transport result");
                var mutation = pair.Client.BeginOnMainThread("write", new byte[] { 2 }, true, 3);
                Await(pair, mutation.Task);
                Assert(writes == 1 && mutation.Task.Result.Outcome == AsyncServiceOutcome.Success, "explicit host mutation service executes once");
                pair.Session = new AsyncClientSession(1, 1, 2, 101);
                pair.Caller = new AsyncConnectionReceipt(1, Guid.NewGuid(), 4);
                var nextRun = pair.Client.BeginOnMainThread("read", new byte[] { 1, 2, 3 }, now: 4);
                Await(pair, nextRun.Task);
                Assert(reads == 2 && nextRun.Task.Result.Outcome == AsyncServiceOutcome.Success, "connection generation advances dedupe identity");
                pair.Close();
            });

            test("nonce binding rejects forged old session and late responses", () =>
            {
                var pair = new Pair();
                pair.RegisterRead("slow-held");
                var pending = pair.Client.BeginOnMainThread("slow-held", new byte[] { 8 }, now: 10);
                Assert(pair.DispatchRequests(10), "accepted correct receipt");
                Assert(AsyncServiceWire.Try(pair.Requests[0].Data, AsyncServiceWire.Kind.Request, out var request), "request frame");
                var forged = AsyncServiceWire.Encode(request with { Kind = AsyncServiceWire.Kind.Response,
                    RequestNonce = Guid.NewGuid(), Outcome = AsyncServiceOutcome.Success, Body = new byte[] { 66 } });
                Assert(!pair.Client.AcceptResponseOnMainThread(forged) && !pending.Task.IsCompleted, "nonce cannot steal a pending request");
                var oldConnection = AsyncServiceWire.Encode(request with { Kind = AsyncServiceWire.Kind.Response,
                    Session = new AsyncClientSession(1, 1, 2, 100), Outcome = AsyncServiceOutcome.Success, Body = new byte[] { 66 } });
                Assert(!pair.Client.AcceptResponseOnMainThread(oldConnection), "connection generation rechecked at completion");
                var oldEpoch = AsyncServiceWire.Encode(request with { Kind = AsyncServiceWire.Kind.Response, Epoch = 2,
                    Session = pair.Session with { HostEpoch = 2 }, Outcome = AsyncServiceOutcome.Success });
                Assert(!pair.Client.AcceptResponseOnMainThread(oldEpoch), "host epoch rechecked before consuming");
                Assert(pair.Client.AcceptResponseOnMainThread(pair.ValidResponse(request, new byte[] { 17 })), "valid response accepted");
                Equal((byte)17, pending.Task.Result.Data[0], "only correlated response produces value");
                Assert(!pair.Client.AcceptResponseOnMainThread(pair.ValidResponse(request, new byte[] { 88 })), "late duplicate dropped");
                var next = pair.Client.BeginOnMainThread("slow-held", new byte[] { 9 }, now: 11);
                Assert(!pair.Client.AcceptResponseOnMainThread(pair.ValidResponse(request, new byte[] { 55 })), "old nonce cannot complete reused request id");
                Assert(!next.Task.IsCompleted, "second pending request still waits");
                pair.Close();
            });

            test("cancel timeout delayed completion and bounded queue release", () =>
            {
                var pair = new Pair();
                var release = new TaskCompletionSource<ImmutableServiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                pair.Host.RegisterHostService("slow", new(AsyncServiceOwnership.HostReadOnly, (request, _) =>
                {
                    calls++;
                    return release.Task;
                }, ExecuteOnMainThread: false));
                pair.Host.MaxHostPending = 1;
                pair.Client.TimeoutMs = 5;
                pair.Host.TimeoutMs = 100;
                var cancelled = pair.Client.BeginOnMainThread("slow", new byte[] { 1 }, now: 10);
                Assert(pair.DispatchRequests(10), "slow request admitted");
                Assert(pair.DispatchRequests(10), "replay admitted without execution");
                Spin(() => Volatile.Read(ref calls) == 1);
                Assert(calls == 1, "replay did not duplicate execution");
                Assert(pair.Host.AcceptHostRequestOnMainThread(pair.OtherRequest("slow", 88, new byte[] { 2 }), pair.Caller, 10), "queue-full request is handled as an explicit rejection");
                pair.Host.PumpOnMainThread(10);
                Assert(pair.HostSent > 0, "queue full unknown is sent, never a silent method execution");
                Assert(calls == 1 && pair.Host.Started == 1, "queue admission before invocation");
                Assert(pair.Client.CancelOnMainThread(cancelled.RequestId), "cancel existing pending operation");
                Assert(cancelled.Task.IsCanceled, "cancel semantics for caller");
                DispatchCancels(pair);
                release.SetResult(ImmutableServiceResult.Success(new byte[] { 99 }));
                pair.Pump(12); pair.DeliverResponses();
                Assert(pair.Host.Started == 1 && calls == 1, "late result not retried or charged");
                var timeout = pair.Client.BeginOnMainThread("slow", new byte[] { 3 }, now: 20);
                pair.Client.PumpOnMainThread(26);
                UnknownResult(timeout.Task, "bounded client timeout is explicit Unknown, not a false success");
                Assert(!timeout.Task.IsFaulted, "timeout is not an admission exception");
                var next = pair.Client.BeginOnMainThread("slow", new byte[] { 4 }, now: 27);
                Assert(next.RequestId > 0 && next.RequestNonce != Guid.Empty, "cancel and timeout release client queue");
                for (int i = 0; i < 70; i++)
                    pair.Host.AcceptHostRequestOnMainThread(pair.OtherRequest("slow", 1000 + i, new byte[] { 4 }), pair.Caller, 28);
                Assert(pair.Host.Started <= 2 && pair.HostSent <= pair.Host.MaxReplies, "bounded response queue cannot grow without bound");
                pair.Close();
            });

            test("service exception disconnect and epoch produce unknown once", () =>
            {
                var pair = new Pair();
                int failingCalls = 0;
                pair.Host.RegisterHostService("explode", new(AsyncServiceOwnership.HostReadOnly, (_, _) =>
                {
                    failingCalls++;
                    return Task.FromException<ImmutableServiceResult>(new InvalidOperationException("fake service only"));
                }, ExecuteOnMainThread: false));
                var bad = pair.Client.BeginOnMainThread("explode", new byte[] { 2 }, now: 1);
                Await(pair, bad.Task);
                Equal(AsyncServiceOutcome.Unknown, bad.Task.Result.Outcome, "exception is explicit, not a fake successful result");
                Assert(pair.Host.AcceptHostRequestOnMainThread(pair.OtherRequest("explode", 222, new byte[] { 2 }), pair.Caller, 2), "duplicate exception uses bounded history");
                pair.Host.PumpOnMainThread(3);
                Equal(1, failingCalls, "exception does not retry or double charge");
                var stale = pair.Client.BeginOnMainThread("explode", new byte[] { 3 }, now: 4);
                var oldCaller = pair.Caller;
                pair.Session = new AsyncClientSession(2, 1, 2, 100);
                pair.Caller = new AsyncConnectionReceipt(1, Guid.NewGuid(), 5);
                pair.Client.DisconnectClient();
                pair.Host.DisconnectHostPeer(oldCaller);
                pair.Pump(5);
                UnknownResult(stale.Task, "disconnection invalidates the caller's task");
                pair.Host.ResetHost();
                Assert(pair.Host.Started == 0, "reset clears admitted work");
            });

            test("local query and invalid session have no endpoint fallback retry", () =>
            {
                var pair = new Pair();
                pair.RegisterRead("offline-fallback");
                var unsupported = pair.Client.BeginOnMainThread("not.shared", new byte[] { 1 }, now: 1);
                Await(pair, unsupported.Task);
                Equal(AsyncServiceOutcome.Rejected, unsupported.Task.Result.Outcome, "unknown endpoint is rejected once, without a legacy retry");
                pair.Session = default;
                Fault(pair.Client.BeginOnMainThread("offline-fallback", new byte[] { 2 }).Task, "no session");
                pair.Session = new AsyncClientSession(1, 1, 1, 100);
                pair.Client.ClientSend = _ => throw new InvalidOperationException("fake transport failure");
                Fault(pair.Client.BeginOnMainThread("offline-fallback", new byte[] { 3 }).Task, "send failure releases pending state");
                Assert(pair.Host.Started == 0 && pair.Requests.Count == 1, "unknown endpoints never execute, and invalid admissions never reach a host");
                pair.Close();
            });

            test("real reflection relay two services duplicate callback and cancel late", () =>
            {
                using var bridge = new RelayBridge();
                bridge.Register();
                var session = UniversalActionRelay.ScopedAsync.ClientSession();
                Assert(session.IsValid, "authenticated welcome binds the real client session");
                var method = Method(nameof(FakeServices.DelayedSequence));
                var first = RelayCall<int>(method, new object?[] { 9 });
                var duplicate = RelayCall<int>(method, new object?[] { 9 });
                Assert(first != duplicate, "each client caller retains its own task");
                Assert(FakeServices.Calls == 0, "client never runs trusted host service");
                Equal(1, bridge.Packets.Count, "duplicate client caller does not transmit twice");
                bridge.DeliverHostPackets();
                Assert(FakeServices.Calls == 1 && bridge.HostPending == 1, "real registration and main-thread dispatch");
                CompleteOnWorker(41);
                bridge.Spin(() => first.IsCompleted && duplicate.IsCompleted);
                Equal(50, first.Result, "real nonce response then reflection result resolver");
                Equal(50, duplicate.Result, "both waits complete without another service charge");
                Equal(1, FakeServices.Calls, "one fake service execution");
                Equal(0, bridge.ClientPending, "callback queue released");
                bridge.DeliverHostPackets();
                var cancelled = RelayCall<int>(method, new object?[] { 10 });
                int cancelledRequestId = bridge.Packets.Select(packet =>
                    AsyncServiceWire.Try(packet.Data, AsyncServiceWire.Kind.Request, out var frame) ? frame.RequestId : 0).Single(id => id > 0);
                FakeServices.ExpectedHostThread = Environment.CurrentManagedThreadId;
                bridge.DeliverHostPackets();
                Equal(Environment.CurrentManagedThreadId, FakeServices.HostThread, "reflection target is resolved and invoked on main thread");
                Equal(2, FakeServices.Calls, "the distinct request was admitted exactly once before cancellation");
                UniversalActionRelay.CancelScopedAsyncCallForTest(cancelledRequestId);
                Equal(0, UniversalActionRelay.ScopedClientPendingCount, "cancel releases callback");
                bridge.DeliverHostPackets();
                CompleteOnWorker(100);
                bridge.Pump(3);
                Equal(0, cancelled.Result, "late cancellation result cannot become success");
                Equal(2, FakeServices.Calls, "cancel neither undoes the admitted call nor retries the service");
                Equal(0, bridge.HostPending, "host wait queue released after cancellation");
            });

            test("real reflection service exception stale epoch and read versus mutation", () =>
            {
                using var bridge = new RelayBridge();
                bridge.Register();
                var read = Method(nameof(FakeServices.ReadOnlyEcho));
                var result = RelayCall<int>(read, new object?[] { 3 });
                bridge.Spin(() => result.IsCompleted);
                Equal(7, result.Result, "second trusted fake read-only service");
                Equal(typeof(FakeServices).Assembly.GetName().Name!, FakeServices.ReadAssemblies, "the actual trusted service was invoked, not a test-only replacement");
                var transport = UniversalRelayTestTransport.ToHost;
                try
                {
                    UniversalRelayTestTransport.ToHost = (_, _) => false;
                    var sendFailure = RelayCall<int>(read, new object?[] { 20 });
                    Equal(0, sendFailure.Result, "transport admission failure completes the original API with its default");
                    Equal(0, bridge.ClientPending, "transport admission failure leaves no scoped callback");
                }
                finally { UniversalRelayTestTransport.ToHost = transport; }
                var error = RelayCall<int>(Method(nameof(FakeServices.Failure)), Array.Empty<object?>());
                bridge.Spin(() => error.IsCompleted);
                Equal(0, error.Result, "fault is unknown and mapped to existing Task default");
                Equal(1, FakeServices.Failures, "no automatic exception retry");
                var mutation = RelayCall<int>(Method(nameof(FakeServices.AuthorizedFakeMutation)), new object?[] { 1 });
                Assert(!mutation.IsCompleted, "reflection call remains pending until the network pump; it does not spill into single-player host dispatch");
                Equal(0, FakeServices.Mutations, "undelivered mutation was not dispatched locally");
                bridge.Connected();
                var stale = RelayCall<int>(Method(nameof(FakeServices.DelayedSequence)), new object?[] { 60 });
                bridge.DeliverHostPackets();
                RimCoopSession.HostEpoch++;
                UniversalActionRelay.ResetAsyncSessionForTest();
                CompleteOnWorker(99);
                bridge.Pump(3);
                Equal(0, stale.Result, "old generation completion cannot populate new session");
                FakeServerPermission(false);
                var denied = RelayCall<int>(Method(nameof(FakeServices.AuthorizedFakeMutation)), new object?[] { 2 });
                bridge.Pump(2);
                Equal(0, denied.Result, "explicit mutation is host permission checked");
                Equal(0, FakeServices.Mutations, "unauthorized charge-free fake never invoked");
                Assert(UniversalIntentRouter.Shared.HasHost(AsyncServiceWire.RequestChannel) &&
                    UniversalIntentRouter.Shared.HasClient(AsyncServiceWire.ResponseChannel), "real host/client bridge handlers installed");
            });

            test("legacy codec client default and old host permission epoch", () =>
            {
                using var bridge = new RelayBridge();
                bridge.Register();
                var method = Method(nameof(FakeServices.LegacySequence));
                var encoded = UniversalRelayCodec.EncodeAsyncRequest(new AsyncRpcRequestEnvelope(44, -1,
                    new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method), RelayMode.HostOnly,
                        RelayArgValue.NullValue, new[] { RelayArgValue.FromInt32(5) })));
                bridge.DispatchHost(UniversalActionRelay.ChannelAsyncRpcReq, encoded);
                bridge.Pump(1);
                Assert(bridge.SentResponses.Count == 1, "legacy host response emitted");
                Assert(UniversalRelayCodec.TryDecodeAsyncResponse(bridge.SentResponses[0].Data, out var good), "legacy response preserves the old codec");
                bridge.InstallLegacyClientPending(good.RequestId, method, out Task<int> task);
                UniversalActionRelay.HandleAsyncRpcResponseOnClient(new CustomModSyncPayload(RimCoopSession.HostEpoch, 0,
                    UniversalActionRelay.ChannelAsyncRpcResp, UniversalRelayCodec.EncodeAsyncResponse(good)));
                Equal(25, task.Result, "legacy reflection Task<T> result preserved");
                var stale = UniversalRelayCodec.EncodeAsyncRequest(new AsyncRpcRequestEnvelope(45, -1,
                    new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method), RelayMode.HostOnly,
                        RelayArgValue.NullValue, new[] { RelayArgValue.FromInt32(1) })));
                RimCoopSession.HostEpoch++;
                bridge.Connected();
                bridge.DispatchHost(UniversalActionRelay.ChannelAsyncRpcReq, stale, RimCoopSession.HostEpoch - 1);
                Assert(FakeServices.LegacyCalls == 1, "stale legacy epoch rejected before invocation");
                bridge.DispatchHost(UniversalActionRelay.ChannelAsyncRpcReq, encoded);
                bridge.Pump(1);
                Equal(2, bridge.SentResponses.Count, "legacy replay emits a fail-closed response without another execution");
                Equal(1, FakeServices.LegacyCalls, "old charged operation did not repeat");
            });

            test("bounded history preserves old receipt but refuses a recycled peer", () =>
            {
                var pair = new Pair();
                pair.RegisterRead("history");
                var old = pair.Caller;
                var result = pair.Client.BeginOnMainThread("history", new byte[] { 8 }, now: 10);
                Await(pair, result.Task);
                Equal(AsyncServiceOutcome.Success, result.Task.Result.Outcome, "frozen completed result exists");
                Equal(1, pair.Host.HistoryCount, "one bounded result history entry");
                byte[] oldReplay = pair.OtherRequest("history", 321, new byte[] { 8 });
                pair.Session = new(1, 1, 2, 200);
                pair.Caller = new(1, Guid.NewGuid(), 30);
                Assert(!pair.Host.AcceptHostRequestOnMainThread(oldReplay, old, 11), "stale authenticated receipt cannot claim cached result");
                Equal(1, pair.Host.HistoryCount, "rejected old peer does not erase retained history");
                pair.Host.DisconnectHostPeer(pair.Caller);
                Equal(1, pair.Host.HistoryCount, "disconnect of recycled peer id preserves other receipt history");
                pair.Session = new(1, 1, 1, 100);
                pair.Caller = old;
                Assert(pair.Host.AcceptHostRequestOnMainThread(oldReplay, old, 12), "cached result binds original receipt and business payload");
                Equal(1, pair.Host.HistoryCount, "history retained after replay dedupe");
                pair.Host.PumpOnMainThread(13);
                Assert(pair.Host.Started == 1, "cached replay did not invoke or charge service twice");
                var outstanding = pair.Client.BeginOnMainThread("history", new byte[] { 9 }, now: 20);
                pair.Client.CancelOnMainThread(outstanding.RequestId);
                pair.Close();
            });
            test("single-player bypass and payload corruption stay local", () =>
            {
                using var bridge = new RelayBridge();
                bridge.Register();
                FakeServerPermission(true);
                RimCoopSession.IsClientAuthenticated = false;
                MirrorWorldBootstrap.IsCurrentGameMirror = false;
                MethodInfo read = Method(nameof(FakeServices.ReadOnlyEcho));
                object?[] args = { 11 };
                object? original = read.Invoke(null, args);
                int previous = FakeServices.Reads;
                bool prefix = Prefix(read, args, out Task<int> relayed, (Task<int>)original!);
                Assert(prefix && ReferenceEquals(original, relayed), $"single-player original service remains the caller (prefix={prefix}, mirror={MirrorWorldBootstrap.IsCurrentGameMirror}, ready={MirrorWorldBootstrap.IsMirrorWorldReady}, authenticated={RimCoopSession.IsClientAuthenticated}, remote={MirrorSyncRuntime.IsApplyingRemote}, original={ReferenceEquals(original, relayed)})");
                read.Invoke(null, args);
                Equal(previous + 1, FakeServices.Reads, "single-player service was not charged during reflection relay test");
                UniversalRelayTestTransport.SendToHost("corrupt", new byte[] { 1, 2, 3 });
                Fault(new AsyncServiceDispatcher().BeginOnMainThread("unknown", Array.Empty<byte>()).Task, "offline unknown service semantics");
            });
        }

        private static void Assert(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        private static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{message}: expected {expected}, actual {actual}");
        }
        private static void SequenceEqual(byte[] expected, byte[] actual, string message) => Assert(expected.AsSpan().SequenceEqual(actual), message);
        private static void Fault(Task<ImmutableServiceResult> task, string message) =>
            Assert(task.IsFaulted && task.Exception?.InnerException is AsyncServiceUnknownException, message);
        private static void UnknownResult(Task<ImmutableServiceResult> task, string message)
        {
            Spin(() => task.IsCompleted);
            Equal(AsyncServiceOutcome.Unknown, task.Result.Outcome, message);
        }
        private static void Spin(Func<bool> predicate)
        {
            if (!System.Threading.SpinWait.SpinUntil(predicate, 3000)) throw new TimeoutException("asynchronous fake service did not complete");
        }
        private static void Await(Pair pair, Task<ImmutableServiceResult> task)
        {
            Spin(() =>
            {
                pair.DispatchRequests();
                pair.Pump(pair.HostNow);
                pair.DeliverResponses();
                return task.IsCompleted;
            });
        }
        private static void CompleteOnWorker(int value) =>
            ThreadPool.QueueUserWorkItem(_ => FakeServices.Complete(value));
        private static MethodInfo Method(string name) => typeof(FakeServices).GetMethod(name, BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(name);
        private static string AssemblyId<T>() => typeof(T).Assembly.GetName().Name!;
        private static bool Prefix<T>(MethodInfo method, object?[] args, out Task<T> result, Task<T>? original = null)
        {
            MethodInfo prefix = typeof(UniversalActionRelay).GetMethod("AsyncHostService_Prefix", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new MissingMethodException("AsyncHostService_Prefix");
            object?[] parameters = { method, null, args, original };
            bool previousHost = RimCoopSession.IsHost;
            RimCoopSession.IsHost = false; // The isolated loopback invokes the client and host prefixes separately.
            bool allowOriginal;
            try { allowOriginal = (bool)prefix.Invoke(null, parameters)!; }
            finally { RimCoopSession.IsHost = previousHost; }
            result = parameters[3] as Task<T> ?? Task.FromResult(default(T)!);
            return allowOriginal;
        }
        private static Task<T> RelayCall<T>(MethodInfo method, object?[] args)
        {
            Assert(!Prefix(method, args, out Task<T> result), "authenticated relay must skip original method");
            return result;
        }
        private static void FakeServerPermission(bool allowed)
        {
            RimCoop.Core.PeerPermissionManager.Shared.SetPermissions(7, allowed ? PeerPermissions.Default : PeerPermissions.Spectator);
            MirrorWorldBootstrap.ControlAllowed = peer => PeerPermissionManager.Shared.CanControl(peer) && RimCoopSession.Peers.Any(p => p.PeerId == peer);
            MirrorWorldBootstrap.PublishAllowed = peer => PeerPermissionManager.Shared.CanChat(peer) && RimCoopSession.Peers.Any(p => p.PeerId == peer);
        }
        private static void DispatchCancels(Pair pair)
        {
            byte[]? cancel;
            while ((cancel = pair.DequeueCancel()) != null) pair.Host.CancelHostRequestOnMainThread(cancel, pair.Caller);
        }

        private sealed class Pair
        {
            internal AsyncServiceDispatcher Client = new();
            internal AsyncServiceDispatcher Host = new();
            internal AsyncClientSession Session = new(1, 1, 1, 100);
            internal AsyncConnectionReceipt Caller = new(1, Guid.NewGuid(), 1);
            internal List<(byte[] Data, long Now)> Requests = new();
            internal Queue<byte[]> ResponseQueue = new();
            internal Queue<byte[]> Cancels = new();
            internal int HostReceives;
            internal int HostSent;
            internal byte Permissions = byte.MaxValue;
            internal Pair()
            {
                Client.ClientSession = () => Session;
                Client.ClientSend = data => { Requests.Add(((byte[])data.Clone(), HostNow)); return true; };
                Client.ClientCancel = data => { Cancels.Enqueue((byte[])data.Clone()); return true; };
                Host.HostEpoch = () => Session.HostEpoch;
                Host.CurrentPeer = caller => caller == Caller;
                Host.Authorize = (caller, registration) => caller == Caller &&
                    (Permissions & registration.RequiredPermissionMask) == registration.RequiredPermissionMask;
                Host.HostSend = (_, _, data) => { HostSent++; ResponseQueue.Enqueue((byte[])data.Clone()); };
            }
            internal long HostNow { get; set; } = 1;
            internal bool DispatchRequests(long now = 1)
            {
                bool any = false;
                HostNow = now;
                while (Requests.Count > HostReceives)
                {
                    any |= Host.AcceptHostRequestOnMainThread(Requests[HostReceives].Data, Caller, now);
                    HostReceives++;
                }
                // Replaying a captured datagram is indistinguishable from receiving it again on a lossy link.
                if (!any && HostReceives > 0)
                    any = Host.AcceptHostRequestOnMainThread(Requests[HostReceives - 1].Data, Caller, now);
                return any;
            }
            internal void Pump(long now)
            {
                HostNow = now;
                Host.PumpOnMainThread(now);
                Client.PumpOnMainThread(now);
            }
            internal void DeliverResponses()
            {
                while (ResponseQueue.TryDequeue(out var response)) Client.AcceptResponseOnMainThread(response);
            }
            internal byte[] OtherRequest(string service, int id, byte[] body) => AsyncServiceWire.Encode(new AsyncServiceWire.Frame(
                AsyncServiceWire.Kind.Request, service, Session.HostEpoch, Session, id, Guid.NewGuid(), 0, AsyncServiceOutcome.Unknown, body));
            internal byte[] ValidResponse(AsyncServiceWire.Frame request, byte[] body) => AsyncServiceWire.Encode(request with {
                Kind = AsyncServiceWire.Kind.Response, Outcome = AsyncServiceOutcome.Success, Body = body });
            internal void RegisterRead(string service) => Host.RegisterHostService(service, new(AsyncServiceOwnership.HostReadOnly,
                (request, _) => Task.FromResult(ImmutableServiceResult.Success(request.CopyPayload()))));
            internal byte[]? DequeueCancel() => Cancels.TryDequeue(out var data) ? data : null;
            internal void Close() { Client.DisconnectClient(); Host.DisconnectHostPeer(Caller); Host.ResetHost(); }
        }

        private sealed class RelayBridge : IDisposable
        {
            internal readonly Queue<(string Channel, byte[] Data)> Packets = new();
            internal readonly Queue<(int Peer, string Channel, byte[] Data)> Responses = new();
            internal readonly List<(int Peer, string Channel, byte[] Data)> SentResponses = new();
            private static bool registered;
            internal int HostPending => UniversalActionRelay.ScopedHostPendingCount;
            internal int ClientPending => UniversalActionRelay.ScopedClientPendingCount;
            internal RelayBridge()
            {
                Reset();
                Register();
                // Initialization precedes this authenticated handshake. Do not fabricate
                // identity when a registration happens only after an earlier welcome.
                Connected();
            }
            private void Reset()
            {
                UniversalActionRelay.ScopedAsyncSessionForTest = null;
                UniversalActionRelay.ScopedReceiptForTest = null;
                UniversalActionRelay.ScopedClientSendForTest = null;
                UniversalActionRelay.ScopedClientCancelForTest = null;
                UniversalActionRelay.ScopedHostSendForTest = null;
                RimCoopSession.IsClientAuthenticated = true;
                RimCoopSession.HostEpoch++;
                MirrorWorldBootstrap.IsCurrentGameMirror = true;
                MirrorWorldBootstrap.IsMirrorWorldReady = true;
                MirrorWorldBootstrap.ControlAllowed = peer => PeerPermissionManager.Shared.CanControl(peer);
                MirrorWorldBootstrap.PublishAllowed = peer => PeerPermissionManager.Shared.CanChat(peer);
                FakeServerPermission(true);
                FakeServices.Reset();
                Connected();
                RimCoopSession.Disconnect();
                Packets.Clear(); Responses.Clear(); SentResponses.Clear();
                Connected();
                UniversalRelayTestTransport.ToHost = (channel, data) => { Packets.Enqueue((channel, (byte[])data.Clone())); return true; };
                UniversalRelayTestTransport.ToClient = (peer, epoch, channel, data) =>
                {
                    byte[] copy=(byte[])data.Clone();
                    SentResponses.Add((peer,channel,copy));
                    Responses.Enqueue((peer,channel,copy));
                };
            }
            internal void Register()
            {
                if (registered) return;
                string[] names = { nameof(FakeServices.DelayedSequence), nameof(FakeServices.ReadOnlyEcho),
                    nameof(FakeServices.Failure), nameof(FakeServices.AuthorizedFakeMutation), nameof(FakeServices.LegacySequence) };
                foreach (string name in names)
                {
                    MethodInfo method = Method(name);
                    // The wrapper defaults to mutation; exercises that expect otherwise must opt its fake service into read-only.
                    bool expected = name != nameof(FakeServices.ReadOnlyEcho);
                    Assert(UniversalActionRelay.RegisterScopedReflectionService(typeof(FakeServices), name, expected), "register production fake service");
                }
                registered = true;
            }
            internal void Connected()
            {
                var nonce = Guid.NewGuid();
                RimCoopSession.IsHost = true;
                RimCoopSession.IsClientAuthenticated = true;
                RimCoopSession.ClientConnection = new ClientConnection { ActiveGeneration = Random.Shared.Next(1, 1000000) };
                RimCoopSession.Peers.Clear();
                RimCoopSession.Peers.Add(new AuthenticatedPeer { PeerId = 7, ClientNonce = nonce, AuthenticatedAtMs = 1 });
                RatchetUntilConnected(nonce);
            }
            private static void RatchetUntilConnected(Guid nonce)
            {
                RimCoopSession.Authenticate(new WelcomePayload(1, RimCoopSession.ServerId, RimCoopSession.HostEpoch, 7, "test", 1, nonce));
            }
            private async Task RatchetUntilConnectedAsync(Guid nonce)
            {
                // Explicit no-await test helper is intentionally forbidden: authentication is an immediate main-thread event.
                await Task.CompletedTask;
                RatchetUntilConnected(nonce);
            }
            internal void DeliverHostPackets()
            {
                while (Packets.TryDequeue(out var packet))
                {
                    if (packet.Channel == AsyncServiceWire.RequestChannel || packet.Channel == AsyncServiceWire.CancelChannel)
                        UniversalIntentRouter.Shared.DispatchHost(7, new CustomModSyncPayload(RimCoopSession.HostEpoch, 0, packet.Channel, packet.Data));
                }
            }
            internal void DispatchHost(string channel, byte[] data, long? epoch = null) =>
                UniversalIntentRouter.Shared.DispatchHost(7, new CustomModSyncPayload(epoch ?? RimCoopSession.HostEpoch, 0, channel, data));
            internal void Pump(int times)
            {
                for (int i = 0; i < times; i++)
                {
                    DeliverHostPackets();
                    UniversalActionRelay.PumpAsyncExchange();
                    while (Responses.TryDequeue(out var response)) UniversalIntentRouter.Shared.DispatchClient(
                        new CustomModSyncPayload(RimCoopSession.HostEpoch, 0, response.Channel, response.Data));
                }
            }
            internal void Spin(Func<bool> condition)
            {
                try { global::RimCoop.Commands.AsyncServiceOwnershipChecks.Spin(() => { Pump(1); return condition(); }); }
                catch (TimeoutException ex)
                {
                    throw new TimeoutException($"relay pump: packets={Packets.Count}, responses={Responses.Count}, client={ClientPending}, host={HostPending}, " +
                        $"calls={FakeServices.Calls}, reads={FakeServices.Reads}, failures={FakeServices.Failures}, mutations={FakeServices.Mutations}, " +
                        $"session={UniversalActionRelay.ScopedAsync.ClientSession()}", ex);
                }
            }
            internal void InstallLegacyClientPending(int requestId, MethodInfo method, out Task<int> task)
            {
                task = UniversalActionRelay.InstallLegacyClientPendingForTest(requestId, method, RimCoopSession.HostEpoch);
            }
            public void Dispose()
            {
                FakeServices.Complete(0);
                RimCoopSession.Disconnect();
                UniversalRelayTestTransport.ToHost = null;
                UniversalRelayTestTransport.ToClient = null;
                FakeServerPermission(true);
            }
        }

        internal static class FakeServices
        {
            private static TaskCompletionSource<int> pending = NewSource();
            internal static int Calls, Failures, Reads, Mutations, LegacyCalls, HostThread, ExpectedHostThread;
            internal static string ReadAssemblies = "";
            private static TaskCompletionSource<int> NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal static void Reset()
            {
                if (!pending.Task.IsCompleted) pending.TrySetCanceled();
                pending = NewSource();
                Calls = Failures = Reads = Mutations = LegacyCalls = 0;
                HostThread = ExpectedHostThread = 0; ReadAssemblies = "";
            }
            internal static void Complete(int value) => pending.TrySetResult(value);
            public static Task<int> DelayedSequence(int value) { Calls++; HostThread = Environment.CurrentManagedThreadId; return pending.Task.ContinueWith(t => t.Result + value); }
            public static Task<int> ReadOnlyEcho(int value) { Reads++; ReadAssemblies = typeof(FakeServices).Assembly.GetName().Name!; return Task.FromResult(value + 4); }
            public static Task<int> Failure() { Failures++; return Task.FromException<int>(new InvalidOperationException("fake only")); }
            public static Task<int> AuthorizedFakeMutation(int value) { Mutations++; return Task.FromResult(value); }
            public static Task<int> LegacySequence(int value) { LegacyCalls++; return Task.FromResult(value * value); }
        }
    }
}
