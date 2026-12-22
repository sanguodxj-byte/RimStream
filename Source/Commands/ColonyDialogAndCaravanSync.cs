using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

/// <summary>
/// Unified Harmony interception &amp; Host/Client execution for:
/// - Item 25: Deep colony management dialogs &amp; tabs (CompAssignableToPawn, Pawn_TrainingTracker,
///            ITab_Pawn_Gear drop/ingest, Dialog_AutoSlaughter, Dialog_Manage*Policies)
/// - Item 26: Caravan formation, reformation &amp; splitting (Dialog_FormCaravan, Dialog_SplitCaravan)
/// Consolidated onto <see cref="UniversalActionRelay"/>, <see cref="UniversalConfigDialogRelay"/>,
/// and <see cref="UniversalTransferableRelay"/>.
/// </summary>
public static class ColonyDialogAndCaravanSync
{
    private static readonly FieldInfo? AutoSlaughter_MapField =
        typeof(Dialog_AutoSlaughter).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ManageAreas_MapField =
        typeof(Dialog_ManageAreas).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? AreaColorPicker_AreaField =
        typeof(Dialog_AllowedAreaColorPicker).GetField("area", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? AreaDrawer_Field =
        typeof(Area).GetField("drawer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? ITab_SelPawnForGearProp =
        typeof(ITab_Pawn_Gear).GetProperty("SelPawnForGear", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? FormCaravan_MapField =
        typeof(Dialog_FormCaravan).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormCaravan_ReformField =
        typeof(Dialog_FormCaravan).GetField("reform", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormCaravan_StartingTileField =
        typeof(Dialog_FormCaravan).GetField("startingTile", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormCaravan_DestTileField =
        typeof(Dialog_FormCaravan).GetField("destinationTile", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormCaravan_DesignatedMeetingPointField =
        typeof(Dialog_FormCaravan).GetField("designatedMeetingPoint", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? FormCaravan_CheckForErrorsMethod =
        typeof(Dialog_FormCaravan).GetMethod("CheckForErrors", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(List<Pawn>) }, null);
    private static readonly MethodInfo? FormCaravan_TryFindExitSpotMethod =
        typeof(Dialog_FormCaravan).GetMethod("TryFindExitSpot", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(List<Pawn>), typeof(bool), typeof(IntVec3).MakeByRefType() }, null);
    private static readonly MethodInfo? FormCaravan_TryFindRandomPackingSpotMethod =
        typeof(Dialog_FormCaravan).GetMethod("TryFindRandomPackingSpot", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(IntVec3), typeof(IntVec3).MakeByRefType() }, null);

    private static readonly FieldInfo? SplitCaravan_CaravanField =
        typeof(Dialog_SplitCaravan).GetField("caravan", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SplitCaravan_TransferablesField =
        typeof(Dialog_SplitCaravan).GetField("transferables", BindingFlags.Instance | BindingFlags.NonPublic);
    internal static readonly MethodInfo? SplitCaravan_CheckForErrorsMethod =
        typeof(Dialog_SplitCaravan).GetMethod("CheckForErrors", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(List<Pawn>) }, null);

    private static readonly FieldInfo? CaravanGear_DraggedItemField =
        typeof(WITab_Caravan_Gear).GetField("draggedItem", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanGear_DroppedDraggedItemField =
        typeof(WITab_Caravan_Gear).GetField("droppedDraggedItem", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? Slider_ConfirmActionField =
        typeof(Dialog_Slider).GetField("confirmAction", BindingFlags.Instance | BindingFlags.NonPublic);

    [ThreadStatic] private static bool _inHostCaravanMutationPrompt;
    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 25: Building Ownership (via UniversalActionRelay across CompAssignableToPawn + all subclasses) ----
        foreach (var t in GenTypes.AllSubclassesNonAbstract(typeof(CompAssignableToPawn)).Prepend(typeof(CompAssignableToPawn)))
        {
            var mAssign = AccessTools.DeclaredMethod(t, nameof(CompAssignableToPawn.TryAssignPawn), new[] { typeof(Pawn) });
            if (mAssign != null)
                UniversalActionRelay.Register(mAssign, RelayMode.HostAndBroadcast);

            var mUnassign = AccessTools.DeclaredMethod(t, nameof(CompAssignableToPawn.TryUnassignPawn), new[] { typeof(Pawn), typeof(bool), typeof(bool) });
            if (mUnassign != null)
                UniversalActionRelay.Register(mUnassign, RelayMode.HostAndBroadcast);
        }

        // ---- Item 25: Animal Training (via UniversalActionRelay) ----
        UniversalActionRelay.Register(
            typeof(Pawn_TrainingTracker),
            nameof(Pawn_TrainingTracker.SetWantedRecursive),
            new[] { typeof(TrainableDef), typeof(bool) },
            RelayMode.HostAndBroadcast);

        // ---- Item 25: Gear / Inventory Tab Drop & Universal RimWorld 1.7 IngestFromInventoryNow ----
        var gearDrop = AccessTools.DeclaredMethod(typeof(ITab_Pawn_Gear), "InterfaceDrop", new[] { typeof(Thing) });
        if (gearDrop != null)
            harmony.Patch(gearDrop, prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(Gear_InterfaceDrop_Prefix)));

        var ingestFromInv = AccessTools.DeclaredMethod(
            typeof(FoodUtility),
            nameof(FoodUtility.IngestFromInventoryNow),
            new[] { typeof(Pawn), typeof(Thing) });
        if (ingestFromInv != null)
            harmony.Patch(ingestFromInv, prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(FoodUtility_IngestFromInventoryNow_Prefix)));

        // ---- Item 25: Dialog Close Sync (via UniversalConfigDialogRelay) ----
        UniversalConfigDialogRelay.EnsurePatched(harmony);
        UniversalConfigDialogRelay.RegisterExposable<Dialog_AutoSlaughter>("AutoSlaughter", dlg =>
        {
            var map = AutoSlaughter_MapField?.GetValue(dlg) as Map ?? Current.Game?.CurrentMap;
            return (map?.uniqueID ?? -1, map?.autoSlaughterManager, ColonyStateActionKind.AutoSlaughterScribe, string.Empty);
        });
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ManageApparelPolicies>("PolicyApparel",
            _ => (-1, Current.Game?.outfitDatabase, ColonyStateActionKind.PolicyDatabaseScribe, "apparel"));
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ManageFoodPolicies>("PolicyFood",
            _ => (-1, Current.Game?.foodRestrictionDatabase, ColonyStateActionKind.PolicyDatabaseScribe, "food"));
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ManageDrugPolicies>("PolicyDrug",
            _ => (-1, Current.Game?.drugPolicyDatabase, ColonyStateActionKind.PolicyDatabaseScribe, "drug"));
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ManageReadingPolicies>("PolicyReading",
            _ => (-1, Current.Game?.readingPolicyDatabase, ColonyStateActionKind.PolicyDatabaseScribe, "reading"));
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ManageAreas>("ManageAreas", dlg =>
        {
            var map = ManageAreas_MapField?.GetValue(dlg) as Map ?? Current.Game?.CurrentMap;
            return (map?.uniqueID ?? -1, map?.areaManager, ColonyStateActionKind.AreaManagerScribe, string.Empty);
        });
        UniversalConfigDialogRelay.RegisterExposable<Dialog_AllowedAreaColorPicker>("AreaColorPicker", dlg =>
        {
            var area = AreaColorPicker_AreaField?.GetValue(dlg) as Area;
            var map = area?.Map ?? Current.Game?.CurrentMap;
            return (map?.uniqueID ?? -1, map?.areaManager, ColonyStateActionKind.AreaManagerScribe, string.Empty);
        });
        UniversalConfigDialogRelay.RegisterExposable<Dialog_ReformIdeo>("ReformIdeo",
            _ => (-1, Find.IdeoManager, ColonyStateActionKind.IdeoManagerScribe, string.Empty));
        UniversalConfigDialogRelay.RegisterExposable<Dialog_StyleSelection>("StyleSelection",
            _ => (-1, Find.IdeoManager, ColonyStateActionKind.IdeoManagerScribe, string.Empty));

        // ---- Item 26: Caravan Form / Reform / Split ----
        var formSend = AccessTools.DeclaredMethod(typeof(Dialog_FormCaravan), "TryFormAndSendCaravan");
        if (formSend != null)
            harmony.Patch(formSend, prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(Dialog_FormCaravan_Send_Prefix)));

        var formReform = AccessTools.DeclaredMethod(typeof(Dialog_FormCaravan), "TryReformCaravan");
        if (formReform != null)
            harmony.Patch(formReform, prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(Dialog_FormCaravan_Reform_Prefix)));

        var formDebugInstant = AccessTools.DeclaredMethod(typeof(Dialog_FormCaravan), "DebugTryFormCaravanInstantly");
        if (formDebugInstant != null)
        {
            harmony.Patch(
                formDebugInstant,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(Dialog_FormCaravan_DebugSendInstantly_Prefix))
                {
                    priority = Priority.First
                });
        }

        var splitCaravan = AccessTools.DeclaredMethod(typeof(Dialog_SplitCaravan), "TrySplitCaravan");
        if (splitCaravan != null)
            harmony.Patch(splitCaravan, prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(Dialog_SplitCaravan_Prefix)));

