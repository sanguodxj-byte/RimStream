using System.Buffers;
using System.Security.Cryptography;
using RimCoop.Net;

namespace RimCoop.Mirror;

public readonly record struct CompletedSnapshot(
    long HostEpoch,
    Guid SnapshotId,
    int HostTick,
    byte[] Data,
    byte[] Sha256);

/// <summary>
/// Paced per-peer snapshot chunk sender. Enqueues a bounded number of chunks per tick
/// so large world snapshots never starve Ping/Pong or interactive control packets.
/// </summary>
public sealed class SnapshotSender
{
    public const int DefaultMaxChunksPerPump = 4;

    private sealed class PeerTransfer
    {
        public long HostEpoch { get; }
        public Guid SnapshotId { get; }
        public int HostTick { get; }
        public int ChunkSize { get; }
        public int ChunkCount { get; }
        public byte[] Data { get; }
        public byte[] Sha256 { get; }
        public bool BeginSent { get; set; }
        public int NextChunkIndex { get; set; }

        public PeerTransfer(long hostEpoch, int hostTick, byte[] data, int chunkSize, byte[]? precomputedSha256 = null)
        {
            HostEpoch = hostEpoch;
            SnapshotId = Guid.NewGuid();
            HostTick = hostTick;
            Data = data;
            ChunkSize = chunkSize;
            ChunkCount = (data.Length + chunkSize - 1) / chunkSize;
            Sha256 = precomputedSha256 is { Length: 32 } ? precomputedSha256 : SnapshotProtocol.ComputeSha256(data);
        }
    }

    private readonly Dictionary<int, PeerTransfer> _transfers = new();

    public int ActiveTransferCount => _transfers.Count;


    public Guid QueueSnapshot(int peerId, long hostEpoch, int hostTick, byte[] snapshotBytes, int chunkSize = SnapshotProtocol.DefaultChunkSize) =>
        QueueSnapshot(peerId, hostEpoch, hostTick, snapshotBytes, null, chunkSize);

    public Guid QueueSnapshot(int peerId, long hostEpoch, int hostTick, byte[] snapshotBytes, byte[]? precomputedSha256, int chunkSize = SnapshotProtocol.DefaultChunkSize)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        if (snapshotBytes == null || snapshotBytes.Length == 0 || snapshotBytes.Length > SnapshotProtocol.MaxSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(snapshotBytes));
        if (chunkSize <= 0 || chunkSize > SnapshotProtocol.MaxChunkSize)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));

        var transfer = new PeerTransfer(hostEpoch, hostTick, snapshotBytes, chunkSize, precomputedSha256);
        _transfers[peerId] = transfer;
        return transfer.SnapshotId;
    }

    public bool HasPendingSnapshot(int peerId) => _transfers.ContainsKey(peerId);

    public bool TryGetPeerProgress01(int peerId, out float progress01)
    {
        if (_transfers.TryGetValue(peerId, out var t))
        {
            progress01 = t.ChunkCount > 0 ? Math.Clamp((float)t.NextChunkIndex / t.ChunkCount, 0f, 1f) : 1f;
            return true;
        }
        progress01 = 0f;
        return false;
    }

    public float GetAggregateProgress01()
    {
        if (_transfers.Count == 0) return 0f;
        float sum = 0f;
        foreach (var kv in _transfers)
        {
            var t = kv.Value;
            sum += t.ChunkCount > 0 ? Math.Clamp((float)t.NextChunkIndex / t.ChunkCount, 0f, 1f) : 1f;
        }
        return sum / _transfers.Count;
    }

    public void CancelPeer(int peerId) => _transfers.Remove(peerId);
    public void CancelAll() => _transfers.Clear();

    /// <summary>
    /// Pumps up to maxChunksPerPeer packets for each active peer transfer.
    /// Returns the number of packets enqueued in this call.
    /// </summary>
    public int Pump(Func<int, PacketType, byte[], bool> trySendToPeer, int maxChunksPerPeer = DefaultMaxChunksPerPump) =>
        PumpPaced(trySendToPeer, null, maxChunksPerPeer);

    internal int PumpPaced(Func<int, PacketType, byte[], bool> trySendToPeer, Func<int, bool>? canStream,
        int maxChunksPerPeer = DefaultMaxChunksPerPump)
    {
        ArgumentNullException.ThrowIfNull(trySendToPeer);
        if (_transfers.Count == 0) return 0;

        int sentTotal = 0;
        var completedPeers = new List<int>();

        foreach (var kv in _transfers)
        {
            int peerId = kv.Key;
            var t = kv.Value;

            if (!t.BeginSent)
            {
                var begin = new SnapshotBeginPayload(t.HostEpoch, t.SnapshotId, t.Data.Length, t.ChunkSize, t.ChunkCount, t.HostTick, t.Sha256);
                if (!trySendToPeer(peerId, PacketType.WorldSnapshotBegin, SnapshotProtocol.EncodeBegin(begin)))
                    continue;
                t.BeginSent = true;
                sentTotal++;
            }

            int sentForPeer = 0;
            while (sentForPeer < maxChunksPerPeer && t.NextChunkIndex < t.ChunkCount)
            {
                // A slow receiver must leave room for updates and command acknowledgements.
                if (canStream != null && !canStream(peerId)) break;
                int offset = t.NextChunkIndex * t.ChunkSize;
                int len = Math.Min(t.ChunkSize, t.Data.Length - offset);
                byte[] packet = SnapshotProtocol.EncodeChunk(t.HostEpoch, t.SnapshotId, t.NextChunkIndex, t.Data.AsSpan(offset, len));
                if (!trySendToPeer(peerId, PacketType.WorldSnapshotChunk, packet))
                    break;
                t.NextChunkIndex++;
                sentForPeer++;
                sentTotal++;
            }

            if (t.NextChunkIndex >= t.ChunkCount)
            {
                var end = new SnapshotEndPayload(t.HostEpoch, t.SnapshotId, t.HostTick, t.Sha256);
                if (trySendToPeer(peerId, PacketType.WorldSnapshotEnd, SnapshotProtocol.EncodeEnd(end)))
                {
                    sentTotal++;
                    completedPeers.Add(peerId);
                }
            }
        }

        for (int i = 0; i < completedPeers.Count; i++)
            _transfers.Remove(completedPeers[i]);

        return sentTotal;
    }
}

