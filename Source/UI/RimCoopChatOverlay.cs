using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.UI;

/// <summary>
/// MMO-style semi-transparent RimCoop multiplayer chat overlay and hotkey controller.
/// - Default hotkey: Equals ('='), rebindable via Options -> Keyboard -> RimCoop.
/// - Individually configurable via <see cref="RimCoopSettings.EnableChatOverlay"/>
///   and <see cref="RimCoopSettings.AutoPopChatOnMessage"/>.
/// - Guarantees Enter/KeypadEnter submits cleanly without being swallowed by lower HUD windows,
///   while preserving active CJK IME composition strings.
/// </summary>
public static class RimCoopChatOverlay
{
    public const KeyCode DefaultHotkey = KeyCode.Equals;
    public const long PassiveMessageTtlMs = 14_000;
    public const long PassiveFadeMs = 2_000;
    public const int MaxPassiveLines = 8;

    private static KeyBindingDef? _cachedKeyDef;
    private static bool _keyDefResolved;
    private static bool _subscribed;
    private static long _lastAutoPopMs = -100_000;
    private static Rect _lastPassiveReplyStripRect;
    private static bool _hasPassiveReplyStrip;

    public static bool IsActiveSession => RimCoopSession.IsHost || RimCoopSession.IsMirrorClient;

    public static bool IsEnabled => RimCoopMod.Settings.EnableChatOverlay && IsActiveSession;

    public static bool IsChatWindowOpen => Find.WindowStack?.IsOpen<Window_RimCoopChat>() == true;

