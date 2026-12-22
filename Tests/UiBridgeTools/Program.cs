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

RunTest("UiBridgeTools_Contract_All52ToolsValid", () =>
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

    Assert(toolCount == 52 &&
           seenNames.Contains("rimui/discover_capabilities") &&
           seenNames.Contains("rimui/get_chat") &&
           seenNames.Contains("rimui/send_chat") &&
           seenNames.Contains("rimui/virtual_cursor_move") &&
           seenNames.Contains("rimui/virtual_cursor_click") &&
           seenNames.Contains("rimui/virtual_cursor_drag") &&
           seenNames.Contains("rimui/clear_virtual_cursor") &&
           seenNames.Contains("rimui/send_map_ping") &&
           seenNames.Contains("rimui/smooth_pan_camera") &&
           seenNames.Contains("rimui/scan_map_region") &&
           seenNames.Contains("rimui/find_clear_room_site") &&
           seenNames.Contains("rimui/find_valid_placement") &&
           seenNames.Contains("rimui/place_blueprint_checked") &&
           seenNames.Contains("rimui/start_scenario_game") &&
           seenNames.Contains("rimui/isekai_allocate_stats") &&
           seenNames.Contains("rimui/mana_tree_and_learn") &&
           seenNames.Contains("rimui/hotel_manage_and_inspect") &&
           seenNames.Contains("rimui/find_hostile_or_wild_target") &&
           seenNames.Contains("rimui/ep2_world_prep_and_encounter"),
        $"Expected 52 rimui/* tools including chat, live presence and map planner suites, discovered {toolCount}");
    Console.WriteLine($"  Discovered {toolCount} rimui/* tools: {string.Join(", ", seenNames.OrderBy(s => s))}");
});

RunTest("MapPlanner_ResolveColonistPortraitLabel_UsesNickNotFirstName", () =>
{
    var p1 = (Verse.Pawn)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Pawn));
    p1.Name = new Verse.NameTriple("艾米利亚", "Forsythia", "Forsyth");
    string label1 = RimUiTools.ResolveColonistPortraitLabel(p1);
    Assert(label1 == "Forsythia", $"Expected portrait nick 'Forsythia', got '{label1}' (must NOT use First name '艾米利亚')");

    var p2 = (Verse.Pawn)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Pawn));
    p2.Name = new Verse.NameTriple("卢卡斯", "二十一点", "韦克菲尔德");
    string label2 = RimUiTools.ResolveColonistPortraitLabel(p2);
    Assert(label2 == "二十一点", $"Expected portrait nick '二十一点', got '{label2}'");

    var p3 = (Verse.Pawn)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Pawn));
    p3.Name = new Verse.NameSingle("查兹");
    string label3 = RimUiTools.ResolveColonistPortraitLabel(p3);
    Assert(label3 == "查兹", $"Expected single portrait label '查兹', got '{label3}'");
});

RunTest("MapPlanner_ComputeRoomLayout_And_FootprintConflictGuards", () =>
{
    var layout = RimUiTools.ComputeRoomLayout(100, 100, 9, 7);
    Assert(layout.Interior.minX == 101 && layout.Interior.maxX == 107 &&
           layout.Interior.minZ == 101 && layout.Interior.maxZ == 105 &&
           layout.Interior.Width == 7 && layout.Interior.Height == 5,
        $"Expected 7x5 interior (101..107, 101..105), got {layout.Interior}");
    Assert(layout.DoorCell == new Verse.IntVec3(104, 0, 100), $"Unexpected door cell {layout.DoorCell}");
    Assert(layout.DoorInsideCell == new Verse.IntVec3(104, 0, 101), $"Unexpected doorInside {layout.DoorInsideCell}");
    Assert(layout.DoorOutsideCell == new Verse.IntVec3(104, 0, 99), $"Unexpected doorOutside {layout.DoorOutsideCell}");

    // Ensure wall segments cover every perimeter cell except the door, with zero overlaps
    var seenWall = new HashSet<(int, int)>();
    foreach (var seg in layout.WallSegments)
    {
        for (int dx = 0; dx < seg.Width; dx++)
        for (int dz = 0; dz < seg.Height; dz++)
        {
            int wx = seg.X + dx, wz = seg.Z + dz;
            Assert(!(wx == layout.DoorCell.x && wz == layout.DoorCell.z), "Wall segment must not overlap door cell");
            Assert(seenWall.Add((wx, wz)), $"Duplicate wall cell ({wx},{wz})");
        }
    }
    Assert(seenWall.Count == 2 * (9 + 7) - 4 - 1, $"Expected 27 unique wall cells for 9x7 room minus door, got {seenWall.Count}");

    // Verify footprint conflict guard rejects wall overlap, existing bench overlap, and doorway clearance block
    var blocked = new HashSet<(int, int)>(seenWall) { (104, 100), (105, 102), (106, 102), (107, 102) };
    var doorClear = new HashSet<(int, int)> { (104, 101) };
    // Overlaps existing bench at (105..107, 102)
    Assert(RimUiTools.HasFootprintConflict(Verse.CellRect.FromLimits(105, 101, 107, 102), null, blocked, doorClear, layout.Interior),
        "Must reject blueprint overlapping existing building");
    // Overlaps doorway clearance tile (104, 101)
    Assert(RimUiTools.HasFootprintConflict(Verse.CellRect.FromLimits(103, 101, 104, 102), null, blocked, doorClear, layout.Interior),
        "Must reject furniture blocking doorway clearance cell");
    // Clean spot inside room left half (101..103, 104..105) with interaction cell (102, 103)
    Assert(!RimUiTools.HasFootprintConflict(Verse.CellRect.FromLimits(101, 104, 103, 105), new[] { new Verse.IntVec3(102, 0, 103) }, blocked, doorClear, layout.Interior),
        "Clean interior footprint with open interaction cell must pass");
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

RunTest("EngineLogMonitor_AggregatesRepeatingWarningsAndErrors", () =>
{
    EngineLogMonitor.Reset();
    for (int i = 0; i < 25; i++)
        EngineLogMonitor.Record("Warning", "null texture passed to GUI.DrawTexture", "at Sandy_Detailed_RPG_GearTab.FillTab()");
    EngineLogMonitor.Record("Error", "Sample engine error", "at Test.Run()");

    var snap = EngineLogMonitor.Snapshot();
    Assert(snap.Count == 2, $"Expected 2 unique engine log entries, got {snap.Count}");
    var warn = snap.First(e => e.Type == "Warning");
    var err = snap.First(e => e.Type == "Error");
    Assert(warn.Repeats == 25 && warn.Text.Contains("GUI.DrawTexture"),
        $"Expected 25 warning repeats, got {warn.Repeats}");
    Assert(err.Repeats == 1 && err.Text == "Sample engine error",
        $"Expected 1 error repeat, got {err.Repeats}");
    EngineLogMonitor.Reset();
});

RunTest("LivePresence_PulseAutoCoopCursorMap_SafeNoOpWhenNotInSession", () =>
{
    Assert(!RimUiTools.PulseAutoCoopCursorMap(0, 10.5f, 20.5f, "TestAction", isRightClick: false),
        "Auto coop cursor pulse must safely return false when not in an active multiplayer session");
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
