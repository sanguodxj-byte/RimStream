using System.Security.Cryptography;
using System.Text;

namespace RimCoop.Commands;

/// <summary>Legacy request tracking. Responses are always drained on the network pump thread.</summary>
internal sealed class HostServiceExchange<T>(int maxRequests, long timeoutMs, Action<T> cancel,
    int maxReplies = 256) where T : class
{
    private readonly record struct Request(T Value, long Epoch, long Started);
    private readonly record struct Reply(int PeerId, long Epoch, byte[] Data);
    private readonly object gate = new();
    private readonly Dictionary<int, Request> pending = new();
    private readonly Queue<Reply> replies = new();
    private int sequence;

    internal int Begin(T value, long epoch, long now)
    {
        if (value == null || epoch <= 0) return 0;
        Expire(epoch, now);
        lock (gate)
        {
            if (pending.Count >= Math.Clamp(maxRequests, 1, 1024)) return 0;
            do { sequence = sequence == int.MaxValue ? 1 : sequence + 1; }
            while (pending.ContainsKey(sequence));
            pending.Add(sequence, new(value, epoch, now));
            return sequence;
        }
    }

    internal bool TryAdd(int id,T value,long epoch,long now)
    {
        if (value == null || epoch <= 0) return false;
        lock (gate)
        {
            if (pending.ContainsKey(id)) return false;
            pending.Add(id,new(value,epoch,now));
            return true;
        }
    }
    internal T? Take(int id, long epoch, long now)
    {
        Request request;
        lock (gate)
        {
            if (!pending.TryGetValue(id, out request) || request.Value == null || request.Epoch != epoch) return null;
            pending.Remove(id);
        }
        if (now - request.Started < Math.Max(1, timeoutMs)) return request.Value;
        cancel(request.Value);
        return null;
    }

    internal void Expire(long epoch, long now)
    {
        List<T>? cancelled = null;
        lock (gate)
        {
            foreach (var (id, request) in pending.ToArray())
            {
                if (epoch == request.Epoch && now - request.Started < Math.Max(1, timeoutMs)) continue;
                pending.Remove(id);
                (cancelled ??= new()).Add(request.Value);
            }
        }
        if (cancelled != null)
            foreach (T value in cancelled) cancel(value);
    }

    internal bool Enqueue(int peerId, long epoch, byte[] data)
    {
        if (peerId <= 0 || epoch <= 0 || data == null || data.Length > UniversalIntentProtocol.MaxCustomPayloadBytes) return false;
        lock (gate)
        {
            if (replies.Count >= Math.Clamp(maxReplies, 1, 4096)) return false;
            replies.Enqueue(new(peerId, epoch, (byte[])data.Clone()));
            return true;
        }
    }

    internal void Drain(long hostEpoch, Action<int, long, byte[]> send)
    {
        for (int i = 0; i < Math.Clamp(maxReplies, 1, 4096); i++)
        {
            Reply reply;
            lock (gate)
                if (!replies.TryDequeue(out reply)) return;
            if (reply.Epoch == hostEpoch) send(reply.PeerId, reply.Epoch, reply.Data);
        }
    }

    internal void Reset()
    {
        lock (gate) replies.Clear();
        Expire(0, 0);
    }
}

public enum AsyncServiceOwnership : byte { HostReadOnly, LocalQuery, HostMutation }
public enum AsyncServiceOutcome : byte { Success = 1, Rejected = 2, Unknown = 3 }
public sealed class AsyncServiceUnknownException() : InvalidOperationException("Outcome is unknown; no retry was sent.");
public readonly record struct AsyncConnectionReceipt(int PeerId, Guid ClientNonce, long AuthenticatedAtMs)
{
    public bool IsValid => PeerId > 0 && ClientNonce != Guid.Empty && AuthenticatedAtMs >= 0;
}
public readonly record struct AsyncClientSession(long HostEpoch, int PeerId, int ConnectionGeneration, long RunId)
{
    public bool IsValid => HostEpoch > 0 && PeerId > 0 && ConnectionGeneration > 0 && RunId != 0;
}

/// <summary>Immutable worker input. Secrets and live World/Map objects never enter this value.</summary>
public sealed class ImmutableServiceRequest
{
    private readonly string payload;
    internal ImmutableServiceRequest(string service, AsyncConnectionReceipt caller, AsyncClientSession session,
        int id, bool mutating, byte[] data, Guid nonce)
    {
        ServiceId = service;
        Caller = caller;
        Session = session;
        RequestId = id;
        Mutating = mutating;
        RequestNonce = nonce;
        payload = Convert.ToBase64String(data);
    }
    public string ServiceId { get; }
    public AsyncConnectionReceipt Caller { get; }
    public AsyncClientSession Session { get; }
    public int RequestId { get; }
    public Guid RequestNonce { get; }
    public bool Mutating { get; }
    public byte[] CopyPayload() => Convert.FromBase64String(payload);
}

public readonly record struct AsyncServiceResult
{
    private readonly byte[]? data;
    internal AsyncServiceResult(AsyncServiceOutcome outcome, byte[]? data) { Outcome = outcome; this.data = data; }
    public AsyncServiceOutcome Outcome { get; }
    public byte[] Data => data ?? Array.Empty<byte>();
}

