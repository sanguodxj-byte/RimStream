using System.Reflection;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Mirror;

public sealed record PreparedCatalogBatch(
    int PeerId,
    long HostEpoch,
    DefCatalogPayload Payload,
    IReadOnlyList<string> KeysToCommit,
    bool IsInitialSnapshot);

/// <summary>
/// Builds Host-side lightweight Def metadata catalogs for Mirror Clients running with
/// missing/mismatched mods or DLCs, separating Prepare / Enqueue / Commit (T4-04) and recording
/// exact source package identity, degradation reason, catalog truncation, and vanilla Def extensions (T4-01).
/// </summary>
public static class HostDefCatalogBuilder
{
    private readonly record struct PackageRule(string PackageId, string DisplayName, DefDegradationReason Reason);

    private static readonly object Gate = new();
    private static readonly Dictionary<int, HashSet<string>> SentCatalogKeysByPeer = new();
    private static readonly Dictionary<int, Dictionary<string, PackageRule>> AffectedPackagesByPeer = new();
    private static readonly Dictionary<Assembly, (string PackageId, string DisplayName)> AssemblyPackageCache = new();
    private static bool _assemblyCachePopulated;

    private static readonly Dictionary<Type, Action<Dictionary<string, PackageRule>, HashSet<string>, HashSet<string>, List<string>, List<OmittedDefRecord>, StrongBoxTruncation>> OmittedCollectorCache = new();
    private static readonly MethodInfo? CollectOmittedMethod =
        typeof(HostDefCatalogBuilder).GetMethod(nameof(CollectOmitted), BindingFlags.Static | BindingFlags.NonPublic);

