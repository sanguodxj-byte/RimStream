using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Universal TransferableOneWay wire serializer &amp; Host-side map reconstructor.
/// Covers Dialog_FormCaravan, Dialog_SplitCaravan, Dialog_LoadTransporters,
/// and any modded transferable-picker dialog using the compact <c>thingId:count;...</c> format.
/// </summary>
public static class UniversalTransferableRelay
{
    private static readonly Dictionary<Type, FieldInfo?> WindowTransferablesCache = new();
    private sealed class CargoWindowBinding
    {
        public required Type WindowType;
        public required IReadOnlyList<MethodInfo> CommitMethods;
        public required FieldInfo TransferablesField;
        public FieldInfo? OwnerField;
        public bool OwnerIsComp;
        public FieldInfo[] WorldOwnerFields = Array.Empty<FieldInfo>();
        public bool[] WorldOwnerIsComp = Array.Empty<bool>();
        public MethodInfo? RecacheCountMethod;
        public bool IsWorldObjectBinding => WorldOwnerFields.Length > 0;
    }

    private static readonly HashSet<MethodBase> PatchedCargoMethods = new();
    private static readonly Dictionary<string, CargoWindowBinding> CargoBindingsByKey = new(StringComparer.Ordinal);
    private static readonly HarmonyMethod SharedAcceptPrefix =
        new(typeof(UniversalTransferableRelay), nameof(CargoWindow_Accept_Prefix));
    private static bool _autoPatched;

    public static int RegisteredCargoWindowCount => CargoBindingsByKey.Count;

    public static bool IsRegisteredCargoWindow(Type? winType) =>
        winType != null && CargoBindingsByKey.ContainsKey(winType.FullName ?? winType.Name);
    /// <summary>
    /// ARCH-U9: Automatically discovers and hooks non-core Mod <see cref="Window"/> subclasses that hold
    /// a single <see cref="Thing"/>/<see cref="ThingComp"/> owner field and a <see cref="List{TransferableOneWay}"/>
    /// field, and declare a zero-argument accept/dispatch commit method (e.g., <c>Vehicles.Dialog_LoadCargo.Accept</c>,
    /// <c>GiantCreatureFramework.Dialog_LoadGiantProvisions.TryDispatchLoadJobs</c>,
    /// <c>RatkinUnderground.Dialog_LoadDrillingCargo.TryAccept</c>).
    /// </summary>
    public static void ApplyAll(Harmony harmony)
    {
        if (_autoPatched) return;
        _autoPatched = true;

        foreach (var winType in typeof(Window).AllSubclasses())
        {
            if (winType.IsAbstract || !ThingScribeSerializer.IsNonCoreModType(winType))
                continue;
            if (typeof(Dialog_LoadTransporters).IsAssignableFrom(winType) ||
                typeof(Dialog_FormCaravan).IsAssignableFrom(winType) ||
                typeof(Dialog_SplitCaravan).IsAssignableFrom(winType) ||
                typeof(Dialog_EnterPortal).IsAssignableFrom(winType))
                continue;

            TryAutoRegisterCargoWindow(harmony, winType);
        }
    }

    public static bool TryAutoRegisterCargoWindow(Harmony? harmony, Type winType)
    {
        ArgumentNullException.ThrowIfNull(winType);
        string key = winType.FullName ?? winType.Name;
        if (CargoBindingsByKey.TryGetValue(key, out var existing))
        {
            if (harmony != null)
            {
                for (int i = 0; i < existing.CommitMethods.Count; i++)
                {
                    var m = existing.CommitMethods[i];
                    if (!PatchedCargoMethods.Add(m)) continue;
                    try { harmony.Patch(m, prefix: SharedAcceptPrefix); }
                    catch { PatchedCargoMethods.Remove(m); }
                }
            }
            return true;
        }

        FieldInfo? trField = null;
        FieldInfo? ownerField = null;
        int ownerCount = 0;
        var worldOwnerFields = new List<FieldInfo>(2);

        for (Type? t = winType; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (trField == null && typeof(List<TransferableOneWay>).IsAssignableFrom(ft))
                {
                    trField = fields[i];
                }
                else if (typeof(Thing).IsAssignableFrom(ft) || typeof(ThingComp).IsAssignableFrom(ft))
                {
                    ownerField = fields[i];
                    ownerCount++;
                }
                else if (typeof(WorldObject).IsAssignableFrom(ft) || typeof(WorldObjectComp).IsAssignableFrom(ft))
                {
                    worldOwnerFields.Add(fields[i]);
                }
            }
        }

