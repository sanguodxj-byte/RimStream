using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimUiAutomation.BridgeTools;

public static class TimeSeriesAnalyzer
{
    /// <summary>
    /// Counts UI state flickers where a previously observed value returns after transitioning away
    /// (e.g. [0, 1, 0, 1] -> 2 flickers), while monotonic convergence [0, 0, 1, 1] -> 0 flickers.
    /// </summary>
    public static int CountScalarFlickers(IReadOnlyList<string> values)
    {
        if (values == null || values.Count < 3) return 0;

        var transitions = new List<string> { values[0] };
        for (int i = 1; i < values.Count; i++)
        {
            if (!string.Equals(values[i], transitions[^1], StringComparison.Ordinal))
                transitions.Add(values[i]);
        }

        if (transitions.Count < 3) return 0;

        int flickers = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal) { transitions[0] };
        for (int i = 1; i < transitions.Count; i++)
        {
            if (seen.Contains(transitions[i]))
                flickers++;
            seen.Add(transitions[i]);
        }
        return flickers;
    }

    /// <summary>
    /// Counts backward position reversals along consecutive non-trivial movement segments.
    /// Smooth forward turns keep positive/zero dot products and report 0 rollbacks;
    /// stationary micro-jitter smaller than minStepEpsilon is ignored.
    /// </summary>
    public static int CountMotionRollbacks(IReadOnlyList<(float X, float Z)> positions, float minStepEpsilon = 0.02f)
    {
        if (positions == null || positions.Count < 3) return 0;

        var segments = new List<(float Dx, float Dz, float LenSq)>();
        float epsSq = minStepEpsilon * minStepEpsilon;
        var anchor = positions[0];

        for (int i = 1; i < positions.Count; i++)
        {
            float dx = positions[i].X - anchor.X;
            float dz = positions[i].Z - anchor.Z;
            float lenSq = dx * dx + dz * dz;
            if (lenSq >= epsSq)
            {
                segments.Add((dx, dz, lenSq));
                anchor = positions[i];
            }
        }

        int rollbacks = 0;
        for (int i = 1; i < segments.Count; i++)
        {
            var prev = segments[i - 1];
            var cur = segments[i];
            float dot = prev.Dx * cur.Dx + prev.Dz * cur.Dz;
            if (dot >= 0f) continue;

            float magProduct = MathF.Sqrt(prev.LenSq * cur.LenSq);
            if (magProduct > 0f && (dot / magProduct) < -0.5f)
                rollbacks++;
        }
        return rollbacks;
    }
}

