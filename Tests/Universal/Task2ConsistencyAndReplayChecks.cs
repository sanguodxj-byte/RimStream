using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class Task2ConsistencyAndReplayChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static ThingDef? _beaconDef;
    private static ThingDef? _consoleDef;
    private static ThingDef? _altWallDef;
    private static ThingDef? _silverItemDef;
    private static ThingDef? _humanPawnDef;
    private static HediffDef? _bruiseHediffDef;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Task2 P0 check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    internal static void Run(Action<string, Action> run)
    {
        EnsureDefsRegistered();
        run("T201_ProactiveSectorReconciler_DetectsMissingItem_WrongReference_AndCompValueDrift_WhileUnselected", ProactiveSectorDetection);
        run("T201_ControlGroup_ZeroFalsePositives_OnMovement_Visuals_InFlightSeq_InspectSuppression_AndMapUnload", ControlGroupZeroFalsePositives);
        run("T202_TargetedAutoRepair_DependencyOrder_BystanderIsolation_AndPostRepairConvergence", TargetedAutoRepairAndConvergence);
        run("T202_EdgeGuards_LateRepairDrop_DefReplacement_QueueRejection_AndThrottledSnapshotFallback", TargetedRepairEdgeGuardsAndFallback);
        run("T203_ShortDisconnectDeltaCatchup_FreshStatefulLz4Codec_PostCatchupVerify_AndFallbackGates", ShortDisconnectDeltaReplayAndFallbacks);
        run("T203_StopSessionRejoin_PreservesResumeKeyAndBaseline_AndOnePassCatchupRepairConverges", StopSessionRejoinAndOnePassCatchupRepair);
        run("T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment", UniversalScribeIlExtractionAndMirrorFaultContainment);
        run("T201_R3UniversalConvergence_DynamicComp_CilTickAccumulators_FuelQuantization_ChunkedRepair_And_MirrorMainTabGate", R3UniversalConvergenceChecks);
        Round4RecoveryAndDigestChecks.Run(run);
        Round4RepairAndKeepCompsChecks.Run(run);
        ArchRevLiveFollowupChecks.Run(run);
        SelfHealingOptimizationChecks.Run(run);
    }

    public sealed class Task2ProbeCompProps : CompProperties
    {
        public Task2ProbeCompProps()
        {
            compClass = typeof(Task2ProbeBuildingComp);
        }
    }

    public sealed class Task2ProbeBuildingComp : ThingComp
    {
        public int ChargeLevel;
        public string ModeTag = "idle";
        public Thing? LinkedBeacon;

        // Pure visual / local UI / unsaved / lifespan-timestamp fields that T2-01 MUST exclude from integrity hashing
        public float animPhase;
        public float scrollPosition;
        public string searchFilterText = string.Empty;
        public int cachedOverlaySignature;
        [Unsaved(false)]
        public int unsavedRuntimeCounter;
        public int nextSpawnTimestamp;
        public int age;
        // Unpersisted runtime scratch fields without [Unsaved] or "cache"/"tick" naming (common across 570+ Workshop mods)
        public int unpersistedPulseScratch;
        public Thing? unpersistedRuntimeTarget;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref ChargeLevel, "chargeLevel", 0);
            Scribe_Values.Look(ref ModeTag, "modeTag", "idle");
            Scribe_References.Look(ref LinkedBeacon, "linkedBeacon");
        }
    }

    private static void EnsureDefsRegistered()
    {
        if (_beaconDef != null) return;

        _beaconDef = GetOrAddThingDef("Task2_BeaconBuilding", typeof(Building), ThingCategory.Building, null);
        _consoleDef = GetOrAddThingDef(
            "Task2_ConsoleBuilding",
            typeof(Building),
            ThingCategory.Building,
            new List<CompProperties> { new Task2ProbeCompProps() });
        _altWallDef = GetOrAddThingDef("Task2_AltWallBuilding", typeof(Building), ThingCategory.Building, null);
        _silverItemDef = GetOrAddThingDef("Task2_SupplyItem", typeof(ThingWithComps), ThingCategory.Item, null);
        _silverItemDef.stackLimit = 500;
        _humanPawnDef = GetOrAddThingDef("Task2_SyntheticPawn", typeof(Pawn), ThingCategory.Pawn, null);
        _humanPawnDef.race = new RaceProperties { intelligence = Intelligence.Humanlike };

        _bruiseHediffDef = DefDatabase<HediffDef>.GetNamedSilentFail("Task2_TestBruise");
        if (_bruiseHediffDef == null)
        {
            _bruiseHediffDef = new HediffDef
            {
                defName = "Task2_TestBruise",
                label = "test bruise",
                hediffClass = typeof(HediffWithComps),
                initialSeverity = 0.25f,
                maxSeverity = 5f
            };
            DefDatabase<HediffDef>.Add(_bruiseHediffDef);
        }
    }

    private static ThingDef GetOrAddThingDef(string defName, Type thingClass, ThingCategory category, List<CompProperties>? comps)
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
            comps = comps ?? new List<CompProperties>()
        };
        typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    private static Map CreateTestMap(int mapId, int size = 200)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo();
        map.info.Size = new IntVec3(size, 1, size);
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", All)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }

    private static void EnsureUniqueIdsManagerOnCurrentGame()
    {
        if (Current.Game == null)
        {
            var g = Bare<Game>();
            g.uniqueIDsManager = new UniqueIDsManager();
            Current.Game = g;
        }
        else if (Current.Game.uniqueIDsManager == null)
        {
            Current.Game.uniqueIDsManager = new UniqueIDsManager();
        }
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

    private static ThingWithComps SpawnSyntheticBuilding(Map map, ThingDef def, int thingId, IntVec3 pos, out Task2ProbeBuildingComp? probeComp)
    {
        EnsureUniqueIdsManagerOnCurrentGame();
        var b = (ThingWithComps)ThingMaker.MakeThing(def);
        b.thingIDNumber = thingId;
        b.HitPoints = 100;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
        b.InitializeComps();
        probeComp = b.GetComp<Task2ProbeBuildingComp>();
        map.listerThings.Add(b);
        return b;
    }

    private static ThingWithComps MakeHeldItem(int thingId, int stackCount)
    {
        EnsureUniqueIdsManagerOnCurrentGame();
        var item = (ThingWithComps)ThingMaker.MakeThing(_silverItemDef!);
        item.thingIDNumber = thingId;
        item.stackCount = stackCount;
        item.HitPoints = 100;
        return item;
    }

    private static Pawn SpawnSyntheticPawn(Map map, int thingId, IntVec3 pos)
    {
        var pawn = Bare<Pawn>();
        pawn.def = _humanPawnDef!;
        pawn.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, pos);
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, new List<ThingComp>());

        pawn.inventory = new Pawn_InventoryTracker(pawn);
        pawn.equipment = new Pawn_EquipmentTracker(pawn);
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        pawn.health = new Pawn_HealthTracker(pawn);
        map.listerThings.Add(pawn);
        if (typeof(MapPawns).GetField("pawnsSpawned", All)?.GetValue(map.mapPawns) is List<Pawn> spawnedList)
            spawnedList.Add(pawn);
        return pawn;
    }

    private static void AddHeldItemDirect(Pawn pawn, Thing item)
    {
        item.holdingOwner = pawn.inventory.innerContainer;
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", All)!.GetValue(pawn.inventory.innerContainer)!).Add(item);
    }

    private static void ClearHeldItemsDirect(Pawn pawn)
    {
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", All)!.GetValue(pawn.inventory.innerContainer)!).Clear();
    }

    private static bool ApplyReplayStateFrameHeadless(Map map, IncomingPacket pkt)
    {
        switch (pkt.Type)
        {
            case PacketType.ThingSpawnScribe:
            {
                if (!SyncWireCodec.TryDecodeThingScribe(pkt.Payload, out var sm) || sm == null) return false;
                if (!ThingScribeSerializer.TryDeserializeThing(sm.XmlPayload, map, out var spawned) || spawned == null) return false;
                spawned.thingIDNumber = sm.ThingId;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(spawned, (sbyte)0);
                typeof(Thing).GetField("positionInt", All)!.SetValue(spawned, new IntVec3(sm.PosX, 0, sm.PosZ));
                map.listerThings.Add(spawned);
                ThingScribeSerializer.RegisterLiveCrossRefObject(spawned);
                return true;
            }
            case PacketType.ThingRefreshScribe:
            {
                if (!SyncWireCodec.TryDecodeThingScribe(pkt.Payload, out var rm) || rm == null) return false;
                var existing = EntityLookup.FindThingOnMap(map, rm.ThingId);
                return existing != null && ThingScribeSerializer.TryRefreshThingInPlace(existing, rm.XmlPayload, map);
            }
            case PacketType.ThingDespawn:
            {
                if (!SyncWireCodec.TryDecodeThingDespawn(pkt.Payload, out var dm)) return false;
                var existing = EntityLookup.FindThingOnMap(map, dm.ThingId);
                if (existing != null)
                {
                    map.listerThings.Remove(existing);
                    typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(existing, (sbyte)-2);
                }
                ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
                return true;
            }
            default:
                return false;
        }
    }

    private static Hediff AddBruiseHediff(Pawn pawn, int loadId, float severity)
    {
        var hd = HediffMaker.MakeHediff(_bruiseHediffDef!, pawn);
        hd.loadID = loadId;
        hd.Severity = severity;
        pawn.health.hediffSet.hediffs.Add(hd);
        return hd;
    }

    private static void ProactiveSectorDetection()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            Current.ProgramState = ProgramState.Playing;

            var hostMap = CreateTestMap(71, 200);
            var clientMap = CreateTestMap(71, 200);
            Current.Game = CreateSingleMapGame(clientMap);

            // Sector (0,0) -> pos (20, 0, 20) => sectorIndex = 0
            var posA = new IntVec3(20, 0, 20);
            int sector0 = SectorIntegrityReconciler.ComputeSectorIndex(hostMap, posA);
            Check(sector0 == 0, $"expected sector 0 for (20,20), got {sector0}");

            var hBeacon = SpawnSyntheticBuilding(hostMap, _beaconDef!, 4001, posA, out _);
            var cBeacon = SpawnSyntheticBuilding(clientMap, _beaconDef!, 4001, posA, out _);
            var hAltBeacon = SpawnSyntheticBuilding(hostMap, _beaconDef!, 4002, posA, out _);
            var cAltBeacon = SpawnSyntheticBuilding(clientMap, _beaconDef!, 4002, posA, out _);

            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 4003, posA, out var hComp);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 4003, posA, out var cComp);
            hComp!.ChargeLevel = 120;
            hComp.ModeTag = "armed";
            hComp.LinkedBeacon = hBeacon;
            cComp!.ChargeLevel = 120;
            cComp.ModeTag = "armed";
            cComp.LinkedBeacon = cBeacon;

            var hPawn = SpawnSyntheticPawn(hostMap, 4010, posA);
            var cPawn = SpawnSyntheticPawn(clientMap, 4010, posA);
            AddHeldItemDirect(hPawn, MakeHeldItem(4020, 25));
            AddHeldItemDirect(cPawn, MakeHeldItem(4020, 25));
            AddBruiseHediff(hPawn, 901, 0.40f);
            var cHediff = AddBruiseHediff(cPawn, 901, 0.40f);

            // Baseline: identical state without selecting targets or opening panels -> 0 diffs
            var baseDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sector0);
            var baseReport = new SectorDigestReport(100, 1, 71, sector0, 50, false, baseDigests);
            Current.Game = CreateSingleMapGame(hostMap);
            var baseDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, baseReport, 100, 1);
            Check(baseDiffs.Count == 0, $"baseline identical sector must report 0 diffs, got {baseDiffs.Count}");

            // Case 1: Missing inventory item on client pawn + missing spawned building on client
            ClearHeldItemsDirect(cPawn);
            clientMap.listerThings.Remove(cAltBeacon);

            // Case 2: Wrong cross-reference on client building component
            cComp.LinkedBeacon = null;

            // Case 3: Component value drift + pawn health severity drift
            cComp.ChargeLevel = 35;
            cHediff.Severity = 1.25f;

            long t0 = Stopwatch.GetTimestamp();
            Current.Game = CreateSingleMapGame(clientMap);
            var driftedDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sector0);
            Check(driftedDigests.Count == 3 && driftedDigests.Select(d => d.ThingId).SequenceEqual([4001, 4003, 4010]),
                $"fixture must capture the surviving 4001, 4003 and 4010 roots, got {string.Join(',', driftedDigests.Select(d => d.ThingId))}");
            byte[] wire = SectorIntegrityReconciler.EncodeDigestReport(new SectorDigestReport(100, 1, 71, sector0, 50, false, driftedDigests));
            Check(SectorIntegrityReconciler.TryDecodeDigestReport(wire, out var decoded) && decoded != null,
                "SectorDigestReport wire roundtrip must succeed");
            Current.Game = CreateSingleMapGame(hostMap);
            var diffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, decoded!, 100, 1);
            double detectMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            Check(diffs.Count == 3, $"expected 3 drifted root entities (4002, 4003, 4010), got {diffs.Count}");
            Check(diffs[0].ThingId == 4002 && diffs[0].Flags == IntegrityMismatchFlags.MissingOnClient,
                $"expected 4002 MissingOnClient, got {diffs[0].Flags}");
            Check(diffs[1].ThingId == 4003 &&
                  (diffs[1].Flags & IntegrityMismatchFlags.ReferenceDrift) != 0 &&
                  (diffs[1].Flags & IntegrityMismatchFlags.ComponentValueDrift) != 0,
                $"expected 4003 ReferenceDrift|ComponentValueDrift, got {diffs[1].Flags}");
            Check(diffs[2].ThingId == 4010 &&
                  (diffs[2].Flags & IntegrityMismatchFlags.PawnHoldingDrift) != 0 &&
                  (diffs[2].Flags & IntegrityMismatchFlags.PawnHealthDrift) != 0,
                $"expected 4010 PawnHoldingDrift|PawnHealthDrift, got {diffs[2].Flags}");
            Check(detectMs < 50.0 && wire.Length < 1024,
                $"sector digest detection must be sub-50ms and compact (<1 KiB), got {detectMs:F3}ms, {wire.Length} B");
        }
        finally
        {
            SectorIntegrityReconciler.Shared.Reset();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static void ControlGroupZeroFalsePositives()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            Current.ProgramState = ProgramState.Playing;

            var hostMap = CreateTestMap(72, 200);
            var clientMap = CreateTestMap(72, 200);
            Current.Game = CreateSingleMapGame(clientMap);

            var posSector0 = new IntVec3(15, 0, 15);
            var posSector1 = new IntVec3(75, 0, 15); // Adjacent sector 1

            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 4101, posSector0, out var hComp);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 4101, posSector0, out var cComp);
            hComp!.ChargeLevel = 80;
            cComp!.ChargeLevel = 80;

            // 1. Mutate local animation / scroll / search / overlay / unsaved / lifespan-timestamp fields massively on client -> 0 false positives
            cComp.animPhase = 3.14159f;
            cComp.scrollPosition = 420f;
            cComp.searchFilterText = "wood";
            cComp.cachedOverlaySignature = 99999;
            cComp.unsavedRuntimeCounter = 777;
            cComp.nextSpawnTimestamp = 600000;
            cComp.age = 12500;

            // 2. Normal movement across sector boundary: pawn walked from sector 0 on Client to sector 1 on Host
            _ = SpawnSyntheticPawn(hostMap, 4102, posSector1);
            _ = SpawnSyntheticPawn(clientMap, 4102, posSector0);

            // 3. Transient Mote effect spawned only on Client -> excluded by IsEligibleIntegrityEntity
            var moteDef = GetOrAddThingDef("Task2_TransientMote", typeof(MoteThrown), ThingCategory.Mote, null);
            var mote = Bare<MoteThrown>();
            mote.def = moteDef;
            mote.thingIDNumber = 4199;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(mote, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(mote, posSector0);
            clientMap.listerThings.Add(mote);

            // 4. Unapplied in-flight authoritative delta (Host mutated 4103 at seq=25, Client is still at AppliedStateSeq=24)
            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 4103, posSector0, out var hInFlight);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 4103, posSector0, out var cInFlight);
            hInFlight!.ChargeLevel = 200;
            cInFlight!.ChargeLevel = 100;
            SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(72, 4103, stateSeq: 25);

            // 5. Locally inspect-suppressed entity on Client (4104)
            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 4104, posSector0, out var hSup);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 4104, posSector0, out var cSup);
            hSup!.ChargeLevel = 50;
            cSup!.ChargeLevel = 99;

            // Client defers probe while clientAppliedStateSeq (23) < RequiredStateSeq (24), then emits once caught up to 24
            var probe = new SectorProbeRequest(100, 1, 72, 0, RequiredStateSeq: 24, IsReverify: false);
            byte[]? sentReportBytes = null;
            bool sentWhileBehind = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                probe,
                nowMs: 1000,
                clientWorldRevision: 1,
                clientAppliedStateSeq: 23,
                isInspectSuppressed: id => id == 4104,
                sendToHost: (_, bytes) => { sentReportBytes = bytes; return true; });
            Check(!sentWhileBehind && sentReportBytes == null && SectorIntegrityReconciler.Shared.DeferredInFlightProbes == 1,
                "client must defer sector digest report while clientAppliedStateSeq < probe.RequiredStateSeq");

            bool sentWhenCaughtUp = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                null,
                nowMs: 1050,
                clientWorldRevision: 1,
                clientAppliedStateSeq: 24,
                isInspectSuppressed: id => id == 4104,
                sendToHost: (_, bytes) => { sentReportBytes = bytes; return true; });
            Check(sentWhenCaughtUp && sentReportBytes != null,
                "deferred probe must flush automatically once clientAppliedStateSeq reaches RequiredStateSeq");

            Check(SectorIntegrityReconciler.TryDecodeDigestReport(sentReportBytes!, out var report) && report != null,
                "decoded control-group report must be valid");
            var diffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, report!, 100, 1);
            Check(diffs.Count == 0, $"control group must produce 0 false positives, got {diffs.Count}");
            Check(SectorIntegrityReconciler.Shared.SkippedInFlightEntities >= 2,
                "in-flight seq entity (4103) and inspect-suppressed entity (4104) must be skipped cleanly");

            // 6. Map unload cleans up deferred probe, cursors, and entity mutation records
            SectorIntegrityReconciler.Shared.NotifyMapRemoved(72);
            Check(SectorIntegrityReconciler.Shared.GetEntityMutationSeq(72, 4103) == 0,
                "NotifyMapRemoved must prune entity mutation sequences for unloaded map");
        }
        finally
        {
            SectorIntegrityReconciler.Shared.Reset();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static void TargetedAutoRepairAndConvergence()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.ProgramState = ProgramState.Playing;

            var hostMap = CreateTestMap(73, 200);
            var clientMap = CreateTestMap(73, 200);
            var pos = new IntVec3(25, 0, 25); // Sector 0

            // Host authoritative graph:
            // #5001 Beacon (missing on client!)
            // #5002 Console referencing #5001 with ChargeLevel=95 (client has LinkedBeacon=null & ChargeLevel=12)
            // #5050 Bystander console with ChargeLevel=77 (identical on client - must NOT be touched or replaced)
            var hBeacon = SpawnSyntheticBuilding(hostMap, _beaconDef!, 5001, pos, out _);
            var hConsole = SpawnSyntheticBuilding(hostMap, _consoleDef!, 5002, pos, out var hConsoleComp);
            hConsoleComp!.LinkedBeacon = hBeacon;
            hConsoleComp.ChargeLevel = 95;
            hConsoleComp.ModeTag = "tracking";

            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 5050, pos, out var hBystanderComp);
            hBystanderComp!.ChargeLevel = 77;

            // Client drifted graph:
            // #5001 is missing; #5002 has wrong ref & drifted value; #5099 is an extra ghost; #5050 is untouched bystander
            var cConsole = SpawnSyntheticBuilding(clientMap, _consoleDef!, 5002, pos, out var cConsoleComp);
            cConsoleComp!.LinkedBeacon = null;
            cConsoleComp.ChargeLevel = 12;
            cConsoleComp.ModeTag = "stale";

            var cBystander = SpawnSyntheticBuilding(clientMap, _consoleDef!, 5050, pos, out var cBystanderComp);
            cBystanderComp!.ChargeLevel = 77;
            cBystanderComp.animPhase = 0.75f; // local visual state on bystander must stay untouched!

            var cGhost = SpawnSyntheticBuilding(clientMap, _beaconDef!, 5099, pos, out _);

            // Step 1: Client captures sector 0 digest -> Host evaluates diffs
            Current.Game = CreateSingleMapGame(clientMap);
            var initialDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, 0);
            var initialReport = new SectorDigestReport(200, 1, 73, 0, AppliedStateSeq: 30, IsReverify: false, initialDigests);

            Current.Game = CreateSingleMapGame(hostMap);
            var diffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, initialReport, 200, 1);
            Check(diffs.Count == 3, $"expected 3 diffs (5001 missing, 5002 drifted, 5099 ghost), got {diffs.Count}");

            byte[]? repairWire = null;
            string? fallbackReason = null;
            bool sent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 2,
                hostMap: hostMap,
                report: initialReport,
                diffs: diffs,
                hostEpoch: 200,
                worldRevision: 1,
                currentStateSeq: 31,
                nowMs: 5_000,
                sendToPeer: (_, type, bytes) =>
                {
                    Check(type == PacketType.StateIntegritySync, "repair batch must use PacketType.StateIntegritySync");
                    repairWire = bytes;
                    return true;
                },
                triggerFullSnapshotFallback: (_, reason) => fallbackReason = reason);

            Check(sent && repairWire != null && fallbackReason == null, "targeted repair batch should be emitted without snapshot fallback");
            Check(repairWire!.Length <= TargetedIntegrityRepairer.MaxPayloadBytesPerBatch,
                $"repair wire size {repairWire.Length} exceeds cap");
            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(repairWire, out var decodedBatch) && decodedBatch != null,
                "repair batch wire roundtrip must succeed");

            // Dependency order verification: SpawnOrReplace(5001) -> RefreshInPlace(5002) -> DespawnGhost(5099)
            Check(decodedBatch!.Operations.Count == 3, $"expected 3 repair ops, got {decodedBatch.Operations.Count}");
            Check(decodedBatch.Operations[0].Kind == RepairOpKind.SpawnOrReplace && decodedBatch.Operations[0].ThingId == 5001,
                "referenced missing dependency #5001 must be repaired first (SpawnOrReplace)");
            Check(decodedBatch.Operations[1].Kind == RepairOpKind.RefreshInPlace && decodedBatch.Operations[1].ThingId == 5002,
                "referencing entity #5002 must be refreshed in place second");
            Check(decodedBatch.Operations[2].Kind == RepairOpKind.DespawnGhost && decodedBatch.Operations[2].ThingId == 5099,
                "orphan ghost #5099 must be despawned last");
            string expectedCompXml = decodedBatch.Operations[1].XmlPayload;
            Check(expectedCompXml.Contains("95") && expectedCompXml.Contains("tracking"),
                $"host repair template must include authoritative component values; payload={expectedCompXml[..Math.Min(1000, expectedCompXml.Length)]}");

            // Step 2: Client applies repair batch and emits post-repair Reverify digest report
            Current.Game = CreateSingleMapGame(clientMap);
            ThingScribeSerializer.ResetSessionState();
            long clientAppliedSeq = 30;
            byte[]? reverifyWire = null;
            bool applied = TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                decodedBatch,
                expectedEpoch: 200,
                clientWorldRevision: 1,
                ref clientAppliedSeq,
                sendReverifyToHost: (_, bytes) => { reverifyWire = bytes; return true; });

            Check(applied && clientAppliedSeq == 31 && reverifyWire != null, "client must apply repair batch and send reverify report");

            var repairedBeacon = EntityLookup.FindThingOnMap(clientMap, 5001);
            Check(repairedBeacon != null, "missing beacon #5001 must exist on client after repair");
            int count5001 = clientMap.listerThings.AllThings.Count(t => t.thingIDNumber == 5001);
            Check(count5001 == 1, $"must never duplicate spawned entity #5001, found {count5001}");
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 5002), cConsole),
                "in-place refresh must preserve #5002 Thing instance");
            var refreshedConsoleComp = cConsole.GetComp<Task2ProbeBuildingComp>();
            Check(refreshedConsoleComp is { ChargeLevel: 95, ModeTag: "tracking" },
                $"#5002 current comp values must converge to 95/'tracking', got {refreshedConsoleComp?.ChargeLevel}/{refreshedConsoleComp?.ModeTag}");
            Check(ReferenceEquals(refreshedConsoleComp?.LinkedBeacon, repairedBeacon),
                $"#5002 cross-reference must bind to #5001; actual={refreshedConsoleComp?.LinkedBeacon?.GetUniqueLoadID() ?? "null"}, expected={repairedBeacon?.GetUniqueLoadID()}");
            Check(EntityLookup.FindThingOnMap(clientMap, 5099) == null && !clientMap.listerThings.AllThings.Contains(cGhost),
                "ghost #5099 must be removed from client map");
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 5050), cBystander) &&
                  cBystanderComp.ChargeLevel == 77 && Math.Abs(cBystanderComp.animPhase - 0.75f) < 0.001f,
                "untouched bystander #5050 must remain completely undisturbed");

            // Step 3: Host evaluates Reverify report -> 0 diffs & RepairsConverged++
            Current.Game = CreateSingleMapGame(hostMap);
            Check(SectorIntegrityReconciler.TryDecodeDigestReport(reverifyWire!, out var reverifyReport) && reverifyReport is { IsReverify: true },
                "reverify report must decode with IsReverify=true");
            var postDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, reverifyReport!, 200, 1);
            Check(postDiffs.Count == 0, $"post-repair reverify must yield 0 diffs, got {postDiffs.Count}");
            TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                2, hostMap, reverifyReport!, postDiffs, 200, 1, 31, 5_100,
                static (_, _, _) => true, static (_, _) => { });
            Check(TargetedIntegrityRepairer.Shared.RepairsConverged == 1,
                "converged reverify must increment RepairsConverged and clear retry counters");
        }
        finally
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static void TargetedRepairEdgeGuardsAndFallback()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.ProgramState = ProgramState.Playing;

            var hostMap = CreateTestMap(74, 200);
            var clientMap = CreateTestMap(74, 200);
            var pos = new IntVec3(10, 0, 10);

            var hConsole = SpawnSyntheticBuilding(hostMap, _consoleDef!, 5201, pos, out var hComp);
            hComp!.ChargeLevel = 60;
            Check(ThingScribeSerializer.TrySerializeThing(hConsole, out string hostConsoleXml), "serialize host console");

            // 1. Late / stale repair packet does NOT overwrite newer client entity state
            Current.Game = CreateSingleMapGame(clientMap);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 5201, pos, out var cComp);
            cComp!.ChargeLevel = 180; // Newer state applied at seq = 50
            TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(74, 5201, stateSeq: 50);

            var staleBatch = new TargetedRepairBatch(
                300, 1, 74, 0, BatchStateSeq: 40,
                new[]
                {
                    new TargetedRepairOp(RepairOpKind.RefreshInPlace, 5201, _consoleDef!.defName, 10, 10, 0, AuthoritativeStateSeq: 40, hostConsoleXml)
                });
            long clientSeq = 50;
            TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(staleBatch, 300, 1, ref clientSeq);
            Check(TargetedIntegrityRepairer.Shared.StaleOpsSkipped == 1 && cComp.ChargeLevel == 180,
                "stale repair packet (seq 40 < 50) must be skipped without overwriting newer state 180");

            // 2. Object Def replacement on client (client has _altWallDef at ID 5201 while Host has _consoleDef)
            var wrongDefMap = CreateTestMap(74, 200);
            Current.Game = CreateSingleMapGame(wrongDefMap);
            _ = SpawnSyntheticBuilding(wrongDefMap, _altWallDef!, 5201, pos, out _);
            TargetedIntegrityRepairer.Shared.ClearClientState();
            long seq2 = 55;
            var replaceBatch = new TargetedRepairBatch(
                300, 1, 74, 0, BatchStateSeq: 56,
                new[]
                {
                    new TargetedRepairOp(RepairOpKind.RefreshInPlace, 5201, _consoleDef.defName, 10, 10, 0, AuthoritativeStateSeq: 56, hostConsoleXml)
                });
            TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(replaceBatch, 300, 1, ref seq2);
            var replaced = EntityLookup.FindThingOnMap(wrongDefMap, 5201) as ThingWithComps;
            Check(replaced != null && replaced.def == _consoleDef && replaced.GetComp<Task2ProbeBuildingComp>()?.ChargeLevel == 60,
                "mismatched Def at same ThingId must safely replace instance rather than refreshing wrong runtime type");

            // 3. Transport queue rejection does NOT burn retry count or trigger snapshot reload
            Current.Game = CreateSingleMapGame(hostMap);
            var fakeDiffs = new List<EntityIntegrityDiff>
            {
                new(5201, _consoleDef.defName, IntegrityMismatchFlags.ComponentValueDrift, hConsole)
            };
            var report = new SectorDigestReport(300, 1, 74, 0, 56, IsReverify: false, Array.Empty<EntityIntegrityDigest>());
            int fallbackCalls = 0;
            bool qRejected = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 7, hostMap, report, fakeDiffs, 300, 1, 57, nowMs: 10_000,
                sendToPeer: static (_, _, _) => false,
                triggerFullSnapshotFallback: (_, _) => fallbackCalls++);
            Check(!qRejected && TargetedIntegrityRepairer.Shared.QueueRejections == 1 && fallbackCalls == 0,
                "send queue rejection must increment QueueRejections without triggering snapshot fallback");

            // Non-structural drift is suppressed after retries; do not reload a healthy room for one cache field.
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                7, hostMap, report, fakeDiffs, 300, 1, 60, nowMs: 13_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 0,
                "non-structural component drift must be rate-limited, not trigger snapshot reload");
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                7, hostMap, report, fakeDiffs, 300, 1, 61, nowMs: 14_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 0,
                "repeated non-structural drift stays in the bounded suppression window");

            // Repeated non-structural PawnHealthDrift (e.g. continuously ticking Hediff.Severity) is also suppressed
            // after targeted repair retries (2 attempts -> 3rd suppressed) rather than forcing a 17 MB full-world snapshot reload.
            var healthDriftOnly = new List<EntityIntegrityDiff>
            {
                new(5202, _consoleDef.defName, IntegrityMismatchFlags.PawnHealthDrift, hConsole)
            };
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                8, hostMap, report, healthDriftOnly, 300, 1, 61, nowMs: 14_100,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 0,
                "PawnHealthDrift attempt 1 sends targeted repair");
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                8, hostMap, report, healthDriftOnly, 300, 1, 62, nowMs: 14_700,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 0,
                "PawnHealthDrift attempt 2 sends targeted repair");
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                8, hostMap, report, healthDriftOnly, 300, 1, 63, nowMs: 15_300,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 0,
                "pure PawnHealthDrift retry exhaustion must suppress instead of full snapshot reload");

            // Structural failures still retain full-snapshot fallback and cooldown.
            var structuralDiffs = new List<EntityIntegrityDiff>
            {
                new(5201, _consoleDef.defName, IntegrityMismatchFlags.DefMismatch, hConsole)
            };
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, structuralDiffs, 300, 1, 64, nowMs: 16_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++), "structural attempt 1 sends repair");
            Check(TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, structuralDiffs, 300, 1, 65, nowMs: 17_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++), "structural attempt 2 sends repair");
            Check(!TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, structuralDiffs, 300, 1, 66, nowMs: 18_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++) && fallbackCalls == 1,
                "structural retry exhaustion triggers full snapshot fallback once");
            Check(!TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                11, hostMap, report, structuralDiffs, 300, 1, 67, nowMs: 19_000,
                static (_, _, _) => true, (_, _) => fallbackCalls++) &&
                fallbackCalls == 1 && TargetedIntegrityRepairer.Shared.SnapshotFallbacksThrottled == 1,
                "structural fallback within 30s cooldown is throttled");
        }
        finally
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static byte[] TranscodeOverFreshStatefulCodec(StatefulFrameCodec sender, StatefulFrameCodec receiver, PacketType type, ReadOnlySpan<byte> payload, out int wireBytes)
    {
        byte[] frame = sender.Encode(type, payload, out wireBytes);
        byte flags = frame[5];
        int bodyLen = wireBytes - FrameCodec.HeaderSize;
        return receiver.DecodeBody(flags, frame.AsSpan(FrameCodec.HeaderSize, bodyLen));
    }

    private static void ShortDisconnectDeltaReplayAndFallbacks()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            ClientCommandOutbox.Shared.Reset();
            Current.ProgramState = ProgramState.Playing;

            var serverId = Guid.NewGuid();
            var snapId = Guid.NewGuid();
            var resumeKey = Guid.NewGuid();
            const long epoch = 9001;
            const long worldRev = 1;
            const int mapId = 88;

            var hostMap = CreateTestMap(mapId, 200);
            var clientMap = CreateTestMap(mapId, 200);
            var pos = new IntVec3(30, 0, 30);

            // Initial synchronized baseline at seq = 2:
            // #6001 Console (ChargeLevel = 40), #6002 TemporaryBeacon (to be despawned during disconnect)
            var hConsole = SpawnSyntheticBuilding(hostMap, _consoleDef!, 6001, pos, out var hComp);
            hComp!.ChargeLevel = 40;
            var hTemp = SpawnSyntheticBuilding(hostMap, _beaconDef!, 6002, pos, out _);

            var cConsole = SpawnSyntheticBuilding(clientMap, _consoleDef!, 6001, pos, out var cComp);
            cComp!.ChargeLevel = 40;
            _ = SpawnSyntheticBuilding(clientMap, _beaconDef!, 6002, pos, out _);

            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, worldRev, mapId);
            ShortDisconnectReplayService.Shared.NotifyHostPeerAuthenticated(1, resumeKey);
            ShortDisconnectReplayService.Shared.NotifyHostPeerReady(1);

            // Advance baseline to seq = 2 while connected
            Check(ThingScribeSerializer.TrySerializeThing(hConsole, out string baseXml), "serialize baseline");
            byte[] basePayload = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, mapId, 6001, 30, 30, 0, baseXml));
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, mapId, basePayload, 1_000);
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, mapId, basePayload, 1_100);
            Check(ShortDisconnectReplayService.Shared.CurrentHostStateSeq == 2, "baseline seq == 2");

            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(
                serverId, epoch, worldRev, snapId, mapId, mapTopologyGen: 1, baselineStateSeq: 2);

            // Verify ClientCommandOutbox command sent & resolved BEFORE disconnect is NEVER re-executed on reconnect
            int sentCommands = 0;
            ClientCommandOutbox.Shared.BindTransport(epoch, (pktType, _) =>
            {
                if (pktType == PacketType.ClientCommand) sentCommands++;
                return true;
            });
            Check(ClientCommandOutbox.Shared.TrySend(new ColonyOrder.MovePawn(mapId, 10, 10, 6001), out long cmdSeq), "send command prior to disconnect");
            ClientCommandOutbox.Shared.HandlePacket(
                PacketType.CommandReceipt,
                CommandWireCodec.EncodeReceipt(new OrderReceipt(epoch, cmdSeq, ReceiptDisposition.Recorded, new OrderEffect(OrderStatus.Applied))));
            Check(sentCommands == 1 && ClientCommandOutbox.Shared.InFlightCount == 0, "1 command resolved prior to disconnect");

            // Step 1: Peer 1 disconnects cleanly (0 pending commands, 0 pending trades)
            ShortDisconnectReplayService.Shared.NotifyHostPeerDisconnecting(1, wasReady: true, hadActivePeerTrade: false, nowMs: 2_000);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(
                isMirrorGameLive: true, activeMapCount: 1, singleMapId: mapId, hadPendingOperations: false, nowMs: 2_000);
            ClientCommandOutbox.Shared.Reset();
            Check(ShortDisconnectReplayService.Shared.HasActiveResumeWindow(2_500), "Host 30s resume window must stay active while 0 peers connected");

            // Step 2: While Client is offline, Host mutates world across 3 state frames (seq = 3, 4, 5):
            // - seq 3: Spawn new beacon #6003
            // - seq 4: Refresh #6001 ChargeLevel = 99 & LinkedBeacon = #6003
            // - seq 5: Despawn #6002
            Current.Game = CreateSingleMapGame(hostMap);
            var hNewBeacon = SpawnSyntheticBuilding(hostMap, _beaconDef!, 6003, pos, out _);
            Check(ThingScribeSerializer.TrySerializeThing(hNewBeacon, out string spawn6003Xml), "serialize #6003");
            byte[] spawn6003Bytes = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, mapId, 6003, 30, 30, 0, spawn6003Xml));
            long s3 = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingSpawnScribe, mapId, spawn6003Bytes, 2_200);
            SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(mapId, 6003, s3);

            hComp.ChargeLevel = 99;
            hComp.LinkedBeacon = hNewBeacon;
            Check(ThingScribeSerializer.TrySerializeThing(hConsole, out string refresh6001Xml), "serialize #6001 refresh");
            byte[] refresh6001Bytes = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, mapId, 6001, 30, 30, 0, refresh6001Xml));
            long s4 = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, mapId, refresh6001Bytes, 2_300);
            SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(mapId, 6001, s4);

            hostMap.listerThings.Remove(hTemp);
            byte[] despawn6002Bytes = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 6002, (byte)DestroyMode.Vanish));
            long s5 = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, despawn6002Bytes, 2_400);
            SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(mapId, 6002, s5);

            // Step 3: Reconnect on generation 2 with BRAND-NEW StatefulFrameCodec LZ4 dictionaries (discarding old gen-1 codecs)
            using var gen2ClientEncoder = new StatefulFrameCodec();
            using var gen2HostDecoder = new StatefulFrameCodec();
            using var gen2HostEncoder = new StatefulFrameCodec();
            using var gen2ClientDecoder = new StatefulFrameCodec();

            var welcomeGen2 = new WelcomePayload(
                HandshakeCodec.CurrentProtocolVersion,
                serverId,
                epoch,
                AssignedPeerId: 2,
                "1.7.0",
                ServerTimeMs: 3_000,
                Guid.NewGuid(),
                new string('A', 64));
            var peerGen2 = new AuthenticatedPeer(2, Guid.NewGuid(), "CoopPlayer", 3_000, resumeKey);
            ShortDisconnectReplayService.Shared.NotifyHostPeerAuthenticated(2, resumeKey);

            // Re-bind ClientCommandOutbox on gen 2 -> confirm 0 old commands re-sent
            ClientCommandOutbox.Shared.BindTransport(epoch, (pktType, _) =>
            {
                if (pktType == PacketType.ClientCommand) sentCommands++;
                return true;
            });
            Check(sentCommands == 1, "reconnecting ClientCommandOutbox must never re-send old commands");

            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeGen2, 3_000, out byte[] offerRaw),
                "Client must build ResumeOffer from disconnect ticket");

            int totalWireBytes = 0;
            bool hostPromotedPeer2 = false;
            bool clientMarkedReady = false;
            ReplayFallbackReason? fallbackTriggered = null;
            var hostToClientFrames = new Queue<byte[]>();
            var clientToHostFrames = new Queue<byte[]>();

            byte[] decodedOfferOnHost = TranscodeOverFreshStatefulCodec(gen2ClientEncoder, gen2HostDecoder, PacketType.ReplayResumeSync, offerRaw, out int offerWireLen);
            totalWireBytes += offerWireLen;

            Current.Game = CreateSingleMapGame(hostMap);
            bool accepted = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2,
                decodedOfferOnHost,
                nowMs: 3_000,
                isPeerApproved: true,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 6, // Spectator/custom permission byte preserved
                sendToPeer: (_, type, payload) =>
                {
                    byte[] decodedOnClient = TranscodeOverFreshStatefulCodec(gen2HostEncoder, gen2ClientDecoder, type, payload, out int wLen);
                    totalWireBytes += wLen;
                    hostToClientFrames.Enqueue(decodedOnClient);
                    return true;
                },
                promotePeerReady: pid => hostPromotedPeer2 = pid == 2,
                fallbackToFullSnapshot: (_, reason) => fallbackTriggered = reason);

            Check(accepted && fallbackTriggered == null && !hostPromotedPeer2,
                "Host must stream missing frames and await T2-01 post-catchup verify BEFORE promoting peer ready");

            // Client applies Begin + 3 missing frames + VerifyRequest (generating T2-01 full-map digest report)
            var applier = new ClientSyncApplier();
            Current.Game = CreateSingleMapGame(clientMap);
            // Enable MirrorWorldBootstrap.IsCurrentGameMirror for ClientApplier.HandlePacket via _activeMirrorGame binding
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(Current.Game));

            while (hostToClientFrames.Count > 0)
            {
                byte[] pkt = hostToClientFrames.Dequeue();
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch,
                    pkt,
                    inner => ApplyReplayStateFrameHeadless(clientMap, inner),
                    sendToHost: (type, payload) =>
                    {
                        byte[] decodedOnHost = TranscodeOverFreshStatefulCodec(gen2ClientEncoder, gen2HostDecoder, type, payload, out int wLen);
                        totalWireBytes += wLen;
                        clientToHostFrames.Enqueue(decodedOnHost);
                        return true;
                    },
                    onResumeCompletedReady: () => clientMarkedReady = true,
                    onResumeRejected: reason => fallbackTriggered = reason);
            }

            Check(!clientMarkedReady && clientToHostFrames.Count == 1,
                "Client must send T2-01 ResumeVerifyReport and remain unready until Host confirms");

            // Host evaluates Client's T2-01 ResumeVerifyReport -> 0 diffs -> emits ResumeCompleted & promotes peer 2 ready!
            Current.Game = CreateSingleMapGame(hostMap);
            byte[] verifyReportOnHost = clientToHostFrames.Dequeue();
            bool verifyOk = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2,
                verifyReportOnHost,
                nowMs: 3_010,
                isPeerApproved: true,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 6,
                sendToPeer: (_, type, payload) =>
                {
                    byte[] decodedOnClient = TranscodeOverFreshStatefulCodec(gen2HostEncoder, gen2ClientDecoder, type, payload, out int wLen);
                    totalWireBytes += wLen;
                    hostToClientFrames.Enqueue(decodedOnClient);
                    return true;
                },
                promotePeerReady: pid => hostPromotedPeer2 = pid == 2,
                fallbackToFullSnapshot: (_, reason) => fallbackTriggered = reason);

            Check(verifyOk && hostPromotedPeer2 && fallbackTriggered == null,
                "Host must promote peer ready after 0-mismatch T2-01 verification; " +
                $"reason={ShortDisconnectReplayService.Shared.LastFallbackReason}, detail={ShortDisconnectReplayService.Shared.LastVerificationFailureDetail}, callback={fallbackTriggered}");

            // Client receives ResumeCompleted -> marks Mirror world ready without reloading world!
            Current.Game = CreateSingleMapGame(clientMap);
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(Current.Game));
            while (hostToClientFrames.Count > 0)
            {
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch,
                    hostToClientFrames.Dequeue(),
                    inner => ApplyReplayStateFrameHeadless(clientMap, inner),
                    static (_, _) => true,
                    onResumeCompletedReady: () => clientMarkedReady = true,
                    onResumeRejected: reason => fallbackTriggered = reason);
            }

            Check(clientMarkedReady && ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 5,
                "Client must reach seq=5 and become operable without reloading Game");
            var cSpawned6003 = EntityLookup.FindThingOnMap(clientMap, 6003);
            Check(cSpawned6003 != null && EntityLookup.FindThingOnMap(clientMap, 6002) == null,
                "Client map must have spawned #6003 and despawned #6002 via delta replay");
            var cRefreshedComp = cConsole.GetComp<Task2ProbeBuildingComp>();
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 6001), cConsole) &&
                  cRefreshedComp is { ChargeLevel: 99 } && ReferenceEquals(cRefreshedComp.LinkedBeacon, cSpawned6003),
                "Client #6001 must retain original instance with ChargeLevel=99 and LinkedBeacon=#6003");
            Check(ShortDisconnectReplayService.Shared.ResumeSucceededCount == 1 && totalWireBytes < 8192,
                $"delta resume must succeed in <8 KiB wire transfer (actual={totalWireBytes} B, peakJournal={ShortDisconnectReplayService.Shared.PeakBufferedBytes} B)");

            // Step 4: Verify all mandatory fallback gates cleanly trigger full-snapshot fallback
            ReplayFallbackReason ExpectFallback(
                Guid offerServerId,
                long offerRev,
                int offerMapId,
                long offerLastSeq,
                bool clientHadPendingOps,
                int hostMapCount = 1,
                bool hostHadActiveTrade = false)
            {
                ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(
                    offerServerId, epoch, offerRev, snapId, offerMapId, mapTopologyGen: 1, baselineStateSeq: offerLastSeq);
                ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(
                    true, 1, offerMapId, clientHadPendingOps, nowMs: 3_100);
                Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeGen2, 3_200, out byte[] badOffer), "build test offer");
                ReplayFallbackReason captured = ReplayFallbackReason.None;
                ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                    peerGen2, badOffer, 3_200, isPeerApproved: true,
                    hasActivePeerTradeOnHost: hostHadActiveTrade,
                    hostActiveMapCount: hostMapCount,
                    hostSingleMap: hostMap,
                    currentPermissionsByte: 7,
                    static (_, _, _) => true,
                    static _ => throw new InvalidOperationException("must not promote on fallback"),
                    (_, r) => captured = r);
                return captured;
            }

            // (a) History gap (offerLastSeq = 0 while journal base/oldest is > 0 after reset/eviction)
            Check(ExpectFallback(serverId, worldRev, mapId, offerLastSeq: -1, clientHadPendingOps: false) == ReplayFallbackReason.HistoryGapOrBaselineInvalid,
                "history gap must fall back with HistoryGapOrBaselineInvalid");
            // (b) Multi-map or map switch
            Check(ExpectFallback(serverId, worldRev, mapId, offerLastSeq: 5, clientHadPendingOps: false, hostMapCount: 2) == ReplayFallbackReason.MapTopologyChangedOrMultiMap,
                "multi-map session must fall back with MapTopologyChangedOrMultiMap");
            Check(ExpectFallback(serverId, worldRev, offerMapId: 999, offerLastSeq: 5, clientHadPendingOps: false) == ReplayFallbackReason.MapTopologyChangedOrMultiMap,
                "map switch must fall back with MapTopologyChangedOrMultiMap");
            // (c) Baseline / WorldRevision invalidated
            Check(ExpectFallback(serverId, offerRev: worldRev + 1, mapId, offerLastSeq: 5, clientHadPendingOps: false) == ReplayFallbackReason.WorldRevisionMismatch,
                "world revision change must fall back with WorldRevisionMismatch");
            // (d) Pending trade / command at disconnect (client-side OR host-side interrupted trade)
            Check(ExpectFallback(serverId, worldRev, mapId, offerLastSeq: 5, clientHadPendingOps: true) == ReplayFallbackReason.PendingOperationsAtDisconnect,
                "pending client command/trade must fall back with PendingOperationsAtDisconnect");
            ShortDisconnectReplayService.Shared.NotifyHostPeerAuthenticated(9, resumeKey);
            ShortDisconnectReplayService.Shared.NotifyHostPeerDisconnecting(9, wasReady: true, hadActivePeerTrade: true, nowMs: 3_150);
            Check(ExpectFallback(serverId, worldRev, mapId, offerLastSeq: 5, clientHadPendingOps: false) == ReplayFallbackReason.PendingOperationsAtDisconnect,
                "interrupted host trade remembered across new peerId must fall back with PendingOperationsAtDisconnect");

            // (e) Post-catchup T2-01 verification failure falls back to full snapshot BEFORE enabling control
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, worldRev, snapId, mapId, 1, baselineStateSeq: 5);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 3_300);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeGen2, 3_350, out byte[] verifyFailOffer), "build offer");
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2, verifyFailOffer, 3_350, true, false, 1, hostMap, 7,
                static (_, _, _) => true, static _ => { }, static (_, _) => { });

            // Tamper with client map before sending ResumeVerifyReport
            cRefreshedComp!.ChargeLevel = 1;
            var badDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            byte[] badBody = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(epoch, worldRev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 5, false, badDigests));
            byte[] badVerifyWire = new byte[1 + badBody.Length];
            badVerifyWire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReport;
            Buffer.BlockCopy(badBody, 0, badVerifyWire, 1, badBody.Length);

            ReplayFallbackReason postVerifyFallback = ReplayFallbackReason.None;
            bool promotedOnCorrupt = false;
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2, badVerifyWire, 3_360, true, false, 1, hostMap, 7,
                static (_, _, _) => true,
                _ => promotedOnCorrupt = true,
                (_, r) => postVerifyFallback = r);
            Check(!promotedOnCorrupt && postVerifyFallback == ReplayFallbackReason.PostCatchupIntegrityMismatch,
                "post-catchup T2-01 mismatch must block control promotion and fall back with PostCatchupIntegrityMismatch");
        }
        finally
        {
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)?.SetValue(null, null);
            ClientCommandOutbox.Shared.Reset();
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    // ==================== R2-BUG-02: stop_session + join_room ResumeKey/Ticket Preservation & 1-Pass Catch-up Repair ====================

    private static void StopSessionRejoinAndOnePassCatchupRepair()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            RimCoopSession.StopAll();
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            var manifest = OfflineSession.Mods;
            var fixedResumeKey = Guid.NewGuid();
            var coord1 = new ClientHandshakeCoordinator(manifest, "Tester", resumeKey: fixedResumeKey);
            var coord2 = new ClientHandshakeCoordinator(manifest, "Tester", resumeKey: coord1.ResumeKey);
            Check(coord1.ResumeKey == fixedResumeKey && coord2.ResumeKey == fixedResumeKey,
                "ClientHandshakeCoordinator must preserve explicit ResumeKey across reconnect instances");

            const int mapId = 412;
            const long epoch = 880_002;
            const long worldRev = 0;
            var serverId = Guid.NewGuid();
            var snapId = Guid.NewGuid();

            var hostMap = CreateTestMap(mapId, 64);
            var clientMap = CreateTestMap(mapId, 64);
            var pos = new IntVec3(10, 0, 10);
            var hBeacon = SpawnSyntheticBuilding(hostMap, _consoleDef!, 6101, pos, out var hComp);
            var clientBeacon = SpawnSyntheticBuilding(clientMap, _consoleDef!, 6101, pos, out var cComp);
            hComp!.ChargeLevel = 12;
            cComp!.ChargeLevel = 12;

            var clientGame = CreateSingleMapGame(clientMap);
            Current.Game = clientGame;
            Current.ProgramState = ProgramState.Playing;
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(clientGame));

            // Simulate active authenticated client session that stops and rejoins the same endpoint
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(
                serverId, epoch, worldRev, snapId, mapId, mapTopologyGen: 1, baselineStateSeq: 3);
            Task3Session.BindSnapshotScopeForTest(epoch, snapId, snapshotTick: 500);

            var sessionType = typeof(RimCoopSession);
            sessionType.GetField("_preservedClientResumeKey", All)!.SetValue(null, fixedResumeKey);
            sessionType.GetField("_preservedClientEndpoint", All)!.SetValue(null, "127.0.0.1:27499");
            sessionType.GetProperty("ClientTargetEndpoint", All)!.SetValue(null, "127.0.0.1:27499");
            sessionType.GetProperty("Role", All)!.SetValue(null, RimCoopRole.Client);

            // 1) StopAll() (equivalent to Agent stop_session / UI Disconnect) must capture & preserve the resume ticket and ResumeKey
            RimCoopSession.StopAll();
            Check(ShortDisconnectReplayService.Shared.HasResumableClientTicket,
                "StopAll() on a live single-map mirror client with 0 pending ops must capture & preserve ClientResumeTicket");
            Check(RimCoopSession.CurrentClientResumeKey == fixedResumeKey,
                "StopAll() on a live mirror client must preserve ResumeKey for same-endpoint reconnect");

            var welcomeReconnect = new WelcomePayload(
                HandshakeCodec.CurrentProtocolVersion,
                serverId,
                epoch,
                2,
                "1.7.0",
                1_500,
                Guid.NewGuid(),
                manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeReconnect, Environment.TickCount64 + 1_500, out byte[] offerAfterStop),
                "Client must build a valid ResumeOffer after StopAll() without losing its snapshot baseline");

            // 2) Verify 1-pass bounded non-structural catch-up repair converges and promotes ONLY after 0-diff pass-2 verification
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, worldRev, mapId);
            byte[] dummyPayload = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 99999, (byte)DestroyMode.Vanish));
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, dummyPayload, 100);
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, dummyPayload, 200);
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, dummyPayload, 300);

            // Simulate pre-disconnect non-structural comp value difference (e.g. fuel/battery tick)
            hComp.ChargeLevel = 15;
            cComp.ChargeLevel = 12;

            var peerGen2 = new AuthenticatedPeer(2, Guid.NewGuid(), "Tester", 1_000, fixedResumeKey);
            var hostToClient = new Queue<byte[]>();
            bool promoted = false;
            ReplayFallbackReason fallback = ReplayFallbackReason.None;

            Current.Game = CreateSingleMapGame(hostMap);
            bool offerAccepted = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2, offerAfterStop, Environment.TickCount64 + 1_500,
                isPeerApproved: true, hasActivePeerTradeOnHost: false, hostActiveMapCount: 1, hostSingleMap: hostMap, currentPermissionsByte: 7,
                (_, pt, bytes) => { if (pt == PacketType.ReplayResumeSync) hostToClient.Enqueue(bytes); return true; },
                _ => promoted = true,
                (_, r) => fallback = r);
            Check(offerAccepted && fallback == ReplayFallbackReason.None, "Host must accept ResumeOffer after StopAll()");

            Current.Game = clientGame;
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(clientGame));
            byte[]? firstVerifyReport = null;
            while (hostToClient.Count > 0)
            {
                byte[] pkt = hostToClient.Dequeue();
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, pkt,
                    inner => ApplyReplayStateFrameHeadless(clientMap, inner),
                    (pt, bytes) => { if (pt == PacketType.ReplayResumeSync) firstVerifyReport = bytes; return true; },
                    static () => { },
                    static _ => { });
            }
            Check(firstVerifyReport != null, "Client must emit pass-1 ResumeVerifyReport");

            // Pass 1 sees ComponentValueDrift (15 vs 12) -> invokes 1-pass repair + reverify instead of immediate 17 MB reload
            Current.Game = CreateSingleMapGame(hostMap);
            bool pass1Handled = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2, firstVerifyReport!, Environment.TickCount64 + 1_520,
                isPeerApproved: true, hasActivePeerTradeOnHost: false, hostActiveMapCount: 1, hostSingleMap: hostMap, currentPermissionsByte: 7,
                (_, pt, bytes) => { if (pt == PacketType.ReplayResumeSync) hostToClient.Enqueue(bytes); return true; },
                _ => promoted = true,
                (_, r) => fallback = r,
                (map, diffs) =>
                {
                    Check(diffs.Count == 1 && diffs[0].ThingId == 6101 && diffs[0].Flags == IntegrityMismatchFlags.ComponentValueDrift,
                        "1-pass catchup repair must receive exact ComponentValueDrift diff");
                    Check(ThingScribeSerializer.TrySerializeThing(hBeacon, out string xml), "serialize repaired beacon");
                    byte[] raw = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, map.uniqueID, 6101, 10, 10, 0, xml));
                    long seq = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, map.uniqueID, raw, 400);
                    SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(map.uniqueID, 6101, seq);
                    byte[] frameWire = ShortDisconnectReplayService.EncodeReplayFrameForPeer(
                        new ReplayJournalFrame(seq, 400, map.uniqueID, PacketType.ThingRefreshScribe, raw));
                    hostToClient.Enqueue(frameWire);
                    return (true, frameWire.Length);
                });

            Check(pass1Handled && !promoted && fallback == ReplayFallbackReason.None &&
                  ShortDisconnectReplayService.Shared.CatchupInPlaceRepairsSent == 1,
                "Pass 1 must send bounded 1-pass in-place repair and defer control promotion until pass-2 0-diff reverify");

            Current.Game = clientGame;
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(clientGame));
            byte[]? secondVerifyReport = null;
            bool clientCompleted = false;
            while (hostToClient.Count > 0)
            {
                byte[] pkt = hostToClient.Dequeue();
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, pkt,
                    inner => Check(ApplyReplayStateFrameHeadless(clientMap, inner), "pass-2 repair frame failed to apply"),
                    (pt, bytes) => { if (pt == PacketType.ReplayResumeSync) secondVerifyReport = bytes; return true; },
                    () => clientCompleted = true,
                    static _ => { });
            }
            // In-place Thing refresh may recreate its components. Check both the root
            // identity and the component currently attached to it.
            Check(ReferenceEquals(EntityLookup.FindThingOnMap(clientMap, 6101), clientBeacon) &&
                  clientBeacon.GetComp<Task2ProbeBuildingComp>()?.ChargeLevel == 15 && secondVerifyReport != null,
                "Client must apply 1-pass repair frame in-place (ChargeLevel 12->15) and emit pass-2 ResumeVerifyReport");

            Current.Game = CreateSingleMapGame(hostMap);
            bool pass2Handled = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerGen2, secondVerifyReport!, Environment.TickCount64 + 1_540,
                isPeerApproved: true, hasActivePeerTradeOnHost: false, hostActiveMapCount: 1, hostSingleMap: hostMap, currentPermissionsByte: 7,
                (_, pt, bytes) => { if (pt == PacketType.ReplayResumeSync) hostToClient.Enqueue(bytes); return true; },
                _ => promoted = true,
                (_, r) => fallback = r);
            Current.Game = clientGame;
            while (hostToClient.Count > 0)
            {
                byte[] pkt = hostToClient.Dequeue();
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, pkt,
                    inner => ApplyReplayStateFrameHeadless(clientMap, inner),
                    static (_, _) => true,
                    () => clientCompleted = true,
                    static _ => { });
            }
            Check(pass2Handled && promoted && clientCompleted && fallback == ReplayFallbackReason.None &&
                  ShortDisconnectReplayService.Shared.ResumeSucceededCount == 1,
                "Pass-2 0-diff verification must succeed and promote peer ready with zero full world snapshot reload");
        }
        finally
        {
            RimCoop.Mirror.MirrorWorldBootstrap.ClearMirrorGameBinding();
            RimCoopSession.StopAll();
            ClientCommandOutbox.Shared.Reset();
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static void UniversalScribeIlExtractionAndMirrorFaultContainment()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            FeatureFaultRegistry.Shared.Reset();

            // 1) Universal CIL PostExposeData extraction: excludes unpersisted runtime ints & Thing pointers without [Unsaved],
            //    and excludes CompLifespan.age without any typeof(CompLifespan) hardcoding.
            var persisted = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(Task2ProbeBuildingComp));
            var names = persisted.Select(static f => f.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray();
            Check(names.SequenceEqual(["ChargeLevel", "LinkedBeacon", "ModeTag"]),
                $"PostExposeData IL extractor must retain exact persisted fields [ChargeLevel, LinkedBeacon, ModeTag], got [{string.Join(", ", names)}]");
            Check(SectorIntegrityReconciler.GetPersistedDigestFields(typeof(CompLifespan)).Length == 0,
                "CompLifespan passive age field must be excluded universally without class hardcoding");

            var hostMap = CreateTestMap(515, 64);
            var clientMap = CreateTestMap(515, 64);
            Current.Game = CreateSingleMapGame(hostMap);
            Current.ProgramState = ProgramState.Playing;
            var pos = new IntVec3(12, 0, 12);
            var hTarget = SpawnSyntheticBuilding(hostMap, _beaconDef!, 7100, pos, out _);
            _ = SpawnSyntheticBuilding(clientMap, _beaconDef!, 7100, pos, out _);
            _ = SpawnSyntheticBuilding(hostMap, _consoleDef!, 7101, pos, out var hComp);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 7101, pos, out var cComp);

            hComp!.ChargeLevel = 25;
            cComp!.ChargeLevel = 25;
            // Host mutates unpersisted runtime scratch int & unpersisted Thing pointer (not saved in PostExposeData)
            hComp.unpersistedPulseScratch = 9999;
            hComp.unpersistedRuntimeTarget = hTarget;
            cComp.unpersistedPulseScratch = 0;
            cComp.unpersistedRuntimeTarget = null;

            var clientDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var cleanDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(
                hostMap,
                new SectorDigestReport(909, 0, 515, SectorIntegrityReconciler.AllSectorsIndex, 1, false, clientDigests),
                909,
                0);
            Check(cleanDiffs.Count == 0,
                "Unpersisted runtime fields & unpersisted Thing pointers must produce 0 false ReferenceDrift/ComponentValueDrift");

            // Mutating an actually persisted field STILL immediately triggers detection
            cComp.ChargeLevel = 11;
            var driftedDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var realDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(
                hostMap,
                new SectorDigestReport(909, 0, 515, SectorIntegrityReconciler.AllSectorsIndex, 1, false, driftedDigests),
                909,
                0);
            Check(realDiffs.Count == 1 && realDiffs[0].ThingId == 7101 && realDiffs[0].Flags == IntegrityMismatchFlags.ComponentValueDrift,
                "Persisted PostExposeData fields must remain 100% protected by T2-01");

            // 2) Symmetric Mirror Client UI/render exception containment into FeatureFaultRegistry (T3-03)
            var mirrorGame = CreateSingleMapGame(clientMap);
            Current.Game = mirrorGame;
            Current.ProgramState = ProgramState.Playing;
            typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!
                .SetValue(null, new System.WeakReference<Game>(mirrorGame));
            RimCoop.Mirror.MirrorCompatibilityRegistry.ClearClientState();

            Exception? unhandled = RimCoop.Mirror.TolerantMirrorScribePatches.SuppressMirrorRenderException_Finalizer(
                new InvalidOperationException("Synthetic symmetric-mod render glitch"));
            Check(unhandled == null && FeatureFaultRegistry.Shared.Count >= 1,
                "SuppressMirrorRenderException_Finalizer must isolate render/inspect exceptions into FeatureFaultRegistry even in symmetric mod sessions");
        }
        finally
        {
            RimCoop.Mirror.MirrorWorldBootstrap.ClearMirrorGameBinding();
            FeatureFaultRegistry.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    public sealed class Task2TickAccumulatorComp : ThingComp
    {
        public float continuousAirPressure = 1.0f;
        public int internalLureCounter;
        public int ConfiguredMode = 3;
        public bool WardActive = true;

        public override void CompTick()
        {
            continuousAirPressure -= 0.0025f;
            internalLureCounter++;
        }

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref continuousAirPressure, "continuousAirPressure", 1.0f);
            Scribe_Values.Look(ref internalLureCounter, "internalLureCounter", 0);
            Scribe_Values.Look(ref ConfiguredMode, "configuredMode", 3);
            Scribe_Values.Look(ref WardActive, "wardActive", true);
        }
    }

    public sealed class Task2DynamicInjectedComp : ThingComp
    {
        public int PaintSeed = 42;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref PaintSeed, "paintSeed", 0);
        }
    }

    private sealed class Task2DummyMainTabWindow : MainTabWindow
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private static void R3UniversalConvergenceChecks()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ShortDisconnectReplayService.Shared.ResetAll();

            // 1) CIL CompTick numeric accumulator exclusion: excludes continuousAirPressure & internalLureCounter
            //    written inside CompTick(), while retaining ConfiguredMode (int) and WardActive (bool)!
            var tickFields = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(Task2TickAccumulatorComp))
                .Select(static f => f.Name)
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            Check(tickFields.SequenceEqual(["ConfiguredMode", "WardActive"]),
                $"CompTick CIL scanner must exclude continuous numeric accumulators and retain [ConfiguredMode, WardActive], got [{string.Join(", ", tickFields)}]");

            // 2) Dynamically injected non-def.comps ThingComp (e.g. CustCol / MVCF on RK_Crossbow3013) produces 0 false ReferenceDrift/ComponentValueDrift
            var hostMap = CreateTestMap(616, 64);
            var clientMap = CreateTestMap(616, 64);
            Current.Game = CreateSingleMapGame(hostMap);
            Current.ProgramState = ProgramState.Playing;
            var pos = new IntVec3(14, 0, 14);

            var hBldg = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8101, pos, out var hComp);
            var cBldg = SpawnSyntheticBuilding(clientMap, _consoleDef!, 8101, pos, out var cComp);
            hComp!.ChargeLevel = 50;
            cComp!.ChargeLevel = 50;

            // Host lazily appends a non-def.comps runtime ThingComp into AllComps (Client does not have it)
            hBldg.AllComps.Add(new Task2DynamicInjectedComp { parent = hBldg, PaintSeed = 999 });

            var dynDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var dynDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(
                hostMap,
                new SectorDigestReport(910, 0, 616, SectorIntegrityReconciler.AllSectorsIndex, 1, false, dynDigests),
                910,
                0);
            Check(dynDiffs.Count == 0,
                "Non-def.comps lazily injected ThingComp must produce 0 false ReferenceDrift or ComponentValueDrift");

            // Value-only drift on canonical comp MUST NEVER set ReferenceDrift!
            cComp.ChargeLevel = 12;
            var valOnlyDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var valOnlyDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(
                hostMap,
                new SectorDigestReport(910, 0, 616, SectorIntegrityReconciler.AllSectorsIndex, 1, false, valOnlyDigests),
                910,
                0);
            Check(valOnlyDiffs.Count == 1 &&
                  valOnlyDiffs[0].Flags == IntegrityMismatchFlags.ComponentValueDrift &&
                  (valOnlyDiffs[0].Flags & IntegrityMismatchFlags.ReferenceDrift) == 0,
                "Value-only component mismatch must never set ReferenceDrift");
            cComp.ChargeLevel = 50;

            // 3) CompRefuelable integer-bucket fuel alignment with MirrorSyncPatches.ShouldPublishFuelConsumptionDelta
            //    (tested headless without triggering CompRefuelable's Waylith GLSL static material constructor)
            ulong fuelH1 = 14695981039346656037UL;
            ulong fuelH2 = 14695981039346656037UL;
            ulong fuelH3 = 14695981039346656037UL;
            ulong fuelHZeroA = 14695981039346656037UL;
            ulong fuelHZeroB = 14695981039346656037UL;
            SectorIntegrityReconciler.MixQuantizedRefuelableState(true, 19.12f, true, 20f, ref fuelH1);
            SectorIntegrityReconciler.MixQuantizedRefuelableState(true, 19.98f, true, 20f, ref fuelH2);
            SectorIntegrityReconciler.MixQuantizedRefuelableState(true, 14.12f, true, 20f, ref fuelH3);
            SectorIntegrityReconciler.MixQuantizedRefuelableState(true, 0.05f, true, 20f, ref fuelHZeroA);
            SectorIntegrityReconciler.MixQuantizedRefuelableState(true, 0.0f, true, 20f, ref fuelHZeroB);
            Check(fuelH1 == fuelH2,
                "Sub-integer CompRefuelable trickle (19.98 vs 19.12) must produce identical digest (0 false ComponentValueDrift)");
            Check(fuelH1 != fuelH3,
                "Integer-bucket CompRefuelable divergence (19.12 vs 14.12) must change digest");
            Check(fuelHZeroA != fuelHZeroB,
                "CompRefuelable exhaustion transition (0.05 -> 0.0) must change digest");

            // 4) Multi-entity > 192 KiB targeted repair automatically chunks across Reverify passes with 0 full-world snapshot reloads!
            string largeTag = new string('M', 75_000);
            var hChunk1 = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8201, pos, out var hc1);
            var hChunk2 = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8202, pos, out var hc2);
            var hChunk3 = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8203, pos, out var hc3);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 8201, pos, out _);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 8202, pos, out _);
            _ = SpawnSyntheticBuilding(clientMap, _consoleDef!, 8203, pos, out _);
            hc1!.ModeTag = largeTag + "_1";
            hc2!.ModeTag = largeTag + "_2";
            hc3!.ModeTag = largeTag + "_3";
            _ = hChunk1; _ = hChunk2; _ = hChunk3;

            int fallbacks = 0;
            byte[]? chunkWire1 = null;
            var preChunkDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, 0);
            var preChunkReport = new SectorDigestReport(910, 0, 616, 0, 10, IsReverify: false, preChunkDigests);
            var preChunkDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, preChunkReport, 910, 0);
            Check(preChunkDiffs.Count == 3, $"expected 3 oversized sector diffs, got {preChunkDiffs.Count}");

            bool pass1Sent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, preChunkReport, preChunkDiffs, 910, 0, currentStateSeq: 11, nowMs: 20_000,
                sendToPeer: (_, _, bytes) => { chunkWire1 = bytes; return true; },
                triggerFullSnapshotFallback: (_, _) => fallbacks++);
            Check(pass1Sent && fallbacks == 0 && chunkWire1 != null &&
                  chunkWire1.Length <= TargetedIntegrityRepairer.MaxPayloadBytesPerBatch,
                $"Oversized ~225 KiB sector repair must chunk <= 192 KiB with 0 snapshot fallbacks (fallbacks={fallbacks}, len={chunkWire1?.Length ?? -1})");

            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(chunkWire1!, out var chunkBatch1) && chunkBatch1 != null &&
                  chunkBatch1.Operations.Count is >= 1 and < 3,
                "Pass 1 chunk must contain 1..2 entities within 192 KiB cap");

            Current.Game = CreateSingleMapGame(clientMap);
            long clientSeq = 10;
            byte[]? reverify1Wire = null;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                chunkBatch1!, 910, 0, ref clientSeq, (_, bytes) => { reverify1Wire = bytes; return true; }) && reverify1Wire != null,
                "Client applies Pass 1 chunk and emits Reverify");

            Current.Game = CreateSingleMapGame(hostMap);
            Check(SectorIntegrityReconciler.TryDecodeDigestReport(reverify1Wire!, out var rev1Report) && rev1Report != null, "decode reverify 1");
            var remDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, rev1Report!, 910, 0);
            Check(remDiffs.Count > 0 && remDiffs.Count < 3, $"Reverify 1 must have remaining unchunked entity, got {remDiffs.Count}");

            byte[]? chunkWire2 = null;
            bool pass2Sent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, rev1Report!, remDiffs, 910, 0, currentStateSeq: 12, nowMs: 20_050,
                sendToPeer: (_, _, bytes) => { chunkWire2 = bytes; return true; },
                triggerFullSnapshotFallback: (_, _) => fallbacks++);
            Check(pass2Sent && fallbacks == 0 && chunkWire2 != null &&
                  chunkWire2.Length <= TargetedIntegrityRepairer.MaxPayloadBytesPerBatch,
                "Reverify immediately sends Pass 2 chunk without hitting sector cooldown or snapshot fallback");

            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(chunkWire2!, out var chunkBatch2) && chunkBatch2 != null, "decode chunk 2");
            Current.Game = CreateSingleMapGame(clientMap);
            byte[]? reverify2Wire = null;
            Check(TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                chunkBatch2!, 910, 0, ref clientSeq, (_, bytes) => { reverify2Wire = bytes; return true; }) && reverify2Wire != null,
                "Client applies Pass 2 chunk and emits final Reverify");

            Current.Game = CreateSingleMapGame(hostMap);
            Check(SectorIntegrityReconciler.TryDecodeDigestReport(reverify2Wire!, out var rev2Report) && rev2Report != null, "decode reverify 2");
            var finalDiffs = SectorIntegrityReconciler.Shared.EvaluateReport(hostMap, rev2Report!, 910, 0);
            Check(finalDiffs.Count == 0, $"All 3 oversized entities must converge to 0 diffs after chunked passes, got {finalDiffs.Count}");
            TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                3, hostMap, rev2Report!, finalDiffs, 910, 0, 12, 20_100, static (_, _, _) => true, (_, _) => fallbacks++);
            Check(fallbacks == 0 && TargetedIntegrityRepairer.Shared.RepairsConverged == 1,
                "Chunked multi-pass repair converges with 0 full-world reloads");

            // 5) 32 MiB ShortDisconnectReplayService journal retains > 6 MiB of frames without HistoryGapOrBaselineInvalid eviction
            Check(ShortDisconnectReplayService.MaxRetainedBytes >= 32 * 1024 * 1024 &&
                  ShortDisconnectReplayService.MaxRetainedFrames >= 8_192,
                "Replay journal caps must accommodate 32 MiB / 8,192 frames for 570-Mod 30s windows");
            byte[] frame100k = new byte[100 * 1024];
            for (int f = 0; f < 64; f++)
                ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, 616, frame100k, 1_000 + f * 10);
            Check(ShortDisconnectReplayService.Shared.OldestAvailableStateSeq == 1 &&
                  ShortDisconnectReplayService.Shared.CurrentHostStateSeq == 64,
                $"6.4 MiB of burst frames within 30s must remain contiguous from seq=1, got oldest={ShortDisconnectReplayService.Shared.OldestAvailableStateSeq}");

            // 6) R2-BUG-03: WindowLifecycleHub blocks MainTabWindow (except MainTabWindow_Menu) while Mirror world is loading/unready/null-map
            var dummyTab = Bare<Task2DummyMainTabWindow>();
            var menuTab = Bare<MainTabWindow_Menu>();
            Check(WindowLifecycleHub.ShouldBlockMirrorMainTabWhileWorldUnready(dummyTab, true, true, false, false),
                "MainTabWindow must be blocked while Mirror world is loading");
            Check(WindowLifecycleHub.ShouldBlockMirrorMainTabWhileWorldUnready(dummyTab, true, false, true, false),
                "MainTabWindow must be blocked when Find.CurrentMap is null on Mirror Client");
            Check(!WindowLifecycleHub.ShouldBlockMirrorMainTabWhileWorldUnready(dummyTab, true, false, true, true),
                "MainTabWindow must be allowed once Mirror world is ready with an active Map");
            Check(!WindowLifecycleHub.ShouldBlockMirrorMainTabWhileWorldUnready(menuTab, true, true, false, false),
                "MainTabWindow_Menu (Esc system menu) must remain accessible during Mirror loading");

            // 7) Token-boundary field filter: protects gameplay fields containing short stems ("mat", "anim", "mote", "age", "tick", "draw")
            Check(!SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("linkedAnimal") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("animalCount") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("materialCost") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("hematogenStored") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("damageTaken") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("curStageIndex") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("remoteTarget") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("ticketCount") &&
                  !SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("withdrawnAmount"),
                "Token-boundary matcher must never falsely exclude gameplay fields containing 'mat'/'anim'/'mote'/'age'/'tick'/'draw' substrings");
            Check(SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("cachedMat") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("animTimer") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("attachedMote") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("drawPos") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("ticksLeft") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("age") &&
                  SectorIntegrityReconciler.HasExcludedVisualOrLocalUiToken("<MatSingle>k__BackingField"),
                "Token-boundary matcher must exclude genuine render/animation/UI/tick tokens");

            // 8) Forward cross-entity reference in a single TargetedRepairBatch (op[0] references op[1] spawned later in the same batch)
            Current.Game = CreateSingleMapGame(hostMap);
            var hRefSource = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8301, new IntVec3(20, 0, 20), out var hRefComp);
            var hRefTarget = SpawnSyntheticBuilding(hostMap, _consoleDef!, 8302, new IntVec3(22, 0, 20), out _);
            hRefComp!.LinkedBeacon = hRefTarget;
            bool okSrc = ThingScribeSerializer.TrySerializeThing(hRefSource, out string xmlRefSource);
            bool okTgt = ThingScribeSerializer.TrySerializeThing(hRefTarget, out string xmlRefTarget);
            Check(okSrc && okTgt, "Serialize forward-referenced repair pair");

            Current.Game = CreateSingleMapGame(clientMap);
            long forwardSeq = 20;
            var forwardBatch = new TargetedRepairBatch(
                910, 0, 616, 0, 25,
                [
                    new TargetedRepairOp(RepairOpKind.SpawnOrReplace, 8301, _consoleDef!.defName, 20, 20, 0, 25, xmlRefSource),
                    new TargetedRepairOp(RepairOpKind.SpawnOrReplace, 8302, _consoleDef!.defName, 22, 20, 0, 25, xmlRefTarget)
                ]);
            bool forwardBatchOk = TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(
                forwardBatch, 910, 0, ref forwardSeq);
            var cSpawnedSource = EntityLookup.FindThingOnMap(clientMap, 8301) as ThingWithComps;
            var cSpawnedTarget = EntityLookup.FindThingOnMap(clientMap, 8302);
            Check(forwardBatchOk && forwardSeq == 25 &&
                  cSpawnedTarget != null &&
                  ReferenceEquals(cSpawnedSource?.GetComp<Task2ProbeBuildingComp>()?.LinkedBeacon, cSpawnedTarget),
                $"Forward cross-entity reference within one repair batch must converge in 1 pass and advance stateSeq (ok={forwardBatchOk}, seq={forwardSeq})");

            // 9) FeatureFaultRegistry structural key tolerates '|' in generated/obfuscated type or capability names
            var pipeRegistry = new FeatureFaultRegistry();
            var pipeKey = new FeatureFaultKey("sess|1", FeatureFaultRole.Client, "pkg|mod", "Ns.Type|Gen", "Cap|Draw", "OnGUI|Stage");
            for (int p = 0; p < 3; p++)
                pipeRegistry.ReportFailure(pipeKey, "PipeTest", 100 + p, FeatureFaultOperation.ReadOnlyOrLocal);
            Check(pipeRegistry.Evaluate(pipeKey, 200, FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.Paused &&
                  pipeRegistry.Snapshot("pkg|mod").Count == 1 &&
                  pipeRegistry.Snapshot("pkg|mod")[0].Identity == pipeKey,
                "FeatureFaultRegistry must isolate and snapshot keys containing '|' without delimiter exceptions");
        }
        finally
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }
}
