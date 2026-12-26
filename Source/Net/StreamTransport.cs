using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace RimCoop.Net;

/// <summary>
/// High-resolution monotonic clock anchored to <see cref="Environment.TickCount64"/> at startup
/// using <see cref="Stopwatch.GetTimestamp"/> so RTT, immediate flushes, and frame timestamps are
/// immune to Windows' 15.625 ms TickCount64 timer quantization.
/// </summary>
public static class NetClock
{
    private static readonly long OriginTimestamp = Stopwatch.GetTimestamp();
    private static readonly long BaseTickCount64 = Environment.TickCount64;

    public static long NowMs => BaseTickCount64 + (long)Stopwatch.GetElapsedTime(OriginTimestamp).TotalMilliseconds;
    public static long Timestamp => Stopwatch.GetTimestamp();
    public static double ElapsedMs(long startTimestamp, long endTimestamp) =>
        Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalMilliseconds;
}

public sealed record IncomingPacket(int PeerId, PacketType Type, byte[] Payload, int WireBytes);

public sealed class NetStats
{
    private long _bytesSentWindow;
    private long _bytesRecvWindow;
    private long _rawBytesWindow;
    private long _packetsWindow;
    private long _totalRawSent;
    private long _totalWireSent;
    private long _totalRawRecv;
    private long _totalWireRecv;
    private long _sendFaults;
    private long _recvFaults;
    private long _lastTickMs = Environment.TickCount64;

    public double SendKBps { get; private set; }
    public double RecvKBps { get; private set; }
    public double RawKBps { get; private set; }
    public double PacketsPerSec { get; private set; }
    public long TotalRawBytesSent => Interlocked.Read(ref _totalRawSent);
    public long TotalWireBytesSent => Interlocked.Read(ref _totalWireSent);
    public long TotalRawBytesRecv => Interlocked.Read(ref _totalRawRecv);
    public long TotalWireBytesRecv => Interlocked.Read(ref _totalWireRecv);
    public long SendFaults => Interlocked.Read(ref _sendFaults);
    public long RecvFaults => Interlocked.Read(ref _recvFaults);

    public void RecordSendFault() => Interlocked.Increment(ref _sendFaults);
    public void RecordRecvFault() => Interlocked.Increment(ref _recvFaults);

    public void RecordSent(int rawBytes, int wireBytes)
    {
        Interlocked.Add(ref _rawBytesWindow, rawBytes);
        Interlocked.Add(ref _bytesSentWindow, wireBytes);
        Interlocked.Add(ref _totalRawSent, rawBytes);
        Interlocked.Add(ref _totalWireSent, wireBytes);
        Interlocked.Increment(ref _packetsWindow);
    }

    public void RecordRecv(int rawBytes, int wireBytes)
    {
        Interlocked.Add(ref _rawBytesWindow, rawBytes);
        Interlocked.Add(ref _bytesRecvWindow, wireBytes);
        Interlocked.Add(ref _totalRawRecv, rawBytes);
        Interlocked.Add(ref _totalWireRecv, wireBytes);
        Interlocked.Increment(ref _packetsWindow);
    }

    public void TickWindow()
    {
        long now = Environment.TickCount64;
        long elapsed = now - _lastTickMs;
        if (elapsed < 500) return;

        double sec = elapsed / 1000.0;
        long sent = Interlocked.Exchange(ref _bytesSentWindow, 0);
        long recv = Interlocked.Exchange(ref _bytesRecvWindow, 0);
        long raw = Interlocked.Exchange(ref _rawBytesWindow, 0);
        long packets = Interlocked.Exchange(ref _packetsWindow, 0);
        _lastTickMs = now;

        SendKBps = (sent / 1024.0) / sec;
        RecvKBps = (recv / 1024.0) / sec;
        RawKBps = (raw / 1024.0) / sec;
        PacketsPerSec = packets / sec;
    }
}

public readonly record struct StreamPeerQueueMetrics(
    int HighCount,
    int NormalCount,
    long HighQueuedRawBytes,
    long NormalQueuedRawBytes,
    long InFlightRawBytes,
    long TotalQueuedRawBytes,
    long TotalRawBytesEncoded,
    long TotalWireBytesEncoded,
    long HighFramesSent,
    long NormalFramesSent,
    long HighRejectedFull,
    long NormalDroppedFull,
    long NormalDroppedExpired,
    long HighMaxWaitMs,
    long NormalMaxWaitMs,
    int ConsecutiveHighServed,
    int InteractiveCount = 0,
    long InteractiveQueuedRawBytes = 0,
    long InteractiveFramesSent = 0,
    long InteractiveMaxWaitMs = 0);

public sealed class StreamPeer : IDisposable
{
    internal readonly record struct QueuedFrame(
        PacketType Type,
        byte[] Payload,
        long EnqueuedMs,
        long Sequence,
        bool IsNormal,
        bool IsInteractive = false);

    public const int InteractiveQueueCapacity = 128;
    public const int InteractiveBurstLimitBeforeHigh = 16;
    public const int HighQueueCapacity = 256;
    public const int NormalQueueSoftLimit = 32;
    public const int NormalQueueCapacity = 256;
    public const long MaxTotalQueuedRawBytes = 64L * 1024 * 1024;
    public const long MaxNormalQueuedRawBytes = 4L * 1024 * 1024;
    public const long MaxSnapshotStreamQueuedRawBytes = 8L * 1024 * 1024;
    public const int HighBurstLimitBeforeNormal = 8;
    public const long DefaultNormalMaxAgeMs = 1500;

    public int PeerId { get; }
    public ulong VerifiedSteamId { get; }
    private readonly TcpClient? _client;
    private readonly Stream _stream;
    private readonly Func<bool>? _isConnectedCheck;
    private readonly Queue<QueuedFrame> _interactiveQueue = new(InteractiveQueueCapacity);
    private readonly Queue<QueuedFrame> _highPriorityQueue = new(HighQueueCapacity);
    private readonly Queue<QueuedFrame> _normalQueue = new(NormalQueueSoftLimit);
    private readonly SemaphoreSlim? _sendSignal = new(0);
    private readonly object _sendGate = new();
    private bool _addingCompleted;
    private long _interactiveQueuedRawBytes;
    private long _highQueuedRawBytes;
    private long _normalQueuedRawBytes;
    private long _inFlightRawBytes;
    private long _totalRawBytesEncoded;
    private long _totalWireBytesEncoded;
    private long _interactiveFramesSent;
    private long _highFramesSent;
    private long _normalFramesSent;
    private long _highRejectedFull;
    private long _normalDroppedFull;
    private long _normalDroppedExpired;
    private long _interactiveMaxWaitMs;
    private long _highMaxWaitMs;
    private long _normalMaxWaitMs;
    private long _nextSequence;
    private int _consecutiveInteractiveServed;
    private int _consecutiveHighServed;

