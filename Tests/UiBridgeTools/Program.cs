using System.Reflection;
using RimBridgeServer.Sdk;
using RimUiAutomation.BridgeTools;

int passed = 0;
int failed = 0;

void RunTest(string name, Action test)
{
    try
    {
        test();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
}

RunTest("UiBridgeTools_Contract_All34ToolsValid", () =>
{
    var methods = typeof(RimUiTools).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
    var seenNames = new HashSet<string>(StringComparer.Ordinal);
    int toolCount = 0;

    foreach (var m in methods)
    {
        var attr = m.GetCustomAttribute<ToolAttribute>();
        if (attr == null) continue;
        toolCount++;

        Assert(!string.IsNullOrWhiteSpace(attr.Name) && attr.Name.StartsWith("rimui/", StringComparison.Ordinal),
            $"Tool name must start with 'rimui/': {m.Name} -> '{attr.Name}'");
        Assert(seenNames.Add(attr.Name), $"Duplicate tool name: {attr.Name}");
        Assert(!string.IsNullOrWhiteSpace(attr.Description), $"Missing description on tool {attr.Name}");
        Assert(m.ReturnType == typeof(Task<object>), $"Tool {attr.Name} must return Task<object>, got {m.ReturnType}");

        var parms = m.GetParameters();
        Assert(parms.Length >= 1 && parms[0].ParameterType == typeof(IRimBridgeContext),
            $"Tool {attr.Name} first parameter must be IRimBridgeContext");
        Assert(parms.Any(p => p.ParameterType == typeof(CancellationToken)),
            $"Tool {attr.Name} must accept CancellationToken");
    }

    Assert(toolCount == 34 && seenNames.Contains("rimui/discover_capabilities"), $"Expected 34 rimui/* tools, discovered {toolCount}");
    Console.WriteLine($"  Discovered {toolCount} rimui/* tools: {string.Join(", ", seenNames.OrderBy(s => s))}");
});

RunTest("UiBridgeTools_Reflection_AllRimWorld17BindingsPresent", () =>
{
    var missing = RimUiReflection.VerifyCoreBindings();
    Assert(missing.Count == 0, $"Missing RimWorld 1.7 reflection bindings: {string.Join(", ", missing)}");
});

RunTest("TimeSeriesAnalyzer_FlickerDetection", () =>
{
    Assert(TimeSeriesAnalyzer.CountScalarFlickers(["wp:3", "wp:3", "wp:1", "wp:1", "wp:1"]) == 0,
        "Monotonic convergence must have 0 flickers");
    Assert(TimeSeriesAnalyzer.CountScalarFlickers(["wp:3", "wp:1", "wp:3", "wp:1"]) == 2,
        "Alternating Old->New->Old->New must count 2 flickers");
    Assert(TimeSeriesAnalyzer.CountScalarFlickers(["a", "b", "c", "a"]) == 1,
        "Return to earlier value after 2 transitions must count 1 flicker");
    Assert(TimeSeriesAnalyzer.CountScalarFlickers(["x", "x"]) == 0,
        "Short sequence must count 0 flickers");
});

RunTest("TimeSeriesAnalyzer_MotionRollbackDetection", () =>
{
    var forward = new (float X, float Z)[] { (0f, 0f), (1f, 0f), (2f, 0f), (3f, 0f) };
    Assert(TimeSeriesAnalyzer.CountMotionRollbacks(forward) == 0,
        "Linear forward walk must have 0 rollbacks");

    var smoothTurn = new (float X, float Z)[] { (0f, 0f), (1f, 0f), (1.7f, 0.7f), (2.0f, 1.7f) };
    Assert(TimeSeriesAnalyzer.CountMotionRollbacks(smoothTurn) == 0,
        "Smooth 90-degree turn must have 0 rollbacks");

    var stationaryJitter = new (float X, float Z)[] { (10f, 10f), (10.005f, 10f), (10f, 10.004f), (10.002f, 10f) };
    Assert(TimeSeriesAnalyzer.CountMotionRollbacks(stationaryJitter) == 0,
        "Sub-epsilon stationary micro-jitter must have 0 rollbacks");

    var backwardSnap = new (float X, float Z)[] { (0f, 0f), (1f, 0f), (2f, 0f), (1.2f, 0f), (2.1f, 0f) };
    Assert(TimeSeriesAnalyzer.CountMotionRollbacks(backwardSnap) >= 1,
        "Backward snap along path must detect >= 1 rollback");
});

RunTest("BoundWindow_ConstructorSelection_And_ScalarColorParsing", () =>
{
    var fakePawn = (Verse.Pawn)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Pawn));
    var fakeFaction = (RimWorld.Faction)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Faction));

    var resolvedType = RimUiTools.ResolveWindowType(nameof(SyntheticBoundPersonaWindow));
    Assert(resolvedType == typeof(SyntheticBoundPersonaWindow),
        $"ResolveWindowType must discover SyntheticBoundPersonaWindow, got {resolvedType}");

    var ctorPawn = RimUiTools.SelectBestWindowConstructor(
        typeof(SyntheticBoundPersonaWindow),
        new object[] { fakePawn, fakeFaction },
        out var argsPawn);
    Assert(ctorPawn != null && argsPawn is { Length: 2 } && ReferenceEquals(argsPawn[0], fakePawn) && argsPawn[1] is false,
        "SelectBestWindowConstructor must bind (Pawn, bool optional=false) constructor");

    var ctorFaction = RimUiTools.SelectBestWindowConstructor(
        typeof(SyntheticBoundFactionWindow),
        new object[] { fakeFaction, fakePawn },
        out var argsFac);
    Assert(ctorFaction != null && argsFac is { Length: 1 } && ReferenceEquals(argsFac[0], fakeFaction),
        "SelectBestWindowConstructor must prefer (Faction) over () when Faction context is provided");

    Assert(RimUiTools.TryParseScalarOrColorValue("0.25, 0.5, 0.75", typeof(UnityEngine.Color), out var colObj) &&
           colObj is UnityEngine.Color col && Math.Abs(col.g - 0.5f) < 1e-4f,
        "TryParseScalarOrColorValue must parse comma-separated RGB float triples");
});

