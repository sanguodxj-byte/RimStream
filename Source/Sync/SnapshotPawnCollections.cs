using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Sync;

// A component may keep pawns rejected by generation in its trait sets or timers.
// The complete document is available before Scribe reads these collections. Use
// the actual deep-saved IDs, including pawns inside world objects and containers.
internal static class SnapshotPawnCollections
{
    private static readonly ConditionalWeakTable<XmlDocument, HashSet<string>> Ids = new();
    private static readonly ConditionalWeakTable<Game, HashSet<string>> Absent = new();
    private static readonly Dictionary<Type, FieldInfo[]> PawnCollectionFieldsCache = new();

    private static HashSet<string> Index(XmlDocument doc)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (XmlElement id in doc.GetElementsByTagName("id"))
            if (id.FirstChild is XmlText text && !string.IsNullOrEmpty(text.Value))
                ids.Add("Thing_" + text.Value);
        return ids;
    }

    internal static int Prune(Type owner, XmlElement component, Game? world = null)
    {
        if (component.ParentNode?.Name != "components" ||
            component.OwnerDocument?.DocumentElement is not { Name: "savegame" } root ||
            root["game"] is not { } game || game["world"] == null || game["maps"] == null)
        {
            return 0;
        }

        XmlNode? scopeNode = component.ParentNode.ParentNode;
        bool validScope =
            (ReferenceEquals(scopeNode, game) && typeof(GameComponent).IsAssignableFrom(owner)) ||
            (ReferenceEquals(scopeNode, game["world"]) && typeof(WorldComponent).IsAssignableFrom(owner)) ||
            (scopeNode is XmlElement { Name: "li" } mapNode &&
             ReferenceEquals(mapNode.ParentNode, game["maps"]) &&
             typeof(MapComponent).IsAssignableFrom(owner));
        if (!validScope)
            return 0;

        HashSet<string>? index = null;
        return PruneRows(owner, component, id =>
        {
            index ??= Ids.GetValue(component.OwnerDocument, Index);
            if (index.Contains(id)) return false;
            if (world != null) Absent.GetValue(world, static _ => new(StringComparer.Ordinal)).Add(id);
            return true;
        });
    }

    // The first incremental refresh can contain the same stale host cache. Never
    // infer absence from a partial document or carry exclusions into another game.
    internal static int PruneRefresh(Game? world, object? owner, XmlElement root)
    {
        if (world == null || owner == null || !Absent.TryGetValue(world, out var absent) || absent.Count == 0) return 0;
        return PruneRows(owner.GetType(), root, absent.Contains);
    }

    /// <summary>
    /// Host-side outgoing XML filter for non-core GameComponent/WorldComponent/MapComponent
    /// <see cref="HashSet{Pawn}"/> and <see cref="Dictionary{Pawn, TPrimitive}"/> fields.
    /// Removes only references to genuinely orphaned Host pawns (not spawned on any map, not held
    /// in any container/caravan/corpse, and absent from <see cref="WorldPawns"/>), without mutating
    /// Host's live component state.
    /// </summary>
    internal static int PruneHostOrphanPawnRefs(object? component, ref string xml, WorldPawns? worldPawns = null)
    {
        if (component == null || string.IsNullOrEmpty(xml))
            return 0;

        var owner = component.GetType();
        var fields = GetPawnCollectionFields(owner);
        if (fields.Length == 0)
            return 0;

        worldPawns ??= Current.Game?.World?.worldPawns;
        if (worldPawns == null)
            return 0;

        HashSet<string>? orphanIds = null;
        for (int i = 0; i < fields.Length; i++)
        {
            object? value;
            try { value = fields[i].GetValue(component); }
            catch { continue; }
            if (value == null) continue;

            if (value is HashSet<Pawn> set)
            {
                foreach (var pawn in set)
                    CollectIfOrphan(pawn, worldPawns, ref orphanIds);
            }
            else if (value is IDictionary dict)
            {
                foreach (var key in dict.Keys)
                {
                    if (key is Pawn pawn)
                        CollectIfOrphan(pawn, worldPawns, ref orphanIds);
                }
            }
        }

        if (orphanIds == null || orphanIds.Count == 0)
            return 0;

        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            if (doc.DocumentElement == null)
                return 0;
            int removed = PruneRows(owner, doc.DocumentElement, orphanIds.Contains);
            if (removed > 0)
                xml = doc.DocumentElement.OuterXml;
            return removed;
        }
        catch
        {
            return 0;
        }
    }

    private static readonly FieldInfo? GravshipPawnsField =
        typeof(Gravship).GetField("pawns", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static bool IsPawnAboardGravship(Pawn? pawn, Gravship? gravship = null)
    {
        if (pawn == null) return false;
        var gs = gravship ?? Current.Game?.Gravship;
        if (gs == null || GravshipPawnsField?.GetValue(gs) == null)
            return false;
        return gs.ContainsPawn(pawn);
    }

    internal readonly struct OrphanPawnSnapshotWithholdScope : IDisposable
    {
        private readonly List<(HashSet<Pawn> Set, Pawn Pawn)>? _withheldSetItems;
        private readonly List<(IDictionary Dict, Pawn Key, object? Value)>? _withheldDictItems;

        internal OrphanPawnSnapshotWithholdScope(
            List<(HashSet<Pawn> Set, Pawn Pawn)>? withheldSetItems,
            List<(IDictionary Dict, Pawn Key, object? Value)>? withheldDictItems)
        {
            _withheldSetItems = withheldSetItems;
            _withheldDictItems = withheldDictItems;
        }

        public void Dispose()
        {
            if (_withheldSetItems != null)
            {
                for (int i = 0; i < _withheldSetItems.Count; i++)
                {
                    try { _withheldSetItems[i].Set.Add(_withheldSetItems[i].Pawn); } catch { }
                }
            }
            if (_withheldDictItems != null)
            {
                for (int i = 0; i < _withheldDictItems.Count; i++)
                {
                    try { _withheldDictItems[i].Dict[_withheldDictItems[i].Key] = _withheldDictItems[i].Value; } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Temporarily withholds genuinely orphaned Host pawns (rejected during character/world generation:
    /// not spawned, not held in any container/corpse/gravship, and absent from <see cref="WorldPawns"/>)
    /// from non-core GameComponent/WorldComponent/MapComponent <see cref="HashSet{Pawn}"/> and
    /// <see cref="Dictionary{Pawn, TPrimitive}"/> fields during <c>Scribe_Deep.Look(ref game, "game")</c>,
    /// restoring them deterministically on <see cref="OrphanPawnSnapshotWithholdScope.Dispose"/> so
    /// RimWorld's <c>DebugLoadIDsSavingErrorsChecker</c> never logs false "is referenced but is not deep-saved" warnings.
    /// </summary>
    internal static OrphanPawnSnapshotWithholdScope TemporarilyWithholdOrphanPawnRefsForHostSnapshot(Game? game, WorldPawns? worldPawns = null)
    {
        worldPawns ??= game?.World?.worldPawns;
        if (game == null || worldPawns == null)
            return default;

        List<(HashSet<Pawn> Set, Pawn Pawn)>? withheldSet = null;
        List<(IDictionary Dict, Pawn Key, object? Value)>? withheldDict = null;

        void ScanComponent(object? comp)
        {
            if (comp == null)
                return;
            var asm = comp.GetType().Assembly;
            if (asm == typeof(Thing).Assembly || asm == typeof(object).Assembly)
                return;
            var fields = GetPawnCollectionFields(comp.GetType());
            for (int i = 0; i < fields.Length; i++)
            {
                object? val;
                try { val = fields[i].GetValue(comp); }
                catch { continue; }
                if (val is HashSet<Pawn> set && set.Count > 0)
                {
                    List<Pawn>? toRemove = null;
                    foreach (var p in set)
                    {
                        if (IsOrphanPawn(p, worldPawns))
                        {
                            toRemove ??= new List<Pawn>(2);
                            toRemove.Add(p);
                        }
                    }
                    if (toRemove != null)
                    {
                        for (int k = 0; k < toRemove.Count; k++)
                        {
                            if (set.Remove(toRemove[k]))
                            {
                                withheldSet ??= new List<(HashSet<Pawn>, Pawn)>(4);
                                withheldSet.Add((set, toRemove[k]));
                            }
                        }
                    }
                }
                else if (val is IDictionary dict && dict.Count > 0)
                {
                    List<Pawn>? toRemove = null;
                    foreach (var key in dict.Keys)
                    {
                        if (key is Pawn p && IsOrphanPawn(p, worldPawns))
                        {
                            toRemove ??= new List<Pawn>(2);
                            toRemove.Add(p);
                        }
                    }
                    if (toRemove != null)
                    {
                        for (int k = 0; k < toRemove.Count; k++)
                        {
                            var p = toRemove[k];
                            object? existingVal = dict[p];
                            dict.Remove(p);
                            withheldDict ??= new List<(IDictionary, Pawn, object?)>(4);
                            withheldDict.Add((dict, p, existingVal));
                        }
                    }
                }
            }
        }

        if (game.components != null)
        {
            for (int i = 0; i < game.components.Count; i++)
                ScanComponent(game.components[i]);
        }
        if (game.World?.components != null)
        {
            for (int i = 0; i < game.World.components.Count; i++)
                ScanComponent(game.World.components[i]);
        }
        if (game.Maps != null)
        {
            for (int m = 0; m < game.Maps.Count; m++)
            {
                var comps = game.Maps[m]?.components;
                if (comps == null) continue;
                for (int i = 0; i < comps.Count; i++)
                    ScanComponent(comps[i]);
            }
        }

        return new OrphanPawnSnapshotWithholdScope(withheldSet, withheldDict);
    }

    private static bool IsOrphanPawn(Pawn? pawn, WorldPawns worldPawns)
    {
        if (pawn == null || pawn.Spawned || pawn.ParentHolder != null || pawn.Corpse != null)
            return false;
        return !worldPawns.Contains(pawn) && !IsPawnAboardGravship(pawn);
    }

    private static void CollectIfOrphan(Pawn? pawn, WorldPawns worldPawns, ref HashSet<string>? orphanIds)
    {
        if (pawn == null || !IsOrphanPawn(pawn, worldPawns))
            return;
        try
        {
            string id = pawn.GetUniqueLoadID();
            if (!string.IsNullOrEmpty(id))
            {
                orphanIds ??= new HashSet<string>(StringComparer.Ordinal);
                orphanIds.Add(id);
            }
        }
        catch
        {
        }
    }

    internal static void RegisterPawn(Game? game, string id)
    {
        if (game != null && Absent.TryGetValue(game, out var absent)) absent.Remove(id);
    }

    private static FieldInfo[] GetPawnCollectionFields(Type owner)
    {
        lock (PawnCollectionFieldsCache)
        {
            if (PawnCollectionFieldsCache.TryGetValue(owner, out var cached))
                return cached;
        }

        List<FieldInfo>? list = null;
        for (Type? cur = owner;
             cur != null &&
             cur != typeof(GameComponent) &&
             cur != typeof(WorldComponent) &&
             cur != typeof(MapComponent) &&
             cur != typeof(object);
             cur = cur.BaseType)
        {
            foreach (var field in cur.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var type = field.FieldType;
                bool isSet = type == typeof(HashSet<Pawn>);
                bool isPrimDict = !isSet && type.IsGenericType &&
                                  type.GetGenericTypeDefinition() == typeof(Dictionary<,>) &&
                                  type.GenericTypeArguments[0] == typeof(Pawn) &&
                                  type.GenericTypeArguments[1].IsPrimitive;
                if (!isSet && !isPrimDict)
                    continue;
                list ??= new List<FieldInfo>(2);
                list.Add(field);
            }
        }

        var result = list != null ? list.ToArray() : Array.Empty<FieldInfo>();
        lock (PawnCollectionFieldsCache)
        {
            PawnCollectionFieldsCache[owner] = result;
        }
        return result;
    }

    private static XmlElement? FindPawnCollectionElement(XmlElement component, string rawFieldName)
    {
        if (component[rawFieldName] is { } direct)
            return direct;

        string candidate = rawFieldName;
        if (candidate.Length > 2 && candidate[0] == '<')
        {
            int close = candidate.IndexOf('>');
            if (close > 1)
                candidate = candidate.Substring(1, close - 1);
        }
        else if (candidate.Length > 1 && candidate[0] == '_')
        {
            candidate = candidate.Substring(1);
        }

        if (!ReferenceEquals(candidate, rawFieldName) && candidate.Length > 0)
        {
            if (component[candidate] is { } stripped)
                return stripped;
            if (char.IsUpper(candidate[0]))
            {
                string camel = char.ToLowerInvariant(candidate[0]) + candidate.Substring(1);
                if (component[camel] is { } camelEl)
                    return camelEl;
            }
        }
        return null;
    }

    private static int PruneRows(Type owner, XmlElement component, Func<string, bool> missing)
    {
        int removed = 0;
        var fields = GetPawnCollectionFields(owner);
        var visitedNodes = fields.Length > 1 ? new HashSet<XmlElement>(ReferenceEqualityComparer.Instance) : null;
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var type = field.FieldType;
            bool set = type == typeof(HashSet<Pawn>);
            if (FindPawnCollectionElement(component, field.Name) is not { } node) continue;
            if (visitedNodes != null && !visitedNodes.Add(node)) continue;
            var keys = set ? node : node["keys"];
            var values = set ? null : node["values"];
            if (keys == null || !keys.HasChildNodes ||
                (!set && (values == null || keys.ChildNodes.Count != values.ChildNodes.Count))) continue;

            // Only scalar references. Never trim positional lists, deep data or half a pair.
            var key = keys.FirstChild;
            var value = values?.FirstChild;
            while (key != null)
            {
                var nextKey = key.NextSibling;
                var nextValue = value?.NextSibling;
                if (key is XmlElement { Name: "li", HasAttributes: false, FirstChild: XmlText text } &&
                    text.NextSibling == null && text.Value is { } id &&
                    id.StartsWith("Thing_", StringComparison.Ordinal) && char.IsAsciiDigit(id[^1]) &&
                    (set || value is XmlElement { Name: "li", FirstChild: XmlText }) &&
                    missing(id))
                {
                    keys.RemoveChild(key);
                    if (value != null) values!.RemoveChild(value);
                    removed++;
                }
                key = nextKey;
                value = nextValue;
            }
        }
        return removed;
    }
}
