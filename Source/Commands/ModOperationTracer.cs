using System.Reflection;
using System.Text;
using RimCoop.Sync;

namespace RimCoop.Commands;

public enum ModOpStage : byte
{
    None = 0,
    Captured = 1,
    ClientSent = 2,
    HostAccepted = 3,
    HostBroadcast = 4,
    ClientApplied = 5
}

public enum ModOpOutcome : byte
{
    InProgress = 0,
    Completed = 1,
    DeniedSpectator = 2,
    CancelledByOtherPrefix = 3,
    ClientSendFailed = 4,
    HostRejected = 5,
    ClientApplyFailed = 6
}

public sealed class ModOperationTraceRecord
{
    public long TraceId { get; init; }
    public long TimestampMs { get; init; }
    public string CorrelationKey { get; init; } = string.Empty;
    public string SourceMod { get; init; } = string.Empty;
    public string ControlName { get; init; } = string.Empty;
    public string TargetIdentity { get; init; } = string.Empty;
    public string PayloadSummary { get; set; } = string.Empty;
    public ModOpStage LastSuccessfulStage { get; set; } = ModOpStage.None;
    public ModOpOutcome Outcome { get; set; } = ModOpOutcome.InProgress;
    public string FailureReason { get; set; } = string.Empty;
    public int BroadcastDeliveredPeers { get; set; }
}

/// <summary>
/// T2-04: Bounded on-demand end-to-end Mod operation tracer.
/// Correlates source mod, UI control, target identity, client send status, host ruling,
/// broadcast fan-out, and client apply result. Zero per-frame overhead or logging when disabled,
/// and strictly redacts credentials and raw Scribe/save XML payloads.
/// </summary>
public sealed class ModOperationTracer
{
    public const int MaxRetainedRecords = 256;

    private readonly object _gate = new();
    private readonly Queue<ModOperationTraceRecord> _records = new();
    private readonly Dictionary<string, ModOperationTraceRecord> _byKey = new(StringComparer.Ordinal);
    private long _nextTraceId;
    private volatile bool _enabled;