/// <summary>
/// Client-side snapshot reassembler with strict epoch, chunk-order, size, and SHA-256 verification.
/// </summary>
public sealed class SnapshotReceiver
{
    private long _expectedEpoch;
    private Guid _activeId;
    private int _hostTick;
    private int _chunkSize;
    private int _chunkCount;
    private int _nextChunkIndex;
    private int _receivedBytes;
    private int _totalBytes;
    private bool _receiving;
    private byte[]?[]? _rentedChunks;
    private int[]? _chunkLengths;
    private IncrementalHash? _incrementalSha256;
    private byte[]? _expectedSha256;

    public bool IsReceiving => _receiving;
    public int ReceivedBytes => _receivedBytes;
    public int TotalBytes => _receiving ? _totalBytes : 0;
    public float Progress01 => _receiving && _totalBytes > 0 ? (float)_receivedBytes / _totalBytes : 0f;
    public string? LastError { get; private set; }

    public event Action<CompletedSnapshot>? SnapshotCompleted;
    public event Action<string>? SnapshotFailed;

    public void BindEpoch(long hostEpoch)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        Reset();
        _expectedEpoch = hostEpoch;
    }

    public void Reset()
    {
        _expectedEpoch = 0;
        ClearActive();
        LastError = null;
    }

    public bool HandlePacket(PacketType type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case PacketType.WorldSnapshotBegin:
                HandleBegin(payload);
                return true;
            case PacketType.WorldSnapshotChunk:
                HandleChunk(payload);
                return true;
            case PacketType.WorldSnapshotEnd:
                HandleEnd(payload);
                return true;
            default:
                return false;
        }
    }

    private void HandleBegin(ReadOnlySpan<byte> payload)
    {
        if (!SnapshotProtocol.TryDecodeBegin(payload, out var begin))
        {
            Fail("Malformed WorldSnapshotBegin packet.");
            return;
        }
        if (_expectedEpoch <= 0 || begin.HostEpoch != _expectedEpoch)
            return;

        ClearActive();
        LastError = null;
        _activeId = begin.SnapshotId;
        _hostTick = begin.HostTick;
        _chunkSize = begin.ChunkSize;
        _chunkCount = begin.ChunkCount;
        _nextChunkIndex = 0;
        _receivedBytes = 0;
        _totalBytes = begin.TotalBytes;
        _receiving = true;
        _rentedChunks = begin.ChunkCount > 0 ? new byte[]?[begin.ChunkCount] : Array.Empty<byte[]?>();
        _chunkLengths = begin.ChunkCount > 0 ? new int[begin.ChunkCount] : Array.Empty<int>();
        _incrementalSha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        _expectedSha256 = begin.Sha256;
    }

    private void HandleChunk(ReadOnlySpan<byte> payload)
    {
        if (!SnapshotProtocol.TryReadChunk(payload, out var chunk))
        {
            Fail("Malformed WorldSnapshotChunk packet.");
            return;
        }
        if (!_receiving || _rentedChunks == null || _chunkLengths == null || _incrementalSha256 == null ||
            chunk.HostEpoch != _expectedEpoch || chunk.SnapshotId != _activeId)
            return;

        if (chunk.ChunkIndex != _nextChunkIndex || chunk.ChunkIndex >= _chunkCount)
        {
            Fail($"Out-of-order snapshot chunk: got {chunk.ChunkIndex}, expected {_nextChunkIndex}.");
            return;
        }

        int offset = chunk.ChunkIndex * _chunkSize;
        int expectedLen = Math.Min(_chunkSize, _totalBytes - offset);
        if (chunk.Data.Length != expectedLen)
        {
            Fail($"Unexpected snapshot chunk length: got {chunk.Data.Length}, expected {expectedLen}.");
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(expectedLen);
        chunk.Data.CopyTo(rented.AsSpan(0, expectedLen));
        _rentedChunks[chunk.ChunkIndex] = rented;
        _chunkLengths[chunk.ChunkIndex] = expectedLen;
        _incrementalSha256.AppendData(chunk.Data);
        _receivedBytes += expectedLen;
        _nextChunkIndex++;
    }

    private void HandleEnd(ReadOnlySpan<byte> payload)
    {
        if (!SnapshotProtocol.TryDecodeEnd(payload, out var end))
        {
            Fail("Malformed WorldSnapshotEnd packet.");
            return;
        }
        if (!_receiving || _rentedChunks == null || _chunkLengths == null || _incrementalSha256 == null ||
            _expectedSha256 == null || end.HostEpoch != _expectedEpoch || end.SnapshotId != _activeId)
            return;

        if (_nextChunkIndex != _chunkCount || _receivedBytes != _totalBytes)
        {
            Fail($"Incomplete snapshot: received {_receivedBytes}/{_totalBytes} bytes ({_nextChunkIndex}/{_chunkCount} chunks).");
            return;
        }

        if (!CryptographicOperations.FixedTimeEquals(end.Sha256, _expectedSha256))
        {
            Fail("Snapshot end SHA-256 does not match begin header.");
            return;
        }

        byte[] actualSha = _incrementalSha256.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(actualSha, _expectedSha256))
        {
            Fail("Snapshot payload SHA-256 verification failed.");
            return;
        }

        byte[] assembled = _totalBytes > 0 ? new byte[_totalBytes] : Array.Empty<byte>();
        int destOffset = 0;
        for (int i = 0; i < _chunkCount; i++)
        {
            int len = _chunkLengths[i];
            if (len > 0 && _rentedChunks[i] is { } page)
            {
                page.AsSpan(0, len).CopyTo(assembled.AsSpan(destOffset, len));
                destOffset += len;
            }
        }

        var completed = new CompletedSnapshot(_expectedEpoch, _activeId, end.HostTick, assembled, actualSha);
        ClearActive();
        SnapshotCompleted?.Invoke(completed);
    }

    private void Fail(string reason)
    {
        ClearActive();
        LastError = reason;
        SnapshotFailed?.Invoke(reason);
    }

    private void ClearActive()
    {
        if (_rentedChunks != null)
        {
            for (int i = 0; i < _rentedChunks.Length; i++)
            {
                if (_rentedChunks[i] is { } rented)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    _rentedChunks[i] = null;
                }
            }
        }
        _incrementalSha256?.Dispose();
        _incrementalSha256 = null;
        _rentedChunks = null;
        _chunkLengths = null;
        _activeId = Guid.Empty;
        _hostTick = 0;
        _chunkSize = 0;
        _chunkCount = 0;
        _nextChunkIndex = 0;
        _receivedBytes = 0;
        _totalBytes = 0;
        _receiving = false;
        _expectedSha256 = null;
    }
}
