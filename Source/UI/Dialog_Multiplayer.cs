using System.Globalization;
using System.Net;
using System.Net.Sockets;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

/// <summary>
/// Native RimWorld modal dialog opened from the Main Menu / Pause Menu "Multiplayer" button.
/// Provides Host/Join controls, real-time network diagnostics (RTT, throughput, snapshot progress,
/// Mod mismatch details), and Host peer management (Approve, Spectator toggle, Kick).
/// </summary>
public sealed class Dialog_Multiplayer : Window
{
    private string _playerName;
    private string _hostAddress;
    private string _portBuffer;
    private bool _advanced;
    private bool _loopbackOnly;
    private bool _autoApproveJoin;
    private string? _validationError;
    private Vector2 _peersScrollPos;

    public override Vector2 InitialSize => new(540f, 690f);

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

        _playerName = RimCoopSession.LocalPlayerName;
        _hostAddress = InitialJoinAddress(RimCoopMod.Settings.HostAddress);
        _portBuffer = RimCoopMod.Settings.Port.ToString(CultureInfo.InvariantCulture);
        _loopbackOnly = RimCoopMod.Settings.LoopbackOnly;
        _autoApproveJoin = RimCoopMod.Settings.AutoApproveJoin;
        _advanced = _loopbackOnly || RimCoopMod.Settings.Port != RimCoopSettings.DefaultPort;
    }

    public override void DoWindowContents(Rect inRect)
    {
        float bottomBarH = 44f;
        var contentRect = new Rect(inRect.x, inRect.y, inRect.width, inRect.height - bottomBarH);
        var list = new Listing_Standard();
        list.Begin(contentRect);

        // Header with quick links to In-Game Room Panel & AI Companion Console
        var headerRect = list.GetRect(30f);
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(headerRect.x, headerRect.y, headerRect.width - 196f, 30f), "RimCoop_DialogTitle".Translate());
        Text.Font = GameFont.Tiny;
        if (RimCoopMod.Settings.ShowPlayerListPanel &&
            Widgets.ButtonText(new Rect(headerRect.xMax - 190f, headerRect.y + 3f, 92f, 24f), "RimCoop_OpenRoomPanelShortBtn".Translate()))
        {
            RimCoopTabOverlay.OpenRoomPanel(forceEvenIfInactive: true);
        }
        if (Widgets.ButtonText(new Rect(headerRect.xMax - 92f, headerRect.y + 3f, 92f, 24f), "RimCoop_RoomBtnCompanion".Translate()))
        {
            Window_RimCoopCompanion.Open();
        }
        Text.Font = GameFont.Small;
        list.GapLine(6f);

        // Live status & diagnostics summary box
        DrawStatusSection(list);
        list.Gap(6f);

        // T7-08: Optional pause policy, startup ready wait, and disconnect wait controls
        DrawPausePolicySection(list);
        list.Gap(6f);

        // Reject / Mod mismatch diagnostics card (Client)
        if (RimCoopSession.LastReject is { } reject)
        {
            DrawRejectDiagnosticBox(list, reject);
            list.Gap(6f);
        }

        string editedPlayerName = list.TextEntryLabeled("RimCoop_PlayerName".Translate(), _playerName);
        if (!string.Equals(editedPlayerName, _playerName, StringComparison.Ordinal))
        {
            _playerName = editedPlayerName;
            RimCoopMod.Settings.PlayerName = editedPlayerName.Trim();
            RimCoopMod.Settings.Write();
            RimCoopSession.ClearLocalPlayerNameOverride();
            Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
        }
        _hostAddress = list.TextEntryLabeled("RimCoop_HostAddress".Translate(), _hostAddress);
        bool prevAutoApprove = _autoApproveJoin;
        list.CheckboxLabeled("RimCoop_AutoApproveJoin".Translate(), ref _autoApproveJoin);
        if (_autoApproveJoin != prevAutoApprove)
        {
            RimCoopMod.Settings.AutoApproveJoin = _autoApproveJoin;
            RimCoopMod.Settings.Write();
            if (RimCoopSession.IsHost)
            {
                MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
                if (_autoApproveJoin)
                {
                    MirrorWorldBootstrap.ApproveAllPendingPeers();
                }
            }
        }

        if (list.ButtonText((_advanced ? "RimCoop_HideAdvanced" : "RimCoop_ShowAdvanced").Translate()))
            _advanced = !_advanced;
        if (_advanced)
        {
            _portBuffer = list.TextEntryLabeled("RimCoop_Port".Translate(), _portBuffer);
            list.CheckboxLabeled("RimCoop_LoopbackOnly".Translate(), ref _loopbackOnly);
        }
        else if (_loopbackOnly || _portBuffer != RimCoopSettings.DefaultPort.ToString(CultureInfo.InvariantCulture))
        {
            list.Label("RimCoop_ReadyLine".Translate(_portBuffer) +
                (_loopbackOnly ? " · " + "RimCoop_LoopbackOnly".Translate().ToString() : string.Empty));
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
        var pendingPeers = RimCoopSession.IsHost
            ? MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot()
            : Array.Empty<int>();
        if (pendingPeers.Count > 0)
        {
            if (Current.ProgramState == ProgramState.Playing)
            {
                if (list.ButtonText("RimCoop_AllowJoin".Translate(pendingPeers.Count)))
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
                list.Label("RimCoop_EnterSaveToAllow".Translate(pendingPeers.Count));
                GUI.color = Color.white;
            }
            list.Gap(4f);
        }

        // Connected peer management list (when Hosting)
        if (RimCoopSession.IsHost)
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

        if (Widgets.ButtonText(new Rect(inRect.x, btnY, btnW, 34f), "RimCoop_BtnStartHost".Translate()))
        {
            if (TryValidatePort(out int port))
            {
                SaveInputs(_playerName, RimCoopMod.Settings.HostAddress, port, _loopbackOnly, _autoApproveJoin);
                try
                {
                    MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = _autoApproveJoin;
                    RimCoopSession.StartHost(port, _loopbackOnly);
                    _validationError = null;
                }
                catch (Exception ex)
                {
                    _validationError = FormatStartHostError(ex, port);
                    Log.Warning($"[RimCoop] Failed to start host: {ex}");
                }
            }
        }

        if (Widgets.ButtonText(new Rect(inRect.x + btnW + gap, btnY, btnW, 34f), "RimCoop_BtnJoin".Translate()))
        {
            if (TryValidateEndpoint(out string host, out int port))
            {
                _hostAddress = host;
                _portBuffer = port.ToString(CultureInfo.InvariantCulture);
                SaveInputs(_playerName, host, port, _loopbackOnly, _autoApproveJoin);
                try
                {
                    RimCoopSession.StartClient(host, port);
                    _validationError = null;
                }
                catch (Exception ex)
                {
                    _validationError = FormatStartClientError(ex);
                    Log.Warning($"[RimCoop] Failed to join host: {ex}");
                }
            }
        }

        bool canStop = RimCoopSession.Role != RimCoopRole.Off;
        GUI.color = canStop ? Color.white : new Color(0.65f, 0.65f, 0.65f, 0.7f);
        if (Widgets.ButtonText(new Rect(inRect.x + (btnW + gap) * 2f, btnY, btnW, 34f), "RimCoop_BtnStop".Translate()) && canStop)
        {
            RimCoopSession.StopAll();
        }
        GUI.color = Color.white;
    }

    private static void DrawStatusSection(Listing_Standard list)
    {
        if (RimCoopSession.IsHost && RimCoopSession.HostServer is { } server)
        {
            var s = server.Stats;
            list.Label("RimCoop_HostingLine".Translate(server.Port, RimCoopSession.AuthenticatedPeerCount));
            if (Current.ProgramState != ProgramState.Playing)
            {
                int waitingCount = MirrorWorldBootstrap.ApprovedWaitingPeerCount;
                GUI.color = ColorLibrary.Gold;
                Text.Font = GameFont.Tiny;
                list.Label(waitingCount > 0
                    ? "RimCoop_HostLoadSaveHint".Translate(server.Port, waitingCount)
                    : "RimCoop_HostEnterSaveHint".Translate(server.Port));
                GUI.color = Color.white;
            }
            Text.Font = GameFont.Tiny;
            list.Label("RimCoop_TrafficHost".Translate(s.SendKBps.ToString("F1", CultureInfo.InvariantCulture), s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture)));
            list.Label("RimCoop_DiagPackets".Translate(s.PacketsPerSec.ToString("F0", CultureInfo.InvariantCulture), s.RawKBps.ToString("F1", CultureInfo.InvariantCulture)));
            list.Label("RimCoop_DiagHostExtra".Translate(MirrorWorldBootstrap.PendingHostTransfers));
            var hostCompat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: true);
            if (hostCompat.MissingModCount > 0 || hostCompat.VersionMismatchModCount > 0 || hostCompat.RejectedWriteCount > 0)
            {
                GUI.color = ColorLibrary.Gold;
                var hcRect = list.GetRect(18f);
                Widgets.Label(hcRect, $"Compat peers: missing={hostCompat.MissingModCount}, versionDiff={hostCompat.VersionMismatchModCount}, rejectedWrites={hostCompat.RejectedWriteCount}, retries={hostCompat.CatalogRetryCount}");
                GUI.color = Color.white;
            }
            Text.Font = GameFont.Small;
        }
        else if (RimCoopSession.IsMirrorClient && RimCoopSession.ClientConnection is { } client)
        {
            var s = client.Stats;
            list.Label(RimCoopOverlay.BuildClientStatusText());
            if (!client.IsConnected &&
                RimCoopSession.ClientHandshakePhase == ClientHandshakePhase.Connecting &&
                client.LastConnectError != SocketError.Success)
            {
                GUI.color = ColorLibrary.Gold;
                Text.Font = GameFont.Tiny;
                list.Label(RimCoopOverlay.LocalizeSocketError(client.LastConnectError));
                GUI.color = Color.white;
            }
            if (MirrorWorldBootstrap.IsReceivingSnapshot)
            {
                float pct = Mathf.Clamp01(MirrorWorldBootstrap.SnapshotProgress01);
                var barRect = list.GetRect(20f);
                Widgets.FillableBar(barRect, pct);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(barRect, "RimCoop_SnapshotProgress".Translate(Mathf.RoundToInt(pct * 100f)));
                Text.Anchor = TextAnchor.UpperLeft;
                list.Gap(4f);
            }
            Text.Font = GameFont.Tiny;
            list.Label("RimCoop_TrafficClient".Translate(s.RecvKBps.ToString("F1", CultureInfo.InvariantCulture), s.SendKBps.ToString("F1", CultureInfo.InvariantCulture)));
            list.Label("RimCoop_DiagPackets".Translate(s.PacketsPerSec.ToString("F0", CultureInfo.InvariantCulture), s.RawKBps.ToString("F1", CultureInfo.InvariantCulture)));
            list.Label("RimCoop_DiagClientExtra".Translate(
                RimCoopSession.ClientRttMs.ToString(CultureInfo.InvariantCulture),
                RimCoopOverlay.LocalizePhase(RimCoopSession.ClientHandshakePhase)));
            var clientCompat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: false);
            int missingCount = Math.Max(clientCompat.MissingModCount, MirrorSurrogateDefRegistry.MissingModNames.Count);
            if (MirrorCompatibilityRegistry.IsClientCompatibilityActive || missingCount > 0 || clientCompat.VersionMismatchModCount > 0)
            {
                GUI.color = ColorLibrary.Gold;
                var sumRect = list.GetRect(18f);
                Widgets.Label(sumRect, "RimCoop_CompatDialogSummary".Translate(
                    missingCount,
                    clientCompat.VersionMismatchModCount,
                    clientCompat.ReadOnlyEntityCount,
                    clientCompat.VisualPlaceholderCount,
                    clientCompat.SanitizedPrunedItemCount));
                var advRect = list.GetRect(18f);
                Widgets.Label(advRect, "RimCoop_CompatInstallAdvice".Translate());
                GUI.color = Color.white;

                var tipLines = new List<string>(4);
                if (MirrorSurrogateDefRegistry.MissingModNames.Count > 0)
                    tipLines.Add("Missing: " + string.Join(", ", MirrorSurrogateDefRegistry.MissingModNames.Take(12)));
                var verMods = MirrorCompatibilityRegistry.GetClientVersionMismatchModNames();
                if (verMods.Count > 0)
                    tipLines.Add("Version mismatch: " + string.Join(", ", verMods.Take(12)));
                tipLines.Add($"Rejected writes: {clientCompat.RejectedWriteCount}, Catalog retries: {clientCompat.CatalogRetryCount}, Recoveries: {clientCompat.SinglePeerRecoveryCount} ({clientCompat.LastRecoveryOutcome})");
                string tip = string.Join("\n", tipLines);
                TooltipHandler.TipRegion(sumRect, tip);
                TooltipHandler.TipRegion(advRect, tip);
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
        string localizedReason = RimCoopOverlay.LocalizeRejectReason(reject.Reason);
        Widgets.Label(headerRect, "RimCoop_RejectDetailHeader".Translate(localizedReason));
        GUI.color = Color.white;

        var copyRect = new Rect(inner.xMax - 64f, inner.y, 64f, 18f);
        if (Widgets.ButtonText(copyRect, "RimCoop_BtnCopyDiag".Translate()))
        {
            GUIUtility.systemCopyBuffer = $"[RimCoop] {localizedReason}: {reject.Detail}";
            Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_DiagCopied".Translate(), MessageTypeDefOf.NeutralEvent, historical: false));
        }

        var detailRect = new Rect(inner.x, inner.y + 20f, inner.width, inner.height - 20f);
        Widgets.Label(detailRect, string.IsNullOrWhiteSpace(reject.Detail) ? localizedReason : reject.Detail);
        Text.Font = GameFont.Small;
    }

    private static readonly int[] DisconnectWaitChoices = { 0, 15, 30, 60, 120 };

    private static void DrawPausePolicySection(Listing_Standard list)
    {
        var snap = Sync.CoopPresenceManager.GetPauseSnapshot();
        var row = list.GetRect(22f);
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(row.x, row.y + 3f, 96f, 18f), "Time policy:");

        float bx = row.x + 98f;
        float bw = (row.width - 98f - 8f) / 3f;
        DrawPolicyButton(new Rect(bx, row.y, bw, 22f), Sync.CoopPausePolicy.FreeControl, "Free", snap.Policy);
        DrawPolicyButton(new Rect(bx + bw + 4f, row.y, bw, 22f), Sync.CoopPausePolicy.PausePriority, "Pause-1st", snap.Policy);
        DrawPolicyButton(new Rect(bx + (bw + 4f) * 2f, row.y, bw, 22f), Sync.CoopPausePolicy.CoopPause, "Co-op", snap.Policy);

        if (snap.Policy == Sync.CoopPausePolicy.CoopPause)
        {
            var optRow = list.GetRect(22f);
            bool waitStart = Sync.CoopPresenceManager.WaitForDesignatedOnStart;
            bool prevWait = waitStart;
            Widgets.CheckboxLabeled(new Rect(optRow.x, optRow.y, 190f, 22f), "Wait designated", ref waitStart);
            if (waitStart != prevWait)
                Sync.CoopPresenceManager.WaitForDesignatedOnStart = waitStart;

            Widgets.Label(new Rect(optRow.x + 198f, optRow.y + 3f, 98f, 18f), "DC wait:");
            int curTimeout = Sync.CoopPresenceManager.DisconnectWaitTimeoutSeconds;
            if (Widgets.ButtonText(new Rect(optRow.x + 252f, optRow.y, 56f, 20f), $"{curTimeout}s"))
            {
                int idx = Array.IndexOf(DisconnectWaitChoices, curTimeout);
                int next = DisconnectWaitChoices[(idx + 1) % DisconnectWaitChoices.Length];
                Sync.CoopPresenceManager.DisconnectWaitTimeoutSeconds = next;
            }

            if (RimCoopSession.IsHost && (snap.ActiveReasons != Sync.CoopPauseReason.None || snap.ActiveWaitPeerCount > 0))
            {
                if (Widgets.ButtonText(new Rect(optRow.xMax - 110f, optRow.y, 110f, 20f), "Release Waits"))
                    Sync.CoopPresenceManager.HostReleaseAllWaits();
            }
        }

        if (snap.Policy != Sync.CoopPausePolicy.FreeControl &&
            (snap.ActiveReasons != Sync.CoopPauseReason.None || snap.UnreadyMembers.Count > 0))
        {
            GUI.color = ColorLibrary.Gold;
            var reasonRect = list.GetRect(18f);
            Widgets.Label(reasonRect, string.IsNullOrEmpty(snap.ReasonSummary)
                ? Sync.CoopPresenceManager.FormatPauseReasons(snap.ActiveReasons)
                : snap.ReasonSummary);
            GUI.color = Color.white;
        }
        Text.Font = GameFont.Small;
    }

    private static void DrawPolicyButton(Rect rect, Sync.CoopPausePolicy target, string label, Sync.CoopPausePolicy current)
    {
        bool active = current == target;
        Color prev = GUI.color;
        if (active) GUI.color = ColorLibrary.Gold;
        if (Widgets.ButtonText(rect, active ? $"[{label}]" : label))
        {
            Sync.CoopPresenceManager.PausePolicy = target;
            if (target == Sync.CoopPausePolicy.FreeControl)
                Sync.CoopPresenceManager.HostReleaseAllWaits();
        }
        GUI.color = prev;
    }

    private void DrawHostPeersPanel(Rect rect)
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.10f, 0.12f, 0.15f, 0.7f), new Color(0.35f, 0.42f, 0.52f, 0.8f), 1);
        var inner = rect.ContractedBy(6f);

        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 18f), "RimCoop_PeersHeader".Translate(peers.Count));

        var listRect = new Rect(inner.x, inner.y + 20f, inner.width, inner.height - 20f);
        if (peers.Count == 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(listRect, "RimCoop_NoPeers".Translate());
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
            bool isWait = Sync.CoopPresenceManager.IsPeerDesignatedForWait(peer.PeerId);
            bool hasPauseHold = Sync.CoopPresenceManager.HasPlayerPauseHold(peer.PeerId);

            var labelRect = new Rect(rowRect.x + 2f, rowRect.y + 2f, rowRect.width - 208f, rowRect.height - 2f);
            Widgets.Label(labelRect, "RimCoop_PeerLine".Translate(peer.PeerId, peer.PlayerName, peer.LastRttMs));

            var waitRect = new Rect(rowRect.xMax - 202f, rowRect.y, 58f, rowRect.height);
            GUI.color = (isWait && !isSpec) ? ColorLibrary.Gold : (isSpec ? Color.gray : Color.white);
            if (Widgets.ButtonText(waitRect, isSpec ? "Skip" : (isWait ? "Wait*" : "Wait")) && !isSpec)
            {
                if (isWait || hasPauseHold)
                    Sync.CoopPresenceManager.HostReleasePeerWait(peer.PeerId);
                else
                    Sync.CoopPresenceManager.SetPeerDesignatedForWait(peer.PeerId, true, isSpectator: false);
                Sync.CoopPresenceManager.NotifyRosterChanged();
            }
            GUI.color = Color.white;

            var specRect = new Rect(rowRect.xMax - 140f, rowRect.y, 76f, rowRect.height);
            GUI.color = isSpec ? ColorLibrary.Gold : Color.white;
            if (Widgets.ButtonText(specRect, (isSpec ? "RimCoop_PeerSpectator" : "RimCoop_PeerControl").Translate()))
            {
                bool nextSpec = !isSpec;
                PeerPermissionManager.Shared.SetSpectatorMode(peer.PeerId, nextSpec);
                if (nextSpec)
                    Sync.CoopPresenceManager.SetPeerDesignatedForWait(peer.PeerId, false, isSpectator: true);
                Sync.CoopPresenceManager.NotifyRosterChanged();
            }
            GUI.color = Color.white;

            var kickRect = new Rect(rowRect.xMax - 60f, rowRect.y, 58f, rowRect.height);
            if (Widgets.ButtonText(kickRect, "RimCoop_BtnKick".Translate()))
            {
                RimCoopSession.KickPeer(peer.PeerId);
            }
        }
        Widgets.EndScrollView();
        Text.Font = GameFont.Small;
    }

    internal static string InitialJoinAddress(string? savedAddress)
    {
        string trimmed = string.IsNullOrWhiteSpace(savedAddress) ? string.Empty : savedAddress.Trim();
        // Command-line test defaults stay in settings; loopback is not useful as
        // a prefilled address that a novice might send to another player.
        return trimmed == "127.0.0.1" ? string.Empty : trimmed;
    }

    private static bool ValidPort(string text, out int port) =>
        int.TryParse(text.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535;

    private bool TryValidatePort(out int port)
    {
        if (ValidPort(_portBuffer, out port)) return true;
        _advanced = true;
        _validationError = "RimCoop_InvalidPort".Translate();
        return false;
    }

    // An explicit port in a pasted endpoint wins. Bare IPv6 never loses its last segment.
    internal static string? ParseEndpoint(string address, string fallback, out string host, out int port)
    {
        host = address.Trim();
        port = 0;
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return "RimCoop_InvalidHost";
        string portText = fallback;
        int colon = host.IndexOf(':');
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            if (end < 2 || !IPAddress.TryParse(host[1..end], out var ip) ||
                ip.AddressFamily != AddressFamily.InterNetworkV6) return "RimCoop_InvalidHost";
            if (end + 1 < host.Length)
            {
                if (host[end + 1] != ':') return "RimCoop_InvalidHost";
                portText = host[(end + 2)..];
            }
            host = host[1..end];
        }
        else if (colon >= 0 && colon == host.LastIndexOf(':'))
        {
            portText = host[(colon + 1)..];
            host = host[..colon];
        }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return "RimCoop_InvalidHost";
        return ValidPort(portText, out port) ? null : "RimCoop_InvalidPort";
    }

    private bool TryValidateEndpoint(out string host, out int port)
    {
        string? error = ParseEndpoint(_hostAddress, _portBuffer, out host, out port);
        if (error == null) return true;
        if (error == "RimCoop_InvalidPort") _advanced = true;
        _validationError = error.Translate();
        return false;
    }

    private static void SaveInputs(string playerName, string host, int port, bool loopbackOnly, bool autoApproveJoin)
    {
        RimCoopMod.Settings.PlayerName = (playerName ?? string.Empty).Trim();
        RimCoopMod.Settings.HostAddress = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        RimCoopMod.Settings.Port = port;
        RimCoopMod.Settings.LoopbackOnly = loopbackOnly;
        RimCoopMod.Settings.AutoApproveJoin = autoApproveJoin;
        RimCoopMod.Settings.Write();
        RimCoopSession.ClearLocalPlayerNameOverride();
        Sync.CoopPresenceManager.NotifyLocalPlayerNameChanged();
    }

    internal static string FormatStartHostError(Exception ex, int port)
    {
        if (ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return "RimCoop_ErrStartHostPortInUse".Translate(port);
        }
        return "RimCoop_ErrStartHostFailed".Translate(ex.Message);
    }

    internal static string FormatStartClientError(Exception ex)
    {
        return "RimCoop_ErrStartClientFailed".Translate(ex.Message);
    }
}
