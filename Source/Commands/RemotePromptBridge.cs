using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Runtime bridge for G2 (RemotePromptSync = 43):
/// - On Host: intercepts WindowStack.Add(FloatMenu / Dialog_Slider) during remote Gizmo execution,
///   parks callbacks in RemotePromptManager, and forwards prompt metadata to the requesting peer.
/// - On Client: pops native FloatMenu / Dialog_Slider locally and returns user selection/value to Host.
/// </summary>
public static class RemotePromptBridge
{
    private sealed class CaptureScope : IDisposable
    {
        private readonly CaptureScope? _previous;
        public int PeerId { get; }
        public long HostEpoch { get; }
        public int MapId { get; }
        public int[] TargetThingIds { get; }
        public GizmoInvokePayload? SourceGizmo { get; }
        public FloatMenuInvokePayload? SourceFloatMenu { get; }
        public bool CapturedAny { get; set; }

        public CaptureScope(
            CaptureScope? previous,
            int peerId,
            long hostEpoch,
            int mapId,
            int[] targetThingIds,
            GizmoInvokePayload? sourceGizmo,
            FloatMenuInvokePayload? sourceFloatMenu)
        {
            _previous = previous;
            PeerId = peerId;
            HostEpoch = hostEpoch;
            MapId = mapId;
            TargetThingIds = targetThingIds;
            SourceGizmo = sourceGizmo;
            SourceFloatMenu = sourceFloatMenu;
        }

        public void Dispose()
        {
            _activeCapture = _previous;
        }
    }

    private static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>?> FloatMenuOptionsRef =
        AccessTools.FieldRefAccess<FloatMenu, List<FloatMenuOption>?>("options");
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
            harmony.Patch(tryJumpRoot, prefix: suppressPrefix);

