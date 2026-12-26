using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;


/// <summary>
/// ColonyStateSync outbound packet emission, Host echo suppression rules, and post-mutation broadcast hooks.
/// </summary>
public static partial class ColonyStateSync
{

    internal static bool ShouldEchoAfterHostApply(in ColonyStateActionPayload act, int broadcastsEmittedDuringApply)
    {
        // If the authoritative Host execution already fired its own Harmony Postfix broadcast, never double-send.
        if (broadcastsEmittedDuringApply > 0)
            return false;

        // HostOnly UniversalActionRelay calls run exclusively on Host; clients must not receive dead echoes.
        if (act.Kind == ColonyStateActionKind.UniversalMethodRelay && act.IntParam == (int)RelayMode.HostOnly)
            return false;

        return act.Kind is not (ColonyStateActionKind.BillStackScribe
            or ColonyStateActionKind.StorageSettingsScribe
            or ColonyStateActionKind.ChoiceLetterOption
            or ColonyStateActionKind.CaravanStartPath
            or ColonyStateActionKind.RemoveMap
            or ColonyStateActionKind.GrowthMomentChoices
            or ColonyStateActionKind.UniversalOrderedJob
            or ColonyStateActionKind.AgentModAction);
    }

    public static void BroadcastMapRemoved(int mapId)
    {
        if (!CanBroadcastFromHost) return;
        BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch, mapId, 0,
            ColonyStateActionKind.RemoveMap, mapId, 0, string.Empty, string.Empty));
    }

    internal static void NotifyBillStackMutated(BillStack stack) => BillStack_Mutated_Postfix(stack);

    internal static bool ShouldDeferAddBillBroadcast(Bill? bill)
    {
        return bill is Bill_Medical { recipe.targetsBodyPart: true, Part: null };
    }

    private static void BillStack_AddBill_Postfix(BillStack __instance, Bill bill)
    {
        if (ShouldDeferAddBillBroadcast(bill))
            return;
        BillStack_Mutated_Postfix(__instance);
    }

    private static void BillMedical_SetPart_Postfix(Bill_Medical __instance)
    {
        if (__instance?.billStack != null)
            BillStack_Mutated_Postfix(__instance.billStack);
    }

    private static void BillStack_Mutated_Postfix(BillStack __instance)
    {
        if (_suppressBillStackMutation || MirrorSyncRuntime.IsApplyingRemote || __instance?.billGiver is not Thing giverThing || !giverThing.Spawned || giverThing.Map == null)
            return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (MirrorPartialStateGuard.TryBlockAndRollbackClientBillStackEdit(giverThing, __instance))
                return;
            if (ThingScribeSerializer.TrySerializeExposable(__instance, out string xml))
            {
                if (SendClientStateAction(giverThing.Map.uniqueID, ColonyStateActionKind.BillStackScribe, giverThing.thingIDNumber, 0, string.Empty, xml))
                    MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(giverThing.thingIDNumber, 1500);
            }
        }
        else if (CanBroadcastFromHost)
        {
            if (ThingScribeSerializer.TrySerializeExposable(__instance, out string xml))
            {
                BroadcastColonyState(new ColonyStateActionPayload(
                    RimCoopSession.HostEpoch, giverThing.Map.uniqueID, 0,
                    ColonyStateActionKind.BillStackScribe, giverThing.thingIDNumber, 0, string.Empty, xml));
            }
            if (giverThing is not Pawn)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(giverThing, giverThing.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static void WindowStack_TryRemove_Postfix(Window __0, bool __result)
    {
        if (!__result || MirrorSyncRuntime.IsApplyingRemote || __0 is not Dialog_BillConfig dialog) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror && CoopPresenceManager.IsLocalSpectator)
        {
            UniversalConfigDialogRelay.TryRestoreSpectatorExposableSnapshot(dialog);
            return;
        }
        var bill = DialogBillConfigBillField?.GetValue(dialog) as Bill;
        if (bill?.billStack != null)
        {
            BillStack_Mutated_Postfix(bill.billStack);
        }
    }

    internal static void StorageSettings_Changed_Postfix(StorageSettings __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null) return;
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Current.Root_Play?.uiRoot is not UIRoot_Play) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        if (ResolveStorageSettingsOwner(__instance) == null) return;
        if (_storageSettingsSuppressDepth > 0)
        {
            _deferredStorageSettings ??= new HashSet<StorageSettings>(ReferenceEqualityComparer.Instance);
            _deferredStorageSettings.Add(__instance);
            return;
        }
        FlushStorageSettingsChange(__instance);
    }

    private static bool ShouldBlockClientStorageSettingsBroadcast(object owner, StorageSettings settings)
    {
        if (owner is Zone z && z.Map != null)
        {
            return MirrorPartialStateGuard.TryBlockAndRollbackClientStorageSettingsEdit(
                z.Map.uniqueID, SanitizeHolderKind.Zone, z.ID, null, settings, z.Map);
        }
        if (owner is StorageGroup g && g.Map != null)
        {
            return MirrorPartialStateGuard.TryBlockAndRollbackClientStorageSettingsEdit(
                g.Map.uniqueID, SanitizeHolderKind.StorageGroup, g.loadID, null, settings, g.Map);
        }
        if (owner is Thing t && t.Map != null)
        {
            return MirrorPartialStateGuard.TryBlockAndRollbackClientStorageSettingsEdit(
                t.Map.uniqueID, SanitizeHolderKind.Thing, t.thingIDNumber, t.def?.defName, settings, t.Map);
        }
        if (settings.owner is ThingComp c && c.parent?.Map != null)
        {
            return MirrorPartialStateGuard.TryBlockAndRollbackClientStorageSettingsEdit(
                c.parent.Map.uniqueID, SanitizeHolderKind.Thing, c.parent.thingIDNumber, c.parent.def?.defName, settings, c.parent.Map);
        }
        return false;
    }

    private static void FlushStorageSettingsChange(StorageSettings settings)
    {
        var owner = ResolveStorageSettingsOwner(settings);
        if (MirrorSyncRuntime.IsApplyingRemote || owner == null) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = CanBroadcastFromHost;
        if (!isClient && !isHost) return;
        if (isClient && ShouldBlockClientStorageSettingsBroadcast(owner, settings))
            return;

        if (owner is Zone zone && zone.Map != null)
        {
            if (isClient)
            {
                if (ThingScribeSerializer.TrySerializeExposable(settings, out string xml))
                    SendClientStateAction(zone.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, zone.ID, 1, string.Empty, xml);
            }
            else
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(zone.Map, MapSubstateKind.Zones);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return;
        }

        if (owner is StorageGroup group && group.Map != null)
        {
            if (isClient)
            {
                if (ThingScribeSerializer.TrySerializeExposable(settings, out string xml))
                    SendClientStateAction(group.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, group.loadID, 2, string.Empty, xml);
            }
            else
            {
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(group.Map, MapSubstateKind.StorageGroups);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return;
        }

        if (owner is Thing thing && thing.Spawned && thing.Map != null)
        {
            if (isClient)
            {
                if (ThingScribeSerializer.TrySerializeExposable(settings, out string xml))
                    SendClientStateAction(thing.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, thing.thingIDNumber, 0, string.Empty, xml);
            }
            else
            {
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.Map);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
            return;
        }

        if (settings.owner is ThingComp comp && comp.parent != null)
        {
            string compTypeName = comp.GetType().FullName ?? string.Empty;
            if (string.IsNullOrEmpty(compTypeName)) return;

            if (comp.parent.Spawned && comp.parent.Map != null)
            {
                if (!ThingScribeSerializer.TrySerializeExposable(settings, out string xml)) return;
                if (isClient)
                {
                    SendClientStateAction(comp.parent.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, comp.parent.thingIDNumber, 3, compTypeName, xml);
                }
                else
                {
                    BroadcastColonyState(new ColonyStateActionPayload(
                        RimCoopSession.HostEpoch, comp.parent.Map.uniqueID, 0,
                        ColonyStateActionKind.StorageSettingsScribe, comp.parent.thingIDNumber, 3, compTypeName, xml));
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(comp.parent, comp.parent.Map);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return;
            }

            // Unspawned gun on Building_TurretGun (e.g. Mortar ITab_Shells -> CompChangeableProjectile)
            var turret = FindOwningTurretForGun(comp.parent);
            if (turret != null && turret.Spawned && turret.Map != null)
            {
                if (!ThingScribeSerializer.TrySerializeExposable(settings, out string xml)) return;
                if (isClient)
                {
                    SendClientStateAction(turret.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, turret.thingIDNumber, 4, compTypeName, xml);
                }
                else
                {
                    BroadcastColonyState(new ColonyStateActionPayload(
                        RimCoopSession.HostEpoch, turret.Map.uniqueID, 0,
                        ColonyStateActionKind.StorageSettingsScribe, turret.thingIDNumber, 4, compTypeName, xml));
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(turret, turret.Map);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
            }
        }
    }

    internal static void OnRoyaltyTitleChangedOnHost(object? target, object?[]? _)
    {
        if (RimCoopSession.AuthenticatedPeerCount <= 0 || target is not Pawn_RoyaltyTracker tracker)
            return;
        var pawn = tracker.pawn;
        if (pawn == null) return;
        if (pawn.Spawned && pawn.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
        else if (pawn.MapHeld == null)
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static void TradeDeal_TryExecute_HostPostfix(bool actuallyTraded, bool __result)
    {
        if (!RimCoopSession.IsHost || RimCoopSession.AuthenticatedPeerCount <= 0 || !__result || !actuallyTraded)
            return;
        if (TradeSession.trader is RimWorld.Planet.Settlement || TradeSession.playerNegotiator?.GetCaravan() != null)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldPawns);
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static void DiaOption_Activate_Postfix(DiaOption __instance)
    {
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (__instance?.dialog is Dialog_NodeTree dlg)
            WorldEventSync.NotifyHostDialogNodeChanged(dlg);
    }

    // ---- Harmony Hooks: Item 12 (Prisoner / Slave GuestTracker) ----

    private static void GuestTracker_Mutated_Postfix(Pawn_GuestTracker __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null) return;
        var pawn = GuestTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null) return;
        if (!ThingScribeSerializer.TrySerializeExposable(__instance, out string xml)) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            SendClientStateAction(mapId, ColonyStateActionKind.GuestTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml);
        }
        else if (CanBroadcastFromHost)
        {
            BroadcastColonyState(new ColonyStateActionPayload(
                RimCoopSession.HostEpoch, mapId, 0,
                ColonyStateActionKind.GuestTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml));
        }
    }

    private static void FlickUtility_UpdateFlickDesignation_HostPostfix(Thing t)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || MirrorWorldBootstrap.IsCurrentGameMirror || !CanBroadcastFromHost)
            return;
        if (t != null && t.Spawned && t.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(t, t.Map);
    }

    private static void MechanitorControlGroup_Mutated_Postfix(MechanitorControlGroup __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance?.Tracker?.Pawn == null) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror || !CanBroadcastFromHost) return;
        var pawn = __instance.Tracker.Pawn;
        if (!ThingScribeSerializer.TrySerializeExposable(__instance.Tracker, out string xml)) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        BroadcastColonyState(new ColonyStateActionPayload(
            RimCoopSession.HostEpoch, mapId, 0,
            ColonyStateActionKind.MechanitorTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml));
    }

    private static void GrowthMoment_MakeChoices_HostPostfix(ChoiceLetter_GrowthMoment __instance)
    {
        if (MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || !CanBroadcastFromHost)
            return;
        if (__instance?.pawn?.MapHeld != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(__instance.pawn, __instance.pawn.MapHeld);
    }

    internal static void SendHoldingPlatformSettingsFromClient(CompHoldingPlatformTarget comp)
    {
        if (comp?.parent?.MapHeld == null || !MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return;
        int packed = ((int)comp.containmentMode & 0xFF) | (comp.extractBioferrite ? 0x100 : 0);
        SendClientStateAction(
            comp.parent.MapHeld.uniqueID,
            ColonyStateActionKind.HoldingPlatformSettings,
            comp.parent.thingIDNumber,
            packed,
            string.Empty);
    }

    internal static bool CanBroadcastFromHost =>
        RimCoopSession.IsHost &&
        RimCoopSession.HostEpoch > 0 &&
        (RimCoopSession.AuthenticatedPeerCount > 0 || ShortDisconnectReplayService.Shared.HasActiveResumeWindow(Environment.TickCount64)) &&
        Current.ProgramState == ProgramState.Playing &&
        !MirrorSyncRuntime.IsApplyingRemote;

    // True means the current connection accepted the packet. Only the host can confirm its effect.
    internal static bool SendClientStateAction(int mapId, ColonyStateActionKind kind, int targetId, int intParam, string defName, string xml = "")
    {
        if (CoopPresenceManager.IsLocalSpectator) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0) return false;
        byte[] encoded;
        int seq;
        try
        {
            seq = UniversalIntentRouter.Shared.NextClientSequence();
            var msg = new ColonyStateActionPayload(RimCoopSession.HostEpoch, mapId, seq, kind, targetId, intParam, defName, xml);
            encoded = ColonyStateProtocol.EncodeColonyStateAction(msg);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.Serialization,
                $"ColonyStateSync.SendClientStateAction.{kind}",
                ex,
                $"map={mapId},target={targetId}");
            return false;
        }

        string? traceKey = null;
        if (ModOperationTracer.Shared.Enabled)
        {
            traceKey = $"csa:{mapId}:{kind}:{targetId}:{seq}";
            ModOperationTracer.Shared.BeginOperation(
                traceKey,
                "ColonyStateSync",
                kind.ToString(),
                $"map={mapId},target={targetId},def={defName}",
                xml);
        }

        bool sent = RimCoopSession.TrySendToHost(PacketType.ColonyStateAction, encoded);
        if (traceKey != null)
            ModOperationTracer.Shared.RecordClientSendResult(traceKey, sent);
        if (sent) TrackSubmittedColonyStateAfterSend(encoded);
        if (!sent)
        {
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.TransportSend,
                $"ColonyStateSync.SendClientStateAction.{kind}",
                detail: $"TrySendToHost=false,map={mapId},target={targetId}");
        }
        return sent;
    }

    private static void TrackSubmittedColonyStateAfterSend(byte[] encoded)
    {
        if (ColonyStateProtocol.TryDecodeColonyStateAction(encoded, out var submitted))
            Task3Session.RegisterSubmittedColonyAction(submitted);
    }

    internal static bool EmitStateAction(
        bool isClient,
        int mapId,
        ColonyStateActionKind kind,
        int targetId,
        int intParam,
        string defName,
        string xml = "")
    {
        if (UniversalConfigDialogRelay.TestEmitOverride != null)
        {
            try
            {
                UniversalConfigDialogRelay.TestEmitOverride(isClient, mapId, kind, targetId, intParam, defName, xml);
                return true;
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordCritical(
                    SyncFaultCategory.TransportSend,
                    $"ColonyStateSync.EmitStateAction.TestOverride.{kind}",
                    ex,
                    $"map={mapId},target={targetId}");
                return false;
            }
        }
        if (isClient)
        {
            return SendClientStateAction(mapId, kind, targetId, intParam, defName, xml);
        }
        if (CanBroadcastFromHost)
        {
            return BroadcastColonyState(new ColonyStateActionPayload(
                RimCoopSession.HostEpoch, mapId, 0, kind, targetId, intParam, defName, xml)) >= 0;
        }
        return false;
    }

    internal static int BroadcastColonyState(in ColonyStateActionPayload msg)
    {
        byte[] bytes;
        try
        {
            bytes = ColonyStateProtocol.EncodeColonyStateAction(msg);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.Serialization,
                $"ColonyStateSync.BroadcastColonyState.{msg.Kind}",
                ex,
                $"map={msg.MapId},target={msg.TargetId}");
            return -1;
        }

        _broadcastCounter++;
        long nowMs = Environment.TickCount64;
        HostSyncPublisher.SyncHostReplayWorldBinding();
        bool hasResumeWindow = ShortDisconnectReplayService.Shared.HasActiveResumeWindow(nowMs);
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0 && !hasResumeWindow) return 0;

        ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ColonyStateAction, msg.MapId, bytes, nowMs);
        byte[]? watermark = peers.Count > 0 ? ShortDisconnectReplayService.Shared.EncodeHostWatermark() : null;
        int delivered = 0;
        for (int i = 0; i < peers.Count; i++)
        {
            int peerId = peers[i].PeerId;
            if (!MirrorWorldBootstrap.CanPublish(peerId))
                continue;
            if (RimCoopSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, bytes, dropIfFull: false))
            {
                if (watermark != null && MirrorWorldBootstrap.IsPeerReady(peerId))
                    RimCoopSession.TrySendToPeer(peerId, PacketType.ReplayResumeSync, watermark, dropIfFull: true);
                delivered++;
            }
            else
            {
                SyncFaultTracker.RecordCritical(
                    SyncFaultCategory.TransportSend,
                    $"ColonyStateSync.BroadcastColonyState.{msg.Kind}",
                    detail: $"TrySendToPeer=false,peer={peerId},map={msg.MapId}");
            }
        }
        return delivered == 0 && hasResumeWindow ? 1 : delivered;
    }

    internal static void EmitPawnMedicalCareChange(Pawn pawn, MedicalCareCategory care, bool? isClientOverride = null)
    {
        if (MirrorSyncRuntime.IsApplyingRemote) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        bool isClient = isClientOverride ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (isClient)
        {
            EmitStateAction(true, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, (int)care, "medCare");
        }
        else
        {
            EmitStateAction(false, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, (int)care, "medCare");
            if (UniversalConfigDialogRelay.TestEmitOverride == null)
            {
                if (pawn.Spawned && pawn.Map != null)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
    }

    internal static void EmitPawnSelfTendChange(Pawn pawn, bool selfTend, bool? isClientOverride = null)
    {
        if (MirrorSyncRuntime.IsApplyingRemote) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        int val = selfTend ? 1 : 0;
        bool isClient = isClientOverride ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (isClient)
        {
            EmitStateAction(true, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, val, "selfTend");
        }
        else
        {
            EmitStateAction(false, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, val, "selfTend");
            if (UniversalConfigDialogRelay.TestEmitOverride == null)
            {
                if (pawn.Spawned && pawn.Map != null)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
    }

    internal static void ApplyOverviewTabCarePostfix(
        Pawn? pawn,
        MedicalCareCategory beforeMedCare,
        bool beforeSelfTend,
        bool isClient,
        bool canBroadcastFromHost)
    {
        if (pawn?.playerSettings == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!isClient && !canBroadcastFromHost) return;

        bool selfTendChanged = pawn.playerSettings.selfTend != beforeSelfTend;
        bool medCareChanged = pawn.playerSettings.medCare != beforeMedCare;
        if (!selfTendChanged && !medCareChanged) return;

        if (isClient && CoopPresenceManager.IsLocalSpectator)
        {
            if (selfTendChanged)
            {
                pawn.playerSettings.selfTend = beforeSelfTend;
                OverviewTabHandledSelfTendPawnId = pawn.thingIDNumber;
            }
            if (medCareChanged)
            {
                pawn.playerSettings.medCare = beforeMedCare;
                OverviewTabHandledMedCarePawnId = pawn.thingIDNumber;
            }
            return;
        }

        if (selfTendChanged)
        {
            OverviewTabHandledSelfTendPawnId = pawn.thingIDNumber;
            EmitPawnSelfTendChange(pawn, pawn.playerSettings.selfTend, isClient);
        }
        if (medCareChanged)
        {
            OverviewTabHandledMedCarePawnId = pawn.thingIDNumber;
            EmitPawnMedicalCareChange(pawn, pawn.playerSettings.medCare, isClient);
        }
    }

    private static void EmitPawnHostilityResponseChange(Pawn pawn, HostilityResponseMode mode)
    {
        if (MirrorSyncRuntime.IsApplyingRemote) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            EmitStateAction(true, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, (int)mode, "hostility");
        }
        else
        {
            EmitStateAction(false, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, (int)mode, "hostility");
            if (pawn.Spawned && pawn.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static void OutfitForcedHandler_Reset_Postfix(OutfitForcedHandler __instance)
    {
        if (__instance == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror && CoopPresenceManager.IsLocalSpectator) return;
        Pawn? owner = FindPawnByForcedHandler(__instance);
        if (owner == null) return;
        int mapId = owner.MapHeld?.uniqueID ?? -1;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            EmitStateAction(true, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, owner.thingIDNumber, 0, "clearForcedApparel");
        }
        else
        {
            EmitStateAction(false, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, owner.thingIDNumber, 0, "clearForcedApparel");
            if (owner.Spawned && owner.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(owner, owner.Map);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    private static Pawn? FindPawnByForcedHandler(OutfitForcedHandler handler)
    {
        var maps = Current.Game?.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                var pawns = maps[m]?.mapPawns?.AllPawns;
                if (pawns == null) continue;
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (ReferenceEquals(pawns[i]?.outfits?.forcedHandler, handler))
                        return pawns[i];
                }
            }
        }
        var worldPawns = Find.WorldPawns?.AllPawnsAlive;
        if (worldPawns != null)
        {
            for (int i = 0; i < worldPawns.Count; i++)
            {
                if (ReferenceEquals(worldPawns[i]?.outfits?.forcedHandler, handler))
                    return worldPawns[i];
            }
        }
        return null;
    }

    private static void CopyPasteTimetable_PasteTo_Postfix(Pawn p)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || p?.timetable?.times == null) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;
        int mapId = p.MapHeld?.uniqueID ?? -1;
        int count = Math.Min(24, p.timetable.times.Count);
        for (int h = 0; h < count; h++)
        {
            var ta = p.timetable.times[h];
            if (ta == null) continue;
            EmitStateAction(isClient, mapId, ColonyStateActionKind.Timetable, p.thingIDNumber, h, ta.defName);
        }
    }
}
