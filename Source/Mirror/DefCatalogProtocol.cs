using System.Buffers.Binary;
using System.Text;

namespace RimCoop.Mirror;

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

public enum DefDegradationReason : byte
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

[Flags]
public enum CatalogTruncationFlags : byte
{
    None = 0,
    EntriesTruncated = 1 << 0,
    OmittedTruncated = 1 << 1,
    GridHashesTruncated = 1 << 2,
    AncestryTruncated = 1 << 3,
    ExtensionsTruncated = 1 << 4
}

[Flags]
public enum MirrorDataDomain : ushort
{
    None = 0,
    EntityCore = 1 << 0,
    Bills = 1 << 1,
    StorageFilter = 1 << 2,
    EquipmentAndInventory = 1 << 3,
    Health = 1 << 4,
    JobsAndSkills = 1 << 5,
    CustomComps = 1 << 6,
    InspectTabs = 1 << 7,
    GlobalComponent = 1 << 8,
    AllWritable = 0xFFFE,
    All = 0xFFFF
}

public enum MirrorDisplayMode : byte
{
    FullNative = 0,
    ReadOnlyEntity = 1,
    VisualPlaceholder = 2,
    PendingCatalog = 3
}

public readonly record struct DefCatalogKey(string PackageId, string DefTypeName, string DefName)
{
    public string NormalizedPackageId => (PackageId ?? string.Empty).Trim().ToLowerInvariant();
    public string NormalizedDefTypeName => (DefTypeName ?? string.Empty).Trim();
    public string NormalizedDefName => (DefName ?? string.Empty).Trim();

    public override string ToString() =>
        string.IsNullOrEmpty(NormalizedPackageId)
            ? $"{NormalizedDefTypeName}:{NormalizedDefName}"
            : $"{NormalizedPackageId}:{NormalizedDefTypeName}:{NormalizedDefName}";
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
    string RelatedDefName,
    string SourcePackageId = "",
    string SourcePackageName = "",
    DefDegradationReason Reason = DefDegradationReason.MissingPackage,
    string DefTypeName = "")
{
    public string EffectiveDefTypeName =>
        !string.IsNullOrWhiteSpace(DefTypeName) ? DefTypeName : KindToDefaultDefTypeName(Kind);

    public DefCatalogKey Key => new(SourcePackageId, EffectiveDefTypeName, DefName);

    public static string KindToDefaultDefTypeName(SurrogateDefKind kind) => kind switch
    {
        SurrogateDefKind.Thing => "ThingDef",
        SurrogateDefKind.Terrain => "TerrainDef",
        SurrogateDefKind.PawnKind => "PawnKindDef",
        SurrogateDefKind.Faction => "FactionDef",
        SurrogateDefKind.Hediff => "HediffDef",
        SurrogateDefKind.Color => "ColorDef",
        SurrogateDefKind.Roof => "RoofDef",
        SurrogateDefKind.WorldObject => "WorldObjectDef",
        SurrogateDefKind.Biome => "BiomeDef",
        SurrogateDefKind.Road => "RoadDef",
        SurrogateDefKind.River => "RiverDef",
        SurrogateDefKind.TileMutator => "TileMutatorDef",
        _ => "Def"
    };
}

public readonly record struct GridHashMapping(
    SurrogateDefKind Kind,
    ushort HostShortHash,
    string DefName);

public readonly record struct ClassAncestryEntry(
    string TypeFullName,
    IReadOnlyList<string> AncestorFullNames,
    string SourcePackageId = "",
    DefDegradationReason Reason = DefDegradationReason.MissingPackage);

public readonly record struct OmittedDefRecord(
    string PackageId,
    string PackageName,
    string DefTypeName,
    string DefName,
    string Label,
    DefDegradationReason Reason)
{
    public DefCatalogKey Key => new(PackageId, DefTypeName, DefName);
}

public readonly record struct AffectedDefExtensionRecord(
    string TargetDefTypeName,
    string TargetDefName,
    MirrorDataDomain AffectedDomains,
    string SourcePackageId,
    string SourcePackageName,
    string MemberDetail,
    DefDegradationReason Reason);

