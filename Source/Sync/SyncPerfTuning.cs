namespace RimCoop.Sync;

/// <summary>
/// Item 18: Pure C# bandwidth and performance tuning helpers for large late-game colonies
/// (adaptive pawn pose publish cadence and FNV-1a XML deduplication hashing).
/// </summary>
public static class SyncPerfTuning
{
    // Soft budgets are checked between complete records. A single callback
    // can overrun its slice and must never be interrupted inside Scribe.
    internal const double RefreshBudgetMs = 1.5;
    internal const double ComponentBudgetMs = 1;
    internal const int ComponentBatchLimit = 12;
    public const long SubstateCoalesceMs = 150;
    public const long WorldPawnsSubstateCoalesceMs = 8000;
    public const long HeavyCasketDirtyScanCooldownMs = 6000;

    /// <summary>
    /// Adaptive pose publish interval based on total spawned pawn count
    /// to keep bandwidth and CPU bounded on large late-game colonies.
    /// </summary>
    public static long ComputeAdaptivePoseIntervalMs(int pawnCount)
    {
        if (pawnCount <= 25) return 33;
        if (pawnCount <= 60) return 50;
        if (pawnCount <= 120) return 80;
        return 125;
    }

    public static ulong ComputeFnv1a64(string text)
    {
        ulong hash = 14695981039346656037UL;
        if (string.IsNullOrEmpty(text)) return hash;
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
