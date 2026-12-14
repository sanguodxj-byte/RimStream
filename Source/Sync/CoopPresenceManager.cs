using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimStream.Sync;

public readonly record struct ChatMessageEntry(
    int SenderPeerId,
    string SenderName,
    string Text,
    long ReceivedMs);

public readonly record struct MapPingEntry(
    int SenderPeerId,
    string SenderName,
    int MapId,
    float PosX,
    float PosZ,
    long ExpiresMs);

public readonly record struct PeerPresenceEntry(
    int PeerId,
    string Name,
    int MapId,
    float CameraX,
    float CameraZ,
    int SelectedThingId,
    long LastSeenMs);

public readonly record struct PeerCursorEntry(
    int PeerId,
    string Name,
    int MapId,
    float PrevX,
    float PrevZ,
    float TargetX,
    float TargetZ,
    bool IsLeftDown,
    long UpdatedMs);

/// <summary>
/// Item 17: In-game co-op chat, map ping markers, teammate camera/selection presence,
/// and live teammate map mouse cursors (小蓝房-style remote cursors).
/// </summary>
public static class CoopPresenceManager
{
    public const int MaxChatHistory = 64;
    public const long PingDurationMs = 6000;
    public const long PresenceIntervalMs = 500;
    public const long PresenceTtlMs = 5000;
    public const long RosterIntervalMs = 1000;
    public const long CursorIntervalMs = 80;
    public const long CursorKeepaliveMs = 1000;
    public const long CursorTtlMs = 4000;
    public const float CursorMoveThreshold = 0.08f;
    public const int CursorFlagLeftDown = 1;

    private static readonly List<ChatMessageEntry> ChatHistory = new(MaxChatHistory);
    private static readonly List<MapPingEntry> ActivePings = new(16);
    private static readonly Dictionary<int, PeerPresenceEntry> PeerPresences = new(8);
    private static readonly Dictionary<int, PeerCursorEntry> PeerCursors = new(8);
    private static readonly List<RosterPlayerEntry> RemoteRoster = new(16);
    private static readonly Color[] PeerPalette =
    {
        new(1.00f, 0.84f, 0.28f, 1f), // Peer 0 (Host): Gold
        new(0.32f, 0.78f, 1.00f, 1f), // Peer 1: Sky Blue
        new(0.36f, 0.90f, 0.54f, 1f), // Peer 2: Emerald
        new(1.00f, 0.48f, 0.44f, 1f), // Peer 3: Coral
        new(0.76f, 0.56f, 1.00f, 1f), // Peer 4: Violet
        new(1.00f, 0.68f, 0.30f, 1f), // Peer 5: Amber
    };

    private static long _lastPresenceSentMs;
    private static long _lastRosterSentMs;
    private static bool _rosterDirty;
    private static long _lastCursorSentMs;
    private static int _lastCursorMapId = -1;
    private static float _lastCursorX = float.NaN;
    private static float _lastCursorZ = float.NaN;
    private static bool _lastCursorLeftDown;
    private static Texture2D? _cachedCursorTex;
    private static bool _cursorTexResolved;

    public static bool ShowRemoteCursors { get; set; } = true;
    public static IReadOnlyList<ChatMessageEntry> RecentChat => ChatHistory;
    public static IReadOnlyList<MapPingEntry> Pings => ActivePings;
    public static IReadOnlyDictionary<int, PeerPresenceEntry> Presences => PeerPresences;
    public static IReadOnlyDictionary<int, PeerCursorEntry> Cursors => PeerCursors;

    public static void Reset()
    {
        ChatHistory.Clear();
        ActivePings.Clear();
        PeerPresences.Clear();
        PeerCursors.Clear();
        RemoteRoster.Clear();
        _lastPresenceSentMs = 0;
        _lastRosterSentMs = 0;
        _rosterDirty = false;
        _lastCursorSentMs = 0;
        _lastCursorMapId = -1;
        _lastCursorX = float.NaN;
        _lastCursorZ = float.NaN;
        _lastCursorLeftDown = false;
    }

    public static void NotifyRosterChanged()
    {
        _rosterDirty = true;
    }

