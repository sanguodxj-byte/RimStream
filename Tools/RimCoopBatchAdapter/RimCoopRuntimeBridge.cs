using System.Buffers.Binary;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RimWorld;
using Verse;

namespace RimCompatBatchRunner;

/// <summary>
/// Runtime reflection bridge into RimCoop telemetry, sector digest capture,
/// carrier state inspection, and client IntentResult observation without compile-time coupling.
/// </summary>
public static class RimCoopRuntimeBridge
{
    private const BindingFlags AllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private const int AllSectorsIndex = -1;
    public const byte DesignatorInvokePacketByte = 35;
    public const byte IntentResultPacketByte = 50;
    private const byte IntentResultWireVersion = 1;
    private const int MaxAcceptedCellMaskBytes = 512;
    private const int MaxFieldNameBytes = 64;
    private const int MaxObservedIntentResults = 8192;

    private static readonly string[] RequiredDigestPropertyNames =
    [
        "ThingId",
        "DefName",
        "IsPawn",
        "HoldingHash",
        "HealthHash",
        "CompValueHash",
        "ReferenceHash"
    ];

    private static readonly object BindSync = new();
    private static bool _bindAttempted;
    private static Assembly? _rimCoopAsm;

    private static Type? _sessionType;
    private static Type? _bootstrapType;
    private static Type? _reconcilerType;
    private static Type? _repairerType;
    private static Type? _replayType;
    private static Type? _syncRuntimeType;
    private static Type? _faultRegistryType;
    private static Type? _syncFaultTrackerType;
    private static Type? _designatorGuardType;
    private static Type? _frameHitchMonitorType;
    private static Type? _relayType;
    private static Type? _permissionType;
    private static Type? _intentRouterType;
    private static Type? _task3SessionType;

    private static MethodInfo? _captureSectorDigestsMethod;
    private static MethodInfo? _captureColonySubstateDigestsMethod;
    private static MethodInfo? _syncFaultGetCategoryCountMethod;
    private static Type? _syncFaultCategoryEnumType;
    private static MethodInfo? _frameHitchPercentilesMethod;
    private static MethodInfo? _frameHitchRecentSnapshotMethod;
    private static int _captureSectorDigestsParamCount;
    private static bool _digestCaptureBound;
    private static bool _telemetryBindingValid;
    private static bool _intentObserverBound;
    private static string? _bindingError;
    private static Delegate? _clientPacketHandlerDelegate;

    private static MethodInfo? _activeIsolatedCountMethod;
    private static MethodInfo? _requestImmediateFlushMethod;

    private static string _cachedRimCoopSha256 = string.Empty;
    private static string _cachedRunnerSha256 = string.Empty;

    private static readonly object IntentSync = new();
    private static readonly List<ObservedIntentResultRecord> ObservedIntentResults = new();

    private static readonly object StageSync = new();
    private static readonly List<CompatCaseExecutor.StagedCaseHandle> StagedHandles = new();

    private static readonly JsonSerializerOptions JsonWriteOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions JsonReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void RebindForTesting()
    {
        lock (BindSync)
        {
            _bindAttempted = false;
            _rimCoopAsm = null;
            EnsureBound();
        }
    }

    private static void EnsureBound()
    {
        if (_bindAttempted && _rimCoopAsm != null)
            return;

        lock (BindSync)
        {
            if (_rimCoopAsm != null)
                return;

            _bindAttempted = true;
            _rimCoopAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "RimCoop", StringComparison.OrdinalIgnoreCase));
            if (_rimCoopAsm == null)
            {
                _digestCaptureBound = false;
                _telemetryBindingValid = false;
                _intentObserverBound = false;
                _bindingError = "RimCoop assembly not loaded in AppDomain.";
                return;
            }

            var errors = new List<string>();

            _sessionType = _rimCoopAsm.GetType("RimCoop.Core.RimCoopSession");
            _bootstrapType = _rimCoopAsm.GetType("RimCoop.Mirror.MirrorWorldBootstrap");
            _reconcilerType = _rimCoopAsm.GetType("RimCoop.Sync.SectorIntegrityReconciler");
            _repairerType = _rimCoopAsm.GetType("RimCoop.Sync.TargetedIntegrityRepairer");
            _replayType = _rimCoopAsm.GetType("RimCoop.Sync.ShortDisconnectReplayService");
            _syncRuntimeType = _rimCoopAsm.GetType("RimCoop.Sync.MirrorSyncRuntime");
            _faultRegistryType = _rimCoopAsm.GetType("RimCoop.Core.FeatureFaultRegistry");
            _syncFaultTrackerType = _rimCoopAsm.GetType("RimCoop.Sync.SyncFaultTracker");
            _syncFaultCategoryEnumType = _rimCoopAsm.GetType("RimCoop.Sync.SyncFaultCategory");
            _designatorGuardType = _rimCoopAsm.GetType("RimCoop.Core.MirrorDesignatorGuard");
            _frameHitchMonitorType = _rimCoopAsm.GetType("RimCoop.Core.FrameHitchMonitor");
            _relayType = _rimCoopAsm.GetType("RimCoop.Commands.UniversalActionRelay");
            _permissionType = _rimCoopAsm.GetType("RimCoop.Core.PeerPermissionManager");
            _intentRouterType = _rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentRouter");
            _task3SessionType = _rimCoopAsm.GetType("RimCoop.Commands.Task3Session");

            _digestCaptureBound = TryBindCaptureSectorDigestsMethod(
                _reconcilerType,
                out _captureSectorDigestsMethod,
                out _captureSectorDigestsParamCount,
                out string? digestBindErr);
            if (!_digestCaptureBound && !string.IsNullOrWhiteSpace(digestBindErr))
                errors.Add(digestBindErr);

            _captureColonySubstateDigestsMethod = _reconcilerType?.GetMethod(
                "CaptureColonySubstateDigests",
                AllFlags,
                null,
                [typeof(Map)],
                null);

            if (_syncFaultTrackerType != null && _syncFaultCategoryEnumType != null)
            {
                _syncFaultGetCategoryCountMethod = _syncFaultTrackerType.GetMethod(
                    "GetCategoryCount",
                    AllFlags,
                    null,
                    [_syncFaultCategoryEnumType],
                    null);
            }

            _frameHitchPercentilesMethod = _frameHitchMonitorType?.GetMethod(
                "ComputePercentiles",
                AllFlags,
                null,
                Type.EmptyTypes,
                null);
            _frameHitchRecentSnapshotMethod = _frameHitchMonitorType?.GetMethod(
                "GetRecentHitchesSnapshot",
                AllFlags,
                null,
                Type.EmptyTypes,
                null);

            _activeIsolatedCountMethod = _faultRegistryType?.GetMethod("ActiveIsolatedCount", AllFlags, null, [typeof(long)], null);

            var hostPubProp = _syncRuntimeType?.GetProperty("HostPublisher", AllFlags);
            _requestImmediateFlushMethod = hostPubProp?.PropertyType.GetMethod("RequestImmediateFlush", AllFlags, null, Type.EmptyTypes, null);

            _telemetryBindingValid = ValidateTelemetryMembers(errors);
            _intentObserverBound = TryAttachClientPacketObserver(errors);
            _bindingError = errors.Count > 0 ? string.Join("; ", errors) : null;

