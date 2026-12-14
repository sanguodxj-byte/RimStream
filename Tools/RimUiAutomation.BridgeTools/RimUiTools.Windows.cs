using System.Collections;
using System.Globalization;
using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/list_windows",
        Description = "List all open windows on Find.WindowStack with index, type, layer, rect, and rich summary for dialogs (Slider, MessageBox, NodeTree, FloatMenu, Rename, AutoSlaughter, Caravan/Transporter/Portal, Ritual, MainTab).",
        ResultDescription = "{ count, windows }")]
    public Task<object> ListWindows(IRimBridgeContext ctx, CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var list = Find.WindowStack?.Windows;
            if (list == null)
                return new { count = 0, windows = Array.Empty<object>() };

            var items = new List<object>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var w = list[i];
                if (w == null || IsInternalDriverWindow(w)) continue;
                items.Add(DescribeWindow(i, w));
            }
            return new { count = items.Count, windows = items };
        }, cancellationToken);

    [Tool("rimui/close_window",
        Description = "Close an open window on Find.WindowStack by index or typeName, or trigger its accept/cancel key handler.",
        ResultDescription = "{ closed, type, remainingCount }")]
    public Task<object> CloseWindow(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Zero-based window index from rimui/list_windows (-1 to match by typeName or topmost).", Required = false)]
        int index = -1,
        [ToolParameter(Description = "Optional window type substring match (e.g. Dialog_Slider, Dialog_AutoSlaughter).", Required = false)]
        string? typeName = null,
        [ToolParameter(Description = "Action: 'remove' (default TryRemove), 'accept' (OnAcceptKeyPressed), or 'cancel' (OnCancelKeyPressed).", Required = false)]
        string action = "remove",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var ws = Find.WindowStack;
            if (ws == null) return new { closed = false, error = "Find.WindowStack is null." };

            Window? target = ResolveWindow(ws, index, typeName);
            if (target == null)
                return new { closed = false, error = "No matching window open.", remainingCount = CountVisibleWindows(ws) };

            string tName = target.GetType().FullName ?? target.GetType().Name;
            switch (action?.Trim().ToLowerInvariant())
            {
                case "accept":
                    target.OnAcceptKeyPressed();
                    if (ws.IsOpen(target)) ws.TryRemove(target, doCloseSound: false);
                    break;
                case "cancel":
                    target.OnCancelKeyPressed();
                    if (ws.IsOpen(target)) ws.TryRemove(target, doCloseSound: false);
                    break;
                default:
                    ws.TryRemove(target, doCloseSound: false);
                    break;
            }

            return new
            {
                closed = !ws.IsOpen(target),
                type = tName,
                remainingCount = CountVisibleWindows(ws)
            };
        }, cancellationToken);

    [Tool("rimui/assert_window_clean",
        Description = "Check that Find.WindowStack has no leaked modal dialogs (ideal for asserting Host screen stays clean during Client G2 remote prompts).",
        ResultDescription = "{ clean, dialogCount, dialogs }")]
    public Task<object> AssertWindowClean(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Exclude MainTabWindow subclasses (default true).", Required = false)]
        bool ignoreMainTabs = true,
        [ToolParameter(Description = "Exclude ImmediateWindow subclasses (default true).", Required = false)]
        bool ignoreImmediate = true,
        [ToolParameter(Description = "Optional comma-separated window type substrings to ignore.", Required = false)]
        string? ignoreTypeSubstrings = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var list = Find.WindowStack?.Windows;
            if (list == null)
                return new { clean = true, dialogCount = 0, dialogs = Array.Empty<object>() };

            var extraIgnores = string.IsNullOrWhiteSpace(ignoreTypeSubstrings)
                ? Array.Empty<string>()
                : ignoreTypeSubstrings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var dialogs = new List<object>();
            for (int i = 0; i < list.Count; i++)
            {
                var w = list[i];
                if (w == null || IsInternalDriverWindow(w)) continue;
                if (ignoreMainTabs && w is MainTabWindow) continue;
                if (ignoreImmediate && w is ImmediateWindow) continue;

                string full = w.GetType().FullName ?? w.GetType().Name;
                bool ignored = false;
                for (int k = 0; k < extraIgnores.Length; k++)
                {
                    if (full.Contains(extraIgnores[k], StringComparison.OrdinalIgnoreCase))
                    {
                        ignored = true;
                        break;
                    }
                }
                if (ignored) continue;

                dialogs.Add(DescribeWindow(i, w));
            }

            return new
            {
                clean = dialogs.Count == 0,
                dialogCount = dialogs.Count,
                dialogs
            };
        }, cancellationToken);

    [Tool("rimui/interact_message_box",
        Description = "Inspect an open Dialog_MessageBox or click button A / B / C / accept / cancel.",
        ResultDescription = "{ ok, title, text, buttons, actionExecuted }")]
    public Task<object> InteractMessageBox(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' (default), 'A', 'B', 'C', 'accept', or 'cancel'.", Required = false)]
        string action = "inspect",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var box = FindOpenWindow<Dialog_MessageBox>();
            if (box == null) return new { ok = false, error = "No Dialog_MessageBox is open." };

            string title = box.title ?? string.Empty;
            string body = box.text.Resolve();
            var buttons = new { A = box.buttonAText, B = box.buttonBText, C = box.buttonCText };
            string mode = action?.Trim().ToLowerInvariant() ?? "inspect";

            if (mode == "inspect")
                return (object)new { ok = true, title, text = body, buttons, actionExecuted = "inspect" };

            switch (mode)
            {
                case "a":
                    box.Close(doCloseSound: false);
                    box.buttonAAction?.Invoke();
                    break;
                case "b":
                    box.Close(doCloseSound: false);
                    box.buttonBAction?.Invoke();
                    break;
                case "c":
                    if (box.buttonCClose) box.Close(doCloseSound: false);
                    box.buttonCAction?.Invoke();
                    break;
                case "accept":
                    box.Close(doCloseSound: false);
                    (box.acceptAction ?? box.buttonAAction)?.Invoke();
                    break;
                case "cancel":
                    box.Close(doCloseSound: false);
                    (box.cancelAction ?? box.buttonBAction)?.Invoke();
                    break;
                default:
                    return new { ok = false, error = $"Unknown action '{action}'. Use inspect|A|B|C|accept|cancel." };
            }

            return new { ok = true, title, text = body, buttons, actionExecuted = mode };
        }, cancellationToken);

    [Tool("rimui/interact_node_tree",
        Description = "Inspect an open Dialog_NodeTree (e.g. comms, event choices, custom mod dialogs) or activate optionIndex.",
        ResultDescription = "{ ok, title, text, optionCount, options, clickedOption }")]
    public Task<object> InteractNodeTree(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Option index to click (-1 to inspect only).", Required = false)]
        int optionIndex = -1,
        [ToolParameter(Description = "Close dialog via Cancel/TryRemove instead of clicking an option.", Required = false)]
        bool cancel = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var dlg = FindOpenWindow<Dialog_NodeTree>();
            if (dlg == null) return new { ok = false, error = "No Dialog_NodeTree is open." };

            string title = RimUiReflection.NodeTreeTitle?.GetValue(dlg) as string ?? string.Empty;
            var node = RimUiReflection.NodeTreeCurNode?.GetValue(dlg) as DiaNode;
            if (node == null) return new { ok = false, error = "Dialog_NodeTree curNode is null." };

            string nodeText = node.text.Resolve();
            var opts = new List<object>(node.options.Count);
            for (int i = 0; i < node.options.Count; i++)
            {
                var o = node.options[i];
                string optText = RimUiReflection.DiaOptionText?.GetValue(o) as string ?? "";
                opts.Add(new
                {
                    index = i,
                    text = optText,
                    disabled = o.disabled,
                    disabledReason = o.disabledReason ?? string.Empty,
                    resolveTree = o.resolveTree
                });
            }

            if (cancel)
            {
                Find.WindowStack?.TryRemove(dlg, doCloseSound: false);
                return new { ok = true, title, text = nodeText, optionCount = opts.Count, options = opts, clickedOption = "cancelled" };
            }

            if (optionIndex < 0)
                return (object)new { ok = true, title, text = nodeText, optionCount = opts.Count, options = opts, clickedOption = (string?)null };

            if (optionIndex >= node.options.Count)
                return new { ok = false, error = $"optionIndex {optionIndex} out of range (0..{node.options.Count - 1}).", options = opts };

            var chosen = node.options[optionIndex];
            string chosenText = RimUiReflection.DiaOptionText?.GetValue(chosen) as string ?? "";
            if (chosen.disabled)
                return new { ok = false, error = $"Option '{chosenText}' is disabled: {chosen.disabledReason}", options = opts };

            RimUiReflection.DiaOptionActivate?.Invoke(chosen, null);
            return new
            {
                ok = true,
                title,
                text = nodeText,
                optionCount = opts.Count,
                options = opts,
                clickedOption = chosenText,
                dialogStillOpen = Find.WindowStack?.IsOpen(dlg) ?? false
            };
        }, cancellationToken);

    [Tool("rimui/open_bound_window",
        Description = "Instantiate and open any loaded vanilla or Mod Window subclass on Find.WindowStack, automatically binding (), (Pawn), (Thing), (ThingComp), (Faction), (WorldObject), or (Map) constructors (e.g. PersonaEditorWindow(Pawn), Dialog_ModifyFaction(Faction), Dialog_MilianHairStyleConfig(Pawn)).",
        ResultDescription = "{ ok, reused, constructor, window }")]
    public Task<object> OpenBoundWindow(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Full or short Window class name (e.g. 'PersonaEditorWindow', 'RimTalk.UI.PersonaEditorWindow', 'Dialog_ModifyFaction').", Required = true)]
        string typeName,
        [ToolParameter(Description = "Optional Thing/Pawn thingIDNumber to bind (-1 uses currently selected Thing/Pawn or first colonist).", Required = false)]
        int thingId = -1,
        [ToolParameter(Description = "Optional Faction defName or Name substring to bind.", Required = false)]
        string? factionNameOrDef = null,
        [ToolParameter(Description = "Optional Faction loadID to bind (-1 uses player faction fallback).", Required = false)]
        int factionLoadId = -1,
        [ToolParameter(Description = "If a matching window is already open, return it without opening a duplicate (default true).", Required = false)]
        bool reuseIfOpen = true,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var ws = Find.WindowStack;
            if (ws == null) return new { ok = false, error = "Find.WindowStack is null." };

            var winType = ResolveWindowType(typeName);
            if (winType == null)
                return new { ok = false, error = $"Window type '{typeName}' not found in loaded assemblies." };

            if (reuseIfOpen)
            {
                var existing = ResolveWindow(ws, -1, winType.FullName ?? winType.Name);
                if (existing != null && winType.IsInstanceOfType(existing))
                {
                    return new
                    {
                        ok = true,
                        reused = true,
                        constructor = "existing",
                        window = DescribeWindow(ws.Windows.IndexOf(existing), existing)
                    };
                }
            }

            var contextArgs = CollectWindowContextArguments(ResolveMap(), thingId, factionNameOrDef, factionLoadId);
            var ctor = SelectBestWindowConstructor(winType, contextArgs, out var boundArgs);
            if (ctor == null || boundArgs == null)
            {
                return new
                {
                    ok = false,
                    error = $"No compatible constructor found on {winType.FullName} for available context ({string.Join(", ", contextArgs.Select(a => a.GetType().Name))})."
                };
            }

            Window created;
            try
            {
                created = (Window)ctor.Invoke(boundArgs);
            }
            catch (Exception ex)
            {
                return new { ok = false, error = $"Constructor {winType.Name} threw: {ex.InnerException?.Message ?? ex.Message}" };
            }

            ws.Add(created);
            string ctorSig = $"{winType.Name}({string.Join(", ", ctor.GetParameters().Select(p => p.ParameterType.Name))})";
            return new
            {
                ok = true,
                reused = false,
                constructor = ctorSig,
                window = DescribeWindow(ws.Windows.IndexOf(created), created)
            };
        }, cancellationToken);

    [Tool("rimui/interact_custom_window_gui",
        Description = "Inspect fields/methods of any open custom Mod Window, synthesize an OnGUI hover+click (Repaint -> MouseDown -> MouseUp) at window-relative or screen coordinates, or mutate/invoke a Window member inside a real OnGUI frame.",
        ResultDescription = "{ ok, action, window, result }")]
    public Task<object> InteractCustomWindowGui(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Zero-based window index (-1 to match by typeName or topmost).", Required = false)]
        int index = -1,
        [ToolParameter(Description = "Optional window type substring match (e.g. Dialog_PlantBrowser, Dialog_SelectFaction, Window_PointsShop).", Required = false)]
        string? typeName = null,
        [ToolParameter(Description = "Action: 'inspect' (default), 'hover_click', 'set_field', or 'invoke_method'.", Required = false)]
        string action = "inspect",
        [ToolParameter(Description = "X coordinate for 'hover_click' (relative to windowRect when relativeToWindow=true).", Required = false)]
        float x = 0f,
        [ToolParameter(Description = "Y coordinate for 'hover_click' (relative to windowRect when relativeToWindow=true).", Required = false)]
        float y = 0f,
        [ToolParameter(Description = "Interpret (x, y) relative to target windowRect top-left (default true).", Required = false)]
        bool relativeToWindow = true,
        [ToolParameter(Description = "Field, property, or method name for 'set_field' / 'invoke_method'.", Required = false)]
        string? memberName = null,
        [ToolParameter(Description = "String-encoded value or single argument for 'set_field' / 'invoke_method' (supports bool, int, float, string, enum, #RRGGBB color).", Required = false)]
        string? value = null,
        CancellationToken cancellationToken = default) =>
        RunOnGuiFrameAsync(ctx, () =>
        {
            var ws = Find.WindowStack;
            if (ws == null) return new { ok = false, error = "Find.WindowStack is null." };

            var target = ResolveWindow(ws, index, typeName);
            if (target == null)
                return new { ok = false, error = $"No matching window open (index={index}, typeName='{typeName}')." };

            string mode = (action ?? "inspect").Trim().ToLowerInvariant();
            int winIdx = ws.Windows.IndexOf(target);

            if (mode == "inspect")
            {
                return new
                {
                    ok = true,
                    action = mode,
                    window = DescribeWindow(winIdx, target),
                    fields = InspectWindowFields(target),
                    methods = InspectWindowMethods(target.GetType())
                };
            }

            if (mode == "hover_click")
            {
                Vector2 screenPt = relativeToWindow
                    ? new Vector2(target.windowRect.x + x, target.windowRect.y + y)
                    : new Vector2(x, y);

                var ev = Event.current;
                if (ev == null)
                    return new { ok = false, error = "Event.current is null outside OnGUI." };

                var prevType = ev.type;
                var prevPos = ev.mousePosition;
                int prevBtn = ev.button;
                int prevClicks = ev.clickCount;
                try
                {
                    // Invoke Window.InnerWindowOnGUI synchronously inside Widgets.BeginGroup(target.windowRect)
                    // so IMGUI coordinates match GUI.Window local space and UniversalWindowSideEffectRelay's
                    // InnerWindowOnGUI Prefix/Finalizer (ARCH-U20b) executes identically to real player input.
                    InvokeInnerWindowOnGuiAtScreenPoint(target, screenPt, EventType.Repaint, clickCount: 0);

                    if (ws.IsOpen(target))
                        InvokeInnerWindowOnGuiAtScreenPoint(target, screenPt, EventType.MouseDown, clickCount: 1);

                    if (ws.IsOpen(target))
                        InvokeInnerWindowOnGuiAtScreenPoint(target, screenPt, EventType.MouseUp, clickCount: 1);
                }
                finally
                {
                    ev.type = prevType;
                    ev.mousePosition = prevPos;
                    ev.button = prevBtn;
                    ev.clickCount = prevClicks;
                }

                return new
                {
                    ok = true,
                    action = mode,
                    screenX = screenPt.x,
                    screenY = screenPt.y,
                    stillOpen = ws.IsOpen(target),
                    window = DescribeWindow(ws.Windows.IndexOf(target), target)
                };
            }

            if (mode == "set_field")
            {
                if (string.IsNullOrWhiteSpace(memberName))
                    return new { ok = false, error = "memberName is required for set_field." };

                var f = RimUiReflection.FindFieldInHierarchy(target.GetType(), memberName);
                if (f != null)
                {
                    if (!TryResolveWindowArgument(target, value, f.FieldType, out var parsed))
                        return new { ok = false, error = $"Cannot convert '{value}' to field type {f.FieldType.Name}." };
                    object? before = f.GetValue(target);
                    f.SetValue(target, parsed);
                    return new { ok = true, action = mode, member = f.Name, before = FormatMemberValue(before), after = FormatMemberValue(f.GetValue(target)) };
                }

                var prop = target.GetType().GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.CanWrite)
                {
                    if (!TryResolveWindowArgument(target, value, prop.PropertyType, out var parsed))
                        return new { ok = false, error = $"Cannot convert '{value}' to property type {prop.PropertyType.Name}." };
                    object? before = prop.CanRead ? prop.GetValue(target) : null;
                    prop.SetValue(target, parsed);
                    object? after = prop.CanRead ? prop.GetValue(target) : parsed;
                    return new { ok = true, action = mode, member = prop.Name, before = FormatMemberValue(before), after = FormatMemberValue(after) };
                }

                return new { ok = false, error = $"Writable field or property '{memberName}' not found on {target.GetType().FullName}." };
            }

            if (mode == "invoke_method")
            {
                if (string.IsNullOrWhiteSpace(memberName))
                    return new { ok = false, error = "memberName is required for invoke_method." };

                if (!TryBindWindowMethodCall(target, memberName, value, out var matched, out var callArgs) ||
                    matched == null || callArgs == null)
                {
                    return new { ok = false, error = $"Compatible method '{memberName}' for value '{value}' not found on {target.GetType().FullName}." };
                }
                object? ret = matched.Invoke(target, callArgs);
                return new
                {
                    ok = true,
                    action = mode,
                    method = matched.Name,
                    returnValue = FormatMemberValue(ret),
                    stillOpen = ws.IsOpen(target)
                };
            }

            return new { ok = false, error = $"Unsupported action '{action}'. Expected inspect, hover_click, set_field, or invoke_method." };
        }, cancellationToken);


    private static readonly MethodInfo? WindowInnerOnGuiMethod =
        typeof(Window).GetMethod("InnerWindowOnGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
    private static readonly PropertyInfo? WindowMarginProp =
        typeof(Window).GetProperty("Margin", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static void InvokeInnerWindowOnGuiAtScreenPoint(Window target, Vector2 screenPt, EventType phase, int clickCount)
    {
        var ev = Event.current;
        if (ev == null) return;

        ev.mousePosition = screenPt;
        ev.button = 0;
        ev.clickCount = clickCount;
        ev.type = phase;

        if (WindowInnerOnGuiMethod != null)
        {
            Widgets.BeginGroup(target.windowRect);
            try
            {
                WindowInnerOnGuiMethod.Invoke(target, new object[] { target.ID });
            }
            finally
            {
                Widgets.EndGroup();
            }
        }
        else
        {
            float margin = WindowMarginProp?.GetValue(target) is float m ? m : 18f;
            Rect contentRect = new(
                target.windowRect.x + margin,
                target.windowRect.y + margin,
                Mathf.Max(0f, target.windowRect.width - margin * 2f),
                Mathf.Max(0f, target.windowRect.height - margin * 2f));
            Widgets.BeginGroup(contentRect);
            try
            {
                target.DoWindowContents(new Rect(0f, 0f, contentRect.width, contentRect.height));
            }
            finally
            {
                Widgets.EndGroup();
            }
        }
    }

    public static bool TryBindWindowMethodCall(
        Window target,
        string methodName,
        string? rawValue,
        out MethodInfo? matched,
        out object?[]? callArgs)
    {
        ArgumentNullException.ThrowIfNull(target);
        matched = null;
        callArgs = null;

        for (Type? t = target.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            var methods = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal)) continue;
                var ps = m.GetParameters();

                if (ps.Length == 0 && string.IsNullOrEmpty(rawValue))
                {
                    matched = m;
                    callArgs = Array.Empty<object?>();
                    return true;
                }

                if (ps.Length == 1 && TryResolveWindowArgument(target, rawValue, ps[0].ParameterType, out var arg0))
                {
                    matched = m;
                    callArgs = new[] { arg0 };
                    return true;
                }

                // Support 2-arg methods where one parameter is an existing field on the window (e.g.
                // Dialog_PlantBrowser.SetPlantDefToGrow(this.plantZones, ThingDef)) and the other resolves from rawValue.
                if (ps.Length == 2 && !string.IsNullOrWhiteSpace(rawValue))
                {
                    if (TryFindAssignableFieldValueOnWindow(target, ps[0].ParameterType, out var fieldArg0) &&
                        TryResolveWindowArgument(target, rawValue, ps[1].ParameterType, out var valArg1))
                    {
                        matched = m;
                        callArgs = new[] { fieldArg0, valArg1 };
                        return true;
                    }
                    if (TryResolveWindowArgument(target, rawValue, ps[0].ParameterType, out var valArg0) &&
                        TryFindAssignableFieldValueOnWindow(target, ps[1].ParameterType, out var fieldArg1))
                    {
                        matched = m;
                        callArgs = new[] { valArg0, fieldArg1 };
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public static bool TryResolveWindowArgument(Window target, string? raw, Type paramType, out object? resolved)
    {
        if (TryParseScalarOrColorValue(raw, paramType, out resolved))
            return true;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string q = raw.Trim();
        var t = Nullable.GetUnderlyingType(paramType) ?? paramType;

        // 1. Direct RimWorld Def lookup (e.g. ThingDef "Plant_Corn")
        if (typeof(Def).IsAssignableFrom(t))
        {
            resolved = GenDefDatabase.GetDefSilentFail(t, q, specialCaseForSoundDefs: false);
            return resolved != null;
        }

        // 2. Match item from any IEnumerable field on the window (e.g. PlantRecord in Dialog_PlantBrowser.plantsAvailable)
        for (Type? wt = target.GetType(); wt != null && wt != typeof(Window) && wt != typeof(object); wt = wt.BaseType)
        {
            var fields = wt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!typeof(IEnumerable).IsAssignableFrom(fields[i].FieldType) || fields[i].FieldType == typeof(string))
                    continue;
                if (fields[i].GetValue(target) is not IEnumerable seq)
                    continue;

                object? substringCandidate = null;
                foreach (var item in seq)
                {
                    if (item == null || !t.IsInstanceOfType(item)) continue;
                    int matchRank = MatchRecordIdentifier(item, q);
                    if (matchRank == 2)
                    {
                        resolved = item;
                        return true;
                    }
                    if (matchRank == 1 && substringCandidate == null)
                        substringCandidate = item;
                }
                if (substringCandidate != null)
                {
                    resolved = substringCandidate;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFindAssignableFieldValueOnWindow(Window target, Type paramType, out object? value)
    {
        value = null;
        for (Type? wt = target.GetType(); wt != null && wt != typeof(Window) && wt != typeof(object); wt = wt.BaseType)
        {
            var fields = wt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!paramType.IsAssignableFrom(fields[i].FieldType)) continue;
                object? v = fields[i].GetValue(target);
                if (v != null)
                {
                    value = v;
                    return true;
                }
            }
        }
        return false;
    }

    private static int MatchRecordIdentifier(object item, string query)
    {
        var it = item.GetType();
        bool anySubstring = false;

        var fields = it.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < fields.Length; i++)
        {
            object? v = fields[i].GetValue(item);
            int r = MatchScalarOrDefText(v, query);
            if (r == 2) return 2;
            if (r == 1) anySubstring = true;
        }

        var props = it.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < props.Length; i++)
        {
            if (!props[i].CanRead || props[i].GetIndexParameters().Length != 0) continue;
            object? v = null;
            try { v = props[i].GetValue(item); } catch { }
            int r = MatchScalarOrDefText(v, query);
            if (r == 2) return 2;
            if (r == 1) anySubstring = true;
        }

        string? str = item.ToString();
        if (!string.IsNullOrEmpty(str))
        {
            if (string.Equals(str, query, StringComparison.OrdinalIgnoreCase)) return 2;
            if (str.Contains(query, StringComparison.OrdinalIgnoreCase)) anySubstring = true;
        }
        return anySubstring ? 1 : 0;
    }

    private static int MatchScalarOrDefText(object? v, string query)
    {
        if (v is Def d && !string.IsNullOrEmpty(d.defName))
        {
            if (string.Equals(d.defName, query, StringComparison.OrdinalIgnoreCase)) return 2;
            if (d.defName.Contains(query, StringComparison.OrdinalIgnoreCase)) return 1;
        }
        else if (v is string s && !string.IsNullOrEmpty(s))
        {
            if (string.Equals(s, query, StringComparison.OrdinalIgnoreCase)) return 2;
            if (s.Contains(query, StringComparison.OrdinalIgnoreCase)) return 1;
        }
        return 0;
    }
    public static Type? ResolveWindowType(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim();

        var direct = GenTypes.GetTypeInAnyAssembly(q);
        if (direct != null && !direct.IsAbstract && typeof(Window).IsAssignableFrom(direct))
            return direct;

        Type? exactShort = null;
        Type? substringMatch = null;
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int a = 0; a < assemblies.Length; a++)
        {
            var asm = assemblies[a];
            if (asm.IsDynamic) continue;
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t == null || t.IsAbstract || !typeof(Window).IsAssignableFrom(t)) continue;
                if (string.Equals(t.FullName, q, StringComparison.OrdinalIgnoreCase))
                    return t;
                if (exactShort == null && string.Equals(t.Name, q, StringComparison.OrdinalIgnoreCase))
                    exactShort = t;
                else if (substringMatch == null &&
                         (t.FullName ?? t.Name).Contains(q, StringComparison.OrdinalIgnoreCase))
                    substringMatch = t;
            }
        }
        return exactShort ?? substringMatch;
    }

    public static ConstructorInfo? SelectBestWindowConstructor(
        Type winType,
        IReadOnlyList<object> contextArgs,
        out object?[]? boundArgs)
    {
        ArgumentNullException.ThrowIfNull(winType);
        ArgumentNullException.ThrowIfNull(contextArgs);
        boundArgs = null;

        var ctors = winType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        ConstructorInfo? bestCtor = null;
        object?[]? bestArgs = null;
        int bestScore = int.MinValue;

        for (int i = 0; i < ctors.Length; i++)
        {
            var ctor = ctors[i];
            var ps = ctor.GetParameters();
            var candidateArgs = new object?[ps.Length];
            bool allSatisfied = true;
            int matchedContextCount = 0;
            int primaryRankBonus = 0;

            for (int p = 0; p < ps.Length; p++)
            {
                var pt = ps[p].ParameterType;
                int matchedIdx = -1;
                for (int c = 0; c < contextArgs.Count; c++)
                {
                    if (pt.IsInstanceOfType(contextArgs[c]))
                    {
                        matchedIdx = c;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    candidateArgs[p] = contextArgs[matchedIdx];
                    matchedContextCount++;
                    primaryRankBonus += Math.Max(1, 20 - matchedIdx * 3);
                }
                else if (ps[p].HasDefaultValue)
                {
                    candidateArgs[p] = ps[p].DefaultValue;
                }
                else if (pt == typeof(bool))
                {
                    candidateArgs[p] = false;
                }
                else
                {
                    allSatisfied = false;
                    break;
                }
            }

            if (!allSatisfied) continue;

            // Prefer constructors that bind concrete context objects (e.g. PersonaEditorWindow(Pawn) or Dialog_ModifyFaction(Faction))
            // while penalizing extra defaulted parameters.
            int score = matchedContextCount * 100 + primaryRankBonus - (ps.Length - matchedContextCount) * 5 + (ctor.IsPublic ? 2 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                bestCtor = ctor;
                bestArgs = candidateArgs;
            }
        }

        boundArgs = bestArgs;
        return bestCtor;
    }

    private static List<object> CollectWindowContextArguments(
        Map? map,
        int thingId,
        string? factionNameOrDef,
        int factionLoadId)
    {
        var list = new List<object>(8);
        bool explicitFaction = factionLoadId >= 0 || !string.IsNullOrWhiteSpace(factionNameOrDef);

        Faction? resolvedFaction = ResolveTargetFaction(factionNameOrDef, factionLoadId);
        if (explicitFaction && resolvedFaction != null)
            list.Add(resolvedFaction);

        Thing? targetThing = thingId > 0
            ? FindThingOnMap(map, thingId)
            : (Find.Selector?.SingleSelectedThing ?? ResolveColonistOrPawn(-1));

        if (targetThing is Pawn p)
        {
            list.Add(p);
        }
        else if (targetThing != null)
        {
            list.Add(targetThing);
            var fallbackPawn = ResolveColonistOrPawn(-1);
            if (fallbackPawn != null) list.Add(fallbackPawn);
        }

        if (targetThing is ThingWithComps twc && twc.AllComps != null)
        {
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                if (twc.AllComps[i] != null)
                    list.Add(twc.AllComps[i]);
            }
        }

        if (!explicitFaction && resolvedFaction != null)
            list.Add(resolvedFaction);

        if (Find.WorldSelector?.SingleSelectedObject is WorldObject wo)
            list.Add(wo);

        if (map != null)
            list.Add(map);

        return list;
    }

    private static Faction? ResolveTargetFaction(string? factionNameOrDef, int factionLoadId)
    {
        var all = Find.FactionManager?.AllFactionsListForReading;
        if (all != null)
        {
            if (factionLoadId >= 0)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i] != null && all[i].loadID == factionLoadId)
                        return all[i];
                }
            }

            if (!string.IsNullOrWhiteSpace(factionNameOrDef))
            {
                string q = factionNameOrDef.Trim();
                for (int i = 0; i < all.Count; i++)
                {
                    var f = all[i];
                    if (f == null) continue;
                    if (string.Equals(f.def?.defName, q, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.Name, q, StringComparison.OrdinalIgnoreCase))
                        return f;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    var f = all[i];
                    if (f == null) continue;
                    if ((f.def?.defName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (f.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                        return f;
                }
            }
        }
        return Faction.OfPlayerSilentFail;
    }

    private static List<object> InspectWindowFields(Window w)
    {
        var items = new List<object>();
        for (Type? t = w.GetType(); t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length && items.Count < 48; i++)
            {
                var f = fields[i];
                object? val = null;
                try { val = f.GetValue(w); } catch { }
                items.Add(new
                {
                    name = f.Name,
                    type = f.FieldType.Name,
                    value = FormatMemberValue(val)
                });
            }
        }
        return items;
    }

    private static List<string> InspectWindowMethods(Type winType)
    {
        var list = new List<string>();
        for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            var methods = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length && list.Count < 48; i++)
            {
                var m = methods[i];
                if (m.IsSpecialName) continue;
                var ps = m.GetParameters();
                if (ps.Length <= 2)
                    list.Add($"{m.ReturnType.Name} {m.Name}({string.Join(", ", ps.Select(p => p.ParameterType.Name + " " + p.Name))})");
            }
        }
        return list;
    }

    private static string FormatMemberValue(object? val)
    {
        return val switch
        {
            null => "null",
            string s => s.Length > 120 ? s[..120] + "..." : s,
            Def d => $"Def:{d.defName}",
            Thing th => $"Thing:{th.ThingID}",
            Faction fac => $"Faction:{fac.loadID}:{fac.Name}",
            ICollection col => $"Count={col.Count}",
            _ => val.ToString() ?? val.GetType().Name
        };
    }

    public static bool TryParseScalarOrColorValue(string? raw, Type targetType, out object? parsed)
    {
        parsed = null;
        var t = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (t == typeof(string))
        {
            parsed = raw ?? string.Empty;
            return true;
        }
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();

        if (t == typeof(bool) && bool.TryParse(s, out bool b)) { parsed = b; return true; }
        if (t == typeof(int) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)) { parsed = iv; return true; }
        if (t == typeof(long) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) { parsed = lv; return true; }
        if (t == typeof(float) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)) { parsed = fv; return true; }
        if (t == typeof(double) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) { parsed = dv; return true; }
        if (t.IsEnum && Enum.TryParse(t, s, ignoreCase: true, out var ev)) { parsed = ev; return true; }
        if (t == typeof(Color))
        {
            if (s.StartsWith('#') && ColorUtility.TryParseHtmlString(s, out var htmlCol))
            {
                parsed = htmlCol;
                return true;
            }
            string[] parts = s.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is 3 or 4 &&
                float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float cr) &&
                float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float cg) &&
                float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float cb))
            {
                float ca = parts.Length == 4 && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedA) ? parsedA : 1f;
                parsed = new Color(cr, cg, cb, ca);
                return true;
            }
        }
        return false;
    }

    private static Window? ResolveWindow(WindowStack ws, int index, string? typeName)
    {
        var list = ws.Windows;
        if (index >= 0 && index < list.Count && !IsInternalDriverWindow(list[index]))
            return list[index];
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var w = list[i];
                if (w == null || IsInternalDriverWindow(w)) continue;
                string full = w.GetType().FullName ?? w.GetType().Name;
                if (full.Contains(typeName, StringComparison.OrdinalIgnoreCase))
                    return w;
            }
        }
        else if (index < 0)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] != null && !IsInternalDriverWindow(list[i]))
                    return list[i];
            }
        }
        return null;
    }

    private static int CountVisibleWindows(WindowStack ws)
    {
        int count = 0;
        var list = ws.Windows;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] != null && !IsInternalDriverWindow(list[i])) count++;
        }
        return count;
    }

    private static object DescribeWindow(int index, Window w)
    {
        var t = w.GetType();
        string? summary = null;
        if (w is Dialog_Slider slider)
        {
            int val = RimUiReflection.SliderCurValue?.GetValue(slider) is int cv ? cv : slider.from;
            string lbl = slider.textGetter != null ? slider.textGetter(val) : val.ToString();
            summary = $"Slider[{slider.from}..{slider.to}] cur={val} '{lbl}'";
        }
        else if (w is Dialog_MessageBox box)
        {
            summary = $"MessageBox title='{box.title}' A='{box.buttonAText}' B='{box.buttonBText}'";
        }
        else if (w is FloatMenu fm)
        {
            var opts = RimUiReflection.FloatMenuOptions?.GetValue(fm) as IList;
            summary = $"FloatMenu options={opts?.Count ?? 0}";
        }
        else if (RimUiReflection.IsDialogRename(w))
        {
            string cur = RimUiReflection.FindFieldInHierarchy(t, "curName")?.GetValue(w) as string ?? "";
            summary = $"Dialog_Rename curName='{cur}'";
        }
        else if (w is Dialog_NamePawn)
        {
            string nick = RimUiReflection.NamePawnCurNick?.GetValue(w) as string ?? "";
            summary = $"Dialog_NamePawn curNick='{nick}'";
        }
        else if (w is MainTabWindow mtw)
        {
            summary = $"MainTab def='{mtw.def?.defName}'";
        }

        return new
        {
            index,
            type = t.FullName ?? t.Name,
            shortType = t.Name,
            layer = w.layer.ToString(),
            rect = new { x = w.windowRect.x, y = w.windowRect.y, w = w.windowRect.width, h = w.windowRect.height },
            absorbInput = w.absorbInputAroundWindow,
            forcePause = w.forcePause,
            summary
        };
    }
}
