using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading.Channels;

namespace RimStream.Net;

public sealed record IncomingPacket(int PeerId, PacketType Type, byte[] Payload, int WireBytes);

public sealed class NetStats
{
    private long _bytesSentWindow;
    private long _bytesRecvWindow;
    private long _rawBytesWindow;
    private long _framesWindow;
    private long _lastTickMs = Environment.TickCount64;

    public double SendKBps { get; private set; }
    public double RecvKBps { get; private set; }
    public double RawKBps { get; private set; }
    public double StreamFps { get; private set; }
    public int LastFrameRawBytes { get; private set; }
    public int LastFrameWireBytes { get; private set; }

    public void RecordSent(int rawBytes, int wireBytes, bool isFrame)
    {
        Interlocked.Add(ref _rawBytesWindow, rawBytes);
        Interlocked.Add(ref _bytesSentWindow, wireBytes);
        if (isFrame)
        {
            Interlocked.Increment(ref _framesWindow);
            LastFrameRawBytes = rawBytes;
            LastFrameWireBytes = wireBytes;
        }
    }

    public void RecordRecv(int rawBytes, int wireBytes, bool isFrame)
    {
        Interlocked.Add(ref _rawBytesWindow, rawBytes);
        Interlocked.Add(ref _bytesRecvWindow, wireBytes);
        if (isFrame)
        {
            Interlocked.Increment(ref _framesWindow);
            LastFrameRawBytes = rawBytes;
            LastFrameWireBytes = wireBytes;
        }
    }

    public void TickWindow()
    {
        long now = Environment.TickCount64;
        long elapsed = now - _lastTickMs;
        if (elapsed < 1000) return;

        double sec = elapsed / 1000.0;
        long sent = Interlocked.Exchange(ref _bytesSentWindow, 0);
        long recv = Interlocked.Exchange(ref _bytesRecvWindow, 0);
        long raw = Interlocked.Exchange(ref _rawBytesWindow, 0);
        long frames = Interlocked.Exchange(ref _framesWindow, 0);
        _lastTickMs = now;

        SendKBps = (sent / 1024.0) / sec;
        RecvKBps = (recv / 1024.0) / sec;
        RawKBps = (raw / 1024.0) / sec;
        StreamFps = frames / sec;
    }
}

// Locally trusted capture identity; intentionally not serialized or derived from frame number.
internal readonly record struct FrameReplaceKey(object MapIdentity, int SourceKind, long ViewEpoch,
    long ViewRevision, Matrix4x4 View, Matrix4x4 Projection, Matrix4x4 ViewProjection, int CullingMask);

public sealed class StreamPeer : IDisposable
{
    public int PeerId { get; }
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private sealed class SendSlot(byte[] wire, FrameReplaceKey? replaceKey)
    {
        public byte[] Wire = wire;
        public readonly FrameReplaceKey? Key = replaceKey;
        public bool Started;
    }

    private readonly BlockingCollection<SendSlot> _sendQueue = new(boundedCapacity: 256);
    private readonly object _sendGate = new();
    private SendSlot? _tail;
    private long _coalesced;
    public long CoalescedFrames => Interlocked.Read(ref _coalesced);
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<IncomingPacket> _onPacket;
    private readonly Action<int> _onDisconnected;
    private readonly Func<int> _simLatencyProvider;
    private readonly NetStats _stats;
    private int _disposed;

    public bool IsConnected => _disposed == 0 && _client.Connected;

    public StreamPeer(
        int peerId,
        TcpClient client,
        Action<IncomingPacket> onPacket,
        Action<int> onDisconnected,
        NetStats stats,
        Func<int> simLatencyProvider)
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
        _simLatencyProvider = simLatencyProvider;

