using System.Collections.Concurrent;
using Verse;

namespace RimCoop.Sync;

/// <summary>
/// Categorizes runtime sync, command, serialization, reflection, and visual fallback faults for ARCH-U22.
/// </summary>
public enum SyncFaultCategory
{
    AuthoritativeExecution = 0,
    Serialization = 1,
    TransportSend = 2,
    RemoteApply = 3,
    OptionalReflection = 4,
    VisualFallback = 5
}

/// <summary>
/// Thread-safe fault classifier providing cumulative per-category and per-callsite counters
/// plus time-windowed rate-limited warning emission so repeated recoverable exceptions never spam logs
/// while critical authoritative/serialization/send/apply failures remain 100% traceable.
/// Zero HarmonyLib / RimCoop.Mirror dependency so SyncChecks compiles it standalone.
/// </summary>
public static class SyncFaultTracker
{
    public const long DefaultRateLimitWindowMs = 10_000;
    public const int DefaultMaxLogsPerWindow = 2;

    private sealed class SiteState
    {
        public readonly object Gate = new();
        public long TotalCount;
        public long LoggedCount;
        public long SuppressedInWindow;
        public long WindowStartMs = long.MinValue;
        public int LogsInCurrentWindow;
        public string LastSummary = string.Empty;
    }

    private static readonly long[] CategoryCounts = new long[6];
    private static readonly ConcurrentDictionary<string, SiteState> Sites = new(StringComparer.Ordinal);

    internal static Func<long>? ClockMsOverrideForTest { get; set; }
    internal static Action<string>? LogSinkOverrideForTest { get; set; }

    public static long TotalFaultCount
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < CategoryCounts.Length; i++)
                sum += Volatile.Read(ref CategoryCounts[i]);
            return sum;
        }
    }

    public static long GetCategoryCount(SyncFaultCategory category)
    {
        int idx = (int)category;
        return (uint)idx < (uint)CategoryCounts.Length ? Volatile.Read(ref CategoryCounts[idx]) : 0;
    }

    public static long GetSiteCount(string siteKey)
    {
        if (string.IsNullOrEmpty(siteKey) || !Sites.TryGetValue(siteKey, out var state))
            return 0;
        lock (state.Gate)
            return state.TotalCount;
    }

    public static long GetSiteLoggedCount(string siteKey)
    {
        if (string.IsNullOrEmpty(siteKey) || !Sites.TryGetValue(siteKey, out var state))
            return 0;
        lock (state.Gate)
            return state.LoggedCount;
    }

    public static void Reset()
    {
        for (int i = 0; i < CategoryCounts.Length; i++)
            Volatile.Write(ref CategoryCounts[i], 0);
        Sites.Clear();
    }

    public static void RecordCritical(
        SyncFaultCategory category,
        string siteKey,
        Exception? ex = null,
        string? detail = null,
        long windowMs = DefaultRateLimitWindowMs) =>
        RecordInternal(category, siteKey, isCritical: true, ex, detail, windowMs);

    public static void RecordRecoverable(
        SyncFaultCategory category,
        string siteKey,
        Exception? ex = null,
        string? fallbackNote = null,
        long windowMs = DefaultRateLimitWindowMs) =>
        RecordInternal(category, siteKey, isCritical: false, ex, fallbackNote, windowMs);

    private static void RecordInternal(
        SyncFaultCategory category,
        string siteKey,
        bool isCritical,
        Exception? ex,
        string? note,
        long windowMs)
    {
        int idx = (int)category;
        if ((uint)idx < (uint)CategoryCounts.Length)
            Interlocked.Increment(ref CategoryCounts[idx]);

        string key = string.IsNullOrEmpty(siteKey) ? "UnknownSite" : siteKey;
        var state = Sites.GetOrAdd(key, static _ => new SiteState());
        long nowMs = ClockMsOverrideForTest?.Invoke() ?? Environment.TickCount64;
        long effectiveWindow = windowMs > 0 ? windowMs : DefaultRateLimitWindowMs;

        string? messageToEmit = null;
        lock (state.Gate)
        {
            state.TotalCount++;
            Exception? root = ex?.InnerException ?? ex;
            string errDesc = root != null ? $"{root.GetType().Name}: {root.Message}" : "fault";
            state.LastSummary = string.IsNullOrEmpty(note) ? errDesc : $"{errDesc} ({note})";

            bool newWindow = state.WindowStartMs == long.MinValue || nowMs - state.WindowStartMs >= effectiveWindow;
            long carriedSuppressed = 0;
            if (newWindow)
            {
                carriedSuppressed = state.SuppressedInWindow;
                state.SuppressedInWindow = 0;
                state.WindowStartMs = nowMs;
                state.LogsInCurrentWindow = 0;
            }

            if (state.LogsInCurrentWindow < DefaultMaxLogsPerWindow)
            {
                state.LogsInCurrentWindow++;
                state.LoggedCount++;
                string severity = isCritical ? "CRITICAL" : "RECOVERABLE";
                string suppressedSuffix = carriedSuppressed > 0 ? $" [+{carriedSuppressed} suppressed]" : string.Empty;
                messageToEmit = $"[RimCoop.Fault/{category}/{severity}] {key} (#{state.TotalCount}){suppressedSuffix}: {state.LastSummary}";
            }
            else
            {
                state.SuppressedInWindow++;
            }
        }

        if (messageToEmit != null)
        {
            var sink = LogSinkOverrideForTest;
            if (sink != null)
                sink(messageToEmit);
            else
                Log.Warning(messageToEmit);
        }
    }
}
