using System.Globalization;
using System.Reflection;
using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;

namespace RimCoop.Commands;

public enum DeclarativeMemberScope : byte
{
    LocalDisplayPreference = 1,
    SharedStaticState = 2,
    HostAuthoritativeHudAction = 3
}

/// <summary>CDC-synced limits are validated again on the host, never trusted from a client packet.</summary>
public readonly record struct DeclarativeMemberRange(long? Minimum = null, long? Maximum = null,
    int MaximumStringLength = 256)
{
    public static DeclarativeMemberRange Any => new();
    public static DeclarativeMemberRange Boolean => new(0, 1);
    public static DeclarativeMemberRange Int32(int minimum = int.MinValue, int maximum = int.MaxValue) =>
        new(minimum, maximum);
    public static DeclarativeMemberRange Int64(long minimum = long.MinValue, long maximum = long.MaxValue) =>
        new(minimum, maximum);
    public static DeclarativeMemberRange Float32(float minimum = float.MinValue, float maximum = float.MaxValue) =>
        new((long)Math.Ceiling(minimum), (long)Math.Floor(maximum));
    public static DeclarativeMemberRange Text(int maximumLength = 256) => new(MaximumStringLength: maximumLength);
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
        public int Revision { get; set; }
        public string? MemberSignature { get; set; }
        public DeclarativeMemberRange Range { get; set; }
        // Scoped bindings require a peer/member ruling. Legacy T2-05 bindings retain their
        // already-tested registration contract and cannot be created through ModInputBindings.
        public bool HostMemberChecked { get; set; }
    }

    private sealed class HostHudActionBinding
    {
        public required string ActionKey { get; init; }
        public required Type BaseHudType { get; init; }
        public required Action<int, Type, string> HostHandler { get; init; }
        public string? MemberSignature { get; set; }
        public bool HostMemberChecked { get; set; }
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
                // A token issued before a save switch never matches the reset generation.
                binding.Revision++;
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

    public static void RegisterSharedStaticMember(string key, Type declaringType, string fieldOrPropertyName) =>
        RegisterSharedStaticMember(key, declaringType, fieldOrPropertyName, null);

    /// <summary>
    /// Production T5-06 registration. The method's local reflection signature, source-module
    /// identity, range and monotonically increasing CAS revision form one write-only member.
    /// A missing signature or disabled member cannot obtain a host-authoritative transport.
    /// </summary>
    public static void RegisterSharedStaticMember(string key, Type declaringType, string fieldOrPropertyName,
        DeclarativeMemberRange? range)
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

        if (range.HasValue)
        {
            if (ModInputBindings.IsLocalOnly(declaringType, fieldOrPropertyName))
                throw new ArgumentException("Display layout, caches, render clocks, debug switches and credentials are not shared static state.");
            if (range.Value.Minimum.HasValue != range.Value.Maximum.HasValue ||
                range.Value.MaximumStringLength is < 0 or > 4096 ||
                range.Value.Minimum > range.Value.Maximum)
                throw new ArgumentOutOfRangeException(nameof(range));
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
            if (range.HasValue)
            {
                var reflected = FindMember(declaringType, fieldOrPropertyName);
                if (reflected == null) throw new MissingMemberException(declaringType.FullName, fieldOrPropertyName);
                SharedStatics[key].MemberSignature = ModInputBindings.MemberSignature(reflected.DeclaringType!, fieldOrPropertyName, valueType);
                SharedStatics[key].Range = range.Value;
                SharedStatics[key].HostMemberChecked = true;
            }
        }
    }

    public static void RegisterHostHudAction(
        string actionKey,
        Type baseHudType,
        Action<int, Type, string> hostAuthoritativeHandler) =>
        RegisterHostHudAction(actionKey, baseHudType, hostAuthoritativeHandler, null);

    public static void RegisterHostHudAction(
        string actionKey,
        Type baseHudType,
        Action<int, Type, string> hostAuthoritativeHandler,
        string? memberSignature)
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
            if (memberSignature != null)
            {
                if (string.IsNullOrWhiteSpace(memberSignature) || memberSignature.Length > 300)
                    throw new ArgumentException("A bounded reflected member signature is required.", nameof(memberSignature));
                HudActions[actionKey].MemberSignature = memberSignature;
                HudActions[actionKey].HostMemberChecked = true;
            }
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
        lock (Gate)
            if (SharedStatics.TryGetValue(key, out var binding) && binding.HostMemberChecked)
                return false;
        return RequestSharedStaticChange(key, newValue, expectedRevision: null);
    }

    public static bool TryRequestSharedStaticChange<TValue>(string key, TValue newValue, int expectedRevision) =>
        RequestSharedStaticChange(key, newValue, expectedRevision);

    internal static bool RequestScopedStatic(Type owner, string field, object? value, int expectedRevision, DeclarativeMemberRange range) =>
        RequestSharedStaticChange(owner.FullName + "::" + field, value, expectedRevision);

    public static bool TryReadSharedStatic<TValue>(string key, out TValue value, out int expectedRevision)
    {
        lock (Gate)
        {
            if (SharedStatics.TryGetValue(key, out var binding))
            {
                expectedRevision = binding.Revision;
                if (TryConvertValue(binding.ValueType, binding.Getter(), out object? normalized) && normalized is TValue typed)
                {
                    value = typed;
                    return true;
                }
            }
        }
        value = default!;
        expectedRevision = 0;
        return false;
    }

    public static bool TryGetSharedStaticRevision(string key, out int revision)
    {
        lock (Gate)
        {
            revision = SharedStatics.TryGetValue(key, out var binding) ? binding.Revision : 0;
            return binding != null;
        }
    }

    public static bool CanWrite(string key)
    {
        lock (Gate)
            return SharedStatics.TryGetValue(key, out var binding) &&
                (!binding.HostMemberChecked || (!(TestIsSpectatorOverride?.Invoke() ?? CoopPresenceManager.IsLocalSpectator) &&
                    CanReadMember(binding, 0)));
    }

    public static void RegisterLocalPreference<TValue>(Type declaringType, string key,
        Func<TValue> getter, Action<TValue> setter) =>
        RegisterLocalDisplayPreference(key, declaringType, getter, setter);

    private static bool RequestSharedStaticChange<TValue>(string key, TValue newValue, int? expectedRevision)
    {
        SharedStaticBinding? binding;
        lock (Gate)
        {
            if (!SharedStatics.TryGetValue(key, out binding))
                return false;
            if (binding.HostMemberChecked && expectedRevision is null) return false;
            if (!TryConvertValue(binding.ValueType, newValue, out object? normalized) || !ValueInRange(binding, normalized))
                return false;
            newValue = (TValue)normalized!;
        }

        string corrKey = $"t205.static:{key}";
        string modId = ModOperationTracer.ResolveSourceModId(binding.OwnerType);
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isSpectator = TestIsSpectatorOverride?.Invoke() ?? CoopPresenceManager.IsLocalSpectator;
        if (isSpectator || binding.HostMemberChecked && !CanReadMember(binding, 0))
        {
            ModOperationTracer.Shared.RecordSpectatorDenied(corrKey, modId, "SharedStatic:" + key, binding.OwnerType.Name);
            return false;
        }

        ModOperationTracer.Shared.BeginOperation(corrKey, modId, "SharedStatic:" + key, binding.OwnerType.FullName ?? binding.OwnerType.Name, Convert.ToString(newValue, CultureInfo.InvariantCulture) ?? "null");
        if (isClient)
        {
            string? raw = SerializeScalar(binding.ValueType, newValue);
            byte[] wire = binding.HostMemberChecked ? EncodeScopedStatic(key, binding.MemberSignature!, expectedRevision!.Value, raw)
                : EncodeKeyValue(key, raw);
            bool sent = TestSendToHostOverride != null ? TestSendToHostOverride(ChannelStaticSetReq, wire)
                : CommandSessionBridge.SendCustomModToHost(ChannelStaticSetReq, wire);
            ModOperationTracer.Shared.RecordClientSendResult(corrKey, sent);
            return sent;
        }

        if (!ApplyHostStatic(binding, newValue, expectedRevision, out int revision, out string? rawValue))
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "RevisionOrValueRejected");
            return false;
        }
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        BroadcastSharedStaticFromHost(binding, rawValue!, revision);
        return true;
    }

    private static bool ApplyHostStatic(SharedStaticBinding binding, object? value, int? expected, out int revision, out string? raw)
    {
        lock (Gate)
        {
            revision = binding.Revision;
            raw = null;
            if (expected.HasValue && expected.Value != binding.Revision || !TryConvertValue(binding.ValueType, value, out object? normalized) || !ValueInRange(binding, normalized))
                return false;
            binding.Setter(normalized);
            binding.Revision = revision = checked(binding.Revision + 1);
            raw = SerializeScalar(binding.ValueType, binding.Getter());
            return true;
        }
    }

    private static bool CanReadMember(SharedStaticBinding binding, int peer)
    {
        if (!binding.HostMemberChecked) return true;
        if (peer == 0)
        {
            if (TestLocalMemberWriteAllowedOverride != null) return TestLocalMemberWriteAllowedOverride(binding.OwnerType);
            if (TestHostMemberWriteAllowedOverride != null) return TestHostMemberWriteAllowedOverride(peer, binding.OwnerType);
            return ModInputBindings.LocalMemberWriteAllowed(binding.OwnerType);
        }
        return TestHostMemberWriteAllowedOverride?.Invoke(peer, binding.OwnerType) ??
            ModInputBindings.HostMemberWriteAllowed(peer, binding.OwnerType);
    }

    public static Func<int, Type, bool>? TestHostMemberWriteAllowedOverride { get; set; }
    public static Func<Type, bool>? TestLocalMemberWriteAllowedOverride { get; set; }
    private static readonly HashSet<string> HostHudResponseKeys = new(StringComparer.Ordinal);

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
        if (binding.HostMemberChecked && !IsMemberArgumentValid(argumentPayload))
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

            byte[] wire = binding.HostMemberChecked
                ? EncodeScopedHud(actionKey, actualHudType.AssemblyQualifiedName ?? actualHudType.FullName ?? actualHudType.Name, binding.MemberSignature!, argumentPayload ?? string.Empty)
                : EncodeHudAction(actionKey, actualHudType.AssemblyQualifiedName ?? actualHudType.FullName ?? actualHudType.Name, argumentPayload ?? string.Empty);
            bool sent = TestSendToHostOverride != null
                ? TestSendToHostOverride(ChannelHudActionReq, wire)
                : CommandSessionBridge.SendCustomModToHost(ChannelHudActionReq, wire);
            ModOperationTracer.Shared.RecordClientSendResult(corrKey, sent);
            return sent;
        }

        // Host direct invocation: executes once on Host!
        if (binding.HostMemberChecked && !CanLocalTypeWrite(actualHudType)) return false;
        if (isSpectator)
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "LocalSpectatorDenied");
            return false;
        }
        binding.HostHandler(0, actualHudType, argumentPayload ?? string.Empty);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        return true;
    }

    public static void HandleStaticSetOnHost(int peerId, CustomModSyncPayload payload)
    {
        if (!TryDecodeScopedStatic(payload.Data, out string scopedKey, out string signature, out int expected, out string scopedValue))
        {
            if (payload.Data is { Length: > 0 } && payload.Data[0] == 0xF5) return;
        }
        else
        {
            string corr = $"t205.static:{scopedKey}";
            bool control = TestHostCanPeerControlOverride?.Invoke(peerId) ?? PeerPermissionManager.Shared.CanControl(peerId);
            SharedStaticBinding? member;
            lock (Gate) SharedStatics.TryGetValue(scopedKey, out member);
            if (!control || member == null || !member.HostMemberChecked || payload.HostEpoch != RimCoopSession.HostEpoch ||
                !string.Equals(member.MemberSignature, signature, StringComparison.Ordinal) ||
                !CanReadMember(member, peerId))
            {
                ModOperationTracer.Shared.RecordHostRuling(corr, false, "PeerOrMemberScopeDenied");
                return;
            }
            if (!TryDeserializeScalar(member.ValueType, scopedValue, out object? value) ||
                !ApplyHostStatic(member, value, expected, out int revision, out string? raw))
            {
                ModOperationTracer.Shared.RecordHostRuling(corr, false, "InvalidValueOrRevision");
                return;
            }
            ModOperationTracer.Shared.RecordHostRuling(corr, true);
            BroadcastSharedStaticFromHost(member, raw!, revision);
            return;
        }
        if (!TryDecodeKeyValue(payload.Data, out string key, out string rawVal))
            return;

        SharedStaticBinding? legacyMember;
        lock (Gate) SharedStatics.TryGetValue(key, out legacyMember);
        if (legacyMember?.HostMemberChecked == true) return;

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
        binding.Revision++;
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
        BroadcastSharedStaticFromHost(binding, SerializeScalar(binding.ValueType, binding.Getter()), binding.Revision);
    }

    public static void HandleStaticBroadcastOnClient(CustomModSyncPayload payload)
    {
        if (TryDecodeVersionedBroadcast(payload.Data, out string scopedKey, out string scopedValue, out int revision))
        {
            if (payload.HostEpoch != RimCoopSession.HostEpoch) return;
            lock (Gate)
        {
            if (!SharedStatics.TryGetValue(scopedKey, out var member) || !member.HostMemberChecked ||
                revision <= member.Revision) return;
            if (!TryDeserializeScalar(member.ValueType, scopedValue, out object? value) || !ValueInRange(member, value)) return;
            MirrorSyncRuntime.RunAsRemoteApply(() => member.Setter(value));
            member.Revision = revision;
        }
            ModOperationTracer.Shared.RecordClientApplyResult($"t205.static:{scopedKey}", true);
            return;
        }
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
        if (TryDecodeScopedHud(payload.Data, out string scopedKey, out string scopedType, out string signature, out string scopedArg))
        {
            string corr = $"t205.hud:{scopedKey}";
            HostHudActionBinding? action;
            lock (Gate) HudActions.TryGetValue(scopedKey, out action);
            Type? actual = ModInputBindings.ResolveHostMember(scope: scopedType);
            if (!(TestHostCanPeerControlOverride?.Invoke(peerId) ?? PeerPermissionManager.Shared.CanControl(peerId)) ||
                action == null || !action.HostMemberChecked || actual == null || payload.HostEpoch != RimCoopSession.HostEpoch ||
                !action.BaseHudType.IsAssignableFrom(actual) ||
                !string.Equals(signature, action.MemberSignature, StringComparison.Ordinal) ||
                !(TestHostMemberWriteAllowedOverride?.Invoke(peerId, actual) ?? ModInputBindings.HostMemberWriteAllowed(peerId, actual)) || !IsMemberArgumentValid(scopedArg))
            {
                ModOperationTracer.Shared.RecordHostRuling(corr, false, "HudMemberOrActualTypeDenied");
                return;
            }
            action.HostHandler(peerId, actual, scopedArg);
            ModOperationTracer.Shared.RecordHostRuling(corr, true);
            return;
        }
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
        if (!binding.BaseHudType.IsAssignableFrom(resolvedHudType) || binding.HostMemberChecked)
        {
            ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: false, rejectReason: "IncompatibleHudSubtype");
            return;
        }

        binding.HostHandler(peerId, resolvedHudType, arg);
        ModOperationTracer.Shared.RecordHostRuling(corrKey, accepted: true);
    }

    public static bool CanRead(string key)
    {
        lock (Gate) return SharedStatics.ContainsKey(key);
    }

    internal static void ResetCompatibilityForTests()
    {
        TestHostMemberWriteAllowedOverride = null;
        TestLocalMemberWriteAllowedOverride = null;
        TestIsClientOverride = null;
        TestIsSpectatorOverride = null;
        TestHostCanPeerControlOverride = null;
        TestSendToHostOverride = null;
        TestBroadcastToClientsOverride = null;
    }

    private static void BroadcastSharedStaticFromHost(SharedStaticBinding binding, string serializedVal, int revision)
    {
        byte[] wire = binding.HostMemberChecked ? EncodeVersionedBroadcast(binding.Key, serializedVal, revision) : EncodeKeyValue(binding.Key, serializedVal);
        string corrKey = $"t205.static:{binding.Key}";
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

    private static MemberInfo? FindMember(Type type, string member)
    {
        for (Type? current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            FieldInfo? field = current.GetField(member, StaticAll | BindingFlags.DeclaredOnly);
            if (field != null) return field;
            PropertyInfo? property = current.GetProperty(member, StaticAll | BindingFlags.DeclaredOnly);
            if (property != null) return property;
        }
        return null;
    }

    private static bool TryConvertValue(Type target, object? value, out object? normalized)
    {
        normalized = null;
        if (value == null) return target == typeof(string) && (normalized = string.Empty) != null;
        try
        {
            if (target == typeof(string))
            {
                if (value is not string text || text.Length > 4096) return false;
                normalized = text;
                return true;
            }
            if (target == typeof(bool))
            {
                if (value is not bool flag) return false;
                normalized = flag;
                return true;
            }
            if (target == typeof(int) && value is int intValue)
            {
                normalized = intValue;
                return true;
            }
            if (target == typeof(long) && value is long longValue)
            {
                normalized = longValue;
                return true;
            }
            if (target == typeof(float) && value is float floatValue)
            {
                if (!float.IsFinite(floatValue)) return false;
                normalized = floatValue;
                return true;
            }
            if (target.IsEnum && value.GetType() == target && Enum.IsDefined(target, value))
            {
                normalized = value;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException) { return false; }
    }

    private static bool ValueInRange(SharedStaticBinding binding, object? value)
    {
        if (!binding.HostMemberChecked) return true;
        var range = binding.Range;
        if (value is string text) return text.Length <= range.MaximumStringLength;
        if (binding.ValueType == typeof(bool)) return true;
        double numeric;
        try { numeric = Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return false; }
        if (!double.IsFinite(numeric)) return false;
        if (binding.ValueType == typeof(int) || binding.ValueType == typeof(long) || binding.ValueType.IsEnum)
            return numeric >= (range.Minimum ?? long.MinValue) && numeric <= (range.Maximum ?? long.MaxValue);
        // A float range does not round an out-of-range value into an allowed discrete value.
        return numeric >= (range.Minimum ?? float.MinValue) && numeric <= (range.Maximum ?? float.MaxValue);
    }

    private static bool IsMemberArgumentValid(string? argument) =>
        argument != null && argument.Length <= 4096 && argument.IndexOf('\0') < 0;

    private static bool CanLocalTypeWrite(Type type) =>
        TestLocalMemberWriteAllowedOverride?.Invoke(type) ?? ModInputBindings.LocalMemberWriteAllowed(type);

    private static byte[] EncodeScopedStatic(string key, string signature, int revision, string value)
    {
        if (key.Length > 160 || signature.Length > 300 || revision < 0) throw new ArgumentOutOfRangeException(nameof(key));
        using var stream = new MemoryStream(128);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write((byte)0xF5);
        writer.Write(key);
        writer.Write(signature);
        writer.Write(revision);
        writer.Write(value);
        return stream.ToArray();
    }

    private static bool TryDecodeScopedStatic(ReadOnlySpan<byte> data, out string key, out string signature, out int revision, out string value)
    {
        key = signature = value = string.Empty;
        revision = 0;
        if (data.Length < 6 || data[0] != 0xF5) return false;
        try
        {
            using var stream = new MemoryStream(data.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            reader.ReadByte();
            key = reader.ReadString();
            signature = reader.ReadString();
            revision = reader.ReadInt32();
            value = reader.ReadString();
            return stream.Position == stream.Length && revision >= 0 && key.Length is > 0 and <= 160 && signature.Length <= 300 && value.Length <= 4096;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DecoderFallbackException) { return false; }
    }

    private static byte[] EncodeVersionedBroadcast(string key, string value, int revision)
    {
        using var stream = new MemoryStream(80);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write((byte)0xF6);
        writer.Write(key);
        writer.Write(value);
        writer.Write(revision);
        return stream.ToArray();
    }

    private static bool TryDecodeVersionedBroadcast(ReadOnlySpan<byte> data, out string key, out string value, out int revision)
    {
        key = value = string.Empty;
        revision = 0;
        if (data.Length < 10 || data[0] != 0xF6) return false;
        try
        {
            using var stream = new MemoryStream(data.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            reader.ReadByte();
            key = reader.ReadString();
            value = reader.ReadString();
            revision = reader.ReadInt32();
            return stream.Position == stream.Length && key.Length is > 0 and <= 160 && value.Length <= 4096 && revision >= 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DecoderFallbackException) { return false; }
    }

    private static byte[] EncodeScopedHud(string key, string type, string signature, string argument)
    {
        using var stream = new MemoryStream(128);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write((byte)0xF7);
        writer.Write(key);
        writer.Write(type);
        writer.Write(signature);
        writer.Write(argument);
        return stream.ToArray();
    }

    private static bool TryDecodeScopedHud(ReadOnlySpan<byte> data, out string key, out string type, out string signature, out string argument)
    {
        key = type = signature = argument = string.Empty;
        if (data.Length < 5 || data[0] != 0xF7) return false;
        try
        {
            using var stream = new MemoryStream(data.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            reader.ReadByte();
            key = reader.ReadString();
            type = reader.ReadString();
            signature = reader.ReadString();
            argument = reader.ReadString();
            return stream.Position == stream.Length && key.Length is > 0 and <= 160 &&
                type.Length is > 0 and <= 400 && signature.Length is > 0 and <= 300 && IsMemberArgumentValid(argument);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DecoderFallbackException) { return false; }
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