RunTest("CustomWindowGui_CollectionRecordAndTwoArgFieldMethodBinding", () =>
{
    var cornDef = new Verse.ThingDef { defName = "Plant_Corn", label = "corn" };
    var riceDef = new Verse.ThingDef { defName = "Plant_Rice", label = "rice" };
    var browser = new SyntheticPlantBrowserWindow();
    browser.plantsAvailable.Add(new SyntheticPlantRecord(riceDef));
    browser.plantsAvailable.Add(new SyntheticPlantRecord(cornDef));
    browser.plantZones.Add("Zone_1");

    Assert(RimUiTools.TryBindWindowMethodCall(browser, "Select", "Plant_Corn", out var selectMethod, out var selectArgs) &&
           selectMethod != null && selectArgs is { Length: 1 },
        "TryBindWindowMethodCall must resolve 1-arg Select(PlantRecord) by matching Def.defName inside plantsAvailable");
    selectMethod!.Invoke(browser, selectArgs);
    Assert(ReferenceEquals(browser.SelectedRecord?.PlantDef, cornDef),
        "Invoking Select('Plant_Corn') must select exact Plant_Corn record");

    Assert(RimUiTools.TryBindWindowMethodCall(browser, "ApplyZonesCode", "HarvestReady", out var twoArgMethod, out var twoArgs) &&
           twoArgMethod != null && twoArgs is { Length: 2 } && ReferenceEquals(twoArgs[0], browser.plantZones),
        "TryBindWindowMethodCall must auto-bind 2-arg (List<string> windowField, string value) method");
    twoArgMethod!.Invoke(browser, twoArgs);
    Assert(browser.LastAppliedZoneCode == "Zone_1:HarvestReady",
        $"Expected 'Zone_1:HarvestReady', got '{browser.LastAppliedZoneCode}'");
});

RunTest("Discovery_ConcreteInheritedCapabilities_WithoutConstruction", () =>
{
    var inventory = CapabilityDiscovery.Inspect(typeof(SyntheticToggle).Assembly);
    var toggle = inventory.candidates.Single(c => c.type == typeof(SyntheticToggle).FullName);
    Assert(toggle.capability == "Toggle" && toggle.scenarios.Contains("toggle.mixed-group") &&
        toggle.status == "NOT_RUN", "toggle misclassified or counted as tested");
    Assert(!inventory.candidates.Any(c => c.type == typeof(SyntheticComponentBase).FullName), "abstract candidate");
    var component = inventory.candidates.Single(c => c.type == typeof(SyntheticInheritedComponent).FullName);
    Assert(component.scenarios.SequenceEqual(new[] { "state.roundtrip", "lifecycle.side-effects" }),
        "missing inherited override");
    Assert(inventory.errors.Length == 0 && inventory.candidates.Any(c => c.capability == "Window"), "incomplete scan");
});

RunTest("Discovery_NoFalseCoverageForTransientOrUnknown", () =>
{
    Assert(CapabilityDiscovery.Describe(typeof(SyntheticTransient))?.scenarios.Contains("state.transient-review") == true,
        "unserialized state needs review");
    Assert(CapabilityDiscovery.Describe(typeof(string)) == null &&
        CapabilityDiscovery.Describe(typeof(List<>)) == null, "unrelated type classified");
});

RunTest("Discovery_RareAndIntervalTicksAndUi", () =>
{
    var c = CapabilityDiscovery.Describe(typeof(RareAndMenu))!;
    Assert(c.scenarios.Contains("lifecycle.side-effects") && c.scenarios.Contains("ui.CompMultiSelectFloatMenuOptions")
        && c.scenarios.Contains("ui.CompGetWornGizmosExtra"), "rare tick or UI missing");
    Assert(CapabilityDiscovery.Describe(typeof(IntervalOnly))!.scenarios.Contains("lifecycle.side-effects"), "interval tick missing");
    Assert(CapabilityDiscovery.Describe(typeof(OverloadOnly))!.scenarios.Contains("lifecycle.load"), "unrelated overload counted");
});

