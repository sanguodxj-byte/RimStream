using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;

namespace RimStream.Sync;

public readonly record struct TickSyncMessage(
    long HostEpoch,
    int TicksGame,
    byte TimeSpeed,
    int CurrentMapId);

[Flags]
public enum PawnPoseFlags : byte
{
    None = 0,
    Moving = 1 << 0,
    Drafted = 1 << 1,
    Downed = 1 << 2,
    Dead = 1 << 3
}

public readonly record struct PawnPoseEntry(
    int ThingId,
    short CellX,
    short CellZ,
    short NextX,
    short NextZ,
    byte Rot4,
    float DrawX,
    float DrawZ,
    float HeadingDeg,
    float MoveProgress,
    PawnPoseFlags Flags);

public sealed record PawnPoseBatchMessage(
    long HostEpoch,
    int MapId,
    int HostTick,
    IReadOnlyList<PawnPoseEntry> Poses);

public sealed record ThingScribeMessage(
    long HostEpoch,
    int MapId,
    int ThingId,
    short PosX,
    short PosZ,
    byte Rot4,
    string XmlPayload);

public readonly record struct ThingDespawnMessage(
    long HostEpoch,
    int MapId,
    int ThingId,
    byte DestroyMode);

public enum GridDeltaKind : byte
{
    Terrain = 1,
    Roof = 2,
    Fog = 3,
    Snow = 4,
    Foundation = 5
}

public readonly record struct GridDeltaEntry(
    short X,
    short Z,
    GridDeltaKind Kind,
    string DefName,
    float FloatValue,
    bool BoolValue);

public sealed record GridDeltaBatchMessage(
    long HostEpoch,
    int MapId,
    IReadOnlyList<GridDeltaEntry> Changes);

public readonly record struct DesignationDeltaEntry(
    bool IsAdd,
    string DefName,
    short X,
    short Z,
    int TargetThingId,
    string ColorDefName = "");

public sealed record DesignationDeltaBatchMessage(
    long HostEpoch,
    int MapId,
    IReadOnlyList<DesignationDeltaEntry> Changes);

public enum VisualEventKind : byte
{
    Fleck = 1,
    Sound = 2,
    Message = 3,
    Letter = 4,
    Explosion = 5,
    ProjectileLaunch = 6,
    WorkProgress = 7,
    FeedbackMote = 8,
    PawnPathDest = 9
}

public readonly record struct VisualEventEntry(
    VisualEventKind Kind,
    string DefOrText,
    float PosX,
    float PosZ,
    float Scale,
    byte MessageTypeId);

public sealed record VisualEventBatchMessage(
    long HostEpoch,
    int MapId,
    IReadOnlyList<VisualEventEntry> Events);

public readonly record struct InspectRefreshRequestMessage(
    long HostEpoch,
    int MapId,
    int ThingId);

public enum MapSubstateKind : byte
{
    Zones = 1,
    Areas = 2,
    Research = 3,
    Letters = 4,
    Quests = 5,
    Weather = 6,
    GameConditions = 7,
    WorldConditions = 8,
    WorldObjects = 9,
    WorldPawns = 10,
    ModComponents = 11,
    Lords = 12,
    PassingShips = 13,
    Ideos = 14
}

public sealed record MapSubstateScribeMessage(
    long HostEpoch,
    int MapId,
    MapSubstateKind Kind,
    string XmlPayload);

public readonly record struct ModComponentStateEntry(
    byte Scope,
    string TypeFullName,
    string Xml);

public readonly record struct PawnNeedEntry(
    string DefName,
    float CurLevel);

public readonly record struct PawnCustomCompEntry(
    int CompIndex,
    string CompTypeFullName,
    string Xml);

public sealed record PawnInspectSyncMessage(
    long HostEpoch,
    int MapId,
    int PawnId,
    string JobReport,
    IReadOnlyList<PawnNeedEntry> Needs,
    string HediffSetXml,
    string EquipmentXml,
    string ApparelXml,
    string AbilitiesXml = "",
    string PsychicEntropyXml = "",
    IReadOnlyList<PawnCustomCompEntry>? CustomComps = null,
    int? HealthOnlyCarrierId = null);

