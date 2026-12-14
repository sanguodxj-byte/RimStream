using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace RimStream.Mirror;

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
/// and dictionary null/duplicate keys cleanly.
/// </summary>
public static class MirrorXmlSanitizer
{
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

    public static byte[] SanitizeXmlBytes(byte[] utf8Bytes, MirrorXmlSanitizerContext ctx, out SanitizeStats stats)
    {
        ArgumentNullException.ThrowIfNull(utf8Bytes);
        ArgumentNullException.ThrowIfNull(ctx);
        stats = default;
        if (utf8Bytes.Length == 0) return utf8Bytes;

        var doc = new XmlDocument { PreserveWhitespace = false };
        using (var inMs = new MemoryStream(utf8Bytes, writable: false))
        using (var sr = new StreamReader(inMs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            doc.Load(sr);
        }
        if (doc.DocumentElement == null) return utf8Bytes;

        var removedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        SanitizePlanetLayers(doc.DocumentElement, ctx, removedLayerIds, ref stats);
        SanitizeNodeRecursive(doc.DocumentElement, ctx, removedLayerIds, ref stats);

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
        return outMs.ToArray();
    }

    public static string SanitizeXmlString(string xml, MirrorXmlSanitizerContext ctx, out SanitizeStats stats)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        stats = default;
        if (string.IsNullOrWhiteSpace(xml)) return xml;

        string clean = xml.TrimStart('\uFEFF');
        var doc = new XmlDocument { PreserveWhitespace = false };
        doc.LoadXml(clean);
        if (doc.DocumentElement == null) return xml;

        var removedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        SanitizePlanetLayers(doc.DocumentElement, ctx, removedLayerIds, ref stats);
        SanitizeNodeRecursive(doc.DocumentElement, ctx, removedLayerIds, ref stats);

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
        return sb.ToString();
    }

