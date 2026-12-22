using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Unified Harmony interception & Host/Client execution for:
/// - Item 36: Generic container ITab item drops (ITab_ContentsBase & all subclasses:
///            Books, OutfitStand, Casket, GenepackHolder, Transporter, MapPortal, modded)
///            and Fishing Zone configuration (ITab_Fishing / Zone_Fishing)
/// - Item 37: Sub-map / PocketMap portal entry (Dialog_EnterPortal.TryAccept)
/// </summary>
public static class ContainerFishingPortalSync
{
    private static readonly PropertyInfo? InspectTab_SelThingProp =
        typeof(ITab).GetProperty("SelThing", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? ContentsBase_OnDropThingMethod =
        typeof(ITab_ContentsBase).GetMethod("OnDropThing", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(Thing), typeof(int) }, null);

    private static readonly FieldInfo? EnterPortal_PortalField =
        typeof(Dialog_EnterPortal).GetField("portal", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? EnterPortal_TransferablesField =
        typeof(Dialog_EnterPortal).GetField("transferables", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? InspectTab_SelPawnProp =
        typeof(ITab).GetProperty("SelPawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SliderConfirmActionField =
        typeof(Dialog_Slider).GetField("confirmAction", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? FormingCaravan_DropThingToLoadMethod =
        AccessTools.DeclaredMethod(typeof(ITab_Pawn_FormingCaravan), "DropThingToLoad", new[] { typeof(TransferableOneWay), typeof(int) });
    private static readonly MethodInfo? ContentsTransporter_DropToLoadMethod =
        AccessTools.DeclaredMethod(typeof(ITab_ContentsTransporter), "OnDropToLoadThing", new[] { typeof(TransferableOneWay), typeof(int) });
    private static readonly MethodInfo? ContentsMapPortal_DropToLoadMethod =
        AccessTools.DeclaredMethod(typeof(ITab_ContentsMapPortal), "OnDropToLoadThing", new[] { typeof(TransferableOneWay), typeof(int) });

    [ThreadStatic] private static ITab_ContentsBase? _activeDirectDropTab;
    [ThreadStatic] private static ITab_Pawn_FormingCaravan? _activeFormingCaravanTab;
    [ThreadStatic] private static Pawn? _inFormingCaravanDropPawn;
    private static bool _patched;

    internal static void SetActiveDirectDropTab(ITab_ContentsBase tab) => _activeDirectDropTab = tab;
    internal static void ClearActiveDirectDropTab() => _activeDirectDropTab = null;
    internal static void SetActiveFormingCaravanTab(ITab_Pawn_FormingCaravan tab) => _activeFormingCaravanTab = tab;
    internal static void ClearActiveFormingCaravanTab() => _activeFormingCaravanTab = null;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 36: ITab_ContentsBase.OnDropThing (+ all concrete overrides) ----
        var dropPrefix = new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ContentsBase_OnDropThing_Prefix));
        var patchedMethods = new HashSet<MethodBase>();
        if (ContentsBase_OnDropThingMethod != null && !ContentsBase_OnDropThingMethod.IsAbstract && patchedMethods.Add(ContentsBase_OnDropThingMethod))
            harmony.Patch(ContentsBase_OnDropThingMethod, prefix: dropPrefix);

        foreach (var sub in GenTypes.AllSubclassesNonAbstract(typeof(ITab_ContentsBase)))
        {
            var ov = AccessTools.DeclaredMethod(sub, "OnDropThing", new[] { typeof(Thing), typeof(int) });
            if (ov != null && !ov.IsAbstract && patchedMethods.Add(ov))
                harmony.Patch(ov, prefix: dropPrefix);
        }

        // ---- Item 36b: Direct-drop ITabs (ITab_ContentsBooks, ITab_ContentsOutfitStand) & ITab_Pawn_FormingCaravan ----
        var outfitDrop = AccessTools.DeclaredMethod(
            typeof(Building_OutfitStand),
            nameof(Building_OutfitStand.TryDrop),
            new[] { typeof(Thing), typeof(IntVec3), typeof(ThingPlaceMode), typeof(int), typeof(Thing).MakeByRefType() });
        if (outfitDrop != null)
            harmony.Patch(outfitDrop, prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(OutfitStand_TryDrop_Prefix)));

        var ownerTryDrop = AccessTools.DeclaredMethod(
            typeof(ThingOwner),
            nameof(ThingOwner.TryDrop),
            new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(ThingPlaceMode), typeof(int),
                typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>), typeof(Predicate<IntVec3>)
            });
        if (ownerTryDrop != null)
            harmony.Patch(ownerTryDrop, prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ThingOwner_TryDrop_Prefix)));

        var carryDrop = AccessTools.DeclaredMethod(
            typeof(Pawn_CarryTracker),
            nameof(Pawn_CarryTracker.TryDropCarriedThing),
            new[] { typeof(IntVec3), typeof(int), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>) });
        if (carryDrop != null)
            harmony.Patch(carryDrop, prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(CarryTracker_TryDropCarriedThing_Prefix)));

        if (FormingCaravan_DropThingToLoadMethod != null)
            harmony.Patch(FormingCaravan_DropThingToLoadMethod, prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(FormingCaravan_DropThingToLoad_Prefix)));

        if (ContentsTransporter_DropToLoadMethod != null)
        {
            harmony.Patch(
                ContentsTransporter_DropToLoadMethod,
                prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ContentsDropToLoad_Prefix)),
                postfix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ContentsDropToLoad_HostPostfix)));
        }

        if (ContentsMapPortal_DropToLoadMethod != null)
        {
            harmony.Patch(
                ContentsMapPortal_DropToLoadMethod,
                prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ContentsDropToLoad_Prefix)),
                postfix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(ContentsDropToLoad_HostPostfix)));
        }

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("ContainerFishingPortalSync.FormingCaravanDrop", WindowStack_Add_FormingCaravanDrop_Postfix);

        // ---- Item 37: Sub-map / PocketMap Portal Entry (Dialog_EnterPortal) ----
        var enterPortal = AccessTools.DeclaredMethod(typeof(Dialog_EnterPortal), "TryAccept");
        if (enterPortal != null)
            harmony.Patch(enterPortal, prefix: new HarmonyMethod(typeof(ContainerFishingPortalSync), nameof(Dialog_EnterPortal_TryAccept_Prefix)));
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.FishingZoneSettings:
                return ApplyFishingZoneSettings(act, isHost, sourcePeerId);

            case ColonyStateActionKind.ContainerDropThing:
                return isHost && ApplyContainerDropOnHost(act);

            case ColonyStateActionKind.EnterPortal:
                return isHost && ApplyEnterPortalOnHost(act);

            default:
                return false;
        }
    }

    // ==================== Item 36: Container Drop ====================

    private static bool ContentsBase_OnDropThing_Prefix(ITab_ContentsBase __instance, Thing? t, int count)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (t == null || count <= 0) return false;
        if (InspectTab_SelThingProp?.GetValue(__instance) is not Thing selThing || selThing.Map == null) return false;

        ColonyStateSync.SendClientStateAction(
            selThing.Map.uniqueID,
            ColonyStateActionKind.ContainerDropThing,
            selThing.thingIDNumber,
            count,
            t.thingIDNumber.ToString(CultureInfo.InvariantCulture),
            __instance.GetType().FullName ?? string.Empty);
        return false;
    }

    private static bool ApplyContainerDropOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null || act.IntParam <= 0) return false;
        var selThing = ColonyStateSync.FindThingOnMap(map, act.TargetId);
        if (selThing == null || !int.TryParse(act.DefName, out int itemId)) return false;

        ITab_ContentsBase? matchedTab = null;
        var tabs = selThing.GetInspectTabs();
        if (tabs != null)
        {
            foreach (var tab in tabs)
            {
                if (tab is ITab_ContentsBase cb &&
                    (string.IsNullOrEmpty(act.XmlPayload) || cb.GetType().FullName == act.XmlPayload))
                {
                    matchedTab = cb;
                    break;
                }
            }
        }
        if (matchedTab == null) return false;

        using var ctx = RemoteActionContext.Enter(map, new[] { selThing });
        if (ctx == null) return false;

        var container = matchedTab.container;
        if (container == null) return false;
        Thing? item = null;
        for (int i = 0; i < container.Count; i++)
        {
            if (container[i]?.thingIDNumber == itemId)
            {
                item = container[i];
                break;
            }
        }
        if (item == null) return false;

        int dropCount = Math.Min(act.IntParam, item.stackCount);
        if (dropCount <= 0) return false;

        if (selThing is Building_Bookcase bookcase)
        {
            if (!bookcase.OccupiedRect().AdjacentCells.Where(x => x.Walkable(map)).TryRandomElement(out var cell))
                cell = bookcase.Position;
            if (bookcase.GetDirectlyHeldThings().TryDrop(item, cell, map, ThingPlaceMode.Near, dropCount, out var dropped) &&
                dropped != null && dropped.TryGetComp(out CompForbiddable forb))
            {
                forb.Forbidden = true;
            }
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(selThing, map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        if (selThing is Building_OutfitStand stand)
        {
            if (!stand.OccupiedRect().AdjacentCells.Where(x => x.Walkable(map)).TryRandomElement(out var cell))
                cell = stand.Position;
            if (stand.TryDrop(item, cell, ThingPlaceMode.Near, dropCount, out var dropped) &&
                dropped != null && dropped.TryGetComp(out CompForbiddable forb))
            {
                forb.Forbidden = true;
            }
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(selThing, map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        var dropMethod = AccessTools.Method(matchedTab.GetType(), "OnDropThing", new[] { typeof(Thing), typeof(int) })
            ?? ContentsBase_OnDropThingMethod;
        dropMethod?.Invoke(matchedTab, new object[] { item, dropCount });
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(selThing, selThing.Map);
        return true;
    }

    private static bool OutfitStand_TryDrop_Prefix(
        Building_OutfitStand __instance,
        Thing thing,
        int count,
        out Thing? dropped,
        ref bool __result)
    {
        dropped = null;
        if (_activeDirectDropTab is not ITab_ContentsOutfitStand || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (__instance?.Map == null || thing == null || count <= 0) return false;

        ColonyStateSync.SendClientStateAction(
            __instance.Map.uniqueID,
            ColonyStateActionKind.ContainerDropThing,
            __instance.thingIDNumber,
            count,
            thing.thingIDNumber.ToString(CultureInfo.InvariantCulture),
            typeof(ITab_ContentsOutfitStand).FullName ?? string.Empty);
        __result = false;
        return false;
    }

    private static bool ThingOwner_TryDrop_Prefix(
        ThingOwner __instance,
        Thing thing,
        int count,
        out Thing? resultingThing,
        ref bool __result)
    {
        resultingThing = null;
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror || thing == null || count <= 0)
            return true;

        if (_activeDirectDropTab is ITab_ContentsBooks booksTab &&
            InspectTab_SelThingProp?.GetValue(booksTab) is Building_Bookcase bookcase &&
            bookcase.Map != null &&
            ReferenceEquals(__instance, bookcase.GetDirectlyHeldThings()))
        {
            ColonyStateSync.SendClientStateAction(
                bookcase.Map.uniqueID,
                ColonyStateActionKind.ContainerDropThing,
                bookcase.thingIDNumber,
                count,
                thing.thingIDNumber.ToString(CultureInfo.InvariantCulture),
                typeof(ITab_ContentsBooks).FullName ?? string.Empty);
            __result = false;
            return false;
        }

        if (__instance?.Owner is CompGenepackContainer gp &&
            gp.parent?.Map != null)
        {
            ColonyStateSync.SendClientStateAction(
                gp.parent.Map.uniqueID,
                ColonyStateActionKind.ContainerDropThing,
                gp.parent.thingIDNumber,
                count,
                thing.thingIDNumber.ToString(CultureInfo.InvariantCulture),
                typeof(ITab_ContentsGenepackHolder).FullName ?? string.Empty);
            __result = false;
            return false;
        }

        if (_inFormingCaravanDropPawn != null &&
            thing.ParentHolder is Pawn_InventoryTracker inv &&
            inv.pawn?.Map != null)
        {
            ExecuteFormingCaravanDropOnHost(inv.pawn, mode: 1, thing.thingIDNumber, thing.def?.defName ?? string.Empty, count);
            __result = false;
            return false;
        }

        return true;
    }

    private static bool CarryTracker_TryDropCarriedThing_Prefix(
        Pawn_CarryTracker __instance,
        int count,
        out Thing? resultingThing,
        ref bool __result)
    {
        resultingThing = null;
        if (_inFormingCaravanDropPawn == null || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        var pawn = __instance?.pawn;
        var carried = __instance?.CarriedThing;
        if (pawn?.Map == null || carried == null || count <= 0) return false;

        ExecuteFormingCaravanDropOnHost(pawn, mode: 0, carried.thingIDNumber, carried.def?.defName ?? string.Empty, count);
        __result = false;
        return false;
    }

    private static bool FormingCaravan_DropThingToLoad_Prefix(ITab_Pawn_FormingCaravan __instance, TransferableOneWay? t, int count)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (t?.ThingDef == null || count <= 0) return false;
        var selPawn = InspectTab_SelPawnProp?.GetValue(__instance) as Pawn ?? _inFormingCaravanDropPawn;
        if (selPawn?.Map == null) return false;

        ExecuteFormingCaravanDropOnHost(selPawn, mode: 2, -1, t.ThingDef.defName ?? string.Empty, count);
        return false;
    }

    private static void WindowStack_Add_FormingCaravanDrop_Postfix(Window __0)
    {
        var fcTab = _activeFormingCaravanTab;
        if (fcTab == null || __0 == null || MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return;
        var selPawn = InspectTab_SelPawnProp?.GetValue(fcTab) as Pawn;
        if (selPawn == null) return;

        if (__0 is Dialog_Slider slider && SliderConfirmActionField?.GetValue(slider) is Action<int> origConfirm)
        {
            SliderConfirmActionField.SetValue(slider, new Action<int>(val =>
            {
                var prev = _inFormingCaravanDropPawn;
                _inFormingCaravanDropPawn = selPawn;
                try { origConfirm(val); }
                finally { _inFormingCaravanDropPawn = prev; }
            }));
        }
        else if (__0 is Dialog_MessageBox box && (box.buttonAAction != null || box.acceptAction != null))
        {
            var origA = box.buttonAAction;
            var origAccept = box.acceptAction;
            Action? wrappedA = origA == null ? null : () =>
            {
                var prev = _inFormingCaravanDropPawn;
                _inFormingCaravanDropPawn = selPawn;
                try { origA(); }
                finally { _inFormingCaravanDropPawn = prev; }
            };
            if (wrappedA != null)
                box.buttonAAction = wrappedA;
            if (origAccept != null)
            {
                box.acceptAction = ReferenceEquals(origAccept, origA) && wrappedA != null
                    ? wrappedA
                    : () =>
                    {
                        var prev = _inFormingCaravanDropPawn;
                        _inFormingCaravanDropPawn = selPawn;
                        try { origAccept(); }
                        finally { _inFormingCaravanDropPawn = prev; }
                    };
            }
        }
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteFormingCaravanDropOnHost(Pawn? pawn, int mode, int thingId, string thingDefName, int count)
    {
        if (pawn?.Map == null || count <= 0) return;
        var map = pawn.Map;

        if (mode == 0 && pawn.carryTracker?.CarriedThing != null)
        {
            var carried = pawn.carryTracker.CarriedThing;
            if (thingId < 0 || carried.thingIDNumber == thingId)
            {
                int drop = Math.Min(count, carried.stackCount);
                pawn.carryTracker.TryDropCarriedThing(pawn.PositionHeld, drop, ThingPlaceMode.Near, out _);
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, map);
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return;
        }

        if (mode == 1 && pawn.inventory?.innerContainer != null)
        {
            Thing? item = null;
            var inv = pawn.inventory.innerContainer;
            for (int i = 0; i < inv.Count; i++)
            {
                if (inv[i]?.thingIDNumber == thingId) { item = inv[i]; break; }
            }
            if (item != null)
            {
                int drop = Math.Min(count, item.stackCount);
                inv.TryDrop(item, pawn.PositionHeld, map, ThingPlaceMode.Near, drop, out _);
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, map);
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return;
        }

        if (mode == 2 && !string.IsNullOrEmpty(thingDefName))
        {
            var lord = Verse.AI.Group.LordUtility.GetLord(pawn);
            if (lord?.LordJob is not LordJob_FormAndSendCaravan lordJob || lordJob.transferables == null) return;
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(thingDefName);
            if (def == null) return;

            TransferableOneWay? matched = null;
            for (int i = 0; i < lordJob.transferables.Count; i++)
            {
                var tr = lordJob.transferables[i];
                if (tr != null && tr.CountToTransfer > 0 && tr.AnyThing?.def == def)
                {
                    matched = tr;
                    break;
                }
            }
            if (matched == null) return;

            matched.ForceTo(Math.Max(0, matched.CountToTransfer - count));
            var freeColonists = map.mapPawns?.FreeColonistsSpawned;
            if (freeColonists != null)
            {
                for (int i = 0; i < freeColonists.Count; i++)
                {
                    var c = freeColonists[i];
                    if (c?.CurJobDef == JobDefOf.PrepareCaravan_GatherItems &&
                        c.jobs?.curDriver is JobDriver_PrepareCaravan_GatherItems drv &&
                        drv.job?.lord == lord &&
                        drv.ToHaul?.def == matched.ThingDef)
                    {
                        c.jobs.EndCurrentJob(Verse.AI.JobCondition.InterruptForced);
                    }
                }
            }
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    // ==================== Item 36: Zone / Fishing Zone Settings ====================

    private static bool ApplyFishingZoneSettings(in ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        var zones = map?.zoneManager?.AllZones;
        if (zones == null || string.IsNullOrEmpty(act.XmlPayload)) return false;

        Zone? zone = null;
        for (int i = 0; i < zones.Count; i++)
        {
            if (zones[i] != null && zones[i].ID == act.TargetId)
            {
                zone = zones[i];
                break;
            }
        }
        if (zone == null) return false;

        if (!string.Equals(act.DefName, "ZoneScribe", StringComparison.Ordinal))
            return false;

        if (!GenericITabCompSync.TryDecodeThingCompXmlPayload(act.XmlPayload, out string type, out string diffXml) ||
            zone.GetType().FullName != type)
            return false;
        if (!ThingScribeSerializer.TrySerializeExposable(zone, out string liveXml))
            return false;
        if (!GenericITabCompSync.TryMergeEdit(act, isHost, sourcePeerId, type, liveXml, diffXml, out string mergedXml))
            return false;
        bool ok = ThingScribeSerializer.TryRefreshExposableInPlace(zone, mergedXml, map);
        if (ok && zone is Zone_Fishing zf)
            zf.RecheckPausedDueToResourceCount();
        return ok;
    }

    // ==================== Item 37: MapPortal / PocketMap Entry ====================

    private static bool Dialog_EnterPortal_TryAccept_Prefix(Dialog_EnterPortal __instance, ref bool __result)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (CoopPresenceManager.IsLocalSpectator)
        {
            __result = false;
            return false;
        }

        var portal = EnterPortal_PortalField?.GetValue(__instance) as MapPortal;
        var transferables = EnterPortal_TransferablesField?.GetValue(__instance) as List<TransferableOneWay>;
        if (portal?.Map == null || transferables == null)
        {
            __result = false;
            return false;
        }

        bool sent = ColonyStateSync.SendClientStateAction(
            portal.Map.uniqueID,
            ColonyStateActionKind.EnterPortal,
            portal.thingIDNumber,
            0,
            string.Empty,
            UniversalTransferableRelay.PackTransferables(transferables));
        if (!sent)
        {
            if (LanguageDatabase.activeLanguage != null)
            {
                MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
            }
            __result = false;
            return false;
        }

        __result = true;
        return false;
    }

    private static bool ApplyEnterPortalOnHost(in ColonyStateActionPayload act)
    {
        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;
        if (ColonyStateSync.FindThingOnMap(map, act.TargetId) is not MapPortal portal) return false;
        if (!portal.IsEnterable(out string reason))
        {
            Log.Message($"[RimCoop.Portal] EnterPortal rejected on host: {reason}");
            return false;
        }

        UniversalTransferableRelay.ReconstructMapTransferables(map, act.XmlPayload, out var transferables, out var pawns);

        portal.leftToLoad = new List<TransferableOneWay>();
        for (int i = 0; i < transferables.Count; i++)
            portal.AddToTheToLoadList(transferables[i], transferables[i].CountToTransfer);

        EnterPortalUtility.MakeLordsAsAppropriate(pawns, portal);
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(portal, portal.Map);
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        return true;
    }

    // ==================== Item 36c: Transporter / MapPortal Queued Item Removal ====================

    private static bool ContentsDropToLoad_Prefix(ITab_ContentsBase __instance, TransferableOneWay? t, int count)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (t == null || count <= 0) return false;
        if (InspectTab_SelThingProp?.GetValue(__instance) is not Thing selThing || selThing.Map == null) return false;

        int tabKind = __instance is ITab_ContentsMapPortal ? 1 : 0;
        int sampleThingId = t.AnyThing?.thingIDNumber ?? -1;
        string defName = t.ThingDef?.defName ?? string.Empty;
        ExecuteContentsDropToLoadOnHost(selThing, tabKind, sampleThingId, defName, count);
        return false;
    }

    private static void ContentsDropToLoad_HostPostfix(ITab_ContentsBase __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !ColonyStateSync.CanBroadcastFromHost) return;
        if (InspectTab_SelThingProp?.GetValue(__instance) is not Thing selThing || selThing.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(selThing, selThing.Map);
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(selThing.Map, MapSubstateKind.Lords);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteContentsDropToLoadOnHost(Thing? holder, int tabKind, int sampleThingId, string? thingDefName, int count)
    {
        if (holder?.Map == null || count <= 0) return;
        var map = holder.Map;
        var leftToLoad = tabKind == 1
            ? (holder as MapPortal)?.leftToLoad
            : holder.TryGetComp<CompTransporter>()?.leftToLoad;
        if (leftToLoad == null || leftToLoad.Count == 0) return;

        TransferableOneWay? matched = null;
        if (sampleThingId >= 0)
        {
            for (int i = 0; i < leftToLoad.Count; i++)
            {
                var entry = leftToLoad[i];
                if (entry?.things == null || entry.CountToTransfer <= 0) continue;
                for (int j = 0; j < entry.things.Count; j++)
                {
                    if (entry.things[j]?.thingIDNumber == sampleThingId)
                    {
                        matched = entry;
                        break;
                    }
                }
                if (matched != null) break;
            }
        }
        if (matched == null && !string.IsNullOrEmpty(thingDefName))
        {
            for (int i = 0; i < leftToLoad.Count; i++)
            {
                var entry = leftToLoad[i];
                if (entry != null && entry.CountToTransfer > 0 && entry.ThingDef?.defName == thingDefName)
                {
                    matched = entry;
                    break;
                }
            }
        }
        if (matched == null) return;

        ITab_ContentsBase? tab = null;
        var tabs = holder.GetInspectTabs();
        if (tabs != null)
        {
            foreach (var candidate in tabs)
            {
                if ((tabKind == 1 && candidate is ITab_ContentsMapPortal) ||
                    (tabKind == 0 && candidate is ITab_ContentsTransporter))
                {
                    tab = (ITab_ContentsBase)candidate;
                    break;
                }
            }
        }
        var dropMethod = tabKind == 1 ? ContentsMapPortal_DropToLoadMethod : ContentsTransporter_DropToLoadMethod;
        if (tab == null || dropMethod == null) return;

        using var ctx = RemoteActionContext.Enter(map, new[] { holder });
        if (ctx == null) return;

        int clamped = Math.Min(count, matched.CountToTransfer);
        if (clamped <= 0) return;
        dropMethod.Invoke(tab, new object[] { matched, clamped });

        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(holder, map);
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Lords);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }
}