            _cachedRimCoopSha256 = ComputeFileSha256Safe(SafeAssemblyLocation(_rimCoopAsm));
            _cachedRunnerSha256 = ComputeFileSha256Safe(SafeAssemblyLocation(typeof(RimCoopRuntimeBridge).Assembly));
        }
    }

    public static bool TryBindCaptureSectorDigestsMethod(
        Type? reconcilerType,
        out MethodInfo? method,
        out int paramCount,
        out string? error)
    {
        method = null;
        paramCount = 0;
        error = null;

        if (reconcilerType == null)
        {
            error = "SectorIntegrityReconciler type missing.";
            return false;
        }

        MethodInfo? candidate = reconcilerType.GetMethod(
            "CaptureSectorDigests",
            AllFlags,
            null,
            [typeof(Map), typeof(int), typeof(Func<int, bool>), typeof(HashSet<int>)],
            null);

        if (candidate == null)
        {
            var methods = reconcilerType.GetMethods(AllFlags)
                .Where(m => string.Equals(m.Name, "CaptureSectorDigests", StringComparison.Ordinal))
                .OrderByDescending(m => m.GetParameters().Length)
                .ToList();

            for (int i = 0; i < methods.Count; i++)
            {
                var ps = methods[i].GetParameters();
                if (ps.Length < 2 || ps[1].ParameterType != typeof(int))
                    continue;
                bool trailingNullable = true;
                for (int p = 2; p < ps.Length; p++)
                {
                    if (ps[p].ParameterType.IsValueType && Nullable.GetUnderlyingType(ps[p].ParameterType) == null)
                    {
                        trailingNullable = false;
                        break;
                    }
                }
                if (trailingNullable)
                {
                    candidate = methods[i];
                    break;
                }
            }
        }

        if (candidate == null)
        {
            error = "CaptureSectorDigests compatible method overload not found on SectorIntegrityReconciler.";
            return false;
        }

        Type? elemType = ResolveEnumerableElementType(candidate.ReturnType);
        if (elemType == null)
        {
            error = $"CaptureSectorDigests return type '{candidate.ReturnType.FullName}' is not a typed enumerable.";
            return false;
        }

        for (int i = 0; i < RequiredDigestPropertyNames.Length; i++)
        {
            string propName = RequiredDigestPropertyNames[i];
            if (elemType.GetProperty(propName, AllFlags) == null)
            {
                error = $"Digest element type '{elemType.FullName}' missing property '{propName}'.";
                return false;
            }
        }

        method = candidate;
        paramCount = candidate.GetParameters().Length;
        return true;
    }

    private static Type? ResolveEnumerableElementType(Type returnType)
    {
        if (returnType.IsGenericType)
        {
            var genDef = returnType.GetGenericTypeDefinition();
            if (genDef == typeof(List<>) || genDef == typeof(IReadOnlyList<>) || genDef == typeof(IEnumerable<>) || genDef == typeof(IList<>))
                return returnType.GetGenericArguments()[0];
        }

        var iface = returnType.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        return iface?.GetGenericArguments()[0];
    }

    private static bool ValidateTelemetryMembers(List<string> errors)
    {
        int before = errors.Count;
        RequireMember(_sessionType, "RimCoopSession", "Role", errors);
        RequireMember(_sessionType, "RimCoopSession", "HostEpoch", errors);
        RequireMember(_sessionType, "RimCoopSession", "ServerId", errors);
        RequireMember(_sessionType, "RimCoopSession", "IsHost", errors);
        RequireMember(_sessionType, "RimCoopSession", "IsMirrorClient", errors);
        RequireMember(_sessionType, "RimCoopSession", "IsClientConnected", errors);
        RequireMember(_sessionType, "RimCoopSession", "IsClientAuthenticated", errors);
        RequireMember(_sessionType, "RimCoopSession", "LocalPeerId", errors);
        RequireMember(_sessionType, "RimCoopSession", "AuthenticatedPeerCount", errors);

        RequireMember(_bootstrapType, "MirrorWorldBootstrap", "IsCurrentGameMirror", errors);
        RequireMember(_bootstrapType, "MirrorWorldBootstrap", "IsMirrorWorldReady", errors);
        RequireMember(_bootstrapType, "MirrorWorldBootstrap", "IsMirrorWorldLoading", errors);
        RequireMember(_bootstrapType, "MirrorWorldBootstrap", "CurrentWorldRevision", errors);

        RequireMember(_reconcilerType, "SectorIntegrityReconciler", "Shared", errors);
        RequireMember(_reconcilerType, "SectorIntegrityReconciler", "ProbesSent", errors);
        RequireMember(_reconcilerType, "SectorIntegrityReconciler", "ReportsEvaluated", errors);
        RequireMember(_reconcilerType, "SectorIntegrityReconciler", "MismatchesDetected", errors);

        RequireMember(_repairerType, "TargetedIntegrityRepairer", "Shared", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "RepairBatchesSent", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "RepairOpsApplied", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "RepairsConverged", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "QueueRejections", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "SnapshotFallbacksTriggered", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "SnapshotFallbacksThrottled", errors);
        RequireMember(_repairerType, "TargetedIntegrityRepairer", "LastFallbackReason", errors);

        RequireMember(_replayType, "ShortDisconnectReplayService", "Shared", errors);
        RequireMember(_replayType, "ShortDisconnectReplayService", "CurrentHostStateSeq", errors);
        RequireMember(_replayType, "ShortDisconnectReplayService", "ClientLastContiguousStateSeq", errors);
        RequireMember(_replayType, "ShortDisconnectReplayService", "ResumeFallbackCount", errors);
        RequireMember(_replayType, "ShortDisconnectReplayService", "LastFallbackReason", errors);

        RequireMember(_faultRegistryType, "FeatureFaultRegistry", "Shared", errors);
        RequireMember(_faultRegistryType, "FeatureFaultRegistry", "Count", errors);
        if (_activeIsolatedCountMethod == null)
            errors.Add("FeatureFaultRegistry.ActiveIsolatedCount(long) missing.");

        RequireMember(_relayType, "UniversalActionRelay", "RegisteredCount", errors);
        if (!HasMember(_relayType, "FailedInstallAttempts") &&
            _relayType?.GetMethod("AuditRegistrations", AllFlags, null, Type.EmptyTypes, null) == null &&
            _relayType?.GetMethod("GetMismatches", AllFlags, null, Type.EmptyTypes, null) == null &&
            !HasMember(_relayType, "MismatchCount"))
        {
            errors.Add("UniversalActionRelay.FailedInstallAttempts/AuditRegistrations missing.");
        }

        RequireMember(_permissionType, "PeerPermissionManager", "Shared", errors);
        RequireMember(_permissionType, "PeerPermissionManager", "SpectatorRejectedCount", errors);
        RequireMember(_permissionType, "PeerPermissionManager", "ConflictRejectedCount", errors);

        RequireMember(_intentRouterType, "UniversalIntentRouter", "Shared", errors);
        RequireMember(_intentRouterType, "UniversalIntentRouter", "CurrentClientSequence", errors);

        if (_task3SessionType == null ||
            (!HasMember(_task3SessionType, "_confirmedSnapshotId") &&
             _task3SessionType.GetMethod("TryGetCurrentSnapshotId", AllFlags) == null))
        {
            errors.Add("Task3Session._confirmedSnapshotId/TryGetCurrentSnapshotId missing.");
        }

        if (_requestImmediateFlushMethod == null)
            errors.Add("MirrorSyncRuntime.HostPublisher.RequestImmediateFlush() missing.");

        return errors.Count == before;
    }

    private static bool HasMember(Type? type, string name) =>
        type != null && (type.GetProperty(name, AllFlags) != null || type.GetField(name, AllFlags) != null);

    private static void RequireMember(Type? type, string typeLabel, string memberName, List<string> errors)
    {
        if (type == null)
        {
            errors.Add($"{typeLabel} type missing.");
            return;
        }
        if (!HasMember(type, memberName))
            errors.Add($"{typeLabel}.{memberName} missing.");
    }

    private static bool TryAttachClientPacketObserver(List<string> errors)
    {
        if (_sessionType == null)
        {
            errors.Add("RimCoopSession missing for ClientPacketReceived observer.");
            return false;
        }

        if (_clientPacketHandlerDelegate != null)
            return true;

        try
        {
            var evt = _sessionType.GetEvent("ClientPacketReceived", AllFlags);
            if (evt?.EventHandlerType == null)
            {
                errors.Add("RimCoopSession.ClientPacketReceived event missing.");
                return false;
            }

            var invoke = evt.EventHandlerType.GetMethod("Invoke");
            var ps = invoke?.GetParameters();
            if (ps == null || ps.Length != 2)
            {
                errors.Add("RimCoopSession.ClientPacketReceived unexpected signature.");
                return false;
            }

            var targetMethod = typeof(RimCoopRuntimeBridge).GetMethod(nameof(OnReflectiveClientPacketReceived), AllFlags);
            if (targetMethod == null)
            {
                errors.Add("Internal packet observer callback missing.");
                return false;
            }

            var pWelcome = Expression.Parameter(ps[0].ParameterType, "welcome");
            var pPacket = Expression.Parameter(ps[1].ParameterType, "packet");
            var body = Expression.Call(
                targetMethod,
                Expression.Convert(pWelcome, typeof(object)),
                Expression.Convert(pPacket, typeof(object)));
            var compiled = Expression.Lambda(evt.EventHandlerType, body, pWelcome, pPacket).Compile();
            evt.AddEventHandler(null, compiled);
            _clientPacketHandlerDelegate = compiled;
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to bind ClientPacketReceived observer: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void OnReflectiveClientPacketReceived(object? welcome, object? packet)
    {
        if (packet == null) return;
        try
        {
            var pktType = packet.GetType();
            object? rawType = ReadMember(pktType, packet, "Type");
            if (rawType == null) return;
            byte packetByte = Convert.ToByte(rawType);
            if (packetByte != IntentResultPacketByte) return;

            if (ReadMember(pktType, packet, "Payload") is not byte[] payload)
                return;

            string serverId = string.Empty;
            long welcomeEpoch = 0;
            if (welcome != null)
            {
                var wType = welcome.GetType();
                serverId = NormalizeGuidString(ReadMember(wType, welcome, "ServerId"));
                welcomeEpoch = ReadLong(wType, welcome, "HostEpoch");
            }
            if (string.IsNullOrEmpty(serverId))
                serverId = NormalizeGuidString(ReadMember(_sessionType, null, "ServerId"));
            if (welcomeEpoch <= 0)
                welcomeEpoch = ReadLong(_sessionType, null, "HostEpoch");

            if (TryDecodeIntentResultWire(payload, serverId, welcomeEpoch, out var record, out _) && record != null)
            {
                RecordObservedIntentResult(record);
            }
        }
        catch
        {
            // Keep read-only packet observer non-intrusive.
        }
    }

    public static bool TryDecodeIntentResultWire(
        ReadOnlySpan<byte> data,
        string serverId,
        long welcomeHostEpoch,
        out ObservedIntentResultRecord? record,
        out string? error)
    {
        record = null;
        error = null;

        if (data.Length < 61)
        {
            error = $"Payload too short ({data.Length} < 61).";
            return false;
        }

        try
        {
            int offset = 0;
            byte version = data[offset++];
            if (version != IntentResultWireVersion)
            {
                error = $"Unsupported wire version {version}.";
                return false;
            }

            long scopeEpoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
            offset += 8;
            var snapshotGuid = new Guid(data.Slice(offset, 16));
            offset += 16;
            int mapId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            int mapGeneration = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            byte originalPacket = data[offset++];
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
            offset += 8;
            byte decisionCode = data[offset++];
            if (decisionCode > 3)
            {
                error = $"Invalid IntentDecision code {decisionCode}.";
                return false;
            }

            long authorityVersion = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
            offset += 8;
            ushort maskLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;
            if (maskLength > MaxAcceptedCellMaskBytes || offset + maskLength + 5 > data.Length)
            {
                error = "Invalid accepted cell mask length.";
                return false;
            }

            var maskSpan = data.Slice(offset, maskLength);
            int bitCount = 0;
            for (int i = 0; i < maskSpan.Length; i++)
                bitCount += System.Numerics.BitOperations.PopCount(maskSpan[i]);
            offset += maskLength;

            int numericValue = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            byte nameLength = data[offset++];
            if (nameLength == 0 || nameLength > MaxFieldNameBytes || offset + nameLength != data.Length)
            {
                error = "Invalid field name length.";
                return false;
            }

            string fieldName = Encoding.UTF8.GetString(data.Slice(offset, nameLength));
            if (scopeEpoch <= 0 || snapshotGuid == Guid.Empty || sequence <= 0 || authorityVersion < 0)
            {
                error = "Envelope failed positive scope/sequence validation.";
                return false;
            }
            if (originalPacket is not (30 or 35 or 37))
            {
                error = $"Unsupported original packet {originalPacket}.";
                return false;
            }
            if (decisionCode == 2 && bitCount == 0)
            {
                error = "PartiallyAccepted decision requires non-zero mask bit.";
                return false;
            }

            string decisionName = decisionCode switch
            {
                0 => "Rejected",
                1 => "Accepted",
                2 => "PartiallyAccepted",
                3 => "Unknown",
                _ => "Invalid"
            };

            record = new ObservedIntentResultRecord
            {
                ReceivedAtUtc = DateTime.UtcNow.ToString("O"),
                ServerId = serverId ?? string.Empty,
                WelcomeHostEpoch = welcomeHostEpoch,
                ScopeHostEpoch = scopeEpoch,
                ScopeSnapshotId = snapshotGuid.ToString("D"),
                ScopeMapId = mapId,
                ScopeMapGeneration = mapGeneration,
                OriginalPacket = originalPacket,
                OriginalSequence = sequence,
                DecisionCode = decisionCode,
                Decision = decisionName,
                AuthorityVersion = authorityVersion,
                AcceptedCellMaskBytes = maskLength,
                AcceptedCellBitCount = bitCount,
                NumericValue = numericValue,
                FieldName = fieldName
            };
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static void RecordObservedIntentResult(ObservedIntentResultRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (IntentSync)
        {
            ObservedIntentResults.Add(record);
            while (ObservedIntentResults.Count > MaxObservedIntentResults)
                ObservedIntentResults.RemoveAt(0);
        }
    }

    public static void ClearObservedIntentResults()
    {
        lock (IntentSync)
        {
            ObservedIntentResults.Clear();
        }
    }

    public static List<ObservedIntentResultRecord> GetObservedIntentResultsSnapshot()
    {
        lock (IntentSync)
        {
            return new List<ObservedIntentResultRecord>(ObservedIntentResults);
        }
    }

    public static (ObservedIntentResultRecord? Matched, string? MismatchReason) MatchObservedIntentResult(
        string expectedServerId,
        long expectedHostEpoch,
        string expectedSnapshotId,
        int expectedMapId,
        byte expectedOriginalPacket,
        long expectedSequence,
        string? expectedFieldSubstring)
    {
        if (expectedSequence <= 0)
            return (null, "invalid_expected_sequence");

        List<ObservedIntentResultRecord> snapshot;
        lock (IntentSync)
        {
            snapshot = new List<ObservedIntentResultRecord>(ObservedIntentResults);
        }

        string? nearMissReason = null;
        for (int i = snapshot.Count - 1; i >= 0; i--)
        {
            var r = snapshot[i];
            if (r.OriginalSequence != expectedSequence)
                continue;

            if (r.OriginalPacket != expectedOriginalPacket)
            {
                nearMissReason ??= $"packet_mismatch:{r.OriginalPacket}!={expectedOriginalPacket}";
                continue;
            }
            if (expectedHostEpoch <= 0 || r.ScopeHostEpoch != expectedHostEpoch ||
                (r.WelcomeHostEpoch > 0 && r.WelcomeHostEpoch != expectedHostEpoch))
            {
                nearMissReason ??= $"epoch_mismatch:{r.ScopeHostEpoch}!={expectedHostEpoch}";
                continue;
            }
            if (!string.IsNullOrWhiteSpace(expectedServerId) &&
                !string.IsNullOrWhiteSpace(r.ServerId) &&
                !string.Equals(r.ServerId, expectedServerId, StringComparison.OrdinalIgnoreCase))
            {
                nearMissReason ??= $"server_id_mismatch:{r.ServerId}!={expectedServerId}";
                continue;
            }
            if (!string.IsNullOrWhiteSpace(expectedSnapshotId) &&
                !string.Equals(r.ScopeSnapshotId, expectedSnapshotId, StringComparison.OrdinalIgnoreCase))
            {
                nearMissReason ??= $"snapshot_id_mismatch:{r.ScopeSnapshotId}!={expectedSnapshotId}";
                continue;
            }
            if (expectedMapId < 0 || r.ScopeMapId != expectedMapId)
            {
                nearMissReason ??= $"map_id_mismatch:{r.ScopeMapId}!={expectedMapId}";
                continue;
            }
            if (!string.IsNullOrWhiteSpace(expectedFieldSubstring) &&
                !r.FieldName.Contains(expectedFieldSubstring, StringComparison.Ordinal))
            {
                nearMissReason ??= $"field_name_mismatch:{r.FieldName}";
                continue;
            }

            return (r, null);
        }

        return (null, nearMissReason ?? $"no_intent_result_for_seq_{expectedSequence}");
    }

    public static bool IsRimCoopLoaded
    {
        get
        {
            EnsureBound();
            return _rimCoopAsm != null;
        }
    }

    public static bool IsMirrorClientActive()
    {
        EnsureBound();
        if (_bootstrapType == null) return false;
        return ReadBool(_bootstrapType, null, "IsCurrentGameMirror");
    }

    public static bool IsHostActive()
    {
        EnsureBound();
        if (_sessionType == null) return false;
        return ReadBool(_sessionType, null, "IsHost") ||
               string.Equals(ReadString(_sessionType, null, "Role"), "Host", StringComparison.OrdinalIgnoreCase);
    }

    public static int ReadCurrentClientIntentSequence()
    {
        EnsureBound();
        object? router = ReadMember(_intentRouterType, null, "Shared");
        if (router == null) return 0;
        return (int)ReadLong(_intentRouterType, router, "CurrentClientSequence");
    }

    public static bool RequestImmediateHostFlush()
    {
        EnsureBound();
        if (_syncRuntimeType == null || _requestImmediateFlushMethod == null)
            return false;

        try
        {
            object? hostPub = ReadMember(_syncRuntimeType, null, "HostPublisher");
            if (hostPub == null) return false;
            _requestImmediateFlushMethod.Invoke(hostPub, null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool RequestImmediateAllSectorsIntegrityProbe()
    {
        EnsureBound();
        if (_reconcilerType == null) return false;
        try
        {
            object? reconciler = ReadMember(_reconcilerType, null, "Shared");
            if (reconciler == null) return false;
            var mi = _reconcilerType.GetMethod("RequestImmediateAllSectorsProbe", AllFlags, null, Type.EmptyTypes, null);
            if (mi == null) return false;
            mi.Invoke(reconciler, null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsMirrorWorldCurrentlyLoading()
    {
        EnsureBound();
        if (_bootstrapType == null) return false;
        return ReadBool(_bootstrapType, null, "IsMirrorWorldLoading");
    }

    public static CoopTelemetrySnapshot CaptureTelemetry()
    {
        EnsureBound();
        var perf = PerfTelemetryTracker.GetLatestSnapshot();
        if (_rimCoopAsm == null)
        {
            return new CoopTelemetrySnapshot
            {
                SyncProviderId = "standalone",
                SyncProviderLoaded = false,
                RimCoopLoaded = false,
                DigestCaptureBound = false,
                TelemetryBindingValid = false,
                IntentObserverBound = false,
                BindingError = _bindingError,
                Role = "Standalone",
                Fps = perf.Fps,
                Tps = perf.Tps,
                FpsP50 = perf.FpsP50,
                FpsP95 = perf.FpsP95,
                TpsP50 = perf.TpsP50,
                TpsP95 = perf.TpsP95,
                TargetTps = perf.TargetTps,
                Perf = perf
            };
        }

        object? reconciler = ReadMember(_reconcilerType, null, "Shared");
        object? repairer = ReadMember(_repairerType, null, "Shared");
        object? replay = ReadMember(_replayType, null, "Shared");
        object? faultReg = ReadMember(_faultRegistryType, null, "Shared");
        object? permMgr = ReadMember(_permissionType, null, "Shared");
        object? intentRouter = ReadMember(_intentRouterType, null, "Shared");

        int activeIsolated = 0;
        if (faultReg != null && _activeIsolatedCountMethod != null)
        {
            try
            {
                activeIsolated = Convert.ToInt32(_activeIsolatedCountMethod.Invoke(faultReg, [Environment.TickCount64]) ?? 0);
            }
            catch
            {
                activeIsolated = 0;
            }
        }

        int relayMismatches = 0;
        if (_relayType != null)
        {
            try
            {
                if (HasMember(_relayType, "FailedInstallAttempts"))
                {
                    relayMismatches = (int)ReadLong(_relayType, null, "FailedInstallAttempts");
                }
                else
                {
                    var getMismatches = _relayType.GetMethod("GetMismatches", AllFlags, null, Type.EmptyTypes, null);
                    if (getMismatches?.Invoke(null, null) is ICollection col)
                        relayMismatches = col.Count;
                    else
                        relayMismatches = (int)ReadLong(_relayType, null, "MismatchCount");
                }
            }
            catch
            {
                relayMismatches = 0;
            }
        }

        string serverId = NormalizeGuidString(ReadMember(_sessionType, null, "ServerId"));
        string confirmedSnapId = NormalizeGuidString(ReadMember(_task3SessionType, null, "_confirmedSnapshotId"));
        var frameHitch = CaptureFrameHitchTelemetry();

        return new CoopTelemetrySnapshot
        {
            SyncProviderId = "rimcoop",
            SyncProviderLoaded = true,
            RimCoopLoaded = true,
            DigestCaptureBound = _digestCaptureBound,
            DigestCaptureParamCount = _captureSectorDigestsParamCount,
            SubstateCaptureBound = _captureColonySubstateDigestsMethod != null,
            TelemetryBindingValid = _telemetryBindingValid,
            IntentObserverBound = _intentObserverBound,
            BindingError = _bindingError,
            Role = ReadString(_sessionType, null, "Role"),
            IsHost = ReadBool(_sessionType, null, "IsHost"),
            IsMirrorClient = ReadBool(_sessionType, null, "IsMirrorClient"),
            IsClientConnected = ReadBool(_sessionType, null, "IsClientConnected"),
            IsClientAuthenticated = ReadBool(_sessionType, null, "IsClientAuthenticated"),
            ServerId = serverId,
            HostEpoch = ReadLong(_sessionType, null, "HostEpoch"),
            WorldRevision = ReadLong(_bootstrapType, null, "CurrentWorldRevision"),
            ConfirmedSnapshotId = confirmedSnapId,
            LocalPeerId = (int)ReadLong(_sessionType, null, "LocalPeerId"),
            HostPort = (int)ReadLong(_sessionType, null, "HostPort"),
            AuthenticatedPeerCount = (int)ReadLong(_sessionType, null, "AuthenticatedPeerCount"),
            IsMirrorWorld = ReadBool(_bootstrapType, null, "IsCurrentGameMirror"),
            IsMirrorWorldReady = ReadBool(_bootstrapType, null, "IsMirrorWorldReady"),
            IsMirrorWorldLoading = ReadBool(_bootstrapType, null, "IsMirrorWorldLoading"),
            CurrentHostStateSeq = ReadLong(_replayType, replay, "CurrentHostStateSeq"),
            ClientLastContiguousStateSeq = ReadLong(_replayType, replay, "ClientLastContiguousStateSeq"),
            ActiveCatchupPeerCount = (int)ReadLong(_replayType, replay, "ActiveCatchupPeerCount"),
            CurrentClientIntentSequence = (int)ReadLong(_intentRouterType, intentRouter, "CurrentClientSequence"),
            ProbesSent = ReadLong(_reconcilerType, reconciler, "ProbesSent"),
            ReportsEvaluated = ReadLong(_reconcilerType, reconciler, "ReportsEvaluated"),
            MismatchesDetected = ReadLong(_reconcilerType, reconciler, "MismatchesDetected"),
            RepairBatchesSent = ReadLong(_repairerType, repairer, "RepairBatchesSent"),
            RepairOpsApplied = ReadLong(_repairerType, repairer, "RepairOpsApplied"),
            RepairsConverged = ReadLong(_repairerType, repairer, "RepairsConverged"),
            QueueRejections = ReadLong(_repairerType, repairer, "QueueRejections"),
            SnapshotFallbacksTriggered = ReadLong(_repairerType, repairer, "SnapshotFallbacksTriggered"),
            SnapshotFallbacksThrottled = ReadLong(_repairerType, repairer, "SnapshotFallbacksThrottled"),
            LastFallbackReason = ReadString(_repairerType, repairer, "LastFallbackReason"),
            ResumeFallbackCount = ReadLong(_replayType, replay, "ResumeFallbackCount"),
            LastReplayFallbackReason = ReadString(_replayType, replay, "LastFallbackReason"),
            ActiveIsolatedFaultCount = activeIsolated,
            TotalTrackedFaultCount = (int)ReadLong(_faultRegistryType, faultReg, "Count"),
            SyncFaultTrackerTotal = ReadLong(_syncFaultTrackerType, null, "TotalFaultCount"),
            SyncFaultAuthoritative = ReadSyncFaultCategoryCount(0),
            SyncFaultSerialization = ReadSyncFaultCategoryCount(1),
            SyncFaultTransportSend = ReadSyncFaultCategoryCount(2),
            SyncFaultRemoteApply = ReadSyncFaultCategoryCount(3),
            SyncFaultOptionalReflection = ReadSyncFaultCategoryCount(4),
            SyncFaultVisualFallback = ReadSyncFaultCategoryCount(5),
            DesignatorGuardTrips = (int)ReadLong(_designatorGuardType, null, "Trips"),
            DesignatorGuardResets = (int)ReadLong(_designatorGuardType, null, "Resets"),
            DesignatorGuardRepairs = (int)ReadLong(_designatorGuardType, null, "Repairs"),
            RelayRegistered = (int)ReadLong(_relayType, null, "RegisteredCount"),
            RelayMismatchCount = relayMismatches,
            SpectatorRejectedCount = ReadLong(_permissionType, permMgr, "SpectatorRejectedCount"),
            ConflictRejectedCount = ReadLong(_permissionType, permMgr, "ConflictRejectedCount"),
            Fps = perf.Fps,
            Tps = perf.Tps,
            FpsP50 = perf.FpsP50,
            FpsP95 = perf.FpsP95,
            TpsP50 = perf.TpsP50,
            TpsP95 = perf.TpsP95,
            TargetTps = perf.TargetTps,
            Perf = perf,
            FrameHitch = frameHitch
        };
    }

    public static object CaptureRuntimeCheckOnMainThread()
    {
        EnsureBound();
        var perf = PerfTelemetryTracker.SampleOnMainThread();
        var telemetry = CaptureTelemetry();
        var runnerAsm = typeof(RimCoopRuntimeBridge).Assembly;
        string rimCoopPath = SafeAssemblyLocation(_rimCoopAsm);
        string runnerPath = SafeAssemblyLocation(runnerAsm);
        string saveFolder = string.Empty;
        try { saveFolder = GenFilePaths.SaveDataFolderPath ?? string.Empty; } catch { }

        bool isIsolated = IsSaveDataFolderIsolated(saveFolder);
        var map = Find.CurrentMap;
        var logTotals = CompatLogCapture.ComputeDelta(new LogDeltaCursor(), includeWarnings: true);

        return new
        {
            ok = telemetry.RimCoopLoaded && telemetry.DigestCaptureBound && telemetry.TelemetryBindingValid,
            providerId = telemetry.SyncProviderId,
            programState = Current.ProgramState.ToString(),
            mapId = map?.uniqueID ?? -1,
            mapLiveAndSafe = RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map),
            tick = Find.TickManager?.TicksGame ?? 0,
            saveDataFolderPath = saveFolder,
            isIsolatedRuntime = isIsolated,
            rimCoopAssemblyPath = rimCoopPath,
            rimCoopAssemblyMvid = _rimCoopAsm?.ManifestModule.ModuleVersionId.ToString("D") ?? string.Empty,
            rimCoopAssemblySha256 = _cachedRimCoopSha256,
            runnerAssemblyPath = runnerPath,
            runnerAssemblyMvid = runnerAsm.ManifestModule.ModuleVersionId.ToString("D"),
            runnerAssemblySha256 = _cachedRunnerSha256,
            supportsLedgerRound = true,
            observedIntentResultCount = GetObservedIntentResultsSnapshot().Count,
            logErrorCount = logTotals.ErrorCount,
            logWarningCount = logTotals.WarningCount,
            logSyncFaultCount = logTotals.SyncFaultCount,
            fps = perf.Fps,
            tps = perf.Tps,
            fpsP50 = perf.FpsP50,
            fpsP95 = perf.FpsP95,
            tpsP50 = perf.TpsP50,
            tpsP95 = perf.TpsP95,
            targetTps = perf.TargetTps,
            perf,
            telemetry
        };
    }

    public static bool IsSaveDataFolderIsolated(string? saveFolder) =>
        RuntimeMapInspector.IsSaveDataFolderIsolated(saveFolder);

    public static void AppendTelemetryFaults(
        CoopTelemetrySnapshot? before,
        CoopTelemetrySnapshot? after,
        LogDeltaResult delta)
    {
        if (before == null || after == null || !before.RimCoopLoaded || !after.RimCoopLoaded)
            return;

        long dFallbacks = after.SnapshotFallbacksTriggered - before.SnapshotFallbacksTriggered;
        if (dFallbacks > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] SnapshotFallbacksTriggered +{dFallbacks} (reason={after.LastFallbackReason})",
                dFallbacks > int.MaxValue ? int.MaxValue : (int)dFallbacks);
        }

        long dResumeFallbacks = after.ResumeFallbackCount - before.ResumeFallbackCount;
        if (dResumeFallbacks > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] ResumeFallbackCount +{dResumeFallbacks} (reason={after.LastReplayFallbackReason})",
                dResumeFallbacks > int.MaxValue ? int.MaxValue : (int)dResumeFallbacks);
        }

        int dIsolated = after.ActiveIsolatedFaultCount - before.ActiveIsolatedFaultCount;
        if (dIsolated > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] ActiveIsolatedFaultCount +{dIsolated} (active={after.ActiveIsolatedFaultCount}, total={after.TotalTrackedFaultCount})",
                dIsolated);
        }

        int dRelayMismatch = after.RelayMismatchCount - before.RelayMismatchCount;
        if (dRelayMismatch > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] RelayMismatchCount +{dRelayMismatch}",
                dRelayMismatch);
        }

        long dQueueRej = after.QueueRejections - before.QueueRejections;
        if (dQueueRej > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] RepairQueueRejections +{dQueueRej}",
                dQueueRej > int.MaxValue ? int.MaxValue : (int)dQueueRej);
        }

        // SyncFaultTracker rate-limits log output to 2 entries per 10s window per siteKey.
        // Promote any unlogged / rate-suppressed tracker increments so subsequent failing cases never silently pass.
        long dSyncTracker = after.SyncFaultTrackerTotal - before.SyncFaultTrackerTotal;
        if (dSyncTracker > 0)
        {
            int loggedTrackerLines = 0;
            for (int i = 0; i < delta.SyncFaultMessages.Count; i++)
            {
                if (delta.SyncFaultMessages[i].Contains("[RimCoop.Fault/", StringComparison.OrdinalIgnoreCase))
                    loggedTrackerLines++;
            }
            // Note: a single logged fault may appear in both [verse-sync] and [engine-sync], so check whether ANY
            // [RimCoop.Fault/ log line was observed, or if dSyncTracker exceeds observed unique tracker occurrences.
            int estimatedLoggedTrackerEvents = (loggedTrackerLines + 1) / 2;
            long suppressedCount = dSyncTracker - estimatedLoggedTrackerEvents;
            if (loggedTrackerLines == 0 || suppressedCount > 0)
            {
                long countToAdd = loggedTrackerLines == 0 ? dSyncTracker : suppressedCount;
                long dAuth = after.SyncFaultAuthoritative - before.SyncFaultAuthoritative;
                long dSer = after.SyncFaultSerialization - before.SyncFaultSerialization;
                long dSend = after.SyncFaultTransportSend - before.SyncFaultTransportSend;
                long dApply = after.SyncFaultRemoteApply - before.SyncFaultRemoteApply;
                long dRefl = after.SyncFaultOptionalReflection - before.SyncFaultOptionalReflection;
                long dVis = after.SyncFaultVisualFallback - before.SyncFaultVisualFallback;
                delta.AddSyncFault(
                    $"[rimcoop-telemetry] SyncFaultTracker +{dSyncTracker} (unlogged={countToAdd}, auth=+{dAuth}, ser=+{dSer}, send=+{dSend}, apply=+{dApply}, refl=+{dRefl}, vis=+{dVis})",
                    countToAdd > int.MaxValue ? int.MaxValue : (int)countToAdd);
            }
        }

        int dDesignatorTrips = after.DesignatorGuardTrips - before.DesignatorGuardTrips;
        if (dDesignatorTrips > 0)
        {
            delta.AddSyncFault(
                $"[rimcoop-telemetry] MirrorDesignatorGuard.Trips +{dDesignatorTrips}",
                dDesignatorTrips);
        }
    }

    public static ulong ComputeLiveMapIntegrityQuickHash(Map? map)
    {
        var entries = CaptureEntityDigestsOnMainThread(map);
        if (entries.Count == 0) return 0UL;
        return ComputeDigestListFnv1a(entries);
    }

    public static List<CoopEntityDigestEntry> CaptureEntityDigestsOnMainThread(Map? map)
    {
        _ = TryCaptureEntityDigestsOnMainThread(map, out var entries, out _, out _);
        return entries;
    }

    public static bool TryCaptureEntityDigestsOnMainThread(
        Map? map,
        out List<CoopEntityDigestEntry> entries,
        out int duplicateThingIdCount,
        out string? error)
    {
        entries = new List<CoopEntityDigestEntry>();
        duplicateThingIdCount = 0;
        error = null;

        if (!RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map))
        {
            error = RuntimeSandboxBuilder.DescribeMapSafetyFailure(map);
            return false;
        }

        EnsureBound();
        if (_rimCoopAsm == null)
        {
            error = "RimCoop assembly is not loaded.";
            return false;
        }
        if (!_digestCaptureBound || _reconcilerType == null || _captureSectorDigestsMethod == null)
        {
            error = _bindingError ?? "SectorIntegrityReconciler.CaptureSectorDigests binding is invalid.";
            return false;
        }

        object? reconciler = ReadMember(_reconcilerType, null, "Shared");
        if (reconciler == null)
        {
            error = "SectorIntegrityReconciler.Shared returned null.";
            return false;
        }

        return TryInvokeAndExtractDigests(
            reconciler,
            _captureSectorDigestsMethod,
            map,
            out entries,
            out duplicateThingIdCount,
            out error);
    }

    public static bool TryInvokeAndExtractDigests(
        object? reconciler,
        MethodInfo? captureMethod,
        object? mapArg,
        out List<CoopEntityDigestEntry> entries,
        out int duplicateThingIdCount,
        out string? error)
    {
        entries = new List<CoopEntityDigestEntry>();
        duplicateThingIdCount = 0;
        error = null;

        if (reconciler == null || captureMethod == null)
        {
            error = "Reconciler instance or CaptureSectorDigests method is null.";
            return false;
        }

        try
        {
            int pCount = captureMethod.GetParameters().Length;
            if (pCount < 2)
            {
                error = $"CaptureSectorDigests parameter count ({pCount}) is less than 2.";
                return false;
            }

            var invokeArgs = new object?[pCount];
            invokeArgs[0] = mapArg;
            invokeArgs[1] = AllSectorsIndex;
            for (int i = 2; i < pCount; i++)
                invokeArgs[i] = null;

            object? rawObj = captureMethod.Invoke(reconciler, invokeArgs);
            if (rawObj is not IEnumerable rawList)
            {
                error = "CaptureSectorDigests returned null or non-enumerable value.";
                return false;
            }

            return TryExtractEntityDigestsFromEnumerable(rawList, out entries, out duplicateThingIdCount, out error);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            error = $"CaptureSectorDigests threw {tie.InnerException.GetType().Name}: {tie.InnerException.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"CaptureSectorDigests failed with {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static bool TryExtractEntityDigestsFromEnumerable(
        IEnumerable? rawList,
        out List<CoopEntityDigestEntry> entries,
        out int duplicateThingIdCount,
        out string? error)
    {
        entries = new List<CoopEntityDigestEntry>();
        duplicateThingIdCount = 0;
        error = null;

        if (rawList == null)
        {
            error = "Digest enumerable is null.";
            return false;
        }

        Type? elemType = null;
        PropertyInfo? pThingId = null, pDefName = null, pIsPawn = null, pHolding = null, pHealth = null, pCompVal = null, pRef = null;
        var seenIds = new HashSet<int>();

        foreach (object? item in rawList)
        {
            if (item == null)
            {
                error = "Digest enumerable contained a null element.";
                return false;
            }

            if (elemType == null || item.GetType() != elemType)
            {
                elemType = item.GetType();
                pThingId = elemType.GetProperty("ThingId", AllFlags);
                pDefName = elemType.GetProperty("DefName", AllFlags);
                pIsPawn = elemType.GetProperty("IsPawn", AllFlags);
                pHolding = elemType.GetProperty("HoldingHash", AllFlags);
                pHealth = elemType.GetProperty("HealthHash", AllFlags);
                pCompVal = elemType.GetProperty("CompValueHash", AllFlags);
                pRef = elemType.GetProperty("ReferenceHash", AllFlags);

                if (pThingId == null || pDefName == null || pIsPawn == null ||
                    pHolding == null || pHealth == null || pCompVal == null || pRef == null)
                {
                    error = $"Digest element '{elemType.FullName}' is missing one or more required digest properties.";
                    return false;
                }
            }

            int thingId = Convert.ToInt32(pThingId!.GetValue(item) ?? 0);
            string defName = Convert.ToString(pDefName!.GetValue(item)) ?? string.Empty;
            bool isPawn = Convert.ToBoolean(pIsPawn!.GetValue(item) ?? false);
            ulong holding = Convert.ToUInt64(pHolding!.GetValue(item) ?? 0UL);
            ulong health = Convert.ToUInt64(pHealth!.GetValue(item) ?? 0UL);
            ulong compVal = Convert.ToUInt64(pCompVal!.GetValue(item) ?? 0UL);
            ulong refHash = Convert.ToUInt64(pRef!.GetValue(item) ?? 0UL);

            if (thingId <= 0 || string.IsNullOrWhiteSpace(defName))
            {
                error = $"Invalid entity digest entry (thingId={thingId}, defName='{defName}').";
                return false;
            }

            if (!seenIds.Add(thingId))
                duplicateThingIdCount++;

            entries.Add(new CoopEntityDigestEntry
            {
                ThingId = thingId,
                DefName = defName,
                IsPawn = isPawn,
                HoldingHash = holding.ToString("X16"),
                HealthHash = health.ToString("X16"),
                CompValueHash = compVal.ToString("X16"),
                ReferenceHash = refHash.ToString("X16")
            });
        }

        entries.Sort(static (a, b) => a.ThingId.CompareTo(b.ThingId));
        if (duplicateThingIdCount > 0)
        {
            error = $"Captured entity digest list contains {duplicateThingIdCount} duplicate ThingId entries.";
            return false;
        }

        return true;
    }

    public static CoopMapIntegritySnapshotFile CaptureFullMapIntegritySnapshot(Map? map, string? savePath = null)
    {
        PerfTelemetryTracker.SampleOnMainThread();
        var telemetry = CaptureTelemetry();
        bool mapLive = RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map);
        bool entityOk = TryCaptureEntityDigestsOnMainThread(map, out var entities, out int dupCount, out string? entityError);
        bool subOk = TryCaptureColonySubstateDigestsOnMainThread(
            map,
            out var substates,
            out bool subBound,
            out string? subError);
        bool combinedOk = entityOk && (!subBound || subOk);
        string? combinedErr = string.IsNullOrWhiteSpace(entityError)
            ? subError
            : (string.IsNullOrWhiteSpace(subError) ? entityError : $"{entityError}; {subError}");
        ulong hash = ComputeDigestListFnv1a(entities, substates);

        var snap = new CoopMapIntegritySnapshotFile
        {
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
            CaptureSucceeded = combinedOk,
            CaptureError = combinedErr,
            SubstateCaptureBound = subBound,
            SubstateCaptureSucceeded = !subBound || subOk,
            SubstateCaptureError = subError,
            MapLiveAndSafe = mapLive,
            DuplicateThingIdCount = dupCount,
            Role = telemetry.Role,
            MapId = map?.uniqueID ?? -1,
            Tick = Find.TickManager?.TicksGame ?? 0,
            EntityCount = entities.Count,
            CombinedIntegrityHash = hash.ToString("X16"),
            Telemetry = telemetry,
            Entities = entities,
            SubstateDigests = substates
        };

        if (!string.IsNullOrWhiteSpace(savePath))
        {
            string? dir = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(savePath, JsonSerializer.Serialize(snap, JsonWriteOpts));
        }

        if (string.Equals(telemetry.Role, "Host", StringComparison.OrdinalIgnoreCase))
        {
            _ = RequestImmediateHostFlush();
            _ = RequestImmediateAllSectorsIntegrityProbe();
        }

        return snap;
    }

    public static CoopIntegrityComparisonResult CompareIntegritySnapshots(
        string hostSnapshotPath,
        string clientSnapshotPath,
        int maxDiffs = 0,
        bool ignoreNonStructuralDrift = false,
        IReadOnlyList<int>? requiredPresentThingIds = null,
        IReadOnlyList<int>? requiredAbsentThingIds = null)
    {
        if (!File.Exists(hostSnapshotPath))
        {
            return new CoopIntegrityComparisonResult
            {
                Ok = false,
                Error = $"Host integrity snapshot not found: {hostSnapshotPath}",
                ValidationErrors = [$"host_snapshot_missing:{hostSnapshotPath}"]
            };
        }

        if (!File.Exists(clientSnapshotPath))
        {
            return new CoopIntegrityComparisonResult
            {
                Ok = false,
                Error = $"Client integrity snapshot not found: {clientSnapshotPath}",
                ValidationErrors = [$"client_snapshot_missing:{clientSnapshotPath}"]
            };
        }

        CoopMapIntegritySnapshotFile? host;
        CoopMapIntegritySnapshotFile? client;
        try
        {
            host = JsonSerializer.Deserialize<CoopMapIntegritySnapshotFile>(File.ReadAllText(hostSnapshotPath), JsonReadOpts);
            client = JsonSerializer.Deserialize<CoopMapIntegritySnapshotFile>(File.ReadAllText(clientSnapshotPath), JsonReadOpts);
        }
        catch (Exception ex)
        {
            return new CoopIntegrityComparisonResult
            {
                Ok = false,
                Error = $"Failed to parse integrity snapshot JSON: {ex.Message}",
                ValidationErrors = [$"json_parse_error:{ex.GetType().Name}"]
            };
        }

        if (host == null || client == null)
        {
            return new CoopIntegrityComparisonResult
            {
                Ok = false,
                Error = "Failed to parse integrity snapshot JSON (null root).",
                ValidationErrors = ["null_snapshot_deserialized"]
            };
        }

        return CompareIntegritySnapshotObjects(
            host,
            client,
            maxDiffs,
            ignoreNonStructuralDrift,
            requiredPresentThingIds,
            requiredAbsentThingIds);
    }

    public static CoopIntegrityComparisonResult CompareIntegritySnapshotObjects(
        CoopMapIntegritySnapshotFile host,
        CoopMapIntegritySnapshotFile client,
        int maxDiffs = 0,
        bool ignoreNonStructuralDrift = false,
        IReadOnlyList<int>? requiredPresentThingIds = null,
        IReadOnlyList<int>? requiredAbsentThingIds = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(client);

        var validationErrors = new List<string>();
        var ht = host.Telemetry;
        var ct = client.Telemetry;

        if (!host.CaptureSucceeded || !string.IsNullOrWhiteSpace(host.CaptureError))
            validationErrors.Add($"host_capture_failed:{host.CaptureError ?? "unknown"}");
        if (!client.CaptureSucceeded || !string.IsNullOrWhiteSpace(client.CaptureError))
            validationErrors.Add($"client_capture_failed:{client.CaptureError ?? "unknown"}");
        if (!host.SubstateCaptureSucceeded || !string.IsNullOrWhiteSpace(host.SubstateCaptureError))
            validationErrors.Add($"host_substate_capture_failed:{host.SubstateCaptureError ?? "unknown"}");
        if (!client.SubstateCaptureSucceeded || !string.IsNullOrWhiteSpace(client.SubstateCaptureError))
            validationErrors.Add($"client_substate_capture_failed:{client.SubstateCaptureError ?? "unknown"}");

        if (!ht.RimCoopLoaded || !ct.RimCoopLoaded)
            validationErrors.Add("rimcoop_not_loaded");
        if (!ht.DigestCaptureBound || !ct.DigestCaptureBound)
            validationErrors.Add("digest_capture_binding_invalid");
        if (!ht.TelemetryBindingValid || !ct.TelemetryBindingValid)
            validationErrors.Add("telemetry_binding_incomplete");

        bool validHostRole = string.Equals(ht.Role, "Host", StringComparison.OrdinalIgnoreCase) &&
                             ht.IsHost &&
                             !ht.IsMirrorWorld;
        if (!validHostRole)
            validationErrors.Add($"invalid_host_role:{ht.Role}");

        bool validClientRole = string.Equals(ct.Role, "Client", StringComparison.OrdinalIgnoreCase) &&
                               ct.IsMirrorClient &&
                               ct.IsMirrorWorld;
        if (!validClientRole)
            validationErrors.Add($"invalid_client_role:{ct.Role}");

        if (ht.AuthenticatedPeerCount <= 0)
            validationErrors.Add("host_has_no_authenticated_peers");
        if (!ct.IsClientConnected || !ct.IsClientAuthenticated)
            validationErrors.Add("client_not_connected_or_authenticated");
        if (!ct.IsMirrorWorldReady || ct.IsMirrorWorldLoading)
            validationErrors.Add("client_mirror_world_not_ready");

        if (string.IsNullOrWhiteSpace(ht.ServerId) ||
            string.IsNullOrWhiteSpace(ct.ServerId) ||
            !string.Equals(ht.ServerId, ct.ServerId, StringComparison.OrdinalIgnoreCase))
        {
            validationErrors.Add($"server_id_mismatch_or_empty:{ht.ServerId}!={ct.ServerId}");
        }

        if (ht.HostEpoch <= 0 || ct.HostEpoch <= 0 || ht.HostEpoch != ct.HostEpoch)
            validationErrors.Add($"host_epoch_mismatch_or_zero:{ht.HostEpoch}!={ct.HostEpoch}");

        if (host.MapId < 0 || client.MapId < 0 || host.MapId != client.MapId)
            validationErrors.Add($"map_id_mismatch_or_invalid:{host.MapId}!={client.MapId}");

        if (host.Entities == null || client.Entities == null)
            validationErrors.Add("null_entities_collection");

        var hostList = host.Entities ?? [];
        var clientList = client.Entities ?? [];

        if (host.EntityCount != hostList.Count || client.EntityCount != clientList.Count)
            validationErrors.Add($"entity_count_header_mismatch:host={host.EntityCount}/{hostList.Count},client={client.EntityCount}/{clientList.Count}");

        if (hostList.Count == 0 && clientList.Count == 0)
            validationErrors.Add("both_entity_lists_empty");
        else if (hostList.Count == 0 || clientList.Count == 0)
            validationErrors.Add($"empty_entity_sample:host={hostList.Count},client={clientList.Count}");

        var hostById = new Dictionary<int, CoopEntityDigestEntry>(hostList.Count);
        int hostDups = host.DuplicateThingIdCount;
        bool hostPartial = false;
        for (int i = 0; i < hostList.Count; i++)
        {
            var e = hostList[i];
            if (!IsDigestEntryComplete(e))
                hostPartial = true;
            if (!hostById.TryAdd(e.ThingId, e))
                hostDups++;
        }

        var clientById = new Dictionary<int, CoopEntityDigestEntry>(clientList.Count);
        int clientDups = client.DuplicateThingIdCount;
        bool clientPartial = false;
        for (int i = 0; i < clientList.Count; i++)
        {
            var e = clientList[i];
            if (!IsDigestEntryComplete(e))
                clientPartial = true;
            if (!clientById.TryAdd(e.ThingId, e))
                clientDups++;
        }

        if (hostPartial || clientPartial)
            validationErrors.Add("partial_or_malformed_entity_digest_entry");
        if (hostDups > 0)
            validationErrors.Add($"duplicate_thing_ids_on_host:{hostDups}");
        if (clientDups > 0)
            validationErrors.Add($"duplicate_thing_ids_on_client:{clientDups}");

        int missingOnClient = 0;
        int extraGhostOnClient = 0;
        int defMismatch = 0;
        int holdingDrift = 0;
        int referenceDrift = 0;
        int compValueDrift = 0;
        int pawnHealthDrift = 0;
        var diffs = new List<CoopEntityIntegrityDiffEntry>();
        var driftedIds = new HashSet<int>();

        foreach (var kv in hostById.OrderBy(static k => k.Key))
        {
            int id = kv.Key;
            var he = kv.Value;
            if (!clientById.TryGetValue(id, out var ce))
            {
                missingOnClient++;
                driftedIds.Add(id);
                if (maxDiffs <= 0 || diffs.Count < maxDiffs)
                {
                    diffs.Add(new CoopEntityIntegrityDiffEntry
                    {
                        ThingId = id,
                        HostDefName = he.DefName,
                        ClientDefName = null,
                        Structural = true,
                        NonStructural = false,
                        Flags = ["MissingOnClient"]
                    });
                }
                continue;
            }

            var flags = new List<string>(5);
            bool structural = false;
            bool nonStructural = false;

            if (!string.Equals(he.DefName, ce.DefName, StringComparison.Ordinal))
            {
                defMismatch++;
                structural = true;
                flags.Add("DefMismatch");
            }
            if (!string.Equals(he.HoldingHash, ce.HoldingHash, StringComparison.Ordinal))
            {
                holdingDrift++;
                structural = true;
                flags.Add("PawnHoldingDrift");
            }
            if (!string.Equals(he.ReferenceHash, ce.ReferenceHash, StringComparison.Ordinal))
            {
                referenceDrift++;
                structural = true;
                flags.Add("ReferenceDrift");
            }
            if (!string.Equals(he.CompValueHash, ce.CompValueHash, StringComparison.Ordinal))
            {
                compValueDrift++;
                nonStructural = true;
                flags.Add("ComponentValueDrift");
            }
            if ((he.IsPawn || ce.IsPawn) && !string.Equals(he.HealthHash, ce.HealthHash, StringComparison.Ordinal))
            {
                pawnHealthDrift++;
                nonStructural = true;
                flags.Add("PawnHealthDrift");
            }

            if (flags.Count > 0)
            {
                driftedIds.Add(id);
                if (maxDiffs <= 0 || diffs.Count < maxDiffs)
                {
                    diffs.Add(new CoopEntityIntegrityDiffEntry
                    {
                        ThingId = id,
                        HostDefName = he.DefName,
                        ClientDefName = ce.DefName,
                        Structural = structural,
                        NonStructural = nonStructural,
                        Flags = flags
                    });
                }
            }
        }

        foreach (var kv in clientById.OrderBy(static k => k.Key))
        {
            if (hostById.ContainsKey(kv.Key)) continue;
            extraGhostOnClient++;
            driftedIds.Add(kv.Key);
            if (maxDiffs <= 0 || diffs.Count < maxDiffs)
            {
                diffs.Add(new CoopEntityIntegrityDiffEntry
                {
                    ThingId = kv.Key,
                    HostDefName = null,
                    ClientDefName = kv.Value.DefName,
                    Structural = true,
                    NonStructural = false,
                    Flags = ["ExtraGhostOnClient"]
                });
            }
        }

        var targetErrors = new List<string>();
        if (requiredPresentThingIds != null)
        {
            for (int i = 0; i < requiredPresentThingIds.Count; i++)
            {
                int reqId = requiredPresentThingIds[i];
                if (reqId <= 0)
                {
                    targetErrors.Add($"invalid_required_present_id:{reqId}");
                    continue;
                }
                if (!hostById.ContainsKey(reqId))
                    targetErrors.Add($"required_present_missing_on_host:{reqId}");
                if (!clientById.ContainsKey(reqId))
                    targetErrors.Add($"required_present_missing_on_client:{reqId}");
                if (driftedIds.Contains(reqId))
                    targetErrors.Add($"required_present_has_integrity_drift:{reqId}");
            }
        }

        if (requiredAbsentThingIds != null)
        {
            for (int i = 0; i < requiredAbsentThingIds.Count; i++)
            {
                int absId = requiredAbsentThingIds[i];
                if (absId <= 0)
                {
                    targetErrors.Add($"invalid_required_absent_id:{absId}");
                    continue;
                }
                if (hostById.ContainsKey(absId))
                    targetErrors.Add($"required_absent_still_on_host:{absId}");
                if (clientById.ContainsKey(absId))
                    targetErrors.Add($"required_absent_still_on_client:{absId}");
            }
        }

        var substateDiffs = new List<CoopSubstateIntegrityDiffEntry>();
        var hostSubs = host.SubstateDigests ?? new Dictionary<string, string>();
        var clientSubs = client.SubstateDigests ?? new Dictionary<string, string>();
        bool expectsSubstates = host.SubstateCaptureBound || client.SubstateCaptureBound ||
                                ht.SubstateCaptureBound || ct.SubstateCaptureBound;
        if (expectsSubstates && (hostSubs.Count == 0 || clientSubs.Count == 0))
        {
            validationErrors.Add($"empty_substate_digests:host={hostSubs.Count},client={clientSubs.Count}");
        }

        if (hostSubs.Count > 0 || clientSubs.Count > 0)
        {
            var allDomains = new SortedSet<string>(hostSubs.Keys, StringComparer.Ordinal);
            foreach (string k in clientSubs.Keys)
                allDomains.Add(k);

            foreach (string domain in allDomains)
            {
                hostSubs.TryGetValue(domain, out string? hh);
                clientSubs.TryGetValue(domain, out string? ch);
                if (!IsHex16(hh) || !IsHex16(ch) || !string.Equals(hh, ch, StringComparison.OrdinalIgnoreCase))
                {
                    substateDiffs.Add(new CoopSubstateIntegrityDiffEntry
                    {
                        Domain = domain,
                        HostHash = hh,
                        ClientHash = ch
                    });
                }
            }
        }

        int structuralMismatchCount = missingOnClient + extraGhostOnClient + defMismatch + holdingDrift + referenceDrift;
        int nonStructuralMismatchCount = compValueDrift + pawnHealthDrift;
        int substateMismatchCount = substateDiffs.Count;
        bool comparisonValid = validationErrors.Count == 0;
        bool targetsVerified = comparisonValid && targetErrors.Count == 0;
        bool structuralInSync = comparisonValid && structuralMismatchCount == 0 && targetsVerified;
        bool nonStructuralInSync = comparisonValid && nonStructuralMismatchCount == 0;
        bool substateInSync = comparisonValid && substateMismatchCount == 0;
        bool fullInSync = structuralInSync && nonStructuralInSync && substateInSync && targetsVerified;
        bool inSync = structuralInSync && (ignoreNonStructuralDrift || (nonStructuralInSync && substateInSync)) && targetsVerified;

        return new CoopIntegrityComparisonResult
        {
            Ok = comparisonValid,
            Error = comparisonValid ? null : string.Join("; ", validationErrors),
            ComparisonValid = comparisonValid,
            InSync = inSync,
            StructuralInSync = structuralInSync,
            NonStructuralInSync = nonStructuralInSync,
            SubstateInSync = substateInSync,
            FullInSync = fullInSync,
            TargetsVerified = targetsVerified,
            HostMapId = host.MapId,
            ClientMapId = client.MapId,
            HostServerId = ht.ServerId,
            ClientServerId = ct.ServerId,
            HostEpoch = ht.HostEpoch,
            ClientEpoch = ct.HostEpoch,
            HostEntityCount = hostList.Count,
            ClientEntityCount = clientList.Count,
            HostIntegrityHash = host.CombinedIntegrityHash,
            ClientIntegrityHash = client.CombinedIntegrityHash,
            HostStateSeq = ht.CurrentHostStateSeq,
            ClientContiguousStateSeq = ct.ClientLastContiguousStateSeq,
            HostSnapshotFallbacks = ht.SnapshotFallbacksTriggered,
            ClientRepairOpsApplied = ct.RepairOpsApplied,
            StructuralMismatchCount = structuralMismatchCount,
            NonStructuralMismatchCount = nonStructuralMismatchCount,
            MissingOnClient = missingOnClient,
            ExtraGhostOnClient = extraGhostOnClient,
            DefMismatch = defMismatch,
            HoldingDrift = holdingDrift,
            ReferenceDrift = referenceDrift,
            CompValueDrift = compValueDrift,
            PawnHealthDrift = pawnHealthDrift,
            HostSubstateCount = hostSubs.Count,
            ClientSubstateCount = clientSubs.Count,
            SubstateMismatchCount = substateMismatchCount,
            ValidationErrors = validationErrors,
            TargetErrors = targetErrors,
            Diffs = diffs,
            SubstateDiffs = substateDiffs
        };
    }

    private static bool IsDigestEntryComplete(CoopEntityDigestEntry? entry) =>
        entry != null &&
        entry.ThingId > 0 &&
        !string.IsNullOrWhiteSpace(entry.DefName) &&
        IsHex16(entry.HoldingHash) &&
        IsHex16(entry.HealthHash) &&
        IsHex16(entry.CompValueHash) &&
        IsHex16(entry.ReferenceHash);

    private static bool IsHex16(string? s)
    {
        if (s == null || s.Length != 16) return false;
        for (int i = 0; i < 16; i++)
        {
            char c = s[i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');
            if (!hex) return false;
        }
        return true;
    }

    // Use the native Def index without assuming the caller's expected Def is correct.
    // ThingsMatching also handles MinifiedThing without the ThingsOfDef warning.
    internal static List<Thing>? IndexedCandidates(ListerThings? lister, string? defName) =>
        RuntimeMapInspector.IndexedCandidates(lister, defName);

    public static object InspectEntityStateOnMainThread(
        Map? map,
        int thingId,
        string? expectedDefName = null,
        string? mountedCategory = null,
        string? mountedDefName = null)
    {
        var telemetry = CaptureTelemetry();
        if (!RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map) || thingId <= 0)
        {
            return new
            {
                ok = false,
                error = thingId <= 0 ? "thingId must be positive." : "Current map is null or not grid-safe.",
                role = telemetry.Role,
                mapId = map?.uniqueID ?? -1,
                thingId,
                exists = false
            };
        }

        bool HasId(Thing t) => t != null && t.thingIDNumber == thingId;
        var found = IndexedCandidates(map.listerThings, expectedDefName)?.Find(HasId)
                    ?? map.listerThings?.AllThings.Find(HasId);

        bool exists = found is { Destroyed: false, Spawned: true };
        string? actualDefName = found?.def?.defName;
        bool defMatches = string.IsNullOrWhiteSpace(expectedDefName) ||
                          (exists && string.Equals(actualDefName, expectedDefName, StringComparison.Ordinal));

        bool hasMountedState = false;
        int mountedMatchCount = 0;
        string? mountedDetail = null;
        if (exists && found is Pawn pawn && !string.IsNullOrWhiteSpace(mountedCategory) && !string.IsNullOrWhiteSpace(mountedDefName))
        {
            (hasMountedState, mountedMatchCount, mountedDetail) = CompatCaseExecutor.InspectCarrierMountedState(
                pawn,
                mountedCategory.Trim().ToLowerInvariant(),
                mountedDefName.Trim());
        }

        CoopEntityDigestEntry? digest = null;
        if (exists && TryCaptureEntityDigestsOnMainThread(map, out var digests, out _, out _))
        {
            digest = digests.FirstOrDefault(d => d.ThingId == thingId);
        }

        return new
        {
            ok = true,
            role = telemetry.Role,
            mapId = map.uniqueID,
            thingId,
            exists,
            destroyed = found?.Destroyed ?? false,
            spawned = found?.Spawned ?? false,
            actualDefName,
            defMatches,
            position = exists && found != null ? $"{found.Position.x},{found.Position.z}" : null,
            isPawn = found is Pawn,
            mountedCategory,
            mountedDefName,
            hasMountedState,
            mountedMatchCount,
            mountedDetail,
            digest,
            hostStateSeq = telemetry.CurrentHostStateSeq,
            clientContiguousStateSeq = telemetry.ClientLastContiguousStateSeq
        };
    }

    public static object StageCaseOnMainThread(BatchCaseDescriptor item, bool useRuntimeSandbox, bool deepProbe)
    {
        if (!IsHostActive() || IsMirrorClientActive())
            return new { ok = false, error = "requires_authoritative_host" };
        var cfg = new BatchRunConfig
        {
            RunId = "coop_stage",
            Role = "host",
            UseRuntimeSandbox = useRuntimeSandbox,
            DeepProbe = deepProbe,
            CleanupAfterCase = false,
            DetectSyncFaults = true
        };

        var handle = CompatCaseExecutor.BeginExecuteStaged(item, cfg);
        bool flushed = RequestImmediateHostFlush();

        int stagedCount;
        lock (StageSync)
        {
            StagedHandles.Add(handle);
            stagedCount = StagedHandles.Count;
        }

        var postTelemetry = CaptureTelemetry();
        int spawnedThingId = handle.SpawnedThing is { Spawned: true, Destroyed: false } st ? st.thingIDNumber : -1;
        int carrierPawnId = handle.ProbePawn is { Spawned: true, Destroyed: false } pp ? pp.thingIDNumber : -1;

        var manifestRecords = new List<ActiveStagedEntityRecord>();
        int activeMapId = Find.CurrentMap?.uniqueID ?? -1;
        if (spawnedThingId > 0)
        {
            manifestRecords.Add(new ActiveStagedEntityRecord
            {
                ThingId = spawnedThingId,
                DefName = handle.SpawnedThing?.def?.defName ?? item.DefName,
                Category = item.Category,
                ModId = item.ModId,
                MapId = activeMapId,
                ServerId = postTelemetry.ServerId,
                HostEpoch = postTelemetry.HostEpoch,
                StagedAtUtc = DateTime.UtcNow.ToString("O")
            });
        }
        else if (carrierPawnId > 0)
        {
            manifestRecords.Add(new ActiveStagedEntityRecord
            {
                ThingId = carrierPawnId,
                DefName = handle.ProbePawn?.def?.defName ?? item.DefName,
                Category = item.Category,
                ModId = item.ModId,
                MapId = activeMapId,
                ServerId = postTelemetry.ServerId,
                HostEpoch = postTelemetry.HostEpoch,
                StagedAtUtc = DateTime.UtcNow.ToString("O")
            });
        }
        if (manifestRecords.Count > 0)
            SpawnedEntityUiProbe.RegisterStagedEntities(manifestRecords);

        return new
        {
            ok = handle.InitialStatus is not ("error" or "fail"),
            caseId = item.CaseId,
            category = item.Category,
            defName = item.DefName,
            status = handle.InitialStatus,
            verificationKind = handle.VerificationKind,
            effectOccurred = handle.EffectOccurred,
            spawnedThingId,
            spawnedDefName = handle.SpawnedThing?.def?.defName,
            spawnedPosition = handle.SpawnedThing is { Spawned: true } t ? $"{t.Position.x},{t.Position.z}" : null,
            carrierPawnId,
            carrierDefName = handle.ProbePawn?.def?.defName,
            mountedCategory = handle.MountedCategory,
            mountedDefName = handle.MountedDefName,
            carrierHadStateBefore = handle.CarrierHadStateBefore,
            carrierHasMountedState = handle.CarrierHasStateAfter,
            ownedSecondaryCount = handle.OwnedSecondaryThings.Count,
            note = handle.Note,
            exception = handle.InnerException ?? handle.Exception,
            flushedToNetwork = flushed,
            hostStateSeq = postTelemetry.CurrentHostStateSeq,
            activeStagedCount = stagedCount
        };
    }

    public static object CleanupStagedCasesOnMainThread()
    {
        List<CompatCaseExecutor.StagedCaseHandle> toClean;
        lock (StageSync)
        {
            toClean = new List<CompatCaseExecutor.StagedCaseHandle>(StagedHandles);
            StagedHandles.Clear();
        }

        var cfg = new BatchRunConfig
        {
            RunId = "coop_stage_cleanup",
            CleanupAfterCase = true,
            DetectSyncFaults = true
        };

        int cleaned = 0;
        int errors = 0;
        var unconfirmedResiduals = new List<string>();
        for (int i = toClean.Count - 1; i >= 0; i--)
        {
            var outcome = CompatCaseExecutor.CompleteStagedCleanup(toClean[i], cfg);
            cleaned++;
            if (outcome.LogDelta.ErrorCount > 0 || outcome.LogDelta.SyncFaultCount > 0 ||
                outcome.Status is not ("pass" or "skip") || !outcome.CleanupConfirmed)
                errors++;
            if (outcome.UnconfirmedResiduals.Count > 0)
                unconfirmedResiduals.AddRange(outcome.UnconfirmedResiduals);
        }

        SpawnedEntityUiProbe.ClearStagedEntities();
        bool flushed = RequestImmediateHostFlush();
        var telemetry = CaptureTelemetry();
        return new
        {
            ok = errors == 0 && unconfirmedResiduals.Count == 0,
            cleanedCount = cleaned,
            cleanupErrors = errors,
            cleanupConfirmed = unconfirmedResiduals.Count == 0,
            unconfirmedResiduals,
            flushedToNetwork = flushed,
            hostStateSeq = telemetry.CurrentHostStateSeq
        };
    }

    public static bool TryCaptureColonySubstateDigestsOnMainThread(
        Map? map,
        out Dictionary<string, string> result,
        out bool captureBound,
        out string? error)
    {
        result = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        EnsureBound();
        captureBound = _reconcilerType != null && _captureColonySubstateDigestsMethod != null;

        if (!RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map))
        {
            error = RuntimeSandboxBuilder.DescribeMapSafetyFailure(map);
            return false;
        }

        if (!captureBound)
            return true;

        try
        {
            object? reconciler = _captureColonySubstateDigestsMethod!.IsStatic
                ? null
                : ReadMember(_reconcilerType, null, "Shared");
            if (!_captureColonySubstateDigestsMethod.IsStatic && reconciler == null)
            {
                error = "SectorIntegrityReconciler.Shared returned null for CaptureColonySubstateDigests.";
                return false;
            }

            object? raw = _captureColonySubstateDigestsMethod.Invoke(reconciler, [map]);
            if (raw is not IDictionary dict)
            {
                error = "CaptureColonySubstateDigests returned null or non-dictionary.";
                return false;
            }

            foreach (DictionaryEntry de in dict)
            {
                string? k = de.Key?.ToString();
                string? v = de.Value?.ToString();
                if (string.IsNullOrWhiteSpace(k) || !IsHex16(v))
                {
                    error = $"Invalid substate digest entry (key='{k}', hash='{v}').";
                    return false;
                }
                result[k] = v!;
            }

            if (result.Count == 0)
            {
                error = "CaptureColonySubstateDigests returned 0 domains on live map.";
                return false;
            }

            return true;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            error = $"CaptureColonySubstateDigests threw {tie.InnerException.GetType().Name}: {tie.InnerException.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"CaptureColonySubstateDigests failed with {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static long ReadSyncFaultCategoryCount(int categoryValue)
    {
        if (_syncFaultGetCategoryCountMethod == null || _syncFaultCategoryEnumType == null)
            return 0L;
        try
        {
            object enumArg = Enum.ToObject(_syncFaultCategoryEnumType, categoryValue);
            return Convert.ToInt64(_syncFaultGetCategoryCountMethod.Invoke(null, [enumArg]) ?? 0L);
        }
        catch
        {
            return 0L;
        }
    }

    private static FrameHitchTelemetrySnapshot CaptureFrameHitchTelemetry()
    {
        if (_frameHitchMonitorType == null)
            return new FrameHitchTelemetrySnapshot { Bound = false };

        double p50 = 0.0, p95 = 0.0, p99 = 0.0;
        if (_frameHitchPercentilesMethod != null)
        {
            try
            {
                object? tuple = _frameHitchPercentilesMethod.Invoke(null, null);
                if (tuple != null)
                {
                    var tt = tuple.GetType();
                    p50 = Math.Round(ReadDouble(tt, tuple, "Item1"), 3);
                    p95 = Math.Round(ReadDouble(tt, tuple, "Item2"), 3);
                    p99 = Math.Round(ReadDouble(tt, tuple, "Item3"), 3);
                }
            }
            catch { }
        }

        var recent = new List<FrameHitchEventEntry>();
        if (_frameHitchRecentSnapshotMethod != null)
        {
            try
            {
                if (_frameHitchRecentSnapshotMethod.Invoke(null, null) is IEnumerable list)
                {
                    foreach (object? item in list)
                    {
                        if (item == null) continue;
                        var it = item.GetType();
                        recent.Add(new FrameHitchEventEntry
                        {
                            ObservedAtTick = ReadLong(it, item, "ObservedAtTick"),
                            FrameMs = ReadDouble(it, item, "FrameMs"),
                            NetworkPumpMs = ReadDouble(it, item, "NetworkPumpMs"),
                            ScribeSaveMs = ReadDouble(it, item, "ScribeSaveMs"),
                            ScribeLoadMs = ReadDouble(it, item, "ScribeLoadMs"),
                            GcGen0Delta = (int)ReadLong(it, item, "GcGen0Delta"),
                            GcGen1Delta = (int)ReadLong(it, item, "GcGen1Delta"),
                            GcGen2Delta = (int)ReadLong(it, item, "GcGen2Delta"),
                            Label = ReadString(it, item, "Label")
                        });
                    }
                }
            }
            catch { }
        }

        return new FrameHitchTelemetrySnapshot
        {
            Bound = true,
            FramesObserved = ReadLong(_frameHitchMonitorType, null, "FramesObserved"),
            LastFrameMs = Math.Round(ReadDouble(_frameHitchMonitorType, null, "LastFrameMs"), 3),
            MaxFrameMs = Math.Round(ReadDouble(_frameHitchMonitorType, null, "MaxFrameMs"), 3),
            FrameP50Ms = p50,
            FrameP95Ms = p95,
            FrameP99Ms = p99,
            HitchesOver33Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver33Ms"),
            HitchesOver50Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver50Ms"),
            HitchesOver100Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver100Ms"),
            HitchesOver250Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver250Ms"),
            HitchesOver500Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver500Ms"),
            HitchesOver1000Ms = ReadLong(_frameHitchMonitorType, null, "HitchesOver1000Ms"),
            MaxNetworkPumpMs = Math.Round(ReadDouble(_frameHitchMonitorType, null, "MaxNetworkPumpMs"), 3),
            MaxScribeSaveMs = Math.Round(ReadDouble(_frameHitchMonitorType, null, "MaxScribeSaveMs"), 3),
            MaxScribeSaveChars = (int)ReadLong(_frameHitchMonitorType, null, "MaxScribeSaveChars"),
            MaxScribeSaveLabel = ReadString(_frameHitchMonitorType, null, "MaxScribeSaveLabel"),
            TotalScribeSaveCalls = ReadLong(_frameHitchMonitorType, null, "TotalScribeSaveCalls"),
            MaxScribeLoadMs = Math.Round(ReadDouble(_frameHitchMonitorType, null, "MaxScribeLoadMs"), 3),
            MaxScribeLoadLabel = ReadString(_frameHitchMonitorType, null, "MaxScribeLoadLabel"),
            TotalScribeLoadCalls = ReadLong(_frameHitchMonitorType, null, "TotalScribeLoadCalls"),
            TotalGcGen0 = ReadLong(_frameHitchMonitorType, null, "TotalGcGen0"),
            TotalGcGen1 = ReadLong(_frameHitchMonitorType, null, "TotalGcGen1"),
            TotalGcGen2 = ReadLong(_frameHitchMonitorType, null, "TotalGcGen2"),
            RecentHitches = recent
        };
    }

    private static double ReadDouble(Type? type, object? instance, string name)
    {
        object? v = ReadMember(type, instance, name);
        if (v == null) return 0.0;
        try { return Convert.ToDouble(v); } catch { return 0.0; }
    }

    private static ulong ComputeDigestListFnv1a(
        IReadOnlyList<CoopEntityDigestEntry> entries,
        IReadOnlyDictionary<string, string>? substates = null)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offsetBasis;

        MixInt(ref h, prime, entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            MixInt(ref h, prime, e.ThingId);
            MixStr(ref h, prime, e.DefName);
            MixInt(ref h, prime, e.IsPawn ? 1 : 0);
            MixStr(ref h, prime, e.HoldingHash);
            MixStr(ref h, prime, e.HealthHash);
            MixStr(ref h, prime, e.CompValueHash);
            MixStr(ref h, prime, e.ReferenceHash);
        }
        if (substates is { Count: > 0 })
        {
            MixInt(ref h, prime, substates.Count);
            foreach (var kv in substates.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                MixStr(ref h, prime, kv.Key);
                MixStr(ref h, prime, kv.Value);
            }
        }
        return h;
    }

    private static void MixInt(ref ulong h, ulong prime, int value)
    {
        unchecked
        {
            uint u = (uint)value;
            h = (h ^ (u & 0xFF)) * prime;
            h = (h ^ ((u >> 8) & 0xFF)) * prime;
            h = (h ^ ((u >> 16) & 0xFF)) * prime;
            h = (h ^ ((u >> 24) & 0xFF)) * prime;
        }
    }

    private static void MixStr(ref ulong h, ulong prime, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        unchecked
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                h = (h ^ (byte)(c & 0xFF)) * prime;
                h = (h ^ (byte)((c >> 8) & 0xFF)) * prime;
            }
        }
    }

    private static string SafeAssemblyLocation(Assembly? asm)
    {
        if (asm == null) return string.Empty;
        try { return asm.Location ?? string.Empty; }
        catch { return string.Empty; }
    }

    public static string ComputeFileSha256Safe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return string.Empty;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string NormalizeGuidString(object? raw)
    {
        if (raw is Guid g)
            return g == Guid.Empty ? string.Empty : g.ToString("D");
        if (raw is string s && Guid.TryParse(s, out var parsed))
            return parsed == Guid.Empty ? string.Empty : parsed.ToString("D");
        return string.Empty;
    }

    private static object? ReadMember(Type? type, object? instance, string name)
    {
        if (type == null) return null;
        try
        {
            var prop = type.GetProperty(name, AllFlags);
            if (prop != null) return prop.GetValue(instance);
            var field = type.GetField(name, AllFlags);
            if (field != null) return field.GetValue(instance);
        }
        catch { }
        return null;
    }

    private static long ReadLong(Type? type, object? instance, string name)
    {
        object? v = ReadMember(type, instance, name);
        if (v == null) return 0L;
        try { return Convert.ToInt64(v); } catch { return 0L; }
    }

    private static bool ReadBool(Type? type, object? instance, string name)
    {
        object? v = ReadMember(type, instance, name);
        if (v is bool b) return b;
        return false;
    }

    private static string ReadString(Type? type, object? instance, string name)
    {
        object? v = ReadMember(type, instance, name);
        return v?.ToString() ?? string.Empty;
    }
}