public static class SyncWireCodec
{
    public const int MaxPosesPerBatch = 1024;
    public const int MaxGridDeltasPerBatch = 4096;
    public const int MaxDesignationsPerBatch = 1024;
    public const int MaxVisualEventsPerBatch = 256;
    public const int MaxXmlBytes = 16 * 1024 * 1024;
    public const int MaxDefNameBytes = 128;
    public const int MaxMessageTextBytes = 512;
    public const int MaxSubstateBytes = 128 * 1024 * 1024;
    public const int MaxPawnCustomComps = 64;
    public const int MaxModComponentsPerBundle = 256;

    public static byte[] EncodeTickSync(TickSyncMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.TicksGame < 0)
            throw new ArgumentException("Invalid TickSyncMessage.", nameof(msg));
        byte[] buf = new byte[17];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.TicksGame);
        buf[12] = msg.TimeSpeed;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(13, 4), msg.CurrentMapId);
        return buf;
    }

    public static bool TryDecodeTickSync(ReadOnlySpan<byte> data, out TickSyncMessage msg)
    {
        msg = default;
        if (data.Length != 17) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int ticks = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        byte speed = data[12];
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[13..17]);
        if (epoch <= 0 || ticks < 0 || speed > 4) return false;
        msg = new TickSyncMessage(epoch, ticks, speed, mapId);
        return true;
    }

    public static byte[] EncodePawnPoseBatch(PawnPoseBatchMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Poses.Count > MaxPosesPerBatch)
            throw new ArgumentException("Invalid PawnPoseBatchMessage.", nameof(msg));

        int count = msg.Poses.Count;
        byte[] buf = new byte[18 + count * 30];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), msg.HostTick);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)count);

        int off = 18;
        for (int i = 0; i < count; i++)
        {
            var p = msg.Poses[i];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off, 4), p.ThingId);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 4, 2), p.CellX);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 6, 2), p.CellZ);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 8, 2), p.NextX);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 10, 2), p.NextZ);
            buf[off + 12] = p.Rot4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 13, 4), p.DrawX);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 17, 4), p.DrawZ);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 21, 4), p.HeadingDeg);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 25, 4), p.MoveProgress);
            buf[off + 29] = (byte)p.Flags;
            off += 30;
        }
        return buf;
    }

    public static bool TryDecodePawnPoseBatch(ReadOnlySpan<byte> data, out PawnPoseBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 18) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int hostTick = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data[16..18]);
        if (epoch <= 0 || count > MaxPosesPerBatch || data.Length != 18 + count * 30) return false;

        var list = new List<PawnPoseEntry>(count);
        int off = 18;
        for (int i = 0; i < count; i++)
        {
            int thingId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(off, 4));
            short cx = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off + 4, 2));
            short cz = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off + 6, 2));
            short nx = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off + 8, 2));
            short nz = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off + 10, 2));
            byte rot = data[off + 12];
            float drawX = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(off + 13, 4));
            float drawZ = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(off + 17, 4));
            float headingDeg = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(off + 21, 4));
            float progress = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(off + 25, 4));
            var flags = (PawnPoseFlags)data[off + 29];
            if (rot > 3 || float.IsNaN(drawX) || float.IsInfinity(drawX) ||
                float.IsNaN(drawZ) || float.IsInfinity(drawZ) ||
                float.IsNaN(headingDeg) || float.IsInfinity(headingDeg) ||
                float.IsNaN(progress) || float.IsInfinity(progress)) return false;
            list.Add(new PawnPoseEntry(thingId, cx, cz, nx, nz, rot, drawX, drawZ, headingDeg, Math.Clamp(progress, 0f, 1f), flags));
            off += 30;
        }
        msg = new PawnPoseBatchMessage(epoch, mapId, hostTick, list);
        return true;
    }

    public static byte[] EncodeThingScribe(ThingScribeMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Rot4 > 3 || string.IsNullOrEmpty(msg.XmlPayload))
            throw new ArgumentException("Invalid ThingScribeMessage.", nameof(msg));
        byte[] xmlBytes = Encoding.UTF8.GetBytes(msg.XmlPayload);
        if (xmlBytes.Length > MaxXmlBytes)
            throw new InvalidDataException($"Thing XML exceeds limit ({xmlBytes.Length} > {MaxXmlBytes}).");

        byte[] buf = new byte[25 + xmlBytes.Length];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), msg.ThingId);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(16, 2), msg.PosX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(18, 2), msg.PosZ);
        buf[20] = msg.Rot4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(21, 4), xmlBytes.Length);
        Buffer.BlockCopy(xmlBytes, 0, buf, 25, xmlBytes.Length);
        return buf;
    }

    public static bool TryDecodeThingScribe(ReadOnlySpan<byte> data, out ThingScribeMessage? msg)
    {
        msg = null;
        if (data.Length < 25) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        short px = BinaryPrimitives.ReadInt16LittleEndian(data[16..18]);
        short pz = BinaryPrimitives.ReadInt16LittleEndian(data[18..20]);
        byte rot = data[20];
        int xmlLen = BinaryPrimitives.ReadInt32LittleEndian(data[21..25]);
        if (epoch <= 0 || rot > 3 || xmlLen <= 0 || xmlLen > MaxXmlBytes || data.Length != 25 + xmlLen)
            return false;
        string xml = Encoding.UTF8.GetString(data.Slice(25, xmlLen));
        msg = new ThingScribeMessage(epoch, mapId, thingId, px, pz, rot, xml);
        return true;
    }

    public static byte[] EncodeThingDespawn(ThingDespawnMessage msg)
    {
        if (msg.HostEpoch <= 0) throw new ArgumentException("Invalid ThingDespawnMessage.", nameof(msg));
        byte[] buf = new byte[17];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), msg.ThingId);
        buf[16] = msg.DestroyMode;
        return buf;
    }

    public static bool TryDecodeThingDespawn(ReadOnlySpan<byte> data, out ThingDespawnMessage msg)
    {
        msg = default;
        if (data.Length != 17) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        byte mode = data[16];
        if (epoch <= 0) return false;
        msg = new ThingDespawnMessage(epoch, mapId, thingId, mode);
        return true;
    }

    public static byte[] EncodeGridDeltaBatch(GridDeltaBatchMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Changes.Count > MaxGridDeltasPerBatch)
            throw new ArgumentException("Invalid GridDeltaBatchMessage.", nameof(msg));
        using var ms = new MemoryStream(64 + msg.Changes.Count * 16);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write((ushort)msg.Changes.Count);
        foreach (var c in msg.Changes)
        {
            w.Write(c.X);
            w.Write(c.Z);
            w.Write((byte)c.Kind);
            WriteString(w, c.DefName ?? string.Empty, MaxDefNameBytes);
            w.Write(c.FloatValue);
            w.Write(c.BoolValue);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeGridDeltaBatch(ReadOnlySpan<byte> data, out GridDeltaBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 14) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            ushort count = r.ReadUInt16();
            if (epoch <= 0 || count > MaxGridDeltasPerBatch) return false;

            var list = new List<GridDeltaEntry>(count);
            for (int i = 0; i < count; i++)
            {
                short x = r.ReadInt16();
                short z = r.ReadInt16();
                byte kindByte = r.ReadByte();
                if (!Enum.IsDefined(typeof(GridDeltaKind), kindByte)) return false;
                if (!TryReadString(r, MaxDefNameBytes, out string defName)) return false;
                float fVal = r.ReadSingle();
                bool bVal = r.ReadBoolean();
                if (float.IsNaN(fVal) || float.IsInfinity(fVal)) return false;
                list.Add(new GridDeltaEntry(x, z, (GridDeltaKind)kindByte, defName, fVal, bVal));
            }
            if (ms.Position != ms.Length) return false;
            msg = new GridDeltaBatchMessage(epoch, mapId, list);
            return true;
        }
        catch { return false; }
    }

    public static byte[] EncodeDesignationDeltaBatch(DesignationDeltaBatchMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Changes.Count > MaxDesignationsPerBatch)
            throw new ArgumentException("Invalid DesignationDeltaBatchMessage.", nameof(msg));
        using var ms = new MemoryStream(64 + msg.Changes.Count * 20);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write((ushort)msg.Changes.Count);
        foreach (var d in msg.Changes)
        {
            w.Write(d.IsAdd);
            WriteString(w, d.DefName ?? string.Empty, MaxDefNameBytes);
            w.Write(d.X);
            w.Write(d.Z);
            w.Write(d.TargetThingId);
            WriteString(w, d.ColorDefName ?? string.Empty, MaxDefNameBytes);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeDesignationDeltaBatch(ReadOnlySpan<byte> data, out DesignationDeltaBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 14) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            ushort count = r.ReadUInt16();
            if (epoch <= 0 || count > MaxDesignationsPerBatch) return false;

            var list = new List<DesignationDeltaEntry>(count);
            for (int i = 0; i < count; i++)
            {
                bool isAdd = r.ReadBoolean();
                if (!TryReadString(r, MaxDefNameBytes, out string defName) || string.IsNullOrEmpty(defName)) return false;
                short x = r.ReadInt16();
                short z = r.ReadInt16();
                int targetId = r.ReadInt32();
                if (!TryReadString(r, MaxDefNameBytes, out string colorDefName)) return false;
                list.Add(new DesignationDeltaEntry(isAdd, defName, x, z, targetId, colorDefName));
            }
            if (ms.Position != ms.Length) return false;
            msg = new DesignationDeltaBatchMessage(epoch, mapId, list);
            return true;
        }
        catch { return false; }
    }

    public static string PackProjectileLaunch(string defName, float destX, float destZ)
    {
        return $"{defName}|{destX.ToString("R", CultureInfo.InvariantCulture)}|{destZ.ToString("R", CultureInfo.InvariantCulture)}";
    }

    public static bool TryUnpackProjectileLaunch(string? payload, out string defName, out float destX, out float destZ)
    {
        defName = string.Empty;
        destX = 0f;
        destZ = 0f;
        if (string.IsNullOrEmpty(payload)) return false;
        int first = payload.IndexOf('|');
        if (first <= 0) return false;
        int second = payload.IndexOf('|', first + 1);
        if (second <= first + 1 || second >= payload.Length - 1) return false;
        if (!float.TryParse(payload.AsSpan(first + 1, second - first - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out destX)) return false;
        if (!float.TryParse(payload.AsSpan(second + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out destZ)) return false;
        if (float.IsNaN(destX) || float.IsInfinity(destX) || float.IsNaN(destZ) || float.IsInfinity(destZ)) return false;
        defName = payload[..first];
        return !string.IsNullOrEmpty(defName);
    }

    public static string PackWorkProgress(int barKey, float offsetZ)
    {
        return $"{barKey.ToString(CultureInfo.InvariantCulture)}|{offsetZ.ToString("R", CultureInfo.InvariantCulture)}";
    }

    public static bool TryUnpackWorkProgress(string? payload, out int barKey, out float offsetZ)
    {
        barKey = 0;
        offsetZ = 0f;
        if (string.IsNullOrEmpty(payload)) return false;
        int sep = payload.IndexOf('|');
        if (sep <= 0 || sep >= payload.Length - 1) return false;
        if (!int.TryParse(payload.AsSpan(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out barKey)) return false;
        if (!float.TryParse(payload.AsSpan(sep + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out offsetZ)) return false;
        return !float.IsNaN(offsetZ) && !float.IsInfinity(offsetZ);
    }

    public static byte[] EncodeVisualEventBatch(VisualEventBatchMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Events.Count > MaxVisualEventsPerBatch)
            throw new ArgumentException("Invalid VisualEventBatchMessage.", nameof(msg));
        using var ms = new MemoryStream(64 + msg.Events.Count * 28);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write((ushort)msg.Events.Count);
        foreach (var e in msg.Events)
        {
            w.Write((byte)e.Kind);
            WriteString(w, e.DefOrText ?? string.Empty, MaxMessageTextBytes);
            w.Write(e.PosX);
            w.Write(e.PosZ);
            w.Write(e.Scale);
            w.Write(e.MessageTypeId);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeVisualEventBatch(ReadOnlySpan<byte> data, out VisualEventBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 14) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            ushort count = r.ReadUInt16();
            if (epoch <= 0 || count > MaxVisualEventsPerBatch) return false;

            var list = new List<VisualEventEntry>(count);
            for (int i = 0; i < count; i++)
            {
                byte kindByte = r.ReadByte();
                if (!Enum.IsDefined(typeof(VisualEventKind), kindByte)) return false;
                if (!TryReadString(r, MaxMessageTextBytes, out string defOrText) || string.IsNullOrEmpty(defOrText)) return false;
                float px = r.ReadSingle();
                float pz = r.ReadSingle();
                float scale = r.ReadSingle();
                byte msgType = r.ReadByte();
                if (float.IsNaN(px) || float.IsNaN(pz) || float.IsNaN(scale)) return false;
                list.Add(new VisualEventEntry((VisualEventKind)kindByte, defOrText, px, pz, scale, msgType));
            }
            if (ms.Position != ms.Length) return false;
            msg = new VisualEventBatchMessage(epoch, mapId, list);
            return true;
        }
        catch { return false; }
    }

    public static byte[] EncodeInspectRefreshRequest(InspectRefreshRequestMessage msg)
    {
        if (msg.HostEpoch <= 0) throw new ArgumentException("Invalid InspectRefreshRequestMessage.", nameof(msg));
        byte[] buf = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), msg.ThingId);
        return buf;
    }

    public static bool TryDecodeInspectRefreshRequest(ReadOnlySpan<byte> data, out InspectRefreshRequestMessage msg)
    {
        msg = default;
        if (data.Length != 16) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        if (epoch <= 0) return false;
        msg = new InspectRefreshRequestMessage(epoch, mapId, thingId);
        return true;
    }

    public static byte[] EncodeMapSubstateScribe(MapSubstateScribeMessage msg)
    {
        if (msg.HostEpoch <= 0 || string.IsNullOrEmpty(msg.XmlPayload))
            throw new ArgumentException("Invalid MapSubstateScribeMessage.", nameof(msg));
        byte[] xmlBytes = Encoding.UTF8.GetBytes(msg.XmlPayload);
        if (xmlBytes.Length > MaxSubstateBytes)
            throw new InvalidDataException($"MapSubstate XML exceeds limit ({xmlBytes.Length} > {MaxSubstateBytes}).");

        byte[] buf = new byte[17 + xmlBytes.Length];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        buf[12] = (byte)msg.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(13, 4), xmlBytes.Length);
        Buffer.BlockCopy(xmlBytes, 0, buf, 17, xmlBytes.Length);
        return buf;
    }

    public static bool TryDecodeMapSubstateScribe(ReadOnlySpan<byte> data, out MapSubstateScribeMessage? msg)
    {
        msg = null;
        if (data.Length < 17) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        byte kindByte = data[12];
        int xmlLen = BinaryPrimitives.ReadInt32LittleEndian(data[13..17]);
        if (epoch <= 0 || !Enum.IsDefined(typeof(MapSubstateKind), kindByte) ||
            xmlLen <= 0 || xmlLen > MaxSubstateBytes || data.Length != 17 + xmlLen)
            return false;
        string xml = Encoding.UTF8.GetString(data.Slice(17, xmlLen));
        msg = new MapSubstateScribeMessage(epoch, mapId, (MapSubstateKind)kindByte, xml);
        return true;
    }

    public static byte[] EncodePawnInspectSync(PawnInspectSyncMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Needs.Count > 64)
            throw new ArgumentException("Invalid PawnInspectSyncMessage.", nameof(msg));
        using var ms = new MemoryStream(512);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(msg.HostEpoch);
        w.Write(msg.MapId);
        w.Write(msg.PawnId);
        WriteString(w, msg.JobReport ?? string.Empty, MaxMessageTextBytes);
        // Reserved need count. Legacy readers reject this branch without applying a
        // partial inspection as a full one. -1 means the patient is back on the map.
        if (msg.HealthOnlyCarrierId is int carrier)
        {
            if (carrier < -1 || carrier == msg.PawnId || string.IsNullOrEmpty(msg.HediffSetXml) ||
                msg.Needs.Count != 0 || !string.IsNullOrEmpty(msg.JobReport) ||
                !string.IsNullOrEmpty(msg.EquipmentXml) || !string.IsNullOrEmpty(msg.ApparelXml) ||
                !string.IsNullOrEmpty(msg.AbilitiesXml) || !string.IsNullOrEmpty(msg.PsychicEntropyXml) ||
                msg.CustomComps is { Count: > 0 })
                throw new ArgumentException("Invalid health-only inspection.", nameof(msg));
            w.Write(ushort.MaxValue);
            w.Write(carrier);
            WriteLongString(w, msg.HediffSetXml, MaxXmlBytes);
            w.Flush();
            return ms.ToArray();
        }
        w.Write((ushort)msg.Needs.Count);
        for (int i = 0; i < msg.Needs.Count; i++)
        {
            WriteString(w, msg.Needs[i].DefName ?? string.Empty, MaxDefNameBytes);
            w.Write(msg.Needs[i].CurLevel);
        }
        WriteLongString(w, msg.HediffSetXml ?? string.Empty, MaxXmlBytes);
        WriteLongString(w, msg.EquipmentXml ?? string.Empty, MaxXmlBytes);
        WriteLongString(w, msg.ApparelXml ?? string.Empty, MaxXmlBytes);

        var customComps = msg.CustomComps;
        int customCount = customComps?.Count ?? 0;
        if (customCount > MaxPawnCustomComps)
            throw new ArgumentException("Too many custom Pawn comps.", nameof(msg));

        bool hasExtended = !string.IsNullOrEmpty(msg.AbilitiesXml) ||
                           !string.IsNullOrEmpty(msg.PsychicEntropyXml) ||
                           customCount > 0;
        if (hasExtended)
        {
            WriteLongString(w, msg.AbilitiesXml ?? string.Empty, MaxXmlBytes);
            WriteLongString(w, msg.PsychicEntropyXml ?? string.Empty, MaxXmlBytes);
            w.Write((ushort)customCount);
            if (customComps != null)
            {
                for (int i = 0; i < customCount; i++)
                {
                    var cc = customComps[i];
                    if (cc.CompIndex < 0 || cc.CompIndex > ushort.MaxValue || string.IsNullOrEmpty(cc.CompTypeFullName))
                        throw new ArgumentException("Invalid PawnCustomCompEntry.", nameof(msg));
                    w.Write((ushort)cc.CompIndex);
                    WriteString(w, cc.CompTypeFullName, MaxMessageTextBytes);
                    WriteLongString(w, cc.Xml ?? string.Empty, MaxXmlBytes);
                }
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodePawnInspectSync(ReadOnlySpan<byte> data, out PawnInspectSyncMessage? msg)
    {
        msg = null;
        if (data.Length < 16) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            long epoch = r.ReadInt64();
            int mapId = r.ReadInt32();
            int pawnId = r.ReadInt32();
            if (epoch <= 0 || pawnId < 0) return false;
            if (!TryReadString(r, MaxMessageTextBytes, out string jobReport)) return false;
            ushort needCount = r.ReadUInt16();
            if (needCount == ushort.MaxValue)
            {
                int carrier = r.ReadInt32();
                if (carrier < -1 || carrier == pawnId || jobReport.Length != 0 ||
                    !TryReadLongString(r, MaxXmlBytes, out string health) || health.Length == 0 ||
                    ms.Position != ms.Length) return false;
                msg = new PawnInspectSyncMessage(epoch, mapId, pawnId, "", Array.Empty<PawnNeedEntry>(),
                    health, "", "", HealthOnlyCarrierId: carrier);
                return true;
            }
            if (needCount > 64) return false;
            var needs = new List<PawnNeedEntry>(needCount);
            for (int i = 0; i < needCount; i++)
            {
                if (!TryReadString(r, MaxDefNameBytes, out string defName)) return false;
                float level = r.ReadSingle();
                if (float.IsNaN(level) || float.IsInfinity(level)) return false;
                needs.Add(new PawnNeedEntry(defName, level));
            }
            if (!TryReadLongString(r, MaxXmlBytes, out string hediffXml)) return false;
            if (!TryReadLongString(r, MaxXmlBytes, out string equipXml)) return false;
            if (!TryReadLongString(r, MaxXmlBytes, out string apparelXml)) return false;

            string abilitiesXml = string.Empty;
            string entropyXml = string.Empty;
            IReadOnlyList<PawnCustomCompEntry>? customComps = null;
            if (ms.Position < ms.Length)
            {
                if (!TryReadLongString(r, MaxXmlBytes, out abilitiesXml)) return false;
                if (!TryReadLongString(r, MaxXmlBytes, out entropyXml)) return false;
                if (ms.Length - ms.Position < 2) return false;
                ushort compCount = r.ReadUInt16();
                if (compCount > MaxPawnCustomComps) return false;
                if (compCount > 0)
                {
                    var list = new List<PawnCustomCompEntry>(compCount);
                    for (int i = 0; i < compCount; i++)
                    {
                        ushort compIdx = r.ReadUInt16();
                        if (!TryReadString(r, MaxMessageTextBytes, out string compType) || string.IsNullOrEmpty(compType))
                            return false;
                        if (!TryReadLongString(r, MaxXmlBytes, out string compXml))
                            return false;
                        list.Add(new PawnCustomCompEntry(compIdx, compType, compXml));
                    }
                    customComps = list;
                }
            }

            if (ms.Position != ms.Length) return false;
            msg = new PawnInspectSyncMessage(
                epoch, mapId, pawnId, jobReport, needs, hediffXml, equipXml, apparelXml,
                abilitiesXml, entropyXml, customComps);
            return true;
        }
        catch { return false; }
    }

    public static string PackModComponentsXml(IReadOnlyList<ModComponentStateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0 || entries.Count > MaxModComponentsPerBundle)
            throw new ArgumentOutOfRangeException(nameof(entries));

        var sb = new StringBuilder(512);
        using var xw = XmlWriter.Create(sb, new XmlWriterSettings
        {
            Indent = false,
            OmitXmlDeclaration = true,
            NewLineHandling = NewLineHandling.None
        });
        xw.WriteStartElement("RimStreamModComponents");
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Scope > 3 || string.IsNullOrWhiteSpace(e.TypeFullName) || string.IsNullOrWhiteSpace(e.Xml))
                throw new ArgumentException("Invalid ModComponentStateEntry.", nameof(entries));
            xw.WriteStartElement("Component");
            xw.WriteAttributeString("scope", e.Scope.ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("type", e.TypeFullName);
            xw.WriteString(e.Xml);
            xw.WriteEndElement();
        }
        xw.WriteEndElement();
        xw.Flush();
        return sb.ToString();
    }

    public static bool TryUnpackModComponentsXml(string payload, out List<ModComponentStateEntry> entries)
    {
        entries = new List<ModComponentStateEntry>();
        if (string.IsNullOrWhiteSpace(payload) || Encoding.UTF8.GetByteCount(payload) > MaxSubstateBytes)
            return false;

        try
        {
            var doc = new XmlDocument { XmlResolver = null };
            using var sr = new StringReader(payload);
            using var xr = XmlReader.Create(sr, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc.Load(xr);
            var root = doc.DocumentElement;
            if (root == null || !string.Equals(root.Name, "RimStreamModComponents", StringComparison.Ordinal))
                return false;

            foreach (XmlNode node in root.ChildNodes)
            {
                if (node is not XmlElement el || !string.Equals(el.Name, "Component", StringComparison.Ordinal))
                    return false;
                if (!byte.TryParse(el.GetAttribute("scope"), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte scope) || scope > 3)
                    return false;
                string typeName = el.GetAttribute("type");
                string xml = el.InnerText;
                if (string.IsNullOrWhiteSpace(typeName) || string.IsNullOrWhiteSpace(xml))
                    return false;
                if (entries.Count >= MaxModComponentsPerBundle)
                    return false;
                entries.Add(new ModComponentStateEntry(scope, typeName, xml));
            }

            return entries.Count > 0;
        }
        catch
        {
            entries.Clear();
            return false;
        }
    }

    private static void WriteLongString(BinaryWriter w, string value, int maxBytes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > maxBytes)
            throw new InvalidDataException($"String length {bytes.Length} exceeds limit {maxBytes}.");
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    private static bool TryReadLongString(BinaryReader r, int maxBytes, out string value)
    {
        value = string.Empty;
        if (r.BaseStream.Length - r.BaseStream.Position < 4) return false;
        int len = r.ReadInt32();
        if (len < 0 || len > maxBytes || r.BaseStream.Length - r.BaseStream.Position < len) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(len));
        return true;
    }

    private static void WriteString(BinaryWriter w, string value, int maxBytes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > maxBytes)
            throw new InvalidDataException($"String length {bytes.Length} exceeds limit {maxBytes}.");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static bool TryReadString(BinaryReader r, int maxBytes, out string value)
    {
        value = string.Empty;
        if (r.BaseStream.Length - r.BaseStream.Position < 2) return false;
        ushort len = r.ReadUInt16();
        if (len > maxBytes || r.BaseStream.Length - r.BaseStream.Position < len) return false;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len) return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }
}

