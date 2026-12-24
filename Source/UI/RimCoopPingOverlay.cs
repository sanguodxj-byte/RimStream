using RimCoop.Core;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.UI;

public enum PingCompassSector
{
    Center = 0,
    NorthRally = 1,
    EastLook = 2,
    SouthBuild = 3,
    WestDanger = 4
}

/// <summary>
/// In-game Map Ping hotkey, Radial Ping Compass (标记罗盘), ground beacon renderer,
/// and clickable off-screen directional edge indicators.
/// Gated by <see cref="RimCoopSettings.EnableMapPing"/>.
/// </summary>
public static class RimCoopPingOverlay
{
    public const KeyCode DefaultHotkey = KeyCode.Minus;
    public const long HoldOpenThresholdMs = 170;
    public const float DragOpenThresholdPx = 20f;
    public const float CompassDeadzonePx = 26f;

    private static KeyBindingDef? _cachedKeyDef;
    private static bool _keyDefResolved;

    // Active press/compass gesture state
    private static bool _gestureActive;
    private static bool _gestureViaMouseChord;
    private static bool _compassOpened;
    private static long _gestureStartedMs;
    private static Vector2 _originScreenPos;
    private static int _originMapId = -1;
    private static IntVec3 _originCell = IntVec3.Invalid;

    // Cached off-screen pill hitboxes for left-click camera jump
    private readonly record struct OffScreenPingHitbox(Rect Rect, int MapId, IntVec3 Cell);
    private static readonly List<OffScreenPingHitbox> OffScreenHitboxes = new(8);

    public static bool IsActiveSession => RimCoopSession.IsHost || RimCoopSession.IsMirrorClient;

    public static bool IsEnabled => RimCoopMod.Settings.EnableMapPing && IsActiveSession;

    public static bool IsCompassOpen => _gestureActive && _compassOpened;

