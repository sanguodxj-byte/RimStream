using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

public enum ModInputPhase { Pressed, Held, Released, Cancelled }
public enum ModInputSource { None, Pointer, Keyboard, Gizmo }
public enum ModInputTrigger { Click, Hotkey, HotkeyForCurrentWindow }
[Flags] public enum ModInputRenderPass { None = 0, Layout = 1, Repaint = 2, Interactive = 4, Used = 8 }

public readonly record struct ModInputIdentity(string ActionKey, Type DeclaringType, int ControlIndex = 0)
{
    internal string StableKey => (DeclaringType.FullName ?? DeclaringType.Name) + ":" + ControlIndex + ":" + ActionKey;
}
public readonly record struct ModInputContext
{
    public ModInputContext(ModInputSource source = ModInputSource.None, Type? declaringType = null)
    { Source = source; DeclaringType = declaringType; }
    public ModInputSource Source { get; init; }
    public Type? DeclaringType { get; init; }
    public ModInputRenderPass Passes { get; init; } = ModInputRenderPass.Interactive;
    public bool HasSelection { get; init; }
    public bool IsWindowVisible { get; init; } = true;
    public bool ContainsPointer { get; init; } = true;
    public bool IsTextInputFocused { get; init; }
    public bool IsObscured { get; init; }
    public bool IsBoxSelecting { get; init; }
    public bool CtrlHeld { get; init; }
    public bool ShiftHeld { get; init; }
    public bool LongPressHeld { get; init; }
    public int ControlIndex { get; init; }
}
public readonly record struct ModInputBinding(ModInputIdentity Identity,
    ModInputTrigger Trigger = ModInputTrigger.Click, KeyCode Shortcut = KeyCode.None,
    bool RequiresSelection = false, bool RequiresCtrl = false, bool RequiresShift = false,
    bool LongPressEnabled = false, int? LongPressThresholdMs = null)
{
    internal bool RequiresHeldRelease => LongPressEnabled || LongPressThresholdMs.HasValue;
}

/// <summary>Local gesture classification; only the existing selected-pawn relay is invoked on release.</summary>
public static class ModInputBindings
{
    private sealed class Registration
    {
        public required ModInputBinding Description { get; init; }
        public required MethodInfo Method { get; init; }
        public object? Argument { get; init; }
        public bool LocalPreference { get; init; }
        public bool InjectHostTicks { get; init; }
        public bool WriteEnabled { get; set; } = true;
    }
    private sealed class Gesture
    {
        public required Registration Registration { get; init; }
        public required int Index { get; init; }
        public required long Epoch { get; init; }
        public required int MapId { get; init; }
        public required long StartedMs { get; init; }
        public required long Serial { get; init; }
        public required ModInputSource Source { get; init; }
        public string SelectionFingerprint { get; init; } = string.Empty;
        public Vector2 Pointer { get; set; }
        public bool Held { get; set; }
    }
    private sealed class CompletedGesture
    {
        public required long Serial { get; init; }
        public required long Epoch { get; init; }
        public required int MapId { get; init; }
    }
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Registration> Registrations = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, MethodInfo> ActionLookup = new(StringComparer.Ordinal);
    private static readonly HashSet<CompletedGesture> CompletedGestures = new();
    private static Gesture? _gesture;
    private static int? _lastCompletedFrame;
    private static readonly HashSet<Type> ObservedWindowTypes = new();
    private static int _frame = -1;
    private static long _epoch, _nextGestureSerial;

    private static bool HasSelectedPawn => TestHasSelectedPawn?.Invoke() ?? Find.Selector?.SelectedPawns?.Count > 0;
    private static string CurrentSelectionFingerprint => string.Join(",",
        (Find.Selector?.SelectedPawns ?? Enumerable.Empty<Pawn>()).Select(p => p.thingIDNumber).OrderBy(id => id));
    private static int CurrentMapId => Find.CurrentMap?.uniqueID ?? -1;
    private static bool WindowVisible(Type type) => Find.WindowStack?.Windows?.Any(w => type.IsInstanceOfType(w)) == true;

