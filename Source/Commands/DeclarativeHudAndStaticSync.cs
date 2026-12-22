using System.Globalization;
using System.Reflection;
using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;

namespace RimCoop.Commands;

public enum DeclarativeMemberScope : byte
{
    LocalDisplayPreference = 1,
    SharedStaticState = 2,
    HostAuthoritativeHudAction = 3
}

/// <summary>
/// T2-05: Explicit declarative bridge distinguishing local UI display preferences,
/// host-authoritative shared static fields/properties, and standalone HUD actions (including derived HUD types).
/// Reuses existing CustomModSync (40) routing via UniversalIntentRouter with zero single-mod Harmony patches,
/// zero full-IL rewriting, zero third-party DLL hard references, strict spectator rejection,
/// and deterministic reset on save switch / disconnect / reconnect.
/// </summary>
public static class DeclarativeHudAndStaticSync
{
    public const string ChannelStaticSetReq = "rimcoop.t205.static_set_req";
    public const string ChannelStaticBroadcast = "rimcoop.t205.static_broadcast";
    public const string ChannelHudActionReq = "rimcoop.t205.hud_action_req";

    private const BindingFlags StaticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class LocalPreferenceBinding
    {
        public required string Key { get; init; }
        public required Type OwnerType { get; init; }
        public required Func<object?> Getter { get; init; }
        public required Action<object?> Setter { get; init; }
        public object? InitialBaseline { get; init; }
    }

    private sealed class SharedStaticBinding
    {
        public required string Key { get; init; }
        public required string MemberName { get; init; }
        public required Type OwnerType { get; init; }
        public required Type ValueType { get; init; }
        public required Func<object?> Getter { get; init; }
        public required Action<object?> Setter { get; init; }
        public object? DefaultBaseline { get; init; }
    }

