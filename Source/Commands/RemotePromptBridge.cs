using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Runtime bridge for G2 (RemotePromptSync = 43):
/// - On Host: intercepts WindowStack.Add(FloatMenu / Dialog_Slider) during remote Gizmo execution,
///   parks callbacks in RemotePromptManager, and forwards prompt metadata to the requesting peer.
/// - On Client: pops native FloatMenu / Dialog_Slider locally and returns user selection/value to Host.
/// </summary>
public static class RemotePromptBridge
{
    // A listener can observe prompt boundaries, never replace the confirmation.
    internal static event Action<string, long, int, string, int, int, int>? TargetObserved;

    internal static void ObserveTarget(string stage, long session, int actor, string? key,
        int x = -1, int z = -1, int thing = -1)
    {
        try { TargetObserved?.Invoke(stage, session, actor, key ?? string.Empty, x, z, thing); }
        catch (Exception ex) { Log.WarningOnce($"[RimCoop] Target observer failed: {ex.Message}", 914526); }
    }

    internal readonly record struct ChainedFloatMenuOrigin(
        FloatMenuInvokePayload SourceFloatMenu,
        int ChainedOptionIndex,
        string ChainedOptionLabel,
        long ChainedOptionKey,
        long ChainedLanguageKey);

    private sealed class CaptureScope : IDisposable
    {
        private readonly CaptureScope? _previous;
        public int PeerId { get; }
        public long HostEpoch { get; }
        public int MapId { get; }
        public int[] TargetThingIds { get; }
        public GizmoInvokePayload? SourceGizmo { get; }
        public FloatMenuInvokePayload? SourceFloatMenu { get; }
        public ChainedFloatMenuOrigin? ChainedFloatMenu { get; }
        public bool CapturedAny { get; set; }

        public CaptureScope(
            CaptureScope? previous,
            int peerId,
            long hostEpoch,
            int mapId,
            int[] targetThingIds,
            GizmoInvokePayload? sourceGizmo,
            FloatMenuInvokePayload? sourceFloatMenu,
            ChainedFloatMenuOrigin? chainedFloatMenu)
        {
            _previous = previous;
            PeerId = peerId;
            HostEpoch = hostEpoch;
            MapId = mapId;
            TargetThingIds = targetThingIds;
            SourceGizmo = sourceGizmo;
            SourceFloatMenu = sourceFloatMenu;
            ChainedFloatMenu = chainedFloatMenu;
        }

        public void Dispose()
        {
            _activeCapture = _previous;
        }
    }

    private static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>?> FloatMenuOptionsRef =
        DropdownOptionCapture.OptionsRef;
    private static readonly AccessTools.FieldRef<FloatMenu, string?> FloatMenuTitleRef =
        AccessTools.FieldRefAccess<FloatMenu, string?>("title");
    private static readonly AccessTools.FieldRef<FloatMenu, bool> FloatMenuGivesOrdersRef =
        AccessTools.FieldRefAccess<FloatMenu, bool>("givesColonistOrders");
    private static readonly AccessTools.FieldRef<FloatMenu, bool> FloatMenuVanishDistantRef =
        AccessTools.FieldRefAccess<FloatMenu, bool>("vanishIfMouseDistant");
    private static readonly AccessTools.FieldRef<Dialog_Slider, Action<int>?> SliderConfirmActionRef =
        AccessTools.FieldRefAccess<Dialog_Slider, Action<int>?>("confirmAction");
    private static readonly AccessTools.FieldRef<Dialog_Slider, int> SliderCurValueRef =
        AccessTools.FieldRefAccess<Dialog_Slider, int>("curValue");
    private static readonly AccessTools.FieldRef<Targeter, Action<LocalTargetInfo>?> TargeterActionRef =
        AccessTools.FieldRefAccess<Targeter, Action<LocalTargetInfo>?>("action");
    private static readonly AccessTools.FieldRef<Targeter, Func<LocalTargetInfo, bool>?> TargeterValidatorRef =
        AccessTools.FieldRefAccess<Targeter, Func<LocalTargetInfo, bool>?>("targetValidator");
    private static readonly AccessTools.FieldRef<Targeter, TargetingParameters?> TargeterParamsRef =
        AccessTools.FieldRefAccess<Targeter, TargetingParameters?>("targetParams");
    private static readonly AccessTools.FieldRef<Targeter, Pawn?> TargeterCasterRef =
        AccessTools.FieldRefAccess<Targeter, Pawn?>("caster");
    private static readonly AccessTools.FieldRef<Targeter, Action?> TargeterActionWhenFinishedRef =
        AccessTools.FieldRefAccess<Targeter, Action?>("actionWhenFinished");
    private static readonly AccessTools.FieldRef<Targeter, Func<LocalTargetInfo, ITargetingSource>?> TargeterSourceGetterRef =
        AccessTools.FieldRefAccess<Targeter, Func<LocalTargetInfo, ITargetingSource>?>("targetingSourceGetter");
    private static readonly AccessTools.FieldRef<Targeter, List<Pawn>?> TargeterAdditionalPawnsRef =
        AccessTools.FieldRefAccess<Targeter, List<Pawn>?>("targetingSourceAdditionalPawns");
    private static readonly AccessTools.FieldRef<Targeter, bool> TargeterAllowNonSelectedRef =
        AccessTools.FieldRefAccess<Targeter, bool>("allowNonSelectedTargetingSource");
    private static readonly AccessTools.FieldRef<Targeter, bool> TargeterRequiresAvailableVerbRef =
        AccessTools.FieldRefAccess<Targeter, bool>("requiresAvailableVerb");

    private static CaptureScope? _activeCapture;
    private static bool _hostIsolationPatched;

    private const int MaxPendingMenuGizmoOrigins = 64;
    private static readonly Dictionary<long, (GizmoInvokePayload SourceGizmo, string[] OptionLabels, long[] OptionKeys)> PendingMenuGizmoOrigins = new();
    private static readonly Queue<long> PendingMenuGizmoOriginOrder = new();
    private static readonly Dictionary<long, (FloatMenuInvokePayload SourceFloatMenu, string[] OptionLabels, long[] OptionKeys)> PendingMenuFloatMenuOrigins = new();
    private static readonly Queue<long> PendingMenuFloatMenuOriginOrder = new();

    internal static void ClearPendingMenuGizmoOrigins()
    {
        PendingMenuGizmoOrigins.Clear();
        PendingMenuGizmoOriginOrder.Clear();
        PendingMenuFloatMenuOrigins.Clear();
        PendingMenuFloatMenuOriginOrder.Clear();
    }

    internal static void TrackPendingMenuFloatMenuOrigin(
        long sessionId,
        FloatMenuInvokePayload? sourceFloatMenu,
        RemoteMenuOptionDto[]? options,
        long[]? optionKeys = null)
    {
        if (sessionId <= 0 || sourceFloatMenu is not { } sfm)
            return;

        string[] labels = options == null || options.Length == 0
            ? Array.Empty<string>()
            : Array.ConvertAll(options, static d => d.Label ?? string.Empty);
        long[] keys = optionKeys ?? Array.Empty<long>();

        if (!PendingMenuFloatMenuOrigins.ContainsKey(sessionId))
        {
            while (PendingMenuFloatMenuOriginOrder.Count >= MaxPendingMenuGizmoOrigins)
            {
                long oldest = PendingMenuFloatMenuOriginOrder.Dequeue();
                PendingMenuFloatMenuOrigins.Remove(oldest);
            }
            PendingMenuFloatMenuOriginOrder.Enqueue(sessionId);
        }
        PendingMenuFloatMenuOrigins[sessionId] = (sfm, labels, keys);
    }

    internal static ChainedFloatMenuOrigin? TryConsumeChainedMenuFloatMenuOrigin(long sessionId, int selectedOptionIndex)
    {
        if (!PendingMenuFloatMenuOrigins.Remove(sessionId, out var origin))
            return null;

        string chosenLabel = (selectedOptionIndex >= 0 && selectedOptionIndex < origin.OptionLabels.Length)
            ? origin.OptionLabels[selectedOptionIndex]
            : string.Empty;
        long chosenKey = (selectedOptionIndex >= 0 && selectedOptionIndex < origin.OptionKeys.Length)
            ? origin.OptionKeys[selectedOptionIndex]
            : 0L;
        return new ChainedFloatMenuOrigin(
            origin.SourceFloatMenu,
            selectedOptionIndex,
            chosenLabel,
            chosenKey,
            IntentIdentity.Language);
    }

    internal static void TrackPendingMenuGizmoOrigin(
        long sessionId,
        GizmoInvokePayload? sourceGizmo,
        RemoteMenuOptionDto[]? options,
        long[]? optionKeys = null)
    {
        if (sessionId <= 0 || sourceGizmo is not { } sg)
            return;

        string[] labels = options == null || options.Length == 0
            ? Array.Empty<string>()
            : Array.ConvertAll(options, static d => d.Label ?? string.Empty);
        long[] keys = optionKeys ?? Array.Empty<long>();

        if (!PendingMenuGizmoOrigins.ContainsKey(sessionId))
        {
            while (PendingMenuGizmoOriginOrder.Count >= MaxPendingMenuGizmoOrigins)
            {
                long oldest = PendingMenuGizmoOriginOrder.Dequeue();
                PendingMenuGizmoOrigins.Remove(oldest);
            }
            PendingMenuGizmoOriginOrder.Enqueue(sessionId);
        }
        PendingMenuGizmoOrigins[sessionId] = (sg, labels, keys);
    }

    internal static GizmoInvokePayload? TryConsumeChainedMenuGizmoOrigin(long sessionId, int selectedOptionIndex)
    {
        if (!PendingMenuGizmoOrigins.Remove(sessionId, out var origin))
            return null;

        string chosenLabel = (selectedOptionIndex >= 0 && selectedOptionIndex < origin.OptionLabels.Length)
            ? origin.OptionLabels[selectedOptionIndex]
            : string.Empty;
        long chosenKey = (selectedOptionIndex >= 0 && selectedOptionIndex < origin.OptionKeys.Length)
            ? origin.OptionKeys[selectedOptionIndex]
            : 0L;
        return origin.SourceGizmo with
        {
            RightClickOptionIndex = selectedOptionIndex,
            RightClickOptionLabel = chosenLabel,
            OptionKey = chosenKey != 0L ? chosenKey : origin.SourceGizmo.OptionKey,
            LanguageKey = IntentIdentity.Language
        };
    }