    public static bool RegisterSelectedPawnSlotAction(Type declaringType, object methodOrKey,
        string actionKey, ModInputTrigger trigger = ModInputTrigger.Click, KeyCode shortcut = KeyCode.None,
        object? argument = null, bool requiresCtrl = false, bool requiresShift = false,
        bool injectHostTicksGameLastArg = true, bool requiresSelection = true,
        bool longPressEnabled = false, int controlIndex = 0, int? longPressThresholdMs = null)
    {
        if (!requiresSelection || Valid(methodOrKey, declaringType, actionKey, trigger, shortcut, controlIndex, longPressThresholdMs) is not MethodInfo method ||
            !ValidArguments(method, argument, injectHostTicksGameLastArg)) return false;
        method = (MethodInfo)method.GetDeclaredMember();
        if (!(TestRelayRegistrar?.Invoke(method, injectHostTicksGameLastArg) ??
            UniversalActionRelay.RegisterSelectedPawnSlotAction(method, injectHostTicksGameLastArg, RelayMode.HostOnly))) return false;
        return Add(new Registration
        {
            Description = new(new(actionKey, declaringType, controlIndex), trigger, shortcut, true,
                requiresCtrl, requiresShift, longPressEnabled, longPressThresholdMs),
            Method = method, Argument = argument, InjectHostTicks = injectHostTicksGameLastArg
        }) && RegisterInputVirtual(declaringType);
    }

    public static bool RegisterLocalDisplayPreference(Type declaringType, MethodInfo? method, string actionKey,
        ModInputTrigger trigger = ModInputTrigger.Click, KeyCode shortcut = KeyCode.None, object? argument = null,
        bool requiresCtrl = false, bool requiresShift = false, int controlIndex = 0)
    {
        if (method == null || Valid(method, declaringType, actionKey, trigger, shortcut, controlIndex, null) == null ||
            !ValidArguments(method, argument, false)) return false;
        return Add(new Registration
        {
            Description = new(new(actionKey, declaringType, controlIndex), trigger, shortcut,
                RequiresCtrl: requiresCtrl, RequiresShift: requiresShift),
            Method = (MethodInfo)method.GetDeclaredMember(), Argument = argument, LocalPreference = true
        });
    }

    internal static void ResetForTests()
    {
        lock (Gate) { Registrations.Clear(); ActionLookup.Clear(); }
        ResetSession();
        TestHasSelectedPawn = TestPointerObscured = TestBoxSelecting = TestLongPressHeld = null;
        TestInvocation = null;
        TestRelayRegistrar = null;
        TestLocalMemberAllowedOverride = null;
        TestCurrentEvent = null;
        _nextGestureSerial = 0;
    }

    private static bool RegisterInputVirtual(Type type)
    {
        if (typeof(Gizmo).IsAssignableFrom(type)) UniversalGizmoInteractionObserver.EnsureInputVirtual(type);
        return true;
    }

    private static MethodInfo? Valid(object methodOrKey, Type declaringType, string actionKey,
        ModInputTrigger trigger, KeyCode shortcut, int controlIndex, int? threshold)
    {
        if (declaringType == null || string.IsNullOrWhiteSpace(actionKey) || actionKey.Length > 160 ||
            actionKey.Contains('|') || actionKey.Contains('\0') || controlIndex < 0 || threshold is < 1 or > 60000 ||
            !Enum.IsDefined(trigger) || trigger != ModInputTrigger.Click && shortcut == KeyCode.None) return null;
        return ResolveMethod(declaringType, methodOrKey);
    }

    public static bool TryGetBinding(Type declaringType, string actionKey, out ModInputBinding binding)
    {
        binding = default;
        if (Lookup(declaringType, actionKey) is not { } found) return false;
        binding = found.Description;
        return true;
    }
    public static void EnableCompositeControl(Type declaringType, string actionKey, bool enable)
    {
        Registration? found = Lookup(declaringType, actionKey);
        if (found == null) return;
        found.WriteEnabled = enable;
        if (!enable) Cancel(found);
    }