    public static IReadOnlyList<RosterPlayerEntry> GetPlayerRosterSnapshot()
    {
        if (RimStreamSession.IsHost)
        {
            return BuildHostRosterSnapshot();
        }

        if (RimStreamSession.IsMirrorClient)
        {
            if (RemoteRoster.Count > 0)
            {
                int localId = RimStreamSession.LocalPeerId;
                long localRtt = Math.Max(0L, RimStreamSession.ClientRttMs);
                var copy = new List<RosterPlayerEntry>(RemoteRoster.Count);
                for (int i = 0; i < RemoteRoster.Count; i++)
                {
                    var e = RemoteRoster[i];
                    if (e.PeerId == localId && localRtt > 0 && e.RttMs == 0)
                        e = e with { RttMs = localRtt };
                    copy.Add(e);
                }
                return copy;
            }

            var fallback = new List<RosterPlayerEntry>(2 + PeerPresences.Count)
            {
                new(0, "Host", 0L, true, false, true)
            };
            int myPeerId = RimStreamSession.LocalPeerId;
            if (myPeerId > 0)
            {
                fallback.Add(new RosterPlayerEntry(
                    myPeerId,
                    RimStreamSession.LocalPlayerName,
                    Math.Max(0L, RimStreamSession.ClientRttMs),
                    false,
                    false,
                    MirrorWorldBootstrap.IsMirrorWorldReady));
            }
            foreach (var kv in PeerPresences)
            {
                int pid = kv.Key;
                if (pid == 0 || pid == myPeerId) continue;
                fallback.Add(new RosterPlayerEntry(
                    pid,
                    string.IsNullOrWhiteSpace(kv.Value.Name) ? $"Peer {pid}" : kv.Value.Name,
                    0L,
                    false,
                    false,
                    true));
            }
            fallback.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
            return fallback;
        }

        return Array.Empty<RosterPlayerEntry>();
    }

