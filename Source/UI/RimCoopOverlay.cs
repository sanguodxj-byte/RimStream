using System.Globalization;
using System.Net.Sockets;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

public static class RimCoopOverlay
{
    private const long StatusCacheIntervalMs = 300;
    private static bool _collapsed;
    private static long _lastTitleRefreshMs;
    private static int _cachedTitleMode = -1;
    private static int _cachedTitlePeerCount = -1;
    private static bool _cachedTitleConnected;
    private static readonly GUIContent _cachedTitleContent = new();

    private static long _lastHostLinesRefreshMs;
    private static int _cachedHostPort = -1;
    private static int _cachedHostAuthPeers = -1;
    private static int _cachedHostSendTenths = -1;
    private static int _cachedHostRecvTenths = -1;
    private static readonly GUIContent _cachedHostLine1Content = new();
    private static readonly GUIContent _cachedHostLine2Content = new();

    private static long _lastClientLinesRefreshMs;
    private static int _cachedClientStateKey = -1;
    private static int _cachedClientSnapshotPct = -1;
    private static long _cachedClientRttMs = -1;
    private static int _cachedClientRecvTenths = -1;
    private static int _cachedClientSendTenths = -1;
    private static string _cachedClientEndpoint = string.Empty;
    private static readonly GUIContent _cachedClientLine1Content = new();
    private static readonly GUIContent _cachedClientLine2Content = new();

    private static int _cachedIdlePort = -1;
    private static string _cachedIdleHost = string.Empty;
    private static readonly GUIContent _cachedIdleLine1Content = new();
    private static readonly GUIContent _cachedIdleLine2Content = new();

