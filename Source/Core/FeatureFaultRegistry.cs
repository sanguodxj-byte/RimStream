
namespace RimCoop.Core;

public enum FeatureFaultRole : byte
{
    Host = 1,
    Client = 2
}

public enum FeatureFaultOperation : byte
{
    ReadOnlyOrLocal = 1,
    DefinitelyNotExecuted = 2,
    MayHaveExecuted = 3
}

public enum FeatureIsolationAction : byte
{
    Allowed = 1,
    Paused = 2,
    ProbeAllowed = 3
}

public readonly record struct FeatureFaultKey(
    string SessionId,
    FeatureFaultRole Role,
    string SourcePackageId,
    string RuntimeTypeName,
    string Capability,
    string OperationStage)
{
    public int MapId { get; init; } = -1;
    public int TargetId { get; init; } = -1;
    internal string ProjectedKey => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{SessionId}|{(byte)Role}|{SourcePackageId}|{RuntimeTypeName}|{Capability}|{OperationStage}|{MapId}|{TargetId}");
}

public sealed record FeatureFaultSnapshot(
    FeatureFaultKey Identity,
    int ConsecutiveFailures,
    long TotalFailures,
    string LastReason,
    long BackoffUntilMs,
    int ProbeInFlight,
    long LastRecoveryMs,
    long FirstFailureMs);

/// <summary>
/// Bounded per-feature fault isolation. Callers report their own execution boundaries;
/// this registry never intercepts all exceptions or automatically retries uncertain effects.
/// </summary>
public sealed class FeatureFaultRegistry
{
    public const int DefaultFailureThreshold = 3;
    public const int DefaultMaxEntries = 256;
    private const long MaxBackoffMs = 60_000;

    private sealed class FaultEntry
    {
        public int ConsecutiveFailures;
        public long TotalFailures;
        public string LastReason = string.Empty;
        public long BackoffUntilMs;
        public bool ProbeInFlight;
        public long LastRecoveryMs;
        public long FirstFailureMs = -1;
        public long LastTouchedMs;
        public bool RequiresReconciliation;
        public long RequiredStateSeq;
    }

    private readonly object _gate = new();
    private readonly Dictionary<FeatureFaultKey, FaultEntry> _entries = new();
    private readonly int _failureThreshold;
    private readonly int _maxEntries;
    private int _entryCount;
    private long _changeVersion;

    public FeatureFaultRegistry(int failureThreshold = DefaultFailureThreshold, int maxEntries = DefaultMaxEntries)
    {
        if (failureThreshold <= 0) throw new ArgumentOutOfRangeException(nameof(failureThreshold));
        if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        _failureThreshold = failureThreshold;
        _maxEntries = maxEntries;
    }

    public static FeatureFaultRegistry Shared { get; } = new();
    public long ChangeVersion => Interlocked.Read(ref _changeVersion);
    public int Count => Volatile.Read(ref _entryCount);

    public bool IsProbeInFlight(FeatureFaultKey key)
    {
        if (Volatile.Read(ref _entryCount) == 0)
            return false;
        lock (_gate)
        {
            return _entries.TryGetValue(key, out var entry) && entry.ProbeInFlight;
        }
    }

    public int ActiveIsolatedCount(long nowMs)
    {
        lock (_gate)
        {
            int active = 0;
            foreach (var entry in _entries.Values)
            {
                if (entry.RequiresReconciliation || entry.BackoffUntilMs > nowMs || entry.ProbeInFlight)
                    active++;
            }
            return active;
        }
    }

    public bool ReportFailure(FeatureFaultKey key, string reason, long nowMs, FeatureFaultOperation certainty,
        long requiredStateSeq = 0)
    {
        Validate(key, nowMs);
        lock (_gate)
        {
            var entry = GetOrAdd(key, nowMs);
            if (entry.FirstFailureMs < 0) entry.FirstFailureMs = nowMs;
            entry.TotalFailures++;
            entry.ConsecutiveFailures++;
            entry.LastReason = Bound(reason);
            entry.LastTouchedMs = nowMs;
            if (certainty == FeatureFaultOperation.MayHaveExecuted)
            {
                entry.RequiresReconciliation = true;
                entry.RequiredStateSeq = Math.Max(0, requiredStateSeq);
            }
            if (entry.ConsecutiveFailures >= _failureThreshold || certainty == FeatureFaultOperation.MayHaveExecuted)
            {
                int exponent = Math.Min(4, Math.Max(0, entry.ConsecutiveFailures - _failureThreshold));
                entry.BackoffUntilMs = SafeAdd(nowMs, Math.Min(MaxBackoffMs, 1_000L << exponent));
            }
            entry.ProbeInFlight = false;
            entry.LastRecoveryMs = 0;
            _changeVersion++;
            return certainty != FeatureFaultOperation.MayHaveExecuted;
        }
    }

