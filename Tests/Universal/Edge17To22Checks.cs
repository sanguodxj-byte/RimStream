using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static class Edge17To22Checks
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, Action> runTest)
    {
        runTest("EDGE17_Breakdown_CandidateAndSignature", CheckBreakdown);
        runTest("EDGE18_StatefulDlcCompFields_DirtyCandidatesAndSignatures", CheckExtendedCompSignatures);
        runTest("EDGE19_GizmoControls_SendFailureRestoresAuthoritativeBaseline", CheckGizmoRollback);
        runTest("EDGE20_AsyncRpc_SpectatorCompletesWithoutPendingOrSend", CheckAsyncRpcSpectator);
        runTest("EDGE21_ItabCaptures_SendFailureRestoresAllBeforeStates", CheckItabRollback);
        runTest("EDGE22_GlobalDiff_FailedSendIsNotReportedAsEmitted", CheckObserverFailedSend);
        runTest("EDGE22_Faction_NameColorSignatureAndAuthoritativeApply", CheckFactionPresentation);
    }

    private static void CheckBreakdown()
    {
        var previousGame = Current.Game;
        EnterSingleMapGame();
        try
        {
            var building = NewCompositeThing(17001);
            var comp = Bare<CompBreakdownable>();
            SetComps(building, comp);
            Require(HostSyncPublisher.IsCoreVisualScanCandidate(building),
                $"Breakdownable gate failed: spawned={building.Spawned}, sync={HostSyncPublisher.IsSyncableThing(building)}, nonCore={HostSyncPublisher.HasNonCoreModTypeOrComp(building)}, comps={building.AllComps?.Count ?? -1}, getComp={building.TryGetComp<CompBreakdownable>() != null}");
            ulong before = HostSyncPublisher.ComputeCoreVisualSignature(building);
            SetField(comp, "brokenDownInt", true);
            Require(before != HostSyncPublisher.ComputeCoreVisualSignature(building), "BrokenDown transition must change the published signature");
        }
        finally
        {
            Current.Game = previousGame;
        }
    }

    private static void CheckExtendedCompSignatures()
    {
        var previousGame = Current.Game;
        EnterSingleMapGame();
        try
        {
        CheckComp<CompMaintainable>(17011, comp => comp.ticksSinceMaintain = 250);
        CheckComp<CompPollutionPump>(17012,
            comp => SetField(comp, "ticksUntilPump", 600),
            comp => SetField(comp, "currentIntervalPumps", 3),
            comp => SetField(comp, "disabledByArtificialBuildings", true));
        CheckComp<CompDissolution>(17013, comp => SetField(comp, "dissolveTicks", 300));
        CheckComp<CompStudyUnlocks>(17014,
            comp => SetField(comp, "nextIndex", 2),
            comp => SetField(comp, "studyProgress", 1));
        CheckComp<CompDryadCocoon>(17015,
            comp => SetField(comp, "tickComplete", 2000),
            comp => SetField(comp, "tree", NewBuilding(17099)));
        CheckComp<CompVoidStructure>(17016, comp => SetField(comp, "activated", true));
        CheckComp<CompFleshmassHeart>(17017,
            comp => comp.threatPoints = 125f,
            comp => SetField(comp, "fleshbeastPoints", 90f),
            comp => SetField(comp, "nextFleshbeast", 4000),
            comp => SetField(comp, "lastGrowthCycle", 3500),
            comp => SetField(comp, "nerveBundlesThisGrowthCycle", 3),
            comp => SetField(comp, "spittersThisGrowthCycle", 2));
        }
        finally
        {
            Current.Game = previousGame;
        }
    }

    private static void CheckComp<TComp>(int id, params Action<TComp>[] mutations) where TComp : ThingComp    {
        var building = NewCompositeThing(id);
        var comp = Bare<TComp>();
        SetComps(building, comp);
        Require(HostSyncPublisher.IsCoreVisualScanCandidate(building), $"{typeof(TComp).Name} must be a visual dirty-scan candidate");
        ulong previous = HostSyncPublisher.ComputeCoreVisualSignature(building);
        foreach (var mutation in mutations)
        {
            mutation(comp);
            ulong after = HostSyncPublisher.ComputeCoreVisualSignature(building);
            Require(previous != after, $"{typeof(TComp).Name} field change did not affect signature");
            previous = after;
        }
    }

    private static void CheckGizmoRollback()
    {
        var previousEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var previousSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        try
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;
            int attempts = 0;
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) =>
            {
                attempts++;
                throw new InvalidOperationException("Synthetic transport failure");
            };

            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 19001;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(pawn, (sbyte)-1);
            var entropy = new Pawn_PsychicEntropyTracker(pawn) { limitEntropyAmount = false };
            var carrierOwner = NewBuilding(19002);
            var carrier = Bare<CompMechCarrier>();
            carrier.parent = carrierOwner;
            carrier.maxToFill = 4;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(carrierOwner, (sbyte)-1);
            UniversalGizmoSliderSync.CommitControls(
            [
                new(entropy, 1),
                new(carrier, 2)
            ], isClient: true);
            Require(entropy.limitEntropyAmount && carrier.maxToFill == 2 && attempts == 2,
                "Control send failures must restore entropy and carrier baselines; observer/footer guards must not skip the send");

            var gene = Bare<Gene_Hemogen>();
            gene.hemogenPacksAllowed = true;
            SetMember(gene, "pawn", pawn);
            var gizmo = Bare<GeneGizmo_ResourceHemogen>();
            typeof(GeneGizmo_Resource).GetField("gene", AllInstance)!.SetValue(gizmo, gene);
            var sliderType = typeof(UniversalGizmoSliderSync);
            object state = Activator.CreateInstance(
                sliderType.GetNestedType("SliderGuiState", BindingFlags.NonPublic)!,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [true, true, 0f, true, false, false],
                culture: null)!;
            sliderType.GetField("_onGuiDepth", AllStatic)!.SetValue(null, 1);
            try
            {
                sliderType.GetMethod("GizmoSlider_GizmoOnGUI_Postfix", AllStatic)!
                    .Invoke(null, [gizmo, state]);
            }
            finally
            {
                sliderType.GetField("_onGuiDepth", AllStatic)!.SetValue(null, 0);
            }
            Require(!gene.hemogenPacksAllowed && attempts == 3,
                "Slider-header send failure must restore the before toggle after the failed emit");
        }
        finally
        {
            UniversalGizmoSliderSync.ResetControlDrags();
            CoopPresenceManager.LocalSpectatorOverrideForTest = previousSpectator;
            UniversalConfigDialogRelay.TestEmitOverride = previousEmit;
        }
    }

    private static void CheckAsyncRpcSpectator()
    {
        var previousSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        var previousGame = Current.Game;
        var previousMirror = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!.GetValue(null);
        try
        {
            var game = Bare<Game>();
            Current.Game = game;
            typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!
                .SetValue(null, new System.WeakReference<Game>(game));
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            var method = typeof(EdgeAsyncService).GetMethod(nameof(EdgeAsyncService.GenerateAsync), AllStatic)!;
            Require(UniversalActionRelay.RegisterAsyncHostService(method), "Async test service registration failed");
            var prefix = typeof(UniversalActionRelay).GetMethod("AsyncHostService_Prefix", AllStatic)!;
            object?[] arguments = [method, null, new object?[] { "spectator" }, null];
            bool invokeOriginal = (bool)prefix.Invoke(null, arguments)!;
            Require(!invokeOriginal && arguments[3] is Task<string?> { IsCompletedSuccessfully: true } completed && completed.Result == null,
                "Spectator AsyncRpc must immediately complete with its default task result without Begin or send");
        }
        finally
        {
            UniversalActionRelay.ResetAsyncExchange();
            CoopPresenceManager.LocalSpectatorOverrideForTest = previousSpectator;
            typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!.SetValue(null, previousMirror);
            Current.Game = previousGame;
        }
    }

    private static void CheckItabRollback()
    {
        var previousEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var previousSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        try
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;
            int attempts = 0;
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) =>
            {
                attempts++;
                throw new InvalidOperationException("Synthetic transport failure");
            };

            var apparelPawn = Bare<Pawn>();
            apparelPawn.def = new ThingDef { defName = "Edge21Human" };
            apparelPawn.thingIDNumber = 21001;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(apparelPawn, (sbyte)-1);
            apparelPawn.outfits = new Pawn_OutfitTracker(apparelPawn);
            Require(GenericITabCompSync.TryCaptureForcedApparelSnapshot(apparelPawn, true, out var apparelState),
                "Forced-apparel fixture must capture");
            var apparel = Bare<Apparel>();
            apparel.thingIDNumber = 21002;
            apparelPawn.outfits.forcedHandler.ForcedApparel.Add(apparel);
            GenericITabCompSync.EndForcedApparelCapture(apparelState);
            Require(apparelPawn.outfits.forcedHandler.ForcedApparel.Count == 0,
                "Forced apparel must roll back on failed send");

            var studThing = Bare<ThingWithComps>();
            studThing.thingIDNumber = 21003;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(studThing, (sbyte)-1);
            var studComp = Bare<CompStudiable>();
            studComp.studyEnabled = true;
            GenericITabCompSync.EndStudyNotesCapture((studThing, studComp, false, true));
            Require(!studComp.studyEnabled, "Study toggle must roll back on failed send");

            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 21004;
            typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(pawn, (sbyte)-1);
            pawn.playerSettings = NewPlayerSettings();
            pawn.playerSettings.followDrafted = true;
            pawn.playerSettings.followFieldwork = true;
            pawn.playerSettings.animalForage = true;
            pawn.playerSettings.animalDig = true;
            GenericITabCompSync.EndTrainingFlagsCapture((pawn, 0, true));
            Require(!pawn.playerSettings.followDrafted && !pawn.playerSettings.followFieldwork &&
                    !pawn.playerSettings.animalForage && !pawn.playerSettings.animalDig,
                "All training flags must roll back on failed send");

            pawn.guilt = Bare<Pawn_GuiltTracker>();
            pawn.guilt.awaitingExecution = true;
            GenericITabCompSync.EndCharacterGuiltCapture((pawn, false, true));
            Require(!pawn.guilt.awaitingExecution, "Guilt flag must roll back on failed send");

            pawn.health = Bare<Pawn_HealthTracker>();
            pawn.health.beCarriedByCaravanIfSick = true;
            var method = typeof(GenericITabCompSync).GetMethod("EndCaravanHealthCapture", AllStatic)!;
            var tupleType = typeof(ValueTuple<List<(Pawn, bool)>, bool>);
            var firstTuple = ValueTuple.Create(pawn, false);
            var listType = typeof(List<>).MakeGenericType(firstTuple.GetType());
            var list = Activator.CreateInstance(listType)!;
            listType.GetMethod("Add")!.Invoke(list, [firstTuple]);
            method.Invoke(null, [Activator.CreateInstance(tupleType, [list, true])]);
            Require(!pawn.health.beCarriedByCaravanIfSick, "Caravan health toggle must roll back on failed send");
            Require(attempts == 5, $"Expected five failed emits, got {attempts}");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = previousSpectator;
            UniversalConfigDialogRelay.TestEmitOverride = previousEmit;
        }
    }

    private static void CheckObserverFailedSend()
    {
        var previousEmit = UniversalConfigDialogRelay.TestEmitOverride;
        var previousSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        var previousGame = Current.Game;
        var observer = typeof(UniversalGizmoInteractionObserver);
        var previousDepth = (int)observer.GetField("_gridDepth", AllStatic)!.GetValue(null)!;
        try
        {
            int attempts = 0;
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) =>
            {
                attempts++;
                throw new InvalidOperationException("Synthetic transport failure");
            };
            var world = Bare<World>();
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;
            var component = new EdgeWorldComponent(world);
            world.components = [component];
            var game = Bare<Game>();
            game.components = [];
            SetField(game, "worldInt", world);
            Current.Game = game;
            object? state = observer.GetMethod("BeginDirectCommandObservation", AllStatic)!
                .Invoke(null, [new EdgeStateCommand(component)]);
            Require(state != null, "Observer must capture a non-core global component baseline");
            component.Value = 2;
            observer.GetField("_gridDepth", AllStatic)!.SetValue(null, 1);
            bool emitted = UniversalGizmoInteractionObserver.EndDirectCommandObservation(state);
            Require(!emitted && attempts == 1,
                "Failed global component send must not be reported as an emitted diff");

            var genericSnapshot = ExposableDiffSession.CaptureGlobalComponent(component) ??
                throw new InvalidOperationException("Generic ITab must capture the same component");
            component.Value = 3;
            var genericType = typeof(GenericITabCompSync);
            var targetSnapshotList = (System.Collections.IList)Activator.CreateInstance(
                typeof(List<>).MakeGenericType(genericType.GetNestedType("TargetSnapshot", BindingFlags.NonPublic)!))!;
            var genericState = Activator.CreateInstance(
                genericType.GetNestedType("FillTabState", BindingFlags.NonPublic)!,
                [true, targetSnapshotList, null, new List<ExposableDiffSession.GlobalCompSnap> { genericSnapshot }, null, null]);
            bool genericEmitted = (bool)genericType.GetMethod("PublishDiffs", AllStatic)!.Invoke(null, [genericState])!;
            Require(!genericEmitted && attempts == 2,
                "Generic ITab must not acknowledge direct component diffs after a failed send");
        }
        finally
        {
            observer.GetField("_gridDepth", AllStatic)!.SetValue(null, previousDepth);
            Current.Game = previousGame;
            CoopPresenceManager.LocalSpectatorOverrideForTest = previousSpectator;
            UniversalConfigDialogRelay.TestEmitOverride = previousEmit;
        }
    }

    private static void CheckFactionPresentation()
    {
        var sourceManager = NewFactionManager(22001, "old", default);
        var rawFactions = ManagerFactions(sourceManager);
        rawFactions[0] = Bare<Faction>();
        rawFactions[0].loadID = 22001;
        Require(WorldReferenceBatch.ComputeFactionRelationsSignature(sourceManager) != 0,
            "Faction relation signature must tolerate not-yet-initialized faction names");

        var source = NewFactionManager(22001, "派|Alpha", new Color(0.1f, 0.2f, 0.3f, 0.4f));
        ulong initial = WorldReferenceBatch.ComputeFactionRelationsSignature(source);
        var faction = ManagerFactions(source)[0];
        faction.Name = "派|Beta";
        Require(initial != WorldReferenceBatch.ComputeFactionRelationsSignature(source),
            "Faction.Name must alter the relations publication signature");
        initial = WorldReferenceBatch.ComputeFactionRelationsSignature(source);
        faction.color = new Color(0.5f, 0.6f, 0.7f, 0.8f);
        Require(initial != WorldReferenceBatch.ComputeFactionRelationsSignature(source),
            "Faction.color must alter the relations publication signature");

        var target = NewFactionManager(22001, "old", new Color(0.1f, 0.2f, 0.3f, 0.4f));
        int changed = WorldReferenceBatch.ApplyFactionPresentationUpdates(target,
            [(22001, faction.Name, faction.color.GetValueOrDefault())]);
        Require(changed == 2 && ManagerFactions(target)[0].Name == faction.Name &&
                ManagerFactions(target)[0].color.Equals(faction.color),
            "Authoritative faction name/color payload must apply in place");

        var batchType = typeof(WorldReferenceBatch);
        string wire = (string)batchType.GetMethod("EncodeFactionPresentation", AllStatic)!
            .Invoke(null, [faction])!;
        object?[] decodeArgs = [wire, null];
        Require((bool)batchType.GetMethod("TryDecodeFactionPresentation", AllStatic)!.Invoke(null, decodeArgs)!,
            "Faction presentation must survive its existing WorldReference wire path");
        var decoded = decodeArgs[1]!;
        Require((string)decoded.GetType().GetField("Item2")!.GetValue(decoded)! == "派|Beta" &&
                ((Color)decoded.GetType().GetField("Item3")!.GetValue(decoded)!).Equals(faction.color),
            "Presentation codec must preserve Unicode and a pipe character without confusing delimiters");
        object?[] invalidArgs = [wire + "|trailing", null];
        Require(!(bool)batchType.GetMethod("TryDecodeFactionPresentation", AllStatic)!.Invoke(null, invalidArgs)!,
            "Malformed faction presentation payload must be rejected");
    }

    private static Building NewBuilding(int id)
    {
        var building = Bare<Building>();
        building.thingIDNumber = id;
        building.def = new ThingDef
        {
            defName = $"Edge{id}",
            category = ThingCategory.Building,
            thingClass = typeof(Building),
            selectable = true,
            useHitPoints = false
        };
        typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(building, (sbyte)0);
        return building;
    }

    private static ThingWithComps NewCompositeThing(int id)
    {
        var thing = Bare<ThingWithComps>();
        thing.thingIDNumber = id;
        thing.def = new ThingDef
        {
            defName = $"EdgeComposite{id}",
            category = ThingCategory.Item,
            thingClass = typeof(ThingWithComps),
            selectable = true,
            useHitPoints = false
        };
        typeof(Thing).GetField("mapIndexOrState", AllInstance)!.SetValue(thing, (sbyte)0);
        return thing;
    }

    private static void EnterSingleMapGame()
    {
        var map = Bare<Map>();
        map.uniqueID = 17000;
        var game = Bare<Game>();
        SetField(game, "maps", new List<Map> { map });
        game.currentMapIndex = 0;
        Current.Game = game;
    }

    private static Pawn_PlayerSettings NewPlayerSettings() => Bare<Pawn_PlayerSettings>();

    private static void SetComps(ThingWithComps owner, params ThingComp[] comps)
    {
        foreach (var comp in comps) comp.parent = owner;
        typeof(ThingWithComps).GetField("comps", AllInstance)!.SetValue(owner, new List<ThingComp>(comps));
    }

    private static FactionManager NewFactionManager(int id, string name, Color color)
    {
        var faction = Bare<Faction>();
        faction.loadID = id;
        faction.Name = name;
        faction.color = color;
        var manager = Bare<FactionManager>();
        SetField(manager, "allFactions", new List<Faction> { faction });
        return manager;
    }

    private static List<Faction> ManagerFactions(FactionManager manager) => manager.AllFactionsListForReading;

    private static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField<T>(T target, string name, object? value) where T : class
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, AllInstance | BindingFlags.DeclaredOnly);
            if (field == null) continue;
            field.SetValue(target, value);
            return;
        }
        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static void SetMember<T>(T target, string name, object? value) where T : class
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, AllInstance | BindingFlags.DeclaredOnly);
            if (field != null)
            {
                field.SetValue(target, value);
                return;
            }
            var property = type.GetProperty(name, AllInstance | BindingFlags.DeclaredOnly);
            if (property?.SetMethod != null)
            {
                property.SetValue(target, value);
                return;
            }
        }
        throw new MissingMemberException(target.GetType().FullName, name);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class EdgeWorldComponent(World world) : WorldComponent(world)
    {
        internal int Value;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Value, "value");
        }
    }

    private static class EdgeAsyncService
    {
        internal static Task<string?> GenerateAsync(string _) => Task.FromResult<string?>("must-not-run");
    }

    private sealed class EdgeStateCommand(WorldComponent linked) : Command_Action
    {
        public WorldComponent Linked = linked;
    }
}
