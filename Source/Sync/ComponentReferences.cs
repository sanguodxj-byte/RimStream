using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Sync;

internal readonly record struct ComponentHolderAddress(bool World, int MapId, int RootId,
    string ComponentKey = "", string NestedPath = "")
{
    internal bool IsValid => RootId >= 0 && (World ? MapId == -1 : MapId >= 0) &&
        ComponentKey != null && NestedPath != null;
}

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

    internal static bool TryDescribeHolder(IThingHolder holder, out ComponentHolderAddress endpoint)
    {
        endpoint = default;
        if (holder == null || Current.Game == null) return false;
        try
        {
        var chain = new List<object>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (object? current = holder; current != null && chain.Count < 64; current = ParentOf(current))
        {
            if (!seen.Add(current)) return false;
            chain.Add(current);
        }
        if (chain.Count == 0 || chain.Count >= 64) return false;

        Map? rootMap = chain.OfType<Map>().LastOrDefault();
        WorldObject? rootWorld = chain.OfType<WorldObject>().LastOrDefault();
        if ((rootMap == null) == (rootWorld == null)) return false;
        Map? registeredMap = rootMap != null && Current.Game.Maps?.Contains(rootMap) == true ? rootMap : null;
        object root = rootMap as object ?? rootWorld!;
        int reverseRoot = rootWorld == null
            ? chain.FindIndex(x => ReferenceEquals(x, rootMap))
            : chain.FindIndex(x => ReferenceEquals(x, rootWorld));
        if (rootWorld == null)
        {
            if (!ReferenceEquals(Find.Maps?.Find(candidate => candidate != null && candidate.uniqueID == rootMap!.uniqueID && !candidate.Disposed), rootMap) ||
                ReferenceEquals(registeredMap, rootMap) == false) return false;
            for (int i = reverseRoot - 1; i >= 0; i--)
            {
                if (chain[i] is not Thing candidate) continue;
                if (candidate.Spawned && candidate.Map == rootMap && RootIsRegistered(candidate, out _))
                {
                    root = candidate;
                    reverseRoot = i;
                    break;
                }
                // IsRoot only recognizes an actually spawned and registered map Thing.
                return false;
            }
        }
        if (root is Thing { Spawned: false } || root is WorldObject { Destroyed: true }) return false;

        int rootId = root switch
        {
            Map map when !map.Disposed && map.uniqueID >= 0 => map.uniqueID,
            Thing thing when thing.thingIDNumber > 0 && thing.Map == rootMap => thing.thingIDNumber,
            WorldObject world when world.ID >= 0 => world.ID,
            _ => -1
        };
        if (rootId < 0 || !TryBuildPathFromParentChain(chain, reverseRoot, root, holder, out var segments)) return false;

        var mappedRoot = root as Map ?? rootMap;
        string componentKey = "";
        int component = segments.FindIndex(x => x.StartsWith("C:", StringComparison.Ordinal));
        if (component >= 0)
        {
            componentKey = segments[component][2..];
            segments.RemoveAt(component);
        }
        endpoint = new(rootMap == null, rootMap == null ? -1 : mappedRoot!.uniqueID, rootId, componentKey, string.Join('/', segments));
        // Self-check prevents returning a merely plausible path when child holders are ambiguous.
        return ReferenceEquals(ResolveHolder(Current.Game, endpoint), holder);
        }
        catch { return false; }
    }

    private static object? ParentOf(object holder)
    {
        if (holder is Map or WorldObject) return null;
        if (holder is Thing { Spawned: true } root && RootIsRegistered(root, out _)) return root.Map;
        if (holder is WorldObjectComp { parent: { } world }) return world;
        if (holder is ThingComp { parent: { } compParent }) return compParent;
        if (holder is MapComponent { map: { } map }) return map;
        return holder is IThingHolder owned ? owned.ParentHolder : null;
    }

    private static bool TryBuildPathFromParentChain(IReadOnlyList<object> chain, int rootIndex,
        object root, IThingHolder target, out List<string> segments)
    {
        segments = new List<string>();
        for (int i = rootIndex - 1; i >= 0; i--)
        {
            if (chain[i] is not IThingHolder holder ||
                !TryPathSegment(holder, out string segment))
                return false;
            segments.Add(segment);
        }
        return ReferenceEquals(chain[0], target);
    }

    private static bool HasComponentHolders(object holder) => holder is ThingWithComps or WorldObject or Map;

    private static void AddChildHolders(object owner, List<IThingHolder> children)
    {
        try
        {
            if (owner is IThingHolder holder) holder.GetChildHolders(children);
            switch (owner)
            {
                case ThingWithComps thing when thing.AllComps != null:
                    foreach (var comp in thing.AllComps) if (comp is IThingHolder child) children.Add(child);
                    break;
                case WorldObject world when world.AllComps != null:
                    foreach (var comp in world.AllComps) if (comp is IThingHolder child) children.Add(child);
                    break;
                case Map map when map.components != null:
                    foreach (var comp in map.components) if (comp is IThingHolder child) children.Add(child);
                    break;
            }
        }
        catch { children.Clear(); }
        var unique = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        int write = 0;
        for (int read = 0; read < children.Count; read++)
        {
            var child = children[read];
            if (child != null && unique.Add(child)) children[write++] = child;
        }
        if (write < children.Count) children.RemoveRange(write, children.Count - write);
    }

    private static bool TryPathSegment(IThingHolder holder, out string segment)
    {
        segment = "";
        try
        {
            switch (holder)
            {
                case ThingComp comp when comp.parent != null:
                    string key = ComponentIdentity.Key(comp);
                    if (!ReferenceEquals(ComponentIdentity.Resolve(comp.parent, key), comp)) return false;
                    segment = "C:" + key;
                    return true;
                case WorldObjectComp comp when comp.parent != null:
                    if (!ComponentIdentity.TryGetUniqueKey(comp.parent.AllComps, comp, out string worldKey)) return false;
                    segment = "C:" + worldKey;
                    return true;
                case MapComponent comp when comp.map != null:
                    if (!ComponentIdentity.TryGetUniqueKey(comp.map.components, comp, out string mapKey)) return false;
                    segment = "C:" + mapKey;
                    return true;
                case Thing thing when thing.thingIDNumber > 0:
                    segment = "T:" + thing.thingIDNumber;
                    return true;
                case ILoadReferenceable reference:
                    string id = reference.GetUniqueLoadID();
                    if (string.IsNullOrWhiteSpace(id) || id.EndsWith("_null", StringComparison.Ordinal)) return false;
                    string type = holder.GetType().FullName ?? holder.GetType().Name;
                    segment = "R:" + type + "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(id)));
                    return true;
                default: return false;
            }
        }
        catch { return false; }
    }

    internal static IThingHolder? ResolveHolder(Game game, in ComponentHolderAddress endpoint)
    {
        if (!endpoint.IsValid || game == null) return null;
        IThingHolder? result = null;
        var address = endpoint;
        bool Match(object? root)
        {
            if (root == null) return true;
            var resolved = ResolveFromRoot(root, address.ComponentKey ?? "", address.NestedPath ?? "");
            if (resolved == null) return true;
            if (result != null && !ReferenceEquals(result, resolved)) return false;
            result = resolved;
            return true;
        }

        if (endpoint.World)
        {
            var world = Find.World?.worldObjects?.AllWorldObjects?.Find(candidate => candidate != null && candidate.ID == address.RootId && !candidate.Destroyed);
            return Match(world) ? result : null;
        }
        var map = Find.Maps?.Find(candidate => candidate != null && candidate.uniqueID == address.MapId && !candidate.Disposed);
        if (map == null || map.Disposed) return null;
        if (map.uniqueID == endpoint.RootId && !Match(map)) return null;
        var roots = map.listerThings?.AllThings;
        if (roots != null)
        {
            bool matchedRoot = false;
            foreach (var thing in roots)
            {
                if (thing?.thingIDNumber != endpoint.RootId) continue;
                if (matchedRoot) return null;
                matchedRoot = true;
                if (!Match(thing)) return null;
            }
        }
        return result;
    }

    private static IThingHolder? ResolveFromRoot(object root, string componentKey, string nestedPath)
    {
        object current = root;
        if (!string.IsNullOrEmpty(componentKey))
        {
            object? component = root switch
            {
                ThingWithComps thing => ComponentIdentity.Resolve(thing, componentKey),
                WorldObject world => ComponentIdentity.Resolve(world.AllComps, componentKey),
                Map map => ComponentIdentity.Resolve(map.components, componentKey),
                _ => null
            };
            if (component is not IThingHolder holder) return null;
            current = holder;
        }
        if (current is not IThingHolder && !HasComponentHolders(current)) return null;
        if (string.IsNullOrEmpty(nestedPath)) return current as IThingHolder;
        string[] segments = nestedPath.Split('/');
        var children = new List<IThingHolder>();
        foreach (string segment in segments)
        {
            children.Clear();
            AddChildHolders(current, children);
            IThingHolder? next = null;
            foreach (var child in children)
            {
                if (!TryPathSegment(child, out string actual) || actual != segment) continue;
                if (next != null && !ReferenceEquals(next, child)) return null;
                next = child;
            }
            if (next == null) return null;
            current = next;
        }
        return current as IThingHolder;
    }

    internal static bool HasUniqueOwner(Thing thing)
    {
        if (thing == null || thing.Destroyed) return false;
        if (thing.Spawned)
        {
            var all = thing.Map?.listerThings?.AllThings;
            if (all == null) return false;
            int count = 0;
            foreach (var candidate in all)
                if (ReferenceEquals(candidate, thing) && ++count > 1) return false;
            return count == 1;
        }
        var parent = thing.ParentHolder;
        if (parent == null) return false;
        try
        {
            var direct = parent.GetDirectlyHeldThings();
            if (direct == null) return false;
            int count = 0;
            for (int i = 0; i < direct.Count; i++)
                if (ReferenceEquals(direct[i], thing) && ++count > 1) return false;
            return count == 1 && GetRoot(thing);
        }
        catch { return false; }
    }

    private static bool GetRoot(Thing thing)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (object? holder = thing.ParentHolder; holder != null; holder = ParentOf(holder))
        {
            if (!seen.Add(holder) || seen.Count > 64) return false;
            if (holder is Thing { Spawned: true } root && RootIsRegistered(root, out _)) return true;
            if (holder is Map map) return !map.Disposed && Find.Maps?.Find(candidate => candidate != null && candidate.uniqueID == map.uniqueID && !candidate.Disposed) == map;
            if (holder is WorldObject world)
                return !world.Destroyed && ReferenceEquals(Find.World?.worldObjects?.AllWorldObjects?.Find(candidate => candidate != null && candidate.ID == world.ID && !candidate.Destroyed), world);
        }
        return false;
    }

    private static bool RootIsRegistered(Thing root, out int mapId)
    {
        mapId = -1;
        var map = root.Map;
        if (map == null || map.Disposed || map.uniqueID < 0 || root.thingIDNumber <= 0 ||
            !ReferenceEquals(Find.Maps?.Find(candidate => candidate != null && candidate.uniqueID == map.uniqueID && !candidate.Disposed), map)) return false;
        var registered = map.listerThings.AllThings.Find(candidate => candidate?.thingIDNumber == root.thingIDNumber);
        mapId = map.uniqueID;
        return ReferenceEquals(registered, root);
    }

    internal static bool SameHost(ComponentHolderAddress endpoint, IThingHolder? expected, out IThingHolder? holder)
    {
        holder = ResolveHolder(Current.Game, endpoint);
        return holder != null && (expected == null || ReferenceEquals(expected, holder));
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