    internal int InteractiveBurstLimit { get; set; } = InteractiveBurstLimitBeforeHigh;
    internal int HighBurstLimit { get; set; } = HighBurstLimitBeforeNormal;
    internal long NormalMaxAgeMs { get; set; } = DefaultNormalMaxAgeMs;

    public long QueuedRawBytes
    {
        get { lock (_sendGate) return _interactiveQueuedRawBytes + _highQueuedRawBytes + _normalQueuedRawBytes + _inFlightRawBytes; }
    }

    internal bool CanStreamSnapshot => CanEnqueue(dropIfFull: true) &&
        QueuedRawBytes < MaxSnapshotStreamQueuedRawBytes;

    private readonly CancellationTokenSource _cts = new();
    private readonly Func<IncomingPacket, CancellationToken, ValueTask> _onPacket;
    private readonly Action<int> _onDisconnected;
    private readonly NetStats _stats;
    private readonly StatefulFrameCodec _codec = new();
    private int _disposed;
    private int _keepaliveAuthenticated;

    internal bool IsKeepaliveAuthenticated
    {
        get => Volatile.Read(ref _keepaliveAuthenticated) != 0;
        set => Volatile.Write(ref _keepaliveAuthenticated, value ? 1 : 0);
    }

    public bool IsConnected => _disposed == 0 && (_isConnectedCheck != null ? _isConnectedCheck() : (_client?.Connected ?? true));

    public StreamPeerQueueMetrics GetQueueMetrics()
    {
        lock (_sendGate)
        {
            long total = _interactiveQueuedRawBytes + _highQueuedRawBytes + _normalQueuedRawBytes + _inFlightRawBytes;
            return new StreamPeerQueueMetrics(
                HighCount: _highPriorityQueue.Count,
                NormalCount: _normalQueue.Count,
                HighQueuedRawBytes: _highQueuedRawBytes,
                NormalQueuedRawBytes: _normalQueuedRawBytes,
                InFlightRawBytes: _inFlightRawBytes,
                TotalQueuedRawBytes: total,
                TotalRawBytesEncoded: _totalRawBytesEncoded,
                TotalWireBytesEncoded: _totalWireBytesEncoded,
                HighFramesSent: _highFramesSent,
                NormalFramesSent: _normalFramesSent,
                HighRejectedFull: _highRejectedFull,
                NormalDroppedFull: _normalDroppedFull,
                NormalDroppedExpired: _normalDroppedExpired,
                HighMaxWaitMs: _highMaxWaitMs,
                NormalMaxWaitMs: _normalMaxWaitMs,
                ConsecutiveHighServed: _consecutiveHighServed,
                InteractiveCount: _interactiveQueue.Count,
                InteractiveQueuedRawBytes: _interactiveQueuedRawBytes,
                InteractiveFramesSent: _interactiveFramesSent,
                InteractiveMaxWaitMs: _interactiveMaxWaitMs);
        }
    }

    public StreamPeer(
        int peerId,
        TcpClient client,
        Action<IncomingPacket> onPacket,
        Action<int> onDisconnected,
        NetStats stats)
        : this(peerId, client, (packet, _) => { onPacket(packet); return ValueTask.CompletedTask; }, onDisconnected, stats) { }

    internal StreamPeer(int peerId, TcpClient client,
        Func<IncomingPacket, CancellationToken, ValueTask> onPacket, Action<int> onDisconnected, NetStats stats)
        : this(peerId, client, onPacket, onDisconnected, stats, startLoops: true) { }

    internal StreamPeer(int peerId, TcpClient client,
        Func<IncomingPacket, CancellationToken, ValueTask> onPacket, Action<int> onDisconnected, NetStats stats, bool startLoops)
    {
        PeerId = peerId;
        _client = client;
        _client.NoDelay = true;
        _client.SendBufferSize = 1024 * 1024;
        _client.ReceiveBufferSize = 1024 * 1024;
        _stream = client.GetStream();
        _onPacket = onPacket;
        _onDisconnected = onDisconnected;
        _stats = stats;

        if (startLoops)
        {
            Task.Run(SendLoopAsync);
            Task.Run(RecvLoopAsync);
        }
    }

    internal StreamPeer(
        int peerId,
        Stream stream,
        Func<bool>? isConnectedCheck,
        ulong verifiedSteamId,
        Func<IncomingPacket, CancellationToken, ValueTask> onPacket,
        Action<int> onDisconnected,
        NetStats stats,
        bool startLoops = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        PeerId = peerId;
        VerifiedSteamId = verifiedSteamId;
        _stream = stream;
        _isConnectedCheck = isConnectedCheck;
        _onPacket = onPacket;
        _onDisconnected = onDisconnected;
        _stats = stats;

        if (startLoops)
        {
            Task.Run(SendLoopAsync);
            Task.Run(RecvLoopAsync);
        }
    }

    public bool CanEnqueue(bool dropIfFull = false)
    {
        lock (_sendGate)
        {
            return CanEnqueueLocked(packetCount: 1, rawBytes: 0, dropIfFull, isInteractive: false);
        }
    }

    public bool CanEnqueue(int packetCount, long rawBytes, bool dropIfFull = false)
    {
        if (packetCount <= 0) return true;
        if (rawBytes < 0) return false;
        lock (_sendGate)
        {
            return CanEnqueueLocked(packetCount, rawBytes, dropIfFull, isInteractive: false);
        }
    }

    private bool CanEnqueueLocked(int packetCount, long rawBytes, bool dropIfFull, bool isInteractive)
    {
        if (Volatile.Read(ref _disposed) != 0 || _addingCompleted) return false;
        long totalQueued = _interactiveQueuedRawBytes + _highQueuedRawBytes + _normalQueuedRawBytes + _inFlightRawBytes;
        if (rawBytes > MaxTotalQueuedRawBytes - totalQueued) return false;
        if (dropIfFull)
        {
            if (_normalQueue.Count + packetCount > NormalQueueSoftLimit) return false;
            if (rawBytes > MaxNormalQueuedRawBytes - _normalQueuedRawBytes) return false;
            return true;
        }
        if (isInteractive)
            return _interactiveQueue.Count + packetCount <= InteractiveQueueCapacity;
        return _highPriorityQueue.Count + packetCount <= HighQueueCapacity;
    }