RunTest("Discovery_PawnMembersAndWorldObjects", () =>
{
    foreach (var t in new[] {typeof(HealthInterval), typeof(AbilityInterval), typeof(GeneInterval)})
    {
        var c = CapabilityDiscovery.Describe(t)!;
        Assert(c.scenarios.Contains("relay.identity") && c.scenarios.Contains("lifecycle.side-effects")
            && c.status=="NOT_RUN", "missing member scenario " + t);
    }
    Assert(CapabilityDiscovery.Describe(typeof(HealthInterval))!.scenarios.Contains("state.roundtrip"), "health serializer missed");
    Assert(CapabilityDiscovery.Describe(typeof(WorldInterval))!.scenarios.Contains("lifecycle.side-effects"), "world object tick missed");
});

RunTest("WorldRoutePlanner_AcceptReopensDetachedFormCaravanDialogOnce", () =>
{
    var ws = new Verse.WindowStack();
    var formDlg = (RimWorld.Dialog_FormCaravan)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Dialog_FormCaravan));
    var windowsField = typeof(Verse.WindowStack).GetField("windows", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var winList = (List<Verse.Window>)windowsField.GetValue(ws)!;

    int addCalls = 0;
    bool reopened = RimUiTools.ReopenFormCaravanDialogAfterRouteChoice(ws, formDlg, w =>
    {
        addCalls++;
        winList.Add(w);
    });
    Assert(reopened && addCalls == 1 && ws.IsOpen(formDlg),
        "Accepting WorldRoutePlanner route must re-add detached Dialog_FormCaravan back onto WindowStack");

    bool duplicate = RimUiTools.ReopenFormCaravanDialogAfterRouteChoice(ws, formDlg, _ => addCalls++);
    Assert(!duplicate && addCalls == 1,
        "ReopenFormCaravanDialogAfterRouteChoice must not re-add an already open Dialog_FormCaravan");
});

Console.WriteLine($"UiBridgeToolsChecks summary: {passed} passed, {failed} failed.");
if (failed > 0) Environment.Exit(1);

public sealed class SyntheticBoundPersonaWindow : Verse.Window
{
    public Verse.Pawn BoundPawn;
    public bool ReadOnly;
    public SyntheticBoundPersonaWindow(Verse.Pawn pawn, bool readOnly = false)
    {
        BoundPawn = pawn;
        ReadOnly = readOnly;
    }
    public override void DoWindowContents(UnityEngine.Rect inRect) { }
}

public sealed class SyntheticBoundFactionWindow : Verse.Window
{
    public RimWorld.Faction? BoundFaction;
    public SyntheticBoundFactionWindow() { }
    public SyntheticBoundFactionWindow(RimWorld.Faction faction) { BoundFaction = faction; }
    public override void DoWindowContents(UnityEngine.Rect inRect) { }
}

public sealed class SyntheticPlantRecord(Verse.ThingDef plantDef)
{
    public Verse.ThingDef PlantDef { get; } = plantDef;
}

public sealed class SyntheticPlantBrowserWindow : Verse.Window
{
    public readonly List<SyntheticPlantRecord> plantsAvailable = new();
    public readonly List<string> plantZones = new();
    public SyntheticPlantRecord? SelectedRecord;
    public string LastAppliedZoneCode = string.Empty;

    private void Select(SyntheticPlantRecord record) => SelectedRecord = record;
    private void ApplyZonesCode(List<string> zones, string code) => LastAppliedZoneCode = $"{zones[0]}:{code}";
    public override void DoWindowContents(UnityEngine.Rect inRect) { }
}

public sealed class SyntheticToggle : Verse.Command_Toggle
{
    public SyntheticToggle() => throw new InvalidOperationException("discovery constructed a command");
}

public abstract class SyntheticComponentBase(Verse.Map map) : Verse.MapComponent(map)
{
    public override void ExposeData() { }
    public override void MapComponentUpdate() { }
}
public sealed class SyntheticInheritedComponent(Verse.Map map) : SyntheticComponentBase(map);
public sealed class SyntheticTransient : Verse.GameComponent;
public sealed class RareAndMenu : Verse.ThingComp
{
    public override void CompTickRare() { }
    public override IEnumerable<Verse.Gizmo> CompGetWornGizmosExtra() => [];
    public override IEnumerable<Verse.FloatMenuOption> CompMultiSelectFloatMenuOptions(IEnumerable<Verse.Pawn> pawns) => [];
}
public sealed class IntervalOnly : Verse.ThingComp { public override void CompTickInterval(int delta) { } }
public sealed class OverloadOnly : Verse.ThingComp { public void CompTick(int unrelated) { } }
public sealed class HealthInterval : Verse.HediffComp
{
    public override void CompPostTickInterval(ref float change, int delta) { }
    public override void CompExposeData() { }
}
public sealed class AbilityInterval : RimWorld.AbilityComp { public override void CompTickInterval(int delta) { } }
public sealed class GeneInterval : Verse.Gene { public override void TickInterval(int delta) { } }
public sealed class WorldInterval : RimWorld.Planet.WorldObjectComp { public override void CompTickInterval(int delta) { } }
