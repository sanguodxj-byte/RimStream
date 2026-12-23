using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class ArchRevLiveFollowupChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static ThingDef? _pawnWithModCompDef;
    private static ThingDef? _collisionWallDef;
    private static ThingDef? _facilityDef;
    private static ThingDef? _workbenchDef;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ArchRev live follow-up check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public sealed class RatkinStylePawnCompProps : CompProperties
    {
        public RatkinStylePawnCompProps() => compClass = typeof(RatkinStylePawnComp);
    }

    public sealed class RatkinStylePawnComp : ThingComp
    {
        public bool RunAndGunEnabled;
        public int TaoistQiStage;
        public Thing? BoundShrine;
        public int UnpersistedLocalFrameScratch;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref RunAndGunEnabled, "runAndGunEnabled", false);
            Scribe_Values.Look(ref TaoistQiStage, "taoistQiStage", 0);
            if (Scribe.mode != LoadSaveMode.Saving || BoundShrine != null)
            {
                Scribe_References.Look(ref BoundShrine, "boundShrine");
            }
        }
    }

    public sealed class SiblingCollisionCompProps : CompProperties
    {
        public SiblingCollisionCompProps() => compClass = typeof(SiblingCollisionComp);
    }

    public sealed class SiblingCollisionComp : ThingComp
    {
        public Pawn? LastUser;
        public Pawn? PrimaryOwner;
        public Pawn? CustomLabeledFocus;
        public List<Pawn> ActiveAssigned = new();
        public List<Pawn> OmittedEmptyTargets = new();

        public override void PostExposeData()
        {
            if (Scribe.mode != LoadSaveMode.Saving || LastUser != null)
                Scribe_References.Look(ref LastUser, "lastUser");

            Scribe_References.Look(ref PrimaryOwner, "primaryOwner");

            if (Scribe.mode != LoadSaveMode.Saving || CustomLabeledFocus != null)
                Scribe_References.Look(ref CustomLabeledFocus, "altFocusTarget");

            Scribe_Collections.Look(ref ActiveAssigned, "activeAssigned", LookMode.Reference);

            if (Scribe.mode != LoadSaveMode.Saving || OmittedEmptyTargets.Count > 0)
                Scribe_Collections.Look(ref OmittedEmptyTargets, "omittedEmptyTargets", LookMode.Reference);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                ActiveAssigned ??= new List<Pawn>();
                OmittedEmptyTargets ??= new List<Pawn>();
            }
        }
    }

    public sealed class HeadlessKeepCompsFacilityComp : CompFacility
    {
        public Thing? SimulatedLinkTarget;
        public int NotifyThingChangedCalls;
        public int PostSpawnSetupCalls;

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            PostSpawnSetupCalls++;
        }

        public static bool NotifyThingChangedPrefix(CompFacility __instance)
        {
            if (__instance is not HeadlessKeepCompsFacilityComp headless)
                return true;

            headless.NotifyThingChangedCalls++;
            headless.LinkedBuildings.Clear();
            if (headless.SimulatedLinkTarget is { Destroyed: false })
                headless.Notify_NewLink(headless.SimulatedLinkTarget);
            return false;
        }
    }

    private static void EnsureDefs()
    {
        if (_pawnWithModCompDef != null) return;

        _pawnWithModCompDef = GetOrAddDef(
            "ArchRev_RatkinColonistPawn",
            typeof(Pawn),
            ThingCategory.Pawn,
            new List<CompProperties> { new RatkinStylePawnCompProps() });
        _pawnWithModCompDef.race = new RaceProperties { intelligence = Intelligence.Humanlike };

        _collisionWallDef = GetOrAddDef(
            "ArchRev_SiblingCollisionWall",
            typeof(Building),
            ThingCategory.Building,
            new List<CompProperties> { new SiblingCollisionCompProps() });

        _workbenchDef = GetOrAddDef(
            "ArchRev_TestWorkbench",
            typeof(Building),
            ThingCategory.Building,
            comps: null);

        var facProps = new CompProperties_Facility
        {
            compClass = typeof(HeadlessKeepCompsFacilityComp),
            linkableBuildings = new List<ThingDef> { _workbenchDef },
            maxSimultaneous = 2,
            maxDistance = 6f
        };
        _facilityDef = GetOrAddDef(
            "ArchRev_TestToolCabinet",
            typeof(Building),
            ThingCategory.Building,
            new List<CompProperties> { facProps });
    }

    private static ThingDef GetOrAddDef(string defName, Type thingClass, ThingCategory category, List<CompProperties>? comps)
    {
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        if (existing != null) return existing;
        var def = new ThingDef
        {
            defName = defName,
            label = defName,
            thingClass = thingClass,
            category = category,
            selectable = true,
            useHitPoints = false,
            size = IntVec2.One,
            comps = comps ?? new List<CompProperties>()
        };
        typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    private static Map CreateMap(int mapId, int size = 64)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo { Size = new IntVec3(size, 1, size) };
        map.cellIndices = new CellIndices(map);
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.listerBuildings = new ListerBuildings();
        map.thingGrid = new ThingGrid(map);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", All)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }

    private static Game CreateSingleMapGame(Map map)
    {
        var game = Bare<Game>();
        game.uniqueIDsManager = new UniqueIDsManager();
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        game.currentMapIndex = 0;
        typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)0);
        return game;
    }

    private static ThingWithComps SpawnBuilding(Map map, ThingDef def, int thingId, IntVec3 pos)
    {
        if (Current.Game?.uniqueIDsManager == null)
            Current.Game = CreateSingleMapGame(map);

        var b = (ThingWithComps)ThingMaker.MakeThing(def);
        b.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
        b.InitializeComps();
        map.listerThings.Add(b);
        if (b is Building bldg)
            map.listerBuildings.allBuildingsColonist.Add(bldg);
        map.thingGrid.Register(b);
        return b;
    }

    private static Pawn SpawnModCompPawn(Map map, int thingId, IntVec3 pos, out RatkinStylePawnComp comp)
    {
        var pawn = Bare<Pawn>();
        pawn.def = _pawnWithModCompDef!;
        pawn.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, pos);
        comp = new RatkinStylePawnComp { parent = pawn };
        comp.Initialize(new RatkinStylePawnCompProps());
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, new List<ThingComp> { comp });
        pawn.inventory = new Pawn_InventoryTracker(pawn);
        pawn.equipment = new Pawn_EquipmentTracker(pawn);
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        pawn.health = new Pawn_HealthTracker(pawn);
        map.listerThings.Add(pawn);
        if (typeof(MapPawns).GetField("pawnsSpawned", All)?.GetValue(map.mapPawns) is List<Pawn> list)
            list.Add(pawn);
        map.thingGrid.Register(pawn);
        return pawn;
    }

    internal static void Run(Action<string, Action> run)
    {
        EnsureDefs();
        run("ArchRevFollowup01_PawnModCompAndOmittedRef_ConvergesViaPawnAllegianceRefresh_AndTargetedRepair",
            VerifyPawnModCompInPlaceRefreshAndTargetedRepair);
        run("ArchRevFollowup02_KeepCompsOmittedNullRef_ClearsUnderSiblingAndListCollision_PreservesCustomTag",
            VerifyKeepCompsSiblingCollisionAndOmittedListClear);
        run("ArchRevFollowup03_KeepCompsNonBedWorkbench_RelinksCompAffectedByFacilitiesInPlace",
            VerifyKeepCompsNonBedFacilityRelink);
    }

    private static void VerifyPawnModCompInPlaceRefreshAndTargetedRepair()
    {
        var prevGame = Current.Game;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 4191;
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            // Host authoritative colonist 881: RunAndGunEnabled=true, TaoistQiStage=4, BoundShrine=null (omitted tag).
            Current.Game = CreateSingleMapGame(hostMap);
            _ = SpawnBuilding(hostMap, _collisionWallDef!, 2427, new IntVec3(15, 0, 15));
            var hPawn = SpawnModCompPawn(hostMap, 881, new IntVec3(16, 0, 15), out var hComp);
            hComp.RunAndGunEnabled = true;
            hComp.TaoistQiStage = 4;
            hComp.BoundShrine = null;

            Check(ThingScribeSerializer.TrySerializeThing(hPawn, out string hostPawnXml) &&
                  !hostPawnXml.Contains("<boundShrine>", StringComparison.Ordinal),
                "Host Pawn XML must serialize mod ThingComp values while omitting null <boundShrine>");

            // Client colonist 881: drifted mod comp values + stale BoundShrine=2427 + unpersisted scratch state.
            Current.Game = CreateSingleMapGame(clientMap);
            var cShrine = SpawnBuilding(clientMap, _collisionWallDef!, 2427, new IntVec3(15, 0, 15));
            var cPawn = SpawnModCompPawn(clientMap, 881, new IntVec3(16, 0, 15), out var cComp);
            cComp.RunAndGunEnabled = false;
            cComp.TaoistQiStage = 1;
            cComp.BoundShrine = cShrine;
            cComp.UnpersistedLocalFrameScratch = 919;

            // Confirm T2-01 flags both ComponentValueDrift and ReferenceDrift on Pawn 881.
            Current.Game = CreateSingleMapGame(hostMap);
            var preDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var preEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(9911, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 20, false, preDigests),
                9911, 1, peerId: 1);
            Check(preEval.Status == DigestReportEvaluationStatus.ValidWithDiffs &&
                  preEval.Diffs.Any(d => d.ThingId == 881 &&
                                         (d.Flags & IntegrityMismatchFlags.ComponentValueDrift) != 0 &&
                                         (d.Flags & IntegrityMismatchFlags.ReferenceDrift) != 0),
                "T2-01 must detect Pawn 881 ComponentValueDrift + ReferenceDrift before refresh");

            // Path A: Short-disconnect Pass-1 / steady-state ThingRefreshScribe -> TryRefreshPawnAllegianceInPlace
            Current.Game = CreateSingleMapGame(clientMap);
            Check(ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(cPawn, hostPawnXml, clientMap),
                "TryRefreshPawnAllegianceInPlace must succeed on Pawn 881");
            Check(cComp.RunAndGunEnabled && cComp.TaoistQiStage == 4 && cComp.BoundShrine == null,
                $"TryRefreshPawnAllegianceInPlace must converge Pawn mod comp values and clear omitted null ref (run={cComp.RunAndGunEnabled}, qi={cComp.TaoistQiStage}, shrine={cComp.BoundShrine})");
            Check(cComp.UnpersistedLocalFrameScratch == 919,
                "Pawn mod comp refresh must preserve unpersisted local runtime scratch field");

            Current.Game = CreateSingleMapGame(hostMap);
            var midDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var midEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(9911, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 21, true, midDigests),
                9911, 1, peerId: 1);
            Check(midEval.Status == DigestReportEvaluationStatus.ValidMatch && midEval.Diffs.Count == 0,
                "Pass-1 ThingRefreshScribe on Pawn 881 must converge to 0 diffs on Pass-2 Reverify");

            // Path B: TargetedIntegrityRepairer RefreshInPlace on Pawn 881
            cComp.RunAndGunEnabled = false;
            cComp.TaoistQiStage = 2;
            cComp.BoundShrine = cShrine;

            Current.Game = CreateSingleMapGame(clientMap);
            var batch = new TargetedRepairBatch(
                9911, 1, mapId, 0, 22,
                new[]
                {
                    new TargetedRepairOp(
                        RepairOpKind.RefreshInPlace,
                        881,
                        cPawn.def.defName,
                        16, 15, 0, 22,
                        hostPawnXml)
                });
            long appliedSeq = 21;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(batch, 9911, 1, ref appliedSeq) &&
                  appliedSeq == 22 &&
                  cComp.RunAndGunEnabled && cComp.TaoistQiStage == 4 && cComp.BoundShrine == null,
                "TargetedIntegrityRepairer.ApplyRepairBatchOnClient must refresh Pawn mod comps and clear omitted null refs in 1 pass");
        }
        finally
        {
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyKeepCompsSiblingCollisionAndOmittedListClear()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        var harmony = new Harmony("rimcoop.tests.archrev.keepcollision");
        var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))!;
        harmony.Patch(
            initCompsMethod,
            prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;

            int mapId = 4192;
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            // Host Wall 2427: LastUser == null (omitted!), OmittedEmptyTargets == [] (omitted!),
            // while PrimaryOwner == Pawn 2204 AND ActiveAssigned == [Pawn 2204] AND CustomLabeledFocus (<altFocusTarget>) == Pawn 2205!
            Current.Game = CreateSingleMapGame(hostMap);
            var hPawn2204 = SpawnModCompPawn(hostMap, 2204, new IntVec3(10, 0, 10), out _);
            var hPawn2205 = SpawnModCompPawn(hostMap, 2205, new IntVec3(11, 0, 10), out _);
            var hWall = SpawnBuilding(hostMap, _collisionWallDef!, 2427, new IntVec3(12, 0, 10));
            var hComp = hWall.GetComp<SiblingCollisionComp>()!;
            hComp.LastUser = null;
            hComp.PrimaryOwner = hPawn2204;
            hComp.CustomLabeledFocus = hPawn2205;
            hComp.ActiveAssigned.Add(hPawn2204);

            Check(ThingScribeSerializer.TrySerializeThing(hWall, out string hostXml) &&
                  !hostXml.Contains("<lastUser>", StringComparison.Ordinal) &&
                  !hostXml.Contains("<omittedEmptyTargets>", StringComparison.Ordinal) &&
                  hostXml.Contains(hPawn2204.GetUniqueLoadID(), StringComparison.Ordinal) &&
                  hostXml.Contains("<altFocusTarget>", StringComparison.Ordinal),
                "Host XML must contain Pawn 2204 in sibling/list tags and Pawn 2205 in <altFocusTarget>, while omitting <lastUser> and <omittedEmptyTargets>");

            Current.Game = CreateSingleMapGame(clientMap);
            var cPawn2204 = SpawnModCompPawn(clientMap, 2204, new IntVec3(10, 0, 10), out _);
            var cPawn2205 = SpawnModCompPawn(clientMap, 2205, new IntVec3(11, 0, 10), out _);
            var cWall = SpawnBuilding(clientMap, _collisionWallDef!, 2427, new IntVec3(12, 0, 10));
            var cCompBefore = cWall.GetComp<SiblingCollisionComp>()!;
            cCompBefore.LastUser = cPawn2204; // Collides with PrimaryOwner=2204 and ActiveAssigned=[2204] in XML!
            cCompBefore.PrimaryOwner = cPawn2204;
            cCompBefore.CustomLabeledFocus = cPawn2205;
            cCompBefore.ActiveAssigned.Add(cPawn2204);
            cCompBefore.OmittedEmptyTargets.Add(cPawn2204); // Collides with ActiveAssigned=[2204] in XML!

            Check(ThingScribeSerializer.TryRefreshThingInPlace(cWall, hostXml, clientMap),
                "KeepComps refresh on collision wall must succeed");

            var cCompAfter = cWall.GetComp<SiblingCollisionComp>()!;
            Check(ReferenceEquals(cCompBefore, cCompAfter), "KeepComps must retain exact comp instance");
            Check(cCompAfter.LastUser == null,
                "Omitted <lastUser> MUST still clear to null even when Pawn 2204 appears in <primaryOwner> and <activeAssigned>");
            Check(cCompAfter.OmittedEmptyTargets.Count == 0,
                "Omitted <omittedEmptyTargets> list MUST clear to empty even when Pawn 2204 appears in <activeAssigned>");
            Check(ReferenceEquals(cCompAfter.PrimaryOwner, cPawn2204) &&
                  cCompAfter.ActiveAssigned.Count == 1 &&
                  ReferenceEquals(cCompAfter.ActiveAssigned[0], cPawn2204),
                "Matched sibling reference and list must retain Pawn 2204");
            Check(ReferenceEquals(cCompAfter.CustomLabeledFocus, cPawn2205),
                "Custom-labeled <altFocusTarget> leaf reference must be preserved");

            Current.Game = CreateSingleMapGame(hostMap);
            var postDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var postEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(9912, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 30, true, postDigests),
                9912, 1, peerId: 1);
            Check(postEval.Status == DigestReportEvaluationStatus.ValidMatch && postEval.Diffs.Count == 0,
                "Collision wall must converge to 0 ReferenceDrift in 1 KeepComps pass");
        }
        finally
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = prevKeepPatch;
            harmony.Unpatch(initCompsMethod, HarmonyPatchType.Prefix, harmony.Id);
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyKeepCompsNonBedFacilityRelink()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        var harmony = new Harmony("rimcoop.tests.archrev.keepfacility");
        var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))!;
        var notifyChangedMethod = AccessTools.DeclaredMethod(typeof(CompFacility), nameof(CompFacility.Notify_ThingChanged))!;
        harmony.Patch(
            initCompsMethod,
            prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
        harmony.Patch(
            notifyChangedMethod,
            prefix: new HarmonyMethod(typeof(HeadlessKeepCompsFacilityComp), nameof(HeadlessKeepCompsFacilityComp.NotifyThingChangedPrefix)));
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;

            int mapId = 4193;
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            Current.Game = CreateSingleMapGame(hostMap);
            var hCabinet = SpawnBuilding(hostMap, _facilityDef!, 3101, new IntVec3(20, 0, 20));
            var hBench = SpawnBuilding(hostMap, _workbenchDef!, 3102, new IntVec3(21, 0, 20));
            var hFac = hCabinet.GetComp<HeadlessKeepCompsFacilityComp>()!;
            hFac.SimulatedLinkTarget = hBench;
            hFac.Notify_ThingChanged();
            Check(hFac.LinkedBuildings.Count == 1 && ReferenceEquals(hFac.LinkedBuildings[0], hBench),
                "Host non-bed tool cabinet must link to adjacent workbench");
            Check(ThingScribeSerializer.TrySerializeThing(hCabinet, out string hostCabinetXml),
                "Host non-bed tool cabinet must serialize cleanly");

            Current.Game = CreateSingleMapGame(clientMap);
            var cCabinet = SpawnBuilding(clientMap, _facilityDef!, 3101, new IntVec3(20, 0, 20));
            var cBench = SpawnBuilding(clientMap, _workbenchDef!, 3102, new IntVec3(21, 0, 20));
            var cFacBefore = cCabinet.GetComp<HeadlessKeepCompsFacilityComp>()!;
            cFacBefore.SimulatedLinkTarget = cBench;
            cFacBefore.Notify_ThingChanged();
            Check(cFacBefore.LinkedBuildings.Count == 1, "Client non-bed tool cabinet initially linked");

            // Simulate facility link loss before KeepComps in-place refresh on a non-bed Building
            cFacBefore.LinkedBuildings.Clear();
            cFacBefore.NotifyThingChangedCalls = 0;
            cFacBefore.PostSpawnSetupCalls = 0;
            Check(cFacBefore.LinkedBuildings.Count == 0, "Client non-bed facility link cleared");

            Check(ThingScribeSerializer.TryRefreshThingInPlace(cCabinet, hostCabinetXml, clientMap),
                "KeepComps refresh on non-bed facility building must succeed");
            var cFacAfter = cCabinet.GetComp<HeadlessKeepCompsFacilityComp>()!;
            Check(ReferenceEquals(cFacBefore, cFacAfter) &&
                  cFacAfter.PostSpawnSetupCalls == 0 &&
                  cFacAfter.NotifyThingChangedCalls == 1 &&
                  cFacAfter.LinkedBuildings.Count == 1 &&
                  ReferenceEquals(cFacAfter.LinkedBuildings[0], cBench),
                "KeepComps refresh on non-bed building must preserve comp instance and invoke Notify_ThingChanged to relink facilities");
        }
        finally
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = prevKeepPatch;
            harmony.Unpatch(initCompsMethod, HarmonyPatchType.Prefix, harmony.Id);
            harmony.Unpatch(notifyChangedMethod, HarmonyPatchType.Prefix, harmony.Id);
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
        }
    }
}
