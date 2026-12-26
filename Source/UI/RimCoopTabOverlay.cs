using System.Globalization;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.UI;

/// <summary>
/// Hold-key multiplayer scoreboard overlay (default: Backslash '\') AND interactive
/// in-game Co-op Room Panel (<see cref="Window_RimCoopRoomPanel"/>, opened via Shift+'\' or clicking the status pill).
/// Gated by <see cref="RimCoopSettings.ShowPlayerListPanel"/>.
/// </summary>
public static class RimCoopTabOverlay
{
    public const KeyCode DefaultHotkey = KeyCode.Backslash;
    private const long SummaryCacheIntervalMs = 300;
    private static KeyBindingDef? _cachedKeyDef;
    private static bool _keyDefResolved;

    private static long _lastSummaryRefreshMs;
    private static int _cachedSummaryMode = -1;
    private static int _cachedSummaryPort = -1;
    private static int _cachedSummaryPlayerCount = -1;
    private static int _cachedSummarySendTenths = -1;
    private static int _cachedSummaryRecvTenths = -1;
    private static long _cachedSummaryRttMs = -1;
    private static string _cachedSummaryEndpoint = string.Empty;
    private static string _cachedSummaryText = string.Empty;
    private static readonly GUIContent _cachedSummaryContent = new();
    private static readonly Dictionary<long, GUIContent> _pingContentCache = new();
    private static GUIContent? _cachedPingHostContent;
    private static GUIContent? _cachedPingMeasuringContent;

    public static bool IsActiveSession => RimCoopSession.IsHost || RimCoopSession.IsMirrorClient;

    public static bool IsRoomPanelOpen => Find.WindowStack?.IsOpen<Window_RimCoopRoomPanel>() == true;

    private static KeyBindingDef? ResolveKeyDef()
    {
        if (!_keyDefResolved && PlayDataLoader.Loaded)
        {
            _keyDefResolved = true;
            _cachedKeyDef = DefDatabase<KeyBindingDef>.GetNamedSilentFail("RimCoop_PlayerList");
        }
        return _cachedKeyDef;
    }

    public static KeyCode GetActiveKeyCode()
    {
        var def = ResolveKeyDef();
        if (def != null && def.MainKey != KeyCode.None)
            return def.MainKey;
        return DefaultHotkey;
    }

    public static bool OpenRoomPanel(bool forceEvenIfInactive = false)
    {
        if (Find.WindowStack == null)
            return false;
        if (!forceEvenIfInactive && (!RimCoopMod.Settings.ShowPlayerListPanel || !IsActiveSession))
            return false;
        if (!IsRoomPanelOpen)
            Find.WindowStack.Add(new Window_RimCoopRoomPanel());
        return true;
    }

    public static void CloseRoomPanel()
    {
        var ws = Find.WindowStack;
        if (ws == null) return;
        var win = ws.WindowOfType<Window_RimCoopRoomPanel>();
        if (win != null)
            ws.TryRemove(win, doCloseSound: false);
    }

    public static void ToggleRoomPanel(bool forceEvenIfInactive = false)
    {
        if (IsRoomPanelOpen)
            CloseRoomPanel();
        else
            OpenRoomPanel(forceEvenIfInactive);
    }

    public static bool ShouldShowOverlay()
    {
        if (!RimCoopMod.Settings.ShowPlayerListPanel || !IsActiveSession || IsRoomPanelOpen)
            return false;
        if (RimCoopChatOverlay.IsTextInputFocused())
            return false;

        var def = ResolveKeyDef();
        if (def != null)
            return def.IsDown;

        return Input.GetKey(DefaultHotkey);
    }

    /// <summary>
    /// Invoked in Root.OnGUI Prefix:
    /// - Shift + Backslash toggles the interactive <see cref="Window_RimCoopRoomPanel"/>.
    /// - Bare Backslash holds open the lightweight scoreboard peek without leaking key events.
    /// </summary>
    public static void ConsumeTabKeyIfActive()
    {
        if (!RimCoopMod.Settings.ShowPlayerListPanel || !IsActiveSession || RimCoopChatOverlay.IsTextInputFocused())
            return;

        Event? ev = Event.current;
        if (ev == null)
            return;

        KeyCode activeKey = GetActiveKeyCode();
        if (activeKey == KeyCode.None || ev.keyCode != activeKey)
            return;

        if (ev.control || ev.alt || ev.command)
            return;

        if (ev.shift)
        {
            if (ev.type == EventType.KeyDown)
            {
                ev.Use();
                ToggleRoomPanel();
            }
            else if (ev.type == EventType.KeyUp)
            {
                ev.Use();
            }
            return;
        }

        if (ev.type is EventType.KeyDown or EventType.KeyUp)
        {
            ev.Use();
        }
    }

    public static void OnGUI()
    {
        Event? ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint)
            return;
        if (!ShouldShowOverlay())
            return;

        var roster = CoopPresenceManager.GetPlayerRosterSnapshot();
        int rowCount = Math.Max(1, roster.Count);
        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        float pendingH = pendingPeers.Count > 0 ? 24f : 0f;

