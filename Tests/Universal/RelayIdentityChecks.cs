using static OfflineSession;
using RimCoop.Commands;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static class RelayIdentityChecks
{
    private sealed class Rack(string id) : ThingComp, ILoadReferenceable
    {
        internal readonly List<Module> Modules = [];
        internal int Charge, Loads;
        public override void PostExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars) Loads++;
            Scribe_Values.Look(ref Charge, "charge");
        }
        public string GetUniqueLoadID() => id;
    }

    private class Module : IExposable
    {
        internal Rack? parent;
        internal int Value;
        public void ExposeData() => Scribe_Values.Look(ref Value, "value");
        public void Increment() => Value++;
    }

    private sealed class NamedModule(string id) : Module, ILoadReferenceable
    {
        public string GetUniqueLoadID() => id;
    }

    private sealed class CustomSettings(Pawn pawn) : Pawn_WorkSettings(pawn);
    private interface IModOption : IExposable { }
    private sealed class ModOption : IModOption
    {
        internal int Count;
        public void ExposeData() => Scribe_Values.Look(ref Count, "count");
    }
    private sealed class ConstructorOnlyOption(int count) : IModOption
    {
        internal int Count = count;
        public void ExposeData() => Scribe_Values.Look(ref Count, "count");
    }

    private static void ApplyOptions(FakeAbstractPolymorphicBase value, List<IModOption> options) { }

    [Flags] private enum Options : ulong { Low = 1, High = 1UL << 63 }
    private sealed class CustomCaravan : Caravan
    {
        public Caravan_PathFollower? ExtraPath;
    }

    internal static void Run(Action<string, Action> run)
    {
        run("Contract.Relay.StableComponentSubObject", () => WithHost(StableComponentSubObject));
        run("Contract.Relay.ThingComponentWindowReorder", () => WithHost(ThingComponentWindowReorder));
        run("Contract.Relay.ThingComponentEcho", () => WithHost(ThingComponentEcho));
        run("Contract.Relay.BillReplacement", () => WithHost(BillReplacement));
        run("Contract.Relay.DerivedTracker", () => WithHost(DerivedTracker));
        run("Contract.Relay.CaravanArrivalValue", () => WithHost(CaravanArrivalValue));
        run("Contract.Relay.AmbiguousTracker", () => WithHost(AmbiguousTracker));
        run("Contract.Relay.ReorderedModules", () => WithHost(ReorderedModules));
        run("Contract.Relay.RestrictedConfigIdentityAndScope", () => WithHost(RestrictedConfigIdentityAndScope));
        run("Contract.Relay.IncompatibleValues", IncompatibleValues);
        run("Contract.Relay.MissingType", MissingType);
        run("Contract.Relay.PolymorphicModParameters", PolymorphicModParameters);
        run("Contract.Relay.TrackerAndModuleRegistration", () =>
        {
            foreach (var type in new[] { typeof(CustomSettings), typeof(NamedModule) })
                Require(MultiplayerApiShim.IsSupportedWireType(type, isTarget: true) &&
                    MultiplayerApiShim.IsSupportedWireType(type, isTarget: false),
                    "live references do not require a parameterless constructor: " + type.Name);
        });
        run("Contract.Relay.UnsignedFlags", () =>
        {
            const Options flags = Options.High | Options.Low;
            Require(UniversalActionRelay.TryDecodeValue(RoundTrip(flags), typeof(Options), -1, out var value) &&
                value is Options received && received == flags, "high flag bit was lost");
        });
        run("Contract.Relay.NestingLimit", () =>
        {
            int map = -1;
            int[][][] valid = [[[7]]];
            Require(UniversalActionRelay.TryDecodeValue(RoundTrip(valid), valid.GetType(), -1, out var result) &&
                result is int[][][] copy && copy[0][0][0] == 7, "supported array depth rejected");
            int[][][][] tooDeep = [valid];
            Require(!MultiplayerApiShim.IsSupportedWireType(tooDeep.GetType(), isTarget: false) &&
                !UniversalActionRelay.TryEncodeValue(tooDeep, out _, ref map),
                "oversized nesting must be rejected before calling the wire writer");
        });
    }

    private static T Spawn<T>(Map map, int id) where T : Thing
    {
        map.listerThings ??= new ListerThings(ListerThingsUse.Global);
        var thing = Bare<T>();
        thing.thingIDNumber = id;
        thing.def = new ThingDef { defName = "SyntheticRelayOwner", thingClass = typeof(T) };
        Set(typeof(Thing), "mapIndexOrState", (sbyte)0, thing);
        map.listerThings.AllThings.Add(thing);
        return thing;
    }

    private static RelayArgValue RoundTrip(object value)
    {
        int mapId = -1;
        Require(UniversalActionRelay.TryEncodeValue(value, out var encoded, ref mapId), "encode failed");
        var bytes = UniversalRelayCodec.EncodeEnvelope(new("Synthetic", RelayMode.HostOnly, encoded, []));
        Require(UniversalRelayCodec.TryDecodeEnvelope(bytes, out var envelope), "wire round trip failed");
        return envelope.Target;
    }

    private static void StableComponentSubObject(Fixture fixture)
    {
        var building = Spawn<Building>(fixture.Map, 103);
        Rack MakeRack(string id)
        {
            var rack = new Rack(id) { parent = building };
            rack.Modules.Add(new Module { parent = rack });
            return rack;
        }

        var source = MakeRack("B");
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { MakeRack("A"), source }, building);
        var value = RoundTrip(source.Modules[0]);
        Require(value.Kind == RelayArgKind.ThingSubObject, "component ID separator caused an XML copy");
        var host = MakeRack("B");
        var other = MakeRack("A");
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { host, other }, building);
        var method = typeof(Module).GetMethod(nameof(Module.Increment))!;
        Require(UniversalActionRelay.Register(method, RelayMode.HostOnly), "registration failed");
        var envelope = new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method), RelayMode.HostOnly, value, []);
        var action = new ColonyStateActionPayload(708, fixture.Map.uniqueID, 1, ColonyStateActionKind.UniversalMethodRelay,
            0, 0, "", UniversalRelayCodec.EncodeEnvelopeToBase64(envelope));
        Require(UniversalActionRelay.TryApplyAction(action, true) && host.Modules[0].Value == 1 &&
            source.Modules[0].Value == 0 && other.Modules[0].Value == 0, "wrong live module mutated");
        Require(!UniversalActionRelay.TryDecodeValue(value with { StrB = "Absent.Module" }, typeof(object), -1, out _),
            "missing type selected a different object");
        building.AllComps.Add(MakeRack("B"));
        Require(!UniversalActionRelay.TryApplyAction(action, true), "ambiguous component picked the first slot");
        building.AllComps.Clear();
        Require(!UniversalActionRelay.TryApplyAction(action, true), "removed component still resolved");
    }

    private static void ThingComponentWindowReorder(Fixture fixture)
    {
        var building = Spawn<Building>(fixture.Map, 107);
        var a = new Rack("a") { parent = building, Charge = 1 };
        var b = new Rack("b") { parent = building, Charge = 2 };
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { a, b }, building);
        var snapshots = ExposableDiffSession.CaptureThingComps(building, false);
        var sent = new List<(int Slot, string Payload)>();
        var previous = UniversalConfigDialogRelay.TestEmitOverride;
        try
        {
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, slot, _, payload) =>
            {
                if (kind == ColonyStateActionKind.ThingCompScribe) sent.Add((slot, payload));
            };
            building.AllComps.Remove(a);
            b.Charge = 11;
            ExposableDiffSession.FlushThingCompsDiff(fixture.Map.uniqueID, building, snapshots, false, true);
            Require(sent.Count == 1 && sent[0].Slot == 0 &&
                GenericITabCompSync.TryDecodeThingCompXmlPayload(sent[0].Payload, out var key, out var patch) &&
                key == ComponentIdentity.Key(b) && patch.Contains("<charge>11</charge>"),
                "tracked edit lost when the preceding component was removed");
            building.AllComps.Add(new Rack("b") { parent = building, Charge = 88 });
            b.Charge++;
            ExposableDiffSession.FlushThingCompsDiff(fixture.Map.uniqueID, building, snapshots, false, true);
            Require(sent.Count == 1, "duplicate component ID accepted on edit");
        }
        finally { UniversalConfigDialogRelay.TestEmitOverride = previous; }
    }

    private static void ThingComponentEcho(Fixture fixture)
    {
        var building = Spawn<Building>(fixture.Map, 108);
        var part = new Rack("edit") { parent = building, Charge = 2 };
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { part }, building);
        Require(ThingScribeSerializer.TrySerializeThingComp(part, out var before), "no initial state");
        part.Charge = 16;
        Require(ThingScribeSerializer.TrySerializeThingComp(part, out var after), "no edited state");
        Require(ThingScribeSerializer.TryBuildExposableTopLevelDiff(before, after, out var edit), "missing edit");
        var act = new ColonyStateActionPayload(708, fixture.Map.uniqueID, 2, ColonyStateActionKind.ThingCompScribe,
            building.thingIDNumber, 0, "", GenericITabCompSync.EncodeThingCompXmlPayload(ComponentIdentity.Key(part), edit));
        Require(GenericITabCompSync.TryApplyAction(act, false) && part.Loads == 0, "echo repeated load hooks");
        part.Charge = 2;
        Require(GenericITabCompSync.TryApplyAction(act, true) && part.Loads == 1 && part.Charge == 16,
            "real edit was not applied once");
    }

    private static void BillReplacement(Fixture fixture)
    {
        var table = Spawn<Building_WorkTable>(fixture.Map, 104);
        var stack = table.billStack = new BillStack(table);
        Bill Add(int id)
        {
            var bill = Bare<Bill_Production>();
            Set(typeof(Bill), "loadID", id, bill);
            stack.AddBill(bill);
            return bill;
        }
        var original = Add(12);
        Add(13);
        var value = RoundTrip(original);
        stack.Bills.Reverse();
        Require(UniversalActionRelay.TryDecodeValue(value, typeof(Bill), -1, out var resolved) &&
            ReferenceEquals(resolved, original), "reorder lost the original bill");
        stack.Bills.Remove(original);
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Bill), -1, out _), "old index targeted a replacement bill");
        int mapId = -1;
        Require(!UniversalActionRelay.TryEncodeValue(original, out _, ref mapId), "detached bill encoded");
        Add(12);
        Add(12);
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Bill), -1, out _), "duplicate bill ID picked first");
    }

    private static void ReorderedModules(Fixture fixture)
    {
        var owner = Spawn<Building>(fixture.Map, 106);
        var rack = new Rack("A") { parent = owner };
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { rack }, owner);
        var module = new NamedModule("left") { parent = rack };
        rack.Modules.AddRange([module, new NamedModule("right") { parent = rack }]);
        var value = RoundTrip(module);
        rack.Modules.Reverse();
        Require(UniversalActionRelay.TryDecodeValue(value, typeof(Module), -1, out var target) &&
            ReferenceEquals(target, module), "reordered module selected by index");
        rack.Modules.Add(new NamedModule("left") { parent = rack });
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Module), -1, out _), "duplicate ID selected a module");
        rack.Modules.RemoveAll(m => ((NamedModule)m).GetUniqueLoadID() == "left");
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Module), -1, out _), "removed module selected another");
        int mapId = -1;
        Require(!UniversalActionRelay.TryEncodeReceiver(module, out _, ref mapId), "detached module sent as a receiver");
    }

    private static void IncompatibleValues()
    {
        Require(!UniversalActionRelay.TryDecodeValue(RelayArgValue.NullValue, typeof(int), -1, out _),
            "missing value must not become a default integer");
        Require(UniversalActionRelay.TryDecodeValue(RelayArgValue.NullValue, typeof(int?), -1, out var absent) &&
            absent == null, "nullable argument rejected");
        var values = RoundTrip(new List<int?> { null, 7 });
        Require(UniversalActionRelay.TryDecodeValue(values, typeof(List<int?>), -1, out var list) &&
            list is List<int?> { Count: 2 } items && items[0] == null && items[1] == 7, "nullable list lost");
        Require(!UniversalActionRelay.TryDecodeValue(values, typeof(List<int>), -1, out _), "incompatible list accepted");
        var mixed = RelayArgValue.FromList(typeof(int).FullName!, [RelayArgValue.FromString("bad")]);
        Require(!UniversalActionRelay.TryDecodeValue(mixed, typeof(int[]), -1, out _), "mismatched array item accepted");
    }

    private static void MissingType()
    {
        var unknown = RelayArgValue.FromEnum("Missing.ModMode", 1);
        Require(!UniversalActionRelay.TryDecodeValue(unknown, typeof(TimeSpeed), -1, out _),
            "uninstalled enum was interpreted as a different enum");
        var missingList = RelayArgValue.FromList("Missing.ModValue", []);
        Require(!UniversalActionRelay.TryDecodeValue(missingList, typeof(List<int>), -1, out _),
            "unknown element type silently changed");
        var missingData = RoundTrip(new Module { Value = 17 }) with { StrA = "Missing.ModData" };
        Require(!UniversalActionRelay.TryDecodeValue(missingData, typeof(Module), -1, out _),
            "unknown XML type silently changed");
    }

    private static void PolymorphicModParameters()
    {
        var method = typeof(RelayIdentityChecks).GetMethod(nameof(ApplyOptions),
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Require(MultiplayerApiShim.IsEligibleMpSyncMethod(method),
            "a mod-defined abstract or interface parameter blocked registration");
        Require(!MultiplayerApiShim.IsSupportedWireType(typeof(FakeAbstractPolymorphicBase), isTarget: true) &&
            !MultiplayerApiShim.IsSupportedWireType(typeof(IModOption), isTarget: true),
            "a by-value parameter was accepted as a live receiver");
        Require(!MultiplayerApiShim.IsSupportedWireType(typeof(List<>), isTarget: false),
            "open generic list registered as a value");
        var child = RoundTrip(new FakeConcretePolymorphicChild { Code = 27, Tag = "test" });
        Require(UniversalActionRelay.TryDecodeValue(child, typeof(FakeAbstractPolymorphicBase), -1, out var copy) &&
            copy is FakeConcretePolymorphicChild { Code: 27, Tag: "test" }, "polymorphic data lost");
        Require(!UniversalActionRelay.TryDecodeValue(child, typeof(IModOption), -1, out _),
            "unrelated concrete option type accepted");
        var list = RoundTrip(new List<IModOption> { new ModOption { Count = 37 } });
        Require(UniversalActionRelay.TryDecodeValue(list, typeof(List<IModOption>), -1, out var values) &&
            values is List<IModOption> { Count: 1 } options && options[0] is ModOption { Count: 37 },
            "interface-typed options did not retain their concrete type");
        int mapId = -1;
        Require(!MultiplayerApiShim.IsSupportedWireType(typeof(ConstructorOnlyOption), isTarget: false) &&
            !UniversalActionRelay.TryEncodeValue(new ConstructorOnlyOption(17), out _, ref mapId),
            "unconstructible XML value accepted");
    }

    private static void DerivedTracker(Fixture fixture)
    {
        var pawn = Spawn<Pawn>(fixture.Map, 105);
        pawn.workSettings = new CustomSettings(pawn);
        var value = RoundTrip(pawn.workSettings);
        Require(value.Kind == RelayArgKind.PawnTracker, "private base pawn field lost");
        pawn.workSettings = new CustomSettings(pawn);
        Require(UniversalActionRelay.TryDecodeValue(value, typeof(Pawn_WorkSettings), -1, out var resolved) &&
            ReferenceEquals(resolved, pawn.workSettings), "derived tracker in base-typed slot lost");
        Require(!UniversalActionRelay.TryDecodeValue(value with { StrA = "Missing.Tracker" }, typeof(Pawn_WorkSettings), -1, out _),
            "missing tracker fell back to declared type");
        pawn.workSettings = new Pawn_WorkSettings(pawn);
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Pawn_WorkSettings), -1, out _), "tracker type changed");
    }

    private static void InstallWorld(WorldObject obj)
    {
        var world = Current.Game.World = Bare<World>();
        world.components = [];
        world.worldObjects = Bare<WorldObjectsHolder>();
        Set(typeof(WorldObjectsHolder), "worldObjects", new List<WorldObject> { obj }, world.worldObjects);
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
    }

    private static void CaravanArrivalValue(Fixture fixture)
    {
        var destination = Bare<Settlement>();
        destination.ID = 26;
        InstallWorld(destination);
        var value = RoundTrip(new CaravanArrivalAction_VisitSettlement(destination));
        Require(value.Kind == RelayArgKind.ExposableXml, "arrival action treated its destination as an owner");
        var hostDestination = Bare<Settlement>();
        hostDestination.ID = destination.ID;
        InstallWorld(hostDestination);
        Require(UniversalActionRelay.TryDecodeValue(value, typeof(CaravanArrivalAction), -1, out var visit) &&
            visit is CaravanArrivalAction_VisitSettlement &&
            ReferenceEquals(Read<Settlement>(visit.GetType(), "settlement", visit), hostDestination),
            "arrival action did not bind the current host destination");
    }

    private static void AmbiguousTracker(Fixture fixture)
    {
        var caravan = Bare<CustomCaravan>();
        caravan.ID = 27;
        caravan.pather = new Caravan_PathFollower(caravan);
        InstallWorld(caravan);
        var value = RoundTrip(caravan.pather);
        Require(value.Kind == RelayArgKind.WorldObjectTracker &&
            UniversalActionRelay.TryDecodeValue(value, typeof(Caravan_PathFollower), -1, out var path) &&
            ReferenceEquals(path, caravan.pather), "live world tracker lost");
        caravan.ExtraPath = new Caravan_PathFollower(caravan);
        Require(!UniversalActionRelay.TryDecodeValue(value, typeof(Caravan_PathFollower), -1, out _),
            "two different path followers selected by field order");
    }

    private static void RestrictedConfigIdentityAndScope(Fixture fixture)
    {
        Require(RestrictedConfigCatalog.Entries.Count == RestrictedConfigCatalog.ExpectedScribeActionCount,
            "all 12 *Scribe actions must remain cataloged");
        Require(RestrictedConfigCatalog.IsNonConfigModGlobalScope((int)ModGlobalComponentScope.WindowIncident) &&
                RestrictedConfigCatalog.IsNonConfigModGlobalScope((int)ModGlobalComponentScope.WindowDropPodOrSpawn) &&
                RestrictedConfigCatalog.IsNonConfigModGlobalScope((int)ModGlobalComponentScope.WindowLaunchThingsOfType) &&
                !RestrictedConfigCatalog.IsNonConfigModGlobalScope((int)ModGlobalComponentScope.FactionMeta),
            "ModGlobalComponentScribe non-config scopes must be explicitly separated");
        var badPolicy = new ColonyStateActionPayload(708, -1, 1, ColonyStateActionKind.PolicyDatabaseScribe, 0, 0,
            "unknown_policy", "<outfitDatabase />");
        Require(!UniversalConfigDialogRelay.TryExecuteRestrictedConfig(badPolicy, isHost: true, sourcePeerId: 0, out var handled, out var reason) &&
                handled && reason == "TargetNotFound",
            "unknown policy database DefName must be rejected cleanly");
    }
}