        bool isSingleThingBinding = ownerCount == 1 && worldOwnerFields.Count == 0 && ownerField != null;
        bool isWorldObjectBinding = ownerCount == 0 && worldOwnerFields.Count is 1 or 2;
        if (trField == null || (!isSingleThingBinding && !isWorldObjectBinding))
            return false;

        var commitMethods = FindZeroArgCommitMethods(winType);
        if (commitMethods.Count == 0)
            return false;

        var woFieldArr = isWorldObjectBinding ? worldOwnerFields.ToArray() : Array.Empty<FieldInfo>();
        var woIsCompArr = isWorldObjectBinding
            ? woFieldArr.Select(f => typeof(WorldObjectComp).IsAssignableFrom(f.FieldType)).ToArray()
            : Array.Empty<bool>();

        var binding = new CargoWindowBinding
        {
            WindowType = winType,
            CommitMethods = commitMethods,
            TransferablesField = trField,
            OwnerField = isSingleThingBinding ? ownerField : null,
            OwnerIsComp = isSingleThingBinding && typeof(ThingComp).IsAssignableFrom(ownerField!.FieldType),
            WorldOwnerFields = woFieldArr,
            WorldOwnerIsComp = woIsCompArr,
            RecacheCountMethod = AccessTools.Method(winType, "CountToTransferChanged", Type.EmptyTypes)
        };

        CargoBindingsByKey[key] = binding;

