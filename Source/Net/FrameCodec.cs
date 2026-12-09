using System.Buffers.Binary;
using K4os.Compression.LZ4;

namespace RimStream.Net;

public static class FrameCodec
{
    // Wire format: [int32 compressedPayloadLen][byte packetType][byte flags (bit0=lz4)][payload...]
    public const int HeaderSize = 6;
    private const byte FlagCompressed = 1;
    private const int MinCompressBytes = 128;

    public static byte[] Encode(PacketType type, ReadOnlySpan<byte> rawPayload, out int compressedSize)
    {
        bool useLz4 = rawPayload.Length >= MinCompressBytes;
        byte[] body;
        byte flags = 0;

        if (useLz4)
        {
            body = LZ4Pickler.Pickle(rawPayload, LZ4Level.L00_FAST);
            if (body.Length < rawPayload.Length)
            {
                flags = FlagCompressed;
            }
            else
            {
                body = rawPayload.ToArray();
            }
        }
        else
        {
            body = rawPayload.ToArray();
        }

        compressedSize = HeaderSize + body.Length;
        byte[] frame = new byte[compressedSize];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), body.Length);
        frame[4] = (byte)type;
        frame[5] = flags;
        Buffer.BlockCopy(body, 0, frame, HeaderSize, body.Length);
        return frame;
    }

    public static byte[] DecodeBody(byte flags, ReadOnlySpan<byte> wireBody)
    {
        if ((flags & FlagCompressed) != 0)
        {
            return LZ4Pickler.Unpickle(wireBody);
        }
        return wireBody.ToArray();
    }
}
