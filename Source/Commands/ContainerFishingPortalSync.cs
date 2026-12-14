using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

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

    private static bool _patched;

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

        var dropMethod = AccessTools.Method(matchedTab.GetType(), "OnDropThing", new[] { typeof(Thing), typeof(int) })
            ?? ContentsBase_OnDropThingMethod;
        dropMethod?.Invoke(matchedTab, new object[] { item, dropCount });
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(selThing, selThing.Map);
        return true;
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

        // Universal Zone Scribe top-level diff path (GenericITabCompSync)
        if (string.Equals(act.DefName, "ZoneScribe", StringComparison.Ordinal))
        {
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

        if (zone is not Zone_Fishing fishingZone) return false;

        var parts = act.XmlPayload.Split('|');
        if (parts.Length < 6) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int repeatCount)) return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetCount)) return false;
        if (!float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float popPct)) return false;
        if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pauseFlag)) return false;
        if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int unpauseAt)) return false;

        fishingZone.repeatMode = (FishRepeatMode)mode;
        fishingZone.repeatCount = Math.Max(0, repeatCount);
        fishingZone.targetCount = Math.Max(0, targetCount);
        fishingZone.targetPopulationPct = Mathf.Clamp01(popPct);
        fishingZone.pauseWhenSatisfied = pauseFlag != 0;
        fishingZone.unpauseAtCount = Math.Max(0, unpauseAt);
        fishingZone.RecheckPausedDueToResourceCount();
        return true;
    }

    // ==================== Item 37: MapPortal / PocketMap Entry ====================

    private static bool Dialog_EnterPortal_TryAccept_Prefix(Dialog_EnterPortal __instance, ref bool __result)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;

        var portal = EnterPortal_PortalField?.GetValue(__instance) as MapPortal;
        var transferables = EnterPortal_TransferablesField?.GetValue(__instance) as List<TransferableOneWay>;
        if (portal?.Map == null || transferables == null)
        {
            __result = false;
            return false;
        }

        ColonyStateSync.SendClientStateAction(
            portal.Map.uniqueID,
            ColonyStateActionKind.EnterPortal,
            portal.thingIDNumber,
            0,
            string.Empty,
            UniversalTransferableRelay.PackTransferables(transferables));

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
            Log.Message($"[RimStream.Portal] EnterPortal rejected on host: {reason}");
            return false;
        }

        UniversalTransferableRelay.ReconstructMapTransferables(map, act.XmlPayload, out var transferables, out var pawns);

        portal.leftToLoad = new List<TransferableOneWay>();
        for (int i = 0; i < transferables.Count; i++)
            portal.AddToTheToLoadList(transferables[i], transferables[i].CountToTransfer);

        EnterPortalUtility.MakeLordsAsAppropriate(pawns, portal);
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(portal, portal.Map);
        return true;
    }
}
