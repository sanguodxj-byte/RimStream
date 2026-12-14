using System.Net.Sockets;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.UI;

public static class RimStreamOverlay
{
    private static bool _collapsed;

    public static void OnGUI()
    {
        if (!Prefs.DevMode || !RimStreamMod.Settings.ShowOverlay) return;

        var pendingPeers = RimStreamSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        bool hasPending = pendingPeers.Count > 0;

        float width = _collapsed ? 150f : 290f;
        float height = _collapsed ? 28f : (hasPending ? 150f : 124f);
        var rect = new Rect(12f, 44f, width, height);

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
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            return;
        }

        float y = rect.y + 28f;
        float w = rect.width - 16f;
        float x = rect.x + 8f;

        if (RimStreamSession.IsHost && RimStreamSession.HostServer is { } server)
        {
            var s = server.Stats;
            DrawLine(x, ref y, w, "RimStream_HostingLine".Translate(server.Port, RimStreamSession.AuthenticatedPeerCount));
            DrawLine(x, ref y, w, "RimStream_TrafficHost".Translate(s.SendKBps.ToString("F1"), s.RecvKBps.ToString("F1")));
            if (hasPending)
            {
                if (Current.ProgramState == ProgramState.Playing)
                {
                    if (Widgets.ButtonText(new Rect(x, y + 2f, w, 22f), "RimStream_AllowJoin".Translate(pendingPeers.Count)))
                    {
                        foreach (int peerId in pendingPeers)
                        {
                            MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId);
                        }
                    }
                }
                else
                {
                    DrawLine(x, ref y, w, "RimStream_EnterSaveToAllow".Translate(pendingPeers.Count));
                }
            }
        }
        else if (RimStreamSession.IsMirrorClient && RimStreamSession.ClientConnection is { } client)
        {
            var s = client.Stats;
            DrawLine(x, ref y, w, BuildClientStatusText());
            DrawLine(x, ref y, w, "RimStream_TrafficClient".Translate(s.RecvKBps.ToString("F1"), s.SendKBps.ToString("F1")));
        }
        else
        {
            DrawLine(x, ref y, w, "RimStream_ReadyLine".Translate(RimStreamMod.Settings.Port));
            DrawLine(x, ref y, w, "RimStream_TargetLine".Translate(RimStreamMod.Settings.HostAddress, RimStreamMod.Settings.Port));
        }

        y = rect.yMax - 30f;
        float btnW = (w - 8f) / 3f;
        if (Widgets.ButtonText(new Rect(x, y, btnW, 24f), "RimStream_BtnStartHost".Translate()))
        {
            try
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = RimStreamMod.Settings.AutoApproveJoin;
                RimStreamSession.StartHost(RimStreamMod.Settings.Port, RimStreamMod.Settings.LoopbackOnly);
            }
            catch (Exception ex)
            {
                Messages.Message(Dialog_Multiplayer.FormatStartHostError(ex, RimStreamMod.Settings.Port), MessageTypeDefOf.RejectInput, historical: false);
                Log.Warning($"[RimStream] Failed to start host: {ex}");
            }
        }
        if (Widgets.ButtonText(new Rect(x + btnW + 4f, y, btnW, 24f), "RimStream_BtnJoin".Translate()))
        {
            try
            {
                RimStreamSession.StartClient(RimStreamMod.Settings.HostAddress, RimStreamMod.Settings.Port);
            }
            catch (Exception ex)
            {
                Messages.Message(Dialog_Multiplayer.FormatStartClientError(ex), MessageTypeDefOf.RejectInput, historical: false);
                Log.Warning($"[RimStream] Failed to join host: {ex}");
            }
        }
        if (Widgets.ButtonText(new Rect(x + (btnW + 4f) * 2f, y, btnW, 24f), "RimStream_BtnStop".Translate()))
        {
            RimStreamSession.StopAll();
        }

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.UpperLeft;
    }

    private static string BuildTitle()
    {
        if (RimStreamSession.IsHost) return "RimStream_TitleHost".Translate(RimStreamSession.HostPeerCount);
        if (RimStreamSession.IsMirrorClient)
        {
            return RimStreamSession.IsClientConnected
                ? "RimStream_TitleConnected".Translate()
                : "RimStream_TitleConnecting".Translate();
        }
        return "RimStream";
    }

    internal static string BuildClientStatusText()
    {
        if (MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            return "RimStream_StatusLoadingWorld".Translate();
        }

        if (MirrorWorldBootstrap.IsReceivingSnapshot)
        {
            int pct = Mathf.Clamp(Mathf.RoundToInt(MirrorWorldBootstrap.SnapshotProgress01 * 100f), 0, 100);
            return "RimStream_StatusSyncing".Translate(pct);
        }

        if (RimStreamSession.ClientHandshakePhase == ClientHandshakePhase.Rejected &&
            RimStreamSession.LastReject is { } rej)
        {
            return "RimStream_StatusRejected".Translate(LocalizeRejectReason(rej.Reason));
        }

        if (RimStreamSession.IsClientAuthenticated)
        {
            return MirrorWorldBootstrap.IsMirrorWorldReady
                ? "RimStream_StatusInWorld".Translate(RimStreamSession.ClientRttMs.ToString())
                : "RimStream_StatusWaitingWorld".Translate(RimStreamSession.ClientRttMs.ToString());
        }

        if (RimStreamSession.ClientHandshakePhase == ClientHandshakePhase.WaitingWelcome)
        {
            return "RimStream_StatusVerifying".Translate();
        }

        if (RimStreamSession.ClientHandshakePhase == ClientHandshakePhase.Connecting)
        {
            return "RimStream_StatusConnectingTarget".Translate(RimStreamSession.ClientTargetEndpoint);
        }

        return "RimStream_StatusDisconnected".Translate();
    }

    internal static string LocalizeSocketError(SocketError err) => err switch
    {
        SocketError.ConnectionRefused => "RimStream_NetErrRefused".Translate(),
        SocketError.TimedOut => "RimStream_NetErrTimeout".Translate(),
        SocketError.HostNotFound or SocketError.TryAgain => "RimStream_NetErrHostNotFound".Translate(),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => "RimStream_NetErrUnreachable".Translate(),
        _ => "RimStream_NetErrOther".Translate()
    };

    internal static string LocalizePhase(ClientHandshakePhase phase) => phase switch
    {
        ClientHandshakePhase.Connecting => "RimStream_PhaseConnecting".Translate(),
        ClientHandshakePhase.WaitingWelcome => "RimStream_PhaseWaitingWelcome".Translate(),
        ClientHandshakePhase.Authenticated => "RimStream_PhaseAuthenticated".Translate(),
        ClientHandshakePhase.Rejected => "RimStream_PhaseRejected".Translate(),
        _ => "RimStream_PhaseDisconnected".Translate()
    };

    internal static string LocalizeRejectReason(RejectReason reason) => reason switch
    {
        RejectReason.ProtocolVersionMismatch => "RimStream_RejectProtocolVersionMismatch".Translate(),
        RejectReason.GameVersionMismatch => "RimStream_RejectGameVersionMismatch".Translate(),
        RejectReason.ModListMismatch => "RimStream_RejectModListMismatch".Translate(),
        RejectReason.MalformedHandshake => "RimStream_RejectMalformedHandshake".Translate(),
        RejectReason.HandshakeTimeout => "RimStream_RejectHandshakeTimeout".Translate(),
        RejectReason.UnauthenticatedPacket => "RimStream_RejectUnauthenticatedPacket".Translate(),
        RejectReason.ServerBusy => "RimStream_RejectServerBusy".Translate(),
        RejectReason.HostStopping => "RimStream_RejectHostStopping".Translate(),
        RejectReason.DefDatabaseMismatch => "RimStream_RejectDefDatabaseMismatch".Translate(),
        _ => "RimStream_RejectNone".Translate()
    };

    private static void DrawLine(float x, ref float y, float w, string text)
    {
        Widgets.Label(new Rect(x, y, w, 18f), text);
        y += 18f;
    }
}
