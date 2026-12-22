using System.Reflection;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Unified Harmony interception &amp; Host/Client execution for:
/// - Item 34: Generic rename &amp; naming dialogs (Dialog_Rename&lt;T&gt;, Dialog_NamePawn,
///            Dialog_NamePlayerFaction, Dialog_NamePlayerSettlement, Dialog_NamePlayerGravship)
/// - Item 35: Animals/Wildlife table columns (Master, FollowDrafted, FollowFieldwork,
///            Slaughter/Release/Hunt/Tame designations) and CompAutoCut flag/immediate cut.
/// Consolidated onto <see cref="UniversalActionRelay"/>, <see cref="UniversalConfigDialogRelay"/>,
/// and <see cref="UniversalFilterRelay"/> (pen/autocut filters handled universally by ThingFilterUI).
/// </summary>
public static class RenameAndAnimalSync
{
    private static readonly FieldInfo? NamePawn_PawnField =
        typeof(Dialog_NamePawn).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private sealed record NamePawnOpenSnapshot(
        Name? InitialName,
        string InitialTitle,
        int InitialBabyNamingDeadline);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, NamePawnOpenSnapshot> NamePawnSnapshots = new();
    private static readonly FieldInfo? NameGravship_EngineField =
        typeof(Dialog_NamePlayerGravship).GetField("engine", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CreateStorageGroup_BuildingField =
        typeof(Dialog_RenameBuildingStorage_CreateNew).GetField("building", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? Plan_IdField =
        typeof(Plan).GetField("ID", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? Plan_ColorSetterMethod =
        typeof(Plan).GetProperty(nameof(Plan.Color), BindingFlags.Instance | BindingFlags.Public)?.GetSetMethod(nonPublic: true);
    private static readonly PropertyInfo? ColumnDesignator_TypeProp =
        typeof(PawnColumnWorker_Designator).GetProperty("DesignationType", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 34: Generic Rename & Naming Dialogs ----
        UniversalConfigDialogRelay.EnsurePatched(harmony);
        UniversalConfigDialogRelay.RegisterCloseHandler("RenameAndNamePawn", HandleRenameDialogClose);

        UniversalActionRelay.Register(
            typeof(NamePlayerFactionDialogUtility),
            nameof(NamePlayerFactionDialogUtility.Named),
            new[] { typeof(string) },
            RelayMode.HostAndBroadcast);

        UniversalActionRelay.Register(
            typeof(NamePlayerSettlementDialogUtility),
            nameof(NamePlayerSettlementDialogUtility.Named),
            new[] { typeof(Settlement), typeof(string) },
            RelayMode.HostAndBroadcast);

        var nameGravship = AccessTools.DeclaredMethod(typeof(Dialog_NamePlayerGravship), "Named", new[] { typeof(string) });
        if (nameGravship != null)
        {
            harmony.Patch(
                nameGravship,
                prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(NamePlayerGravship_Prefix)),
                postfix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(NamePlayerGravship_Postfix)));
        }

        var createStorageGroup = AccessTools.DeclaredMethod(typeof(Dialog_RenameBuildingStorage_CreateNew), "OnRenamed", new[] { typeof(string) });
        if (createStorageGroup != null)
        {
            harmony.Patch(
                createStorageGroup,
                prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(CreateStorageGroup_OnRenamed_Prefix)),
                postfix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(CreateStorageGroup_OnRenamed_Postfix)));
        }

