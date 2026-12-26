using System.Diagnostics;
using Verse;

namespace RimCoop.Core;

/// <summary>
/// R627: Zero-allocation ring-buffer main-thread frame hitch and subsystem peak latency monitor.
/// Observes inter-frame wall-clock deltas during active gameplay (excluding LongEvent loading screens)
/// and correlates hitches with network pump, Scribe save/load, substate apply, and GC generation deltas.
/// </summary>
public static class FrameHitchMonitor
{
    public readonly record struct HitchEvent(
        long ObservedAtTick,
        double FrameMs,
        double NetworkPumpMs,
        double ScribeSaveMs,
        double ScribeLoadMs,
        double AgentRpcMs,
        int GcGen0Delta,
        int GcGen1Delta,
        int GcGen2Delta,
        string Label,
        long ObservedAtWallMs = 0);

    public readonly record struct SlowScribeSaveEntry(
        string Label,
        long Count,
        double TotalMs,
        double MaxMs,
        int MaxChars,
        long LastWallMs);

    private const int FrameSampleRingSize = 512;
    private const int RecentHitchRingSize = 32;
    private const double HitchRecordThresholdMs = 33.34;
    private const double SlowScribeSaveThresholdMs = 4.0;
    private const int MaxTrackedSlowSaveLabels = 32;
    private static readonly Dictionary<string, SlowScribeSaveEntry> SlowScribeSaves = new(StringComparer.Ordinal);
    private static readonly object SlowSaveGate = new();

    private static readonly double[] FrameSamples = new double[FrameSampleRingSize];
    private static readonly HitchEvent[] RecentHitches = new HitchEvent[RecentHitchRingSize];

    private static long _lastFrameTimestamp;
    private static int _warmupFramesRemaining = 2;
    private static int _lastGc0;
    private static int _lastGc1;
    private static int _lastGc2;

    private static int _sampleWriteIdx;
    private static int _sampleCount;
    private static int _hitchWriteIdx;
    private static int _hitchCount;

    private static double _framePumpMs;
    private static double _frameScribeSaveMs;
    private static double _frameScribeLoadMs;
    private static double _frameAgentRpcMs;
    private static string _frameMaxLabel = string.Empty;
    private static double _frameMaxLabelMs;

    public static long FramesObserved { get; private set; }
    public static double LastFrameMs { get; private set; }
    public static double MaxFrameMs { get; private set; }
    public static long HitchesOver33Ms { get; private set; }
    public static long HitchesOver50Ms { get; private set; }
    public static long HitchesOver100Ms { get; private set; }
    public static long HitchesOver250Ms { get; private set; }
    public static long HitchesOver500Ms { get; private set; }
    public static long HitchesOver1000Ms { get; private set; }

    public static double MaxNetworkPumpMs { get; private set; }
    public static double MaxAgentRpcMs { get; private set; }
    public static double MaxScribeSaveMs { get; private set; }
    public static int MaxScribeSaveChars { get; private set; }
    public static string MaxScribeSaveLabel { get; private set; } = string.Empty;
    public static long TotalScribeSaveCalls { get; private set; }

    public static double MaxScribeLoadMs { get; private set; }
    public static string MaxScribeLoadLabel { get; private set; } = string.Empty;
    public static long TotalScribeLoadCalls { get; private set; }

    public static long TotalGcGen0 { get; private set; }
    public static long TotalGcGen1 { get; private set; }
    public static long TotalGcGen2 { get; private set; }

    public static void Reset()
    {
        Array.Clear(FrameSamples, 0, FrameSamples.Length);
        Array.Clear(RecentHitches, 0, RecentHitches.Length);
        _lastFrameTimestamp = 0;
        _warmupFramesRemaining = 2;
        _lastGc0 = GC.CollectionCount(0);
        _lastGc1 = GC.CollectionCount(1);
        _lastGc2 = GC.CollectionCount(2);
        _sampleWriteIdx = 0;
        _sampleCount = 0;
        _hitchWriteIdx = 0;
        _hitchCount = 0;
        _framePumpMs = 0;
        _frameScribeSaveMs = 0;
        _frameScribeLoadMs = 0;
        _frameMaxLabel = string.Empty;
        _frameMaxLabelMs = 0;

        FramesObserved = 0;
        LastFrameMs = 0;
        MaxFrameMs = 0;
        HitchesOver33Ms = 0;
        HitchesOver50Ms = 0;
        HitchesOver100Ms = 0;
        HitchesOver250Ms = 0;
        HitchesOver500Ms = 0;
        HitchesOver1000Ms = 0;

        MaxNetworkPumpMs = 0;
        MaxAgentRpcMs = 0;
        MaxScribeSaveMs = 0;
        MaxScribeSaveChars = 0;
        MaxScribeSaveLabel = string.Empty;
        TotalScribeSaveCalls = 0;

        MaxScribeLoadMs = 0;
        MaxScribeLoadLabel = string.Empty;
        TotalScribeLoadCalls = 0;

        TotalGcGen0 = 0;
        TotalGcGen1 = 0;
        TotalGcGen2 = 0;
        lock (SlowSaveGate)
            SlowScribeSaves.Clear();
    }