        if (harmony != null)
        {
            for (int i = 0; i < commitMethods.Count; i++)
            {
                var m = commitMethods[i];
                if (!PatchedCargoMethods.Add(m)) continue;
                try
                {
                    harmony.Patch(m, prefix: SharedAcceptPrefix);
                }
                catch (Exception ex)
                {
                    PatchedCargoMethods.Remove(m);
                    Log.Warning($"[RimCoop.Transferable] Skip cargo window patch {key}.{m.Name}: {ex.Message}");
                    if (i == 0)
                    {
                        CargoBindingsByKey.Remove(key);
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static List<MethodInfo> FindZeroArgCommitMethods(Type winType)
    {
        var result = new List<MethodInfo>(2);
        string[] primaryNames = ["Accept", "TryAccept", "TryDispatchLoadJobs", "Confirm", "TryConfirm", "TryTransfer", "DoTransfer"];
        for (int i = 0; i < primaryNames.Length; i++)
        {
            var m = AccessTools.Method(winType, primaryNames[i], Type.EmptyTypes)?.GetDeclaredMember();
            if (m != null && !m.IsAbstract && !m.IsStatic &&
                m.DeclaringType != null && ThingScribeSerializer.IsNonCoreModType(m.DeclaringType) &&
                (m.ReturnType == typeof(void) || m.ReturnType == typeof(bool)))
            {
                result.Add(m);
                break;
            }
        }
        if (result.Count == 0) return result;

        string[] instantDevNames = ["PackInstantly", "DebugLoadInstantly"];
        for (int i = 0; i < instantDevNames.Length; i++)
        {
            var m = AccessTools.Method(winType, instantDevNames[i], Type.EmptyTypes)?.GetDeclaredMember();
            if (m != null && !m.IsAbstract && !m.IsStatic &&
                m.DeclaringType != null && ThingScribeSerializer.IsNonCoreModType(m.DeclaringType) &&
                (m.ReturnType == typeof(void) || m.ReturnType == typeof(bool)) &&
                !result.Contains(m))
            {
                result.Add(m);
            }
        }
        return result;
    }

    private static bool CargoWindow_Accept_Prefix(MethodBase __originalMethod, Window __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || __instance == null)
            return true;
        string key = __instance.GetType().FullName ?? __instance.GetType().Name;
        if (!CargoBindingsByKey.TryGetValue(key, out var binding))
            return true;

        if (binding.TransferablesField.GetValue(__instance) is not List<TransferableOneWay> list)
            return false;

        if (binding.IsWorldObjectBinding)
        {
            int count = binding.WorldOwnerFields.Length;
            var woIds = new int[count];
            var compKeys = new string[count];
            bool hasAnyLiveOwner = false;
            for (int i = 0; i < count; i++)
            {
                object? rawOwner = binding.WorldOwnerFields[i].GetValue(__instance);
                if (rawOwner == null)
                {
                    woIds[i] = -1;
                    compKeys[i] = string.Empty;
                    continue;
                }

                if (binding.WorldOwnerIsComp[i])
                {
                    if (rawOwner is not WorldObjectComp woc ||
                        woc.parent == null ||
                        woc.parent.Destroyed ||
                        woc.parent.ID < 0 ||
                        !ReferenceEquals(EntityLookup.FindUniqueWorldObject(woc.parent.ID), woc.parent))
                    {
                        return false;
                    }
                    string ck = ComponentIdentity.Key(woc);
                    if (!ReferenceEquals(ComponentIdentity.Resolve(woc.parent.AllComps, ck), woc))
                        return false;
                    woIds[i] = woc.parent.ID;
                    compKeys[i] = ck;
                    hasAnyLiveOwner = true;
                }
                else
                {
                    if (rawOwner is not WorldObject wo ||
                        wo.Destroyed ||
                        wo.ID < 0 ||
                        !ReferenceEquals(EntityLookup.FindUniqueWorldObject(wo.ID), wo))
                    {
                        return false;
                    }
                    woIds[i] = wo.ID;
                    compKeys[i] = string.Empty;
                    hasAnyLiveOwner = true;
                }
            }

            if (!hasAnyLiveOwner)
                return false;

            string woPacked = PackTransferables(list);
            ExecuteWorldCargoWindowAccept(key, __originalMethod.Name, woIds, compKeys, woPacked);
            __instance.Close();
            return false;
        }

        if (binding.OwnerField == null)
            return false;

        object? rawThingOwner = binding.OwnerField.GetValue(__instance);
        Thing? ownerThing = binding.OwnerIsComp ? (rawThingOwner as ThingComp)?.parent : rawThingOwner as Thing;
        if (ownerThing == null || !ownerThing.Spawned || ownerThing.Map == null)
            return false;

        string packed = PackTransferables(list);
        ExecuteCargoWindowAccept(
            key,
            __originalMethod.Name,
            ownerThing,
            binding.OwnerIsComp ? (rawThingOwner?.GetType().FullName ?? string.Empty) : string.Empty,
            packed);

        __instance.Close();
        return false;
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteCargoWindowAccept(string windowTypeFullName, string commitMethodName, Thing ownerThing, string ownerCompTypeName, string packedEntries)
    {
        if (ownerThing == null || !ownerThing.Spawned || ownerThing.Map == null)
            return;
        if (!CargoBindingsByKey.TryGetValue(windowTypeFullName, out var binding) || binding.OwnerField == null)
            return;

        MethodInfo commitMethod = ResolveCommitMethod(binding, commitMethodName);

        object? resolvedOwner = ownerThing;
        if (binding.OwnerIsComp)
        {
            if (ownerThing is not ThingWithComps twc) return;
            ThingComp? foundComp = null;
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                var c = twc.AllComps[i];
                if (c != null && (c.GetType().FullName == ownerCompTypeName || binding.OwnerField.FieldType.IsInstanceOfType(c)))
                {
                    foundComp = c;
                    break;
                }
            }
            if (foundComp == null) return;
            resolvedOwner = foundComp;
        }

        ReconstructMapTransferables(ownerThing.Map, packedEntries, out var reconstructed, out _);
        var stub = (Window)RuntimeHelpers.GetUninitializedObject(binding.WindowType);
        binding.OwnerField.SetValue(stub, resolvedOwner);
        binding.TransferablesField.SetValue(stub, reconstructed);
        try { binding.RecacheCountMethod?.Invoke(stub, Array.Empty<object>()); } catch { }
        commitMethod.Invoke(stub, Array.Empty<object>());
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteWorldCargoWindowAccept(
        string windowTypeFullName,
        string commitMethodName,
        int[] worldObjectIds,
        string[] ownerCompKeys,
        string packedEntries)
    {
        TryExecuteWorldCargoWindowAccept(windowTypeFullName, commitMethodName, worldObjectIds, ownerCompKeys, packedEntries);
    }

    internal static bool TryExecuteWorldCargoWindowAccept(
        string windowTypeFullName,
        string commitMethodName,
        int[]? worldObjectIds,
        string[]? ownerCompKeys,
        string packedEntries)
    {
        if (string.IsNullOrEmpty(windowTypeFullName) ||
            worldObjectIds == null ||
            ownerCompKeys == null ||
            worldObjectIds.Length != ownerCompKeys.Length)
        {
            return false;
        }
        if (!CargoBindingsByKey.TryGetValue(windowTypeFullName, out var binding) ||
            !binding.IsWorldObjectBinding ||
            binding.WorldOwnerFields.Length != worldObjectIds.Length)
        {
            return false;
        }

        var resolvedOwners = new object?[worldObjectIds.Length];
        var involvedWorldObjects = new List<WorldObject>(worldObjectIds.Length);
        for (int i = 0; i < worldObjectIds.Length; i++)
        {
            int woId = worldObjectIds[i];
            if (woId < 0)
            {
                resolvedOwners[i] = null;
                continue;
            }

            var wo = EntityLookup.FindUniqueWorldObject(woId);
            if (wo == null || wo.Destroyed)
                return false;

            if (!involvedWorldObjects.Contains(wo))
                involvedWorldObjects.Add(wo);

            if (binding.WorldOwnerIsComp[i])
            {
                var comp = ComponentIdentity.Resolve(wo.AllComps, ownerCompKeys[i]);
                if (comp == null || comp.parent != wo || !binding.WorldOwnerFields[i].FieldType.IsInstanceOfType(comp))
                    return false;
                resolvedOwners[i] = comp;
            }
            else
            {
                if (!binding.WorldOwnerFields[i].FieldType.IsInstanceOfType(wo))
                    return false;
                resolvedOwners[i] = wo;
            }
        }

        if (involvedWorldObjects.Count == 0)
            return false;

        ReconstructWorldObjectTransferables(involvedWorldObjects, packedEntries, out var reconstructed, out _);

        MethodInfo commitMethod = ResolveCommitMethod(binding, commitMethodName);
        var stub = (Window)RuntimeHelpers.GetUninitializedObject(binding.WindowType);
        for (int i = 0; i < resolvedOwners.Length; i++)
            binding.WorldOwnerFields[i].SetValue(stub, resolvedOwners[i]);
        binding.TransferablesField.SetValue(stub, reconstructed);
        try { binding.RecacheCountMethod?.Invoke(stub, Array.Empty<object>()); } catch { }
        try
        {
            commitMethod.Invoke(stub, Array.Empty<object>());
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.Transferable] WorldObject cargo commit failed for {windowTypeFullName}.{commitMethod.Name}: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }

        if (RimCoopSession.IsHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        }
        return true;
    }

    private static MethodInfo ResolveCommitMethod(CargoWindowBinding binding, string commitMethodName)
    {
        for (int i = 0; i < binding.CommitMethods.Count; i++)
        {
            if (string.Equals(binding.CommitMethods[i].Name, commitMethodName, StringComparison.Ordinal))
                return binding.CommitMethods[i];
        }
        return binding.CommitMethods[0];
    }

    public static bool TryExtractWindowTransferables(Window? window, out List<TransferableOneWay>? transferables)
    {
        transferables = null;
        if (window == null) return false;

        var type = window.GetType();
        if (!WindowTransferablesCache.TryGetValue(type, out var field))
        {
            for (Type? t = type; t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(List<TransferableOneWay>).IsAssignableFrom(declared[i].FieldType))
                    {
                        field = declared[i];
                        break;
                    }
                }
                if (field != null) break;
            }
            WindowTransferablesCache[type] = field;
        }

        if (field == null) return false;
        transferables = field.GetValue(window) as List<TransferableOneWay>;
        return transferables != null;
    }

    public static bool TryPackWindowTransferables(Window? window, out string packed)
    {
        packed = string.Empty;
        if (!TryExtractWindowTransferables(window, out var list) || list == null)
            return false;
        packed = PackTransferables(list);
        return true;
    }
    public static void AppendSelectedTransferables(StringBuilder sb, List<TransferableOneWay> transferables)
    {
        ArgumentNullException.ThrowIfNull(sb);
        if (transferables == null) return;

        bool first = true;
        for (int i = 0; i < transferables.Count; i++)
        {
            var t = transferables[i];
            if (t == null || t.CountToTransfer <= 0 || t.things == null || t.things.Count == 0) continue;
            int remaining = t.CountToTransfer;
            for (int j = 0; j < t.things.Count && remaining > 0; j++)
            {
                var thing = t.things[j];
                if (thing == null) continue;
                int take = Math.Min(remaining, thing.stackCount);
                if (take <= 0) continue;
                if (!first) sb.Append(';');
                first = false;
                sb.Append(thing.thingIDNumber).Append(':').Append(take);
                remaining -= take;
            }
        }
    }

    public static string PackTransferables(List<TransferableOneWay> transferables)
    {
        var sb = new StringBuilder(256);
        AppendSelectedTransferables(sb, transferables);
        return sb.ToString();
    }

    public static List<(int ThingId, int Count)> ParseEntries(string entriesSegment)
    {
        var result = new List<(int ThingId, int Count)>();
        if (string.IsNullOrEmpty(entriesSegment)) return result;

        foreach (string entry in entriesSegment.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            if (!int.TryParse(entry.Substring(0, colon), out int thingId)) continue;
            if (!int.TryParse(entry.Substring(colon + 1), out int count) || count <= 0) continue;
            result.Add((thingId, count));
        }
        return result;
    }

    public static void ReconstructMapTransferables(
        Map map,
        string entriesSegment,
        out List<TransferableOneWay> transferables,
        out List<Pawn> pawns)
    {
        transferables = new List<TransferableOneWay>();
        pawns = new List<Pawn>();
        if (map == null || string.IsNullOrEmpty(entriesSegment)) return;

        var entries = ParseEntries(entriesSegment);
        for (int i = 0; i < entries.Count; i++)
        {
            var (thingId, count) = entries[i];
            var thing = ColonyStateSync.FindThingOnMap(map, thingId) ?? FindHeldThingOnMapPawns(map, thingId);
            if (thing == null) continue;

            var tow = new TransferableOneWay();
            tow.things.Add(thing);
            tow.AdjustTo(Math.Min(count, thing.stackCount));
            transferables.Add(tow);
            if (thing is Pawn p) pawns.Add(p);
        }
    }

    internal static Thing? FindHeldThingOnMapPawns(Map? map, int thingId)
    {
        var allPawns = map?.mapPawns?.AllPawnsSpawned;
        if (allPawns != null)
        {
            for (int i = 0; i < allPawns.Count; i++)
            {
                var p = allPawns[i];
                if (p == null) continue;
                var carried = p.carryTracker?.CarriedThing;
                if (carried != null && carried.thingIDNumber == thingId)
                    return carried;
                var inv = p.inventory?.innerContainer;
                if (inv == null) continue;
                for (int j = 0; j < inv.Count; j++)
                {
                    if (inv[j]?.thingIDNumber == thingId)
                        return inv[j];
                }
            }
        }

        // #179-R1: Dialog_FormCaravan (Reform) also lists gear/inventory held by spawned Corpses.
        var corpses = map?.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse);
        if (corpses != null)
        {
            for (int i = 0; i < corpses.Count; i++)
            {
                if (corpses[i] is not Corpse { InnerPawn: { } innerPawn })
                    continue;
                var inv = innerPawn.inventory?.innerContainer;
                if (inv != null)
                {
                    for (int j = 0; j < inv.Count; j++)
                    {
                        if (inv[j]?.thingIDNumber == thingId)
                            return inv[j];
                    }
                }
                var worn = innerPawn.apparel?.WornApparel;
                if (worn != null)
                {
                    for (int j = 0; j < worn.Count; j++)
                    {
                        if (worn[j]?.thingIDNumber == thingId)
                            return worn[j];
                    }
                }
                var equip = innerPawn.equipment?.AllEquipmentListForReading;
                if (equip != null)
                {
                    for (int j = 0; j < equip.Count; j++)
                    {
                        if (equip[j]?.thingIDNumber == thingId)
                            return equip[j];
                    }
                }
            }
        }
        return null;
    }

