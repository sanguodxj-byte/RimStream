using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Sync;
using Verse;
using RimWorld;

namespace RimCoop.UniversalTests;

internal sealed class ProbeSimpleDef : Def { public int Price; public string Behaviour = string.Empty; }
internal sealed class ProbeDependentDef : Def { public int Price; public Def? Required; }
internal sealed class ForeignDef : Def { public int Price; }
internal sealed class ProbeVisualDef : Def
{
    public UnityEngine.Color Tint;
    public string? Optional;
    public List<int> Empty = [];
    public List<int>? Missing = null;
}
internal sealed class ProbeListRoots
{
    public List<Def?> Items = [];
    public Def?[] Array = [];
}
internal sealed class ProbeComponentA : GameComponent
{
    public Pawn Owner = null!;
    public Def? Definition;
    public List<Def?> Slots = [];
    public ProbeComponentA(Game game) { }
    public override void ExposeData() { }
}
internal sealed class ProbeComponentB : GameComponent
{
    public Pawn Owner = null!;
    public ProbeSimpleDef? Definition;
    public ProbeComponentB(Game game) { }
    public override void ExposeData() { }
}
internal sealed class ProbeWorldComponent : RimWorld.Planet.WorldComponent
{
    public Pawn Owner = null!;
    public ProbeSimpleDef? Definition;
    public ProbeWorldComponent(RimWorld.Planet.World world) : base(world) { }
    public override void ExposeData() { }
}
internal sealed class ProbeRoots
{
    public Def? Required;
    public readonly Def? Immutable;
    public ProbeRoots(Def? required = null) { Required = required; }
    public ProbeRoots(Def? required, Def? immutable) { Required = required; Immutable = immutable; }
}

/// <summary>Real coordinator/DefDatabase probes. A provider declaration never grants a missing Def constructor.</summary>
internal static class DynamicDefinitionProviderChecks
{
    internal const int TestCount = 11;
    private const string OwnerA = "scalar-provider/v1", OwnerB = "reflection-provider/v1";
    private static readonly Dictionary<string, Def?> Slots = new(StringComparer.Ordinal);
    private static readonly List<object> Roots = new();

    public static void Run(Action<string, Action> namedTest)
    {
        ArgumentNullException.ThrowIfNull(namedTest);
        namedTest("DynamicDefinitions.TwoProvidersAndCoalescedWindow", TwoProviders);
        namedTest("DynamicDefinitions.EqualPriceContentReplacementAndRollback", ReplacementAndRollback);
        namedTest("DynamicDefinitions.CyclesDuplicatesForeignContentAndUnknownConstructor", Rejections);
        namedTest("DynamicDefinitions.BoundedWaitingAndLocalReadOnly", BoundedWaiting);
        namedTest("DynamicDefinitions.RetirementRecreationReconnectAndStandalone", RetireAndReconnect);
        namedTest("DynamicDefinitions.TimeAssignmentAndSkillStrongTypeLifecycle", StrongTypeLifecycle);
        namedTest("DynamicDefinitions.ColorNullAndEmptyCollectionRoundTrip", VisualAndEmptyCollections);
        namedTest("DynamicDefinitions.ListArrayMigrationAndNestedPreflight", CollectionMigrationAndPreflight);
        namedTest("DynamicDefinitions.ExactDuplicateAndCoalescedBudget", DuplicatesAndBudget);
        namedTest("DynamicDefinitions.ExplicitDetachInRetirementTransaction", ExplicitDetachRetirement);
        namedTest("DynamicDefinitions.TwoComponentAdaptersAndNestedRebase", ComponentAdaptersAndNestedRebase);
    }

