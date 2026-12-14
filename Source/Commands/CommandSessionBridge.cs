using RimStream.Core;
using RimStream.Gameplay;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Wires M1 RimStreamSession main-thread events to M4 Phase-1 (HostCommandRouter & ClientCommandOutbox)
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

        RimStreamSession.HostPeerAuthenticated += OnHostPeerAuthenticated;
        RimStreamSession.HostPeerDisconnected += OnHostPeerDisconnected;
        RimStreamSession.HostPacketReceived += OnHostPacketReceived;

        RimStreamSession.ClientAuthenticated += OnClientAuthenticated;
        RimStreamSession.ClientDisconnected += OnClientDisconnected;
        RimStreamSession.ClientPacketReceived += OnClientPacketReceived;
    }

    // Keep one sequence per connection across host camera changes.
    private static void BindPeer(int peerId)
    {
        long epoch = RimStreamSession.HostEpoch;
        if (!RimStreamSession.IsHost || epoch <= 0) return;
        if (UniversalIntentRouter.Shared.ActiveHostEpoch != epoch)
            UniversalIntentRouter.Shared.BindHostEpoch(epoch);
        if (HostCommandRouter.Shared.IsBound(peerId, epoch)) return;
        HostCommandRouter.Shared.OpenWithSession(peerId, epoch, authorized =>
            new ColonyOrderSession(epoch, null,
                () => authorized() && RimStreamSession.IsHost && RimStreamSession.HostEpoch == epoch && IsPeerAuthenticated(peerId),
                order => ExecuteOrder(peerId, order), ex => Log.Error(ex.ToString())));
    }

    private static OrderEffect ExecuteOrder(int peerId, ColonyOrder order)
    {
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId) ||
            Current.ProgramState != ProgramState.Playing || Current.Game is not { } game)
            return new(OrderStatus.NotAllowed);
        var map = EntityLookup.FindMap(order.MapId);
        if (map == null || map.Disposed) return new(OrderStatus.WrongMap);
        if (game.CurrentMap == map) return ColonyOrderAuthority.ApplyOnCurrentMap(game, map, order);
        using var context = RemoteActionContext.Enter(map, Array.Empty<object>());
        return context == null ? new(OrderStatus.Unavailable) : ColonyOrderAuthority.ApplyOnCurrentMap(game, map, order);
    }

    internal static void ResetSession()
    {
        HostCommandRouter.Shared.CloseAll();
        ClientCommandOutbox.Shared.Reset();
        UniversalIntentRouter.Shared.ClearHostEpoch();
        UniversalIntentRouter.Shared.ResetClientSequence();
        ColonyStateSync.ResetTradeSession();
    }

    private static bool IsPeerAuthenticated(int peerId)
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < peers.Count; i++)
            if (peers[i].PeerId == peerId) return true;
        return false;
    }

    private static void OnHostPeerAuthenticated(AuthenticatedPeer peer)
    {
        BindPeer(peer.PeerId);
    }

    private static void OnHostPeerDisconnected(int peerId)
    {
        HostCommandRouter.Shared.ClosePeer(peerId);
        ColonyStateSync.ForgetPeerTrades(peerId);
        UniversalIntentRouter.Shared.OnPeerDisconnected(peerId);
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
                    if (!RimStreamSession.TrySendToPeer(id, kind, bytes))
                        RimStreamSession.HostServer?.DisconnectPeer(id);
                });
            if (packet.Type == PacketType.ClientCommand)
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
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
            long epoch = RimStreamSession.HostEpoch;
            if (epoch > 0 && UniversalIntentRouter.Shared.ActiveHostEpoch != epoch)
                UniversalIntentRouter.Shared.BindHostEpoch(epoch);
            UniversalIntentRouter.Shared.HandleHostPacket(peer.PeerId, packet.Type, packet.Payload);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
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
        ClientCommandOutbox.Shared.BindTransport(
            welcome.HostEpoch,
            static (type, payload) =>
            {
                bool sent = RimStreamSession.TrySendToHost(type, payload);
                if (!sent && type == PacketType.CommandAck && RimStreamSession.IsClientAuthenticated)
                    RimStreamSession.ClientConnection?.Reconnect();
                return sent;
            });
    }

    private static void OnClientDisconnected(int generation)
    {
        UniversalIntentRouter.Shared.ResetClientSequence();
        ClientCommandOutbox.Shared.Reset();
        ColonyStateSync.ResetTradeSession();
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

    public static void SendCustomModToHost(string channelId, byte[] data)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return;
        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        RimStreamSession.TrySendToHost(PacketType.CustomModSync, wire);
    }

    public static void SendCustomModToPeer(int peerId, long epoch, string channelId, byte[] data)
    {
        if (!RimStreamSession.IsHost || epoch <= 0 || !MirrorWorldBootstrap.CanPublish(peerId))
            return;

        int seq = UniversalIntentRouter.Shared.NextHostCustomSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        RimStreamSession.TrySendToPeer(peerId, PacketType.CustomModSync, wire, dropIfFull: false);
    }

    public static void BroadcastCustomModToClients(string channelId, byte[] data)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        int seq = UniversalIntentRouter.Shared.NextHostCustomSequence();
        byte[] wire = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(epoch, seq, channelId, data));
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        for (int i = 0; i < peers.Count; i++)
        {
            if (MirrorWorldBootstrap.CanPublish(peers[i].PeerId))
                RimStreamSession.TrySendToPeer(peers[i].PeerId, PacketType.CustomModSync, wire, dropIfFull: false);
        }
    }
}
