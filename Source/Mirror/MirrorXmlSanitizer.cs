using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace RimCoop.Mirror;

public enum SanitizeHolderKind : byte
{
    Unknown = 0,
    Global = 1,
    WorldObject = 2,
    Map = 3,
    Thing = 4,
    Pawn = 5,
    Zone = 6,
    StorageGroup = 7,
    Policy = 8
}

public enum SanitizeActionKind : byte
{
    ClassRewritten = 1,
    ElementRemoved = 2,
    ElementNulled = 3,
    ListItemPruned = 4,
    DictEntryPruned = 5,
    BodyPartPruned = 6,
    PlanetLayerPruned = 7,
    GridRemapped = 8
}

public readonly record struct SanitizeDiagnosticRecord(
    SanitizeHolderKind HolderKind,
    int MapId,
    int HolderId,
    string HolderDefName,
    string HolderClassName,
    string FieldPath,
    MirrorDataDomain AffectedDomain,
    string MissingIdentity,
    DefDegradationReason Reason,
    SanitizeActionKind Action,
    MirrorDisplayMode ResultingDisplayMode);

public readonly record struct RemovedEntityMarkerSeed(
    int MapId,
    int ThingId,
    string RawLoadId,
    string DefName,
    string ClassName,
    bool HasPosition,
    short PosX,
    short PosZ,
    byte Rot4,
    byte SizeX,
    byte SizeZ,
    byte Category,
    string Label,
    string SourcePackageName,
    DefDegradationReason Reason);

public readonly record struct KnownEntityVisualMeta(
    byte SizeX,
    byte SizeZ,
    byte Category,
    string Label,
    string SourcePackageName,
    DefDegradationReason Reason);

public sealed class SanitizeReport
{
    public static SanitizeReport Empty { get; } = new(
        default,
        Array.Empty<SanitizeDiagnosticRecord>(),
        Array.Empty<RemovedEntityMarkerSeed>(),
        diagnosticsTruncated: false);

    public SanitizeStats Stats { get; }
    public IReadOnlyList<SanitizeDiagnosticRecord> Records { get; }
    public IReadOnlyList<RemovedEntityMarkerSeed> RemovedMarkers { get; }
    public bool DiagnosticsTruncated { get; }

    public SanitizeReport(
        SanitizeStats stats,
        IReadOnlyList<SanitizeDiagnosticRecord> records,
        IReadOnlyList<RemovedEntityMarkerSeed> removedMarkers,
        bool diagnosticsTruncated = false)
    {
        Stats = stats;
        Records = records ?? Array.Empty<SanitizeDiagnosticRecord>();
        RemovedMarkers = removedMarkers ?? Array.Empty<RemovedEntityMarkerSeed>();
        DiagnosticsTruncated = diagnosticsTruncated;
    }
}

public sealed class MirrorXmlSanitizerContext
{
    public Func<string, bool>? TypeExists { get; init; }
    public Func<string, string?, string?, string?>? ResolveMissingClass { get; init; }
    public Func<SurrogateDefKind, ushort, ushort>? RemapShortHash { get; init; }
    public Func<string, bool>? IsOmittedDefName { get; init; }
    public Func<string, string?>? TryGetFallbackDefName { get; init; }
    public Func<string, bool>? BodyDefExists { get; init; }
    public Func<string, bool>? PlanetLayerDefExists { get; init; }
    public Func<string, string, bool>? DictionaryKeyExists { get; init; }
    public Func<string, string, bool>? DefExistsForContainer { get; init; }
    public Func<string, string, string?>? ResolveTagTextFallback { get; init; }
    public Func<string, string?>? GetSurrogateThingClass { get; init; }
    public Func<string, bool>? ShouldNullElementByTag { get; init; }

    // T4-01 & T4-06 structured diagnostic and visual placeholder hooks (pure .NET)
    public int DefaultMapId { get; init; } = -1;
    public SanitizeHolderKind DefaultHolderKind { get; init; } = SanitizeHolderKind.Unknown;
    public int DefaultHolderId { get; init; } = -1;
    public string DefaultHolderDefName { get; init; } = string.Empty;
    public string DefaultHolderClassName { get; init; } = string.Empty;
    public Func<string, string, DefDegradationReason>? ResolveDegradationReason { get; init; }
    public Func<string, KnownEntityVisualMeta?>? ResolveKnownEntityMeta { get; init; }
    public bool IsCatalogPending { get; init; }
}

public struct SanitizeStats
{
    public int GridsRemapped;
    public int MissingClassesRewritten;
    public int MissingElementsRemoved;
    public int MissingStandaloneNulled;
    public int DictEntriesPruned;
    public int UnsafeListItemsPruned;
    public int BodyPartsPruned;
    public int PlanetLayersPruned;
}

/// <summary>
/// Pure-.NET XML sanitizer applied before Scribe loading on Mirror Clients running in
/// mod-tolerant asymmetric mode. Eliminates missing C# Class exceptions, Base64 grid
/// shortHash mismatches/collisions, missing PlanetLayers, invalid BodyDef indices,
/// and dictionary null/duplicate keys cleanly, while emitting structured T4-01/T4-06
/// diagnostic records and pre-removal ground marker seeds without retaining live Verse objects.
/// </summary>
public static class MirrorXmlSanitizer
{
    public const int MaxDiagnosticRecords = 32768;
    public const int MaxRemovedMarkers = 8192;

    private readonly record struct ScopeState(
        SanitizeHolderKind HolderKind,
        int MapId,
        int HolderId,
        string HolderDefName,
        string HolderClassName,
        bool IsInsideContainer,
        string FieldPath);

    private sealed class Collector
    {
        public readonly List<SanitizeDiagnosticRecord> Records = new();
        public readonly List<RemovedEntityMarkerSeed> Markers = new();
        public bool Truncated;

        public void AddRecord(in SanitizeDiagnosticRecord record)
        {
            if (Records.Count >= MaxDiagnosticRecords)
            {
                Truncated = true;
                return;
            }
            Records.Add(record);
        }

        public void AddMarker(in RemovedEntityMarkerSeed marker)
        {
            if (Markers.Count >= MaxRemovedMarkers)
            {
                Truncated = true;
                return;
            }
            Markers.Add(marker);
        }
    }

