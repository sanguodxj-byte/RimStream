using System.Reflection;
using System.Runtime.CompilerServices;
using RimStream.Commands;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static class CompatibilityChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }

    internal static void Run(Action<string, Action> run)
    {
        run("Compat_ComponentInstanceAndLayout", () => WithMap(ComponentInstances));
        run("Compat_HediffIdentityAndCreation", () => WithMap(HediffIdentity));
        run("Compat_IndependentNestedEdits", () => WithMap(NestedEdits));
        run("Compat_HeldItemTransfer", () => WithMap(HeldItem));
        run("Compat_CommandAndMenuAmbiguity", Menu);
        run("Compat_MapMenuClientOnlyOptions", MapMenuClientOnlyOptions);
        run("Compat_TranslatedIntentsAndReplay", TranslatedIntents);
        run("Compat_ConcurrentCollectionsAndCorrections", Conflicts);
        run("Compat_ZoneEditWire", () => WithMap(ZoneEdit));
    }

    private static void WithMap(Action<Map> test)
    {
        var previous = Current.Game;
        try
        {
            var map = Bare<Map>();
            map.uniqueID = 8;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var game = Bare<Game>();
            typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            test(map);
        }
        finally
        {
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = previous;
        }
    }

    private static RelayArgValue? Wire(object target)
    {
        int mapId = -1;
        if (!UniversalActionRelay.TryEncodeValue(target, out var arg, ref mapId)) return null;
        var bytes = UniversalRelayCodec.EncodeEnvelope(new RelayCallEnvelope("Test::Apply()", RelayMode.HostOnly, arg, []));
        Check(UniversalRelayCodec.TryDecodeEnvelope(bytes, out var msg), "relay decode");
        return msg.Target;
    }

    private static object? Read<T>(RelayArgValue? arg) =>
        arg is { } v && UniversalActionRelay.TryDecodeValue(v, typeof(T), 8, out var obj) ? obj : null;

    private static bool Apply(ColonyStateActionPayload action)
    {
        byte[] bytes = ColonyStateProtocol.EncodeColonyStateAction(action);
        Check(ColonyStateProtocol.TryDecodeColonyStateAction(bytes, out var msg), "colony decode");
        return GenericITabCompSync.TryApplyAction(msg, true);
    }

    private static List<ThingComp> Install(Map map, ProbeComp comp)
    {
        var building = Bare<Building>();
        building.def = new ThingDef { defName = "TestBuilding", category = ThingCategory.Building, thingClass = typeof(Building) };
        building.thingIDNumber = 104;
        map.listerThings.AllThings.Add(building);
        comp.parent = building;
        var comps = new List<ThingComp> { comp };
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(building, comps);
        return comps;
    }

    private static string Save(ProbeComp comp)
    {
        Check(ThingScribeSerializer.TrySerializeThingComp(comp, out var xml), "serialize component");
        return xml;
    }

    private static ColonyStateActionPayload EditWidth(ProbeComp comp)
    {
        var baseline = Save(comp);
        comp.settings.width = 2;
        Check(ThingScribeSerializer.TryBuildExposableTopLevelDiff(baseline, Save(comp), out var diff), "capture change");
        comp.settings.width = 1;
        return new(1, 8, 1, ColonyStateActionKind.ThingCompScribe, 104, 0, "ProbeComp",
            GenericITabCompSync.EncodeThingCompXmlPayload(typeof(ProbeComp).FullName!, diff));
    }

    private static void ComponentInstances(Map map)
    {
        var b = new ProbeComp();
        var comps = Install(map, b);
        var before = Wire(b);
        var edit = EditWidth(b);
        Check(Read<ProbeComp>(before) == b, "unique component must resolve");
        var a = new ProbeComp { parent = b.parent };
        comps.Insert(0, a);
        Check(Read<ProbeComp>(before) == null, "ambiguous legacy target must reject");
        Check(Read<ProbeComp>(Wire(b)) != a, "a second instance must not resolve to the first");
        Check(!Apply(edit) && a.settings.width == 1 && b.settings.width == 1, "stale slot mutated sibling");
        comps.Clear();
        var first = new IdentifiedComp("alpha") { parent = b.parent };
        var second = new IdentifiedComp("beta") { parent = b.parent };
        comps.Add(first); comps.Add(second);
        var stable = Wire(second);
        comps.Reverse();
        Check(Read<ThingComp>(stable) == second, "stable load ID did not survive reorder");
        comps.Add(new IdentifiedComp("beta") { parent = b.parent });
        Check(Read<ThingComp>(stable) == null, "duplicate load IDs must reject");
    }

    private static void NestedEdits(Map map)
    {
        var comp = new ProbeComp();
        Install(map, comp);
        var edit = EditWidth(comp);
        comp.settings.height = 3;
        comp.external = 7;
        Check(Apply(edit) && comp.settings.width == 2 && comp.settings.height == 3 && comp.external == 7,
            "unrelated nested or top-level edit lost");
        const string oldXml = "<r><s><a>1</a><b>2</b></s></r>";
        const string newXml = "<r><s><b>2</b><c>4</c></s></r>";
        Check(ThingScribeSerializer.TryBuildExposableTopLevelDiff(oldXml, newXml, out var diff), "nested add/remove");
        Check(ThingScribeSerializer.TryMergeExposableTopLevelDiff(oldXml.Replace(">2<", ">5<"), diff, out var merged)
            && merged.Contains("<b>5</b>") && merged.Contains("<c>4</c>") && !merged.Contains("<a>"), "defaulted nested fields");
    }

    private static void HediffIdentity(Map map)
    {
        var pawn = Bare<Pawn>();
        pawn.thingIDNumber = 306;
        pawn.def = new ThingDef { defName = "ProbePawn", category = ThingCategory.Pawn, thingClass = typeof(Pawn),
            race = new RaceProperties { body = new BodyDef { corePart = new BodyPartRecord { def = new BodyPartDef { defName = "Root" } } } } };
        // Only initialize the health graph used by serialization, as in the FULL creation fixture.
        pawn.health = Bare<Pawn_HealthTracker>();
        typeof(Pawn_HealthTracker).GetField("pawn", All)!.SetValue(pawn.health, pawn);
        pawn.health.capacities = new PawnCapacitiesHandler(pawn);
        pawn.health.summaryHealth = new SummaryHealthHandler(pawn);
        pawn.health.hediffSet = new HediffSet(pawn);
        map.listerThings.AllThings.Add(pawn);
        var def = new HediffDef { defName = "RimStream_ProbeDistinctHediffs", hediffClass = typeof(ProbeHediff) };
        DefDatabase<HediffDef>.Add(def);
        if (DefDatabase<PawnCapacityDef>.DefCount == 0) DefDatabase<PawnCapacityDef>.Add(new PawnCapacityDef { defName = "ProbeCapacity" });
        var a = new ProbeHediff { def = def, pawn = pawn, loadID = 701, marker = 11 };
        var b = new ProbeHediff { def = def, pawn = pawn, loadID = 702, marker = 22 };
        var list = pawn.health.hediffSet.hediffs;
        list.Add(a); list.Add(b);
        var arg = Wire(b);
        Check(Read<Hediff>(arg) == b, "exact hediff identity");
        list.Remove(b);
        Check(Read<Hediff>(arg) == null, "missing ID redirected to sibling");
        Check(ThingScribeSerializer.TrySerializeExposable(b, out string xml), "capture new hediff");
        var msg = new ColonyStateActionPayload(1, 8, 2, ColonyStateActionKind.PawnHediffScribe, 306, 702,
            def.defName, GenericITabCompSync.EncodeThingCompXmlPayload(typeof(ProbeHediff).FullName!, "FULL:" + xml));
        Check(Apply(msg) && list.Count == 2 && a.loadID == 701 && a.marker == 11 &&
            list[1] is ProbeHediff { loadID: 702, marker: 22 }, "FULL changed another instance");
        Apply(msg);
        Check(list.Count == 2 && a.marker == 11, "duplicate addition");
        var stale = msg with { IntParam = 409, XmlPayload = GenericITabCompSync.EncodeThingCompXmlPayload(
            typeof(ProbeHediff).FullName!, "<RimStreamExposable><marker>50</marker></RimStreamExposable>") };
        Check(!Apply(stale) && a.marker == 11, "orphan edit targeted a sibling");
        Check(!Apply(msg with { IntParam = 701, XmlPayload = GenericITabCompSync.EncodeThingCompXmlPayload(
            typeof(ProbeHediff).FullName!, "<RimStreamExposable><loadID>404</loadID></RimStreamExposable>") })
            && a.loadID == 701, "a diff moved an instance ID");
        Current.Game.uniqueIDsManager = new UniqueIDsManager();
        typeof(UniqueIDsManager).GetField("nextHediffID", All)!.SetValue(Current.Game.uniqueIDsManager, 8401);
        b.loadID = 703;
        Check(ThingScribeSerializer.TrySerializeExposable(b, out string another), "extra hediff");
        Check(Apply(msg with { IntParam = 703, XmlPayload = GenericITabCompSync.EncodeThingCompXmlPayload(
            typeof(ProbeHediff).FullName!, "FULL:" + another) }) && list.Count == 3 && list[2].loadID == 8401,
            "host must allocate the authoritative ID");
    }

    private static void HeldItem(Map map)
    {
        var owner = Bare<Pawn>();
        owner.thingIDNumber = 803;
        owner.def = new ThingDef { defName = "TestCarrier", category = ThingCategory.Pawn, thingClass = typeof(Pawn) };
        owner.inventory = new Pawn_InventoryTracker(owner);
        map.listerThings.AllThings.Add(owner);
        var item = new Thing { def = new ThingDef { defName = "BagItem", category = ThingCategory.Item }, thingIDNumber = 611 };
        var bag = owner.inventory.innerContainer;
        bag.InnerListForReading.Add(item);
        item.holdingOwner = bag;
        var arg = Wire(item);
        Check(Read<Thing>(arg) == item, $"inventory item did not resolve {arg?.Kind}, map={item.MapHeld?.uniqueID}, carrier={item.SpawnedParentOrMe?.thingIDNumber}");
        Check(Read<LocalTargetInfo>(Wire(new LocalTargetInfo(item))) is LocalTargetInfo l && l.Thing == item,
            "held LocalTargetInfo");
        Check(Read<GlobalTargetInfo>(Wire(new GlobalTargetInfo(item))) is GlobalTargetInfo g && g.Thing == item,
            "held GlobalTargetInfo");
        var other = Bare<Pawn>();
        other.def = owner.def;
        other.thingIDNumber = 804;
        other.inventory = new Pawn_InventoryTracker(other);
        map.listerThings.AllThings.Add(other);
        bag.InnerListForReading.Clear();
        bag = other.inventory.innerContainer;
        bag.InnerListForReading.Add(item);
        item.holdingOwner = bag;
        Check(Read<Thing>(arg) == null && Read<Thing>(Wire(item)) == item, "carrier change did not invalidate old target");
        bag.InnerListForReading.Clear();
        item.holdingOwner = null;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(item, (sbyte)0);
        map.listerThings.AllThings.Add(item);
        Check(Read<Thing>(arg) == null, "old holder reference followed a dropped item");
        Check(Read<Thing>(Wire(item)) == item, "new ground reference failed");
    }

    private static void Menu()
    {
        var host = new Command_Action { defaultLabel = "Produce (Steel)", Order = 1 };
        Check(NativeUniversalExecutors.MatchCommand([host], host.GetType().FullName!, "Produce (Wood)", 1) == null,
            "different material selected");
        int fired = 0;
        FloatMenuOption Option(int id)
        {
            var opt = Bare<FloatMenuOption>();
            typeof(FloatMenuOption).GetField("labelInt", All)!.SetValue(opt, "Configure");
            opt.action = () => fired = id;
            return opt;
        }
        var menu = Bare<ProbeMenu>();
        menu.options = [Option(2), Option(1)];
        var p = new GizmoInvokePayload(123, 8, 1, [104], typeof(ProbeMenu).FullName!, "Menu", 1, false, -1, -1, -1, true, 1, "Configure");
        typeof(NativeUniversalExecutors).GetMethod("ExecuteRightClickGizmoOption", All)!.Invoke(null, [new List<Command>{menu},p]);
        Check(fired == 0, "ambiguous legacy option must not execute");
        var key = IntentIdentity.OptionKey(menu.options[0]);
        Check(key != 0 && key != IntentIdentity.OptionKey(menu.options[1]), "distinct option keys");
        var bytes = UniversalIntentProtocol.EncodeGizmo(p with { OptionKey = key });
        Check(UniversalIntentProtocol.TryDecodeGizmo(bytes, out var decoded), "keyed menu wire");
        typeof(NativeUniversalExecutors).GetMethod("ExecuteRightClickGizmoOption", All)!.Invoke(null, [new List<Command>{menu},decoded]);
        Check(fired == 2, "reordered option fired wrong callback");
        Check(!UniversalIntentProtocol.TryDecodeGizmo(bytes.AsSpan(0, bytes.Length - 1), out _), "truncated key");
    }

    private static void MapMenuClientOnlyOptions()
    {
        static FloatMenuOption Option(string label, Action action)
        {
            var option = Bare<FloatMenuOption>();
            typeof(FloatMenuOption).GetField("labelInt", All)!.SetValue(option, label);
            option.action = action;
            return option;
        }
        static void Rescue() { }
        static void PlanRoute() { }
        static void Chat() { }
        var host = new[] { Option("Rescue", Rescue), Option("Chat", Chat) };
        var client = new[] { Option("Rescue", Rescue), Option("Plan route", PlanRoute), Option("Chat", Chat) };
        FloatMenuOption? Resolve(int index)
        {
            var selected = client[index];
            var intent = new FloatMenuInvokePayload(1, 8, 1, 3, 4, [306], selected.Label, index,
                IntentIdentity.OptionKey(selected), IntentIdentity.Language);
            Check(UniversalIntentProtocol.TryDecodeFloatMenu(UniversalIntentProtocol.EncodeFloatMenu(intent),
                out var wire), "map menu round trip");
            return IntentIdentity.MatchOption(host, wire.OptionLabel, wire.OptionKey, wire.LanguageKey);
        }
        Check(Resolve(0) == host[0], "common rescue action must still resolve");
        Check(Resolve(1) == null, "a client-only route must not invoke the host action at that index");
        Check(Resolve(2) == host[1], "an inserted option must not displace a shared action");
    }

    private static void TranslatedIntents()
    {
        var oldLanguage = LanguageDatabase.activeLanguage;
        try
        {
            LanguageDatabase.activeLanguage = Bare<LoadedLanguage>();
            LanguageDatabase.activeLanguage.folderName = "ChineseSimplified";
            long en = IntentIdentity.LanguageKey("English");
            static void Cancel() { }
            static void Another() { }
            var selected = new Command_Action { defaultLabel = "取消", Order = 7, action = Cancel };
            var other = new Command_Action { defaultLabel = "继续", Order = 7, action = Another };
            var source = new Command_Action { defaultLabel = "Cancel", Order = 7, action = Cancel };
            var p = new GizmoInvokePayload(1, 8, 1, [104], source.GetType().FullName!, source.Label, 7, false, 0, 0, -1,
                CommandKey: IntentIdentity.CommandKey(source), LanguageKey: en);
            Check(UniversalIntentProtocol.TryDecodeGizmo(UniversalIntentProtocol.EncodeGizmo(p), out var wire) &&
                NativeUniversalExecutors.MatchIdentifiedCommand([other, selected], wire) == selected, "translated key failed");
            Check(NativeUniversalExecutors.MatchIdentifiedCommand([other], wire) == null, "unrelated callback accepted");
            Check(NativeUniversalExecutors.MatchIdentifiedCommand([selected, selected], wire) == null, "ambiguous key");
            var opt = Bare<FloatMenuOption>();
            typeof(FloatMenuOption).GetField("labelInt", All)!.SetValue(opt, "取消");
            opt.action = Cancel;
            var menu = new FloatMenuInvokePayload(1, 8, 1, 3, 4, [306], "Cancel", 0, IntentIdentity.OptionKey(opt), en);
            Check(UniversalIntentProtocol.TryDecodeFloatMenu(UniversalIntentProtocol.EncodeFloatMenu(menu), out var menuWire) &&
                IntentIdentity.MatchOption([opt], menuWire.OptionLabel, menuWire.OptionKey, menuWire.LanguageKey) == opt, "translated float menu");
            var replay = new RemoteLocalFloatMenuReplay(1, 8, 3, 4, [306], "Cancel", 0, menu.OptionKey, en);
            Check(RemotePromptProtocol.TryDecodeLocalFloatMenuReplay(RemotePromptProtocol.EncodeLocalFloatMenuReplay(replay), out var r)
                && r?.OptionKey == replay.OptionKey && r.LanguageKey == en, "menu replay lost keys");
            var gizmo = new RemoteLocalGizmoReplay(1, 8, [104], p.GizmoTypeName, p.GizmoLabel, 7, true, 0, "Cancel",
                p.CommandKey, menu.OptionKey, en);
            Check(RemotePromptProtocol.TryDecodeLocalGizmoReplay(RemotePromptProtocol.EncodeLocalGizmoReplay(gizmo), out var restored)
                && restored?.CommandKey == p.CommandKey && restored.OptionKey == menu.OptionKey && restored.LanguageKey == en,
                "gizmo replay lost keys");
        }
        finally { LanguageDatabase.activeLanguage = oldLanguage; }
    }

    private static void Conflicts()
    {
        const string initial = "<r><s Class='Config'><x>1</x><y>2</y></s><list><li>A</li></list></r>";
        string edited = initial.Replace(">1<", ">3<").Replace(">A<", ">B<");
        Check(ThingScribeSerializer.TryBuildExposableTopLevelDiff(initial, edited, out var delta), "typed delta");
        Check(ThingScribeSerializer.TryMergeExposableTopLevelDiff(initial.Replace(">2<", ">9<"), delta, out var result) &&
            result.Contains("<x>3</x>") && result.Contains("<y>9</y>") && !result.Contains("rimstream_"), "typed sibling lost");
        Check(!ThingScribeSerializer.TryMergeExposableTopLevelDiff(initial.Replace(">1<", ">8<"), delta, out _), "stale leaf");
        Check(!ThingScribeSerializer.TryMergeExposableTopLevelDiff(initial.Replace(">A<", ">C<"), delta, out var rejected)
            && rejected.Length == 0, "conflicting list partially applied");
        var act = new ColonyStateActionPayload(1, 8, 1, ColonyStateActionKind.ThingCompScribe, 104, 0, "ProbeComp", "");
        Check(!GenericITabCompSync.TryMergeEdit(act, true, 0, "test", edited, "CORRECTION:" + initial, out _),
            "a client forged a correction");
        Check(GenericITabCompSync.TryMergeEdit(act, false, 0, "test", edited, "CORRECTION:" + initial, out var correction) &&
            correction == initial, "authoritative correction failed");
    }

    private static void ZoneEdit(Map map)
    {
        var manager = Bare<ZoneManager>();
        map.zoneManager = manager;
        typeof(ZoneManager).GetField("map", All)!.SetValue(manager, map);
        var zone = new ProbeZone { ID = 23, zoneManager = manager };
        typeof(ZoneManager).GetField("allZones", All)!.SetValue(manager, new List<Zone> { zone });
        Check(ThingScribeSerializer.TrySerializeExposable(zone, out var before), "zone baseline");
        zone.limit = 17;
        Check(ThingScribeSerializer.TrySerializeExposable(zone, out var after), "zone edit");
        zone.limit = 5;
        Check(ThingScribeSerializer.TryBuildExposableTopLevelDiff(before, after, out var diff), "zone diff");
        var p = new ColonyStateActionPayload(1, 8, 3, ColonyStateActionKind.FishingZoneSettings, 23, 0, "ZoneScribe",
            GenericITabCompSync.EncodeThingCompXmlPayload(zone.GetType().FullName!, diff));
        Check(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(p), out var wire)
            && ContainerFishingPortalSync.TryApplyAction(wire, true) && zone.limit == 17, "typed zone envelope");
        Check(!ContainerFishingPortalSync.TryApplyAction(p with { XmlPayload =
            GenericITabCompSync.EncodeThingCompXmlPayload("DifferentZone", diff) }, true), "wrong zone type");
    }

    private sealed class ProbeZone : Zone
    {
        public int limit = 5;
        protected override UnityEngine.Color NextZoneColor => default;
        public override void ExposeData() => Scribe_Values.Look(ref limit, "limit", 0);
    }

    private sealed class IdentifiedComp(string id) : ThingComp, ILoadReferenceable
    {
        public string GetUniqueLoadID() => id;
    }

    private sealed class ProbeMenu : Command_Action
    {
        internal FloatMenuOption[] options = [];
        public override IEnumerable<FloatMenuOption> RightClickFloatMenuOptions => options;
    }

    private sealed class ProbeHediff : Hediff
    {
        public int marker;
        // This mod permits multiple independent instances of the same condition.
        public override bool TryMergeWith(Hediff other) => false;
        public override void PostAdd(DamageInfo? dinfo) { }
        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref marker, "marker", 0);
        }
    }

    private sealed class ProbeSettings : IExposable
    {
        internal int width = 1, height = 1;
        public void ExposeData()
        {
            Scribe_Values.Look(ref width, "width", 0);
            Scribe_Values.Look(ref height, "height", 0);
        }
    }

    private sealed class ProbeComp : ThingComp
    {
        internal ProbeSettings settings = new();
        internal int external;
        public override void PostExposeData()
        {
            Scribe_Deep.Look(ref settings, "settings");
            Scribe_Values.Look(ref external, "external", -1);
        }
    }
}
