using System.Reflection;
using RimStream.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Mirror;

/// <summary>
/// Builds Host-side lightweight Def metadata catalogs for Mirror Clients running with
/// missing/mismatched mods or DLCs, and emits incremental DefCatalogSync updates before
/// runtime spawns/refreshes/grid deltas reference any unseen missing-mod Def.
/// </summary>
public static class HostDefCatalogBuilder
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, HashSet<string>> SentCatalogKeysByPeer = new();
    private static readonly Dictionary<int, HashSet<string>> MissingPackagesByPeer = new();
    private static readonly Dictionary<Type, Action<HashSet<string>, HashSet<string>, HashSet<string>, List<string>>> OmittedCollectorCache = new();
    private static readonly MethodInfo? CollectOmittedMethod =
        typeof(HostDefCatalogBuilder).GetMethod(nameof(CollectOmitted), BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly HashSet<Type> SurrogateHandledDefTypes =
    [
        typeof(ThingDef),
        typeof(TerrainDef),
        typeof(FactionDef),
        typeof(HediffDef),
        typeof(ColorDef),
        typeof(RoofDef),
        typeof(WorldObjectDef),
        typeof(BiomeDef),
        typeof(PawnKindDef)
    ];

    public static void ClearPeer(int peerId)
    {
        lock (Gate)
        {
            SentCatalogKeysByPeer.Remove(peerId);
            MissingPackagesByPeer.Remove(peerId);
        }
    }

    public static void ResetAll()
    {
        lock (Gate)
        {
            SentCatalogKeysByPeer.Clear();
            MissingPackagesByPeer.Clear();
        }
    }

    public static DefCatalogPayload BuildInitialCatalogForPeer(AuthenticatedPeer peer, long hostEpoch)
    {
        ArgumentNullException.ThrowIfNull(peer);

        var missingPkgs = BuildMissingPackageSet(peer.Compatibility);
        var missingNames = new List<string>(peer.Compatibility.MissingOnClient.Count + peer.Compatibility.ContentMismatches.Count);
        for (int i = 0; i < peer.Compatibility.MissingOnClient.Count; i++)
        {
            var m = peer.Compatibility.MissingOnClient[i];
            missingNames.Add(string.IsNullOrWhiteSpace(m.Name) ? m.PackageId : m.Name);
        }
        for (int i = 0; i < peer.Compatibility.ContentMismatches.Count; i++)
        {
            missingNames.Add(peer.Compatibility.ContentMismatches[i]);
        }

        var entries = new List<SurrogateDefEntry>(256);
        var entryNames = new HashSet<string>(StringComparer.Ordinal);
        var sentKeys = new HashSet<string>(StringComparer.Ordinal);

        if (missingPkgs.Count > 0)
        {
            var missingThingNames = new HashSet<string>(StringComparer.Ordinal);
            var allThings = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < allThings.Count; i++)
            {
                var td = allThings[i];
                if (IsFromMissingPackage(td, missingPkgs))
                {
                    missingThingNames.Add(td.defName);
                }
            }

            // Catch runtime-generated implied Defs (Blueprint_*, Frame_*, Corpse_*, Meat_*, Leather_*)
            for (int i = 0; i < allThings.Count; i++)
            {
                var td = allThings[i];
                if (missingThingNames.Contains(td.defName) || IsImpliedThingFromMissing(td, missingPkgs, missingThingNames))
                {
                    if (entries.Count >= DefCatalogCodec.MaxEntries) break;
                    var entry = ToThingEntry(td);
                    entries.Add(entry);
                    entryNames.Add(td.defName);
                    sentKeys.Add(KeyOf(SurrogateDefKind.Thing, td.defName));
                }
            }

            CollectKind<TerrainDef>(SurrogateDefKind.Terrain, missingPkgs, entries, entryNames, sentKeys, ToTerrainEntry);
            CollectKind<FactionDef>(SurrogateDefKind.Faction, missingPkgs, entries, entryNames, sentKeys, ToFactionEntry);
            CollectKind<HediffDef>(SurrogateDefKind.Hediff, missingPkgs, entries, entryNames, sentKeys, ToHediffEntry);
            CollectKind<ColorDef>(SurrogateDefKind.Color, missingPkgs, entries, entryNames, sentKeys, ToColorEntry);
            CollectKind<RoofDef>(SurrogateDefKind.Roof, missingPkgs, entries, entryNames, sentKeys, ToRoofEntry);
            CollectKind<WorldObjectDef>(SurrogateDefKind.WorldObject, missingPkgs, entries, entryNames, sentKeys, ToWorldObjectEntry);
            CollectKind<BiomeDef>(SurrogateDefKind.Biome, missingPkgs, entries, entryNames, sentKeys, ToBiomeEntry);

            var allPawnKinds = DefDatabase<PawnKindDef>.AllDefsListForReading;
            for (int i = 0; i < allPawnKinds.Count; i++)
            {
                if (entries.Count >= DefCatalogCodec.MaxEntries) break;
                var pk = allPawnKinds[i];
                if (IsFromMissingPackage(pk, missingPkgs) || (pk.race != null && missingThingNames.Contains(pk.race.defName)))
                {
                    entries.Add(ToPawnKindEntry(pk));
                    entryNames.Add(pk.defName);
                    sentKeys.Add(KeyOf(SurrogateDefKind.PawnKind, pk.defName));
                }
            }
        }

        // Always send full grid shortHash -> defName mapping table for asymmetric clients so shortHash collisions never mis-map
        var gridHashes = new List<GridHashMapping>(512);
        AppendGridHashes(gridHashes, SurrogateDefKind.Terrain, DefDatabase<TerrainDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.Roof, DefDatabase<RoofDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.Color, DefDatabase<ColorDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.Biome, DefDatabase<BiomeDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.Road, DefDatabase<RoadDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.River, DefDatabase<RiverDef>.AllDefsListForReading);
        AppendGridHashes(gridHashes, SurrogateDefKind.TileMutator, DefDatabase<TileMutatorDef>.AllDefsListForReading);
        var things = DefDatabase<ThingDef>.AllDefsListForReading;
        var seenThingGridHashes = new HashSet<ushort>();
        for (int i = 0; i < things.Count && gridHashes.Count < DefCatalogCodec.MaxGridHashes; i++)
        {
            var td = things[i];
            if ((td.saveCompressible || td.deepCommonality > 0f) && td.shortHash != 0 && seenThingGridHashes.Add(td.shortHash))
            {
                gridHashes.Add(new GridHashMapping(SurrogateDefKind.Thing, td.shortHash, td.defName));
            }
        }

        // Collect all non-surrogate DefNames dynamically across every DefDatabase (Vanilla, DLC & modded custom Defs)
        var omitted = new List<string>(256);
        var hostAncestry = new List<ClassAncestryEntry>(128);
        if (missingPkgs.Count > 0)
        {
            var omittedSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var defType in GenDefDatabase.AllDefTypesWithDatabases())
            {
                if (omitted.Count >= DefCatalogCodec.MaxOmittedNames) break;
                if (defType == null || !typeof(Def).IsAssignableFrom(defType) || SurrogateHandledDefTypes.Contains(defType))
                    continue;
                GetCollectOmittedDelegate(defType)?.Invoke(missingPkgs, entryNames, omittedSet, omitted);
            }

            BuildHostClassAncestry(missingPkgs, hostAncestry);
        }

        lock (Gate)
        {
            SentCatalogKeysByPeer[peer.PeerId] = sentKeys;
            MissingPackagesByPeer[peer.PeerId] = missingPkgs;
        }

        return new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: true,
            missingNames.AsReadOnly(),
            entries.AsReadOnly(),
            omitted.AsReadOnly(),
            gridHashes.AsReadOnly(),
            hostAncestry.AsReadOnly());
    }

    public static bool TryBuildIncrementalForThing(AuthenticatedPeer peer, Thing thing, long hostEpoch, out DefCatalogPayload? payload)
    {
        payload = null;
        if (peer == null || thing == null || peer.Compatibility.IsExactMatch) return false;

        List<SurrogateDefEntry>? deltaEntries = null;
        lock (Gate)
        {
            if (!MissingPackagesByPeer.TryGetValue(peer.PeerId, out var missingPkgs) || missingPkgs.Count == 0)
                return false;
            if (!SentCatalogKeysByPeer.TryGetValue(peer.PeerId, out var sent))
            {
                sent = new HashSet<string>(StringComparer.Ordinal);
                SentCatalogKeysByPeer[peer.PeerId] = sent;
            }

            void ConsiderThingDef(ThingDef? td)
            {
                if (td == null) return;
                string key = KeyOf(SurrogateDefKind.Thing, td.defName);
                if (sent.Contains(key)) return;
                bool missing = IsFromMissingPackage(td, missingPkgs) ||
                               (td.entityDefToBuild != null && IsFromMissingPackage(td.entityDefToBuild, missingPkgs)) ||
                               (td.ingestible?.sourceDef != null && IsFromMissingPackage(td.ingestible.sourceDef, missingPkgs));
                if (!missing) return;
                sent.Add(key);
                deltaEntries ??= new List<SurrogateDefEntry>(4);
                deltaEntries.Add(ToThingEntry(td));
            }

            var visitedThings = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
            var visitedHolders = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);

            void ConsiderDefFromThing(Thing? t)
            {
                if (t == null || !visitedThings.Add(t)) return;
                ConsiderThingDef(t.def);
                ConsiderThingDef(t.Stuff);

                if (t is Pawn pawn)
                {
                    if (pawn.kindDef != null)
                    {
                        string pkKey = KeyOf(SurrogateDefKind.PawnKind, pawn.kindDef.defName);
                        if (!sent.Contains(pkKey) &&
                            (IsFromMissingPackage(pawn.kindDef, missingPkgs) || (pawn.kindDef.race != null && IsFromMissingPackage(pawn.kindDef.race, missingPkgs))))
                        {
                            sent.Add(pkKey);
                            deltaEntries ??= new List<SurrogateDefEntry>(4);
                            deltaEntries.Add(ToPawnKindEntry(pawn.kindDef));
                        }
                    }
                    if (pawn.Faction?.def != null)
                    {
                        string fKey = KeyOf(SurrogateDefKind.Faction, pawn.Faction.def.defName);
                        if (!sent.Contains(fKey) && IsFromMissingPackage(pawn.Faction.def, missingPkgs))
                        {
                            sent.Add(fKey);
                            deltaEntries ??= new List<SurrogateDefEntry>(4);
                            deltaEntries.Add(ToFactionEntry(pawn.Faction.def));
                        }
                    }
                    var hediffs = pawn.health?.hediffSet?.hediffs;
                    if (hediffs != null)
                    {
                        for (int i = 0; i < hediffs.Count; i++)
                        {
                            var hd = hediffs[i]?.def;
                            if (hd == null) continue;
                            string hKey = KeyOf(SurrogateDefKind.Hediff, hd.defName);
                            if (!sent.Contains(hKey) && IsFromMissingPackage(hd, missingPkgs))
                            {
                                sent.Add(hKey);
                                deltaEntries ??= new List<SurrogateDefEntry>(4);
                                deltaEntries.Add(ToHediffEntry(hd));
                            }
                        }
                    }
                }

                if (t is IThingHolder holder)
                    WalkHolder(holder);

                if (t is ThingWithComps twc && twc.AllComps != null)
                {
                    var comps = twc.AllComps;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (comps[i] is IThingHolder compHolder)
                            WalkHolder(compHolder);
                    }
                }
            }

            void WalkHolder(IThingHolder holder)
            {
                if (!visitedHolders.Add(holder)) return;
                var held = holder.GetDirectlyHeldThings();
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                        ConsiderDefFromThing(held[i]);
                }

                var childHolders = new List<IThingHolder>();
                holder.GetChildHolders(childHolders);
                for (int i = 0; i < childHolders.Count; i++)
                {
                    if (childHolders[i] != null)
                        WalkHolder(childHolders[i]);
                }
            }

            ConsiderDefFromThing(thing);
        }

        if (deltaEntries == null || deltaEntries.Count == 0) return false;
        payload = new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: false,
            Array.Empty<string>(),
            deltaEntries.AsReadOnly(),
            Array.Empty<string>(),
            Array.Empty<GridHashMapping>());
        return true;
    }

    public static bool TryBuildIncrementalForGridChanges(
        AuthenticatedPeer peer,
        IReadOnlyList<Sync.GridDeltaEntry> changes,
        long hostEpoch,
        out DefCatalogPayload? payload)
    {
        payload = null;
        if (peer == null || changes == null || changes.Count == 0 || peer.Compatibility.IsExactMatch) return false;

        List<SurrogateDefEntry>? deltaEntries = null;
        lock (Gate)
        {
            if (!MissingPackagesByPeer.TryGetValue(peer.PeerId, out var missingPkgs) || missingPkgs.Count == 0)
                return false;
            if (!SentCatalogKeysByPeer.TryGetValue(peer.PeerId, out var sent))
            {
                sent = new HashSet<string>(StringComparer.Ordinal);
                SentCatalogKeysByPeer[peer.PeerId] = sent;
            }

            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                if (string.IsNullOrEmpty(c.DefName)) continue;

                if (c.Kind is Sync.GridDeltaKind.Terrain or Sync.GridDeltaKind.Foundation)
                {
                    string key = KeyOf(SurrogateDefKind.Terrain, c.DefName);
                    if (!sent.Contains(key))
                    {
                        var tDef = DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                        if (tDef != null && IsFromMissingPackage(tDef, missingPkgs))
                        {
                            sent.Add(key);
                            deltaEntries ??= new List<SurrogateDefEntry>(2);
                            deltaEntries.Add(ToTerrainEntry(tDef));
                        }
                    }
                }
                else if (c.Kind == Sync.GridDeltaKind.Roof)
                {
                    string key = KeyOf(SurrogateDefKind.Roof, c.DefName);
                    if (!sent.Contains(key))
                    {
                        var rDef = DefDatabase<RoofDef>.GetNamedSilentFail(c.DefName);
                        if (rDef != null && IsFromMissingPackage(rDef, missingPkgs))
                        {
                            sent.Add(key);
                            deltaEntries ??= new List<SurrogateDefEntry>(2);
                            deltaEntries.Add(ToRoofEntry(rDef));
                        }
                    }
                }
            }
        }

        if (deltaEntries == null || deltaEntries.Count == 0) return false;
        payload = new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: false,
            Array.Empty<string>(),
            deltaEntries.AsReadOnly(),
            Array.Empty<string>(),
            Array.Empty<GridHashMapping>());
        return true;
    }

    private static HashSet<string> BuildMissingPackageSet(ModCompatibilityReport compat)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < compat.MissingOnClient.Count; i++)
        {
            string pkg = compat.MissingOnClient[i].NormalizedPackageId;
            if (!string.IsNullOrEmpty(pkg)) set.Add(pkg);
        }
        for (int i = 0; i < compat.ContentMismatches.Count; i++)
        {
            string pkg = (compat.ContentMismatches[i] ?? string.Empty).Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(pkg)) set.Add(pkg);
        }
        return set;
    }

    private static bool IsFromMissingPackage(Def? def, HashSet<string> missingPkgs)
    {
        string? pkg = def?.modContentPack?.PackageId;
        return !string.IsNullOrEmpty(pkg) && missingPkgs.Contains(pkg.Trim().ToLowerInvariant());
    }

    private static bool IsImpliedThingFromMissing(ThingDef td, HashSet<string> missingPkgs, HashSet<string> missingThingNames)
    {
        if (td.entityDefToBuild != null)
        {
            if (IsFromMissingPackage(td.entityDefToBuild, missingPkgs) ||
                missingThingNames.Contains(td.entityDefToBuild.defName))
                return true;
        }
        if (td.ingestible?.sourceDef != null)
        {
            if (IsFromMissingPackage(td.ingestible.sourceDef, missingPkgs) ||
                missingThingNames.Contains(td.ingestible.sourceDef.defName))
                return true;
        }
        if (td.race != null)
        {
            if ((td.race.corpseDef != null && missingThingNames.Contains(td.race.corpseDef.defName)) ||
                (td.race.meatDef != null && missingThingNames.Contains(td.race.meatDef.defName)) ||
                (td.race.leatherDef != null && missingThingNames.Contains(td.race.leatherDef.defName)))
            {
                return true;
            }
        }

        ReadOnlySpan<string> prefixes =
        [
            "Corpse_",
            "UnnaturalCorpse_",
            "Meat_",
            "Leather_",
            "Techprint_",
            "Blueprint_Install_",
            "Blueprint_",
            "Frame_"
        ];
        for (int i = 0; i < prefixes.Length; i++)
        {
            string p = prefixes[i];
            if (td.defName.StartsWith(p, StringComparison.Ordinal) &&
                missingThingNames.Contains(td.defName[p.Length..]))
            {
                return true;
            }
        }
        return false;
    }

    private static Action<HashSet<string>, HashSet<string>, HashSet<string>, List<string>>? GetCollectOmittedDelegate(Type defType)
    {
        lock (Gate)
        {
            if (OmittedCollectorCache.TryGetValue(defType, out var cached))
                return cached;
        }
        if (CollectOmittedMethod == null) return null;

        try
        {
            var closed = CollectOmittedMethod.MakeGenericMethod(defType);
            var del = (Action<HashSet<string>, HashSet<string>, HashSet<string>, List<string>>)Delegate.CreateDelegate(
                typeof(Action<HashSet<string>, HashSet<string>, HashSet<string>, List<string>>),
                closed);
            lock (Gate) OmittedCollectorCache[defType] = del;
            return del;
        }
        catch
        {
            return null;
        }
    }

    private static void BuildHostClassAncestry(HashSet<string> missingPkgs, List<ClassAncestryEntry> output)
    {
        var seenTypes = new HashSet<Type>();
        var coreAsm = typeof(Thing).Assembly;
        var coreRmAsm = typeof(Building).Assembly;
        var streamAsm = typeof(HostDefCatalogBuilder).Assembly;

        void ConsiderType(Type? type)
        {
            if (type == null || type.Assembly == coreAsm || type.Assembly == coreRmAsm || type.Assembly == streamAsm)
                return;
            if (string.IsNullOrEmpty(type.FullName) || output.Count >= DefCatalogCodec.MaxClassAncestry || !seenTypes.Add(type))
                return;

            var ancestors = new List<string>(8);
            for (Type? cur = type.BaseType;
                 cur != null && cur != typeof(object) && ancestors.Count < DefCatalogCodec.MaxAncestorsPerClass;
                 cur = cur.BaseType)
            {
                if (!string.IsNullOrEmpty(cur.FullName))
                    ancestors.Add(cur.FullName);
            }
            if (ancestors.Count > 0)
                output.Add(new ClassAncestryEntry(type.FullName, ancestors.ToArray()));
        }

        var things = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < things.Count; i++)
        {
            if (IsFromMissingPackage(things[i], missingPkgs))
                ConsiderType(things[i].thingClass);
        }

        var worldObjs = DefDatabase<WorldObjectDef>.AllDefsListForReading;
        for (int i = 0; i < worldObjs.Count; i++)
        {
            if (IsFromMissingPackage(worldObjs[i], missingPkgs))
                ConsiderType(worldObjs[i].worldObjectClass);
        }

        var hediffs = DefDatabase<HediffDef>.AllDefsListForReading;
        for (int i = 0; i < hediffs.Count; i++)
        {
            if (IsFromMissingPackage(hediffs[i], missingPkgs))
                ConsiderType(hediffs[i].hediffClass);
        }

        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Thing))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Hediff))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(RimWorld.Planet.WorldObject))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Zone))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Bill))) ConsiderType(sub);
    }

    private static void CollectKind<T>(
        SurrogateDefKind kind,
        HashSet<string> missingPkgs,
        List<SurrogateDefEntry> entries,
        HashSet<string> entryNames,
        HashSet<string> sentKeys,
        Func<T, SurrogateDefEntry> map) where T : Def
    {
        var list = DefDatabase<T>.AllDefsListForReading;
        for (int i = 0; i < list.Count && entries.Count < DefCatalogCodec.MaxEntries; i++)
        {
            var def = list[i];
            if (!IsFromMissingPackage(def, missingPkgs)) continue;
            entries.Add(map(def));
            entryNames.Add(def.defName);
            sentKeys.Add(KeyOf(kind, def.defName));
        }
    }

    private static void CollectOmitted<T>(
        HashSet<string> missingPkgs,
        HashSet<string> entryNames,
        HashSet<string> omittedSet,
        List<string> omitted) where T : Def
    {
        var list = DefDatabase<T>.AllDefsListForReading;
        for (int i = 0; i < list.Count && omitted.Count < DefCatalogCodec.MaxOmittedNames; i++)
        {
            var def = list[i];
            if (!IsFromMissingPackage(def, missingPkgs)) continue;
            if (entryNames.Contains(def.defName)) continue;
            if (omittedSet.Add(def.defName))
                omitted.Add(def.defName);
        }
    }

    private static void AppendGridHashes<T>(List<GridHashMapping> target, SurrogateDefKind kind, List<T> defs) where T : Def
    {
        for (int i = 0; i < defs.Count && target.Count < DefCatalogCodec.MaxGridHashes; i++)
        {
            if (defs[i].shortHash != 0)
                target.Add(new GridHashMapping(kind, defs[i].shortHash, defs[i].defName));
        }
    }

    private static SurrogateDefEntry ToThingEntry(ThingDef td)
    {
        SurrogateThingFlags flags = SurrogateThingFlags.None;
        if (td.selectable) flags |= SurrogateThingFlags.Selectable;
        if (td.useHitPoints) flags |= SurrogateThingFlags.UseHitPoints;
        if (td.saveCompressible) flags |= SurrogateThingFlags.SaveCompressible;
        if (td.IsApparel) flags |= SurrogateThingFlags.IsApparel;
        if (td.IsWeapon) flags |= SurrogateThingFlags.IsWeapon;
        if (td.race?.Humanlike == true) flags |= SurrogateThingFlags.IsHumanlike;
        if (td.race?.Animal == true) flags |= SurrogateThingFlags.IsAnimal;
        if (td.race?.IsMechanoid == true) flags |= SurrogateThingFlags.IsMech;
        if (typeof(Pawn).IsAssignableFrom(td.thingClass) &&
            td.thingClass != typeof(Pawn) &&
            ((td.race?.Humanlike != true && td.race?.Animal != true && td.race?.IsMechanoid != true) ||
             td.thingClass?.FullName?.Contains("Vehicle", StringComparison.OrdinalIgnoreCase) == true))
            flags |= SurrogateThingFlags.IsVehicle;
        if (td.IsBlueprint || td.IsFrame) flags |= SurrogateThingFlags.IsBlueprintOrFrame;
        if (td.category == ThingCategory.Plant || td.plant != null) flags |= SurrogateThingFlags.IsPlant;
        if (td.category == ThingCategory.Filth || td.filth != null) flags |= SurrogateThingFlags.IsFilth;
        if (td.category == ThingCategory.Building || typeof(Building).IsAssignableFrom(td.thingClass)) flags |= SurrogateThingFlags.IsBuilding;
        if (td.IsCorpse) flags |= SurrogateThingFlags.IsCorpse;

        Color color = td.graphicData?.color ?? td.stuffProps?.color ?? td.uiIconColor;
        string related = td.entityDefToBuild?.defName
            ?? td.ingestible?.sourceDef?.defName
            ?? td.race?.AnyPawnKind?.defName
            ?? string.Empty;
        string label = string.IsNullOrWhiteSpace(td.label) ? td.defName : td.label;

        return new SurrogateDefEntry(
            SurrogateDefKind.Thing,
            td.defName,
            td.shortHash,
            label,
            (byte)td.category,
            (byte)Math.Clamp(td.size.x, 1, 32),
            (byte)Math.Clamp(td.size.z, 1, 32),
            (byte)td.passability,
            (byte)td.altitudeLayer,
            td.fillPercent,
            Math.Max(1, td.stackLimit),
            td.BaseMaxHitPoints,
            PackColor(color),
            (ushort)flags,
            related);
    }

    private static SurrogateDefEntry ToTerrainEntry(TerrainDef td)
    {
        SurrogateThingFlags flags = SurrogateThingFlags.None;
        if (td.IsWater) flags |= SurrogateThingFlags.IsWater;
        if (td.isFoundation) flags |= SurrogateThingFlags.IsFoundation;
        return new SurrogateDefEntry(
            SurrogateDefKind.Terrain,
            td.defName,
            td.shortHash,
            string.IsNullOrWhiteSpace(td.label) ? td.defName : td.label,
            0, 1, 1, (byte)td.passability, 0, 0f, 1, 0,
            PackColor(td.color),
            (ushort)flags,
            string.Empty);
    }

    private static SurrogateDefEntry ToPawnKindEntry(PawnKindDef pk)
    {
        Color color = pk.lifeStages is { Count: > 0 } && pk.lifeStages[0]?.bodyGraphicData != null
            ? pk.lifeStages[0].bodyGraphicData.color
            : Color.white;
        SurrogateThingFlags flags = SurrogateThingFlags.Selectable;
        if (pk.race?.race?.Humanlike == true) flags |= SurrogateThingFlags.IsHumanlike;
        if (pk.race?.race?.Animal == true) flags |= SurrogateThingFlags.IsAnimal;
        if (pk.race?.race?.IsMechanoid == true) flags |= SurrogateThingFlags.IsMech;
        byte sizeX = (byte)Math.Clamp(pk.race?.size.x ?? 1, 1, 32);
        byte sizeZ = (byte)Math.Clamp(pk.race?.size.z ?? 1, 1, 32);
        return new SurrogateDefEntry(
            SurrogateDefKind.PawnKind,
            pk.defName,
            pk.shortHash,
            string.IsNullOrWhiteSpace(pk.label) ? pk.defName : pk.label,
            0, sizeX, sizeZ, 0, 0, 0f, 1, 0,
            PackColor(color),
            (ushort)flags,
            pk.race?.defName ?? string.Empty);
    }

    private static SurrogateDefEntry ToFactionEntry(FactionDef fd)
    {
        Color color = fd.colorSpectrum is { Count: > 0 } ? fd.colorSpectrum[0] : Color.white;
        SurrogateThingFlags flags = fd.humanlikeFaction ? SurrogateThingFlags.IsHumanlike : SurrogateThingFlags.None;
        if (!fd.hidden) flags |= SurrogateThingFlags.Selectable;
        return new SurrogateDefEntry(
            SurrogateDefKind.Faction,
            fd.defName,
            fd.shortHash,
            string.IsNullOrWhiteSpace(fd.label) ? fd.defName : fd.label,
            (byte)fd.techLevel, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(color),
            (ushort)flags,
            fd.basicMemberKind?.defName ?? string.Empty);
    }

    private static SurrogateDefEntry ToHediffEntry(HediffDef hd)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.Hediff,
            hd.defName,
            hd.shortHash,
            string.IsNullOrWhiteSpace(hd.label) ? hd.defName : hd.label,
            (byte)(hd.isBad ? 1 : 0),
            1, 1, 0, 0, 0f, 1, 0,
            PackColor(hd.defaultLabelColor),
            0,
            string.Empty);
    }

    private static SurrogateDefEntry ToColorEntry(ColorDef cd)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.Color,
            cd.defName,
            cd.shortHash,
            string.IsNullOrWhiteSpace(cd.label) ? cd.defName : cd.label,
            (byte)cd.colorType, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(cd.color),
            0,
            string.Empty);
    }

    private static SurrogateDefEntry ToRoofEntry(RoofDef rd)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.Roof,
            rd.defName,
            rd.shortHash,
            string.IsNullOrWhiteSpace(rd.label) ? rd.defName : rd.label,
            (byte)(rd.isThickRoof ? 1 : 0),
            1, 1, 0, 0, 0f, 1, 0,
            PackColor(Color.gray),
            (ushort)(rd.isNatural ? 1 : 0),
            string.Empty);
    }

    private static SurrogateDefEntry ToWorldObjectEntry(WorldObjectDef wd)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.WorldObject,
            wd.defName,
            wd.shortHash,
            string.IsNullOrWhiteSpace(wd.label) ? wd.defName : wd.label,
            0, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(wd.expandingIconColor ?? Color.white),
            (ushort)(wd.canHaveMap ? SurrogateThingFlags.IsBuilding : SurrogateThingFlags.None),
            string.Empty);
    }

    private static SurrogateDefEntry ToBiomeEntry(BiomeDef bd)
    {
        byte cat = bd.isWaterBiome
            ? (byte)1
            : (bd.inVacuum || (bd.constantOutdoorTemperature.HasValue && bd.constantOutdoorTemperature.Value < -15f))
                ? (byte)2
                : (byte)0;
        return new SurrogateDefEntry(
            SurrogateDefKind.Biome,
            bd.defName,
            bd.shortHash,
            string.IsNullOrWhiteSpace(bd.label) ? bd.defName : bd.label,
            cat, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(Color.white),
            0,
            string.Empty);
    }

    private static uint PackColor(Color c)
    {
        byte r = (byte)Math.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
        byte g = (byte)Math.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
        byte b = (byte)Math.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
        byte a = (byte)Math.Clamp(Mathf.RoundToInt(c.a * 255f), 0, 255);
        return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
    }

    private static string KeyOf(SurrogateDefKind kind, string defName) => $"{(byte)kind}:{defName}";
}
