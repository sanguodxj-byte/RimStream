using RimCoop.Agent;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.UI;

public enum HudBannerKind
{
    None = 0,
    SyncingSnapshot = 1,
    LoadingMirrorWorld = 2,
    ClientDisconnected = 3,
    SpectatorMode = 4
}

/// <summary>
/// Non-DevMode in-game multiplayer status pill, draggable HUD anchor, world-sync progress banner,
/// client disconnect/reconnect bar, spectator badge, and co-selection contention toast.
/// Individually configurable via <see cref="RimCoopSettings.ShowStatusHud"/>,
/// <see cref="RimCoopSettings.ShowAlertBanners"/>, and <see cref="RimCoopSettings.ShowConflictToast"/>.
/// </summary>
public static class RimCoopStatusHud
{
    public const int StatusPillWindowId = 1947826101;
    public const int DisconnectBannerWindowId = 1947826102;

    private static bool _draggingPill;
    private static bool _dragMoved;
    private static Vector2 _dragMouseStartScreen;
    private static Vector2 _dragOffsetStart;
    private static Rect _activePillScreenRect;
    private static Rect _activeDisconnectScreenRect;

    // Co-selection contention toast tracking
    private static int _lastObservedSelectedId = -1;
    private static int _lastToastThingId = -1;
    private static long _lastToastShownMs;
    private static string _activeToastText = string.Empty;
    private static long _toastExpiresMs;

    internal static HudBannerKind EvaluateHudBannerState(
        RimCoopRole role,
        bool isCurrentGameMirror,
        bool isClientConnected,
        bool isClientAuthenticated,
        bool isReceivingSnapshot,
        bool isMirrorWorldLoading,
        bool isMirrorWorldReady,
        bool isLocalSpectator,
        float snapshotProgress01,
        out int progressPercent)
    {
        progressPercent = Mathf.Clamp(Mathf.RoundToInt(snapshotProgress01 * 100f), 0, 100);

        if (isReceivingSnapshot)
            return HudBannerKind.SyncingSnapshot;

        if (isMirrorWorldLoading)
            return HudBannerKind.LoadingMirrorWorld;

        if (isCurrentGameMirror && (role == RimCoopRole.Off || (!isClientConnected && !isClientAuthenticated)))
            return HudBannerKind.ClientDisconnected;

        if (role == RimCoopRole.Client && isMirrorWorldReady && isLocalSpectator)
            return HudBannerKind.SpectatorMode;

        return HudBannerKind.None;
    }

