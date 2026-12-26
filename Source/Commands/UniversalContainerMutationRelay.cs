using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

public enum ContainerHolderKind : byte
{
    None = 0,
    PawnCarry = 1,
    PawnInventory = 2,
    PawnEquipment = 3,
    PawnApparel = 4,
    MapThingDirect = 5,
    MapThingComp = 6,
    NestedEid1 = 7
}

public readonly record struct ContainerHolderRef(
    ContainerHolderKind Kind,
    int OwnerThingId,
    string AuxKey);

public enum ContainerTxKind : byte
{
    StartCarry = 1,
    DropCarried = 2,
    TransferBetweenHolders = 3,
    SplitToHolder = 4,
    MergeSplitIntoStack = 5,
    PlaceOrSpawnSplitAtCell = 6,
    DeliverCarriedToTarget = 7
}

public enum CarriedDeliveryMode : byte
{
    BlueprintOrFrame = 1,
    Refuel = 2,
    LoadShell = 3
}

public readonly record struct ContainerMutationTransaction(
    ContainerTxKind Kind,
    int MapId,
    int ActorPawnId,
    int SourceThingId,
    string SourceDefName,
    bool SourceWasMapSpawned,
    ContainerHolderRef SourceHolder,
    ContainerHolderRef DestHolder,
    int TargetThingId,
    short CellX,
    short CellZ,
    byte RotByte,
    byte ModeByte,
    int Count,
    bool FlagA);

/// <summary>
/// R637 Funnel 3: Engine-level <see cref="Thing.SplitOff"/> origin tracker and atomic
/// <see cref="ThingOwner"/> / <see cref="Pawn_CarryTracker"/> / <see cref="GenPlace"/> container transaction relay.
/// Prevents client-side stack cloning or orphan ghosts when custom inventory/storage windows (such as slot-ordered
/// storage menus) or direct-control interactions pick up, split, transfer, pack, merge, refuel, or place items.
/// </summary>
public static class UniversalContainerMutationRelay
{
    public const string ChannelContainerTx = "rimcoop.r637.container_tx";
    public const float MaxDirectInteractionDistanceCells = 12.5f;

    internal sealed record SplitOriginRecord(
        int MapId,
        int SourceThingId,
        string DefName,
        bool WasMapSpawned,
        IntVec3 SourceCell,
        ContainerHolderRef SourceHolder,
        bool IsFreshClientSplitClone);

    private static readonly ConditionalWeakTable<Thing, SplitOriginRecord> SplitOrigins = new();
    private static readonly FieldInfo? ThingMapIndexOrStateField =
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormingCaravanDropPawnField =
        typeof(ContainerFishingPortalSync).GetField("_inFormingCaravanDropPawn", BindingFlags.Static | BindingFlags.NonPublic);

    private static bool _channelsRegistered;
    private static bool _patched;

    [ThreadStatic] private static int _suppressInterceptDepth;

    public static Func<string, byte[], bool>? TestSendToHostOverride { get; set; }

