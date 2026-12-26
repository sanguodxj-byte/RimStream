using System.Globalization;
using System.Net;
using System.Net.Sockets;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

/// <summary>
/// Clean, mode-driven multiplayer dialog.
/// Idle state separates Join Room (Steam-first), Host Room (Steam-first), and Advanced Direct IP views.
/// Active sessions switch to dedicated compact Host / Client room status views without form clutter.
/// </summary>
public sealed class Dialog_Multiplayer : Window
{
    private enum IdleTab
    {
        JoinSteam = 0,
        HostSteam = 1,
        AdvancedDirect = 2
    }

    internal static readonly Color CardBg = new(0.12f, 0.13f, 0.15f, 0.90f);
    internal static readonly Color InsetBg = new(0.08f, 0.09f, 0.10f, 0.86f);
    internal static readonly Color CardOutline = new(0.32f, 0.34f, 0.37f, 0.90f);
    private static readonly Color SelectedRowBg = new(1.00f, 0.86f, 0.42f, 0.15f);
    private static readonly Color SelectedRowOutline = new(0.92f, 0.76f, 0.34f, 0.78f);
    private static readonly Color ActiveChoiceOverlay = new(1.00f, 0.86f, 0.44f, 0.12f);
    private static readonly Color ActiveChoiceOutline = new(0.94f, 0.78f, 0.36f, 0.95f);
    private static readonly Color SubtleText = new(0.76f, 0.78f, 0.80f, 1f);
    private static readonly Color PlaceholderText = new(0.55f, 0.57f, 0.60f, 0.90f);
    private static readonly Color DotGreen = new(0.35f, 0.82f, 0.46f, 1f);
    private static readonly Color DotAmber = new(0.92f, 0.72f, 0.28f, 1f);
    private static readonly Color DotRed = new(0.88f, 0.36f, 0.34f, 1f);
    private static readonly Color DangerTint = new(1.0f, 0.72f, 0.70f, 1f);

    private static readonly int[] DisconnectWaitChoices = { 0, 15, 30, 60, 120 };

    private IdleTab _tab;
    private readonly List<TabRecord> _idleTabs = new(3);
    private bool _showHostSettings;
    private string _playerName;
    private string _roomTitle;
    private string _roomPassword;
    private int _lobbyVisibility;
    private int _maxPlayers;
    private string _lobbyIdInput = string.Empty;
    private ulong _selectedLobbyId;
    private string _selectedLobbyLabel = string.Empty;
    private string _hostAddress;
    private string _portBuffer;
    private bool _loopbackOnly;
    private bool _autoApproveJoin;
    private string? _validationError;
    private Vector2 _roomsScrollPos;
    private Vector2 _peersScrollPos;

    public override Vector2 InitialSize => new(580f, 568f);

    internal static void Open()
    {
        if (!Find.WindowStack.IsOpen<Dialog_Multiplayer>())
            Find.WindowStack.Add(new Dialog_Multiplayer());
    }

    public Dialog_Multiplayer()
    {
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = true;
        closeOnClickedOutside = false;

        _playerName = RimCoopSession.LocalPlayerName;
        _roomTitle = string.IsNullOrWhiteSpace(RimCoopMod.Settings.SteamRoomTitle)
            ? _playerName
            : RimCoopMod.Settings.SteamRoomTitle;
        _roomPassword = RimCoopSession.IsHost ? RimCoopSession.ActiveHostPassword : string.Empty;
        _lobbyVisibility = Math.Clamp(RimCoopMod.Settings.SteamLobbyVisibility, 0, 2);
        _maxPlayers = Math.Clamp(RimCoopMod.Settings.MaxPlayers, 2, 16);
        _hostAddress = InitialJoinAddress(RimCoopMod.Settings.HostAddress);
        _portBuffer = RimCoopMod.Settings.Port.ToString(CultureInfo.InvariantCulture);
        _loopbackOnly = RimCoopMod.Settings.LoopbackOnly;
        _autoApproveJoin = RimCoopMod.Settings.AutoApproveJoin;

        bool steamAvailable = SteamRoomService.IsSteamAvailable;
        _tab = steamAvailable ? IdleTab.JoinSteam : IdleTab.AdvancedDirect;
        if (steamAvailable && RimCoopSession.Role == RimCoopRole.Off)
            SteamRoomService.RequestRoomList();
    }

    public override void DoWindowContents(Rect inRect)
    {
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWrap = Text.WordWrap;

        try
        {
            float y = inRect.y;
            DrawHeader(new Rect(inRect.x, y, inRect.width, 32f));
            y += 38f;
            Widgets.DrawLineHorizontal(inRect.x, y, inRect.width);
            y += 10f;

            float footerH = 38f;
            var bodyRect = new Rect(inRect.x, y, inRect.width, inRect.height - (y - inRect.y) - footerH - 8f);
            var footerRect = new Rect(inRect.x, inRect.yMax - footerH, inRect.width, footerH);

            if (RimCoopSession.IsHost)
            {
                DrawActiveHostView(bodyRect, footerRect);
            }
            else if (RimCoopSession.IsMirrorClient)
            {
                DrawActiveClientView(bodyRect, footerRect);
            }
            else
            {
                DrawIdleView(bodyRect, footerRect);
            }
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWrap;
        }
    }

    private static void DrawHeader(Rect rect)
    {
        bool steamAvailable = SteamRoomService.IsSteamAvailable;

        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleLeft;
        string title = "RimCoop_DialogTitle".Translate();
        float titleW = Mathf.Min(260f, Text.CalcSize(title).x + 8f);
        Widgets.Label(new Rect(rect.x, rect.y, titleW, rect.height), title);

        // Compact Steam status pill right beside title
        Text.Font = GameFont.Tiny;
        string badgeText = (steamAvailable ? "RimCoop_SteamOnlineBadge" : "RimCoop_SteamOfflineBadge").Translate();
        float badgeW = Text.CalcSize(badgeText).x + 22f;
        var badgeRect = new Rect(rect.x + titleW + 6f, rect.y + 6f, badgeW, 20f);
        Widgets.DrawBoxSolidWithOutline(badgeRect, CardBg, CardOutline, 1);
        var dotRect = new Rect(badgeRect.x + 6f, badgeRect.y + 6f, 8f, 8f);
        Widgets.DrawBoxSolid(dotRect, steamAvailable ? DotGreen : DotAmber);
        GUI.color = SubtleText;
        Widgets.Label(new Rect(badgeRect.x + 17f, badgeRect.y, badgeRect.width - 20f, badgeRect.height), badgeText);
        GUI.color = Color.white;

        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
    }

    // =========================================================================
    // Idle View (Join Steam | Host Steam | Direct)
    // =========================================================================

