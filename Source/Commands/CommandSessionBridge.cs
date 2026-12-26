using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Wires M1 RimCoopSession main-thread events to M4 Phase-1 (HostCommandRouter & ClientCommandOutbox)
/// and M4 Phase-2 (UniversalIntentRouter & NativeUniversalExecutors + CustomModSync).
/// Idempotent Initialize() is invoked once during mod startup (from MirrorClientPatches.ApplyAll).
/// </summary>
public static class CommandSessionBridge
{
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        NativeUniversalExecutors.InstallInto(UniversalIntentRouter.Shared);
        DeclarativeHudAndStaticSync.EnsureChannelsRegistered();
        PeerPossessionRegistry.EnsureChannelsRegistered();
        UniversalDirectMotionRelay.EnsureChannelsRegistered();
        UniversalDirectCombatAndJobRelay.EnsureChannelsRegistered();
        UniversalContainerMutationRelay.EnsureChannelsRegistered();
        Task3Session.Initialize();

        RimCoopSession.HostPeerAuthenticated += OnHostPeerAuthenticated;
        RimCoopSession.HostPeerDisconnected += OnHostPeerDisconnected;
        RimCoopSession.HostPacketReceived += OnHostPacketReceived;

        RimCoopSession.ClientAuthenticated += OnClientAuthenticated;
        RimCoopSession.ClientDisconnected += OnClientDisconnected;
        RimCoopSession.ClientPacketReceived += OnClientPacketReceived;
    }

    // Keep one sequence per connection across host camera changes.
    private static void BindPeer(int peerId)
    {
        long epoch = RimCoopSession.HostEpoch;
        if (!RimCoopSession.IsHost || epoch <= 0) return;
        if (UniversalIntentRouter.Shared.ActiveHostEpoch != epoch)
            UniversalIntentRouter.Shared.BindHostEpoch(epoch);
        if (HostCommandRouter.Shared.IsBound(peerId, epoch)) return;
        HostCommandRouter.Shared.OpenWithSession(peerId, epoch, authorized =>
            new ColonyOrderSession(epoch, null,
                () => authorized() && RimCoopSession.IsHost && RimCoopSession.HostEpoch == epoch && IsPeerAuthenticated(peerId),
                order => ExecuteOrder(peerId, order), ex => Log.Error(ex.ToString())));
    }

    private static OrderEffect ExecuteOrder(int peerId, ColonyOrder order)
    {
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId) ||
            Current.ProgramState != ProgramState.Playing || Current.Game is not { } game)
            return new(OrderStatus.NotAllowed);
        var map = EntityLookup.FindMap(order.MapId);
        if (map == null || map.Disposed) return new(OrderStatus.WrongMap);
        if (!MirrorInteractionGuard.CanPeerExecuteColonyOrderOnHost(peerId, map, order))
            return new(OrderStatus.NotAllowed);
        if (game.CurrentMap == map) return ColonyOrderAuthority.ApplyOnCurrentMap(game, map, order);
        using var context = RemoteActionContext.Enter(map, Array.Empty<object>());
        return context == null ? new(OrderStatus.Unavailable) : ColonyOrderAuthority.ApplyOnCurrentMap(game, map, order);
    }

    internal static event Action? SessionReset;

    internal static void ResetSession()
    {
        HostCommandRouter.Shared.CloseAll();
        ClientCommandOutbox.Shared.Reset();
        UniversalIntentRouter.Shared.ClearHostEpoch();
        UniversalIntentRouter.Shared.ResetClientSequence();
        ColonyStateSync.ResetSessionState();
        UniversalConfigDialogRelay.ResetSessionTracking();
        UniversalFilterRelay.ResetSessionTracking();
        GlobalAndDlcDialogSync.ResetSessionTracking();
        UniversalWindowSideEffectRelay.ResetSessionTracking();
        UniversalGizmoInteractionObserver.ResetSessionTracking();
        UniversalIntentPatches.ClearMirrorSelection();
        RemotePromptBridge.ClearPendingMenuGizmoOrigins();
        MirrorPartialStateGuard.ResetClientState();
        MirrorInteractionGuard.ResetClientState();
        UI.MirrorPlaceholderRenderer.ClearAll();
        MirrorCompatibilityRegistry.ResetAll();
        DeclarativeHudAndStaticSync.ResetSessionState();
        PeerPossessionRegistry.Shared.ResetSessionState();
        UniversalDirectMotionRelay.ResetSessionState();
        UniversalDirectCombatAndJobRelay.ResetSessionState();
        UniversalContainerMutationRelay.ResetSessionState();
        SessionReset?.Invoke();
    }

    internal static void SuspendClientForResume()
    {
        ClientCommandOutbox.Shared.Reset();
        UniversalIntentRouter.Shared.ResetClientSequence();
        ColonyStateSync.ResetSessionState();
        UniversalConfigDialogRelay.ResetSessionTracking();
        UniversalFilterRelay.ResetSessionTracking();
        GlobalAndDlcDialogSync.ResetSessionTracking();
        UniversalWindowSideEffectRelay.ResetSessionTracking();
        UniversalGizmoInteractionObserver.ResetSessionTracking();
        UniversalIntentPatches.ClearMirrorSelection();
        RemotePromptBridge.ClearPendingMenuGizmoOrigins();
        DeclarativeHudAndStaticSync.ResetSessionState();
        UniversalDirectMotionRelay.ResetSessionState();
        UniversalDirectCombatAndJobRelay.ResetSessionState();
        UniversalContainerMutationRelay.ResetSessionState();
        Task3Session.SuspendClientForResume();
    }

    private static bool IsPeerAuthenticated(int peerId)
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < peers.Count; i++)
            if (peers[i].PeerId == peerId) return true;
        return false;
    }

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        BindPeer(peer.PeerId);
        PeerPossessionRegistry.Shared.OnHostPeerAuthenticated(peer.PeerId);
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        HostCommandRouter.Shared.ClosePeer(peerId);
        ColonyStateSync.ForgetPeerTrades(peerId);
        WorldEventSync.OnPeerDisconnected(peerId);
        UniversalIntentRouter.Shared.OnPeerDisconnected(peerId);
        MirrorCompatibilityRegistry.ClearHostPeer(peerId);
        PeerPossessionRegistry.Shared.ReleasePeerOnHost(peerId);
        UniversalDirectMotionRelay.OnHostPeerDisconnected(peerId);
    }

    private static void OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet)
    {
        if (packet.Type == PacketType.CoopEvent)
        {
            CoopPresenceManager.HandleOnHost(peer, packet.Payload);
            return;
        }

        // Item 16: Enforce Host-side Control permission (Spectator/read-only peers cannot mutate world state)
        // Commands must receive a sequenced refusal and ACKs must keep draining
        // even when the host revoked control after the client sent the order.
        if (packet.Type is PacketType.ClientCommand or PacketType.CommandAck)
        {
            BindPeer(peer.PeerId);
            HostCommandRouter.Shared.HandlePacket(peer.PeerId, packet.Type, packet.Payload,
                static (id, kind, bytes) =>
                {
                    if (!RimCoopSession.TrySendToPeer(id, kind, bytes))
                        RimCoopSession.HostServer?.DisconnectPeer(id);
                });
            if (packet.Type == PacketType.ClientCommand)
            {
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                Task3Session.FlushHostIntentResults();
            }
            return;
        }
        if (packet.Type == PacketType.TradeExecuteRequest)
        {
            ColonyStateSync.HandleTradeExecuteOnHost(peer.PeerId, packet.Payload);
            return;
        }
        if (!PeerPermissionManager.Shared.CanControl(peer.PeerId))
            return;

        if (packet.Type == PacketType.TimeControlRequest)
        {
            ColonyStateSync.HandleTimeControlOnHost(peer.PeerId, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.ColonyStateAction)
        {
            ColonyStateSync.HandleColonyStateOnHost(peer.PeerId, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.WorldEventSync)
        {
            WorldEventSync.HandleOnHost(peer.PeerId, packet.Payload);
            return;
        }

        if (packet.Type is PacketType.FloatMenuInvoke or PacketType.GizmoInvoke or PacketType.DesignatorInvoke or PacketType.CustomModSync)
        {
            long epoch = RimCoopSession.HostEpoch;
            if (epoch > 0 && UniversalIntentRouter.Shared.ActiveHostEpoch != epoch)
                UniversalIntentRouter.Shared.BindHostEpoch(epoch);
            UniversalIntentRouter.Shared.HandleHostPacket(peer.PeerId, packet.Type, packet.Payload);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            Task3Session.FlushHostIntentResults();
            return;
        }

        if (packet.Type == PacketType.RemotePromptSync)
        {
            RemotePromptBridge.HandleOnHost(peer.PeerId, packet.Payload);
        }
    }

    private static void OnClientAuthenticated(WelcomePayload welcome)
    {
        UniversalIntentRouter.Shared.ResetClientSequence();
        ColonyStateSync.ResetSessionState();
        UniversalConfigDialogRelay.ResetSessionTracking();
        UniversalFilterRelay.ResetSessionTracking();
        GlobalAndDlcDialogSync.ResetSessionTracking();
        ClientCommandOutbox.Shared.BindTransport(
            welcome.HostEpoch,
            static (type, payload) =>
            {
                bool sent = RimCoopSession.TrySendToHost(type, payload);
                if (!sent && type == PacketType.CommandAck && RimCoopSession.IsClientAuthenticated)
                    RimCoopSession.ClientConnection?.Reconnect();
                return sent;
            });
    }

    private static void OnClientDisconnected(int generation)
    {
        UniversalIntentRouter.Shared.ResetClientSequence();
        ClientCommandOutbox.Shared.Reset();
        ColonyStateSync.ResetSessionState();
        UniversalConfigDialogRelay.ResetSessionTracking();
        UniversalFilterRelay.ResetSessionTracking();
        GlobalAndDlcDialogSync.ResetSessionTracking();
        UniversalWindowSideEffectRelay.ResetSessionTracking();
        UniversalGizmoInteractionObserver.ResetSessionTracking();
        UniversalIntentPatches.ClearMirrorSelection();
        RemotePromptBridge.ClearPendingMenuGizmoOrigins();
        if (!ShortDisconnectReplayService.Shared.HasResumableClientTicket)
        {
            MirrorPartialStateGuard.ResetClientState();
            MirrorInteractionGuard.ResetClientState();
            UI.MirrorPlaceholderRenderer.ClearAll();
            MirrorCompatibilityRegistry.ClearClientState();
        }
        DeclarativeHudAndStaticSync.ResetSessionState();
    }

    private static void OnClientPacketReceived(WelcomePayload welcome, IncomingPacket packet)
    {
        if (packet.Type == PacketType.CoopEvent)
        {
            CoopPresenceManager.HandleOnClient(welcome.HostEpoch, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.ColonyStateAction)
        {
            ColonyStateSync.HandleColonyStateOnClient(welcome.HostEpoch, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.WorldEventSync)
        {
            WorldEventSync.HandleOnClient(welcome.HostEpoch, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.CustomModSync)
        {
            UniversalIntentRouter.Shared.HandleClientPacket(welcome.HostEpoch, packet.Type, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.RemotePromptSync)
        {
            RemotePromptBridge.HandleOnClient(welcome.HostEpoch, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.TradeResult)
        {
            ColonyStateSync.HandleTradeResult(welcome.HostEpoch, packet.Payload);
            return;
        }

        if (packet.Type != PacketType.CommandReceipt)
            return;

        ClientCommandOutbox.Shared.HandlePacket(packet.Type, packet.Payload);
    }

    public static bool SendCustomModToHost(string channelId, byte[] data)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0) return false;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        return RimCoopSession.TrySendToHost(PacketType.CustomModSync, wire);
    }

    public static void SendCustomModToPeer(int peerId, long epoch, string channelId, byte[] data)
    {
        if (!RimCoopSession.IsHost || epoch <= 0 || epoch != RimCoopSession.HostEpoch || !MirrorWorldBootstrap.CanPublish(peerId))
            return;

        int seq = UniversalIntentRouter.Shared.NextHostCustomSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        RimCoopSession.TrySendToPeer(peerId, PacketType.CustomModSync, wire, dropIfFull: false);
    }

    public static void BroadcastCustomModToClients(string channelId, byte[] data)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        long epoch = RimCoopSession.HostEpoch;
        if (epoch <= 0) return;

        int seq = UniversalIntentRouter.Shared.NextHostCustomSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < peers.Count; i++)
        {
            if (MirrorWorldBootstrap.CanPublish(peers[i].PeerId))
                RimCoopSession.TrySendToPeer(peers[i].PeerId, PacketType.CustomModSync, wire, dropIfFull: false);
        }
    }
}