    private static readonly Dictionary<string, (SurrogateDefKind Kind, bool Compressed)> GridTags = new(StringComparer.Ordinal)
    {
        ["topGrid"] = (SurrogateDefKind.Terrain, false),
        ["topGridDeflate"] = (SurrogateDefKind.Terrain, true),
        ["underGrid"] = (SurrogateDefKind.Terrain, false),
        ["underGridDeflate"] = (SurrogateDefKind.Terrain, true),
        ["foundationGrid"] = (SurrogateDefKind.Terrain, false),
        ["foundationGridDeflate"] = (SurrogateDefKind.Terrain, true),
        ["tempGrid"] = (SurrogateDefKind.Terrain, false),
        ["tempGridDeflate"] = (SurrogateDefKind.Terrain, true),
        ["colorGrid"] = (SurrogateDefKind.Color, false),
        ["colorGridDeflate"] = (SurrogateDefKind.Color, true),
        ["roofs"] = (SurrogateDefKind.Roof, false),
        ["roofsDeflate"] = (SurrogateDefKind.Roof, true),
        ["compressedThingMap"] = (SurrogateDefKind.Thing, false),
        ["compressedThingMapDeflate"] = (SurrogateDefKind.Thing, true),
        ["tileBiome"] = (SurrogateDefKind.Biome, false),
        ["tileBiomeDeflate"] = (SurrogateDefKind.Biome, true),
        ["defGrid"] = (SurrogateDefKind.Thing, false),
        ["defGridDeflate"] = (SurrogateDefKind.Thing, true),
        ["tileRoadDef"] = (SurrogateDefKind.Road, false),
        ["tileRoadDefDeflate"] = (SurrogateDefKind.Road, true),
        ["tileRiverDef"] = (SurrogateDefKind.River, false),
        ["tileRiverDefDeflate"] = (SurrogateDefKind.River, true),
        ["tileMutatorDefs"] = (SurrogateDefKind.TileMutator, false),
        ["tileMutatorDefsDeflate"] = (SurrogateDefKind.TileMutator, true)
    };

    private static readonly HashSet<string> DefNamedChildListContainers = new(StringComparer.Ordinal)
    {
        "allDesignations",
        "allTraits",
        "memories",
        "abilities",
        "xenogenes",
        "endogenes",
        "precepts",
        "needs",
        "titles",
        "things",
        "innerList"
    };

    private static readonly HashSet<string> DirectDefTextListContainers = new(StringComparer.Ordinal)
    {
        "memes",
        "mutatorsNullable",
        "allowedDefs",
        "forbiddenDefs",
        "activeConcepts",
        "genes"
    };

    private static readonly HashSet<string> ContainerHoldingTags = new(StringComparer.Ordinal)
    {
        "innerContainer",
        "innerList",
        "apparel",
        "wornApparel",
        "equipment",
        "inventory",
        "carriedThing",
        "holdingOwner"
    };

    public static byte[] SanitizeXmlBytes(byte[] utf8Bytes, MirrorXmlSanitizerContext ctx, out SanitizeStats stats)
    {
        byte[] result = SanitizeXmlBytesWithReport(utf8Bytes, ctx, out SanitizeReport report);
        stats = report.Stats;
        return result;
    }

    public static byte[] SanitizeXmlBytesWithReport(byte[] utf8Bytes, MirrorXmlSanitizerContext ctx, out SanitizeReport report)
    {
        ArgumentNullException.ThrowIfNull(utf8Bytes);
        ArgumentNullException.ThrowIfNull(ctx);
        if (utf8Bytes.Length == 0)
        {
            report = SanitizeReport.Empty;
            return utf8Bytes;
        }

        var doc = new XmlDocument { PreserveWhitespace = false };
        using (var inMs = new MemoryStream(utf8Bytes, writable: false))
        using (var sr = new StreamReader(inMs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            doc.Load(sr);
        }
        if (doc.DocumentElement == null)
        {
            report = SanitizeReport.Empty;
            return utf8Bytes;
        }

        var stats = default(SanitizeStats);
        var collector = new Collector();
        var rootScope = CreateInitialScope(doc.DocumentElement, ctx);
        var removedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        SanitizePlanetLayers(doc.DocumentElement, ctx, removedLayerIds, collector, ref stats);
        SanitizeNodeRecursive(doc.DocumentElement, doc.DocumentElement, rootScope, ctx, removedLayerIds, collector, ref stats);

        bool hasDeclaration = doc.FirstChild is XmlDeclaration;
        using var outMs = new MemoryStream(utf8Bytes.Length);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            OmitXmlDeclaration = !hasDeclaration,
            NewLineHandling = NewLineHandling.None
        };
        using (var writer = XmlWriter.Create(outMs, settings))
        {
            doc.Save(writer);
            writer.Flush();
        }
        report = new SanitizeReport(stats, collector.Records.AsReadOnly(), collector.Markers.AsReadOnly(), collector.Truncated);
        return outMs.ToArray();
    }

    public static string SanitizeXmlString(string xml, MirrorXmlSanitizerContext ctx, out SanitizeStats stats)
    {
        string result = SanitizeXmlStringWithReport(xml, ctx, out SanitizeReport report);
        stats = report.Stats;
        return result;
    }

    public static string SanitizeXmlStringWithReport(string xml, MirrorXmlSanitizerContext ctx, out SanitizeReport report)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (string.IsNullOrWhiteSpace(xml))
        {
            report = SanitizeReport.Empty;
            return xml;
        }

        string clean = xml.TrimStart('\uFEFF');
        var doc = new XmlDocument { PreserveWhitespace = false };
        doc.LoadXml(clean);
        if (doc.DocumentElement == null)
        {
            report = SanitizeReport.Empty;
            return xml;
        }

        var stats = default(SanitizeStats);
        var collector = new Collector();
        var rootScope = CreateInitialScope(doc.DocumentElement, ctx);
        var removedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        SanitizePlanetLayers(doc.DocumentElement, ctx, removedLayerIds, collector, ref stats);
        SanitizeNodeRecursive(doc.DocumentElement, doc.DocumentElement, rootScope, ctx, removedLayerIds, collector, ref stats);

