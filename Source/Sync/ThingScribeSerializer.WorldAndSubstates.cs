using System.Reflection;
using System.Text;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop.Sync;

/// <summary>
/// ThingScribeSerializer ZoneManager, LordManager, WorldObjects, PocketMaps, Quest/History snapshots, WorldPathPool cleanup, and MainButton cache invalidation.
/// </summary>
public static partial class ThingScribeSerializer
{

    internal static void TryRecacheIdeoBelieverCount(Ideo? ideo, bool isHost = false)
    {
        if (ideo == null || Current.Game == null || !ModsConfig.IdeologyActive || Find.IdeoManager == null)
            return;
        if (isHost)
        {
            if (Current.ProgramState == ProgramState.Playing && Find.WindowStack != null)
            {
                try { ideo.RecacheColonistBelieverCount(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch1", ex); }
            }
            return;
        }
        try
        {
            var colonists = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoCryptosleep;
            RecacheIdeoBelieverCountFromPawns(ideo, colonists);
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch2", ex); }
    }

    internal static int RecacheIdeoBelieverCountFromPawns(Ideo? ideo, IReadOnlyList<Pawn>? colonists)
    {
        if (ideo == null || IdeoColonistBelieverCountCachedField == null)
            return 0;
        int count = 0;
        if (colonists != null)
        {
            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p != null && ReferenceEquals(p.ideo?.Ideo, ideo) && !p.IsSlave &&
                    (Current.Game?.questManager == null || !p.IsQuestLodger()))
                    count++;
            }
        }
        IdeoColonistBelieverCountCachedField.SetValue(ideo, count);
        return count;
    }

    private static readonly MethodInfo? ZoneManagerRebuildZoneGridMethod =
        typeof(ZoneManager).GetMethod("RebuildZoneGrid", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ZoneMaterialIntField =
        typeof(Zone).GetField("materialInt", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool TryParseZoneEntries(string xml, out List<(Type ZoneType, int Id, string SingleZoneXml)> entries)
    {
        entries = new List<(Type, int, string)>();
        try
        {
            var doc = new XmlDocument();
            using (var sr = new StringReader(xml))
            using (var xr = XmlReader.Create(sr, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                doc.Load(xr);

            var allZonesNode = doc.DocumentElement?.SelectSingleNode("allZones");
            if (allZonesNode == null) return false;

            foreach (XmlNode child in allZonesNode.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element || !string.Equals(child.Name, "li", StringComparison.Ordinal))
                    continue;
                string? className = child.Attributes?["Class"]?.Value;
                if (string.IsNullOrWhiteSpace(className)) return false;
                var zoneType = ResolveTypeInLoadedAssemblies(className)
                    ?? ResolveTypeInLoadedAssemblies("RimWorld." + className)
                    ?? ResolveTypeInLoadedAssemblies("Verse." + className);
                if (zoneType == null || zoneType.IsAbstract || !typeof(Zone).IsAssignableFrom(zoneType))
                    return false;
                var idNode = child.SelectSingleNode("ID");
                if (idNode == null || !int.TryParse(idNode.InnerText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id))
                    return false;
                entries.Add((zoneType, id, $"<RimCoopSave>{child.InnerXml}</RimCoopSave>"));
            }
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch10", ex);
            entries.Clear();
            return false;
        }
    }

    public static bool TryRefreshZoneManagerInPlace(ZoneManager zoneManager, string xml, Map targetMap)
    {
        if (zoneManager == null || targetMap == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        Selector? selector = Current.Root is Root_Play rp && rp.uiRoot is UIRoot_Play up
            ? up.mapUI?.selector
            : null;
        var prevSelectedZone = selector?.SelectedZone is { } sel && sel.zoneManager == zoneManager ? sel : null;
        int? selectedZoneId = prevSelectedZone?.ID;

        var haulMgr = targetMap.haulDestinationManager;
        var removed = new List<IHaulDestination>();
        if (haulMgr != null)
        {
            var oldZones = zoneManager.AllZones;
            for (int i = 0; i < oldZones.Count; i++)
            {
                if (oldZones[i] is IHaulDestination hd &&
                    haulMgr.AllHaulDestinationsListForReading.Contains(hd))
                {
                    haulMgr.RemoveHaulDestination(hd);
                    removed.Add(hd);
                }
            }
        }

        if (TryParseZoneEntries(xml, out var parsedEntries))
        {
            var oldZones = zoneManager.AllZones;
            var existingByIdAndType = new Dictionary<(int Id, Type Type), Zone>(oldZones.Count);
            var dirtyCells = new HashSet<IntVec3>();
            for (int i = 0; i < oldZones.Count; i++)
            {
                var oz = oldZones[i];
                if (oz == null) continue;
                existingByIdAndType[(oz.ID, oz.GetType())] = oz;
                if (oz.cells != null)
                {
                    for (int c = 0; c < oz.cells.Count; c++)
                        dirtyCells.Add(oz.cells[c]);
                }
            }

            var matchedOld = new HashSet<Zone>(ReferenceEqualityComparer.Instance);
            var nextZones = new List<Zone>(parsedEntries.Count);
            bool structureChanged = false;
            bool allOk = true;

            for (int i = 0; i < parsedEntries.Count; i++)
            {
                var (zoneType, id, singleXml) = parsedEntries[i];
                Zone? targetZone;
                bool isExisting = existingByIdAndType.TryGetValue((id, zoneType), out targetZone) && targetZone != null;
                if (!isExisting)
                {
                    targetZone = Activator.CreateInstance(zoneType, nonPublic: true) as Zone;
                    if (targetZone == null) { allOk = false; break; }
                    targetZone.zoneManager = zoneManager;
                    structureChanged = true;
                }
                else
                {
                    matchedOld.Add(targetZone!);
                }

                UnityEngine.Color prevColor = targetZone!.color;
                if (!TryRefreshExposableInPlace(targetZone, singleXml, targetMap))
                {
                    allOk = false;
                    break;
                }
                targetZone.zoneManager = zoneManager;
                if (targetZone.color != prevColor)
                    ZoneMaterialIntField?.SetValue(targetZone, null);

                if (targetZone.cells != null)
                {
                    for (int c = 0; c < targetZone.cells.Count; c++)
                        dirtyCells.Add(targetZone.cells[c]);
                }
                nextZones.Add(targetZone);
            }

            if (allOk)
            {
                for (int i = 0; i < oldZones.Count; i++)
                {
                    var oz = oldZones[i];
                    if (oz == null || matchedOld.Contains(oz)) continue;
                    structureChanged = true;
                    try { oz.PostDeregister(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch3", ex); }
                    if (selector != null && ReferenceEquals(selector.SelectedZone, oz))
                        selector.ClearSelection();
                }

                oldZones.Clear();
                oldZones.AddRange(nextZones);
                ZoneManagerRebuildZoneGridMethod?.Invoke(zoneManager, null);

                if (haulMgr != null)
                {
                    for (int i = 0; i < nextZones.Count; i++)
                    {
                        if (nextZones[i] is IHaulDestination hd &&
                            !haulMgr.AllHaulDestinationsListForReading.Contains(hd))
                        {
                            haulMgr.AddHaulDestination(hd);
                        }
                    }
                }

                if (targetMap.mapDrawer != null)
                {
                    foreach (var cell in dirtyCells)
                    {
                        if (cell.InBounds(targetMap))
                            targetMap.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Zone);
                    }
                }

                if (structureChanged)
                    InvalidateLiveCrossReferenceCache();

                if (selectedZoneId.HasValue && selector != null &&
                    (prevSelectedZone == null || !matchedOld.Contains(prevSelectedZone)))
                {
                    Zone? replacement = null;
                    for (int i = 0; i < nextZones.Count; i++)
                    {
                        if (nextZones[i] != null && nextZones[i].ID == selectedZoneId.Value)
                        {
                            replacement = nextZones[i];
                            break;
                        }
                    }
                    selector.ClearSelection();
                    if (replacement != null)
                        selector.Select(replacement, playSound: false, forceDesignatorDeselect: false);
                }
                return true;
            }
        }

        if (!TryRefreshExposableInPlace(zoneManager, xml, targetMap))
        {
            if (haulMgr != null)
            {
                for (int i = 0; i < removed.Count; i++)
                {
                    if (!haulMgr.AllHaulDestinationsListForReading.Contains(removed[i]))
                        haulMgr.AddHaulDestination(removed[i]);
                }
            }
            return false;
        }

        if (selectedZoneId.HasValue && selector != null)
        {
            Zone? replacement = null;
            var newZones = zoneManager.AllZones;
            for (int i = 0; i < newZones.Count; i++)
            {
                if (newZones[i] != null && newZones[i].ID == selectedZoneId.Value)
                {
                    replacement = newZones[i];
                    break;
                }
            }

            selector.ClearSelection();
            if (replacement != null)
            {
                selector.Select(replacement, playSound: false, forceDesignatorDeselect: false);
            }
        }

        return true;
    }

    private static readonly FieldInfo? PawnLordField =
        typeof(Pawn).GetField("lord", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static bool TryRefreshLordManagerInPlace(Verse.AI.Group.LordManager? lordManager, string xml, Map? targetMap)
    {
        if (lordManager == null || targetMap == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        // Lord.SetJob recreates the graph during PostLoadInit. A missing faction
        // changes the graph itself, making saved positional trigger data unsafe.
        // Reject an incomplete update before unregistering the previous lords.
        if (xml.Contains("Faction_", StringComparison.Ordinal) &&
            !LordFactionsReady(xml, Find.FactionManager.AllFactionsListForReading)) return false;

        var oldLords = lordManager.lords != null
            ? lordManager.lords.ToArray()
            : Array.Empty<Verse.AI.Group.Lord>();
        var previousPawnLords = new List<(Pawn Pawn, Verse.AI.Group.Lord Lord)>();

        for (int i = 0; i < oldLords.Length; i++)
        {
            var oldLord = oldLords[i];
            if (oldLord == null) continue;
            try { Find.SignalManager?.DeregisterReceiver(oldLord); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch4", ex); }
            if (PawnLordField != null && oldLord.ownedPawns != null)
            {
                for (int p = 0; p < oldLord.ownedPawns.Count; p++)
                {
                    var pawn = oldLord.ownedPawns[p];
                    if (pawn != null && ReferenceEquals(PawnLordField.GetValue(pawn), oldLord))
                    {
                        previousPawnLords.Add((pawn, oldLord));
                        PawnLordField.SetValue(pawn, null);
                    }
                }
            }
        }

        if (!TryRefreshExposableInPlace(lordManager, xml, targetMap))
        {
            for (int i = 0; i < oldLords.Length; i++)
            {
                var oldLord = oldLords[i];
                if (oldLord != null)
                {
                    try { Find.SignalManager?.RegisterReceiver(oldLord); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch5", ex); }
                }
            }
            if (PawnLordField != null)
            {
                for (int i = 0; i < previousPawnLords.Count; i++)
                {
                    var (pawn, oldLord) = previousPawnLords[i];
                    if (PawnLordField.GetValue(pawn) == null)
                        PawnLordField.SetValue(pawn, oldLord);
                }
            }
            return false;
        }

        if (PawnLordField != null)
        {
            var allMapPawns = targetMap.mapPawns?.AllPawns;
            if (allMapPawns != null)
            {
                for (int i = 0; i < allMapPawns.Count; i++)
                {
                    var pawn = allMapPawns[i];
                    if (pawn != null && PawnLordField.GetValue(pawn) is Verse.AI.Group.Lord curLord &&
                        (lordManager.lords == null || !lordManager.lords.Contains(curLord)))
                    {
                        PawnLordField.SetValue(pawn, null);
                    }
                }
            }
        }

        return true;
    }

    internal static bool LordFactionsReady(string xml, IEnumerable<Faction> factions)
    {
        var available = factions.Select(f => f.GetUniqueLoadID()).ToHashSet(StringComparer.Ordinal);
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Text || !reader.Value.StartsWith("Faction_", StringComparison.Ordinal)) continue;
            if (int.TryParse(reader.Value.AsSpan(8), out _) && !available.Contains(reader.Value)) return false;
        }
        return true;
    }

    // These managers use distinct top-level labels. One Scribe pass registers all deep objects
    // before resolving any references, including ship -> shuttle -> ship cycles.
    internal sealed class QuestSnapshot(bool includePawns) : IExposable
    {
        internal bool IncludesPawns { get; private set; } = includePawns;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                IncludesPawns = Scribe.loader.curXmlParent["pawnsAlive"] != null;
            if (IncludesPawns) Find.WorldPawns.ExposeData();
            Find.TransportShipManager.ExposeData();
            Find.QuestManager.ExposeData();
        }
    }

    public static bool TryRefreshWorldObjectsInPlace(WorldObjectsHolder? holder, string xml, Map? targetMap)
    {
        if (holder == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        List<int>? selectedIds = null;
        var worldSelector = Current.Game?.World != null ? Find.WorldSelector : null;
        var curSelected = worldSelector?.SelectedObjects;
        if (curSelected is { Count: > 0 })
        {
            selectedIds = new List<int>(curSelected.Count);
            for (int i = 0; i < curSelected.Count; i++)
            {
                var sel = curSelected[i];
                if (sel != null && sel.ID >= 0)
                    selectedIds.Add(sel.ID);
            }
        }

        List<RoutePlannerWaypoint>? preservedWaypoints = null;
        var routePlanner = Current.Game?.World != null ? Find.WorldRoutePlanner : null;
        if (routePlanner is { Active: true, waypoints.Count: > 0 })
        {
            preservedWaypoints = new List<RoutePlannerWaypoint>(routePlanner.waypoints.Count);
            for (int i = 0; i < routePlanner.waypoints.Count; i++)
            {
                var wp = routePlanner.waypoints[i];
                if (wp != null && !wp.Destroyed)
                    preservedWaypoints.Add(wp);
            }
        }

        ReleasePooledWorldPaths(holder);

        bool ok = TryRefreshExposableInPlace(holder, xml, targetMap);
        if (ok)
        {
            if (preservedWaypoints is { Count: > 0 } && routePlanner is { Active: true })
            {
                for (int i = 0; i < preservedWaypoints.Count; i++)
                {
                    var wp = preservedWaypoints[i];
                    if (wp != null && !wp.Destroyed && !holder.Contains(wp))
                        holder.Add(wp);
                }
            }
            ReconcileRefreshedWorldObjects(holder);
        }

        if (ok && worldSelector != null && curSelected != null)
        {
            curSelected.Clear();
            if (selectedIds is { Count: > 0 })
            {
                var refreshedAll = holder.AllWorldObjects;
                for (int i = 0; i < refreshedAll.Count; i++)
                {
                    var wo = refreshedAll[i];
                    if (wo != null && selectedIds.Contains(wo.ID) && !curSelected.Contains(wo))
                        curSelected.Add(wo);
                }
            }
        }

        return ok;
    }

    public static void NormalizeFactionRandomKey(Faction? faction)
    {
        if (faction != null && faction.randomKey < 0)
        {
            faction.randomKey = faction.randomKey == int.MinValue ? 0 : -faction.randomKey;
        }
    }

    public static void NormalizeFactionRandomKeys(FactionManager? factionManager = null)
    {
        var manager = factionManager ?? Current.Game?.World?.factionManager;
        var factions = manager?.AllFactionsListForReading;
        if (factions == null)
            return;

        for (int i = 0; i < factions.Count; i++)
        {
            NormalizeFactionRandomKey(factions[i]);
        }
    }

    private static void SanitizeCaravanPawnBasic(Pawn pawn)
    {
        if (pawn.kindDef == null)
        {
            pawn.kindDef = pawn.def?.race?.AnyPawnKind
                ?? (pawn.def?.race?.Humanlike == true ? PawnKindDefOf.Colonist : PawnKindDefOf.Muffalo)
                ?? DefDatabase<PawnKindDef>.AllDefsListForReading?.FirstOrDefault();
        }

        NormalizeFactionRandomKey(pawn.Faction);
        pawn.health?.hediffSet?.hediffs?.RemoveAll(static h => h == null || h.def == null);
        pawn.abilities?.abilities?.RemoveAll(static a => a == null || a.def == null);
        pawn.story?.traits?.allTraits?.RemoveAll(static t => t == null || t.def == null);
    }

    /// <summary>
    /// PLAY-37 &amp; PLAY-38: Rebinds loaded Map.info.parent references to refreshed MapParent instances so
    /// MapParent.HasMap and FormCaravanComp gizmos (Reform Caravan / Zoom In) remain active on Client mirror,
    /// normalizes Faction.randomKey &gt;= 0, reconciles player-faction identity on Caravan &amp; Caravan pawns,
    /// and marks ColonistBar dirty whenever WorldObjectsHolder refreshes in place.
    /// </summary>
    /// <summary>
    /// Keeps <see cref="RimWorld.Planet.World.pocketMaps"/> synchronized with refreshed
    /// <see cref="WorldObjectsHolder.AllWorldObjects"/> and live <see cref="Game.Maps"/> so
    /// <see cref="Game.DeinitAndRemoveMap"/> never dereferences a stale <see cref="PocketMapParent"/>
    /// whose <c>Map</c> became null after in-place WorldObjects refresh or prior pocket-map removal.
    /// </summary>
    public static int ReconcilePocketMaps(
        IList<PocketMapParent>? pocketMaps,
        IList<WorldObject>? allWorldObjects,
        IList<Map>? liveMaps)
    {
        if (pocketMaps == null)
            return 0;

        int changes = 0;
        var liveParents = new HashSet<MapParent>(ReferenceEqualityComparer.Instance);
        if (liveMaps != null)
        {
            for (int m = 0; m < liveMaps.Count; m++)
            {
                var p = liveMaps[m]?.info?.parent;
                if (p != null)
                    liveParents.Add(p);
            }
        }

        Dictionary<int, PocketMapParent>? refreshedById = null;
        if (allWorldObjects != null)
        {
            for (int i = 0; i < allWorldObjects.Count; i++)
            {
                if (allWorldObjects[i] is PocketMapParent pmp && pmp.ID >= 0)
                {
                    refreshedById ??= new Dictionary<int, PocketMapParent>();
                    refreshedById[pmp.ID] = pmp;
                }
            }
        }

        var seen = new HashSet<PocketMapParent>(ReferenceEqualityComparer.Instance);
        for (int i = pocketMaps.Count - 1; i >= 0; i--)
        {
            var entry = pocketMaps[i];
            if (entry == null)
            {
                pocketMaps.RemoveAt(i);
                changes++;
                continue;
            }

            PocketMapParent resolved = entry;
            if (refreshedById != null && entry.ID >= 0 && refreshedById.TryGetValue(entry.ID, out var liveObj) &&
                !ReferenceEquals(liveObj, entry))
            {
                if (liveObj.sourceMap == null && entry.sourceMap != null)
                    liveObj.sourceMap = entry.sourceMap;
                resolved = liveObj;
                pocketMaps[i] = resolved;
                changes++;
            }

            bool hasLiveMap = liveParents.Contains(resolved);
            if (!hasLiveMap || !seen.Add(resolved))
            {
                pocketMaps.RemoveAt(i);
                changes++;
            }
        }

        if (refreshedById != null)
        {
            foreach (var pmp in refreshedById.Values)
            {
                if (liveParents.Contains(pmp) && seen.Add(pmp))
                {
                    pocketMaps.Add(pmp);
                    changes++;
                }
            }
        }

        return changes;
    }

    public static void ReconcileRefreshedWorldObjects(WorldObjectsHolder? holder)
    {
        var all = holder?.AllWorldObjects;
        if (all == null)
            return;

        NormalizeFactionRandomKeys();
        Faction? playerFaction = Current.Game?.World?.factionManager?.OfPlayer;

        var maps = Current.Game?.Maps;
        if (maps is { Count: > 0 })
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map?.info == null)
                    continue;

                var curParent = map.info.parent;
                if (curParent != null && all.Contains(curParent))
                    continue;

                MapParent? matched = null;
                if (curParent != null && curParent.ID >= 0)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] is MapParent mp && mp.ID == curParent.ID)
                        {
                            matched = mp;
                            break;
                        }
                    }
                }

                if (matched == null && map.Tile.Valid)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] is MapParent mp && mp.Tile == map.Tile)
                        {
                            matched = mp;
                            break;
                        }
                    }
                }

