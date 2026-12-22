using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace RimCoop.Sync;

/// <summary>
/// ClientSyncApplier map/world substates, Research/WorldObject movement deltas, ModComponent & passive HUD application, and open-dialog/reference reconciliation.
/// </summary>
public sealed partial class ClientSyncApplier
{

    private void ApplyWorkReservations(Map map, string payload, int attempts)
    {
        // A job target can arrive in a later spawn batch. Only retry the latest snapshot.
        _pendingWork.Remove(map.uniqueID);
        if (WorkReservationSync.TryApply(map, payload, out bool unresolved) && unresolved && attempts > 0)
            _pendingWork[map.uniqueID] = (payload, Environment.TickCount64 + 350, attempts - 1);
    }

    private const double SlowSubstateThresholdMs = 4.0;
    private const long SlowSubstateLogThrottleMs = 5000;
    private static readonly Dictionary<MapSubstateKind, long> LastSlowSubstateLogTicks = new();
    private static readonly Dictionary<(int MapId, MapSubstateKind Kind), (int Length, ulong Hash, System.WeakReference<Game> GameRef)> LastAppliedHeavySubstateHashes = new();

    private static ulong ComputeSubstatePayloadHash(string payload)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        for (int i = 0; i < payload.Length; i++)
        {
            hash ^= payload[i];
            hash *= prime;
        }
        return hash;
    }

    private static bool ShouldSkipDuplicateHeavySubstate(MapSubstateKind kind, int mapId, string? payload, out ulong hash)
    {
        hash = 0;
        if (payload == null || Current.Game is not { } currentGame)
            return false;

        hash = ComputeSubstatePayloadHash(payload);
        if (LastAppliedHeavySubstateHashes.TryGetValue((mapId, kind), out var prev) &&
            prev.Length == payload.Length &&
            prev.Hash == hash &&
            prev.GameRef.TryGetTarget(out var prevGame) &&
            ReferenceEquals(prevGame, currentGame))
        {
            return true;
        }
        return false;
    }

    private static void RecordAppliedHeavySubstate(MapSubstateKind kind, int mapId, string payload, ulong hash)
    {
        if (Current.Game is { } currentGame)
            LastAppliedHeavySubstateHashes[(mapId, kind)] = (payload.Length, hash, new System.WeakReference<Game>(currentGame));
    }

    private void ApplyMapSubstateScribe(MapSubstateScribeMessage msg)
    {
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            Map? map = FindMapById(msg.MapId);
            MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            switch (msg.Kind)
            {
                case MapSubstateKind.WorldReferences:
                    if (ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out ulong worldRefHash))
                        break;
                    if (new WorldReferenceBatch().Apply(msg.XmlPayload, _stagedArrivals))
                    {
                        if (msg.XmlPayload != null)
                            RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, worldRefHash);
                        ReferenceBatchesApplied++;
                        var liveMaps = Current.Game?.Maps;
                        if (liveMaps != null)
                        {
                            for (int m = 0; m < liveMaps.Count; m++)
                                ReconcileMapTooltipGiverList(liveMaps[m]);
                        }
                    }
                    else
                        RimCoopSession.ClientConnection?.Reconnect();
                    break;
                case MapSubstateKind.WorkReservations:
                    if (map != null) ApplyWorkReservations(map, msg.XmlPayload, 3);
                    break;

                case MapSubstateKind.Zones:
                    if (map?.zoneManager != null &&
                        ThingScribeSerializer.TryRefreshZoneManagerInPlace(map.zoneManager, msg.XmlPayload, map))
                    {
                        ReconcileOpenRenameZoneDialogs(map.zoneManager);
                        _dirtyResourceMapIds.Add(map.uniqueID);
                    }
                    break;

                case MapSubstateKind.Areas:
                    if (map?.areaManager != null &&
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.areaManager, msg.XmlPayload, map))
                    {
                        var areas = map.areaManager.AllAreas;
                        for (int i = 0; i < areas.Count; i++)
                        {
                            (AreaDrawerField?.GetValue(areas[i]) as CellBoolDrawer)?.SetDirty();
                        }
                        ReconcilePawnAreaReferences(map);
                    }
                    break;

                case MapSubstateKind.StorageGroups:
                    if (map?.storageGroups != null &&
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.storageGroups, msg.XmlPayload, map))
                    {
                        ReconcileStorageGroupMembers(map);
                        ReconcileOpenRenameStorageGroupDialogs(map);
                    }
                    break;

                case MapSubstateKind.Plans:
                    if (map?.planManager != null)
                    {
                        var dirtyPlanCells = new HashSet<IntVec3>();
                        var oldPlans = map.planManager.AllPlans;
                        if (oldPlans != null)
                        {
                            for (int i = 0; i < oldPlans.Count; i++)
                            {
                                var op = oldPlans[i];
                                if (op == null) continue;
                                foreach (var cell in op)
                                    dirtyPlanCells.Add(cell);
                            }
                        }
                        var selPlan = Find.Selector?.SelectedPlan;
                        string? prevSelectedPlanId = selPlan != null && selPlan.planManager == map.planManager
                            ? selPlan.GetUniqueLoadID()
                            : null;
                        if (ThingScribeSerializer.TryRefreshExposableInPlace(map.planManager, msg.XmlPayload, map))
                        {
                            ReconcileOpenRenamePlanDialogs(map.planManager);
                            var newPlans = map.planManager.AllPlans;
                            Plan? reselect = null;
                            if (newPlans != null)
                            {
                                for (int i = 0; i < newPlans.Count; i++)
                                {
                                    var np = newPlans[i];
                                    if (np == null) continue;
                                    if (prevSelectedPlanId != null && np.GetUniqueLoadID() == prevSelectedPlanId)
                                        reselect = np;
                                    foreach (var cell in np)
                                        dirtyPlanCells.Add(cell);
                                }
                            }
                            if (map.mapDrawer != null)
                            {
                                foreach (var cell in dirtyPlanCells)
                                {
                                    if (cell.InBounds(map))
                                        map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Plan);
                                }
                            }
                            if (prevSelectedPlanId != null && Find.Selector != null)
                            {
                                Find.Selector.ClearSelection();
                                if (reselect != null)
                                    Find.Selector.Select(reselect, playSound: false, forceDesignatorDeselect: false);
                            }
                        }
                    }
                    break;

                case MapSubstateKind.Research:
                    if (Find.ResearchManager != null)
                    {
                        if (msg.XmlPayload.StartsWith(HostSyncPublisher.ResearchDeltaPrefix, StringComparison.Ordinal))
                        {
                            if (TryApplyResearchDeltaPayload(Find.ResearchManager, msg.XmlPayload))
                                ResearchDeltasApplied++;
                        }
                        else
                        {
                            if (ThingScribeSerializer.TryRefreshExposableInPlace(Find.ResearchManager, msg.XmlPayload, map))
                            {
                                try { Find.ResearchManager.ReapplyAllMods(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch1", ex); }
                            }
                        }
                    }
                    break;

                case MapSubstateKind.Weather:
                    if (map?.weatherManager != null)
                    {
                        try { map.weatherManager.EndAllSustainers(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch2", ex); }
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.weatherManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.GameConditions:
                    if (map?.gameConditionManager != null)
                    {
                        float prevBrightness = map.gameConditionManager.MapBrightness;
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.gameConditionManager, msg.XmlPayload, map);
                        if (Math.Abs(map.gameConditionManager.MapBrightness - prevBrightness) > 0.001f)
                            map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.GroundGlow);
                        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
                        RefreshMirrorTileTemperatures(curTick, curTick, forceClear: true);
                    }
                    break;

                case MapSubstateKind.WorldConditions:
                    if (Find.World?.gameConditionManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.World.gameConditionManager, msg.XmlPayload, map);
                        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
                        RefreshMirrorTileTemperatures(curTick, curTick, forceClear: true);
                        RecalculateGoodwillSituationsSafe();
                    }
                    break;

                case MapSubstateKind.Quests:
                    WorldEventSync.ApplyQuestManagerOnClient(msg.XmlPayload, bundled: true);
                    break;

                case MapSubstateKind.WorldPawns:
                    if (Find.WorldPawns != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.WorldPawns, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.WorldObjects:
                    if (Find.WorldObjects != null)
                    {
                        if (msg.XmlPayload.StartsWith(HostSyncPublisher.WorldObjectMovePrefix, StringComparison.Ordinal))
                        {
                            if (TryApplyWorldObjectMovePayload(Find.WorldObjects, msg.XmlPayload))
                                WorldObjectMoveDeltasApplied++;
                        }
                        else
                        {
                            if (Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots)
                                Commands.UniversalConfigDialogRelay.RefreshRemoteWorldObjectsWithWindowRebase(Find.WorldObjects, msg.XmlPayload, map);
                            else
                                ThingScribeSerializer.TryRefreshWorldObjectsInPlace(Find.WorldObjects, msg.XmlPayload, map);
                            RecalculateGoodwillSituationsSafe();
                        }
                    }
                    break;

                case MapSubstateKind.ModComponents:
                    ApplyModComponentsBundle(msg.XmlPayload, map);
                    break;

                case MapSubstateKind.Lords:
                    if (map?.lordManager != null)
                    {
                        if (ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out ulong lordsHash))
                            break;
                        if (!ThingScribeSerializer.TryRefreshLordManagerInPlace(map.lordManager, msg.XmlPayload, map))
                            RimCoopSession.ClientConnection?.Reconnect();
                        else
                        {
                            if (msg.XmlPayload != null)
                                RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, lordsHash);
                            LordRefreshesApplied++;
                        }
                    }
                    break;

                case MapSubstateKind.PassingShips:
                    if (map?.passingShipManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.passingShipManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.Ideos:
                    if (ShouldSkipDuplicateHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, out ulong ideosHash))
                        break;
                    if (TryRefreshIdeoManagerInPlace(msg.XmlPayload, map, isHost: false))
                    {
                        if (msg.XmlPayload != null)
                        {
                            RecordAppliedHeavySubstate(msg.Kind, msg.MapId, msg.XmlPayload, ideosHash);
                            Commands.UniversalConfigDialogRelay.RecordAppliedConfigHash(
                                Commands.ColonyStateActionKind.IdeoManagerScribe, -1, string.Empty, msg.XmlPayload);
                        }
                    }
                    RecalculateGoodwillSituationsSafe();
                    break;

                case MapSubstateKind.EntityCodex:
                    if (Find.EntityCodex != null)
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.EntityCodex, msg.XmlPayload, map);
                    break;

                case MapSubstateKind.Analysis:
                    if (Find.AnalysisManager != null)
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.AnalysisManager, msg.XmlPayload, map);
                    break;

                case MapSubstateKind.HiddenItems:
                    if (Find.HiddenItemsManager != null)
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.HiddenItemsManager, msg.XmlPayload, map);
                    break;

                case MapSubstateKind.HistoryStats:
                    if (Find.History != null || Find.StoryWatcher != null)
                    {
                        var proxy = new ThingScribeSerializer.HistoryStatsSyncProxy(Find.History, Find.StoryWatcher);
                        ThingScribeSerializer.TryRefreshExposableInPlace(proxy, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.GasGrid:
                    if (map?.gasGrid != null &&
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.gasGrid, msg.XmlPayload, map))
                    {
                        map.gasGrid.RecalculateEverHadGas();
                        map.mapDrawer?.WholeMapChanged(MapMeshFlagDefOf.Gas);
                    }
                    break;

                case MapSubstateKind.RoomTemperatures:
                    if (map != null)
                        ApplyRoomTemperaturesPayload(map, msg.XmlPayload);
                    break;

                case MapSubstateKind.WaterBodies:
                    if (map != null && ModsConfig.OdysseyActive)
                        ApplyWaterBodiesPayload(map, msg.XmlPayload);
                    break;
            }
        });
        }
        finally
        {
            double elapsedMs = (Stopwatch.GetTimestamp() - startTs) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs > SlowSubstateThresholdMs)
            {
                long nowMs = Environment.TickCount64;
                if (!LastSlowSubstateLogTicks.TryGetValue(msg.Kind, out long lastMs) || nowMs - lastMs >= SlowSubstateLogThrottleMs)
                {
                    LastSlowSubstateLogTicks[msg.Kind] = nowMs;
                    Log.Message($"[RimCoop.Perf] Slow ApplyMapSubstateScribe kind={msg.Kind} map={msg.MapId} elapsed={elapsedMs:F2}ms payloadLen={msg.XmlPayload?.Length ?? 0}");
                }
            }
        }
    }

    internal static void RecalculateGoodwillSituationsSafe()
    {
        if (Current.Game?.World?.factionManager == null) return;
        try
        {
            Find.GoodwillSituationManager?.RecalculateAll(canSendHostilityChangedLetter: false);
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch3", ex); }
    }

    internal static void ApplyRoomTemperaturesPayload(Map map, string payload)
    {
        if (map == null || string.IsNullOrEmpty(payload)) return;
        bool changed = false;
        string[] entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < entries.Length; i++)
        {
            string[] parts = entries[i].Split(',');
            if (parts.Length < 4) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int z) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float tempC) ||
                !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float vac) ||
                !float.IsFinite(tempC) || !float.IsFinite(vac))
                continue;
            var cell = new IntVec3(x, 0, z);
            if (!cell.InBounds(map)) continue;
            var room = cell.GetRoom(map);
            if (room == null || room.UsesOutdoorTemperature) continue;
            room.Temperature = tempC;
            HostSyncPublisher.RoomVacuumField?.SetValue(room, Mathf.Clamp(vac, -0.1f, 1f));
            changed = true;
        }
        if (changed)
        {
            if (Find.PlaySettings?.showTemperatureOverlay == true)
                map.mapTemperature?.Drawer?.SetDirty();
            if (map.Biome?.inVacuum == true && map.GetComponent<VacuumComponent>() is { } vacComp)
            {
                try
                {
                    vacComp.RebuildData();
                    vacComp.SetDrawerDirty();
                }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch4", ex); }
            }
            var humanlikes = map.mapPawns?.AllHumanlikeSpawned;
            if (humanlikes != null)
            {
                for (int i = 0; i < humanlikes.Count; i++)
                    ThingScribeSerializer.RefreshSituationalThoughts(humanlikes[i]);
            }
        }
    }

    internal static void ApplyWaterBodiesPayload(Map map, string payload)
    {
        var tracker = map?.waterBodyTracker;
        if (tracker == null || string.IsNullOrEmpty(payload)) return;
        string[] entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < entries.Length; i++)
        {
            string[] parts = entries[i].Split(',');
            if (parts.Length < 3) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int z) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pop))
                continue;
            var cell = new IntVec3(x, 0, z);
            if (!cell.InBounds(map!)) continue;
            if (tracker.TryGetWaterBodyAt(cell, out var body) && body != null)
                body.Population = pop;
        }
    }

    /// <summary>
    /// PERF-05: Applies an incremental RESDELTA payload directly to ResearchManager without full Scribe.
    /// </summary>
    internal static bool TryApplyResearchDeltaPayload(ResearchManager? rm, string payload)
    {
        if (rm == null || string.IsNullOrEmpty(payload) ||
            !payload.StartsWith(HostSyncPublisher.ResearchDeltaPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string body = payload.Substring(HostSyncPublisher.ResearchDeltaPrefix.Length);
        string[] lines = body.Split('\n');
        string curDefName = lines.Length > 0 ? lines[0].Trim() : string.Empty;

        if (ResearchCurrentProjField != null)
        {
            ResearchProjectDef? curProj = string.IsNullOrEmpty(curDefName)
                ? null
                : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(curDefName);
            ResearchCurrentProjField.SetValue(rm, curProj);
        }

        if (lines.Length > 1 && ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || eq >= line.Length - 1) continue;
                string defName = line.Substring(0, eq);
                if (!int.TryParse(line.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits))
                    continue;
                var proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defName);
                if (proj != null)
                    prog[proj] = BitConverter.Int32BitsToSingle(bits);
            }
        }

        return true;
    }

    private static PlanetTile BuildPlanetTile(int tileId, int layerId)
    {
        return tileId < 0 ? PlanetTile.Invalid : new PlanetTile(tileId, layerId);
    }

    /// <summary>
    /// PERF-01: Applies a compact WORLDMOVE payload directly to existing WorldObjects in place
    /// without replacing WorldObjectsHolder or invalidating the live cross-reference cache.
    /// </summary>
    internal static bool TryApplyWorldObjectMovePayload(WorldObjectsHolder? holder, string payload)
    {
        var all = holder?.AllWorldObjects;
        if (all == null || string.IsNullOrEmpty(payload) ||
            !payload.StartsWith(HostSyncPublisher.WorldObjectMovePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string body = payload.Substring(HostSyncPublisher.WorldObjectMovePrefix.Length);
        string[] lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return false;

        int applied = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string[] parts = lines[i].Split('|');
            // 11 fields are the original movement row, 12 adds pause, and 15 adds
            // the authoritative Caravan_Tweener position. Reject malformed tails
            // before changing the live mirror object.
            if (parts.Length is not (11 or 12 or 15)) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) continue;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tileId)) continue;
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int layerId)) continue;
            bool moving = parts[3] == "1";
            if (parts[3] is not ("0" or "1") || (parts.Length > 11 && parts[11] is not ("0" or "1"))) continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int destTileId)) continue;
            if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int destLayerId)) continue;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nextTileId)) continue;
            if (!int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nextLayerId)) continue;
            if (!int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out int costLeftBits)) continue;
            if (!int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out int costTotalBits)) continue;
            if (!int.TryParse(parts[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out int traveledPctBits)) continue;

            bool hasTweenedPos = parts.Length == 15;
            int tweenedPosXBits = 0, tweenedPosYBits = 0, tweenedPosZBits = 0;
            if (hasTweenedPos)
            {
                if (!int.TryParse(parts[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out tweenedPosXBits) ||
                    !int.TryParse(parts[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out tweenedPosYBits) ||
                    !int.TryParse(parts[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out tweenedPosZBits))
                    continue;
                float tx = BitConverter.Int32BitsToSingle(tweenedPosXBits);
                float ty = BitConverter.Int32BitsToSingle(tweenedPosYBits);
                float tz = BitConverter.Int32BitsToSingle(tweenedPosZBits);
                if (!float.IsFinite(tx) || !float.IsFinite(ty) || !float.IsFinite(tz)) continue;
            }

            WorldObject? target = null;
            for (int j = 0; j < all.Count; j++)
            {
                if (all[j] != null && all[j].ID == id)
                {
                    target = all[j];
                    break;
                }
            }
            if (target == null)
                continue;

            var newTile = BuildPlanetTile(tileId, layerId);
            bool tileChanged = target.Tile != newTile;
            if (tileChanged)
            {
                if (Find.World?.worldObjects != null)
                    target.Tile = newTile;
                else
                    WorldObjectTileField?.SetValue(target, newTile);
            }

            if (target is Caravan caravan && caravan.pather != null)
            {
                CaravanPatherMovingField?.SetValue(caravan.pather, moving);
                // Legacy movement rows omit pause. Preserve it until a stop or a fresh authoritative value.
                if (!moving || parts.Length > 11)
                {
                    bool paused = moving && parts[11] == "1";
                    if (HostSyncPublisher.CaravanPatherPausedField?.GetValue(caravan.pather) is bool old && old != paused)
                    {
                        HostSyncPublisher.CaravanPatherPausedField.SetValue(caravan.pather, paused);
                        caravan.Notify_DestinationOrPauseStatusChanged();
                    }
                }
                var destTile = BuildPlanetTile(destTileId, destLayerId);
                CaravanPatherDestTileField?.SetValue(caravan.pather, destTile);
                CaravanPatherNextTileField?.SetValue(caravan.pather, BuildPlanetTile(nextTileId, nextLayerId));
                CaravanPatherCostLeftField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(costLeftBits));
                CaravanPatherCostTotalField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(costTotalBits));
                ReconcileCaravanMirrorPath(caravan, newTile, destTile, moving, tileChanged);
                if (hasTweenedPos && caravan.tweener != null)
                {
                    var tweenedPos = new Vector3(
                        BitConverter.Int32BitsToSingle(tweenedPosXBits),
                        BitConverter.Int32BitsToSingle(tweenedPosYBits),
                        BitConverter.Int32BitsToSingle(tweenedPosZBits));
                    CaravanTweenerPosField?.SetValue(caravan.tweener, tweenedPos);
                    CaravanTweenerLastTickSpringPosField?.SetValue(caravan.tweener, tweenedPos);
                }
            }
            else if (HostSyncPublisher.TryGetCustomWorldPather(target, out object? customPather, out var customMeta) &&
                     customPather != null && customMeta != null)
            {
                try
                {
                    customMeta.MovingField?.SetValue(customPather, moving);
                    if (customMeta.PausedField != null && (!moving || parts.Length > 11))
                        customMeta.PausedField.SetValue(customPather, moving && parts[11] == "1");
                    WriteCustomPatherTileField(customPather, customMeta.DestTileField, destTileId, destLayerId);
                    WriteCustomPatherTileField(customPather, customMeta.NextTileField, nextTileId, nextLayerId);
                    WriteCustomPatherFloatField(customPather, customMeta.CostLeftField, BitConverter.Int32BitsToSingle(costLeftBits));
                    WriteCustomPatherFloatField(customPather, customMeta.CostTotalField, BitConverter.Int32BitsToSingle(costTotalBits));
                }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch5", ex); }
            }
            else
            {
                float traveledPct = BitConverter.Int32BitsToSingle(traveledPctBits);
                if (!float.IsNaN(traveledPct))
                {
                    if (target is TravellingTransporters)
                    {
                        TransporterTraveledPctField?.SetValue(target, traveledPct);
                    }
                    else
                    {
                        var type = target.GetType();
                        if (!CustomWorldTraveledPctCache.TryGetValue(type, out var field))
                        {
                            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                            for (Type? cur = type; cur != null && cur != typeof(WorldObject) && cur != typeof(object); cur = cur.BaseType)
                            {
                                var f = cur.GetField("traveledPct", Flags | BindingFlags.DeclaredOnly);
                                if (f != null && f.FieldType == typeof(float))
                                {
                                    field = f;
                                    break;
                                }
                            }
                            CustomWorldTraveledPctCache[type] = field;
                        }
                        field?.SetValue(target, traveledPct);
                    }
                }
            }

            applied++;
        }

        return applied > 0;
    }

    internal static void ReconcileCaravanMirrorPath(
        Caravan caravan,
        PlanetTile curTile,
        PlanetTile destTile,
        bool moving,
        bool tileChanged)
    {
        if (caravan?.pather == null) return;
        if (!moving || !destTile.Valid)
        {
            if (caravan.pather.curPath != null)
            {
                caravan.pather.curPath.ReleaseToPool();
                caravan.pather.curPath = null;
            }
            return;
        }

        if (caravan.pather.curPath != null &&
            caravan.pather.curPath.Found &&
            caravan.pather.lastPathedTargetTile == destTile &&
            !tileChanged)
        {
            return;
        }

        if (caravan.pather.curPath != null)
        {
            caravan.pather.curPath.ReleaseToPool();
            caravan.pather.curPath = null;
        }
        caravan.pather.lastPathedTargetTile = destTile;
        if (curTile.Valid && Current.Game?.World?.grid != null && curTile.Layer?.Pather != null)
        {
            caravan.pather.curPath = curTile.Layer.Pather.FindPath(curTile, destTile, caravan);
        }
    }

    private static void WriteCustomPatherTileField(object target, FieldInfo? field, int tileId, int layerId)
    {
        if (field == null) return;
        if (field.FieldType == typeof(PlanetTile))
            field.SetValue(target, BuildPlanetTile(tileId, layerId));
        else if (field.FieldType == typeof(int))
            field.SetValue(target, tileId);
    }

    private static void WriteCustomPatherFloatField(object target, FieldInfo? field, float value)
    {
        if (field == null) return;
        if (field.FieldType == typeof(float))
            field.SetValue(target, value);
        else if (field.FieldType == typeof(int))
            field.SetValue(target, (int)Math.Round(value));
    }

    internal static bool TryResolveIncomingModComponentXml(
        IExposable comp,
        string incomingXml,
        out string resolvedXml)
    {
        if (string.IsNullOrEmpty(incomingXml))
        {
            resolvedXml = string.Empty;
            return false;
        }

        if (incomingXml.StartsWith(HostSyncPublisher.ModComponentDiffPrefix, StringComparison.Ordinal))
        {
            string diffXml = incomingXml.Substring(HostSyncPublisher.ModComponentDiffPrefix.Length);
            if (!LocalUiScribeFilter.StripLocalUiFieldsFromDiff(diffXml, out diffXml))
            {
                resolvedXml = string.Empty;
                return false;
            }
            if (!ThingScribeSerializer.TrySerializeExposable(comp, out string liveXml))
            {
                resolvedXml = string.Empty;
                return false;
            }
            if (!ThingScribeSerializer.TryMergeExposableTopLevelDiff(liveXml, diffXml, out resolvedXml))
                return false;
            // An optimistic edit can reach the mirror before its authoritative
            // delta. Re-loading it would repeat the component's post-load hooks.
            return !string.Equals(liveXml, resolvedXml, StringComparison.Ordinal);
        }

        if (ThingScribeSerializer.TrySerializeExposable(comp, out string currentLiveXml))
        {
            resolvedXml = LocalUiScribeFilter.PreserveRecipientLocalUiFields(incomingXml, currentLiveXml);
            return !string.Equals(currentLiveXml, resolvedXml, StringComparison.Ordinal);
        }

        resolvedXml = incomingXml;
        return true;
    }

    private sealed record AppliedModComponentFingerprint(string RemoteHash, string LocalHash);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IExposable, AppliedModComponentFingerprint>
        AppliedModComponentFingerprints = new();

    private static string ComputeModComponentXmlHash(string xml) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(xml)));

    private static bool OverridesComponentFinalizeInit(IExposable component)
    {
        if (component is not (MapComponent or GameComponent or WorldComponent))
            return false;

        return ComponentOverridesFinalizeInitCache.GetOrAdd(component.GetType(), static t =>
        {
            if (typeof(MapComponent).IsAssignableFrom(t))
            {
                var m = t.GetMethod(nameof(MapComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                return m != null && m.DeclaringType != typeof(MapComponent);
            }
            if (typeof(GameComponent).IsAssignableFrom(t))
            {
                var m = t.GetMethod(nameof(GameComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                return m != null && m.DeclaringType != typeof(GameComponent);
            }
            if (typeof(WorldComponent).IsAssignableFrom(t))
            {
                var m = t.GetMethod(nameof(WorldComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
                return m != null && m.DeclaringType != typeof(WorldComponent);
            }
            return false;
        });
    }

    private static FieldInfo[] GetGizmoScanFields(Type type)
    {
        return GizmoScanFieldsCache.GetOrAdd(type, static t =>
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var list = new List<FieldInfo>(8);
            for (Type? cur = t; cur != null && cur != typeof(object) && cur != typeof(MapComponent) && cur != typeof(GameComponent) && cur != typeof(WorldComponent); cur = cur.BaseType)
            {
                var fields = cur.GetFields(Flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    var ft = fields[i].FieldType;
                    if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || ft == typeof(decimal) ||
                        ft == typeof(DateTime) || typeof(Delegate).IsAssignableFrom(ft) ||
                        typeof(MemberInfo).IsAssignableFrom(ft) || typeof(UnityEngine.Object).IsAssignableFrom(ft) ||
                        typeof(Map).IsAssignableFrom(ft) || typeof(World).IsAssignableFrom(ft) ||
                        typeof(Game).IsAssignableFrom(ft) || typeof(Thing).IsAssignableFrom(ft) ||
                        typeof(Def).IsAssignableFrom(ft) || typeof(Faction).IsAssignableFrom(ft) ||
                        typeof(Ideo).IsAssignableFrom(ft) || typeof(Zone).IsAssignableFrom(ft))
                    {
                        continue;
                    }
                    if (typeof(Gizmo).IsAssignableFrom(ft) ||
                        typeof(System.Collections.IDictionary).IsAssignableFrom(ft) ||
                        typeof(System.Collections.IEnumerable).IsAssignableFrom(ft) ||
                        typeof(IExposable).IsAssignableFrom(ft) ||
                        ThingScribeSerializer.IsNonCoreModType(ft))
                    {
                        list.Add(fields[i]);
                    }
                }
            }
            return list.Count == 0 ? Array.Empty<FieldInfo>() : list.ToArray();
        });
    }

    internal static bool HasNonNullGizmoReference(object? root)
    {
        if (root == null) return false;
        InspectGizmoReferences(root, out bool hasNonNull, out _);
        return hasNonNull;
    }

    private static void InspectGizmoReferences(object root, out bool hasNonNullGizmo, out bool hasNullGizmoField)
    {
        hasNonNullGizmo = false;
        hasNullGizmoField = false;
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<(object Obj, int Depth)>(16);
        visited.Add(root);
        queue.Enqueue((root, 0));
        int budget = 256;

        while (queue.Count > 0 && budget-- > 0)
        {
            var (cur, depth) = queue.Dequeue();
            if (cur is Gizmo)
            {
                hasNonNullGizmo = true;
                return;
            }
            if (depth >= 3) continue;

            if (cur is System.Collections.IDictionary dict)
            {
                int taken = 0;
                foreach (var val in dict.Values)
                {
                    if (val == null) continue;
                    if (val is Gizmo) { hasNonNullGizmo = true; return; }
                    if (visited.Add(val))
                        queue.Enqueue((val, depth + 1));
                    if (++taken >= 64) break;
                }
                continue;
            }

            if (cur is System.Collections.IEnumerable seq && cur is not string)
            {
                int taken = 0;
                foreach (var item in seq)
                {
                    if (item == null) continue;
                    if (item is Gizmo) { hasNonNullGizmo = true; return; }
                    if (visited.Add(item))
                        queue.Enqueue((item, depth + 1));
                    if (++taken >= 64) break;
                }
                continue;
            }

            var fields = GetGizmoScanFields(cur.GetType());
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                object? val;
                try { val = f.GetValue(cur); }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch6", ex); continue; }

                if (val == null)
                {
                    if (typeof(Gizmo).IsAssignableFrom(f.FieldType))
                        hasNullGizmoField = true;
                    continue;
                }
                if (val is Gizmo)
                {
                    hasNonNullGizmo = true;
                    return;
                }
                if (!val.GetType().IsValueType && visited.Add(val))
                    queue.Enqueue((val, depth + 1));
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, MethodInfo?> GizmoRefreshMethodCache = new();

    private static MethodInfo? GetGizmoRefreshMethod(Type type)
    {
        return GizmoRefreshMethodCache.GetOrAdd(type, static t =>
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (Type? cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                var m = cur.GetMethod("UpdateGizmos", flags, null, Type.EmptyTypes, null)
                     ?? cur.GetMethod("RefreshGizmos", flags, null, Type.EmptyTypes, null)
                     ?? cur.GetMethod("RebuildGizmos", flags, null, Type.EmptyTypes, null);
                if (m != null && m.ReturnType == typeof(void))
                    return m;
            }
            return null;
        });
    }

    private static List<(FieldInfo Field, Dictionary<object, IExposable> Entries)>? SnapshotGizmoDictionaryEntries(object component)
    {
        List<(FieldInfo, Dictionary<object, IExposable>)>? snapshots = null;
        var fields = GetGizmoScanFields(component.GetType());
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            if (!typeof(System.Collections.IDictionary).IsAssignableFrom(f.FieldType))
                continue;
            System.Collections.IDictionary? dict;
            try { dict = f.GetValue(component) as System.Collections.IDictionary; }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch7", ex); continue; }
            if (dict == null || dict.Count == 0)
                continue;

            Dictionary<object, IExposable>? liveEntries = null;
            int taken = 0;
            foreach (System.Collections.DictionaryEntry de in dict)
            {
                if (de.Key != null && de.Value is IExposable exp && HasNonNullGizmoReference(exp))
                {
                    liveEntries ??= new Dictionary<object, IExposable>();
                    liveEntries[de.Key] = exp;
                }
                if (++taken >= 256) break;
            }
            if (liveEntries != null)
            {
                snapshots ??= new List<(FieldInfo, Dictionary<object, IExposable>)>(2);
                snapshots.Add((f, liveEntries));
            }
        }
        return snapshots;
    }

    private static bool ReconcilePreservedGizmoDictionaryEntries(
        object component,
        List<(FieldInfo Field, Dictionary<object, IExposable> Entries)> snapshots,
        Map? map)
    {
        bool hasNewUninitializedEntry = false;
        for (int i = 0; i < snapshots.Count; i++)
        {
            var (field, oldEntries) = snapshots[i];
            System.Collections.IDictionary? newDict;
            try { newDict = field.GetValue(component) as System.Collections.IDictionary; }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch8", ex); continue; }
            if (newDict == null || newDict.Count == 0)
                continue;

            var keysToCheck = new List<object>(newDict.Count);
            foreach (var k in newDict.Keys)
            {
                if (k != null)
                    keysToCheck.Add(k);
            }

            for (int kIdx = 0; kIdx < keysToCheck.Count; kIdx++)
            {
                object key = keysToCheck[kIdx];
                if (newDict[key] is not IExposable newExp)
                    continue;

                if (oldEntries.TryGetValue(key, out IExposable? oldExp))
                {
                    if (ReferenceEquals(newExp, oldExp) ||
                        newExp.GetType() != oldExp.GetType() ||
                        HasNonNullGizmoReference(newExp))
                    {
                        continue;
                    }

                    if (ThingScribeSerializer.TrySerializeExposable(newExp, out string newValXml) &&
                        ThingScribeSerializer.TryRefreshExposableInPlace(oldExp, newValXml, map))
                    {
                        newDict[key] = oldExp;
                        var refreshMethod = GetGizmoRefreshMethod(oldExp.GetType());
                        if (refreshMethod != null)
                        {
                            try { refreshMethod.Invoke(oldExp, null); }
                            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch9", ex); }
                        }
                    }
                    else
                    {
                        hasNewUninitializedEntry = true;
                    }
                }
                else if (!HasNonNullGizmoReference(newExp))
                {
                    InspectGizmoReferences(newExp, out _, out bool newEntryHasNullGizmo);
                    if (newEntryHasNullGizmo)
                        hasNewUninitializedEntry = true;
                }
            }
        }
        return hasNewUninitializedEntry;
    }

    internal static bool FinalizeInitMutatesDynamicDefs(Type? componentType)
    {
        if (componentType == null || !ThingScribeSerializer.IsNonCoreModType(componentType))
            return false;

        return ComponentFinalizeInitMutatesDynamicDefsCache.GetOrAdd(componentType, static t =>
        {
            MethodInfo? root = null;
            if (typeof(WorldComponent).IsAssignableFrom(t))
                root = t.GetMethod(nameof(WorldComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
            else if (typeof(MapComponent).IsAssignableFrom(t))
                root = t.GetMethod(nameof(MapComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            else if (typeof(GameComponent).IsAssignableFrom(t))
                root = t.GetMethod(nameof(GameComponent.FinalizeInit), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (root == null || root.IsAbstract || root.DeclaringType == typeof(WorldComponent) ||
                root.DeclaringType == typeof(MapComponent) || root.DeclaringType == typeof(GameComponent))
                return false;

            var visited = new HashSet<MethodBase> { root };
            var queue = new Queue<(MethodBase Method, int Depth)>();
            queue.Enqueue((root, 0));
            int inspected = 0;
            while (queue.Count > 0 && inspected < 128)
            {
                var (method, depth) = queue.Dequeue();
                inspected++;
                List<CodeInstruction> instructions;
                try { instructions = PatchProcessor.GetCurrentInstructions(method); }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch10", ex); continue; }
                for (int i = 0; i < instructions.Count; i++)
                {
                    var ins = instructions[i];
                    if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Ldftn) &&
                        ins.operand is MethodBase callee)
                    {
                        var decl = callee.DeclaringType;
                        if (decl != null && decl.IsGenericType && decl.GetGenericTypeDefinition() == typeof(DefDatabase<>) &&
                            (callee.Name == "Add" || callee.Name == "Remove" || callee.Name == "Clear"))
                        {
                            var defArg = decl.GetGenericArguments()[0];
                            if (defArg == typeof(TimeAssignmentDef) ||
                                (ThingScribeSerializer.IsNonCoreModType(defArg) && defArg.Assembly == t.Assembly))
                            {
                                return true;
                            }
                        }
                        if (depth < 3 &&
                            callee is MethodInfo helper &&
                            helper.DeclaringType != null &&
                            helper.DeclaringType.Assembly == t.Assembly &&
                            !helper.IsAbstract)
                        {
                            bool hasBody;
                            try { hasBody = helper.GetMethodBody() != null; }
                            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch11", ex); hasBody = false; }
                            if (hasBody && visited.Add(helper))
                                queue.Enqueue((helper, depth + 1));
                        }
                    }
                }
            }
            return false;
        });
    }

    internal static bool TryRefreshModComponentPreservingGizmos(IExposable component, string xml, Map? map)
    {
        bool canFinalize = OverridesComponentFinalizeInit(component);
        var preservedDicts = canFinalize ? SnapshotGizmoDictionaryEntries(component) : null;
        bool hadGizmosBefore = canFinalize && (preservedDicts != null || HasNonNullGizmoReference(component));

        if (!DynamicDefinitionLifecycle.TryBefore(component, out var finishDefinitions)) return false;
        if (!ThingScribeSerializer.TryRefreshExposableInPlace(component, xml, map))
            return false;
        if (finishDefinitions?.Invoke() == false) return false;

        if (canFinalize)
        {
            bool hasNewUninitializedEntry = preservedDicts != null &&
                ReconcilePreservedGizmoDictionaryEntries(component, preservedDicts, map);

            InspectGizmoReferences(component, out bool hasGizmosAfter, out bool hasNullGizmoFieldAfter);
            if ((!hasGizmosAfter && (hadGizmosBefore || hasNullGizmoFieldAfter)) ||
                hasNewUninitializedEntry ||
                FinalizeInitMutatesDynamicDefs(component.GetType()))
            {
                try
                {
                    switch (component)
                    {
                        case MapComponent mc:
                            mc.FinalizeInit();
                            break;
                        case GameComponent gc:
                            gc.FinalizeInit();
                            break;
                        case WorldComponent wc:
                            wc.FinalizeInit(fromLoad: true);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.Sync.Client] Post-refresh FinalizeInit failed for '{component.GetType().FullName}': {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        return true;
    }

    private static void ApplyComponentRecord(ModComponentStateEntry entry, IExposable component, Map? map)
    {
        int mapId = entry.Scope == 2 ? map?.uniqueID ?? -1 : -1;
        bool isFull = !entry.Xml.StartsWith(HostSyncPublisher.ModComponentDiffPrefix, StringComparison.Ordinal);
        bool canCacheFull = isFull && entry.Xml.Length <= ModComponentBaselines.MaxRefreshBytes;
        int? prevAnomalyLevel = null;
        MonolithLevelDef? prevAnomalyLevelDef = null;
        if (component is GameComponent_Anomaly preAnomaly)
        {
            prevAnomalyLevel = preAnomaly.Level;
            prevAnomalyLevelDef = preAnomaly.LevelDef;
        }

        // A local draft is not an acknowledgement. Merge host deltas into the
        // last acknowledged snapshot before reapplying the window's local edits.
        if (Commands.UniversalConfigDialogRelay.OpenComponentSnapshots(entry.Scope, mapId, entry.TypeFullName, component)
            is { } snapshots)
        {
            string authoritative = entry.Xml;
            if (!isFull)
            {
                string rawDiff = entry.Xml[HostSyncPublisher.ModComponentDiffPrefix.Length..];
                if (!LocalUiScribeFilter.StripLocalUiFieldsFromDiff(rawDiff, out rawDiff))
                    return;
                if (!ThingScribeSerializer.TryMergeExposableTopLevelDiff(snapshots[^1].BeforeXml, rawDiff, out authoritative))
                    return;
            }
            else if (ThingScribeSerializer.TrySerializeExposable(component, out var liveForOpen))
            {
                authoritative = LocalUiScribeFilter.PreserveRecipientLocalUiFields(authoritative, liveForOpen);
            }
            if (Commands.UniversalConfigDialogRelay.RebaseComponentWindows(snapshots, authoritative, map))
            {
                AppliedModComponentFingerprints.Remove(component);
                NotifyAnomalyMonolithMeshIfChanged(component, prevAnomalyLevel, prevAnomalyLevelDef);
            }
            return;
        }

        // Skip identical full records without running load hooks.
        // Comparing against both the last applied remote hash and the resulting local
        // hash prevents 60s re-deserialization loops when a destroyed ID resolves to
        // null locally, while still letting drifted local fields self-heal.
        if (canCacheFull && ThingScribeSerializer.TrySerializeExposable(component, out var live))
        {
            string strippedLive = LocalUiScribeFilter.StripLocalUiFields(live);
            string strippedRemote = LocalUiScribeFilter.StripLocalUiFields(entry.Xml);
            if (string.Equals(strippedLive, strippedRemote, StringComparison.Ordinal))
                return;

            string remoteHash = ComputeModComponentXmlHash(strippedRemote);
            string liveHash = ComputeModComponentXmlHash(strippedLive);
            if (AppliedModComponentFingerprints.TryGetValue(component, out var prev) &&
                string.Equals(prev.RemoteHash, remoteHash, StringComparison.Ordinal) &&
                string.Equals(prev.LocalHash, liveHash, StringComparison.Ordinal))
            {
                return;
            }
        }

        if (TryResolveIncomingModComponentXml(component, entry.Xml, out string resolved) &&
            TryRefreshModComponentPreservingGizmos(component, resolved, map))
        {
            NotifyAnomalyMonolithMeshIfChanged(component, prevAnomalyLevel, prevAnomalyLevelDef);
            if (canCacheFull && ThingScribeSerializer.TrySerializeExposable(component, out var afterLive))
            {
                AppliedModComponentFingerprints.Remove(component);
                AppliedModComponentFingerprints.Add(component, new AppliedModComponentFingerprint(
                    ComputeModComponentXmlHash(LocalUiScribeFilter.StripLocalUiFields(entry.Xml)),
                    ComputeModComponentXmlHash(LocalUiScribeFilter.StripLocalUiFields(afterLive))));
            }
        }
    }

    private static void NotifyAnomalyMonolithMeshIfChanged(
        IExposable component,
        int? prevLevel,
        MonolithLevelDef? prevLevelDef)
    {
        if (component is GameComponent_Anomaly postAnomaly &&
            (postAnomaly.Level != prevLevel || !ReferenceEquals(postAnomaly.LevelDef, prevLevelDef)) &&
            postAnomaly.monolith is { Spawned: true, Map: not null } mono)
        {
            mono.Map.mapDrawer?.MapMeshDirty(mono.Position, MapMeshFlagDefOf.Things);
        }
    }

    private static void ApplyModComponentsBundle(string payload, Map? targetMap)
    {
        if (!SyncWireCodec.TryUnpackModComponentsXml(payload, out var entries))
            return;

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            switch (e.Scope)
            {
                case 0:
                case 1:
                case 2:
                {
                    var component = ComponentIdentity.ResolveModComponent(e.Scope, targetMap, e.TypeFullName);
                    if (component != null)
                        ApplyComponentRecord(e, component, targetMap);
                    break;
                }

                case HostSyncPublisher.PassiveModHudScope:
                {
                    if (string.Equals(e.TypeFullName, HostSyncPublisher.PassiveModHudEntryKey, StringComparison.Ordinal))
                    {
                        ReconcilePassiveModHudWindows(e.Xml);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// PLAY-11: Reconciles passive non-core Mod <see cref="WindowLayer.GameUI"/> HUD windows on the Mirror Client
    /// (such as <c>SuperSword.BloodmoonClockHUD</c>) whose Host counterparts are mounted from blocked Tick loops.
    /// </summary>
    internal static void ReconcilePassiveModHudWindows(string? payload)
    {
        var windowStack = Find.WindowStack;
        if (windowStack == null) return;

        var desired = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(payload))
        {
            string[] lines = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(lines[i], "<none/>", StringComparison.Ordinal))
                    desired.Add(lines[i]);
            }
        }

        if (ClientDismissedPassiveHudTypes.Count > 0)
        {
            ClientDismissedPassiveHudTypes.RemoveWhere(key => !desired.Contains(key));
        }

        if (SyncedPassiveModHudWindows.Count > 0)
        {
            List<string>? toRemove = null;
            List<string>? dismissedLocally = null;
            foreach (var kv in SyncedPassiveModHudWindows)
            {
                if (!desired.Contains(kv.Key))
                {
                    toRemove ??= new List<string>(2);
                    toRemove.Add(kv.Key);
                }
                else if (kv.Value == null || !windowStack.IsOpen(kv.Value))
                {
                    dismissedLocally ??= new List<string>(2);
                    dismissedLocally.Add(kv.Key);
                }
            }
            if (dismissedLocally != null)
            {
                for (int i = 0; i < dismissedLocally.Count; i++)
                {
                    string key = dismissedLocally[i];
                    SyncedPassiveModHudWindows.Remove(key);
                    ClientDismissedPassiveHudTypes.Add(key);
                }
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    string key = toRemove[i];
                    ClientDismissedPassiveHudTypes.Remove(key);
                    if (SyncedPassiveModHudWindows.TryGetValue(key, out var oldWin))
                    {
                        SyncedPassiveModHudWindows.Remove(key);
                        if (oldWin != null && windowStack.IsOpen(oldWin))
                        {
                            MirrorSyncRuntime.RunAsRemoteApply(() => windowStack.TryRemove(oldWin, doCloseSound: false));
                        }
                    }
                }
            }
        }

        foreach (string typeFullName in desired)
        {
            if (FaultedPassiveModHudTypes.Contains(typeFullName) ||
                ClientDismissedPassiveHudTypes.Contains(typeFullName) ||
                SyncedPassiveModHudWindows.ContainsKey(typeFullName))
            {
                continue;
            }

            var hudType = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(typeFullName);
            if (hudType == null || hudType.IsAbstract || !typeof(Window).IsAssignableFrom(hudType) ||
                !ThingScribeSerializer.IsNonCoreModType(hudType))
            {
                continue;
            }

            bool alreadyOpen = false;
            var openWins = windowStack.Windows;
            if (openWins != null)
            {
                for (int i = 0; i < openWins.Count; i++)
                {
                    if (openWins[i]?.GetType() == hudType)
                    {
                        // Never adopt a pre-existing Client-opened window so Host closing its own copy
                        // never forcibly closes the Client's locally opened HUD.
                        alreadyOpen = true;
                        break;
                    }
                }
            }
            if (alreadyOpen) continue;

            try
            {
                MirrorClientPatches.RunWithinMirrorModComponentScope(() =>
                {
                    if (Activator.CreateInstance(hudType, nonPublic: true) is Window created &&
                        HostSyncPublisher.IsPassiveModHudWindow(created))
                    {
                        MirrorSyncRuntime.RunAsRemoteApply(() => windowStack.Add(created));
                        SyncedPassiveModHudWindows[typeFullName] = created;
                    }
                });
            }
            catch (Exception ex)
            {
                FaultedPassiveModHudTypes.Add(typeFullName);
                Log.Warning($"[RimCoop.Sync.Client] Disabled passive Mod HUD mirror for '{typeFullName}' after instantiation fault: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void ClearSyncedPassiveModHudWindows()
    {
        if (SyncedPassiveModHudWindows.Count == 0) return;
        var windowStack = Find.WindowStack;
        if (windowStack != null)
        {
            foreach (var kv in SyncedPassiveModHudWindows)
            {
                if (kv.Value != null && windowStack.IsOpen(kv.Value))
                {
                    try { windowStack.TryRemove(kv.Value, doCloseSound: false); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch12", ex); }
                }
            }
        }
        SyncedPassiveModHudWindows.Clear();
    }

    internal static void ReconcileStorageGroupMembers(Map? map)
    {
        if (map?.storageGroups?.StorageGroupsForReading == null) return;
        var groups = map.storageGroups.StorageGroupsForReading;
        var memberToGroup = new Dictionary<IStorageGroupMember, StorageGroup>();
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (g?.members == null) continue;
            for (int m = g.members.Count - 1; m >= 0; m--)
            {
                var mem = g.members[m];
                if (mem == null)
                {
                    g.members.RemoveAt(m);
                    continue;
                }
                memberToGroup[mem] = g;
            }
        }

        static void ReconcileCandidateList(System.Collections.IList? list, Dictionary<IStorageGroupMember, StorageGroup> expectedMap)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is IStorageGroupMember member)
                {
                    expectedMap.TryGetValue(member, out var expected);
                    if (!ReferenceEquals(member.Group, expected))
                    {
                        member.Group = expected;
                        if (member is IStoreSettingsParent parent)
                            parent.Notify_SettingsChanged();
                    }
                }
            }
        }

        // Clear stale group links on buildings, Blueprint_Storage, and Frame no longer belonging to any synced StorageGroup (#179-U3).
        ReconcileCandidateList(map.listerBuildings?.allBuildingsColonist, memberToGroup);
        ReconcileCandidateList(map.listerThings?.ThingsInGroup(ThingRequestGroup.Blueprint), memberToGroup);
        ReconcileCandidateList(map.listerThings?.ThingsInGroup(ThingRequestGroup.BuildingFrame), memberToGroup);

        foreach (var kv in memberToGroup)
        {
            if (!ReferenceEquals(kv.Key.Group, kv.Value))
            {
                kv.Key.Group = kv.Value;
                if (kv.Key is IStoreSettingsParent parent)
                    parent.Notify_SettingsChanged();
            }
        }
    }

    private static string GetBillMatchKey(Bill bill)
    {
        if (bill.recipe != null)
            return bill.GetUniqueLoadID();
        int id = BillLoadIdField?.GetValue(bill) is int v ? v : -1;
        return $"Bill_null_{id}";
    }

    internal static int ReconcileOpenBillDialogs(IBillGiver? giver, IList<Window>? windowsOverride = null)
    {
        var bills = giver?.BillStack?.Bills;
        if (giver == null || bills == null) return 0;

        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return 0;

        var liveById = new Dictionary<string, Bill>(bills.Count, StringComparer.Ordinal);
        for (int i = 0; i < bills.Count; i++)
        {
            var b = bills[i];
            if (b != null)
                liveById[GetBillMatchKey(b)] = b;
        }

        int updated = 0;
        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            var win = snapshot[i];
            if (win is Dialog_BillConfig cfg &&
                DialogBillConfigBillField?.GetValue(cfg) is Bill_Production curBill &&
                ReferenceEquals(curBill.billStack, giver.BillStack))
            {
                string id = GetBillMatchKey(curBill);
                if (liveById.TryGetValue(id, out var live) && live is Bill_Production liveProd)
                {
                    if (!ReferenceEquals(curBill, liveProd))
                    {
                        DialogBillConfigBillField.SetValue(cfg, liveProd);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(cfg);
                    else cfg.Close(doCloseSound: false);
                    updated++;
                }
            }
            else if (win is Dialog_RenameBill ren &&
                     DialogRenameBillField?.GetValue(ren) is Bill_Production curRen &&
                     ReferenceEquals(curRen.billStack, giver.BillStack))
            {
                string id = GetBillMatchKey(curRen);
                if (liveById.TryGetValue(id, out var live) && live is Bill_Production liveProd)
                {
                    if (!ReferenceEquals(curRen, liveProd))
                    {
                        DialogRenameBillField.SetValue(ren, liveProd);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }

    internal static int ReconcileOpenAreaUi(Map? map, Dictionary<int, Area> byId, IList<Window>? windowsOverride = null)
    {
        if (map == null) return 0;
        int updated = 0;

        var selArea = Designator_AreaAllowed.selectedArea;
        if (selArea != null && selArea.Map == map)
        {
            if (byId.TryGetValue(selArea.ID, out var liveSel))
            {
                if (!ReferenceEquals(selArea, liveSel))
                {
                    Designator_AreaAllowed.selectedArea = liveSel;
                    updated++;
                }
            }
            else
            {
                Designator_AreaAllowed.selectedArea = null;
                updated++;
            }
        }

        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return updated;

        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            var win = snapshot[i];
            if (win is Dialog_AllowedAreaColorPicker picker &&
                DialogAreaColorPickerField?.GetValue(picker) is Area curArea &&
                curArea.Map == map)
            {
                if (byId.TryGetValue(curArea.ID, out var live))
                {
                    if (!ReferenceEquals(curArea, live))
                    {
                        DialogAreaColorPickerField.SetValue(picker, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(picker);
                    else picker.Close(doCloseSound: false);
                    updated++;
                }
            }
            else if (win is Dialog_RenameArea ren &&
                     DialogRenameAreaField?.GetValue(ren) is Area curRen &&
                     curRen.Map == map)
            {
                if (byId.TryGetValue(curRen.ID, out var live))
                {
                    if (!ReferenceEquals(curRen, live))
                    {
                        DialogRenameAreaField.SetValue(ren, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }

    internal static int ReconcileOpenPolicyDialogs<T>(Dictionary<int, T> byId, FieldInfo? policyIntField, IList<Window>? windowsOverride = null)
        where T : Policy
    {
        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return 0;

        int updated = 0;
        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            var win = snapshot[i];
            if (win is Dialog_ManagePolicies<T> dlg && policyIntField != null)
            {
                if (policyIntField.GetValue(dlg) is T curPol)
                {
                    if (byId.TryGetValue(curPol.id, out var live))
                    {
                        if (!ReferenceEquals(curPol, live))
                        {
                            policyIntField.SetValue(dlg, live);
                            updated++;
                        }
                    }
                    else
                    {
                        policyIntField.SetValue(dlg, null);
                        updated++;
                    }
                }
            }
            else if (win is Dialog_RenamePolicy ren &&
                     DialogRenamePolicyField?.GetValue(ren) is T curRen)
            {
                if (byId.TryGetValue(curRen.id, out var live))
                {
                    if (!ReferenceEquals(curRen, live))
                    {
                        DialogRenamePolicyField.SetValue(ren, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }

    /// <summary>
    /// Rebinds live Pawns' <see cref="Pawn_PlayerSettings"/> allowed-area dictionary entries by <see cref="Area.ID"/>
    /// after <see cref="AreaManager"/> Scribe deserialization replaces all Area instances with fresh heap objects.
    /// </summary>
    internal static int ReconcilePawnAreaReferences(Map? map)
    {
        var areas = map?.areaManager?.AllAreas;
        if (map == null || areas == null) return 0;
        int rebound = 0;
        rebound += ReconcilePawnAreaReferences(map, map.mapPawns?.AllPawns);
        rebound += ReconcilePawnAreaReferences(map, Find.WorldPawns?.AllPawnsAlive);

        var byId = new Dictionary<int, Area>(areas.Count);
        for (int i = 0; i < areas.Count; i++)
            if (areas[i] != null) byId[areas[i].ID] = areas[i];
        rebound += ReconcileOpenAreaUi(map, byId);
        return rebound;
    }

    internal static int ReconcilePawnAreaReferences(Map? map, IList<Pawn>? pawns)
    {
        var areas = map?.areaManager?.AllAreas;
        if (map == null || areas == null || pawns == null || pawns.Count == 0) return 0;

        var byId = new Dictionary<int, Area>(areas.Count);
        for (int i = 0; i < areas.Count; i++)
        {
            var a = areas[i];
            if (a != null) byId[a.ID] = a;
        }

        int rebound = 0;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            for (int i = 0; i < pawns.Count; i++)
            {
                var ps = pawns[i]?.playerSettings;
                if (ps == null) continue;
                if (PlayerSettingsAllowedAreasField?.GetValue(ps) is Dictionary<Map, Area> dict &&
                    dict.TryGetValue(map, out var curArea) && curArea != null)
                {
                    if (byId.TryGetValue(curArea.ID, out var liveArea))
                    {
                        if (!ReferenceEquals(curArea, liveArea))
                        {
                            dict[map] = liveArea;
                            rebound++;
                        }
                    }
                    else
                    {
                        dict.Remove(map);
                        rebound++;
                    }
                }
            }
        });
        return rebound;
    }

    /// <summary>
    /// Rebinds live Pawns' policy references (<see cref="ApparelPolicy"/>, <see cref="FoodPolicy"/>,
    /// <see cref="DrugPolicy"/>, <see cref="ReadingPolicy"/>) by <see cref="Policy.id"/> after
    /// <c>PolicyDatabaseScribe</c> replaces database lists with freshly deserialized Policy instances.
    /// </summary>
    internal static int ReconcilePawnPolicyReferences(string policyKind)
    {
        var game = Current.Game;
        if (game == null || string.IsNullOrEmpty(policyKind)) return 0;

        int rebound = 0;
        var seen = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);

        void VisitPawns(Action<Pawn> visitor)
        {
            var maps = game.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var list = maps[m]?.mapPawns?.AllPawns;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var p = list[i];
                        if (p != null && seen.Add(p)) visitor(p);
                    }
                }
            }
            var worldPawns = Find.WorldPawns?.AllPawnsAlive;
            if (worldPawns != null)
            {
                for (int i = 0; i < worldPawns.Count; i++)
                {
                    var p = worldPawns[i];
                    if (p != null && seen.Add(p)) visitor(p);
                }
            }
        }

        // Wrap rebinding inside RunAsRemoteApply so setter hooks on CurrentApparelPolicy /
        // CurrentFoodPolicy / CurrentPolicy never emit spurious UniversalActionRelay broadcasts
        // or suppress PolicyDatabaseScribe host echo.
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            switch (policyKind)
            {
                case "apparel":
                {
                    var all = game.outfitDatabase?.AllOutfits;
                    if (all == null) return;
                    var byId = new Dictionary<int, ApparelPolicy>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                        if (all[i] != null) byId[all[i].id] = all[i];
                    var fallback = game.outfitDatabase!.DefaultOutfit();
                    VisitPawns(p =>
                    {
                        var cur = p.outfits?.CurrentApparelPolicy;
                        if (cur == null) return;
                        if (byId.TryGetValue(cur.id, out var live))
                        {
                            if (!ReferenceEquals(cur, live)) { p.outfits!.CurrentApparelPolicy = live; rebound++; }
                        }
                        else if (fallback != null && !ReferenceEquals(cur, fallback))
                        {
                            p.outfits!.CurrentApparelPolicy = fallback;
                            rebound++;
                        }
                    });
                    rebound += ReconcileOpenPolicyDialogs(byId, DialogManageApparelPolicyField);
                    return;
                }
                case "food":
                {
                    var all = game.foodRestrictionDatabase?.AllFoodRestrictions;
                    if (all == null) return;
                    var byId = new Dictionary<int, FoodPolicy>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                        if (all[i] != null) byId[all[i].id] = all[i];
                    var fallback = game.foodRestrictionDatabase!.DefaultFoodRestriction();
                    VisitPawns(p =>
                    {
                        var cur = p.foodRestriction?.CurrentFoodPolicy;
                        if (cur == null) return;
                        if (byId.TryGetValue(cur.id, out var live))
                        {
                            if (!ReferenceEquals(cur, live)) { p.foodRestriction!.CurrentFoodPolicy = live; rebound++; }
                        }
                        else if (fallback != null && !ReferenceEquals(cur, fallback))
                        {
                            p.foodRestriction!.CurrentFoodPolicy = fallback;
                            rebound++;
                        }
                    });
                    rebound += ReconcileOpenPolicyDialogs(byId, DialogManageFoodPolicyField);
                    return;
                }
                case "drug":
                {
                    var all = game.drugPolicyDatabase?.AllPolicies;
                    if (all == null) return;
                    var byId = new Dictionary<int, DrugPolicy>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                        if (all[i] != null) byId[all[i].id] = all[i];
                    var fallback = game.drugPolicyDatabase!.DefaultDrugPolicy();
                    VisitPawns(p =>
                    {
                        var cur = p.drugs?.CurrentPolicy;
                        if (cur == null) return;
                        if (byId.TryGetValue(cur.id, out var live))
                        {
                            if (!ReferenceEquals(cur, live)) { p.drugs!.CurrentPolicy = live; rebound++; }
                        }
                        else if (fallback != null && !ReferenceEquals(cur, fallback))
                        {
                            p.drugs!.CurrentPolicy = fallback;
                            rebound++;
                        }
                    });
                    rebound += ReconcileOpenPolicyDialogs(byId, DialogManageDrugPolicyField);
                    return;
                }
                case "reading":
                {
                    var all = game.readingPolicyDatabase?.AllReadingPolicies;
                    if (all == null) return;
                    var byId = new Dictionary<int, ReadingPolicy>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                        if (all[i] != null) byId[all[i].id] = all[i];
                    var fallback = game.readingPolicyDatabase!.DefaultReadingPolicy();
                    VisitPawns(p =>
                    {
                        var cur = p.reading?.CurrentPolicy;
                        if (cur == null) return;
                        if (byId.TryGetValue(cur.id, out var live))
                        {
                            if (!ReferenceEquals(cur, live)) { p.reading!.CurrentPolicy = live; rebound++; }
                        }
                        else if (fallback != null && !ReferenceEquals(cur, fallback))
                        {
                            p.reading!.CurrentPolicy = fallback;
                            rebound++;
                        }
                    });
                    rebound += ReconcileOpenPolicyDialogs(byId, DialogManageReadingPolicyField);
                    return;
                }
            }
        });
        return rebound;
    }

    /// <summary>
    /// Refreshes <see cref="Find.IdeoManager"/> in place from Scribe XML and rebinds every live
    /// <see cref="Ideo"/> and <see cref="Precept"/> reference across Factions, map/world Pawns,
    /// <see cref="CompStyleable"/> buildings, and active rituals, then invalidates style/buildable caches.
    /// </summary>
    internal static bool TryRefreshIdeoManagerInPlace(string xml, Map? targetMap, bool isHost)
    {
        var im = Find.IdeoManager;
        if (im == null || string.IsNullOrEmpty(xml)) return false;

        var priorRoleHolders = new Dictionary<int, List<Pawn>>();
        var priorRelics = new Dictionary<int, Precept_Relic>();
        var priorIdeos = im.IdeosListForReading;
        if (priorIdeos != null)
        {
            for (int i = 0; i < priorIdeos.Count; i++)
            {
                var precepts = priorIdeos[i]?.PreceptsListForReading;
                if (precepts == null) continue;
                for (int p = 0; p < precepts.Count; p++)
                {
                    if (precepts[p] is Precept_Role role)
                    {
                        var holders = new List<Pawn>();
                        foreach (var hp in role.ChosenPawns())
                        {
                            if (hp != null) holders.Add(hp);
                        }
                        if (holders.Count > 0)
                            priorRoleHolders[role.Id] = holders;
                    }
                    else if (precepts[p] is Precept_Relic relic)
                    {
                        priorRelics[relic.Id] = relic;
                    }
                }
            }
        }

        if (!ThingScribeSerializer.TryRefreshExposableInPlace(im, xml, targetMap))
            return false;

        ReconcileIdeoReferences(im, isHost);

        var livePreceptIds = new HashSet<int>();
        var ideos = im.IdeosListForReading;
        if (ideos != null)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                var ideo = ideos[i];
                if (ideo == null) continue;
                var precepts = ideo.PreceptsListForReading;
                if (precepts != null)
                {
                    for (int p = 0; p < precepts.Count; p++)
                        if (precepts[p] != null) livePreceptIds.Add(precepts[p].Id);
                }
                ideo.style?.ResetStylesForThingDef();
                ideo.RecachePossibleBuildables();
                ThingScribeSerializer.TryRecacheIdeoBelieverCount(ideo, isHost);
            }
        }

        foreach (var kv in priorRoleHolders)
        {
            if (livePreceptIds.Contains(kv.Key)) continue;
            for (int i = 0; i < kv.Value.Count; i++)
            {
                try { kv.Value[i].Notify_DisabledWorkTypesChanged(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch13", ex); }
            }
        }

        if (isHost)
        {
            bool removedAnyRelic = false;
            foreach (var kv in priorRelics)
            {
                if (livePreceptIds.Contains(kv.Key)) continue;
                try { kv.Value.Notify_RemovedByReforming(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch14", ex); }
                removedAnyRelic = true;
            }
            if (removedAnyRelic)
            {
                try { MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.Quests); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch15", ex); }
            }
        }

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                var spawnedPawns = map?.mapPawns?.AllPawnsSpawned;
                if (spawnedPawns != null)
                {
                    for (int p = 0; p < spawnedPawns.Count; p++)
                    {
                        var pawn = spawnedPawns[p];
                        if (pawn != null && pawn.RaceProps?.Humanlike == true)
                            ThingScribeSerializer.RefreshSituationalThoughts(pawn);
                    }
                }
                var allThings = map?.listerThings?.AllThings;
                if (allThings != null && map != null)
                {
                    for (int t = 0; t < allThings.Count; t++)
                    {
                        if (allThings[t] is ThingWithComps twc && twc.Spawned && twc.GetComp<CompStyleable>() != null)
                        {
                            try { twc.DirtyMapMesh(map); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ClientSyncApplier.Reconcile.Catch16", ex); }
                        }
                    }
                }
            }
        }
        foreach (var desCat in DefDatabase<DesignationCategoryDef>.AllDefsListForReading)
            desCat?.DirtyCache();
        return true;
    }

    internal static int ReconcileIdeoReferences(IdeoManager im, bool isHost)
    {
        var allPawns = new List<Pawn>();
        var seen = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var mp = maps[m]?.mapPawns?.AllPawns;
                if (mp == null) continue;
                for (int i = 0; i < mp.Count; i++)
                    if (mp[i] != null && seen.Add(mp[i])) allPawns.Add(mp[i]);
            }
        }
        var wp = Find.WorldPawns?.AllPawnsAliveOrDead;
        if (wp != null)
        {
            for (int i = 0; i < wp.Count; i++)
                if (wp[i] != null && seen.Add(wp[i])) allPawns.Add(wp[i]);
        }

        int rebound = ReconcileIdeoReferences(im, Find.FactionManager?.AllFactionsListForReading, allPawns);

        var ideos = im.IdeosListForReading;
        if (ideos != null && maps != null)
        {
            var preceptById = new Dictionary<int, Precept>();
            for (int i = 0; i < ideos.Count; i++)
            {
                var precepts = ideos[i]?.PreceptsListForReading;
                if (precepts == null) continue;
                for (int j = 0; j < precepts.Count; j++)
                    if (precepts[j] != null) preceptById[precepts[j].Id] = precepts[j];
            }

            MirrorSyncRuntime.RunAsRemoteApply(() =>
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    var map = maps[m];
                    var things = map?.listerThings?.AllThings;
                    if (things != null && CompStyleableSourcePreceptField != null)
                    {
                        for (int i = 0; i < things.Count; i++)
                        {
                            if (things[i] is not ThingWithComps twc) continue;
                            var styleComp = twc.GetComp<CompStyleable>();
                            if (styleComp == null) continue;
                            if (CompStyleableSourcePreceptField.GetValue(styleComp) is Precept_ThingStyle curPrecept)
                            {
                                if (preceptById.TryGetValue(curPrecept.Id, out var live) && live is Precept_ThingStyle livePt)
                                {
                                    if (!ReferenceEquals(curPrecept, livePt))
                                    {
                                        CompStyleableSourcePreceptField.SetValue(styleComp, livePt);
                                        rebound++;
                                    }
                                }
                                else
                                {
                                    CompStyleableSourcePreceptField.SetValue(styleComp, null);
                                    rebound++;
                                }
                            }
                        }
                    }

                    if (isHost && map?.lordManager?.lords != null)
                    {
                        var lords = map.lordManager.lords;
                        for (int i = lords.Count - 1; i >= 0; i--)
                        {
                            if (lords[i]?.LordJob is LordJob_Ritual ljr &&
                                ljr.Ritual != null &&
                                !preceptById.ContainsKey(ljr.Ritual.Id))
                            {
                                ljr.Cancel();
                            }
                        }
                    }
                }
            });
        }

        return rebound;
    }

    internal static int ReconcileIdeoReferences(IdeoManager? im, IList<Faction>? factions, IList<Pawn>? pawns, IList<Window>? windowsOverride = null)
    {
        var ideos = im?.IdeosListForReading;
        if (ideos == null || ideos.Count == 0) return 0;

        var ideoById = new Dictionary<int, Ideo>(ideos.Count);
        for (int i = 0; i < ideos.Count; i++)
            if (ideos[i] != null) ideoById[ideos[i].id] = ideos[i];

        int rebound = 0;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (factions != null)
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    var tracker = factions[i]?.ideos;
                    if (tracker == null) continue;
                    if (FactionIdeosPrimaryField?.GetValue(tracker) is Ideo primary &&
                        ideoById.TryGetValue(primary.id, out var livePrimary) &&
                        !ReferenceEquals(primary, livePrimary))
                    {
                        FactionIdeosPrimaryField.SetValue(tracker, livePrimary);
                        rebound++;
                    }
                    if (FactionIdeosMinorField?.GetValue(tracker) is List<Ideo> minor)
                    {
                        for (int j = minor.Count - 1; j >= 0; j--)
                        {
                            var m = minor[j];
                            if (m == null) continue;
                            if (ideoById.TryGetValue(m.id, out var liveMinor))
                            {
                                if (!ReferenceEquals(m, liveMinor))
                                {
                                    minor[j] = liveMinor;
                                    rebound++;
                                }
                            }
                            else
                            {
                                minor.RemoveAt(j);
                                rebound++;
                            }
                        }
                    }
                }
            }

            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var tracker = pawns[i]?.ideo;
                    if (tracker == null) continue;
                    if (PawnIdeoField?.GetValue(tracker) is Ideo cur &&
                        ideoById.TryGetValue(cur.id, out var liveIdeo) &&
                        !ReferenceEquals(cur, liveIdeo))
                    {
                        PawnIdeoField.SetValue(tracker, liveIdeo);
                        rebound++;
                    }
                    if (PawnPreviousIdeosField?.GetValue(tracker) is List<Ideo> prev)
                    {
                        for (int j = prev.Count - 1; j >= 0; j--)
                        {
                            var pi = prev[j];
                            if (pi == null) continue;
                            if (ideoById.TryGetValue(pi.id, out var livePrev))
                            {
                                if (!ReferenceEquals(pi, livePrev))
                                {
                                    prev[j] = livePrev;
                                    rebound++;
                                }
                            }
                            else
                            {
                                prev.RemoveAt(j);
                                rebound++;
                            }
                        }
                    }
                    if (PawnBabyIdeoExposureField?.GetValue(tracker) is List<Pawn_IdeoTracker.IdeoExposureWeight> exposures)
                    {
                        for (int j = exposures.Count - 1; j >= 0; j--)
                        {
                            var exp = exposures[j];
                            if (exp?.ideo == null) continue;
                            if (ideoById.TryGetValue(exp.ideo.id, out var liveExp))
                            {
                                if (!ReferenceEquals(exp.ideo, liveExp))
                                {
                                    exp.ideo = liveExp;
                                    rebound++;
                                }
                            }
                            else
                            {
                                exposures.RemoveAt(j);
                                rebound++;
                            }
                        }
                    }
                }
            }

            if (IdeoUIUtility.selected != null)
            {
                if (ideoById.TryGetValue(IdeoUIUtility.selected.id, out var liveSelected))
                {
                    if (!ReferenceEquals(IdeoUIUtility.selected, liveSelected))
                    {
                        IdeoUIUtility.selected = liveSelected;
                        rebound++;
                    }
                }
                else
                {
                    IdeoUIUtility.selected = null;
                    rebound++;
                }
            }

            var windows = windowsOverride ?? Find.WindowStack?.Windows;
            if (windows != null && windows.Count > 0)
            {
                var snapshot = new List<Window>(windows);
                List<Ideo>? openReformDraftIdeos = null;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if (snapshot[i] is Dialog_ReformIdeo reformWin &&
                        DialogReformIdeoNewIdeoField?.GetValue(reformWin) is Ideo draftIdeo)
                    {
                        openReformDraftIdeos ??= new List<Ideo>(2);
                        openReformDraftIdeos.Add(draftIdeo);
                    }
                }

                for (int i = 0; i < snapshot.Count; i++)
                {
                    var win = snapshot[i];
                    if (win is Dialog_ReformIdeo reform &&
                        DialogReformIdeoField?.GetValue(reform) is Ideo curReform)
                    {
                        if (ideoById.TryGetValue(curReform.id, out var liveReform))
                        {
                            if (!ReferenceEquals(curReform, liveReform))
                            {
                                DialogReformIdeoField.SetValue(reform, liveReform);
                                rebound++;
                            }
                        }
                        else
                        {
                            if (windowsOverride != null) windowsOverride.Remove(reform);
                            else reform.Close(doCloseSound: false);
                            rebound++;
                        }
                    }
                    else if (win is Dialog_EditIdeoStyleItems styleDlg &&
                             DialogEditIdeoStyleItemsField?.GetValue(styleDlg) is Ideo curStyleIdeo)
                    {
                        bool isDraftIdeo = false;
                        if (openReformDraftIdeos != null)
                        {
                            for (int d = 0; d < openReformDraftIdeos.Count; d++)
                            {
                                if (ReferenceEquals(openReformDraftIdeos[d], curStyleIdeo))
                                {
                                    isDraftIdeo = true;
                                    break;
                                }
                            }
                        }

                        if (isDraftIdeo)
                            continue;

                        if (ideoById.TryGetValue(curStyleIdeo.id, out var liveStyleIdeo))
                        {
                            if (!ReferenceEquals(curStyleIdeo, liveStyleIdeo))
                            {
                                DialogEditIdeoStyleItemsField.SetValue(styleDlg, liveStyleIdeo);
                                rebound++;
                            }
                        }
                        else
                        {
                            var styleEditMode = DialogEditIdeoStyleItemsEditModeField?.GetValue(styleDlg) is IdeoEditMode m
                                ? m
                                : IdeoEditMode.None;
                            if (styleEditMode != IdeoEditMode.None)
                                continue;

                            if (windowsOverride != null) windowsOverride.Remove(styleDlg);
                            else styleDlg.Close(doCloseSound: false);
                            rebound++;
                        }
                    }
                }
            }
        });

        return rebound;
    }

    internal static bool RemoveDuplicatePawnOutsideTargetMap(Pawn incomingPawn, Map targetMap)
    {
        if (incomingPawn == null) return false;
        int id = incomingPawn.thingIDNumber;
        bool removedDistinct = false;

        var worldPawns = Find.WorldPawns;
        if (worldPawns != null)
        {
            var allWorld = worldPawns.AllPawnsAliveOrDead;
            if (allWorld != null && allWorld.Count > 0)
            {
                List<Pawn>? toRemove = null;
                for (int i = 0; i < allWorld.Count; i++)
                {
                    var wp = allWorld[i];
                    if (wp != null && wp.thingIDNumber == id)
                    {
                        if (!ReferenceEquals(wp, incomingPawn))
                            removedDistinct = true;
                        (toRemove ??= new List<Pawn>(2)).Add(wp);
                    }
                }
                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                        worldPawns.RemovePawn(toRemove[i]);
                }
            }
        }

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var otherMap = maps[m];
                if (otherMap == null || ReferenceEquals(otherMap, targetMap)) continue;
                var dup = EntityLookup.FindThingOnMap(otherMap, id) as Pawn;
                if (dup != null && !ReferenceEquals(dup, incomingPawn) && dup.Spawned)
                {
                    removedDistinct = true;
                    dup.DeSpawn(DestroyMode.Vanish);
                    ReconcileMapTooltipGiverList(otherMap);
                }
            }
        }
        return removedDistinct;
    }

    internal static int RebindReplacedPawnReferences(Pawn? replacementPawn)
    {
        if (replacementPawn == null)
            return 0;
        int targetId = replacementPawn.thingIDNumber;
        int rebound = 0;

        void RebindOnPawn(Pawn? other)
        {
            if (other == null) return;
            var rels = other.relations?.DirectRelations;
            if (rels != null)
            {
                for (int i = 0; i < rels.Count; i++)
                {
                    var rel = rels[i];
                    if (rel?.otherPawn != null && rel.otherPawn.thingIDNumber == targetId && !ReferenceEquals(rel.otherPawn, replacementPawn))
                    {
                        rel.otherPawn = replacementPawn;
                        rebound++;
                    }
                }
            }
            var mems = other.needs?.mood?.thoughts?.memories?.Memories;
            if (mems != null)
            {
                for (int i = 0; i < mems.Count; i++)
                {
                    var mem = mems[i];
                    if (mem?.otherPawn != null && mem.otherPawn.thingIDNumber == targetId && !ReferenceEquals(mem.otherPawn, replacementPawn))
                    {
                        mem.otherPawn = replacementPawn;
                        rebound++;
                    }
                }
            }
            if (other.playerSettings != null &&
                PawnPlayerSettingsMasterField?.GetValue(other.playerSettings) is Pawn masterPawn &&
                masterPawn.thingIDNumber == targetId &&
                !ReferenceEquals(masterPawn, replacementPawn))
            {
                PawnPlayerSettingsMasterField.SetValue(other.playerSettings, replacementPawn);
                rebound++;
            }
        }

        void RebindPawnList(List<Pawn>? list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p != null && p.thingIDNumber == targetId && !ReferenceEquals(p, replacementPawn))
                {
                    list[i] = replacementPawn;
                    rebound++;
                }
            }
        }

        void RebindBuildingAssignables(IReadOnlyList<Building>? buildings)
        {
            if (buildings == null) return;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b?.AllComps == null) continue;
                var cap = b.GetComp<CompAssignableToPawn>();
                if (cap == null) continue;
                RebindPawnList(CompAssignableAssignedPawnsField?.GetValue(cap) as List<Pawn>);
                RebindPawnList(CompAssignableUninstalledAssignedPawnsField?.GetValue(cap) as List<Pawn>);
            }
        }

        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map == null) continue;
                var spawnedPawns = map.mapPawns?.AllPawnsSpawned;
                if (spawnedPawns != null)
                {
                    for (int i = 0; i < spawnedPawns.Count; i++)
                        RebindOnPawn(spawnedPawns[i]);
                }
                if (UnityData.IsInMainThread && map.mapPawns != null)
                {
                    var unspawnedPawns = map.mapPawns.AllPawnsUnspawned;
                    if (unspawnedPawns != null)
                    {
                        for (int i = 0; i < unspawnedPawns.Count; i++)
                            RebindOnPawn(unspawnedPawns[i]);
                    }
                }
                if (map.listerBuildings != null)
                {
                    RebindBuildingAssignables(map.listerBuildings.allBuildingsColonist);
                    RebindBuildingAssignables(map.listerBuildings.allBuildingsNonColonist);
                }
            }
        }

        var worldPawns = Find.WorldPawns?.AllPawnsAliveOrDead;
        if (worldPawns != null)
        {
            for (int i = 0; i < worldPawns.Count; i++)
                RebindOnPawn(worldPawns[i]);
        }

        var ideos = Find.IdeoManager?.IdeosListForReading;
        if (ideos != null)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                var precepts = ideos[i]?.PreceptsListForReading;
                if (precepts == null) continue;
                for (int p = 0; p < precepts.Count; p++)
                {
                    if (precepts[p] is Precept_RoleSingle single &&
                        single.chosenPawn?.pawn != null &&
                        single.chosenPawn.pawn.thingIDNumber == targetId &&
                        !ReferenceEquals(single.chosenPawn.pawn, replacementPawn))
                    {
                        single.chosenPawn.pawn = replacementPawn;
                        rebound++;
                    }
                    else if (precepts[p] is Precept_RoleMulti multi && multi.chosenPawns != null)
                    {
                        for (int c = 0; c < multi.chosenPawns.Count; c++)
                        {
                            var inst = multi.chosenPawns[c];
                            if (inst?.pawn != null && inst.pawn.thingIDNumber == targetId && !ReferenceEquals(inst.pawn, replacementPawn))
                            {
                                inst.pawn = replacementPawn;
                                rebound++;
                            }
                        }
                    }
                }
            }
        }

        return rebound;
    }

    internal static int ReconcileOpenRenameZoneDialogs(ZoneManager? zm, IList<Window>? windowsOverride = null)
    {
        var allZones = zm?.AllZones;
        if (zm == null || allZones == null) return 0;
        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return 0;

        var byId = new Dictionary<int, Zone>(allZones.Count);
        for (int i = 0; i < allZones.Count; i++)
            if (allZones[i] != null) byId[allZones[i].ID] = allZones[i];

        int updated = 0;
        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (snapshot[i] is Dialog_RenameZone ren &&
                DialogRenameZoneField?.GetValue(ren) is Zone cur &&
                ReferenceEquals(cur.zoneManager, zm))
            {
                if (byId.TryGetValue(cur.ID, out var live))
                {
                    if (!ReferenceEquals(cur, live))
                    {
                        DialogRenameZoneField.SetValue(ren, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }

    internal static int ReconcileOpenRenameStorageGroupDialogs(Map? map, IList<Window>? windowsOverride = null)
    {
        var groups = map?.storageGroups?.StorageGroupsForReading;
        if (map == null || groups == null) return 0;
        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return 0;

        var byId = new Dictionary<string, StorageGroup>(groups.Count, StringComparer.Ordinal);
        for (int i = 0; i < groups.Count; i++)
            if (groups[i] != null) byId[groups[i].GetUniqueLoadID()] = groups[i];

        int updated = 0;
        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (snapshot[i] is Dialog_RenameBuildingStorage ren &&
                DialogRenameStorageField?.GetValue(ren) is StorageGroup cur &&
                ReferenceEquals(cur.Map, map))
            {
                if (byId.TryGetValue(cur.GetUniqueLoadID(), out var live))
                {
                    if (!ReferenceEquals(cur, live))
                    {
                        DialogRenameStorageField.SetValue(ren, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }

    internal static int ReconcileOpenRenamePlanDialogs(PlanManager? pm, IList<Window>? windowsOverride = null)
    {
        var plans = pm?.AllPlans;
        if (pm == null || plans == null) return 0;
        var windows = windowsOverride ?? Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0) return 0;

        var byId = new Dictionary<string, Plan>(plans.Count, StringComparer.Ordinal);
        for (int i = 0; i < plans.Count; i++)
            if (plans[i] != null) byId[plans[i].GetUniqueLoadID()] = plans[i];

        int updated = 0;
        var snapshot = new List<Window>(windows);
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (snapshot[i] is Dialog_RenameBuildingStorage ren &&
                DialogRenameStorageField?.GetValue(ren) is Plan cur &&
                ReferenceEquals(cur.planManager, pm))
            {
                if (byId.TryGetValue(cur.GetUniqueLoadID(), out var live))
                {
                    if (!ReferenceEquals(cur, live))
                    {
                        DialogRenameStorageField.SetValue(ren, live);
                        updated++;
                    }
                }
                else
                {
                    if (windowsOverride != null) windowsOverride.Remove(ren);
                    else ren.Close(doCloseSound: false);
                    updated++;
                }
            }
        }
        return updated;
    }
}
