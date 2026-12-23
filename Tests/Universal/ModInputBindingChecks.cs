using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Tests;

internal static class ModInputBindingChecks
{
    private class Control { public string Label = string.Empty; }
    private sealed class DerivedControl : Control { }
    private sealed class OtherControl { }
    private sealed class SharedValue { internal static int Value; }
    private sealed class DisplayState { internal static int Zoom; internal static int renderClock = 0; }
    private class HudBase { }
    private sealed class DerivedHud : HudBase { }
    private enum Slot { First, Second }
    private sealed class SlotCallbacks
    {
        internal static void Invoke(Slot slot) { Calls++; Last = slot; }
        internal static void Click() => Calls++;
    }
    private sealed class TickSlot { internal static void Invoke(Slot slot, int tick) { Calls++; Last = slot; } }
    private sealed class HotkeySlot { internal static void Click() => Calls++; }
    private static readonly MethodInfo HotkeyMethod = typeof(HotkeySlot).GetMethod(nameof(HotkeySlot.Click), BindingFlags.Static | BindingFlags.NonPublic)!;
    private sealed class CommandSlot { internal static void Click() => Calls++; }
    private sealed class CustomCommand : Command
    {
        internal int LocalSideEffects;
        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
        {
            ModInputBindings.HandleCustomDrawInput(typeof(CustomCommand), "command-draw",
                ModInputBindings.CurrentEvent, new Rect(topLeft.x, topLeft.y, 75f, 75f));
            return new GizmoResult(GizmoState.Clear);
        }
        public override void ProcessInput(Event ev)
        {
            LocalSideEffects++;
            base.ProcessInput(ev);
        }
    }
    private static readonly MethodInfo CommandMethod = typeof(CommandSlot).GetMethod(nameof(CommandSlot.Click), BindingFlags.Static | BindingFlags.NonPublic)!;
    private sealed class CustomGizmo : Gizmo
    {
        internal int LocalSideEffects;
        public override float GetWidth(float maxWidth) => 75f;
        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms) => new GizmoResult(GizmoState.Clear);
        public override void ProcessInput(Event ev)
        {
            LocalSideEffects++;
            base.ProcessInput(ev);
        }
    }
    private static int frame;
    private static int Calls;
    private static Slot Last;
    private static HarmonyLib.Harmony? harmony;
    private static readonly MethodInfo SlotMethod = typeof(SlotCallbacks).GetMethod(nameof(SlotCallbacks.Invoke), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ClickMethod = typeof(SlotCallbacks).GetMethod(nameof(SlotCallbacks.Click), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo TickMethod = typeof(TickSlot).GetMethod(nameof(TickSlot.Invoke), BindingFlags.Static | BindingFlags.NonPublic)!;

    internal static void Run(Action<string, Action> test)
    {
        ArgumentNullException.ThrowIfNull(test);
        test("MODINPUT.StableActionIdentityAndSubclass", StableIdentity);
        test("MODINPUT.PressedHeldReleasedCancelledAndMultiPath", GestureLifecycle);
        test("MODINPUT.LongHotkeyChatBoxAndSpectator", HotkeyGuards);
        test("MODINPUT.CustomGizmoAndWindowObservablePath", ProductionInput);
        test("MODINPUT.SharedStaticRangeRevisionAndHostPeerGate", StaticAuthority);
        test("MODINPUT.MemberMismatchAndLegacyWriteFailClosed", StaticCompatibility);
        test("MODINPUT.LocalPreferenceAndDerivedHudOwnership", PreferencesAndHud);
    }

    private static void Active()
    {
        frame++;
        ModInputBindings.ResetForTests();
        ModInputBindings.TestFrameCount = () => frame;
        ModInputBindings.TestHasSelectedPawn = () => false;
        ModInputBindings.TestRelayRegistrar = (_, _) => true;
        ModInputBindings.TestInvocation = (_, args) => { Calls++; if (args.Length > 0 && args[0] is Slot slot) Last = slot; };
        ModInputBindings.TestPointerObscured = null;
        ModInputBindings.TestBoxSelecting = null;
        ModInputBindings.TestLongPressHeld = null;
        ModInputBindings.ResetSession();
        SetMirror(true);
        SetHostBroadcast(false);
        SetHostEpoch(11);
        Scribe.mode = LoadSaveMode.Inactive;
        GUIUtility.keyboardControl = 0;
        CoopPresenceManager.LocalSpectatorOverrideForTest = false;
        DeclarativeHudAndStaticSync.ResetCompatibilityForTests();
        DeclarativeHudAndStaticSync.ClearRegistrationsForTests();
        if (Current.Game == null) Current.Game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        SetMap(2);
        var ui = (UIRoot_Play)RuntimeHelpers.GetUninitializedObject(typeof(UIRoot_Play));
        ui.mapUI = (MapInterface)RuntimeHelpers.GetUninitializedObject(typeof(MapInterface));
        ui.mapUI.selector = new Selector();
        ui.windows = new WindowStack();
        var root = (Root_Play)RuntimeHelpers.GetUninitializedObject(typeof(Root_Play));
        root.uiRoot = ui;
        typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, root);
        Calls = 0; Last = Slot.First;
        UniversalActionRelay.ResetAsyncExchange();
    }

    private static void SetMirror(bool isMirror)
    {
        var game = Current.Game;
        if (game == null) { game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game)); Current.Game = game; }
        typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, isMirror ? new System.WeakReference<Game>(game) : null);
    }

    private static void SetHostBroadcast(bool canBroadcast)
    {
        typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.Role), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, canBroadcast ? RimCoopRole.Host : RimCoopRole.Client);
    }

    private static void SetHostEpoch(long epoch)
    {
        var hs = new RimCoop.Net.HostHandshakeCoordinator(Guid.NewGuid(), epoch,
            new RimCoop.Net.ModManifest("1.7", [new RimCoop.Net.ModEntry("ludeon.rimworld", "Core", new string('a', 64))]));
        typeof(RimCoopSession).GetField("_hostHandshake", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, hs);
    }
    private static Map SetMap(int id)
    {
        Map map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = id;
        // CurrentMap's setter resolves a real World/MapParent. This in-memory fixture has
        // neither, so initialize only the two backing fields its getter needs; no saves are read.
        const BindingFlags GameFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var game = Current.Game;
        typeof(Game).GetField("maps", GameFields)!.SetValue(game, new List<Map> { map });
        typeof(Game).GetField("currentMapIndex", GameFields)!.SetValue(game, (sbyte)0);
        return map;
    }
    private static ModInputContext Ctx(ModInputSource source = ModInputSource.Gizmo, int index = 1) =>
        new(source) { HasSelection = true, ControlIndex = index };
    private static void Phase(Type type, string key, ModInputPhase phase, ModInputSource source = ModInputSource.Gizmo,
        bool held = false, int index = 1, bool ctrl = false) =>
        ModInputBindings.ProcessInput(Ctx(source, index) with { CtrlHeld = ctrl }, type, key, phase, held);
    private static bool Register(Type owner, string key) =>
        ModInputBindings.RegisterSelectedPawnSlotAction(owner, SlotMethod, key, argument: Slot.Second,
            injectHostTicksGameLastArg: false, controlIndex: 1);

    private static void StableIdentity()
    {
        Active();
        Assert(Register(typeof(Control), "skill.slot-1"), "first skill");
        Assert(Register(typeof(Control), "skill.slot-2"), "same display label but different stable skill key");
        Assert(Register(typeof(OtherControl), "skill.slot-1"), "type participates in key");
        foreach (string label in new[] { "Dodge", "闪避", "Ausweichen" })
        {
            Assert(ModInputBindings.TryGetBinding(typeof(DerivedControl), "skill.slot-1", out var binding), "derived control lookup");
            Assert(binding.Identity.ControlIndex == 1 && !binding.Identity.StableKey.Contains(label), label + " not used for identity");
        }
        Phase(typeof(Control), "skill.slot-1", ModInputPhase.Pressed);
        Phase(typeof(Control), "skill.slot-2", ModInputPhase.Pressed);
        Phase(typeof(Control), "skill.slot-1", ModInputPhase.Released);
        Assert(Calls == 1 && Last == Slot.Second, "only origin key releases");
        Phase(typeof(OtherControl), "skill.slot-1", ModInputPhase.Pressed);
        Phase(typeof(OtherControl), "skill.slot-1", ModInputPhase.Cancelled);
        Assert(Calls == 1, "unrelated type does not share identity");
    }

    private static void GestureLifecycle()
    {
        Active();
        Assert(ModInputBindings.RegisterSelectedPawnSlotAction(typeof(SlotCallbacks), ClickMethod, "click",
            injectHostTicksGameLastArg: false), "click");
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        ModInputBindings.ProcessInput(Ctx() with { Passes = ModInputRenderPass.Layout }, typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Held);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Assert(Calls == 1, "one gesture across duplicate producers");
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Assert(Calls == 2, "two complete legal clicks are not dropped");
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Cancelled);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Assert(Calls == 2, "cancelled trailing release");
        frame++;
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        SetMap(3);
        ModInputBindings.ObserveMapDraw();
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Assert(Calls == 2, "map change cancellation");
        frame++;
        ModInputBindings.ProcessInput(Ctx() with { HasSelection = false }, typeof(SlotCallbacks), "click", ModInputPhase.Pressed);
        Phase(typeof(SlotCallbacks), "click", ModInputPhase.Released);
        Assert(Calls == 2, "selectionless rejection");
    }

    private static void HotkeyGuards()
    {
        Active();
        Assert(ModInputBindings.RegisterSelectedPawnSlotAction(typeof(SlotCallbacks), ClickMethod, "hold",
            ModInputTrigger.Hotkey, KeyCode.F12, requiresCtrl: true, longPressEnabled: true,
            injectHostTicksGameLastArg: false), "exact method registration");
        Assert(ModInputBindings.TryGetBinding(typeof(SlotCallbacks), "hold", out var configured) && configured.LongPressEnabled, "long hold configuration");
        foreach (ModInputContext blocked in new[] { Ctx(ModInputSource.Keyboard) with { IsTextInputFocused = true },
                     Ctx(ModInputSource.Keyboard) with { IsBoxSelecting = true } })
        {
            ModInputBindings.ProcessInput(blocked with { CtrlHeld = true }, typeof(SlotCallbacks), "hold", ModInputPhase.Pressed);
            Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
            Assert(Calls == 0, "chat/box selection cannot trigger");
        }
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Pressed, ModInputSource.Keyboard);
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Held, ModInputSource.Keyboard, ctrl: true);
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
        Assert(Calls == 0, "modifier required at press");
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Pressed, ModInputSource.Keyboard, ctrl: true);
        Assert(ModInputBindings.ActiveGesturePhaseForTest == ModInputPhase.Pressed, "press phase");
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Held, ModInputSource.Keyboard, true, ctrl: true);
        Assert(ModInputBindings.ActiveGesturePhaseForTest == ModInputPhase.Held, "held phase");
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
        Assert(Calls == 1, "valid long hold once");
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Pressed, ModInputSource.Keyboard, ctrl: true);
        ModInputBindings.TestBoxSelecting = () => true;
        ModInputBindings.ProcessKeyboardShortcuts();
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
        Assert(Calls == 1, "box selection cancels pending gesture");
        CoopPresenceManager.LocalSpectatorOverrideForTest = true;
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Pressed, ModInputSource.Keyboard, ctrl: true);
        Phase(typeof(SlotCallbacks), "hold", ModInputPhase.Released, ModInputSource.Keyboard, true, ctrl: true);
        Assert(Calls == 1, "spectator denial");
        CoopPresenceManager.LocalSpectatorOverrideForTest = null;
    }

    private static void ProductionInput()
    {
        Active();
        ModInputBindings.TestHasSelectedPawn = null;
        int relayCount = 0;
        object? actualTarget = null;
        object?[]? lastRelayArgs = null;
        ModInputBindings.TestRelayRegistrar = (_, _) => true;
        ModInputBindings.TestInvocation = (_, args) =>
        {
            relayCount++;
            actualTarget = Find.Selector.SelectedObjectsListForReading.Count == 1
                ? Find.Selector.SelectedObjectsListForReading[0]
                : null;
            lastRelayArgs = (object?[])args.Clone();
        };
        Pawn clientPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        Find.Selector.SelectedObjectsListForReading.Add(clientPawn);
        harmony?.UnpatchAll("rimcoop.t506.test");
        harmony = new HarmonyLib.Harmony("rimcoop.t506.test");
        UniversalGizmoInteractionObserver.ResetForTest();
        UniversalGizmoInteractionObserver.ApplyAll(harmony);
        SetMirror(false);
        SetHostBroadcast(true);
        Assert(ModInputBindings.RegisterSelectedPawnSlotAction(typeof(CustomGizmo), TickMethod, "draw", argument: Slot.Second), "existing selected-pawn relay installed once");
        SetMirror(true);
        SetHostBroadcast(false);
        CustomGizmo gizmo = new();
        Find.Selector.SelectedObjectsListForReading.Clear();
        Event rejectedPress = InputEvent(EventType.MouseDown);
        gizmo.ProcessInput(rejectedPress);
        Assert(rejectedPress.type == EventType.Used && gizmo.LocalSideEffects == 0 && relayCount == 0,
            "declared input consumes an invalid selectionless press without entering the original virtual method");
        Find.Selector.SelectedObjectsListForReading.Add(clientPawn);
        Event press = InputEvent(EventType.MouseDown);
        Draw(gizmo, press);
        if (press.type != EventType.Used || gizmo.LocalSideEffects != 0)
        {
            var target = typeof(CustomGizmo).GetMethod(nameof(CustomGizmo.GizmoOnGUI))!;
            var patches = HarmonyLib.Harmony.GetPatchInfo(target);
            throw new InvalidOperationException($"actual self-draw Gizmo prefix: type={press.type}, effects={gizmo.LocalSideEffects}, phase={ModInputBindings.ActiveGesturePhaseForTest}, patches={patches?.Prefixes.Count}, target={target}");
        }
        Event release = InputEvent(EventType.MouseUp);
        gizmo.ProcessInput(release);
        Assert(release.type == EventType.Used && gizmo.LocalSideEffects == 0, "actual virtual entry releases without original Gizmo");
        Assert(actualTarget == clientPawn, "selected target comes from the client's selector");
        Assert(Calls == 0 && relayCount == 1, "existing relay once; no local side effect");
        object?[] relayArgs = lastRelayArgs ?? throw new InvalidOperationException("relay arguments absent");
        Assert(relayArgs.Length == 2 && Equals(relayArgs[0], Slot.Second) && (relayArgs[1] is int || relayArgs[1] == null), "semantic bounded args");
        Assert(relayArgs.All(x => x is not Event && x is not Vector2 && x is not Gizmo), "no raw input or control object");
        Event secondPress = InputEvent(EventType.MouseDown);
        Assert(ModInputBindings.HandleCustomDrawInput(typeof(CustomGizmo), "draw", secondPress, new Rect(0, 0, 75, 75)), "self-draw producer shares the control identity");
        Draw(gizmo, InputEvent(EventType.MouseUp));
        Assert(relayCount == 2 && gizmo.LocalSideEffects == 0, "a second legal click within one frame is not dropped");
        Assert(ModInputBindings.ObserveProcessInput(gizmo, release) && relayCount == 2, "Used duplicate is consumed, never redispatched");
        ModInputBindings.TestCurrentEvent = () => release;
        ModInputBindings.ProcessKeyboardShortcuts();
        ModInputBindings.TestCurrentEvent = null;
        Assert(relayCount == 2, "keyboard/window duplicate blocked");
        Draw(gizmo, InputEvent(EventType.MouseDown));
        Pawn changedSelection = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        changedSelection.thingIDNumber = 102;
        Find.Selector.SelectedObjectsListForReading.Add(changedSelection);
        Draw(gizmo, InputEvent(EventType.MouseUp));
        Find.Selector.SelectedObjectsListForReading.Remove(changedSelection);
        Assert(relayCount == 2 && gizmo.LocalSideEffects == 0,
            "release with a changed selected-object set cancels instead of borrowing another target");
        Draw(gizmo, InputEvent(EventType.MouseDown));
        ModInputBindings.TestPointerObscured = () => true;
        Draw(gizmo, InputEvent(EventType.MouseUp));
        Assert(relayCount == 2, "window-captured release cancels without invoking");
        ModInputBindings.TestPointerObscured = null;
        Draw(gizmo, InputEvent(EventType.MouseDown));
        Event drag = InputEvent(EventType.MouseDrag);
        drag.mousePosition = new Vector2(90, 5);
        Draw(gizmo, drag);
        Draw(gizmo, InputEvent(EventType.MouseUp));
        Assert(relayCount == 2, "drag outside and trailing release cancel");
        Assert(ModInputBindings.RegisterSelectedPawnSlotAction(typeof(HotkeySlot), HotkeyMethod, "global-key",
            ModInputTrigger.Hotkey, KeyCode.F10, requiresCtrl: true, injectHostTicksGameLastArg: false), "global hotkey uses existing selected-pawn relay");
        Event keyDown = InputEvent(EventType.KeyDown, KeyCode.F10, ctrl: true);
        ModInputBindings.TestCurrentEvent = () => keyDown;
        Assert(ModInputBindings.ProcessKeyboardShortcuts() && keyDown.type == EventType.Used, "actual keyboard press is consumed");
        Event keyUp = InputEvent(EventType.KeyUp, KeyCode.F10, ctrl: false);
        ModInputBindings.TestCurrentEvent = () => keyUp;
        Assert(ModInputBindings.ProcessKeyboardShortcuts(), "real IMGUI key release does not require Ctrl to remain pressed");
        Assert(relayCount == 3, "keyboard click submits exactly once");
        keyUp = InputEvent(EventType.KeyUp, KeyCode.F10);
        ModInputBindings.TestCurrentEvent = () => keyUp;
        Assert(!ModInputBindings.ProcessKeyboardShortcuts() && relayCount == 3, "used release cannot redispatch");
        keyDown = InputEvent(EventType.KeyDown, KeyCode.F10, ctrl: true);
        ModInputBindings.TestCurrentEvent = () => keyDown;
        ModInputBindings.ProcessKeyboardShortcuts();
        ModInputBindings.TestPointerObscured = () => true;
        Assert(!ModInputBindings.ProcessKeyboardShortcuts(), "window stealing focus cancels the pending hotkey");
        ModInputBindings.TestPointerObscured = null;
        ModInputBindings.TestCurrentEvent = null;
        Assert(relayCount == 3, "window cancellation does not send");
        Assert(ModInputBindings.RegisterSelectedPawnSlotAction(typeof(CustomCommand), CommandMethod, "command-draw",
            injectHostTicksGameLastArg: false), "self-drawn Command uses the selected-pawn relay");
        CustomCommand command = new();
        Event commandPress = InputEvent(EventType.MouseDown);
        Draw(command, commandPress);
        Assert(commandPress.type == EventType.Used && relayCount == 3, "Command draw captures only the press");
        Event commandRelease = InputEvent(EventType.MouseUp);
        Draw(command, commandRelease);
        Assert(commandRelease.type == EventType.Used && relayCount == 4, "Command self-draw releases once");
        command.ProcessInput(commandRelease);
        Draw(command, commandRelease);
        Assert(relayCount == 4 && command.LocalSideEffects == 0, "Command ProcessInput and Used self-draw duplicates cannot redispatch");
        Draw(command, InputEvent(EventType.MouseDown));
        Draw(command, InputEvent(EventType.MouseUp));
        Assert(relayCount == 5 && command.LocalSideEffects == 0, "Command accepts a subsequent complete legal click");
        harmony.UnpatchAll("rimcoop.t506.test");
        ModInputBindings.TestRelayRegistrar = (_, _) => true;
        ModInputBindings.TestInvocation = (_, _) => Calls++;
    }

    private static void StaticAuthority()
    {
        Active();
        SharedValue.Value = 0;
        DeclarativeHudAndStaticSync.TestIsClientOverride = () => false;
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
        DeclarativeHudAndStaticSync.TestLocalMemberWriteAllowedOverride = _ => true;
        RegisterNumber();
        Assert(DeclarativeHudAndStaticSync.TryReadSharedStatic<int>("t506.number", out _, out int revision), "read + revision");
        Assert(DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 5, revision), "host CAS applies");
        Assert(SharedValue.Value == 5 && revision == 0, "host writes and snapshots once");
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 6, revision) && SharedValue.Value == 5, "stale CAS");
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 12, 1) && SharedValue.Value == 5, "range gate");
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 5L, 1), "exact scalar type");
        List<byte[]> requests = new();
        DeclarativeHudAndStaticSync.TestIsClientOverride = () => true;
        DeclarativeHudAndStaticSync.TestSendToHostOverride = (_, wire) => { requests.Add(wire); return true; };
        Assert(DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 6, 1), "typed request accepted by sender");
        Assert(requests.Count == 1 && requests[0][0] == 0xF5 && requests[0].Length < 4096, "bounded member payload");
        DeclarativeHudAndStaticSync.TestIsClientOverride = null;
        DeclarativeHudAndStaticSync.TestSendToHostOverride = null;
        DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = _ => true;
        DeclarativeHudAndStaticSync.TestHostMemberWriteAllowedOverride = (_, _) => true;
        DeclarativeHudAndStaticSync.HandleStaticSetOnHost(3, new CustomModSyncPayload(RimCoopSession.HostEpoch + 1, 1, string.Empty, requests[0]));
        Assert(SharedValue.Value == 5, "stale host epoch rejected before member write");
        DeclarativeHudAndStaticSync.HandleStaticSetOnHost(3, new CustomModSyncPayload(RimCoopSession.HostEpoch, 1, string.Empty, requests[0]));
        Assert(SharedValue.Value == 6, "host member/permission/range/CAS applied");
        DeclarativeHudAndStaticSync.HandleStaticSetOnHost(3, new CustomModSyncPayload(RimCoopSession.HostEpoch, 2, string.Empty, requests[0]));
        Assert(SharedValue.Value == 6, "replayed request rejected");
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => true;
        Assert(DeclarativeHudAndStaticSync.CanRead("t506.number"), "read remains available");
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 7, 2), "spectator rejection");
        Assert(SharedValue.Value == 6 && !DeclarativeHudAndStaticSync.CanWrite("t506.number"), "deny write only");
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
        DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = _ => false;
        DeclarativeHudAndStaticSync.HandleStaticSetOnHost(3, new CustomModSyncPayload(RimCoopSession.HostEpoch, 3, string.Empty, requests[0]));
        Assert(SharedValue.Value == 6, "unauthorized remote denied");
    }
    private static void RegisterNumber() =>
        DeclarativeHudAndStaticSync.RegisterSharedStaticMember("t506.number", typeof(SharedValue), nameof(SharedValue.Value), new DeclarativeMemberRange(0, 10));

    private static void StaticCompatibility()
    {
        Active();
        SharedValue.Value = 4;
        RegisterNumber();
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
        DeclarativeHudAndStaticSync.TestLocalMemberWriteAllowedOverride = _ => false;
        Assert(DeclarativeHudAndStaticSync.CanRead("t506.number"), "degraded read remains");
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.number", 5, 2) && SharedValue.Value == 4, "local member mismatch denies write");
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8);
        writer.Write("t506.number"); writer.Write("1000");
        DeclarativeHudAndStaticSync.TestHostCanPeerControlOverride = _ => true;
        DeclarativeHudAndStaticSync.TestHostMemberWriteAllowedOverride = (_, _) => true;
        DeclarativeHudAndStaticSync.HandleStaticSetOnHost(5, new CustomModSyncPayload(RimCoopSession.HostEpoch, 4, string.Empty, stream.ToArray()));
        Assert(SharedValue.Value == 4, "legacy bypass rejected");
        AssertThrows<ArgumentException>(() => DeclarativeHudAndStaticSync.RegisterSharedStaticMember("t506.cache", typeof(DisplayState), nameof(DisplayState.renderClock), new DeclarativeMemberRange(0, 10)), "render clock not shared");
    }

    private static void PreferencesAndHud()
    {
        Active();
        DisplayState.Zoom = 1;
        DeclarativeHudAndStaticSync.RegisterLocalDisplayPreference("t506.zoom", typeof(DisplayState), () => DisplayState.Zoom, v => DisplayState.Zoom = v);
        Assert(DeclarativeHudAndStaticSync.TrySetLocalPreference("t506.zoom", 7), "local preference applies");
        Assert(DisplayState.Zoom == 7, "local process value only");
        List<byte[]> wired = new();
        DeclarativeHudAndStaticSync.TestSendToHostOverride = (_, wire) => { wired.Add(wire); return true; };
        Assert(!DeclarativeHudAndStaticSync.TryRequestSharedStaticChange("t506.zoom", 9, 0), "no shared namespace");
        DeclarativeHudAndStaticSync.TestSendToHostOverride = null;
        Assert(wired.Count == 0, "preference cannot cross room");
        Assert(ModInputBindings.IsLocalOnly(typeof(DisplayState), "renderClock"), "sensitive member identified by type/member, not label");
        int actions = 0;
        MethodInfo member = typeof(DisplayState).GetMethod(nameof(ToString), Type.EmptyTypes)!;
        DeclarativeHudAndStaticSync.RegisterHostHudAction("t506.hud", typeof(HudBase), (_, _, _) => actions++, ModInputBindings.MemberSignature(member));
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => true;
        Assert(!DeclarativeHudAndStaticSync.TryInvokeHudAction("t506.hud", new DerivedHud()), "spectator HUD");
        DeclarativeHudAndStaticSync.TestIsSpectatorOverride = () => false;
        DeclarativeHudAndStaticSync.TestIsClientOverride = () => false;
        DeclarativeHudAndStaticSync.TestLocalMemberWriteAllowedOverride = _ => true;
        Assert(DeclarativeHudAndStaticSync.TryInvokeHudAction("t506.hud", new DerivedHud()), "actual derived HUD accepted");
        Assert(actions == 1, "one host HUD action");
        DeclarativeHudAndStaticSync.TestLocalMemberWriteAllowedOverride = _ => false;
        Assert(!DeclarativeHudAndStaticSync.TryInvokeHudAction("t506.hud", new DerivedHud()) && actions == 1, "HUD mismatches deny write only");
    }

    private static Event InputEvent(EventType type, KeyCode key = KeyCode.None, bool ctrl = false)
    {
        Event evt = (Event)Activator.CreateInstance(typeof(Event), nonPublic: true)!;
        evt.type = type; evt.button = 0; evt.mousePosition = new Vector2(5, 5);
        evt.keyCode = key;
        if (ctrl) typeof(Event).GetField("<modifiers>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(evt, EventModifiers.Control);
        return evt;
    }
    private static void Draw(Gizmo gizmo, Event evt)
    {
        ModInputBindings.TestCurrentEvent = () => evt;
        gizmo.GizmoOnGUI(Vector2.zero, 75f, new GizmoRenderParms());
        ModInputBindings.TestCurrentEvent = null;
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void AssertThrows<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { return; } throw new InvalidOperationException(message); }
}
