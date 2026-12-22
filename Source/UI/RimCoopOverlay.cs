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
    private static bool _collapsed;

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

        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { } server)
        {
            var s = server.Stats;
            DrawLine(x, ref y, w, "RimCoop_HostingLine".Translate(server.Port, RimCoopSession.AuthenticatedPeerCount));
            DrawLine(x, ref y, w, "RimCoop_TrafficHost".Translate(s.SendKBps.ToString("F1"), s.RecvKBps.ToString("F1")));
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
            DrawLine(x, ref y, w, BuildClientStatusText());
            DrawLine(x, ref y, w, "RimCoop_TrafficClient".Translate(s.RecvKBps.ToString("F1"), s.SendKBps.ToString("F1")));
        }
        else
        {
            DrawLine(x, ref y, w, "RimCoop_ReadyLine".Translate(RimCoopMod.Settings.Port));
            DrawLine(x, ref y, w, "RimCoop_TargetLine".Translate(RimCoopMod.Settings.HostAddress, RimCoopMod.Settings.Port));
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
                RimCoopSession.StartClient(RimCoopMod.Settings.HostAddress, RimCoopMod.Settings.Port);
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

    private static string BuildTitle()
    {
        if (RimCoopSession.IsHost) return "RimCoop_TitleHost".Translate(RimCoopSession.HostPeerCount);
        if (RimCoopSession.IsMirrorClient)
        {
            return RimCoopSession.IsClientConnected
                ? "RimCoop_TitleConnected".Translate()
                : "RimCoop_TitleConnecting".Translate();
        }
        return "RimCoop";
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
                ? "RimCoop_StatusInWorld".Translate(RimCoopSession.ClientRttMs.ToString())
                : "RimCoop_StatusWaitingWorld".Translate(RimCoopSession.ClientRttMs.ToString());
        }

        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.WaitingWelcome)
        {
            return "RimCoop_StatusVerifying".Translate();
        }

        if (RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Connecting)
        {
            return "RimCoop_StatusConnectingTarget".Translate(RimCoopSession.ClientTargetEndpoint);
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
        _ => "RimCoop_RejectNone".Translate()
    };

    private static void DrawLine(float x, ref float y, float w, string text)
    {
        Widgets.Label(new Rect(x, y, w, 18f), text);
        y += 18f;
    }
}
