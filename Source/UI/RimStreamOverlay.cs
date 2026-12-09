using UnityEngine;
using Verse;

namespace RimStream.UI;

public static class RimStreamOverlay
{
    private static bool _collapsed;

    public static void OnGUI()
    {
        if (!RimStreamMod.Settings.ShowOverlay) return;

        HandleClientCameraControls();

        float width = _collapsed ? 150f : 310f;
        float height = _collapsed ? 28f : 190f;
        var rect = new Rect(12f, 12f, width, height);

        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.08f, 0.1f, 0.14f, 0.86f), new Color(0.35f, 0.55f, 0.85f, 0.9f), 1);

        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;

        var headerRect = new Rect(rect.x + 8f, rect.y + 4f, rect.width - 42f, 20f);
        Widgets.Label(headerRect, BuildTitle());

        var toggleRect = new Rect(rect.xMax - 28f, rect.y + 4f, 22f, 20f);
        if (Widgets.ButtonText(toggleRect, _collapsed ? "+" : "-"))
        {
            _collapsed = !_collapsed;
        }

        if (_collapsed)
        {
            Text.Anchor = TextAnchor.UpperLeft;
            return;
        }

        float y = rect.y + 28f;
        float w = rect.width - 16f;
        float x = rect.x + 8f;

        if (RimStreamRuntime.Host.IsRunning)
        {
            var h = RimStreamRuntime.Host;
            var s = h.Stats!;
            double ratio = s.RawKBps > 0.01 ? (s.SendKBps / s.RawKBps) * 100.0 : 0.0;
            DrawLine(x, ref y, w, $"Host :{h.Port} | Peers: {h.PeerCount} | FPS: {s.StreamFps:F1}");
            DrawLine(x, ref y, w, $"Wire: {s.SendKBps:F1} KB/s | Raw: {s.RawKBps:F1} KB/s ({ratio:F0}%)");
            DrawLine(x, ref y, w, $"Draws: {h.LastSentDraws} (Dyn {h.LastDynamicDraws} / Pers {h.LastPersistentDraws})");
            DrawLine(x, ref y, w, $"Capture: {h.LastCaptureMs:F2} ms | SimLat: {RimStreamMod.Settings.SimLatencyMs} ms");
        }
        else if (RimStreamRuntime.Client.IsRunning)
        {
            var c = RimStreamRuntime.Client;
            var s = c.Stats!;
            DrawLine(x, ref y, w, $"Client: {c.StatusText} | FPS: {s.StreamFps:F1}");
            DrawLine(x, ref y, w, $"Recv: {s.RecvKBps:F1} KB/s | Raw: {s.RawKBps:F1} KB/s");
            DrawLine(x, ref y, w, $"Draws: {c.LastReplayedDraws} (Miss: {c.LastMissingAssets})");
            DrawLine(x, ref y, w, $"Assets: M={c.MeshCount} Mat={c.MaterialCount} Tex={c.TextureCount} (Fb={c.FallbackTextureCount})");
            DrawLine(x, ref y, w, $"Cam: ({c.PanX:F1}, {c.PanZ:F1}) Zoom: {c.ZoomMultiplier:F2}x [Arrows/Scroll]");
        }
        else
        {
            DrawLine(x, ref y, w, $"Idle | Port: {RimStreamMod.Settings.Port}");
            DrawLine(x, ref y, w, $"Target: {RimStreamMod.Settings.HostAddress}:{RimStreamMod.Settings.Port}");
        }

        y = rect.yMax - 30f;
        float btnW = (w - 8f) / 3f;
        if (Widgets.ButtonText(new Rect(x, y, btnW, 24f), "Host"))
        {
            RimStreamRuntime.StartHost(RimStreamMod.Settings.Port);
        }
        if (Widgets.ButtonText(new Rect(x + btnW + 4f, y, btnW, 24f), "Client"))
        {
            RimStreamRuntime.StartClient(RimStreamMod.Settings.HostAddress, RimStreamMod.Settings.Port);
        }
        if (Widgets.ButtonText(new Rect(x + (btnW + 4f) * 2f, y, btnW, 24f), "Stop"))
        {
            RimStreamRuntime.StopAll();
        }

        Text.Anchor = TextAnchor.UpperLeft;
    }

    private static string BuildTitle()
    {
        if (RimStreamRuntime.Host.IsRunning) return $"RimStream [HOST:{RimStreamRuntime.Host.PeerCount}]";
        if (RimStreamRuntime.Client.IsRunning) return RimStreamRuntime.Client.IsConnected ? "RimStream [CLIENT]" : "RimStream [CONN...]";
        return "RimStream [IDLE]";
    }

    private static void DrawLine(float x, ref float y, float w, string text)
    {
        Widgets.Label(new Rect(x, y, w, 18f), text);
        y += 18f;
    }

    private static void HandleClientCameraControls()
    {
        var client = RimStreamRuntime.Client;
        if (!client.IsRunning || !client.HasFrame || !Application.isFocused) return;

        var ev = Event.current;
        if (ev == null) return;

        if (ev.type == EventType.ScrollWheel)
        {
            float delta = Mathf.Clamp(-ev.delta.y * 0.04f, -0.2f, 0.2f);
            client.ZoomMultiplier = Mathf.Clamp(client.ZoomMultiplier * (1f + delta), 0.35f, 4.0f);
            ev.Use();
        }
        else if (ev.type == EventType.KeyDown)
        {
            float step = 2.0f / Math.Max(0.35f, client.ZoomMultiplier);
            switch (ev.keyCode)
            {
                case KeyCode.LeftArrow:
                    client.PanX -= step;
                    ev.Use();
                    break;
                case KeyCode.RightArrow:
                    client.PanX += step;
                    ev.Use();
                    break;
                case KeyCode.UpArrow:
                    client.PanZ += step;
                    ev.Use();
                    break;
                case KeyCode.DownArrow:
                    client.PanZ -= step;
                    ev.Use();
                    break;
                case KeyCode.Home:
                    client.ResetCameraOffset();
                    ev.Use();
                    break;
            }
        }
    }
}