        float width = Mathf.Min(580f, Verse.UI.screenWidth - 40f);
        float headerH = 54f;
        float colHeaderH = 24f;
        float rowH = 32f;
        float footerH = 22f;
        float maxListH = Mathf.Max(rowH * 2f, Verse.UI.screenHeight - 240f);
        float listH = Mathf.Min(rowCount * rowH + 8f, maxListH);
        float totalH = headerH + pendingH + colHeaderH + listH + footerH + 12f;

        float x = (Verse.UI.screenWidth - width) * 0.5f;
        float y = Mathf.Max(48f, Mathf.Min(88f, (Verse.UI.screenHeight - totalH) * 0.25f));
        var panelRect = new Rect(x, y, width, totalH);

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.WordWrap = false;

            Widgets.DrawBoxSolidWithOutline(
                panelRect,
                new Color(0.09f, 0.10f, 0.12f, 0.78f),
                Dialog_Multiplayer.CardOutline,
                1);

            var inner = panelRect.ContractedBy(12f);
            float curY = inner.y;

            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(inner.x, curY, inner.width, 28f), "RimCoop_TabTitle".Translate());
            curY += 28f;

            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.76f, 0.78f, 0.80f, 1f);
            GUI.Label(new Rect(inner.x, curY, inner.width, 18f), GetRoomSummaryContent(roster.Count), Text.CurFontStyle);
            curY += 20f;

            if (pendingPeers.Count > 0)
            {
                GUI.color = ColorLibrary.Gold;
                Widgets.Label(new Rect(inner.x, curY, inner.width, 20f), "RimCoop_TabPendingJoin".Translate(pendingPeers.Count));
                GUI.color = Color.white;
                curY += 24f;
            }

            var colRect = new Rect(inner.x, curY, inner.width, colHeaderH);
            Widgets.DrawBoxSolid(colRect, new Color(0.15f, 0.16f, 0.18f, 0.82f));
            GUI.color = new Color(0.76f, 0.78f, 0.80f, 1f);
            Widgets.Label(new Rect(colRect.x + 10f, colRect.y, 48f, colRect.height), "RimCoop_TabColColor".Translate());
            Widgets.Label(new Rect(colRect.x + 62f, colRect.y, colRect.width - 178f, colRect.height), "RimCoop_TabColPlayer".Translate());
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(colRect.xMax - 112f, colRect.y, 102f, colRect.height), "RimCoop_TabColPing".Translate());
            curY += colHeaderH + 4f;

            int localPeerId = RimCoopSession.IsHost ? 0 : RimCoopSession.LocalPeerId;
            int maxVisibleRows = Math.Max(1, (int)((listH - 8f) / rowH));
            int drawCount = Math.Min(roster.Count, maxVisibleRows);

            if (drawCount == 0)
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.gray;
                Widgets.Label(new Rect(inner.x, curY, inner.width, rowH), "RimCoop_NoPeers".Translate());
            }
            else
            {
                for (int i = 0; i < drawCount; i++)
                {
                    var entry = roster[i];
                    var rowRect = new Rect(inner.x, curY + i * rowH, inner.width, rowH - 2f);
                    if (i % 2 == 1)
                        Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));

                    DrawReadOnlyPlayerRow(rowRect, entry, entry.PeerId == localPeerId);
                }
            }

            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = new Color(0.68f, 0.75f, 0.84f, 0.92f);
            string keyLabel = FormatKeyLabel(GetActiveKeyCode());
            Widgets.Label(new Rect(inner.x, panelRect.yMax - footerH - 4f, inner.width, footerH), "RimCoop_TabHoldAndPinHint".Translate(keyLabel));
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawReadOnlyPlayerRow(Rect rowRect, in RosterPlayerEntry entry, bool isSelf)
    {
        Color peerColor = CoopPresenceManager.GetPeerColor(entry.PeerId);
        var swatchRect = new Rect(rowRect.x + 12f, rowRect.y + (rowRect.height - 14f) * 0.5f, 22f, 14f);
        Widgets.DrawBoxSolidWithOutline(swatchRect, peerColor, new Color(0.05f, 0.06f, 0.08f, 0.95f), 1);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = isSelf ? Color.white : new Color(0.92f, 0.94f, 0.98f, 1f);
        string displayName = BuildPlayerDisplayName(entry, isSelf, includePresenceBadge: true);
        Widgets.Label(new Rect(rowRect.x + 62f, rowRect.y, rowRect.width - 178f, rowRect.height), displayName);

        DrawPingCell(new Rect(rowRect.xMax - 112f, rowRect.y, 102f, rowRect.height), entry);
    }

    internal static void DrawPingCell(Rect pingRect, in RosterPlayerEntry entry)
    {
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleRight;
        if (entry.IsHost)
        {
            GUI.color = new Color(0.52f, 0.90f, 0.58f, 1f);
            GUI.Label(pingRect, _cachedPingHostContent ??= new GUIContent("RimCoop_TabPingHost".Translate()), Text.CurFontStyle);
        }
        else if (entry.RttMs <= 0)
        {
            GUI.color = Color.gray;
            GUI.Label(pingRect, _cachedPingMeasuringContent ??= new GUIContent("RimCoop_TabPingMeasuring".Translate()), Text.CurFontStyle);
        }
        else
        {
            GUI.color = GetLatencyColor(entry.RttMs);
            GUI.Label(pingRect, GetCachedPingContent(entry.RttMs), Text.CurFontStyle);
        }
        GUI.color = Color.white;
    }

    internal static GUIContent GetCachedPingContent(long rttMs)
    {
        if (!_pingContentCache.TryGetValue(rttMs, out var content))
        {
            if (_pingContentCache.Count >= 512)
                _pingContentCache.Clear();
            content = new GUIContent("RimCoop_TabPingMs".Translate(rttMs));
            _pingContentCache[rttMs] = content;
        }
        return content;
    }

    internal static GUIContent GetRoomSummaryContent(int playerCount)
    {
        string text = BuildRoomSummary(playerCount);
        if (!ReferenceEquals(_cachedSummaryContent.text, text))
            _cachedSummaryContent.text = text;
        return _cachedSummaryContent;
    }

    internal static string BuildRoomSummary(int playerCount)
    {
        long nowMs = Environment.TickCount64;
        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { } server)
        {
            var s = server.Stats;
            int port = server.Port;
            int sendTenths = (int)MathF.Round((float)(s.SendKBps * 10.0));
            int recvTenths = (int)MathF.Round((float)(s.RecvKBps * 10.0));
            bool metaChanged = _cachedSummaryMode != 1 || _cachedSummaryPort != port || _cachedSummaryPlayerCount != playerCount;
            bool statsChanged = _lastSummaryRefreshMs == 0 ||
                (nowMs - _lastSummaryRefreshMs >= SummaryCacheIntervalMs &&
                 (sendTenths != _cachedSummarySendTenths || recvTenths != _cachedSummaryRecvTenths));
            if (metaChanged || statsChanged)
            {
                _lastSummaryRefreshMs = nowMs;
                _cachedSummaryMode = 1;
                _cachedSummaryPort = port;
                _cachedSummaryPlayerCount = playerCount;
                _cachedSummarySendTenths = sendTenths;
                _cachedSummaryRecvTenths = recvTenths;
                _cachedSummaryText = "RimCoop_TabSummaryHost".Translate(
                    port,
                    playerCount,
                    s.SendKBps.ToString("F1", CultureInfo.InvariantCulture),
                    s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture));
            }
            return _cachedSummaryText;
        }

        if (RimCoopSession.IsMirrorClient)
        {
            string endpoint = RimCoopSession.ClientTargetEndpoint ?? string.Empty;
            long rttMs = RimCoopSession.ClientRttMs;
            bool metaChanged = _cachedSummaryMode != 2 ||
                _cachedSummaryPlayerCount != playerCount ||
                !string.Equals(_cachedSummaryEndpoint, endpoint, StringComparison.Ordinal);
            bool statsChanged = _lastSummaryRefreshMs == 0 ||
                (nowMs - _lastSummaryRefreshMs >= SummaryCacheIntervalMs && rttMs != _cachedSummaryRttMs);
            if (metaChanged || statsChanged)
            {
                _lastSummaryRefreshMs = nowMs;
                _cachedSummaryMode = 2;
                _cachedSummaryEndpoint = endpoint;
                _cachedSummaryPlayerCount = playerCount;
                _cachedSummaryRttMs = rttMs;
                _cachedSummaryText = "RimCoop_TabSummaryClient".Translate(
                    endpoint,
                    playerCount,
                    rttMs.ToString(CultureInfo.InvariantCulture));
            }
            return _cachedSummaryText;
        }

        if (_cachedSummaryMode != 0)
        {
            _cachedSummaryMode = 0;
            _cachedSummaryText = "RimCoop_TabNoSession".Translate();
        }
        return _cachedSummaryText;
    }

    internal static string BuildPlayerDisplayName(in RosterPlayerEntry entry, bool isSelf, bool includePresenceBadge = false)
    {
        var tags = new List<string>(5);
        if (entry.IsHost) tags.Add("RimCoop_TagHost".Translate());
        if (isSelf) tags.Add("RimCoop_TagYou".Translate());
        if (entry.IsSpectator) tags.Add("RimCoop_PeerSpectator".Translate());
        if (!entry.IsHost && !entry.IsReady) tags.Add("RimCoop_TagSyncing".Translate());

        string baseName = RimCoopChatOverlay.ResolvePlayerDisplayName(entry.IsHost ? 0 : entry.PeerId, entry.Name);

        string result = tags.Count > 0 ? $"{baseName}  [{string.Join(" · ", tags)}]" : baseName;

        if (includePresenceBadge && !isSelf && Current.ProgramState == ProgramState.Playing &&
            CoopPresenceManager.Presences.TryGetValue(entry.PeerId, out var pres) &&
            Environment.TickCount64 - pres.LastSeenMs <= CoopPresenceManager.PresenceTtlMs)
        {
            Map? m = EntityLookup.FindMap(pres.MapId);
            if (m != null)
            {
                bool sameMap = Find.CurrentMap != null && m.uniqueID == Find.CurrentMap.uniqueID;
                string mapName = m.Parent?.LabelCap ?? $"#{pres.MapId}";
                Thing? sel = pres.SelectedThingId > 0 ? EntityLookup.FindThingOnMap(m, pres.SelectedThingId) : null;
                string badge = FormatPresenceBadge(sameMap, mapName, sel?.LabelShortCap);
                if (badge.Length > 0)
                    result += $"  <color=#B8BEC6>({badge})</color>";
            }
        }

        return result;
    }

    internal static string? SelectPresenceBadgeKey(bool sameMap, bool hasSelection)
    {
        if (sameMap)
            return hasSelection ? "RimCoop_PresenceSelectedBadge" : null;
        return hasSelection ? "RimCoop_PresenceMapAndSelectedBadge" : "RimCoop_PresenceMapBadge";
    }

    internal static string FormatPresenceBadge(bool sameMap, string mapName, string? selectedLabel)
    {
        bool hasSelection = !string.IsNullOrWhiteSpace(selectedLabel);
        string? key = SelectPresenceBadgeKey(sameMap, hasSelection);
        if (key == null)
            return string.Empty;
        if (LanguageDatabase.activeLanguage == null)
        {
            return sameMap
                ? selectedLabel!
                : (hasSelection ? $"{mapName} · {selectedLabel}" : mapName);
        }

        return key switch
        {
            "RimCoop_PresenceSelectedBadge" => "RimCoop_PresenceSelectedBadge".Translate(selectedLabel!),
            "RimCoop_PresenceMapAndSelectedBadge" => "RimCoop_PresenceMapAndSelectedBadge".Translate(mapName, selectedLabel!),
            _ => "RimCoop_PresenceMapBadge".Translate(mapName)
        };
    }

    internal static bool CanJumpToPeer(int peerId, int localPeerId)
    {
        if (peerId == localPeerId || Current.ProgramState != ProgramState.Playing)
            return false;
        if (!CoopPresenceManager.Presences.TryGetValue(peerId, out var pres))
            return false;
        if (Environment.TickCount64 - pres.LastSeenMs > CoopPresenceManager.PresenceTtlMs)
            return false;
        return EntityLookup.FindMap(pres.MapId) != null;
    }

    internal static bool TryJumpToPeerPresence(int peerId)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return false;
        if (!CoopPresenceManager.Presences.TryGetValue(peerId, out var pres))
            return false;

        Map? map = EntityLookup.FindMap(pres.MapId);
        if (map == null)
            return false;

        SoundDefOf.Click?.PlayOneShotOnCamera();
        if (pres.SelectedThingId > 0)
        {
            Thing? sel = EntityLookup.FindThingOnMap(map, pres.SelectedThingId);
            if (sel != null && sel.Spawned)
            {
                CameraJumper.TryJumpAndSelect(new GlobalTargetInfo(sel));
                return true;
            }
        }

        var cell = new IntVec3(
            Mathf.Clamp(Mathf.RoundToInt(pres.CameraX), 0, map.Size.x - 1),
            0,
            Mathf.Clamp(Mathf.RoundToInt(pres.CameraZ), 0, map.Size.z - 1));
        CameraJumper.TryJump(new GlobalTargetInfo(cell, map));
        return true;
    }

    internal static Color GetLatencyColor(long rttMs)
    {
        if (rttMs < 80) return new Color(0.42f, 0.90f, 0.52f, 1f);
        if (rttMs <= 180) return new Color(0.98f, 0.82f, 0.30f, 1f);
        return new Color(0.96f, 0.42f, 0.40f, 1f);
    }

    internal static string FormatKeyLabel(KeyCode key) => key switch
    {
        KeyCode.Backslash => "\\",
        _ => key.ToStringReadable()
    };
}

