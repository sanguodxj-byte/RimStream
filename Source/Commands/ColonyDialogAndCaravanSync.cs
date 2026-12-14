using System.Reflection;
using System.Text;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimStream.Commands;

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
                return ThingScribeSerializer.TryRefreshExposableInPlace(map.autoSlaughterManager, act.XmlPayload, map);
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
                return ThingScribeSerializer.TryRefreshExposableInPlace(db, act.XmlPayload, null);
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

    private static bool ApplyGearActionOnHost(in ColonyStateActionPayload act)
    {
        var pawn = ColonyStateSync.FindPawn(act.MapId, act.TargetId);
        if (pawn?.Map == null) return false;

        Thing? found = FindThingInPawnPossession(pawn, act.IntParam);
        if (found == null) return false;

        if (act.DefName == "drop")
        {
            if (found is Apparel ap && pawn.apparel != null && pawn.apparel.WornApparel.Contains(ap))
                pawn.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.RemoveApparel, ap), JobTag.Misc);
            else if (found is ThingWithComps eq && pawn.equipment != null && pawn.equipment.AllEquipmentListForReading.Contains(eq))
                pawn.equipment.TryDropEquipment(eq, out _, pawn.PositionHeld);
            else if (pawn.inventory?.innerContainer != null && pawn.inventory.innerContainer.Contains(found))
                pawn.inventory.innerContainer.TryDrop(found, pawn.PositionHeld, pawn.MapHeld, ThingPlaceMode.Near, out _);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
            return true;
        }

        if (act.DefName == "ingest")
        {
            FoodUtility.IngestFromInventoryNow(pawn, found);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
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

        ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.FormCaravan,
            0,
            mode,
            extraMeta,
            sb.ToString());

        dlg?.Close();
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

        ColonyStateSync.SendClientStateAction(
            map.uniqueID,
            ColonyStateActionKind.FormCaravan,
            0,
            mode,
            extraMeta,
            sb.ToString());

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
                    TransferSelectedItemsToPawns(pawns, transferables);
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

    internal static void TransferSelectedItemsToPawns(List<Pawn> pawns, List<TransferableOneWay> transferables)
    {
        if (pawns.Count == 0 || transferables.Count == 0) return;
        for (int i = 0; i < transferables.Count; i++)
        {
            var tr = transferables[i];
            if (tr == null || tr.CountToTransfer <= 0 || !tr.HasAnyThing || tr.AnyThing is Pawn)
                continue;
            TransferableUtility.TransferNoSplit(
                tr.things,
                tr.CountToTransfer,
                (thing, toTake) =>
                {
                    if (thing.ParentHolder is Pawn_InventoryTracker existingInv &&
                        existingInv.pawn != null &&
                        pawns.Contains(existingInv.pawn))
                    {
                        return;
                    }
                    var owner = CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, pawns, null);
                    if (owner?.inventory?.innerContainer != null)
                        owner.inventory.innerContainer.TryAddOrTransfer(thing, toTake);
                    else
                        thing.Destroy();
                });
        }
    }

    private static bool Dialog_SplitCaravan_Prefix(Dialog_SplitCaravan __instance, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var caravan = SplitCaravan_CaravanField?.GetValue(__instance) as Caravan;
        var transferables = SplitCaravan_TransferablesField?.GetValue(__instance) as List<TransferableOneWay>;
        if (caravan == null || transferables == null) { __result = false; return false; }

        ColonyStateSync.SendClientStateAction(
            -1,
            ColonyStateActionKind.SplitCaravan,
            caravan.ID,
            0,
            string.Empty,
            UniversalTransferableRelay.PackTransferables(transferables));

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
        return true;
    }
}