    private void DrawIdleView(Rect bodyRect, Rect footerRect)
    {
        var cardRect = new Rect(
            bodyRect.x,
            bodyRect.y + TabDrawer.TabHeight,
            bodyRect.width,
            bodyRect.height - TabDrawer.TabHeight);
        Widgets.DrawMenuSection(cardRect);

        _idleTabs.Clear();
        _idleTabs.Add(new TabRecord(
            "RimCoop_TabJoinRoom".Translate(),
            () => SwitchIdleTab(IdleTab.JoinSteam),
            _tab == IdleTab.JoinSteam));
        _idleTabs.Add(new TabRecord(
            "RimCoop_TabCreateRoom".Translate(),
            () => SwitchIdleTab(IdleTab.HostSteam),
            _tab == IdleTab.HostSteam));
        _idleTabs.Add(new TabRecord(
            "RimCoop_TabAdvancedDirect".Translate(),
            () => SwitchIdleTab(IdleTab.AdvancedDirect),
            _tab == IdleTab.AdvancedDirect));
        TabDrawer.DrawTabs(cardRect, _idleTabs);

        var inner = cardRect.ContractedBy(14f);

        // Optional inline reject banner from previous attempt
        float errReserve = 0f;
        if (!string.IsNullOrEmpty(_validationError))
            errReserve = 24f;
        var panelRect = new Rect(inner.x, inner.y, inner.width, inner.height - errReserve);

        switch (_tab)
        {
            case IdleTab.JoinSteam:
                DrawIdleJoinSteamTab(panelRect);
                break;
            case IdleTab.HostSteam:
                DrawIdleHostSteamTab(panelRect);
                break;
            case IdleTab.AdvancedDirect:
                DrawIdleAdvancedDirectTab(panelRect);
                break;
        }

        if (!string.IsNullOrEmpty(_validationError))
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = ColorLibrary.RedReadable;
            Widgets.Label(new Rect(inner.x, inner.yMax - 20f, inner.width, 20f), _validationError);
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
        }