public sealed record DefCatalogPayload(
    long HostEpoch,
    bool IsFullSnapshotCatalog,
    IReadOnlyList<string> MissingModNames,
    IReadOnlyList<SurrogateDefEntry> Entries,
    IReadOnlyList<string> OmittedDefNames,
    IReadOnlyList<GridHashMapping> GridHashTable,
    IReadOnlyList<ClassAncestryEntry>? HostClassAncestry = null,
    IReadOnlyList<OmittedDefRecord>? OmittedRecords = null,
    IReadOnlyList<AffectedDefExtensionRecord>? AffectedDefExtensions = null,
    CatalogTruncationFlags Truncation = CatalogTruncationFlags.None,
    IReadOnlyList<string>? VersionMismatchModNames = null);

/// <summary>
/// Bounded binary codec for PacketType.DefCatalogSync (14).
/// Pure .NET (zero Verse/RimWorld dependency) so MirrorChecks can verify offline.
/// Supports WireVersion 3 (with per-entry package identity, degradation reason, truncation flags,
/// structured omitted records, and vanilla Def extensions) and backward-compatible decode of WireVersion 2.
/// </summary>
public static class DefCatalogCodec
{
    public const byte LegacyWireVersion = 2;
    public const byte WireVersion = 3;
    public const int MaxEntries = 65535;
    public const int MaxGridHashes = 65535;
    public const int MaxOmittedNames = 131072;
    public const int MaxMissingMods = 2048;
    public const int MaxClassAncestry = 16384;
    public const int MaxAncestorsPerClass = 16;
    public const int MaxAffectedExtensions = 32768;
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
        var omittedRecords = payload.OmittedRecords ?? Array.Empty<OmittedDefRecord>();
        if (omittedRecords.Count > MaxOmittedNames)
            throw new InvalidDataException($"OmittedRecords exceeds limit ({MaxOmittedNames}).");
        var affectedExts = payload.AffectedDefExtensions ?? Array.Empty<AffectedDefExtensionRecord>();
        if (affectedExts.Count > MaxAffectedExtensions)
            throw new InvalidDataException($"AffectedDefExtensions exceeds limit ({MaxAffectedExtensions}).");
        var versionMismatchMods = payload.VersionMismatchModNames ?? Array.Empty<string>();
        if (versionMismatchMods.Count > MaxMissingMods)
            throw new InvalidDataException($"VersionMismatchModNames exceeds limit ({MaxMissingMods}).");