    private sealed class HostHudActionBinding
    {
        public required string ActionKey { get; init; }
        public required Type BaseHudType { get; init; }
        public required Action<int, Type, string> HostHandler { get; init; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LocalPreferenceBinding> LocalPreferences = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, SharedStaticBinding> SharedStatics = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HostHudActionBinding> HudActions = new(StringComparer.Ordinal);
    private static bool _channelsRegistered;
    internal static IEnumerable<(Type Owner, string Kind)> RegistrationDetails()
    {
        lock (Gate)
            return SharedStatics.Values.Select(b => (b.OwnerType, "SharedStatic." + b.MemberName))
                .Concat(HudActions.Values.Select(b => (b.BaseHudType, "HudAction")))
                .Concat(LocalPreferences.Values.Select(b => (b.OwnerType, "LocalPreference"))).ToArray();
    }

    public static Func<bool>? TestIsClientOverride { get; set; }
    public static Func<bool>? TestIsSpectatorOverride { get; set; }
    public static Func<int, bool>? TestHostCanPeerControlOverride { get; set; }
    public static Func<string, byte[], bool>? TestSendToHostOverride { get; set; }
    public static Action<string, byte[]>? TestBroadcastToClientsOverride { get; set; }

    public static void EnsureChannelsRegistered()
    {
        lock (Gate)
        {
            if (_channelsRegistered) return;
            _channelsRegistered = true;
            UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelStaticSetReq, HandleStaticSetOnHost);
            UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelStaticBroadcast, HandleStaticBroadcastOnClient);
            UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelHudActionReq, HandleHudActionOnHost);
        }
    }

    public static void ClearRegistrationsForTests()
    {
        lock (Gate)
        {
            ResetSharedStateLocked();
            LocalPreferences.Clear();
            SharedStatics.Clear();
            HudActions.Clear();
        }
    }

    /// <summary>
    /// Restores all registered shared static fields to their clean pre-session default baselines
    /// on world switch, disconnect, or reconnect so stale static values never leak across saves.
    /// Local display preferences remain isolated to the local user's UI.
    /// </summary>
    public static void ResetSessionState()
    {
        lock (Gate)
        {
            ResetSharedStateLocked();
        }
    }

    private static void ResetSharedStateLocked()
    {
        foreach (var binding in SharedStatics.Values)
        {
            try
            {
                binding.Setter(binding.DefaultBaseline);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.RemoteApply,
                    $"DeclarativeHudAndStaticSync.Reset.{binding.Key}",
                    ex);
            }
        }
    }

    public static void RegisterLocalDisplayPreference<TValue>(
        string key,
        Type ownerType,
        Func<TValue> getter,
        Action<TValue> setter)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Key required.", nameof(key));
        ArgumentNullException.ThrowIfNull(ownerType);
        ArgumentNullException.ThrowIfNull(getter);
        ArgumentNullException.ThrowIfNull(setter);
        EnsureChannelsRegistered();

        lock (Gate)
        {
            EnsureKeyNotInOtherScopesLocked(key, DeclarativeMemberScope.LocalDisplayPreference);
            LocalPreferences[key] = new LocalPreferenceBinding
            {
                Key = key,
                OwnerType = ownerType,
                Getter = () => getter(),
                Setter = v => setter(v is TValue tv ? tv : default!),
                InitialBaseline = getter()
            };
        }
    }

    public static void RegisterSharedStaticMember(string key, Type declaringType, string fieldOrPropertyName)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Key required.", nameof(key));
        ArgumentNullException.ThrowIfNull(declaringType);
        if (string.IsNullOrWhiteSpace(fieldOrPropertyName))
            throw new ArgumentException("Member name required.", nameof(fieldOrPropertyName));

        Type? valueType = null;
        Func<object?>? getter = null;
        Action<object?>? setter = null;

        for (Type? cur = declaringType; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var field = cur.GetField(fieldOrPropertyName, StaticAll);
            if (field != null)
            {
                if (field.IsInitOnly || field.IsLiteral)
                    throw new InvalidOperationException($"Static field '{declaringType.FullName}.{fieldOrPropertyName}' is read-only.");
                valueType = field.FieldType;
                getter = () => field.GetValue(null);
                setter = val => field.SetValue(null, val);
                break;
            }

            var prop = cur.GetProperty(fieldOrPropertyName, StaticAll);
            if (prop != null && prop.CanRead && prop.CanWrite)
            {
                valueType = prop.PropertyType;
                getter = () => prop.GetValue(null);
                setter = val => prop.SetValue(null, val);
                break;
            }
        }

        if (valueType == null || getter == null || setter == null)
            throw new MissingMemberException(declaringType.FullName, fieldOrPropertyName);

        ValidateSupportedScalarType(valueType);
        EnsureChannelsRegistered();

        lock (Gate)
        {
            EnsureKeyNotInOtherScopesLocked(key, DeclarativeMemberScope.SharedStaticState);
            SharedStatics[key] = new SharedStaticBinding
            {
                Key = key,
                MemberName = fieldOrPropertyName,
                OwnerType = declaringType,
                ValueType = valueType,
                Getter = getter,
                Setter = setter,
                DefaultBaseline = getter()
            };
        }
    }

    public static void RegisterHostHudAction(
        string actionKey,
        Type baseHudType,
        Action<int, Type, string> hostAuthoritativeHandler)
    {
        if (string.IsNullOrWhiteSpace(actionKey)) throw new ArgumentException("Action key required.", nameof(actionKey));
        ArgumentNullException.ThrowIfNull(baseHudType);
        ArgumentNullException.ThrowIfNull(hostAuthoritativeHandler);
        EnsureChannelsRegistered();

        lock (Gate)
        {
            EnsureKeyNotInOtherScopesLocked(actionKey, DeclarativeMemberScope.HostAuthoritativeHudAction);
            HudActions[actionKey] = new HostHudActionBinding
            {
                ActionKey = actionKey,
                BaseHudType = baseHudType,
                HostHandler = hostAuthoritativeHandler
            };
        }
    }

    public static bool TryGetScope(string key, out DeclarativeMemberScope scope)
    {
        lock (Gate)
        {
            if (LocalPreferences.ContainsKey(key))
            {
                scope = DeclarativeMemberScope.LocalDisplayPreference;
                return true;
            }
            if (SharedStatics.ContainsKey(key))
            {
                scope = DeclarativeMemberScope.SharedStaticState;
                return true;
            }
            if (HudActions.ContainsKey(key))
            {
                scope = DeclarativeMemberScope.HostAuthoritativeHudAction;
                return true;
            }
        }
        scope = default;
        return false;
    }

    /// <summary>
    /// Updates a local display preference strictly on the calling machine (never sent over network).
    /// </summary>
    public static bool TrySetLocalPreference<TValue>(string key, TValue value)
    {
        LocalPreferenceBinding? binding;
        lock (Gate)
        {
            if (!LocalPreferences.TryGetValue(key, out binding))
                return false;
        }
        binding.Setter(value);
        return true;
    }

    /// <summary>
    /// Requests or applies a mutation to a registered shared static field.
    /// On Mirror Client: rejects spectators without mutating local static state and sends authoritative request to Host.
    /// On Host: applies immediately and broadcasts once to all clients.
    /// </summary>
    public static bool TryRequestSharedStaticChange<TValue>(string key, TValue newValue)
    {
        SharedStaticBinding? binding;
        lock (Gate)
        {
            if (!SharedStatics.TryGetValue(key, out binding))
                return false;
        }

        string corrKey = $"t205.static:{key}";
        string modId = ModOperationTracer.ResolveSourceModId(binding.OwnerType);
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isSpectator = TestIsSpectatorOverride?.Invoke() ?? CoopPresenceManager.IsLocalSpectator;

        ModOperationTracer.Shared.BeginOperation(corrKey, modId, "SharedStatic:" + key, binding.OwnerType.FullName ?? binding.OwnerType.Name, Convert.ToString(newValue, CultureInfo.InvariantCulture));

        if (isClient)
        {
            if (isSpectator)
            {
                ModOperationTracer.Shared.RecordSpectatorDenied(corrKey, modId, "SharedStatic:" + key, binding.OwnerType.Name);
                return false;
            }

            byte[] wire = EncodeKeyValue(key, SerializeScalar(binding.ValueType, newValue));
            bool sent = TestSendToHostOverride != null
                ? TestSendToHostOverride(ChannelStaticSetReq, wire)
                : CommandSessionBridge.SendCustomModToHost(ChannelStaticSetReq, wire);
            ModOperationTracer.Shared.RecordClientSendResult(corrKey, sent);
            return sent;
        }

        // Host direct execution
        binding.Setter(newValue);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        BroadcastSharedStaticFromHost(binding.Key, SerializeScalar(binding.ValueType, binding.Getter()));
        return true;
    }

    /// <summary>
    /// Invokes a standalone HUD action from an instance of the registered HUD class or any derived subclass.
    /// Executes exactly once on Host; spectators are rejected on both client and host gates.
    /// </summary>
    public static bool TryInvokeHudAction(string actionKey, object hudInstance, string argumentPayload = "")
    {
        ArgumentNullException.ThrowIfNull(hudInstance);
        HostHudActionBinding? binding;
        lock (Gate)
        {
            if (!HudActions.TryGetValue(actionKey, out binding))
                return false;
        }

        Type actualHudType = hudInstance.GetType();
        if (!binding.BaseHudType.IsAssignableFrom(actualHudType))
            return false;

        string corrKey = $"t205.hud:{actionKey}";
        string modId = ModOperationTracer.ResolveSourceModId(actualHudType);
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isSpectator = TestIsSpectatorOverride?.Invoke() ?? CoopPresenceManager.IsLocalSpectator;

        ModOperationTracer.Shared.BeginOperation(corrKey, modId, "HudAction:" + actionKey, actualHudType.FullName ?? actualHudType.Name, argumentPayload);

        if (isClient)
        {
            if (isSpectator)
            {
                ModOperationTracer.Shared.RecordSpectatorDenied(corrKey, modId, "HudAction:" + actionKey, actualHudType.Name);
                return false;
            }

            byte[] wire = EncodeHudAction(actionKey, actualHudType.AssemblyQualifiedName ?? actualHudType.FullName ?? actualHudType.Name, argumentPayload ?? string.Empty);
            bool sent = TestSendToHostOverride != null
                ? TestSendToHostOverride(ChannelHudActionReq, wire)
                : CommandSessionBridge.SendCustomModToHost(ChannelHudActionReq, wire);
            ModOperationTracer.Shared.RecordClientSendResult(corrKey, sent);
            return sent;
        }

        // Host direct invocation: executes once on Host!
        binding.HostHandler(0, actualHudType, argumentPayload ?? string.Empty);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        return true;
    }

    public static void HandleStaticSetOnHost(int peerId, CustomModSyncPayload payload)
    {
        if (!TryDecodeKeyValue(payload.Data, out string key, out string rawVal))
            return;

        string corrKey = $"t205.static:{key}";
        bool canControl = TestHostCanPeerControlOverride?.Invoke(peerId) ?? PeerPermissionManager.Shared.CanControl(peerId);
        if (!canControl)
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "SpectatorPeerDeniedOnHost");
            return;
        }

        SharedStaticBinding? binding;
        lock (Gate)
        {
            if (!SharedStatics.TryGetValue(key, out binding))
            {
                ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "UnregisteredStaticKey");
                return;
            }
        }

        if (!TryDeserializeScalar(binding.ValueType, rawVal, out object? parsed))
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "InvalidScalarValue");
            return;
        }

        binding.Setter(parsed);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        BroadcastSharedStaticFromHost(binding.Key, SerializeScalar(binding.ValueType, binding.Getter()));
    }

    public static void HandleStaticBroadcastOnClient(CustomModSyncPayload payload)
    {
        if (!TryDecodeKeyValue(payload.Data, out string key, out string rawVal))
            return;

        string corrKey = $"t205.static:{key}";
        SharedStaticBinding? binding;
        lock (Gate)
        {
            if (!SharedStatics.TryGetValue(key, out binding))
            {
                ModOperationTracer.Shared.RecordClientApplyResult(corrKey, applied: false, failureReason: "UnknownStaticKeyOnClient");
                return;
            }
        }

        if (!TryDeserializeScalar(binding.ValueType, rawVal, out object? parsed))
        {
            ModOperationTracer.Shared.RecordClientApplyResult(corrKey, applied: false, failureReason: "ScalarParseFailed");
            return;
        }

        MirrorSyncRuntime.RunAsRemoteApply(() => binding.Setter(parsed));
        ModOperationTracer.Shared.RecordClientApplyResult(corrKey, applied: true);
    }

    public static void HandleHudActionOnHost(int peerId, CustomModSyncPayload payload)
    {
        if (!TryDecodeHudAction(payload.Data, out string actionKey, out string hudTypeName, out string arg))
            return;

        string corrKey = $"t205.hud:{actionKey}";
        bool canControl = TestHostCanPeerControlOverride?.Invoke(peerId) ?? PeerPermissionManager.Shared.CanControl(peerId);
        if (!canControl)
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "SpectatorPeerDeniedOnHost");
            return;
        }

        HostHudActionBinding? binding;
        lock (Gate)
        {
            if (!HudActions.TryGetValue(actionKey, out binding))
            {
                ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "UnregisteredHudAction");
                return;
            }
        }

        Type resolvedHudType = Type.GetType(hudTypeName, throwOnError: false) ?? binding.BaseHudType;
        if (!binding.BaseHudType.IsAssignableFrom(resolvedHudType))
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "IncompatibleHudSubtype");
            return;
        }

        binding.HostHandler(peerId, resolvedHudType, arg);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
    }

    private static void BroadcastSharedStaticFromHost(string key, string serializedVal)
    {
        byte[] wire = EncodeKeyValue(key, serializedVal);
        string corrKey = $"t205.static:{key}";
        if (TestBroadcastToClientsOverride != null)
        {
            TestBroadcastToClientsOverride(ChannelStaticBroadcast, wire);
            ModOperationTracer.Shared.RecordHostBroadcast(corrKey, 1);
            return;
        }
        CommandSessionBridge.BroadcastCustomModToClients(ChannelStaticBroadcast, wire);
        ModOperationTracer.Shared.RecordHostBroadcast(corrKey, RimCoopSession.AuthenticatedPeerCount);
    }

    private static void EnsureKeyNotInOtherScopesLocked(string key, DeclarativeMemberScope targetScope)
    {
        if ((targetScope != DeclarativeMemberScope.LocalDisplayPreference && LocalPreferences.ContainsKey(key)) ||
            (targetScope != DeclarativeMemberScope.SharedStaticState && SharedStatics.ContainsKey(key)) ||
            (targetScope != DeclarativeMemberScope.HostAuthoritativeHudAction && HudActions.ContainsKey(key)))
        {
            throw new InvalidOperationException($"Declarative key '{key}' is already registered under a conflicting scope.");
        }
    }

    private static void ValidateSupportedScalarType(Type t)
    {
        if (t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(float) || t == typeof(string) || t.IsEnum)
            return;
        throw new NotSupportedException($"Shared static sync supports scalar bool/int/long/float/string/Enum; got '{t.FullName}'.");
    }

    private static string SerializeScalar(Type t, object? val)
    {
        if (val == null) return string.Empty;
        if (t == typeof(float) && val is float f) return f.ToString("R", CultureInfo.InvariantCulture);
        if (t.IsEnum) return Convert.ToInt64(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        return Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static bool TryDeserializeScalar(Type t, string raw, out object? value)
    {
        value = null;
        if (t == typeof(string)) { value = raw ?? string.Empty; return true; }
        if (t == typeof(bool) && bool.TryParse(raw, out bool b)) { value = b; return true; }
        if (t == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)) { value = iv; return true; }
        if (t == typeof(long) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) { value = lv; return true; }
        if (t == typeof(float) && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv) && float.IsFinite(fv)) { value = fv; return true; }
        if (t.IsEnum && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ev))
        {
            value = Enum.ToObject(t, ev);
            return true;
        }
        return false;
    }

    private static byte[] EncodeKeyValue(string key, string val)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(key ?? string.Empty);
        w.Write(val ?? string.Empty);
        return ms.ToArray();
    }

    private static bool TryDecodeKeyValue(ReadOnlySpan<byte> data, out string key, out string val)
    {
        key = string.Empty;
        val = string.Empty;
        if (data.Length is < 2 or > 16384) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            key = r.ReadString();
            val = r.ReadString();
            return ms.Position == ms.Length && !string.IsNullOrWhiteSpace(key);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] EncodeHudAction(string actionKey, string hudTypeName, string arg)
    {
        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(actionKey);
        w.Write(hudTypeName);
        w.Write(arg);
        return ms.ToArray();
    }

    private static bool TryDecodeHudAction(ReadOnlySpan<byte> data, out string actionKey, out string hudTypeName, out string arg)
    {
        actionKey = string.Empty;
        hudTypeName = string.Empty;
        arg = string.Empty;
        if (data.Length is < 3 or > 16384) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            actionKey = r.ReadString();
            hudTypeName = r.ReadString();
            arg = r.ReadString();
            return ms.Position == ms.Length && !string.IsNullOrWhiteSpace(actionKey);
        }
        catch
        {
            return false;
        }
    }
}
