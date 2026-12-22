using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/interact_world",
        Description = "Headless World Globe & multi-map controller (zero OS mouse/focus): inspect status, toggle World/Map mode, switch CurrentMap safely across multiple loaded maps, list/select WorldObjects (Caravan/Settlement/Camp/EscapeShip), execute WorldObject/Map Gizmos on an OnGUI frame, and list/execute Caravan right-click arrival FloatMenuOptions (FloatMenuMakerWorld.ChoicesAtFor).",
        ResultDescription = "{ ok, action, worldRendered, currentMapIndex, mapCount, ... }")]
    public async Task<object> InteractWorld(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'status' (default) | 'set_mode' | 'switch_map' | 'list_objects' | 'select_object' | 'execute_gizmo' | 'caravan_orders'.", Required = false)]
        string action = "status",
        [ToolParameter(Description = "For 'set_mode': true = World Globe (Planet), false = Local Map.", Required = false)]
        bool worldMode = true,
        [ToolParameter(Description = "For 'switch_map': target map index (0..mapCount-1) or -1 to match mapUniqueId/pawnName/thingId.", Required = false)]
        int mapIndex = -1,
        [ToolParameter(Description = "For 'switch_map': target Map.uniqueID (-1 if unused).", Required = false)]
        int mapUniqueId = -1,
        [ToolParameter(Description = "For 'switch_map': colonist/pawn name or Thing ID across any loaded map to switch to and select.", Required = false)]
        string? pawnQuery = null,
        [ToolParameter(Description = "WorldObject ID for 'select_object' or target WorldObject ID for 'caravan_orders' (-1 if matching by label/tileId).", Required = false)]
        int worldObjectId = -1,
        [ToolParameter(Description = "Caravan WorldObject ID for 'caravan_orders' (-1 uses currently selected or first player Caravan).", Required = false)]
        int caravanId = -1,
        [ToolParameter(Description = "Planet tile ID filter/target (-1 if unused).", Required = false)]
        int tileId = -1,
        [ToolParameter(Description = "Planet layer ID (default 0 = Surface).", Required = false)]
        int layerId = 0,
        [ToolParameter(Description = "Optional defName filter (e.g. 'Caravan', 'Settlement', 'Camp', 'EscapeShip').", Required = false)]
        string? defName = null,
        [ToolParameter(Description = "Optional label substring filter/target (e.g. '麻薯的远行队', '极地 未来', '着陆的飞船').", Required = false)]
        string? label = null,
        [ToolParameter(Description = "For 'list_objects': reference tileId to compute and sort by spherical/grid distance (-1 if unused).", Required = false)]
        int nearTileId = -1,
        [ToolParameter(Description = "Max objects returned for 'list_objects' (default 40).", Required = false)]
        int maxResults = 40,
        [ToolParameter(Description = "Zero-based gizmo or option index for 'execute_gizmo' / 'caravan_orders' (-1 to match optionLabel or list only).", Required = false)]
        int optionIndex = -1,
        [ToolParameter(Description = "Gizmo label or Caravan arrival option label substring for 'execute_gizmo' / 'caravan_orders'.", Required = false)]
        string? optionLabel = null,
        CancellationToken cancellationToken = default)
    {
        string mode = action?.Trim().ToLowerInvariant() ?? "status";
        if (mode == "select_random_starting_site")
        {
            return await ctx.MainThread.InvokeAsync<object>(() =>
            {
                if (Find.World == null || Find.WorldInterface == null)
                    return new { ok = false, error = "WorldInterface is null." };
                PlanetTile tile = TileFinder.RandomStartingTile();
                Find.WorldInterface.SelectedTile = tile;
                if (Find.GameInitData != null)
                    Find.GameInitData.startingTile = tile;
                Find.WorldCameraDriver?.JumpTo(tile);
                return new
                {
                    ok = tile.Valid,
                    action = "select_random_starting_site",
                    tileId = tile.tileId,
                    layerId = tile.Layer?.LayerID ?? 0
                };
            }, cancellationToken).ConfigureAwait(false);
        }
        if (mode == "execute_gizmo")
        {
            return await RunOnGuiFrameAsync(ctx, () => ExecuteWorldGuiAction(
                mode, worldObjectId, caravanId, tileId, layerId, label, optionIndex, optionLabel), cancellationToken).ConfigureAwait(false);
        }
        if (mode == "caravan_orders")
        {
            return await ctx.MainThread.InvokeAsync<object>(() => ExecuteWorldGuiAction(
                mode, worldObjectId, caravanId, tileId, layerId, label, optionIndex, optionLabel), cancellationToken).ConfigureAwait(false);
        }
        if (mode == "select_object")
        {
            // Step 1: ensure WorldRenderMode.Planet is active on Update frame first so CheckActivateWorldCamera doesn't clear WorldSelector.
            await ctx.MainThread.InvokeAsync<object>(() =>
            {
                if (Find.World?.renderer != null && !WorldRendererUtility.WorldRendered)
                    Find.World.renderer.wantedMode = WorldRenderMode.Planet;
                return true;
            }, cancellationToken).ConfigureAwait(false);

            // Step 2: select on next OnGUI frame after WorldRenderer has activated Planet mode.
            return await RunOnGuiFrameAsync(ctx, () =>
            {
                WorldObject? target = ResolveWorldObject(worldObjectId, tileId, layerId, label, defName);
                if (target == null)
                    return new { ok = false, error = "Matching WorldObject not found." };
                Find.WorldSelector?.ClearSelection();
                Find.WorldSelector?.Select(target, playSound: false);
                if (target.Tile.Valid)
                    Find.WorldCameraDriver?.JumpTo(target.Tile);
                return new
                {
                    ok = true,
                    action = "select_object",
                    worldRendered = WorldRendererUtility.WorldRendered,
                    selectedCount = Find.WorldSelector?.SelectedObjects?.Count ?? 0,
                    selected = DescribeWorldObject(target, -1f)
                };
            }, cancellationToken).ConfigureAwait(false);
        }

        return await ctx.MainThread.InvokeAsync<object>(() =>
        {
            if (Current.Game == null || Find.World == null)
                return new { ok = false, error = "No active game/world loaded." };

            var maps = Find.Maps ?? new List<Map>();

            if (mode == "set_mode")
            {
                if (Find.World.renderer != null)
                {
                    Find.World.renderer.wantedMode = worldMode ? WorldRenderMode.Planet : WorldRenderMode.None;
                }
                if (worldMode && layerId >= 0 && PlanetLayer.Selected != null && PlanetLayer.Selected.LayerID != layerId)
                {
                    var targetLayer = Find.WorldGrid?.PlanetLayers?.Values?.FirstOrDefault(l => l.LayerID == layerId);
                    if (targetLayer != null)
                        PlanetLayer.Selected = targetLayer;
                }
            }
            else if (mode == "switch_map")
            {
                Map? targetMap = null;
                Pawn? foundPawn = null;

                if (!string.IsNullOrWhiteSpace(pawnQuery))
                {
                    int parsedId = int.TryParse(pawnQuery.Trim(), out int tid) ? tid : -1;
                    for (int m = 0; m < maps.Count; m++)
                    {
                        var mp = maps[m]?.mapPawns?.AllPawnsSpawned;
                        if (mp == null) continue;
                        foundPawn = mp.FirstOrDefault(p =>
                            p != null &&
                            ((parsedId > 0 && p.thingIDNumber == parsedId) ||
                             (p.Name?.ToStringShort?.Contains(pawnQuery, StringComparison.OrdinalIgnoreCase) ?? false) ||
                             p.LabelShortCap.Contains(pawnQuery, StringComparison.OrdinalIgnoreCase)));
                        if (foundPawn != null)
                        {
                            targetMap = maps[m];
                            break;
                        }
                    }
                }

                if (targetMap == null && mapUniqueId >= 0)
                    targetMap = maps.FirstOrDefault(m => m.uniqueID == mapUniqueId);
                if (targetMap == null && mapIndex >= 0 && mapIndex < maps.Count)
                    targetMap = maps[mapIndex];

                if (targetMap == null)
                    return new { ok = false, error = "Target map or spawned pawn not found across loaded maps.", mapCount = maps.Count };

                if (Find.World.renderer != null)
                    Find.World.renderer.wantedMode = WorldRenderMode.None;
                Current.Game.CurrentMap = targetMap;

                if (foundPawn != null)
                {
                    Find.Selector?.ClearSelection();
                    Find.Selector?.Select(foundPawn, playSound: false, forceDesignatorDeselect: false);
                    Find.CameraDriver?.JumpToCurrentMapLoc(foundPawn.Position);
                }

                return new
                {
                    ok = true,
                    action = "switch_map",
                    worldRendered = WorldRendererUtility.WorldRendered,
                    currentMapIndex = maps.IndexOf(Current.Game.CurrentMap),
                    currentMapUniqueId = Current.Game.CurrentMap?.uniqueID ?? -1,
                    selectedPawnId = foundPawn?.thingIDNumber ?? -1,
                    selectedPawnName = foundPawn?.LabelShortCap ?? ""
                };
            }
            else if (mode == "list_objects")
            {
                var all = Find.WorldObjects?.AllWorldObjects ?? new List<WorldObject>();
                var grid = Find.WorldGrid;
                var filtered = all.Where(wo =>
                {
                    if (wo == null) return false;
                    if (worldObjectId > 0 && wo.ID != worldObjectId) return false;
                    if (tileId >= 0 && wo.Tile.tileId != tileId) return false;
                    if (!string.IsNullOrWhiteSpace(defName) &&
                        !(wo.def?.defName?.Contains(defName, StringComparison.OrdinalIgnoreCase) ?? false) &&
                        !wo.GetType().Name.Contains(defName, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (!string.IsNullOrWhiteSpace(label) &&
                        !(wo.LabelCap?.Contains(label, StringComparison.OrdinalIgnoreCase) ?? false) &&
                        !(wo.Faction?.Name?.Contains(label, StringComparison.OrdinalIgnoreCase) ?? false))
                        return false;
                    return true;
                });

                IEnumerable<(WorldObject Wo, float Dist)> ranked;
                if (nearTileId >= 0 && grid != null)
                {
                    var refTile = new PlanetTile(nearTileId, layerId);
                    ranked = filtered
                        .Select(wo => (Wo: wo, Dist: (wo.Tile.Layer?.LayerID ?? 0) == layerId && refTile.Valid ? grid.ApproxDistanceInTiles(refTile, wo.Tile) : 999999f))
                        .OrderBy(x => x.Dist);
                }
                else
                {
                    ranked = filtered.Select(wo => (Wo: wo, Dist: -1f));
                }

                var list = ranked.Take(Math.Clamp(maxResults, 1, 200)).Select(x => DescribeWorldObject(x.Wo, x.Dist)).ToArray();
                return new
                {
                    ok = true,
                    action = "list_objects",
                    worldRendered = WorldRendererUtility.WorldRendered,
                    count = list.Length,
                    objects = list
                };
            }
            else if (mode == "select_object")
            {
                WorldObject? target = ResolveWorldObject(worldObjectId, tileId, layerId, label, defName);
                if (target == null)
                    return new { ok = false, error = "Matching WorldObject not found." };

                if (Find.World.renderer != null)
                    Find.World.renderer.wantedMode = WorldRenderMode.Planet;

                Find.WorldSelector?.ClearSelection();
                Find.WorldSelector?.Select(target, playSound: false);
                if (target.Tile.Valid)
                    Find.WorldCameraDriver?.JumpTo(target.Tile);

                return new
                {
                    ok = true,
                    action = "select_object",
                    worldRendered = WorldRendererUtility.WorldRendered,
                    selected = DescribeWorldObject(target, -1f)
                };
            }

            var selWorld = (Find.WorldSelector?.SelectedObjects ?? new List<WorldObject>())
                .Where(w => w != null)
                .Select(w => DescribeWorldObject(w, -1f))
                .ToArray();
            var mapSummaries = maps.Select((m, idx) => new
            {
                index = idx,
                uniqueId = m.uniqueID,
                tileId = m.Tile.tileId,
                parentLabel = m.Parent?.LabelCap ?? "",
                parentId = m.Parent?.ID ?? -1,
                colonistCount = m.mapPawns?.FreeColonistsSpawnedCount ?? 0,
                hostileCount = m.attackTargetsCache?.TargetsHostileToColony?.Count ?? 0
            }).ToArray();

            return new
            {
                ok = true,
                action = mode,
                worldRendered = WorldRendererUtility.WorldRendered,
                currentMapIndex = Current.Game.CurrentMap != null ? maps.IndexOf(Current.Game.CurrentMap) : -1,
                mapCount = maps.Count,
                maps = mapSummaries,
                selectedWorldObjects = selWorld,
                caravanCount = Find.WorldObjects?.Caravans?.Count ?? 0
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    private object ExecuteWorldGuiAction(
        string mode,
        int worldObjectId,
        int caravanId,
        int tileId,
        int layerId,
        string? label,
        int optionIndex,
        string? optionLabel)
    {
        if (mode == "execute_gizmo")
        {
            var gizmos = CollectSelectedGizmos();
            var described = gizmos.Select((g, idx) => new
            {
                index = idx,
                type = g.GetType().Name,
                label = g is Command c ? c.LabelCap.ToString() : g.GetType().Name,
                disabled = g.Disabled,
                disabledReason = g.disabledReason ?? ""
            }).ToArray();

            if (optionIndex < 0 && string.IsNullOrWhiteSpace(optionLabel))
                return new { ok = true, action = "list_gizmos", count = described.Length, gizmos = described };

            Gizmo? target = ResolveGizmo(gizmos, optionIndex, optionLabel);
            if (target == null)
                return new { ok = false, error = "Matching gizmo not found on selected object(s).", gizmos = described };
            if (target.Disabled)
                return new { ok = false, error = $"Gizmo is disabled: {target.disabledReason}", gizmos = described };

            string gLabel = target is Command cmdLbl ? cmdLbl.LabelCap.ToString() : target.GetType().Name;
            if (target is Command cmd)
            {
                var ev = Event.current ?? new Event { type = EventType.MouseUp, button = 0 };
                ev.button = 0;
                cmd.ProcessInput(ev);
                return new { ok = true, action = "execute_gizmo", executedGizmo = gLabel };
            }
            return new { ok = false, error = $"Gizmo '{gLabel}' ({target.GetType().Name}) is not a Command." };
        }

        // mode == "caravan_orders"
        Caravan? caravan = null;
        if (caravanId > 0)
            caravan = Find.WorldObjects?.Caravans?.FirstOrDefault(c => c.ID == caravanId);
        caravan ??= Find.WorldSelector?.SingleSelectedObject as Caravan;
        caravan ??= Find.WorldObjects?.Caravans?.FirstOrDefault(c => c.IsPlayerControlled);
        if (caravan == null)
            return new { ok = false, error = "No player Caravan found or selected." };

        PlanetTile destTile = PlanetTile.Invalid;
        WorldObject? destWo = null;
        if (worldObjectId > 0 || !string.IsNullOrWhiteSpace(label))
        {
            destWo = ResolveWorldObject(worldObjectId, tileId, layerId, label, null);
            if (destWo != null)
                destTile = destWo.Tile;
        }
        if (!destTile.Valid && tileId >= 0)
        {
            destTile = new PlanetTile(tileId, layerId);
            destWo ??= Find.WorldObjects?.ObjectsAt(destTile)?.FirstOrDefault();
        }
        if (!destTile.Valid)
            return new { ok = false, error = "Specify valid target worldObjectId, label, or tileId for caravan_orders." };

        var opts = FloatMenuMakerWorld.ChoicesAtFor(destTile, caravan) ?? new List<FloatMenuOption>();
        var optList = opts.Select((o, idx) => new
        {
            index = idx,
            label = o.Label,
            disabled = o.Disabled
        }).ToArray();

        if (optionIndex < 0 && string.IsNullOrWhiteSpace(optionLabel))
        {
            return new
            {
                ok = true,
                action = "caravan_orders",
                caravanId = caravan.ID,
                caravanLabel = caravan.LabelCap,
                destTileId = destTile.tileId,
                destObject = destWo?.LabelCap ?? "",
                optionCount = optList.Length,
                options = optList
            };
        }

        FloatMenuOption? chosen = null;
        if (optionIndex >= 0 && optionIndex < opts.Count)
        {
            chosen = opts[optionIndex];
        }
        else if (!string.IsNullOrWhiteSpace(optionLabel))
        {
            chosen = opts.FirstOrDefault(o => !o.Disabled && o.Label.Contains(optionLabel, StringComparison.OrdinalIgnoreCase))
                     ?? opts.FirstOrDefault(o => o.Label.Contains(optionLabel, StringComparison.OrdinalIgnoreCase));
        }

        if (chosen == null)
            return new { ok = false, error = "Matching Caravan FloatMenuOption not found.", options = optList };
        if (chosen.Disabled)
            return new { ok = false, error = $"Option '{chosen.Label}' is disabled.", options = optList };

        chosen.action?.Invoke();
        return new
        {
            ok = true,
            action = "caravan_orders",
            executedOption = chosen.Label,
            caravanId = caravan.ID,
            destTileId = destTile.tileId,
            moving = caravan.pather?.Moving ?? false,
            patherDestTileId = caravan.pather != null && caravan.pather.Destination.Valid ? caravan.pather.Destination.tileId : -1
        };
    }

    [Tool("rimui/interact_world_route_planner",
        Description = "Headless WorldRoutePlanner controller (zero OS mouse/focus): inspect active route planner, add/clear destination waypoints by tileId/worldObjectId/label, accept route back into Dialog_FormCaravan, or cancel.",
        ResultDescription = "{ ok, active, formingCaravan, waypointCount, waypoints, ... }")]
    public Task<object> InteractWorldRoutePlanner(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' (default) | 'add_waypoint' | 'clear_waypoints' | 'accept' | 'cancel'.", Required = false)]
        string action = "inspect",
        [ToolParameter(Description = "Target Planet tile ID for 'add_waypoint' (-1 if resolving by worldObjectId/label).", Required = false)]
        int tileId = -1,
        [ToolParameter(Description = "Planet layer ID (default 0).", Required = false)]
        int layerId = 0,
        [ToolParameter(Description = "Target WorldObject ID for 'add_waypoint' (-1 if unused).", Required = false)]
        int worldObjectId = -1,
        [ToolParameter(Description = "Target WorldObject label substring for 'add_waypoint' (e.g. '极地 未来', '着陆的飞船').", Required = false)]
        string? label = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var rp = Find.WorldRoutePlanner;
            if (rp == null)
                return new { ok = false, error = "Find.WorldRoutePlanner is null." };

            string mode = action?.Trim().ToLowerInvariant() ?? "inspect";
            var waypoints = RimUiReflection.RoutePlannerWaypoints?.GetValue(rp) as List<RoutePlannerWaypoint> ?? new List<RoutePlannerWaypoint>();
            var formDlg = RimUiReflection.RoutePlannerCurrentDialog?.GetValue(rp) as Dialog_FormCaravan;

            if (mode == "cancel")
            {
                rp.Stop();
                return new { ok = true, action = "cancel", active = rp.Active };
            }

            if (!rp.Active)
                return new { ok = false, error = "WorldRoutePlanner is not currently active.", active = false };

            if (mode == "clear_waypoints")
            {
                for (int i = waypoints.Count - 1; i >= 1; i--)
                {
                    rp.TryRemoveWaypoint(waypoints[i], playSound: false);
                }
            }
            else if (mode == "add_waypoint")
            {
                PlanetTile targetTile = PlanetTile.Invalid;
                if (worldObjectId > 0 || !string.IsNullOrWhiteSpace(label))
                {
                    var wo = ResolveWorldObject(worldObjectId, tileId, layerId, label, null);
                    if (wo != null) targetTile = wo.Tile;
                }
                if (!targetTile.Valid && tileId >= 0)
                    targetTile = new PlanetTile(tileId, layerId);
                if (!targetTile.Valid)
                    return new { ok = false, error = "Could not resolve target tileId/worldObjectId/label for add_waypoint." };

                rp.TryAddWaypoint(targetTile, playSound: false);
            }
            else if (mode == "accept")
            {
                if (formDlg == null)
                    return new { ok = false, error = "WorldRoutePlanner has no bound Dialog_FormCaravan to accept into." };
                if (waypoints.Count < 2)
                    return new { ok = false, error = "Route needs at least 2 waypoints (origin + destination) before accepting." };

                PlanetTile dest = waypoints[1].Tile;
                ReopenFormCaravanDialogAfterRouteChoice(Find.WindowStack, formDlg);
                RimUiReflection.FormCaravanNotifyChoseRoute?.Invoke(formDlg, new object[] { dest });
                rp.Stop();
                return new
                {
                    ok = true,
                    action = "accept",
                    active = rp.Active,
                    chosenDestinationTileId = dest.tileId,
                    formCaravanOpen = Find.WindowStack?.IsOpen(formDlg) ?? false
                };
            }

            var wpInfo = waypoints.Select((w, idx) => new
            {
                index = idx,
                tileId = w.Tile.tileId,
                ticksToWaypoint = idx > 0 ? rp.GetTicksToWaypoint(idx) : 0,
                daysToWaypoint = idx > 0 ? Math.Round(rp.GetTicksToWaypoint(idx) / 60000.0, 2) : 0.0
            }).ToArray();

            return new
            {
                ok = true,
                action = mode,
                active = rp.Active,
                formingCaravan = rp.FormingCaravan,
                hasFormCaravanDialog = formDlg != null,
                waypointCount = wpInfo.Length,
                waypoints = wpInfo
            };
        }, cancellationToken);

    public static bool ReopenFormCaravanDialogAfterRouteChoice(
        WindowStack? ws,
        Dialog_FormCaravan? formDlg,
        Action<Window>? addOverride = null)
    {
        if (ws == null || formDlg == null)
            return false;
        if (ws.IsOpen(formDlg))
            return false;
        if (addOverride != null)
            addOverride(formDlg);
        else
            ws.Add(formDlg);
        return true;
    }

    [Tool("rimui/interact_trade_session",
        Description = "Headless TradeSession controller (works across vanilla Dialog_Trade AND modded DynamicTradeInterface Window_DynamicTrade with zero mouse/scroll): inspect all tradeables/currency/mass, adjust buy(>0)/sell(<0) counts, reset, accept (TradeDeal.TryExecute + co-op sync + close trade window), or cancel.",
        ResultDescription = "{ ok, active, action, trader, negotiator, silverColony, silverTrader, silverDelta, items, ... }")]
    public async Task<object> InteractTradeSession(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' (default) | 'adjust' | 'reset' | 'accept' | 'cancel'.", Required = false)]
        string action = "inspect",
        [ToolParameter(Description = "Filter for 'inspect': 'all' (default) | 'trader' | 'colony' | 'changed'.", Required = false)]
        string filter = "all",
        [ToolParameter(Description = "Optional search substring matching ThingDef.defName or Tradeable.Label.", Required = false)]
        string? query = null,
        [ToolParameter(Description = "Exact zero-based Tradeable index in TradeSession.deal.AllTradeables for 'adjust' (-1 matches query/defName).", Required = false)]
        int index = -1,
        [ToolParameter(Description = "Target CountToTransfer for 'adjust' (> 0 = Colony BUYS from Trader; < 0 = Colony SELLS to Trader; 0 = clear).", Required = false)]
        int countToTransfer = 0,
        [ToolParameter(Description = "Max items returned for 'inspect' (default 100).", Required = false)]
        int maxResults = 100,
        CancellationToken cancellationToken = default)
    {
        string mode = action?.Trim().ToLowerInvariant() ?? "inspect";
        return await RunOnGuiFrameAsync(ctx, () =>
        {
            if (!TradeSession.Active || TradeSession.deal == null)
                return new { ok = false, active = false, error = "TradeSession is not active." };

            var deal = TradeSession.deal;
            var all = deal.AllTradeables ?? new List<Tradeable>();

            if (mode == "cancel")
            {
                CloseOpenTradeWindows();
                TradeSession.Close();
                return new { ok = true, active = TradeSession.Active, action = "cancel" };
            }

            if (mode == "reset")
            {
                deal.Reset();
                NotifyOpenTradeWindowsRefreshed();
            }
            else if (mode == "adjust")
            {
                Tradeable? match = null;
                if (index >= 0 && index < all.Count)
                {
                    match = all[index];
                }
                else if (!string.IsNullOrWhiteSpace(query))
                {
                    match = all.FirstOrDefault(t =>
                        t != null && !t.IsCurrency &&
                        ((t.ThingDef?.defName?.Equals(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (t.Label?.Equals(query, StringComparison.OrdinalIgnoreCase) ?? false)))
                        ?? all.FirstOrDefault(t =>
                        t != null && !t.IsCurrency &&
                        ((t.ThingDef?.defName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (t.Label?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)));
                }

                if (match == null)
                    return new { ok = false, active = true, error = $"Matching Tradeable not found for index={index} query='{query}'." };
                if (!match.TraderWillTrade)
                    return new { ok = false, active = true, error = $"Trader will not trade '{match.Label}'." };

                int min = match.GetMinimumToTransfer();
                int max = match.GetMaximumToTransfer();
                int clamped = Math.Clamp(countToTransfer, min, max);
                match.AdjustTo(clamped);
                deal.UpdateCurrencyCount();
                NotifyOpenTradeWindowsRefreshed();
            }
            else if (mode == "accept")
            {
                deal.UpdateCurrencyCount();
                bool executed = deal.TryExecute(out bool actuallyTraded);
                if (executed)
                {
                    CloseOpenTradeWindows();
                    if (TradeSession.Active)
                        TradeSession.Close();
                }
                return new
                {
                    ok = executed,
                    active = TradeSession.Active,
                    action = "accept",
                    executed,
                    actuallyTraded
                };
            }

            deal.UpdateCurrencyCount();
            var currency = deal.CurrencyTradeable;
            int silverColony = currency?.CountHeldBy(Transactor.Colony) ?? 0;
            int silverTrader = currency?.CountHeldBy(Transactor.Trader) ?? 0;
            int silverDelta = currency?.CountToTransfer ?? 0;

            string flt = filter?.Trim().ToLowerInvariant() ?? "all";
            var rows = new List<object>();
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t == null || t.IsCurrency) continue;
                int cCol = t.CountHeldBy(Transactor.Colony);
                int cTrd = t.CountHeldBy(Transactor.Trader);
                if (flt == "trader" && cTrd <= 0) continue;
                if (flt == "colony" && cCol <= 0) continue;
                if (flt == "changed" && t.CountToTransfer == 0) continue;
                if (!string.IsNullOrWhiteSpace(query) &&
                    !(t.ThingDef?.defName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(t.Label?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;

                rows.Add(new
                {
                    index = i,
                    defName = t.ThingDef?.defName ?? "",
                    label = t.Label ?? "",
                    colonyCount = cCol,
                    traderCount = cTrd,
                    countToTransfer = t.CountToTransfer,
                    minTransfer = t.GetMinimumToTransfer(),
                    maxTransfer = t.GetMaximumToTransfer(),
                    buyPrice = cTrd > 0 ? Math.Round(t.GetPriceFor(TradeAction.PlayerBuys), 2) : 0.0,
                    sellPrice = cCol > 0 ? Math.Round(t.GetPriceFor(TradeAction.PlayerSells), 2) : 0.0,
                    unitMass = Math.Round(t.AnyThing?.GetStatValue(StatDefOf.Mass) ?? 0f, 3),
                    willTrade = t.TraderWillTrade
                });
                if (rows.Count >= Math.Clamp(maxResults, 1, 300))
                    break;
            }

            var negotiatorCaravan = TradeSession.playerNegotiator?.GetCaravan();
            return new
            {
                ok = true,
                active = true,
                action = mode,
                trader = TradeSession.trader?.TraderName ?? "",
                negotiator = TradeSession.playerNegotiator?.LabelShortCap ?? "",
                giftMode = TradeSession.giftMode,
                silverColony,
                silverTrader,
                silverDelta,
                silverColonyPostDeal = currency?.CountPostDealFor(Transactor.Colony) ?? silverColony,
                caravanMassUsage = negotiatorCaravan != null ? Math.Round(negotiatorCaravan.MassUsage, 2) : -1.0,
                caravanMassCapacity = negotiatorCaravan != null ? Math.Round(negotiatorCaravan.MassCapacity, 2) : -1.0,
                itemCount = rows.Count,
                items = rows
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    [Tool("rimui/order_map_float_menu",
        Description = "Headless local-map right-click FloatMenu controller (zero OS mouse/focus): computes FloatMenuMakerMap.GetOptions for currently selected player pawn(s) at target thingId or cell (x, z), lists options (e.g. '进入休眠舱', '穿戴 ...', '食用 ...', '治疗 ...'), or executes optionIndex / optionLabel directly.",
        ResultDescription = "{ ok, action, cell, optionCount, options, executedOption }")]
    public Task<object> OrderMapFloatMenu(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'list' (default) | 'execute'.", Required = false)]
        string action = "list",
        [ToolParameter(Description = "Optional target Thing ID on Find.CurrentMap (-1 uses x, z).", Required = false)]
        int thingId = -1,
        [ToolParameter(Description = "Target cell X when thingId < 0.", Required = false)]
        int x = -1,
        [ToolParameter(Description = "Target cell Z when thingId < 0.", Required = false)]
        int z = -1,
        [ToolParameter(Description = "Zero-based option index to execute (-1 matches optionLabel).", Required = false)]
        int optionIndex = -1,
        [ToolParameter(Description = "Option label substring to execute (e.g. '进入休眠舱', '穿戴', '食用', '救援').", Required = false)]
        string? optionLabel = null,
        CancellationToken cancellationToken = default) =>
        RunOnGuiFrameAsync(ctx, () =>
        {
            var map = Find.CurrentMap;
            if (map == null)
                return new { ok = false, error = "Find.CurrentMap is null." };

            var pawns = Find.Selector?.SelectedPawns?.Where(p => p != null && p.Spawned && p.Map == map).ToList() ?? new List<Pawn>();
            if (pawns.Count == 0)
                return new { ok = false, error = "No spawned pawn selected on Find.CurrentMap." };

            IntVec3 targetCell;
            Vector3 clickPos;
            if (thingId > 0)
            {
                var thing = FindThingOnMap(map, thingId);
                if (thing == null || !thing.Spawned)
                    return new { ok = false, error = $"Spawned Thing {thingId} not found on Find.CurrentMap." };
                targetCell = thing.Position;
                clickPos = thing.DrawPos;
            }
            else
            {
                targetCell = new IntVec3(x, 0, z);
                if (!targetCell.InBounds(map))
                    return new { ok = false, error = $"Cell ({x}, {z}) is out of bounds." };
                clickPos = targetCell.ToVector3Shifted();
            }

            var opts = FloatMenuMakerMap.GetOptions(pawns, clickPos, out _) ?? new List<FloatMenuOption>();
            var optList = opts.Select((o, idx) => new
            {
                index = idx,
                label = o.Label,
                disabled = o.Disabled
            }).ToArray();

            string mode = action?.Trim().ToLowerInvariant() ?? "list";
            if (mode != "execute" || (optionIndex < 0 && string.IsNullOrWhiteSpace(optionLabel)))
            {
                return new
                {
                    ok = true,
                    action = "list",
                    cell = new { x = targetCell.x, z = targetCell.z },
                    optionCount = optList.Length,
                    options = optList
                };
            }

            FloatMenuOption? chosen = null;
            if (optionIndex >= 0 && optionIndex < opts.Count)
            {
                chosen = opts[optionIndex];
            }
            else if (!string.IsNullOrWhiteSpace(optionLabel))
            {
                chosen = opts.FirstOrDefault(o => !o.Disabled && o.Label.Contains(optionLabel, StringComparison.OrdinalIgnoreCase))
                         ?? opts.FirstOrDefault(o => o.Label.Contains(optionLabel, StringComparison.OrdinalIgnoreCase));
            }

            if (chosen == null)
                return new { ok = false, error = "Matching FloatMenuOption not found.", options = optList };
            if (chosen.Disabled)
                return new { ok = false, error = $"Option '{chosen.Label}' is disabled.", options = optList };

            chosen.action?.Invoke();
            PulseAutoCoopCursorMap(map.uniqueID, clickPos.x, clickPos.z, chosen.Label, isRightClick: true);
            return new
            {
                ok = true,
                action = "execute",
                cell = new { x = targetCell.x, z = targetCell.z },
                executedOption = chosen.Label,
                optionCount = optList.Length
            };
        }, cancellationToken);

    private static WorldObject? ResolveWorldObject(int worldObjectId, int tileId, int layerId, string? label, string? defName)
    {
        var all = Find.WorldObjects?.AllWorldObjects;
        if (all == null) return null;

        if (worldObjectId > 0)
            return all.FirstOrDefault(w => w != null && w.ID == worldObjectId);

        return all.FirstOrDefault(w =>
        {
            if (w == null) return false;
            if (tileId >= 0 && (w.Tile.tileId != tileId || (w.Tile.Layer?.LayerID ?? 0) != layerId)) return false;
            if (!string.IsNullOrWhiteSpace(defName) &&
                !(w.def?.defName?.Equals(defName, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !w.GetType().Name.Equals(defName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(label) &&
                !(w.LabelCap?.Contains(label, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
            return true;
        });
    }

    private static object DescribeWorldObject(WorldObject wo, float distTiles)
    {
        if (wo is Caravan car2)
        {
            string carInspect = "";
            try { carInspect = car2.GetInspectString() ?? ""; } catch { }
            return new
            {
                id = car2.ID,
                defName = car2.def?.defName ?? "",
                type = car2.GetType().Name,
                label = car2.LabelCap ?? "",
                tileId = car2.Tile.tileId,
                layerId = car2.Tile.Layer?.LayerID ?? 0,
                faction = car2.Faction?.Name ?? "",
                isPlayer = car2.IsPlayerControlled,
                distanceTiles = distTiles >= 0f ? Math.Round(distTiles, 1) : -1.0,
                moving = car2.pather?.Moving ?? false,
                destTileId = car2.pather != null && car2.pather.Destination.Valid ? car2.pather.Destination.tileId : -1,
                pawns = car2.PawnsListForReading?.Select(p => p.LabelShortCap).ToArray() ?? Array.Empty<string>(),
                massUsage = Math.Round(car2.MassUsage, 2),
                massCapacity = Math.Round(car2.MassCapacity, 2),
                inspect = carInspect
            };
        }

        string woInspect = "";
        try { woInspect = wo.GetInspectString() ?? ""; } catch { }
        return new
        {
            id = wo.ID,
            defName = wo.def?.defName ?? "",
            type = wo.GetType().Name,
            label = wo.LabelCap ?? "",
            tileId = wo.Tile.tileId,
            layerId = wo.Tile.Layer?.LayerID ?? 0,
            faction = wo.Faction?.Name ?? "",
            isPlayer = wo.Faction == Faction.OfPlayer,
            hasMap = wo is MapParent mp && mp.HasMap,
            distanceTiles = distTiles >= 0f ? Math.Round(distTiles, 1) : -1.0,
            inspect = woInspect
        };
    }

    private static void CloseOpenTradeWindows()
    {
        var ws = Find.WindowStack;
        var list = ws?.Windows;
        if (ws == null || list == null) return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var w = list[i];
            if (w == null) continue;
            string tn = w.GetType().FullName ?? w.GetType().Name;
            if (w is Dialog_Trade || tn.Contains("DynamicTrade", StringComparison.OrdinalIgnoreCase) || tn.Contains("Dialog_Trade", StringComparison.OrdinalIgnoreCase))
            {
                ws.TryRemove(w, doCloseSound: false);
            }
        }
    }

    private static void NotifyOpenTradeWindowsRefreshed()
    {
        var list = Find.WindowStack?.Windows;
        if (list == null) return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var w = list[i];
            if (w == null) continue;
            var m = w.GetType().GetMethod("RefreshData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? w.GetType().GetMethod("Notify_TransferablesChanged", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? w.GetType().GetMethod("CacheTradeables", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (m != null && m.GetParameters().Length == 0)
            {
                try { m.Invoke(w, null); } catch { }
            }
        }
    }
}