    public FeatureIsolationAction Evaluate(FeatureFaultKey key, long nowMs, FeatureFaultOperation certainty, out bool requiresReconciliation)
    {
        Validate(key, nowMs);
        requiresReconciliation = false;
        if (Volatile.Read(ref _entryCount) == 0)
            return FeatureIsolationAction.Allowed;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return FeatureIsolationAction.Allowed;
            if (entry.BackoffUntilMs <= 0) return FeatureIsolationAction.Allowed;
            if (entry.RequiresReconciliation || certainty == FeatureFaultOperation.MayHaveExecuted)
            {
                requiresReconciliation = true;
                return FeatureIsolationAction.Paused;
            }
            if (nowMs < entry.BackoffUntilMs || entry.ProbeInFlight) return FeatureIsolationAction.Paused;
            if (certainty != FeatureFaultOperation.ReadOnlyOrLocal) return FeatureIsolationAction.Paused;
            entry.ProbeInFlight = true;
            entry.LastTouchedMs = nowMs;
            return FeatureIsolationAction.ProbeAllowed;
        }
    }

    public void ReportProbeResult(FeatureFaultKey key, bool recovered, long nowMs, string? reason = null)
    {
        Validate(key, nowMs);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            entry.ProbeInFlight = false;
            entry.LastTouchedMs = nowMs;
            if (recovered)
            {
                entry.RequiresReconciliation = false;
                entry.BackoffUntilMs = 0;
                entry.ConsecutiveFailures = 0;
                entry.LastRecoveryMs = nowMs;
                entry.LastReason = string.Empty;
            }
            else
            {
                entry.TotalFailures++;
                entry.ConsecutiveFailures = Math.Max(_failureThreshold, entry.ConsecutiveFailures + 1);
                entry.LastReason = Bound(reason);
                entry.BackoffUntilMs = SafeAdd(nowMs, Math.Min(MaxBackoffMs, 5_000));
            }
            _changeVersion++;
        }
    }

    public bool Execute(FeatureFaultKey key, FeatureFaultOperation certainty, long nowMs, Action action, out string? rejection)
    {
        ArgumentNullException.ThrowIfNull(action);
        rejection = null;
        bool previousProbe = _inProbe.Value;
        var decision = Evaluate(key, nowMs, certainty, out bool reconcile);
        if (decision == FeatureIsolationAction.Paused)
        {
            rejection = reconcile ? "Execution outcome is uncertain; authoritative reconciliation is required" : "Feature is isolated during cooldown";
            return false;
        }
        _inProbe.Value = decision == FeatureIsolationAction.ProbeAllowed;
        try
        {
            action();
            if (decision == FeatureIsolationAction.ProbeAllowed) ReportProbeResult(key, true, nowMs);
            return true;
        }
        catch (Exception ex)
        {
            if (decision == FeatureIsolationAction.ProbeAllowed)
                ReportProbeResult(key, false, nowMs, ex.GetType().Name);
            else
                ReportFailure(key, ex.GetType().Name + ": " + ex.Message, nowMs, certainty);
            rejection = "Feature operation failed" + (certainty == FeatureFaultOperation.MayHaveExecuted ? "; outcome requires reconciliation" : string.Empty);
            return false;
        }
        finally
        {
            _inProbe.Value = previousProbe;
        }
    }

    public IReadOnlyList<FeatureFaultSnapshot> Snapshot(string? packageId = null)
    {
        lock (_gate)
        {
            var rows = new List<FeatureFaultSnapshot>(_entries.Count);
            foreach (var (identity, entry) in _entries)
            {
                if (packageId != null && !string.Equals(identity.SourcePackageId, packageId, StringComparison.Ordinal)) continue;
                rows.Add(new(identity, entry.ConsecutiveFailures, entry.TotalFailures, entry.LastReason,
                    entry.BackoffUntilMs, entry.ProbeInFlight ? 1 : 0, entry.LastRecoveryMs, entry.FirstFailureMs));
            }
            return rows;
        }
    }

    public void Reset(string? sessionId = null)
    {
        lock (_gate)
        {
            if (sessionId == null) _entries.Clear();
            else
            {
                foreach (var key in _entries.Keys.Where(k => string.Equals(k.SessionId, sessionId, StringComparison.Ordinal)).ToArray())
                    _entries.Remove(key);
            }
            Volatile.Write(ref _entryCount, _entries.Count);
            _changeVersion++;
        }
    }

    /// <summary>
    /// Clears reconciliation-blocked (<see cref="FeatureFaultOperation.MayHaveExecuted"/>) fault entries
    /// once authoritative state reconciliation (sector/full-map digest convergence or snapshot reload) confirms
    /// Host and Client state are back in sync and the entry's cooldown window has elapsed.
    /// </summary>
    public int NotifyAuthoritativeReconciliationConverged(
        long nowMs,
        string? sessionId = null,
        FeatureFaultRole? role = null,
        bool ignoreBackoff = false,
        Func<FeatureFaultKey, bool>? verified = null,
        long verifiedThrough = 0)
    {
        if (nowMs < 0) throw new ArgumentOutOfRangeException(nameof(nowMs));
        if (Volatile.Read(ref _entryCount) == 0)
            return 0;

        lock (_gate)
        {
            int cleared = 0;
            foreach (var (key, entry) in _entries)
            {
                if (!entry.RequiresReconciliation || entry.BackoffUntilMs <= 0)
                    continue;
                if (sessionId != null && !string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
                    continue;
                if (role.HasValue && key.Role != role.Value)
                    continue;
                if (!ignoreBackoff && nowMs < entry.BackoffUntilMs)
                    continue;
                if (verifiedThrough < entry.RequiredStateSeq)
                    continue;
                if (verified != null && !verified(key))
                    continue;

                entry.RequiresReconciliation = false;
                entry.BackoffUntilMs = 0;
                entry.ConsecutiveFailures = 0;
                entry.ProbeInFlight = false;
                entry.LastRecoveryMs = nowMs;
                entry.LastTouchedMs = nowMs;
                entry.LastReason = string.Empty;
                cleared++;
            }
            if (cleared > 0)
                _changeVersion++;
            return cleared;
        }
    }

    public int Prune(long nowMs, long olderThanMs)
    {
        lock (_gate)
        {
            int removed = 0;
            foreach (var pair in _entries.Where(kv => kv.Value.LastTouchedMs < nowMs - olderThanMs).ToArray())
                removed += _entries.Remove(pair.Key) ? 1 : 0;
            if (removed > 0)
            {
                Volatile.Write(ref _entryCount, _entries.Count);
                _changeVersion++;
            }
            return removed;
        }
    }

    private FaultEntry GetOrAdd(FeatureFaultKey key, long nowMs)
    {
        if (_entries.TryGetValue(key, out var entry)) return entry;
        if (_entries.Count >= _maxEntries)
        {
            FeatureFaultKey oldestKey = default;
            long oldestMs = long.MaxValue;
            bool hasOldest = false;
            foreach (var kv in _entries)
            {
                if (!hasOldest || kv.Value.LastTouchedMs < oldestMs)
                {
                    oldestMs = kv.Value.LastTouchedMs;
                    oldestKey = kv.Key;
                    hasOldest = true;
                }
            }
            if (hasOldest) _entries.Remove(oldestKey);
        }
        entry = new FaultEntry { LastTouchedMs = nowMs };
        _entries[key] = entry;
        Volatile.Write(ref _entryCount, _entries.Count);
        return entry;
    }

    private static string Bound(string? text) => string.IsNullOrWhiteSpace(text) ? "Unknown fault" : text.Length <= 240 ? text : text[..240];

    private static long SafeAdd(long first, long second) => first > long.MaxValue - second ? long.MaxValue : first + second;

    private static void Validate(FeatureFaultKey key, long nowMs)
    {
        if (nowMs < 0) throw new ArgumentOutOfRangeException(nameof(nowMs));
        if (string.IsNullOrWhiteSpace(key.SessionId) ||
            string.IsNullOrWhiteSpace(key.SourcePackageId) ||
            string.IsNullOrWhiteSpace(key.RuntimeTypeName) ||
            string.IsNullOrWhiteSpace(key.Capability) ||
            string.IsNullOrWhiteSpace(key.OperationStage))
            throw new ArgumentException("Fault key fields must be non-empty", nameof(key));
    }

    private static readonly ThreadLocal<bool> _inProbe = new(() => false);
    internal static bool IsInProbe => _inProbe.Value;
}
