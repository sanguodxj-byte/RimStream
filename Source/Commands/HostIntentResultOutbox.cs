namespace RimCoop.Commands;

/// <summary>Bounded Host result outbox, drained only after an authoritative publish pass.</summary>
public sealed class HostIntentResultOutbox
{
    private sealed record Pending(int PeerId, PredictionKey Key, byte[] Payload, long ExpiresAt)
    {
        public bool Recorded { get; set; }
    }
    private readonly List<Pending> _pending = new();
    private readonly int _capacity;
    private readonly long _ttlMs;

    public HostIntentResultOutbox(int capacity = 512, long ttlMs = 4000)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (ttlMs <= 0) throw new ArgumentOutOfRangeException(nameof(ttlMs));
        _capacity = capacity;
        _ttlMs = ttlMs;
    }

    public int Count { get { lock (_pending) return _pending.Count; } }

    public bool Enqueue(int peerId, PredictionKey key, byte[] payload, long nowMs)
    {
        if (peerId <= 0 || key.OriginalSequence <= 0 || key.Scope.HostEpoch <= 0 ||
            key.Scope.SnapshotId == Guid.Empty || payload == null || payload.Length == 0 || nowMs < 0) return false;
        lock (_pending)
        {
            if (_pending.Count >= _capacity) return false;
            long expires = nowMs > long.MaxValue - _ttlMs ? long.MaxValue : nowMs + _ttlMs;
            _pending.Add(new Pending(peerId, key, (byte[])payload.Clone(), expires));
            return true;
        }
    }

    public void Drain(int peerId, Func<PredictionKey, bool> isCurrentScope, Func<int, byte[], bool> send,
        Action<PredictionKey, byte[]> record, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(isCurrentScope);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(record);
        lock (_pending)
        {
            foreach (var pending in _pending.Where(pending => pending.PeerId == peerId).ToArray())
            {
                if (pending.ExpiresAt <= nowMs || !isCurrentScope(pending.Key))
                {
                    _pending.Remove(pending);
                    continue;
                }
                if (!pending.Recorded) record(pending.Key, pending.Payload);
                // Record known outcomes even when the transport backpressures. A retransmission
                // is only this receipt, never a replay of the original world-changing action.
                if (send(pending.PeerId, pending.Payload)) _pending.Remove(pending);
                else pending.Recorded = true;
            }
        }
    }

    public void Reset(int peerId)
    {
        lock (_pending) _pending.RemoveAll(item => item.PeerId == peerId);
    }

    public void ResetAll()
    {
        lock (_pending) _pending.Clear();
    }
}
