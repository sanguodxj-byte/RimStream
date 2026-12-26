using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;

namespace RimCoop.Sync;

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
    Dead = 1 << 3,
    DownedBodyAngle = 1 << 4, // Reserved pre-v12 bit. HeadingDeg always means movement now.
    LayingPosture = 1 << 5,
    LayingInBed = 1 << 6,
    LayingFaceUp = 1 << 7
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
    PawnPoseFlags Flags)
{
    internal PawnRenderInputs Visual { get; init; }
}

internal readonly record struct PawnRenderInputs(
    float MoveCost, bool Blocked, string? Animation, int StartTick, VisualChannel? Channels,
    float? FacingAngle = null, float? DownedAngle = null);

// Immutable, content-comparable snapshots keep unchanged poses out of delta batches.
// Channels form a short, strictly increasing list of locally registered identifiers.
internal sealed class VisualChannel : IEquatable<VisualChannel>
{
    internal const int MaxCount = 8, MaxBytes = 512;
    internal readonly ushort Id;
    internal readonly byte Version;
    internal readonly VisualChannel? Next;
    private readonly byte[] data;
    internal ReadOnlySpan<byte> Data => data;

    internal VisualChannel(ushort id, byte version, ReadOnlySpan<byte> payload, VisualChannel? next = null)
    {
        if (id == 0 || version == 0 || payload.Length is 0 or > MaxBytes || (next != null && next.Id <= id))
            throw new InvalidDataException("Invalid visual channel");
        Id = id;
        Version = version;
        data = payload.ToArray();
        Next = next;
    }

    public bool Equals(VisualChannel? other) => other != null && Id == other.Id && Version == other.Version &&
        Data.SequenceEqual(other.Data) && Equals(Next, other.Next);
    public override bool Equals(object? obj) => Equals(obj as VisualChannel);
    public override int GetHashCode() => HashCode.Combine(Id, Version, data.Length, Next);
}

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
    Foundation = 5,
    TerrainRemoveTopLayer = 6,
    TempTerrain = 7,
    TempTerrainRemove = 8,
    TerrainColor = 9,
    Pollution = 10,
    Sand = 11,
    UnderTerrain = 12,
    DeepResource = 13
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
    PawnPathDest = 9,
    FloatingText = 10,
    Particle = 11,
    PawnAimStance = 12
}

public readonly record struct VisualEventEntry(
    VisualEventKind Kind,
    string DefOrText,
    float PosX,
    float PosZ,
    float Scale,
    byte MessageTypeId)
{
    public ParticleStyle Style { get; init; }
}

public readonly record struct ParticleStyle(uint? Color, float Rotation = 0, float Spin = 0,
    float Angle = 0, float Speed = 0);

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
    Ideos = 14,
    WorkReservations = 15,
    WorldReferences = 16,
    StorageGroups = 17,
    Plans = 18,
    EntityCodex = 19,
    Analysis = 20,
    GasGrid = 21,
    RoomTemperatures = 22,
    WaterBodies = 23,
    HiddenItems = 24,
    HistoryStats = 25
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
    int? HealthOnlyCarrierId = null,
    string SkillsXml = "",
    string MemoriesXml = "",
    string ImmunityXml = "");

