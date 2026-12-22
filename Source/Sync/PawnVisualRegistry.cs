using System.Runtime.CompilerServices;
using Verse;

namespace RimCoop.Sync;

/// <summary>Register once on the game thread. Callbacks must only change visual state.</summary>
public static class PawnVisualRegistry
{
    public delegate bool ApplyVisual(ThingComp component, ReadOnlySpan<byte> payload, int deltaTicks);

    private sealed record Channel(ushort Id, byte Version, Type Type, Func<ThingComp, byte[]?> Capture, ApplyVisual Apply);
    private sealed class Playback { public int? Tick; }
    private static readonly List<Channel> Channels = new();
    private static readonly Dictionary<Type, Action<ThingComp, int>> Updates = new();
    internal static IEnumerable<Type> RegisteredTypes => Channels.Select(c => c.Type).Concat(Updates.Keys);
    private static readonly ConditionalWeakTable<ThingComp, Playback> Clocks = new();

    private static void Validate(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!typeof(ThingComp).IsAssignableFrom(type) || type.ContainsGenericParameters ||
            !ThingScribeSerializer.IsNonCoreModType(type))
            throw new ArgumentException("Expected a mod ThingComp", nameof(type));
        if (Channels.Any(c => c.Type == type) || Updates.ContainsKey(type))
            throw new InvalidOperationException($"Visual component already registered: {type}");
    }

    /// <summary>Use a stable nonzero ID and version on both peers. Null omits a sample.</summary>
    public static void RegisterHostDriven(ushort id, byte version, Type componentType,
        Func<ThingComp, byte[]?> capture, ApplyVisual apply)
    {
        Validate(componentType);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(apply);
        if (id == 0 || version == 0 || Channels.Any(c => c.Id == id))
            throw new ArgumentException("Invalid or duplicate visual channel");
        Channels.Add(new(id, version, componentType, capture, apply));
        Channels.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    /// <summary>Opt in to a local visual clock. Never register simulation or gameplay code.</summary>
    public static void RegisterVisualUpdate(Type componentType, Action<ThingComp, int> update)
    {
        Validate(componentType);
        ArgumentNullException.ThrowIfNull(update);
        Updates.Add(componentType, update);
    }

    internal static bool HasUpdates => Updates.Count != 0;
    internal static void Reset() => Clocks.Clear();

    // An ID names a component type hierarchy. Ambiguous instances on the same pawn cannot safely be paired.
    private static ThingComp? Find(Pawn pawn, Type type)
    {
        ThingComp? found = null;
        foreach (var comp in pawn.AllComps)
        {
            if (comp == null || !type.IsInstanceOfType(comp)) continue;
            if (found != null) return null;
            found = comp;
        }
        return found;
    }

    private static Action<ThingComp, int>? ResolveUpdateCallback(Type runtimeType)
    {
        for (Type? cur = runtimeType; cur != null && typeof(ThingComp).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            if (Updates.TryGetValue(cur, out var cb))
                return cb;
        }
        return null;
    }

    internal static VisualChannel? Capture(Pawn pawn)
    {
        if (Channels.Count == 0 || pawn.AllComps is not { Count: > 0 }) return null;
        return CaptureFrom(pawn, 0, VisualChannel.MaxCount);
    }

    // Build the ordered list without allocating a temporary collection per frame.
    // Only matched samples recurse, so depth is bounded by MaxCount.
    private static VisualChannel? CaptureFrom(Pawn pawn, int index, int remaining)
    {
        for (int i = index; i < Channels.Count; i++)
        {
            var channel = Channels[i];
            if (Find(pawn, channel.Type) is not { } comp) continue;
            byte[]? payload;
            try
            {
                payload = channel.Capture(comp);
                if (payload == null) continue;
                if (payload.Length is 0 or > VisualChannel.MaxBytes) throw new InvalidDataException("Invalid payload length");
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimCoop.ModCompat] Skipped visual channel {channel.Id}: {ex.Message}", 7310921 + channel.Id);
                continue;
            }
            if (remaining == 0)
            {
                Log.WarningOnce("[RimCoop.ModCompat] Too many visual channels on one pawn", 7210919);
                break;
            }
            return new VisualChannel(channel.Id, channel.Version, payload, CaptureFrom(pawn, i + 1, remaining - 1));
        }
        return null;
    }

    internal static void Apply(Pawn pawn, VisualChannel? sample, int tick)
    {
        for (; sample != null; sample = sample.Next)
        {
            foreach (var channel in Channels)
            {
                if (channel.Id != sample.Id || channel.Version != sample.Version ||
                    Find(pawn, channel.Type) is not { } comp) continue;
                var clock = Clocks.GetOrCreateValue(comp);
                if (clock.Tick > tick) break;
                // A paused host can send corrections with the same tick.
                int delta = ClientVisualTicker.ClampVisualTickDelta(clock.Tick ?? tick, tick);
                bool applied = false;
                if (ClientAnimationDriver.RunVisualRenderNodeCompTickSafely(channel.Type,
                    () => applied = channel.Apply(comp, sample.Data, delta)) && applied)
                    clock.Tick = tick;
                break;
            }
        }
    }

    internal static void StepLocal(ThingComp comp, int tick, bool paused)
    {
        var update = ResolveUpdateCallback(comp.GetType());
        if (update == null) return;
        var clock = Clocks.GetOrCreateValue(comp);
        long prev = clock.Tick ?? tick;
        long rawDelta = (long)tick - prev;
        clock.Tick = tick;
        if (paused || rawDelta <= 0) return;
        int clamped = ClientVisualTicker.ClampVisualTickDelta(prev, tick);
        ClientAnimationDriver.RunVisualRenderNodeCompTickSafely(comp.GetType(), () => update(comp, clamped));
    }
}
