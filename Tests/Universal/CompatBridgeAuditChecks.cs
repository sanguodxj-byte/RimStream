#pragma warning disable CS0169, CS0414, CS0649
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static class CompatBridgeAuditChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ARCH-U23 check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    internal static void Run(Action<string, Action> run)
    {
        run("ArchU23_ThingSubObject_DistinctTypes_DerivedSubclasses_AndNestedWrapper", SubObjectConsolidation);
        run("ArchU23_WindowActionRelay_DerivedWindow_NullGuard_AndUnsupportedFieldFallback", WindowActionConsolidation);
        run("ArchU23_VisualAdapters_DerivedSubclasses_SharedClock_AndMissingFieldDegradation", VisualAdapterConsolidation);
        run("T6_10_AManaOdysseyAdapter_Isolation_Toggle_And_Degradation", AManaOdysseyAdapterIsolationAndToggle);
        run("T6_10_CoverageSummary_StaticCandidatesNeverCountAsPassed", CoverageSummaryStaticGuard);
        run("ULC_Batch1_OptionalAdapterGating_GenericNullableColor_StructVisualSpec_AndClassifiers", UniversalLayerBatch1Consolidation);
        run("ULC_Batch2_SyncHash_CompSchemaRegistry_AndScalarFieldParity", UniversalLayerBatch2Consolidation);
        run("ULC_Batch3_DropdownOptionCapture_AndSyncHashHelperParity", UniversalLayerBatch3Consolidation);
        run("ULC_Batch4_SyncHashComplete_SubstatePolicy_AndTransferableHelpers", UniversalLayerBatch4Consolidation);
    }

    private static void WithSyntheticMap(int mapId, Action<Map> body)
    {
        var prevGame = Current.Game;
        try
        {
            var map = Bare<Map>();
            map.uniqueID = mapId;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.components = new List<MapComponent>();
            var game = Bare<Game>();
            game.tickManager = Bare<TickManager>();
            typeof(TickManager).GetField("ticksGameInt", All)?.SetValue(game.tickManager, 600);
            typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;
            body(map);
        }
        finally
        {
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = prevGame;
        }
    }

    // --- Synthetic distinct & derived sub-object hierarchy (zero content-mod DLL references) ---

    private class BaseTurretModule
    {
        public Thing? vehicle;
        public string key = string.Empty;
        public LocalTargetInfo LastTarget = LocalTargetInfo.Invalid;
        public bool AutoTarget { get; set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public virtual void SetTarget(LocalTargetInfo target) => LastTarget = target;
    }

    private sealed class DerivedHeavyTurretModule : BaseTurretModule
    {
        public int BarrelCount = 2;
    }

    private sealed class MissingOwnerTurretModule
    {
        public string key = "orphan";
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SetTarget(LocalTargetInfo target) { }
    }

    private sealed class CompTurretHost : ThingComp
    {
        public readonly List<BaseTurretModule> turrets = new();
    }

    private abstract class AbstractFrameworkAbility
    {
        // Intentionally null lazy ThingComp field before live Pawn field to verify multi-owner fallback.
        private ThingComp? comp;
        public Pawn? pawn;
        public Def? def;
        public int currentTargetingIndex = 2;
        public int CastCount;

        protected ThingComp? UnusedComp => comp;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public virtual void CreateCastJob(GlobalTargetInfo[] targets) => CastCount += targets?.Length ?? 0;
    }

    private sealed class DerivedPsycastAbility : AbstractFrameworkAbility
    {
        public float NeuralHeat = 15f;
    }

    private sealed class AbilityWithoutTargetIndexField
    {
        public Pawn? pawn;
        public Def? def;
        public int Casts;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void CreateCastJob(GlobalTargetInfo[] targets) => Casts++;
    }

    private sealed class CompAbilityHost : ThingComp
    {
        public readonly List<object> learnedAbilities = new();
    }

    private class BasePipeProcess : ILoadReferenceable
    {
        private readonly ThingWithComps parent;
        private readonly string id;
        public int TickLeft = 200;

        public BasePipeProcess(ThingWithComps parent, string id)
        {
            this.parent = parent;
            this.id = id;
        }

        public string GetUniqueLoadID() => $"Process_{id}_{parent.thingIDNumber}";

        [MethodImpl(MethodImplOptions.NoInlining)]
        public virtual void Notify_OverclockChange(float oldMultiplier)
        {
            var comp = parent.GetComp<CompPipeProcessorHost>();
            if (comp != null && comp.overclockMultiplier > 0f)
                TickLeft = (int)(TickLeft * oldMultiplier / comp.overclockMultiplier);
        }
    }

    private sealed class DerivedCatalystProcess(ThingWithComps parent, string id) : BasePipeProcess(parent, id);

    private sealed class PipeProcessStackWrapper
    {
        private readonly List<BasePipeProcess> processes = new();
        public void Add(BasePipeProcess p) => processes.Add(p);
    }

    private sealed class CompPipeProcessorHost : ThingComp
    {
        public float overclockMultiplier = 1f;
        private readonly PipeProcessStackWrapper processStack = new();
        public void AddProcess(BasePipeProcess p) => processStack.Add(p);
    }

    private static void SubObjectConsolidation()
    {
        var harmony = new Harmony("rimcoop.test.arch_u23.subobj");
        UniversalActionRelay.Initialize(harmony);
        try
        {
            WithSyntheticMap(77, map =>
            {
                // 1. Turret base & derived subclass via ModCompatRelayBridge.BindTurretSubObjectMethods (key-based, reordered list)
                Check(ModCompatRelayBridge.BindTurretSubObjectMethods(typeof(MissingOwnerTurretModule)) == 0,
                    "Sub-object missing owner field must degrade safely with 0 registrations");
                Check(ModCompatRelayBridge.BindTurretSubObjectMethods(typeof(BaseTurretModule)) == 2,
                    "BaseTurretModule SetTarget + set_AutoTarget must register generically");

                var vehicle = Bare<Building>();
                vehicle.thingIDNumber = 7001;
                vehicle.def = new ThingDef { defName = "SyntheticTank", category = ThingCategory.Building, thingClass = typeof(Building) };
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(vehicle, (sbyte)0);
                map.listerThings.AllThings.Add(vehicle);

                var turretComp = new CompTurretHost { parent = vehicle };
                var mainGun = new BaseTurretModule { vehicle = vehicle, key = "main_cannon" };
                var coaxGun = new DerivedHeavyTurretModule { vehicle = vehicle, key = "coax_heavy" };
                turretComp.turrets.Add(mainGun);
                turretComp.turrets.Add(coaxGun);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(vehicle, new List<ThingComp> { turretComp });

                int mapId = -1;
                Check(UniversalActionRelay.TryEncodeReceiver(coaxGun, out var encodedTurret, ref mapId) &&
                      encodedTurret.Kind == RelayArgKind.ThingSubObject && mapId == 77,
                    "Derived turret must encode as generic ThingSubObject");

                // Reorder list on host before resolving: key discriminator must still find coaxGun, not mainGun.
                turretComp.turrets.Reverse();
                Check(UniversalActionRelay.TryDecodeValue(encodedTurret, typeof(BaseTurretModule), 77, out var resolvedTurret) &&
                      ReferenceEquals(resolvedTurret, coaxGun),
                    "Reordered derived turret must resolve by key discriminator");

                // Duplicate key ambiguity must fail closed.
                turretComp.turrets.Add(new DerivedHeavyTurretModule { vehicle = vehicle, key = "coax_heavy" });
                Check(!UniversalActionRelay.TryDecodeValue(encodedTurret, typeof(BaseTurretModule), 77, out _),
                    "Duplicate sub-object key must fail closed");
                turretComp.turrets.RemoveAt(turretComp.turrets.Count - 1);

                // 2. Abstract ability base + derived subclass with null lazy ThingComp field & populated Pawn field
                Check(UniversalActionRelay.IsWireTypeSupported(typeof(AbstractFrameworkAbility), isTarget: true),
                    "Abstract sub-object base type with owner fields must pass wire support check");
                Check(VanillaExpandedCompatBridge.BindAbilityFrameworkMethods(null, typeof(AbstractFrameworkAbility), null) == 1,
                    "Abstract ability CreateCastJob must register generically");
                Check(VanillaExpandedCompatBridge.BindAbilityFrameworkMethods(null, typeof(AbilityWithoutTargetIndexField), null) == 1,
                    "Ability missing optional currentTargetingIndex field must still register safely");

                var caster = Bare<Pawn>();
                caster.thingIDNumber = 7002;
                caster.def = new ThingDef { defName = "SyntheticCaster", category = ThingCategory.Pawn, thingClass = typeof(Pawn) };
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(caster, (sbyte)0);
                map.listerThings.AllThings.Add(caster);

                var abComp = new CompAbilityHost { parent = caster };
                var defA = new ThingDef { defName = "Psy_Fireball" };
                var defB = new ThingDef { defName = "Psy_IceWall" };
                var abA = new DerivedPsycastAbility { pawn = caster, def = defA, currentTargetingIndex = 1 };
                var abB = new DerivedPsycastAbility { pawn = caster, def = defB, currentTargetingIndex = 0 };
                var abMissingField = new AbilityWithoutTargetIndexField { pawn = caster, def = defA };
                abComp.learnedAbilities.Add(abA);
                abComp.learnedAbilities.Add(abB);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(caster, new List<ThingComp> { abComp });

                VanillaExpandedCompatBridge.ResetClientAbilityTargetingIndex(abA);
                VanillaExpandedCompatBridge.ResetClientAbilityTargetingIndex(abMissingField); // must not throw
                Check(abA.currentTargetingIndex == -1, "Optional currentTargetingIndex must reset on compatible subclass");

                int abMap = -1;
                Check(UniversalActionRelay.TryEncodeReceiver(abB, out var encodedAb, ref abMap) &&
                      encodedAb.Kind == RelayArgKind.ThingSubObject,
                    "Derived ability with null comp field & valid pawn field must encode via fallback owner field");
                abComp.learnedAbilities.Reverse();
                Check(UniversalActionRelay.TryDecodeValue(encodedAb, typeof(AbstractFrameworkAbility), 77, out var resolvedAb) &&
                      ReferenceEquals(resolvedAb, abB),
                    "Derived ability must resolve by def discriminator across list reorder");

                // 3. PipeSystem-like 1-level wrapper (Comp -> ProcessStack -> List<Process>)
                Check(VanillaExpandedCompatBridge.BindPipeProcessMethods(typeof(BasePipeProcess)) == 1,
                    "Pipe process Notify_OverclockChange must register generically");
                var machine = Bare<Building>();
                machine.thingIDNumber = 7003;
                machine.def = new ThingDef { defName = "SyntheticPipeMachine", category = ThingCategory.Building, thingClass = typeof(Building) };
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(machine, (sbyte)0);
                map.listerThings.AllThings.Add(machine);

                var procComp = new CompPipeProcessorHost { parent = machine, overclockMultiplier = 2.0f };
                var p1 = new BasePipeProcess(machine, "p1") { TickLeft = 400 };
                var p2 = new DerivedCatalystProcess(machine, "p2") { TickLeft = 300 };
                procComp.AddProcess(p1);
                procComp.AddProcess(p2);
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(machine, new List<ThingComp> { procComp });

                int procMap = -1;
                Check(UniversalActionRelay.TryEncodeReceiver(p2, out var encodedProc, ref procMap) &&
                      encodedProc.Kind == RelayArgKind.ThingSubObject,
                    "Nested wrapper process must encode as ThingSubObject");
                Check(UniversalActionRelay.TryDecodeValue(encodedProc, typeof(BasePipeProcess), 77, out var resolvedProc) &&
                      ReferenceEquals(resolvedProc, p2),
                    "Nested wrapper derived process must resolve identically");

                var methodKey = UniversalRelayCodec.BuildMethodKey(typeof(BasePipeProcess).GetMethod(nameof(BasePipeProcess.Notify_OverclockChange))!);
                var envB64 = UniversalRelayCodec.EncodeEnvelopeToBase64(
                    new RelayCallEnvelope(methodKey, RelayMode.HostOnly, encodedProc, [RelayArgValue.FromFloat(1.0f)]));
                var act = new ColonyStateActionPayload(1, 77, 1, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostOnly, string.Empty, envB64);
                Check(UniversalActionRelay.TryApplyAction(act, isHost: true) && p2.TickLeft == 150 && p1.TickLeft == 400,
                    $"Authoritative Notify_OverclockChange must scale only p2.TickLeft to 150 (got {p2.TickLeft})");
            });
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
        }
    }

    // --- Window Action generic receiver tests ---

    private class BaseCraftWindow : Window
    {
        protected Thing? fuel;
        public Pawn? unusedPawn;
        public static ThingDef? LastCraftedDef;
        public static Type? LastExecutedWindowType;
        public static int LastConsumedThingId;

        public BaseCraftWindow(Thing? fuel, Pawn? pawn)
        {
            this.fuel = fuel;
            unusedPawn = pawn;
        }

        public override void DoWindowContents(Rect inRect) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Create(ThingDef abilityDef)
        {
            LastExecutedWindowType = GetType();
            LastCraftedDef = abilityDef;
            LastConsumedThingId = fuel?.thingIDNumber ?? -1;
        }
    }

    private sealed class DerivedCraftWindow(Thing? fuel, Pawn? pawn) : BaseCraftWindow(fuel, pawn);

    private sealed class UnsupportedStreamWindow : Window
    {
        private readonly Stream _unencodable = Stream.Null;
        public override void DoWindowContents(Rect inRect) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SaveToStream(int x) => _ = _unencodable.CanRead ? x : 0;
    }

    private static void WindowActionConsolidation()
    {
        var harmony = new Harmony("rimcoop.test.arch_u23.win");
        UniversalActionRelay.Initialize(harmony);
        var craftDef = new ThingDef { defName = "RimCoop_ArchU23_PsyringDef" };
        DefDatabase<ThingDef>.Add(craftDef);
        try
        {
            var badMethod = typeof(UnsupportedStreamWindow).GetMethod(nameof(UnsupportedStreamWindow.SaveToStream))!;
            Check(!UniversalActionRelay.RegisterWindowAction(badMethod),
                "Window method reading non-wire Stream field must degrade safely and refuse registration");

            Check(VanillaExpandedCompatBridge.BindVpeMethods(null, null, typeof(BaseCraftWindow), typeof(ThingDef)) == 1,
                "BaseCraftWindow.Create must register via generic RegisterWindowAction");

            WithSyntheticMap(78, map =>
            {
                var fuel = Bare<Thing>();
                fuel.thingIDNumber = 7801;
                fuel.def = craftDef;
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(fuel, (sbyte)0);
                map.listerThings.AllThings.Add(fuel);

                var createMethod = typeof(BaseCraftWindow).GetMethod(nameof(BaseCraftWindow.Create))!;
                string key = UniversalRelayCodec.BuildMethodKey(createMethod);

                // Invoke through authoritative dispatch using a derived window instance.
                var derivedWin = new DerivedCraftWindow(fuel, null);
                var regEntry = typeof(UniversalActionRelay).GetField("RegistryByKey", All)!
                    .GetValue(null) as System.Collections.IDictionary;
                object entryObj = regEntry![key]!;
                var encoder = (Func<object?, RelayArgValue>)entryObj.GetType().GetField("CustomTargetEncoder", All)!.GetValue(entryObj)!;

                var encodedTarget = encoder(derivedWin);
                Check(encodedTarget.Kind == RelayArgKind.List, "Derived window receiver must encode state list");

                BaseCraftWindow.LastCraftedDef = null;
                BaseCraftWindow.LastExecutedWindowType = null;
                BaseCraftWindow.LastConsumedThingId = -1;

                string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(
                    new RelayCallEnvelope(key, RelayMode.HostOnly, encodedTarget, [RelayArgValue.FromDef(typeof(ThingDef).FullName!, craftDef.defName)]));
                var act = new ColonyStateActionPayload(1, 78, 1, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostOnly, string.Empty, b64);
                Check(UniversalActionRelay.TryApplyAction(act, isHost: true), "Window action must apply on Host");
                Check(BaseCraftWindow.LastExecutedWindowType == typeof(DerivedCraftWindow) &&
                      BaseCraftWindow.LastCraftedDef == craftDef &&
                      BaseCraftWindow.LastConsumedThingId == 7801,
                    "Derived window runtime type and inherited private/protected Thing field must reconstruct accurately");

                // Null required Thing field must fail closed during encoding.
                var brokenWin = new DerivedCraftWindow(null, null);
                Check(encoder(brokenWin).Kind == RelayArgKind.Null, "Null required owner Thing field must fail closed");
            });
        }
        finally
        {
            typeof(DefDatabase<ThingDef>).GetMethod("Remove", All)?.Invoke(null, [craftDef]);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    // --- Visual Adapters: derived subclasses, shared render clock, and missing-field safe degradation ---

#pragma warning disable CS0649
    private struct PressureWave
    {
        public Vector3 pos;
        public float radius;
        public float start;
        public Color color;
    }

    private class BasePressureMapComp(Map map) : MapComponent(map)
    {
        private readonly List<PressureWave> active = new();
        public List<PressureWave> Waves => active;
    }

    private sealed class DerivedPressureMapComp(Map map) : BasePressureMapComp(map);

    private sealed class MissingFieldMapComp(Map map) : MapComponent(map);

    private enum SyntheticRigState : byte { Idle = 0, Walk = 1 }

    private struct SyntheticSteering
    {
        public float DesiredBodyHeadingDeg, DesiredLookHeadingDeg, ContinuousTicks, MovedDistanceCells, LastBodyHeadingStepDeg;
        public bool IsMoving, HasExplicitLookTarget, IsCombatTarget;
        public SyntheticRigState AnimState;
    }

    private class BaseSyntheticRigComp : ThingComp
    {
        private Def? currentClip;
        private SyntheticRigState animState = SyntheticRigState.Walk;
        private SyntheticSteering currentSteeringCtx = new() { DesiredBodyHeadingDeg = 90f, IsMoving = true, AnimState = SyntheticRigState.Walk };
        private float currentHeadingDeg = 45f, walkCyclePhaseTicks = 3f, turnCyclePhaseTicks, oneShotElapsedTicks,
            continuousSpinTicks, lastStepHeadingDeltaDeg, sleepCurlProgress01, sleepCurlSideSign = 1f,
            sleepIdleClockTicks, sleepBreathTicks, blendDurationTicks = 2f;
        public int PublishedCalls;
        public int FlushedCalls;

        public override List<PawnRenderNode>? CompRenderNodes() => null;
        public override void CompTick() { }
        private void EvaluateCurrentPoseAndPublish(float dt) => PublishedCalls++;
        private void FlushPendingDynamicMeshesOnMainThread(bool force) => FlushedCalls += force ? 10 : 1;
    }

    private sealed class DerivedSyntheticRigComp : BaseSyntheticRigComp;

    private sealed class IncompleteSyntheticRigComp : ThingComp
    {
        private float currentHeadingDeg;
    }

    private class BaseLocalClockVisualComp : ThingComp
    {
        public int AccumulatedTicks;
        public int CustomFlushCount;
        public override List<PawnRenderNode>? CompRenderNodes() => null;
        public override void CompTick() { }
        protected void FlushPendingDynamicMeshesOnMainThread(bool force) => CustomFlushCount++;
    }

    private sealed class DerivedLocalClockVisualComp : BaseLocalClockVisualComp;
#pragma warning restore CS0649

    private static void VisualAdapterConsolidation()
    {
        try
        {
            // 1. BurstVisualAdapter on derived MapComponent with private base field + shared ClientVisualTicker render clock
            ClientVisualTicker.VisualRealtimeSecondsOverrideForTest = 50.0f;
            var map = Bare<Map>();
            var hostComp = new DerivedPressureMapComp(map);
            var clientComp = new DerivedPressureMapComp(map);
            map.components = new List<MapComponent> { clientComp };

            var adapter = new BurstVisualAdapter(typeof(BasePressureMapComp), pressure: true);
            Check(ReferenceEquals(adapter.Resolve(map), clientComp),
                "MapVisualAdapter.Resolve must match derived MapComponent subclass");

            // Duplicate assignable MapComponents on the same map must reject ambiguously.
            map.components.Add(new DerivedPressureMapComp(map));
            Check(adapter.Resolve(map) == null, "Ambiguous derived MapComponents on same map must return null");
            map.components.RemoveAt(1);

            hostComp.Waves.Add(new PressureWave { pos = new Vector3(4f, 0f, 6f), radius = 3.5f, start = 49.6f, color = Color.cyan });
            byte[] captured = adapter.Capture(hostComp);
            Check(captured.Length > 2, "Pressure wave within [0, 1.2s] on shared clock must capture");

            ClientVisualTicker.VisualRealtimeSecondsOverrideForTest = 100.0f;
            var player = adapter.Create(map, clientComp);
            Check(player.Apply(new MapVisualFrame(1, 1, 10, 1, 3, 1, captured)) &&
                  clientComp.Waves.Count == 1 &&
                  Math.Abs(clientComp.Waves[0].start - 99.6f) < 0.01f,
                "Client playback must anchor burst age against shared ClientVisualTicker render clock");

            // Missing field on MapComponent must fail binding cleanly without unhandled crash via MapVisualRegistry.Bind
            bool missingThrew = false;
            try { _ = new BurstVisualAdapter(typeof(MissingFieldMapComp), pressure: true); }
            catch (MissingFieldException) { missingThrew = true; }
            Check(missingThrew, "Missing required visual list field must raise MissingFieldException for MapVisualRegistry fallback");

            // 2. RigPoseBridge.Binding on derived Comp with private base fields + missing-field safe degradation
            var binding = new RigPoseBridge.Binding(typeof(DerivedSyntheticRigComp));
            var hostRig = new DerivedSyntheticRigComp();
            var clientRig = new DerivedSyntheticRigComp();
            var pose = binding.Read(hostRig);
            Check(pose.Heading == 45f && pose.State == 1 && binding.Publish(clientRig, pose, 2f) &&
                  clientRig.PublishedCalls == 1 && clientRig.FlushedCalls == 10,
                "RigPoseBridge.Binding must read and publish private base fields/methods on derived ThingComp");

            bool incompleteRigThrew = false;
            try { _ = new RigPoseBridge.Binding(typeof(IncompleteSyntheticRigComp)); }
            catch (MissingFieldException) { incompleteRigThrew = true; }
            Check(incompleteRigThrew, "Incomplete rig component must fail binding cleanly so client stays passive");

            // 3. PawnVisualRegistry base registration + derived ThingComp runtime resolution & generalized FlushPending*OnMainThread
            PawnVisualRegistry.RegisterVisualUpdate(typeof(BaseLocalClockVisualComp), (c, dt) =>
                ((BaseLocalClockVisualComp)c).AccumulatedTicks += dt);

            var derivedClockComp = new DerivedLocalClockVisualComp();
            PawnVisualRegistry.StepLocal(derivedClockComp, 100, paused: false);
            PawnVisualRegistry.StepLocal(derivedClockComp, 104, paused: false);
            PawnVisualRegistry.StepLocal(derivedClockComp, 120, paused: false); // clamped to +6
            Check(derivedClockComp.AccumulatedTicks == 10,
                $"Derived ThingComp must inherit base RegisterVisualUpdate clock callback (expected 10, got {derivedClockComp.AccumulatedTicks})");

            Check(ClientAnimationDriver.FlushVisualRenderNodeCompOnMainThread(derivedClockComp) &&
                  derivedClockComp.CustomFlushCount == 1,
                "Hierarchy FlushPendingDynamicMeshesOnMainThread must discover inherited base mesh flush method");
        }
        finally
        {
            ClientVisualTicker.Reset();
            ClientAnimationDriver.Reset();
        }
    }

    private static void AManaOdysseyAdapterIsolationAndToggle()
    {
        string? prevEnv = Environment.GetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS");
        try
        {
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", null);
            ModCompatRelayBridge.ResetOptionalAdapterStateForTest();
            ManaInteractionBridge.ResetBoundFlagForTest();

            // 1. Registry completeness for AManaOdyssey and remaining dedicated bridges (T6-10b)
            Check(ModCompatRelayBridge.OptionalAdapters.Length >= 9,
                "OptionalAdapters registry must document AManaOdyssey and remaining dedicated bridges");
            var manaEntry = ModCompatRelayBridge.OptionalAdapters
                .FirstOrDefault(e => e.AdapterId == ModCompatRelayBridge.AManaOdysseyAdapterId);
            Check(manaEntry != null &&
                  manaEntry.OwnerBridge.Contains("ManaInteractionBridge", StringComparison.Ordinal) &&
                  manaEntry.OwnerBridge.Contains("ManaRecipeCodec", StringComparison.Ordinal) &&
                  manaEntry.OwnerBridge.Contains("ManaTargetPreview", StringComparison.Ordinal) &&
                  manaEntry.OwnerBridge.Contains("ManaPresentationAdapter", StringComparison.Ordinal) &&
                  manaEntry.OwnerBridge.Contains("ManaVisualAdapter", StringComparison.Ordinal) &&
                  manaEntry.Dependencies.Length > 0 &&
                  manaEntry.FallbackBehavior.Length > 0 &&
                  !string.IsNullOrWhiteSpace(manaEntry.MigrationCondition),
                "AManaOdyssey registry entry must enumerate all 5 adapter components, dependencies, fallback, and migration condition");
            Check(ModCompatRelayBridge.OptionalAdapters.All(e =>
                    !string.IsNullOrWhiteSpace(e.TargetAssembly) &&
                    e.Dependencies.Length > 0 &&
                    e.FallbackBehavior.Length > 0 &&
                    !string.IsNullOrWhiteSpace(e.MigrationCondition)),
                "Every registered dedicated bridge must specify target assembly, dependencies, fallback, and migration condition");

            // 2. State: target mod NOT present
            var notPresent = ModCompatRelayBridge.ApplyAManaOdysseyAdapter(null);
            Check(notPresent == ModCompatRelayBridge.OptionalAdapterState.NotPresent &&
                  ModCompatRelayBridge.GetOptionalAdapterState(ModCompatRelayBridge.AManaOdysseyAdapterId) == ModCompatRelayBridge.OptionalAdapterState.NotPresent &&
                  !ManaInteractionBridge.IsBound,
                "Missing AManaOdyssey must return NotPresent without binding ManaInteractionBridge");

            // 3. State: target mod PRESENT but adapter explicitly disabled
            var syntheticAssembly = typeof(CompatBridgeAuditChecks).Assembly;
            ModCompatRelayBridge.SetOptionalAdapterEnabledForTest(ModCompatRelayBridge.AManaOdysseyAdapterId, false);
            var disabled = ModCompatRelayBridge.ApplyAManaOdysseyAdapter(syntheticAssembly);
            ManaInteractionBridge.Bind(syntheticAssembly);
            Check(disabled == ModCompatRelayBridge.OptionalAdapterState.Disabled &&
                  ModCompatRelayBridge.GetOptionalAdapterState(ModCompatRelayBridge.AManaOdysseyAdapterId) == ModCompatRelayBridge.OptionalAdapterState.Disabled &&
                  !ManaInteractionBridge.IsBound &&
                  ModCompatRelayBridge.IsOptionalAdapterEnabled("VehicleFramework"),
                "Disabled AManaOdyssey adapter must skip Mana bindings while keeping other generic/optional paths enabled");

            // 4. Environment variable disable path (case-insensitive)
            ModCompatRelayBridge.SetOptionalAdapterEnabledForTest(ModCompatRelayBridge.AManaOdysseyAdapterId, null);
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", "amanaodyssey");
            Check(!ModCompatRelayBridge.IsOptionalAdapterEnabled(ModCompatRelayBridge.AManaOdysseyAdapterId) &&
                  ModCompatRelayBridge.IsOptionalAdapterEnabled("RimTalk"),
                "RIMCOOP_DISABLE_ADAPTERS env var must disable only named adapters");
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", null);

            // 5. State: target mod PRESENT and adapter enabled
            ModCompatRelayBridge.SetOptionalAdapterEnabledForTest(ModCompatRelayBridge.AManaOdysseyAdapterId, true);
            var active = ModCompatRelayBridge.ApplyAManaOdysseyAdapter(syntheticAssembly);
            Check(active == ModCompatRelayBridge.OptionalAdapterState.Active &&
                  ModCompatRelayBridge.GetOptionalAdapterState(ModCompatRelayBridge.AManaOdysseyAdapterId) == ModCompatRelayBridge.OptionalAdapterState.Active &&
                  ManaInteractionBridge.IsBound,
                "Enabled AManaOdyssey adapter must activate and bind ManaInteractionBridge");
        }
        finally
        {
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", prevEnv);
            ModCompatRelayBridge.ResetOptionalAdapterStateForTest();
            ManaInteractionBridge.ResetBoundFlagForTest();
        }
    }

    private static void CoverageSummaryStaticGuard()
    {
        var samples = new[]
        {
            new CoverageSample("Interaction", "Vanilla.Command_Toggle", CapabilityEvidence.Registered, CoverageOutcome.UniversalPass),
            new CoverageSample("Interaction", "AManaOdyssey.Window_Spellforge", CapabilityEvidence.Registered, CoverageOutcome.AdapterRequired),
            new CoverageSample("Interaction", "UnknownMod.CustomGizmo", CapabilityEvidence.Candidate, null),
            new CoverageSample("State", "Vanilla.CompRefuelable", CapabilityEvidence.Registered, CoverageOutcome.UniversalPass),
            new CoverageSample("State", "UnknownMod.StaticFlag", CapabilityEvidence.Review, null),
            new CoverageSample("State", "DisabledAdapter.CustomState", CapabilityEvidence.Candidate, CoverageOutcome.Degraded),
            new CoverageSample("Presentation", "AManaOdyssey.MapComponent_Vfx", CapabilityEvidence.Registered, CoverageOutcome.AdapterRequired),
            new CoverageSample("Presentation", "BrokenMod.DrawHook", CapabilityEvidence.Review, CoverageOutcome.Failed),
            new CoverageSample("Presentation", "UnverifiedMod.Hud", CapabilityEvidence.Candidate, null)
        };

        var summary = ModCapabilityScanner.SummarizeCoverage("test-manifest", 561, samples);
        Check(summary.PackageCount == 561 && summary.ManifestLabel == "test-manifest",
            "Coverage summary must retain manifest label and package count");
        Check(summary.Interaction == new CoverageBreakdown(3, 1, 1, 0, 0, 1),
            $"Interaction breakdown mismatch: {summary.Interaction}");
        Check(summary.State == new CoverageBreakdown(3, 1, 0, 1, 0, 1),
            $"State breakdown mismatch: {summary.State}");
        Check(summary.Presentation == new CoverageBreakdown(3, 0, 1, 0, 1, 1),
            $"Presentation breakdown mismatch: {summary.Presentation}");
    }

    private sealed class CustomCosmeticColorComp : ThingComp
    {
        public Color? primaryTint = null;
        public Color? legalNullTint = null;
        public List<Color?> customTintSlots = new() { null, null, Color.green };
    }

    private struct CustomBurstRecord
    {
        public Vector3 location;
        public float size;
        public float bornAt;
        public Color tint;
    }

    private sealed class CustomBurstMapComp : MapComponent
    {
        public List<CustomBurstRecord> items = new();
        public CustomBurstMapComp(Map map) : base(map) { }
    }

    private sealed class SyntheticVehicleLikePawn : Pawn
    {
        public object? Handlers => null;
    }

    private static void UniversalLayerBatch1Consolidation()
    {
        string? prevEnv = Environment.GetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS");
        float? prevClock = ClientVisualTicker.VisualRealtimeSecondsOverrideForTest;
        try
        {
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", null);
            ModCompatRelayBridge.ResetOptionalAdapterStateForTest();

            // 1. All 11 OptionalAdapters (including GiddyUp migrated out of Core) obey unified TryApplyOptionalAdapter
            Check(ModCompatRelayBridge.OptionalAdapters.Length >= 11 &&
                  ModCompatRelayBridge.OptionalAdapters.Any(a => a.AdapterId == "GiddyUp"),
                "OptionalAdapters must include GiddyUp and all registered adapters");

            int invokeCount = 0;
            Check(ModCompatRelayBridge.TryApplyOptionalAdapter("GiddyUp", targetPresent: false, () => invokeCount++) ==
                  ModCompatRelayBridge.OptionalAdapterState.NotPresent && invokeCount == 0,
                "Missing adapter target must return NotPresent without invoking apply");

            ModCompatRelayBridge.SetOptionalAdapterEnabledForTest("GiddyUp", false);
            Check(ModCompatRelayBridge.TryApplyOptionalAdapter("GiddyUp", targetPresent: true, () => invokeCount++) ==
                  ModCompatRelayBridge.OptionalAdapterState.Disabled && invokeCount == 0 &&
                  ModCompatRelayBridge.GetOptionalAdapterState("GiddyUp") == ModCompatRelayBridge.OptionalAdapterState.Disabled,
                "Disabled adapter must return Disabled without invoking apply");

            ModCompatRelayBridge.SetOptionalAdapterEnabledForTest("GiddyUp", true);
            Check(ModCompatRelayBridge.TryApplyOptionalAdapter("GiddyUp", targetPresent: true, () => invokeCount++) ==
                  ModCompatRelayBridge.OptionalAdapterState.Active && invokeCount == 1 &&
                  ModCompatRelayBridge.GetOptionalAdapterState("GiddyUp") == ModCompatRelayBridge.OptionalAdapterState.Active,
                "Enabled present adapter must invoke apply once and record Active");

            // 2. Extracted Core.RenderSideEffectSuppressor matches ModCompatRelayBridge forwarding wrapper
            var directFound = RenderSideEffectSuppressor.SuppressRenderDrivenTickSchedulers(typeof(CompatBridgeAuditChecks).Assembly, dryRunForTest: true);
            var forwardedFound = ModCompatRelayBridge.SuppressRenderDrivenTickSchedulers(typeof(CompatBridgeAuditChecks).Assembly, dryRunForTest: true);
            Check(directFound.Count == forwardedFound.Count,
                $"RenderSideEffectSuppressor direct ({directFound.Count}) and forwarded ({forwardedFound.Count}) counts must match");

            // 3. Generic ThingComp Nullable<Color> and List<Color?> hydration works for non-HAR comps
            var customComp = new CustomCosmeticColorComp();
            Check(ThingScribeSerializer.IsCustomAppearanceColorCompType(typeof(CustomCosmeticColorComp)) &&
                  ThingScribeSerializer.HasNullableColorCompFields(typeof(CustomCosmeticColorComp)),
                "Custom non-HAR comp with Color?/List<Color?> must be detected structurally");
            var xmlDoc = new System.Xml.XmlDocument();
            xmlDoc.LoadXml("<thing><primaryTint>(0.2, 0.4, 0.6, 1)</primaryTint><legalNullTint IsNull=\"true\" /><customTintSlots><li>(1, 0, 0, 1)</li><li IsNull=\"true\" /><li>(0, 1, 0, 1)</li></customTintSlots></thing>");
            ThingScribeSerializer.EnsureCompNullableColorsInitializedFromXml(customComp, xmlDoc.DocumentElement);
            Check(customComp.primaryTint.HasValue && Math.Abs(customComp.primaryTint.Value.g - 0.4f) < 0.01f,
                "Non-HAR scalar Color? field must hydrate from authoritative XML");
            Check(!customComp.legalNullTint.HasValue,
                "IsNull=true Color? field must remain null");
            Check(customComp.customTintSlots[0].HasValue && Math.Abs(customComp.customTintSlots[0]!.Value.r - 1f) < 0.01f &&
                  !customComp.customTintSlots[1].HasValue,
                "Non-HAR List<Color?> must hydrate non-null XML slots while preserving IsNull=true slots");

            // 4. Structural pawn & vehicle classifiers require no hardcoded mod names
            Check(MirrorXmlSanitizer.LooksLikePawnClassName("Verse.Pawn") &&
                  MirrorXmlSanitizer.LooksLikePawnClassName("Vehicles.VehiclePawn") &&
                  MirrorXmlSanitizer.LooksLikePawnClassName("AnyMod.CustomMechPawn") &&
                  !MirrorXmlSanitizer.LooksLikePawnClassName("AnyMod.CompPawn") &&
                  !MirrorXmlSanitizer.LooksLikePawnClassName("AnyMod.BuildingPawn"),
                "LooksLikePawnClassName must classify pawn subclasses structurally");

            var vehicleDef = new ThingDef
            {
                thingClass = typeof(SyntheticVehicleLikePawn),
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            var plainPawnDef = new ThingDef
            {
                thingClass = typeof(Pawn),
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            Check(HostDefCatalogBuilder.IsVehicleLikePawnDef(vehicleDef) &&
                  !HostDefCatalogBuilder.IsVehicleLikePawnDef(plainPawnDef),
                "IsVehicleLikePawnDef must detect structural vehicle-like Pawn subclasses without substring matching");

            // 5. Declarative StructVisualAdapterSpec works end-to-end with arbitrary custom field names
            var customSpec = new StructVisualAdapterSpec(
                ChannelId: 99,
                Version: 1,
                CollectionField: "items",
                PositionField: "location",
                ScaleField: "size",
                StartTimeField: "bornAt",
                UsesRealtimeSeconds: true,
                AppearanceField: "tint",
                MaxRealtimeAgeSeconds: 2.0f);
            var customVisualAdapter = new BurstVisualAdapter(typeof(CustomBurstMapComp), customSpec);
            var map = Bare<Map>();
            var hostComp = new CustomBurstMapComp(map);
            var clientComp = new CustomBurstMapComp(map);
            hostComp.items.Add(new CustomBurstRecord
            {
                location = new Vector3(7f, 0f, 9f),
                size = 2.5f,
                bornAt = 59.5f,
                tint = Color.yellow
            });
            ClientVisualTicker.VisualRealtimeSecondsOverrideForTest = 60.0f;
            byte[] payload = customVisualAdapter.Capture(hostComp);
            Check(payload.Length > 2, "Declarative StructVisualAdapterSpec must capture active custom burst records");
            ClientVisualTicker.VisualRealtimeSecondsOverrideForTest = 120.0f;
            var player = customVisualAdapter.Create(map, clientComp);
            Check(player.Apply(new MapVisualFrame(1, 1, 10, 1, 99, 1, payload)) &&
                  clientComp.items.Count == 1 &&
                  Math.Abs(clientComp.items[0].bornAt - 119.5f) < 0.01f &&
                  Math.Abs(clientComp.items[0].size - 2.5f) < 0.01f,
                "Declarative StructVisualAdapterSpec must replay custom burst records accurately");
        }
        finally
        {
            ClientVisualTicker.VisualRealtimeSecondsOverrideForTest = prevClock;
            Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", prevEnv);
            ModCompatRelayBridge.ResetOptionalAdapterStateForTest();
        }
    }

    private sealed class SchemaParityComp : ThingComp
    {
        public int chargeCount = 7;
        public float progress = 0.25f;
        public bool active = true;
        public IntRange range = new(2, 8);
        public Thing? linkedThing = null;
        public List<Thing>? linkedList = null;
        public Color? accentColor = null;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref chargeCount, "chargeCount", 7);
            Scribe_Values.Look(ref progress, "progress", 0.25f);
            Scribe_Values.Look(ref active, "active", true);
            Scribe_Values.Look(ref range, "range");
            Scribe_References.Look(ref linkedThing, "linkedThing");
            Scribe_Collections.Look(ref linkedList, "linkedList", LookMode.Reference);
            Scribe_Values.Look(ref accentColor, "accentColor");
        }
    }

    private static void UniversalLayerBatch2Consolidation()
    {
        // 1. SyncHash bit-for-bit parity with SyncPerfTuning.ComputeFnv1a64 and WorldReferenceBatch.Signature
        Check(SyncHash.ComputeString("RimCoop_Hash_Parity") == SyncPerfTuning.ComputeFnv1a64("RimCoop_Hash_Parity"),
            "SyncHash.ComputeString must match SyncPerfTuning.ComputeFnv1a64");
        Check(SyncHash.ComputeString(string.Empty) == SyncHash.OffsetBasis,
            "Empty string hash must equal FNV-1a OffsetBasis");

        ulong manual = SyncHash.OffsetBasis;
        SyncHash.Mix(ref manual, 10);
        SyncHash.Mix(ref manual, 20);
        SyncHash.Mix(ref manual, 30);
        Check(manual == WorldReferenceBatch.Signature(new[] { 10, 20, 30 }),
            "SyncHash.Mix(int) must match WorldReferenceBatch.Signature");

        ulong hNull = SyncHash.OffsetBasis;
        SyncHash.MixStringOrZero(ref hNull, null);
        Check(hNull == unchecked((SyncHash.OffsetBasis ^ 0UL) * SyncHash.Prime),
            "MixStringOrZero must emit 0 sentinel for null/empty strings");

        // 2. CompSchemaRegistry single authoritative schema unifies SectorIntegrityReconciler,
        // ThingScribeSerializer, and ComponentScalarDeltaSync
        CompSchemaRegistry.ClearCacheForTest();
        var schema = CompSchemaRegistry.Get(typeof(SchemaParityComp));
        var reconcilerFields = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(SchemaParityComp));
        Check(schema.PersistedFields.Length == reconcilerFields.Length && schema.PersistedFields.Length >= 6,
            $"CompSchemaRegistry persisted fields ({schema.PersistedFields.Length}) must match SectorIntegrityReconciler ({reconcilerFields.Length})");
        Check(schema.IsDirtyScanProvablyCovered,
            "SchemaParityComp with all provably fast-digestable fields must report IsDirtyScanProvablyCovered");
        Check(schema.IsCustomAppearanceColorComp && schema.HasNullableColorFields && schema.NullableColorFields.Length == 1,
            "SchemaParityComp nullable Color? field must populate NullableColorFields");

        var chargeEntry = schema.Fields.FirstOrDefault(f => f.Field.Name == nameof(SchemaParityComp.chargeCount));
        Check(chargeEntry.Field != null && chargeEntry.IsOmittedDefaultResetEligible &&
              chargeEntry.ScalarKind == ScalarFieldKind.Int32 &&
              chargeEntry.HasScribeBinding && chargeEntry.ScribeBinding.XmlLabel == "chargeCount" &&
              Equals(chargeEntry.ScribeBinding.DefaultValue, 7),
            "CompSchemaRegistry must unify scalar kind, omitted-default eligibility, and IL Scribe binding");

        var linkedEntry = schema.Fields.FirstOrDefault(f => f.Field.Name == nameof(SchemaParityComp.linkedThing));
        var listEntry = schema.Fields.FirstOrDefault(f => f.Field.Name == nameof(SchemaParityComp.linkedList));
        Check(linkedEntry.Field != null && linkedEntry.IsThingReference && !linkedEntry.IsThingReferenceList,
            "Thing reference field must be classified as IsThingReference");
        Check(listEntry.Field != null && listEntry.IsThingReferenceList && !listEntry.IsThingReference,
            "List<Thing> field must be classified as IsThingReferenceList");

        // ComponentScalarDeltaSync uses CompSchemaRegistry as its single scalar classifier
        var scalarFields = ComponentScalarDeltaSync.GetSchemaScalarFields(typeof(SchemaParityComp));
        Check(scalarFields.Length == 4 &&
              scalarFields.Any(x => x.Field.Name == nameof(SchemaParityComp.chargeCount) && x.Kind == ScalarFieldKind.Int32) &&
              scalarFields.Any(x => x.Field.Name == nameof(SchemaParityComp.progress) && x.Kind == ScalarFieldKind.Single) &&
              scalarFields.Any(x => x.Field.Name == nameof(SchemaParityComp.active) && x.Kind == ScalarFieldKind.Boolean) &&
              scalarFields.Any(x => x.Field.Name == nameof(SchemaParityComp.range) && x.Kind == ScalarFieldKind.IntRange),
            $"ComponentScalarDeltaSync.GetSchemaScalarFields must expose all 4 pure scalar fields (got {scalarFields.Length})");

        // Cached default instance resolution matches initial field values
        object? defaultCharge = CompSchemaRegistry.GetPersistedFieldDefaultValue(
            typeof(SchemaParityComp), typeof(SchemaParityComp).GetField(nameof(SchemaParityComp.chargeCount))!);
        Check(Equals(defaultCharge, 7), $"Expected default chargeCount=7, got {defaultCharge}");
    }

    private static ulong LegacyFnv(string text)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in text) h = unchecked((h ^ c) * 1099511628211UL);
        return h;
    }

    private static void UniversalLayerBatch3Consolidation()
    {
        // 1. Shared dropdown capture lifecycle keeps the historical participant order and tags per option.
        var keys = DropdownOptionCapture.ParticipantKeys;
        Check(keys.Count >= 2 && keys[0] == "GenericITabCompSync" && keys[1] == "UniversalGizmoInteractionObserver",
            "DropdownOptionCapture must register ITab then Gizmo participants first");
        Check(DropdownOptionCapture.Begin(null) == null, "Begin(null) must not produce capture state");
        DropdownOptionCapture.End(null);
        DropdownOptionCapture.End(new object());
        Check(!DropdownOptionCapture.Register("GenericITabCompSync", _ => null, _ => { }),
            "Duplicate participant keys must be rejected");

        var option = Bare<FloatMenuOption>();
        option.action = () => { };
        var other = Bare<FloatMenuOption>();
        other.action = () => { };
        var menu = Bare<FloatMenu>();
        typeof(FloatMenu).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(menu, new List<FloatMenuOption> { option, null! });
        Check(ReferenceEquals(DropdownOptionCapture.Options(menu), DropdownOptionCapture.OptionsRef(menu)),
            "Options accessor must read FloatMenu.options");

        var table = new DropdownOptionTagTable<string>();
        Check(table.Tag(menu, "first") == 1, "Tag must skip null options and count tagged ones");
        Check(table.TryGet(option, out var tag) && tag == "first", "Tagged option must resolve");
        Check(table.Tag(menu, "second") == 1 && table.TryGet(option, out tag) && tag == "second",
            "Re-tagging must replace the previous tag");
        Check(!table.TryGet(other, out _) && !table.TryGet(null, out _), "Untagged or null options must not resolve");

        int begun = 0, ended = 0;
        object? endedState = null;
        string key = "ULC_Batch3_Probe_" + Guid.NewGuid().ToString("N");
        var probeTable = new DropdownOptionTagTable<string>();
        probeTable.Tag(menu, "probe");
        Check(DropdownOptionCapture.Register(key,
            o =>
            {
                if (!probeTable.TryGet(o, out var t)) return null;
                begun++;
                return t;
            },
            s => { ended++; endedState = s; }), "New participant must register");
        var state = DropdownOptionCapture.Begin(option);
        Check(state is DropdownOptionCapture.CaptureState && begun == 1, "Begin must invoke the registered participant");
        DropdownOptionCapture.End(state);
        Check(ended == 1 && Equals(endedState, "probe"), "End must hand each participant its own baseline");
        Check(DropdownOptionCapture.Begin(other) == null && begun == 1, "Untagged options must not capture");

        // 2. Standalone FNV helpers delegate to SyncHash bit-for-bit.
        ulong legacyToken = 14695981039346656037UL;
        foreach (char c in "scope") legacyToken = unchecked((legacyToken ^ c) * 1099511628211UL);
        legacyToken = unchecked(legacyToken * 1099511628211UL);
        foreach (char c in "name") legacyToken = unchecked((legacyToken ^ c) * 1099511628211UL);
        Check(MapDrawResources.Token("scope", "name") == legacyToken, "MapDrawResources.Token must stay bit-compatible");

        var payloadHash = typeof(ClientSyncApplier).GetMethod("ComputeSubstatePayloadHash", All)!;
        Check((ulong)payloadHash.Invoke(null, new object[] { "<substate a=\"1\"/>" })! == LegacyFnv("<substate a=\"1\"/>"),
            "ClientSyncApplier substate payload hash must stay bit-compatible");

        var factionsSig = typeof(HostSyncPublisher).GetMethod("ComputeFactionsListSignature", All)!;
        var f1 = Bare<Faction>(); f1.loadID = 3;
        var f2 = Bare<Faction>(); f2.loadID = -5;
        ulong legacyFactions = 14695981039346656037UL;
        legacyFactions = unchecked((legacyFactions ^ 3U) * 1099511628211UL);
        legacyFactions = unchecked((legacyFactions ^ unchecked((uint)-5)) * 1099511628211UL);
        Check((ulong)factionsSig.Invoke(null, new object?[] { new List<Faction> { f1, null!, f2 } })! == legacyFactions,
            "HostSyncPublisher faction list signature must stay bit-compatible");
        Check((ulong)factionsSig.Invoke(null, new object?[] { null })! == SyncHash.OffsetBasis,
            "Null faction list must hash to OffsetBasis");

        var relationsSig = typeof(HostSyncPublisher).GetMethod("ComputeRelationsDictionarySignature", All)!;
        var emptyRelations = new Dictionary<int, RelationshipRecord>();
        Check((ulong)relationsSig.Invoke(null, new object?[] { emptyRelations })! ==
              unchecked((SyncHash.OffsetBasis ^ 0UL ^ 0UL) * SyncHash.Prime),
            "Empty relation dictionary signature must stay bit-compatible");
    }

    private static void UniversalLayerBatch4Consolidation()
    {
        // 1. SyncHash bit-for-bit parity for migrated HostSyncPublisher signatures
        Check(unchecked((ulong)(-3750763034362895579L)) == SyncHash.OffsetBasis,
            "Signed FNV offset literal must match SyncHash.OffsetBasis exactly");

        // Weather signature parity (null weather + curWeatherAge clamp)
        var wm = Bare<WeatherManager>();
        wm.curWeather = Bare<WeatherDef>(); wm.curWeather.defName = "Clear";
        wm.lastWeather = Bare<WeatherDef>(); wm.lastWeather.defName = "Rain";
        wm.curWeatherAge = 99999; // clamped to 8
        ulong expectedWeather = unchecked((((0xCBF29CE484222325UL ^ SyncHash.ComputeString("Clear")) * 1099511628211UL) ^ SyncHash.ComputeString("Rain")) * 1099511628211UL);
        expectedWeather = unchecked((expectedWeather ^ 8UL) * 1099511628211UL);
        Check(HostSyncPublisher.ComputeWeatherSignature(wm) == expectedWeather,
            "ComputeWeatherSignature must match legacy FNV math bit-for-bit");

        // HiddenItems signature parity
        var hiddenMgr = Bare<HiddenItemsManager>();
        var hiddenField = (FieldInfo?)typeof(HostSyncPublisher).GetField("HiddenItemsDefsField", All)!.GetValue(null);
        Check(hiddenField != null, "HiddenItemsDefsField must resolve");
        var tdHidden = Bare<ThingDef>(); tdHidden.defName = "SecretCrate"; tdHidden.shortHash = 42;
        var tdSeen = Bare<ThingDef>(); tdSeen.defName = "KnownCrate"; tdSeen.shortHash = 43;
        hiddenField!.SetValue(hiddenMgr, new Dictionary<ThingDef, bool> { [tdHidden] = false, [tdSeen] = true });
        ulong itemH = unchecked((ulong)((long)tdHidden.shortHash * 2654435761L) ^ SyncHash.ComputeString("SecretCrate"));
        ulong expectedHidden = unchecked((((((0xCBF29CE484222325UL ^ 1UL) * 1099511628211UL) ^ itemH) * 1099511628211UL) ^ itemH) * 1099511628211UL);
        Check(HostSyncPublisher.ComputeHiddenItemsSignature(hiddenMgr) == expectedHidden,
            "ComputeHiddenItemsSignature must match legacy FNV math bit-for-bit");

        // AnalysisManager signature parity (empty + null)
        Check(HostSyncPublisher.ComputeAnalysisSignature(null) == 0UL, "Null AnalysisManager must return 0");
        var analysisMgr = Bare<AnalysisManager>();
        var detailsField = typeof(AnalysisManager).GetField("analysisDetails", All);
        Check(detailsField != null, "AnalysisManager.analysisDetails must resolve");
        var det = Bare<AnalysisDetails>(); det.id = 5; det.timesDone = 2; det.required = 3;
        detailsField!.SetValue(analysisMgr, new Dictionary<int, AnalysisDetails> { [5] = det });
        ulong detMix = unchecked((ulong)((long)(uint)5 * 1099511628211L) ^ ((ulong)2U << 17) ^ ((ulong)3U << 37));
        ulong expectedAnalysis = unchecked((((((14695981039346656037UL ^ 1UL) * 1099511628211UL) ^ detMix) * 1099511628211UL) ^ detMix) * 1099511628211UL);
        Check(HostSyncPublisher.ComputeAnalysisSignature(analysisMgr) == expectedAnalysis,
            "ComputeAnalysisSignature must match legacy FNV math bit-for-bit");

        // WaterBodies signature parity
        var wbTracker = Bare<WaterBodyTracker>();
        var wbListField = typeof(WaterBodyTracker).GetField("bodies", All);
        Check(wbListField != null, "WaterBodyTracker.bodies must resolve");
        var wb = Bare<WaterBody>(); wb.rootCell = new IntVec3(12, 0, 34);
        var wbPopField = typeof(WaterBody).GetField("population", All);
        Check(wbPopField != null, "WaterBody.population must resolve");
        wbPopField!.SetValue(wb, 5.6f);
        wbListField!.SetValue(wbTracker, new List<WaterBody> { wb });
        ulong expWb = 14695981039346656037UL;
        expWb = unchecked((expWb ^ 12U) * 1099511628211UL);
        expWb = unchecked((expWb ^ 34U) * 1099511628211UL);
        expWb = unchecked((expWb ^ (uint)Mathf.RoundToInt(5.6f * 10f)) * 1099511628211UL);
        expWb ^= 1U;
        Check(HostSyncPublisher.ComputeWaterBodiesSignature(wbTracker) == expWb,
            "ComputeWaterBodiesSignature must match legacy FNV math bit-for-bit");

        // Core visual & container signatures parity
        var box = Bare<ThingWithComps>();
        box.def = Bare<ThingDef>(); box.def.defName = "Crate"; box.def.useHitPoints = true;
        box.HitPoints = 88;
        ulong expectedHp = unchecked((14695981039346656037UL ^ 88U) * 1099511628211UL);
        Check(HostSyncPublisher.ComputeCoreVisualSignature(box) == expectedHp,
            "ComputeCoreVisualSignature must match legacy FNV math bit-for-bit");
        Check(HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(box) == expectedHp,
            "ComputeCoreContainerAndHibernatableSignature must match legacy FNV math bit-for-bit");

        // Colonist entropy signature parity (formerly signed -3750763034362895579L offset)
        var entPawn = Bare<Pawn>();
        var ent = Bare<Pawn_PsychicEntropyTracker>();
        typeof(Pawn_PsychicEntropyTracker).GetField("currentEntropy", All)!.SetValue(ent, 25f);
        typeof(Pawn_PsychicEntropyTracker).GetField("currentPsyfocus", All)!.SetValue(ent, 0.75f);
        typeof(Pawn_PsychicEntropyTracker).GetField("targetPsyfocus", All)!.SetValue(ent, 0.5f);
        ent.limitEntropyAmount = true;
        entPawn.psychicEntropy = ent;
        ulong expEnt = unchecked((ulong)((((((-3750763034362895579L ^ (uint)(int)Math.Round(ent.EntropyValue)) * 1099511628211L) ^ (uint)(int)Math.Round(ent.CurrentPsyfocus * 100f)) * 1099511628211L) ^ (uint)(int)Math.Round(ent.TargetPsyfocus * 100f)) * 1099511628211L) ^ 1UL) * 1099511628211UL;
        Check(HostSyncPublisher.ComputeColonistEntropySignature(entPawn) == expEnt,
            "ComputeColonistEntropySignature must match legacy signed-offset FNV math bit-for-bit");

        // 2. NetStateCatchupDomainPolicy unified metadata covers all 25 MapSubstateKind values
        var allKinds = Enum.GetValues<MapSubstateKind>();
        Check(allKinds.Length == 25 && NetStateCatchupDomainPolicy.Matrix.Count == 25,
            $"Expected 25 MapSubstateKind domains, got enum={allKinds.Length}, matrix={NetStateCatchupDomainPolicy.Matrix.Count}");
        foreach (var kind in allKinds)
        {
            Check(NetStateCatchupDomainPolicy.TryGetPolicy(kind, out var policy),
                $"Missing NetStateCatchupDomainPolicy entry for {kind}");
            Check(NetStateCatchupDomainPolicy.IsWorldScoped(kind) == policy.IsWorldScoped,
                $"IsWorldScoped mismatch for {kind}");
            int expectedOrder = kind switch
            {
                MapSubstateKind.WorldPawns => 0,
                MapSubstateKind.Quests or MapSubstateKind.Ideos => 1,
                _ => 2
            };
            Check(NetStateCatchupDomainPolicy.GetFlushOrder(kind) == expectedOrder,
                $"GetFlushOrder mismatch for {kind}");
            bool expectedHeavy = kind is MapSubstateKind.WorldReferences or MapSubstateKind.Lords or MapSubstateKind.Ideos
                or MapSubstateKind.Quests or MapSubstateKind.WorldPawns;
            Check(NetStateCatchupDomainPolicy.DeduplicatesHeavyPayload(kind) == expectedHeavy,
                $"DeduplicatesHeavyPayload mismatch for {kind}");
        }

        // 3. UniversalTransferableRelay.SubmitMapCargoAction blocks spectators cleanly
        CoopPresenceManager.LocalSpectatorOverrideForTest = true;
        try
        {
            Check(!UniversalTransferableRelay.SubmitMapCargoAction(
                    1, ColonyStateActionKind.EnterPortal, 99, 0, string.Empty, "1:1"),
                "SubmitMapCargoAction must reject spectators without sending");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;
        }

        // 4. UniversalTransferableRelay.BuildMergedTransferables has no 32-entry cap and clamps/dedups safely
        var cargoThings = new Dictionary<int, Thing>();
        var sb = new System.Text.StringBuilder();
        var destroyed = Bare<Thing>(); destroyed.thingIDNumber = 999; destroyed.stackCount = 5;
        typeof(Thing).GetField("mapIndexOrState", All)?.SetValue(destroyed, (sbyte)-2); // Destroyed state
        for (int i = 1; i <= 40; i++)
        {
            var t = Bare<Thing>();
            t.thingIDNumber = i;
            t.stackCount = 10;
            var td = Bare<ThingDef>();
            td.defName = "CargoItem_" + i;
            td.category = ThingCategory.Item;
            td.stackLimit = 75;
            td.thingClass = typeof(Thing);
            t.def = td;
            cargoThings[i] = t;
            if (sb.Length > 0) sb.Append(';');
            sb.Append(i).Append(':').Append(i == 1 ? 99 : 3); // item 1 tests clamping 99 -> 10
        }
        // Duplicate ID, zero count, missing ID, and destroyed ID must be skipped cleanly
        sb.Append(";1:2;2:0;888:4;999:1");
        cargoThings[999] = destroyed;
        var merged = UniversalTransferableRelay.BuildMergedTransferables(
            sb.ToString(),
            id => cargoThings.TryGetValue(id, out var found) ? found : null);
        Check(merged.Count == 40, $"BuildMergedTransferables must preserve all 40 distinct stacks (got {merged.Count})");
        var firstEntry = merged.FirstOrDefault(e => e.AnyThing?.thingIDNumber == 1);
        Check(firstEntry != null && firstEntry.CountToTransfer == 10,
            $"Entry 1 must clamp to stackCount=10 (got {firstEntry?.CountToTransfer})");
        Check(merged.All(e => e.AnyThing?.thingIDNumber is >= 1 and <= 40),
            "Missing/destroyed/zero-count entries must not leak into merged transferables");
    }
}
