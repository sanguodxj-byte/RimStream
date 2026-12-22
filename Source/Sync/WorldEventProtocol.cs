using System.Buffers.Binary;
using System.Text;

namespace RimCoop.Sync;

public enum WorldEventKind : byte
{
    LetterReceive = 1,
    LetterRemove = 2,
    QuestManagerScribe = 3,
    QuestAction = 4,
    DialogOpen = 5,
    DialogOptionInvoke = 6,
    DialogClose = 7,
    PlayLogEntryAdded = 8
}

public enum QuestActionKind : byte
{
    Accept = 1,
    Dismiss = 2
}

public readonly record struct DialogOptionInfo(
    int Index,
    string Text,
    bool Disabled,
    string DisabledReason,
    bool ResolveTree);

public readonly record struct WorldEventMessage(
    long HostEpoch,
    WorldEventKind Kind,
    int PrimaryId,
    int SecondaryId,
    int MapId,
    int CellX,
    int CellZ,
    bool Flag,
    string DefName,
    string Title,
    string Text,
    IReadOnlyList<DialogOptionInfo>? Options = null);

/// <summary>
/// Binary wire codec for Item 10: LetterStack, QuestManager, and Dialog_NodeTree / DiaNode sync.
/// Pure managed code with zero Unity/RimWorld dependencies so SyncChecks can verify it offline.
/// </summary>
public static class WorldEventProtocol
{
    private const int MaxStringBytes = 16 * 1024 * 1024;
    private const int MaxOptions = 64;

    public static byte[] Encode(in WorldEventMessage msg)
    {
        byte[] defBytes = EncodeStr(msg.DefName);
        byte[] titleBytes = EncodeStr(msg.Title);
        byte[] textBytes = EncodeStr(msg.Text);
        var opts = msg.Options;
        int optCount = opts != null ? Math.Min(opts.Count, MaxOptions) : 0;

        int optSize = 2;
        byte[][]? optTextBytes = null;
        byte[][]? optReasonBytes = null;
        if (optCount > 0 && opts != null)
        {
            optTextBytes = new byte[optCount][];
            optReasonBytes = new byte[optCount][];
            for (int i = 0; i < optCount; i++)
            {
                optTextBytes[i] = EncodeStr(opts[i].Text);
                optReasonBytes[i] = EncodeStr(opts[i].DisabledReason);
                optSize += 4 + 1 + 1 + 4 + optTextBytes[i].Length + 4 + optReasonBytes[i].Length;
            }
        }

        int total = 8 + 1 + 4 + 4 + 4 + 4 + 4 + 1
                  + 4 + defBytes.Length
                  + 4 + titleBytes.Length
                  + 4 + textBytes.Length
                  + optSize;

        byte[] buf = new byte[total];
        int o = 0;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(o, 8), msg.HostEpoch); o += 8;
        buf[o++] = (byte)msg.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), msg.PrimaryId); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), msg.SecondaryId); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), msg.MapId); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), msg.CellX); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), msg.CellZ); o += 4;
        buf[o++] = msg.Flag ? (byte)1 : (byte)0;

        WriteBytes(buf, ref o, defBytes);
        WriteBytes(buf, ref o, titleBytes);
        WriteBytes(buf, ref o, textBytes);

        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o, 2), (ushort)optCount); o += 2;
        if (optCount > 0 && opts != null && optTextBytes != null && optReasonBytes != null)
        {
            for (int i = 0; i < optCount; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), opts[i].Index); o += 4;
                buf[o++] = opts[i].Disabled ? (byte)1 : (byte)0;
                buf[o++] = opts[i].ResolveTree ? (byte)1 : (byte)0;
                WriteBytes(buf, ref o, optTextBytes[i]);
                WriteBytes(buf, ref o, optReasonBytes[i]);
            }
        }

        return buf;
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out WorldEventMessage msg)
    {
        msg = default;
        if (payload.Length < 8 + 1 + 20 + 1 + 12 + 2) return false;
        int o = 0;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(o, 8)); o += 8;
        byte kindByte = payload[o++];
        if (kindByte < (byte)WorldEventKind.LetterReceive || kindByte > (byte)WorldEventKind.PlayLogEntryAdded)
            return false;

        int primaryId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
        int secondaryId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
        int cellX = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
        int cellZ = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
        bool flag = payload[o++] != 0;

        if (!TryReadStr(payload, ref o, out string defName)) return false;
        if (!TryReadStr(payload, ref o, out string title)) return false;
        if (!TryReadStr(payload, ref o, out string text)) return false;

        if (o + 2 > payload.Length) return false;
        int optCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(o, 2)); o += 2;
        if (optCount > MaxOptions) return false;

        List<DialogOptionInfo>? options = null;
        if (optCount > 0)
        {
            options = new List<DialogOptionInfo>(optCount);
            for (int i = 0; i < optCount; i++)
            {
                if (o + 6 > payload.Length) return false;
                int idx = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(o, 4)); o += 4;
                bool disabled = payload[o++] != 0;
                bool resolveTree = payload[o++] != 0;
                if (!TryReadStr(payload, ref o, out string optText)) return false;
                if (!TryReadStr(payload, ref o, out string optReason)) return false;
                options.Add(new DialogOptionInfo(idx, optText, disabled, optReason, resolveTree));
            }
        }

        msg = new WorldEventMessage(
            epoch,
            (WorldEventKind)kindByte,
            primaryId,
            secondaryId,
            mapId,
            cellX,
            cellZ,
            flag,
            defName,
            title,
            text,
            options);
        return true;
    }

    private static byte[] EncodeStr(string? s) =>
        string.IsNullOrEmpty(s) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(s);

    private static void WriteBytes(byte[] buf, ref int offset, byte[] data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), data.Length);
        offset += 4;
        if (data.Length > 0)
        {
            Buffer.BlockCopy(data, 0, buf, offset, data.Length);
            offset += data.Length;
        }
    }

    private static bool TryReadStr(ReadOnlySpan<byte> payload, ref int offset, out string value)
    {
        value = string.Empty;
        if (offset + 4 > payload.Length) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (len < 0 || len > MaxStringBytes || offset + len > payload.Length) return false;
        if (len > 0)
        {
            value = Encoding.UTF8.GetString(payload.Slice(offset, len));
            offset += len;
        }
        return true;
    }
}
