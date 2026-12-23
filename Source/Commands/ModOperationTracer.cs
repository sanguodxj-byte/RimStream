using System.Diagnostics;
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
    ClientApplied = 5,
    ClientVisible = 6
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

public enum SyncBottleneckKind : byte
{
    Unknown = 0,
    Normal = 1,
    HostQueued = 2,
    ClientApplyLag = 3,
    NetworkRtt = 4,
    PausedIdle = 5,
    CatchingUp = 6,
    Degraded = 7
}

public readonly record struct LatencyPercentiles(
    int SampleCount,
    double? P50Ms,
    double? P95Ms,
    double? MaxMs)
{
    public static LatencyPercentiles Empty => new(0, null, null, null);
}

public sealed record OperationLatencyDiagnostics(
    LatencyPercentiles Rtt,
    LatencyPercentiles ConfirmLatency,
    LatencyPercentiles VisibleLatency,
    LatencyPercentiles HostQueueWait,
    LatencyPercentiles ClientApplyDelay,
    double SamplingOverheadUs,
    int RepairCount,
    long StateLagSeq,
    long OldestPendingAgeMs,
    bool IsPaused,
    SyncBottleneckKind PrimaryBottleneck);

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

    // Same-end monotonic clock timestamps (ms from Stopwatch.GetTimestamp()).
    // Client clock domain: Input -> ClientSent -> Receipt -> ClientApplied -> FirstVisible.
    // Host clock domain: HostAccepted -> HostBroadcast.
    // Missing samples stay null and are reported as unknown (never cross-end subtracted).
    public long? InputMonoMs { get; set; }
    public long? ClientSentMonoMs { get; set; }
    public long? HostAcceptedMonoMs { get; set; }
    public long? HostBroadcastMonoMs { get; set; }
    public long? ReceiptMonoMs { get; set; }
    public long? ClientAppliedMonoMs { get; set; }
    public long? FirstVisibleMonoMs { get; set; }

    // Correlated cross-end / network metrics (null = unknown).
    public double? HostQueueWaitMs { get; set; }
    public double? RoundTripTimeMs { get; set; }
    public bool? GamePausedAtInput { get; set; }

    public double? InputToSendMs => DeltaIfValid(InputMonoMs, ClientSentMonoMs);
    public double? HostProcessMs => DeltaIfValid(HostAcceptedMonoMs, HostBroadcastMonoMs);
    public double? SendToReceiptMs => DeltaIfValid(ClientSentMonoMs, ReceiptMonoMs);
    public double? ReceiptToApplyMs => DeltaIfValid(ReceiptMonoMs, ClientAppliedMonoMs);
    public double? ApplyToVisibleMs => DeltaIfValid(ClientAppliedMonoMs, FirstVisibleMonoMs);
    public double? EndToEndConfirmMs => DeltaIfValid(InputMonoMs, ReceiptMonoMs);
    public double? EndToEndVisibleMs => DeltaIfValid(InputMonoMs, FirstVisibleMonoMs);

    private static double? DeltaIfValid(long? startMs, long? endMs) =>
        startMs.HasValue && endMs.HasValue && endMs.Value >= startMs.Value
            ? endMs.Value - startMs.Value
            : null;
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
    private long _totalSamplingStopwatchTicks;
    private long _totalSampleEvents;
    private volatile bool _enabled;

    public static ModOperationTracer Shared { get; } = new();

    public static long NowMonotonicMs() =>
        (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));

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
            _totalSamplingStopwatchTicks = 0;
            _totalSampleEvents = 0;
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
        long sampleStart = Stopwatch.GetTimestamp();
        long ts = nowMs > 0 ? nowMs : Environment.TickCount64;
        long mono = nowMs > 0 ? nowMs : NowMonotonicMs();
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
                Outcome = ModOpOutcome.InProgress,
                InputMonoMs = mono
            };
            EnqueueLocked(rec);
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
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
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = NowMonotonicMs();
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            if (sent)
            {
                rec.LastSuccessfulStage = ModOpStage.ClientSent;
                rec.ClientSentMonoMs ??= mono;
            }
            else
            {
                rec.Outcome = ModOpOutcome.ClientSendFailed;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(failureReason) ? "TransportTrySendFailed" : failureReason);
            }
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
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
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = NowMonotonicMs();
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, fallbackSourceMod ?? "RemotePeer", fallbackControl ?? correlationKey, fallbackTarget ?? "host");
            if (accepted)
            {
                rec.LastSuccessfulStage = ModOpStage.HostAccepted;
                rec.HostAcceptedMonoMs ??= mono;
            }
            else
            {
                rec.Outcome = ModOpOutcome.HostRejected;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(rejectReason) ? "HostRejected" : rejectReason);
            }
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordHostBroadcast(string correlationKey, int deliveredPeers)
    {
        if (!_enabled) return;
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = NowMonotonicMs();
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.LastSuccessfulStage = ModOpStage.HostBroadcast;
            rec.HostBroadcastMonoMs ??= mono;
            rec.BroadcastDeliveredPeers = deliveredPeers;
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordClientApplyResult(string correlationKey, bool applied, string? failureReason = null)
    {
        if (!_enabled) return;
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = NowMonotonicMs();
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, "HostBroadcast", correlationKey, "client");
            if (applied)
            {
                rec.LastSuccessfulStage = ModOpStage.ClientApplied;
                rec.ClientAppliedMonoMs ??= mono;
                rec.Outcome = ModOpOutcome.Completed;
                rec.FailureReason = string.Empty;
            }
            else
            {
                rec.Outcome = ModOpOutcome.ClientApplyFailed;
                rec.FailureReason = SanitizeDetail(string.IsNullOrWhiteSpace(failureReason) ? "ClientApplyReturnedFalse" : failureReason);
            }
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordClientReceipt(string correlationKey, long? monoMs = null, double? rttMs = null)
    {
        if (!_enabled) return;
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = monoMs ?? NowMonotonicMs();
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.ReceiptMonoMs = mono;
            if (rttMs.HasValue && rttMs.Value >= 0)
                rec.RoundTripTimeMs = rttMs.Value;
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordFirstVisible(string correlationKey, long? monoMs = null)
    {
        if (!_enabled) return;
        long sampleStart = Stopwatch.GetTimestamp();
        long mono = monoMs ?? NowMonotonicMs();
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.FirstVisibleMonoMs = mono;
            if (rec.LastSuccessfulStage == ModOpStage.ClientApplied)
                rec.LastSuccessfulStage = ModOpStage.ClientVisible;
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordHostQueueWait(string correlationKey, double hostQueueWaitMs)
    {
        if (!_enabled || hostQueueWaitMs < 0) return;
        long sampleStart = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (!_byKey.TryGetValue(correlationKey, out var rec)) return;
            rec.HostQueueWaitMs = hostQueueWaitMs;
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public void RecordOperationTiming(
        string correlationKey,
        long? inputMonoMs = null,
        long? clientSentMonoMs = null,
        long? hostAcceptedMonoMs = null,
        long? hostBroadcastMonoMs = null,
        long? receiptMonoMs = null,
        long? clientAppliedMonoMs = null,
        long? firstVisibleMonoMs = null,
        double? hostQueueWaitMs = null,
        double? rttMs = null,
        bool? gamePaused = null)
    {
        if (!_enabled) return;
        long sampleStart = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            var rec = GetOrCreateLocked(correlationKey, "TimingSample", correlationKey, "op");
            if (inputMonoMs.HasValue) rec.InputMonoMs = inputMonoMs.Value;
            if (clientSentMonoMs.HasValue) rec.ClientSentMonoMs = clientSentMonoMs.Value;
            if (hostAcceptedMonoMs.HasValue) rec.HostAcceptedMonoMs = hostAcceptedMonoMs.Value;
            if (hostBroadcastMonoMs.HasValue) rec.HostBroadcastMonoMs = hostBroadcastMonoMs.Value;
            if (receiptMonoMs.HasValue) rec.ReceiptMonoMs = receiptMonoMs.Value;
            if (clientAppliedMonoMs.HasValue) rec.ClientAppliedMonoMs = clientAppliedMonoMs.Value;
            if (firstVisibleMonoMs.HasValue) rec.FirstVisibleMonoMs = firstVisibleMonoMs.Value;
            if (hostQueueWaitMs.HasValue && hostQueueWaitMs.Value >= 0) rec.HostQueueWaitMs = hostQueueWaitMs.Value;
            if (rttMs.HasValue && rttMs.Value >= 0) rec.RoundTripTimeMs = rttMs.Value;
            if (gamePaused.HasValue) rec.GamePausedAtInput = gamePaused.Value;
            RecordSampleCostLocked(Stopwatch.GetTimestamp() - sampleStart);
        }
    }

    public OperationLatencyDiagnostics ComputeDiagnostics(
        long? currentRttMs = null,
        long stateLagSeq = 0,
        long oldestPendingAgeMs = 0,
        int repairCount = 0,
        bool isPaused = false)
    {
        var rttSamples = new List<double>();
        var confirmSamples = new List<double>();
        var visibleSamples = new List<double>();
        var hostQueueSamples = new List<double>();
        var clientApplySamples = new List<double>();
        double avgOverheadUs;

        lock (_gate)
        {
            avgOverheadUs = _totalSampleEvents > 0
                ? (_totalSamplingStopwatchTicks * (1_000_000.0 / Stopwatch.Frequency)) / _totalSampleEvents
                : 0.0;

            foreach (var r in _records)
            {
                if (r.RoundTripTimeMs.HasValue && r.RoundTripTimeMs.Value >= 0)
                    rttSamples.Add(r.RoundTripTimeMs.Value);
                if (r.EndToEndConfirmMs.HasValue)
                    confirmSamples.Add(r.EndToEndConfirmMs.Value);
                else if (r.SendToReceiptMs.HasValue)
                    confirmSamples.Add(r.SendToReceiptMs.Value);
                if (r.EndToEndVisibleMs.HasValue)
                    visibleSamples.Add(r.EndToEndVisibleMs.Value);
                if (r.HostQueueWaitMs.HasValue && r.HostQueueWaitMs.Value >= 0)
                    hostQueueSamples.Add(r.HostQueueWaitMs.Value);
                if (r.ReceiptToApplyMs.HasValue)
                    clientApplySamples.Add(r.ReceiptToApplyMs.Value);
            }
        }

        if (rttSamples.Count == 0 && currentRttMs.HasValue && currentRttMs.Value >= 0)
            rttSamples.Add(currentRttMs.Value);

        var rttP = ComputePercentiles(rttSamples);
        var confirmP = ComputePercentiles(confirmSamples);
        var visibleP = ComputePercentiles(visibleSamples);
        var hostQueueP = ComputePercentiles(hostQueueSamples);
        var clientApplyP = ComputePercentiles(clientApplySamples);

        var bottleneck = ClassifyBottleneck(
            rttP,
            confirmP,
            visibleP,
            hostQueueP,
            clientApplyP,
            stateLagSeq,
            oldestPendingAgeMs,
            repairCount,
            isPaused);

        return new OperationLatencyDiagnostics(
            rttP,
            confirmP,
            visibleP,
            hostQueueP,
            clientApplyP,
            avgOverheadUs,
            repairCount,
            stateLagSeq,
            oldestPendingAgeMs,
            isPaused,
            bottleneck);
    }

    public static LatencyPercentiles ComputePercentiles(List<double> samples)
    {
        if (samples.Count == 0)
            return LatencyPercentiles.Empty;
        samples.Sort();
        int n = samples.Count;
        int p50Idx = Math.Clamp((int)Math.Ceiling(0.50 * n) - 1, 0, n - 1);
        int p95Idx = Math.Clamp((int)Math.Ceiling(0.95 * n) - 1, 0, n - 1);
        return new LatencyPercentiles(n, samples[p50Idx], samples[p95Idx], samples[n - 1]);
    }

    private static SyncBottleneckKind ClassifyBottleneck(
        LatencyPercentiles rtt,
        LatencyPercentiles confirm,
        LatencyPercentiles visible,
        LatencyPercentiles hostQueue,
        LatencyPercentiles clientApply,
        long stateLagSeq,
        long oldestPendingAgeMs,
        int repairCount,
        bool isPaused)
    {
        if (repairCount > 0)
            return SyncBottleneckKind.Degraded;

        double hostQ = hostQueue.P95Ms ?? 0.0;
        double applyD = clientApply.P95Ms ?? 0.0;
        double rttD = rtt.P95Ms ?? 0.0;
        double confirmD = confirm.P95Ms ?? 0.0;

        bool hasHostQueueEvidence = hostQ >= 100.0 || (confirm.SampleCount > 0 && rtt.SampleCount > 0 && (confirmD - rttD) >= 120.0 && applyD < 80.0);
        bool hasClientApplyEvidence = applyD >= 100.0;

        if (hasHostQueueEvidence && hostQ >= applyD)
            return SyncBottleneckKind.HostQueued;
        if (hasClientApplyEvidence)
            return SyncBottleneckKind.ClientApplyLag;
        if (rttD >= 180.0)
            return SyncBottleneckKind.NetworkRtt;
        if (oldestPendingAgeMs >= 1500 || stateLagSeq > 0)
            return SyncBottleneckKind.CatchingUp;
        if (isPaused)
            return SyncBottleneckKind.PausedIdle;
        if (confirm.SampleCount == 0 && visible.SampleCount == 0 && rtt.SampleCount == 0)
            return SyncBottleneckKind.Unknown;
        return SyncBottleneckKind.Normal;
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
        var diag = ComputeDiagnostics();
        var sb = new StringBuilder(snap.Count * 160 + 160);
        sb.AppendLine($"# RimCoop ModOperationTracer Export (entries={snap.Count}, cap={MaxRetainedRecords}, overheadUs={diag.SamplingOverheadUs:0.00})");
        sb.AppendLine($"# Metrics: rtt={FormatPct(diag.Rtt)} confirm={FormatPct(diag.ConfirmLatency)} visible={FormatPct(diag.VisibleLatency)} hostQueue={FormatPct(diag.HostQueueWait)} clientApply={FormatPct(diag.ClientApplyDelay)} bottleneck={diag.PrimaryBottleneck}");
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
            if (r.RoundTripTimeMs.HasValue)
                sb.Append(" rttMs=").Append(r.RoundTripTimeMs.Value.ToString("0.#"));
            if (r.HostQueueWaitMs.HasValue)
                sb.Append(" hostQueueMs=").Append(r.HostQueueWaitMs.Value.ToString("0.#"));
            if (r.EndToEndConfirmMs.HasValue)
                sb.Append(" confirmMs=").Append(r.EndToEndConfirmMs.Value.ToString("0.#"));
            if (r.ReceiptToApplyMs.HasValue)
                sb.Append(" applyMs=").Append(r.ReceiptToApplyMs.Value.ToString("0.#"));
            if (r.EndToEndVisibleMs.HasValue)
                sb.Append(" visibleMs=").Append(r.EndToEndVisibleMs.Value.ToString("0.#"));
            if (r.GamePausedAtInput.HasValue)
                sb.Append(" paused=").Append(r.GamePausedAtInput.Value ? "1" : "0");
            if (!string.IsNullOrEmpty(r.FailureReason))
                sb.Append(" fail=").Append(r.FailureReason);
            if (!string.IsNullOrEmpty(r.PayloadSummary))
                sb.Append(" payload=").Append(r.PayloadSummary);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string FormatPct(LatencyPercentiles p) =>
        p.SampleCount == 0
            ? "unknown(n=0)"
            : $"p50={p.P50Ms:0.#}ms/p95={p.P95Ms:0.#}ms(n={p.SampleCount})";

    private void RecordSampleCostLocked(long elapsedStopwatchTicks)
    {
        if (elapsedStopwatchTicks > 0)
            _totalSamplingStopwatchTicks += elapsedStopwatchTicks;
        _totalSampleEvents++;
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
            BroadcastDeliveredPeers = r.BroadcastDeliveredPeers,
            InputMonoMs = r.InputMonoMs,
            ClientSentMonoMs = r.ClientSentMonoMs,
            HostAcceptedMonoMs = r.HostAcceptedMonoMs,
            HostBroadcastMonoMs = r.HostBroadcastMonoMs,
            ReceiptMonoMs = r.ReceiptMonoMs,
            ClientAppliedMonoMs = r.ClientAppliedMonoMs,
            FirstVisibleMonoMs = r.FirstVisibleMonoMs,
            HostQueueWaitMs = r.HostQueueWaitMs,
            RoundTripTimeMs = r.RoundTripTimeMs,
            GamePausedAtInput = r.GamePausedAtInput
        };
}
