using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Core;

/// <summary>
/// Centralized runtime entity lookup and selection capture helpers shared across
/// Sync, Commands, and Mirror subsystems.
/// </summary>
public static class EntityLookup
{
    public const int MaxSelectedCaptureIds = 64;

    internal static WorldObject? FindUniqueWorldObject(int id)
    {
        if (id < 0 || Find.World?.worldObjects?.AllWorldObjects is not { } objects) return null;
        WorldObject? match = null;
        foreach (var obj in objects)
        {
            if (obj == null || obj.ID != id) continue;
            if (match != null) return null;
            match = obj;
        }
        return match;
    }

    public static Map? FindMap(int mapId)
    {
        if (mapId < 0) return null;
        var maps = Current.Game?.Maps;
        if (maps == null) return null;
        for (int i = 0; i < maps.Count; i++)
        {
            if (maps[i].uniqueID == mapId)
                return maps[i];
        }
        return null;
    }

    // Index only dense batches, retaining no game references between pumps.
    // Slot validation tolerates swap-removal, transfers and same-ID replacement.
    [ThreadStatic] private static LookupBatch? batch;
    internal sealed class LookupBatch : IDisposable
    {
        private readonly Dictionary<int, int> slots = new();
        private List<Thing>? source;
        private int queries;
        internal int Depth;

        internal Thing? Lookup(List<Thing> all, int id)
        {
            if (!ReferenceEquals(source, all))
            {
                source = all;
                queries = 0;
                slots.Clear();
            }
            if (++queries == 6)
            {
                slots.EnsureCapacity(all.Count);
                for (int i = 0; i < all.Count; i++)
                    if (all[i] is { thingIDNumber: >= 0 } thing) slots.TryAdd(thing.thingIDNumber, i);
            }
            if (queries < 6 || !slots.TryGetValue(id, out int pos) || (uint)pos >= (uint)all.Count) return null;
            var candidate = all[pos];
            return candidate?.thingIDNumber == id ? candidate : null;
        }

        public void Dispose()
        {
            if (--Depth != 0) return;
            source = null;
            slots.Clear();
        }
    }

    internal static LookupBatch BeginBatch()
    {
        var current = batch ??= new();
        current.Depth++;
        return current;
    }

    public static Thing? FindThingOnMap(Map? map, int thingId)
    {
        if (map == null || thingId < 0) return null;

        var all = map.listerThings?.AllThings;
        if (all != null)
        {
            if (all.Count >= 512 && batch is { Depth: > 0 } scope &&
                scope.Lookup(all, thingId) is { } cached) return cached;
            for (int i = 0; i < all.Count; i++)
            {
                var candidate = all[i];
                if (candidate == null) continue;
                if (candidate.thingIDNumber == thingId)
                    return candidate;
                if (candidate is PawnFlyer flyer && flyer.FlyingPawn?.thingIDNumber == thingId)
                    return flyer.FlyingPawn;
            }
        }

        var platforms = map.listerBuildings?.AllBuildingsColonistOfClass<Building_HoldingPlatform>();
        if (platforms != null)
        {
            foreach (var plat in platforms)
            {
                if (plat?.HeldPawn?.thingIDNumber == thingId)
                    return plat.HeldPawn;
            }
        }

        return null;
    }

