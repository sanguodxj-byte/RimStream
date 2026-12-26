using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.UniversalTests;

public class R635IntermediateMovingBaseArrivalAction : CaravanArrivalAction
{
    public WorldObject? movingBase;
    public int targetFloor;

    public R635IntermediateMovingBaseArrivalAction() { }

    public R635IntermediateMovingBaseArrivalAction(WorldObject? target, int floor)
    {
        movingBase = target;
        targetFloor = floor;
    }

    public override string Label => "EnterMovingSite";
    public override string ReportString => "EnteringMovingSite";

    // Intentionally omits ExposeData() on movingBase/targetFloor to mirror VFEMedieval.CaravanArrivalAction_Barter
    // and VEF.Planet.CaravanArrivalAction_AttackMovingBase.
    public override void Arrived(Caravan caravan) { }
}

public sealed class R635ConcreteSubArrivalAction : R635IntermediateMovingBaseArrivalAction
{
    public string modeTag = string.Empty;

    public R635ConcreteSubArrivalAction() { }

    public R635ConcreteSubArrivalAction(WorldObject? target, int floor, string tag)
        : base(target, floor)
    {
        modeTag = tag;
    }
}

public sealed class R635NoDefaultCtorArrivalAction : CaravanArrivalAction
{
    public WorldObject? destinationSite;
    public IntVec3 landingCell;
    public bool draftOnEnter;

    // Intentionally has NO parameterless constructor (mirrors VEF.Buildings.CaravanArrivalAction_UseDoorTeleporter).
    public R635NoDefaultCtorArrivalAction(WorldObject destination, IntVec3 cell, bool draft)
    {
        destinationSite = destination;
        landingCell = cell;
        draftOnEnter = draft;
    }

    public override string Label => "TeleportEnter";
    public override string ReportString => "TeleportEntering";
    public override void Arrived(Caravan caravan) { }
}

public sealed class R635FakeEnterableSite : MapParent
{
    public int DirectEnterCount;
    public Caravan? LastEnteredCaravan;
    public FloatMenuOption? DirectEnterOption;

    public override IEnumerable<FloatMenuOption> GetFloatMenuOptions(Caravan caravan)
    {
        if (DirectEnterOption != null)
            yield return DirectEnterOption;
    }
}

public static class R635PureLocalShowMapSample
{
    public static void PureShowExistingSubMap(Map targetMap, IntVec3 focusCell)
    {
        Current.Game.CurrentMap = targetMap;
        CameraJumper.TryHideWorld();
        Find.CameraDriver.JumpToCurrentMapLoc(focusCell);
    }

    public static void MutatingGenerateAndEnterMap(PlanetTile tile)
    {
        Map generated = GetOrGenerateMapUtility.GetOrGenerateMap(tile, null);
        Current.Game.CurrentMap = generated;
        CameraJumper.TryHideWorld();
    }
}

