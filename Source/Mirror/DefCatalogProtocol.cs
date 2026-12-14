using System.Buffers.Binary;
using System.Text;

namespace RimStream.Mirror;

public enum SurrogateDefKind : byte
{
    Thing = 1,
    Terrain = 2,
    PawnKind = 3,
    Faction = 4,
    Hediff = 5,
    Color = 6,
    Roof = 7,
    WorldObject = 8,
    Biome = 9,
    Road = 10,
    River = 11,
    TileMutator = 12
}

[Flags]
public enum SurrogateThingFlags : ushort
{
    None = 0,
    Selectable = 1 << 0,
    UseHitPoints = 1 << 1,
    SaveCompressible = 1 << 2,
    IsApparel = 1 << 3,
    IsWeapon = 1 << 4,
    IsHumanlike = 1 << 5,
    IsAnimal = 1 << 6,
    IsMech = 1 << 7,
    IsVehicle = 1 << 8,
    IsBlueprintOrFrame = 1 << 9,
    IsPlant = 1 << 10,
    IsFilth = 1 << 11,
    IsBuilding = 1 << 12,
    IsCorpse = 1 << 13,
    IsWater = 1 << 14,
    IsFoundation = 1 << 15
}

public readonly record struct SurrogateDefEntry(
    SurrogateDefKind Kind,
    string DefName,
    ushort HostShortHash,
    string Label,
    byte Category,
    byte SizeX,
    byte SizeZ,
    byte Passability,
    byte AltitudeLayer,
    float FillPercent,
    int StackLimit,
    int MaxHitPoints,
    uint ColorRgba,
    ushort Flags,
    string RelatedDefName);

public readonly record struct GridHashMapping(
    SurrogateDefKind Kind,
    ushort HostShortHash,
    string DefName);

public readonly record struct ClassAncestryEntry(
    string TypeFullName,
    IReadOnlyList<string> AncestorFullNames);

public sealed record DefCatalogPayload(
    long HostEpoch,
    bool IsFullSnapshotCatalog,
    IReadOnlyList<string> MissingModNames,
    IReadOnlyList<SurrogateDefEntry> Entries,
    IReadOnlyList<string> OmittedDefNames,
    IReadOnlyList<GridHashMapping> GridHashTable,
    IReadOnlyList<ClassAncestryEntry>? HostClassAncestry = null);

/// <summary>
/// Bounded binary codec for PacketType.DefCatalogSync (14).
/// Pure .NET (zero Verse/RimWorld dependency) so MirrorChecks can verify offline.
/// </summary>
public static class DefCatalogCodec
{
    public const byte WireVersion = 2;
    public const int MaxEntries = 65535;
    public const int MaxGridHashes = 65535;
    public const int MaxOmittedNames = 131072;
    public const int MaxMissingMods = 2048;
    public const int MaxClassAncestry = 16384;
    public const int MaxAncestorsPerClass = 16;
    public const int MaxStringBytes = 512;

    public static byte[] Encode(DefCatalogPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.HostEpoch <= 0)
            throw new ArgumentOutOfRangeException(nameof(payload));
        if (payload.MissingModNames.Count > MaxMissingMods)
            throw new InvalidDataException($"MissingModNames exceeds limit ({MaxMissingMods}).");
        if (payload.Entries.Count > MaxEntries)
            throw new InvalidDataException($"Entries exceeds limit ({MaxEntries}).");
        if (payload.OmittedDefNames.Count > MaxOmittedNames)
            throw new InvalidDataException($"OmittedDefNames exceeds limit ({MaxOmittedNames}).");
        if (payload.GridHashTable.Count > MaxGridHashes)
            throw new InvalidDataException($"GridHashTable exceeds limit ({MaxGridHashes}).");
        var ancestry = payload.HostClassAncestry ?? Array.Empty<ClassAncestryEntry>();
        if (ancestry.Count > MaxClassAncestry)
            throw new InvalidDataException($"HostClassAncestry exceeds limit ({MaxClassAncestry}).");