    public static void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        CoopPresenceManager.ChatReceived += OnChatMessageReceived;
    }

    private static void OnChatMessageReceived(ChatMessageEntry entry)
    {
        _lastAutoPopMs = Environment.TickCount64;
        if (!RimCoopMod.Settings.EnableChatOverlay || !RimCoopMod.Settings.AutoPopChatOnMessage)
            return;
        if (!PlayDataLoader.Loaded || !UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing)
            return;
        if (IsChatWindowOpen)
            return;

        int localId = RimCoopSession.IsHost ? 0 : RimCoopSession.LocalPeerId;
        if (entry.SenderPeerId != localId)
        {
            try { SoundDefOf.Tick_Tiny?.PlayOneShotOnCamera(); } catch { }
        }
    }

    private static KeyBindingDef? ResolveKeyDef()
    {
        if (!_keyDefResolved && PlayDataLoader.Loaded)
        {
            _keyDefResolved = true;
            _cachedKeyDef = DefDatabase<KeyBindingDef>.GetNamedSilentFail("RimCoop_ToggleChat");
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

    public static string FormatKeyLabel(KeyCode key) => key switch
    {
        KeyCode.Equals => "=",
        KeyCode.Minus => "-",
        KeyCode.Backslash => "\\",
        _ => key.ToStringReadable()
    };

    public static bool OpenChatWindow()
    {
        EnsureSubscribed();
        if (!IsEnabled || Find.WindowStack == null)
            return false;
        if (IsChatWindowOpen)
            return true;
        Find.WindowStack.Add(new Window_RimCoopChat());
        return true;
    }

    public static void CloseChatWindow()
    {
        var ws = Find.WindowStack;
        if (ws == null) return;
        var win = ws.WindowOfType<Window_RimCoopChat>();
        if (win != null)
            ws.TryRemove(win, doCloseSound: false);
    }

    public static void ToggleChatWindow()
    {
        if (IsChatWindowOpen)
            CloseChatWindow();
        else
            OpenChatWindow();
    }

    /// <summary>
    /// Invoked at the top of Root.OnGUI Prefix:
    /// 1. If <see cref="Window_RimCoopChat"/> is open, intercepts Enter/KeypadEnter BEFORE
    ///    <see cref="WindowStack.Notify_PressedAccept"/> or any third-party HUD OnGUI can consume it.
    /// 2. Handles clicking the passive MMO auto-pop reply bar to enter typing mode.
    /// 3. Handles the chat toggle hotkey ('=').
    /// </summary>
    public static void HandleHotkeyInPrefix()
    {
        EnsureSubscribed();

        if (!IsEnabled)
        {
            _hasPassiveReplyStrip = false;
            if (IsChatWindowOpen)
                CloseChatWindow();
            return;
        }

        Event? ev = Event.current;
        if (ev == null)
            return;

        // 1. Top-priority Enter / Escape guard while Window_RimCoopChat is open and not occluded by a foreground modal
        if (Find.WindowStack?.WindowOfType<Window_RimCoopChat>() is { } openWin)
        {
            _hasPassiveReplyStrip = false;
            var ws = Find.WindowStack;
            if (!CanChatWindowClaimTopLevelKeys(openWin, ws?.Windows))
                return;

            string? ime = TryReadImeComposition();
            if (ShouldSubmitChatOnKeyDown(ev, ime))
            {
                ev.Use();
                openWin.SubmitFromTopLevelEvent();
                return;
            }

            if (string.IsNullOrEmpty(ime) &&
                ev is { type: EventType.KeyDown, keyCode: KeyCode.Escape, shift: false, control: false, alt: false, command: false })
            {
                ev.Use();
                CloseChatWindow();
                return;
            }
            return;
        }

        // 2. Clicking the bottom reply prompt strip of the passive auto-popped MMO glass box opens live typing
        if (_hasPassiveReplyStrip && ev.type == EventType.MouseDown && ev.button == 0 &&
            _lastPassiveReplyStripRect.Contains(ev.mousePosition) &&
            !RimCoopPingOverlay.IsPointerBlockedByWindow(ev.mousePosition))
        {
            _hasPassiveReplyStrip = false;
            ev.Use();
            OpenChatWindow();
            return;
        }

        // 3. Toggle hotkey ('=') when no text input has focus
        if (ev.type != EventType.KeyDown || ev.control || ev.alt || ev.command || ev.shift)
            return;

        KeyCode activeKey = GetActiveKeyCode();
        if (activeKey == KeyCode.None || ev.keyCode != activeKey)
            return;

        if (IsTextInputFocused())
            return;

        ev.Use();
        ToggleChatWindow();
    }

    /// <summary>
    /// MMO-style semi-transparent auto-pop chat panel rendered when closed and recent messages exist.
    /// Shares the exact same translucent glass look and bottom-left anchor as <see cref="Window_RimCoopChat"/>
    /// without stealing WASD/Space keyboard focus.
    /// </summary>
    public static void OnGUI()
    {
        Event? ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint)
            return;

        if (!IsEnabled || !RimCoopMod.Settings.AutoPopChatOnMessage || IsChatWindowOpen ||
            Find.WindowStack?.WindowsForcePause == true)
        {
            _hasPassiveReplyStrip = false;
            return;
        }

        var history = CoopPresenceManager.RecentChat;
        if (history.Count == 0)
        {
            _hasPassiveReplyStrip = false;
            return;
        }

        long nowMs = Environment.TickCount64;
        long newestMsgMs = Math.Max(_lastAutoPopMs, history[^1].ReceivedMs);
        long panelAgeMs = nowMs - newestMsgMs;
        if (panelAgeMs < 0) panelAgeMs = 0;
        if (panelAgeMs > PassiveMessageTtlMs)
        {
            _hasPassiveReplyStrip = false;
            return;
        }

        float panelAlpha = panelAgeMs > PassiveMessageTtlMs - PassiveFadeMs
            ? Mathf.Clamp01((PassiveMessageTtlMs - panelAgeMs) / (float)PassiveFadeMs)
            : 1f;

        int startIdx = Math.Max(0, history.Count - MaxPassiveLines);
        int count = history.Count - startIdx;

        float width = Mathf.Min(440f, Verse.UI.screenWidth - 32f);
        float innerWidth = width - 20f;
        float bottomMargin = ComputeBottomMargin();

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.WordWrap = true;

            var lines = new List<(string Text, float Height)>(count);
            float linesTotalH = 0f;
            for (int i = startIdx; i < history.Count; i++)
            {
                string formatted = FormatChatLine(history[i], includeTimestamp: true);
                float h = Mathf.Max(20f, Text.CalcHeight(formatted, innerWidth - 8f));
                lines.Add((formatted, h));
                linesTotalH += h + 3f;
            }

            float headerH = 22f;
            float replyStripH = 24f;
            float bodyH = Mathf.Clamp(linesTotalH + 8f, 54f, 186f);
            float totalH = headerH + bodyH + replyStripH + 18f;

            float x = 16f;
            float y = Mathf.Max(60f, Verse.UI.screenHeight - bottomMargin - totalH);
            var panelRect = new Rect(x, y, width, totalH);

            // MMO high-transparency smoked glass backdrop & soft border
            DrawGlassPanel(panelRect, panelAlpha);

            var inner = panelRect.ContractedBy(8f);

            // Header
            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;
            Text.Anchor = TextAnchor.MiddleLeft;
            DrawShadowedLabel(
                new Rect(inner.x + 2f, inner.y, inner.width, headerH),
                "RimCoop_ChatTitle".Translate(),
                new Color(0.82f, 0.90f, 1.00f, 0.92f * panelAlpha));

            // Message feed area
            var feedRect = new Rect(inner.x, inner.y + headerH + 2f, inner.width, bodyH);
            Widgets.DrawBoxSolid(feedRect, new Color(0.02f, 0.03f, 0.05f, 0.18f * panelAlpha));

            Text.Font = GameFont.Small;
            Text.WordWrap = true;
            Text.Anchor = TextAnchor.UpperLeft;

            // Render bottom-aligned latest lines within feedRect
            float curY = feedRect.yMax - 4f;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var item = lines[i];
                curY -= item.Height;
                if (curY < feedRect.y + 2f)
                    break;
                DrawShadowedLabel(
                    new Rect(feedRect.x + 6f, curY, inner.width - 12f, item.Height + 2f),
                    item.Text,
                    new Color(1f, 1f, 1f, panelAlpha));
                curY -= 3f;
            }

            // Click-to-reply translucent prompt strip at bottom
            var replyRect = new Rect(inner.x, panelRect.yMax - replyStripH - 6f, inner.width, replyStripH);
            Widgets.DrawBoxSolidWithOutline(
                replyRect,
                new Color(0.04f, 0.06f, 0.09f, 0.28f * panelAlpha),
                new Color(0.52f, 0.68f, 0.90f, 0.22f * panelAlpha),
                1);

            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;
            Text.Anchor = TextAnchor.MiddleLeft;
            string keyLabel = FormatKeyLabel(GetActiveKeyCode());
            DrawShadowedLabel(
                new Rect(replyRect.x + 8f, replyRect.y, replyRect.width - 16f, replyRect.height),
                "RimCoop_ChatPassiveReplyPrompt".Translate(keyLabel),
                new Color(0.76f, 0.84f, 0.94f, 0.86f * panelAlpha));

            _lastPassiveReplyStripRect = replyRect;
            _hasPassiveReplyStrip = true;
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    internal static void DrawGlassPanel(Rect rect, float alphaMultiplier = 1f)
    {
        Widgets.DrawBoxSolidWithOutline(
            rect,
            new Color(0.05f, 0.07f, 0.10f, 0.36f * alphaMultiplier),
            new Color(0.56f, 0.74f, 0.96f, 0.28f * alphaMultiplier),
            1);
    }

    internal static void DrawShadowedLabel(Rect rect, string richText, Color color)
    {
        // Strip <color=...> tags only for the 1px black drop-shadow so rich text shadows render dark
        string shadowText = StripColorTagsForShadow(richText);
        GUI.color = new Color(0f, 0f, 0f, 0.78f * color.a);
        Widgets.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), shadowText);
        GUI.color = color;
        Widgets.Label(rect, richText);
    }

    internal static string StripColorTagsForShadow(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("<color", StringComparison.Ordinal))
            return text;

        var sb = new System.Text.StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '<')
            {
                if (text.AsSpan(i).StartsWith("<color=", StringComparison.Ordinal))
                {
                    int close = text.IndexOf('>', i + 7);
                    if (close > i)
                    {
                        i = close + 1;
                        continue;
                    }
                }
                else if (text.AsSpan(i).StartsWith("</color>", StringComparison.Ordinal))
                {
                    i += 8;
                    continue;
                }
            }
            sb.Append(text[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Extracts the first map coordinate pair such as "(128, 106)" or "（128，106）" from a chat message.
    /// </summary>
    internal static bool TryExtractMapCoordinate(string? text, out int x, out int z)
    {
        x = 0;
        z = 0;
        if (string.IsNullOrEmpty(text) || text.Length < 5)
            return false;

        for (int i = 0; i < text.Length - 4; i++)
        {
            char open = text[i];
            if (open != '(' && open != '（')
                continue;

            int j = i + 1;
            while (j < text.Length && text[j] == ' ') j++;
            int xStart = j;
            while (j < text.Length && char.IsDigit(text[j])) j++;
            if (j == xStart || j - xStart > 4) continue;
            if (!int.TryParse(text.AsSpan(xStart, j - xStart), out int px) || px > 2000)
                continue;

            while (j < text.Length && text[j] == ' ') j++;
            if (j >= text.Length || (text[j] != ',' && text[j] != '，'))
                continue;
            j++;
            while (j < text.Length && text[j] == ' ') j++;

            int zStart = j;
            while (j < text.Length && char.IsDigit(text[j])) j++;
            if (j == zStart || j - zStart > 4) continue;
            if (!int.TryParse(text.AsSpan(zStart, j - zStart), out int pz) || pz > 2000)
                continue;

            while (j < text.Length && (text[j] == ' ' || text[j] == '.'))
            {
                // Skip range notation like "(124..134, 106..114)" unless directly closed
                if (text[j] == '.') break;
                j++;
            }

            if (j < text.Length && (text[j] == ')' || text[j] == '）'))
            {
                x = px;
                z = pz;
                return true;
            }
        }
        return false;
    }

    internal static float ComputeBottomMargin()
    {
        bool hasInspect = Current.ProgramState == ProgramState.Playing &&
                          Find.Selector is { NumSelected: > 0 } &&
                          (Find.MainTabsRoot?.OpenTab == null || Find.MainTabsRoot.OpenTab == MainButtonDefOf.Inspect);
        return hasInspect ? 226f : 56f;
    }

    internal static string ResolvePlayerDisplayName(int peerId, string? rawName)
    {
        if (!string.IsNullOrWhiteSpace(rawName))
            return rawName!;
        bool hasLang = LanguageDatabase.activeLanguage != null;
        if (peerId == 0)
            return hasLang ? (string)"RimCoop_TagHost".Translate() : "Host";
        return hasLang ? (string)"RimCoop_PlayerFallback".Translate(peerId) : $"Player #{peerId}";
    }

    internal static string FormatChatLine(in ChatMessageEntry entry, bool includeTimestamp)
    {
        Color peerColor = CoopPresenceManager.GetPeerColor(entry.SenderPeerId);
        string hex = ColorUtility.ToHtmlStringRGB(peerColor);
        string safeName = EscapeRichText(ResolvePlayerDisplayName(entry.SenderPeerId, entry.SenderName));
        string safeText = EscapeRichText(entry.Text);

        if (includeTimestamp && entry.UtcUnixMs > 0)
        {
            string timeStr = DateTimeOffset.FromUnixTimeMilliseconds(entry.UtcUnixMs).ToLocalTime().ToString("HH:mm");
            return $"<color=#A3B4C6>[{timeStr}]</color> <color=#{hex}><b>{safeName}</b></color>: {safeText}";
        }

        return $"<color=#{hex}><b>{safeName}</b></color>: {safeText}";
    }

    private static string EscapeRichText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        return raw.Replace("<", "&lt;").Replace(">", "&gt;");
    }

    internal static string? TryReadImeComposition()
    {
        try { return Input.compositionString; }
        catch { return null; }
    }

    internal static bool ShouldSubmitChatOnKeyDown(Event? ev, string? imeComposition) =>
        string.IsNullOrEmpty(imeComposition) &&
        ev is { type: EventType.KeyDown, shift: false, control: false, alt: false, command: false } &&
        ev.keyCode is KeyCode.Return or KeyCode.KeypadEnter;

    internal static bool CanChatWindowClaimTopLevelKeys(Window? openWin, IList<Window>? windows)
    {
        if (openWin == null || windows == null)
            return false;

        int chatIdx = -1;
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w == null) continue;
            if (ReferenceEquals(w, openWin))
            {
                chatIdx = i;
                continue;
            }
            if (w.layer > openWin.layer)
                return false;
            if (w.forcePause && !openWin.forcePause)
                return false;
            if (chatIdx >= 0 && w.layer >= openWin.layer)
                return false;
        }
        return chatIdx >= 0;
    }

    internal static bool IsTextInputFocused()
    {
        if (GUIUtility.keyboardControl == 0)
            return false;

        if (!string.IsNullOrEmpty(GUI.GetNameOfFocusedControl()))
            return true;

        return Find.WindowStack is { Count: > 0 };
    }
}