    public static void ReconstructWorldObjectTransferables(
        IReadOnlyList<WorldObject> worldObjects,
        string entriesSegment,
        out List<TransferableOneWay> transferables,
        out List<Pawn> pawns)
    {
        transferables = new List<TransferableOneWay>();
        pawns = new List<Pawn>();
        if (worldObjects == null || worldObjects.Count == 0 || string.IsNullOrEmpty(entriesSegment))
            return;

        var thingsById = new Dictionary<int, Thing>();
        var queue = new Queue<IThingHolder>();
        var seen = new HashSet<IThingHolder>(ReferenceEqualityComparer.Instance);

        void EnqueueHolder(IThingHolder? holder)
        {
            if (holder != null && seen.Add(holder))
                queue.Enqueue(holder);
        }

        void IndexThing(Thing? t)
        {
            if (t == null || t.Destroyed || t.stackCount <= 0) return;
            if (t.thingIDNumber >= 0 && !thingsById.ContainsKey(t.thingIDNumber))
                thingsById[t.thingIDNumber] = t;
            EnqueueHolder(t as IThingHolder);
            if (t is Pawn p)
            {
                EnqueueHolder(p.inventory);
                EnqueueHolder(p.equipment);
                EnqueueHolder(p.apparel);
            }
            if (t is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    EnqueueHolder(twc.AllComps[i] as IThingHolder);
            }
        }

        for (int i = 0; i < worldObjects.Count; i++)
        {
            var wo = worldObjects[i];
            if (wo == null || wo.Destroyed) continue;
            EnqueueHolder(wo as IThingHolder);
            if (wo.AllComps != null)
            {
                for (int c = 0; c < wo.AllComps.Count; c++)
                    EnqueueHolder(wo.AllComps[c] as IThingHolder);
            }
            if (wo is Caravan caravan && caravan.pawns != null)
            {
                var caravanPawns = caravan.PawnsListForReading;
                if (caravanPawns != null)
                {
                    for (int p = 0; p < caravanPawns.Count; p++)
                        IndexThing(caravanPawns[p]);
                }
            }
        }

        var children = new List<IThingHolder>();
        while (queue.TryDequeue(out var holder))
        {
            if (seen.Count > 4096) break;
            children.Clear();
            try
            {
                var held = holder.GetDirectlyHeldThings();
                if (held != null)
                {
                    for (int i = 0; i < held.Count; i++)
                        IndexThing(held[i]);
                }
                holder.GetChildHolders(children);
            }
            catch
            {
                continue;
            }
            for (int i = 0; i < children.Count; i++)
                EnqueueHolder(children[i]);
        }

        var entries = ParseEntries(entriesSegment);
        for (int i = 0; i < entries.Count; i++)
        {
            var (thingId, count) = entries[i];
            if (!thingsById.TryGetValue(thingId, out var thing) || thing.Destroyed || thing.stackCount <= 0)
                continue;

            var tow = new TransferableOneWay();
            tow.things.Add(thing);
            tow.AdjustTo(Math.Min(count, thing.stackCount));
            transferables.Add(tow);
            if (thing is Pawn p) pawns.Add(p);
        }
    }

