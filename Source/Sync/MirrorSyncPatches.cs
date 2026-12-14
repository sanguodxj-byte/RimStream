using HarmonyLib;
using RimStream.Commands;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimStream.Sync;

/// <summary>
/// Central runtime facade for M3 incremental sync.
/// Wires into M1's RimStreamSession events idempotently so M2/M4 only need a single
/// MirrorSyncPatches.ApplyAll(harmony) call during mod initialization.
/// </summary>
public static class MirrorSyncRuntime
{
    private static bool _wired;
    private static int _remoteApplyDepth;

    public static HostSyncPublisher HostPublisher { get; } = new();
    public static ClientSyncApplier ClientApplier { get; } = new();

    public static bool IsApplyingRemote => _remoteApplyDepth > 0;

    internal static void RunAsRemoteApply(Action action)
    {
        _remoteApplyDepth++;
        try
        {
            action();
        }
        finally
        {
            _remoteApplyDepth--;
        }
    }

    public static void EnsureWired()
    {
        if (_wired) return;
        _wired = true;

        RimStreamSession.HostPacketReceived += OnHostPacketReceived;
        RimStreamSession.ClientPacketReceived += OnClientPacketReceived;
        RimStreamSession.ClientDisconnected += OnClientDisconnected;
        RimStreamSession.ClientAuthenticated += OnClientAuthenticated;
    }

    public static void TickOnMainThread()
    {
        EnsureWired();
        long nowMs = Environment.TickCount64;
        if (RimStreamSession.IsHost)
        {
            HostPublisher.FlushFrame(nowMs);
            WorldEventSync.FlushTick(nowMs);
            CoopPresenceManager.TickOnMainThread(nowMs);
        }
        else if (RimStreamSession.IsMirrorClient)
        {
            ClientApplier.TickInspectRefresh(nowMs);
            ClientApplier.TickUiMaintenance(nowMs);
            ClientVisualTicker.UpdateOnMainThread(Time.deltaTime);
            CoopPresenceManager.TickOnMainThread(nowMs);
        }
    }

    private static void OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet)
    {
        if (packet.Type == PacketType.InspectRefreshRequest)
        {
            HostPublisher.HandleInspectRefreshRequest(peer, packet.Payload);
        }
    }

    private static void OnClientPacketReceived(WelcomePayload welcome, IncomingPacket packet)
    {
        if (MirrorWorldBootstrap.IsMirrorWorldReady || MirrorWorldBootstrap.IsReplayingDeferredUpdates)
            ClientApplier.HandlePacket(welcome.HostEpoch, packet);
    }

    private static void OnClientDisconnected(int _)
    {
        ClientApplier.Reset();
        ClientVisualTicker.Reset();
        WorldEventSync.Reset();
        CoopPresenceManager.Reset();
    }

    private static void OnClientAuthenticated(WelcomePayload _)
    {
        ClientApplier.Reset();
        ClientVisualTicker.Reset();
        WorldEventSync.Reset();
        CoopPresenceManager.Reset();
    }
}

/// <summary>
/// Harmony hooks that observe authoritative Host mutations (GenSpawn, DeSpawn,
/// TerrainGrid, RoofGrid, FogGrid, DesignationManager) and pump M3 on UIRootOnGUI.
/// Zero overhead in single-player or when no Mirror Client is authenticated.
/// </summary>
public static class MirrorSyncPatches
{
    private static bool _patched;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        MirrorSyncRuntime.EnsureWired();