internal static class R635WorldSiteEntryChecks
{
    private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static T Bare<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static FloatMenuOption MakeHeadlessWorldOption(string label, Action? action, WorldObject? revalidateTarget = null)
    {
        var opt = Bare<FloatMenuOption>();
        typeof(FloatMenuOption).GetField("labelInt", AllFlags)!.SetValue(opt, label);
        opt.action = action;
        opt.revalidateWorldClickTarget = revalidateTarget;
        return opt;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"R635 check failed: {message}");
    }

    internal static void Run(Action<string, Action> run)
    {
        run("R635_WorldFloatMenu_TagsCaravanAndFallbackWorldObject_EvenWithoutRevalidateTarget",
            VerifyWorldFloatMenuTagging);
        run("R635_WorldFloatMenu_HostResolve_MatchesTileAndMovedSiteDirectOptions",
            VerifyWorldFloatMenuHostResolution);
        run("R635_PureLocalCommandClassifier_AllowsModdedShowMapAndBlocksGenerateMap",
            VerifyPureLocalShowMapClassifier);
        run("R635_ArrivalActionRelay_PreservesUnscribedWorldObjectAndNoDefaultCtorSubclasses",
            VerifyArrivalActionFieldSupplementRelay);
        run("R635_PostResyncTargetMap_AutoEntersNewSubMapFromWorldAndPreservesActiveSubMap",
            VerifyPostResyncClientTargetMapResolution);
    }

    private static void VerifyWorldFloatMenuTagging()
    {
        var caravan = Bare<Caravan>();
        caravan.ID = 77;
        typeof(WorldObject).GetField("tile", AllFlags)!.SetValue(caravan, new PlanetTile(310, 0));

        var explicitSite = Bare<Settlement>();
        explicitSite.ID = 204;
        typeof(WorldObject).GetField("tile", AllFlags)!.SetValue(explicitSite, new PlanetTile(512, 0));

        // Option 0: modded direct-enter option with revalidateWorldClickTarget == null (e.g. RatkinUnderground / IsekaiDungeons)
        var optNullTarget = MakeHeadlessWorldOption("进入地图", () => { }, revalidateTarget: null);
        // Option 1: vanilla-style arrival option with explicit revalidateWorldClickTarget
        var optExplicitTarget = MakeHeadlessWorldOption("攻击据点", () => { }, revalidateTarget: explicitSite);

        var list = new List<FloatMenuOption> { optNullTarget, optExplicitTarget };
        UniversalIntentPatches.TagWorldFloatMenuOptionsForTest(
            caravan,
            new PlanetTile(499, 0),
            fallbackWorldObjectId: 188,
            list);

        Require(
            UniversalIntentPatches.TryGetTaggedWorldFloatMenuOriginForTest(
                optNullTarget,
                out int mapId0,
                out int caravanId0,
                out int targetWo0,
                out int tileId0,
                out _,
                out string label0),
            "Modded world FloatMenuOption without revalidateWorldClickTarget must be tagged.");
        Require(mapId0 == -1, $"Expected world MapId -1, got {mapId0}.");
        Require(caravanId0 == 77, $"Expected caravan ID 77, got {caravanId0}.");
        Require(targetWo0 == 188, $"Expected fallback WorldObject ID 188, got {targetWo0}.");
        Require(tileId0 == 499, $"Expected fallback tileId 499, got {tileId0}.");
        Require(label0 == "进入地图", $"Expected canonical label '进入地图', got '{label0}'.");

        Require(
            UniversalIntentPatches.TryGetTaggedWorldFloatMenuOriginForTest(
                optExplicitTarget,
                out int mapId1,
                out int caravanId1,
                out int targetWo1,
                out int tileId1,
                out _,
                out string label1),
            "Explicit world FloatMenuOption must be tagged.");
        Require(mapId1 == -1 && caravanId1 == 77 && targetWo1 == 204 && tileId1 == 512 && label1 == "攻击据点",
            "Explicit revalidateWorldClickTarget metadata mismatch.");
    }

    private static void VerifyWorldFloatMenuHostResolution()
    {
        var prevGame = Current.Game;
        try
        {
            var game = Bare<Game>();
            var world = Bare<World>();
            var holder = Bare<WorldObjectsHolder>();
            var allObjects = new List<WorldObject>();
            var allObjectsSet = new HashSet<WorldObject>();
            typeof(WorldObjectsHolder).GetField("worldObjects", AllFlags)!.SetValue(holder, allObjects);
            typeof(WorldObjectsHolder).GetField("worldObjectsHashSet", AllFlags)!.SetValue(holder, allObjectsSet);
            world.worldObjects = holder;
            typeof(Game).GetField("worldInt", AllFlags)!.SetValue(game, world);
            Current.Game = game;

            var caravan = Bare<Caravan>();
            caravan.ID = 91;
            typeof(WorldObject).GetField("tile", AllFlags)!.SetValue(caravan, new PlanetTile(600, 0));
            typeof(WorldObject).GetField("comps", AllFlags)!.SetValue(caravan, new List<WorldObjectComp>());
            allObjects.Add(caravan);
            allObjectsSet.Add(caravan);

            var site = Bare<R635FakeEnterableSite>();
            site.ID = 305;
            typeof(WorldObject).GetField("tile", AllFlags)!.SetValue(site, new PlanetTile(600, 0));
            typeof(WorldObject).GetField("comps", AllFlags)!.SetValue(site, new List<WorldObjectComp>());
            site.DirectEnterOption = MakeHeadlessWorldOption("进入地图", () =>
            {
                site.DirectEnterCount++;
                site.LastEnteredCaravan = caravan;
            });
            allObjects.Add(site);
            allObjectsSet.Add(site);

            long key = IntentIdentity.OptionKey(site.DirectEnterOption);
            var matchedAtTile = NativeUniversalExecutors.ResolveWorldFloatMenuOption(
                peerId: 1,
                caravan,
                new PlanetTile(600, 0),
                site,
                "进入地图",
                key,
                IntentIdentity.Language,
                optionIndex: 0);
            Require(matchedAtTile != null && matchedAtTile.action != null, "Expected world option match at tile 600.");
            matchedAtTile!.action!();
            Require(site.DirectEnterCount == 1 && ReferenceEquals(site.LastEnteredCaravan, caravan),
                "Authoritative world FloatMenu option must invoke site entry callback.");

            // Simulate a MovingBase that moved from tile 600 -> 601 between client click and host execution:
            typeof(WorldObject).GetField("tile", AllFlags)!.SetValue(site, new PlanetTile(601, 0));
            var matchedAfterMove = NativeUniversalExecutors.ResolveWorldFloatMenuOption(
                peerId: 1,
                caravan,
                new PlanetTile(600, 0),
                site,
                "进入地图",
                key,
                IntentIdentity.Language,
                optionIndex: 0);
            Require(matchedAfterMove != null && matchedAfterMove.action != null,
                "Expected fallback match via targetWo.GetFloatMenuOptions when MovingBase tile shifted.");
            matchedAfterMove!.action!();
            Require(site.DirectEnterCount == 2, "Expected second authoritative invocation on moved targetWo.");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyPureLocalShowMapClassifier()
    {
        var map = Bare<Map>();
        Action pureShowMap = () => R635PureLocalShowMapSample.PureShowExistingSubMap(map, new IntVec3(10, 0, 10));
        Require(UniversalIntentPatches.IsPureLocalCommandAction(pureShowMap),
            "Modded ShowMap gizmo (CurrentMap setter + TryHideWorld + JumpToCurrentMapLoc) must classify as pure local.");

        Action mutatingGenerate = () => R635PureLocalShowMapSample.MutatingGenerateAndEnterMap(new PlanetTile(12, 0));
        Require(!UniversalIntentPatches.IsPureLocalCommandAction(mutatingGenerate),
            "Command calling GetOrGenerateMap must fail closed and route to Host.");
    }

    private static void VerifyArrivalActionFieldSupplementRelay()
    {
        var prevGame = Current.Game;
        try
        {
            var game = Bare<Game>();
            var world = Bare<World>();
            var holder = Bare<WorldObjectsHolder>();
            var allObjects = new List<WorldObject>();
            typeof(WorldObjectsHolder).GetField("worldObjects", AllFlags)!.SetValue(holder, allObjects);
            typeof(Game).GetField("maps", AllFlags)!.SetValue(game, new List<Map>());
            world.worldObjects = holder;
            typeof(Game).GetField("worldInt", AllFlags)!.SetValue(game, world);
            Current.Game = game;

            var siteA = Bare<Settlement>();
            siteA.ID = 411;
            siteA.def = new WorldObjectDef { defName = "Settlement" };
            allObjects.Add(siteA);

            var siteB = Bare<Site>();
            siteB.ID = 412;
            siteB.def = new WorldObjectDef { defName = "Site" };
            allObjects.Add(siteB);

            Require(UniversalActionRelay.HasAbstractExposableAncestor(typeof(R635ConcreteSubArrivalAction)),
                "Multi-level CaravanArrivalAction subclass must detect abstract IExposable ancestor.");

            // 1. Concrete multi-level arrival action whose fields are NOT saved in ExposeData()
            var barterLike = new R635ConcreteSubArrivalAction(siteA, floor: 3, tag: "guild_barter");
            int mapId1 = -1;
            Require(UniversalActionRelay.TryEncodeValue(barterLike, out var encoded1, ref mapId1),
                "Unscribed multi-level CaravanArrivalAction must encode.");
            Require(UniversalActionRelay.TryDecodeValue(encoded1, typeof(CaravanArrivalAction), -1, out var decodedObj1) &&
                    decodedObj1 is R635ConcreteSubArrivalAction decoded1,
                "Unscribed multi-level CaravanArrivalAction must decode.");
            var d1 = (R635ConcreteSubArrivalAction)decodedObj1!;
            Require(ReferenceEquals(d1.movingBase, siteA) && d1.targetFloor == 3 && d1.modeTag == "guild_barter",
                "Decoded multi-level CaravanArrivalAction must preserve live WorldObject reference and scalar fields.");

            // 2. Arrival action without a parameterless constructor
            var noCtor = new R635NoDefaultCtorArrivalAction(siteB, new IntVec3(24, 0, 38), draft: true);
            int mapId2 = -1;
            Require(UniversalActionRelay.TryEncodeValue(noCtor, out var encoded2, ref mapId2),
                "Parameterless-ctor-less CaravanArrivalAction must encode.");
            Require(UniversalActionRelay.TryDecodeValue(encoded2, typeof(CaravanArrivalAction), -1, out var decodedObj2) &&
                    decodedObj2 is R635NoDefaultCtorArrivalAction,
                "Parameterless-ctor-less CaravanArrivalAction must decode.");
            var d2 = (R635NoDefaultCtorArrivalAction)decodedObj2!;
            Require(ReferenceEquals(d2.destinationSite, siteB) &&
                    d2.landingCell == new IntVec3(24, 0, 38) &&
                    d2.draftOnEnter,
                "Decoded parameterless-ctor-less CaravanArrivalAction must preserve live WorldObject, IntVec3, and bool fields.");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyPostResyncClientTargetMapResolution()
    {
        var colonyMap = Bare<Map>();
        colonyMap.uniqueID = 0;
        colonyMap.info = new MapInfo();

        var siteMap = Bare<Map>();
        siteMap.uniqueID = 1;
        siteMap.info = new MapInfo();

        var thirdMap = Bare<Map>();
        thirdMap.uniqueID = 2;
        thirdMap.info = new MapInfo();

        var loadedTwoMaps = new List<Map> { colonyMap, siteMap };

        // Case 1: Client was on World Map (wasWorldSelected = true), previously only had Map 0, and Map 1 (site sub-map)
        // was just generated while Host remained on Map 0 -> Client automatically focuses Map 1!
        var target1 = MirrorWorldBootstrap.ResolvePostResyncClientTargetMap(
            loadedTwoMaps,
            snapshotCurrentMap: colonyMap,
            previousMapIds: new HashSet<int> { 0 },
            previousCurrentMapId: 0,
            wasWorldSelected: true,
            out bool enteredNew1);
        Require(ReferenceEquals(target1, siteMap) && enteredNew1,
            "Client on World Map must auto-enter newly generated settlement/site sub-map after resync.");

        // Case 2: Client was fighting inside sub-map Map 1 (wasWorldSelected = false) while Host was on Map 0,
        // and a resync occurred (manual or 3rd map Map 2 added) -> Client stays on Map 1!
        var loadedThreeMaps = new List<Map> { colonyMap, siteMap, thirdMap };
        var target2 = MirrorWorldBootstrap.ResolvePostResyncClientTargetMap(
            loadedThreeMaps,
            snapshotCurrentMap: colonyMap,
            previousMapIds: new HashSet<int> { 0, 1 },
            previousCurrentMapId: 1,
            wasWorldSelected: false,
            out bool enteredNew2);
        Require(ReferenceEquals(target2, siteMap) && !enteredNew2,
            "Client actively viewing sub-map Map 1 must remain on Map 1 across resyncs.");

        // Case 3: Client was browsing World Map and manual resync ran with NO newly added map -> stays on World Map.
        var target3 = MirrorWorldBootstrap.ResolvePostResyncClientTargetMap(
            loadedTwoMaps,
            snapshotCurrentMap: colonyMap,
            previousMapIds: new HashSet<int> { 0, 1 },
            previousCurrentMapId: 0,
            wasWorldSelected: true,
            out bool enteredNew3);
        Require(ReferenceEquals(target3, colonyMap) && !enteredNew3,
            "Manual resync without newly added map must not falsely flag enteredNewlyAddedMap.");
    }
}