    public static void NotifyDiscontinuity()
    {
        _warmupFramesRemaining = 2;
        _lastFrameTimestamp = 0;
    }

    public static void OnFrameBegin()
    {
        long nowTs = Stopwatch.GetTimestamp();
        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);

        bool activePlaying = Current.ProgramState == ProgramState.Playing &&
                             Current.Game != null &&
                             !LongEventHandler.AnyEventNowOrWaiting &&
                             !Mirror.MirrorWorldBootstrap.IsMirrorWorldLoading;
        if (!activePlaying)
        {
            _warmupFramesRemaining = 2;
            _lastFrameTimestamp = nowTs;
            _lastGc0 = gc0;
            _lastGc1 = gc1;
            _lastGc2 = gc2;
            ClearFrameAccumulators();
            return;
        }

        if (_warmupFramesRemaining > 0 || _lastFrameTimestamp <= 0)
        {
            if (_warmupFramesRemaining > 0)
                _warmupFramesRemaining--;
            _lastFrameTimestamp = nowTs;
            _lastGc0 = gc0;
            _lastGc1 = gc1;
            _lastGc2 = gc2;
            ClearFrameAccumulators();
            return;
        }

        double frameMs = Stopwatch.GetElapsedTime(_lastFrameTimestamp, nowTs).TotalMilliseconds;
        _lastFrameTimestamp = nowTs;

        int dGc0 = Math.Max(0, gc0 - _lastGc0);
        int dGc1 = Math.Max(0, gc1 - _lastGc1);
        int dGc2 = Math.Max(0, gc2 - _lastGc2);
        _lastGc0 = gc0;
        _lastGc1 = gc1;
        _lastGc2 = gc2;

        TotalGcGen0 += dGc0;
        TotalGcGen1 += dGc1;
        TotalGcGen2 += dGc2;

        FramesObserved++;
        LastFrameMs = frameMs;
        if (frameMs > MaxFrameMs)
            MaxFrameMs = frameMs;

        FrameSamples[_sampleWriteIdx] = frameMs;
        _sampleWriteIdx = (_sampleWriteIdx + 1) % FrameSampleRingSize;
        if (_sampleCount < FrameSampleRingSize)
            _sampleCount++;

        if (frameMs >= HitchRecordThresholdMs)
        {
            HitchesOver33Ms++;
            if (frameMs > 50.0) HitchesOver50Ms++;
            if (frameMs > 100.0) HitchesOver100Ms++;
            if (frameMs > 250.0) HitchesOver250Ms++;
            if (frameMs > 500.0) HitchesOver500Ms++;
            if (frameMs > 1000.0) HitchesOver1000Ms++;

            int tick = Current.Game?.tickManager?.TicksGame ?? -1;
            string label = !string.IsNullOrEmpty(_frameMaxLabel)
                ? _frameMaxLabel
                : (dGc2 > 0 ? "GC.Gen2" : (dGc1 > 0 ? "GC.Gen1" : "MainLoop"));

            RecentHitches[_hitchWriteIdx] = new HitchEvent(
                tick,
                Math.Round(frameMs, 3),
                Math.Round(_framePumpMs, 3),
                Math.Round(_frameScribeSaveMs, 3),
                Math.Round(_frameScribeLoadMs, 3),
                Math.Round(_frameAgentRpcMs, 3),
                dGc0,
                dGc1,
                dGc2,
                label,
                Environment.TickCount64);
            _hitchWriteIdx = (_hitchWriteIdx + 1) % RecentHitchRingSize;
            if (_hitchCount < RecentHitchRingSize)
                _hitchCount++;
        }

