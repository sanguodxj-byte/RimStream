using System.Text;

namespace RimCoop.Net;

public enum PlaceholderMarkerOp : byte
{
    Upsert = 1,
    Remove = 2
}

public enum PlaceholderMarkerReason : byte
{
    None = 0,
    MissingPackage = 1,
    VersionMismatch = 2,
    MissingType = 3,
    CatalogPending = 4,
    CatalogTruncated = 5,
    UnverifiedExtension = 6,
    UnsafeInstantiation = 7
}

public readonly record struct PlaceholderMarkerWireEntry(
    PlaceholderMarkerOp Op,
    int ThingId,
    ulong Revision,
    short PosX,
    short PosZ,
    byte Rot4,
    byte SizeX,
    byte SizeZ,
    byte Category,
    PlaceholderMarkerReason Reason,
    string DefName,
    string Label,
    string SourcePackageName);

public sealed record PlaceholderMarkerBatchPayload(
    long HostEpoch,
    int MapId,
    int MapGeneration,
    IReadOnlyList<PlaceholderMarkerWireEntry> Entries);

/// <summary>
/// Bounded binary wire codec for Host -> Client visual placeholder markers (T4-06).
/// Pure .NET with zero Verse dependency so NetChecks and MirrorChecks can test wire bounds directly.
/// </summary>
public static class PlaceholderMarkerCodec
{
    public const byte WireVersion = 1;
    public const int MaxEntriesPerBatch = 256;
    public const int MaxPayloadBytes = 65536;
    public const short MaxCoordinate = 4096;
    public const byte MaxFootprintSize = 32;
    public const int MaxDefNameBytes = 128;
    public const int MaxTextBytes = 256;

    public static byte[] Encode(PlaceholderMarkerBatchPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.HostEpoch <= 0)
            throw new ArgumentOutOfRangeException(nameof(payload.HostEpoch));
        if (payload.MapId < 0)
            throw new ArgumentOutOfRangeException(nameof(payload.MapId));
        if (payload.MapGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(payload.MapGeneration));
        if (payload.Entries == null || payload.Entries.Count is < 1 or > MaxEntriesPerBatch)
            throw new InvalidDataException($"PlaceholderMarker entries count out of range ({payload.Entries?.Count ?? 0}).");

        using var ms = new MemoryStream(64 + payload.Entries.Count * 48);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        w.Write(WireVersion);
        w.Write(payload.HostEpoch);
        w.Write(payload.MapId);
        w.Write(payload.MapGeneration);
        w.Write((ushort)payload.Entries.Count);

        for (int i = 0; i < payload.Entries.Count; i++)
        {
            var e = payload.Entries[i];
            if (!Enum.IsDefined(typeof(PlaceholderMarkerOp), e.Op))
                throw new InvalidDataException("Invalid PlaceholderMarkerOp.");
            if (e.ThingId <= 0 || e.Revision == 0)
                throw new InvalidDataException("PlaceholderMarker requires positive ThingId and non-zero Revision.");

            w.Write((byte)e.Op);
            w.Write(e.ThingId);
            w.Write(e.Revision);

            if (e.Op == PlaceholderMarkerOp.Upsert)
            {
                if (e.PosX < 0 || e.PosX > MaxCoordinate || e.PosZ < 0 || e.PosZ > MaxCoordinate)
                    throw new InvalidDataException($"PlaceholderMarker coordinates out of bounds ({e.PosX},{e.PosZ}).");
                if (e.Rot4 > 3)
                    throw new InvalidDataException($"PlaceholderMarker Rot4 out of bounds ({e.Rot4}).");
                if (e.SizeX is < 1 or > MaxFootprintSize || e.SizeZ is < 1 or > MaxFootprintSize)
                    throw new InvalidDataException($"PlaceholderMarker footprint out of bounds ({e.SizeX}x{e.SizeZ}).");
                if (!Enum.IsDefined(typeof(PlaceholderMarkerReason), e.Reason))
                    throw new InvalidDataException("Invalid PlaceholderMarkerReason.");

                w.Write(e.PosX);
                w.Write(e.PosZ);
                w.Write(e.Rot4);
                w.Write(e.SizeX);
                w.Write(e.SizeZ);
                w.Write(e.Category);
                w.Write((byte)e.Reason);
                WriteBoundedString(w, e.DefName ?? string.Empty, MaxDefNameBytes);
                WriteBoundedString(w, e.Label ?? string.Empty, MaxTextBytes);
                WriteBoundedString(w, e.SourcePackageName ?? string.Empty, MaxTextBytes);
            }
        }