public sealed partial class RimUiTools
{
    [Tool("rimui/sample_timeseries",
        Description = "Capture a high-frequency main-thread time series (default 15 samples @ 100ms = 1.5s) of Thing/Pawn DrawPos, Position, Job, Drafted, Fuel/TargetFuelLevel, WorkPriority, open dialogs, TickAbs, and Verse errors, automatically computing flickerCount & rollbackCount.",
        ResultDescription = "{ ok, sampleCount, intervalMs, flickerCount, rollbackCount, maxDialogCount, errorDelta, samples }")]
    public async Task<object> SampleTimeSeries(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Number of samples (1..100, default 15).", Required = false)] int sampleCount = 15,
        [ToolParameter(Description = "Milliseconds between samples (20..1000, default 100).", Required = false)] int intervalMs = 100,
        [ToolParameter(Description = "Optional Thing/Pawn ID to track (-1 uses current SingleSelectedThing).", Required = false)] int thingId = -1,
        [ToolParameter(Description = "Optional WorkTypeDef defName to track priority flicker on tracked Pawn.", Required = false)] string? workTypeDefName = null,
        CancellationToken cancellationToken = default)
    {
        int count = Math.Clamp(sampleCount, 1, 100);
        int delayMs = Math.Clamp(intervalMs, 20, 1000);
        var samples = new List<object>(count);
        var drawPositions = new List<(float X, float Z)>(count);
        var stateTokens = new List<string>(count);
        int? initialErrors = null;
        int maxDialogs = 0;

        for (int s = 0; s < count; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sampleIdx = s;

            var snap = await ctx.MainThread.InvokeAsync<(object Sample, (float X, float Z)? Pos, string Token, int DialogCount, int ErrCount)>(() =>
            {
                var map = Find.CurrentMap;
                Thing? target = thingId > 0 ? FindThingOnMap(map, thingId) : Find.Selector?.SingleSelectedThing;
                var pawn = target as Pawn;

                float drawX = 0f, drawZ = 0f;
                bool hasPos = false;
                if (target != null)
                {
                    var dp = target.DrawPos;
                    drawX = dp.x;
                    drawZ = dp.z;
                    hasPos = true;
                }

                float? targetFuel = null;
                float? fuel = null;
                if (target is ThingWithComps twc)
                {
                    var refuel = twc.GetComp<CompRefuelable>();
                    if (refuel != null)
                    {
                        fuel = refuel.Fuel;
                        targetFuel = refuel.TargetFuelLevel;
                    }
                }

                int? workPrio = null;
                if (pawn?.workSettings != null && !string.IsNullOrWhiteSpace(workTypeDefName))
                {
                    var wd = DefDatabase<WorkTypeDef>.GetNamedSilentFail(workTypeDefName);
                    if (wd != null) workPrio = pawn.workSettings.GetPriority(wd);
                }

                int dlgCount = 0;
                var dlgNames = new List<string>();
                if (Find.WindowStack?.Windows is { } ws)
                {
                    for (int i = 0; i < ws.Count; i++)
                    {
                        var w = ws[i];
                        if (w == null || IsInternalDriverWindow(w) || w is MainTabWindow || w is ImmediateWindow) continue;
                        dlgCount++;
                        dlgNames.Add(w.GetType().Name);
                    }
                }

                int errCount = CountVerseErrorsInternal();
                int tickAbs = Find.TickManager?.TicksAbs ?? 0;
                string speed = Find.TickManager?.CurTimeSpeed.ToString() ?? "Unknown";

                string token = workPrio.HasValue
                    ? $"wp:{workPrio.Value}"
                    : targetFuel.HasValue
                        ? $"tf:{targetFuel.Value:0.###}"
                        : pawn != null
                            ? $"job:{pawn.CurJobDef?.defName ?? "none"}|d:{pawn.Drafted}"
                            : target != null
                                ? $"hp:{target.HitPoints}|stack:{target.stackCount}"
                                : "none";

                var obj = new
                {
                    index = sampleIdx,
                    tickAbs,
                    timeSpeed = speed,
                    thingId = target?.thingIDNumber ?? -1,
                    drawX,
                    drawZ,
                    cellX = target?.Position.x ?? -1,
                    cellZ = target?.Position.z ?? -1,
                    jobDef = pawn?.CurJobDef?.defName ?? "",
                    drafted = pawn?.Drafted ?? false,
                    fuel,
                    targetFuel,
                    workPriority = workPrio,
                    dialogCount = dlgCount,
                    dialogs = dlgNames,
                    errorCount = errCount
                };

                return (obj, hasPos ? (drawX, drawZ) : null, token, dlgCount, errCount);
            }, cancellationToken).ConfigureAwait(false);

            samples.Add(snap.Sample);
            if (snap.Pos.HasValue) drawPositions.Add(snap.Pos.Value);
            stateTokens.Add(snap.Token);
            if (!initialErrors.HasValue) initialErrors = snap.ErrCount;
            if (snap.DialogCount > maxDialogs) maxDialogs = snap.DialogCount;

            if (s + 1 < count)
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }

        int finalErrors = samples.Count > 0 ? await ctx.MainThread.InvokeAsync(CountVerseErrorsInternal, cancellationToken).ConfigureAwait(false) : 0;
        return new
        {
            ok = true,
            sampleCount = samples.Count,
            intervalMs = delayMs,
            flickerCount = TimeSeriesAnalyzer.CountScalarFlickers(stateTokens),
            rollbackCount = TimeSeriesAnalyzer.CountMotionRollbacks(drawPositions),
            maxDialogCount = maxDialogs,
            errorDelta = finalErrors - (initialErrors ?? finalErrors),
            samples
        };
    }

    [Tool("rimui/list_verse_errors",
        Description = "Read Verse.Log.Messages directly (capturing early startup/Mod ctor errors before RimBridge connected) with level filtering and stacktraces.",
        ResultDescription = "{ errorCount, warningCount, totalMatching, messages }")]
    public Task<object> ListVerseErrors(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Include warnings as well as errors (default false = errors only).", Required = false)] bool includeWarnings = false,
        [ToolParameter(Description = "Maximum trailing messages to return (default 50).", Required = false)] int limit = 50,
        [ToolParameter(Description = "Include full stackTrace per message (default false).", Required = false)] bool includeStackTrace = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            int errCount = 0;
            int warnCount = 0;
            var matched = new List<object>();

            foreach (var m in Verse.Log.Messages)
            {
                if (m.type == LogMessageType.Error) errCount++;
                else if (m.type == LogMessageType.Warning) warnCount++;

                if (m.type == LogMessageType.Error || (includeWarnings && m.type == LogMessageType.Warning))
                {
                    matched.Add(new
                    {
                        type = m.type.ToString(),
                        repeats = m.repeats,
                        text = m.text,
                        stackTrace = includeStackTrace ? m.StackTrace : null
                    });
                }
            }

            int take = Math.Clamp(limit, 1, 500);
            var tail = matched.Count > take ? matched.Skip(matched.Count - take).ToArray() : matched.ToArray();
            return new
            {
                errorCount = errCount,
                warningCount = warnCount,
                totalMatching = matched.Count,
                messages = tail
            };
        }, cancellationToken);

    private static int CountVerseErrorsInternal()
    {
        int n = 0;
        foreach (var m in Verse.Log.Messages)
        {
            if (m.type == LogMessageType.Error) n++;
        }
        return n;
    }
}