    public static void ProcessInput(ModInputContext context, Type declaringType, string actionKey, ModInputPhase phase) =>
        ProcessInput(context, declaringType, actionKey, phase, context.LongPressHeld);
    public static void ProcessInput(ModInputContext context, Type declaringType, string actionKey,
        ModInputPhase phase, bool longPressHeld)
    {
        if (!Active() || Lookup(declaringType, actionKey) is not { } found) return;
        context = context with { LongPressHeld = longPressHeld };
        if (phase == ModInputPhase.Cancelled) { Cancel(found); return; }
        if (!CanUse(found)) { Cancel(found); return; }
        if (phase == ModInputPhase.Pressed)
        {
            // A second MouseDown for this key/index is another IMGUI producer, not another action.
            // A second press is another IMGUI producer, never permission for a new
            // control to capture the in-flight gesture.
            if (_gesture != null) return;
            if (!ValidTransition(found, context)) return;
            _gesture = new Gesture
            {
                Registration = found, Index = context.ControlIndex, Epoch = RimCoopSession.HostEpoch,
                MapId = CurrentMapId, StartedMs = Environment.TickCount64,
                Serial = ++_nextGestureSerial, Source = context.Source,
                SelectionFingerprint = found.Description.RequiresSelection ? CurrentSelectionFingerprint : string.Empty
            };
            _lastCompletedFrame = null;
            return;
        }
        if (_gesture == null || !Same(found, context.ControlIndex)) return;
        if (_gesture.Source != context.Source) { Cancel(); return; }
        CheckEpochAndMap();
        if (_gesture == null) return;
        if (phase == ModInputPhase.Held)
        {
            if (!ValidTransition(found, context, false)) { Cancel(); return; }
            if (LongPressElapsed(found.Description, _gesture.StartedMs, longPressHeld)) _gesture.Held = true;
            return;
        }
        if (phase != ModInputPhase.Released) return;
        Gesture release = _gesture;
        _gesture = null;
        if (!ValidTransition(found, context, true) ||
            found.Description.RequiresSelection && release.SelectionFingerprint != CurrentSelectionFingerprint) return;
        if (found.Description.RequiresHeldRelease && !release.Held &&
            !LongPressElapsed(found.Description, release.StartedMs, longPressHeld)) return;
        long epoch = RimCoopSession.HostEpoch;
        int mapId = CurrentMapId;
        var completed = new CompletedGesture { Serial = release.Serial, Epoch = epoch, MapId = mapId };
        if (!CompletedGestures.Add(completed)) return;
        _lastCompletedFrame = _frame;
        Invoke(found);
    }

    public static bool HandleCustomDrawInput(Type declaringType, string actionKey, Event? evt, Rect controlRect)
    {
        if (evt == null || !Active() || Lookup(declaringType, actionKey) is not { } found) return false;
        bool inside = controlRect.Contains(evt.mousePosition);
        if (evt.type is EventType.Layout or EventType.Repaint) { CheckEpochAndMap(); return false; }
        return HandleRaw(found, evt, Context(evt, declaringType, found.Description.Identity.ControlIndex,
            inside, PointerObscured(evt.mousePosition)), inside);
    }
    internal static bool ObserveProcessInput(Gizmo? gizmo, Event? evt) => ObserveProcessInput(gizmo, evt, 0);
    internal static bool ObserveProcessInput(Gizmo? gizmo, Event? evt, int controlIndex)
    {
        if (gizmo == null || evt == null || !Active()) return false;
        if (evt.type == EventType.Used)
        {
            // Another producer has already classified this gesture. Keep the original
            // command/Gizmo out of the second route without submitting another action.
            return IsDeclaredBindingForGizmo(gizmo.GetType()) &&
                (_gesture != null || CompletedGestures.Count > 0);
        }
        Registration? found = FindRawBound(gizmo.GetType(), (gizmo as Command)?.hotKey?.MainKey);
        bool matches = found != null && (IsPointer(evt) ||
            found.Description.Trigger != ModInputTrigger.Click || MatchesKey(found.Description, evt.keyCode));
        if (!matches || found == null) return false;
        int index = controlIndex != 0 ? controlIndex : found.Description.Identity.ControlIndex;
        bool inside = !IsPointer(evt) || (LastGizmoRect is { } last && last.Gizmo == gizmo
            ? last.Rect.Contains(evt.mousePosition) : true);
        return HandleRaw(found, evt, Context(evt, gizmo.GetType(), index, inside,
            IsPointer(evt) && PointerObscured(evt.mousePosition)), inside);
    }
    internal static void ObserveGizmoDrawn(Gizmo gizmo, Rect rect) => LastGizmoRect = (gizmo, rect);
    private static (Gizmo Gizmo, Rect Rect)? LastGizmoRect;

