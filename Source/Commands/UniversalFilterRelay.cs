using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Engine-level ThingFilter synchronizer hooking <see cref="ThingFilterUI.DoThingFilterConfigWindow"/>.
/// Automatically discovers the owning Thing / ThingComp / Zone of ANY edited <see cref="ThingFilter"/>
/// (vanilla, all 5 official DLCs, and arbitrary third-party Mods) and syncs Scribe XML diffs on UI
/// interaction frames with zero per-ITab or per-Mod whitelists.
/// </summary>
public static class UniversalFilterRelay
{
    private static readonly Dictionary<string, ulong> LastFilterHashByKey = new(StringComparer.Ordinal);
    private static readonly Dictionary<Type, FieldInfo[]> FilterFieldCache = new();
    private static readonly FieldInfo? ListingTreeFilterField =
        typeof(Listing_TreeThingFilter).GetField("filter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        var method = AccessTools.Method(typeof(ThingFilterUI), nameof(ThingFilterUI.DoThingFilterConfigWindow));
        if (method != null)
            harmony.Patch(method, postfix: new HarmonyMethod(typeof(UniversalFilterRelay), nameof(DoThingFilterConfigWindow_Postfix)));

        var treeMethod = AccessTools.Method(typeof(Listing_TreeThingFilter), nameof(Listing_TreeThingFilter.ListCategoryChildren));
        if (treeMethod != null)
            harmony.Patch(treeMethod, postfix: new HarmonyMethod(typeof(UniversalFilterRelay), nameof(ListCategoryChildren_Postfix)));
    }

