using System.Net;
using System.Net.Sockets;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.UI;

/// <summary>
/// Native RimWorld modal dialog opened from the Main Menu / Pause Menu "Multiplayer" button.
/// Provides Host/Join controls, real-time network diagnostics (RTT, throughput, snapshot progress,
/// Mod mismatch details), and Host peer management (Approve, Spectator toggle, Kick).
/// </summary>
public sealed class Dialog_Multiplayer : Window
{
    private string _hostAddress;
    private string _portBuffer;
    private bool _advanced;
    private bool _loopbackOnly;
    private bool _autoApproveJoin;
    private string? _validationError;
    private Vector2 _peersScrollPos;

    public override Vector2 InitialSize => new(540f, 590f);

    internal static void Open()
    {
        if (!Find.WindowStack.IsOpen<Dialog_Multiplayer>())
            Find.WindowStack.Add(new Dialog_Multiplayer());
    }

    public Dialog_Multiplayer()
    {
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = true;
        closeOnClickedOutside = false;

        _hostAddress = string.IsNullOrWhiteSpace(RimStreamMod.Settings.HostAddress)
            ? "127.0.0.1"
            : RimStreamMod.Settings.HostAddress.Trim();
        _portBuffer = RimStreamMod.Settings.Port.ToString();
        _loopbackOnly = RimStreamMod.Settings.LoopbackOnly;
        _autoApproveJoin = RimStreamMod.Settings.AutoApproveJoin;
        _advanced = _loopbackOnly || RimStreamMod.Settings.Port != RimStreamSettings.DefaultPort;
    }

    public override void DoWindowContents(Rect inRect)
    {
        float bottomBarH = 44f;
        var contentRect = new Rect(inRect.x, inRect.y, inRect.width, inRect.height - bottomBarH);
        var list = new Listing_Standard();
        list.Begin(contentRect);

        // Header
        Text.Font = GameFont.Medium;
        list.Label("RimStream_DialogTitle".Translate());
        Text.Font = GameFont.Small;
        list.GapLine(6f);

        // Live status & diagnostics summary box
        DrawStatusSection(list);
        list.Gap(8f);

        // Reject / Mod mismatch diagnostics card (Client)
        if (RimStreamSession.LastReject is { } reject)
        {
            DrawRejectDiagnosticBox(list, reject);
            list.Gap(6f);
        }

        _hostAddress = list.TextEntryLabeled("RimStream_HostAddress".Translate(), _hostAddress);
        bool prevAutoApprove = _autoApproveJoin;
        list.CheckboxLabeled("RimStream_AutoApproveJoin".Translate(), ref _autoApproveJoin);
        if (_autoApproveJoin != prevAutoApprove)
        {
            RimStreamMod.Settings.AutoApproveJoin = _autoApproveJoin;
            RimStreamMod.Settings.Write();
            if (RimStreamSession.IsHost)
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
                if (_autoApproveJoin)
                {
                    MirrorWorldBootstrap.ApproveAllPendingPeers();
                }
            }
        }

        if (list.ButtonText((_advanced ? "RimStream_HideAdvanced" : "RimStream_ShowAdvanced").Translate()))
            _advanced = !_advanced;
        if (_advanced)
        {
            _portBuffer = list.TextEntryLabeled("RimStream_Port".Translate(), _portBuffer);
            list.CheckboxLabeled("RimStream_LoopbackOnly".Translate(), ref _loopbackOnly);
        }
        else if (_loopbackOnly || _portBuffer != RimStreamSettings.DefaultPort.ToString())
        {
            list.Label("RimStream_ReadyLine".Translate(_portBuffer) +
                (_loopbackOnly ? " · " + "RimStream_LoopbackOnly".Translate().ToString() : string.Empty));
        }

        if (!string.IsNullOrEmpty(_validationError))
        {
            GUI.color = ColorLibrary.RedReadable;
            Text.Font = GameFont.Tiny;
            list.Label(_validationError);
            Text.Font = GameFont.Small;
            GUI.color = Color.white;
        }
        else
        {
            list.Gap(6f);
        }

