using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Sync;
using System.Xml;
using Verse;

internal static class ComponentReferenceChecks
{
    private sealed class Group : IExposable, ILoadReferenceable
    {
        public string GetUniqueLoadID() => "Group_42";
        public void ExposeData() { }
    }
    private sealed class Owner : GameComponent
    {
        public HashSet<Group> Groups = new();
        public Dictionary<int, Group> Index = new();
        public HashSet<Pawn> Members = new();
        public Dictionary<Pawn, int> Timers = new();
        public List<Pawn> Slots = new();
    }
    private sealed class Link : IExposable
    {
        public Group? Target;
        public void ExposeData() => Scribe_References.Look(ref Target, "target");
    }

    internal static void Run(Action<string, Action> run)
    {
        run("SnapshotPawnCollections_KeepDeepPawnsAndPairTimers", () =>
        {
            var xml = new XmlDocument();
            xml.LoadXml("""
                <savegame><game><components><li>
                  <Members><li>Thing_Human1</li><li>Thing_Human2</li><li>Thing_Alien3</li></Members>
                  <Timers><keys><li>Thing_Human2</li><li>Thing_Human1</li><li>Thing_Human4</li></keys>
                    <values><li>12</li><li>31</li><li>29</li></values></Timers>
                  <Slots><li>Thing_Human2</li></Slots>
                </li></components>
                <world><worldPawns><li><id>Human1</id></li></worldPawns></world>
                <maps><li><container><id>Alien3</id></container></li></maps></game></savegame>
                """);
            var node = xml.DocumentElement!["game"]!["components"]!["li"]!;
            var world = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var other = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var owner = new Owner();
            if (SnapshotPawnCollections.Prune(typeof(Owner), node, world) != 3 ||
                node["Members"]!.InnerText != "Thing_Human1Thing_Alien3" ||
                node["Timers"]!["keys"]!.InnerText != "Thing_Human1" ||
                node["Timers"]!["values"]!.InnerText != "31" ||
                node["Slots"]!.InnerText != "Thing_Human2" ||
                SnapshotPawnCollections.Prune(typeof(Owner), node) != 0)
                throw new Exception("Snapshot cleanup lost valid references or broke dictionary alignment");
            var refresh = new XmlDocument();
            refresh.LoadXml("<root><Members><li>Thing_Human2</li><li>Thing_Human4</li><li>Thing_New9</li></Members></root>");
            SnapshotPawnCollections.RegisterPawn(world, "Thing_Human4");
            if (SnapshotPawnCollections.PruneRefresh(other, owner, refresh.DocumentElement!) != 0 ||
                SnapshotPawnCollections.PruneRefresh(world, owner, refresh.DocumentElement!) != 1 ||
                refresh.DocumentElement!["Members"]!.InnerText != "Thing_Human4Thing_New9")
                throw new Exception("Reintroduced a stale key or discarded a new or newly registered pawn");
            node["Timers"]!["keys"]!.InnerXml = "<li>Thing_Human7</li><li>Thing_Human8</li>";
            if (SnapshotPawnCollections.Prune(typeof(Owner), node) != 0)
                throw new Exception("Unequal key/value lists must be left to Scribe");
            node["Members"]!.InnerXml = "<li>Thing_Human6</li>";
            xml.DocumentElement["game"]!.RemoveChild(xml.DocumentElement["game"]!["world"]!);
            if (SnapshotPawnCollections.Prune(typeof(Owner), node) != 0)
                throw new Exception("Partial XML was treated as a complete world");
        });
        run("ComponentRefs_DeepGroupRebindAcrossOwnerRefresh", () =>
        {
            var previous = Current.Game;
            try
            {
                var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
                var owner = new Owner();
                var group = new Group();
                owner.Groups.Add(group);
                game.components = new List<GameComponent> { owner };
                var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
                map.listerThings = new ListerThings(ListerThingsUse.Global);
                var thing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
                thing.def = new ThingDef { defName = "Collision", category = ThingCategory.Item, thingClass = typeof(Thing) };
                thing.thingIDNumber = 42;
                map.listerThings.AllThings.Add(thing);
                typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
                Current.Game = game;
                ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
                if (!ThingScribeSerializer.TrySerializeExposable(new Link { Target = group }, out string xml))
                    throw new Exception("Failed to serialize link");
                void Check(Group expected)
                {
                    var link = new Link();
                    if (!ThingScribeSerializer.TryRefreshExposableInPlace(link, xml, map) ||
                        !ReferenceEquals(link.Target, expected))
                        throw new Exception("Link did not resolve to the live group");
                }
                Check(group);
                var replacement = new Group();
                owner.Groups = new() { replacement };
                owner.Index[42] = replacement;
                Check(replacement);
                owner.Index[42] = group;
                if (ComponentReferences.Resolve(game, map, typeof(Group), "Group_42") != null)
                    throw new Exception("Ambiguous load ID was silently bound");
                owner.Index.Clear();
                owner.Groups.Clear();
                if (ComponentReferences.Resolve(game, map, typeof(Group), "Group_42") != null)
                    throw new Exception("Detached group was retained");
            }
            finally
            {
                Current.Game = previous;
                ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            }
        });
    }
}
