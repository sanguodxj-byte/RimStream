using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimStream.Commands;

/// <summary>
/// Unified Harmony interception & Host/Client execution for:
/// - Item 7: Time controls (Pause / 1x / 2x / 3x)
/// - Item 8: Colony management tabs (Work, Schedule, Assign, Research), Worktable Bills, and StorageSettings
/// Strictly gated on MirrorWorldBootstrap.IsCurrentGameMirror (client) and RimStreamSession.IsHost (host).
/// </summary>
public static partial class ColonyStateSync
{
    private static readonly FieldInfo? DialogBillConfigBillField =
        typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorkSettingsPawnField =
        typeof(Pawn_WorkSettings).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GuestTrackerPawnField =
        typeof(Pawn_GuestTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogNodeTreeCurNodeField =
        typeof(Dialog_NodeTree).GetField("curNode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DiaOptionTextField =
        typeof(DiaOption).GetField("text", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PassingShipLoadIdField =
        typeof(PassingShip).GetField("loadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ApparelTrackerPawnField =
        typeof(Pawn_ApparelTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? EquipmentTrackerPawnField =
        typeof(Pawn_EquipmentTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? ITabBillsSelTableProp =
        typeof(ITab_Bills).GetProperty("SelTable", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly ConditionalWeakTable<Window, StrongBox<int>> ChoiceLetterDialogs = new();
    private static readonly ConditionalWeakTable<DiaOption, StrongBox<bool>> WrappedChoiceOptions = new();
    private static readonly Dictionary<int, List<System.WeakReference<Window>>> OpenChoiceLetterWindowsById = new();

    private static bool _patched;
    private static int _broadcastCounter;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // ---- Item 7: Time controls ----
        var setSpeed = AccessTools.PropertySetter(typeof(TickManager), nameof(TickManager.CurTimeSpeed));
        if (setSpeed != null)
            harmony.Patch(setSpeed, prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TickManager_SetCurTimeSpeed_Prefix)));

        var togglePaused = AccessTools.Method(typeof(TickManager), nameof(TickManager.TogglePaused));
        if (togglePaused != null)
            harmony.Patch(togglePaused, prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TickManager_TogglePaused_Prefix)));

        // ---- Item 8: Work, Schedule, Assign, Research (via UniversalActionRelay) ----
        // PLAY-13: Guard Pawn_WorkSettings.SetPriority so disabled worktypes never relay/replay or trigger vanilla Log.Error
        UniversalActionRelay.Register(
            typeof(Pawn_WorkSettings),
            nameof(Pawn_WorkSettings.SetPriority),
            new[] { typeof(WorkTypeDef), typeof(int) },
            RelayMode.HostAndBroadcast,
            callGuard: CanRelayPawnWorkPriority);
        UniversalActionRelay.Register(typeof(Pawn_TimetableTracker), nameof(Pawn_TimetableTracker.SetAssignment),
            new[] { typeof(int), typeof(TimeAssignmentDef) }, RelayMode.HostAndBroadcast);

        var setApparel = AccessTools.PropertySetter(typeof(Pawn_OutfitTracker), nameof(Pawn_OutfitTracker.CurrentApparelPolicy));
        if (setApparel != null) UniversalActionRelay.Register(setApparel, RelayMode.HostAndBroadcast);

        var setFood = AccessTools.PropertySetter(typeof(Pawn_FoodRestrictionTracker), nameof(Pawn_FoodRestrictionTracker.CurrentFoodPolicy));
        if (setFood != null) UniversalActionRelay.Register(setFood, RelayMode.HostAndBroadcast);

        var setDrug = AccessTools.PropertySetter(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.CurrentPolicy));
        if (setDrug != null) UniversalActionRelay.Register(setDrug, RelayMode.HostAndBroadcast);

        var setReading = AccessTools.PropertySetter(typeof(Pawn_ReadingTracker), nameof(Pawn_ReadingTracker.CurrentPolicy));
        if (setReading != null) UniversalActionRelay.Register(setReading, RelayMode.HostAndBroadcast);

        var setArea = AccessTools.PropertySetter(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.AreaRestrictionInPawnCurrentMap));
        if (setArea != null) UniversalActionRelay.Register(setArea, RelayMode.HostAndBroadcast);

        UniversalActionRelay.Register(
            typeof(ResearchManager),
            nameof(ResearchManager.SetCurrentProject),
            new[] { typeof(ResearchProjectDef) },
            RelayMode.HostAndBroadcast,
            customTargetEncoder: static _ => RelayArgValue.NullValue,
            customTargetResolver: static _ => Find.ResearchManager);

        // ---- Item 8: Worktable Bills ----
        // BillStack.AddBill catches FloatMenu recipe bill creation; inline Delete/Reorder/Repeat/Suspend edits
        // run through Universal Layer 1 (InspectTabBase hub -> TryBeginBillsTabCapture / EndBillsTabCapture),
        // and Dialog_BillConfig edits run through WindowLifecycleHub.
        var addBill = AccessTools.Method(typeof(BillStack), nameof(BillStack.AddBill), new[] { typeof(Bill) });
        if (addBill != null)
            harmony.Patch(addBill, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(BillStack_Mutated_Postfix)));

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterRemovePostfix("ColonyState.DialogBillConfig", WindowStack_TryRemove_Postfix);

