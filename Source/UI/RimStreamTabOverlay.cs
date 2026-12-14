using RimStream.Core;
using RimStream.Net;
using RimStream.Sync;
using UnityEngine;
using Verse;

namespace RimStream.UI;

/// <summary>
/// Hold-key multiplayer scoreboard overlay (default: Backslash '\', genuinely unused by
/// RimWorld Core/DLCs/DevConsole/Steam, and rebindable via Options -> Keyboard -> RimStream).
/// Only opens while holding the bound key when hosting or joined in a multiplayer room;
/// displays the live player list, representative colors, and real-time latency (ms).
/// </summary>
public static class RimStreamTabOverlay
{
    public const KeyCode DefaultHotkey = KeyCode.Backslash;
    private static KeyBindingDef? _cachedKeyDef;
    private static bool _keyDefResolved;

    public static bool IsActiveSession => RimStreamSession.IsHost || RimStreamSession.IsMirrorClient;

    private static KeyBindingDef? ResolveKeyDef()
    {
        if (!_keyDefResolved && PlayDataLoader.Loaded)
        {
            _keyDefResolved = true;
            _cachedKeyDef = DefDatabase<KeyBindingDef>.GetNamedSilentFail("RimStream_PlayerList");
        }
        return _cachedKeyDef;
    }

    private static KeyCode GetActiveKeyCode()
    {
        var def = ResolveKeyDef();
        if (def != null && def.MainKey != KeyCode.None)
            return def.MainKey;
        return DefaultHotkey;
    }

    public static bool ShouldShowOverlay()
    {
        if (!IsActiveSession)
            return false;
        if (IsTextInputFocused())
            return false;

        var def = ResolveKeyDef();
        if (def != null)
            return def.IsDown;

        return Input.GetKey(DefaultHotkey);
    }

