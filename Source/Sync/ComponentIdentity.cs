using RimWorld.Planet;
using Verse;

namespace RimCoop.Sync;

/// <summary>
/// A component type only identifies a slot when unique on the parent. For repeated
/// types accept an explicit stable load ID, never the order of a mod's comp list.
/// </summary>
internal static class ComponentIdentity
{
    public static string Key(object comp)
    {
        string type = comp.GetType().FullName ?? comp.GetType().Name;
        if (comp is ILoadReferenceable reference)
        {
            try
            {
                var id = reference.GetUniqueLoadID();
                if (!string.IsNullOrWhiteSpace(id) && !id.EndsWith("_null", StringComparison.Ordinal))
                    return type + "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(id)));
            }
            catch { /* Some mods do not expose an ID until initialization. */ }
        }
        return type;
    }

    public static ThingComp? Resolve(ThingWithComps parent, string key, int? requiredSlot = null)
    {
        return Resolve(parent.AllComps, key, requiredSlot);
    }

    internal static bool TryGetUniqueKey<T>(List<T> components, T component, out string key) where T : class
    {
        key = Key(component);
        return ReferenceEquals(Resolve(components, key), component);
    }

    // Periodic updates and dialog edits must address the same instance. A missing
    // stable ID cannot be replaced by a type-only match, even after a list shrinks.
    internal static IExposable? ResolveModComponent(int scope, Map? map, string key)
    {
        IExposable? component = scope switch
        {
            0 => Resolve(Current.Game?.components, key),
            1 => Resolve(Current.Game?.World?.components, key),
            2 => Resolve(map?.components, key),
            _ => null
        };
        if (component == null || !ThingScribeSerializer.IsSyncableComponentType(component.GetType()) ||
            component is MapComponent mc && mc.map != map ||
            component is WorldComponent wc && wc.world != Current.Game?.World ||
            Key(component) != key) return null;
        return component;
    }

    internal static T? Resolve<T>(List<T>? list, string key, int? requiredSlot = null) where T : class
    {
        if (list == null || string.IsNullOrEmpty(key)) return null;
        int delimiter = key.IndexOf('|');
        string type = delimiter < 0 ? key : key[..delimiter];
        T? match = null;
        for (int i = 0; i < list.Count; i++)
        {
            var comp = list[i];
            if (comp == null || comp.GetType().FullName != type) continue;
            if (delimiter >= 0 && Key(comp) != key) continue;
            if (match != null || (delimiter < 0 && requiredSlot.HasValue && requiredSlot.Value != i)) return null;
            match = comp;
        }
        return match;
    }
}
