using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static class CompatM1ToM5Checks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField(Type type, string fieldName, object? target, object? value)
    {
        FieldInfo? fi = null;
        for (Type? cur = type; cur != null && fi == null; cur = cur.BaseType)
            fi = cur.GetField(fieldName, All | BindingFlags.DeclaredOnly);
        if (fi == null) throw new MissingFieldException(type.FullName, fieldName);
        fi.SetValue(target, value);
    }

    private static (Game Game, Map Map) CreateSyntheticMap(int mapId)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.components = new List<MapComponent>();
        var game = Bare<Game>();
        game.components = new List<GameComponent>();
        SetField(typeof(Game), "maps", game, new List<Map> { map });
        game.currentMapIndex = 0;
        game.playSettings = new PlaySettings();
        game.researchManager = new ResearchManager();
        return (game, map);
    }

    private static void MarkSpawnedOnMap0(Thing thing, Map map)
    {
        SetField(typeof(Thing), "mapIndexOrState", thing, (sbyte)0);
        if (!map.listerThings.AllThings.Contains(thing))
            map.listerThings.AllThings.Add(thing);
    }

    private static Pawn MakeSyntheticPawn(int id, ThingDef? def = null, string name = "Alice", long birthAbsTicks = 123456L)
    {
        var pawn = Bare<Pawn>();
        pawn.thingIDNumber = id;
        pawn.stackCount = 1;
        SetField(typeof(Thing), "mapIndexOrState", pawn, (sbyte)-1);
        pawn.def = def ?? new ThingDef
        {
            defName = "TestHuman_M1M5",
            thingClass = typeof(Pawn),
            category = ThingCategory.Pawn,
            destroyable = true,
            useHitPoints = false
        };
        pawn.gender = Gender.Female;
        pawn.Name = new NameSingle(name);
        var ageTracker = Bare<Pawn_AgeTracker>();
        SetField(typeof(Pawn_AgeTracker), "birthAbsTicksInt", ageTracker, birthAbsTicks);
        pawn.ageTracker = ageTracker;
        SetField(typeof(ThingWithComps), "comps", pawn, new List<ThingComp>());
        return pawn;
    }

    internal static void Run(Action<string, Action> run)
    {
        run("GridControls_SharedHookDragAndSpectator", SharedGridControls);
        run("M1_WindowUnloadExistingContainerPawn_RoutesMode2AndPreventsClone", M1_WindowUnloadExistingContainerPawn);
        run("M1_TrackedContainerWindowUnload_RestoresBeforeDiffAndEmitsZeroCloseDiff", M1_TrackedContainerWindowUnload);
        run("M1_DefenseInDepthHostDuplicatePawnGuard_FreshAllocAndDropGroups", M1_HostDuplicateGuardAndDropGroups);
        run("M1_UnsafeMirrorEditorWindow_AndSaveDebugGuards", M1_UnsafeMirrorEditorAndSaveDebugGuards);
        run("M2_HybridPawnAndGlobalDialog_EmitsBothDiffsWithoutPrematureReturn", M2_HybridPawnAndGlobalDialog);
        run("M3_ClientLocalReadOnlyDesignator_FailClosedAndAllowReadOnly", M3_ClientLocalReadOnlyDesignator);
        run("M3_ExpandableBlueprint_PlanRemoval_AndStandardDesignations", M3_ExpandableBlueprintAndPayloads);
        run("M3_DirectAddDesignationRelay_MouseGuard_AndCustomAreaExtraction", M3_DirectDesignationMouseAndArea);
        run("M4_WorldObjectAndCompTransferable_AutoDiscoveryAndHostExecution", M4_WorldObjectTransferableRelay);
        run("M5_ComponentOnGuiCircuitBreaker_ThreeFaultTripAndReset", M5_ComponentOnGuiCircuitBreaker);
        run("M5_UniversalGizmoInteractionObserver_DirectDragAndStatefulCommand", M5_GizmoInteractionObserver);
        run("M5_MultiplayerApiShim_TwelveParams_AndThingSubObjectLiveReference", M5_MpShim12ParamsAndThingSubObject);
        run("Wave1_MapCrossRefSurvivesWorldObjectsDomainRefresh", Wave1_MapCrossRefSurvivesWorldObjectsRefresh);
        run("Wave1_ShapePlanDesignator_SingleCellReplayAndMouseSplit", Wave1_ShapePlanDesignatorSingleCellReplay);
        run("Wave2_MirrorDesignatorGuard_MapMeshFaultIndependentOfGui", Wave2_MirrorDesignatorGuardMapMeshFault);
        run("Wave2_UnimplementedCellDesignator_AndCustomDefFieldSync", Wave2_UnimplementedCellAndCustomDefFieldSync);
        run("Wave2_TileTemperaturesRefresh_OnTickAdvanceAndBackwardsJump", Wave2_TileTemperaturesRefresh);
        run("Wave2_SnapshotPawnCollections_WorldMapComponentsAndHostOrphanPrune", Wave2_SnapshotPawnCollectionsWorldMapAndHost);
        run("Wave3_ColonistCustomCompProactiveSync_Over64CompsAndDeltaApply", Wave3_ColonistCustomCompProactiveSync);
        run("Wave4_WeatherAgeAdvancesOnTickSync_AndSignatureTracksTransition", Wave4_WeatherAgeSync);
        run("Wave4_GizmoInteractionObserver_PawnGearSwapRelayAndHostExecution", Wave4_GizmoPawnGearSwapRelay);
        run("Iter3_StatefulCommandDirectProcessInputObservation_RepaintAndNoDoubleEmit", Iter3_StatefulCommandDirectObservation);
        run("T6_12a_FloatMenuTradeContextGuard_AndDiagnostics", T6_12a_FloatMenuTradeContextGuard_AndDiagnostics);
        run("T6_12b_GizmoControlClassification_AndIdleRepaintZeroXml", T6_12b_GizmoControlClassification_AndIdleRepaintZeroXml);
        run("T6_12c_StandardCommandSkipsXmlObserver_NoDoubleEmit", T6_12c_StandardCommandSkipsXmlObserver_NoDoubleEmit);
        run("T6_12d_DragCancelWindowOverlay_AndGearIdentityPreserved", T6_12d_DragCancelWindowOverlay_AndGearIdentityPreserved);
    }

    // ==================== M1 Tests ====================

    private static void M1_WindowUnloadExistingContainerPawn()
    {
        UniversalConfigDialogRelay.ResetForTest();
        UniversalWindowSideEffectRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5101);
            Current.Game = game;

            var emitted = new List<(int MapId, int TargetId, int Scope, string DefName, string Xml)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, mapId, _, targetId, intParam, defName, xml) =>
                emitted.Add((mapId, targetId, intParam, defName, xml));

            var vehicle = new FakeVehicleCarrierThing
            {
                thingIDNumber = 5110,
                def = new ThingDef { defName = "TestVehicle_M1", thingClass = typeof(FakeVehicleCarrierThing), category = ThingCategory.Building }
            };
            MarkSpawnedOnMap0(vehicle, map);

            var passenger = MakeSyntheticPawn(5120, name: "PassengerOne", birthAbsTicks: 99001L);
            vehicle.innerContainer.InnerListForReading.Add(passenger);
            passenger.holdingOwner = vehicle.innerContainer;
            Check(!passenger.Spawned && passenger.holdingOwner == vehicle.innerContainer, "Passenger should be held inside container");

            var win = Bare<FakeZeroPawnWindow>();
            UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(win, () =>
            {
                // Simulate a mod passenger-unload dialog: removes from ThingOwner then calls GenSpawn.Spawn
                UniversalWindowSideEffectRelay.NotifyContainerRemovalForTest(vehicle.innerContainer, passenger);
                vehicle.innerContainer.InnerListForReading.Remove(passenger);
                passenger.holdingOwner = null;

                bool allowOriginal = UniversalWindowSideEffectRelay.InvokeGenSpawnPrefixForTest(
                    passenger,
                    new IntVec3(14, 0, 22),
                    map,
                    Rot4.South,
                    WipeMode.Vanish,
                    forbidLeavings: false,
                    out Thing retThing);
                Check(!allowOriginal && ReferenceEquals(retThing, passenger),
                    "Existing passenger unload must be intercepted on Client without running local GenSpawn");
            });

            Check(!passenger.Destroyed, "Existing passenger must NEVER be destroyed/discarded on Client");
            Check(vehicle.innerContainer.Contains(passenger),
                "Existing passenger should be restored into client container until authoritative Host sync arrives");
            Check(emitted.Count == 1 && emitted[0].Scope == 7 && emitted[0].TargetId == 5120,
                $"Expected single Scope=7 ExistingEntitySpawn action (actual={emitted.Count})");

            Check(UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(emitted[0].Xml, out var batch),
                "Mode 2 WindowSpawnBatchPayload must decode");
            Check(batch.Mode == UniversalWindowSideEffectRelay.WindowSpawnModeExistingEntity &&
                  batch.CellX == 14 && batch.CellZ == 22 && batch.ThingXmls.Count == 1,
                $"Expected Mode=2 batch with 1 descriptor, got mode={batch.Mode}");
            Check(UniversalWindowSideEffectRelay.TryDecodeExistingEntitySpawnDescriptor(
                      batch.ThingXmls[0], out int thingId, out int holderRootId, out string holderPath, out string defName) &&
                  thingId == 5120 && holderRootId == 5110 && holderPath.Length == 64 && defName == "TestHuman_M1M5",
                $"Decoded existing entity descriptor mismatch: '{batch.ThingXmls[0]}'");

            // Descriptor negative validation
            Check(!UniversalWindowSideEffectRelay.TryDecodeExistingEntitySpawnDescriptor("BAD|1|2||X", out _, out _, out _, out _),
                "Malformed descriptor header must fail");
            Check(!UniversalWindowSideEffectRelay.TryDecodeExistingEntitySpawnDescriptor("EID1|-1|2||X", out _, out _, out _, out _),
                "Negative thingId descriptor must fail");
            Check(!UniversalWindowSideEffectRelay.TryDecodeExistingEntitySpawnDescriptor("EID1|1|2|shortpath|X", out _, out _, out _, out _),
                "Invalid holderPath length must fail");
        }
        finally
        {
            UniversalWindowSideEffectRelay.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    private static void M1_TrackedContainerWindowUnload()
    {
        UniversalConfigDialogRelay.ResetForTest();
        UniversalWindowSideEffectRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5109);
            Current.Game = game;

            var emitted = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string Xml)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, _, xml) =>
                emitted.Add((kind, targetId, intParam, xml));

            var vehicle = new FakeVehicleCarrierThing
            {
                thingIDNumber = 5190,
                def = new ThingDef { defName = "TestTrackedVehicle_M1", thingClass = typeof(FakeVehicleCarrierThing), category = ThingCategory.Building }
            };
            var passengerComp = new FakeTrackedPassengerComp { parent = vehicle };
            passengerComp.innerContainer = new ThingOwner<Thing>(passengerComp);
            SetField(typeof(ThingWithComps), "comps", vehicle, new List<ThingComp> { passengerComp });
            MarkSpawnedOnMap0(vehicle, map);

            var passenger = MakeSyntheticPawn(5191, name: "DriverBob", birthAbsTicks: 88001L);
            passengerComp.innerContainer.InnerListForReading.Add(passenger);
            passenger.holdingOwner = passengerComp.innerContainer;

            // Window uniquely bound to vehicle and tracked by UniversalConfigDialogRelay (like Dialog_ManagePassengers)
            var win = Bare<FakeTrackedVehicleWindow>();
            win.Vehicle = vehicle;
            UniversalConfigDialogRelay.TrackDialogOpenForTest(win);

            UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(win, () =>
            {
                UniversalWindowSideEffectRelay.NotifyContainerRemovalForTest(passengerComp.innerContainer, passenger);
                passengerComp.innerContainer.InnerListForReading.Remove(passenger);
                passenger.holdingOwner = null;

                bool allowOriginal = UniversalWindowSideEffectRelay.InvokeGenSpawnPrefixForTest(
                    passenger,
                    new IntVec3(16, 0, 19),
                    map,
                    Rot4.North,
                    WipeMode.Vanish,
                    forbidLeavings: false,
                    out _);
                Check(!allowOriginal, "Tracked container unload must be intercepted on Client");
            });

            Check(passengerComp.innerContainer.Contains(passenger),
                "Passenger must be restored into tracked container comp on Client");
            Check(emitted.Count == 1 &&
                  emitted[0].Kind == ColonyStateActionKind.ModGlobalComponentScribe &&
                  emitted[0].IntParam == 7,
                $"Tracked container unload must emit ONLY Mode 2 spawn with ZERO premature ThingCompScribe wipe (actual count={emitted.Count}, kinds={string.Join(",", emitted.Select(e => e.Kind))})");

            // Simulate window close: must emit ZERO bogus re-insertion ThingCompScribe diff
            emitted.Clear();
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: false);
            Check(emitted.Count == 0,
                $"Closing tracked vehicle window after unload must emit 0 diffs (actual={emitted.Count})");

            // Also verify DropThingGroupsNear restores existing passenger before flushing tracked diffs
            emitted.Clear();
            UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(win, () =>
            {
                UniversalWindowSideEffectRelay.NotifyContainerRemovalForTest(passengerComp.innerContainer, passenger);
                passengerComp.innerContainer.InnerListForReading.Remove(passenger);
                passenger.holdingOwner = null;

                bool allowDrop = UniversalWindowSideEffectRelay.InvokeDropThingGroupsPrefixForTest(
                    new IntVec3(16, 0, 19), map, new List<List<Thing>> { new() { passenger } });
                Check(!allowDrop, "DropThingGroupsNear for tracked container unload must be intercepted");
            });
            Check(passengerComp.innerContainer.Contains(passenger),
                "Passenger must be restored into tracked container comp after DropThingGroupsNear");
            Check(emitted.Count == 1 &&
                  emitted[0].Kind == ColonyStateActionKind.ModGlobalComponentScribe &&
                  emitted[0].IntParam == 7,
                $"DropThingGroupsNear unload must emit ONLY Mode 2 spawn with ZERO premature ThingCompScribe wipe (actual={emitted.Count})");
        }
        finally
        {
            UniversalWindowSideEffectRelay.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    private static void M1_HostDuplicateGuardAndDropGroups()
    {
        UniversalConfigDialogRelay.ResetForTest();
        UniversalWindowSideEffectRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5102);
            Current.Game = game;

            var humanDef = new ThingDef
            {
                defName = "TestHuman_M1Dup",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                destroyable = true,
                useHitPoints = false
            };

            // 1. Defense-in-depth Host duplicate Pawn detection
            var vehicle = new FakeVehicleCarrierThing
            {
                thingIDNumber = 5210,
                def = new ThingDef { defName = "TestVehicle_M1Dup", thingClass = typeof(FakeVehicleCarrierThing), category = ThingCategory.Building }
            };
            MarkSpawnedOnMap0(vehicle, map);

            var liveHostPawn = MakeSyntheticPawn(5220, humanDef, name: "Rex", birthAbsTicks: 444444L);
            vehicle.innerContainer.InnerListForReading.Add(liveHostPawn);
            liveHostPawn.holdingOwner = vehicle.innerContainer;

            var duplicateClone = MakeSyntheticPawn(5220, humanDef, name: "Rex", birthAbsTicks: 444444L);
            Check(UniversalWindowSideEffectRelay.TryFindExistingHostPawnDuplicate(map, duplicateClone, out var foundExisting) &&
                  ReferenceEquals(foundExisting, liveHostPawn),
                "Matching held Host pawn must be detected by defense-in-depth duplicate guard");

            // Different BirthAbsTicks must NOT false-match (protects newly created unnamed animals/pawns)
            var distinctSameIdPawn = MakeSyntheticPawn(5220, humanDef, name: "Rex", birthAbsTicks: 999999L);
            Check(!UniversalWindowSideEffectRelay.TryFindExistingHostPawnDuplicate(map, distinctSameIdPawn, out _),
                "Different BirthAbsTicks pawn must not false-match existing Host pawn");

            // 2. Freshly client-allocated item is NOT misclassified as an existing Host entity
            var itemDef = new ThingDef
            {
                defName = "TestItem_M1Fresh",
                thingClass = typeof(FakeDeliveryFlyerThing),
                category = ThingCategory.Item,
                destroyable = true,
                useHitPoints = false
            };
            if (DefDatabase<ThingDef>.GetNamedSilentFail(itemDef.defName) == null)
                DefDatabase<ThingDef>.Add(itemDef);

            var freshItem = new FakeDeliveryFlyerThing { def = itemDef, thingIDNumber = 5220, CargoManifest = "FreshLoot" };
            UniversalWindowSideEffectRelay.MarkClientFreshlyAllocatedForTest(freshItem);
            Check(!UniversalWindowSideEffectRelay.TryClassifyExistingHostEntityForSpawn(freshItem, map, out _),
                "Client-freshly-allocated item must never be classified as an existing Host entity");

            // 3. DropThingGroupsNear interception: existing held entity -> Mode 2 (kept alive), fresh item -> Mode 0 (cleaned up)
            var emitted = new List<(int MapId, int TargetId, int Scope, string DefName, string Xml)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, mapId, _, targetId, intParam, defName, xml) =>
                emitted.Add((mapId, targetId, intParam, defName, xml));

            var win = Bare<FakeZeroPawnWindow>();
            UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(win, () =>
            {
                var groups = new List<List<Thing>>
                {
                    new() { liveHostPawn, freshItem }
                };
                bool allowOriginal = UniversalWindowSideEffectRelay.InvokeDropThingGroupsPrefixForTest(
                    new IntVec3(8, 0, 9), map, groups);
                Check(!allowOriginal, "DropThingGroupsNear inside mod window must be intercepted on Client");
            });

            Check(!liveHostPawn.Destroyed, "Existing held entity in DropThingGroupsNear must remain alive on Client");
            Check(freshItem.Destroyed, "Fresh client item in DropThingGroupsNear must be cleaned up after relay");
            Check(emitted.Count == 2 && emitted.All(e => e.Scope == 7),
                $"Expected 2 Scope=7 actions (1 Mode 2 existing + 1 Mode 0 drop pod), got {emitted.Count}");
            Check(UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(emitted[0].Xml, out var b0) &&
                  b0.Mode == UniversalWindowSideEffectRelay.WindowSpawnModeExistingEntity,
                "First DropThingGroupsNear emission should route existing entity as Mode 2");
            Check(UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(emitted[1].Xml, out var b1) &&
                  b1.Mode == UniversalWindowSideEffectRelay.WindowSpawnModeDropPod &&
                  b1.ThingXmls.Count == 1 && b1.ThingXmls[0].Contains("FreshLoot", StringComparison.Ordinal),
                "Second DropThingGroupsNear emission should route fresh item as Mode 0");
        }
        finally
        {
            UniversalWindowSideEffectRelay.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    private static void M1_UnsafeMirrorEditorAndSaveDebugGuards()
    {
        Check(UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(FakeDefMutatingEditorWindow)),
            "Window calling DefDatabase<ThingDef>.Add must be blocked on Mirror Client");
        Check(UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(FakeSaveGameEditorWindow)),
            "Window calling GameDataSaveLoader.SaveGame must be blocked on Mirror Client");
        Check(UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(FakeDebugToolEditorWindow)),
            "Window writing DebugTools.curTool must be blocked on Mirror Client");
        Check(!UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(FakeZeroPawnWindow)),
            "Normal gameplay mod window must NOT be blocked");
        Check(!UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(FakeSinglePawnWindow)),
            "Normal bound-pawn mod window must NOT be blocked");

        // GameDataSaveLoader.SaveGame mirror gate
        Check(MirrorClientPatches.ShouldBlockSaveGameOnMirror(isMirrorLoading: false, isCurrentGameMirror: true),
            "SaveGame must be blocked on active Mirror Client");
        Check(MirrorClientPatches.ShouldBlockSaveGameOnMirror(isMirrorLoading: true, isCurrentGameMirror: false),
            "SaveGame must be blocked during Mirror load");
        Check(!MirrorClientPatches.ShouldBlockSaveGameOnMirror(isMirrorLoading: false, isCurrentGameMirror: false),
            "SaveGame must remain allowed on Host / single-player");

        // DebugTools.curTool cleared on Mirror Client while leaving curMeasureTool intact
        var prevTool = DebugTools.curTool;
        var prevMeasure = DebugTools.curMeasureTool;
        try
        {
            var dummyTool = Bare<DebugTool>();
            var dummyMeasure = Bare<MeasureTool>();
            DebugTools.curTool = dummyTool;
            DebugTools.curMeasureTool = dummyMeasure;

            Check(!MirrorClientPatches.TryClearMirrorDebugTool(isCurrentGameMirror: false, isApplyingRemote: false) &&
                  ReferenceEquals(DebugTools.curTool, dummyTool),
                "Non-mirror game must keep DebugTools.curTool");
            Check(!MirrorClientPatches.TryClearMirrorDebugTool(isCurrentGameMirror: true, isApplyingRemote: true) &&
                  ReferenceEquals(DebugTools.curTool, dummyTool),
                "Remote apply scope must not clear DebugTools.curTool");
            Check(MirrorClientPatches.TryClearMirrorDebugTool(isCurrentGameMirror: true, isApplyingRemote: false) &&
                  DebugTools.curTool == null &&
                  ReferenceEquals(DebugTools.curMeasureTool, dummyMeasure),
                "Mirror Client must clear DebugTools.curTool while preserving read-only curMeasureTool");
        }
        finally
        {
            DebugTools.curTool = prevTool;
            DebugTools.curMeasureTool = prevMeasure;
        }
    }

    // ==================== M2 Tests ====================

    private static void M2_HybridPawnAndGlobalDialog()
    {
        UniversalConfigDialogRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5201);
            var globalComp = new StatefulModGameComponent(game) { Stage = 10 };
            game.components.Add(globalComp);
            Current.Game = game;

            var pawn = MakeSyntheticPawn(5209, name: "Mage", birthAbsTicks: 1000L);
            var pawnComp = new FakeKeepStatefulComp { parent = pawn, Charge = 5, Mode = "Arcane" };
            pawn.AllComps.Add(pawnComp);
            MarkSpawnedOnMap0(pawn, map);

            var emitted = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string DefName, string Xml)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, defName, xml) =>
                emitted.Add((kind, targetId, intParam, defName, xml));

            var win = Bare<FakeSinglePawnWindow>();
            win.SetPawn(pawn);
            UniversalConfigDialogRelay.TrackDialogOpenForTest(win);

            // 1. Hybrid mutation: mutate BOTH Pawn ThingComp AND Global GameComponent
            pawnComp.Charge = 42;
            globalComp.Stage = 77;
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);

            Check(emitted.Count == 2, $"Hybrid Pawn+Global dialog must emit 2 diffs, got {emitted.Count}");
            Check(emitted.Any(e => e.Kind == ColonyStateActionKind.ThingCompScribe && e.TargetId == 5209 && e.Xml.Contains("42", StringComparison.Ordinal)),
                "Hybrid flush must include Pawn ThingCompScribe diff");
            Check(emitted.Any(e => e.Kind == ColonyStateActionKind.ModGlobalComponentScribe && e.IntParam == 0 && e.Xml.Contains("77", StringComparison.Ordinal)),
                "Hybrid flush must ALSO include Global GameComponent Scope=0 diff (no premature early return)");

            // 2. Second flush with no further mutation must emit 0 actions
            emitted.Clear();
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Check(emitted.Count == 0, $"Unchanged hybrid dialog re-flush must emit 0 actions, got {emitted.Count}");

            // 3. Pawn-only edit must emit ONLY ThingCompScribe and 0 global packets
            pawnComp.Charge = 99;
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
            Check(emitted.Count == 1 && emitted[0].Kind == ColonyStateActionKind.ThingCompScribe,
                $"Pawn-only mutation must emit only 1 ThingCompScribe action (actual={emitted.Count})");
        }
        finally
        {
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    // ==================== M3 Tests ====================

    private static void M3_ClientLocalReadOnlyDesignator()
    {
        // Pure read-only / selection designators must pass through locally
        Check(UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeSelectSimilarDesignator>()),
            "Selector-only SelectSimilar designator must be client-local read-only");
        Check(UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakePipetteDesignator>()),
            "Read-only Pipette designator must be client-local read-only");
        Check(UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeCollapsibleGroupDesignator>()),
            "Read-only Collapsible group designator must be client-local read-only");

        // Fail-closed: vanilla mutating designators MUST NEVER be classified as client-local read-only
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<Designator_Mine>()),
            "Vanilla Designator_Mine must NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<Designator_Plan_Add>()),
            "Vanilla Designator_Plan_Add must NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<Designator_AreaAllowedExpand>()),
            "Vanilla Designator_AreaAllowedExpand must NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeAreaHomeSubclassDesignator>()),
            "Mod subclass of Designator_AreaHome must NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeStripSubclassDesignator>()),
            "Mod subclass of Designator_Strip must NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeOpenSubclassDesignator>()),
            "Mod subclass of Designator_Open must NOT be client-local read-only");

        // Fail-closed: a mod designator named Eyedropper/SelectSimilar that mutates designations or spawns MUST be rejected!
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeEvilEyedropperDesignator>()),
            "Mutating designator with Eyedropper name must FAIL CLOSED and NOT be client-local read-only");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeEvilSelectSimilarSpawnDesignator>()),
            "GenSpawn-calling designator with SelectSimilar name must FAIL CLOSED");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeExternalHelperDeselectDesignator>()),
            "One-shot mutating designator calling external helper + DesignatorManager.Deselect() must FAIL CLOSED");
        Check(!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(Bare<FakeStaticFieldMutatorEyedropperDesignator>()),
            "Eyedropper-named designator storing to external static field must FAIL CLOSED");
    }

    private static void M3_ExpandableBlueprintAndPayloads()
    {
        Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakePlanningExtendedDesignator>()),
            "PlanningExtended designator must be recognized as expandable");
        Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakePrefabDesignator>()),
            "Prefab designator must be recognized as expandable");
        Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeProjectionDesignator>()),
            "Projection designator must be recognized as expandable");
        Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeEavesBlueprintDesignator>()),
            "Custom mod designator placing blueprints via GenConstruct must be recognized as expandable");
        Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakePipeDeconstructDesignator>()),
            "Custom mod designator adding only standard designations must be recognized as expandable");

        // Existing negative guard & world-mutating / mouse-dependent designators must stay excluded
        Check(!UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeParameterizedTerraformDesignator>()),
            "FakeParameterizedTerraformDesignator must remain excluded from blueprint expansion");
        Check(!UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeDirectSpawnDesignator>()),
            "Designator calling GenSpawn.Spawn directly must NOT be classified as expandable blueprint");
        Check(!UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeMouseOnlyHaulDesignator>()),
            "MouseMapPosition-dependent designator must NOT be classified as expandable blueprint");
        Check(!UniversalIntentPatches.IsExpandableBlueprintDesignator(Bare<FakeMixedDesignationAndExternalMutatorDesignator>()),
            "Designator calling AddDesignation + uninspected external mutator must NOT be classified as expandable blueprint");

        // Verify BuildBatchedBlueprintPayloads supports plan removals + standard designations (cell & thing targets)
        int seq = 0;
        var payloads = UniversalIntentPatches.BuildBatchedBlueprintPayloads(
            epoch: 77L,
            mapId: 3,
            builds: Array.Empty<(string, string, byte, GridCell)>(),
            plans: new[] { ("PlanColor_Blue", new GridCell(1, 2)) },
            nextSeq: () => ++seq,
            planRemovals: new[] { new GridCell(4, 5), new GridCell(4, 6) },
            standardDesignations: new[]
            {
                (typeof(Designator_Mine).FullName!, -1, new GridCell(10, 11)),
                (typeof(Designator_Mine).FullName!, -1, new GridCell(10, 12)),
                (typeof(Designator_Deconstruct).FullName!, 8801, default(GridCell))
            });

        Check(payloads.Count == 4, $"Expected 4 batched payloads (plan add, plan remove, mine cells, deconstruct thing), got {payloads.Count}");
        Check(payloads[0].DesignatorTypeName == typeof(Designator_Plan_Add).FullName && payloads[0].StuffDefName == "PlanColor_Blue",
            "First payload must be Plan_Add");
        Check(payloads[1].DesignatorTypeName == typeof(Designator_Plan_Remove).FullName && payloads[1].Cells.Length == 2 && payloads[1].IsMultiCell,
            "Second payload must be batched Plan_Remove");
        Check(payloads.Any(p => p.DesignatorTypeName == typeof(Designator_Deconstruct).FullName && p.TargetThingId == 8801),
            "Thing-targeted Deconstruct payload missing");
        Check(payloads.Any(p => p.DesignatorTypeName == typeof(Designator_Mine).FullName && p.Cells.Length == 2 && p.IsMultiCell),
            "Batched cell-targeted Mine payload missing");
    }

    private static void M3_DirectDesignationMouseAndArea()
    {
        var prevMineDef = DesignationDefOf.Mine;
        var prevOverride = UniversalIntentPatches.TestDesignatorSendOverride;
        try
        {
            var mineDef = prevMineDef ?? new DesignationDef { defName = "Mine" };
            DesignationDefOf.Mine = mineDef;

            var sent = new List<DesignatorInvokePayload>();
            UniversalIntentPatches.TestDesignatorSendOverride = p => sent.Add(p);

            var (_, map) = CreateSyntheticMap(5301);
            var dm = Bare<DesignationManager>();
            SetField(typeof(DesignationManager), "map", dm, map);

            bool allow1 = UniversalIntentPatches.InvokeAddDesignationPrefixForTest(dm, new Designation(new IntVec3(3, 0, 4), mineDef));
            bool allow2 = UniversalIntentPatches.InvokeAddDesignationPrefixForTest(dm, new Designation(new IntVec3(3, 0, 5), mineDef));
            bool allow3 = UniversalIntentPatches.InvokeAddDesignationPrefixForTest(dm, new Designation(new IntVec3(3, 0, 6), mineDef));
            Check(!allow1 && !allow2 && !allow3,
                "Direct DesignationManager.AddDesignation on Client must suppress local mutation");

            UniversalIntentPatches.FlushPendingDirectDesignations();
            Check(sent.Count == 1 &&
                  sent[0].MapId == 5301 &&
                  sent[0].DesignatorTypeName == typeof(Designator_Mine).FullName &&
                  sent[0].IsMultiCell &&
                  sent[0].Cells.Length == 3,
                $"Expected 1 batched Designator_Mine payload with 3 cells (actual count={sent.Count})");

            // PLAY-06 component update guard: client-side mod update AddDesignation must suppress without relaying
            Check(UniversalIntentPatches.ShouldSuppressDirectDesignationWithoutRelay(
                    isMirrorClient: true, isApplyingRemote: false, isRunningMirrorModComponentUpdate: true),
                "Client PLAY-06 mod component update AddDesignation must suppress without relaying");
            Check(!UniversalIntentPatches.ShouldSuppressDirectDesignationWithoutRelay(
                    isMirrorClient: true, isApplyingRemote: false, isRunningMirrorModComponentUpdate: false),
                "Interactive client AddDesignation outside mod component update should still relay");

            // Mouse-position guard
            Check(UniversalIntentPatches.UsesClientOnlyMousePositionInDesignate(typeof(FakeMouseOnlyHaulDesignator)),
                "Designator calling UI.MouseMapPosition must be detected by client-only mouse guard");
            Check(!UniversalIntentPatches.UsesClientOnlyMousePositionInDesignate(typeof(FakePipeDeconstructDesignator)),
                "Normal designator without UI.MouseMapPosition must not trip mouse guard");

            // Custom Area extraction
            var customArea = Bare<Area_Allowed>();
            customArea.ID = 44;
            var customAreaDes = new FakeCustomAreaDesignator { TargetArea = customArea };
            Check(UniversalIntentPatches.TryExtractCustomDesignatorArea(customAreaDes, out var extracted) &&
                  ReferenceEquals(extracted, customArea),
                "Custom non-AreaAllowed designator with Area field must expose its Area for Host relay");
        }
        finally
        {
            UniversalIntentPatches.FlushPendingDirectDesignations();
            UniversalIntentPatches.TestDesignatorSendOverride = prevOverride;
            DesignationDefOf.Mine = prevMineDef;
        }
    }

    // ==================== M4 Tests ====================

    private static void M4_WorldObjectTransferableRelay()
    {
        var harmony = new Harmony("rimcoop.test.m4_world_cargo");
        var prevGame = Current.Game;
        try
        {
            // 1. Auto-discovery accepts 1-2 WorldObject/WorldObjectComp owners and rejects ambiguous combinations
            Check(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeWorldOutpostCargoWindow)),
                "Two-WorldObject (Caravan + Outpost) cargo window must auto-register");
            Check(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeOutpostCompDeliveryWindow)),
                "Single-WorldObjectComp delivery window with DoTransfer() must auto-register");
            Check(!UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeThreeWorldObjectCargoWindow)),
                "Three-WorldObject window must be rejected");
            Check(!UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeMixedThingAndWorldCargoWindow)),
                "Mixed Thing + WorldObject window must be rejected");

            // 2. Host-side TryExecuteWorldCargoWindowAccept & ReconstructWorldObjectTransferables
            var (game, _) = CreateSyntheticMap(5401);
            var world = Bare<World>();
            world.worldObjects = Bare<WorldObjectsHolder>();
            var allWorldObjects = new List<WorldObject>();
            SetField(typeof(WorldObjectsHolder), "worldObjects", world.worldObjects, allWorldObjects);
            game.World = world;
            Current.Game = game;

            var outpost = Bare<FakeOutpostWorldObject>();
            outpost.ID = 801;
            outpost.def = new WorldObjectDef { defName = "TestOutpost_M4" };
            var outpostComp = new FakeOutpostCargoComp { parent = outpost };
            outpostComp.innerContainer = new ThingOwner<Thing>(outpostComp);
            SetField(typeof(WorldObject), "comps", outpost, new List<WorldObjectComp> { outpostComp });
            allWorldObjects.Add(outpost);

            var steel = Bare<Thing>();
            SetField(typeof(Thing), "mapIndexOrState", steel, (sbyte)-1);
            steel.thingIDNumber = 9101;
            steel.stackCount = 45;
            steel.def = new ThingDef { defName = "Steel_M4", stackLimit = 75, category = ThingCategory.Item };
            outpostComp.innerContainer.InnerListForReading.Add(steel);
            steel.holdingOwner = outpostComp.innerContainer;

            string compKey = ComponentIdentity.Key(outpostComp);
            FakeOutpostCompDeliveryWindow.LastCommittedCount = -1;
            FakeOutpostCompDeliveryWindow.LastCommittedThingId = -1;
            FakeOutpostCompDeliveryWindow.LastCommittedComp = null;

            bool ok = UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(
                typeof(FakeOutpostCompDeliveryWindow).FullName!,
                "DoTransfer",
                new[] { 801 },
                new[] { compKey },
                "9101:20");
            Check(ok, "TryExecuteWorldCargoWindowAccept must succeed for valid Host WorldObjectComp");
            Check(ReferenceEquals(FakeOutpostCompDeliveryWindow.LastCommittedComp, outpostComp) &&
                  FakeOutpostCompDeliveryWindow.LastCommittedThingId == 9101 &&
                  FakeOutpostCompDeliveryWindow.LastCommittedCount == 20,
                $"World cargo commit mismatch: thingId={FakeOutpostCompDeliveryWindow.LastCommittedThingId}, count={FakeOutpostCompDeliveryWindow.LastCommittedCount}");

            // Missing WorldObject / missing comp key must fail closed with zero NRE
            Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(
                    typeof(FakeOutpostCompDeliveryWindow).FullName!,
                    "DoTransfer",
                    new[] { 9999 },
                    new[] { compKey },
                    "9101:20"),
                "Missing WorldObject ID must fail closed without throwing");
            Check(!UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(
                    typeof(FakeOutpostCompDeliveryWindow).FullName!,
                    "DoTransfer",
                    new[] { 801 },
                    new[] { "NonExistentCompKey" },
                    "9101:20"),
                "Missing WorldObjectComp key must fail closed without throwing");
            SetField(typeof(WorldObject), "destroyed", outpost, true);
            Check(outpost.Destroyed &&
                  !UniversalTransferableRelay.TryExecuteWorldCargoWindowAccept(
                    typeof(FakeOutpostCompDeliveryWindow).FullName!,
                    "DoTransfer",
                    new[] { 801 },
                    new[] { compKey },
                    "9101:20"),
                "Destroyed WorldObject must fail closed without throwing");
        }
        finally
        {
            harmony.UnpatchAll("rimcoop.test.m4_world_cargo");
            Current.Game = prevGame;
        }
    }

    // ==================== M5 Tests ====================

    private static void M5_ComponentOnGuiCircuitBreaker()
    {
        MirrorClientPatches.ResetMirrorModUpdateFaults();
        try
        {
            var typeA = typeof(FakeOnGuiFaultCompA);
            Check(MirrorClientPatches.ShouldRunMirrorComponentOnGui(typeA) && !MirrorClientPatches.IsMirrorComponentOnGuiFaulted(typeA),
                "Fresh component type must be allowed in OnGUI");

            // 2 faults followed by 1 success resets consecutive fault count
            Check(!MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeA, () => throw new InvalidOperationException("fault 1")),
                "Fault 1 must be caught");
            Check(!MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeA, () => throw new InvalidOperationException("fault 2")),
                "Fault 2 must be caught");
            Check(!MirrorClientPatches.IsMirrorComponentOnGuiFaulted(typeA),
                "2 faults must not trip 3-fault breaker");

            int healthyCalls = 0;
            Check(MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeA, () => healthyCalls++) && healthyCalls == 1,
                "Healthy OnGUI run must succeed and reset fault counter");

            // 3 consecutive faults trips breaker
            for (int i = 0; i < 3; i++)
            {
                Check(!MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeA, () => throw new InvalidOperationException($"trip {i}")),
                    $"Consecutive fault {i + 1} must be caught");
            }
            Check(MirrorClientPatches.IsMirrorComponentOnGuiFaulted(typeA) && !MirrorClientPatches.ShouldRunMirrorComponentOnGui(typeA),
                "3 consecutive faults must trip OnGUI circuit breaker");

            int postTripCalls = 0;
            Check(!MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeA, () => postTripCalls++) && postTripCalls == 0,
                "Tripped component type must be skipped completely");

            // Core component type remains runnable while healthy
            int coreCalls = 0;
            Check(MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeof(GameComponent), () => coreCalls++) && coreCalls == 1,
                "Core component OnGUI must remain runnable when healthy");

            // Reset restores eligibility
            MirrorClientPatches.ResetMirrorModUpdateFaults();
            Check(MirrorClientPatches.ShouldRunMirrorComponentOnGui(typeA) && !MirrorClientPatches.IsMirrorComponentOnGuiFaulted(typeA),
                "ResetMirrorModUpdateFaults must clear OnGUI breaker state");
        }
        finally
        {
            MirrorClientPatches.ResetMirrorModUpdateFaults();
        }
    }

    private static void SharedGridControls()
    {
        var h = new Harmony("rimcoop.test.grid.controls");
        var prevGame = Current.Game;
        var previousEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var spectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        var dragging = typeof(MechCarrierGizmo).GetField("draggingBar", All)!;
        var previousDrag = dragging.GetValue(null);
        try
        {
            UniversalGizmoInteractionObserver.ResetForTest();
            UniversalGizmoInteractionObserver.ApplyAll(h);
            Check(h.GetPatchedMethods().Any(m => m.DeclaringType == typeof(GizmoGridDrawer)), "missing grid hook");
            var (game, map) = CreateSyntheticMap(6001);
            Current.Game = game;
            var pawn = MakeSyntheticPawn(6002);
            MarkSpawnedOnMap0(pawn, map);
            var tracker = Bare<Pawn_PsychicEntropyTracker>();
            typeof(Pawn_PsychicEntropyTracker).GetFields(All).Single(f => f.FieldType == typeof(Pawn) && !f.IsStatic).SetValue(tracker, pawn);
            var carrier = Bare<CompMechCarrier>();
            carrier.parent = pawn;
            var psychic = Bare<PsychicEntropyGizmo>();
            var mech = Bare<MechCarrierGizmo>();
            SetField(typeof(PsychicEntropyGizmo), "tracker", psychic, tracker);
            SetField(typeof(MechCarrierGizmo), "carrier", mech, carrier);
            Gizmo[] grid = [mech, psychic, mech, psychic];
            var sent = new List<(string Field, int Value)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, value, field, _) => sent.Add((field, value));
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;
            var before = UniversalGizmoSliderSync.CaptureControls(grid, EventType.MouseDown)!;
            Check(before.Count == 2, "duplicate owner");
            tracker.limitEntropyAmount = true;
            carrier.maxToFill = 4;
            dragging.SetValue(null, true);
            UniversalGizmoSliderSync.CommitControls(before, true);
            Check(sent.Count == 1 && sent[0] == ("limitEntropyAmount", 1), "click or intermediate drag emitted incorrectly");
            var release = UniversalGizmoSliderSync.CaptureControls(grid, EventType.MouseUp)!;
            dragging.SetValue(null, false);
            UniversalGizmoSliderSync.CommitControls(release, true);
            Check(sent.Count == 2 && sent[1] == ("mechCarrierMaxToFill", 4), "lost release");
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            before = UniversalGizmoSliderSync.CaptureControls(grid, EventType.MouseDown)!;
            tracker.limitEntropyAmount = false;
            carrier.maxToFill = 0;
            UniversalGizmoSliderSync.CommitControls(before, true);
            Check(sent.Count == 2 && tracker.limitEntropyAmount && carrier.maxToFill == 4, "spectator mutated controls");
        }
        finally
        {
            dragging.SetValue(null, previousDrag);
            CoopPresenceManager.LocalSpectatorOverrideForTest = spectator;
            UniversalConfigDialogRelay.TestEmitOverride = previousEmit;
            Current.Game = prevGame;
            h.UnpatchAll(h.Id);
            UniversalGizmoInteractionObserver.ResetForTest();
        }
    }

    private static void M5_GizmoInteractionObserver()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        UniversalConfigDialogRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            // 1. Classification checks
            var directGizmo = new FakeDirectSidearmsGizmo();
            var statefulCmd = new FakeStatefulMultiButtonCommand();
            var statelessCmd = new FakeStatelessCustomCommand();

            Check(UniversalGizmoInteractionObserver.IsObservedDirectGizmo(directGizmo),
                "Direct non-core Verse.Gizmo subclass must be observed");
            Check(!UniversalGizmoInteractionObserver.IsObservedDirectGizmo(new Command_Action()),
                "Command_Action must NOT be classified as direct Gizmo");
            Check(!UniversalGizmoInteractionObserver.IsObservedDirectGizmo(Bare<FakeSelectionGatedSlider>()),
                "Gizmo_Slider subclass must NOT be classified as direct Gizmo (handled by ARCH-U14)");

            Check(UniversalGizmoInteractionObserver.IsStatefulModCommand(statefulCmd),
                "Non-core Command writing field in GizmoOnGUI and reading in ProcessInput must be detected as stateful");
            Check(!UniversalGizmoInteractionObserver.IsStatefulModCommand(statelessCmd),
                "Normal non-core Command without shared GizmoOnGUI->ProcessInput state field must stay stateless");
            Check(!UniversalGizmoInteractionObserver.IsStatefulModCommand(new Command_Action()),
                "Vanilla Command_Action must not be classified as stateful mod command");

            // 2. Zero idle overhead event filter (rejects Repaint, Layout, MouseMove, Used, KeyUp, WASD/Space/Speed/Modifiers/None)
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.Repaint }),
                "Repaint must be skipped");
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.Layout }),
                "Layout must be skipped");
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.MouseMove }),
                "MouseMove must be skipped");
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.Used }),
                "EventType.Used must be skipped to prevent modal/UI Scribe spam");
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.KeyUp, keyCode = KeyCode.R }),
                "EventType.KeyUp must be skipped");
            Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.KeyDown, keyCode = KeyCode.None }),
                "KeyDown with KeyCode.None must be skipped");
            foreach (var ignoredKey in new[] { KeyCode.W, KeyCode.A, KeyCode.S, KeyCode.D, KeyCode.Space, KeyCode.Alpha1, KeyCode.LeftShift, KeyCode.Escape, KeyCode.F1 })
            {
                Check(!UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.KeyDown, keyCode = ignoredKey }),
                    $"KeyDown '{ignoredKey}' must be skipped to avoid camera/speed/modifier Scribe spam");
            }
            Check(UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.KeyDown, keyCode = KeyCode.R }),
                "Non-navigation action hotkey KeyDown (e.g. R) should be interactive");
            Check(UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.MouseDown }),
                "MouseDown must be interactive");
            Check(UniversalGizmoInteractionObserver.IsInteractiveEvent(new Event { type = EventType.MouseUp }),
                "MouseUp must be interactive");

            // 3. End-to-end observation: direct Gizmo click mutating Pawn ThingComp + referenced GameComponent
            var (game, map) = CreateSyntheticMap(5501);
            var globalComp = new StatefulModGameComponent(game) { Stage = 3 };
            game.components.Add(globalComp);
            Current.Game = game;

            var pawn = MakeSyntheticPawn(5509, name: "SidearmPawn", birthAbsTicks: 2000L);
            var pawnComp = new FakeKeepStatefulComp { parent = pawn, Charge = 1, Mode = "Rifle" };
            pawn.AllComps.Add(pawnComp);
            MarkSpawnedOnMap0(pawn, map);

            directGizmo.BoundComp = pawnComp;
            directGizmo.BoundGlobal = globalComp;
            statefulCmd.BoundPawn = pawn;

            var emitted = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string Xml)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, _, xml) =>
                emitted.Add((kind, targetId, intParam, xml));

            bool emittedClick = UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { directGizmo },
                EventType.MouseDown,
                () =>
                {
                    pawnComp.Mode = "Pistol";
                    globalComp.Stage = 12;
                });
            Check(emittedClick && emitted.Count == 2,
                $"Direct Gizmo click mutating Pawn ThingComp + Global GameComponent must emit 2 actions (actual={emitted.Count})");
            Check(emitted.Any(e => e.Kind == ColonyStateActionKind.ThingCompScribe && e.TargetId == 5509 && e.Xml.Contains("Pistol", StringComparison.Ordinal)),
                "Direct Gizmo click must emit ThingCompScribe");
            Check(emitted.Any(e => e.Kind == ColonyStateActionKind.ModGlobalComponentScribe && e.IntParam == 0 && e.Xml.Contains("12", StringComparison.Ordinal)),
                "Direct Gizmo click must emit ModGlobalComponentScribe");

            // 4. Drag coalescing: MouseDown (no mutation) -> MouseDrag (skipped) -> MouseUp (single diff)
            emitted.Clear();
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseDown, () => { }, nowMsOverride: 1000L),
                "MouseDown without immediate mutation should save pending drag baseline");
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseDrag, () => { pawnComp.Charge = 15; }, nowMsOverride: 1100L),
                "MouseDrag should coalesce and skip intermediate Scribe emission");
            Check(emitted.Count == 0, "Zero packets should be emitted during MouseDrag");
            Check(UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseUp, () => { pawnComp.Charge = 25; }, nowMsOverride: 1200L),
                "MouseUp should emit final coalesced diff");
            Check(emitted.Count == 1 && emitted[0].Kind == ColonyStateActionKind.ThingCompScribe && emitted[0].Xml.Contains("25", StringComparison.Ordinal),
                $"Expected single coalesced ThingCompScribe diff at MouseUp (actual={emitted.Count})");

            // Only the drag step writes the value. Visual frames must not discard it.
            emitted.Clear();
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                [directGizmo], EventType.MouseDown, () => { }, 1300);
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                [directGizmo], EventType.MouseDrag, () => pawnComp.Charge = 32, 1400);
            long beforeFrame = MirrorSyncRuntime.RemoteApplyGeneration;
            ClientVisualTicker.StepMapVisuals(map);
            typeof(ClientSyncApplier).GetMethod("ApplyVisualEventBatch", All)!.Invoke(null,
                [new VisualEventBatchMessage(708, map.uniqueID, [])]);
            MirrorSyncRuntime.RunVisualPlayback(() => Check(MirrorSyncRuntime.IsApplyingRemote, "visual echo guard"));
            Check(!MirrorSyncRuntime.IsApplyingRemote && MirrorSyncRuntime.RemoteApplyGeneration == beforeFrame &&
                  UniversalGizmoInteractionObserver.HasPendingDragBaselineForTest, "visual frame discarded a pending drag");
            Check(UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    [directGizmo], EventType.MouseUp, () => { }, 1500) && emitted.Count == 1 &&
                  emitted[0].Xml.Contains("32", StringComparison.Ordinal), "lost drag after visual playback");

            // 4b. Non-drag MouseUp click (standard Widgets.Button*): Host sync arriving between MouseDown and MouseUp MUST NOT echo back!
            emitted.Clear();
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseDown, () => { }, nowMsOverride: 2000L),
                "Button press MouseDown saves tentative baseline");
            MirrorSyncRuntime.RunVisualPlayback(() => MirrorSyncRuntime.RunAsRemoteApply(() => pawnComp.Charge = 500));
            Check(!UniversalGizmoInteractionObserver.HasPendingDragBaselineForTest,
                "MirrorSyncRuntime.RunAsRemoteApply must invalidate pending drag baseline immediately");
            Check(UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseUp, () => { pawnComp.Mode = "Shotgun"; }, nowMsOverride: 2050L),
                "Button release MouseUp must capture fresh baseline and emit only Mode=Shotgun");
            Check(emitted.Count == 1 &&
                  emitted[0].Xml.Contains("Shotgun", StringComparison.Ordinal) &&
                  !emitted[0].Xml.Contains("500", StringComparison.Ordinal),
                $"Non-drag MouseUp must NOT echo Host sync Charge=500 back to Host (xml={emitted[0].Xml})");

            // 4c. Drag baseline TTL expiry (> PendingDragTtlMs) discards stale baseline instead of echoing old state
            emitted.Clear();
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseDown, () => { }, nowMsOverride: 5000L),
                "MouseDown starts drag baseline");
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseDrag, () => { pawnComp.Charge = 600; }, nowMsOverride: 5200L),
                "MouseDrag marks drag active");
            Check(!UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                    new Gizmo[] { directGizmo }, EventType.MouseUp, () => { }, nowMsOverride: 5000L + UniversalGizmoInteractionObserver.PendingDragTtlMs + 500L),
                "Expired drag baseline past TTL must be discarded instead of replaying stale diff");
            Check(emitted.Count == 0, "Expired drag baseline must emit 0 actions");

            // 4d. Single-pass lazy IEnumerable<Gizmo> enumeration check
            int enumerations = 0;
            IEnumerable<Gizmo> LazyGizmos()
            {
                enumerations++;
                yield return new FakeDirectSidearmsGizmo { BoundComp = pawnComp };
            }
            IEnumerable<Gizmo>? input = LazyGizmos();
            TolerantMirrorScribePatches.ScrubNullGizmosInPlace(ref input);
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(input!, EventType.MouseDown, () => { }, nowMsOverride: 9000L);
            Check(ReferenceEquals(input!.Single(), input!.Single()), "observer and renderer received different Gizmos");
            Check(enumerations == 1, $"Lazy IEnumerable<Gizmo> must be enumerated at most once (actual={enumerations})");

            // 5. Stateful Command interaction
            emitted.Clear();
            bool emittedCmd = UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { statefulCmd },
                EventType.MouseUp,
                () =>
                {
                    statefulCmd.SimulateClickAndProcess(7, pawnComp);
                });
            Check(emittedCmd && emitted.Count == 1 && emitted[0].Kind == ColonyStateActionKind.ThingCompScribe && emitted[0].Xml.Contains("Slot7", StringComparison.Ordinal),
                $"Stateful Command interaction must emit ThingCompScribe diff (actual={emitted.Count})");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    private static void M5_MpShim12ParamsAndThingSubObject()
    {
        var prevGame = Current.Game;
        try
        {
            // 1. 12-parameter [SyncMethod] eligibility & UniversalRelayCodec wire round-trip
            var twelveParamMethod = AccessTools.Method(typeof(FakeMp12ParamTarget), nameof(FakeMp12ParamTarget.ApplySettings12));
            Check(twelveParamMethod != null && MultiplayerApiShim.IsEligibleMpSyncMethod(twelveParamMethod),
                "12-parameter void [SyncMethod] must be eligible in MultiplayerApiShim");

            var twelveArgs = Enumerable.Range(1, 12).Select(RelayArgValue.FromInt32).ToArray();
            var twelveEnv = new RelayCallEnvelope("FakeMp12ParamTarget::ApplySettings12()", RelayMode.HostOnly, default, twelveArgs);
            byte[] twelveWire = UniversalRelayCodec.EncodeEnvelope(twelveEnv);
            Check(UniversalRelayCodec.TryDecodeEnvelope(twelveWire, out var decodedTwelve) &&
                  decodedTwelve.Args.Length == 12 &&
                  decodedTwelve.Args[0].IntA == 1 &&
                  decodedTwelve.Args[11].IntA == 12,
                "12-parameter RelayCallEnvelope must round-trip cleanly");

            // 2. ThingSubObject live reference resolution (both isTarget:true instance and isTarget:false static param)
            var (game, map) = CreateSyntheticMap(5601);
            Current.Game = game;

            var mechBuilding = Bare<Building>();
            mechBuilding.thingIDNumber = 5610;
            mechBuilding.def = new ThingDef { defName = "TestMech_M5", thingClass = typeof(Building), category = ThingCategory.Building };
            var turretComp = new FakeSubTurretComp { parent = mechBuilding };
            var sub0 = new FakeSubTurret { parent = mechBuilding, TurretLabel = "LeftMount", Enabled = true };
            var sub1 = new FakeSubTurret { parent = mechBuilding, TurretLabel = "RightMount", Enabled = true };
            turretComp.Turrets.Add(sub0);
            turretComp.Turrets.Add(sub1);
            SetField(typeof(ThingWithComps), "comps", mechBuilding, new List<ThingComp> { turretComp });
            MarkSpawnedOnMap0(mechBuilding, map);

            var instMethod = AccessTools.Method(typeof(FakeSubTurret), nameof(FakeSubTurret.ToggleHoldFire));
            var staticMethod = AccessTools.Method(typeof(FakeSubTurret), nameof(FakeSubTurret.SetHoldFireStatic));
            Check(instMethod != null && MultiplayerApiShim.IsEligibleMpSyncMethod(instMethod),
                "ThingSubObject instance [SyncMethod] (isTarget:true) must be eligible");
            Check(staticMethod != null && MultiplayerApiShim.IsEligibleMpSyncMethod(staticMethod),
                "Static [SyncMethod] taking ThingSubObject param (isTarget:false) must be eligible");

            int mapId = -1;
            Check(UniversalActionRelay.TryEncodeValue(sub1, out var encodedSub, ref mapId),
                "ThingSubObject must encode");
            Check(encodedSub.Kind == RelayArgKind.ThingSubObject,
                $"ThingSubObject must encode as RelayArgKind.ThingSubObject (not ExposableXml), actual={encodedSub.Kind}");

            // Wire round-trip through UniversalRelayCodec
            var subEnv = new RelayCallEnvelope("FakeSubTurret::ToggleHoldFire()", RelayMode.HostOnly, encodedSub, new[] { encodedSub });
            byte[] subWire = UniversalRelayCodec.EncodeEnvelope(subEnv);
            Check(UniversalRelayCodec.TryDecodeEnvelope(subWire, out var decSubEnv) &&
                  decSubEnv.Target.Kind == RelayArgKind.ThingSubObject &&
                  decSubEnv.Args.Length == 1 && decSubEnv.Args[0].Kind == RelayArgKind.ThingSubObject,
                "ThingSubObject must survive RelayCallEnvelope wire round-trip");

            Check(UniversalActionRelay.TryDecodeValue(decSubEnv.Target, typeof(FakeSubTurret), 5601, out var resolvedTarget) &&
                  ReferenceEquals(resolvedTarget, sub1),
                "ThingSubObject target must resolve to the exact LIVE Host instance (ReferenceEquals), never a detached XML clone");
            Check(UniversalActionRelay.TryDecodeValue(decSubEnv.Args[0], typeof(FakeSubTurret), 5601, out var resolvedArg) &&
                  ReferenceEquals(resolvedArg, sub1),
                "ThingSubObject argument must resolve to the exact LIVE Host instance");

            // Verify in-place mutation affects live object
            ((FakeSubTurret)resolvedTarget!).ToggleHoldFire();
            Check(!sub1.Enabled && sub0.Enabled, "In-place mutation on resolved ThingSubObject must update the live turret only");

            // 3. Held/worn Apparel ThingSubObject live reference resolution (e.g. exo-suit mounted SubTurret)
            var wearer = MakeSyntheticPawn(5630, name: "Pilot", birthAbsTicks: 3000L);
            wearer.apparel = new Pawn_ApparelTracker(wearer);
            MarkSpawnedOnMap0(wearer, map);

            var exoSuit = Bare<Apparel>();
            exoSuit.thingIDNumber = 5631;
            exoSuit.stackCount = 1;
            SetField(typeof(Thing), "mapIndexOrState", exoSuit, (sbyte)-1);
            exoSuit.def = new ThingDef { defName = "TestExoSuit_M5", thingClass = typeof(Apparel), category = ThingCategory.Item };
            var suitComp = new FakeSubTurretComp { parent = exoSuit };
            var shoulderTurret = new FakeSubTurret { parent = exoSuit, TurretLabel = "ShoulderPod", Enabled = true };
            suitComp.Turrets.Add(shoulderTurret);
            SetField(typeof(ThingWithComps), "comps", exoSuit, new List<ThingComp> { suitComp });
            var wornOwner = (ThingOwner<Apparel>)typeof(Pawn_ApparelTracker).GetField("wornApparel", All)!.GetValue(wearer.apparel)!;
            wornOwner.InnerListForReading.Add(exoSuit);
            exoSuit.holdingOwner = wornOwner;

            int heldMapId = -1;
            Check(UniversalActionRelay.TryEncodeValue(shoulderTurret, out var encodedHeldSub, ref heldMapId) &&
                  encodedHeldSub.Kind == RelayArgKind.ThingSubObject,
                "Held/worn Apparel ThingSubObject must encode as RelayArgKind.ThingSubObject");
            Check(UniversalActionRelay.TryDecodeValue(encodedHeldSub, typeof(FakeSubTurret), 5601, out var resolvedHeldSub) &&
                  ReferenceEquals(resolvedHeldSub, shoulderTurret),
                "Held/worn Apparel ThingSubObject must resolve to the exact live instance");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // ==================== Wave 1 Live Bug Regressions ====================

    private static void Wave1_MapCrossRefSurvivesWorldObjectsRefresh()
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(0);
            var world = Bare<World>();
            world.worldObjects = Bare<WorldObjectsHolder>();
            var mapParent = Bare<FakeMapParentWithChildMap>();
            mapParent.ID = 101;
            mapParent.LinkedMap = map;
            SetField(typeof(WorldObjectsHolder), "worldObjects", world.worldObjects, new List<WorldObject> { mapParent });
            game.World = world;
            Current.Game = game;

            var comp = new FakeMapRefMapComp(map) { RefMap = map };
            Check(ThingScribeSerializer.TrySerializeExposable(comp, out string xml) &&
                  xml.Contains("Map_0", StringComparison.Ordinal),
                $"Expected serialized XML to contain Map_0 reference, got: {xml}");

            // Pass 1: populates live cross-ref cache including WorldObjectsHolder walking MapParent
            comp.RefMap = null;
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(comp, xml, map) &&
                  ReferenceEquals(comp.RefMap, map),
                "Initial Map_0 cross-ref refresh must resolve to live Map_0");

            // Simulate TryRefreshWorldObjectsInPlace detaching MapParent before ReconcileRefreshedWorldObjects
            mapParent.LinkedMap = null;
            ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(world.worldObjects);

            // Pass 2: Map_0 must NEVER have been evicted by WorldObjectsHolder domain refresh!
            comp.RefMap = null;
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(comp, xml, map) &&
                  ReferenceEquals(comp.RefMap, map),
                "Map_0 cross-ref must remain resolvable immediately after WorldObjectsHolder domain refresh");
        }
        finally
        {
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = prevGame;
        }
    }

    private static void Wave1_ShapePlanDesignatorSingleCellReplay()
    {
        var prevOverride = UniversalIntentPatches.TestDesignatorSendOverride;
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5701);
            map.info = new MapInfo { Size = new IntVec3(150, 1, 150) };
            map.cellIndices = new CellIndices(map);
            map.events = new MapEvents(map);
            Current.Game = game;

            var planWallsDef = DefDatabase<DesignationDef>.GetNamedSilentFail("PlanWalls");
            if (planWallsDef == null)
            {
                planWallsDef = new DesignationDef { defName = "PlanWalls", targetType = TargetType.Cell };
                DefDatabase<DesignationDef>.Add(planWallsDef);
            }
            var dm = new DesignationManager(map);
            map.designationManager = dm;

            var planColorDef = new ColorDef { defName = "PlanColor_Red" };
            var des = new FakeShapePlanWallsDesignator { MapForTest = map, PlanDef = planWallsDef, ColorDef = planColorDef };

            Check(UniversalIntentPatches.IsExpandableBlueprintDesignator(des),
                "Shape planning designator must be recognized as expandable");
            Check(UniversalIntentPatches.UsesClientOnlyMousePositionInDesignate(typeof(FakeShapePlanWallsDesignator)),
                "DesignateMultiCell calling UI.MouseMapPosition must trip full mouse guard");
            Check(!UniversalIntentPatches.UsesClientOnlyMousePositionInSingleCell(typeof(FakeShapePlanWallsDesignator)),
                "DesignateSingleCell without UI.MouseMapPosition must NOT trip single-cell mouse guard");

            var sent = new List<DesignatorInvokePayload>();
            UniversalIntentPatches.TestDesignatorSendOverride = p => sent.Add(p);

            bool handled = UniversalIntentPatches.TryExpandAndSendBlueprintDesignatorForTest(
                map,
                epoch: 99L,
                localRun: () =>
                {
                    des.DesignateSingleCell(new IntVec3(116, 0, 120));
                    des.DesignateSingleCell(new IntVec3(116, 0, 121));
                },
                sourceDesignator: des);

            Check(handled, "Expanded custom PlanWalls designations must be handled cleanly");
            Check(dm.AllDesignations.Count == 0,
                $"Temporary client PlanWalls designations must be rolled back (remaining={dm.AllDesignations.Count})");
            Check(sent.Count == 1 &&
                  sent[0].DesignatorTypeName == typeof(FakeShapePlanWallsDesignator).FullName &&
                  sent[0].StuffDefName == "PlanColor_Red" &&
                  !sent[0].IsMultiCell &&
                  sent[0].Cells.Length == 2,
                $"Expected 1 batched IsMultiCell=false single-cell replay payload on FakeShapePlanWallsDesignator (actual count={sent.Count}, type='{sent.FirstOrDefault().DesignatorTypeName}', stuff='{sent.FirstOrDefault().StuffDefName}', multi={sent.FirstOrDefault().IsMultiCell}, cells={sent.FirstOrDefault().Cells?.Length})");
        }
        finally
        {
            UniversalIntentPatches.TestDesignatorSendOverride = prevOverride;
            Current.Game = prevGame;
        }
    }

    // ==================== Wave 2 Live Bug Regressions ====================

    private static void Wave2_MirrorDesignatorGuardMapMeshFault()
    {
        MirrorDesignatorGuard.Reset();
        var tool = new FakePipeRemovalModeDesignator();
        var nre = new NullReferenceException("RemovalMode null");

        // 1st DrawMapMesh fault arms failedMapMesh without tripping yet
        Check(!MirrorDesignatorGuard.ShouldTripMapMesh(tool, nre),
            "First DrawMapMesh fault on a tool should arm without tripping");
        // Intervening clean GUI phase must NOT clear failedMapMesh (separate slots)
        Check(!MirrorDesignatorGuard.ShouldTrip(tool, new InvalidOperationException("gui")),
            "First GUI fault should arm failedGui independently");
        // 2nd DrawMapMesh fault on same tool must trip cleanly
        Check(MirrorDesignatorGuard.ShouldTripMapMesh(tool, nre),
            "Second consecutive DrawMapMesh fault on the same tool must trip guard");
        // OOM trips immediately
        Check(MirrorDesignatorGuard.ShouldTripMapMesh(tool, new OutOfMemoryException()),
            "OutOfMemoryException on DrawMapMesh must trip immediately");
        MirrorDesignatorGuard.Reset();
    }

    private static void Wave2_UnimplementedCellAndCustomDefFieldSync()
    {
        // 1. Dialog/menu-only designators inheriting Verse.Designator.DesignateSingleCell/MultiCell
        Check(UniversalIntentPatches.HasUnimplementedCellDesignation(typeof(FakeMenuOnlyLauncherDesignator)),
            "Dialog/menu-only designator with unoverridden DesignateSingleCell+MultiCell must be flagged");
        Check(!UniversalIntentPatches.HasUnimplementedCellDesignation(typeof(FakePipeRemovalModeDesignator)),
            "Designator overriding DesignateSingleCell must NOT be flagged as unimplemented");
        Check(!UniversalIntentPatches.HasUnimplementedCellDesignation(typeof(Designator_Mine)),
            "Core vanilla designator must NOT be flagged as unimplemented");

        // 2. Generic non-core Def mode field encoding & Host clone/restore (e.g. RemovalMode=sewagePipeStuff)
        var pipeDef = DefDatabase<ThingDef>.GetNamedSilentFail("TestPipeMode_W2");
        if (pipeDef == null)
        {
            pipeDef = new ThingDef { defName = "TestPipeMode_W2", thingClass = typeof(Building), category = ThingCategory.Building };
            DefDatabase<ThingDef>.Add(pipeDef);
        }

        var clientTool = new FakePipeRemovalModeDesignator { RemovalMode = pipeDef };
        Check(UniversalIntentPatches.TryEncodeCustomDesignatorDefFields(clientTool, out string encoded) &&
              encoded == "$f:RemovalMode=TestPipeMode_W2",
            $"Expected encoded custom Def field '$f:RemovalMode=TestPipeMode_W2', got '{encoded}'");

        // Wire round-trip via UniversalIntentProtocol.EncodeDesignator / TryDecodeDesignator
        var payload = new DesignatorInvokePayload(
            HostEpoch: 42L,
            MapId: 0,
            Sequence: 1,
            DesignatorTypeName: typeof(FakePipeRemovalModeDesignator).FullName!,
            BuildDefName: string.Empty,
            StuffDefName: encoded,
            Rotation: 0,
            TargetThingId: -1,
            Cells: new[] { new GridCell(102, 105) },
            IsMultiCell: true);
        byte[] wire = UniversalIntentProtocol.EncodeDesignator(payload);
        Check(UniversalIntentProtocol.TryDecodeDesignator(wire, out var decoded) &&
              decoded.StuffDefName == encoded,
            "Encoded custom Def field must survive DesignatorInvoke wire round-trip");

        // Host singleton starts with RemovalMode == null; ApplyCustomDesignatorDefFields must clone & populate it without mutating singleton
        var hostSingleton = new FakePipeRemovalModeDesignator { RemovalMode = null };
        var applied = NativeUniversalExecutors.ApplyCustomDesignatorDefFields(hostSingleton, decoded.StuffDefName);
        Check(!ReferenceEquals(applied, hostSingleton),
            "ApplyCustomDesignatorDefFields must clone the Host singleton designator");
        Check(hostSingleton.RemovalMode == null,
            "Host singleton RemovalMode must remain untouched");
        Check(applied is FakePipeRemovalModeDesignator clonedTool && ReferenceEquals(clonedTool.RemovalMode, pipeDef),
            "Cloned Host designator must receive resolved ThingDef RemovalMode");
    }

    private static void Wave2_TileTemperaturesRefresh()
    {
        var prevGame = Current.Game;
        try
        {
            var (game, _) = CreateSyntheticMap(5801);
            var world = Bare<World>();
            var tileTemps = new TileTemperaturesComp(world);
            world.tileTemperatures = tileTemps;
            game.World = world;
            game.tickManager = new TickManager();
            Current.Game = game;

            // Populate cache state via internal dictionary to verify ClearCaches on backwards jump & forceClear
            var usedSlotsField = typeof(TileTemperaturesComp).GetField("usedSlots", All)!;
            var usedSlots = (Dictionary<PlanetLayerDef, List<int>>)usedSlotsField.GetValue(tileTemps)!;
            var fakeLayer = new PlanetLayerDef { defName = "TestLayer_W2" };
            usedSlots[fakeLayer] = new List<int> { 0 };

            // Backwards tick jump must clear stale caches without throwing
            ClientSyncApplier.RefreshMirrorTileTemperatures(prevTick: 1000, newTick: 500);
            var afterBack = (Dictionary<PlanetLayerDef, List<int>>)usedSlotsField.GetValue(tileTemps)!;
            Check(!afterBack.ContainsKey(fakeLayer),
                "Backwards tick jump must clear TileTemperaturesComp caches");

            // forceClear (e.g. GameConditions refresh) must clear stale caches
            afterBack[fakeLayer] = new List<int> { 0 };
            ClientSyncApplier.RefreshMirrorTileTemperatures(prevTick: 500, newTick: 500, forceClear: true);
            var afterForce = (Dictionary<PlanetLayerDef, List<int>>)usedSlotsField.GetValue(tileTemps)!;
            Check(!afterForce.ContainsKey(fakeLayer),
                "forceClear=true must clear TileTemperaturesComp caches");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void Wave2_SnapshotPawnCollectionsWorldMapAndHost()
    {
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(5802);
            var world = Bare<World>();
            var worldPawns = new WorldPawns();
            world.worldPawns = worldPawns;
            game.World = world;
            Current.Game = game;

            // 1. Initial snapshot load pruning for WorldComponent and MapComponent
            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(
                "<savegame><game>" +
                "<world><components>" +
                "<li Class=\"FakeHeraldryWorldComp\"><heraldry_pawns><li>Thing_Human100</li><li>Thing_Human999</li></heraldry_pawns></li>" +
                "</components></world>" +
                "<maps><li><components>" +
                "<li Class=\"FakePawnSetMapComp\"><trackedPawns><li>Thing_Human100</li><li>Thing_Human888</li></trackedPawns></li>" +
                "</components><things><thing><id>Human100</id></thing></things></li></maps>" +
                "</game></savegame>");

            var worldCompEl = (System.Xml.XmlElement)doc.SelectSingleNode("/savegame/game/world/components/li")!;
            var mapCompEl = (System.Xml.XmlElement)doc.SelectSingleNode("/savegame/game/maps/li/components/li")!;

            int removedWorld = SnapshotPawnCollections.Prune(typeof(FakeHeraldryWorldComp), worldCompEl, game);
            int removedMap = SnapshotPawnCollections.Prune(typeof(FakePawnSetMapComp), mapCompEl, game);
            Check(removedWorld == 1 && worldCompEl.InnerXml.Contains("Thing_Human100") && !worldCompEl.InnerXml.Contains("Thing_Human999"),
                $"WorldComponent snapshot prune must remove orphan Thing_Human999 only (removed={removedWorld}, xml={worldCompEl.InnerXml})");
            Check(removedMap == 1 && mapCompEl.InnerXml.Contains("Thing_Human100") && !mapCompEl.InnerXml.Contains("Thing_Human888"),
                $"MapComponent snapshot prune must remove orphan Thing_Human888 only (removed={removedMap}, xml={mapCompEl.InnerXml})");

            // 2. Refresh prune for WorldComponent reuses recorded Absent IDs
            var refreshDoc = new System.Xml.XmlDocument();
            refreshDoc.LoadXml("<root><heraldry_pawns><li>Thing_Human100</li><li>Thing_Human999</li></heraldry_pawns></root>");
            var worldCompObj = new FakeHeraldryWorldComp(world);
            int removedRefresh = SnapshotPawnCollections.PruneRefresh(game, worldCompObj, refreshDoc.DocumentElement!);
            Check(removedRefresh == 1 && !refreshDoc.DocumentElement!.InnerXml.Contains("Thing_Human999") && refreshDoc.DocumentElement!.InnerXml.Contains("Thing_Human100"),
                $"WorldComponent refresh prune must strip recorded absent Thing_Human999 (removed={removedRefresh})");

            // 3. Host-side outgoing XML orphan pawn filter (runtime rejected/unattached pawns)
            var spawnedPawn = MakeSyntheticPawn(7100, name: "LivePawn");
            MarkSpawnedOnMap0(spawnedPawn, map);
            var orphanPawn = MakeSyntheticPawn(7199, name: "RejectedPawn"); // mapIndexOrState=-1, ParentHolder=null, not in WorldPawns
            worldCompObj.heraldry_pawns.Add(spawnedPawn);
            worldCompObj.heraldry_pawns.Add(orphanPawn);

            string liveId = spawnedPawn.GetUniqueLoadID();
            string orphanId = orphanPawn.GetUniqueLoadID();
            string outgoingXml = $"<root><heraldry_pawns><li>{liveId}</li><li>{orphanId}</li></heraldry_pawns></root>";
            int prunedHost = SnapshotPawnCollections.PruneHostOrphanPawnRefs(worldCompObj, ref outgoingXml, worldPawns);
            Check(prunedHost == 1 && outgoingXml.Contains(liveId) && !outgoingXml.Contains(orphanId),
                $"Host orphan pawn prune must strip only unattached {orphanId} while preserving live {liveId} (pruned={prunedHost}, xml={outgoingXml})");
            Check(worldCompObj.heraldry_pawns.Count == 2,
                "Host orphan pawn prune must NEVER mutate Host's live HashSet");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // ==================== Wave 3 Live Bug Regressions ====================

    private static void Wave3_ColonistCustomCompProactiveSync()
    {
        var prevGame = Current.Game;
        try
        {
            Check(SyncWireCodec.MaxPawnCustomComps >= 256,
                $"MaxPawnCustomComps must support large modpacks (>=256, actual={SyncWireCodec.MaxPawnCustomComps})");

            var (game, map) = CreateSyntheticMap(5901);
            Current.Game = game;

            var hostPawn = MakeSyntheticPawn(5910, name: "HostRpg");
            var clientPawn = MakeSyntheticPawn(5910, name: "ClientRpg");
            // Attach 69 distinct padding comps so the target RPG comp sits at index 69 (beyond legacy 64-comp ceiling!)
            for (int i = 0; i < 69; i++)
            {
                hostPawn.AllComps.Add(new FakePadComp { parent = hostPawn });
                clientPawn.AllComps.Add(new FakePadComp { parent = clientPawn });
            }
            var hostRpgComp = new FakeKeepStatefulComp { parent = hostPawn, Charge = 25, Mode = "Lv25" };
            var clientRpgComp = new FakeKeepStatefulComp { parent = clientPawn, Charge = 25, Mode = "Lv25" };
            hostPawn.AllComps.Add(hostRpgComp);
            clientPawn.AllComps.Add(clientRpgComp);

            var cache = new Dictionary<(int MapId, int ThingId, int CompIndex), ulong>();
            // Pass 1: baseline seed -> no push
            var pass1 = HostSyncPublisher.CollectChangedColonistCustomComps(5901, hostPawn, cache);
            Check(pass1 == null, "Initial colonist custom comp baseline poll must not emit spurious diffs");

            // Mutate Host comp at index 69 (beyond legacy 64 cap)
            hostRpgComp.Charge = 29;
            hostRpgComp.Mode = "Lv29_Int14";
            var pass2 = HostSyncPublisher.CollectChangedColonistCustomComps(5901, hostPawn, cache);
            Check(pass2 != null && pass2.Count == 1 && pass2[0].CompIndex == 69 && pass2[0].Xml.Contains("Lv29_Int14", StringComparison.Ordinal),
                $"Expected 1 delta entry at CompIndex=69 (actual={pass2?.Count ?? 0})");

            // Pass 3: unchanged -> no push
            var pass3 = HostSyncPublisher.CollectChangedColonistCustomComps(5901, hostPawn, cache);
            Check(pass3 == null, "Unchanged colonist custom comps must emit zero deltas");

            // Wire round-trip via PawnInspectSyncMessage with custom-comp delta only
            var deltaMsg = new PawnInspectSyncMessage(
                HostEpoch: 99L,
                MapId: 5901,
                PawnId: 5910,
                JobReport: string.Empty,
                Needs: Array.Empty<PawnNeedEntry>(),
                HediffSetXml: string.Empty,
                EquipmentXml: string.Empty,
                ApparelXml: string.Empty,
                AbilitiesXml: string.Empty,
                PsychicEntropyXml: string.Empty,
                CustomComps: pass2);
            byte[] wire = SyncWireCodec.EncodePawnInspectSync(deltaMsg);
            Check(SyncWireCodec.TryDecodePawnInspectSync(wire, out var decoded) &&
                  decoded != null && decoded.CustomComps is { Count: 1 } && decoded.CustomComps[0].CompIndex == 69,
                "Custom-comp-only PawnInspectSyncMessage at CompIndex=69 must round-trip cleanly");

            // Apply on Client mirror without selecting clientPawn and verify job report & cached XML are preserved
            MarkSpawnedOnMap0(clientPawn, map);
            SetField(typeof(Pawn), "drawer", clientPawn, Bare<Pawn_DrawTracker>());
            var applier = new ClientSyncApplier();
            var liveJobs = (Dictionary<int, string>)typeof(ClientSyncApplier).GetField("_liveJobReports", All)!.GetValue(applier)!;
            var xmlCache = (Dictionary<int, (string HediffXml, string EquipXml, string ApparelXml)>)typeof(ClientSyncApplier).GetField("_lastPawnInspectXml", All)!.GetValue(applier)!;
            liveJobs[5910] = "Researching";
            xmlCache[5910] = ("<h/>", "<e/>", "<a/>");

            typeof(ClientSyncApplier).GetMethod("ApplyPawnInspectSync", All)!.Invoke(applier, new object[] { decoded! });
            Check(clientRpgComp.Charge == 29 && clientRpgComp.Mode == "Lv29_Int14",
                $"Client comp at index 69 must update in place (Charge={clientRpgComp.Charge}, Mode='{clientRpgComp.Mode}')");
            Check(liveJobs.TryGetValue(5910, out string? job) && job == "Researching",
                "Custom-comp-only delta must preserve cached live job report");
            Check(xmlCache.TryGetValue(5910, out var cachedXml) && cachedXml.EquipXml == "<e/>" && cachedXml.ApparelXml == "<a/>",
                "Custom-comp-only delta must preserve cached Equipment/Apparel XML hashes");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // ==================== Wave 4 Live Bug Regressions ====================

    private static void Wave4_WeatherAgeSync()
    {
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(6001);
            var wm = new WeatherManager(map);
            var clearDef = new WeatherDef { defName = "Clear_W4", perceivePriority = 0f, rainRate = 0f };
            var rainDef = new WeatherDef { defName = "FoggyRain_W4", perceivePriority = 1f, rainRate = 1f };
            wm.lastWeather = clearDef;
            wm.curWeather = rainDef;
            wm.curWeatherAge = 0;
            map.weatherManager = wm;
            Current.Game = game;

            Check(wm.CurWeatherPerceived == clearDef && wm.TransitionLerpFactor == 0f,
                "At curWeatherAge=0, WeatherManager perceives lastWeather (Clear)");

            // Signature must change across 500-tick transition buckets and stabilize after >=4000
            ulong sig0 = HostSyncPublisher.ComputeWeatherSignature(wm);
            wm.curWeatherAge = 1000;
            ulong sig1000 = HostSyncPublisher.ComputeWeatherSignature(wm);
            wm.curWeatherAge = 4500;
            ulong sig4500 = HostSyncPublisher.ComputeWeatherSignature(wm);
            wm.curWeatherAge = 9000;
            ulong sig9000 = HostSyncPublisher.ComputeWeatherSignature(wm);
            Check(sig0 != sig1000 && sig1000 != sig4500 && sig4500 == sig9000,
                "Weather signature must advance through 500-tick transition buckets and stabilize once transition completes");

            // Client AdvanceMirrorWeatherAges must advance curWeatherAge in lockstep with Host TicksGame
            wm.curWeatherAge = 0;
            ClientSyncApplier.AdvanceMirrorWeatherAges(prevTick: 10000, newTick: 12000);
            Check(wm.curWeatherAge == 2000 && wm.CurWeatherPerceived == rainDef && wm.TransitionLerpFactor >= 0.49f,
                $"AdvanceMirrorWeatherAges(+2000) must transition CurWeatherPerceived to FoggyRain (age={wm.curWeatherAge}, perceived={wm.CurWeatherPerceived?.defName})");

            // Backwards tick jump must not decrement curWeatherAge
            ClientSyncApplier.AdvanceMirrorWeatherAges(prevTick: 12000, newTick: 11500);
            Check(wm.curWeatherAge == 2000, "Backwards tick jump must leave curWeatherAge unchanged");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void Wave4_GizmoPawnGearSwapRelay()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        UniversalConfigDialogRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(6002);
            var world = Bare<World>();
            var factionMgr = new FactionManager();
            var playerFaction = Bare<Faction>();
            var enemyFaction = Bare<Faction>();
            SetField(typeof(FactionManager), "ofPlayer", factionMgr, playerFaction);
            world.factionManager = factionMgr;
            game.World = world;
            Current.Game = game;

            var bowDef = new ThingDef { defName = "TestBow_W4", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, equipmentType = EquipmentType.Primary };
            var knifeDef = new ThingDef { defName = "TestKnife_W4", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, equipmentType = EquipmentType.Primary };

            // --- Client side: Stateful Command (depth-3 GUI helper) swaps Bow (Equipment) <-> Knife (Inventory) ---
            var clientPawn = MakeSyntheticPawn(6010, name: "SidearmsClient");
            SetField(typeof(Thing), "factionInt", clientPawn, playerFaction);
            clientPawn.equipment = new Pawn_EquipmentTracker(clientPawn);
            clientPawn.inventory = new Pawn_InventoryTracker(clientPawn);
            clientPawn.apparel = new Pawn_ApparelTracker(clientPawn);
            var clientBow = Bare<ThingWithComps>();
            clientBow.thingIDNumber = 40731;
            clientBow.stackCount = 1;
            clientBow.def = bowDef;
            SetField(typeof(Thing), "mapIndexOrState", clientBow, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", clientBow, new List<ThingComp>());
            var clientKnife = Bare<ThingWithComps>();
            clientKnife.thingIDNumber = 40738;
            clientKnife.stackCount = 1;
            clientKnife.def = knifeDef;
            SetField(typeof(Thing), "mapIndexOrState", clientKnife, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", clientKnife, new List<ThingComp>());

            var clientEqOwner = (ThingOwner<ThingWithComps>)typeof(Pawn_EquipmentTracker).GetField("equipment", All)!.GetValue(clientPawn.equipment)!;
            clientEqOwner.InnerListForReading.Add(clientBow);
            clientBow.holdingOwner = clientEqOwner;
            clientPawn.inventory.innerContainer.InnerListForReading.Add(clientKnife);
            clientKnife.holdingOwner = clientPawn.inventory.innerContainer;
            MarkSpawnedOnMap0(clientPawn, map);

            // Verify depth-3 stateful command detection (like Gizmo_SidearmsList -> GizmoOnGUI_New -> DrawRangedList -> DrawIconForWeapon)
            var deepCmd = new FakeDeepStatefulSidearmCommand { BoundPawn = clientPawn };
            Check(UniversalGizmoInteractionObserver.IsStatefulModCommand(deepCmd),
                "Stateful Command writing interaction field at depth 3 must be detected");

            var sentTransfers = new List<(int MapId, int PawnId, string Encoded)>();
            UniversalGizmoInteractionObserver.TestGearTransferOverride = (mid, pid, enc) => sentTransfers.Add((mid, pid, enc));

            // Prime Client's _lastPawnInspectXml AND _lastPawnCustomCompHash caches to prove both invalidate on local gear swap
            var xmlCache = (Dictionary<int, (string HediffXml, string EquipXml, string ApparelXml)>)
                typeof(ClientSyncApplier).GetField("_lastPawnInspectXml", All)!.GetValue(MirrorSyncRuntime.ClientApplier)!;
            var compHashCache = (Dictionary<(int PawnId, int CompIndex), ulong>)
                typeof(ClientSyncApplier).GetField("_lastPawnCustomCompHash", All)!.GetValue(MirrorSyncRuntime.ClientApplier)!;
            xmlCache[6010] = ("<h/>", "<bow/>", "<a/>");
            compHashCache[(6010, 44)] = 0x1234UL;
            compHashCache[(6099, 44)] = 0x5678UL;

            bool emitted = UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { deepCmd },
                EventType.MouseUp,
                () =>
                {
                    // Simulate Simple Sidearms swap: Bow -> Inventory, Knife -> Equipment
                    clientEqOwner.InnerListForReading.Remove(clientBow);
                    clientPawn.inventory.innerContainer.InnerListForReading.Add(clientBow);
                    clientBow.holdingOwner = clientPawn.inventory.innerContainer;

                    clientPawn.inventory.innerContainer.InnerListForReading.Remove(clientKnife);
                    clientEqOwner.InnerListForReading.Add(clientKnife);
                    clientKnife.holdingOwner = clientEqOwner;
                });

            Check(emitted && sentTransfers.Count == 1,
                $"Pawn equipment/inventory swap inside observed gizmo must emit 1 gear transfer (actual={sentTransfers.Count})");
            Check(sentTransfers[0].MapId == 6002 && sentTransfers[0].PawnId == 6010 &&
                  sentTransfers[0].Encoded.Contains("40731:1", StringComparison.Ordinal) &&
                  sentTransfers[0].Encoded.Contains("40738:0", StringComparison.Ordinal),
                $"Expected encoded swap containing '40731:1' and '40738:0', got '{sentTransfers[0].Encoded}'");
            Check(!xmlCache.ContainsKey(6010) && !compHashCache.ContainsKey((6010, 44)) && compHashCache.ContainsKey((6099, 44)),
                "Local gizmo gear swap must invalidate Client _lastPawnInspectXml AND _lastPawnCustomCompHash for that pawn only");

            // --- Host side: TryExecutePawnGearTransfer executes two-phase stow-then-equip cleanly ---
            map.listerThings.AllThings.Clear();
            var hostPawn = MakeSyntheticPawn(6010, name: "SidearmsHost");
            SetField(typeof(Thing), "factionInt", hostPawn, playerFaction);
            SetField(typeof(Pawn), "drawer", hostPawn, Bare<Pawn_DrawTracker>());
            hostPawn.mindState = Bare<Verse.AI.Pawn_MindState>();
            hostPawn.equipment = new Pawn_EquipmentTracker(hostPawn);
            hostPawn.inventory = new Pawn_InventoryTracker(hostPawn);
            hostPawn.apparel = new Pawn_ApparelTracker(hostPawn);
            var hostBow = Bare<ThingWithComps>();
            hostBow.thingIDNumber = 40731;
            hostBow.stackCount = 1;
            hostBow.def = bowDef;
            SetField(typeof(Thing), "mapIndexOrState", hostBow, (sbyte)-1);
            var bowEqComp = new CompEquippable { parent = hostBow, props = new CompProperties() };
            bowEqComp.verbTracker = new VerbTracker(bowEqComp);
            SetField(typeof(VerbTracker), "verbs", bowEqComp.verbTracker, new List<Verb>());
            SetField(typeof(ThingWithComps), "comps", hostBow, new List<ThingComp> { bowEqComp });
            var hostKnife = Bare<ThingWithComps>();
            hostKnife.thingIDNumber = 40738;
            hostKnife.stackCount = 1;
            hostKnife.def = knifeDef;
            SetField(typeof(Thing), "mapIndexOrState", hostKnife, (sbyte)-1);
            var knifeEqComp = new CompEquippable { parent = hostKnife, props = new CompProperties() };
            knifeEqComp.verbTracker = new VerbTracker(knifeEqComp);
            SetField(typeof(VerbTracker), "verbs", knifeEqComp.verbTracker, new List<Verb>());
            SetField(typeof(ThingWithComps), "comps", hostKnife, new List<ThingComp> { knifeEqComp });

            var hostEqOwner = (ThingOwner<ThingWithComps>)typeof(Pawn_EquipmentTracker).GetField("equipment", All)!.GetValue(hostPawn.equipment)!;
            hostEqOwner.InnerListForReading.Add(hostBow);
            hostBow.holdingOwner = hostEqOwner;
            hostPawn.inventory.innerContainer.InnerListForReading.Add(hostKnife);
            hostKnife.holdingOwner = hostPawn.inventory.innerContainer;
            MarkSpawnedOnMap0(hostPawn, map);

            int reconciles = 0;
            UniversalGizmoInteractionObserver.TestReconcileOverride = (_, _) => reconciles++;

            bool applied = UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, sentTransfers[0].Encoded);
            Check(applied, $"Host TryExecutePawnGearTransfer must succeed on player pawn (encoded='{sentTransfers[0].Encoded}', spawned={hostPawn.Spawned}, facMatch={hostPawn.Faction == playerFaction}, eqCount={hostPawn.equipment.AllEquipmentListForReading.Count}, invCount={hostPawn.inventory.innerContainer.Count}, primary={hostPawn.equipment.Primary?.thingIDNumber})");
            Check(ReferenceEquals(hostPawn.equipment.Primary, hostKnife),
                $"Host Primary weapon must now be Knife (actual={hostPawn.equipment.Primary?.thingIDNumber})");
            Check(hostPawn.inventory.innerContainer.Contains(hostBow) && !hostPawn.inventory.innerContainer.Contains(hostKnife),
                "Host inventory must now hold stowed Bow and no longer hold Knife");
            Check(reconciles == 1, $"Valid player swap must trigger Host reconcile (actual={reconciles})");

            // Non-equippable inventory item MUST be rejected BEFORE touching pawn.equipment and stay in inventory (zero loss/corruption)
            var nonEqDef = new ThingDef { defName = "TestNonEq_W4", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, equipmentType = EquipmentType.None };
            var junkItem = Bare<ThingWithComps>();
            junkItem.thingIDNumber = 40750;
            junkItem.stackCount = 1;
            junkItem.def = nonEqDef;
            SetField(typeof(Thing), "mapIndexOrState", junkItem, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", junkItem, new List<ThingComp>());
            hostPawn.inventory.innerContainer.InnerListForReading.Add(junkItem);
            junkItem.holdingOwner = hostPawn.inventory.innerContainer;
            Check(!UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, "40750:0"),
                "Non-equippable inventory item must be rejected");
            Check(hostPawn.inventory.innerContainer.Contains(junkItem) && !hostPawn.equipment.Contains(junkItem) && ReferenceEquals(hostPawn.equipment.Primary, hostKnife),
                "Rejected non-equippable item must stay in inventory without corrupting equipment");
            Check(reconciles == 2, $"Valid player pawn rejected transfer must still reconcile Client back to Host truth (actual={reconciles})");

            // Failed Apparel Wear rollback: when Wear throws/refuses, Apparel MUST be restored to inventory with zero loss
            var badApparelDef = new ThingDef { defName = "TestBadApparel_W4", thingClass = typeof(Apparel), category = ThingCategory.Item };
            var badApparel = Bare<Apparel>();
            badApparel.thingIDNumber = 40751;
            badApparel.stackCount = 1;
            badApparel.def = badApparelDef; // null apparel props causes Wear() to fail/throw -> must roll back!
            SetField(typeof(Thing), "mapIndexOrState", badApparel, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", badApparel, new List<ThingComp>());
            hostPawn.inventory.innerContainer.InnerListForReading.Add(badApparel);
            badApparel.holdingOwner = hostPawn.inventory.innerContainer;
            Check(!UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, "40751:2"),
                "Invalid Apparel wear must fail closed");
            Check(hostPawn.inventory.innerContainer.Contains(badApparel) && ReferenceEquals(badApparel.holdingOwner, hostPawn.inventory.innerContainer),
                "Failed Apparel wear must roll back item into pawn.inventory with zero item loss");
            Check(reconciles == 3, $"Failed player apparel wear must reconcile Client (actual={reconciles})");

            // Valid player pawn stale/unknown item ID no-op still reconciles Client; Downed player pawn also reconciles Client
            Check(!UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, "99999:0"),
                "Unowned external thingID must be rejected");
            Check(reconciles == 4, $"Stale item ID on valid player pawn must reconcile Client (actual={reconciles})");

            var downedHealth = Bare<Pawn_HealthTracker>();
            SetField(typeof(Pawn_HealthTracker), "healthState", downedHealth, PawnHealthState.Down);
            hostPawn.health = downedHealth;
            Check(!UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, "40731:0"),
                "Downed player pawn transfer must be rejected");
            Check(reconciles == 5, $"Downed player pawn rejection must reconcile Client (actual={reconciles})");

            // Non-player-faction enemy pawn must be rejected SILENTLY (no reconcile broadcast!)
            hostPawn.health = null;
            SetField(typeof(Thing), "factionInt", hostPawn, enemyFaction);
            Check(!UniversalGizmoInteractionObserver.TryExecutePawnGearTransfer(6002, 6010, "40731:0"),
                "Non-player-faction pawn must be rejected");
            Check(reconciles == 5, $"Enemy pawn rejection must remain silent with zero reconcile (actual={reconciles})");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    // ==================== Iteration 3 Live Bug Regressions ====================

    private static void Iter3_StatefulCommandDirectObservation()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        UniversalConfigDialogRelay.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            // 1. Verify [MethodImpl(MethodImplOptions.NoInlining)] on [RimCoopSync] ExecutePawnGearTransfer
            var execMethod = typeof(UniversalGizmoInteractionObserver).GetMethod(
                nameof(UniversalGizmoInteractionObserver.ExecutePawnGearTransfer),
                BindingFlags.Public | BindingFlags.Static);
            Check(execMethod != null && (execMethod.MethodImplementationFlags & MethodImplAttributes.NoInlining) != 0,
                "ExecutePawnGearTransfer must be marked NoInlining so Release JIT never bypasses UniversalActionRelay Harmony prefix");

            var (game, map) = CreateSyntheticMap(6101);
            Current.Game = game;

            var bowDef = new ThingDef { defName = "TestBow_It3", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, equipmentType = EquipmentType.Primary };
            var knifeDef = new ThingDef { defName = "TestKnife_It3", thingClass = typeof(ThingWithComps), category = ThingCategory.Item, equipmentType = EquipmentType.Primary };

            var pawn = MakeSyntheticPawn(6110, name: "RepaintSidearmPawn");
            var sidearmComp = new FakeKeepStatefulComp { parent = pawn, Charge = 1, Mode = "Bow" };
            pawn.AllComps.Add(sidearmComp);
            pawn.equipment = new Pawn_EquipmentTracker(pawn);
            pawn.inventory = new Pawn_InventoryTracker(pawn);
            pawn.apparel = new Pawn_ApparelTracker(pawn);

            var bow = Bare<ThingWithComps>();
            bow.thingIDNumber = 40594;
            bow.stackCount = 1;
            bow.def = bowDef;
            SetField(typeof(Thing), "mapIndexOrState", bow, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", bow, new List<ThingComp>());

            var knife = Bare<ThingWithComps>();
            knife.thingIDNumber = 40595;
            knife.stackCount = 1;
            knife.def = knifeDef;
            SetField(typeof(Thing), "mapIndexOrState", knife, (sbyte)-1);
            SetField(typeof(ThingWithComps), "comps", knife, new List<ThingComp>());

            var eqOwner = (ThingOwner<ThingWithComps>)typeof(Pawn_EquipmentTracker).GetField("equipment", All)!.GetValue(pawn.equipment)!;
            eqOwner.InnerListForReading.Add(bow);
            bow.holdingOwner = eqOwner;
            pawn.inventory.innerContainer.InnerListForReading.Add(knife);
            knife.holdingOwner = pawn.inventory.innerContainer;
            MarkSpawnedOnMap0(pawn, map);

            var cmd = new FakeDeepStatefulSidearmCommand { BoundPawn = pawn };
            var compActions = new List<(ColonyStateActionKind Kind, int TargetId, string Xml)>();
            var gearActions = new List<(int MapId, int PawnId, string Encoded)>();
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, _, _, xml) => compActions.Add((kind, targetId, xml));
            UniversalGizmoInteractionObserver.TestGearTransferOverride = (mid, pid, enc) => gearActions.Add((mid, pid, enc));

            // 2. Direct ProcessInput observation fires even when DrawGizmoGrid_Prefix skipped (e.g. Repaint / virtual click / hotkey)
            object? outerState = UniversalGizmoInteractionObserver.BeginDirectCommandObservation(cmd);
            Check(outerState != null && UniversalGizmoInteractionObserver.IsObservingInteraction,
                "BeginDirectCommandObservation must open observation scope when DrawGizmoGrid did not");

            // Nested re-entrant base.ProcessInput call must return null and NOT double-observe
            object? innerState = UniversalGizmoInteractionObserver.BeginDirectCommandObservation(cmd);
            Check(innerState == null, "Re-entrant BeginDirectCommandObservation inside active scope must return null");

            // Mutate BOTH CompSidearmMemory-style ThingComp AND Pawn equipment/inventory
            sidearmComp.Mode = "Knife";
            eqOwner.InnerListForReading.Remove(bow);
            pawn.inventory.innerContainer.InnerListForReading.Add(bow);
            bow.holdingOwner = pawn.inventory.innerContainer;
            pawn.inventory.innerContainer.InnerListForReading.Remove(knife);
            eqOwner.InnerListForReading.Add(knife);
            knife.holdingOwner = eqOwner;

            Check(!UniversalGizmoInteractionObserver.EndDirectCommandObservation(innerState),
                "Null inner state must be a no-op");
            bool flushed = UniversalGizmoInteractionObserver.EndDirectCommandObservation(outerState);
            Check(flushed && !UniversalGizmoInteractionObserver.IsObservingInteraction,
                "Outer EndDirectCommandObservation must flush diffs and restore _gridDepth to 0");
            Check(compActions.Count == 1 && compActions[0].Kind == ColonyStateActionKind.ThingCompScribe && compActions[0].Xml.Contains("Knife", StringComparison.Ordinal),
                $"Expected exactly 1 ThingCompScribe diff (actual={compActions.Count})");
            Check(gearActions.Count == 1 && gearActions[0].Encoded.Contains("40594:1", StringComparison.Ordinal) && gearActions[0].Encoded.Contains("40595:0", StringComparison.Ordinal),
                $"Expected exactly 1 PawnGearTransfer diff (actual={gearActions.Count}, enc='{gearActions.FirstOrDefault().Encoded}')");

            // 3. When DrawGizmoGrid_Prefix ALREADY opened an observation scope (real mouse click), BeginDirectCommandObservation must NOT double-emit!
            compActions.Clear();
            gearActions.Clear();
            bool gridFlushed = UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { cmd },
                EventType.MouseUp,
                () =>
                {
                    object? nested = UniversalGizmoInteractionObserver.BeginDirectCommandObservation(cmd);
                    Check(nested == null, "Direct ProcessInput hook must defer to active DrawGizmoGrid observation scope");
                    sidearmComp.Mode = "BowAgain";
                    eqOwner.InnerListForReading.Remove(knife);
                    pawn.inventory.innerContainer.InnerListForReading.Add(knife);
                    knife.holdingOwner = pawn.inventory.innerContainer;
                    pawn.inventory.innerContainer.InnerListForReading.Remove(bow);
                    eqOwner.InnerListForReading.Add(bow);
                    bow.holdingOwner = eqOwner;
                    UniversalGizmoInteractionObserver.EndDirectCommandObservation(nested);
                });
            Check(gridFlushed && compActions.Count == 1 && gearActions.Count == 1,
                $"Active DrawGizmoGrid scope + nested ProcessInput must emit strictly once each (comps={compActions.Count}, gear={gearActions.Count})");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
            UniversalConfigDialogRelay.ResetForTest();
            Current.Game = prevGame;
        }
    }

    // ==================== Synthetic Test Doubles ====================

    private sealed class FakeVehicleCarrierThing : ThingWithComps, IThingHolder
    {
        public readonly ThingOwner<Thing> innerContainer;

        public FakeVehicleCarrierThing()
        {
            innerContainer = new ThingOwner<Thing>(this);
        }

        public ThingOwner GetDirectlyHeldThings() => innerContainer;
        public void GetChildHolders(List<IThingHolder> outChildren) => ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, innerContainer);
    }

    private sealed class FakeTrackedPassengerComp : ThingComp, IThingHolder
    {
        public ThingOwner<Thing> innerContainer = null!;
        public ThingOwner GetDirectlyHeldThings() => innerContainer;
        public void GetChildHolders(List<IThingHolder> outChildren) => ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, innerContainer);

        public override void PostExposeData()
        {
            int count = innerContainer?.Count ?? 0;
            Scribe_Values.Look(ref count, "passengerCount", 0);
        }
    }

    private sealed class FakeTrackedVehicleWindow : Window
    {
        public ThingWithComps? Vehicle = null;
        public override void DoWindowContents(Rect inRect) { }
    }

    private sealed class FakeDefMutatingEditorWindow : Window
    {
        public override void DoWindowContents(Rect inRect) { }
        public void MutateDefs(ThingDef d) => DefDatabase<ThingDef>.Add(d);
    }

    private sealed class FakeSaveGameEditorWindow : Window
    {
        public override void DoWindowContents(Rect inRect) { }
        public void ForceSave() => GameDataSaveLoader.SaveGame("test");
    }

    private sealed class FakeDebugToolEditorWindow : Window
    {
        public override void DoWindowContents(Rect inRect) { }
        public void EquipDebugTool(DebugTool t) => DebugTools.curTool = t;
    }

    private sealed class FakeSelectSimilarDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateThing(Thing t) => Find.Selector.Select(t);
    }

    private sealed class FakePipetteDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) { }
    }

    private sealed class FakeCollapsibleGroupDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) { }
    }

    private sealed class FakeEvilEyedropperDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => Map.designationManager.AddDesignation(new Designation(c, DesignationDefOf.Mine));
    }

    private sealed class FakeEvilSelectSimilarSpawnDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => GenSpawn.Spawn(ThingDefOf.Steel, c, Map);
    }

    private interface IFakeExternalModMutator
    {
        void Mutate(IntVec3 c);
    }

    private static class FakeExternalModHelper
    {
        public static int ExternalCounter;
        public static IFakeExternalModMutator? ActiveMutator = null;
        public static void DoOpaqueMutation(IntVec3 c) => ActiveMutator?.Mutate(c);
    }

    private sealed class FakeExternalHelperDeselectDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c)
        {
            FakeExternalModHelper.DoOpaqueMutation(c);
            Find.DesignatorManager.Deselect();
        }
    }

    private sealed class FakeStaticFieldMutatorEyedropperDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => FakeExternalModHelper.ExternalCounter++;
    }

    private sealed class FakeAreaHomeSubclassDesignator : Designator_AreaHomeExpand { }
    private sealed class FakeStripSubclassDesignator : Designator_Strip { }
    private sealed class FakeOpenSubclassDesignator : Designator_Open { }

    private sealed class FakeMixedDesignationAndExternalMutatorDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c)
        {
            Map.designationManager.AddDesignation(new Designation(c, DesignationDefOf.Mine));
            FakeExternalModHelper.DoOpaqueMutation(c);
        }
    }

    private sealed class FakePlanningExtendedDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
    }

    private sealed class FakePrefabDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
    }

    private sealed class FakeProjectionDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
    }

    private sealed class FakeEavesBlueprintDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, c, Map, Rot4.North, Faction.OfPlayer, null);
    }

    private sealed class FakePipeDeconstructDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => Map.designationManager.AddDesignation(new Designation(c, DesignationDefOf.Deconstruct));
    }

    private sealed class FakeDirectSpawnDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateSingleCell(IntVec3 c) => GenSpawn.Spawn(ThingDefOf.Steel, c, Map);
    }

    private sealed class FakeMouseOnlyHaulDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
        public override void DesignateMultiCell(IEnumerable<IntVec3> cells) => _ = Verse.UI.MouseMapPosition();
    }

    private sealed class FakeCustomAreaDesignator : Designator
    {
        public Area? TargetArea;
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
    }

    private sealed class FakeOutpostWorldObject : WorldObject { }

    private sealed class FakeOutpostCargoComp : WorldObjectComp, IThingHolder
    {
        public ThingOwner<Thing> innerContainer = null!;
        public ThingOwner GetDirectlyHeldThings() => innerContainer;
        public void GetChildHolders(List<IThingHolder> outChildren) => ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, innerContainer);
    }

    private sealed class FakeOutpostCompDeliveryWindow : Window
    {
        public static WorldObjectComp? LastCommittedComp;
        public static int LastCommittedThingId;
        public static int LastCommittedCount;

        public FakeOutpostCargoComp? Comp = null;
        public List<TransferableOneWay> Transferables = new();

        public override void DoWindowContents(Rect inRect) { }

        private void DoTransfer()
        {
            LastCommittedComp = Comp;
            if (Transferables.Count > 0 && Transferables[0].things.Count > 0)
            {
                LastCommittedThingId = Transferables[0].things[0].thingIDNumber;
                LastCommittedCount = Transferables[0].CountToTransfer;
            }
        }
    }

    private sealed class FakeThreeWorldObjectCargoWindow : Window
    {
        public WorldObject? A = null;
        public WorldObject? B = null;
        public WorldObject? C = null;
        public List<TransferableOneWay> Transferables = new();
        public override void DoWindowContents(Rect inRect) { }
        private void Accept() { }
    }

    private sealed class FakeMixedThingAndWorldCargoWindow : Window
    {
        public Pawn? Carrier = null;
        public WorldObject? Outpost = null;
        public List<TransferableOneWay> Transferables = new();
        public override void DoWindowContents(Rect inRect) { }
        private void Accept() { }
    }

    private sealed class FakeOnGuiFaultCompA : GameComponent
    {
        public FakeOnGuiFaultCompA(Game game) { }
    }

    private sealed class FakeDirectSidearmsGizmo : Gizmo
    {
        public ThingComp? BoundComp;
        public GameComponent? BoundGlobal;
        public override float GetWidth(float maxWidth) => 75f;
        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms) =>
            new(GizmoState.Clear);
    }

    private sealed class FakeStatefulMultiButtonCommand : Command
    {
        private int _clickedSlot;
        public Pawn? BoundPawn;

        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
        {
            _clickedSlot = 7;
            return new GizmoResult(GizmoState.Clear);
        }

        public override void ProcessInput(Event ev)
        {
            int slot = _clickedSlot;
            if (BoundPawn != null)
            {
                var comp = BoundPawn.AllComps.OfType<FakeKeepStatefulComp>().FirstOrDefault();
                if (comp != null) comp.Mode = "Slot" + slot;
            }
        }

        public void SimulateClickAndProcess(int slot, FakeKeepStatefulComp comp)
        {
            _clickedSlot = slot;
            comp.Mode = "Slot" + _clickedSlot;
        }
    }

    private sealed class FakeStatelessCustomCommand : Command
    {
        public int Clicks;
        public override void ProcessInput(Event ev) => Clicks++;
    }

    private static class FakeMp12ParamTarget
    {
        [Multiplayer.API.SyncMethod]
        public static void ApplySettings12(
            int p1, int p2, int p3, int p4, int p5, int p6,
            int p7, int p8, int p9, int p10, int p11, int p12)
        {
            _ = p1 + p2 + p3 + p4 + p5 + p6 + p7 + p8 + p9 + p10 + p11 + p12;
        }
    }

    private sealed class FakeSubTurretComp : ThingComp
    {
        public List<FakeSubTurret> Turrets = new();
    }

    private sealed class FakeSubTurret : IExposable
    {
        public Thing? parent;
        public string TurretLabel = string.Empty;
        public bool Enabled = true;

        public void ExposeData()
        {
            Scribe_Values.Look(ref TurretLabel, "turretLabel", string.Empty);
            Scribe_Values.Look(ref Enabled, "enabled", true);
        }

        [Multiplayer.API.SyncMethod]
        public void ToggleHoldFire() => Enabled = !Enabled;

        [Multiplayer.API.SyncMethod]
        public static void SetHoldFireStatic(FakeSubTurret turret, bool enabled) => turret.Enabled = enabled;
    }

    private sealed class FakeMapParentWithChildMap : WorldObject, IThingHolder
    {
        public Map? LinkedMap;
        public ThingOwner? GetDirectlyHeldThings() => null;
        public void GetChildHolders(List<IThingHolder> outChildren)
        {
            if (LinkedMap != null)
                outChildren.Add(LinkedMap);
        }
    }

    private sealed class FakeMapRefMapComp(Map map) : MapComponent(map)
    {
        public Map? RefMap;
        public override void ExposeData()
        {
            Scribe_References.Look(ref RefMap, "refMap");
        }
    }

    private sealed class FakeShapePlanWallsDesignator : Designator
    {
        public Map? MapForTest;
        public DesignationDef? PlanDef;
        public ColorDef? ColorDef;

        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;

        public override void DesignateMultiCell(IEnumerable<IntVec3> cells)
        {
            _ = Verse.UI.MouseMapPosition();
        }

        public override void DesignateSingleCell(IntVec3 c)
        {
            if (MapForTest?.designationManager != null && PlanDef != null)
            {
                try { MapForTest.designationManager.AddDesignation(new Designation(c, PlanDef, ColorDef)); }
                catch (NullReferenceException) { /* FleckMaker.ThrowMetaPuffs needs full offline map.flecks */ }
            }
        }
    }

    private sealed class FakeMenuOnlyLauncherDesignator : Designator_Cells
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
    }

    private sealed class FakePipeRemovalModeDesignator : Designator
    {
        public ThingDef? RemovalMode;
        public override AcceptanceReport CanDesignateCell(IntVec3 c) => RemovalMode != null;
        public override void DesignateSingleCell(IntVec3 c) { }
    }

    private sealed class FakeHeraldryWorldComp(World world) : WorldComponent(world)
    {
        public HashSet<Pawn> heraldry_pawns = new();
    }

    private sealed class FakePawnSetMapComp(Map map) : MapComponent(map)
    {
        public HashSet<Pawn> trackedPawns = new();
    }

    private sealed class FakePadComp : ThingComp { }

    private sealed class FakeDeepStatefulSidearmCommand : Command
    {
        public Pawn? BoundPawn;
        private int _deepSlot;

        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms) => Level1();
        private GizmoResult Level1() => Level2();
        private GizmoResult Level2() => Level3();
        private GizmoResult Level3()
        {
            _deepSlot = 40738;
            return new GizmoResult(GizmoState.Clear);
        }

        public override void ProcessInput(Event ev)
        {
            _ = _deepSlot;
        }
    }

    // ==================== T6-12 Tests (12a..12d) ====================

    private sealed class FakeStandardCommand_T612 : Command
    {
        public override void ProcessInput(Event ev) { }
    }

    private sealed class FakeDirectGizmo_T612 : Gizmo
    {
        public override float GetWidth(float maxWidth) => 75f;
        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms) =>
            new(GizmoState.Clear);
    }

    private sealed class FakeSliderGizmo_T612 : Gizmo_Slider
    {
        protected override string Title => "Slider";
        protected override float ValuePercent => 0.5f;
        protected override float Target { get; set; }
        protected override bool DraggingBar { get; set; }
        protected override string GetTooltip() => "Slider";
    }

    private static void T6_12a_FloatMenuTradeContextGuard_AndDiagnostics()
    {
        UniversalIntentPatches.ResetFloatMenuDiagnosticsForTest();
        NativeUniversalExecutors.ResetFloatMenuDiagnosticForTest();

        Check(!UniversalIntentPatches.HasCompleteFloatMenuTradeContext(null, null, out string r0) &&
              r0 == "missing_target_pawn", $"Expected missing_target_pawn, got '{r0}'");

        var selector = MakeSyntheticPawn(61201, name: "Neg");
        SetField(typeof(Thing), "factionInt", selector, Bare<Faction>());

        var trader = MakeSyntheticPawn(61202, name: "Trader");
        Check(!UniversalIntentPatches.HasCompleteFloatMenuTradeContext(trader, new[] { selector }, out string r1) &&
              r1 == "missing_mindState", $"Expected missing_mindState, got '{r1}'");

        trader.mindState = Bare<Verse.AI.Pawn_MindState>();
        Check(!UniversalIntentPatches.HasCompleteFloatMenuTradeContext(trader, new[] { selector }, out string r2) &&
              r2 == "missing_trader", $"Expected missing_trader, got '{r2}'");

        var tracker = Bare<Pawn_TraderTracker>();
        tracker.traderKind = new TraderKindDef { defName = "Caravan_Outlander_BulkGoods" };
        trader.trader = tracker;
        Check(UniversalIntentPatches.HasCompleteFloatMenuTradeContext(trader, new[] { selector }, out string r3) &&
              r3.Length == 0, $"Complete trader context should pass, got '{r3}'");

        // Diagnostic snapshot must work safely with partial mirror state and include key identifiers
        string diag = UniversalIntentPatches.DescribeFloatMenuDiagnosticContext(new[] { selector }, trader);
        Check(diag.Contains("61201", StringComparison.Ordinal) &&
              diag.Contains("61202", StringComparison.Ordinal) &&
              diag.Contains("Caravan_Outlander_BulkGoods", StringComparison.Ordinal) &&
              diag.Contains("mindState=True", StringComparison.Ordinal) &&
              diag.Contains("lord=none", StringComparison.Ordinal),
              $"Unexpected float-menu diagnostic context: '{diag}'");
    }

    private static void T6_12b_GizmoControlClassification_AndIdleRepaintZeroXml()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        try
        {
            Check(UniversalGizmoInteractionObserver.ClassifyGizmoControl(null) ==
                  UniversalGizmoInteractionObserver.GizmoControlFamily.LocalOnlyDisplay,
                  "null gizmo should classify as LocalOnlyDisplay");
            Check(UniversalGizmoInteractionObserver.ClassifyGizmoControl(new FakeSliderGizmo_T612()) ==
                  UniversalGizmoInteractionObserver.GizmoControlFamily.SliderDrag,
                  "Gizmo_Slider should classify as SliderDrag");
            Check(UniversalGizmoInteractionObserver.ClassifyGizmoControl(new FakeDirectGizmo_T612()) ==
                  UniversalGizmoInteractionObserver.GizmoControlFamily.DirectOnGuiWriter,
                  "Direct non-core Gizmo should classify as DirectOnGuiWriter");
            Check(UniversalGizmoInteractionObserver.ClassifyGizmoControl(new FakeDeepStatefulSidearmCommand()) ==
                  UniversalGizmoInteractionObserver.GizmoControlFamily.StatefulMultiButtonCommand,
                  "Stateful multi-button Command should classify as StatefulMultiButtonCommand");
            Check(UniversalGizmoInteractionObserver.ClassifyGizmoControl(new FakeStandardCommand_T612()) ==
                  UniversalGizmoInteractionObserver.GizmoControlFamily.StandardCommand,
                  "Standard stateless Command should classify as StandardCommand");

            // Idle redraw events must never perform XML capture
            var direct = new FakeDirectGizmo_T612();
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { direct }, EventType.Repaint, () => { });
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { direct }, EventType.Layout, () => { });
            UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                new Gizmo[] { direct }, EventType.MouseMove, () => { });

            Check(UniversalGizmoInteractionObserver.XmlCaptureCount == 0,
                $"Idle redraw must produce 0 XML captures, got {UniversalGizmoInteractionObserver.XmlCaptureCount}");
            Check(UniversalGizmoInteractionObserver.LastCapturedXmlBytes == 0,
                $"Idle redraw must produce 0 captured XML bytes, got {UniversalGizmoInteractionObserver.LastCapturedXmlBytes}");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
        }
    }

    private static void T6_12c_StandardCommandSkipsXmlObserver_NoDoubleEmit()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        try
        {
            var stdCmd = new FakeStandardCommand_T612 { defaultLabel = "Toggle" };
            var state = UniversalGizmoInteractionObserver.BeginDirectCommandObservation(stdCmd);
            Check(state == null, "Standard command must skip XML observation to avoid double intent + delta emit");
            Check(UniversalGizmoInteractionObserver.SkippedStandardCommandCount == 1,
                $"Expected SkippedStandardCommandCount == 1, got {UniversalGizmoInteractionObserver.SkippedStandardCommandCount}");
            Check(UniversalGizmoInteractionObserver.XmlCaptureCount == 0,
                $"Standard command must not capture XML, got {UniversalGizmoInteractionObserver.XmlCaptureCount}");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
        }
    }

    private static void T6_12d_DragCancelWindowOverlay_AndGearIdentityPreserved()
    {
        UniversalGizmoInteractionObserver.ResetForTest();
        var prevGame = Current.Game;
        try
        {
            var (game, map) = CreateSyntheticMap(6129);
            Current.Game = game;

            // Cancelling a pending drag (e.g. modal window opened) clears drag baseline with zero XML capture
            UniversalGizmoInteractionObserver.InvalidatePendingDragBaseline();
            Check(!UniversalGizmoInteractionObserver.HasPendingDragBaselineForTest,
                "Pending drag baseline must be cleared on cancel/window overlay");
            Check(UniversalGizmoInteractionObserver.XmlCaptureCount == 0,
                "Drag cancellation must not emit XML capture");

            // Equipment/container identity snapshot helper remains active
            var pawn = MakeSyntheticPawn(61210, name: "GearCheck");
            MarkSpawnedOnMap0(pawn, map);
            var slots = UniversalGizmoInteractionObserver.CapturePawnGearSlots(pawn);
            Check(slots != null, "CapturePawnGearSlots must remain active for spawned pawns");
        }
        finally
        {
            UniversalGizmoInteractionObserver.ResetForTest();
            Current.Game = prevGame;
        }
    }
}
