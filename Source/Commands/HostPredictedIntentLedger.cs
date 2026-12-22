using RimCoop.Net;

namespace RimCoop.Commands;

public enum IntentAdmission : byte { Execute = 1, Duplicate = 2, Superseded = 3 }

/// <summary>Per-peer, short-lived idempotency records. Does not execute or resend anything itself.</summary>
public sealed class HostPredictedIntentLedger
{
    private sealed class Peer
    {
        public readonly Dictionary<(PredictionScope Scope, PacketType Packet), long> HighWater = new();
        public readonly Dictionary<PredictionKey, (byte[]? Result, long ExpiresAt)> Results = new();
    }

    private readonly int _capacity;
    private readonly long _ttlMs;
    private readonly object _gate = new();
    private readonly Dictionary<int, Peer> _peers = new();

    public HostPredictedIntentLedger(int capacity = 256, long ttlMs = 30_000)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (ttlMs < 1_000) throw new ArgumentOutOfRangeException(nameof(ttlMs));
        _capacity = capacity;
        _ttlMs = ttlMs;
    }

    public IntentAdmission Admit(int peerId, PredictionKey key, long nowMs, out byte[]? cached)
    {
        cached = null;
        if (peerId <= 0) return IntentAdmission.Superseded;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerId, out var peer))
            {
                peer = new Peer();
                _peers.Add(peerId, peer);
            }
            var hwKey = (key.Scope, key.Packet);
            if (peer.HighWater.TryGetValue(hwKey, out long high) && key.OriginalSequence < high &&
                peer.Results.All(pair => pair.Key != key || pair.Value.ExpiresAt < nowMs))
                return IntentAdmission.Superseded;
            if (key.OriginalSequence < high && (!peer.Results.TryGetValue(key, out var current) ||
                current.ExpiresAt < nowMs || current.Result is null))
                return IntentAdmission.Superseded;
            if (peer.Results.TryGetValue(key, out var known))
            {
                if (known.ExpiresAt >= nowMs)
                {
                    cached = known.Result;
                    return IntentAdmission.Duplicate;
                }
                peer.Results.Remove(key);
            }
            if (peer.Results.Count(pair => pair.Value.ExpiresAt >= nowMs) >= _capacity) return IntentAdmission.Superseded;
            long deadline = nowMs > long.MaxValue - _ttlMs ? long.MaxValue : nowMs + _ttlMs;
            peer.Results[key] = (null, deadline);
            return IntentAdmission.Execute;
        }
    }

    public void Record(int peerId, PredictionKey key, byte[] result, long nowMs)
    {
        if (peerId <= 0 || result == null || nowMs < 0) return;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerId, out var peer))
            {
                if (_peers.Count >= 64) return;
                peer = new Peer();
                _peers[peerId] = peer;
            }
            else if (peer.Results.TryGetValue(key, out var existing) && existing.ExpiresAt < nowMs)
            {
                peer.Results.Remove(key);
            }
            var hwKey = (key.Scope, key.Packet);
            peer.HighWater[hwKey] = peer.HighWater.TryGetValue(hwKey, out long old) ? Math.Max(old, key.OriginalSequence) : key.OriginalSequence;
            long deadline = nowMs > long.MaxValue - _ttlMs ? long.MaxValue : nowMs + _ttlMs;
            peer.Results[key] = ((byte[])result.Clone(), deadline);
        }
    }

    public int Sweep(long nowMs)
    {
        int removed = 0;
        lock (_gate)
        {
            foreach (var peer in _peers.Values)
                foreach (var item in peer.Results.Where(pair => pair.Value.ExpiresAt < nowMs).ToArray())
                    removed += peer.Results.Remove(item.Key) ? 1 : 0;
        }
        return removed;
    }

    public void Reset(int peerId)
    {
        lock (_gate) _peers.Remove(peerId);
    }

    public void ResetAll()
    {
        lock (_gate) _peers.Clear();
    }
}
