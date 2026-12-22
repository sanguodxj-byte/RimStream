using System.Runtime.CompilerServices;
using UnityEngine;

namespace RimCoop.Sync;

/// <summary>Optional main-thread bindings for atlases loaded outside the mod texture catalog.</summary>
public static class MapDrawRegistry
{
    internal const ulong Runtime = 1UL << 63;
    private sealed record Binding(ulong Id);
    private static readonly ConditionalWeakTable<Texture2D, Binding> Keys = new();
    private static readonly Dictionary<ulong, WeakReference<Texture2D>> Textures = new();

    /// <summary>Use the same stable, namespaced asset key on both peers. No file is opened.</summary>
    public static void RegisterTexture(string key, Texture2D texture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(texture);
        if (key.Length > 256 || texture == null || !texture) throw new ArgumentException("Invalid map draw texture");
        ulong id = SyncPerfTuning.ComputeFnv1a64(key) | Runtime;
        if (Keys.TryGetValue(texture, out var existing))
        {
            if (existing.Id == id) return;
            throw new InvalidOperationException("Texture already bound to another key");
        }
        if (Resolve(id) != null) throw new InvalidOperationException("Duplicate map draw texture key");
        Textures[id] = new(texture);
        Keys.Add(texture, new(id));
    }

    public static void UnregisterTexture(Texture2D texture)
    {
        if (!Keys.TryGetValue(texture, out var binding)) return;
        Keys.Remove(texture);
        if (Textures.TryGetValue(binding.Id, out var weak) && weak.TryGetTarget(out var bound) &&
            ReferenceEquals(texture, bound)) Textures.Remove(binding.Id);
    }

    internal static ulong Key(Texture2D texture) => Keys.TryGetValue(texture, out var binding) ? binding.Id : 0;
    internal static Texture2D? Resolve(ulong id) =>
        Textures.TryGetValue(id, out var weak) && weak.TryGetTarget(out var texture) &&
        texture != null && texture ? texture : null;
}
