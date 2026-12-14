using System.Buffers.Binary;
using System.Text;
using RimStream.Gameplay;

namespace RimStream.Commands;

public enum CommandOp : byte
{
    None = 0,
    MovePawn = 1,
    PlaceWall = 2,
    CancelWall = 3
}

public readonly record struct ClientCommandPacket(long HostEpoch, long Sequence, ColonyOrder Order);
public readonly record struct CommandAckPacket(long HostEpoch, long ThroughSequence);

/// <summary>
/// Compact, bounded binary codec for PacketType.ClientCommand (30),
/// PacketType.CommandReceipt (31), and PacketType.CommandAck (32).
/// Zero reflection / CLR deserialization.
/// </summary>
public static class CommandWireCodec
{
    public const byte WireVersion = 1;
    public const int MaxDefNameLength = 64;
    public const int CommandHeaderBytes = 36;
    public const int MaxCommandBytes = CommandHeaderBytes + MaxDefNameLength; // 100 bytes
    public const int ReceiptBytes = 32;
    public const int AckBytes = 18;

    public static bool IsValidDefName(string? value, bool allowEmpty)
    {
        if (value == null || value.Length > MaxDefNameLength) return false;
        if (!allowEmpty && value.Length == 0) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
                return false;
        }
        return true;
    }

    public static byte[] EncodeCommand(long hostEpoch, long sequence, ColonyOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        if (sequence <= 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        if (order.MapId < 0 || order.X < 0 || order.Z < 0)
            throw new ArgumentOutOfRangeException(nameof(order));

        CommandOp op;
        int thingId;
        bool queue;
        string stuffDef;

        switch (order)
        {
            case ColonyOrder.MovePawn m:
                if (m.PawnId < 0) throw new ArgumentOutOfRangeException(nameof(order));
                op = CommandOp.MovePawn;
                thingId = m.PawnId;
                queue = m.Queue;
                stuffDef = string.Empty;
                break;
            case ColonyOrder.PlaceWall p:
                if (!IsValidDefName(p.StuffDefName, allowEmpty: false))
                    throw new ArgumentException("Invalid StuffDefName.", nameof(order));
                op = CommandOp.PlaceWall;
                thingId = -1;
                queue = false;
                stuffDef = p.StuffDefName;
                break;
            case ColonyOrder.CancelWall c:
                if (c.BlueprintId < 0) throw new ArgumentOutOfRangeException(nameof(order));
                op = CommandOp.CancelWall;
                thingId = c.BlueprintId;
                queue = false;
                stuffDef = string.Empty;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(order));
        }

        int defLen = stuffDef.Length;
        byte[] buf = new byte[CommandHeaderBytes + defLen];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        s[1] = (byte)op;
        s[2] = queue ? (byte)1 : (byte)0;
        s[3] = (byte)defLen;
        BinaryPrimitives.WriteInt64LittleEndian(s[4..12], hostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(s[12..20], sequence);
        BinaryPrimitives.WriteInt32LittleEndian(s[20..24], order.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..28], order.X);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..32], order.Z);
        BinaryPrimitives.WriteInt32LittleEndian(s[32..36], thingId);
        if (defLen > 0)
            Encoding.ASCII.GetBytes(stuffDef, s[CommandHeaderBytes..]);
        return buf;
    }

    public static bool TryDecodeCommand(ReadOnlySpan<byte> s, out ClientCommandPacket packet)
    {
        packet = default;
        if (s.Length < CommandHeaderBytes || s.Length > MaxCommandBytes) return false;
        if (s[0] != WireVersion) return false;
        byte queueByte = s[2];
        if (queueByte is not (0 or 1)) return false;

        int defLen = s[3];
        if (defLen > MaxDefNameLength || s.Length != CommandHeaderBytes + defLen) return false;

        long hostEpoch = BinaryPrimitives.ReadInt64LittleEndian(s[4..12]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(s[12..20]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(s[20..24]);
        int x = BinaryPrimitives.ReadInt32LittleEndian(s[24..28]);
        int z = BinaryPrimitives.ReadInt32LittleEndian(s[28..32]);
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(s[32..36]);
        if (hostEpoch <= 0 || sequence <= 0 || mapId < 0 || x < 0 || z < 0) return false;

        string stuffDef = defLen == 0 ? string.Empty : Encoding.ASCII.GetString(s[CommandHeaderBytes..]);
        CommandOp op = (CommandOp)s[1];

        ColonyOrder? order = op switch
        {
            CommandOp.MovePawn when thingId >= 0 && defLen == 0 =>
                new ColonyOrder.MovePawn(mapId, x, z, thingId, queueByte == 1),
            CommandOp.PlaceWall when thingId == -1 && queueByte == 0 && IsValidDefName(stuffDef, allowEmpty: false) =>
                new ColonyOrder.PlaceWall(mapId, x, z, stuffDef),
            CommandOp.CancelWall when thingId >= 0 && queueByte == 0 && defLen == 0 =>
                new ColonyOrder.CancelWall(mapId, x, z, thingId),
            _ => null
        };
        if (order == null) return false;

        packet = new ClientCommandPacket(hostEpoch, sequence, order);
        return true;
    }

    public static byte[] EncodeReceipt(OrderReceipt receipt)
    {
        byte[] buf = new byte[ReceiptBytes];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        s[1] = (byte)receipt.Disposition;
        s[2] = (byte)receipt.Effect.Status;
        s[3] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(s[4..12], receipt.SessionEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(s[12..20], receipt.Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(s[20..24], receipt.Effect.ThingId);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..28], receipt.Effect.X);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..32], receipt.Effect.Z);
        return buf;
    }

    public static bool TryDecodeReceipt(ReadOnlySpan<byte> s, out OrderReceipt receipt)
    {
        receipt = default;
        if (s.Length != ReceiptBytes || s[0] != WireVersion || s[3] != 0) return false;
        var disposition = (ReceiptDisposition)s[1];
        var status = (OrderStatus)s[2];
        if (!Enum.IsDefined(disposition) || !Enum.IsDefined(status)) return false;

        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s[4..12]);
        long seq = BinaryPrimitives.ReadInt64LittleEndian(s[12..20]);
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(s[20..24]);
        int x = BinaryPrimitives.ReadInt32LittleEndian(s[24..28]);
        int z = BinaryPrimitives.ReadInt32LittleEndian(s[28..32]);
        if (epoch <= 0 || seq <= 0) return false;

        receipt = new OrderReceipt(epoch, seq, disposition, new OrderEffect(status, thingId, x, z));
        return true;
    }

    public static byte[] EncodeAck(long hostEpoch, long throughSequence)
    {
        if (hostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(hostEpoch));
        if (throughSequence < 0) throw new ArgumentOutOfRangeException(nameof(throughSequence));
        byte[] buf = new byte[AckBytes];
        var s = buf.AsSpan();
        s[0] = WireVersion;
        s[1] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(s[2..10], hostEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(s[10..18], throughSequence);
        return buf;
    }

    public static bool TryDecodeAck(ReadOnlySpan<byte> s, out CommandAckPacket ack)
    {
        ack = default;
        if (s.Length != AckBytes || s[0] != WireVersion || s[1] != 0) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(s[2..10]);
        long throughSeq = BinaryPrimitives.ReadInt64LittleEndian(s[10..18]);
        if (epoch <= 0 || throughSeq < 0) return false;

        ack = new CommandAckPacket(epoch, throughSeq);
        return true;
    }
}