/// <summary>
/// Interactive, non-pausing in-game Co-op Room &amp; Quick Settings panel.
/// Connects camera jump to teammates, live visual toggles, host peer approval, spectator toggle,
/// and one-click world snapshot resync without opening the Esc modal menu.
/// </summary>
public sealed class Window_RimCoopRoomPanel : Window
{
    public const float MiniWidth = 356f;
    public const float ExpandedWidth = 650f;
    public const float MiniRowHeight = 28f;
    public const float ExpandedRowHeight = 32f;
    public const int MiniMaxVisibleRows = 8;

    private Vector2 _rosterScroll;

    public override Vector2 InitialSize => ComputeCurrentTargetSize();

    protected override float Margin => 10f;

    public Window_RimCoopRoomPanel()
    {
        draggable = true;
        doCloseX = true;
        doWindowBackground = false;
        drawShadow = false;
        forcePause = false;
        absorbInputAroundWindow = false;
        preventCameraMotion = false;
        closeOnCancel = true;
        closeOnAccept = false;
        closeOnClickedOutside = false;
    }

    internal static Vector2 ComputePanelSize(bool miniMode, int playerCount, bool isHost, int pendingCount)
    {
        int rows = Math.Max(1, playerCount);
        if (miniMode)
        {
            int visibleRows = Math.Min(rows, MiniMaxVisibleRows);
            // Margin (20) + header (24) + gap (4) + rows (visibleRows * 28 + 4)
            float miniH = 52f + visibleRows * MiniRowHeight;
            return new Vector2(MiniWidth, miniH);
        }

        int expandedRows = Math.Clamp(rows, 2, 7);
        float pendingH = pendingCount > 0 ? 32f : 0f;
        float bottomH = isHost ? 114f : 84f;
        // Margin (20) + title (30) + summary (22) + pendingH + tableHeader (26) + list + gap (6) + bottomH
        float listH = expandedRows * ExpandedRowHeight + 8f;
        float expandedH = Mathf.Clamp(104f + pendingH + listH + bottomH, 286f, 468f);
        return new Vector2(ExpandedWidth, expandedH);
    }

