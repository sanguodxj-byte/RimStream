using System.Collections;
using System.Reflection;
using UnityEngine;
using Verse;
using static RimCoop.Sync.MapVisualFrame;

namespace RimCoop.Sync;

// The two Isekai renderers consume value-type records. Restore only those
// records, never the attack, ability, random choices, audio or damage.
internal sealed class BurstVisualAdapter : MapVisualAdapter
{
    private readonly FieldInfo position, scale, started, appearance;
    private readonly bool pressure;
    private readonly Dictionary<string, object> effects = new(StringComparer.Ordinal);
    private readonly Dictionary<object, string> names = new(ReferenceEqualityComparer.Instance);

    internal BurstVisualAdapter(Type type, bool pressure, Type? registry = null)
        : base(pressure ? (ushort)3 : (ushort)2, 1, type, pressure ? "active" : "_puffs")
    {
        this.pressure = pressure;
        if (!Element.IsValueType) throw new InvalidOperationException("Expected a burst struct");
        position = Field(Element, "pos", typeof(Vector3));
        scale = Field(Element, pressure ? "radius" : "scale", typeof(float));
        started = Field(Element, pressure ? "start" : "startTick", pressure ? typeof(float) : typeof(int));
        appearance = Field(Element, pressure ? "color" : "effect", pressure ? typeof(Color) : null);
        if (pressure) return;
        registry ??= type.Assembly.GetType("IsekaiCreatures.Vfx.IsekaiVfxRegistry", throwOnError: false);
        if (registry == null)
            throw new MissingMemberException(type.Assembly.GetName().Name, "IsekaiCreatures.Vfx.IsekaiVfxRegistry");
        if (registry.GetField("All", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is not IDictionary all)
            throw new MissingFieldException(registry.FullName, "All");
        foreach (DictionaryEntry pair in all)
        {
            if (pair.Key is not string key || !appearance.FieldType.IsInstanceOfType(pair.Value)) continue;
            effects[key] = pair.Value!;
            names[pair.Value!] = key;
        }
    }

    protected override bool Write(BinaryWriter w, object item)
    {
        var style = appearance.GetValue(item);
        if (style == null) return false;
        if (pressure)
        {
            float age = ClientVisualTicker.CurrentRealtimeSeconds - (float)started.GetValue(item)!;
            if (age < 0 || age > 1.2f) return false;
            w.Write(age);
            WriteColor(w, (Color)style);
        }
        else
        {
            if (!names.TryGetValue(style, out string? key)) return false;
            w.Write((int)started.GetValue(item)!);
            WriteName(w, key);
        }
        WriteVector(w, (Vector3)position.GetValue(item)!);
        w.Write((float)scale.GetValue(item)!);
        return true;
    }

    internal override MapVisualPlayback Create(Map map, MapComponent component) => new Player(this, Items(component));

    private sealed class Player(BurstVisualAdapter api, IList items) : MapVisualPlayback<object?>
    {
        private readonly List<object> owned = new();

        protected override object? Read(BinaryReader reader, int tick)
        {
            object start;
            object? style;
            if (api.pressure)
            {
                start = ClientVisualTicker.CurrentRealtimeSeconds - Number(reader, 0f, 1.21f);
                style = ReadColor(reader);
            }
            else
            {
                int at = reader.ReadInt32();
                if (at < 0 || at > tick) throw new InvalidDataException();
                start = at;
                api.effects.TryGetValue(ReadName(reader), out style);
            }
            var pos = ReadVector(reader);
            float size = Number(reader, 0, 4096);
            if (style == null) return null;
            object value = Activator.CreateInstance(api.Element)!;
            api.position.SetValue(value, pos);
            api.scale.SetValue(value, size);
            api.started.SetValue(value, start);
            api.appearance.SetValue(value, style);
            return value;
        }

        protected override void Reconcile(object?[] samples, int tick)
        {
            Clear();
            foreach (var sample in samples)
            {
                if (sample == null) continue;
                items.Add(sample);
                owned.Add(sample);
            }
        }

        internal override void Clear()
        {
            foreach (var sample in owned) items.Remove(sample);
            owned.Clear();
        }
    }
}
