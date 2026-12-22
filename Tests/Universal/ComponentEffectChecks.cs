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
}
