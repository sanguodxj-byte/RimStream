using System.Reflection;
using System.Reflection.Emit;
using RimCoop.Core;
using RimCoop.Sync;
using UnityEngine;
using Verse;

internal static class ComponentEffectChecks
{
    private static readonly Lazy<(Type SharedName, Type Budget)> DynamicTypes = new(CreateDynamicTypes);

    internal static void Run(Action<string, Action> run)
    {
        run("T501_EffectClassification_DisplayMixedHelperInheritanceClosureCollection", ClassifiesMethods);
        run("T501_UnknownEvidence_CyclesExternalVirtualMalformedAndSameName", ReportsUnknownAndIsolatesAssemblies);
        run("T501_BudgetCache_GenericContext_And_FieldEquivalence", BoundsCacheAndPreservesFields);
        run("T501_Policy_BindingOnlyDangerousInputAndVisualProvider", ChecksPolicyAndEntryCache);
        run("T501_CapabilityReport_UsesTheSamePolicyDecision", ChecksCapabilityReportUsesPolicy);
        run("R404_ReadOnlyCapabilityScan_PassiveProvider_And_PhaseScopedFallback", ChecksR404ReadOnlyAndPhaseOwnership);
        run("R405_OrderIndependentHelpers_DiamondCycles_And_StaticValueWrites", ChecksR405OrderIndependenceAndStaticWrites);
    }

    private static void ClassifiesMethods()
    {
        MirrorUpdatePolicy.ResetForTests();
        var draw = Analyze(typeof(DrawFixture), ComponentEntryKind.OnGui);
        Check(draw.Has(ComponentEffectFlags.Display) && !draw.Has(ComponentEffectFlags.WorldMutation),
            "pure display wrongly mutated: " + Describe(draw));
        Check(MirrorUpdatePolicy.Classify(draw) == ComponentEffectKind.DisplayOnly, "pure display policy");

        var mixed = Analyze(typeof(MixedFixture), ComponentEntryKind.OnGui);
        Check(mixed.Has(ComponentEffectFlags.Display) && mixed.Has(ComponentEffectFlags.InputRead) &&
            mixed.Has(ComponentEffectFlags.WorldMutation), "mixed callback must keep all effects: " + Describe(mixed));
        var helper = Analyze(typeof(HelperFixture));
        Check(helper.MethodsVisited >= 2 && helper.Has(ComponentEffectFlags.WorldMutation), "same assembly helper must be traced");
        var inherited = Analyze(typeof(DerivedFixture));
        Check(inherited.Has(ComponentEffectFlags.WorldMutation), "base/override chain must be traced: " + Describe(inherited));
        var collection = Analyze(typeof(ContainerFixture));
        Check(collection.Has(ComponentEffectFlags.CollectionMutation), "Remove/TryAdd/Clear evidence");
       Check(!collection.Has(ComponentEffectFlags.WorldMutation), "collection mutation alone must not imply confirmed world mutation");
        var closure = Analyze(typeof(ClosureFixture));
        Check(closure.Has(ComponentEffectFlags.WorldMutation), "ldftn closure target must be resolved");
    }

    private static void ReportsUnknownAndIsolatesAssemblies()
    {
        var recursive = Analyze(typeof(RecursiveFixture));
        Check(recursive.Has(ComponentEffectFlags.Unresolved) && recursive.Evidence.Any(e => e.Detail.Contains("recursive", StringComparison.Ordinal)),
            "recursion must be marked unknown: " + Describe(recursive));
        var external = Analyze(typeof(VirtualExternalFixture));
        Check(external.Has(ComponentEffectFlags.Unresolved) && external.Certainty == ComponentEffectCertainty.Incomplete,
            "unresolved external virtual call cannot be silently ignored");
        var unknown = Analyze(typeof(UnreadableDynamicFixture));
        Check(unknown.Has(ComponentEffectFlags.Unresolved), "dynamic delegate invocation must be recorded");
        var malformed = ComponentEffectAnalysis.DecodeForTests(new[] { (byte)OpCodes.Call.Value });
        Check(!malformed.IsValid, "truncated IL token must not parse as valid");
        var local = Analyze(typeof(SharedName));
        Check(local.Evidence.Any(e => e.Detail.Contains("localMarker", StringComparison.Ordinal)), "nested type key is independently analysed");
        var foreign = Analyze(DynamicTypes.Value.SharedName);
        Check(foreign.Evidence.Any(e => e.Detail.Contains("foreignMarker", StringComparison.Ordinal)), "MVID/cache identity must isolate same-name types");
        Check(!local.Has(ComponentEffectFlags.Unresolved) && !foreign.Has(ComponentEffectFlags.Unresolved), "fixture static write must be readable");
    }

