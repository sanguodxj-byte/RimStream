using System.Buffers;
using System.Buffers.Binary;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Encoders;

namespace RimStream.Net;

/// <summary>
/// Per-connection stateful frame encoder/decoder using a 64 KiB rolling LZ4 chained dictionary
/// (<see cref="LZ4Encoder.Create"/> / <see cref="LZ4Decoder.Create"/> with <c>chaining: true</c>).
///
/// Invariants:
/// 1. Control packets (&lt; <see cref="PacketType.WorldSnapshotBegin"/>), tiny packets (&lt; 48 B),
///    and bulk chunks (&gt; 64 KiB, e.g. 256 KiB <see cref="PacketType.WorldSnapshotChunk"/>) bypass the
///    chained dictionary and use stateless framing (<see cref="FrameCodec.FlagNone"/> or
///    <see cref="FrameCodec.FlagCompressed"/>), keeping handshake raw-socket compatible and preventing
///    bulk snapshot chunks from evicting hot incremental Scribe XML / pose dictionary history.
/// 2. Eligible packets (48 B .. 64 KiB) advance the encoder ring under <c>_encodeLock</c>. When a block
///    is incompressible, <see cref="FrameCodec.FlagChainedRawInject"/> instructs the peer decoder to
///    <see cref="LZ4EncoderExtensions.Inject"/> the raw bytes so encoder and decoder dictionaries remain
///    byte-for-byte identical across the TCP connection's lifetime.
/// 3. Native/pinned ring buffers allocated by K4os are deterministically released on <see cref="Dispose"/>.
/// </summary>
public sealed class StatefulFrameCodec : IDisposable
{
    public const int ChainedBlockSize = 64 * 1024;
    public const int ChainedExtraBlocks = 4;
    public const int MinChainedCompressBytes = 48;

    private readonly object _encodeLock = new();
    private readonly object _decodeLock = new();
    private ILZ4Encoder? _encoder;
    private ILZ4Decoder? _decoder;
    private bool _disposed;

    public byte[] Encode(PacketType type, ReadOnlySpan<byte> rawPayload, out int wireBytes)
    {
        if (rawPayload.Length > FrameCodec.MaxRawPayloadBytes)
            throw new InvalidDataException($"Payload exceeds max allowed size ({rawPayload.Length} > {FrameCodec.MaxRawPayloadBytes}).");

        if (FrameCodec.IsControlPacket(type) ||
            rawPayload.Length < MinChainedCompressBytes ||
            rawPayload.Length > ChainedBlockSize)
        {
            return FrameCodec.Encode(type, rawPayload, out wireBytes);
        }

        int maxCompressed = LZ4Codec.MaximumOutputSize(rawPayload.Length);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(maxCompressed);
        try
        {
            lock (_encodeLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _encoder ??= LZ4Encoder.Create(
                    chaining: true,
                    LZ4Level.L00_FAST,
                    ChainedBlockSize,
                    ChainedExtraBlocks);

                var action = _encoder.TopupAndEncode(
                    rawPayload,
                    scratch.AsSpan(0, maxCompressed),
                    forceEncode: true,
                    allowCopy: true,
                    out int loaded,
                    out int encoded);

                if (loaded != rawPayload.Length)
                    throw new InvalidOperationException($"Chained LZ4 encoder partial load ({loaded} != {rawPayload.Length}).");

                if (action == EncoderAction.Encoded && encoded > 0 && 4 + encoded < rawPayload.Length)
                {
                    int bodyLen = 4 + encoded;
                    wireBytes = FrameCodec.HeaderSize + bodyLen;
                    byte[] frame = new byte[wireBytes];
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLen);
                    frame[4] = (byte)type;
                    frame[5] = FrameCodec.FlagChainedCompressed;
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(FrameCodec.HeaderSize, 4), rawPayload.Length);
                    scratch.AsSpan(0, encoded).CopyTo(frame.AsSpan(FrameCodec.HeaderSize + 4));
                    return frame;
                }
                else
                {
                    // Encoder dictionary ring was still topped up with rawPayload; receiver must Inject(rawPayload).
                    int bodyLen = rawPayload.Length;
                    wireBytes = FrameCodec.HeaderSize + bodyLen;
                    byte[] frame = new byte[wireBytes];
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLen);
                    frame[4] = (byte)type;
                    frame[5] = FrameCodec.FlagChainedRawInject;
                    rawPayload.CopyTo(frame.AsSpan(FrameCodec.HeaderSize));
                    return frame;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public byte[] DecodeBody(byte flags, ReadOnlySpan<byte> wireBody)
    {
        FrameCodec.ValidateFlags(flags);

        if (flags == FrameCodec.FlagNone || flags == FrameCodec.FlagCompressed)
            return FrameCodec.DecodeBody(flags, wireBody);

        if (flags == FrameCodec.FlagChainedRawInject)
        {
            if (wireBody.Length <= 0 || wireBody.Length > ChainedBlockSize)
                throw new InvalidDataException($"Invalid chained raw-inject payload length: {wireBody.Length}.");

            byte[] output = wireBody.ToArray();
            lock (_decodeLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _decoder ??= LZ4Decoder.Create(
                    chaining: true,
                    ChainedBlockSize,
                    ChainedExtraBlocks);

                int injected = _decoder.Inject(output, 0, output.Length);
                if (injected != output.Length)
                    throw new InvalidDataException($"Chained LZ4 dictionary inject mismatch ({injected} != {output.Length}).");
            }
            return output;
        }

        if (flags == FrameCodec.FlagChainedCompressed)
        {
            if (wireBody.Length < 4)
                throw new InvalidDataException("Truncated chained compressed payload header.");

            int rawLen = BinaryPrimitives.ReadInt32LittleEndian(wireBody[..4]);
            if (rawLen <= 0 || rawLen > ChainedBlockSize)
                throw new InvalidDataException($"Invalid chained decompressed payload length: {rawLen}.");

            byte[] output = new byte[rawLen];
            lock (_decodeLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _decoder ??= LZ4Decoder.Create(
                    chaining: true,
                    ChainedBlockSize,
                    ChainedExtraBlocks);

                bool ok = _decoder.DecodeAndDrain(wireBody[4..], output, out int decoded);
                if (!ok || decoded != rawLen)
                    throw new InvalidDataException($"Chained LZ4 decoded length mismatch (ok={ok}, {decoded} != {rawLen}).");
            }
            return output;
        }

        throw new InvalidDataException($"Unsupported frame flags: 0x{flags:X2}.");
    }

    public void Dispose()
    {
        ILZ4Encoder? enc;
        ILZ4Decoder? dec;

        lock (_encodeLock)
        {
            _disposed = true;
            enc = _encoder;
            _encoder = null;
        }

        lock (_decodeLock)
        {
            _disposed = true;
            dec = _decoder;
            _decoder = null;
        }

        enc?.Dispose();
        dec?.Dispose();
    }
}