public static class SyncWireCodec
{
    public const int MaxPosesPerBatch = 1024;
    public const int MaxGridDeltasPerBatch = 4096;
    public const int MaxDesignationsPerBatch = 1024;
    public const int MaxVisualEventsPerBatch = 256;
    public const int MaxXmlBytes = 16 * 1024 * 1024;
    public const int MaxDefNameBytes = 128;
    public const int MaxMessageTextBytes = 512;
    public const int MaxProjectileLaunchPayloadBytes = 16 * 1024;
    public const int MaxSubstateBytes = 128 * 1024 * 1024;
    public const int MaxPawnCustomComps = 256;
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
        int baseSize = 18 + count * 30;
        int extra = 0;
        for (int i = 0; i < count; i++)
        {
            var v = msg.Poses[i].Visual;
            if (v == default) continue;
            if (extra == 0) extra = count; // one flags byte for every entry
            if (v.MoveCost > 0) extra += 4;
            if (v.FacingAngle.HasValue) extra += 4;
            if (v.DownedAngle.HasValue) extra += 4;
            if (v.Animation != null)
            {
                int bytes = Encoding.UTF8.GetByteCount(v.Animation);
                if (bytes > MaxDefNameBytes) throw new InvalidDataException("Animation name too long");
                extra += 6 + bytes;
            }
            if (v.Channels != null) extra++;
            int channels = 0;
            for (var c = v.Channels; c != null; c = c.Next)
            {
                if (++channels > VisualChannel.MaxCount) throw new InvalidDataException("Too many visual channels");
                extra += 5 + c.Data.Length;
            }
        }
        byte[] buf = new byte[baseSize + extra];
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
        // High bit of count announces a parallel stream in the same order. The
        // default case still costs 30 bytes per entry and needs no extra buffer.
        if (extra == 0) return buf;
        buf[17] |= 0x80;
        using var stream = new MemoryStream(buf);
        stream.Position = baseSize;
        using var w = new BinaryWriter(stream);
        foreach (var pose in msg.Poses)
        {
            var v = pose.Visual;
            w.Write((byte)((v.MoveCost > 0 ? 1 : 0) | (v.Blocked ? 2 : 0) |
                (v.Animation != null ? 4 : 0) | (v.Channels != null ? 8 : 0) |
                (v.FacingAngle.HasValue ? 16 : 0) | (v.DownedAngle.HasValue ? 32 : 0)));
            if (v.MoveCost > 0) w.Write(v.MoveCost);
            if (v.Animation != null)
            {
                WriteString(w, v.Animation, MaxDefNameBytes);
                w.Write(v.StartTick);
            }
            if (v.FacingAngle is float facing) w.Write(facing);
            if (v.DownedAngle is float downed) w.Write(downed);
            if (v.Channels == null) continue;
            int channelCount = 0;
            for (var c = v.Channels; c != null; c = c.Next) channelCount++;
            if (channelCount > VisualChannel.MaxCount) throw new InvalidDataException("Too many visual channels");
            w.Write((byte)channelCount);
            for (var c = v.Channels; c != null; c = c.Next)
            {
                w.Write(c.Id);
                w.Write(c.Version);
                w.Write((ushort)c.Data.Length);
                w.Write(c.Data);
            }
        }
        if (stream.Position != buf.Length) throw new InvalidDataException("Invalid visual payload size");
        return buf;
    }

    private ref struct PoseReader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> remaining = source;
        internal bool Empty => remaining.IsEmpty;

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > remaining.Length) throw new EndOfStreamException();
            var part = remaining[..length];
            remaining = remaining[length..];
            return part;
        }

        internal byte ReadByte() => Take(1)[0];
        internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        internal float ReadFinite()
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            return float.IsFinite(value) ? value : throw new InvalidDataException();
        }

        internal string ReadAnimation()
        {
            int size = ReadUInt16();
            if (size is 0 or > MaxDefNameBytes) throw new InvalidDataException();
            return Encoding.UTF8.GetString(Take(size));
        }

        internal VisualChannel ReadChannel(int count)
        {
            ushort id = ReadUInt16();
            byte version = ReadByte();
            int size = ReadUInt16();
            if (size is 0 or > VisualChannel.MaxBytes) throw new InvalidDataException();
            var payload = Take(size);
            return new VisualChannel(id, version, payload, count == 1 ? null : ReadChannel(count - 1));
        }
    }

    private static bool TryReadRenderInputs(ReadOnlySpan<byte> data, List<PawnPoseEntry> poses)
    {
        const int maxEntryBytes = MaxDefNameBytes + 20 + VisualChannel.MaxCount * (5 + VisualChannel.MaxBytes);
        if (data.Length < poses.Count || data.Length > poses.Count * maxEntryBytes) return false;
        var r = new PoseReader(data);
        try
        {
            for (int i = 0; i < poses.Count; i++)
            {
                byte mask = r.ReadByte();
                if (mask > 63 || ((mask & 3) != 0 && (poses[i].Flags & PawnPoseFlags.Moving) == 0)) return false;
                float cost = (mask & 1) != 0 ? r.ReadFinite() : 0;
                if ((mask & 1) != 0 && cost <= 0) return false;
                string? animation = null;
                int start = 0;
                if ((mask & 4) != 0)
                {
                    animation = r.ReadAnimation();
                    start = r.ReadInt32();
                }
                float? facing = (mask & 16) != 0 ? r.ReadFinite() : null;
                float? downed = (mask & 32) != 0 ? r.ReadFinite() : null;
                if (downed.HasValue && (poses[i].Flags & (PawnPoseFlags.Downed | PawnPoseFlags.Moving)) != PawnPoseFlags.Downed)
                    return false;
                VisualChannel? channels = null;
                if ((mask & 8) != 0)
                {
                    byte n = r.ReadByte();
                    if (n is 0 or > VisualChannel.MaxCount) return false;
                    channels = r.ReadChannel(n);
                }
                poses[i] = poses[i] with { Visual = new(cost, (mask & 2) != 0, animation, start, channels, facing, downed) };
            }
            return r.Empty;
        }
        catch (EndOfStreamException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    public static bool TryDecodePawnPoseBatch(ReadOnlySpan<byte> data, out PawnPoseBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 18) return false;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int hostTick = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data[16..18]);
        bool extended = (count & 0x8000) != 0;
        count &= 0x7fff;
        if (epoch <= 0 || count > MaxPosesPerBatch || data.Length < 18 + count * 30) return false;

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
        if (extended ? count == 0 || !TryReadRenderInputs(data[off..], list) : off != data.Length) return false;
        msg = new PawnPoseBatchMessage(epoch, mapId, hostTick, list);
        return true;
    }

    public static byte[] EncodeThingScribe(ThingScribeMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.Rot4 > 3 || string.IsNullOrEmpty(msg.XmlPayload))
            throw new ArgumentException("Invalid ThingScribeMessage.", nameof(msg));
        int xmlLength = Encoding.UTF8.GetByteCount(msg.XmlPayload);
        if (xmlLength > MaxXmlBytes)
            throw new InvalidDataException($"Thing XML exceeds limit ({xmlLength} > {MaxXmlBytes}).");

        byte[] buf = new byte[25 + xmlLength];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), msg.ThingId);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(16, 2), msg.PosX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(18, 2), msg.PosZ);
        buf[20] = msg.Rot4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(21, 4), xmlLength);
        Encoding.UTF8.GetBytes(msg.XmlPayload, buf.AsSpan(25));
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
        int off = 0;
        if (!TryReadSpanInt64(data, ref off, out long epoch) ||
            !TryReadSpanInt32(data, ref off, out int mapId) ||
            !TryReadSpanUInt16(data, ref off, out ushort count))
            return false;
        if (epoch <= 0 || count > MaxGridDeltasPerBatch) return false;

        var list = new List<GridDeltaEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadSpanInt16(data, ref off, out short x) ||
                !TryReadSpanInt16(data, ref off, out short z) ||
                !TryReadSpanByte(data, ref off, out byte kindByte) ||
                !Enum.IsDefined(typeof(GridDeltaKind), kindByte) ||
                !TryReadSpanString(data, ref off, MaxDefNameBytes, out string defName) ||
                !TryReadSpanSingle(data, ref off, out float fVal) ||
                !TryReadSpanBool(data, ref off, out bool bVal))
                return false;
            if (float.IsNaN(fVal) || float.IsInfinity(fVal)) return false;
            list.Add(new GridDeltaEntry(x, z, (GridDeltaKind)kindByte, defName, fVal, bVal));
        }
        if (off != data.Length) return false;
        msg = new GridDeltaBatchMessage(epoch, mapId, list);
        return true;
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
        int off = 0;
        if (!TryReadSpanInt64(data, ref off, out long epoch) ||
            !TryReadSpanInt32(data, ref off, out int mapId) ||
            !TryReadSpanUInt16(data, ref off, out ushort count))
            return false;
        if (epoch <= 0 || count > MaxDesignationsPerBatch) return false;

        var list = new List<DesignationDeltaEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadSpanBool(data, ref off, out bool isAdd) ||
                !TryReadSpanString(data, ref off, MaxDefNameBytes, out string defName) ||
                string.IsNullOrEmpty(defName) ||
                !TryReadSpanInt16(data, ref off, out short x) ||
                !TryReadSpanInt16(data, ref off, out short z) ||
                !TryReadSpanInt32(data, ref off, out int targetId) ||
                !TryReadSpanString(data, ref off, MaxDefNameBytes, out string colorDefName))
                return false;
            list.Add(new DesignationDeltaEntry(isAdd, defName, x, z, targetId, colorDefName));
        }
        if (off != data.Length) return false;
        msg = new DesignationDeltaBatchMessage(epoch, mapId, list);
        return true;
    }

    public static string PackProjectileLaunch(string defName, float destX, float destZ, string? serializedXml = null)
    {
        string prefix = $"{defName}|{destX.ToString("R", CultureInfo.InvariantCulture)}|{destZ.ToString("R", CultureInfo.InvariantCulture)}";
        return string.IsNullOrEmpty(serializedXml) ? prefix : $"{prefix}|{serializedXml}";
    }

    public static bool TryUnpackProjectileLaunch(string? payload, out string defName, out float destX, out float destZ)
    {
        return TryUnpackProjectileLaunch(payload, out defName, out destX, out destZ, out _);
    }

    public static bool TryUnpackProjectileLaunch(
        string? payload,
        out string defName,
        out float destX,
        out float destZ,
        out string? serializedXml)
    {
        defName = string.Empty;
        destX = 0f;
        destZ = 0f;
        serializedXml = null;
        if (string.IsNullOrEmpty(payload)) return false;
        int first = payload.IndexOf('|');
        if (first <= 0) return false;
        int second = payload.IndexOf('|', first + 1);
        if (second <= first + 1 || second >= payload.Length - 1) return false;
        int third = payload.IndexOf('|', second + 1);
        var destZSpan = third > second ? payload.AsSpan(second + 1, third - second - 1) : payload.AsSpan(second + 1);
        if (!float.TryParse(payload.AsSpan(first + 1, second - first - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out destX)) return false;
        if (!float.TryParse(destZSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out destZ)) return false;
        if (float.IsNaN(destX) || float.IsInfinity(destX) || float.IsNaN(destZ) || float.IsInfinity(destZ)) return false;
        defName = payload[..first];
        if (third > second && third + 1 < payload.Length)
            serializedXml = payload[(third + 1)..];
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
            int maxBytes = e.Kind == VisualEventKind.ProjectileLaunch ? MaxProjectileLaunchPayloadBytes : MaxMessageTextBytes;
            WriteString(w, e.DefOrText ?? string.Empty, maxBytes);
            w.Write(e.PosX);
            w.Write(e.PosZ);
            w.Write(e.Scale);
            w.Write(e.MessageTypeId);
            if (e.Kind is VisualEventKind.Particle or VisualEventKind.FloatingText)
            {
                w.Write(e.Style.Color.HasValue);
                if (e.Style.Color.HasValue) w.Write(e.Style.Color.Value);
                w.Write(e.Style.Rotation);
                w.Write(e.Style.Spin);
                w.Write(e.Style.Angle);
                w.Write(e.Style.Speed);
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeVisualEventBatch(ReadOnlySpan<byte> data, out VisualEventBatchMessage? msg)
    {
        msg = null;
        if (data.Length < 14) return false;
        int off = 0;
        if (!TryReadSpanInt64(data, ref off, out long epoch) ||
            !TryReadSpanInt32(data, ref off, out int mapId) ||
            !TryReadSpanUInt16(data, ref off, out ushort count))
            return false;
        if (epoch <= 0 || count > MaxVisualEventsPerBatch) return false;

        var list = new List<VisualEventEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadSpanByte(data, ref off, out byte kindByte) ||
                !Enum.IsDefined(typeof(VisualEventKind), kindByte))
                return false;
            var kind = (VisualEventKind)kindByte;
            int maxBytes = kind == VisualEventKind.ProjectileLaunch ? MaxProjectileLaunchPayloadBytes : MaxMessageTextBytes;
            if (!TryReadSpanString(data, ref off, maxBytes, out string defOrText) || string.IsNullOrEmpty(defOrText) ||
                !TryReadSpanSingle(data, ref off, out float px) ||
                !TryReadSpanSingle(data, ref off, out float pz) ||
                !TryReadSpanSingle(data, ref off, out float scale) ||
                !TryReadSpanByte(data, ref off, out byte msgType))
                return false;
            if (!float.IsFinite(px) || !float.IsFinite(pz) || !float.IsFinite(scale)) return false;
            var entry = new VisualEventEntry(kind, defOrText, px, pz, scale, msgType);
            if (entry.Kind is VisualEventKind.Particle or VisualEventKind.FloatingText)
            {
                if (!TryReadSpanBool(data, ref off, out bool hasColor))
                    return false;
                uint? rgba = null;
                if (hasColor)
                {
                    if (!TryReadSpanUInt32(data, ref off, out uint rawColor))
                        return false;
                    rgba = rawColor;
                }
                if (!TryReadSpanSingle(data, ref off, out float rot) ||
                    !TryReadSpanSingle(data, ref off, out float spin) ||
                    !TryReadSpanSingle(data, ref off, out float angle) ||
                    !TryReadSpanSingle(data, ref off, out float speed))
                    return false;
                var style = new ParticleStyle(rgba, rot, spin, angle, speed);
                if (!(scale >= -1 && scale <= 4096 && Math.Abs(style.Rotation) <= 100000 &&
                    Math.Abs(style.Spin) <= 100000 && Math.Abs(style.Angle) <= 100000 && Math.Abs(style.Speed) <= 10000))
                    return false;
                entry = entry with { Style = style };
            }
            list.Add(entry);
        }
        if (off != data.Length) return false;
        msg = new VisualEventBatchMessage(epoch, mapId, list);
        return true;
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
        int xmlLength = Encoding.UTF8.GetByteCount(msg.XmlPayload);
        if (xmlLength > MaxSubstateBytes)
            throw new InvalidDataException($"MapSubstate XML exceeds limit ({xmlLength} > {MaxSubstateBytes}).");

        byte[] buf = new byte[17 + xmlLength];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), msg.HostEpoch);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), msg.MapId);
        buf[12] = (byte)msg.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(13, 4), xmlLength);
        Encoding.UTF8.GetBytes(msg.XmlPayload, buf.AsSpan(17));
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
                !string.IsNullOrEmpty(msg.SkillsXml) || !string.IsNullOrEmpty(msg.MemoriesXml) ||
                msg.CustomComps is { Count: > 0 })
                throw new ArgumentException("Invalid health-only inspection.", nameof(msg));
            w.Write(ushort.MaxValue);
            w.Write(carrier);
            WriteLongString(w, msg.HediffSetXml, MaxXmlBytes);
            if (!string.IsNullOrEmpty(msg.ImmunityXml))
                WriteLongString(w, msg.ImmunityXml, MaxXmlBytes);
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

        bool hasImmunity = !string.IsNullOrEmpty(msg.ImmunityXml);
        bool hasSkillsOrMemories = !string.IsNullOrEmpty(msg.SkillsXml) ||
                                   !string.IsNullOrEmpty(msg.MemoriesXml) ||
                                   hasImmunity;
        bool hasExtended = !string.IsNullOrEmpty(msg.AbilitiesXml) ||
                           !string.IsNullOrEmpty(msg.PsychicEntropyXml) ||
                           customCount > 0 ||
                           hasSkillsOrMemories;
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
            if (hasSkillsOrMemories)
            {
                WriteLongString(w, msg.SkillsXml ?? string.Empty, MaxXmlBytes);
                WriteLongString(w, msg.MemoriesXml ?? string.Empty, MaxXmlBytes);
                if (hasImmunity)
                    WriteLongString(w, msg.ImmunityXml ?? string.Empty, MaxXmlBytes);
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodePawnInspectSync(ReadOnlySpan<byte> data, out PawnInspectSyncMessage? msg)
    {
        msg = null;
        if (data.Length < 16) return false;
        int off = 0;
        if (!TryReadSpanInt64(data, ref off, out long epoch) ||
            !TryReadSpanInt32(data, ref off, out int mapId) ||
            !TryReadSpanInt32(data, ref off, out int pawnId))
            return false;
        if (epoch <= 0 || pawnId < 0) return false;
        if (!TryReadSpanString(data, ref off, MaxMessageTextBytes, out string jobReport)) return false;
        if (!TryReadSpanUInt16(data, ref off, out ushort needCount)) return false;
        if (needCount == ushort.MaxValue)
        {
            if (!TryReadSpanInt32(data, ref off, out int carrier) ||
                carrier < -1 || carrier == pawnId || jobReport.Length != 0 ||
                !TryReadSpanLongString(data, ref off, MaxXmlBytes, out string health) || health.Length == 0)
                return false;
            string patientImmunity = string.Empty;
            if (off < data.Length)
            {
                if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out patientImmunity)) return false;
            }
            if (off != data.Length) return false;
            msg = new PawnInspectSyncMessage(epoch, mapId, pawnId, "", Array.Empty<PawnNeedEntry>(),
                health, "", "", HealthOnlyCarrierId: carrier, ImmunityXml: patientImmunity);
            return true;
        }
        if (needCount > 64) return false;
        var needs = new List<PawnNeedEntry>(needCount);
        for (int i = 0; i < needCount; i++)
        {
            if (!TryReadSpanString(data, ref off, MaxDefNameBytes, out string defName) ||
                !TryReadSpanSingle(data, ref off, out float level))
                return false;
            if (float.IsNaN(level) || float.IsInfinity(level)) return false;
            needs.Add(new PawnNeedEntry(defName, level));
        }
        if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out string hediffXml)) return false;
        if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out string equipXml)) return false;
        if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out string apparelXml)) return false;

        string abilitiesXml = string.Empty;
        string entropyXml = string.Empty;
        IReadOnlyList<PawnCustomCompEntry>? customComps = null;
        string skillsXml = string.Empty;
        string memoriesXml = string.Empty;
        string immunityXml = string.Empty;
        if (off < data.Length)
        {
            if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out abilitiesXml)) return false;
            if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out entropyXml)) return false;
            if (!TryReadSpanUInt16(data, ref off, out ushort compCount) || compCount > MaxPawnCustomComps)
                return false;
            if (compCount > 0)
            {
                var list = new List<PawnCustomCompEntry>(compCount);
                for (int i = 0; i < compCount; i++)
                {
                    if (!TryReadSpanUInt16(data, ref off, out ushort compIdx) ||
                        !TryReadSpanString(data, ref off, MaxMessageTextBytes, out string compType) ||
                        string.IsNullOrEmpty(compType) ||
                        !TryReadSpanLongString(data, ref off, MaxXmlBytes, out string compXml))
                        return false;
                    list.Add(new PawnCustomCompEntry(compIdx, compType, compXml));
                }
                customComps = list;
            }
            if (off < data.Length)
            {
                if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out skillsXml)) return false;
                if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out memoriesXml)) return false;
                if (off < data.Length)
                {
                    if (!TryReadSpanLongString(data, ref off, MaxXmlBytes, out immunityXml)) return false;
                }
            }
        }

        if (off != data.Length) return false;
        msg = new PawnInspectSyncMessage(
            epoch, mapId, pawnId, jobReport, needs, hediffXml, equipXml, apparelXml,
            abilitiesXml, entropyXml, customComps,
            SkillsXml: skillsXml, MemoriesXml: memoriesXml, ImmunityXml: immunityXml);
        return true;
    }

    [ThreadStatic] private static StringBuilder? _modComponentsPackBuffer;
    private const int MaxReusableModComponentsPackBufferCapacity = 8 * 1024 * 1024;

    public static string PackModComponentsXml(IReadOnlyList<ModComponentStateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0 || entries.Count > MaxModComponentsPerBundle)
            throw new ArgumentOutOfRangeException(nameof(entries));

        var sb = _modComponentsPackBuffer ?? new StringBuilder(512);
        _modComponentsPackBuffer = null;
        sb.Clear();
        try
        {
            using (var xw = XmlWriter.Create(sb, new XmlWriterSettings
            {
                Indent = false,
                OmitXmlDeclaration = true,
                NewLineHandling = NewLineHandling.None
            }))
            {
                xw.WriteStartElement("RimCoopModComponents");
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
            }
            return sb.ToString();
        }
        finally
        {
            if (sb.Capacity <= MaxReusableModComponentsPackBufferCapacity)
                _modComponentsPackBuffer = sb;
        }
    }

    public static bool TryUnpackModComponentsXml(string payload, out List<ModComponentStateEntry> entries)
    {
        var list = new List<ModComponentStateEntry>();
        entries = list;
        if (string.IsNullOrWhiteSpace(payload) || Encoding.UTF8.GetByteCount(payload) > MaxSubstateBytes)
            return false;

        bool Fail()
        {
            list.Clear();
            return false;
        }

        try
        {
            using var sr = new StringReader(payload);
            using var xr = XmlReader.Create(sr, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = false,
                IgnoreProcessingInstructions = false,
                IgnoreWhitespace = false
            });

            bool foundRoot = false;
            while (xr.Read())
            {
                if (xr.NodeType is XmlNodeType.XmlDeclaration or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace or XmlNodeType.Comment or XmlNodeType.ProcessingInstruction)
                    continue;
                if (xr.NodeType == XmlNodeType.Element)
                {
                    foundRoot = true;
                    break;
                }
                return Fail();
            }

            if (!foundRoot || !string.Equals(xr.Name, "RimCoopModComponents", StringComparison.Ordinal) || xr.IsEmptyElement)
                return Fail();

            if (!xr.Read())
                return Fail();

            while (true)
            {
                if (xr.NodeType == XmlNodeType.EndElement)
                {
                    if (!string.Equals(xr.Name, "RimCoopModComponents", StringComparison.Ordinal))
                        return Fail();
                    break;
                }
                if (xr.NodeType != XmlNodeType.Element || !string.Equals(xr.Name, "Component", StringComparison.Ordinal))
                    return Fail();
                if (!byte.TryParse(xr.GetAttribute("scope"), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte scope) || scope > 3)
                    return Fail();
                string? typeName = xr.GetAttribute("type");
                if (string.IsNullOrWhiteSpace(typeName) || xr.IsEmptyElement)
                    return Fail();

                string xml = xr.ReadElementContentAsString();
                if (string.IsNullOrWhiteSpace(xml) || list.Count >= MaxModComponentsPerBundle)
                    return Fail();

                list.Add(new ModComponentStateEntry(scope, typeName, xml));
            }

            while (xr.Read())
            {
                if (xr.NodeType is XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace or XmlNodeType.Comment or XmlNodeType.ProcessingInstruction)
                    continue;
                return Fail();
            }

            return list.Count > 0;
        }
        catch
        {
            return Fail();
        }
    }

    private static bool TryReadSpanByte(ReadOnlySpan<byte> data, ref int off, out byte value)
    {
        if ((uint)off >= (uint)data.Length)
        {
            value = 0;
            return false;
        }
        value = data[off++];
        return true;
    }

    private static bool TryReadSpanBool(ReadOnlySpan<byte> data, ref int off, out bool value)
    {
        if (!TryReadSpanByte(data, ref off, out byte b))
        {
            value = false;
            return false;
        }
        value = b != 0;
        return true;
    }

    private static bool TryReadSpanInt16(ReadOnlySpan<byte> data, ref int off, out short value)
    {
        if (data.Length - off < 2)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off, 2));
        off += 2;
        return true;
    }

    private static bool TryReadSpanUInt16(ReadOnlySpan<byte> data, ref int off, out ushort value)
    {
        if (data.Length - off < 2)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(off, 2));
        off += 2;
        return true;
    }

    private static bool TryReadSpanInt32(ReadOnlySpan<byte> data, ref int off, out int value)
    {
        if (data.Length - off < 4)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(off, 4));
        off += 4;
        return true;
    }

    private static bool TryReadSpanUInt32(ReadOnlySpan<byte> data, ref int off, out uint value)
    {
        if (data.Length - off < 4)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4));
        off += 4;
        return true;
    }

    private static bool TryReadSpanInt64(ReadOnlySpan<byte> data, ref int off, out long value)
    {
        if (data.Length - off < 8)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(off, 8));
        off += 8;
        return true;
    }

    private static bool TryReadSpanSingle(ReadOnlySpan<byte> data, ref int off, out float value)
    {
        if (data.Length - off < 4)
        {
            value = 0f;
            return false;
        }
        value = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(off, 4));
        off += 4;
        return true;
    }

    private static bool TryReadSpanString(ReadOnlySpan<byte> data, ref int off, int maxBytes, out string value)
    {
        value = string.Empty;
        if (!TryReadSpanUInt16(data, ref off, out ushort len) || len > maxBytes || data.Length - off < len)
            return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(data.Slice(off, len));
        off += len;
        return true;
    }

    private static bool TryReadSpanLongString(ReadOnlySpan<byte> data, ref int off, int maxBytes, out string value)
    {
        value = string.Empty;
        if (!TryReadSpanInt32(data, ref off, out int len) || len < 0 || len > maxBytes || data.Length - off < len)
            return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(data.Slice(off, len));
        off += len;
        return true;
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

    public static byte[] EncodeComponentScalarDelta(ComponentScalarDeltaMessage msg)
    {
        if (msg.HostEpoch <= 0 || msg.TargetRevision <= msg.BaseRevision ||
            msg.Fields == null || msg.Fields.Count == 0 || msg.Fields.Count > ComponentScalarDeltaSync.MaxFieldsPerDelta)
            throw new ArgumentException("Invalid ComponentScalarDeltaMessage.", nameof(msg));
        if (string.IsNullOrEmpty(msg.ComponentKey))
            throw new ArgumentException("ComponentKey required.", nameof(msg));

        byte[] keyBytes = Encoding.UTF8.GetBytes(msg.ComponentKey);
        if (keyBytes.Length > ComponentScalarDeltaSync.MaxComponentKeyBytes)
            throw new InvalidDataException($"ComponentKey length {keyBytes.Length} exceeds limit {ComponentScalarDeltaSync.MaxComponentKeyBytes}.");

        int size = 39 + keyBytes.Length;
        ulong seenFieldMask = 0;
        for (int i = 0; i < msg.Fields.Count; i++)
        {
            var f = msg.Fields[i];
            if (f.FieldIndex >= ComponentScalarDeltaSync.MaxFieldsPerDelta)
                throw new ArgumentException($"FieldIndex {f.FieldIndex} out of range.", nameof(msg));
            ulong bit = 1UL << f.FieldIndex;
            if ((seenFieldMask & bit) != 0)
                throw new ArgumentException($"Duplicate FieldIndex {f.FieldIndex} in ComponentScalarDeltaMessage.", nameof(msg));
            seenFieldMask |= bit;
            if (!ComponentScalarDeltaSync.IsFiniteScalar(f))
                throw new ArgumentException($"Non-finite float value at FieldIndex {f.FieldIndex}.", nameof(msg));
            size += 3;
            size += f.Kind switch
            {
                ScalarFieldKind.Int32 => 4,
                ScalarFieldKind.Single => 4,
                ScalarFieldKind.Boolean => 1,
                ScalarFieldKind.EnumInt32 => 4,
                ScalarFieldKind.IntRange => 8,
                ScalarFieldKind.FloatRange => 8,
                _ => throw new ArgumentException($"Unsupported ScalarFieldKind {msg.Fields[i].Kind}.", nameof(msg))
            };
        }

        byte[] buf = new byte[size];
        var span = buf.AsSpan();
        int offset = 0;
        BinaryPrimitives.WriteInt64LittleEndian(span[offset..], msg.HostEpoch); offset += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], msg.MapId); offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], msg.ThingId); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], msg.ThingSpawnGen); offset += 4;
        BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], msg.SchemaHash); offset += 8;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], msg.BaseRevision); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], msg.TargetRevision); offset += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)keyBytes.Length); offset += 2;
        keyBytes.CopyTo(span[offset..]); offset += keyBytes.Length;
        span[offset++] = (byte)msg.Fields.Count;

        for (int i = 0; i < msg.Fields.Count; i++)
        {
            var f = msg.Fields[i];
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], f.FieldIndex); offset += 2;
            span[offset++] = (byte)f.Kind;
            switch (f.Kind)
            {
                case ScalarFieldKind.Int32:
                case ScalarFieldKind.EnumInt32:
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], f.IntA); offset += 4;
                    break;
                case ScalarFieldKind.Single:
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], BitConverter.SingleToInt32Bits(f.FloatA)); offset += 4;
                    break;
                case ScalarFieldKind.Boolean:
                    span[offset++] = (byte)(f.IntA != 0 ? 1 : 0);
                    break;
                case ScalarFieldKind.IntRange:
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], f.IntA); offset += 4;
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], f.IntB); offset += 4;
                    break;
                case ScalarFieldKind.FloatRange:
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], BitConverter.SingleToInt32Bits(f.FloatA)); offset += 4;
                    BinaryPrimitives.WriteInt32LittleEndian(span[offset..], BitConverter.SingleToInt32Bits(f.FloatB)); offset += 4;
                    break;
            }
        }
        return buf;
    }

    public static bool TryDecodeComponentScalarDelta(ReadOnlySpan<byte> payload, out ComponentScalarDeltaMessage? msg)
    {
        msg = null;
        if (payload.Length < 44) return false;
        int offset = 0;
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(payload[offset..]); offset += 8;
        if (epoch <= 0) return false;
        int mapId = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]); offset += 4;
        int thingId = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]); offset += 4;
        uint spawnGen = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]); offset += 4;
        ulong schemaHash = BinaryPrimitives.ReadUInt64LittleEndian(payload[offset..]); offset += 8;
        uint baseRev = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]); offset += 4;
        uint targetRev = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]); offset += 4;
        if (targetRev <= baseRev) return false;
        ushort keyLen = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]); offset += 2;
        if (keyLen == 0 || keyLen > ComponentScalarDeltaSync.MaxComponentKeyBytes || offset + keyLen + 1 > payload.Length)
            return false;
        string compKey = Encoding.UTF8.GetString(payload.Slice(offset, keyLen)); offset += keyLen;
        byte fieldCount = payload[offset++];
        if (fieldCount == 0 || fieldCount > ComponentScalarDeltaSync.MaxFieldsPerDelta)
            return false;

        var fields = new List<ScalarFieldValue>(fieldCount);
        ulong seenFieldMask = 0;
        for (int i = 0; i < fieldCount; i++)
        {
            if (offset + 3 > payload.Length) return false;
            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]); offset += 2;
            if (idx >= ComponentScalarDeltaSync.MaxFieldsPerDelta) return false;
            ulong bit = 1UL << idx;
            if ((seenFieldMask & bit) != 0) return false;
            seenFieldMask |= bit;
            var kind = (ScalarFieldKind)payload[offset++];
            switch (kind)
            {
                case ScalarFieldKind.Int32:
                    if (offset + 4 > payload.Length) return false;
                    fields.Add(ScalarFieldValue.FromInt32(idx, BinaryPrimitives.ReadInt32LittleEndian(payload[offset..])));
                    offset += 4;
                    break;
                case ScalarFieldKind.EnumInt32:
                    if (offset + 4 > payload.Length) return false;
                    fields.Add(ScalarFieldValue.FromEnum(idx, BinaryPrimitives.ReadInt32LittleEndian(payload[offset..])));
                    offset += 4;
                    break;
                case ScalarFieldKind.Single:
                    if (offset + 4 > payload.Length) return false;
                    float fVal = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]));
                    if (!float.IsFinite(fVal)) return false;
                    fields.Add(ScalarFieldValue.FromSingle(idx, fVal));
                    offset += 4;
                    break;
                case ScalarFieldKind.Boolean:
                    if (offset + 1 > payload.Length) return false;
                    fields.Add(ScalarFieldValue.FromBoolean(idx, payload[offset++] != 0));
                    break;
                case ScalarFieldKind.IntRange:
                    if (offset + 8 > payload.Length) return false;
                    int iMin = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]); offset += 4;
                    int iMax = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]); offset += 4;
                    fields.Add(ScalarFieldValue.FromIntRange(idx, new Verse.IntRange(iMin, iMax)));
                    break;
                case ScalarFieldKind.FloatRange:
                    if (offset + 8 > payload.Length) return false;
                    float fMin = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload[offset..])); offset += 4;
                    float fMax = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload[offset..])); offset += 4;
                    if (!float.IsFinite(fMin) || !float.IsFinite(fMax)) return false;
                    fields.Add(ScalarFieldValue.FromFloatRange(idx, new Verse.FloatRange(fMin, fMax)));
                    break;
                default:
                    return false;
            }
        }

        if (offset != payload.Length)
            return false;
        msg = new ComponentScalarDeltaMessage(epoch, mapId, thingId, spawnGen, compKey, schemaHash, baseRev, targetRev, fields);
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
