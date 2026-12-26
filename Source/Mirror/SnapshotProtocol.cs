using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RimCoop.Mirror;

public readonly record struct SnapshotBeginPayload(
    long HostEpoch,
    Guid SnapshotId,
    int TotalBytes,
    int ChunkSize,
    int ChunkCount,
    int HostTick,
    byte[] Sha256);

public readonly record struct SnapshotChunkPayload(
    long HostEpoch,
    Guid SnapshotId,
    int ChunkIndex,
    byte[] Data);

public readonly record struct SnapshotEndPayload(
    long HostEpoch,
    Guid SnapshotId,
    int HostTick,
    byte[] Sha256);

/// <summary>
/// Bounded binary wire codec for PacketType.WorldSnapshotBegin (10),
/// WorldSnapshotChunk (11), and WorldSnapshotEnd (12).
/// </summary>
public static class SnapshotProtocol
{
    public const byte WireVersion = 1;
    public const int DefaultChunkSize = 256 * 1024; // 256 KiB
    public const int MaxChunkSize = 512 * 1024;     // 512 KiB
    public const int MaxSnapshotBytes = 128 * 1024 * 1024; // 128 MiB
    public const int Sha256Bytes = 32;

    public const int BeginBytes = 1 + 8 + 16 + 4 + 4 + 4 + 4 + Sha256Bytes; // 73 bytes
    public const int ChunkHeaderBytes = 1 + 8 + 16 + 4 + 4;                 // 33 bytes
    public const int EndBytes = 1 + 8 + 16 + 4 + Sha256Bytes;               // 61 bytes

    public const int DefaultMinimumCompressBytes = 1024;

    public static byte[] ComputeSha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static bool IsGzipWirePayload(ReadOnlySpan<byte> data) =>
        data.Length >= 18 && data[0] == 0x1F && data[1] == 0x8B && data[2] == 0x08;