        ClearFrameAccumulators();
    }

    public static void RecordNetworkPump(double pumpMs)
    {
        _framePumpMs += pumpMs;
        if (_framePumpMs > MaxNetworkPumpMs)
            MaxNetworkPumpMs = _framePumpMs;
        double nonScribePumpMs = Math.Max(0.0, _framePumpMs - (_frameScribeSaveMs + _frameScribeLoadMs));
        if (nonScribePumpMs > _frameMaxLabelMs)
        {
            _frameMaxLabelMs = nonScribePumpMs;
            _frameMaxLabel = string.IsNullOrEmpty(_frameMaxLabel) || _frameMaxLabel.StartsWith("TickNetwork", StringComparison.Ordinal)
                ? "TickNetwork"
                : $"TickNetwork+{_frameMaxLabel}";
        }
    }

    public static void RecordAgentRpc(double rpcMs)
    {
        if (rpcMs <= 0.0)
            return;
        _frameAgentRpcMs += rpcMs;
        if (_frameAgentRpcMs > MaxAgentRpcMs)
            MaxAgentRpcMs = _frameAgentRpcMs;
        if (_frameAgentRpcMs > _frameMaxLabelMs)
        {
            _frameMaxLabelMs = _frameAgentRpcMs;
            _frameMaxLabel = "AgentRpc";
        }
    }

    public static void RecordScribeSave(double saveMs, int xmlChars, string label)
    {
        TotalScribeSaveCalls++;
        _frameScribeSaveMs += saveMs;
        if (saveMs > MaxScribeSaveMs)
        {
            MaxScribeSaveMs = saveMs;
            MaxScribeSaveChars = xmlChars;
            MaxScribeSaveLabel = label ?? string.Empty;
        }
        if (saveMs > _frameMaxLabelMs)
        {
            _frameMaxLabelMs = saveMs;
            _frameMaxLabel = string.IsNullOrEmpty(label) ? "ScribeSave" : $"Save:{label}";
        }
        if (saveMs >= SlowScribeSaveThresholdMs)
        {
            string key = string.IsNullOrEmpty(label) ? "Unknown" : label;
            long wallMs = Environment.TickCount64;
            lock (SlowSaveGate)
            {
                if (SlowScribeSaves.TryGetValue(key, out var prev))
                {
                    SlowScribeSaves[key] = new SlowScribeSaveEntry(
                        key,
                        prev.Count + 1,
                        prev.TotalMs + saveMs,
                        Math.Max(prev.MaxMs, saveMs),
                        Math.Max(prev.MaxChars, xmlChars),
                        wallMs);
                }
                else if (SlowScribeSaves.Count < MaxTrackedSlowSaveLabels)
                {
                    SlowScribeSaves[key] = new SlowScribeSaveEntry(
                        key,
                        1,
                        saveMs,
                        saveMs,
                        xmlChars,
                        wallMs);
                }
            }
        }
    }

    public static List<SlowScribeSaveEntry> GetSlowScribeSavesSnapshot()
    {
        List<SlowScribeSaveEntry> list;
        lock (SlowSaveGate)
        {
            list = new List<SlowScribeSaveEntry>(SlowScribeSaves.Values);
        }
        list.Sort(static (a, b) => b.MaxMs.CompareTo(a.MaxMs));
        return list;
    }

    public static void RecordScribeLoad(double loadMs, string label)
    {
        TotalScribeLoadCalls++;
        _frameScribeLoadMs += loadMs;
        if (loadMs > MaxScribeLoadMs)
        {
            MaxScribeLoadMs = loadMs;
            MaxScribeLoadLabel = label ?? string.Empty;
        }
        if (loadMs > _frameMaxLabelMs)
        {
            _frameMaxLabelMs = loadMs;
            _frameMaxLabel = string.IsNullOrEmpty(label) ? "ScribeLoad" : $"Load:{label}";
        }
    }

    public static (double P50, double P95, double P99) ComputePercentiles()
    {
        int count = _sampleCount;
        if (count <= 0)
            return (0, 0, 0);

        Span<double> scratch = stackalloc double[FrameSampleRingSize];
        for (int i = 0; i < count; i++)
            scratch[i] = FrameSamples[i];
        var slice = scratch.Slice(0, count);
        slice.Sort();

        int i50 = Math.Clamp((int)Math.Ceiling(count * 0.50) - 1, 0, count - 1);
        int i95 = Math.Clamp((int)Math.Ceiling(count * 0.95) - 1, 0, count - 1);
        int i99 = Math.Clamp((int)Math.Ceiling(count * 0.99) - 1, 0, count - 1);
        return (slice[i50], slice[i95], slice[i99]);
    }

    public static List<HitchEvent> GetRecentHitchesSnapshot()
    {
        var list = new List<HitchEvent>(_hitchCount);
        if (_hitchCount == 0)
            return list;
        int start = _hitchCount < RecentHitchRingSize ? 0 : _hitchWriteIdx;
        for (int i = 0; i < _hitchCount; i++)
        {
            int idx = (start + i) % RecentHitchRingSize;
            list.Add(RecentHitches[idx]);
        }
        return list;
    }

    private static void ClearFrameAccumulators()
    {
        _framePumpMs = 0;
        _frameScribeSaveMs = 0;
        _frameScribeLoadMs = 0;
        _frameAgentRpcMs = 0;
        _frameMaxLabel = string.Empty;
        _frameMaxLabelMs = 0;
    }
}
