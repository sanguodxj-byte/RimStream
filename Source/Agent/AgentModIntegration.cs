using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Agent;

/// <summary>
/// Zero-hard-dependency reflection bridge for major RimWorld content mods (Isekai RPG, Mana Odyssey,
/// Progression: Education, Hotels &amp; Recreation, Ratkin Alchemy) and custom mod InspectTabs/Windows.
/// Enforces 100% legitimate player-equivalent validation (zero DevMode/GodMode bypasses, strict Fog-of-War,
/// required crafting/runic buildings, and AgentPolicy guardrails) and synchronizes seamlessly across
/// Host and Mirror Clients with zero Harmony patch additions.
/// </summary>
internal static class AgentModIntegration
{
    private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string SyncEducationDefsAction = "__sync_education_defs";

    private static bool _resolved;

    // --- Isekai Leveling / Forge / Dungeons ---
    private static Type? _isekaiCompType;
    private static Type? _isekaiStatTypeEnum;
    private static Type? _passiveTreeDefType;
    private static Type? _constellationHediffType;
    private static Type? _constellationSyncType;
    private static Type? _compForgeEnhancementType;
    private static Type? _forgeUtilityType;
    private static Type? _runeDefType;
    private static Type? _isekaiTitleDefType;
    private static Type? _runicStationWinType;
    private static Type? _dungeonGateType;

    // --- Mana Odyssey ---
    private static Type? _compManaCoreType;
    private static Type? _compManaCastType;
    private static Type? _magicTreeType;
    private static Type? _affinitiesType;
    private static Type? _coreStageType;
    private static Type? _spellDefType;
    private static Type? _compGrimoireType;
    private static Type? _spellforgeStaticType;
    private static Type? _spellforgeCompType;
    private static Type? _spellRecipeType;
    private static Type? _spellLinkType;
    private static Type? _spellFormEnum;

    // --- Progression: Education ---
    private static Type? _eduManagerType;
    private static Type? _studyGroupType;
    private static Type? _skillLogicType;
    private static Type? _profLogicType;
    private static Type? _daycareLogicType;
    private static Type? _profDefType;
    private static Type? _profTierDefType;
    private static Type? _profUtilType;
    private static Type? _eduUtilType;
    private static Type? _timeAssignUtilType;

    // --- Hotels & Recreation (RJWHotel) ---
    private static Type? _hotelMapCompType;
    private static Type? _hotelStaffCompType;
    private static Type? _hotelPricingEnum;

    private static void EnsureResolved()
    {
        if (_resolved) return;
        _resolved = true;

        _isekaiCompType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.IsekaiComponent");
        _isekaiStatTypeEnum = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.IsekaiStatType");
        _passiveTreeDefType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.SkillTree.PassiveTreeDef");
        _constellationHediffType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.SkillTree.Hediff_Constellation");
        _constellationSyncType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.SkillTree.ConstellationHediffs");
        _compForgeEnhancementType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.Forge.CompForgeEnhancement");
        _forgeUtilityType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.Forge.ForgeUtility");
        _runeDefType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.Forge.RuneDef");
        _isekaiTitleDefType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.IsekaiTitleDef");
        _runicStationWinType = GenTypes.GetTypeInAnyAssembly("IsekaiLeveling.Forge.Window_RunicStation");
        _dungeonGateType = GenTypes.GetTypeInAnyAssembly("IsekaiDungeons.Building_DungeonGate");

        _compManaCoreType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.CompManaCore");
        _compManaCastType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.CompManaCast")
            ?? GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.CompManaCast");
        _magicTreeType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.MagicTree");
        _affinitiesType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.Affinities");
        _coreStageType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Core.CoreStage");
        _spellDefType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.SpellDef");
        _compGrimoireType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Grimoires.CompGrimoire");
        _spellforgeStaticType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Forge.Spellforge");
        _spellforgeCompType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Forge.GameComponent_Spellforge");
        _spellRecipeType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Forge.SpellRecipe");
        _spellLinkType = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Forge.SpellLink");
        _spellFormEnum = GenTypes.GetTypeInAnyAssembly("ManaOdyssey.Forge.Form");

        _eduManagerType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.EducationManager");
        _studyGroupType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.StudyGroup");
        _skillLogicType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.SkillClassLogic");
        _profLogicType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.ProficiencyClassLogic");
        _daycareLogicType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.DaycareClassLogic");
        _profDefType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.ProficiencyDef");
        _profTierDefType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.ProficiencyTierDef");
        _profUtilType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.ProficiencyUtility");
        _eduUtilType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.EducationUtility");
        _timeAssignUtilType = GenTypes.GetTypeInAnyAssembly("ProgressionEducation.TimeAssignmentUtility");

        _hotelMapCompType = GenTypes.GetTypeInAnyAssembly("RJWHotel.MapComponent_Hotel");
        _hotelStaffCompType = GenTypes.GetTypeInAnyAssembly("RJWHotel.GameComponent_Staff");
        _hotelPricingEnum = GenTypes.GetTypeInAnyAssembly("RJWHotel.PricingStrategy");
    }

    public static bool IsReadOnlyAction(string action) =>
        action is "overview" or "isekai_inspect" or "mana_inspect" or "education_inspect" or "hotel_inspect" or "inspect_ui";

    public static string GetPolicyCategoryForAction(string action) => action switch
    {
        "isekai_socket_rune" or "isekai_remove_rune" or "isekai_refine_item" or "isekai_repair_item" => "gizmo",
        "education_create_class" or "education_suspend_class" or "education_remove_class"
            or "hotel_assign_staff" or "hotel_unassign_staff" or "hotel_configure" => "work",
        _ => "pawn"
    };

    // ==================== Enriched Pawn & Tab Perception ====================

    public static JsonArray BuildInspectTabsSummary(Thing? thing)
    {
        var arr = new JsonArray();
        if (thing?.def?.inspectorTabsResolved == null) return arr;

        foreach (var tab in thing.def.inspectorTabsResolved)
        {
            if (tab == null) continue;
            var tType = tab.GetType();
            arr.Add(new JsonObject
            {
                ["type"] = tType.FullName ?? tType.Name,
                ["label"] = string.IsNullOrEmpty(tab.labelKey) ? tType.Name : tab.labelKey.Translate().ToString(),
                ["isModTab"] = ThingScribeSerializer.IsNonCoreModType(tType)
            });
        }
        return arr;
    }

    public static JsonObject? BuildPawnModSummary(Pawn? pawn)
    {
        if (pawn == null) return null;
        EnsureResolved();

        var root = new JsonObject();
        bool any = false;

        var isekai = FindComp(pawn, _isekaiCompType);
        if (isekai != null)
        {
            root["isekai"] = SummarizeIsekaiPawn(pawn, isekai, includeUnlockable: false);
            any = true;
        }

        var mana = FindComp(pawn, _compManaCoreType);
        if (mana != null)
        {
            bool isMage = GetPropBool(mana, "IsMage", false);
            if (isMage || GetFieldInt(mana, "spellPoints", 0) > 0)
            {
                root["manaOdyssey"] = SummarizeManaPawn(pawn, mana, includeLearnable: false);
                any = true;
            }
        }

        var profs = CollectEducationProficiencies(pawn);
        if (profs.Count > 0)
        {
            root["educationProficiencies"] = profs;
            any = true;
        }

        var hotelRoles = CollectHotelStaffRoles(pawn);
        if (hotelRoles.Count > 0)
        {
            root["hotelRoles"] = hotelRoles;
            any = true;
        }

        return any ? root : null;
    }

    // ==================== Main Tool Entrypoint ====================

    public static JsonObject HandleManageModContent(JsonObject args, AgentPolicy policy)
    {
        EnsureResolved();
        string action = AgentPerception.ReadString(args, "action", "overview").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(action))
            action = "overview";

        // Policy guardrails run even before ProgramState check so offline policy tests verify clean rejection.
        if (!IsReadOnlyAction(action))
        {
            int? scopePawnId = ResolvePolicyScopePawnId(args, action);
            string category = GetPolicyCategoryForAction(action);
            if (!policy.TryAuthorizeAction(category, scopePawnId, out string deny))
                return AgentHttpMcpServer.ErrorJson(deny);
        }

        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return AgentHttpMcpServer.ErrorJson("No active game.");

        var map = AgentPerception.ResolveMap(args);
        if (map == null)
            return AgentHttpMcpServer.ErrorJson("No active map.");

        switch (action)
        {
            case "overview":
                return BuildOverview(map);
            case "isekai_inspect":
                return BuildIsekaiInspect(map, args);
            case "mana_inspect":
                return BuildManaInspect(map, args);
            case "education_inspect":
                return BuildEducationInspect(map);
            case "hotel_inspect":
                return BuildHotelInspect(map);
            case "inspect_ui":
                return BuildGenericUiInspect(map, args);
        }

        // Write actions: validate target/fog locally; on Mirror Client relay to Host via ColonyStateActionKind.AgentModAction.
        if (RimCoopSession.IsMirrorClient)
        {
            if (!ValidateWritePreconditions(map, action, args, out int targetId, out string preErr))
                return AgentHttpMcpServer.ErrorJson(preErr);

            ColonyStateSync.SendClientStateAction(
                map.uniqueID,
                ColonyStateActionKind.AgentModAction,
                targetId,
                0,
                action,
                args.ToJsonString());

            return new JsonObject
            {
                ["ok"] = true,
                ["relayed"] = true,
                ["action"] = action,
                ["targetId"] = targetId
            };
        }