                if (matched != null)
                {
                    map.info.parent = matched;
                }
            }
        }

        ReconcilePocketMaps(Current.Game?.World?.pocketMaps, all, maps);

        for (int i = 0; i < all.Count; i++)
        {
            var wo = all[i];
            if (wo == null)
                continue;

            NormalizeFactionRandomKey(wo.Faction);
            if (playerFaction != null && wo.Faction != null && wo.Faction.loadID == playerFaction.loadID && !ReferenceEquals(wo.Faction, playerFaction))
            {
                WorldObjectFactionField?.SetValue(wo, playerFaction);
            }

            if (wo is Caravan caravan)
            {
                var pawns = caravan.PawnsListForReading;
                if (pawns != null)
                {
                    for (int p = 0; p < pawns.Count; p++)
                    {
                        var pawn = pawns[p];
                        if (pawn == null)
                            continue;

                        if (playerFaction != null && pawn.Faction != null && pawn.Faction.loadID == playerFaction.loadID && !ReferenceEquals(pawn.Faction, playerFaction))
                        {
                            ThingFactionField?.SetValue(pawn, playerFaction);
                        }

                        SanitizeCaravanPawnBasic(pawn);
                    }
                }
            }
        }

        if (Current.Game != null)
        {
            Find.ColonistBar?.MarkColonistsDirty();
        }
    }

    public static int ReleasePooledWorldPaths(WorldObjectsHolder? holder)
    {
        var all = holder?.AllWorldObjects;
        if (all == null || all.Count == 0)
            return 0;

        int released = 0;
        for (int i = 0; i < all.Count; i++)
        {
            released += ReleasePooledWorldPathsFromObject(all[i]);
        }
        return released;
    }

    public static int ReleasePooledWorldPathsFromObject(WorldObject? worldObj)
    {
        if (worldObj == null)
            return 0;

        int released = 0;
        if (worldObj is Caravan caravan && caravan.pather?.curPath != null)
        {
            var vanillaPath = caravan.pather.curPath;
            caravan.pather.curPath = null;
            if (!ReferenceEquals(vanillaPath, WorldPathPool.NotFoundPath) && vanillaPath.inUse)
            {
                vanillaPath.ReleaseToPool();
                released++;
            }
        }

        var type = worldObj.GetType();
        if (type.Assembly == typeof(WorldObject).Assembly)
            return released;

        var layout = GetCachedWorldPathLayout(type);
        for (int i = 0; i < layout.DirectPaths.Length; i++)
        {
            var f = layout.DirectPaths[i];
            if (f.GetValue(worldObj) is WorldPath directPath)
            {
                f.SetValue(worldObj, null);
                if (!ReferenceEquals(directPath, WorldPathPool.NotFoundPath) && directPath.inUse)
                {
                    directPath.ReleaseToPool();
                    released++;
                }
            }
        }

        for (int i = 0; i < layout.SubTrackers.Length; i++)
        {
            var (subField, subPathFields) = layout.SubTrackers[i];
            object? subTracker = subField.GetValue(worldObj);
            if (subTracker == null) continue;
            for (int j = 0; j < subPathFields.Length; j++)
            {
                var pf = subPathFields[j];
                if (pf.GetValue(subTracker) is WorldPath subPath)
                {
                    pf.SetValue(subTracker, null);
                    if (!ReferenceEquals(subPath, WorldPathPool.NotFoundPath) && subPath.inUse)
                    {
                        subPath.ReleaseToPool();
                        released++;
                    }
                }
            }
        }

        return released;
    }

    private static (FieldInfo[] DirectPaths, (FieldInfo SubTracker, FieldInfo[] Paths)[] SubTrackers) GetCachedWorldPathLayout(Type worldObjType)
    {
        lock (CompFieldCacheLock)
        {
            if (CachedWorldPathFieldsByType.TryGetValue(worldObjType, out var cached))
                return cached;

            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var directList = new List<FieldInfo>();
            var subList = new List<(FieldInfo SubTracker, FieldInfo[] Paths)>();

            for (Type? cur = worldObjType;
                 cur != null && cur != typeof(WorldObject) && cur != typeof(Caravan) && cur != typeof(MapParent) && cur != typeof(object);
                 cur = cur.BaseType)
            {
                var fields = cur.GetFields(Flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    var ft = f.FieldType;
                    if (ft == typeof(WorldPath))
                    {
                        directList.Add(f);
                        continue;
                    }

                    if (ft.IsValueType || ft == typeof(string) || ft == typeof(Caravan_PathFollower) ||
                        typeof(WorldObject).IsAssignableFrom(ft) || typeof(Thing).IsAssignableFrom(ft) ||
                        typeof(Def).IsAssignableFrom(ft) || typeof(System.Collections.IEnumerable).IsAssignableFrom(ft))
                    {
                        continue;
                    }

                    var subPaths = new List<FieldInfo>();
                    for (Type? st = ft; st != null && st != typeof(object); st = st.BaseType)
                    {
                        var sFields = st.GetFields(Flags);
                        for (int j = 0; j < sFields.Length; j++)
                        {
                            if (sFields[j].FieldType == typeof(WorldPath))
                                subPaths.Add(sFields[j]);
                        }
                    }
                    if (subPaths.Count > 0)
                        subList.Add((f, subPaths.ToArray()));
                }
            }

            var built = (
                directList.Count == 0 ? Array.Empty<FieldInfo>() : directList.ToArray(),
                subList.Count == 0 ? Array.Empty<(FieldInfo, FieldInfo[])>() : subList.ToArray());
            CachedWorldPathFieldsByType[worldObjType] = built;
            return built;
        }
    }

    public static void InvalidateMainButtonWorkerCache(MainButtonWorker? worker)
    {
        if (worker == null)
            return;

        if (worker is MainButtonWorker_ToggleMechTab)
        {
            MechTabLastCheckTickField?.SetValue(worker, -10000000L);
            MechTabLastCheckMapIdField?.SetValue(worker, int.MinValue);
            return;
        }

        Type workerType = worker.GetType();
        FieldInfo? tickField;
        lock (CompFieldCacheLock)
        {
            if (!CachedMainButtonTickFieldByType.TryGetValue(workerType, out tickField))
            {
                tickField = workerType.GetField("lastDisabledCheckTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                CachedMainButtonTickFieldByType[workerType] = tickField;
            }
        }
        if (tickField != null && tickField.FieldType == typeof(long))
        {
            tickField.SetValue(worker, -10000000L);
        }
    }

    public static void InvalidateAllMainButtonCaches()
    {
        var defs = DefDatabase<MainButtonDef>.AllDefsListForReading;
        if (defs == null)
            return;

        for (int i = 0; i < defs.Count; i++)
        {
            var def = defs[i];
            if (def?.workerClass == null) continue;
            try
            {
                InvalidateMainButtonWorkerCache(def.Worker);
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch6", ex); }
        }
    }

    private static Faction? ResolveFactionByLoadId(string? rawFactionRef)
    {
        string trimmed = rawFactionRef?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return null;

        var factions = Current.Game?.World?.factionManager?.AllFactionsListForReading;
        if (factions != null)
        {
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (f == null) continue;
                try
                {
                    if (string.Equals(f.GetUniqueLoadID(), trimmed, StringComparison.Ordinal))
                        return f;
                }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch7", ex); }
            }
        }

        try
        {
            var player = Faction.OfPlayerSilentFail;
            if (player != null && string.Equals(player.GetUniqueLoadID(), trimmed, StringComparison.Ordinal))
                return player;
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch8", ex); }

        return null;
    }

    internal sealed class HistoryStatsSyncProxy(History? history, StoryWatcher? storyWatcher) : IExposable
    {
        private static readonly FieldInfo? HistoryAutoRecorderGroupsField =
            typeof(History).GetField("autoRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo? HistoryAddOrRemoveGroupsMethod =
            typeof(History).GetMethod("AddOrRemoveHistoryRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic);

        public void ExposeData()
        {
            if (history != null)
            {
                List<HistoryAutoRecorderGroup>? groups = HistoryAutoRecorderGroupsField?.GetValue(history) as List<HistoryAutoRecorderGroup>;
                Scribe_Collections.Look(ref groups, "autoRecorderGroups", LookMode.Deep);
                if (Scribe.mode == LoadSaveMode.LoadingVars && groups != null)
                    HistoryAutoRecorderGroupsField?.SetValue(history, groups);

                Scribe_Deep.Look(ref history.historyEventsManager, "historyEventsManager");
                Scribe_Values.Look(ref history.lastPsylinkAvailable, "lastPsylinkAvailable", -999999);
                Scribe_Values.Look(ref history.lastTickPlayerRaidedSomeone, "lastTickPlayerRaidedSomeone", -9999999);
                Scribe_Values.Look(ref history.mechanitorEverDied, "mechanitorEverDied", defaultValue: false);
                Scribe_Values.Look(ref history.mechlinkEverAvailable, "mechlinkEverAvailable", defaultValue: false);
                Scribe_Values.Look(ref history.mechanoidDatacoreOpportunityAvailable, "mechanoidDatacoreOpportunityAvailable", defaultValue: false);
                Scribe_Values.Look(ref history.mechanoidDatacoreReadOrLost, "mechanoidDatacoreReadOrLost", defaultValue: false);
                Scribe_Values.Look(ref history.everThirdTrimesterPregnancy, "everThirdTrimesterPregnancy", defaultValue: false);
                Scribe_Values.Look(ref history.everCapturedUnrecruitablePawn, "everCapturedUnrecruitablePawn", defaultValue: false);
                Scribe_Values.Look(ref history.duplicateSicknessDiscovered, "duplicateSicknessDiscovered", defaultValue: false);

                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    history.historyEventsManager ??= new HistoryEventsManager();
                    try { HistoryAddOrRemoveGroupsMethod?.Invoke(history, null); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch9", ex); }
                }
            }
            if (storyWatcher != null)
            {
                Scribe_Deep.Look(ref storyWatcher.statsRecord, "statsRecord");
                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                    storyWatcher.statsRecord ??= new StatsRecord();
            }
        }
    }
}