        // ---- Item 35: Animals & Wildlife Table Columns ----
        // Master via UniversalActionRelay; FollowDrafted/FollowFieldwork via UniversalPawnTableSync.
        var setMaster = AccessTools.PropertySetter(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.Master));
        if (setMaster != null)
            UniversalActionRelay.Register(setMaster, RelayMode.HostAndBroadcast);

        var desConfirmed = AccessTools.DeclaredMethod(typeof(PawnColumnWorker_Designator), "DesignationConfirmed", new[] { typeof(Pawn) });
        if (desConfirmed != null)
            harmony.Patch(desConfirmed, prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(ColumnDesignator_Confirmed_Prefix)));

        var desSetValue = AccessTools.DeclaredMethod(typeof(PawnColumnWorker_Designator), "SetValue", new[] { typeof(Pawn), typeof(bool), typeof(PawnTable) });
        if (desSetValue != null)
            harmony.Patch(desSetValue, prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(ColumnDesignator_SetValue_Prefix)));

        // ---- Item 35: AutoCut Immediate Trigger (autoCut flags/filters covered by GenericITabCompSync & UniversalFilterRelay) ----
        UniversalActionRelay.Register(
            typeof(CompAutoCut),
            nameof(CompAutoCut.DesignatePlantsToCut),
            Type.EmptyTypes,
            RelayMode.HostOnly);

        // ---- RimWorld 1.7 Plan gizmo mutations (Delete / Hidden / Change Color) ----
        var planDelete = AccessTools.DeclaredMethod(typeof(Plan), nameof(Plan.Delete), new[] { typeof(bool) });
        if (planDelete != null)
        {
            harmony.Patch(
                planDelete,
                prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_Delete_Prefix)),
                postfix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_Mutated_HostPostfix)));
        }

        var planSetHidden = AccessTools.PropertySetter(typeof(Plan), nameof(Plan.Hidden));
        if (planSetHidden != null)
        {
            harmony.Patch(
                planSetHidden,
                prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_SetHidden_Prefix)),
                postfix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_Mutated_HostPostfix)));
        }

        if (Plan_ColorSetterMethod != null)
        {
            harmony.Patch(
                Plan_ColorSetterMethod,
                prefix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_SetColor_Prefix)),
                postfix: new HarmonyMethod(typeof(RenameAndAnimalSync), nameof(Plan_Mutated_HostPostfix)));
        }
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.RenameTarget:
                return ApplyRenameTarget(act);

            case ColonyStateActionKind.RenamePawn:
                return ApplyRenamePawn(act);

            case ColonyStateActionKind.PawnDesignationToggle:
                return ApplyPawnDesignationToggle(act);

            default:
                return false;
        }
    }

    // ==================== Item 34: Rename & Naming ====================

    internal static void CaptureNamePawnSnapshot(Window? window)
    {
        if (window is not Dialog_NamePawn namePawnDlg || NamePawn_PawnField?.GetValue(namePawnDlg) is not Pawn pawn)
            return;
        NamePawnSnapshots.Remove(window);
        NamePawnSnapshots.Add(window, new NamePawnOpenSnapshot(
            pawn.Name,
            pawn.story?.Title ?? string.Empty,
            pawn.babyNamingDeadline));
    }

    internal static bool HandleRenameDialogClose(Window window, bool isClient)
    {
        if (TryExtractDialogRename(window, out var renaming, out var curName) &&
            renaming != null && !string.IsNullOrEmpty(curName) &&
            string.Equals(renaming.RenamableLabel, curName, StringComparison.Ordinal))
        {
            if (TryDescribeRenameable(renaming, out int mapId, out int targetId, out int intParam, out string kindTag))
            {
                UniversalConfigDialogRelay.EmitStateAction(isClient, mapId, ColonyStateActionKind.RenameTarget, targetId, intParam, kindTag, curName);
            }
            return true;
        }

        if (window is Dialog_NamePawn namePawnDlg && NamePawn_PawnField?.GetValue(namePawnDlg) is Pawn pawn && pawn.Name != null)
        {
            string title = pawn.story?.Title ?? string.Empty;
            bool babyNamingCleared = false;
            if (NamePawnSnapshots.TryGetValue(window, out var snap))
            {
                NamePawnSnapshots.Remove(window);
                bool nameUnchanged = Equals(snap.InitialName, pawn.Name);
                bool titleUnchanged = string.Equals(snap.InitialTitle, title, StringComparison.Ordinal);
                babyNamingCleared = snap.InitialBabyNamingDeadline != -1 && pawn.babyNamingDeadline == -1;
                if (nameUnchanged && titleUnchanged && !babyNamingCleared)
                    return true;
            }
            else if (pawn.babyNamingDeadline == -1)
            {
                // Fallback if dialog snapshot was unavailable: check whether accept cleared baby naming only below.
            }

            int mapId = pawn.MapHeld?.uniqueID ?? -1;
            string kindTag;
            string payload;
            if (pawn.Name is NameTriple nt)
            {
                kindTag = "Triple";
                payload = $"{nt.First}\n{nt.Nick}\n{nt.Last}\n{title}";
            }
            else if (pawn.Name is NameSingle ns)
            {
                kindTag = ns.Numerical ? "SingleNum" : "Single";
                payload = $"{ns.Name}\n{title}";
            }
            else
            {
                return true;
            }
            UniversalConfigDialogRelay.EmitStateAction(
                isClient,
                mapId,
                ColonyStateActionKind.RenamePawn,
                pawn.thingIDNumber,
                babyNamingCleared ? 1 : 0,
                kindTag,
                payload);
            return true;
        }

        return false;
    }

    private static bool NamePlayerGravship_Prefix(Dialog_NamePlayerGravship __instance, string s)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (NameGravship_EngineField?.GetValue(__instance) is not Building_GravEngine engine || string.IsNullOrEmpty(s)) return false;
        ColonyStateSync.SendClientStateAction(engine.MapHeld?.uniqueID ?? -1, ColonyStateActionKind.RenameTarget, engine.thingIDNumber, 0, "GravEngine", s);
        return false;
    }

    private static void NamePlayerGravship_Postfix(Dialog_NamePlayerGravship __instance, string s)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        if (NameGravship_EngineField?.GetValue(__instance) is not Building_GravEngine engine || string.IsNullOrEmpty(s)) return;
        ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch, engine.MapHeld?.uniqueID ?? -1, 0, ColonyStateActionKind.RenameTarget, engine.thingIDNumber, 0, "GravEngine", s));
    }

    private static bool CreateStorageGroup_OnRenamed_Prefix(Dialog_RenameBuildingStorage_CreateNew __instance, string name)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (CreateStorageGroup_BuildingField?.GetValue(__instance) is not IStorageGroupMember member ||
            member is not Thing buildingThing || buildingThing.Map == null || string.IsNullOrEmpty(name))
            return false;

        ColonyStateSync.SendClientStateAction(
            buildingThing.Map.uniqueID,
            ColonyStateActionKind.RenameTarget,
            buildingThing.thingIDNumber,
            0,
            "StorageGroupCreateNew",
            name);
        return false;
    }

    private static void CreateStorageGroup_OnRenamed_Postfix(Dialog_RenameBuildingStorage_CreateNew __instance)
    {
        if (!ColonyStateSync.CanBroadcastFromHost) return;
        if (CreateStorageGroup_BuildingField?.GetValue(__instance) is IStorageGroupMember member && member.Map != null)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(member.Map, MapSubstateKind.StorageGroups);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static bool ApplyRenameTarget(in ColonyStateActionPayload act)
    {
        string newName = act.XmlPayload;
        if (string.IsNullOrEmpty(newName)) return false;

        switch (act.DefName)
        {
            case "GravEngine":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, act.TargetId) is not Building_GravEngine eng) return false;
                eng.RenamableLabel = newName;
                eng.nameHidden = false;
                return true;
            }

            case "Thing":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, act.TargetId) is not IRenameable r) return false;
                r.RenamableLabel = newName;
                return true;
            }

            case "ThingComp":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, act.TargetId) is not ThingWithComps twc) return false;
                var comps = twc.AllComps;
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is IRenameable r)
                    {
                        r.RenamableLabel = newName;
                        return true;
                    }
                }
                return false;
            }

            case "Zone":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                var zones = map?.zoneManager?.AllZones;
                if (zones == null) return false;
                for (int i = 0; i < zones.Count; i++)
                {
                    if (zones[i].ID == act.TargetId && zones[i] is IRenameable r)
                    {
                        r.RenamableLabel = newName;
                        return true;
                    }
                }
                return false;
            }

            case "Area":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                var areas = map?.areaManager?.AllAreas;
                if (areas == null) return false;
                for (int i = 0; i < areas.Count; i++)
                {
                    if (areas[i].ID == act.TargetId && areas[i] is IRenameable r)
                    {
                        r.RenamableLabel = newName;
                        return true;
                    }
                }
                return false;
            }

            case "StorageGroup":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                var groups = map?.storageGroups?.StorageGroupsForReading;
                if (groups == null) return false;
                for (int i = 0; i < groups.Count; i++)
                {
                    if (groups[i] != null && groups[i].loadID == act.TargetId)
                    {
                        groups[i].RenamableLabel = newName;
                        if (RimCoopSession.IsHost)
                        {
                            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map!, MapSubstateKind.StorageGroups);
                            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                        }
                        return true;
                    }
                }
                return false;
            }

            case "StorageGroupCreateNew":
            {
                if (!RimCoopSession.IsHost) return false;
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map?.storageGroups == null) return false;
                if (ColonyStateSync.FindThingOnMap(map, act.TargetId) is not IStorageGroupMember member) return false;
                var group = map.storageGroups.NewGroup();
                group.RenamableLabel = newName;
                group.InitFrom(member);
                member.SetStorageGroup(group);
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.StorageGroups);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                return true;
            }

            case "Plan":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                var plans = map?.planManager?.AllPlans;
                if (plans == null || Plan_IdField == null) return false;
                for (int i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    if (p != null && Plan_IdField.GetValue(p) is int pid && pid == act.TargetId)
                    {
                        p.RenamableLabel = newName;
                        if (RimCoopSession.IsHost)
                        {
                            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map!, MapSubstateKind.Plans);
                            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                        }
                        return true;
                    }
                }
                return false;
            }

            case "WorldObject":
            {
                if (FindWorldObject(act.TargetId) is not IRenameable r) return false;
                r.RenamableLabel = newName;
                return true;
            }

            case "Bill":
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map == null || ColonyStateSync.FindThingOnMap(map, act.TargetId) is not IBillGiver giver) return false;
                var bills = giver.BillStack?.Bills;
                if (bills == null || act.IntParam < 0 || act.IntParam >= bills.Count) return false;
                if (bills[act.IntParam] is IRenameable r)
                {
                    r.RenamableLabel = newName;
                    return true;
                }
                return false;
            }

            case "ApparelPolicy":
            case "FoodPolicy":
            case "DrugPolicy":
            case "ReadingPolicy":
            {
                var pol = FindPolicy(act.DefName, act.TargetId);
                if (pol is not IRenameable r) return false;
                r.RenamableLabel = newName;
                return true;
            }

            default:
                return false;
        }
    }

    internal static bool ApplyRenamePawn(in ColonyStateActionPayload act)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        if (pawn == null) return false;
        var parts = act.XmlPayload.Split('\n');
        if (act.DefName == "Triple" && parts.Length >= 3)
        {
            pawn.Name = new NameTriple(parts[0], parts[1], parts[2]);
            if (parts.Length >= 4 && pawn.story != null)
                pawn.story.Title = string.IsNullOrEmpty(parts[3]) ? null : parts[3];
            if (act.IntParam == 1)
                pawn.babyNamingDeadline = -1;
            return true;
        }
        if ((act.DefName == "Single" || act.DefName == "SingleNum") && parts.Length >= 1)
        {
            pawn.Name = new NameSingle(parts[0], act.DefName == "SingleNum");
            if (parts.Length >= 2 && pawn.story != null)
                pawn.story.Title = string.IsNullOrEmpty(parts[1]) ? null : parts[1];
            if (act.IntParam == 1)
                pawn.babyNamingDeadline = -1;
            return true;
        }
        return false;
    }

    // ==================== Item 35: Animals & Wildlife Designations ====================

    private static bool ColumnDesignator_Confirmed_Prefix(PawnColumnWorker_Designator __instance, Pawn? pawn)
    {
        return InterceptColumnDesignation(__instance, pawn, add: true);
    }

    private static bool ColumnDesignator_SetValue_Prefix(PawnColumnWorker_Designator __instance, Pawn? pawn, bool value)
    {
        if (value) return true; // Add path goes through DesignationConfirmed (including confirm dialogs)
        return InterceptColumnDesignation(__instance, pawn, add: false);
    }

    private static bool InterceptColumnDesignation(PawnColumnWorker_Designator worker, Pawn? pawn, bool add)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (pawn?.MapHeld == null) return false;
        var desType = ColumnDesignator_TypeProp?.GetValue(worker) as DesignationDef;
        if (desType == null) return false;
        ColonyStateSync.SendClientStateAction(pawn.MapHeld.uniqueID, ColonyStateActionKind.PawnDesignationToggle,
            pawn.thingIDNumber, add ? 1 : 0, desType.defName, string.Empty);
        return false;
    }

    private static bool ApplyPawnDesignationToggle(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        var desDef = DefDatabase<DesignationDef>.GetNamedSilentFail(act.DefName);
        if (map == null || pawn == null || desDef == null) return false;

        if (act.IntParam != 0)
        {
            if (map.designationManager.DesignationOn(pawn, desDef) == null)
                map.designationManager.AddDesignation(new Designation(pawn, desDef));
            if (desDef == DesignationDefOf.Hunt)
                map.designationManager.TryRemoveDesignationOn(pawn, DesignationDefOf.Tame);
            else if (desDef == DesignationDefOf.Tame)
                map.designationManager.TryRemoveDesignationOn(pawn, DesignationDefOf.Hunt);
        }
        else
        {
            map.designationManager.TryRemoveDesignationOn(pawn, desDef);
        }
        return true;
    }

    // ==================== Helpers ====================

    private static bool TryExtractDialogRename(Window window, out IRenameable? renaming, out string curName)
    {
        renaming = null;
        curName = string.Empty;
        var t = window.GetType();
        while (t != null && t != typeof(object))
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dialog_Rename<>))
            {
                var rField = t.GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic);
                var cField = t.GetField("curName", BindingFlags.Instance | BindingFlags.NonPublic);
                renaming = rField?.GetValue(window) as IRenameable;
                curName = cField?.GetValue(window) as string ?? string.Empty;
                return renaming != null;
            }
            t = t.BaseType;
        }
        return false;
    }

    private static bool TryDescribeRenameable(IRenameable obj, out int mapId, out int targetId, out int intParam, out string kindTag)
    {
        mapId = -1;
        targetId = 0;
        intParam = 0;
        kindTag = string.Empty;

        switch (obj)
        {
            case Thing thing:
                mapId = thing.MapHeld?.uniqueID ?? -1;
                targetId = thing.thingIDNumber;
                kindTag = "Thing";
                return true;
            case ThingComp comp when comp.parent != null:
                mapId = comp.parent.MapHeld?.uniqueID ?? -1;
                targetId = comp.parent.thingIDNumber;
                kindTag = "ThingComp";
                return true;
            case Zone zone:
                mapId = zone.Map?.uniqueID ?? -1;
                targetId = zone.ID;
                kindTag = "Zone";
                return true;
            case Area area:
                mapId = area.Map?.uniqueID ?? -1;
                targetId = area.ID;
                kindTag = "Area";
                return true;
            case StorageGroup storageGroup:
                mapId = storageGroup.Map?.uniqueID ?? -1;
                targetId = storageGroup.loadID;
                kindTag = "StorageGroup";
                return true;
            case Plan plan when Plan_IdField?.GetValue(plan) is int planId && planId >= 0:
                mapId = plan.Map?.uniqueID ?? -1;
                targetId = planId;
                kindTag = "Plan";
                return true;
            case WorldObject wo:
                targetId = wo.ID;
                kindTag = "WorldObject";
                return true;
            case Bill bill when bill.billStack?.billGiver is Thing giverThing:
                int idx = bill.billStack.IndexOf(bill);
                if (idx < 0) return false;
                mapId = giverThing.MapHeld?.uniqueID ?? -1;
                targetId = giverThing.thingIDNumber;
                intParam = idx;
                kindTag = "Bill";
                return true;
            case Policy policy:
                targetId = policy.id;
                kindTag = policy.GetType().Name;
                return true;
            default:
                return false;
        }
    }

    private static WorldObject? FindWorldObject(int worldObjId)
    {
        var all = Find.WorldObjects?.AllWorldObjects;
        if (all == null) return null;
        for (int i = 0; i < all.Count; i++)
            if (all[i].ID == worldObjId) return all[i];
        return null;
    }

    private static Policy? FindPolicy(string policyTypeName, int id)
    {
        var game = Current.Game;
        if (game == null) return null;
        return policyTypeName switch
        {
            nameof(ApparelPolicy) => game.outfitDatabase?.AllOutfits?.Find(p => p.id == id),
            nameof(FoodPolicy) => game.foodRestrictionDatabase?.AllFoodRestrictions?.Find(p => p.id == id),
            nameof(DrugPolicy) => game.drugPolicyDatabase?.AllPolicies?.Find(p => p.id == id),
            nameof(ReadingPolicy) => game.readingPolicyDatabase?.AllReadingPolicies?.Find(p => p.id == id),
            _ => null
        };
    }

    // ==================== RimWorld 1.7 Plan Gizmos Sync ====================

    private static bool TryGetPlanIdentity(Plan? plan, out int mapId, out int planId)
    {
        mapId = -1;
        planId = -1;
        if (plan?.planManager?.map == null || Plan_IdField == null) return false;
        if (Plan_IdField.GetValue(plan) is not int pid || pid < 0) return false;
        mapId = plan.planManager.map.uniqueID;
        planId = pid;
        return true;
    }

    private static bool Plan_Delete_Prefix(Plan __instance, bool playSound)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (!TryGetPlanIdentity(__instance, out int mapId, out int planId)) return false;
        ExecutePlanActionOnHost(mapId, planId, action: 0, intParam: playSound ? 1 : 0, colorDefName: string.Empty);
        return false;
    }

    private static bool Plan_SetHidden_Prefix(Plan __instance, bool value)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (!TryGetPlanIdentity(__instance, out int mapId, out int planId)) return false;
        ExecutePlanActionOnHost(mapId, planId, action: 1, intParam: value ? 1 : 0, colorDefName: string.Empty);
        return false;
    }

    private static bool Plan_SetColor_Prefix(Plan __instance, ColorDef? value)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (value == null || !TryGetPlanIdentity(__instance, out int mapId, out int planId)) return false;
        ExecutePlanActionOnHost(mapId, planId, action: 2, intParam: 0, colorDefName: value.defName ?? string.Empty);
        return false;
    }

    private static void Plan_Mutated_HostPostfix(Plan __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        var map = __instance?.planManager?.map;
        if (map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Plans);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecutePlanActionOnHost(int mapId, int planId, int action, int intParam, string? colorDefName)
    {
        var map = ColonyStateSync.FindMap(mapId);
        var plans = map?.planManager?.AllPlans;
        if (map == null || plans == null || Plan_IdField == null) return;

        Plan? target = null;
        for (int i = 0; i < plans.Count; i++)
        {
            var p = plans[i];
            if (p != null && Plan_IdField.GetValue(p) is int pid && pid == planId)
            {
                target = p;
                break;
            }
        }
        if (target == null) return;

        switch (action)
        {
            case 0:
                target.Delete(playSound: false);
                break;
            case 1:
                target.Hidden = intParam != 0;
                break;
            case 2:
                var col = string.IsNullOrEmpty(colorDefName) ? null : DefDatabase<ColorDef>.GetNamedSilentFail(colorDefName);
                if (col == null || Plan_ColorSetterMethod == null) return;
                Plan_ColorSetterMethod.Invoke(target, new object[] { col });
                target.CheckContiguous();
                break;
            default:
                return;
        }

        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Plans);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }
}