        var trySelectRoot = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TrySelect), new[] { typeof(GlobalTargetInfo), typeof(bool) });
        if (trySelectRoot != null)
            harmony.Patch(trySelectRoot, prefix: suppressPrefix);

        var tryHideWorld = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryHideWorld));
        if (tryHideWorld != null)
            harmony.Patch(tryHideWorld, prefix: suppressPrefix);

        var tryShowWorld = AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryShowWorld));
        if (tryShowWorld != null)
            harmony.Patch(tryShowWorld, prefix: new HarmonyMethod(typeof(RemotePromptBridge), nameof(CameraJumper_TryShowWorld_Prefix)));
    }

    internal static bool ShouldSuppressHostCameraJump(bool isHost, bool isCapturingHostPrompt)
    {
        return isHost && isCapturingHostPrompt;
    }

    private static bool CameraJumper_SuppressDuringHostPrompt_Prefix()
    {
        return !ShouldSuppressHostCameraJump(RimStreamSession.IsHost, IsCapturingHostPrompt);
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
        RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.VisualEventBatch, encoded);
        return true;
    }

    internal static IDisposable EnterHostCapture(
        int peerId,
        long hostEpoch,
        int mapId,
        int[] targetThingIds,
        GizmoInvokePayload? sourceGizmo = null,
        FloatMenuInvokePayload? sourceFloatMenu = null)
    {
        _lastCaptureIntercepted = false;
        _activeCapture = new CaptureScope(_activeCapture, peerId, hostEpoch, mapId, targetThingIds, sourceGizmo, sourceFloatMenu);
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

        if (ColonyStateSync.IsTradeSessionWindow(window))
        {
            if (!ColonyStateSync.WindowStack_Add_RemoteDialogTrade_Prefix(window))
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
            RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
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
                fm.OptionIndex, fm.OptionKey, fm.LanguageKey);
            byte[] wire = RemotePromptProtocol.EncodeLocalFloatMenuReplay(replay);
            RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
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

        string title = FloatMenuTitleRef(menu) ?? string.Empty;
        bool givesOrders = FloatMenuGivesOrdersRef(menu);
        bool vanishDistant = FloatMenuVanishDistantRef(menu);
        var open = new RemoteFloatMenuOpen(
            scope.HostEpoch, sessionId, scope.MapId, scope.TargetThingIds, title, dtos, givesOrders, vanishDistant);
        byte[] wire = RemotePromptProtocol.EncodeFloatMenuOpen(open);
        RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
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
        RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
        return true;
    }

    private static bool TryCaptureActiveMapTargeter(CaptureScope scope)
    {
        if (scope.MapId < 0) return false;
        var targeter = Find.MapUI?.targeter;
        if (targeter == null || !targeter.IsTargeting) return false;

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

        // Detach callbacks cleanly from the temporary RemoteActionContext Targeter without invoking cancel hooks.
        targeter.targetingSource = null;
        TargeterActionRef(targeter) = null;

        int capturedMapId = scope.MapId;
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
                action(localTarget);
                if (Find.Targeter == null || !Find.Targeter.IsTargeting)
                    actionWhenFinished?.Invoke();
            }
        }

        var dto = PackTargetingParameters(tp, caster);
        long nowMs = Environment.TickCount64;
        long sessionId = RemotePromptManager.Shared.RegisterMapTarget(
            scope.PeerId, scope.HostEpoch, scope.MapId, scope.TargetThingIds, Continuation, nowMs);

        var open = new RemoteMapTargetOpen(scope.HostEpoch, sessionId, scope.MapId, scope.TargetThingIds, dto);
        byte[] wire = RemotePromptProtocol.EncodeMapTargetOpen(open);
        RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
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
        RimStreamSession.TrySendToPeer(scope.PeerId, PacketType.RemotePromptSync, wire);
        scope.CapturedAny = true;
    }

    private static Verb? GetAdditionalTargetingVerb(Pawn? pawn, ITargetingSource primarySource)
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
        long activeEpoch = RimStreamSession.HostEpoch;
        if (activeEpoch <= 0) return;

        if (kind == RemotePromptKind.FloatMenuSelect &&
            RemotePromptProtocol.TryDecodeFloatMenuSelect(payload, out var menuReply))
        {
            if (menuReply.HostEpoch != activeEpoch) return;
            var chainedGizmo = TryConsumeChainedMenuGizmoOrigin(menuReply.PromptSessionId, menuReply.OptionIndex);
            if (!RemotePromptManager.Shared.TryConsumeFloatMenu(peerId, menuReply, nowMs, out var target, out var action) ||
                action == null)
                return;

            ExecuteWithTargetContext(peerId, activeEpoch, target, action, chainedGizmo);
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

        if (kind == RemotePromptKind.MapTargetConfirm &&
            RemotePromptProtocol.TryDecodeMapTargetConfirm(payload, out var mapReply))
        {
            if (mapReply.HostEpoch != activeEpoch) return;
            if (!RemotePromptManager.Shared.TryConsumeMapTarget(peerId, mapReply, nowMs, out var target, out var confirmTarget) ||
                confirmTarget == null)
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

            ExecuteWithTargetContext(
                peerId,
                activeEpoch,
                target,
                () => confirmWorld(worldReply.TileId, worldReply.LayerId, worldReply.WorldObjectId));
        }
    }

    private static void ExecuteWithTargetContext(
        int peerId,
        long hostEpoch,
        PromptTargetContext target,
        Action callback,
        GizmoInvokePayload? sourceGizmo = null)
    {
        var map = FindMap(target.MapId);
        if (map == null) return;

        var things = new List<Thing>(target.TargetThingIds.Length);
        for (int i = 0; i < target.TargetThingIds.Length; i++)
        {
            var t = FindThingOnMap(map, target.TargetThingIds[i]);
            if (t != null && t.Spawned)
                things.Add(t);
        }

        try
        {
            using var actionCtx = RemoteActionContext.Enter(map, things);
            if (actionCtx == null) return;

            var prevJobIds = new int[things.Count];
            for (int i = 0; i < things.Count; i++)
                prevJobIds[i] = things[i] is Pawn pBefore ? (pBefore.CurJob?.loadID ?? -1) : -1;

            using var remoteTradeScope = ColonyStateSync.EnterRemoteTradeOrderScope(peerId);
            var captureScope = EnterHostCapture(peerId, hostEpoch, map.uniqueID, target.TargetThingIds, sourceGizmo: sourceGizmo);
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
            Log.Warning($"[RimStream.Commands] Remote prompt callback from peer {peerId} failed: {ex.Message}");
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
        }
    }

    private static void ReplayLocalGizmoOnClient(RemoteLocalGizmoReplay replay)
    {
        var map = FindMap(replay.MapId);
        if (map == null || Find.CurrentMap != map) return;
        if (replay.SelectedThingIds == null || replay.SelectedThingIds.Length == 0) return;

        var primaryThing = FindThingOnMap(map, replay.SelectedThingIds[0]);
        if (primaryThing == null || !primaryThing.Spawned) return;

        var request = new GizmoInvokePayload(replay.HostEpoch, replay.MapId, 1, replay.SelectedThingIds,
            replay.GizmoTypeName, replay.GizmoLabel, replay.GizmoOrder, false, 0, 0, -1,
            CommandKey: replay.CommandKey, LanguageKey: replay.LanguageKey);
        var matched = NativeUniversalExecutors.MatchIdentifiedCommand(
            primaryThing.GetGizmos().Where(g => g is not Designator), request);
        if (matched == null || matched.Disabled) return;

        using var localScope = UniversalIntentPatches.EnterLocalGizmoReplay();
        try
        {
            if (replay.IsRightClick)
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
                matched.ProcessInput(new Event { type = EventType.Used });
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
                matched.ProcessInput(new Event { type = EventType.Used });
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] LocalGizmoReplay '{replay.GizmoLabel}' on client failed: {ex.Message}");
        }
    }

    private static void ReplayLocalFloatMenuOnClient(RemoteLocalFloatMenuReplay replay)
    {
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
            var options = FloatMenuMakerMap.GetOptions(pawns, cell.ToVector3Shifted(), out _);
            if (options == null || options.Count == 0) return;

            var matched = IntentIdentity.MatchOption(options, replay.OptionLabel, replay.OptionKey, replay.LanguageKey);
            if (matched != null && !matched.Disabled && matched.action != null)
            {
                matched.action();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.Commands] LocalFloatMenuReplay '{replay.OptionLabel}' on client failed: {ex.Message}");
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

    private static void SendFloatMenuSelect(long hostEpoch, long promptSessionId, int optionIndex)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch != hostEpoch)
            return;
        ClearSelectedInspectSuppression();
        var reply = new RemoteFloatMenuSelect(hostEpoch, promptSessionId, optionIndex);
        RimStreamSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeFloatMenuSelect(reply));
    }

    private static void SendSliderConfirm(long hostEpoch, long promptSessionId, int value)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch != hostEpoch)
            return;
        ClearSelectedInspectSuppression();
        var reply = new RemoteSliderConfirm(hostEpoch, promptSessionId, value);
        RimStreamSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeSliderConfirm(reply));
    }

    private static void ShowClientMapTargeter(RemoteMapTargetOpen open)
    {
        var map = FindMap(open.MapId);
        if (map == null || Find.CurrentMap != map) return;

        var tp = UnpackTargetingParameters(open.Params, map, out var caster);
        Find.Targeter?.BeginTargeting(
            tp,
            target => SendMapTargetConfirm(open.HostEpoch, open.PromptSessionId, target),
            caster);
    }

    private static void ShowClientWorldTargeter(RemoteWorldTargetOpen open)
    {
        CameraJumper.TryShowWorld();
        PlanetTile? origin = open.OriginTileId >= 0
            ? new PlanetTile(open.OriginTileId, Math.Max(0, open.OriginLayerId))
            : null;
        Find.WorldTargeter?.BeginTargeting(
            target =>
            {
                SendWorldTargetConfirm(open.HostEpoch, open.PromptSessionId, target);
                return true;
            },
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
        if (!target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch != hostEpoch)
            return;
        ClearSelectedInspectSuppression();
        int thingId = target.HasThing && target.Thing != null ? target.Thing.thingIDNumber : -1;
        var reply = new RemoteMapTargetConfirm(hostEpoch, promptSessionId, target.Cell.x, target.Cell.z, thingId);
        RimStreamSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeMapTargetConfirm(reply));
    }

    private static void SendWorldTargetConfirm(long hostEpoch, long promptSessionId, GlobalTargetInfo target)
    {
        if (!target.IsValid || !MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch != hostEpoch)
            return;
        ClearSelectedInspectSuppression();
        int woId = target.HasWorldObject && target.WorldObject != null ? target.WorldObject.ID : -1;
        int tileId = target.Tile.Valid ? target.Tile.tileId : -1;
        int layerId = target.Tile.Valid && Find.World?.grid != null ? (target.Tile.Layer?.LayerID ?? 0) : 0;
        var reply = new RemoteWorldTargetConfirm(hostEpoch, promptSessionId, tileId, layerId, woId);
        RimStreamSession.TrySendToHost(PacketType.RemotePromptSync, RemotePromptProtocol.EncodeWorldTargetConfirm(reply));
    }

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
