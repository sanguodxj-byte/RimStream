using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// M5 generic post-interaction observer for:
/// 1. Direct non-core <see cref="Gizmo"/> subclasses (neither <see cref="Command"/> nor <see cref="Gizmo_Slider"/>)
///    that mutate owner <see cref="ThingComp"/>, <see cref="Hediff"/>, or directly-referenced stateful
///    <see cref="GameComponent"/>/<see cref="WorldComponent"/>/<see cref="MapComponent"/> state inside <c>GizmoOnGUI</c>.
/// 2. Stateful non-core <see cref="Command"/> subclasses whose <c>GizmoOnGUI</c> writes sub-control click state to
///    instance fields consumed by <c>ProcessInput</c> (which stateless <c>GizmoInvoke</c> cannot reconstruct on Host).
///
/// Zero idle overhead: immediately returns on Repaint/Layout/MouseMove, when no observed gizmo is present in the grid,
/// or when mouse clicks fall outside the gizmo bar. All emitted deltas flow exclusively through RimCoop's validated
/// Host merge pipelines (<c>ThingCompScribe</c>, <c>PawnHediffScribe</c>, <c>ModGlobalComponentScribe</c>).
/// </summary>
public static class UniversalGizmoInteractionObserver
{
    private const int MaxObservedThings = 16;
    internal const long PendingDragTtlMs = 2000L;

    internal enum PawnGearSlot : byte
    {
        Equipment = 0,
        Inventory = 1,
        Apparel = 2,
        Dropped = 3
    }

    internal static Action<int, int, string>? TestGearTransferOverride;
    internal static Action<Map, Pawn>? TestReconcileOverride;

    private sealed class ThingSnapshot(
        int mapId,
        ThingWithComps thing,
        List<ExposableDiffSession.ModCompSnap> comps,
        List<ExposableDiffSession.ModHediffSnap>? hediffs,
        Dictionary<int, PawnGearSlot>? gearSlots = null)
    {
        public int MapId { get; } = mapId;
        public ThingWithComps Thing { get; } = thing;
        public List<ExposableDiffSession.ModCompSnap> Comps { get; } = comps;
        public List<ExposableDiffSession.ModHediffSnap>? Hediffs { get; } = hediffs;
        public Dictionary<int, PawnGearSlot>? GearSlots { get; } = gearSlots;
    }


    private sealed class InteractionBaseline(
        List<ThingSnapshot> things,
        List<ExposableDiffSession.GlobalCompSnap> globalComps)
    {
        public List<ThingSnapshot> Things { get; } = things;
        public List<ExposableDiffSession.GlobalCompSnap> GlobalComps { get; } = globalComps;
    }

    private struct FrameState
    {
        public InteractionBaseline? Baseline;
        public EventType EventType;
        public bool FromPendingDrag;
        public List<UniversalGizmoSliderSync.ControlSnapshot>? Controls;
        public bool IsClient;
    }

    private sealed record GizmoDropdownTarget(List<(int MapId, int ThingId)> Things, bool CaptureGlobalComps);

    private static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>?> FloatMenuOptionsRef =
        AccessTools.FieldRefAccess<FloatMenu, List<FloatMenuOption>?>("options");
    private static readonly ConditionalWeakTable<FloatMenuOption, GizmoDropdownTarget> DropdownTargetsByOption = new();
    private static readonly Dictionary<Type, bool> StatefulCommandTypeCache = new();
    private static readonly Dictionary<Type, bool> InteractiveModGizmoOnGuiCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> GizmoOwnerFieldsCache = new();
    private static readonly object CacheLock = new();
    private static readonly List<Gizmo> ObservedGizmosScratch = new(8);

    [ThreadStatic] private static int _gridDepth;
    [ThreadStatic] private static InteractionBaseline? _activeGridBaseline;
    private static InteractionBaseline? _pendingDragBaseline;
    private static long _pendingDragCapturedAtMs;
    private static long _pendingDragRemoteGen;
    private static bool _pendingDragSawDrag;
    private static bool _patched;
    private static Harmony? _inputHarmony;
    private static readonly HashSet<MethodInfo> InputVirtualHooks = new();

    internal static bool IsObservingInteraction => _gridDepth > 0;
    internal static bool HasPendingDragBaselineForTest => _pendingDragBaseline != null;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;
        _inputHarmony = harmony;

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("UniversalGizmoInteractionObserver.WindowAdded", OnWindowAdded);

        var drawGrid = AccessTools.DeclaredMethod(
            typeof(GizmoGridDrawer),
            nameof(GizmoGridDrawer.DrawGizmoGrid),
            new[]
            {
                typeof(IEnumerable<Gizmo>),
                typeof(float),
                typeof(Gizmo).MakeByRefType(),
                typeof(Func<Gizmo, bool>),
                typeof(Func<Gizmo, bool>),
                typeof(Func<Gizmo, bool>),
                typeof(bool)
            });
        if (drawGrid != null)
        {
            harmony.Patch(
                drawGrid,
                prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(DrawGizmoGrid_Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(DrawGizmoGrid_Finalizer)));
        }