    public void CloseAfterFlush()
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _addingCompleted = true;
            try { _sendSignal?.Release(); } catch { }
        }
    }

    public bool TryEnqueue(PacketType type, ReadOnlySpan<byte> rawPayload, bool dropIfFull = false)
        => TryEnqueueAt(type, rawPayload, NetClock.NowMs, dropIfFull);

    internal bool TryEnqueueAt(PacketType type, ReadOnlySpan<byte> rawPayload, long nowMs, bool dropIfFull = false)
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _addingCompleted) return false;
            bool isInteractive = !dropIfFull && PacketDescriptor.IsInteractiveOrControl(type);
            if (isInteractive &&
                type is PacketType.Ping or PacketType.Pong &&
                _interactiveQueue.Count >= InteractiveQueueCapacity - 8)
            {
                return false;
            }
            if (!CanEnqueueLocked(packetCount: 1, rawPayload.Length, dropIfFull, isInteractive))
            {
                if (dropIfFull) _normalDroppedFull++;
                else _highRejectedFull++;
                return false;
            }
            try
            {
                // Enqueue raw payloads into separate priority queues and perform stateful chained-LZ4
                // encoding strictly inside SendLoopAsync right before WriteAsync, so interactive/control
                // and high-priority packets preempt bulk substates & normal refreshes without breaking LZ4 dictionary order.
                byte[] payload = rawPayload.ToArray();
                var frame = new QueuedFrame(type, payload, nowMs, ++_nextSequence, IsNormal: dropIfFull, IsInteractive: isInteractive);
                if (dropIfFull)
                {
                    _normalQueue.Enqueue(frame);
                    _normalQueuedRawBytes += payload.Length;
                }
                else if (isInteractive)
                {
                    _interactiveQueue.Enqueue(frame);
                    _interactiveQueuedRawBytes += payload.Length;
                }
                else
                {
                    _highPriorityQueue.Enqueue(frame);
                    _highQueuedRawBytes += payload.Length;
                }
                _sendSignal?.Release();
                return true;
            }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Exception ex)
            {
                _stats.RecordSendFault();
                Trace.TraceWarning("[RimCoop.Net] Peer {0} enqueue fault on {1}: {2}", PeerId, type, ex.Message);
                return false;
            }
        }
    }

    internal bool TryDequeueNextFrame(long nowMs, out QueuedFrame frame)
    {
        lock (_sendGate)
        {
            long maxAge = NormalMaxAgeMs;
            int interactiveBurstLimit = Math.Max(1, InteractiveBurstLimit);
            int burstLimit = Math.Max(1, HighBurstLimit);

            bool hasInteractive = _interactiveQueue.Count > 0;
            bool hasHigh = _highPriorityQueue.Count > 0;
            bool hasNormal = _normalQueue.Count > 0;

            // Interactive/control priority lane: preempt bulk state & normal queues up to InteractiveBurstLimit
            // consecutive frames so player commands, receipts, prompts, and Ping/Pong never stall behind
            // multi-hundred-KB/MB MapSubstateScribe / WorldSnapshotChunk bursts over Steam Relay.
            if (hasInteractive && ((!hasHigh && !hasNormal) || _consecutiveInteractiveServed < interactiveBurstLimit))
            {
                frame = _interactiveQueue.Dequeue();
                _interactiveQueuedRawBytes -= frame.Payload.Length;
                if (_interactiveQueuedRawBytes < 0) _interactiveQueuedRawBytes = 0;
                _consecutiveInteractiveServed = (hasHigh || hasNormal) ? _consecutiveInteractiveServed + 1 : 0;
                RecordDequeueWaitLocked(frame, nowMs);
                _inFlightRawBytes += frame.Payload.Length;
                return true;
            }
            _consecutiveInteractiveServed = 0;

            // Fairness: after serving HighBurstLimit consecutive high-priority frames, give one
            // non-expired normal frame a turn so sustained reliable bursts cannot starve poses/visuals.
            if (hasNormal && (!hasHigh || _consecutiveHighServed >= burstLimit))
            {
                if (TryDequeueFreshNormalLocked(nowMs, maxAge, out frame))
                {
                    _consecutiveHighServed = 0;
                    RecordDequeueWaitLocked(frame, nowMs);
                    _inFlightRawBytes += frame.Payload.Length;
                    return true;
                }
                // All pending normal frames were expired and evicted; reset burst counter and fall through to high.
                _consecutiveHighServed = 0;
            }

            if (hasHigh)
            {
                frame = _highPriorityQueue.Dequeue();
                _highQueuedRawBytes -= frame.Payload.Length;
                if (_highQueuedRawBytes < 0) _highQueuedRawBytes = 0;
                _consecutiveHighServed = _normalQueue.Count > 0 ? _consecutiveHighServed + 1 : 0;
                RecordDequeueWaitLocked(frame, nowMs);
                _inFlightRawBytes += frame.Payload.Length;
                return true;
            }

            if (hasInteractive)
            {
                frame = _interactiveQueue.Dequeue();
                _interactiveQueuedRawBytes -= frame.Payload.Length;
                if (_interactiveQueuedRawBytes < 0) _interactiveQueuedRawBytes = 0;
                RecordDequeueWaitLocked(frame, nowMs);
                _inFlightRawBytes += frame.Payload.Length;
                return true;
            }

            frame = default;
            return false;
        }
    }

    private bool TryDequeueFreshNormalLocked(long nowMs, long maxAgeMs, out QueuedFrame frame)
    {
        while (_normalQueue.Count > 0)
        {
            var candidate = _normalQueue.Dequeue();
            _normalQueuedRawBytes -= candidate.Payload.Length;
            if (_normalQueuedRawBytes < 0) _normalQueuedRawBytes = 0;

            long ageMs = nowMs - candidate.EnqueuedMs;
            if (maxAgeMs > 0 && ageMs > maxAgeMs)
            {
                _normalDroppedExpired++;
                if (ageMs > _normalMaxWaitMs) _normalMaxWaitMs = ageMs;
                continue;
            }

            frame = candidate;
            return true;
        }

        frame = default;
        return false;
    }

    private void RecordDequeueWaitLocked(in QueuedFrame frame, long nowMs)
    {
        long waitMs = Math.Max(0, nowMs - frame.EnqueuedMs);
        if (frame.IsNormal)
        {
            if (waitMs > _normalMaxWaitMs) _normalMaxWaitMs = waitMs;
        }
        else if (frame.IsInteractive)
        {
            if (waitMs > _interactiveMaxWaitMs) _interactiveMaxWaitMs = waitMs;
        }
        else
        {
            if (waitMs > _highMaxWaitMs) _highMaxWaitMs = waitMs;
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                while (TryDequeueNextFrame(NetClock.NowMs, out var item))
                {
                    int rawLen = item.Payload.Length;
                    int wireBytes = 0;
                    try
                    {
                        byte[] wire = _codec.Encode(item.Type, item.Payload, out wireBytes);
                        await _stream.WriteAsync(wire, _cts.Token).ConfigureAwait(false);
                        lock (_sendGate)
                        {
                            _totalRawBytesEncoded += rawLen;
                            _totalWireBytesEncoded += wireBytes;
                            if (item.IsNormal) _normalFramesSent++;
                            else if (item.IsInteractive)
                            {
                                _interactiveFramesSent++;
                                _highFramesSent++;
                            }
                            else _highFramesSent++;
                        }
                        _stats.RecordSent(rawLen, wireBytes);
                    }
                    finally
                    {
                        lock (_sendGate)
                        {
                            _inFlightRawBytes -= rawLen;
                            if (_inFlightRawBytes < 0) _inFlightRawBytes = 0;
                        }
                    }
                }

                bool drained;
                lock (_sendGate)
                {
                    drained = _addingCompleted && _interactiveQueue.Count == 0 && _highPriorityQueue.Count == 0 && _normalQueue.Count == 0;
                }
                if (drained) break;

                if (_sendSignal != null)
                {
                    try { await _sendSignal.WaitAsync(_cts.Token).ConfigureAwait(false); }
                    catch (ObjectDisposedException) when (_cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) { break; }
                }
                else
                    await Task.Delay(1, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _stats.RecordSendFault();
            Trace.TraceWarning("[RimCoop.Net] Peer {0} SendLoop terminated on fault: {1}: {2}", PeerId, ex.GetType().Name, ex.Message);
        }
        finally
        {
            Dispose();
        }
    }

    private async Task RecvLoopAsync()
    {
        byte[] header = new byte[FrameCodec.HeaderSize];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (!await ReadExactAsync(_stream, header, _cts.Token).ConfigureAwait(false))
                    break;

                int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                var type = (PacketType)header[4];
                byte flags = header[5];

                if (bodyLen < 0 || bodyLen > FrameCodec.MaxRawPayloadBytes + 64)
                    break;

                byte[] payload;
                if (bodyLen == 0)
                {
                    payload = Array.Empty<byte>();
                }
                else
                {
                    byte[] rentedBody = ArrayPool<byte>.Shared.Rent(bodyLen);
                    try
                    {
                        if (!await ReadExactAsync(_stream, rentedBody, bodyLen, _cts.Token).ConfigureAwait(false))
                            break;
                        payload = _codec.DecodeBody(flags, rentedBody.AsSpan(0, bodyLen));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rentedBody);
                    }
                }
                int wireBytes = FrameCodec.HeaderSize + bodyLen;
                _stats.RecordRecv(payload.Length, wireBytes);
                await _onPacket(new IncomingPacket(PeerId, type, payload, wireBytes), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _stats.RecordRecvFault();
            Trace.TraceWarning("[RimCoop.Net] Peer {0} RecvLoop terminated on fault: {1}: {2}", PeerId, ex.GetType().Name, ex.Message);
        }
        finally
        {
            Dispose();
        }
    }

    private static Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct) =>
        ReadExactAsync(stream, buffer, buffer.Length, ct);

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int length, CancellationToken ct)
    {
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), ct).ConfigureAwait(false);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        lock (_sendGate)
        {
            _addingCompleted = true;
            try { _sendSignal?.Release(); } catch { }
        }
        try { _stream.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
        lock (_sendGate)
        {
            try { _sendSignal?.Dispose(); } catch { }
            try { _codec.Dispose(); } catch { }
        }
        _onDisconnected(PeerId);
    }
}

