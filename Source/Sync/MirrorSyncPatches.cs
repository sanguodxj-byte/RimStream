using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop.Sync;

/// <summary>
/// Central runtime facade for M3 incremental sync.
/// Wires into M1's RimCoopSession events idempotently so M2/M4 only need a single
/// MirrorSyncPatches.ApplyAll(harmony) call during mod initialization.
/// </summary>
public static class MirrorSyncRuntime
{
    private static bool _wired;
    private static int _remoteApplyDepth;
    private static long _remoteApplyGeneration;

    public static HostSyncPublisher HostPublisher { get; } = new();
    public static ClientSyncApplier ClientApplier { get; } = new();

    public static bool IsApplyingRemote => _remoteApplyDepth > 0;
    internal static long RemoteApplyGeneration => _remoteApplyGeneration;

    internal static void RunAsRemoteApply(Action action)
    {
        _remoteApplyGeneration++;
        UniversalGizmoInteractionObserver.InvalidatePendingDragBaseline();
        UniversalGizmoSliderSync.ResetControlDrags();
        RunWithoutRelay(action);
    }

    /// <summary>
    /// Suppresses Host-to-Client visual/message re-broadcast while rendering local-only
    /// RimCoop feedback (e.g. map pings already delivered via CoopEventKind.Ping or local UI toasts)
    /// without disturbing remote-apply generation counters.
    /// </summary>
    internal static void RunAsLocalOnlyFeedback(Action action) => RunWithoutRelay(action);

    // A visual frame is not an edit to the observed controls. Nested authoritative
    // updates still enter RunAsRemoteApply and invalidate the pending drag.
    internal static void RunVisualPlayback(Action action) => RunWithoutRelay(action);

    private static void RunWithoutRelay(Action action)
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