public readonly record struct ImmutableServiceResult(AsyncServiceOutcome Outcome, byte[] Data)
{
    internal ImmutableServiceResult Freeze() => new(Outcome, (byte[])(Data ?? Array.Empty<byte>()).Clone());
    public static ImmutableServiceResult Success(byte[]? data = null) => new(AsyncServiceOutcome.Success, data ?? Array.Empty<byte>());
    public static ImmutableServiceResult Reject(byte[]? data = null) => new(AsyncServiceOutcome.Rejected, data ?? Array.Empty<byte>());
    public static ImmutableServiceResult Unknown() => new(AsyncServiceOutcome.Unknown, Array.Empty<byte>());
}

public sealed record AsyncServiceRegistration(
    AsyncServiceOwnership Ownership,
    Func<ImmutableServiceRequest, CancellationToken, Task<ImmutableServiceResult>> Execute,
    byte RequiredPermissionMask = 0, bool Mutating = false, bool MayIncurCost = false,
    bool ExecuteOnMainThread = true)
{
    // Internal relay adapter, not a public service/permission API. The trusted raw Task
    // is completed only after the relay's main-thread permission/target recheck.
    internal Func<ImmutableServiceRequest, CancellationToken, (bool Accepted, Task<ImmutableServiceResult>? Result)>? MainThreadDispatch { get; init; }
    // Optional immutable envelope correlation across concurrent deduplicated callers.
    internal Func<byte[], int, byte[]>? ResultForRequest { get; init; }

    public bool IsValid => Enum.IsDefined(Ownership) && Execute != null &&
        (Ownership != AsyncServiceOwnership.HostMutation || (Mutating && RequiredPermissionMask != 0)) &&
        (Ownership == AsyncServiceOwnership.HostMutation || !Mutating) &&
        (Ownership != AsyncServiceOwnership.LocalQuery || !MayIncurCost) &&
        (!MayIncurCost || RequiredPermissionMask != 0) &&
        (MainThreadDispatch == null || ExecuteOnMainThread);
}
public sealed record AsyncServiceCall(Task<ImmutableServiceResult> Task, int RequestId, Guid RequestNonce, string BusinessKey);

/// <summary>Private versioned envelope; the legacy AsyncRpc wire remains unchanged.</summary>
public static class AsyncServiceWire
{
    public const string RequestChannel = "rc-scoped-async";
    private const string ResponseChannelName = "rc-scoped-async-response";
    private const string CancelChannelName = "rc-scoped-async-cancel";
    public static string ResponseChannel => ResponseChannelName;
    public static string CancelChannel => CancelChannelName;
    internal enum Kind : byte { Request = 1, Response = 2, Cancel = 3 }
    internal readonly record struct Frame(Kind Kind, string Service, long Epoch, AsyncClientSession Session,
        int RequestId, Guid RequestNonce, byte Mutating, AsyncServiceOutcome Outcome, byte[] Body);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] Encode(in Frame frame)
    {
        if (!Enum.IsDefined(frame.Kind) || !ValidServiceId(frame.Service) || !Enum.IsDefined(frame.Outcome) ||
            frame.Body == null) throw new InvalidDataException();
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory, Encoding.UTF8, true);
        writer.Write((byte)1);
        writer.Write((byte)frame.Kind);
        Text(writer, frame.Service);
        writer.Write(frame.Epoch);
        writer.Write(frame.Session.PeerId);
        writer.Write(frame.Session.ConnectionGeneration);
        writer.Write(frame.Session.RunId);
        writer.Write(frame.RequestId);
        writer.Write(frame.RequestNonce.ToByteArray());
        writer.Write(frame.Mutating);
        writer.Write((byte)frame.Outcome);
        writer.Write(frame.Body.Length);
        writer.Write(frame.Body);
        writer.Flush();
        if (!frame.Session.IsValid || frame.Epoch != frame.Session.HostEpoch || frame.RequestId <= 0 ||
            frame.RequestNonce == Guid.Empty || frame.Mutating > 1 || memory.Length > UniversalIntentProtocol.MaxCustomPayloadBytes)
            throw new InvalidDataException();
        return memory.ToArray();
    }

    internal static bool Try(ReadOnlySpan<byte> bytes, Kind kind, out Frame frame)
    {
        frame = default;
        if (bytes.Length < 50 || bytes.Length > UniversalIntentProtocol.MaxCustomPayloadBytes) return false;
        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            if (reader.ReadByte() != 1 || reader.ReadByte() != (byte)kind) return false;
            int length = reader.ReadUInt16();
            if (length == 0 || length > 256 || stream.Position + length > stream.Length) return false;
            string service = StrictUtf8.GetString(reader.ReadBytes(length));
            if (!ValidServiceId(service)) return false;
            long epoch = reader.ReadInt64();
            var session = new AsyncClientSession(epoch, reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt64());
            int id = reader.ReadInt32();
            var nonce = new Guid(reader.ReadBytes(16));
            byte mutating = reader.ReadByte();
            byte outcome = reader.ReadByte();
            int size = reader.ReadInt32();
            if (!session.IsValid || id <= 0 || nonce == Guid.Empty || mutating > 1 ||
                !Enum.IsDefined((AsyncServiceOutcome)outcome) || size < 0 || size > stream.Length - stream.Position)
                return false;
            byte[] body = reader.ReadBytes(size);
            if (body.Length != size || stream.Position != stream.Length) return false;
            frame = new(kind, service, epoch, session, id, nonce, mutating, (AsyncServiceOutcome)outcome, body);
            return true;
        }
        catch { return false; }
    }

    private static void Text(BinaryWriter writer, string value)
    {
        byte[] data = Encoding.UTF8.GetBytes(value);
        if (data.Length == 0 || data.Length > 256) throw new InvalidDataException();
        writer.Write((ushort)data.Length);
        writer.Write(data);
    }
    private static bool ValidServiceId(string? service) => !string.IsNullOrWhiteSpace(service) &&
        service.Length <= 256 && service.All(c => !char.IsControl(c));
}