// The transport already decoded this connection's ordered LZ4 stream. Apply
// backpressure to its reader instead of dropping a command or a partial batch.
internal sealed class HostPacketInbox
{
    internal const int PeerLimit = 1024, TotalLimit = 4096;
    internal const int PeerBytes = FrameCodec.MaxRawPayloadBytes, TotalBytes = 2 * PeerBytes;
    private sealed class Lane
    {
        internal readonly Queue<IncomingPacket> Packets = new();
        internal int Bytes;
        internal LinkedListNode<Lane>? Node;
    }

    private readonly Dictionary<int, Lane> lanes = new();
    private readonly LinkedList<Lane> ready = new();
    private TaskCompletionSource? space;
    private int count, bytes;
    private long waits;

    internal (int Count, int Bytes, long Waits) Stats
    {
        get { lock (lanes) return (count, bytes, waits); }
    }

    internal async ValueTask EnqueueAsync(IncomingPacket packet, CancellationToken cancellation)
    {
        int size = packet.Payload.Length;
        if (size > PeerBytes) throw new InvalidDataException("Host packet exceeds inbox limit");
        while (true)
        {
            Task wait;
            lock (lanes)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!lanes.TryGetValue(packet.PeerId, out var lane))
                    lanes[packet.PeerId] = lane = new Lane();
                if (count < TotalLimit && lane.Packets.Count < PeerLimit &&
                    size <= TotalBytes - bytes && size <= PeerBytes - lane.Bytes)
                {
                    if (lane.Packets.Count == 0)
                    {
                        lane.Node ??= new LinkedListNode<Lane>(lane);
                        ready.AddLast(lane.Node);
                    }
                    lane.Packets.Enqueue(packet);
                    lane.Bytes += size;
                    bytes += size;
                    count++;
                    return;
                }
                waits++;
                space ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = space.Task;
            }
            await wait.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    internal bool TryDequeue(out IncomingPacket? packet)
    {
        lock (lanes)
        {
            if (ready.First is not { } head) { packet = null; return false; }
            ready.RemoveFirst();
            var lane = head.Value;
            packet = lane.Packets.Dequeue();
            if (lane.Packets.Count != 0) ready.AddLast(head);
            lane.Bytes -= packet.Payload.Length;
            bytes -= packet.Payload.Length;
            count--;
            SignalSpace();
            return true;
        }
    }

    internal void Retire(int id)
    {
        lock (lanes)
        {
            if (!lanes.Remove(id, out var lane)) return;
            if (lane.Node?.List != null) ready.Remove(lane.Node);
            count -= lane.Packets.Count;
            bytes -= lane.Bytes;
            SignalSpace();
        }
    }

    private void SignalSpace()
    {
        space?.TrySetResult();
        space = null;
    }
}