public sealed class Window_RimCoopChat : Window
{
    internal const string InputControlName = "RimCoopChatInputField";

    private string _draft = string.Empty;
    private Vector2 _scrollPos;
    private long _lastSeenSeq = -1;
    private int _focusFramesRemaining = 3;

    public Window_RimCoopChat()
    {
        draggable = true;
        doCloseX = true;
        doWindowBackground = false;
        drawShadow = false;
        closeOnCancel = true;
        closeOnAccept = false;
        // Critical: guarantees WindowStack.Notify_PressedAccept routes Accept to THIS window first
        // instead of falling through to lower HUD windows (e.g. minimaps) that swallow Return!
        forceCatchAcceptAndCancelEventEvenIfUnfocused = true;
        closeOnClickedOutside = false;
        preventCameraMotion = false;
        absorbInputAroundWindow = false;
        focusWhenOpened = true;
        layer = WindowLayer.Dialog;
    }

    public override Vector2 InitialSize => new(440f, 286f);

    protected override float Margin => 0f;

    protected override void SetInitialSizeAndPosition()
    {
        float w = Mathf.Min(InitialSize.x, Verse.UI.screenWidth - 32f);
        float h = Mathf.Min(InitialSize.y, Verse.UI.screenHeight - 120f);
        float bottomMargin = RimCoopChatOverlay.ComputeBottomMargin();
        float x = 16f;
        float y = Mathf.Max(60f, Verse.UI.screenHeight - bottomMargin - h);
        windowRect = new Rect(x, y, w, h);
    }