        using var ms = new MemoryStream(1024 + payload.Entries.Count * 48);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        w.Write(WireVersion);
        w.Write(payload.HostEpoch);
        w.Write(payload.IsFullSnapshotCatalog);

        w.Write((ushort)payload.MissingModNames.Count);
        for (int i = 0; i < payload.MissingModNames.Count; i++)
        {
            WriteString(w, payload.MissingModNames[i] ?? string.Empty);
        }

        w.Write(payload.Entries.Count);
        for (int i = 0; i < payload.Entries.Count; i++)
        {
            var e = payload.Entries[i];
            w.Write((byte)e.Kind);
            WriteString(w, e.DefName ?? string.Empty);
            w.Write(e.HostShortHash);
            WriteString(w, e.Label ?? string.Empty);
            w.Write(e.Category);
            w.Write(e.SizeX);
            w.Write(e.SizeZ);
            w.Write(e.Passability);
            w.Write(e.AltitudeLayer);
            w.Write(e.FillPercent);
            w.Write(e.StackLimit);
            w.Write(e.MaxHitPoints);
            w.Write(e.ColorRgba);
            w.Write(e.Flags);
            WriteString(w, e.RelatedDefName ?? string.Empty);
        }

        w.Write(payload.OmittedDefNames.Count);
        for (int i = 0; i < payload.OmittedDefNames.Count; i++)
        {
            WriteString(w, payload.OmittedDefNames[i] ?? string.Empty);
        }

        w.Write(payload.GridHashTable.Count);
        for (int i = 0; i < payload.GridHashTable.Count; i++)
        {
            var g = payload.GridHashTable[i];
            w.Write((byte)g.Kind);
            w.Write(g.HostShortHash);
            WriteString(w, g.DefName ?? string.Empty);
        }