        RimCoopSession.HostPacketReceived += OnHostPacketReceived;
        RimCoopSession.NetworkPumped += HostPublisher.EndInspectBatch;
        RimCoopSession.ClientPacketReceived += OnClientPacketReceived;
        RimCoopSession.ClientDisconnected += OnClientDisconnected;
        RimCoopSession.ClientAuthenticated += OnClientAuthenticated;
    }

    public static void TickOnMainThread()
    {
        long tickStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            EnsureWired();
            long nowMs = NetClock.NowMs;
            if (RimCoopSession.IsHost)
            {
                if (Current.ProgramState == ProgramState.Playing)
                    Commands.RemotePromptManager.Shared.PumpMapPreviews(nowMs);
                HostPublisher.FlushFrame(nowMs);
                Commands.Task3Session.FlushHostIntentResults();
                WorldEventSync.FlushTick(nowMs);
                CoopPresenceManager.TickOnMainThread(nowMs);
            }
            else if (RimCoopSession.IsMirrorClient)
            {
                ClientApplier.TickInspectRefresh(nowMs);
                ClientApplier.TickUiMaintenance(nowMs);
                if (MirrorWorldBootstrap.IsMirrorWorldReady) ClientApplier.MapVisuals.Expire(nowMs);
                ClientVisualTicker.UpdateOnMainThread(Time.deltaTime);
                CoopPresenceManager.TickOnMainThread(nowMs);
            }
        }
        finally
        {
            if (RimCoopSession.Role != RimCoopRole.Off && !MirrorWorldBootstrap.IsMirrorWorldLoading)
            {
                Core.FrameHitchMonitor.RecordNetworkPump(
                    System.Diagnostics.Stopwatch.GetElapsedTime(tickStarted).TotalMilliseconds);
            }
        }
    }

    private static void OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet)
    {
        if (packet.Type == PacketType.InspectRefreshRequest)
        {
            HostPublisher.HandleInspectRefreshRequest(peer, packet.Payload);
            return;
        }
        HostPublisher.EndInspectBatch();

        if (packet.Type == PacketType.ReplayResumeSync)
        {
            MirrorWorldBootstrap.HandleReplayResumeOnHost(peer, packet.Payload);
            return;
        }

        if (packet.Type == PacketType.StateIntegritySync)
        {
            HandleStateIntegrityOnHost(peer, packet.Payload);
        }
    }

    private static void HandleStateIntegrityOnHost(AuthenticatedPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!RimCoopSession.IsHost || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;

        ProcessSteadyStateIntegrityPayloadOnHost(
            peer.PeerId,
            payload,
            RimCoopSession.HostEpoch,
            MirrorWorldBootstrap.CurrentWorldRevision,
            ShortDisconnectReplayService.Shared.CurrentHostStateSeq,
            Environment.TickCount64,
            static (pid, pt, bytes) => RimCoopSession.TrySendToPeer(pid, pt, bytes, dropIfFull: false),
            static (pid, reason) => MirrorWorldBootstrap.FallbackToFullSnapshotForPeer(pid, reason));
    }

    internal static bool ProcessSteadyStateIntegrityPayloadOnHost(
        int peerId,
        ReadOnlySpan<byte> payload,
        long hostEpoch,
        long worldRev,
        long currentHostStateSeq,
        long nowMs,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int, string> triggerFullSnapshotFallback)
    {
        if (!SectorIntegrityReconciler.TryPeekWireKind(payload, out var kind))
            return false;

        if (kind == StateIntegrityWireKind.SubstateDigestReport)
        {
            if (!SectorIntegrityReconciler.TryDecodeSubstateDigestReport(payload, out var subReport) || subReport == null)
                return false;
            var subMap = EntityLookup.FindMap(subReport.MapId);
            if (subMap == null || subMap.Disposed)
                return false;
            return SectorIntegrityReconciler.Shared.ReconcileMapSubstateDigestOnHost(
                peerId,
                subMap,
                subReport,
                hostEpoch,
                worldRev,
                sendToPeer);
        }

        if (kind == StateIntegrityWireKind.CompFieldForensicsReport)
        {
            if (!SectorIntegrityReconciler.TryDecodeForensicsReport(payload, out var fRep) || fRep == null)
                return false;
            var fMap = EntityLookup.FindMap(fRep.MapId);
            if (fMap == null || fMap.Disposed)
                return false;
            _ = TargetedIntegrityRepairer.Shared.HandleClientForensicsReportOnHost(
                peerId,
                fMap,
                fRep,
                hostEpoch,
                worldRev,
                fRep.AppliedStateSeq);
            return true;
        }

        if (kind is not (StateIntegrityWireKind.DigestReport or StateIntegrityWireKind.DigestReportChunk))
            return false;

        var asmStatus = SectorIntegrityReconciler.Shared.TryReceiveSteadyDigestReportOrChunk(
            peerId,
            payload,
            nowMs,
            out var report,
            out _);
        if (asmStatus is SectorIntegrityReconciler.DigestChunkAssemblyStatus.Pending
                      or SectorIntegrityReconciler.DigestChunkAssemblyStatus.DuplicateIgnored)
        {
            return true;
        }
        if (asmStatus != SectorIntegrityReconciler.DigestChunkAssemblyStatus.Complete || report == null)
            return false;

        var hostMap = EntityLookup.FindMap(report.MapId);
        if (hostMap == null || hostMap.Disposed)
            return false;

        var eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(hostMap, report, hostEpoch, worldRev, peerId);
        if (eval.Status is DigestReportEvaluationStatus.InvalidReport or DigestReportEvaluationStatus.IncomparableContext)
            return false;

        return TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
            peerId,
            hostMap,
            report,
            eval.Diffs,
            hostEpoch,
            worldRev,
            currentHostStateSeq,
            nowMs,
            sendToPeer,
            triggerFullSnapshotFallback,
            sendForensicsToPeer: (pid, payload) => sendToPeer(pid, PacketType.StateIntegritySync, payload));
    }

    private static void OnClientPacketReceived(WelcomePayload welcome, IncomingPacket packet)
    {
        if (MirrorWorldBootstrap.IsMirrorWorldReady ||
            MirrorWorldBootstrap.IsReplayingDeferredUpdates ||
            packet.Type == PacketType.ReplayResumeSync)
        {
            ClientApplier.HandlePacket(welcome.HostEpoch, packet);
        }
    }

    private static void OnClientDisconnected(int _)
    {
        if (!ShortDisconnectReplayService.Shared.HasResumableClientTicket)
        {
            ClientApplier.Reset();
            ThingScribeSerializer.ResetSessionState();
            ClientVisualTicker.Reset();
            WorldEventSync.Reset();
        }
        MapDrawRelay.ResetResources();
        CoopPresenceManager.Reset();
    }

    private static void OnClientAuthenticated(WelcomePayload _)
    {
        if (!ShortDisconnectReplayService.Shared.HasResumableClientTicket)
        {
            ClientApplier.Reset();
            ThingScribeSerializer.ResetSessionState();
            ClientVisualTicker.Reset();
            WorldEventSync.Reset();
        }
        CoopPresenceManager.Reset();
    }

    internal static void SuspendClientForResume()
    {
        SectorIntegrityReconciler.Shared.ClearClientState();
        MirrorSyncPatches.ClearMapSoundThrottle();
        MapDrawRelay.ResetResources();
        CoopPresenceManager.Reset();
    }

    internal static void ResetAll()
    {
        HostPublisher.Reset();
        ClientApplier.Reset();
        ThingScribeSerializer.ResetSessionState();
        SectorIntegrityReconciler.Shared.Reset();
        TargetedIntegrityRepairer.Shared.Reset();
        ShortDisconnectReplayService.Shared.ResetAll();
        MirrorSyncPatches.ClearMapSoundThrottle();
        MapDrawRelay.ResetResources();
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

    private static void SituationalThoughtHandler_AppendMoodThoughts_Prefix(SituationalThoughtHandler __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance?.pawn == null)
            return;
        ClientSyncApplier.FlushPendingRoomTempThoughtsForRead(__instance.pawn);
    }

    private static void ThoughtHandler_GetAllMoodThoughts_Prefix(ThoughtHandler __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || __instance?.pawn == null)
            return;
        ClientSyncApplier.FlushPendingRoomTempThoughtsForRead(__instance.pawn);
    }

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        MirrorSyncRuntime.EnsureWired();
        MapDrawRelay.Install(harmony);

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

        var setFireAtWill = AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.FireAtWill));
        if (setFireAtWill != null)
        {
            harmony.Patch(setFireAtWill, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(PawnDraftController_SetFireAtWill_Postfix)));
        }

        // Immediately flush drafted state flips (and dependent drafted gizmo/comp state) from Host to Mirror Clients.
        var setDrafted = AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted));
        if (setDrafted != null)
        {
            harmony.Patch(setDrafted, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(PawnDraftController_SetFireAtWill_Postfix)));
        }

        // T6-04: Lazily flush invalidated room-temperature / vacuum situational thoughts on first Mirror Client UI read.
        var appendMood = AccessTools.DeclaredMethod(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.AppendMoodThoughts), new[] { typeof(List<Thought>) });
        if (appendMood != null)
        {
            harmony.Patch(appendMood, prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(SituationalThoughtHandler_AppendMoodThoughts_Prefix)));
        }
        var getAllMood = AccessTools.DeclaredMethod(typeof(ThoughtHandler), nameof(ThoughtHandler.GetAllMoodThoughts), new[] { typeof(List<Thought>) });
        if (getAllMood != null)
        {
            harmony.Patch(getAllMood, prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(ThoughtHandler_GetAllMoodThoughts_Prefix)));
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

        var removeTopLayer = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTopLayer), new[] { typeof(IntVec3), typeof(bool) });
        if (removeTopLayer != null)
        {
            harmony.Patch(
                removeTopLayer,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_RemoveTopLayer_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_RemoveTopLayer_Postfix)));
        }

        var setTempTerrain = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTempTerrain), new[] { typeof(IntVec3), typeof(TerrainDef) });
        if (setTempTerrain != null)
        {
            harmony.Patch(setTempTerrain, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_SetTempTerrain_Postfix)));
        }

        var removeTempTerrain = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTempTerrain), new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
        if (removeTempTerrain != null)
        {
            harmony.Patch(
                removeTempTerrain,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_RemoveTempTerrain_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_RemoveTempTerrain_Postfix)));
        }

        var setTerrainColor = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrainColor), new[] { typeof(IntVec3), typeof(ColorDef) });
        if (setTerrainColor != null)
        {
            harmony.Patch(setTerrainColor, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_SetTerrainColor_Postfix)));
        }

        var setUnderTerrain = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetUnderTerrain), new[] { typeof(IntVec3), typeof(TerrainDef) });
        if (setUnderTerrain != null)
        {
            harmony.Patch(setUnderTerrain, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(TerrainGrid_SetUnderTerrain_Postfix)));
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

        var sandChange = AccessTools.DeclaredMethod(
            typeof(SandGrid),
            "CheckVisualOrPathCostChange",
            new[] { typeof(IntVec3), typeof(float), typeof(float) });
        if (sandChange != null)
        {
            harmony.Patch(sandChange, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(SandGrid_CheckVisualOrPathCostChange_Postfix)));
        }

        var setPolluted = AccessTools.DeclaredMethod(
            typeof(PollutionGrid),
            nameof(PollutionGrid.SetPolluted),
            new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
        if (setPolluted != null)
        {
            harmony.Patch(
                setPolluted,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(PollutionGrid_SetPolluted_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(PollutionGrid_SetPolluted_Postfix)));
        }

        var setDeepResource = AccessTools.DeclaredMethod(
            typeof(DeepResourceGrid),
            nameof(DeepResourceGrid.SetAt),
            new[] { typeof(IntVec3), typeof(ThingDef), typeof(int) });
        if (setDeepResource != null)
        {
            harmony.Patch(
                setDeepResource,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(DeepResourceGrid_SetAt_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(DeepResourceGrid_SetAt_Postfix)));
        }

        var changePaint = AccessTools.DeclaredMethod(typeof(Building), nameof(Building.ChangePaint), new[] { typeof(ColorDef) });
        if (changePaint != null)
        {
            harmony.Patch(changePaint, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Building_ChangePaint_Postfix)));
        }

        var glowerUpdateLit = AccessTools.DeclaredMethod(typeof(CompGlower), nameof(CompGlower.UpdateLit), new[] { typeof(Map) });
        if (glowerUpdateLit != null)
        {
            harmony.Patch(
                glowerUpdateLit,
                prefix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(CompGlower_UpdateLit_Prefix)),
                postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(CompGlower_UpdateLit_Postfix)));
        }

        var styleChanged = AccessTools.DeclaredMethod(typeof(Pawn_StyleTracker), nameof(Pawn_StyleTracker.Notify_StyleItemChanged));
        if (styleChanged != null)
        {
            harmony.Patch(styleChanged, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_StyleTracker_VisualChanged_Postfix)));
        }

        var finalizeHairColor = AccessTools.DeclaredMethod(typeof(Pawn_StyleTracker), nameof(Pawn_StyleTracker.FinalizeHairColor));
        if (finalizeHairColor != null)
        {
            harmony.Patch(finalizeHairColor, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(Pawn_StyleTracker_VisualChanged_Postfix)));
        }

        var implantXeno = AccessTools.DeclaredMethod(typeof(GeneUtility), nameof(GeneUtility.ImplantXenogermItem), new[] { typeof(Pawn), typeof(Xenogerm) });
        if (implantXeno != null)
        {
            harmony.Patch(implantXeno, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(GeneUtility_ImplantXenogermItem_Postfix)));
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

        // A single creation hook covers static feedback and thrown particles.
        var createFleck = AccessTools.DeclaredMethod(typeof(FleckManager), nameof(FleckManager.CreateFleck),
            [typeof(FleckCreationData)]);
        if (createFleck != null)
            harmony.Patch(createFleck, postfix: new HarmonyMethod(typeof(MirrorSyncPatches), nameof(FleckCreated)));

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

        // R625: Force explicit scalar emission during network delta / targeted-repair / ITab / dialog Scribe packets
        // so asymmetric Host vs Client local ModSettings defaults passed to Scribe_Values.Look(..., defaultValue)
        // never omit elements that match the sender's local ModSettings default.
        ApplyExplicitScribeValuePatches(harmony);

        // Item 10: LetterStack, QuestManager & Dialog_NodeTree sync
        WorldEventSync.ApplyAll(harmony);
    }

    private static readonly Type[] ExplicitNetworkScribeValueTypes =
    [
        typeof(bool),
        typeof(int),
        typeof(float),
        typeof(double),
        typeof(long),
        typeof(short),
        typeof(byte),
        typeof(sbyte),
        typeof(uint),
        typeof(ulong),
        typeof(ushort),
        typeof(IntVec3),
        typeof(Rot4),
        typeof(Color),
        typeof(ColorInt),
        typeof(Vector2),
        typeof(Vector3)
    ];

    internal static void ApplyExplicitScribeValuePatches(Harmony harmony)
    {
        var openLook = typeof(Scribe_Values)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .FirstOrDefault(m => m.Name == nameof(Scribe_Values.Look) && m.IsGenericMethodDefinition && m.GetParameters().Length == 4);
        if (openLook == null)
            return;

        var prefixMethod = typeof(MirrorSyncPatches).GetMethod(
            nameof(ScribeValues_Look_ForceExplicitOnNetworkSync_Prefix),
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        if (prefixMethod == null)
            return;

        var prefix = new HarmonyMethod(prefixMethod);
        for (int i = 0; i < ExplicitNetworkScribeValueTypes.Length; i++)
        {
            try
            {
                var closed = openLook.MakeGenericMethod(ExplicitNetworkScribeValueTypes[i]);
                var existing = Harmony.GetPatchInfo(closed);
                if (existing?.Prefixes != null && existing.Prefixes.Any(p => p.PatchMethod == prefixMethod))
                    continue;
                harmony.Patch(closed, prefix: prefix);
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.Serialization,
                    $"MirrorSyncPatches.ExplicitScribeValues.{ExplicitNetworkScribeValueTypes[i].Name}",
                    ex);
            }
        }
    }

    internal static void ScribeValues_Look_ForceExplicitOnNetworkSync_Prefix(ref bool forceSave)
    {
        if (ThingScribeSerializer.ForceExplicitScribeValuesDepth > 0 && Scribe.mode == LoadSaveMode.Saving)
            forceSave = true;
    }

    private static bool PawnTweener_PreDrawPosCalculation_Prefix(
        Pawn ___pawn,
        ref Vector3 ___tweenedPos,
        ref Vector3 ___lastTickSpringPos,
        ref int ___lastDrawFrame,
        ref int ___lastDrawTick)
    {
        if (___pawn == null) return true;
        if (RimCoopSession.IsHost &&
            UniversalDirectMotionRelay.TryGetHostAuthoritativeDirectPose(___pawn, NetClock.NowMs, out float hx, out float hz))
        {
            ___lastTickSpringPos = ___tweenedPos;
            ___tweenedPos = new Vector3(hx, ___tweenedPos.y, hz);
            ___lastDrawFrame = RealTime.frameCount;
            ___lastDrawTick = GenTicks.TicksGame;
            return false;
        }
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;
        if (UniversalDirectMotionRelay.ShouldBypassRemotePoseOverride(___pawn, NetClock.NowMs))
            return true;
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
        if (__result is MoteText text && RimCoopSession.IsHost && !MirrorSyncRuntime.IsApplyingRemote &&
            MapParticles.Capture(text) is { } entry)
            MirrorSyncRuntime.HostPublisher.NotifyParticle(map, entry);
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
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static void Thing_SetFaction_Postfix(Thing __instance)
    {
        if (__instance == null || !__instance.Spawned || __instance.Map == null) return;
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static void Pawn_GuestTracker_SetGuestStatus_Postfix(Pawn ___pawn)
    {
        if (___pawn == null || !___pawn.Spawned || ___pawn.Map == null) return;
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(___pawn, ___pawn.Map);
    }

    private static void Pawn_RelationsTracker_Mutated_Postfix(Pawn ___pawn, PawnRelationDef def, Pawn otherPawn)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || Current.ProgramState != ProgramState.Playing) return;
        bool pawnSpawned = ___pawn is { Spawned: true, Map: not null };
        bool otherSpawned = otherPawn is { Spawned: true, Map: not null };
        if (!pawnSpawned && !otherSpawned) return;

        bool isOverseerOrMech = (def != null && def == PawnRelationDefOf.Overseer) ||
            ___pawn?.RaceProps?.IsMechanoid == true ||
            otherPawn?.RaceProps?.IsMechanoid == true;
        var playerFaction = Faction.OfPlayerSilentFail;
        bool isColonyRelevant =
            (playerFaction != null && (___pawn?.Faction == playerFaction || otherPawn?.Faction == playerFaction)) ||
            ___pawn?.IsPrisonerOfColony == true ||
            otherPawn?.IsPrisonerOfColony == true;
        if (!isOverseerOrMech && !isColonyRelevant)
            return;
        if (___pawn is { Spawned: true, Map: { } pawnMap })
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(___pawn, pawnMap);
        if (otherPawn is { Spawned: true, Map: { } otherMap })
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(otherPawn, otherMap);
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

    private static void TerrainGrid_RemoveTopLayer_Prefix(TerrainGrid __instance, Map ___map, IntVec3 c, out bool __state)
    {
        // Only emit TerrainRemoveTopLayer when RemoveTopLayer actually pops topGrid -> underGrid
        // (it returns early via RemoveTempTerrain or RemoveFoundation when temp/foundation is active).
        __state = RimCoopSession.IsHost &&
                  !MirrorSyncRuntime.IsApplyingRemote &&
                  ___map != null &&
                  c.InBounds(___map) &&
                  __instance.TempTerrainAt(c) == null &&
                  __instance.UnderTerrainAt(c) != null;
    }

    private static void TerrainGrid_RemoveTopLayer_Postfix(Map ___map, IntVec3 c, bool __state)
    {
        if (!__state || ___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.TerrainRemoveTopLayer, string.Empty);
    }

    private static void TerrainGrid_SetTempTerrain_Postfix(Map ___map, IntVec3 c, TerrainDef newTerr)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || ___map == null || newTerr == null || !newTerr.temporary) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.TempTerrain, newTerr.defName);
    }

    private static void TerrainGrid_RemoveTempTerrain_Prefix(TerrainGrid __instance, Map ___map, IntVec3 c, out bool __state)
    {
        __state = RimCoopSession.IsHost &&
                  !MirrorSyncRuntime.IsApplyingRemote &&
                  ___map != null &&
                  c.InBounds(___map) &&
                  __instance.TempTerrainAt(c) != null;
    }

    private static void TerrainGrid_RemoveTempTerrain_Postfix(Map ___map, IntVec3 c, bool preventDestroyEffects, bool __state)
    {
        if (!__state || ___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.TempTerrainRemove, string.Empty, boolValue: preventDestroyEffects);
    }

    private static void TerrainGrid_SetTerrainColor_Postfix(Map ___map, IntVec3 c, ColorDef? color)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || ___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.TerrainColor, color?.defName ?? string.Empty);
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
        if (___map == null || !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        int emitted = 0;
        foreach (IntVec3 c in rect)
        {
            if (emitted >= HostSyncPublisher.MaxPendingGridDeltasPerMap) break;
            if (!c.InBounds(___map)) continue;
            MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Fog, boolValue: true);
            emitted++;
        }
    }

    private static void SnowGrid_CheckVisualOrPathCostChange_Postfix(Map ___map, IntVec3 c, float oldDepth, float newDepth)
    {
        if (___map == null || !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!ShouldPublishSnowDelta(oldDepth, newDepth)) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Snow, floatValue: newDepth);
    }

    private static void SandGrid_CheckVisualOrPathCostChange_Postfix(Map ___map, IntVec3 c, float oldDepth, float newDepth)
    {
        if (___map == null || !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!ShouldPublishSnowDelta(oldDepth, newDepth)) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.Sand, floatValue: newDepth);
    }

    private static void TerrainGrid_SetUnderTerrain_Postfix(Map ___map, IntVec3 c, TerrainDef newTerr)
    {
        if (___map == null || newTerr == null || !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.UnderTerrain, newTerr.defName);
    }

    private static void PollutionGrid_SetPolluted_Prefix(BoolGrid? ___grid, Map? ___map, IntVec3 cell, bool isPolluted, out bool __state)
    {
        __state = RimCoopSession.IsHost &&
                  !MirrorSyncRuntime.IsApplyingRemote &&
                  ___map != null &&
                  ___grid != null &&
                  cell.InBounds(___map) &&
                  ___grid[cell] != isPolluted;
    }

    private static void PollutionGrid_SetPolluted_Postfix(Map? ___map, IntVec3 cell, bool isPolluted, bool __state)
    {
        if (!__state || ___map == null) return;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, cell, GridDeltaKind.Pollution, boolValue: isPolluted);
    }

    private static void DeepResourceGrid_SetAt_Prefix(
        Map? ___map,
        ushort[]? ___defGrid,
        ushort[]? ___countGrid,
        IntVec3 c,
        ThingDef? def,
        int count,
        out bool __state)
    {
        __state = false;
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote ||
            ___map == null || ___defGrid == null || ___countGrid == null || !c.InBounds(___map))
            return;
        int clamped = Math.Clamp(count, 0, ushort.MaxValue);
        ushort newHash = clamped == 0 ? (ushort)0 : (def?.shortHash ?? 0);
        int idx = ___map.cellIndices.CellToIndex(c);
        __state = idx >= 0 && idx < ___defGrid.Length && idx < ___countGrid.Length &&
                  (___defGrid[idx] != newHash || ___countGrid[idx] != (ushort)clamped);
    }

    private static void DeepResourceGrid_SetAt_Postfix(Map? ___map, IntVec3 c, ThingDef? def, int count, bool __state)
    {
        if (!__state || ___map == null) return;
        int clamped = Math.Clamp(count, 0, ushort.MaxValue);
        string defName = clamped > 0 && def != null ? (def.defName ?? string.Empty) : string.Empty;
        MirrorSyncRuntime.HostPublisher.NotifyGridChanged(___map, c, GridDeltaKind.DeepResource, defName: defName, floatValue: clamped);
    }

    private static void Building_ChangePaint_Postfix(Building? __instance)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (__instance != null && __instance.Spawned && __instance.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance, __instance.Map);
    }

    private static void CompGlower_UpdateLit_Prefix(CompGlower? __instance, out bool __state)
    {
        __state = __instance != null && __instance.Glows;
    }

    private static void CompGlower_UpdateLit_Postfix(CompGlower? __instance, Map? map, bool __state)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || __instance == null) return;
        if (__instance.Glows == __state) return;
        var parent = __instance.parent;
        var targetMap = map ?? parent?.Map;
        if (parent != null && parent.Spawned && targetMap != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(parent, targetMap);
    }

    private static void Pawn_StyleTracker_VisualChanged_Postfix(Pawn? ___pawn)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (___pawn != null && ___pawn.Spawned && ___pawn.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(___pawn, ___pawn.Map);
    }

    private static void GeneUtility_ImplantXenogermItem_Postfix(Pawn? pawn)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (pawn != null && pawn.Spawned && pawn.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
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
                RimCoopSession.IsHost,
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

    private const string CriticalAlertTemplateSentinel = "__RIMCOOP_ALERT__";
    private static LoadedLanguage? _cachedCriticalAlertLang;
    private static string _cachedCriticalAlertPrefix = string.Empty;
    private static string _cachedCriticalAlertSuffix = string.Empty;

    internal static bool IsCriticalAlertBroadcastMessage(Message? msg, string? templateOverride = null)
    {
        if (msg == null || string.IsNullOrEmpty(msg.text))
            return false;
        if (templateOverride == null && msg.def != MessageTypeDefOf.ThreatBig)
            return false;

        string prefix;
        string suffix;
        if (templateOverride != null)
        {
            int idx = templateOverride.IndexOf(CriticalAlertTemplateSentinel, StringComparison.Ordinal);
            if (idx < 0) return false;
            prefix = templateOverride[..idx];
            suffix = templateOverride[(idx + CriticalAlertTemplateSentinel.Length)..];
        }
        else
        {
            var lang = LanguageDatabase.activeLanguage;
            if (lang == null) return false;
            if (!ReferenceEquals(lang, _cachedCriticalAlertLang))
            {
                string rendered = "MessageCriticalAlert".Translate(CriticalAlertTemplateSentinel);
                int idx = rendered.IndexOf(CriticalAlertTemplateSentinel, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    _cachedCriticalAlertPrefix = rendered[..idx];
                    _cachedCriticalAlertSuffix = rendered[(idx + CriticalAlertTemplateSentinel.Length)..];
                }
                else
                {
                    _cachedCriticalAlertPrefix = string.Empty;
                    _cachedCriticalAlertSuffix = string.Empty;
                }
                _cachedCriticalAlertLang = lang;
            }
            prefix = _cachedCriticalAlertPrefix;
            suffix = _cachedCriticalAlertSuffix;
        }

        if (prefix.Length == 0 && suffix.Length == 0)
            return false;
        return msg.text.Length > prefix.Length + suffix.Length &&
               msg.text.StartsWith(prefix, StringComparison.Ordinal) &&
               msg.text.EndsWith(suffix, StringComparison.Ordinal);
    }

    private const string LocalMessageTemplateSentinel = "__RIMCOOP_LOCAL_MSG__";

    private static readonly string[] LocalPlayerExactMessageKeys =
    {
        "StorageSettingsCopiedToClipboard",
        "StorageSettingsPastedFromClipboard",
        "ColorCopiedSuccessfully",
        "ColorPastedSuccessfully",
        "AdaptiveTutorIsReset",
        "NameInvalid"
    };

    private static readonly string[] LocalPlayerPositionalTemplateKeys =
    {
        "MessageScreenshotSavedAs",
        "SavedAs",
        "KeyBindingOverwritten",
        "MessageTranslationReportSaved",
        "MessageTranslationFilesCleanupDone"
    };

    private static readonly string[] LocalPlayerStaticExactLiterals =
    {
        "Copied to clipboard",
        "Modified data copied to clipboard.",
        "Copied table data to clipboard in CSV format."
    };

    private static LoadedLanguage? _cachedLocalInputMessagesLang;
    private static HashSet<string>? _cachedLocalInputExact;
    private static List<(string Prefix, string Suffix)>? _cachedLocalInputTemplates;

    private static bool TrySplitTemplateSentinel(string rendered, string sentinel, out string prefix, out string suffix)
    {
        int idx = rendered.IndexOf(sentinel, StringComparison.Ordinal);
        if (idx < 0)
        {
            prefix = string.Empty;
            suffix = string.Empty;
            return false;
        }
        prefix = rendered[..idx];
        suffix = rendered[(idx + sentinel.Length)..];
        return prefix.Length > 0 || suffix.Length > 0;
    }

    private static bool MatchesTemplatePrefixSuffix(string text, string prefix, string suffix)
    {
        return (prefix.Length > 0 || suffix.Length > 0) &&
               text.Length > prefix.Length + suffix.Length &&
               text.StartsWith(prefix, StringComparison.Ordinal) &&
               text.EndsWith(suffix, StringComparison.Ordinal);
    }

    private static void EnsureLocalInputMessageCache(LoadedLanguage lang)
    {
        if (ReferenceEquals(lang, _cachedLocalInputMessagesLang))
            return;

        var exact = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in LocalPlayerExactMessageKeys)
        {
            if (!key.CanTranslate()) continue;
            string rendered = key.Translate().Resolve();
            if (!string.IsNullOrEmpty(rendered))
                exact.Add(rendered);
        }

        var templates = new List<(string Prefix, string Suffix)>();
        foreach (string key in LocalPlayerPositionalTemplateKeys)
        {
            if (!key.CanTranslate()) continue;
            string rendered = key.Translate(LocalMessageTemplateSentinel).Resolve();
            if (TrySplitTemplateSentinel(rendered, LocalMessageTemplateSentinel, out string prefix, out string suffix))
                templates.Add((prefix, suffix));
        }

        if ("XenogermTemplateSaved".CanTranslate())
        {
            string rendered = "XenogermTemplateSaved".Translate(LocalMessageTemplateSentinel.Named("NAME")).Resolve();
            if (TrySplitTemplateSentinel(rendered, LocalMessageTemplateSentinel, out string prefix, out string suffix))
                templates.Add((prefix, suffix));
        }

        if ("GrabbedColor".CanTranslate())
        {
            string rendered = "GrabbedColor".Translate().Resolve();
            if (!string.IsNullOrEmpty(rendered))
                templates.Add((rendered + ": ", string.Empty));
        }

        _cachedLocalInputExact = exact;
        _cachedLocalInputTemplates = templates;
        _cachedLocalInputMessagesLang = lang;
    }

    internal static bool IsLocalPlayerInputMessage(
        Message? msg,
        IEnumerable<string>? exactOverrides = null,
        IEnumerable<string>? templateOverrides = null)
    {
        if (msg == null) return false;

        var def = msg.def;
        if (def != null &&
            (def == MessageTypeDefOf.RejectInput ||
             def == MessageTypeDefOf.CautionInput ||
             def == MessageTypeDefOf.SilentInput ||
             def.defName is "RejectInput" or "CautionInput" or "SilentInput"))
        {
            return true;
        }

        if (string.IsNullOrEmpty(msg.text))
            return false;

        foreach (string literal in LocalPlayerStaticExactLiterals)
        {
            if (string.Equals(msg.text, literal, StringComparison.Ordinal))
                return true;
        }

        if (exactOverrides != null || templateOverrides != null)
        {
            if (exactOverrides != null)
            {
                foreach (string exact in exactOverrides)
                {
                    if (!string.IsNullOrEmpty(exact) && string.Equals(msg.text, exact, StringComparison.Ordinal))
                        return true;
                }
            }
            if (templateOverrides != null)
            {
                foreach (string tpl in templateOverrides)
                {
                    if (!string.IsNullOrEmpty(tpl) &&
                        TrySplitTemplateSentinel(tpl, LocalMessageTemplateSentinel, out string prefix, out string suffix) &&
                        MatchesTemplatePrefixSuffix(msg.text, prefix, suffix))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        var lang = LanguageDatabase.activeLanguage;
        if (lang == null) return false;
        EnsureLocalInputMessageCache(lang);

        if (_cachedLocalInputExact != null && _cachedLocalInputExact.Contains(msg.text))
            return true;

        if (_cachedLocalInputTemplates != null)
        {
            foreach (var (prefix, suffix) in _cachedLocalInputTemplates)
            {
                if (MatchesTemplatePrefixSuffix(msg.text, prefix, suffix))
                    return true;
            }
        }

        return false;
    }

    private static void Messages_Message_Postfix(Message msg)
    {
        if (msg == null || string.IsNullOrWhiteSpace(msg.text) ||
            !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote ||
            RemotePromptBridge.IsCapturingHostPrompt ||
            IsLocalPlayerInputMessage(msg) ||
            IsCriticalAlertBroadcastMessage(msg))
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

    private static void PawnDraftController_SetFireAtWill_Postfix(Pawn_DraftController __instance)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || RimCoopSession.AuthenticatedPeerCount <= 0)
            return;
        var pawn = __instance?.pawn;
        if (pawn != null && pawn.Spawned && pawn.Map != null)
        {
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static void SoundStarter_PlayOneShot_Postfix(SoundDef soundDef, SoundInfo info)
    {
        if (!UnityData.IsInMainThread ||
            soundDef == null || soundDef.sustain || string.IsNullOrEmpty(soundDef.defName) ||
            !RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote ||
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

    internal static bool ShouldPublishExplosionVisual(bool isHost, bool isApplyingRemote, Map? map, bool doVisualEffects) =>
        isHost && !isApplyingRemote && map != null && doVisualEffects;

    private static void GenExplosion_DoExplosion_Postfix(IntVec3 center, Map map, float radius, DamageDef damType, bool doVisualEffects)
    {
        if (!ShouldPublishExplosionVisual(RimCoopSession.IsHost, MirrorSyncRuntime.IsApplyingRemote, map, doVisualEffects))
            return;
        MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(
            map,
            new VisualEventEntry(VisualEventKind.Explosion, damType?.defName ?? string.Empty, center.x, center.z, radius, 0));
    }

    public static bool ShouldResyncPeersOnMapAdded(
        bool isHost,
        int authenticatedPeerCount,
        int mapCount,
        ProgramState programState,
        LoadSaveMode scribeMode,
        bool hostTrackingCurrentGame)
    {
        if (!isHost || authenticatedPeerCount <= 0 || scribeMode != LoadSaveMode.Inactive)
            return false;
        if (hostTrackingCurrentGame)
            return true;
        return mapCount > 1 || programState == ProgramState.Playing;
    }

    private static void Game_AddMap_Postfix(Map map)
    {
        if (map == null || Current.Game?.Maps == null) return;
        if (ShouldResyncPeersOnMapAdded(
                RimCoopSession.IsHost,
                RimCoopSession.AuthenticatedPeerCount,
                Current.Game.Maps.Count,
                Current.ProgramState,
                Scribe.mode,
                MirrorWorldBootstrap.IsHostTrackingCurrentGame))
        {
            if (map.wasSpawnedViaGravShipLanding || map.uniqueID < 0)
                MirrorWorldBootstrap.ResyncAllReadyPeers();
            else
                MirrorWorldBootstrap.RequestIncrementalAddMapForReadyPeers(map.uniqueID);
        }
    }

    private static void Game_DeinitAndRemoveMap_Prefix(Map map)
    {
        if (map == null || !RimCoopSession.IsHost || Current.ProgramState != ProgramState.Playing) return;
        if (Current.Game?.Maps?.Contains(map) != true) return;
        MirrorSyncRuntime.HostPublisher.NotifyMapRemoved(map.uniqueID);
        ColonyStateSync.BroadcastMapRemoved(map.uniqueID);
    }

    private static void MapInterface_BeforeMainTabs_Postfix()
    {
        UI.MirrorPlaceholderRenderer.DrawActivePlaceholdersOnGUI();
        CoopPresenceManager.DrawRemoteCursorsOnGUI();
        UI.RimCoopPingOverlay.DrawActivePingsOnGUI();
        Task3Session.Pump();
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
                RimCoopSession.IsHost,
                RimCoopSession.AuthenticatedPeerCount,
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
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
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
                Log.Warning($"[RimCoop.Sync] Failed to emit non-modal GravEngine letter: {ex.Message}");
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
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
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
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (__instance == null || !__instance.Spawned || __instance.Map == null || __instance.def?.projectile == null) return;
        if (!ClientVisualTicker.TryReadProjectileFlightState(__instance, out var origin, out var dest, out int ticksToImpact))
            return;

        string? serializedXml = null;
        if (ClientVisualTicker.NeedsSerializedLaunchState(__instance.GetType()))
        {
            if (Scribe.mode != LoadSaveMode.Inactive ||
                !ThingScribeSerializer.TrySerializeThing(__instance, out string xml) ||
                string.IsNullOrEmpty(xml))
            {
                return;
            }
            serializedXml = xml;
        }

        string payload = SyncWireCodec.PackProjectileLaunch(__instance.def.defName, dest.x, dest.z, serializedXml);
        if (System.Text.Encoding.UTF8.GetByteCount(payload) > SyncWireCodec.MaxProjectileLaunchPayloadBytes)
            return;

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

    private static void FleckCreated(FleckManager __instance, FleckCreationData __0)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || !UnityData.IsInMainThread ||
            __instance.parent is not { } map || __0.def?.defName is not { } name) return;
        var pos = __0.spawnPosition;
        if (ShouldPublishFeedbackFleck(name))
            MirrorSyncRuntime.HostPublisher.NotifyVisualEvent(map,
                new(VisualEventKind.Fleck, name, pos.x, pos.z, __0.scale, 0));
        else if (MapParticles.Supports(name))
            MirrorSyncRuntime.HostPublisher.NotifyParticle(map, MapParticles.Capture(__0));
    }

    private static void Building_Door_DoorTryClose_Postfix(Building_Door __instance, bool __result)
    {
        if (__result)
        {
            NotifyHostBuildingOrThingMutated(__instance);
        }
    }
}
