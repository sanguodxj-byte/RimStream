using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static partial class SelfHealingOptimizationChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static ThingDef? _ComplItemDef;
    private static ThingDef? _PlantExcludedDef;
    private static ThingDef? _EnchantedGearDef;
    private static ThingDef? _NodeHubDef;
    private static ThingDef? _HolderCrateDef;
    private static ThingDef? _PawnDef;
    private static TerrainDef? _StoneTileTerrain;
    private static TerrainDef? _DirtTerrain;
    private static RoofDef? _ConstructedRoof;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("SelfHealingOptimization check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public sealed class GearEnchantCompProps : CompProperties
    {
        public GearEnchantCompProps() => compClass = typeof(GearEnchantComp);
    }

    public sealed class GearEnchantComp : ThingComp
    {
        public int EnchantTier;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref EnchantTier, "enchantTier", 0);
        }
    }

    public sealed class MultiFieldDiffCompProps : CompProperties
    {
        public MultiFieldDiffCompProps() => compClass = typeof(MultiFieldDiffComp);
    }

    public sealed class MultiFieldDiffComp : ThingComp
    {
        public int AlphaValue;
        public List<int> MiddleList = new();
        public int ZuluValue;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref AlphaValue, "alphaValue", 0);
            Scribe_Collections.Look(ref MiddleList, "middleList", LookMode.Value);
            Scribe_Values.Look(ref ZuluValue, "zuluValue", 0);
        }
    }

    public sealed class NodeClusterCompProps : CompProperties
    {
        public NodeClusterCompProps() => compClass = typeof(NodeClusterComp);
    }

    public sealed class NodeClusterComp : ThingComp
    {
        public List<Thing> LinkedNodes = new();

        public override void PostExposeData()
        {
            Scribe_Collections.Look(ref LinkedNodes, "linkedNodes", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                LinkedNodes ??= new List<Thing>();
        }
    }

    public sealed class SimpleHolderBuilding : Building, IThingHolder
    {
        public ThingOwner<Thing> Inner;

        public SimpleHolderBuilding()
        {
            Inner = new ThingOwner<Thing>(this, oneStackOnly: false);
        }

        public void GetChildHolders(List<IThingHolder> outChildren) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, GetDirectlyHeldThings());

        public ThingOwner GetDirectlyHeldThings() => Inner;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Deep.Look(ref Inner, "inner", this);
        }
    }

    private static void EnsureDefs()
    {
        if (_ComplItemDef != null) return;

        // Pure comp-less Thing (typeof(Thing), ThingCategory.Item, saveCompressible = true, stackLimit = 500, useHitPoints = true)
        _ComplItemDef = GetOrAddThingDef("SelfHeal_ComplessRawSilver", typeof(Thing), ThingCategory.Item, comps: null, stackLimit: 500, useHp: true, saveCompressible: true);
        _PlantExcludedDef = GetOrAddThingDef("SelfHeal_WildGrassExcluded", typeof(Plant), ThingCategory.Plant, comps: null, stackLimit: 1, useHp: false, saveCompressible: true);
        _PlantExcludedDef.plant = new PlantProperties();
        _EnchantedGearDef = GetOrAddThingDef(
            "SelfHeal_EnchantedSword",
            typeof(ThingWithComps),
            ThingCategory.Item,
            new List<CompProperties> { new GearEnchantCompProps() },
            stackLimit: 1,
            useHp: true,
            saveCompressible: false);
        _NodeHubDef = GetOrAddThingDef(
            "SelfHeal_NodeHub",
            typeof(Building),
            ThingCategory.Building,
            new List<CompProperties> { new NodeClusterCompProps() },
            stackLimit: 1,
            useHp: true,
            saveCompressible: false);
        _HolderCrateDef = GetOrAddThingDef(
            "SelfHeal_HolderCrate",
            typeof(SimpleHolderBuilding),
            ThingCategory.Building,
            comps: null,
            stackLimit: 1,
            useHp: true,
            saveCompressible: false);
        _PawnDef = GetOrAddThingDef("SelfHeal_ColonistPawn", typeof(Pawn), ThingCategory.Pawn, comps: null, stackLimit: 1, useHp: false, saveCompressible: false);
        _PawnDef.race = new RaceProperties { intelligence = Intelligence.Humanlike };

        _StoneTileTerrain = DefDatabase<TerrainDef>.GetNamedSilentFail("SelfHeal_StoneTile");
        if (_StoneTileTerrain == null)
        {
            _StoneTileTerrain = new TerrainDef { defName = "SelfHeal_StoneTile", label = "stone tile" };
            DefDatabase<TerrainDef>.Add(_StoneTileTerrain);
        }
        _DirtTerrain = DefDatabase<TerrainDef>.GetNamedSilentFail("SelfHeal_Dirt");
        if (_DirtTerrain == null)
        {
            _DirtTerrain = new TerrainDef { defName = "SelfHeal_Dirt", label = "dirt" };
            DefDatabase<TerrainDef>.Add(_DirtTerrain);
        }
        _ConstructedRoof = DefDatabase<RoofDef>.GetNamedSilentFail("SelfHeal_RoofConstructed");
        if (_ConstructedRoof == null)
        {
            _ConstructedRoof = new RoofDef { defName = "SelfHeal_RoofConstructed", label = "constructed roof" };
            DefDatabase<RoofDef>.Add(_ConstructedRoof);
        }
    }

    private static ThingDef GetOrAddThingDef(
        string defName,
        Type thingClass,
        ThingCategory category,
        List<CompProperties>? comps,
        int stackLimit,
        bool useHp,
        bool saveCompressible)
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
            stackLimit = stackLimit,
            useHitPoints = useHp,
            saveCompressible = saveCompressible,
            size = IntVec2.One,
            comps = comps ?? new List<CompProperties>()
        };
        if (useHp)
            def.statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 100f }];
        typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    private static Map CreateMap(int mapId, int size = 64, bool withGridsAndZones = false)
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

        if (withGridsAndZones)
        {
            int numCells = map.cellIndices.NumGridCells;
            var tGrid = new TerrainGrid(map);
            var topGrid = (TerrainDef[])typeof(TerrainGrid).GetField("topGrid", All)!.GetValue(tGrid)!;
            Array.Fill(topGrid, _DirtTerrain!);
            map.terrainGrid = tGrid;

            map.roofGrid = new RoofGrid(map);

            var zm = Bare<ZoneManager>();
            typeof(ZoneManager).GetField("map", All)?.SetValue(zm, map);
            typeof(ZoneManager).GetField("allZones", All)?.SetValue(zm, new List<Zone>());
            typeof(ZoneManager).GetField("zoneGrid", All)?.SetValue(zm, new Zone?[numCells]);
            map.zoneManager = zm;
        }
        return map;
    }

    private static Game CreateGameWithMaps(params Map[] maps)
    {
        var game = Bare<Game>();
        game.uniqueIDsManager = new UniqueIDsManager();
        var list = new List<Map>(maps);
        typeof(Game).GetField("maps", All)!.SetValue(game, list);
        game.currentMapIndex = 0;
        for (int i = 0; i < maps.Length; i++)
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(maps[i], (sbyte)i);
        return game;
    }

    private static T SpawnThing<T>(Map map, ThingDef def, int thingId, IntVec3 pos, Rot4 rot, int stackCount = 1, int hp = 100) where T : Thing
    {
        if (Current.Game?.uniqueIDsManager == null)
            Current.Game = CreateGameWithMaps(map);

        var t = (T)Activator.CreateInstance(def.thingClass)!;
        t.def = def;
        t.thingIDNumber = thingId;
        t.stackCount = stackCount;
        if (def.useHitPoints)
            t.HitPoints = hp;
        sbyte mapIdx = (sbyte)Math.Max(0, Current.Game.Maps.IndexOf(map));
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(t, mapIdx);
        typeof(Thing).GetField("positionInt", All)!.SetValue(t, pos);
        typeof(Thing).GetField("rotationInt", All)!.SetValue(t, rot);
        if (t is ThingWithComps twc)
            twc.InitializeComps();
        map.listerThings.Add(t);
        if (t is Building bldg)
            map.listerBuildings?.allBuildingsColonist?.Add(bldg);
        if (map.thingGrid != null && pos.InBounds(map))
            map.thingGrid.Register(t);
        return t;
    }

    private static ThingWithComps MakeUnspawnedEnchantedGear(int thingId, int hp, int enchantTier)
    {
        var item = (ThingWithComps)Activator.CreateInstance(_EnchantedGearDef!.thingClass)!;
        item.def = _EnchantedGearDef;
        item.thingIDNumber = thingId;
        item.stackCount = 1;
        item.HitPoints = hp;
        item.InitializeComps();
            item.GetComp<GearEnchantComp>()!.EnchantTier = enchantTier;
        return item;
    }

    private static void AddHeldItemDirect(ThingOwner<Thing> owner, Thing item)
    {
        item.holdingOwner = owner;
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", All)!.GetValue(owner)!).Add(item);
    }

    private static Pawn SpawnPawn(Map map, int thingId, IntVec3 pos)
    {
        var pawn = Bare<Pawn>();
        pawn.def = _PawnDef!;
        pawn.thingIDNumber = thingId;
        sbyte mapIdx = (sbyte)Math.Max(0, Current.Game?.Maps?.IndexOf(map) ?? 0);
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, mapIdx);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, pos);
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, new List<ThingComp>());
        pawn.inventory = new Pawn_InventoryTracker(pawn);
        pawn.equipment = new Pawn_EquipmentTracker(pawn);
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        pawn.health = new Pawn_HealthTracker(pawn);
        map.listerThings.Add(pawn);
        if (typeof(MapPawns).GetField("pawnsSpawned", All)?.GetValue(map.mapPawns) is List<Pawn> list)
            list.Add(pawn);
        if (map.thingGrid != null && pos.InBounds(map))
            map.thingGrid.Register(pawn);
        return pawn;
    }

    internal static void Run(Action<string, Action> run)
    {
        EnsureDefs();
        RegisterRecoveryBoundaries(run);
        run("SelfHealOpt01_SteadyStatePagedChunks_Over8192Entities_And_IncomparableReverifyGuard",
            VerifySteadyStatePagedChunksAndReverifyGuard);
        run("SelfHealOpt02_MultiMapRoundRobinProbing_CoversBackgroundSubmaps",
            VerifyMultiMapRoundRobinProbing);
        run("SelfHealOpt03_StaticPositionRotationRelocation_CrossSectorDisplacement_And_ComplessItemStacks",
            VerifyStaticRelocationAndComplessItems);
        run("SelfHealOpt04_DeepContainerInnerItemDurabilityAndCompDrift_And_CollectionCrossSectorDeps",
            VerifyDeepContainerHashesAndCollectionDeps);
        run("SelfHealOpt05_MapSubstateAndSectorTerrainRoofMicroTileSelfHealing",
            VerifyMapSubstateAndSectorGridSelfHealing);
        run("SelfHealOpt06_MayHaveExecutedFaultAutoUnpauseAfterReconcile_And_LongSessionPrune",
            VerifyFaultAutoUnpauseAndLongSessionPrune);
        run("T7_05a_TwoSidedFirstFieldDiff_ReportsLastDifferingField_AndHostOnlyLabelsSample",
            VerifyT7_05aTwoSidedFirstFieldDiff);
        run("T7_05b_FourRetryCountersStrictlySeparated_FirstThreeDoNotConsumeBudgetOrEscalate",
            VerifyT7_05bRetryCounterSeparation);
        run("T7_05c_SingleClientFallback_DoesNotAffectHealthyPeer",
            VerifyT7_05cSingleClientFallbackIsolation);
    }

    private static void VerifySteadyStatePagedChunksAndReverifyGuard()
    {
        var prevGame = Current.Game;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 5101;
            var hostMap = CreateMap(mapId, 64);
            var clientMap = CreateMap(mapId, 64);
            var posSector0 = new IntVec3(5, 0, 5);

            // Populate 8,250 eligible items inside sector 0 (> 8,192 single-packet cap!)
            Current.Game = CreateGameWithMaps(hostMap);
            for (int i = 0; i < 8250; i++)
                _ = SpawnThing<Thing>(hostMap, _ComplItemDef!, 10000 + i, posSector0, Rot4.North, stackCount: 50, hp: 100);

            Current.Game = CreateGameWithMaps(clientMap);
            for (int i = 0; i < 8249; i++)
            {
                int sc = i == 8240 ? 10 : 50; // Drift on #18240
                _ = SpawnThing<Thing>(clientMap, _ComplItemDef!, 10000 + i, posSector0, Rot4.North, stackCount: sc, hp: 100);
            }
            // #18249 is missing on Client!

            var clientToHostFrames = new List<byte[]>();
            var probe = new SectorProbeRequest(701, 5, mapId, 0, RequiredStateSeq: 10, IsReverify: false);
            bool probeHandled = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                probe,
                nowMs: 1000,
                clientWorldRevision: 5,
                clientAppliedStateSeq: 10,
                isInspectSuppressed: null,
                sendToHost: (pt, bytes) =>
                {
                    Check(pt == PacketType.StateIntegritySync, "steady chunked report must use StateIntegritySync");
                    clientToHostFrames.Add(bytes);
                    return true;
                });
            Check(probeHandled && clientToHostFrames.Count == 3,
                $"8,249 entities in sector 0 must auto-partition into 3 DigestReportChunk pages, got {clientToHostFrames.Count}");

            // Deliver out-of-order (2, 0, 1) to Host steady-state handler
            Current.Game = CreateGameWithMaps(hostMap);
            byte[]? repairBatchWire = null;
            int[] order = [2, 0, 1];
            for (int idx = 0; idx < order.Length; idx++)
            {
                bool ok = MirrorSyncRuntime.ProcessSteadyStateIntegrityPayloadOnHost(
                    peerId: 2,
                    clientToHostFrames[order[idx]],
                    hostEpoch: 701,
                    worldRev: 5,
                    currentHostStateSeq: 12,
                    nowMs: 1100,
                    sendToPeer: (_, pt, bytes) =>
                    {
                        if (pt == PacketType.StateIntegritySync)
                            repairBatchWire = bytes;
                        return true;
                    },
                    triggerFullSnapshotFallback: (_, reason) => throw new InvalidOperationException("Unexpected fallback: " + reason));
                Check(ok, $"Host steady-state chunk #{order[idx]} processing must succeed");
            }
            TargetedRepairBatch? repairBatch = null;
            Check(repairBatchWire != null && TargetedIntegrityRepairer.TryDecodeRepairBatch(repairBatchWire, out repairBatch) && repairBatch != null,
                "Host must emit a valid RepairBatch after reassembling >8,192 steady-state sector chunks");
            Check(repairBatch!.Operations.Count == 2, $"RepairBatch must contain 2 ops (#18240 & #18249), got {repairBatch.Operations.Count}");

            // Guard check: a stale IsReverify report from an older WorldRevision (rev=4 != 5) MUST NOT increment RepairsConverged or clear retry counts!
            var staleReverifyWire = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(701, 4, mapId, 0, 12, IsReverify: true, Array.Empty<EntityIntegrityDigest>()));
            bool staleAccepted = MirrorSyncRuntime.ProcessSteadyStateIntegrityPayloadOnHost(
                peerId: 2,
                staleReverifyWire,
                hostEpoch: 701,
                worldRev: 5,
                currentHostStateSeq: 12,
                nowMs: 1150,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: static (_, _) => { });
            Check(!staleAccepted && TargetedIntegrityRepairer.Shared.RepairsConverged == 0,
                "Incomparable WorldRevision IsReverify report must be rejected without incrementing RepairsConverged");

            // Apply repair batch on Client -> Client emits paged IsReverify chunks -> Host converges!
            Current.Game = CreateGameWithMaps(clientMap);
            var reverifyFrames = new List<byte[]>();
            long clientSeq = 10;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                    repairBatch,
                    expectedEpoch: 701,
                    clientWorldRevision: 5,
                    ref clientSeq,
                    sendReverifyToHost: (_, bytes) => { reverifyFrames.Add(bytes); return true; }) &&
                  reverifyFrames.Count == 3,
                $"Post-repair Reverify on 8,250 entities must also emit 3 chunks, got {reverifyFrames.Count}");

            Current.Game = CreateGameWithMaps(hostMap);
            for (int i = 0; i < reverifyFrames.Count; i++)
            {
                Check(MirrorSyncRuntime.ProcessSteadyStateIntegrityPayloadOnHost(
                        peerId: 2,
                        reverifyFrames[i],
                        hostEpoch: 701,
                        worldRev: 5,
                        currentHostStateSeq: 12,
                        nowMs: 1200,
                        sendToPeer: static (_, _, _) => true,
                        triggerFullSnapshotFallback: static (_, _) => { }),
                    "Host must accept post-repair chunked Reverify");
            }
            Check(TargetedIntegrityRepairer.Shared.RepairsConverged == 1,
                "Chunked steady-state post-repair Reverify must converge cleanly to 0 diffs");
        }
        finally
        {
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyMultiMapRoundRobinProbing()
    {
        var prevGame = Current.Game;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            var mapMain = CreateMap(5201, 64);
            var mapOdyssey = CreateMap(5202, 64);
            var mapPocket = CreateMap(5203, 64);
            Current.Game = CreateGameWithMaps(mapMain, mapOdyssey, mapPocket);
            Current.Game.currentMapIndex = 0; // Host camera stays pinned on mapMain (5201)!

            var peer = new AuthenticatedPeer(1, Guid.NewGuid(), "ClientA", 0, Guid.NewGuid());
            var probedMaps = new List<int>();
            for (int step = 0; step < 6; step++)
            {
                SectorIntegrityReconciler.Shared.TickHostProbes(
                    nowMs: 10_000 + step * 1_100,
                    hostEpoch: 702,
                    worldRevision: 1,
                    currentStateSeq: 5,
                    readyPeers: [peer],
                    sendToPeer: (_, _, wire) =>
                    {
                        if (SectorIntegrityReconciler.TryDecodeProbeRequest(wire, out var req) && req != null)
                            probedMaps.Add(req.MapId);
                        return true;
                    });
            }

            Check(probedMaps.SequenceEqual([5201, 5202, 5203, 5201, 5202, 5203]),
                $"TickHostProbes must round-robin across all live maps even when Host camera stays on map 5201, got [{string.Join(",", probedMaps)}]");
        }
        finally
        {
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
        }
    }

    private static void VerifyStaticRelocationAndComplessItems()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        var harmony = new Harmony("rimcoop.tests.selfheal.relocate");
        var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))!;
        harmony.Patch(
            initCompsMethod,
            prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;

            int mapId = 5301;
            var hostMap = CreateMap(mapId, 64);
            var clientMap = CreateMap(mapId, 64);

            // Host state:
            // 1. Comp-less silver stack 6001 at (6,0,6) stackCount=75, wild plant 6099 excluded
            // 2. Building 6002 at (8,0,8) Rot4.East (sector 0)
            // 3. Building 6003 at (10,0,10) Rot4.North (sector 0), displaced to sector 1 (24,0,10) on Client!
            Current.Game = CreateGameWithMaps(hostMap);
            _ = SpawnThing<Thing>(hostMap, _ComplItemDef!, 6001, new IntVec3(6, 0, 6), Rot4.North, stackCount: 75, hp: 90);
            var hGrass = SpawnThing<Plant>(hostMap, _PlantExcludedDef!, 6099, new IntVec3(7, 0, 6), Rot4.North);
            Check(!SectorIntegrityReconciler.IsEligibleIntegrityEntity(hGrass),
                $"Wild comp-less Plant must stay excluded (saveComp={hGrass.def?.saveCompressible}, cat={hGrass.def?.category}, comps={hGrass.AllComps?.Count ?? -1}, comp0={hGrass.AllComps?.FirstOrDefault()?.GetType().FullName ?? "null"}, sync={HostSyncPublisher.IsSyncableThing(hGrass)})");
            _ = SpawnThing<Building>(hostMap, _NodeHubDef!, 6002, new IntVec3(8, 0, 8), Rot4.East, stackCount: 1, hp: 100);
            _ = SpawnThing<Building>(hostMap, _NodeHubDef!, 6003, new IntVec3(10, 0, 10), Rot4.North, stackCount: 1, hp: 100);

            Current.Game = CreateGameWithMaps(clientMap);
            var cSilver = SpawnThing<Thing>(clientMap, _ComplItemDef!, 6001, new IntVec3(6, 0, 6), Rot4.North, stackCount: 12, hp: 40);
            _ = SpawnThing<Thing>(clientMap, _ComplItemDef!, 6009, new IntVec3(7, 0, 7), Rot4.North, stackCount: 5, hp: 100); // Extra ghost!
            var cHubSameSector = SpawnThing<Building>(clientMap, _NodeHubDef!, 6002, new IntVec3(12, 0, 11), Rot4.South, stackCount: 1, hp: 100);
            var cHubCrossSector = SpawnThing<Building>(clientMap, _NodeHubDef!, 6003, new IntVec3(24, 0, 10), Rot4.West, stackCount: 1, hp: 100);

            // Probe Sector 1 first (where 6003 was wrongly displaced on Client!) -> must detect cross-sector static displacement!
            var sec1Digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sectorIndex: 1);
            Current.Game = CreateGameWithMaps(hostMap);
            var sec1Eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(703, 1, mapId, 1, 20, false, sec1Digests),
                703, 1);
            Check(sec1Eval.Diffs.Count == 1 && sec1Eval.Diffs[0].ThingId == 6003,
                "Probing sector 1 must flag cross-sector displaced static building 6003");

            byte[]? sec1RepairWire = null;
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                1, hostMap, new SectorDigestReport(703, 1, mapId, 1, 20, false, sec1Digests), sec1Eval.Diffs,
                703, 1, 20, 1000,
                (_, _, w) => { sec1RepairWire = w; return true; },
                static (_, _) => { }) && sec1RepairWire != null,
                "Host must emit relocation repair batch for cross-sector displaced building 6003");

            Current.Game = CreateGameWithMaps(clientMap);
            TargetedIntegrityRepairer.TryDecodeRepairBatch(sec1RepairWire, out var sec1Batch);
            long seq = 20;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(sec1Batch!, 703, 1, ref seq),
                "Client must apply cross-sector relocation repair batch");
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 6003), cHubCrossSector) &&
                  cHubCrossSector.Position == new IntVec3(10, 0, 10) &&
                  cHubCrossSector.Rotation == Rot4.North &&
                  !clientMap.thingGrid.ThingsListAt(new IntVec3(24, 0, 10)).Contains(cHubCrossSector) &&
                  clientMap.thingGrid.ThingsListAt(new IntVec3(10, 0, 10)).Contains(cHubCrossSector),
                "Cross-sector static building 6003 must relocate in place on ThingGrid back to (10,0,10) North");

            // Now probe Sector 0 -> repairs comp-less silver 6001 (stackCount+HP), removes ghost 6009, and relocates 6002 in place!
            var sec0Digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sectorIndex: 0);
            Current.Game = CreateGameWithMaps(hostMap);
            var sec0Eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(703, 1, mapId, 0, 21, false, sec0Digests),
                703, 1);
            byte[]? sec0RepairWire = null;
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                1, hostMap, new SectorDigestReport(703, 1, mapId, 0, 21, false, sec0Digests), sec0Eval.Diffs,
                703, 1, 21, 2000,
                (_, _, w) => { sec0RepairWire = w; return true; },
                static (_, _) => { }) && sec0RepairWire != null,
                "Host must emit sector 0 repair batch for comp-less item stack, ghost item, and misplaced building");

            Current.Game = CreateGameWithMaps(clientMap);
            TargetedIntegrityRepairer.TryDecodeRepairBatch(sec0RepairWire, out var sec0Batch);
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(sec0Batch!, 703, 1, ref seq),
                "Client must apply sector 0 repair batch");
            Check(cSilver.stackCount == 75 && cSilver.HitPoints == 90,
                $"Comp-less silver stack must converge to stack=75, hp=90 (got stack={cSilver.stackCount}, hp={cSilver.HitPoints})");
            Check(EntityLookup.FindThingOnMap(clientMap, 6009) == null, "Extra ghost comp-less item 6009 must be despawned");
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 6002), cHubSameSector) &&
                  cHubSameSector.Position == new IntVec3(8, 0, 8) &&
                  cHubSameSector.Rotation == Rot4.East &&
                  !clientMap.thingGrid.ThingsListAt(new IntVec3(12, 0, 11)).Contains(cHubSameSector) &&
                  clientMap.thingGrid.ThingsListAt(new IntVec3(8, 0, 8)).Contains(cHubSameSector),
                "Same-sector misplaced building 6002 must relocate in place on ThingGrid to (8,0,8) East");

            // Full-map reverify -> 0 diffs!
            var finalDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            Current.Game = CreateGameWithMaps(hostMap);
            var finalEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(703, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 22, true, finalDigests),
                703, 1);
            Check(finalEval.Status == DigestReportEvaluationStatus.ValidMatch && finalEval.Diffs.Count == 0,
                "Full map must converge to 0 diffs after relocation and comp-less item repairs");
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

    private static void VerifyDeepContainerHashesAndCollectionDeps()
    {
        var prevGame = Current.Game;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 5401;
            var hostMap = CreateMap(mapId, 64);
            var clientMap = CreateMap(mapId, 64);

            // Host:
            // - Pawn 7001 holding enchanted sword 7002 (HP=100, EnchantTier=5)
            // - Crate 7003 holding enchanted sword 7004 (HP=95, EnchantTier=3)
            // - Hub 7005 in sector 0 (5,0,5) with LinkedNodes=[TargetNode 7006 in sector 15 (55,0,55)]
            Current.Game = CreateGameWithMaps(hostMap);
            var hPawn = SpawnPawn(hostMap, 7001, new IntVec3(5, 0, 5));
            var hSword = MakeUnspawnedEnchantedGear(7002, hp: 100, enchantTier: 5);
            AddHeldItemDirect(hPawn.inventory.innerContainer, hSword);

            var hCrate = SpawnThing<SimpleHolderBuilding>(hostMap, _HolderCrateDef!, 7003, new IntVec3(6, 0, 5), Rot4.North);
            var hCrateSword = MakeUnspawnedEnchantedGear(7004, hp: 95, enchantTier: 3);
            AddHeldItemDirect(hCrate.Inner, hCrateSword);

            var hHub = SpawnThing<Building>(hostMap, _NodeHubDef!, 7005, new IntVec3(7, 0, 5), Rot4.North);
            var hRemoteTarget = SpawnThing<Building>(hostMap, _NodeHubDef!, 7006, new IntVec3(55, 0, 55), Rot4.North); // Sector 15!
            hHub.GetComp<NodeClusterComp>()!.LinkedNodes.Add(hRemoteTarget);

            // Client:
            // - Pawn 7001 has same sword ID 7002 & stackCount=1, BUT drifted HP=30 and EnchantTier=1!
            // - Crate 7003 has same sword ID 7004 & stackCount=1, BUT drifted EnchantTier=0!
            // - Hub 7005 in sector 0 has empty LinkedNodes, and remote target 7006 in sector 15 is NOT YET SPAWNED on Client!
            Current.Game = CreateGameWithMaps(clientMap);
            var cPawn = SpawnPawn(clientMap, 7001, new IntVec3(5, 0, 5));
            var cSword = MakeUnspawnedEnchantedGear(7002, hp: 30, enchantTier: 1);
            AddHeldItemDirect(cPawn.inventory.innerContainer, cSword);

            var cCrate = SpawnThing<SimpleHolderBuilding>(clientMap, _HolderCrateDef!, 7003, new IntVec3(6, 0, 5), Rot4.North);
            var cCrateSword = MakeUnspawnedEnchantedGear(7004, hp: 95, enchantTier: 0);
            AddHeldItemDirect(cCrate.Inner, cCrateSword);

            _ = SpawnThing<Building>(clientMap, _NodeHubDef!, 7005, new IntVec3(7, 0, 5), Rot4.North);

            // Probe sector 0 ONLY!
            var sec0Digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sectorIndex: 0);
            Current.Game = CreateGameWithMaps(hostMap);
            var eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(704, 1, mapId, 0, 30, false, sec0Digests),
                704, 1);

            Check(eval.Diffs.Any(d => d.ThingId == 7001 && (d.Flags & IntegrityMismatchFlags.PawnHoldingDrift) != 0),
                "Deep container digest must flag PawnHoldingDrift when held weapon HP/ThingComp drifts");
            Check(eval.Diffs.Any(d => d.ThingId == 7003 && (d.Flags & IntegrityMismatchFlags.ReferenceDrift) != 0),
                "Deep container digest must flag Building IThingHolder drift when stored item ThingComp drifts");
            Check(eval.Diffs.Any(d => d.ThingId == 7005 && (d.Flags & IntegrityMismatchFlags.ReferenceDrift) != 0),
                "Hub 7005 must flag ReferenceDrift for missing LinkedNodes[0]");

            byte[]? repairWire = null;
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                1, hostMap, new SectorDigestReport(704, 1, mapId, 0, 30, false, sec0Digests), eval.Diffs,
                704, 1, 30, 1000,
                (_, _, w) => { repairWire = w; return true; },
                static (_, _) => { }) && repairWire != null,
                "Host must build repair batch including cross-sector List<Thing> dependency 7006");

            TargetedIntegrityRepairer.TryDecodeRepairBatch(repairWire, out var batch);
            Check(batch!.Operations.Any(o => o.ThingId == 7006),
                "EnumerateDirectThingDependencies must expand List<Thing> and pre-schedule cross-sector target 7006");

            Current.Game = CreateGameWithMaps(clientMap);
            long seq = 30;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(batch, 704, 1, ref seq),
                "Client must apply deep-container and cross-sector List<Thing> repair batch in 1 pass");

            var repairedPawnSword = cPawn.inventory.innerContainer[0] as ThingWithComps;
            Check(repairedPawnSword != null && repairedPawnSword.HitPoints == 100 && repairedPawnSword.GetComp<GearEnchantComp>()?.EnchantTier == 5,
                "Pawn held weapon HP and mod ThingComp must converge to 100 / tier 5");
            var repairedCrate = EntityLookup.FindThingOnMap(clientMap, 7003) as SimpleHolderBuilding;
            var repairedCrateSword = repairedCrate?.Inner[0] as ThingWithComps;
            Check(repairedCrateSword != null && repairedCrateSword.GetComp<GearEnchantComp>()?.EnchantTier == 3,
                "Crate held weapon mod ThingComp must converge to tier 3");
            var repairedHub = EntityLookup.FindThingOnMap(clientMap, 7005) as Building;
            var spawnedRemoteTarget = EntityLookup.FindThingOnMap(clientMap, 7006);
            Check(spawnedRemoteTarget != null &&
                  repairedHub?.GetComp<NodeClusterComp>()?.LinkedNodes.Count == 1 &&
                  ReferenceEquals(repairedHub.GetComp<NodeClusterComp>()!.LinkedNodes[0], spawnedRemoteTarget),
                "List<Thing> cross-sector dependency 7006 must spawn and bind on pass 1");
        }
        finally
        {
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyMapSubstateAndSectorGridSelfHealing()
    {
        var prevGame = Current.Game;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();

            int mapId = 5501;
            var hostMap = CreateMap(mapId, 64, withGridsAndZones: true);
            var clientMap = CreateMap(mapId, 64, withGridsAndZones: true);

            // Authoritative Host terrain, roof, and stockpile zone in sector 0 (0..15, 0..15)
            Current.Game = CreateGameWithMaps(hostMap);
            var hostTop = (TerrainDef[])typeof(TerrainGrid).GetField("topGrid", All)!.GetValue(hostMap.terrainGrid)!;
            var hostRoof = (RoofDef?[])typeof(RoofGrid).GetField("roofGrid", All)!.GetValue(hostMap.roofGrid)!;
            hostTop[hostMap.cellIndices.CellToIndex(2, 2)] = _StoneTileTerrain!;
            hostTop[hostMap.cellIndices.CellToIndex(3, 2)] = _StoneTileTerrain!;
            hostRoof[hostMap.cellIndices.CellToIndex(2, 2)] = _ConstructedRoof!;

            var hZone = Bare<Zone_Stockpile>();
            hZone.ID = 91;
            hZone.label = "MainStockpile";
            hZone.zoneManager = hostMap.zoneManager;
            hZone.cells = new List<IntVec3> { new(4, 0, 4), new(5, 0, 4) };
            hZone.settings = new StorageSettings();
            hostMap.zoneManager.AllZones.Add(hZone);

            // Drifted Client: (2,2) & (3,2) left as Dirt with null roof, and (14,14) has ghost roof; stockpile missing cell (5,0,4)!
            Current.Game = CreateGameWithMaps(clientMap);
            var clientTop = (TerrainDef[])typeof(TerrainGrid).GetField("topGrid", All)!.GetValue(clientMap.terrainGrid)!;
            var clientRoof = (RoofDef?[])typeof(RoofGrid).GetField("roofGrid", All)!.GetValue(clientMap.roofGrid)!;
            clientRoof[clientMap.cellIndices.CellToIndex(14, 14)] = _ConstructedRoof!;

            var cZone = Bare<Zone_Stockpile>();
            cZone.ID = 91;
            cZone.label = "MainStockpile";
            cZone.zoneManager = clientMap.zoneManager;
            cZone.cells = new List<IntVec3> { new(4, 0, 4) }; // Missing (5,0,4)!
            cZone.settings = new StorageSettings();
            clientMap.zoneManager.AllZones.Add(cZone);

            byte[]? substateReportWire = null;
            Check(SectorIntegrityReconciler.Shared.TrySendClientSubstateDigest(
                    clientMap,
                    hostEpoch: 705,
                    clientWorldRevision: 1,
                    sectorIndex: 0,
                    clientAppliedStateSeq: 15,
                    sendToHost: (_, w) => { substateReportWire = w; return true; }) &&
                  substateReportWire != null,
                "Client must emit SubstateDigestReport for sector 0");

            Current.Game = CreateGameWithMaps(hostMap);
            var repairsToClient = new List<(PacketType Type, byte[] Payload)>();
            bool repaired = MirrorSyncRuntime.ProcessSteadyStateIntegrityPayloadOnHost(
                peerId: 1,
                substateReportWire,
                hostEpoch: 705,
                worldRev: 1,
                currentHostStateSeq: 15,
                nowMs: 1000,
                sendToPeer: (_, pt, bytes) => { repairsToClient.Add((pt, bytes)); return true; },
                triggerFullSnapshotFallback: static (_, _) => { });

            Check(repaired &&
                  repairsToClient.Any(p => p.Type == PacketType.GridDelta) &&
                  repairsToClient.Any(p => p.Type == PacketType.MapSubstateScribe),
                "Host must emit targeted GridDelta and MapSubstateScribe(Zones) repairs on substate digest mismatch");
            // Micro-tile narrowing: 64x64 map -> sector 0 is 16x16=256 cells, 4x4 micro-tiles = 16 cells per micro-tile.
            // Only 1 terrain micro-tile (16 cells) + 2 roof micro-tiles (32 cells) should be emitted (<< 256 full sector cells!).
            Check(SectorIntegrityRepairCountBounded(SectorIntegrityReconciler.Shared.SubstateGridCellsRepaired),
                $"Micro-tile narrowing must emit far fewer cells than full 256-cell sector, got {SectorIntegrityReconciler.Shared.SubstateGridCellsRepaired}");

            // Apply GridDelta & Zones repair on Client and confirm 0 mismatches on re-check!
            Current.Game = CreateGameWithMaps(clientMap);
            foreach (var (pt, bytes) in repairsToClient)
            {
                if (pt == PacketType.GridDelta && SyncWireCodec.TryDecodeGridDeltaBatch(bytes, out var gMsg) && gMsg != null)
                {
                    foreach (var c in gMsg.Changes)
                    {
                        int idx = clientMap.cellIndices.CellToIndex(c.X, c.Z);
                        if (c.Kind == GridDeltaKind.Terrain)
                            clientTop[idx] = DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName)!;
                        else if (c.Kind == GridDeltaKind.Roof)
                            clientRoof[idx] = string.IsNullOrEmpty(c.DefName) ? null : DefDatabase<RoofDef>.GetNamedSilentFail(c.DefName);
                    }
                }
                else if (pt == PacketType.MapSubstateScribe && SyncWireCodec.TryDecodeMapSubstateScribe(bytes, out var sMsg) && sMsg != null && sMsg.Kind == MapSubstateKind.Zones)
                {
                    Check(ThingScribeSerializer.TryRefreshZoneManagerInPlace(clientMap.zoneManager, sMsg.XmlPayload, clientMap),
                        "Client ZoneManager must refresh in place from repair MapSubstateScribe");
                }
            }

            Check(clientTop[clientMap.cellIndices.CellToIndex(2, 2)] == _StoneTileTerrain &&
                  clientTop[clientMap.cellIndices.CellToIndex(3, 2)] == _StoneTileTerrain &&
                  clientRoof[clientMap.cellIndices.CellToIndex(2, 2)] == _ConstructedRoof &&
                  clientRoof[clientMap.cellIndices.CellToIndex(14, 14)] == null &&
                  clientMap.zoneManager.AllZones.Count == 1 &&
                  clientMap.zoneManager.AllZones[0].cells.Count == 2,
                "Client terrain, roofs, and stockpile zone cells must self-heal to match Host");

            byte[]? verifySubWire = null;
            SectorIntegrityReconciler.Shared.TrySendClientSubstateDigest(
                clientMap, 705, 1, 0, 15, (_, w) => { verifySubWire = w; return true; });
            Current.Game = CreateGameWithMaps(hostMap);
            bool secondRepair = MirrorSyncRuntime.ProcessSteadyStateIntegrityPayloadOnHost(
                1, verifySubWire!, 705, 1, 15, 2000, static (_, _, _) => true, static (_, _) => { });
            Check(!secondRepair, "Converged terrain, roofs, and zones must emit 0 repairs on next substate digest");
        }
        finally
        {
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
        }
    }

    private static bool SectorIntegrityRepairCountBounded(long count) => count is > 0 and <= 96;

    private static void VerifyFaultAutoUnpauseAndLongSessionPrune()
    {
        var prevGame = Current.Game;
        try
        {
            FeatureFaultRegistry.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            var key = new FeatureFaultKey("706", FeatureFaultRole.Host, "sanguodxj.rimcoop", "ColonyStateSync", "TogglePower", "host-exec")
                { MapId = 5601, TargetId = 9001 };
            FeatureFaultRegistry.Shared.ReportFailure(key, "Transient exception", nowMs: 1_000, FeatureFaultOperation.MayHaveExecuted,
                requiredStateSeq: 10);

            // Even after backoff (1_000 + 1_000 = 2_000ms) has elapsed at nowMs=5_000, MayHaveExecuted remains Paused until authoritative reconciliation!
            var preAction = FeatureFaultRegistry.Shared.Evaluate(key, nowMs: 5_000, FeatureFaultOperation.DefinitelyNotExecuted, out bool reqRec);
            Check(preAction == FeatureIsolationAction.Paused && reqRec,
                "MayHaveExecuted fault must remain Paused until authoritative reconciliation converges");

            // Authoritative 0-diff Reverify on Host at nowMs=5_000 unpauses the fault automatically!
            var liveMap = CreateMap(5601, 32);
            Current.Game = CreateGameWithMaps(liveMap);
            var liveItem = SpawnThing<Thing>(liveMap, _ComplItemDef!, 9001, new IntVec3(4, 0, 4), Rot4.North);

            var unrelated = new SectorDigestReport(706, 1, 5601, 1, 10, true, Array.Empty<EntityIntegrityDigest>());
            TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(1, liveMap, unrelated,
                Array.Empty<EntityIntegrityDiff>(), 706, 1, 10, 5000, static (_, _, _) => true, static (_, _) => { });
            Check(FeatureFaultRegistry.Shared.ActiveIsolatedCount(5000) == 1 &&
                FeatureFaultRegistry.Shared.Evaluate(key, 5000, FeatureFaultOperation.DefinitelyNotExecuted, out _) == FeatureIsolationAction.Paused,
                "An unrelated empty sector must not clear an uncertain action after cooldown");
            var stale = unrelated with { SectorIndex = 0, AppliedStateSeq = 9,
                Entities = [SectorIntegrityReconciler.BuildEntityDigest(liveItem)] };
            TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(1, liveMap, stale,
                Array.Empty<EntityIntegrityDiff>(), 706, 1, 10, 5000, static (_, _, _) => true, static (_, _) => { });
            Check(FeatureFaultRegistry.Shared.ActiveIsolatedCount(5000) == 1, "Pre-failure report unlocked an action");
            TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 1,
                liveMap,
                new SectorDigestReport(706, 1, 5601, 0, 10, IsReverify: true, [SectorIntegrityReconciler.BuildEntityDigest(liveItem)]),
                Array.Empty<EntityIntegrityDiff>(),
                hostEpoch: 706,
                worldRevision: 1,
                currentStateSeq: 10,
                nowMs: 5_000,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: static (_, _) => { });

            var postAction = FeatureFaultRegistry.Shared.Evaluate(key, nowMs: 5_010, FeatureFaultOperation.DefinitelyNotExecuted, out bool postRec);
            Check(postAction == FeatureIsolationAction.Allowed && !postRec,
                "MayHaveExecuted fault must auto-unpause after authoritative reconciliation converges post-cooldown");

            // Verify PruneStaleEntries reclaims dead maps & destroyed ThingIds while keeping live entries
            TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(mapId: 9999, thingId: 111, stateSeq: 5); // Dead map
            TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(mapId: 5601, thingId: 9998, stateSeq: 6); // Destroyed thing on live map
            TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(mapId: 5601, thingId: liveItem.thingIDNumber, stateSeq: 7); // Live thing

            int pruned = TargetedIntegrityRepairer.Shared.PruneStaleEntries(nowMs: 20_000, activeMaps: [liveMap]);
            Check(pruned >= 2 &&
                  TargetedIntegrityRepairer.Shared.GetClientEntitySequence(9999, 111) == 0 &&
                  TargetedIntegrityRepairer.Shared.GetClientEntitySequence(5601, 9998) == 0 &&
                  TargetedIntegrityRepairer.Shared.GetClientEntitySequence(5601, liveItem.thingIDNumber) == 7,
                "PruneStaleEntries must reclaim dead map and destroyed ThingId entries while preserving live entities");
        }
        finally
        {
            Current.Game = prevGame;
            FeatureFaultRegistry.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyT7_05aTwoSidedFirstFieldDiff()
    {
        var prevGame = Current.Game;
        try
        {
            var multiDef = GetOrAddThingDef(
                "SelfHeal_MultiFieldBuilding",
                typeof(Building),
                ThingCategory.Building,
                new List<CompProperties> { new MultiFieldDiffCompProps() },
                stackLimit: 1,
                useHp: true,
                saveCompressible: false);

            var hostMap = CreateMap(5701, 32);
            var clientMap = CreateMap(5701, 32);
            Current.Game = CreateGameWithMaps(hostMap);
            var hostThing = SpawnThing<Building>(hostMap, multiDef, 9101, new IntVec3(5, 0, 5), Rot4.North);
            var hComp = hostThing.GetComp<MultiFieldDiffComp>()!;
            hComp.AlphaValue = 10;
            hComp.MiddleList = new List<int> { 1, 2, 3 };
            hComp.ZuluValue = 99;

            Current.Game = CreateGameWithMaps(clientMap);
            var clientThing = SpawnThing<Building>(clientMap, multiDef, 9101, new IntVec3(5, 0, 5), Rot4.North);
            var cComp = clientThing.GetComp<MultiFieldDiffComp>()!;
            cComp.AlphaValue = 10;
            cComp.MiddleList = new List<int> { 1, 2, 3 }; // Distinct list instance, identical values
            cComp.ZuluValue = 42; // Only last field differs

            string twoSided = TargetedIntegrityRepairer.DescribeDriftFieldEvidence(
                hostThing, clientThing, nonCoreOnly: false, out bool isVerifiedDiff);
            Check(isVerifiedDiff, "Two-sided diff with identical first/middle fields and differing last field must report verified diff");
            Check(twoSided.StartsWith("firstDiff=", StringComparison.Ordinal) &&
                  twoSided.Contains("MultiFieldDiffComp.ZuluValue: host=99 vs client=42", StringComparison.Ordinal) &&
                  !twoSided.Contains("AlphaValue", StringComparison.Ordinal) &&
                  !twoSided.Contains("MiddleList", StringComparison.Ordinal),
                $"Expected exact first real diff on ZuluValue, got: {twoSided}");

            string hostOnly = TargetedIntegrityRepairer.DescribeDriftFieldEvidence(
                hostThing, clientThing: null, nonCoreOnly: false, out bool isHostOnlyVerified);
            Check(!isHostOnlyVerified &&
                  hostOnly.StartsWith("hostSampleField=", StringComparison.Ordinal) &&
                  !hostOnly.Contains("firstDiff=", StringComparison.Ordinal) &&
                  !hostOnly.Contains("firstField=", StringComparison.Ordinal),
                $"Host-only diagnostic must label ONLY hostSampleField=, got: {hostOnly}");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyT7_05bRetryCounterSeparation()
    {
        var prevGame = Current.Game;
        try
        {
            TargetedIntegrityRepairer.Shared.Reset();
            var hostMap = CreateMap(5702, 32);
            Current.Game = CreateGameWithMaps(hostMap);
            var entity = SpawnThing<Building>(hostMap, _NodeHubDef!, 9201, new IntVec3(6, 0, 6), Rot4.North);
            var missingDiff = new List<EntityIntegrityDiff>
            {
                new(entity.thingIDNumber, entity.def.defName, IntegrityMismatchFlags.MissingOnClient, entity)
            };
            var report = new SectorDigestReport(750, 1, 5702, 0, 10, IsReverify: false, Array.Empty<EntityIntegrityDigest>());
            int fallbackCalls = 0;

            // 1. StaleSequence must NOT consume retry budget or trigger fallback
            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(11, 5702, entity.thingIDNumber, RepairRetrySkipReason.StaleSequence);
            Check(TargetedIntegrityRepairer.Shared.RetryStaleSeqSkipped == 1 &&
                  TargetedIntegrityRepairer.Shared.RetrySendOrApplyFailures == 0 &&
                  TargetedIntegrityRepairer.Shared.RetryPendingDependencies == 0 &&
                  TargetedIntegrityRepairer.Shared.RetryGenuineReverifyMismatches == 0 &&
                  TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 0,
                "StaleSequence must only increment RetryStaleSeqSkipped without consuming retry budget");

            // Sending while held for StaleSequence must also NOT bump retry count or trigger fallback
            bool staleHeldSent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, missingDiff, 750, 1, 11, nowMs: 1_000,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (_, _) => fallbackCalls++);
            Check(staleHeldSent && fallbackCalls == 0 &&
                  TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 0 &&
                  TargetedIntegrityRepairer.Shared.RetryGenuineReverifyMismatches == 0,
                "Stale-seq held entity must not consume retry budget when HandleEvaluatedDiffsOnHost runs");

            // 2. SendOrApplyFailure (send queue reject) must NOT consume retry budget or trigger fallback
            bool sendRejected = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, missingDiff, 750, 1, 12, nowMs: 2_000,
                sendToPeer: static (_, _, _) => false,
                triggerFullSnapshotFallback: (_, _) => fallbackCalls++);
            Check(!sendRejected && fallbackCalls == 0 &&
                  TargetedIntegrityRepairer.Shared.RetrySendOrApplyFailures == 1 &&
                  TargetedIntegrityRepairer.Shared.QueueRejections == 1 &&
                  TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 0,
                "Send failure must increment RetrySendOrApplyFailures/QueueRejections without consuming retry budget");

            // 3. PendingDependency must NOT consume retry budget or trigger fallback
            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(11, 5702, entity.thingIDNumber, RepairRetrySkipReason.PendingDependency);
            bool depHeldSent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, missingDiff, 750, 1, 13, nowMs: 3_000,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (_, _) => fallbackCalls++);
            Check(depHeldSent && fallbackCalls == 0 &&
                  TargetedIntegrityRepairer.Shared.RetryPendingDependencies == 1 &&
                  TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 0 &&
                  TargetedIntegrityRepairer.Shared.RetryGenuineReverifyMismatches == 0,
                "PendingDependency must only increment RetryPendingDependencies without consuming retry budget");

            // 4. Genuine ReverifyMismatch consumes retry budget 1 -> 2 -> exhausted (fallback on 3rd check)
            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(11, 5702, entity.thingIDNumber, RepairRetrySkipReason.ReverifyMismatch);
            Check(TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 1 &&
                  TargetedIntegrityRepairer.Shared.RetryGenuineReverifyMismatches == 1,
                "First genuine reverify mismatch must set retry count to 1");

            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(11, 5702, entity.thingIDNumber, RepairRetrySkipReason.ReverifyMismatch);
            Check(TargetedIntegrityRepairer.Shared.GetEntityRetryCount(11, 5702, entity.thingIDNumber) == 2 &&
                  TargetedIntegrityRepairer.Shared.RetryGenuineReverifyMismatches == 2,
                "Second genuine reverify mismatch must set retry count to 2");

            bool exhausted = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report with { IsReverify = true }, missingDiff, 750, 1, 14, nowMs: 4_000,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (_, _) => fallbackCalls++);
            Check(!exhausted && fallbackCalls == 1 &&
                  TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered == 1,
                "Third attempt after 2 genuine reverify mismatches must exhaust retry budget and trigger fallback");
        }
        finally
        {
            Current.Game = prevGame;
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyT7_05cSingleClientFallbackIsolation()
    {
        var prevGame = Current.Game;
        try
        {
            TargetedIntegrityRepairer.Shared.Reset();
            var hostMap = CreateMap(5703, 32);
            Current.Game = CreateGameWithMaps(hostMap);
            var entity = SpawnThing<Building>(hostMap, _NodeHubDef!, 9301, new IntVec3(8, 0, 8), Rot4.North);
            var structuralDiff = new List<EntityIntegrityDiff>
            {
                new(entity.thingIDNumber, entity.def.defName, IntegrityMismatchFlags.MissingOnClient, entity)
            };
            var report = new SectorDigestReport(760, 1, 5703, 0, 20, IsReverify: false, Array.Empty<EntityIntegrityDigest>());
            var fallbackPeers = new List<int>();
            var repairedPeers = new List<int>();

            // Peer 10 exhausts structural retries (1 -> 2 -> fallback)
            for (int i = 0; i < 3; i++)
            {
                TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                    peerId: 10, hostMap, report with { IsReverify = i > 0 }, structuralDiff, 760, 1, 20 + i, nowMs: 10_000 + i * 1_000,
                    sendToPeer: (pid, _, _) => { repairedPeers.Add(pid); return true; },
                    triggerFullSnapshotFallback: (pid, _) => fallbackPeers.Add(pid));
            }
            Check(fallbackPeers.SequenceEqual([10]) && TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered == 1,
                $"Only failing peer 10 must trigger snapshot fallback, got [{string.Join(",", fallbackPeers)}]");

            // Peer 20 (healthy peer) receives clean targeted repair and reverify convergence without any fallback
            bool healthySent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 20, hostMap, report, structuralDiff, 760, 1, 23, nowMs: 13_000,
                sendToPeer: (pid, _, _) => { repairedPeers.Add(pid); return true; },
                triggerFullSnapshotFallback: (pid, _) => fallbackPeers.Add(pid));
            bool healthyConverged = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 20, hostMap, report with { IsReverify = true, AppliedStateSeq = 23,
                    Entities = [SectorIntegrityReconciler.BuildEntityDigest(entity)] }, Array.Empty<EntityIntegrityDiff>(), 760, 1, 24, nowMs: 13_500,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (pid, _) => fallbackPeers.Add(pid));

            Check(healthySent && healthyConverged &&
                  fallbackPeers.SequenceEqual([10]) &&
                  TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered == 1 &&
                  TargetedIntegrityRepairer.Shared.GetEntityRetryCount(20, 5703, entity.thingIDNumber) == 0 &&
                  repairedPeers.Contains(20),
                "Single-client fallback on peer 10 must not affect healthy peer 20");
        }
        finally
        {
            Current.Game = prevGame;
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }
}