        // Pending peer approval (when Hosting)
        var pendingPeers = RimStreamSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        if (pendingPeers.Count > 0)
        {
            if (Current.ProgramState == ProgramState.Playing)
            {
                if (list.ButtonText("RimStream_AllowJoin".Translate(pendingPeers.Count)))
                {
                    foreach (int peerId in pendingPeers)
                    {
                        MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId);
                    }
                }
            }
            else
            {
                GUI.color = ColorLibrary.Gold;
                list.Label("RimStream_EnterSaveToAllow".Translate(pendingPeers.Count));
                GUI.color = Color.white;
            }
            list.Gap(4f);
        }

        // Connected peer management list (when Hosting)
        if (RimStreamSession.IsHost)
        {
            float remainingH = contentRect.height - list.CurHeight - 4f;
            if (remainingH >= 60f)
            {
                DrawHostPeersPanel(list.GetRect(remainingH));
            }
        }

        list.End();

        // Bottom action bar: Host | Join | Stop
        float btnY = inRect.yMax - 36f;
        float gap = 8f;
        float btnW = (inRect.width - gap * 2f) / 3f;

        if (Widgets.ButtonText(new Rect(inRect.x, btnY, btnW, 34f), "RimStream_BtnStartHost".Translate()))
        {
            if (TryValidatePort(out int port))
            {
                SaveInputs(RimStreamMod.Settings.HostAddress, port, _loopbackOnly, _autoApproveJoin);
                try
                {
                    MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
                    RimStreamSession.StartHost(port, _loopbackOnly);
                    _validationError = null;
                }
                catch (Exception ex)
                {
                    _validationError = FormatStartHostError(ex, port);
                    Log.Warning($"[RimStream] Failed to start host: {ex}");
                }
            }
        }

        if (Widgets.ButtonText(new Rect(inRect.x + btnW + gap, btnY, btnW, 34f), "RimStream_BtnJoin".Translate()))
        {
            if (TryValidateEndpoint(out string host, out int port))
            {
                _hostAddress = host;
                _portBuffer = port.ToString();
                SaveInputs(host, port, _loopbackOnly, _autoApproveJoin);
                try
                {
                    RimStreamSession.StartClient(host, port);
                    _validationError = null;
                }
                catch (Exception ex)
                {
                    _validationError = FormatStartClientError(ex);
                    Log.Warning($"[RimStream] Failed to join host: {ex}");
                }
            }
        }

        bool canStop = RimStreamSession.Role != RimStreamRole.Off;
        GUI.color = canStop ? Color.white : new Color(0.65f, 0.65f, 0.65f, 0.7f);
        if (Widgets.ButtonText(new Rect(inRect.x + (btnW + gap) * 2f, btnY, btnW, 34f), "RimStream_BtnStop".Translate()) && canStop)
        {
            RimStreamSession.StopAll();
        }
        GUI.color = Color.white;
    }

    private static void DrawStatusSection(Listing_Standard list)
    {
        if (RimStreamSession.IsHost && RimStreamSession.HostServer is { } server)
        {
            var s = server.Stats;
            list.Label("RimStream_HostingLine".Translate(server.Port, RimStreamSession.AuthenticatedPeerCount));
            if (Current.ProgramState != ProgramState.Playing)
            {
                int waitingCount = MirrorWorldBootstrap.ApprovedWaitingPeerCount;
                GUI.color = ColorLibrary.Gold;
                Text.Font = GameFont.Tiny;
                list.Label(waitingCount > 0
                    ? "RimStream_HostLoadSaveHint".Translate(server.Port, waitingCount)
                    : "RimStream_HostEnterSaveHint".Translate(server.Port));
                GUI.color = Color.white;
            }
            Text.Font = GameFont.Tiny;
            list.Label("RimStream_TrafficHost".Translate(s.SendKBps.ToString("F1"), s.RecvKBps.ToString("F1")));
            list.Label("RimStream_DiagPackets".Translate(s.PacketsPerSec.ToString("F0"), s.RawKBps.ToString("F1")));
            list.Label("RimStream_DiagHostExtra".Translate(MirrorWorldBootstrap.PendingHostTransfers));
            Text.Font = GameFont.Small;
        }
        else if (RimStreamSession.IsMirrorClient && RimStreamSession.ClientConnection is { } client)
        {
            var s = client.Stats;
            list.Label(RimStreamOverlay.BuildClientStatusText());
            if (!client.IsConnected &&
                RimStreamSession.ClientHandshakePhase == ClientHandshakePhase.Connecting &&
                client.LastConnectError != SocketError.Success)
            {
                GUI.color = ColorLibrary.Gold;
                Text.Font = GameFont.Tiny;
                list.Label(RimStreamOverlay.LocalizeSocketError(client.LastConnectError));
                GUI.color = Color.white;
            }
            if (MirrorWorldBootstrap.IsReceivingSnapshot)
            {
                float pct = Mathf.Clamp01(MirrorWorldBootstrap.SnapshotProgress01);
                var barRect = list.GetRect(20f);
                Widgets.FillableBar(barRect, pct);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(barRect, "RimStream_SnapshotProgress".Translate(Mathf.RoundToInt(pct * 100f)));
                Text.Anchor = TextAnchor.UpperLeft;
                list.Gap(4f);
            }
            Text.Font = GameFont.Tiny;
            list.Label("RimStream_TrafficClient".Translate(s.RecvKBps.ToString("F1"), s.SendKBps.ToString("F1")));
            list.Label("RimStream_DiagPackets".Translate(s.PacketsPerSec.ToString("F0"), s.RawKBps.ToString("F1")));
            list.Label("RimStream_DiagClientExtra".Translate(
                RimStreamSession.ClientRttMs,
                RimStreamOverlay.LocalizePhase(RimStreamSession.ClientHandshakePhase)));
            if (MirrorSurrogateDefRegistry.MissingModNames.Count > 0)
            {
                GUI.color = ColorLibrary.Gold;
                list.Label("RimStream_CompatMissingMods".Translate(MirrorSurrogateDefRegistry.MissingModNames.Count));
                GUI.color = Color.white;
            }
            Text.Font = GameFont.Small;
        }
    }

    private static void DrawRejectDiagnosticBox(Listing_Standard list, RejectPayload reject)
    {
        var box = list.GetRect(66f);
        Widgets.DrawBoxSolidWithOutline(box, new Color(0.28f, 0.08f, 0.08f, 0.7f), ColorLibrary.RedReadable, 1);

        var inner = box.ContractedBy(6f);
        Text.Font = GameFont.Tiny;
        var headerRect = new Rect(inner.x, inner.y, inner.width - 68f, 18f);
        GUI.color = ColorLibrary.RedReadable;
        string localizedReason = RimStreamOverlay.LocalizeRejectReason(reject.Reason);
        Widgets.Label(headerRect, "RimStream_RejectDetailHeader".Translate(localizedReason));
        GUI.color = Color.white;

        var copyRect = new Rect(inner.xMax - 64f, inner.y, 64f, 18f);
        if (Widgets.ButtonText(copyRect, "RimStream_BtnCopyDiag".Translate()))
        {
            GUIUtility.systemCopyBuffer = $"[RimStream] {localizedReason}: {reject.Detail}";
            Messages.Message("RimStream_DiagCopied".Translate(), MessageTypeDefOf.NeutralEvent, historical: false);
        }

        var detailRect = new Rect(inner.x, inner.y + 20f, inner.width, inner.height - 20f);
        Widgets.Label(detailRect, string.IsNullOrWhiteSpace(reject.Detail) ? localizedReason : reject.Detail);
        Text.Font = GameFont.Small;
    }

    private void DrawHostPeersPanel(Rect rect)
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.10f, 0.12f, 0.15f, 0.7f), new Color(0.35f, 0.42f, 0.52f, 0.8f), 1);
        var inner = rect.ContractedBy(6f);

        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 18f), "RimStream_PeersHeader".Translate(peers.Count));

        var listRect = new Rect(inner.x, inner.y + 20f, inner.width, inner.height - 20f);
        if (peers.Count == 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(listRect, "RimStream_NoPeers".Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            return;
        }

        float rowH = 26f;
        var viewRect = new Rect(0f, 0f, listRect.width - 16f, peers.Count * rowH);
        Widgets.BeginScrollView(listRect, ref _peersScrollPos, viewRect);
        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            var rowRect = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
            bool isSpec = PeerPermissionManager.Shared.IsSpectator(peer.PeerId);

            var labelRect = new Rect(rowRect.x + 2f, rowRect.y + 2f, rowRect.width - 146f, rowRect.height - 2f);
            Widgets.Label(labelRect, "RimStream_PeerLine".Translate(peer.PeerId, peer.PlayerName, peer.LastRttMs));

            var specRect = new Rect(rowRect.xMax - 140f, rowRect.y, 76f, rowRect.height);
            GUI.color = isSpec ? ColorLibrary.Gold : Color.white;
            if (Widgets.ButtonText(specRect, (isSpec ? "RimStream_PeerSpectator" : "RimStream_PeerControl").Translate()))
            {
                PeerPermissionManager.Shared.SetSpectatorMode(peer.PeerId, !isSpec);
                Sync.CoopPresenceManager.NotifyRosterChanged();
            }
            GUI.color = Color.white;

            var kickRect = new Rect(rowRect.xMax - 60f, rowRect.y, 58f, rowRect.height);
            if (Widgets.ButtonText(kickRect, "RimStream_BtnKick".Translate()))
            {
                RimStreamSession.KickPeer(peer.PeerId);
            }
        }
        Widgets.EndScrollView();
        Text.Font = GameFont.Small;
    }

    private static bool ValidPort(string text, out int port) =>
        int.TryParse(text.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535;

    private bool TryValidatePort(out int port)
    {
        if (ValidPort(_portBuffer, out port)) return true;
        _advanced = true;
        _validationError = "RimStream_InvalidPort".Translate();
        return false;
    }

    // An explicit port in a pasted endpoint wins. Bare IPv6 never loses its last segment.
    internal static string? ParseEndpoint(string address, string fallback, out string host, out int port)
    {
        host = address.Trim();
        port = 0;
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return "RimStream_InvalidHost";
        string portText = fallback;
        int colon = host.IndexOf(':');
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            if (end < 2 || !IPAddress.TryParse(host[1..end], out var ip) ||
                ip.AddressFamily != AddressFamily.InterNetworkV6) return "RimStream_InvalidHost";
            if (end + 1 < host.Length)
            {
                if (host[end + 1] != ':') return "RimStream_InvalidHost";
                portText = host[(end + 2)..];
            }
            host = host[1..end];
        }
        else if (colon >= 0 && colon == host.LastIndexOf(':'))
        {
            portText = host[(colon + 1)..];
            host = host[..colon];
        }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return "RimStream_InvalidHost";
        return ValidPort(portText, out port) ? null : "RimStream_InvalidPort";
    }

    private bool TryValidateEndpoint(out string host, out int port)
    {
        string? error = ParseEndpoint(_hostAddress, _portBuffer, out host, out port);
        if (error == null) return true;
        if (error == "RimStream_InvalidPort") _advanced = true;
        _validationError = error.Translate();
        return false;
    }

    private static void SaveInputs(string host, int port, bool loopbackOnly, bool autoApproveJoin)
    {
        RimStreamMod.Settings.HostAddress = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        RimStreamMod.Settings.Port = port;
        RimStreamMod.Settings.LoopbackOnly = loopbackOnly;
        RimStreamMod.Settings.AutoApproveJoin = autoApproveJoin;
        RimStreamMod.Settings.Write();
    }

    internal static string FormatStartHostError(Exception ex, int port)
    {
        if (ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return "RimStream_ErrStartHostPortInUse".Translate(port);
        }
        return "RimStream_ErrStartHostFailed".Translate(ex.Message);
    }

    internal static string FormatStartClientError(Exception ex)
    {
        return "RimStream_ErrStartClientFailed".Translate(ex.Message);
    }
}