    internal static FloatMenuOption? SelectChainedFloatMenuOption(
        IReadOnlyList<FloatMenuOption?>? rawOptions,
        int optionIndex,
        string? optionLabel,
        long optionKey = 0L,
        long languageKey = 0L)
    {
        if (rawOptions == null || rawOptions.Count == 0)
            return null;

        var nonNull = new List<FloatMenuOption>(rawOptions.Count);
        for (int i = 0; i < rawOptions.Count; i++)
        {
            if (rawOptions[i] is { } o)
                nonNull.Add(o);
        }
        if (nonNull.Count == 0)
            return null;

        if (!string.IsNullOrEmpty(optionLabel) || optionKey != 0L)
        {
            var byIdentity = IntentIdentity.MatchOption(
                nonNull,
                optionLabel ?? string.Empty,
                optionKey,
                languageKey);
            if (byIdentity != null)
                return byIdentity;
        }

        if (optionIndex >= 0 && optionIndex < rawOptions.Count && rawOptions[optionIndex] is { } byRawIdx)
            return byRawIdx;
        if (optionIndex >= 0 && optionIndex < nonNull.Count)
            return nonNull[optionIndex];

        return null;
    }

    /// <summary>
    /// Optional offline test hook capturing unicast Host feedback messages routed via
    /// <see cref="TryRouteHostMessageToPromptPeer"/> without requiring live RimWorld/network state.
    /// </summary>
    internal static Action<int, long, int, string>? TestUnicastMessageOverride;
    internal static Action<int, RemoteCameraJump>? TestCameraJumpOverride;

    public static bool IsCapturingHostPrompt => _activeCapture != null;
    public static bool LastCaptureIntercepted => _lastCaptureIntercepted;
    private static bool _lastCaptureIntercepted;