    private static void DoThingFilterConfigWindow_Postfix(ThingFilter? filter)
    {
        if (filter == null || MirrorSyncRuntime.IsApplyingRemote) return;
        var ev = Event.current;
        if (ev == null || (ev.type != EventType.MouseUp && ev.type != EventType.Used && ev.type != EventType.KeyUp))
            return;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = ColonyStateSync.CanBroadcastFromHost;
        if (!isClient && !isHost) return;

        if (!TryLocateFilterOwner(filter, out int mapId, out int ownerId, out string descriptor))
            return;
        // IStoreSettingsParent owners (Things & Zones) are already synced via ColonyStateSync.StorageSettings_Changed_Postfix.
        if (descriptor is "ThingStore" or "ZoneStore")
            return;

        if (!ThingScribeSerializer.TrySerializeExposable(filter, out string xml))
            return;

        string cacheKey = $"{mapId}:{ownerId}:{descriptor}";
        ulong hash = SyncPerfTuning.ComputeFnv1a64(xml);
        if (LastFilterHashByKey.TryGetValue(cacheKey, out ulong prev) && prev == hash)
            return;
        LastFilterHashByKey[cacheKey] = hash;

        if (isClient)
        {
            ColonyStateSync.SendClientStateAction(
                mapId, ColonyStateActionKind.UniversalFilterSync, ownerId, 0, descriptor, xml);
        }
        else
        {
            ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                RimStreamSession.HostEpoch, mapId, 0, ColonyStateActionKind.UniversalFilterSync, ownerId, 0, descriptor, xml));
        }
    }

    private static void ListCategoryChildren_Postfix(Listing_TreeThingFilter? __instance)
    {
        if (__instance == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (ListingTreeFilterField?.GetValue(__instance) is ThingFilter filter)
            DoThingFilterConfigWindow_Postfix(filter);
    }

    internal static bool TryApplyAction(in ColonyStateActionPayload act)
    {
        if (act.Kind != ColonyStateActionKind.UniversalFilterSync) return false;
        if (string.IsNullOrEmpty(act.DefName) || string.IsNullOrEmpty(act.XmlPayload)) return false;

        var map = ColonyStateSync.FindMap(act.MapId);
        if (map == null) return false;

        var filter = ResolveFilter(map, act.TargetId, act.DefName);
        if (filter == null) return false;

        bool ok = ThingScribeSerializer.TryRefreshExposableInPlace(filter, act.XmlPayload, map);
        if (ok)
        {
            string cacheKey = $"{act.MapId}:{act.TargetId}:{act.DefName}";
            LastFilterHashByKey[cacheKey] = SyncPerfTuning.ComputeFnv1a64(act.XmlPayload);
        }
        return ok;
    }

    // ==================== Generic Owner Discovery ====================

    private static bool TryLocateFilterOwner(ThingFilter target, out int mapId, out int ownerId, out string descriptor)
    {
        mapId = -1;
        ownerId = 0;
        descriptor = string.Empty;

        // 1. Selected Thing (storage buildings, turrets/shells, pen markers, auto-cut, biosculpters, modded ThingComps)
        var selThing = Find.Selector?.SingleSelectedThing;
        if (selThing?.Map != null)
        {
            if (selThing is IStoreSettingsParent storeParent &&
                ReferenceEquals(storeParent.GetStoreSettings()?.filter, target))
            {
                mapId = selThing.Map.uniqueID;
                ownerId = selThing.thingIDNumber;
                descriptor = "ThingStore";
                return true;
            }

            if (TryFindFilterField(selThing, target, out string thingField))
            {
                mapId = selThing.Map.uniqueID;
                ownerId = selThing.thingIDNumber;
                descriptor = $"ThingField|{thingField}";
                return true;
            }

            if (selThing is ThingWithComps twc)
            {
                var comps = twc.AllComps;
                for (int i = 0; i < comps.Count; i++)
                {
                    var comp = comps[i];
                    if (comp == null) continue;
                    if (comp is IStoreSettingsParent compStore &&
                        ReferenceEquals(compStore.GetStoreSettings()?.filter, target))
                    {
                        mapId = selThing.Map.uniqueID;
                        ownerId = selThing.thingIDNumber;
                        descriptor = $"CompStore|{comp.GetType().FullName}";
                        return true;
                    }
                    if (TryFindFilterField(comp, target, out string compField))
                    {
                        mapId = selThing.Map.uniqueID;
                        ownerId = selThing.thingIDNumber;
                        descriptor = $"CompField|{comp.GetType().FullName}|{compField}";
                        return true;
                    }
                }
            }
        }

        // 2. Selected Zone (Stockpile or modded IStoreSettingsParent zone)
        var selZone = Find.Selector?.SelectedZone;
        if (selZone?.Map != null)
        {
            if (selZone is IStoreSettingsParent zoneStore &&
                ReferenceEquals(zoneStore.GetStoreSettings()?.filter, target))
            {
                mapId = selZone.Map.uniqueID;
                ownerId = selZone.ID;
                descriptor = "ZoneStore";
                return true;
            }
            if (TryFindFilterField(selZone, target, out string zoneField))
            {
                mapId = selZone.Map.uniqueID;
                ownerId = selZone.ID;
                descriptor = $"ZoneField|{zoneField}";
                return true;
            }
        }

        return false;
    }

    private static ThingFilter? ResolveFilter(Map map, int ownerId, string descriptor)
    {
        var parts = descriptor.Split('|');
        if (parts.Length == 0) return null;

        switch (parts[0])
        {
            case "ThingStore":
                return (ColonyStateSync.FindThingOnMap(map, ownerId) as IStoreSettingsParent)?.GetStoreSettings()?.filter;

            case "ThingField" when parts.Length >= 2:
            {
                var thing = ColonyStateSync.FindThingOnMap(map, ownerId);
                return thing != null ? ReadFilterField(thing, parts[1]) : null;
            }

            case "CompStore" when parts.Length >= 2:
            {
                var comp = FindComp(map, ownerId, parts[1]);
                return (comp as IStoreSettingsParent)?.GetStoreSettings()?.filter;
            }

            case "CompField" when parts.Length >= 3:
            {
                var comp = FindComp(map, ownerId, parts[1]);
                return comp != null ? ReadFilterField(comp, parts[2]) : null;
            }

            case "ZoneStore":
            {
                var zone = FindZone(map, ownerId);
                return (zone as IStoreSettingsParent)?.GetStoreSettings()?.filter;
            }

            case "ZoneField" when parts.Length >= 2:
            {
                var zone = FindZone(map, ownerId);
                return zone != null ? ReadFilterField(zone, parts[1]) : null;
            }

            default:
                return null;
        }
    }

    private static ThingComp? FindComp(Map map, int thingId, string compTypeName)
    {
        if (ColonyStateSync.FindThingOnMap(map, thingId) is not ThingWithComps twc) return null;
        var comps = twc.AllComps;
        for (int i = 0; i < comps.Count; i++)
        {
            if (comps[i]?.GetType().FullName == compTypeName)
                return comps[i];
        }
        return null;
    }

    private static Zone? FindZone(Map map, int zoneId)
    {
        var zones = map.zoneManager?.AllZones;
        if (zones == null) return null;
        for (int i = 0; i < zones.Count; i++)
        {
            if (zones[i].ID == zoneId) return zones[i];
        }
        return null;
    }

    private static FieldInfo[] GetFilterFields(Type type)
    {
        if (!FilterFieldCache.TryGetValue(type, out var fields))
        {
            var list = new List<FieldInfo>();
            var t = type;
            while (t != null && t != typeof(object))
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(ThingFilter).IsAssignableFrom(declared[i].FieldType) ||
                        typeof(StorageSettings).IsAssignableFrom(declared[i].FieldType))
                    {
                        list.Add(declared[i]);
                    }
                }
                t = t.BaseType;
            }
            fields = list.ToArray();
            FilterFieldCache[type] = fields;
        }
        return fields;
    }

    private static bool TryFindFilterField(object obj, ThingFilter target, out string fieldName)
    {
        fieldName = string.Empty;
        var fields = GetFilterFields(obj.GetType());
        for (int i = 0; i < fields.Length; i++)
        {
            var val = fields[i].GetValue(obj);
            if (ReferenceEquals(val, target) ||
                (val is StorageSettings ss && ReferenceEquals(ss.filter, target)))
            {
                fieldName = fields[i].Name;
                return true;
            }
        }
        return false;
    }

    private static ThingFilter? ReadFilterField(object obj, string fieldName)
    {
        var fields = GetFilterFields(obj.GetType());
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].Name == fieldName)
            {
                var val = fields[i].GetValue(obj);
                if (val is ThingFilter tf) return tf;
                if (val is StorageSettings ss) return ss.filter;
            }
        }
        return null;
    }
}
