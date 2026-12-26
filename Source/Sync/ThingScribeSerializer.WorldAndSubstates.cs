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
            List<Pawn>? withInTransit = null;
            Pawn[]? recentSnapshot = null;
            lock (RecentlyDespawnedLock)
            {
                if (RecentlyDespawnedPawns.Count > 0)
                    recentSnapshot = RecentlyDespawnedPawns.Values.ToArray();
            }
            if (recentSnapshot != null)
            {
                Faction? playerFaction = Current.Game?.World?.factionManager?.OfPlayer;
                for (int r = 0; r < recentSnapshot.Length; r++)
                {
                    Pawn? rp = recentSnapshot[r];
                    if (rp == null || rp.Destroyed || rp.Discarded || (rp.health != null && rp.Dead))
                        continue;
                    if (rp.RaceProps?.Humanlike != true || (playerFaction != null && rp.Faction != playerFaction))
                        continue;
                    bool alreadyListed = false;
                    if (colonists != null)
                    {
                        for (int c = 0; c < colonists.Count; c++)
                        {
                            if (colonists[c] != null && colonists[c].thingIDNumber == rp.thingIDNumber)
                            {
                                alreadyListed = true;
                                break;
                            }
                        }
                    }
                    if (!alreadyListed)
                    {
                        withInTransit ??= colonists != null ? new List<Pawn>(colonists) : new List<Pawn>(4);
                        withInTransit.Add(rp);
                    }
                }
            }
            RecacheIdeoBelieverCountFromPawns(ideo, withInTransit ?? (IReadOnlyList<Pawn>?)colonists);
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
    private static readonly FieldInfo? PawnTrackerIdeoFieldRef =
        typeof(Pawn_IdeoTracker).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnTrackerPreviousIdeosFieldRef =
        typeof(Pawn_IdeoTracker).GetField("previousIdeos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PawnTrackerBabyIdeoExposureFieldRef =
        typeof(Pawn_IdeoTracker).GetField("babyIdeoExposure", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PreceptRoleMultiChosenPawnsCacheFieldRef =
        typeof(Precept_RoleMulti).GetField("chosenPawnsCache", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void CollectWorldObjectHeldPawns(
        WorldObjectsHolder? holder,
        List<Pawn> destination,
        HashSet<Pawn>? seen = null)
    {
        List<WorldObject>? all = holder?.AllWorldObjects;
        if (all == null || all.Count == 0)
            return;
        seen ??= new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
        List<Thing>? recursiveScratch = null;
        for (int i = 0; i < all.Count; i++)
        {
            WorldObject? wo = all[i];
            if (wo == null || wo is MapParent { HasMap: true })
                continue;
            if (wo is Caravan caravan)
            {
                List<Pawn>? cp = caravan.PawnsListForReading;
                if (cp != null)
                {
                    for (int p = 0; p < cp.Count; p++)
                    {
                        Pawn? pawn = cp[p];
                        if (pawn != null && seen.Add(pawn))
                            destination.Add(pawn);
                    }
                }
            }
            if (wo is IThingHolder thingHolder)
            {
                recursiveScratch ??= new List<Thing>(16);
                recursiveScratch.Clear();
                try
                {
                    ThingOwnerUtility.GetAllThingsRecursively(thingHolder, recursiveScratch, allowUnreal: false);
                }
                catch
                {
                    recursiveScratch.Clear();
                }
                for (int t = 0; t < recursiveScratch.Count; t++)
                {
                    if (recursiveScratch[t] is Pawn heldPawn && seen.Add(heldPawn))
                        destination.Add(heldPawn);
                }
            }
        }
    }

    internal static int RebindSinglePawnIdeoReferences(Pawn? pawn, IdeoManager? im)
    {
        Pawn_IdeoTracker? tracker = pawn?.ideo;
        List<Ideo>? ideos = im?.IdeosListForReading;
        if (tracker == null || ideos == null || ideos.Count == 0)
            return 0;
        int rebound = 0;
        if (PawnTrackerIdeoFieldRef?.GetValue(tracker) is Ideo curIdeo)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                Ideo? live = ideos[i];
                if (live != null && live.id == curIdeo.id)
                {
                    if (!ReferenceEquals(curIdeo, live))
                    {
                        PawnTrackerIdeoFieldRef.SetValue(tracker, live);
                        rebound++;
                    }
                    break;
                }
            }
        }
        if (PawnTrackerPreviousIdeosFieldRef?.GetValue(tracker) is List<Ideo> prevList)
        {
            for (int j = prevList.Count - 1; j >= 0; j--)
            {
                Ideo? prev = prevList[j];
                if (prev == null) continue;
                for (int i = 0; i < ideos.Count; i++)
                {
                    Ideo? live = ideos[i];
                    if (live != null && live.id == prev.id)
                    {
                        if (!ReferenceEquals(prev, live))
                        {
                            prevList[j] = live;
                            rebound++;
                        }
                        break;
                    }
                }
            }
        }
        if (PawnTrackerBabyIdeoExposureFieldRef?.GetValue(tracker) is List<Pawn_IdeoTracker.IdeoExposureWeight> expList)
        {
            for (int j = expList.Count - 1; j >= 0; j--)
            {
                Pawn_IdeoTracker.IdeoExposureWeight? exp = expList[j];
                if (exp?.ideo == null) continue;
                for (int i = 0; i < ideos.Count; i++)
                {
                    Ideo? live = ideos[i];
                    if (live != null && live.id == exp.ideo.id)
                    {
                        if (!ReferenceEquals(exp.ideo, live))
                        {
                            exp.ideo = live;
                            rebound++;
                        }
                        break;
                    }
                }
            }
        }
        return rebound;
    }

    internal static int RebindPawnRoleAndLeaderReferences(Pawn? replacementPawn)
    {
        if (replacementPawn == null || Current.Game?.World == null)
            return 0;
        int targetId = replacementPawn.thingIDNumber;
        int rebound = RebindSinglePawnIdeoReferences(replacementPawn, Find.IdeoManager);
        bool roleRebound = false;

        List<Ideo>? ideos = Find.IdeoManager?.IdeosListForReading;
        if (ideos != null)
        {
            for (int m = 0; m < ideos.Count; m++)
            {
                List<Precept>? precepts = ideos[m]?.PreceptsListForReading;
                if (precepts == null) continue;
                for (int n = 0; n < precepts.Count; n++)
                {
                    if (precepts[n] is Precept_RoleSingle roleSingle &&
                        roleSingle.chosenPawn?.pawn != null &&
                        roleSingle.chosenPawn.pawn.thingIDNumber == targetId)
                    {
                        if (!ReferenceEquals(roleSingle.chosenPawn.pawn, replacementPawn))
                        {
                            roleSingle.chosenPawn.pawn = replacementPawn;
                            rebound++;
                            roleRebound = true;
                        }
                        RebindRoleInstanceAbilities(roleSingle, roleSingle.chosenPawn, replacementPawn);
                    }
                    else if (precepts[n] is Precept_RoleMulti roleMulti)
                    {
                        if (roleMulti.chosenPawns != null)
                        {
                            for (int num = 0; num < roleMulti.chosenPawns.Count; num++)
                            {
                                IdeoRoleInstance? inst = roleMulti.chosenPawns[num];
                                if (inst?.pawn != null && inst.pawn.thingIDNumber == targetId)
                                {
                                    if (!ReferenceEquals(inst.pawn, replacementPawn))
                                    {
                                        inst.pawn = replacementPawn;
                                        rebound++;
                                        roleRebound = true;
                                    }
                                    RebindRoleInstanceAbilities(roleMulti, inst, replacementPawn);
                                }
                            }
                        }
                        if (PreceptRoleMultiChosenPawnsCacheFieldRef?.GetValue(roleMulti) is List<IdeoRoleInstance> cachedRolePawns)
                        {
                            for (int num = 0; num < cachedRolePawns.Count; num++)
                            {
                                IdeoRoleInstance? cachedInst = cachedRolePawns[num];
                                if (cachedInst?.pawn != null && cachedInst.pawn.thingIDNumber == targetId)
                                {
                                    if (!ReferenceEquals(cachedInst.pawn, replacementPawn))
                                    {
                                        cachedInst.pawn = replacementPawn;
                                        rebound++;
                                    }
                                    RebindRoleInstanceAbilities(roleMulti, cachedInst, replacementPawn);
                                }
                            }
                        }
                    }
                }
            }
        }

        List<Faction>? allFactions = Find.FactionManager?.AllFactionsListForReading;
        if (allFactions != null)
        {
            for (int f = 0; f < allFactions.Count; f++)
            {
                Faction? faction = allFactions[f];
                if (faction?.leader != null && faction.leader.thingIDNumber == targetId && !ReferenceEquals(faction.leader, replacementPawn))
                {
                    faction.leader = replacementPawn;
                    rebound++;
                }
            }
        }

        if (roleRebound)
        {
            try { replacementPawn.abilities?.Notify_TemporaryAbilitiesChanged(); } catch { }
            try { replacementPawn.Notify_DisabledWorkTypesChanged(); } catch { }
            try { replacementPawn.apparel?.Notify_RoleChanged(); } catch { }
        }
        return rebound;

        static void RebindRoleInstanceAbilities(Precept_Role role, IdeoRoleInstance? instance, Pawn pawn)
        {
            if (instance == null) return;
            instance.sourceRole = role;
            if (instance.abilities == null) return;
            for (int a = 0; a < instance.abilities.Count; a++)
            {
                Ability? ability = instance.abilities[a];
                if (ability == null) continue;
                ability.pawn = pawn;
                try
                {
                    Verb? v = ability.verb;
                    if (v != null)
                        v.caster = pawn;
                }
                catch { }
                ability.sourcePrecept = role;
            }
        }
    }
    private static readonly FieldInfo? ZoneHiddenFieldRef =
        typeof(Zone).GetField("hidden", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ZoneBaseLabelFieldRef =
        typeof(Zone).GetField("baseLabel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ZoneGrowingPlantDefFieldRef =
        typeof(Zone_Growing).GetField("plantDefToGrow", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ZoneMaterialIntField =
        typeof(Zone).GetField("materialInt", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly record struct CachedZoneFingerprint(Zone Zone, string SingleZoneXml, ulong LiveStateSig);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneManager, Dictionary<(int Id, Type ZoneType), CachedZoneFingerprint>> _zoneXmlFingerprints = new();

    private static void MixStringFnv1a(ref ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            SyncHash.Mix(ref h, 0u);
            return;
        }
        SyncHash.Mix(ref h, (uint)s.Length);
        for (int i = 0; i < s.Length; i++)
            SyncHash.Mix(ref h, s[i]);
    }

    internal static ulong ComputeSingleZoneLiveSignature(Zone zone)
    {
        if (zone == null) return 0uL;
        ulong h = SyncHash.OffsetBasis;
        SyncHash.Mix(ref h, (uint)zone.ID);
        SyncHash.Mix(ref h, ZoneHiddenFieldRef?.GetValue(zone) is true);
        SyncHash.MixFloatBits(ref h, zone.color.r);
        SyncHash.MixFloatBits(ref h, zone.color.g);
        SyncHash.MixFloatBits(ref h, zone.color.b);
        SyncHash.MixFloatBits(ref h, zone.color.a);
        MixStringFnv1a(ref h, zone.label);
        MixStringFnv1a(ref h, ZoneBaseLabelFieldRef?.GetValue(zone) as string);
        if (zone.cells is { } cells)
        {
            SyncHash.Mix(ref h, (uint)cells.Count);
            for (int i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                SyncHash.Mix(ref h, (uint)c.x);
                SyncHash.Mix(ref h, (uint)c.y);
                SyncHash.Mix(ref h, (uint)c.z);
            }
        }
        if (zone is IStoreSettingsParent storeParent && storeParent.GetStoreSettings() is { } ss)
        {
            SyncHash.Mix(ref h, (uint)ss.Priority);
            if (ss.filter is { } tf)
            {
                SyncHash.Mix(ref h, (uint)tf.AllowedDefCount);
                var hp = tf.AllowedHitPointsPercents;
                SyncHash.MixFloatBits(ref h, hp.min);
                SyncHash.MixFloatBits(ref h, hp.max);
                var qual = tf.AllowedQualityLevels;
                SyncHash.Mix(ref h, (uint)qual.min);
                SyncHash.Mix(ref h, (uint)qual.max);
                foreach (var def in tf.AllowedThingDefs)
                {
                    if (def != null)
                        SyncHash.Mix(ref h, def.shortHash);
                }
            }
        }
        if (zone is Zone_Growing zgPlant)
        {
            var rawPlant = ZoneGrowingPlantDefFieldRef?.GetValue(zgPlant) as ThingDef;
            MixStringFnv1a(ref h, rawPlant?.defName);
        }
        else if (zone is IPlantToGrowSettable pg)
        {
            try { MixStringFnv1a(ref h, pg.GetPlantDefToGrow()?.defName); }
            catch { SyncHash.Mix(ref h, 0u); }
        }
        if (zone is Zone_Growing zg)
            SyncHash.Mix(ref h, (uint)((zg.allowSow ? 1 : 0) | (zg.allowCut ? 2 : 0)));
        if (zone is Zone_Fishing zf)
        {
            SyncHash.Mix(ref h, (uint)zf.repeatMode);
            SyncHash.Mix(ref h, (uint)zf.repeatCount);
            SyncHash.Mix(ref h, (uint)zf.targetCount);
            SyncHash.MixFloatBits(ref h, zf.targetPopulationPct);
            SyncHash.Mix(ref h, (uint)((zf.pauseWhenSatisfied ? 1 : 0) | (zf.Allowed ? 2 : 0)));
            SyncHash.Mix(ref h, (uint)zf.unpauseAtCount);
        }
        return h;
    }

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
        var deregisteredOld = new List<Zone>();

        if (TryParseZoneEntries(xml, out var parsedEntries))
        {
            var zoneCache = _zoneXmlFingerprints.GetValue(zoneManager, static _ => new Dictionary<(int, Type), CachedZoneFingerprint>());
            var oldZones = zoneManager.AllZones;
            var parsedXmlByKey = new Dictionary<(int Id, Type Type), string>(parsedEntries.Count);
            for (int i = 0; i < parsedEntries.Count; i++)
                parsedXmlByKey[(parsedEntries[i].Id, parsedEntries[i].ZoneType)] = parsedEntries[i].SingleZoneXml;

            var existingByIdAndType = new Dictionary<(int Id, Type Type), Zone>(oldZones.Count);
            var unchangedKeys = new HashSet<(int Id, Type Type)>();
            var dirtyCells = new HashSet<IntVec3>();
            for (int i = 0; i < oldZones.Count; i++)
            {
                var oz = oldZones[i];
                if (oz == null) continue;
                var zKey = (oz.ID, oz.GetType());
                existingByIdAndType[zKey] = oz;

                if (!parsedXmlByKey.TryGetValue(zKey, out string? incomingSingleXml))
                {
                    if (oz.cells != null)
                    {
                        for (int c = 0; c < oz.cells.Count; c++)
                            dirtyCells.Add(oz.cells[c]);
                    }
                    // Deregister deleted zones BEFORE removing retained haul destinations or running
                    // PostLoadInit on new zones: oz is still registered in HaulDestinationManager so
                    // Zone.PostDeregister() cleanly removes it (zero "isn't registered" Log.Error)
                    // and clears groupGrid before any replacement zone claims the same cells.
                    try
                    {
                        oz.PostDeregister();
                        deregisteredOld.Add(oz);
                    }
                    catch (Exception ex)
                    {
                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch3", ex);
                    }
                }
                else if (zoneCache.TryGetValue(zKey, out var cachedFp) &&
                         ReferenceEquals(cachedFp.Zone, oz) &&
                         string.Equals(cachedFp.SingleZoneXml, incomingSingleXml, StringComparison.Ordinal) &&
                         cachedFp.LiveStateSig == ComputeSingleZoneLiveSignature(oz))
                {
                    // R629: Unchanged zone (including its 60-90 KB 589-mod ThingFilter) requires zero Scribe reload,
                    // zero HaulDestinationManager churn, and zero MapMeshFlagDefOf.Zone dirtying.
                    unchangedKeys.Add(zKey);
                }
                else
                {
                    if (oz.cells != null)
                    {
                        for (int c = 0; c < oz.cells.Count; c++)
                            dirtyCells.Add(oz.cells[c]);
                    }
                    if (haulMgr != null &&
                        oz is IHaulDestination hd &&
                        haulMgr.AllHaulDestinationsListForReading.Contains(hd))
                    {
                        haulMgr.RemoveHaulDestination(hd);
                        removed.Add(hd);
                    }
                }
            }

            var matchedOld = new HashSet<Zone>(ReferenceEqualityComparer.Instance);
            var nextZones = new List<Zone>(parsedEntries.Count);
            var refreshedZones = new List<(Zone Zone, string SingleZoneXml)>(parsedEntries.Count);
            bool structureChanged = deregisteredOld.Count > 0;
            bool anyCellsOrOrderChanged = deregisteredOld.Count > 0 || oldZones.Count != parsedEntries.Count;
            bool allOk = true;

            for (int i = 0; i < parsedEntries.Count; i++)
            {
                var (zoneType, id, singleXml) = parsedEntries[i];
                var zKey = (id, zoneType);
                Zone? targetZone;
                bool isExisting = existingByIdAndType.TryGetValue(zKey, out targetZone) && targetZone != null;
                if (!isExisting)
                {
                    targetZone = Activator.CreateInstance(zoneType, nonPublic: true) as Zone;
                    if (targetZone == null) { allOk = false; break; }
                    targetZone.zoneManager = zoneManager;
                    structureChanged = true;
                    anyCellsOrOrderChanged = true;
                }
                else
                {
                    matchedOld.Add(targetZone!);
                    if (i >= oldZones.Count || !ReferenceEquals(oldZones[i], targetZone))
                        anyCellsOrOrderChanged = true;
                }

                if (isExisting && unchangedKeys.Contains(zKey))
                {
                    nextZones.Add(targetZone!);
                    continue;
                }

                anyCellsOrOrderChanged = true;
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
                refreshedZones.Add((targetZone, singleXml));
                nextZones.Add(targetZone);
            }

            if (allOk)
            {
                for (int i = 0; i < oldZones.Count; i++)
                {
                    var oz = oldZones[i];
                    if (oz == null || matchedOld.Contains(oz)) continue;
                    structureChanged = true;
                    anyCellsOrOrderChanged = true;
                    if (!deregisteredOld.Contains(oz))
                    {
                        try { oz.PostDeregister(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch3", ex); }
                    }
                    if (selector != null && ReferenceEquals(selector.SelectedZone, oz))
                        selector.ClearSelection();
                }

                if (anyCellsOrOrderChanged)
                {
                    oldZones.Clear();
                    oldZones.AddRange(nextZones);
                    ZoneManagerRebuildZoneGridMethod?.Invoke(zoneManager, null);
                }

                // Prune deleted keys from fingerprint cache and update only refreshed/added zones.
                if (deregisteredOld.Count > 0 || structureChanged)
                {
                    var staleKeys = new List<(int Id, Type ZoneType)>();
                    foreach (var kv in zoneCache)
                    {
                        if (!parsedXmlByKey.ContainsKey(kv.Key))
                            staleKeys.Add(kv.Key);
                    }
                    for (int i = 0; i < staleKeys.Count; i++)
                        zoneCache.Remove(staleKeys[i]);
                }
                for (int i = 0; i < refreshedZones.Count; i++)
                {
                    var (rz, rXml) = refreshedZones[i];
                    zoneCache[(rz.ID, rz.GetType())] = new CachedZoneFingerprint(rz, rXml, ComputeSingleZoneLiveSignature(rz));
                }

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

            // Roll back partial deregistrations before falling back to full ZoneManager refresh.
            for (int i = 0; i < deregisteredOld.Count; i++)
            {
                try { deregisteredOld[i].PostRegister(); } catch { }
            }
        }

        if (haulMgr != null)
        {
            var oldZones = zoneManager.AllZones;
            for (int i = 0; i < oldZones.Count; i++)
            {
                if (oldZones[i] is IHaulDestination hd &&
                    haulMgr.AllHaulDestinationsListForReading.Contains(hd))
                {
                    haulMgr.RemoveHaulDestination(hd);
                    if (!removed.Contains(hd))
                        removed.Add(hd);
                }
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

    internal readonly record struct LordRefreshTimingSnapshot(
        double UnbindMs,
        double DeserializeMs,
        double GraphRebuildMs,
        double RebindMs,
        double TotalMs,
        int GcGen0Delta,
        int GcGen1Delta,
        int GcGen2Delta,
        long AllocBytes,
        int TotalLords,
        int KeptUnchangedCount,
        int ChangedOrAddedCount,
        int RemovedCount,
        bool UsedIncrementalPath,
        bool UsedFullFallback);

    internal readonly record struct ParsedLordEntry(
        int LoadId,
        string LiOuterXml,
        string StructuralXml,
        int TicksInToil,
        int LastPawnHarmTick,
        (int TriggerIndex, int TicksPassed)[]? TriggerTicks);

    private sealed class LordStencilDrawersCache
    {
        public bool HasValue;
        public bool HasField;
        public string? OuterXml;
    }

    private static System.Runtime.CompilerServices.ConditionalWeakTable<Verse.AI.Group.LordManager, Dictionary<int, (Verse.AI.Group.Lord Lord, string StructuralXml)>> _lordXmlFingerprints = new();
    private static System.Runtime.CompilerServices.ConditionalWeakTable<Verse.AI.Group.LordManager, LordStencilDrawersCache> _lordStencilDrawersCache = new();
    internal static LordRefreshTimingSnapshot LastLordRefreshTiming { get; private set; }
    internal static LordRefreshTimingSnapshot PeakLordRefreshTiming { get; private set; }

    internal static void ResetLordRefreshState()
    {
        _lordXmlFingerprints = new();
        _lordStencilDrawersCache = new();
        LastLordRefreshTiming = default;
        PeakLordRefreshTiming = default;
    }

    private sealed class PartialLordBatchProxy : IExposable
    {
        public readonly Verse.AI.Group.LordManager Manager;
        public List<Verse.AI.Group.Lord>? LoadedLords;
        public List<StencilDrawerForCells>? LoadedStencilDrawers;

        public PartialLordBatchProxy(Verse.AI.Group.LordManager manager) => Manager = manager;

        public void ExposeData()
        {
            Scribe_Collections.Look(ref LoadedLords, "lords", LookMode.Deep);
            Scribe_Collections.Look(ref LoadedStencilDrawers, "stencilDrawers", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.LoadingVars && LoadedLords != null)
            {
                for (int i = 0; i < LoadedLords.Count; i++)
                {
                    if (LoadedLords[i] != null)
                        LoadedLords[i].lordManager = Manager;
                }
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit && LoadedLords != null)
            {
                for (int j = 0; j < LoadedLords.Count; j++)
                {
                    if (LoadedLords[j] != null)
                        Find.SignalManager?.RegisterReceiver(LoadedLords[j]);
                }
            }
        }
    }

    public static bool TryRefreshLordManagerInPlace(Verse.AI.Group.LordManager? lordManager, string xml, Map? targetMap)
    {
        if (lordManager == null || targetMap == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        long totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);

        // Lord.SetJob recreates the graph during PostLoadInit. A missing faction
        // changes the graph itself, making saved positional trigger data unsafe.
        // Reject an incomplete update before unregistering the previous lords.
        if (xml.Contains("Faction_", StringComparison.Ordinal) &&
            !LordFactionsReady(xml, Find.FactionManager.AllFactionsListForReading)) return false;

        // R5-06: Attempt stable-loadID incremental Lord refresh first so unchanged Lords preserve
        // their live instance, StateGraph, curLordToil, and SignalManager subscription without teardown.
        if (TryRefreshLordManagerIncremental(lordManager, xml, targetMap, totalStart, allocStart, gc0, gc1, gc2, out bool incResult))
            return incResult;

        return RefreshLordManagerFullFallback(lordManager, xml, targetMap, totalStart, allocStart, gc0, gc1, gc2);
    }

    private static void RecordLordTiming(LordRefreshTimingSnapshot snap)
    {
        LastLordRefreshTiming = snap;
        if (snap.TotalMs >= PeakLordRefreshTiming.TotalMs)
            PeakLordRefreshTiming = snap;
    }

    internal static bool TryParseIncomingLordsByLoadId(string xml, out List<ParsedLordEntry> incoming) =>
        TryParseIncomingLordsByLoadId(xml, out incoming, out _, out _);

    internal static bool TryParseIncomingLordsByLoadId(
        string xml,
        out List<ParsedLordEntry> incoming,
        out bool hasStencilDrawers,
        out string? stencilDrawersOuterXml)
    {
        incoming = new List<ParsedLordEntry>();
        hasStencilDrawers = false;
        stencilDrawersOuterXml = null;
        XmlDocument doc;
        try { doc = LoadXmlSafe(xml); }
        catch { return false; }

        var root = doc.DocumentElement;
        if (root == null) return false;
        XmlElement? targetEl = root["target"] ?? root;
        XmlElement? stencilEl = targetEl["stencilDrawers"];
        if (stencilEl != null)
        {
            hasStencilDrawers = true;
            stencilDrawersOuterXml = stencilEl.OuterXml;
        }
        XmlElement? lordsEl = targetEl["lords"];
        if (lordsEl == null) return false;
        if (string.Equals(lordsEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
            return true;

        var seenIds = new HashSet<int>();
        for (XmlNode? n = lordsEl.FirstChild; n != null; n = n.NextSibling)
        {
            if (n is not XmlElement li || !string.Equals(li.Name, "li", StringComparison.Ordinal))
                continue;
            if (string.Equals(li.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
                return false;

            // Preserve verbatim OuterXml for full Scribe deserialization whenever a structural delta runs.
            string liOuterXml = li.OuterXml;

            // Scribe_Values.Look(ref loadID, "loadID", 0) omits <loadID> when loadID == 0.
            int loadId = 0;
            XmlElement? loadIdEl = li["loadID"];
            if (loadIdEl != null)
            {
                string idText = loadIdEl.InnerText.Trim();
                if (string.IsNullOrEmpty(idText) ||
                    !int.TryParse(idText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out loadId) ||
                    loadId < 0)
                {
                    return false;
                }
                if (loadId == 0)
                    li.RemoveChild(loadIdEl);
            }
            if (!seenIds.Add(loadId))
                return false;

            // Separate monotonic tick scalars (ticksInToil default 0, lastPawnHarmTick default -99999,
            // and TriggerData_TicksPassed.ticksPassed default 0) from the structural StateGraph/LordJob XML.
            int ticksInToil = 0;
            if (li["ticksInToil"] is XmlElement ticksEl)
            {
                if (!int.TryParse(ticksEl.InnerText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ticksInToil))
                    return false;
                li.RemoveChild(ticksEl);
            }

            int lastPawnHarmTick = -99999;
            if (li["lastPawnHarmTick"] is XmlElement harmEl)
            {
                if (!int.TryParse(harmEl.InnerText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out lastPawnHarmTick))
                    return false;
                li.RemoveChild(harmEl);
            }

            List<(int TriggerIndex, int TicksPassed)>? triggerTicks = null;
            if (li["triggerData"] is XmlElement tdEl &&
                tdEl["keys"] is XmlElement keysEl &&
                (tdEl["values"] ?? tdEl["vals"]) is XmlElement valsEl)
            {
                var keyLis = new List<XmlElement>();
                for (XmlNode? kn = keysEl.FirstChild; kn != null; kn = kn.NextSibling)
                    if (kn is XmlElement kEl && string.Equals(kEl.Name, "li", StringComparison.Ordinal))
                        keyLis.Add(kEl);

                var valLis = new List<XmlElement>();
                for (XmlNode? vn = valsEl.FirstChild; vn != null; vn = vn.NextSibling)
                    if (vn is XmlElement vEl && string.Equals(vEl.Name, "li", StringComparison.Ordinal))
                        valLis.Add(vEl);

                if (keyLis.Count != valLis.Count)
                    return false;

                for (int t = 0; t < keyLis.Count; t++)
                {
                    var vLi = valLis[t];
                    string cls = vLi.GetAttribute("Class");
                    if (!string.Equals(cls, "TriggerData_TicksPassed", StringComparison.Ordinal) &&
                        !string.Equals(cls, "Verse.AI.Group.TriggerData_TicksPassed", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!int.TryParse(keyLis[t].InnerText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int trigIdx) ||
                        trigIdx < 0)
                    {
                        return false;
                    }
                    bool hasOnlyTicksPassed = true;
                    for (XmlNode? cn = vLi.FirstChild; cn != null; cn = cn.NextSibling)
                    {
                        if (cn is XmlElement ce && !string.Equals(ce.Name, "ticksPassed", StringComparison.Ordinal))
                        {
                            hasOnlyTicksPassed = false;
                            break;
                        }
                    }
                    if (!hasOnlyTicksPassed)
                        continue;

                    int ticksPassed = 0;
                    if (vLi["ticksPassed"] is XmlElement tpEl)
                    {
                        if (!int.TryParse(tpEl.InnerText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ticksPassed))
                            return false;
                        vLi.RemoveChild(tpEl);
                        if (!vLi.HasChildNodes)
                            vLi.IsEmpty = true;
                    }
                    (triggerTicks ??= new List<(int, int)>(2)).Add((trigIdx, ticksPassed));
                }
            }

            incoming.Add(new ParsedLordEntry(
                loadId,
                liOuterXml,
                li.OuterXml,
                ticksInToil,
                lastPawnHarmTick,
                triggerTicks?.ToArray()));
        }
        return true;
    }

    private static bool TryApplyLordVolatileTickStateInPlace(Verse.AI.Group.Lord liveLord, in ParsedLordEntry entry)
    {
        if (entry.TriggerTicks is { Length: > 0 } trigTicks)
        {
            var transitions = liveLord.Graph?.transitions;
            if (transitions == null)
                return false;

            for (int t = 0; t < trigTicks.Length; t++)
            {
                int targetIdx = trigTicks[t].TriggerIndex;
                Verse.AI.Group.Trigger? matched = null;
                int flatIdx = 0;
                for (int i = 0; i < transitions.Count && matched == null; i++)
                {
                    var triggers = transitions[i]?.triggers;
                    if (triggers == null) continue;
                    for (int j = 0; j < triggers.Count; j++)
                    {
                        if (flatIdx == targetIdx)
                        {
                            matched = triggers[j];
                            break;
                        }
                        flatIdx++;
                    }
                }
                if (matched?.data is not Verse.AI.Group.TriggerData_TicksPassed)
                    return false;
            }

            for (int t = 0; t < trigTicks.Length; t++)
            {
                var (targetIdx, ticksPassed) = trigTicks[t];
                int flatIdx = 0;
                for (int i = 0; i < transitions.Count; i++)
                {
                    var triggers = transitions[i]?.triggers;
                    if (triggers == null) continue;
                    bool applied = false;
                    for (int j = 0; j < triggers.Count; j++)
                    {
                        if (flatIdx == targetIdx)
                        {
                            if (triggers[j]?.data is Verse.AI.Group.TriggerData_TicksPassed td)
                                td.ticksPassed = ticksPassed;
                            applied = true;
                            break;
                        }
                        flatIdx++;
                    }
                    if (applied) break;
                }
            }
        }

        liveLord.ticksInToil = entry.TicksInToil;
        liveLord.lastPawnHarmTick = entry.LastPawnHarmTick;
        return true;
    }

    private static bool TryRefreshLordManagerIncremental(
        Verse.AI.Group.LordManager lordManager,
        string xml,
        Map targetMap,
        long totalStart,
        long allocStart,
        int gc0,
        int gc1,
        int gc2,
        out bool result)
    {
        result = false;
        long tParse0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!TryParseIncomingLordsByLoadId(xml, out var incoming, out bool hasStencilDrawers, out string? stencilDrawersOuterXml))
            return false;
        long tParse1 = System.Diagnostics.Stopwatch.GetTimestamp();

        // Check independent stencilDrawers field BEFORE unbinding any Lord.
        // On first baseline, explicit change, or missing cache, return false to run RefreshLordManagerFullFallback.
        if (!_lordStencilDrawersCache.TryGetValue(lordManager, out var stencilCache) ||
            !stencilCache.HasValue ||
            stencilCache.HasField != hasStencilDrawers ||
            !string.Equals(stencilCache.OuterXml, stencilDrawersOuterXml, StringComparison.Ordinal))
        {
            return false;
        }

        var fpMap = _lordXmlFingerprints.GetOrCreateValue(lordManager);
        var currentList = lordManager.lords ?? new List<Verse.AI.Group.Lord>();
        var existingById = new Dictionary<int, Verse.AI.Group.Lord>(currentList.Count);
        for (int i = 0; i < currentList.Count; i++)
        {
            var l = currentList[i];
            if (l == null || l.loadID < 0 || !existingById.TryAdd(l.loadID, l))
                return false;
        }

        // Lazily seed structural XML fingerprints from a pre-populated snapshot LordManager on its first packet
        // so initial post-snapshot updates never force an unnecessary full teardown/rebuild of all Lords.
        if (currentList.Count > 0 && fpMap.Count == 0)
        {
            if (TrySerializeExposable(lordManager, out string seedXml) &&
                TryParseIncomingLordsByLoadId(seedXml, out var seededBaseline))
            {
                for (int i = 0; i < seededBaseline.Count; i++)
                {
                    if (existingById.TryGetValue(seededBaseline[i].LoadId, out var existingLord))
                        fpMap[seededBaseline[i].LoadId] = (existingLord, seededBaseline[i].StructuralXml);
                }
            }
            if (fpMap.Count == 0)
                return false;
        }

        var incomingIds = new HashSet<int>(incoming.Count);
        var unchangedIds = new HashSet<int>();
        var deltaItems = new List<(int LoadId, string LiOuterXml)>();
        for (int i = 0; i < incoming.Count; i++)
        {
            var entry = incoming[i];
            int id = entry.LoadId;
            incomingIds.Add(id);
            if (existingById.TryGetValue(id, out var liveLord) &&
                fpMap.TryGetValue(id, out var cached) &&
                ReferenceEquals(cached.Lord, liveLord) &&
                string.Equals(cached.StructuralXml, entry.StructuralXml, StringComparison.Ordinal) &&
                TryApplyLordVolatileTickStateInPlace(liveLord, in entry))
            {
                unchangedIds.Add(id);
            }
            else
            {
                deltaItems.Add((id, entry.LiOuterXml));
            }
        }

        var removedLords = new List<Verse.AI.Group.Lord>();
        var mutatedOldLords = new List<Verse.AI.Group.Lord>();
        foreach (var (id, oldLord) in existingById)
        {
            if (!incomingIds.Contains(id)) removedLords.Add(oldLord);
            else if (!unchangedIds.Contains(id)) mutatedOldLords.Add(oldLord);
        }

        // Zero-change fast path: order/content checks only, zero unbind, zero graph rebuild!
        if (deltaItems.Count == 0 && removedLords.Count == 0)
        {
            var reordered = new List<Verse.AI.Group.Lord>(incoming.Count);
            for (int i = 0; i < incoming.Count; i++)
                reordered.Add(existingById[incoming[i].LoadId]);
            lordManager.lords = reordered;
            double totalZeroMs = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - totalStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double parseMs = (double)(tParse1 - tParse0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            RecordLordTiming(new LordRefreshTimingSnapshot(
                UnbindMs: 0,
                DeserializeMs: parseMs,
                GraphRebuildMs: 0,
                RebindMs: 0,
                TotalMs: totalZeroMs,
                GcGen0Delta: GC.CollectionCount(0) - gc0,
                GcGen1Delta: GC.CollectionCount(1) - gc1,
                GcGen2Delta: GC.CollectionCount(2) - gc2,
                AllocBytes: Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart),
                TotalLords: incoming.Count,
                KeptUnchangedCount: unchangedIds.Count,
                ChangedOrAddedCount: 0,
                RemovedCount: 0,
                UsedIncrementalPath: true,
                UsedFullFallback: false));
            result = true;
            return true;
        }

        long tUnbind0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var originalOrder = currentList.ToArray();
        var unboundLords = new List<Verse.AI.Group.Lord>(removedLords.Count + mutatedOldLords.Count);
        var previousPawnLords = new List<(Pawn Pawn, Verse.AI.Group.Lord Lord)>();

        void UnbindOne(Verse.AI.Group.Lord oldLord)
        {
            unboundLords.Add(oldLord);
            try { Find.SignalManager?.DeregisterReceiver(oldLord); }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch4", ex); }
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

        for (int i = 0; i < removedLords.Count; i++) UnbindOne(removedLords[i]);
        for (int i = 0; i < mutatedOldLords.Count; i++) UnbindOne(mutatedOldLords[i]);
        long tUnbind1 = System.Diagnostics.Stopwatch.GetTimestamp();

        var loadedById = new Dictionary<int, Verse.AI.Group.Lord>(deltaItems.Count);
        double deserMs = (double)(tParse1 - tParse0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double graphMs = 0;

        if (deltaItems.Count > 0)
        {
            var sb = new StringBuilder(deltaItems.Count * 512 + 64);
            sb.Append("<RimCoopSave><lords>");
            for (int i = 0; i < deltaItems.Count; i++)
                sb.Append(deltaItems[i].LiOuterXml);
            sb.Append("</lords></RimCoopSave>");

            var proxy = new PartialLordBatchProxy(lordManager);
            long tDeser0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool ok = TryRefreshExposableInPlace(proxy, sb.ToString(), targetMap);
            long tDeser1 = System.Diagnostics.Stopwatch.GetTimestamp();
            double batchLoadMs = (double)(tDeser1 - tDeser0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var scribeSnap = GetScribeTimingSnapshot();
            graphMs = Math.Min(batchLoadMs, scribeSnap.LastFinalizeMs);
            deserMs += Math.Max(0, batchLoadMs - graphMs);

            if (!ok || proxy.LoadedLords == null || proxy.LoadedLords.Count != deltaItems.Count)
            {
                if (proxy.LoadedLords != null)
                {
                    for (int i = 0; i < proxy.LoadedLords.Count; i++)
                    {
                        if (proxy.LoadedLords[i] != null)
                            try { Find.SignalManager?.DeregisterReceiver(proxy.LoadedLords[i]); } catch { }
                    }
                }
                RollbackUnboundLords(lordManager, originalOrder, unboundLords, previousPawnLords);
                result = false;
                return true; // Atomic rollback completed; report failure without leaving half-unbound state
            }

            for (int i = 0; i < proxy.LoadedLords.Count; i++)
            {
                var nl = proxy.LoadedLords[i];
                if (nl == null || !loadedById.TryAdd(nl.loadID, nl))
                {
                    for (int k = 0; k < proxy.LoadedLords.Count; k++)
                    {
                        if (proxy.LoadedLords[k] != null)
                            try { Find.SignalManager?.DeregisterReceiver(proxy.LoadedLords[k]); } catch { }
                    }
                    RollbackUnboundLords(lordManager, originalOrder, unboundLords, previousPawnLords);
                    result = false;
                    return true;
                }
                nl.lordManager = lordManager;
            }
        }

        // Reconcile ordered list, cross-Lord pawn migrations (preventing dual ownership on unchanged Lords), and fingerprints
        long tRebind0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var nextList = new List<Verse.AI.Group.Lord>(incoming.Count);
        for (int i = 0; i < incoming.Count; i++)
        {
            int id = incoming[i].LoadId;
            if (unchangedIds.Contains(id))
                nextList.Add(existingById[id]);
            else if (loadedById.TryGetValue(id, out var nl))
                nextList.Add(nl);
            else
            {
                RollbackUnboundLords(lordManager, originalOrder, unboundLords, previousPawnLords);
                result = false;
                return true;
            }
        }

        // Cross-Lord pawn migration: if a newly loaded/updated Lord now owns a Pawn that was previously in an unchanged Lord,
        // remove that Pawn from the unchanged Lord's ownedPawns and bind Pawn.lord uniquely to the new owner.
        foreach (var nl in loadedById.Values)
        {
            if (nl.ownedPawns == null) continue;
            for (int p = 0; p < nl.ownedPawns.Count; p++)
            {
                var pawn = nl.ownedPawns[p];
                if (pawn == null) continue;
                foreach (int uId in unchangedIds)
                {
                    var uLord = existingById[uId];
                    uLord.ownedPawns?.Remove(pawn);
                }
                PawnLordField?.SetValue(pawn, nl);
            }
        }

        lordManager.lords = nextList;
        TryRefreshLiveCrossRefDomainInPlace(lordManager);
        var activeSet = new HashSet<Verse.AI.Group.Lord>(nextList);
        if (PawnLordField != null)
        {
            IReadOnlyList<Pawn>? mapPawnsList = null;
            try { mapPawnsList = targetMap.mapPawns?.AllPawns; }
            catch { mapPawnsList = targetMap.mapPawns?.AllPawnsSpawned; }
            if (mapPawnsList != null)
            {
                for (int i = 0; i < mapPawnsList.Count; i++)
                {
                    var pawn = mapPawnsList[i];
                    if (pawn != null && PawnLordField.GetValue(pawn) is Verse.AI.Group.Lord curLord && !activeSet.Contains(curLord))
                        PawnLordField.SetValue(pawn, null);
                }
            }
        }

        fpMap.Clear();
        for (int i = 0; i < incoming.Count; i++)
            fpMap[incoming[i].LoadId] = (nextList[i], incoming[i].StructuralXml);

        long tRebind1 = System.Diagnostics.Stopwatch.GetTimestamp();
        RecordLordTiming(new LordRefreshTimingSnapshot(
            UnbindMs: (double)(tUnbind1 - tUnbind0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            DeserializeMs: deserMs,
            GraphRebuildMs: graphMs,
            RebindMs: (double)(tRebind1 - tRebind0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            TotalMs: (double)(tRebind1 - totalStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            GcGen0Delta: GC.CollectionCount(0) - gc0,
            GcGen1Delta: GC.CollectionCount(1) - gc1,
            GcGen2Delta: GC.CollectionCount(2) - gc2,
            AllocBytes: Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart),
            TotalLords: nextList.Count,
            KeptUnchangedCount: unchangedIds.Count,
            ChangedOrAddedCount: deltaItems.Count,
            RemovedCount: removedLords.Count,
            UsedIncrementalPath: true,
            UsedFullFallback: false));

        result = true;
        return true;
    }

    private static void RollbackUnboundLords(
        Verse.AI.Group.LordManager lordManager,
        Verse.AI.Group.Lord[] originalOrder,
        List<Verse.AI.Group.Lord> unboundLords,
        List<(Pawn Pawn, Verse.AI.Group.Lord Lord)> previousPawnLords)
    {
        lordManager.lords = new List<Verse.AI.Group.Lord>(originalOrder);
        for (int i = 0; i < unboundLords.Count; i++)
        {
            var oldLord = unboundLords[i];
            if (oldLord != null)
            {
                try { Find.SignalManager?.RegisterReceiver(oldLord); }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch5", ex); }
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
    }

    private static bool RefreshLordManagerFullFallback(
        Verse.AI.Group.LordManager lordManager,
        string xml,
        Map targetMap,
        long totalStart,
        long allocStart,
        int gc0,
        int gc1,
        int gc2)
    {
        long tUnbind0 = System.Diagnostics.Stopwatch.GetTimestamp();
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
        long tUnbind1 = System.Diagnostics.Stopwatch.GetTimestamp();

        if (!TryRefreshExposableInPlace(lordManager, xml, targetMap))
        {
            RollbackUnboundLords(lordManager, oldLords, new List<Verse.AI.Group.Lord>(oldLords), previousPawnLords);
            return false;
        }
        long tLoad1 = System.Diagnostics.Stopwatch.GetTimestamp();

        if (PawnLordField != null)
        {
            IReadOnlyList<Pawn>? allMapPawns = null;
            try { allMapPawns = targetMap.mapPawns?.AllPawns; }
            catch { allMapPawns = targetMap.mapPawns?.AllPawnsSpawned; }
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

        // Seed per-loadID structural XML fingerprints and independent stencilDrawers cache
        // ONLY after a clean full pass so subsequent updates take the O(delta) incremental path.
        if (TryParseIncomingLordsByLoadId(xml, out var seeded, out bool hasStencilDrawers, out string? stencilDrawersOuterXml) && lordManager.lords != null)
        {
            var fpMap = _lordXmlFingerprints.GetOrCreateValue(lordManager);
            fpMap.Clear();
            var byId = new Dictionary<int, Verse.AI.Group.Lord>(lordManager.lords.Count);
            for (int i = 0; i < lordManager.lords.Count; i++)
            {
                var l = lordManager.lords[i];
                if (l != null && l.loadID >= 0) byId[l.loadID] = l;
            }
            for (int i = 0; i < seeded.Count; i++)
            {
                if (byId.TryGetValue(seeded[i].LoadId, out var l))
                    fpMap[seeded[i].LoadId] = (l, seeded[i].StructuralXml);
            }
            var stencilCache = _lordStencilDrawersCache.GetOrCreateValue(lordManager);
            stencilCache.HasValue = true;
            stencilCache.HasField = hasStencilDrawers;
            stencilCache.OuterXml = stencilDrawersOuterXml;
        }

        long tRebind1 = System.Diagnostics.Stopwatch.GetTimestamp();
        double fullLoadMs = (double)(tLoad1 - tUnbind1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var scribeSnap = GetScribeTimingSnapshot();
        double graphMs = Math.Min(fullLoadMs, scribeSnap.LastFinalizeMs);
        RecordLordTiming(new LordRefreshTimingSnapshot(
            UnbindMs: (double)(tUnbind1 - tUnbind0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            DeserializeMs: Math.Max(0, fullLoadMs - graphMs),
            GraphRebuildMs: graphMs,
            RebindMs: (double)(tRebind1 - tLoad1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            TotalMs: (double)(tRebind1 - totalStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            GcGen0Delta: GC.CollectionCount(0) - gc0,
            GcGen1Delta: GC.CollectionCount(1) - gc1,
            GcGen2Delta: GC.CollectionCount(2) - gc2,
            AllocBytes: Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart),
            TotalLords: lordManager.lords?.Count ?? 0,
            KeptUnchangedCount: 0,
            ChangedOrAddedCount: lordManager.lords?.Count ?? 0,
            RemovedCount: oldLords.Length,
            UsedIncrementalPath: false,
            UsedFullFallback: true));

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

    private static readonly FieldInfo? MapLoadedFullThingsField =
        typeof(Map).GetField("loadedFullThings", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MapPortalPocketMapField =
        typeof(MapPortal).GetField("pocketMap", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static bool TryParsePortalLinkSpec(
        string? spec,
        out int portalMapId,
        out int portalThingId,
        out int pocketMapId,
        out int exitThingId)
    {
        portalMapId = -1;
        portalThingId = -1;
        pocketMapId = -1;
        exitThingId = -1;
        if (string.IsNullOrWhiteSpace(spec))
            return false;

        string[] parts = spec.Split('|');
        if (parts.Length != 4)
            return false;

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, inv, out portalMapId) || portalMapId < 0 ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out portalThingId) || portalThingId < 0 ||
            !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, inv, out pocketMapId) || pocketMapId < 0 ||
            !int.TryParse(parts[3], System.Globalization.NumberStyles.Integer, inv, out exitThingId) || exitThingId < -1)
        {
            portalMapId = -1;
            portalThingId = -1;
            pocketMapId = -1;
            exitThingId = -1;
            return false;
        }
        return true;
    }

    internal static int ApplyIncrementalPortalLinks(
        IReadOnlyList<string>? portalLinkSpecs,
        IList<Map> liveGameMaps,
        IReadOnlyList<Map> attachedMaps)
    {
        if (portalLinkSpecs == null || portalLinkSpecs.Count == 0 || liveGameMaps == null || attachedMaps == null || attachedMaps.Count == 0)
            return 0;

        var attachedById = new Dictionary<int, Map>(attachedMaps.Count);
        for (int i = 0; i < attachedMaps.Count; i++)
        {
            var m = attachedMaps[i];
            if (m != null && m.uniqueID >= 0)
                attachedById[m.uniqueID] = m;
        }

        int linked = 0;
        for (int i = 0; i < portalLinkSpecs.Count; i++)
        {
            if (!TryParsePortalLinkSpec(portalLinkSpecs[i], out int portalMapId, out int portalThingId, out int pocketMapId, out int exitThingId))
                continue;
            if (!attachedById.TryGetValue(pocketMapId, out var pocketMap))
                continue;

            Map? portalMap = null;
            for (int m = 0; m < liveGameMaps.Count; m++)
            {
                var cand = liveGameMaps[m];
                if (cand != null && !cand.Disposed && cand.uniqueID == portalMapId)
                {
                    portalMap = cand;
                    break;
                }
            }
            if (portalMap == null)
                continue;

            if (Core.EntityLookup.FindThingOnMap(portalMap, portalThingId) is not MapPortal portal)
                continue;

            MapPortalPocketMapField?.SetValue(portal, pocketMap);
            if (exitThingId >= 0 && Core.EntityLookup.FindThingOnMap(pocketMap, exitThingId) is PocketMapExit exit)
            {
                portal.exit = exit;
                if (exit.entrance == null)
                    exit.entrance = portal;
            }
            linked++;
        }
        return linked;
    }

    public static bool TryRefreshWorldObjectsInPlace(WorldObjectsHolder? holder, string xml, Map? targetMap)
    {
        if (holder == null || string.IsNullOrWhiteSpace(xml) || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        return TryRefreshWorldObjectsCore(holder, () => TryRefreshExposableInPlace(holder, xml, targetMap));
    }

    internal static bool TryRefreshWorldObjectsElementInPlace(WorldObjectsHolder? holder, XmlElement? element)
    {
        if (holder == null || element == null || Scribe.mode != LoadSaveMode.Inactive)
            return false;

        return TryRefreshWorldObjectsCore(holder, () => TryRefreshExposableElementInPlace(holder, element, targetMap: null));
    }

    private static bool TryRefreshWorldObjectsCore(WorldObjectsHolder holder, Func<bool> refreshAction)
    {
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

        bool ok = refreshAction();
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

    internal static bool TryParseMapIdSetCsv(string? csv, HashSet<int> destination)
    {
        destination.Clear();
        if (string.IsNullOrWhiteSpace(csv))
            return false;

        string[] parts = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id) || id < 0)
            {
                destination.Clear();
                return false;
            }
            destination.Add(id);
        }
        return destination.Count > 0;
    }

    internal static bool DoesClientBaseMapTopologyMatch(
        IReadOnlyCollection<int> actualClientMapIds,
        IReadOnlySet<int> expectedBaseMapIds,
        IReadOnlySet<int> expectedAddedMapIds)
    {
        if (actualClientMapIds == null || expectedBaseMapIds == null || expectedAddedMapIds == null)
            return false;
        if (expectedBaseMapIds.Count == 0 || expectedAddedMapIds.Count == 0)
            return false;
        if (actualClientMapIds.Count != expectedBaseMapIds.Count)
            return false;

        foreach (int actualId in actualClientMapIds)
        {
            if (!expectedBaseMapIds.Contains(actualId) || expectedAddedMapIds.Contains(actualId))
                return false;
        }
        return true;
    }

    internal static bool TryApplyIncrementalAddMapPayload(
        byte[] utf8XmlBytes,
        bool sanitizeXmlNodes,
        IList<Map> liveGameMaps,
        out List<Map> attachedMaps,
        out int snapshotCurrentMapId,
        out string failureReason,
        Action<Pawn, Map>? prepareLoadedPawnBeforeSpawn = null)
    {
        attachedMaps = new List<Map>();
        snapshotCurrentMapId = -1;
        failureReason = string.Empty;

        if (utf8XmlBytes == null || utf8XmlBytes.Length == 0 || liveGameMaps == null || Scribe.mode != LoadSaveMode.Inactive)
        {
            failureReason = "invalid_preconditions";
            return false;
        }

        XmlDocument doc;
        try
        {
            using var ms = new System.IO.MemoryStream(utf8XmlBytes, writable: false);
            using var reader = new XmlTextReader(ms)
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            doc = new XmlDocument { XmlResolver = null };
            doc.Load(reader);
        }
        catch (Exception ex)
        {
            failureReason = $"xml_parse_failed:{ex.GetType().Name}";
            return false;
        }

        if (doc.DocumentElement is not { Name: "rimcoopAddMap" } root)
        {
            failureReason = "unexpected_root_element";
            return false;
        }

        var expectedBaseIds = new HashSet<int>();
        var expectedAddedIds = new HashSet<int>();
        if (!TryParseMapIdSetCsv(root["baseMapIds"]?.InnerText, expectedBaseIds) ||
            !TryParseMapIdSetCsv(root["addedMapIds"]?.InnerText, expectedAddedIds))
        {
            failureReason = "invalid_map_id_manifest";
            return false;
        }

        var actualClientIds = new HashSet<int>();
        for (int i = 0; i < liveGameMaps.Count; i++)
        {
            var existing = liveGameMaps[i];
            if (existing != null && !existing.Disposed)
                actualClientIds.Add(existing.uniqueID);
        }
        if (!DoesClientBaseMapTopologyMatch(actualClientIds, expectedBaseIds, expectedAddedIds))
        {
            failureReason = $"base_topology_mismatch(actual={string.Join(",", actualClientIds)},expected={string.Join(",", expectedBaseIds)})";
            return false;
        }

        if (!int.TryParse(root["currentMapId"]?.InnerText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out snapshotCurrentMapId))
            snapshotCurrentMapId = -1;

        if (sanitizeXmlNodes)
        {
            SanitizeUnnumberedThingRefsInXml(root);
            PruneNullDictionaryKeyEntriesInXml(root);
        }

        if (root["uniqueIDsManager"] is XmlElement uidsEl && Current.Game?.uniqueIDsManager != null)
        {
            if (!TryRefreshExposableElementInPlace(Current.Game.uniqueIDsManager, uidsEl, targetMap: null))
            {
                failureReason = "unique_ids_refresh_failed";
                return false;
            }
        }

        if (root["worldObjects"] is XmlElement worldObjectsEl)
        {
            if (Find.WorldObjects == null || !TryRefreshWorldObjectsElementInPlace(Find.WorldObjects, worldObjectsEl))
            {
                failureReason = "world_objects_refresh_failed";
                return false;
            }
            InvalidateLiveCrossReferenceCache();
        }

        if (root["addedMaps"] == null)
        {
            failureReason = "missing_added_maps_node";
            return false;
        }

        ProgramState prevState = Current.ProgramState;
        var newlyAddedToGame = new List<Map>(expectedAddedIds.Count);
        var newlyAddedPocketParents = new List<PocketMapParent>();
        List<string>? portalLinkSpecs = null;
        var worldPocketMaps = Current.Game?.World?.pocketMaps;
        using var postLongEventScope = BeginDeferredPostLongEventScope();
        using var mirrorScope = ClientScribeScopeHook?.Invoke();
        using var batchScope = BeginCrossRefBatchScope(CrossRefBatchMode.MirrorIncremental);
        try
        {
            if (prevState == ProgramState.Playing)
                Current.ProgramState = ProgramState.MapInitializing;

            Scribe.loader.curXmlParent = root;
            Scribe.loader.curParent = null;
            Scribe.loader.curPathRelToParent = null;
            Scribe.mode = LoadSaveMode.LoadingVars;

            if (root["addedPocketMapParents"] != null)
            {
                List<PocketMapParent>? deserializedPocketParents = null;
                Scribe_Collections.Look(ref deserializedPocketParents, "addedPocketMapParents", LookMode.Deep);
                if (deserializedPocketParents != null)
                {
                    for (int i = 0; i < deserializedPocketParents.Count; i++)
                    {
                        var pmp = deserializedPocketParents[i];
                        if (pmp == null) continue;
                        newlyAddedPocketParents.Add(pmp);
                    }
                }
            }

            if (root["portalLinks"] != null)
            {
                Scribe_Collections.Look(ref portalLinkSpecs, "portalLinks", LookMode.Value);
            }

            List<Map>? deserializedMaps = null;
            Scribe_Collections.Look(ref deserializedMaps, "addedMaps", LookMode.Deep);
            if (deserializedMaps == null || deserializedMaps.Count != expectedAddedIds.Count)
            {
                Scribe.ForceStop();
                failureReason = "deserialized_map_count_mismatch";
                return false;
            }

            for (int i = 0; i < deserializedMaps.Count; i++)
            {
                var m = deserializedMaps[i];
                if (m == null || !expectedAddedIds.Contains(m.uniqueID))
                {
                    Scribe.ForceStop();
                    failureReason = "deserialized_map_id_mismatch";
                    return false;
                }
            }

            if (worldPocketMaps != null && newlyAddedPocketParents.Count > 0)
            {
                for (int i = 0; i < newlyAddedPocketParents.Count; i++)
                {
                    var pmp = newlyAddedPocketParents[i];
                    bool exists = false;
                    for (int j = 0; j < worldPocketMaps.Count; j++)
                    {
                        var cur = worldPocketMaps[j];
                        if (ReferenceEquals(cur, pmp) || (cur != null && pmp.ID >= 0 && cur.ID == pmp.ID))
                        {
                            worldPocketMaps[j] = pmp;
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                        worldPocketMaps.Add(pmp);
                }
            }

            for (int i = 0; i < deserializedMaps.Count; i++)
            {
                var m = deserializedMaps[i];
                liveGameMaps.Add(m);
                newlyAddedToGame.Add(m);
            }

            SeedLiveCrossReferenceDirectory(targetMap: null);
            PrepareCrossReferencingExposablesBeforeFinalize(Scribe.loader.crossRefs);
            SanitizeCrossRefsBatchBeforeFinalize(
                Scribe.loader.crossRefs,
                includeMirrorPolicies: true,
                mode: CrossRefBatchMode.MirrorIncremental);
            Scribe.loader.FinalizeLoading();

            for (int i = 0; i < newlyAddedToGame.Count; i++)
            {
                var m = newlyAddedToGame[i];
                if (MapLoadedFullThingsField?.GetValue(m) is List<Thing> fullThings)
                {
                    for (int t = 0; t < fullThings.Count; t++)
                    {
                        if (fullThings[t] is Pawn prePawn)
                        {
                            TryConsumeRecentlyDespawnedDifferentPawn(prePawn.GetUniqueLoadID(), prePawn);
                            prepareLoadedPawnBeforeSpawn?.Invoke(prePawn, m);
                        }
                    }
                }
            }

            for (int i = 0; i < newlyAddedToGame.Count; i++)
            {
                var m = newlyAddedToGame[i];
                m.FinalizeLoading();
                m.Parent?.FinalizeLoading();
            }

            ApplyIncrementalPortalLinks(portalLinkSpecs, liveGameMaps, newlyAddedToGame);
            ReconcileRefreshedWorldObjects(Find.WorldObjects);
            ReconcilePocketMaps(worldPocketMaps, Find.WorldObjects?.AllWorldObjects, liveGameMaps);
            InvalidateLiveCrossReferenceCache();

            batchScope.MarkSucceeded();
            postLongEventScope.MarkSucceeded();
            attachedMaps = newlyAddedToGame;
            return true;
        }
        catch (Exception ex)
        {
            ClearCrossRefSanitizationStamp();
            Scribe.ForceStop();
            for (int i = newlyAddedToGame.Count - 1; i >= 0; i--)
            {
                var m = newlyAddedToGame[i];
                liveGameMaps.Remove(m);
                try { m.Dispose(); } catch { }
            }
            if (worldPocketMaps != null && newlyAddedPocketParents.Count > 0)
            {
                for (int i = 0; i < newlyAddedPocketParents.Count; i++)
                    worldPocketMaps.Remove(newlyAddedPocketParents[i]);
            }
            InvalidateLiveCrossReferenceCache();
            failureReason = $"{ex.GetType().Name}:{ex.Message}";
            return false;
        }
        finally
        {
            if (Current.ProgramState != prevState)
                Current.ProgramState = prevState;
        }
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

        if (liveMaps != null)
        {
            for (int m = 0; m < liveMaps.Count; m++)
            {
                if (liveMaps[m]?.info?.parent is PocketMapParent mapPmp && seen.Add(mapPmp))
                {
                    pocketMaps.Add(mapPmp);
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
        }

        var heldPawns = new List<Pawn>();
        CollectWorldObjectHeldPawns(holder, heldPawns);
        HashSet<Ideo>? dirtyIdeos = null;
        for (int p = 0; p < heldPawns.Count; p++)
        {
            var pawn = heldPawns[p];
            if (pawn == null)
                continue;

            if (playerFaction != null && pawn.Faction != null && pawn.Faction.loadID == playerFaction.loadID && !ReferenceEquals(pawn.Faction, playerFaction))
            {
                ThingFactionField?.SetValue(pawn, playerFaction);
            }

            SanitizeCaravanPawnBasic(pawn);
            try { ForgetRecentlyDespawnedPawn(pawn.GetUniqueLoadID()); } catch { }
            RegisterLiveCrossRefObject(pawn);
            RebindPawnRoleAndLeaderReferences(pawn);
            if (pawn.RaceProps?.Humanlike == true && pawn.ideo?.Ideo is { } pawnIdeo)
            {
                (dirtyIdeos ??= new HashSet<Ideo>(ReferenceEqualityComparer.Instance)).Add(pawnIdeo);
            }
        }

        if (dirtyIdeos != null)
        {
            foreach (var ideo in dirtyIdeos)
                TryRecacheIdeoBelieverCount(ideo, isHost: false);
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

    internal sealed class HistoryStatsSyncProxy(History? history, StoryWatcher? storyWatcher, bool includeAutoRecorderGroups) : IExposable
    {
        public HistoryStatsSyncProxy(History? history, StoryWatcher? storyWatcher)
            : this(history, storyWatcher, includeAutoRecorderGroups: true)
        {
        }

        private static readonly FieldInfo? HistoryAutoRecorderGroupsField =
            typeof(History).GetField("autoRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo? HistoryAddOrRemoveGroupsMethod =
            typeof(History).GetMethod("AddOrRemoveHistoryRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic);

        private bool _loadedGroupsInCurrentPass;

        public void ExposeData()
        {
            if (history != null)
            {
                bool shouldLookGroups;
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    shouldLookGroups = includeAutoRecorderGroups;
                }
                else if (Scribe.mode == LoadSaveMode.LoadingVars)
                {
                    _loadedGroupsInCurrentPass = Scribe.loader.curXmlParent?["autoRecorderGroups"] != null;
                    shouldLookGroups = _loadedGroupsInCurrentPass;
                }
                else
                {
                    shouldLookGroups = _loadedGroupsInCurrentPass;
                }

                if (shouldLookGroups)
                {
                    List<HistoryAutoRecorderGroup>? groups = HistoryAutoRecorderGroupsField?.GetValue(history) as List<HistoryAutoRecorderGroup>;
                    Scribe_Collections.Look(ref groups, "autoRecorderGroups", LookMode.Deep);
                    if (Scribe.mode == LoadSaveMode.LoadingVars && groups != null)
                        HistoryAutoRecorderGroupsField?.SetValue(history, groups);
                }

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
                    if (_loadedGroupsInCurrentPass)
                    {
                        try { HistoryAddOrRemoveGroupsMethod?.Invoke(history, null); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "ThingScribeSerializer.WorldSubstate.Catch9", ex); }
                    }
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
