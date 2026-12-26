namespace RimCoop.Sync;

/// <summary>
/// Monotonic timed-buffer pose interpolator for Mirror Client pawns/vehicles.
/// Eliminates RimWorld's local PawnTweener spring rubber-banding ("边动边回滚") caused by
/// Client TickManager being frozen (cachedMovePercentage=0) or out-of-order/bursty packet arrival.
/// </summary>
public sealed class MirrorPawnInterpolator
{
    public const double DefaultInterpDelaySec = 0.065;
    public const float TeleportSnapDistanceSq = 9.0f;
    private const int MaxSamplesPerPawn = 6;
    private const double MinDistinctTimeDeltaSec = 0.0005;

    private readonly record struct PoseSample(double TimeSec, float X, float Z);

    private sealed class PawnTrack
    {
        public int LastHostTick;
        public double Interval, Jitter, Delay = DefaultInterpDelaySec;
        public double LastRenderTime = double.NegativeInfinity;

        public void ResetCadence()
        {
            Interval = Jitter = 0;
            Delay = DefaultInterpDelaySec;
        }

        public void ObserveInterval(double gap)
        {
            // Idle pawns have no periodic deltas. Do not count their silence as network jitter.
            if (gap > 0.25)
            {
                ResetCadence();
                return;
            }
            if (gap < 0.010) return;
            if (Interval == 0) Interval = gap;
            Jitter += (Math.Abs(gap - Interval) - Jitter) * 0.2;
            Interval += (gap - Interval) * 0.25;
            double target = Math.Clamp(Interval + 0.010 + 1.5 * Jitter, DefaultInterpDelaySec, 0.175);
            Delay += Math.Clamp(target - Delay, -0.004, 0.012);
        }
        public readonly List<PoseSample> Samples = new(MaxSamplesPerPawn);
    }

    private readonly Dictionary<int, PawnTrack> _tracks = new();

    public double InterpDelaySec { get; set; } = DefaultInterpDelaySec;

    public bool PushSample(int thingId, int hostTick, double nowSec, float drawX, float drawZ, out bool snapped, bool resetAndSnap = false)
    {
        if (!_tracks.TryGetValue(thingId, out var track))
        {
            track = new PawnTrack { LastHostTick = hostTick };
            track.Samples.Add(new PoseSample(nowSec, drawX, drawZ));
            _tracks[thingId] = track;
            snapped = true;
            return true;
        }

        if (hostTick < track.LastHostTick)
        {
            snapped = false;
            return false;
        }

        var samples = track.Samples;
        if (resetAndSnap || samples.Count == 0)
        {
            samples.Clear();
            track.ResetCadence();
            track.LastRenderTime = double.NegativeInfinity;
            samples.Add(new PoseSample(nowSec, drawX, drawZ));
            track.LastHostTick = hostTick;
            snapped = true;
            return true;
        }

        var last = samples[^1];
        float dx = drawX - last.X;
        float dz = drawZ - last.Z;
        if (dx * dx + dz * dz > TeleportSnapDistanceSq)
        {
            samples.Clear();
            track.ResetCadence();
            track.LastRenderTime = double.NegativeInfinity;
            samples.Add(new PoseSample(nowSec, drawX, drawZ));
            track.LastHostTick = hostTick;
            snapped = true;
            return true;
        }

        if (hostTick == track.LastHostTick || nowSec <= last.TimeSec + MinDistinctTimeDeltaSec)
        {
            samples[^1] = new PoseSample(Math.Max(last.TimeSec, nowSec), drawX, drawZ);
        }
        else
        {
            if (dx != 0 || dz != 0) track.ObserveInterval(nowSec - last.TimeSec);
            if (samples.Count >= MaxSamplesPerPawn)
                samples.RemoveAt(0);
            samples.Add(new PoseSample(nowSec, drawX, drawZ));
        }

        track.LastHostTick = hostTick;
        snapped = false;
        return true;
    }

    public bool TrySamplePosition(int thingId, double nowSec, out float x, out float z)
    {
        if (!_tracks.TryGetValue(thingId, out var track) || track.Samples.Count == 0)
        {
            x = 0f;
            z = 0f;
            return false;
        }

        var samples = track.Samples;
        if (samples.Count == 1)
        {
            x = samples[0].X;
            z = samples[0].Z;
            return true;
        }

        // Preserve explicit fixed-delay overrides. Growing the buffer cannot rewind playback.
        double delay = InterpDelaySec == DefaultInterpDelaySec ? track.Delay : Math.Max(0.0, InterpDelaySec);
        double renderTime = Math.Max(nowSec - delay, track.LastRenderTime);
        track.LastRenderTime = Math.Min(samples[^1].TimeSec, renderTime);
        if (renderTime <= samples[0].TimeSec)
        {
            x = samples[0].X;
            z = samples[0].Z;
            return true;
        }

        int lastIdx = samples.Count - 1;
        if (renderTime >= samples[lastIdx].TimeSec)
        {
            x = samples[lastIdx].X;
            z = samples[lastIdx].Z;
            return true;
        }

        for (int i = 0; i < lastIdx; i++)
        {
            var a = samples[i];
            var b = samples[i + 1];
            if (renderTime <= b.TimeSec)
            {
                double dt = b.TimeSec - a.TimeSec;
                float t = dt > 1e-6 ? (float)Math.Clamp((renderTime - a.TimeSec) / dt, 0.0, 1.0) : 1f;
                x = a.X + (b.X - a.X) * t;
                z = a.Z + (b.Z - a.Z) * t;
                return true;
            }
        }

        x = samples[lastIdx].X;
        z = samples[lastIdx].Z;
        return true;
    }

    public void Remove(int thingId)
    {
        _tracks.Remove(thingId);
    }

    public void Clear()
    {
        _tracks.Clear();
    }
}