    public static void EnsureChannelsRegistered()
    {
        if (_channelsRegistered) return;
        _channelsRegistered = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelContainerTx, HandleContainerTxOnHost);
    }

    public static void ApplyAll(Harmony harmony)
    {
        EnsureChannelsRegistered();
        if (_patched) return;
        _patched = true;

        var splitOff = AccessTools.Method(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) });
        if (splitOff != null)
        {
            harmony.Patch(
                splitOff,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Thing_SplitOff_Prefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Thing_SplitOff_Postfix)) { priority = Priority.First });
        }

        var tryStartCarry = AccessTools.Method(
            typeof(Pawn_CarryTracker),
            nameof(Pawn_CarryTracker.TryStartCarry),
            new[] { typeof(Thing), typeof(int), typeof(bool) });
        if (tryStartCarry != null)
        {
            harmony.Patch(
                tryStartCarry,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Pawn_CarryTracker_TryStartCarry3_Prefix)) { priority = Priority.First });
        }

        var tryStartCarry1 = AccessTools.Method(
            typeof(Pawn_CarryTracker),
            nameof(Pawn_CarryTracker.TryStartCarry),
            new[] { typeof(Thing) });
        if (tryStartCarry1 != null)
        {
            harmony.Patch(
                tryStartCarry1,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Pawn_CarryTracker_TryStartCarry1_Prefix)) { priority = Priority.First });
        }

        var tryDropTotal = AccessTools.Method(
            typeof(Pawn_CarryTracker),
            nameof(Pawn_CarryTracker.TryDropCarriedThing),
            new[] { typeof(IntVec3), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>) });
        if (tryDropTotal != null)
        {
            harmony.Patch(
                tryDropTotal,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Pawn_CarryTracker_TryDropTotal_Prefix)) { priority = Priority.Low });
        }

        var tryDropCount = AccessTools.Method(
            typeof(Pawn_CarryTracker),
            nameof(Pawn_CarryTracker.TryDropCarriedThing),
            new[] { typeof(IntVec3), typeof(int), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>) });
        if (tryDropCount != null)
        {
            harmony.Patch(
                tryDropCount,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Pawn_CarryTracker_TryDropCount_Prefix)) { priority = Priority.Low });
        }

        var tryTransfer = AccessTools.Method(
            typeof(ThingOwner),
            nameof(ThingOwner.TryTransferToContainer),
            new[] { typeof(Thing), typeof(ThingOwner), typeof(int), typeof(Thing).MakeByRefType(), typeof(bool) });
        if (tryTransfer != null)
        {
            harmony.Patch(
                tryTransfer,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(ThingOwner_TryTransferToContainer_Prefix)) { priority = Priority.First });
        }

        var tryAdd = AccessTools.DeclaredMethod(
            typeof(ThingOwner<Thing>),
            nameof(ThingOwner<Thing>.TryAdd),
            new[] { typeof(Thing), typeof(bool) });
        if (tryAdd != null && !tryAdd.IsAbstract)
        {
            harmony.Patch(
                tryAdd,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(ThingOwner_TryAdd_Prefix)) { priority = Priority.First });
        }

        var tryAddCount = AccessTools.DeclaredMethod(
            typeof(ThingOwner<Thing>),
            nameof(ThingOwner<Thing>.TryAdd),
            new[] { typeof(Thing), typeof(int), typeof(bool) });
        if (tryAddCount != null && !tryAddCount.IsAbstract)
        {
            harmony.Patch(
                tryAddCount,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(ThingOwner_TryAddCount_Prefix)) { priority = Priority.First });
        }

        var tryAbsorb = AccessTools.Method(
            typeof(Thing),
            nameof(Thing.TryAbsorbStack),
            new[] { typeof(Thing), typeof(bool) });
        if (tryAbsorb != null)
        {
            harmony.Patch(
                tryAbsorb,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Thing_TryAbsorbStack_Prefix)) { priority = Priority.First });
        }

        // Patch GenSpawn.Spawn and GenPlace.TryPlaceThing at Priority.First + 50 (ahead of UniversalWindowSideEffectRelay)
        // so split/moved existing items never fall into Scope 7 DirectNewSpawn stack cloning.
        var genSpawn = AccessTools.DeclaredMethod(
            typeof(GenSpawn),
            nameof(GenSpawn.Spawn),
            new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) });
        if (genSpawn != null)
        {
            harmony.Patch(
                genSpawn,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(GenSpawn_Spawn_SplitOrigin_Prefix)) { priority = Priority.First + 50 });
        }

        var genPlace = AccessTools.Method(
            typeof(GenPlace),
            nameof(GenPlace.TryPlaceThing),
            new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(ThingPlaceMode),
                typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>), typeof(Predicate<IntVec3>), typeof(Rot4)
            });
        if (genPlace != null)
        {
            harmony.Patch(
                genPlace,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(GenPlace_TryPlaceThing_SplitOrigin_Prefix)) { priority = Priority.First + 50 });
        }

        var bpReplace = AccessTools.Method(
            typeof(Blueprint),
            nameof(Blueprint.TryReplaceWithSolidThing),
            new[] { typeof(Pawn), typeof(Thing).MakeByRefType(), typeof(bool).MakeByRefType() });
        if (bpReplace != null)
        {
            harmony.Patch(
                bpReplace,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(Blueprint_TryReplaceWithSolidThing_Prefix)) { priority = Priority.First });
        }

        var compRefuel = AccessTools.Method(typeof(CompRefuelable), nameof(CompRefuelable.Refuel), new[] { typeof(float) });
        if (compRefuel != null)
        {
            harmony.Patch(
                compRefuel,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(CompRefuelable_Refuel_Prefix)) { priority = Priority.First });
        }

        var compLoadShell = AccessTools.Method(typeof(CompChangeableProjectile), nameof(CompChangeableProjectile.LoadShell), new[] { typeof(ThingDef), typeof(int) });
        if (compLoadShell != null)
        {
            harmony.Patch(
                compLoadShell,
                prefix: new HarmonyMethod(typeof(UniversalContainerMutationRelay), nameof(CompChangeableProjectile_LoadShell_Prefix)) { priority = Priority.First });
        }
    }

    public static void ResetSessionState()
    {
        SplitOrigins.Clear();
    }

    internal static void ResetForTest()
    {
        SplitOrigins.Clear();
        TestSendToHostOverride = null;
    }

    internal static void TrackSplitOriginForTest(Thing detachedThing, SplitOriginRecord origin)
    {
        SplitOrigins.Remove(detachedThing);
        SplitOrigins.Add(detachedThing, origin);
    }

    internal static bool TryGetSplitOrigin(Thing? thing, out SplitOriginRecord origin)
    {
        if (thing != null && SplitOrigins.TryGetValue(thing, out var found))
        {
            origin = found;
            return true;
        }
        origin = null!;
        return false;
    }

    // ==================== 1. Holder Description & Host Resolution ====================

    public static bool TryDescribeThingOwner(
        ThingOwner? owner,
        Thing? sampleItem,
        out int mapId,
        out ContainerHolderRef holderRef)
    {
        mapId = -1;
        holderRef = default;
        if (owner?.Owner is not { } directHolder)
            return false;

        switch (directHolder)
        {
            case Pawn_CarryTracker carry when carry.pawn is { thingIDNumber: >= 0 } p:
                mapId = p.MapHeld?.uniqueID ?? -1;
                holderRef = new ContainerHolderRef(ContainerHolderKind.PawnCarry, p.thingIDNumber, string.Empty);
                return mapId >= 0;

            case Pawn_InventoryTracker inv when inv.pawn is { thingIDNumber: >= 0 } p:
                mapId = p.MapHeld?.uniqueID ?? -1;
                holderRef = new ContainerHolderRef(ContainerHolderKind.PawnInventory, p.thingIDNumber, string.Empty);
                return mapId >= 0;

            case Pawn_EquipmentTracker eq when eq.pawn is { thingIDNumber: >= 0 } p:
                mapId = p.MapHeld?.uniqueID ?? -1;
                holderRef = new ContainerHolderRef(ContainerHolderKind.PawnEquipment, p.thingIDNumber, string.Empty);
                return mapId >= 0;

            case Pawn_ApparelTracker ap when ap.pawn is { thingIDNumber: >= 0 } p:
                mapId = p.MapHeld?.uniqueID ?? -1;
                holderRef = new ContainerHolderRef(ContainerHolderKind.PawnApparel, p.thingIDNumber, string.Empty);
                return mapId >= 0;

            case Thing directThing when directThing.Spawned && directThing.Map != null && directThing.thingIDNumber >= 0:
                mapId = directThing.Map.uniqueID;
                holderRef = new ContainerHolderRef(ContainerHolderKind.MapThingDirect, directThing.thingIDNumber, string.Empty);
                return true;

            case ThingComp comp when comp.parent is { Spawned: true, Map: not null, thingIDNumber: >= 0 } parent:
                mapId = parent.Map.uniqueID;
                holderRef = new ContainerHolderRef(ContainerHolderKind.MapThingComp, parent.thingIDNumber, ComponentIdentity.Key(comp));
                return true;
        }

        if (sampleItem != null && EntityLookup.TryDescribeHolderOrigin(sampleItem, directHolder, out var map, out int rootId, out string path))
        {
            mapId = map.uniqueID;
            holderRef = new ContainerHolderRef(ContainerHolderKind.NestedEid1, rootId, path);
            return true;
        }

        return false;
    }

    public static bool TryResolveThingOwnerOnHost(
        Map map,
        in ContainerHolderRef holderRef,
        out ThingOwner? owner,
        out Thing? rootCarrier)
    {
        owner = null;
        rootCarrier = null;
        if (map == null || holderRef.Kind == ContainerHolderKind.None)
            return false;

        switch (holderRef.Kind)
        {
            case ContainerHolderKind.PawnCarry:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is Pawn pCarry && pCarry.carryTracker != null)
                {
                    owner = pCarry.carryTracker.innerContainer;
                    rootCarrier = pCarry;
                    return owner != null;
                }
                return false;

            case ContainerHolderKind.PawnInventory:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is Pawn pInv && pInv.inventory != null)
                {
                    owner = pInv.inventory.innerContainer;
                    rootCarrier = pInv;
                    return owner != null;
                }
                return false;

            case ContainerHolderKind.PawnEquipment:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is Pawn pEq && pEq.equipment != null)
                {
                    owner = pEq.equipment.GetDirectlyHeldThings();
                    rootCarrier = pEq;
                    return owner != null;
                }
                return false;

            case ContainerHolderKind.PawnApparel:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is Pawn pAp && pAp.apparel != null)
                {
                    owner = pAp.apparel.GetDirectlyHeldThings();
                    rootCarrier = pAp;
                    return owner != null;
                }
                return false;

            case ContainerHolderKind.MapThingDirect:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is { Spawned: true } tDirect)
                {
                    owner = (tDirect as IThingHolder)?.GetDirectlyHeldThings() ?? tDirect.TryGetInnerInteractableThingOwner();
                    rootCarrier = tDirect;
                    return owner != null;
                }
                return false;

            case ContainerHolderKind.MapThingComp:
                if (EntityLookup.FindThingOnMap(map, holderRef.OwnerThingId) is ThingWithComps twc && twc.Spawned)
                {
                    var comp = ComponentIdentity.Resolve(twc, holderRef.AuxKey);
                    if (comp is IThingHolder compHolder)
                    {
                        owner = compHolder.GetDirectlyHeldThings();
                        rootCarrier = twc;
                        return owner != null;
                    }
                }
                return false;
        }

        return false;
    }

    // ==================== 2. Binary Wire Codec ====================

    public static byte[] EncodeTransaction(in ContainerMutationTransaction tx)
    {
        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)tx.Kind);
        w.Write(tx.MapId);
        w.Write(tx.ActorPawnId);
        w.Write(tx.SourceThingId);
        w.Write(tx.SourceDefName ?? string.Empty);
        w.Write(tx.SourceWasMapSpawned);
        WriteHolderRef(w, tx.SourceHolder);
        WriteHolderRef(w, tx.DestHolder);
        w.Write(tx.TargetThingId);
        w.Write(tx.CellX);
        w.Write(tx.CellZ);
        w.Write(tx.RotByte);
        w.Write(tx.ModeByte);
        w.Write(tx.Count);
        w.Write(tx.FlagA);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeTransaction(byte[] data, out ContainerMutationTransaction tx)
    {
        tx = default;
        if (data == null || data.Length < 30 || data[0] != 1)
            return false;

        try
        {
            using var ms = new MemoryStream(data, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            if (r.ReadByte() != 1) return false;
            var kind = (ContainerTxKind)r.ReadByte();
            if (kind is < ContainerTxKind.StartCarry or > ContainerTxKind.DeliverCarriedToTarget)
                return false;

            int mapId = r.ReadInt32();
            int actorPawnId = r.ReadInt32();
            int srcThingId = r.ReadInt32();
            string srcDefName = r.ReadString();
            bool srcWasSpawned = r.ReadBoolean();
            if (!TryReadHolderRef(r, out var srcHolder) || !TryReadHolderRef(r, out var dstHolder))
                return false;
            int targetThingId = r.ReadInt32();
            short cellX = r.ReadInt16();
            short cellZ = r.ReadInt16();
            byte rotByte = r.ReadByte();
            byte modeByte = r.ReadByte();
            int count = r.ReadInt32();
            bool flagA = r.ReadBoolean();

            if (mapId < 0 || rotByte > 3 || count < 0 || srcDefName.Length > 128)
                return false;

            tx = new ContainerMutationTransaction(
                kind, mapId, actorPawnId, srcThingId, srcDefName, srcWasSpawned,
                srcHolder, dstHolder, targetThingId, cellX, cellZ, rotByte, modeByte, count, flagA);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteHolderRef(BinaryWriter w, in ContainerHolderRef h)
    {
        w.Write((byte)h.Kind);
        w.Write(h.OwnerThingId);
        w.Write(h.AuxKey ?? string.Empty);
    }

    private static bool TryReadHolderRef(BinaryReader r, out ContainerHolderRef h)
    {
        h = default;
        byte k = r.ReadByte();
        if (k > (byte)ContainerHolderKind.NestedEid1)
            return false;
        int ownerId = r.ReadInt32();
        string aux = r.ReadString();
        if (aux.Length > 128)
            return false;
        h = new ContainerHolderRef((ContainerHolderKind)k, ownerId, aux);
        return true;
    }

    // ==================== 3. Client Harmony Hooks ====================

    private static void Thing_SplitOff_Prefix(Thing __instance, out SplitOriginRecord? __state)
    {
        __state = null;
        if (_suppressInterceptDepth > 0 || __instance == null)
            return;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return;

        if (SplitOrigins.TryGetValue(__instance, out var existing))
        {
            __state = existing;
            return;
        }

        if (__instance.Spawned && __instance.Map != null && __instance.thingIDNumber >= 0)
        {
            __state = new SplitOriginRecord(
                __instance.Map.uniqueID,
                __instance.thingIDNumber,
                __instance.def?.defName ?? string.Empty,
                WasMapSpawned: true,
                __instance.Position,
                default,
                IsFreshClientSplitClone: false);
        }
        else if (__instance.holdingOwner != null &&
                 __instance.thingIDNumber >= 0 &&
                 TryDescribeThingOwner(__instance.holdingOwner, __instance, out int mapId, out var holderRef))
        {
            __state = new SplitOriginRecord(
                mapId,
                __instance.thingIDNumber,
                __instance.def?.defName ?? string.Empty,
                WasMapSpawned: false,
                IntVec3.Invalid,
                holderRef,
                IsFreshClientSplitClone: false);
        }
    }

    private static void Thing_SplitOff_Postfix(Thing __instance, Thing? __result, SplitOriginRecord? __state)
    {
        if (__state == null || __result == null)
            return;

        bool isClone = !ReferenceEquals(__instance, __result);
        var record = __state with { IsFreshClientSplitClone = __state.IsFreshClientSplitClone || isClone };
        SplitOrigins.Remove(__result);
        SplitOrigins.Add(__result, record);
    }

    private static bool Pawn_CarryTracker_TryStartCarry1_Prefix(
        Pawn_CarryTracker __instance,
        Thing? item,
        ref bool __result)
    {
        if (item == null) return true;
        int captured = 0;
        if (!Pawn_CarryTracker_TryStartCarry3_Prefix(__instance, item, item.stackCount, reserve: true, ref captured))
        {
            __result = captured > 0;
            return false;
        }
        return true;
    }

    private static bool Pawn_CarryTracker_TryStartCarry3_Prefix(
        Pawn_CarryTracker __instance,
        Thing? item,
        int count,
        bool reserve,
        ref int __result)
    {
        if (_suppressInterceptDepth > 0 || item == null || __instance?.pawn is not { } pawn)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        __result = 0;
        if (!pawn.Spawned || pawn.Map == null || count <= 0 || !ColonyStateSync.CanPlayerOrderPawn(pawn))
            return false;

        int take = Math.Min(count, item.stackCount);
        if (SplitOrigins.TryGetValue(item, out var origin))
        {
            var tx = new ContainerMutationTransaction(
                ContainerTxKind.StartCarry,
                origin.MapId,
                pawn.thingIDNumber,
                origin.SourceThingId,
                origin.DefName,
                origin.WasMapSpawned,
                origin.SourceHolder,
                new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
                TargetThingId: -1,
                CellX: (short)origin.SourceCell.x,
                CellZ: (short)origin.SourceCell.z,
                RotByte: 0,
                ModeByte: 0,
                Count: take,
                FlagA: reserve);

            if (SendToHost(tx))
            {
                __result = take;
                FlushActiveClientModWindowDiffs();
                CleanupClientDetachedClone(item, origin);
            }
            return false;
        }

        if (item.Spawned && item.Map != null && item.thingIDNumber >= 0)
        {
            var tx = new ContainerMutationTransaction(
                ContainerTxKind.StartCarry,
                item.Map.uniqueID,
                pawn.thingIDNumber,
                item.thingIDNumber,
                item.def?.defName ?? string.Empty,
                SourceWasMapSpawned: true,
                default,
                new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
                TargetThingId: -1,
                CellX: (short)item.Position.x,
                CellZ: (short)item.Position.z,
                RotByte: 0,
                ModeByte: 0,
                Count: take,
                FlagA: reserve);

            if (SendToHost(tx))
                __result = take;
            return false;
        }

        return true;
    }

    private static bool Pawn_CarryTracker_TryDropTotal_Prefix(
        Pawn_CarryTracker __instance,
        IntVec3 dropLoc,
        ThingPlaceMode mode,
        out Thing? resultingThing,
        ref bool __result)
    {
        resultingThing = null;
        if (_suppressInterceptDepth > 0 || __instance?.pawn is not { } pawn)
            return true;
        if (FormingCaravanDropPawnField?.GetValue(null) != null)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        __result = false;
        var carried = __instance.CarriedThing;
        if (!pawn.Spawned || pawn.Map == null || carried == null || !ColonyStateSync.CanPlayerOrderPawn(pawn))
            return false;

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.DropCarried,
            pawn.Map.uniqueID,
            pawn.thingIDNumber,
            carried.thingIDNumber,
            carried.def?.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
            default,
            TargetThingId: -1,
            CellX: (short)dropLoc.x,
            CellZ: (short)dropLoc.z,
            RotByte: 0,
            ModeByte: (byte)mode,
            Count: carried.stackCount,
            FlagA: true);

        if (SendToHost(tx))
        {
            __result = true;
            resultingThing = carried;
        }
        return false;
    }

    private static bool Pawn_CarryTracker_TryDropCount_Prefix(
        Pawn_CarryTracker __instance,
        IntVec3 dropLoc,
        int count,
        ThingPlaceMode mode,
        out Thing? resultingThing,
        ref bool __result)
    {
        resultingThing = null;
        if (_suppressInterceptDepth > 0 || __instance?.pawn is not { } pawn)
            return true;
        if (FormingCaravanDropPawnField?.GetValue(null) != null)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        __result = false;
        var carried = __instance.CarriedThing;
        if (!pawn.Spawned || pawn.Map == null || carried == null || count <= 0 || !ColonyStateSync.CanPlayerOrderPawn(pawn))
            return false;

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.DropCarried,
            pawn.Map.uniqueID,
            pawn.thingIDNumber,
            carried.thingIDNumber,
            carried.def?.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
            default,
            TargetThingId: -1,
            CellX: (short)dropLoc.x,
            CellZ: (short)dropLoc.z,
            RotByte: 0,
            ModeByte: (byte)mode,
            Count: Math.Min(count, carried.stackCount),
            FlagA: false);

        if (SendToHost(tx))
        {
            __result = true;
            resultingThing = carried;
        }
        return false;
    }

    private static bool ThingOwner_TryTransferToContainer_Prefix(
        ThingOwner __instance,
        Thing? item,
        ThingOwner? otherContainer,
        int count,
        out Thing? resultingTransferredItem,
        bool canMergeWithExistingStacks,
        ref int __result)
    {
        resultingTransferredItem = null;
        if (_suppressInterceptDepth > 0 || item == null || otherContainer == null || count <= 0)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;
        if (!TryDescribeThingOwner(__instance, item, out int srcMapId, out var srcRef) ||
            !TryDescribeThingOwner(otherContainer, null, out int dstMapId, out var dstRef) ||
            srcMapId != dstMapId)
        {
            return true;
        }

        int take = Math.Min(count, item.stackCount);
        int actorId = srcRef.Kind is ContainerHolderKind.PawnCarry or ContainerHolderKind.PawnInventory ? srcRef.OwnerThingId : -1;
        var tx = new ContainerMutationTransaction(
            ContainerTxKind.TransferBetweenHolders,
            srcMapId,
            actorId,
            item.thingIDNumber,
            item.def?.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            srcRef,
            dstRef,
            TargetThingId: -1,
            CellX: 0,
            CellZ: 0,
            RotByte: 0,
            ModeByte: 0,
            Count: take,
            FlagA: canMergeWithExistingStacks);

        __result = SendToHost(tx) ? take : 0;
        if (__result > 0)
            resultingTransferredItem = item;
        return false;
    }

    private static bool ThingOwner_TryAdd_Prefix(
        ThingOwner __instance,
        Thing? item,
        bool canMergeWithExistingStacks,
        ref bool __result)
    {
        if (_suppressInterceptDepth > 0 || item == null)
            return true;
        if (!SplitOrigins.TryGetValue(item, out var origin))
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;
        if (!TryDescribeThingOwner(__instance, null, out int dstMapId, out var dstRef))
            return true;

        __result = false;
        int take = Math.Max(1, item.stackCount);
        var tx = new ContainerMutationTransaction(
            ContainerTxKind.SplitToHolder,
            dstMapId,
            dstRef.Kind is ContainerHolderKind.PawnInventory or ContainerHolderKind.PawnCarry ? dstRef.OwnerThingId : -1,
            origin.SourceThingId,
            origin.DefName,
            origin.WasMapSpawned,
            origin.SourceHolder,
            dstRef,
            TargetThingId: -1,
            CellX: (short)origin.SourceCell.x,
            CellZ: (short)origin.SourceCell.z,
            RotByte: 0,
            ModeByte: 0,
            Count: take,
            FlagA: canMergeWithExistingStacks);

        if (SendToHost(tx))
        {
            __result = true;
            FlushActiveClientModWindowDiffs();
            CleanupClientDetachedClone(item, origin);
        }
        return false;
    }

    private static bool ThingOwner_TryAddCount_Prefix(
        ThingOwner __instance,
        Thing? item,
        int count,
        bool canMergeWithExistingStacks,
        ref int __result)
    {
        if (_suppressInterceptDepth > 0 || item == null || count <= 0)
            return true;
        if (!SplitOrigins.TryGetValue(item, out var origin))
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;
        if (!TryDescribeThingOwner(__instance, null, out int dstMapId, out var dstRef))
            return true;

        __result = 0;
        int take = Math.Clamp(count, 1, Math.Max(1, item.stackCount));
        var tx = new ContainerMutationTransaction(
            ContainerTxKind.SplitToHolder,
            dstMapId,
            dstRef.Kind is ContainerHolderKind.PawnInventory or ContainerHolderKind.PawnCarry ? dstRef.OwnerThingId : -1,
            origin.SourceThingId,
            origin.DefName,
            origin.WasMapSpawned,
            origin.SourceHolder,
            dstRef,
            TargetThingId: -1,
            CellX: (short)origin.SourceCell.x,
            CellZ: (short)origin.SourceCell.z,
            RotByte: 0,
            ModeByte: 0,
            Count: take,
            FlagA: canMergeWithExistingStacks);

        if (SendToHost(tx))
        {
            __result = take;
            FlushActiveClientModWindowDiffs();
            if (take >= item.stackCount)
                CleanupClientDetachedClone(item, origin);
            else
                item.stackCount -= take;
        }
        return false;
    }

    private static bool Thing_TryAbsorbStack_Prefix(
        Thing __instance,
        Thing? other,
        bool respectStackLimit,
        ref bool __result)
    {
        if (_suppressInterceptDepth > 0 || __instance == null || other == null)
            return true;
        if (!SplitOrigins.TryGetValue(other, out var otherOrigin))
            return true;
        // Let cursor-to-cursor restoration inside the client window run locally without emitting a Host tx.
        if (SplitOrigins.TryGetValue(__instance, out _))
            return true;
        if (!__instance.Spawned || __instance.Map == null || __instance.thingIDNumber < 0)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        int room = respectStackLimit && __instance.def != null
            ? Math.Max(0, __instance.def.stackLimit - __instance.stackCount)
            : other.stackCount;
        int take = Math.Min(other.stackCount, room);
        if (take <= 0)
        {
            __result = false;
            return false;
        }

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.MergeSplitIntoStack,
            __instance.Map.uniqueID,
            ActorPawnId: PeerPossessionRegistry.Shared.GetLocallyPossessedPawnId() ?? -1,
            otherOrigin.SourceThingId,
            otherOrigin.DefName,
            otherOrigin.WasMapSpawned,
            otherOrigin.SourceHolder,
            default,
            TargetThingId: __instance.thingIDNumber,
            CellX: (short)__instance.Position.x,
            CellZ: (short)__instance.Position.z,
            RotByte: 0,
            ModeByte: 0,
            Count: take,
            FlagA: respectStackLimit);

        if (SendToHost(tx))
        {
            FlushActiveClientModWindowDiffs();
            if (take >= other.stackCount)
            {
                other.stackCount = 0;
                CleanupClientDetachedClone(other, otherOrigin);
                __result = true;
            }
            else
            {
                other.stackCount -= take;
                __result = false;
            }
        }
        else
        {
            __result = false;
        }
        return false;
    }

    private static bool GenSpawn_Spawn_SplitOrigin_Prefix(
        Thing? newThing,
        IntVec3 loc,
        Map? map,
        Rot4 rot,
        WipeMode wipeMode,
        bool respawningAfterLoad,
        ref Thing? __result)
    {
        if (respawningAfterLoad || _suppressInterceptDepth > 0 || newThing == null || map == null)
            return true;
        if (!SplitOrigins.TryGetValue(newThing, out var origin))
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.PlaceOrSpawnSplitAtCell,
            map.uniqueID,
            ActorPawnId: PeerPossessionRegistry.Shared.GetLocallyPossessedPawnId() ?? -1,
            origin.SourceThingId,
            origin.DefName,
            origin.WasMapSpawned,
            origin.SourceHolder,
            default,
            TargetThingId: -1,
            CellX: (short)loc.x,
            CellZ: (short)loc.z,
            RotByte: (byte)(rot.AsByte & 0x3),
            ModeByte: (byte)wipeMode,
            Count: Math.Max(1, newThing.stackCount),
            FlagA: true);

        _ = SendToHost(tx);
        FlushActiveClientModWindowDiffs();
        CleanupClientDetachedClone(newThing, origin);
        __result = newThing;
        return false;
    }

    private static bool GenPlace_TryPlaceThing_SplitOrigin_Prefix(
        Thing? thing,
        IntVec3 center,
        Map? map,
        ThingPlaceMode mode,
        out Thing? lastResultingThing,
        Rot4 rot,
        ref bool __result)
    {
        lastResultingThing = thing;
        if (_suppressInterceptDepth > 0 || thing == null || map == null)
            return true;
        if (!SplitOrigins.TryGetValue(thing, out var origin))
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInAnyLocalPlayerOrModWindowInputScope())
            return true;

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.PlaceOrSpawnSplitAtCell,
            map.uniqueID,
            ActorPawnId: PeerPossessionRegistry.Shared.GetLocallyPossessedPawnId() ?? -1,
            origin.SourceThingId,
            origin.DefName,
            origin.WasMapSpawned,
            origin.SourceHolder,
            default,
            TargetThingId: -1,
            CellX: (short)center.x,
            CellZ: (short)center.z,
            RotByte: (byte)(rot.AsByte & 0x3),
            ModeByte: (byte)mode,
            Count: Math.Max(1, thing.stackCount),
            FlagA: false);

        __result = SendToHost(tx);
        FlushActiveClientModWindowDiffs();
        CleanupClientDetachedClone(thing, origin);
        return false;
    }

    private static bool Blueprint_TryReplaceWithSolidThing_Prefix(
        Blueprint __instance,
        Pawn? __0,
        out Thing? __1,
        out bool __2,
        ref bool __result)
    {
        Pawn? createdBy = __0;
        __1 = null;
        __2 = false;
        if (_suppressInterceptDepth > 0 || __instance == null || createdBy == null)
            return true;
        if (!UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(createdBy))
            return true;

        __result = false;
        var carried = createdBy.carryTracker?.CarriedThing;
        if (!__instance.Spawned || __instance.Map == null || carried == null || !ColonyStateSync.CanPlayerOrderPawn(createdBy))
            return false;

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.DeliverCarriedToTarget,
            __instance.Map.uniqueID,
            createdBy.thingIDNumber,
            carried.thingIDNumber,
            carried.def?.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            new ContainerHolderRef(ContainerHolderKind.PawnCarry, createdBy.thingIDNumber, string.Empty),
            default,
            TargetThingId: __instance.thingIDNumber,
            CellX: (short)__instance.Position.x,
            CellZ: (short)__instance.Position.z,
            RotByte: 0,
            ModeByte: (byte)CarriedDeliveryMode.BlueprintOrFrame,
            Count: carried.stackCount,
            FlagA: false);

        _ = SendToHost(tx);
        // Return false so client caller does not immediately try to transfer into a null local Frame.
        return false;
    }

    private static bool CompRefuelable_Refuel_Prefix(CompRefuelable __instance, float __0)
    {
        float amount = __0;
        if (_suppressInterceptDepth > 0 || __instance?.parent is not { Spawned: true, Map: not null } parent)
            return true;
        if (PeerPossessionRegistry.Shared.GetLocallyPossessedPawn(parent.Map) is not { } pawn ||
            !UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(pawn) ||
            pawn.carryTracker?.CarriedThing is not { } carried ||
            !__instance.Props.fuelFilter.Allows(carried))
        {
            return true;
        }

        int count = Math.Clamp((int)MathF.Round(amount), 1, carried.stackCount);
        var tx = new ContainerMutationTransaction(
            ContainerTxKind.DeliverCarriedToTarget,
            parent.Map.uniqueID,
            pawn.thingIDNumber,
            carried.thingIDNumber,
            carried.def?.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
            default,
            TargetThingId: parent.thingIDNumber,
            CellX: (short)parent.Position.x,
            CellZ: (short)parent.Position.z,
            RotByte: 0,
            ModeByte: (byte)CarriedDeliveryMode.Refuel,
            Count: count,
            FlagA: false);

        _ = SendToHost(tx);
        return false;
    }

    private static bool CompChangeableProjectile_LoadShell_Prefix(CompChangeableProjectile __instance, ThingDef? __0, int __1) { ThingDef? shell = __0; int count = __1;
        if (_suppressInterceptDepth > 0 || shell == null || count <= 0)
            return true;
        Thing? root = __instance?.parent;
        // Mortar gun's CompChangeableProjectile has parent = gun (equipped on Building_TurretGun).
        if (root != null && !root.Spawned && root.ParentHolder is Pawn_EquipmentTracker eq && eq.pawn != null)
            root = eq.pawn;
        if (root != null && !root.Spawned && Find.CurrentMap?.listerBuildings?.allBuildingsColonist is { } blds)
        {
            for (int i = 0; i < blds.Count; i++)
            {
                if (blds[i] is Building_TurretGun tg && ReferenceEquals(tg.gun, root))
                {
                    root = tg;
                    break;
                }
            }
        }
        if (root is not { Spawned: true, Map: not null })
            return true;
        if (PeerPossessionRegistry.Shared.GetLocallyPossessedPawn(root.Map) is not { } pawn ||
            !UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(pawn) ||
            pawn.carryTracker?.CarriedThing is not { } carried ||
            carried.def != shell)
        {
            return true;
        }

        var tx = new ContainerMutationTransaction(
            ContainerTxKind.DeliverCarriedToTarget,
            root.Map.uniqueID,
            pawn.thingIDNumber,
            carried.thingIDNumber,
            shell.defName ?? string.Empty,
            SourceWasMapSpawned: false,
            new ContainerHolderRef(ContainerHolderKind.PawnCarry, pawn.thingIDNumber, string.Empty),
            default,
            TargetThingId: root.thingIDNumber,
            CellX: (short)root.Position.x,
            CellZ: (short)root.Position.z,
            RotByte: 0,
            ModeByte: (byte)CarriedDeliveryMode.LoadShell,
            Count: Math.Min(count, carried.stackCount),
            FlagA: false);

        _ = SendToHost(tx);
        return false;
    }

    private static void FlushActiveClientModWindowDiffs()
    {
        if (UniversalWindowSideEffectRelay.ActiveModWindowForTest is { } activeWin)
        {
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(activeWin, advanceBaseline: true);
        }
    }

    private static void CleanupClientDetachedClone(Thing item, SplitOriginRecord origin)
    {
        SplitOrigins.Remove(item);
        if (!origin.IsFreshClientSplitClone || item.Spawned)
            return;
        try
        {
            ThingMapIndexOrStateField?.SetValue(item, (sbyte)-2);
            if (Current.Game?.World?.worldPawns is { } wp && item is Pawn p && wp.Contains(p))
                wp.RemovePawn(p);
        }
        catch
        {
            // Ignore cleanup errors on synthetic/detached client split clones.
        }
    }

    // ==================== 4. Host Authoritative Transaction Execution ====================

    internal static void HandleContainerTxOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || peerId <= 0 || packet.Data == null)
            return;
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId))
            return;
        if (!TryDecodeTransaction(packet.Data, out var tx))
            return;

        ExecuteTransactionOnHost(peerId, tx);
    }

    internal static bool ExecuteTransactionOnHost(int peerId, in ContainerMutationTransaction tx)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return false;

        Map? map = EntityLookup.FindMap(tx.MapId);
        if (map == null || map.Disposed)
            return false;

        Pawn? actor = tx.ActorPawnId >= 0 ? EntityLookup.FindThingOnMap(map, tx.ActorPawnId) as Pawn : null;
        if (actor != null)
        {
            if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(actor.thingIDNumber, peerId))
                return false;
            if (!actor.Spawned || actor.Dead || !ColonyStateSync.CanPlayerOrderPawn(actor) ||
                !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, actor))
            {
                return false;
            }
        }

        _suppressInterceptDepth++;
        try
        {
            using (PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId))
            {
                bool ok = tx.Kind switch
                {
                    ContainerTxKind.StartCarry => ApplyStartCarryOnHost(peerId, map, actor, tx),
                    ContainerTxKind.DropCarried => ApplyDropCarriedOnHost(map, actor, tx),
                    ContainerTxKind.TransferBetweenHolders => ApplyTransferBetweenHoldersOnHost(peerId, map, tx),
                    ContainerTxKind.SplitToHolder => ApplySplitToHolderOnHost(peerId, map, tx),
                    ContainerTxKind.MergeSplitIntoStack => ApplyMergeSplitIntoStackOnHost(peerId, map, actor, tx),
                    ContainerTxKind.PlaceOrSpawnSplitAtCell => ApplyPlaceOrSpawnSplitOnHost(peerId, map, actor, tx),
                    ContainerTxKind.DeliverCarriedToTarget => ApplyDeliverCarriedToTargetOnHost(peerId, map, actor, tx),
                    _ => false
                };

                if (ok)
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                return ok;
            }
        }
        finally
        {
            _suppressInterceptDepth--;
        }
    }

    private static Thing? ResolveAuthoritativeSourceThing(Map map, in ContainerMutationTransaction tx, out Thing? sourceCarrier)
    {
        sourceCarrier = null;
        if (tx.SourceWasMapSpawned)
        {
            Thing? spawned = EntityLookup.FindThingOnMap(map, tx.SourceThingId);
            if (spawned != null && spawned.Spawned && MatchesDefIfSpecified(spawned, tx.SourceDefName))
                return spawned;

            // Fallback if stack ID changed due to prior partial split/merge at the exact source cell.
            var fallbackCell = new IntVec3(tx.CellX, 0, tx.CellZ);
            if (fallbackCell.InBounds(map) && !string.IsNullOrEmpty(tx.SourceDefName))
            {
                var list = fallbackCell.GetThingList(map);
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] != null && list[i].def?.defName == tx.SourceDefName && list[i].def.category == ThingCategory.Item)
                        return list[i];
                }
            }
            return null;
        }

        if (TryResolveThingOwnerOnHost(map, tx.SourceHolder, out var owner, out sourceCarrier) && owner != null)
        {
            for (int i = 0; i < owner.Count; i++)
            {
                var item = owner[i];
                if (item != null && item.thingIDNumber == tx.SourceThingId && MatchesDefIfSpecified(item, tx.SourceDefName))
                    return item;
            }
            if (!string.IsNullOrEmpty(tx.SourceDefName))
            {
                for (int i = 0; i < owner.Count; i++)
                {
                    var item = owner[i];
                    if (item != null && string.Equals(item.def?.defName, tx.SourceDefName, StringComparison.Ordinal))
                        return item;
                }
            }
        }

        if (tx.SourceHolder.Kind == ContainerHolderKind.NestedEid1)
        {
            return EntityLookup.FindHeldThing(map.uniqueID, tx.SourceThingId, tx.SourceHolder.OwnerThingId, tx.SourceHolder.AuxKey);
        }
        return null;
    }

    private static bool MatchesDefIfSpecified(Thing thing, string expectedDefName) =>
        string.IsNullOrEmpty(expectedDefName) || string.Equals(thing.def?.defName, expectedDefName, StringComparison.Ordinal);

    private static bool IsWithinDirectRange(Pawn? actor, IntVec3 targetCell) =>
        actor == null || !targetCell.IsValid || actor.Position.DistanceTo(targetCell) <= MaxDirectInteractionDistanceCells;

    private static bool ApplyStartCarryOnHost(int peerId, Map map, Pawn? actor, in ContainerMutationTransaction tx)
    {
        if (actor?.carryTracker == null || tx.Count <= 0)
            return false;

        Thing? src = ResolveAuthoritativeSourceThing(map, tx, out var srcCarrier);
        if (src == null || src.Destroyed || src == actor)
            return false;
        if (!MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, src))
            return false;
        if (src.Spawned && !IsWithinDirectRange(actor, src.Position))
            return false;

        if (src.Spawned && map.reservationManager != null)
        {
            var reservers = new HashSet<Pawn>();
            map.reservationManager.ReserversOf(src, reservers);
            foreach (var r in reservers)
            {
                if (r != null && r != actor && !PeerPossessionRegistry.Shared.IsPossessedByAnyPeer(r.thingIDNumber))
                    r.jobs?.EndCurrentJob(JobCondition.InterruptForced);
            }
            map.reservationManager.ReleaseAllForTarget(src);
            map.physicalInteractionReservationManager?.ReleaseAllForTarget(src);
        }

        int take = Math.Min(tx.Count, src.stackCount);
        int carried;
        if (!src.Spawned && src.holdingOwner != null)
        {
            Thing split = src.SplitOff(take);
            carried = actor.carryTracker.TryStartCarry(split, split.stackCount, tx.FlagA);
            if (carried <= 0 && !split.Destroyed && split.stackCount > 0)
                GenPlace.TryPlaceThing(split, actor.Position, map, ThingPlaceMode.Near);
        }
        else
        {
            carried = actor.carryTracker.TryStartCarry(src, take, tx.FlagA);
        }

        RefreshHostCarrier(map, actor);
        RefreshHostCarrier(map, srcCarrier);
        return carried > 0;
    }

    private static bool ApplyDropCarriedOnHost(Map map, Pawn? actor, in ContainerMutationTransaction tx)
    {
        if (actor?.carryTracker?.CarriedThing == null)
            return false;

        var cell = new IntVec3(tx.CellX, 0, tx.CellZ);
        if (!cell.InBounds(map) || !IsWithinDirectRange(actor, cell))
            cell = actor.Position;

        var mode = (ThingPlaceMode)tx.ModeByte;
        bool dropped = tx.FlagA
            ? actor.carryTracker.TryDropCarriedThing(cell, mode, out _)
            : actor.carryTracker.TryDropCarriedThing(cell, Math.Max(1, tx.Count), mode, out _);

        RefreshHostCarrier(map, actor);
        return dropped;
    }

    private static bool ApplyTransferBetweenHoldersOnHost(int peerId, Map map, in ContainerMutationTransaction tx)
    {
        if (tx.Count <= 0) return false;
        if (!TryResolveThingOwnerOnHost(map, tx.SourceHolder, out var srcOwner, out var srcCarrier) || srcOwner == null)
            return false;
        if (!TryResolveThingOwnerOnHost(map, tx.DestHolder, out var dstOwner, out var dstCarrier) || dstOwner == null)
            return false;
        if (srcCarrier != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, srcCarrier))
            return false;
        if (dstCarrier != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, dstCarrier))
            return false;
        if (srcCarrier != null && dstCarrier != null && srcCarrier != dstCarrier &&
            srcCarrier.Position.DistanceTo(dstCarrier.Position) > MaxDirectInteractionDistanceCells)
        {
            return false;
        }

        Thing? item = null;
        for (int i = 0; i < srcOwner.Count; i++)
        {
            if (srcOwner[i]?.thingIDNumber == tx.SourceThingId && MatchesDefIfSpecified(srcOwner[i], tx.SourceDefName))
            {
                item = srcOwner[i];
                break;
            }
        }
        if (item == null && !string.IsNullOrEmpty(tx.SourceDefName))
        {
            for (int i = 0; i < srcOwner.Count; i++)
            {
                if (srcOwner[i]?.def?.defName == tx.SourceDefName)
                {
                    item = srcOwner[i];
                    break;
                }
            }
        }
        if (item == null) return false;

        int take = Math.Min(tx.Count, item.stackCount);
        int moved = srcOwner.TryTransferToContainer(item, dstOwner, take, out var transferred, tx.FlagA);
        if (moved > 0 && dstOwner.Owner is CompEntityHolder entityHolder && transferred is Pawn heldPawn)
        {
            heldPawn.TryGetComp<CompHoldingPlatformTarget>()?.Notify_HeldOnPlatform(entityHolder.Container);
        }

        RefreshHostCarrier(map, srcCarrier);
        if (!ReferenceEquals(srcCarrier, dstCarrier))
            RefreshHostCarrier(map, dstCarrier);
        return moved > 0;
    }

    private static bool ApplySplitToHolderOnHost(int peerId, Map map, in ContainerMutationTransaction tx)
    {
        if (tx.Count <= 0) return false;
        if (!TryResolveThingOwnerOnHost(map, tx.DestHolder, out var dstOwner, out var dstCarrier) || dstOwner == null)
            return false;
        if (dstCarrier != null && !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, dstCarrier))
            return false;

        Thing? src = ResolveAuthoritativeSourceThing(map, tx, out var srcCarrier);
        if (src == null || src.Destroyed || !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, src))
            return false;
        if (dstCarrier != null && src.Spawned && dstCarrier.Position.DistanceTo(src.Position) > MaxDirectInteractionDistanceCells)
            return false;

        int take = Math.Min(tx.Count, src.stackCount);
        Thing split = src.SplitOff(take);
        bool added = dstOwner.TryAdd(split, tx.FlagA);
        if (!added && !split.Destroyed && split.stackCount > 0)
        {
            IntVec3 fallback = dstCarrier?.Position ?? src.Position;
            GenPlace.TryPlaceThing(split, fallback, map, ThingPlaceMode.Near);
        }

        RefreshHostCarrier(map, srcCarrier);
        RefreshHostCarrier(map, dstCarrier);
        return added;
    }

    private static bool ApplyMergeSplitIntoStackOnHost(int peerId, Map map, Pawn? actor, in ContainerMutationTransaction tx)
    {
        if (tx.Count <= 0 || tx.TargetThingId < 0)
            return false;

        Thing? targetStack = EntityLookup.FindThingOnMap(map, tx.TargetThingId);
        if (targetStack == null || !targetStack.Spawned || !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, targetStack))
            return false;
        if (!IsWithinDirectRange(actor, targetStack.Position))
            return false;

        Thing? src = ResolveAuthoritativeSourceThing(map, tx, out var srcCarrier);
        if (src == null || src.Destroyed || ReferenceEquals(src, targetStack) || !targetStack.CanStackWith(src))
            return false;

        int take = Math.Min(tx.Count, src.stackCount);
        Thing split = src.SplitOff(take);
        bool absorbed = targetStack.TryAbsorbStack(split, tx.FlagA);
        if (!split.Destroyed && split.stackCount > 0)
            GenPlace.TryPlaceThing(split, targetStack.Position, map, ThingPlaceMode.Near);

        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(targetStack, map);
        RefreshHostCarrier(map, srcCarrier);
        return absorbed || split.Destroyed;
    }

    private static bool ApplyPlaceOrSpawnSplitOnHost(int peerId, Map map, Pawn? actor, in ContainerMutationTransaction tx)
    {
        if (tx.Count <= 0) return false;
        var cell = new IntVec3(tx.CellX, 0, tx.CellZ);
        if (!cell.InBounds(map) || !IsWithinDirectRange(actor, cell))
            return false;

        Thing? src = ResolveAuthoritativeSourceThing(map, tx, out var srcCarrier);
        if (src == null || src.Destroyed || !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, src))
            return false;

        // No-op if placing full stack onto its exact current cell.
        if (src.Spawned && src.Position == cell && tx.Count >= src.stackCount)
            return true;

        int take = Math.Min(tx.Count, src.stackCount);
        Thing split = src.SplitOff(take);
        var rot = new Rot4((byte)(tx.RotByte & 0x3));

        bool ok;
        if (tx.FlagA)
        {
            var wipe = tx.ModeByte <= (byte)WipeMode.VanishOrMoveAside ? (WipeMode)tx.ModeByte : WipeMode.Vanish;
            GenSpawn.Spawn(split, cell, map, rot, wipe);
            ok = split.Spawned;
        }
        else
        {
            var placeMode = tx.ModeByte <= (byte)ThingPlaceMode.Radius ? (ThingPlaceMode)tx.ModeByte : ThingPlaceMode.Near;
            ok = GenPlace.TryPlaceThing(split, cell, map, placeMode, out _, null, null, rot);
        }

        RefreshHostCarrier(map, srcCarrier);
        return ok;
    }

    private static bool ApplyDeliverCarriedToTargetOnHost(int peerId, Map map, Pawn? actor, in ContainerMutationTransaction tx)
    {
        if (actor?.carryTracker?.CarriedThing is not { } carried || tx.TargetThingId < 0)
            return false;

        Thing? target = EntityLookup.FindThingOnMap(map, tx.TargetThingId);
        if (target == null || !target.Spawned || !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, target))
            return false;
        if (!IsWithinDirectRange(actor, target.Position))
            return false;

        var mode = (CarriedDeliveryMode)tx.ModeByte;
        switch (mode)
        {
            case CarriedDeliveryMode.BlueprintOrFrame:
            {
                if (target is Blueprint_Install bpInstall)
                {
                    if (bpInstall.MiniToInstallOrBuildingToReinstall != carried)
                        return false;
                    bool replaced = bpInstall.TryReplaceWithSolidThing(actor, out _, out _);
                    RefreshHostCarrier(map, actor);
                    return replaced;
                }
                if (target is Blueprint_Build bpBuild)
                {
                    int neededBefore = bpBuild.ThingCountNeeded(carried.def);
                    if (neededBefore <= 0) return false;
                    if (!bpBuild.TryReplaceWithSolidThing(actor, out var created, out _))
                        return false;
                    if (created is Frame frame)
                    {
                        int needed = frame.ThingCountNeeded(carried.def);
                        if (needed > 0)
                        {
                            actor.carryTracker.innerContainer.TryTransferToContainer(
                                carried, frame.resourceContainer, Math.Min(carried.stackCount, needed));
                        }
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(frame, map);
                    }
                    RefreshHostCarrier(map, actor);
                    return true;
                }
                return false;
            }
            case CarriedDeliveryMode.Refuel:
            {
                var refuel = target.TryGetComp<CompRefuelable>();
                if (refuel == null || !refuel.Props.fuelFilter.Allows(carried))
                    return false;
                int needed = refuel.GetFuelCountToFullyRefuel();
                if (needed <= 0) return false;
                int amount = Math.Clamp(Math.Min(tx.Count, carried.stackCount), 1, needed);
                refuel.Refuel(amount);
                carried.SplitOff(amount).Destroy();
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, map);
                RefreshHostCarrier(map, actor);
                return true;
            }
            case CarriedDeliveryMode.LoadShell:
            {
                CompChangeableProjectile? comp = target.TryGetComp<CompChangeableProjectile>()
                    ?? (target as Building_TurretGun)?.gun?.TryGetComp<CompChangeableProjectile>();
                if (comp == null || comp.Loaded || !comp.allowedShellsSettings.AllowedToAccept(carried))
                    return false;
                comp.LoadShell(carried.def, 1);
                carried.SplitOff(1).Destroy();
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, map);
                RefreshHostCarrier(map, actor);
                return true;
            }
            default:
                return false;
        }
    }

    private static void RefreshHostCarrier(Map map, Thing? carrier)
    {
        if (carrier == null || carrier.Destroyed)
            return;
        if (carrier.Spawned && carrier.Map != null)
        {
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(carrier, carrier.Map);
            if (carrier is Pawn p)
                HostSyncPublisher.PublishPawnCorrection(carrier.Map, p, onlyPeer: null);
        }
    }

    private static bool SendToHost(in ContainerMutationTransaction tx)
    {
        byte[] wire = EncodeTransaction(tx);
        if (TestSendToHostOverride != null)
            return TestSendToHostOverride(ChannelContainerTx, wire);
        return CommandSessionBridge.SendCustomModToHost(ChannelContainerTx, wire);
    }
}