// Substates are emitted contiguously over the ordered, per-connection stream.
// Only one partial message may exist and it never survives a new snapshot.
internal sealed class SubstateTransfer
{
    internal const int ChunkBytes = 1024 * 1024;
    private const int Header = 8;
    private byte[]? _data;
    private int _offset;

    internal static IEnumerable<byte[]> Split(byte[] encoded)
    {
        for (int offset = 0; offset < encoded.Length; offset += ChunkBytes)
        {
            int count = Math.Min(ChunkBytes, encoded.Length - offset);
            byte[] part = new byte[Header + count];
            BinaryPrimitives.WriteInt32LittleEndian(part, encoded.Length);
            BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(4), offset);
            Buffer.BlockCopy(encoded, offset, part, Header, count);
            yield return part;
        }
    }

    internal void Reset()
    {
        _offset = 0;
        _data = null;
    }

    internal bool Accept(ReadOnlySpan<byte> part, out byte[]? complete)
    {
        complete = null;
        if (part.Length <= Header) return false;
        int length = BinaryPrimitives.ReadInt32LittleEndian(part);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(part[4..]);
        if (length <= SyncWireCodec.MaxXmlBytes || length > SyncWireCodec.MaxSubstateBytes + 17 ||
            offset != _offset || part.Length - Header != Math.Min(ChunkBytes, length - offset) ||
            (_data != null && _data.Length != length)) return false;
        _data ??= new byte[length];
        part[Header..].CopyTo(_data.AsSpan(offset));
        _offset += part.Length - Header;
        if (_offset == length)
        {
            complete = _data;
            Reset();
        }
        return true;
    }
}