/// <summary>
/// Optional RimCoop sync-session adapter plugged into <see cref="SyncSessionRegistry"/> only when
/// the <c>RimCoop</c> assembly is actually loaded in <see cref="AppDomain.CurrentDomain"/>.
/// </summary>
public sealed class RimCoopSyncSessionAdapter : ISyncSessionAdapter
{
    public static RimCoopSyncSessionAdapter Instance { get; } = new();

    private static readonly string[] RimCoopSoftFaultSentinels =
    [
        "[RimCoop.Fault/",
        "falling back to full world snapshot",
        "non-converging ComponentValueDrift",
        "RootObjectCountExceeded(",
        "EntityRetryExhausted(",
        "RepairBytesExceeded(",
        "RepairSerializeFailed(",
        "PostCatchupIntegrityMismatch",
        "HistoryGapOrBaselineInvalid",
        "Digest chunk assembly failed",
        "Uncomparable/invalid replay report",
        "[RimCoop.Core] Isolated",
        "[RimCoop.Mirror] Cancelled failing designator",
        "[RimCoop.Mirror] Cancelled designator ",
        "Failed to apply repair batch",
        "WindowSettlement"
    ];

    private static readonly string[] RimCoopProtectedWindows =
    [
        "RimCoop",
        "RimStream",
        "Window_RimCoopCompanion"
    ];