    private static KeyBindingDef? ResolveKeyDef()
    {
        if (!_keyDefResolved && PlayDataLoader.Loaded)
        {
            _keyDefResolved = true;
            _cachedKeyDef = DefDatabase<KeyBindingDef>.GetNamedSilentFail("RimCoop_MapPing");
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
        KeyCode.Minus => "-",
        KeyCode.Equals => "=",
        KeyCode.Backslash => "\\",
        _ => key.ToStringReadable()
    };

    internal static bool ShouldOpenCompass(
        long heldMs,
        Vector2 originScreen,
        Vector2 currentScreen,
        long holdThresholdMs = HoldOpenThresholdMs,
        float dragThresholdPx = DragOpenThresholdPx)
    {
        if (heldMs >= holdThresholdMs)
            return true;
        return (currentScreen - originScreen).sqrMagnitude >= dragThresholdPx * dragThresholdPx;
    }

    internal static PingCompassSector ResolveCompassSector(
        Vector2 originScreen,
        Vector2 currentScreen,
        float deadzonePx = CompassDeadzonePx)
    {
        Vector2 delta = currentScreen - originScreen;
        if (delta.sqrMagnitude < deadzonePx * deadzonePx)
            return PingCompassSector.Center;

        // IMGUI screen coordinates: +X is right (East), +Y is down (South), -Y is up (North)
        if (Mathf.Abs(delta.x) >= Mathf.Abs(delta.y))
        {
            return delta.x >= 0f ? PingCompassSector.EastLook : PingCompassSector.WestDanger;
        }
        return delta.y <= 0f ? PingCompassSector.NorthRally : PingCompassSector.SouthBuild;
    }

    internal static string GetSectorTranslationKey(PingCompassSector sector) => sector switch
    {
        PingCompassSector.NorthRally => "RimCoop_PingRally",
        PingCompassSector.EastLook => "RimCoop_PingLook",
        PingCompassSector.SouthBuild => "RimCoop_PingBuild",
        PingCompassSector.WestDanger => "RimCoop_PingDanger",
        _ => string.Empty
    };

    internal static Color GetSectorAccentColor(PingCompassSector sector, Color peerColor) => sector switch
    {
        PingCompassSector.NorthRally => new Color(1.00f, 0.84f, 0.28f, 1f),
        PingCompassSector.EastLook => new Color(0.36f, 0.80f, 1.00f, 1f),
        PingCompassSector.SouthBuild => new Color(0.38f, 0.90f, 0.56f, 1f),
        PingCompassSector.WestDanger => new Color(1.00f, 0.40f, 0.36f, 1f),
        _ => peerColor
    };

    internal static Vector2 ComputeOffScreenIndicatorPosition(
        Vector2 targetUi,
        Rect safeBounds,
        out string arrowSymbol)
    {
        Vector2 center = safeBounds.center;
        Vector2 dir = targetUi - center;
        if (dir.sqrMagnitude < 1f)
            dir = new Vector2(0f, -1f);

        float halfW = Mathf.Max(20f, safeBounds.width * 0.5f);
        float halfH = Mathf.Max(20f, safeBounds.height * 0.5f);
        float scaleX = Mathf.Abs(dir.x) > 0.001f ? halfW / Mathf.Abs(dir.x) : float.MaxValue;
        float scaleY = Mathf.Abs(dir.y) > 0.001f ? halfH / Mathf.Abs(dir.y) : float.MaxValue;
        float scale = Mathf.Min(scaleX, scaleY);

        Vector2 clamped = center + dir * Mathf.Min(1f, scale);
        clamped.x = Mathf.Clamp(clamped.x, safeBounds.xMin, safeBounds.xMax);
        clamped.y = Mathf.Clamp(clamped.y, safeBounds.yMin, safeBounds.yMax);

        if (Mathf.Abs(dir.x) > Mathf.Abs(dir.y))
            arrowSymbol = dir.x >= 0f ? "►" : "◄";
        else
            arrowSymbol = dir.y >= 0f ? "▼" : "▲";

        return clamped;
    }

    public static void ResetGesture()
    {
        _gestureActive = false;
        _gestureViaMouseChord = false;
        _compassOpened = false;
        _originMapId = -1;
        _originCell = IntVec3.Invalid;
        OffScreenHitboxes.Clear();
    }

    internal static bool IsPointerBlockedByWindow(Vector2 mousePosition)
    {
        var ws = Find.WindowStack;
        if (ws == null)
            return false;
        if (ws.WindowsForcePause)
            return true;
        return ws.GetWindowAt(Verse.UI.GUIToScreenPoint(mousePosition)) != null;
    }

    /// <summary>
    /// Invoked in Root.OnGUI Prefix to capture Map Ping hotkey / Alt+MiddleClick compass gestures
    /// and off-screen ping indicator clicks before map input consumes them.
    /// </summary>
    public static void HandleInputInPrefix()
    {
        if (!IsEnabled || Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null || WorldRendererUtility.WorldRendered)
        {
            if (_gestureActive || OffScreenHitboxes.Count > 0)
                ResetGesture();
            return;
        }

        Event? ev = Event.current;
        if (ev == null)
            return;

        // 1. Handle clicks on off-screen ping indicator pills (only when not occluded by any open window)
        if (!_gestureActive && ev.type == EventType.MouseDown && ev.button == 0 && OffScreenHitboxes.Count > 0 &&
            !IsPointerBlockedByWindow(ev.mousePosition))
        {
            for (int i = OffScreenHitboxes.Count - 1; i >= 0; i--)
            {
                var hit = OffScreenHitboxes[i];
                if (hit.Rect.Contains(ev.mousePosition))
                {
                    ev.Use();
                    TryJumpToPing(hit.MapId, hit.Cell);
                    return;
                }
            }
        }

        KeyCode activeKey = GetActiveKeyCode();

        // 2. Active gesture lifecycle (cancel / update / commit)
        if (_gestureActive)
        {
            long heldMs = Environment.TickCount64 - _gestureStartedMs;
            if (!_compassOpened && ShouldOpenCompass(heldMs, _originScreenPos, ev.mousePosition))
                _compassOpened = true;

            // Cancel on Escape or Right-Click
            if ((ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape) ||
                (ev.type == EventType.MouseDown && ev.button == 1))
            {
                ResetGesture();
                ev.Use();
                return;
            }

            bool released = _gestureViaMouseChord
                ? (ev.type == EventType.MouseUp && ev.button == 2) || !Input.GetMouseButton(2)
                : (ev.type == EventType.KeyUp && ev.keyCode == activeKey) || (activeKey != KeyCode.None && !Input.GetKey(activeKey) && ev.type == EventType.Repaint);

            if (!_gestureViaMouseChord && ev.type == EventType.KeyDown && ev.keyCode == activeKey)
            {
                // Eat key-repeat events while holding the compass
                ev.Use();
                return;
            }

            if (_compassOpened && ev.type == EventType.MouseDown && ev.button == 0)
            {
                // Also allow left-clicking a petal while holding hotkey
                CommitGesture(ev.mousePosition);
                ev.Use();
                return;
            }

            if (released)
            {
                CommitGesture(ev.mousePosition);
                if (ev.type is EventType.KeyUp or EventType.MouseUp)
                    ev.Use();
                return;
            }

            return;
        }

        // 3. Start new gesture via Alt + Middle Mouse Button or bound RimCoop_MapPing hotkey
        if (RimCoopChatOverlay.IsTextInputFocused() || IsPointerBlockedByWindow(ev.mousePosition))
            return;

        bool startByMouse = ev.type == EventType.MouseDown && ev.button == 2 && ev.alt && !ev.control && !ev.shift;
        bool startByKey = activeKey != KeyCode.None &&
                          ev.type == EventType.KeyDown &&
                          ev.keyCode == activeKey &&
                          !ev.control && !ev.alt && !ev.command && !ev.shift;

        if (!startByMouse && !startByKey)
            return;

        Map map = Current.Game.CurrentMap;
        IntVec3 mouseCell = Verse.UI.MouseCell();
        if (!mouseCell.InBounds(map))
            return;

        _gestureActive = true;
        _gestureViaMouseChord = startByMouse;
        _compassOpened = startByMouse; // Alt+MiddleMouse pops compass immediately for instant drag
        _gestureStartedMs = Environment.TickCount64;
        _originScreenPos = ev.mousePosition;
        _originMapId = map.uniqueID;
        _originCell = mouseCell;
        ev.Use();
    }

    private static void CommitGesture(Vector2 releaseScreenPos)
    {
        bool wasCompass = _compassOpened;
        Vector2 origin = _originScreenPos;
        int mapId = _originMapId;
        IntVec3 cell = _originCell;
        ResetGesture();

        Map? map = EntityLookup.FindMap(mapId);
        if (map == null || !cell.InBounds(map))
            return;

        PingCompassSector sector = wasCompass
            ? ResolveCompassSector(origin, releaseScreenPos)
            : PingCompassSector.Center;

        string labelKey = GetSectorTranslationKey(sector);
        string label = string.IsNullOrEmpty(labelKey) ? string.Empty : labelKey.Translate().ToString();
        CoopPresenceManager.SendMapPing(map, cell, label);
    }

    /// <summary>
    /// Renders persistent 6-second ground beacons and off-screen directional indicator pills.
    /// Invoked from MapInterface.MapInterfaceOnGUI_BeforeMainTabs (Repaint pass).
    /// </summary>
    public static void DrawActivePingsOnGUI()
    {
        if (Event.current == null || Event.current.type != EventType.Repaint)
            return;

        OffScreenHitboxes.Clear();
        if (!IsEnabled || Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null || WorldRendererUtility.WorldRendered)
            return;

        var pings = CoopPresenceManager.Pings;
        if (pings.Count == 0)
            return;

        Map activeMap = Current.Game.CurrentMap;
        int activeMapId = activeMap.uniqueID;
        long nowMs = Environment.TickCount64;
        float bottomMargin = RimCoopChatOverlay.ComputeBottomMargin() + 18f;
        var safeBounds = new Rect(
            84f,
            92f,
            Mathf.Max(160f, Verse.UI.screenWidth - 168f),
            Mathf.Max(120f, Verse.UI.screenHeight - 92f - bottomMargin));

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.WordWrap = false;

            int crossMapStackIndex = 0;
            for (int i = 0; i < pings.Count; i++)
            {
                var ping = pings[i];
                long remMs = ping.ExpiresMs - nowMs;
                if (remMs <= 0) continue;

                float alpha = remMs < 1200 ? Mathf.Clamp01(remMs / 1200f) : 1f;
                Color peerColor = CoopPresenceManager.GetPeerColor(ping.SenderPeerId);
                string? localizedDanger = LanguageDatabase.activeLanguage != null && "RimCoop_PingDanger".CanTranslate()
                    ? "RimCoop_PingDanger".Translate().ToString()
                    : null;
                bool isDanger = !string.IsNullOrEmpty(ping.Label) &&
                                (ping.Label.Contains("\u5371\u9669", StringComparison.Ordinal) ||
                                 ping.Label.Contains("\u5371\u96aa", StringComparison.Ordinal) ||
                                 ping.Label.Contains("Danger", StringComparison.OrdinalIgnoreCase) ||
                                 (!string.IsNullOrEmpty(localizedDanger) &&
                                  ping.Label.Contains(localizedDanger, StringComparison.OrdinalIgnoreCase)));
                Color accent = isDanger ? new Color(1.00f, 0.38f, 0.34f, 1f) : peerColor;

                var cell = new IntVec3(Mathf.FloorToInt(ping.PosX), 0, Mathf.FloorToInt(ping.PosZ));
                string sender = RimCoopChatOverlay.ResolvePlayerDisplayName(ping.SenderPeerId, ping.SenderName);
                string badgeText = string.IsNullOrWhiteSpace(ping.Label)
                    ? sender
                    : $"{sender} · {ping.Label}";

                // Cross-map ping: show clickable pill stacked at top-left safe margin
                if (ping.MapId != activeMapId)
                {
                    Map? otherMap = EntityLookup.FindMap(ping.MapId);
                    if (otherMap == null)
                        continue;
                    string mapTitle = otherMap.Parent?.LabelCap ?? $"#{ping.MapId}";
                    string crossText = $"[{mapTitle}] {badgeText}";
                    Vector2 sz = Text.CalcSize(crossText);
                    float pw = Mathf.Clamp(sz.x + 18f, 88f, 280f);
                    var pillRect = new Rect(safeBounds.xMin, safeBounds.yMin + crossMapStackIndex * 26f, pw, 22f);
                    crossMapStackIndex++;

                    DrawPingPill(pillRect, crossText, accent, alpha);
                    OffScreenHitboxes.Add(new OffScreenPingHitbox(pillRect, ping.MapId, cell));
                    continue;
                }

                Vector2 uiPos = new Vector3(ping.PosX, 0f, ping.PosZ).MapToUIPosition();
                bool onScreen = uiPos.x >= 16f && uiPos.x <= Verse.UI.screenWidth - 16f &&
                                uiPos.y >= 36f && uiPos.y <= Verse.UI.screenHeight - 42f;

                if (onScreen)
                {
                    // Pulsing ground double-ring beacon + floating label pill
                    float cycle = ((nowMs % 900L) / 900f);
                    float outerR = Mathf.Lerp(11f, 28f, cycle);
                    float outerA = (1f - cycle) * 0.85f * alpha;

                    var outerRect = new Rect(uiPos.x - outerR, uiPos.y - outerR, outerR * 2f, outerR * 2f);
                    GUI.color = new Color(accent.r, accent.g, accent.b, outerA * 0.16f);
                    Widgets.DrawBoxSolid(outerRect, GUI.color);
                    GUI.color = new Color(accent.r, accent.g, accent.b, outerA);
                    Widgets.DrawBox(outerRect, 2);

                    var coreRect = new Rect(uiPos.x - 6f, uiPos.y - 6f, 12f, 12f);
                    Widgets.DrawBoxSolidWithOutline(
                        coreRect,
                        new Color(accent.r, accent.g, accent.b, 0.80f * alpha),
                        new Color(0.05f, 0.06f, 0.08f, 0.90f * alpha),
                        1);

                    string fullLabel = $"{badgeText} ({cell.x},{cell.z})";
                    Vector2 tsz = Text.CalcSize(fullLabel);
                    float bw = Mathf.Clamp(tsz.x + 14f, 56f, 240f);
                    var labelRect = new Rect(uiPos.x - bw * 0.5f, uiPos.y - 34f, bw, 20f);
                    DrawPingPill(labelRect, fullLabel, accent, alpha);
                }
                else
                {
                    // Off-screen directional edge pill (click to jump camera)
                    Vector2 edgeCenter = ComputeOffScreenIndicatorPosition(uiPos, safeBounds, out string arrow);
                    IntVec3 camCell = Find.CameraDriver?.MapPosition ?? activeMap.Center;
                    int distCells = Mathf.RoundToInt((cell - camCell).LengthHorizontal);
                    string edgeLabel = $"{arrow} {badgeText} ({distCells}m)";
                    Vector2 tsz = Text.CalcSize(edgeLabel);
                    float pw = Mathf.Clamp(tsz.x + 16f, 72f, 260f);
                    var pillRect = new Rect(
                        Mathf.Clamp(edgeCenter.x - pw * 0.5f, 12f, Verse.UI.screenWidth - pw - 12f),
                        Mathf.Clamp(edgeCenter.y - 11f, 42f, Verse.UI.screenHeight - bottomMargin - 24f),
                        pw,
                        22f);

                    DrawPingPill(pillRect, edgeLabel, accent, alpha);
                    OffScreenHitboxes.Add(new OffScreenPingHitbox(pillRect, ping.MapId, cell));
                }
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

    /// <summary>
    /// Renders the interactive Radial Ping Compass (标记罗盘) above all map UI while holding the ping key/chord.
    /// Invoked from Root.OnGUI Postfix (Repaint pass).
    /// </summary>
    public static void DrawCompassOverlayOnGUI()
    {
        if (!_gestureActive || !_compassOpened)
            return;
        if (Event.current == null || Event.current.type != EventType.Repaint)
            return;

        Vector2 center = _originScreenPos;
        Vector2 mouse = Event.current.mousePosition;
        PingCompassSector activeSector = ResolveCompassSector(center, mouse);

        int localPeerId = RimCoopSession.IsHost ? 0 : Math.Max(1, RimCoopSession.LocalPeerId);
        Color peerColor = CoopPresenceManager.GetPeerColor(localPeerId);

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.WordWrap = false;
            Text.Anchor = TextAnchor.MiddleCenter;

            // Center hub
            var hubRect = new Rect(center.x - 36f, center.y - 20f, 72f, 40f);
            bool centerSelected = activeSector == PingCompassSector.Center;
            Widgets.DrawBoxSolidWithOutline(
                hubRect,
                new Color(0.06f, 0.08f, 0.11f, centerSelected ? 0.72f : 0.48f),
                centerSelected ? peerColor : new Color(0.55f, 0.68f, 0.85f, 0.45f),
                centerSelected ? 2 : 1);

            Text.Font = GameFont.Tiny;
            GUI.color = Color.white;
            Widgets.Label(hubRect, $"({_originCell.x},{_originCell.z})");

            // 4 directional petals: North (集合), East (看这里), South (建造), West (危险!)
            DrawCompassPetal(
                new Rect(center.x - 52f, center.y - 76f, 104f, 34f),
                "▲ " + "RimCoop_PingRally".Translate(),
                GetSectorAccentColor(PingCompassSector.NorthRally, peerColor),
                activeSector == PingCompassSector.NorthRally);

            DrawCompassPetal(
                new Rect(center.x + 56f, center.y - 17f, 104f, 34f),
                "RimCoop_PingLook".Translate() + " ►",
                GetSectorAccentColor(PingCompassSector.EastLook, peerColor),
                activeSector == PingCompassSector.EastLook);

            DrawCompassPetal(
                new Rect(center.x - 52f, center.y + 42f, 104f, 34f),
                "▼ " + "RimCoop_PingBuild".Translate(),
                GetSectorAccentColor(PingCompassSector.SouthBuild, peerColor),
                activeSector == PingCompassSector.SouthBuild);

            DrawCompassPetal(
                new Rect(center.x - 160f, center.y - 17f, 104f, 34f),
                "◄ " + "RimCoop_PingDanger".Translate(),
                GetSectorAccentColor(PingCompassSector.WestDanger, peerColor),
                activeSector == PingCompassSector.WestDanger);

            // Hint caption below compass
            var hintRect = new Rect(center.x - 120f, center.y + 82f, 240f, 18f);
            Widgets.DrawBoxSolid(hintRect, new Color(0.04f, 0.05f, 0.08f, 0.46f));
            GUI.color = new Color(0.82f, 0.88f, 0.96f, 0.92f);
            Widgets.Label(hintRect, "RimCoop_PingCompassHint".Translate());
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawCompassPetal(Rect rect, string label, Color accent, bool selected)
    {
        Color bg = selected
            ? new Color(accent.r * 0.28f, accent.g * 0.28f, accent.b * 0.28f, 0.78f)
            : new Color(0.05f, 0.07f, 0.11f, 0.46f);
        Color border = selected
            ? accent
            : new Color(accent.r, accent.g, accent.b, 0.42f);

        Widgets.DrawBoxSolidWithOutline(rect, bg, border, selected ? 2 : 1);
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleCenter;
        GUI.color = selected ? Color.white : new Color(0.90f, 0.94f, 0.98f, 0.92f);
        Widgets.Label(rect, label);
    }

    private static void DrawPingPill(Rect rect, string text, Color accent, float alpha)
    {
        Widgets.DrawBoxSolidWithOutline(
            rect,
            new Color(0.05f, 0.07f, 0.11f, 0.62f * alpha),
            new Color(accent.r, accent.g, accent.b, 0.82f * alpha),
            1);
        Text.Anchor = TextAnchor.MiddleCenter;
        GUI.color = new Color(1f, 1f, 1f, alpha);
        Widgets.Label(rect.ContractedBy(2f), text);
    }

    internal static bool TryJumpToPing(int mapId, IntVec3 cell)
    {
        if (Current.ProgramState != ProgramState.Playing)
            return false;
        Map? map = EntityLookup.FindMap(mapId);
        if (map == null || !cell.InBounds(map))
            return false;

        SoundDefOf.Click?.PlayOneShotOnCamera();
        CameraJumper.TryJump(new GlobalTargetInfo(cell, map));
        return true;
    }
}