    private static void Fresh()
    {
        DynamicDefinitionProvider.ResetForTest();
        DynamicDefinitionProvider.RegisterProvider(typeof(ProbeSimpleDef), () => new ProbeSimpleDef());
        DynamicDefinitionProvider.RegisterProvider(typeof(ProbeDependentDef), () => new ProbeDependentDef());
        DynamicDefinitionProvider.RegisterProvider(typeof(TimeAssignmentDef), () => new TimeAssignmentDef());
        DynamicDefinitionProvider.RegisterProvider(typeof(SkillDef), () => new SkillDef());
        DynamicDefinitionProvider.ReferenceApplierForTest = reference =>
        {
            if (reference.ExpectedKeys.Any(key => DynamicDefinitionProvider.ResolveRootDef(key) == null)) return false;
            for (int i = 0; i < reference.ExpectedSlots.Length; i++)
                Slots[reference.ExpectedSlots[i]] = DynamicDefinitionProvider.ResolveRootDef(reference.ExpectedKeys[i]);
            return true;
        };
        DynamicDefinitionProvider.ReferenceTransactionForTest = reference =>
        {
            var previous = reference.ExpectedSlots.ToDictionary(path => path, path => Slots.TryGetValue(path, out var value) ? (true, value) : (false, null));
            void Undo()
            {
                foreach (var pair in previous) if (pair.Value.Item1) Slots[pair.Key] = pair.Value.Item2; else Slots.Remove(pair.Key);
            }
            if (reference.ExpectedKeys.Any(key => DynamicDefinitionProvider.ResolveRootDef(key) == null)) return (false, Undo);
            for (int i = 0; i < reference.ExpectedSlots.Length; i++)
                Slots[reference.ExpectedSlots[i]] = DynamicDefinitionProvider.ResolveRootDef(reference.ExpectedKeys[i]);
            return (true, Undo);
        };
        DynamicDefinitionLifecycle.ComponentRoots = () => Roots;
        DynamicDefinitionLifecycle.MigratePawnReferences = (_, _) => { };
        DynamicDefinitionLifecycle.PawnResolver = () => null;
        Slots.Clear(); Roots.Clear();
    }

    private static string Key(Def def) => DynamicDefinitionProvider.StableKey(def.GetType().FullName!, def.defName);
    private static ProbeSimpleDef Simple(string name = "shared", int price = 7, string behaviour = "first") => new() { defName = name, label = name, Price = price, Behaviour = behaviour };
    private static ProbeDependentDef Linked(string name, Def? dependency) => new() { defName = name, label = name, Price = 12, Required = dependency };
    private static ProbeDependentDef Unlinked(string name) => new() { defName = name, label = name, Price = 12 };
    private static DynamicDefinitionSpec Spec(Def def, string owner, DynamicDefinitionSource source = DynamicDefinitionSource.SessionRuntime)
    {
        Require(DynamicDefinitionProvider.TryDescribe(Key(def), def, owner, source, out var spec), "Registered provider refused declaration " + def.defName);
        return spec;
    }
    private static DynamicDefinitionReference Ref(string owner, params string[] keys) => new(owner, keys, DynamicReferenceKind.Component, 1, 2, "ProbeRoot", string.Empty, keys, keys);
    private static bool Send(DynamicDefinitionChange change, bool assert = true)
    {
        byte[] packet = DynamicDefinitionProvider.Encode(change);
        if (!DynamicDefinitionProvider.Decode(packet, out var decoded))
        {
            Require(!assert, "Change did not survive the real bounded wire codec: " + System.Text.Encoding.UTF8.GetString(packet));
            return false;
        }
        bool applied = DynamicDefinitionProvider.ApplyChange(decoded, 100, offline: true);
        if (assert) Require(applied, "Complete valid change was not applied: " + DynamicDefinitionProvider.PendingDiagnostic(change.OwnerKey));
        return applied;
    }
    private static DynamicDefinitionChange Change(string owner, long version, DynamicDefinitionSpec[] definitions, DynamicDefinitionReference[]? references = null, string[]? retire = null) =>
        new(7, version, owner, owner, definitions, references ?? [], retire ?? []);
    private static (ProbeSimpleDef A, ProbeDependentDef B) CreatePair()
    {
        var a = Simple(); var b = Linked("dependent", a);
        Send(Change(OwnerA, 1, [Spec(a, OwnerA), Spec(b, OwnerB)], [Ref(OwnerA, Key(a)), Ref(OwnerA, Key(b))]));
        var appliedA = (ProbeSimpleDef)DynamicDefinitionProvider.ResolveRootDef(Key(a))!;
        var appliedB = (ProbeDependentDef)DynamicDefinitionProvider.ResolveRootDef(Key(b))!;
        Require(DynamicDefinitionLifecycle.ActiveCount == 2);
        Require(ReferenceEquals(appliedB.Required, appliedA), "Canonical dependent definition does not reference the canonical dependency.");
        Roots.Add(new ProbeRoots(appliedA));
        return (appliedA, appliedB);
    }