        Task.Run(SendLoopAsync);
        Task.Run(RecvLoopAsync);
    }

    // A non-reserving, conservative hint. The final bounded TryAdd is authoritative.
    // No waiting or blocking: if capacity reappears after refusal, next frame retries.
    public bool CanEnqueue(bool dropIfFull = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        return _sendQueue.Count < (dropIfFull ? 4 : _sendQueue.BoundedCapacity);
    }

    public bool TryEnqueue(PacketType type, ReadOnlySpan<byte> rawPayload, bool dropIfFull = false)
        => TryQueue(type, rawPayload, dropIfFull, null);

    internal bool TryEnqueueFrame(ReadOnlySpan<byte> rawPayload, FrameReplaceKey key)
        => TryQueue(PacketType.FrameSnapshot, rawPayload, true, key);

    private bool TailMatches(FrameReplaceKey? requested)
        => requested is { } key && _tail is { Started: false, Key: { } tailKey } && tailKey == key;

    private bool TryQueue(PacketType type, ReadOnlySpan<byte> rawPayload, bool dropIfFull, FrameReplaceKey? key)
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || (!TailMatches(key) && !CanEnqueue(dropIfFull))) return false;
        }
        byte[] wire = FrameCodec.Encode(type, rawPayload, out int wireBytes);
        _stats.RecordSent(rawPayload.Length, wireBytes, type == PacketType.FrameSnapshot);

        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            // Adjacent matching tail only: no replacement across a reliable asset,
            // frame from a different route, an unkeyed frame, or an in-progress send.
            if (TailMatches(key))
            {
                _tail!.Wire = wire;
                Interlocked.Increment(ref _coalesced);
                return true;
            }
            if (!CanEnqueue(dropIfFull)) return false;
            var slot = new SendSlot(wire, key);
            try
            {
                if (!_sendQueue.TryAdd(slot)) return false;
                _tail = slot;
                return true;
            }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            foreach (var slot in _sendQueue.GetConsumingEnumerable(_cts.Token))
            {
                byte[] frame;
                lock (_sendGate)
                {
                    // Reserve the concrete bytes before touching delay or socket;
                    // once reserved this packet cannot change or be interrupted.
                    slot.Started = true;
                    if (ReferenceEquals(_tail, slot)) _tail = null;
                    frame = slot.Wire;
                }
                int latency = _simLatencyProvider();
                if (latency > 0)
                {
                    await Task.Delay(latency, _cts.Token).ConfigureAwait(false);
                }
                await _stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Connection closed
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

                if (bodyLen < 0 || bodyLen > 64 * 1024 * 1024)
                    break;

                byte[] wireBody = bodyLen == 0 ? Array.Empty<byte>() : new byte[bodyLen];
                if (bodyLen > 0 && !await ReadExactAsync(_stream, wireBody, _cts.Token).ConfigureAwait(false))
                    break;

                byte[] payload = bodyLen == 0 ? Array.Empty<byte>() : FrameCodec.DecodeBody(flags, wireBody);
                int wireBytes = FrameCodec.HeaderSize + bodyLen;
                _stats.RecordRecv(payload.Length, wireBytes, type == PacketType.FrameSnapshot);
                _onPacket(new IncomingPacket(PeerId, type, payload, wireBytes));
            }
        }
        catch
        {
            // Connection closed
        }
        finally
        {
            Dispose();
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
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
        _onDisconnected(PeerId);
    }
}