    private sealed class StrongBoxTruncation
    {
        public CatalogTruncationFlags Flags;
    }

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
            AffectedPackagesByPeer.Remove(peerId);
        }
        MirrorCompatibilityRegistry.ClearHostPeer(peerId);
    }

    public static void ResetAll()
    {
        lock (Gate)
        {
            SentCatalogKeysByPeer.Clear();
            AffectedPackagesByPeer.Clear();
            AssemblyPackageCache.Clear();
            _assemblyCachePopulated = false;
        }
        MirrorCompatibilityRegistry.ClearAllHostState();
    }

    public static bool TryResolveModPackageForAssembly(Assembly? assembly, out string packageId, out string displayName)
    {
        packageId = string.Empty;
        displayName = string.Empty;
        if (assembly == null ||
            assembly == typeof(Thing).Assembly ||
            assembly == typeof(Building).Assembly ||
            assembly == typeof(HostDefCatalogBuilder).Assembly)
        {
            return false;
        }

        lock (Gate)
        {
            if (!_assemblyCachePopulated)
                PopulateAssemblyPackageCacheLocked();
            if (AssemblyPackageCache.TryGetValue(assembly, out var hit))
            {
                packageId = hit.PackageId;
                displayName = hit.DisplayName;
                return true;
            }
        }
        return false;
    }

    private static void PopulateAssemblyPackageCacheLocked()
    {
        _assemblyCachePopulated = true;
        var running = LoadedModManager.RunningModsListForReading;
        if (running == null) return;
        for (int i = 0; i < running.Count; i++)
        {
            var pack = running[i];
            if (pack == null || string.IsNullOrWhiteSpace(pack.PackageId)) continue;
            string normPkg = pack.PackageId.Trim().ToLowerInvariant();
            string disp = string.IsNullOrWhiteSpace(pack.Name) ? pack.PackageId.Trim() : pack.Name.Trim();
            var asms = pack.assemblies?.loadedAssemblies;
            if (asms == null) continue;
            for (int j = 0; j < asms.Count; j++)
            {
                if (asms[j] != null)
                    AssemblyPackageCache[asms[j]] = (normPkg, disp);
            }
        }
    }

    /// <summary>
    /// T4-04 Step 1 (Prepare): Builds the initial catalog and registers Host compatibility rules for <paramref name="peer"/>
    /// WITHOUT marking keys as sent until <see cref="CommitPreparedCatalog"/> is called after enqueue succeeds.
    /// </summary>
    public static PreparedCatalogBatch PrepareInitialCatalogForPeer(AuthenticatedPeer peer, long hostEpoch)
    {
        ArgumentNullException.ThrowIfNull(peer);

        var rules = BuildAffectedPackageMap(
            peer.Compatibility,
            out var missingModNames,
            out var versionMismatchNames,
            out var missingPairs,
            out var mismatchPairs,
            out bool orderOnlyDiff);

        MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(
            peer.PeerId,
            hostEpoch,
            peer.Compatibility.IsExactMatch,
            orderOnlyDiff,
            missingPairs,
            mismatchPairs);

        var entries = new List<SurrogateDefEntry>(256);
        var entryNames = new HashSet<string>(StringComparer.Ordinal);
        var keysToCommit = new List<string>(256);
        var keysSeen = new HashSet<string>(StringComparer.Ordinal);
        var truncBox = new StrongBoxTruncation();

        if (rules.Count > 0)
        {
            var affectedThingRules = new Dictionary<string, PackageRule>(StringComparer.Ordinal);
            var allThings = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < allThings.Count; i++)
            {
                var td = allThings[i];
                if (TryGetPackageRule(td, rules, out var rule))
                    affectedThingRules[td.defName] = rule;
            }

            // Catch runtime-generated implied Defs (Blueprint_*, Frame_*, Corpse_*, Meat_*, Leather_*)
            for (int i = 0; i < allThings.Count; i++)
            {
                var td = allThings[i];
                if (!affectedThingRules.TryGetValue(td.defName, out var rule) &&
                    !TryGetImpliedThingRule(td, rules, affectedThingRules, out rule))
                {
                    continue;
                }

                if (entries.Count >= DefCatalogCodec.MaxEntries)
                {
                    truncBox.Flags |= CatalogTruncationFlags.EntriesTruncated;
                    break;
                }

                entries.Add(ToThingEntry(td, rule));
                entryNames.Add(td.defName);
                string key = KeyOf(SurrogateDefKind.Thing, td.defName);
                if (keysSeen.Add(key))
                    keysToCommit.Add(key);
            }

            CollectKind<TerrainDef>(SurrogateDefKind.Terrain, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToTerrainEntry);
            CollectKind<FactionDef>(SurrogateDefKind.Faction, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToFactionEntry);
            CollectKind<HediffDef>(SurrogateDefKind.Hediff, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToHediffEntry);
            CollectKind<ColorDef>(SurrogateDefKind.Color, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToColorEntry);
            CollectKind<RoofDef>(SurrogateDefKind.Roof, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToRoofEntry);
            CollectKind<WorldObjectDef>(SurrogateDefKind.WorldObject, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToWorldObjectEntry);
            CollectKind<BiomeDef>(SurrogateDefKind.Biome, rules, entries, entryNames, keysSeen, keysToCommit, truncBox, ToBiomeEntry);

            var allPawnKinds = DefDatabase<PawnKindDef>.AllDefsListForReading;
            for (int i = 0; i < allPawnKinds.Count; i++)
            {
                var pk = allPawnKinds[i];
                if (!TryGetPackageRule(pk, rules, out var pkRule) &&
                    !(pk.race != null && affectedThingRules.TryGetValue(pk.race.defName, out pkRule)))
                {
                    continue;
                }

                if (entries.Count >= DefCatalogCodec.MaxEntries)
                {
                    truncBox.Flags |= CatalogTruncationFlags.EntriesTruncated;
                    break;
                }

                entries.Add(ToPawnKindEntry(pk, pkRule));
                entryNames.Add(pk.defName);
                string key = KeyOf(SurrogateDefKind.PawnKind, pk.defName);
                if (keysSeen.Add(key))
                    keysToCommit.Add(key);
            }
        }

        // Always send full grid shortHash -> defName mapping table for asymmetric/reordered clients so shortHash collisions never mis-map
        var gridHashes = new List<GridHashMapping>(512);
        AppendGridHashes(gridHashes, SurrogateDefKind.Terrain, DefDatabase<TerrainDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.Roof, DefDatabase<RoofDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.Color, DefDatabase<ColorDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.Biome, DefDatabase<BiomeDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.Road, DefDatabase<RoadDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.River, DefDatabase<RiverDef>.AllDefsListForReading, truncBox);
        AppendGridHashes(gridHashes, SurrogateDefKind.TileMutator, DefDatabase<TileMutatorDef>.AllDefsListForReading, truncBox);
        var things = DefDatabase<ThingDef>.AllDefsListForReading;
        var seenThingGridHashes = new HashSet<ushort>();
        for (int i = 0; i < things.Count; i++)
        {
            var td = things[i];
            if ((td.saveCompressible || td.deepCommonality > 0f) && td.shortHash != 0 && seenThingGridHashes.Add(td.shortHash))
            {
                if (gridHashes.Count >= DefCatalogCodec.MaxGridHashes)
                {
                    truncBox.Flags |= CatalogTruncationFlags.GridHashesTruncated;
                    break;
                }
                gridHashes.Add(new GridHashMapping(SurrogateDefKind.Thing, td.shortHash, td.defName));
            }
        }

        var omitted = new List<string>(256);
        var omittedRecords = new List<OmittedDefRecord>(256);
        var hostAncestry = new List<ClassAncestryEntry>(128);
        var affectedExtensions = new List<AffectedDefExtensionRecord>(64);

        if (rules.Count > 0)
        {
            var omittedSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var defType in GenDefDatabase.AllDefTypesWithDatabases())
            {
                if (defType == null || !typeof(Def).IsAssignableFrom(defType) || SurrogateHandledDefTypes.Contains(defType))
                    continue;
                if (omitted.Count >= DefCatalogCodec.MaxOmittedNames)
                {
                    truncBox.Flags |= CatalogTruncationFlags.OmittedTruncated;
                    break;
                }
                GetCollectOmittedDelegate(defType)?.Invoke(rules, entryNames, omittedSet, omitted, omittedRecords, truncBox);
            }

            BuildHostClassAncestry(rules, hostAncestry, truncBox);
            CollectAffectedVanillaDefExtensions(rules, entryNames, affectedExtensions, truncBox);
        }

        lock (Gate)
        {
            // T4-04: Reset peer's sent set so uncommitted initial keys remain retryable until CommitPreparedCatalog runs.
            SentCatalogKeysByPeer[peer.PeerId] = new HashSet<string>(StringComparer.Ordinal);
            AffectedPackagesByPeer[peer.PeerId] = rules;
        }

        var payload = new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: true,
            missingModNames.AsReadOnly(),
            entries.AsReadOnly(),
            omitted.AsReadOnly(),
            gridHashes.AsReadOnly(),
            hostAncestry.AsReadOnly(),
            omittedRecords.AsReadOnly(),
            affectedExtensions.AsReadOnly(),
            truncBox.Flags,
            versionMismatchNames.AsReadOnly());

        MirrorCompatibilityRegistry.RecordHostPeerCatalogMetadata(peer.PeerId, payload);
        return new PreparedCatalogBatch(peer.PeerId, hostEpoch, payload, keysToCommit.AsReadOnly(), IsInitialSnapshot: true);
    }

    public static void CommitPreparedCatalog(PreparedCatalogBatch? batch)
    {
        if (batch == null || batch.PeerId <= 0) return;
        lock (Gate)
        {
            if (!SentCatalogKeysByPeer.TryGetValue(batch.PeerId, out var sent))
            {
                sent = new HashSet<string>(StringComparer.Ordinal);
                SentCatalogKeysByPeer[batch.PeerId] = sent;
            }
            if (batch.IsInitialSnapshot)
                sent.Clear();
            for (int i = 0; i < batch.KeysToCommit.Count; i++)
                sent.Add(batch.KeysToCommit[i]);
        }
        MirrorCompatibilityRegistry.RecordHostPeerCatalogMetadata(batch.PeerId, batch.Payload);
    }

    // Legacy compatibility wrapper for callers not yet migrated to 3-step Prepare/Enqueue/Commit
    public static DefCatalogPayload BuildInitialCatalogForPeer(AuthenticatedPeer peer, long hostEpoch)
    {
        var batch = PrepareInitialCatalogForPeer(peer, hostEpoch);
        CommitPreparedCatalog(batch);
        return batch.Payload;
    }

    public static bool TryPrepareIncrementalForThing(
        AuthenticatedPeer peer,
        Thing thing,
        long hostEpoch,
        out PreparedCatalogBatch? batch)
    {
        batch = null;
        if (peer == null || thing == null || peer.Compatibility.IsExactMatch) return false;

        List<SurrogateDefEntry>? deltaEntries = null;
        List<string>? keysToCommit = null;
        HashSet<string>? stagedInBatch = null;

        lock (Gate)
        {
            if (!AffectedPackagesByPeer.TryGetValue(peer.PeerId, out var rules) || rules.Count == 0)
                return false;
            if (!SentCatalogKeysByPeer.TryGetValue(peer.PeerId, out var sent))
            {
                sent = new HashSet<string>(StringComparer.Ordinal);
                SentCatalogKeysByPeer[peer.PeerId] = sent;
            }

            bool AlreadyCovered(string key) =>
                sent.Contains(key) || (stagedInBatch != null && stagedInBatch.Contains(key));

            void StageEntry(string key, SurrogateDefEntry entry)
            {
                stagedInBatch ??= new HashSet<string>(StringComparer.Ordinal);
                stagedInBatch.Add(key);
                keysToCommit ??= new List<string>(4);
                keysToCommit.Add(key);
                deltaEntries ??= new List<SurrogateDefEntry>(4);
                deltaEntries.Add(entry);
            }

            void ConsiderThingDef(ThingDef? td)
            {
                if (td == null) return;
                string key = KeyOf(SurrogateDefKind.Thing, td.defName);
                if (AlreadyCovered(key)) return;
                if (!TryGetPackageRule(td, rules, out var rule) &&
                    !(td.entityDefToBuild != null && TryGetPackageRule(td.entityDefToBuild, rules, out rule)) &&
                    !(td.ingestible?.sourceDef != null && TryGetPackageRule(td.ingestible.sourceDef, rules, out rule)))
                {
                    return;
                }
                StageEntry(key, ToThingEntry(td, rule));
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
                        if (!AlreadyCovered(pkKey) &&
                            (TryGetPackageRule(pawn.kindDef, rules, out var pkRule) ||
                             (pawn.kindDef.race != null && TryGetPackageRule(pawn.kindDef.race, rules, out pkRule))))
                        {
                            StageEntry(pkKey, ToPawnKindEntry(pawn.kindDef, pkRule));
                        }
                    }
                    if (pawn.Faction?.def != null)
                    {
                        string fKey = KeyOf(SurrogateDefKind.Faction, pawn.Faction.def.defName);
                        if (!AlreadyCovered(fKey) && TryGetPackageRule(pawn.Faction.def, rules, out var fRule))
                            StageEntry(fKey, ToFactionEntry(pawn.Faction.def, fRule));
                    }
                    var hediffs = pawn.health?.hediffSet?.hediffs;
                    if (hediffs != null)
                    {
                        for (int i = 0; i < hediffs.Count; i++)
                        {
                            var hd = hediffs[i]?.def;
                            if (hd == null) continue;
                            string hKey = KeyOf(SurrogateDefKind.Hediff, hd.defName);
                            if (!AlreadyCovered(hKey) && TryGetPackageRule(hd, rules, out var hRule))
                                StageEntry(hKey, ToHediffEntry(hd, hRule));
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

        if (deltaEntries == null || deltaEntries.Count == 0 || keysToCommit == null)
            return false;

        var payload = new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: false,
            Array.Empty<string>(),
            deltaEntries.AsReadOnly(),
            Array.Empty<string>(),
            Array.Empty<GridHashMapping>());
        batch = new PreparedCatalogBatch(peer.PeerId, hostEpoch, payload, keysToCommit.AsReadOnly(), IsInitialSnapshot: false);
        return true;
    }

    public static bool TryBuildIncrementalForThing(AuthenticatedPeer peer, Thing thing, long hostEpoch, out DefCatalogPayload? payload)
    {
        payload = null;
        if (!TryPrepareIncrementalForThing(peer, thing, hostEpoch, out var batch) || batch == null)
            return false;
        CommitPreparedCatalog(batch);
        payload = batch.Payload;
        return true;
    }

    public static bool TryPrepareIncrementalForGridChanges(
        AuthenticatedPeer peer,
        IReadOnlyList<Sync.GridDeltaEntry> changes,
        long hostEpoch,
        out PreparedCatalogBatch? batch)
    {
        batch = null;
        if (peer == null || changes == null || changes.Count == 0 || peer.Compatibility.IsExactMatch)
            return false;

        List<SurrogateDefEntry>? deltaEntries = null;
        List<string>? keysToCommit = null;
        HashSet<string>? stagedInBatch = null;

        lock (Gate)
        {
            if (!AffectedPackagesByPeer.TryGetValue(peer.PeerId, out var rules) || rules.Count == 0)
                return false;
            if (!SentCatalogKeysByPeer.TryGetValue(peer.PeerId, out var sent))
            {
                sent = new HashSet<string>(StringComparer.Ordinal);
                SentCatalogKeysByPeer[peer.PeerId] = sent;
            }

            bool AlreadyCovered(string key) =>
                sent.Contains(key) || (stagedInBatch != null && stagedInBatch.Contains(key));

            void StageEntry(string key, SurrogateDefEntry entry)
            {
                stagedInBatch ??= new HashSet<string>(StringComparer.Ordinal);
                stagedInBatch.Add(key);
                keysToCommit ??= new List<string>(2);
                keysToCommit.Add(key);
                deltaEntries ??= new List<SurrogateDefEntry>(2);
                deltaEntries.Add(entry);
            }

            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                if (string.IsNullOrEmpty(c.DefName)) continue;

                if (c.Kind is Sync.GridDeltaKind.Terrain or Sync.GridDeltaKind.Foundation or Sync.GridDeltaKind.TempTerrain or Sync.GridDeltaKind.UnderTerrain)
                {
                    string key = KeyOf(SurrogateDefKind.Terrain, c.DefName);
                    if (!AlreadyCovered(key))
                    {
                        var tDef = DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                        if (tDef != null && TryGetPackageRule(tDef, rules, out var rule))
                            StageEntry(key, ToTerrainEntry(tDef, rule));
                    }
                }
                else if (c.Kind == Sync.GridDeltaKind.Roof)
                {
                    string key = KeyOf(SurrogateDefKind.Roof, c.DefName);
                    if (!AlreadyCovered(key))
                    {
                        var rDef = DefDatabase<RoofDef>.GetNamedSilentFail(c.DefName);
                        if (rDef != null && TryGetPackageRule(rDef, rules, out var rule))
                            StageEntry(key, ToRoofEntry(rDef, rule));
                    }
                }
                else if (c.Kind == Sync.GridDeltaKind.TerrainColor)
                {
                    string key = KeyOf(SurrogateDefKind.Color, c.DefName);
                    if (!AlreadyCovered(key))
                    {
                        var cDef = DefDatabase<ColorDef>.GetNamedSilentFail(c.DefName);
                        if (cDef != null && TryGetPackageRule(cDef, rules, out var rule))
                            StageEntry(key, ToColorEntry(cDef, rule));
                    }
                }
                else if (c.Kind == Sync.GridDeltaKind.DeepResource)
                {
                    string key = KeyOf(SurrogateDefKind.Thing, c.DefName);
                    if (!AlreadyCovered(key))
                    {
                        var thDef = DefDatabase<ThingDef>.GetNamedSilentFail(c.DefName);
                        if (thDef != null && TryGetPackageRule(thDef, rules, out var rule))
                            StageEntry(key, ToThingEntry(thDef, rule));
                    }
                }
            }
        }

        if (deltaEntries == null || deltaEntries.Count == 0 || keysToCommit == null)
            return false;

        var payload = new DefCatalogPayload(
            hostEpoch,
            IsFullSnapshotCatalog: false,
            Array.Empty<string>(),
            deltaEntries.AsReadOnly(),
            Array.Empty<string>(),
            Array.Empty<GridHashMapping>());
        batch = new PreparedCatalogBatch(peer.PeerId, hostEpoch, payload, keysToCommit.AsReadOnly(), IsInitialSnapshot: false);
        return true;
    }

    public static bool TryBuildIncrementalForGridChanges(
        AuthenticatedPeer peer,
        IReadOnlyList<Sync.GridDeltaEntry> changes,
        long hostEpoch,
        out DefCatalogPayload? payload)
    {
        payload = null;
        if (!TryPrepareIncrementalForGridChanges(peer, changes, hostEpoch, out var batch) || batch == null)
            return false;
        CommitPreparedCatalog(batch);
        payload = batch.Payload;
        return true;
    }

    public static bool TryBuildAuthorizedMarkerForPeer(
        int peerId,
        Thing? thing,
        ulong revision,
        PlaceholderMarkerReason reason,
        out PlaceholderMarkerWireEntry entry)
    {
        entry = default;
        if (peerId <= 0 || thing?.def == null || !thing.Spawned || thing.Map == null || thing.ParentHolder is not Map || thing.thingIDNumber <= 0)
            return false;

        // T4-06 privacy rule: never expose fogged or hidden positions to clients.
        var rect = thing.OccupiedRect();
        bool anyUnfogged = false;
        if (thing.Map.fogGrid != null)
        {
            foreach (var c in rect)
            {
                if (c.InBounds(thing.Map) && !thing.Map.fogGrid.IsFogged(c))
                {
                    anyUnfogged = true;
                    break;
                }
            }
        }
        else
        {
            anyUnfogged = true;
        }
        if (!anyUnfogged) return false;

        if (thing.Position.x < 0 || thing.Position.x > PlaceholderMarkerCodec.MaxCoordinate ||
            thing.Position.z < 0 || thing.Position.z > PlaceholderMarkerCodec.MaxCoordinate)
            return false;

        string pkgId = thing.def.modContentPack?.PackageId ?? string.Empty;
        string pkgName = MirrorCompatibilityRegistry.TryGetHostPackageDisplayName(peerId, pkgId, out string mappedName)
            ? mappedName
            : (thing.def.modContentPack?.Name ?? pkgId);

        entry = new PlaceholderMarkerWireEntry(
            PlaceholderMarkerOp.Upsert,
            thing.thingIDNumber,
            Math.Max(1UL, revision),
            (short)thing.Position.x,
            (short)thing.Position.z,
            (byte)(thing.Rotation.AsByte & 0x3),
            (byte)Math.Clamp(thing.def.size.x, 1, PlaceholderMarkerCodec.MaxFootprintSize),
            (byte)Math.Clamp(thing.def.size.z, 1, PlaceholderMarkerCodec.MaxFootprintSize),
            (byte)thing.def.category,
            reason == PlaceholderMarkerReason.None ? PlaceholderMarkerReason.MissingPackage : reason,
            thing.def.defName,
            string.IsNullOrWhiteSpace(thing.def.label) ? thing.def.defName : thing.def.label,
            pkgName ?? string.Empty);
        return true;
    }

    private static Dictionary<string, PackageRule> BuildAffectedPackageMap(
        ModCompatibilityReport compat,
        out List<string> missingModNames,
        out List<string> versionMismatchNames,
        out List<(string PackageId, string DisplayName)> missingPairs,
        out List<(string PackageId, string DisplayName)> mismatchPairs,
        out bool orderOnlyDiff)
    {
        var map = new Dictionary<string, PackageRule>(StringComparer.OrdinalIgnoreCase);
        missingModNames = new List<string>(compat.MissingOnClient.Count);
        versionMismatchNames = new List<string>(compat.ContentMismatches.Count);
        missingPairs = new List<(string, string)>(compat.MissingOnClient.Count);
        mismatchPairs = new List<(string, string)>(compat.ContentMismatches.Count);

        var runningByPkg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var running = LoadedModManager.RunningModsListForReading;
        if (running != null)
        {
            for (int i = 0; i < running.Count; i++)
            {
                var p = running[i];
                if (p != null && !string.IsNullOrWhiteSpace(p.PackageId))
                    runningByPkg[p.PackageId.Trim().ToLowerInvariant()] = string.IsNullOrWhiteSpace(p.Name) ? p.PackageId.Trim() : p.Name.Trim();
            }
        }

        for (int i = 0; i < compat.MissingOnClient.Count; i++)
        {
            var m = compat.MissingOnClient[i];
            string pkg = m.NormalizedPackageId;
            if (string.IsNullOrEmpty(pkg)) continue;
            string disp = !string.IsNullOrWhiteSpace(m.Name)
                ? m.Name.Trim()
                : (runningByPkg.TryGetValue(pkg, out var rName) ? rName : m.PackageId.Trim());
            map[pkg] = new PackageRule(pkg, disp, DefDegradationReason.MissingPackage);
            missingModNames.Add(disp);
            missingPairs.Add((pkg, disp));
        }

        for (int i = 0; i < compat.ContentMismatches.Count; i++)
        {
            string rawPkg = (compat.ContentMismatches[i] ?? string.Empty).Trim();
            string pkg = rawPkg.ToLowerInvariant();
            if (string.IsNullOrEmpty(pkg) || map.ContainsKey(pkg)) continue;
            string disp = runningByPkg.TryGetValue(pkg, out var rName) ? rName : rawPkg;
            map[pkg] = new PackageRule(pkg, disp, DefDegradationReason.VersionMismatch);
            versionMismatchNames.Add(disp);
            mismatchPairs.Add((pkg, disp));
        }

        orderOnlyDiff = !compat.IsExactMatch && map.Count == 0;
        return map;
    }

    private static bool TryGetPackageRule(Def? def, Dictionary<string, PackageRule> rules, out PackageRule rule)
    {
        rule = default;
        string? pkg = def?.modContentPack?.PackageId;
        if (string.IsNullOrWhiteSpace(pkg)) return false;
        return rules.TryGetValue(pkg.Trim().ToLowerInvariant(), out rule);
    }

    private static bool TryGetAssemblyRule(Assembly? asm, Dictionary<string, PackageRule> rules, out PackageRule rule)
    {
        rule = default;
        if (!TryResolveModPackageForAssembly(asm, out string pkgId, out _))
            return false;
        return rules.TryGetValue(pkgId, out rule);
    }

    private static bool TryGetImpliedThingRule(
        ThingDef td,
        Dictionary<string, PackageRule> rules,
        Dictionary<string, PackageRule> affectedThingRules,
        out PackageRule rule)
    {
        rule = default;
        if (td.entityDefToBuild != null)
        {
            if (TryGetPackageRule(td.entityDefToBuild, rules, out rule) ||
                affectedThingRules.TryGetValue(td.entityDefToBuild.defName, out rule))
                return true;
        }
        if (td.ingestible?.sourceDef != null)
        {
            if (TryGetPackageRule(td.ingestible.sourceDef, rules, out rule) ||
                affectedThingRules.TryGetValue(td.ingestible.sourceDef.defName, out rule))
                return true;
        }
        if (td.race != null)
        {
            if ((td.race.corpseDef != null && affectedThingRules.TryGetValue(td.race.corpseDef.defName, out rule)) ||
                (td.race.meatDef != null && affectedThingRules.TryGetValue(td.race.meatDef.defName, out rule)) ||
                (td.race.leatherDef != null && affectedThingRules.TryGetValue(td.race.leatherDef.defName, out rule)))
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
                affectedThingRules.TryGetValue(td.defName[p.Length..], out rule))
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectAffectedVanillaDefExtensions(
        Dictionary<string, PackageRule> rules,
        HashSet<string> affectedEntryNames,
        List<AffectedDefExtensionRecord> output,
        StrongBoxTruncation truncBox)
    {
        var allThings = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < allThings.Count; i++)
        {
            var td = allThings[i];
            if (td == null || affectedEntryNames.Contains(td.defName))
                continue;

            if (td.comps != null)
            {
                for (int c = 0; c < td.comps.Count; c++)
                {
                    var compClass = td.comps[c]?.compClass;
                    if (compClass != null && TryGetAssemblyRule(compClass.Assembly, rules, out var cRule))
                    {
                        if (!TryAppendExtension(output, new AffectedDefExtensionRecord(
                                "ThingDef", td.defName, MirrorDataDomain.CustomComps,
                                cRule.PackageId, cRule.DisplayName, $"Comp:{compClass.FullName}", cRule.Reason), truncBox))
                            return;
                    }
                }
            }

            if (td.inspectorTabs != null)
            {
                for (int t = 0; t < td.inspectorTabs.Count; t++)
                {
                    var tabType = td.inspectorTabs[t];
                    if (tabType != null && TryGetAssemblyRule(tabType.Assembly, rules, out var tRule))
                    {
                        if (!TryAppendExtension(output, new AffectedDefExtensionRecord(
                                "ThingDef", td.defName, MirrorDataDomain.InspectTabs,
                                tRule.PackageId, tRule.DisplayName, $"ITab:{tabType.FullName}", tRule.Reason), truncBox))
                            return;
                    }
                }
            }
        }

        var allRecipes = DefDatabase<RecipeDef>.AllDefsListForReading;
        var seenBenchRecipePairs = new HashSet<(string Bench, string Pkg)>();
        for (int i = 0; i < allRecipes.Count; i++)
        {
            var rec = allRecipes[i];
            if (rec == null) continue;
            if (!TryGetPackageRule(rec, rules, out var rRule) &&
                !TryGetAssemblyRule(rec.workerClass?.Assembly, rules, out rRule))
            {
                continue;
            }

            if (rec.recipeUsers != null)
            {
                for (int u = 0; u < rec.recipeUsers.Count; u++)
                {
                    var bench = rec.recipeUsers[u];
                    if (bench == null || affectedEntryNames.Contains(bench.defName)) continue;
                    if (!seenBenchRecipePairs.Add((bench.defName, rRule.PackageId))) continue;
                    if (!TryAppendExtension(output, new AffectedDefExtensionRecord(
                            "ThingDef", bench.defName, MirrorDataDomain.Bills,
                            rRule.PackageId, rRule.DisplayName, $"RecipeDef:{rec.defName}", rRule.Reason), truncBox))
                        return;
                }
            }
        }
    }

    private static bool TryAppendExtension(
        List<AffectedDefExtensionRecord> output,
        in AffectedDefExtensionRecord record,
        StrongBoxTruncation truncBox)
    {
        if (output.Count >= DefCatalogCodec.MaxAffectedExtensions)
        {
            truncBox.Flags |= CatalogTruncationFlags.ExtensionsTruncated;
            return false;
        }
        output.Add(record);
        return true;
    }

    private static Action<Dictionary<string, PackageRule>, HashSet<string>, HashSet<string>, List<string>, List<OmittedDefRecord>, StrongBoxTruncation>? GetCollectOmittedDelegate(Type defType)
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
            var del = (Action<Dictionary<string, PackageRule>, HashSet<string>, HashSet<string>, List<string>, List<OmittedDefRecord>, StrongBoxTruncation>)Delegate.CreateDelegate(
                typeof(Action<Dictionary<string, PackageRule>, HashSet<string>, HashSet<string>, List<string>, List<OmittedDefRecord>, StrongBoxTruncation>),
                closed);
            lock (Gate) OmittedCollectorCache[defType] = del;
            return del;
        }
        catch
        {
            return null;
        }
    }

    private static void BuildHostClassAncestry(
        Dictionary<string, PackageRule> rules,
        List<ClassAncestryEntry> output,
        StrongBoxTruncation truncBox)
    {
        var seenTypes = new HashSet<Type>();
        var coreAsm = typeof(Thing).Assembly;
        var coreRmAsm = typeof(Building).Assembly;
        var streamAsm = typeof(HostDefCatalogBuilder).Assembly;

        void ConsiderType(Type? type, PackageRule? fallbackRule = null)
        {
            if (type == null || type.Assembly == coreAsm || type.Assembly == coreRmAsm || type.Assembly == streamAsm)
                return;
            if (string.IsNullOrEmpty(type.FullName) || !seenTypes.Add(type))
                return;

            PackageRule rule;
            if (!TryGetAssemblyRule(type.Assembly, rules, out rule))
            {
                if (!fallbackRule.HasValue) return;
                rule = fallbackRule.Value;
            }

            if (output.Count >= DefCatalogCodec.MaxClassAncestry)
            {
                truncBox.Flags |= CatalogTruncationFlags.AncestryTruncated;
                return;
            }

            var ancestors = new List<string>(8);
            for (Type? cur = type.BaseType;
                 cur != null && cur != typeof(object) && ancestors.Count < DefCatalogCodec.MaxAncestorsPerClass;
                 cur = cur.BaseType)
            {
                if (!string.IsNullOrEmpty(cur.FullName))
                    ancestors.Add(cur.FullName);
            }
            if (ancestors.Count > 0)
                output.Add(new ClassAncestryEntry(type.FullName, ancestors.ToArray(), rule.PackageId, rule.Reason));
        }

        var things = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < things.Count; i++)
        {
            if (TryGetPackageRule(things[i], rules, out var r))
                ConsiderType(things[i].thingClass, r);
        }

        var worldObjs = DefDatabase<WorldObjectDef>.AllDefsListForReading;
        for (int i = 0; i < worldObjs.Count; i++)
        {
            if (TryGetPackageRule(worldObjs[i], rules, out var r))
                ConsiderType(worldObjs[i].worldObjectClass, r);
        }

        var hediffs = DefDatabase<HediffDef>.AllDefsListForReading;
        for (int i = 0; i < hediffs.Count; i++)
        {
            if (TryGetPackageRule(hediffs[i], rules, out var r))
                ConsiderType(hediffs[i].hediffClass, r);
        }

        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Thing))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Hediff))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(RimWorld.Planet.WorldObject))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Zone))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(Bill))) ConsiderType(sub);
        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(ThingComp))) ConsiderType(sub);
    }

    private static void CollectKind<T>(
        SurrogateDefKind kind,
        Dictionary<string, PackageRule> rules,
        List<SurrogateDefEntry> entries,
        HashSet<string> entryNames,
        HashSet<string> keysSeen,
        List<string> keysToCommit,
        StrongBoxTruncation truncBox,
        Func<T, PackageRule, SurrogateDefEntry> map) where T : Def
    {
        var list = DefDatabase<T>.AllDefsListForReading;
        for (int i = 0; i < list.Count; i++)
        {
            var def = list[i];
            if (!TryGetPackageRule(def, rules, out var rule)) continue;
            if (entries.Count >= DefCatalogCodec.MaxEntries)
            {
                truncBox.Flags |= CatalogTruncationFlags.EntriesTruncated;
                break;
            }
            entries.Add(map(def, rule));
            entryNames.Add(def.defName);
            string key = KeyOf(kind, def.defName);
            if (keysSeen.Add(key))
                keysToCommit.Add(key);
        }
    }

    private static void CollectOmitted<T>(
        Dictionary<string, PackageRule> rules,
        HashSet<string> entryNames,
        HashSet<string> omittedSet,
        List<string> omitted,
        List<OmittedDefRecord> omittedRecords,
        StrongBoxTruncation truncBox) where T : Def
    {
        string defTypeName = typeof(T).Name;
        var list = DefDatabase<T>.AllDefsListForReading;
        for (int i = 0; i < list.Count; i++)
        {
            var def = list[i];
            if (!TryGetPackageRule(def, rules, out var rule)) continue;
            if (entryNames.Contains(def.defName)) continue;
            if (omitted.Count >= DefCatalogCodec.MaxOmittedNames)
            {
                truncBox.Flags |= CatalogTruncationFlags.OmittedTruncated;
                break;
            }
            if (omittedSet.Add(def.defName))
                omitted.Add(def.defName);
            if (omittedRecords.Count < DefCatalogCodec.MaxOmittedNames)
            {
                omittedRecords.Add(new OmittedDefRecord(
                    rule.PackageId,
                    rule.DisplayName,
                    defTypeName,
                    def.defName,
                    string.IsNullOrWhiteSpace(def.label) ? def.defName : def.label,
                    rule.Reason));
            }
        }
    }

    private static void AppendGridHashes<T>(
        List<GridHashMapping> target,
        SurrogateDefKind kind,
        List<T> defs,
        StrongBoxTruncation truncBox) where T : Def
    {
        for (int i = 0; i < defs.Count; i++)
        {
            if (defs[i].shortHash == 0) continue;
            if (target.Count >= DefCatalogCodec.MaxGridHashes)
            {
                truncBox.Flags |= CatalogTruncationFlags.GridHashesTruncated;
                break;
            }
            target.Add(new GridHashMapping(kind, defs[i].shortHash, defs[i].defName));
        }
    }

    private static SurrogateDefEntry ToThingEntry(ThingDef td, PackageRule rule)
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
        if (IsVehicleLikePawnDef(td))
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
            SafeGetBaseMaxHitPoints(td),
            PackColor(color),
            (ushort)flags,
            related,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "ThingDef");
    }

    private static int SafeGetBaseMaxHitPoints(ThingDef td)
    {
        if (!td.useHitPoints) return 100;
        try
        {
            return Math.Clamp(td.BaseMaxHitPoints, 1, 1_000_000);
        }
        catch
        {
            return 100;
        }
    }

    private static SurrogateDefEntry ToTerrainEntry(TerrainDef td, PackageRule rule)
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
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "TerrainDef");
    }

    private static SurrogateDefEntry ToPawnKindEntry(PawnKindDef pk, PackageRule rule)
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
            pk.race?.defName ?? string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "PawnKindDef");
    }

    private static SurrogateDefEntry ToFactionEntry(FactionDef fd, PackageRule rule)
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
            fd.basicMemberKind?.defName ?? string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "FactionDef");
    }

    private static SurrogateDefEntry ToHediffEntry(HediffDef hd, PackageRule rule)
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
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "HediffDef");
    }

    private static SurrogateDefEntry ToColorEntry(ColorDef cd, PackageRule rule)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.Color,
            cd.defName,
            cd.shortHash,
            string.IsNullOrWhiteSpace(cd.label) ? cd.defName : cd.label,
            (byte)cd.colorType, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(cd.color),
            0,
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "ColorDef");
    }

    private static SurrogateDefEntry ToRoofEntry(RoofDef rd, PackageRule rule)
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
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "RoofDef");
    }

    private static SurrogateDefEntry ToWorldObjectEntry(WorldObjectDef wd, PackageRule rule)
    {
        return new SurrogateDefEntry(
            SurrogateDefKind.WorldObject,
            wd.defName,
            wd.shortHash,
            string.IsNullOrWhiteSpace(wd.label) ? wd.defName : wd.label,
            0, 1, 1, 0, 0, 0f, 1, 0,
            PackColor(wd.expandingIconColor ?? Color.white),
            (ushort)(wd.canHaveMap ? SurrogateThingFlags.IsBuilding : SurrogateThingFlags.None),
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "WorldObjectDef");
    }

    private static SurrogateDefEntry ToBiomeEntry(BiomeDef bd, PackageRule rule)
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
            string.Empty,
            rule.PackageId,
            rule.DisplayName,
            rule.Reason,
            "BiomeDef");
    }

    private static uint PackColor(Color c)
    {
        byte r = (byte)Math.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
        byte g = (byte)Math.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
        byte b = (byte)Math.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
        byte a = (byte)Math.Clamp(Mathf.RoundToInt(c.a * 255f), 0, 255);
        return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
    }

    internal static bool IsVehicleLikePawnDef(ThingDef? td)
    {
        if (td?.thingClass == null || !typeof(Pawn).IsAssignableFrom(td.thingClass) || td.thingClass == typeof(Pawn))
            return false;
        if (td.race?.Humanlike != true && td.race?.Animal != true && td.race?.IsMechanoid != true)
            return true;

        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic;
        for (Type? cur = td.thingClass; cur != null && cur != typeof(Pawn) && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.GetField("handlers", Flags | System.Reflection.BindingFlags.DeclaredOnly) != null ||
                cur.GetProperty("Handlers", Flags | System.Reflection.BindingFlags.DeclaredOnly) != null ||
                cur.GetProperty("VehicleDef", Flags | System.Reflection.BindingFlags.DeclaredOnly) != null)
            {
                return true;
            }
        }
        return false;
    }

    public static string KeyOf(SurrogateDefKind kind, string defName) => $"{(byte)kind}:{defName}";
}