public sealed class StreamHostServer : IDisposable
{
    private readonly TcpListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, StreamPeer> _peers = new();
    private readonly HostPacketInbox _inbox = new();
    private readonly ConcurrentQueue<int> _keepaliveTouchPeers = new();
    private readonly ConcurrentQueue<ReceivedHostPong> _receivedPongs = new();
    internal readonly record struct ReceivedHostPong(int PeerId, byte[] Payload, long ReceivedAtMs, long ReceivedTimestamp);
    public (int Count, int Bytes, long Waits) InboxStats => _inbox.Stats;
    private readonly object _lifecycle = new();
    private readonly record struct PeerNotice(int Id, bool Joined);
    public const int PeerNoticeCapacity = 64;
    private readonly Queue<PeerNotice> _notices = new(PeerNoticeCapacity);
    private readonly Channel<byte> _noticeReady = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
    private long _membershipRevision;
    private long _gapEpoch;
    private long _coalescedTransitions;
    private bool _reconcilePending;
    public readonly record struct PeerLifecycleStatus(
        long MembershipRevision,
        long GapEpoch,
        long CoalescedTransitions,
        int PendingDeltaCount,
        bool ReconciliationPending);
    public sealed record PeerLifecycleSnapshot(PeerLifecycleStatus Status, IReadOnlyList<StreamPeer> Online);
    private int _nextPeerId;
    private bool _stopped;

    public NetStats Stats { get; } = new();
    public bool IsListeningTcp => _listener != null;
    public int Port { get; }
    public int PeerCount => _peers.Count;
    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event Action<PeerLifecycleStatus>? PeerReconciliationRequired;

    public StreamHostServer(int port)
        : this(startTcpListener: true, port, IPAddress.Loopback) { }

    public StreamHostServer(int port, IPAddress bindAddress)
        : this(startTcpListener: true, port, bindAddress) { }

    public StreamHostServer(bool startTcpListener, int port = 0, IPAddress? bindAddress = null)
    {
        if (startTcpListener)
        {
            var addr = bindAddress ?? IPAddress.Loopback;
            _listener = new TcpListener(addr, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }
        var ct = _cts.Token;
        _ = Task.Run(DispatchLifecycleAsync);
        if (_listener != null)
            _ = Task.Run(() => AcceptLoopAsync(ct));
    }

    public int AcceptExternalStream(Stream stream, Func<bool>? isConnectedCheck = null, ulong verifiedSteamId = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_lifecycle)
        {
            if (_stopped)
            {
                try { stream.Dispose(); } catch { }
                return 0;
            }
            int id = ++_nextPeerId;
            StreamPeer? peer = null;
            try
            {
                peer = new StreamPeer(id, stream, isConnectedCheck, verifiedSteamId,
                    (pkt, token) => HandlePeerPacketAsync(peer!, pkt, token), OnPeerClosed, Stats);
            }
            catch
            {
                try { stream.Dispose(); } catch { }
                return 0;
            }
            _peers[id] = peer;
            RecordNotice(new PeerNotice(id, true));
            return id;
        }
    }

    internal void SetPeerKeepaliveAuthenticated(int peerId, bool authenticated)
    {
        if (_peers.TryGetValue(peerId, out var peer))
            peer.IsKeepaliveAuthenticated = authenticated;
    }

    internal bool TryDequeueKeepaliveTouch(out int peerId) =>
        _keepaliveTouchPeers.TryDequeue(out peerId);

    internal bool TryDequeueReceivedPong(out ReceivedHostPong pong) =>
        _receivedPongs.TryDequeue(out pong);

    private ValueTask HandlePeerPacketAsync(StreamPeer peer, IncomingPacket packet, CancellationToken ct)
    {
        if (peer.IsKeepaliveAuthenticated)
        {
            if (packet.Type == PacketType.Ping &&
                HandshakeCodec.TryDecodePingPong(packet.Payload, out var ping))
            {
                peer.TryEnqueue(PacketType.Pong, HandshakeCodec.EncodePingPong(ping), dropIfFull: false);
                _keepaliveTouchPeers.Enqueue(peer.PeerId);
                return ValueTask.CompletedTask;
            }

            if (packet.Type == PacketType.Pong)
            {
                _receivedPongs.Enqueue(new ReceivedHostPong(
                    peer.PeerId,
                    packet.Payload,
                    NetClock.NowMs,
                    NetClock.Timestamp));
                return ValueTask.CompletedTask;
            }
        }
        return _inbox.EnqueueAsync(packet, ct);
    }

    public bool TryGetPeerVerifiedSteamId(int peerId, out ulong steamId)
    {
        if (_peers.TryGetValue(peerId, out var peer) && peer.VerifiedSteamId != 0)
        {
            steamId = peer.VerifiedSteamId;
            return true;
        }
        steamId = 0;
        return false;
    }

    public ICollection<StreamPeer> GetPeersSnapshot() => _peers.Values;

    public bool TrySendToPeer(int peerId, PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        return _peers.TryGetValue(peerId, out var peer) && peer.TryEnqueue(type, payload, dropIfFull);
    }

    internal bool CanStreamSnapshot(int peerId) =>
        _peers.TryGetValue(peerId, out var peer) && peer.CanStreamSnapshot;

    public bool DisconnectPeer(int peerId, bool flushPending = false)
    {
        if (!_peers.TryGetValue(peerId, out var peer)) return false;
        if (flushPending) peer.CloseAfterFlush();
        else peer.Dispose();
        return true;
    }

    private PeerLifecycleStatus StatusWithLock() => new(
        _membershipRevision,
        _gapEpoch,
        _coalescedTransitions,
        _notices.Count,
        _reconcilePending);

    public PeerLifecycleStatus GetPeerLifecycleStatus()
    {
        lock (_lifecycle) return StatusWithLock();
    }

    public PeerLifecycleSnapshot GetPeerLifecycleSnapshot()
    {
        lock (_lifecycle)
        {
            var online = _peers.Values.Where(peer => peer.IsConnected).ToArray();
            return new(StatusWithLock(), Array.AsReadOnly(online));
        }
    }