    /// <summary>
    /// Patches the 4 root Host-side camera jump/world-switch sinks (replacing 8 per-overload patches)
    /// so remote client actions executing under <see cref="EnterHostCapture"/> never jerk the Host's camera (PLAY-02).
    /// </summary>
    internal static void ApplyHostIsolationPatches(Harmony harmony)
    {
        if (_hostIsolationPatched) return;
        _hostIsolationPatched = true;

        var suppressPrefix = new HarmonyMethod(typeof(RemotePromptBridge), nameof(CameraJumper_SuppressDuringHostPrompt_Prefix));
        var tryJumpRoot = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryJump), new[] { typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode) });
        if (tryJumpRoot != null)
            harmony.Patch(tryJumpRoot, prefix: new HarmonyMethod(typeof(RemotePromptBridge), nameof(CameraJumper_TryJump_Prefix)));

        var trySelectRoot = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TrySelect), new[] { typeof(GlobalTargetInfo), typeof(bool) });
        if (trySelectRoot != null)
            harmony.Patch(trySelectRoot, prefix: new HarmonyMethod(typeof(RemotePromptBridge), nameof(CameraJumper_TrySelect_Prefix)));

        var tryHideWorld = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryHideWorld));
        if (tryHideWorld != null)
            harmony.Patch(tryHideWorld, prefix: suppressPrefix);

        var tryShowWorld = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryShowWorld));
        if (tryShowWorld != null)
            harmony.Patch(tryShowWorld, prefix: new HarmonyMethod(typeof(RemotePromptBridge), nameof(CameraJumper_TryShowWorld_Prefix)));

        var startTileTargeting = AccessTools.DeclaredMethod(typeof(TilePicker), nameof(TilePicker.StartTargeting_NewTemp));
        if (startTileTargeting != null)
            harmony.Patch(startTileTargeting, prefix: suppressPrefix);
    }

    internal static bool ShouldSuppressHostCameraJump(bool isHost, bool isCapturingHostPrompt)
    {
        return isHost && isCapturingHostPrompt;
    }

    private static bool CameraJumper_SuppressDuringHostPrompt_Prefix()
    {
        return !ShouldSuppressHostCameraJump(RimCoopSession.IsHost, IsCapturingHostPrompt);
    }

    private static bool CameraJumper_TryJump_Prefix(GlobalTargetInfo __0, CameraJumper.MovementMode __1)
    {
        if (!ShouldSuppressHostCameraJump(RimCoopSession.IsHost, IsCapturingHostPrompt))
            return true;
        TryForwardHostCameraJumpToPromptPeer(__0, isSelect: false, (byte)__1);
        return false;
    }

    private static bool CameraJumper_TrySelect_Prefix(GlobalTargetInfo __0)
    {
        if (!ShouldSuppressHostCameraJump(RimCoopSession.IsHost, IsCapturingHostPrompt))
            return true;
        TryForwardHostCameraJumpToPromptPeer(__0, isSelect: true, (byte)CameraJumper.MovementMode.Pan);
        return false;
    }

    internal static bool TryForwardHostCameraJumpToPromptPeer(GlobalTargetInfo rawTarget, bool isSelect, byte movementMode)
    {
        var scope = _activeCapture;
        if (scope == null || !rawTarget.IsValid)
            return false;

        GlobalTargetInfo target = rawTarget;
        try
        {
            var adjusted = CameraJumper.GetAdjustedTarget(rawTarget);
            if (adjusted.IsValid)
                target = adjusted;
        }
        catch
        {
        }

        RemoteCameraJump jump;
        if (target.HasThing && target.Thing != null && target.Thing.Map != null)
        {
            jump = new RemoteCameraJump(
                scope.HostEpoch, 0, target.Thing.Map.uniqueID, target.Thing.thingIDNumber,
                target.Thing.Position.x, target.Thing.Position.z, -1, -1, 0, isSelect, movementMode);
        }
        else if (target.HasWorldObject && target.WorldObject != null)
        {
            jump = new RemoteCameraJump(
                scope.HostEpoch, 2, -1, -1, 0, 0, target.WorldObject.ID, -1, 0, isSelect, movementMode);
        }
        else if (target.Cell.IsValid && target.Map != null)
        {
            jump = new RemoteCameraJump(
                scope.HostEpoch, 1, target.Map.uniqueID, -1,
                target.Cell.x, target.Cell.z, -1, -1, 0, isSelect, movementMode);
        }
        else if (target.Tile.Valid)
        {
            int layerId = Find.World?.grid != null ? (target.Tile.Layer?.LayerID ?? 0) : 0;
            jump = new RemoteCameraJump(
                scope.HostEpoch, 3, -1, -1, 0, 0, -1, target.Tile.tileId, layerId, isSelect, movementMode);
        }
        else
        {
            return false;
        }

        if (TestCameraJumpOverride != null)
        {
            TestCameraJumpOverride(scope.PeerId, jump);
            return true;
        }

        if (scope.PeerId <= 0 || scope.HostEpoch <= 0)
            return false;

        byte[] wire = RemotePromptProtocol.EncodeCameraJump(jump);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        return true;
    }

    private static bool CameraJumper_TryShowWorld_Prefix(ref bool __result)
    {
        if (IsCapturingHostPrompt)
        {
            __result = true;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Routes a synchronous Host-side <see cref="Messages.Message"/> emitted during a remote client
    /// action exclusively to the requesting peer instead of showing it on Host's screen or broadcasting
    /// it to unrelated peers (PLAY-02).
    /// </summary>
    internal static bool TryRouteHostMessageToPromptPeer(string? text, int mapId = -1)
    {
        var scope = _activeCapture;
        if (scope == null || string.IsNullOrWhiteSpace(text))
            return false;

        int targetMapId = mapId >= 0 ? mapId : scope.MapId;
        if (targetMapId < 0)
            targetMapId = Current.Game?.CurrentMap?.uniqueID ?? 0;

        if (TestUnicastMessageOverride != null)
        {
            TestUnicastMessageOverride(scope.PeerId, scope.HostEpoch, targetMapId, text);
            return true;
        }

        if (scope.PeerId <= 0 || scope.HostEpoch <= 0)
            return false;

        var batch = new VisualEventBatchMessage(
            scope.HostEpoch,
            targetMapId,
            new List<VisualEventEntry>(1)
            {
                new VisualEventEntry(VisualEventKind.Message, text, 0f, 0f, 1f, 0)
            });
        byte[] encoded = SyncWireCodec.EncodeVisualEventBatch(batch);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.VisualEventBatch, encoded);
        return true;
    }

    internal static IDisposable EnterHostCapture(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        GizmoInvokePayload? sourceGizmo = null,
        FloatMenuInvokePayload? sourceFloatMenu = null,
        ChainedFloatMenuOrigin? chainedFloatMenu = null)
    {
        _lastCaptureIntercepted = false;
        _activeCapture = new CaptureScope(_activeCapture, peerId, hostEpoch, mapId, targetThingIds, sourceGizmo, sourceFloatMenu, chainedFloatMenu);
        return _activeCapture;
    }

    internal static void FinishCaptureScope(IDisposable scope)
    {
        if (_activeCapture is { CapturedAny: false } activeScope && UnityData.IsInMainThread)
        {
            TryCaptureActiveMapTargeter(activeScope);
        }
        bool captured = (_activeCapture?.CapturedAny) == true;
        scope.Dispose();
        _lastCaptureIntercepted = captured;
    }

    internal static bool TryInterceptWindowAdd(Window window)
    {
        var scope = _activeCapture;
        if (scope == null || (TestUnicastMessageOverride == null && !UnityData.IsInMainThread))
            return false;

        if (window is FloatMenu menu)
        {
            return TryCaptureFloatMenu(scope, menu);
        }

        if (window is Dialog_Slider slider)
        {
            return TryCaptureSlider(scope, slider);
        }

        if (window is Dialog_MessageBox msgBox)
        {
            return TryCaptureMessageBox(scope, msgBox);
        }

        if (ColonyStateSync.IsTradeSessionWindow(window))
        {
            if (!ColonyStateSync.WindowStack_Add_RemoteDialogTrade_Prefix(window))
            {
                scope.CapturedAny = true;
                return true;
            }
        }

        if (window is Dialog_ChooseNewWanderers wanderersDlg)
        {
            if (WorldEventSync.TryOpenPeerScopedChooseNewWanderersOnHost(wanderersDlg, scope.PeerId))
            {
                scope.CapturedAny = true;
                return true;
            }
        }

        // Hard engine invariant (PLAY-02): remote client Gizmo/FloatMenu/ChoiceLetter/Dialog execution
        // runs on Host inside Root.Update and must NEVER leak ANY Window (including ImmediateWindow or
        // DLC/Mod viewers such as Dialog_EntityCodex) onto the Host's screen. Block WindowStack.Add on
        // Host, and if triggered by a client GizmoInvoke/FloatMenuInvoke, instruct the requesting client
        // to replay locally so the native RimWorld/DLC/Mod Dialog opens on the client.
        if (!scope.CapturedAny && scope.SourceGizmo is { } src)
        {
            var replay = new RemoteLocalGizmoReplay(
                scope.HostEpoch,
                scope.MapId,
                src.SelectedThingIds,
                src.GizmoTypeName,
                src.GizmoLabel,
                src.GizmoOrder,
                src.IsRightClick,
                src.RightClickOptionIndex,
                src.RightClickOptionLabel, src.CommandKey, src.OptionKey, src.LanguageKey);
            byte[] wire = RemotePromptProtocol.EncodeLocalGizmoReplay(replay);
            RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
            scope.CapturedAny = true;
        }
        else if (!scope.CapturedAny && scope.ChainedFloatMenu is { } cfm)
        {
            var fm = cfm.SourceFloatMenu;
            var replay = new RemoteLocalFloatMenuReplay(
                scope.HostEpoch,
                scope.MapId,
                fm.ClickCellX,
                fm.ClickCellZ,
                fm.SelectedPawnIds,
                fm.OptionLabel,
                fm.OptionIndex,
                fm.OptionKey,
                fm.LanguageKey,
                fm.TargetThingId,
                fm.ClickX,
                fm.ClickZ,
                cfm.ChainedOptionIndex,
                cfm.ChainedOptionLabel,
                cfm.ChainedOptionKey,
                cfm.ChainedLanguageKey);
            byte[] wire = RemotePromptProtocol.EncodeLocalFloatMenuReplay(replay);
            RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
            scope.CapturedAny = true;
        }
        else if (!scope.CapturedAny && scope.SourceFloatMenu is { } fm)
        {
            var replay = new RemoteLocalFloatMenuReplay(
                scope.HostEpoch,
                scope.MapId,
                fm.ClickCellX,
                fm.ClickCellZ,
                fm.SelectedPawnIds,
                fm.OptionLabel,
                fm.OptionIndex,
                fm.OptionKey,
                fm.LanguageKey,
                fm.TargetThingId,
                fm.ClickX,
                fm.ClickZ);
            byte[] wire = RemotePromptProtocol.EncodeLocalFloatMenuReplay(replay);
            RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
            scope.CapturedAny = true;
        }

        return true;
    }

    private static bool TryCaptureFloatMenu(CaptureScope scope, FloatMenu menu)
    {
        var rawOptions = FloatMenuOptionsRef(menu);
        if (rawOptions == null || rawOptions.Count == 0)
            return true;

        int count = Math.Min(rawOptions.Count, RemotePromptProtocol.MaxOptions);
        var dtos = new RemoteMenuOptionDto[count];
        var actions = new Action?[count];
        var optionKeys = new long[count];

        for (int i = 0; i < count; i++)
        {
            var opt = rawOptions[i];
            if (opt == null)
            {
                dtos[i] = new RemoteMenuOptionDto(string.Empty, true, string.Empty);
                actions[i] = null;
                optionKeys[i] = 0L;
                continue;
            }
            optionKeys[i] = IntentIdentity.OptionKey(opt);

            string tip = string.Empty;
            if (opt.tooltip is { } tipSignal)
            {
                try
                {
                    tip = (tipSignal.textGetter != null ? tipSignal.textGetter() : tipSignal.text) ?? string.Empty;
                }
                catch
                {
                    tip = tipSignal.text ?? string.Empty;
                }
            }

            bool disabled = opt.Disabled || opt.action == null;
            dtos[i] = new RemoteMenuOptionDto(opt.Label ?? string.Empty, disabled, tip);
            actions[i] = disabled ? null : opt.action;
        }

        long nowMs = Environment.TickCount64;
        long sessionId = RemotePromptManager.Shared.RegisterFloatMenu(
            scope.PeerId, scope.HostEpoch, scope.MapId, scope.TargetThingIds, actions, nowMs);
        TrackPendingMenuGizmoOrigin(sessionId, scope.SourceGizmo, dtos, optionKeys);
        TrackPendingMenuFloatMenuOrigin(sessionId, scope.SourceFloatMenu, dtos, optionKeys);

        string title = FloatMenuTitleRef(menu) ?? string.Empty;
        bool givesOrders = FloatMenuGivesOrdersRef(menu);
        bool vanishDistant = FloatMenuVanishDistantRef(menu);
        var open = new RemoteFloatMenuOpen(
            scope.HostEpoch, sessionId, scope.MapId, scope.TargetThingIds, title, dtos, givesOrders, vanishDistant);
        byte[] wire = RemotePromptProtocol.EncodeFloatMenuOpen(open);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
        return true;
    }

    private static bool TryCaptureSlider(CaptureScope scope, Dialog_Slider slider)
    {
        var confirmAction = SliderConfirmActionRef(slider);
        if (confirmAction == null)
            return true;

        int from = slider.from;
        int to = slider.to;
        int startingValue = SliderCurValueRef(slider);
        RemotePromptProtocol.BuildSliderTextModel(
            from,
            to,
            slider.textGetter,
            out string template,
            out int[] sampleValues,
            out string[] sampleTexts);

        long nowMs = Environment.TickCount64;
        long sessionId = RemotePromptManager.Shared.RegisterSlider(
            scope.PeerId, scope.HostEpoch, scope.MapId, scope.TargetThingIds, from, to, confirmAction, nowMs);

        var open = new RemoteSliderOpen(
            scope.HostEpoch,
            sessionId,
            scope.MapId,
            scope.TargetThingIds,
            from,
            to,
            startingValue,
            slider.roundTo,
            slider.extraBottomSpace,
            template,
            sampleValues,
            sampleTexts);
        byte[] wire = RemotePromptProtocol.EncodeSliderOpen(open);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
        return true;
    }

    private static bool TryCaptureMessageBox(CaptureScope scope, Dialog_MessageBox msgBox)
    {
        if (RemotePromptManager.Shared.ActiveHostEpoch != scope.HostEpoch)
        {
            scope.CapturedAny = true;
            return true;
        }

        Action? btnA = msgBox.buttonAAction ?? msgBox.acceptAction;
        Action? btnB = msgBox.buttonBAction;
        Action? cancel = msgBox.cancelAction;
        bool hasBtnB = !string.IsNullOrEmpty(msgBox.buttonBText) || btnB != null;

        long nowMs = Environment.TickCount64;
        long sessionId = RemotePromptManager.Shared.RegisterMessageBox(
            scope.PeerId, scope.HostEpoch, scope.MapId, scope.TargetThingIds, btnA, btnB, cancel, nowMs);

        var open = new RemoteMessageBoxOpen(
            scope.HostEpoch,
            sessionId,
            scope.MapId,
            scope.TargetThingIds,
            msgBox.text.RawText ?? msgBox.text.ToString() ?? string.Empty,
            msgBox.title ?? string.Empty,
            msgBox.buttonAText ?? string.Empty,
            msgBox.buttonBText ?? string.Empty,
            msgBox.buttonADestructive,
            hasBtnB,
            cancel != null);
        byte[] wire = RemotePromptProtocol.EncodeMessageBoxOpen(open);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
        return true;
    }

    private static bool TryCaptureActiveMapTargeter(CaptureScope scope)
    {
        var targeter = Find.MapUI?.targeter;
        if (targeter == null || !targeter.IsTargeting) return false;
        int capturedMapId = Find.CurrentMap?.uniqueID ?? scope.MapId;
        if (capturedMapId < 0) return false;

        var source = targeter.targetingSource;
        var action = TargeterActionRef(targeter);
        if (source == null && action == null) return false;

        var tp = source?.targetParams ?? TargeterParamsRef(targeter);
        var caster = source?.CasterPawn ?? TargeterCasterRef(targeter);
        var validator = TargeterValidatorRef(targeter);
        var actionWhenFinished = TargeterActionWhenFinishedRef(targeter);
        var sourceGetter = TargeterSourceGetterRef(targeter);
        var additionalPawns = TargeterAdditionalPawnsRef(targeter) is { Count: > 0 } extraPawns
            ? new List<Pawn>(extraPawns)
            : null;
        bool allowNonSelected = TargeterAllowNonSelectedRef(targeter);
        bool requiresAvailableVerb = TargeterRequiresAvailableVerbRef(targeter);

        var visual = TargetVisualBridge.Capture(action, caster);
        int actorId = caster?.thingIDNumber ?? (scope.TargetThingIds.Length == 1 ? scope.TargetThingIds[0] : -1);
        long sessionId = 0;
        var previewMap = Find.CurrentMap;
        int owner = scope.PeerId;
        var preview = TargetVisualBridge.BindHostPreview(action, visual, caster, previewMap);
        var previewStop = TargetVisualBridge.BindHostPreviewStop(action, visual, caster, previewMap);
        void RefreshPreview(LocalTargetInfo point)
        {
            if (preview == null) return;
            try
            {
                if (caster == null || previewMap == null || previewMap.Disposed || !caster.Spawned ||
                    caster.Map != previewMap || !point.IsValid || !point.Cell.InBounds(previewMap) ||
                    !PeerPermissionManager.Shared.CanControl(owner) ||
                    !MirrorInteractionGuard.CanPeerMutateEntityOnHost(owner, caster) ||
                    !MirrorInteractionGuard.CanPeerTargetOnHost(owner, capturedMapId, point.Cell.x,
                        point.Cell.z, point.Thing?.thingIDNumber ?? -1)) return;
                preview(point);
            }
            catch (Exception ex)
            {
                preview = null;
                TargetVisualBridge.Warn(visual!.Channel, ex);
            }
        }

        // Detach callbacks cleanly from the temporary RemoteActionContext Targeter without invoking cancel hooks.
        targeter.targetingSource = null;
        TargeterActionRef(targeter) = null;

        void Continuation(int cellX, int cellZ, int targetThingId)
        {
            var liveMap = FindMap(capturedMapId);
            if (liveMap == null) return;
            if (!TryResolveLocalTarget(liveMap, cellX, cellZ, targetThingId, out var localTarget))
                return;

            if (source != null)
            {
                if (!source.ValidateTarget(localTarget, showMessages: false)) return;
                source.OrderForceTarget(localTarget);
                ObserveTarget("executed", sessionId, actorId, visual?.Definition, cellX, cellZ, targetThingId);

                var nextSource = sourceGetter?.Invoke(localTarget) ?? source.DestinationSelector;
                if (nextSource != null && Find.Targeter != null && !Find.Targeter.IsTargeting)
                {
                    Find.Targeter.BeginTargeting(
                        nextSource,
                        source,
                        allowNonSelected,
                        null,
                        actionWhenFinished,
                        requiresAvailableVerb);
                    return;
                }

                if (additionalPawns != null)
                {
                    for (int i = 0; i < additionalPawns.Count; i++)
                    {
                        var extraVerb = GetAdditionalTargetingVerb(additionalPawns[i], source);
                        if (extraVerb != null && extraVerb.ValidateTarget(localTarget, showMessages: false))
                            extraVerb.OrderForceTarget(localTarget);
                    }
                }

                if (Find.Targeter == null || !Find.Targeter.IsTargeting)
                    actionWhenFinished?.Invoke();
            }
            else if (action != null)
            {
                if (tp != null && !tp.CanTarget(localTarget.ToTargetInfo(liveMap))) return;
                if (validator != null && !validator(localTarget)) return;
                // Confirmation may arrive before the first cursor sample, or after a dropped update.
                RefreshPreview(localTarget);
                action(localTarget);
                ObserveTarget("executed", sessionId, actorId, visual?.Definition, cellX, cellZ, targetThingId);
                if (Find.Targeter == null || !Find.Targeter.IsTargeting)
                    actionWhenFinished?.Invoke();
            }
        }

        var dto = PackTargetingParameters(tp, caster);
        long nowMs = Environment.TickCount64;
        sessionId = RemotePromptManager.Shared.RegisterMapTarget(
            scope.PeerId, scope.HostEpoch, capturedMapId, scope.TargetThingIds, Continuation, nowMs);
        ObserveTarget("opened", sessionId, actorId, visual?.Definition);

        if (preview != null && previewMap != null)
        {
            RemotePromptManager.Shared.AttachMapPreview(sessionId, (x, z, id) =>
            {
                try
                {
                    if (preview == null || Find.CurrentMap != previewMap || previewMap.Disposed ||
                        !MirrorWorldBootstrap.CanControl(owner) || !new IntVec3(x, 0, z).InBounds(previewMap)) return;
                    // The native preparation slot belongs to the caster. Don't take
                    // it over when the host is aiming with that very same pawn.
                    if (Find.MapUI?.targeter is { IsTargeting: true } local &&
                        ReferenceEquals(local.targetingSource?.CasterPawn ?? TargeterCasterRef(local), caster)) return;
                    if (TryResolveLocalTarget(previewMap, x, z, id, out var point))
                    {
                        RefreshPreview(point);
                        if (TargetObserved != null) ObserveTarget("aim", sessionId, actorId, visual?.Definition, x, z, id);
                    }
                }
                catch (Exception ex)
                {
                    preview = null;
                    TargetVisualBridge.Warn(visual!.Channel, ex);
                }
            }, () =>
            {
                try
                {
                    if (previewMap != null && !previewMap.Disposed)
                        previewStop?.Invoke();
                }
                catch (Exception ex)
                {
                    if (visual != null)
                        TargetVisualBridge.Warn(visual.Channel, ex);
                }
            });
        }
        var open = new RemoteMapTargetOpen(scope.HostEpoch, sessionId, capturedMapId, scope.TargetThingIds, dto,
            visual);
        byte[] wire = RemotePromptProtocol.EncodeMapTargetOpen(open);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
        return true;
    }

    internal static bool TryInterceptWorldTargeter(
        Func<GlobalTargetInfo, bool> worldAction,
        bool canTargetTiles,
        bool closeWorldTabWhenFinished,
        Func<GlobalTargetInfo, bool>? canSelectTarget,
        PlanetTile? originForClosest,
        bool showCancelButton)
    {
        var scope = _activeCapture;
        if (scope == null || !UnityData.IsInMainThread)
            return false;

        int originTileId = -1;
        int originLayerId = 0;
        if (originForClosest is { Valid: true } origin)
        {
            originTileId = origin.tileId;
            originLayerId = Find.World?.grid != null ? (origin.Layer?.LayerID ?? 0) : 0;
        }

        RegisterAndSendWorldTarget(
            scope,
            worldAction,
            canTargetTiles,
            closeWorldTabWhenFinished,
            canSelectTarget,
            originTileId,
            originLayerId,
            showCancelButton,
            repromptDepth: 0);
        return true;
    }

    private static void RegisterAndSendWorldTarget(
        CaptureScope scope,
        Func<GlobalTargetInfo, bool> worldAction,
        bool canTargetTiles,
        bool closeWorldTabWhenFinished,
        Func<GlobalTargetInfo, bool>? canSelectTarget,
        int originTileId,
        int originLayerId,
        bool showCancelButton,
        int repromptDepth)
    {
        void Continuation(int tileId, int layerId, int worldObjectId)
        {
            if (!TryResolveGlobalTarget(tileId, layerId, worldObjectId, out var globalTarget))
                return;

            bool finished = false;
            if (canSelectTarget == null || canSelectTarget(globalTarget))
            {
                finished = worldAction(globalTarget);
            }

            // If Host rejected the clicked tile/object without popping a FloatMenu (e.g. out of fuel range),
            // re-arm world targeting on the Client up to a bounded retry depth so UX matches single-player.
            if (!finished && _activeCapture is { CapturedAny: false } activeInner && repromptDepth < 8)
            {
                RegisterAndSendWorldTarget(
                    activeInner,
                    worldAction,
                    canTargetTiles,
                    closeWorldTabWhenFinished,
                    canSelectTarget,
                    originTileId,
                    originLayerId,
                    showCancelButton,
                    repromptDepth + 1);
            }
        }

        long nowMs = Environment.TickCount64;
        long sessionId = RemotePromptManager.Shared.RegisterWorldTarget(
            scope.PeerId, scope.HostEpoch, scope.MapId, scope.TargetThingIds, Continuation, nowMs);

        var open = new RemoteWorldTargetOpen(
            scope.HostEpoch,
            sessionId,
            scope.MapId,
            scope.TargetThingIds,
            canTargetTiles,
            closeWorldTabWhenFinished,
            originTileId,
            originLayerId,
            showCancelButton);
        byte[] wire = RemotePromptProtocol.EncodeWorldTargetOpen(open);
        RimCoopSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
    }

    internal static void ApplyActiveMapTarget(
        Targeter? targeter,
        Map map,
        LocalTargetInfo target,
        Func<ITargetingSource, Map, LocalTargetInfo, LocalTargetInfo>? resolveTarget = null)
    {
        if (targeter == null || !targeter.IsTargeting) return;

        var source = targeter.targetingSource;
        var action = TargeterActionRef(targeter);
        var parameters = source?.targetParams ?? TargeterParamsRef(targeter);
        var validator = TargeterValidatorRef(targeter);
        var actionWhenFinished = TargeterActionWhenFinishedRef(targeter);
        var sourceGetter = TargeterSourceGetterRef(targeter);
        var additionalPawns = TargeterAdditionalPawnsRef(targeter) is { Count: > 0 } extraPawns
            ? new List<Pawn>(extraPawns)
            : null;
        bool allowNonSelected = TargeterAllowNonSelectedRef(targeter);
        bool requiresAvailableVerb = TargeterRequiresAvailableVerbRef(targeter);

        // Detach stage-1 callbacks without invoking finish/cancel hooks so FinishCaptureScope
        // only captures a genuinely chained stage-2 targeter started by execution below.
        targeter.targetingSource = null;
        TargeterActionRef(targeter) = null;

        if (source != null)
        {
            if (resolveTarget != null)
                target = resolveTarget(source, map, target);
            if (!target.IsValid || !source.ValidateTarget(target, showMessages: false)) return;
            source.OrderForceTarget(target);

            var nextSource = sourceGetter?.Invoke(target) ?? source.DestinationSelector;
            if (nextSource != null && !targeter.IsTargeting)
            {
                targeter.BeginTargeting(
                    nextSource,
                    source,
                    allowNonSelected,
                    null,
                    actionWhenFinished,
                    requiresAvailableVerb);
                return;
            }

            if (additionalPawns != null)
            {
                for (int i = 0; i < additionalPawns.Count; i++)
                {
                    var extraVerb = GetAdditionalTargetingVerb(additionalPawns[i], source);
                    if (extraVerb != null && extraVerb.ValidateTarget(target, showMessages: false))
                        extraVerb.OrderForceTarget(target);
                }
            }
            else if (!source.CasterIsPawn && Find.Selector?.SelectedObjects is { Count: > 0 } selectedObjects)
            {
                for (int i = 0; i < selectedObjects.Count; i++)
                {
                    if (selectedObjects[i] is Building_Turret turret &&
                        !ReferenceEquals(turret, source.Caster) &&
                        turret.Spawned &&
                        turret.Map == map)
                    {
                        turret.OrderAttack(target);
                    }
                }
            }

            if (!targeter.IsTargeting)
                actionWhenFinished?.Invoke();
        }
        else if (action != null)
        {
            if (parameters == null || !parameters.CanTarget(target.ToTargetInfo(map))) return;
            if (validator != null && !validator(target)) return;
            action(target);
            if (!targeter.IsTargeting)
                actionWhenFinished?.Invoke();
        }
    }

    internal static Verb? GetAdditionalTargetingVerb(Pawn? pawn, ITargetingSource primarySource)
    {
        if (pawn == null || primarySource.GetVerb is not { } refVerb) return null;
        var eqVerbs = pawn.equipment?.AllEquipmentVerbs;
        if (eqVerbs != null)
        {
            foreach (var v in eqVerbs)
            {
                if (v?.verbProps == refVerb.verbProps && v.Available())
                    return v;
            }
        }
        var apVerbs = pawn.apparel?.AllApparelVerbs;
        if (apVerbs != null)
        {
            foreach (var v in apVerbs)
            {
                if (v?.verbProps == refVerb.verbProps && v.Available())
                    return v;
            }
        }
        return null;
    }

    private static bool TryResolveLocalTarget(Map map, int cellX, int cellZ, int targetThingId, out LocalTargetInfo target)
    {
        target = LocalTargetInfo.Invalid;
        if (targetThingId >= 0)
        {
            var thing = FindThingOnMap(map, targetThingId);
            if (thing == null || !thing.Spawned) return false;
            target = new LocalTargetInfo(thing);
            return true;
        }

        var cell = new IntVec3(cellX, 0, cellZ);
        if (!cell.InBounds(map)) return false;
        target = new LocalTargetInfo(cell);
        return true;
    }

    private static bool TryResolveGlobalTarget(int tileId, int layerId, int worldObjectId, out GlobalTargetInfo target)
    {
        target = GlobalTargetInfo.Invalid;
        if (worldObjectId >= 0)
        {
            var allObjects = Find.WorldObjects?.AllWorldObjects;
            if (allObjects == null) return false;
            for (int i = 0; i < allObjects.Count; i++)
            {
                if (allObjects[i] != null && allObjects[i].ID == worldObjectId)
                {
                    target = new GlobalTargetInfo(allObjects[i]);
                    return true;
                }
            }
            return false;
        }

        if (tileId < 0) return false;
        var tile = new PlanetTile(tileId, Math.Max(0, layerId));
        if (!tile.Valid) return false;
        target = new GlobalTargetInfo(tile);
        return true;
    }

    internal static RemoteTargetingParamsDto PackTargetingParameters(TargetingParameters? tp, Pawn? caster)
    {
        if (tp == null)
        {
            return new RemoteTargetingParamsDto(
                Flags: (1UL << 0) | (1UL << 1) | (1UL << 2) | (1UL << 4),
                ThingCategory: (int)ThingCategory.None,
                MapBoundsContractedBy: 0,
                TargetSpecificThingId: -1,
                CasterPawnId: caster?.thingIDNumber ?? -1,
                OnlyTargetFactionIds: Array.Empty<int>());
        }

        ulong f = 0;
        void SetBit(int bit, bool val) { if (val) f |= 1UL << bit; }
        SetBit(0, tp.canTargetLocations);
        SetBit(1, tp.canTargetSelf);
        SetBit(2, tp.canTargetPawns);
        SetBit(3, tp.canTargetFires);
        SetBit(4, tp.canTargetBuildings);
        SetBit(5, tp.canTargetItems);
        SetBit(6, tp.canTargetAnimals);
        SetBit(7, tp.canTargetHumans);
        SetBit(8, tp.canTargetMechs);
        SetBit(9, tp.canTargetPlants);
        SetBit(10, tp.canTargetSubhumans);
        SetBit(11, tp.canTargetEntities);
        SetBit(12, tp.onlyTargetFlammables);
        SetBit(13, tp.mustBeSelectable);
        SetBit(14, tp.neverTargetDoors);
        SetBit(15, tp.neverTargetIncapacitated);
        SetBit(16, tp.neverTargetHostileFaction);
        SetBit(17, tp.onlyTargetSameIdeo);
        SetBit(18, tp.onlyTargetThingsAffectingRegions);
        SetBit(19, tp.onlyTargetDamagedThings);
        SetBit(20, tp.mapObjectTargetsMustBeAutoAttackable);
        SetBit(21, tp.onlyTargetIncapacitatedPawns);
        SetBit(22, tp.onlyTargetColonistsOrPrisoners);
        SetBit(23, tp.onlyTargetColonistsOrPrisonersOrSlaves);
        SetBit(24, tp.onlyTargetColonistsOrPrisonersOrSlavesAllowMinorMentalBreaks);
        SetBit(25, tp.onlyTargetControlledPawns);
        SetBit(26, tp.onlyTargetColonists);
        SetBit(27, tp.onlyTargetPrisonersOfColony);
        SetBit(28, tp.onlyTargetPsychicSensitive);
        SetBit(29, tp.onlyTargetAnimaTrees);
        SetBit(30, tp.canTargetBloodfeeders);
        SetBit(31, tp.onlyRepairableMechs);
        SetBit(32, tp.onlyTargetDoors);
        SetBit(33, tp.canTargetCorpses);
        SetBit(34, tp.onlyTargetCorpses);

        int[] factionIds = Array.Empty<int>();
        if (tp.onlyTargetFactions is { Count: > 0 } factions)
        {
            var ids = new List<int>(Math.Min(factions.Count, RemotePromptProtocol.MaxTargetFactions));
            for (int i = 0; i < factions.Count && ids.Count < RemotePromptProtocol.MaxTargetFactions; i++)
            {
                if (factions[i] != null)
                    ids.Add(factions[i].loadID);
            }
            if (ids.Count > 0) factionIds = ids.ToArray();
        }

        return new RemoteTargetingParamsDto(
            Flags: f,
            ThingCategory: (int)tp.thingCategory,
            MapBoundsContractedBy: Math.Clamp(tp.mapBoundsContractedBy, 0, 256),
            TargetSpecificThingId: tp.targetSpecificThing?.thingIDNumber ?? -1,
            CasterPawnId: caster?.thingIDNumber ?? -1,
            OnlyTargetFactionIds: factionIds);
    }

    internal static TargetingParameters UnpackTargetingParameters(RemoteTargetingParamsDto dto, Map? map, out Pawn? caster)
    {
        caster = null;
        if (map != null && dto.CasterPawnId >= 0)
            caster = FindThingOnMap(map, dto.CasterPawnId) as Pawn;

        ulong f = dto.Flags;
        bool GetBit(int bit) => (f & (1UL << bit)) != 0;

        var tp = new TargetingParameters
        {
            canTargetLocations = GetBit(0),
            canTargetSelf = GetBit(1),
            canTargetPawns = GetBit(2),
            canTargetFires = GetBit(3),
            canTargetBuildings = GetBit(4),
            canTargetItems = GetBit(5),
            canTargetAnimals = GetBit(6),
            canTargetHumans = GetBit(7),
            canTargetMechs = GetBit(8),
            canTargetPlants = GetBit(9),
            canTargetSubhumans = GetBit(10),
            canTargetEntities = GetBit(11),
            onlyTargetFlammables = GetBit(12),
            mustBeSelectable = GetBit(13),
            neverTargetDoors = GetBit(14),
            neverTargetIncapacitated = GetBit(15),
            neverTargetHostileFaction = GetBit(16),
            onlyTargetSameIdeo = GetBit(17),
            onlyTargetThingsAffectingRegions = GetBit(18),
            onlyTargetDamagedThings = GetBit(19),
            mapObjectTargetsMustBeAutoAttackable = GetBit(20),
            onlyTargetIncapacitatedPawns = GetBit(21),
            onlyTargetColonistsOrPrisoners = GetBit(22),
            onlyTargetColonistsOrPrisonersOrSlaves = GetBit(23),
            onlyTargetColonistsOrPrisonersOrSlavesAllowMinorMentalBreaks = GetBit(24),
            onlyTargetControlledPawns = GetBit(25),
            onlyTargetColonists = GetBit(26),
            onlyTargetPrisonersOfColony = GetBit(27),
            onlyTargetPsychicSensitive = GetBit(28),
            onlyTargetAnimaTrees = GetBit(29),
            canTargetBloodfeeders = GetBit(30),
            onlyRepairableMechs = GetBit(31),
            onlyTargetDoors = GetBit(32),
            canTargetCorpses = GetBit(33),
            onlyTargetCorpses = GetBit(34),
            thingCategory = dto.ThingCategory is >= 0 and <= byte.MaxValue &&
                            Enum.IsDefined(typeof(ThingCategory), (byte)dto.ThingCategory)
                ? (ThingCategory)(byte)dto.ThingCategory
                : ThingCategory.None,
            mapBoundsContractedBy = Math.Clamp(dto.MapBoundsContractedBy, 0, 256),
            targetSpecificThing = map != null && dto.TargetSpecificThingId >= 0
                ? FindThingOnMap(map, dto.TargetSpecificThingId)
                : null
        };

        if (dto.OnlyTargetFactionIds is { Length: > 0 } fids)
        {
            var allFactions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
            if (allFactions != null)
            {
                var matched = new List<Faction>(fids.Length);
                for (int i = 0; i < fids.Length; i++)
                {
                    for (int j = 0; j < allFactions.Count; j++)
                    {
                        if (allFactions[j] != null && allFactions[j].loadID == fids[i])
                        {
                            matched.Add(allFactions[j]);
                            break;
                        }
                    }
                }
                if (matched.Count > 0) tp.onlyTargetFactions = matched;
            }
        }

        return tp;
    }

    public static void HandleOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return;
        if (!RemotePromptProtocol.TryPeekKind(payload, out var kind)) return;

        long nowMs = Environment.TickCount64;
        long activeEpoch = RimCoopSession.HostEpoch;
        if (activeEpoch <= 0) return;

        if (kind == RemotePromptKind.FloatMenuSelect &&
            RemotePromptProtocol.TryDecodeFloatMenuSelect(payload, out var menuReply))
        {
            if (menuReply.HostEpoch != activeEpoch) return;
            var chainedGizmo = TryConsumeChainedMenuGizmoOrigin(menuReply.PromptSessionId, menuReply.OptionIndex);
            var chainedFloatMenu = TryConsumeChainedMenuFloatMenuOrigin(menuReply.PromptSessionId, menuReply.OptionIndex);
            if (!RemotePromptManager.Shared.TryConsumeFloatMenu(peerId, menuReply, nowMs, out var target, out var action) ||
                action == null)
                return;

            ExecuteWithTargetContext(peerId, activeEpoch, target, action, chainedGizmo, chainedFloatMenu);
            return;
        }

        if (kind == RemotePromptKind.SliderConfirm &&
            RemotePromptProtocol.TryDecodeSliderConfirm(payload, out var sliderReply))
        {
            if (sliderReply.HostEpoch != activeEpoch) return;
            if (!RemotePromptManager.Shared.TryConsumeSlider(peerId, sliderReply, nowMs, out var target, out var confirmAction, out int value) ||
                confirmAction == null)
                return;

            ExecuteWithTargetContext(peerId, activeEpoch, target, () => confirmAction(value));
            return;
        }

        if (kind == RemotePromptKind.MapTargetPreview)
        {
            if (RemotePromptProtocol.TryDecodeMapTargetPreview(payload, out var point) && point.HostEpoch == activeEpoch)
                RemotePromptManager.Shared.UpdateMapPreview(peerId, point, nowMs);
            return;
        }

        if (kind == RemotePromptKind.MapTargetConfirm &&
            RemotePromptProtocol.TryDecodeMapTargetConfirm(payload, out var mapReply))
        {
            if (mapReply.HostEpoch != activeEpoch) return;
            if (!RemotePromptManager.Shared.TryConsumeMapTarget(peerId, mapReply, nowMs, out var target, out var confirmTarget) ||
                confirmTarget == null)
                return;
            if (!MirrorInteractionGuard.CanPeerTargetOnHost(peerId, target.MapId, mapReply.CellX, mapReply.CellZ, mapReply.TargetThingId))
                return;

            ExecuteWithTargetContext(
                peerId,
                activeEpoch,
                target,
                () => confirmTarget(mapReply.CellX, mapReply.CellZ, mapReply.TargetThingId));
            return;
        }

        if (kind == RemotePromptKind.WorldTargetConfirm &&
            RemotePromptProtocol.TryDecodeWorldTargetConfirm(payload, out var worldReply))
        {
            if (worldReply.HostEpoch != activeEpoch) return;
            if (!RemotePromptManager.Shared.TryConsumeWorldTarget(peerId, worldReply, nowMs, out var target, out var confirmWorld) ||
                confirmWorld == null)
                return;
            if (worldReply.WorldObjectId >= 0)
            {
                var targetWo = EntityLookup.FindUniqueWorldObject(worldReply.WorldObjectId);
                if (targetWo != null && !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, targetWo))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    return;
                }
            }

            ExecuteWithTargetContext(
                peerId,
                activeEpoch,
                target,
                () => confirmWorld(worldReply.TileId, worldReply.LayerId, worldReply.WorldObjectId));
            return;
        }

        if (kind == RemotePromptKind.MessageBoxResponse &&
            RemotePromptProtocol.TryDecodeMessageBoxResponse(payload, out var boxReply))
        {
            if (boxReply.HostEpoch != activeEpoch) return;
            if (!RemotePromptManager.Shared.TryConsumeMessageBox(peerId, boxReply, nowMs, out var target, out var action))
                return;
            if (action != null)
                ExecuteWithTargetContext(peerId, activeEpoch, target, action);
        }
    }

    private static void ExecuteWithTargetContext(
        int peerId,
        long hostEpoch,
        PromptTargetContext target,
        Action callback,
        GizmoInvokePayload? sourceGizmo = null,
        ChainedFloatMenuOrigin? chainedFloatMenu = null)
    {
        if (target.MapId < 0)
        {
            if (peerId > 0 && target.TargetThingIds.Length > 0)
            {
                for (int i = 0; i < target.TargetThingIds.Length; i++)
                {
                    var wo = EntityLookup.FindUniqueWorldObject(target.TargetThingIds[i]);
                    if (wo != null && !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(peerId, wo))
                    {
                        MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                        return;
                    }
                }
            }
            try
            {
                // Isolate Host Selector, DesignatorManager, Targeter, currentMapIndex, CameraDriver & WorldRenderMode
                // so world-to-map landing continuations (e.g. MapParent "LandInExistingMap") never interfere with Host UI.
                using var maplessCtx = RemoteActionContext.EnterMapless();
                using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
                var captureScope = EnterHostCapture(peerId, hostEpoch, -1, target.TargetThingIds, sourceGizmo: sourceGizmo, chainedFloatMenu: chainedFloatMenu);
                try
                {
                    callback();
                }
                finally
                {
                    FinishCaptureScope(captureScope);
                }

                if (!LastCaptureIntercepted)
                {
                    if (target.TargetThingIds.Length > 0)
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimCoop.Commands] Mapless remote prompt callback from peer {peerId} failed: {ex.Message}");
            }
            return;
        }

        var map = FindMap(target.MapId);
        if (map == null) return;

        var things = new List<Thing>(target.TargetThingIds.Length);
        for (int i = 0; i < target.TargetThingIds.Length; i++)
        {
            var t = FindThingOnMap(map, target.TargetThingIds[i]);
            if (t != null && t.Spawned)
            {
                if (peerId > 0 && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, t))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(peerId);
                    return;
                }
                things.Add(t);
            }
        }

        try
        {
            using var actionCtx = RemoteActionContext.Enter(map, things);
            if (actionCtx == null) return;

            var prevJobIds = new int[things.Count];
            for (int i = 0; i < things.Count; i++)
                prevJobIds[i] = things[i] is Pawn pBefore ? (pBefore.CurJob?.loadID ?? -1) : -1;

            using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
            var captureScope = EnterHostCapture(peerId, hostEpoch, map.uniqueID, target.TargetThingIds, sourceGizmo: sourceGizmo, chainedFloatMenu: chainedFloatMenu);
            try
            {
                callback();
            }
            finally
            {
                FinishCaptureScope(captureScope);
            }

            if (peerId > 0)
            {
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is Pawn pAfter && pAfter.CurJob is { loadID: >= 0 } curJob && curJob.loadID != prevJobIds[i])
                        ColonyStateSync.TrackRemoteOrderedTradeJob(pAfter, curJob.loadID, peerId, curJob.def?.defName);
                }
            }

            if (!LastCaptureIntercepted)
            {
                for (int i = 0; i < things.Count; i++)
                {
                    var t = things[i];
                    if (t != null && t.Spawned && t.Map != null && t is not Pawn)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
                    }
                }
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] Remote prompt callback from peer {peerId} failed: {ex.Message}");
        }
    }

    public static void HandleOnClient(long expectedHostEpoch, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady)
            return;
        if (!RemotePromptProtocol.TryPeekKind(payload, out var kind)) return;

        if (kind == RemotePromptKind.FloatMenuOpen &&
            RemotePromptProtocol.TryDecodeFloatMenuOpen(payload, out var menuOpen) && menuOpen != null)
        {
            if (menuOpen.HostEpoch != expectedHostEpoch) return;
            ShowClientFloatMenu(menuOpen);
            return;
        }

        if (kind == RemotePromptKind.SliderOpen &&
            RemotePromptProtocol.TryDecodeSliderOpen(payload, out var sliderOpen) && sliderOpen != null)
        {
            if (sliderOpen.HostEpoch != expectedHostEpoch) return;
            ShowClientSlider(sliderOpen);
            return;
        }

        if (kind == RemotePromptKind.MapTargetOpen &&
            RemotePromptProtocol.TryDecodeMapTargetOpen(payload, out var mapOpen) && mapOpen != null)
        {
            if (mapOpen.HostEpoch != expectedHostEpoch) return;
            ShowClientMapTargeter(mapOpen);
            return;
        }

        if (kind == RemotePromptKind.WorldTargetOpen &&
            RemotePromptProtocol.TryDecodeWorldTargetOpen(payload, out var worldOpen) && worldOpen != null)
        {
            if (worldOpen.HostEpoch != expectedHostEpoch) return;
            ShowClientWorldTargeter(worldOpen);
            return;
        }

        if (kind == RemotePromptKind.LocalGizmoReplay &&
            RemotePromptProtocol.TryDecodeLocalGizmoReplay(payload, out var replay) && replay != null)
        {
            if (replay.HostEpoch != expectedHostEpoch) return;
            ReplayLocalGizmoOnClient(replay);
            return;
        }

        if (kind == RemotePromptKind.LocalFloatMenuReplay &&
            RemotePromptProtocol.TryDecodeLocalFloatMenuReplay(payload, out var menuReplay) && menuReplay != null)
        {
            if (menuReplay.HostEpoch != expectedHostEpoch) return;
            ReplayLocalFloatMenuOnClient(menuReplay);
            return;
        }

        if (kind == RemotePromptKind.MessageBoxOpen &&
            RemotePromptProtocol.TryDecodeMessageBoxOpen(payload, out var boxOpen) && boxOpen != null)
        {
            if (boxOpen.HostEpoch != expectedHostEpoch) return;
            ShowClientMessageBox(boxOpen);
            return;
        }

        if (kind == RemotePromptKind.CameraJump &&
            RemotePromptProtocol.TryDecodeCameraJump(payload, out var camJump))
        {
            if (camJump.HostEpoch != expectedHostEpoch) return;
            ApplyClientCameraJump(camJump);
        }
    }

    private static void ApplyClientCameraJump(in RemoteCameraJump jump)
    {
        GlobalTargetInfo target = GlobalTargetInfo.Invalid;
        switch (jump.TargetKind)
        {
            case 0: // Thing on Map
            {
                var map = FindMap(jump.MapId);
                if (map == null) return;
                var thing = FindThingOnMap(map, jump.ThingId);
                if (thing != null && thing.Spawned)
                {
                    target = new GlobalTargetInfo(thing);
                }
                else
                {
                    var cell = new IntVec3(jump.CellX, 0, jump.CellZ);
                    if (cell.InBounds(map))
                        target = new GlobalTargetInfo(cell, map);
                }
                break;
            }
            case 1: // Map Cell
            {
                var map = FindMap(jump.MapId);
                if (map == null) return;
                var cell = new IntVec3(jump.CellX, 0, jump.CellZ);
                if (cell.InBounds(map))
                    target = new GlobalTargetInfo(cell, map);
                break;
            }
            case 2: // WorldObject
            {
                var wo = EntityLookup.FindUniqueWorldObject(jump.WorldObjectId);
                if (wo != null && wo.Spawned)
                    target = new GlobalTargetInfo(wo);
                break;
            }
            case 3: // World Tile
            {
                var tile = new PlanetTile(jump.TileId, jump.LayerId);
                if (tile.Valid)
                    target = new GlobalTargetInfo(tile);
                break;
            }
        }

        if (!target.IsValid) return;
        if (jump.IsSelect)
        {
            CameraJumper.TrySelect(target);
        }
        else
        {
            var mode = jump.MovementMode == (byte)CameraJumper.MovementMode.Cut
                ? CameraJumper.MovementMode.Cut
                : CameraJumper.MovementMode.Pan;
            CameraJumper.TryJump(target, mode);
        }
    }

    private static void ReplayLocalGizmoOnClient(RemoteLocalGizmoReplay replay)
    {
        if (replay.SelectedThingIds == null || replay.SelectedThingIds.Length == 0) return;

        var request = new GizmoInvokePayload(replay.HostEpoch, replay.MapId, 1, replay.SelectedThingIds,
            replay.GizmoTypeName, replay.GizmoLabel, replay.GizmoOrder, false, 0, 0, -1,
            CommandKey: replay.CommandKey, LanguageKey: replay.LanguageKey);

        var matchedCmds = new List<Command>(replay.SelectedThingIds.Length);
        if (replay.MapId < 0)
        {
            // World-object gizmo replay across all selected WorldObjects (MapId == -1)
            var allWo = Find.WorldObjects?.AllWorldObjects;
            if (allWo == null) return;
            for (int s = 0; s < replay.SelectedThingIds.Length; s++)
            {
                int wantId = replay.SelectedThingIds[s];
                for (int i = 0; i < allWo.Count; i++)
                {
                    var wo = allWo[i];
                    if (wo != null && wo.ID == wantId && !wo.Destroyed)
                    {
                        var cmd = NativeUniversalExecutors.MatchIdentifiedCommand(
                            wo.GetGizmos().Where(g => g is not Designator), request);
                        if (cmd != null && !cmd.Disabled)
                            matchedCmds.Add(cmd);
                        break;
                    }
                }
            }
        }
        else
        {
            var map = FindMap(replay.MapId);
            if (map == null || Find.CurrentMap != map) return;

            for (int s = 0; s < replay.SelectedThingIds.Length; s++)
            {
                var thing = FindThingOnMap(map, replay.SelectedThingIds[s]);
                if (thing == null || !thing.Spawned) continue;
                var cmd = NativeUniversalExecutors.MatchIdentifiedCommand(
                    thing.GetGizmos().Where(g => g is not Designator), request);
                if (cmd != null && !cmd.Disabled)
                    matchedCmds.Add(cmd);
            }
        }
        if (matchedCmds.Count == 0) return;
        var matched = matchedCmds[0];

        using var localScope = UniversalIntentPatches.EnterLocalGizmoReplay();
        try
        {
            var input = new Event { type = EventType.Used, button = replay.IsRightClick ? 1 : 0 };
            if (replay.IsRightClick && (replay.RightClickOptionIndex >= 0 || !string.IsNullOrEmpty(replay.RightClickOptionLabel)))
            {
                var options = matched.RightClickFloatMenuOptions?.Where(o => o != null).ToList();
                if (options == null || options.Count == 0) return;
                var opt = IntentIdentity.MatchOption(options, replay.RightClickOptionLabel, replay.OptionKey, replay.LanguageKey);
                if (opt != null && !opt.Disabled && opt.action != null)
                {
                    opt.action();
                }
            }
            else if (replay.RightClickOptionIndex >= 0 || !string.IsNullOrEmpty(replay.RightClickOptionLabel))
            {
                // PLAY-56: 2-step left-click Gizmo -> FloatMenu -> native custom Mod Window (e.g. SuperSword
                // '血月点数' -> '打开血月商店' -> Dialog_BloodmoonPointsTrade). Run ProcessInput locally inside
                // EnterLocalGizmoReplay, harvest & close the transient FloatMenu, and invoke the chosen option
                // so the native Mod Window opens on Client with its exact closures and zero Host screen leak.
                var wins = Find.WindowStack?.Windows;
                int countBefore = wins?.Count ?? 0;
                FloatMenu? transientMenu = null;
                if (!NativeUniversalExecutors.ReplayGroup(matchedCmds, input))
                    matched.ProcessInput(input);
                if (wins != null)
                {
                    for (int i = wins.Count - 1; i >= Math.Max(0, countBefore); i--)
                    {
                        if (wins[i] is FloatMenu fm)
                        {
                            transientMenu = fm;
                            break;
                        }
                    }
                }

                if (transientMenu != null)
                {
                    var rawOpts = FloatMenuOptionsRef(transientMenu);
                    transientMenu.Close(doCloseSound: false);
                    var chosen = SelectChainedFloatMenuOption(
                        rawOpts,
                        replay.RightClickOptionIndex,
                        replay.RightClickOptionLabel,
                        replay.OptionKey,
                        replay.LanguageKey);
                    if (chosen != null && !chosen.Disabled && chosen.action != null)
                    {
                        chosen.action();
                    }
                }
            }
            else
            {
                if (!NativeUniversalExecutors.ReplayGroup(matchedCmds, input))
                    matched.ProcessInput(input);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] LocalGizmoReplay '{replay.GizmoLabel}' on client failed: {ex.Message}");
        }
    }

    private static void ReplayLocalFloatMenuOnClient(RemoteLocalFloatMenuReplay replay)
    {
        if (replay.MapId < 0)
        {
            ReplayWorldLocalFloatMenuOnClient(replay);
            return;
        }
        var map = FindMap(replay.MapId);
        if (map == null || Find.CurrentMap != map) return;
        if (replay.SelectedPawnIds == null || replay.SelectedPawnIds.Length == 0) return;

        var cell = new IntVec3(replay.ClickCellX, 0, replay.ClickCellZ);
        if (!cell.InBounds(map)) return;

        var pawns = new List<Pawn>(replay.SelectedPawnIds.Length);
        for (int i = 0; i < replay.SelectedPawnIds.Length; i++)
        {
            if (FindThingOnMap(map, replay.SelectedPawnIds[i]) is Pawn p && p.Spawned)
                pawns.Add(p);
        }
        if (pawns.Count != replay.SelectedPawnIds.Length) return;

        using var localScope = UniversalIntentPatches.EnterLocalGizmoReplay();
        try
        {
            var matched = NativeUniversalExecutors.ResolveFloatMenuOptionWithFallback(
                map, pawns, cell, replay.TargetThingId, replay.ClickX, replay.ClickZ,
                replay.OptionLabel, replay.OptionKey, replay.LanguageKey, replay.OptionIndex);
            if (matched != null && !matched.Disabled && matched.action != null)
            {
                if (replay.ChainedOptionIndex >= 0 || !string.IsNullOrEmpty(replay.ChainedOptionLabel))
                {
                    var wins = Find.WindowStack?.Windows;
                    int countBefore = wins?.Count ?? 0;
                    FloatMenu? transientMenu = null;
                    matched.action();
                    if (wins != null)
                    {
                        for (int i = wins.Count - 1; i >= Math.Max(0, countBefore); i--)
                        {
                            if (wins[i] is FloatMenu fm)
                            {
                                transientMenu = fm;
                                break;
                            }
                        }
                    }
                    if (transientMenu != null)
                    {
                        var rawOpts = FloatMenuOptionsRef(transientMenu);
                        transientMenu.Close(doCloseSound: false);
                        var chosen = SelectChainedFloatMenuOption(
                            rawOpts,
                            replay.ChainedOptionIndex,
                            replay.ChainedOptionLabel,
                            replay.ChainedOptionKey,
                            replay.ChainedLanguageKey);
                        if (chosen != null && !chosen.Disabled && chosen.action != null)
                            chosen.action();
                    }
                }
                else
                {
                    matched.action();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] LocalFloatMenuReplay '{replay.OptionLabel}' on client failed: {ex.Message}");
        }
    }

    private static void ReplayWorldLocalFloatMenuOnClient(RemoteLocalFloatMenuReplay replay)
    {
        if (replay.SelectedPawnIds == null || replay.SelectedPawnIds.Length == 0)
            return;
        if (EntityLookup.FindUniqueWorldObject(replay.SelectedPawnIds[0]) is not Caravan caravan ||
            caravan.Destroyed || !caravan.Spawned)
        {
            return;
        }

        WorldObject? targetWo = replay.TargetThingId >= 0
            ? EntityLookup.FindUniqueWorldObject(replay.TargetThingId)
            : null;
        var tile = replay.ClickCellX >= 0
            ? new PlanetTile(replay.ClickCellX, Math.Max(0, replay.ClickCellZ))
            : (targetWo != null && targetWo.Tile.Valid ? targetWo.Tile : PlanetTile.Invalid);

        using var localScope = UniversalIntentPatches.EnterLocalGizmoReplay();
        try
        {
            var matched = NativeUniversalExecutors.ResolveWorldFloatMenuOption(
                peerId: 0, caravan, tile, targetWo,
                replay.OptionLabel, replay.OptionKey, replay.LanguageKey, replay.OptionIndex);
            if (matched == null || matched.Disabled || matched.action == null)
                return;

            if (replay.ChainedOptionIndex >= 0 || !string.IsNullOrEmpty(replay.ChainedOptionLabel))
            {
                var wins = Find.WindowStack?.Windows;
                int countBefore = wins?.Count ?? 0;
                FloatMenu? transientMenu = null;
                matched.action();
                if (wins != null)
                {
                    for (int i = wins.Count - 1; i >= Math.Max(0, countBefore); i--)
                    {
                        if (wins[i] is FloatMenu fm)
                        {
                            transientMenu = fm;
                            break;
                        }
                    }
                }
                if (transientMenu != null)
                {
                    var rawOpts = FloatMenuOptionsRef(transientMenu);
                    transientMenu.Close(doCloseSound: false);
                    var chosen = SelectChainedFloatMenuOption(
                        rawOpts,
                        replay.ChainedOptionIndex,
                        replay.ChainedOptionLabel,
                        replay.ChainedOptionKey,
                        replay.ChainedLanguageKey);
                    if (chosen != null && !chosen.Disabled && chosen.action != null)
                        chosen.action();
                }
            }
            else
            {
                matched.action();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Commands] World LocalFloatMenuReplay '{replay.OptionLabel}' on client failed: {ex.Message}");
        }
    }

    /// <summary>
    /// PLAY-52: Client-side FloatMenu wrapper for RemoteFloatMenuOpen packets received during
    /// Root.Update (when Event.current is null). Preserves Host givesColonistOrders/vanishIfMouseDistant
    /// and prevents first-frame ExtraOnGUI distance auto-close before the cursor ever enters proximity
    /// (e.g., hotkey-invoked gizmo menus like Command_SetBedOwnerType or unfocused multi-monitor input).
    /// </summary>
    internal sealed class ClientRemoteFloatMenu : FloatMenu
    {
        private readonly bool _hostVanishIfMouseDistant;
        private bool _cursorEnteredProximity;

        public ClientRemoteFloatMenu(
            List<FloatMenuOption> options,
            string? title,
            bool givesColonistOrders,
            bool hostVanishIfMouseDistant)
            : base(options, string.IsNullOrEmpty(title) ? null : title)
        {
            _hostVanishIfMouseDistant = hostVanishIfMouseDistant;
            FloatMenuGivesOrdersRef(this) = givesColonistOrders;
            // Disarm base distance auto-close until the cursor actually enters within vanish range once.
            FloatMenuVanishDistantRef(this) = false;
        }

        public bool HostVanishIfMouseDistant => _hostVanishIfMouseDistant;
        public bool CursorEnteredProximity => _cursorEnteredProximity;

        internal bool UpdateProximityVanishGate(Vector2 mousePosUiInverted)
        {
            if (!_hostVanishIfMouseDistant)
            {
                FloatMenuVanishDistantRef(this) = false;
                return false;
            }

            if (!_cursorEnteredProximity)
            {
                Rect expanded = windowRect.ExpandedBy(90f);
                if (expanded.Contains(mousePosUiInverted))
                {
                    _cursorEnteredProximity = true;
                    FloatMenuVanishDistantRef(this) = true;
                }
            }

            return FloatMenuVanishDistantRef(this);
        }

        public override void ExtraOnGUI()
        {
            if (Event.current != null)
            {
                UpdateProximityVanishGate(Verse.UI.MousePositionOnUIInverted);
            }
            base.ExtraOnGUI();
        }
    }

    private static void ShowClientFloatMenu(RemoteFloatMenuOpen open)
    {
        var options = new List<FloatMenuOption>(open.Options.Length);
        for (int i = 0; i < open.Options.Length; i++)
        {
            int idx = i;
            var dto = open.Options[i];
            Action? action = dto.Disabled
                ? null
                : () => SendFloatMenuSelect(open.HostEpoch, open.PromptSessionId, idx);
            TipSignal? tooltip = string.IsNullOrEmpty(dto.Tooltip)
                ? null
                : new TipSignal(dto.Tooltip);

            var opt = new FloatMenuOption(
                dto.Label,
                action,
                MenuOptionPriority.Default)
            {
                // Preserve exact Host option ordering instead of re-sorting by alphabetical/priority
                orderInPriority = -i,
                tooltip = tooltip
            };
            options.Add(opt);
        }

        if (options.Count == 0) return;

        // Replace any previously open remote FloatMenu so duplicate/stale menus never stack on WindowStack.
        if (Find.WindowStack?.Windows is { Count: > 0 } existingWindows)
        {
            for (int i = existingWindows.Count - 1; i >= 0; i--)
            {
                if (existingWindows[i] is ClientRemoteFloatMenu stale)
                    Find.WindowStack.TryRemove(stale, doCloseSound: false);
            }
        }

        var menu = new ClientRemoteFloatMenu(
            options,
            open.Title,
            open.GivesColonistOrders,
            open.VanishIfMouseDistant);
        Find.WindowStack?.Add(menu);
    }

    private static void ShowClientSlider(RemoteSliderOpen open)
    {
        var dialog = new Dialog_Slider(
            val => RemotePromptProtocol.ResolveSliderText(open, val),
            open.From,
            open.To,
            val => SendSliderConfirm(open.HostEpoch, open.PromptSessionId, val),
            open.StartingValue,
            open.RoundTo);
        dialog.extraBottomSpace = open.ExtraBottomSpace;
        Find.WindowStack?.Add(dialog);
    }

    private static void ShowClientMessageBox(RemoteMessageBoxOpen open)
    {
        bool responded = false;
        void SendChoice(byte choice)
        {
            if (responded || CoopPresenceManager.IsLocalSpectator) return;
            if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != open.HostEpoch)
                return;
            byte[] wire = RemotePromptProtocol.EncodeMessageBoxResponse(
                new RemoteMessageBoxResponse(open.HostEpoch, open.PromptSessionId, choice));
            if (RimCoopSession.TrySendToHost(PacketType.RemotePromptSync, wire))
            {
                responded = true;
            }
            else
            {
                NotifyRemotePromptSendFailed();
            }
        }

        Action accept = () => SendChoice(0);
        Action? btnB = open.HasButtonB ? () => SendChoice(1) : null;
        Action cancel = () => SendChoice(2);
        var box = new Dialog_MessageBox(
            open.Text,
            string.IsNullOrEmpty(open.ButtonAText) ? null : open.ButtonAText,
            accept,
            open.HasButtonB ? (string.IsNullOrEmpty(open.ButtonBText) ? "GoBack".Translate().ToString() : open.ButtonBText) : null,
            btnB,
            string.IsNullOrEmpty(open.Title) ? null : open.Title,
            open.ButtonADestructive,
            acceptAction: accept,
            cancelAction: cancel);
        MirrorSyncRuntime.RunAsRemoteApply(() => Find.WindowStack?.Add(box));
    }

    private static void SendFloatMenuSelect(long hostEpoch, long promptSessionId, int optionIndex)
    {
        if (CoopPresenceManager.IsLocalSpectator)
            return;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != hostEpoch)
            return;
        var reply = new RemoteFloatMenuSelect(hostEpoch, promptSessionId, optionIndex);
        if (RimCoopSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeFloatMenuSelect(reply)))
            ClearSelectedInspectSuppression();
        else
            NotifyRemotePromptSendFailed();
    }

    private static void SendSliderConfirm(long hostEpoch, long promptSessionId, int value)
    {
        if (CoopPresenceManager.IsLocalSpectator)
            return;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != hostEpoch)
            return;
        var reply = new RemoteSliderConfirm(hostEpoch, promptSessionId, value);
        if (RimCoopSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeSliderConfirm(reply)))
            ClearSelectedInspectSuppression();
        else
            NotifyRemotePromptSendFailed();
    }

    private static void ShowClientMapTargeter(RemoteMapTargetOpen open)
    {
        var map = FindMap(open.MapId);
        if (map == null) return;
        if (Find.CurrentMap != map && Current.Game != null)
            Current.Game.CurrentMap = map;
        if (RimWorld.Planet.WorldRendererUtility.WorldSelected)
            CameraJumper.TryHideWorld();
        // RimWorld's Targeter.BeginTargeting overwrites actionWhenFinished without invoking
        // the prior finish callback; stop any active targeting first so its visual preview cleans up.
        if (Find.Targeter?.IsTargeting == true)
            Find.Targeter.StopTargeting();

        var tp = UnpackTargetingParameters(open.Params, map, out var caster);
        void Confirm(LocalTargetInfo target) => SendMapTargetConfirm(open.HostEpoch, open.PromptSessionId, target);
        if (TargetVisualBridge.Resolve(open.Visual, caster, map) is { } preview)
        {
            long nextPreviewMs = 0;
            void Update(LocalTargetInfo point)
            {
                preview.Update(point);
                long now = Environment.TickCount64;
                if (now < nextPreviewMs || Find.CurrentMap != map || !point.IsValid || !point.Cell.InBounds(map) ||
                    !MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != open.HostEpoch ||
                    CoopPresenceManager.IsLocalSpectator) return;
                nextPreviewMs = now + RemotePromptManager.PreviewIntervalMs;
                var sample = new RemoteMapTargetConfirm(open.HostEpoch, open.PromptSessionId,
                    point.Cell.x, point.Cell.z, point.Thing?.thingIDNumber ?? -1);
                RimCoopSession.TrySendToHost(PacketType.RemotePromptSync,
                    RemotePromptProtocol.EncodeMapTargetPreview(sample), dropIfFull: true);
            }
            bool stopped = false;
            void Finished()
            {
                if (stopped) return;
                stopped = true;
                try { preview.Stop?.Invoke(); }
                catch (Exception ex)
                {
                    if (open.Visual != null)
                        TargetVisualBridge.Warn(open.Visual.Channel, ex);
                }
                if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != open.HostEpoch) return;
                var stop = new RemoteMapTargetConfirm(open.HostEpoch, open.PromptSessionId, -1, -1, -1);
                RimCoopSession.TrySendToHost(PacketType.RemotePromptSync,
                    RemotePromptProtocol.EncodeMapTargetPreview(stop), dropIfFull: false);
            }
            Find.Targeter?.BeginTargeting(tp, Confirm, preview.Highlight, preview.Validate, caster, Finished,
                onGuiAction: preview.Label, onUpdateAction: Update);
        }
        else
            Find.Targeter?.BeginTargeting(tp, Confirm, caster);
        ObserveTarget("opened", open.PromptSessionId, caster?.thingIDNumber ??
            (open.TargetThingIds.Length == 1 ? open.TargetThingIds[0] : -1), open.Visual?.Definition);
    }

    private static void ShowClientWorldTargeter(RemoteWorldTargetOpen open)
    {
        CameraJumper.TryShowWorld();
        PlanetTile? origin = open.OriginTileId >= 0
            ? new PlanetTile(open.OriginTileId, Math.Max(0, open.OriginLayerId))
            : null;
        Find.WorldTargeter?.BeginTargeting(
            target => SendWorldTargetConfirm(open.HostEpoch, open.PromptSessionId, target),
            open.CanTargetTiles,
            null,
            open.CloseWorldTabWhenFinished,
            null,
            null,
            null,
            origin,
            open.ShowCancelButton);
    }

    private static void SendMapTargetConfirm(long hostEpoch, long promptSessionId, LocalTargetInfo target)
    {
        if (CoopPresenceManager.IsLocalSpectator)
            return;
        if (!target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != hostEpoch)
            return;
        int thingId = target.HasThing && target.Thing != null ? target.Thing.thingIDNumber : -1;
        int mapId = Find.CurrentMap?.uniqueID ?? -1;
        if (!MirrorInteractionGuard.ShouldAllowClientMapTargetConfirmation(mapId, target.Cell.x, target.Cell.z, thingId))
            return;
        var reply = new RemoteMapTargetConfirm(hostEpoch, promptSessionId, target.Cell.x, target.Cell.z, thingId);
        if (RimCoopSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeMapTargetConfirm(reply)))
        {
            ObserveTarget("sent", promptSessionId, -1, null, target.Cell.x, target.Cell.z, thingId);
            ClearSelectedInspectSuppression();
        }
        else
            NotifyRemotePromptSendFailed();
    }

    private static bool SendWorldTargetConfirm(long hostEpoch, long promptSessionId, GlobalTargetInfo target)
    {
        if (CoopPresenceManager.IsLocalSpectator)
            return false;
        if (!target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch != hostEpoch)
            return false;
        if (target.HasWorldObject && target.WorldObject != null)
        {
            var woDec = MirrorInteractionGuard.EvaluateClientWorldObject(target.WorldObject);
            if (!woDec.CanMutate)
            {
                MirrorInteractionGuard.NotifyBlockedOnce(woDec.LocalizedReason);
                return false;
            }
        }
        int woId = target.HasWorldObject && target.WorldObject != null ? target.WorldObject.ID : -1;
        int tileId = target.Tile.Valid ? target.Tile.tileId : -1;
        int layerId = target.Tile.Valid && Find.World?.grid != null ? (target.Tile.Layer?.LayerID ?? 0) : 0;
        var reply = new RemoteWorldTargetConfirm(hostEpoch, promptSessionId, tileId, layerId, woId);
        if (RimCoopSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeWorldTargetConfirm(reply)))
        {
            ClearSelectedInspectSuppression();
            return true;
        }
        NotifyRemotePromptSendFailed();
        return false;
    }

    private static void NotifyRemotePromptSendFailed() => ColonyStateSync.NotifyClientSendFailed();

    private static void ClearSelectedInspectSuppression()
    {
        var selected = Find.Selector?.SelectedObjectsListForReading;
        if (selected == null) return;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is Thing t)
                MirrorSyncRuntime.ClientApplier.ClearInspectSuppression(t.thingIDNumber);
        }
    }

    private static Map? FindMap(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingOnMap(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);
}
