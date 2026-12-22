using Verse;

namespace RimCoop.Sync;

/// <summary>Register once on the main thread during mod initialization. A signal is a
/// read-only observation, never a command. Attach returns cleanup, or null to retry
/// after the actor is available. The host and mirror must agree on id/channel/version.</summary>
public static class RuntimeStateProviders
{
    public static void Register<T>(string id, ushort channel, byte version,
        Func<T, IEnumerable<RuntimeSignal>> capture, Func<T, RuntimeSignal, bool> validate,
        Func<T, RuntimeSignal, Thing?, Action?> attach) where T : MapComponent
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(validate);
        ArgumentNullException.ThrowIfNull(attach);
        if (string.IsNullOrWhiteSpace(id) || MapVisualFrame.Utf8.GetByteCount(id) > 128 ||
            channel < 1024 || version == 0 || typeof(T).IsAbstract || typeof(T) == typeof(MapComponent))
            throw new ArgumentException("Expected a concrete map component, provider ID, channel >= 1024 and nonzero version.");
        MapVisualRegistry.Register(new Provider<T>(id, channel, version, capture, validate, attach));
    }

    private sealed class Provider<T>(string id, ushort channel, byte version,
        Func<T, IEnumerable<RuntimeSignal>> capture, Func<T, RuntimeSignal, bool> validate,
        Func<T, RuntimeSignal, Thing?, Action?> attach) : RuntimePresentation(channel, typeof(T), null, version)
        where T : MapComponent
    {
        internal override bool OwnsDraws => false;
        protected override void Collect(MapComponent component, List<RuntimeSignal> output)
        {
            foreach (var s in capture((T)component))
            {
                if (s.Actor <= 0 || s.Start < 0 || !float.IsFinite(s.Value) || string.IsNullOrEmpty(s.Key) ||
                    MapVisualFrame.Utf8.GetByteCount(s.Key) > 128 || !validate((T)component, s))
                    throw new InvalidDataException("Invalid runtime observation for " + id);
                output.Add(s);
                if (output.Count == MapVisualFrame.MaxInstances) break;
            }
        }

        protected override bool Write(BinaryWriter writer, object item)
        {
            // Channel numbers alone can collide when clients have different mod sets.
            MapVisualFrame.WriteName(writer, id);
            return base.Write(writer, item);
        }

        internal override MapVisualPlayback Create(Map map, MapComponent component) =>
            new Player(map, Channel, id, (T)component, validate, attach);

        private sealed class Player(Map owner, ushort wireChannel, string providerId, T component,
            Func<T, RuntimeSignal, bool> accepts, Func<T, RuntimeSignal, Thing?, Action?> bind)
            : Playback(owner, wireChannel)
        {
            protected override RuntimeSignal Read(BinaryReader reader, int tick)
            {
                if (MapVisualFrame.ReadName(reader) != providerId) throw new InvalidDataException("Provider mismatch");
                return base.Read(reader, tick);
            }
            protected override bool Valid(RuntimeSignal[] samples) => samples.All(s => accepts(component, s));
            protected override Action? Attach(RuntimeSignal signal, Thing? actor, Def? definition) => bind(component, signal, actor);
        }
    }
}