    private static Vector2 ComputeCurrentTargetSize()
    {
        int rosterCount = CoopPresenceManager.GetPlayerRosterSnapshot().Count;
        int pendingCount = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot().Count
            : 0;
        return ComputePanelSize(RimCoopMod.Settings.RoomPanelMiniMode, rosterCount, RimCoopSession.IsHost, pendingCount);
    }

    protected override void SetInitialSizeAndPosition()
    {
        Vector2 size = ComputeCurrentTargetSize();
        if (RimCoopMod.Settings.RoomPanelMiniMode)
        {
            float x = Mathf.Max(12f, Verse.UI.screenWidth - size.x - 14f);
            float y = 40f;
            windowRect = new Rect(x, y, size.x, size.y);
        }
        else
        {
            base.SetInitialSizeAndPosition();
            windowRect.width = size.x;
            windowRect.height = size.y;
        }
    }

    public override void WindowOnGUI()
    {
        Vector2 target = ComputeCurrentTargetSize();
        if (!Mathf.Approximately(windowRect.width, target.x) || !Mathf.Approximately(windowRect.height, target.y))
        {
            // Keep right edge anchored if the panel sits on the right half of the screen
            bool rightAnchored = windowRect.center.x > Verse.UI.screenWidth * 0.55f;
            float newX = rightAnchored ? (windowRect.xMax - target.x) : windowRect.x;
            windowRect.x = Mathf.Clamp(newX, 4f, Mathf.Max(4f, Verse.UI.screenWidth - target.x - 4f));
            windowRect.y = Mathf.Clamp(windowRect.y, 4f, Mathf.Max(4f, Verse.UI.screenHeight - target.y - 4f));
            windowRect.width = target.x;
            windowRect.height = target.y;
        }
        base.WindowOnGUI();
    }

