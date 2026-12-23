using System.Reflection;
using System.Text;
using System.Xml;
using RimCoop.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Sync;

// One Scribe pass for mutually referring roots. A visitor may reference a world
// parent and a party member who has not yet received a ThingSpawn packet.
internal sealed class WorldReferenceBatch : IExposable
{
    internal bool Ideos, Factions, FactionRelations, Battles, Relations, World;
    internal List<Pawn> Arrivals = new();
    internal List<Pawn> WorldPawnAdditions = new();
    internal List<int> WorldPawnRemovedIds = new();
    private bool _hasWorldPawnsAdded;
    private bool _hasWorldPawnsRemoved;
    private readonly List<Ideo> ideoAdditions = new();
    private readonly List<Faction> additions = new();
    private readonly List<(int FactionId, bool Defeated)> factionDefeatedStates = new();
    private readonly List<(int FactionId, string Name, Color Color)> factionPresentationUpdates = new();
    private readonly List<(int SrcId, int OtherId, int Goodwill, FactionRelationKind Kind)> factionRelationUpdates = new();
    private readonly List<Battle> battles = new();
    private readonly List<RelationshipRecord> records = new();

    internal static ulong Signature(IEnumerable<int> ids)
    {
        ulong hash = 14695981039346656037UL;
        foreach (int id in ids) hash = unchecked((hash ^ (uint)id) * 1099511628211UL);
        return hash;
    }