    internal static bool ProcessKeyboardShortcuts()
    {
        EnsureFrame();
        Event? evt = TestCurrentEvent?.Invoke() ?? Event.current;
        if (RimCoopChatOverlay.IsTextInputFocused() || TestBoxSelecting?.Invoke() == true) { Cancel(); return false; }
        if (evt == null || !Active()) return false;
        if (_gesture != null && (RimCoopChatOverlay.IsTextInputFocused() || PointerObscured(_gesture.Pointer)))
        { Cancel(); return false; }
        if (!IsKeyboard(evt) || evt.type == EventType.Used) return false;
        if (evt.type == EventType.KeyDown && evt.keyCode == KeyCode.Escape && _gesture != null)
        { Cancel(); evt.Use(); return true; }
        if (RimCoopChatOverlay.IsTextInputFocused()) { Cancel(); }
        if (TestBoxSelecting?.Invoke() == true) { Cancel(); return false; }
        ModInputContext context = Context(evt, null, 0, true, false);
        if (context.IsBoxSelecting) { Cancel(); return false; }
        var matches = Registrations.Values.Where(r => r.Description.Trigger != ModInputTrigger.Click &&
            MatchesKey(r.Description, evt.keyCode) &&
            (r.Description.Trigger == ModInputTrigger.Hotkey || WindowVisible(r.Description.Identity.DeclaringType))).ToList();
        if (matches.Count == 0)
        {
            if (_gesture != null && IsModifier(evt.keyCode)) Cancel();
            return false;
        }
        if (matches.Count > 1) { Cancel(); evt.Use(); return true; }
        Registration found = matches[0];
        if (!CanUse(found)) { Cancel(found); evt.Use(); return true; }
        if (evt.type == EventType.KeyUp &&
            (!Same(found, found.Description.Identity.ControlIndex) || _gesture?.Source != ModInputSource.Keyboard))
            return false;
        if (!HandleRaw(found, evt, context with { ControlIndex = found.Description.Identity.ControlIndex,
            DeclaringType = found.Description.Identity.DeclaringType }, true)) return false;
        evt.Use();
        return true;
    }
    internal static Event? CurrentEvent => TestCurrentEvent?.Invoke() ?? Event.current;
    internal static void ObserveWindowStack(WindowStack? stack, bool textInputFocused = false)
    {
        Event? evt = TestCurrentEvent?.Invoke() ?? Event.current;
        if (_gesture == null || evt == null || !Active() || !IsPointer(evt)) return;
        if (textInputFocused || RimCoopChatOverlay.IsTextInputFocused()) { Cancel(); return; }
        bool obscured = TestPointerObscured?.Invoke() == true ||
            stack?.Windows.Any(w => w is not FloatMenu && w.windowRect.Contains(evt.mousePosition)) == true;
        if (obscured) { Cancel(); return; }
    }
    internal static void ObserveMapDraw() { EnsureFrame(); CheckEpochAndMap(); }
    internal static void ObserveWindowOpened() => Cancel();
    internal static void CancelActiveGesture() => Cancel();
    internal static void ResetSession() { Cancel(); CompletedGestures.Clear(); _frame = -1; LastGizmoRect = null; }
    internal static void EndSelection() => Cancel();
    internal static bool EnsurePeerObserved(Gizmo gizmo, List<Gizmo> observed) => false;
    internal static bool IsDeclaredBindingForGizmo(Type type) => HasBinding(type);
    internal static IEnumerable<Type> RegisteredControlTypes
    {
        get { lock (Gate) return Registrations.Values.Select(r => r.Description.Identity.DeclaringType).Distinct().ToArray(); }
    }

