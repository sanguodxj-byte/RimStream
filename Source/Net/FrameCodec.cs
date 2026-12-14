using System.Buffers;
using System.Buffers.Binary;
using K4os.Compression.LZ4;

namespace RimStream.Net;

public static class FrameCodec
{
    // Wire format: [int32 wireBodyLen][byte packetType][byte flags][wireBody]
    // flags:
    //   0x00 (FlagNone)              -> raw uncompressed wireBody
    //   0x01 (FlagCompressed)        -> [int32 rawLen][stateless LZ4 block]
    //   0x02 (FlagChainedCompressed) -> [int32 rawLen][64 KiB chained-dictionary LZ4 block] (StatefulFrameCodec)
    //   0x04 (FlagChainedRawInject)  -> raw uncompressed wireBody injected into 64 KiB chained dictionary
    public const int HeaderSize = 6;
    public const int MaxRawPayloadBytes = 32 * 1024 * 1024;
    public const byte FlagNone = 0;
    public const byte FlagCompressed = 1;
    public const byte FlagChainedCompressed = 2;
    public const byte FlagChainedRawInject = 4;
    public const byte KnownFlagsMask = FlagCompressed | FlagChainedCompressed | FlagChainedRawInject;
    private const int MinCompressBytes = 128;

    public static bool IsControlPacket(PacketType type) =>
        PacketDescriptor.IsControl(type);

    public static void ValidateFlags(byte flags)
    {
        if ((flags & ~KnownFlagsMask) != 0 || (flags & (flags - 1)) != 0)
            throw new InvalidDataException($"Invalid frame flags: 0x{flags:X2}.");
    }

    public static byte[] Encode(PacketType type, ReadOnlySpan<byte> rawPayload, out int wireBytes)
    {
        if (rawPayload.Length > MaxRawPayloadBytes)
            throw new InvalidDataException($"Payload exceeds max allowed size ({rawPayload.Length} > {MaxRawPayloadBytes}).");

        if (rawPayload.Length >= MinCompressBytes)
        {
            int maxCompressed = LZ4Codec.MaximumOutputSize(rawPayload.Length);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(maxCompressed);
            try
            {
                int encodedLen = LZ4Codec.Encode(rawPayload, scratch.AsSpan(0, maxCompressed), LZ4Level.L00_FAST);
                if (encodedLen > 0 && 4 + encodedLen < rawPayload.Length)
                {
                    int bodyLen = 4 + encodedLen;
                    wireBytes = HeaderSize + bodyLen;
                    byte[] compressedFrame = new byte[wireBytes];
                    BinaryPrimitives.WriteInt32LittleEndian(compressedFrame.AsSpan(0, 4), bodyLen);
                    compressedFrame[4] = (byte)type;
                    compressedFrame[5] = FlagCompressed;
                    BinaryPrimitives.WriteInt32LittleEndian(compressedFrame.AsSpan(HeaderSize, 4), rawPayload.Length);
                    scratch.AsSpan(0, encodedLen).CopyTo(compressedFrame.AsSpan(HeaderSize + 4));
                    return compressedFrame;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        wireBytes = HeaderSize + rawPayload.Length;
        byte[] frame = new byte[wireBytes];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), rawPayload.Length);
        frame[4] = (byte)type;
        frame[5] = FlagNone;
        rawPayload.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    public static byte[] DecodeBody(byte flags, ReadOnlySpan<byte> wireBody)
    {
        ValidateFlags(flags);

        if (flags == FlagChainedCompressed || flags == FlagChainedRawInject)
            throw new InvalidDataException($"Stateful chained LZ4 frame (0x{flags:X2}) requires a StatefulFrameCodec instance.");

        if (flags == FlagNone)
        {
            if (wireBody.Length > MaxRawPayloadBytes)
                throw new InvalidDataException($"Uncompressed payload exceeds limit ({wireBody.Length}).");
            return wireBody.ToArray();
        }

        if (wireBody.Length < 4)
            throw new InvalidDataException("Truncated compressed payload header.");

        int rawLen = BinaryPrimitives.ReadInt32LittleEndian(wireBody[..4]);
        if (rawLen < 0 || rawLen > MaxRawPayloadBytes)
            throw new InvalidDataException($"Invalid decompressed payload length: {rawLen}.");

        if (rawLen == 0)
            return Array.Empty<byte>();

        byte[] output = new byte[rawLen];
        int decoded = LZ4Codec.Decode(wireBody[4..], output);
        if (decoded != rawLen)
            throw new InvalidDataException($"LZ4 decoded length mismatch ({decoded} != {rawLen}).");

        return output;
    }
}