    public bool TryDequeue(out IncomingPacket? packet) => _inbox.TryDequeue(out packet);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener == null) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                lock (_lifecycle)
                {
                    if (_stopped) { client.Dispose(); break; }
                    int id = ++_nextPeerId;
                    StreamPeer? peer = null;
                    try
                    {
                        peer = new StreamPeer(id, client,
                            (pkt, token) => HandlePeerPacketAsync(peer!, pkt, token), OnPeerClosed, Stats);
                    }
                    catch (SocketException) { client.Dispose(); continue; }
                    catch (InvalidOperationException) { client.Dispose(); continue; }
                    _peers[id] = peer;
                    RecordNotice(new PeerNotice(id, true));
                }
            }
        }
        catch
        {
            // Listener stopped
        }
    }

    private void RecordNotice(PeerNotice notice)
    {
        _membershipRevision++;
        if (_reconcilePending)
        {
            _coalescedTransitions++;
        }
        else if (_notices.Count == PeerNoticeCapacity)
        {
            _coalescedTransitions += _notices.Count + 1;
            _notices.Clear();
            _gapEpoch++;
            _reconcilePending = true;
        }
        else
        {
            _notices.Enqueue(notice);
        }
        _noticeReady.Writer.TryWrite(0);
    }

    private async Task DispatchLifecycleAsync()
    {
        await foreach (var ignored in _noticeReady.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            while (true)
            {
                PeerNotice notice = default;
                PeerLifecycleStatus? reconcile = null;
                lock (_lifecycle)
                {
                    if (_reconcilePending)
                    {
                        _reconcilePending = false;
                        reconcile = StatusWithLock();
                    }
                    else if (!_notices.TryDequeue(out notice))
                    {
                        break;
                    }
                }
                if (reconcile is { } status) Dispatch(PeerReconciliationRequired, status);
                else Dispatch(notice.Joined ? PeerConnected : PeerDisconnected, notice.Id);
            }
        }
    }

    private static void Dispatch<T>(Action<T>? handlers, T value)
    {
        if (handlers == null) return;
        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try { handler(value); }
            catch (Exception ex) { Trace.TraceWarning("[RimCoop] Peer lifecycle subscriber failed: {0}", ex.Message); }
        }
    }

    private void OnPeerClosed(int peerId)
    {
        lock (_lifecycle)
        {
            if (!_peers.TryRemove(peerId, out _)) return;
            _inbox.Retire(peerId);
            RecordNotice(new PeerNotice(peerId, false));
            CompleteLifecycleIfDrained();
        }
    }

    private void CompleteLifecycleIfDrained()
    {
        if (_stopped && _peers.IsEmpty) _noticeReady.Writer.TryComplete();
    }

    public void Dispose()
    {
        ICollection<StreamPeer> retiring;
        lock (_lifecycle)
        {
            if (_stopped) return;
            _stopped = true;
            retiring = _peers.Values;
            CompleteLifecycleIfDrained();
        }
        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var peer in retiring) peer.Dispose();
        _cts.Dispose();
    }
}

public sealed class StreamClientConnection : IDisposable
{
    internal readonly record struct ReceivedControlPacket(IncomingPacket Packet, long ReceivedAtMs, long ReceivedTimestamp = 0);
    private sealed record Link(
        int Generation,
        StreamPeer Peer,
        ConcurrentQueue<IncomingPacket> Inbox,
        ConcurrentQueue<ReceivedControlPacket> ControlInbox)
    {
        public Link(int generation, StreamPeer peer, ConcurrentQueue<IncomingPacket> inbox)
            : this(generation, peer, inbox, new ConcurrentQueue<ReceivedControlPacket>())
        {
        }
    }

    private readonly string _host;
    private readonly int _port;
    private readonly Func<CancellationToken, Task<(Stream Stream, Func<bool>? IsConnected, string ConnectedLabel)>>? _customConnector;
    private readonly string _targetLabel;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Task _connectLoop;
    private Link? _active;
    private IncomingPacket? _terminalReject;
    private int _generation;
    private bool _disposed;
    private string _status = "Connecting...";
    private SocketError _lastConnectError = SocketError.Success;
    private string _lastConnectErrorDetail = string.Empty;

    private static int _simulatedWireRttMs;
    private static int _simulatedWireJitterMs;
    private readonly record struct DelayedOutboundFrame(int Generation, PacketType Type, byte[] Payload, bool DropIfFull, long DueMs);
    private readonly record struct DelayedInboundFrame(ConcurrentQueue<IncomingPacket> Inbox, IncomingPacket Packet, long DueMs);
    private Channel<DelayedOutboundFrame>? _outboundDelayPipe;
    private Channel<DelayedInboundFrame>? _inboundDelayPipe;
    private long _lastOutboundDueMs;
    private long _lastInboundDueMs;

    public static int SimulatedWireRttMs => Volatile.Read(ref _simulatedWireRttMs);
    public static int SimulatedWireJitterMs => Volatile.Read(ref _simulatedWireJitterMs);

    public static void SetSimulatedWireLatency(int rttMs, int jitterMs = 0)
    {
        Volatile.Write(ref _simulatedWireRttMs, Math.Clamp(rttMs, 0, 2_000));
        Volatile.Write(ref _simulatedWireJitterMs, Math.Clamp(jitterMs, 0, 500));
    }

    private static long ComputeMonotonicWireDueMs(ref long lastDueMs, int oneWayMs, int oneWayJitterMs)
    {
        long now = NetClock.NowMs;
        int jitterOffset = oneWayJitterMs > 0
            ? Random.Shared.Next(-oneWayJitterMs, oneWayJitterMs + 1)
            : 0;
        long candidate = now + Math.Max(1, oneWayMs + jitterOffset);
        long prev = Interlocked.Read(ref lastDueMs);
        long next = Math.Max(prev, candidate);
        Interlocked.Exchange(ref lastDueMs, next);
        return next;
    }

    public NetStats Stats { get; } = new();
    public bool IsCustomTransport => _customConnector != null;
    public string TargetLabel => _targetLabel;
    public int ActiveGeneration { get { lock (_gate) return _active?.Generation ?? 0; } }
    public bool IsConnected => ActiveGeneration != 0;
    public string StatusText { get { lock (_gate) return _status; } }
    public SocketError LastConnectError { get { lock (_gate) return _lastConnectError; } }
    public string LastConnectErrorDetail { get { lock (_gate) return _lastConnectErrorDetail; } }

    public StreamClientConnection(string host, int port)
    {
        _host = host;
        _port = port;
        _targetLabel = $"{host}:{port}";
        _connectLoop = Task.Run(() => ConnectLoopAsync(_cts.Token));
    }

    public StreamClientConnection(
        string targetLabel,
        Func<CancellationToken, Task<(Stream Stream, Func<bool>? IsConnected, string ConnectedLabel)>> customConnector)
    {
        ArgumentNullException.ThrowIfNull(customConnector);
        _host = string.Empty;
        _port = 0;
        _targetLabel = string.IsNullOrWhiteSpace(targetLabel) ? "Steam" : targetLabel;
        _customConnector = customConnector;
        _connectLoop = Task.Run(() => ConnectLoopAsync(_cts.Token));
    }

    public bool TrySend(PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false) =>
        TrySendOn(ActiveGeneration, type, payload, dropIfFull);