    /// <summary>
    /// Compresses raw UTF-8 snapshot XML with GZip (Fastest) for wire transfer when doing so
    /// shrinks the payload. Self-identifies via standard GZip magic bytes (0x1F 0x8B 0x08),
    /// remaining unambiguous against UTF-8 XML ('&lt;' or UTF-8 BOM).
    /// </summary>
    public static byte[] CompressPayloadForWire(byte[] rawBytes, int minBytesToCompress = DefaultMinimumCompressBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        if (rawBytes.Length < Math.Max(64, minBytesToCompress) || IsGzipWirePayload(rawBytes))
            return rawBytes;

        int initialCap = Math.Clamp(rawBytes.Length / 6, 4096, 16 * 1024 * 1024);
        using var ms = new MemoryStream(initialCap);
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(rawBytes, 0, rawBytes.Length);
        }
        if (ms.Length <= 0 || ms.Length >= rawBytes.Length || ms.Length > MaxSnapshotBytes)
            return rawBytes;
        return ms.ToArray();
    }

    /// <summary>
    /// Decompresses a GZip-compressed wire snapshot payload with strict <paramref name="maxDecompressedBytes"/>
    /// enforcement against zip bombs. Returns uncompressed payloads as-is with zero allocation.
    /// </summary>
    public static bool TryDecompressWirePayload(
        byte[] wireBytes,
        out byte[] rawBytes,
        int maxDecompressedBytes = MaxSnapshotBytes)
    {
        rawBytes = Array.Empty<byte>();
        if (wireBytes == null || wireBytes.Length == 0 || maxDecompressedBytes <= 0)
            return false;

        if (!IsGzipWirePayload(wireBytes))
        {
            if (wireBytes.Length > maxDecompressedBytes)
                return false;
            rawBytes = wireBytes;
            return true;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var input = new MemoryStream(wireBytes, writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
            int initialCap = (int)Math.Clamp((long)wireBytes.Length * 6L, 4096L, Math.Min(maxDecompressedBytes, 64 * 1024 * 1024));
            using var output = new MemoryStream(initialCap);
            long total = 0;
            int read;
            while ((read = gz.Read(scratch, 0, scratch.Length)) > 0)
            {
                total += read;
                if (total > maxDecompressedBytes)
                    return false;
                output.Write(scratch, 0, read);
            }
            if (total <= 0)
                return false;
            rawBytes = output.ToArray();
            return true;
        }
        catch
        {
            rawBytes = Array.Empty<byte>();
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public static byte[] EncodeBegin(in SnapshotBeginPayload p)
    {
        if (p.HostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.SnapshotId == Guid.Empty) throw new ArgumentException("Empty SnapshotId.", nameof(p));
        if (p.TotalBytes <= 0 || p.TotalBytes > MaxSnapshotBytes) throw new ArgumentOutOfRangeException(nameof(p));
        if (p.ChunkSize <= 0 || p.ChunkSize > MaxChunkSize) throw new ArgumentOutOfRangeException(nameof(p));
        int expectedChunks = (p.TotalBytes + p.ChunkSize - 1) / p.ChunkSize;
        if (p.ChunkCount != expectedChunks) throw new ArgumentException("ChunkCount mismatch.", nameof(p));
        if (p.Sha256 == null || p.Sha256.Length != Sha256Bytes) throw new ArgumentException("Invalid SHA-256.", nameof(p));

        byte[] buf = new byte[BeginBytes];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(s[1..9], p.HostEpoch);
        p.SnapshotId.TryWriteBytes(s[9..25]);
        BinaryPrimitives.WriteInt32LittleEndian(s[25..29], p.TotalBytes);
        BinaryPrimitives.WriteInt32LittleEndian(s[29..33], p.ChunkSize);
        BinaryPrimitives.WriteInt32LittleEndian(s[33..37], p.ChunkCount);
        BinaryPrimitives.WriteInt32LittleEndian(s[37..41], p.HostTick);
        p.Sha256.CopyTo(s[41..]);
        return buf;
    }

    public static bool TryDecodeBegin(ReadOnlySpan<byte> s, out SnapshotBeginPayload payload)
    {
        payload = default;
        if (s.Length != BeginBytes || s[0] != WireVersion) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s[1..9]);
        var id = new Guid(s[9..25]);
        int totalBytes = BinaryPrimitives.ReadInt32LittleEndian(s[25..29]);
        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(s[29..33]);
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(s[33..37]);
        int hostTick = BinaryPrimitives.ReadInt32LittleEndian(s[37..41]);
        if (epoch <= 0 || id == Guid.Empty) return false;
        if (totalBytes <= 0 || totalBytes > MaxSnapshotBytes) return false;
        if (chunkSize <= 0 || chunkSize > MaxChunkSize) return false;
        int expectedChunks = (totalBytes + chunkSize - 1) / chunkSize;
        if (chunkCount != expectedChunks || hostTick < 0) return false;

        payload = new SnapshotBeginPayload(epoch, id, totalBytes, chunkSize, chunkCount, hostTick, s[41..].ToArray());
        return true;
    }

    public static byte[] EncodeChunk(long hostEpoch, Guid snapshotId, int chunkIndex, ReadOnlySpan<byte> data)
    {
        if (hostEpoch <= 0 || snapshotId == Guid.Empty || chunkIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(chunkIndex));
        if (data.Length <= 0 || data.Length > MaxChunkSize)
            throw new ArgumentOutOfRangeException(nameof(data));

        byte[] buf = new byte[ChunkHeaderBytes + data.Length];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(s[1..9], hostEpoch);
        snapshotId.TryWriteBytes(s[9..25]);
        BinaryPrimitives.WriteInt32LittleEndian(s[25..29], chunkIndex);
        BinaryPrimitives.WriteInt32LittleEndian(s[29..33], data.Length);
        data.CopyTo(s[ChunkHeaderBytes..]);
        return buf;
    }

    public static bool TryDecodeChunk(ReadOnlySpan<byte> s, out SnapshotChunkPayload payload)
    {
        payload = default;
        if (!TryReadChunk(s, out var chunk)) return false;
        payload = new SnapshotChunkPayload(chunk.HostEpoch, chunk.SnapshotId, chunk.ChunkIndex, chunk.Data.ToArray());
        return true;
    }

    internal readonly ref struct ChunkView(long epoch, Guid id, int index, ReadOnlySpan<byte> data)
    {
        internal readonly long HostEpoch = epoch;
        internal readonly Guid SnapshotId = id;
        internal readonly int ChunkIndex = index;
        internal readonly ReadOnlySpan<byte> Data = data;
    }

    internal static bool TryReadChunk(ReadOnlySpan<byte> s, out ChunkView payload)
    {
        payload = default;
        if (s.Length <= ChunkHeaderBytes || s[0] != WireVersion) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s[1..9]);
        var id = new Guid(s[9..25]);
        int chunkIndex = BinaryPrimitives.ReadInt32LittleEndian(s[25..29]);
        int dataLen = BinaryPrimitives.ReadInt32LittleEndian(s[29..33]);
        if (epoch <= 0 || id == Guid.Empty || chunkIndex < 0) return false;
        if (dataLen <= 0 || dataLen > MaxChunkSize || s.Length != ChunkHeaderBytes + dataLen) return false;

        payload = new ChunkView(epoch, id, chunkIndex, s[ChunkHeaderBytes..]);
        return true;
    }

    public static byte[] EncodeEnd(in SnapshotEndPayload p)
    {
        if (p.HostEpoch <= 0 || p.SnapshotId == Guid.Empty || p.HostTick < 0)
            throw new ArgumentOutOfRangeException(nameof(p));
        if (p.Sha256 == null || p.Sha256.Length != Sha256Bytes)
            throw new ArgumentException("Invalid SHA-256.", nameof(p));

        byte[] buf = new byte[EndBytes];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        BinaryPrimitives.WriteInt64LittleEndian(s[1..9], p.HostEpoch);
        p.SnapshotId.TryWriteBytes(s[9..25]);
        BinaryPrimitives.WriteInt32LittleEndian(s[25..29], p.HostTick);
        p.Sha256.CopyTo(s[29..]);
        return buf;
    }

    public static bool TryDecodeEnd(ReadOnlySpan<byte> s, out SnapshotEndPayload payload)
    {
        payload = default;
        if (s.Length != EndBytes || s[0] != WireVersion) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s[1..9]);
        var id = new Guid(s[9..25]);
        int hostTick = BinaryPrimitives.ReadInt32LittleEndian(s[25..29]);
        if (epoch <= 0 || id == Guid.Empty || hostTick < 0) return false;

        payload = new SnapshotEndPayload(epoch, id, hostTick, s[29..].ToArray());
        return true;
    }
}
