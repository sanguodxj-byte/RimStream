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
/// ColonyStateSync Harmony patch registration, UniversalActionRelay bindings, and local UI intent interception guards.
/// </summary>
public static partial class ColonyStateSync
{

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

        var routePlannerShouldStop = AccessTools.PropertyGetter(typeof(WorldRoutePlanner), "ShouldStop");
        if (routePlannerShouldStop != null)
            harmony.Patch(routePlannerShouldStop, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(WorldRoutePlanner_ShouldStop_Postfix)));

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

        var setBedOwnerType = AccessTools.PropertySetter(typeof(Building_Bed), nameof(Building_Bed.ForOwnerType));
        if (setBedOwnerType != null) UniversalActionRelay.Register(setBedOwnerType, RelayMode.HostAndBroadcast);

        // Mech Draft checkbox in Mechs PawnTable (PawnColumnWorker_DraftMech sets Pawn_DraftController.Drafted directly)
        var setDrafted = AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted));
        if (setDrafted != null)
        {
            UniversalActionRelay.Register(
                setDrafted,
                RelayMode.HostAndBroadcast,
                callGuard: static (target, _) => target is Pawn_DraftController { pawn: { Spawned: true } p } && p.Faction == Faction.OfPlayer);
        }

        // Schedule tab PasteTo mutates pawn.timetable.times[i] directly instead of calling SetAssignment
        var pasteTimetable = AccessTools.DeclaredMethod(typeof(PawnColumnWorker_CopyPasteTimetable), "PasteTo", new[] { typeof(Pawn) });
        if (pasteTimetable != null)
            harmony.Patch(pasteTimetable, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(CopyPasteTimetable_PasteTo_Postfix)));

        // Mechs tab AutoRepair column mutates CompMechRepairable.autoRepair field directly via Widgets.Checkbox
        var autoRepairDoCell = AccessTools.DeclaredMethod(typeof(PawnColumnWorker_AutoRepair), nameof(PawnColumnWorker.DoCell), new[] { typeof(Rect), typeof(Pawn), typeof(PawnTable) });
        if (autoRepairDoCell != null)
            harmony.Patch(autoRepairDoCell,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(AutoRepairColumn_DoCell_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(AutoRepairColumn_DoCell_Postfix)));

        // Biotech ITab_Pawn_Feeding baby food consumables checkboxes (pre-mutation change guard prevents IMGUI Repaint/Layout packet flood)
        UniversalActionRelay.Register(
            typeof(Pawn_FoodRestrictionTracker),
            nameof(Pawn_FoodRestrictionTracker.SetBabyFoodAllowed),
            new[] { typeof(ThingDef), typeof(bool) },
            RelayMode.HostAndBroadcast,
            callGuard: IsBabyFoodAllowedChange);

        // Per-pawn MedicalCareCategory, selfTend, hostilityResponse, forced apparel Reset, and PlaySettings toggles
        var medCareGenMenu = AccessTools.Method(typeof(MedicalCareUtility), "MedicalCareSelectButton_GenerateMenu", new[] { typeof(Pawn) });
        if (medCareGenMenu != null)
            harmony.Patch(medCareGenMenu, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MedicalCareSelectButton_GenerateMenu_Postfix)));

        var hostilityGenMenu = AccessTools.Method(typeof(HostilityResponseModeUtility), "DrawResponseButton_GenerateMenu", new[] { typeof(Pawn) });
        if (hostilityGenMenu != null)
            harmony.Patch(hostilityGenMenu, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(HostilityResponse_GenerateMenu_Postfix)));

        var drawOverviewTab = AccessTools.Method(typeof(HealthCardUtility), "DrawOverviewTab", new[] { typeof(Rect), typeof(Pawn), typeof(float) });
        if (drawOverviewTab != null)
            harmony.Patch(drawOverviewTab,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(HealthCardUtility_DrawOverviewTab_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(HealthCardUtility_DrawOverviewTab_Postfix)));

        var forcedReset = AccessTools.Method(typeof(OutfitForcedHandler), nameof(OutfitForcedHandler.Reset), Type.EmptyTypes);
        if (forcedReset != null)
            harmony.Patch(forcedReset, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(OutfitForcedHandler_Reset_Postfix)));

        var doMapControls = AccessTools.Method(typeof(PlaySettings), "DoMapControls", new[] { typeof(WidgetRow) });
        if (doMapControls != null)
            harmony.Patch(doMapControls,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(PlaySettings_DoMapControls_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(PlaySettings_DoMapControls_Postfix)));

        var doManualPrios = AccessTools.DeclaredMethod(typeof(MainTabWindow_Work), "DoManualPrioritiesCheckbox");
        if (doManualPrios != null)
            harmony.Patch(doManualPrios,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MainTabWindowWork_ManualPriorities_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MainTabWindowWork_ManualPriorities_Postfix)));

        UniversalActionRelay.Register(
            typeof(ResearchManager),
            nameof(ResearchManager.SetCurrentProject),
            new[] { typeof(ResearchProjectDef) },
            RelayMode.HostAndBroadcast,
            customTargetEncoder: static _ => RelayArgValue.NullValue,
            customTargetResolver: static _ => Find.ResearchManager);
        UniversalActionRelay.Register(
            typeof(ResearchManager),
            nameof(ResearchManager.StopProject),
            new[] { typeof(ResearchProjectDef) },
            RelayMode.HostAndBroadcast,
            customTargetEncoder: static _ => RelayArgValue.NullValue,
            customTargetResolver: static _ => Find.ResearchManager);

        // Vanilla & DLC declarative registrations via UniversalActionRelay (#7 items 12, 13, 14, 18, 21, 23)
        UniversalActionRelay.Register(
            typeof(Pawn_RelationsTracker),
            nameof(Pawn_RelationsTracker.SetPregnancyApproach),
            new[] { typeof(Pawn), typeof(PregnancyApproach) },
            RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(
            typeof(Pawn_InventoryStockTracker),
            nameof(Pawn_InventoryStockTracker.SetThingForGroup),
            new[] { typeof(InventoryStockGroupDef), typeof(ThingDef) },
            RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(
            typeof(Pawn_InventoryStockTracker),
            nameof(Pawn_InventoryStockTracker.SetCountForGroup),
            new[] { typeof(InventoryStockGroupDef), typeof(int) },
            RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(
            typeof(PawnBanishUtility),
            nameof(PawnBanishUtility.Banish),
            new[] { typeof(Pawn), typeof(PlanetTile), typeof(bool) },
            RelayMode.HostOnly);
        var royaltySetTitle = AccessTools.DeclaredMethod(
            typeof(Pawn_RoyaltyTracker),
            nameof(Pawn_RoyaltyTracker.SetTitle),
            new[] { typeof(Faction), typeof(RoyalTitleDef), typeof(bool), typeof(bool), typeof(bool) });
        if (royaltySetTitle != null)
        {
            UniversalActionRelay.Register(
                royaltySetTitle,
                RelayMode.HostOnly,
                afterHostExecute: OnRoyaltyTitleChangedOnHost);
        }
        UniversalActionRelay.Register(
            typeof(Pawn_RoyaltyTracker),
            nameof(Pawn_RoyaltyTracker.ResetPermitsAndPoints),
            new[] { typeof(Faction), typeof(RoyalTitleDef) },
            RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(
            typeof(Pawn_RoyaltyTracker),
            nameof(Pawn_RoyaltyTracker.RefundPermits),
            new[] { typeof(int), typeof(Faction) },
            RelayMode.HostAndBroadcast);
        UniversalActionRelay.Register(
            typeof(Pawn_PsychicEntropyTracker),
            nameof(Pawn_PsychicEntropyTracker.SetPsyfocusTarget),
            new[] { typeof(float) },
            RelayMode.HostAndBroadcast);

        var setDesiredConnection = AccessTools.PropertySetter(typeof(CompTreeConnection), nameof(CompTreeConnection.DesiredConnectionStrength));
        if (setDesiredConnection != null)
            UniversalActionRelay.Register(setDesiredConnection, RelayMode.HostAndBroadcast);

        var setForbidden = AccessTools.PropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden));
        if (setForbidden != null)
        {
            UniversalActionRelay.Register(
                setForbidden,
                RelayMode.HostOnly,
                callGuard: static (target, args) =>
                    target is CompForbiddable cf &&
                    cf.parent is { Spawned: true, Map: not null } &&
                    args is [bool desired] &&
                    desired != cf.Forbidden,
                afterHostExecute: static (target, _) =>
                {
                    if (target is CompForbiddable cf && cf.parent is { Spawned: true, Map: not null })
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(cf.parent, cf.parent.Map);
                });
        }

        var updateFlick = AccessTools.Method(typeof(FlickUtility), nameof(FlickUtility.UpdateFlickDesignation), new[] { typeof(Thing) });
        if (updateFlick != null)
        {
            harmony.Patch(
                updateFlick,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(FlickUtility_UpdateFlickDesignation_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(FlickUtility_UpdateFlickDesignation_HostPostfix)));
        }

        var setAllegianceColor = AccessTools.PropertySetter(typeof(Faction), nameof(Faction.AllegianceColor));
        if (setAllegianceColor != null)
        {
            UniversalActionRelay.Register(
                setAllegianceColor,
                RelayMode.HostAndBroadcast,
                afterRemoteApply: static (_, _) =>
                {
                    foreach (var mech in MechanitorUtility.MechsInPlayerFaction())
                        PortraitsCache.SetDirty(mech);
                });
        }

        // Xenogerm implant confirmation (atomic Host delete+create+xenogerm/targetPawn assignment)
        var xenoSetTarget = AccessTools.DeclaredMethod(typeof(Xenogerm), nameof(Xenogerm.SetTargetPawn), new[] { typeof(Pawn) });
        if (xenoSetTarget != null)
        {
            harmony.Patch(
                xenoSetTarget,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(Xenogerm_SetTargetPawn_Prefix)),
                finalizer: new HarmonyMethod(typeof(ColonyStateSync), nameof(Xenogerm_SetTargetPawn_Finalizer)));
        }

        // ---- Item 8: Worktable Bills ----
        // BillStack.AddBill catches FloatMenu recipe bill creation; inline Delete/Reorder/Repeat/Suspend edits
        // run through Universal Layer 1 (InspectTabBase hub -> TryBeginBillsTabCapture / EndBillsTabCapture),
        // and Dialog_BillConfig edits run through WindowLifecycleHub.
        var billStackMutPostfix = new HarmonyMethod(typeof(ColonyStateSync), nameof(BillStack_Mutated_Postfix));
        var addBill = AccessTools.Method(typeof(BillStack), nameof(BillStack.AddBill), new[] { typeof(Bill) });
        if (addBill != null)
            harmony.Patch(addBill, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(BillStack_AddBill_Postfix)));
        var setMedicalBillPart = AccessTools.PropertySetter(typeof(Bill_Medical), nameof(Bill_Medical.Part));
        if (setMedicalBillPart != null)
            harmony.Patch(setMedicalBillPart, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(BillMedical_SetPart_Postfix)));
        var delBill = AccessTools.Method(typeof(BillStack), nameof(BillStack.Delete), new[] { typeof(Bill) });
        if (delBill != null)
            harmony.Patch(delBill, postfix: billStackMutPostfix);
        var reorderBill = AccessTools.Method(typeof(BillStack), nameof(BillStack.Reorder), new[] { typeof(Bill), typeof(int) });
        if (reorderBill != null)
            harmony.Patch(reorderBill, postfix: billStackMutPostfix);
        var clearBill = AccessTools.Method(typeof(BillStack), nameof(BillStack.Clear), Type.EmptyTypes);
        if (clearBill != null)
            harmony.Patch(clearBill, postfix: billStackMutPostfix);

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterRemovePostfix("ColonyState.DialogBillConfig", WindowStack_TryRemove_Postfix);
        WindowLifecycleHub.RegisterAddPostfix("ColonyState.BillDropdown", WindowStack_Add_BillDropdown_Postfix);
        DropdownOptionCapture.Register(
            "ColonyStateSync.BillStackDropdown",
            BeginBillDropdownOptionCapture,
            EndBillDropdownOptionCapture);

        // ---- Item 8: StorageSettings (Zones, Storage Buildings, ThingComps & Turret gun comps) ----
        var setStoragePrio = AccessTools.PropertySetter(typeof(StorageSettings), nameof(StorageSettings.Priority));
        if (setStoragePrio != null)
            harmony.Patch(setStoragePrio, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettings_Changed_Postfix)));

        var tryNotifyChanged = AccessTools.Method(typeof(StorageSettings), "TryNotifyChanged");
        if (tryNotifyChanged != null)
            harmony.Patch(tryNotifyChanged, postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettings_Changed_Postfix)));

        // Coalesce bulk ThingFilter / StorageSettings mutations into ONE atomic packet instead of per-def packet storms.
        var batchPrefix = new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettingsBatch_Prefix));
        var batchFinalizer = new HarmonyMethod(typeof(ColonyStateSync), nameof(StorageSettingsBatch_Finalizer));
        MethodBase?[] bulkFilterMethods =
        [
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetAllow), new[] { typeof(ThingCategoryDef), typeof(bool), typeof(IEnumerable<ThingDef>), typeof(IEnumerable<SpecialThingFilterDef>) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetAllow), new[] { typeof(StuffCategoryDef), typeof(bool) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetAllow), new[] { typeof(ThingDef), typeof(bool) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetAllowAll), new[] { typeof(ThingFilter), typeof(bool) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetDisallowAll), new[] { typeof(IEnumerable<ThingDef>), typeof(IEnumerable<SpecialThingFilterDef>) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.SetFromPreset), new[] { typeof(StorageSettingsPreset) }),
            AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.CopyAllowancesFrom), new[] { typeof(ThingFilter) }),
            AccessTools.Method(typeof(StorageSettings), nameof(StorageSettings.CopyFrom), new[] { typeof(StorageSettings) }),
            AccessTools.Method(typeof(StorageSettings), nameof(StorageSettings.SetFromPreset), new[] { typeof(StorageSettingsPreset) })
        ];
        for (int i = 0; i < bulkFilterMethods.Length; i++)
        {
            if (bulkFilterMethods[i] != null)
                harmony.Patch(bulkFilterMethods[i], prefix: batchPrefix, finalizer: batchFinalizer);
        }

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
        WindowLifecycleHub.RegisterAddPostfix("ColonyState.DeferredPrompts", WindowStack_Add_DeferredPrompts_Postfix);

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
        {
            harmony.Patch(
                tradeExec,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TradeDeal_TryExecute_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TradeDeal_TryExecute_HostPostfix)));
        }

        var receiveTraderQuest = AccessTools.Method(typeof(TradeUtility), nameof(TradeUtility.ReceiveQuestFromTrader), new[] { typeof(Pawn), typeof(Pawn) });
        if (receiveTraderQuest != null)
        {
            harmony.Patch(
                receiveTraderQuest,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(TradeUtility_ReceiveQuestFromTrader_Prefix)));
        }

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
        {
            harmony.Patch(
                mechWorkMode,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_SetWorkMode_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_Mutated_Postfix)));
        }

        var mechAssign = AccessTools.Method(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.Assign), new[] { typeof(Pawn) });
        if (mechAssign != null)
        {
            harmony.Patch(
                mechAssign,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_Assign_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(MechanitorControlGroup_Mutated_Postfix)));
        }

        var growthChoices = AccessTools.Method(typeof(ChoiceLetter_GrowthMoment), nameof(ChoiceLetter_GrowthMoment.MakeChoices), new[] { typeof(List<SkillDef>), typeof(Trait) });
        if (growthChoices != null)
        {
            harmony.Patch(
                growthChoices,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GrowthMoment_MakeChoices_Prefix)),
                postfix: new HarmonyMethod(typeof(ColonyStateSync), nameof(GrowthMoment_MakeChoices_HostPostfix)));
        }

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
        // Skip broadcasting CompColorable mutations on unspawned/newly-created things (e.g. ThingMaker.MakeThing ->
        // CompColorable.Initialize -> SetColor during pawn generation), which otherwise floods the peer send queue.
        static bool IsLiveColorableTarget(object? target, object?[]? _) =>
            target is CompColorable { parent: { Destroyed: false } parent } &&
            (parent.Spawned || parent is Apparel { Wearer: { Spawned: true, Destroyed: false } });

        var setColor = AccessTools.Method(typeof(CompColorable), nameof(CompColorable.SetColor), new[] { typeof(Color) });
        if (setColor != null) UniversalActionRelay.Register(setColor, RelayMode.HostAndBroadcast, callGuard: IsLiveColorableTarget);
        var disableColor = AccessTools.Method(typeof(CompColorable), nameof(CompColorable.Disable), Type.EmptyTypes);
        if (disableColor != null) UniversalActionRelay.Register(disableColor, RelayMode.HostAndBroadcast, callGuard: IsLiveColorableTarget);
        var setDesiredColor = AccessTools.PropertySetter(typeof(CompColorable), nameof(CompColorable.DesiredColor));
        if (setDesiredColor != null)
        {
            UniversalActionRelay.Register(
                setDesiredColor,
                RelayMode.HostAndBroadcast,
                callGuard: IsLiveColorableTarget,
                afterRemoteApply: static (target, _) =>
                {
                    if (target is CompColorable colorable && colorable.parent is Apparel apparel)
                        apparel.Wearer?.mindState?.Notify_OutfitChanged();
                });
        }

        UniversalActionRelay.Initialize(harmony);
        UniversalFilterRelay.ApplyAll(harmony);
        UniversalTransferableRelay.ApplyAll(harmony);
        MultiplayerApiShim.ApplyAll(harmony);
        GenericITabCompSync.ApplyAll(harmony);
        UniversalGizmoSliderSync.ApplyAll(harmony);
        UniversalGizmoInteractionObserver.ApplyAll(harmony);
        UniversalPawnTableSync.ApplyAll(harmony);

        // ---- Item 29: Royalty Psycasts, Farskip, Permits & Shuttle Launch (via UniversalActionRelay) ----
        RoyaltyAndAbilityRelaySync.ApplyAll(harmony);

        // ---- R637: Generalized Direct-Control / WASD / Atomic Container / Multi-Peer Possession Funnels ----
        PeerPossessionRegistry.ApplyAll(harmony);
        UniversalDirectMotionRelay.ApplyAll(harmony);
        UniversalDirectCombatAndJobRelay.ApplyAll(harmony);
        UniversalContainerMutationRelay.ApplyAll(harmony);

        // ---- Item 20–22: Soft-Reflection Heavy Mod Compat Bridges (via UniversalActionRelay) ----
        ModCompatRelayBridge.ApplyAll(harmony);
        RemotePromptBridge.ApplyHostIsolationPatches(harmony);
    }

    // ---- Harmony Hooks: Item 7 (T7-07a: explicit target state & revision guard) ----

    private static readonly FieldInfo? PrePauseTimeSpeedField =
        typeof(TickManager).GetField("prePauseTimeSpeed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    internal enum TimeControlDecision : byte
    {
        Applied = 0,
        IdempotentNoOp = 1,
        DuplicateIgnored = 2,
        StaleRevisionRejected = 3,
        UnauthorizedRejected = 4,
        WrongEpochRejected = 5
    }

    /// <summary>
    /// Converts a local pause-toggle intent into an explicit desired <see cref="TimeSpeed"/>
    /// so concurrent Space presses from multiple peers are idempotent instead of flipping state.
    /// </summary>
    internal static TimeSpeed ResolveDesiredSpeedForPauseToggle(
        bool currentlyPaused,
        TimeSpeed prePauseSpeed,
        TimeSpeed currentSpeed)
    {
        if (!currentlyPaused)
            return TimeSpeed.Paused;

        if (prePauseSpeed > TimeSpeed.Paused && prePauseSpeed <= TimeSpeed.Ultrafast)
            return prePauseSpeed;
        if (currentSpeed > TimeSpeed.Paused && currentSpeed <= TimeSpeed.Ultrafast)
            return currentSpeed;
        return TimeSpeed.Normal;
    }

    internal static TimeSpeed ReadPrePauseTimeSpeed(TickManager? tm)
    {
        if (tm != null && PrePauseTimeSpeedField?.GetValue(tm) is TimeSpeed speed &&
            speed > TimeSpeed.Paused && speed <= TimeSpeed.Ultrafast)
        {
            return speed;
        }
        return TimeSpeed.Normal;
    }

    /// <summary>
    /// Tracks observed time-control revisions, request deduplication, and host-local vs remote
    /// collision decisions. Host execution wires into <see cref="EvaluateHostRequest"/>.
    /// </summary>
    internal static class TimeControlGuard
    {
        private const int MaxDedupEntries = 256;
        private static readonly object SyncRoot = new();
        private static long _hostEpoch;
        private static long _hostRevision;
        private static long _clientObservedRevision;
        private static int _clientLastSeq;
        private static TimeSpeed _clientLastRequestedSpeed = TimeSpeed.Normal;
        private static readonly HashSet<(int PeerId, int Sequence)> SeenHostRequests = new();
        private static readonly Queue<(int PeerId, int Sequence)> SeenHostOrder = new();

        public static long HostRevision
        {
            get { lock (SyncRoot) return _hostRevision; }
        }

        public static long ClientObservedRevision
        {
            get { lock (SyncRoot) return _clientObservedRevision; }
        }

        public static int ClientLastSequence
        {
            get { lock (SyncRoot) return _clientLastSeq; }
        }

        public static TimeSpeed ClientLastRequestedSpeed
        {
            get { lock (SyncRoot) return _clientLastRequestedSpeed; }
        }

        public static void Reset()
        {
            lock (SyncRoot)
            {
                _hostEpoch = 0;
                _hostRevision = 0;
                _clientObservedRevision = 0;
                _clientLastSeq = 0;
                _clientLastRequestedSpeed = TimeSpeed.Normal;
                SeenHostRequests.Clear();
                SeenHostOrder.Clear();
            }
        }

        public static void RecordClientOutbound(int sequence, TimeSpeed desiredSpeed)
        {
            lock (SyncRoot)
            {
                _clientLastSeq = sequence;
                _clientLastRequestedSpeed = desiredSpeed;
            }
        }

        public static void ObserveAuthoritativeRevision(long revision)
        {
            if (revision <= 0) return;
            lock (SyncRoot)
            {
                if (revision > _clientObservedRevision)
                    _clientObservedRevision = revision;
            }
        }

        public static long RecordHostLocalInput(long hostEpoch, TimeSpeed newSpeed)
        {
            _ = newSpeed;
            lock (SyncRoot)
            {
                EnsureHostEpochLocked(hostEpoch);
                return ++_hostRevision;
            }
        }

        public static TimeControlDecision EvaluateHostRequest(
            long hostEpoch,
            long requestEpoch,
            int peerId,
            int sequence,
            bool isAuthorized,
            TimeControlAction action,
            TimeSpeed requestedSpeed,
            long? observedRevision,
            bool currentlyPaused,
            TimeSpeed currentSpeed,
            TimeSpeed prePauseSpeed,
            out TimeSpeed resolvedSpeed,
            out long authoritativeRevision)
        {
            resolvedSpeed = currentSpeed;
            lock (SyncRoot)
            {
                if (hostEpoch <= 0 || requestEpoch != hostEpoch)
                {
                    authoritativeRevision = _hostRevision;
                    return TimeControlDecision.WrongEpochRejected;
                }

                EnsureHostEpochLocked(hostEpoch);
                authoritativeRevision = _hostRevision;

                if (!isAuthorized)
                    return TimeControlDecision.UnauthorizedRejected;

                if (sequence <= 0)
                    return TimeControlDecision.DuplicateIgnored;

                var dedupKey = (peerId, sequence);
                if (SeenHostRequests.Contains(dedupKey))
                    return TimeControlDecision.DuplicateIgnored;

                TimeSpeed desired = action == TimeControlAction.TogglePaused
                    ? ResolveDesiredSpeedForPauseToggle(currentlyPaused, prePauseSpeed, currentSpeed)
                    : requestedSpeed;

                if (desired > TimeSpeed.Ultrafast)
                    return TimeControlDecision.UnauthorizedRejected;

                // Record processed key once validated so retries never re-apply.
                RecordSeenLocked(dedupKey);

                if (desired == currentSpeed)
                {
                    resolvedSpeed = currentSpeed;
                    return TimeControlDecision.IdempotentNoOp;
                }

                if (observedRevision.HasValue && observedRevision.Value < _hostRevision)
                {
                    // Host-local or newer remote input already advanced the revision; reject stale overwrite.
                    resolvedSpeed = currentSpeed;
                    return TimeControlDecision.StaleRevisionRejected;
                }

                resolvedSpeed = desired;
                authoritativeRevision = ++_hostRevision;
                return TimeControlDecision.Applied;
            }
        }

        private static void EnsureHostEpochLocked(long hostEpoch)
        {
            if (_hostEpoch == hostEpoch) return;
            _hostEpoch = hostEpoch;
            _hostRevision = 0;
            SeenHostRequests.Clear();
            SeenHostOrder.Clear();
        }

        private static void RecordSeenLocked((int PeerId, int Sequence) key)
        {
            if (!SeenHostRequests.Add(key)) return;
            SeenHostOrder.Enqueue(key);
            while (SeenHostOrder.Count > MaxDedupEntries)
            {
                var evicted = SeenHostOrder.Dequeue();
                SeenHostRequests.Remove(evicted);
            }
        }
    }

    private static bool TickManager_SetCurTimeSpeed_Prefix(TimeSpeed value)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (CoopPresenceManager.IsLocalSpectator) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0) return false;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        TimeControlGuard.RecordClientOutbound(seq, value);
        var msg = new TimeControlPayload(RimCoopSession.HostEpoch, seq, TimeControlAction.SetSpeed, (byte)value);
        RimCoopSession.TrySendToHost(PacketType.TimeControlRequest, ColonyStateProtocol.EncodeTimeControl(msg));
        return false;
    }

    private static void WorldRoutePlanner_ShouldStop_Postfix(WorldRoutePlanner __instance, ref bool __result)
    {
        if (!__result || !MirrorWorldBootstrap.IsCurrentGameMirror || __instance == null)
            return;
        if (__instance.Active && WorldRendererUtility.WorldSelected)
            __result = false;
    }

    private static bool TickManager_TogglePaused_Prefix(TickManager __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (CoopPresenceManager.IsLocalSpectator) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0) return false;

        TimeSpeed desired = __instance != null
            ? ResolveDesiredSpeedForPauseToggle(__instance.Paused, ReadPrePauseTimeSpeed(__instance), __instance.CurTimeSpeed)
            : TimeSpeed.Paused;

        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        TimeControlGuard.RecordClientOutbound(seq, desired);
        var msg = new TimeControlPayload(RimCoopSession.HostEpoch, seq, TimeControlAction.SetSpeed, (byte)desired);
        RimCoopSession.TrySendToHost(PacketType.TimeControlRequest, ColonyStateProtocol.EncodeTimeControl(msg));
        return false;
    }

    // ---- Harmony Hooks: Item 8 (Worktable Bills) ----

    internal static bool IsBabyFoodAllowedChange(object? target, object?[]? args)
    {
        if (target is not Pawn_FoodRestrictionTracker fr ||
            args == null || args.Length < 2 ||
            args[0] is not ThingDef food ||
            args[1] is not bool allowed)
        {
            return false;
        }
        return fr.BabyFoodAllowed(food) != allowed;
    }

    private static void StorageSettingsBatch_Prefix()
    {
        _storageSettingsSuppressDepth++;
    }

    private static Exception? StorageSettingsBatch_Finalizer(Exception? __exception)
    {
        _storageSettingsSuppressDepth = Math.Max(0, _storageSettingsSuppressDepth - 1);
        if (_storageSettingsSuppressDepth == 0 && _deferredStorageSettings is { Count: > 0 } deferred)
        {
            // Snapshot and clear before emitting so any nested emission cannot re-loop.
            var batch = new StorageSettings[deferred.Count];
            deferred.CopyTo(batch);
            deferred.Clear();
            if (__exception == null)
            {
                for (int i = 0; i < batch.Length; i++)
                    FlushStorageSettingsChange(batch[i]);
            }
        }
        return __exception;
    }

    internal static IStoreSettingsParent? ResolveStorageSettingsOwner(StorageSettings? settings)
    {
        if (settings == null) return null;
        if (settings.owner != null) return settings.owner;
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Current.Root_Play?.uiRoot is not UIRoot_Play)
            return null;
        // #179-U2: Storage Frame & auto-rebuilt Blueprint_Storage construct StorageSettings with owner == null.
        if (Find.Selector?.SingleSelectedThing is IStoreSettingsParent selParent &&
            ReferenceEquals(selParent.GetStoreSettings(), settings))
        {
            return selParent;
        }
        return null;
    }

    private static Building_TurretGun? FindOwningTurretForGun(Thing gun)
    {
        if (Current.ProgramState == ProgramState.Playing && Current.Root_Play?.uiRoot is UIRoot_Play &&
            Find.Selector?.SingleSelectedThing is Building_TurretGun selTurret && ReferenceEquals(selTurret.gun, gun))
            return selTurret;

        var maps = Current.Game?.Maps;
        if (maps == null) return null;
        for (int m = 0; m < maps.Count; m++)
        {
            var buildings = maps[m]?.listerThings?.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            if (buildings == null) continue;
            for (int i = 0; i < buildings.Count; i++)
            {
                if (buildings[i] is Building_TurretGun tg && ReferenceEquals(tg.gun, gun))
                    return tg;
            }
        }
        return null;
    }

    private static void Xenogerm_SetTargetPawn_Prefix(Xenogerm __instance, Pawn __0)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null || __0 == null) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror || CanBroadcastFromHost)
            _activeXenogermConfirm = (__instance, __0);
    }

    private static Exception? Xenogerm_SetTargetPawn_Finalizer(Exception? __exception)
    {
        _activeXenogermConfirm = null;
        return __exception;
    }

    private static void WindowStack_Add_DeferredPrompts_Postfix(Window __0)
    {
        if (__0 == null || MirrorSyncRuntime.IsApplyingRemote) return;

        if (_activeXenogermConfirm is { } xenoConfirm && __0 is Dialog_MessageBox xenoBox)
        {
            var xeno = xenoConfirm.Xenogerm;
            var target = xenoConfirm.Target;
            Action confirm = () => ExecuteXenogermImplantOrder(xeno, target);
            xenoBox.buttonAAction = confirm;
            if (xenoBox.acceptAction != null)
                xenoBox.acceptAction = confirm;
            return;
        }

        var visitorPawn = _activeVisitorTabPawn;
        if (visitorPawn?.guest == null) return;

        if (__0 is FloatMenu menu && FloatMenuOptionsField?.GetValue(menu) is List<FloatMenuOption> opts)
        {
            for (int i = 0; i < opts.Count; i++)
            {
                var opt = opts[i];
                if (opt == null || opt.Disabled || opt.action == null) continue;
                var orig = opt.action;
                opt.action = () =>
                {
                    var beforeIdeoObj = visitorPawn.guest?.ideoForConversion;
                    int beforeIdeo = beforeIdeoObj?.id ?? -1;
                    orig();
                    if (visitorPawn.guest != null && (visitorPawn.guest.ideoForConversion?.id ?? -1) != beforeIdeo)
                    {
                        if (!TrySyncGuestTrackerOrRollback(visitorPawn.guest, beforeXml: null))
                            visitorPawn.guest.ideoForConversion = beforeIdeoObj;
                    }
                };
            }
        }
        else if (__0 is Dialog_MessageBox msgBox && msgBox.buttonBAction != null)
        {
            var origCancel = msgBox.buttonBAction;
            msgBox.buttonBAction = () =>
            {
                var beforeModeObj = visitorPawn.guest?.slaveInteractionMode;
                string? beforeMode = beforeModeObj?.defName;
                origCancel();
                if (visitorPawn.guest != null &&
                    !string.Equals(visitorPawn.guest.slaveInteractionMode?.defName, beforeMode, StringComparison.Ordinal))
                {
                    if (!TrySyncGuestTrackerOrRollback(visitorPawn.guest, beforeXml: null))
                        visitorPawn.guest.slaveInteractionMode = beforeModeObj;
                }
            };
        }
    }

    internal static bool IsLocalOnlyChoiceLetterOption(DiaOption? opt)
    {
        if (opt == null) return false;
        if (opt.action == null) return true;

        var method = opt.action.Method;
        if (method == null) return false;
        if (GenSceneGoToMainMenuMethod != null && method == GenSceneGoToMainMenuMethod)
            return true;
        if (BabyBirthRenameMethod != null && method == BabyBirthRenameMethod)
            return true;

        var dt = method.DeclaringType;
        if (dt != null)
        {
            if (UniversalIntentPatches.IsTypeOrNestedIn(dt, typeof(ChoiceLetter_EntityDiscovered)) ||
                UniversalIntentPatches.IsTypeOrNestedIn(dt, typeof(DeathLetter)))
            {
                return true;
            }
            if (dt.DeclaringType == typeof(ChoiceLetter))
                return true;
        }

        return UniversalIntentPatches.IsPureLocalCommandAction(opt.action);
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
        if (__0 is Dialog_GrowthMomentChoices growthDlg &&
            DialogGrowthMomentLetterField?.GetValue(growthDlg) is ChoiceLetter_GrowthMoment growthLetter)
        {
            TrackOpenChoiceLetterWindow(growthLetter.ID, growthDlg);
            return;
        }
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
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ColonyStateSync.Registration.Catch2", ex);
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
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ColonyStateSync.Registration.Catch3", ex);
            return 0;
        }
        if (choices == null) return 0;

        int wrappedCount = 0;
        int idx = 0;
        var winRef = ownerWindow != null ? new System.WeakReference<Window>(ownerWindow) : null;
        foreach (var opt in choices)
        {
            int capturedIdx = idx++;
            if (opt == null || opt.disabled || opt.hyperlink.def != null || IsLocalOnlyChoiceLetterOption(opt)) continue;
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
        public readonly string BeforeXml;
        public BillTabBeforeState(IBillGiver? giver, ulong hash, string beforeXml = "")
        {
            Giver = giver;
            Hash = hash;
            BeforeXml = beforeXml ?? string.Empty;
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
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ColonyStateSync.Registration.Catch1", ex); }
            if (!ws.EverWork)
                return false;
        }
        try
        {
            if (priority != 0 && pawn.WorkTypeIsDisabled(workType))
                return false;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "ColonyStateSync.Registration.Catch4", ex);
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

    internal static IBillGiver? ResolveBillsTabGiver(InspectTabBase? tab)
    {
        if (tab is ITab_Bills billsTab)
            return ITabBillsSelTableProp?.GetValue(billsTab) as IBillGiver ?? Find.Selector?.SingleSelectedThing as IBillGiver;
        return Find.Selector?.SingleSelectedThing as IBillGiver;
    }

    internal static BillDropdownTarget? SetActiveBillDropdownGiver(IBillGiver? giver)
    {
        var prev = _activeBillDropdownTarget;
        if (giver is Thing { Spawned: true, Map: not null } giverThing && giver.BillStack != null)
            _activeBillDropdownTarget = new BillDropdownTarget(giverThing.Map.uniqueID, giverThing.thingIDNumber);
        else
            _activeBillDropdownTarget = null;
        return prev;
    }

    internal static void RestoreActiveBillDropdownTarget(BillDropdownTarget? prev) =>
        _activeBillDropdownTarget = prev;

    internal static BillDropdownTarget? TryGetMenuBillDropdownTarget(FloatMenu? menu)
    {
        var opts = DropdownOptionCapture.Options(menu);
        if (opts == null) return null;
        for (int i = 0; i < opts.Count; i++)
        {
            if (BillDropdownTargetsByOption.TryGet(opts[i], out var found))
                return found;
        }
        return null;
    }

    internal static void TagBillDropdownMenu(FloatMenu? menu, BillDropdownTarget? explicitTarget = null)
    {
        var target = explicitTarget ?? _activeBillDropdownTarget;
        if (menu == null || target == null) return;
        BillDropdownTargetsByOption.Tag(menu, target);
    }

    private static void WindowStack_Add_BillDropdown_Postfix(Window __0)
    {
        if (__0 is FloatMenu menu && _activeBillDropdownTarget != null)
            BillDropdownTargetsByOption.Tag(menu, _activeBillDropdownTarget);
    }

    internal static object? BeginBillDropdownOptionCapture(FloatMenuOption? option)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || option == null || option.Disabled)
            return null;
        if (!BillDropdownTargetsByOption.TryGet(option, out var target))
            return null;

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = CanBroadcastFromHost;
        if (!isClient && !isHost && UniversalConfigDialogRelay.TestEmitOverride == null)
            return null;

        var map = FindMap(target.MapId);
        if (map == null || FindThingOnMap(map, target.GiverThingId) is not IBillGiver giver || giver.BillStack == null)
            return null;

        string beforeXml = string.Empty;
        if (isClient || (UniversalConfigDialogRelay.TestEmitOverride != null && !isHost))
            ThingScribeSerializer.TrySerializeExposable(giver.BillStack, out beforeXml);

        var prevTarget = _activeBillDropdownTarget;
        _activeBillDropdownTarget = target;
        return new BillDropdownCaptureState(
            new BillTabBeforeState(giver, ComputeBillStackSignature(giver.BillStack), beforeXml),
            prevTarget);
    }

    internal static void EndBillDropdownOptionCapture(object? stateObj)
    {
        if (stateObj is not BillDropdownCaptureState captured)
            return;
        _activeBillDropdownTarget = captured.PreviousActiveTarget;
        EndBillsTabCapture(captured.Before);
    }

    private sealed record BillDropdownCaptureState(
        BillTabBeforeState Before,
        BillDropdownTarget? PreviousActiveTarget);

    internal readonly record struct BillDialogGuiScopeState(
        BillDropdownTarget? PrevTarget,
        bool HasCapture,
        BillTabBeforeState BeforeState);

    internal static BillDialogGuiScopeState BeginBillWindowGuiScope(Window? window)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || window == null)
            return new BillDialogGuiScopeState(_activeBillDropdownTarget, false, default);

        if (window is FloatMenu fm)
        {
            var menuTarget = TryGetMenuBillDropdownTarget(fm);
            if (menuTarget != null)
            {
                var prevMenuTarget = _activeBillDropdownTarget;
                _activeBillDropdownTarget = menuTarget;
                return new BillDialogGuiScopeState(prevMenuTarget, false, default);
            }
            return new BillDialogGuiScopeState(_activeBillDropdownTarget, false, default);
        }

        if (window is not Dialog_BillConfig billDlg)
            return new BillDialogGuiScopeState(_activeBillDropdownTarget, false, default);

        var bill = DialogBillConfigBillField?.GetValue(billDlg) as Bill;
        var giver = bill?.billStack?.billGiver;
        var prev = SetActiveBillDropdownGiver(giver);

        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        bool isHost = CanBroadcastFromHost;
        var ev = Event.current;
        if ((isClient || isHost) &&
            giver?.BillStack != null &&
            ev != null &&
            (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp ||
             ev.type == EventType.KeyDown || ev.type == EventType.KeyUp || ev.type == EventType.Used))
        {
            string beforeXml = string.Empty;
            if (isClient)
                ThingScribeSerializer.TrySerializeExposable(giver.BillStack, out beforeXml);
            var before = new BillTabBeforeState(giver, ComputeBillStackSignature(giver.BillStack), beforeXml);
            return new BillDialogGuiScopeState(prev, true, before);
        }

        return new BillDialogGuiScopeState(prev, false, default);
    }

    internal static void EndBillWindowGuiScope(in BillDialogGuiScopeState scope)
    {
        _activeBillDropdownTarget = scope.PrevTarget;
        if (scope.HasCapture)
            EndBillsTabCapture(scope.BeforeState);
    }

    internal static bool TryBeginBillsTabCapture(InspectTabBase tab, out BillTabBeforeState state)
    {
        state = default;
        if (MirrorSyncRuntime.IsApplyingRemote) return false;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return false;
        var ev = Event.current;
        if (ev == null || (ev.type != EventType.MouseDown && ev.type != EventType.MouseUp && ev.type != EventType.KeyDown && ev.type != EventType.KeyUp && ev.type != EventType.Used))
            return false;
        IBillGiver? giver = ResolveBillsTabGiver(tab);
        if (giver?.BillStack == null)
            return false;
        string beforeXml = string.Empty;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
            ThingScribeSerializer.TrySerializeExposable(giver.BillStack, out beforeXml);
        state = new BillTabBeforeState(giver, ComputeBillStackSignature(giver.BillStack), beforeXml);
        return true;
    }

    internal static void EndBillsTabCapture(BillTabBeforeState state)
    {
        if (state.Giver?.BillStack == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        ulong after = ComputeBillStackSignature(state.Giver.BillStack);
        if (after != state.Hash)
        {
            TrySyncBillStackOrRollback(state.Giver.BillStack, state.BeforeXml);
        }
    }

    private static readonly FieldInfo? BillProductionStoreGroupField =
        typeof(Bill_Production).GetField("storeGroup", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BillProductionIncludeGroupField =
        typeof(Bill_Production).GetField("includeGroup", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BillProductionCustomNameField =
        typeof(Bill_Production).GetField("playerCustomName", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static ulong ComputeBillStackSignature(BillStack stack)
    {
        ulong h = SyncHash.OffsetBasis;
        static void Mix(ref ulong hash, ulong v) => SyncHash.Mix(ref hash, v);

        Mix(ref h, (ulong)stack.Count);
        for (int i = 0; i < stack.Count; i++)
        {
            var b = stack[i];
            if (b == null) continue;
            Mix(ref h, (ulong)(uint)RuntimeHelpers.GetHashCode(b));
            SyncHash.MixStringChars(ref h, b.recipe?.defName);
            Mix(ref h, b.suspended ? 1UL : 0UL);
            Mix(ref h, b.deleted ? 2UL : 0UL);
            Mix(ref h, (ulong)(uint)b.allowedSkillRange.min);
            Mix(ref h, (ulong)(uint)b.allowedSkillRange.max);
            Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(b.ingredientSearchRadius));
            Mix(ref h, (ulong)(uint)(b.PawnRestriction?.thingIDNumber ?? -1));
            Mix(ref h, (b.SlavesOnly ? 64UL : 0UL) | (b.MechsOnly ? 128UL : 0UL) | (b.NonMechsOnly ? 256UL : 0UL));
            if (b.ingredientFilter is { } filter)
            {
                Mix(ref h, (ulong)(uint)filter.AllowedDefCount);
                var fHp = filter.AllowedHitPointsPercents;
                Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(fHp.min));
                Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(fHp.max));
                var fQual = filter.AllowedQualityLevels;
                Mix(ref h, (ulong)(uint)fQual.min);
                Mix(ref h, (ulong)(uint)fQual.max);
                ulong xorDefs = 0;
                ulong sumDefs = 0;
                foreach (var td in filter.AllowedThingDefs)
                {
                    if (td == null) continue;
                    ulong sh = td.shortHash != 0 ? td.shortHash : SyncPerfTuning.ComputeFnv1a64(td.defName ?? string.Empty);
                    xorDefs ^= sh;
                    sumDefs = unchecked(sumDefs + sh * 1099511628211UL);
                }
                Mix(ref h, xorDefs);
                Mix(ref h, sumDefs);
            }
            if (b is Bill_Production bp)
            {
                Mix(ref h, bp.paused ? 4UL : 0UL);
                Mix(ref h, (ulong)(uint)bp.repeatCount);
                Mix(ref h, (ulong)(uint)bp.targetCount);
                Mix(ref h, bp.pauseWhenSatisfied ? 8UL : 0UL);
                Mix(ref h, (ulong)(uint)bp.unpauseWhenYouHave);
                Mix(ref h, bp.includeEquipped ? 16UL : 0UL);
                Mix(ref h, bp.includeTainted ? 32UL : 0UL);
                Mix(ref h, bp.limitToAllowedStuff ? 512UL : 0UL);
                Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(bp.hpRange.min));
                Mix(ref h, (ulong)(uint)BitConverter.SingleToInt32Bits(bp.hpRange.max));
                Mix(ref h, (ulong)(uint)bp.qualityRange.min);
                Mix(ref h, (ulong)(uint)bp.qualityRange.max);
                SyncHash.MixStringChars(ref h, bp.repeatMode?.defName);
                SyncHash.MixStringChars(ref h, bp.GetStoreMode()?.defName);
                SyncHash.MixStringChars(ref h, ResolveSlotGroupUniqueId(BillProductionStoreGroupField?.GetValue(bp)));
                SyncHash.MixStringChars(ref h, ResolveSlotGroupUniqueId(BillProductionIncludeGroupField?.GetValue(bp)));
                SyncHash.MixStringChars(ref h, BillProductionCustomNameField?.GetValue(bp) as string);
            }
            else if (b is Bill_Medical bm)
            {
                Mix(ref h, (ulong)(uint)(bm.Part?.Index ?? -1));
                Mix(ref h, (ulong)(uint)(bm.xenogerm?.thingIDNumber ?? -1));
            }
        }
        return h;

        static string? ResolveSlotGroupUniqueId(object? slotGroupObj)
        {
            if (slotGroupObj == null)
                return null;
            if (slotGroupObj is ILoadReferenceable directLr)
                return directLr.GetUniqueLoadID();
            if (slotGroupObj is SlotGroup sg && sg.parent is ILoadReferenceable parentLr)
                return parentLr.GetUniqueLoadID();
            return slotGroupObj.ToString();
        }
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

    private static bool DiaOption_Activate_Prefix(DiaOption __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance?.dialog is not Dialog_NodeTree dlg) return true;
        if (!ChoiceLetterDialogs.TryGetValue(dlg, out var letterIdBox)) return true;
        if (__instance.hyperlink.def != null || __instance.disabled || IsLocalOnlyChoiceLetterOption(__instance)) return true;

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

    internal enum TradeClientPrecheckOutcome
    {
        Proceed,
        EmptyAccept,
        CannotAfford
    }

    internal static TradeClientPrecheckOutcome EvaluateClientTradePreconditions(
        IReadOnlyList<Tradeable>? rows,
        Tradeable? currency,
        bool giftMode)
    {
        bool anySelected = false;
        if (rows != null)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row == null || row.CountToTransfer == 0 || (row.IsCurrency && !giftMode))
                    continue;
                anySelected = true;
                break;
            }
        }
        if (!anySelected)
            return TradeClientPrecheckOutcome.EmptyAccept;
        if (!giftMode && currency != null && currency.CountPostDealFor(Transactor.Colony) < 0)
            return TradeClientPrecheckOutcome.CannotAfford;
        return TradeClientPrecheckOutcome.Proceed;
    }

    private static bool TradeDeal_TryExecute_Prefix(TradeDeal __instance, ref bool actuallyTraded, ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        actuallyTraded = false;
        __result = false;
        if (_pendingTrade != null) return false;
        if (CoopPresenceManager.IsLocalSpectator) return false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0 || __instance == null || TradeSession.trader == null)
            return false;

        var currency = TradeSession.giftMode ? null : __instance.CurrencyTradeable;
        var precheck = EvaluateClientTradePreconditions(__instance.AllTradeables, currency, TradeSession.giftMode);
        if (precheck == TradeClientPrecheckOutcome.EmptyAccept)
        {
            actuallyTraded = false;
            __result = true;
            return false;
        }
        if (precheck == TradeClientPrecheckOutcome.CannotAfford)
        {
            Find.WindowStack?.WindowOfType<Dialog_Trade>()?.FlashSilver();
            if (LanguageDatabase.activeLanguage != null)
                Messages.Message("MessageColonyCannotAfford".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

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
            TradeFeedback("RimCoop_TradeRejected");
            return false;
        }
        int seq = UniversalIntentRouter.Shared.NextClientSequence();
        var req = new TradeExecutePayload(RimCoopSession.HostEpoch, mapId, seq, traderKind, traderId,
            TradeSession.playerNegotiator?.thingIDNumber ?? -1, TradeSession.giftMode, items,
            currency?.CountToTransferToSource ?? 0, Math.Max(0, -(currency?.CountPostDealFor(Transactor.Trader) ?? 0)));
        if (!RimCoopSession.TrySendToHost(PacketType.TradeExecuteRequest, ColonyStateProtocol.EncodeTradeExecute(req)))
        {
            TradeFeedback("RimCoop_SendFailed");
            return false;
        }
        _pendingTrade = new PendingTrade(seq, __instance, FindActiveTradeWindow());
        TradeFeedback("RimCoop_TradeWaiting");
        return false;
    }

    private static bool FlickUtility_UpdateFlickDesignation_Prefix(Thing t)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || !MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        if (t?.Map == null || t.TryGetComp<CompFlickable>() is not { } comp || CompFlickableWantSwitchOnField == null)
            return false;
        bool desired = CompFlickableWantSwitchOnField.GetValue(comp) is true;
        bool hasFlickDes = t.Map.designationManager?.DesignationOn(t, DesignationDefOf.Flick) != null;
        bool restored = comp.SwitchIsOn != hasFlickDes;
        CompFlickableWantSwitchOnField.SetValue(comp, restored);
        SendClientStateAction(
            t.Map.uniqueID,
            ColonyStateActionKind.PawnMedicalCareUpdate,
            t.thingIDNumber,
            desired ? 1 : 0,
            "flickWantSwitchOn");
        return false;
    }

    private static bool MechanitorControlGroup_SetWorkMode_Prefix(
        MechanitorControlGroup __instance,
        MechWorkModeDef workMode,
        GlobalTargetInfo target)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var pawn = __instance?.Tracker?.Pawn;
        int idx = __instance != null && pawn?.mechanitor?.controlGroups != null
            ? pawn.mechanitor.controlGroups.IndexOf(__instance)
            : -1;
        if (pawn == null || idx < 0 || workMode == null) return false;
        ExecuteMechanitorControlGroupOnHost(pawn, idx, workMode, target, mech: null);
        return false;
    }

    private static bool MechanitorControlGroup_Assign_Prefix(
        MechanitorControlGroup __instance,
        Pawn pawn)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        var mechanitor = __instance?.Tracker?.Pawn;
        int idx = __instance != null && mechanitor?.mechanitor?.controlGroups != null
            ? mechanitor.mechanitor.controlGroups.IndexOf(__instance)
            : -1;
        if (mechanitor == null || idx < 0 || pawn == null) return false;
        ExecuteMechanitorControlGroupOnHost(mechanitor, idx, workMode: null, GlobalTargetInfo.Invalid, mech: pawn);
        return false;
    }

    private static bool GrowthMoment_MakeChoices_Prefix(ChoiceLetter_GrowthMoment __instance, List<SkillDef> skills, Trait trait)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance == null) return false;
        string skillCsv = skills == null ? string.Empty : string.Join(",", skills.Where(s => s != null).Select(s => s.defName));
        string traitSpec = EncodeGrowthMomentTrait(trait);
        SendClientStateAction(-1, ColonyStateActionKind.GrowthMomentChoices, __instance.ID, 0, skillCsv, traitSpec);
        return false;
    }

    internal static bool TryBeginEntityTabCapture(out (CompHoldingPlatformTarget? Comp, int Packed, bool IsClient) state)
    {
        state = default;
        if (MirrorSyncRuntime.IsApplyingRemote) return false;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return false;
        var comp = GetSelectedHoldingPlatformTarget();
        if (comp == null) return false;
        state = (comp, ((int)comp.containmentMode & 0xFF) | (comp.extractBioferrite ? 0x100 : 0), isClient);
        return true;
    }

    internal static void EndEntityTabCapture((CompHoldingPlatformTarget? Comp, int Packed, bool IsClient) state)
    {
        if (state.Comp?.parent?.MapHeld == null || MirrorSyncRuntime.IsApplyingRemote) return;
        if (state.IsClient && !MirrorWorldBootstrap.IsCurrentGameMirror) return;
        if (!state.IsClient && !CanBroadcastFromHost) return;
        int after = ((int)state.Comp.containmentMode & 0xFF) | (state.Comp.extractBioferrite ? 0x100 : 0);
        if (after != state.Packed)
        {
            if (state.IsClient && CoopPresenceManager.IsLocalSpectator)
            {
                RestoreHoldingPlatformPackedState(state.Comp, state.Packed);
                return;
            }
            bool sent = EmitStateAction(
                state.IsClient,
                state.Comp.parent.MapHeld.uniqueID,
                ColonyStateActionKind.HoldingPlatformSettings,
                state.Comp.parent.thingIDNumber,
                after,
                string.Empty);
            if (state.IsClient && !sent)
            {
                RestoreHoldingPlatformPackedState(state.Comp, state.Packed);
                NotifyClientSendFailed();
            }
        }
    }

    internal static void RestoreHoldingPlatformPackedState(CompHoldingPlatformTarget comp, int packed)
    {
        comp.containmentMode = (EntityContainmentMode)(packed & 0xFF);
        comp.extractBioferrite = (packed & 0x100) != 0;
    }

    internal static void RestorePlaySettingsFlags(PlaySettings ps, int packed)
    {
        ps.autoHomeArea = (packed & 1) != 0;
        ps.autoRebuild = (packed & 2) != 0;
        if ((packed & 8) != 0)
            ApplyUseWorkPriorities(ps, (packed & 4) != 0);
    }

    internal static void NotifyClientSendFailed()
    {
        if (CoopPresenceManager.IsLocalSpectator || LanguageDatabase.activeLanguage == null)
            return;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
            Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
    }

    internal static bool TrySyncGuestTrackerOrRollback(Pawn_GuestTracker? tracker, string? beforeXml)
    {
        if (MirrorSyncRuntime.IsApplyingRemote || tracker == null) return true;
        var pawn = GuestTrackerPawnField?.GetValue(tracker) as Pawn;
        if (pawn == null) return false;
        int mapId = pawn.MapHeld?.uniqueID ?? -1;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (CoopPresenceManager.IsLocalSpectator)
            {
                if (!string.IsNullOrEmpty(beforeXml))
                    ThingScribeSerializer.TryRefreshExposableInPlace(tracker, beforeXml, pawn.MapHeld);
                return false;
            }
            bool sent = ThingScribeSerializer.TrySerializeExposable(tracker, out string xml) &&
                        EmitStateAction(true, mapId, ColonyStateActionKind.GuestTrackerScribe, pawn.thingIDNumber, 0, string.Empty, xml);
            if (!sent)
            {
                if (!string.IsNullOrEmpty(beforeXml))
                    ThingScribeSerializer.TryRefreshExposableInPlace(tracker, beforeXml, pawn.MapHeld);
                NotifyClientSendFailed();
                return false;
            }
            return true;
        }
        if (CanBroadcastFromHost && ThingScribeSerializer.TrySerializeExposable(tracker, out string hostXml))
        {
            EmitStateAction(false, mapId, ColonyStateActionKind.GuestTrackerScribe, pawn.thingIDNumber, 0, string.Empty, hostXml);
        }
        return true;
    }

    internal static bool TrySyncBillStackOrRollback(BillStack? stack, string? beforeXml)
    {
        if (_suppressBillStackMutation || MirrorSyncRuntime.IsApplyingRemote || stack?.billGiver is not Thing giverThing || !giverThing.Spawned || giverThing.Map == null)
            return true;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (MirrorPartialStateGuard.TryBlockAndRollbackClientBillStackEdit(giverThing, stack))
                return false;
            if (CoopPresenceManager.IsLocalSpectator)
            {
                RollbackBillStackFromXml(stack, beforeXml, giverThing.Map);
                return false;
            }
            bool sent = ThingScribeSerializer.TrySerializeExposable(stack, out string xml) &&
                        EmitStateAction(true, giverThing.Map.uniqueID, ColonyStateActionKind.BillStackScribe, giverThing.thingIDNumber, 0, string.Empty, xml);
            if (!sent)
            {
                RollbackBillStackFromXml(stack, beforeXml, giverThing.Map);
                NotifyClientSendFailed();
                return false;
            }
            MirrorSyncRuntime.ClientApplier.SuppressInspectRefresh(giverThing.thingIDNumber, 1500);
            return true;
        }
        BillStack_Mutated_Postfix(stack);
        return true;
    }

    private static void RollbackBillStackFromXml(BillStack stack, string? beforeXml, Map? map)
    {
        if (string.IsNullOrEmpty(beforeXml)) return;
        bool prevSuppress = _suppressBillStackMutation;
        _suppressBillStackMutation = true;
        try
        {
            ThingScribeSerializer.TryRefreshExposableInPlace(stack, beforeXml, map);
        }
        finally
        {
            _suppressBillStackMutation = prevSuppress;
        }
    }

    private static void MedicalCareSelectButton_GenerateMenu_Postfix(
        Pawn p,
        ref IEnumerable<Widgets.DropdownMenuElement<MedicalCareCategory>> __result)
    {
        if (__result == null || p?.playerSettings == null) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        __result = WrapMedicalCareMenuElements(p, __result);
    }

    private static IEnumerable<Widgets.DropdownMenuElement<MedicalCareCategory>> WrapMedicalCareMenuElements(
        Pawn p,
        IEnumerable<Widgets.DropdownMenuElement<MedicalCareCategory>> source)
    {
        foreach (var elem in source)
        {
            if (elem.option?.action != null)
            {
                var origAction = elem.option.action;
                elem.option.action = () =>
                {
                    var before = p.playerSettings?.medCare;
                    origAction();
                    if (p.playerSettings != null && before != p.playerSettings.medCare)
                    {
                        if (MirrorWorldBootstrap.IsCurrentGameMirror && CoopPresenceManager.IsLocalSpectator)
                        {
                            if (before.HasValue) p.playerSettings.medCare = before.Value;
                            return;
                        }
                        EmitPawnMedicalCareChange(p, p.playerSettings.medCare);
                    }
                };
            }
            yield return elem;
        }
    }

    private readonly struct OverviewTabCareState(MedicalCareCategory medCare, bool selfTend)
    {
        public MedicalCareCategory MedCare { get; } = medCare;
        public bool SelfTend { get; } = selfTend;
    }

    private static void HealthCardUtility_DrawOverviewTab_Prefix(Pawn pawn, out OverviewTabCareState __state)
    {
        if (pawn?.playerSettings != null)
            __state = new OverviewTabCareState(pawn.playerSettings.medCare, pawn.playerSettings.selfTend);
        else
            __state = default;
    }

    private static void HealthCardUtility_DrawOverviewTab_Postfix(Pawn pawn, OverviewTabCareState __state)
    {
        ApplyOverviewTabCarePostfix(
            pawn,
            __state.MedCare,
            __state.SelfTend,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            CanBroadcastFromHost);
    }

    private static void HostilityResponse_GenerateMenu_Postfix(
        Pawn p,
        ref IEnumerable<Widgets.DropdownMenuElement<HostilityResponseMode>> __result)
    {
        if (__result == null || p?.playerSettings == null) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return;
        __result = WrapHostilityResponseMenuElements(p, __result);
    }

    private static IEnumerable<Widgets.DropdownMenuElement<HostilityResponseMode>> WrapHostilityResponseMenuElements(
        Pawn p,
        IEnumerable<Widgets.DropdownMenuElement<HostilityResponseMode>> source)
    {
        foreach (var elem in source)
        {
            if (elem.option?.action != null)
            {
                var origAction = elem.option.action;
                elem.option.action = () =>
                {
                    var before = p.playerSettings?.hostilityResponse;
                    origAction();
                    if (p.playerSettings != null && before != p.playerSettings.hostilityResponse)
                    {
                        if (MirrorWorldBootstrap.IsCurrentGameMirror && CoopPresenceManager.IsLocalSpectator)
                        {
                            if (before.HasValue) p.playerSettings.hostilityResponse = before.Value;
                            return;
                        }
                        EmitPawnHostilityResponseChange(p, p.playerSettings.hostilityResponse);
                    }
                };
            }
            yield return elem;
        }
    }

    private static void PlaySettings_DoMapControls_Prefix(PlaySettings __instance, out int __state)
    {
        __state = __instance == null ? -1 : PackPlaySettingsFlags(__instance);
    }

    private static void PlaySettings_DoMapControls_Postfix(PlaySettings __instance, WidgetRow? row, int __state)
    {
        if (row != null && UI.RimCoopMod.Settings.ShowPlaySettingsToggle &&
            (RimCoopSession.IsHost || RimCoopSession.IsMirrorClient))
        {
            bool showCoopVisuals = UI.RimCoopMod.Settings.ShowRemoteCursors;
            bool before = showCoopVisuals;
            row.ToggleableIcon(
                ref showCoopVisuals,
                TexButton.Reveal,
                "RimCoop_PlaySettingsToggleCursorsTip".Translate(),
                SoundDefOf.Mouseover_ButtonToggle);
            if (showCoopVisuals != before)
            {
                UI.RimCoopMod.Settings.ShowRemoteCursors = showCoopVisuals;
                UI.RimCoopMod.Settings.EnableMapPing = showCoopVisuals;
                UI.RimCoopMod.ApplyUiSettings();
                UI.RimCoopMod.Settings.Write();
            }
        }

        if (__instance == null || __state < 0 || MirrorSyncRuntime.IsApplyingRemote) return;
        int after = PackPlaySettingsFlags(__instance);
        if (after == __state) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;
        if (isClient && CoopPresenceManager.IsLocalSpectator)
        {
            RestorePlaySettingsFlags(__instance, __state);
            return;
        }
        bool sent = EmitStateAction(isClient, -1, ColonyStateActionKind.PlaySettingsToggleSync, 0, after, string.Empty);
        if (isClient && !sent)
        {
            RestorePlaySettingsFlags(__instance, __state);
            NotifyClientSendFailed();
        }
    }

    private static void MainTabWindowWork_ManualPriorities_Prefix(out int __state)
    {
        var ps = Current.Game?.playSettings;
        __state = ps == null ? -1 : PackPlaySettingsFlags(ps);
    }

    private static void MainTabWindowWork_ManualPriorities_Postfix(int __state)
    {
        var ps = Current.Game?.playSettings;
        if (ps == null || __state < 0 || MirrorSyncRuntime.IsApplyingRemote) return;
        int after = PackPlaySettingsFlags(ps);
        if (after == __state) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;
        if (isClient && CoopPresenceManager.IsLocalSpectator)
        {
            RestorePlaySettingsFlags(ps, __state);
            return;
        }
        bool sent = EmitStateAction(isClient, -1, ColonyStateActionKind.PlaySettingsToggleSync, 0, after, string.Empty);
        if (isClient && !sent)
        {
            RestorePlaySettingsFlags(ps, __state);
            NotifyClientSendFailed();
        }
    }

    internal readonly struct VisitorTabBeforeState
    {
        public Pawn? Pawn { get; }
        public MedicalCareCategory MedCare { get; }
        public SlaveInteractionModeDef? SlaveModeDef { get; }
        public string? SlaveModeDefName { get; }
        public Ideo? ConversionIdeo { get; }
        public int ConversionIdeoId { get; }
        public ulong BillStackSig { get; }
        public string GuestBeforeXml { get; }
        public string BillBeforeXml { get; }
        public bool HasObjectRefs { get; }

        public VisitorTabBeforeState(
            Pawn? pawn,
            MedicalCareCategory medCare,
            string? slaveModeDefName,
            int conversionIdeoId,
            ulong billStackSig)
        {
            Pawn = pawn;
            MedCare = medCare;
            SlaveModeDefName = slaveModeDefName;
            ConversionIdeoId = conversionIdeoId;
            BillStackSig = billStackSig;
            GuestBeforeXml = string.Empty;
            BillBeforeXml = string.Empty;
            HasObjectRefs = false;
        }

        public VisitorTabBeforeState(
            Pawn? pawn,
            MedicalCareCategory medCare,
            SlaveInteractionModeDef? slaveModeDef,
            Ideo? conversionIdeo,
            ulong billStackSig,
            string guestBeforeXml,
            string billBeforeXml)
        {
            Pawn = pawn;
            MedCare = medCare;
            SlaveModeDef = slaveModeDef;
            SlaveModeDefName = slaveModeDef?.defName;
            ConversionIdeo = conversionIdeo;
            ConversionIdeoId = conversionIdeo?.id ?? -1;
            BillStackSig = billStackSig;
            GuestBeforeXml = guestBeforeXml ?? string.Empty;
            BillBeforeXml = billBeforeXml ?? string.Empty;
            HasObjectRefs = true;
        }
    }

    internal static bool TryBeginVisitorTabCapture(out VisitorTabBeforeState state)
    {
        state = default;
        if (MirrorSyncRuntime.IsApplyingRemote) return false;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror && !CanBroadcastFromHost) return false;
        var ev = Event.current;
        if (ev == null || (ev.type != EventType.MouseDown && ev.type != EventType.MouseUp && ev.type != EventType.MouseDrag && ev.type != EventType.KeyDown && ev.type != EventType.KeyUp && ev.type != EventType.Used))
            return false;
        if (Find.Selector?.SingleSelectedThing is not Pawn pawn || pawn.guest == null)
            return false;
        _activeVisitorTabPawn = pawn;
        string guestBeforeXml = string.Empty;
        string billBeforeXml = string.Empty;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            ThingScribeSerializer.TrySerializeExposable(pawn.guest, out guestBeforeXml);
            if (pawn.BillStack != null)
                ThingScribeSerializer.TrySerializeExposable(pawn.BillStack, out billBeforeXml);
        }
        state = new VisitorTabBeforeState(
            pawn,
            pawn.playerSettings?.medCare ?? MedicalCareCategory.Best,
            pawn.guest.slaveInteractionMode,
            pawn.guest.ideoForConversion,
            pawn.BillStack != null ? ComputeBillStackSignature(pawn.BillStack) : 0UL,
            guestBeforeXml,
            billBeforeXml);
        return true;
    }

    internal static void EndVisitorTabCapture(VisitorTabBeforeState state)
    {
        _activeVisitorTabPawn = null;
        var pawn = state.Pawn;
        if (pawn == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;

        if (pawn.playerSettings != null && pawn.playerSettings.medCare != state.MedCare)
        {
            if (isClient && CoopPresenceManager.IsLocalSpectator)
            {
                pawn.playerSettings.medCare = state.MedCare;
            }
            else
            {
                int mapId = pawn.MapHeld?.uniqueID ?? -1;
                bool sent = EmitStateAction(isClient, mapId, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, (int)pawn.playerSettings.medCare, "medCare");
                if (isClient && !sent)
                {
                    pawn.playerSettings.medCare = state.MedCare;
                    NotifyClientSendFailed();
                }
                else if (!isClient && UniversalConfigDialogRelay.TestEmitOverride == null)
                {
                    if (pawn.Spawned && pawn.Map != null)
                        MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.Map);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
            }
        }

        if (pawn.guest != null &&
            (!string.Equals(pawn.guest.slaveInteractionMode?.defName, state.SlaveModeDefName, StringComparison.Ordinal) ||
             (pawn.guest.ideoForConversion?.id ?? -1) != state.ConversionIdeoId))
        {
            if (!TrySyncGuestTrackerOrRollback(pawn.guest, state.GuestBeforeXml) && state.HasObjectRefs)
            {
                pawn.guest.slaveInteractionMode = state.SlaveModeDef;
                pawn.guest.ideoForConversion = state.ConversionIdeo;
            }
        }

        if (pawn.BillStack != null && ComputeBillStackSignature(pawn.BillStack) != state.BillStackSig)
        {
            TrySyncBillStackOrRollback(pawn.BillStack, state.BillBeforeXml);
        }
    }

    private static void AutoRepairColumn_DoCell_Prefix(Pawn pawn, out int __state)
    {
        var comp = pawn?.GetComp<CompMechRepairable>();
        __state = comp == null ? -1 : (comp.autoRepair ? 1 : 0);
    }

    private static void AutoRepairColumn_DoCell_Postfix(Pawn pawn, int __state)
    {
        if (__state < 0 || MirrorSyncRuntime.IsApplyingRemote) return;
        var comp = pawn?.GetComp<CompMechRepairable>();
        if (comp == null) return;
        int after = comp.autoRepair ? 1 : 0;
        if (after == __state) return;
        bool isClient = MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient && !CanBroadcastFromHost) return;
        if (isClient && CoopPresenceManager.IsLocalSpectator)
        {
            comp.autoRepair = __state == 1;
            return;
        }
        bool sent = EmitStateAction(isClient, pawn!.MapHeld?.uniqueID ?? -1, ColonyStateActionKind.PawnMedicalCareUpdate, pawn.thingIDNumber, after, "mechAutoRepair");
        if (isClient && !sent)
        {
            comp.autoRepair = __state == 1;
            NotifyClientSendFailed();
        }
    }
}