    public static void PopulateThingIndex(Map? map, Dictionary<int, Thing> index)
    {
        index.Clear();
        if (map == null) return;

        var all = map.listerThings?.AllThings;
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t == null) continue;
                if (t.thingIDNumber >= 0)
                    index[t.thingIDNumber] = t;
                if (t is PawnFlyer flyer && flyer.FlyingPawn is { thingIDNumber: >= 0 } flying && !index.ContainsKey(flying.thingIDNumber))
                    index[flying.thingIDNumber] = flying;
            }
        }

        var platforms = map.listerBuildings?.AllBuildingsColonistOfClass<Building_HoldingPlatform>();
        if (platforms != null)
        {
            foreach (var plat in platforms)
            {
                var held = plat?.HeldPawn;
                if (held != null && held.thingIDNumber >= 0 && !index.ContainsKey(held.thingIDNumber))
                    index[held.thingIDNumber] = held;
            }
        }
    }

    public static Pawn? FindPawnEverywhere(int preferredMapId, int pawnId)
    {
        if (pawnId < 0) return null;

        var preferredMap = FindMap(preferredMapId);
        if (preferredMap != null && FindPawnOnMap(preferredMap, pawnId) is { } onPreferred)
            return onPreferred;

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                if (maps[i].uniqueID == preferredMapId) continue;
                if (FindPawnOnMap(maps[i], pawnId) is { } onOther)
                    return onOther;
            }
        }

        var worldPawns = Current.Game?.World?.worldPawns?.AllPawnsAliveOrDead;
        if (worldPawns != null)
        {
            for (int i = 0; i < worldPawns.Count; i++)
            {
                var wp = worldPawns[i];
                if (wp != null && wp.thingIDNumber == pawnId)
                    return wp;
            }
        }

        var caravans = Current.Game?.World?.worldObjects?.Caravans;
        if (caravans != null)
        {
            for (int i = 0; i < caravans.Count; i++)
            {
                var cp = caravans[i]?.PawnsListForReading;
                if (cp == null) continue;
                for (int j = 0; j < cp.Count; j++)
                {
                    if (cp[j] != null && cp[j].thingIDNumber == pawnId)
                        return cp[j];
                }
            }
        }

        if (Current.Game?.Gravship is { } activeGravship &&
            FindPawnOnGravship(activeGravship, pawnId) is { } onActiveGravship)
        {
            return onActiveGravship;
        }

        var allWorldObjects = Current.Game?.World?.worldObjects?.AllWorldObjects;
        if (allWorldObjects != null)
        {
            List<Thing>? tmpTransporterThings = null;
            for (int i = 0; i < allWorldObjects.Count; i++)
            {
                var wo = allWorldObjects[i];
                if (wo is Gravship gs && !ReferenceEquals(gs, Current.Game?.Gravship))
                {
                    if (FindPawnOnGravship(gs, pawnId) is { } onWoGravship)
                        return onWoGravship;
                }
                else if (wo is TravellingTransporters tt)
                {
                    tmpTransporterThings ??= new List<Thing>(16);
                    tmpTransporterThings.Clear();
                    ThingOwnerUtility.GetAllThingsRecursively(tt, tmpTransporterThings);
                    for (int j = 0; j < tmpTransporterThings.Count; j++)
                    {
                        if (tmpTransporterThings[j] is Pawn tp && tp.thingIDNumber == pawnId)
                            return tp;
                    }
                }
            }
        }

        return null;
    }

    private static readonly System.Reflection.FieldInfo? GravshipPawnsDictField =
        typeof(Gravship).GetField("pawns", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static Pawn? FindPawnOnGravship(Gravship gs, int pawnId)
    {
        if (GravshipPawnsDictField?.GetValue(gs) == null)
            return null;
        foreach (var p in gs.Pawns)
        {
            if (p != null && p.thingIDNumber == pawnId)
                return p;
        }
        return null;
    }

    public static Thing? FindThingOrWorldPawn(int mapId, int thingId)
    {
        if (thingId < 0) return null;
        var map = FindMap(mapId);
        if (map != null)
        {
            var found = FindThingOnMap(map, thingId);
            if (found != null) return found;
        }
        return FindPawnEverywhere(mapId, thingId);
    }

    // Ordinary map lookups must never turn a stale spawned target into an inventory target.
    // A held reference has a separate scope, including the carrier and intermediate holders.
    internal static bool TryDescribeHeldThing(Thing item, out Map map, out int rootId, out string path)
    {
        if (item == null || item.Spawned || item.Destroyed || item.thingIDNumber < 0 || item.ParentHolder == null)
        {
            rootId = -1;
            map = null!;
            path = "";
            return false;
        }
        return TryDescribeHolderOrigin(item, item.ParentHolder, out map, out rootId, out path);
    }

    internal static bool TryDescribeHolderOrigin(Thing item, IThingHolder? directHolder, out Map map, out int rootId, out string path)
    {
        rootId = -1;
        map = null!;
        path = "";
        if (item == null || item.Destroyed || item.thingIDNumber < 0 || directHolder == null)
            return false;
        var signature = new System.Text.StringBuilder(item.def?.defName);
        IThingHolder? holder = directHolder;
        for (int depth = 0; holder != null && depth < 64; depth++, holder = holder.ParentHolder)
        {
            if (holder is Map rootMap) { map = rootMap; break; }
            signature.Append('/').Append(holder.GetType().FullName);
            if (holder is ThingComp component)
            {
                string key = Sync.ComponentIdentity.Key(component);
                if (component.parent == null || Sync.ComponentIdentity.Resolve(component.parent, key) != component)
                    return false;
                signature.Append(':').Append(key);
            }
            else if (holder is ILoadReferenceable reference)
            {
                try { signature.Append(':').Append(reference.GetUniqueLoadID()); }
                catch { return false; }
            }
            Thing? carrier = holder as Thing ?? (holder as ThingComp)?.parent;
            if (carrier == null) continue;
            signature.Append('#').Append(carrier.thingIDNumber);
            if (!carrier.Spawned) continue;
            rootId = carrier.thingIDNumber;
            map = carrier.Map;
            break;
        }
        if (map == null || map.uniqueID < 0) return false;
        path = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(signature.ToString())));
        return true;
    }

    internal static Thing? FindAnyHeldThingOnMap(Map? map, int itemId, string? expectedDefName = null)
    {
        if (map == null || itemId < 0) return null;
        var queue = new Queue<IThingHolder>();
        var seen = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        void Add(IThingHolder? holder)
        {
            if (holder != null && seen.Add(holder)) queue.Enqueue(holder);
        }
        void AddOwners(Thing thing)
        {
            Add(thing as IThingHolder);
            if (thing is ThingWithComps twc && twc.AllComps != null)
                foreach (var comp in twc.AllComps) Add(comp as IThingHolder);
        }

        var all = map.listerThings?.AllThings;
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null) AddOwners(all[i]);
            }
        }
        Add(map);

        Thing? found = null;
        var children = new List<IThingHolder>();
        while (queue.TryDequeue(out var holder))
        {
            if (seen.Count > 4096) return null;
            children.Clear();
            ThingOwner? contents = null;
            try
            {
                contents = holder.GetDirectlyHeldThings();
            }
            catch
            {
                // Isolate misbehaving third-party IThingHolder implementations.
            }

            if (contents != null)
            {
                for (int i = 0; i < contents.Count; i++)
                {
                    var t = contents[i];
                    if (t == null) continue;
                    if (t.thingIDNumber == itemId &&
                        (string.IsNullOrEmpty(expectedDefName) || string.Equals(t.def?.defName, expectedDefName, StringComparison.Ordinal)))
                    {
                        if (found != null && !ReferenceEquals(found, t)) return null;
                        found = t;
                    }
                    AddOwners(t);
                }
            }

            try
            {
                holder.GetChildHolders(children);
            }
            catch
            {
                continue;
            }
            foreach (var child in children) Add(child);
        }
        return found;
    }

    internal static Thing? FindHeldThing(int mapId, int itemId, int rootId, string path)
    {
        var map = FindMap(mapId);
        if (map == null || itemId < 0) return null;
        var queue = new Queue<IThingHolder>();
        var seen = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);
        void Add(IThingHolder? holder)
        {
            if (holder != null && seen.Add(holder)) queue.Enqueue(holder);
        }
        void AddOwners(Thing thing)
        {
            Add(thing as IThingHolder);
            if (thing is ThingWithComps twc && twc.AllComps != null)
                foreach (var comp in twc.AllComps) Add(comp as IThingHolder);
        }

        if (rootId < 0) Add(map);
        else if (FindThingOnMap(map, rootId) is { Spawned: true } carrier) AddOwners(carrier);
        else return null;
        Thing? found = null;
        var children = new List<IThingHolder>();
        while (queue.TryDequeue(out var holder))
        {
            if (seen.Count > 4096) return null;
            children.Clear();
            try
            {
                var contents = holder.GetDirectlyHeldThings();
                if (contents != null)
                {
                    for (int i = 0; i < contents.Count; i++)
                    {
                        var t = contents[i];
                        if (t == null) continue;
                        if (t.thingIDNumber == itemId)
                        {
                            if (found != null || !TryDescribeHeldThing(t, out var actualMap, out int root, out var actualPath) ||
                                actualMap != map || root != rootId || actualPath != path) return null;
                            found = t;
                        }
                        AddOwners(t);
                    }
                }
                holder.GetChildHolders(children);
            }
            catch { return null; }
            foreach (var child in children) Add(child);
        }
        return found;
    }

    public static int[] CaptureSelectedThingIds(bool spawnedOnly = true, int maxIds = MaxSelectedCaptureIds)
    {
        var selected = Find.Selector?.SelectedObjectsListForReading;
        if (selected == null || selected.Count == 0)
            return Array.Empty<int>();

        int cap = Math.Min(selected.Count, Math.Max(1, maxIds));
        var ids = new List<int>(cap);
        for (int i = 0; i < selected.Count && ids.Count < cap; i++)
        {
            if (selected[i] is Thing t && (!spawnedOnly || t.Spawned))
                ids.Add(t.thingIDNumber);
        }
        return ids.Count == 0 ? Array.Empty<int>() : ids.ToArray();
    }

    private static Pawn? FindPawnOnMap(Map map, int pawnId)
    {
        var pawns = map.mapPawns?.AllPawns;
        if (pawns != null)
        {
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p != null && p.thingIDNumber == pawnId)
                    return p;
            }
        }
        return FindThingOnMap(map, pawnId) as Pawn;
    }
}
