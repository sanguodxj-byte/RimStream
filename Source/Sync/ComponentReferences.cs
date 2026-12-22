using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;

namespace RimCoop.Sync;

// A component can own deep-scribed objects without being ILoadReferenceable itself.
// Cache metadata only: refreshing the owner may replace the whole collection at once.
internal static class ComponentReferences
{
    private sealed record Source(FieldInfo Field, Type Element, bool Dictionary);
    private static readonly ConditionalWeakTable<Type, Source[]> Sources = new();

    private static Source[] Discover(Type owner)
    {
        var fields = new List<Source>();
        for (Type? t = owner; t != null && ThingScribeSerializer.IsNonCoreModType(t); t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance |
                                           BindingFlags.Public | BindingFlags.NonPublic))
            {
                var c = f.FieldType;
                if (!c.IsGenericType) continue;
                var def = c.GetGenericTypeDefinition();
                bool dictionary = def == typeof(Dictionary<,>);
                if (!dictionary && def != typeof(List<>) && def != typeof(HashSet<>)) continue;
                var element = c.GetGenericArguments()[dictionary ? 1 : 0];
                if (element.IsClass && ThingScribeSerializer.IsNonCoreModType(element) &&
                    typeof(ILoadReferenceable).IsAssignableFrom(element) &&
                    typeof(IExposable).IsAssignableFrom(element) && !typeof(Thing).IsAssignableFrom(element))
                    fields.Add(new Source(f, element, dictionary));
            }
        }
        return fields.ToArray();
    }

    internal static ILoadReferenceable? Resolve(Game game, Map? map, Type expected, string id)
    {
        if (typeof(Thing).IsAssignableFrom(expected) || !typeof(ILoadReferenceable).IsAssignableFrom(expected))
            return null;
        ILoadReferenceable? result = null;
        bool Scan(IList? components)
        {
            if (components == null) return true;
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] is not { } owner) continue;
                foreach (var source in Sources.GetValue(owner.GetType(), Discover))
                {
                    if (!expected.IsAssignableFrom(source.Element) && !source.Element.IsAssignableFrom(expected))
                        continue;
                    if (source.Field.GetValue(owner) is not IEnumerable items || items.GetType() != source.Field.FieldType)
                        continue;
                    if (source.Dictionary) items = ((IDictionary)items).Values;
                    foreach (var item in items)
                    {
                        if (item is not ILoadReferenceable obj || !expected.IsInstanceOfType(obj)) continue;
                        try { if (obj.GetUniqueLoadID() != id) continue; }
                        catch { continue; }
                        if (result != null && !ReferenceEquals(result, obj)) return false;
                        result = obj;
                    }
                }
            }
            return true;
        }

        if (!Scan(game.components) || !Scan(game.World?.components) || !Scan(map?.components)) return null;
        if (game.Maps != null)
            foreach (var other in game.Maps)
                if (other != map && !Scan(other?.components)) return null;
        return result;
    }
}