    public static void NotifyToast(string text, long durationMs = 2800)
    {
        if (!RimCoopMod.Settings.ShowConflictToast || string.IsNullOrWhiteSpace(text))
            return;
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastToastShownMs < 1200)
            return;
        _lastToastShownMs = nowMs;
        _activeToastText = text;
        _toastExpiresMs = nowMs + durationMs;
    }

    public static void ResetTransientState()
    {
        _draggingPill = false;
        _dragMoved = false;
        _dragMouseStartScreen = default;
        _dragOffsetStart = default;
        _lastObservedSelectedId = -1;
        _lastToastThingId = -1;
        _lastToastShownMs = 0;
        _activeToastText = string.Empty;
        _toastExpiresMs = 0;
    }

    internal static WindowLayer ResolveStatusPillLayer(bool hasAbsorbingModal) =>
        hasAbsorbingModal ? WindowLayer.GameUI : WindowLayer.SubSuper;

    internal static Rect ComputePillScreenRect(
        float pillWidth,
        float pillHeight,
        float savedOffsetX,
        float savedOffsetY,
        float screenWidth,
        float screenHeight)
    {
        float defaultX = Mathf.Max(12f, screenWidth - pillWidth - 14f);
        float defaultY = 8f;
        float x = savedOffsetX >= 0f
            ? Mathf.Clamp(savedOffsetX, 4f, Mathf.Max(4f, screenWidth - pillWidth - 4f))
            : defaultX;
        float y = savedOffsetY >= 0f
            ? Mathf.Clamp(savedOffsetY, 4f, Mathf.Max(4f, screenHeight - pillHeight - 4f))
            : defaultY;
        return new Rect(x, y, pillWidth, pillHeight);
    }

    private static bool HasAbsorbingModalWindow(WindowStack ws)
    {
        var wins = ws.Windows;
        if (wins == null) return false;
        for (int i = 0; i < wins.Count; i++)
        {
            var w = wins[i];
            if (w != null && w is not ImmediateWindow && w.absorbInputAroundWindow)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Invoked in <see cref="WindowStack.WindowStackOnGUI"/> Prefix during Repaint so the interactive
    /// Status Pill and Disconnected Reconnect Banner are registered as real <see cref="ImmediateWindow"/>s.
    /// In RimWorld 1.7 Waylith, <c>GUI.DispatchInputToWindows</c> and <c>MapInterface.HandleMapClicks</c>
    /// consume mouse events before <c>Root.OnGUI</c> Postfix; registering an <see cref="ImmediateWindow"/>
    /// guarantees native left-click, right-click menu, hover, tooltip, and right-drag behavior.
    /// </summary>
    public static void RegisterImmediateWindows(WindowStack? ws)
    {
        if (ws == null || Current.ProgramState != ProgramState.Playing)
        {
            ResetTransientState();
            return;
        }

        bool inSession = RimCoopSession.IsHost || RimCoopSession.IsMirrorClient;
        bool inMirrorGame = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!inSession && !inMirrorGame && !RimCoopAgentServer.IsRunning)
        {
            ResetTransientState();
            return;
        }

        if (!RimCoopMod.Settings.ShowStatusHud && _draggingPill)
        {
            _draggingPill = false;
            _dragMoved = false;
        }

        if (Event.current == null || Event.current.type != EventType.Repaint)
            return;

        if (inSession && RimCoopMod.Settings.ShowConflictToast)
            PollSelectionContention();

        bool hasModal = HasAbsorbingModalWindow(ws);

        if (RimCoopMod.Settings.ShowStatusHud && (inSession || inMirrorGame || RimCoopAgentServer.IsRunning))
        {
            // Smoothly update drag offset during Repaint while right mouse is held
            if (_draggingPill && Input.GetMouseButton(1))
            {
                UpdatePillDragFromScreenMouse(_activePillScreenRect.width, _activePillScreenRect.height);
            }

            _activePillScreenRect = MeasureAndComputePillScreenRect();
            WindowLayer pillLayer = ResolveStatusPillLayer(hasModal);
            ws.ImmediateWindow(
                StatusPillWindowId,
                _activePillScreenRect,
                pillLayer,
                DrawStatusPillWindowContents,
                doBackground: false,
                absorbInputAroundWindow: false,
                shadowAlpha: 0f);
        }

        if (RimCoopMod.Settings.ShowAlertBanners)
        {
            var kind = EvaluateCurrentBannerState(out _);
            if (kind == HudBannerKind.ClientDisconnected)
            {
                float w = Mathf.Min(480f, Verse.UI.screenWidth - 32f);
                _activeDisconnectScreenRect = new Rect(Verse.UI.screenWidth * 0.5f - w * 0.5f, 84f, w, 56f);
                ws.ImmediateWindow(
                    DisconnectBannerWindowId,
                    _activeDisconnectScreenRect,
                    ResolveStatusPillLayer(hasModal),
                    DrawDisconnectBannerWindowContents,
                    doBackground: false,
                    absorbInputAroundWindow: false,
                    shadowAlpha: 0f);
            }
        }
    }

    /// <summary>
    /// Renders passive, click-through status overlays (world snapshot sync bar, spectator hint,
    /// and co-selection contention toast) in Root.OnGUI Postfix (Repaint only).
    /// </summary>
    public static void OnGUI()
    {
        if (Current.ProgramState != ProgramState.Playing)
            return;
        if (Event.current == null || Event.current.type != EventType.Repaint)
            return;

        bool inSession = RimCoopSession.IsHost || RimCoopSession.IsMirrorClient;
        bool inMirrorGame = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!inSession && !inMirrorGame && !RimCoopAgentServer.IsRunning)
            return;

        if (RimCoopMod.Settings.ShowAlertBanners)
            DrawPassiveAlertBanner();

        if (RimCoopMod.Settings.ShowConflictToast)
            DrawContentionToast();
    }
    private static void PollSelectionContention()
    {
        Map? map = Current.Game?.CurrentMap;
        int selId = Find.Selector?.SingleSelectedThing?.thingIDNumber ?? -1;
        if (selId <= 0 || map == null)
        {
            _lastObservedSelectedId = -1;
            return;
        }

        if (selId == _lastObservedSelectedId)
            return;
        _lastObservedSelectedId = selId;

        long nowMs = Environment.TickCount64;
        if (selId == _lastToastThingId && nowMs - _lastToastShownMs < 4000)
            return;

        if (CoopPresenceManager.TryGetRemotePeerSelectingThing(map.uniqueID, selId, nowMs, out var remotePeer))
        {
            _lastToastThingId = selId;
            string thingLabel = Find.Selector?.SingleSelectedThing?.LabelShortCap ?? $"#{selId}";
            NotifyToast("RimCoop_ConflictSelectingToast".Translate(remotePeer.Name, thingLabel));
        }
    }

    private static Rect MeasureAndComputePillScreenRect()
    {
        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        bool hasPending = pendingPeers.Count > 0;
        string statusText = BuildPillSummaryText(out _);

        GameFont prevFont = Text.Font;
        bool prevWrap = Text.WordWrap;
        float pillW;
        try
        {
            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;
            Vector2 textSz = Text.CalcSize(statusText);
            float pendingBtnW = hasPending ? 78f : 0f;
            pillW = Mathf.Clamp(24f + textSz.x + pendingBtnW + 14f, 124f, 380f);
        }
        finally
        {
            Text.Font = prevFont;
            Text.WordWrap = prevWrap;
        }

        return ComputePillScreenRect(
            pillW,
            26f,
            RimCoopMod.Settings.StatusHudOffsetX,
            RimCoopMod.Settings.StatusHudOffsetY,
            Verse.UI.screenWidth,
            Verse.UI.screenHeight);
    }

    private static void DrawStatusPillWindowContents()
    {
        Event? ev = Event.current;
        if (ev == null)
            return;

        var localRect = new Rect(0f, 0f, _activePillScreenRect.width, _activePillScreenRect.height);
        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        bool hasPending = pendingPeers.Count > 0;
        bool agentRunning = RimCoopAgentServer.IsRunning;

        string statusText = BuildPillSummaryText(out Color dotColor);
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;
            Text.Anchor = TextAnchor.MiddleLeft;

            // 1. Right-mouse drag to reposition, right-mouse click for context menu
            HandlePillDragAndContextMenu(ev, localRect);

            bool hovered = Mouse.IsOver(localRect);
            Widgets.DrawBoxSolidWithOutline(
                localRect,
                new Color(0.05f, 0.07f, 0.11f, hovered ? 0.72f : 0.48f),
                new Color(0.45f, 0.64f, 0.88f, hovered ? 0.78f : 0.38f),
                1);

            // Status indicator dot
            var dotRect = new Rect(8f, 9f, 8f, 8f);
            Widgets.DrawBoxSolid(dotRect, dotColor);
            if (agentRunning)
            {
                var aiDot = new Rect(12f, 13f, 5f, 5f);
                Widgets.DrawBoxSolid(aiDot, new Color(0.32f, 0.92f, 0.96f, 1f));
            }

            float pendingBtnW = hasPending ? 78f : 0f;
            float mainAreaW = Mathf.Max(48f, localRect.width - pendingBtnW);
            var mainClickRect = new Rect(0f, 0f, mainAreaW, localRect.height);

            GUI.color = Color.white;
            Widgets.Label(new Rect(21f, 0f, mainAreaW - 24f, localRect.height), statusText);
            TooltipHandler.TipRegion(mainClickRect, "RimCoop_StatusPillTip".Translate());

            // 2. Host inline [允许加入 (N)] button (handled before main click area)
            if (hasPending)
            {
                var approveRect = new Rect(localRect.width - pendingBtnW + 2f, 3f, pendingBtnW - 6f, localRect.height - 6f);
                if (DrawMiniPillButton(approveRect, "RimCoop_AllowJoin".Translate(pendingPeers.Count), new Color(0.95f, 0.76f, 0.22f, 0.85f)))
                {
                    MirrorWorldBootstrap.ApproveAllPendingPeers();
                    SoundDefOf.Click?.PlayOneShotOnCamera();
                    return;
                }
            }

            // 3. Left-click main capsule area toggles Co-op Room Panel (or Multiplayer dialog)
            if (Widgets.ButtonInvisible(mainClickRect))
            {
                SoundDefOf.Tick_Tiny?.PlayOneShotOnCamera();
                if (RimCoopMod.Settings.ShowPlayerListPanel)
                    RimCoopTabOverlay.ToggleRoomPanel(forceEvenIfInactive: true);
                else
                    Dialog_Multiplayer.Open();
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }
    private static string BuildPillSummaryText(out Color dotColor)
    {
        int isolatedFaults = (RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true)
            ? FeatureFaultRegistry.Shared.ActiveIsolatedCount(Environment.TickCount64)
            : 0;

        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { })
        {
            int players = 1 + RimCoopSession.AuthenticatedPeerCount;
            var pending = MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot();
            dotColor = (pending.Count > 0 || isolatedFaults > 0)
                ? new Color(0.98f, 0.80f, 0.26f, 1f)
                : new Color(0.40f, 0.90f, 0.52f, 1f);
            string baseText = "RimCoop_PillHostSummary".Translate(players);
            if (isolatedFaults > 0) baseText += $" · !{isolatedFaults}";
            return RimCoopAgentServer.IsRunning ? $"{baseText} · AI" : baseText;
        }

        if (RimCoopSession.IsMirrorClient)
        {
            if (!RimCoopSession.IsClientConnected && !RimCoopSession.IsClientAuthenticated)
            {
                dotColor = new Color(0.96f, 0.38f, 0.36f, 1f);
                return "RimCoop_PillDisconnected".Translate();
            }

            long rtt = RimCoopSession.ClientRttMs;
            dotColor = isolatedFaults > 0
                ? new Color(0.98f, 0.80f, 0.26f, 1f)
                : RimCoopTabOverlay.GetLatencyColor(rtt);
            int players = Math.Max(2, CoopPresenceManager.GetPlayerRosterSnapshot().Count);
            string text = "RimCoop_PillClientSummary".Translate(players, rtt);
            if (CoopPresenceManager.IsLocalSpectator)
                text += " · " + "RimCoop_PeerSpectator".Translate();
            if (isolatedFaults > 0)
                text += $" · !{isolatedFaults}";
            return text;
        }

        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            dotColor = new Color(0.96f, 0.38f, 0.36f, 1f);
            return "RimCoop_PillDisconnected".Translate();
        }

        dotColor = new Color(0.32f, 0.88f, 0.94f, 1f);
        return "RimCoop_PillCompanionOnly".Translate(RimCoopAgentServer.BoundPort);
    }

    private static void UpdatePillDragFromScreenMouse(float pillWidth, float pillHeight)
    {
        Vector2 screenMouse = Verse.UI.MousePositionOnUIInverted;
        Vector2 delta = screenMouse - _dragMouseStartScreen;
        if (delta.sqrMagnitude > 16f)
            _dragMoved = true;
        if (_dragMoved)
        {
            RimCoopMod.Settings.StatusHudOffsetX = Mathf.Clamp(
                _dragOffsetStart.x + delta.x,
                4f,
                Mathf.Max(4f, Verse.UI.screenWidth - pillWidth - 4f));
            RimCoopMod.Settings.StatusHudOffsetY = Mathf.Clamp(
                _dragOffsetStart.y + delta.y,
                4f,
                Mathf.Max(4f, Verse.UI.screenHeight - pillHeight - 4f));
        }
    }

    private static void HandlePillDragAndContextMenu(Event ev, Rect localRect)
    {
        int dragControlId = GUIUtility.GetControlID(FocusType.Passive);

        if (ev.type == EventType.MouseDown && ev.button == 1 && localRect.Contains(ev.mousePosition))
        {
            GUIUtility.hotControl = dragControlId;
            _draggingPill = true;
            _dragMoved = false;
            _dragMouseStartScreen = Verse.UI.MousePositionOnUIInverted;
            _dragOffsetStart = new Vector2(_activePillScreenRect.x, _activePillScreenRect.y);
            ev.Use();
            return;
        }

        if (_draggingPill)
        {
            if (ev.type == EventType.MouseUp && ev.button == 1)
            {
                if (GUIUtility.hotControl == dragControlId)
                    GUIUtility.hotControl = 0;
                bool wasDrag = _dragMoved;
                _draggingPill = false;
                _dragMoved = false;
                ev.Use();

                if (wasDrag)
                    RimCoopMod.Settings.Write();
                else
                    OpenStatusPillContextMenu();
                return;
            }

            if (!Input.GetMouseButton(1))
            {
                if (GUIUtility.hotControl == dragControlId)
                    GUIUtility.hotControl = 0;
                bool wasDrag = _dragMoved;
                _draggingPill = false;
                _dragMoved = false;
                if (wasDrag)
                    RimCoopMod.Settings.Write();
                return;
            }

            if (ev.type == EventType.MouseDrag)
            {
                UpdatePillDragFromScreenMouse(localRect.width, localRect.height);
                ev.Use();
            }
        }
    }
    private static void OpenStatusPillContextMenu()
    {
        var opts = new List<FloatMenuOption>
        {
            new("RimCoop_OpenRoomPanelBtn".Translate(), () => RimCoopTabOverlay.OpenRoomPanel(forceEvenIfInactive: true)),
            new("RimCoop_Multiplayer".Translate(), Dialog_Multiplayer.Open)
        };

        if (RimCoopMod.Settings.ShowCompanionConsoleButton)
        {
            opts.Add(new FloatMenuOption("RimCoop_OpenCompanionConsoleBtn".Translate(), Window_RimCoopCompanion.Open));
        }

        opts.Add(new FloatMenuOption("RimCoop_ResetHudPosBtn".Translate(), () =>
        {
            RimCoopMod.Settings.StatusHudOffsetX = -1f;
            RimCoopMod.Settings.StatusHudOffsetY = -1f;
            RimCoopMod.Settings.Write();
        }));

        opts.Add(new FloatMenuOption("RimCoop_HideStatusHudMenu".Translate(), () =>
        {
            RimCoopMod.Settings.ShowStatusHud = false;
            RimCoopMod.Settings.Write();
        }));

        Find.WindowStack?.Add(new FloatMenu(opts));
    }

    private static HudBannerKind EvaluateCurrentBannerState(out int pct) =>
        EvaluateHudBannerState(
            RimCoopSession.Role,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            RimCoopSession.IsClientConnected,
            RimCoopSession.IsClientAuthenticated,
            MirrorWorldBootstrap.IsReceivingSnapshot,
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsMirrorWorldReady,
            CoopPresenceManager.IsLocalSpectator,
            MirrorWorldBootstrap.SnapshotProgress01,
            out pct);

    private static void DrawDisconnectBannerWindowContents()
    {
        var localRect = new Rect(0f, 0f, _activeDisconnectScreenRect.width, _activeDisconnectScreenRect.height);
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.WordWrap = false;
            Widgets.DrawBoxSolidWithOutline(
                localRect,
                new Color(0.18f, 0.06f, 0.06f, 0.80f),
                new Color(0.95f, 0.38f, 0.36f, 0.88f),
                1);

            var inner = localRect.ContractedBy(6f);
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(1f, 0.88f, 0.86f, 1f);
            string reason = RimCoopSession.LastReject is { } rej
                ? "RimCoop_StatusRejected".Translate(RimCoopOverlay.LocalizeRejectReason(rej.Reason))
                : "RimCoop_BannerDisconnectedDesc".Translate();
            Widgets.Label(new Rect(inner.x, inner.y, inner.width, 18f), reason);

            GUI.color = Color.white;
            float btnW = (inner.width - 12f) / 3f;
            float btnY = inner.y + 21f;
            if (Widgets.ButtonText(new Rect(inner.x, btnY, btnW, 22f), "RimCoop_BannerReconnectBtn".Translate()))
            {
                try
                {
                    string reconnectHost = !string.IsNullOrWhiteSpace(RimCoopSession.LastClientHost)
                        ? RimCoopSession.LastClientHost
                        : RimCoopMod.Settings.HostAddress;
                    int reconnectPort = RimCoopSession.LastClientPort is >= 1024 and <= 65535
                        ? RimCoopSession.LastClientPort
                        : RimCoopMod.Settings.Port;
                    RimCoopSession.StartClient(reconnectHost, reconnectPort);
                }
                catch (Exception ex)
                {
                    MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                        Messages.Message(Dialog_Multiplayer.FormatStartClientError(ex), MessageTypeDefOf.RejectInput, historical: false));
                }
            }
            if (Widgets.ButtonText(new Rect(inner.x + btnW + 6f, btnY, btnW, 22f), "RimCoop_Multiplayer".Translate()))
            {
                Dialog_Multiplayer.Open();
            }
            if (Widgets.ButtonText(new Rect(inner.x + (btnW + 6f) * 2f, btnY, btnW, 22f), "RimCoop_BannerMainMenuBtn".Translate()))
            {
                RimCoopSession.StopAll();
                GenScene.GoToMainMenu();
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawPassiveAlertBanner()
    {
        var kind = EvaluateCurrentBannerState(out int pct);
        if (kind is HudBannerKind.None or HudBannerKind.ClientDisconnected)
            return;

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.WordWrap = false;
            float centerX = Verse.UI.screenWidth * 0.5f;

            if (kind is HudBannerKind.SyncingSnapshot or HudBannerKind.LoadingMirrorWorld)
            {
                float w = Mathf.Min(380f, Verse.UI.screenWidth - 40f);
                var rect = new Rect(centerX - w * 0.5f, 84f, w, 34f);
                Widgets.DrawBoxSolidWithOutline(
                    rect,
                    new Color(0.05f, 0.08f, 0.13f, 0.72f),
                    new Color(0.38f, 0.65f, 0.96f, 0.75f),
                    1);

                var barRect = rect.ContractedBy(5f);
                float fill = kind == HudBannerKind.LoadingMirrorWorld ? 1f : Mathf.Clamp01(pct / 100f);
                Widgets.FillableBar(barRect, fill);

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.white;
                string label = kind == HudBannerKind.LoadingMirrorWorld
                    ? "RimCoop_StatusLoadingWorld".Translate()
                    : "RimCoop_SnapshotProgress".Translate(pct);
                Widgets.Label(barRect, label);
            }
            else if (kind == HudBannerKind.SpectatorMode)
            {
                string specLabel = "RimCoop_BannerSpectatorHint".Translate();
                Text.Font = GameFont.Tiny;
                Vector2 sz = Text.CalcSize(specLabel);
                float w = Mathf.Clamp(sz.x + 24f, 160f, 360f);
                var rect = new Rect(centerX - w * 0.5f, 84f, w, 24f);
                Widgets.DrawBoxSolidWithOutline(
                    rect,
                    new Color(0.10f, 0.09f, 0.04f, 0.52f),
                    new Color(0.95f, 0.78f, 0.28f, 0.62f),
                    1);
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = new Color(1.00f, 0.90f, 0.55f, 0.96f);
                Widgets.Label(rect, specLabel);
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawContentionToast()
    {
        if (Event.current == null || Event.current.type != EventType.Repaint)
            return;
        if (string.IsNullOrEmpty(_activeToastText))
            return;

        long nowMs = Environment.TickCount64;
        long remMs = _toastExpiresMs - nowMs;
        if (remMs <= 0)
        {
            _activeToastText = string.Empty;
            return;
        }

        float alpha = remMs < 600 ? Mathf.Clamp01(remMs / 600f) : 1f;
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;
            Text.Anchor = TextAnchor.MiddleCenter;

            Vector2 sz = Text.CalcSize(_activeToastText);
            float w = Mathf.Clamp(sz.x + 20f, 120f, 420f);
            float y = Mathf.Max(118f, Verse.UI.screenHeight - RimCoopChatOverlay.ComputeBottomMargin() - 36f);
            var rect = new Rect((Verse.UI.screenWidth - w) * 0.5f, y, w, 24f);

            Widgets.DrawBoxSolidWithOutline(
                rect,
                new Color(0.08f, 0.09f, 0.12f, 0.66f * alpha),
                new Color(0.95f, 0.75f, 0.30f, 0.72f * alpha),
                1);
            GUI.color = new Color(1f, 0.95f, 0.80f, alpha);
            Widgets.Label(rect, _activeToastText);
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static bool DrawMiniPillButton(Rect rect, string label, Color borderAccent)
    {
        bool over = Mouse.IsOver(rect);
        Widgets.DrawBoxSolidWithOutline(
            rect,
            over ? new Color(borderAccent.r * 0.35f, borderAccent.g * 0.35f, borderAccent.b * 0.35f, 0.78f) : new Color(0.10f, 0.13f, 0.18f, 0.52f),
            borderAccent,
            1);
        Text.Anchor = TextAnchor.MiddleCenter;
        GUI.color = Color.white;
        Widgets.Label(rect, label);
        Text.Anchor = TextAnchor.MiddleLeft;
        return Widgets.ButtonInvisible(rect);
    }
}