        w.Write(ancestry.Count);
        for (int i = 0; i < ancestry.Count; i++)
        {
            var entry = ancestry[i];
            WriteString(w, entry.TypeFullName ?? string.Empty);
            var ancestors = entry.AncestorFullNames ?? Array.Empty<string>();
            if (ancestors.Count > MaxAncestorsPerClass)
                throw new InvalidDataException($"Ancestors count exceeds limit ({MaxAncestorsPerClass}).");
            w.Write((byte)ancestors.Count);
            for (int j = 0; j < ancestors.Count; j++)
            {
                WriteString(w, ancestors[j] ?? string.Empty);
            }
        }

        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out DefCatalogPayload? payload)
    {
        payload = null;
        if (data.Length < 1 + 8 + 1 + 2 + 4 + 4 + 4)
            return false;

        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte ver = r.ReadByte();
            if (ver != WireVersion) return false;

            long epoch = r.ReadInt64();
            if (epoch <= 0) return false;

            bool isFull = r.ReadBoolean();

            ushort missingCount = r.ReadUInt16();
            if (missingCount > MaxMissingMods) return false;
            var missingMods = new List<string>(missingCount);
            for (int i = 0; i < missingCount; i++)
            {
                if (!TryReadString(r, out string name)) return false;
                missingMods.Add(name);
            }

            int entryCount = r.ReadInt32();
            if (entryCount < 0 || entryCount > MaxEntries) return false;
            var entries = new List<SurrogateDefEntry>(entryCount);
            for (int i = 0; i < entryCount; i++)
            {
                if (ms.Length - ms.Position < 1) return false;
                byte kindByte = r.ReadByte();
                if (!Enum.IsDefined(typeof(SurrogateDefKind), kindByte)) return false;
                if (!TryReadString(r, out string defName) || string.IsNullOrWhiteSpace(defName)) return false;
                if (ms.Length - ms.Position < 2) return false;
                ushort shortHash = r.ReadUInt16();
                if (!TryReadString(r, out string label)) return false;
                if (ms.Length - ms.Position < 1 + 1 + 1 + 1 + 1 + 4 + 4 + 4 + 4 + 2) return false;
                byte category = r.ReadByte();
                byte sizeX = r.ReadByte();
                byte sizeZ = r.ReadByte();
                byte passability = r.ReadByte();
                byte altitudeLayer = r.ReadByte();
                float fillPercent = r.ReadSingle();
                int stackLimit = r.ReadInt32();
                int maxHitPoints = r.ReadInt32();
                uint colorRgba = r.ReadUInt32();
                ushort flags = r.ReadUInt16();
                if (!TryReadString(r, out string related)) return false;

                entries.Add(new SurrogateDefEntry(
                    (SurrogateDefKind)kindByte,
                    defName,
                    shortHash,
                    label,
                    category,
                    sizeX,
                    sizeZ,
                    passability,
                    altitudeLayer,
                    fillPercent,
                    stackLimit,
                    maxHitPoints,
                    colorRgba,
                    flags,
                    related));
            }

            if (ms.Length - ms.Position < 4) return false;
            int omittedCount = r.ReadInt32();
            if (omittedCount < 0 || omittedCount > MaxOmittedNames) return false;
            var omitted = new List<string>(omittedCount);
            for (int i = 0; i < omittedCount; i++)
            {
                if (!TryReadString(r, out string name)) return false;
                omitted.Add(name);
            }

            if (ms.Length - ms.Position < 4) return false;
            int gridCount = r.ReadInt32();
            if (gridCount < 0 || gridCount > MaxGridHashes) return false;
            var gridHashes = new List<GridHashMapping>(gridCount);
            for (int i = 0; i < gridCount; i++)
            {
                if (ms.Length - ms.Position < 3) return false;
                byte kindByte = r.ReadByte();
                if (!Enum.IsDefined(typeof(SurrogateDefKind), kindByte)) return false;
                ushort shortHash = r.ReadUInt16();
                if (!TryReadString(r, out string defName)) return false;
                gridHashes.Add(new GridHashMapping((SurrogateDefKind)kindByte, shortHash, defName));
            }

            if (ms.Length - ms.Position < 4) return false;
            int ancestryCount = r.ReadInt32();
            if (ancestryCount < 0 || ancestryCount > MaxClassAncestry) return false;
            var ancestryList = new List<ClassAncestryEntry>(ancestryCount);
            for (int i = 0; i < ancestryCount; i++)
            {
                if (!TryReadString(r, out string typeName) || string.IsNullOrWhiteSpace(typeName)) return false;
                if (ms.Length - ms.Position < 1) return false;
                byte ancCount = r.ReadByte();
                if (ancCount > MaxAncestorsPerClass) return false;
                var ancestors = new string[ancCount];
                for (int j = 0; j < ancCount; j++)
                {
                    if (!TryReadString(r, out string ancName) || string.IsNullOrWhiteSpace(ancName)) return false;
                    ancestors[j] = ancName;
                }
                ancestryList.Add(new ClassAncestryEntry(typeName, ancestors));
            }

            if (ms.Position != ms.Length) return false;

            payload = new DefCatalogPayload(
                epoch,
                isFull,
                missingMods.AsReadOnly(),
                entries.AsReadOnly(),
                omitted.AsReadOnly(),
                gridHashes.AsReadOnly(),
                ancestryList.AsReadOnly());
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxStringBytes)
        {
            bytes = TruncateUtf8Bytes(bytes, MaxStringBytes);
        }
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static bool TryReadString(BinaryReader r, out string value)
    {
        value = string.Empty;
        if (r.BaseStream.Length - r.BaseStream.Position < 2) return false;
        ushort len = r.ReadUInt16();
        if (len > MaxStringBytes || r.BaseStream.Length - r.BaseStream.Position < len) return false;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len) return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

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
