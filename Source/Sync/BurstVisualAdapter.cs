using System.Collections;
using System.Reflection;
using UnityEngine;
using Verse;
using static RimCoop.Sync.MapVisualFrame;

namespace RimCoop.Sync;

/// <summary>
/// Declarative schema for value-type burst/aura/particle record renderers on a <see cref="MapComponent"/>.
/// Keeps <see cref="BurstVisualAdapter"/> 100% mod-agnostic; optional adapters supply only the field names
/// and optional registry type name.
/// </summary>
internal sealed record StructVisualAdapterSpec(
    ushort ChannelId,
    byte Version,
    string CollectionField,
    string PositionField,
    string ScaleField,
    string StartTimeField,
    bool UsesRealtimeSeconds,
    string AppearanceField,
    string? RegistryTypeFullName = null,
    string RegistryDictionaryField = "All",
    float MaxRealtimeAgeSeconds = 1.2f);

// Generic adapter for value-type burst/aura VFX renderers. Restores only visual records,
// never gameplay attacks, abilities, random choices, audio or damage.
internal sealed class BurstVisualAdapter : MapVisualAdapter
{
    internal override bool OwnsUpdate => false;
    internal override bool OwnsOnGui => false;
    private static readonly StructVisualAdapterSpec PressurePreset = new(
        ChannelId: 3,
        Version: 1,
        CollectionField: "active",
        PositionField: "pos",
        ScaleField: "radius",
        StartTimeField: "start",
        UsesRealtimeSeconds: true,
        AppearanceField: "color");

    private static readonly StructVisualAdapterSpec PuffPreset = new(
        ChannelId: 2,
        Version: 1,
        CollectionField: "_puffs",
        PositionField: "pos",
        ScaleField: "scale",
        StartTimeField: "startTick",
        UsesRealtimeSeconds: false,
        AppearanceField: "effect");

    private readonly StructVisualAdapterSpec spec;
    private readonly FieldInfo position, scale, started, appearance;
    private readonly Dictionary<string, object> effects = new(StringComparer.Ordinal);
    private readonly Dictionary<object, string> names = new(ReferenceEqualityComparer.Instance);

    internal BurstVisualAdapter(Type type, bool pressure, Type? registry = null)
        : this(type, pressure ? PressurePreset : PuffPreset, registry)
    {
    }

    internal BurstVisualAdapter(Type type, StructVisualAdapterSpec spec, Type? registryOverride = null)
        : base(spec.ChannelId, spec.Version, type, spec.CollectionField)
    {
        this.spec = spec;
        if (!Element.IsValueType) throw new InvalidOperationException("Expected a burst struct");
        position = Field(Element, spec.PositionField, typeof(Vector3));
        scale = Field(Element, spec.ScaleField, typeof(float));
        started = Field(Element, spec.StartTimeField, spec.UsesRealtimeSeconds ? typeof(float) : typeof(int));
        appearance = Field(Element, spec.AppearanceField, spec.UsesRealtimeSeconds ? typeof(Color) : null);
        if (spec.UsesRealtimeSeconds) return;

        var registry = registryOverride ??
            (!string.IsNullOrWhiteSpace(spec.RegistryTypeFullName)
                ? type.Assembly.GetType(spec.RegistryTypeFullName, throwOnError: false)
                : null);
        if (registry == null)
            throw new MissingMemberException(type.Assembly.GetName().Name, spec.RegistryTypeFullName ?? "(registry)");
        if (registry.GetField(spec.RegistryDictionaryField, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is not IDictionary all)
            throw new MissingFieldException(registry.FullName, spec.RegistryDictionaryField);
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
        if (spec.UsesRealtimeSeconds)
        {
            float age = ClientVisualTicker.CurrentRealtimeSeconds - (float)started.GetValue(item)!;
            if (age < 0 || age > spec.MaxRealtimeAgeSeconds) return false;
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
            if (api.spec.UsesRealtimeSeconds)
            {
                start = ClientVisualTicker.CurrentRealtimeSeconds - Number(reader, 0f, api.spec.MaxRealtimeAgeSeconds + 0.01f);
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
