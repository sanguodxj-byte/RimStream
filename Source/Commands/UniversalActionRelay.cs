using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Unified, declarative method-call forwarding engine for Host-Authoritative Mirror World.
/// Allows vanilla, DLC, and third-party Mod methods to opt into multiplayer synchronization
/// in a single <see cref="Register"/> call (or <see cref="RimCoopSyncAttribute"/>) without
/// adding new protocol enums or hand-written serialization boilerplate.
/// </summary>
public delegate bool RelayArgEncoder(int argIndex, object? value, out RelayArgValue encoded, ref int mapId);

public delegate bool RelayArgResolver(
    int argIndex,
    in RelayArgValue encoded,
    Type expectedType,
    int fallbackMapId,
    out object? resolved);

public static class UniversalActionRelay
{
    public const string ChannelAsyncRpcReq = "rimcoop.async_rpc_req";
    public const string ChannelAsyncRpcResp = "rimcoop.async_rpc_resp";
    public const int MaxPendingAsyncRpc = 64;
    private const long AsyncRpcTimeoutMs = 60_000;

    internal static bool TryRegisterHostOnly(Type type, string methodName, Type[] paramTypes)
    {
        var method = AccessTools.Method(type, methodName, paramTypes);
        return method != null && Register(method, RelayMode.HostOnly);
    }

    private sealed class RegisteredEntry
    {
        public required string Key;
        public required MethodBase Method;
        public required RelayMode Mode;
        public Func<object?, RelayArgValue>? CustomTargetEncoder;
        public Func<RelayArgValue, object?>? CustomTargetResolver;
        public RelayArgEncoder? CustomArgEncoder;
        public RelayArgResolver? CustomArgResolver;
        public Func<object?, object?[]?, bool>? CallGuard;
        public Func<object?, object?[]?, Action, bool>? ClientIntercept;
        public Func<object?, object?[]?, bool>? TryDispatchOverride;
        public Action<object?, object?[]?>? AfterHostExecute;
        public Action<object?, object?[]?>? AfterRemoteApply;
        public bool BindSelectedPawnSelection;
        public bool BindMapSelection;
        public bool InjectHostTicksGameLastArg;
    }

    internal sealed class AsyncServiceEntry
    {
        public required string Key;
        public required MethodInfo Method;
        public required Type ResultType;
        public required Type TcsType;
        public required PropertyInfo TcsTaskProp;
        public required MethodInfo TcsTrySetResultMethod;
        public required PropertyInfo TaskResultProp;
        public required object? DefaultResult;
        public Func<object?, RelayArgValue>? CustomTargetEncoder;
        public Func<RelayArgValue, object?>? CustomTargetResolver;
        public RelayArgEncoder? CustomArgEncoder;
        public RelayArgResolver? CustomArgResolver;
        public Func<object?, object?[]?, bool>? CallGuard;
        public Func<object?, RelayArgValue>? ResultEncoder;
        public Func<RelayArgValue, object?>? ResultResolver;
        public bool MutatesWorld;
        public string FrozenVersion = string.Empty;
        public AsyncServiceRegistration? HostPolicy;
    }

    internal readonly record struct ScopedAsyncSession(long Epoch, int Peer, int Generation, long Run)
    {
        internal bool IsValid => new AsyncClientSession(Epoch, Peer, Generation, Run).IsValid;
    }
    internal static Func<ScopedAsyncSession>? ScopedAsyncSessionForTest;
    internal static Func<int, AsyncConnectionReceipt>? ScopedReceiptForTest;
    internal static Func<string, byte[], bool>? ScopedClientSendForTest;
    internal static Func<string, byte[], bool>? ScopedClientCancelForTest;
    internal static Action<int, string, byte[]>? ScopedHostSendForTest;
    private static readonly Dictionary<Type, FieldInfo[]> RegistryFieldsCache = new();
    private static readonly object ScopedGate = new();
    private static readonly Dictionary<int, ScopedInvocation> ScopedClientCalls = new();
    private static readonly List<ScopedHostCompletion> ScopedHostAwaits=new();
    private static readonly Dictionary<int,AsyncConnectionReceipt> LastScopedReceipts=new();
    private static bool _clientBridgeInstalled, _hostBridgeInstalled;
    private static int _clientPeerId, _clientGeneration, _scopedSlotSequence;
    private static long _clientRunId, _clientEpoch;
    internal static readonly AsyncServiceDispatcher ScopedAsync = new();
    private sealed record ScopedInvocation(AsyncServiceEntry Entry, object Tcs, RelayCallEnvelope Call,
        AsyncServiceCall Network, string Version, int MapId, AsyncClientSession Session, long CreatedMs, int Slot);
    private sealed record ScopedHostCompletion(AsyncServiceEntry Entry, ImmutableServiceRequest Input,
        Guid Nonce, Task Task, long CreatedMs, CancellationToken Token, object? Target,
        TaskCompletionSource<ImmutableServiceResult>? Completion = null);
    internal static int ScopedClientPendingCount => ScopedClientCalls.Count;
    internal static int ScopedHostPendingCount => ScopedHostAwaits.Count;