        // ---- Item 8: StorageSettings (Zones & Storage Buildings) ----
        var setStoragePrio = AccessTools.PropertySetter(typeof(StorageSettings), nameof(StorageSettings.Priority));
        if (setStoragePrio != null)
            harmony.Patch(setStoragePrio, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettings_Changed_Postfix)));

        var tryNotifyChanged = AccessTools.Method(typeof(StorageSettings), "TryNotifyChanged");
        if (tryNotifyChanged != null)
            harmony.Patch(tryNotifyChanged, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettings_Changed_Postfix)));

        // ---- Item 10 + ARCH-U10: ChoiceLetter Dialogs & Custom Mod Letter Windows ----
        var choiceOpen = AccessTools.Method(typeof(ChoiceLetter), nameof(ChoiceLetter.OpenLetter));
        if (choiceOpen != null)
            harmony.Patch(choiceOpen, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(ChoiceLetter_OpenLetter_Postfix)));

        var diaActivate = AccessTools.Method(typeof(DiaOption), "Activate");
        if (diaActivate != null)
            harmony.Patch(diaActivate,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(DiaOption_Activate_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(DiaOption_Activate_Postfix)));

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPrefix("ColonyState.RemoteDialogTrade", WindowStack_Add_RemoteDialogTrade_Prefix);
        WindowLifecycleHub.RegisterAddPostfix("ColonyState.ChoiceLetter", WindowStack_Add_ChoiceLetter_Postfix);

        // ---- ARCH-U14 + PLAY-10: Universal IPlantToGrowSettable.SetPlantDefToGrow registration ----
        // Covers Zone_Growing, Building_PlantGrower, and any third-party planter/zone implementing IPlantToGrowSettable
        // (including Nice Plants Menu Dialog_PlantBrowser & Dubs Mint Menus).
        RegisterAllPlantToGrowSettables();

        // ---- ARCH-U16: UI-stack Apparel/Equipment direct drop hooks ----
        // (ITab_Bills & ITab_Entity FillTab diffs are dispatched via GenericITabCompSync's single InspectTabBase hub)

        var apparelTryDrop = AccessTools.Method(
            typeof(Pawn_ApparelTracker),
            nameof(Pawn_ApparelTracker.TryDrop),
            new[] { typeof(Apparel), typeof(Apparel).MakeByRefType(), typeof(IntVec3), typeof(bool) });
        if (apparelTryDrop != null)
        {
            harmony.Patch(
                apparelTryDrop,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(ApparelTracker_TryDrop_Prefix)));
        }

        var equipTryDrop = AccessTools.Method(
            typeof(Pawn_EquipmentTracker),
            nameof(Pawn_EquipmentTracker.TryDropEquipment),
            new[] { typeof(ThingWithComps), typeof(ThingWithComps).MakeByRefType(), typeof(IntVec3), typeof(bool) });
        if (equipTryDrop != null)
        {
            harmony.Patch(
                equipTryDrop,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(EquipmentTracker_TryDropEquipment_Prefix)));
        }

        // ---- Item 11: Trade atomic execution ----
        var tradeExec = AccessTools.Method(typeof(TradeDeal), nameof(TradeDeal.TryExecute), new[] { typeof(bool).MakeByRefType() });
        if (tradeExec != null)
            harmony.Patch(tradeExec, prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TradeDeal_TryExecute_Prefix)));

        // ---- Item 12: Prisoner / Slave GuestTracker ----
        var guestExcl = AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetExclusiveInteraction), new[] { typeof(PrisonerInteractionModeDef) });
        if (guestExcl != null)
            harmony.Patch(guestExcl, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GuestTracker_Mutated_Postfix)));

        var guestToggle = AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.ToggleNonExclusiveInteraction), new[] { typeof(PrisonerInteractionModeDef), typeof(bool) });
        if (guestToggle != null)
            harmony.Patch(guestToggle, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GuestTracker_Mutated_Postfix)));

        var guestNone = AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetNoInteraction));
        if (guestNone != null)
            harmony.Patch(guestNone, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GuestTracker_Mutated_Postfix)));

        // ---- Item 13: World Caravans (via UniversalActionRelay WorldObjectTracker + polymorphic Scribe_Deep ArrivalAction) ----
        UniversalActionRelay.Register(
            typeof(Caravan_PathFollower),
            nameof(Caravan_PathFollower.StartPath),
            new[] { typeof(PlanetTile), typeof(CaravanArrivalAction), typeof(bool), typeof(bool) },
            RelayMode.HostOnly);
        UniversalActionRelay.Register(
            AccessTools.PropertySetter(typeof(Caravan_PathFollower), nameof(Caravan_PathFollower.Paused)),
            RelayMode.HostOnly,
            callGuard: static (target, args) => target is Caravan_PathFollower { Moving: true } path &&
                args is [bool] && Find.WorldObjects.Caravans.Any(c => c.IsPlayerControlled && c.pather == path));

        // ---- Item 14: 5 Official DLCs core hooks (Royalty, Biotech, Anomaly) ----
        UniversalActionRelay.Register(
            typeof(Pawn_RoyaltyTracker),
            "AddPermit",
            new[] { typeof(RoyalTitlePermitDef), typeof(Faction) },
            RelayMode.HostAndBroadcast);

        var mechWorkMode = AccessTools.Method(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.SetWorkMode), new[] { typeof(MechWorkModeDef), typeof(GlobalTargetInfo) });
        if (mechWorkMode != null)
            harmony.Patch(mechWorkMode, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_Mutated_Postfix)));

        var mechAssign = AccessTools.Method(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.Assign), new[] { typeof(Pawn) });
        if (mechAssign != null)
            harmony.Patch(mechAssign, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_Mutated_Postfix)));

        var growthChoices = AccessTools.Method(typeof(ChoiceLetter_GrowthMoment), nameof(ChoiceLetter_GrowthMoment.MakeChoices), new[] { typeof(List<SkillDef>), typeof(Trait) });
        if (growthChoices != null)
            harmony.Patch(growthChoices, prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GrowthMoment_MakeChoices_Prefix)));

        // ---- Items 27, 28, 30, 32, 33: Rituals, Psychic Rituals, Ship & Transporter Launch ----
        RitualAndLaunchSync.ApplyAll(harmony);

        // ---- Items 25, 26: Deep Colony Dialogs, Gear, Training, AutoSlaughter, Policies & Caravans ----
        ColonyDialogAndCaravanSync.ApplyAll(harmony);

        // ---- Items 34, 35: Generic Rename/Naming & Animals/Wildlife/Pen/AutoCut ----
        RenameAndAnimalSync.ApplyAll(harmony);

        // ---- Items 36, 37: Container Drops, Fishing Zone & MapPortal/PocketMap ----
        ContainerFishingPortalSync.ApplyAll(harmony);

        // ---- Items 30, 31, 38, 39, 40: Global Defaults & Biotech/Ideology Dialogs ----
        GlobalAndDlcDialogSync.ApplyAll(harmony);

        // ---- Unified Engine-Level Relays (Colorable, Method Relay, ThingFilter, Cargo Windows, 0MultiplayerAPI, Generic ITab, Slider, PawnTable) ----
        var setColor = AccessTools.Method(typeof(CompColorable), nameof(CompColorable.SetColor), new[] { typeof(Color) });
        if (setColor != null) UniversalActionRelay.Register(setColor, RelayMode.HostAndBroadcast);
        var disableColor = AccessTools.Method(typeof(CompColorable), nameof(CompColorable.Disable), Type.EmptyTypes);
        if (disableColor != null) UniversalActionRelay.Register(disableColor, RelayMode.HostAndBroadcast);

        UniversalActionRelay.Initialize(harmony);
        UniversalFilterRelay.ApplyAll(harmony);
        UniversalTransferableRelay.ApplyAll(harmony);
        MultiplayerApiShim.ApplyAll(harmony);
        GenericITabCompSync.ApplyAll(harmony);
        UniversalGizmoSliderSync.ApplyAll(harmony);
        UniversalPawnTableSync.ApplyAll(harmony);

        // ---- Item 29: Royalty Psycasts, Farskip, Permits & Shuttle Launch (via UniversalActionRelay) ----
        RoyaltyAndAbilityRelaySync.ApplyAll(harmony);

        // ---- Item 20–22: Soft-Reflection Heavy Mod Compat Bridges (via UniversalActionRelay) ----
        ModCompatRelayBridge.ApplyAll(harmony);
        RemotePromptBridge.ApplyHostIsolationPatches(harmony);
    }

    // ---- Host & Client packet dispatch ----

    public static void HandleTimeControlOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing || Current.Game?.tickManager == null)
            return;
        if (!ColonyStateProtocol.TryDecodeTimeControl(payload, out var req)) return;
        if (req.HostEpoch != RimStreamSession.HostEpoch) return;

        var tm = Current.Game.tickManager;
        if (req.Action == TimeControlAction.TogglePaused)
            tm.TogglePaused();
        else
            tm.CurTimeSpeed = (TimeSpeed)req.Speed;

        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    public static void HandleColonyStateOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(payload, out var act)) return;
        if (act.HostEpoch != RimStreamSession.HostEpoch) return;

        int beforeBroadcasts = _broadcastCounter;
        bool applied = ApplyActionLocally(act, isHost: true, sourcePeerId: peerId);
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
            or ColonyStateActionKind.UniversalOrderedJob);
    }

    public static void BroadcastMapRemoved(int mapId)
    {
        if (!CanBroadcastFromHost) return;
        BroadcastColonyState(new ColonyStateActionPayload(
            RimStreamSession.HostEpoch, mapId, 0,
            ColonyStateActionKind.RemoveMap, mapId, 0, string.Empty, string.Empty));
    }

    public static void HandleColonyStateOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(payload, out var act)) return;
        if (act.HostEpoch != expectedEpoch) return;

        MirrorSyncRuntime.RunAsRemoteApply(() => ApplyActionLocally(act, isHost: false));
    }

    private static bool ApplyActionLocally(ColonyStateActionPayload act, bool isHost, int sourcePeerId = 0)
    {
        switch (act.Kind)
        {
            case ColonyStateActionKind.WorkPriority:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var workDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail(act.DefName);
                if (pawn?.workSettings == null || workDef == null) return false;
                if (act.IntParam < 0 || act.IntParam > 4) return false;
                if (act.IntParam != 0 && pawn.WorkTypeIsDisabled(workDef)) return false;
                if (!pawn.workSettings.EverWork)
                {
                    try { pawn.workSettings.EnableAndInitializeIfNotAlreadyInitialized(); } catch { }
                    if (!pawn.workSettings.EverWork) return false;
                }
                pawn.workSettings.SetPriority(workDef, act.IntParam);
                return true;
            }

            case ColonyStateActionKind.Timetable:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var taDef = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(act.DefName);
                if (pawn?.timetable == null || taDef == null || act.IntParam < 0 || act.IntParam >= 24) return false;
                pawn.timetable.SetAssignment(act.IntParam, taDef);
                return true;
            }

            case ColonyStateActionKind.ApparelPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var policy = Current.Game?.outfitDatabase?.AllOutfits?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.outfits == null || policy == null) return false;
                pawn.outfits.CurrentApparelPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.FoodPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var policy = Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.foodRestriction == null || policy == null) return false;
                pawn.foodRestriction.CurrentFoodPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.DrugPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var policy = Current.Game?.drugPolicyDatabase?.AllPolicies?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.drugs == null || policy == null) return false;
                pawn.drugs.CurrentPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.ReadingPolicy:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var policy = Current.Game?.readingPolicyDatabase?.AllReadingPolicies?.FirstOrDefault(p => p.id == act.IntParam);
                if (pawn?.reading == null || policy == null) return false;
                pawn.reading.CurrentPolicy = policy;
                return true;
            }

            case ColonyStateActionKind.AllowedArea:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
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
                if (map == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                var thing = FindThingOnMap(map, act.TargetId);
                if (thing is not IBillGiver giver || giver.BillStack == null) return false;
                if (!ThingScribeSerializer.TryRefreshExposableInPlace(giver.BillStack, act.XmlPayload, map))
                    return false;
                if (isHost)
                    MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
                return true;
            }

            case ColonyStateActionKind.StorageSettingsScribe:
            {
                var map = FindMap(act.MapId);
                if (map == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                if (act.IntParam == 1) // Zone
                {
                    var zone = map.zoneManager?.AllZones?.FirstOrDefault(z => z.ID == act.TargetId);
                    if (zone is not IStoreSettingsParent parent) return false;
                    var settings = parent.GetStoreSettings();
                    if (settings == null) return false;
                    if (!ThingScribeSerializer.TryRefreshExposableInPlace(settings, act.XmlPayload, map))
                        return false;
                    parent.Notify_SettingsChanged();
                    if (isHost)
                        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
                    return true;
                }
                else // Thing
                {
                    var thing = FindThingOnMap(map, act.TargetId);
                    if (thing is not IStoreSettingsParent parent) return false;
                    var settings = parent.GetStoreSettings();
                    if (settings == null) return false;
                    if (!ThingScribeSerializer.TryRefreshExposableInPlace(settings, act.XmlPayload, map))
                        return false;
                    parent.Notify_SettingsChanged();
                    if (isHost)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, map);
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
                        RimStreamSession.HostEpoch,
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
                if (picked.resolveTree)
                {
                    Find.LetterStack!.RemoveLetter(letter);
                    CloseOpenChoiceLetterWindows(letter.ID);
                }
                else if (Find.LetterStack?.LettersListForReading != null &&
                         !Find.LetterStack.LettersListForReading.Contains(letter))
                {
                    CloseOpenChoiceLetterWindows(letter.ID);
                }
                return true;
            }

            case ColonyStateActionKind.GuestTrackerScribe:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (pawn?.guest == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                return ThingScribeSerializer.TryRefreshExposableInPlace(pawn.guest, act.XmlPayload, pawn.MapHeld);
            }

            case ColonyStateActionKind.CaravanStartPath:
            {
                var caravans = Find.WorldObjects?.Caravans;
                if (caravans == null) return false;
                var caravan = caravans.FirstOrDefault(c => c != null && c.ID == act.TargetId);
                if (caravan?.pather == null) return false;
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
                var map = FindMap(act.MapId);
                if (map == null || Current.Game == null) return false;
                Current.Game.DeinitAndRemoveMap(map, notifyPlayer: false);
                return true;
            }

            case ColonyStateActionKind.RoyaltyAddPermit:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                var permit = DefDatabase<RoyalTitlePermitDef>.GetNamedSilentFail(act.DefName);
                var faction = Find.FactionManager?.AllFactionsListForReading?.FirstOrDefault(f => f.loadID == act.IntParam);
                if (pawn?.royalty == null || permit == null || faction == null) return false;
                pawn.royalty.AddPermit(permit, faction);
                return true;
            }

            case ColonyStateActionKind.MechanitorTrackerScribe:
            {
                var pawn = FindPawn(act.MapId, act.TargetId);
                if (pawn?.mechanitor == null || string.IsNullOrEmpty(act.XmlPayload)) return false;
                return ThingScribeSerializer.TryRefreshExposableInPlace(pawn.mechanitor, act.XmlPayload, pawn.MapHeld);
            }

            case ColonyStateActionKind.GrowthMomentChoices:
            {
                var letters = Find.LetterStack?.LettersListForReading;
                if (letters == null) return false;
                var gm = letters.FirstOrDefault(l => l != null && l.ID == act.TargetId) as ChoiceLetter_GrowthMoment;
                if (gm == null || gm.choiceMade) return false;
                var skills = new List<SkillDef>();
                if (!string.IsNullOrEmpty(act.DefName))
                {
                    foreach (string sName in act.DefName.Split(','))
                    {
                        var sDef = DefDatabase<SkillDef>.GetNamedSilentFail(sName);
                        if (sDef != null) skills.Add(sDef);
                    }
                }
                Trait? chosenTrait = null;
                if (!string.IsNullOrEmpty(act.XmlPayload) && gm.traitChoices != null)
                {
                    string[] parts = act.XmlPayload.Split('|');
                    string tDefName = parts[0];
                    int deg = parts.Length > 1 && int.TryParse(parts[1], out int d) ? d : 0;
                    chosenTrait = gm.traitChoices.FirstOrDefault(t => t?.def?.defName == tDefName && t.Degree == deg);
                }
                gm.MakeChoices(skills, chosenTrait);
                return true;
            }

            case ColonyStateActionKind.HoldingPlatformSettings:
            {
                var map = FindMap(act.MapId);
                if (map == null) return false;
                var thing = FindThingOnMap(map, act.TargetId);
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
                if (!ThingScribeSerializer.TryDeserializeJob(act.XmlPayload, map, out var hostJob) ||
                    hostJob == null ||
                    !IsValidOrderedJobForPawn(pawn, hostJob))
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

            default:
                return RitualAndLaunchSync.TryApplyAction(act, isHost) ||
                       ColonyDialogAndCaravanSync.TryApplyAction(act, isHost) ||
                       RenameAndAnimalSync.TryApplyAction(act, isHost) ||
                       ContainerFishingPortalSync.TryApplyAction(act, isHost, sourcePeerId) ||
                       GlobalAndDlcDialogSync.TryApplyAction(act, isHost) ||
                       UniversalActionRelay.TryApplyAction(act, isHost) ||
                       UniversalFilterRelay.TryApplyAction(act) ||
                       GenericITabCompSync.TryApplyAction(act, isHost, sourcePeerId) ||
                       UniversalConfigDialogRelay.TryApplyAction(act, isHost, sourcePeerId) ||
                       UniversalGizmoSliderSync.TryApplyAction(act, isHost) ||
                       UniversalPawnTableSync.TryApplyAction(act, isHost);
        }
    }

    // ---- Harmony Hooks: Item 7 ----

    private static bool TickManager_SetCurTimeSpeed_Prefix(TimeSpeed value)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0) return false;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var msg = new TimeControlPayload(RimStreamSession.HostEpoch, seq, TimeControlAction.SetSpeed, (byte)value);
        RimStreamSession.TrySendToHost(PacketType.TimeControlRequest, ColonyStateProtocol.EncodeTimeControl(msg));
        return false;
    }

    private static bool TickManager_TogglePaused_Prefix()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0) return false;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var msg = new TimeControlPayload(RimStreamSession.HostEpoch, seq, TimeControlAction.TogglePaused, 0);
        RimStreamSession.TrySendToHost(PacketType.TimeControlRequest, ColonyStateProtocol.EncodeTimeControl(msg));
        return false;
    }

    // ---- Harmony Hooks: Item 8 (Worktable Bills) ----

    private static void BillStack_Mutated_Postfix(BillStack __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance?.billGiver is not Thing giverThing || !giverThing.Spawned || giverThing.Map == null)
            return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (ThingScribeSerializer.TrySerializeExposable(__instance, out string xml))
            {
                SendClientStateAction(giverThing.Map.uniqueID, ColonyStateActionKind.BillStackScribe, giverThing.thingIDNumber, 0, string.Empty, xml);
            }
        }
        else if (CanBroadcastFromHost)
        {
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(giverThing, giverThing.Map);
        }
    }

    private static void WindowStack_TryRemove_Postfix(Window __0, bool __result)
    {
        if (!__result || MirrorSyncRuntime.IsApplyingRemote || __0 is not Dialog_BillConfig dialog) return;
        var bill = DialogBillConfigBillField?.GetValue(dialog) as Bill;
        if (bill?.billStack != null)
        {
            BillStack_Mutated_Postfix(bill.billStack);
        }
    }

    private static void StorageSettings_Changed_Postfix(StorageSettings __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance?.owner == null) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (!ThingScribeSerializer.TrySerializeExposable(__instance, out string xml)) return;
            if (__instance.owner is Zone zone && zone.Map != null)
            {
                SendClientStateAction(zone.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, zone.ID, 1, string.Empty, xml);
            }
            else if (__instance.owner is Thing thing && thing.Spawned && thing.Map != null)
            {
                SendClientStateAction(thing.Map.uniqueID, ColonyStateActionKind.StorageSettingsScribe, thing.thingIDNumber, 0, string.Empty, xml);
            }
        }
        else if (CanBroadcastFromHost)
        {
            if (__instance.owner is Zone zone && zone.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(zone.Map, MapSubstateKind.Zones);
            else if (__instance.owner is Thing thing && thing.Spawned && thing.Map != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.Map);
        }
    }

    // ---- Harmony Hooks: Item 10 (ChoiceLetter Dialogs) ----

    public static void ClearTrackedChoiceLetterWindows()
    {
        OpenChoiceLetterWindowsById.Clear();
    }

    public static void TrackOpenChoiceLetterWindow(int letterId, Window? window)
    {
        if (window == null) return;
        if (!OpenChoiceLetterWindowsById.TryGetValue(letterId, out var list))
        {
            list = new List<System.WeakReference<Window>>(2);
            OpenChoiceLetterWindowsById[letterId] = list;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out var existing))
            {
                list.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, window))
            {
                return;
            }
        }
        list.Add(new System.WeakReference<Window>(window));
    }

    public static int CloseOpenChoiceLetterWindows(int letterId)
    {
        int closed = 0;
        var ws = Find.WindowStack;
        if (OpenChoiceLetterWindowsById.TryGetValue(letterId, out var list))
        {
            OpenChoiceLetterWindowsById.Remove(letterId);
            if (ws != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].TryGetTarget(out var win) && win != null && ws.IsOpen(win))
                    {
                        if (ws.TryRemove(win, doCloseSound: false))
                            closed++;
                    }
                }
            }
        }

        if (ws?.Windows != null)
        {
            var snapshot = ws.Windows;
            for (int i = snapshot.Count - 1; i >= 0; i--)
            {
                var win = snapshot[i];
                if (win == null) continue;
                bool match = (ChoiceLetterDialogs.TryGetValue(win, out var idBox) && idBox.Value == letterId) ||
                             (FindChoiceLetterField(win) is ChoiceLetter cl && cl.ID == letterId);
                if (match && ws.TryRemove(win, doCloseSound: false))
                {
                    closed++;
                }
            }
        }
        return closed;
    }

    private static void ChoiceLetter_OpenLetter_Postfix(ChoiceLetter __instance)
    {
        if (__instance == null || Find.WindowStack == null) return;
        bool isMirror = MirrorWorldBootstrap.IsCurrentGameMirror;
        var windows = Find.WindowStack.Windows;
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            var win = windows[i];
            if (win is Dialog_NodeTree dlg)
            {
                // PLAY-40: Track open ChoiceLetter dialogs on BOTH Host and Client so when either side
                // resolves/removes the letter, the peer's locally-opened forcePause dialog auto-closes.
                TrackOpenChoiceLetterWindow(__instance.ID, dlg);
                if (isMirror)
                {
                    ChoiceLetterDialogs.Remove(dlg);
                    ChoiceLetterDialogs.Add(dlg, new StrongBox<int>(__instance.ID));
                }
                break;
            }
            if (win != null && ThingScribeSerializer.IsNonCoreModType(win.GetType()))
            {
                TrackOpenChoiceLetterWindow(__instance.ID, win);
                if (isMirror)
                {
                    WrapChoiceLetterOptions(__instance, win);
                }
                break;
            }
        }
    }

    private static void WindowStack_Add_ChoiceLetter_Postfix(Window __0)
    {
        if (__0 == null || __0 is Dialog_NodeTree) return;
        if (!ThingScribeSerializer.IsNonCoreModType(__0.GetType())) return;

        var letter = FindChoiceLetterField(__0);
        if (letter != null)
        {
            TrackOpenChoiceLetterWindow(letter.ID, __0);
            if (MirrorWorldBootstrap.IsCurrentGameMirror && !MirrorSyncRuntime.IsApplyingRemote)
            {
                WrapChoiceLetterOptions(letter, __0);
            }
        }
    }

    internal static ChoiceLetter? FindChoiceLetterField(object window)
    {
        for (Type? t = window.GetType(); t != null && t != typeof(Window) && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!typeof(ChoiceLetter).IsAssignableFrom(fields[i].FieldType)) continue;
                try
                {
                    if (fields[i].GetValue(window) is ChoiceLetter cl)
                        return cl;
                }
                catch
                {
                    // Ignore inaccessible field
                }
            }
        }
        return null;
    }

    internal static int WrapChoiceLetterOptions(ChoiceLetter letter, Window? ownerWindow)
    {
        if (letter == null) return 0;
        IEnumerable<DiaOption>? choices;
        try
        {
            choices = letter.Choices;
        }
        catch
        {
            return 0;
        }
        if (choices == null) return 0;

        int wrappedCount = 0;
        int idx = 0;
        var winRef = ownerWindow != null ? new System.WeakReference<Window>(ownerWindow) : null;
        foreach (var opt in choices)
        {
            int capturedIdx = idx++;
            if (opt == null || opt.disabled || opt.hyperlink.def != null) continue;
            if (WrappedChoiceOptions.TryGetValue(opt, out _)) continue;

            int letterId = letter.ID;
            string optText = DiaOptionTextField?.GetValue(opt) as string ?? string.Empty;
            var origAction = opt.action;
            opt.action = () =>
            {
                if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
                {
                    origAction?.Invoke();
                    return;
                }
                SendClientStateAction(-1, ColonyStateActionKind.ChoiceLetterOption, letterId, capturedIdx, optText);
                if (winRef != null && winRef.TryGetTarget(out var win) && Find.WindowStack != null && Find.WindowStack.IsOpen(win))
                {
                    Find.WindowStack.TryRemove(win, doCloseSound: false);
                }
            };
            WrappedChoiceOptions.Add(opt, new StrongBox<bool>(true));
            wrappedCount++;
        }
        return wrappedCount;
    }

    internal readonly struct BillTabBeforeState
    {
        public readonly IBillGiver? Giver;
        public readonly ulong Hash;
        public BillTabBeforeState(IBillGiver? giver, ulong hash)
        {
            Giver = giver;
            Hash = hash;
        }
    }

    internal static bool CanRelayPawnWorkPriority(object? instance, object?[]? args)
    {
        if (instance is not Pawn_WorkSettings ws || args is not { Length: >= 1 } || args[0] is not WorkTypeDef workType)
            return false;
        int priority = args.Length >= 2 && args[1] is int p ? p : -1;
        var pawn = WorkSettingsPawnField?.GetValue(ws) as Pawn;
        if (pawn == null) return false;
        // PLAY-55: Quest/refugee pawns joining via Quest.Accept run Pawn_WorkSettings.EnableAndInitialize() -> SetPriority(...)
        // on Host and broadcast SetPriority before the frame-end ThingSpawn / Pawn delta initializes ws.EverWork on Client.
        // Check !ws.EverWork before WorkTypeIsDisabled, never relay outbound uninitialized workSettings, and lazily initialize on remote replay.
        if (!ws.EverWork)
        {
            if (!MirrorSyncRuntime.IsApplyingRemote)
                return false;
            try
            {
                ws.EnableAndInitializeIfNotAlreadyInitialized();
            }
            catch { }
            if (!ws.EverWork)
                return false;
        }
        try
        {
            if (priority != 0 && pawn.WorkTypeIsDisabled(workType))
                return false;
        }
        catch
        {
            return false;
        }
        return true;
    }

    private static void RegisterAllPlantToGrowSettables()
    {
        UniversalActionRelay.Register(typeof(Zone_Growing), nameof(Zone_Growing.SetPlantDefToGrow),
            new[] { typeof(ThingDef) }, RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(typeof(Building_PlantGrower), nameof(Building_PlantGrower.SetPlantDefToGrow),
            new[] { typeof(ThingDef) }, RelayMode.HostAndBroadcast);

        foreach (var type in GenTypes.AllTypes)
        {
            if (type == null || type.IsInterface || type.IsAbstract || !typeof(IPlantToGrowSettable).IsAssignableFrom(type))
                continue;
            var declared = AccessTools.DeclaredMethod(type, nameof(IPlantToGrowSettable.SetPlantDefToGrow), new[] { typeof(ThingDef) });
            if (declared != null && !declared.IsAbstract)
                UniversalActionRelay.Register(declared, RelayMode.HostAndBroadcast);
        }
    }

    internal static bool TryBeginBillsTabCapture(ITab_Bills tab, out BillTabBeforeState state)
    {
        state = default;
        if (MirrorSyncRuntime.IsApplyingRemote) return false;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return false;
        var ev = Event.current;
        if (ev == null || (ev.type != EventType.MouseDown && ev.type != EventType.MouseUp && ev.type != EventType.KeyDown && ev.type != EventType.KeyUp && ev.type != EventType.Used))
            return false;
        if (ITabBillsSelTableProp?.GetValue(tab) is not IBillGiver giver || giver.BillStack == null)
            return false;
        state = new BillTabBeforeState(giver, ComputeBillStackSignature(giver.BillStack));
        return true;
    }

    internal static void EndBillsTabCapture(BillTabBeforeState state)
    {
        if (state.Giver?.BillStack == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        ulong after = ComputeBillStackSignature(state.Giver.BillStack);
        if (after != state.Hash)
        {
            BillStack_Mutated_Postfix(state.Giver.BillStack);
        }
    }

    internal static ulong ComputeBillStackSignature(BillStack stack)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= prime;
        }

        Mix(ref h, (ulong)stack.Count);
        for (int i = 0; i < stack.Count; i++)
        {
            var b = stack[i];
            if (b == null) continue;
            Mix(ref h, (ulong)(uint)RuntimeHelpers.GetHashCode(b));
            string rDef = b.recipe?.defName ?? string.Empty;
            for (int c = 0; c < rDef.Length; c++) Mix(ref h, rDef[c]);
            Mix(ref h, b.suspended ? 1UL : 0UL);
            Mix(ref h, b.deleted ? 2UL : 0UL);
            Mix(ref h, (ulong)(uint)b.allowedSkillRange.min);
            Mix(ref h, (ulong)(uint)b.allowedSkillRange.max);
            Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(b.ingredientSearchRadius));
            if (b is Bill_Production bp)
            {
                Mix(ref h, bp.paused ? 4UL : 0UL);
                Mix(ref h, (ulong)(uint)bp.repeatCount);
                Mix(ref h, (ulong)(uint)bp.targetCount);
                Mix(ref h, bp.pauseWhenSatisfied ? 8UL : 0UL);
                Mix(ref h, (ulong)(uint)bp.unpauseWhenYouHave);
                Mix(ref h, bp.includeEquipped ? 16UL : 0UL);
                Mix(ref h, bp.includeTainted ? 32UL : 0UL);
                string rm = bp.repeatMode?.defName ?? string.Empty;
                for (int c = 0; c < rm.Length; c++) Mix(ref h, rm[c]);
                string sm = bp.GetStoreMode()?.defName ?? string.Empty;
                for (int c = 0; c < sm.Length; c++) Mix(ref h, sm[c]);
            }
        }
        return h;
    }

    private static bool ApparelTracker_TryDrop_Prefix(
        Pawn_ApparelTracker __instance,
        Apparel ap,
        out Apparel? resultingAp,
        ref bool __result)
    {
        resultingAp = null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || Event.current == null)
            return true;
        if (__instance == null || ap == null) return true;
        var pawn = ApparelTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || !CanPlayerOrderPawn(pawn))
            return true;
        SendClientStateAction(pawn.Map.uniqueID, ColonyStateActionKind.GearAction, pawn.thingIDNumber, ap.thingIDNumber, "drop");
        __result = true;
        return false;
    }

    private static bool EquipmentTracker_TryDropEquipment_Prefix(
        Pawn_EquipmentTracker __instance,
        ThingWithComps eq,
        out ThingWithComps? resultingEq,
        ref bool __result)
    {
        resultingEq = null;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote || Event.current == null)
            return true;
        if (__instance == null || eq == null) return true;
        var pawn = EquipmentTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || !CanPlayerOrderPawn(pawn))
            return true;
        SendClientStateAction(pawn.Map.uniqueID, ColonyStateActionKind.GearAction, pawn.thingIDNumber, eq.thingIDNumber, "drop");
        __result = true;
        return false;
    }

    private static void DiaOption_Activate_Postfix(DiaOption __instance)
    {
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote) return;
        if (__instance?.dialog is Dialog_NodeTree dlg)
            WorldEventSync.NotifyHostDialogNodeChanged(dlg);
    }

    private static bool DiaOption_Activate_Prefix(DiaOption __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance?.dialog is not Dialog_NodeTree dlg) return true;
        if (!ChoiceLetterDialogs.TryGetValue(dlg, out var letterIdBox)) return true;
        if (__instance.hyperlink.def != null || __instance.disabled) return true;

        int optIdx = -1;
        if (DialogNodeTreeCurNodeField?.GetValue(dlg) is DiaNode curNode && curNode.options != null)
        {
            optIdx = curNode.options.IndexOf(__instance);
        }
        string optText = DiaOptionTextField?.GetValue(__instance) as string ?? string.Empty;
        if (optText.Length > 60) optText = optText.Substring(0, 60);

        SendClientStateAction(-1, ColonyStateActionKind.ChoiceLetterOption, letterIdBox.Value, optIdx, optText);
        if (__instance.resolveTree)
            dlg.Close(doCloseSound: true);
        return false;
    }

    // ---- Harmony Hooks: Item 11 (Trade atomic execution) ----

    private static bool TradeDeal_TryExecute_Prefix(TradeDeal __instance, ref bool actuallyTraded, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        actuallyTraded = false;
        __result = false;
        if (_pendingTrade != null) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0 || __instance == null || TradeSession.trader == null)
            return false;

        TradeTraderKind traderKind;
        int traderId;
        int mapId;
        if (TradeSession.trader is Pawn traderPawn)
        {
            traderKind = TradeTraderKind.Pawn;
            traderId = traderPawn.thingIDNumber;
            mapId = traderPawn.MapHeld?.uniqueID ?? -1;
        }
        else if (TradeSession.trader is PassingShip ship)
        {
            traderKind = TradeTraderKind.PassingShip;
            traderId = GetPassingShipLoadId(ship);
            mapId = ship.Map?.uniqueID ?? -1;
        }
        else if (TradeSession.trader is Settlement settlement)
        {
            traderKind = TradeTraderKind.Settlement;
            traderId = settlement.ID;
            mapId = -1;
        }
        else
        {
            return false;
        }

        if (!TryCollectTradeItems(__instance.AllTradeables, out var items))
        {
            TradeFeedback("RimStream_TradeRejected");
            return false;
        }
        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var currency = TradeSession.giftMode ? null : __instance.CurrencyTradeable;
        var req = new TradeExecutePayload(RimStreamSession.HostEpoch, mapId, seq, traderKind, traderId,
            TradeSession.playerNegotiator?.thingIDNumber ?? -1, TradeSession.giftMode, items,
            currency?.CountToTransferToSource ?? 0, Math.Max(0, -(currency?.CountPostDealFor(Transactor.Trader) ?? 0)));
        if (!RimStreamSession.TrySendToHost(PacketType.TradeExecuteRequest, ColonyStateProtocol.EncodeTradeExecute(req)))
        {
            TradeFeedback("RimStream_SendFailed");
            return false;
        }
        _pendingTrade = new PendingTrade(seq, __instance, FindActiveTradeWindow());
        TradeFeedback("RimStream_TradeWaiting");
        return false;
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
                RimStreamSession.HostEpoch, mapId, 0,
                ColonyStateActionKind.GuestTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml));
        }
    }

    // ---- Harmony Hooks: Item 14 (5 Official DLCs) ----

    private static void MechanitorControlGroup_Mutated_Postfix(MechanitorControlGroup __instance)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance?.Tracker?.Pawn == null) return;
        var pawn = __instance.Tracker.Pawn;
        if (!ThingScribeSerializer.TrySerializeExposable(__instance.Tracker, out string xml)) return;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            SendClientStateAction(mapId, ColonyStateActionKind.MechanitorTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml);
        }
        else if (CanBroadcastFromHost)
        {
            BroadcastColonyState(new ColonyStateActionPayload(
                RimStreamSession.HostEpoch, mapId, 0,
                ColonyStateActionKind.MechanitorTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml));
        }
    }

    private static bool GrowthMoment_MakeChoices_Prefix(ChoiceLetter_GrowthMoment __instance, List<SkillDef> skills, Trait trait)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance == null) return false;
        string skillCsv = skills == null ? string.Empty : string.Join(",", skills.Where(s => s != null).Select(s => s.defName));
        string traitSpec = trait?.def == null ? string.Empty : $"{trait.def.defName}|{trait.Degree}";
        SendClientStateAction(-1, ColonyStateActionKind.GrowthMomentChoices, __instance.ID, 0, skillCsv, traitSpec);
        return false;
    }

    internal static bool TryBeginEntityTabCapture(out (CompHoldingPlatformTarget? Comp, int Packed) state)
    {
        state = default;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return false;
        var comp = GetSelectedHoldingPlatformTarget();
        if (comp == null) return false;
        state = (comp, ((int)comp.containmentMode & 0xFF) | (comp.extractBioferrite ? 0x100 : 0));
        return true;
    }

    internal static void EndEntityTabCapture((CompHoldingPlatformTarget? Comp, int Packed) state)
    {
        if (state.Comp?.parent == null || !MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return;
        int after = ((int)state.Comp.containmentMode & 0xFF) | (state.Comp.extractBioferrite ? 0x100 : 0);
        if (after != state.Packed)
            SendHoldingPlatformSettingsFromClient(state.Comp);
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

    private static CompHoldingPlatformTarget? GetSelectedHoldingPlatformTarget()
    {
        var sel = Find.Selector?.SingleSelectedThing;
        if (sel is Building_HoldingPlatform plat && plat.HeldPawn != null)
            return plat.HeldPawn.TryGetComp<CompHoldingPlatformTarget>();
        return sel?.TryGetComp<CompHoldingPlatformTarget>();
    }

    // ---- Helpers ----

    private static ITrader? ResolveTrader(int mapId, TradeTraderKind kind, int traderId)
    {
        switch (kind)
        {
            case TradeTraderKind.Pawn:
                return FindPawn(mapId, traderId);
            case TradeTraderKind.PassingShip:
            {
                var map = FindMap(mapId);
                var ships = map?.passingShipManager?.passingShips;
                if (ships != null)
                {
                    for (int i = 0; i < ships.Count; i++)
                        if (GetPassingShipLoadId(ships[i]) == traderId && ships[i] is ITrader t) return t;
                }
                return null;
            }
            case TradeTraderKind.Settlement:
            {
                var settlements = Find.WorldObjects?.Settlements;
                if (settlements != null)
                {
                    for (int i = 0; i < settlements.Count; i++)
                        if (settlements[i].ID == traderId) return settlements[i];
                }
                return null;
            }
            default:
                return null;
        }
    }

    private static int GetPassingShipLoadId(PassingShip ship)
    {
        return PassingShipLoadIdField?.GetValue(ship) is int id ? id : -1;
    }

    internal static bool CanPlayerOrderPawn(Pawn? pawn)
    {
        if (pawn == null) return false;
        var playerFaction = Faction.OfPlayerSilentFail;
        return playerFaction != null &&
               (pawn.Faction == playerFaction || pawn.HostFaction == playerFaction);
    }

    internal static bool CanBroadcastFromHost =>
        RimStreamSession.IsHost &&
        RimStreamSession.HostEpoch > 0 &&
        RimStreamSession.AuthenticatedPeerCount > 0 &&
        Current.ProgramState == ProgramState.Playing &&
        !MirrorSyncRuntime.IsApplyingRemote;

    internal static void SendClientStateAction(int mapId, ColonyStateActionKind kind, int targetId, int intParam, string defName, string xml = "")
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0) return;
        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var msg = new ColonyStateActionPayload(RimStreamSession.HostEpoch, mapId, seq, kind, targetId, intParam, defName, xml);
        RimStreamSession.TrySendToHost(PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(msg));
    }

    internal static void EmitStateAction(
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
            UniversalConfigDialogRelay.TestEmitOverride(isClient, mapId, kind, targetId, intParam, defName, xml);
            return;
        }
        if (isClient)
        {
            SendClientStateAction(mapId, kind, targetId, intParam, defName, xml);
        }
        else if (CanBroadcastFromHost)
        {
            BroadcastColonyState(new ColonyStateActionPayload(
                RimStreamSession.HostEpoch, mapId, 0, kind, targetId, intParam, defName, xml));
        }
    }

    internal static void BroadcastColonyState(in ColonyStateActionPayload msg)
    {
        _broadcastCounter++;
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0) return;
        byte[] bytes = ColonyStateProtocol.EncodeColonyStateAction(msg);
        for (int i = 0; i < peers.Count; i++)
        {
            if (MirrorWorldBootstrap.CanPublish(peers[i].PeerId))
                RimStreamSession.TrySendToPeer(peers[i].PeerId, PacketType.ColonyStateAction, bytes, dropIfFull: false);
        }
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

    internal static Map? FindMap(int mapId) => EntityLookup.FindMap(mapId);

    internal static Thing? FindThingOnMap(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);

    internal static Pawn? FindPawn(int mapId, int pawnId) => EntityLookup.FindPawnEverywhere(mapId, pawnId);
}