    private static void SanitizePlanetLayers(
        XmlElement root,
        MirrorXmlSanitizerContext ctx,
        HashSet<string> removedLayerIds,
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

        // Remove connections in surviving PlanetLayers pointing to removed layers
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

        // Prune worldObjects placed on removed non-root layers (tile = "tileId,layerId")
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
                        listNode.RemoveChild(items[i]);
                        stats.MissingElementsRemoved++;
                    }
                }
            }
        }
    }

    private static void SanitizeNodeRecursive(
        XmlElement node,
        MirrorXmlSanitizerContext ctx,
        HashSet<string> removedLayerIds,
        ref SanitizeStats stats)
    {
        // 1. Prune paired <keys>/<values> dictionary entries with omitted or colliding fallback keys
        TryPruneDictionary(node, ctx, ref stats);

        // 2. Snapshot child elements and recurse / inspect
        var children = CollectAllChildElements(node);
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.ParentNode != node) continue;

            // 2.0 Explicit tag nulling (e.g. disabled DLC trackers such as <mechanitor>)
            if (ctx.ShouldNullElementByTag != null && ctx.ShouldNullElementByTag(child.Name))
            {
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
                        SetElementIsNull(child);
                        stats.MissingStandaloneNulled++;
                        continue;
                    }
                    if (!string.IsNullOrEmpty(rewritten) && !string.Equals(rewritten, rawVal, StringComparison.Ordinal))
                    {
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
                bool badJob = (!string.IsNullOrEmpty(jDef) && !ctx.DefExistsForContainer("curJob", jDef)) ||
                              (!string.IsNullOrEmpty(ttDef) && !ctx.DefExistsForContainer("thinkTrees", ttDef));
                if (badJob)
                {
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
                        classAttr.Value = surrogateClass;
                        stats.MissingClassesRewritten++;
                    }
                }
                else if (typeMissing)
                {
                    string? replacement = ctx.ResolveMissingClass?.Invoke(className, node.Name, childDefName);
                    if (!string.IsNullOrEmpty(replacement))
                    {
                        classAttr.Value = replacement;
                        stats.MissingClassesRewritten++;
                    }
                    else if (child.Name == "li" || (node.Name == "things" && child.Name == "thing"))
                    {
                        node.RemoveChild(child);
                        stats.MissingElementsRemoved++;
                        continue;
                    }
                    else
                    {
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
                if (ShouldPruneUnsafeListItem(node.Name, child, ctx))
                {
                    node.RemoveChild(child);
                    stats.UnsafeListItemsPruned++;
                    continue;
                }
            }

            SanitizeNodeRecursive(child, ctx, removedLayerIds, ref stats);
        }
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

    private static bool ShouldPruneUnsafeListItem(string containerName, XmlElement li, MirrorXmlSanitizerContext ctx)
    {
        if (containerName == "bills")
            return IsMissingForContainer("bills", li["recipe"]?.InnerText?.Trim(), ctx);

        if (containerName == "drugs")
            return IsMissingForContainer("drugs", li["drug"]?.InnerText?.Trim(), ctx);

        if (containerName == "thingStyleCategories")
            return IsMissingForContainer("thingStyleCategories", li["category"]?.InnerText?.Trim(), ctx);

        if (containerName == "parts")
        {
            string? settingsDef = li["settingsDef"]?.InnerText?.Trim();
            if (IsMissingForContainer("parts_settingsDef", settingsDef, ctx))
                return true;
            string? layerDef = li["layer"]?.InnerText?.Trim();
            if (!string.IsNullOrEmpty(layerDef) && ctx.PlanetLayerDefExists != null && !ctx.PlanetLayerDefExists(layerDef))
                return true;
            return false;
        }

        if (DefNamedChildListContainers.Contains(containerName))
            return IsMissingForContainer(containerName, li["def"]?.InnerText?.Trim(), ctx);

        if (DirectDefTextListContainers.Contains(containerName))
        {
            string text = li.HasChildNodes && li.FirstChild is XmlText ? li.InnerText.Trim() : string.Empty;
            if (IsMissingForContainer(containerName, text, ctx))
                return true;
            return IsMissingForContainer(containerName, li["def"]?.InnerText?.Trim(), ctx);
        }
        return false;
    }

    private static void TryPruneDictionary(XmlElement dictNode, MirrorXmlSanitizerContext ctx, ref SanitizeStats stats)
    {
        if (ctx.IsOmittedDefName == null && ctx.TryGetFallbackDefName == null && ctx.DictionaryKeyExists == null) return;
        var keysNode = dictNode["keys"];
        var valuesNode = dictNode["values"];
        if (keysNode == null || valuesNode == null) return;

        var keyItems = CollectChildElements(keysNode, "li");
        var valItems = CollectChildElements(valuesNode, "li");
        if (keyItems.Count == 0 || keyItems.Count != valItems.Count) return;

        var seenEffectiveKeys = new HashSet<string>(StringComparer.Ordinal);
        var toRemove = new List<int>();
        for (int i = 0; i < keyItems.Count; i++)
        {
            var keyEl = keyItems[i];
            if (keyEl.FirstChild is XmlElement) continue; // complex Saveable key
            string rawKey = keyEl.InnerText.Trim();
            if (string.IsNullOrEmpty(rawKey) || string.Equals(rawKey, "null", StringComparison.Ordinal))
                continue;

            if (ctx.DictionaryKeyExists != null && !ctx.DictionaryKeyExists(dictNode.Name, rawKey))
            {
                toRemove.Add(i);
                continue;
            }

            if (ctx.IsOmittedDefName != null && ctx.IsOmittedDefName(rawKey))
            {
                toRemove.Add(i);
                continue;
            }

            string effectiveKey = ctx.TryGetFallbackDefName?.Invoke(rawKey) ?? rawKey;
            if (ctx.IsOmittedDefName != null && ctx.IsOmittedDefName(effectiveKey))
            {
                toRemove.Add(i);
                continue;
            }

            if (!seenEffectiveKeys.Add(effectiveKey))
            {
                toRemove.Add(i);
            }
        }

        for (int r = toRemove.Count - 1; r >= 0; r--)
        {
            int idx = toRemove[r];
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