/// <summary>
/// Main-thread admission and delivery. A business execution is shared, but every client
/// caller owns its own task and cancellation. Worker continuations only freeze bytes.
/// </summary>
public sealed class AsyncServiceDispatcher
{
    private sealed record Policy(AsyncServiceRegistration Registration)
    {
        internal bool Mutation => Registration.Ownership == AsyncServiceOwnership.HostMutation;
    }
    private readonly record struct HostKey(int PeerId, long Epoch, int Generation, long RunId, int RequestId, Guid Nonce);
    private readonly record struct BusinessKey(int PeerId, long Epoch, int Generation, long RunId, string Business);
    private readonly record struct QueuedReply(AsyncConnectionReceipt Caller, long Epoch, byte[] Data);

    private sealed class HostExecution
    {
        internal required HostKey Key;
        internal required ImmutableServiceRequest Input;
        internal required Policy Policy;
        internal required BusinessKey Business;
        internal required long Created;
        internal readonly CancellationTokenSource Cancel = new();
        internal readonly TaskCompletionSource<ImmutableServiceResult> Completion = NewCompletion<ImmutableServiceResult>();
        internal readonly HashSet<HostKey> Subscribers = new();
        internal bool Expired;
    }
    private sealed class HostCall
    {
        internal required ImmutableServiceRequest Input;
        internal required AsyncServiceWire.Frame Envelope;
        internal required HostExecution Execution;
        internal byte[]? Result;
        internal ImmutableServiceResult ResultValue;
    }
    private sealed record HostHistory(HostKey Key, AsyncConnectionReceipt Caller, byte[] Data, BusinessKey Business, ImmutableServiceResult Result, long Created);
    private sealed class ClientCall
    {
        internal required int Id;
        internal required Guid Nonce;
        internal required string Service;
        internal required bool Mutating;
        internal required AsyncClientSession Session;
        internal required long Created;
        internal required string Business;
        internal readonly TaskCompletionSource<ImmutableServiceResult> Completion = NewCompletion<ImmutableServiceResult>();
        internal readonly List<TaskCompletionSource<ImmutableServiceResult>> Waiters = new();
    }

    private readonly Dictionary<string, Policy> hostServices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<ImmutableServiceRequest, Task<ImmutableServiceResult>>> localServices = new(StringComparer.Ordinal);
    private readonly Dictionary<HostKey, HostCall> hostPending = new();
    private readonly Dictionary<BusinessKey, HostExecution> hostBusiness = new();
    private readonly Dictionary<HostKey, HostExecution> hostExecutions = new();
    private readonly Dictionary<HostKey, HostHistory> hostHistory = new();
    private readonly Dictionary<BusinessKey, HostHistory> hostHistoryBusiness = new();
    private readonly Queue<HostKey> hostHistoryAge = new();
    private readonly Queue<QueuedReply> replies = new();
    private readonly Dictionary<int, ClientCall> clientPending = new();
    private readonly Dictionary<(AsyncClientSession, string), int> clientBusiness = new();
    private readonly object gate = new();
    private int sequence;

    public Func<long> HostEpoch { get; set; } = () => 1;
    public Func<AsyncConnectionReceipt, bool> CurrentPeer { get; set; } = _ => false;
    public Func<AsyncConnectionReceipt, AsyncServiceRegistration, bool> Authorize { get; set; } = (_, _) => false;
    public Action<int, long, byte[]> HostSend { get; set; } = (_, _, _) => { };
    public Func<AsyncClientSession> ClientSession { get; set; } = () => default;
    public Func<byte[], bool> ClientSend { get; set; } = _ => false;
    public Func<byte[], bool> ClientCancel { get; set; } = _ => false;
    public int MaxHostPending { get; set; } = 64;
    public int MaxClientPending { get; set; } = 64;
    public int TimeoutMs { get; set; } = 60_000;
    public int MaxReplies { get; set; } = 256;
    public int MaxHostHistory { get; set; } = 256;
    public int Started { get; private set; }
    internal int PendingHostCount { get { lock (gate) return hostPending.Count; } }
    internal int PendingClientCount { get { lock (gate) return clientPending.Count; } }
    internal int QueuedReplyCount { get { lock (gate) return replies.Count; } }
    internal int HistoryCount { get { lock (gate) return hostHistory.Count; } }

