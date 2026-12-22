using System.Reflection;
using System.Text;
using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    private static readonly FieldInfo? DesignatorPlaceRotField =
        typeof(Designator_Place).GetField("placingRot", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? DesignatorBuildStuffField =
        typeof(Designator_Build).GetField("stuffDef", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? DesignatorDropdownElementsField =
        typeof(Designator_Dropdown).GetField("elements", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    /// <summary>
    /// Returns the exact short display label drawn beneath a colonist's portrait in ColonistBar
    /// (matches GenMapUI.GetPawnLabel -> pawn.LabelShortCap, i.e., NameTriple.Nick, never NameTriple.First).
    /// </summary>
    public static string ResolveColonistPortraitLabel(Pawn? pawn)
    {
        if (pawn == null) return string.Empty;
        try
        {
            string? shortCap = pawn.LabelShortCap;
            if (!string.IsNullOrWhiteSpace(shortCap))
                return shortCap.Trim();
        }
        catch { }

        if (pawn.Name is NameTriple triple)
        {
            if (!string.IsNullOrWhiteSpace(triple.Nick)) return triple.Nick.Trim();
            if (!string.IsNullOrWhiteSpace(triple.First)) return triple.First.Trim();
            if (!string.IsNullOrWhiteSpace(triple.Last)) return triple.Last.Trim();
        }
        else if (pawn.Name is NameSingle single && !string.IsNullOrWhiteSpace(single.Name))
        {
            return single.Name.Trim();
        }

        return pawn.LabelShort ?? pawn.LabelCap ?? string.Empty;
    }

    /// <summary>
    /// Pure helper for unit-testable room layout geometry: computes interior floor bounds and wall segments
    /// around a south-centered door cell without overlapping wall endpoints.
    /// </summary>
    public static (CellRect Interior, IntVec3 DoorCell, IntVec3 DoorInsideCell, IntVec3 DoorOutsideCell, List<(int X, int Z, int Width, int Height)> WallSegments)
        ComputeRoomLayout(int minX, int minZ, int outerWidth, int outerHeight)
    {
        int maxX = minX + outerWidth - 1;
        int maxZ = minZ + outerHeight - 1;
        var interior = new CellRect(minX + 1, minZ + 1, Math.Max(1, outerWidth - 2), Math.Max(1, outerHeight - 2));
        int doorX = minX + outerWidth / 2;
        int doorZ = minZ;
        var doorCell = new IntVec3(doorX, 0, doorZ);
        var doorInside = new IntVec3(doorX, 0, doorZ + 1);
        var doorOutside = new IntVec3(doorX, 0, doorZ - 1);

        var segs = new List<(int X, int Z, int Width, int Height)>
        {
            (minX, maxZ, outerWidth, 1),                      // North wall
            (minX, minZ, 1, outerHeight - 1),                 // West wall (minZ..maxZ-1)
            (maxX, minZ, 1, outerHeight - 1),                 // East wall (minZ..maxZ-1)
        };
        int southLeftW = doorX - (minX + 1);
        if (southLeftW > 0)
            segs.Add((minX + 1, minZ, southLeftW, 1));        // South wall left of door
        int southRightStart = doorX + 1;
        int southRightW = maxX - southRightStart;
        if (southRightW > 0)
            segs.Add((southRightStart, minZ, southRightW, 1)); // South wall right of door

        return (interior, doorCell, doorInside, doorOutside, segs);
    }

    /// <summary>
    /// Pure helper checking whether a candidate footprint/interaction footprint collides with occupied cells
    /// or reserved doorway clearance cells.
    /// </summary>
    public static bool HasFootprintConflict(
        CellRect occupiedRect,
        IEnumerable<IntVec3>? interactionCells,
        HashSet<(int X, int Z)> blockedCells,
        HashSet<(int X, int Z)>? doorClearanceCells = null,
        CellRect? requireInsideRect = null)
    {
        foreach (var c in occupiedRect)
        {
            if (requireInsideRect.HasValue && !requireInsideRect.Value.Contains(c))
                return true;
            if (blockedCells.Contains((c.x, c.z)))
                return true;
            if (doorClearanceCells != null && doorClearanceCells.Contains((c.x, c.z)))
                return true;
        }
        if (interactionCells != null)
        {
            foreach (var ic in interactionCells)
            {
                if (requireInsideRect.HasValue && !requireInsideRect.Value.Contains(ic))
                    return true;
                if (blockedCells.Contains((ic.x, ic.z)))
                    return true;
            }
        }
        return false;
    }

    private static BuildableDef? ResolveBuildableDef(string defName)
    {
        if (string.IsNullOrWhiteSpace(defName)) return null;
        string trimmed = defName.Trim();
        ThingDef? td = DefDatabase<ThingDef>.GetNamedSilentFail(trimmed);
        if (td != null) return td;
        TerrainDef? terr = DefDatabase<TerrainDef>.GetNamedSilentFail(trimmed);
        if (terr != null) return terr;
        // Case-insensitive fallback
        foreach (var t in DefDatabase<ThingDef>.AllDefsListForReading)
        {
            if (string.Equals(t.defName, trimmed, StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    private static ThingDef? ResolveStuffDef(BuildableDef def, string? stuffDefName)
    {
        if (!def.MadeFromStuff) return null;
        if (!string.IsNullOrWhiteSpace(stuffDefName))
        {
            var named = DefDatabase<ThingDef>.GetNamedSilentFail(stuffDefName.Trim());
            if (named != null) return named;
        }
        var wood = ThingDefOf.WoodLog;
        if (wood != null && def.stuffCategories != null && wood.stuffProps?.categories != null &&
            def.stuffCategories.Any(c => wood.stuffProps.categories.Contains(c)))
        {
            return wood;
        }
        return GenStuff.DefaultStuffFor(def);
    }

    private static bool IsDoorLike(BuildableDef? def)
    {
        if (def is not ThingDef td) return false;
        return td.IsDoor || typeof(Building_Door).IsAssignableFrom(td.thingClass);
    }

    private static bool IsWallLike(BuildableDef? def)
    {
        if (def is not ThingDef td) return false;
        return td == ThingDefOf.Wall ||
               (td.building != null && td.building.isPlaceOverableWall) ||
               string.Equals(td.defName, "Wall", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConstructibleOrBuildingThing(Thing t, out BuildableDef? builtDef, out string kind)
    {
        if (t is Blueprint bp)
        {
            builtDef = bp.def.entityDefToBuild;
            kind = "blueprint";
            return builtDef != null;
        }
        if (t is Frame fr)
        {
            builtDef = fr.def.entityDefToBuild;
            kind = "frame";
            return builtDef != null;
        }
        if (t is Building b)
        {
            builtDef = b.def;
            kind = "building";
            return true;
        }
        builtDef = null;
        kind = string.Empty;
        return false;
    }

    private static List<IntVec3> GetInteractionCellsSafe(BuildableDef def, IntVec3 center, Rot4 rot, Map map)
    {
        var result = new List<IntVec3>();
        if (def is ThingDef td && td.HasSingleOrMultipleInteractionCells)
        {
            try
            {
                foreach (var ic in ThingUtility.InteractionCellsWhenAt(td, center, rot, map))
                    result.Add(ic);
            }
            catch { }
        }
        return result;
    }

    private static string RotToName(Rot4 rot) => rot.AsInt switch
    {
        0 => "North",
        1 => "East",
        2 => "South",
        3 => "West",
        _ => "North"
    };

    private static (bool Ok, string Reason, CellRect Occupied, List<IntVec3> InteractionCells) EvaluatePlacement(
        Map map,
        BuildableDef def,
        ThingDef? stuffDef,
        IntVec3 center,
        Rot4 rot,
        CellRect? insideRect,
        bool avoidExistingBuildings,
        bool avoidDoorAdjacent)
    {
        CellRect occ = GenAdj.OccupiedRect(center, rot, def.Size);
        var inter = GetInteractionCellsSafe(def, center, rot, map);

        if (!center.InBounds(map))
            return (false, "Center cell out of map bounds.", occ, inter);

        foreach (var c in occ)
        {
            if (!c.InBounds(map))
                return (false, $"Occupied cell ({c.x},{c.z}) out of bounds.", occ, inter);
            if (c.Fogged(map))
                return (false, $"Occupied cell ({c.x},{c.z}) is fogged.", occ, inter);
            if (insideRect.HasValue && !insideRect.Value.Contains(c))
                return (false, $"Occupied cell ({c.x},{c.z}) falls outside required interior bounds.", occ, inter);
        }

        bool placingDoor = IsDoorLike(def);
        bool placingWall = IsWallLike(def);

        // Engine-authoritative CanPlaceBlueprintAt validation
        AcceptanceReport engineReport = GenConstruct.CanPlaceBlueprintAt(
            def, center, rot, map, godMode: false, thingToIgnore: null, thing: null, stuffDef: stuffDef);
        if (!engineReport.Accepted)
        {
            string msg = string.IsNullOrWhiteSpace(engineReport.Reason)
                ? "GenConstruct.CanPlaceBlueprintAt rejected placement."
                : engineReport.Reason;
            return (false, msg, occ, inter);
        }

        // Strict non-overlap against existing buildings/blueprints/frames (prevents overwriting teammate blueprints!)
        if (avoidExistingBuildings)
        {
            foreach (var c in occ)
            {
                var list = c.GetThingList(map);
                for (int i = 0; i < list.Count; i++)
                {
                    if (!IsConstructibleOrBuildingThing(list[i], out var existingBuilt, out var kind))
                        continue;
                    if (existingBuilt is TerrainDef)
                        continue;
                    if (placingDoor && IsWallLike(existingBuilt))
                        continue; // Doors are intentionally allowed over walls/wall blueprints
                    return (false, $"Cell ({c.x},{c.z}) already occupied by {kind} '{existingBuilt?.defName ?? list[i].def.defName}'.", occ, inter);
                }
            }
        }

        // Interaction cells must stay inside room bounds (if given), standable, and not occupied by walls/buildings/doors
        foreach (var ic in inter)
        {
            if (!ic.InBounds(map))
                return (false, $"Interaction cell ({ic.x},{ic.z}) out of bounds.", occ, inter);
            if (insideRect.HasValue && !insideRect.Value.Contains(ic))
                return (false, $"Interaction cell ({ic.x},{ic.z}) falls outside required interior bounds.", occ, inter);
            var icThings = ic.GetThingList(map);
            for (int i = 0; i < icThings.Count; i++)
            {
                if (!IsConstructibleOrBuildingThing(icThings[i], out var exBuilt, out var kind))
                    continue;
                if (exBuilt is TerrainDef)
                    continue;
                if (IsDoorLike(exBuilt) || (exBuilt is ThingDef exTd && exTd.passability != Traversability.Standable))
                    return (false, $"Interaction cell ({ic.x},{ic.z}) blocked by {kind} '{exBuilt?.defName}'.", occ, inter);
            }
        }

        // Keep doorway front/back tiles clear for non-wall/non-door furniture so pawns never get trapped
        if (avoidDoorAdjacent && !placingDoor && !placingWall)
        {
            foreach (var c in occ)
            {
                foreach (var adj in GenAdjFast.AdjacentCellsCardinal(c))
                {
                    if (!adj.InBounds(map)) continue;
                    var adjList = adj.GetThingList(map);
                    for (int i = 0; i < adjList.Count; i++)
                    {
                        if (IsConstructibleOrBuildingThing(adjList[i], out var exBuilt, out _) && IsDoorLike(exBuilt))
                            return (false, $"Cell ({c.x},{c.z}) would block doorway clearance adjacent to door at ({adj.x},{adj.z}).", occ, inter);
                    }
                }
            }
        }

        return (true, string.Empty, occ, inter);
    }

    private static Designator_Build? FindSingletonBuildDesignator(BuildableDef def)
    {
        if (Find.DesignatorManager?.SelectedDesignator is Designator_Build sel && sel.PlacingDef == def)
            return sel;

        foreach (var cat in DefDatabase<DesignationCategoryDef>.AllDefsListForReading)
        {
            var resolved = cat.ResolvedAllowedDesignators;
            if (resolved == null) continue;
            foreach (var d in resolved)
            {
                if (d is Designator_Build db && db.PlacingDef == def)
                    return db;
                if (d is Designator_Dropdown dd &&
                    DesignatorDropdownElementsField?.GetValue(dd) is List<Designator> elems)
                {
                    for (int i = 0; i < elems.Count; i++)
                    {
                        if (elems[i] is Designator_Build innerDb && innerDb.PlacingDef == def)
                            return innerDb;
                    }
                }
            }
        }
        return new Designator_Build(def);
    }

    private static List<object> CollectColonistPortraits(Map map)
    {
        var result = new List<object>();
        var seen = new HashSet<int>();

        void AddPawn(Pawn? p, bool fromBar)
        {
            if (p == null || !seen.Add(p.thingIDNumber)) return;
            var nt = p.Name as NameTriple;
            result.Add(new
            {
                thingId = p.thingIDNumber,
                portraitLabel = ResolveColonistPortraitLabel(p),
                nick = nt?.Nick ?? ResolveColonistPortraitLabel(p),
                firstName = nt?.First ?? string.Empty,
                fullName = p.Name?.ToStringFull ?? p.LabelCap,
                title = p.story?.TitleShortCap ?? string.Empty,
                pos = new { x = p.Position.x, z = p.Position.z },
                fromColonistBar = fromBar,
            });
        }

        var entries = Find.ColonistBar?.Entries;
        if (entries != null && entries.Count > 0)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.pawn != null && (e.map == null || e.map == map))
                    AddPawn(e.pawn, fromBar: true);
            }
        }

        var free = map.mapPawns?.FreeColonists;
        if (free != null)
        {
            for (int i = 0; i < free.Count; i++)
                AddPawn(free[i], fromBar: false);
        }

        return result;
    }

    [Tool("rimui/scan_map_region",
        Description = "Scan live map occupancy, ASCII layout, buildings/blueprints/frames, zones, fertile terrain, and exact ColonistBar portrait labels (pawn.LabelShortCap).",
        ResultDescription = "{ ok, center, bounds, legend, asciiMap, structures, zones, colonistPortraits, terrainCounts, nearestFertile }")]
    public Task<object> ScanMapRegion(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Center X (defaults to camera center).", Required = false)] int centerX = -1,
        [ToolParameter(Description = "Center Z (defaults to camera center).", Required = false)] int centerZ = -1,
        [ToolParameter(Description = "Half-size radius in cells (4..22, default 14).", Required = false)] int radius = 14,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            int r = Math.Clamp(radius, 4, 22);
            if (centerX < 0 || centerZ < 0)
            {
                var camPos = Find.CameraDriver?.MapPosition ?? new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
                centerX = camPos.x;
                centerZ = camPos.z;
            }

            int minX = Math.Clamp(centerX - r, 0, map.Size.x - 1);
            int maxX = Math.Clamp(centerX + r, 0, map.Size.x - 1);
            int minZ = Math.Clamp(centerZ - r, 0, map.Size.z - 1);
            int maxZ = Math.Clamp(centerZ + r, 0, map.Size.z - 1);

            var rows = new List<string>(maxZ - minZ + 1);
            var seenStructIds = new HashSet<int>();
            var structures = new List<object>();
            var nearestFertile = new List<(int DistSq, int X, int Z, string Terrain)>();
            int richCount = 0, soilCount = 0, gravelCount = 0, woodPlantCount = 0, openBuildableCount = 0;

            for (int z = maxZ; z >= minZ; z--)
            {
                var sb = new StringBuilder(maxX - minX + 8);
                sb.Append($"z{z:D3}|");
                for (int x = minX; x <= maxX; x++)
                {
                    var cell = new IntVec3(x, 0, z);
                    char glyph = '.';
                    if (cell.Fogged(map))
                    {
                        glyph = '?';
                    }
                    else
                    {
                        var terr = map.terrainGrid.TerrainAt(cell);
                        string tDef = terr?.defName ?? string.Empty;
                        bool standable = cell.Standable(map);
                        bool unbuildable = !standable || tDef.Contains("Water") || tDef.Contains("Marsh") || tDef.Contains("Mud");

                        if (unbuildable)
                        {
                            glyph = 'W';
                        }
                        else if (tDef == "SoilRich")
                        {
                            glyph = 'R';
                            richCount++;
                            nearestFertile.Add(((x - centerX) * (x - centerX) + (z - centerZ) * (z - centerZ), x, z, tDef));
                        }
                        else if (tDef == "Soil" || tDef == "MossyTerrain")
                        {
                            glyph = 'S';
                            soilCount++;
                            nearestFertile.Add(((x - centerX) * (x - centerX) + (z - centerZ) * (z - centerZ), x, z, tDef));
                        }
                        else if (tDef == "Gravel")
                        {
                            glyph = 'G';
                            gravelCount++;
                            nearestFertile.Add(((x - centerX) * (x - centerX) + (z - centerZ) * (z - centerZ), x, z, tDef));
                        }
                        else
                        {
                            openBuildableCount++;
                        }

                        var things = cell.GetThingList(map);
                        for (int i = 0; i < things.Count; i++)
                        {
                            var th = things[i];
                            if (IsConstructibleOrBuildingThing(th, out var builtDef, out var kind))
                            {
                                if (builtDef is TerrainDef) continue;
                                if (IsDoorLike(builtDef)) glyph = 'D';
                                else if (IsWallLike(builtDef) || (builtDef is ThingDef btd && btd.building?.isNaturalRock == true)) glyph = '#';
                                else glyph = 'B';

                                bool isNaturalRock = th is Building && th.def.building?.isNaturalRock == true;
                                if ((!isNaturalRock || structures.Count < 40) && seenStructIds.Add(th.thingIDNumber))
                                {
                                    var occ = th.OccupiedRect();
                                    var inter = builtDef != null
                                        ? GetInteractionCellsSafe(builtDef, th.Position, th.Rotation, map)
                                        : new List<IntVec3>();
                                    structures.Add(new
                                    {
                                        thingId = th.thingIDNumber,
                                        defName = builtDef?.defName ?? th.def.defName,
                                        label = builtDef?.label ?? th.LabelNoCount,
                                        kind,
                                        isPlayer = th.Faction == Faction.OfPlayer,
                                        center = new { x = th.Position.x, z = th.Position.z },
                                        rot = th.Rotation.AsInt,
                                        occupiedRect = new { minX = occ.minX, minZ = occ.minZ, maxX = occ.maxX, maxZ = occ.maxZ },
                                        interactionCells = inter.Select(ic => new { x = ic.x, z = ic.z }).ToArray(),
                                    });
                                }
                            }
                            else if (glyph is '.' or 'R' or 'S' or 'G' && th is Plant pl && pl.def.plant?.harvestTag == "Wood")
                            {
                                glyph = 'T';
                                woodPlantCount++;
                            }
                        }
                    }
                    sb.Append(glyph);
                }
                rows.Add(sb.ToString());
            }

            var zones = new List<object>();
            var allZones = map.zoneManager?.AllZones;
            if (allZones != null)
            {
                for (int i = 0; i < allZones.Count; i++)
                {
                    var zn = allZones[i];
                    if (zn?.cells == null || zn.cells.Count == 0) continue;
                    int zMinX = int.MaxValue, zMaxX = int.MinValue, zMinZ = int.MaxValue, zMaxZ = int.MinValue;
                    bool intersects = false;
                    for (int k = 0; k < zn.cells.Count; k++)
                    {
                        var c = zn.cells[k];
                        if (c.x < zMinX) zMinX = c.x;
                        if (c.x > zMaxX) zMaxX = c.x;
                        if (c.z < zMinZ) zMinZ = c.z;
                        if (c.z > zMaxZ) zMaxZ = c.z;
                        if (c.x >= minX && c.x <= maxX && c.z >= minZ && c.z <= maxZ) intersects = true;
                    }
                    if (!intersects) continue;
                    zones.Add(new
                    {
                        label = zn.label,
                        zoneType = zn.GetType().Name,
                        cellCount = zn.cells.Count,
                        bounds = new { minX = zMinX, minZ = zMinZ, maxX = zMaxX, maxZ = zMaxZ },
                    });
                }
            }

            nearestFertile.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            var fertileSample = nearestFertile.Take(12).Select(f => new { x = f.X, z = f.Z, terrain = f.Terrain }).ToArray();

            return new
            {
                ok = true,
                center = new { x = centerX, z = centerZ },
                bounds = new { minX, minZ, maxX, maxZ },
                worldTechLevel = ReadActiveWorldTechLevel(),
                legend = "#=wall/rock D=door B=building/blueprint R=SoilRich S=Soil G=Gravel T=woodPlant W=water/blocked .=open ?=fog",
                asciiMap = rows,
                structures,
                zones,
                colonistPortraits = CollectColonistPortraits(map),
                terrainCounts = new { richSoil = richCount, soil = soilCount, gravel = gravelCount, woodPlants = woodPlantCount, openBuildable = openBuildableCount },
                nearestFertile = fertileSample,
            };
        }, cancellationToken);

    [Tool("rimui/find_clear_room_site",
        Description = "Find a 100% obstacle-free room footprint near (nearX, nearZ) verified against live terrain, rocks, water, and existing buildings/blueprints, returning interior bounds, doorway clearance, and wall segments.",
        ResultDescription = "{ ok, outerRect, interiorRect, doorCell, doorInsideCell, doorOutsideCell, wallSegments }")]
    public Task<object> FindClearRoomSite(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Preferred center X.", Required = false)] int nearX = -1,
        [ToolParameter(Description = "Preferred center Z.", Required = false)] int nearZ = -1,
        [ToolParameter(Description = "Outer width including walls (5..16, default 9).", Required = false)] int outerWidth = 9,
        [ToolParameter(Description = "Outer height including walls (5..14, default 7).", Required = false)] int outerHeight = 7,
        [ToolParameter(Description = "Search radius in cells (4..28, default 18).", Required = false)] int searchRadius = 18,
        [ToolParameter(Description = "Wall stuffDefName (default WoodLog).", Required = false)] string? stuffDefName = "WoodLog",
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            int w = Math.Clamp(outerWidth, 5, 16);
            int h = Math.Clamp(outerHeight, 5, 14);
            int sr = Math.Clamp(searchRadius, 4, 28);
            if (nearX < 0 || nearZ < 0)
            {
                var camPos = Find.CameraDriver?.MapPosition ?? new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
                nearX = camPos.x;
                nearZ = camPos.z;
            }

            var wallDef = ThingDefOf.Wall;
            var doorDef = ThingDefOf.Door;
            var stuff = ResolveStuffDef(wallDef, stuffDefName);

            int bestDist = int.MaxValue;
            int bestMinX = -1, bestMinZ = -1;

            int minCandX = Math.Max(4, nearX - sr);
            int maxCandX = Math.Min(map.Size.x - w - 4, nearX + sr);
            int minCandZ = Math.Max(4, nearZ - sr);
            int maxCandZ = Math.Min(map.Size.z - h - 4, nearZ + sr);

            for (int x0 = minCandX; x0 <= maxCandX; x0++)
            {
                for (int z0 = minCandZ; z0 <= maxCandZ; z0++)
                {
                    int cx = x0 + w / 2;
                    int cz = z0 + h / 2;
                    int distSq = (cx - nearX) * (cx - nearX) + (cz - nearZ) * (cz - nearZ);
                    if (distSq >= bestDist) continue;

                    var layout = ComputeRoomLayout(x0, z0, w, h);
                    if (!layout.DoorOutsideCell.InBounds(map) ||
                        layout.DoorOutsideCell.Fogged(map) ||
                        !layout.DoorOutsideCell.Standable(map))
                    {
                        continue;
                    }

                    bool siteOk = true;
                    // Check every cell in the outer footprint
                    for (int x = x0; x < x0 + w && siteOk; x++)
                    {
                        for (int z = z0; z < z0 + h; z++)
                        {
                            var cell = new IntVec3(x, 0, z);
                            if (!cell.InBounds(map) || cell.Fogged(map))
                            {
                                siteOk = false;
                                break;
                            }
                            bool isPerimeter = (x == x0 || x == x0 + w - 1 || z == z0 || z == z0 + h - 1);
                            if (isPerimeter)
                            {
                                var bDef = (cell == layout.DoorCell) ? (BuildableDef)doorDef : wallDef;
                                var eval = EvaluatePlacement(map, bDef, stuff, cell, Rot4.North, null, avoidExistingBuildings: true, avoidDoorAdjacent: false);
                                if (!eval.Ok)
                                {
                                    siteOk = false;
                                    break;
                                }
                            }
                            else
                            {
                                // Interior floor must be standable, non-water, and completely free of existing buildings/blueprints/frames
                                var terr = map.terrainGrid.TerrainAt(cell);
                                string tDef = terr?.defName ?? string.Empty;
                                if (!cell.Standable(map) || tDef.Contains("Water") || tDef.Contains("Marsh") || tDef.Contains("Mud"))
                                {
                                    siteOk = false;
                                    break;
                                }
                                var list = cell.GetThingList(map);
                                for (int i = 0; i < list.Count; i++)
                                {
                                    if (IsConstructibleOrBuildingThing(list[i], out var exBuilt, out _) && exBuilt is not TerrainDef)
                                    {
                                        siteOk = false;
                                        break;
                                    }
                                }
                                if (!siteOk) break;
                            }
                        }
                    }

                    if (siteOk)
                    {
                        bestDist = distSq;
                        bestMinX = x0;
                        bestMinZ = z0;
                    }
                }
            }

            if (bestMinX < 0)
                return new { ok = false, error = $"No clear {w}x{h} room site found within radius {sr} of ({nearX},{nearZ})." };

            var chosen = ComputeRoomLayout(bestMinX, bestMinZ, w, h);
            return new
            {
                ok = true,
                outerRect = new { minX = bestMinX, minZ = bestMinZ, maxX = bestMinX + w - 1, maxZ = bestMinZ + h - 1, width = w, height = h },
                interiorRect = new { minX = chosen.Interior.minX, minZ = chosen.Interior.minZ, maxX = chosen.Interior.maxX, maxZ = chosen.Interior.maxZ, width = chosen.Interior.Width, height = chosen.Interior.Height },
                doorCell = new { x = chosen.DoorCell.x, z = chosen.DoorCell.z },
                doorInsideCell = new { x = chosen.DoorInsideCell.x, z = chosen.DoorInsideCell.z },
                doorOutsideCell = new { x = chosen.DoorOutsideCell.x, z = chosen.DoorOutsideCell.z },
                wallSegments = chosen.WallSegments.Select(s => new { x = s.X, z = s.Z, width = s.Width, height = s.Height }).ToArray(),
            };
        }, cancellationToken);

    [Tool("rimui/find_valid_placement",
        Description = "Find the nearest conflict-free (x, z, rotation) for placing a building/blueprint using RimWorld's real GenConstruct.CanPlaceBlueprintAt, checking multi-cell footprints, interaction cells, existing buildings/blueprints, and doorway clearance.",
        ResultDescription = "{ ok, defName, requestedValid, requestedRejectReason, relocated, x, z, rotation, rotationName, size, occupiedRect, interactionCells }")]
    public Task<object> FindValidPlacement(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Buildable defName (e.g. SimpleResearchBench, FueledStove, ButcherSpot, SleepingSpot, Wall, Door).", Required = true)] string defName,
        [ToolParameter(Description = "Preferred center X.", Required = true)] int nearX,
        [ToolParameter(Description = "Preferred center Z.", Required = true)] int nearZ,
        [ToolParameter(Description = "Outward search radius in cells (0..20, default 10).", Required = false)] int searchRadius = 10,
        [ToolParameter(Description = "Optional stuffDefName (e.g. WoodLog).", Required = false)] string? stuffDefName = null,
        [ToolParameter(Description = "Preferred rotation 0=North,1=East,2=South,3=West (-1=auto try all).", Required = false)] int preferredRotation = -1,
        [ToolParameter(Description = "Optional interior bound minX (-1=unbounded).", Required = false)] int minX = -1,
        [ToolParameter(Description = "Optional interior bound minZ (-1=unbounded).", Required = false)] int minZ = -1,
        [ToolParameter(Description = "Optional interior bound maxX (-1=unbounded).", Required = false)] int maxX = -1,
        [ToolParameter(Description = "Optional interior bound maxZ (-1=unbounded).", Required = false)] int maxZ = -1,
        [ToolParameter(Description = "Reject cells occupied by any existing building/blueprint/frame (default true).", Required = false)] bool avoidExistingBuildings = true,
        [ToolParameter(Description = "Reject cells adjacent to doors for furniture/benches (default true).", Required = false)] bool avoidDoorAdjacent = true,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            var def = ResolveBuildableDef(defName);
            if (def == null) return new { ok = false, error = $"Unknown BuildableDef '{defName}'." };
            var stuff = ResolveStuffDef(def, stuffDefName);

            CellRect? insideRect = (minX >= 0 && minZ >= 0 && maxX >= minX && maxZ >= minZ)
                ? CellRect.FromLimits(minX, minZ, maxX, maxZ)
                : null;

            var rots = new List<Rot4>(4);
            if (def is ThingDef tdRot && !tdRot.rotatable)
            {
                rots.Add(def.defaultPlacingRot);
            }
            else
            {
                if (preferredRotation is >= 0 and <= 3) rots.Add(new Rot4(preferredRotation));
                foreach (int rInt in new[] { 2, 0, 1, 3 })
                {
                    var rr = new Rot4(rInt);
                    if (!rots.Contains(rr)) rots.Add(rr);
                }
            }

            // First check exact requested cell
            string firstRejectReason = string.Empty;
            var reqCell = new IntVec3(nearX, 0, nearZ);
            for (int ri = 0; ri < rots.Count; ri++)
            {
                var eval = EvaluatePlacement(map, def, stuff, reqCell, rots[ri], insideRect, avoidExistingBuildings, avoidDoorAdjacent);
                if (eval.Ok)
                {
                    return new
                    {
                        ok = true,
                        defName = def.defName,
                        stuffDefName = stuff?.defName,
                        requestedValid = true,
                        requestedRejectReason = string.Empty,
                        relocated = false,
                        x = reqCell.x,
                        z = reqCell.z,
                        rotation = rots[ri].AsInt,
                        rotationName = RotToName(rots[ri]),
                        size = new { x = def.Size.x, z = def.Size.z },
                        occupiedRect = new { minX = eval.Occupied.minX, minZ = eval.Occupied.minZ, maxX = eval.Occupied.maxX, maxZ = eval.Occupied.maxZ },
                        interactionCells = eval.InteractionCells.Select(ic => new { x = ic.x, z = ic.z }).ToArray(),
                    };
                }
                if (string.IsNullOrEmpty(firstRejectReason))
                    firstRejectReason = eval.Reason;
            }

            // Spiral outward in exact Euclidean distance order
            int sr = Math.Clamp(searchRadius, 0, 20);
            var candidates = new List<(int DistSq, int X, int Z)>();
            int loX = insideRect.HasValue ? Math.Max(insideRect.Value.minX, nearX - sr) : Math.Max(2, nearX - sr);
            int hiX = insideRect.HasValue ? Math.Min(insideRect.Value.maxX, nearX + sr) : Math.Min(map.Size.x - 3, nearX + sr);
            int loZ = insideRect.HasValue ? Math.Max(insideRect.Value.minZ, nearZ - sr) : Math.Max(2, nearZ - sr);
            int hiZ = insideRect.HasValue ? Math.Min(insideRect.Value.maxZ, nearZ + sr) : Math.Min(map.Size.z - 3, nearZ + sr);

            for (int x = loX; x <= hiX; x++)
            {
                for (int z = loZ; z <= hiZ; z++)
                {
                    if (x == nearX && z == nearZ) continue;
                    int d2 = (x - nearX) * (x - nearX) + (z - nearZ) * (z - nearZ);
                    if (d2 <= sr * sr)
                        candidates.Add((d2, x, z));
                }
            }
            candidates.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

            for (int i = 0; i < candidates.Count; i++)
            {
                var candCell = new IntVec3(candidates[i].X, 0, candidates[i].Z);
                for (int ri = 0; ri < rots.Count; ri++)
                {
                    var eval = EvaluatePlacement(map, def, stuff, candCell, rots[ri], insideRect, avoidExistingBuildings, avoidDoorAdjacent);
                    if (eval.Ok)
                    {
                        return new
                        {
                            ok = true,
                            defName = def.defName,
                            stuffDefName = stuff?.defName,
                            requestedValid = false,
                            requestedRejectReason = firstRejectReason,
                            relocated = true,
                            x = candCell.x,
                            z = candCell.z,
                            rotation = rots[ri].AsInt,
                            rotationName = RotToName(rots[ri]),
                            size = new { x = def.Size.x, z = def.Size.z },
                            occupiedRect = new { minX = eval.Occupied.minX, minZ = eval.Occupied.minZ, maxX = eval.Occupied.maxX, maxZ = eval.Occupied.maxZ },
                            interactionCells = eval.InteractionCells.Select(ic => new { x = ic.x, z = ic.z }).ToArray(),
                        };
                    }
                }
            }

            return new
            {
                ok = false,
                defName = def.defName,
                requestedValid = false,
                requestedRejectReason = firstRejectReason,
                error = $"No valid non-conflicting placement for '{def.defName}' within radius {sr} of ({nearX},{nearZ}). Initial reject: {firstRejectReason}",
            };
        }, cancellationToken);

    [Tool("rimui/place_blueprint_checked",
        Description = "Validate placement against live map occupancy and commit a real Designator_Build.DesignateSingleCell with exact rotation and stuffDef, failing closed with a clear reason if any conflict exists.",
        ResultDescription = "{ ok, placed, defName, x, z, rotation, occupiedRect, interactionCells, verifiedLocalThingId, verifiedKind, reason }")]
    public Task<object> PlaceBlueprintChecked(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Buildable defName (e.g. SimpleResearchBench, FueledStove, ButcherSpot, SleepingSpot, Wall, Door).", Required = true)] string defName,
        [ToolParameter(Description = "Target center X.", Required = true)] int x,
        [ToolParameter(Description = "Target center Z.", Required = true)] int z,
        [ToolParameter(Description = "Exact rotation 0=North,1=East,2=South,3=West (default 0).", Required = false)] int rotation = 0,
        [ToolParameter(Description = "Optional stuffDefName (e.g. WoodLog).", Required = false)] string? stuffDefName = null,
        [ToolParameter(Description = "Reject cells occupied by any existing building/blueprint/frame (default true).", Required = false)] bool avoidExistingBuildings = true,
        [ToolParameter(Description = "Reject cells adjacent to doors for furniture/benches (default true).", Required = false)] bool avoidDoorAdjacent = true,
        [ToolParameter(Description = "Keep designator selected after placing (default false).", Required = false)] bool keepSelected = false,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, placed = false, reason = "No active map." };

            var def = ResolveBuildableDef(defName);
            if (def == null) return new { ok = false, placed = false, reason = $"Unknown BuildableDef '{defName}'." };
            var stuff = ResolveStuffDef(def, stuffDefName);
            var cell = new IntVec3(x, 0, z);
            var rot = new Rot4(rotation);

            var eval = EvaluatePlacement(map, def, stuff, cell, rot, null, avoidExistingBuildings, avoidDoorAdjacent);
            if (!eval.Ok)
            {
                return new
                {
                    ok = false,
                    placed = false,
                    defName = def.defName,
                    x,
                    z,
                    rotation = rot.AsInt,
                    reason = eval.Reason,
                };
            }

            var des = FindSingletonBuildDesignator(def);
            if (des == null)
                return new { ok = false, placed = false, defName = def.defName, x, z, reason = "Could not resolve Designator_Build." };

            if (stuff != null)
                DesignatorBuildStuffField?.SetValue(des, stuff);
            DesignatorPlaceRotField?.SetValue(des, rot);
            Find.DesignatorManager?.Select(des);
            // Re-apply after Select() because Selected() resets placingRot to defaultPlacingRot
            if (stuff != null)
                DesignatorBuildStuffField?.SetValue(des, stuff);
            DesignatorPlaceRotField?.SetValue(des, rot);

            AcceptanceReport desReport = des.CanDesignateCell(cell);
            if (!desReport.Accepted)
            {
                if (!keepSelected) Find.DesignatorManager?.Deselect();
                return new
                {
                    ok = false,
                    placed = false,
                    defName = def.defName,
                    x,
                    z,
                    rotation = rot.AsInt,
                    reason = string.IsNullOrWhiteSpace(desReport.Reason) ? "Designator_Build.CanDesignateCell rejected." : desReport.Reason,
                };
            }

            des.DesignateSingleCell(cell);
            if (!keepSelected)
                Find.DesignatorManager?.Deselect();
            PulseAutoCoopCursorMap(map.uniqueID, cell.x + 0.5f, cell.z + 0.5f, def.LabelCap.ToString());

            // Check local map immediately for newly spawned blueprint/building (on Client mirror this may arrive next tick via Host sync)
            int verifiedId = -1;
            string verifiedKind = string.Empty;
            var afterThings = cell.GetThingList(map);
            for (int i = 0; i < afterThings.Count; i++)
            {
                if (IsConstructibleOrBuildingThing(afterThings[i], out var builtDef, out var kind) && builtDef == def)
                {
                    verifiedId = afterThings[i].thingIDNumber;
                    verifiedKind = kind;
                    break;
                }
            }

            return new
            {
                ok = true,
                placed = true,
                defName = def.defName,
                stuffDefName = stuff?.defName,
                x,
                z,
                rotation = rot.AsInt,
                rotationName = RotToName(rot),
                occupiedRect = new { minX = eval.Occupied.minX, minZ = eval.Occupied.minZ, maxX = eval.Occupied.maxX, maxZ = eval.Occupied.maxZ },
                interactionCells = eval.InteractionCells.Select(ic => new { x = ic.x, z = ic.z }).ToArray(),
                verifiedLocalThingId = verifiedId,
                verifiedKind,
                reason = string.Empty,
            };
        }, cancellationToken);

    private static string ReadActiveWorldTechLevel()
    {
        try
        {
            var wtlType = GenTypes.GetTypeInAnyAssembly("WorldTechLevel.WorldTechLevel");
            if (wtlType == null) return string.Empty;
            var curProp = wtlType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var val = curProp?.GetValue(null);
            return val?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryApplyWorldTechLevel(string? techLevelName, out string detail)
    {
        detail = string.Empty;
        if (string.IsNullOrWhiteSpace(techLevelName))
            return false;

        if (!Enum.TryParse<TechLevel>(techLevelName.Trim(), ignoreCase: true, out var targetLevel))
        {
            detail = $"Invalid TechLevel '{techLevelName}'.";
            return false;
        }

        try
        {
            var wtlType = GenTypes.GetTypeInAnyAssembly("WorldTechLevel.WorldTechLevel");
            if (wtlType == null)
            {
                detail = "WorldTechLevel mod not loaded.";
                return false;
            }

            var curProp = wtlType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            curProp?.SetValue(null, targetLevel);

            var game = Current.Game;
            if (game?.components != null)
            {
                var gcType = GenTypes.GetTypeInAnyAssembly("WorldTechLevel.GameComponent_TechLevel");
                if (gcType != null)
                {
                    var gcProp = gcType.GetProperty("WorldTechLevel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    for (int i = 0; i < game.components.Count; i++)
                    {
                        var comp = game.components[i];
                        if (comp != null && gcType.IsInstanceOfType(comp))
                        {
                            gcProp?.SetValue(comp, targetLevel);
                            break;
                        }
                    }
                }
            }

            detail = ReadActiveWorldTechLevel();
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    [Tool("rimui/start_scenario_game",
        Description = "Start a fresh colony using a specific ScenarioDef (e.g. RK_Scenario or RK_Scenario_Settler for Ratkin) with optional TemperateForest biome preference and optional World Tech Level lock (e.g. Medieval).",
        ResultDescription = "{ ok, scenarioDefName, scenarioLabel, worldTechLevelRequested, availableMatches, queued }")]
    public Task<object> StartScenarioGame(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Preferred ScenarioDef defName (comma-separated fallbacks supported, e.g. 'RK_Scenario,RK_Scenario_Settler').", Required = true)] string scenarioDefName,
        [ToolParameter(Description = "Optional map size (default 250).", Required = false)] int mapSize = 250,
        [ToolParameter(Description = "Prefer a TemperateForest starting tile if available (default true).", Required = false)] bool preferTemperate = true,
        [ToolParameter(Description = "Optional World Tech Level cap when WorldTechLevel mod is loaded (e.g. 'Medieval', 'Neolithic', 'Industrial').", Required = false)] string? worldTechLevel = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var names = (scenarioDefName ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ScenarioDef? chosen = null;
            for (int i = 0; i < names.Length && chosen == null; i++)
            {
                chosen = DefDatabase<ScenarioDef>.GetNamedSilentFail(names[i]);
            }
            if (chosen == null)
            {
                // Substring fallback on defName/label (e.g. 'Ratkin')
                foreach (var n in names)
                {
                    chosen = DefDatabase<ScenarioDef>.AllDefsListForReading.FirstOrDefault(
                        s => s.defName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0 ||
                             (s.label?.IndexOf(n, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                    if (chosen != null) break;
                }
            }
            if (chosen == null)
            {
                var all = DefDatabase<ScenarioDef>.AllDefsListForReading
                    .Select(s => new { defName = s.defName, label = s.label })
                    .Take(30)
                    .ToArray();
                return new { ok = false, error = $"ScenarioDef '{scenarioDefName}' not found.", availableScenarios = all };
            }

            int clampedMapSize = Math.Clamp(mapSize, 150, 325);
            var scenarioDef = chosen;
            string? requestedTechLevel = string.IsNullOrWhiteSpace(worldTechLevel) ? null : worldTechLevel.Trim();
            LongEventHandler.QueueLongEvent(() =>
            {
                Current.ProgramState = ProgramState.Entry;
                Game.ClearCaches();
                Current.Game = new Game();
                Current.Game.InitData = new GameInitData();
                if (!string.IsNullOrWhiteSpace(requestedTechLevel))
                    TryApplyWorldTechLevel(requestedTechLevel, out _);
                Current.Game.Scenario = scenarioDef.scenario.CopyForEditing();
                Find.Scenario.PreConfigure();
                Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
                if (!string.IsNullOrWhiteSpace(requestedTechLevel))
                    TryApplyWorldTechLevel(requestedTechLevel, out _);
                Current.Game.World = WorldGenerator.GenerateWorld(
                    0.3f,
                    GenText.RandomSeedString(),
                    OverallRainfall.Normal,
                    OverallTemperature.Normal,
                    OverallPopulation.Normal,
                    LandmarkDensity.Normal);

                PlanetTile chosenTile = TileFinder.RandomStartingTile();
                if (preferTemperate && Find.WorldGrid != null && BiomeDefOf.TemperateForest != null)
                {
                    for (int attempt = 0; attempt < 45; attempt++)
                    {
                        PlanetTile cand = TileFinder.RandomStartingTile();
                        if (cand.Valid && Find.WorldGrid[cand]?.PrimaryBiome == BiomeDefOf.TemperateForest)
                        {
                            chosenTile = cand;
                            break;
                        }
                    }
                }
                Find.GameInitData.startingTile = chosenTile;
                Find.GameInitData.mapSize = clampedMapSize;
                Find.Scenario.PostIdeoChosen();
                Find.GameInitData.PrepForMapGen();
                Find.Scenario.PreMapGenerate();
                if (!string.IsNullOrWhiteSpace(requestedTechLevel))
                    TryApplyWorldTechLevel(requestedTechLevel, out _);
            }, "Play", "GeneratingMap", doAsynchronously: true, GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);

            return new
            {
                ok = true,
                queued = true,
                scenarioDefName = scenarioDef.defName,
                scenarioLabel = scenarioDef.label,
                mapSize = clampedMapSize,
                worldTechLevelRequested = requestedTechLevel ?? string.Empty,
            };
        }, cancellationToken);
}
