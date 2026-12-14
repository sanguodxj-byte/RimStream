using RimStream.Gameplay;
using RimStream.Net;

namespace RimStream.Commands;

public enum OutboxOrderState
{
    InFlight,
    Resolved,
    OutcomeUnknown
}

public sealed class TrackedCommand
{
    public long Sequence { get; }
    public ColonyOrder Order { get; }
    public OutboxOrderState State { get; internal set; } = OutboxOrderState.InFlight;
    public OrderReceipt? LastReceipt { get; internal set; }

    public TrackedCommand(long sequence, ColonyOrder order)
    {
        Sequence = sequence;
        Order = order;
    }
}

/// <summary>
/// Mirror client command outbox. Allocates monotonic sequences per HostEpoch,
/// resends with the exact original sequence, emits cumulative CommandAck packets,
/// and marks unresolved commands OutcomeUnknown on disconnect or epoch change.
/// </summary>
public sealed class ClientCommandOutbox
{
    public const int MaxInFlight = ColonyOrderSession.MaxPendingReceipts; // 64

    public static ClientCommandOutbox Shared { get; } = new();

    private readonly Dictionary<long, TrackedCommand> _tracked = new();
    private Func<PacketType, byte[], bool>? _sendToHost;
    private readonly Queue<TrackedCommand> _history = new();
    public IReadOnlyCollection<TrackedCommand> RecentCommands => _history;
    private long _hostEpoch;
    private long _nextSequence = 1;
    private long _confirmedThrough;

    public long HostEpoch => _hostEpoch;
    public bool CanSend => _hostEpoch > 0 && _sendToHost != null;
    public long ConfirmedThrough => _confirmedThrough;
    public int InFlightCount => _tracked.Values.Count(o => o.State == OutboxOrderState.InFlight);
    public IReadOnlyDictionary<long, TrackedCommand> TrackedCommands => _tracked;

    /// <summary>
    /// Binds the outbox to a newly handshaked HostEpoch and transport send delegate.
    /// Any prior in-flight commands are marked OutcomeUnknown and never reissued automatically.
    /// </summary>
    public void BindSession(long hostEpoch, Action<PacketType, byte[]> sendToHost)
    {
        ArgumentNullException.ThrowIfNull(sendToHost);
        BindTransport(hostEpoch, (type, bytes) => { sendToHost(type, bytes); return true; });
    }

    public void BindTransport(long hostEpoch, Func<PacketType, byte[], bool> sendToHost)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        ArgumentNullException.ThrowIfNull(sendToHost);
        ArchiveSession();
        _hostEpoch = hostEpoch;
        _sendToHost = sendToHost;
        _nextSequence = 1;
        _confirmedThrough = 0;
    }

    /// <summary>
    /// Clears the active session binding on disconnect, stop, or map reset.
    /// </summary>
    public void Reset()
    {
        ArchiveSession();
        _hostEpoch = 0;
        _sendToHost = null;
        _nextSequence = 1;
        _confirmedThrough = 0;
    }

    public bool TrySend(ColonyOrder order, out long assignedSequence)
    {
        assignedSequence = 0;
        if (!CanSend || order == null || InFlightCount >= MaxInFlight) return false;

        long seq = _nextSequence;
        byte[] payload = CommandWireCodec.EncodeCommand(_hostEpoch, seq, order);
        // Stage before invoking the transport so synchronous loopback receipts work too.
        _tracked.Add(seq, new TrackedCommand(seq, order));
        bool sent = false;
        try
        {
            sent = _sendToHost!(PacketType.ClientCommand, payload);
            if (!sent) return false;
            _nextSequence++;
            assignedSequence = seq;
            return true;
        }
        finally
        {
            if (!sent) _tracked.Remove(seq);
        }
    }

    /// <summary>
    /// Resends an in-flight command using its exact original sequence number.
    /// </summary>
    public bool TryResend(long sequence)
    {
        if (!CanSend) return false;
        if (!_tracked.TryGetValue(sequence, out var entry) || entry.State != OutboxOrderState.InFlight)
            return false;

        byte[] payload = CommandWireCodec.EncodeCommand(_hostEpoch, entry.Sequence, entry.Order);
        return _sendToHost!(PacketType.ClientCommand, payload);
    }

    /// <summary>
    /// Handles an incoming CommandReceipt (31) packet from the host.
    /// </summary>
    public bool HandlePacket(PacketType type, ReadOnlySpan<byte> payload)
    {
        if (type != PacketType.CommandReceipt) return false;
        if (!CommandWireCodec.TryDecodeReceipt(payload, out var receipt)) return true;
        if (_hostEpoch == 0 || receipt.SessionEpoch != _hostEpoch) return true;

        if (receipt.Disposition is ReceiptDisposition.Closed or ReceiptDisposition.WrongEpoch)
        {
            Reset();
            return true;
        }

        if (receipt.Disposition == ReceiptDisposition.AwaitingAck)
        {
            if (_confirmedThrough > 0 && _sendToHost != null)
                _sendToHost(PacketType.CommandAck, CommandWireCodec.EncodeAck(_hostEpoch, _confirmedThrough));
            return true;
        }

        if (!_tracked.TryGetValue(receipt.Sequence, out var entry))
            return true;

        entry.LastReceipt = receipt;
        if (receipt.Disposition is ReceiptDisposition.Recorded or ReceiptDisposition.Replayed or ReceiptDisposition.Expired)
        {
            entry.State = OutboxOrderState.Resolved;
            long prev = _confirmedThrough;
            while (_tracked.TryGetValue(_confirmedThrough + 1, out var next) && next.State == OutboxOrderState.Resolved)
            {
                _tracked.Remove(++_confirmedThrough);
                Archive(next);
            }

            if (_confirmedThrough > prev && _sendToHost != null)
                _sendToHost(PacketType.CommandAck, CommandWireCodec.EncodeAck(_hostEpoch, _confirmedThrough));
        }

        return true;
    }

    private void Archive(TrackedCommand entry)
    {
        if (_history.Count >= MaxInFlight) _history.Dequeue();
        _history.Enqueue(entry);
    }

    private void ArchiveSession()
    {
        foreach (var entry in _tracked.Values)
        {
            if (entry.State == OutboxOrderState.InFlight)
                entry.State = OutboxOrderState.OutcomeUnknown;
            Archive(entry);
        }
        _tracked.Clear();
    }
}
