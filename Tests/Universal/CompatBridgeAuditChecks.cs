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
}
