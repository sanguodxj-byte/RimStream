using System.Reflection;
using System.Text;
using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    private static Type? _coopPresenceType;
    private static bool _coopPresenceResolved;
    private static MethodInfo? _setVirtualCursorMapMethod;
    private static MethodInfo? _setVirtualCursorScreenMethod;
    private static MethodInfo? _triggerVirtualClickMethod;
    private static MethodInfo? _clearVirtualCursorMethod;
    private static MethodInfo? _sendMapPingMethod;
    private static MethodInfo? _sendChatMethod;

    private static PropertyInfo? _coopSessionIsHostProp;
    private static PropertyInfo? _coopSessionIsClientProp;
    private static bool EnsureCoopPresenceBindings()
    {
        if (_coopPresenceResolved)
            return _coopPresenceType != null;

        _coopPresenceResolved = true;
        _coopPresenceType = GenTypes.GetTypeInAnyAssembly("RimCoop.Sync.CoopPresenceManager");
        if (_coopPresenceType == null)
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                if (asms[i].IsDynamic) continue;
                var t = asms[i].GetType("RimCoop.Sync.CoopPresenceManager", throwOnError: false);
                if (t != null)
                {
                    _coopPresenceType = t;
                    break;
                }
            }
        }
        if (_coopPresenceType == null)
            return false;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        _setVirtualCursorMapMethod = _coopPresenceType.GetMethod(
            "SetVirtualCursorMap",
            flags,
            null,
            [
                typeof(int), typeof(float), typeof(float), typeof(int),
                typeof(bool), typeof(bool), typeof(bool),
                typeof(float), typeof(float), typeof(int), typeof(string), typeof(long?)
            ],
            null);
        _setVirtualCursorScreenMethod = _coopPresenceType.GetMethod(
            "SetVirtualCursorScreen",
            flags,
            null,
            [
                typeof(float), typeof(float), typeof(int),
                typeof(bool), typeof(bool), typeof(bool),
                typeof(float), typeof(float), typeof(int), typeof(string), typeof(long?)
            ],
            null);
        _triggerVirtualClickMethod = _coopPresenceType.GetMethod(
            "TriggerVirtualClick",
            flags,
            null,
            [typeof(bool), typeof(int), typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(int), typeof(long?)],
            null);
        _clearVirtualCursorMethod = _coopPresenceType.GetMethod("ClearVirtualCursor", flags, null, Type.EmptyTypes, null);
        _sendMapPingMethod = _coopPresenceType.GetMethod("SendMapPing", flags, null, [typeof(Map), typeof(IntVec3)], null);
        _sendChatMethod = _coopPresenceType.GetMethod("SendChat", flags, null, [typeof(string)], null);
        var sessionType = GenTypes.GetTypeInAnyAssembly("RimCoop.Core.RimCoopSession");
        if (sessionType == null)
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                if (asms[i].IsDynamic) continue;
                sessionType = asms[i].GetType("RimCoop.Core.RimCoopSession", throwOnError: false);
                if (sessionType != null) break;
            }
        }
        if (sessionType != null)
        {
            _coopSessionIsHostProp = sessionType.GetProperty("IsHost", flags);
            _coopSessionIsClientProp = sessionType.GetProperty("IsMirrorClient", flags);
        }
        return true;
    }

    public static bool PulseAutoCoopCursorMap(
        int mapId,
        float worldX,
        float worldZ,
        string? label = null,
        bool isRightClick = false)
    {
        if (!EnsureCoopPresenceBindings() || _setVirtualCursorMapMethod == null)
            return false;
        bool activeSession = (_coopSessionIsHostProp?.GetValue(null) is true) ||
                             (_coopSessionIsClientProp?.GetValue(null) is true);
        if (!activeSession)
            return false;

        try
        {
            _setVirtualCursorMapMethod.Invoke(null, [
                mapId, worldX, worldZ, 240, !isRightClick, isRightClick, false,
                float.NaN, float.NaN, 4500, label, null
            ]);
            _triggerVirtualClickMethod?.Invoke(null, [
                false, mapId, worldX, worldZ, isRightClick, false, 380, null
            ]);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes ASCII-safe GABP wire strings prefixed with "b64u8:" back to UTF-8 text.
    /// Prevents Lib.GAB TcpTransport Content-Length (byte vs UTF-16 char length) framing desync on CJK/non-ASCII payloads.
    /// </summary>
    internal static string? DecodeWireText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        const string prefix = "b64u8:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return value;
        try
        {
            byte[] raw = Convert.FromBase64String(value.Substring(prefix.Length));
            return Encoding.UTF8.GetString(raw);
        }
        catch
        {
            return value;
        }
    }

    private static (bool Ok, string? Error, int MapId, float X, float Y) ResolveTargetCoords(
        string space,
        float x,
        float z,
        int thingId,
        float uiX,
        float uiY)
    {
        bool isScreen = string.Equals(space?.Trim(), "screen", StringComparison.OrdinalIgnoreCase);
        if (isScreen)
        {
            if (float.IsNaN(uiX) || float.IsNaN(uiY))
                return (false, "uiX and uiY are required when space='screen'.", -1, 0f, 0f);
            return (true, null, Find.CurrentMap?.uniqueID ?? -1, uiX, uiY);
        }

        var map = Find.CurrentMap;
        if (map == null)
            return (false, "Find.CurrentMap is null.", -1, 0f, 0f);

        if (thingId > 0)
        {
            var th = FindThingOnMap(map, thingId);
            if (th == null)
                return (false, $"Thing {thingId} not found on current map.", map.uniqueID, 0f, 0f);
            var dp = th.DrawPos;
            return (true, null, map.uniqueID, dp.x, dp.z);
        }

        float wx = x + 0.5f;
        float wz = z + 0.5f;
        if (x % 1f != 0f) wx = x;
        if (z % 1f != 0f) wz = z;
        return (true, null, map.uniqueID, wx, wz);
    }

    [Tool("rimui/virtual_cursor_move",
        Description = "Smoothly move the visible AI virtual cursor (and broadcast it to remote multiplayer peers via RimCoop CoopPresenceManager) to a map cell, Thing/Pawn, or UI screen coordinate. Returns immediately while Unity eases the cursor over durationMs.",
        ResultDescription = "{ ok, space, mapId, targetX, targetY, durationMs, remoteSyncAvailable }")]
    public Task<object> VirtualCursorMove(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Coordinate space: 'map' (default) or 'screen' (top-down RimWorld UI coordinates).", Required = false)] string space = "map",
        [ToolParameter(Description = "Map cell/world X (for space='map' when thingId < 0).", Required = false)] float x = 0f,
        [ToolParameter(Description = "Map cell/world Z (for space='map' when thingId < 0).", Required = false)] float z = 0f,
        [ToolParameter(Description = "Optional spawned Thing/Pawn thingIDNumber to point at (for space='map').", Required = false)] int thingId = -1,
        [ToolParameter(Description = "UI screen X coordinate (for space='screen').", Required = false)] float uiX = 0f,
        [ToolParameter(Description = "UI screen Y coordinate (for space='screen').", Required = false)] float uiY = 0f,
        [ToolParameter(Description = "Smooth glide duration in milliseconds (default 320).", Required = false)] int durationMs = 320,
        [ToolParameter(Description = "Show left mouse button pressed visual (default false).", Required = false)] bool isLeftDown = false,
        [ToolParameter(Description = "Show right mouse button pressed visual (default false).", Required = false)] bool isRightDown = false,
        [ToolParameter(Description = "Show live drag-selection rectangle from dragStartX/dragStartY (default false).", Required = false)] bool isDragging = false,
        [ToolParameter(Description = "Drag start X (map X or UI X; NaN uses current cursor pos).", Required = false)] float dragStartX = float.NaN,
        [ToolParameter(Description = "Drag start Y/Z (map Z or UI Y; NaN uses current cursor pos).", Required = false)] float dragStartY = float.NaN,
        [ToolParameter(Description = "Visibility TTL in milliseconds before auto-fading (default 6000).", Required = false)] int ttlMs = 6000,
        [ToolParameter(Description = "Optional short caption appended to player name badge.", Required = false)] string? label = null,
        [ToolParameter(Description = "Reserved for caller pacing (tool itself is non-blocking).", Required = false)] bool waitForArrival = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            int clampedDur = Math.Clamp(durationMs, 0, 3000);
            var resolved = ResolveTargetCoords(space, x, z, thingId, uiX, uiY);
            if (!resolved.Ok)
                return new { ok = false, error = resolved.Error };

            bool isScreen = string.Equals(space?.Trim(), "screen", StringComparison.OrdinalIgnoreCase);
            string? decodedLabel = DecodeWireText(label);
            bool hasPresence = EnsureCoopPresenceBindings();
            if (hasPresence)
            {
                if (isScreen && _setVirtualCursorScreenMethod != null)
                {
                    _setVirtualCursorScreenMethod.Invoke(null, [
                        resolved.X, resolved.Y, clampedDur, isLeftDown, isRightDown, isDragging,
                        dragStartX, dragStartY, ttlMs, decodedLabel, null
                    ]);
                }
                else if (!isScreen && _setVirtualCursorMapMethod != null)
                {
                    _setVirtualCursorMapMethod.Invoke(null, [
                        resolved.MapId, resolved.X, resolved.Y, clampedDur, isLeftDown, isRightDown, isDragging,
                        dragStartX, dragStartY, ttlMs, decodedLabel, null
                    ]);
                }
            }
            return new
            {
                ok = true,
                space = isScreen ? "screen" : "map",
                mapId = resolved.MapId,
                targetX = resolved.X,
                targetY = resolved.Y,
                durationMs = clampedDur,
                remoteSyncAvailable = hasPresence
            };
        }, cancellationToken);

    [Tool("rimui/virtual_cursor_click",
        Description = "Position the visible AI virtual cursor at a map cell, Thing/Pawn, or UI screen coordinate and emit a visible click ripple + RimWorld UI click sound (non-blocking).",
        ResultDescription = "{ ok, space, targetX, targetY, isRightClick, remoteSyncAvailable }")]
    public Task<object> VirtualCursorClick(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Coordinate space: 'map' (default) or 'screen'.", Required = false)] string space = "map",
        [ToolParameter(Description = "Map cell/world X (for space='map' when thingId < 0).", Required = false)] float x = 0f,
        [ToolParameter(Description = "Map cell/world Z (for space='map' when thingId < 0).", Required = false)] float z = 0f,
        [ToolParameter(Description = "Optional spawned Thing/Pawn thingIDNumber (for space='map').", Required = false)] int thingId = -1,
        [ToolParameter(Description = "UI screen X coordinate (for space='screen').", Required = false)] float uiX = 0f,
        [ToolParameter(Description = "UI screen Y coordinate (for space='screen').", Required = false)] float uiY = 0f,
        [ToolParameter(Description = "Cursor glide hint in ms (0 = already arrived; non-blocking).", Required = false)] int moveMs = 0,
        [ToolParameter(Description = "Right-click style ripple & sound instead of left-click (default false).", Required = false)] bool isRightClick = false,
        [ToolParameter(Description = "Play native RimWorld click sound (default true).", Required = false)] bool playSound = true,
        [ToolParameter(Description = "Optional short caption on cursor badge.", Required = false)] string? label = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            int clampedMove = Math.Clamp(moveMs, 0, 2500);
            var resolved = ResolveTargetCoords(space, x, z, thingId, uiX, uiY);
            if (!resolved.Ok)
                return new { ok = false, error = resolved.Error };

            bool isScreen = string.Equals(space?.Trim(), "screen", StringComparison.OrdinalIgnoreCase);
            string? decodedLabel = DecodeWireText(label);
            bool hasPresence = EnsureCoopPresenceBindings();
            if (hasPresence)
            {
                if (isScreen && _setVirtualCursorScreenMethod != null)
                {
                    _setVirtualCursorScreenMethod.Invoke(null, [
                        resolved.X, resolved.Y, clampedMove, false, false, false,
                        float.NaN, float.NaN, 5500, decodedLabel, null
                    ]);
                }
                else if (!isScreen && _setVirtualCursorMapMethod != null)
                {
                    _setVirtualCursorMapMethod.Invoke(null, [
                        resolved.MapId, resolved.X, resolved.Y, clampedMove, false, false, false,
                        float.NaN, float.NaN, 5500, decodedLabel, null
                    ]);
                }
                _triggerVirtualClickMethod?.Invoke(null, [
                    isScreen, resolved.MapId, resolved.X, resolved.Y, isRightClick, playSound, 420, null
                ]);
            }
            return new
            {
                ok = true,
                space = isScreen ? "screen" : "map",
                targetX = resolved.X,
                targetY = resolved.Y,
                isRightClick,
                remoteSyncAvailable = hasPresence
            };
        }, cancellationToken);

    [Tool("rimui/virtual_cursor_drag",
        Description = "Start a visible glowing drag-selection rectangle sweep from (startX, startZ) to (endX, endZ) over dragMs milliseconds (broadcast live to remote multiplayer peers, non-blocking).",
        ResultDescription = "{ ok, mapId, startX, startZ, endX, endZ, dragMs, remoteSyncAvailable }")]
    public Task<object> VirtualCursorDrag(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Start map cell X.", Required = true)] float startX,
        [ToolParameter(Description = "Start map cell Z.", Required = true)] float startZ,
        [ToolParameter(Description = "End map cell X.", Required = true)] float endX,
        [ToolParameter(Description = "End map cell Z.", Required = true)] float endZ,
        [ToolParameter(Description = "Approach duration hint in ms (reserved for caller pacing).", Required = false)] int approachMs = 220,
        [ToolParameter(Description = "Drag sweep duration from start to end in ms (default 560).", Required = false)] int dragMs = 560,
        [ToolParameter(Description = "Play native click sound on press (default true).", Required = false)] bool playSound = true,
        [ToolParameter(Description = "Optional short caption on cursor badge.", Required = false)] string? label = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = Find.CurrentMap;
            if (map == null)
                return new { ok = false, error = "Find.CurrentMap is null." };

            int clampedDrag = Math.Clamp(dragMs, 80, 3000);
            float sx = startX % 1f == 0f ? startX + 0.5f : startX;
            float sz = startZ % 1f == 0f ? startZ + 0.5f : startZ;
            float ex = endX % 1f == 0f ? endX + 0.5f : endX;
            float ez = endZ % 1f == 0f ? endZ + 0.5f : endZ;

            bool hasPresence = EnsureCoopPresenceBindings();
            string? decodedLabel = DecodeWireText(label);
            if (hasPresence)
            {
                // Snap start origin cleanly to (sx, sz), trigger press ripple, then ease to (ex, ez) with IsDragging=true.
                _setVirtualCursorMapMethod?.Invoke(null, [
                    map.uniqueID, sx, sz, 0, true, false, false,
                    float.NaN, float.NaN, clampedDrag + 3000, decodedLabel, null
                ]);
                _triggerVirtualClickMethod?.Invoke(null, [false, map.uniqueID, sx, sz, false, playSound, 300, null]);
                _setVirtualCursorMapMethod?.Invoke(null, [
                    map.uniqueID, ex, ez, clampedDrag, true, false, true,
                    sx, sz, clampedDrag + 2500, decodedLabel, null
                ]);
            }

            return new
            {
                ok = true,
                mapId = map.uniqueID,
                startX = sx,
                startZ = sz,
                endX = ex,
                endZ = ez,
                dragMs = clampedDrag,
                remoteSyncAvailable = hasPresence
            };
        }, cancellationToken);

    [Tool("rimui/clear_virtual_cursor",
        Description = "Hide the local AI virtual cursor overlay cleanly.",
        ResultDescription = "{ ok, remoteSyncAvailable }")]
    public Task<object> ClearVirtualCursor(
        IRimBridgeContext ctx,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            bool synced = EnsureCoopPresenceBindings();
            if (synced)
                _clearVirtualCursorMethod?.Invoke(null, null);
            return new { ok = true, remoteSyncAvailable = synced };
        }, cancellationToken);

    [Tool("rimui/send_map_ping",
        Description = "Send a RimCoop multiplayer map ping (visible ripple + sound + jumpable alert on both Host and Client) at cell (x, z) or on thingId (non-blocking).",
        ResultDescription = "{ ok, x, z, mapId, chatSent, remoteSyncAvailable }")]
    public Task<object> SendMapPing(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target cell X (ignored if thingId > 0).", Required = false)] int x = -1,
        [ToolParameter(Description = "Target cell Z (ignored if thingId > 0).", Required = false)] int z = -1,
        [ToolParameter(Description = "Optional Thing/Pawn thingIDNumber to ping.", Required = false)] int thingId = -1,
        [ToolParameter(Description = "Also move virtual cursor to ping cell (default true).", Required = false)] bool moveCursorFirst = true,
        [ToolParameter(Description = "Optional short in-game co-op chat message to send alongside the ping.", Required = false)] string? chatMessage = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = Find.CurrentMap;
            if (map == null)
                return new { ok = false, error = "Find.CurrentMap is null." };

            IntVec3 cell;
            if (thingId > 0)
            {
                var th = FindThingOnMap(map, thingId);
                if (th == null)
                    return new { ok = false, error = $"Thing {thingId} not found on current map." };
                cell = th.Position;
            }
            else
            {
                cell = new IntVec3(x, 0, z);
            }
            if (!cell.InBounds(map))
                return new { ok = false, error = $"Cell ({cell.x},{cell.z}) out of map bounds." };

            bool synced = EnsureCoopPresenceBindings();
            bool chatSent = false;
            if (synced)
            {
                if (moveCursorFirst)
                {
                    _setVirtualCursorMapMethod?.Invoke(null, [
                        map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, 180, false, false, false,
                        float.NaN, float.NaN, 5000, null, null
                    ]);
                }
                _sendMapPingMethod?.Invoke(null, [map, cell]);
                _triggerVirtualClickMethod?.Invoke(null, [false, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, true, false, 480, null]);
                string? decodedChat = DecodeWireText(chatMessage);
                if (!string.IsNullOrWhiteSpace(decodedChat) && _sendChatMethod != null)
                {
                    _sendChatMethod.Invoke(null, [decodedChat.Trim()]);
                    chatSent = true;
                }
            }
            else
            {
                FleckMaker.Static(cell.ToVector3Shifted(), map, FleckDefOf.FeedbackGoto, 2.5f);
                SoundDefOf.Click?.PlayOneShotOnCamera();
            }

            return new
            {
                ok = true,
                x = cell.x,
                z = cell.z,
                mapId = map.uniqueID,
                chatSent,
                remoteSyncAvailable = synced
            };
        }, cancellationToken);

    [Tool("rimui/smooth_pan_camera",
        Description = "Smoothly pan and optionally zoom RimWorld's CameraDriver to a cell or Thing/Pawn using native CameraPanner instead of an abrupt instant jump. Returns immediately with effectiveMs while CameraPanner eases smoothly.",
        ResultDescription = "{ ok, targetX, targetZ, rootSize, durationMs }")]
    public Task<object> SmoothPanCamera(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target map cell X (ignored if thingId > 0).", Required = false)] float x = -1f,
        [ToolParameter(Description = "Target map cell Z (ignored if thingId > 0).", Required = false)] float z = -1f,
        [ToolParameter(Description = "Optional Thing/Pawn thingIDNumber to frame.", Required = false)] int thingId = -1,
        [ToolParameter(Description = "Optional target camera RootSize zoom (<=0 keeps current zoom).", Required = false)] float rootSize = -1f,
        [ToolParameter(Description = "Target pan duration in milliseconds (150..2500, default 650).", Required = false)] int durationMs = 650,
        [ToolParameter(Description = "Reserved for caller pacing (tool itself is non-blocking).", Required = false)] bool waitForArrival = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            int clampedDur = Math.Clamp(durationMs, 150, 2500);
            var map = Find.CurrentMap;
            var cam = Find.CameraDriver;
            if (map == null || cam == null)
                return new { ok = false, error = "CurrentMap or CameraDriver unavailable." };

            Vector3 targetLoc;
            if (thingId > 0)
            {
                var th = FindThingOnMap(map, thingId);
                if (th == null)
                    return new { ok = false, error = $"Thing {thingId} not found on current map." };
                targetLoc = th.DrawPos;
            }
            else
            {
                if (x < 0f || z < 0f)
                    return new { ok = false, error = "Specify valid (x, z) or thingId > 0." };
                targetLoc = new Vector3(
                    Mathf.Clamp(x + 0.5f, 2f, map.Size.x - 2f),
                    0f,
                    Mathf.Clamp(z + 0.5f, 2f, map.Size.z - 2f));
            }

            float targetSize = rootSize > 0f
                ? Mathf.Clamp(rootSize, cam.config.sizeRange.min, cam.config.sizeRange.max)
                : cam.RootSize;

            var curPos = cam.MapPosition.ToVector3Shifted();
            float dist2d = Vector3.Distance(
                new Vector3(targetLoc.x, 0f, targetLoc.z),
                new Vector3(curPos.x, 0f, curPos.z));
            float zoomDelta = Mathf.Abs(targetSize - cam.RootSize);
            if (dist2d < 0.35f && zoomDelta < 0.25f)
            {
                return new
                {
                    ok = true,
                    targetX = targetLoc.x,
                    targetZ = targetLoc.z,
                    rootSize = targetSize,
                    durationMs = 0,
                    uiWidth = UI.screenWidth,
                    uiHeight = UI.screenHeight
                };
            }

            // CameraDriver.PanToMapLocAndSize scales duration by Clamp01(Vector3.Distance(loc, CurrentRealPosition) / 70f).
            // Pre-compensate using the exact 3D distance without a 4s cap so even short/zoom-only glides ease smoothly
            // over the exact requested durationMs instead of snapping abruptly in a few frames.
            float desiredSec = clampedDur / 1000f;
            Vector3 realCamPos = Find.Camera != null ? Find.Camera.transform.position : cam.transform.position;
            float dist3d = Vector3.Distance(targetLoc, realCamPos);
            float scaleFactor = Mathf.Clamp(dist3d / 70f, 0.02f, 1.0f);
            float compensatedDuration = desiredSec / scaleFactor;
            cam.PanToMapLocAndSize(targetLoc, targetSize, compensatedDuration);

            int effectiveMs = Math.Clamp((int)Math.Round(desiredSec * 1000f), 150, 2600);
            return new
            {
                ok = true,
                targetX = targetLoc.x,
                targetZ = targetLoc.z,
                rootSize = targetSize,
                durationMs = effectiveMs,
                uiWidth = UI.screenWidth,
                uiHeight = UI.screenHeight
            };
        }, cancellationToken);
}