    private static void TwoProviders()
    {
        Fresh(); var a = Simple("late"); var b = Linked("derived", a);
        Send(Change(OwnerA, 1, [], [Ref(OwnerA, Key(a))]), assert: false);
        Require(!Slots.ContainsKey(Key(a)) && DynamicDefinitionProvider.PendingRoots == 1, "Reference bypassed dependency gate.");
        Send(Change(OwnerA, 2, [Spec(b, OwnerB), Spec(a, OwnerA)], [Ref(OwnerA, Key(a))]));
        Send(Change(OwnerA, 3, [], [Ref(OwnerA, Key(b))]));
        var actualA = (ProbeSimpleDef)DynamicDefinitionProvider.ResolveRootDef(Key(a))!;
        var actualB = (ProbeDependentDef)DynamicDefinitionProvider.ResolveRootDef(Key(b))!;
        Require(ReferenceEquals(Slots[Key(a)], actualA) && ReferenceEquals(Slots[Key(b)], actualB), "Definition identity was not stable across application windows.");
        Require(ReferenceEquals(actualB.Required, actualA), "Dependency was not registered before its dependent definition.");
        Require(actualA.Price == 7 && actualA.Behaviour == "first" && actualB.Price == 12, "Source content was not retained.");
        Require(DynamicDefinitionProvider.CompletedChanges == 2 && DynamicDefinitionLifecycle.ActiveCount == 2, "Merged windows created duplicate resources.");
        Send(Change(OwnerA, 4, [Spec(actualA, OwnerA), Spec(actualB, OwnerB)], [Ref(OwnerA, Key(actualA)), Ref(OwnerA, Key(actualB))]));
        Require(ReferenceEquals(DynamicDefinitionProvider.ResolveRootDef(Key(a)), actualA) && ReferenceEquals(DynamicDefinitionProvider.ResolveRootDef(Key(b)), actualB), "Equal fingerprints reconstructed a canonical Def.");
    }

    private static void ReplacementAndRollback()
    {
        Fresh(); var (previous, dependent) = CreatePair();
        int countBefore = Count<ProbeSimpleDef>();
        var replacement = Simple(behaviour: "changed");
        Send(Change(OwnerA, 2, [Spec(replacement, OwnerA)], [Ref(OwnerA, Key(replacement))]));
        var current = (ProbeSimpleDef)DynamicDefinitionProvider.ResolveRootDef(Key(previous))!;
        Require(current.Price == 7 && current.Behaviour == "changed" && !ReferenceEquals(current, previous), "Same-price content replacement did not change the canonical instance.");
        Require(ReferenceEquals(Roots.OfType<ProbeRoots>().Single().Required, current), "Real component root reference did not migrate before retirement.");
        Require(ReferenceEquals(dependent.Required, current), "Registered dependent Def still referenced the retired instance.");
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && ReferenceEquals(DynamicDefinitionLifecycle.FindRegistered(previous.GetType().FullName!, previous.defName), current), "Index/ownership readback was inconsistent.");
        Require(Count<ProbeSimpleDef>() == countBefore && !DynamicDefinitionLifecycle.IsSessionOwned(previous), "Replacement retained the old resource or duplicated an index entry.");
        Require(!Roots.Any(root => DynamicDefinitionLifecycle.References(root).Contains(previous, ReferenceEqualityComparer.Instance)), "Retired instance remained reachable from its component roots.");

