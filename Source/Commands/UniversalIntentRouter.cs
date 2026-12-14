using RimStream.Net;

namespace RimStream.Commands;

public enum IntentDispatchOutcome : byte
{
    Executed = 0,
    DuplicateIgnored = 1,
    RejectedMalformed = 2,
    RejectedEpochMismatch = 3,
    RejectedNoHandler = 4
}

/// <summary>
/// Authoritative host-side & client-side router for M4 Phase-2 universal intent funnels
/// (FloatMenuInvoke, GizmoInvoke, DesignatorInvoke) and the thin CustomModSync (40) extension channel.
/// Enforces HostEpoch isolation and bounded per-peer sequence deduplication.
/// </summary>
public sealed class UniversalIntentRouter
{
    public const int DedupWindowPerPeer = 256;

    public static UniversalIntentRouter Shared { get; } = new();

    private sealed class PeerDedupState
    {
        private readonly HashSet<(PacketType, int)> _seen = new();
        private readonly Queue<(PacketType, int)> _order = new();

        public bool TryAccept(PacketType type, int sequence)
        {
            var key = (type, sequence);
            if (!_seen.Add(key)) return false;
            _order.Enqueue(key);
            while (_order.Count > DedupWindowPerPeer)
            {
                var oldest = _order.Dequeue();
                _seen.Remove(oldest);
            }
            return true;
        }
    }

    private readonly Dictionary<int, PeerDedupState> _peerDedup = new();
    private readonly Dictionary<string, Action<int, CustomModSyncPayload>> _customHostHandlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<CustomModSyncPayload>> _customClientHandlers = new(StringComparer.Ordinal);

    private long _activeHostEpoch;
    private int _clientSequence;
    private int _hostCustomSequence;

    public Action<int, FloatMenuInvokePayload>? FloatMenuExecutor { get; set; }
    public Action<int, GizmoInvokePayload>? GizmoExecutor { get; set; }
    public Action<int, DesignatorInvokePayload>? DesignatorExecutor { get; set; }

    public long ActiveHostEpoch => _activeHostEpoch;