        // One framework boundary for custom Gizmos, never a per-control patch. Commands retain
        // UniversalIntentPatches' existing semantic and selected-slot route above.
        MethodInfo? gizmoInput = AccessTools.Method(typeof(Gizmo), nameof(Gizmo.ProcessInput), new[] { typeof(Event) });
        if (gizmoInput != null)
            harmony.Patch(gizmoInput,
                prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(Gizmo_ProcessInput_ModInput_Prefix)) { priority = Priority.First });
        MethodInfo? commandInput = AccessTools.Method(typeof(Command), nameof(Command.ProcessInput), new[] { typeof(Event) });
        if (commandInput != null)
            harmony.Patch(commandInput,
                prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(Command_ProcessInput_ModInput_Prefix)) { priority = Priority.First + 1 });
        MethodInfo? rootOnGUI = AccessTools.Method(typeof(Root), nameof(Root.OnGUI));
        if (rootOnGUI != null)
            harmony.Patch(rootOnGUI, prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(Root_OnGUI_ModInput_Prefix)) { priority = Priority.Last });
        MethodInfo? stackOnGUI = AccessTools.Method(typeof(WindowStack), "WindowStackOnGUI");
        if (stackOnGUI != null)
            harmony.Patch(stackOnGUI, prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver), nameof(WindowStack_OnGUI_ModInput_Prefix)) { priority = Priority.First });
        foreach (Type type in ModInputBindings.RegisteredControlTypes) EnsureInputVirtual(type);
    }

    internal static void EnsureInputVirtual(Type type)
    {
        if (!_patched || !typeof(Gizmo).IsAssignableFrom(type)) return;
        MethodInfo? method = AccessTools.Method(type, nameof(Gizmo.ProcessInput), new[] { typeof(Event) });
        if (method != null && !method.IsAbstract && method.DeclaringType != typeof(Gizmo) && method.DeclaringType != typeof(Command))
            PatchInputVirtual(method, nameof(Gizmo_ProcessInput_ModInput_Prefix));
        MethodInfo? draw = AccessTools.Method(type, nameof(Gizmo.GizmoOnGUI),
            new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) });
        if (draw != null && !draw.IsAbstract && draw.DeclaringType != typeof(Gizmo) && draw.DeclaringType != typeof(Command))
            PatchInputVirtual(draw, nameof(Gizmo_GizmoOnGUI_ModInput_Prefix));
    }

    private static void PatchInputVirtual(MethodInfo method, string prefixName)
    {
        lock (CacheLock)
        {
            if (!InputVirtualHooks.Add(method) || _inputHarmony == null) return;
            try
            {
                _inputHarmony.Patch(method, prefix: new HarmonyMethod(typeof(UniversalGizmoInteractionObserver),
                    prefixName) { priority = Priority.First });
            }
            catch (Exception ex)
            {
                InputVirtualHooks.Remove(method);
                Log.Error("[RimCoop.Input] Shared declared-input hook failed for " + method.DeclaringType?.FullName + ": " + ex.Message);
            }
        }
    }

    private static void Root_OnGUI_ModInput_Prefix()
    {
        ModInputBindings.ProcessKeyboardShortcuts();
    }

    private static void WindowStack_OnGUI_ModInput_Prefix(WindowStack __instance)
    {
        if (ModInputBindings.ProcessKeyboardShortcuts()) return;
        ModInputBindings.ObserveWindowStack(__instance);
    }

    // Shared semantic boundary for self-drawn Gizmos. The visual callback is never
    // forwarded: only a complete semantic event reaches the existing selected-pawn relay.
    private static bool Gizmo_GizmoOnGUI_ModInput_Prefix(Gizmo __instance, Vector2 topLeft,
        float maxWidth, GizmoRenderParms parms, ref GizmoResult __result)
    {
        Event? evt = ModInputBindings.CurrentEvent;
        if (__instance is Command || !ModInputBindings.IsDeclaredBindingForGizmo(__instance.GetType())) return true;
        float width = __instance.GetWidth(maxWidth);
        ModInputBindings.ObserveGizmoDrawn(__instance, new Rect(topLeft.x, topLeft.y, width, width));
        if (!ModInputBindings.ObserveProcessInput(__instance, evt)) return true;
        __result = new GizmoResult(GizmoState.Clear);
        return false;
    }

    private static bool Gizmo_ProcessInput_ModInput_Prefix(Gizmo __instance, Event? __0)
    {
        if (__instance is not Command command) return !ModInputBindings.ObserveProcessInput(__instance, __0);
        return !ModInputBindings.IsDeclaredBindingForGizmo(command.GetType()) ||
            !ModInputBindings.ObserveProcessInput(command, __0);
    }

    private static bool Command_ProcessInput_ModInput_Prefix(Command __instance, Event? __0) =>
        !ModInputBindings.IsDeclaredBindingForGizmo(__instance.GetType()) ||
        !ModInputBindings.ObserveProcessInput(__instance, __0);

    internal static void InvalidatePendingDragBaseline()
    {
        _pendingDragBaseline = null;
        _pendingDragCapturedAtMs = 0;
        _pendingDragRemoteGen = 0;
        _pendingDragSawDrag = false;
    }

    private static void OnWindowAdded(Window win)
    {
        InvalidatePendingDragBaseline();
        ModInputBindings.ObserveWindowOpened();
        if (_gridDepth <= 0 || win is not FloatMenu menu || MirrorSyncRuntime.IsApplyingRemote)
            return;

        var options = FloatMenuOptionsRef(menu);
        if (options == null || options.Count == 0)
            return;

        var thingRefs = new List<(int MapId, int ThingId)>(4);
        var seen = new HashSet<(int, int)>();
        var activeThings = _activeGridBaseline?.Things;
        if (activeThings != null)
        {
            for (int i = 0; i < activeThings.Count && thingRefs.Count < MaxObservedThings; i++)
            {
                var t = activeThings[i].Thing;
                if (t != null && seen.Add((activeThings[i].MapId, t.thingIDNumber)))
                    thingRefs.Add((activeThings[i].MapId, t.thingIDNumber));
            }
        }
        var selected = Find.Selector?.SelectedObjectsListForReading;
        if (selected != null)
        {
            for (int i = 0; i < selected.Count && thingRefs.Count < MaxObservedThings; i++)
            {
                if (selected[i] is ThingWithComps twc && twc.Spawned && twc.Map != null &&
                    seen.Add((twc.Map.uniqueID, twc.thingIDNumber)))
                {
                    thingRefs.Add((twc.Map.uniqueID, twc.thingIDNumber));
                }
            }
        }

        var target = new GizmoDropdownTarget(thingRefs, CaptureGlobalComps: true);
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            if (opt == null) continue;
            DropdownTargetsByOption.Remove(opt);
            DropdownTargetsByOption.Add(opt, target);
        }
    }

    internal static void TagDropdownMenuForTest(FloatMenu menu, List<(int MapId, int ThingId)> things, bool captureGlobalComps = true)
    {
        var options = FloatMenuOptionsRef(menu);
        if (options == null) return;
        var target = new GizmoDropdownTarget(things, captureGlobalComps);
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            if (opt == null) continue;
            DropdownTargetsByOption.Remove(opt);
            DropdownTargetsByOption.Add(opt, target);
        }
    }

    internal static object? BeginDropdownOptionCapture(FloatMenuOption? option)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || option == null || option.Disabled) return null;
        if (CoopPresenceManager.IsLocalSpectator) return null;
        if (!DropdownTargetsByOption.TryGetValue(option, out var target)) return null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady) return null;

        var thingSnaps = new List<ThingSnapshot>(target.Things.Count);
        for (int i = 0; i < target.Things.Count; i++)
        {
            var (mapId, thingId) = target.Things[i];
            var map = ColonyStateSync.FindMap(mapId);
            if (map == null || ColonyStateSync.FindThingOnMap(map, thingId) is not ThingWithComps twc ||
                twc.Destroyed || !twc.Spawned || twc.Map == null)
                continue;
            bool isPawn = twc is Pawn;
            var comps = ExposableDiffSession.CaptureThingComps(twc, nonCoreOnly: isPawn);
            var hediffs = isPawn ? ExposableDiffSession.CapturePawnHediffs((Pawn)twc, nonCoreOnly: true) : null;
            var gearSlots = isPawn ? CapturePawnGearSlots((Pawn)twc) : null;
            if (comps.Count > 0 || (hediffs != null && hediffs.Count > 0) || (gearSlots != null && gearSlots.Count > 0) || isPawn)
                thingSnaps.Add(new ThingSnapshot(mapId, twc, comps, hediffs, gearSlots));
        }

        var globalSnaps = target.CaptureGlobalComps
            ? ExposableDiffSession.CaptureGlobalComps(Current.Game?.CurrentMap)
            : new List<ExposableDiffSession.GlobalCompSnap>(0);
        if (thingSnaps.Count == 0 && globalSnaps.Count == 0)
            return null;

        XmlCaptureCount++;
        return new InteractionBaseline(thingSnaps, globalSnaps);
    }

    internal static bool EndDropdownOptionCapture(object? stateObj)
    {
        if (stateObj is not InteractionBaseline baseline || MirrorSyncRuntime.IsApplyingRemote)
            return false;
        return FlushBaselineDiff(baseline, isClient: true);
    }

    internal static void ResetSessionTracking()
    {
        InvalidatePendingDragBaseline();
        UniversalGizmoSliderSync.ResetControlDrags();
        ObservedGizmosScratch.Clear();
        ModInputBindings.ResetSession();
        _activeGridBaseline = null;
        _gridDepth = 0;
    }

    internal enum GizmoControlFamily : byte
    {
        LocalOnlyDisplay = 0,
        StandardCommand = 1,
        SliderDrag = 2,
        StatefulMultiButtonCommand = 3,
        DirectOnGuiWriter = 4
    }

    internal static int XmlCaptureCount { get; private set; }
    internal static int SkippedStandardCommandCount { get; private set; }
    internal static long LastCapturedXmlBytes { get; private set; }

    internal static void ResetTelemetryForTest()
    {
        XmlCaptureCount = 0;
        SkippedStandardCommandCount = 0;
        LastCapturedXmlBytes = 0;
    }

    internal static GizmoControlFamily ClassifyGizmoControl(Gizmo? gizmo)
    {
        if (gizmo == null)
            return GizmoControlFamily.LocalOnlyDisplay;
        if (gizmo is Gizmo_Slider)
            return GizmoControlFamily.SliderDrag;
        if (gizmo is Command cmd)
        {
            if (IsStatefulModCommand(cmd) || HasInteractiveModGizmoOnGui(cmd))
                return GizmoControlFamily.StatefulMultiButtonCommand;
            if (UniversalIntentPatches.ShouldAllowLocalOnlyGizmo(cmd))
                return GizmoControlFamily.LocalOnlyDisplay;
            return GizmoControlFamily.StandardCommand;
        }
        return IsObservedDirectGizmo(gizmo)
            ? GizmoControlFamily.DirectOnGuiWriter
            : GizmoControlFamily.LocalOnlyDisplay;
    }

    internal static void ResetForTest()
    {
        ResetSessionTracking();
        ResetTelemetryForTest();
        TestGearTransferOverride = null;
        TestReconcileOverride = null;
        _patched = false;
        _inputHarmony = null;
        lock (CacheLock) InputVirtualHooks.Clear();
    }

    /// <summary>
    /// Returns true for direct non-core <see cref="Gizmo"/> subclasses that are neither
    /// <see cref="Command"/> nor <see cref="Gizmo_Slider"/>.
    /// </summary>
    internal static bool IsObservedDirectGizmo(Gizmo? gizmo)
    {
        if (gizmo == null || gizmo is Gizmo_Slider) return false;
        if (ModInputBindings.IsDeclaredBindingForGizmo(gizmo.GetType())) return true;
        if (gizmo is Command) return false;
        return ThingScribeSerializer.IsNonCoreModType(gizmo.GetType());
    }

    /// <summary>
    /// Generically identifies stateful non-core <see cref="Command"/> subclasses whose <c>GizmoOnGUI</c>
    /// writes click sub-control state to instance fields read by <c>ProcessInput</c>
    /// (e.g., sidearm bar / multi-button command gizmos).
    /// </summary>
    internal static bool IsStatefulModCommand(Command? cmd)
    {
        if (cmd == null ||
            cmd is Designator or Command_Ability or Command_Ritual or Command_SetPlantToGrow or Command_VerbTarget or Command_Target)
        {
            return false;
        }

        var type = cmd.GetType();
        // A semantic binding is observed only once; it never goes through the generic delta relay.
        if (ModInputBindings.IsDeclaredBindingForGizmo(type)) return true;
        if (!ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        // Registered commands have already completed a full semantic gesture.
        // Existing direct/stateful command analysis remains unchanged for other commands.

        lock (CacheLock)
        {
            if (StatefulCommandTypeCache.TryGetValue(type, out bool cached))
                return cached;
        }

        bool stateful = ClassifyStatefulModCommandType(type);
        lock (CacheLock)
        {
            StatefulCommandTypeCache[type] = stateful;
        }
        return stateful;
    }

    private static bool ClassifyStatefulModCommandType(Type type)
    {
        var onGui = AccessTools.Method(type, nameof(Gizmo.GizmoOnGUI), new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) });
        var processInput = AccessTools.Method(type, nameof(Gizmo.ProcessInput), new[] { typeof(Event) });
        if (onGui == null || processInput == null)
            return false;
        if (onGui.DeclaringType == null || !ThingScribeSerializer.IsNonCoreModType(onGui.DeclaringType))
            return false;
        if (processInput.DeclaringType == null || !ThingScribeSerializer.IsNonCoreModType(processInput.DeclaringType))
            return false;

        var writtenFields = CollectAccessedInstanceFields(type, onGui, OpCodes.Stfld);
        if (writtenFields.Count == 0)
            return false;

        var readFields = CollectAccessedInstanceFields(type, processInput, OpCodes.Ldfld);
        if (readFields.Count == 0)
            return false;

        foreach (var f in writtenFields)
        {
            if (readFields.Contains(f))
                return true;
        }
        return false;
    }

    private static HashSet<FieldInfo> CollectAccessedInstanceFields(Type rootType, MethodInfo entryMethod, OpCode targetOp)
    {
        var result = new HashSet<FieldInfo>();
        var visited = new HashSet<MethodBase>();
        var queue = new Queue<(MethodInfo Method, int Depth)>();
        visited.Add(entryMethod);
        queue.Enqueue((entryMethod, 0));

        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (method.GetMethodBody() == null) continue;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(method); }
            catch { continue; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if (ins.opcode == targetOp &&
                    ins.operand is FieldInfo fi &&
                    !fi.IsStatic &&
                    fi.DeclaringType != null &&
                    fi.DeclaringType.IsAssignableFrom(rootType) &&
                    ThingScribeSerializer.IsNonCoreModType(fi.DeclaringType))
                {
                    result.Add(fi);
                }
                else if (depth < 4 &&
                         (ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
                         ins.operand is MethodInfo helper &&
                         helper != method &&
                         helper.DeclaringType != null &&
                         helper.DeclaringType.IsAssignableFrom(rootType) &&
                         ThingScribeSerializer.IsNonCoreModType(helper.DeclaringType) &&
                         visited.Add(helper))
                {
                    queue.Enqueue((helper, depth + 1));
                }
            }
        }
        return result;
    }

    internal static bool IsIgnoredKeyDownCode(KeyCode code) =>
        code is KeyCode.None
            or KeyCode.W or KeyCode.A or KeyCode.S or KeyCode.D
            or KeyCode.Q or KeyCode.E
            or KeyCode.UpArrow or KeyCode.DownArrow or KeyCode.LeftArrow or KeyCode.RightArrow
            or KeyCode.Space
            or KeyCode.Alpha1 or KeyCode.Alpha2 or KeyCode.Alpha3 or KeyCode.Alpha4
            or KeyCode.Keypad1 or KeyCode.Keypad2 or KeyCode.Keypad3 or KeyCode.Keypad4
            or KeyCode.BackQuote or KeyCode.Tab or KeyCode.Escape
            or KeyCode.Return or KeyCode.KeypadEnter
            or KeyCode.LeftShift or KeyCode.RightShift
            or KeyCode.LeftControl or KeyCode.RightControl
            or KeyCode.LeftAlt or KeyCode.RightAlt
            or KeyCode.LeftCommand or KeyCode.RightCommand
            or KeyCode.Home or KeyCode.End or KeyCode.PageUp or KeyCode.PageDown
            or KeyCode.F1 or KeyCode.F2 or KeyCode.F3 or KeyCode.F4
            or KeyCode.F5 or KeyCode.F6 or KeyCode.F7 or KeyCode.F8
            or KeyCode.F9 or KeyCode.F10 or KeyCode.F11 or KeyCode.F12;

    internal static bool IsInteractiveEvent(Event? ev)
    {
        if (ev == null) return false;
        return ev.type switch
        {
            EventType.MouseDown or EventType.MouseUp or EventType.MouseDrag or EventType.ScrollWheel => true,
            EventType.KeyDown => !IsIgnoredKeyDownCode(ev.keyCode),
            _ => false
        };
    }

    private static bool HasOpenModalWindow()
    {
        if (Find.UIRoot == null) return false;
        var windows = Find.WindowStack?.Windows;
        if (windows == null) return false;
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w != null && (w.layer == WindowLayer.Dialog || w.absorbInputAroundWindow || w.forcePause))
                return true;
        }
        return false;
    }

    private static bool IsPendingDragValid(long nowMs) =>
        _pendingDragBaseline != null &&
        _pendingDragRemoteGen == MirrorSyncRuntime.RemoteApplyGeneration &&
        nowMs - _pendingDragCapturedAtMs <= PendingDragTtlMs &&
        nowMs >= _pendingDragCapturedAtMs;

    /// <summary>
    /// Generically identifies non-core <see cref="Command"/> subclasses whose overridden <c>GizmoOnGUI</c>
    /// handles input directly (e.g. right-click auto-cast toggles or corner mini-buttons via
    /// <see cref="Event.current"/>, <see cref="Widgets"/> buttons, or <see cref="Input"/>) without
    /// going through <c>ProcessInput</c>. Included only in <see cref="IsObservedGizmo"/> so left-clicks
    /// remain authoritative via <c>GizmoInvoke</c> on Host.
    /// </summary>
    internal static bool HasInteractiveModGizmoOnGui(Gizmo? gizmo)
    {
        if (gizmo is not Command || gizmo is Designator)
            return false;

        var type = gizmo.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type))
            return false;

        lock (CacheLock)
        {
            if (InteractiveModGizmoOnGuiCache.TryGetValue(type, out bool cached))
                return cached;
        }

        bool interactive = ClassifyInteractiveModGizmoOnGui(type);
        lock (CacheLock)
        {
            InteractiveModGizmoOnGuiCache[type] = interactive;
        }
        return interactive;
    }

    private static bool ClassifyInteractiveModGizmoOnGui(Type rootType)
    {
        var onGui = AccessTools.Method(rootType, nameof(Gizmo.GizmoOnGUI), new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) });
        if (onGui?.DeclaringType == null || !ThingScribeSerializer.IsNonCoreModType(onGui.DeclaringType))
            return false;

        var visited = new HashSet<MethodBase> { onGui };
        var queue = new Queue<(MethodInfo Method, int Depth)>();
        queue.Enqueue((onGui, 0));

        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (method.GetMethodBody() == null) continue;

            List<CodeInstruction> instructions;
            try { instructions = PatchProcessor.GetCurrentInstructions(method); }
            catch { continue; }

            for (int i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi)
                {
                    var decl = mi.DeclaringType;
                    if (decl == typeof(Event) && mi.Name == "get_current")
                        return true;
                    if (decl == typeof(Widgets) && mi.Name.StartsWith("Button", StringComparison.Ordinal))
                        return true;
                    if (decl == typeof(Input))
                        return true;

                    if (depth < 3 &&
                        mi != method &&
                        decl != null &&
                        decl.IsAssignableFrom(rootType) &&
                        ThingScribeSerializer.IsNonCoreModType(decl) &&
                        visited.Add(mi))
                    {
                        queue.Enqueue((mi, depth + 1));
                    }
                }
            }
        }
        return false;
    }

    internal static bool IsObservedGizmo(Gizmo? g) =>
        g != null && (IsObservedDirectGizmo(g) || (g is Command c && (IsStatefulModCommand(c) || HasInteractiveModGizmoOnGui(c))));

    internal static bool HasAnyObservedGizmo(IEnumerable<Gizmo>? gizmos)
    {
        if (gizmos == null) return false;
        if (gizmos is IList<Gizmo> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (IsObservedGizmo(list[i])) return true;
            }
            return false;
        }
        foreach (var g in gizmos)
        {
            if (IsObservedGizmo(g)) return true;
        }
        return false;
    }

    private static void CollectObservedGizmos(IEnumerable<Gizmo>? gizmos, List<Gizmo> target)
    {
        target.Clear();
        if (gizmos == null) return;
        if (gizmos is IList<Gizmo> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (IsObservedGizmo(list[i])) target.Add(list[i]);
            }
            return;
        }
        foreach (var g in gizmos)
        {
            if (IsObservedGizmo(g)) target.Add(g);
        }
    }

    private static bool MatchesKeyDownObservedGizmo(List<Gizmo> observedGizmos, KeyCode keyCode)
    {
        for (int i = 0; i < observedGizmos.Count; i++)
        {
            var g = observedGizmos[i];
            if (IsObservedDirectGizmo(g))
                return true;
            if (g is Command cmd && cmd.hotKey != null)
            {
                if (cmd.hotKey.MainKey == keyCode || cmd.hotKey.KeyDownEvent)
                    return true;
            }
        }
        return false;
    }

    private static void DrawGizmoGrid_Prefix(ref IEnumerable<Gizmo>? __0, out FrameState __state)
    {
        __state = default;
        TolerantMirrorScribePatches.ScrubNullGizmosInPlace(ref __0);
        if (_gridDepth > 0 || MirrorSyncRuntime.IsApplyingRemote)
            return;
        RuntimePresentation.AppendControls(ref __0);
        MirrorInteractionGuard.FilterClientGizmoGridBeforeDraw(ref __0);

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !ColonyStateSync.CanBroadcastFromHost) return;
        var ev = Event.current;
        __state.IsClient = isClient;
        if (__0 is IList<Gizmo> grid)
            __state.Controls = UniversalGizmoSliderSync.CaptureControls(grid, ev?.type);
        if (!isClient || !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
            !IsInteractiveEvent(ev))
            return;

        var evType = ev!.type;
        __state.EventType = evType;
        long nowMs = Environment.TickCount64;

        if (evType == EventType.MouseDown)
            InvalidatePendingDragBaseline();

        if (evType == EventType.MouseDrag)
        {
            if (IsPendingDragValid(nowMs))
            {
                // Real drag in progress: coalesce intermediate frames until MouseUp finalizes.
                _pendingDragSawDrag = true;
                _gridDepth++;
                __state.FromPendingDrag = true;
            }
            else
            {
                InvalidatePendingDragBaseline();
            }
            return;
        }

        if (evType == EventType.MouseUp)
        {
            if (_pendingDragSawDrag && IsPendingDragValid(nowMs))
            {
                var dragBaseline = _pendingDragBaseline;
                InvalidatePendingDragBaseline();
                _gridDepth++;
                __state.Baseline = dragBaseline;
                __state.FromPendingDrag = true;
                return;
            }
            // Non-drag MouseUp (e.g. standard IMGUI Widgets.Button* click): discard stale MouseDown
            // baseline so any Host sync arriving between MouseDown and MouseUp is never echoed back,
            // then fall through to spatial filter + fresh baseline capture.
            InvalidatePendingDragBaseline();
        }

        // Non-interactive IMGUI Layout/Repaint passes cannot begin or finish a semantic action.
        if (evType is EventType.Layout or EventType.Repaint)
            return;
        ModInputBindings.ObserveMapDraw();

        // Modal windows and box-selection state are not gameplay shortcuts.
        if (evType == EventType.KeyDown && HasOpenModalWindow())
            return;

        // Fast spatial filter for mouse events: skip clicks well above the gizmo bar.
        // Use screen-space UI.MousePositionOnUIInverted when available so mods wrapping DrawGizmoGrid
        // in BeginScrollView/BeginGroup cannot skew Event.current.mousePosition into false skips.
        if (evType is EventType.MouseDown or EventType.MouseUp or EventType.ScrollWheel)
        {
            float barHeight = GizmoGridDrawer.HeightDrawnRecently;
            if (barHeight > 0f && Verse.UI.screenHeight > 0)
            {
                float screenMouseY = Verse.UI.MousePositionOnUIInverted.y;
                if (screenMouseY <= 0f) screenMouseY = ev.mousePosition.y;
                if (screenMouseY < Verse.UI.screenHeight - Mathf.Max(barHeight, 260f) - 40f)
                    return;
            }
        }

        // Single-pass enumeration avoids double-iterating lazy IEnumerable<Gizmo> providers.
        CollectObservedGizmos(__0, ObservedGizmosScratch);
        if (ObservedGizmosScratch.Count == 0)
            return;

        if (evType == EventType.KeyDown && !MatchesKeyDownObservedGizmo(ObservedGizmosScratch, ev.keyCode))
        {
            ObservedGizmosScratch.Clear();
            return;
        }

        var baseline = CaptureBaseline(ObservedGizmosScratch);
        ObservedGizmosScratch.Clear();
        if (baseline == null)
            return;

        _activeGridBaseline = baseline;
        _gridDepth++;
        __state.Baseline = baseline;
    }

    private static Exception? DrawGizmoGrid_Finalizer(FrameState __state, Exception? __exception, bool __runOriginal)
    {
        if (__state.Baseline != null || __state.FromPendingDrag)
        {
            _gridDepth = Math.Max(0, _gridDepth - 1);
            if (_gridDepth == 0) _activeGridBaseline = null;
        }
        if (!__runOriginal || __exception != null || MirrorSyncRuntime.IsApplyingRemote)
            return TolerantMirrorScribePatches.SuppressMirrorRenderException_Finalizer(__exception);

        if (__state.Controls != null)
            UniversalGizmoSliderSync.CommitControls(__state.Controls, __state.IsClient);
        if (__state.Baseline == null) return null;
        bool emittedAny = FlushBaselineDiff(__state.Baseline, isClient: true);
        if (!emittedAny && __state.EventType == EventType.MouseDown && !__state.FromPendingDrag)
        {
            // No mutation occurred on MouseDown; retain tentative drag baseline with short TTL & remote-apply generation.
            _pendingDragBaseline = __state.Baseline;
            _pendingDragCapturedAtMs = Environment.TickCount64;
            _pendingDragRemoteGen = MirrorSyncRuntime.RemoteApplyGeneration;
            _pendingDragSawDrag = false;
        }
        return TolerantMirrorScribePatches.SuppressMirrorRenderException_Finalizer(__exception);
    }

    /// <summary>
    /// Captures a pre-execution baseline directly around a stateful <see cref="Command.ProcessInput"/>
    /// invocation when <see cref="DrawGizmoGrid_Prefix"/> did not already open an observation scope
    /// (e.g. non-mouse-event clicks, hotkeys, custom activators, or third-party command-bar wrappers).
    /// </summary>
    internal static object? BeginDirectCommandObservation(Command? cmd)
    {
        if (cmd == null || _gridDepth > 0 || MirrorSyncRuntime.IsApplyingRemote)
            return null;

        // T6-12c: Standard host-reconstructible commands travel exclusively via GizmoInvoke intent;
        // never open a duplicate XML observation scope for them unless they directly hold a non-core
        // GameComponent/WorldComponent instance whose diff cannot be reconstructed from GizmoInvoke alone.
        if (ClassifyGizmoControl(cmd) is not GizmoControlFamily.StatefulMultiButtonCommand &&
            !HasNonCoreGlobalComponentField(cmd))
        {
            SkippedStandardCommandCount++;
            return null;
        }

        InvalidatePendingDragBaseline();
        ObservedGizmosScratch.Clear();
        ObservedGizmosScratch.Add(cmd);
        var baseline = CaptureBaseline(ObservedGizmosScratch);
        ObservedGizmosScratch.Clear();
        if (baseline == null)
            return null;

        _activeGridBaseline = baseline;
        _gridDepth++;
        return baseline;
    }

    private static bool HasNonCoreGlobalComponentField(Command cmd)
    {
        for (Type? type = cmd.GetType(); type != null && type != typeof(Command) && type != typeof(Gizmo) && type != typeof(object); type = type.BaseType)
        {
            if (!ThingScribeSerializer.IsNonCoreModType(type))
                continue;
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsStatic || field.FieldType.IsPrimitive || field.FieldType == typeof(string))
                    continue;
                object? value = field.GetValue(cmd);
                if (value is GameComponent or WorldComponent &&
                    ThingScribeSerializer.IsNonCoreModType(value.GetType()))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool EndDirectCommandObservation(object? state)
    {
        if (state is not InteractionBaseline baseline)
            return false;

        _gridDepth = Math.Max(0, _gridDepth - 1);
        if (_gridDepth == 0)
            _activeGridBaseline = null;
        if (MirrorSyncRuntime.IsApplyingRemote)
            return false;

        return FlushBaselineDiff(baseline, isClient: true);
    }

    /// <summary>
    /// Offline test entry point: runs an interactive direct Gizmo or stateful Command click/drag
    /// inside the exact same snapshot + diff pipeline used by <see cref="DrawGizmoGrid_Prefix"/>.
    /// </summary>
    internal static bool RunObservedInteractionForTest(
        IEnumerable<Gizmo> gizmos,
        EventType eventType,
        Action interactionCallback,
        long? nowMsOverride = null,
        KeyCode keyCode = KeyCode.None)
    {
        var ev = new Event { type = eventType, keyCode = keyCode };
        if (!IsInteractiveEvent(ev))
        {
            interactionCallback();
            return false;
        }

        long nowMs = nowMsOverride ?? Environment.TickCount64;
        if (eventType == EventType.MouseDown)
            InvalidatePendingDragBaseline();

        if (eventType == EventType.MouseDrag)
        {
            if (IsPendingDragValid(nowMs))
                _pendingDragSawDrag = true;
            else
                InvalidatePendingDragBaseline();
            interactionCallback();
            return false;
        }

        InteractionBaseline? baseline;
        bool fromDrag = false;
        if (eventType == EventType.MouseUp && _pendingDragSawDrag && IsPendingDragValid(nowMs))
        {
            baseline = _pendingDragBaseline;
            InvalidatePendingDragBaseline();
            fromDrag = true;
        }
        else
        {
            if (eventType == EventType.MouseUp)
                InvalidatePendingDragBaseline();

            CollectObservedGizmos(gizmos, ObservedGizmosScratch);
            if (ObservedGizmosScratch.Count == 0 ||
                (eventType == EventType.KeyDown && !MatchesKeyDownObservedGizmo(ObservedGizmosScratch, keyCode)))
            {
                ObservedGizmosScratch.Clear();
                interactionCallback();
                return false;
            }
            baseline = CaptureBaseline(ObservedGizmosScratch);
            ObservedGizmosScratch.Clear();
        }

        _gridDepth++;
        try
        {
            interactionCallback();
        }
        finally
        {
            _gridDepth = Math.Max(0, _gridDepth - 1);
        }

        if (baseline == null) return false;
        bool emitted = FlushBaselineDiff(baseline, isClient: true);
        if (!emitted && eventType == EventType.MouseDown && !fromDrag)
        {
            _pendingDragBaseline = baseline;
            _pendingDragCapturedAtMs = nowMs;
            _pendingDragRemoteGen = MirrorSyncRuntime.RemoteApplyGeneration;
            _pendingDragSawDrag = false;
        }
        return emitted;
    }

    private static InteractionBaseline? CaptureBaseline(List<Gizmo> observedGizmos)
    {
        var seenThings = new HashSet<ThingWithComps>(ReferenceEqualityComparer.Instance);
        var thingSnaps = new List<ThingSnapshot>(4);
        var seenGlobals = new HashSet<IExposable>(ReferenceEqualityComparer.Instance);
        var globalSnaps = new List<ExposableDiffSession.GlobalCompSnap>(2);

        void AddThing(ThingWithComps? twc)
        {
            if (twc == null || twc.Destroyed || !twc.Spawned || twc.Map == null || thingSnaps.Count >= MaxObservedThings)
                return;
            if (!seenThings.Add(twc))
                return;
            bool isPawn = twc is Pawn;
            var comps = ExposableDiffSession.CaptureThingComps(twc, nonCoreOnly: isPawn);
            var hediffs = isPawn ? ExposableDiffSession.CapturePawnHediffs((Pawn)twc, nonCoreOnly: true) : null;
            var gearSlots = isPawn ? CapturePawnGearSlots((Pawn)twc) : null;
            if (comps.Count > 0 || (hediffs != null && hediffs.Count > 0) || (gearSlots != null && gearSlots.Count > 0) || isPawn)
            {
                thingSnaps.Add(new ThingSnapshot(twc.Map.uniqueID, twc, comps, hediffs, gearSlots));
            }
        }

        void AddGlobalComp(IExposable comp)
        {
            if (seenGlobals.Add(comp) && ExposableDiffSession.CaptureGlobalComponent(comp) is { } snap)
                globalSnaps.Add(snap);
        }

        void InspectGizmoFields(Gizmo g)
        {
            var fields = GetGizmoOwnerFields(g.GetType());
            for (int i = 0; i < fields.Length; i++)
            {
                object? val;
                try { val = fields[i].GetValue(g); }
                catch { continue; }
                if (val == null) continue;
                switch (val)
                {
                    case ThingWithComps twc:
                        AddThing(twc);
                        break;
                    case ThingComp tc when tc.parent != null:
                        AddThing(tc.parent);
                        break;
                    case Hediff h when h.pawn != null:
                        AddThing(h.pawn);
                        break;
                    case GameComponent or WorldComponent or MapComponent:
                        AddGlobalComp((IExposable)val);
                        break;
                }
            }
        }

        for (int i = 0; i < observedGizmos.Count; i++)
        {
            InspectGizmoFields(observedGizmos[i]);
        }

        var selected = (Current.Root_Play?.uiRoot as UIRoot_Play)?.mapUI?.selector?.SelectedObjectsListForReading;
        if (selected != null)
        {
            for (int i = 0; i < selected.Count && thingSnaps.Count < MaxObservedThings; i++)
            {
                if (selected[i] is ThingWithComps selTwc)
                    AddThing(selTwc);
            }
        }

        if (thingSnaps.Count == 0 && globalSnaps.Count == 0)
            return null;

        XmlCaptureCount++;
        return new InteractionBaseline(thingSnaps, globalSnaps);
    }

    private static bool FlushBaselineDiff(InteractionBaseline baseline, bool isClient)
    {
        bool anyEmitted = false;

        for (int i = 0; i < baseline.Things.Count; i++)
        {
            var snap = baseline.Things[i];
            var twc = snap.Thing;
            if (twc == null || twc.Destroyed || !twc.Spawned || twc.Map == null)
                continue;

            int beforeCount = CountAndFlushThingDiffs(snap, isClient);
            if (beforeCount > 0)
                anyEmitted = true;
        }

        for (int i = 0; i < baseline.GlobalComps.Count; i++)
        {
            var gc = baseline.GlobalComps[i];
            if (!gc.TryBuildEdit(out _, out string encoded)) continue;
            LastCapturedXmlBytes += encoded.Length * 2L;

            if (ColonyStateSync.EmitStateAction(
                    isClient,
                    gc.MapId,
                    ColonyStateActionKind.ModGlobalComponentScribe,
                    0,
                    gc.Scope,
                    gc.ShortName,
                    encoded))
            {
                anyEmitted = true;
            }
        }

        return anyEmitted;
    }

    private static int CountAndFlushThingDiffs(ThingSnapshot snap, bool isClient)
    {
        var twc = snap.Thing;
        bool isPawn = twc is Pawn;
        int emitted = ExposableDiffSession.FlushThingComponentEdits(snap.MapId, twc, snap.Comps, isClient,
            advanceBaseline: false, invalidatePawnInspect: true);

        if (isPawn && snap.Hediffs != null)
        {
            var pawn = (Pawn)twc;
            int beforeHediffs = snap.Hediffs.Count;
            var beforeXmls = new string[beforeHediffs];
            for (int i = 0; i < beforeHediffs; i++) beforeXmls[i] = snap.Hediffs[i].BeforeXml;

            ExposableDiffSession.FlushPawnHediffsDiff(
                snap.MapId,
                pawn,
                snap.Hediffs,
                isClient,
                advanceBaseline: true,
                detectAddedNonCoreHediffs: true);

            if (snap.Hediffs.Count != beforeHediffs)
            {
                emitted++;
            }
            else
            {
                for (int i = 0; i < beforeHediffs; i++)
                {
                    if (!string.Equals(beforeXmls[i], snap.Hediffs[i].BeforeXml, StringComparison.Ordinal))
                    {
                        emitted++;
                        break;
                    }
                }
            }
        }

        if (isPawn && snap.GearSlots is { Count: > 0 } beforeGear)
        {
            var pawn = (Pawn)twc;
            if (TryBuildPawnGearTransferPayload(pawn, beforeGear, out string encodedTransfers))
            {
                if (isClient)
                {
                    MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(pawn.thingIDNumber, 350);
                    MirrorSyncRuntime.ClientApplier.InvalidatePawnInspectXmlCache(pawn.thingIDNumber);
                }
                if (TestGearTransferOverride != null)
                {
                    TestGearTransferOverride(snap.MapId, pawn.thingIDNumber, encodedTransfers);
                }
                else
                {
                    ExecutePawnGearTransfer(snap.MapId, pawn.thingIDNumber, encodedTransfers);
                }
                emitted++;
            }
        }

        return emitted;
    }

    internal static Dictionary<int, PawnGearSlot>? CapturePawnGearSlots(Pawn? pawn)
    {
        if (pawn == null) return null;
        Dictionary<int, PawnGearSlot>? slots = null;

        var eqList = pawn.equipment?.AllEquipmentListForReading;
        if (eqList != null)
        {
            for (int i = 0; i < eqList.Count; i++)
            {
                var eq = eqList[i];
                if (eq != null && eq.thingIDNumber >= 0)
                {
                    slots ??= new Dictionary<int, PawnGearSlot>(8);
                    slots[eq.thingIDNumber] = PawnGearSlot.Equipment;
                }
            }
        }

        var inv = pawn.inventory?.innerContainer;
        if (inv != null)
        {
            for (int i = 0; i < inv.Count; i++)
            {
                var item = inv[i];
                if (item != null && item.thingIDNumber >= 0)
                {
                    slots ??= new Dictionary<int, PawnGearSlot>(8);
                    slots.TryAdd(item.thingIDNumber, PawnGearSlot.Inventory);
                }
            }
        }

        var apparel = pawn.apparel?.WornApparel;
        if (apparel != null)
        {
            for (int i = 0; i < apparel.Count; i++)
            {
                var app = apparel[i];
                if (app != null && app.thingIDNumber >= 0)
                {
                    slots ??= new Dictionary<int, PawnGearSlot>(8);
                    slots.TryAdd(app.thingIDNumber, PawnGearSlot.Apparel);
                }
            }
        }

        return slots ?? new Dictionary<int, PawnGearSlot>();
    }

    internal static bool TryBuildPawnGearTransferPayload(
        Pawn? pawn,
        Dictionary<int, PawnGearSlot> beforeGear,
        out string encodedTransfers)
    {
        encodedTransfers = string.Empty;
        if (pawn == null || beforeGear.Count == 0)
            return false;

        var afterGear = CapturePawnGearSlots(pawn);
        var sb = new System.Text.StringBuilder(64);
        int count = 0;
        foreach (var kv in beforeGear)
        {
            int thingId = kv.Key;
            PawnGearSlot beforeSlot = kv.Value;
            PawnGearSlot afterSlot;
            if (afterGear != null && afterGear.TryGetValue(thingId, out var currentSlot))
            {
                afterSlot = currentSlot;
            }
            else if (pawn.Map != null && EntityLookup.FindThingOnMap(pawn.Map, thingId) is { Spawned: true })
            {
                afterSlot = PawnGearSlot.Dropped;
            }
            else
            {
                continue;
            }

            if (afterSlot == beforeSlot)
                continue;

            if (count > 0) sb.Append(',');
            sb.Append(thingId).Append(':').Append((byte)afterSlot);
            count++;
            if (count >= 32)
                break;
        }

        if (count == 0)
            return false;

        encodedTransfers = sb.ToString();
        return true;
    }

    [RimCoopSync(RelayMode.HostOnly)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ExecutePawnGearTransfer(int mapId, int pawnId, string encodedTransfers)
    {
        TryExecutePawnGearTransfer(mapId, pawnId, encodedTransfers);
    }

    internal static bool TryExecutePawnGearTransfer(int mapId, int pawnId, string encodedTransfers)
    {
        if (string.IsNullOrWhiteSpace(encodedTransfers))
            return false;

        var map = EntityLookup.FindMap(mapId);
        if (map == null) return false;

        var pawn = EntityLookup.FindThingOnMap(map, pawnId) as Pawn;
        var playerFaction = Current.Game?.World?.factionManager?.OfPlayer;
        if (pawn == null || !pawn.Spawned || (playerFaction != null && pawn.Faction != playerFaction))
            return false;

        var moves = new List<(int ThingId, PawnGearSlot Dest)>(4);
        ReadOnlySpan<char> span = encodedTransfers.AsSpan();
        while (!span.IsEmpty && moves.Count < 32)
        {
            int comma = span.IndexOf(',');
            ReadOnlySpan<char> token = comma >= 0 ? span[..comma] : span;
            span = comma >= 0 ? span[(comma + 1)..] : ReadOnlySpan<char>.Empty;

            int colon = token.IndexOf(':');
            if (colon <= 0 || colon >= token.Length - 1) continue;
            if (!int.TryParse(token[..colon], out int tid) || tid < 0) continue;
            if (!byte.TryParse(token[(colon + 1)..], out byte rawSlot) || rawSlot > (byte)PawnGearSlot.Dropped) continue;
            moves.Add((tid, (PawnGearSlot)rawSlot));
        }
        if (moves.Count == 0) return false;

        void ReconcileClientPawn()
        {
            if (TestReconcileOverride != null)
            {
                TestReconcileOverride(map, pawn);
                return;
            }
            if (Current.ProgramState == ProgramState.Playing)
            {
                HostSyncPublisher.PublishPawnCorrection(map, pawn, onlyPeer: null);
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, map);
            }
        }

        // Valid player-pawn request rejected because pawn is dead/downed: reconcile Client back to Host truth.
        if (pawn.health?.Dead == true || pawn.health?.Downed == true)
        {
            ReconcileClientPawn();
            return false;
        }

        bool anyChanged = false;
        var hostBefore = CapturePawnGearSlots(pawn);

        // Phase 1: Stow / Unequip / Drop first so Equipment/Apparel slots are vacated cleanly before equipping.
        for (int i = 0; i < moves.Count; i++)
        {
            var (tid, dest) = moves[i];
            if (dest is not (PawnGearSlot.Inventory or PawnGearSlot.Dropped))
                continue;
            if (!TryLocatePawnOwnedThing(pawn, tid, out var thing, out var srcSlot) || srcSlot == dest)
                continue;

            try
            {
                if (dest == PawnGearSlot.Inventory && pawn.inventory?.innerContainer != null)
                {
                    if (srcSlot == PawnGearSlot.Equipment && thing is ThingWithComps eq && pawn.equipment != null)
                    {
                        if (pawn.equipment.TryTransferEquipmentToContainer(eq, pawn.inventory.innerContainer))
                            anyChanged = true;
                    }
                    else if (srcSlot == PawnGearSlot.Apparel && thing is Apparel app && pawn.apparel != null)
                    {
                        pawn.apparel.Remove(app);
                        if (pawn.inventory.innerContainer.TryAddOrTransfer(app, canMergeWithExistingStacks: false))
                        {
                            anyChanged = true;
                        }
                        else if (!pawn.inventory.innerContainer.Contains(app) &&
                                 !pawn.apparel.Contains(app) &&
                                 !app.Destroyed &&
                                 app.holdingOwner == null)
                        {
                            pawn.apparel.Wear(app, dropReplacedApparel: false);
                        }
                    }
                }
                else if (dest == PawnGearSlot.Dropped)
                {
                    if (srcSlot == PawnGearSlot.Equipment && thing is ThingWithComps eq && pawn.equipment != null)
                    {
                        if (pawn.equipment.TryDropEquipment(eq, out _, pawn.Position, forbid: false))
                            anyChanged = true;
                    }
                    else if (srcSlot == PawnGearSlot.Apparel && thing is Apparel app && pawn.apparel != null)
                    {
                        if (pawn.apparel.TryDrop(app, out _, pawn.Position, forbid: false))
                            anyChanged = true;
                    }
                    else if (srcSlot == PawnGearSlot.Inventory && pawn.inventory?.innerContainer != null)
                    {
                        if (pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, map, ThingPlaceMode.Near, out _))
                            anyChanged = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimCoop.Commands] PawnGearTransfer phase 1 failed for pawn {pawnId} thing {tid}: {ex.Message}");
                if (dest == PawnGearSlot.Inventory && srcSlot == PawnGearSlot.Apparel &&
                    thing is Apparel lostApp && pawn.apparel != null &&
                    !pawn.apparel.Contains(lostApp) &&
                    pawn.inventory?.innerContainer?.Contains(lostApp) != true &&
                    !lostApp.Destroyed && lostApp.holdingOwner == null)
                {
                    try { pawn.apparel.Wear(lostApp, dropReplacedApparel: false); } catch { }
                }
            }
        }

        // Phase 2: Equip / Wear incoming items from Pawn's own inventory with strict pre-checks and rollback.
        for (int i = 0; i < moves.Count; i++)
        {
            var (tid, dest) = moves[i];
            if (dest is not (PawnGearSlot.Equipment or PawnGearSlot.Apparel))
                continue;
            if (!TryLocatePawnOwnedThing(pawn, tid, out var thing, out var srcSlot) || srcSlot == dest)
                continue;

            if (dest == PawnGearSlot.Equipment && srcSlot == PawnGearSlot.Inventory &&
                thing is ThingWithComps eq && pawn.equipment != null && pawn.inventory?.innerContainer != null)
            {
                // Pre-validate equippability BEFORE touching pawn.equipment so AddEquipment cannot insert
                // a non-equippable item and throw NRE inside Notify_EquipmentAdded.
                if (eq.stackCount != 1 ||
                    eq.def == null ||
                    eq.def.equipmentType == EquipmentType.None ||
                    eq.TryGetComp<CompEquippable>() == null)
                {
                    continue;
                }

                try
                {
                    if (eq.def.equipmentType == EquipmentType.Primary &&
                        pawn.equipment.Primary is { } curPrimary &&
                        !ReferenceEquals(curPrimary, eq))
                    {
                        if (!pawn.equipment.TryTransferEquipmentToContainer(curPrimary, pawn.inventory.innerContainer))
                            continue;
                    }

                    if (!pawn.inventory.innerContainer.Remove(eq))
                        continue;

                    pawn.equipment.AddEquipment(eq);
                    if (pawn.equipment.Contains(eq))
                    {
                        anyChanged = true;
                    }
                    else
                    {
                        TryRestoreToInventory(pawn, eq);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Commands] PawnGearTransfer phase 2 equip failed for pawn {pawnId} thing {tid}: {ex.Message}");
                    if (pawn.equipment.Contains(eq))
                    {
                        anyChanged = true;
                    }
                    else
                    {
                        TryRestoreToInventory(pawn, eq);
                    }
                }
            }
            else if (dest == PawnGearSlot.Apparel && srcSlot == PawnGearSlot.Inventory &&
                     thing is Apparel app && pawn.apparel != null && pawn.inventory?.innerContainer != null)
            {
                try
                {
                    if (!pawn.inventory.innerContainer.Remove(app))
                        continue;

                    pawn.apparel.Wear(app, dropReplacedApparel: true);
                    if (pawn.apparel.Contains(app))
                    {
                        anyChanged = true;
                    }
                    else
                    {
                        TryRestoreToInventory(pawn, app);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Commands] PawnGearTransfer phase 2 wear failed for pawn {pawnId} thing {tid}: {ex.Message}");
                    if (pawn.apparel.Contains(app))
                    {
                        anyChanged = true;
                    }
                    else
                    {
                        TryRestoreToInventory(pawn, app);
                    }
                }
            }
        }

        if (!anyChanged && hostBefore != null && TryBuildPawnGearTransferPayload(pawn, hostBefore, out _))
        {
            anyChanged = true;
        }

        // Always reconcile a valid player pawn back to Client (even when !anyChanged, because Client's
        // local observed gizmo already mutated Client equipment/inventory/comps before this RPC).
        ReconcileClientPawn();

        return anyChanged;
    }

    private static void TryRestoreToInventory(Pawn pawn, Thing item)
    {
        try
        {
            if (item == null || item.Destroyed || item.holdingOwner != null)
                return;
            var inv = pawn.inventory?.innerContainer;
            if (inv != null && !inv.Contains(item))
                inv.TryAddOrTransfer(item, canMergeWithExistingStacks: false);
        }
        catch
        {
        }
    }

    private static bool TryLocatePawnOwnedThing(Pawn pawn, int thingId, out Thing thing, out PawnGearSlot slot)
    {
        var eqList = pawn.equipment?.AllEquipmentListForReading;
        if (eqList != null)
        {
            for (int i = 0; i < eqList.Count; i++)
            {
                if (eqList[i]?.thingIDNumber == thingId)
                {
                    thing = eqList[i];
                    slot = PawnGearSlot.Equipment;
                    return true;
                }
            }
        }

        var inv = pawn.inventory?.innerContainer;
        if (inv != null)
        {
            for (int i = 0; i < inv.Count; i++)
            {
                if (inv[i]?.thingIDNumber == thingId)
                {
                    thing = inv[i];
                    slot = PawnGearSlot.Inventory;
                    return true;
                }
            }
        }

        var apparel = pawn.apparel?.WornApparel;
        if (apparel != null)
        {
            for (int i = 0; i < apparel.Count; i++)
            {
                if (apparel[i]?.thingIDNumber == thingId)
                {
                    thing = apparel[i];
                    slot = PawnGearSlot.Apparel;
                    return true;
                }
            }
        }

        thing = null!;
        slot = PawnGearSlot.Inventory;
        return false;
    }

    private static FieldInfo[] GetGizmoOwnerFields(Type gizmoType)
    {
        lock (CacheLock)
        {
            if (GizmoOwnerFieldsCache.TryGetValue(gizmoType, out var cached))
                return cached;
        }

        var list = new List<FieldInfo>();
        for (Type? t = gizmoType; t != null && t != typeof(Gizmo) && t != typeof(object); t = t.BaseType)
        {
            var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
            {
                var ft = declared[i].FieldType;
                if (typeof(ThingWithComps).IsAssignableFrom(ft) ||
                    typeof(ThingComp).IsAssignableFrom(ft) ||
                    typeof(Hediff).IsAssignableFrom(ft) ||
                    typeof(GameComponent).IsAssignableFrom(ft) ||
                    typeof(WorldComponent).IsAssignableFrom(ft) ||
                    typeof(MapComponent).IsAssignableFrom(ft))
                {
                    list.Add(declared[i]);
                }
            }
        }

        var arr = list.ToArray();
        lock (CacheLock)
        {
            GizmoOwnerFieldsCache[gizmoType] = arr;
        }
        return arr;
    }
}