    private static bool _legacyTransportInstalled;
    private static void EnsureLegacyTransport()
    {
        if (_legacyTransportInstalled) return;
        _legacyTransportInstalled = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelAsyncRpcReq, HandleAsyncRpcRequestOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelAsyncRpcResp, HandleAsyncRpcResponseOnClient);
        RimCoopSession.NetworkPumped += PumpAsyncExchange;
        CommandSessionBridge.SessionReset += ResetAsyncExchange;
    }
    private static ScopedAsyncSession CurrentScopedClientSession()
    {
        if (ScopedAsyncSessionForTest?.Invoke() is { } test) return test;
        if (!RimCoopSession.IsClientAuthenticated || !MirrorWorldBootstrap.IsMirrorWorldReady) return default;
        int generation=RimCoopSession.ClientConnection?.ActiveGeneration??0;
        if (generation<=0 || _clientGeneration!=generation || _clientPeerId<=0 || _clientRunId==0 || _clientEpoch!=RimCoopSession.HostEpoch)
            return default;
        return new(RimCoopSession.HostEpoch,_clientPeerId,generation,_clientRunId);
    }
    private static void BindScopedClient(global::RimCoop.Net.WelcomePayload welcome)
    {
        ResetScopedClientIdentity();
        int generation=RimCoopSession.ClientConnection?.ActiveGeneration??0;
        if (!RimCoopSession.IsClientAuthenticated || generation<=0 || welcome.AssignedPeerId<=0 || welcome.HostEpoch!=RimCoopSession.HostEpoch) return;
        _clientPeerId=welcome.AssignedPeerId; _clientGeneration=generation; _clientEpoch=welcome.HostEpoch; _clientRunId=ScopedRunId(welcome.ServerId,welcome.HostEpoch,welcome.HelloNonce);
    }
    private static void ResetScopedClientIdentity()
    {
        _clientPeerId=0; _clientGeneration=0; _clientEpoch=0; _clientRunId=0;
    }
    private static string FreezeScopedVersion(AsyncServiceEntry entry)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write((byte)1); writer.Write(entry.Key); writer.Write(entry.Method.ReturnType.AssemblyQualifiedName??string.Empty);
        writer.Write(entry.MutatesWorld); writer.Write(entry.CustomTargetEncoder!=null); writer.Write(entry.CustomTargetResolver!=null);
        foreach (Type parameter in entry.Method.GetParameters().Select(p=>p.ParameterType)) writer.Write(parameter.AssemblyQualifiedName??parameter.Name);
        writer.Write(entry.Method.DeclaringType?.Assembly.ManifestModule.ModuleVersionId.ToString("N")??string.Empty);
        return Convert.ToBase64String(SHA256.HashData(stream.ToArray()));
    }
    internal static string ScopedServiceId(AsyncServiceEntry entry) =>
        "service."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("rimcoop.service.v1\0"+entry.Key))).ToLowerInvariant();
    internal static byte[] EncodeScopedRequest(AsyncServiceEntry entry, RelayCallEnvelope call, int mapId=-1)
    {
        if (string.IsNullOrEmpty(entry.FrozenVersion) || call.MethodKey!=entry.Key || entry.FrozenVersion.Length!=44) throw new InvalidDataException();
        byte[] head=Encoding.UTF8.GetBytes("1|"+entry.FrozenVersion+"|"+mapId+"\n");
        byte[] payload=UniversalRelayCodec.EncodeEnvelope(call);
        if (payload.Length+head.Length>UniversalIntentProtocol.MaxCustomPayloadBytes) throw new InvalidDataException();
        return head.Concat(payload).ToArray();
    }
    internal static bool TryDecodeScopedRequest(ReadOnlySpan<byte> bytes, AsyncServiceEntry entry, out RelayCallEnvelope call, out int mapId)
    {
        call=default; mapId=-1;
        try
        {
            string packet=Encoding.UTF8.GetString(bytes);
            if (Encoding.UTF8.GetByteCount(packet)!=bytes.Length) return false;
            string prefix="1|"+entry.FrozenVersion+"|";
            if (!packet.StartsWith(prefix,StringComparison.Ordinal)||entry.FrozenVersion.Length!=44) return false;
            int split=packet.IndexOf('\n');
            if (split<=prefix.Length || !int.TryParse(packet[prefix.Length..split],out mapId) || mapId < -1 || split+1==packet.Length) return false;
            return UniversalRelayCodec.TryDecodeEnvelope(Encoding.UTF8.GetBytes(packet[(split+1)..]),out call) && call.MethodKey==entry.Key;
        }
        catch { call=default; mapId=-1; return false; }
    }
    internal static bool ScopedClientSend(string channel, byte[] data)
    {
        var current=CurrentScopedClientSession();
        if (!current.IsValid || (channel!=AsyncServiceWire.RequestChannel && channel!=AsyncServiceWire.CancelChannel)) return false;
        if (!AsyncServiceWire.Try(data, channel==AsyncServiceWire.RequestChannel?AsyncServiceWire.Kind.Request:AsyncServiceWire.Kind.Cancel,out var frame) ||
            frame.Session!=new AsyncClientSession(current.Epoch,current.Peer,current.Generation,current.Run)) return false;
        try
        {
            return channel==AsyncServiceWire.CancelChannel?ScopedClientCancelForTest is { } cancel?cancel(channel,data):CommandSessionBridge.SendCustomModToHost(channel,data)
                :ScopedClientSendForTest is { } send?send(channel,data):CommandSessionBridge.SendCustomModToHost(channel,data);
        }
        catch { return false; }
    }
    internal static void EnsureClientAsyncBridge()
    {
        ScopedAsync.ClientSession=()=> { var current=CurrentScopedClientSession(); return new(current.Epoch,current.Peer,current.Generation,current.Run); };
        ScopedAsync.ClientSend=data=>ScopedClientSend(AsyncServiceWire.RequestChannel,data);
        ScopedAsync.ClientCancel=data=>ScopedClientSend(AsyncServiceWire.CancelChannel,data);
        if (_clientBridgeInstalled) return;
        _clientBridgeInstalled=true;
        RimCoopSession.ClientDisconnected+=_=>ResetAsyncExchange();
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(AsyncServiceWire.ResponseChannel,packet=>
        {
            var current=CurrentScopedClientSession();
            if (!current.IsValid || packet.HostEpoch!=current.Epoch || !AsyncServiceWire.Try(packet.Data,AsyncServiceWire.Kind.Response,out var frame) ||
                frame.Session!=new AsyncClientSession(current.Epoch,current.Peer,current.Generation,current.Run)) return;
            ScopedAsync.AcceptResponseOnMainThread(packet.Data);
        });
        RimCoopSession.ClientAuthenticated+=BindScopedClient;
    }
    internal static void EnsureHostAsyncBridge()
    {
        EnsureLegacyTransport();
        ScopedAsync.HostEpoch=()=>RimCoopSession.HostEpoch;
        ScopedAsync.CurrentPeer=receipt=>RimCoopSession.IsHost && TryScopedReceipt(receipt.PeerId,out var current)&&current==receipt;
        ScopedAsync.Authorize=(caller,policy)=>ScopedAsync.CurrentPeer(caller)&&
            ((byte)PeerPermissionManager.Shared.GetPermissions(caller.PeerId)&policy.RequiredPermissionMask)==policy.RequiredPermissionMask&&
            (policy.Ownership!=AsyncServiceOwnership.HostMutation||(PeerPermissionManager.Shared.CanControl(caller.PeerId)&&MirrorWorldBootstrap.CanControl(caller.PeerId)))&&
            MirrorWorldBootstrap.CanPublish(caller.PeerId);
        ScopedAsync.HostSend=(peer,epoch,data)=>
        {
            if (!RimCoopSession.IsHost || RimCoopSession.HostEpoch<=0 || epoch!=RimCoopSession.HostEpoch ||
                !TryScopedReceipt(peer,out _)) return;
            if (ScopedHostSendForTest!=null) ScopedHostSendForTest(peer,AsyncServiceWire.ResponseChannel,data);
            else CommandSessionBridge.SendCustomModToPeer(peer,epoch,AsyncServiceWire.ResponseChannel,data);
        };
        if (_hostBridgeInstalled) return;
        _hostBridgeInstalled=true;
        RimCoopSession.HostPeerDisconnected+=ForgetScopedPeer;
        RimCoopSession.HostPeerAuthenticated+=RememberScopedPeer;
        foreach (var entry in AsyncRegistryByKey.Values) RegisterScopedHostPolicy(entry);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(AsyncServiceWire.RequestChannel,(peer,packet)=>
        {
            if (!RimCoopSession.IsHost || packet.HostEpoch!=RimCoopSession.HostEpoch || packet.HostEpoch<=0 || !TryScopedReceipt(peer,out var receipt) || !ValidScopedHostSession(peer,packet.Data)) return;
            ScopedAsync.AcceptHostRequestOnMainThread(packet.Data,receipt,Environment.TickCount64);
        });
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(AsyncServiceWire.CancelChannel,(peer,packet)=>
        {
            if (!RimCoopSession.IsHost || packet.HostEpoch!=RimCoopSession.HostEpoch || packet.HostEpoch<=0 || !TryScopedReceipt(peer,out var receipt) || !ValidScopedHostSession(peer,packet.Data)) return;
            ScopedAsync.CancelHostRequestOnMainThread(packet.Data,receipt);
        });
    }
    private static void RememberScopedPeer(global::RimCoop.Net.AuthenticatedPeer peer)
    {
        var receipt=new AsyncConnectionReceipt(peer.PeerId,peer.ClientNonce,peer.AuthenticatedAtMs);
        lock (ScopedGate) LastScopedReceipts[peer.PeerId]=receipt;
    }
    private static void ForgetScopedPeer(int peerId)
    {
        TryScopedReceipt(peerId,out var receipt);
        lock (ScopedGate)
        {
            if (!receipt.IsValid) LastScopedReceipts.TryGetValue(peerId,out receipt);
            LastScopedReceipts.Remove(peerId);
        }
        if (!receipt.IsValid) return;
        ScopedAsync.DisconnectHostPeer(receipt);
        foreach (var pending in ScopedHostAwaits.Where(pending => pending.Input.Caller == receipt).ToArray())
        {
            ScopedHostAwaits.Remove(pending);
            pending.Completion?.TrySetResult(ImmutableServiceResult.Unknown());
        }
        LegacyHostCompletions.RemoveAll(pending=>pending.PeerId==peerId);
    }
    private static long ScopedRunId(Guid serverId,long epoch,Guid clientNonce)
    {
        byte[] digest=SHA256.HashData(serverId.ToByteArray().Concat(BitConverter.GetBytes(epoch)).Concat(clientNonce.ToByteArray()).ToArray());
        long run=BitConverter.ToInt64(digest);
        return run==0?1:run;
    }
    private static bool ValidScopedHostSession(int peerId,byte[] data)
    {
        if (!TryScopedReceipt(peerId,out var caller)) return false;
        return (AsyncServiceWire.Try(data,AsyncServiceWire.Kind.Request,out var request) ||
            AsyncServiceWire.Try(data,AsyncServiceWire.Kind.Cancel,out request)) &&
            request.Epoch==RimCoopSession.HostEpoch && request.Session.PeerId==caller.PeerId &&
            request.Session.RunId==ScopedRunId(RimCoopSession.ServerId,request.Epoch,caller.ClientNonce);
    }

    private static bool TryScopedReceipt(int peerId,out AsyncConnectionReceipt receipt)
    {
        if (ScopedReceiptForTest?.Invoke(peerId) is { IsValid:true } test) { receipt=test; return true; }
        var peer=RimCoopSession.GetAuthenticatedPeersSnapshot().FirstOrDefault(p=>p.PeerId==peerId);
        receipt=peer==null?default:new(peer.PeerId,peer.ClientNonce,peer.AuthenticatedAtMs);
        if (peer!=null&&receipt.IsValid) lock (ScopedGate) LastScopedReceipts[peer.PeerId]=receipt;
        return peer!=null&&receipt.IsValid;
    }
    private static readonly Dictionary<Type, FieldInfo[]> TrackerSlots = new();
    private static readonly Dictionary<Type, FieldInfo[]> SubObjectDiscriminatorFieldsCache = new();
    private static readonly Dictionary<string, Type> ResolvedTypeCache = new(StringComparer.Ordinal);
    private static readonly HarmonyMethod SharedPrefix =
        new(typeof(UniversalActionRelay), nameof(Universal_Prefix));
    private static readonly HarmonyMethod SharedBoolPrefix =
        new(typeof(UniversalActionRelay), nameof(Universal_BoolPrefix));
    private static readonly HarmonyMethod SharedPostfix =
        new(typeof(UniversalActionRelay), nameof(Universal_Postfix));
    private static readonly HarmonyMethod SharedAsyncPrefix =
        new(typeof(UniversalActionRelay), nameof(AsyncHostService_Prefix)) { priority = Priority.First };

    private sealed record AsyncPending(AsyncServiceEntry Entry, object Tcs);
    private static readonly HostServiceExchange<AsyncPending> AsyncExchange =
        new(MaxPendingAsyncRpc, AsyncRpcTimeoutMs, value => CompleteAsyncTcs(value.Entry, value.Tcs, value.Entry.DefaultResult));
    private static readonly Dictionary<string, RegisteredEntry> RegistryByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<MethodBase, RegisteredEntry> RegistryByMethod = new();
    private static readonly Dictionary<string, AsyncServiceEntry> AsyncRegistryByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<MethodBase, AsyncServiceEntry> AsyncRegistryByMethod = new();
    private static readonly Dictionary<Type, FieldInfo[]> ThingOrCompOwnerFieldsCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> TrackerOwnerFields = new();

    private static Harmony? _harmony;
    private static bool _initialized;

    public static int RegisteredCount => RegistryByKey.Count + AsyncRegistryByKey.Count;
    internal static int FailedInstallAttempts { get; private set; }

    internal static IEnumerable<(Type? Owner, string Method, bool Installed)> RegistrationDetails()
    {
        foreach (var (key, installed) in AuditRegistrations())
        {
            MethodBase method = RegistryByKey.TryGetValue(key, out var entry)
                ? entry.Method : AsyncRegistryByKey[key].Method;
            yield return (method.DeclaringType, method.Name, installed);
        }
    }

    // Only query Harmony on demand, never on the command or rendering hot path.
    internal static IEnumerable<(string Key, bool Installed)> AuditRegistrations()
    {
        foreach (var entry in RegistryByKey.Values)
        {
            var patches = Harmony.GetPatchInfo(entry.Method);
            bool installed = patches != null &&
                patches.Prefixes.Count(p => p.PatchMethod == PrefixFor(entry).method) == 1 &&
                patches.Postfixes.Count(p => p.PatchMethod == SharedPostfix.method) == (NeedsPostfix(entry) ? 1 : 0);
            yield return (entry.Key, installed);
        }
        foreach (var entry in AsyncRegistryByKey.Values)
        {
            var patches = Harmony.GetPatchInfo(entry.Method);
            yield return (entry.Key, patches != null && patches.Prefixes.Count(p => p.PatchMethod == SharedAsyncPrefix.method) == 1);
        }
    }

    public static void Initialize(Harmony harmony)
    {
        _harmony = harmony;
        if (_initialized) return;
        _initialized = true;

        EnsureHostAsyncBridge();
        EnsureClientAsyncBridge();

        // Patch any methods registered before Initialize()
        foreach (var entry in RegistryByKey.Values.ToArray())
            Install(harmony, entry);
        foreach (var asyncEntry in AsyncRegistryByKey.Values.ToArray())
            Install(harmony, asyncEntry);
    }

    public static int RegisterAssemblyAttributes(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        int count = 0;
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

        for (int i = 0; i < types.Length; i++)
        {
            var methods = types[i].GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int j = 0; j < methods.Length; j++)
            {
                var attr = methods[j].GetCustomAttribute<RimCoopSyncAttribute>();
                if (attr != null && Register(methods[j], attr.Mode))
                    count++;
            }
        }
        return count;
    }

    public static bool Register(
        Type declaringType,
        string methodName,
        Type[]? parameterTypes = null,
        RelayMode mode = RelayMode.HostAndBroadcast,
        Func<object?, RelayArgValue>? customTargetEncoder = null,
        Func<RelayArgValue, object?>? customTargetResolver = null,
        Func<object?, object?[]?, bool>? callGuard = null,
        Action<object?, object?[]?>? afterHostExecute = null,
        Action<object?, object?[]?>? afterRemoteApply = null,
        RelayArgEncoder? customArgEncoder = null,
        RelayArgResolver? customArgResolver = null)
    {
        MethodBase? method = parameterTypes != null
            ? AccessTools.Method(declaringType, methodName, parameterTypes)
            : AccessTools.Method(declaringType, methodName);
        if (method == null)
        {
            Log.Warning($"[RimCoop.Relay] Could not find method {declaringType.FullName}.{methodName}");
            return false;
        }
        return Register(method, mode, customTargetEncoder, customTargetResolver, callGuard, afterHostExecute, afterRemoteApply, customArgEncoder, customArgResolver);
    }

    public static bool Register(
        MethodBase method,
        RelayMode mode = RelayMode.HostAndBroadcast,
        Func<object?, RelayArgValue>? customTargetEncoder = null,
        Func<RelayArgValue, object?>? customTargetResolver = null,
        Func<object?, object?[]?, bool>? callGuard = null,
        Action<object?, object?[]?>? afterHostExecute = null,
        Action<object?, object?[]?>? afterRemoteApply = null,
        RelayArgEncoder? customArgEncoder = null,
        RelayArgResolver? customArgResolver = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        method = method.GetDeclaredMember();
        string key = UniversalRelayCodec.BuildMethodKey(method);
        if (RegistryByKey.ContainsKey(key) || AsyncRegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(method)) return false;

        var entry = new RegisteredEntry
        {
            Key = key,
            Method = method,
            Mode = mode,
            CustomTargetEncoder = customTargetEncoder,
            CustomTargetResolver = customTargetResolver,
            CustomArgEncoder = customArgEncoder,
            CustomArgResolver = customArgResolver,
            CallGuard = callGuard,
            AfterHostExecute = afterHostExecute,
            AfterRemoteApply = afterRemoteApply
        };
        return AddEntry(entry);
    }

    public static bool RegisterAsyncHostService(
        MethodInfo? method,
        Func<object?, RelayArgValue>? resultEncoder = null,
        Func<RelayArgValue, object?>? resultResolver = null,
        Func<object?, object?[]?, bool>? callGuard = null,
        Func<object?, RelayArgValue>? customTargetEncoder = null,
        Func<RelayArgValue, object?>? customTargetResolver = null,
        RelayArgEncoder? customArgEncoder = null,
        RelayArgResolver? customArgResolver = null,
        bool mutatesWorld = false)
    {
        if (method == null || method.IsAbstract || method.ContainsGenericParameters) return false;
        var returnType = method.ReturnType;
        if (!returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(Task<>))
            return false;

        var declared = method.GetDeclaredMember() as MethodInfo ?? method;
        string key = UniversalRelayCodec.BuildMethodKey(declared);
        if (RegistryByKey.ContainsKey(key) || AsyncRegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(declared))
            return false;

        Type resultType = returnType.GetGenericArguments()[0];
        Type tcsType = typeof(TaskCompletionSource<>).MakeGenericType(resultType);
        var tcsTaskProp = tcsType.GetProperty(nameof(TaskCompletionSource<object>.Task));
        var tcsTrySetResult = tcsType.GetMethod(nameof(TaskCompletionSource<object>.TrySetResult), new[] { resultType });
        var taskResultProp = returnType.GetProperty(nameof(Task<object>.Result));
        if (tcsTaskProp == null || tcsTrySetResult == null || taskResultProp == null)
            return false;

        object? defaultResult = resultType.IsValueType && Nullable.GetUnderlyingType(resultType) == null
            ? Activator.CreateInstance(resultType)
            : null;

        var entry = new AsyncServiceEntry
        {
            Key = key,
            Method = declared,
            ResultType = resultType,
            TcsType = tcsType,
            TcsTaskProp = tcsTaskProp,
            TcsTrySetResultMethod = tcsTrySetResult,
            TaskResultProp = taskResultProp,
            DefaultResult = defaultResult,
            CustomTargetEncoder = customTargetEncoder,
            CustomTargetResolver = customTargetResolver,
            CustomArgEncoder = customArgEncoder,
            CustomArgResolver = customArgResolver,
            CallGuard = callGuard,
            ResultEncoder = resultEncoder,
            ResultResolver = resultResolver
        };
        entry.MutatesWorld = mutatesWorld;
        entry.FrozenVersion = FreezeScopedVersion(entry);
        EntryAuthorizedService(entry);
        AsyncRegistryByKey[key] = entry;
        AsyncRegistryByMethod[declared] = entry;
        EnsureClientAsyncBridge();
        EnsureHostAsyncBridge();
        RegisterScopedHostPolicy(entry);

        return _harmony == null || Install(_harmony, entry);
    }

    /// <summary>
    /// ARCH-U13: Registers a frame-level hotkey or UI action that implicitly operates on
    /// <c>Find.Selector.SingleSelectedThing as Pawn</c> (e.g., <c>TryCastForSelectedPawn(SlotEnum, int tick)</c>).
    /// Encodes the client's selected <see cref="Pawn"/> inside <see cref="RelayCallEnvelope.Target"/> and runs
    /// the static or instance method inside an isolated <see cref="RemoteActionContext"/> on the Host.
    /// </summary>
    public static bool RegisterSelectedPawnSlotAction(
        MethodBase method,
        bool injectHostTicksGameLastArg = true,
        RelayMode mode = RelayMode.HostOnly)
    {
        ArgumentNullException.ThrowIfNull(method);
        method = method.GetDeclaredMember();
        string key = UniversalRelayCodec.BuildMethodKey(method);
        if (RegistryByKey.ContainsKey(key) || AsyncRegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(method)) return false;

        var entry = new RegisteredEntry
        {
            Key = key,
            Method = method,
            Mode = mode,
            BindSelectedPawnSelection = true,
            InjectHostTicksGameLastArg = injectHostTicksGameLastArg
        };
        return AddEntry(entry);
    }

    public static bool RegisterMapSelectedAction(
        MethodBase method,
        RelayMode mode = RelayMode.HostOnly)
    {
        ArgumentNullException.ThrowIfNull(method);
        method = method.GetDeclaredMember();
        string key = UniversalRelayCodec.BuildMethodKey(method);
        if (RegistryByKey.ContainsKey(key) || AsyncRegistryByKey.ContainsKey(key) || LocalEndpoints.ContainsKey(method)) return false;

        var entry = new RegisteredEntry
        {
            Key = key,
            Method = method,
            Mode = mode,
            BindMapSelection = true
        };
        return AddEntry(entry);
    }

    public static bool RegisterWindowAction(
        MethodInfo? method,
        RelayMode mode = RelayMode.HostOnly,
        Func<object?, object?[]?, bool>? callGuard = null)
    {
        if (method == null || method.IsStatic || method.IsAbstract || method.ContainsGenericParameters ||
            method.DeclaringType == null || !typeof(Window).IsAssignableFrom(method.DeclaringType))
        {
            return false;
        }

        if (!TryCollectWindowMethodFields(method, out var stateFields))
            return false;

        return Register(
            method,
            mode,
            customTargetEncoder: win => EncodeWindowReceiver(win, method.DeclaringType!, stateFields),
            customTargetResolver: val => ResolveWindowReceiver(val, method.DeclaringType!, stateFields),
            callGuard: callGuard,
            afterHostExecute: null,
            afterRemoteApply: (win, _) => RefreshBoundWindowOwnerThings(win, stateFields));
    }

    private static bool TryCollectWindowMethodFields(MethodInfo rootMethod, out FieldInfo[] fields)
    {
        fields = Array.Empty<FieldInfo>();
        var declRoot = rootMethod.DeclaringType;
        if (declRoot == null || rootMethod.GetMethodBody() == null)
            return false;

        var collected = new List<FieldInfo>();
        var seenFields = new HashSet<FieldInfo>();
        var visited = new HashSet<MethodBase> { rootMethod };
        var queue = new Queue<(MethodInfo Method, int Depth)>();
        queue.Enqueue((rootMethod, 0));

        while (queue.Count > 0)
        {
            var (curMethod, depth) = queue.Dequeue();
            if (curMethod.GetMethodBody() == null) continue;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(curMethod); }
            catch { return false; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if ((ins.opcode == OpCodes.Ldfld || ins.opcode == OpCodes.Ldflda) &&
                    ins.operand is FieldInfo fi &&
                    !fi.IsStatic &&
                    fi.DeclaringType != null &&
                    typeof(Window).IsAssignableFrom(fi.DeclaringType) &&
                    fi.DeclaringType != typeof(Window) &&
                    fi.DeclaringType.IsAssignableFrom(declRoot))
                {
                    if (!IsWireTypeSupported(fi.FieldType, isTarget: false))
                        return false;
                    if (seenFields.Add(fi))
                        collected.Add(fi);
                }
                else if (depth < 2 &&
                         (ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
                         ins.operand is MethodInfo helper &&
                         !helper.IsGenericMethod &&
                         helper.DeclaringType != null &&
                         typeof(Window).IsAssignableFrom(helper.DeclaringType) &&
                         helper.DeclaringType != typeof(Window) &&
                         helper.DeclaringType.IsAssignableFrom(declRoot) &&
                         visited.Add(helper))
                {
                    queue.Enqueue((helper, depth + 1));
                }
            }
        }

        if (collected.Count == 0)
            return false;

        fields = collected.ToArray();
        return true;
    }

    private static RelayArgValue EncodeWindowReceiver(object? window, Type declaredWindowType, FieldInfo[] stateFields)
    {
        if (window == null || !declaredWindowType.IsInstanceOfType(window))
            return RelayArgValue.NullValue;

        var runtimeType = window.GetType();
        if (runtimeType.IsAbstract || runtimeType.ContainsGenericParameters || string.IsNullOrEmpty(runtimeType.FullName))
            return RelayArgValue.NullValue;

        int mapId = Find.CurrentMap?.uniqueID ?? -1;
        var items = new RelayArgValue[1 + stateFields.Length];
        items[0] = RelayArgValue.FromString(runtimeType.FullName);
        for (int i = 0; i < stateFields.Length; i++)
        {
            object? val = stateFields[i].GetValue(window);
            if (val == null && !stateFields[i].FieldType.IsValueType && Nullable.GetUnderlyingType(stateFields[i].FieldType) == null)
            {
                // A required entity owner field (e.g. fuel Thing) being null must fail closed.
                if (typeof(Thing).IsAssignableFrom(stateFields[i].FieldType) ||
                    typeof(ThingComp).IsAssignableFrom(stateFields[i].FieldType) ||
                    typeof(WorldObject).IsAssignableFrom(stateFields[i].FieldType))
                {
                    return RelayArgValue.NullValue;
                }
            }
            if (!TryEncodeValue(val, out items[1 + i], ref mapId))
                return RelayArgValue.NullValue;
        }
        return RelayArgValue.FromList(typeof(string).FullName!, items);
    }

    private static object? ResolveWindowReceiver(RelayArgValue encoded, Type declaredWindowType, FieldInfo[] stateFields)
    {
        if (encoded.Kind != RelayArgKind.List || encoded.Items == null || encoded.Items.Length != 1 + stateFields.Length)
            return null;
        if (encoded.Items[0].Kind != RelayArgKind.String || string.IsNullOrEmpty(encoded.Items[0].StrA))
            return null;

        var runtimeType = ResolveType(encoded.Items[0].StrA, declaredWindowType);
        if (runtimeType == null || runtimeType.IsAbstract || runtimeType.ContainsGenericParameters ||
            !declaredWindowType.IsAssignableFrom(runtimeType))
        {
            return null;
        }

        int fallbackMapId = Find.CurrentMap?.uniqueID ?? -1;
        var decodedValues = new object?[stateFields.Length];
        for (int i = 0; i < stateFields.Length; i++)
        {
            var ft = stateFields[i].FieldType;
            if (!TryDecodeValue(encoded.Items[1 + i], ft, fallbackMapId, out decodedValues[i]))
                return null;
            if (decodedValues[i] == null &&
                (typeof(Thing).IsAssignableFrom(ft) ||
                 typeof(ThingComp).IsAssignableFrom(ft) ||
                 typeof(WorldObject).IsAssignableFrom(ft)))
            {
                return null;
            }
        }

        object dialog = RuntimeHelpers.GetUninitializedObject(runtimeType);
        for (int i = 0; i < stateFields.Length; i++)
            stateFields[i].SetValue(dialog, decodedValues[i]);
        return dialog;
    }

    private static void RefreshBoundWindowOwnerThings(object? window, FieldInfo[] stateFields)
    {
        if (window == null || !RimCoopSession.IsHost)
            return;

        for (int i = 0; i < stateFields.Length; i++)
        {
            object? val = stateFields[i].GetValue(window);
            Thing? owner = val as Thing ?? (val as ThingComp)?.parent;
            if (owner != null && owner is not Pawn && owner.Spawned && owner.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
        }
    }

    internal static bool RegisterDispatchOverride(MethodBase method, Func<object?, object?[]?, bool> dispatch)
    {
        if (!RegistryByMethod.TryGetValue(method.GetDeclaredMember(), out var entry) ||
            entry.TryDispatchOverride != null) return false;
        entry.TryDispatchOverride = dispatch;
        return true;
    }

    internal static bool RegisterClientIntercept(MethodBase method, Func<object?, object?[]?, Action, bool> intercept)
    {
        if (!RegistryByMethod.TryGetValue(method.GetDeclaredMember(), out var entry) ||
            entry.ClientIntercept != null) return false;
        entry.ClientIntercept = intercept;
        return true;
    }

    private static bool AddEntry(RegisteredEntry entry)
    {
        if (entry.Method.IsAbstract || entry.Method.ContainsGenericParameters) return false;
        RegistryByKey.Add(entry.Key, entry);
        RegistryByMethod.Add(entry.Method, entry);
        return _harmony == null || Install(_harmony, entry);
    }

    private static HarmonyMethod PrefixFor(RegisteredEntry entry) =>
        entry.Method is MethodInfo mi && mi.ReturnType == typeof(bool) ? SharedBoolPrefix : SharedPrefix;

    private static bool NeedsPostfix(RegisteredEntry entry) =>
        entry.Mode == RelayMode.HostAndBroadcast || entry.AfterHostExecute != null;

    private static bool Install(Harmony harmony, RegisteredEntry entry)
    {
        try
        {
            harmony.Patch(entry.Method, prefix: PrefixFor(entry), postfix: NeedsPostfix(entry) ? SharedPostfix : null);
            return true;
        }
        catch (Exception ex)
        {
            RegistryByKey.Remove(entry.Key);
            RegistryByMethod.Remove(entry.Method);
            FailedInstallAttempts++;
            Log.Warning($"[RimCoop.Relay] Failed to patch {entry.Key}: {ex.GetBaseException().Message}");
            return false;
        }
    }

    private static bool Install(Harmony harmony, AsyncServiceEntry entry)
    {
        try
        {
            harmony.Patch(entry.Method, prefix: SharedAsyncPrefix);
            return true;
        }
        catch (Exception ex)
        {
            AsyncRegistryByKey.Remove(entry.Key);
            AsyncRegistryByMethod.Remove(entry.Method);
            FailedInstallAttempts++;
            Log.Warning($"[RimCoop.Relay] Failed to patch async host service {entry.Key}: {ex.GetBaseException().Message}");
            return false;
        }
    }

    internal static Action<string, byte[]>? AsyncClientSendOverrideForTest;
    internal static Action<int, long, string, byte[]>? AsyncHostSendOverrideForTest;

    internal static void PumpAsyncExchange()
    {
        EnsureClientAsyncBridge();
        EnsureHostAsyncBridge();
        long now=Environment.TickCount64;
        AsyncExchange.Expire(RimCoopSession.HostEpoch,now);
        DrainLegacyHosts(now);
        DrainScopedHosts(now);
        AsyncExchange.Drain(RimCoopSession.HostEpoch,static (peer,epoch,data)=>
        {
            if (!RimCoopSession.IsHost || epoch != RimCoopSession.HostEpoch || !TryScopedReceipt(peer, out _)) return;
            if (AsyncHostSendOverrideForTest!=null) AsyncHostSendOverrideForTest(peer,epoch,ChannelAsyncRpcResp,data);
            else CommandSessionBridge.SendCustomModToPeer(peer,epoch,ChannelAsyncRpcResp,data);
        });
        ScopedAsync.PumpOnMainThread(now);
        DrainScopedCalls(now);
    }
    internal static void ResetAsyncExchange()
    {
        AsyncExchange.Reset(); ScopedAsync.DisconnectClient(); ScopedAsync.ResetHost();
        ScopedHostAwaits.Clear(); LegacyHostCompletions.Clear(); LegacyHostResults.Clear(); LegacyHostResultAge.Clear();
        lock (ScopedGate) LastScopedReceipts.Clear();
        ScopedInvocation[] stale;
        lock (ScopedGate) { stale=ScopedClientCalls.Values.ToArray(); ScopedClientCalls.Clear(); }
        // Existing Task<T> APIs cannot surface a new exception type without breaking their callers: default means no result.
        foreach (var call in stale) CompleteAsyncTcs(call.Entry,call.Tcs,call.Entry.DefaultResult);
        ResetScopedClientIdentity();
    }
    private static void CompleteAsyncTcs(AsyncServiceEntry entry,object tcs,object? value)
    {
        try { entry.TcsTrySetResultMethod.Invoke(tcs,new[]{value}); }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization,"UniversalActionRelay.AsyncCompletion",ex); }
    }
    private static bool AsyncHostService_Prefix(MethodBase __originalMethod,object? __instance,object?[]? __args,ref object? __result)
    {
        if (Scribe.mode!=LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror ||
            RimCoopSession.IsHost || !AsyncRegistryByMethod.TryGetValue(__originalMethod,out var entry)) return true; // Host and single player run the original.
        object tcs=Activator.CreateInstance(entry.TcsType,TaskCreationOptions.RunContinuationsAsynchronously)!;
        __result=entry.TcsTaskProp.GetValue(tcs);
        EnsureClientAsyncBridge(); EnsureHostAsyncBridge();
        if (CoopPresenceManager.IsLocalSpectator || !MirrorWorldBootstrap.IsMirrorWorldReady)
        {
            CompleteAsyncTcs(entry,tcs,entry.DefaultResult);
            return false;
        }
        if (!CurrentScopedClientSession().IsValid ||
            !TryBuildEnvelopeCore(entry.Key,entry.Method,RelayMode.HostOnly,false,false,entry.CustomTargetEncoder,entry.CustomArgEncoder,
                entry.CallGuard,__instance,__args,out var env,out int mapId))
        {
            CompleteAsyncTcs(entry,tcs,entry.DefaultResult);
            return false;
        }
        BeginScopedAsyncCall(entry,tcs,env,mapId);
        return false;
    }

    private static int NextScopedSlotLocked()
    {
        for (int attempts=0;attempts<=MaxPendingAsyncRpc;attempts++)
        {
            _scopedSlotSequence=_scopedSlotSequence==int.MaxValue?1:_scopedSlotSequence+1;
            if (!ScopedClientCalls.ContainsKey(_scopedSlotSequence)) return _scopedSlotSequence;
        }
        return 0;
    }

    private static AsyncServiceCall? BeginScopedAsyncCall(AsyncServiceEntry entry,object tcs,RelayCallEnvelope env,int mapId,Guid? nonce=null)
    {
        EnsureClientAsyncBridge();
        lock (ScopedGate)
        {
            if (ScopedClientCalls.Count>=MaxPendingAsyncRpc) { CompleteAsyncTcs(entry,tcs,entry.DefaultResult); return null; }
            byte[] payload;
            try { payload=EncodeScopedRequest(entry,env,mapId); }
            catch { CompleteAsyncTcs(entry,tcs,entry.DefaultResult); return null; }
            var current=CurrentScopedClientSession();
            if (!current.IsValid) { CompleteAsyncTcs(entry,tcs,entry.DefaultResult); return null; }
            var network=ScopedAsync.BeginOnMainThread(ScopedServiceId(entry),payload,entry.HostPolicy!.Mutating,Environment.TickCount64,nonce);
            if (network.RequestNonce==Guid.Empty || network.RequestId<=0)
            {
                CompleteAsyncTcs(entry,tcs,entry.DefaultResult);
                return null;
            }
            var session=new AsyncClientSession(current.Epoch,current.Peer,current.Generation,current.Run);
            if (ScopedClientCalls.TryGetValue(network.RequestId,out var existing) && existing.Network.RequestNonce==network.RequestNonce)
            {
                if (!ReferenceEquals(existing.Entry,entry) || existing.Version!=entry.FrozenVersion)
                { CompleteAsyncTcs(entry,tcs,entry.DefaultResult); return null; }
                int slot=NextScopedSlotLocked();
                if (slot==0 || !ReferenceEquals(existing.Entry,entry) || existing.MapId!=mapId ||
                    existing.Version!=entry.FrozenVersion || existing.Session!=session || existing.Network.Task.IsCompleted)
                { CompleteAsyncTcs(entry,tcs,entry.DefaultResult); return null; }
                ScopedClientCalls.Add(slot,new(entry,tcs,env,network,entry.FrozenVersion,mapId,session,existing.CreatedMs,slot));
                return network;
            }
            ScopedClientCalls.Add(network.RequestId,new(entry,tcs,env,network,entry.FrozenVersion,mapId,session,Environment.TickCount64,network.RequestId));
            return network;
        }
    }
    private static void DrainScopedCalls(long now)
    {
        ScopedInvocation[] completed;
        lock (ScopedGate) completed=ScopedClientCalls.Values.ToArray();
        foreach (var call in completed)
        {
            var currentSession=CurrentScopedClientSession();
            if (!call.Network.Task.IsCompleted && now-call.CreatedMs<AsyncRpcTimeoutMs &&
                new AsyncClientSession(currentSession.Epoch,currentSession.Peer,currentSession.Generation,currentSession.Run)==call.Session) continue;
            bool removed;
            lock (ScopedGate) removed=ScopedClientCalls.Remove(call.Slot);
            if (removed)
            {
                if (!call.Network.Task.IsCompleted) ScopedAsync.CancelOnMainThread(call.Network);
                DrainOneScopedCompletion(call.Entry,call.Tcs,call.Network,call.Version,call.MapId,call.Session);
            }
        }
    }
    private static void DrainOneScopedCompletion(AsyncServiceEntry entry,object tcs,AsyncServiceCall call,string version,int mapId,AsyncClientSession session)
    {
        EnsureClientAsyncBridge();
        object? value=entry.DefaultResult;
        try
        {
            if (call.Task.IsCompletedSuccessfully && call.Task.Result.Outcome==AsyncServiceOutcome.Success && version==entry.FrozenVersion &&
                session==ScopedAsync.ClientSession() && UniversalRelayCodec.TryDecodeAsyncResponse(call.Task.Result.Data,out var response) &&
                response.Success && response.RequestId==call.RequestId)
            {
                if (response.Result.Kind==RelayArgKind.Null) value=entry.DefaultResult;
                else if (entry.ResultResolver!=null) value=entry.ResultResolver(response.Result);
                else if (TryDecodeValue(response.Result,entry.ResultType,mapId,out var result)) value=result;
            }
        }
        catch { value=entry.DefaultResult; }
        CompleteAsyncTcs(entry,tcs,value);
    }
    internal static bool CancelScopedAsyncCallForTest(int requestId)
    {
        ScopedInvocation? call;
        lock (ScopedGate)
            call = ScopedClientCalls.Values.FirstOrDefault(candidate => candidate.Network.RequestId == requestId);
        if (call == null) return false;
        AsyncClientSession session = ScopedAsync.ClientSession();
        if (session != call.Session) return false;
        // This test hook cancels the selected caller, not another caller sharing the execution.
        if (!ScopedAsync.CancelOnMainThread(call.Network)) return false;
        DrainScopedCalls(Environment.TickCount64);
        return true;
    }

    internal static Task<int> InstallLegacyClientPendingForTest(int requestId, MethodInfo method, long epoch)
    {
        if (!AsyncRegistryByKey.TryGetValue(UniversalRelayCodec.BuildMethodKey(method),out var entry) || entry.ResultType!=typeof(int))
            throw new InvalidOperationException("Invalid legacy test service.");
        if (AsyncExchange.Take(requestId,epoch,Environment.TickCount64)!=null) throw new InvalidOperationException("Duplicate legacy request ID.");
        var pending=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!AsyncExchange.TryAdd(requestId,new AsyncPending(entry,pending),epoch,Environment.TickCount64)) throw new InvalidOperationException("Invalid legacy request ID.");
        return pending.Task;
    }

    internal static void ResetAsyncSessionForTest() => ResetAsyncExchange();

    internal static bool RegisterScopedReflectionService(Type declaringType,string methodName,bool mutatesWorld=true)
    {
        EnsureClientAsyncBridge();
        EnsureHostAsyncBridge();
        var method=declaringType.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static)
            .Where(m=>m.Name==methodName&&!m.ContainsGenericParameters&&m.ReturnType.IsGenericType&&m.ReturnType.GetGenericTypeDefinition()==typeof(Task<>)).ToArray();
        return method.Length==1 && RegisterAsyncHostService(method[0],mutatesWorld:mutatesWorld);
    }
    private static void EntryAuthorizedService(AsyncServiceEntry entry)
    {
        entry.HostPolicy=new AsyncServiceRegistration(entry.MutatesWorld?AsyncServiceOwnership.HostMutation:AsyncServiceOwnership.HostReadOnly,
            static (_,_)=>Task.FromResult(ImmutableServiceResult.Unknown()),(byte)PeerPermissions.Control,
            Mutating:entry.MutatesWorld,MayIncurCost:true,ExecuteOnMainThread:true) { ResultForRequest = ScopedResultForRequest, MainThreadDispatch = DispatchScopedAsyncService };
    }
    private static void RegisterScopedHostPolicy(AsyncServiceEntry entry)
    {
        if (string.IsNullOrEmpty(entry.FrozenVersion)) entry.FrozenVersion=FreezeScopedVersion(entry);
        if (entry.HostPolicy==null) EntryAuthorizedService(entry);
        ScopedAsync.RegisterHostService(ScopedServiceId(entry),entry.HostPolicy!);
    }
    private static bool ValidScopedRequest(ImmutableServiceRequest request,AsyncServiceEntry entry)
    {
        EnsureHostAsyncBridge();
        return RimCoopSession.IsHost && !string.IsNullOrEmpty(entry.FrozenVersion) && request.Session.HostEpoch==ScopedAsync.HostEpoch() && request.Session.HostEpoch>0 &&
            (!entry.MutatesWorld || request.Mutating) && ScopedAsync.CurrentPeer(request.Caller) && ScopedAsync.Authorize(request.Caller,entry.HostPolicy!);
    }
    // Shared authoritative host resolution, authorization, target-identity re-validation,
    // and result encoding core used by both scoped AsyncServiceWire and legacy ChannelAsyncRpcReq/Resp.
    private static bool TryResolveAuthorizedAsyncHostCall(
        int peerId,
        AsyncConnectionReceipt caller,
        AsyncServiceEntry entry,
        RelayCallEnvelope call,
        int mapId,
        out object? target,
        out object?[] args)
    {
        target = null;
        args = Array.Empty<object?>();
        if (call.Mode != RelayMode.HostOnly || entry.HostPolicy == null)
            return false;
        if (!TryResolveCallTargetAndArgs(entry.Method, call, mapId, entry.CustomTargetResolver,
                entry.CustomArgResolver, entry.CallGuard, false, out target, out args))
            return false;
        return ScopedAsync.Authorize(caller, entry.HostPolicy) &&
               MirrorInteractionGuard.CanPeerInvokeRelayMethodOnHost(peerId, entry.Method, target, args);
    }

    private static bool TryValidateCompletedAsyncHostTarget(
        int peerId,
        AsyncConnectionReceipt caller,
        AsyncServiceEntry entry,
        RelayCallEnvelope call,
        int mapId,
        object? originalTarget)
    {
        return TryResolveAuthorizedAsyncHostCall(peerId, caller, entry, call, mapId, out object? currentTarget, out _) &&
               ReferenceEquals(originalTarget, currentTarget);
    }

    private static bool TryEncodeCompletedAsyncTaskValue(
        AsyncServiceEntry entry,
        Task task,
        out RelayArgValue encoded)
    {
        encoded = RelayArgValue.NullValue;
        if (!task.IsCompletedSuccessfully)
            return false;
        try
        {
            object? raw = entry.TaskResultProp.GetValue(task);
            if (raw == null)
                return true;
            if (entry.ResultEncoder != null)
            {
                encoded = entry.ResultEncoder(raw);
                return true;
            }
            int resultMapId = -1;
            return TryEncodeValue(raw, out encoded, ref resultMapId);
        }
        catch
        {
            encoded = RelayArgValue.NullValue;
            return false;
        }
    }

    private static (bool Accepted, Task<ImmutableServiceResult>? Result) DispatchScopedAsyncService(ImmutableServiceRequest request, CancellationToken token)
    {
        TaskCompletionSource<ImmutableServiceResult>? completion = null;
        try
        {
            var entry = AsyncRegistryByKey.Values.FirstOrDefault(candidate => ScopedServiceId(candidate) == request.ServiceId);
            if (entry == null) return (false, null);
            if (!ValidScopedRequest(request, entry) || token.IsCancellationRequested || ScopedHostAwaits.Count >= MaxPendingAsyncRpc)
                return (false, null);
            if (!TryDecodeScopedRequest(request.CopyPayload(), entry, out var call, out int mapId))
                return (false, null);
            // World/Map resolution and target invocation occur before any continuation is exposed to a worker.
            if (!TryResolveAuthorizedAsyncHostCall(request.Caller.PeerId, request.Caller, entry, call, mapId, out object? target, out object?[] args) ||
                !ValidScopedRequest(request, entry) || token.IsCancellationRequested)
                return (false, null);
            using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(request.Caller.PeerId);
            if (entry.Method.Invoke(target, args) is not Task task) return (true, Task.FromResult(ImmutableServiceResult.Unknown()));
            ObserveScopedHostTask(task);
            if (task.IsCompleted)
                return (true, Task.FromResult(ValidScopedHostCompletion(new(entry, request, request.RequestNonce, task, 0, token, target))
                    ? EncodeScopedHostResult(entry, task, request) : ImmutableServiceResult.Unknown()));
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ScopedHostAwaits.Add(new(entry, request, request.RequestNonce, task, Environment.TickCount64, token, target, completion));
            return (true, completion.Task);
        }
        catch
        {
            completion?.TrySetResult(ImmutableServiceResult.Unknown());
            return (true, Task.FromResult(ImmutableServiceResult.Unknown()));
        }
    }
    private static void ObserveScopedHostTask(Task task)
    {
        _ = task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static bool ValidScopedHostCompletion(ScopedHostCompletion pending)
    {
        try
        {
            if (!pending.Task.IsCompletedSuccessfully || !ValidScopedRequest(pending.Input, pending.Entry) ||
                pending.Nonce != pending.Input.RequestNonce ||
                !TryDecodeScopedRequest(pending.Input.CopyPayload(), pending.Entry, out var call, out int mapId))
                return false;
            return TryValidateCompletedAsyncHostTarget(
                pending.Input.Caller.PeerId,
                pending.Input.Caller,
                pending.Entry,
                call,
                mapId,
                pending.Target);
        }
        catch { return false; }
    }

    private static ImmutableServiceResult EncodeScopedHostResult(AsyncServiceEntry entry, Task task, ImmutableServiceRequest request) =>
        TryEncodeCompletedAsyncTaskValue(entry, task, out var value)
            ? ImmutableServiceResult.Success(UniversalRelayCodec.EncodeAsyncResponse(new(request.RequestId, true, value)))
            : ImmutableServiceResult.Unknown();
    private static byte[] ScopedResultForRequest(byte[] data,int requestId)
    {
        if (!UniversalRelayCodec.TryDecodeAsyncResponse(data, out var response)) throw new InvalidDataException("Invalid scoped service result.");
        return UniversalRelayCodec.EncodeAsyncResponse(response with { RequestId=requestId });
    }
    private static void DrainScopedHosts(long now)
    {
        EnsureHostAsyncBridge();
        foreach (var pending in ScopedHostAwaits.ToArray())
        {
            bool disconnected=!ScopedAsync.CurrentPeer(pending.Input.Caller);
            if (!pending.Token.IsCancellationRequested && !disconnected && !pending.Task.IsCompleted && now-pending.CreatedMs<AsyncRpcTimeoutMs) continue;
            ScopedHostAwaits.Remove(pending);
            bool valid = !pending.Token.IsCancellationRequested && !disconnected && ValidScopedHostCompletion(pending);
            var result = valid ? EncodeScopedHostResult(pending.Entry, pending.Task, pending.Input) : ImmutableServiceResult.Unknown();
            // The worker continuation in the dispatcher receives only this frozen result.
            pending.Completion?.TrySetResult(result);
            // This completion remains associated with its original pending execution.
        }
    }
    private readonly record struct LegacyRequestKey(int PeerId, int RequestId);
    private sealed record LegacyHostCompletion(int PeerId,long Epoch,int RequestId,AsyncServiceEntry Entry,Task Task,long Created,AsyncConnectionReceipt Caller,object? Target,int MapId,RelayCallEnvelope Call,string Business);
    private sealed record LegacyHostResult(AsyncConnectionReceipt Caller,long Epoch,string Business,byte[] Response,long Created);
    private static readonly List<LegacyHostCompletion> LegacyHostCompletions=new();
    private static readonly Dictionary<LegacyRequestKey,LegacyHostResult> LegacyHostResults=new();
    private static readonly Queue<LegacyRequestKey> LegacyHostResultAge=new();
    internal static void HandleAsyncRpcRequestOnHost(int peerId,CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || packet.HostEpoch!=RimCoopSession.HostEpoch || packet.HostEpoch<=0) return;
        if (!UniversalRelayCodec.TryDecodeAsyncRequest(packet.Data,out var request)) return;
        EnsureHostAsyncBridge();
        PruneLegacyResults(Environment.TickCount64);
        if (!TryScopedReceipt(peerId,out var caller) || !AsyncRegistryByKey.TryGetValue(request.Call.MethodKey,out var entry) ||
            entry.HostPolicy==null || !ScopedAsync.Authorize(caller,entry.HostPolicy))
        {
            EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId);
            return;
        }
        string business=Convert.ToHexString(SHA256.HashData(packet.Data));
        var key=new LegacyRequestKey(peerId,request.RequestId);
        if (LegacyHostResults.TryGetValue(key,out var completed))
        {
            // A new connection/epoch may not inherit an old success. The old protocol has
            // no nonce, so an id collision is failed closed instead of executing a replay.
            if (completed.Caller==caller && completed.Epoch==packet.HostEpoch && completed.Business==business)
                AsyncExchange.Enqueue(peerId,packet.HostEpoch,(byte[])completed.Response.Clone());
            else EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId);
            return;
        }
        var pending=LegacyHostCompletions.FirstOrDefault(call=>call.PeerId==peerId && call.RequestId==request.RequestId);
        if (pending!=null)
        {
            if (pending.Caller!=caller || pending.Epoch!=packet.HostEpoch || pending.Business!=business)
                EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId);
            return;
        }
        // Admission is bounded before user code is invoked, including synchronously completed tasks.
        if (LegacyHostCompletions.Count>=MaxPendingAsyncRpc)
        {
            EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId);
            return;
        }
        if (!TryResolveAuthorizedAsyncHostCall(peerId, caller, entry, request.Call, request.MapId, out object? target, out object?[] args))
        {
            EnqueueAsyncFailure(peerId, packet.HostEpoch, request.RequestId);
            return;
        }
        Task? task;
        try { task=entry.Method.Invoke(target,args) as Task; }
        catch { task=null; }
        if (task==null) { EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId); return; }
        ObserveScopedHostTask(task);
        try
        {
            if (task.IsCompleted)
            {
                EnqueueLegacyResult(task,entry,peerId,packet.HostEpoch,request.RequestId,caller,target,request.MapId,request.Call,business);
                return;
            }
            LegacyHostCompletions.Add(new(peerId,packet.HostEpoch,request.RequestId,entry,task,
                Environment.TickCount64,caller,target,request.MapId,request.Call,business));
        }
        catch { EnqueueAsyncFailure(peerId,packet.HostEpoch,request.RequestId); }
    }
    private static void DrainLegacyHosts(long now)
    {
        PruneLegacyResults(now);
        foreach (var call in LegacyHostCompletions.ToArray())
        {
            bool revoked=call.Epoch!=RimCoopSession.HostEpoch || !TryScopedReceipt(call.PeerId,out var revokedPeer) || revokedPeer!=call.Caller;
            if (!revoked && !call.Task.IsCompleted && now-call.Created<AsyncRpcTimeoutMs) continue;
            LegacyHostCompletions.Remove(call);
            if (!revoked)
                EnqueueLegacyResult(call.Task,call.Entry,call.PeerId,call.Epoch,call.RequestId,call.Caller,call.Target,call.MapId,call.Call,call.Business);
        }
    }
    private static void EnqueueLegacyResult(Task task,AsyncServiceEntry entry,int peerId,long epoch,int requestId,
        AsyncConnectionReceipt caller,object? target,int mapId,RelayCallEnvelope original,string business)
    {
        // The old packet format is unchanged, but late results recheck the authenticated
        // receipt, target identity, permission and epoch before entering bounded history.
        if (!RimCoopSession.IsHost || epoch!=RimCoopSession.HostEpoch || !TryScopedReceipt(peerId,out var receipt) ||
            caller!=receipt || entry.HostPolicy is not { } policy || !ScopedAsync.Authorize(receipt,policy) ||
            original.Mode!=RelayMode.HostOnly) return;
        byte[] response = UniversalRelayCodec.EncodeAsyncResponse(new(requestId, false, RelayArgValue.NullValue));
        try
        {
            if (task.IsCompletedSuccessfully &&
                epoch == RimCoopSession.HostEpoch &&
                TryValidateCompletedAsyncHostTarget(peerId, receipt, entry, original, mapId, target) &&
                TryEncodeCompletedAsyncTaskValue(entry, task, out var result))
            {
                response = UniversalRelayCodec.EncodeAsyncResponse(new(requestId, true, result));
            }
        }
        catch { response = UniversalRelayCodec.EncodeAsyncResponse(new(requestId, false, RelayArgValue.NullValue)); }
        var key=new LegacyRequestKey(peerId,requestId);
        if (LegacyHostResults.TryAdd(key,new(caller,epoch,business,(byte[])response.Clone(),Environment.TickCount64)))
            LegacyHostResultAge.Enqueue(key);
        PruneLegacyResults(Environment.TickCount64);
        AsyncExchange.Enqueue(peerId,epoch,response);
    }
    private static void PruneLegacyResults(long now)
    {
        while (LegacyHostResultAge.TryPeek(out var key) &&
            (!LegacyHostResults.TryGetValue(key,out var old) || LegacyHostResults.Count>MaxPendingAsyncRpc ||
                now-old.Created>=AsyncRpcTimeoutMs))
        {
            LegacyHostResultAge.Dequeue();
            LegacyHostResults.Remove(key);
        }
    }
    private static void EnqueueAsyncFailure(int peerId,long epoch,int requestId) =>
        AsyncExchange.Enqueue(peerId,epoch,UniversalRelayCodec.EncodeAsyncResponse(new(requestId,false,RelayArgValue.NullValue)));
    internal static void HandleAsyncRpcResponseOnClient(CustomModSyncPayload packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || packet.HostEpoch!=RimCoopSession.HostEpoch) return;
        if (!UniversalRelayCodec.TryDecodeAsyncResponse(packet.Data,out var response)) return;
        if (AsyncExchange.Take(response.RequestId,packet.HostEpoch,Environment.TickCount64) is not { } pending) return;
        object? value=pending.Entry.DefaultResult;
        try
        {
            if (response.Success)
            {
                if (response.Result.Kind==RelayArgKind.Null) value=pending.Entry.DefaultResult;
                else if (pending.Entry.ResultResolver!=null) value=pending.Entry.ResultResolver(response.Result);
                else if (TryDecodeValue(response.Result,pending.Entry.ResultType,Find.CurrentMap?.uniqueID??-1,out var result)) value=result;
            }
        }
        finally { CompleteAsyncTcs(pending.Entry,pending.Tcs,value); }
    }

    // Local UI / service methods that cannot be expressed as a portable call envelope.
    // The shared hooks own role checks, suppression, type checks and deduplication.
    // Adapters only convert arguments to/from existing channels. These methods never
    // enter RegistryByKey and cannot be invoked via an incoming relay envelope.
    private sealed record LocalEndpoint(Func<object?, object?[], object?>? Capture,
        Action<object?, object?[]>? Observe, bool Host, bool Suppress);
    private static readonly Dictionary<MethodBase, LocalEndpoint> LocalEndpoints = new();

    internal static bool SuppressMirrorService(MethodInfo? method) =>
        RegisterLocal(method, new(null, null, false, true));

    internal static bool CaptureMirrorInput(MethodInfo? method, Func<object?, object?[], object?> capture) =>
        RegisterLocal(method, new(capture, null, false, false));

    internal static bool ObserveCall(MethodInfo? method, bool onHost, Action<object?, object?[]> observe) =>
        RegisterLocal(method, new(null, observe, onHost, false));

    private static bool RegisterLocal(MethodInfo? method, LocalEndpoint endpoint)
    {
        if (_harmony == null || method == null || method.IsAbstract || method.ContainsGenericParameters) return false;
        var declared = method.GetDeclaredMember();
        if (RegistryByMethod.ContainsKey(declared) || AsyncRegistryByMethod.ContainsKey(declared) || !LocalEndpoints.TryAdd(declared, endpoint)) return false;
        try
        {
            if (endpoint.Observe != null)
                _harmony.Patch(declared, postfix: new HarmonyMethod(typeof(UniversalActionRelay), nameof(ObserveLocal)));
            else
            {
                string handler = endpoint.Suppress ? nameof(AllowLocalService) :
                    method.ReturnType == typeof(void) || method.ReturnType.IsValueType
                    ? nameof(CaptureLocal) : nameof(CaptureLocalResult);
                _harmony.Patch(declared, prefix: new HarmonyMethod(typeof(UniversalActionRelay), handler)
                {
                    priority = Priority.First
                });
            }
            return true;
        }
        catch (Exception ex)
        {
            LocalEndpoints.Remove(declared);
            Log.Warning($"[RimCoop.Relay] Could not register {declared}: {ex.Message}");
            return false;
        }
    }

    private static bool AllowLocalService() => !MirrorWorldBootstrap.IsCurrentGameMirror;

    private static bool CaptureLocal(MethodBase __originalMethod, object? __instance, object?[] __args)
    {
        object? unused = null;
        return CaptureLocalResult(__originalMethod, __instance, __args, ref unused);
    }

    private static bool CaptureLocalResult(MethodBase __originalMethod, object? __instance, object?[] __args, ref object? __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote ||
            Scribe.mode != LoadSaveMode.Inactive) return true;
        var endpoint = LocalEndpoints[__originalMethod];
        __result = endpoint.Capture!(__instance, __args);
        return false;
    }

    private static void ObserveLocal(MethodBase __originalMethod, object? __instance, object?[] __args, bool __runOriginal)
    {
        if (!__runOriginal || MirrorSyncRuntime.IsApplyingRemote || Scribe.mode != LoadSaveMode.Inactive) return;
        var endpoint = LocalEndpoints[__originalMethod];
        if (endpoint.Host ? ColonyStateSync.CanBroadcastFromHost : MirrorWorldBootstrap.IsMirrorWorldReady)
            endpoint.Observe!(__instance, __args);
    }

    // ==================== Unified Harmony Interceptors ====================

    private static bool Universal_Prefix(MethodBase __originalMethod, object? __instance, object?[]? __args, out bool __state) =>
        Intercept(__originalMethod, __instance, __args, out __state, out _);

    private static bool Universal_BoolPrefix(MethodBase __originalMethod, object? __instance, object?[]? __args, ref bool __result, out bool __state)
    {
        bool run = Intercept(__originalMethod, __instance, __args, out __state, out bool submitted);
        if (!run) __result = submitted;
        return run;
    }

    [ThreadStatic] internal static bool LastClientSubmitSucceeded;

    internal static bool ShouldSuppressMirrorBackgroundRelayMutation(
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isRunningMirrorModComponentUpdate,
        bool isApplyingRemote,
        LoadSaveMode scribeMode)
    {
        if (scribeMode != LoadSaveMode.Inactive || isApplyingRemote)
            return false;
        if (isMirrorLoading)
            return true;
        if (isCurrentGameMirror && isRunningMirrorModComponentUpdate)
            return true;
        return false;
    }

    private static bool Intercept(MethodBase method, object? instance, object?[]? args, out bool broadcast, out bool submitted)
    {
        broadcast = submitted = false;
        LastClientSubmitSucceeded = false;
        if (Scribe.mode != LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote ||
            !RegistryByMethod.TryGetValue(method, out var entry))
            return true;

        // R624: Suppress post-Scribe client LoadedGame/FinalizeInit hooks (e.g. AllowTool setting local HugsLib
        // default HaulingUrgent work priority while IsMirrorWorldLoading == true before IsCurrentGameMirror binds)
        // and background Mirror ModComponentUpdate loops from either mutating client state locally or dispatching RPCs.
        if (ShouldSuppressMirrorBackgroundRelayMutation(
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorClientPatches.IsRunningMirrorModComponentUpdate,
                MirrorSyncRuntime.IsApplyingRemote,
                Scribe.mode))
        {
            return false;
        }

        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            broadcast = entry.CallGuard == null || entry.CallGuard(instance, args);
            return true;
        }

        if (entry.ClientIntercept != null && !ConfirmClientCall(entry, instance, args))
            return false;
        submitted = SubmitClientCall(entry, instance, args);
        return false;
    }

    private static bool ConfirmClientCall(RegisteredEntry entry, object? instance, object?[]? args) =>
        entry.ClientIntercept!(instance, args, () => SubmitClientCall(entry, instance, args));

    private static bool SubmitClientCall(RegisteredEntry entry, object? instance, object?[]? args)
    {
        LastClientSubmitSucceeded = false;
        if (!TryBuildEnvelope(entry, instance, args, out var env, out int mapId)) return false;
        bool sent = ColonyStateSync.SendClientStateAction(mapId, ColonyStateActionKind.UniversalMethodRelay,
            0, (int)entry.Mode, string.Empty, UniversalRelayCodec.EncodeEnvelopeToBase64(env));
        LastClientSubmitSucceeded = sent;
        return sent;
    }

    // Harmony still runs postfixes when a different prefix skips the original.
    // Propagate the outer call's outcome to dispatch so the fallback echo is also suppressed.
    [ThreadStatic] private static MethodBase? _dispatchMethod;
    [ThreadStatic] private static bool _dispatchCancelled;

    private static bool InvokeRegistered(RegisteredEntry entry, object? target, object?[] args)
    {
        var previous = (_dispatchMethod, _dispatchCancelled);
        _dispatchMethod = entry.Method;
        _dispatchCancelled = false;
        try
        {
            entry.Method.Invoke(target, args);
            return !_dispatchCancelled;
        }
        finally
        {
            (_dispatchMethod, _dispatchCancelled) = previous;
        }
    }

    private static void Universal_Postfix(MethodBase __originalMethod, object? __instance, object?[]? __args, bool __state, bool __runOriginal)
    {
        if (_dispatchMethod == __originalMethod) _dispatchCancelled = !__runOriginal;
        if (!__runOriginal) return;
        if (Scribe.mode != LoadSaveMode.Inactive)
            return;
        if (!RegistryByMethod.TryGetValue(__originalMethod, out var entry))
            return;

        if (entry.AfterHostExecute != null && RimCoopSession.IsHost)
            entry.AfterHostExecute(__instance, __args);

        if (!__state || MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost || entry.Mode != RelayMode.HostAndBroadcast)
            return;

        if (!TryBuildEnvelope(entry, __instance, __args, out var env, out int mapId, skipCallGuard: true))
            return;

        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch, mapId, 0, ColonyStateActionKind.UniversalMethodRelay, 0, (int)entry.Mode, string.Empty, b64));
    }

    // ==================== Authoritative Dispatch ====================

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        if (act.Kind != ColonyStateActionKind.UniversalMethodRelay) return false;
        if (!UniversalRelayCodec.TryDecodeEnvelopeFromBase64(act.XmlPayload, out var env))
            return false;
        if (!RegistryByKey.TryGetValue(env.MethodKey, out var entry))
            return false;
        if (!isHost && entry.Mode != RelayMode.HostAndBroadcast)
            return true;

        Thing? contextSelectedThing = null;
        Map? contextMap = null;
        bool requiresSelectionContext = false;
        if (entry.BindSelectedPawnSelection)
        {
            if (!TryDecodeValue(env.Target, typeof(Pawn), act.MapId, out var decodedPawn) ||
                decodedPawn is not Pawn p || !p.Spawned || p.Map == null)
                return false;
            contextSelectedThing = p;
            contextMap = p.Map;
            requiresSelectionContext = true;
        }
        else if (entry.BindMapSelection)
        {
            if (env.Target.Kind == RelayArgKind.Thing)
            {
                if (!TryDecodeValue(env.Target, typeof(Thing), act.MapId, out var decodedThing) ||
                    decodedThing is not Thing t || !t.Spawned || t.Map == null)
                    return false;
                contextSelectedThing = t;
                contextMap = t.Map;
                requiresSelectionContext = true;
            }
            else if (act.MapId >= 0)
            {
                contextMap = EntityLookup.FindMap(act.MapId);
            }
        }

        if (!TryResolveCallTargetAndArgs(
                entry.Method,
                env,
                act.MapId,
                entry.CustomTargetResolver,
                entry.CustomArgResolver,
                entry.CallGuard,
                entry.InjectHostTicksGameLastArg,
                out object? target,
                out object?[] resolvedArgs))
            return false;
        if (isHost && sourcePeerId > 0 &&
            !MirrorInteractionGuard.CanPeerInvokeRelayMethodOnHost(sourcePeerId, entry.Method, target, resolvedArgs))
        {
            return false;
        }

        try
        {
            object[]? ctxSelection = contextSelectedThing != null
                ? new object[] { contextSelectedThing }
                : (entry.BindMapSelection && contextMap != null ? Array.Empty<object>() : null);
            using var ctx = ctxSelection != null && contextMap != null
                ? RemoteActionContext.Enter(contextMap, ctxSelection) : null;
            if (requiresSelectionContext && ctx == null) return false;
            using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(isHost ? sourcePeerId : 0);
            if (isHost && sourcePeerId > 0)
                ColonyStateSync.TrackPendingRemoteWorldTradeFromAction(target, resolvedArgs, sourcePeerId);
            if (entry.TryDispatchOverride?.Invoke(target, resolvedArgs) != true &&
                !InvokeRegistered(entry, target, resolvedArgs))
                return false;
            entry.AfterRemoteApply?.Invoke(target, resolvedArgs);
            if (isHost)
            {
                if (target is Caravan_PathFollower && entry.Method.Name == "set_Paused")
                {
                    MirrorSyncRuntime.HostPublisher.NotifyWorldMovementChanged();
                }
                else if (env.Target.Kind is RelayArgKind.WorldObject or RelayArgKind.WorldObjectTracker or RelayArgKind.WorldObjectComp)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                }
                else if (target is MapComponent mapPart && mapPart.map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(mapPart.map, MapSubstateKind.ModComponents);
                }
                else if (target is GameComponent or WorldComponent)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.ModComponents);
                }
                else if (target is Zone targetZone && targetZone.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(targetZone.Map, MapSubstateKind.Zones);
                }
                else if (target is Thing targetThing && targetThing is not Pawn && targetThing.Spawned && targetThing.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(targetThing, targetThing.Map);
                }
                else if (target is ThingComp targetComp &&
                         targetComp.parent is { Spawned: true, Map: not null } compParent &&
                         compParent is not Pawn)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(compParent, compParent.Map);
                }
                else if (contextSelectedThing != null && contextSelectedThing is not Pawn && contextSelectedThing.Spawned && contextSelectedThing.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(contextSelectedThing, contextSelectedThing.Map);
                }
                else
                {
                    NotifyThingSubObjectOwnerRefreshed(env, act.MapId);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Relay] Invoke failed for {entry.Key}: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
    }

    // ==================== Generic Value Encoder / Resolver ====================

    private static bool TryBuildEnvelope(
        RegisteredEntry entry, object? instance, object?[]? args, out RelayCallEnvelope env, out int mapId, bool skipCallGuard = false) =>
        TryBuildEnvelopeCore(
            entry.Key,
            entry.Method,
            entry.Mode,
            entry.BindSelectedPawnSelection,
            entry.BindMapSelection,
            entry.CustomTargetEncoder,
            entry.CustomArgEncoder,
            skipCallGuard ? null : entry.CallGuard,
            instance,
            args,
            out env,
            out mapId);

    private static bool TryBuildEnvelopeCore(
        string key,
        MethodBase method,
        RelayMode mode,
        bool bindSelectedPawnSelection,
        bool bindMapSelection,
        Func<object?, RelayArgValue>? customTargetEncoder,
        RelayArgEncoder? customArgEncoder,
        Func<object?, object?[]?, bool>? callGuard,
        object? instance,
        object?[]? args,
        out RelayCallEnvelope env,
        out int mapId)
    {
        env = default;
        mapId = Find.CurrentMap?.uniqueID ?? -1;

        if (callGuard != null && !callGuard(instance, args))
            return false;

        RelayArgValue targetVal = RelayArgValue.NullValue;
        if (bindSelectedPawnSelection)
        {
            if (Find.Selector?.SingleSelectedThing is not Pawn selPawn || !selPawn.Spawned || selPawn.Map == null)
                return false;
            mapId = selPawn.Map.uniqueID;
            targetVal = RelayArgValue.FromThing(mapId, selPawn.thingIDNumber);
        }
        else if (bindMapSelection)
        {
            if (Find.Selector?.SingleSelectedThing is { Spawned: true, Map: not null } selThing)
            {
                mapId = selThing.Map.uniqueID;
                targetVal = RelayArgValue.FromThing(mapId, selThing.thingIDNumber);
            }
        }
        else if (!method.IsStatic)
        {
            if (customTargetEncoder != null)
            {
                targetVal = customTargetEncoder(instance);
            }
            else if (!TryEncodeReceiver(instance, out targetVal, ref mapId))
            {
                return false;
            }
        }

        int argc = args?.Length ?? 0;
        var encodedArgs = argc == 0 ? Array.Empty<RelayArgValue>() : new RelayArgValue[argc];
        for (int i = 0; i < argc; i++)
        {
            if (customArgEncoder != null && customArgEncoder(i, args![i], out encodedArgs[i], ref mapId))
                continue;
            if (!TryEncodeValue(args![i], out encodedArgs[i], ref mapId))
                return false;
        }

        if (bindMapSelection && targetVal.Kind == RelayArgKind.Null && mapId < 0)
            return false;

        env = new RelayCallEnvelope(key, mode, targetVal, encodedArgs);
        return true;
    }

    private static bool TryResolveCallTargetAndArgs(
        MethodBase method,
        in RelayCallEnvelope env,
        int mapId,
        Func<RelayArgValue, object?>? customTargetResolver,
        RelayArgResolver? customArgResolver,
        Func<object?, object?[]?, bool>? callGuard,
        bool injectHostTicksGameLastArg,
        out object? target,
        out object?[] resolvedArgs)
    {
        target = null;
        resolvedArgs = Array.Empty<object?>();

        if (!method.IsStatic)
        {
            if (customTargetResolver != null)
            {
                target = customTargetResolver(env.Target);
            }
            else if (env.Target.Kind == RelayArgKind.ExposableXml ||
                     !TryDecodeValue(env.Target, method.DeclaringType!, mapId, out target))
            {
                return false;
            }
            if (target == null) return false;
        }

        var parms = method.GetParameters();
        if (env.Args.Length != parms.Length) return false;
        resolvedArgs = parms.Length == 0 ? Array.Empty<object?>() : new object?[parms.Length];
        for (int i = 0; i < parms.Length; i++)
        {
            if (customArgResolver != null &&
                customArgResolver(i, env.Args[i], parms[i].ParameterType, mapId, out resolvedArgs[i]))
            {
                if (resolvedArgs[i] == null)
                {
                    var expected = parms[i].ParameterType;
                    if (expected.IsValueType && Nullable.GetUnderlyingType(expected) == null)
                        return false;
                }
                else if (!parms[i].ParameterType.IsInstanceOfType(resolvedArgs[i]))
                {
                    return false;
                }
                continue;
            }

            if (!TryDecodeValue(env.Args[i], parms[i].ParameterType, mapId, out resolvedArgs[i]))
                return false;
        }

        if (injectHostTicksGameLastArg &&
            parms.Length > 0 &&
            parms[^1].ParameterType == typeof(int) &&
            Find.TickManager != null)
        {
            resolvedArgs[^1] = Find.TickManager.TicksGame;
        }

        if (callGuard != null && !callGuard(target, resolvedArgs))
            return false;

        return true;
    }

    // The original parameter shape is preserved when a held Thing is wrapped in a target.
    private static bool TryEncodeHeld(Thing thing, HeldTargetKind shape, string component, out RelayArgValue encoded, ref int mapId)
    {
        encoded = RelayArgValue.NullValue;
        if (!EntityLookup.TryDescribeHeldThing(thing, out var map, out int rootId, out string path)) return false;
        if (EntityLookup.FindHeldThing(map.uniqueID, thing.thingIDNumber, rootId, path) != thing) return false;
        mapId = map.uniqueID;
        encoded = new RelayArgValue(RelayArgKind.HeldThing, IntA: mapId, IntB: thing.thingIDNumber,
            IntC: rootId, IntD: (int)shape, StrA: path, StrB: component);
        return true;
    }

    // The host owns these instances. Sending an XML clone or looking for a tracker
    // directly on the pawn cannot identify a particular gene or nested component.
    private static bool TryEncodePawnMember(object member, Pawn? pawn, int id, string? def,
        RelayArgKind kind, ref int mapId, out RelayArgValue value)
    {
        value = RelayArgValue.NullValue;
        if (pawn == null || pawn.thingIDNumber < 0 || id < 0 || string.IsNullOrWhiteSpace(def)) return false;
        string? key = member is Gene ? member.GetType().FullName : ComponentIdentity.Key(member);
        if (string.IsNullOrEmpty(key)) return false;
        int map = pawn.MapHeld?.uniqueID ?? -1;
        var candidate = new RelayArgValue(kind, IntA: map, IntB: pawn.thingIDNumber, IntC: id, StrA: def, StrB: key);
        if (!ReferenceEquals(ResolvePawnMember(pawn, candidate), member)) return false;
        if (map >= 0) mapId = map;
        value = candidate;
        return true;
    }

    private static object? ResolvePawnMember(Pawn pawn, RelayArgValue v)
    {
        if (v.IntC < 0 || string.IsNullOrEmpty(v.StrA) || string.IsNullOrEmpty(v.StrB)) return null;
        if (v.Kind == RelayArgKind.Gene && pawn.genes is { } genes)
        {
            Gene? match = null;
            bool Scan(List<Gene> list)
            {
                foreach (var gene in list)
                {
                    if (gene == null || gene.loadID != v.IntC) continue;
                    if (match != null || gene.pawn != pawn || gene.def?.defName != v.StrA ||
                        gene.GetType().FullName != v.StrB) return false;
                    match = gene;
                }
                return true;
            }
            return Scan(genes.Endogenes) && Scan(genes.Xenogenes) ? match : null;
        }
        if (v.Kind == RelayArgKind.HediffComp && pawn.health?.hediffSet?.hediffs is { } hediffs)
        {
            HediffWithComps? owner = null;
            foreach (var h in hediffs)
            {
                if (h == null || h.loadID != v.IntC) continue;
                if (owner != null || h is not HediffWithComps live || h.pawn != pawn || h.def?.defName != v.StrA) return null;
                owner = live;
            }
            var comp = ComponentIdentity.Resolve(owner?.comps, v.StrB);
            return comp?.parent == owner ? comp : null;
        }
        if (v.Kind == RelayArgKind.AbilityComp)
        {
            var owner = ResolveAbility(pawn, v);
            var comp = ComponentIdentity.Resolve(owner?.comps, v.StrB);
            return comp?.parent == owner ? comp : null;
        }
        return null;
    }

    private static Ability? ResolveAbility(Pawn? pawn, RelayArgValue v)
    {
        // Includes grants from apparel, health conditions and roles.
        if (v.IntC < 0 || pawn?.abilities?.AllAbilitiesForReading is not { } abilities) return null;
        Ability? match = null;
        foreach (var a in abilities)
        {
            if (a == null || a.Id != v.IntC) continue;
            if (match != null || a.pawn != pawn || (!string.IsNullOrEmpty(v.StrA) && a.def?.defName != v.StrA)) return null;
            match = a;
        }
        return match;
    }

    // XML is a by-value argument. Invoking a method or writing a watched field on
    // a deserialized copy would succeed without ever changing the host's object.
    internal static bool TryEncodeReceiver(object? receiver, out RelayArgValue encoded, ref int mapId) =>
        TryEncodeCore(receiver, out encoded, ref mapId, allowXml: false, depth: 0) && encoded.Kind != RelayArgKind.Null;

    public static bool TryEncodeValue(object? val, out RelayArgValue encoded, ref int mapId) =>
        TryEncodeCore(val, out encoded, ref mapId, allowXml: true, depth: 0);

    private static bool TryEncodeCore(object? val, out RelayArgValue encoded, ref int mapId, bool allowXml, int depth)
    {
        encoded = RelayArgValue.NullValue;
        if (val == null) return true;

        switch (val)
        {
            case bool b: encoded = RelayArgValue.FromBool(b); return true;
            case int i: encoded = RelayArgValue.FromInt32(i); return true;
            case long l: encoded = RelayArgValue.FromInt64(l); return true;
            case float f: encoded = RelayArgValue.FromFloat(f); return true;
            case double d: encoded = RelayArgValue.FromDouble(d); return true;
            case string s: encoded = RelayArgValue.FromString(s); return true;
            case Enum e:
            {
                // The signed wire field carries the full bit pattern of ulong flags.
                long bits = e.GetTypeCode() == TypeCode.UInt64 ? unchecked((long)Convert.ToUInt64(e)) : Convert.ToInt64(e);
                encoded = RelayArgValue.FromEnum(e.GetType().FullName!, bits);
                return true;
            }
            case Def def: encoded = RelayArgValue.FromDef(def.GetType().FullName!, def.defName); return true;
            case Thing thing:
            {
                if (!thing.Spawned && thing.ParentHolder != null && (thing.SpawnedParentOrMe != null || thing.MapHeld != null))
                    return TryEncodeHeld(thing, HeldTargetKind.Thing, "", out encoded, ref mapId);
                int m = thing.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromThing(m, thing.thingIDNumber);
                return true;
            }
            case ThingComp comp when comp.parent != null:
            {
                string key = ComponentIdentity.Key(comp);
                if (ComponentIdentity.Resolve(comp.parent, key) != comp) return false;
                if (!comp.parent.Spawned && comp.parent.ParentHolder != null && (comp.parent.SpawnedParentOrMe != null || comp.parent.MapHeld != null))
                    return TryEncodeHeld(comp.parent, HeldTargetKind.Component, key, out encoded, ref mapId);
                int m = comp.parent.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromThingComp(m, comp.parent.thingIDNumber, key);
                return true;
            }
            case Zone zone:
            {
                int m = zone.zoneManager?.map?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromZone(m, zone.ID);
                return true;
            }
            case Area area:
            {
                int m = area.areaManager?.map?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromArea(m, area.ID);
                return true;
            }
            case WorldObjectComp part:
            {
                var owner = part.parent;
                if (owner == null || string.IsNullOrWhiteSpace(owner.def?.defName) ||
                    !ReferenceEquals(EntityLookup.FindUniqueWorldObject(owner.ID), owner)) return false;
                string key = ComponentIdentity.Key(part);
                if (!ReferenceEquals(ComponentIdentity.Resolve(owner.AllComps, key), part)) return false;
                encoded = new(RelayArgKind.WorldObjectComp, IntA: owner.ID, StrA: owner.def.defName, StrB: key);
                return true;
            }
            case WorldObject wo:
                if (wo.ID < 0) return false;
                encoded = RelayArgValue.FromWorldObject(wo.ID);
                return true;
            case Faction fac:
                encoded = RelayArgValue.FromFaction(fac.loadID);
                return true;
            case IntVec3 iv:
                encoded = RelayArgValue.FromIntVec3(iv.x, iv.y, iv.z);
                return true;
            case Rot4 rot:
                encoded = RelayArgValue.FromRot4(rot.AsByte);
                return true;
            case Color c:
                encoded = RelayArgValue.FromColor(c.r, c.g, c.b, c.a);
                return true;
            case ColorInt ci:
                encoded = RelayArgValue.FromColorInt(ci.r, ci.g, ci.b, ci.a);
                return true;
            case FloatRange fr:
                encoded = RelayArgValue.FromFloatRange(fr.min, fr.max);
                return true;
            case IntRange ir:
                encoded = RelayArgValue.FromIntRange(ir.min, ir.max);
                return true;
            case GameComponent gc:
            {
                var key = ComponentIdentity.Key(gc);
                if (!ReferenceEquals(ComponentIdentity.Resolve(Current.Game?.components, key), gc)) return false;
                encoded = RelayArgValue.FromGameComponent(key);
                return true;
            }
            case WorldComponent wc:
            {
                var key = ComponentIdentity.Key(wc);
                if (wc.world == null || wc.world != Current.Game?.World ||
                    !ReferenceEquals(ComponentIdentity.Resolve(wc.world.components, key), wc)) return false;
                encoded = RelayArgValue.FromWorldComponent(key);
                return true;
            }
            case MapComponent mc:
            {
                var key = ComponentIdentity.Key(mc);
                if (mc.map == null || mc.map != ColonyStateSync.FindMap(mc.map.uniqueID) ||
                    !ReferenceEquals(ComponentIdentity.Resolve(mc.map.components, key), mc)) return false;
                mapId = mc.map.uniqueID;
                encoded = RelayArgValue.FromMapComponent(mapId, key);
                return true;
            }
            case Bill bill:
            {
                if (bill.billStack?.billGiver is not Thing billThing || bill.billStack.billGiver.BillStack != bill.billStack)
                    return false;
                int idx = bill.billStack.Bills.IndexOf(bill);
                int id = GetBillLoadId(bill);
                if (idx < 0 || !ReferenceEquals(ResolveBill(bill.billStack, idx, id), bill)) return false;
                int m = billThing.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromBill(m, billThing.thingIDNumber, idx, id);
                return true;
            }
            case PlanetTile pt:
                encoded = RelayArgValue.FromPlanetTile(pt.tileId, pt.Valid && Find.World?.grid != null ? (pt.Layer?.LayerID ?? 0) : 0);
                return true;
            case Gene gene:
                return TryEncodePawnMember(gene, gene.pawn, gene.loadID, gene.def?.defName,
                    RelayArgKind.Gene, ref mapId, out encoded);
            case HediffComp health:
                return TryEncodePawnMember(health, health.parent?.pawn, health.parent?.loadID ?? -1,
                    health.parent?.def?.defName, RelayArgKind.HediffComp, ref mapId, out encoded);
            case AbilityComp effect:
                return TryEncodePawnMember(effect, effect.parent?.pawn, effect.parent?.Id ?? -1,
                    effect.parent?.def?.defName, RelayArgKind.AbilityComp, ref mapId, out encoded);
            case Ability ability when ability.pawn != null:
            {
                int m = ability.pawn.MapHeld?.uniqueID ?? -1;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromAbility(m, ability.pawn.thingIDNumber, ability.Id, ability.def?.defName ?? string.Empty);
                return true;
            }
            case Hediff hediff when hediff.pawn != null:
            {
                int m = hediff.pawn.MapHeld?.uniqueID ?? -1;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromHediff(m, hediff.pawn.thingIDNumber, hediff.loadID, hediff.def?.defName ?? string.Empty);
                return true;
            }
            case LocalTargetInfo lti:
            {
                if (!lti.IsValid)
                {
                    encoded = RelayArgValue.FromLocalTargetInvalid();
                    return true;
                }
                if (lti.HasThing && lti.Thing != null)
                {
                    if (!lti.Thing.Spawned && lti.Thing.ParentHolder != null && (lti.Thing.SpawnedParentOrMe != null || lti.Thing.MapHeld != null))
                        return TryEncodeHeld(lti.Thing, HeldTargetKind.Local, "", out encoded, ref mapId);
                    int m = lti.Thing.MapHeld?.uniqueID ?? mapId;
                    if (m >= 0) mapId = m;
                    encoded = RelayArgValue.FromLocalTargetThing(m, lti.Thing.thingIDNumber);
                    return true;
                }
                encoded = RelayArgValue.FromLocalTargetCell(lti.Cell.x, lti.Cell.y, lti.Cell.z);
                return true;
            }
            case GlobalTargetInfo gti:
            {
                if (!gti.IsValid)
                {
                    encoded = RelayArgValue.FromGlobalTargetInvalid();
                    return true;
                }
                if (gti.HasThing && gti.Thing != null)
                {
                    if (!gti.Thing.Spawned && gti.Thing.ParentHolder != null && (gti.Thing.SpawnedParentOrMe != null || gti.Thing.MapHeld != null))
                        return TryEncodeHeld(gti.Thing, HeldTargetKind.Global, "", out encoded, ref mapId);
                    int m = gti.Thing.MapHeld?.uniqueID ?? mapId;
                    if (m >= 0) mapId = m;
                    encoded = RelayArgValue.FromGlobalTargetThing(m, gti.Thing.thingIDNumber);
                    return true;
                }
                if (gti.HasWorldObject && gti.WorldObject != null)
                {
                    encoded = RelayArgValue.FromGlobalTargetWorldObject(gti.WorldObject.ID);
                    return true;
                }
                if (gti.Map != null)
                {
                    encoded = RelayArgValue.FromGlobalTargetCell(gti.Map.uniqueID, gti.Cell.x, gti.Cell.z);
                    return true;
                }
                if (gti.Tile.Valid)
                {
                    encoded = RelayArgValue.FromGlobalTargetTile(gti.Tile.tileId, Find.World?.grid != null ? (gti.Tile.Layer?.LayerID ?? 0) : 0);
                    return true;
                }
                encoded = RelayArgValue.FromGlobalTargetInvalid();
                return true;
            }
        }

        // Generic List<T> and 1D T[] arrays
        var type = val.GetType();
        if (val is IList list && CollectionElement(type) is { } elemType)
        {
            if (depth >= UniversalRelayCodec.MaxNestingDepth || list.Count > UniversalRelayCodec.MaxListItems) return false;
            var items = new RelayArgValue[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (!TryEncodeCore(list[i], out items[i], ref mapId, allowXml, depth + 1))
                    return false;
            }
            encoded = RelayArgValue.FromList(elemType.FullName!, items);
            return true;
        }

        // Colony policies (Apparel / Food / Drug / Reading)
        if (val is Policy policy)
        {
            int pKind = policy switch
            {
                ApparelPolicy => 0,
                FoodPolicy => 1,
                DrugPolicy => 2,
                ReadingPolicy => 3,
                _ => -1
            };
            if (pKind >= 0)
            {
                encoded = RelayArgValue.FromPolicy(pKind, policy.id);
                return true;
            }
        }

        // A reference to a pawn or world object can also be a destination or a
        // subject of a value argument. Only a unique back-reference proves ownership.
        foreach (var ownerField in GetTrackerOwnerFields(type))
        {
            var owner = ownerField.GetValue(val);
            if (owner == null || !ReferenceEquals(FindTrackerOnObject(owner, type.FullName!), val)) continue;
            if (owner is Pawn pawn)
            {
                int m = pawn.MapHeld?.uniqueID ?? mapId;
                if (m >= 0) mapId = m;
                encoded = RelayArgValue.FromPawnTracker(m, pawn.thingIDNumber, type.FullName!);
            }
            else
            {
                encoded = RelayArgValue.FromWorldObjectTracker(((WorldObject)owner).ID, type.FullName!);
            }
            return true;
        }

        // M5: Generic Thing/ThingComp-owned live sub-objects (e.g. SubTurret / module / mount stored on a Thing or ThingComp)
        // Must run BEFORE the ExposableXml fallback so live Host instances are mutated in-place instead of detached clones.
        if (IsThingSubObjectCandidateType(type) && TryEncodeThingSubObject(val, out encoded, ref mapId))
        {
            return true;
        }

        // Fallback: any IExposable via Scribe XML (use polymorphic Scribe_Deep for abstract-hierarchy subtypes,
        // plus reflected field supplement for CaravanArrivalAction / TransportersArrivalAction subclasses that
        // omit ExposeData() or lack a parameterless constructor).
        bool isArrivalAction = val is CaravanArrivalAction or TransportersArrivalAction;
        if (allowXml && val is IExposable exp && (CanConstructXmlValue(type) || isArrivalAction))
        {
            if (isArrivalAction && TryEncodeArrivalActionPayload(exp, ref mapId, out string arrivalPayload))
            {
                encoded = RelayArgValue.FromExposableXml(type.FullName!, arrivalPayload);
                return true;
            }
            if (HasAbstractExposableAncestor(type) &&
                ThingScribeSerializer.TrySerializeDeepExposable(exp, out string deepXml))
            {
                encoded = RelayArgValue.FromExposableXml(type.FullName!, "DEEP:" + deepXml);
                return true;
            }
            if (CanConstructXmlValue(type) && ThingScribeSerializer.TrySerializeExposable(exp, out string xml))
            {
                encoded = RelayArgValue.FromExposableXml(type.FullName!, xml);
                return true;
            }
        }

        return false;
    }

    public static bool TryDecodeValue(in RelayArgValue v, Type expectedType, int fallbackMapId, out object? result)
    {
        result = null;
        var underlying = Nullable.GetUnderlyingType(expectedType);
        if (v.Kind == RelayArgKind.Null) return !expectedType.IsValueType || underlying != null;
        var type = underlying ?? expectedType;
        if (!TryResolveValue(v, type, fallbackMapId, out var value) || !type.IsInstanceOfType(value))
            return false;
        result = value;
        return true;
    }

    private static bool TryResolveValue(in RelayArgValue v, Type nonNullType, int fallbackMapId, out object? result)
    {
        result = null;
        switch (v.Kind)
        {
            case RelayArgKind.Bool:
                result = v.IntA != 0;
                return true;
            case RelayArgKind.Int32:
                result = v.IntA;
                return true;
            case RelayArgKind.Int64:
                result = v.LongVal;
                return true;
            case RelayArgKind.Float:
                result = (float)v.DoubleVal;
                return true;
            case RelayArgKind.Double:
                result = v.DoubleVal;
                return true;
            case RelayArgKind.String:
                result = v.StrA;
                return true;
            case RelayArgKind.Enum:
            {
                var enumType = ResolveType(v.StrA, nonNullType);
                if (enumType == null || !enumType.IsEnum) return false;
                result = Enum.ToObject(enumType, v.LongVal);
                return true;
            }
            case RelayArgKind.Def:
            {
                var defType = ResolveType(v.StrA, nonNullType);
                if (defType == null || !typeof(Def).IsAssignableFrom(defType)) return false;
                result = GenDefDatabase.GetDefSilentFail(defType, v.StrB);
                return result != null;
            }
            case RelayArgKind.Thing:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                result = FindThingOrWorldPawn(m, v.IntB);
                return result != null;
            }
            case RelayArgKind.HeldThing:
            {
                var held = EntityLookup.FindHeldThing(v.IntA, v.IntB, v.IntC, v.StrA);
                if (held == null) return false;
                result = (HeldTargetKind)v.IntD switch
                {
                    HeldTargetKind.Thing => (object)held,
                    HeldTargetKind.Local => new LocalTargetInfo(held),
                    HeldTargetKind.Global => new GlobalTargetInfo(held),
                    HeldTargetKind.Component when held is ThingWithComps owner => ComponentIdentity.Resolve(owner, v.StrB),
                    _ => null
                };
                return result != null && nonNullType.IsInstanceOfType(result);
            }
            case RelayArgKind.ThingSubObject:
            {
                result = ResolveThingSubObject(v, nonNullType, fallbackMapId);
                return result != null && nonNullType.IsInstanceOfType(result);
            }
            case RelayArgKind.ThingComp:
            {
                var map = ColonyStateSync.FindMap(v.IntA >= 0 ? v.IntA : fallbackMapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, v.IntB) is not ThingWithComps twc) return false;
                result = ComponentIdentity.Resolve(twc, v.StrA);
                return result != null && nonNullType.IsInstanceOfType(result);
            }
            case RelayArgKind.Zone:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var zones = ColonyStateSync.FindMap(m)?.zoneManager?.AllZones;
                if (zones == null) return false;
                for (int i = 0; i < zones.Count; i++)
                {
                    if (zones[i].ID == v.IntB) { result = zones[i]; return true; }
                }
                return false;
            }
            case RelayArgKind.Area:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var areas = ColonyStateSync.FindMap(m)?.areaManager?.AllAreas;
                if (areas == null) return false;
                for (int i = 0; i < areas.Count; i++)
                {
                    if (areas[i].ID == v.IntB) { result = areas[i]; return true; }
                }
                return false;
            }
            case RelayArgKind.WorldObject:
            case RelayArgKind.WorldObjectComp:
            {
                var owner = EntityLookup.FindUniqueWorldObject(v.IntA);
                if (owner == null) return false;
                object member = owner;
                if (v.Kind == RelayArgKind.WorldObjectComp)
                {
                    if (string.IsNullOrWhiteSpace(v.StrA) || owner.def?.defName != v.StrA) return false;
                    var part = ComponentIdentity.Resolve(owner.AllComps, v.StrB);
                    if (part == null || part.parent != owner || ComponentIdentity.Key(part) != v.StrB) return false;
                    member = part;
                }
                if (!nonNullType.IsInstanceOfType(member)) return false;
                result = member;
                return true;
            }
            case RelayArgKind.Faction:
            {
                int factionLoadId = v.IntA;
                result = Find.World?.factionManager?.AllFactionsListForReading?.Find(f => f != null && f.loadID == factionLoadId);
                return result != null;
            }
            case RelayArgKind.IntVec3:
                result = new IntVec3(v.IntA, v.IntB, v.IntC);
                return true;
            case RelayArgKind.Rot4:
                result = new Rot4((byte)v.IntA);
                return true;
            case RelayArgKind.Color:
                result = new Color(
                    BitConverter.Int32BitsToSingle(v.IntA),
                    BitConverter.Int32BitsToSingle(v.IntB),
                    BitConverter.Int32BitsToSingle(v.IntC),
                    BitConverter.Int32BitsToSingle(v.IntD));
                return true;
            case RelayArgKind.ColorInt:
                result = new ColorInt(v.IntA, v.IntB, v.IntC, v.IntD);
                return true;
            case RelayArgKind.FloatRange:
                result = new FloatRange(
                    BitConverter.Int32BitsToSingle(v.IntA),
                    BitConverter.Int32BitsToSingle(v.IntB));
                return true;
            case RelayArgKind.IntRange:
                result = new IntRange(v.IntA, v.IntB);
                return true;
            case RelayArgKind.GameComponent:
            case RelayArgKind.WorldComponent:
            case RelayArgKind.MapComponent:
            {
                // Resolve against the actual scope. A missing mod type must never fall back
                // to the first assignable instance of the declared parameter type.
                var map = v.Kind == RelayArgKind.MapComponent
                    ? ColonyStateSync.FindMap(v.IntA >= 0 ? v.IntA : fallbackMapId) : null;
                object? part = v.Kind switch
                {
                    RelayArgKind.GameComponent => ComponentIdentity.Resolve(Current.Game?.components, v.StrA),
                    RelayArgKind.WorldComponent => ComponentIdentity.Resolve(Current.Game?.World?.components, v.StrA),
                    _ => ComponentIdentity.Resolve(map?.components, v.StrA)
                };
                if (part == null || !nonNullType.IsInstanceOfType(part) || ComponentIdentity.Key(part) != v.StrA ||
                    part is WorldComponent wc && wc.world != Current.Game?.World ||
                    part is MapComponent mc && mc.map != map) return false;
                result = part;
                return true;
            }
            case RelayArgKind.Bill:
            {
                int m = v.IntA >= 0 ? v.IntA : fallbackMapId;
                var map = ColonyStateSync.FindMap(m);
                if (map == null || ColonyStateSync.FindThingOnMap(map, v.IntB) is not IBillGiver giver) return false;
                if (giver.BillStack is not { } stack || !ReferenceEquals(stack.billGiver, giver)) return false;
                var bill = ResolveBill(stack, v.IntC, v.IntD);
                if (bill == null || !nonNullType.IsInstanceOfType(bill)) return false;
                result = bill;
                return true;
            }
            case RelayArgKind.Policy:
            {
                int policyId = v.IntB;
                Policy? matched = v.IntA switch
                {
                    0 => Current.Game?.outfitDatabase?.AllOutfits?.Find(p => p != null && p.id == policyId),
                    1 => Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions?.Find(p => p != null && p.id == policyId),
                    2 => Current.Game?.drugPolicyDatabase?.AllPolicies?.Find(p => p != null && p.id == policyId),
                    3 => Current.Game?.readingPolicyDatabase?.AllReadingPolicies?.Find(p => p != null && p.id == policyId),
                    _ => null
                };
                result = matched;
                return matched != null;
            }
            case RelayArgKind.WorldObjectTracker:
            case RelayArgKind.PawnTracker:
            {
                object? owner = v.Kind == RelayArgKind.WorldObjectTracker
                    ? EntityLookup.FindUniqueWorldObject(v.IntA)
                    : FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) as Pawn;
                if (owner == null || string.IsNullOrEmpty(v.StrA)) return false;
                var tracker = FindTrackerOnObject(owner, v.StrA);
                if (tracker == null || !nonNullType.IsInstanceOfType(tracker)) return false;
                result = tracker;
                return true;
            }
            case RelayArgKind.PlanetTile:
                result = new PlanetTile(v.IntA, v.IntB);
                return true;
            case RelayArgKind.Gene:
            case RelayArgKind.HediffComp:
            case RelayArgKind.AbilityComp:
            case RelayArgKind.Ability:
            {
                if (FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) is not Pawn pawn) return false;
                var member = v.Kind == RelayArgKind.Ability ? ResolveAbility(pawn, v) : ResolvePawnMember(pawn, v);
                if (member == null || !nonNullType.IsInstanceOfType(member)) return false;
                result = member;
                return true;
            }
            case RelayArgKind.Hediff:
            {
                var pawn = FindThingOrWorldPawn(v.IntA >= 0 ? v.IntA : fallbackMapId, v.IntB) as Pawn;
                var hediffs = pawn?.health?.hediffSet?.hediffs;
                if (hediffs == null) return false;
                if (v.IntC < 0) return false;
                for (int i = 0; i < hediffs.Count; i++)
                {
                    var candidate = hediffs[i];
                    if (candidate == null || candidate.loadID != v.IntC) continue;
                    if (result != null || !nonNullType.IsInstanceOfType(candidate) ||
                        (!string.IsNullOrEmpty(v.StrA) && candidate.def?.defName != v.StrA)) return false;
                    result = candidate;
                }
                return result != null;
            }
            case RelayArgKind.LocalTargetInfo:
            {
                switch (v.IntA)
                {
                    case 0:
                        result = LocalTargetInfo.Invalid;
                        return true;
                    case 1:
                        result = new LocalTargetInfo(new IntVec3(v.IntB, v.IntC, v.IntD));
                        return true;
                    case 2:
                        var t = FindThingOrWorldPawn(v.IntB >= 0 ? v.IntB : fallbackMapId, v.IntC);
                        if (t == null) return false;
                        result = new LocalTargetInfo(t);
                        return true;
                    default:
                        return false;
                }
            }
            case RelayArgKind.GlobalTargetInfo:
            {
                switch (v.IntA)
                {
                    case 0:
                        result = GlobalTargetInfo.Invalid;
                        return true;
                    case 1:
                        var t = FindThingOrWorldPawn(v.IntB >= 0 ? v.IntB : fallbackMapId, v.IntC);
                        if (t == null) return false;
                        result = new GlobalTargetInfo(t);
                        return true;
                    case 2:
                    {
                        var owner = EntityLookup.FindUniqueWorldObject(v.IntB);
                        if (owner == null) return false;
                        result = new GlobalTargetInfo(owner);
                        return true;
                    }
                    case 3:
                    {
                        var map = ColonyStateSync.FindMap(v.IntB >= 0 ? v.IntB : fallbackMapId);
                        if (map == null) return false;
                        result = new GlobalTargetInfo(new IntVec3(v.IntC, 0, v.IntD), map);
                        return true;
                    }
                    case 4:
                        result = new GlobalTargetInfo(new PlanetTile(v.IntB, v.IntC));
                        return true;
                    default:
                        return false;
                }
            }
            case RelayArgKind.List:
            {
                var elemType = ResolveType(v.StrA, CollectionElement(nonNullType));
                if (elemType == null || elemType == typeof(void) || elemType.IsByRefLike ||
                    elemType.IsPointer || elemType.IsByRef || elemType.ContainsGenericParameters) return false;
                var items = v.Items ?? Array.Empty<RelayArgValue>();
                if (nonNullType.IsSZArray)
                {
                    var arr = Array.CreateInstance(elemType, items.Length);
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!TryDecodeValue(items[i], elemType, fallbackMapId, out var elem))
                            return false;
                        arr.SetValue(elem, i);
                    }
                    result = arr;
                    return true;
                }
                var listType = typeof(List<>).MakeGenericType(elemType);
                if (Activator.CreateInstance(listType) is not IList list) return false;
                for (int i = 0; i < items.Length; i++)
                {
                    if (!TryDecodeValue(items[i], elemType, fallbackMapId, out var elem))
                        return false;
                    list.Add(elem);
                }
                result = list;
                return true;
            }
            case RelayArgKind.ExposableXml:
            {
                var expType = ResolveType(v.StrA, nonNullType);
                if (expType == null || !typeof(IExposable).IsAssignableFrom(expType))
                    return false;
                var map = ColonyStateSync.FindMap(fallbackMapId);
                if (v.StrB.StartsWith("ARRIVAL:", StringComparison.Ordinal))
                {
                    if (!IsArrivalActionHierarchyType(expType))
                        return false;
                    return TryDecodeArrivalActionPayload(expType, v.StrB, map, fallbackMapId, out result);
                }
                if (!CanConstructXmlValue(expType))
                    return false;
                if (v.StrB.StartsWith("DEEP:", StringComparison.Ordinal))
                {
                    string deepXml = v.StrB.Substring(5);
                    if (!ThingScribeSerializer.TryDeserializeDeepExposable<IExposable>(deepXml, map, out var deepExp) || deepExp == null)
                        return false;
                    if (deepExp.GetType() != expType) return false;
                    result = deepExp;
                    return true;
                }

                IExposable? exp;
                try { exp = Activator.CreateInstance(expType, nonPublic: true) as IExposable; }
                catch (TargetInvocationException) { return false; }
                if (exp == null) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(exp, v.StrB, map)) return false;
                result = exp;
                return true;
            }
            default:
                return false;
        }
    }

    private static Type? ResolveType(string? typeName, Type? expected)
    {
        if (string.IsNullOrEmpty(typeName)) return null;
        if (expected?.FullName == typeName) return expected;
        if (!ResolvedTypeCache.TryGetValue(typeName, out var resolved))
        {
            resolved = GenTypes.GetTypeInAnyAssembly(typeName) ?? Type.GetType(typeName, throwOnError: false);
            if (resolved == null)
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    resolved = assembly.GetType(typeName, throwOnError: false);
                    if (resolved != null) break;
                }
            }
            if (resolved?.FullName != typeName || resolved.ContainsGenericParameters) return null;
            ResolvedTypeCache[typeName] = resolved;
        }
        return expected == null || expected.IsAssignableFrom(resolved) ? resolved : null;
    }

    private static IEnumerable<FieldInfo> InstanceFields(Type type)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            foreach (var field in cur.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                               BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                yield return field;
    }

    private static FieldInfo[] GetTrackerOwnerFields(Type type)
    {
        if (!TrackerOwnerFields.TryGetValue(type, out var fields))
        {
            fields = InstanceFields(type).Where(f =>
                (f.Name == "pawn" && typeof(Pawn).IsAssignableFrom(f.FieldType)) ||
                typeof(WorldObject).IsAssignableFrom(f.FieldType)).ToArray();
            TrackerOwnerFields[type] = fields;
        }
        return fields;
    }

    private static object? FindTrackerOnObject(object owner, string typeName)
    {
        var type = owner.GetType();
        if (!TrackerSlots.TryGetValue(type, out var slots))
        {
            slots = InstanceFields(type).Where(f => !f.FieldType.IsValueType && f.FieldType != typeof(string)).ToArray();
            TrackerSlots[type] = slots;
        }

        object? match = null;
        foreach (var slot in slots)
        {
            // A mod can put a derived tracker into a vanilla base-typed field.
            var tracker = slot.GetValue(owner);
            if (tracker == null || tracker.GetType().FullName != typeName) continue;
            if (!GetTrackerOwnerFields(tracker.GetType()).Any(f => ReferenceEquals(f.GetValue(tracker), owner)))
                continue;
            if (match != null && !ReferenceEquals(match, tracker)) return null;
            match = tracker;
        }
        return match;
    }

    private static Type? CollectionElement(Type type) => type.IsSZArray ? type.GetElementType()
        : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;

    private static bool CanConstructXmlValue(Type type) =>
        !type.IsAbstract && !type.ContainsGenericParameters && (type.IsValueType ||
            type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null) != null);

    internal static bool HasAbstractExposableAncestor(Type? type)
    {
        for (Type? cur = type?.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.IsAbstract && typeof(IExposable).IsAssignableFrom(cur))
                return true;
        }
        return false;
    }

    private static bool IsArrivalActionHierarchyType(Type? type) =>
        type != null && !type.IsAbstract && !type.ContainsGenericParameters &&
        (typeof(CaravanArrivalAction).IsAssignableFrom(type) || typeof(TransportersArrivalAction).IsAssignableFrom(type));

    private static List<(int Depth, FieldInfo Field)> GetArrivalActionSupplementFields(Type type)
    {
        var list = new List<(int, FieldInfo)>();
        int depth = 0;
        for (Type? cur = type;
             cur != null && cur != typeof(CaravanArrivalAction) && cur != typeof(TransportersArrivalAction) && cur != typeof(object);
             cur = cur.BaseType, depth++)
        {
            var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
                list.Add((depth, declared[i]));
        }
        return list;
    }

    private static bool TryEncodeArrivalActionPayload(IExposable exp, ref int mapId, out string payload)
    {
        payload = string.Empty;
        var type = exp.GetType();
        if (!IsArrivalActionHierarchyType(type))
            return false;

        string xmlBody = string.Empty;
        if (CanConstructXmlValue(type))
        {
            if (HasAbstractExposableAncestor(type) &&
                ThingScribeSerializer.TrySerializeDeepExposable(exp, out string deepXml))
            {
                xmlBody = "DEEP:" + deepXml;
            }
            else if (ThingScribeSerializer.TrySerializeExposable(exp, out string plainXml))
            {
                xmlBody = plainXml;
            }
        }

        var fields = GetArrivalActionSupplementFields(type);
        var sb = new System.Text.StringBuilder(256);
        int written = 0;
        for (int i = 0; i < fields.Count; i++)
        {
            var (depth, f) = fields[i];
            if (f.Name.IndexOfAny(new[] { '=', '|', '\n', '\r', ':' }) >= 0)
                continue;
            object? val;
            try { val = f.GetValue(exp); }
            catch { continue; }
            if (val == null) continue;

            string? token = null;
            switch (val)
            {
                case WorldObject wo when wo.ID >= 0:
                    token = "W:" + wo.ID.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case Thing th when th.thingIDNumber >= 0:
                {
                    int m = th.MapHeld?.uniqueID ?? mapId;
                    if (m >= 0) mapId = m;
                    token = $"T:{m.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{th.thingIDNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    break;
                }
                case PlanetTile pt:
                {
                    int layerId = 0;
                    if (pt.Valid && Find.World?.grid != null)
                    {
                        try { layerId = pt.Layer?.LayerID ?? 0; }
                        catch { layerId = 0; }
                    }
                    token = $"P:{pt.tileId.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{layerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    break;
                }
                case IntVec3 iv:
                    token = $"C:{iv.x.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{iv.y.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{iv.z.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    break;
                case bool b:
                    token = b ? "B:1" : "B:0";
                    break;
                case int n:
                    token = "I:" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case float fl:
                    token = "F:" + BitConverter.SingleToInt32Bits(fl).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case string s:
                    token = "S:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s));
                    break;
                case Def d when !string.IsNullOrEmpty(d.defName):
                    token = $"D:{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(d.GetType().FullName ?? d.GetType().Name))}:{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(d.defName))}";
                    break;
                case Enum en:
                {
                    long bits = en.GetTypeCode() == TypeCode.UInt64
                        ? unchecked((long)Convert.ToUInt64(en, System.Globalization.CultureInfo.InvariantCulture))
                        : Convert.ToInt64(en, System.Globalization.CultureInfo.InvariantCulture);
                    token = "E:" + bits.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                }
                default:
                    if (!CanConstructXmlValue(type))
                        return false;
                    break;
            }

            if (token != null)
            {
                if (written > 0) sb.Append('|');
                sb.Append(depth.ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append('.')
                  .Append(f.Name)
                  .Append('=')
                  .Append(token);
                written++;
            }
        }

        if (string.IsNullOrEmpty(xmlBody) && written == 0 && !CanConstructXmlValue(type))
            return false;

        payload = "ARRIVAL:" + sb + "\n" + xmlBody;
        return true;
    }

    private static bool TryDecodeArrivalActionPayload(
        Type expType,
        string rawPayload,
        Map? map,
        int fallbackMapId,
        out object? result)
    {
        result = null;
        int nl = rawPayload.IndexOf('\n');
        if (nl < 8)
            return false;

        string header = rawPayload.Substring(8, nl - 8);
        string xmlBody = rawPayload.Substring(nl + 1);
        IExposable? instance = null;

        if (!string.IsNullOrEmpty(xmlBody) && CanConstructXmlValue(expType))
        {
            if (xmlBody.StartsWith("DEEP:", StringComparison.Ordinal))
            {
                string deepXml = xmlBody.Substring(5);
                if (ThingScribeSerializer.TryDeserializeDeepExposable<IExposable>(deepXml, map, out var deepExp) &&
                    deepExp != null && deepExp.GetType() == expType)
                {
                    instance = deepExp;
                }
            }
            else
            {
                try { instance = Activator.CreateInstance(expType, nonPublic: true) as IExposable; }
                catch (TargetInvocationException) { instance = null; }
                if (instance != null && !ThingScribeSerializer.TryRefreshExposableInPlace(instance, xmlBody, map))
                    instance = null;
            }
        }

        if (instance == null)
        {
            if (CanConstructXmlValue(expType))
            {
                try { instance = Activator.CreateInstance(expType, nonPublic: true) as IExposable; }
                catch (TargetInvocationException) { return false; }
            }
            else
            {
                instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(expType) as IExposable;
            }
        }
        if (instance == null)
            return false;

        if (!string.IsNullOrEmpty(header))
        {
            var fields = GetArrivalActionSupplementFields(expType);
            string[] entries = header.Split('|', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i];
                int eq = entry.IndexOf('=');
                if (eq <= 2) continue;
                string lhs = entry.Substring(0, eq);
                string rhs = entry.Substring(eq + 1);
                int dot = lhs.IndexOf('.');
                if (dot <= 0 ||
                    !int.TryParse(lhs.AsSpan(0, dot), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int wantDepth))
                {
                    continue;
                }
                string wantName = lhs.Substring(dot + 1);
                FieldInfo? targetField = null;
                for (int fIdx = 0; fIdx < fields.Count; fIdx++)
                {
                    if (fields[fIdx].Depth == wantDepth && string.Equals(fields[fIdx].Field.Name, wantName, StringComparison.Ordinal))
                    {
                        targetField = fields[fIdx].Field;
                        break;
                    }
                }
                if (targetField == null)
                    continue;

                if (!TryParseArrivalSupplementValue(rhs, targetField.FieldType, fallbackMapId, out object? parsedVal))
                    return false;
                targetField.SetValue(instance, parsedVal);
            }
        }

        result = instance;
        return true;
    }

    private static bool TryParseArrivalSupplementValue(string token, Type fieldType, int fallbackMapId, out object? value)
    {
        value = null;
        if (token.Length < 2 || token[1] != ':')
            return false;
        char kind = token[0];
        string body = token.Substring(2);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var targetType = Nullable.GetUnderlyingType(fieldType) ?? fieldType;

        switch (kind)
        {
            case 'W':
                if (!int.TryParse(body, System.Globalization.NumberStyles.Integer, inv, out int woId))
                    return false;
                value = EntityLookup.FindUniqueWorldObject(woId);
                return value != null && targetType.IsInstanceOfType(value);

            case 'T':
            {
                int sep = body.IndexOf(':');
                if (sep <= 0 ||
                    !int.TryParse(body.AsSpan(0, sep), System.Globalization.NumberStyles.Integer, inv, out int mId) ||
                    !int.TryParse(body.AsSpan(sep + 1), System.Globalization.NumberStyles.Integer, inv, out int tId))
                {
                    return false;
                }
                value = FindThingOrWorldPawn(mId >= 0 ? mId : fallbackMapId, tId);
                return value != null && targetType.IsInstanceOfType(value);
            }

            case 'P':
            {
                int sep = body.IndexOf(':');
                if (sep <= 0 ||
                    !int.TryParse(body.AsSpan(0, sep), System.Globalization.NumberStyles.Integer, inv, out int tileId) ||
                    !int.TryParse(body.AsSpan(sep + 1), System.Globalization.NumberStyles.Integer, inv, out int layerId))
                {
                    return false;
                }
                value = new PlanetTile(tileId, layerId);
                return targetType.IsAssignableFrom(typeof(PlanetTile));
            }

            case 'C':
            {
                string[] parts = body.Split(':');
                if (parts.Length != 3 ||
                    !int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, inv, out int x) ||
                    !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out int y) ||
                    !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, inv, out int z))
                {
                    return false;
                }
                value = new IntVec3(x, y, z);
                return targetType.IsAssignableFrom(typeof(IntVec3));
            }

            case 'B':
                value = body == "1";
                return targetType == typeof(bool);

            case 'I':
                if (!int.TryParse(body, System.Globalization.NumberStyles.Integer, inv, out int iv))
                    return false;
                value = iv;
                return targetType == typeof(int);

            case 'F':
                if (!int.TryParse(body, System.Globalization.NumberStyles.Integer, inv, out int fb))
                    return false;
                value = BitConverter.Int32BitsToSingle(fb);
                return targetType == typeof(float);

            case 'S':
                try { value = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body)); }
                catch { return false; }
                return targetType == typeof(string);

            case 'D':
            {
                int sep = body.IndexOf(':');
                if (sep <= 0) return false;
                string defTypeName, defName;
                try
                {
                    defTypeName = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body.Substring(0, sep)));
                    defName = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body.Substring(sep + 1)));
                }
                catch { return false; }
                var defType = ResolveType(defTypeName, targetType);
                if (defType == null || !typeof(Def).IsAssignableFrom(defType))
                    return false;
                value = GenDefDatabase.GetDefSilentFail(defType, defName);
                return value != null && targetType.IsInstanceOfType(value);
            }

            case 'E':
                if (!targetType.IsEnum || !long.TryParse(body, System.Globalization.NumberStyles.Integer, inv, out long eb))
                    return false;
                value = Enum.ToObject(targetType, eb);
                return true;

            default:
                return false;
        }
    }

    public static bool IsWireTypeSupported(Type type, bool isTarget) => CheckWireType(type, isTarget, depth: 0);

    private static bool CheckWireType(Type type, bool isTarget, int depth)
    {
        if (type.ContainsGenericParameters) return false;
        var t = Nullable.GetUnderlyingType(type) ?? type;

        if (!isTarget)
        {
            if (t == typeof(bool) || t == typeof(int) || t == typeof(long) ||
                t == typeof(float) || t == typeof(double) || t == typeof(string) ||
                t.IsEnum ||
                t == typeof(IntVec3) || t == typeof(Rot4) ||
                t == typeof(Color) || t == typeof(ColorInt) ||
                t == typeof(FloatRange) || t == typeof(IntRange) ||
                t == typeof(PlanetTile) || t == typeof(LocalTargetInfo) || t == typeof(GlobalTargetInfo))
            {
                return true;
            }

            if (CollectionElement(t) is { } element)
                return depth < UniversalRelayCodec.MaxNestingDepth && CheckWireType(element, false, depth + 1);
        }

        if (typeof(Def).IsAssignableFrom(t) ||
            typeof(Thing).IsAssignableFrom(t) ||
            typeof(ThingComp).IsAssignableFrom(t) ||
            typeof(Zone).IsAssignableFrom(t) ||
            typeof(Area).IsAssignableFrom(t) ||
            typeof(WorldObject).IsAssignableFrom(t) ||
            typeof(WorldObjectComp).IsAssignableFrom(t) ||
            typeof(Faction).IsAssignableFrom(t) ||
            typeof(Policy).IsAssignableFrom(t) ||
            typeof(Gene).IsAssignableFrom(t) ||
            typeof(HediffComp).IsAssignableFrom(t) ||
            typeof(AbilityComp).IsAssignableFrom(t) ||
            typeof(Ability).IsAssignableFrom(t) ||
            typeof(Hediff).IsAssignableFrom(t) ||
            typeof(GameComponent).IsAssignableFrom(t) ||
            typeof(WorldComponent).IsAssignableFrom(t) ||
            typeof(MapComponent).IsAssignableFrom(t) ||
            typeof(Bill).IsAssignableFrom(t))
        {
            return true;
        }

        // Abstract classes and interfaces describe a value's contract. Only the
        // concrete type on the wire needs a constructor, checked in both directions.
        if (!isTarget && typeof(IExposable).IsAssignableFrom(t) &&
            (t.IsAbstract || t.IsInterface || CanConstructXmlValue(t))) return true;

        // Live trackers and modules are retrieved from an owner, never constructed from XML.
        return GetTrackerOwnerFields(t).Length > 0 || IsThingSubObjectCandidateType(t);
    }

    internal static bool IsThingSubObjectCandidateType(Type? t)
    {
        if (t == null || t == typeof(object) || t.IsValueType || t.IsInterface || t.IsArray || t.IsGenericTypeDefinition)
            return false;
        if (t.Name.Contains("<>c", StringComparison.Ordinal) ||
            t.Name.Contains("DisplayClass", StringComparison.Ordinal) ||
            t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false))
            return false;
        if (typeof(Thing).IsAssignableFrom(t) ||
            typeof(ThingComp).IsAssignableFrom(t) ||
            typeof(WorldObject).IsAssignableFrom(t) ||
            typeof(WorldObjectComp).IsAssignableFrom(t) ||
            typeof(Window).IsAssignableFrom(t) ||
            typeof(Gizmo).IsAssignableFrom(t) ||
            typeof(InspectTabBase).IsAssignableFrom(t) ||
            typeof(Hediff).IsAssignableFrom(t) ||
            typeof(Ability).IsAssignableFrom(t) ||
            typeof(Gene).IsAssignableFrom(t) ||
            typeof(Verb).IsAssignableFrom(t) ||
            typeof(Verse.AI.Job).IsAssignableFrom(t) ||
            typeof(Verse.AI.JobDriver).IsAssignableFrom(t) ||
            typeof(Verse.AI.Toil).IsAssignableFrom(t) ||
            typeof(Bill).IsAssignableFrom(t) ||
            typeof(Def).IsAssignableFrom(t) ||
            typeof(FloatMenuOption).IsAssignableFrom(t) ||
            typeof(GameComponent).IsAssignableFrom(t) ||
            typeof(WorldComponent).IsAssignableFrom(t) ||
            typeof(MapComponent).IsAssignableFrom(t) ||
            typeof(Policy).IsAssignableFrom(t) ||
            typeof(Zone).IsAssignableFrom(t) ||
            typeof(Area).IsAssignableFrom(t) ||
            typeof(Faction).IsAssignableFrom(t))
        {
            return false;
        }
        return GetThingOrCompOwnerFields(t).Length > 0;
    }

    private static FieldInfo[] GetThingOrCompOwnerFields(Type t)
    {
        if (ThingOrCompOwnerFieldsCache.TryGetValue(t, out var cached))
            return cached;

        var preferred = new List<FieldInfo>();
        var secondary = new List<FieldInfo>();
        foreach (var field in InstanceFields(t))
        {
            var ft = field.FieldType;
            if (!typeof(ThingComp).IsAssignableFrom(ft) && !typeof(Thing).IsAssignableFrom(ft))
                continue;

            string fn = field.Name;
            if (string.Equals(fn, "parent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fn, "owner", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fn, "parentComp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fn, "comp", StringComparison.OrdinalIgnoreCase))
            {
                preferred.Add(field);
            }
            else
            {
                secondary.Add(field);
            }
        }

        preferred.AddRange(secondary);
        var result = preferred.ToArray();
        ThingOrCompOwnerFieldsCache[t] = result;
        return result;
    }

    private static FieldInfo[] GetSubObjectDiscriminatorFields(Type t)
    {
        if (SubObjectDiscriminatorFieldsCache.TryGetValue(t, out var cached))
            return cached;

        var keyFields = new List<FieldInfo>();
        var defFields = new List<FieldInfo>();
        foreach (var field in InstanceFields(t))
        {
            string fn = field.Name;
            if (field.FieldType == typeof(string) &&
                (string.Equals(fn, "key", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(fn, "uniqueId", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(fn, "id", StringComparison.OrdinalIgnoreCase)))
            {
                keyFields.Add(field);
            }
            else if (typeof(Def).IsAssignableFrom(field.FieldType) &&
                     string.Equals(fn, "def", StringComparison.OrdinalIgnoreCase))
            {
                defFields.Add(field);
            }
        }
        keyFields.AddRange(defFields);
        var result = keyFields.ToArray();
        SubObjectDiscriminatorFieldsCache[t] = result;
        return result;
    }

    internal static string GetSubObjectIdentityKey(object subObj)
    {
        string baseKey = ComponentIdentity.Key(subObj);
        if (baseKey.Contains('|', StringComparison.Ordinal))
            return baseKey;

        foreach (var field in GetSubObjectDiscriminatorFields(subObj.GetType()))
        {
            object? raw;
            try { raw = field.GetValue(subObj); }
            catch { continue; }
            if (raw is string s && !string.IsNullOrWhiteSpace(s))
            {
                string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
                return $"{baseKey}|K:{field.Name}:{digest}";
            }
            if (raw is Def { defName: { Length: > 0 } defName })
            {
                return $"{baseKey}|D:{field.Name}:{defName}";
            }
        }
        return baseKey;
    }

    private static bool IsIntermediateSubObjectWrapper(object candidate)
    {
        var t = candidate.GetType();
        if (t.IsPrimitive || t.IsEnum || candidate is string or IList or IDictionary or Thing or ThingComp or Def or Window or Gizmo or Map or WorldObject)
            return false;
        return ThingScribeSerializer.IsNonCoreModType(t);
    }

    private static FieldInfo? FindHierarchyField(Type type, string fieldName)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var f = cur.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        return null;
    }

    private static bool TryEncodeThingSubObject(object val, out RelayArgValue encoded, ref int mapId)
    {
        encoded = RelayArgValue.NullValue;
        var ownerFields = GetThingOrCompOwnerFields(val.GetType());
        if (ownerFields.Length == 0) return false;

        ThingComp? ownerComp = null;
        Thing? ownerThing = null;
        for (int i = 0; i < ownerFields.Length; i++)
        {
            object? rawOwner;
            try { rawOwner = ownerFields[i].GetValue(val); }
            catch { continue; }
            if (rawOwner is ThingComp tc && tc.parent is { thingIDNumber: >= 0 } tcParent)
            {
                ownerComp = tc;
                ownerThing = tcParent;
                break;
            }
            if (rawOwner is Thing th && th.thingIDNumber >= 0)
            {
                ownerThing = th;
                break;
            }
        }
        if (ownerThing == null || ownerThing.thingIDNumber < 0)
            return false;

        string? matchedCompKey = null;
        string? matchedFieldName = null;
        int matchedIndex = -1;

        bool TryMatchSlot(object? fv, string compKey, string fieldPath)
        {
            if (fv == null) return false;
            if (ReferenceEquals(fv, val))
            {
                matchedCompKey = compKey;
                matchedFieldName = fieldPath;
                matchedIndex = -1;
                return true;
            }
            if (fv is IList list)
            {
                for (int idx = 0; idx < list.Count; idx++)
                {
                    if (ReferenceEquals(list[idx], val))
                    {
                        matchedCompKey = compKey;
                        matchedFieldName = fieldPath;
                        matchedIndex = idx;
                        return true;
                    }
                }
            }
            return false;
        }

        bool SearchObject(object container, string compKey)
        {
            foreach (var field in InstanceFields(container.GetType()))
            {
                object? fv;
                try { fv = field.GetValue(container); }
                catch { continue; }
                if (fv == null) continue;
                if (TryMatchSlot(fv, compKey, field.Name))
                    return true;
                if (IsIntermediateSubObjectWrapper(fv))
                {
                    foreach (var innerField in InstanceFields(fv.GetType()))
                    {
                        object? innerVal;
                        try { innerVal = innerField.GetValue(fv); }
                        catch { continue; }
                        if (TryMatchSlot(innerVal, compKey, $"{field.Name}.{innerField.Name}"))
                            return true;
                    }
                }
            }
            return false;
        }

        bool found = false;
        if (ownerComp != null)
        {
            string ck = ComponentIdentity.Key(ownerComp);
            if (ownerThing is ThingWithComps twcCheck && ReferenceEquals(ComponentIdentity.Resolve(twcCheck, ck), ownerComp))
                found = SearchObject(ownerComp, ck);
        }
        if (!found && ownerThing is ThingWithComps twc && twc.AllComps != null)
        {
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                var c = twc.AllComps[i];
                if (c == null) continue;
                string ck = ComponentIdentity.Key(c);
                if (ReferenceEquals(ComponentIdentity.Resolve(twc, ck), c) && SearchObject(c, ck))
                {
                    found = true;
                    break;
                }
            }
        }
        if (!found)
            found = SearchObject(ownerThing, string.Empty);

        if (!found || string.IsNullOrEmpty(matchedFieldName))
            return false;

        int ownerMapId;
        int heldRootId = -1;
        string heldPath = string.Empty;
        if (!ownerThing.Spawned && ownerThing.ParentHolder != null &&
            EntityLookup.TryDescribeHeldThing(ownerThing, out var heldMap, out int hRoot, out string hPath))
        {
            ownerMapId = heldMap.uniqueID;
            heldRootId = hRoot;
            heldPath = hPath;
        }
        else
        {
            ownerMapId = ownerThing.MapHeld?.uniqueID ?? mapId;
        }

        string locator = $"{matchedCompKey ?? string.Empty}|{matchedFieldName}|{heldPath}";
        var candidate = RelayArgValue.FromThingSubObject(
            ownerMapId,
            ownerThing.thingIDNumber,
            matchedIndex,
            heldRootId,
            locator,
            GetSubObjectIdentityKey(val));

        if (!ReferenceEquals(ResolveThingSubObject(candidate, val.GetType(), ownerMapId), val))
            return false;

        if (ownerMapId >= 0) mapId = ownerMapId;
        encoded = candidate;
        return true;
    }

    private static object? ResolveThingSubObject(in RelayArgValue v, Type expectedType, int fallbackMapId)
    {
        if (v.IntB < 0 || string.IsNullOrEmpty(v.StrA) || string.IsNullOrEmpty(v.StrB))
            return null;
        // ComponentIdentity.Key may itself contain a separator before its stable ID.
        // Only the field name and the holder path have fixed positions from the end.
        int pathSeparator = v.StrA.LastIndexOf('|');
        if (pathSeparator <= 0) return null;
        int fieldSeparator = v.StrA.LastIndexOf('|', pathSeparator - 1);
        if (fieldSeparator < 0 || fieldSeparator + 1 == pathSeparator) return null;
        string compKey = v.StrA[..fieldSeparator];
        string fieldPath = v.StrA[(fieldSeparator + 1)..pathSeparator];
        string heldPath = v.StrA[(pathSeparator + 1)..];
        if (heldPath.Length == 0 ? v.IntD != -1 : heldPath.Length != 64) return null;

        int resolvedMapId = v.IntA >= 0 ? v.IntA : fallbackMapId;
        Thing? ownerThing = !string.IsNullOrEmpty(heldPath)
            ? EntityLookup.FindHeldThing(resolvedMapId, v.IntB, v.IntD, heldPath)
            : FindThingOrWorldPawn(resolvedMapId, v.IntB);
        if (ownerThing == null) return null;

        object? container = ownerThing;
        if (!string.IsNullOrEmpty(compKey))
        {
            if (ownerThing is not ThingWithComps twc) return null;
            var comp = ComponentIdentity.Resolve(twc, compKey);
            if (comp == null || comp.parent != twc || ComponentIdentity.Key(comp) != compKey) return null;
            container = comp;
        }

        object? fv;
        int dot = fieldPath.IndexOf('.');
        if (dot > 0)
        {
            if (dot + 1 >= fieldPath.Length || fieldPath.IndexOf('.', dot + 1) >= 0)
                return null;
            var outerField = FindHierarchyField(container.GetType(), fieldPath[..dot]);
            object? wrapper = outerField?.GetValue(container);
            if (wrapper == null || !IsIntermediateSubObjectWrapper(wrapper))
                return null;
            var innerField = FindHierarchyField(wrapper.GetType(), fieldPath[(dot + 1)..]);
            if (innerField == null) return null;
            fv = innerField.GetValue(wrapper);
        }
        else
        {
            var field = FindHierarchyField(container.GetType(), fieldPath);
            if (field == null) return null;
            fv = field.GetValue(container);
        }

        object? candidate = null;
        if (v.IntC < 0)
        {
            candidate = fv;
        }
        else if (fv is IList list)
        {
            // A module with its own load ID / key / def follows that identity across list reorders.
            if (v.StrB.Contains('|'))
            {
                foreach (var member in list)
                {
                    if (member == null || GetSubObjectIdentityKey(member) != v.StrB) continue;
                    if (candidate != null) return null;
                    candidate = member;
                }
            }
            else if (v.IntC < list.Count)
            {
                candidate = list[v.IntC];
            }
        }

        if (candidate == null || GetSubObjectIdentityKey(candidate) != v.StrB) return null;
        return expectedType.IsInstanceOfType(candidate) ? candidate : null;
    }

    private static void NotifyThingSubObjectOwnerRefreshed(in RelayCallEnvelope env, int fallbackMapId)
    {
        void NotifyArg(in RelayArgValue arg)
        {
            if (arg.Kind != RelayArgKind.ThingSubObject) return;
            int m = arg.IntA >= 0 ? arg.IntA : fallbackMapId;
            Thing? owner = arg.IntD >= 0
                ? FindThingOrWorldPawn(m, arg.IntD)
                : FindThingOrWorldPawn(m, arg.IntB);
            if (owner != null && owner is not Pawn && owner.Spawned && owner.Map != null)
            {
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
            }
        }

        NotifyArg(env.Target);
        for (int i = 0; i < env.Args.Length; i++)
            NotifyArg(env.Args[i]);
    }

    private static Thing? FindThingOrWorldPawn(int mapId, int thingId) =>
        EntityLookup.FindThingOrWorldPawn(mapId, thingId);

    private static Bill? ResolveBill(BillStack stack, int index, int id)
    {
        var bills = stack.Bills;
        if (bills == null) return null;
        // A reordered stack preserves IDs. A deleted bill must never fall through to its successor.
        if (id == -1)
            return index >= 0 && index < bills.Count && bills[index] is { } unassigned &&
                unassigned.billStack == stack && GetBillLoadId(unassigned) == -1 ? unassigned : null;
        if (id < 0) return null;
        Bill? match = null;
        foreach (var bill in bills)
        {
            if (bill == null || GetBillLoadId(bill) != id) continue;
            if (match != null || bill.billStack != stack) return null;
            match = bill;
        }
        return match;
    }

    private static readonly FieldInfo? BillLoadIdField = AccessTools.Field(typeof(Bill), "loadID");

    internal static int GetBillLoadId(Bill bill)
    {
        if (BillLoadIdField != null)
        {
            try
            {
                if (BillLoadIdField.GetValue(bill) is int id) return id;
            }
            catch
            {
                // fall through
            }
        }
        string uniqueId = bill.GetUniqueLoadID();
        int sep = uniqueId != null ? uniqueId.LastIndexOf('_') : -1;
        if (sep >= 0 && int.TryParse(uniqueId!.Substring(sep + 1), out int parsed))
            return parsed;
        return -1;
    }
}