    private static void BoundsCacheAndPreservesFields()
    {
        MirrorUpdatePolicy.ResetForTests();
        var budget = Analyze(DynamicTypes.Value.Budget);
        Check(budget.MethodsVisited <= 150 && budget.Evidence.Any(e => e.Detail.Contains("budget", StringComparison.Ordinal)),
            "entry point budget path=" + Describe(budget));
        var depth = Analyze(typeof(DeepFixture));
        Check(depth.Evidence.Any(e => e.Detail.Contains("depth", StringComparison.Ordinal)), "depth ceiling must be explicit");
        var generic = ComponentEffectAnalysis.AnalyzeMethod(typeof(GenericFixture<int>).GetMethod("Update", BindingFlags.Public | BindingFlags.Instance)!);
        var genericString = ComponentEffectAnalysis.AnalyzeMethod(typeof(GenericFixture<string>).GetMethod("Update", BindingFlags.Public | BindingFlags.Instance)!);
        Check(generic.MethodsVisited >= 1 && genericString.MethodsVisited >= 1, "constructed generic type arguments must be supported");
        Check(ComponentEffectAnalysis.DecodedMethods >= 2, "both generic contexts must decode actual IL");

        var persisted = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(T501ProbeComp));
        for (int i = 0; i < 4; i++)
        {
            var same = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(T501ProbeComp));
            Check(ReferenceEquals(same, persisted), "digest field reflection stays cached");
        };
        var names = persisted.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();
        Check(names.SequenceEqual(new[] { "Persisted" }),
            "reconciliation field extraction returned no/incorrect field: " + Describe(ComponentEffectAnalysis.AnalyzeMethod(typeof(T501ProbeComp).GetMethod("PostExposeData")!)));
        Check(SectorIntegrityReconciler.GetPersistedDigestFields(typeof(CompLifespan)).Length == 0,
            "CompLifespan passive-age exclusion must survive the refactor");
    }

    private static void ChecksPolicyAndEntryCache()
    {
        MirrorUpdatePolicy.ResetForTests();
        for (int i = 0; i < 1000; i++)
            Check(!MirrorUpdatePolicy.TryGetDecision(typeof(NeverScannedFixture), ComponentEntryKind.Update, out _),
                "hot path must be cache-only before binding");
        Check(ComponentEffectAnalysis.DecodedMethods == 0, "per-frame lookup may never read IL");
        var empty = Analyze(typeof(NeverScannedFixture));
        Check(empty.MethodsVisited == 0 && empty.Certainty == ComponentEffectCertainty.Incomplete,
            "missing callback must not be misclassified as purely safe");

        var bound = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(PureWidgetFixture), ComponentEntryKind.Update);
        Check(bound.Execution == MirrorUpdateExecution.ExistingProtection && bound.Kind == ComponentEffectKind.DisplayOnly,
            "pure display keeps its original rendering");
        long scans = ComponentEffectAnalysis.AnalysisCalls;
        for (int i = 0; i < 1000; i++)
            Check(MirrorUpdatePolicy.TryGetDecision(typeof(PureWidgetFixture), ComponentEntryKind.Update, out _), "cache must be available after binding");
        Check(ComponentEffectAnalysis.AnalysisCalls == scans, "1000 frames must not add any type analysis");

        var mixed = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(MixedFixture), ComponentEntryKind.OnGui);
        Check(mixed.Execution == MirrorUpdateExecution.ExistingProtection,
            "unseparable mixed callback=" + mixed.Execution + ":" + Describe(mixed.Analysis));
        var withProvider = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(MixedFixture), ComponentEntryKind.OnGui, hasSafeVisualProvider: true);
        Check(withProvider.Execution == MirrorUpdateExecution.RegisteredVisualProvider && withProvider.IsReadOnly,
            "safe provider renders while authoritative input is separated");
        var dangerous = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(InputMutator), ComponentEntryKind.Update);
        Check(dangerous.Execution == MirrorUpdateExecution.ReadOnly && dangerous.IsReadOnly,
            "confirmed input plus world mutation=" + dangerous.Execution + ":" + Describe(dangerous.Analysis));
        Check(ComponentEffectAnalysis.CachedMethodCount <= 2048, "analysis cache must remain bounded");
    }

    private static void ChecksCapabilityReportUsesPolicy()
    {
        MirrorUpdatePolicy.ResetForTests();
        var scanner = new ModCapabilityScanner();
        var findings = new HashSet<CapabilityFinding>();
        typeof(ModCapabilityScanner).GetMethod("InspectType", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scanner, new object[] { typeof(InputMutator), findings });
        var expected = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(InputMutator), ComponentEntryKind.Update).ReportKey +
            "." + ComponentEffectKind.InputAndWorldMutation + "." + MirrorUpdateExecution.ReadOnly;
        Check(findings.Any(f => f.Feature == expected),
            "capability report must reuse policy kind and execution: " + string.Join(",", findings.Select(f => f.Feature)));
    }

    private static ComponentEffectReport Analyze(Type type, ComponentEntryKind entry = ComponentEntryKind.Update) => ComponentEffectAnalysis.Analyze(type, entry);

    private static string Describe(ComponentEffectReport report) => $"{report.Flags}: {string.Join(" | ", report.Evidence.Select(e => e.Detail))}";
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static (Type, Type) CreateDynamicTypes()
    {
        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ComponentEffectFixture.same-name"), AssemblyBuilderAccess.Run);
        var module = asm.DefineDynamicModule(asm.GetName().Name!);
        var shared = module.DefineType("SharedName", TypeAttributes.Public | TypeAttributes.Class);
        var marker = shared.DefineField("foreignMarker", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        var update = shared.DefineMethod("Update", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = update.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stsfld, marker);
        il.Emit(OpCodes.Ret);

        var budget = module.DefineType("BudgetFixture", TypeAttributes.Public | TypeAttributes.Class);
        Type[] parameters = Type.EmptyTypes;
        var root = budget.DefineMethod("Update", MethodAttributes.Public | MethodAttributes.Static, typeof(void), parameters);
        var rootIl = root.GetILGenerator();
        for (int group = 0; group < 10; group++)
        {
            var middle = budget.DefineMethod("Branch_" + group, MethodAttributes.Public | MethodAttributes.Static, typeof(void), parameters);
            var branchIl = middle.GetILGenerator();
            for (int leaf = 0; leaf < 20; leaf++)
            {
                var end = budget.DefineMethod($"Leaf_{group}_{leaf}", MethodAttributes.Private | MethodAttributes.Static, typeof(void), parameters);
                var leafIl = end.GetILGenerator();
                leafIl.Emit(OpCodes.Ret);
                branchIl.Emit(OpCodes.Call, end);
            }
            branchIl.Emit(OpCodes.Ret);
            rootIl.Emit(OpCodes.Call, middle);
        }
        rootIl.Emit(OpCodes.Ret);
        return (shared.CreateType(), budget.CreateType());
    }

    private sealed class T501ProbeComp : ThingComp
    {
        public int Persisted;
        public int LocalScratch = 0;
        public Thing? RuntimeTarget = null;
        public override void PostExposeData() => Scribe_Values.Look(ref Persisted, "persisted");
    }

    private sealed class DrawFixture { public void OnGUI() => Widgets.DrawBox(new Rect()); }
    private sealed class PureWidgetFixture { public void Update() => Widgets.Label(new Rect(), "read-only display"); }
    private sealed class MixedFixture {
        private ThingWithComps? parent = null;
        public void OnGUI() { Widgets.Label(new Rect(), "preview"); if (Widgets.ButtonText(new Rect(), "mutate")) parent?.Destroy(); }
    }
    private class HelperFixture {
        private ThingWithComps? parent = null;
        public virtual void Update() => Origin();
        private void Origin() => parent?.Destroy();
    }
    private sealed class DerivedFixture : HelperFixture { public override void Update() { base.Update(); } }
    private sealed class ContainerFixture {
        private List<ThingWithComps> contents = new();
        private Dictionary<int, int> members = new();
        private Queue<int> pending = new();
        public void Update() { contents.Clear(); pending.Clear(); contents.Remove(contents.FirstOrDefault()!); _ = members.TryAdd(1, 1); }
    }
    private sealed class ClosureFixture {
        public void Update() { var action = new Action(AcceptUnit); action(); }
        private void AcceptUnit() { }
    }
    private sealed class RecursiveFixture { public void Update() => Update(); }
    private abstract class AbstractFixture { public abstract void PerformExternal(); }
    private sealed class VirtualExternalFixture : AbstractFixture { public void Update() => PerformExternal(); public override void PerformExternal() { } }
    private sealed class UnreadableDynamicFixture { private readonly Func<int, int>? dynamicCall = null; public void Update() => _ = dynamicCall?.Invoke(42); }
    private sealed class NeverScannedFixture { }
    private sealed class SharedName { public static int localMarker; public void Update() { localMarker++; } }
    private sealed class GenericFixture<T> { private static int value; public void Update() { value = typeof(T).FullName?.Length ?? 0; } }
    private readonly struct InputMutatorTarget { public void AcceptUnit() { } }
    private sealed class DeepFixture { public void Update() { First(); } private void First() { Second(); } private void Second() { Third(); } private void Third() { Fourth(); } private void Fourth() {} }
    private sealed class InputMutator : MapComponent {
        private InputMutator(Map map) : base(map) { }
        private InputMutatorTarget target = new();
        public override void MapComponentUpdate() { if (Input.GetKeyDown(KeyCode.Mouse0)) target.AcceptUnit(); }
    }

    private static void ChecksR404ReadOnlyAndPhaseOwnership()
    {
        MirrorUpdatePolicy.ResetForTests();
        ComponentEffectAnalysis.ResetForTests();
        MapVisualRegistry.ClearFaults();
        const ushort passiveCh = 41901;
        const ushort updateOnlyCh = 41902;
        var prevGame = Current.Game;
        var mirrorField = typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("_activeMirrorGame", BindingFlags.Static | BindingFlags.NonPublic);
        var prevMirror = mirrorField?.GetValue(null);
        try
        {
            // 1. Baseline with no provider: mixed stays ExistingProtection.
            var baseline = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(R404PassiveMapComp), ComponentEntryKind.Update);
            Check(baseline.Execution == MirrorUpdateExecution.ExistingProtection && !baseline.IsReadOnly,
                "baseline without provider must remain ExistingProtection");

            // 2. Passive/additive provider (OwnsDraws = false) must NOT claim Update or OnGUI replacement ownership.
            MapVisualRegistry.Register(new R404TestAdapter(passiveCh, typeof(R404PassiveMapComp), ownsDraws: false, ownsUpdate: false, ownsOnGui: false));
            Check(!MapVisualRegistry.Owns(typeof(R404PassiveMapComp), ComponentEntryKind.Update) &&
                  !MapVisualRegistry.Owns(typeof(R404PassiveMapComp), ComponentEntryKind.OnGui),
                "passive provider must not claim Update or OnGUI ownership");

            // 3. Repeated diagnostic scans (open/filter/close) must be strictly read-only and never overwrite live policy.
            var scanner = new ModCapabilityScanner();
            var inspect = typeof(ModCapabilityScanner).GetMethod("InspectType", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int i = 0; i < 4; i++)
            {
                var findings = new HashSet<CapabilityFinding>();
                inspect.Invoke(scanner, new object[] { typeof(R404PassiveMapComp), findings });
            }
            Check(MirrorUpdatePolicy.TryGetDecision(typeof(R404PassiveMapComp), ComponentEntryKind.Update, out var afterScan) &&
                  afterScan.Execution == MirrorUpdateExecution.ExistingProtection && !afterScan.IsReadOnly,
                "diagnostic scan must not mutate live MirrorUpdatePolicy decision");

            // 4. Phase-specific replacement & inheritance: Update-only provider owns Update on base+derived, leaving OnGUI native.
            MapVisualRegistry.Register(new R404TestAdapter(updateOnlyCh, typeof(R404BasePhaseComp), ownsDraws: false, ownsUpdate: true, ownsOnGui: false));
            Check(MapVisualRegistry.Owns(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "derived component must inherit Update replacement ownership");
            Check(!MapVisualRegistry.Owns(typeof(R404DerivedPhaseComp), ComponentEntryKind.OnGui),
                "OnGUI must remain unowned when provider only declares Update replacement");

            var boundUpdate = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update, hasSafeVisualProvider: true);
            var boundOnGui = MirrorUpdatePolicy.AnalyzeAtBindingOrScan(typeof(R404DerivedPhaseComp), ComponentEntryKind.OnGui, hasSafeVisualProvider: false);
            Check(boundUpdate.Execution == MirrorUpdateExecution.RegisteredVisualProvider && boundUpdate.IsReadOnly,
                "Update with owning provider must bind RegisteredVisualProvider");
            Check(boundOnGui.Execution == MirrorUpdateExecution.ExistingProtection && !boundOnGui.IsReadOnly,
                "OnGUI without owning provider must preserve native execution");

            // 5. Provider fault & unregister fallback under active mirror game: ShouldExecute must recover native execution.
            var dummyGame = (Game)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Game));
            Current.Game = dummyGame;
            mirrorField?.SetValue(null, new System.WeakReference<Game>(dummyGame));
            Check(!MirrorUpdatePolicy.ShouldExecute(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "healthy RegisteredVisualProvider must suppress duplicate native Update");
            Check(MirrorUpdatePolicy.ShouldExecute(typeof(R404DerivedPhaseComp), ComponentEntryKind.OnGui),
                "unowned OnGUI must still execute on mirror client");

            MapVisualRegistry.SetFaulted(updateOnlyCh, true);
            Check(!MapVisualRegistry.Owns(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "faulted provider must release ownership");
            Check(MirrorUpdatePolicy.ShouldExecute(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "faulted RegisteredVisualProvider must fall back to native execution instead of blackholing display");

            MapVisualRegistry.SetFaulted(updateOnlyCh, false);
            Check(!MirrorUpdatePolicy.ShouldExecute(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "recovered provider must resume ownership");

            MapVisualRegistry.Unregister(updateOnlyCh);
            Check(MirrorUpdatePolicy.ShouldExecute(typeof(R404DerivedPhaseComp), ComponentEntryKind.Update),
                "unregistered provider must fall back to native execution");
        }
        finally
        {
            mirrorField?.SetValue(null, prevMirror);
            Current.Game = prevGame;
            MapVisualRegistry.Unregister(passiveCh);
            MapVisualRegistry.Unregister(updateOnlyCh);
            MapVisualRegistry.ClearFaults();
            MirrorUpdatePolicy.ResetForTests();
        }
    }

    private static void ChecksR405OrderIndependenceAndStaticWrites()
    {
        // 1. Forward order: shared helper analyzed cold first, then diamond caller with two write paths.
        ComponentEffectAnalysis.ResetForTests();
        MirrorUpdatePolicy.ResetForTests();
        var helperMethod = typeof(R405DiamondFixture).GetMethod("SharedHelper", BindingFlags.Static | BindingFlags.NonPublic)!;
        var helperCold = ComponentEffectAnalysis.AnalyzeMethod(helperMethod);
        var callerWarm = Analyze(typeof(R405DiamondFixture));
        Check(helperCold.Has(ComponentEffectFlags.WorldMutation), "cold helper must report WorldMutation: " + Describe(helperCold));
        Check(callerWarm.Has(ComponentEffectFlags.WorldMutation), "diamond caller after helper must report WorldMutation: " + Describe(callerWarm));

        // 2. Reverse order (probe.log L390 repro): diamond caller analyzed cold FIRST, then shared helper analyzed warm.
        ComponentEffectAnalysis.ResetForTests();
        MirrorUpdatePolicy.ResetForTests();
        var callerCold = Analyze(typeof(R405DiamondFixture));
        var helperAfterCaller = ComponentEffectAnalysis.AnalyzeMethod(helperMethod);
        Check(callerCold.Has(ComponentEffectFlags.WorldMutation), "cold diamond caller must report WorldMutation: " + Describe(callerCold));
        Check(helperAfterCaller.Has(ComponentEffectFlags.WorldMutation),
            "shared helper analyzed AFTER diamond caller must still report WorldMutation (never None): " + Describe(helperAfterCaller));

        // 3. Depth truncation at a deep caller must NEVER poison direct/shallow analysis of the leaf helper.
        ComponentEffectAnalysis.ResetForTests();
        var deepRoot = Analyze(typeof(R405DeepLeafCallerFixture));
        Check(deepRoot.Has(ComponentEffectFlags.Unresolved), "deep root exceeding max depth must report incomplete/unresolved");
        var leafDirect = ComponentEffectAnalysis.AnalyzeMethod(
            typeof(R405DeepLeafCallerFixture).GetMethod("LeafMutate", BindingFlags.Static | BindingFlags.NonPublic)!);
        Check(leafDirect.Has(ComponentEffectFlags.WorldMutation) && !leafDirect.Has(ComponentEffectFlags.Unresolved),
            "depth truncation on deep caller must not poison leaf method summary: " + Describe(leafDirect));

        // 4. Value-type static writes (int, bool, enum, struct, ldsflda) must NOT be classified as pure Display (probe.log L389 repro).
        var staticInt = Analyze(typeof(R405StaticIntFixture));
        Check(staticInt.Has(ComponentEffectFlags.InputRead) && staticInt.Has(ComponentEffectFlags.WorldMutation) &&
              !staticInt.Has(ComponentEffectFlags.Display), "static int write after input: " + Describe(staticInt));

        var staticBool = Analyze(typeof(R405StaticBoolFixture));
        Check(staticBool.Has(ComponentEffectFlags.WorldMutation) && !staticBool.Has(ComponentEffectFlags.Display),
            "static bool write: " + Describe(staticBool));

        var staticEnum = Analyze(typeof(R405StaticEnumFixture));
        Check(staticEnum.Has(ComponentEffectFlags.WorldMutation) && !staticEnum.Has(ComponentEffectFlags.Display),
            "static enum write: " + Describe(staticEnum));

        var staticStructAddr = Analyze(typeof(R405StaticStructAddressFixture));
        Check(staticStructAddr.Has(ComponentEffectFlags.WorldMutation) && !staticStructAddr.Has(ComponentEffectFlags.Display),
            "static struct ldsflda mutation: " + Describe(staticStructAddr));

        // 5. Known presentation static cache (Texture2D) and local Prefs remain Display, not WorldMutation.
        var renderCache = Analyze(typeof(R405RenderCacheFixture), ComponentEntryKind.OnGui);
        Check(renderCache.Has(ComponentEffectFlags.Display) && !renderCache.Has(ComponentEffectFlags.WorldMutation),
            "Texture2D render cache static write must stay Display: " + Describe(renderCache));
    }

    private sealed class R404TestAdapter : MapVisualAdapter
    {
        private readonly bool _ownsDraws;
        private readonly bool _ownsUpdate;
        private readonly bool _ownsOnGui;

        public R404TestAdapter(ushort channel, Type type, bool ownsDraws, bool ownsUpdate, bool ownsOnGui)
            : base(channel, 1, type, null)
        {
            _ownsDraws = ownsDraws;
            _ownsUpdate = ownsUpdate;
            _ownsOnGui = ownsOnGui;
        }

        internal override bool OwnsDraws => _ownsDraws;
        internal override bool OwnsUpdate => _ownsUpdate;
        internal override bool OwnsOnGui => _ownsOnGui;
        protected override System.Collections.IList CaptureItems(MapComponent component) => Array.Empty<object>();
        protected override bool Write(BinaryWriter writer, object item) => false;
        internal override MapVisualPlayback Create(Map map, MapComponent component) => new NoopPlayback();

        private sealed class NoopPlayback : MapVisualPlayback
        {
            internal override bool Apply(MapVisualFrame frame) => true;
            internal override void Clear() { }
        }
    }

    private class R404PassiveMapComp : MapComponent
    {
        private ThingWithComps? _dummy = null;
        public R404PassiveMapComp(Map map) : base(map) { }
        public override void MapComponentUpdate() { Widgets.Label(new Rect(), "hud"); _dummy?.Destroy(); }
    }

    private class R404BasePhaseComp : MapComponent
    {
        public R404BasePhaseComp(Map map) : base(map) { }
        public override void MapComponentUpdate() => Widgets.Label(new Rect(), "update-draw");
        public override void MapComponentOnGUI() => Widgets.Label(new Rect(), "ongui-draw");
    }

    private sealed class R404DerivedPhaseComp : R404BasePhaseComp
    {
        public R404DerivedPhaseComp(Map map) : base(map) { }
    }

    private sealed class R405DiamondFixture
    {
        private static int _counter;
        public void Update()
        {
            BranchA();
            BranchB();
        }
        private static void BranchA() => SharedHelper();
        private static void BranchB() => SharedHelper();
        private static void SharedHelper() => _counter++;
    }

    private sealed class R405DeepLeafCallerFixture
    {
        private static int _leafState;
        public static int ReadState => _leafState;
        public void Update() => Step1();
        private static void Step1() => Step2();
        private static void Step2() => Step3();
        private static void Step3() => Step4();
        private static void Step4() => LeafMutate();
        private static void LeafMutate() => _leafState = 99;
    }

    private enum R405Mode { Idle = 0, Active = 1 }
    private struct R405CounterStruct { public int Value; }

    private sealed class R405StaticIntFixture
    {
        private static int _ticks;
        public void Update() { if (Input.GetKey(KeyCode.Space)) _ticks++; }
    }

    private sealed class R405StaticBoolFixture
    {
        private static bool _flag;
        public void Update() => _flag = !_flag;
    }

    private sealed class R405StaticEnumFixture
    {
        private static R405Mode _mode;
        public static int ReadMode => (int)_mode;
        public void Update() => _mode = R405Mode.Active;
    }

    private sealed class R405StaticStructAddressFixture
    {
        private static R405CounterStruct _state;
        public static int ReadValue => _state.Value;
        public void Update() => _state.Value = 7;
    }

    private sealed class R405RenderCacheFixture
    {
        private static Texture2D? _cachedIcon;
        public void OnGUI() { _cachedIcon = null; if (_cachedIcon == null) Widgets.DrawBox(new Rect()); }
    }
}
