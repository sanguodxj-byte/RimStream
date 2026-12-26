using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Mirror;

/// <summary>
/// Client-side scoped registry of vanilla-backed Surrogate Defs synthesized from Host catalog
/// metadata (or lazily during tolerant Scribe deserialization). Cleanly unregisters all surrogate
/// Defs upon leaving the Mirror Game so single-player games have zero leftover pollution.
/// Integrates with <see cref="MirrorCompatibilityRegistry"/> (T4-01, T4-05) to track same-named
/// version-mismatched Defs and validate safe instantiation preconditions before constructing entities.
/// </summary>
public static class MirrorSurrogateDefRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<Type, List<Def>> RegisteredByType = new();
    private static readonly HashSet<Def> SurrogateSet = new();
    private static readonly Dictionary<(SurrogateDefKind Kind, ushort ShortHash), string> HostShortHashToDefName = new();
    private static readonly Dictionary<(SurrogateDefKind Kind, string DefName), SurrogateDefEntry> CatalogEntries = new();
    private static readonly Dictionary<string, string[]> HostClassAncestry = new(StringComparer.Ordinal);
    private static readonly HashSet<string> OmittedDefNames = new(StringComparer.Ordinal);
    private static readonly List<string> ActiveMissingModNames = new();
    private static bool _hasGridShortHashMismatch;

    private static readonly Func<object, object> CloneObj =
        AccessTools.MethodDelegate<Func<object, object>>(AccessTools.Method(typeof(object), "MemberwiseClone"));
    private static readonly FieldInfo? RaceCachedAnyPawnKindField =
        AccessTools.Field(typeof(RaceProperties), "cachedAnyPawnKind");

    public static bool HasActiveCatalog
    {
        get
        {
            lock (Gate)
            {
                return ActiveMissingModNames.Count > 0 ||
                       CatalogEntries.Count > 0 ||
                       OmittedDefNames.Count > 0 ||
                       HostClassAncestry.Count > 0 ||
                       _hasGridShortHashMismatch ||
                       MirrorCompatibilityRegistry.IsClientCompatibilityActive;
            }
        }
    }

    public static bool RequiresSnapshotXmlSanitization => HasActiveCatalog;

    public static int ActiveSurrogateCount
    {
        get { lock (Gate) return SurrogateSet.Count; }
    }

    public static IReadOnlyList<string> MissingModNames
    {
        get { lock (Gate) return ActiveMissingModNames.ToArray(); }
    }

    public static bool IsSurrogate(Def? def)
    {
        if (def == null) return false;
        lock (Gate) return SurrogateSet.Contains(def);
    }

    public static bool IsDegradedOrSurrogate(Def? def, out ClientDefDegradationInfo info)
    {
        info = default;
        if (def == null) return false;
        if (MirrorCompatibilityRegistry.TryGetClientDefDegradation(def.GetType().Name, def.defName, out info) &&
            info.Reason != DefDegradationReason.None)
        {
            return true;
        }
        if (IsSurrogate(def))
        {
            info = new ClientDefDegradationInfo(
                new DefCatalogKey(string.Empty, def.GetType().Name, def.defName),
                string.IsNullOrWhiteSpace(def.label) ? def.defName : def.label,
                string.Empty,
                DefDegradationReason.MissingPackage,
                IsSynthesizedSurrogate: true);
            return true;
        }
        return false;
    }

    public static bool IsOmittedDefName(string defName)
    {
        if (string.IsNullOrEmpty(defName)) return false;
        lock (Gate) return OmittedDefNames.Contains(defName);
    }

    public static bool TryGetCatalogEntry(SurrogateDefKind kind, string defName, out SurrogateDefEntry entry)
    {
        entry = default;
        if (string.IsNullOrEmpty(defName)) return false;
        lock (Gate) return CatalogEntries.TryGetValue((kind, defName), out entry);
    }

    public static void ApplyCatalog(DefCatalogPayload catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (catalog.IsFullSnapshotCatalog)
            ClearSurrogateDefsOnly();

        // Record into MirrorCompatibilityRegistry BEFORE registering surrogate Defs so localDefAlreadyExists
        // accurately distinguishes already-installed same-named version-mismatched Defs from missing Defs!
        MirrorCompatibilityRegistry.ApplyClientCatalog(catalog, DoesNonSurrogateDefExistLocally);

        // Pre-scan outside lock whether any Host grid shortHash actually diverges from local DefDatabase.
        bool anyGridShortHashMismatch = false;
        string? firstGridMismatchDetail = null;
        for (int i = 0; i < catalog.GridHashTable.Count; i++)
        {
            var g = catalog.GridHashTable[i];
            if (g.HostShortHash != 0 && !string.IsNullOrEmpty(g.DefName) &&
                !DoesLocalGridShortHashMatch(g.Kind, g.DefName, g.HostShortHash, out ushort localHash, out bool foundLocal))
            {
                anyGridShortHashMismatch = true;
                firstGridMismatchDetail = $"{g.Kind}:{g.DefName}(host={g.HostShortHash},local={(foundLocal ? localHash.ToString() : "missing")})";
                break;
            }
        }

        var dirtyDefTypes = new HashSet<Type>();
        lock (Gate)
        {
            if (catalog.IsFullSnapshotCatalog)
            {
                ActiveMissingModNames.Clear();
                ActiveMissingModNames.AddRange(catalog.MissingModNames);
                _hasGridShortHashMismatch = anyGridShortHashMismatch;
            }
            else
            {
                if (anyGridShortHashMismatch)
                    _hasGridShortHashMismatch = true;
                if (catalog.MissingModNames.Count > 0)
                {
                    foreach (string m in catalog.MissingModNames)
                    {
                        if (!ActiveMissingModNames.Contains(m))
                            ActiveMissingModNames.Add(m);
                    }
                }
            }

            for (int i = 0; i < catalog.GridHashTable.Count; i++)
            {
                var g = catalog.GridHashTable[i];
                if (g.HostShortHash != 0 && !string.IsNullOrEmpty(g.DefName))
                    HostShortHashToDefName[(g.Kind, g.HostShortHash)] = g.DefName;
            }

            for (int i = 0; i < catalog.OmittedDefNames.Count; i++)
            {
                string name = catalog.OmittedDefNames[i];
                if (!string.IsNullOrEmpty(name)) OmittedDefNames.Add(name);
            }

            for (int i = 0; i < catalog.Entries.Count; i++)
            {
                var e = catalog.Entries[i];
                CatalogEntries[(e.Kind, e.DefName)] = e;
                if (e.HostShortHash != 0)
                    HostShortHashToDefName[(e.Kind, e.HostShortHash)] = e.DefName;
            }

            if (catalog.HostClassAncestry != null)
            {
                for (int i = 0; i < catalog.HostClassAncestry.Count; i++)
                {
                    var a = catalog.HostClassAncestry[i];
                    if (!string.IsNullOrEmpty(a.TypeFullName) && a.AncestorFullNames is { Count: > 0 })
                        HostClassAncestry[a.TypeFullName] = a.AncestorFullNames as string[] ?? [.. a.AncestorFullNames];
                }
            }
        }

        // Register in strict dependency order outside lock for Unity graphic init safety
        RegisterByKind(catalog.Entries, SurrogateDefKind.Color, dirtyDefTypes);
        RegisterByKind(catalog.Entries, SurrogateDefKind.Roof, dirtyDefTypes);
        RegisterByKind(catalog.Entries, SurrogateDefKind.Terrain, dirtyDefTypes);
        RegisterByKind(catalog.Entries, SurrogateDefKind.Hediff, dirtyDefTypes);
        RegisterByKind(catalog.Entries, SurrogateDefKind.WorldObject, dirtyDefTypes);
        RegisterByKind(catalog.Entries, SurrogateDefKind.Faction, dirtyDefTypes);
        RegisterThingEntries(catalog.Entries, pass: 0, dirtyDefTypes); // non-Pawn, non-Blueprint/Frame, non-Corpse
        RegisterThingEntries(catalog.Entries, pass: 1, dirtyDefTypes); // Blueprint/Frame (depend on ThingDef)
        RegisterThingEntries(catalog.Entries, pass: 2, dirtyDefTypes); // Pawn/Vehicle
        RegisterThingEntries(catalog.Entries, pass: 3, dirtyDefTypes); // Corpse (depends on Pawn race Def)
        RegisterByKind(catalog.Entries, SurrogateDefKind.PawnKind, dirtyDefTypes);

        foreach (var defType in dirtyDefTypes)
        {
            RebuildShortHashDictionary(defType);
        }
        if (dirtyDefTypes.Contains(typeof(TerrainDef)) && UnityData.IsInMainThread)
        {
            WealthWatcher.ResetStaticData();
        }

        if (catalog.IsFullSnapshotCatalog)
        {
            string gridNote = anyGridShortHashMismatch
                ? $"mismatch({firstGridMismatchDetail})"
                : "exact";
            Log.Message($"[RimCoop.Mirror] Applied Host DefCatalog (missingMods={catalog.MissingModNames.Count}, versionDiffMods={catalog.VersionMismatchModNames?.Count ?? 0}, entries={catalog.Entries.Count}, surrogates={ActiveSurrogateCount}, omitted={catalog.OmittedDefNames.Count}, extensions={catalog.AffectedDefExtensions?.Count ?? 0}, gridHashes={catalog.GridHashTable.Count}:{gridNote}, trunc={catalog.Truncation}).");
        }
    }

    private static bool DoesNonSurrogateDefExistLocally(SurrogateDefKind kind, string defName)
    {
        var defType = KindToDefType(kind);
        if (defType == null || string.IsNullOrEmpty(defName)) return false;
        var existing = GenDefDatabase.GetDefSilentFail(defType, defName, specialCaseForSoundDefs: false);
        return existing != null && !IsSurrogate(existing);
    }

    private static bool DoesLocalGridShortHashMatch(SurrogateDefKind kind, string defName, ushort hostShortHash, out ushort localShortHash, out bool foundLocal)
    {
        localShortHash = 0;
        foundLocal = false;
        if (!PlayDataLoader.Loaded)
            return false;
        var defType = KindToDefType(kind);
        if (defType == null || string.IsNullOrEmpty(defName))
            return false;
        var existing = GenDefDatabase.GetDefSilentFail(defType, defName, specialCaseForSoundDefs: false);
        if (existing == null || IsSurrogate(existing))
            return false;
        foundLocal = true;
        localShortHash = existing.shortHash;
        return existing.shortHash == hostShortHash;
    }

    public static void ClearAll()
    {
        ClearSurrogateDefsOnly();
        MirrorCompatibilityRegistry.ClearClientState();
    }

    private static void ClearSurrogateDefsOnly()
    {
        Dictionary<Type, List<Def>> snapshot;
        lock (Gate)
        {
            snapshot = new Dictionary<Type, List<Def>>(RegisteredByType.Count);
            foreach (var kv in RegisteredByType)
                snapshot[kv.Key] = new List<Def>(kv.Value);
            RegisteredByType.Clear();
            SurrogateSet.Clear();
            HostShortHashToDefName.Clear();
            CatalogEntries.Clear();
            HostClassAncestry.Clear();
            OmittedDefNames.Clear();
            ActiveMissingModNames.Clear();
            _hasGridShortHashMismatch = false;
        }

        foreach (var kv in snapshot)
        {
            RemoveDefsFromDatabase(kv.Key, kv.Value);
        }
        if (snapshot.ContainsKey(typeof(TerrainDef)) && UnityData.IsInMainThread)
        {
            WealthWatcher.ResetStaticData();
        }
    }

    public static bool TryResolveMissingDefName(Type defType, string defName, out string resolvedDefName)
    {
        resolvedDefName = defName;
        if (defType == null || string.IsNullOrEmpty(defName) || defName == "null")
            return false;

        if (GenDefDatabase.GetDefSilentFail(defType, defName, specialCaseForSoundDefs: false) != null)
            return true;

        string? fallback = TryGetFallbackDefName(defType, defName);
        if (!string.IsNullOrEmpty(fallback) &&
            GenDefDatabase.GetDefSilentFail(defType, fallback, specialCaseForSoundDefs: false) != null)
        {
            resolvedDefName = fallback;
            return true;
        }

        if (!IsSurrogateSupportedDefType(defType))
            return false;

        // T4-04 / T4-06: Do not synthesize blind lazy Thing surrogates when a Def was explicitly omitted
        // or while waiting on catalog if uninstantiable; allow catalog-backed surrogates cleanly.
        if (defType == typeof(ThingDef) && IsOmittedDefName(defName))
            return false;

        return EnsureLazySurrogate(defType, defName);
    }

    public static string? TryGetFallbackDefNameForAnyType(string defName)
    {
        if (string.IsNullOrEmpty(defName)) return null;
        if (DefDatabase<BiomeDef>.GetNamedSilentFail(defName) != null ||
            DefDatabase<ThingDef>.GetNamedSilentFail(defName) != null ||
            DefDatabase<TerrainDef>.GetNamedSilentFail(defName) != null)
            return null;

        lock (Gate)
        {
            if (CatalogEntries.TryGetValue((SurrogateDefKind.Biome, defName), out var biomeEntry))
            {
                return PickFallbackBiome(biomeEntry.Category).defName;
            }
        }
        return null;
    }

    public static bool TryLookupHostShortHashDefName(SurrogateDefKind kind, ushort hostHash, out string defName)
    {
        lock (Gate)
        {
            return HostShortHashToDefName.TryGetValue((kind, hostHash), out defName!);
        }
    }

    public static MirrorXmlSanitizerContext CreateSanitizerContext(
        int defaultMapId = -1,
        SanitizeHolderKind defaultHolderKind = SanitizeHolderKind.Unknown,
        int defaultHolderId = -1,
        string defaultHolderDefName = "")
    {
        return new MirrorXmlSanitizerContext
        {
            DefaultMapId = defaultMapId,
            DefaultHolderKind = defaultHolderKind,
            DefaultHolderId = defaultHolderId,
            DefaultHolderDefName = defaultHolderDefName,
            IsCatalogPending = MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog,
            TypeExists = static typeName => GenTypes.GetTypeInAnyAssembly(typeName) != null,
            ResolveMissingClass = ResolveMissingClassForXml,
            RemapShortHash = RemapHostShortHash,
            IsOmittedDefName = IsOmittedDefName,
            TryGetFallbackDefName = TryGetFallbackDefNameForAnyType,
            BodyDefExists = static bodyName => DefDatabase<BodyDef>.GetNamedSilentFail(bodyName) != null,
            PlanetLayerDefExists = static layerName => DefDatabase<PlanetLayerDef>.GetNamedSilentFail(layerName) != null,
            DictionaryKeyExists = CheckDictionaryKeyExists,
            DefExistsForContainer = CheckDefExistsForContainer,
            ResolveTagTextFallback = ResolveMissingTagTextFallback,
            ResolveDegradationReason = MirrorCompatibilityRegistry.ResolveClientReasonForXml,
            ResolveKnownEntityMeta = LookupKnownEntityVisualMeta,
            GetSurrogateThingClass = static defName =>
            {
                var td = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                return td != null && IsSurrogate(td) ? td.thingClass?.FullName : null;
            },
            ShouldNullElementByTag = static tagName =>
                (string.Equals(tagName, "mechanitor", StringComparison.Ordinal) && !ModsConfig.BiotechActive) ||
                (string.Equals(tagName, "monolith", StringComparison.Ordinal) && !ModsConfig.AnomalyActive)
        };
    }

    private static KnownEntityVisualMeta? LookupKnownEntityVisualMeta(string defName)
    {
        if (string.IsNullOrEmpty(defName)) return null;
        lock (Gate)
        {
            if (CatalogEntries.TryGetValue((SurrogateDefKind.Thing, defName), out var e))
            {
                return new KnownEntityVisualMeta(
                    Math.Clamp(e.SizeX, (byte)1, (byte)32),
                    Math.Clamp(e.SizeZ, (byte)1, (byte)32),
                    e.Category,
                    string.IsNullOrWhiteSpace(e.Label) ? e.DefName : e.Label,
                    e.SourcePackageName ?? string.Empty,
                    e.Reason);
            }
        }
        if (MirrorCompatibilityRegistry.TryGetClientDefDegradation("ThingDef", defName, out var deg))
        {
            return new KnownEntityVisualMeta(1, 1, 0, deg.Label, deg.SourcePackageName, deg.Reason);
        }
        return null;
    }

    private static bool CheckDictionaryKeyExists(string dictTagName, string key)
    {
        return dictTagName switch
        {
            "progress" or "knowledge" => DefDatabase<ResearchProjectDef>.GetNamedSilentFail(key) != null,
            "hiddenCategories" => DefDatabase<EntityCategoryDef>.GetNamedSilentFail(key) != null,
            "hiddenEntries" => DefDatabase<EntityCodexEntryDef>.GetNamedSilentFail(key) != null,
            _ => true
        };
    }

    private static bool CheckDefExistsForContainer(string containerName, string defName)
    {
        return containerName switch
        {
            "precepts" => DefDatabase<PreceptDef>.GetNamedSilentFail(defName) != null,
            "memes" => DefDatabase<MemeDef>.GetNamedSilentFail(defName) != null,
            "needs" => DefDatabase<NeedDef>.GetNamedSilentFail(defName) != null,
            "titles" => DefDatabase<RoyalTitleDef>.GetNamedSilentFail(defName) != null,
            "xenogenes" or "endogenes" or "genes" => DefDatabase<GeneDef>.GetNamedSilentFail(defName) != null,
            "activeConcepts" => DefDatabase<ConceptDef>.GetNamedSilentFail(defName) != null,
            "thingStyleCategories" => DefDatabase<StyleCategoryDef>.GetNamedSilentFail(defName) != null,
            "drugs" => DefDatabase<ThingDef>.GetNamedSilentFail(defName)?.GetCompProperties<CompProperties_Drug>() != null,
            "parts_settingsDef" => DefDatabase<PlanetLayerSettingsDef>.GetNamedSilentFail(defName) != null,
            "allTraits" => DefDatabase<TraitDef>.GetNamedSilentFail(defName) != null,
            "memories" => DefDatabase<ThoughtDef>.GetNamedSilentFail(defName) != null,
            "abilities" => DefDatabase<AbilityDef>.GetNamedSilentFail(defName) != null,
            "allDesignations" => DefDatabase<DesignationDef>.GetNamedSilentFail(defName) != null,
            "bills" => DefDatabase<RecipeDef>.GetNamedSilentFail(defName) != null,
            "mutatorsNullable" => DefDatabase<TileMutatorDef>.GetNamedSilentFail(defName) != null,
            "curJob" => DefDatabase<JobDef>.GetNamedSilentFail(defName) != null,
            "thinkTrees" => DefDatabase<ThinkTreeDef>.GetNamedSilentFail(defName) != null,
            _ => !IsOmittedDefName(defName)
        };
    }

    private static string? ResolveMissingTagTextFallback(string tagName, string rawVal)
    {
        switch (tagName)
        {
            case "childhood":
                if (DefDatabase<BackstoryDef>.GetNamedSilentFail(rawVal) != null) return null;
                return DefDatabase<BackstoryDef>.AllDefsListForReading
                    .FirstOrDefault(b => b.slot == BackstorySlot.Childhood)?.defName;
            case "adulthood":
                if (DefDatabase<BackstoryDef>.GetNamedSilentFail(rawVal) != null) return null;
                return DefDatabase<BackstoryDef>.AllDefsListForReading
                    .FirstOrDefault(b => b.slot == BackstorySlot.Adulthood)?.defName;
            case "culture":
                if (DefDatabase<CultureDef>.GetNamedSilentFail(rawVal) != null) return null;
                return DefDatabase<CultureDef>.AllDefsListForReading.FirstOrDefault()?.defName;
            case "selectedConcept":
                if (DefDatabase<ConceptDef>.GetNamedSilentFail(rawVal) != null) return null;
                return "__NULL__";
            default:
                return null;
        }
    }

    /// <summary>
    /// T4-05: Verifies that a candidate local ancestor/surrogate C# class is safely constructible
    /// and that its required <see cref="ThingDef"/> sub-properties exist on the target definition.
    /// Finding a non-abstract ancestor is necessary, not sufficient (e.g. Building_TurretGun crashes
    /// without building.turretGunDef; Blueprint/Frame classes crash without entityDefToBuild).
    /// </summary>
    internal static bool IsSafeSurrogateTargetClass(Type? candidateType, ThingDef? targetDef, string? parentTagName)
    {
        if (candidateType == null || candidateType.IsAbstract || candidateType.IsInterface || candidateType.ContainsGenericParameters)
            return false;

        // Require parameterless constructor for Scribe instantiation (except Zone which takes ZoneManager).
        if (parentTagName != "allZones" &&
            candidateType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null)
        {
            return false;
        }

        if (!typeof(Thing).IsAssignableFrom(candidateType))
            return true;

        // Plain base classes are safe whenever their basic ThingDef properties exist.
        if (candidateType == typeof(Thing) || candidateType == typeof(ThingWithComps))
            return true;

        if (candidateType == typeof(Building))
            return targetDef == null || targetDef.building != null;

        if (typeof(Blueprint).IsAssignableFrom(candidateType) || typeof(Frame).IsAssignableFrom(candidateType))
            return targetDef?.entityDefToBuild != null;

        if (typeof(Building_TurretGun).IsAssignableFrom(candidateType))
            return targetDef?.building?.turretGunDef != null;

        if (typeof(Building_PlantGrower).IsAssignableFrom(candidateType))
            return targetDef?.building?.defaultPlantToGrow != null;

        if (typeof(Building_Door).IsAssignableFrom(candidateType))
            return targetDef != null && !IsSurrogate(targetDef) && targetDef.building != null;

        if (typeof(Building_Bed).IsAssignableFrom(candidateType))
            return targetDef != null && !IsSurrogate(targetDef) && targetDef.building != null;

        if (typeof(Pawn).IsAssignableFrom(candidateType))
            return candidateType == typeof(Pawn) && (targetDef == null || targetDef.race != null);

        if (typeof(Apparel).IsAssignableFrom(candidateType))
            return candidateType == typeof(Apparel) && (targetDef == null || targetDef.apparel != null);

        if (typeof(Plant).IsAssignableFrom(candidateType))
            return candidateType == typeof(Plant) && (targetDef == null || targetDef.plant != null);

        if (typeof(Filth).IsAssignableFrom(candidateType))
            return candidateType == typeof(Filth) && (targetDef == null || targetDef.filth != null);

        if (typeof(Corpse).IsAssignableFrom(candidateType))
            return candidateType == typeof(Corpse) && (targetDef == null || targetDef.ingestible != null);

        // For any other specialized Building/Thing subclass on a synthesized surrogate Def, step up to Verse.Building / ThingWithComps.
        if (targetDef != null && IsSurrogate(targetDef))
            return false;

        return true;
    }

    internal static string? ResolveMissingClassForXml(string missingClassName, string? parentTagName, string? childDefName)
    {
        if (string.IsNullOrWhiteSpace(missingClassName)) return null;

        // If the Def itself was explicitly omitted or catalog is still pending for an unknown surface Thing,
        // do not guess a fake Thing class — let T4-06 render a clean visual placeholder marker instead.
        if (parentTagName == "things" && !string.IsNullOrEmpty(childDefName))
        {
            if (IsOmittedDefName(childDefName))
                return null;
            if (MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog &&
                DefDatabase<ThingDef>.GetNamedSilentFail(childDefName) == null)
                return null;
        }

        ThingDef? resolvedThingDef = !string.IsNullOrEmpty(childDefName)
            ? DefDatabase<ThingDef>.GetNamedSilentFail(childDefName)
            : null;

        // 1. Consult Host class inheritance chain and verify T4-05 safe construction preconditions.
        string[]? ancestors;
        lock (Gate)
        {
            HostClassAncestry.TryGetValue(missingClassName, out ancestors);
        }
        if (ancestors != null)
        {
            for (int i = 0; i < ancestors.Length; i++)
            {
                var candType = GenTypes.GetTypeInAnyAssembly(ancestors[i]);
                if (IsSafeSurrogateTargetClass(candType, resolvedThingDef, parentTagName))
                    return candType!.FullName;
            }
        }

        // 2. Consult Host catalog metadata when a child <def> is present.
        if (!string.IsNullOrEmpty(childDefName))
        {
            SurrogateDefEntry entry;
            bool found;
            lock (Gate)
            {
                found = CatalogEntries.TryGetValue((SurrogateDefKind.Thing, childDefName), out entry);
            }
            if (found)
            {
                var flags = (SurrogateThingFlags)entry.Flags;
                if ((ThingCategory)entry.Category == ThingCategory.Pawn || (flags & SurrogateThingFlags.IsVehicle) != 0)
                    return typeof(Pawn).FullName;
                if ((flags & SurrogateThingFlags.IsApparel) != 0)
                    return typeof(Apparel).FullName;
                if ((flags & SurrogateThingFlags.IsPlant) != 0)
                    return typeof(Plant).FullName;
                if ((flags & SurrogateThingFlags.IsFilth) != 0)
                    return typeof(Filth).FullName;
                if ((flags & SurrogateThingFlags.IsCorpse) != 0)
                    return typeof(Corpse).FullName;
                if ((flags & SurrogateThingFlags.IsBuilding) != 0 || (flags & SurrogateThingFlags.IsBlueprintOrFrame) != 0)
                    return typeof(Building).FullName;
                return typeof(ThingWithComps).FullName;
            }
        }

        // 3. T4-05: Never blindly guess Thing classes by substring alone when catalog metadata is missing for a surface map entity;
        // degrade unknown missing-Def surface entities to T4-06 visual placeholders, while preserving safe Hediff/WorldObject/Zone fallbacks.
        if (parentTagName is "hediffs")
            return typeof(Hediff).FullName;
        if (parentTagName is "things" or "innerList" && resolvedThingDef != null)
        {
            if (resolvedThingDef.thingClass != null && IsSafeSurrogateTargetClass(resolvedThingDef.thingClass, resolvedThingDef, parentTagName))
                return resolvedThingDef.thingClass.FullName;
            if (resolvedThingDef.category == ThingCategory.Building)
                return typeof(Building).FullName;
            if (resolvedThingDef.category == ThingCategory.Item)
                return typeof(ThingWithComps).FullName;
        }
        if (parentTagName is "worldObjects" && !string.IsNullOrEmpty(childDefName) &&
            DefDatabase<WorldObjectDef>.GetNamedSilentFail(childDefName) != null)
        {
            return typeof(WorldObject).FullName;
        }
        if (parentTagName is "allZones")
            return typeof(Zone_Stockpile).FullName;

        return null;
    }

    private static ushort RemapHostShortHash(SurrogateDefKind kind, ushort hostHash)
    {
        if (hostHash == 0) return 0;

        string? defName;
        lock (Gate)
        {
            if (!HostShortHashToDefName.TryGetValue((kind, hostHash), out defName))
                defName = null;
        }

        if (!string.IsNullOrEmpty(defName))
        {
            ushort? mapped = kind switch
            {
                SurrogateDefKind.Terrain => DefDatabase<TerrainDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.Roof => DefDatabase<RoofDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.Color => DefDatabase<ColorDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.Thing => DefDatabase<ThingDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.Biome => (DefDatabase<BiomeDef>.GetNamedSilentFail(defName) ?? FindBiomeFallbackForDefName(defName))?.shortHash,
                SurrogateDefKind.Road => DefDatabase<RoadDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.River => DefDatabase<RiverDef>.GetNamedSilentFail(defName)?.shortHash,
                SurrogateDefKind.TileMutator => DefDatabase<TileMutatorDef>.GetNamedSilentFail(defName)?.shortHash,
                _ => null
            };
            if (mapped.HasValue && mapped.Value != 0)
                return mapped.Value;
        }

        return kind switch
        {
            SurrogateDefKind.Terrain => TerrainDefOf.Soil.shortHash,
            SurrogateDefKind.Biome => BiomeDefOf.TemperateForest.shortHash,
            SurrogateDefKind.Roof => 0,
            SurrogateDefKind.Color => 0,
            SurrogateDefKind.Thing => 0,
            SurrogateDefKind.Road => 0,
            SurrogateDefKind.River => 0,
            SurrogateDefKind.TileMutator => 0,
            _ => hostHash
        };
    }

    private static BiomeDef FindBiomeFallbackForDefName(string defName)
    {
        SurrogateDefEntry entry;
        bool hasEntry;
        lock (Gate) hasEntry = CatalogEntries.TryGetValue((SurrogateDefKind.Biome, defName), out entry);
        return hasEntry ? PickFallbackBiome(entry.Category) : BiomeDefOf.TemperateForest;
    }

    private static BiomeDef PickFallbackBiome(byte category)
    {
        return category switch
        {
            1 => BiomeDefOf.Ocean ?? BiomeDefOf.TemperateForest,
            2 => BiomeDefOf.IceSheet ?? BiomeDefOf.TemperateForest,
            _ => BiomeDefOf.TemperateForest
        };
    }

    private static string? TryGetFallbackDefName(Type defType, string defName)
    {
        if (defType == typeof(BiomeDef)) return FindBiomeFallbackForDefName(defName).defName;
        if (defType == typeof(WeatherDef)) return WeatherDefOf.Clear?.defName ?? DefDatabase<WeatherDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(StorytellerDef)) return StorytellerDefOf.Cassandra?.defName ?? DefDatabase<StorytellerDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(DifficultyDef)) return DifficultyDefOf.Rough?.defName ?? DefDatabase<DifficultyDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(PlanetLayerDef)) return PlanetLayerDefOf.Surface?.defName ?? DefDatabase<PlanetLayerDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(BodyDef)) return BodyDefOf.Human?.defName ?? DefDatabase<BodyDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(HairDef)) return HairDefOf.Bald?.defName ?? DefDatabase<HairDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(HeadTypeDef)) return DefDatabase<HeadTypeDef>.GetNamedSilentFail("Male_AverageNormal")?.defName ?? DefDatabase<HeadTypeDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(BodyTypeDef)) return BodyTypeDefOf.Male?.defName ?? DefDatabase<BodyTypeDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(BeardDef)) return BeardDefOf.NoBeard?.defName ?? DefDatabase<BeardDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(TattooDef)) return DefDatabase<TattooDef>.GetNamedSilentFail("NoTattoo_Face")?.defName ?? DefDatabase<TattooDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(XenotypeDef)) return DefDatabase<XenotypeDef>.GetNamedSilentFail("Baseliner")?.defName ?? DefDatabase<XenotypeDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(JobDef)) return JobDefOf.Wait?.defName ?? DefDatabase<JobDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(LifeStageDef)) return LifeStageDefOf.HumanlikeAdult?.defName ?? DefDatabase<LifeStageDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(FleshTypeDef)) return FleshTypeDefOf.Normal?.defName ?? DefDatabase<FleshTypeDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(DamageDef)) return DamageDefOf.Blunt?.defName ?? DefDatabase<DamageDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(RulePackDef)) return DefDatabase<RulePackDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(StyleCategoryDef)) return DefDatabase<StyleCategoryDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(ColorDef)) return DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(RoofDef)) return RoofDefOf.RoofConstructed?.defName ?? DefDatabase<RoofDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(ThinkTreeDef)) return DefDatabase<ThinkTreeDef>.GetNamedSilentFail("Animal")?.defName ?? DefDatabase<ThinkTreeDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        if (defType == typeof(CultureDef)) return DefDatabase<CultureDef>.AllDefsListForReading.FirstOrDefault()?.defName;
        return null;
    }

    private static bool IsSurrogateSupportedDefType(Type t) =>
        t == typeof(ThingDef) || t == typeof(TerrainDef) || t == typeof(PawnKindDef) ||
        t == typeof(FactionDef) || t == typeof(HediffDef) || t == typeof(ColorDef) ||
        t == typeof(RoofDef) || t == typeof(WorldObjectDef);

    private static bool EnsureLazySurrogate(Type defType, string defName)
    {
        SurrogateDefEntry? catalogEntry = null;
        var kind = DefTypeToKind(defType);
        if (kind.HasValue)
        {
            lock (Gate)
            {
                if (CatalogEntries.TryGetValue((kind.Value, defName), out var existingEntry))
                    catalogEntry = existingEntry;
            }
        }

        var fallback = catalogEntry ?? CreateMinimalEntry(kind ?? SurrogateDefKind.Thing, defName);
        if (!RegisterSingleEntry(fallback)) return false;
        RebuildShortHashDictionary(defType);
        return true;
    }

    private static SurrogateDefKind? DefTypeToKind(Type t)
    {
        if (t == typeof(ThingDef)) return SurrogateDefKind.Thing;
        if (t == typeof(TerrainDef)) return SurrogateDefKind.Terrain;
        if (t == typeof(PawnKindDef)) return SurrogateDefKind.PawnKind;
        if (t == typeof(FactionDef)) return SurrogateDefKind.Faction;
        if (t == typeof(HediffDef)) return SurrogateDefKind.Hediff;
        if (t == typeof(ColorDef)) return SurrogateDefKind.Color;
        if (t == typeof(RoofDef)) return SurrogateDefKind.Roof;
        if (t == typeof(WorldObjectDef)) return SurrogateDefKind.WorldObject;
        return null;
    }

    private static SurrogateDefEntry CreateMinimalEntry(SurrogateDefKind kind, string defName)
    {
        return new SurrogateDefEntry(
            kind,
            defName,
            0,
            defName,
            Category: kind == SurrogateDefKind.Thing ? (byte)ThingCategory.Item : (byte)0,
            SizeX: 1,
            SizeZ: 1,
            Passability: 0,
            AltitudeLayer: (byte)AltitudeLayer.Item,
            FillPercent: 0f,
            StackLimit: 1,
            MaxHitPoints: 100,
            ColorRgba: 0xCCCCCCFFu,
            Flags: (ushort)SurrogateThingFlags.Selectable,
            RelatedDefName: string.Empty);
    }

    private static void RegisterByKind(IReadOnlyList<SurrogateDefEntry> entries, SurrogateDefKind kind, HashSet<Type> dirtyTypes)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind != kind) continue;
            if (RegisterSingleEntry(entries[i]))
            {
                var dt = KindToDefType(kind);
                if (dt != null) dirtyTypes.Add(dt);
            }
        }
    }

    private static void RegisterThingEntries(IReadOnlyList<SurrogateDefEntry> entries, int pass, HashSet<Type> dirtyTypes)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Kind != SurrogateDefKind.Thing) continue;
            var flags = (SurrogateThingFlags)e.Flags;
            bool isPawn = (ThingCategory)e.Category == ThingCategory.Pawn || (flags & SurrogateThingFlags.IsVehicle) != 0;
            bool isCorpse = !isPawn && (flags & SurrogateThingFlags.IsCorpse) != 0;
            bool isBpOrFrame = !isPawn && !isCorpse && (flags & SurrogateThingFlags.IsBlueprintOrFrame) != 0;
            int itemPass = isCorpse ? 3 : (isPawn ? 2 : (isBpOrFrame ? 1 : 0));
            if (itemPass != pass) continue;
            if (RegisterSingleEntry(e))
                dirtyTypes.Add(typeof(ThingDef));
        }
    }

    internal static Type? KindToDefType(SurrogateDefKind kind) => kind switch
    {
        SurrogateDefKind.Thing => typeof(ThingDef),
        SurrogateDefKind.Terrain => typeof(TerrainDef),
        SurrogateDefKind.PawnKind => typeof(PawnKindDef),
        SurrogateDefKind.Faction => typeof(FactionDef),
        SurrogateDefKind.Hediff => typeof(HediffDef),
        SurrogateDefKind.Color => typeof(ColorDef),
        SurrogateDefKind.Roof => typeof(RoofDef),
        SurrogateDefKind.WorldObject => typeof(WorldObjectDef),
        SurrogateDefKind.Biome => typeof(BiomeDef),
        SurrogateDefKind.Road => typeof(RoadDef),
        SurrogateDefKind.River => typeof(RiverDef),
        SurrogateDefKind.TileMutator => typeof(TileMutatorDef),
        _ => null
    };

    private static bool RegisterSingleEntry(SurrogateDefEntry entry)
    {
        switch (entry.Kind)
        {
            case SurrogateDefKind.Color:
                if (DefDatabase<ColorDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                var cd = new ColorDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    color = UnpackColor(entry.ColorRgba),
                    displayInStylingStationUI = false,
                    randomlyPickable = false,
                    generated = true
                };
                return AddSurrogate(cd, entry.HostShortHash);

            case SurrogateDefKind.Roof:
                if (DefDatabase<RoofDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                var rd = new RoofDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    isThickRoof = entry.Category != 0,
                    isNatural = entry.Flags != 0,
                    generated = true
                };
                return AddSurrogate(rd, entry.HostShortHash);

            case SurrogateDefKind.Terrain:
                if (DefDatabase<TerrainDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                var tFlags = (SurrogateThingFlags)entry.Flags;
                bool isWater = (tFlags & SurrogateThingFlags.IsWater) != 0;
                var baseTerrain = isWater ? TerrainDefOf.WaterShallow : TerrainDefOf.Concrete;
                Color tColor = UnpackColor(entry.ColorRgba);
                var td = new TerrainDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    texturePath = baseTerrain?.texturePath ?? "Terrain/Surfaces/Concrete",
                    color = tColor,
                    edgeType = TerrainDef.TerrainEdgeType.Hard,
                    passability = (Traversability)Math.Clamp((int)entry.Passability, 0, 2),
                    isFoundation = (tFlags & SurrogateThingFlags.IsFoundation) != 0,
                    designationCategory = null,
                    generated = true
                };
                if (UnityData.IsInMainThread)
                {
                    try
                    {
                        td.graphic = GraphicDatabase.Get<Graphic_Terrain>(td.texturePath, td.Shader, Vector2.one, td.DrawColor, 2000 + td.renderPrecedence);
                        td.uiIcon = BaseContent.PlaceholderImage;
                        td.uiIconColor = tColor;
                    }
                    catch
                    {
                        td.graphic = baseTerrain?.graphic ?? BaseContent.BadGraphic;
                    }
                }
                return AddSurrogate(td, entry.HostShortHash);

            case SurrogateDefKind.Hediff:
                if (DefDatabase<HediffDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                var hd = new HediffDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    hediffClass = typeof(Hediff),
                    defaultLabelColor = UnpackColor(entry.ColorRgba),
                    isBad = entry.Category != 0,
                    initialSeverity = 0.5f,
                    maxSeverity = 1f,
                    stages = new List<HediffStage>(),
                    comps = new List<HediffCompProperties>(),
                    generated = true
                };
                return AddSurrogate(hd, entry.HostShortHash);

            case SurrogateDefKind.WorldObject:
                if (DefDatabase<WorldObjectDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                bool canHaveMap = ((SurrogateThingFlags)entry.Flags & SurrogateThingFlags.IsBuilding) != 0;
                var wod = new WorldObjectDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    worldObjectClass = canHaveMap ? typeof(MapParent) : typeof(WorldObject),
                    texture = WorldObjectDefOf.Settlement?.texture,
                    expandingIcon = true,
                    expandingIconTexture = WorldObjectDefOf.Settlement?.expandingIconTexture,
                    expandingIconColor = UnpackColor(entry.ColorRgba),
                    canHaveMap = canHaveMap,
                    comps = new List<WorldObjectCompProperties>(),
                    generated = true
                };
                return AddSurrogate(wod, entry.HostShortHash);

            case SurrogateDefKind.Faction:
                if (DefDatabase<FactionDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                var templateFaction = FactionDefOf.OutlanderCivil ?? DefDatabase<FactionDef>.AllDefsListForReading.FirstOrDefault();
                var fd = new FactionDef
                {
                    defName = entry.DefName,
                    label = entry.Label,
                    humanlikeFaction = ((SurrogateThingFlags)entry.Flags & SurrogateThingFlags.IsHumanlike) != 0,
                    hidden = ((SurrogateThingFlags)entry.Flags & SurrogateThingFlags.Selectable) == 0,
                    techLevel = Enum.IsDefined(typeof(TechLevel), entry.Category) ? (TechLevel)entry.Category : TechLevel.Industrial,
                    basicMemberKind = DefDatabase<PawnKindDef>.GetNamedSilentFail(entry.RelatedDefName)
                                      ?? PawnKindDefOf.Colonist
                                      ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(),
                    factionNameMaker = templateFaction?.factionNameMaker,
                    settlementNameMaker = templateFaction?.settlementNameMaker,
                    factionIconPath = templateFaction?.factionIconPath,
                    settlementTexturePath = templateFaction?.settlementTexturePath,
                    colorSpectrum = new List<Color> { UnpackColor(entry.ColorRgba) },
                    generated = true
                };
                return AddSurrogate(fd, entry.HostShortHash);

            case SurrogateDefKind.Thing:
                if (DefDatabase<ThingDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                return AddSurrogate(BuildSurrogateThingDef(entry), entry.HostShortHash);

            case SurrogateDefKind.PawnKind:
                if (DefDatabase<PawnKindDef>.GetNamedSilentFail(entry.DefName) != null) return false;
                return AddSurrogate(BuildSurrogatePawnKindDef(entry), entry.HostShortHash);

            default:
                return false;
        }
    }

    private static ThingDef BuildSurrogateThingDef(SurrogateDefEntry entry)
    {
        var flags = (SurrogateThingFlags)entry.Flags;
        var category = (ThingCategory)entry.Category;
        Color color = UnpackColor(entry.ColorRgba);
        if (color.a <= 0.01f) color = new Color(0.78f, 0.82f, 0.86f, 1f);

        int sizeX = Math.Clamp((int)entry.SizeX, 1, 32);
        int sizeZ = Math.Clamp((int)entry.SizeZ, 1, 32);

        var td = new ThingDef
        {
            defName = entry.DefName,
            label = entry.Label,
            category = category,
            size = new IntVec2(sizeX, sizeZ),
            passability = (Traversability)Math.Clamp((int)entry.Passability, 0, 2),
            altitudeLayer = Enum.IsDefined(typeof(AltitudeLayer), entry.AltitudeLayer) ? (AltitudeLayer)entry.AltitudeLayer : AltitudeLayer.Item,
            fillPercent = Math.Clamp(entry.FillPercent, 0f, 1f),
            stackLimit = Math.Max(1, entry.StackLimit),
            selectable = (flags & SurrogateThingFlags.Selectable) != 0,
            useHitPoints = (flags & SurrogateThingFlags.UseHitPoints) != 0,
            saveCompressible = (flags & SurrogateThingFlags.SaveCompressible) != 0,
            tradeability = Tradeability.None,
            designationCategory = null,
            drawGUIOverlay = true,
            comps = new List<CompProperties>(),
            inspectorTabs = new List<Type>(),
            inspectorTabsResolved = new List<InspectTabBase>(),
            statBases = entry.MaxHitPoints > 0
                ? new List<StatModifier> { new StatModifier { stat = StatDefOf.MaxHitPoints, value = entry.MaxHitPoints } }
                : new List<StatModifier>(),
            generated = true
        };

        bool isVehicle = (flags & SurrogateThingFlags.IsVehicle) != 0;
        bool isPawn = category == ThingCategory.Pawn || isVehicle;
        if (isPawn)
        {
            td.category = ThingCategory.Pawn;
            td.thingClass = typeof(Pawn);
            td.size = isVehicle ? new IntVec2(sizeX, sizeZ) : IntVec2.One;
            td.selectable = true;
            td.useHitPoints = false;
            td.drawerType = DrawerType.RealtimeOnly;
            td.altitudeLayer = AltitudeLayer.Pawn;

            bool humanlike = (flags & SurrogateThingFlags.IsHumanlike) != 0 && !isVehicle;
            var templateRace = humanlike
                ? ThingDefOf.Human
                : (PawnKindDefOf.Muffalo?.race ?? ThingDefOf.Human);
            if (templateRace?.race != null)
            {
                var clonedRace = (RaceProperties)CloneObj(templateRace.race);
                RaceCachedAnyPawnKindField?.SetValue(clonedRace, null);
                clonedRace.packAnimal = false;
                td.race = clonedRace;
            }

            // T4-05: Do not inherit third-party mod ITabs or humanlike character/gear tabs onto vehicles/surrogate races.
            // Keep only core read-safe health/needs tabs on non-vehicle surrogate pawns.
            if (!isVehicle && templateRace?.inspectorTabs != null)
            {
                var coreAsm = typeof(ITab_Pawn_Health).Assembly;
                for (int i = 0; i < templateRace.inspectorTabs.Count; i++)
                {
                    var tabType = templateRace.inspectorTabs[i];
                    if (tabType == null || tabType.Assembly != coreAsm) continue;
                    if (tabType != typeof(ITab_Pawn_Health) && tabType != typeof(ITab_Pawn_Needs) && tabType != typeof(ITab_Pawn_Log))
                        continue;
                    td.inspectorTabs.Add(tabType);
                    try { td.inspectorTabsResolved.Add(InspectTabManager.GetSharedInstance(tabType)); } catch { }
                }
            }
        }
        else if ((flags & SurrogateThingFlags.IsApparel) != 0)
        {
            td.category = ThingCategory.Item;
            td.thingClass = typeof(Apparel);
            td.apparel = new ApparelProperties
            {
                bodyPartGroups = BodyPartGroupDefOf.Torso != null ? new List<BodyPartGroupDef> { BodyPartGroupDefOf.Torso } : new List<BodyPartGroupDef>(),
                layers = ApparelLayerDefOf.OnSkin != null ? new List<ApparelLayerDef> { ApparelLayerDefOf.OnSkin } : new List<ApparelLayerDef>()
            };
            td.alwaysHaulable = false;
            td.drawerType = DrawerType.MapMeshOnly;
        }
        else if ((flags & SurrogateThingFlags.IsPlant) != 0)
        {
            td.category = ThingCategory.Plant;
            td.thingClass = typeof(Plant);
            td.plant = new PlantProperties
            {
                sowTags = new List<string>(),
                visualSizeRange = FloatRange.One,
                maxMeshCount = 1
            };
            td.drawerType = DrawerType.MapMeshOnly;
        }
        else if ((flags & SurrogateThingFlags.IsFilth) != 0)
        {
            td.category = ThingCategory.Filth;
            td.thingClass = typeof(Filth);
            td.filth = new FilthProperties();
            td.selectable = false;
            td.drawerType = DrawerType.MapMeshOnly;
        }
        else if ((flags & SurrogateThingFlags.IsCorpse) != 0)
        {
            td.category = ThingCategory.Item;
            td.thingClass = typeof(Corpse);
            td.drawerType = DrawerType.MapMeshOnly;
            ThingDef? sourceRace = !string.IsNullOrEmpty(entry.RelatedDefName)
                ? DefDatabase<ThingDef>.GetNamedSilentFail(entry.RelatedDefName)
                : null;
            if (sourceRace?.race == null && entry.DefName.StartsWith("UnnaturalCorpse_", StringComparison.Ordinal))
                sourceRace = DefDatabase<ThingDef>.GetNamedSilentFail(entry.DefName.Substring("UnnaturalCorpse_".Length));
            if (sourceRace?.race == null && entry.DefName.StartsWith("Corpse_", StringComparison.Ordinal))
                sourceRace = DefDatabase<ThingDef>.GetNamedSilentFail(entry.DefName.Substring("Corpse_".Length));
            if (sourceRace?.race == null)
                sourceRace = ThingDefOf.Human;
            td.ingestible = new IngestibleProperties
            {
                parent = td,
                foodType = FoodTypeFlags.Corpse,
                sourceDef = sourceRace,
                preferability = FoodPreferability.DesperateOnly,
                maxNumToIngestAtOnce = 1,
                defaultNumToIngestAtOnce = 1
            };
            td.alwaysHaulable = false;
        }
        else if ((flags & SurrogateThingFlags.IsBuilding) != 0 || (flags & SurrogateThingFlags.IsBlueprintOrFrame) != 0)
        {
            td.category = ThingCategory.Building;
            td.thingClass = typeof(Building);
            td.building = new BuildingProperties
            {
                claimable = false,
                repairable = false
            };
            td.leaveResourcesWhenKilled = false;
            td.drawerType = DrawerType.MapMeshAndRealTime;
            if (td.altitudeLayer == AltitudeLayer.Item)
                td.altitudeLayer = AltitudeLayer.Building;
            if ((flags & SurrogateThingFlags.IsBlueprintOrFrame) != 0 && !string.IsNullOrEmpty(entry.RelatedDefName))
            {
                td.entityDefToBuild = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(entry.RelatedDefName)
                    ?? DefDatabase<TerrainDef>.GetNamedSilentFail(entry.RelatedDefName);
            }
        }
        else
        {
            if (td.category == ThingCategory.None)
                td.category = ThingCategory.Item;
            td.thingClass = typeof(ThingWithComps);
            td.alwaysHaulable = false;
            td.drawerType = DrawerType.MapMeshOnly;
            if (td.category == ThingCategory.Item && (flags & SurrogateThingFlags.IsWeapon) == 0)
            {
                td.stuffProps = new StuffProperties
                {
                    color = color,
                    allowColorGenerators = true,
                    categories = new List<StuffCategoryDef>()
                };
            }
        }

        if ((flags & SurrogateThingFlags.IsWeapon) != 0)
        {
            td.equipmentType = EquipmentType.Primary;
            td.tools = new List<Tool>();
            td.comps.Add(new CompProperties(typeof(CompEquippable)));
        }

        td.graphicData = new GraphicData
        {
            texPath = BaseContent.PlaceholderImagePath,
            graphicClass = typeof(Graphic_Single),
            drawSize = new Vector2(sizeX, sizeZ),
            color = color,
            colorTwo = color
        };

        if (UnityData.IsInMainThread)
        {
            try
            {
                td.graphic = td.graphicData.Graphic;
                td.uiIcon = BaseContent.PlaceholderImage;
                td.uiIconColor = color;
            }
            catch
            {
                td.graphic = BaseContent.BadGraphic;
                td.uiIcon = BaseContent.BadTex;
            }
        }

        return td;
    }

    private static PawnKindDef BuildSurrogatePawnKindDef(SurrogateDefEntry entry)
    {
        var raceDef = DefDatabase<ThingDef>.GetNamedSilentFail(entry.RelatedDefName)
                      ?? ThingDefOf.Human;
        Color color = UnpackColor(entry.ColorRgba);
        if (color.a <= 0.01f) color = Color.white;

        var gd = new GraphicData
        {
            texPath = BaseContent.PlaceholderImagePath,
            graphicClass = typeof(Graphic_Single),
            drawSize = new Vector2(Math.Max(1, (int)entry.SizeX), Math.Max(1, (int)entry.SizeZ)),
            color = color
        };

        int stageCount = Math.Max(1, raceDef?.race?.lifeStageAges?.Count ?? 1);
        var lifeStages = new List<PawnKindLifeStage>(stageCount);
        for (int i = 0; i < stageCount; i++)
        {
            lifeStages.Add(new PawnKindLifeStage
            {
                bodyGraphicData = gd,
                silhouetteGraphicData = gd
            });
        }

        var pk = new PawnKindDef
        {
            defName = entry.DefName,
            label = entry.Label,
            race = raceDef,
            defaultFactionDef = FactionDefOf.OutlanderCivil,
            lifeStages = lifeStages,
            generated = true
        };
        return pk;
    }

    private static bool AddSurrogate<T>(T def, ushort preferredHostHash) where T : Def
    {
        def.ResolveDefNameHash();
        ushort chosen = AssignNonCollidingShortHash<T>(def.defName, preferredHostHash);
        def.shortHash = chosen;
        DefDatabase<T>.Add(def);

        lock (Gate)
        {
            if (!RegisteredByType.TryGetValue(typeof(T), out var list))
            {
                list = new List<Def>();
                RegisteredByType[typeof(T)] = list;
            }
            list.Add(def);
            SurrogateSet.Add(def);
        }
        return true;
    }

    private static ushort AssignNonCollidingShortHash<T>(string defName, ushort preferred) where T : Def
    {
        if (preferred != 0 && DefDatabase<T>.GetByShortHash(preferred) == null)
        {
            bool clash = false;
            var all = DefDatabase<T>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].shortHash == preferred) { clash = true; break; }
            }
            if (!clash) return preferred;
        }

        var used = new HashSet<ushort>();
        var existing = DefDatabase<T>.AllDefsListForReading;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].shortHash != 0) used.Add(existing[i].shortHash);
        }

        ushort candidate = (ushort)(GenText.StableStringHash("RimCoopSurrogate:" + defName) % 65535);
        while (candidate == 0 || used.Contains(candidate))
            candidate++;
        return candidate;
    }

    private static void RebuildShortHashDictionary(Type defType)
    {
        try
        {
            var dbType = typeof(DefDatabase<>).MakeGenericType(defType);
            var byShortHashField = dbType.GetField("defsByShortHash", BindingFlags.Static | BindingFlags.NonPublic);
            if (byShortHashField?.GetValue(null) is IDictionary dict)
                dict.Clear();
            dbType.GetMethod("InitializeShortHashDictionary", BindingFlags.Static | BindingFlags.Public)?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Mirror] Failed to rebuild shortHash dictionary for {defType.Name}: {ex.Message}");
        }
    }

    private static void RemoveDefsFromDatabase(Type defType, List<Def> defsToRemove)
    {
        if (defsToRemove.Count == 0) return;
        try
        {
            var dbType = typeof(DefDatabase<>).MakeGenericType(defType);
            var listObj = dbType.GetField("defsList", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IList;
            var byNameObj = dbType.GetField("defsByName", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            var byHashObj = dbType.GetField("defsByShortHash", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;

            for (int i = 0; i < defsToRemove.Count; i++)
            {
                var def = defsToRemove[i];
                byNameObj?.Remove(def.defName);
                listObj?.Remove(def);
                byHashObj?.Remove(def.shortHash);
            }

            dbType.GetMethod("SetIndices", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
            byHashObj?.Clear();
            dbType.GetMethod("InitializeShortHashDictionary", BindingFlags.Static | BindingFlags.Public)?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Mirror] Failed to clean surrogate Defs for {defType.Name}: {ex.Message}");
        }
    }

    private static Color UnpackColor(uint rgba)
    {
        float r = ((rgba >> 24) & 0xFF) / 255f;
        float g = ((rgba >> 16) & 0xFF) / 255f;
        float b = ((rgba >> 8) & 0xFF) / 255f;
        float a = (rgba & 0xFF) / 255f;
        return new Color(r, g, b, a);
    }
}