        AgentPerception.EnsureActiveCurrentMap(map);
        return ExecuteAuthoritativeModActionOnHost(map, action, args);
    }

    internal static bool TryApplyNetworkAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        if (act.Kind != ColonyStateActionKind.AgentModAction)
            return false;

        EnsureResolved();
        if (act.DefName == SyncEducationDefsAction)
        {
            if (isHost) return false;
            RefreshClientEducationDynamicDefs();
            return true;
        }

        if (!isHost)
            return false;
        if (sourcePeerId > 0 && PeerPermissionManager.Shared.IsSpectator(sourcePeerId))
            return false;
        if (string.IsNullOrWhiteSpace(act.XmlPayload))
            return false;

        JsonObject? parsed;
        try
        {
            parsed = JsonNode.Parse(act.XmlPayload) as JsonObject;
        }
        catch
        {
            return false;
        }
        if (parsed == null)
            return false;

        var map = act.MapId >= 0
            ? ColonyStateSync.FindMap(act.MapId)
            : AgentPerception.ResolveMap(parsed);
        if (map == null)
            return false;

        var res = ExecuteAuthoritativeModActionOnHost(map, act.DefName.Trim().ToLowerInvariant(), parsed);
        return res["ok"]?.GetValue<bool>() == true;
    }

    // ==================== Authoritative Host Execution + Diff Broadcast ====================

    private static void FlushGlobalBaselines(List<ExposableDiffSession.GlobalCompSnap> baselines, out bool educationChanged)
    {
        educationChanged = false;
        if (!ColonyStateSync.CanBroadcastFromHost) return;

        for (int i = 0; i < baselines.Count; i++)
        {
            var b = baselines[i];
            if (!b.TryBuildEdit(out _, out string encoded)) continue;

            ColonyStateSync.EmitStateAction(
                isClient: false,
                b.MapId,
                ColonyStateActionKind.ModGlobalComponentScribe,
                0,
                b.Scope,
                b.ShortName,
                encoded);

            if (_eduManagerType != null && _eduManagerType.IsAssignableFrom(b.Instance.GetType()))
                educationChanged = true;
        }

        if (educationChanged)
        {
            ColonyStateSync.EmitStateAction(
                isClient: false,
                -1,
                ColonyStateActionKind.AgentModAction,
                0,
                0,
                SyncEducationDefsAction,
                string.Empty);
        }
    }

    private static void RefreshClientEducationDynamicDefs()
    {
        if (_eduManagerType == null || Find.World == null) return;
        var mgr = FindWorldComp(_eduManagerType);
        if (mgr == null) return;
        try
        {
            _eduManagerType.GetMethod("FinalizeInit", AllFlags, null, new[] { typeof(bool) }, null)?.Invoke(mgr, new object[] { true });
        }
        catch { }
    }

    private static JsonObject ExecuteAuthoritativeModActionOnHost(Map map, string action, JsonObject args)
    {
        ResolveTrackedTargets(map, action, args, out Pawn? targetPawn, out ThingWithComps? targetItem);

        var globalBaselines = ExposableDiffSession.CaptureGlobalComps(map);
        var pawnComps = targetPawn != null ? ExposableDiffSession.CaptureThingComps(targetPawn, nonCoreOnly: true) : null;
        var pawnHediffs = targetPawn != null ? ExposableDiffSession.CapturePawnHediffs(targetPawn, nonCoreOnly: true) : null;
        var itemComps = (targetItem != null && targetItem != targetPawn)
            ? ExposableDiffSession.CaptureThingComps(targetItem, nonCoreOnly: false)
            : null;

        Action? deferredPostGlobalHook = null;
        JsonObject result;
        try
        {
            result = DispatchModMutation(map, action, args, ref targetPawn, ref targetItem, out deferredPostGlobalHook);
        }
        catch (TargetInvocationException tie)
        {
            return AgentHttpMcpServer.ErrorJson($"Mod action '{action}' threw: {tie.InnerException?.Message ?? tie.Message}");
        }
        catch (Exception ex)
        {
            return AgentHttpMcpServer.ErrorJson($"Mod action '{action}' failed: {ex.Message}");
        }

        if (result["ok"]?.GetValue<bool>() != true)
            return result;

        // 1. Broadcast Global/World/Map component diffs FIRST (so forged SpellDefs / StudyGroups exist on Client before Pawn comps/timetables).
        FlushGlobalBaselines(globalBaselines, out _);

        // 2. Run any hook that emits UniversalActionRelay calls depending on synced global state (e.g. Education timetable assignments).
        deferredPostGlobalHook?.Invoke();

        // 3. Broadcast Pawn / Item ThingComp & Hediff diffs + full Pawn refresh when traits/equipped gear changed.
        if (ColonyStateSync.CanBroadcastFromHost)
        {
            if (targetPawn != null && targetPawn.Spawned && targetPawn.Map != null)
            {
                int pMapId = targetPawn.Map.uniqueID;
                if (pawnComps != null)
                    ExposableDiffSession.FlushThingCompsDiff(pMapId, targetPawn, pawnComps, isClient: false, advanceBaseline: false);
                if (pawnHediffs != null)
                    ExposableDiffSession.FlushPawnHediffsDiff(pMapId, targetPawn, pawnHediffs, isClient: false, advanceBaseline: false);

                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(targetPawn, targetPawn.Map);
                HostSyncPublisher.PublishPawnCorrection(targetPawn.Map, targetPawn, onlyPeer: null);
            }

            if (targetItem != null && targetItem != targetPawn)
            {
                if (targetItem.Spawned && targetItem.Map != null)
                {
                    if (itemComps != null)
                        ExposableDiffSession.FlushThingCompsDiff(targetItem.Map.uniqueID, targetItem, itemComps, isClient: false, advanceBaseline: false, nonCoreOnlyOnPawn: false);
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(targetItem, targetItem.Map);
                }
                else if (FindOwnerColonistForGear(map, targetItem) is Pawn owner && owner.Spawned && owner.Map != null)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
                    HostSyncPublisher.PublishPawnCorrection(owner.Map, owner, onlyPeer: null);
                }
            }

            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }

        return result;
    }

    // ==================== Action Dispatch ====================

    private static JsonObject DispatchModMutation(
        Map map,
        string action,
        JsonObject args,
        ref Pawn? targetPawn,
        ref ThingWithComps? targetItem,
        out Action? deferredPostGlobalHook)
    {
        deferredPostGlobalHook = null;
        return action switch
        {
            "isekai_allocate_stat" => DoIsekaiAllocateStat(map, args, out targetPawn),
            "isekai_auto_distribute" => DoIsekaiAutoDistribute(map, args, out targetPawn),
            "isekai_unlock_passive" => DoIsekaiUnlockPassive(map, args, out targetPawn),
            "isekai_set_title" => DoIsekaiSetTitle(map, args, out targetPawn),
            "isekai_socket_rune" => DoIsekaiSocketRune(map, args, out targetPawn, out targetItem),
            "isekai_remove_rune" => DoIsekaiRemoveRune(map, args, out targetPawn, out targetItem),
            "isekai_refine_item" => DoIsekaiRefineItem(map, args, out targetPawn, out targetItem),
            "isekai_repair_item" => DoIsekaiRepairItem(map, args, out targetPawn, out targetItem),
            "mana_attune" => DoManaAttune(map, args, out targetPawn),
            "mana_learn_node" => DoManaLearnNode(map, args, out targetPawn),
            "mana_inscribe_spellforge" => DoManaInscribeSpellforge(map, args, out targetPawn),
            "mana_delete_spellforge" => DoManaDeleteSpellforge(map, args, out targetPawn),
            "education_create_class" => DoEducationCreateClass(map, args, out deferredPostGlobalHook),
            "education_suspend_class" => DoEducationSuspendClass(args, out deferredPostGlobalHook),
            "education_remove_class" => DoEducationRemoveClass(args),
            "hotel_assign_staff" => DoHotelAssignStaff(map, args, assign: true, out targetPawn),
            "hotel_unassign_staff" => DoHotelAssignStaff(map, args, assign: false, out targetPawn),
            "hotel_configure" => DoHotelConfigure(map, args),
            _ => AgentHttpMcpServer.ErrorJson($"Unknown manage_mod_content action '{action}'.")
        };
    }

    // ==================== 1. Isekai RPG Inspection & Actions ====================

    private static JsonObject BuildIsekaiInspect(Map map, JsonObject args)
    {
        if (_isekaiCompType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Leveling mod is not loaded.");

        if (!TryResolvePlayerColonist(map, args, out var pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var comp = FindComp(pawn!, _isekaiCompType);
        if (comp == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no IsekaiComponent.");

        var data = SummarizeIsekaiPawn(pawn!, comp, includeUnlockable: true);
        data["ok"] = true;
        data["pawnId"] = pawn!.thingIDNumber;
        data["name"] = pawn.LabelShortCap.ToString();
        data["hasForgeOnMap"] = HasBuildingOnMap(map, "Isekai_Forge");
        data["hasRunicStationOnMap"] = HasBuildingOnMap(map, "Isekai_RunicStation");
        data["equippedEnhancements"] = SummarizePawnForgeGear(map, pawn);
        data["forgeMaterialsOnMap"] = SummarizeForgeMaterialsOnMap(map);
        return data;
    }

    private static JsonObject SummarizeIsekaiPawn(Pawn pawn, ThingComp comp, bool includeUnlockable)
    {
        int level = GetFieldInt(comp, "currentLevel", 1);
        int xp = GetFieldInt(comp, "currentXP", 0);
        int xpNext = GetPropInt(comp, "XPToNextLevel", 100);
        var statsObj = GetFieldObj(comp, "stats");
        var treeObj = GetFieldObj(comp, "passiveTree");
        var titlesObj = GetFieldObj(comp, "titles");

        int availStatPts = statsObj != null ? GetFieldInt(statsObj, "availableStatPoints", 0) : 0;
        var statValues = new JsonObject();
        if (statsObj != null)
        {
            statValues["Strength"] = GetFieldInt(statsObj, "strength", 5);
            statValues["Dexterity"] = GetFieldInt(statsObj, "dexterity", 5);
            statValues["Vitality"] = GetFieldInt(statsObj, "vitality", 5);
            statValues["Intelligence"] = GetFieldInt(statsObj, "intelligence", 5);
            statValues["Wisdom"] = GetFieldInt(statsObj, "wisdom", 5);
            statValues["Charisma"] = GetFieldInt(statsObj, "charisma", 5);
        }

        string assignedTree = treeObj != null ? (GetFieldString(treeObj, "assignedTree") ?? string.Empty) : string.Empty;
        int availPassivePts = treeObj != null ? GetFieldInt(treeObj, "availablePoints", 0) : 0;
        int starFrags = treeObj != null ? GetFieldInt(treeObj, "starFragmentsAbsorbed", 0) : 0;

        var unlockedArr = new JsonArray();
        if (treeObj != null && GetFieldObj(treeObj, "unlockedNodeIds") is IEnumerable unlockedList)
        {
            foreach (var id in unlockedList)
                if (id is string s && !string.IsNullOrEmpty(s)) unlockedArr.Add(s);
        }

        var constArr = new JsonArray();
        if (_constellationHediffType != null && pawn.health?.hediffSet?.hediffs != null)
        {
            foreach (var h in pawn.health.hediffSet.hediffs)
            {
                if (h != null && _constellationHediffType.IsAssignableFrom(h.GetType()))
                {
                    constArr.Add(new JsonObject
                    {
                        ["treeClass"] = GetFieldString(h, "treeClass") ?? string.Empty,
                        ["label"] = h.LabelCap,
                        ["severity"] = Math.Round(h.Severity, 2)
                    });
                }
            }
        }

        string activeTitle = string.Empty;
        var earnedTitles = new JsonArray();
        if (titlesObj != null)
        {
            if (GetFieldObj(titlesObj, "activeTitle") is Def activeDef)
                activeTitle = activeDef.defName;
            if (GetFieldObj(titlesObj, "earnedTitles") is IEnumerable earnedList)
            {
                foreach (var t in earnedList)
                    if (t is Def td) earnedTitles.Add(td.defName);
            }
        }

        var res = new JsonObject
        {
            ["level"] = level,
            ["xp"] = xp,
            ["xpToNextLevel"] = xpNext,
            ["availableStatPoints"] = availStatPts,
            ["stats"] = statValues,
            ["assignedTree"] = assignedTree,
            ["availablePassivePoints"] = availPassivePts,
            ["starFragmentsAbsorbed"] = starFrags,
            ["unlockedNodes"] = unlockedArr,
            ["constellations"] = constArr,
            ["activeTitle"] = activeTitle,
            ["earnedTitles"] = earnedTitles
        };

        if (includeUnlockable && treeObj != null && _passiveTreeDefType != null)
        {
            var unlockableArr = new JsonArray();
            var canUnlockMethod = treeObj.GetType().GetMethod("CanUnlock", AllFlags);
            foreach (var def in AllDefsOfType(_passiveTreeDefType))
            {
                string treeClass = GetFieldString(def, "treeClass") ?? def.defName;
                if (GetFieldObj(def, "nodes") is not IEnumerable nodes) continue;
                foreach (var n in nodes)
                {
                    if (n == null) continue;
                    string nodeId = GetFieldString(n, "nodeId") ?? string.Empty;
                    if (string.IsNullOrEmpty(nodeId)) continue;
                    bool ok = canUnlockMethod != null && (canUnlockMethod.Invoke(treeObj, new object?[] { nodeId, pawn }) as bool? == true);
                    if (!ok) continue;

                    unlockableArr.Add(new JsonObject
                    {
                        ["nodeId"] = nodeId,
                        ["treeClass"] = treeClass,
                        ["label"] = GetFieldString(n, "label") ?? nodeId,
                        ["nodeType"] = GetFieldObj(n, "nodeType")?.ToString() ?? string.Empty,
                        ["cost"] = GetFieldInt(n, "cost", 1),
                        ["description"] = GetFieldString(n, "description") ?? string.Empty
                    });
                }
            }
            res["unlockableNodes"] = unlockableArr;
        }

        return res;
    }

    private static JsonObject DoIsekaiAllocateStat(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_isekaiCompType == null || _isekaiStatTypeEnum == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Leveling mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var comp = FindComp(pawn!, _isekaiCompType);
        var statsObj = comp != null ? GetFieldObj(comp, "stats") : null;
        if (comp == null || statsObj == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no Isekai stats component.");

        var allocMethod = statsObj.GetType().GetMethod("AllocatePoints", AllFlags);
        if (allocMethod == null)
            return AgentHttpMcpServer.ErrorJson("IsekaiStatAllocation.AllocatePoints method not found.");

        var applied = new JsonObject();
        int totalSpent = 0;

        if (args.TryGetPropertyValue("allocations", out var batchNode) && batchNode is JsonObject batchObj)
        {
            foreach (var kv in batchObj)
            {
                if (kv.Value == null) continue;
                int amt = kv.Value.AsValue().TryGetValue<int>(out int iv) ? iv : 0;
                if (amt <= 0) continue;
                if (!Enum.TryParse(_isekaiStatTypeEnum, kv.Key, ignoreCase: true, out object? statEnum) || statEnum == null)
                    return AgentHttpMcpServer.ErrorJson($"Unknown Isekai stat '{kv.Key}'. Use Strength, Dexterity, Vitality, Intelligence, Wisdom, or Charisma.");
                int spent = (allocMethod.Invoke(statsObj, new object[] { statEnum, amt }) as int?) ?? 0;
                if (spent > 0)
                {
                    applied[statEnum.ToString()!] = spent;
                    totalSpent += spent;
                }
            }
        }
        else
        {
            string statName = AgentPerception.ReadString(args, "stat").Trim();
            int amount = Math.Max(1, AgentPerception.ReadInt(args, "amount", 1));
            if (!Enum.TryParse(_isekaiStatTypeEnum, statName, ignoreCase: true, out object? statEnum) || statEnum == null)
                return AgentHttpMcpServer.ErrorJson($"Unknown Isekai stat '{statName}'. Use Strength, Dexterity, Vitality, Intelligence, Wisdom, or Charisma.");
            int spent = (allocMethod.Invoke(statsObj, new object[] { statEnum, amount }) as int?) ?? 0;
            if (spent <= 0)
                return AgentHttpMcpServer.ErrorJson($"Could not allocate points to {statEnum} (availableStatPoints={GetFieldInt(statsObj, "availableStatPoints", 0)}).");
            applied[statEnum.ToString()!] = spent;
            totalSpent += spent;
        }

        if (totalSpent <= 0)
            return AgentHttpMcpServer.ErrorJson($"No stat points allocated (availableStatPoints={GetFieldInt(statsObj, "availableStatPoints", 0)}).");

        comp.GetType().GetMethod("InvalidateStatCache", AllFlags)?.Invoke(comp, null);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_allocate_stat",
            ["pawnId"] = pawn!.thingIDNumber,
            ["spent"] = totalSpent,
            ["allocated"] = applied,
            ["remainingStatPoints"] = GetFieldInt(statsObj, "availableStatPoints", 0)
        };
    }

    private static JsonObject DoIsekaiAutoDistribute(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_isekaiCompType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Leveling mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var comp = FindComp(pawn!, _isekaiCompType);
        var statsObj = comp != null ? GetFieldObj(comp, "stats") : null;
        if (comp == null || statsObj == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no Isekai stats component.");

        int before = GetFieldInt(statsObj, "availableStatPoints", 0);
        if (before <= 0)
            return AgentHttpMcpServer.ErrorJson("No availableStatPoints to distribute.");

        comp.GetType().GetMethod("AutoDistributeByClass", AllFlags)?.Invoke(comp, null);
        comp.GetType().GetMethod("InvalidateStatCache", AllFlags)?.Invoke(comp, null);
        int after = GetFieldInt(statsObj, "availableStatPoints", 0);
        return new JsonObject
        {
            ["ok"] = before > after,
            ["action"] = "isekai_auto_distribute",
            ["pawnId"] = pawn!.thingIDNumber,
            ["spent"] = before - after,
            ["remainingStatPoints"] = after
        };
    }

    private static JsonObject DoIsekaiUnlockPassive(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_isekaiCompType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Leveling mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var comp = FindComp(pawn!, _isekaiCompType);
        var treeObj = comp != null ? GetFieldObj(comp, "passiveTree") : null;
        if (comp == null || treeObj == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no Isekai passiveTree.");

        var nodesToUnlock = new List<string>();
        string chainTarget = AgentPerception.ReadString(args, "unlockChainTo").Trim();
        if (!string.IsNullOrEmpty(chainTarget))
        {
            var findChain = treeObj.GetType().GetMethod("FindUnlockChain", AllFlags);
            if (findChain?.Invoke(treeObj, new object[] { chainTarget }) is IEnumerable chain)
            {
                foreach (var item in chain)
                    if (item is string s && !string.IsNullOrEmpty(s)) nodesToUnlock.Add(s);
            }
            if (nodesToUnlock.Count == 0)
                return AgentHttpMcpServer.ErrorJson($"No valid unlock path found to node '{chainTarget}'.");
        }
        else
        {
            if (args.TryGetPropertyValue("nodeIds", out var arrNode) && arrNode is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item != null && item.AsValue().TryGetValue<string>(out string? s) && !string.IsNullOrWhiteSpace(s))
                        nodesToUnlock.Add(s.Trim());
            }
            string single = AgentPerception.ReadString(args, "nodeId").Trim();
            if (!string.IsNullOrEmpty(single) && !nodesToUnlock.Contains(single))
                nodesToUnlock.Add(single);
        }

        if (nodesToUnlock.Count == 0)
            return AgentHttpMcpServer.ErrorJson("Specify nodeId, nodeIds, or unlockChainTo.");

        var unlockMethod = treeObj.GetType().GetMethod("Unlock", AllFlags);
        if (unlockMethod == null)
            return AgentHttpMcpServer.ErrorJson("PassiveTreeTracker.Unlock method not found.");

        var unlockedNow = new JsonArray();
        foreach (string nid in nodesToUnlock)
        {
            bool ok = (unlockMethod.Invoke(treeObj, new object?[] { nid, pawn, false }) as bool?) == true;
            if (!ok)
            {
                if (unlockedNow.Count == 0)
                    return AgentHttpMcpServer.ErrorJson($"Cannot unlock passive node '{nid}' (check level>=11 for class start, adjacency, and availablePassivePoints={GetFieldInt(treeObj, "availablePoints", 0)}).");
                break;
            }
            unlockedNow.Add(nid);
        }

        comp.GetType().GetMethod("InvalidateStatCache", AllFlags)?.Invoke(comp, null);
        _constellationSyncType?.GetMethod("Sync", AllFlags)?.Invoke(null, new object?[] { pawn, comp });

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_unlock_passive",
            ["pawnId"] = pawn!.thingIDNumber,
            ["assignedTree"] = GetFieldString(treeObj, "assignedTree") ?? string.Empty,
            ["unlocked"] = unlockedNow,
            ["remainingPassivePoints"] = GetFieldInt(treeObj, "availablePoints", 0)
        };
    }

    private static JsonObject DoIsekaiSetTitle(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_isekaiCompType == null || _isekaiTitleDefType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Leveling mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var comp = FindComp(pawn!, _isekaiCompType);
        var titlesObj = comp != null ? GetFieldObj(comp, "titles") : null;
        if (comp == null || titlesObj == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no IsekaiTitleTracker.");

        string titleName = AgentPerception.ReadString(args, "titleDefName").Trim();
        Def? titleDef = null;
        if (!string.IsNullOrEmpty(titleName))
        {
            titleDef = GetDefSilent(_isekaiTitleDefType, titleName);
            if (titleDef == null)
                return AgentHttpMcpServer.ErrorJson($"IsekaiTitleDef '{titleName}' not found.");
            bool has = (titlesObj.GetType().GetMethod("HasTitle", AllFlags)?.Invoke(titlesObj, new object[] { titleDef }) as bool?) == true;
            if (!has)
                return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has not earned title '{titleName}'.");
        }

        titlesObj.GetType().GetMethod("SetActiveTitle", AllFlags)?.Invoke(titlesObj, new object?[] { titleDef });
        comp.GetType().GetMethod("InvalidateStatCache", AllFlags)?.Invoke(comp, null);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_set_title",
            ["pawnId"] = pawn!.thingIDNumber,
            ["activeTitle"] = titleDef?.defName ?? string.Empty
        };
    }

    private static JsonObject DoIsekaiSocketRune(Map map, JsonObject args, out Pawn? ownerPawn, out ThingWithComps? equipItem)
    {
        ownerPawn = null;
        equipItem = null;
        if (_compForgeEnhancementType == null || _runicStationWinType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Forge/Rune system is not loaded.");
        if (!HasBuildingOnMap(map, "Isekai_RunicStation"))
            return AgentHttpMcpServer.ErrorJson("Requires a built Isekai_RunicStation on the colony map.");

        if (!TryResolveForgeTargetItem(map, args, out ownerPawn, out equipItem, out var forgeComp, out string itemErr))
            return AgentHttpMcpServer.ErrorJson(itemErr);

        bool canAdd = (forgeComp!.GetType().GetMethod("CanAddRune", AllFlags)?.Invoke(forgeComp, null) as bool?) == true;
        if (!canAdd)
            return AgentHttpMcpServer.ErrorJson($"Item '{equipItem!.LabelCap}' has no free rune slots.");

        int runeItemId = AgentPerception.ReadInt(args, "runeItemId", -1);
        string runeDefQuery = AgentPerception.ReadString(args, "runeDefName").Trim();
        Thing? runeThing = null;

        if (runeItemId > 0)
        {
            var cand = EntityLookup.FindThingOnMap(map, runeItemId);
            if (cand != null && cand.Spawned && !AgentPerception.IsThingFogged(map, cand) && !cand.IsForbidden(Faction.OfPlayer))
                runeThing = cand;
        }
        else if (!string.IsNullOrEmpty(runeDefQuery))
        {
            foreach (var t in map.listerThings.AllThings)
            {
                if (t == null || !t.Spawned || t.def.category != ThingCategory.Item || t.IsForbidden(Faction.OfPlayer) || AgentPerception.IsThingFogged(map, t))
                    continue;
                if (string.Equals(t.def.defName, runeDefQuery, StringComparison.OrdinalIgnoreCase) ||
                    (t.def.defName.StartsWith("Isekai_Rune_", StringComparison.Ordinal) && t.def.defName.Contains(runeDefQuery, StringComparison.OrdinalIgnoreCase)))
                {
                    runeThing = t;
                    break;
                }
            }
        }

        if (runeThing == null || runeThing.stackCount < 1 || !runeThing.def.defName.StartsWith("Isekai_Rune_", StringComparison.Ordinal))
            return AgentHttpMcpServer.ErrorJson("No matching unforbid Isekai_Rune_* item found on the colony map.");

        var findMethod = _runicStationWinType.GetMethod("FindRuneDefAndRankForItem", AllFlags);
        if (findMethod == null)
            return AgentHttpMcpServer.ErrorJson("Window_RunicStation.FindRuneDefAndRankForItem not found.");

        object? tupleBox = findMethod.Invoke(null, new object[] { runeThing.def.defName });
        var runeDef = tupleBox?.GetType().GetField("Item1")?.GetValue(tupleBox) as Def;
        int rank = (tupleBox?.GetType().GetField("Item2")?.GetValue(tupleBox) as int?) ?? 1;
        if (runeDef == null)
            return AgentHttpMcpServer.ErrorJson($"Could not resolve RuneDef for item '{runeThing.def.defName}'.");

        bool added = (forgeComp.GetType().GetMethod("TryAddRune", AllFlags)?.Invoke(forgeComp, new object[] { runeDef, rank }) as bool?) == true;
        if (!added)
            return AgentHttpMcpServer.ErrorJson($"Rune '{runeDef.defName}' cannot be socketed into '{equipItem!.LabelCap}' (check weapon vs armor category).");

        if (runeThing.stackCount > 1)
            runeThing.stackCount--;
        else
            runeThing.Destroy();

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_socket_rune",
            ["itemId"] = equipItem!.thingIDNumber,
            ["item"] = equipItem.LabelCap.ToString(),
            ["runeDef"] = runeDef.defName,
            ["rank"] = rank,
            ["freeRuneSlots"] = GetPropInt(forgeComp, "FreeRuneSlots", 0)
        };
    }

    private static JsonObject DoIsekaiRemoveRune(Map map, JsonObject args, out Pawn? ownerPawn, out ThingWithComps? equipItem)
    {
        ownerPawn = null;
        equipItem = null;
        if (_compForgeEnhancementType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Forge/Rune system is not loaded.");
        if (!HasBuildingOnMap(map, "Isekai_RunicStation"))
            return AgentHttpMcpServer.ErrorJson("Requires a built Isekai_RunicStation on the colony map.");

        if (!TryResolveForgeTargetItem(map, args, out ownerPawn, out equipItem, out var forgeComp, out string itemErr))
            return AgentHttpMcpServer.ErrorJson(itemErr);

        int slotIndex = AgentPerception.ReadInt(args, "slotIndex", 0);
        bool removed = (forgeComp!.GetType().GetMethod("RemoveRuneAt", AllFlags)?.Invoke(forgeComp, new object[] { slotIndex }) as bool?) == true;
        if (!removed)
            return AgentHttpMcpServer.ErrorJson($"Invalid rune slotIndex {slotIndex}.");

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_remove_rune",
            ["itemId"] = equipItem!.thingIDNumber,
            ["slotIndex"] = slotIndex,
            ["freeRuneSlots"] = GetPropInt(forgeComp, "FreeRuneSlots", 0)
        };
    }

    private static JsonObject DoIsekaiRefineItem(Map map, JsonObject args, out Pawn? ownerPawn, out ThingWithComps? equipItem)
    {
        ownerPawn = null;
        equipItem = null;
        if (_compForgeEnhancementType == null || _forgeUtilityType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Forge system is not loaded.");
        if (!HasBuildingOnMap(map, "Isekai_Forge"))
            return AgentHttpMcpServer.ErrorJson("Requires a built Isekai_Forge on the colony map.");

        if (!TryResolveForgeTargetItem(map, args, out ownerPawn, out equipItem, out var forgeComp, out string itemErr))
            return AgentHttpMcpServer.ErrorJson(itemErr);

        int beforeLevel = GetFieldInt(forgeComp!, "refinementLevel", 0);
        if (beforeLevel >= 10)
            return AgentHttpMcpServer.ErrorJson($"Item '{equipItem!.LabelCap}' is already at maximum refinement +10.");

        int crafterId = AgentPerception.ReadInt(args, "crafterPawnId", -1);
        Pawn? crafter = crafterId > 0 ? AgentPerception.FindPawn(map, crafterId) : ownerPawn;
        if (crafter != null && (!crafter.IsColonist || crafter.Faction != Faction.OfPlayer))
            crafter = null;

        var getCost = _forgeUtilityType.GetMethod("GetRefineCost", AllFlags);
        var hasMats = _forgeUtilityType.GetMethod("HasMaterials", AllFlags);
        var attempt = _forgeUtilityType.GetMethod("AttemptRefinement", AllFlags);
        if (getCost == null || hasMats == null || attempt == null)
            return AgentHttpMcpServer.ErrorJson("ForgeUtility refinement methods not found.");

        object? costObj = getCost.Invoke(null, new object[] { beforeLevel + 1 });
        bool enough = costObj != null && ((hasMats.Invoke(null, new object[] { map, costObj }) as bool?) == true);
        if (!enough)
            return AgentHttpMcpServer.ErrorJson($"Insufficient refinement materials in colony storage for +{beforeLevel + 1}.");

        // Ensure legitimate material consumption even if local Prefs.DevMode happens to be enabled.
        bool prevGod = DebugSettings.godMode;
        object? resVal;
        try
        {
            DebugSettings.godMode = false;
            resVal = attempt.Invoke(null, new object?[] { equipItem, map, crafter });
        }
        finally
        {
            DebugSettings.godMode = prevGod;
        }

        int afterLevel = GetFieldInt(forgeComp!, "refinementLevel", 0);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_refine_item",
            ["itemId"] = equipItem!.thingIDNumber,
            ["outcome"] = resVal?.ToString() ?? "Unknown",
            ["previousLevel"] = beforeLevel,
            ["refinementLevel"] = afterLevel
        };
    }

    private static JsonObject DoIsekaiRepairItem(Map map, JsonObject args, out Pawn? ownerPawn, out ThingWithComps? equipItem)
    {
        ownerPawn = null;
        equipItem = null;
        if (_forgeUtilityType == null)
            return AgentHttpMcpServer.ErrorJson("Isekai Forge system is not loaded.");
        if (!HasBuildingOnMap(map, "Isekai_Forge"))
            return AgentHttpMcpServer.ErrorJson("Requires a built Isekai_Forge on the colony map.");

        if (!TryResolveForgeTargetItem(map, args, out ownerPawn, out equipItem, out _, out string itemErr))
            return AgentHttpMcpServer.ErrorJson(itemErr);

        var repair = _forgeUtilityType.GetMethod("RepairItem", AllFlags);
        if (repair == null)
            return AgentHttpMcpServer.ErrorJson("ForgeUtility.RepairItem not found.");

        bool prevGod = DebugSettings.godMode;
        bool ok;
        try
        {
            DebugSettings.godMode = false;
            ok = (repair.Invoke(null, new object[] { equipItem!, map }) as bool?) == true;
        }
        finally
        {
            DebugSettings.godMode = prevGod;
        }

        if (!ok)
            return AgentHttpMcpServer.ErrorJson($"Cannot repair '{equipItem!.LabelCap}' (either already at max HP or insufficient Isekai_ManaEssence in storage).");

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "isekai_repair_item",
            ["itemId"] = equipItem!.thingIDNumber,
            ["hp"] = equipItem.HitPoints,
            ["maxHp"] = equipItem.MaxHitPoints
        };
    }

    // ==================== 2. Mana Odyssey Inspection & Actions ====================

    private static JsonObject BuildManaInspect(Map map, JsonObject args)
    {
        if (_compManaCoreType == null)
            return AgentHttpMcpServer.ErrorJson("Mana Odyssey mod is not loaded.");

        if (!TryResolvePlayerColonist(map, args, out var pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var core = FindComp(pawn!, _compManaCoreType);
        if (core == null)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no CompManaCore.");

        var data = SummarizeManaPawn(pawn!, core, includeLearnable: true);
        data["ok"] = true;
        data["pawnId"] = pawn!.thingIDNumber;
        data["name"] = pawn.LabelShortCap.ToString();

        // List visible unforbid Grimoires on map so agents can order pawns to read them via pawn_action interact.
        var grimoiresArr = new JsonArray();
        if (_compGrimoireType != null)
        {
            var canReadMethod = core.GetType().GetMethod("CanRead", AllFlags);
            foreach (var t in map.listerThings.AllThings)
            {
                if (t == null || !t.Spawned || t.def.category != ThingCategory.Item || AgentPerception.IsThingFogged(map, t))
                    continue;
                var gComp = FindComp(t, _compGrimoireType);
                if (gComp == null) continue;
                var spell = GetFieldObj(gComp, "spell") as Def;
                if (spell == null) continue;

                bool accepted = false;
                string reason = string.Empty;
                if (canReadMethod != null && canReadMethod.Invoke(core, new object[] { spell }) is AcceptanceReport rep)
                {
                    accepted = rep.Accepted;
                    reason = rep.Reason ?? string.Empty;
                }
                grimoiresArr.Add(new JsonObject
                {
                    ["thingId"] = t.thingIDNumber,
                    ["pos"] = new JsonArray(t.Position.x, t.Position.z),
                    ["spellDefName"] = spell.defName,
                    ["spellLabel"] = spell.LabelCap.ToString(),
                    ["canRead"] = accepted,
                    ["reason"] = reason
                });
            }
        }
        data["grimoiresOnMap"] = grimoiresArr;
        return data;
    }

    private static JsonObject SummarizeManaPawn(Pawn pawn, ThingComp core, bool includeLearnable)
    {
        bool isMage = GetPropBool(core, "IsMage", false);
        int stage = GetPropInt(core, "Stage", 0);
        string stageLabel = (_coreStageType?.GetMethod("Label", AllFlags)?.Invoke(null, new object[] { stage }) as string) ?? $"Stage {stage}";
        float refined = GetPropFloat(core, "Refined", 0f);
        float sensitivity = GetPropFloat(core, "Sensitivity", 1f);
        int spellPoints = GetPropInt(core, "SpellPoints", 0);
        int spellsCast = GetPropInt(core, "SpellsCast", 0);
        int affinitySlots = GetPropInt(core, "AffinitySlots", 0);
        int attunedCount = GetPropInt(core, "AttunedCount", 0);

        float curMana = 0f, maxMana = GetPropFloat(core, "MaxMana", 0f);
        var castComp = FindComp(pawn, _compManaCastType);
        if (castComp != null)
        {
            curMana = GetPropFloat(castComp, "Mana", 0f);
            maxMana = GetPropFloat(castComp, "MaxMana", maxMana);
        }

        var attunedList = new List<string>();
        var attunedArr = new JsonArray();
        if (GetPropObj(core, "AttunedAffinities") is IEnumerable affEnum)
        {
            foreach (var a in affEnum)
            {
                if (a is string s && !string.IsNullOrEmpty(s))
                {
                    attunedList.Add(s);
                    attunedArr.Add(s);
                }
            }
        }

        var knownSpellsArr = new JsonArray();
        var levelOfSpellMethod = core.GetType().GetMethod("LevelOf", AllFlags, null, _spellDefType != null ? new[] { _spellDefType } : Type.EmptyTypes, null);
        if (core.GetType().GetMethod("KnownSpells", AllFlags)?.Invoke(core, null) is IEnumerable knownEnum)
        {
            foreach (var sp in knownEnum)
            {
                if (sp is not Def spDef) continue;
                int lv = (levelOfSpellMethod?.Invoke(core, new object[] { spDef }) as int?) ?? 1;
                knownSpellsArr.Add(new JsonObject
                {
                    ["defName"] = spDef.defName,
                    ["label"] = spDef.LabelCap.ToString(),
                    ["affinity"] = GetFieldString(spDef, "affinity") ?? string.Empty,
                    ["tier"] = GetFieldObj(spDef, "tier")?.ToString() ?? string.Empty,
                    ["level"] = lv
                });
            }
        }

        var passivesArr = new JsonArray();
        if (GetFieldObj(core, "passives") is IEnumerable pEnum)
        {
            foreach (var p in pEnum)
                if (p is string ps) passivesArr.Add(ps);
        }

        var res = new JsonObject
        {
            ["isMage"] = isMage,
            ["stage"] = stage,
            ["stageLabel"] = stageLabel,
            ["refinedHours"] = Math.Round(refined, 2),
            ["sensitivity"] = Math.Round(sensitivity, 2),
            ["mana"] = Math.Round(curMana, 1),
            ["maxMana"] = Math.Round(maxMana, 1),
            ["affinity"] = GetPropString(core, "Affinity") ?? string.Empty,
            ["attunedAffinities"] = attunedArr,
            ["affinitySlots"] = affinitySlots,
            ["attunedCount"] = attunedCount,
            ["freeAffinitySlots"] = Math.Max(0, affinitySlots - attunedCount),
            ["spellPoints"] = spellPoints,
            ["spellsCast"] = spellsCast,
            ["knownSpells"] = knownSpellsArr,
            ["knownPassives"] = passivesArr
        };

        if (includeLearnable && isMage)
        {
            var slotOfferArr = new JsonArray();
            if (core.GetType().GetMethod("SlotOffer", AllFlags)?.Invoke(core, null) is IEnumerable offerEnum)
            {
                foreach (var o in offerEnum)
                    if (o is string os) slotOfferArr.Add(os);
            }
            res["slotOffer"] = slotOfferArr;

            var attunableArr = new JsonArray();
            if (attunedCount < affinitySlots && _affinitiesType != null && GetPropObj(null, _affinitiesType, "All") is Array allAffs)
            {
                var isAttunedMethod = core.GetType().GetMethod("IsAttuned", AllFlags);
                foreach (var info in allAffs)
                {
                    if (info == null) continue;
                    string? key = info.GetType().GetField("key", AllFlags)?.GetValue(info) as string;
                    if (string.IsNullOrEmpty(key)) continue;
                    bool already = (isAttunedMethod?.Invoke(core, new object[] { key }) as bool?) == true;
                    if (!already) attunableArr.Add(key);
                }
            }
            res["attunableAffinities"] = attunableArr;

            // Enumerate learnable nodes across all attuned trees + universal "Mana" tree.
            var learnableArr = new JsonArray();
            if (_magicTreeType != null)
            {
                var treesToScan = new List<string>(attunedList);
                if (!treesToScan.Contains("Mana")) treesToScan.Add("Mana");

                var forMethod = _magicTreeType.GetMethod("For", AllFlags);
                var costOfMethod = _magicTreeType.GetMethod("CostOf", AllFlags);
                var maxLvMethod = _magicTreeType.GetMethod("MaxLevelOf", AllFlags);
                var stageForMethod = _magicTreeType.GetMethod("StageFor", AllFlags);

                foreach (string tKey in treesToScan)
                {
                    var tree = forMethod?.Invoke(null, new object[] { tKey });
                    if (tree == null) continue;
                    var canLearnMethod = tree.GetType().GetMethod("CanLearn", AllFlags);
                    var levelOfNodeMethod = core.GetType().GetMethod("LevelOf", AllFlags, null, new[] { _magicTreeType, tree.GetType().GetNestedType("Node", AllFlags)! }, null);
                    if (GetFieldObj(tree, "nodes") is not IEnumerable nodes) continue;

                    foreach (var node in nodes)
                    {
                        if (node == null) continue;
                        bool can = (canLearnMethod?.Invoke(tree, new object[] { core, node }) as bool?) == true;
                        if (!can) continue;

                        var spDef = GetFieldObj(node, "spell") as Def;
                        int curLv = (levelOfNodeMethod?.Invoke(core, new object[] { tree, node }) as int?) ?? 0;
                        int maxLv = (maxLvMethod?.Invoke(null, new object[] { node }) as int?) ?? 1;
                        int cost = (costOfMethod?.Invoke(null, new object[] { node }) as int?) ?? 1;
                        int reqStage = (stageForMethod?.Invoke(null, new object[] { node }) as int?) ?? 0;

                        learnableArr.Add(new JsonObject
                        {
                            ["tree"] = tKey,
                            ["nodeId"] = GetFieldString(node, "id") ?? string.Empty,
                            ["isSpell"] = spDef != null,
                            ["spellDefName"] = spDef?.defName ?? string.Empty,
                            ["label"] = spDef != null ? spDef.LabelCap.ToString() : (GetFieldString(node, "label") ?? string.Empty),
                            ["tier"] = GetFieldInt(node, "tier", 0),
                            ["path"] = GetFieldString(node, "path") ?? string.Empty,
                            ["currentLevel"] = curLv,
                            ["maxLevel"] = maxLv,
                            ["cost"] = cost,
                            ["requiredStage"] = reqStage
                        });
                    }
                }
            }
            res["learnableNodes"] = learnableArr;

            var forgedArr = new JsonArray();
            if (_spellforgeCompType != null && FindGameComp(_spellforgeCompType) is { } forgeComp)
            {
                if (forgeComp.GetType().GetMethod("BookOf", AllFlags)?.Invoke(forgeComp, new object[] { pawn }) is IEnumerable bookEnum)
                {
                    foreach (var r in bookEnum)
                    {
                        if (r == null) continue;
                        forgedArr.Add(new JsonObject
                        {
                            ["defName"] = GetPropString(r, "DefName") ?? string.Empty,
                            ["tier"] = GetFieldInt(r, "tier", 0),
                            ["linkCount"] = GetPropInt(r, "Count", 0)
                        });
                    }
                }
            }
            res["forgedSpells"] = forgedArr;
        }

        return res;
    }

    private static JsonObject DoManaAttune(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_compManaCoreType == null)
            return AgentHttpMcpServer.ErrorJson("Mana Odyssey mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var core = FindComp(pawn!, _compManaCoreType);
        if (core == null || !GetPropBool(core, "IsMage", false))
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} is not an awakened mage.");

        int attunedCount = GetPropInt(core, "AttunedCount", 0);
        int slots = GetPropInt(core, "AffinitySlots", 0);
        if (attunedCount >= slots)
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} has no free affinity slots ({attunedCount}/{slots}).");

        string requested = AgentPerception.ReadString(args, "affinity").Trim();
        if (string.IsNullOrEmpty(requested) || requested.Equals("slot_offer", StringComparison.OrdinalIgnoreCase) || requested.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            int offerIdx = Math.Max(0, AgentPerception.ReadInt(args, "offerIndex", 0));
            var offers = new List<string>();
            if (core.GetType().GetMethod("SlotOffer", AllFlags)?.Invoke(core, null) is IEnumerable offerEnum)
            {
                foreach (var o in offerEnum)
                    if (o is string os && !string.IsNullOrEmpty(os)) offers.Add(os);
            }
            if (offers.Count == 0)
                return AgentHttpMcpServer.ErrorJson("SlotOffer returned no available affinities.");
            requested = offers[Math.Min(offerIdx, offers.Count - 1)];
        }

        // Strict non-GodMode attunement check.
        bool prevGod = DebugSettings.godMode;
        bool ok;
        try
        {
            DebugSettings.godMode = false;
            ok = (core.GetType().GetMethod("Attune", AllFlags)?.Invoke(core, new object[] { requested }) as bool?) == true;
        }
        finally
        {
            DebugSettings.godMode = prevGod;
        }

        if (!ok)
            return AgentHttpMcpServer.ErrorJson($"Cannot attune '{requested}' for {pawn!.LabelShortCap} (invalid affinity, already attuned, or no free slots).");

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "mana_attune",
            ["pawnId"] = pawn!.thingIDNumber,
            ["attuned"] = requested,
            ["freeAffinitySlots"] = Math.Max(0, GetPropInt(core, "AffinitySlots", 0) - GetPropInt(core, "AttunedCount", 0))
        };
    }

    private static JsonObject DoManaLearnNode(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_compManaCoreType == null || _magicTreeType == null)
            return AgentHttpMcpServer.ErrorJson("Mana Odyssey mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var core = FindComp(pawn!, _compManaCoreType);
        if (core == null || !GetPropBool(core, "IsMage", false))
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} is not an awakened mage.");

        string treeKey = AgentPerception.ReadString(args, "tree").Trim();
        string spellName = AgentPerception.ReadString(args, "spellDefName").Trim();
        string nodeId = AgentPerception.ReadString(args, "nodeId").Trim();

        if (string.IsNullOrEmpty(treeKey) && !string.IsNullOrEmpty(spellName) && _spellDefType != null)
        {
            var spDef = GetDefSilent(_spellDefType, spellName);
            if (spDef != null)
                treeKey = GetFieldString(spDef, "affinity") ?? "Mana";
        }
        if (string.IsNullOrEmpty(treeKey))
            treeKey = "Mana";

        var forMethod = _magicTreeType.GetMethod("For", AllFlags);
        var tree = forMethod?.Invoke(null, new object[] { treeKey });
        if (tree == null)
            return AgentHttpMcpServer.ErrorJson($"MagicTree '{treeKey}' not found.");

        object? node = null;
        if (!string.IsNullOrEmpty(spellName) && _spellDefType != null)
        {
            var spDef = GetDefSilent(_spellDefType, spellName);
            if (spDef == null)
                return AgentHttpMcpServer.ErrorJson($"SpellDef '{spellName}' not found.");
            node = tree.GetType().GetMethod("NodeOf", AllFlags)?.Invoke(tree, new object[] { spDef });
        }
        if (node == null && !string.IsNullOrEmpty(nodeId))
        {
            node = tree.GetType().GetMethod("NodeById", AllFlags)?.Invoke(tree, new object[] { nodeId });
            if (node == null && _spellDefType != null)
            {
                var spDef = GetDefSilent(_spellDefType, nodeId);
                if (spDef != null)
                    node = tree.GetType().GetMethod("NodeOf", AllFlags)?.Invoke(tree, new object[] { spDef });
            }
        }
        if (node == null)
            return AgentHttpMcpServer.ErrorJson($"Node '{(string.IsNullOrEmpty(spellName) ? nodeId : spellName)}' not found in MagicTree '{treeKey}'.");

        var learnMethod = core.GetType().GetMethod("Learn", AllFlags);
        bool learned = (learnMethod?.Invoke(core, new object[] { tree, node }) as bool?) == true;
        if (!learned)
        {
            int pts = GetPropInt(core, "SpellPoints", 0);
            int stage = GetPropInt(core, "Stage", 0);
            return AgentHttpMcpServer.ErrorJson(
                $"Cannot learn '{(string.IsNullOrEmpty(spellName) ? nodeId : spellName)}' in tree '{treeKey}' (check attunement, prerequisite link, stage={stage}, spellPoints={pts}).");
        }

        var learnedSpell = GetFieldObj(node, "spell") as Def;
        int newLv = learnedSpell != null
            ? ((core.GetType().GetMethod("LevelOf", AllFlags, null, new[] { _spellDefType! }, null)?.Invoke(core, new object[] { learnedSpell }) as int?) ?? 1)
            : 1;

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "mana_learn_node",
            ["pawnId"] = pawn!.thingIDNumber,
            ["tree"] = treeKey,
            ["nodeId"] = GetFieldString(node, "id") ?? string.Empty,
            ["spellDefName"] = learnedSpell?.defName ?? string.Empty,
            ["newLevel"] = newLv,
            ["remainingSpellPoints"] = GetPropInt(core, "SpellPoints", 0)
        };
    }

    private static JsonObject DoManaInscribeSpellforge(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_spellforgeCompType == null || _spellRecipeType == null || _spellLinkType == null || _spellFormEnum == null || _spellforgeStaticType == null)
            return AgentHttpMcpServer.ErrorJson("Mana Odyssey Spellforge system is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var forgeComp = FindGameComp(_spellforgeCompType);
        if (forgeComp == null)
            return AgentHttpMcpServer.ErrorJson("GameComponent_Spellforge not active.");

        if (!args.TryGetPropertyValue("links", out var linksNode) || linksNode is not JsonArray linksArr || linksArr.Count == 0 || linksArr.Count > 3)
            return AgentHttpMcpServer.ErrorJson("Provide 1 to 3 links in 'links' ([{affinity, form, look, focus, n, rider, style}]).");

        var recipe = Activator.CreateInstance(_spellRecipeType);
        if (recipe == null)
            return AgentHttpMcpServer.ErrorJson("Failed to instantiate SpellRecipe.");

        SetField(recipe, "tier", Math.Clamp(AgentPerception.ReadInt(args, "tier", 0), 0, 6));
        SetField(recipe, "speed", Math.Clamp(AgentPerception.ReadInt(args, "speed", 0), -2, 2));

        if (args.TryGetPropertyValue("words", out var wordsNode) && wordsNode is JsonArray wArr && GetFieldObj(recipe, "words") is IList wordsList)
        {
            for (int i = 0; i < Math.Min(3, wArr.Count) && i < wordsList.Count; i++)
            {
                if (wArr[i] != null && wArr[i]!.AsValue().TryGetValue<string>(out string? w))
                    wordsList[i] = string.IsNullOrWhiteSpace(w) ? null : w.Trim();
            }
        }

        if (GetFieldObj(recipe, "links") is not IList recipeLinks)
            return AgentHttpMcpServer.ErrorJson("SpellRecipe.links list unavailable.");

        foreach (var ln in linksNode.AsArray())
        {
            if (ln is not JsonObject lObj) continue;
            var link = Activator.CreateInstance(_spellLinkType);
            if (link == null) continue;
            string aff = AgentPerception.ReadString(lObj, "affinity", "Mana").Trim();
            string formStr = AgentPerception.ReadString(lObj, "form", "Bolt").Trim();
            string lookStr = AgentPerception.ReadString(lObj, "look").Trim();
            if (!Enum.TryParse(_spellFormEnum, formStr, ignoreCase: true, out object? formEnum) || formEnum == null)
                return AgentHttpMcpServer.ErrorJson($"Unknown Spellforge form '{formStr}'. Use Bolt, Burst, Beam, Cone, Wall, Zone, Rain, Strike, Dash, or Aura.");

            SetField(link, "affinity", aff);
            SetField(link, "form", formEnum);
            SetField(link, "look", lookStr);
            SetField(link, "focus", AgentPerception.ReadInt(lObj, "focus", 0));
            SetField(link, "n", AgentPerception.ReadInt(lObj, "n", 0));
            SetField(link, "rider", AgentPerception.ReadInt(lObj, "rider", 0));
            SetField(link, "style", AgentPerception.ReadInt(lObj, "style", 0));
            recipeLinks.Add(link);
        }

        string? cannot = _spellforgeCompType.GetMethod("CannotInscribe", AllFlags)?.Invoke(null, new object[] { recipe, pawn! }) as string;
        if (!string.IsNullOrEmpty(cannot))
            return AgentHttpMcpServer.ErrorJson($"Cannot inscribe forged spell: {cannot}");

        var spellDef = forgeComp.GetType().GetMethod("Inscribe", AllFlags)?.Invoke(forgeComp, new object[] { recipe, pawn! }) as Def;
        if (spellDef == null)
            return AgentHttpMcpServer.ErrorJson("Spellforge inscription failed.");

        var core = FindComp(pawn!, _compManaCoreType);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "mana_inscribe_spellforge",
            ["pawnId"] = pawn!.thingIDNumber,
            ["spellDefName"] = spellDef.defName,
            ["spellLabel"] = spellDef.LabelCap.ToString(),
            ["remainingSpellPoints"] = core != null ? GetPropInt(core, "SpellPoints", 0) : 0
        };
    }

    private static JsonObject DoManaDeleteSpellforge(Map map, JsonObject args, out Pawn? pawn)
    {
        pawn = null;
        if (_spellforgeCompType == null || _spellDefType == null)
            return AgentHttpMcpServer.ErrorJson("Mana Odyssey Spellforge system is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var forgeComp = FindGameComp(_spellforgeCompType);
        if (forgeComp == null)
            return AgentHttpMcpServer.ErrorJson("GameComponent_Spellforge not active.");

        string defName = AgentPerception.ReadString(args, "spellDefName").Trim();
        var spDef = GetDefSilent(_spellDefType, defName);
        if (spDef == null)
            return AgentHttpMcpServer.ErrorJson($"Forged SpellDef '{defName}' not found.");

        var recipe = forgeComp.GetType().GetMethod("RecipeOf", AllFlags)?.Invoke(forgeComp, new object[] { spDef });
        if (recipe == null || !ReferenceEquals(GetFieldObj(recipe, "owner"), pawn))
            return AgentHttpMcpServer.ErrorJson($"Pawn {pawn!.LabelShortCap} does not own forged spell '{defName}'.");

        bool deleted = (forgeComp.GetType().GetMethod("Delete", AllFlags)?.Invoke(forgeComp, new object[] { recipe }) as bool?) == true;
        if (!deleted)
            return AgentHttpMcpServer.ErrorJson($"Could not delete forged spell '{defName}'.");

        var core = FindComp(pawn!, _compManaCoreType);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "mana_delete_spellforge",
            ["pawnId"] = pawn!.thingIDNumber,
            ["deletedSpellDefName"] = defName,
            ["remainingSpellPoints"] = core != null ? GetPropInt(core, "SpellPoints", 0) : 0
        };
    }

    // ==================== 3. Progression: Education Inspection & Actions ====================

    private static JsonObject BuildEducationInspect(Map map)
    {
        if (_eduManagerType == null)
            return AgentHttpMcpServer.ErrorJson("Progression: Education mod is not loaded.");

        var mgr = FindWorldComp(_eduManagerType);
        if (mgr == null)
            return AgentHttpMcpServer.ErrorJson("EducationManager WorldComponent not active.");

        var classroomsArr = new JsonArray();
        if (GetPropObj(mgr, "Classrooms") is IEnumerable clsEnum)
        {
            foreach (var c in clsEnum)
            {
                if (c == null) continue;
                var board = GetFieldObj(c, "learningBoardThing") as Thing;
                classroomsArr.Add(new JsonObject
                {
                    ["id"] = GetFieldInt(c, "id", 0),
                    ["name"] = GetFieldString(c, "name") ?? string.Empty,
                    ["learningBoardId"] = board?.thingIDNumber ?? -1,
                    ["classSpeed"] = Math.Round(GetPropFloat(c, "ClassSpeed", 1f), 2)
                });
            }
        }

        var groupsArr = new JsonArray();
        if (GetPropObj(mgr, "StudyGroups") is IEnumerable sgEnum)
        {
            int idx = 0;
            foreach (var sg in sgEnum)
            {
                if (sg == null) continue;
                var teacher = GetFieldObj(sg, "teacher") as Pawn;
                var studArr = new JsonArray();
                if (GetFieldObj(sg, "students") is IEnumerable studs)
                {
                    foreach (var s in studs)
                        if (s is Pawn sp) studArr.Add(new JsonObject { ["pawnId"] = sp.thingIDNumber, ["name"] = sp.LabelShortCap.ToString() });
                }
                var logic = GetFieldObj(sg, "subjectLogic");
                groupsArr.Add(new JsonObject
                {
                    ["index"] = idx++,
                    ["className"] = GetFieldString(sg, "className") ?? string.Empty,
                    ["teacherId"] = teacher?.thingIDNumber ?? -1,
                    ["teacher"] = teacher?.LabelShortCap.ToString() ?? string.Empty,
                    ["students"] = studArr,
                    ["subject"] = logic != null ? (GetPropString(logic, "LabelFocus") ?? logic.GetType().Name) : string.Empty,
                    ["progress"] = Math.Round(GetFieldFloat(sg, "currentProgress", 0f), 1),
                    ["semesterGoal"] = GetFieldInt(sg, "semesterGoal", 0),
                    ["startHour"] = GetFieldInt(sg, "startHour", 8),
                    ["endHour"] = GetFieldInt(sg, "endHour", 12),
                    ["suspended"] = GetFieldBool(sg, "suspended", false)
                });
            }
        }

        var tiersArr = new JsonArray();
        if (_profDefType != null)
        {
            var isTrackEnabled = _profUtilType?.GetMethod("IsTrackEnabled", AllFlags);
            var getLabel = _profLogicType?.GetMethod("GetLabel", AllFlags);
            foreach (var track in AllDefsOfType(_profDefType))
            {
                if (isTrackEnabled != null && (isTrackEnabled.Invoke(null, new object[] { track }) as bool?) == false)
                    continue;
                if (GetFieldObj(track, "tiers") is not IList tiers) continue;
                for (int i = 1; i < tiers.Count; i++)
                {
                    var tier = tiers[i];
                    if (tier is not Def tierDef) continue;
                    string lbl = (getLabel?.Invoke(null, new object[] { tierDef }) as string) ?? tierDef.LabelCap.ToString();
                    tiersArr.Add(new JsonObject
                    {
                        ["trackDefName"] = track.defName,
                        ["tierDefName"] = tierDef.defName,
                        ["label"] = lbl,
                        ["semesterGoal"] = GetFieldInt(tierDef, "semesterGoal", 10000)
                    });
                }
            }
        }

        bool hasBell = (_eduUtilType?.GetMethod("HasBellOnMap", AllFlags)?.Invoke(null, new object[] { map, false }) as bool?) == true;
        return new JsonObject
        {
            ["ok"] = true,
            ["hasBellOnMap"] = hasBell,
            ["classrooms"] = classroomsArr,
            ["studyGroups"] = groupsArr,
            ["availableProficiencyTiers"] = tiersArr
        };
    }

    private static JsonObject DoEducationCreateClass(Map map, JsonObject args, out Action? deferredScheduleHook)
    {
        deferredScheduleHook = null;
        if (_eduManagerType == null || _studyGroupType == null)
            return AgentHttpMcpServer.ErrorJson("Progression: Education mod is not loaded.");

        var mgr = FindWorldComp(_eduManagerType);
        if (mgr == null)
            return AgentHttpMcpServer.ErrorJson("EducationManager WorldComponent not active.");

        var classrooms = new List<object>();
        if (GetPropObj(mgr, "Classrooms") is IEnumerable clsEnum)
        {
            foreach (var c in clsEnum)
                if (c != null) classrooms.Add(c);
        }
        if (classrooms.Count == 0)
            return AgentHttpMcpServer.ErrorJson("No Classroom available (build a Learning Board first).");

        int classroomId = AgentPerception.ReadInt(args, "classroomId", -1);
        object classroom = classrooms.FirstOrDefault(c => GetFieldInt(c, "id", -2) == classroomId) ?? classrooms[0];

        int teacherId = AgentPerception.ReadEntityId(args, "teacherPawnId", "pawnId");
        var teacher = AgentPerception.FindPawn(map, teacherId);
        if (teacher == null || !teacher.IsColonist || teacher.Faction != Faction.OfPlayer)
            return AgentHttpMcpServer.ErrorJson("Valid player colonist teacherPawnId is required.");

        int[] studentIds = AgentPerception.ReadEntityIds(args, "studentPawnIds", "studentPawnId", "targetPawnId");
        var students = new List<Pawn>();
        foreach (int sid in studentIds)
        {
            var sp = AgentPerception.FindPawn(map, sid);
            if (sp != null && sp.IsColonist && sp.Faction == Faction.OfPlayer && sp != teacher && !students.Contains(sp))
                students.Add(sp);
        }
        if (students.Count == 0)
            return AgentHttpMcpServer.ErrorJson("At least one valid student colonist in studentPawnIds is required.");

        int startHour = Math.Clamp(AgentPerception.ReadInt(args, "startHour", 8), 0, 23);
        int endHour = Math.Clamp(AgentPerception.ReadInt(args, "endHour", 12), 0, 23);
        int goal = Math.Max(500, AgentPerception.ReadInt(args, "semesterGoal", 10000));
        string className = AgentPerception.ReadString(args, "className").Trim();

        var sg = Activator.CreateInstance(_studyGroupType, new object?[] { teacher, students, className, goal, startHour, endHour });
        if (sg == null)
            return AgentHttpMcpServer.ErrorJson("Failed to instantiate StudyGroup.");
        SetField(sg, "classroom", classroom);

        string subjectType = AgentPerception.ReadString(args, "subjectType", "proficiency").Trim().ToLowerInvariant();
        object? logic;
        if (subjectType == "skill")
        {
            if (_skillLogicType == null)
                return AgentHttpMcpServer.ErrorJson("SkillClassLogic type unavailable.");
            string skillName = AgentPerception.ReadString(args, "skillDefName").Trim();
            var skillDef = DefDatabase<SkillDef>.GetNamedSilentFail(skillName);
            if (skillDef == null)
                return AgentHttpMcpServer.ErrorJson($"SkillDef '{skillName}' not found.");
            logic = Activator.CreateInstance(_skillLogicType, new object[] { sg });
            if (logic == null) return AgentHttpMcpServer.ErrorJson("Failed to instantiate SkillClassLogic.");
            SetProp(logic, "SkillFocus", skillDef);
        }
        else if (subjectType == "daycare")
        {
            if (_daycareLogicType == null)
                return AgentHttpMcpServer.ErrorJson("DaycareClassLogic type unavailable.");
            logic = Activator.CreateInstance(_daycareLogicType, new object[] { sg });
            if (logic == null) return AgentHttpMcpServer.ErrorJson("Failed to instantiate DaycareClassLogic.");
            if (!args.ContainsKey("semesterGoal"))
                SetField(sg, "semesterGoal", GetPropInt(logic, "DefaultSemesterGoal", goal));
        }
        else
        {
            if (_profLogicType == null || _profDefType == null || _profTierDefType == null)
                return AgentHttpMcpServer.ErrorJson("ProficiencyClassLogic types unavailable.");
            string tierName = AgentPerception.ReadString(args, "proficiencyTierDefName").Trim();
            Def? matchedTrack = null;
            Def? matchedTier = null;
            foreach (var tr in AllDefsOfType(_profDefType))
            {
                if (GetFieldObj(tr, "tiers") is not IList tiers) continue;
                for (int i = 1; i < tiers.Count; i++)
                {
                    if (tiers[i] is Def td && string.Equals(td.defName, tierName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedTrack = tr;
                        matchedTier = td;
                        break;
                    }
                }
                if (matchedTier != null) break;
            }
            if (matchedTrack == null || matchedTier == null)
                return AgentHttpMcpServer.ErrorJson($"ProficiencyTierDef '{tierName}' not found (inspect availableProficiencyTiers via education_inspect).");

            logic = Activator.CreateInstance(_profLogicType, new object[] { sg });
            if (logic == null) return AgentHttpMcpServer.ErrorJson("Failed to instantiate ProficiencyClassLogic.");
            SetField(logic, "proficiencyTrack", matchedTrack);
            SetField(logic, "targetTier", matchedTier);
            if (!args.ContainsKey("semesterGoal"))
                SetField(sg, "semesterGoal", GetFieldInt(matchedTier, "semesterGoal", goal));
        }

        SetField(sg, "subjectLogic", logic);
        if (string.IsNullOrEmpty(className))
        {
            string focus = GetPropString(logic!, "LabelFocus") ?? "Class";
            SetField(sg, "className", $"{teacher.LabelShortCap} ({focus})");
        }

        // Enforce the exact validation pipeline of Dialog_CreateClass.StartClassCreation().
        if (sg.GetType().GetMethod("IsValid", AllFlags)?.Invoke(sg, null) is AcceptanceReport validRep && !validRep.Accepted)
            return AgentHttpMcpServer.ErrorJson($"Invalid class configuration: {validRep.Reason}");

        var hasConflict = sg.GetType().GetMethod("HasConflict", AllFlags);
        if (hasConflict != null && GetPropObj(mgr, "StudyGroups") is IEnumerable existingGroups)
        {
            foreach (var ex in existingGroups)
            {
                if (ex == null || GetFieldBool(ex, "suspended", false)) continue;
                if (ReferenceEquals(GetFieldObj(ex, "classroom"), classroom) &&
                    ((hasConflict.Invoke(sg, new object[] { ex }) as bool?) == true))
                {
                    return AgentHttpMcpServer.ErrorJson($"Classroom schedule conflict with existing class '{GetFieldString(ex, "className")}'.");
                }
            }
        }

        if (sg.GetType().GetMethod("ArePrerequisitesMet", AllFlags)?.Invoke(sg, null) is AcceptanceReport preRep && !preRep.Accepted)
            return AgentHttpMcpServer.ErrorJson($"Class prerequisites not met: {preRep.Reason}");

        mgr.GetType().GetMethod("AddStudyGroup", AllFlags)?.Invoke(mgr, new object[] { sg });
        _timeAssignUtilType?.GetMethod("GenerateTimeAssignmentDef", AllFlags)?.Invoke(null, new object[] { sg });

        // Defer ApplyScheduleToPawns until after EducationManager WorldComponent diff + dynamic TimeAssignmentDef sync reach clients!
        deferredScheduleHook = () =>
        {
            _eduManagerType.GetMethod("ApplyScheduleToPawns", AllFlags)?.Invoke(null, new object[] { sg });
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "education_create_class",
            ["className"] = GetFieldString(sg, "className") ?? string.Empty,
            ["teacher"] = teacher.LabelShortCap.ToString(),
            ["studentCount"] = students.Count,
            ["startHour"] = startHour,
            ["endHour"] = endHour,
            ["semesterGoal"] = GetFieldInt(sg, "semesterGoal", goal)
        };
    }

    private static JsonObject DoEducationSuspendClass(JsonObject args, out Action? deferredHook)
    {
        deferredHook = null;
        if (_eduManagerType == null)
            return AgentHttpMcpServer.ErrorJson("Progression: Education mod is not loaded.");
        var mgr = FindWorldComp(_eduManagerType);
        if (mgr == null)
            return AgentHttpMcpServer.ErrorJson("EducationManager WorldComponent not active.");

        var sg = FindStudyGroup(mgr, args);
        if (sg == null)
            return AgentHttpMcpServer.ErrorJson("Matching StudyGroup not found.");

        bool suspend = AgentPerception.ReadBool(args, "suspended", true);
        // Invoke directly before FlushGlobalBaselines so EducationManager's suspended flag diff broadcasts immediately.
        sg.GetType().GetMethod("Suspend", AllFlags)?.Invoke(sg, new object[] { suspend });

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "education_suspend_class",
            ["className"] = GetFieldString(sg, "className") ?? string.Empty,
            ["suspended"] = suspend
        };
    }

    private static JsonObject DoEducationRemoveClass(JsonObject args)
    {
        if (_eduManagerType == null)
            return AgentHttpMcpServer.ErrorJson("Progression: Education mod is not loaded.");
        var mgr = FindWorldComp(_eduManagerType);
        if (mgr == null)
            return AgentHttpMcpServer.ErrorJson("EducationManager WorldComponent not active.");

        var sg = FindStudyGroup(mgr, args);
        if (sg == null)
            return AgentHttpMcpServer.ErrorJson("Matching StudyGroup not found.");

        string name = GetFieldString(sg, "className") ?? string.Empty;
        mgr.GetType().GetMethod("RemoveStudyGroup", AllFlags)?.Invoke(mgr, new object[] { sg });
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "education_remove_class",
            ["removedClassName"] = name
        };
    }

    private static object? FindStudyGroup(object mgr, JsonObject args)
    {
        string query = AgentPerception.ReadString(args, "className").Trim();
        int index = AgentPerception.ReadInt(args, "classIndex", -1);
        if (GetPropObj(mgr, "StudyGroups") is not IEnumerable sgEnum) return null;

        int i = 0;
        foreach (var sg in sgEnum)
        {
            if (sg == null) continue;
            if (i == index) return sg;
            string name = GetFieldString(sg, "className") ?? string.Empty;
            if (!string.IsNullOrEmpty(query) &&
                (string.Equals(name, query, StringComparison.OrdinalIgnoreCase) || name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                return sg;
            i++;
        }
        return null;
    }

    // ==================== 4. Hotels & Recreation (RJWHotel) Inspection & Actions ====================

    private static JsonObject BuildHotelInspect(Map map)
    {
        if (_hotelMapCompType == null)
            return AgentHttpMcpServer.ErrorJson("Hotels & Recreation (RJWHotel) mod is not loaded.");

        var hotel = FindMapComp(map, _hotelMapCompType);
        if (hotel == null)
            return AgentHttpMcpServer.ErrorJson("MapComponent_Hotel not active on map.");

        var staffObj = new JsonObject();
        if (_hotelStaffCompType != null && FindGameComp(_hotelStaffCompType) is { } staff)
        {
            staffObj["receptionists"] = ReadStaffArray(staff, "Receptionists");
            staffObj["waiters"] = ReadStaffArray(staff, "Waiters");
            staffObj["cashiers"] = ReadStaffArray(staff, "Cashiers");
            staffObj["bartenders"] = ReadStaffArray(staff, "Bartenders");
            staffObj["bouncers"] = ReadStaffArray(staff, "Bouncers");
        }

        int bedCount = (GetPropObj(hotel, "GuestBeds") as ICollection)?.Count ?? 0;
        int cellCount = (GetPropObj(hotel, "HotelCells") as ICollection)?.Count ?? 0;

        return new JsonObject
        {
            ["ok"] = true,
            ["closed"] = GetPropBool(hotel, "Closed", true),
            ["reputation"] = Math.Round(GetPropFloat(hotel, "Reputation", 0f), 1),
            ["earnedTotal"] = Math.Round(GetPropFloat(hotel, "EarnedTotal", 0f), 1),
            ["pricingStrategy"] = GetFieldObj(hotel, "pricingStrategy")?.ToString() ?? string.Empty,
            ["bookingFee"] = Math.Round(GetFieldFloat(hotel, "bookingFee", 0f), 1),
            ["bookingFeeAuto"] = GetFieldBool(hotel, "bookingFeeAuto", true),
            ["hasHotelArea"] = GetPropBool(hotel, "HasHotelArea", false),
            ["hotelCellCount"] = cellCount,
            ["guestBedCount"] = bedCount,
            ["staff"] = staffObj
        };
    }

    private static JsonArray ReadStaffArray(object staffComp, string propName)
    {
        var arr = new JsonArray();
        if (GetPropObj(staffComp, propName) is IEnumerable list)
        {
            foreach (var item in list)
            {
                if (item != null && GetFieldObj(item, "pawn") is Pawn p)
                    arr.Add(new JsonObject { ["pawnId"] = p.thingIDNumber, ["name"] = p.LabelShortCap.ToString() });
            }
        }
        return arr;
    }

    private static JsonObject DoHotelAssignStaff(Map map, JsonObject args, bool assign, out Pawn? pawn)
    {
        pawn = null;
        if (_hotelStaffCompType == null)
            return AgentHttpMcpServer.ErrorJson("Hotels & Recreation (RJWHotel) mod is not loaded.");
        if (!TryResolvePlayerColonist(map, args, out pawn, out string err))
            return AgentHttpMcpServer.ErrorJson(err);

        var staff = FindGameComp(_hotelStaffCompType);
        if (staff == null)
            return AgentHttpMcpServer.ErrorJson("GameComponent_Staff not active.");

        string role = AgentPerception.ReadString(args, "role").Trim().ToLowerInvariant();
        string[] targetRoles = (!assign && role is "all" or "")
            ? new[] { "receptionist", "waiter", "cashier", "bartender", "bouncer" }
            : new[] { role };

        var changed = new JsonArray();
        foreach (string r in targetRoles)
        {
            string? methodName = (r, assign) switch
            {
                ("receptionist" or "receptionists", true) => "AssignReceptionist",
                ("receptionist" or "receptionists", false) => "UnassignReceptionist",
                ("waiter" or "waiters", true) => "AssignWaiter",
                ("waiter" or "waiters", false) => "UnassignWaiter",
                ("cashier" or "cashiers", true) => "AssignCashier",
                ("cashier" or "cashiers", false) => "UnassignCashier",
                ("bartender" or "bartenders", true) => "AssignBartender",
                ("bartender" or "bartenders", false) => "UnassignBartender",
                ("bouncer" or "bouncers", true) => "AssignBouncer",
                ("bouncer" or "bouncers", false) => "UnassignBouncer",
                _ => null
            };
            if (methodName == null)
                return AgentHttpMcpServer.ErrorJson($"Unknown hotel staff role '{r}'. Use receptionist, waiter, cashier, bartender, or bouncer.");

            staff.GetType().GetMethod(methodName, AllFlags)?.Invoke(staff, new object[] { pawn! });
            changed.Add(r);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = assign ? "hotel_assign_staff" : "hotel_unassign_staff",
            ["pawnId"] = pawn!.thingIDNumber,
            ["roles"] = changed,
            ["activeRoles"] = CollectHotelStaffRoles(pawn)
        };
    }

    private static bool TryParseHotelPricingStrategy(JsonObject args, out object? stratVal, out string error)
    {
        stratVal = null;
        error = string.Empty;
        if (!args.ContainsKey("pricingStrategy"))
            return true;
        if (_hotelPricingEnum == null)
        {
            error = "Hotels & Recreation (RJWHotel) pricingStrategy enum is not loaded.";
            return false;
        }
        string strat = AgentPerception.ReadString(args, "pricingStrategy").Trim();
        if (!Enum.TryParse(_hotelPricingEnum, strat, ignoreCase: true, out stratVal) ||
            stratVal == null ||
            !Enum.IsDefined(_hotelPricingEnum, stratVal))
        {
            string allowed = string.Join(", ", Enum.GetNames(_hotelPricingEnum));
            error = $"Unknown pricingStrategy '{strat}'. Valid values: {allowed}.";
            stratVal = null;
            return false;
        }
        return true;
    }

    private static JsonObject DoHotelConfigure(Map map, JsonObject args)
    {
        if (_hotelMapCompType == null)
            return AgentHttpMcpServer.ErrorJson("Hotels & Recreation (RJWHotel) mod is not loaded.");
        var hotel = FindMapComp(map, _hotelMapCompType);
        if (hotel == null)
            return AgentHttpMcpServer.ErrorJson("MapComponent_Hotel not active on map.");

        if (!TryParseHotelPricingStrategy(args, out object? stratVal, out string stratErr))
            return AgentHttpMcpServer.ErrorJson(stratErr);

        if (args.ContainsKey("closed"))
        {
            bool closed = AgentPerception.ReadBool(args, "closed", false);
            hotel.GetType().GetMethod("SetClosed", AllFlags)?.Invoke(hotel, new object[] { closed });
        }
        if (stratVal != null)
            SetField(hotel, "pricingStrategy", stratVal);
        if (args.ContainsKey("bookingFeeAuto"))
            SetField(hotel, "bookingFeeAuto", AgentPerception.ReadBool(args, "bookingFeeAuto", true));
        if (args.ContainsKey("bookingFee"))
            SetField(hotel, "bookingFee", Math.Max(0f, AgentPerception.ReadFloat(args, "bookingFee", 20f)));

        return BuildHotelInspect(map);
    }

    // ==================== 5. Colony-Wide Mod Overview & Generic UI Inspection ====================

    private static JsonObject BuildOverview(Map map)
    {
        var loaded = new JsonObject
        {
            ["isekaiLeveling"] = _isekaiCompType != null,
            ["isekaiDungeons"] = _dungeonGateType != null,
            ["manaOdyssey"] = _compManaCoreType != null,
            ["progressionEducation"] = _eduManagerType != null,
            ["rjwHotel"] = _hotelMapCompType != null,
            ["ratkinAlchemy"] = GenTypes.GetTypeInAnyAssembly("RatkinAlchemy.WC_RatkinAlchemy") != null
        };

        var colonistsArr = new JsonArray();
        var colonists = map.mapPawns?.FreeColonists;
        if (colonists != null)
        {
            foreach (var p in colonists)
            {
                if (p == null) continue;
                var entry = BuildPawnModSummary(p) ?? new JsonObject();
                entry["pawnId"] = p.thingIDNumber;
                entry["name"] = p.LabelShortCap.ToString();
                colonistsArr.Add(entry);
            }
        }

        // Unfogged Dungeon Gates on map
        var gatesArr = new JsonArray();
        if (_dungeonGateType != null && map.listerThings?.AllThings != null)
        {
            foreach (var t in map.listerThings.AllThings)
            {
                if (t == null || !t.Spawned || !_dungeonGateType.IsAssignableFrom(t.GetType()) || AgentPerception.IsThingFogged(map, t))
                    continue;
                gatesArr.Add(new JsonObject
                {
                    ["thingId"] = t.thingIDNumber,
                    ["pos"] = new JsonArray(t.Position.x, t.Position.z),
                    ["label"] = t.LabelCap.ToString(),
                    ["rank"] = GetFieldObj(t, "rank")?.ToString() ?? string.Empty,
                    ["state"] = GetFieldObj(t, "state")?.ToString() ?? string.Empty,
                    ["isRedGate"] = GetFieldBool(t, "isRedGate", false),
                    ["ticksUntilBreak"] = GetPropInt(t, "TicksUntilBreak", 0)
                });
            }
        }

        var res = new JsonObject
        {
            ["ok"] = true,
            ["mapId"] = map.uniqueID,
            ["loadedMods"] = loaded,
            ["colonists"] = colonistsArr,
            ["dungeonGates"] = gatesArr,
            ["forgeMaterials"] = SummarizeForgeMaterialsOnMap(map)
        };

        if (_eduManagerType != null && FindWorldComp(_eduManagerType) != null)
            res["education"] = BuildEducationInspect(map);
        if (_hotelMapCompType != null && FindMapComp(map, _hotelMapCompType) != null)
            res["hotel"] = BuildHotelInspect(map);

        return res;
    }

    private static JsonObject BuildGenericUiInspect(Map map, JsonObject args)
    {
        var openWindowsArr = new JsonArray();
        var stack = Find.WindowStack?.Windows;
        if (stack != null)
        {
            for (int i = 0; i < stack.Count; i++)
            {
                var w = stack[i];
                if (w == null) continue;
                var wt = w.GetType();
                if (w is ImmediateWindow) continue;
                openWindowsArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["type"] = wt.FullName ?? wt.Name,
                    ["layer"] = w.layer.ToString(),
                    ["isModWindow"] = ThingScribeSerializer.IsNonCoreModType(wt),
                    ["forcePause"] = w.forcePause
                });
            }
        }

        var outObj = new JsonObject
        {
            ["ok"] = true,
            ["openWindows"] = openWindowsArr
        };

        int thingId = AgentPerception.ReadEntityId(args, "thingId", "pawnId");
        if (thingId > 0)
        {
            var thing = EntityLookup.FindThingOnMap(map, thingId);
            if (thing == null)
                return AgentHttpMcpServer.ErrorJson($"Thing {thingId} not found on map.");
            if (thing is not Pawn { IsColonist: true } && !((thing as Pawn)?.IsPrisonerOfColony == true) && AgentPerception.IsThingFogged(map, thing))
                return AgentHttpMcpServer.ErrorJson($"Thing {thingId} is in an unexplored fogged area.");

            var compsArr = new JsonArray();
            if (thing is ThingWithComps twc && twc.AllComps != null)
            {
                foreach (var c in twc.AllComps)
                {
                    if (c == null || !ThingScribeSerializer.IsNonCoreModType(c.GetType())) continue;
                    string extra = string.Empty;
                    try { extra = c.CompInspectStringExtra() ?? string.Empty; } catch { }
                    compsArr.Add(new JsonObject
                    {
                        ["type"] = c.GetType().FullName ?? c.GetType().Name,
                        ["inspectString"] = extra
                    });
                }
            }

            outObj["thing"] = new JsonObject
            {
                ["thingId"] = thing.thingIDNumber,
                ["defName"] = thing.def.defName,
                ["label"] = thing.LabelCap.ToString(),
                ["inspectTabs"] = BuildInspectTabsSummary(thing),
                ["modComps"] = compsArr
            };
        }

        return outObj;
    }

    // ==================== Validation & Reflection Helpers ====================

    private static int? ResolvePolicyScopePawnId(JsonObject args, string action)
    {
        int pid = AgentPerception.ReadEntityId(args, "pawnId", "teacherPawnId");
        if (pid > 0) return pid;
        if (action is "education_suspend_class" or "education_remove_class" or "hotel_configure")
            return null;
        return null;
    }

    private static bool ValidateWritePreconditions(Map map, string action, JsonObject args, out int targetId, out string error)
    {
        targetId = 0;
        error = string.Empty;

        switch (action)
        {
            case "isekai_allocate_stat":
            case "isekai_auto_distribute":
            case "isekai_unlock_passive":
            case "isekai_set_title":
            case "mana_attune":
            case "mana_learn_node":
            case "mana_inscribe_spellforge":
            case "mana_delete_spellforge":
            case "hotel_assign_staff":
            case "hotel_unassign_staff":
            {
                if (!TryResolvePlayerColonist(map, args, out var p, out error))
                    return false;
                targetId = p!.thingIDNumber;
                return true;
            }

            case "isekai_socket_rune":
            case "isekai_remove_rune":
            {
                if (!HasBuildingOnMap(map, "Isekai_RunicStation"))
                {
                    error = "Requires a built Isekai_RunicStation on the colony map.";
                    return false;
                }
                if (!TryResolveForgeTargetItem(map, args, out _, out var item, out _, out error))
                    return false;
                targetId = item!.thingIDNumber;
                return true;
            }

            case "isekai_refine_item":
            case "isekai_repair_item":
            {
                if (!HasBuildingOnMap(map, "Isekai_Forge"))
                {
                    error = "Requires a built Isekai_Forge on the colony map.";
                    return false;
                }
                if (!TryResolveForgeTargetItem(map, args, out _, out var item, out _, out error))
                    return false;
                targetId = item!.thingIDNumber;
                return true;
            }

            case "education_create_class":
            {
                int tid = AgentPerception.ReadEntityId(args, "teacherPawnId", "pawnId");
                var teacher = AgentPerception.FindPawn(map, tid);
                if (teacher == null || !teacher.IsColonist || teacher.Faction != Faction.OfPlayer)
                {
                    error = "Valid player colonist teacherPawnId is required.";
                    return false;
                }
                targetId = teacher.thingIDNumber;
                return true;
            }

            case "education_suspend_class":
            case "education_remove_class":
                targetId = map.uniqueID;
                return true;

            case "hotel_configure":
            {
                EnsureResolved();
                if (_hotelMapCompType == null)
                {
                    error = "Hotels & Recreation (RJWHotel) mod is not loaded.";
                    return false;
                }
                if (FindMapComp(map, _hotelMapCompType) == null)
                {
                    error = "MapComponent_Hotel not active on map.";
                    return false;
                }
                if (!TryParseHotelPricingStrategy(args, out _, out error))
                    return false;
                targetId = map.uniqueID;
                return true;
            }

            default:
                error = $"Unknown manage_mod_content action '{action}'.";
                return false;
        }
    }

    private static void ResolveTrackedTargets(Map map, string action, JsonObject args, out Pawn? pawn, out ThingWithComps? item)
    {
        pawn = null;
        item = null;
        if (action is "isekai_socket_rune" or "isekai_remove_rune" or "isekai_refine_item" or "isekai_repair_item")
        {
            TryResolveForgeTargetItem(map, args, out pawn, out item, out _, out _);
            return;
        }
        int pid = AgentPerception.ReadEntityId(args, "pawnId", "teacherPawnId");
        if (pid > 0)
            pawn = AgentPerception.FindPawn(map, pid);
    }

    private static bool TryResolvePlayerColonist(Map map, JsonObject args, out Pawn? pawn, out string error)
    {
        error = string.Empty;
        int pid = AgentPerception.ReadEntityId(args, "pawnId", "thingId");
        pawn = AgentPerception.FindPawn(map, pid);
        if (pawn == null)
        {
            error = $"Pawn {pid} not found.";
            return false;
        }
        if (!pawn.IsColonist || pawn.Faction != Faction.OfPlayer)
        {
            error = $"Pawn {pawn.LabelShortCap} is not a player colonist.";
            return false;
        }
        return true;
    }

    private static bool TryResolveForgeTargetItem(
        Map map,
        JsonObject args,
        out Pawn? ownerPawn,
        out ThingWithComps? item,
        out ThingComp? forgeComp,
        out string error)
    {
        ownerPawn = null;
        item = null;
        forgeComp = null;
        error = string.Empty;
        if (_compForgeEnhancementType == null)
        {
            error = "CompForgeEnhancement type not loaded.";
            return false;
        }

        int itemId = AgentPerception.ReadEntityId(args, "itemId", "thingId");
        if (itemId > 0)
        {
            var onMap = EntityLookup.FindThingOnMap(map, itemId);
            if (onMap is ThingWithComps twcMap && (!onMap.Spawned || !AgentPerception.IsThingFogged(map, onMap)))
            {
                item = twcMap;
                ownerPawn = FindOwnerColonistForGear(map, twcMap);
            }
            else
            {
                item = FindEquippedGearById(map, itemId, out ownerPawn);
            }
        }
        else
        {
            int pid = AgentPerception.ReadInt(args, "pawnId", -1);
            string slot = AgentPerception.ReadString(args, "slot", "weapon").Trim().ToLowerInvariant();
            var p = AgentPerception.FindPawn(map, pid);
            if (p != null && p.IsColonist)
            {
                ownerPawn = p;
                if (slot == "weapon")
                    item = p.equipment?.Primary;
                else if (p.apparel?.WornApparel != null)
                    item = p.apparel.WornApparel.FirstOrDefault(a => FindComp(a, _compForgeEnhancementType) != null);
            }
        }

        if (item == null)
        {
            error = "Target equipment/apparel item not found (pass itemId or pawnId + slot).";
            return false;
        }

        forgeComp = FindComp(item, _compForgeEnhancementType);
        if (forgeComp == null)
        {
            error = $"Item '{item.LabelCap}' does not support CompForgeEnhancement.";
            return false;
        }
        return true;
    }

    private static ThingWithComps? FindEquippedGearById(Map map, int itemId, out Pawn? owner)
    {
        owner = null;
        var colonists = map.mapPawns?.FreeColonists;
        if (colonists == null) return null;
        foreach (var p in colonists)
        {
            if (p?.equipment?.AllEquipmentListForReading != null)
            {
                foreach (var eq in p.equipment.AllEquipmentListForReading)
                {
                    if (eq != null && eq.thingIDNumber == itemId)
                    {
                        owner = p;
                        return eq;
                    }
                }
            }
            if (p?.apparel?.WornApparel != null)
            {
                foreach (var ap in p.apparel.WornApparel)
                {
                    if (ap != null && ap.thingIDNumber == itemId)
                    {
                        owner = p;
                        return ap;
                    }
                }
            }
        }
        return null;
    }

    private static Pawn? FindOwnerColonistForGear(Map map, Thing item)
    {
        var colonists = map.mapPawns?.FreeColonists;
        if (colonists == null) return null;
        foreach (var p in colonists)
        {
            if (p?.equipment?.AllEquipmentListForReading?.Contains(item) == true) return p;
            if (p?.apparel?.WornApparel?.Any(a => ReferenceEquals(a, item)) == true) return p;
        }
        return null;
    }

    private static JsonArray SummarizePawnForgeGear(Map map, Pawn pawn)
    {
        var arr = new JsonArray();
        if (_compForgeEnhancementType == null) return arr;

        var items = new List<ThingWithComps>();
        if (pawn.equipment?.Primary != null) items.Add(pawn.equipment.Primary);
        if (pawn.apparel?.WornApparel != null)
        {
            foreach (var ap in pawn.apparel.WornApparel)
                if (ap != null) items.Add(ap);
        }

        foreach (var it in items)
        {
            var fc = FindComp(it, _compForgeEnhancementType);
            if (fc == null) continue;

            var runesArr = new JsonArray();
            if (GetFieldObj(fc, "appliedRuneDefNames") is IList rNames)
            {
                var rRanks = GetFieldObj(fc, "appliedRuneRanks") as IList;
                for (int i = 0; i < rNames.Count; i++)
                {
                    runesArr.Add(new JsonObject
                    {
                        ["slotIndex"] = i,
                        ["runeDefName"] = rNames[i]?.ToString() ?? string.Empty,
                        ["rank"] = (rRanks != null && i < rRanks.Count && rRanks[i] is int rk) ? rk : 1
                    });
                }
            }

            arr.Add(new JsonObject
            {
                ["itemId"] = it.thingIDNumber,
                ["defName"] = it.def.defName,
                ["label"] = it.LabelCap.ToString(),
                ["isWeapon"] = it.def.IsWeapon,
                ["refinementLevel"] = GetFieldInt(fc, "refinementLevel", 0),
                ["freeRuneSlots"] = GetPropInt(fc, "FreeRuneSlots", 0),
                ["maxRuneSlots"] = GetPropInt(fc, "MaxRuneSlots", 0),
                ["appliedRunes"] = runesArr
            });
        }
        return arr;
    }

    private static JsonObject SummarizeForgeMaterialsOnMap(Map map)
    {
        var runes = new JsonArray();
        var cores = new JsonObject();
        if (map.listerThings?.AllThings == null)
            return new JsonObject { ["cores"] = cores, ["runes"] = runes };

        string[] coreDefs =
        [
            "Isekai_SmallManaCore", "Isekai_ManaCore", "Isekai_BigManaCore",
            "Isekai_HugeManaCore", "Isekai_ReinforcementCore", "Isekai_ManaEssence"
        ];
        foreach (string cd in coreDefs) cores[cd] = 0;

        var runeCounts = new Dictionary<string, (int Id, int Count)>(StringComparer.Ordinal);
        foreach (var t in map.listerThings.AllThings)
        {
            if (t == null || !t.Spawned || t.def.category != ThingCategory.Item || t.IsForbidden(Faction.OfPlayer) || AgentPerception.IsThingFogged(map, t))
                continue;
            string dn = t.def.defName;
            if (cores.ContainsKey(dn))
            {
                if (t.IsInValidStorage())
                    cores[dn] = (cores[dn]?.GetValue<int>() ?? 0) + t.stackCount;
            }
            else if (dn.StartsWith("Isekai_Rune_", StringComparison.Ordinal))
            {
                if (runeCounts.TryGetValue(dn, out var prev))
                    runeCounts[dn] = (prev.Id, prev.Count + t.stackCount);
                else
                    runeCounts[dn] = (t.thingIDNumber, t.stackCount);
            }
        }

        foreach (var kv in runeCounts)
        {
            runes.Add(new JsonObject
            {
                ["defName"] = kv.Key,
                ["sampleThingId"] = kv.Value.Id,
                ["totalCount"] = kv.Value.Count
            });
        }

        return new JsonObject { ["cores"] = cores, ["runes"] = runes };
    }

    private static JsonArray CollectEducationProficiencies(Pawn pawn)
    {
        var arr = new JsonArray();
        if (pawn.story?.traits?.allTraits == null) return arr;
        foreach (var tr in pawn.story.traits.allTraits)
        {
            if (tr?.def?.defName != null && tr.def.defName.StartsWith("PE_", StringComparison.Ordinal))
            {
                arr.Add(new JsonObject
                {
                    ["defName"] = tr.def.defName,
                    ["label"] = tr.LabelCap
                });
            }
        }
        return arr;
    }

    private static JsonArray CollectHotelStaffRoles(Pawn pawn)
    {
        var arr = new JsonArray();
        if (_hotelStaffCompType == null || FindGameComp(_hotelStaffCompType) is not { } staff)
            return arr;

        (string Method, string Role)[] checks =
        [
            ("ReceptionistFor", "receptionist"),
            ("WaiterFor", "waiter"),
            ("CashierFor", "cashier"),
            ("BartenderFor", "bartender"),
            ("BouncerFor", "bouncer")
        ];
        foreach (var (method, role) in checks)
        {
            if (staff.GetType().GetMethod(method, AllFlags)?.Invoke(staff, new object[] { pawn }) != null)
                arr.Add(role);
        }
        return arr;
    }

    private static bool HasBuildingOnMap(Map map, string defName)
    {
        var td = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        if (td == null || map.listerThings == null) return false;
        foreach (var b in map.listerThings.ThingsOfDef(td))
        {
            if (b != null && b.Spawned && b.Faction == Faction.OfPlayer && !AgentPerception.IsThingFogged(map, b))
                return true;
        }
        return false;
    }

    private static ThingComp? FindComp(Thing? thing, Type? compType)
    {
        if (compType == null || thing is not ThingWithComps twc || twc.AllComps == null) return null;
        for (int i = 0; i < twc.AllComps.Count; i++)
        {
            var c = twc.AllComps[i];
            if (c != null && compType.IsAssignableFrom(c.GetType()))
                return c;
        }
        return null;
    }

    private static object? FindGameComp(Type compType)
    {
        var comps = Current.Game?.components;
        if (comps == null) return null;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && compType.IsAssignableFrom(c.GetType()))
                return c;
        }
        return null;
    }

    private static object? FindWorldComp(Type compType)
    {
        var comps = Current.Game?.World?.components;
        if (comps == null) return null;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && compType.IsAssignableFrom(c.GetType()))
                return c;
        }
        return null;
    }

    private static object? FindMapComp(Map map, Type compType)
    {
        var comps = map.components;
        if (comps == null) return null;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && compType.IsAssignableFrom(c.GetType()))
                return c;
        }
        return null;
    }

    private static IEnumerable<Def> AllDefsOfType(Type defType)
    {
        var dbType = typeof(DefDatabase<>).MakeGenericType(defType);
        if (dbType.GetProperty("AllDefsListForReading", AllFlags)?.GetValue(null) is IEnumerable list)
        {
            foreach (var d in list)
                if (d is Def def) yield return def;
        }
    }

    private static Def? GetDefSilent(Type defType, string defName)
    {
        var dbType = typeof(DefDatabase<>).MakeGenericType(defType);
        return dbType.GetMethod("GetNamedSilentFail", AllFlags)?.Invoke(null, new object[] { defName }) as Def;
    }

    private static object? GetFieldObj(object obj, string name) => obj.GetType().GetField(name, AllFlags)?.GetValue(obj);
    private static string? GetFieldString(object obj, string name) => GetFieldObj(obj, name) as string;
    private static int GetFieldInt(object obj, string name, int fallback) => (GetFieldObj(obj, name) as int?) ?? fallback;
    private static float GetFieldFloat(object obj, string name, float fallback) => (GetFieldObj(obj, name) as float?) ?? fallback;
    private static bool GetFieldBool(object obj, string name, bool fallback) => (GetFieldObj(obj, name) as bool?) ?? fallback;
    private static void SetField(object obj, string name, object? value) => obj.GetType().GetField(name, AllFlags)?.SetValue(obj, value);

    private static object? GetPropObj(object? obj, string name) => obj?.GetType().GetProperty(name, AllFlags)?.GetValue(obj);
    private static object? GetPropObj(object? obj, Type type, string name) => type.GetProperty(name, AllFlags)?.GetValue(obj);
    private static string? GetPropString(object obj, string name) => GetPropObj(obj, name) as string;
    private static int GetPropInt(object obj, string name, int fallback) => (GetPropObj(obj, name) as int?) ?? fallback;
    private static float GetPropFloat(object obj, string name, float fallback) => (GetPropObj(obj, name) as float?) ?? fallback;
    private static bool GetPropBool(object obj, string name, bool fallback) => (GetPropObj(obj, name) as bool?) ?? fallback;
    private static void SetProp(object obj, string name, object? value) => obj.GetType().GetProperty(name, AllFlags)?.SetValue(obj, value);
}
