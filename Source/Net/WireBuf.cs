using System.Buffers.Binary;
using System.Text;

namespace RimStream.Net;

/// <summary>
/// Pure-.NET bounded binary wire read/write primitives for RimStream codecs.
/// Zero Verse/Unity dependency so offline suites (NetChecks, MirrorChecks, SyncChecks, CommandChecks)
/// share exact bounds validation.
/// </summary>
public static class WireBuf
{
    public static bool ValidateCount(int count, int min, int max) => count >= min && count <= max;

    public static void WriteString(BinaryWriter writer, string? value, int maxBytes = 65535)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (string.IsNullOrEmpty(value))
        {
            writer.Write(0);
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > maxBytes)
            bytes = TruncateUtf8Bytes(bytes, maxBytes);

        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    public static void WriteUInt16String(BinaryWriter writer, string? value, int maxBytes = ushort.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (string.IsNullOrEmpty(value))
        {
            writer.Write((ushort)0);
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int cap = Math.Min(maxBytes, ushort.MaxValue);
        if (bytes.Length > cap)
            bytes = TruncateUtf8Bytes(bytes, cap);

        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    public static bool TryReadString(BinaryReader reader, out string value, int maxBytes = 65535)
    {
        value = string.Empty;
        if (reader.BaseStream.Length - reader.BaseStream.Position < 4)
            return false;

        int len = reader.ReadInt32();
        if (len < 0 || len > maxBytes || reader.BaseStream.Length - reader.BaseStream.Position < len)
            return false;

        if (len == 0)
            return true;

        byte[] bytes = reader.ReadBytes(len);
        if (bytes.Length != len)
            return false;

        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    public static bool TryReadUInt16String(BinaryReader reader, out string value, int maxBytes = ushort.MaxValue)
    {
        value = string.Empty;
        if (reader.BaseStream.Length - reader.BaseStream.Position < 2)
            return false;

        ushort len = reader.ReadUInt16();
        if (len > maxBytes || reader.BaseStream.Length - reader.BaseStream.Position < len)
            return false;

        if (len == 0)
            return true;

        byte[] bytes = reader.ReadBytes(len);
        if (bytes.Length != len)
            return false;

        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    public static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> data, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (data.Length > maxBytes)
            throw new InvalidDataException($"Payload bytes ({data.Length}) exceed limit ({maxBytes}).");
        writer.Write(data.Length);
        if (data.Length > 0)
            writer.Write(data);
    }

    public static bool TryReadBytes(BinaryReader reader, out byte[] data, int maxBytes)
    {
        data = Array.Empty<byte>();
        if (reader.BaseStream.Length - reader.BaseStream.Position < 4)
            return false;

        int len = reader.ReadInt32();
        if (len < 0 || len > maxBytes || reader.BaseStream.Length - reader.BaseStream.Position < len)
            return false;

        if (len == 0)
            return true;

        byte[] read = reader.ReadBytes(len);
        if (read.Length != len)
            return false;

        data = read;
        return true;
    }

    public static int ReadInt32LittleEndian(ReadOnlySpan<byte> span) =>
        BinaryPrimitives.ReadInt32LittleEndian(span);

    private static byte[] TruncateUtf8Bytes(byte[] utf8, int maxBytes)
    {
        int len = Math.Min(utf8.Length, maxBytes);
        while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
        if (len > 0 && (utf8[len - 1] & 0x80) != 0) len--;
        byte[] trimmed = new byte[len];
        Buffer.BlockCopy(utf8, 0, trimmed, 0, len);
        return trimmed;
    }
}
