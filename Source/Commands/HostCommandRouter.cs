using RimStream.Gameplay;
using RimStream.Net;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Main-thread host router that binds each authorized mirror client peer to its own
/// ColonyOrderSession and dispatches ClientCommand (30) / CommandAck (32) packets.
/// </summary>
public sealed class HostCommandRouter
{
    public static HostCommandRouter Shared { get; } = new();

    private readonly Dictionary<int, PeerBinding> _bindings = new();

    private sealed class AuthFlag
    {
        public bool Authorized = true;
    }

    private sealed class PeerBinding
    {
        private readonly AuthFlag _authFlag;

        public long HostEpoch { get; }
        public ColonyOrderSession Session { get; }
        public bool Authorized
        {
            get => _authFlag.Authorized;
            set => _authFlag.Authorized = value;
        }

        public PeerBinding(long hostEpoch, ColonyOrderSession session, AuthFlag authFlag)
        {
            HostEpoch = hostEpoch;
            Session = session;
            _authFlag = authFlag;
        }
    }

    public int ActivePeerCount => _bindings.Count;

    internal bool IsBound(int peerId, long epoch) =>
        _bindings.TryGetValue(peerId, out var binding) && binding.HostEpoch == epoch && binding.Authorized;

    /// <summary>
    /// Opens a live RimWorld ColonyOrderSession on the Unity main thread for an admitted peer.
    /// </summary>
    public void OpenForLiveMap(int peerId, long hostEpoch, Map map, Func<bool> peerStillConnected)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(peerStillConnected);
        ClosePeer(peerId);

        var authFlag = new AuthFlag();
        var session = ColonyOrderAuthority.Open(
            hostEpoch,
            map,
            () => authFlag.Authorized && peerStillConnected());
        _bindings[peerId] = new PeerBinding(hostEpoch, session, authFlag);
    }

    /// <summary>
    /// Opens a peer binding using an explicit session factory (for offline/unit verification).
    /// </summary>
    public void OpenWithSession(int peerId, long hostEpoch, Func<Func<bool>, ColonyOrderSession> sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        ClosePeer(peerId);

        var authFlag = new AuthFlag();
        var session = sessionFactory(() => authFlag.Authorized);
        _bindings[peerId] = new PeerBinding(hostEpoch, session, authFlag);
    }

    /// <summary>
    /// Revokes and closes a single peer's command session without affecting other peers.
    /// </summary>
    public void ClosePeer(int peerId)
    {
        if (!_bindings.Remove(peerId, out var binding)) return;
        binding.Authorized = false;
        binding.Session.Close();
    }

    /// <summary>
    /// Closes all active peer sessions (e.g., when host stops, changes map, or resets epoch).
    /// </summary>
    public void CloseAll()
    {
        foreach (var binding in _bindings.Values)
        {
            binding.Authorized = false;
            binding.Session.Close();
        }
        _bindings.Clear();
    }

    /// <summary>
    /// Handles a ClientCommand (30) or CommandAck (32) packet on the game main thread.
    /// Returns true if the packet type belonged to the command router.
    /// </summary>
    public bool HandlePacket(
        int peerId,
        PacketType type,
        ReadOnlySpan<byte> payload,
        Action<int, PacketType, byte[]> sendToPeer)
    {
        ArgumentNullException.ThrowIfNull(sendToPeer);

        switch (type)
        {
            case PacketType.ClientCommand:
                if (!CommandWireCodec.TryDecodeCommand(payload, out var cmd))
                    return true;
                if (!_bindings.TryGetValue(peerId, out var binding) || !binding.Authorized)
                {
                    var closed = new OrderReceipt(cmd.HostEpoch, cmd.Sequence, ReceiptDisposition.Closed, new OrderEffect(OrderStatus.None));
                    sendToPeer(peerId, PacketType.CommandReceipt, CommandWireCodec.EncodeReceipt(closed));
                    return true;
                }
                var receipt = binding.Session.Submit(cmd.HostEpoch, cmd.Sequence, cmd.Order);
                sendToPeer(peerId, PacketType.CommandReceipt, CommandWireCodec.EncodeReceipt(receipt));
                if (receipt.Disposition == ReceiptDisposition.Closed)
                {
                    binding.Authorized = false;
                    _bindings.Remove(peerId);
                }
                return true;

            case PacketType.CommandAck:
                if (!CommandWireCodec.TryDecodeAck(payload, out var ack))
                    return true;
                if (_bindings.TryGetValue(peerId, out var ackBinding) && ackBinding.Authorized)
                    ackBinding.Session.Acknowledge(ack.HostEpoch, ack.ThroughSequence);
                return true;

            default:
                return false;
        }
    }
}
