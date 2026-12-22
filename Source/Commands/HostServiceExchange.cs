namespace RimCoop.Commands;

/// <summary>Session-bound request tracking and delivery of asynchronous host results.</summary>
internal sealed class HostServiceExchange<T>(int maxRequests, long timeoutMs, Action<T> cancel,
    int maxReplies = 256) where T : class
{
    private readonly record struct Request(T Value, long Epoch, long Started);
    private readonly record struct Reply(int PeerId, long Epoch, byte[] Data);
    private readonly object gate = new();
    private readonly Dictionary<int, Request> pending = new();
    private readonly Queue<Reply> replies = new();
    private int sequence;

    // Zero means the caller must complete the request locally.
    internal int Begin(T value, long epoch, long now)
    {
        if (epoch <= 0) return 0;
        Expire(epoch, now);
        lock (gate)
        {
            if (pending.Count >= maxRequests) return 0;
            do { sequence = sequence == int.MaxValue ? 1 : sequence + 1; }
            while (pending.ContainsKey(sequence));
            pending.Add(sequence, new(value, epoch, now));
            return sequence;
        }
    }

    internal T? Take(int id, long epoch, long now)
    {
        Request request;
        lock (gate)
        {
            if (!pending.TryGetValue(id, out request) || request.Epoch != epoch) return null;
            pending.Remove(id);
        }
        if (now - request.Started < timeoutMs) return request.Value;
        cancel(request.Value);
        return null;
    }

    internal void Expire(long epoch, long now)
    {
        List<T>? cancelled = null;
        lock (gate)
        {
            foreach (var (id, request) in pending)
            {
                if (epoch == request.Epoch && now - request.Started < timeoutMs) continue;
                pending.Remove(id);
                (cancelled ??= new()).Add(request.Value);
            }
        }
        if (cancelled != null)
            foreach (var value in cancelled) cancel(value);
    }

    // May run on a worker thread. Ownership of the encoded data transfers to the queue.
    internal bool Enqueue(int peerId, long epoch, byte[] data)
    {
        if (epoch <= 0 || data.Length > UniversalIntentProtocol.MaxCustomPayloadBytes) return false;
        lock (gate)
        {
            if (replies.Count >= maxReplies) return false;
            replies.Enqueue(new(peerId, epoch, data));
            return true;
        }
    }

    // The network pump supplies the current host epoch, or zero when no longer hosting.
    internal void Drain(long hostEpoch, Action<int, long, byte[]> send)
    {
        for (int i = 0; i < maxReplies; i++)
        {
            Reply reply;
            lock (gate)
                if (!replies.TryDequeue(out reply)) return;
            if (reply.Epoch == hostEpoch) send(reply.PeerId, reply.Epoch, reply.Data);
        }
    }

    internal void Reset()
    {
        lock (gate) replies.Clear();
        Expire(0, 0);
    }
}