    internal static ulong ComputeFactionRelationsSignature(FactionManager? manager)
    {
        ulong hash = 14695981039346656037UL;
        var factions = manager?.AllFactionsListForReading;
        if (factions == null) return hash;
        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f == null) continue;
            hash = unchecked((hash ^ (uint)f.loadID) * 1099511628211UL);
            hash = unchecked((hash ^ (f.defeated ? 1U : 0U)) * 1099511628211UL);
            string name = FactionNameForSync(f);
            for (int c = 0; c < name.Length; c++)
                hash = unchecked((hash ^ name[c]) * 1099511628211UL);
            hash = MixColor(hash, f.color.GetValueOrDefault());
            if (FactionRelationsField?.GetValue(f) is List<FactionRelation> rels)
            {
                for (int j = 0; j < rels.Count; j++)
                {
                    var rel = rels[j];
                    if (rel?.other == null) continue;
                    hash = unchecked((hash ^ (uint)rel.other.loadID) * 1099511628211UL);
                    hash = unchecked((hash ^ (uint)(rel.baseGoodwill + 1000)) * 1099511628211UL);
                    hash = unchecked((hash ^ (uint)rel.kind) * 1099511628211UL);
                }
            }
        }
        return hash;
    }

    private static ulong MixColor(ulong hash, Color color)
    {
        hash = unchecked((hash ^ (uint)BitConverter.SingleToInt32Bits(color.r)) * 1099511628211UL);
        hash = unchecked((hash ^ (uint)BitConverter.SingleToInt32Bits(color.g)) * 1099511628211UL);
        hash = unchecked((hash ^ (uint)BitConverter.SingleToInt32Bits(color.b)) * 1099511628211UL);
        return unchecked((hash ^ (uint)BitConverter.SingleToInt32Bits(color.a)) * 1099511628211UL);
    }

    private static string EncodeFactionPresentation(Faction faction)
    {
        Color color = faction.color.GetValueOrDefault();
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes(FactionNameForSync(faction)));
        return string.Join('|', faction.loadID,
            XmlConvert.ToString(color.r), XmlConvert.ToString(color.g),
            XmlConvert.ToString(color.b), XmlConvert.ToString(color.a), name);
    }

    private static bool TryDecodeFactionPresentation(string value, out (int FactionId, string Name, Color Color) update)
    {
        update = default;
        var parts = value.Split('|');
        if (parts.Length != 6 || !int.TryParse(parts[0], out int factionId)) return false;
        try
        {
            byte[] nameBytes = Convert.FromBase64String(parts[5]);
            if (nameBytes.Length > 16384) return false;
            string name = Encoding.UTF8.GetString(nameBytes);
            var color = new Color(
                XmlConvert.ToSingle(parts[1]), XmlConvert.ToSingle(parts[2]),
                XmlConvert.ToSingle(parts[3]), XmlConvert.ToSingle(parts[4]));
            if (float.IsNaN(color.r) || float.IsNaN(color.g) || float.IsNaN(color.b) || float.IsNaN(color.a) ||
                float.IsInfinity(color.r) || float.IsInfinity(color.g) || float.IsInfinity(color.b) || float.IsInfinity(color.a))
                return false;
            update = (factionId, name, color);
            return true;
        }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
    }

    public void ExposeData()
    {
        var game = Current.Game;
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            _hasWorldPawnsAdded = WorldPawnAdditions is { Count: > 0 };
            _hasWorldPawnsRemoved = WorldPawnRemovedIds is { Count: > 0 };
        }
        else if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            var root = Scribe.loader.curXmlParent;
            Ideos = root["ideos"] != null;
            Factions = root["factions"] != null;
            FactionRelations = root["factionRelations"] != null;
            Battles = root["battles"] != null;
            Relations = root["relations"] != null;
            World = root["pawnsAlive"] != null;
            _hasWorldPawnsAdded = root["worldPawnsAdded"] != null;
            _hasWorldPawnsRemoved = root["worldPawnsRemoved"] != null;
            if (!_hasWorldPawnsAdded) WorldPawnAdditions.Clear();
            if (!_hasWorldPawnsRemoved) WorldPawnRemovedIds.Clear();
        }
        if (Scribe.mode is LoadSaveMode.Saving or LoadSaveMode.LoadingVars)
        {
            if (Ideos && game.World.ideoManager != null)
            {
                Scribe_Values.Look(ref game.World.ideoManager.classicMode, "ideoClassicMode", defaultValue: false);
                Group("ideos", game.World.ideoManager.IdeosListForReading, ideoAdditions, additionsOnly: false);
            }
            if (Factions) Group("factions", game.World.factionManager.AllFactionsListForReading, additions, true);
            if (FactionRelations) ExposeFactionRelations(game.World?.factionManager);
            if (Battles) Group("battles", game.battleLog.Battles, battles, false);
            if (Relations) Group("relations", game.relationshipRecords.Records.Values, records, false);
        }
        if (World) Find.WorldPawns.ExposeData();
        if (_hasWorldPawnsAdded)
            Scribe_Collections.Look(ref WorldPawnAdditions, "worldPawnsAdded", saveDestroyedThings: true, LookMode.Deep);
        if (_hasWorldPawnsRemoved)
            Scribe_Collections.Look(ref WorldPawnRemovedIds, "worldPawnsRemoved", LookMode.Value);
        WorldPawnAdditions ??= new List<Pawn>();
        WorldPawnRemovedIds ??= new List<int>();
        Scribe_Collections.Look(ref Arrivals, "arrivals", LookMode.Deep);
    }

    private void ExposeFactionRelations(FactionManager? manager)
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            var factions = manager?.AllFactionsListForReading;
            if (factions == null) return;
            Scribe.saver.EnterNode("factionRelations");
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (f == null) continue;
                Scribe.saver.WriteElement("d", $"{f.loadID}|{(f.defeated ? 1 : 0)}");
                Scribe.saver.WriteElement("f", EncodeFactionPresentation(f));
                if (FactionRelationsField?.GetValue(f) is List<FactionRelation> rels)
                {
                    for (int j = 0; j < rels.Count; j++)
                    {
                        var rel = rels[j];
                        if (rel?.other == null) continue;
                        Scribe.saver.WriteElement("r", $"{f.loadID}|{rel.other.loadID}|{rel.baseGoodwill}|{(int)rel.kind}");
                    }
                }
            }
            Scribe.saver.ExitNode();
            return;
        }

        factionDefeatedStates.Clear();
        factionPresentationUpdates.Clear();
        factionRelationUpdates.Clear();
        var relRoot = Scribe.loader.curXmlParent?["factionRelations"];
        if (relRoot == null) return;
        foreach (XmlNode node in relRoot.ChildNodes)
        {
            if (node is not XmlElement el) continue;
            string text = el.InnerText;
            if (string.IsNullOrEmpty(text)) continue;
            if (el.Name == "d")
            {
                int sep = text.IndexOf('|');
                if (sep > 0 &&
                    int.TryParse(text.AsSpan(0, sep), out int fid) &&
                    int.TryParse(text.AsSpan(sep + 1), out int defInt))
                {
                    factionDefeatedStates.Add((fid, defInt != 0));
                }
            }
            else if (el.Name == "f")
            {
                if (TryDecodeFactionPresentation(text, out var presentation))
                    factionPresentationUpdates.Add(presentation);
            }
            else if (el.Name == "r")
            {
                var parts = text.Split('|');
                if (parts.Length == 4 &&
                    int.TryParse(parts[0], out int srcId) &&
                    int.TryParse(parts[1], out int otherId) &&
                    int.TryParse(parts[2], out int goodwill) &&
                    int.TryParse(parts[3], out int kindInt) &&
                    kindInt >= (int)FactionRelationKind.Hostile &&
                    kindInt <= (int)FactionRelationKind.Ally)
                {
                    factionRelationUpdates.Add((srcId, otherId, Math.Clamp(goodwill, -100, 100), (FactionRelationKind)kindInt));
                }
            }
        }
    }

    internal static Dictionary<string, T> IndexLiveByLoadId<T>(IEnumerable<T> live)
        where T : class, ILoadReferenceable
    {
        var existing = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in live)
        {
            if (item == null) continue;
            string id = item.GetUniqueLoadID();
            if (!string.IsNullOrEmpty(id) && !existing.ContainsKey(id))
                existing[id] = item;
        }
        return existing;
    }

    // Refresh existing record instances so Pawn_RecordsTracker and virtual
    // relations keep their object identities. Existing factions are authoritative
    // snapshot objects and must never be replaced or passed through world generation.
    private static void Group<T>(string label, IEnumerable<T> live, List<T> loaded, bool additionsOnly)
        where T : class, IExposable, ILoadReferenceable, new()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            Scribe.saver.EnterNode(label);
            foreach (var item in live)
            {
                Scribe.saver.EnterNode(item.GetUniqueLoadID());
                item.ExposeData();
                Scribe.saver.ExitNode();
            }
            Scribe.saver.ExitNode();
            return;
        }
        var existing = IndexLiveByLoadId(live);
        var loader = Scribe.loader;
        var root = loader.curXmlParent;
        var parent = loader.curParent;
        var path = loader.curPathRelToParent;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (XmlNode node in root[label]!.ChildNodes)
            {
                if (node is not XmlElement el) continue;
                if (!seen.Add(el.Name)) throw new InvalidDataException("Duplicate world reference " + el.Name);
                if (existing.TryGetValue(el.Name, out var item) && additionsOnly) continue;
                item ??= new T();
                loader.curXmlParent = el;
                loader.curParent = item;
                loader.curPathRelToParent = null;
                item.ExposeData();
                if (item.GetUniqueLoadID() != el.Name) throw new InvalidDataException("Inconsistent world reference " + el.Name);
                loader.crossRefs.RegisterForCrossRefResolve(item);
                loader.initer.RegisterForPostLoadInit(item);
                loaded.Add(item);
            }
        }
        finally
        {
            loader.curXmlParent = root;
            loader.curParent = parent;
            loader.curPathRelToParent = path;
        }
    }

    private static readonly FieldInfo? FactionRelationsField =
        typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? FactionNameField =
        typeof(Faction).GetField("name", BindingFlags.Instance | BindingFlags.NonPublic);

    private static string FactionNameForSync(Faction faction)
    {
        if (FactionNameField?.GetValue(faction) is string name) return name;
        if (faction.def == null) return string.Empty;
        return faction.Name ?? string.Empty;
    }

    private static readonly FieldInfo? BattleLogCachedActiveEntriesField =
        typeof(BattleLog).GetField("cachedActiveEntries", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static readonly FieldInfo? WorldPawnsAliveField =
        typeof(RimWorld.Planet.WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static readonly FieldInfo? WorldPawnsMothballedField =
        typeof(RimWorld.Planet.WorldPawns).GetField("pawnsMothballed", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static readonly FieldInfo? WorldPawnsDeadField =
        typeof(RimWorld.Planet.WorldPawns).GetField("pawnsDead", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static readonly FieldInfo? WorldPawnsForcefullyKeptField =
        typeof(RimWorld.Planet.WorldPawns).GetField("pawnsForcefullyKeptAsWorldPawns", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static bool ApplyIncrementalWorldPawnDelta(
        RimWorld.Planet.WorldPawns? wp,
        IReadOnlyList<int>? removedIds,
        IReadOnlyList<Pawn>? addedPawns)
    {
        if (wp == null)
            return true;

        HashSet<int>? evictIds = null;
        if (removedIds != null)
        {
            for (int i = 0; i < removedIds.Count; i++)
            {
                if (removedIds[i] > 0)
                {
                    evictIds ??= new HashSet<int>();
                    evictIds.Add(removedIds[i]);
                }
            }
        }
        if (addedPawns != null)
        {
            for (int i = 0; i < addedPawns.Count; i++)
            {
                var p = addedPawns[i];
                if (p == null) continue;
                if (p.thingIDNumber <= 0)
                    return false;
                evictIds ??= new HashSet<int>();
                evictIds.Add(p.thingIDNumber);
            }
        }

        var aliveSet = WorldPawnsAliveField?.GetValue(wp) as HashSet<Pawn>;
        var mothballedSet = WorldPawnsMothballedField?.GetValue(wp) as HashSet<Pawn>;
        var deadSet = WorldPawnsDeadField?.GetValue(wp) as HashSet<Pawn>;
        var keptSet = WorldPawnsForcefullyKeptField?.GetValue(wp) as HashSet<Pawn>;

        if (evictIds is { Count: > 0 })
        {
            try { wp.gc?.CancelGCPass(); } catch { }
            RemoveMatchingByThingId(aliveSet, evictIds, resetTick: true);
            RemoveMatchingByThingId(mothballedSet, evictIds, resetTick: true);
            RemoveMatchingByThingId(deadSet, evictIds, resetTick: true);
            RemoveMatchingByThingId(keptSet, evictIds, resetTick: false);
        }

        if (addedPawns != null)
        {
            for (int i = 0; i < addedPawns.Count; i++)
            {
                var added = addedPawns[i];
                if (added == null) continue;

                if (!added.Spawned)
                {
                    try
                    {
                        if (PawnComponentsUtility.HasSpawnedComponents(added))
                            PawnComponentsUtility.RemoveComponentsOnDespawned(added);
                    }
                    catch { }

                    bool putInDead = added.Destroyed || (added.health != null && added.Dead);
                    if (aliveSet != null && deadSet != null)
                    {
                        if (putInDead)
                            deadSet.Add(added);
                        else
                            aliveSet.Add(added);
                    }
                    else
                    {
                        wp.PassToWorld(added, RimWorld.Planet.PawnDiscardDecideMode.KeepForever);
                    }
                }

                ThingScribeSerializer.WarmUpDeserializedPawnLifeStages(added);
                ThingScribeSerializer.RegisterLiveCrossRefObject(added);
            }
        }

        return true;

        static void RemoveMatchingByThingId(HashSet<Pawn>? set, HashSet<int> ids, bool resetTick)
        {
            if (set == null || set.Count == 0) return;
            List<Pawn>? toRemove = null;
            foreach (var p in set)
            {
                if (p == null || ids.Contains(p.thingIDNumber))
                {
                    toRemove ??= new List<Pawn>(4);
                    toRemove.Add(p!);
                }
            }
            if (toRemove == null) return;
            for (int i = 0; i < toRemove.Count; i++)
            {
                var p = toRemove[i];
                set.Remove(p);
                if (resetTick && p != null)
                    p.becameWorldPawnTickAbs = -1;
            }
        }
    }

    /// <summary>
    /// Ensures every newly added dynamic faction (e.g. quest/raid/caravan faction added via
    /// additionsOnly sync) has symmetric FactionRelation entries on both itself and every existing
    /// faction in FactionManager, preventing "Faction X has null relation with Y" errors on Client.
    /// </summary>
    internal static void MirrorReciprocalRelations(Faction added, IReadOnlyList<Faction> allFactions)
    {
        if (added == null || allFactions == null || FactionRelationsField == null)
            return;
        if (FactionRelationsField.GetValue(added) is not List<FactionRelation> addedRels)
            return;

        for (int i = 0; i < allFactions.Count; i++)
        {
            var other = allFactions[i];
            if (other == null || ReferenceEquals(other, added))
                continue;
            if (FactionRelationsField.GetValue(other) is not List<FactionRelation> otherRels)
                continue;

            var fwd = added.RelationWith(other, allowNull: true);
            var rev = other.RelationWith(added, allowNull: true);
            if (fwd != null && rev == null)
            {
                otherRels.Add(new FactionRelation
                {
                    other = added,
                    kind = fwd.kind,
                    baseGoodwill = fwd.baseGoodwill
                });
            }
            else if (fwd == null && rev != null)
            {
                addedRels.Add(new FactionRelation
                {
                    other = other,
                    kind = rev.kind,
                    baseGoodwill = rev.baseGoodwill
                });
            }
            else if (fwd == null && rev == null && added.def != null && other.def != null)
            {
                added.TryMakeInitialRelationsWith(other);
            }
        }
    }

    internal bool Apply(string xml, Dictionary<int, Pawn> staged)
    {
        var game = Current.Game;
        if (!ThingScribeSerializer.TryRefreshExposableInPlace(this, xml, null)) return false;
        if (game.World.ideoManager != null)
        {
            foreach (var ideo in ideoAdditions)
            {
                if (ideo == null) continue;
                if (!game.World.ideoManager.IdeosListForReading.Contains(ideo))
                    game.World.ideoManager.Add(ideo);
                try { ideo.RecachePrecepts(); } catch { }
                ThingScribeSerializer.TryRecacheIdeoBelieverCount(ideo, isHost: false);
            }
        }
        foreach (var faction in additions)
        {
            game.World.factionManager.Add(faction);
            MirrorReciprocalRelations(faction, game.World.factionManager.AllFactionsListForReading);
        }
        if (FactionRelations)
        {
            if (ApplyFactionPresentationUpdates(game.World.factionManager, factionPresentationUpdates) > 0)
                ColoredText.ClearCache();
            ApplyFactionRelationUpdates(game.World.factionManager, factionDefeatedStates, factionRelationUpdates, game.Maps);
        }
        if (Battles)
        {
            game.battleLog.Battles.Clear();
            game.battleLog.Battles.AddRange(battles);
            BattleLogCachedActiveEntriesField?.SetValue(game.battleLog, null);
        }
        if (Relations)
        {
            if (game.relationshipRecords.Records is not IDictionary<int, RelationshipRecord> index) return false;
            index.Clear();
            foreach (var record in records) index.Add(record.ID, record);
        }
        if (!World && (_hasWorldPawnsRemoved || _hasWorldPawnsAdded))
        {
            if (!ApplyIncrementalWorldPawnDelta(Find.WorldPawns, WorldPawnRemovedIds, WorldPawnAdditions))
                return false;
        }
        if (Factions || FactionRelations || Ideos)
        {
            ClientSyncApplier.RecalculateGoodwillSituationsSafe();
        }
        if (Ideos && game.World.ideoManager != null &&
            !ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(game.World.ideoManager))
        {
            for (int i = 0; i < ideoAdditions.Count; i++)
                ThingScribeSerializer.RegisterLiveCrossRefObject(ideoAdditions[i]);
        }
        if (Factions && game.World.factionManager != null &&
            !ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(game.World.factionManager))
        {
            for (int i = 0; i < additions.Count; i++)
                ThingScribeSerializer.RegisterLiveCrossRefObject(additions[i]);
        }
        if (Battles)
        {
            for (int i = 0; i < battles.Count; i++)
            {
                var battle = battles[i];
                ThingScribeSerializer.RegisterLiveCrossRefObject(battle);
                if (battle?.Entries != null)
                {
                    for (int e = 0; e < battle.Entries.Count; e++)
                        ThingScribeSerializer.RegisterLiveCrossRefObject(battle.Entries[e]);
                }
            }
        }
        if (Relations)
        {
            for (int i = 0; i < records.Count; i++)
                ThingScribeSerializer.RegisterLiveCrossRefObject(records[i]);
        }
        if (World && Find.WorldPawns != null)
        {
            ThingScribeSerializer.WarmUpDeserializedPawnLifeStages(Find.WorldPawns);
            if (!ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(Find.WorldPawns))
            {
                var allWorldPawns = Find.WorldPawns.AllPawnsAliveOrDead;
                for (int i = 0; i < allWorldPawns.Count; i++)
                    ThingScribeSerializer.RegisterLiveCrossRefObject(allWorldPawns[i]);
            }
        }
        else if ((_hasWorldPawnsAdded || _hasWorldPawnsRemoved) && Find.WorldPawns != null)
        {
            ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(Find.WorldPawns);
        }

        // Prune stale leftover staged arrivals whose pawn ID is already live on a map or in WorldPawns (#60-1).
        if (staged.Count > 0)
        {
            var staleIds = new List<int>();
            foreach (var kv in staged)
            {
                if (EntityLookup.FindPawnEverywhere(-1, kv.Key) != null)
                    staleIds.Add(kv.Key);
            }
            for (int i = 0; i < staleIds.Count; i++)
                staged.Remove(staleIds[i]);
        }

        foreach (var pawn in Arrivals)
        {
            if (pawn == null || pawn.thingIDNumber <= 0) return false;
            ThingScribeSerializer.WarmUpDeserializedPawnLifeStages(pawn);
            staged[pawn.thingIDNumber] = pawn;
            ThingScribeSerializer.RegisterLiveCrossRefObject(pawn);
        }
        return true;
    }

    internal static int ApplyFactionPresentationUpdates(
        FactionManager? manager,
        IReadOnlyList<(int FactionId, string Name, Color Color)> updates)
    {
        var factions = manager?.AllFactionsListForReading;
        if (factions == null) return 0;
        int updated = 0;
        for (int i = 0; i < updates.Count; i++)
        {
            var (factionId, name, color) = updates[i];
            var faction = factions.FirstOrDefault(f => f != null && f.loadID == factionId);
            if (faction == null) continue;
            if (!string.Equals(FactionNameForSync(faction), name, StringComparison.Ordinal))
            {
                faction.Name = name;
                updated++;
            }
            if (!faction.color.Equals(color))
            {
                faction.color = color;
                updated++;
            }
        }
        return updated;
    }

    internal static int ApplyFactionRelationUpdates(
        FactionManager? manager,
        IReadOnlyList<(int FactionId, bool Defeated)> defeatedStates,
        IReadOnlyList<(int SrcId, int OtherId, int Goodwill, FactionRelationKind Kind)> relationUpdates,
        IReadOnlyList<Map>? maps = null)
    {
        var factions = manager?.AllFactionsListForReading;
        if (factions == null || factions.Count == 0 || FactionRelationsField == null)
            return 0;

        var byId = new Dictionary<int, Faction>(factions.Count);
        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f != null && !byId.ContainsKey(f.loadID))
                byId[f.loadID] = f;
        }

        int updated = 0;
        for (int i = 0; i < defeatedStates.Count; i++)
        {
            var (fid, defeated) = defeatedStates[i];
            if (byId.TryGetValue(fid, out var f) && f.defeated != defeated)
            {
                f.defeated = defeated;
                updated++;
            }
        }

        List<(Faction A, Faction B)>? kindChangedPairs = null;
        HashSet<(int, int)>? notifiedPairs = null;

        for (int i = 0; i < relationUpdates.Count; i++)
        {
            var (srcId, otherId, goodwill, kind) = relationUpdates[i];
            if (srcId == otherId ||
                !byId.TryGetValue(srcId, out var src) ||
                !byId.TryGetValue(otherId, out var other))
            {
                continue;
            }
            if (FactionRelationsField.GetValue(src) is not List<FactionRelation> rels)
                continue;

            FactionRelation? existing = null;
            for (int j = 0; j < rels.Count; j++)
            {
                if (ReferenceEquals(rels[j]?.other, other))
                {
                    existing = rels[j];
                    break;
                }
            }

            if (existing == null)
            {
                rels.Add(new FactionRelation
                {
                    other = other,
                    baseGoodwill = goodwill,
                    kind = kind
                });
                updated++;
                notifiedPairs ??= new HashSet<(int, int)>();
                var pairKey = srcId < otherId ? (srcId, otherId) : (otherId, srcId);
                if (notifiedPairs.Add(pairKey))
                {
                    kindChangedPairs ??= new List<(Faction, Faction)>();
                    kindChangedPairs.Add((src, other));
                }
            }
            else if (existing.baseGoodwill != goodwill || existing.kind != kind)
            {
                bool kindChanged = existing.kind != kind;
                existing.baseGoodwill = goodwill;
                existing.kind = kind;
                updated++;
                if (kindChanged)
                {
                    notifiedPairs ??= new HashSet<(int, int)>();
                    var pairKey = srcId < otherId ? (srcId, otherId) : (otherId, srcId);
                    if (notifiedPairs.Add(pairKey))
                    {
                        kindChangedPairs ??= new List<(Faction, Faction)>();
                        kindChangedPairs.Add((src, other));
                    }
                }
            }
        }

        if (kindChangedPairs != null && kindChangedPairs.Count > 0)
        {
            ColoredText.ClearCache();
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var cache = maps[m]?.attackTargetsCache;
                    if (cache == null) continue;
                    for (int p = 0; p < kindChangedPairs.Count; p++)
                    {
                        var (a, b) = kindChangedPairs[p];
                        cache.Notify_FactionHostilityChanged(a, b);
                    }
                }
            }
        }

        return updated;
    }
}