        Roots.Add(new ProbeRoots(null, current));
        var rejected = Simple(behaviour: "unwritable");
        Send(Change(OwnerA, 3, [Spec(rejected, OwnerA)], [Ref(OwnerA, Key(rejected))]), assert: false);
        Require(ReferenceEquals(DynamicDefinitionProvider.ResolveRootDef(Key(previous)), current) && DynamicDefinitionProvider.AppliedRevision(OwnerA) == 2, "Failed migration advanced the root revision.");
        Require(ReferenceEquals(((ProbeRoots)Roots[0]).Required, current) && ReferenceEquals(dependent.Required, current), "Read-only failure left migrated dependent references.");
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && Count<ProbeSimpleDef>() == countBefore, "Read-only failure leaked a candidate index entry.");
    }

    private static void Rejections()
    {
        Fresh(); var a = Simple(); var b = Linked("cycle-b", a); a = Simple(); var linked = Linked("cycle-a", b); b.Required = linked;
        Send(Change(OwnerA, 1, [Spec(b, OwnerB), Spec(linked, OwnerB)]), assert: false);
        Require(DynamicDefinitionLifecycle.ActiveCount == 0, "Cycle constructed an invalid Def.");
        Fresh(); var valid = Simple(); var validSpec = Spec(valid, OwnerA);
        Send(Change(OwnerA, 1, [validSpec, validSpec]), assert: false);
        Require(DynamicDefinitionLifecycle.ActiveCount == 0, "Duplicate identity was accepted.");
        Fresh(); var unregistered = new ForeignDef { defName = "foreign", Price = 5 };
        Require(!DynamicDefinitionProvider.TryDescribe(Key(unregistered), unregistered, OwnerA, DynamicDefinitionSource.StartupObservation, out _), "Observation promoted an arbitrary type to constructor.");
        int constructions = 0;
        DynamicDefinitionProvider.RegisterProvider(typeof(ForeignDef), () => { constructions++; return new ForeignDef(); });
        Require(constructions == 0, "Type observation constructed the unknown Def.");
        Fresh(); CreatePair();
        var foreign = new ForeignDef { defName = "unregistered", Price = 5 };
        Send(Change(OwnerA, 2, [Spec(Linked("foreign-dependent", foreign), OwnerB)]), assert: false);
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && DynamicDefinitionProvider.AppliedRevision(OwnerA) == 1 && DynamicDefinitionProvider.PendingRows(OwnerA) == 1, "Foreign/dangling dependency was accepted.");
        Fresh(); var corrupted = Spec(Simple(), OwnerA) with { Fingerprint = DynamicDefinitionProvider.Fingerprint("corrupted") };
        Send(Change(OwnerA, 1, [corrupted]), assert: false);
        Require(DynamicDefinitionLifecycle.ActiveCount == 0, "Corrupted fingerprint/content was accepted.");
    }

    private static void BoundedWaiting()
    {
        Fresh(); var def = Simple("missing");
        Send(Change(OwnerA, 1, [], [Ref(OwnerA, Key(def))]), assert: false);
        for (long now = 101; now <= 4000; now += 100) DynamicDefinitionProvider.AdvanceForTest(now);
        Require(DynamicDefinitionProvider.PendingRows(OwnerA) == 1, "Retry created duplicate wait rows or lost the bounded wait.");
        DynamicDefinitionProvider.AdvanceForTest(4101);
        Require(DynamicDefinitionProvider.Status(OwnerA) == DynamicDefinitionReadbackStatus.LocalReadOnly && DynamicDefinitionProvider.DirectedFetches > 0, "Bounded wait did not become local read-only with a targeted fetch.");
        Require(!Slots.ContainsKey(Key(def)) && DynamicDefinitionLifecycle.ActiveCount == 0, "Bounded wait allowed the unresolved state to run.");
    }

    private static void RetireAndReconnect()
    {
        Fresh(); var (a, b) = CreatePair();
        Require(DynamicDefinitionProvider.HasDependencyForTest(OwnerA, Key(a)) && DynamicDefinitionLifecycle.HasReferences([Key(a)]), "Live dependency/reference fixture was not established: key=" + DynamicDefinitionLifecycle.FindStableKey(a) + ", roots=" + Roots.Count);
        Require(!Send(Change(OwnerA, 2, [], [], [Key(a)]), assert: false), "Retirement ignored a live definition dependency.");
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && DynamicDefinitionProvider.AppliedRevision(OwnerA) == 1, "Rejected retirement partially removed resources: dependency=" + DynamicDefinitionProvider.HasDependencyForTest(OwnerA, Key(a)) + ", roots=" + DynamicDefinitionLifecycle.HasReferences([Key(a)]) + ", previousRoot=" + ((ProbeRoots)Roots[0]).Required);
        var detached = Unlinked("dependent");
        Send(Change(OwnerA, 3, [Spec(detached, OwnerB)], [Ref(OwnerA, Key(detached))]));
        Require(DynamicDefinitionProvider.ResolveRootDef(Key(b)) is ProbeDependentDef { Required: null }, "Dependency detachment remained only in the ledger.");
        Slots.Remove(Key(a)); Roots.Clear(); // The authoritative component no longer contains this definition.
        Send(Change(OwnerA, 4, [], [], [Key(a)]));
        Require(!DynamicDefinitionLifecycle.IsSessionOwned(a) && DynamicDefinitionLifecycle.IsSessionOwned(DynamicDefinitionProvider.ResolveRootDef(Key(b))!) && DynamicDefinitionProvider.ResolveRootDef(Key(a)) == null, "Retired definition stayed registered or was not detached from ownership.");
        Require(!Contains<ProbeSimpleDef>(a), "Retirement removed only the dynamic ledger, not the real DefDatabase entry.");

        var recreated = Simple(); var linked = Linked("dependent", recreated);
        Send(Change(OwnerA, 5, [Spec(recreated, OwnerA), Spec(linked, OwnerB)], [Ref(OwnerA, Key(recreated))]));
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && DynamicDefinitionProvider.ResolveRootDef(Key(recreated)) is ProbeSimpleDef && DynamicDefinitionProvider.ResolveRootDef(Key(linked)) is ProbeDependentDef, "Delete/recreate left stale ownership.");
        var recreatedA = DynamicDefinitionProvider.ResolveRootDef(Key(recreated))!;
        var recreatedB = DynamicDefinitionProvider.ResolveRootDef(Key(linked))!;
        Require(ReferenceEquals(recreatedA, recreatedB is ProbeDependentDef d ? d.Required : null), "Recreated dependency did not resolve to the recreated instance.");
        Slots.Clear(); Roots.Clear();
        DynamicDefinitionProvider.ResetRuntime();
        Require(DynamicDefinitionLifecycle.ActiveCount == 0 && DynamicDefinitionProvider.PendingRoots == 0 && DynamicDefinitionProvider.ResolveRootDef(Key(a)) == null, "Reconnect retained pending rows or session resources.");
        Require(!Contains<ProbeSimpleDef>(recreatedA) && !Contains<ProbeDependentDef>(recreatedB), "Standalone cleanup retained replicas in a DefDatabase.");

        Fresh();
        var native = Simple("startup"); ((System.Collections.IDictionary)Defs<ProbeSimpleDef>()).Add(native.defName, native);
        Require(DynamicDefinitionProvider.RegisterNativeForTest(native, Key(native)), "Observed startup definition was not indexed.");
        Send(Change(OwnerA, 1, [Spec(native, OwnerA, DynamicDefinitionSource.StartupObservation)]));
        Require(DynamicDefinitionLifecycle.ActiveCount == 0, "Native observation became client ownership.");
        DynamicDefinitionProvider.ResetRuntime();
        Require(ReferenceEquals(DynamicDefinitionLifecycle.FindRegistered(native.GetType().FullName!, native.defName), native), "Reconnect deleted startup/native content.");
        ((System.Collections.IDictionary)Defs<ProbeSimpleDef>()).Remove(native.defName);
    }

    private static void VisualAndEmptyCollections()
    {
        Fresh();
        DynamicDefinitionProvider.RegisterProvider(typeof(ProbeVisualDef), () => new ProbeVisualDef());
        var visual = new ProbeVisualDef { defName = "visual", Tint = new UnityEngine.Color(0.25f, 0.5f, 0.75f, 0.5f) };
        Send(Change(OwnerA, 1, [Spec(visual, OwnerA)]));
        var applied = (ProbeVisualDef)DynamicDefinitionProvider.ResolveRootDef(Key(visual))!;
        Require(applied.Tint == visual.Tint && applied.Optional == null && applied.Empty.Count == 0 && applied.Missing == null, "Color/null/empty collections did not round-trip.");
        visual.Optional = "changed"; visual.Empty.Add(2);
        Require(!DynamicDefinitionProvider.TryDescribe(Key(visual), visual, OwnerA, DynamicDefinitionSource.SessionRuntime, out _), "Unsupported nonempty collection was silently erased or promoted to supported content");
        visual.Empty.Clear();
        Send(Change(OwnerA, 2, [Spec(visual, OwnerA)]));
        var replaced = (ProbeVisualDef)DynamicDefinitionProvider.ResolveRootDef(Key(visual))!;
        Require(replaced.Optional == "changed" && replaced.Empty.Count == 0 && replaced.Missing == null, "Color/empty collection update failed.");
    }

    private static void CollectionMigrationAndPreflight()
    {
        Fresh(); var (a, _) = CreatePair();
        List<Def?> list = [a, null]; Def?[] array = [a];
        var holder = new ProbeListRoots { Items = list, Array = array }; Roots.Add(holder);
        Send(Change(OwnerA, 2, [Spec(Simple(behaviour: "list-replacement"), OwnerA)], [Ref(OwnerA, Key(a))]));
        var current = (ProbeSimpleDef)DynamicDefinitionProvider.ResolveRootDef(Key(a))!;
        Require(!ReferenceEquals(current, a) && ReferenceEquals(holder.Items[0], current) && holder.Items[1] == null && ReferenceEquals(holder.Array[0], current), "List/array/null migration failed.");
        holder.Items[1] = null;
        Roots.Add(new ProbeRoots(null, current));
        Send(Change(OwnerA, 3, [Spec(Simple(behaviour: "nested-preflight-reject"), OwnerA)], [Ref(OwnerA, Key(a))]), assert: false);
        Require(ReferenceEquals(DynamicDefinitionProvider.ResolveRootDef(Key(a)), current) && holder.Items[1] == null && ReferenceEquals(holder.Items[0], current), "Nested validation mutated the component or candidate index.");
    }

    private static void DuplicatesAndBudget()
    {
        Fresh(); var (a, b) = CreatePair();
        Send(Change(OwnerA, 1, [Spec(a, OwnerA), Spec(b, OwnerB)], [Ref(OwnerA, Key(a)), Ref(OwnerA, Key(b))]));
        Require(DynamicDefinitionLifecycle.ActiveCount == 2 && ReferenceEquals(DynamicDefinitionProvider.ResolveRootDef(Key(a)), a), "Exact duplicate changed identity or ownership.");
        ProbeSimpleDef missingA = Simple("budget-a"), missingB = Simple("budget-b");
        var references = Enumerable.Range(0, 16).Select(i => new DynamicDefinitionReference(
            OwnerA, [Key(missingA)], DynamicReferenceKind.Component, 1, 2, $"slot-{i}", string.Empty, [$"slot-{i}"], [Key(missingA)])).ToArray();
        var oversize = Change(OwnerA, 2, [], references);
        Require(DynamicDefinitionProvider.ApplyChange(oversize, 100, offline: true) is bool firstAttempt);
        Console.WriteLine("Budget initial=" + firstAttempt + "; " + DynamicDefinitionProvider.PendingDiagnostic(OwnerA));
        bool secondAttempt = DynamicDefinitionProvider.ApplyChange(Change(OwnerA, 2, [], [new DynamicDefinitionReference(OwnerA, [Key(missingB)], DynamicReferenceKind.Component, 1, 2, "new", string.Empty, ["new"], [Key(missingB)])]), 100, offline: true, retryPending: true);
        Console.WriteLine("Budget merge result=" + secondAttempt + "; " + DynamicDefinitionProvider.PendingDiagnostic(OwnerA));
        Require(!secondAttempt && DynamicDefinitionProvider.PendingDiagnostic(OwnerA).Contains("coalesced budget", StringComparison.Ordinal) && DynamicDefinitionProvider.AppliedRevision(OwnerA) == 1, "Coalesced references bypassed the merged budget: " + DynamicDefinitionProvider.PendingDiagnostic(OwnerA));
    }

    private static void ExplicitDetachRetirement()
    {
        Fresh(); var (a, b) = CreatePair();
        Slots.Remove(Key(a)); Roots.Clear();
        Send(Change(OwnerA, 2, [Spec(Unlinked("dependent"), OwnerB)], [Ref(OwnerA, Key(b))], [Key(a)]));
        Require(DynamicDefinitionLifecycle.ActiveCount == 1 && DynamicDefinitionProvider.ResolveRootDef(Key(a)) == null && !DynamicDefinitionLifecycle.IsSessionOwned(a), "Explicit same-transaction detach/retirement did not release owned content.");
        Require(DynamicDefinitionProvider.ResolveRootDef(Key(b)) is ProbeDependentDef { Required: null }, "Explicit dependency removal did not reach the real Def field.");
    }

    private static void ComponentAdaptersAndNestedRebase()
    {
        Fresh();
        Require(DynamicDefinitionLifecycle.TryBefore(new object(), out var unregistered) && unregistered == null, "Unmanaged component incorrectly claimed the rebase contract.");
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        game.components = [];
        Current.Game = game;
        ProbeComponentA first = new(game); ProbeComponentB second = new(game);
        game.components.AddRange([first, second]);
        first.Owner = second.Owner = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        RegisterAdapters(first, second);
        Require(DynamicDefinitionLifecycle.TryBefore(first, out var emptyFinish) && emptyFinish != null && emptyFinish(), "Empty initialized component could not complete its original before hook");
        var native = Simple("adapter");
        ((System.Collections.IDictionary)Defs<ProbeSimpleDef>()).Add(native.defName, native);
        first.Definition = native; first.Slots = [native]; second.Definition = native;
        Require(DynamicDefinitionLifecycle.TryBefore(first, out var finishA), "First real component capture/rebase failed.");
        Require(DynamicDefinitionLifecycle.TryBefore(first, out var nested), "Nested window was rejected.");
        Require(finishA(), "First real component capture/rebase failed.");
        Require(nested == null, "Nested component completion did not use deferred finishing.");
        Require(DynamicDefinitionLifecycle.Snapshot(first) is { } firstSnapshot && DynamicDefinitionLifecycle.Snapshot(second) is { } secondSnapshot &&
            firstSnapshot.ScopeId == 0 && secondSnapshot.ScopeId == 0 && firstSnapshot.Definitions[0].Slot == "Definition",
            "GameComponent capture did not retain its actual field slot.");
        var world = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        world.components = [];
        game.World = world;
        ProbeWorldComponent third = new(world) { Definition = native, Owner = first.Owner };
        world.components.Add(third);
        DynamicDefinitionLifecycle.Register(typeof(ProbeWorldComponent), _ => new DynamicDefinitionLifecycle.Entry[] { new("Definition", third.Definition!, third.Owner) }.Where(e => e.Definition != null),
            (pawn, previous, replacement) => { if (ReferenceEquals(third.Definition, previous)) third.Definition = (ProbeSimpleDef)replacement; },
            retired => { if (ReferenceEquals(third.Definition, retired)) third.Definition = null; });
        Require(DynamicDefinitionLifecycle.Snapshot(third) is { ScopeId: 1, MapId: -1 } thirdSnapshot && thirdSnapshot.Definitions[0].Slot == "Definition",
            "WorldComponent capture did not retain its actual scope or slot.");
        ((System.Collections.IDictionary)Defs<ProbeSimpleDef>()).Remove(native.defName);
        Current.Game.components.Remove(first);
        Current.Game.components.Remove(second);
        DynamicDefinitionProvider.ResetRuntime();
        Require(!DynamicDefinitionLifecycle.ObservedKeysFor(first).Any() && !DynamicDefinitionLifecycle.ObservedKeysFor(second).Any(), "Save/reconnect retained stale component provider registrations.");
        Current.Game = null;
    }

    private static void RegisterAdapters(ProbeComponentA first, ProbeComponentB second)
    {
        DynamicDefinitionLifecycle.Register(typeof(ProbeComponentA), _ => new DynamicDefinitionLifecycle.Entry[] { new("Definition", first.Definition!, first.Owner) }.Where(e => e.Definition != null),
            (pawn, previous, replacement) => { if (ReferenceEquals(first.Definition, previous)) first.Definition = replacement; first.Slots = first.Slots.Select(d => ReferenceEquals(d, previous) ? replacement : d).ToList(); },
            retired => { if (ReferenceEquals(first.Definition, retired)) first.Definition = null; first.Slots = first.Slots.Where(d => !ReferenceEquals(d, retired)).ToList(); });
        DynamicDefinitionLifecycle.Register(typeof(ProbeComponentB), _ => new DynamicDefinitionLifecycle.Entry[] { new("Definition", second.Definition!, second.Owner) }.Where(e => e.Definition != null),
            (pawn, previous, replacement) => { if (ReferenceEquals(second.Definition, previous)) second.Definition = (ProbeSimpleDef)replacement; },
            retired => { if (ReferenceEquals(second.Definition, retired)) second.Definition = null; });
    }

    private static void StrongTypeLifecycle()
    {
        Fresh();
        Require(DynamicDefinitionLifecycle.TryRegisterReplacement(new TimeAssignmentDef { defName = "Probe_Sleep", label = "Probe sleep" }, typeof(TimeAssignmentDef), "test"), "Strong type timetable registration failed.");
        Require(DynamicDefinitionLifecycle.TryRegisterReplacement(new SkillDef { defName = "Probe_Skill", label = "Probe skill" }, typeof(SkillDef), "test"), "Strong type skill registration failed.");
        Require(DynamicDefinitionLifecycle.FindRegistered(typeof(TimeAssignmentDef).FullName!, "Probe_Sleep") != null, "TimeAssignmentDef index was not rebuilt.");
        Require(DynamicDefinitionLifecycle.FindRegistered(typeof(SkillDef).FullName!, "Probe_Skill") != null, "SkillDef index was not rebuilt.");
        DynamicDefinitionProvider.ResetRuntime();
        Require(DynamicDefinitionLifecycle.FindRegistered(typeof(TimeAssignmentDef).FullName!, "Probe_Sleep") == null && DynamicDefinitionLifecycle.ActiveCount == 0, "Standalone cleanup leaked the session index.");
    }

    private static object Defs<T>() where T : Def => typeof(DefDatabase<T>).GetField("defsByName", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
    private static bool Contains<T>(Def definition) where T : Def => ((System.Collections.IDictionary)Defs<T>()).Values.Cast<Def>().Any(d => ReferenceEquals(d, definition));
    private static int Count<T>() where T : Def => ((System.Collections.IDictionary)Defs<T>()).Count;
    private static void Require(bool condition, string? message = null) { if (!condition) throw new InvalidOperationException(message ?? "T5-05 assertion failed."); }
}