    public static void OnGUI()
    {
        if (!Prefs.DevMode || !RimCoopMod.Settings.ShowOverlay) return;

        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        bool hasPending = pendingPeers.Count > 0;

        float width = _collapsed ? 150f : 290f;
        float height = _collapsed ? 28f : (hasPending ? 150f : 124f);
        var rect = new Rect(12f, 44f, width, height);

        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.08f, 0.1f, 0.14f, 0.86f), new Color(0.35f, 0.55f, 0.85f, 0.9f), 1);

        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;

        long nowMs = Environment.TickCount64;
        var headerRect = new Rect(rect.x + 8f, rect.y + 4f, rect.width - 42f, 20f);
        GUI.Label(headerRect, GetCachedTitleContent(nowMs), Text.CurFontStyle);

        var toggleRect = new Rect(rect.xMax - 28f, rect.y + 4f, 22f, 20f);
        if (Widgets.ButtonText(toggleRect, _collapsed ? "+" : "-"))
        {
            _collapsed = !_collapsed;
        }

        if (_collapsed)
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            return;
        }

        float y = rect.y + 28f;
        float w = rect.width - 16f;
        float x = rect.x + 8f;

        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { } server)
        {
            var s = server.Stats;
            int port = server.Port;
            int authPeers = RimCoopSession.AuthenticatedPeerCount;
            int sendTenths = (int)MathF.Round((float)(s.SendKBps * 10.0));
            int recvTenths = (int)MathF.Round((float)(s.RecvKBps * 10.0));
            if (port != _cachedHostPort || authPeers != _cachedHostAuthPeers)
            {
                _cachedHostPort = port;
                _cachedHostAuthPeers = authPeers;
                _cachedHostLine1Content.text = RimCoopSession.ActiveTransportMode == RimCoopTransportMode.Steam && !server.IsListeningTcp
                    ? "RimCoop_SteamHostingLine".Translate(authPeers)
                    : "RimCoop_HostingLine".Translate(port, authPeers);
            }
            if (_lastHostLinesRefreshMs == 0 ||
                (nowMs - _lastHostLinesRefreshMs >= StatusCacheIntervalMs &&
                 (sendTenths != _cachedHostSendTenths || recvTenths != _cachedHostRecvTenths)))
            {
                _lastHostLinesRefreshMs = nowMs;
                _cachedHostSendTenths = sendTenths;
                _cachedHostRecvTenths = recvTenths;
                _cachedHostLine2Content.text = "RimCoop_TrafficHost".Translate(
                    s.SendKBps.ToString("F1", CultureInfo.InvariantCulture),
                    s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture));
            }
            DrawLine(x, ref y, w, _cachedHostLine1Content);
            DrawLine(x, ref y, w, _cachedHostLine2Content);
            if (hasPending)
            {
                if (Current.ProgramState == ProgramState.Playing)
                {
                    if (Widgets.ButtonText(new Rect(x, y + 2f, w, 22f), "RimCoop_AllowJoin".Translate(pendingPeers.Count)))
                    {
                        foreach (int peerId in pendingPeers)
                        {
                            MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId);
                        }
                    }
                }
                else
                {
                    DrawLine(x, ref y, w, "RimCoop_EnterSaveToAllow".Translate(pendingPeers.Count));
                }
            }
        }
        else if (RimCoopSession.IsMirrorClient && RimCoopSession.ClientConnection is { } client)
        {
            var s = client.Stats;
            int recvTenths = (int)MathF.Round((float)(s.RecvKBps * 10.0));
            int sendTenths = (int)MathF.Round((float)(s.SendKBps * 10.0));
            long rttMs = RimCoopSession.ClientRttMs;
            int stateKey = ComputeClientStatusKey(out int snapshotPct, out string endpoint);
            bool statusChanged = stateKey != _cachedClientStateKey ||
                snapshotPct != _cachedClientSnapshotPct ||
                !string.Equals(endpoint, _cachedClientEndpoint, StringComparison.Ordinal);
            bool intervalElapsed = _lastClientLinesRefreshMs == 0 ||
                nowMs - _lastClientLinesRefreshMs >= StatusCacheIntervalMs;
            if (statusChanged || (intervalElapsed && rttMs != _cachedClientRttMs))
            {
                _cachedClientStateKey = stateKey;
                _cachedClientSnapshotPct = snapshotPct;
                _cachedClientEndpoint = endpoint;
                _cachedClientRttMs = rttMs;
                _cachedClientLine1Content.text = BuildClientStatusText();
            }
            if (intervalElapsed && (recvTenths != _cachedClientRecvTenths || sendTenths != _cachedClientSendTenths || _lastClientLinesRefreshMs == 0))
            {
                _cachedClientRecvTenths = recvTenths;
                _cachedClientSendTenths = sendTenths;
                _cachedClientLine2Content.text = "RimCoop_TrafficClient".Translate(
                    s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture),
                    s.SendKBps.ToString("F1", CultureInfo.InvariantCulture));
            }
            if (intervalElapsed)
                _lastClientLinesRefreshMs = nowMs;
            DrawLine(x, ref y, w, _cachedClientLine1Content);
            DrawLine(x, ref y, w, _cachedClientLine2Content);
        }
        else
        {
            int port = RimCoopMod.Settings.Port;
            string host = RimCoopMod.Settings.HostAddress ?? string.Empty;
            if (port != _cachedIdlePort)
            {
                _cachedIdlePort = port;
                _cachedIdleLine1Content.text = "RimCoop_ReadyLine".Translate(port);
                _cachedIdleLine2Content.text = "RimCoop_TargetLine".Translate(host, port);
                _cachedIdleHost = host;
            }
            else if (!string.Equals(host, _cachedIdleHost, StringComparison.Ordinal))
            {
                _cachedIdleHost = host;
                _cachedIdleLine2Content.text = "RimCoop_TargetLine".Translate(host, port);
            }
            DrawLine(x, ref y, w, _cachedIdleLine1Content);
            DrawLine(x, ref y, w, _cachedIdleLine2Content);
        }

        y = rect.yMax - 30f;
        float btnW = (w - 8f) / 3f;
        if (Widgets.ButtonText(new Rect(x, y, btnW, 24f), "RimCoop_BtnStartHost".Translate()))
        {
            try
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = RimCoopMod.Settings.AutoApproveJoin;
                RimCoopSession.StartHost(RimCoopMod.Settings.Port, RimCoopMod.Settings.LoopbackOnly);
            }
            catch (Exception ex)
            {
                Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message(Dialog_Multiplayer.FormatStartHostError(ex, RimCoopMod.Settings.Port), MessageTypeDefOf.RejectInput, historical: false));
                Log.Warning($"[RimCoop] Failed to start host: {ex}");
            }
        }
        if (Widgets.ButtonText(new Rect(x + btnW + 4f, y, btnW, 24f), "RimCoop_BtnJoin".Translate()))
        {
            try
            {
                RimCoopSession.StartClient(RimCoopMod.Settings.HostAddress ?? string.Empty, RimCoopMod.Settings.Port);
            }
            catch (Exception ex)
            {
                Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message(Dialog_Multiplayer.FormatStartClientError(ex), MessageTypeDefOf.RejectInput, historical: false));
                Log.Warning($"[RimCoop] Failed to join host: {ex}");
            }
        }
        if (Widgets.ButtonText(new Rect(x + (btnW + 4f) * 2f, y, btnW, 24f), "RimCoop_BtnStop".Translate()))
        {
            RimCoopSession.StopAll();
        }

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.UpperLeft;
    }

    private static GUIContent GetCachedTitleContent(long nowMs)
    {
        int mode = RimCoopSession.IsHost ? 1 : (RimCoopSession.IsMirrorClient ? 2 : 0);
        int peerCount = mode == 1 ? RimCoopSession.HostPeerCount : 0;
        bool connected = mode == 2 && RimCoopSession.IsClientConnected;
        if (mode != _cachedTitleMode ||
            (mode == 1 && peerCount != _cachedTitlePeerCount && nowMs - _lastTitleRefreshMs >= StatusCacheIntervalMs) ||
            (mode == 2 && connected != _cachedTitleConnected) ||
            _lastTitleRefreshMs == 0)
        {
            _lastTitleRefreshMs = nowMs;
            _cachedTitleMode = mode;
            _cachedTitlePeerCount = peerCount;
            _cachedTitleConnected = connected;
            _cachedTitleContent.text = BuildTitle();
        }
        return _cachedTitleContent;
    }

    private static int ComputeClientStatusKey(out int snapshotPct, out string endpoint)
    {
        snapshotPct = 0;
        endpoint = string.Empty;
        if (MirrorWorldBootstrap.IsMirrorWorldLoading)
            return 1;
        if (MirrorWorldBootstrap.IsReceivingSnapshot)
        {
            snapshotPct = Mathf.Clamp(Mathf.RoundToInt(MirrorWorldBootstrap.SnapshotProgress01 * 100f), 0, 100);
            return 2;
        }
        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Rejected &&
            RimCoopSession.LastReject is { } rej)
            return 100 + (int)rej.Reason;
        if (RimCoopSession.IsClientAuthenticated)
            return MirrorWorldBootstrap.IsMirrorWorldReady ? 3 : 4;
        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.WaitingWelcome)
            return 5;
        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Connecting)
        {
            endpoint = RimCoopSession.ClientTargetEndpoint ?? string.Empty;
            return 6;
        }
        return 0;
    }

    private static string BuildTitle()
    {
        if (RimCoopSession.IsHost) return "RimCoop_TitleHost".Translate(RimCoopSession.HostPeerCount);
        if (RimCoopSession.IsMirrorClient)
        {
            return RimCoopSession.IsClientConnected
                ? "RimCoop_TitleConnected".Translate()
                : "RimCoop_TitleConnecting".Translate();
        }
        return LanguageDatabase.activeLanguage != null && "RimCoop_TitleIdle".CanTranslate()
            ? "RimCoop_TitleIdle".Translate().ToString()
            : "RimCoop";
    }

    internal static string BuildClientStatusText()
    {
        if (MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            return "RimCoop_StatusLoadingWorld".Translate();
        }

        if (MirrorWorldBootstrap.IsReceivingSnapshot)
        {
            int pct = Mathf.Clamp(Mathf.RoundToInt(MirrorWorldBootstrap.SnapshotProgress01 * 100f), 0, 100);
            return "RimCoop_StatusSyncing".Translate(pct);
        }

        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Rejected &&
            RimCoopSession.LastReject is { } rej)
        {
            return "RimCoop_StatusRejected".Translate(LocalizeRejectReason(rej.Reason));
        }

        if (RimCoopSession.IsClientAuthenticated)
        {
            return MirrorWorldBootstrap.IsMirrorWorldReady
                ? "RimCoop_StatusInWorld".Translate(RimCoopSession.ClientRttMs.ToString(CultureInfo.InvariantCulture))
                : "RimCoop_StatusWaitingWorld".Translate(RimCoopSession.ClientRttMs.ToString(CultureInfo.InvariantCulture));
        }

        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.WaitingWelcome)
        {
            return "RimCoop_StatusVerifying".Translate();
        }

        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Connecting)
        {
            string target = RimCoopSession.ActiveTransportMode == RimCoopTransportMode.Steam &&
                            !string.IsNullOrWhiteSpace(RimCoopSession.LastSteamRoomLabel)
                ? RimCoopSession.LastSteamRoomLabel
                : RimCoopSession.ClientTargetEndpoint;
            return "RimCoop_StatusConnectingTarget".Translate(target);
        }

        return "RimCoop_StatusDisconnected".Translate();
    }

    internal static string LocalizeSocketError(SocketError err) => err switch
    {
        SocketError.ConnectionRefused => "RimCoop_NetErrRefused".Translate(),
        SocketError.TimedOut => "RimCoop_NetErrTimeout".Translate(),
        SocketError.HostNotFound or SocketError.TryAgain => "RimCoop_NetErrHostNotFound".Translate(),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => "RimCoop_NetErrUnreachable".Translate(),
        _ => "RimCoop_NetErrOther".Translate()
    };

    internal static string LocalizePhase(ClientHandshakePhase phase) => phase switch
    {
        ClientHandshakePhase.Connecting => "RimCoop_PhaseConnecting".Translate(),
        ClientHandshakePhase.WaitingWelcome => "RimCoop_PhaseWaitingWelcome".Translate(),
        ClientHandshakePhase.Authenticated => "RimCoop_PhaseAuthenticated".Translate(),
        ClientHandshakePhase.Rejected => "RimCoop_PhaseRejected".Translate(),
        _ => "RimCoop_PhaseDisconnected".Translate()
    };

    internal static string LocalizeRejectReason(RejectReason reason) => reason switch
    {
        RejectReason.ProtocolVersionMismatch => "RimCoop_RejectProtocolVersionMismatch".Translate(),
        RejectReason.GameVersionMismatch => "RimCoop_RejectGameVersionMismatch".Translate(),
        RejectReason.ModListMismatch => "RimCoop_RejectModListMismatch".Translate(),
        RejectReason.MalformedHandshake => "RimCoop_RejectMalformedHandshake".Translate(),
        RejectReason.HandshakeTimeout => "RimCoop_RejectHandshakeTimeout".Translate(),
        RejectReason.UnauthenticatedPacket => "RimCoop_RejectUnauthenticatedPacket".Translate(),
        RejectReason.ServerBusy => "RimCoop_RejectServerBusy".Translate(),
        RejectReason.HostStopping => "RimCoop_RejectHostStopping".Translate(),
        RejectReason.DefDatabaseMismatch => "RimCoop_RejectDefDatabaseMismatch".Translate(),
        RejectReason.InvalidPassword => "RimCoop_RejectInvalidPassword".Translate(),
        _ => "RimCoop_RejectNone".Translate()
    };

    private static void DrawLine(float x, ref float y, float w, string text)
    {
        Widgets.Label(new Rect(x, y, w, 18f), text);
        y += 18f;
    }

    private static void DrawLine(float x, ref float y, float w, GUIContent content)
    {
        GUI.Label(new Rect(x, y, w, 18f), content, Text.CurFontStyle);
        y += 18f;
    }
}