    public bool RegisterHostService(string service, AsyncServiceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!ValidServiceId(service) || !registration.IsValid || registration.Ownership == AsyncServiceOwnership.LocalQuery)
            return false;
        lock (gate) return hostServices.TryAdd(service, new(registration));
    }

    public void RegisterLocalService(string service, Func<ImmutableServiceRequest, Task<ImmutableServiceResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        if (!ValidServiceId(service) || hostServices.ContainsKey(service)) throw new ArgumentException("Invalid local service id.", nameof(service));
        localServices.Add(service, execute);
    }

    public AsyncServiceCall BeginOnMainThread(string service, byte[] payload, bool mutating = false, long now = 0, Guid? nonce = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (nonce == Guid.Empty || !ValidServiceId(service)) return ImmediateFailure();
        if (localServices.TryGetValue(service, out var local))
            return mutating ? ImmediateFailure() : BeginLocal(local, service, payload);
        lock (gate)
        {
            AsyncClientSession session = ClientSession();
            string business;
            try { business = Business(service, payload); }
            catch { return ImmediateFailure(); }
            if (!session.IsValid || session != ClientSession()) return ImmediateFailure();
            if (clientBusiness.TryGetValue((session, business), out int duplicate) &&
                clientPending.TryGetValue(duplicate, out var existing))
            {
                if (existing.Mutating != mutating) return ImmediateFailure();
                var waiter = NewCompletion<ImmutableServiceResult>();
                existing.Waiters.Add(waiter);
                Observe(existing.Completion.Task, waiter);
                return new(waiter.Task, existing.Id, existing.Nonce, business);
            }
            if (clientPending.Count >= Math.Clamp(MaxClientPending, 1, 1024)) return ImmediateFailure();
            int id = NextClientId();
            Guid idNonce = nonce ?? Guid.NewGuid();
            var pending = new ClientCall { Id = id, Nonce = idNonce, Service = service, Mutating = mutating,
                Session = session, Created = now, Business = business };
            var first = NewCompletion<ImmutableServiceResult>();
            pending.Waiters.Add(first);
            Observe(pending.Completion.Task, first);
            byte[] request;
            try
            {
                request = AsyncServiceWire.Encode(new(AsyncServiceWire.Kind.Request, service, session.HostEpoch,
                    session, id, idNonce, mutating ? (byte)1 : (byte)0, AsyncServiceOutcome.Unknown, (byte[])payload.Clone()));
            }
            catch { return ImmediateFailure(); }
            clientPending.Add(id, pending);
            clientBusiness.Add((session, business), id);
            bool sent = false;
            try { sent = ClientSend(request); } catch { }
            if (!sent || session != ClientSession())
            {
                FailClientAdmission(pending);
                return new(first.Task, 0, Guid.Empty, string.Empty);
            }
            return new(first.Task, id, idNonce, business);
        }
    }

    private static AsyncServiceCall BeginLocal(Func<ImmutableServiceRequest, Task<ImmutableServiceResult>> local,
        string service, byte[] payload)
    {
        var input = new ImmutableServiceRequest(service, default, default, 1, false, (byte[])payload.Clone(), Guid.NewGuid());
        var completion = NewCompletion<ImmutableServiceResult>();
        try
        {
            Task<ImmutableServiceResult>? task = local(input);
            if (task == null) Unknown(completion);
            else task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is { } result && Enum.IsDefined(result.Outcome)) completion.TrySetResult(result.Freeze());
                else { Unknown(completion); _ = t.Exception; }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch { Unknown(completion); }
        return new(completion.Task, 1, Guid.NewGuid(), Business(service, payload));
    }

    private static AsyncServiceCall ImmediateFailure()
    {
        var completion = NewCompletion<ImmutableServiceResult>();
        completion.SetException(new AsyncServiceUnknownException());
        return new(completion.Task, 0, Guid.Empty, string.Empty);
    }

    public bool CancelOnMainThread(int requestId)
    {
        byte[]? cancel = null;
        lock (gate)
        {
            if (!clientPending.Remove(requestId, out var call)) return false;
            RemoveClientBusiness(call);
            cancel = Cancellation(call);
            foreach (var waiter in call.Waiters) waiter.TrySetCanceled();
            call.Completion.TrySetCanceled();
        }
        SendCancellation(cancel);
        return true;
    }

    /// <summary>Cancels one waiting caller, not the other callers sharing its business execution.</summary>
    internal bool CancelOnMainThread(AsyncServiceCall waiting)
    {
        byte[]? cancel = null;
        lock (gate)
        {
            if (!clientPending.TryGetValue(waiting.RequestId, out var call) || call.Nonce != waiting.RequestNonce ||
                call.Session != ClientSession()) return false;
            TaskCompletionSource<ImmutableServiceResult>? waiter = call.Waiters.FirstOrDefault(w => ReferenceEquals(w.Task, waiting.Task));
            if (waiter == null || !call.Waiters.Remove(waiter)) return false;
            waiter.TrySetCanceled();
            if (call.Waiters.Count == 0)
            {
                clientPending.Remove(call.Id);
                RemoveClientBusiness(call);
                cancel = Cancellation(call);
                call.Completion.TrySetCanceled();
            }
        }
        SendCancellation(cancel);
        return true;
    }

    public bool AcceptResponseOnMainThread(ReadOnlySpan<byte> bytes)
    {
        if (!AsyncServiceWire.Try(bytes, AsyncServiceWire.Kind.Response, out var frame)) return false;
        lock (gate)
        {
            if (!clientPending.TryGetValue(frame.RequestId, out var pending) || pending.Nonce != frame.RequestNonce ||
                pending.Service != frame.Service || pending.Session != frame.Session || pending.Mutating != (frame.Mutating == 1) ||
                ClientSession() != frame.Session) return false;
            clientPending.Remove(frame.RequestId);
            RemoveClientBusiness(pending);
            pending.Completion.TrySetResult(new ImmutableServiceResult(frame.Outcome, frame.Body).Freeze());
            return true;
        }
    }

    public void DisconnectClient()
    {
        lock (gate)
        {
            foreach (ClientCall call in clientPending.Values) Unknown(call.Completion);
            clientPending.Clear();
            clientBusiness.Clear();
        }
    }

    public bool AcceptHostRequestOnMainThread(ReadOnlySpan<byte> bytes, in AsyncConnectionReceipt caller, long now)
    {
        if (!AsyncServiceWire.Try(bytes, AsyncServiceWire.Kind.Request, out var frame)) return false;
        if (frame.Outcome != AsyncServiceOutcome.Unknown || !caller.IsValid || frame.Epoch != HostEpoch() ||
            !CurrentPeer(caller) || frame.Session.PeerId != caller.PeerId)
            return false;
        if (!hostServices.TryGetValue(frame.Service, out var policy)) { Reject(caller, frame, false); return false; }
        if (!Authorized(caller, policy) || policy.Mutation != (frame.Mutating == 1)) { Reject(caller, frame, false); return false; }
        if (!policy.Registration.IsValid) { Reject(caller, frame, false); return false; }
        var key = new HostKey(caller.PeerId, frame.Epoch, frame.Session.ConnectionGeneration, frame.Session.RunId,
            frame.RequestId, frame.RequestNonce);
        string business = Business(frame.Service, frame.Body);
        var businessKey = new BusinessKey(caller.PeerId, frame.Epoch, frame.Session.ConnectionGeneration, frame.Session.RunId, business);
        lock (gate)
        {
            if (hostHistory.TryGetValue(key, out var exact))
            {
                if (exact.Business != businessKey || exact.Caller != caller) return false;
                EnqueueReply(caller, frame.Epoch, exact.Data);
                return true;
            }
            if (hostPending.TryGetValue(key, out var replay))
            {
                if (replay.Input.Caller != caller || replay.Execution.Business != businessKey) return false;
                if (replay.Result != null) EnqueueReply(caller, frame.Epoch, replay.Result);
                return true;
            }
            if (hostHistoryBusiness.TryGetValue(businessKey, out var completed))
            {
                var replayInput = Input(caller, frame, policy);
                var replayExecution = new HostExecution { Key = completed.Key, Input = replayInput, Policy = policy,
                    Business = businessKey, Created = now };
                var replayCall = new HostCall { Input = replayInput, Envelope = frame, Execution = replayExecution };
                if (completed.Caller != caller) return false;
                byte[] replayResult = Freeze(replayCall, completed.Result);
                EnqueueReply(caller, frame.Epoch, replayResult);
                AddHostHistory(key, businessKey, completed.Result, now, replayResult, caller);
                return true;
            }
            if (hostPending.Count >= Math.Clamp(MaxHostPending, 1, 1024) || !CurrentPeer(caller) ||
                !Authorized(caller, policy) || frame.Epoch != HostEpoch())
            {
                Reject(caller, frame, true);
                return true;
            }

            bool execute = !hostBusiness.TryGetValue(businessKey, out HostExecution? existing);
            if (!execute && existing!.Input.Caller != caller) return false;
            HostExecution execution;
            if (execute)
            {
                execution = new HostExecution { Key = key, Input = Input(caller, frame, policy), Policy = policy,
                    Business = businessKey, Created = now };
                hostBusiness.Add(businessKey, execution);
                hostExecutions.Add(key, execution);
            }
            else execution = existing!;
            var request = Input(caller, frame, policy);
            var call = new HostCall { Input = request, Envelope = frame, Execution = execution };
            hostPending.Add(key, call);
            execution.Subscribers.Add(key);
            Observe(key, call);
            if (execute)
            {
                Started++;
                Start(execution);
            }
            return true;
        }
    }

    private static ImmutableServiceRequest Input(AsyncConnectionReceipt caller, AsyncServiceWire.Frame frame, Policy policy) =>
        new(frame.Service, caller, frame.Session, frame.RequestId, policy.Mutation, (byte[])frame.Body.Clone(), frame.RequestNonce);

    private void Start(HostExecution execution)
    {
        AsyncServiceRegistration registration = execution.Policy.Registration;
        Task<ImmutableServiceResult>? result = null;
        bool admitted = true;
        try
        {
            if (registration.MainThreadDispatch is { } dispatch)
            {
                // It accepts exactly once and returns a cold-data completion task.
                var submission = dispatch(execution.Input, execution.Cancel.Token);
                admitted = submission.Accepted;
                result = submission.Result;
            }
            else if (registration.ExecuteOnMainThread)
                result = Invoke(registration.Execute, execution.Input, execution.Cancel.Token);
            else if (!execution.Policy.Mutation && !registration.MayIncurCost)
                // Only explicitly free, read-only registrations are permitted off the main thread.
                result = Task.Run(() => Invoke(registration.Execute, execution.Input, execution.Cancel.Token));
        }
        catch { result = null; }
        if (!admitted)
        {
            execution.Completion.TrySetResult(ImmutableServiceResult.Reject());
            return;
        }
        if (result == null)
        {
            execution.Completion.TrySetResult(ImmutableServiceResult.Unknown());
            return;
        }
        if (result.IsCompleted)
        {
            execution.Completion.TrySetResult(ReadResult(result));
            return;
        }
        result.ContinueWith(completed => execution.Completion.TrySetResult(ReadResult(completed)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static Task<ImmutableServiceResult> Invoke(Func<ImmutableServiceRequest, CancellationToken, Task<ImmutableServiceResult>> service,
        ImmutableServiceRequest request, CancellationToken token)
    {
        try { return service(request, token); }
        catch { return Task.FromResult(ImmutableServiceResult.Unknown()); }
    }

    private void Observe(HostKey key, HostCall call)
    {
        call.Execution.Completion.Task.ContinueWith(completed =>
        {
            if (!completed.IsCompletedSuccessfully) return;
            byte[] encoded = Freeze(call, completed.Result);
            lock (gate)
            {
                if (!hostPending.TryGetValue(key, out var current) || !ReferenceEquals(call, current) || current.Result != null) return;
                current.Result = encoded;
                current.ResultValue = completed.Result.Freeze();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool Authorized(AsyncConnectionReceipt caller, in Policy policy)
    {
        try
        {
            return CurrentPeer(caller) && Authorize(caller, policy.Registration);
        }
        catch { return false; }
    }

    public bool TryCompleteHostOnMainThread(AsyncConnectionReceipt caller, AsyncClientSession session,
        int requestId, Guid nonce, ImmutableServiceResult result)
    {
        lock (gate)
        {
            var key = new HostKey(caller.PeerId, session.HostEpoch, session.ConnectionGeneration, session.RunId, requestId, nonce);
            if (!hostExecutions.TryGetValue(key, out HostExecution? execution) || execution is null || execution.Input.Caller != caller ||
                execution.Input.Session != session || execution.Input.RequestNonce != nonce || execution.Expired ||
                session.HostEpoch != HostEpoch() || !Authorized(caller, execution.Policy)) return false;
            if (!Enum.IsDefined(result.Outcome)) result = ImmutableServiceResult.Unknown();
            return execution.Completion.TrySetResult(result.Freeze());
        }
    }

    public bool CancelHostRequestOnMainThread(ReadOnlySpan<byte> bytes, in AsyncConnectionReceipt caller)
    {
        if (!AsyncServiceWire.Try(bytes, AsyncServiceWire.Kind.Cancel, out var frame) || !caller.IsValid ||
            frame.Session.PeerId != caller.PeerId || frame.Epoch != HostEpoch() || !CurrentPeer(caller)) return false;
        HostCall call;
        CancellationTokenSource? cancel;
        lock (gate)
        {
            var key = new HostKey(caller.PeerId, frame.Epoch, frame.Session.ConnectionGeneration, frame.Session.RunId,
                frame.RequestId, frame.RequestNonce);
            if (!hostPending.TryGetValue(key, out call!) || call.Input.Caller != caller ||
                call.Envelope.RequestNonce != frame.RequestNonce || !Authorized(caller, call.Execution.Policy)) return false;
            cancel = RemoveHostCall(key, call, false);
        }
        cancel?.Cancel();
        Reject(call.Input.Caller, call.Envelope, true);
        return true;
    }

    public void DisconnectHostPeer(AsyncConnectionReceipt caller)
    {
        List<CancellationTokenSource> revoked = new();
        lock (gate)
        {
            foreach (var (key, call) in hostPending.ToArray())
            {
                if (call.Input.Caller != caller) continue;
                if (RemoveHostCall(key, call, false) is { } token) revoked.Add(token);
            }
            foreach (var (key, history) in hostHistory.Where(item => item.Value.Caller == caller).ToArray())
                RemoveHostHistory(key, history);
        }
        foreach (CancellationTokenSource token in revoked) token.Cancel();
    }

    public void PumpOnMainThread(long now)
    {
        List<HostExecution> expired = new();
        QueuedReply[] sending;
        lock (gate)
        {
            foreach (ClientCall call in clientPending.Values.ToArray())
                if ((now > 0 && now - call.Created >= Math.Max(1, TimeoutMs)) || ClientSession() != call.Session) DropUnknown(call);
            foreach (HostExecution execution in hostExecutions.Values.ToArray())
            {
                if (execution.Expired || execution.Completion.Task.IsCompleted) continue;
                if (execution.Key.Epoch != HostEpoch() || !CurrentPeer(execution.Input.Caller))
                {
                    execution.Expired = true;
                    expired.Add(execution);
                }
                else if (now > 0 && now - execution.Created >= Math.Max(1, TimeoutMs))
                {
                    execution.Expired = true;
                    expired.Add(execution);
                }
            }
            foreach (var (key, call) in hostPending.ToArray())
            {
                if (key.Epoch != HostEpoch() || !Authorized(call.Input.Caller, call.Execution.Policy))
                {
                    // Revocation cannot undo a service already invoked. It must not leak a result.
                    RemoveHostCall(key, call, true)?.Cancel();
                    continue;
                }
                if (call.Result == null) continue;
                hostPending.Remove(key);
                call.Execution.Subscribers.Remove(key);
                AddHostHistory(key, call.Execution.Business, call.ResultValue, now, call.Result, call.Input.Caller);
                EnqueueReply(call.Input.Caller, key.Epoch, call.Result);
                if (call.Execution.Subscribers.Count == 0) ReleaseExecution(call.Execution);
            }
            int count = Math.Min(replies.Count, Math.Clamp(MaxReplies, 1, 4096));
            sending = new QueuedReply[count];
            for (int i = 0; i < count; i++) sending[i] = replies.Dequeue();
        }
        foreach (HostExecution execution in expired)
        {
            execution.Cancel.Cancel();
            execution.Completion.TrySetResult(ImmutableServiceResult.Unknown());
        }
        foreach (QueuedReply reply in sending)
            if (reply.Epoch == HostEpoch() && CurrentPeer(reply.Caller)) HostSend(reply.Caller.PeerId, reply.Epoch, (byte[])reply.Data.Clone());
    }

    private CancellationTokenSource? RemoveHostCall(HostKey key, HostCall call, bool revoke)
    {
        hostPending.Remove(key);
        call.Execution.Subscribers.Remove(key);
        if (call.Execution.Subscribers.Count != 0) return null;
        ReleaseExecution(call.Execution);
        return call.Execution.Cancel;
    }

    private void ReleaseExecution(HostExecution execution)
    {
        hostExecutions.Remove(execution.Key);
        if (hostBusiness.TryGetValue(execution.Business, out var current) && ReferenceEquals(current, execution))
            hostBusiness.Remove(execution.Business);
    }

    public void ResetHost()
    {
        HostExecution[] executions;
        lock (gate)
        {
            executions = hostExecutions.Values.ToArray();
            hostPending.Clear();
            hostBusiness.Clear();
            hostExecutions.Clear();
            hostHistory.Clear();
            hostHistoryBusiness.Clear();
            hostHistoryAge.Clear();
            replies.Clear();
        }
        foreach (HostExecution execution in executions)
        {
            execution.Cancel.Cancel();
            execution.Cancel.Dispose();
        }
        Started = 0;
    }

    private void Reject(AsyncConnectionReceipt caller, AsyncServiceWire.Frame request, bool unknown)
    {
        if (!caller.IsValid || request.Session.PeerId != caller.PeerId || request.Epoch != HostEpoch() || !CurrentPeer(caller)) return;
        EnqueueReply(caller, request.Epoch, AsyncServiceWire.Encode(request with { Kind = AsyncServiceWire.Kind.Response,
            Outcome = unknown ? AsyncServiceOutcome.Unknown : AsyncServiceOutcome.Rejected, Body = Array.Empty<byte>() }));
    }

    private void EnqueueReply(AsyncConnectionReceipt caller, long epoch, byte[] data)
    {
        lock (gate)
        {
            if (replies.Count >= Math.Clamp(MaxReplies, 1, 4096)) return;
            replies.Enqueue(new(caller, epoch, (byte[])data.Clone()));
        }
    }

    private void FailClientAdmission(ClientCall call)
    {
        clientPending.Remove(call.Id);
        RemoveClientBusiness(call);
        // Nothing was admitted by the transport. Surface the documented synchronous
        // admission failure without manufacturing a remote outcome.
        foreach (var waiter in call.Waiters) waiter.TrySetException(new AsyncServiceUnknownException());
        call.Completion.TrySetResult(ImmutableServiceResult.Unknown());
    }

    private void DropUnknown(ClientCall call)
    {
        clientPending.Remove(call.Id);
        RemoveClientBusiness(call);
        Unknown(call.Completion);
    }

    private void RemoveClientBusiness(ClientCall call)
    {
        var key = (call.Session, call.Business);
        if (clientBusiness.TryGetValue(key, out int id) && id == call.Id) clientBusiness.Remove(key);
    }

    private int NextClientId()
    {
        do { sequence = sequence == int.MaxValue ? 1 : sequence + 1; }
        while (clientPending.ContainsKey(sequence));
        return sequence;
    }

    private static byte[] Cancellation(ClientCall call) => AsyncServiceWire.Encode(new(AsyncServiceWire.Kind.Cancel,
        call.Service, call.Session.HostEpoch, call.Session, call.Id, call.Nonce, 0, AsyncServiceOutcome.Unknown, Array.Empty<byte>()));

    private void SendCancellation(byte[]? packet)
    {
        if (packet == null) return;
        try { ClientCancel(packet); } catch { /* Cancellation does not claim to undo a committed operation. */ }
    }

    private static ImmutableServiceResult ReadResult(Task<ImmutableServiceResult> task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            _ = task.Exception; // Observe cancellation/fault without surfacing a background exception.
            return ImmutableServiceResult.Unknown();
        }
        return Enum.IsDefined(task.Result.Outcome) ? task.Result.Freeze() : ImmutableServiceResult.Unknown();
    }

    private static byte[] Freeze(HostCall call, ImmutableServiceResult result)
    {
        result = result.Freeze();
        if (!Enum.IsDefined(result.Outcome)) result = ImmutableServiceResult.Unknown();
        try
        {
            if (call.Envelope.RequestId != call.Execution.Key.RequestId &&
                call.Execution.Policy.Registration.ResultForRequest is { } rebind)
                result = new(result.Outcome, rebind((byte[])result.Data.Clone(), call.Envelope.RequestId));
            return AsyncServiceWire.Encode(call.Envelope with { Kind = AsyncServiceWire.Kind.Response,
                Outcome = result.Outcome, Body = (byte[])result.Data.Clone() });
        }
        catch
        {
            return AsyncServiceWire.Encode(call.Envelope with { Kind = AsyncServiceWire.Kind.Response,
                Outcome = AsyncServiceOutcome.Unknown, Body = Array.Empty<byte>() });
        }
    }

    private void AddHostHistory(HostKey key, BusinessKey business, ImmutableServiceResult result, long now, byte[]? encoded = null,
        AsyncConnectionReceipt caller = default)
    {
        if (!caller.IsValid) return;
        if (!Enum.IsDefined(result.Outcome)) result = ImmutableServiceResult.Unknown();
        result = result.Freeze();
        byte[]? data = encoded;
        if (data == null && hostPending.TryGetValue(key, out var call)) data = call.Result;
        if (data == null && hostHistory.TryGetValue(key, out var old) && old.Business == business) data = old.Data;
        // There is no result-to-success fallback. In particular, never invent a result body here.
        if (data == null) return;
        if (now > 0) ForgetHistoryBefore(now - Math.Max(1, TimeoutMs));
        if (hostHistoryBusiness.TryGetValue(business, out var previousBusiness)) RemoveHostHistory(previousBusiness.Key, previousBusiness);
        var record = new HostHistory(key, caller, (byte[])data.Clone(), business, result, now);
        hostHistory[key] = record;
        hostHistoryAge.Enqueue(key);
        hostHistoryBusiness[business] = record;
        TrimHistory();
    }

    private void TrimHistory()
    {
        int limit = Math.Clamp(MaxHostHistory, 1, 4096);
        while (hostHistory.Count > limit)
        {
            if (!hostHistoryAge.TryDequeue(out var expired)) break;
            if (hostHistory.TryGetValue(expired, out var old)) RemoveHostHistory(expired, old);
        }
    }

    private void RemoveHostHistory(HostKey key, HostHistory record)
    {
        if (!hostHistory.TryGetValue(key, out var current) || !ReferenceEquals(current, record) || !hostHistory.Remove(key)) return;
        if (hostHistoryBusiness.TryGetValue(record.Business, out var currentBusiness) && ReferenceEquals(currentBusiness, record))
            hostHistoryBusiness.Remove(record.Business);
    }

    private void ForgetHistoryBefore(long minimumCreated)
    {
        while (hostHistoryAge.TryDequeue(out var key))
        {
            if (!hostHistory.TryGetValue(key, out var history)) continue;
            if (key.Epoch >= HostEpoch() && history.Created >= minimumCreated)
            {
                // Keep non-expired entries in FIFO order without retaining duplicate age nodes.
                hostHistoryAge.Enqueue(key);
                var retained = hostHistoryAge.ToArray();
                hostHistoryAge.Clear();
                foreach (HostKey entry in retained)
                    if (hostHistory.ContainsKey(entry)) hostHistoryAge.Enqueue(entry);
                return;
            }
            RemoveHostHistory(key, history);
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Unknown<T>(TaskCompletionSource<T> completion) where T : struct
    {
        if (typeof(T) != typeof(ImmutableServiceResult)) throw new InvalidOperationException();
        ((TaskCompletionSource<ImmutableServiceResult>)(object)completion).TrySetResult(ImmutableServiceResult.Unknown());
    }
    private static void Observe(Task<ImmutableServiceResult> source, TaskCompletionSource<ImmutableServiceResult> waiter) =>
        source.ContinueWith(completed =>
        {
            if (completed.IsCompletedSuccessfully) waiter.TrySetResult(completed.Result.Freeze());
            else if (completed.IsCanceled) waiter.TrySetCanceled();
            else Unknown(waiter);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    private static bool ValidServiceId(string? service) => !string.IsNullOrWhiteSpace(service) && service.Length <= 256 &&
        service.All(c => !char.IsControl(c));
    private static string Business(string service, byte[] data) => service + ":" + Convert.ToHexString(SHA256.HashData(data));
}
