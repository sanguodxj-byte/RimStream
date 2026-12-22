using System.Collections;
using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using Verse;
using Verse.Sound;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    private static ThingComp? FindCompByTypeName(Pawn pawn, string shortName)
    {
        var comps = pawn?.AllComps;
        if (comps == null) return null;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && string.Equals(c.GetType().Name, shortName, StringComparison.Ordinal))
                return c;
        }
        return null;
    }

    private static Pawn? ResolvePawnByIdOrSelection(Map map, int pawnThingId)
    {
        if (pawnThingId > 0)
        {
            var pawns = map.mapPawns?.AllPawnsSpawned;
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (pawns[i].thingIDNumber == pawnThingId)
                        return pawns[i];
                }
            }
        }
        return Find.Selector?.SingleSelectedThing as Pawn;
    }

    private static int ReadIntMember(object obj, string name, int fallback = 0)
    {
        var t = obj.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var f = t.GetField(name, flags);
        if (f != null && f.GetValue(obj) is int fi) return fi;
        var p = t.GetProperty(name, flags);
        if (p != null && p.GetValue(obj) is int pi) return pi;
        return fallback;
    }

    private static object? ReadMember(object obj, string name)
    {
        var t = obj.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var f = t.GetField(name, flags);
        if (f != null) return f.GetValue(obj);
        var p = t.GetProperty(name, flags);
        if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
        return null;
    }

    [Tool("rimui/isekai_allocate_stats",
        Description = "Inspect a pawn's Isekai RPG stats/level/unspent stat points and optionally allocate real stat points via IsekaiStats.AllocatePoint (Strength, Dexterity, Vitality, Intelligence, Wisdom, Charisma).",
        ResultDescription = "{ ok, pawnId, portraitLabel, level, xp, availableStatPoints, allocated, stats }")]
    public Task<object> IsekaiAllocateStats(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target pawn thingIDNumber (-1 to use currently selected pawn).", Required = false)] int pawnThingId = -1,
        [ToolParameter(Description = "Optional stat name to allocate (Strength, Dexterity, Vitality, Intelligence, Wisdom, Charisma).", Required = false)] string? statName = null,
        [ToolParameter(Description = "Number of points to allocate (0..20, default 1 when statName is set).", Required = false)] int points = 1,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };
            var pawn = ResolvePawnByIdOrSelection(map, pawnThingId);
            if (pawn == null) return new { ok = false, error = $"Pawn not found (thingId={pawnThingId})." };

            var comp = FindCompByTypeName(pawn, "IsekaiComponent");
            if (comp == null) return new { ok = false, error = "IsekaiComponent not present on pawn." };

            var statsObj = ReadMember(comp, "stats");
            if (statsObj == null) return new { ok = false, error = "IsekaiComponent.stats is null." };

            int allocated = 0;
            string note = string.Empty;
            if (!string.IsNullOrWhiteSpace(statName) && points > 0)
            {
                var allocMethod = statsObj.GetType().GetMethod("AllocatePoint", BindingFlags.Instance | BindingFlags.Public);
                if (allocMethod == null)
                {
                    note = "AllocatePoint method not found.";
                }
                else
                {
                    var enumType = allocMethod.GetParameters()[0].ParameterType;
                    if (Enum.TryParse(enumType, statName.Trim(), ignoreCase: true, out var enumVal))
                    {
                        int count = Math.Clamp(points, 1, 20);
                        for (int i = 0; i < count; i++)
                        {
                            var okAlloc = allocMethod.Invoke(statsObj, new[] { enumVal });
                            if (okAlloc is bool b && b) allocated++;
                            else break;
                        }
                        if (allocated > 0) SoundDefOf.Click.PlayOneShotOnCamera();
                    }
                    else
                    {
                        note = $"Unknown IsekaiStatType '{statName}'.";
                    }
                }
            }

            return new
            {
                ok = true,
                pawnId = pawn.thingIDNumber,
                portraitLabel = ResolveColonistPortraitLabel(pawn),
                level = ReadIntMember(comp, "currentLevel", 1),
                xp = ReadIntMember(comp, "currentXP", 0),
                availableStatPoints = ReadIntMember(statsObj, "availableStatPoints", 0),
                allocated,
                note,
                stats = new
                {
                    strength = ReadIntMember(statsObj, "strength"),
                    dexterity = ReadIntMember(statsObj, "dexterity"),
                    vitality = ReadIntMember(statsObj, "vitality"),
                    intelligence = ReadIntMember(statsObj, "intelligence"),
                    wisdom = ReadIntMember(statsObj, "wisdom"),
                    charisma = ReadIntMember(statsObj, "charisma"),
                },
            };
        }, cancellationToken);

    [Tool("rimui/mana_tree_and_learn",
        Description = "Inspect a pawn's Mana Odyssey CompManaCore, optionally open their animated Window_MagicTree visibly on camera, and learn real spells/passives from their affinity MagicTree using real spellPoints.",
        ResultDescription = "{ ok, pawnId, portraitLabel, isMage, affinity, stage, spellPoints, treeOpened, learnedNodes, knownSpells, availableRootNodes }")]
    public Task<object> ManaTreeAndLearn(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Target pawn thingIDNumber (-1 to use currently selected pawn).", Required = false)] int pawnThingId = -1,
        [ToolParameter(Description = "Open the animated Window_MagicTree visibly on camera (default false).", Required = false)] bool openTree = false,
        [ToolParameter(Description = "Optional comma-separated MagicTree node IDs to learn (e.g. 'cloudshot,shade').", Required = false)] string? learnNodeIds = null,
        [ToolParameter(Description = "Optional affinity key override (blank uses pawn's active affinity).", Required = false)] string? affinityOverride = null,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };
            var pawn = ResolvePawnByIdOrSelection(map, pawnThingId);
            if (pawn == null) return new { ok = false, error = $"Pawn not found (thingId={pawnThingId})." };

            var core = FindCompByTypeName(pawn, "CompManaCore");
            if (core == null) return new { ok = false, error = "CompManaCore not present on pawn." };

            bool isMage = ReadMember(core, "IsMage") is bool bm ? bm : (ReadMember(core, "mage") is bool bm2 && bm2);
            string affinity = !string.IsNullOrWhiteSpace(affinityOverride)
                ? affinityOverride.Trim()
                : (ReadMember(core, "affinity")?.ToString() ?? string.Empty);

            bool treeOpened = false;
            var learned = new List<string>();
            var availNodes = new List<object>();

            var treeType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.MagicTree")
                ?? GenTypes.GetTypeInAnyAssembly("ManaOdyssey.MagicTree");
            object? tree = null;
            if (treeType != null && !string.IsNullOrWhiteSpace(affinity))
            {
                var forMethod = treeType.GetMethod("For", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(string) }, null);
                tree = forMethod?.Invoke(null, new object[] { affinity });
            }

            if (openTree && isMage && !string.IsNullOrWhiteSpace(affinity))
            {
                var winType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Hud.Window_MagicTree");
                var openMethod = winType?.GetMethod("Open", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(Pawn), typeof(string) }, null);
                if (openMethod != null)
                {
                    openMethod.Invoke(null, new object[] { pawn, affinity });
                    treeOpened = true;
                }
            }

            if (tree != null && isMage && !string.IsNullOrWhiteSpace(learnNodeIds))
            {
                var nodeById = tree.GetType().GetMethod("NodeById", BindingFlags.Instance | BindingFlags.Public);
                var learnMethod = core.GetType().GetMethod("Learn", BindingFlags.Instance | BindingFlags.Public);
                if (nodeById != null && learnMethod != null)
                {
                    var ids = learnNodeIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        var node = nodeById.Invoke(tree, new object[] { ids[i] });
                        if (node != null)
                        {
                            var res = learnMethod.Invoke(core, new[] { tree, node });
                            if (res is bool okLearn && okLearn)
                            {
                                learned.Add(ids[i]);
                                SoundDefOf.Click.PlayOneShotOnCamera();
                            }
                        }
                    }
                }
            }

            if (tree != null)
            {
                var canLearnM = tree.GetType().GetMethod("CanLearn", BindingFlags.Instance | BindingFlags.Public);
                if (ReadMember(tree, "nodes") is IEnumerable nodesEnum)
                {
                    int added = 0;
                    foreach (var n in nodesEnum)
                    {
                        if (n == null) continue;
                        bool canL = canLearnM != null && (canLearnM.Invoke(tree, new[] { core, n }) is bool b && b);
                        if (canL && added < 12)
                        {
                            var sp = ReadMember(n, "spell") as Def;
                            availNodes.Add(new
                            {
                                id = ReadMember(n, "id")?.ToString() ?? "",
                                spellDefName = sp?.defName ?? "",
                                spellLabel = sp?.label ?? "",
                            });
                            added++;
                        }
                    }
                }
            }

            var knownSpells = new List<object>();
            var knownM = core.GetType().GetMethod("KnownSpells", BindingFlags.Instance | BindingFlags.Public);
            if (knownM != null && knownM.Invoke(core, null) is IEnumerable ks)
            {
                foreach (var sp in ks)
                {
                    if (sp is Def d) knownSpells.Add(new { defName = d.defName, label = d.label });
                }
            }

            return new
            {
                ok = true,
                pawnId = pawn.thingIDNumber,
                portraitLabel = ResolveColonistPortraitLabel(pawn),
                isMage,
                affinity,
                stage = ReadIntMember(core, "Stage", ReadIntMember(core, "stageSeen", 0)),
                spellPoints = ReadIntMember(core, "spellPoints", 0),
                treeOpened,
                learnedNodes = learned,
                knownSpells,
                availableNodes = availNodes,
            };
        }, cancellationToken);

    [Tool("rimui/hotel_manage_and_inspect",
        Description = "Inspect live Hotels and Recreation (RJWHotel) status (runsHotel, guestBedCount, guests present, earned silver, open restaurants) and optionally mark built beds in a rect as Guest Beds via GuestBedUtility.SetGuestBed.",
        ResultDescription = "{ ok, runsHotel, closed, hasHotelArea, guestBedCapacity, guestsPresent, averageEnjoyment, earnedTotal, reputation, markedBedsCount, guests, builtBeds }")]
    public Task<object> HotelManageAndInspect(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "If true, mark all built Building_Bed inside the rect (or entire map if unbounded) as Guest Beds (default false).", Required = false)] bool markBedsInRect = false,
        [ToolParameter(Description = "If true, ensure hotel is open (SetClosed(false)) and refresh hotel buildings (default true).", Required = false)] bool ensureOpen = true,
        [ToolParameter(Description = "Optional rect minX (-1=unbounded).", Required = false)] int minX = -1,
        [ToolParameter(Description = "Optional rect minZ (-1=unbounded).", Required = false)] int minZ = -1,
        [ToolParameter(Description = "Optional rect maxX (-1=unbounded).", Required = false)] int maxX = -1,
        [ToolParameter(Description = "Optional rect maxZ (-1=unbounded).", Required = false)] int maxZ = -1,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            var hotelType = GenTypes.GetTypeInAnyAssembly("RJWHotel.MapComponent_Hotel");
            if (hotelType == null) return new { ok = false, error = "Hotels and Recreation mod not loaded." };

            var forM = hotelType.GetMethod("For", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(Map) }, null);
            var hotel = forM?.Invoke(null, new object[] { map });
            if (hotel == null) return new { ok = false, error = "MapComponent_Hotel not found for map." };

            var gbuType = GenTypes.GetTypeInAnyAssembly("RJWHotel.GuestBedUtility");
            var setGuestBedM = gbuType?.GetMethod("SetGuestBed", BindingFlags.Static | BindingFlags.Public);
            var isGuestBedM = gbuType?.GetMethod("IsGuestBed", BindingFlags.Static | BindingFlags.Public);
            var canBeGuestBedM = gbuType?.GetMethod("CanBeGuestBed", BindingFlags.Static | BindingFlags.Public);

            if (ensureOpen)
            {
                hotelType.GetMethod("SetClosed", BindingFlags.Instance | BindingFlags.Public)?.Invoke(hotel, new object[] { false });
            }

            bool hasBounds = minX >= 0 && minZ >= 0 && maxX >= minX && maxZ >= minZ;
            int markedBedsCount = 0;
            var builtBeds = new List<object>();
            var allBuildings = map.listerBuildings?.allBuildingsColonist;
            if (allBuildings != null)
            {
                for (int i = 0; i < allBuildings.Count; i++)
                {
                    if (allBuildings[i] is not Building_Bed bed) continue;
                    if (hasBounds && (bed.Position.x < minX || bed.Position.x > maxX || bed.Position.z < minZ || bed.Position.z > maxZ))
                        continue;

                    bool canBe = canBeGuestBedM == null || (canBeGuestBedM.Invoke(null, new object[] { bed }) is bool cb && cb);
                    bool isGuest = isGuestBedM != null && (isGuestBedM.Invoke(null, new object[] { bed }) is bool ig && ig);

                    if (markBedsInRect && canBe && !isGuest && setGuestBedM != null)
                    {
                        var ps = setGuestBedM.GetParameters();
                        if (ps.Length == 2)
                            setGuestBedM.Invoke(null, new object[] { bed, true });
                        else if (ps.Length == 3)
                            setGuestBedM.Invoke(null, new object[] { bed, true, false });
                        isGuest = isGuestBedM != null && (isGuestBedM.Invoke(null, new object[] { bed }) is bool ig2 && ig2);
                        if (isGuest) markedBedsCount++;
                    }

                    builtBeds.Add(new
                    {
                        thingId = bed.thingIDNumber,
                        defName = bed.def.defName,
                        pos = new { x = bed.Position.x, z = bed.Position.z },
                        canBeGuestBed = canBe,
                        isGuestBed = isGuest,
                    });
                }
            }

            hotelType.GetMethod("RefreshBuildings", BindingFlags.Instance | BindingFlags.Public)?.Invoke(hotel, null);

            var guType = GenTypes.GetTypeInAnyAssembly("RJWHotel.GuestUtility");
            var isGuestPawnM = guType?.GetMethod("IsHotelGuest", BindingFlags.Static | BindingFlags.Public);
            var guests = new List<object>();
            var pawns = map.mapPawns?.AllPawnsSpawned;
            if (pawns != null && isGuestPawnM != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p == null) continue;
                    if (isGuestPawnM.Invoke(null, new object[] { p }) is bool isG && isG)
                    {
                        guests.Add(new
                        {
                            thingId = p.thingIDNumber,
                            label = ResolveColonistPortraitLabel(p),
                            fullName = p.Name?.ToStringFull ?? p.LabelCap,
                            faction = p.Faction?.Name ?? "",
                            pos = new { x = p.Position.x, z = p.Position.z },
                            curJob = p.CurJobDef?.defName ?? "",
                            curJobReport = p.GetJobReport() ?? "",
                        });
                    }
                }
            }

            object? InvokeWithDefaults(string mName)
            {
                var methods = hotelType.GetMethods(BindingFlags.Instance | BindingFlags.Public);
                for (int i = 0; i < methods.Length; i++)
                {
                    var m = methods[i];
                    if (!string.Equals(m.Name, mName, StringComparison.Ordinal)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 0) return m.Invoke(hotel, null);
                    bool allOptional = true;
                    var invokeArgs = new object?[ps.Length];
                    for (int p = 0; p < ps.Length; p++)
                    {
                        if (ps[p].HasDefaultValue) invokeArgs[p] = ps[p].DefaultValue;
                        else { allOptional = false; break; }
                    }
                    if (allOptional) return m.Invoke(hotel, invokeArgs);
                }
                return null;
            }

            var builtBenches = new List<object>();
            if (allBuildings != null)
            {
                for (int i = 0; i < allBuildings.Count; i++)
                {
                    var b = allBuildings[i];
                    if (b is Building_WorkTable || b.def.defName.StartsWith("ROBTRG_", StringComparison.Ordinal) || b.def.defName.StartsWith("DankPyon_", StringComparison.Ordinal) || b.def.defName.StartsWith("RKK_", StringComparison.Ordinal) || b.def.defName == "Campfire")
                    {
                        builtBenches.Add(new { thingId = b.thingIDNumber, defName = b.def.defName, label = b.LabelShortCap, pos = new { x = b.Position.x, z = b.Position.z } });
                    }
                }
            }

            var resCounts = new Dictionary<string, int>();
            if (map.resourceCounter != null)
            {
                foreach (var rDefName in new[] { "WoodLog", "DankPyon_RawWood", "DankPyon_Timber", "Steel", "Silver", "MealSimple", "MealFine", "MealSurvivalPack", "Pemmican", "Cloth" })
                {
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(rDefName);
                    if (td != null)
                    {
                        int cnt = map.resourceCounter.GetCount(td);
                        if (cnt > 0) resCounts[rDefName] = cnt;
                    }
                }
            }

            return new
            {
                ok = true,
                runsHotel = ReadMember(hotel, "RunsHotel"),
                closed = ReadMember(hotel, "Closed"),
                hasHotelArea = ReadMember(hotel, "HasHotelArea"),
                guestBedCapacity = InvokeWithDefaults("GuestBedCapacity"),
                guestsPresent = InvokeWithDefaults("GuestsPresent"),
                averageEnjoyment = InvokeWithDefaults("AverageGuestEnjoyment"),
                earnedTotal = ReadMember(hotel, "EarnedTotal"),
                reputation = ReadMember(hotel, "Reputation"),
                anyRestaurant = InvokeWithDefaults("AnyRestaurant"),
                anyRestaurantFood = InvokeWithDefaults("AnyRestaurantFood"),
                markedBedsCount,
                guests,
                builtBeds,
                builtBenches,
                resourceCounts = resCounts,
            };
        }, cancellationToken);

    [Tool("rimui/find_hostile_or_wild_target",
        Description = "Find nearest hostile enemy, manhunter, or Isekai creature/slime target on the active map for live magic/skill combat demonstrations.",
        ResultDescription = "{ ok, count, targets }")]
    public Task<object> FindHostileOrWildTarget(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Reference center X (-1 uses camera center).", Required = false)] int nearX = -1,
        [ToolParameter(Description = "Reference center Z (-1 uses camera center).", Required = false)] int nearZ = -1,
        [ToolParameter(Description = "Optional substring filter on defName/label (e.g. 'Slime', 'Goblin').", Required = false)] string? keyword = null,
        [ToolParameter(Description = "Include only hostile pawns when true, or include wild creatures when false (default false).", Required = false)] bool hostileOnly = false,
        [ToolParameter(Description = "Max targets to return (1..20, default 8).", Required = false)] int limit = 8,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            if (nearX < 0 || nearZ < 0)
            {
                var cam = Find.CameraDriver?.MapPosition ?? new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
                nearX = cam.x;
                nearZ = cam.z;
            }

            var list = new List<(int DistSq, bool Hostile, object Row)>();
            var pawns = map.mapPawns?.AllPawnsSpawned;
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p == null || p.Dead || p.Downed || p.Faction == Faction.OfPlayer) continue;
                    bool isHostile = p.HostileTo(Faction.OfPlayer) || p.InAggroMentalState;
                    if (hostileOnly && !isHostile) continue;
                    if (!isHostile && p.Faction != null) continue; // skip neutral visitors/guests

                    string dn = p.def?.defName ?? "";
                    string lb = p.LabelShortCap ?? p.LabelCap ?? "";
                    if (!string.IsNullOrWhiteSpace(keyword) &&
                        dn.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                        lb.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    int dx = p.Position.x - nearX;
                    int dz = p.Position.z - nearZ;
                    int d2 = dx * dx + dz * dz;
                    list.Add((d2, isHostile, new
                    {
                        thingId = p.thingIDNumber,
                        defName = dn,
                        label = lb,
                        hostile = isHostile,
                        pos = new { x = p.Position.x, z = p.Position.z },
                        dist = Math.Round(Math.Sqrt(d2), 1),
                    }));
                }
            }

            list.Sort((a, b) =>
            {
                int hc = b.Hostile.CompareTo(a.Hostile);
                return hc != 0 ? hc : a.DistSq.CompareTo(b.DistSq);
            });

            int lim = Math.Clamp(limit, 1, 20);
            var outRows = list.Take(lim).Select(x => x.Row).ToArray();
            return new { ok = true, count = outRows.Length, targets = outRows };
        }, cancellationToken);

    [Tool("rimui/ep2_world_prep_and_encounter",
        Description = "Pure-ASCII helper for live Mod showcase setup: optionally complete existing blueprints in a rect, stock camp provisions, advance night to morning, or spawn a nearby hostile Isekai/Medieval creature encounter.",
        ResultDescription = "{ ok, completedCount, spawnedItems, spawnedCreatures, hourOfDay, tick }")]
    public Task<object> Ep2WorldPrepAndEncounter(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Complete existing Blueprint_Build/Frame things inside rect (default false).", Required = false)] bool finishBlueprints = false,
        [ToolParameter(Description = "Rect minX/minZ/maxX/maxZ for finishing blueprints (-1=all).", Required = false)] int minX = -1,
        [ToolParameter(Description = "Rect minZ.", Required = false)] int minZ = -1,
        [ToolParameter(Description = "Rect maxX.", Required = false)] int maxX = -1,
        [ToolParameter(Description = "Rect maxZ.", Required = false)] int maxZ = -1,
        [ToolParameter(Description = "Optional comma-separated 'DefName:Count' items to place near (stockX, stockZ).", Required = false)] string? stockItems = null,
        [ToolParameter(Description = "Stockpile drop X.", Required = false)] int stockX = 118,
        [ToolParameter(Description = "Stockpile drop Z.", Required = false)] int stockZ = 123,
        [ToolParameter(Description = "If true and currently dark (hour<7 or hour>=19), advance clock to next 08:00 morning.", Required = false)] bool advanceToMorning = false,
        [ToolParameter(Description = "Optional creature keyword to spawn as manhunter/hostile near (spawnX, spawnZ), e.g. 'Slime' or 'Goblin'.", Required = false)] string? spawnCreatureKeyword = null,
        [ToolParameter(Description = "Number of creatures to spawn (1..4, default 2).", Required = false)] int spawnCount = 2,
        [ToolParameter(Description = "Encounter spawn X.", Required = false)] int spawnX = 144,
        [ToolParameter(Description = "Encounter spawn Z.", Required = false)] int spawnZ = 118,
        [ToolParameter(Description = "Optional map uniqueID (-1 for current map).", Required = false)] int mapId = -1,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = ResolveMap(mapId);
            if (map == null) return new { ok = false, error = "No active map." };

            int completedCount = 0;
            if (finishBlueprints)
            {
                bool hasRect = minX >= 0 && minZ >= 0 && maxX >= minX && maxZ >= minZ;
                var allThings = map.listerThings?.AllThings?.ToList() ?? new List<Thing>();
                var worker = map.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
                for (int i = 0; i < allThings.Count; i++)
                {
                    var t = allThings[i];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    if (hasRect && (t.Position.x < minX || t.Position.x > maxX || t.Position.z < minZ || t.Position.z > maxZ))
                        continue;

                    if (t is Blueprint_Build bp)
                    {
                        var pos = bp.Position;
                        var rot = bp.Rotation;
                        var bDef = bp.def.entityDefToBuild as ThingDef;
                        var stuff = bp.stuffToUse;
                        if (bDef != null)
                        {
                            bp.Destroy(DestroyMode.Vanish);
                            var built = ThingMaker.MakeThing(bDef, stuff);
                            built.SetFactionDirect(Faction.OfPlayer);
                            GenSpawn.Spawn(built, pos, map, rot, WipeMode.Vanish);
                            completedCount++;
                        }
                    }
                    else if (t is Frame fr)
                    {
                        if (worker != null)
                        {
                            fr.CompleteConstruction(worker);
                            completedCount++;
                        }
                    }
                }
            }

            var spawnedItems = new List<string>();
            if (!string.IsNullOrWhiteSpace(stockItems))
            {
                var center = new IntVec3(Math.Clamp(stockX, 4, map.Size.x - 5), 0, Math.Clamp(stockZ, 4, map.Size.z - 5));
                var parts = stockItems.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var kv = parts[i].Split(':');
                    string dn = kv[0].Trim();
                    int total = kv.Length > 1 && int.TryParse(kv[1].Trim(), out var parsed) ? Math.Clamp(parsed, 1, 500) : 75;
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(dn);
                    if (td == null) continue;
                    int rem = total;
                    while (rem > 0)
                    {
                        int chunk = Math.Min(rem, Math.Max(1, td.stackLimit));
                        var item = ThingMaker.MakeThing(td);
                        item.stackCount = chunk;
                        GenPlace.TryPlaceThing(item, center, map, ThingPlaceMode.Near);
                        rem -= chunk;
                    }
                    spawnedItems.Add($"{dn}x{total}");
                }
            }

            if (advanceToMorning && Find.TickManager != null)
            {
                int hour = GenLocalDate.HourOfDay(map);
                if (hour < 7 || hour >= 19)
                {
                    int hoursToAdd = hour >= 19 ? (24 - hour + 8) : (8 - hour);
                    Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + hoursToAdd * 2500);
                }
            }

            var spawnedCreatures = new List<object>();
            if (!string.IsNullOrWhiteSpace(spawnCreatureKeyword))
            {
                string kw = spawnCreatureKeyword.Trim();
                var pk = DefDatabase<PawnKindDef>.AllDefsListForReading
                    .Where(k => k?.race != null &&
                                (k.defName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 (k.label?.IndexOf(kw, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0))
                    .OrderBy(k => k.combatPower)
                    .FirstOrDefault();

                if (pk != null)
                {
                    var origin = new IntVec3(Math.Clamp(spawnX, 6, map.Size.x - 7), 0, Math.Clamp(spawnZ, 6, map.Size.z - 7));
                    int cnt = Math.Clamp(spawnCount, 1, 4);
                    for (int i = 0; i < cnt; i++)
                    {
                        if (!CellFinder.TryFindRandomCellNear(origin, map, 6, c => c.Standable(map) && !c.Fogged(map), out var cell))
                            cell = origin;
                        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(pk, null, PawnGenerationContext.NonPlayer, map.Tile));
                        GenSpawn.Spawn(p, cell, map, WipeMode.Vanish);
                        p.mindState?.mentalStateHandler?.TryStartMentalState(MentalStateDefOf.ManhunterPermanent, forceWake: true);
                        spawnedCreatures.Add(new
                        {
                            thingId = p.thingIDNumber,
                            defName = p.def.defName,
                            kindDef = pk.defName,
                            label = p.LabelShortCap,
                            pos = new { x = p.Position.x, z = p.Position.z },
                        });
                    }
                }
            }

            return new
            {
                ok = true,
                completedCount,
                spawnedItems,
                spawnedCreatures,
                hourOfDay = GenLocalDate.HourOfDay(map),
                tick = Find.TickManager?.TicksGame ?? 0,
            };
        }, cancellationToken);
}