    public override void DoWindowContents(Rect inRect)
    {
        var fullRect = inRect.ExpandedBy(Margin);
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.WordWrap = false;
            if (RimCoopMod.Settings.RoomPanelMiniMode)
            {
                DrawMiniWindowContents(inRect, fullRect);
            }
            else
            {
                DrawExpandedWindowContents(inRect, fullRect);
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

    private void DrawMiniWindowContents(Rect inRect, Rect fullRect)
    {
        // Lighter translucent smoked-glass backdrop suitable for pinning on screen during live play
        Widgets.DrawBoxSolidWithOutline(
            fullRect,
            new Color(0.09f, 0.10f, 0.12f, 0.64f),
            Dialog_Multiplayer.CardOutline,
            1);

        var roster = CoopPresenceManager.GetPlayerRosterSnapshot();

        // Compact 22px header: "联机名单 (N)" on left, "[展开]" button next to Close 'X'
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = Color.white;
        Widgets.Label(new Rect(inRect.x + 2f, inRect.y, inRect.width - 84f, 22f), "RimCoop_RoomMiniTitle".Translate(roster.Count));

        Text.Font = GameFont.Tiny;
        var expandRect = new Rect(inRect.xMax - 76f, inRect.y + 1f, 52f, 20f);
        if (Widgets.ButtonText(expandRect, "RimCoop_RoomBtnExpand".Translate()))
        {
            RimCoopMod.Settings.RoomPanelMiniMode = false;
            RimCoopMod.Settings.Write();
            return;
        }

        float listY = inRect.y + 26f;
        var listOutRect = new Rect(inRect.x, listY, inRect.width, Mathf.Max(MiniRowHeight, inRect.yMax - listY));

        if (!RimCoopTabOverlay.IsActiveSession || roster.Count == 0)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listOutRect, RimCoopTabOverlay.IsActiveSession ? "RimCoop_NoPeers".Translate() : "RimCoop_TabNoSession".Translate());
            GUI.color = Color.white;
            return;
        }

        int localPeerId = RimCoopSession.IsHost ? 0 : RimCoopSession.LocalPeerId;
        bool needsScroll = roster.Count > MiniMaxVisibleRows;
        if (!needsScroll)
        {
            for (int i = 0; i < roster.Count; i++)
            {
                var rowRect = new Rect(listOutRect.x, listOutRect.y + i * MiniRowHeight, listOutRect.width, MiniRowHeight - 2f);
                if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));
                DrawMiniPlayerRow(rowRect, roster[i], localPeerId);
            }
        }
        else
        {
            var viewRect = new Rect(0f, 0f, listOutRect.width - 16f, roster.Count * MiniRowHeight);
            Widgets.BeginScrollView(listOutRect, ref _rosterScroll, viewRect);
            for (int i = 0; i < roster.Count; i++)
            {
                var rowRect = new Rect(0f, i * MiniRowHeight, viewRect.width, MiniRowHeight - 2f);
                if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));
                DrawMiniPlayerRow(rowRect, roster[i], localPeerId);
            }
            Widgets.EndScrollView();
        }
    }

    private static void DrawMiniPlayerRow(Rect rowRect, in RosterPlayerEntry entry, int localPeerId)
    {
        bool isSelf = entry.PeerId == localPeerId;
        Color peerColor = CoopPresenceManager.GetPeerColor(entry.PeerId);

        var swatchRect = new Rect(rowRect.x + 4f, rowRect.y + (rowRect.height - 12f) * 0.5f, 14f, 12f);
        Widgets.DrawBoxSolidWithOutline(swatchRect, peerColor, new Color(0.05f, 0.06f, 0.08f, 0.95f), 1);

        float jumpSlotW = 48f;
        float pingSlotW = 62f;
        float nameW = Mathf.Max(80f, rowRect.width - 24f - pingSlotW - jumpSlotW - 6f);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = isSelf ? Color.white : new Color(0.92f, 0.94f, 0.98f, 1f);
        string displayName = RimCoopTabOverlay.BuildPlayerDisplayName(entry, isSelf, includePresenceBadge: false);
        Widgets.Label(new Rect(rowRect.x + 24f, rowRect.y, nameW, rowRect.height), displayName);

        // Compact latency cell
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleRight;
        var pingRect = new Rect(rowRect.xMax - jumpSlotW - pingSlotW - 4f, rowRect.y, pingSlotW, rowRect.height);
        if (entry.IsHost)
        {
            GUI.color = new Color(0.52f, 0.90f, 0.58f, 1f);
            Widgets.Label(pingRect, "RimCoop_RoomMiniPingLocal".Translate());
        }
        else if (entry.RttMs <= 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(pingRect, "RimCoop_TabPingMeasuring".Translate());
        }
        else
        {
            GUI.color = RimCoopTabOverlay.GetLatencyColor(entry.RttMs);
            GUI.Label(pingRect, RimCoopTabOverlay.GetCachedPingContent(entry.RttMs), Text.CurFontStyle);
        }
        GUI.color = Color.white;

        // [定位] button for remote teammates
        if (!isSelf)
        {
            bool canJump = RimCoopTabOverlay.CanJumpToPeer(entry.PeerId, localPeerId);
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = canJump ? Color.white : new Color(0.6f, 0.6f, 0.6f, 0.55f);
            var jumpRect = new Rect(rowRect.xMax - jumpSlotW, rowRect.y + 3f, jumpSlotW - 2f, rowRect.height - 6f);
            if (Widgets.ButtonText(jumpRect, "RimCoop_TabBtnJump".Translate()) && canJump)
            {
                RimCoopTabOverlay.TryJumpToPeerPresence(entry.PeerId);
            }
            GUI.color = Color.white;
        }
    }

    private void DrawExpandedWindowContents(Rect inRect, Rect fullRect)
    {
        // Translucent neutral slate backdrop matching RimWorld native chrome
        Widgets.DrawBoxSolidWithOutline(
            fullRect,
            new Color(0.10f, 0.11f, 0.13f, 0.86f),
            Dialog_Multiplayer.CardOutline,
            1);

        float curY = inRect.y;

        // 1. Title + Header Quick Buttons ([迷你] | Room Settings | optional active AI Companion)
        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = Color.white;
        Widgets.Label(new Rect(inRect.x, curY, 240f, 28f), "RimCoop_TabTitle".Translate());

        Text.Font = GameFont.Tiny;
        float btnRight = inRect.xMax - 24f;
        var miniBtnRect = new Rect(btnRight - 58f, curY + 2f, 58f, 24f);
        if (Widgets.ButtonText(miniBtnRect, "RimCoop_RoomBtnMini".Translate()))
        {
            RimCoopMod.Settings.RoomPanelMiniMode = true;
            RimCoopMod.Settings.Write();
            return;
        }
        btnRight -= 64f;

        if (RimCoopMod.Settings.ShowCompanionConsoleButton &&
            (RimCoopMod.Settings.EnableAgentApi || Agent.RimCoopAgentServer.IsRunning))
        {
            var aiRect = new Rect(btnRight - 96f, curY + 2f, 96f, 24f);
            if (Widgets.ButtonText(aiRect, "RimCoop_RoomBtnCompanion".Translate()))
                Window_RimCoopCompanion.Open();
            btnRight -= 102f;
        }
        var roomCfgRect = new Rect(btnRight - 96f, curY + 2f, 96f, 24f);
        if (Widgets.ButtonText(roomCfgRect, "RimCoop_TabRoomSettings".Translate()))
            Dialog_Multiplayer.Open();

        curY += 30f;

        // Summary line
        var roster = CoopPresenceManager.GetPlayerRosterSnapshot();
        GUI.color = new Color(0.76f, 0.78f, 0.80f, 1f);
        GUI.Label(new Rect(inRect.x, curY, inRect.width, 18f), RimCoopTabOverlay.GetRoomSummaryContent(roster.Count), Text.CurFontStyle);
        GUI.color = Color.white;
        curY += 22f;

        // 2. Host Pending Approval Banner
        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        if (pendingPeers.Count > 0)
        {
            var pendBox = new Rect(inRect.x, curY, inRect.width, 28f);
            Widgets.DrawBoxSolidWithOutline(pendBox, new Color(0.22f, 0.17f, 0.05f, 0.72f), ColorLibrary.Gold, 1);
            GUI.color = ColorLibrary.Gold;
            Widgets.Label(new Rect(pendBox.x + 8f, pendBox.y, pendBox.width - 124f, 28f), "RimCoop_TabPendingJoin".Translate(pendingPeers.Count));
            GUI.color = Color.white;
            if (Current.ProgramState == ProgramState.Playing &&
                Widgets.ButtonText(new Rect(pendBox.xMax - 112f, pendBox.y + 3f, 106f, 22f), "RimCoop_AllowJoin".Translate(pendingPeers.Count)))
            {
                MirrorWorldBootstrap.ApproveAllPendingPeers();
            }
            curY += 32f;
        }

        // 3. Player Table Header
        var colRect = new Rect(inRect.x, curY, inRect.width, 24f);
        Widgets.DrawBoxSolid(colRect, new Color(0.15f, 0.16f, 0.18f, 0.85f));
        GUI.color = new Color(0.76f, 0.78f, 0.80f, 1f);
        Widgets.Label(new Rect(colRect.x + 8f, colRect.y, 44f, 24f), "RimCoop_TabColColor".Translate());
        Widgets.Label(new Rect(colRect.x + 54f, colRect.y, colRect.width - 310f, 24f), "RimCoop_TabColPlayer".Translate());
        Text.Anchor = TextAnchor.MiddleRight;
        Widgets.Label(new Rect(colRect.xMax - 252f, colRect.y, 82f, 24f), "RimCoop_TabColPing".Translate());
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(new Rect(colRect.xMax - 164f, colRect.y, 158f, 24f), "RimCoop_TabColActions".Translate());
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = Color.white;
        curY += 26f;

        // 4. Scrollable Interactive Player Rows
        float bottomSectionH = RimCoopSession.IsHost ? 114f : 84f;
        float listH = Mathf.Max(68f, inRect.yMax - curY - bottomSectionH);
        var listOutRect = new Rect(inRect.x, curY, inRect.width, listH);
        Widgets.DrawBoxSolid(listOutRect, new Color(0.03f, 0.04f, 0.06f, 0.45f));

        if (!RimCoopTabOverlay.IsActiveSession || roster.Count == 0)
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listOutRect, RimCoopTabOverlay.IsActiveSession ? "RimCoop_NoPeers".Translate() : "RimCoop_TabNoSession".Translate());
            GUI.color = Color.white;
        }
        else
        {
            var viewRect = new Rect(0f, 0f, listOutRect.width - 18f, roster.Count * ExpandedRowHeight + 4f);
            Widgets.BeginScrollView(listOutRect, ref _rosterScroll, viewRect);
            int localPeerId = RimCoopSession.IsHost ? 0 : RimCoopSession.LocalPeerId;
            for (int i = 0; i < roster.Count; i++)
            {
                var entry = roster[i];
                var rowRect = new Rect(0f, i * ExpandedRowHeight, viewRect.width, ExpandedRowHeight - 2f);
                if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));
                DrawInteractivePlayerRow(rowRect, entry, localPeerId);
            }
            Widgets.EndScrollView();
        }

        curY = listOutRect.yMax + 6f;

        // 5. Host Action Bar (Resync All + Auto-Approve Join)
        var s = RimCoopMod.Settings;
        if (RimCoopSession.IsHost)
        {
            var hostRow = new Rect(inRect.x, curY, inRect.width, 24f);
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            if (Current.ProgramState == ProgramState.Playing &&
                Widgets.ButtonText(new Rect(hostRow.x, hostRow.y, 148f, 23f), "RimCoop_RoomBtnResyncAll".Translate()))
            {
                MirrorWorldBootstrap.SuppressNextHostSyncStartedToast(1500);
                MirrorWorldBootstrap.ResyncAllReadyPeers();
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_RoomResyncTriggeredMsg".Translate(), MessageTypeDefOf.TaskCompletion, historical: false));
            }

            bool prevAuto = s.AutoApproveJoin;
            Widgets.CheckboxLabeled(new Rect(hostRow.x + 160f, hostRow.y, 230f, 23f), "RimCoop_AutoApproveJoin".Translate(), ref s.AutoApproveJoin);
            if (prevAuto != s.AutoApproveJoin)
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = s.AutoApproveJoin;
                if (s.AutoApproveJoin)
                    MirrorWorldBootstrap.ApproveAllPendingPeers();
                s.Write();
            }

            var autoPauseRect = new Rect(hostRow.x + 402f, hostRow.y, Mathf.Max(140f, hostRow.width - 402f), 23f);
            bool prevAutoPause = s.AutoPauseHostDuringSync;
            Widgets.CheckboxLabeled(autoPauseRect, "RimCoop_AutoPauseDuringSync".Translate(), ref s.AutoPauseHostDuringSync);
            TooltipHandler.TipRegion(autoPauseRect, "RimCoop_AutoPauseDuringSyncTip".Translate());
            if (prevAutoPause != s.AutoPauseHostDuringSync)
            {
                s.Write();
            }
            curY += 28f;
        }

        // 6. Quick In-Game Visual & HUD Toggles (2 rows x 3 columns, persisted directly to RimCoopSettings)
        var toggleBox = new Rect(inRect.x, curY, inRect.width, 74f);
        Widgets.DrawBoxSolidWithOutline(toggleBox, new Color(0.08f, 0.10f, 0.14f, 0.58f), new Color(0.32f, 0.44f, 0.60f, 0.48f), 1);
        var tInner = toggleBox.ContractedBy(6f);

        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        float colW = (tInner.width - 16f) / 3f;
        bool dirty = false;

        dirty |= QuickToggle(new Rect(tInner.x, tInner.y, colW, 22f), "RimCoop_TabShowCursors".Translate(), ref s.ShowRemoteCursors);
        dirty |= QuickToggle(new Rect(tInner.x + colW + 8f, tInner.y, colW, 22f), "RimCoop_QuickToggleSelections".Translate(), ref s.ShowRemoteSelections);
        dirty |= QuickToggle(new Rect(tInner.x + (colW + 8f) * 2f, tInner.y, colW, 22f), "RimCoop_QuickTogglePing".Translate(), ref s.EnableMapPing);

        dirty |= QuickToggle(new Rect(tInner.x, tInner.y + 26f, colW, 22f), "RimCoop_QuickToggleChatAuto".Translate(), ref s.AutoPopChatOnMessage);
        dirty |= QuickToggle(new Rect(tInner.x + colW + 8f, tInner.y + 26f, colW, 22f), "RimCoop_QuickToggleVirtualCursor".Translate(), ref s.ShowVirtualCursor);
        dirty |= QuickToggle(new Rect(tInner.x + (colW + 8f) * 2f, tInner.y + 26f, colW, 22f), "RimCoop_QuickToggleStatusHud".Translate(), ref s.ShowStatusHud);

        if (dirty)
        {
            RimCoopMod.ApplyUiSettings(s);
            s.Write();
        }
    }

    private static bool QuickToggle(Rect rect, string label, ref bool value)
    {
        bool before = value;
        Widgets.CheckboxLabeled(rect, label, ref value);
        return before != value;
    }

    private static void DrawInteractivePlayerRow(Rect rowRect, in RosterPlayerEntry entry, int localPeerId)
    {
        bool isSelf = entry.PeerId == localPeerId;
        Color peerColor = CoopPresenceManager.GetPeerColor(entry.PeerId);

        var swatchRect = new Rect(rowRect.x + 8f, rowRect.y + (rowRect.height - 14f) * 0.5f, 22f, 14f);
        Widgets.DrawBoxSolidWithOutline(swatchRect, peerColor, new Color(0.05f, 0.06f, 0.08f, 0.95f), 1);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = isSelf ? Color.white : new Color(0.92f, 0.94f, 0.98f, 1f);
        string displayName = RimCoopTabOverlay.BuildPlayerDisplayName(entry, isSelf, includePresenceBadge: true);
        Widgets.Label(new Rect(rowRect.x + 50f, rowRect.y, rowRect.width - 294f, rowRect.height), displayName);

        RimCoopTabOverlay.DrawPingCell(new Rect(rowRect.xMax - 240f, rowRect.y, 78f, rowRect.height), entry);

        // Action buttons: [定位] | (Host-only: [控制/观战] | [踢出])
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleCenter;
        float actX = rowRect.xMax - 154f;

        bool canJump = RimCoopTabOverlay.CanJumpToPeer(entry.PeerId, localPeerId);
        if (!isSelf)
        {
            GUI.color = canJump ? Color.white : new Color(0.6f, 0.6f, 0.6f, 0.55f);
            if (Widgets.ButtonText(new Rect(actX, rowRect.y + 4f, 46f, rowRect.height - 8f), "RimCoop_TabBtnJump".Translate()) && canJump)
            {
                RimCoopTabOverlay.TryJumpToPeerPresence(entry.PeerId);
            }
            GUI.color = Color.white;
        }

        if (RimCoopSession.IsHost && !entry.IsHost && entry.PeerId > 0)
        {
            bool isSpec = PeerPermissionManager.Shared.IsSpectator(entry.PeerId);
            GUI.color = isSpec ? ColorLibrary.Gold : Color.white;
            if (Widgets.ButtonText(new Rect(actX + 50f, rowRect.y + 4f, 52f, rowRect.height - 8f), (isSpec ? "RimCoop_PeerSpectator" : "RimCoop_PeerControl").Translate()))
            {
                PeerPermissionManager.Shared.SetSpectatorMode(entry.PeerId, !isSpec);
                CoopPresenceManager.NotifyRosterChanged();
            }
            GUI.color = Color.white;

            if (Widgets.ButtonText(new Rect(actX + 106f, rowRect.y + 4f, 44f, rowRect.height - 8f), "RimCoop_BtnKick".Translate()))
            {
                RimCoopSession.KickPeer(entry.PeerId);
            }
        }
    }
}