    public void BindHostEpoch(long hostEpoch)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        _activeHostEpoch = hostEpoch;
        _peerDedup.Clear();
        RemotePromptManager.Shared.BindHostEpoch(hostEpoch);
    }

    public void ClearHostEpoch()
    {
        _activeHostEpoch = 0;
        _peerDedup.Clear();
        RemotePromptManager.Shared.ClearHostEpoch();
    }

    public void OnPeerDisconnected(int peerId)
    {
        _peerDedup.Remove(peerId);
        RemotePromptManager.Shared.OnPeerDisconnected(peerId);
    }

    public int CurrentClientSequence => _clientSequence;

    public int NextClientSequence()
    {
        _clientSequence = _clientSequence == int.MaxValue ? 1 : _clientSequence + 1;
        return _clientSequence;
    }

    public int NextHostCustomSequence()
    {
        int next = Interlocked.Increment(ref _hostCustomSequence);
        if (next <= 0)
        {
            Interlocked.CompareExchange(ref _hostCustomSequence, 1, next);
            next = Interlocked.Increment(ref _hostCustomSequence);
        }
        return next;
    }

    public void ResetClientSequence()
    {
        _clientSequence = 0;
    }

    /// <summary>
    /// Registers a host-side handler for a CustomModSync (40) channel (e.g., "vpe.psycast_tree").
    /// </summary>
    public void RegisterCustomModHostHandler(string channelId, Action<int, CustomModSyncPayload> handler)
    {
        if (string.IsNullOrWhiteSpace(channelId)) throw new ArgumentException("ChannelId required.", nameof(channelId));
        ArgumentNullException.ThrowIfNull(handler);
        _customHostHandlers[channelId] = handler;
    }

    /// <summary>
    /// Registers a mirror-client-side handler for a CustomModSync (40) channel broadcast from the host.
    /// </summary>
    public void RegisterCustomModClientHandler(string channelId, Action<CustomModSyncPayload> handler)
    {
        if (string.IsNullOrWhiteSpace(channelId)) throw new ArgumentException("ChannelId required.", nameof(channelId));
        ArgumentNullException.ThrowIfNull(handler);
        _customClientHandlers[channelId] = handler;
    }

    public IntentDispatchOutcome HandleHostPacket(int peerId, PacketType type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case PacketType.FloatMenuInvoke:
                if (!UniversalIntentProtocol.TryDecodeFloatMenu(payload, out var fm))
                    return IntentDispatchOutcome.RejectedMalformed;
                if (_activeHostEpoch <= 0 || fm.HostEpoch != _activeHostEpoch)
                    return IntentDispatchOutcome.RejectedEpochMismatch;
                if (!TryAcceptSequence(peerId, type, fm.Sequence))
                    return IntentDispatchOutcome.DuplicateIgnored;
                if (FloatMenuExecutor == null)
                    return IntentDispatchOutcome.RejectedNoHandler;
                FloatMenuExecutor(peerId, fm);
                return IntentDispatchOutcome.Executed;

            case PacketType.GizmoInvoke:
                if (!UniversalIntentProtocol.TryDecodeGizmo(payload, out var gz))
                    return IntentDispatchOutcome.RejectedMalformed;
                if (_activeHostEpoch <= 0 || gz.HostEpoch != _activeHostEpoch)
                    return IntentDispatchOutcome.RejectedEpochMismatch;
                if (!TryAcceptSequence(peerId, type, gz.Sequence))
                    return IntentDispatchOutcome.DuplicateIgnored;
                if (GizmoExecutor == null)
                    return IntentDispatchOutcome.RejectedNoHandler;
                GizmoExecutor(peerId, gz);
                return IntentDispatchOutcome.Executed;

            case PacketType.DesignatorInvoke:
                if (!UniversalIntentProtocol.TryDecodeDesignator(payload, out var ds))
                    return IntentDispatchOutcome.RejectedMalformed;
                if (_activeHostEpoch <= 0 || ds.HostEpoch != _activeHostEpoch)
                    return IntentDispatchOutcome.RejectedEpochMismatch;
                if (!TryAcceptSequence(peerId, type, ds.Sequence))
                    return IntentDispatchOutcome.DuplicateIgnored;
                if (DesignatorExecutor == null)
                    return IntentDispatchOutcome.RejectedNoHandler;
                DesignatorExecutor(peerId, ds);
                return IntentDispatchOutcome.Executed;

            case PacketType.CustomModSync:
                if (!UniversalIntentProtocol.TryDecodeCustomModSync(payload, out var cm))
                    return IntentDispatchOutcome.RejectedMalformed;
                if (_activeHostEpoch <= 0 || cm.HostEpoch != _activeHostEpoch)
                    return IntentDispatchOutcome.RejectedEpochMismatch;
                if (!TryAcceptSequence(peerId, type, cm.Sequence))
                    return IntentDispatchOutcome.DuplicateIgnored;
                if (!_customHostHandlers.TryGetValue(cm.ChannelId, out var handler))
                    return IntentDispatchOutcome.RejectedNoHandler;
                handler(peerId, cm);
                return IntentDispatchOutcome.Executed;

            default:
                return IntentDispatchOutcome.RejectedNoHandler;
        }
    }

    public IntentDispatchOutcome HandleClientPacket(long expectedHostEpoch, PacketType type, ReadOnlySpan<byte> payload)
    {
        if (type != PacketType.CustomModSync)
            return IntentDispatchOutcome.RejectedNoHandler;
        if (!UniversalIntentProtocol.TryDecodeCustomModSync(payload, out var cm))
            return IntentDispatchOutcome.RejectedMalformed;
        if (expectedHostEpoch <= 0 || cm.HostEpoch != expectedHostEpoch)
            return IntentDispatchOutcome.RejectedEpochMismatch;
        if (!_customClientHandlers.TryGetValue(cm.ChannelId, out var handler))
            return IntentDispatchOutcome.RejectedNoHandler;

        handler(cm);
        return IntentDispatchOutcome.Executed;
    }

    private bool TryAcceptSequence(int peerId, PacketType type, int sequence)
    {
        if (!_peerDedup.TryGetValue(peerId, out var state))
        {
            state = new PeerDedupState();
            _peerDedup[peerId] = state;
        }
        return state.TryAccept(type, sequence);
    }
}