public sealed class StreamHostServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, StreamPeer> _peers = new();
    private readonly ConcurrentQueue<IncomingPacket> _inbox = new();
    private readonly Func<int> _simLatencyProvider;
    private readonly object _lifecycle = new();
    private readonly record struct PeerNotice(int Id, bool Joined);
    public const int PeerNoticeCapacity = 64;
    // Bounded pending deltas. There is at most one in-flight dispatch.
    private readonly Queue<PeerNotice> _notices = new(PeerNoticeCapacity);
    private readonly Channel<byte> _noticeReady = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1) { SingleReader = true, AllowSynchronousContinuations = false,
                                      FullMode = BoundedChannelFullMode.DropWrite });
    private long _membershipRevision;
    private long _gapEpoch;
    private long _coalescedTransitions;
    private bool _reconcilePending;
    public readonly record struct PeerLifecycleStatus(long MembershipRevision, long GapEpoch,
        long CoalescedTransitions, int PendingDeltaCount, bool ReconciliationPending);
    public sealed record PeerLifecycleSnapshot(PeerLifecycleStatus Status, IReadOnlyList<StreamPeer> Online);
    private int _nextPeerId;
    private bool _stopped;

    public NetStats Stats { get; } = new();
    public int Port { get; }
    public int PeerCount => _peers.Count;
    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    // Gaps invalidate prior deltas even when an earlier event is still in flight.
    // Gameplay consumers should check GapEpoch inline, not wait for this hint.
    public event Action<PeerLifecycleStatus>? PeerReconciliationRequired;

    public StreamHostServer(int port, Func<int> simLatencyProvider)
        : this(port, simLatencyProvider, IPAddress.Any) { }

    public StreamHostServer(int port, Func<int> simLatencyProvider, IPAddress bindAddress)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        _simLatencyProvider = simLatencyProvider;
        _listener = new TcpListener(bindAddress, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var ct = _cts.Token;
        _ = Task.Run(DispatchLifecycleAsync);
        _ = Task.Run(() => AcceptLoopAsync(ct));
    }

    public ICollection<StreamPeer> GetPeersSnapshot() => _peers.Values;

    private PeerLifecycleStatus StatusWithLock() => new(_membershipRevision, _gapEpoch, _coalescedTransitions,
        _notices.Count, _reconcilePending);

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
                        peer = new StreamPeer(id, client, pkt => _inbox.Enqueue(pkt), OnPeerClosed, Stats, _simLatencyProvider);
                    }
                    catch (SocketException) { client.Dispose(); continue; }
                    catch (InvalidOperationException) { client.Dispose(); continue; }
                    // A close callback from the new peer must own this same gate.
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

    // Called under the same gate as membership updates. Overflow coalesces the
    // unresolved tail into an explicit reconciliation notice rather than blocking TCP.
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
            catch (Exception ex) { Trace.TraceWarning("[RimStream] Peer lifecycle subscriber failed: {0}", ex.Message); }
        }
    }

    private void OnPeerClosed(int peerId)
    {
        lock (_lifecycle)
        {
            if (!_peers.TryRemove(peerId, out _)) return;
            RecordNotice(new PeerNotice(peerId, false));
            CompleteLifecycleIfDrained();
        }
    }

    // Call with the gate held. Every registered peer either remains in the collection,
    // or has already queued its retirement. Never clear the collection behind callbacks.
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
    // Local transport epoch, not a game/player/session identity. Wire format unchanged.
    private sealed record Link(int Generation, StreamPeer Peer, ConcurrentQueue<IncomingPacket> Inbox);

    private readonly string _host;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<int> _simLatencyProvider;
    private readonly object _gate = new();
    private readonly Task _connectLoop;
    private Link? _active;
    private int _generation;
    private bool _disposed;
    private string _status = "Connecting...";

    public NetStats Stats { get; } = new();
    public int ActiveGeneration { get { lock (_gate) return _active?.Generation ?? 0; } }
    public bool IsConnected => ActiveGeneration != 0;
    public string StatusText { get { lock (_gate) return _status; } }

    public StreamClientConnection(string host, int port, Func<int> simLatencyProvider)
    {
        _host = host;
        _port = port;
        _simLatencyProvider = simLatencyProvider;
        _connectLoop = Task.Run(() => ConnectLoopAsync(_cts.Token));
    }

    public bool TrySend(PacketType type, ReadOnlySpan<byte> payload, bool dropIfFull = false)
    {
        StreamPeer? peer;
        lock (_gate) peer = _active?.Peer;
        return peer?.TryEnqueue(type, payload, dropIfFull) == true;
    }

    public bool TryDequeue(out IncomingPacket? packet)
    {
        lock (_gate)
        {
            if (_active != null) return _active.Inbox.TryDequeue(out packet);
            packet = null;
            return false;
        }
    }

    private void OnClosed(int generation)
    {
        lock (_gate)
        {
            if (_active?.Generation != generation) return;
            _active = null; // Old callbacks can only enqueue into their own abandoned inbox.
            _status = "Disconnected (retrying...)";
        }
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
                    // StreamPeer starts its loops in its constructor. Hold _gate across
                    // publication: an immediate close cannot race back in before _active exists.
                    var peer = new StreamPeer(gen, candidate, inbox.Enqueue, OnClosed,
                                              Stats, _simLatencyProvider);
                    _generation = gen;
                    _active = new Link(gen, peer, inbox);
                    candidate = null; // ownership transferred
                    _status = $"Connected {_host}:{_port}";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception)
            {
                lock (_gate) if (!_disposed) _status = $"Retry {_host}:{_port}...";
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
            _status = "Disconnected";
        }
        _cts.Cancel();
        peer?.Dispose();
        _ = _connectLoop.ContinueWith(_ => _cts.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
