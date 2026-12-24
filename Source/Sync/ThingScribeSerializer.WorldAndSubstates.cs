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