    private static bool HandleRaw(Registration found, Event evt, ModInputContext context, bool inside)
    {
        if (evt.type is EventType.Used or EventType.Layout or EventType.Repaint || evt.rawType == EventType.Used) return false;
        if (!CanUse(found)) { Cancel(found); evt.Use(); return true; }
        if (IsPointer(evt))
        {
            if (evt.button != 0)
            {
                if (evt.button == 1 && Same(found, context.ControlIndex)) { Cancel(); evt.Use(); return true; }
                return false;
            }
            if (evt.type == EventType.MouseDown && !inside) { Cancel(found); return false; }
            if (evt.type == EventType.MouseDown && !ValidTransition(found, context))
            { Cancel(found); evt.Use(); return true; }
            if (evt.type == EventType.MouseDrag && (!inside || !ValidTransition(found, context) || !Same(found, context.ControlIndex) ||
                _gesture?.Source != ModInputSource.Pointer))
            { if (Same(found, context.ControlIndex)) Cancel(); evt.Use(); return true; }
            if (evt.type == EventType.MouseUp && (!inside || !Same(found, context.ControlIndex) ||
                _gesture?.Source != ModInputSource.Pointer))
            { if (Same(found, context.ControlIndex)) Cancel(); evt.Use(); return true; }
        }
        else if (!IsKeyboard(evt) || !MatchesKey(found.Description, evt.keyCode)) return false;
        ModInputPhase phase = evt.type switch
        {
            EventType.MouseDown or EventType.KeyDown => ModInputPhase.Pressed,
            EventType.MouseUp or EventType.KeyUp => ModInputPhase.Released,
            EventType.MouseDrag => ModInputPhase.Held,
            _ => ModInputPhase.Cancelled
        };
        ProcessInput(context, found.Description.Identity.DeclaringType, found.Description.Identity.ActionKey,
            phase, phase == ModInputPhase.Released && LongPressIsHeld(found));
        if (_gesture != null && IsPointer(evt)) _gesture.Pointer = evt.mousePosition;
        evt.Use();
        return true;
    }
    private static bool LongPressIsHeld(Registration found) => _gesture != null &&
        (TestLongPressHeld?.Invoke() ?? Environment.TickCount64 - _gesture.StartedMs >= (found.Description.LongPressThresholdMs ?? 500));

    private static bool ValidTransition(Registration found, ModInputContext context, bool releasing = false) =>
        CanUse(found) && context.Passes.HasFlag(ModInputRenderPass.Interactive) &&
        !context.Passes.HasFlag(ModInputRenderPass.Used) && context.IsWindowVisible &&
        CurrentMapId >= 0 && (context.Source == ModInputSource.Keyboard || context.ContainsPointer) && !context.IsBoxSelecting && !context.IsObscured &&
        !context.IsTextInputFocused && !RimCoopChatOverlay.IsTextInputFocused() &&
        (releasing || !found.Description.RequiresCtrl || context.CtrlHeld) &&
        (releasing || !found.Description.RequiresShift || context.ShiftHeld) &&
        (!found.Description.RequiresSelection || context.HasSelection || HasSelectedPawn);
    private static bool CanUse(Registration found) => found.WriteEnabled &&
        (found.LocalPreference || LocalMemberWriteAllowed(found.Description.Identity.DeclaringType)) &&
        (!MirrorWorldBootstrap.IsCurrentGameMirror || found.LocalPreference || !CoopPresenceManager.IsLocalSpectator);
    private static bool Same(Registration found, int index) => _gesture?.Registration == found && _gesture.Index == index;
    private static void Invoke(Registration found)
    {
        ParameterInfo[] parameters = found.Method.GetParameters();
        object?[] args = parameters.Length == 0 ? Array.Empty<object?>() : new object?[parameters.Length];
        if (found.Argument != null) args[0] = found.Argument;
        if (ColonyStateSync.CanBroadcastFromHost && found.InjectHostTicks && args.Length > 0)
            args[^1] = Find.TickManager?.TicksGame ?? 0;
        if (TestInvocation != null) TestInvocation(found.Method, args);
        else found.Method.Invoke(null, args);
    }