        DrawIdleFooter(footerRect);
    }

    private void SwitchIdleTab(IdleTab tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        _validationError = null;
        if (tab == IdleTab.JoinSteam && SteamRoomService.IsSteamAvailable)
            SteamRoomService.RequestRoomList();
    }

    private static bool DrawChoiceButton(Rect rect, string label, bool active, string? tooltip = null)
    {
        GameFont prevFont = Text.Font;
        Text.Font = GameFont.Tiny;
        bool clicked = Widgets.ButtonText(
            rect,
            label,
            drawBackground: true,
            doMouseoverSound: true,
            textColor: active ? Color.white : SubtleText,
            active: true);
        if (active)
        {
            Widgets.DrawBoxSolid(rect.ContractedBy(1f), ActiveChoiceOverlay);
            Color prev = GUI.color;
            GUI.color = ActiveChoiceOutline;
            Widgets.DrawBox(rect, 1);
            GUI.color = prev;
        }
        if (!string.IsNullOrEmpty(tooltip))
            TooltipHandler.TipRegion(rect, tooltip);
        Text.Font = prevFont;
        return clicked;
    }

    private void DrawIdleJoinSteamTab(Rect rect)
    {
        float y = rect.y;
        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_PlayerName".Translate(), ref _playerName, OnPlayerNameEdited);
        y += 36f;

        if (!SteamRoomService.IsSteamAvailable)
        {
            DrawInlineNotice(new Rect(rect.x, y, rect.width, 32f), "RimCoop_SteamOfflineDirectHint".Translate(), DotAmber);
            return;
        }

        if (RimCoopSession.LastReject is { } reject)
        {
            float rejH = DrawRejectBanner(new Rect(rect.x, y, rect.width, 54f), reject);
            y += rejH + 8f;
        }

        // Room browser header
        var rooms = SteamRoomService.DiscoveredRooms;
        var hdrRect = new Rect(rect.x, y, rect.width, 24f);
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        string hdr = SteamRoomService.IsRefreshingRooms
            ? "RimCoop_SteamRefreshing".Translate().ToString()
            : "RimCoop_SteamRoomsHeader".Translate(rooms.Count).ToString();
        Widgets.Label(new Rect(hdrRect.x, hdrRect.y, hdrRect.width - 96f, hdrRect.height), hdr);
        Text.Font = GameFont.Tiny;
        if (Widgets.ButtonText(new Rect(hdrRect.xMax - 88f, hdrRect.y + 1f, 88f, 22f), "RimCoop_SteamBtnRefresh".Translate()))
            SteamRoomService.RequestRoomList();
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
        y += 28f;

        // Room browser list (flexible height above password + lobby ID rows)
        float bottomFormH = 88f;
        float listH = Mathf.Max(76f, rect.yMax - y - bottomFormH - 10f);
        var listBox = new Rect(rect.x, y, rect.width, listH);
        Widgets.DrawBoxSolidWithOutline(listBox, InsetBg, CardOutline, 1);
        var listInner = listBox.ContractedBy(6f);

        if (rooms.Count == 0)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listInner, SteamRoomService.IsRefreshingRooms
                ? "RimCoop_SteamRefreshing".Translate()
                : "RimCoop_SteamNoRooms".Translate());
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
        }
        else
        {
            float rowH = 30f;
            var view = new Rect(0f, 0f, listInner.width - 16f, rooms.Count * rowH);
            Widgets.BeginScrollView(listInner, ref _roomsScrollPos, view);
            for (int i = 0; i < rooms.Count; i++)
            {
                var room = rooms[i];
                var rowRect = new Rect(0f, i * rowH, view.width, rowH - 2f);
                bool selected = _selectedLobbyId == room.LobbyId;
                if (selected)
                    Widgets.DrawBoxSolidWithOutline(rowRect, SelectedRowBg, SelectedRowOutline, 1);
                else if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.025f));
                if (Mouse.IsOver(rowRect) && !selected)
                    Widgets.DrawHighlight(rowRect);

                string rowLabel = !room.IsCompatibleProtocol
                    ? "RimCoop_SteamRoomRowIncompatible".Translate(room.RoomName, room.MemberCount, room.MemberLimit)
                    : (room.HasPassword
                        ? "RimCoop_SteamRoomRowLocked".Translate(room.RoomName, room.MemberCount, room.MemberLimit, room.ModCount)
                        : "RimCoop_SteamRoomRow".Translate(room.RoomName, room.MemberCount, room.MemberLimit, room.ModCount));

                var labelRect = new Rect(rowRect.x + 8f, rowRect.y, rowRect.width - 78f, rowRect.height);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = room.IsCompatibleProtocol ? Color.white : Color.gray;
                Widgets.Label(labelRect, rowLabel);
                if (Widgets.ButtonInvisible(labelRect))
                {
                    _selectedLobbyId = room.LobbyId;
                    _selectedLobbyLabel = room.RoomName;
                    _lobbyIdInput = room.LobbyId.ToString(CultureInfo.InvariantCulture);
                }

                var joinRect = new Rect(rowRect.xMax - 64f, rowRect.y + 3f, 60f, rowRect.height - 6f);
                if (Widgets.ButtonText(joinRect, "RimCoop_BtnJoin".Translate()))
                {
                    _selectedLobbyId = room.LobbyId;
                    _selectedLobbyLabel = room.RoomName;
                    _lobbyIdInput = room.LobbyId.ToString(CultureInfo.InvariantCulture);
                    TryStartSteamJoin();
                }
                GUI.color = Color.white;
            }
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
            Widgets.EndScrollView();
        }

        // Room Password + Join by Lobby ID / Host SteamID rows
        float pwY = listBox.yMax + 10f;
        DrawLabeledTextRow(
            new Rect(rect.x, pwY, rect.width, 28f),
            "RimCoop_RoomPassword".Translate(),
            ref _roomPassword,
            null,
            placeholder: "RimCoop_RoomPasswordJoinHint".Translate());

        float idY = pwY + 34f;
        Text.Font = GameFont.Tiny;
        GUI.color = SubtleText;
        Widgets.Label(new Rect(rect.x, idY, rect.width, 18f), "RimCoop_SteamJoinByIdHeader".Translate());
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        var idInputRect = new Rect(rect.x, idY + 20f, rect.width - 96f, 28f);
        string editedId = Widgets.TextField(idInputRect, _lobbyIdInput);
        if (!string.Equals(editedId, _lobbyIdInput, StringComparison.Ordinal))
        {
            _lobbyIdInput = editedId;
            _selectedLobbyId = 0;
            _selectedLobbyLabel = string.Empty;
        }
        if (Widgets.ButtonText(new Rect(idInputRect.xMax + 8f, idY + 20f, 88f, 28f), "RimCoop_BtnJoin".Translate()))
            TryStartSteamJoin();
    }

    private void DrawIdleHostSteamTab(Rect rect)
    {
        float y = rect.y;
        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_PlayerName".Translate(), ref _playerName, OnPlayerNameEdited);
        y += 36f;

        if (!SteamRoomService.IsSteamAvailable)
        {
            DrawInlineNotice(new Rect(rect.x, y, rect.width, 32f), "RimCoop_SteamOfflineDirectHint".Translate(), DotAmber);
            return;
        }

        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_SteamRoomTitle".Translate(), ref _roomTitle, null);
        y += 36f;

        DrawLabeledTextRow(
            new Rect(rect.x, y, rect.width, 28f),
            "RimCoop_RoomPassword".Translate(),
            ref _roomPassword,
            null,
            placeholder: "RimCoop_RoomPasswordHostHint".Translate());
        y += 36f;

        // Visibility segmented buttons (unified native RimWorld ButtonText style)
        float labelW = 128f;
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = SubtleText;
        Widgets.Label(new Rect(rect.x, y, labelW, 28f), "RimCoop_SteamVisibility".Translate());
        GUI.color = Color.white;
        float fieldX = rect.x + labelW + 8f;
        float fieldW = rect.width - labelW - 8f;
        float visW = (fieldW - 12f) / 3f;
        DrawVisibilityButton(new Rect(fieldX, y + 1f, visW, 26f), 0, "RimCoop_SteamVisFriends".Translate());
        DrawVisibilityButton(new Rect(fieldX + visW + 6f, y + 1f, visW, 26f), 1, "RimCoop_SteamVisPublic".Translate());
        DrawVisibilityButton(new Rect(fieldX + (visW + 6f) * 2f, y + 1f, visW, 26f), 2, "RimCoop_SteamVisInvite".Translate());
        y += 36f;

        // Max players stepper
        GUI.color = SubtleText;
        Widgets.Label(new Rect(rect.x, y, labelW, 28f), "RimCoop_SteamMaxPlayers".Translate());
        GUI.color = Color.white;
        if (Widgets.ButtonText(new Rect(fieldX, y + 2f, 32f, 24f), "-") && _maxPlayers > 2)
        {
            _maxPlayers--;
            RimCoopMod.Settings.MaxPlayers = _maxPlayers;
            RimCoopMod.Settings.Write();
        }
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(new Rect(fieldX + 34f, y, 48f, 28f), _maxPlayers.ToString(CultureInfo.InvariantCulture));
        Text.Anchor = TextAnchor.UpperLeft;
        if (Widgets.ButtonText(new Rect(fieldX + 84f, y + 2f, 32f, 24f), "+") && _maxPlayers < 16)
        {
            _maxPlayers++;
            RimCoopMod.Settings.MaxPlayers = _maxPlayers;
            RimCoopMod.Settings.Write();
        }
        y += 38f;

        Widgets.DrawLineHorizontal(rect.x, y, rect.width);
        y += 10f;

        DrawAutoApproveToggle(new Rect(rect.x, y, rect.width, 26f));
        y += 32f;

        DrawPausePolicyCompact(new Rect(rect.x, y, rect.width, 60f));
    }

    private void DrawIdleAdvancedDirectTab(Rect rect)
    {
        float y = rect.y;
        if (!SteamRoomService.IsSteamAvailable)
        {
            DrawInlineNotice(new Rect(rect.x, y, rect.width, 30f), "RimCoop_SteamOfflineDirectHint".Translate(), DotAmber);
            y += 38f;
        }

        if (RimCoopSession.LastReject is { } reject)
        {
            float rejH = DrawRejectBanner(new Rect(rect.x, y, rect.width, 54f), reject);
            y += rejH + 8f;
        }

        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_PlayerName".Translate(), ref _playerName, OnPlayerNameEdited);
        y += 34f;

        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_HostAddress".Translate(), ref _hostAddress, null);
        y += 34f;

        DrawLabeledTextRow(new Rect(rect.x, y, rect.width, 28f), "RimCoop_Port".Translate(), ref _portBuffer, null);
        y += 34f;

        DrawLabeledTextRow(
            new Rect(rect.x, y, rect.width, 28f),
            "RimCoop_RoomPassword".Translate(),
            ref _roomPassword,
            null,
            placeholder: "RimCoop_RoomPasswordDirectHint".Translate());
        y += 34f;

        bool prevLoop = _loopbackOnly;
        Widgets.CheckboxLabeled(new Rect(rect.x, y, rect.width, 24f), "RimCoop_LoopbackOnly".Translate(), ref _loopbackOnly);
        if (_loopbackOnly != prevLoop)
        {
            RimCoopMod.Settings.LoopbackOnly = _loopbackOnly;
            RimCoopMod.Settings.Write();
        }
        y += 28f;

        DrawAutoApproveToggle(new Rect(rect.x, y, rect.width, 24f));
    }

    private void DrawIdleFooter(Rect rect)
    {
        if (_tab == IdleTab.JoinSteam)
        {
            // Keep footer clean: primary action sits beside lobby input / rows, footer only offers quick switch to Host
            if (Widgets.ButtonText(new Rect(rect.x, rect.y + 2f, 160f, 34f), "RimCoop_TabCreateRoom".Translate()))
            {
                _tab = IdleTab.HostSteam;
                _validationError = null;
            }
            if (Widgets.ButtonText(new Rect(rect.xMax - 120f, rect.y + 2f, 120f, 34f), "CloseButton".Translate()))
                Close();
        }
        else if (_tab == IdleTab.HostSteam)
        {
            bool steamAvailable = SteamRoomService.IsSteamAvailable;
            GUI.color = steamAvailable ? Color.white : new Color(0.7f, 0.7f, 0.7f, 0.75f);
            var createBtn = new Rect(rect.xMax - 180f, rect.y + 2f, 180f, 34f);
            if (Widgets.ButtonText(createBtn, "RimCoop_SteamBtnCreateRoom".Translate()) && steamAvailable)
                TryStartSteamHost();
            GUI.color = Color.white;

            if (Widgets.ButtonText(new Rect(rect.x, rect.y + 2f, 150f, 34f), "RimCoop_TabJoinRoom".Translate()))
            {
                _tab = IdleTab.JoinSteam;
                _validationError = null;
                if (steamAvailable)
                    SteamRoomService.RequestRoomList();
            }
        }
        else
        {
            float gap = 10f;
            float btnW = (rect.width - gap) * 0.5f;
            if (Widgets.ButtonText(new Rect(rect.x, rect.y + 2f, btnW, 34f), "RimCoop_BtnDirectHost".Translate()))
                TryStartDirectHost();
            if (Widgets.ButtonText(new Rect(rect.x + btnW + gap, rect.y + 2f, btnW, 34f), "RimCoop_BtnDirectJoin".Translate()))
                TryStartDirectJoin();
        }
    }

    // =========================================================================
    // Active Host View (Focused on Room Status, Invites, Approvals, Players)
    // =========================================================================

    private void DrawActiveHostView(Rect bodyRect, Rect footerRect)
    {
        float y = bodyRect.y;
        var server = RimCoopSession.HostServer;
        if (server == null) return;

        bool isSteamHost = RimCoopSession.ActiveTransportMode == RimCoopTransportMode.Steam && !server.IsListeningTcp;
        ulong lobbyId = SteamRoomService.ActiveHostLobbyId;

        // 1. Compact room status card
        float cardH = isSteamHost ? 84f : 58f;
        var statusCard = new Rect(bodyRect.x, y, bodyRect.width, cardH);
        Widgets.DrawBoxSolidWithOutline(statusCard, CardBg, CardOutline, 1);
        var inner = statusCard.ContractedBy(10f);

        Widgets.DrawBoxSolid(new Rect(inner.x, inner.y + 6f, 8f, 8f), DotGreen);
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        string hostLine = isSteamHost
            ? "RimCoop_SteamHostingLine".Translate(RimCoopSession.AuthenticatedPeerCount)
            : "RimCoop_HostingLine".Translate(server.Port, RimCoopSession.AuthenticatedPeerCount);
        if (RimCoopSession.IsHostPasswordProtected)
            hostLine += "  [" + "RimCoop_RoomLockedBadge".Translate() + "]";
        Widgets.Label(new Rect(inner.x + 14f, inner.y, inner.width - 14f, 20f), hostLine);

        var stats = server.Stats;
        Text.Font = GameFont.Tiny;
        GUI.color = SubtleText;
        Widgets.Label(
            new Rect(inner.x + 14f, inner.y + 20f, inner.width - 14f, 18f),
            "RimCoop_TrafficCompactHost".Translate(
                stats.SendKBps.ToString("F1", CultureInfo.InvariantCulture),
                stats.RecvKBps.ToString("F1", CultureInfo.InvariantCulture),
                stats.PacketsPerSec.ToString("F0", CultureInfo.InvariantCulture)));
        GUI.color = Color.white;

        if (isSteamHost)
        {
            float idY = inner.y + 42f;
            Widgets.Label(
                new Rect(inner.x + 14f, idY + 2f, inner.width - 190f, 20f),
                lobbyId != 0
                    ? "RimCoop_SteamLobbyActive".Translate(lobbyId.ToString(CultureInfo.InvariantCulture))
                    : "RimCoop_SteamLobbyCreating".Translate());

            if (lobbyId != 0 && Widgets.ButtonText(new Rect(inner.xMax - 170f, idY, 80f, 22f), "RimCoop_SteamBtnCopyId".Translate()))
            {
                GUIUtility.systemCopyBuffer = lobbyId.ToString(CultureInfo.InvariantCulture);
                Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_SteamIdCopied".Translate(), MessageTypeDefOf.NeutralEvent, historical: false));
            }
            if (Widgets.ButtonText(new Rect(inner.xMax - 84f, idY, 84f, 22f), "RimCoop_SteamBtnInvite".Translate()))
                SteamRoomService.OpenInviteOverlay();
        }
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
        y += cardH + 8f;

        // 2. Contextual banners (not in save / pending approvals)
        if (Current.ProgramState != ProgramState.Playing)
        {
            int waiting = MirrorWorldBootstrap.ApprovedWaitingPeerCount;
            string hint = isSteamHost
                ? (waiting > 0
                    ? "RimCoop_SteamHostLoadSaveHint".Translate(waiting)
                    : "RimCoop_SteamHostEnterSaveHint".Translate())
                : (waiting > 0
                    ? "RimCoop_HostLoadSaveHint".Translate(server.Port, waiting)
                    : "RimCoop_HostEnterSaveHint".Translate(server.Port));
            DrawInlineNotice(new Rect(bodyRect.x, y, bodyRect.width, 28f), hint, DotAmber);
            y += 34f;
        }

        var pendingPeers = MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot();
        if (pendingPeers.Count > 0)
        {
            if (Current.ProgramState == ProgramState.Playing)
            {
                GUI.color = ColorLibrary.Gold;
                if (Widgets.ButtonText(new Rect(bodyRect.x, y, bodyRect.width, 28f), "RimCoop_AllowJoin".Translate(pendingPeers.Count)))
                {
                    foreach (int peerId in pendingPeers)
                        MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId);
                }
                GUI.color = Color.white;
            }
            else
            {
                DrawInlineNotice(new Rect(bodyRect.x, y, bodyRect.width, 28f), "RimCoop_EnterSaveToAllow".Translate(pendingPeers.Count), DotAmber);
            }
            y += 34f;
        }

        // 3. Optional collapsible Room Settings card (default collapsed to stay uncluttered)
        float settingsH = _showHostSettings ? 144f : 0f;
        var toggleRect = new Rect(bodyRect.x, bodyRect.yMax - 24f - (settingsH > 0 ? settingsH + 6f : 0f), bodyRect.width, 24f);
        float peersH = Mathf.Max(80f, toggleRect.y - y - 8f);
        DrawHostPeersPanel(new Rect(bodyRect.x, y, bodyRect.width, peersH));

        Text.Font = GameFont.Tiny;
        if (Widgets.ButtonText(toggleRect, (_showHostSettings ? "RimCoop_HostRoomSettingsHide" : "RimCoop_HostRoomSettingsToggle").Translate()))
        {
            _showHostSettings = !_showHostSettings;
            if (_showHostSettings)
                _roomPassword = RimCoopSession.ActiveHostPassword;
        }
        Text.Font = GameFont.Small;

        if (_showHostSettings)
        {
            var settingsCard = new Rect(bodyRect.x, toggleRect.yMax + 6f, bodyRect.width, settingsH);
            Widgets.DrawBoxSolidWithOutline(settingsCard, CardBg, CardOutline, 1);
            var sInner = settingsCard.ContractedBy(10f);

            var pwRow = new Rect(sInner.x, sInner.y, sInner.width - 78f, 24f);
            DrawLabeledTextRow(
                pwRow,
                "RimCoop_RoomPassword".Translate(),
                ref _roomPassword,
                null,
                placeholder: "RimCoop_RoomPasswordHostHint".Translate());
            Text.Font = GameFont.Tiny;
            if (Widgets.ButtonText(new Rect(sInner.xMax - 72f, sInner.y, 72f, 24f), "RimCoop_BtnApplyPassword".Translate()))
            {
                RimCoopSession.SetHostRoomPassword(_roomPassword);
                _roomPassword = RimCoopSession.ActiveHostPassword;
                string feedback = RimCoopSession.IsHostPasswordProtected
                    ? "RimCoop_PasswordUpdatedMsg".Translate()
                    : "RimCoop_PasswordClearedMsg".Translate();
                Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message(feedback, MessageTypeDefOf.TaskCompletion, historical: false));
            }
            Text.Font = GameFont.Small;

            DrawAutoApproveToggle(new Rect(sInner.x, sInner.y + 30f, sInner.width, 24f));
            DrawPausePolicyCompact(new Rect(sInner.x, sInner.y + 58f, sInner.width, 52f));

            var hostCompat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: true);
            if (hostCompat.MissingModCount > 0 || hostCompat.VersionMismatchModCount > 0 || hostCompat.RejectedWriteCount > 0)
            {
                Text.Font = GameFont.Tiny;
                GUI.color = ColorLibrary.Gold;
                Widgets.Label(new Rect(sInner.x, sInner.yMax - 16f, sInner.width, 16f),
                    "RimCoop_DialogCompatPeers".Translate(
                        hostCompat.MissingModCount,
                        hostCompat.VersionMismatchModCount,
                        hostCompat.RejectedWriteCount,
                        hostCompat.CatalogRetryCount));
                GUI.color = Color.white;
                Text.Font = GameFont.Small;
            }
        }

        // Footer
        GUI.color = DangerTint;
        if (Widgets.ButtonText(new Rect(footerRect.xMax - 150f, footerRect.y + 2f, 150f, 34f), "RimCoop_BtnCloseRoom".Translate()))
            RimCoopSession.StopAll();
        GUI.color = Color.white;

        if (Widgets.ButtonText(new Rect(footerRect.x, footerRect.y + 2f, 120f, 34f), "CloseButton".Translate()))
            Close();
    }

    // =========================================================================
    // Active Client View (Clean Status Card + Progress + Reconnect / Leave)
    // =========================================================================

    private void DrawActiveClientView(Rect bodyRect, Rect footerRect)
    {
        var client = RimCoopSession.ClientConnection;
        if (client == null) return;

        float y = bodyRect.y;
        var card = new Rect(bodyRect.x, y, bodyRect.width, 108f);
        Widgets.DrawBoxSolidWithOutline(card, CardBg, CardOutline, 1);
        var inner = card.ContractedBy(12f);

        Color dotColor = RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Rejected
            ? DotRed
            : (RimCoopSession.IsClientAuthenticated && MirrorWorldBootstrap.IsMirrorWorldReady ? DotGreen : DotAmber);
        Widgets.DrawBoxSolid(new Rect(inner.x, inner.y + 6f, 8f, 8f), dotColor);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(inner.x + 14f, inner.y, inner.width - 14f, 22f), RimCoopOverlay.BuildClientStatusText());

        var s = client.Stats;
        Text.Font = GameFont.Tiny;
        GUI.color = SubtleText;
        Widgets.Label(
            new Rect(inner.x + 14f, inner.y + 26f, inner.width - 14f, 18f),
            "RimCoop_TrafficCompactClient".Translate(
                s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture),
                s.SendKBps.ToString("F1", CultureInfo.InvariantCulture),
                RimCoopSession.ClientRttMs.ToString(CultureInfo.InvariantCulture)));
        GUI.color = Color.white;

        if (MirrorWorldBootstrap.IsReceivingSnapshot)
        {
            float pct = Mathf.Clamp01(MirrorWorldBootstrap.SnapshotProgress01);
            var barRect = new Rect(inner.x, inner.y + 52f, inner.width, 22f);
            Widgets.FillableBar(barRect, pct);
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(barRect, "RimCoop_SnapshotProgress".Translate(Mathf.RoundToInt(pct * 100f)));
            Text.Anchor = TextAnchor.UpperLeft;
        }
        else if (!client.IsConnected &&
                 RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Connecting &&
                 client.LastConnectError != SocketError.Success)
        {
            GUI.color = ColorLibrary.Gold;
            Widgets.Label(new Rect(inner.x + 14f, inner.y + 52f, inner.width - 14f, 24f),
                RimCoopOverlay.LocalizeSocketError(client.LastConnectError));
            GUI.color = Color.white;
        }

        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
        y += card.height + 10f;

        if (RimCoopSession.LastReject is { } reject)
        {
            float rejH = DrawRejectBanner(new Rect(bodyRect.x, y, bodyRect.width, 66f), reject);
            y += rejH + 10f;
        }

        var clientCompat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: false);
        int missingCount = Math.Max(clientCompat.MissingModCount, MirrorSurrogateDefRegistry.MissingModNames.Count);
        if (MirrorCompatibilityRegistry.IsClientCompatibilityActive || missingCount > 0 || clientCompat.VersionMismatchModCount > 0)
        {
            var compatCard = new Rect(bodyRect.x, y, bodyRect.width, 54f);
            Widgets.DrawBoxSolidWithOutline(compatCard, new Color(0.20f, 0.16f, 0.08f, 0.72f), DotAmber, 1);
            var cInner = compatCard.ContractedBy(8f);
            Text.Font = GameFont.Tiny;
            GUI.color = ColorLibrary.Gold;
            Widgets.Label(new Rect(cInner.x, cInner.y, cInner.width, 18f),
                "RimCoop_CompatDialogSummary".Translate(
                    missingCount,
                    clientCompat.VersionMismatchModCount,
                    clientCompat.ReadOnlyEntityCount,
                    clientCompat.VisualPlaceholderCount,
                    clientCompat.SanitizedPrunedItemCount));
            Widgets.Label(new Rect(cInner.x, cInner.y + 20f, cInner.width, 18f), "RimCoop_CompatInstallAdvice".Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;

            var tipLines = new List<string>(3);
            if (MirrorSurrogateDefRegistry.MissingModNames.Count > 0)
                tipLines.Add("RimCoop_DialogTipMissing".Translate(
                    string.Join(", ", MirrorSurrogateDefRegistry.MissingModNames.Take(12))).ToString());
            var verMods = MirrorCompatibilityRegistry.GetClientVersionMismatchModNames();
            if (verMods.Count > 0)
                tipLines.Add("RimCoop_DialogTipVersionMismatch".Translate(
                    string.Join(", ", verMods.Take(12))).ToString());
            tipLines.Add("RimCoop_DialogTipCompatStats".Translate(
                clientCompat.RejectedWriteCount,
                clientCompat.CatalogRetryCount,
                clientCompat.SinglePeerRecoveryCount,
                clientCompat.LastRecoveryOutcome).ToString());
            TooltipHandler.TipRegion(compatCard, string.Join("\n", tipLines));
        }

        // Footer
        if (Widgets.ButtonText(new Rect(footerRect.x, footerRect.y + 2f, 120f, 34f), "CloseButton".Translate()))
            Close();

        GUI.color = DangerTint;
        if (Widgets.ButtonText(new Rect(footerRect.xMax - 150f, footerRect.y + 2f, 150f, 34f), "RimCoop_BtnDisconnect".Translate()))
            RimCoopSession.StopAll();
        GUI.color = Color.white;
    }

    // =========================================================================
    // Shared Clean Components
    // =========================================================================

    private void DrawLabeledTextRow(Rect rect, string label, ref string value, Action<string>? onChanged, string? placeholder = null)
    {
        float labelW = 128f;
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = SubtleText;
        Widgets.Label(new Rect(rect.x, rect.y, labelW, rect.height), label);
        GUI.color = Color.white;
        Text.Anchor = TextAnchor.UpperLeft;

        var fieldRect = new Rect(rect.x + labelW + 8f, rect.y + 1f, rect.width - labelW - 8f, rect.height - 2f);
        string edited = Widgets.TextField(fieldRect, value);
        if (!string.Equals(edited, value, StringComparison.Ordinal))
        {
            value = edited;
            onChanged?.Invoke(edited);
        }

        if (string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(placeholder) && Event.current?.type == EventType.Repaint)
        {
            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = PlaceholderText;
            Widgets.Label(new Rect(fieldRect.x + 6f, fieldRect.y, fieldRect.width - 10f, fieldRect.height), placeholder);
            GUI.color = prevColor;
            Text.Anchor = prevAnchor;
            Text.Font = prevFont;
        }
    }

    private void OnPlayerNameEdited(string edited)
    {
        RimCoopMod.Settings.PlayerName = edited.Trim();
        RimCoopMod.Settings.Write();
        RimCoopSession.ClearLocalPlayerNameOverride();
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    private void DrawAutoApproveToggle(Rect rect)
    {
        bool prev = _autoApproveJoin;
        Widgets.CheckboxLabeled(rect, "RimCoop_AutoApproveJoin".Translate(), ref _autoApproveJoin);
        if (_autoApproveJoin != prev)
        {
            RimCoopMod.Settings.AutoApproveJoin = _autoApproveJoin;
            RimCoopMod.Settings.Write();
            if (RimCoopSession.IsHost)
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
                if (_autoApproveJoin)
                    MirrorWorldBootstrap.ApproveAllPendingPeers();
            }
        }
    }

    private void DrawVisibilityButton(Rect rect, int value, string label)
    {
        if (DrawChoiceButton(rect, label, active: _lobbyVisibility == value))
        {
            _lobbyVisibility = value;
            RimCoopMod.Settings.SteamLobbyVisibility = value;
            RimCoopMod.Settings.Write();
        }
    }

    private static void DrawPausePolicyCompact(Rect rect)
    {
        var snap = Sync.CoopPresenceManager.GetPauseSnapshot();
        float labelW = 128f;
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        var labelRect = new Rect(rect.x, rect.y, labelW, 22f);
        GUI.color = SubtleText;
        Widgets.Label(labelRect, "RimCoop_TimePolicyLabel".Translate());
        GUI.color = Color.white;
        if (Mouse.IsOver(labelRect))
            Widgets.DrawHighlight(labelRect);
        TooltipHandler.TipRegion(labelRect, "RimCoop_TimePolicyTip".Translate());

        float bx = rect.x + labelW + 8f;
        float bw = (rect.width - labelW - 8f - 12f) / 3f;
        DrawPolicyButton(
            new Rect(bx, rect.y, bw, 22f),
            Sync.CoopPausePolicy.FreeControl,
            "RimCoop_TimePolicyFree".Translate(),
            "RimCoop_TimePolicyFreeTip".Translate(),
            snap.Policy);
        DrawPolicyButton(
            new Rect(bx + bw + 6f, rect.y, bw, 22f),
            Sync.CoopPausePolicy.PausePriority,
            "RimCoop_TimePolicyPausePriority".Translate(),
            "RimCoop_TimePolicyPausePriorityTip".Translate(),
            snap.Policy);
        DrawPolicyButton(
            new Rect(bx + (bw + 6f) * 2f, rect.y, bw, 22f),
            Sync.CoopPausePolicy.CoopPause,
            "RimCoop_TimePolicyCoop".Translate(),
            "RimCoop_TimePolicyCoopTip".Translate(),
            snap.Policy);

        if (snap.Policy == Sync.CoopPausePolicy.CoopPause)
        {
            var optRow = new Rect(rect.x, rect.y + 28f, rect.width, 22f);
            bool waitStart = Sync.CoopPresenceManager.WaitForDesignatedOnStart;
            bool prevWait = waitStart;
            var waitRect = new Rect(optRow.x, optRow.y, 178f, 22f);
            Widgets.CheckboxLabeled(waitRect, "RimCoop_TimePolicyWaitDesignated".Translate(), ref waitStart);
            TooltipHandler.TipRegion(waitRect, "RimCoop_TimePolicyWaitDesignatedTip".Translate());
            if (waitStart != prevWait)
                Sync.CoopPresenceManager.WaitForDesignatedOnStart = waitStart;

            var dcLabelRect = new Rect(optRow.x + 188f, optRow.y, 62f, 22f);
            Widgets.Label(dcLabelRect, "RimCoop_TimePolicyDcWaitLabel".Translate());
            int curTimeout = Sync.CoopPresenceManager.DisconnectWaitTimeoutSeconds;
            var dcBtnRect = new Rect(optRow.x + 252f, optRow.y + 1f, 56f, 20f);
            TooltipHandler.TipRegion(new Rect(dcLabelRect.x, optRow.y, dcBtnRect.xMax - dcLabelRect.x, 22f), "RimCoop_TimePolicyDcWaitTip".Translate());
            if (Widgets.ButtonText(dcBtnRect, "RimCoop_TimePolicyTimeoutSec".Translate(curTimeout)))
            {
                int idx = Array.IndexOf(DisconnectWaitChoices, curTimeout);
                int next = DisconnectWaitChoices[(idx + 1) % DisconnectWaitChoices.Length];
                Sync.CoopPresenceManager.DisconnectWaitTimeoutSeconds = next;
            }

            if (RimCoopSession.IsHost && (snap.ActiveReasons != Sync.CoopPauseReason.None || snap.ActiveWaitPeerCount > 0))
            {
                if (Widgets.ButtonText(new Rect(optRow.xMax - 96f, optRow.y + 1f, 96f, 20f), "RimCoop_TimePolicyReleaseWaits".Translate()))
                    Sync.CoopPresenceManager.HostReleaseAllWaits();
            }
        }
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
    }

    private static void DrawPolicyButton(Rect rect, Sync.CoopPausePolicy target, string label, string tooltip, Sync.CoopPausePolicy current)
    {
        if (DrawChoiceButton(rect, label, active: current == target, tooltip: tooltip))
        {
            Sync.CoopPresenceManager.PausePolicy = target;
            if (target == Sync.CoopPausePolicy.FreeControl)
                Sync.CoopPresenceManager.HostReleaseAllWaits();
        }
    }

    private static void DrawInlineNotice(Rect rect, string message, Color accent)
    {
        Widgets.DrawBoxSolidWithOutline(rect, new Color(accent.r * 0.22f, accent.g * 0.20f, accent.b * 0.12f, 0.72f), accent, 1);
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = new Color(1f, 0.94f, 0.78f, 1f);
        Widgets.Label(new Rect(rect.x + 10f, rect.y, rect.width - 20f, rect.height), message);
        GUI.color = Color.white;
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
    }

    private static float DrawRejectBanner(Rect rect, RejectPayload reject)
    {
        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.28f, 0.08f, 0.08f, 0.72f), ColorLibrary.RedReadable, 1);
        var inner = rect.ContractedBy(8f);
        Text.Font = GameFont.Tiny;
        GUI.color = ColorLibrary.RedReadable;
        string localizedReason = RimCoopOverlay.LocalizeRejectReason(reject.Reason);
        Widgets.Label(new Rect(inner.x, inner.y, inner.width - 66f, 16f), "RimCoop_RejectDetailHeader".Translate(localizedReason));
        GUI.color = Color.white;

        if (Widgets.ButtonText(new Rect(inner.xMax - 60f, inner.y - 1f, 60f, 18f), "RimCoop_BtnCopyDiag".Translate()))
        {
            GUIUtility.systemCopyBuffer = $"[RimCoop] {localizedReason}: {reject.Detail}";
            Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_DiagCopied".Translate(), MessageTypeDefOf.NeutralEvent, historical: false));
        }

        Widgets.Label(new Rect(inner.x, inner.y + 18f, inner.width, inner.height - 18f),
            string.IsNullOrWhiteSpace(reject.Detail) ? localizedReason : reject.Detail);
        Text.Font = GameFont.Small;
        return rect.height;
    }

    private void DrawHostPeersPanel(Rect rect)
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        Widgets.DrawBoxSolidWithOutline(rect, CardBg, CardOutline, 1);
        var inner = rect.ContractedBy(8f);

        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 18f), "RimCoop_PeersHeader".Translate(peers.Count));

        var listRect = new Rect(inner.x, inner.y + 22f, inner.width, inner.height - 22f);
        if (peers.Count == 0)
        {
            GUI.color = Color.gray;
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(listRect, "RimCoop_NoPeers".Translate());
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
            return;
        }

        float rowH = 28f;
        var viewRect = new Rect(0f, 0f, listRect.width - 16f, peers.Count * rowH);
        Widgets.BeginScrollView(listRect, ref _peersScrollPos, viewRect);
        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            var rowRect = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
            if (i % 2 == 1)
                Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.025f));

            bool isSpec = PeerPermissionManager.Shared.IsSpectator(peer.PeerId);
            bool isWait = Sync.CoopPresenceManager.IsPeerDesignatedForWait(peer.PeerId);
            bool hasPauseHold = Sync.CoopPresenceManager.HasPlayerPauseHold(peer.PeerId);

            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(rowRect.x + 6f, rowRect.y, rowRect.width - 216f, rowRect.height),
                "RimCoop_PeerLine".Translate(peer.PeerId, peer.PlayerName, peer.LastRttMs));

            var waitRect = new Rect(rowRect.xMax - 204f, rowRect.y + 2f, 58f, rowRect.height - 4f);
            GUI.color = (isWait && !isSpec) ? ColorLibrary.Gold : (isSpec ? Color.gray : Color.white);
            string waitLabel = isSpec
                ? "RimCoop_PeerWaitSkip".Translate()
                : (isWait ? "RimCoop_PeerWaitActive".Translate() : "RimCoop_PeerWaitIdle".Translate());
            if (Widgets.ButtonText(waitRect, waitLabel) && !isSpec)
            {
                if (isWait || hasPauseHold)
                    Sync.CoopPresenceManager.HostReleasePeerWait(peer.PeerId);
                else
                    Sync.CoopPresenceManager.SetPeerDesignatedForWait(peer.PeerId, true, isSpectator: false);
                Sync.CoopPresenceManager.NotifyRosterChanged();
            }

            var specRect = new Rect(rowRect.xMax - 140f, rowRect.y + 2f, 74f, rowRect.height - 4f);
            GUI.color = isSpec ? ColorLibrary.Gold : Color.white;
            if (Widgets.ButtonText(specRect, (isSpec ? "RimCoop_PeerSpectator" : "RimCoop_PeerControl").Translate()))
            {
                bool nextSpec = !isSpec;
                PeerPermissionManager.Shared.SetSpectatorMode(peer.PeerId, nextSpec);
                if (nextSpec)
                    Sync.CoopPresenceManager.SetPeerDesignatedForWait(peer.PeerId, false, isSpectator: true);
                Sync.CoopPresenceManager.NotifyRosterChanged();
            }

            GUI.color = DangerTint;
            var kickRect = new Rect(rowRect.xMax - 60f, rowRect.y + 2f, 58f, rowRect.height - 4f);
            if (Widgets.ButtonText(kickRect, "RimCoop_BtnKick".Translate()))
                RimCoopSession.KickPeer(peer.PeerId);
            GUI.color = Color.white;
        }
        Widgets.EndScrollView();
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
    }

    // =========================================================================
    // Actions & Validation
    // =========================================================================

    private void TryStartSteamHost()
    {
        SaveSteamInputs();
        try
        {
            MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
            RimCoopSession.StartSteamHost(
                _roomTitle,
                (SteamLobbyVisibility)Math.Clamp(_lobbyVisibility, 0, 2),
                Math.Clamp(_maxPlayers, 2, 16),
                roomPassword: _roomPassword);
            _validationError = null;
        }
        catch (Exception ex)
        {
            _validationError = FormatStartHostError(ex, 0);
            Log.Warning($"[RimCoop] Failed to start Steam host: {ex}");
        }
    }

    private void TryStartSteamJoin()
    {
        SaveSteamInputs();
        string raw = _lobbyIdInput.Trim();
        ulong id = _selectedLobbyId;
        if (id == 0 && !SteamRoomService.TryParseSteamJoinArg(raw, out id))
        {
            _validationError = "RimCoop_SteamInvalidLobbyId".Translate();
            return;
        }
        try
        {
            if (SteamRoomService.IsIndividualSteamId(id))
                RimCoopSession.StartSteamClientByHostId(id, _selectedLobbyLabel, _roomPassword);
            else
                RimCoopSession.StartSteamClientByLobby(id, _selectedLobbyLabel, _roomPassword);
            _validationError = null;
        }
        catch (Exception ex)
        {
            _validationError = FormatStartClientError(ex);
            Log.Warning($"[RimCoop] Failed to join Steam room: {ex}");
        }
    }

    private void TryStartDirectHost()
    {
        if (!TryValidatePort(out int port)) return;
        SaveInputs(_playerName, RimCoopMod.Settings.HostAddress, port, _loopbackOnly, _autoApproveJoin);
        try
        {
            MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
            RimCoopSession.StartHost(port, _loopbackOnly, _roomPassword);
            _validationError = null;
        }
        catch (Exception ex)
        {
            _validationError = FormatStartHostError(ex, port);
            Log.Warning($"[RimCoop] Failed to start host: {ex}");
        }
    }

    private void TryStartDirectJoin()
    {
        if (!TryValidateEndpoint(out string host, out int port)) return;
        _hostAddress = host;
        _portBuffer = port.ToString(CultureInfo.InvariantCulture);
        SaveInputs(_playerName, host, port, _loopbackOnly, _autoApproveJoin);
        try
        {
            RimCoopSession.StartClient(host, port, _roomPassword);
            _validationError = null;
        }
        catch (Exception ex)
        {
            _validationError = FormatStartClientError(ex);
            Log.Warning($"[RimCoop] Failed to join host: {ex}");
        }
    }

    private void SaveSteamInputs()
    {
        RimCoopMod.Settings.PlayerName = (_playerName ?? string.Empty).Trim();
        RimCoopMod.Settings.SteamRoomTitle = (_roomTitle ?? string.Empty).Trim();
        RimCoopMod.Settings.SteamLobbyVisibility = Math.Clamp(_lobbyVisibility, 0, 2);
        RimCoopMod.Settings.MaxPlayers = Math.Clamp(_maxPlayers, 2, 16);
        RimCoopMod.Settings.AutoApproveJoin = _autoApproveJoin;
        RimCoopMod.Settings.Write();
        RimCoopSession.ClearLocalPlayerNameOverride();
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    internal static string InitialJoinAddress(string? savedAddress)
    {
        string trimmed = string.IsNullOrWhiteSpace(savedAddress) ? string.Empty : savedAddress.Trim();
        // Command-line test defaults stay in settings; loopback is not useful as
        // a prefilled address that a novice might send to another player.
        return trimmed == "127.0.0.1" ? string.Empty : trimmed;
    }

    private static bool ValidPort(string text, out int port) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535;

    private bool TryValidatePort(out int port)
    {
        if (ValidPort(_portBuffer, out port)) return true;
        _tab = IdleTab.AdvancedDirect;
        _validationError = "RimCoop_InvalidPort".Translate();
        return false;
    }

    // An explicit port in a pasted endpoint wins. Bare IPv6 never loses its last segment.
    internal static string? ParseEndpoint(string address, string fallback, out string host, out int port)
    {
        host = address.Trim();
        port = 0;
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return "RimCoop_InvalidHost";
        string portText = fallback;
        int colon = host.IndexOf(':');
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            if (end < 2 || !IPAddress.TryParse(host[1..end], out var ip) ||
                ip.AddressFamily != AddressFamily.InterNetworkV6) return "RimCoop_InvalidHost";
            if (end + 1 < host.Length)
            {
                if (host[end + 1] != ':') return "RimCoop_InvalidHost";
                portText = host[(end + 2)..];
            }
            host = host[1..end];
        }
        else if (colon >= 0 && colon == host.LastIndexOf(':'))
        {
            portText = host[(colon + 1)..];
            host = host[..colon];
        }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return "RimCoop_InvalidHost";
        return ValidPort(portText, out port) ? null : "RimCoop_InvalidPort";
    }

    private bool TryValidateEndpoint(out string host, out int port)
    {
        string? error = ParseEndpoint(_hostAddress, _portBuffer, out host, out port);
        if (error == null) return true;
        if (error == "RimCoop_InvalidPort") _tab = IdleTab.AdvancedDirect;
        _validationError = error.Translate();
        return false;
    }

    private static void SaveInputs(string playerName, string host, int port, bool loopbackOnly, bool autoApproveJoin)
    {
        RimCoopMod.Settings.PlayerName = (playerName ?? string.Empty).Trim();
        RimCoopMod.Settings.HostAddress = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        RimCoopMod.Settings.Port = port;
        RimCoopMod.Settings.LoopbackOnly = loopbackOnly;
        RimCoopMod.Settings.AutoApproveJoin = autoApproveJoin;
        RimCoopMod.Settings.Write();
        RimCoopSession.ClearLocalPlayerNameOverride();
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    internal static string FormatStartHostError(Exception ex, int port)
    {
        if (ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse)
            return "RimCoop_ErrStartHostPortInUse".Translate(port);
        return "RimCoop_ErrStartHostFailed".Translate(ex.Message);
    }

    internal static string FormatStartClientError(Exception ex) =>
        "RimCoop_ErrStartClientFailed".Translate(ex.Message);
}