        // ---- Item 26b: Caravan Gear Tab Drag-Equip/Unequip & Caravan Item Abandonment ----
        var caravanGearMoveInv = AccessTools.DeclaredMethod(typeof(WITab_Caravan_Gear), "MoveDraggedItemToInventory");
        if (caravanGearMoveInv != null)
        {
            harmony.Patch(
                caravanGearMoveInv,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanGear_MoveDraggedItemToInventory_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanGear_Mutated_HostPostfix)));
        }

        var caravanGearTryEquip = AccessTools.DeclaredMethod(typeof(WITab_Caravan_Gear), "TryEquipDraggedItem", new[] { typeof(Pawn) });
        if (caravanGearTryEquip != null)
        {
            harmony.Patch(
                caravanGearTryEquip,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanGear_TryEquipDraggedItem_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanGear_Mutated_HostPostfix)),
                finalizer: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(HostCaravanPrompt_Finalizer)));
        }

        var abandonThing = AccessTools.DeclaredMethod(typeof(CaravanAbandonOrBanishUtility), nameof(CaravanAbandonOrBanishUtility.TryAbandonOrBanishViaInterface), new[] { typeof(Thing), typeof(Caravan) });
        if (abandonThing != null)
        {
            harmony.Patch(
                abandonThing,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanAbandon_Thing_Prefix)),
                finalizer: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(HostCaravanPrompt_Finalizer)));
        }

        var abandonTransferable = AccessTools.DeclaredMethod(typeof(CaravanAbandonOrBanishUtility), nameof(CaravanAbandonOrBanishUtility.TryAbandonOrBanishViaInterface), new[] { typeof(TransferableImmutable), typeof(Caravan) });
        if (abandonTransferable != null)
        {
            harmony.Patch(
                abandonTransferable,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanAbandon_Transferable_Prefix)),
                finalizer: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(HostCaravanPrompt_Finalizer)));
        }

        var abandonSpecificThing = AccessTools.DeclaredMethod(typeof(CaravanAbandonOrBanishUtility), nameof(CaravanAbandonOrBanishUtility.TryAbandonSpecificCountViaInterface), new[] { typeof(Thing), typeof(Caravan) });
        if (abandonSpecificThing != null)
        {
            harmony.Patch(
                abandonSpecificThing,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanAbandonSpecific_Thing_Prefix)),
                finalizer: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(HostCaravanPrompt_Finalizer)));
        }

        var abandonSpecificTransferable = AccessTools.DeclaredMethod(typeof(CaravanAbandonOrBanishUtility), nameof(CaravanAbandonOrBanishUtility.TryAbandonSpecificCountViaInterface), new[] { typeof(TransferableImmutable), typeof(Caravan) });
        if (abandonSpecificTransferable != null)
        {
            harmony.Patch(
                abandonSpecificTransferable,
                prefix: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(CaravanAbandonSpecific_Transferable_Prefix)),
                finalizer: new HarmonyMethod(typeof(ColonyDialogAndCaravanSync), nameof(HostCaravanPrompt_Finalizer)));
        }

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("ColonyDialogAndCaravanSync.HostCaravanPrompt", WindowStack_Add_HostCaravanPrompt_Postfix);
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.GearAction:
                return isHost && ApplyGearActionOnHost(act);

            case ColonyStateActionKind.AutoSlaughterScribe:
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map?.autoSlaughterManager == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(map.autoSlaughterManager, act.XmlPayload, map))
                    return false;
                map.autoSlaughterManager.Notify_ConfigChanged();
                UniversalConfigDialogRelay.RecordAppliedConfigHash(act.Kind, act.MapId, act.DefName, act.XmlPayload);
                return true;
            }

            case ColonyStateActionKind.PolicyDatabaseScribe:
            {
                IExposable? db = act.DefName switch
                {
                    "apparel" => Current.Game?.outfitDatabase,
                    "food" => Current.Game?.foodRestrictionDatabase,
                    "drug" => Current.Game?.drugPolicyDatabase,
                    "reading" => Current.Game?.readingPolicyDatabase,
                    _ => null
                };
                if (db == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(db, act.XmlPayload, null))
                    return false;
                ClientSyncApplier.ReconcilePawnPolicyReferences(act.DefName);
                UniversalConfigDialogRelay.RecordAppliedConfigHash(act.Kind, act.MapId, act.DefName, act.XmlPayload);
                return true;
            }

            case ColonyStateActionKind.AreaManagerScribe:
            {
                var map = ColonyStateSync.FindMap(act.MapId);
                if (map?.areaManager == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(map.areaManager, act.XmlPayload, map))
                    return false;
                var areas = map.areaManager.AllAreas;
                if (areas != null)
                {
                    for (int i = 0; i < areas.Count; i++)
                        (AreaDrawer_Field?.GetValue(areas[i]) as CellBoolDrawer)?.SetDirty();
                }
                ClientSyncApplier.ReconcilePawnAreaReferences(map);
                UniversalConfigDialogRelay.RecordAppliedConfigHash(act.Kind, act.MapId, act.DefName, act.XmlPayload);
                if (isHost)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Areas);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return true;
            }

            case ColonyStateActionKind.FormCaravan:
                return isHost && ApplyFormCaravanOnHost(act);

            case ColonyStateActionKind.SplitCaravan:
                return isHost && ApplySplitCaravanOnHost(act);

            default:
                return false;
        }
    }

    // ---- Item 25: Gear Tab Drop / Ingest ----

    private static bool Gear_InterfaceDrop_Prefix(ITab_Pawn_Gear __instance, Thing t)
    {
        return InterceptGearAction(__instance, t, "drop");
    }

    internal static bool FoodUtility_IngestFromInventoryNow_Prefix(Pawn pawn, Thing inv)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (pawn?.Map == null || inv == null) return false;
        ColonyStateSync.SendClientStateAction(
            pawn.Map.uniqueID,
            ColonyStateActionKind.GearAction,
            pawn.thingIDNumber,
            inv.thingIDNumber,
            "ingest");
        return false;
    }

    private static bool InterceptGearAction(ITab_Pawn_Gear instance, Thing t, string actionKind)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var pawn = ITab_SelPawnForGearProp?.GetValue(instance) as Pawn;
        if (pawn?.Map == null || t == null) return false;
        ColonyStateSync.SendClientStateAction(
            pawn.Map.uniqueID,
            ColonyStateActionKind.GearAction,
            pawn.thingIDNumber,
            t.thingIDNumber,
            actionKind);
        return false;
    }

    internal static bool CanApplyGearActionForPawn(Pawn? pawn)
    {
        if (pawn == null) return false;
        return pawn.Faction == Faction.OfPlayer ||
               pawn.IsColonistPlayerControlled ||
               pawn.IsColonyMechPlayerControlled ||
               pawn.IsPrisonerOfColony;
    }

    private static bool ApplyGearActionOnHost(in ColonyStateActionPayload act)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        if (pawn?.Map == null) return false;
        if (!CanApplyGearActionForPawn(pawn)) return false;

        Thing? found = FindThingInPawnPossession(pawn, act.IntParam);
        if (found == null) return false;

        if (act.DefName == "drop")
        {
            if (found is Apparel ap && pawn.apparel != null && pawn.apparel.WornApparel.Contains(ap))
            {
                if (!ColonyStateSync.CanPlayerOrderPawn(pawn)) return false;
                pawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.RemoveApparel, ap), JobTag.Misc);
            }
            else if (found is ThingWithComps eq && pawn.equipment != null && pawn.equipment.AllEquipmentListForReading.Contains(eq))
            {
                if (!ColonyStateSync.CanPlayerOrderPawn(pawn)) return false;
                pawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.DropEquipment, eq), JobTag.Misc);
            }
            else if (pawn.inventory?.innerContainer != null && pawn.inventory.innerContainer.Contains(found))
            {
                if (found.def?.destroyOnDrop == true) return false;
                pawn.inventory.innerContainer.TryDrop(found, pawn.PositionHeld, pawn.MapHeld, ThingPlaceMode.Near, out _);
            }
            else
            {
                return false;
            }
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        if (act.DefName == "ingest")
        {
            if (!ColonyStateSync.CanPlayerOrderPawn(pawn)) return false;
            FoodUtility.IngestFromInventoryNow(pawn, found);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        return false;
    }

    private static Thing? FindThingInPawnPossession(Pawn pawn, int thingId)
    {
        if (pawn.equipment != null)
        {
            foreach (var eq in pawn.equipment.AllEquipmentListForReading)
                if (eq.thingIDNumber == thingId) return eq;
        }
        if (pawn.apparel != null)
        {
            foreach (var ap in pawn.apparel.WornApparel)
                if (ap.thingIDNumber == thingId) return ap;
        }
        if (pawn.inventory?.innerContainer != null)
        {
            foreach (var inv in pawn.inventory.innerContainer)
                if (inv.thingIDNumber == thingId) return inv;
        }
        return null;
    }

    // ---- Item 26: Caravan Form / Reform / Split ----

    public static string PackVehicleFormationMeta(IntVec3 meetingPoint, IntVec3 exitSpot, string? seatsCsv)
    {
        int mpX = meetingPoint.IsValid ? meetingPoint.x : int.MinValue;
        int mpZ = meetingPoint.IsValid ? meetingPoint.z : int.MinValue;
        int exX = exitSpot.IsValid ? exitSpot.x : int.MinValue;
        int exZ = exitSpot.IsValid ? exitSpot.z : int.MinValue;
        return $"{mpX},{mpZ};{exX},{exZ}|{seatsCsv ?? string.Empty}";
    }

    public static bool TryUnpackVehicleFormationMeta(
        string? raw,
        out IntVec3 meetingPoint,
        out IntVec3 exitSpot,
        out List<(int PawnId, int VehicleId, string RoleKey)> seats)
    {
        meetingPoint = IntVec3.Invalid;
        exitSpot = IntVec3.Invalid;
        seats = new List<(int PawnId, int VehicleId, string RoleKey)>();
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        int pipe = raw.IndexOf('|');
        string coordsPart = pipe >= 0 ? raw.Substring(0, pipe) : raw;
        string seatsPart = pipe >= 0 && pipe + 1 < raw.Length ? raw.Substring(pipe + 1) : string.Empty;

        string[] coordPairs = coordsPart.Split(';');
        if (coordPairs.Length >= 1 && TryParseXZ(coordPairs[0], out var mp))
            meetingPoint = mp;
        if (coordPairs.Length >= 2 && TryParseXZ(coordPairs[1], out var ex))
            exitSpot = ex;

        if (!string.IsNullOrWhiteSpace(seatsPart))
        {
            string[] entries = seatsPart.Split(',', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string[] parts = entries[i].Split(':');
                if (parts.Length >= 3 &&
                    int.TryParse(parts[0], out int pawnId) &&
                    int.TryParse(parts[1], out int vehId) &&
                    !string.IsNullOrWhiteSpace(parts[2]))
                {
                    seats.Add((pawnId, vehId, parts[2]));
                }
            }
        }
        return true;

        static bool TryParseXZ(string token, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            int comma = token.IndexOf(',');
            if (comma <= 0) return false;
            if (!int.TryParse(token.Substring(0, comma), out int x) ||
                !int.TryParse(token.Substring(comma + 1), out int z))
            {
                return false;
            }
            if (x == int.MinValue || z == int.MinValue)
                return false;
            cell = new IntVec3(x, 0, z);
            return true;
        }
    }

    private static bool Dialog_FormCaravan_Send_Prefix(Dialog_FormCaravan __instance, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        return InterceptFormCaravan(__instance, mode: 0, ref __result);
    }

    private static bool Dialog_FormCaravan_Reform_Prefix(Dialog_FormCaravan __instance, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        return InterceptFormCaravan(__instance, mode: 1, ref __result);
    }

    private static bool Dialog_FormCaravan_DebugSendInstantly_Prefix(Dialog_FormCaravan __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance?.transferables == null) return true;

        ModCompatRelayBridge.NotifyRecacheClientVehicleFormation();
        bool hasAnyPawnOrVehicle = false;
        for (int i = 0; i < __instance.transferables.Count; i++)
        {
            var tr = __instance.transferables[i];
            if (tr != null && tr.CountToTransfer > 0 && tr.AnyThing is Pawn)
            {
                hasAnyPawnOrVehicle = true;
                break;
            }
        }
        if (!hasAnyPawnOrVehicle)
            return true;

        bool ignored = false;
        InterceptFormCaravan(__instance, mode: 2, ref ignored);
        return false;
    }

    internal static void InterceptFormCaravanFromModBridge(
        Dialog_FormCaravan? dlg,
        Map? fallbackMap,
        List<TransferableOneWay>? fallbackTransferables,
        PlanetTile startTile,
        PlanetTile destTile,
        int mode,
        IntVec3 meetingPoint,
        IntVec3 exitSpot)
    {
        var map = (dlg != null ? FormCaravan_MapField?.GetValue(dlg) as Map : null)
            ?? fallbackMap
            ?? Current.Game?.CurrentMap;
        var transferables = dlg?.transferables ?? fallbackTransferables;
        if (map == null || transferables == null)
            return;

        if (!startTile.Valid && dlg != null && FormCaravan_StartingTileField?.GetValue(dlg) is PlanetTile st)
            startTile = st;
        if (!destTile.Valid && dlg != null && FormCaravan_DestTileField?.GetValue(dlg) is PlanetTile dt)
            destTile = dt;

        string extraMeta = PackVehicleFormationMeta(
            meetingPoint,
            exitSpot,
            ModCompatRelayBridge.PackClientAssignedSeatsCsv());

        var sb = new StringBuilder(256);
        sb.Append(UniversalTransferableRelay.PackTilePair(startTile, destTile)).Append('|');
        UniversalTransferableRelay.AppendSelectedTransferables(sb, transferables);

        bool sent = !CoopPresenceManager.IsLocalSpectator && ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.FormCaravan,
            0,
            mode,
            extraMeta,
            sb.ToString());

        if (sent)
        {
            dlg?.Close();
        }
        else if (!CoopPresenceManager.IsLocalSpectator && LanguageDatabase.activeLanguage != null)
        {
            MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
        }
    }

    private static bool InterceptFormCaravan(Dialog_FormCaravan dlg, int mode, ref bool result)
    {
        var map = FormCaravan_MapField?.GetValue(dlg) as Map ?? Current.Game?.CurrentMap;
        var transferables = dlg.transferables;
        if (map == null || transferables == null) { result = false; return false; }

        var pawns = TransferableUtility.GetPawnsFromTransferables(transferables);
        if (mode is 0 or 1 && FormCaravan_CheckForErrorsMethod != null)
        {
            if (FormCaravan_CheckForErrorsMethod.Invoke(dlg, new object[] { pawns }) is false)
            {
                result = false;
                return false;
            }
        }

        var startTile = FormCaravan_StartingTileField?.GetValue(dlg) is PlanetTile st ? st : PlanetTile.Invalid;
        var destTile = FormCaravan_DestTileField?.GetValue(dlg) is PlanetTile dt ? dt : PlanetTile.Invalid;

        IntVec3 clientMeeting = IntVec3.Invalid;
        IntVec3 clientExit = IntVec3.Invalid;
        if (mode == 0 && pawns.Count > 0)
        {
            ResolveClientCaravanSpots(dlg, map, pawns, out clientExit, out clientMeeting);
        }

        string seatsCsv = ModCompatRelayBridge.PackClientAssignedSeatsCsv();
        string extraMeta = (string.IsNullOrEmpty(seatsCsv) && !clientMeeting.IsValid && !clientExit.IsValid)
            ? string.Empty
            : PackVehicleFormationMeta(clientMeeting, clientExit, seatsCsv);

        var sb = new StringBuilder(256);
        sb.Append(UniversalTransferableRelay.PackTilePair(startTile, destTile)).Append('|');
        UniversalTransferableRelay.AppendSelectedTransferables(sb, transferables);

        bool sent = !CoopPresenceManager.IsLocalSpectator && ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.FormCaravan,
            0,
            mode,
            extraMeta,
            sb.ToString());

        if (!sent)
        {
            if (!CoopPresenceManager.IsLocalSpectator && LanguageDatabase.activeLanguage != null)
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
            }
            result = false;
            return false;
        }

        dlg.Close();
        result = true;
        return false;
    }

    private static void ResolveClientCaravanSpots(
        Dialog_FormCaravan dlg,
        Map map,
        List<Pawn> pawns,
        out IntVec3 exitSpot,
        out IntVec3 meetingPoint)
    {
        exitSpot = IntVec3.Invalid;
        meetingPoint = FormCaravan_DesignatedMeetingPointField?.GetValue(dlg) is IntVec3 designated ? designated : IntVec3.Invalid;

        if (FormCaravan_TryFindExitSpotMethod != null)
        {
            var argsReachable = new object[] { pawns, true, IntVec3.Invalid };
            if (FormCaravan_TryFindExitSpotMethod.Invoke(dlg, argsReachable) is true && argsReachable[2] is IntVec3 ex1 && ex1.IsValid)
            {
                exitSpot = ex1;
            }
            else
            {
                var argsAny = new object[] { pawns, false, IntVec3.Invalid };
                if (FormCaravan_TryFindExitSpotMethod.Invoke(dlg, argsAny) is true && argsAny[2] is IntVec3 ex2 && ex2.IsValid)
                    exitSpot = ex2;
            }
        }

        if (!exitSpot.IsValid)
        {
            IntVec3 root = IntVec3.Zero;
            for (int i = 0; i < pawns.Count; i++) root += pawns[i].Position;
            root /= pawns.Count;
            if (RCellFinder.TryFindClosestEdgeCellTo(root, map, out IntVec3 fallbackExit))
                exitSpot = fallbackExit;
        }

        if (!meetingPoint.IsValid && exitSpot.IsValid && FormCaravan_TryFindRandomPackingSpotMethod != null)
        {
            var packArgs = new object[] { exitSpot, IntVec3.Invalid };
            if (FormCaravan_TryFindRandomPackingSpotMethod.Invoke(dlg, packArgs) is true && packArgs[1] is IntVec3 mp && mp.IsValid)
                meetingPoint = mp;
        }
    }

    internal static bool ShouldTransferCaravanItemsImmediately(int formMode) => formMode is 1 or 2;

    internal static bool ShouldCheckRemoveMapAfterCaravanExit(int formMode) => formMode == 1;

    private static bool ApplyFormCaravanOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null || string.IsNullOrEmpty(act.XmlPayload)) return false;

        int sep = act.XmlPayload.IndexOf('|');
        if (sep <= 0) return false;
        if (!UniversalTransferableRelay.TryUnpackTilePair(act.XmlPayload.Substring(0, sep), out PlanetTile startTile, out PlanetTile destTile))
            return false;

        UniversalTransferableRelay.ReconstructMapTransferables(
            map, act.XmlPayload.Substring(sep + 1), out var transferables, out var pawns);
        if (pawns.Count == 0) return false;

        TryUnpackVehicleFormationMeta(act.DefName, out IntVec3 metaMeeting, out IntVec3 metaExit, out var seatEntries);

        if (act.IntParam != 0)
        {
            if (!ModCompatRelayBridge.TryExitMapAndCreateVehicleCaravan(
                    map,
                    pawns,
                    transferables,
                    Faction.OfPlayer,
                    startTile,
                    destTile,
                    seatEntries))
            {
                if (ShouldTransferCaravanItemsImmediately(act.IntParam))
                {
                    TransferSelectedItemsToPawns(pawns, transferables, map, isReform: act.IntParam == 1);
                }

                if (ShouldCheckRemoveMapAfterCaravanExit(act.IntParam))
                {
                    Caravan reformed = CaravanExitMapUtility.ExitMapAndCreateCaravan(
                        pawns, Faction.OfPlayer, map.Tile, map.Tile, destTile, sendMessage: false);
                    map.Parent?.CheckRemoveMapNow();
                    Messages.Message("MessageReformedCaravan".Translate(), reformed, MessageTypeDefOf.TaskCompletion, historical: false);
                }
                else
                {
                    PlanetTile dirTile = (startTile.Valid && startTile != map.Tile)
                        ? startTile
                        : CaravanExitMapUtility.RandomBestExitTileFrom(map);
                    if (!dirTile.Valid)
                        dirTile = map.Tile;
                    CaravanExitMapUtility.ExitMapAndCreateCaravan(pawns, Faction.OfPlayer, map.Tile, dirTile, destTile);
                }
            }
            else if (ShouldCheckRemoveMapAfterCaravanExit(act.IntParam))
            {
                map.Parent?.CheckRemoveMapNow();
            }

            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        IntVec3 root = IntVec3.Zero;
        for (int i = 0; i < pawns.Count; i++) root += pawns[i].Position;
        root /= pawns.Count;

        IntVec3 exitSpot = (metaExit.IsValid && metaExit.InBounds(map))
            ? metaExit
            : (RCellFinder.TryFindClosestEdgeCellTo(root, map, out IntVec3 fallbackExit) ? fallbackExit : map.Center);
        IntVec3 meetingPoint = (metaMeeting.IsValid && metaMeeting.InBounds(map))
            ? metaMeeting
            : ResolveHostFallbackPackingSpot(map, exitSpot, pawns[0].Position);

        if (ModCompatRelayBridge.TryStartFormingVehicleCaravan(
                map,
                pawns,
                transferables,
                meetingPoint,
                exitSpot,
                startTile,
                destTile,
                seatEntries))
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
            return true;
        }

        PlanetTile vanillaStart = (startTile.Valid && startTile != map.Tile)
            ? startTile
            : CaravanExitMapUtility.RandomBestExitTileFrom(map);
        var activePawns = pawns.Where(p => !p.Downed).ToList();
        var downedPawns = pawns.Where(p => p.Downed).ToList();
        CaravanFormingUtility.StartFormingCaravan(activePawns, downedPawns, Faction.OfPlayer, transferables, meetingPoint, exitSpot, vanillaStart, destTile);
        Messages.Message("CaravanFormationProcessStarted".Translate(), pawns[0], MessageTypeDefOf.PositiveEvent, historical: false);
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        return true;
    }

    private static IntVec3 ResolveHostFallbackPackingSpot(Map map, IntVec3 exitSpot, IntVec3 pawnFallback)
    {
        var spots = map.listerThings?.ThingsOfDef(ThingDefOf.CaravanPackingSpot);
        if (spots != null && spots.Count > 0)
        {
            var tp = TraverseParms.For(TraverseMode.PassDoors);
            for (int i = 0; i < spots.Count; i++)
            {
                if (spots[i] != null && map.reachability.CanReach(exitSpot, spots[i], PathEndMode.OnCell, tp))
                    return spots[i].Position;
            }
        }
        return RCellFinder.TryFindRandomSpotJustOutsideColony(exitSpot, map, out IntVec3 outside)
            ? outside
            : pawnFallback;
    }

    internal static void TransferSelectedItemsToPawns(
        List<Pawn> pawns,
        List<TransferableOneWay> transferables,
        Map? map = null,
        bool isReform = false)
    {
        if (pawns.Count == 0) return;

        if (isReform)
        {
            // Match Dialog_FormCaravan.RemoveCarriedItemFromTransferablesOrDrop: drop unselected or excess
            // items carried by pawns/pack animals on the encounter map so reformed caravans aren't overloaded.
            for (int pIdx = 0; pIdx < pawns.Count; pIdx++)
            {
                var pawn = pawns[pIdx];
                var inner = pawn?.inventory?.innerContainer;
                if (pawn == null || inner == null || !Dialog_FormCaravan.CanListInventorySeparately(pawn)) continue;
                for (int j = inner.Count - 1; j >= 0; j--)
                {
                    var carried = inner[j];
                    if (carried == null) continue;
                    TransferableOneWay? match = null;
                    for (int t = 0; t < transferables.Count; t++)
                    {
                        var tr = transferables[t];
                        if (tr != null && tr.things.Contains(carried))
                        {
                            match = tr;
                            break;
                        }
                    }
                    int keepCount = match != null ? Math.Min(carried.stackCount, Math.Max(0, match.CountToTransfer)) : 0;
                    if (match != null && keepCount > 0)
                    {
                        match.AdjustBy(-keepCount);
                        match.things.Remove(carried);
                    }
                    int dropCount = carried.stackCount - keepCount;
                    if (dropCount > 0 && pawn.MapHeld != null)
                    {
                        inner.TryDrop(carried, pawn.PositionHeld, pawn.MapHeld, ThingPlaceMode.Near, dropCount, out _);
                    }
                }
            }
        }

        if (transferables.Count == 0) return;
        bool autoStripCorpses = isReform;

        for (int i = 0; i < transferables.Count; i++)
        {
            var tr = transferables[i];
            if (tr == null || tr.CountToTransfer <= 0 || !tr.HasAnyThing || tr.AnyThing is Pawn || tr.AnyThing is Corpse)
                continue;
            TransferableUtility.Transfer(
                tr.things,
                tr.CountToTransfer,
                (splitPiece, _) =>
                {
                    if (splitPiece.ParentHolder is Pawn_InventoryTracker existingInv &&
                        existingInv.pawn != null &&
                        pawns.Contains(existingInv.pawn))
                    {
                        return;
                    }
                    if (splitPiece.Faction != null && splitPiece.Faction != Faction.OfPlayer)
                        splitPiece.SetFactionDirect(Faction.OfPlayer);
                    Thing item = splitPiece.TryMakeMinified();
                    var owner = CaravanInventoryUtility.FindPawnToMoveInventoryTo(item, pawns, null);
                    if (owner?.inventory != null)
                        owner.inventory.TryAddAndUnforbid(item);
                    else
                        item.Destroy();
                });
        }

        for (int i = 0; i < transferables.Count; i++)
        {
            var tr = transferables[i];
            if (tr == null || tr.CountToTransfer <= 0 || !tr.HasAnyThing || tr.AnyThing is not Corpse)
                continue;
            TransferableUtility.TransferNoSplit(
                tr.things,
                tr.CountToTransfer,
                (originalThing, toTake) =>
                {
                    if (originalThing.ParentHolder is Pawn_InventoryTracker existingInv &&
                        existingInv.pawn != null &&
                        pawns.Contains(existingInv.pawn))
                    {
                        return;
                    }
                    if (autoStripCorpses && originalThing is Corpse { Spawned: true } corpse)
                        corpse.Strip();
                    Thing item = originalThing.SplitOff(toTake);
                    var owner = CaravanInventoryUtility.FindPawnToMoveInventoryTo(item, pawns, null);
                    if (owner?.inventory != null)
                        owner.inventory.TryAddAndUnforbid(item);
                    else
                        item.Destroy();
                });
        }
    }

    private static bool Dialog_SplitCaravan_Prefix(Dialog_SplitCaravan __instance, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var caravan = SplitCaravan_CaravanField?.GetValue(__instance) as Caravan;
        var transferables = SplitCaravan_TransferablesField?.GetValue(__instance) as List<TransferableOneWay>;
        if (caravan == null || transferables == null) { __result = false; return false; }

        var pawnsFromTransferables = TransferableUtility.GetPawnsFromTransferables(transferables);
        if (SplitCaravan_CheckForErrorsMethod?.Invoke(__instance, new object[] { pawnsFromTransferables }) is bool valid && !valid)
        {
            __result = false;
            return false;
        }

        bool sent = !CoopPresenceManager.IsLocalSpectator && ColonyStateSync.SendClientStateAction(
            -1,
            ColonyStateActionKind.SplitCaravan,
            caravan.ID,
            0,
            string.Empty,
            UniversalTransferableRelay.PackTransferables(transferables));

        if (!sent)
        {
            if (!CoopPresenceManager.IsLocalSpectator && LanguageDatabase.activeLanguage != null)
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
            }
            __result = false;
            return false;
        }

        __instance.Close();
        __result = true;
        return false;
    }

    private static bool ApplySplitCaravanOnHost(in ColonyStateActionPayload act)
    {
        Caravan? caravan = null;
        var caravans = Find.WorldObjects?.Caravans;
        if (caravans != null)
        {
            for (int i = 0; i < caravans.Count; i++)
                if (caravans[i].ID == act.TargetId) { caravan = caravans[i]; break; }
        }
        if (caravan == null || string.IsNullOrEmpty(act.XmlPayload)) return false;

        var splitPawns = new List<Pawn>();
        var splitItems = new List<(int ThingId, int Count)>();

        foreach (var (thingId, count) in UniversalTransferableRelay.ParseEntries(act.XmlPayload))
        {
            Pawn? foundPawn = null;
            var carPawns = caravan.PawnsListForReading;
            for (int i = 0; i < carPawns.Count; i++)
                if (carPawns[i].thingIDNumber == thingId) { foundPawn = carPawns[i]; break; }

            if (foundPawn != null)
                splitPawns.Add(foundPawn);
            else
                splitItems.Add((thingId, count));
        }

        if (splitPawns.Count == 0 || splitPawns.Count >= caravan.PawnsListForReading.Count)
            return false;

        bool splitHasOwner = splitPawns.Any(p => CaravanUtility.IsOwner(p, Faction.OfPlayer) && !p.Downed);
        bool remainingHasOwner = caravan.PawnsListForReading.Any(p =>
            !splitPawns.Contains(p) && CaravanUtility.IsOwner(p, Faction.OfPlayer) && !p.Downed);
        if (!splitHasOwner || !remainingHasOwner)
            return false;

        for (int i = 0; i < splitPawns.Count; i++)
            CaravanInventoryUtility.MoveAllInventoryToSomeoneElse(splitPawns[i], caravan.PawnsListForReading, splitPawns);
        for (int i = 0; i < splitPawns.Count; i++)
            caravan.RemovePawn(splitPawns[i]);

        Caravan newCaravan = CaravanMaker.MakeCaravan(splitPawns, caravan.Faction, caravan.Tile, addToWorldPawnsIfNotAlready: true);

        foreach (var (thingId, count) in splitItems)
        {
            var allItems = CaravanInventoryUtility.AllInventoryItems(caravan);
            Thing? item = null;
            for (int i = 0; i < allItems.Count; i++)
                if (allItems[i].thingIDNumber == thingId) { item = allItems[i]; break; }
            if (item == null) continue;

            Pawn? owner = CaravanInventoryUtility.GetOwnerOf(caravan, item);
            if (owner?.inventory?.innerContainer == null) continue;
            int take = Math.Min(count, item.stackCount);
            Thing moved = owner.inventory.innerContainer.TryDrop(item, IntVec3.Invalid, null, ThingPlaceMode.Direct, take, out Thing dropped)
                ? dropped
                : item.SplitOff(take);
            if (moved != null)
                CaravanInventoryUtility.GiveThing(newCaravan, moved);
        }

        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        return true;
    }

    // ==================== Caravan Gear Tab & Item Abandonment Sync ====================

    private static Pawn? GetCurrentWearerOf(Apparel apparel)
    {
        return apparel.ParentHolder is Pawn_ApparelTracker tracker ? tracker.pawn : null;
    }

    private static bool CaravanGear_MoveDraggedItemToInventory_Prefix(WITab_Caravan_Gear __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;

        var dragged = CaravanGear_DraggedItemField?.GetValue(__instance) as Thing;
        CaravanGear_DroppedDraggedItemField?.SetValue(__instance, false);
        CaravanGear_DraggedItemField?.SetValue(__instance, null);

        var caravan = Find.WorldSelector?.SingleSelectedObject as Caravan;
        if (dragged == null || caravan == null) return false;

        if (dragged is Apparel apparel && GetCurrentWearerOf(apparel) is { } wearer && wearer.apparel.IsLocked(apparel))
        {
            Messages.Message("MessageCantUnequipLockedApparel".Translate(), wearer, MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        ExecuteCaravanGearActionOnHost(caravan, -1, dragged.thingIDNumber);
        return false;
    }

    private static bool CaravanGear_TryEquipDraggedItem_Prefix(WITab_Caravan_Gear __instance, Pawn? p)
    {
        if (MirrorSyncRuntime.IsApplyingRemote)
            return true;

        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ColonyStateSync.CanBroadcastFromHost)
                _inHostCaravanMutationPrompt = true;
            return true;
        }

        var dragged = CaravanGear_DraggedItemField?.GetValue(__instance) as Thing;
        CaravanGear_DroppedDraggedItemField?.SetValue(__instance, false);
        CaravanGear_DraggedItemField?.SetValue(__instance, null);

        var caravan = Find.WorldSelector?.SingleSelectedObject as Caravan;
        if (dragged == null || p == null || caravan == null) return false;

        if (!EquipmentUtility.CanEquip(dragged, p, out var cantReason))
        {
            Messages.Message("MessageCantEquipCustom".Translate(cantReason.CapitalizeFirst()), p, MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
        if (dragged.def.IsWeapon)
        {
            if (p.guest?.IsPrisoner == true)
            {
                Messages.Message("MessageCantEquipCustom".Translate("MessagePrisonerCannotEquipWeapon".Translate(p.Named("PAWN"))), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (p.WorkTagIsDisabled(WorkTags.Violent))
            {
                Messages.Message("MessageCantEquipIncapableOfViolence".Translate(p.LabelShort, p), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (p.WorkTagIsDisabled(WorkTags.Shooting) && dragged.def.IsRangedWeapon)
            {
                Messages.Message("MessageCantEquipIncapableOfShooting".Translate(p.LabelShort, p), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (p.health?.capacities != null && !p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation))
            {
                Messages.Message("MessageCantEquipIncapableOfManipulation".Translate(), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
        }

        if (dragged is Apparel apparel && p.apparel != null)
        {
            if (!ApparelUtility.HasPartsToWear(p, apparel.def))
            {
                Messages.Message("MessageCantWearApparelMissingBodyParts".Translate(p.LabelShort, p), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (GetCurrentWearerOf(apparel) is { } wearer && wearer.apparel.IsLocked(apparel))
            {
                Messages.Message("MessageCantUnequipLockedApparel".Translate(), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (p.apparel.WouldReplaceLockedApparel(apparel))
            {
                Messages.Message("MessageWouldReplaceLockedApparel".Translate(p.LabelShort, p), p, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            ExecuteCaravanGearActionOnHost(caravan, p.thingIDNumber, apparel.thingIDNumber);
            return false;
        }

        if (dragged is ThingWithComps && p.equipment != null)
        {
            string personaConfirmText = EquipmentUtility.GetPersonaWeaponConfirmationText(dragged, p);
            if (!personaConfirmText.NullOrEmpty())
            {
                int targetId = p.thingIDNumber;
                int itemId = dragged.thingIDNumber;
                Action confirm = () => ExecuteCaravanGearActionOnHost(caravan, targetId, itemId);
                Find.WindowStack?.Add(new Dialog_MessageBox(
                    personaConfirmText, "Yes".Translate(), confirm, "No".Translate(), acceptAction: confirm));
                return false;
            }
            ExecuteCaravanGearActionOnHost(caravan, p.thingIDNumber, dragged.thingIDNumber);
            return false;
        }

        return false;
    }

    private static void CaravanGear_Mutated_HostPostfix()
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static bool CaravanAbandon_Thing_Prefix(Thing? t, Caravan? caravan)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || t == null || caravan == null || t is Pawn)
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ColonyStateSync.CanBroadcastFromHost)
                _inHostCaravanMutationPrompt = true;
            return true;
        }

        int itemId = t.thingIDNumber;
        Action confirm = () => ExecuteCaravanAbandonItemsOnHost(caravan, itemId.ToString(CultureInfo.InvariantCulture), -1);
        var box = Dialog_MessageBox.CreateConfirmation("ConfirmAbandonItemDialog".Translate(t.Label), confirm, destructive: true);
        Find.WindowStack?.Add(box);
        return false;
    }

    private static bool CaravanAbandon_Transferable_Prefix(TransferableImmutable? t, Caravan? caravan)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || t == null || caravan == null || t.AnyThing is Pawn)
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ColonyStateSync.CanBroadcastFromHost)
                _inHostCaravanMutationPrompt = true;
            return true;
        }

        string csvIds = SerializeThingIds(t.things);
        if (string.IsNullOrEmpty(csvIds)) return false;
        Action confirm = () => ExecuteCaravanAbandonItemsOnHost(caravan, csvIds, -1);
        var box = Dialog_MessageBox.CreateConfirmation("ConfirmAbandonItemDialog".Translate(t.LabelWithTotalStackCount), confirm, destructive: true);
        Find.WindowStack?.Add(box);
        return false;
    }

    private static bool CaravanAbandonSpecific_Thing_Prefix(Thing? t, Caravan? caravan)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || t == null || caravan == null || t is Pawn)
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ColonyStateSync.CanBroadcastFromHost)
                _inHostCaravanMutationPrompt = true;
            return true;
        }

        int itemId = t.thingIDNumber;
        Find.WindowStack?.Add(new Dialog_Slider(
            "AbandonSliderText".Translate(t.LabelNoCount),
            1,
            t.stackCount,
            x => ExecuteCaravanAbandonItemsOnHost(caravan, itemId.ToString(CultureInfo.InvariantCulture), x)));
        return false;
    }

    private static bool CaravanAbandonSpecific_Transferable_Prefix(TransferableImmutable? t, Caravan? caravan)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || t == null || caravan == null || t.AnyThing is Pawn)
            return true;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ColonyStateSync.CanBroadcastFromHost)
                _inHostCaravanMutationPrompt = true;
            return true;
        }

        string csvIds = SerializeThingIds(t.things);
        if (string.IsNullOrEmpty(csvIds)) return false;
        Find.WindowStack?.Add(new Dialog_Slider(
            "AbandonSliderText".Translate(t.Label),
            1,
            t.TotalStackCount,
            x => ExecuteCaravanAbandonItemsOnHost(caravan, csvIds, x)));
        return false;
    }

    private static void HostCaravanPrompt_Finalizer()
    {
        _inHostCaravanMutationPrompt = false;
    }

    private static void WindowStack_Add_HostCaravanPrompt_Postfix(Window __0)
    {
        if (!_inHostCaravanMutationPrompt || __0 == null || MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost)
            return;

        if (__0 is Dialog_Slider slider && Slider_ConfirmActionField?.GetValue(slider) is Action<int> origSlider)
        {
            Slider_ConfirmActionField.SetValue(slider, new Action<int>(val =>
            {
                origSlider(val);
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }));
        }
        else if (__0 is Dialog_MessageBox box && (box.buttonAAction != null || box.acceptAction != null))
        {
            var origA = box.buttonAAction;
            var origAccept = box.acceptAction;
            Action? wrappedA = origA == null ? null : () =>
            {
                origA();
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            };
            if (wrappedA != null)
                box.buttonAAction = wrappedA;
            if (origAccept != null)
            {
                box.acceptAction = ReferenceEquals(origAccept, origA) && wrappedA != null
                    ? wrappedA
                    : () =>
                    {
                        origAccept();
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    };
            }
        }
    }

    private static string SerializeThingIds(List<Thing>? things)
    {
        if (things == null || things.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (int i = 0; i < things.Count; i++)
        {
            var item = things[i];
            if (item == null || item is Pawn) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(item.thingIDNumber.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static Thing? FindThingInCaravan(Caravan caravan, int thingId)
    {
        var pawns = caravan.PawnsListForReading;
        if (pawns == null) return null;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p == null) continue;
            var inv = p.inventory?.innerContainer;
            if (inv != null)
            {
                for (int j = 0; j < inv.Count; j++)
                    if (inv[j]?.thingIDNumber == thingId) return inv[j];
            }
            var worn = p.apparel?.WornApparel;
            if (worn != null)
            {
                for (int j = 0; j < worn.Count; j++)
                    if (worn[j]?.thingIDNumber == thingId) return worn[j];
            }
            var eq = p.equipment?.AllEquipmentListForReading;
            if (eq != null)
            {
                for (int j = 0; j < eq.Count; j++)
                    if (eq[j]?.thingIDNumber == thingId) return eq[j];
            }
        }
        return null;
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteCaravanGearActionOnHost(Caravan? caravan, int targetPawnId, int itemThingId)
    {
        if (caravan == null || caravan.Destroyed || itemThingId < 0) return;
        var pawns = caravan.PawnsListForReading;
        if (pawns == null || pawns.Count == 0) return;

        var item = FindThingInCaravan(caravan, itemThingId);
        if (item == null || item is Pawn) return;

        if (targetPawnId < 0)
        {
            // MoveDraggedItemToInventory
            if (item is Apparel wornApp && GetCurrentWearerOf(wornApp) is { } wearer && wearer.apparel.IsLocked(wornApp))
                return;
            var destPawn = CaravanInventoryUtility.FindPawnToMoveInventoryTo(item, pawns, null);
            if (destPawn != null && item.holdingOwner != null)
                item.holdingOwner.TryTransferToContainer(item, destPawn.inventory.innerContainer, 1);
            caravan.RecacheInventory();
        }
        else
        {
            Pawn? target = null;
            for (int i = 0; i < pawns.Count; i++)
            {
                if (pawns[i]?.thingIDNumber == targetPawnId) { target = pawns[i]; break; }
            }
            if (target == null) return;
            if (!EquipmentUtility.CanEquip(item, target, out _)) return;
            if (item.def.IsWeapon)
            {
                if (target.guest?.IsPrisoner == true) return;
                if (target.WorkTagIsDisabled(WorkTags.Violent)) return;
                if (target.WorkTagIsDisabled(WorkTags.Shooting) && item.def.IsRangedWeapon) return;
                if (target.health?.capacities != null && !target.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)) return;
            }

            if (item is Apparel apparel && target.apparel != null)
            {
                if (!ApparelUtility.HasPartsToWear(target, apparel.def)) return;
                if (GetCurrentWearerOf(apparel) is { } wearer && wearer.apparel.IsLocked(apparel)) return;
                if (target.apparel.WouldReplaceLockedApparel(apparel)) return;

                var existing = new List<Apparel>(target.apparel.WornApparel);
                for (int i = 0; i < existing.Count; i++)
                {
                    if (!ApparelUtility.CanWearTogether(apparel.def, existing[i].def, target.RaceProps.body))
                    {
                        target.apparel.Remove(existing[i]);
                        var receiver = CaravanInventoryUtility.FindPawnToMoveInventoryTo(existing[i], pawns, null);
                        if (receiver != null)
                            receiver.inventory.innerContainer.TryAdd(existing[i]);
                        else
                            existing[i].Destroy();
                    }
                }
                var split = (Apparel)apparel.SplitOff(1);
                target.apparel.Wear(split, dropReplacedApparel: false);
                target.outfits?.forcedHandler?.SetForced(split, forced: true);
            }
            else if (item is ThingWithComps twc && target.equipment != null)
            {
                var existing = new List<ThingWithComps>(target.equipment.AllEquipmentListForReading);
                for (int i = 0; i < existing.Count; i++)
                {
                    target.equipment.Remove(existing[i]);
                    var receiver = CaravanInventoryUtility.FindPawnToMoveInventoryTo(existing[i], pawns, null);
                    if (receiver != null)
                        receiver.inventory.innerContainer.TryAdd(existing[i]);
                    else
                        existing[i].Destroy();
                }
                target.equipment.AddEquipment((ThingWithComps)twc.SplitOff(1));
            }
            else
            {
                return;
            }
            caravan.RecacheInventory();
        }

        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteCaravanAbandonItemsOnHost(Caravan? caravan, string? csvThingIds, int count)
    {
        if (caravan == null || caravan.Destroyed || string.IsNullOrEmpty(csvThingIds)) return;

        var items = new List<Thing>();
        foreach (var part in csvThingIds.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int thingId))
                continue;
            var found = FindThingInCaravan(caravan, thingId);
            if (found != null && found is not Pawn)
                items.Add(found);
        }
        if (items.Count == 0) return;

        PlanetTile tile = caravan.GetTileCurrentlyOver();
        if (count < 0)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var owner = CaravanInventoryUtility.GetOwnerOf(caravan, item);
                if (owner == null) continue;
                item.Notify_AbandonedAtTile(tile);
                owner.inventory.innerContainer.Remove(item);
                item.Destroy();
            }
        }
        else
        {
            int remaining = count;
            for (int i = 0; i < items.Count && remaining > 0; i++)
            {
                var item = items[i];
                var owner = CaravanInventoryUtility.GetOwnerOf(caravan, item);
                if (owner == null) continue;
                if (remaining >= item.stackCount)
                {
                    remaining -= item.stackCount;
                    item.Notify_AbandonedAtTile(tile);
                    owner.inventory.innerContainer.Remove(item);
                    item.Destroy();
                }
                else
                {
                    var split = item.SplitOff(remaining);
                    remaining = 0;
                    split.Notify_AbandonedAtTile(tile);
                    split.Destroy();
                }
            }
        }

        caravan.RecacheInventory();
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }
}