    public string ProviderId => "rimcoop";
    public bool IsProviderLoaded => RimCoopRuntimeBridge.IsRimCoopLoaded;
    public IReadOnlyList<string> SoftFaultLogSentinels => RimCoopSoftFaultSentinels;
    public IReadOnlyList<string> ProtectedWindowTypeSubstrings => RimCoopProtectedWindows;

    public bool IsProtectedModSettingsType(string modTypeFullName) =>
        !string.IsNullOrEmpty(modTypeFullName) &&
        modTypeFullName.Contains("RimCoop", StringComparison.OrdinalIgnoreCase);

    public bool IsProtectedAssemblyName(string assemblyName) =>
        !string.IsNullOrEmpty(assemblyName) &&
        assemblyName.StartsWith("RimCoop", StringComparison.OrdinalIgnoreCase);

    public bool IsMirrorClientActive() => RimCoopRuntimeBridge.IsMirrorClientActive();
    public bool IsAuthoritativeHostActive() => RimCoopRuntimeBridge.IsHostActive();
    public bool IsWorldCurrentlyLoading() => RimCoopRuntimeBridge.IsMirrorWorldCurrentlyLoading();

    public bool RequestImmediateFlush() => RimCoopRuntimeBridge.RequestImmediateHostFlush();
    public bool RequestImmediateIntegrityProbe() => RimCoopRuntimeBridge.RequestImmediateAllSectorsIntegrityProbe();

