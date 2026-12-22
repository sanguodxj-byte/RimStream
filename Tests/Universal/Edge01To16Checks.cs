using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

internal static class Edge01To16Checks
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, Action> runTest)
    {
        runTest("EDGE01_BillStack_ProductionRepeatAndPauseSignature", CheckBillStackSignature);
        runTest("EDGE03_09_10_FlickPowerGlowerAndPlantGrower_CandidatesAndSignatures", CheckBuildingAndCompSignatures);
        runTest("EDGE04_08_PawnGuestAndGearApparel_Signatures", CheckPawnGuestAndGearSignatures);
        runTest("EDGE05_DesignationCleanup_OnDespawnAndMissingThingRemove", CheckDesignationCleanup);
        runTest("EDGE06_LordSignature_OwnedCorpsesAndTicksInToil", CheckLordsSignature);
        runTest("EDGE07_PawnImmunity_WireRoundTripAndDecoupledSignature", CheckPawnImmunitySync);
        runTest("EDGE02_11_ConfirmDialogs_KeepOpenWhenSpectatorOrSendFails", CheckDialogSendGuards);
        runTest("EDGE12_13_UiCapturesAndDiffSession_RollbackOnSpectatorOrSendFailure", CheckUiRollbacks);
        runTest("EDGE14_15_16_RemotePromptsDesignatorsAndVefBridge_SpectatorAndSendGuards", CheckPromptsDesignatorsAndVefGuards);
    }

    private static void CheckBillStackSignature()
    {
        var prevGame = Current.Game;
        var map = EnterSingleMapGame(16101);
        try
        {
            var table = Bare<Building_WorkTable>();
            table.thingIDNumber = 16110;
            table.def = new ThingDef
            {
                defName = "Edge01_WorkTable",
                category = ThingCategory.Building,
                thingClass = typeof(Building_WorkTable),
                selectable = true,
                useHitPoints = false
            };
            SetField(table, "mapIndexOrState", (sbyte)0);
            var stack = new BillStack(table);
            table.billStack = stack;

            var recipe = new RecipeDef { defName = "Edge01_Recipe", shortHash = 4111 };
            var mode = new BillRepeatModeDef { defName = "RepeatCount", shortHash = 91 };
            var bill = Bare<Bill_Production>();
            bill.recipe = recipe;
            bill.repeatMode = mode;
            bill.repeatCount = 5;
            bill.targetCount = 10;
            bill.paused = false;
            bill.suspended = false;
            SetField(bill, "loadID", 77);
            stack.Bills.Add(bill);

            Require(HostSyncPublisher.IsCoreVisualScanCandidate(table), "WorkTable IBillGiver must be a dirty-scan candidate");
            ulong s0 = HostSyncPublisher.ComputeCoreVisualSignature(table);

            bill.repeatCount = 4; // Host Notify_IterationCompleted auto-decrement
            ulong s1 = HostSyncPublisher.ComputeCoreVisualSignature(table);
            Require(s1 != s0, "EDGE-01: Bill_Production.repeatCount-- must change core visual signature");

            bill.paused = true;
            ulong s2 = HostSyncPublisher.ComputeCoreVisualSignature(table);
            Require(s2 != s1, "EDGE-01: Bill_Production.paused toggle must change core visual signature");

            bill.suspended = true;
            ulong s3 = HostSyncPublisher.ComputeCoreVisualSignature(table);
            Require(s3 != s2, "EDGE-01: Bill.suspended toggle must change core visual signature");
            _ = map;
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void CheckBuildingAndCompSignatures()
    {
        var prevGame = Current.Game;
        EnterSingleMapGame(16102);
        try
        {
            // EDGE-03: CompFlickable
            var flickThing = NewCompositeThing(16201);
            var flick = Bare<CompFlickable>();
            SetField(flick, "switchOnInt", true);
            SetField(flick, "wantSwitchOn", true);
            SetComps(flickThing, flick);
            Require(HostSyncPublisher.IsCoreVisualScanCandidate(flickThing), "EDGE-03: CompFlickable must pass dirty-scan gate");
            ulong f0 = HostSyncPublisher.ComputeCoreVisualSignature(flickThing);
            SetField(flick, "wantSwitchOn", false);
            ulong f1 = HostSyncPublisher.ComputeCoreVisualSignature(flickThing);
            SetField(flick, "switchOnInt", false);
            ulong f2 = HostSyncPublisher.ComputeCoreVisualSignature(flickThing);
            Require(f0 != f1 && f1 != f2, "EDGE-03: CompFlickable SwitchIsOn and wantSwitchOn must change signature");

            // EDGE-03: CompPowerTrader
            var powerThing = NewCompositeThing(16202);
            var power = Bare<CompPowerTrader>();
            power.props = new CompProperties_Power { compClass = typeof(CompPowerTrader) };
            SetField(power, "powerOnInt", true);
            SetField(power, "powerOutputInt", -200f);
            SetComps(powerThing, power);
            Require(HostSyncPublisher.IsCoreVisualScanCandidate(powerThing), "EDGE-03: CompPowerTrader must pass dirty-scan gate");
            ulong p0 = HostSyncPublisher.ComputeCoreVisualSignature(powerThing);
            SetField(power, "powerOnInt", false);
            ulong p1 = HostSyncPublisher.ComputeCoreVisualSignature(powerThing);
            SetField(power, "powerOutputInt", -500f);
            ulong p2 = HostSyncPublisher.ComputeCoreVisualSignature(powerThing);
            Require(p0 != p1 && p1 != p2, "EDGE-03: CompPowerTrader PowerOn and powerOutputInt must change signature");

            // EDGE-09: CompGlower
            var glowThing = NewCompositeThing(16203);
            var glower = Bare<CompGlower>();
            glower.props = new CompProperties_Glower
            {
                compClass = typeof(CompGlower),
                glowColor = new ColorInt(120, 140, 200, 255),
                glowRadius = 6f
            };
            SetField(glower, "glowOnInt", true);
            SetComps(glowThing, glower);
            Require(HostSyncPublisher.IsCoreVisualScanCandidate(glowThing), "EDGE-09: CompGlower must pass dirty-scan gate");
            ulong g0 = HostSyncPublisher.ComputeCoreVisualSignature(glowThing);
            ((CompProperties_Glower)glower.props).glowColor = new ColorInt(250, 60, 40, 255);
            ulong g1 = HostSyncPublisher.ComputeCoreVisualSignature(glowThing);
            ((CompProperties_Glower)glower.props).glowRadius = 11.5f;
            ulong g2 = HostSyncPublisher.ComputeCoreVisualSignature(glowThing);
            Require(g0 != g1 && g1 != g2, "EDGE-09: CompGlower GlowColor and GlowRadius must change signature");

            // EDGE-10: Building_PlantGrower
            var grower = Bare<Building_PlantGrower>();
            grower.thingIDNumber = 16204;
            grower.def = new ThingDef
            {
                defName = "Edge10_Hydroponics",
                category = ThingCategory.Building,
                thingClass = typeof(Building_PlantGrower),
                selectable = true,
                useHitPoints = false,
                building = new BuildingProperties { defaultPlantToGrow = new ThingDef { defName = "Plant_Potato", shortHash = 301 } }
            };
            SetField(grower, "mapIndexOrState", (sbyte)0);
            var potato = grower.def.building.defaultPlantToGrow;
            var rice = new ThingDef { defName = "Plant_Rice", shortHash = 302 };
            SetField(grower, "plantDefToGrow", potato);
            Require(HostSyncPublisher.IsCoreVisualScanCandidate(grower), "EDGE-10: Building_PlantGrower must pass dirty-scan gate");
            ulong gr0 = HostSyncPublisher.ComputeCoreVisualSignature(grower);
            SetField(grower, "plantDefToGrow", rice);
            ulong gr1 = HostSyncPublisher.ComputeCoreVisualSignature(grower);
            Require(gr0 != gr1, "EDGE-10: Building_PlantGrower.GetPlantDefToGrow() change must update signature");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void CheckPawnGuestAndGearSignatures()
    {
        var pawn = Bare<Pawn>();
        pawn.thingIDNumber = 16301;
        pawn.guest = Bare<Pawn_GuestTracker>();
        SetField(pawn.guest, "pawn", pawn);

        var exclA = new PrisonerInteractionModeDef { defName = "Edge04_ExclA", shortHash = 501 };
        var exclB = new PrisonerInteractionModeDef { defName = "Edge04_ExclB", shortHash = 502 };
        var slaveA = new SlaveInteractionModeDef { defName = "Edge04_SlaveA", shortHash = 601 };
        var slaveB = new SlaveInteractionModeDef { defName = "Edge04_SlaveB", shortHash = 602 };
        var ideo = Bare<Ideo>();
        ideo.id = 42;
        var hostFac = Bare<Faction>();
        hostFac.loadID = 12;

        SetField(pawn.guest, "interactionMode", exclA);
        pawn.guest.slaveInteractionMode = slaveA;
        ulong h0 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);

        SetField(pawn.guest, "interactionMode", exclB);
        ulong h1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        pawn.guest.slaveInteractionMode = slaveB;
        ulong h2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        pawn.guest.ideoForConversion = ideo;
        ulong h3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        SetFirstExistingField(pawn.guest, true, "releasedInt", "released");
        ulong h4 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        SetFirstExistingField(pawn.guest, hostFac, "hostFactionInt", "hostFaction");
        ulong h5 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        Require(h0 != h1 && h1 != h2 && h2 != h3 && h3 != h4 && h4 != h5,
            "EDGE-04: Pawn_GuestTracker non-UI fields must all affect ComputePawnTradeInventorySignature");

        // EDGE-08: Apparel StyleDef, WornByCorpse, IsLocked, and OutfitForcedHandler
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.outfits = Bare<Pawn_OutfitTracker>();
        pawn.outfits.forcedHandler = new OutfitForcedHandler();

        var hat = Bare<Apparel>();
        hat.thingIDNumber = 16350;
        hat.HitPoints = 80;
        hat.def = new ThingDef
        {
            defName = "Edge08_Hat",
            category = ThingCategory.Item,
            thingClass = typeof(Apparel),
            apparel = new ApparelProperties()
        };
        var styleComp = new CompStyleable();
        SetComps(hat, styleComp);
        pawn.apparel.WornApparel.Add(hat);

        ulong a0 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        SetField(hat, "wornByCorpseInt", true);
        ulong a1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        pawn.apparel.Lock(hat);
        ulong a2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        styleComp.styleDef = new ThingStyleDef { defName = "Edge08_Style", shortHash = 771 };
        ulong a3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        pawn.outfits.forcedHandler.ForcedApparel.Add(hat);
        ulong a4 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn);
        Require(a0 != a1 && a1 != a2 && a2 != a3 && a3 != a4,
            "EDGE-08: WornByCorpse, IsLocked, StyleDef, and ForcedApparel must all affect signature");
    }

    private static bool SkipMotesInHeadlessTest() => false;

    private static void CheckDesignationCleanup()
    {
        var prevGame = Current.Game;
        var prevMirror = GetActiveMirrorGame();
        var map = EnterSingleMapGame(16500);
        var harmony = new HarmonyLib.Harmony("rimcoop.test.edge05.nomotes");
        try
        {
            var metaPuffs = typeof(FleckMaker).GetMethod(nameof(FleckMaker.ThrowMetaPuffs), AllStatic, [typeof(TargetInfo)]);
            if (metaPuffs != null)
                harmony.Patch(metaPuffs, prefix: new HarmonyLib.HarmonyMethod(typeof(Edge01To16Checks), nameof(SkipMotesInHeadlessTest)));
            var desDef = DefDatabase<DesignationDef>.GetNamedSilentFail("Edge05_Deconstruct")
                         ?? new DesignationDef { defName = "Edge05_Deconstruct", targetType = TargetType.Thing };
            if (DefDatabase<DesignationDef>.GetNamedSilentFail(desDef.defName) == null)
            {
                DefDatabase<DesignationDef>.Add(desDef);
                typeof(DefDatabase<DesignationDef>).GetMethod("SetIndices", AllStatic)?.Invoke(null, null);
            }
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.designationManager = new DesignationManager(map);
            SetActiveMirrorGame(Current.Game);

            var wallA = NewBuilding(16501);
            map.listerThings.Add(wallA);
            map.designationManager.AddDesignation(new Designation(new LocalTargetInfo(wallA), desDef));
            Require(map.designationManager.DesignationOn(wallA, desDef) != null, "Precondition: wallA has designation");

            // Case 1: Thing despawned before DesignationDelta arrives -> despawn cleanup purges designations immediately
            typeof(TargetedIntegrityRepairer).GetMethod("SafeDespawnOrRemoveFromMap", AllStatic)!
                .Invoke(null, [map, wallA]);
            Require(map.designationManager.AllDesignations.Count == 0,
                "EDGE-05: Despawn cleanup must purge designations targeting the despawned Thing");

            // Case 2: Stale designation whose Thing was already removed from ListerThings is swept by ID on remove delta
            var wallB = NewBuilding(16502);
            map.designationManager.AllDesignations.Add(new Designation(new LocalTargetInfo(wallB), desDef));
            var removeMsg = new DesignationDeltaBatchMessage(
                501L,
                map.uniqueID,
                [new DesignationDeltaEntry(false, desDef.defName, 0, 0, wallB.thingIDNumber)]);
            typeof(ClientSyncApplier).GetMethod("ApplyDesignationDeltaBatch", AllStatic)!
                .Invoke(null, [removeMsg]);
            Require(map.designationManager.AllDesignations.Count == 0,
                "EDGE-05: ApplyDesignationDeltaBatch (!IsAdd) must sweep stale designations by thingIDNumber when Thing is already gone");
        }
        finally
        {
            harmony.UnpatchAll("rimcoop.test.edge05.nomotes");
            SetActiveMirrorGame(prevMirror);
            Current.Game = prevGame;
        }
    }

    private static void CheckLordsSignature()
    {
        var lm = Bare<LordManager>();
        var lord = Bare<Lord>();
        lord.loadID = 90;
        lord.ownedPawns = new List<Pawn>();
        lord.ownedBuildings = new List<Building>();
        lord.ownedCorpses = new List<Corpse>();
        lord.ticksInToil = 10;
        lm.lords = new List<Lord> { lord };

        ulong l0 = HostSyncPublisher.ComputeLordsSignature(lm);
        lord.ticksInToil = 300;
        ulong l1 = HostSyncPublisher.ComputeLordsSignature(lm);
        var corpse = Bare<Corpse>();
        corpse.thingIDNumber = 16601;
        lord.ownedCorpses.Add(corpse);
        ulong l2 = HostSyncPublisher.ComputeLordsSignature(lm);

        Require(l0 != l1 && l1 != l2, "EDGE-06: ComputeLordsSignature must react to ticksInToil/250 and ownedCorpses");
    }

    private static void CheckPawnImmunitySync()
    {
        var prevGame = Current.Game;
        var map = EnterSingleMapGame(16700);
        try
        {
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var hDef = DefDatabase<HediffDef>.GetNamedSilentFail("Edge07_Flu")
                       ?? new HediffDef { defName = "Edge07_Flu", hediffClass = typeof(HediffWithComps), shortHash = 812 };
            if (DefDatabase<HediffDef>.GetNamedSilentFail(hDef.defName) == null)
                DefDatabase<HediffDef>.Add(hDef);

            var pawnDef = DefDatabase<ThingDef>.GetNamedSilentFail("Edge07_SyntheticColonist")
                          ?? new ThingDef
                          {
                              defName = "Edge07_SyntheticColonist",
                              category = ThingCategory.Pawn,
                              thingClass = typeof(Pawn),
                              race = new RaceProperties
                              {
                                  intelligence = Intelligence.Humanlike,
                                  body = new BodyDef { defName = "Edge07_Body", corePart = new BodyPartRecord() }
                              }
                          };
            if (DefDatabase<ThingDef>.GetNamedSilentFail(pawnDef.defName) == null)
                DefDatabase<ThingDef>.Add(pawnDef);

            var hostPawn = Bare<Pawn>();
            hostPawn.def = pawnDef;
            hostPawn.thingIDNumber = 16701;
            hostPawn.health = new Pawn_HealthTracker(hostPawn);
            var clientPawn = Bare<Pawn>();
            clientPawn.def = pawnDef;
            clientPawn.thingIDNumber = 16701;
            SetField(clientPawn, "mapIndexOrState", (sbyte)0);
            clientPawn.health = new Pawn_HealthTracker(clientPawn);
            map.listerThings.Add(clientPawn);

            var hostRec = new ImmunityRecord { hediffDef = hDef, source = hDef, immunity = 0.15f };
            hostPawn.health.immunity.ImmunityListForReading.Add(hostRec);

            ulong hediffBefore = HostSyncPublisher.ComputeColonistHediffSignature(hostPawn);
            ulong immBefore = HostSyncPublisher.ComputeColonistImmunitySignature(hostPawn);

            hostRec.immunity = 0.64f;
            ulong hediffAfter = HostSyncPublisher.ComputeColonistHediffSignature(hostPawn);
            ulong immAfter = HostSyncPublisher.ComputeColonistImmunitySignature(hostPawn);

            Require(hediffBefore == hediffAfter && immBefore != immAfter,
                "EDGE-07: Immunity progress must advance ComputeColonistImmunitySignature without invalidating ComputeColonistHediffSignature");

            Require(ThingScribeSerializer.TrySerializeExposable(hostPawn.health.immunity, out string immXml) && !string.IsNullOrEmpty(immXml),
                "EDGE-07: ImmunityHandler must serialize via Scribe");

            var msg = new PawnInspectSyncMessage(
                701L,
                map.uniqueID,
                clientPawn.thingIDNumber,
                "Resting",
                Array.Empty<PawnNeedEntry>(),
                "",
                "",
                "",
                ImmunityXml: immXml);
            byte[] wire = SyncWireCodec.EncodePawnInspectSync(msg);
            Require(SyncWireCodec.TryDecodePawnInspectSync(wire, out var decoded) && decoded != null && decoded.ImmunityXml == immXml,
                "EDGE-07: PawnInspectSync wire codec must preserve ImmunityXml");

            var applier = new ClientSyncApplier();
            typeof(ClientSyncApplier).GetMethod("ApplyPawnInspectSync", AllInstance)!.Invoke(applier, [decoded!]);
            var clientList = clientPawn.health.immunity.ImmunityListForReading;
            Require(clientList.Count == 1 && Math.Abs(clientList[0].immunity - 0.64f) < 0.001f,
                "EDGE-07: ApplyPawnInspectSync must apply ImmunityHandler XML in place on Client");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void CheckDialogSendGuards()
    {
        var prevGame = Current.Game;
        var prevMirror = GetActiveMirrorGame();
        var map = EnterSingleMapGame(16210);
        try
        {
            SetActiveMirrorGame(Current.Game);
            CoopPresenceManager.Reset();

            // Disconnected Mirror Client (HostEpoch == 0) -> SendClientStateAction returns false!
            // 1. Dialog_EnterPortal.TryAccept must set __result = false and stay open
            var portal = Bare<MapPortal>();
            portal.thingIDNumber = 16211;
            SetField(portal, "mapIndexOrState", (sbyte)0);
            var enterDlg = Bare<Dialog_EnterPortal>();
            SetField(enterDlg, "portal", portal);
            SetField(enterDlg, "transferables", new List<TransferableOneWay>());
            object?[] portalArgs = [enterDlg, true];
            bool runOrig = (bool)typeof(ContainerFishingPortalSync)
                .GetMethod("Dialog_EnterPortal_TryAccept_Prefix", AllStatic)!
                .Invoke(null, portalArgs)!;
            Require(!runOrig && portalArgs[1] is false,
                "EDGE-11: Dialog_EnterPortal.TryAccept must set __result=false when SendClientStateAction fails");

            // 2. Ritual confirm callback must NOT execute or be removed when SendClientStateAction fails
            var ritualDlg = Bare<Dialog_BeginRitual>();
            var ritual = Bare<Precept_Ritual>();
            SetFirstExistingField(ritual, 99, "ID", "id", "loadID");
            var assignments = Bare<RitualRoleAssignments>();
            SetField(assignments, "allPawns", new List<Pawn>());
            SetField(assignments, "assignedRoles", new Dictionary<string, List<Pawn>>());
            SetField(assignments, "forcedRoles", new Dictionary<string, Pawn>());
            SetField(ritualDlg, "ritual", ritual);
            SetField(ritualDlg, "assignments", assignments);
            SetField(ritualDlg, "map", map);
            SetField(ritualDlg, "target", TargetInfo.Invalid);

            bool callbackRan = false;
            var pendingDict = typeof(RitualAndLaunchSync).GetField("PendingAbilityConfirmCallbacks", AllStatic)!.GetValue(null)!;
            pendingDict.GetType().GetMethod("Add")!.Invoke(pendingDict, [ritualDlg, (Action)(() => callbackRan = true)]);

            typeof(RitualAndLaunchSync).GetMethod("InterceptRitualStart", AllStatic)!
                .Invoke(null, [ritualDlg, false]);
            Require(!callbackRan, "EDGE-02: postStartConfirm callback must NOT execute when SendClientStateAction fails");
        }
        finally
        {
            CoopPresenceManager.Reset();
            SetActiveMirrorGame(prevMirror);
            Current.Game = prevGame;
        }
    }

    private static void CheckUiRollbacks()
    {
        var prevGame = Current.Game;
        var prevMirror = GetActiveMirrorGame();
        var map = EnterSingleMapGame(16800);
        try
        {
            Current.Game.playSettings = new PlaySettings { autoHomeArea = true, autoRebuild = false };
            SetActiveMirrorGame(Current.Game);
            CoopPresenceManager.Reset();

            // Disconnected Mirror Client (SendClientStateAction == false)
            // 1. EDGE-12: AutoRepairColumn_DoCell_Postfix rolls back comp.autoRepair
            var mech = Bare<Pawn>();
            mech.thingIDNumber = 16801;
            SetField(mech, "mapIndexOrState", (sbyte)0);
            var repairComp = new CompMechRepairable { autoRepair = false };
            SetComps(mech, repairComp);
            repairComp.autoRepair = true; // User clicked checkbox locally
            typeof(ColonyStateSync).GetMethod("AutoRepairColumn_DoCell_Postfix", AllStatic)!
                .Invoke(null, [mech, 0]);
            Require(!repairComp.autoRepair, "EDGE-12: AutoRepairColumn_DoCell_Postfix must restore prior autoRepair on send failure");

            // 2. EDGE-13: ITab_Entity (EndEntityTabCapture) rolls back containmentMode & extractBioferrite
            var platform = NewBuilding(16802);
            var holdComp = new CompHoldingPlatformTarget
            {
                containmentMode = EntityContainmentMode.MaintainOnly,
                extractBioferrite = false
            };
            SetComps(platform, holdComp);
            int beforePacked = ((int)holdComp.containmentMode & 0xFF) | (holdComp.extractBioferrite ? 0x100 : 0);
            holdComp.containmentMode = EntityContainmentMode.Execute;
            holdComp.extractBioferrite = true;
            ColonyStateSync.EndEntityTabCapture((holdComp, beforePacked, true));
            Require(holdComp.containmentMode == EntityContainmentMode.MaintainOnly && !holdComp.extractBioferrite,
                "EDGE-13: EndEntityTabCapture must restore prior containment settings on send failure");

            // 3. EDGE-13: PlaySettings rolls back autoHomeArea / autoRebuild
            int psBefore = (int)typeof(ColonyStateSync).GetMethod("PackPlaySettingsFlags", AllStatic)!
                .Invoke(null, [Current.Game.playSettings])!;
            Current.Game.playSettings.autoHomeArea = false;
            Current.Game.playSettings.autoRebuild = true;
            typeof(ColonyStateSync).GetMethod("PlaySettings_DoMapControls_Postfix", AllStatic)!
                .Invoke(null, [Current.Game.playSettings, null, psBefore]);
            Require(Current.Game.playSettings.autoHomeArea && !Current.Game.playSettings.autoRebuild,
                "EDGE-13: PlaySettings_DoMapControls_Postfix must restore prior flags on send failure");

            // 4. EDGE-13: ExposableDiffSession.FlushThingComponentEdits (single-shot advanceBaseline: false) rolls back mutated ThingComp XML
            var modBench = NewBuilding(16803);
            var probeComp = new Edge13RollbackProbeComp { Counter = 10 };
            SetComps(modBench, probeComp);
            Require(ThingScribeSerializer.TrySerializeThingComp(probeComp, out string beforeCompXml),
                "Probe comp must serialize baseline XML");
            var snaps = new List<ExposableDiffSession.ModCompSnap>
            {
                new(0, typeof(Edge13RollbackProbeComp).FullName!, beforeCompXml)
            };
            probeComp.Counter = 99;
            int emitted = ExposableDiffSession.FlushThingComponentEdits(
                map.uniqueID,
                modBench,
                snaps,
                isClient: true,
                advanceBaseline: false,
                nonCoreOnlyOnPawn: false,
                invalidatePawnInspect: false);
            Require(emitted == 0 && probeComp.Counter == 10 && snaps[0].BeforeXml == beforeCompXml,
                "EDGE-13: ExposableDiffSession.FlushThingComponentEdits must roll back mutated ThingComp on single-shot send failure");
        }
        finally
        {
            CoopPresenceManager.Reset();
            SetActiveMirrorGame(prevMirror);
            Current.Game = prevGame;
        }
    }

    private static void CheckPromptsDesignatorsAndVefGuards()
    {
        var prevGame = Current.Game;
        var prevMirror = GetActiveMirrorGame();
        var prevSpectator = CoopPresenceManager.LocalSpectatorOverrideForTest;
        var map = EnterSingleMapGame(16900);
        try
        {
            map.info = new MapInfo { Size = new IntVec3(100, 1, 100) };
            SetActiveMirrorGame(Current.Game);
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;

            // EDGE-14: SendWorldTargetConfirm returns false when disconnected / spectator without clearing suppression
            bool worldSent = (bool)typeof(RemotePromptBridge).GetMethod("SendWorldTargetConfirm", AllStatic)!
                .Invoke(null, [777L, 1L, GlobalTargetInfo.Invalid])!;
            Require(!worldSent, "EDGE-14: SendWorldTargetConfirm must return false when not sent");

            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            Require(CoopPresenceManager.IsLocalSpectator, "Precondition: IsLocalSpectator == true");

            // EDGE-15: Designator_DesignateSingleCell_Prefix immediately blocks spectator
            var cancelDes = new Designator_Cancel();
            object?[] desArgs = [cancelDes, new IntVec3(5, 0, 5), null];
            bool desRunOrig = (bool)typeof(UniversalIntentPatches)
                .GetMethod("Designator_DesignateSingleCell_Prefix", AllStatic)!
                .Invoke(null, desArgs)!;
            Require(!desRunOrig, "EDGE-15: Designator_DesignateSingleCell_Prefix must block spectator early");

            // EDGE-16: VEF CreateCastJob intercept preserves currentTargetingIndex when spectator / send fails
            int reg = VanillaExpandedCompatBridge.BindAbilityFrameworkMethods(null, typeof(Edge16FakeVefAbility), null);
            Require(reg == 1, "Precondition: Fake VEF ability CreateCastJob registered");
            var fakeAb = new Edge16FakeVefAbility { currentTargetingIndex = 2 };
            var regDict = (System.Collections.IDictionary)typeof(UniversalActionRelay).GetField("RegistryByMethod", AllStatic)!.GetValue(null)!;
            var createMethod = typeof(Edge16FakeVefAbility).GetMethod(nameof(Edge16FakeVefAbility.CreateCastJob))!;
            var entry = regDict[createMethod]!;
            var clientIntercept = (Func<object?, object?[]?, Action, bool>)entry.GetType().GetField("ClientIntercept")!.GetValue(entry)!;
            bool submitCalled = false;
            clientIntercept(fakeAb, [Array.Empty<GlobalTargetInfo>()], () => submitCalled = true);
            Require(!submitCalled && fakeAb.currentTargetingIndex == 2,
                "EDGE-16: Spectator VEF CreateCastJob must neither call submit nor reset currentTargetingIndex");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = prevSpectator;
            CoopPresenceManager.Reset();
            SetActiveMirrorGame(prevMirror);
            Current.Game = prevGame;
        }
    }

    private static System.WeakReference<Game>? GetActiveMirrorGame() =>
        typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)?.GetValue(null) as System.WeakReference<Game>;

    private static void SetActiveMirrorGame(Game? game) =>
        typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!
            .SetValue(null, game != null ? new System.WeakReference<Game>(game) : null);

    private static void SetActiveMirrorGame(System.WeakReference<Game>? weakRef) =>
        typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", AllStatic)!.SetValue(null, weakRef);

    private static Map EnterSingleMapGame(int mapId)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        var game = Bare<Game>();
        SetField(game, "maps", new List<Map> { map });
        game.currentMapIndex = 0;
        Current.Game = game;
        return map;
    }

    private static Building NewBuilding(int id)
    {
        var building = Bare<Building>();
        building.thingIDNumber = id;
        building.def = new ThingDef
        {
            defName = $"Edge01To16_Bld_{id}",
            category = ThingCategory.Building,
            thingClass = typeof(Building),
            selectable = true,
            useHitPoints = false
        };
        SetField(building, "mapIndexOrState", (sbyte)0);
        return building;
    }

    private static ThingWithComps NewCompositeThing(int id)
    {
        var thing = Bare<ThingWithComps>();
        thing.thingIDNumber = id;
        thing.def = new ThingDef
        {
            defName = $"Edge01To16_Comp_{id}",
            category = ThingCategory.Item,
            thingClass = typeof(ThingWithComps),
            selectable = true,
            useHitPoints = false
        };
        SetField(thing, "mapIndexOrState", (sbyte)0);
        return thing;
    }

    private static void SetComps(ThingWithComps owner, params ThingComp[] comps)
    {
        foreach (var comp in comps)
        {
            comp.parent = owner;
            if (comp is CompStyleable cs) owner.compStyleable = cs;
            if (comp is CompForbiddable cf) owner.compForbiddable = cf;
            if (comp is CompQuality cq) owner.compQuality = cq;
        }
        typeof(ThingWithComps).GetField("comps", AllInstance)!.SetValue(owner, new List<ThingComp>(comps));
    }

    private static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField<T>(T target, string name, object? value) where T : class
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, AllInstance | BindingFlags.DeclaredOnly);
            if (field == null) continue;
            field.SetValue(target, value);
            return;
        }
        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static void SetFirstExistingField<T>(T target, object? value, params string[] names) where T : class
    {
        for (int i = 0; i < names.Length; i++)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(names[i], AllInstance | BindingFlags.DeclaredOnly);
                if (field == null) continue;
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().FullName, string.Join("/", names));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public sealed class Edge13RollbackProbeComp : ThingComp
    {
        public int Counter;

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref Counter, "counter", 0);
        }
    }

    public sealed class Edge16FakeVefAbility
    {
        public int currentTargetingIndex = -1;

        public void CreateCastJob(GlobalTargetInfo[] targets)
        {
            _ = targets;
        }
    }
}
