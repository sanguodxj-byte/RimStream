using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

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
    private static readonly FieldInfo? NameGravship_EngineField =
        typeof(Dialog_NamePlayerGravship).GetField("engine", BindingFlags.Instance | BindingFlags.NonPublic);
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

    private static bool HandleRenameDialogClose(Window window, bool isClient)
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
            int mapId = pawn.MapHeld?.uniqueID ?? -1;
            string kindTag;
            string payload;
            string title = pawn.story?.Title ?? string.Empty;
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
            UniversalConfigDialogRelay.EmitStateAction(isClient, mapId, ColonyStateActionKind.RenamePawn, pawn.thingIDNumber, 0, kindTag, payload);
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
            RimStreamSession.HostEpoch, engine.MapHeld?.uniqueID ?? -1, 0, ColonyStateActionKind.RenameTarget, engine.thingIDNumber, 0, "GravEngine", s));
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

    private static bool ApplyRenamePawn(in ColonyStateActionPayload act)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        if (pawn == null) return false;
        var parts = act.XmlPayload.Split('\n');
        if (act.DefName == "Triple" && parts.Length >= 3)
        {
            pawn.Name = new NameTriple(parts[0], parts[1], parts[2]);
            if (parts.Length >= 4 && pawn.story != null)
                pawn.story.Title = string.IsNullOrEmpty(parts[3]) ? null : parts[3];
            return true;
        }
        if ((act.DefName == "Single" || act.DefName == "SingleNum") && parts.Length >= 1)
        {
            pawn.Name = new NameSingle(parts[0], act.DefName == "SingleNum");
            if (parts.Length >= 2 && pawn.story != null)
                pawn.story.Title = string.IsNullOrEmpty(parts[1]) ? null : parts[1];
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
}