    private static List<RosterPlayerEntry> BuildHostRosterSnapshot()
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        var list = new List<RosterPlayerEntry>(1 + peers.Count)
        {
            new(0, RimStreamSession.LocalPlayerName, 0L, true, false, true)
        };

        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            string name = !string.IsNullOrWhiteSpace(peer.PlayerName) ? peer.PlayerName : $"Peer {peer.PeerId}";
            list.Add(new RosterPlayerEntry(
                peer.PeerId,
                name,
                Math.Max(0L, peer.LastRttMs),
                false,
                PeerPermissionManager.Shared.IsSpectator(peer.PeerId),
                MirrorWorldBootstrap.CanPublish(peer.PeerId)));
        }

        list.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
        return list;
    }

    public static void RemovePeer(int peerId)
    {
        PeerPresences.Remove(peerId);
        PeerCursors.Remove(peerId);
    }

    public static void SendChat(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string trimmed = text.Trim();
        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        if (RimStreamSession.IsHost)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Chat, 0, -1, 0f, 0f, -1, "Host", trimmed);
            RecordChat(msg);
            BroadcastFromHost(msg, excludePeerId: -1);
        }
        else if (RimStreamSession.IsMirrorClient && RimStreamSession.IsClientAuthenticated)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Chat, RimStreamSession.LocalPeerId, -1, 0f, 0f, -1, Environment.UserName, trimmed);
            RimStreamSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: false);
        }
    }

    public static void SendMapPing(Map? map, IntVec3 cell)
    {
        if (map == null || !cell.InBounds(map)) return;
        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        if (RimStreamSession.IsHost)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Ping, 0, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, -1, "Host", string.Empty);
            ApplyPingLocally(msg);
            BroadcastFromHost(msg, excludePeerId: -1);
        }
        else if (RimStreamSession.IsMirrorClient && RimStreamSession.IsClientAuthenticated)
        {
            var msg = new CoopEventPayload(epoch, CoopEventKind.Ping, RimStreamSession.LocalPeerId, map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, -1, Environment.UserName, string.Empty);
            RimStreamSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: true);
        }
    }

    public static void TickOnMainThread(long nowMs)
    {
        PruneExpired(nowMs);

        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        bool isHost = RimStreamSession.IsHost && RimStreamSession.AuthenticatedPeerCount > 0;
        if (isHost && (_rosterDirty || nowMs - _lastRosterSentMs >= RosterIntervalMs))
        {
            _rosterDirty = false;
            _lastRosterSentMs = nowMs;
            string packedRoster = CoopProtocol.PackRoster(BuildHostRosterSnapshot());
            var rosterMsg = new CoopEventPayload(
                epoch,
                CoopEventKind.Roster,
                0,
                -1,
                0f,
                0f,
                -1,
                RimStreamSession.LocalPlayerName,
                packedRoster);
            BroadcastFromHost(rosterMsg, excludePeerId: -1);
        }

        if (Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;

        bool isClient = RimStreamSession.IsMirrorClient && MirrorWorldBootstrap.IsMirrorWorldReady;
        if (!isHost && !isClient) return;

        var map = Current.Game.CurrentMap;
        string localName = isHost ? "Host" : Environment.UserName;
        int localPeerId = isHost ? 0 : RimStreamSession.LocalPeerId;

        // 1. Live map mouse cursor broadcast (~12.5 Hz, delta-filtered, dropIfFull)
        if (!WorldRendererUtility.WorldRendered && nowMs - _lastCursorSentMs >= CursorIntervalMs)
        {
            Vector3 mouseWorld = Verse.UI.MouseMapPosition();
            if (!float.IsNaN(mouseWorld.x) && !float.IsInfinity(mouseWorld.x) &&
                !float.IsNaN(mouseWorld.z) && !float.IsInfinity(mouseWorld.z))
            {
                bool leftDown = Input.GetMouseButton(0);
                bool moved = _lastCursorMapId != map.uniqueID ||
                             float.IsNaN(_lastCursorX) ||
                             Math.Abs(mouseWorld.x - _lastCursorX) >= CursorMoveThreshold ||
                             Math.Abs(mouseWorld.z - _lastCursorZ) >= CursorMoveThreshold ||
                             leftDown != _lastCursorLeftDown ||
                             nowMs - _lastCursorSentMs >= CursorKeepaliveMs;
                if (moved)
                {
                    _lastCursorSentMs = nowMs;
                    _lastCursorMapId = map.uniqueID;
                    _lastCursorX = mouseWorld.x;
                    _lastCursorZ = mouseWorld.z;
                    _lastCursorLeftDown = leftDown;

                    var cursorMsg = new CoopEventPayload(
                        epoch,
                        CoopEventKind.Cursor,
                        localPeerId,
                        map.uniqueID,
                        mouseWorld.x,
                        mouseWorld.z,
                        leftDown ? CursorFlagLeftDown : 0,
                        localName,
                        string.Empty);

                    if (isHost)
                        BroadcastFromHost(cursorMsg, excludePeerId: -1);
                    else
                        RimStreamSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(cursorMsg), dropIfFull: true);
                }
            }
        }

        // 2. Camera & selection presence broadcast (2 Hz)
        if (nowMs - _lastPresenceSentMs < PresenceIntervalMs) return;

        _lastPresenceSentMs = nowMs;
        var camPos = Find.CameraDriver != null ? Find.CameraDriver.MapPosition : map.Center;
        int selId = Find.Selector?.SingleSelectedThing?.thingIDNumber ?? -1;

        var msg = new CoopEventPayload(
            epoch,
            CoopEventKind.Presence,
            localPeerId,
            map.uniqueID,
            camPos.x,
            camPos.z,
            selId,
            localName,
            string.Empty);

        if (isHost)
            BroadcastFromHost(msg, excludePeerId: -1);
        else
            RimStreamSession.TrySendToHost(PacketType.CoopEvent, CoopProtocol.Encode(msg), dropIfFull: true);
    }

    public static void HandleOnHost(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || !CoopProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != RimStreamSession.HostEpoch) return;

        string senderName = !string.IsNullOrWhiteSpace(peer.PlayerName)
            ? peer.PlayerName
            : (!string.IsNullOrWhiteSpace(msg.SenderName) ? msg.SenderName : $"Peer {peer.PeerId}");
        var stamped = msg with { SenderPeerId = peer.PeerId, SenderName = senderName };

        switch (stamped.Kind)
        {
            case CoopEventKind.Chat:
                if (!PeerPermissionManager.Shared.CanChat(peer.PeerId) || string.IsNullOrWhiteSpace(stamped.Text))
                    return;
                RecordChat(stamped);
                BroadcastFromHost(stamped, excludePeerId: -1);
                break;

            case CoopEventKind.Ping:
                if (!PeerPermissionManager.Shared.CanPing(peer.PeerId))
                    return;
                ApplyPingLocally(stamped);
                BroadcastFromHost(stamped, excludePeerId: -1);
                break;

            case CoopEventKind.Presence:
                RecordPresence(stamped);
                BroadcastFromHost(stamped, excludePeerId: peer.PeerId);
                break;

            case CoopEventKind.Cursor:
                RecordCursor(stamped);
                BroadcastFromHost(stamped, excludePeerId: peer.PeerId);
                break;
        }
    }

    public static void HandleOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || !CoopProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != expectedEpoch) return;

        switch (msg.Kind)
        {
            case CoopEventKind.Chat:
                RecordChat(msg);
                break;

            case CoopEventKind.Ping:
                ApplyPingLocally(msg);
                break;

            case CoopEventKind.Presence:
                if (msg.SenderPeerId != RimStreamSession.LocalPeerId)
                    RecordPresence(msg);
                break;

            case CoopEventKind.Cursor:
                if (msg.SenderPeerId != RimStreamSession.LocalPeerId)
                    RecordCursor(msg);
                break;

            case CoopEventKind.Roster:
                if (CoopProtocol.TryUnpackRoster(msg.Text, out var roster))
                {
                    RemoteRoster.Clear();
                    RemoteRoster.AddRange(roster);
                }
                break;
        }
    }

    private static void RecordChat(in CoopEventPayload msg)
    {
        if (ChatHistory.Count >= MaxChatHistory)
            ChatHistory.RemoveAt(0);
        ChatHistory.Add(new ChatMessageEntry(msg.SenderPeerId, msg.SenderName, msg.Text, Environment.TickCount64));
        if (Current.ProgramState == ProgramState.Playing)
            Messages.Message($"[{msg.SenderName}] {msg.Text}", MessageTypeDefOf.SilentInput, historical: false);
    }

    private static void ApplyPingLocally(in CoopEventPayload msg)
    {
        long nowMs = Environment.TickCount64;
        ActivePings.Add(new MapPingEntry(msg.SenderPeerId, msg.SenderName, msg.MapId, msg.PosX, msg.PosZ, nowMs + PingDurationMs));

        if (Current.ProgramState != ProgramState.Playing) return;
        Map? map = EntityLookup.FindMap(msg.MapId);
        if (map == null) return;

        var cell = new IntVec3((int)msg.PosX, 0, (int)msg.PosZ);
        if (!cell.InBounds(map)) return;

        FleckMaker.Static(new Vector3(msg.PosX, 0f, msg.PosZ), map, FleckDefOf.FeedbackGoto, 2.5f);
        SoundDefOf.Click?.PlayOneShotOnCamera();
        Messages.Message("RimStream_CoopPinged".Translate(msg.SenderName, cell.x, cell.z), new TargetInfo(cell, map), MessageTypeDefOf.NeutralEvent, historical: false);
    }

    private static void RecordPresence(in CoopEventPayload msg)
    {
        PeerPresences[msg.SenderPeerId] = new PeerPresenceEntry(
            msg.SenderPeerId,
            msg.SenderName,
            msg.MapId,
            msg.PosX,
            msg.PosZ,
            msg.TargetId,
            Environment.TickCount64);
    }

    private static void RecordCursor(in CoopEventPayload msg)
    {
        long nowMs = Environment.TickCount64;
        float prevX = msg.PosX;
        float prevZ = msg.PosZ;
        if (PeerCursors.TryGetValue(msg.SenderPeerId, out var existing) && existing.MapId == msg.MapId)
        {
            float t = Mathf.Clamp01((nowMs - existing.UpdatedMs) / (float)CursorIntervalMs);
            prevX = Mathf.Lerp(existing.PrevX, existing.TargetX, t);
            prevZ = Mathf.Lerp(existing.PrevZ, existing.TargetZ, t);
        }

        PeerCursors[msg.SenderPeerId] = new PeerCursorEntry(
            msg.SenderPeerId,
            string.IsNullOrWhiteSpace(msg.SenderName) ? $"Peer {msg.SenderPeerId}" : msg.SenderName,
            msg.MapId,
            prevX,
            prevZ,
            msg.PosX,
            msg.PosZ,
            (msg.TargetId & CursorFlagLeftDown) != 0,
            nowMs);
    }

    /// <summary>
    /// Renders interpolated teammate mouse cursors and colored name badges on the active map.
    /// Invoked from MapInterface.MapInterfaceOnGUI_BeforeMainTabs (Repaint pass only).
    /// </summary>
    public static void DrawRemoteCursorsOnGUI()
    {
        if (!ShowRemoteCursors || PeerCursors.Count == 0) return;
        if (Event.current == null || Event.current.type != EventType.Repaint) return;
        if (Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;
        if (WorldRendererUtility.WorldRendered) return;

        int activeMapId = Current.Game.CurrentMap.uniqueID;
        long nowMs = Environment.TickCount64;
        Texture2D? cursorTex = ResolveCursorTexture();

        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;

            foreach (var kv in PeerCursors)
            {
                var cur = kv.Value;
                if (cur.MapId != activeMapId) continue;

                long ageMs = nowMs - cur.UpdatedMs;
                if (ageMs > CursorTtlMs) continue;

                float alpha = ageMs > CursorTtlMs - 1000
                    ? Mathf.Clamp01((CursorTtlMs - ageMs) / 1000f)
                    : 1f;

                float lerpT = Mathf.Clamp01(ageMs / (float)CursorIntervalMs);
                float wx = Mathf.Lerp(cur.PrevX, cur.TargetX, lerpT);
                float wz = Mathf.Lerp(cur.PrevZ, cur.TargetZ, lerpT);

                Vector2 uiPos = new Vector3(wx, 0f, wz).MapToUIPosition();
                if (uiPos.x < -40f || uiPos.y < -40f || uiPos.x > Verse.UI.screenWidth + 40f || uiPos.y > Verse.UI.screenHeight + 40f)
                    continue;

                Color peerColor = GetPeerColor(cur.PeerId);
                peerColor.a = alpha;

                float iconSize = cur.IsLeftDown ? 26f : 22f;
                var iconRect = new Rect(uiPos.x, uiPos.y, iconSize, iconSize);
                if (cursorTex != null)
                {
                    GUI.color = new Color(0f, 0f, 0f, 0.55f * alpha);
                    GUI.DrawTexture(new Rect(iconRect.x + 1f, iconRect.y + 1f, iconRect.width, iconRect.height), cursorTex);
                    GUI.color = peerColor;
                    GUI.DrawTexture(iconRect, cursorTex);
                }
                else
                {
                    Widgets.DrawBoxSolid(new Rect(uiPos.x - 4f, uiPos.y - 4f, 8f, 8f), peerColor);
                }

                Vector2 textSize = Text.CalcSize(cur.Name);
                float badgeW = Mathf.Clamp(textSize.x + 8f, 24f, 140f);
                var badgeRect = new Rect(uiPos.x + iconSize - 2f, uiPos.y + 4f, badgeW, 18f);
                Widgets.DrawBoxSolid(badgeRect, new Color(0.08f, 0.09f, 0.12f, 0.72f * alpha));
                GUI.color = peerColor;
                Widgets.DrawBox(badgeRect, 1);
                Widgets.Label(new Rect(badgeRect.x + 4f, badgeRect.y, badgeRect.width - 6f, badgeRect.height), cur.Name);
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

    public static Color GetPeerColor(int peerId)
    {
        int idx = Math.Abs(peerId) % PeerPalette.Length;
        return PeerPalette[idx];
    }

    private static Texture2D? ResolveCursorTexture()
    {
        if (!_cursorTexResolved)
        {
            _cursorTexResolved = true;
            _cachedCursorTex = ContentFinder<Texture2D>.Get("UI/Cursors/CursorCustom", reportFailure: false);
        }
        return _cachedCursorTex;
    }

    private static void BroadcastFromHost(in CoopEventPayload msg, int excludePeerId)
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0) return;
        byte[] encoded = CoopProtocol.Encode(msg);
        bool dropIfFull = msg.Kind == CoopEventKind.Presence || msg.Kind == CoopEventKind.Cursor;
        for (int i = 0; i < peers.Count; i++)
        {
            int peerId = peers[i].PeerId;
            if (peerId == excludePeerId) continue;
            if (MirrorWorldBootstrap.CanPublish(peerId))
                RimStreamSession.TrySendToPeer(peerId, PacketType.CoopEvent, encoded, dropIfFull: dropIfFull);
        }
    }

    private static void PruneExpired(long nowMs)
    {
        for (int i = ActivePings.Count - 1; i >= 0; i--)
        {
            if (ActivePings[i].ExpiresMs <= nowMs)
                ActivePings.RemoveAt(i);
        }

        if (PeerPresences.Count > 0)
        {
            var expired = new List<int>();
            foreach (var kv in PeerPresences)
            {
                if (nowMs - kv.Value.LastSeenMs > PresenceTtlMs)
                    expired.Add(kv.Key);
            }
            for (int i = 0; i < expired.Count; i++)
                PeerPresences.Remove(expired[i]);
        }

        if (PeerCursors.Count > 0)
        {
            var expired = new List<int>();
            foreach (var kv in PeerCursors)
            {
                if (nowMs - kv.Value.UpdatedMs > CursorTtlMs)
                    expired.Add(kv.Key);
            }
            for (int i = 0; i < expired.Count; i++)
                PeerCursors.Remove(expired[i]);
        }
    }
}