    public CoopTelemetrySnapshot CaptureTelemetry() => RimCoopRuntimeBridge.CaptureTelemetry();

    public void AppendTelemetryFaults(CoopTelemetrySnapshot? before, CoopTelemetrySnapshot? after, LogDeltaResult delta) =>
        RimCoopRuntimeBridge.AppendTelemetryFaults(before, after, delta);

    public List<ObservedIntentResultRecord> GetObservedIntentResultsSnapshot() =>
        RimCoopRuntimeBridge.GetObservedIntentResultsSnapshot();

    public void ClearObservedIntentResults() => RimCoopRuntimeBridge.ClearObservedIntentResults();

    public (ObservedIntentResultRecord? Matched, string? MismatchReason) MatchObservedIntentResult(
        string expectedServerId,
        long expectedHostEpoch,
        string expectedSnapshotId,
        int expectedMapId,
        byte expectedOriginalPacket,
        long expectedSequence,
        string? expectedFieldSubstring) =>
        RimCoopRuntimeBridge.MatchObservedIntentResult(
            expectedServerId,
            expectedHostEpoch,
            expectedSnapshotId,
            expectedMapId,
            expectedOriginalPacket,
            expectedSequence,
            expectedFieldSubstring);

    public object CaptureRuntimeCheckOnMainThread() => RimCoopRuntimeBridge.CaptureRuntimeCheckOnMainThread();