        var sb = new StringBuilder(clean.Length);
        var settings = new XmlWriterSettings
        {
            Indent = false,
            OmitXmlDeclaration = !clean.TrimStart().StartsWith("<?xml", StringComparison.Ordinal),
            NewLineHandling = NewLineHandling.None
        };
        using var writer = XmlWriter.Create(sb, settings);
        doc.Save(writer);
        writer.Flush();
        report = new SanitizeReport(stats, collector.Records.AsReadOnly(), collector.Markers.AsReadOnly(), collector.Truncated);
        return sb.ToString();
    }

    private static ScopeState CreateInitialScope(XmlElement root, MirrorXmlSanitizerContext ctx)
    {
        SanitizeHolderKind kind = ctx.DefaultHolderKind;
        int mapId = ctx.DefaultMapId;
        int holderId = ctx.DefaultHolderId;
        string defName = ctx.DefaultHolderDefName ?? string.Empty;
        string clsName = ctx.DefaultHolderClassName ?? (root.Attributes?["Class"]?.Value?.Trim() ?? string.Empty);

        if (root.Name is "thing" or "saveable")
        {
            string? parsedDef = root["def"]?.InnerText?.Trim();
            if (!string.IsNullOrEmpty(parsedDef))
                defName = parsedDef;
            if (holderId < 0 && TryExtractTrailingIntId(root["id"]?.InnerText, out int parsedThingId))
                holderId = parsedThingId;
            if (kind == SanitizeHolderKind.Unknown && (!string.IsNullOrEmpty(defName) || holderId >= 0))
                kind = LooksLikePawnElement(root, clsName) ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing;
        }
        else if (kind == SanitizeHolderKind.Unknown)
        {
            kind = SanitizeHolderKind.Global;
        }

        return new ScopeState(kind, mapId, holderId, defName, clsName, IsInsideContainer: false, FieldPath: string.Empty);
    }

    private static ScopeState AdvanceScope(
        ScopeState parentScope,
        XmlElement parentNode,
        XmlElement child,
        int siblingIndex)
    {
        int mapId = parentScope.MapId;
        SanitizeHolderKind kind = parentScope.HolderKind;
        int holderId = parentScope.HolderId;
        string defName = parentScope.HolderDefName;
        string clsName = parentScope.HolderClassName;
        bool inContainer = parentScope.IsInsideContainer || ContainerHoldingTags.Contains(parentNode.Name) || ContainerHoldingTags.Contains(child.Name);

        if (parentNode.Name == "maps" && child.Name == "li")
        {
            if (int.TryParse(child["uniqueID"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMapId))
                mapId = parsedMapId;
            return new ScopeState(SanitizeHolderKind.Map, mapId, mapId, string.Empty, string.Empty, false, string.Empty);
        }

        if ((parentNode.Name == "things" && (child.Name == "li" || child.Name == "thing")) ||
            (parentNode.Name == "innerList" && child.Name == "li" && (child["def"] != null || child["id"] != null)))
        {
            string cDef = child["def"]?.InnerText?.Trim() ?? string.Empty;
            string cCls = child.Attributes?["Class"]?.Value?.Trim() ?? string.Empty;
            int tId = TryExtractTrailingIntId(child["id"]?.InnerText, out int parsedId) ? parsedId : -1;
            bool childInContainer = parentScope.IsInsideContainer || parentNode.Name == "innerList";
            if (!childInContainer)
            {
                bool isPawn = LooksLikePawnElement(child, cCls);
                return new ScopeState(
                    isPawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing,
                    mapId,
                    tId,
                    cDef,
                    cCls,
                    IsInsideContainer: false,
                    FieldPath: string.Empty);
            }
        }

        if (parentNode.Name == "allZones" && child.Name == "li")
        {
            int zId = int.TryParse(child["ID"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedZ) ? parsedZ : -1;
            string zCls = child.Attributes?["Class"]?.Value?.Trim() ?? string.Empty;
            return new ScopeState(SanitizeHolderKind.Zone, mapId, zId, string.Empty, zCls, false, string.Empty);
        }

        if ((parentNode.Name == "allGroups" || parentNode.Name == "storageGroups") && child.Name == "li")
        {
            int gId = int.TryParse(child["loadID"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedG) ? parsedG : -1;
            return new ScopeState(SanitizeHolderKind.StorageGroup, mapId, gId, string.Empty, "StorageGroup", false, string.Empty);
        }

        if (parentNode.Name == "worldObjects" && child.Name == "li")
        {
            int woId = int.TryParse(child["ID"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWo) ? parsedWo : -1;
            string woDef = child["def"]?.InnerText?.Trim() ?? string.Empty;
            string woCls = child.Attributes?["Class"]?.Value?.Trim() ?? string.Empty;
            return new ScopeState(SanitizeHolderKind.WorldObject, -1, woId, woDef, woCls, false, string.Empty);
        }

        if (parentNode.Name == "policies" && child.Name == "li")
        {
            int polId = int.TryParse(child["id"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPol) ? parsedPol : -1;
            string polLabel = child["label"]?.InnerText?.Trim() ?? string.Empty;
            return new ScopeState(SanitizeHolderKind.Policy, -1, polId, polLabel, parentNode.ParentNode?.Name ?? "Policy", false, string.Empty);
        }

        string segment = child.Name == "li" ? $"li[{siblingIndex}]" : child.Name;
        string nextPath = string.IsNullOrEmpty(parentScope.FieldPath)
            ? segment
            : $"{parentScope.FieldPath}/{segment}";

        return new ScopeState(kind, mapId, holderId, defName, clsName, inContainer, nextPath);
    }

    private static bool LooksLikePawnElement(XmlElement el, string className)
    {
        if (LooksLikePawnClassName(className))
            return true;
        return el["health"] != null || el["kindDef"] != null || el["pather"] != null || el["jobs"] != null;
    }

    internal static bool LooksLikePawnClassName(string? className)
    {
        if (string.IsNullOrEmpty(className))
            return false;
        int sep = Math.Max(className.LastIndexOf('.'), className.LastIndexOf('+'));
        string simple = sep >= 0 ? className[(sep + 1)..] : className;
        return simple.Equals("Pawn", StringComparison.Ordinal) ||
               (simple.EndsWith("Pawn", StringComparison.Ordinal) &&
                !simple.StartsWith("Comp", StringComparison.Ordinal) &&
                !simple.StartsWith("Hediff", StringComparison.Ordinal) &&
                !simple.StartsWith("Building", StringComparison.Ordinal));
    }

    public static bool TryExtractTrailingIntId(string? rawLoadId, out int numericId)
    {
        numericId = -1;
        if (string.IsNullOrWhiteSpace(rawLoadId)) return false;
        string trimmed = rawLoadId.Trim();
        int end = trimmed.Length - 1;
        while (end >= 0 && char.IsAsciiDigit(trimmed[end]))
            end--;
        int start = end + 1;
        if (start >= trimmed.Length) return false;
        return int.TryParse(trimmed.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out numericId);
    }

    public static bool TryParseIntVec3(string? text, out short x, out short z)
    {
        x = 0;
        z = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        if (s.Length >= 2 && s[0] == '(' && s[^1] == ')')
            s = s[1..^1];

        int c1 = s.IndexOf(',');
        if (c1 <= 0) return false;
        ReadOnlySpan<char> xSpan = s[..c1].Trim();
        ReadOnlySpan<char> rest = s[(c1 + 1)..];
        int c2 = rest.IndexOf(',');
        ReadOnlySpan<char> zSpan = (c2 >= 0 ? rest[(c2 + 1)..] : rest).Trim();

        if (!int.TryParse(xSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int xi) ||
            !int.TryParse(zSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int zi))
        {
            return false;
        }
        if (xi < short.MinValue || xi > short.MaxValue || zi < short.MinValue || zi > short.MaxValue)
            return false;
        x = (short)xi;
        z = (short)zi;
        return true;
    }

    private static MirrorDataDomain InferDomain(string containerOrTag, ScopeState scope)
    {
        if (containerOrTag == "bills" || scope.FieldPath.StartsWith("bills", StringComparison.Ordinal) ||
            scope.FieldPath.Contains("/bills", StringComparison.Ordinal))
            return MirrorDataDomain.Bills;

        if (containerOrTag is "allowedDefs" or "forbiddenDefs" or "disallowedSpecialFilters" or "filter" ||
            scope.FieldPath.Contains("filter", StringComparison.OrdinalIgnoreCase) ||
            scope.FieldPath.Contains("settings", StringComparison.OrdinalIgnoreCase))
            return MirrorDataDomain.StorageFilter;

        if (scope.IsInsideContainer || ContainerHoldingTags.Contains(containerOrTag))
            return MirrorDataDomain.EquipmentAndInventory;

        if (containerOrTag is "hediffs" or "part" || scope.FieldPath.Contains("health", StringComparison.Ordinal))
            return MirrorDataDomain.Health;

        if (containerOrTag is "curJob" or "curDriver" or "abilities" or "thinkTrees" ||
            scope.FieldPath.Contains("jobs", StringComparison.Ordinal) ||
            scope.FieldPath.Contains("abilities", StringComparison.Ordinal))
            return MirrorDataDomain.JobsAndSkills;

        if (containerOrTag == "components" || scope.HolderKind == SanitizeHolderKind.Global)
            return MirrorDataDomain.GlobalComponent;

        if (containerOrTag is "comps" or "otherComps")
            return MirrorDataDomain.CustomComps;

        return MirrorDataDomain.EntityCore;
    }

    private static DefDegradationReason ResolveReason(
        MirrorXmlSanitizerContext ctx,
        string categoryOrContainer,
        string identifier,
        DefDegradationReason fallback)
    {
        if (ctx.ResolveDegradationReason != null)
        {
            var r = ctx.ResolveDegradationReason(categoryOrContainer, identifier);
            if (r != DefDegradationReason.None)
                return r;
        }
        return ctx.IsCatalogPending ? DefDegradationReason.CatalogPending : fallback;
    }

    private static void SanitizePlanetLayers(
        XmlElement root,
        MirrorXmlSanitizerContext ctx,
        HashSet<string> removedLayerIds,
        Collector collector,
        ref SanitizeStats stats)
    {
        if (ctx.PlanetLayerDefExists == null) return;

        var planetLayersNodes = root.GetElementsByTagName("planetLayers");
        for (int n = 0; n < planetLayersNodes.Count; n++)
        {
            if (planetLayersNodes[n] is not XmlElement dictNode) continue;
            var keysNode = dictNode["keys"];
            var valuesNode = dictNode["values"];
            if (keysNode == null || valuesNode == null) continue;

            var keyItems = CollectChildElements(keysNode, "li");
            var valItems = CollectChildElements(valuesNode, "li");
            int count = Math.Min(keyItems.Count, valItems.Count);
            for (int i = count - 1; i >= 0; i--)
            {
                var valEl = valItems[i];
                string? defName = valEl["def"]?.InnerText?.Trim();
                bool isRootSurface = string.Equals(valEl["isRootSurface"]?.InnerText?.Trim(), "True", StringComparison.OrdinalIgnoreCase);
                if (!isRootSurface && !string.IsNullOrEmpty(defName) && !ctx.PlanetLayerDefExists(defName))
                {
                    string keyText = keyItems[i].InnerText.Trim();
                    string? layerId = valEl["layerId"]?.InnerText?.Trim();
                    if (!string.IsNullOrEmpty(keyText)) removedLayerIds.Add(keyText);
                    if (!string.IsNullOrEmpty(layerId)) removedLayerIds.Add(layerId);

                    collector.AddRecord(new SanitizeDiagnosticRecord(
                        SanitizeHolderKind.Global,
                        -1,
                        -1,
                        string.Empty,
                        valEl.Attributes?["Class"]?.Value ?? string.Empty,
                        $"world/grid/planetLayers/li[{i}]",
                        MirrorDataDomain.GlobalComponent,
                        $"PlanetLayerDef:{defName}",
                        ResolveReason(ctx, "planetLayers", defName, DefDegradationReason.MissingPackage),
                        SanitizeActionKind.PlanetLayerPruned,
                        MirrorDisplayMode.FullNative));

                    keysNode.RemoveChild(keyItems[i]);
                    valuesNode.RemoveChild(valItems[i]);
                    stats.PlanetLayersPruned++;
                }
            }
        }

        if (removedLayerIds.Count == 0) return;

        var removedLayerRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in removedLayerIds)
        {
            removedLayerRefs.Add("PlanetLayer_" + id);
        }

        var connectionsNodes = root.GetElementsByTagName("connections");
        for (int n = 0; n < connectionsNodes.Count; n++)
        {
            if (connectionsNodes[n] is not XmlElement connDict) continue;
            var keysNode = connDict["keys"];
            var valuesNode = connDict["values"];
            if (keysNode == null || valuesNode == null) continue;

            var keyItems = CollectChildElements(keysNode, "li");
            var valItems = CollectChildElements(valuesNode, "li");
            int count = Math.Min(keyItems.Count, valItems.Count);
            for (int i = count - 1; i >= 0; i--)
            {
                string keyRef = keyItems[i].InnerText.Trim();
                if (removedLayerRefs.Contains(keyRef))
                {
                    keysNode.RemoveChild(keyItems[i]);
                    valuesNode.RemoveChild(valItems[i]);
                    stats.DictEntriesPruned++;
                }
            }
        }

        var worldObjectsLists = root.GetElementsByTagName("worldObjects");
        for (int n = 0; n < worldObjectsLists.Count; n++)
        {
            if (worldObjectsLists[n] is not XmlElement listNode) continue;
            var items = CollectChildElements(listNode, "li");
            for (int i = items.Count - 1; i >= 0; i--)
            {
                string? tileText = items[i]["tile"]?.InnerText?.Trim();
                if (string.IsNullOrEmpty(tileText)) continue;
                int comma = tileText.IndexOf(',');
                if (comma >= 0)
                {
                    string layerStr = tileText[(comma + 1)..].Trim();
                    if (removedLayerIds.Contains(layerStr))
                    {
                        int woId = int.TryParse(items[i]["ID"]?.InnerText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pWo) ? pWo : -1;
                        string woDef = items[i]["def"]?.InnerText?.Trim() ?? string.Empty;
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            SanitizeHolderKind.WorldObject,
                            -1,
                            woId,
                            woDef,
                            items[i].Attributes?["Class"]?.Value ?? string.Empty,
                            $"worldObjects/li[{i}]",
                            MirrorDataDomain.EntityCore,
                            $"PlanetLayer:{layerStr}",
                            DefDegradationReason.MissingPackage,
                            SanitizeActionKind.ElementRemoved,
                            MirrorDisplayMode.FullNative));
                        listNode.RemoveChild(items[i]);
                        stats.MissingElementsRemoved++;
                    }
                }
            }
        }
    }

    private static void SanitizeNodeRecursive(
        XmlElement docRoot,
        XmlElement node,
        ScopeState scope,
        MirrorXmlSanitizerContext ctx,
        HashSet<string> removedLayerIds,
        Collector collector,
        ref SanitizeStats stats)
    {
        // 1. Prune paired <keys>/<values> dictionary entries with omitted or colliding fallback keys
        TryPruneDictionary(node, scope, ctx, collector, ref stats);

        // 2. Snapshot child elements and recurse / inspect
        var children = CollectAllChildElements(node);
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.ParentNode != node) continue;

            var childScope = AdvanceScope(scope, node, child, i);

            // 2.0 Explicit tag nulling (e.g. disabled DLC trackers such as <mechanitor>)
            if (ctx.ShouldNullElementByTag != null && ctx.ShouldNullElementByTag(child.Name))
            {
                collector.AddRecord(new SanitizeDiagnosticRecord(
                    scope.HolderKind,
                    scope.MapId,
                    scope.HolderId,
                    scope.HolderDefName,
                    scope.HolderClassName,
                    childScope.FieldPath,
                    InferDomain(child.Name, childScope),
                    $"Tag:{child.Name}",
                    ResolveReason(ctx, child.Name, child.Name, DefDegradationReason.MissingPackage),
                    SanitizeActionKind.ElementNulled,
                    MirrorDisplayMode.FullNative));
                SetElementIsNull(child);
                stats.MissingStandaloneNulled++;
                continue;
            }

            // 2a. Remap Base64 ushort grids
            if (ctx.RemapShortHash != null && GridTags.TryGetValue(child.Name, out var gridSpec))
            {
                if (TryRemapGridNode(child, gridSpec.Kind, gridSpec.Compressed, ctx.RemapShortHash))
                    stats.GridsRemapped++;
                continue;
            }

            // 2b. Remove invalid <part> nodes referencing unknown BodyDef (and drop part-requiring Hediff subclasses whose part is missing)
            if (child.Name == "part" && ctx.BodyDefExists != null)
            {
                string? bodyName = child["body"]?.InnerText?.Trim();
                if (!string.IsNullOrEmpty(bodyName) && !ctx.BodyDefExists(bodyName))
                {
                    collector.AddRecord(new SanitizeDiagnosticRecord(
                        scope.HolderKind,
                        scope.MapId,
                        scope.HolderId,
                        scope.HolderDefName,
                        scope.HolderClassName,
                        childScope.FieldPath,
                        MirrorDataDomain.Health,
                        $"BodyDef:{bodyName}",
                        ResolveReason(ctx, "BodyDef", bodyName, DefDegradationReason.MissingPackage),
                        SanitizeActionKind.BodyPartPruned,
                        MirrorDisplayMode.FullNative));
                    if (node.Name == "li" && IsPartRequiredHediffClass(node.Attributes?["Class"]?.Value))
                    {
                        node.ParentNode?.RemoveChild(node);
                        stats.BodyPartsPruned++;
                        return;
                    }
                    node.RemoveChild(child);
                    stats.BodyPartsPruned++;
                    continue;
                }
            }

            // 2c. Rewrite/remove missing zoomInToLayer / zoomOutToLayer references to pruned layers
            if (removedLayerIds.Count > 0 && (child.Name == "zoomInToLayer" || child.Name == "zoomOutToLayer"))
            {
                string refId = child.InnerText.Trim();
                if (refId.StartsWith("PlanetLayer_", StringComparison.Ordinal) &&
                    removedLayerIds.Contains(refId["PlanetLayer_".Length..]))
                {
                    child.InnerText = "null";
                }
            }

            // 2c2. Leaf tag fallback rewriting (e.g. missing childhood/adulthood BackstoryDef, culture, selectedConcept)
            if (ctx.ResolveTagTextFallback != null && child.Name != "li" &&
                child.FirstChild is XmlText && child.ChildNodes.Count == 1)
            {
                string rawVal = child.InnerText.Trim();
                if (!string.IsNullOrEmpty(rawVal) && !string.Equals(rawVal, "null", StringComparison.Ordinal))
                {
                    string? rewritten = ctx.ResolveTagTextFallback(child.Name, rawVal);
                    if (string.Equals(rewritten, "__NULL__", StringComparison.Ordinal))
                    {
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            scope.HolderKind,
                            scope.MapId,
                            scope.HolderId,
                            scope.HolderDefName,
                            scope.HolderClassName,
                            childScope.FieldPath,
                            InferDomain(child.Name, childScope),
                            $"{child.Name}:{rawVal}",
                            ResolveReason(ctx, child.Name, rawVal, DefDegradationReason.MissingPackage),
                            SanitizeActionKind.ElementNulled,
                            MirrorDisplayMode.FullNative));
                        SetElementIsNull(child);
                        stats.MissingStandaloneNulled++;
                        continue;
                    }
                    if (!string.IsNullOrEmpty(rewritten) && !string.Equals(rewritten, rawVal, StringComparison.Ordinal))
                    {
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            scope.HolderKind,
                            scope.MapId,
                            scope.HolderId,
                            scope.HolderDefName,
                            scope.HolderClassName,
                            childScope.FieldPath,
                            InferDomain(child.Name, childScope),
                            $"{child.Name}:{rawVal}",
                            ResolveReason(ctx, child.Name, rawVal, DefDegradationReason.MissingPackage),
                            SanitizeActionKind.ClassRewritten,
                            MirrorDisplayMode.FullNative));
                        child.InnerText = rewritten;
                        stats.MissingClassesRewritten++;
                    }
                }
            }

            // 2c3. Null curJob (and sibling curDriver) if its JobDef or ThinkTreeDef does not exist on Client
            if (child.Name == "curJob" && ctx.DefExistsForContainer != null && child.Attributes?["IsNull"]?.Value != "True")
            {
                string? jDef = child["def"]?.InnerText?.Trim();
                string? ttDef = child["jobGiverThinkTree"]?.InnerText?.Trim();
                bool badJobDef = !string.IsNullOrEmpty(jDef) && !ctx.DefExistsForContainer("curJob", jDef);
                bool badThinkTree = !string.IsNullOrEmpty(ttDef) && !ctx.DefExistsForContainer("thinkTrees", ttDef);
                if (badJobDef || badThinkTree)
                {
                    string missingId = badJobDef ? $"JobDef:{jDef}" : $"ThinkTreeDef:{ttDef}";
                    collector.AddRecord(new SanitizeDiagnosticRecord(
                        scope.HolderKind,
                        scope.MapId,
                        scope.HolderId,
                        scope.HolderDefName,
                        scope.HolderClassName,
                        childScope.FieldPath,
                        MirrorDataDomain.JobsAndSkills,
                        missingId,
                        ResolveReason(ctx, badJobDef ? "curJob" : "thinkTrees", (badJobDef ? jDef : ttDef) ?? string.Empty, DefDegradationReason.MissingPackage),
                        SanitizeActionKind.ElementNulled,
                        MirrorDisplayMode.FullNative));
                    SetElementIsNull(child);
                    stats.MissingStandaloneNulled++;
                    var drv = node["curDriver"];
                    if (drv != null && drv.Attributes?["IsNull"]?.Value != "True")
                    {
                        SetElementIsNull(drv);
                        stats.MissingStandaloneNulled++;
                    }
                    continue;
                }
            }

            // 2d. Handle Class="..." attributes referencing missing C# types or DLC classes for surrogate Things
            var classAttr = child.Attributes?["Class"];
            if (classAttr != null && !string.IsNullOrWhiteSpace(classAttr.Value))
            {
                string className = classAttr.Value.Trim();
                string? childDefName = child["def"]?.InnerText?.Trim();
                bool typeMissing = ctx.TypeExists != null && !ctx.TypeExists(className);

                if (!typeMissing && ctx.GetSurrogateThingClass != null &&
                    node.Name is "things" or "innerList" && !string.IsNullOrEmpty(childDefName))
                {
                    string? surrogateClass = ctx.GetSurrogateThingClass(childDefName);
                    if (!string.IsNullOrEmpty(surrogateClass) &&
                        !string.Equals(surrogateClass, className, StringComparison.Ordinal))
                    {
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            childScope.HolderKind,
                            childScope.MapId,
                            childScope.HolderId,
                            childDefName,
                            className,
                            string.IsNullOrEmpty(childScope.FieldPath) ? $"{node.Name}/{child.Name}[{i}]" : childScope.FieldPath,
                            scope.IsInsideContainer ? MirrorDataDomain.EquipmentAndInventory : MirrorDataDomain.EntityCore,
                            $"ThingDef:{childDefName}",
                            ResolveReason(ctx, "ThingDef", childDefName, DefDegradationReason.MissingPackage),
                            SanitizeActionKind.ClassRewritten,
                            MirrorDisplayMode.ReadOnlyEntity));
                        classAttr.Value = surrogateClass;
                        stats.MissingClassesRewritten++;
                    }
                }
                else if (typeMissing)
                {
                    string? replacement = ctx.ResolveMissingClass?.Invoke(className, node.Name, childDefName);
                    var classReason = ResolveReason(ctx, "Type", className, DefDegradationReason.MissingType);
                    if (!string.IsNullOrEmpty(replacement))
                    {
                        bool isEntityRoot = node.Name is "things" or "innerList" or "worldObjects";
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            isEntityRoot ? childScope.HolderKind : scope.HolderKind,
                            childScope.MapId,
                            isEntityRoot ? childScope.HolderId : scope.HolderId,
                            isEntityRoot ? (childDefName ?? string.Empty) : scope.HolderDefName,
                            className,
                            string.IsNullOrEmpty(childScope.FieldPath) ? $"{node.Name}/{child.Name}[{i}]" : childScope.FieldPath,
                            isEntityRoot && !scope.IsInsideContainer ? MirrorDataDomain.EntityCore : InferDomain(node.Name, childScope),
                            $"Type:{className}",
                            classReason,
                            SanitizeActionKind.ClassRewritten,
                            isEntityRoot ? MirrorDisplayMode.ReadOnlyEntity : MirrorDisplayMode.FullNative));
                        classAttr.Value = replacement;
                        stats.MissingClassesRewritten++;
                    }
                    else if (child.Name == "li" || (node.Name == "things" && child.Name == "thing"))
                    {
                        bool isSurfaceThing = !scope.IsInsideContainer && node.Name == "things";
                        var markerMode = ctx.IsCatalogPending
                            ? MirrorDisplayMode.PendingCatalog
                            : (isSurfaceThing ? MirrorDisplayMode.VisualPlaceholder : MirrorDisplayMode.FullNative);

                        if (isSurfaceThing)
                        {
                            TryExtractRemovedMarkerSeed(child, scope.MapId, childDefName, className, classReason, ctx, collector);
                        }

                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            isSurfaceThing ? childScope.HolderKind : scope.HolderKind,
                            scope.MapId,
                            isSurfaceThing ? childScope.HolderId : scope.HolderId,
                            isSurfaceThing ? (childDefName ?? string.Empty) : scope.HolderDefName,
                            isSurfaceThing ? className : scope.HolderClassName,
                            string.IsNullOrEmpty(childScope.FieldPath) ? $"{node.Name}/{child.Name}[{i}]" : childScope.FieldPath,
                            isSurfaceThing ? MirrorDataDomain.EntityCore : InferDomain(node.Name, childScope),
                            $"Type:{className}",
                            ctx.IsCatalogPending ? DefDegradationReason.CatalogPending : classReason,
                            SanitizeActionKind.ElementRemoved,
                            markerMode));

                        node.RemoveChild(child);
                        stats.MissingElementsRemoved++;
                        continue;
                    }
                    else
                    {
                        collector.AddRecord(new SanitizeDiagnosticRecord(
                            scope.HolderKind,
                            scope.MapId,
                            scope.HolderId,
                            scope.HolderDefName,
                            scope.HolderClassName,
                            childScope.FieldPath,
                            InferDomain(child.Name, childScope),
                            $"Type:{className}",
                            classReason,
                            SanitizeActionKind.ElementNulled,
                            MirrorDisplayMode.FullNative));
                        SetElementIsNull(child);
                        stats.MissingStandaloneNulled++;
                        if (child.Name == "curDriver")
                        {
                            var jobEl = node["curJob"];
                            if (jobEl != null && jobEl.Attributes?["IsNull"]?.Value != "True")
                            {
                                SetElementIsNull(jobEl);
                                stats.MissingStandaloneNulled++;
                            }
                        }
                        continue;
                    }
                }
            }

            // 2e. Prune unsafe Def-bearing list items in known RimWorld containers
            if ((child.Name == "li" || (node.Name == "things" && child.Name == "thing")) &&
                (ctx.IsOmittedDefName != null || ctx.DefExistsForContainer != null || ctx.PlanetLayerDefExists != null))
            {
                if (ShouldPruneUnsafeListItem(node.Name, child, ctx, out string missingDefId, out string reasonContainer))
                {
                    bool isSurfaceThing = !scope.IsInsideContainer && node.Name == "things";
                    var itemReason = ResolveReason(ctx, reasonContainer, missingDefId, DefDegradationReason.MissingPackage);
                    var resMode = ctx.IsCatalogPending
                        ? MirrorDisplayMode.PendingCatalog
                        : (isSurfaceThing ? MirrorDisplayMode.VisualPlaceholder : MirrorDisplayMode.ReadOnlyEntity);

                    if (isSurfaceThing)
                    {
                        TryExtractRemovedMarkerSeed(
                            child,
                            scope.MapId,
                            child["def"]?.InnerText?.Trim() ?? missingDefId,
                            child.Attributes?["Class"]?.Value?.Trim() ?? string.Empty,
                            itemReason,
                            ctx,
                            collector);
                    }

                    collector.AddRecord(new SanitizeDiagnosticRecord(
                        isSurfaceThing ? childScope.HolderKind : scope.HolderKind,
                        scope.MapId,
                        isSurfaceThing ? childScope.HolderId : scope.HolderId,
                        isSurfaceThing ? (child["def"]?.InnerText?.Trim() ?? missingDefId) : scope.HolderDefName,
                        isSurfaceThing ? (child.Attributes?["Class"]?.Value?.Trim() ?? string.Empty) : scope.HolderClassName,
                        string.IsNullOrEmpty(childScope.FieldPath) ? $"{node.Name}/{child.Name}[{i}]" : childScope.FieldPath,
                        isSurfaceThing ? MirrorDataDomain.EntityCore : InferDomain(node.Name, childScope),
                        $"{reasonContainer}:{missingDefId}",
                        itemReason,
                        SanitizeActionKind.ListItemPruned,
                        resMode));

                    node.RemoveChild(child);
                    stats.UnsafeListItemsPruned++;
                    continue;
                }
            }

            SanitizeNodeRecursive(docRoot, child, childScope, ctx, removedLayerIds, collector, ref stats);
        }
    }

    private static void TryExtractRemovedMarkerSeed(
        XmlElement thingEl,
        int mapId,
        string? defName,
        string className,
        DefDegradationReason reason,
        MirrorXmlSanitizerContext ctx,
        Collector collector)
    {
        string rawId = thingEl["id"]?.InnerText?.Trim() ?? string.Empty;
        int thingId = TryExtractTrailingIntId(rawId, out int parsedId) ? parsedId : -1;
        bool hasPos = TryParseIntVec3(thingEl["pos"]?.InnerText, out short posX, out short posZ);
        byte rot = 0;
        string? rotText = thingEl["rot"]?.InnerText?.Trim();
        if (!string.IsNullOrEmpty(rotText))
        {
            if (byte.TryParse(rotText, NumberStyles.None, CultureInfo.InvariantCulture, out byte parsedRot) && parsedRot <= 3)
            {
                rot = parsedRot;
            }
            else
            {
                rot = rotText switch
                {
                    "North" => 0,
                    "East" => 1,
                    "South" => 2,
                    "West" => 3,
                    _ => (byte)0
                };
            }
        }

        string cleanDef = string.IsNullOrWhiteSpace(defName)
            ? (string.IsNullOrWhiteSpace(className) ? "UnknownEntity" : className)
            : defName.Trim();

        byte sizeX = 1;
        byte sizeZ = 1;
        byte category = 0;
        string label = cleanDef;
        string pkgName = string.Empty;
        var effectiveReason = ctx.IsCatalogPending
            ? DefDegradationReason.CatalogPending
            : (reason == DefDegradationReason.None ? DefDegradationReason.UnsafeInstantiation : reason);

        if (ctx.ResolveKnownEntityMeta != null && !string.IsNullOrEmpty(cleanDef))
        {
            var meta = ctx.ResolveKnownEntityMeta(cleanDef);
            if (meta.HasValue)
            {
                sizeX = Math.Clamp(meta.Value.SizeX, (byte)1, (byte)32);
                sizeZ = Math.Clamp(meta.Value.SizeZ, (byte)1, (byte)32);
                category = meta.Value.Category;
                if (!string.IsNullOrWhiteSpace(meta.Value.Label))
                    label = meta.Value.Label;
                if (!string.IsNullOrWhiteSpace(meta.Value.SourcePackageName))
                    pkgName = meta.Value.SourcePackageName;
                if (!ctx.IsCatalogPending && meta.Value.Reason != DefDegradationReason.None)
                    effectiveReason = meta.Value.Reason;
            }
        }

        collector.AddMarker(new RemovedEntityMarkerSeed(
            mapId,
            thingId,
            rawId,
            cleanDef,
            className,
            hasPos,
            posX,
            posZ,
            rot,
            sizeX,
            sizeZ,
            category,
            label,
            pkgName,
            effectiveReason));
    }

    private static bool IsPartRequiredHediffClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        return className.Contains("Hediff_Injury", StringComparison.Ordinal) ||
               className.Contains("Hediff_MissingPart", StringComparison.Ordinal) ||
               className.Contains("Hediff_Implant", StringComparison.Ordinal) ||
               className.Contains("Hediff_Level", StringComparison.Ordinal) ||
               className.Contains("Hediff_AddedPart", StringComparison.Ordinal);
    }

    private static void SetElementIsNull(XmlElement el)
    {
        el.Attributes?.RemoveAll();
        el.RemoveAll();
        var isNullAttr = el.OwnerDocument!.CreateAttribute("IsNull");
        isNullAttr.Value = "True";
        el.Attributes!.Append(isNullAttr);
    }

    private static bool IsMissingForContainer(string containerName, string? defName, MirrorXmlSanitizerContext ctx)
    {
        if (string.IsNullOrEmpty(defName) || string.Equals(defName, "null", StringComparison.Ordinal))
            return false;
        if (ctx.IsOmittedDefName != null && ctx.IsOmittedDefName(defName))
            return true;
        if (ctx.DefExistsForContainer != null && !ctx.DefExistsForContainer(containerName, defName))
            return true;
        return false;
    }

    private static bool ShouldPruneUnsafeListItem(
        string containerName,
        XmlElement li,
        MirrorXmlSanitizerContext ctx,
        out string missingDefName,
        out string reasonContainer)
    {
        missingDefName = string.Empty;
        reasonContainer = containerName;

        if (containerName == "bills")
        {
            string? recipe = li["recipe"]?.InnerText?.Trim();
            if (IsMissingForContainer("bills", recipe, ctx))
            {
                missingDefName = recipe ?? string.Empty;
                reasonContainer = "RecipeDef";
                return true;
            }
            return false;
        }

        if (containerName == "drugs")
        {
            string? drug = li["drug"]?.InnerText?.Trim();
            if (IsMissingForContainer("drugs", drug, ctx))
            {
                missingDefName = drug ?? string.Empty;
                reasonContainer = "ThingDef";
                return true;
            }
            return false;
        }

        if (containerName == "thingStyleCategories")
        {
            string? cat = li["category"]?.InnerText?.Trim();
            if (IsMissingForContainer("thingStyleCategories", cat, ctx))
            {
                missingDefName = cat ?? string.Empty;
                reasonContainer = "StyleCategoryDef";
                return true;
            }
            return false;
        }

        if (containerName == "parts")
        {
            string? settingsDef = li["settingsDef"]?.InnerText?.Trim();
            if (IsMissingForContainer("parts_settingsDef", settingsDef, ctx))
            {
                missingDefName = settingsDef ?? string.Empty;
                reasonContainer = "PlanetLayerSettingsDef";
                return true;
            }
            string? layerDef = li["layer"]?.InnerText?.Trim();
            if (!string.IsNullOrEmpty(layerDef) && ctx.PlanetLayerDefExists != null && !ctx.PlanetLayerDefExists(layerDef))
            {
                missingDefName = layerDef;
                reasonContainer = "PlanetLayerDef";
                return true;
            }
            return false;
        }

        if (DefNamedChildListContainers.Contains(containerName))
        {
            string? defText = li["def"]?.InnerText?.Trim();
            if (IsMissingForContainer(containerName, defText, ctx))
            {
                missingDefName = defText ?? string.Empty;
                return true;
            }
            return false;
        }

        if (DirectDefTextListContainers.Contains(containerName))
        {
            string text = li.HasChildNodes && li.FirstChild is XmlText ? li.InnerText.Trim() : string.Empty;
            if (IsMissingForContainer(containerName, text, ctx))
            {
                missingDefName = text;
                return true;
            }
            string? defChild = li["def"]?.InnerText?.Trim();
            if (IsMissingForContainer(containerName, defChild, ctx))
            {
                missingDefName = defChild ?? string.Empty;
                return true;
            }
        }
        return false;
    }

    private static void TryPruneDictionary(
        XmlElement dictNode,
        ScopeState scope,
        MirrorXmlSanitizerContext ctx,
        Collector collector,
        ref SanitizeStats stats)
    {
        if (ctx.IsOmittedDefName == null && ctx.TryGetFallbackDefName == null && ctx.DictionaryKeyExists == null) return;
        var keysNode = dictNode["keys"];
        var valuesNode = dictNode["values"];
        if (keysNode == null || valuesNode == null) return;

        var keyItems = CollectChildElements(keysNode, "li");
        var valItems = CollectChildElements(valuesNode, "li");
        if (keyItems.Count == 0 || keyItems.Count != valItems.Count) return;

        var seenEffectiveKeys = new HashSet<string>(StringComparer.Ordinal);
        var toRemove = new List<(int Index, string Key)>();
        for (int i = 0; i < keyItems.Count; i++)
        {
            var keyEl = keyItems[i];
            if (keyEl.FirstChild is XmlElement) continue; // complex Saveable key
            string rawKey = keyEl.InnerText.Trim();
            if (string.IsNullOrEmpty(rawKey) || string.Equals(rawKey, "null", StringComparison.Ordinal))
                continue;

            if (ctx.DictionaryKeyExists != null && !ctx.DictionaryKeyExists(dictNode.Name, rawKey))
            {
                toRemove.Add((i, rawKey));
                continue;
            }

            if (ctx.IsOmittedDefName != null && ctx.IsOmittedDefName(rawKey))
            {
                toRemove.Add((i, rawKey));
                continue;
            }

            string effectiveKey = ctx.TryGetFallbackDefName?.Invoke(rawKey) ?? rawKey;
            if (ctx.IsOmittedDefName != null && ctx.IsOmittedDefName(effectiveKey))
            {
                toRemove.Add((i, rawKey));
                continue;
            }

            if (!seenEffectiveKeys.Add(effectiveKey))
            {
                toRemove.Add((i, rawKey));
            }
        }

        for (int r = toRemove.Count - 1; r >= 0; r--)
        {
            var (idx, rawKey) = toRemove[r];
            collector.AddRecord(new SanitizeDiagnosticRecord(
                scope.HolderKind,
                scope.MapId,
                scope.HolderId,
                scope.HolderDefName,
                scope.HolderClassName,
                string.IsNullOrEmpty(scope.FieldPath) ? $"{dictNode.Name}/keys/li[{idx}]" : $"{scope.FieldPath}/keys/li[{idx}]",
                InferDomain(dictNode.Name, scope),
                $"{dictNode.Name}:{rawKey}",
                ResolveReason(ctx, dictNode.Name, rawKey, DefDegradationReason.MissingPackage),
                SanitizeActionKind.DictEntryPruned,
                MirrorDisplayMode.FullNative));
            keysNode.RemoveChild(keyItems[idx]);
            valuesNode.RemoveChild(valItems[idx]);
            stats.DictEntriesPruned++;
        }
    }

    private static bool TryRemapGridNode(
        XmlElement node,
        SurrogateDefKind kind,
        bool compressed,
        Func<SurrogateDefKind, ushort, ushort> remap)
    {
        string rawBase64 = node.InnerText;
        if (string.IsNullOrWhiteSpace(rawBase64)) return false;

        string cleaned = RemoveWhitespace(rawBase64);
        byte[] rawBytes;
        try
        {
            rawBytes = Convert.FromBase64String(cleaned);
        }
        catch
        {
            return false;
        }

        byte[] dataBytes;
        if (compressed)
        {
            try
            {
                using var input = new MemoryStream(rawBytes, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream(rawBytes.Length * 4);
                deflate.CopyTo(output);
                dataBytes = output.ToArray();
            }
            catch
            {
                return false;
            }
        }
        else
        {
            dataBytes = rawBytes;
        }

        if ((dataBytes.Length & 1) != 0) return false;

        bool changed = false;
        Span<byte> span = dataBytes.AsSpan();
        for (int i = 0; i < span.Length; i += 2)
        {
            ushort oldHash = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i, 2));
            if (oldHash == 0) continue;
            ushort newHash = remap(kind, oldHash);
            if (newHash != oldHash)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(i, 2), newHash);
                changed = true;
            }
        }

        if (!changed) return false;

        byte[] outBytes;
        if (compressed)
        {
            using var output = new MemoryStream(dataBytes.Length / 2 + 16);
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(dataBytes, 0, dataBytes.Length);
            }
            outBytes = output.ToArray();
        }
        else
        {
            outBytes = dataBytes;
        }

        node.InnerText = Convert.ToBase64String(outBytes);
        return true;
    }

    private static string RemoveWhitespace(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static List<XmlElement> CollectChildElements(XmlElement parent, string tagName)
    {
        var result = new List<XmlElement>();
        for (var n = parent.FirstChild; n != null; n = n.NextSibling)
        {
            if (n is XmlElement el && el.Name == tagName)
                result.Add(el);
        }
        return result;
    }

    private static List<XmlElement> CollectAllChildElements(XmlElement parent)
    {
        var result = new List<XmlElement>();
        for (var n = parent.FirstChild; n != null; n = n.NextSibling)
        {
            if (n is XmlElement el)
                result.Add(el);
        }
        return result;
    }
}