        w.Flush();
        if (ms.Length > MaxPayloadBytes)
            throw new InvalidDataException($"PlaceholderMarkerBatchPayload exceeds {MaxPayloadBytes} bytes ({ms.Length}).");
        return ms.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out PlaceholderMarkerBatchPayload? payload)
    {
        payload = null;
        if (data.Length < 1 + 8 + 4 + 4 + 2 || data.Length > MaxPayloadBytes)
            return false;

        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte ver = r.ReadByte();
            if (ver != WireVersion) return false;

            long epoch = r.ReadInt64();
            if (epoch <= 0) return false;

            int mapId = r.ReadInt32();
            int mapGen = r.ReadInt32();
            if (mapId < 0 || mapGen < 0) return false;

            ushort count = r.ReadUInt16();
            if (count == 0 || count > MaxEntriesPerBatch) return false;

            var entries = new List<PlaceholderMarkerWireEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if (ms.Length - ms.Position < 1 + 4 + 8) return false;
                byte opByte = r.ReadByte();
                if (!Enum.IsDefined(typeof(PlaceholderMarkerOp), opByte)) return false;
                var op = (PlaceholderMarkerOp)opByte;
                int thingId = r.ReadInt32();
                ulong rev = r.ReadUInt64();
                if (thingId <= 0 || rev == 0) return false;

                if (op == PlaceholderMarkerOp.Remove)
                {
                    entries.Add(new PlaceholderMarkerWireEntry(
                        PlaceholderMarkerOp.Remove,
                        thingId,
                        rev,
                        0,
                        0,
                        0,
                        1,
                        1,
                        0,
                        PlaceholderMarkerReason.None,
                        string.Empty,
                        string.Empty,
                        string.Empty));
                    continue;
                }

                if (ms.Length - ms.Position < 2 + 2 + 1 + 1 + 1 + 1 + 1) return false;
                short posX = r.ReadInt16();
                short posZ = r.ReadInt16();
                byte rot = r.ReadByte();
                byte sizeX = r.ReadByte();
                byte sizeZ = r.ReadByte();
                byte category = r.ReadByte();
                byte reasonByte = r.ReadByte();

                if (posX < 0 || posX > MaxCoordinate || posZ < 0 || posZ > MaxCoordinate) return false;
                if (rot > 3) return false;
                if (sizeX is < 1 or > MaxFootprintSize || sizeZ is < 1 or > MaxFootprintSize) return false;
                if (!Enum.IsDefined(typeof(PlaceholderMarkerReason), reasonByte)) return false;

                if (!TryReadBoundedString(r, MaxDefNameBytes, out string defName) || string.IsNullOrWhiteSpace(defName))
                    return false;
                if (!TryReadBoundedString(r, MaxTextBytes, out string label))
                    return false;
                if (!TryReadBoundedString(r, MaxTextBytes, out string pkgName))
                    return false;

                entries.Add(new PlaceholderMarkerWireEntry(
                    PlaceholderMarkerOp.Upsert,
                    thingId,
                    rev,
                    posX,
                    posZ,
                    rot,
                    sizeX,
                    sizeZ,
                    category,
                    (PlaceholderMarkerReason)reasonByte,
                    defName,
                    label,
                    pkgName));
            }

            if (ms.Position != ms.Length) return false;
            payload = new PlaceholderMarkerBatchPayload(epoch, mapId, mapGen, entries.AsReadOnly());
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteBoundedString(BinaryWriter w, string value, int maxBytes)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        if (utf8.Length > maxBytes)
        {
            int len = maxBytes;
            while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
            if (len > 0 && (utf8[len - 1] & 0x80) != 0) len--;
            byte[] trimmed = new byte[len];
            Buffer.BlockCopy(utf8, 0, trimmed, 0, len);
            utf8 = trimmed;
        }
        w.Write((ushort)utf8.Length);
        w.Write(utf8);
    }

    private static bool TryReadBoundedString(BinaryReader r, int maxBytes, out string value)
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
