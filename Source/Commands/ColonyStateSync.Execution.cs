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
/// ColonyStateSync authoritative Host execution, Client remote-apply dispatch, and state mutation executors.
/// </summary>
public static partial class ColonyStateSync
{

    // ---- Host & Client packet dispatch ----

    // CurTimeSpeed and TogglePaused read the world's gravship controller.
    // The pause status also reads the tile picker. A caravan-only game needs no map.
    internal static TickManager? ActiveTimeController =>
        Current.ProgramState == ProgramState.Playing && Scribe.mode == LoadSaveMode.Inactive &&
        Current.Game is { World.components: not null, World.UI.tilePicker: not null } game
            ? game.tickManager : null;

    public static void HandleTimeControlOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || ActiveTimeController is not { } tm) return;
        if (!ColonyStateProtocol.TryDecodeTimeControl(payload, out var req)) return;

        var decision = TimeControlGuard.EvaluateHostRequest(
            hostEpoch: RimCoopSession.HostEpoch,
            requestEpoch: req.HostEpoch,
            peerId: peerId,
            sequence: req.Sequence,
            isAuthorized: PeerPermissionManager.Shared.CanControl(peerId),
            action: req.Action,
            requestedSpeed: (TimeSpeed)req.Speed,
            observedRevision: null,
            currentlyPaused: tm.Paused,
            currentSpeed: tm.CurTimeSpeed,
            prePauseSpeed: ReadPrePauseTimeSpeed(tm),
            out var resolvedSpeed,
            out _);

        if (decision != TimeControlDecision.Applied)
            return;

        tm.CurTimeSpeed = resolvedSpeed;
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    public static void HandleColonyStateOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(payload, out var act)) return;
        if (act.HostEpoch != RimCoopSession.HostEpoch) return;

        if (act.Sequence > 0 && !Task3Session.TryBeginHostIntent(peerId, act.HostEpoch, act.MapId, act.Sequence,
                PacketType.ColonyStateAction, act.DefName, out var cachedResult))
        {
            if (cachedResult != null)
                RimCoopSession.TrySendToPeer(peerId, PacketType.IntentResult, cachedResult, dropIfFull: false);
            return;
        }

        int beforeBroadcasts = _broadcastCounter;
        bool applied = ApplyActionLocally(act, isHost: true, sourcePeerId: peerId);
        if (ModOperationTracer.Shared.Enabled)
        {
            ModOperationTracer.Shared.RecordHostRuling(
                $"csa:{act.MapId}:{act.Kind}:{act.TargetId}:{act.Sequence}",
                applied,
                applied ? null : "ApplyActionLocallyReturnedFalse",
                "ColonyStateSync",
                act.Kind.ToString(),
                $"map={act.MapId},target={act.TargetId}");
        }
        Task3Session.PublishColonyResult(peerId, act, applied);
        if (act.Kind == ColonyStateActionKind.PawnHediffScribe &&
            GenericITabCompSync.TryDecodeThingCompXmlPayload(act.XmlPayload, out _, out var delta) &&
            delta.StartsWith("FULL:", StringComparison.Ordinal))
        {
            // A creation may receive a new load ID or merge into an existing instance.
            // Reconcile the origin's optimistic copy as well as other clients.
            if (FindMap(act.MapId) is { } map && FindThingOnMap(map, act.TargetId) is Pawn pawn)
                HostSyncPublisher.PublishPawnCorrection(map, pawn, applied ? null : peerId);
            if (applied) MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return;
        }
        if (applied)
        {
            int emitted = _broadcastCounter - beforeBroadcasts;
            if (ShouldEchoAfterHostApply(act, emitted))
            {
                BroadcastColonyState(act with { Sequence = 0 });
            }
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    public static void HandleColonyStateOnClient(long expectedEpoch, ReadOnlySpan<byte> payload) =>
        ApplyClientAction(expectedEpoch, payload);

    internal static ClientApplyResult ApplyClientAction(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return new(ClientApplyOutcome.MissingDependency, Reason: "colonyMirrorNotReady");
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(payload, out var act) || act.HostEpoch != expectedEpoch)
            return new(ClientApplyOutcome.Failed, Reason: "colonyDecodeOrEpoch");

        bool applied = false;
        MirrorSyncRuntime.RunAsRemoteApply(() => applied = ApplyActionLocally(act, isHost: false));
        if (ModOperationTracer.Shared.Enabled)
        {
            ModOperationTracer.Shared.RecordClientApplyResult(
                $"csa:{act.MapId}:{act.Kind}:{act.TargetId}",
                applied,
                applied ? null : "ClientApplyReturnedFalse");
        }
        if (applied)
        {
            Task3Session.NotifyColonyActionAppliedOnClient(act);
        }
        return applied ? new(ClientApplyOutcome.Applied, act.MapId, act.TargetId)
                       : new(ClientApplyOutcome.Failed, act.MapId, act.TargetId, $"colonyApply:{act.Kind}");
    }

    internal static FeatureFaultKey ActionFaultKey(ColonyStateActionPayload act, bool isHost) =>
        new FeatureFaultKey(
            Math.Max(1L, act.HostEpoch).ToString(System.Globalization.CultureInfo.InvariantCulture),
            isHost ? FeatureFaultRole.Host : FeatureFaultRole.Client,
            "sanguodxj.rimcoop", "ColonyStateSync", act.Kind.ToString(),
            isHost ? "host-exec" : "client-apply") { MapId = act.MapId, TargetId = act.TargetId };

    internal static bool ApplyActionLocally(ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        try
        {
            var faults = FeatureFaultRegistry.Shared;
            bool check = faults.Count != 0 && (UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true);
            if (check && isHost && sourcePeerId > 0 && act.MapId >= 0 && act.TargetId > 0 &&
                faults.Evaluate(ActionFaultKey(act, true), Environment.TickCount64,
                    FeatureFaultOperation.DefinitelyNotExecuted, out _) == FeatureIsolationAction.Paused)
                return false;
            bool applied = ApplyActionLocallyCore(act, isHost, sourcePeerId);
            // A later successful authoritative update for this target can restore its
            // client presentation. Sending a digest alone cannot establish recovery.
            if (applied && check && !isHost)
                faults.ReportProbeResult(ActionFaultKey(act, false), true, Environment.TickCount64);
            return applied;
        }
        catch (Exception ex)
        {
            if (UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true)
            {
                var fk = ActionFaultKey(act, isHost);
                FeatureFaultRegistry.Shared.ReportFailure(
                    fk,
                    ex.GetType().Name + ": " + ex.Message,
                    Environment.TickCount64,
                    FeatureFaultOperation.MayHaveExecuted,
                    isHost ? ShortDisconnectReplayService.Shared.CurrentHostStateSeq : 0);
                if (isHost) SectorIntegrityReconciler.Shared.RequestImmediateAllSectorsProbe();
            }
            SyncFaultTracker.RecordCritical(
                isHost ? SyncFaultCategory.AuthoritativeExecution : SyncFaultCategory.RemoteApply,
                $"ColonyStateSync.ApplyActionLocally.{act.Kind}",
                ex,
                $"isHost={isHost},map={act.MapId},target={act.TargetId}");
            return false;
        }
    }

    private static bool ApplyActionLocallyCore(ColonyStateActionPayload act, bool isHost, int sourcePeerId)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.WorkPriority:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var workDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail(act.DefName);
                if (pawn?.workSettings == null || workDef == null) return false;
                if (act.IntParam < 0 || act.IntParam > 4) return false;
                if (act.IntParam != 0 && pawn.WorkTypeIsDisabled(workDef)) return false;
                if (!pawn.workSettings.EverWork)
                {
                    try
                    {
                        pawn.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
                    }
                    catch (Exception ex)
                    {
                        SyncFaultTracker.RecordRecoverable(
                            SyncFaultCategory.AuthoritativeExecution,
                            "ColonyStateSync.WorkPriority.InitWorkSettings",
                            ex,
                            $"pawn={pawn.ThingID}");
                    }
                    if (!pawn.workSettings.EverWork) return false;
                }
                pawn.workSettings.SetPriority(workDef, act.IntParam);
                return true;
            }

            case ColonyStateActionKind.Timetable:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var taDef = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(act.DefName);
                if (pawn?.timetable == null || taDef == null || act.IntParam < 0 || act.IntParam >= 24) return false;
                pawn.timetable.SetAssignment(act.IntParam, taDef);
                return true;
            }

            case ColonyStateActionKind.ApparelPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var policy = Current.Game?.outfitDatabase?.AllOutfits?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.outfits == null || policy == null) return false;
                pawn.outfits.CurrentApparelPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.FoodPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var policy = Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.foodRestriction == null || policy == null) return false;
                pawn.foodRestriction.CurrentFoodPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.DrugPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var policy = Current.Game?.drugPolicyDatabase?.AllPolicies?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.drugs == null || policy == null) return false;
                pawn.drugs.CurrentPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.ReadingPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var policy = Current.Game?.readingPolicyDatabase?.AllReadingPolicies?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.reading == null || policy == null) return false;
                pawn.reading.CurrentPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.AllowedArea:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var map = FindMap(act.MapId) ?? pawn?.MapHeld;
                if (pawn?.playerSettings == null || map == null) return false;
                Area? area = act.IntParam < 0 ? null : map.areaManager?.AllAreas?.FirstOrDefault(a => a.ID == act.IntParam);
                pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                return true;
            }

            case ColonyStateActionKind.ResearchProject:
            {
                var rm = Find.ResearchManager;
                if (rm == null) return false;
                var proj = string.IsNullOrEmpty(act.DefName) ? null : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(act.DefName);
                if (proj != null)
                {
                    rm.SetCurrentProject(proj);
                }
                else
                {
                    var cur = rm.GetProject();
                    if (cur != null) rm.StopProject(cur);
                }
                return true;
            }

            case ColonyStateActionKind.BillStackScribe:
            {
                var map = FindMap(act.MapId);
                if (map == null) return false;
                var thing = FindThingOnMap(map, act.TargetId);
                if (thing is not IBillGiver giver || giver.BillStack == null) return false;
                if (isHost && !MirrorPartialStateGuard.ValidateHostBillStackWrite(sourcePeerId, map, thing, giver.BillStack, act.XmlPayload))
                    return false;
                if (string.IsNullOrWhiteSpace(act.XmlPayload)) return false;

                var holderKind = thing is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing;
                SanitizeReport? billReport = null;
                bool refreshed;
                if (!isHost)
                {
                    using (new TolerantMirrorScribePatches.IncrementalSanitizeScope(map.uniqueID, holderKind, thing.thingIDNumber, thing.def?.defName))
                    {
                        refreshed = ThingScribeSerializer.TryRefreshExposableInPlace(giver.BillStack, act.XmlPayload, map);
                        billReport = TolerantMirrorScribePatches.ConsumeLastIncrementalSanitizeReport();
                    }
                    if (billReport != null)
                    {
                        MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                            act.HostEpoch, map.uniqueID, holderKind, thing.thingIDNumber, billReport, MirrorDataDomain.Bills, out _);
                    }
                }
                else
                {
                    refreshed = ThingScribeSerializer.TryRefreshExposableInPlace(giver.BillStack, act.XmlPayload, map);
                }

                if (!refreshed)
                    return false;
                if (!isHost)
                {
                    MirrorSyncRuntime.ClientApplier.DiscardDeferredRefreshAndClearSuppression(thing.thingIDNumber);
                    MirrorPartialStateGuard.CaptureConfirmedClientBaseline(map.uniqueID, holderKind, thing.thingIDNumber, MirrorDataDomain.Bills, giver.BillStack);
                }
                ClientSyncApplier.ReconcileOpenBillDialogs(giver);
                if (isHost)
                {
                    if (ThingScribeSerializer.TrySerializeExposable(giver.BillStack, out string authXml))
                    {
                        BroadcastColonyState(new ColonyStateActionPayload(
                            RimCoopSession.HostEpoch, act.MapId, 0,
                            ColonyStateActionKind.BillStackScribe, act.TargetId, 0, string.Empty, authXml));
                    }
                    if (thing is not Pawn)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return true;
            }

            case ColonyStateActionKind.StorageSettingsScribe:
            {
                var map = FindMap(act.MapId);
                if (map == null) return false;
                if (act.IntParam == 1) // Zone
                {
                    var zone = map.zoneManager?.AllZones?.FirstOrDefault(z => z.ID == act.TargetId);
                    if (zone is not IStoreSettingsParent parent) return false;
                    var settings = parent.GetStoreSettings();
                    if (settings == null) return false;
                    if (isHost && !MirrorPartialStateGuard.ValidateHostStorageSettingsWrite(sourcePeerId, map, act, settings))
                        return false;
                    if (!ApplyStorageSettingsRefresh(act, isHost, map, SanitizeHolderKind.Zone, act.TargetId, null, settings))
                        return false;
                    parent.Notify_SettingsChanged();
                    if (isHost)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    }
                    return true;
                }
                else if (act.IntParam == 2) // StorageGroup
                {
                    var group = map.storageGroups?.StorageGroupsForReading?.FirstOrDefault(g => g != null && g.loadID == act.TargetId);
                    if (group == null) return false;
                    var settings = group.GetStoreSettings();
                    if (settings == null) return false;
                    if (isHost && !MirrorPartialStateGuard.ValidateHostStorageSettingsWrite(sourcePeerId, map, act, settings))
                        return false;
                    if (!ApplyStorageSettingsRefresh(act, isHost, map, SanitizeHolderKind.StorageGroup, act.TargetId, null, settings))
                        return false;
                    group.Notify_SettingsChanged();
                    if (isHost)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.StorageGroups);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    }
                    return true;
                }
                else if (act.IntParam == 3 || act.IntParam == 4) // ThingComp (3) or Building_TurretGun.gun ThingComp (4)
                {
                    var thing = FindThingOnMap(map, act.TargetId);
                    ThingWithComps? compOwner = act.IntParam == 4
                        ? (thing as Building_TurretGun)?.gun as ThingWithComps
                        : thing as ThingWithComps;
                    if (compOwner == null || string.IsNullOrEmpty(act.DefName)) return false;
                    IStoreSettingsParent? parent = null;
                    var comps = compOwner.AllComps;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (comps[i] is IStoreSettingsParent cp && comps[i].GetType().FullName == act.DefName)
                        {
                            parent = cp;
                            break;
                        }
                    }
                    var settings = parent?.GetStoreSettings();
                    if (parent == null || settings == null) return false;
                    if (isHost && !MirrorPartialStateGuard.ValidateHostStorageSettingsWrite(sourcePeerId, map, act, settings, thing))
                        return false;
                    if (!ApplyStorageSettingsRefresh(act, isHost, map, SanitizeHolderKind.Thing, act.TargetId, thing?.def?.defName, settings))
                        return false;
                    parent.Notify_SettingsChanged();
                    if (isHost && thing != null)
                    {
                        BroadcastColonyState(act with { Sequence = 0 });
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    }
                    return true;
                }
                else // Thing
                {
                    var thing = FindThingOnMap(map, act.TargetId);
                    if (thing is not IStoreSettingsParent parent) return false;
                    var settings = parent.GetStoreSettings();
                    if (settings == null) return false;
                    if (isHost && !MirrorPartialStateGuard.ValidateHostStorageSettingsWrite(sourcePeerId, map, act, settings, thing))
                        return false;
                    if (!ApplyStorageSettingsRefresh(act, isHost, map, SanitizeHolderKind.Thing, thing.thingIDNumber, thing.def?.defName, settings))
                        return false;
                    parent.Notify_SettingsChanged();
                    if (isHost)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    }
                    return true;
                }
            }

            case ColonyStateActionKind.ChoiceLetterOption:
            {
                var letters = Find.LetterStack?.LettersListForReading;
                if (letters == null) return false;
                var letter = letters.FirstOrDefault(l => l != null && l.ID == act.TargetId) as ChoiceLetter;
                if (letter == null) return false;
                var choices = letter.Choices?.ToList();
                if (choices == null || choices.Count == 0) return false;
                DiaOption? picked = null;
                if (act.IntParam >= 0 && act.IntParam < choices.Count)
                    picked = choices[act.IntParam];
                if (picked == null && !string.IsNullOrEmpty(act.DefName))
                {
                    picked = choices.FirstOrDefault(c =>
                        string.Equals(DiaOptionTextField?.GetValue(c) as string, act.DefName, StringComparison.Ordinal));
                }
                if (picked == null || picked.disabled) return false;
                if (isHost)
                {
                    var captureScope = RemotePromptBridge.EnterHostCapture(
                        sourcePeerId,
                        RimCoopSession.HostEpoch,
                        act.MapId,
                        Array.Empty<int>());
                    try
                    {
                        picked.action?.Invoke();
                    }
                    finally
                    {
                        RemotePromptBridge.FinishCaptureScope(captureScope);
                    }
                }
                else
                {
                    picked.action?.Invoke();
                }
                if (Find.LetterStack?.LettersListForReading != null &&
                    !Find.LetterStack.LettersListForReading.Contains(letter))
                {
                    CloseOpenChoiceLetterWindows(letter.ID);
                }
                return true;
            }

            case ColonyStateActionKind.GuestTrackerScribe:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                if (pawn?.guest == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                return ThingScribeSerializer.TryRefreshExposableInPlace(pawn.guest, act.XmlPayload, pawn.MapHeld);
            }

            case ColonyStateActionKind.CaravanStartPath:
            {
                var caravans = Find.WorldObjects?.Caravans;
                if (caravans == null) return false;
                var caravan = caravans.FirstOrDefault(c => c != null && c.ID == act.TargetId);
                if (caravan?.pather == null) return false;
                if (isHost && sourcePeerId > 0 && !MirrorInteractionGuard.CanPeerMutateWorldObjectOnHost(sourcePeerId, caravan))
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                    return false;
                }
                int layerId = 0;
                if (!string.IsNullOrEmpty(act.DefName) && int.TryParse(act.DefName, out int parsedLayer))
                    layerId = parsedLayer;
                var dest = new PlanetTile(act.IntParam, layerId);
                if (!dest.Valid) return false;
                if (!ModCompatRelayBridge.TryStartCustomCaravanPath(caravan, dest))
                    caravan.pather.StartPath(dest, arrivalAction: null, repathImmediately: true);
                if (isHost)
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                return true;
            }

            case ColonyStateActionKind.RemoveMap:
            {
                if (isHost) return false;
                UI.MirrorPlaceholderRenderer.RemoveMap(act.MapId);
                MirrorPartialStateGuard.ClearMap(act.MapId);
                var map = FindMap(act.MapId);
                if (map == null || Current.Game == null) return false;
                ThingScribeSerializer.ReconcilePocketMaps(
                    Current.Game.World?.pocketMaps,
                    Current.Game.World?.worldObjects?.AllWorldObjects,
                    Current.Game.Maps);
                Current.Game.DeinitAndRemoveMap(map, notifyPlayer: false);
                ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
                ClientVisualTicker.PruneRemovedMapVisuals(map);
                MirrorSyncRuntime.ClientApplier.NotifyMapRemoved(act.MapId);
                return true;
            }

            case ColonyStateActionKind.RoyaltyAddPermit:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                var permit = DefDatabase<RoyalTitlePermitDef>.GetNamedSilentFail(act.DefName);
                var faction = Find.FactionManager?.AllFactionsListForReading?.FirstOrDefault(f => f.loadID == act.IntParam);
                if (pawn?.royalty == null || permit == null || faction == null) return false;
                pawn.royalty.AddPermit(permit, faction);
                return true;
            }

            case ColonyStateActionKind.MechanitorTrackerScribe:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                if (pawn?.mechanitor == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                return ThingScribeSerializer.TryRefreshExposableInPlace(pawn.mechanitor, act.XmlPayload, pawn.MapHeld);
            }

            case ColonyStateActionKind.GrowthMomentChoices:
            {
                var letters = Find.LetterStack?.LettersListForReading;
                if (letters == null) return false;
                var gm = letters.FirstOrDefault(l => l != null && l.ID == act.TargetId) as ChoiceLetter_GrowthMoment;
                if (gm == null || gm.choiceMade) return false;
                if (gm.traitChoices == null)
                    WorldEventSync.GrowthMomentTrySetChoicesMethod?.Invoke(gm, null);
                var skills = new List<SkillDef>();
                if (!string.IsNullOrEmpty(act.DefName))
                {
                    foreach (string sName in act.DefName.Split(','))
                    {
                        var sDef = DefDatabase<SkillDef>.GetNamedSilentFail(sName);
                        if (sDef != null) skills.Add(sDef);
                    }
                }
                Trait? chosenTrait = ResolveGrowthMomentTrait(gm, act.XmlPayload);
                gm.MakeChoices(skills, chosenTrait);
                ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(gm.pawn);
                Find.LetterStack?.RemoveLetter(gm);
                if (gm.pawn?.MapHeld != null)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(gm.pawn, gm.pawn.MapHeld);
                return true;
            }

            case ColonyStateActionKind.HoldingPlatformSettings:
            {
                var map = FindMap(act.MapId);
                if (map == null) return false;
                var thing = FindThingOnMap(map, act.TargetId);
                if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, thing)) return false;
                var comp = thing?.TryGetComp<CompHoldingPlatformTarget>();
                if (comp == null) return false;
                comp.containmentMode = (EntityContainmentMode)(act.IntParam & 0xFF);
                comp.extractBioferrite = (act.IntParam & 0x100) != 0;
                return true;
            }

            case ColonyStateActionKind.PlantDefToGrow:
            {
                var map = FindMap(act.MapId);
                if (map == null) return false;
                var plantDef = string.IsNullOrEmpty(act.DefName) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(act.DefName);
                if (isHost && sourcePeerId > 0 && plantDef != null &&
                    MirrorPartialStateGuard.ClassifyDefOnHost(sourcePeerId, plantDef) != DefDegradationReason.None)
                {
                    MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
                    return false;
                }
                if (act.IntParam != 0)
                {
                    var zones = map.zoneManager?.AllZones;
                    if (zones == null) return false;
                    for (int i = 0; i < zones.Count; i++)
                    {
                        if (zones[i] is Zone_Growing zg && zg.ID == act.TargetId)
                        {
                            zg.SetPlantDefToGrow(plantDef);
                            return true;
                        }
                    }
                    return false;
                }
                else
                {
                    if (FindThingOnMap(map, act.TargetId) is not Building_PlantGrower grower)
                        return false;
                    if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, grower))
                        return false;
                    grower.SetPlantDefToGrow(plantDef);
                    return true;
                }
            }

            case ColonyStateActionKind.UniversalOrderedJob:
            {
                if (!isHost) return true;
                var map = FindMap(act.MapId);
                if (map == null) return false;
                if (FindThingOnMap(map, act.TargetId) is not Pawn pawn ||
                    !pawn.Spawned || pawn.Dead || pawn.jobs == null ||
                    !CanPlayerOrderPawn(pawn))
                    return false;
                if (RejectIfPeerCannotMutateOnHost(isHost: true, sourcePeerId, pawn))
                    return false;
                if (!ThingScribeSerializer.TryDeserializeJob(act.XmlPayload, map, out var hostJob) ||
                    hostJob == null ||
                    !IsValidOrderedJobForPawn(pawn, hostJob))
                    return false;
                if (!CanHostPeerExecuteOrderedJob(sourcePeerId, map, hostJob))
                    return false;
                if (Find.UniqueIDsManager != null)
                    hostJob.loadID = Find.UniqueIDsManager.GetNextJobID();
                bool requestQueueing = (act.IntParam & 1) != 0;
                JobTag jobTag = (JobTag)(act.IntParam >> 1);
                if (sourcePeerId > 0)
                    TrackRemoteOrderedTradeJob(pawn, hostJob.loadID, sourcePeerId, hostJob.def?.defName);
                using var remoteOrderScope = EnterRemoteTradeOrderScope(sourcePeerId);
                bool started = pawn.jobs.TryTakeOrderedJob(hostJob, jobTag, requestQueueing);
                if (!started && sourcePeerId > 0)
                    PendingRemoteTradeJobsByPawnId.Remove(pawn.thingIDNumber);
                else if (started && sourcePeerId > 0 && pawn.CurJob != null)
                    TrackRemoteOrderedTradeJob(pawn, pawn.CurJob.loadID, sourcePeerId, pawn.CurJob.def?.defName ?? hostJob.def?.defName);
                return started;
            }

            case ColonyStateActionKind.OpenRemoteDialogTrade:
            {
                if (isHost) return false;
                if (!int.TryParse(act.DefName, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int traderId))
                    return false;
                var traderKind = (TradeTraderKind)(act.IntParam & 0xFF);
                bool giftMode = (act.IntParam & 0x100) != 0;
                var negotiator = FindPawn(act.MapId, act.TargetId);
                var trader = ResolveTrader(act.MapId, traderKind, traderId);
                if (negotiator == null || trader == null || !trader.CanTradeNow || Find.WindowStack == null)
                    return false;
                Find.WindowStack.Add(new Dialog_Trade(negotiator, trader, giftMode));
                return true;
            }

            case ColonyStateActionKind.OpenRemoteDialogStylingStation:
            {
                if (isHost) return false;
                var stylePawn = FindPawn(act.MapId, act.TargetId);
                var styleMap = FindMap(act.MapId);
                Thing? stationThing = (styleMap != null && act.IntParam >= 0) ? FindThingOnMap(styleMap, act.IntParam) : null;
                if (string.Equals(act.DefName, GravshipLaunchDialogTag, StringComparison.Ordinal))
                {
                    if (stylePawn == null || stationThing == null || Find.WindowStack == null)
                        return false;
                    var gravPrecept = (stylePawn.Ideo ?? Faction.OfPlayer?.ideos?.PrimaryIdeo)
                        ?.GetPrecept(PreceptDefOf.GravshipLaunch) as Precept_Ritual;
                    if (gravPrecept == null)
                        return false;
                    gravPrecept.ShowRitualBeginWindow(stationThing, null, stylePawn);
                    return true;
                }
                if (!CanOpenRemoteStylingStation(stylePawn, act.IntParam, stationThing) || Find.WindowStack == null) return false;
                Find.WindowStack.Add(new Dialog_StylingStation(stylePawn, stationThing));
                return true;
            }

            case ColonyStateActionKind.ReceiveTraderQuest:
            {
                if (!isHost || !ModsConfig.OdysseyActive) return false;
                var traderPawn = FindPawn(act.MapId, act.TargetId);
                var negotiatorPawn = FindPawn(act.MapId, act.IntParam);
                if (RejectIfPeerCannotMutateOnHost(isHost: true, sourcePeerId, traderPawn) ||
                    RejectIfPeerCannotMutateOnHost(isHost: true, sourcePeerId, negotiatorPawn))
                {
                    return false;
                }
                if (traderPawn == null || negotiatorPawn == null || traderPawn.mindState?.hasQuest != true)
                    return false;
                TradeUtility.ReceiveQuestFromTrader(traderPawn, negotiatorPawn);
                if (traderPawn.Spawned && traderPawn.Map != null)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(traderPawn, traderPawn.Map);
                WorldEventSync.MarkQuestDirty();
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                return true;
            }

            case ColonyStateActionKind.AgentModAction:
                return RimCoop.Agent.AgentModIntegration.TryApplyNetworkAction(act, isHost, sourcePeerId);

            case ColonyStateActionKind.PawnMedicalCareUpdate:
            {
                if (string.Equals(act.DefName, "studyEnabled", StringComparison.Ordinal))
                {
                    var map = FindMap(act.MapId);
                    Thing? target = FindPawn(act.MapId, act.TargetId) ?? (map != null ? FindThingOnMap(map, act.TargetId) : null);
                    if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, target)) return false;
                    var studiable = target?.TryGetComp<CompStudiable>();
                    if (studiable == null) return false;
                    studiable.studyEnabled = act.IntParam != 0;
                    if (isHost && target != null && target.Spawned && target.Map != null)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, target.Map);
                    if (isHost) MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return true;
                }
                if (string.Equals(act.DefName, "activitySuppression", StringComparison.Ordinal))
                {
                    var map = FindMap(act.MapId);
                    Thing? target = FindPawn(act.MapId, act.TargetId) ?? (map != null ? FindThingOnMap(map, act.TargetId) : null);
                    if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, target)) return false;
                    var activity = target?.TryGetComp<CompActivity>();
                    if (activity == null) return false;
                    activity.suppressionEnabled = act.IntParam != 0;
                    if (isHost && target != null && target.Spawned && target.Map != null)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, target.Map);
                    if (isHost) MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return true;
                }
                if (string.Equals(act.DefName, "flickWantSwitchOn", StringComparison.Ordinal))
                {
                    var map = FindMap(act.MapId);
                    Thing? target = map != null ? FindThingOnMap(map, act.TargetId) : null;
                    if (RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, target)) return false;
                    var flick = target?.TryGetComp<CompFlickable>();
                    if (target == null || flick == null || CompFlickableWantSwitchOnField == null) return false;
                    CompFlickableWantSwitchOnField.SetValue(flick, act.IntParam != 0);
                    if (target.Map != null)
                        FlickUtility.UpdateFlickDesignation(target);
                    if (isHost && target.Spawned && target.Map != null)
                    {
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(target, target.Map);
                        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    }
                    return true;
                }

                var pawn = FindPawn(act.MapId, act.TargetId);
                if (pawn == null || RejectIfPeerCannotMutateOnHost(isHost, sourcePeerId, pawn)) return false;
                if (string.Equals(act.DefName, "selfTend", StringComparison.Ordinal))
                {
                    if (pawn.playerSettings == null) return false;
                    bool want = act.IntParam != 0;
                    if (want && pawn.WorkTagIsDisabled(WorkTags.Caring))
                        return false;
                    pawn.playerSettings.selfTend = want;
                }
                else if (string.Equals(act.DefName, "hostility", StringComparison.Ordinal))
                {
                    if (pawn.playerSettings == null) return false;
                    if (!Enum.IsDefined(typeof(HostilityResponseMode), act.IntParam))
                        return false;
                    var mode = (HostilityResponseMode)act.IntParam;
                    if (mode == HostilityResponseMode.Attack && pawn.WorkTagIsDisabled(WorkTags.Violent))
                        return false;
                    pawn.playerSettings.hostilityResponse = mode;
                }
                else if (string.Equals(act.DefName, "clearForcedApparel", StringComparison.Ordinal))
                {
                    if (pawn.outfits?.forcedHandler == null) return false;
                    pawn.outfits.forcedHandler.Reset();
                }
                else if (string.Equals(act.DefName, "forcedApparelIds", StringComparison.Ordinal))
                {
                    if (pawn.outfits?.forcedHandler?.ForcedApparel is not { } forced) return false;
                    var worn = pawn.apparel?.WornApparel;
                    var wantedIds = new HashSet<int>();
                    if (!string.IsNullOrEmpty(act.XmlPayload))
                    {
                        foreach (string part in act.XmlPayload.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (int.TryParse(part.Trim(), out int apId))
                                wantedIds.Add(apId);
                        }
                    }
                    forced.Clear();
                    if (worn != null && wantedIds.Count > 0)
                    {
                        for (int i = 0; i < worn.Count; i++)
                        {
                            var ap = worn[i];
                            if (ap != null && !ap.Destroyed && wantedIds.Contains(ap.thingIDNumber) && !forced.Contains(ap))
                                forced.Add(ap);
                        }
                    }
                }
                else if (string.Equals(act.DefName, "mechAutoRepair", StringComparison.Ordinal))
                {
                    var repair = pawn.GetComp<CompMechRepairable>();
                    if (repair == null) return false;
                    repair.autoRepair = act.IntParam != 0;
                }
                else if (string.Equals(act.DefName, "trainingFlags", StringComparison.Ordinal))
                {
                    if (pawn.playerSettings == null) return false;
                    pawn.playerSettings.followDrafted = (act.IntParam & 1) != 0;
                    pawn.playerSettings.followFieldwork = (act.IntParam & 2) != 0;
                    pawn.playerSettings.animalForage = (act.IntParam & 4) != 0;
                    pawn.playerSettings.animalDig = (act.IntParam & 8) != 0;
                }
                else if (string.Equals(act.DefName, "awaitingExecution", StringComparison.Ordinal))
                {
                    if (pawn.guilt == null) return false;
                    pawn.guilt.awaitingExecution = act.IntParam != 0;
                }
                else if (string.Equals(act.DefName, "limitEntropyAmount", StringComparison.Ordinal))
                {
                    if (pawn.psychicEntropy == null) return false;
                    pawn.psychicEntropy.limitEntropyAmount = act.IntParam != 0;
                }
                else if (string.Equals(act.DefName, "hemogenPacksAllowed", StringComparison.Ordinal))
                {
                    var hemogen = pawn.genes?.GetFirstGeneOfType<Gene_Hemogen>();
                    if (hemogen == null) return false;
                    hemogen.hemogenPacksAllowed = act.IntParam != 0;
                }
                else if (string.Equals(act.DefName, "mechCarrierMaxToFill", StringComparison.Ordinal))
                {
                    var carrier = pawn.GetComp<CompMechCarrier>();
                    if (carrier == null) return false;
                    carrier.maxToFill = Math.Clamp(act.IntParam, 0, carrier.Props.maxIngredientCount);
                }
                else if (string.Equals(act.DefName, "beCarriedIfSick", StringComparison.Ordinal))
                {
                    if (pawn.health == null) return false;
                    pawn.health.beCarriedByCaravanIfSick = act.IntParam != 0;
                    if (isHost)
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
                }
                else
                {
                    if (pawn.playerSettings == null) return false;
                    if (act.IntParam is < 0 or > byte.MaxValue ||
                        !Enum.IsDefined(typeof(MedicalCareCategory), (byte)act.IntParam))
                        return false;
                    pawn.playerSettings.medCare = (MedicalCareCategory)(byte)act.IntParam;
                }
                if (isHost)
                {
                    if (pawn.Spawned && pawn.Map != null)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return true;
            }

            case ColonyStateActionKind.PlaySettingsToggleSync:
            {
                var ps = Current.Game?.playSettings;
                if (ps == null) return false;
                ps.autoHomeArea = (act.IntParam & 1) != 0;
                ps.autoRebuild = (act.IntParam & 2) != 0;
                if ((act.IntParam & 8) != 0)
                    ApplyUseWorkPriorities(ps, (act.IntParam & 4) != 0);
                return true;
            }

            case ColonyStateActionKind.IdeoManagerScribe:
            {
                if (!ClientSyncApplier.TryRefreshIdeoManagerInPlace(act.XmlPayload, null, isHost))
                    return false;
                UniversalConfigDialogRelay.RecordAppliedConfigHash(act.Kind, act.MapId, act.DefName, act.XmlPayload);
                if (isHost)
                {
                    MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.Ideos);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return true;
            }

            case ColonyStateActionKind.AutoSlaughterScribe:
            case ColonyStateActionKind.PolicyDatabaseScribe:
                return UniversalConfigDialogRelay.TryExecuteRestrictedConfig(act, isHost, sourcePeerId, out _, out _);

            default:
                if (isHost && sourcePeerId > 0 && !ValidateDelegatedHostStateAction(act, sourcePeerId))
                    return false;
                return RitualAndLaunchSync.TryApplyAction(act, isHost) ||
                       ColonyDialogAndCaravanSync.TryApplyAction(act, isHost) ||
                       RenameAndAnimalSync.TryApplyAction(act, isHost) ||
                       ContainerFishingPortalSync.TryApplyAction(act, isHost, sourcePeerId) ||
                       GlobalAndDlcDialogSync.TryApplyAction(act, isHost) ||
                       UniversalActionRelay.TryApplyAction(act, isHost, sourcePeerId) ||
                       UniversalFilterRelay.TryApplyAction(act) ||
                       GenericITabCompSync.TryApplyAction(act, isHost, sourcePeerId) ||
                       UniversalConfigDialogRelay.TryApplyAction(act, isHost, sourcePeerId) ||
                       UniversalGizmoSliderSync.TryApplyAction(act, isHost) ||
                       UniversalPawnTableSync.TryApplyAction(act, isHost);
        }
    }

    private static bool RejectIfPeerCannotMutateOnHost(bool isHost, int sourcePeerId, Thing? entity)
    {
        if (!isHost || sourcePeerId <= 0 || entity == null)
            return false;
        if (MirrorInteractionGuard.CanPeerMutateEntityOnHost(sourcePeerId, entity))
            return false;
        MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
        return true;
    }

    private static bool CanHostPeerExecuteOrderedJob(int sourcePeerId, Map map, Job hostJob)
    {
        if (sourcePeerId <= 0 || !MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        if (hostJob.def != null && MirrorPartialStateGuard.ClassifyDefOnHost(sourcePeerId, hostJob.def) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }
        if (hostJob.bill?.recipe != null && MirrorPartialStateGuard.ClassifyDefOnHost(sourcePeerId, hostJob.bill.recipe) != DefDegradationReason.None)
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }
        if (!ValidateHostJobTargetForPeer(sourcePeerId, map, hostJob.targetA) ||
            !ValidateHostJobTargetForPeer(sourcePeerId, map, hostJob.targetB) ||
            !ValidateHostJobTargetForPeer(sourcePeerId, map, hostJob.targetC))
        {
            MirrorCompatibilityRegistry.RecordHostRejectedWrite(sourcePeerId);
            return false;
        }
        return true;
    }

    private static bool ValidateHostJobTargetForPeer(int peerId, Map map, LocalTargetInfo target)
    {
        if (!target.IsValid) return true;
        if (target.HasThing)
            return MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, target.Thing);
        return MirrorInteractionGuard.CanPeerTargetCellOnHost(peerId, map, target.Cell);
    }

    private static bool ApplyStorageSettingsRefresh(
        in ColonyStateActionPayload act,
        bool isHost,
        Map map,
        SanitizeHolderKind holderKind,
        int holderId,
        string? holderDefName,
        StorageSettings settings)
    {
        if (string.IsNullOrWhiteSpace(act.XmlPayload))
            return false;
        if (isHost)
            return ThingScribeSerializer.TryRefreshExposableInPlace(settings, act.XmlPayload, map);

        SanitizeReport? report;
        bool refreshed;
        using (new TolerantMirrorScribePatches.IncrementalSanitizeScope(map.uniqueID, holderKind, holderId, holderDefName))
        {
            refreshed = ThingScribeSerializer.TryRefreshExposableInPlace(settings, act.XmlPayload, map);
            report = TolerantMirrorScribePatches.ConsumeLastIncrementalSanitizeReport();
        }
        if (report != null)
        {
            MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                act.HostEpoch, map.uniqueID, holderKind, holderId, report, MirrorDataDomain.StorageFilter, out _);
        }
        if (refreshed)
        {
            MirrorPartialStateGuard.CaptureConfirmedClientBaseline(
                map.uniqueID, holderKind, holderId, MirrorDataDomain.StorageFilter, settings);
        }
        return refreshed;
    }

    private static bool ValidateDelegatedHostStateAction(in ColonyStateActionPayload act, int sourcePeerId)
    {
        if (!MirrorCompatibilityRegistry.IsHostPeerAsymmetric(sourcePeerId))
            return true;

        switch (act.Kind)
        {
            case ColonyStateActionKind.GearAction:
                return MirrorPartialStateGuard.ValidateHostGearAction(sourcePeerId, FindMap(act.MapId), act.TargetId, act.IntParam);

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
                return MirrorPartialStateGuard.ValidateHostFullExposableWrite(sourcePeerId, act, db);
            }

            case ColonyStateActionKind.AutoSlaughterScribe:
                return MirrorPartialStateGuard.ValidateHostFullExposableWrite(sourcePeerId, act, FindMap(act.MapId)?.autoSlaughterManager);

            default:
                return true;
        }
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteXenogermImplantOrder(Xenogerm? xenogerm, Pawn? newTarget)
    {
        if (xenogerm == null || xenogerm.Destroyed || newTarget == null || newTarget.Dead || !newTarget.Spawned || newTarget.Map == null)
            return;

        var oldTarget = XenogermTargetPawnField?.GetValue(xenogerm) as Pawn;
        if (oldTarget?.BillStack?.Bills != null)
        {
            var oldBill = oldTarget.BillStack.Bills.FirstOrDefault(x => x.xenogerm == xenogerm);
            if (oldBill != null)
            {
                oldTarget.BillStack.Delete(oldBill);
                NotifyBillStackMutated(oldTarget.BillStack);
            }
        }

        _suppressBillStackMutation = true;
        try
        {
            var bill = HealthCardUtility.CreateSurgeryBill(newTarget, RecipeDefOf.ImplantXenogerm, null);
            if (bill != null)
                bill.xenogerm = xenogerm;
        }
        finally
        {
            _suppressBillStackMutation = false;
        }

        XenogermTargetPawnField?.SetValue(xenogerm, newTarget);
        XenogermSendImplantationLetterMethod?.Invoke(xenogerm, new object[] { newTarget });

        if (newTarget.BillStack != null)
            NotifyBillStackMutated(newTarget.BillStack);
        if (xenogerm.Spawned && xenogerm.Map != null)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(xenogerm, xenogerm.Map);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    internal static bool CanOpenRemoteStylingStation(Pawn? stylePawn, int stationThingId, Thing? resolvedStation)
    {
        if (stylePawn == null) return false;
        if (stationThingId >= 0 && resolvedStation == null) return false;
        return true;
    }

    internal static string EncodeGrowthMomentTrait(Trait? trait)
    {
        if (ReferenceEquals(trait, ChoiceLetter_GrowthMoment.NoTrait))
            return GrowthMomentNoTraitToken;
        return trait?.def == null ? string.Empty : $"{trait.def.defName}|{trait.Degree}";
    }

    internal static Trait? ResolveGrowthMomentTrait(ChoiceLetter_GrowthMoment gm, string? spec)
    {
        if (string.IsNullOrEmpty(spec)) return null;
        if (string.Equals(spec, GrowthMomentNoTraitToken, StringComparison.Ordinal))
            return ChoiceLetter_GrowthMoment.NoTrait;

        string[] parts = spec.Split('|');
        string tDefName = parts[0];
        int deg = parts.Length > 1 && int.TryParse(parts[1], out int d) ? d : 0;
        var matched = gm.traitChoices?.FirstOrDefault(t => t?.def?.defName == tDefName && t.Degree == deg);
        if (matched != null) return matched;

        var tDef = DefDatabase<TraitDef>.GetNamedSilentFail(tDefName);
        return tDef != null ? new Trait(tDef, deg) : null;
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void ExecuteMechanitorControlGroupOnHost(
        Pawn? mechanitor,
        int groupIndex,
        MechWorkModeDef? workMode,
        GlobalTargetInfo target,
        Pawn? mech)
    {
        var tracker = mechanitor?.mechanitor;
        var groups = tracker?.controlGroups;
        if (mechanitor == null || tracker == null || groups == null || groupIndex < 0 || groupIndex >= groups.Count)
            return;
        var group = groups[groupIndex];
        if (group == null) return;
        if (mech != null)
            group.Assign(mech);
        else if (workMode != null)
            group.SetWorkMode(workMode, target);
        else
            return;

        if (CanBroadcastFromHost && ThingScribeSerializer.TrySerializeExposable(tracker, out string xml))
        {
            int mapId = mechanitor.MapHeld?.uniqueID ?? -1;
            BroadcastColonyState(new ColonyStateActionPayload(
                RimCoopSession.HostEpoch, mapId, 0,
                ColonyStateActionKind.MechanitorTrackerScribe, mechanitor.thingIDNumber, 0, string.Empty, xml));
        }
    }

    private static CompHoldingPlatformTarget? GetSelectedHoldingPlatformTarget()
    {
        var sel = Find.Selector?.SingleSelectedThing;
        if (sel is Building_HoldingPlatform plat && plat.HeldPawn != null)
            return plat.HeldPawn.TryGetComp<CompHoldingPlatformTarget>();
        return sel?.TryGetComp<CompHoldingPlatformTarget>();
    }

    internal static bool IsValidOrderedJobForPawn(Pawn? pawn, Job? job)
    {
        if (pawn == null || job?.def == null) return false;
        // PLAY-57: JobDriver_AttackMelee (Toils_Combat.FollowAndMeleeAttack) unconditionally dereferences
        // targetA.Thing on tick 1. Reject cell-only, self-targeted, destroyed, or unspawned melee targets
        // cleanly before TryTakeOrderedJob starts JobDriver_AttackMelee.
        if (job.def == JobDefOf.AttackMelee ||
            string.Equals(job.def.defName, "AttackMelee", StringComparison.Ordinal))
        {
            var targetThing = job.targetA.Thing;
            if (targetThing == null || targetThing == pawn || targetThing.Destroyed || !targetThing.Spawned)
                return false;
        }
        return true;
    }

    internal static void TrySetPawnMedicalCare(Pawn? pawn, MedicalCareCategory care)
    {
        if (pawn?.playerSettings == null) return;
        pawn.playerSettings.medCare = care;
        EmitPawnMedicalCareChange(pawn, care);
    }

    internal static void TrySetPawnSelfTend(Pawn? pawn, bool selfTend)
    {
        if (pawn?.playerSettings == null) return;
        if (selfTend && pawn.WorkTagIsDisabled(WorkTags.Caring))
            return;
        pawn.playerSettings.selfTend = selfTend;
        EmitPawnSelfTendChange(pawn, selfTend);
    }

    internal static void TrySetPawnHostilityResponse(Pawn? pawn, HostilityResponseMode mode)
    {
        if (pawn?.playerSettings == null) return;
        if (mode == HostilityResponseMode.Attack && pawn.WorkTagIsDisabled(WorkTags.Violent))
            return;
        pawn.playerSettings.hostilityResponse = mode;
        EmitPawnHostilityResponseChange(pawn, mode);
    }

    internal static int PackPlaySettingsFlags(PlaySettings ps) =>
        (ps.autoHomeArea ? 1 : 0) |
        (ps.autoRebuild ? 2 : 0) |
        (ps.useWorkPriorities ? 4 : 0) |
        8;

    internal static void ApplyUseWorkPriorities(PlaySettings ps, bool wantManual)
    {
        if (ps.useWorkPriorities == wantManual) return;
        ps.useWorkPriorities = wantManual;
        var pawns = PawnsFinder.AllMapsWorldAndTemporary_Alive;
        if (pawns == null) return;
        foreach (var item in pawns)
        {
            if (item?.Faction == Faction.OfPlayer && item.workSettings != null)
                item.workSettings.Notify_UseWorkPrioritiesChanged();
        }
    }

    internal static void EnsureManualWorkPrioritiesEnabled()
    {
        var ps = Current.Game?.playSettings;
        if (ps == null || ps.useWorkPriorities) return;
        ApplyUseWorkPriorities(ps, true);
        if (MirrorSyncRuntime.IsApplyingRemote) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;
        EmitStateAction(isClient, -1, ColonyStateActionKind.PlaySettingsToggleSync, 0, PackPlaySettingsFlags(ps), string.Empty);
    }
}