        var updatePlay = AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay));
        if (updatePlay != null)
        {
            harmony.Patch(updatePlay, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Game_UpdatePlay_Postfix)));
        }

        var mapGui = AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs));
        if (mapGui != null)
        {
            harmony.Patch(mapGui, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(MapInterface_BeforeMainTabs_Postfix)));
        }

        var spawn = AccessTools.Method(
            typeof(GenSpawn),
            nameof(GenSpawn.Spawn),
            new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) });
        if (spawn != null)
        {
            harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(GenSpawn_Spawn_Postfix)));
        }

        var despawn = AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn), new[] { typeof(DestroyMode) });
        if (despawn != null)
        {
            harmony.Patch(despawn, prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Thing_DeSpawn_Prefix)));
        }

        var splitOff = AccessTools.Method(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) });
        if (splitOff != null)
        {
            harmony.Patch(splitOff, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Thing_StackMutated_Postfix)));
        }

        var absorbStack = AccessTools.Method(typeof(Thing), nameof(Thing.TryAbsorbStack), new[] { typeof(Thing), typeof(bool) });
        if (absorbStack != null)
        {
            harmony.Patch(absorbStack, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Thing_StackMutated_Postfix)));
        }

        var setFaction = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SetFaction), new[] { typeof(Faction), typeof(Pawn) });
        if (setFaction != null)
        {
            harmony.Patch(setFaction, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Thing_SetFaction_Postfix)));
        }

        var setFactionDirect = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SetFactionDirect), new[] { typeof(Faction) });
        if (setFactionDirect != null)
        {
            harmony.Patch(setFactionDirect, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Thing_SetFaction_Postfix)));
        }

        // FIX-C14: Also push Pawn guest/prisoner/slave and Overseer direct-relation transitions immediately from Host
        var setGuestStatus = AccessTools.DeclaredMethod(
            typeof(Pawn_GuestTracker),
            nameof(Pawn_GuestTracker.SetGuestStatus),
            new[] { typeof(Faction), typeof(GuestStatus) });
        if (setGuestStatus != null)
        {
            harmony.Patch(
                setGuestStatus,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_GuestTracker_SetGuestStatus_Postfix)));
        }

        var addDirectRel = AccessTools.DeclaredMethod(
            typeof(Pawn_RelationsTracker),
            nameof(Pawn_RelationsTracker.AddDirectRelation),
            new[] { typeof(PawnRelationDef), typeof(Pawn) });
        if (addDirectRel != null)
        {
            harmony.Patch(
                addDirectRel,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_RelationsTracker_Mutated_Postfix)));
        }

        var remDirectRel = AccessTools.DeclaredMethod(
            typeof(Pawn_RelationsTracker),
            nameof(Pawn_RelationsTracker.RemoveDirectRelation),
            new[] { typeof(PawnRelationDef), typeof(Pawn) });
        if (remDirectRel != null)
        {
            harmony.Patch(
                remDirectRel,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_RelationsTracker_Mutated_Postfix)));
        }

        var setTerrain = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain), new[] { typeof(IntVec3), typeof(TerrainDef) });
        if (setTerrain != null)
        {
            harmony.Patch(setTerrain, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_SetTerrain_Postfix)));
        }

        var setFoundation = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetFoundation), new[] { typeof(IntVec3), typeof(TerrainDef) });
        if (setFoundation != null)
        {
            harmony.Patch(setFoundation, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_SetFoundation_Postfix)));
        }

        var removeFoundation = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveFoundation), new[] { typeof(IntVec3), typeof(bool) });
        if (removeFoundation != null)
        {
            harmony.Patch(removeFoundation, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_RemoveFoundation_Postfix)));
        }

        var setRoof = AccessTools.Method(typeof(RoofGrid), nameof(RoofGrid.SetRoof), new[] { typeof(IntVec3), typeof(RoofDef) });
        if (setRoof != null)
        {
            harmony.Patch(setRoof, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(RoofGrid_SetRoof_Postfix)));
        }

        var unfog = AccessTools.Method(typeof(FogGrid), nameof(FogGrid.Unfog), new[] { typeof(IntVec3) });
        if (unfog != null)
        {
            harmony.Patch(unfog, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(FogGrid_Unfog_Postfix)));
        }

        var refog = AccessTools.Method(typeof(FogGrid), nameof(FogGrid.Refog), new[] { typeof(CellRect) });
        if (refog != null)
        {
            harmony.Patch(refog, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(FogGrid_Refog_Postfix)));
        }

        var snowChange = AccessTools.DeclaredMethod(
            typeof(SnowGrid),
            "CheckVisualOrPathCostChange",
            new[] { typeof(IntVec3), typeof(float), typeof(float) });
        if (snowChange != null)
        {
            harmony.Patch(snowChange, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(SnowGrid_CheckVisualOrPathCostChange_Postfix)));
        }

        var messagePost = AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(Message), typeof(bool) });
        if (messagePost != null)
        {
            harmony.Patch(
                messagePost,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Messages_Message_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Messages_Message_Postfix)));
        }

        var soundOneShot = AccessTools.Method(typeof(SoundStarter), nameof(SoundStarter.PlayOneShot), new[] { typeof(SoundDef), typeof(SoundInfo) });
        if (soundOneShot != null)
        {
            harmony.Patch(soundOneShot, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(SoundStarter_PlayOneShot_Postfix)));
        }

        var addDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) });
        if (addDes != null)
        {
            harmony.Patch(addDes, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(DesignationManager_Add_Postfix)));
        }

        var remDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation), new[] { typeof(Designation) });
        if (remDes != null)
        {
            harmony.Patch(remDes, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(DesignationManager_Remove_Postfix)));
        }

        var overlayEnable = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.Enable), new[] { typeof(Thing), typeof(OverlayTypes) });
        if (overlayEnable != null)
        {
            harmony.Patch(overlayEnable, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(OverlayDrawer_Enable_Postfix)));
        }

        var overlayDisable = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.Disable), new[] { typeof(Thing), typeof(OverlayHandle?).MakeByRefType() });
        if (overlayDisable != null)
        {
            harmony.Patch(
                overlayDisable,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(OverlayDrawer_Disable_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(OverlayDrawer_Disable_Postfix)));
        }

        // Item 6: Area single-cell paint instant trigger (ZoneManager, AreaManager add/remove, Weather,
        // GameConditions, WorldObjectsHolder, and ResearchManager mutations are observed universally by
        // Universal Layer 2 HostSyncPublisher.PollCoreSubstateVersions with 0 Harmony patches).
        var areaSet = AccessTools.Method(typeof(Area), "Set", new[] { typeof(IntVec3), typeof(bool) });
        if (areaSet != null)
            harmony.Patch(areaSet, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Area_Set_Postfix)));

        // Item 9: Mirror client live Pawn job report display
        var getJobReport = AccessTools.Method(typeof(Pawn), nameof(Pawn.GetJobReport));
        if (getJobReport != null)
            harmony.Patch(getJobReport, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_GetJobReport_Postfix)));

        // Item 12: Explosion visual sync
        var doExplosion = AccessTools.Method(typeof(GenExplosion), nameof(GenExplosion.DoExplosion));
        if (doExplosion != null)
            harmony.Patch(doExplosion, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(GenExplosion_DoExplosion_Postfix)));

        // PLAY-08: Broadcast lightweight ProjectileLaunch visual events from Host so Clients render harmless flight
        var projLaunch = AccessTools.Method(
            typeof(Projectile),
            nameof(Projectile.Launch),
            new[]
            {
                typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
                typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef)
            });
        if (projLaunch != null)
            harmony.Patch(projLaunch, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Projectile_Launch_Postfix)));

        // PLAY-05: Broadcast tactical feedback flecks (FleckDefOf.FeedbackGoto / FeedbackShoot / FeedbackEquip)
        // from Host via FleckMaker.Static so Mirror Clients render green/red order feedback rings with 0 extra patch bloat
        var fleckStatic = AccessTools.DeclaredMethod(
            typeof(FleckMaker),
            nameof(FleckMaker.Static),
            new[] { typeof(Vector3), typeof(Map), typeof(FleckDef), typeof(float) });
        if (fleckStatic != null)
            harmony.Patch(fleckStatic, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(FleckMaker_Static_Postfix)));

        // Item 13: Dynamic Multi-Map lifecycle
        var addMap = AccessTools.Method(typeof(Game), nameof(Game.AddMap), new[] { typeof(Map) });
        if (addMap != null)
            harmony.Patch(addMap, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Game_AddMap_Postfix)));

        var remMap = AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap), new[] { typeof(Map), typeof(bool) });
        if (remMap != null)
            harmony.Patch(remMap, prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Game_DeinitAndRemoveMap_Prefix)));

        var preDrawPos = AccessTools.Method(typeof(PawnTweener), nameof(PawnTweener.PreDrawPosCalculation));
        if (preDrawPos != null)
        {
            harmony.Patch(preDrawPos, prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(PawnTweener_PreDrawPosCalculation_Prefix)));
        }

        var gravInspect = AccessTools.DeclaredMethod(typeof(Building_GravEngine), nameof(Building_GravEngine.Inspect), new[] { typeof(bool) });
        if (gravInspect != null)
        {
            harmony.Patch(
                gravInspect,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_GravEngine_Inspect_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_GravEngine_Inspect_Postfix)));
        }

        // ARCH-P0 KeepComps: preserve existing ThingComp instances in place during TryRefreshThingInPlace
        var initComps = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps));
        if (initComps != null)
        {
            harmony.Patch(
                initComps,
                prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;
        }

        // FIX-C11: Host authoritative comp signal, fuel & door state refresh push (works even when paused or unselected on Client)
        var broadcastSignal = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.BroadcastCompSignal), new[] { typeof(string) });
        if (broadcastSignal != null)
        {
            harmony.Patch(
                broadcastSignal,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(ThingWithComps_BroadcastCompSignal_Postfix)));
        }

        var consumeFuel = AccessTools.DeclaredMethod(typeof(CompRefuelable), nameof(CompRefuelable.ConsumeFuel), new[] { typeof(float) });
        if (consumeFuel != null)
        {
            harmony.Patch(
                consumeFuel,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(CompRefuelable_ConsumeFuel_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(CompRefuelable_ConsumeFuel_Postfix)));
        }

        var setTargetFuel = AccessTools.PropertySetter(typeof(CompRefuelable), nameof(CompRefuelable.TargetFuelLevel));
        if (setTargetFuel != null)
        {
            harmony.Patch(
                setTargetFuel,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(ThingComp_ParentMutated_Postfix)));
        }

        var notifyRepaired = AccessTools.DeclaredMethod(typeof(CompBreakdownable), nameof(CompBreakdownable.Notify_Repaired));
        if (notifyRepaired != null)
        {
            harmony.Patch(
                notifyRepaired,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(ThingComp_ParentMutated_Postfix)));
        }

        var doorOpen = AccessTools.DeclaredMethod(typeof(Building_Door), "DoorOpen", new[] { typeof(int) });
        if (doorOpen != null)
        {
            harmony.Patch(
                doorOpen,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_Door_DoorOpen_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_Door_DoorOpen_Postfix)));
        }

        var doorTryClose = AccessTools.DeclaredMethod(typeof(Building_Door), "DoorTryClose", Type.EmptyTypes);
        if (doorTryClose != null)
        {
            harmony.Patch(
                doorTryClose,
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_Door_DoorTryClose_Postfix)));
        }

        // Item 10: LetterStack, QuestManager & Dialog_NodeTree sync
        WorldEventSync.ApplyAll(harmony);
    }

    private static bool PawnTweener_PreDrawPosCalculation_Prefix(
        Pawn ___pawn,
        ref Vector3 ___tweenedPos,
        ref Vector3 ___lastTickSpringPos,
        ref int ___lastDrawFrame,
        ref int ___lastDrawTick)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || ___pawn == null) return true;
        if (___lastDrawFrame == RealTime.frameCount) return false;
        if (!MirrorSyncRuntime.ClientApplier.TrySampleInterpolatedPose(___pawn, out float x, out float z))
            return true;

        ___lastTickSpringPos = ___tweenedPos;
        ___tweenedPos = new Vector3(x, ___tweenedPos.y, z);
        ___lastDrawFrame = RealTime.frameCount;
        ___lastDrawTick = GenTicks.TicksGame;
        return false;
    }

    private static void Game_UpdatePlay_Postfix()
    {
        MirrorSyncRuntime.TickOnMainThread();
    }

    private static void GenSpawn_Spawn_Postfix(Thing __result, Map map, bool respawningAfterLoad)
    {
        if (respawningAfterLoad || __result == null || map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingSpawned(__result, map);
    }

    private static void Thing_DeSpawn_Prefix(Thing __instance, DestroyMode mode)
    {
        if (__instance == null || !__instance.Spawned || __instance.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingDespawned(__instance, __instance.Map, mode);
    }

    private static void Thing_StackMutated_Postfix(Thing __instance)
    {
        if (__instance == null || __instance is Pawn || !__instance.Spawned || __instance.Map == null) return;
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static void Thing_SetFaction_Postfix(Thing __instance)
    {
        if (__instance == null || !__instance.Spawned || __instance.Map == null) return;
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static void Pawn_GuestTracker_SetGuestStatus_Postfix(Pawn ___pawn)
    {
        if (___pawn == null || !___pawn.Spawned || ___pawn.Map == null) return;
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(___pawn, ___pawn.Map);
    }

    private static void Pawn_RelationsTracker_Mutated_Postfix(Pawn ___pawn, PawnRelationDef def, Pawn otherPawn)
    {
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (def != PawnRelationDefOf.Overseer &&
            ___pawn?.RaceProps?.IsMechanoid != true &&
            otherPawn?.RaceProps?.IsMechanoid != true)
        {
            return;
        }
        if (___pawn is { Spawned: true, Map: not null })
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(___pawn, ___pawn.Map);
        if (otherPawn is { Spawned: true, Map: not null })
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(otherPawn, otherPawn.Map);
    }

    private static void TerrainGrid_SetTerrain_Postfix(Map ___map, IntVec3 c, TerrainDef newTerr)
    {
        if (___map == null || newTerr == null || newTerr.temporary || newTerr.isFoundation) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Terrain, newTerr.defName);
    }

    private static void TerrainGrid_SetFoundation_Postfix(Map ___map, IntVec3 c, TerrainDef newTerr)
    {
        if (___map == null || newTerr == null || !newTerr.isFoundation) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Foundation, newTerr.defName, boolValue: true);
    }

    private static void TerrainGrid_RemoveFoundation_Postfix(Map ___map, IntVec3 c)
    {
        if (___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Foundation, string.Empty, boolValue: false);
    }

    private static void RoofGrid_SetRoof_Postfix(Map ___map, IntVec3 c, RoofDef def)
    {
        if (___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Roof, def?.defName ?? string.Empty);
    }

    public const long MapSoundThrottleMs = 100;
    private static readonly Dictionary<(string DefName, int X, int Z), long> LastMapSoundSentMs = new();

    public static bool ShouldPublishSnowDelta(float oldDepth, float newDepth)
    {
        return MathF.Abs(newDepth - oldDepth) >= 0.04f ||
               (newDepth <= 0f && oldDepth > 0f) ||
               (oldDepth <= 0f && newDepth > 0f);
    }

    internal static void ClearMapSoundThrottle() => LastMapSoundSentMs.Clear();

    internal static bool ShouldPublishMapSound(string? defName, int cellX, int cellZ, long nowMs)
    {
        if (string.IsNullOrEmpty(defName))
            return false;

        var key = (defName, cellX, cellZ);
        if (LastMapSoundSentMs.TryGetValue(key, out long lastMs) && nowMs - lastMs < MapSoundThrottleMs)
            return false;

        if (LastMapSoundSentMs.Count > 256)
            LastMapSoundSentMs.Clear();

        LastMapSoundSentMs[key] = nowMs;
        return true;
    }

    private static void FogGrid_Unfog_Postfix(Map ___map, IntVec3 c)
    {
        if (___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Fog, boolValue: false);
    }

    private static void FogGrid_Refog_Postfix(Map ___map, CellRect rect)
    {
        if (___map == null || !RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        int emitted = 0;
        foreach (IntVec3 c in rect)
        {
            if (emitted >= SyncWireCodec.MaxGridDeltasPerBatch) break;
            if (!c.InBounds(___map)) continue;
            MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Fog, boolValue: true);
            emitted++;
        }
    }

    private static void SnowGrid_CheckVisualOrPathCostChange_Postfix(Map ___map, IntVec3 c, float oldDepth, float newDepth)
    {
        if (___map == null || !RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!ShouldPublishSnowDelta(oldDepth, newDepth)) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Snow, floatValue: newDepth);
    }

    internal static bool ShouldSuppressHostMessageForRemotePrompt(
        bool isHost,
        bool isApplyingRemote,
        bool isCapturingHostPrompt)
    {
        return isHost && !isApplyingRemote && isCapturingHostPrompt;
    }

    private static bool Messages_Message_Prefix(Message msg)
    {
        if (!ShouldSuppressHostMessageForRemotePrompt(
                RimStreamSession.IsHost,
                MirrorSyncRuntime.IsApplyingRemote,
                RemotePromptBridge.IsCapturingHostPrompt))
        {
            return true;
        }

        if (msg != null && !string.IsNullOrWhiteSpace(msg.text))
        {
            int mapId = -1;
            if (msg.lookTargets != null && msg.lookTargets.IsValid())
                mapId = msg.lookTargets.TryGetPrimaryTarget().Map?.uniqueID ?? -1;
            RemotePromptBridge.TryRouteHostMessageToPromptPeer(msg.text, mapId);
        }
        return false;
    }

    private static void Messages_Message_Postfix(Message msg)
    {
        if (msg == null || string.IsNullOrWhiteSpace(msg.text) ||
            !RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote ||
            RemotePromptBridge.IsCapturingHostPrompt)
        {
            return;
        }

        Map? map = null;
        if (msg.lookTargets != null && msg.lookTargets.IsValid())
            map = msg.lookTargets.TryGetPrimaryTarget().Map;
        map ??= Current.Game?.CurrentMap;
        if (map == null) return;

        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            map,
            new VisualEventEntry(VisualEventKind.Message, msg.text, 0f, 0f, 1f, 0));
    }

    private static void SoundStarter_PlayOneShot_Postfix(SoundDef soundDef, SoundInfo info)
    {
        if (soundDef == null || string.IsNullOrEmpty(soundDef.defName) ||
            !RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote ||
            info.IsOnCamera || info.forcedPlayOnCamera || info.testPlay)
        {
            return;
        }

        var maker = info.Maker;
        if (!maker.IsValid || maker.Map == null || !maker.Cell.IsValid)
            return;

        if (!ShouldPublishMapSound(soundDef.defName, maker.Cell.x, maker.Cell.z, Environment.TickCount64))
            return;

        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            maker.Map,
            new VisualEventEntry(VisualEventKind.Sound, soundDef.defName, maker.Cell.x, maker.Cell.z, 1f, 0));
    }

    private static void DesignationManager_Add_Postfix(DesignationManager __instance, Designation newDes)
    {
        if (__instance?.map == null || newDes == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyDesignationChanged(__instance.map, newDes, isAdd: true);
    }

    private static void DesignationManager_Remove_Postfix(DesignationManager __instance, Designation des)
    {
        if (__instance?.map == null || des == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyDesignationChanged(__instance.map, des, isAdd: false);
    }

    private static void OverlayDrawer_Enable_Postfix(Thing thing)
    {
        if (thing == null || !thing.Spawned || thing.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.Map);
    }

    private static void OverlayDrawer_Disable_Prefix(ref OverlayHandle? handle, out bool __state)
    {
        __state = handle.HasValue;
    }

    private static void OverlayDrawer_Disable_Postfix(Thing thing, bool __state)
    {
        if (!__state || thing == null || !thing.Spawned || thing.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.Map);
    }

    private static void Area_Set_Postfix(Area __instance)
    {
        if (__instance?.Map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(__instance.Map, MapSubstateKind.Areas);
    }

    private static void Pawn_GetJobReport_Postfix(Pawn __instance, ref string __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance == null) return;
        if (MirrorSyncRuntime.ClientApplier.TryGetLiveJobReport(__instance.thingIDNumber, out string liveReport))
        {
            __result = liveReport;
        }
    }

    private static void GenExplosion_DoExplosion_Postfix(IntVec3 center, Map map, float radius, DamageDef damType)
    {
        if (map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            map,
            new VisualEventEntry(VisualEventKind.Explosion, damType?.defName ?? string.Empty, center.x, center.z, radius, 0));
    }

    private static void Game_AddMap_Postfix(Map map)
    {
        if (map == null || !RimStreamSession.IsHost) return;
        if (Current.Game?.Maps == null) return;
        if (Current.Game.Maps.Count <= 1 && Current.ProgramState != ProgramState.Playing) return;
        if (RimStreamSession.AuthenticatedPeerCount > 0)
            MirrorWorldBootstrap.ResyncAllReadyPeers();
    }

    private static void Game_DeinitAndRemoveMap_Prefix(Map map)
    {
        if (map == null || !RimStreamSession.IsHost || Current.ProgramState != ProgramState.Playing) return;
        ColonyStateSync.BroadcastMapRemoved(map.uniqueID);
    }

    private static void MapInterface_BeforeMainTabs_Postfix()
    {
        CoopPresenceManager.DrawRemoteCursorsOnGUI();
    }

    public static bool ShouldSuppressGravEngineModalOnInspect(
        bool isHost,
        int authenticatedPeerCount,
        bool isApplyingRemote,
        bool silentArg,
        bool alreadyInspected,
        bool godMode,
        out bool emitNonModalLetter)
    {
        emitNonModalLetter = false;
        if (!isHost || authenticatedPeerCount <= 0 || isApplyingRemote || silentArg || alreadyInspected)
            return false;

        emitNonModalLetter = !godMode;
        return true;
    }

    private static void Building_GravEngine_Inspect_Prefix(ref bool silent, out bool __state)
    {
        bool alreadyInspected = Find.ResearchManager?.gravEngineInspected ?? true;
        if (ShouldSuppressGravEngineModalOnInspect(
                RimStreamSession.IsHost,
                RimStreamSession.AuthenticatedPeerCount,
                MirrorSyncRuntime.IsApplyingRemote,
                silent,
                alreadyInspected,
                DebugSettings.godMode,
                out bool emitLetter))
        {
            silent = true;
            __state = emitLetter;
        }
        else
        {
            __state = false;
        }
    }

    private static void Building_GravEngine_Inspect_Postfix(Building_GravEngine __instance, bool __state)
    {
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.Research);

        if (__state && __instance != null && Find.LetterStack != null)
        {
            try
            {
                var letter = LetterMaker.MakeLetter(
                    "GravEngineInspected".Translate(),
                    "GravEngineInspectedLetterContents".Translate(),
                    LetterDefOf.PositiveEvent,
                    new LookTargets(__instance),
                    relatedFaction: null,
                    quest: null);
                Find.LetterStack.ReceiveLetter(letter);
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimStream.Sync] Failed to emit non-modal GravEngine letter: {ex.Message}");
            }
        }
    }

    public static bool ShouldPublishFuelConsumptionDelta(float previousFuel, float currentFuel, float requestedAmount)
    {
        float delta = MathF.Abs(previousFuel - currentFuel);
        if (delta <= 1e-5f)
            return false;
        if (currentFuel <= 0f || requestedAmount >= 0.5f)
            return true;
        return (int)MathF.Floor(previousFuel) != (int)MathF.Floor(currentFuel);
    }

    private static void NotifyHostBuildingOrThingMutated(Thing? thing)
    {
        if (thing == null || thing is Pawn || !thing.Spawned || thing.Map == null) return;
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.Map);
    }

    private static void ThingWithComps_BroadcastCompSignal_Postfix(ThingWithComps __instance)
    {
        NotifyHostBuildingOrThingMutated(__instance);
    }

    private static void ThingComp_ParentMutated_Postfix(ThingComp __instance)
    {
        NotifyHostBuildingOrThingMutated(__instance?.parent);
    }

    private static void CompRefuelable_ConsumeFuel_Prefix(CompRefuelable __instance, out float __state)
    {
        __state = __instance?.Fuel ?? 0f;
    }

    private static void CompRefuelable_ConsumeFuel_Postfix(CompRefuelable __instance, float amount, float __state)
    {
        if (__instance?.parent == null) return;
        if (ShouldPublishFuelConsumptionDelta(__state, __instance.Fuel, amount))
        {
            NotifyHostBuildingOrThingMutated(__instance.parent);
        }
    }

    private static void Building_Door_DoorOpen_Prefix(Building_Door __instance, out bool __state)
    {
        __state = __instance != null && __instance.Open;
    }

    private static void Building_Door_DoorOpen_Postfix(Building_Door __instance, bool __state)
    {
        if (!__state && __instance != null && __instance.Open)
        {
            NotifyHostBuildingOrThingMutated(__instance);
        }
    }

    public static bool ShouldPublishFeedbackMote(string? defName)
    {
        return !string.IsNullOrEmpty(defName) &&
               defName.StartsWith("Mote_Feedback", StringComparison.Ordinal);
    }

    public static bool ShouldPublishFeedbackFleck(string? defName)
    {
        return !string.IsNullOrEmpty(defName) &&
               (defName.StartsWith("Feedback", StringComparison.Ordinal) ||
                defName.StartsWith("Mote_Feedback", StringComparison.Ordinal));
    }

    private static void Projectile_Launch_Postfix(Projectile __instance)
    {
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (__instance == null || !__instance.Spawned || __instance.Map == null || __instance.def?.projectile == null) return;
        if (!ClientVisualTicker.TryReadProjectileFlightState(__instance, out var origin, out var dest, out int ticksToImpact))
            return;

        string payload = SyncWireCodec.PackProjectileLaunch(__instance.def.defName, dest.x, dest.z);
        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            __instance.Map,
            new VisualEventEntry(
                VisualEventKind.ProjectileLaunch,
                payload,
                origin.x,
                origin.z,
                Math.Max(1, ticksToImpact),
                0));
    }

    private static void FleckMaker_Static_Postfix(Vector3 loc, Map map, FleckDef fleckDef, float scale)
    {
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (map == null || fleckDef == null || !ShouldPublishFeedbackFleck(fleckDef.defName)) return;

        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            map,
            new VisualEventEntry(
                VisualEventKind.Fleck,
                fleckDef.defName,
                loc.x,
                loc.z,
                scale > 0f ? scale : 1f,
                0));
    }

    private static void Building_Door_DoorTryClose_Postfix(Building_Door __instance, bool __result)
    {
        if (__result)
        {
            NotifyHostBuildingOrThingMutated(__instance);
        }
    }
}