    public static string PackTilePair(PlanetTile startTile, PlanetTile destTile)
    {
        bool hasWorldGrid = Find.World?.grid != null;
        int stId = startTile.Valid ? startTile.tileId : -1;
        int stLayer = startTile.Valid && hasWorldGrid ? (startTile.Layer?.LayerID ?? 0) : 0;
        int dtId = destTile.Valid ? destTile.tileId : -1;
        int dtLayer = destTile.Valid && hasWorldGrid ? (destTile.Layer?.LayerID ?? 0) : 0;
        return $"{stId},{stLayer},{dtId},{dtLayer}";
    }

    public static bool TryUnpackTilePair(string header, out PlanetTile startTile, out PlanetTile destTile)
    {
        startTile = PlanetTile.Invalid;
        destTile = PlanetTile.Invalid;
        if (string.IsNullOrEmpty(header)) return false;

        string[] hdr = header.Split(',');
        if (hdr.Length < 4) return false;
        if (!int.TryParse(hdr[0], out int stId) ||
            !int.TryParse(hdr[1], out int stLayer) ||
            !int.TryParse(hdr[2], out int dtId) ||
            !int.TryParse(hdr[3], out int dtLayer))
        {
            return false;
        }

        startTile = stId >= 0 ? new PlanetTile(stId, stLayer) : PlanetTile.Invalid;
        destTile = dtId >= 0 ? new PlanetTile(dtId, dtLayer) : PlanetTile.Invalid;
        return true;
    }
}