    private static Registration? FindRawBound(Type type, KeyCode? key = null)
    {
        var matches = Registrations.Values.Where(r => r.Description.Identity.DeclaringType.IsAssignableFrom(type) &&
            (key == null || r.Description.Trigger == ModInputTrigger.Click || MatchesKey(r.Description, key.Value))).ToList();
        if (matches.Count == 1) return matches[0];
        var exact = matches.Where(r => r.Description.Identity.DeclaringType == type).ToList();
        return exact.Count == 1 ? exact[0] : null;
    }
    private static Registration? Lookup(Type type, string key)
    {
        var candidates = Registrations.Values.Where(r => r.Description.Identity.DeclaringType.IsAssignableFrom(type) &&
            r.Description.Identity.ActionKey == key).ToList();
        var exact = candidates.Where(r => r.Description.Identity.DeclaringType == type).ToList();
        return exact.Count == 1 ? exact[0] : candidates.Count == 1 ? candidates[0] : null;
    }
    private static MethodInfo? ResolveMethod(Type owner, object methodOrKey)
    {
        if (methodOrKey is MethodInfo method) return method.IsStatic && method.DeclaringType != null ? (MethodInfo)method.GetDeclaredMember() : null;
        if (methodOrKey is not string name || string.IsNullOrWhiteSpace(name)) return null;
        // Named adapters are resolved only after the callback was reflected/registered by the host adapter.
        // No localized label or best-effort method-name guess participates in this identity.
        return ActionLookup.TryGetValue((owner.FullName ?? owner.Name) + "::" + name, out MethodInfo? found)
            ? found : null;
    }
    private static bool Add(Registration found)
    {
        lock (Gate)
        {
            string key = found.Description.Identity.StableKey;
            if (!Registrations.TryAdd(key, found)) { Log.Warning("[RimCoop.Input] Duplicate stable binding: " + key); return false; }
            string methodKey = (found.Method.DeclaringType?.FullName ?? "") + "::" + found.Method.Name;
            if (ActionLookup.TryGetValue(methodKey, out MethodInfo? old) && old != found.Method)
            { Registrations.Remove(key); return false; }
            ActionLookup[methodKey] = found.Method;
            return true;
        }
    }
    private static bool ValidArguments(MethodInfo method, object? argument, bool hostTicks)
    {
        if (!method.IsStatic || method.IsAbstract || method.ContainsGenericParameters || method.DeclaringType == null ||
            method.ReturnType != typeof(void) && method.ReturnType != typeof(bool)) return false;
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Any(p => p.IsOut || p.ParameterType.IsByRef || p.ParameterType == typeof(Event) || p.IsOptional || p.ParameterType.ContainsGenericParameters)) return false;
        int semanticCount = argument == null ? 0 : 1;
        if (parameters.Length != semanticCount + (hostTicks ? 1 : 0)) return false;
        if (hostTicks && (parameters.Length == 0 || parameters[^1].ParameterType != typeof(int))) return false;
        if (argument == null) return true;
        Type type = parameters[0].ParameterType;
        return (!type.IsEnum && type != typeof(string) || argument.GetType() != type) ? false :
            !type.IsEnum || Enum.IsDefined(type, argument);
    }
    private static ModInputContext Context(Event evt, Type? owner, int index, bool inside, bool obscured) =>
        new(IsKeyboard(evt) ? ModInputSource.Keyboard : ModInputSource.Pointer, owner)
        { ControlIndex = index, ContainsPointer = inside, HasSelection = HasSelectedPawn,
          IsTextInputFocused = RimCoopChatOverlay.IsTextInputFocused(), IsObscured = obscured,
          IsBoxSelecting = TestBoxSelecting?.Invoke() == true, CtrlHeld = evt.control, ShiftHeld = evt.shift };
    private static bool PointerObscured(Vector2 point) => TestPointerObscured?.Invoke() ??
        Find.WindowStack?.Windows?.Any(w => w is not FloatMenu && w.windowRect.Contains(point)) == true;
    private static bool HasBinding(Type? type)
    {
        if (type == null || !Registrations.Values.Any(r => r.Description.Identity.DeclaringType.IsAssignableFrom(type))) return false;
        UniversalGizmoInteractionObserver.EnsureInputVirtual(type);
        return true;
    }
    private static bool Active()
    {
        EnsureFrame();
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !ColonyStateSync.CanBroadcastFromHost ||
            Scribe.mode != LoadSaveMode.Inactive || MirrorSyncRuntime.IsApplyingRemote) return false;
        CheckEpochAndMap();
        return Find.CurrentMap != null;
    }
    private static void CheckEpochAndMap()
    {
        long epoch = RimCoopSession.HostEpoch;
        if (epoch != _epoch) { ResetSession(); _epoch = epoch; }
        if (_gesture != null && (_gesture.Epoch != epoch || _gesture.MapId != CurrentMapId)) Cancel();
    }
    private static void EnsureFrame()
    {
        int frame = TestFrameCount?.Invoke() ?? Time.frameCount;
        if (_frame == frame) return;
        _frame = frame;
        CompletedGestures.Clear();
    }
    private static bool MatchesKey(ModInputBinding binding, KeyCode key) => binding.Shortcut == key;
    private static bool IsModifier(KeyCode key) => key is KeyCode.LeftControl or KeyCode.RightControl or KeyCode.LeftShift or KeyCode.RightShift;
    private static bool IsPointer(Event evt) => evt.type is EventType.MouseDown or EventType.MouseUp or EventType.MouseDrag;
    private static bool IsKeyboard(Event evt) => evt.type is EventType.KeyDown or EventType.KeyUp;
    private static bool LongPressElapsed(ModInputBinding binding, long started, bool manual) =>
        manual || Environment.TickCount64 - started >= (binding.LongPressThresholdMs ?? 500);
    private static void Cancel(Registration only) { if (ReferenceEquals(_gesture?.Registration, only)) Cancel(); }
    private static void Cancel() => _gesture = null;

    internal static bool LocalMemberWriteAllowed(Type type) => TestLocalMemberAllowedOverride?.Invoke(type) ??
        MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(0, type) == DefDegradationReason.None;
    internal static Func<Type, bool>? TestLocalMemberAllowedOverride { get; set; }
    internal static bool HostMemberWriteAllowed(int peer, Type type) =>
        MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, type) == DefDegradationReason.None;
    internal static bool IsLocalOnly(Type owner, string member) =>
        DisallowedSharedMemberTokens.Any(token => member.Contains(token, StringComparison.OrdinalIgnoreCase));
    private static readonly string[] DisallowedSharedMemberTokens =
        { "cache", "drag", "position", "coordinate", "render", "clock", "debug", "credential", "password", "secret", "token", "apikey", "auth" };
    internal static string MemberSignature(MemberInfo member) => MemberSignature(member.DeclaringType ?? typeof(void), member.Name,
        member is FieldInfo f ? f.FieldType : member is PropertyInfo p ? p.PropertyType : typeof(void));
    internal static string MemberSignature(Type owner, string member, Type valueType) =>
        (owner.FullName ?? owner.Name) + "::" + (valueType.FullName ?? valueType.Name) + ":" + member;
    internal static Type? ResolveHostMember(string scope)
    {
        Type? type = Type.GetType(scope, false);
        if (type != null) return type;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (!assembly.IsDynamic && (type = assembly.GetType(scope, false)) != null) return type;
        return null;
    }
    internal static Func<Event?>? TestCurrentEvent { get; set; }
    internal static Func<int>? TestFrameCount;
    internal static Func<bool>? TestHasSelectedPawn, TestPointerObscured, TestBoxSelecting, TestLongPressHeld;
    internal static ModInputPhase? ActiveGesturePhaseForTest => _gesture == null ? null : _gesture.Held ? ModInputPhase.Held : ModInputPhase.Pressed;
    internal static Func<MethodInfo, bool, bool>? TestRelayRegistrar;
    internal static Action<MethodInfo, object?[]>? TestInvocation;
}