        using var ms = new MemoryStream(1024 + payload.Entries.Count * 64);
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
            WriteString(w, e.SourcePackageId ?? string.Empty);
            WriteString(w, e.SourcePackageName ?? string.Empty);
            w.Write((byte)e.Reason);
            WriteString(w, e.DefTypeName ?? string.Empty);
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
            WriteString(w, entry.SourcePackageId ?? string.Empty);
            w.Write((byte)entry.Reason);
        }

        w.Write((byte)payload.Truncation);

        w.Write((ushort)versionMismatchMods.Count);
        for (int i = 0; i < versionMismatchMods.Count; i++)
        {
            WriteString(w, versionMismatchMods[i] ?? string.Empty);
        }

        w.Write(omittedRecords.Count);
        for (int i = 0; i < omittedRecords.Count; i++)
        {
            var o = omittedRecords[i];
            WriteString(w, o.PackageId ?? string.Empty);
            WriteString(w, o.PackageName ?? string.Empty);
            WriteString(w, o.DefTypeName ?? string.Empty);
            WriteString(w, o.DefName ?? string.Empty);
            WriteString(w, o.Label ?? string.Empty);
            w.Write((byte)o.Reason);
        }

        w.Write(affectedExts.Count);
        for (int i = 0; i < affectedExts.Count; i++)
        {
            var ext = affectedExts[i];
            WriteString(w, ext.TargetDefTypeName ?? string.Empty);
            WriteString(w, ext.TargetDefName ?? string.Empty);
            w.Write((ushort)ext.AffectedDomains);
            WriteString(w, ext.SourcePackageId ?? string.Empty);
            WriteString(w, ext.SourcePackageName ?? string.Empty);
            WriteString(w, ext.MemberDetail ?? string.Empty);
            w.Write((byte)ext.Reason);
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
            if (ver != WireVersion && ver != LegacyWireVersion) return false;
            bool isV3 = ver >= WireVersion;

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

                string srcPkgId = string.Empty;
                string srcPkgName = string.Empty;
                DefDegradationReason reason = DefDegradationReason.MissingPackage;
                string defTypeName = string.Empty;
                if (isV3)
                {
                    if (!TryReadString(r, out srcPkgId)) return false;
                    if (!TryReadString(r, out srcPkgName)) return false;
                    if (ms.Length - ms.Position < 1) return false;
                    byte reasonByte = r.ReadByte();
                    if (!Enum.IsDefined(typeof(DefDegradationReason), reasonByte)) return false;
                    reason = (DefDegradationReason)reasonByte;
                    if (!TryReadString(r, out defTypeName)) return false;
                }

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
                    related,
                    srcPkgId,
                    srcPkgName,
                    reason,
                    defTypeName));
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
                string srcPkg = string.Empty;
                DefDegradationReason reason = DefDegradationReason.MissingPackage;
                if (isV3)
                {
                    if (!TryReadString(r, out srcPkg)) return false;
                    if (ms.Length - ms.Position < 1) return false;
                    byte rByte = r.ReadByte();
                    if (!Enum.IsDefined(typeof(DefDegradationReason), rByte)) return false;
                    reason = (DefDegradationReason)rByte;
                }
                ancestryList.Add(new ClassAncestryEntry(typeName, ancestors, srcPkg, reason));
            }

            var truncation = CatalogTruncationFlags.None;
            List<string>? versionMismatchMods = null;
            List<OmittedDefRecord>? omittedRecords = null;
            List<AffectedDefExtensionRecord>? affectedExts = null;

            if (isV3)
            {
                if (ms.Length - ms.Position < 1 + 2) return false;
                truncation = (CatalogTruncationFlags)r.ReadByte();
                if (((byte)truncation & ~0x1F) != 0) return false;

                ushort mismatchCount = r.ReadUInt16();
                if (mismatchCount > MaxMissingMods) return false;
                versionMismatchMods = new List<string>(mismatchCount);
                for (int i = 0; i < mismatchCount; i++)
                {
                    if (!TryReadString(r, out string mName)) return false;
                    versionMismatchMods.Add(mName);
                }

                if (ms.Length - ms.Position < 4) return false;
                int omRecCount = r.ReadInt32();
                if (omRecCount < 0 || omRecCount > MaxOmittedNames) return false;
                omittedRecords = new List<OmittedDefRecord>(omRecCount);
                for (int i = 0; i < omRecCount; i++)
                {
                    if (!TryReadString(r, out string pkgId)) return false;
                    if (!TryReadString(r, out string pkgName)) return false;
                    if (!TryReadString(r, out string defType)) return false;
                    if (!TryReadString(r, out string defName) || string.IsNullOrWhiteSpace(defName)) return false;
                    if (!TryReadString(r, out string label)) return false;
                    if (ms.Length - ms.Position < 1) return false;
                    byte rByte = r.ReadByte();
                    if (!Enum.IsDefined(typeof(DefDegradationReason), rByte)) return false;
                    omittedRecords.Add(new OmittedDefRecord(pkgId, pkgName, defType, defName, label, (DefDegradationReason)rByte));
                }

                if (ms.Length - ms.Position < 4) return false;
                int extCount = r.ReadInt32();
                if (extCount < 0 || extCount > MaxAffectedExtensions) return false;
                affectedExts = new List<AffectedDefExtensionRecord>(extCount);
                for (int i = 0; i < extCount; i++)
                {
                    if (!TryReadString(r, out string targetType) || string.IsNullOrWhiteSpace(targetType)) return false;
                    if (!TryReadString(r, out string targetDef) || string.IsNullOrWhiteSpace(targetDef)) return false;
                    if (ms.Length - ms.Position < 2) return false;
                    var domains = (MirrorDataDomain)r.ReadUInt16();
                    if (!TryReadString(r, out string srcPkgId)) return false;
                    if (!TryReadString(r, out string srcPkgName)) return false;
                    if (!TryReadString(r, out string detail)) return false;
                    if (ms.Length - ms.Position < 1) return false;
                    byte rByte = r.ReadByte();
                    if (!Enum.IsDefined(typeof(DefDegradationReason), rByte)) return false;
                    affectedExts.Add(new AffectedDefExtensionRecord(
                        targetType,
                        targetDef,
                        domains,
                        srcPkgId,
                        srcPkgName,
                        detail,
                        (DefDegradationReason)rByte));
                }
            }

            if (ms.Position != ms.Length) return false;

            payload = new DefCatalogPayload(
                epoch,
                isFull,
                missingMods.AsReadOnly(),
                entries.AsReadOnly(),
                omitted.AsReadOnly(),
                gridHashes.AsReadOnly(),
                ancestryList.AsReadOnly(),
                omittedRecords?.AsReadOnly(),
                affectedExts?.AsReadOnly(),
                truncation,
                versionMismatchMods?.AsReadOnly());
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
