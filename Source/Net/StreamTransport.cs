using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace RimCoop.Net;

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

public sealed class StreamPeer : IDisposable
{
    public int PeerId { get; }
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly BlockingCollection<byte[]> _sendQueue = new(boundedCapacity: 256);
    private readonly object _sendGate = new();
    private long _queuedWireBytes;
    internal bool CanStreamSnapshot => CanEnqueue(dropIfFull: true) &&
        Interlocked.Read(ref _queuedWireBytes) < 2 * 1024 * 1024;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<IncomingPacket, CancellationToken, ValueTask> _onPacket;
    private readonly Action<int> _onDisconnected;
    private readonly NetStats _stats;
    private readonly StatefulFrameCodec _codec = new();
    private int _disposed;

    public bool IsConnected => _disposed == 0 && _client.Connected;

    public StreamPeer(
        int peerId,
        TcpClient client,
        Action<IncomingPacket> onPacket,
        Action<int> onDisconnected,
        NetStats stats)
        : this(peerId, client, (packet, _) => { onPacket(packet); return ValueTask.CompletedTask; }, onDisconnected, stats) { }

    internal StreamPeer(int peerId, TcpClient client,
        Func<IncomingPacket, CancellationToken, ValueTask> onPacket, Action<int> onDisconnected, NetStats stats)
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

        Task.Run(SendLoopAsync);
        Task.Run(RecvLoopAsync);
    }

    public bool CanEnqueue(bool dropIfFull = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || _sendQueue.IsAddingCompleted) return false;
        return _sendQueue.Count < (dropIfFull ? 32 : _sendQueue.BoundedCapacity);
    }

    public void CloseAfterFlush()
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { _sendQueue.CompleteAdding(); } catch { }
        }
    }

    public bool TryEnqueue(PacketType type, ReadOnlySpan<byte> rawPayload, bool dropIfFull = false)
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !CanEnqueue(dropIfFull)) return false;
            try
            {
                // Encode and enqueue inside a single _sendGate critical section so stateful
                // chained-LZ4 dictionary advancement strictly matches FIFO TCP send order.
                byte[] wire = _codec.Encode(type, rawPayload, out int wireBytes);
                Interlocked.Add(ref _queuedWireBytes, wireBytes);
                if (!_sendQueue.TryAdd(wire))
                {
                    Interlocked.Add(ref _queuedWireBytes, -wireBytes);
                    return false;
                }
                _stats.RecordSent(rawPayload.Length, wireBytes);
                return true;
            }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Exception ex)
            {
                _stats.RecordSendFault();
                Trace.TraceWarning("[RimCoop.Net] Peer {0} encode/enqueue fault on {1}: {2}", PeerId, type, ex.Message);
                return false;
            }
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            foreach (var frame in _sendQueue.GetConsumingEnumerable(_cts.Token))
            {
                await _stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
                Interlocked.Add(ref _queuedWireBytes, -frame.Length);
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

    private static Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct) =>
        ReadExactAsync(stream, buffer, buffer.Length, ct);

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int length, CancellationToken ct)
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
        try { _sendQueue.CompleteAdding(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
        try { _codec.Dispose(); } catch { }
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
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, StreamPeer> _peers = new();
    private readonly HostPacketInbox _inbox = new();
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
    public int Port { get; }
    public int PeerCount => _peers.Count;
    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event Action<PeerLifecycleStatus>? PeerReconciliationRequired;

    public StreamHostServer(int port)
        : this(port, IPAddress.Loopback) { }

    public StreamHostServer(int port, IPAddress bindAddress)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        _listener = new TcpListener(bindAddress, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var ct = _cts.Token;
        _ = Task.Run(DispatchLifecycleAsync);
        _ = Task.Run(() => AcceptLoopAsync(ct));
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
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                lock (_lifecycle)
                {
                    if (_stopped) { client.Dispose(); break; }
                    int id = ++_nextPeerId;
                    StreamPeer peer;
                    try
                    {
                        peer = new StreamPeer(id, client, _inbox.EnqueueAsync, OnPeerClosed, Stats);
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
        try { _listener.Stop(); } catch { }
        foreach (var peer in retiring) peer.Dispose();
        _cts.Dispose();
    }
}

public sealed class StreamClientConnection : IDisposable
{
    private sealed record Link(int Generation, StreamPeer Peer, ConcurrentQueue<IncomingPacket> Inbox);

    private readonly string _host;
    private readonly int _port;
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

    public NetStats Stats { get; } = new();
    public int ActiveGeneration { get { lock (_gate) return _active?.Generation ?? 0; } }
    public bool IsConnected => ActiveGeneration != 0;
    public string StatusText { get { lock (_gate) return _status; } }
    public SocketError LastConnectError { get { lock (_gate) return _lastConnectError; } }
    public string LastConnectErrorDetail { get { lock (_gate) return _lastConnectErrorDetail; } }

    public StreamClientConnection(string host, int port)
    {
        _host = host;
        _port = port;
        _connectLoop = Task.Run(() => ConnectLoopAsync(_cts.Token));
    }

    public bool TrySend(PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false) =>
        TrySendOn(ActiveGeneration, type, payload, dropIfFull);

    internal bool TrySendOn(int generation, PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        lock (_gate)
            return !InboxOverflowed && _active is { } link && link.Generation == generation &&
                link.Peer.TryEnqueue(type, payload, dropIfFull);
    }

    public const int MaxClientInboxPackets = 4096;
    public const int MaxClientInboxBytes = 32 * 1024 * 1024;
    private int _inboxBytes;
    private int _inboxDroppedLowPriority;
    private int _inboxOverflowed;
    private bool _waitingForSpace;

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
            try
            {
                if (IsConnected)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                lock (_gate) if (!_disposed) _status = $"Connecting {_host}:{_port}...";
                candidate = new TcpClient();
                await candidate.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_disposed) return;
                    int gen = checked(_generation + 1);
                    var inbox = new ConcurrentQueue<IncomingPacket>();
                    var peer = new StreamPeer(gen, candidate, packet => Receive(inbox, packet), OnClosed, Stats);
                    _generation = gen;
                    Interlocked.Exchange(ref _inboxBytes, 0);
                    Interlocked.Exchange(ref _inboxOverflowed, 0);
                    Interlocked.Exchange(ref _inboxDroppedLowPriority, 0);
                    _active = new Link(gen, peer, inbox);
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
                        _status = $"Retrying {_host}:{_port}...";
                    }
                }
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
            finally { candidate?.Dispose(); }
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