    public CoopMapIntegritySnapshotFile CaptureFullMapIntegritySnapshot(Map? map, string? savePath = null) =>
        RimCoopRuntimeBridge.CaptureFullMapIntegritySnapshot(map, savePath);

    public CoopIntegrityComparisonResult CompareIntegritySnapshots(
        string hostSnapshotPath,
        string clientSnapshotPath,
        int maxDiffs = 0,
        bool ignoreNonStructuralDrift = false,
        IReadOnlyList<int>? requiredPresentThingIds = null,
        IReadOnlyList<int>? requiredAbsentThingIds = null) =>
        RimCoopRuntimeBridge.CompareIntegritySnapshots(
            hostSnapshotPath,
            clientSnapshotPath,
            maxDiffs,
            ignoreNonStructuralDrift,
            requiredPresentThingIds,
            requiredAbsentThingIds);

    public object StageCaseOnMainThread(BatchCaseDescriptor item, bool useRuntimeSandbox, bool deepProbe) =>
        RimCoopRuntimeBridge.StageCaseOnMainThread(item, useRuntimeSandbox, deepProbe);

    public object CleanupStagedCasesOnMainThread() => RimCoopRuntimeBridge.CleanupStagedCasesOnMainThread();

    public object InspectEntityStateOnMainThread(
        Map? map,
        int thingId,
        string? expectedDefName = null,
        string? mountedCategory = null,
        string? mountedDefName = null) =>
        RimCoopRuntimeBridge.InspectEntityStateOnMainThread(map, thingId, expectedDefName, mountedCategory, mountedDefName);
}