    public override void OnAcceptKeyPressed()
    {
        string? ime = RimCoopChatOverlay.TryReadImeComposition();
        if (!string.IsNullOrEmpty(ime))
            return;

        Event.current?.Use();
        SubmitDraftAndClose();
    }

    internal void SubmitFromTopLevelEvent()
    {
        SubmitDraftAndClose();
    }

    public override void DoWindowContents(Rect inRect)
    {
        if (!RimCoopChatOverlay.IsEnabled)
        {
            Close(doCloseSound: false);
            return;
        }

        Color prevColor = GUI.color;
        Color prevBgColor = GUI.backgroundColor;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            // Unified MMO high-transparency smoked-glass backdrop & soft border
            RimCoopChatOverlay.DrawGlassPanel(inRect, 1f);

            var inner = inRect.ContractedBy(8f);

            // Header bar
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            RimCoopChatOverlay.DrawShadowedLabel(
                new Rect(inner.x + 2f, inner.y, inner.width - 28f, 22f),
                "RimCoop_ChatTitle".Translate(),
                new Color(0.84f, 0.92f, 1.00f, 0.96f));

            // Message history scroll view
            float listTop = inner.y + 24f;
            float footerH = 46f;
            float listHeight = Mathf.Max(60f, inner.height - 24f - footerH - 4f);
            var listOutRect = new Rect(inner.x, listTop, inner.width, listHeight);
            Widgets.DrawBoxSolid(listOutRect, new Color(0.02f, 0.03f, 0.05f, 0.20f));

            var history = CoopPresenceManager.RecentChat;
            long latestSeq = CoopPresenceManager.LatestChatSequence;
            bool shouldScrollBottom = latestSeq != _lastSeenSeq;

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.WordWrap = true;

            if (history.Count == 0)
            {
                Text.Anchor = TextAnchor.MiddleCenter;
                string keyLabel = RimCoopChatOverlay.FormatKeyLabel(RimCoopChatOverlay.GetActiveKeyCode());
                RimCoopChatOverlay.DrawShadowedLabel(
                    listOutRect.ContractedBy(12f),
                    "RimCoop_ChatEmpty".Translate(keyLabel),
                    new Color(0.76f, 0.83f, 0.92f, 0.90f));
            }
            else
            {
                float viewWidth = listOutRect.width - 20f;
                float contentHeight = 6f;
                var lineHeights = new float[history.Count];
                var formattedLines = new string[history.Count];
                var coords = new (bool HasCoord, int X, int Z)[history.Count];

                for (int i = 0; i < history.Count; i++)
                {
                    bool hasCoord = RimCoopChatOverlay.TryExtractMapCoordinate(history[i].Text, out int cx, out int cz);
                    coords[i] = (hasCoord, cx, cz);
                    float textAvailW = hasCoord ? viewWidth - 52f : viewWidth - 8f;
                    formattedLines[i] = RimCoopChatOverlay.FormatChatLine(history[i], includeTimestamp: true);
                    lineHeights[i] = Mathf.Max(20f, Text.CalcHeight(formattedLines[i], textAvailW));
                    contentHeight += lineHeights[i] + 3f;
                }

                if (shouldScrollBottom)
                {
                    _lastSeenSeq = latestSeq;
                    _scrollPos.y = Mathf.Max(0f, contentHeight - listOutRect.height);
                }

                var viewRect = new Rect(0f, 0f, viewWidth, Mathf.Max(listOutRect.height - 2f, contentHeight));
                Widgets.BeginScrollView(listOutRect, ref _scrollPos, viewRect);
                float curY = 4f;
                for (int i = 0; i < history.Count; i++)
                {
                    bool hasCoord = coords[i].HasCoord;
                    float textAvailW = hasCoord ? viewWidth - 52f : viewWidth - 8f;
                    RimCoopChatOverlay.DrawShadowedLabel(
                        new Rect(6f, curY, textAvailW, lineHeights[i] + 2f),
                        formattedLines[i],
                        Color.white);

                    if (hasCoord && Current.ProgramState == ProgramState.Playing && Current.Game?.CurrentMap != null)
                    {
                        var jumpRect = new Rect(viewWidth - 42f, curY + 1f, 38f, 18f);
                        Text.Font = GameFont.Tiny;
                        Text.Anchor = TextAnchor.MiddleCenter;
                        GUI.backgroundColor = new Color(1f, 1f, 1f, 0.45f);
                        if (Widgets.ButtonText(jumpRect, "RimCoop_TabBtnJump".Translate()))
                        {
                            var map = Current.Game.CurrentMap;
                            var targetCell = new IntVec3(
                                Mathf.Clamp(coords[i].X, 0, map.Size.x - 1),
                                0,
                                Mathf.Clamp(coords[i].Z, 0, map.Size.z - 1));
                            CameraJumper.TryJump(new GlobalTargetInfo(targetCell, map));
                        }
                        GUI.backgroundColor = prevBgColor;
                        Text.Font = GameFont.Small;
                        Text.Anchor = TextAnchor.UpperLeft;
                    }

                    curY += lineHeights[i] + 3f;
                }
                Widgets.EndScrollView();
            }

            // Translucent glass input bar & send button
            float inputY = inner.yMax - footerH + 2f;
            float sendBtnW = 62f;
            float inputW = inner.width - sendBtnW - 6f;
            var inputRect = new Rect(inner.x, inputY, inputW, 26f);
            var sendRect = new Rect(inputRect.xMax + 6f, inputY, sendBtnW, 26f);

            Event? ev = Event.current;
            string? imeComposition = RimCoopChatOverlay.TryReadImeComposition();
            bool submitRequested = false;
            if (RimCoopChatOverlay.ShouldSubmitChatOnKeyDown(ev, imeComposition))
            {
                submitRequested = true;
                ev!.Use();
            }

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            GUI.color = Color.white;
            GUI.backgroundColor = new Color(1f, 1f, 1f, 0.44f);
            GUI.SetNextControlName(InputControlName);
            _draft = Widgets.TextField(inputRect, _draft, CoopProtocol.MaxTextBytes);

            if (_focusFramesRemaining > 0)
            {
                GUI.FocusControl(InputControlName);
                if (ev?.type == EventType.Repaint)
                    _focusFramesRemaining--;
            }

            if (Widgets.ButtonText(sendRect, "RimCoop_ChatBtnSend".Translate()))
                submitRequested = true;

            GUI.backgroundColor = prevBgColor;

            if (submitRequested)
            {
                SubmitDraftAndClose();
                return;
            }

            // Footer hint
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            string hintKey = RimCoopChatOverlay.FormatKeyLabel(RimCoopChatOverlay.GetActiveKeyCode());
            RimCoopChatOverlay.DrawShadowedLabel(
                new Rect(inner.x + 2f, inputRect.yMax + 2f, inner.width, 16f),
                "RimCoop_ChatHint".Translate(hintKey),
                new Color(0.72f, 0.80f, 0.90f, 0.88f));
        }
        finally
        {
            GUI.color = prevColor;
            GUI.backgroundColor = prevBgColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    internal void SubmitDraftAndClose()
    {
        string text = _draft;
        _draft = string.Empty;

        if (!string.IsNullOrWhiteSpace(text))
        {
            if (!CoopPresenceManager.TrySendChat(text, out string err))
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_ChatSendFailed".Translate(err), MessageTypeDefOf.RejectInput, historical: false));
            }
        }

        Close(doCloseSound: false);
    }
}