    /// <summary>
    /// Invoked in UIRootOnGUI Prefix so holding/pressing the bound key in an active
    /// multiplayer room cleanly opens the player scoreboard without leaking the key event.
    /// </summary>
    public static void ConsumeTabKeyIfActive()
    {
        if (!IsActiveSession || IsTextInputFocused())
            return;

        Event? ev = Event.current;
        if (ev == null)
            return;

        KeyCode activeKey = GetActiveKeyCode();
        if (activeKey == KeyCode.None)
            return;

        if ((ev.type == EventType.KeyDown || ev.type == EventType.KeyUp) &&
            ev.keyCode == activeKey &&
            !ev.control && !ev.alt && !ev.command && !ev.shift)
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

        float width = Mathf.Min(540f, Verse.UI.screenWidth - 40f);
        float headerH = 54f;
        float colHeaderH = 24f;
        float rowH = 32f;
        float footerH = 22f;
        float maxListH = Mathf.Max(rowH * 2f, Verse.UI.screenHeight - 220f);
        float listH = Mathf.Min(rowCount * rowH + 8f, maxListH);
        float totalH = headerH + colHeaderH + listH + footerH + 12f;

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

            // Translucent dark scoreboard backdrop
            Widgets.DrawBoxSolidWithOutline(
                panelRect,
                new Color(0.06f, 0.08f, 0.11f, 0.90f),
                new Color(0.38f, 0.56f, 0.84f, 0.92f),
                1);

            var inner = panelRect.ContractedBy(12f);
            float curY = inner.y;

            // Title & room summary
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(inner.x, curY, inner.width, 28f), "RimStream_TabTitle".Translate());
            curY += 28f;

            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.76f, 0.83f, 0.92f, 1f);
            Widgets.Label(new Rect(inner.x, curY, inner.width, 18f), BuildRoomSummary(roster.Count));
            curY += 20f;

            // Column headers
            var colRect = new Rect(inner.x, curY, inner.width, colHeaderH);
            Widgets.DrawBoxSolid(colRect, new Color(0.14f, 0.17f, 0.22f, 0.95f));
            GUI.color = new Color(0.75f, 0.82f, 0.90f, 1f);
            Widgets.Label(new Rect(colRect.x + 10f, colRect.y, 56f, colRect.height), "RimStream_TabColColor".Translate());
            Widgets.Label(new Rect(colRect.x + 70f, colRect.y, colRect.width - 186f, colRect.height), "RimStream_TabColPlayer".Translate());
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(colRect.xMax - 112f, colRect.y, 102f, colRect.height), "RimStream_TabColPing".Translate());
            curY += colHeaderH + 4f;

            // Rows
            int localPeerId = RimStreamSession.IsHost ? 0 : RimStreamSession.LocalPeerId;
            int maxVisibleRows = Math.Max(1, (int)((listH - 8f) / rowH));
            int drawCount = Math.Min(roster.Count, maxVisibleRows);

            if (drawCount == 0)
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.gray;
                Widgets.Label(new Rect(inner.x, curY, inner.width, rowH), "RimStream_NoPeers".Translate());
            }
            else
            {
                for (int i = 0; i < drawCount; i++)
                {
                    var entry = roster[i];
                    var rowRect = new Rect(inner.x, curY + i * rowH, inner.width, rowH - 2f);
                    if (i % 2 == 1)
                        Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));

                    DrawPlayerRow(rowRect, entry, entry.PeerId == localPeerId);
                }
            }

            // Footer hint
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = new Color(0.60f, 0.66f, 0.74f, 0.9f);
            string keyLabel = FormatKeyLabel(GetActiveKeyCode());
            Widgets.Label(new Rect(inner.x, panelRect.yMax - footerH - 4f, inner.width, footerH), "RimStream_TabHoldHint".Translate(keyLabel));
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private static void DrawPlayerRow(Rect rowRect, in RosterPlayerEntry entry, bool isSelf)
    {
        Color peerColor = CoopPresenceManager.GetPeerColor(entry.PeerId);

        // Representative color swatch
        var swatchRect = new Rect(rowRect.x + 14f, rowRect.y + (rowRect.height - 14f) * 0.5f, 24f, 14f);
        Widgets.DrawBoxSolidWithOutline(swatchRect, peerColor, new Color(0.05f, 0.06f, 0.08f, 0.95f), 1);

        // Player name + role tags
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = isSelf ? Color.white : new Color(0.92f, 0.94f, 0.98f, 1f);
        string displayName = BuildPlayerDisplayName(entry, isSelf);
        Widgets.Label(new Rect(rowRect.x + 70f, rowRect.y, rowRect.width - 186f, rowRect.height), displayName);

        // Latency
        Text.Anchor = TextAnchor.MiddleRight;
        var pingRect = new Rect(rowRect.xMax - 112f, rowRect.y, 102f, rowRect.height);
        if (entry.IsHost)
        {
            GUI.color = new Color(0.52f, 0.90f, 0.58f, 1f);
            Widgets.Label(pingRect, "RimStream_TabPingHost".Translate());
        }
        else if (entry.RttMs <= 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(pingRect, "RimStream_TabPingMeasuring".Translate());
        }
        else
        {
            GUI.color = GetLatencyColor(entry.RttMs);
            Widgets.Label(pingRect, "RimStream_TabPingMs".Translate(entry.RttMs));
        }
        GUI.color = Color.white;
    }

    private static string BuildRoomSummary(int playerCount)
    {
        if (RimStreamSession.IsHost && RimStreamSession.HostServer is { } server)
        {
            var s = server.Stats;
            return "RimStream_TabSummaryHost".Translate(
                server.Port,
                playerCount,
                s.SendKBps.ToString("F1"),
                s.RecvKBps.ToString("F1"));
        }

        if (RimStreamSession.IsMirrorClient)
        {
            return "RimStream_TabSummaryClient".Translate(
                RimStreamSession.ClientTargetEndpoint,
                playerCount,
                RimStreamSession.ClientRttMs);
        }

        return "RimStream_StatusDisconnected".Translate();
    }

    private static string BuildPlayerDisplayName(in RosterPlayerEntry entry, bool isSelf)
    {
        var tags = new List<string>(4);
        if (entry.IsHost) tags.Add("RimStream_TagHost".Translate());
        if (isSelf) tags.Add("RimStream_TagYou".Translate());
        if (entry.IsSpectator) tags.Add("RimStream_PeerSpectator".Translate());
        if (!entry.IsHost && !entry.IsReady) tags.Add("RimStream_TagSyncing".Translate());

        string baseName = string.IsNullOrWhiteSpace(entry.Name)
            ? (entry.IsHost ? "Host" : $"Peer {entry.PeerId}")
            : entry.Name;

        return tags.Count > 0 ? $"{baseName}  [{string.Join(" · ", tags)}]" : baseName;
    }

    internal static Color GetLatencyColor(long rttMs)
    {
        if (rttMs < 80) return new Color(0.42f, 0.90f, 0.52f, 1f);
        if (rttMs <= 180) return new Color(0.98f, 0.82f, 0.30f, 1f);
        return new Color(0.96f, 0.42f, 0.40f, 1f);
    }

    private static string FormatKeyLabel(KeyCode key) => key switch
    {
        KeyCode.Backslash => "\\",
        _ => key.ToStringReadable()
    };

    private static bool IsTextInputFocused()
    {
        if (GUIUtility.keyboardControl == 0)
            return false;

        // Only treat keyboardControl as an active text input when a window/dialog is open
        // or a named IMGUI control has focus, so map-screen Tab always works reliably.
        if (!string.IsNullOrEmpty(GUI.GetNameOfFocusedControl()))
            return true;

        return Find.WindowStack is { Count: > 0 };
    }
}