    public static ModOperationTracer Shared { get; } = new();

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public int Count
    {
        get { lock (_gate) return _records.Count; }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _records.Clear();
            _byKey.Clear();
            _nextTraceId = 0;
        }
    }

    public static string ResolveSourceModId(Type? declaringType)
    {
        if (declaringType == null) return "Unknown";
        string asmName = declaringType.Assembly.GetName().Name ?? "UnknownAssembly";
        return asmName;
    }

    public static string SanitizeDetail(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        string lower = trimmed.ToLowerInvariant();
        if (lower.Contains("apikey") || lower.Contains("api_key") || lower.Contains("password") ||
            lower.Contains("secret") || lower.Contains("bearer ") || lower.Contains("token="))
        {
            return $"<redacted-secret len={trimmed.Length}>";
        }

        if (trimmed.StartsWith('<') || trimmed.Contains("</") || trimmed.Length > 96)
        {
            ulong hash = SyncPerfTuning.ComputeFnv1a64(trimmed);
            return $"<redacted-payload chars={trimmed.Length} fnv={hash:X16}>";
        }

        return trimmed;
    }

    public long BeginOperation(
        string correlationKey,
        string sourceMod,
        string controlName,
        string targetIdentity,
        string? rawPayloadOrArgs = null,
        long nowMs = 0)
    {
        if (!_enabled) return 0;
        long ts = nowMs > 0 ? nowMs : Environment.TickCount64;
        string key = string.IsNullOrWhiteSpace(correlationKey) ? $"op:{Interlocked.Increment(ref _nextTraceId)}" : correlationKey;

        lock (_gate)
        {
            long id = ++_nextTraceId;
            var rec = new ModOperationTraceRecord
            {
                TraceId = id,
                TimestampMs = ts,
                CorrelationKey = key,
                SourceMod = SanitizeDetail(sourceMod),
                ControlName = SanitizeDetail(controlName),
                TargetIdentity = SanitizeDetail(targetIdentity),
                PayloadSummary = SanitizeDetail(rawPayloadOrArgs),
                LastSuccessfulStage = ModOpStage.Captured,
                Outcome = ModOpOutcome.InProgress
            };
            EnqueueLocked(rec);
            return id;
        }
    }

    public void RecordSpectatorDenied(string correlationKey, string sourceMod, string controlName, string targetIdentity, string reason = "SpectatorReadOnly")
    {
        if (!_enabled) return;
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, sourceMod, controlName, targetIdentity);
            if (rec.LastSuccessfulStage == ModOpStage.None)
                rec.LastSuccessfulStage = ModOpStage.Captured;
            rec.Outcome = ModOpOutcome.DeniedSpectator;
            rec.FailureReason = SanitizeDetail(reason);
        }
    }

    public void RecordCancelledByOtherPrefix(string correlationKey, string cancellingOwnerOrReason)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.Outcome = ModOpOutcome.CancelledByOtherPrefix;
            rec.FailureReason = "CancelledBeforeSend:" + SanitizeDetail(cancellingOwnerOrReason);
        }
    }

    public void RecordClientSendResult(string correlationKey, bool sent, string? failureReason = null)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            if (sent)
            {
                rec.LastSuccessfulStage = ModOpStage.ClientSent;
            }
            else
            {
                rec.Outcome = ModOpOutcome.ClientSendFailed;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(failureReason) ? "TransportTrySendFailed" : failureReason);
            }
        }
    }

    public void RecordHostRuling(
        string correlationKey,
        bool accepted,
        string? rejectReason = null,
        string? fallbackSourceMod = null,
        string? fallbackControl = null,
        string? fallbackTarget = null)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, fallbackSourceMod ?? "RemotePeer", fallbackControl ?? correlationKey, fallbackTarget ?? "host");
            if (accepted)
            {
                rec.LastSuccessfulStage = ModOpStage.HostAccepted;
            }
            else
            {
                rec.Outcome = ModOpOutcome.HostRejected;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(rejectReason) ? "HostRejected" : rejectReason);
            }
        }
    }

    public void RecordHostBroadcast(string correlationKey, int deliveredPeers)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.LastSuccessfulStage = ModOpStage.HostBroadcast;
            rec.BroadcastDeliveredPeers = deliveredPeers;
        }
    }

    public void RecordClientApplyResult(string correlationKey, bool applied, string? failureReason = null)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, "HostBroadcast", correlationKey, "client");
            if (applied)
            {
                rec.LastSuccessfulStage = ModOpStage.ClientApplied;
                rec.Outcome = ModOpOutcome.Completed;
                rec.FailureReason = string.Empty;
            }
            else
            {
                rec.Outcome = ModOpOutcome.ClientApplyFailed;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(failureReason) ? "ClientApplyReturnedFalse" : failureReason);
            }
        }
    }

    public ModOperationTraceRecord? FindByKey(string correlationKey)
    {
        lock (_gate)
        {
            return _byKey.TryGetValue(correlationKey, out var r) ? CloneRecord(r) : null;
        }
    }

    public IReadOnlyList<ModOperationTraceRecord> SnapshotRecords()
    {
        lock (_gate)
        {
            var list = new List<ModOperationTraceRecord>(_records.Count);
            foreach (var r in _records)
                list.Add(CloneRecord(r));
            return list;
        }
    }

    public string ExportReport()
    {
        var snap = SnapshotRecords();
        var sb = new StringBuilder(snap.Count * 128 + 64);
        sb.AppendLine($"# RimCoop ModOperationTracer Export (entries={snap.Count}, cap={MaxRetainedRecords})");
        for (int i = 0; i < snap.Count; i++)
        {
            var r = snap[i];
            sb.Append('[')
              .Append(r.TraceId)
              .Append("] key=").Append(r.CorrelationKey)
              .Append(" mod=").Append(r.SourceMod)
              .Append(" ctrl=").Append(r.ControlName)
              .Append(" target=").Append(r.TargetIdentity)
              .Append(" lastOk=").Append(r.LastSuccessfulStage)
              .Append(" outcome=").Append(r.Outcome)
              .Append(" fanout=").Append(r.BroadcastDeliveredPeers);
            if (!string.IsNullOrEmpty(r.FailureReason))
                sb.Append(" fail=").Append(r.FailureReason);
            if (!string.IsNullOrEmpty(r.PayloadSummary))
                sb.Append(" payload=").Append(r.PayloadSummary);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private ModOperationTraceRecord GetOrCreateLocked(string key, string mod, string ctrl, string target)
    {
        if (_byKey.TryGetValue(key, out var existing))
            return existing;

        var created = new ModOperationTraceRecord
        {
            TraceId = ++_nextTraceId,
            TimestampMs = Environment.TickCount64,
            CorrelationKey = key,
            SourceMod = SanitizeDetail(mod),
            ControlName = SanitizeDetail(ctrl),
            TargetIdentity = SanitizeDetail(target),
            LastSuccessfulStage = ModOpStage.Captured,
            Outcome = ModOpOutcome.InProgress
        };
        EnqueueLocked(created);
        return created;
    }

    private void EnqueueLocked(ModOperationTraceRecord rec)
    {
        while (_records.Count >= MaxRetainedRecords)
        {
            var evicted = _records.Dequeue();
            if (_byKey.TryGetValue(evicted.CorrelationKey, out var cur) && ReferenceEquals(cur, evicted))
                _byKey.Remove(evicted.CorrelationKey);
        }
        _records.Enqueue(rec);
        _byKey[rec.CorrelationKey] = rec;
    }

    private static ModOperationTraceRecord CloneRecord(ModOperationTraceRecord r) =>
        new()
        {
            TraceId = r.TraceId,
            TimestampMs = r.TimestampMs,
            CorrelationKey = r.CorrelationKey,
            SourceMod = r.SourceMod,
            ControlName = r.ControlName,
            TargetIdentity = r.TargetIdentity,
            PayloadSummary = r.PayloadSummary,
            LastSuccessfulStage = r.LastSuccessfulStage,
            Outcome = r.Outcome,
            FailureReason = r.FailureReason,
            BroadcastDeliveredPeers = r.BroadcastDeliveredPeers
        };
}