    internal bool TrySendOn(int generation, PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        int simRtt = Volatile.Read(ref _simulatedWireRttMs);
        int simJitter = Volatile.Read(ref _simulatedWireJitterMs);
        if (simRtt <= 0 && simJitter <= 0)
        {
            lock (_gate)
                return !InboxOverflowed && _active is { } link && link.Generation == generation &&
                    link.Peer.TryEnqueue(type, payload, dropIfFull);
        }

        Channel<DelayedOutboundFrame> pipe;
        long dueMs;
        byte[] copy;
        lock (_gate)
        {
            if (_disposed || InboxOverflowed || _active is not { } link || link.Generation != generation)
                return false;
            if (!link.Peer.CanEnqueue(1, payload.Length, dropIfFull))
                return false;
            copy = payload.ToArray();
            dueMs = ComputeMonotonicWireDueMs(ref _lastOutboundDueMs, (simRtt + 1) / 2, (simJitter + 1) / 2);
            if (_outboundDelayPipe == null)
            {
                _outboundDelayPipe = Channel.CreateUnbounded<DelayedOutboundFrame>(
                    new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
                _ = Task.Run(() => RunOutboundDelayPipeAsync(_outboundDelayPipe.Reader, _cts.Token));
            }
            pipe = _outboundDelayPipe;
        }
        return pipe.Writer.TryWrite(new DelayedOutboundFrame(generation, type, copy, dropIfFull, dueMs));
    }

    private async Task RunOutboundDelayPipeAsync(ChannelReader<DelayedOutboundFrame> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                long waitMs = item.DueMs - NetClock.NowMs;
                if (waitMs > 0)
                    await Task.Delay((int)Math.Min(waitMs, 5_000), ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!_disposed && !InboxOverflowed && _active is { } link && link.Generation == item.Generation)
                        link.Peer.TryEnqueue(item.Type, item.Payload, item.DropIfFull);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void DispatchInboundWithWireLatency(ConcurrentQueue<IncomingPacket> inbox, IncomingPacket packet)
    {
        int simRtt = Volatile.Read(ref _simulatedWireRttMs);
        int simJitter = Volatile.Read(ref _simulatedWireJitterMs);
        if (simRtt <= 0 && simJitter <= 0)
        {
            Receive(inbox, packet);
            return;
        }

        Channel<DelayedInboundFrame>? pipe;
        long dueMs;
        lock (_gate)
        {
            if (_disposed) return;
            dueMs = ComputeMonotonicWireDueMs(ref _lastInboundDueMs, simRtt / 2, simJitter / 2);
            if (_inboundDelayPipe == null)
            {
                _inboundDelayPipe = Channel.CreateUnbounded<DelayedInboundFrame>(
                    new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
                _ = Task.Run(() => RunInboundDelayPipeAsync(_inboundDelayPipe.Reader, _cts.Token));
            }
            pipe = _inboundDelayPipe;
        }
        pipe.Writer.TryWrite(new DelayedInboundFrame(inbox, packet, dueMs));
    }

    private async Task RunInboundDelayPipeAsync(ChannelReader<DelayedInboundFrame> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                long waitMs = item.DueMs - NetClock.NowMs;
                if (waitMs > 0)
                    await Task.Delay((int)Math.Min(waitMs, 5_000), ct).ConfigureAwait(false);
                Receive(item.Inbox, item.Packet);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal void SetKeepaliveAuthenticated(int generation, bool authenticated)
    {
        lock (_gate)
        {
            if (_active is { } link && link.Generation == generation)
                link.Peer.IsKeepaliveAuthenticated = authenticated;
        }
    }

    internal bool TryDequeueControl(out ReceivedControlPacket control)
    {
        lock (_gate)
        {
            if (!InboxOverflowed && _active != null && _active.ControlInbox.TryDequeue(out control))
                return true;
            control = default;
            return false;
        }
    }

    public const int MaxClientInboxPackets = 16384;
    public const int MaxClientInboxBytes = 32 * 1024 * 1024;
    private int _inboxBytes;
    private int _inboxDroppedLowPriority;
    private int _inboxOverflowed;
    private long _lastInteractiveSocketRecvTimestamp;
    private int _lastInteractiveSocketRecvType;
    private long _lastPawnPoseSocketRecvTimestamp;
    private bool _waitingForSpace;

    internal long LastInteractiveSocketReceiveTimestamp => Volatile.Read(ref _lastInteractiveSocketRecvTimestamp);
    internal PacketType LastInteractiveSocketReceiveType => (PacketType)Volatile.Read(ref _lastInteractiveSocketRecvType);
    internal long LastPawnPoseSocketReceiveTimestamp => Volatile.Read(ref _lastPawnPoseSocketRecvTimestamp);

    public int InboxCount
    {
        get
        {
            lock (_gate)
                return _active?.Inbox.Count ?? 0;
        }
    }
    public int InboxBytes => Volatile.Read(ref _inboxBytes);
    public int InboxDroppedLowPriority => Volatile.Read(ref _inboxDroppedLowPriority);
    public bool InboxOverflowed => Volatile.Read(ref _inboxOverflowed) != 0;

    public bool TryDequeue(out IncomingPacket? packet)
    {
        lock (_gate)
        {
            if (!InboxOverflowed && _active != null && _active.Inbox.TryDequeue(out packet))
            {
                int size = packet.Payload?.Length ?? 0;
                if (size > 0)
                {
                    int remaining = Interlocked.Add(ref _inboxBytes, -size);
                    if (remaining < 0) Interlocked.Exchange(ref _inboxBytes, 0);
                }
                if (_waitingForSpace) Monitor.PulseAll(_gate);
                return true;
            }
            packet = null;
            return false;
        }
    }

    internal bool TryPeek(out IncomingPacket? packet)
    {
        lock (_gate)
        {
            if (!InboxOverflowed && _active != null && _active.Inbox.TryPeek(out packet))
                return true;
            packet = null;
            return false;
        }
    }

    internal int ObserveGeneration(int boundGeneration, out IncomingPacket? rejection)
    {
        lock (_gate)
        {
            // A host may send Reject and close before the next main-thread network pump.
            rejection = _terminalReject?.PeerId == boundGeneration ? _terminalReject : null;
            if (rejection != null) _terminalReject = null;
            return _active?.Generation ?? 0;
        }
    }

    private static bool IsControlOrSnapshotPacket(PacketType type) =>
        type is PacketType.Hello or PacketType.Welcome or PacketType.Reject or PacketType.Ping or PacketType.Pong
            or PacketType.WorldSnapshotBegin or PacketType.WorldSnapshotChunk or PacketType.WorldSnapshotEnd or PacketType.WorldSnapshotReady
            or PacketType.DefCatalogSync or PacketType.CommandAck;

    private static bool IsDroppableClientPacket(PacketType type) =>
        type is PacketType.TickSync or PacketType.VisualEventBatch or PacketType.MapVisualFrame;

    private void Receive(ConcurrentQueue<IncomingPacket> inbox, IncomingPacket packet)
    {
        StreamPeer? failed = null;
        lock (_gate)
        {
            // A receive task from the retiring socket must not charge the replacement link.
            if (_disposed || (_active != null && !ReferenceEquals(_active.Inbox, inbox)) ||
                (_active == null && _generation != 0)) return;
            if (packet.Type == PacketType.Reject)
                _terminalReject = packet;

            if (packet.Type is PacketType.Ping or PacketType.Pong && _active != null)
            {
                long receivedTs = NetClock.Timestamp;
                long receivedAtMs = NetClock.NowMs;
                if (packet.Type == PacketType.Ping &&
                    _active.Peer.IsKeepaliveAuthenticated &&
                    HandshakeCodec.TryDecodePingPong(packet.Payload, out var ping))
                {
                    _active.Peer.TryEnqueue(PacketType.Pong, HandshakeCodec.EncodePingPong(ping), dropIfFull: false);
                    return;
                }
                _active.ControlInbox.Enqueue(new ReceivedControlPacket(packet, receivedAtMs, receivedTs));
                return;
            }

            if (PacketDescriptor.IsInteractiveOrControl(packet.Type))
            {
                Volatile.Write(ref _lastInteractiveSocketRecvType, (int)packet.Type);
                Volatile.Write(ref _lastInteractiveSocketRecvTimestamp, NetClock.Timestamp);
            }
            else if (packet.Type == PacketType.PawnPoseBatch)
            {
                Volatile.Write(ref _lastPawnPoseSocketRecvTimestamp, NetClock.Timestamp);
            }

            int size = packet.Payload.Length;
            // A single legal substate can exceed the entire inbox. Let TCP apply
            // backpressure between chunks without blocking the game thread.
            if (packet.Type == PacketType.MapSubstateChunk && size <= MaxClientInboxBytes && _active != null)
            {
                while (inbox.Count >= MaxClientInboxPackets || size > MaxClientInboxBytes - _inboxBytes)
                {
                    _waitingForSpace = true;
                    try { Monitor.Wait(_gate, 1000); }
                    finally { _waitingForSpace = false; }
                    if (_disposed || !ReferenceEquals(_active?.Inbox, inbox)) return;
                }
            }
            if (!IsControlOrSnapshotPacket(packet.Type) &&
                (inbox.Count >= MaxClientInboxPackets || size > MaxClientInboxBytes - _inboxBytes))
            {
                if (IsDroppableClientPacket(packet.Type))
                {
                    Interlocked.Increment(ref _inboxDroppedLowPriority);
                    return;
                }
                // A missing final pose is just as permanent as a missing despawn.
                // Invalidate the link before any more packets or Ready can pass.
                Interlocked.Exchange(ref _inboxOverflowed, 1);
                failed = _active?.Peer;
                _active = null;
                if (failed != null) Interlocked.Exchange(ref _inboxBytes, 0);
                _status = "Resyncing after receive overflow...";
            }
            else
            {
                Interlocked.Add(ref _inboxBytes, size);
                inbox.Enqueue(packet);
            }
        }
        failed?.Dispose();
    }

    public void StopReconnecting(string statusText)
    {
        StreamPeer? peer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            peer = _active?.Peer;
            _active = null;
            Monitor.PulseAll(_gate);
            _terminalReject = null;
            _status = string.IsNullOrWhiteSpace(statusText) ? "Disconnected" : statusText;
        }
        try { _cts.Cancel(); } catch { }
        peer?.Dispose();
        _ = _connectLoop.ContinueWith(_ => { try { _cts.Dispose(); } catch { } }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnClosed(int generation)
    {
        lock (_gate)
        {
            if (_active?.Generation != generation) return;
            _active = null;
            Monitor.PulseAll(_gate);
            _status = "Reconnecting...";
        }
    }

    internal void Reconnect()
    {
        StreamPeer? peer;
        lock (_gate) peer = _active?.Peer;
        peer?.Dispose();
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? candidate = null;
            Stream? customStream = null;
            try
            {
                if (IsConnected)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                lock (_gate) if (!_disposed) _status = $"Connecting {_targetLabel}...";

                if (_customConnector != null)
                {
                    var (stream, isConnectedCheck, connectedLabel) = await _customConnector(ct).ConfigureAwait(false);
                    customStream = stream;
                    lock (_gate)
                    {
                        if (_disposed) return;
                        int gen = checked(_generation + 1);
                        var inbox = new ConcurrentQueue<IncomingPacket>();
                        var controlInbox = new ConcurrentQueue<ReceivedControlPacket>();
                        var peer = new StreamPeer(
                            gen,
                            stream,
                            isConnectedCheck,
                            verifiedSteamId: 0,
                            (packet, _) => { DispatchInboundWithWireLatency(inbox, packet); return ValueTask.CompletedTask; },
                            OnClosed,
                            Stats);
                        _generation = gen;
                        Interlocked.Exchange(ref _inboxBytes, 0);
                        Interlocked.Exchange(ref _inboxOverflowed, 0);
                        Interlocked.Exchange(ref _inboxDroppedLowPriority, 0);
                        _active = new Link(gen, peer, inbox, controlInbox);
                        customStream = null;
                        _lastConnectError = SocketError.Success;
                        _lastConnectErrorDetail = string.Empty;
                        _status = string.IsNullOrWhiteSpace(connectedLabel)
                            ? $"Connected {_targetLabel}"
                            : $"Connected {connectedLabel}";
                    }
                    continue;
                }

                candidate = new TcpClient();
                await candidate.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_disposed) return;
                    int gen = checked(_generation + 1);
                    var inbox = new ConcurrentQueue<IncomingPacket>();
                    var controlInbox = new ConcurrentQueue<ReceivedControlPacket>();
                    var peer = new StreamPeer(gen, candidate, packet => DispatchInboundWithWireLatency(inbox, packet), OnClosed, Stats);
                    _generation = gen;
                    Interlocked.Exchange(ref _inboxBytes, 0);
                    Interlocked.Exchange(ref _inboxOverflowed, 0);
                    Interlocked.Exchange(ref _inboxDroppedLowPriority, 0);
                    _active = new Link(gen, peer, inbox, controlInbox);
                    candidate = null;
                    _lastConnectError = SocketError.Success;
                    _lastConnectErrorDetail = string.Empty;
                    _status = $"Connected {_host}:{_port}";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                SocketError errCode = ex is SocketException se
                    ? se.SocketErrorCode
                    : ex.InnerException is SocketException ise
                        ? ise.SocketErrorCode
                        : SocketError.SocketError;
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _lastConnectError = errCode;
                        _lastConnectErrorDetail = ex.Message;
                        _status = $"Retrying {_targetLabel}...";
                    }
                }
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
            finally
            {
                candidate?.Dispose();
                customStream?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        StreamPeer? peer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            peer = _active?.Peer;
            _active = null;
            Monitor.PulseAll(_gate);
            _terminalReject = null;
            _lastConnectError = SocketError.Success;
            _lastConnectErrorDetail = string.Empty;
            _status = "Disconnected";
        }
        _cts.Cancel();
        peer?.Dispose();
        _ = _connectLoop.ContinueWith(_ => _cts.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
