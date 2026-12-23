using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class MirrorReferenceChecks
{
    private sealed class FakeCustomWorldPathFollower
    {
        public bool moving;
        public bool Moving => moving;
        public RimWorld.Planet.PlanetTile destTile;
        public RimWorld.Planet.PlanetTile nextTile;
        public float nextTileCostLeft;
        public float nextTileCostTotal;
    }

    private sealed class FakeCustomMerchantWorldObject : RimWorld.Planet.WorldObject
    {
        public FakeCustomWorldPathFollower pather = new();
    }

    private static string Format(string value, int count) => value + "/" + count;

    internal static void CostLocals()
    {
        var method = AccessTools.Method(typeof(Designator_Build), "DrawPlaceMouseAttachments");
        var code = PatchProcessor.GetOriginalInstructions(method).ToList();
        var count = AccessTools.Method(typeof(ResourceCounter), nameof(ResourceCounter.GetCount), [typeof(ThingDef)]);
        int i = code.FindIndex(op => op.Calls(count));
        int text = ((LocalBuilder)code.Take(i).Last(x => x.IsStloc()).operand).LocalIndex;
        var locals = method.GetMethodBody()!.LocalVariables;
        int wrong = locals.Single(l => l.LocalType == typeof(ThingDefCountClass)).LocalIndex;
        if (locals[text].LocalType != typeof(string) || text == wrong) throw new Exception("Unexpected cost layout");
        var format = AccessTools.Method(typeof(MirrorReferenceChecks), nameof(Format));
        code.InsertRange(i+1, [new CodeInstruction(OpCodes.Stloc, 88), new CodeInstruction(OpCodes.Ldloc_S, wrong),
            new CodeInstruction(OpCodes.Ldloc, 88), new CodeInstruction(OpCodes.Call, format),
            new CodeInstruction(OpCodes.Stloc_S, wrong), new CodeInstruction(OpCodes.Ldloc, 88)]);
        var fixedCode = MirrorDesignatorGuard.RepairCostText(code, method).ToList();
        if (Convert.ToInt32(fixedCode[i+2].operand) != text || Convert.ToInt32(fixedCode[i+5].operand) != text)
            throw new Exception("Non-string local reached injected formatter");
        int repairs = MirrorDesignatorGuard.Repairs;
        MirrorDesignatorGuard.RepairCostText(fixedCode, method).ToList();
        if (repairs != MirrorDesignatorGuard.Repairs) throw new Exception("Valid formatter was modified");
    }

    internal static void Circuit()
    {
        var a = (Designator_Build)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Build));
        var b = (Designator_Build)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Build));
        var error = new InvalidOperationException();
        if (MirrorDesignatorGuard.ShouldTrip(a, error) || MirrorDesignatorGuard.ShouldTrip(b, error) ||
            !MirrorDesignatorGuard.ShouldTrip(b, error) || !MirrorDesignatorGuard.ShouldTrip(a, new OutOfMemoryException()))
            throw new Exception("Unexpected failure threshold");
    }

    internal static void References()
    {
        const string xml = "<root><lord><faction>Faction_25</faction><lordJob><faction>Faction_25</faction></lordJob></lord></root>";
        var faction = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        faction.loadID = 25;
        if (ThingScribeSerializer.LordFactionsReady(xml, []) ||
            !ThingScribeSerializer.LordFactionsReady(xml, [faction]) ||
            ThingScribeSerializer.LordFactionsReady(xml.Replace("Faction_25", "Faction_26"), [faction]))
            throw new Exception("Partial lord state would change the graph");
        if (WorldReferenceBatch.Signature([35367]) == WorldReferenceBatch.Signature([35368]))
            throw new Exception("Equal-sized reference replacements must dirty the batch");
        var batch = new WorldReferenceBatch { Ideos = true, Factions = true };
        if (!batch.Ideos || !batch.Factions)
            throw new Exception("WorldReferenceBatch must support joint Ideos + Factions sync");
        var msg = new MapSubstateScribeMessage(9, -1, MapSubstateKind.WorldReferences, xml);
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(SyncWireCodec.EncodeMapSubstateScribe(msg), out var decoded) || decoded != msg)
            throw new Exception("World reference round trip failed");

        // Dynamic MentalState transition detection
        var manhunter = new MentalStateDef { defName = "Manhunter" };
        var berserk = new MentalStateDef { defName = "Berserk" };
        var mentalTrack = new Dictionary<int, MentalStateDef?>();
        if (HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, null))
            throw new Exception("Calm initial pawn must not trigger mental-state refresh");
        if (HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, null))
            throw new Exception("Repeated calm pawn must not trigger mental-state refresh");
        if (!HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, manhunter))
            throw new Exception("Calm -> Manhunter must trigger pawn refresh");
        if (HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, manhunter))
            throw new Exception("Steady Manhunter must not re-trigger refresh");
        if (!HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, berserk))
            throw new Exception("Manhunter -> Berserk must trigger pawn refresh");
        if (!HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 101, null))
            throw new Exception("Berserk -> Calm recovery must trigger pawn refresh");
        if (!HostSyncPublisher.ShouldRefreshPawnMentalState(mentalTrack, 202, manhunter))
            throw new Exception("First observation of active mental state must trigger refresh");

        // Mirror Client faction leader generation lockdown
        if (!MirrorClientPatches.ShouldBlockMirrorLeaderGeneration(isMirrorLoading: true, isCurrentGameMirror: false) ||
            !MirrorClientPatches.ShouldBlockMirrorLeaderGeneration(isMirrorLoading: false, isCurrentGameMirror: true) ||
            MirrorClientPatches.ShouldBlockMirrorLeaderGeneration(isMirrorLoading: false, isCurrentGameMirror: false))
            throw new Exception("Mirror leader generation lockdown predicate mismatch");

        // Mirror Client unilateral damage/kill/filth and mod-update destroy lockdown
        if (!MirrorClientPatches.ShouldBlockMirrorDamageOrKill(false, false, false, true, false) ||
            !MirrorClientPatches.ShouldBlockMirrorDamageOrKill(false, true, false, false, false) ||
            !MirrorClientPatches.ShouldBlockMirrorDamageOrKill(true, false, false, false, false) ||
            !MirrorClientPatches.ShouldBlockMirrorDamageOrKill(false, false, true, false, false) ||
            MirrorClientPatches.ShouldBlockMirrorDamageOrKill(false, false, false, true, true) ||
            MirrorClientPatches.ShouldBlockMirrorDamageOrKill(false, false, false, false, false))
            throw new Exception("Mirror damage/kill/filth lockdown predicate mismatch");
        if (!MirrorClientPatches.ShouldBlockMirrorDestroy(true, false, false) ||
            !MirrorClientPatches.ShouldBlockMirrorDestroy(false, true, false) ||
            MirrorClientPatches.ShouldBlockMirrorDestroy(false, true, true) ||
            MirrorClientPatches.ShouldBlockMirrorDestroy(false, false, false))
            throw new Exception("Mirror destroy lockdown predicate mismatch");

        // WorldReferenceBatch duplicate live loadID tolerance (e.g. Battle_142)
        var f1 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        var f2 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        f1.loadID = 142;
        f2.loadID = 142;
        var indexed = WorldReferenceBatch.IndexLiveByLoadId([f1, f2]);
        if (indexed.Count != 1 || !ReferenceEquals(indexed[f1.GetUniqueLoadID()], f1))
            throw new Exception("IndexLiveByLoadId must keep first instance on duplicate loadID");

        // Host publish must pause while an async LongEvent (e.g. Game.LoadGame) is active
        if (HostSyncPublisher.IsPublishStateReady(true, 1, 1, ProgramState.Playing, true, false, anyLongEventActive: true) ||
            !HostSyncPublisher.IsPublishStateReady(true, 1, 1, ProgramState.Playing, true, false, anyLongEventActive: false))
            throw new Exception("Host publish must be suppressed while LongEventHandler.AnyEventNowOrWaiting is true");

        // Client-only visual proxy ThingIDs stay disjoint from Host ThingIDs
        int v1 = ClientVisualTicker.AllocateClientVisualThingId();
        int v2 = ClientVisualTicker.AllocateClientVisualThingId();
        if (v1 < ClientVisualTicker.ClientVisualThingIdFloor || v2 < ClientVisualTicker.ClientVisualThingIdFloor || v1 == v2)
            throw new Exception($"Client visual ThingIDs must be unique and >= {ClientVisualTicker.ClientVisualThingIdFloor}: {v1}, {v2}");

        // Host snapshot capture writes compact UTF-8 XML directly in memory without temp disk files
        Scribe.mode = LoadSaveMode.Inactive;
        var saver = new ScribeSaver();
        using (var ms = new MemoryStream())
        {
            if (!MirrorWorldBootstrap.TryInitInMemorySnapshotSaving(saver, ms, "savegame"))
                throw new Exception("TryInitInMemorySnapshotSaving must succeed on a clean ScribeSaver");
            saver.WriteElement("tick", "1557648");
            saver.FinalizeSaving();
            string snapXml = System.Text.Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF');
            if (!snapXml.Contains("<savegame><tick>1557648</tick></savegame>", StringComparison.Ordinal) || snapXml.Contains('\t'))
                throw new Exception($"In-memory snapshot XML must be compact and well-formed, got: {snapXml}");
            if (Scribe.mode != LoadSaveMode.Inactive)
                throw new Exception($"Scribe.mode must return to Inactive after FinalizeSaving, got: {Scribe.mode}");
        }

        // Single-flight mirror load gate defers new native LoadGame calls while any LongEvent or mirror load is active
        if (!MirrorWorldBootstrap.ShouldDeferNativeMirrorLoad(anyLongEventActive: true, isLoadingMirror: false) ||
            !MirrorWorldBootstrap.ShouldDeferNativeMirrorLoad(anyLongEventActive: false, isLoadingMirror: true) ||
            !MirrorWorldBootstrap.ShouldDeferNativeMirrorLoad(anyLongEventActive: true, isLoadingMirror: true) ||
            MirrorWorldBootstrap.ShouldDeferNativeMirrorLoad(anyLongEventActive: false, isLoadingMirror: false))
            throw new Exception("ShouldDeferNativeMirrorLoad predicate mismatch");

        // Superseded-snapshot catch-up gate holds FinishClientCatchup while receiving or queuing a newer snapshot
        if (!MirrorWorldBootstrap.ShouldHoldClientCatchup(false, false, isReceivingNewSnapshot: true, hasQueuedSnapshot: false) ||
            !MirrorWorldBootstrap.ShouldHoldClientCatchup(false, false, isReceivingNewSnapshot: false, hasQueuedSnapshot: true) ||
            !MirrorWorldBootstrap.ShouldHoldClientCatchup(true, false, isReceivingNewSnapshot: false, hasQueuedSnapshot: false) ||
            !MirrorWorldBootstrap.ShouldHoldClientCatchup(false, true, isReceivingNewSnapshot: false, hasQueuedSnapshot: false) ||
            MirrorWorldBootstrap.ShouldHoldClientCatchup(false, false, isReceivingNewSnapshot: false, hasQueuedSnapshot: false))
            throw new Exception("ShouldHoldClientCatchup predicate mismatch");

        // GetCommandDisplayDesc surfaces dynamic Command.Desc tooltips cleanly and truncates safely
        var descCmd = new Command_Action { defaultLabel = "Fireball", defaultDesc = "  Adept tier, level 5. Mana 35.  " };
        if (RimCoop.Agent.AgentGameplayActions.GetCommandDisplayDesc(descCmd) != "Adept tier, level 5. Mana 35.")
            throw new Exception("GetCommandDisplayDesc must trim and expose command descriptions");

        // ResolveLocationTargetFallback degrades pawn-occupied targets to cell targets for ground-only AoE targeters
        var dummyPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        dummyPawn.Position = new IntVec3(64, 0, 146);
        var thingLti = new LocalTargetInfo(dummyPawn);
        var resolvedGround = RimCoop.Agent.AgentAdvancedActions.ResolveLocationTargetFallback(
            thingLti,
            requireMeleeThing: false,
            acceptsParams: c => !c.HasThing,
            acceptsValidator: _ => true,
            acceptsSource: _ => true);
        if (resolvedGround.HasThing || resolvedGround.Cell != new IntVec3(64, 0, 146))
            throw new Exception("ResolveLocationTargetFallback must resolve pawn target to cell for location-only AoE spells");
        var keptMelee = RimCoop.Agent.AgentAdvancedActions.ResolveLocationTargetFallback(
            thingLti,
            requireMeleeThing: true,
            acceptsParams: c => !c.HasThing,
            acceptsValidator: _ => true,
            acceptsSource: _ => true);
        if (!keptMelee.HasThing)
            throw new Exception("ResolveLocationTargetFallback must not degrade melee targets to bare cells");

        // Fix #23: ReconcileMapTooltipGiverList purges null, unspawned, and duplicate entries from Map.tooltipGiverList
        var ttMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        ttMap.tooltipGiverList = new TooltipGiverList();
        var giversField = typeof(TooltipGiverList).GetField("givers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var giversList = (List<Thing>)giversField.GetValue(ttMap.tooltipGiverList)!;
        var unspawnedThing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(unspawnedThing, (sbyte)-1);
        giversList.Add(null!);
        giversList.Add(unspawnedThing);
        giversList.Add(unspawnedThing);
        int prunedTooltips = ClientSyncApplier.ReconcileMapTooltipGiverList(ttMap);
        if (prunedTooltips != 3 || giversList.Count != 0)
            throw new Exception($"ReconcileMapTooltipGiverList expected 3 pruned and 0 remaining, got {prunedTooltips} / {giversList.Count}");

        // Fix #24: PrepareCrossReferencingExposablesBeforeFinalize re-keys duplicate Verb loadIDs instead of dropping them
        var crh = new CrossRefHandler();
        var dupVerb1 = new RimWorld.Verb_MeleeAttackDamage { loadID = "CompEquippable_TestWeapon1_0_Smash", verbTracker = new VerbTracker(null!) };
        var dupVerb2 = new RimWorld.Verb_MeleeAttackDamage { loadID = "CompEquippable_TestWeapon1_0_Smash", verbTracker = new VerbTracker(null!) };
        crh.crossReferencingExposables.Add(dupVerb1);
        crh.crossReferencingExposables.Add(dupVerb2);
        ThingScribeSerializer.PrepareCrossReferencingExposablesBeforeFinalize(crh);
        if (crh.crossReferencingExposables.Count != 2 || dupVerb1.loadID == dupVerb2.loadID)
            throw new Exception($"Duplicate Verb loadIDs must be re-keyed and retained so their LoadIDsWantedBank entries are consumed (count={crh.crossReferencingExposables.Count}, v1={dupVerb1.loadID}, v2={dupVerb2.loadID})");

        // Settling a new colony after abandoning the last map (0 -> 1 during MapInitializing) must trigger resync
        if (!MirrorSyncPatches.ShouldResyncPeersOnMapAdded(true, 1, 1, ProgramState.MapInitializing, LoadSaveMode.Inactive, hostTrackingCurrentGame: true) ||
            MirrorSyncPatches.ShouldResyncPeersOnMapAdded(true, 1, 1, ProgramState.MapInitializing, LoadSaveMode.LoadingVars, hostTrackingCurrentGame: true) ||
            MirrorSyncPatches.ShouldResyncPeersOnMapAdded(true, 1, 1, ProgramState.MapInitializing, LoadSaveMode.Inactive, hostTrackingCurrentGame: false) ||
            MirrorSyncPatches.ShouldResyncPeersOnMapAdded(true, 0, 1, ProgramState.Playing, LoadSaveMode.Inactive, hostTrackingCurrentGame: true) ||
            !MirrorSyncPatches.ShouldResyncPeersOnMapAdded(true, 1, 2, ProgramState.MapInitializing, LoadSaveMode.Inactive, hostTrackingCurrentGame: false))
            throw new Exception("ShouldResyncPeersOnMapAdded predicate mismatch");

        // ReconcilePocketMaps updates stale World.pocketMaps references after WorldObjects refresh and prunes orphans
        var homeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var pocketMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var pocketInfo = (MapInfo)RuntimeHelpers.GetUninitializedObject(typeof(MapInfo));
        var oldPmp = (RimWorld.Planet.PocketMapParent)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.PocketMapParent));
        var newPmp = (RimWorld.Planet.PocketMapParent)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.PocketMapParent));
        var orphanPmp = (RimWorld.Planet.PocketMapParent)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.PocketMapParent));
        oldPmp.ID = 77;
        oldPmp.sourceMap = homeMap;
        newPmp.ID = 77;
        newPmp.sourceMap = null;
        orphanPmp.ID = 88;
        orphanPmp.sourceMap = homeMap;
        pocketInfo.parent = newPmp;
        pocketMap.info = pocketInfo;
        var pocketList = new List<RimWorld.Planet.PocketMapParent> { oldPmp, orphanPmp };
        var woList = new List<RimWorld.Planet.WorldObject> { newPmp };
        int pChanges = ThingScribeSerializer.ReconcilePocketMaps(pocketList, woList, [homeMap, pocketMap]);
        if (pChanges < 2 || pocketList.Count != 1 || !ReferenceEquals(pocketList[0], newPmp) || !ReferenceEquals(newPmp.sourceMap, homeMap))
            throw new Exception($"ReconcilePocketMaps mismatch: changes={pChanges}, count={pocketList.Count}");

        // Stale snapshot temp sweep deletes only expired RimCoop snapshot temp files
        string tempDir = Path.Combine(Path.GetTempPath(), $"rimcoop_sweep_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            string staleHost = Path.Combine(tempDir, "rimcoop_host_snap_old.rws");
            string staleMirror = Path.Combine(tempDir, "__rimcoop_mirror_old.rws");
            string freshMirror = Path.Combine(tempDir, "__rimcoop_mirror_fresh.rws");
            string unrelated = Path.Combine(tempDir, "user_save.rws");
            File.WriteAllText(staleHost, "old");
            File.WriteAllText(staleMirror, "old");
            File.WriteAllText(freshMirror, "fresh");
            File.WriteAllText(unrelated, "keep");
            File.SetLastWriteTimeUtc(staleHost, now - TimeSpan.FromMinutes(20));
            File.SetLastWriteTimeUtc(staleMirror, now - TimeSpan.FromMinutes(20));
            File.SetLastWriteTimeUtc(freshMirror, now - TimeSpan.FromMinutes(2));
            File.SetLastWriteTimeUtc(unrelated, now - TimeSpan.FromHours(5));

            int swept = MirrorWorldBootstrap.SweepStaleSnapshotTempFiles(tempDir, TimeSpan.FromMinutes(10), now);
            if (swept != 2 || File.Exists(staleHost) || File.Exists(staleMirror) || !File.Exists(freshMirror) || !File.Exists(unrelated))
                throw new Exception($"SweepStaleSnapshotTempFiles mismatch: swept={swept}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // DeferredPostLongEventScope defers LongEventHandler.ExecuteWhenFinished until Scribe finalize completes
        int deferredRan = 0;
        using (var scope = ThingScribeSerializer.BeginDeferredPostLongEventScope())
        {
            using (var nested = ThingScribeSerializer.BeginDeferredPostLongEventScope())
            {
                LongEventHandler.ExecuteWhenFinished(() => deferredRan++);
                if (deferredRan != 0)
                    throw new Exception("ExecuteWhenFinished must not run mid-Scribe inside DeferredPostLongEventScope");
                nested.MarkSucceeded();
            }
            if (deferredRan != 0)
                throw new Exception("Nested DeferredPostLongEventScope must not flush before outer scope finishes");
            scope.MarkSucceeded();
        }
        if (deferredRan != 1)
            throw new Exception($"DeferredPostLongEventScope must flush once after outer scope succeeds, ran={deferredRan}");

        int abortedRan = 0;
        using (ThingScribeSerializer.BeginDeferredPostLongEventScope())
        {
            LongEventHandler.ExecuteWhenFinished(() => abortedRan++);
        }
        if (abortedRan != 0)
            throw new Exception($"Aborted DeferredPostLongEventScope must discard enqueued actions, ran={abortedRan}");
        LongEventHandler.ForceExecuteToExecuteWhenFinished();
        if (abortedRan != 0)
            throw new Exception($"Aborted DeferredPostLongEventScope left stale callback in queue, ran={abortedRan}");

        // Combat / forcedNormalSpeed time-speed protection (sync + Agent control_time)
        if (HostSyncPublisher.ComputeEffectiveSyncedTimeSpeed(TimeSpeed.Superfast, isEffectivelyPaused: false, forcedNormalSpeed: true) != (byte)TimeSpeed.Normal ||
            HostSyncPublisher.ComputeEffectiveSyncedTimeSpeed(TimeSpeed.Paused, isEffectivelyPaused: true, forcedNormalSpeed: true) != (byte)TimeSpeed.Paused ||
            HostSyncPublisher.ComputeEffectiveSyncedTimeSpeed(TimeSpeed.Superfast, isEffectivelyPaused: false, forcedNormalSpeed: false) != (byte)TimeSpeed.Superfast)
            throw new Exception("ComputeEffectiveSyncedTimeSpeed must clamp speed to Normal during forcedNormalSpeed");

        if (!RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(3, forcedNormalSpeed: true, colonistInActiveDanger: false, forceSpeedOverride: false) ||
            !RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(2, forcedNormalSpeed: false, colonistInActiveDanger: true, forceSpeedOverride: false) ||
            RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(1, forcedNormalSpeed: true, colonistInActiveDanger: true, forceSpeedOverride: false) ||
            RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(0, forcedNormalSpeed: true, colonistInActiveDanger: true, forceSpeedOverride: false) ||
            RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(3, forcedNormalSpeed: false, colonistInActiveDanger: false, forceSpeedOverride: false) ||
            RimCoop.Agent.AgentGameplayActions.ShouldClampAgentSpeedToNormal(3, forcedNormalSpeed: true, colonistInActiveDanger: true, forceSpeedOverride: true))
            throw new Exception("ShouldClampAgentSpeedToNormal predicate mismatch");

        // Custom-pather WorldObjects (e.g. VFEMedieval.MerchantGuild) use compact WORLDMOVE delta instead of full XML fallback
        var hostGuild = (FakeCustomMerchantWorldObject)RuntimeHelpers.GetUninitializedObject(typeof(FakeCustomMerchantWorldObject));
        hostGuild.ID = 24;
        typeof(RimWorld.Planet.WorldObject).GetField("tile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hostGuild, new RimWorld.Planet.PlanetTile(100));
        hostGuild.pather = new FakeCustomWorldPathFollower
        {
            moving = true,
            destTile = new RimWorld.Planet.PlanetTile(120),
            nextTile = new RimWorld.Planet.PlanetTile(101),
            nextTileCostLeft = 350f,
            nextTileCostTotal = 1000f
        };
        var clientGuild = (FakeCustomMerchantWorldObject)RuntimeHelpers.GetUninitializedObject(typeof(FakeCustomMerchantWorldObject));
        clientGuild.ID = 24;
        typeof(RimWorld.Planet.WorldObject).GetField("tile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(clientGuild, new RimWorld.Planet.PlanetTile(99));
        clientGuild.pather = new FakeCustomWorldPathFollower();

        var woHost = (RimWorld.Planet.WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.WorldObjectsHolder));
        var woClient = (RimWorld.Planet.WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.WorldObjectsHolder));
        typeof(RimWorld.Planet.WorldObjectsHolder).GetField("worldObjects", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(woHost, new List<RimWorld.Planet.WorldObject> { hostGuild });
        typeof(RimWorld.Planet.WorldObjectsHolder).GetField("worldObjects", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(woClient, new List<RimWorld.Planet.WorldObject> { clientGuild });

        if (!HostSyncPublisher.TryBuildWorldObjectMovePayload(woHost, out string? customMove) || string.IsNullOrEmpty(customMove))
            throw new Exception("Custom-pather moving WorldObject must produce compact WORLDMOVE payload");
        if (!ClientSyncApplier.TryApplyWorldObjectMovePayload(woClient, customMove) ||
            !clientGuild.pather.moving ||
            clientGuild.pather.destTile.tileId != 120 ||
            clientGuild.pather.nextTile.tileId != 101 ||
            Math.Abs(clientGuild.pather.nextTileCostLeft - 350f) > 0.01f)
            throw new Exception($"Custom-pather WORLDMOVE failed to apply in place: moving={clientGuild.pather.moving}, dest={clientGuild.pather.destTile.tileId}");

        // Host ManageSave rejects overlapping save/load calls while a LongEvent or Scribe pass is active
        if (!RimCoop.Agent.AgentGameplayActions.CanStartSaveOrLoadOperation(anyLongEventActive: false, LoadSaveMode.Inactive) ||
            RimCoop.Agent.AgentGameplayActions.CanStartSaveOrLoadOperation(anyLongEventActive: true, LoadSaveMode.Inactive) ||
            RimCoop.Agent.AgentGameplayActions.CanStartSaveOrLoadOperation(anyLongEventActive: false, LoadSaveMode.LoadingVars))
            throw new Exception("CanStartSaveOrLoadOperation must reject overlapping LongEvent or active Scribe");

        // Mirror Client PawnRenderer silhouette backfill when RenderPawnAt is short-circuited by animation prefixes
        var silGraphic = (Graphic)RuntimeHelpers.GetUninitializedObject(typeof(Graphic_Single));
        var silGraphicData = new GraphicData();
        typeof(GraphicData).GetField("cachedGraphic", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(silGraphicData, silGraphic);
        var silLifeStage = new LifeStageDef { defName = "RimCoopTestSilhouetteStage", silhouetteGraphicData = silGraphicData };
        var silPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        silPawn.def = new ThingDef
        {
            race = new RaceProperties
            {
                intelligence = Intelligence.Humanlike,
                lifeStageAges = new List<LifeStageAge> { new LifeStageAge { def = silLifeStage, minAge = 0f } }
            }
        };
        silPawn.ageTracker = (Pawn_AgeTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_AgeTracker));
        typeof(Pawn_AgeTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(silPawn.ageTracker, silPawn);
        typeof(Pawn_AgeTracker).GetField("cachedLifeStageIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(silPawn.ageTracker, 0);
        var silRenderer = (PawnRenderer)RuntimeHelpers.GetUninitializedObject(typeof(PawnRenderer));
        typeof(PawnRenderer).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(silRenderer, silPawn);
        if (silRenderer.SilhouetteGraphic != null)
            throw new Exception("Uninitialized PawnRenderer must start with null SilhouetteGraphic");
        var silPos = new UnityEngine.Vector3(12f, 0f, 34f);
        if (!TolerantMirrorScribePatches.EnsurePawnSilhouetteDataPopulated(silRenderer, silPawn, silPos) ||
            !ReferenceEquals(silRenderer.SilhouetteGraphic, silGraphic) ||
            silRenderer.SilhouettePos != silPos)
            throw new Exception("EnsurePawnSilhouetteDataPopulated must backfill missing SilhouetteGraphic and SilhouettePos");

        // Bed owner type resolution maps forPrisoners=false to BedOwnerType.Colonist instead of deprecated ForPrisoners=false
        if (!RimCoop.Agent.AgentAdvancedActions.TryResolveDesiredBedOwnerType(new System.Text.Json.Nodes.JsonObject { ["forPrisoners"] = false }, out var resolvedColonist) ||
            resolvedColonist != BedOwnerType.Colonist ||
            !RimCoop.Agent.AgentAdvancedActions.TryResolveDesiredBedOwnerType(new System.Text.Json.Nodes.JsonObject { ["forPrisoners"] = true }, out var resolvedPrisoner) ||
            resolvedPrisoner != BedOwnerType.Prisoner ||
            !RimCoop.Agent.AgentAdvancedActions.TryResolveDesiredBedOwnerType(new System.Text.Json.Nodes.JsonObject { ["forOwnerType"] = "Slave", ["forPrisoners"] = false }, out var resolvedSlave) ||
            resolvedSlave != BedOwnerType.Slave ||
            RimCoop.Agent.AgentAdvancedActions.TryResolveDesiredBedOwnerType(new System.Text.Json.Nodes.JsonObject { ["medical"] = true }, out _))
            throw new Exception("TryResolveDesiredBedOwnerType must map forOwnerType/forPrisoners cleanly to BedOwnerType");

        // Live FactionRelation & defeated signature/application keeps Host->Client hostility in sync without replacing Faction instances
        var fm = new FactionManager();
        var relField = typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var playerFac = new Faction { loadID = 10 };
        var traderFac = new Faction { loadID = 20 };
        relField.SetValue(playerFac, new List<FactionRelation> { new() { other = traderFac, baseGoodwill = 15, kind = FactionRelationKind.Neutral } });
        relField.SetValue(traderFac, new List<FactionRelation> { new() { other = playerFac, baseGoodwill = 15, kind = FactionRelationKind.Neutral } });
        var allFacField = typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        allFacField.SetValue(fm, new List<Faction> { playerFac, traderFac });
        ulong relSigBefore = WorldReferenceBatch.ComputeFactionRelationsSignature(fm);
        int applied = WorldReferenceBatch.ApplyFactionRelationUpdates(
            fm,
            new[] { (20, true) },
            new[] { (10, 20, -100, FactionRelationKind.Hostile), (20, 10, -100, FactionRelationKind.Hostile) },
            maps: null);
        ulong relSigAfter = WorldReferenceBatch.ComputeFactionRelationsSignature(fm);
        if (applied != 3 ||
            relSigBefore == relSigAfter ||
            !traderFac.defeated ||
            playerFac.RelationWith(traderFac).kind != FactionRelationKind.Hostile ||
            playerFac.RelationWith(traderFac).baseGoodwill != -100 ||
            traderFac.RelationWith(playerFac).kind != FactionRelationKind.Hostile)
            throw new Exception($"ApplyFactionRelationUpdates must sync hostility, goodwill, and defeated flags in place (applied={applied})");

        // Mirror Client visual/mod component updates must block local AddHediff/Destroy mutations unless applying remote Host state
        if (!MirrorClientPatches.ShouldBlockMirrorDestroy(isRunningVisualCompTick: false, isRunningModComponentUpdate: true, isApplyingRemote: false) ||
            !MirrorClientPatches.ShouldBlockMirrorDestroy(isRunningVisualCompTick: true, isRunningModComponentUpdate: false, isApplyingRemote: false) ||
            MirrorClientPatches.ShouldBlockMirrorDestroy(isRunningVisualCompTick: true, isRunningModComponentUpdate: true, isApplyingRemote: true) ||
            MirrorClientPatches.ShouldBlockMirrorDestroy(isRunningVisualCompTick: false, isRunningModComponentUpdate: false, isApplyingRemote: false))
            throw new Exception("ShouldBlockMirrorDestroy must guard mirror visual/mod component ticks without blocking Host or remote apply");

        // ColonyStateProtocol round-trip for PawnMedicalCareUpdate & AreaManagerScribe + TrySetPawnMedicalCare/SelfTend emission
        var medPayload = new ColonyStateActionPayload(7L, 3, 11, ColonyStateActionKind.PawnMedicalCareUpdate, 881, (int)MedicalCareCategory.NoMeds, "medCare", "");
        byte[] medWire = ColonyStateProtocol.EncodeColonyStateAction(medPayload);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(medWire, out var medDecoded) ||
            medDecoded.Kind != ColonyStateActionKind.PawnMedicalCareUpdate ||
            medDecoded.TargetId != 881 ||
            medDecoded.IntParam != (int)MedicalCareCategory.NoMeds ||
            medDecoded.DefName != "medCare")
            throw new Exception("PawnMedicalCareUpdate must round-trip cleanly through ColonyStateProtocol");

        var areaPayload = new ColonyStateActionPayload(7L, 2, 12, ColonyStateActionKind.AreaManagerScribe, -1, 0, "", "<areas />");
        byte[] areaWire = ColonyStateProtocol.EncodeColonyStateAction(areaPayload);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(areaWire, out var areaDecoded) ||
            areaDecoded.Kind != ColonyStateActionKind.AreaManagerScribe ||
            areaDecoded.MapId != 2 ||
            areaDecoded.XmlPayload != "<areas />")
            throw new Exception("AreaManagerScribe must round-trip cleanly through ColonyStateProtocol");

        var carePawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        carePawn.thingIDNumber = 999;
        carePawn.playerSettings = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
        carePawn.playerSettings.medCare = MedicalCareCategory.Best;
        carePawn.playerSettings.selfTend = false;
        var emitted = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string DefName)>();
        var prevEmit = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, defName, _) =>
            emitted.Add((kind, targetId, intParam, defName));
        try
        {
            ColonyStateSync.TrySetPawnMedicalCare(carePawn, MedicalCareCategory.HerbalOrWorse);
            ColonyStateSync.TrySetPawnSelfTend(carePawn, false);
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit;
        }
        if (carePawn.playerSettings.medCare != MedicalCareCategory.HerbalOrWorse ||
            emitted.Count != 2 ||
            emitted[0] != (ColonyStateActionKind.PawnMedicalCareUpdate, 999, (int)MedicalCareCategory.HerbalOrWorse, "medCare") ||
            emitted[1] != (ColonyStateActionKind.PawnMedicalCareUpdate, 999, 0, "selfTend"))
            throw new Exception($"TrySetPawnMedicalCare/SelfTend must mutate and emit PawnMedicalCareUpdate (count={emitted.Count})");
        // Also verify MedicalCareCategory (byte) & HostilityResponseMode (int) enum validation + PlaySettingsToggleSync / StorageGroups round-trip
        if (!Enum.IsDefined(typeof(MedicalCareCategory), (byte)MedicalCareCategory.NoMeds) ||
            Enum.IsDefined(typeof(MedicalCareCategory), (byte)255) ||
            !Enum.IsDefined(typeof(HostilityResponseMode), (int)HostilityResponseMode.Attack) ||
            Enum.IsDefined(typeof(HostilityResponseMode), 255))
            throw new Exception("MedicalCareCategory and HostilityResponseMode enum validation must match underlying types without throwing");

        var prevEmit2 = UniversalConfigDialogRelay.TestEmitOverride;
        var emitted2 = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string DefName)>();
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, defName, _) =>
            emitted2.Add((kind, targetId, intParam, defName));
        try
        {
            ColonyStateSync.TrySetPawnHostilityResponse(carePawn, HostilityResponseMode.Flee);
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit2;
        }
        if (carePawn.playerSettings.hostilityResponse != HostilityResponseMode.Flee ||
            emitted2.Count != 1 ||
            emitted2[0] != (ColonyStateActionKind.PawnMedicalCareUpdate, 999, (int)HostilityResponseMode.Flee, "hostility"))
            throw new Exception($"TrySetPawnHostilityResponse must mutate and emit hostility update (count={emitted2.Count})");

        var psPayload = new ColonyStateActionPayload(9L, -1, 15, ColonyStateActionKind.PlaySettingsToggleSync, 0, 3, "", "");
        byte[] psWire = ColonyStateProtocol.EncodeColonyStateAction(psPayload);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(psWire, out var psDecoded) ||
            psDecoded.Kind != ColonyStateActionKind.PlaySettingsToggleSync ||
            psDecoded.IntParam != 3)
            throw new Exception("PlaySettingsToggleSync must round-trip cleanly through ColonyStateProtocol");

        var sgMsg = new MapSubstateScribeMessage(9L, 4, MapSubstateKind.StorageGroups, "<groups />");
        byte[] sgWire = SyncWireCodec.EncodeMapSubstateScribe(sgMsg);
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(sgWire, out var sgDecoded) || sgDecoded == null ||
            sgDecoded.Kind != MapSubstateKind.StorageGroups ||
            sgDecoded.MapId != 4 ||
            sgDecoded.XmlPayload != "<groups />")
            throw new Exception("MapSubstateKind.StorageGroups must round-trip cleanly through SyncWireCodec");

        // Verify PathEndMode (byte-backed) enum check and IdeoManagerScribe round-trip
        if (!Enum.IsDefined(typeof(Verse.AI.PathEndMode), (byte)Verse.AI.PathEndMode.OnCell) ||
            Enum.IsDefined(typeof(Verse.AI.PathEndMode), (byte)255))
            throw new Exception("PathEndMode byte-backed enum validation must succeed without throwing");

        var ideoPayload = new ColonyStateActionPayload(9L, -1, 16, ColonyStateActionKind.IdeoManagerScribe, 0, 0, "", "<ideos />");
        byte[] ideoWire = ColonyStateProtocol.EncodeColonyStateAction(ideoPayload);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(ideoWire, out var ideoDecoded) ||
            ideoDecoded.Kind != ColonyStateActionKind.IdeoManagerScribe ||
            ideoDecoded.XmlPayload != "<ideos />")
            throw new Exception("IdeoManagerScribe must round-trip cleanly through ColonyStateProtocol");
    }

    internal static void Round1Fixes()
    {
        // 1. Live CLR reflection audit across core relay/sync classes: ZERO static MemberInfo fields may resolve to null.
        Type[] auditedTypes =
        [
            typeof(ColonyStateSync),
            typeof(GenericITabCompSync),
            typeof(ContainerFishingPortalSync),
            typeof(GlobalAndDlcDialogSync),
            typeof(ColonyDialogAndCaravanSync),
            typeof(RenameAndAnimalSync),
            typeof(RitualAndLaunchSync),
            typeof(UniversalGizmoSliderSync),
            typeof(UniversalFilterRelay),
            typeof(UniversalPawnTableSync),
            typeof(ClientSyncApplier),
            typeof(HostSyncPublisher),
            typeof(ThingScribeSerializer),
            typeof(WorldEventSync),
            typeof(RemotePromptBridge),
            typeof(RemoteActionContext),
            typeof(UniversalActionRelay)
        ];
        var nullBindings = new List<string>();
        foreach (var t in auditedTypes)
        {
            foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!f.IsInitOnly) continue;
                if (!typeof(MemberInfo).IsAssignableFrom(f.FieldType)) continue;
                if (f.GetValue(null) == null)
                    nullBindings.Add($"{t.Name}.{f.Name}");
            }
        }
        if (nullBindings.Count > 0)
            throw new Exception("Static reflection bindings resolved to null: " + string.Join(", ", nullBindings));

        // 2. RemotePromptProtocol allows MapId == -1 for FloatMenuOpen & SliderOpen (ChoiceLetter / WorldObject prompts) and rejects -2.
        var fmMapless = new RemoteFloatMenuOpen(
            HostEpoch: 5L,
            PromptSessionId: 77L,
            MapId: -1,
            TargetThingIds: Array.Empty<int>(),
            Title: "WorldChoice",
            Options: [new RemoteMenuOptionDto("Confirm", false, "")]);
        byte[] fmWire = RemotePromptProtocol.EncodeFloatMenuOpen(fmMapless);
        if (!RemotePromptProtocol.TryDecodeFloatMenuOpen(fmWire, out var fmDec) || fmDec == null || fmDec.MapId != -1 || fmDec.Options.Length != 1)
            throw new Exception("RemoteFloatMenuOpen with MapId=-1 must round-trip cleanly");

        bool fmBadThrew = false;
        try { RemotePromptProtocol.EncodeFloatMenuOpen(fmMapless with { MapId = -2 }); }
        catch (ArgumentOutOfRangeException) { fmBadThrew = true; }
        if (!fmBadThrew) throw new Exception("RemoteFloatMenuOpen must still reject MapId < -1");

        var slMapless = new RemoteSliderOpen(
            HostEpoch: 5L,
            PromptSessionId: 78L,
            MapId: -1,
            TargetThingIds: Array.Empty<int>(),
            From: 1,
            To: 10,
            StartingValue: 3,
            RoundTo: 1f,
            ExtraBottomSpace: 0f,
            FormatTemplate: "{0}",
            SampleValues: Array.Empty<int>(),
            SampleTexts: Array.Empty<string>());
        byte[] slWire = RemotePromptProtocol.EncodeSliderOpen(slMapless);
        if (!RemotePromptProtocol.TryDecodeSliderOpen(slWire, out var slDec) || slDec == null || slDec.MapId != -1 || slDec.StartingValue != 3)
            throw new Exception("RemoteSliderOpen with MapId=-1 must round-trip cleanly");

        bool slBadThrew = false;
        try { RemotePromptProtocol.EncodeSliderOpen(slMapless with { MapId = -2 }); }
        catch (ArgumentOutOfRangeException) { slBadThrew = true; }
        if (!slBadThrew) throw new Exception("RemoteSliderOpen must still reject MapId < -1");

        // 3. UniversalIntentProtocol allows MapId == -1 for WorldObject GizmoInvoke and rejects MapId == -2.
        var woGizmo = new GizmoInvokePayload(
            HostEpoch: 9L,
            MapId: -1,
            Sequence: 3,
            SelectedThingIds: [42],
            GizmoTypeName: "RimWorld.Command_Settle",
            GizmoLabel: "Settle",
            GizmoOrder: 0f,
            HasTarget: false,
            TargetCellX: 0,
            TargetCellZ: 0,
            TargetThingId: -1);
        byte[] woWire = UniversalIntentProtocol.EncodeGizmo(woGizmo);
        if (!UniversalIntentProtocol.TryDecodeGizmo(woWire, out var woDec) || woDec.MapId != -1 || woDec.SelectedThingIds.Length != 1 || woDec.SelectedThingIds[0] != 42)
            throw new Exception("GizmoInvokePayload with MapId=-1 (WorldObject) must round-trip cleanly");

        bool woBadThrew = false;
        try { UniversalIntentProtocol.EncodeGizmo(woGizmo with { MapId = -2 }); }
        catch (ArgumentOutOfRangeException) { woBadThrew = true; }
        if (!woBadThrew) throw new Exception("GizmoInvokePayload must reject MapId < -1");

        // 4. UniversalConfigDialogRelay.RecordAppliedConfigHash + ResetSessionTracking (fixes A->B->A->B drop).
        UniversalConfigDialogRelay.ResetSessionTracking();
        ulong hashA = UniversalConfigDialogRelay.ComputeConfigHash(ColonyStateActionKind.AutoSlaughterScribe, 1, "", "<a/>");
        ulong hashB = UniversalConfigDialogRelay.ComputeConfigHash(ColonyStateActionKind.AutoSlaughterScribe, 1, "", "<b/>");
        if (hashA == hashB) throw new Exception("Distinct config XML payloads must hash differently");
        UniversalConfigDialogRelay.RecordAppliedConfigHash(ColonyStateActionKind.AutoSlaughterScribe, 1, "", "<a/>");
        var lastHashField = typeof(UniversalConfigDialogRelay).GetField("LastConfigHash", BindingFlags.Static | BindingFlags.NonPublic);
        var lastHashDict = lastHashField?.GetValue(null) as System.Collections.IDictionary;
        if (lastHashDict == null || lastHashDict.Count != 1)
            throw new Exception("RecordAppliedConfigHash must update LastConfigHash");
        UniversalConfigDialogRelay.ResetSessionTracking();
        if (lastHashDict.Count != 0)
            throw new Exception("ResetSessionTracking must clear LastConfigHash");

        // 5. WorldEventSync.ComputeQuestManagerSignature tracks hiddenInUI changes (#7 item 22).
        var qm = (QuestManager)RuntimeHelpers.GetUninitializedObject(typeof(QuestManager));
        var questsField = typeof(QuestManager).GetField("allQuests", BindingFlags.Instance | BindingFlags.NonPublic);
        var q1 = (Quest)RuntimeHelpers.GetUninitializedObject(typeof(Quest));
        q1.id = 101;
        q1.acceptanceTick = 10;
        q1.acceptanceExpireTick = -1;
        q1.dismissed = false;
        q1.hiddenInUI = false;
        questsField!.SetValue(qm, new List<Quest> { q1 });
        ulong sigBefore = WorldEventSync.ComputeQuestManagerSignature(qm);
        q1.hiddenInUI = true;
        ulong sigAfter = WorldEventSync.ComputeQuestManagerSignature(qm);
        if (sigBefore == sigAfter)
            throw new Exception("ComputeQuestManagerSignature must detect Quest.hiddenInUI mutations");

        // 6. GenericITabCompSync allows ITab_ContentsGenepackHolder while still excluding ITab_Storage (#7 item 4).
        if (GenericITabCompSync.IsExcludedITabType(typeof(ITab_ContentsGenepackHolder)))
            throw new Exception("ITab_ContentsGenepackHolder must not be excluded by GenericITabCompSync");
        if (!GenericITabCompSync.IsExcludedITabType(typeof(ITab_Storage)))
            throw new Exception("ITab_Storage must remain excluded by GenericITabCompSync");

        // 7. ComputeBillStackSignature detects Bill_Medical suspend, reorder, and xenogerm changes (#7 items 1 & 2).
        var stack = new BillStack(null);
        var b1 = (Bill_Medical)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Medical));
        b1.recipe = new RecipeDef { defName = "Anesthetize" };
        var b2 = (Bill_Medical)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Medical));
        b2.recipe = new RecipeDef { defName = "ImplantXenogerm" };
        stack.Bills.Add(b1);
        stack.Bills.Add(b2);
        ulong bs1 = ColonyStateSync.ComputeBillStackSignature(stack);
        b1.suspended = true;
        ulong bs2 = ColonyStateSync.ComputeBillStackSignature(stack);
        var fakeXeno = (Xenogerm)RuntimeHelpers.GetUninitializedObject(typeof(Xenogerm));
        fakeXeno.thingIDNumber = 777;
        b2.xenogerm = fakeXeno;
        ulong bs3 = ColonyStateSync.ComputeBillStackSignature(stack);
        if (bs1 == bs2 || bs2 == bs3)
            throw new Exception("ComputeBillStackSignature must detect Bill_Medical suspend and xenogerm assignment");

        // 8. ReconcilePawnAreaReferences rebinds detached Pawn Area instances by Area.ID (#7 item 17).
        var fakeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var areaMgr = (AreaManager)RuntimeHelpers.GetUninitializedObject(typeof(AreaManager));
        var liveArea = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        var staleArea = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        liveArea.ID = 55;
        staleArea.ID = 55;
        typeof(AreaManager).GetField("areas", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(areaMgr, new List<Area> { liveArea });
        fakeMap.areaManager = areaMgr;

        var areaPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        areaPawn.playerSettings = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
        var allowedAreasField = typeof(Pawn_PlayerSettings).GetField("allowedAreas", BindingFlags.Instance | BindingFlags.NonPublic);
        var allowedDict = new Dictionary<Map, Area> { [fakeMap] = staleArea };
        allowedAreasField!.SetValue(areaPawn.playerSettings, allowedDict);

        int reboundAreas = ClientSyncApplier.ReconcilePawnAreaReferences(fakeMap, new List<Pawn> { areaPawn });
        if (reboundAreas != 1 || !ReferenceEquals(allowedDict[fakeMap], liveArea))
            throw new Exception($"ReconcilePawnAreaReferences must rebind detached Area by ID (rebound={reboundAreas})");

        // 9. StorageSettings batch suppression depth never leaks on exception (#9 Bug #2).
        var batchPre = typeof(ColonyStateSync).GetMethod("StorageSettingsBatch_Prefix", BindingFlags.Static | BindingFlags.NonPublic);
        var batchFin = typeof(ColonyStateSync).GetMethod("StorageSettingsBatch_Finalizer", BindingFlags.Static | BindingFlags.NonPublic);
        var depthField = typeof(ColonyStateSync).GetField("_storageSettingsSuppressDepth", BindingFlags.Static | BindingFlags.NonPublic);
        if (batchPre == null || batchFin == null || depthField == null)
            throw new Exception("StorageSettings batch coalescer members missing");
        batchPre.Invoke(null, null);
        batchPre.Invoke(null, null);
        if ((int)depthField.GetValue(null)! != 2)
            throw new Exception("StorageSettings batch depth must track nested calls");
        batchFin.Invoke(null, [new InvalidOperationException("simulated")]);
        batchFin.Invoke(null, [null]);
        if ((int)depthField.GetValue(null)! != 0)
            throw new Exception("StorageSettings batch depth must unwind cleanly to 0 even after exception");
    }

    internal static void Round2Fixes()
    {
        // 1. RemoteLocalGizmoReplay allows MapId == -1 (WorldObject gizmos like Split/Rename Caravan) and rejects MapId == -2 (#17.2).
        var woReplay = new RemoteLocalGizmoReplay(
            HostEpoch: 11L,
            MapId: -1,
            SelectedThingIds: [77],
            GizmoTypeName: "Verse.Command_Action",
            GizmoLabel: "Split",
            GizmoOrder: 10f,
            IsRightClick: false,
            RightClickOptionIndex: -1,
            RightClickOptionLabel: "",
            CommandKey: 12345L,
            OptionKey: 0L,
            LanguageKey: 99L);
        byte[] woReplayWire = RemotePromptProtocol.EncodeLocalGizmoReplay(woReplay);
        if (!RemotePromptProtocol.TryDecodeLocalGizmoReplay(woReplayWire, out var woReplayDec) ||
            woReplayDec == null || woReplayDec.MapId != -1 || woReplayDec.SelectedThingIds.Length != 1 || woReplayDec.SelectedThingIds[0] != 77 ||
            woReplayDec.CommandKey != 12345L)
            throw new Exception("RemoteLocalGizmoReplay with MapId=-1 must round-trip cleanly");

        bool badReplayThrew = false;
        try { RemotePromptProtocol.EncodeLocalGizmoReplay(woReplay with { MapId = -2 }); }
        catch (ArgumentOutOfRangeException) { badReplayThrew = true; }
        if (!badReplayThrew)
            throw new Exception("RemoteLocalGizmoReplay must reject MapId < -1");

        // 2. ReconcilePawnAreaReferences wraps mutations inside MirrorSyncRuntime.RunAsRemoteApply (#17.1).
        var fakeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var areaMgr = (AreaManager)RuntimeHelpers.GetUninitializedObject(typeof(AreaManager));
        var liveArea = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        var staleArea = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        liveArea.ID = 88;
        staleArea.ID = 88;
        typeof(AreaManager).GetField("areas", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(areaMgr, new List<Area> { liveArea });
        fakeMap.areaManager = areaMgr;
        var areaPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        areaPawn.playerSettings = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
        var allowedAreasField = typeof(Pawn_PlayerSettings).GetField("allowedAreas", BindingFlags.Instance | BindingFlags.NonPublic)!;
        allowedAreasField.SetValue(areaPawn.playerSettings, new Dictionary<Map, Area> { [fakeMap] = staleArea });

        long genBefore = MirrorSyncRuntime.RemoteApplyGeneration;
        int rebound = ClientSyncApplier.ReconcilePawnAreaReferences(fakeMap, new List<Pawn> { areaPawn });
        if (rebound != 1 || MirrorSyncRuntime.RemoteApplyGeneration <= genBefore || MirrorSyncRuntime.IsApplyingRemote)
            throw new Exception($"ReconcilePawnAreaReferences must execute inside RunAsRemoteApply and unwind cleanly (rebound={rebound}, genBefore={genBefore}, genAfter={MirrorSyncRuntime.RemoteApplyGeneration})");

        // 3. Caravan Gear & Abandon HostOnly [RimCoopSync] attributes present (#19.3, #19.4).
        var gearExec = typeof(ColonyDialogAndCaravanSync).GetMethod(nameof(ColonyDialogAndCaravanSync.ExecuteCaravanGearActionOnHost), BindingFlags.Static | BindingFlags.Public);
        var abandonExec = typeof(ColonyDialogAndCaravanSync).GetMethod(nameof(ColonyDialogAndCaravanSync.ExecuteCaravanAbandonItemsOnHost), BindingFlags.Static | BindingFlags.Public);
        var gearAttr = gearExec?.GetCustomAttribute<RimCoopSyncAttribute>();
        var abandonAttr = abandonExec?.GetCustomAttribute<RimCoopSyncAttribute>();
        if (gearAttr?.Mode != RelayMode.HostOnly || abandonAttr?.Mode != RelayMode.HostOnly)
            throw new Exception("ExecuteCaravanGearActionOnHost and ExecuteCaravanAbandonItemsOnHost must carry [RimCoopSync(RelayMode.HostOnly)]");

        // 4. Royalty SetTitle host refresh callback is wired through UniversalActionRelay (single patch site).
        var onRoyaltyHost = typeof(ColonyStateSync).GetMethod(nameof(ColonyStateSync.OnRoyaltyTitleChangedOnHost), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (onRoyaltyHost == null)
            throw new Exception("ColonyStateSync.OnRoyaltyTitleChangedOnHost must exist");
        bool hasLifecycleCallbacks = typeof(UniversalActionRelay)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(m => m.Name == nameof(UniversalActionRelay.Register) &&
                      m.GetParameters().Any(p => p.Name == "afterHostExecute" && p.ParameterType == typeof(Action<object?, object?[]?>)) &&
                      m.GetParameters().Any(p => p.Name == "afterRemoteApply" && p.ParameterType == typeof(Action<object?, object?[]?>)));
        if (!hasLifecycleCallbacks)
            throw new Exception("UniversalActionRelay.Register must support afterHostExecute and afterRemoteApply callbacks");

        // 5. beCarriedIfSick PawnMedicalCareUpdate round-trips with MapId == -1 (#19.5).
        var sickAct = new ColonyStateActionPayload(9L, -1, 4, ColonyStateActionKind.PawnMedicalCareUpdate, 4321, 1, "beCarriedIfSick", "");
        byte[] sickWire = ColonyStateProtocol.EncodeColonyStateAction(sickAct);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(sickWire, out var sickDec) ||
            sickDec.MapId != -1 || sickDec.TargetId != 4321 || sickDec.IntParam != 1 || sickDec.DefName != "beCarriedIfSick")
            throw new Exception("beCarriedIfSick PawnMedicalCareUpdate must round-trip cleanly with MapId=-1");

        // 6. UniversalActionRelay.TryApplyAction accepts sourcePeerId (#19.6).
        var tryApply = typeof(UniversalActionRelay).GetMethod("TryApplyAction", BindingFlags.Static | BindingFlags.NonPublic);
        if (tryApply == null || tryApply.GetParameters().Length != 3 || tryApply.GetParameters()[2].ParameterType != typeof(int))
            throw new Exception("UniversalActionRelay.TryApplyAction must accept (in ColonyStateActionPayload, bool isHost, int sourcePeerId)");

        // 7. Xenogerm confirmation Dialog_MessageBox rebinds BOTH buttonAAction and acceptAction (#19.1).
        var xenoField = typeof(ColonyStateSync).GetField("_activeXenogermConfirm", BindingFlags.Static | BindingFlags.NonPublic)!;
        var deferredPostfix = typeof(ColonyStateSync).GetMethod("WindowStack_Add_DeferredPrompts_Postfix", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dummyXeno = (Xenogerm)RuntimeHelpers.GetUninitializedObject(typeof(Xenogerm));
        var dummyTarget = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var origAction = new Action(() => { });
        var xenoBox = (Dialog_MessageBox)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));
        xenoBox.buttonAAction = origAction;
        xenoBox.acceptAction = origAction;
        try
        {
            xenoField.SetValue(null, ((Xenogerm, Pawn)?)(dummyXeno, dummyTarget));
            deferredPostfix.Invoke(null, [xenoBox]);
        }
        finally
        {
            xenoField.SetValue(null, null);
        }
        if (ReferenceEquals(xenoBox.buttonAAction, origAction) || ReferenceEquals(xenoBox.acceptAction, origAction) ||
            !ReferenceEquals(xenoBox.buttonAAction, xenoBox.acceptAction))
            throw new Exception("_activeXenogermConfirm must rebind BOTH buttonAAction and acceptAction to the synced relay delegate");
    }

    private sealed class SyntheticModForbidDesignator : Designator_Forbid { }

    internal static void Round3Fixes()
    {
        // 1. #27.1: MapSubstateKind.Plans wire round-trip, ComputePlansSignature, Plan copy/paste designators & Plan HostOnly relay.
        var planMsg = new MapSubstateScribeMessage(15L, 2, MapSubstateKind.Plans, "<planManager />");
        byte[] planWire = SyncWireCodec.EncodeMapSubstateScribe(planMsg);
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(planWire, out var planDec) ||
            planDec == null || planDec.Kind != MapSubstateKind.Plans || planDec.MapId != 2 || planDec.XmlPayload != "<planManager />")
            throw new Exception("MapSubstateKind.Plans must round-trip cleanly through SyncWireCodec");

        var pm = (PlanManager)RuntimeHelpers.GetUninitializedObject(typeof(PlanManager));
        var planObj = (Plan)RuntimeHelpers.GetUninitializedObject(typeof(Plan));
        typeof(Plan).GetField("ID", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(planObj, 7);
        typeof(Plan).GetField("cells", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(planObj, new List<IntVec3> { new(10, 0, 12) });
        planObj.label = "Plan A";
        typeof(PlanManager).GetField("allPlans", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pm, new List<Plan> { planObj });
        ulong pSig1 = HostSyncPublisher.ComputePlansSignature(pm);
        typeof(Plan).GetField("hidden", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(planObj, true);
        ulong pSig2 = HostSyncPublisher.ComputePlansSignature(pm);
        ((List<IntVec3>)typeof(Plan).GetField("cells", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(planObj)!).Add(new IntVec3(11, 0, 12));
        ulong pSig3 = HostSyncPublisher.ComputePlansSignature(pm);
        if (pSig1 == pSig2 || pSig2 == pSig3)
            throw new Exception("ComputePlansSignature must detect hidden and cell mutations");

        var copySel = (Designator_Plan_CopySelection)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Plan_CopySelection));
        var copyDes = (Designator_Plan_Copy)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Plan_Copy));
        var pasteDes = (Designator_Plan_CopySelectionPaste)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Plan_CopySelectionPaste));
        if (!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(copySel))
            throw new Exception("Designator_Plan_CopySelection must be treated as client-local read-only");
        if (!UniversalIntentPatches.IsExpandableBlueprintDesignator(copyDes) ||
            !UniversalIntentPatches.IsExpandableBlueprintDesignator(pasteDes))
            throw new Exception("Designator_Plan_Copy and Designator_Plan_CopySelectionPaste must be expandable");

        var planExecAttr = typeof(RenameAndAnimalSync)
            .GetMethod(nameof(RenameAndAnimalSync.ExecutePlanActionOnHost), BindingFlags.Static | BindingFlags.Public)?
            .GetCustomAttribute<RimCoopSyncAttribute>();
        if (planExecAttr?.Mode != RelayMode.HostOnly)
            throw new Exception("ExecutePlanActionOnHost must carry [RimCoopSync(RelayMode.HostOnly)]");

        // 2. #27.2: DesignatorInvokePayload optional StyleDef/StyleOverridden/SourcePreceptId/GlowerColorOverride wire round-trip.
        var baseBuild = new DesignatorInvokePayload(
            21L, 0, 1, typeof(Designator_Build).FullName!, "StandingLamp", "Steel", 1, -1, [new GridCell(5, 6)]);
        byte[] baseWire = UniversalIntentProtocol.EncodeDesignator(baseBuild);
        if (!UniversalIntentProtocol.TryDecodeDesignator(baseWire, out var baseDec) ||
            baseDec.StyleDefName != "" || baseDec.StyleOverridden || baseDec.SourcePreceptId != -1 || baseDec.HasGlowerColorOverride)
            throw new Exception("Default DesignatorInvokePayload must decode with empty style/glower fields");

        var styledBuild = baseBuild with
        {
            StyleDefName = "Morbid_StandingLamp",
            StyleOverridden = true,
            SourcePreceptId = 42,
            HasGlowerColorOverride = true,
            GlowerColorR = 255,
            GlowerColorG = 128,
            GlowerColorB = 64
        };
        byte[] styledWire = UniversalIntentProtocol.EncodeDesignator(styledBuild);
        if (styledWire.Length <= baseWire.Length)
            throw new Exception("Styled DesignatorInvokePayload must append optional extension block");
        if (!UniversalIntentProtocol.TryDecodeDesignator(styledWire, out var styledDec) ||
            styledDec.StyleDefName != "Morbid_StandingLamp" || !styledDec.StyleOverridden ||
            styledDec.SourcePreceptId != 42 || !styledDec.HasGlowerColorOverride ||
            styledDec.GlowerColorR != 255 || styledDec.GlowerColorG != 128 || styledDec.GlowerColorB != 64)
            throw new Exception("Styled DesignatorInvokePayload must round-trip style/precept/glowerColor cleanly");

        // 3. #27.3 & #27.4: HostOnly [RimCoopSync] attributes for ContentsDropToLoad and Gravship HUD actions.
        var dropLoadAttr = typeof(ContainerFishingPortalSync)
            .GetMethod(nameof(ContainerFishingPortalSync.ExecuteContentsDropToLoadOnHost), BindingFlags.Static | BindingFlags.Public)?
            .GetCustomAttribute<RimCoopSyncAttribute>();
        if (dropLoadAttr?.Mode != RelayMode.HostOnly)
            throw new Exception("ExecuteContentsDropToLoadOnHost must carry [RimCoopSync(RelayMode.HostOnly)]");

        foreach (string gravMethod in new[]
        {
            nameof(RitualAndLaunchSync.ExecuteMoveGravshipOnHost),
            nameof(RitualAndLaunchSync.ExecuteConfirmGravshipLandingOnHost),
            nameof(RitualAndLaunchSync.ExecuteAbortGravshipLandingOnHost)
        })
        {
            var gAttr = typeof(RitualAndLaunchSync)
                .GetMethod(gravMethod, BindingFlags.Static | BindingFlags.Public)?
                .GetCustomAttribute<RimCoopSyncAttribute>();
            if (gAttr?.Mode != RelayMode.HostOnly)
                throw new Exception($"{gravMethod} must carry [RimCoopSync(RelayMode.HostOnly)]");
        }

        // 4. #28.3: GridDeltaKind extensions (TerrainRemoveTopLayer, TempTerrain, TempTerrainRemove, TerrainColor) wire round-trip.
        var gridBatch = new GridDeltaBatchMessage(33L, 0,
        [
            new GridDeltaEntry(4, 5, GridDeltaKind.TerrainRemoveTopLayer, "", 0f, false),
            new GridDeltaEntry(6, 7, GridDeltaKind.TempTerrain, "WaxedFloor", 0f, false),
            new GridDeltaEntry(8, 9, GridDeltaKind.TempTerrainRemove, "", 0f, true),
            new GridDeltaEntry(10, 11, GridDeltaKind.TerrainColor, "Structure_Red", 0f, false)
        ]);
        byte[] gridWire = SyncWireCodec.EncodeGridDeltaBatch(gridBatch);
        if (!SyncWireCodec.TryDecodeGridDeltaBatch(gridWire, out var gridDec) ||
            gridDec == null || gridDec.Changes.Count != 4 ||
            gridDec.Changes[0].Kind != GridDeltaKind.TerrainRemoveTopLayer ||
            gridDec.Changes[1].Kind != GridDeltaKind.TempTerrain || gridDec.Changes[1].DefName != "WaxedFloor" ||
            gridDec.Changes[2].Kind != GridDeltaKind.TempTerrainRemove || !gridDec.Changes[2].BoolValue ||
            gridDec.Changes[3].Kind != GridDeltaKind.TerrainColor || gridDec.Changes[3].DefName != "Structure_Red")
            throw new Exception("New TerrainGrid GridDeltaKind entries must round-trip cleanly");

        // 5. #28.4: TradeDeal_TryExecute_HostPostfix exists on ColonyStateSync.
        if (typeof(ColonyStateSync).GetMethod("TradeDeal_TryExecute_HostPostfix", BindingFlags.Static | BindingFlags.NonPublic) == null)
            throw new Exception("TradeDeal_TryExecute_HostPostfix must exist");

        // 6. #30.1: Subclass IsAssignableFrom fallback & safe core parameterless-ctor fallback for Designator_Forbid/Unforbid.
        var forbidPayload = new DesignatorInvokePayload(
            1L, 0, 1, typeof(Designator_Forbid).FullName!, "", "", 0, -1, [new GridCell(1, 1)]);
        var modSub = (Designator)RuntimeHelpers.GetUninitializedObject(typeof(SyntheticModForbidDesignator));
        var matchedSub = NativeUniversalExecutors.MatchDesignatorByTypeFallback([modSub], forbidPayload);
        if (!ReferenceEquals(matchedSub, modSub))
            throw new Exception("MatchDesignatorByTypeFallback must match mod subclass of Designator_Forbid");

        var coreForbid = NativeUniversalExecutors.TryCreateCoreParameterlessDesignator(typeof(Designator_Forbid).FullName);
        var coreUnforbid = NativeUniversalExecutors.TryCreateCoreParameterlessDesignator(typeof(Designator_Unforbid).FullName);
        var rejectedMod = NativeUniversalExecutors.TryCreateCoreParameterlessDesignator(typeof(SyntheticModForbidDesignator).FullName);
        var rejectedPlace = NativeUniversalExecutors.TryCreateCoreParameterlessDesignator(typeof(Designator_Build).FullName);
        if (coreForbid is not Designator_Forbid || coreUnforbid is not Designator_Unforbid ||
            rejectedMod != null || rejectedPlace != null)
            throw new Exception("TryCreateCoreParameterlessDesignator must instantiate core non-place designators and reject mod/place types");
    }

    internal static void Round4Fixes()
    {
        // 1. #36.1: RemoteMessageBoxOpen & RemoteMessageBoxResponse wire round-trip + RemotePromptManager lifecycle.
        var boxOpen = new RemoteMessageBoxOpen(
            HostEpoch: 44L,
            PromptSessionId: 901L,
            MapId: -1,
            TargetThingIds: [12, 34],
            Text: "Confirm ripscan?",
            Title: "Warning",
            ButtonAText: "Confirm",
            ButtonBText: "GoBack",
            ButtonADestructive: true,
            HasButtonB: true,
            HasCancelAction: true);
        byte[] boxOpenWire = RemotePromptProtocol.EncodeMessageBoxOpen(boxOpen);
        if (!RemotePromptProtocol.TryDecodeMessageBoxOpen(boxOpenWire, out var boxOpenDec) ||
            boxOpenDec == null || boxOpenDec.MapId != -1 || boxOpenDec.TargetThingIds.Length != 2 ||
            boxOpenDec.Text != "Confirm ripscan?" || !boxOpenDec.ButtonADestructive || !boxOpenDec.HasButtonB)
            throw new Exception("RemoteMessageBoxOpen must round-trip cleanly including MapId=-1");

        bool badBoxMapThrew = false;
        try { RemotePromptProtocol.EncodeMessageBoxOpen(boxOpen with { MapId = -2 }); }
        catch (ArgumentOutOfRangeException) { badBoxMapThrew = true; }
        if (!badBoxMapThrew)
            throw new Exception("RemoteMessageBoxOpen must reject MapId < -1");

        for (byte choice = 0; choice <= 2; choice++)
        {
            var resp = new RemoteMessageBoxResponse(44L, 901L, choice);
            byte[] respWire = RemotePromptProtocol.EncodeMessageBoxResponse(resp);
            if (!RemotePromptProtocol.TryDecodeMessageBoxResponse(respWire, out var respDec) ||
                respDec.HostEpoch != 44L || respDec.PromptSessionId != 901L || respDec.Choice != choice)
                throw new Exception($"RemoteMessageBoxResponse choice={choice} failed round-trip");
        }
        bool badChoiceThrew = false;
        try { RemotePromptProtocol.EncodeMessageBoxResponse(new RemoteMessageBoxResponse(44L, 901L, 3)); }
        catch (ArgumentOutOfRangeException) { badChoiceThrew = true; }
        if (!badChoiceThrew)
            throw new Exception("RemoteMessageBoxResponse must reject Choice > 2");

        var mgr = new RemotePromptManager();
        mgr.BindHostEpoch(44L);
        int ranA = 0, ranB = 0, ranC = 0;
        long sidA = mgr.RegisterMessageBox(7, 44L, 0, [5], () => ranA++, () => ranB++, () => ranC++, 1000L);
        if (mgr.TryConsumeMessageBox(8, new RemoteMessageBoxResponse(44L, sidA, 0), 1010L, out _, out _))
            throw new Exception("Wrong peer must not consume MessageBox session");
        if (!mgr.TryConsumeMessageBox(7, new RemoteMessageBoxResponse(44L, sidA, 0), 1010L, out var tgtA, out var actA) ||
            tgtA.MapId != 0 || actA == null)
            throw new Exception("Owner peer must consume MessageBox ButtonA session");
        actA();
        if (ranA != 1 || ranB != 0 || ranC != 0)
            throw new Exception("MessageBox ButtonA must invoke only buttonAAction");
        if (mgr.TryConsumeMessageBox(7, new RemoteMessageBoxResponse(44L, sidA, 0), 1020L, out _, out _))
            throw new Exception("MessageBox session must be single-use");

        long sidB = mgr.RegisterMessageBox(7, 44L, -1, [], () => ranA++, () => ranB++, () => ranC++, 1030L);
        if (!mgr.TryConsumeMessageBox(7, new RemoteMessageBoxResponse(44L, sidB, 1), 1040L, out _, out var actB) || actB == null)
            throw new Exception("MessageBox ButtonB must resolve");
        actB();
        if (ranB != 1) throw new Exception("MessageBox ButtonB action mismatch");

        // 2. #38.1: WindowLifecycleHub.WindowStack_Add_Postfix checks __runOriginal and skips suppressed windows.
        var addPostfix = typeof(WindowLifecycleHub).GetMethod("WindowStack_Add_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
        if (addPostfix == null || addPostfix.GetParameters().Length != 2 || addPostfix.GetParameters()[1].Name != "__runOriginal")
            throw new Exception("WindowLifecycleHub.WindowStack_Add_Postfix must accept (Window __0, bool __runOriginal)");
        int hubCalled = 0;
        string testKey = $"Round4Test_{Guid.NewGuid():N}";
        WindowLifecycleHub.RegisterAddPostfix(testKey, _ => hubCalled++);
        var dummyWin = (Window)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));
        addPostfix.Invoke(null, [dummyWin, false]);
        if (hubCalled != 0)
            throw new Exception("WindowLifecycleHub.WindowStack_Add_Postfix must NOT fire AddPostfixes when __runOriginal == false");
        addPostfix.Invoke(null, [dummyWin, true]);
        if (hubCalled != 1)
            throw new Exception("WindowLifecycleHub.WindowStack_Add_Postfix must fire AddPostfixes when __runOriginal == true");

        // 3. #38.2: ComputeZonesSignature detects Zone_Growing.allowSow and allowCut mutations.
        var zm = (ZoneManager)RuntimeHelpers.GetUninitializedObject(typeof(ZoneManager));
        var zg = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        zg.ID = 12;
        zg.allowSow = true;
        zg.allowCut = true;
        zg.cells = new List<IntVec3> { new(1, 0, 1) };
        typeof(Zone_Growing).GetField("plantDefToGrow", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(zg, new ThingDef { defName = "Plant_Rice" });
        typeof(ZoneManager).GetField("allZones", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(zm, new List<Zone> { zg });
        var computeZonesSig = typeof(HostSyncPublisher).GetMethod("ComputeZonesSignature", BindingFlags.Static | BindingFlags.NonPublic)!;
        ulong zSig1 = (ulong)computeZonesSig.Invoke(null, [zm])!;
        zg.allowSow = false;
        ulong zSig2 = (ulong)computeZonesSig.Invoke(null, [zm])!;
        zg.allowCut = false;
        ulong zSig3 = (ulong)computeZonesSig.Invoke(null, [zm])!;
        if (zSig1 == zSig2 || zSig2 == zSig3)
            throw new Exception("ComputeZonesSignature must detect Zone_Growing.allowSow and allowCut changes");

        // 4. #38.3: ShouldInvalidateLiveCrossRefCacheAfterRefresh covers StorageGroupManager & all 4 Policy databases.
        IExposable[] requiredDomains =
        [
            (StorageGroupManager)RuntimeHelpers.GetUninitializedObject(typeof(StorageGroupManager)),
            (OutfitDatabase)RuntimeHelpers.GetUninitializedObject(typeof(OutfitDatabase)),
            (FoodRestrictionDatabase)RuntimeHelpers.GetUninitializedObject(typeof(FoodRestrictionDatabase)),
            (DrugPolicyDatabase)RuntimeHelpers.GetUninitializedObject(typeof(DrugPolicyDatabase)),
            (ReadingPolicyDatabase)RuntimeHelpers.GetUninitializedObject(typeof(ReadingPolicyDatabase))
        ];
        foreach (var dom in requiredDomains)
        {
            if (!ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(dom))
                throw new Exception($"ShouldInvalidateLiveCrossRefCacheAfterRefresh must return true for {dom.GetType().Name}");
        }

        // 5. #38.4, #38.5, #38.6: Sync helpers exist.
        if (typeof(ColonyStateSync).GetMethod("EnsureManualWorkPrioritiesEnabled", BindingFlags.Static | BindingFlags.NonPublic) == null ||
            typeof(WorldEventSync).GetMethod("DismissQuestSynced", BindingFlags.Static | BindingFlags.NonPublic) == null ||
            typeof(ColonyStateSync).GetProperty("HasPendingTrade", BindingFlags.Static | BindingFlags.NonPublic) == null)
            throw new Exception("Round 4 Agent sync helpers (EnsureManualWorkPrioritiesEnabled / DismissQuestSynced / HasPendingTrade) must exist");

        // 6. #44 (#41.1): ReconcileIdeoReferences rebinds detached Faction & Pawn Ideos, and ComputeIdeosSignature detects style/meme/description changes.
        var im = (IdeoManager)RuntimeHelpers.GetUninitializedObject(typeof(IdeoManager));
        im.selectedStyleCategories = new List<StyleCategoryDef>();
        var liveIdeo = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
        var staleIdeo = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
        liveIdeo.id = 501;
        liveIdeo.name = "LiveIdeo";
        liveIdeo.description = "Desc A";
        liveIdeo.memes = new List<MemeDef>();
        liveIdeo.thingStyleCategories = new List<ThingStyleCategoryWithPriority>();
        staleIdeo.id = 501;
        typeof(IdeoManager).GetField("ideos", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(im, new List<Ideo> { liveIdeo });

        ulong ideoSig1 = HostSyncPublisher.ComputeIdeosSignature(im);
        im.selectedStyleCategories.Add(new StyleCategoryDef { defName = "Morbid" });
        ulong ideoSig2 = HostSyncPublisher.ComputeIdeosSignature(im);
        liveIdeo.description = "Desc B";
        ulong ideoSig3 = HostSyncPublisher.ComputeIdeosSignature(im);
        liveIdeo.memes.Add(new MemeDef { defName = "Transhumanist" });
        ulong ideoSig4 = HostSyncPublisher.ComputeIdeosSignature(im);
        if (ideoSig1 == ideoSig2 || ideoSig2 == ideoSig3 || ideoSig3 == ideoSig4)
            throw new Exception("ComputeIdeosSignature must detect selectedStyleCategories, description, and memes mutations");

        var fac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        fac.ideos = (FactionIdeosTracker)RuntimeHelpers.GetUninitializedObject(typeof(FactionIdeosTracker));
        typeof(FactionIdeosTracker).GetField("primaryIdeo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fac.ideos, staleIdeo);
        var minorList = new List<Ideo> { staleIdeo };
        typeof(FactionIdeosTracker).GetField("ideosMinor", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fac.ideos, minorList);

        var ideoPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        ideoPawn.ideo = (Pawn_IdeoTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_IdeoTracker));
        typeof(Pawn_IdeoTracker).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ideoPawn.ideo, staleIdeo);
        var prevList = new List<Ideo> { staleIdeo };
        typeof(Pawn_IdeoTracker).GetField("previousIdeos", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ideoPawn.ideo, prevList);
        var expList = new List<Pawn_IdeoTracker.IdeoExposureWeight> { new(staleIdeo, 0.5f) };
        typeof(Pawn_IdeoTracker).GetField("babyIdeoExposure", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ideoPawn.ideo, expList);

        int reboundIdeos = ClientSyncApplier.ReconcileIdeoReferences(im, new List<Faction> { fac }, new List<Pawn> { ideoPawn });
        if (reboundIdeos != 5 ||
            !ReferenceEquals(fac.ideos.PrimaryIdeo, liveIdeo) ||
            !ReferenceEquals(minorList[0], liveIdeo) ||
            !ReferenceEquals(ideoPawn.ideo.Ideo, liveIdeo) ||
            !ReferenceEquals(prevList[0], liveIdeo) ||
            !ReferenceEquals(expList[0].ideo, liveIdeo))
            throw new Exception($"ReconcileIdeoReferences must rebind all 5 detached Faction/Pawn Ideo references (rebound={reboundIdeos})");

        // 7. #43.1: DrainDeferredDefCatalogsBeforeSnapshotLoad drains DefCatalogSync while preserving non-catalog packets.
        var deferredField = typeof(MirrorWorldBootstrap).GetField("DeferredDeltas", BindingFlags.Static | BindingFlags.NonPublic)!;
        var deferredBytesField = typeof(MirrorWorldBootstrap).GetField("_deferredBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        var queue = (Queue<IncomingPacket>)deferredField.GetValue(null)!;
        queue.Clear();
        deferredBytesField.SetValue(null, 0);
        try
        {
            var emptyCat = new DefCatalogPayload(99L, false, Array.Empty<string>(), Array.Empty<SurrogateDefEntry>(), Array.Empty<string>(), Array.Empty<GridHashMapping>());
            byte[] catBytes = DefCatalogCodec.Encode(emptyCat);
            queue.Enqueue(new IncomingPacket(0, PacketType.ThingSpawnScribe, new byte[4], 4));
            queue.Enqueue(new IncomingPacket(0, PacketType.DefCatalogSync, catBytes, catBytes.Length));
            queue.Enqueue(new IncomingPacket(0, PacketType.ThingRefreshScribe, new byte[8], 8));
            deferredBytesField.SetValue(null, 4 + catBytes.Length + 8);
            int drained = MirrorWorldBootstrap.DrainDeferredDefCatalogsBeforeSnapshotLoad(99L);
            if (drained != 1 || queue.Count != 2 ||
                queue.Peek().Type != PacketType.ThingSpawnScribe ||
                (int)deferredBytesField.GetValue(null)! != 12)
                throw new Exception($"DrainDeferredDefCatalogsBeforeSnapshotLoad mismatch: drained={drained}, remaining={queue.Count}");
        }
        finally
        {
            queue.Clear();
            deferredBytesField.SetValue(null, 0);
        }

        // 8. #46 & #48: Lifecycle resets (MirrorSyncRuntime.ResetAll, CommandSessionBridge.ResetSession -> ClearPendingMenuGizmoOrigins) & CaravanShuttleUtility.LaunchShuttle.
        var launchShuttle = typeof(RimWorld.Planet.CaravanShuttleUtility).GetMethod(
            nameof(RimWorld.Planet.CaravanShuttleUtility.LaunchShuttle),
            BindingFlags.Static | BindingFlags.Public,
            null,
            [typeof(RimWorld.Planet.Caravan), typeof(RimWorld.Planet.PlanetTile), typeof(RimWorld.Planet.TransportersArrivalAction)],
            null);
        if (launchShuttle == null)
            throw new Exception("CaravanShuttleUtility.LaunchShuttle(Caravan, PlanetTile, TransportersArrivalAction) must exist");

        var gizmoOrigin = new GizmoInvokePayload(1L, 0, 1, [10], "Verse.Command_Action", "Test", 0f, false, 0, 0, -1);
        RemotePromptBridge.TrackPendingMenuGizmoOrigin(555L, gizmoOrigin, [new RemoteMenuOptionDto("Opt", false, "")]);
        UniversalConfigDialogRelay.RecordAppliedConfigHash(ColonyStateActionKind.AutoSlaughterScribe, 1, "", "<x/>");
        CommandSessionBridge.ResetSession();
        if (RemotePromptBridge.TryConsumeChainedMenuGizmoOrigin(555L, 0) != null)
            throw new Exception("CommandSessionBridge.ResetSession must clear RemotePromptBridge.PendingMenuGizmoOrigins");

        MirrorSyncRuntime.ResetAll();

        // 9. #55: RemoteActionContext.PruneStaleSelection deselects deregistered Plan/Zone and destroyed/unspawned Thing/WorldObject.
        var selPm = (PlanManager)RuntimeHelpers.GetUninitializedObject(typeof(PlanManager));
        var livePlan = (Plan)RuntimeHelpers.GetUninitializedObject(typeof(Plan));
        var deadPlan = (Plan)RuntimeHelpers.GetUninitializedObject(typeof(Plan));
        livePlan.planManager = selPm;
        deadPlan.planManager = selPm;
        typeof(PlanManager).GetField("allPlans", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(selPm, new List<Plan> { livePlan });

        var selZm = (ZoneManager)RuntimeHelpers.GetUninitializedObject(typeof(ZoneManager));
        var liveZone = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        var deadZone = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        liveZone.zoneManager = selZm;
        deadZone.zoneManager = selZm;
        typeof(ZoneManager).GetField("allZones", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(selZm, new List<Zone> { liveZone });

        var deadThing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(deadThing, (sbyte)-2);
        var deadWo = (RimWorld.Planet.Caravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan));
        typeof(RimWorld.Planet.WorldObject).GetField("destroyed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(deadWo, true);

        var testSel = new Selector();
        testSel.SelectedObjectsListForReading.Add(livePlan);
        testSel.SelectedObjectsListForReading.Add(deadPlan);
        testSel.SelectedObjectsListForReading.Add(liveZone);
        testSel.SelectedObjectsListForReading.Add(deadZone);
        testSel.SelectedObjectsListForReading.Add(deadThing);
        int prunedSel = RemoteActionContext.PruneStaleSelection(testSel);
        if (prunedSel != 3 ||
            testSel.SelectedObjectsListForReading.Count != 2 ||
            !testSel.SelectedObjectsListForReading.Contains(livePlan) ||
            !testSel.SelectedObjectsListForReading.Contains(liveZone) ||
            RemoteActionContext.IsSelectionObjectAlive(deadWo))
            throw new Exception($"PruneStaleSelection mismatch: pruned={prunedSel}, remaining={testSel.SelectedObjectsListForReading.Count}");

        // 10. #57-3: ClientSyncApplier tracks per-map dirty resource counters (_dirtyResourceMapIds) across multi-map worlds.
        var dirtyResField = typeof(ClientSyncApplier).GetField("_dirtyResourceMapIds", BindingFlags.Instance | BindingFlags.NonPublic);
        if (dirtyResField == null || dirtyResField.FieldType != typeof(HashSet<int>))
            throw new Exception("ClientSyncApplier must track _dirtyResourceMapIds as HashSet<int>");
        var tmpApplier = new ClientSyncApplier();
        var dirtySet = (HashSet<int>)dirtyResField.GetValue(tmpApplier)!;
        dirtySet.Add(1);
        dirtySet.Add(2);
        tmpApplier.Reset();
        if (dirtySet.Count != 0)
            throw new Exception("ClientSyncApplier.Reset must clear _dirtyResourceMapIds");

        // 11. #57-U1..U4: Open Bill / Policy / Area dialog & Designator_AreaAllowed reconciliation + UniversalFilterRelay reset.
        var fakeGiver = (Building_WorkTable)RuntimeHelpers.GetUninitializedObject(typeof(Building_WorkTable));
        var bs = new BillStack(fakeGiver);
        typeof(Building_WorkTable).GetField("billStack", BindingFlags.Instance | BindingFlags.Public)!.SetValue(fakeGiver, bs);
        var liveBill = (Bill_Production)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Production));
        var staleBill = (Bill_Production)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Production));
        var billLoadIdField = typeof(Bill).GetField("loadID", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var billRecipe = new RecipeDef { defName = "CookMealSimple" };
        liveBill.recipe = billRecipe; staleBill.recipe = billRecipe;
        billLoadIdField.SetValue(liveBill, 9001); liveBill.billStack = bs;
        billLoadIdField.SetValue(staleBill, 9001); staleBill.billStack = bs;
        bs.Bills.Add(liveBill);
        var cfgDlg = (Dialog_BillConfig)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_BillConfig));
        typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cfgDlg, staleBill);
        var renBillDlg = (Dialog_RenameBill)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenameBill));
        typeof(Dialog_Rename<Bill_Production>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renBillDlg, staleBill);
        int billRebound = ClientSyncApplier.ReconcileOpenBillDialogs(fakeGiver, new List<Window> { cfgDlg, renBillDlg });
        if (billRebound != 2 ||
            !ReferenceEquals(typeof(Dialog_BillConfig).GetField("bill", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cfgDlg), liveBill) ||
            !ReferenceEquals(typeof(Dialog_Rename<Bill_Production>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renBillDlg), liveBill))
            throw new Exception($"ReconcileOpenBillDialogs mismatch: rebound={billRebound}");

        var livePol = (ApparelPolicy)RuntimeHelpers.GetUninitializedObject(typeof(ApparelPolicy));
        var stalePol = (ApparelPolicy)RuntimeHelpers.GetUninitializedObject(typeof(ApparelPolicy));
        livePol.id = 33; stalePol.id = 33;
        var polDlg = (Dialog_ManageApparelPolicies)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ManageApparelPolicies));
        var polField = typeof(Dialog_ManagePolicies<ApparelPolicy>).GetField("policyInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        polField.SetValue(polDlg, stalePol);
        var renPolDlg = (Dialog_RenamePolicy)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenamePolicy));
        typeof(Dialog_Rename<Policy>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renPolDlg, stalePol);
        int polRebound = ClientSyncApplier.ReconcileOpenPolicyDialogs(new Dictionary<int, ApparelPolicy> { [33] = livePol }, polField, new List<Window> { polDlg, renPolDlg });
        if (polRebound != 2 || !ReferenceEquals(polField.GetValue(polDlg), livePol) ||
            !ReferenceEquals(typeof(Dialog_Rename<Policy>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renPolDlg), livePol))
            throw new Exception($"ReconcileOpenPolicyDialogs mismatch: rebound={polRebound}");

        var areaMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var areaMgrU3 = (AreaManager)RuntimeHelpers.GetUninitializedObject(typeof(AreaManager));
        areaMgrU3.map = areaMap;
        var liveAreaU3 = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        var staleAreaU3 = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        liveAreaU3.ID = 77; liveAreaU3.areaManager = areaMgrU3;
        staleAreaU3.ID = 77; staleAreaU3.areaManager = areaMgrU3;
        var prevSelArea = Designator_AreaAllowed.selectedArea;
        try
        {
            Designator_AreaAllowed.selectedArea = staleAreaU3;
            var pickerDlg = (Dialog_AllowedAreaColorPicker)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_AllowedAreaColorPicker));
            var pickerField = typeof(Dialog_AllowedAreaColorPicker).GetField("area", BindingFlags.Instance | BindingFlags.NonPublic)!;
            pickerField.SetValue(pickerDlg, staleAreaU3);
            var renAreaDlg = (Dialog_RenameArea)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenameArea));
            var renAreaField = typeof(Dialog_Rename<Area>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!;
            renAreaField.SetValue(renAreaDlg, staleAreaU3);
            int areaUiRebound = ClientSyncApplier.ReconcileOpenAreaUi(areaMap, new Dictionary<int, Area> { [77] = liveAreaU3 }, new List<Window> { pickerDlg, renAreaDlg });
            if (areaUiRebound != 3 || !ReferenceEquals(Designator_AreaAllowed.selectedArea, liveAreaU3) ||
                !ReferenceEquals(pickerField.GetValue(pickerDlg), liveAreaU3) ||
                !ReferenceEquals(renAreaField.GetValue(renAreaDlg), liveAreaU3))
                throw new Exception($"ReconcileOpenAreaUi mismatch: rebound={areaUiRebound}");
        }
        finally
        {
            Designator_AreaAllowed.selectedArea = prevSelArea;
        }

        var filterHashDict = (System.Collections.IDictionary)typeof(UniversalFilterRelay).GetField("LastFilterHashByKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        filterHashDict["0:1:Test"] = 123UL;
        UniversalFilterRelay.ResetSessionTracking();
        if (filterHashDict.Count != 0)
            throw new Exception("UniversalFilterRelay.ResetSessionTracking must clear LastFilterHashByKey");

        // 12. #62-U2 & #62-U3: Reconcile IdeoUIUtility.selected, Dialog_ReformIdeo/EditIdeoStyleItems, and Dialog_RenameZone/BuildingStorage(StorageGroup/Plan).
        var prevSelIdeo = IdeoUIUtility.selected;
        try
        {
            IdeoUIUtility.selected = staleIdeo;
            var reformDlg = (Dialog_ReformIdeo)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ReformIdeo));
            var reformField = typeof(Dialog_ReformIdeo).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!;
            reformField.SetValue(reformDlg, staleIdeo);
            var styleDlg = (Dialog_EditIdeoStyleItems)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_EditIdeoStyleItems));
            var styleField = typeof(Dialog_EditIdeoStyleItems).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!;
            styleField.SetValue(styleDlg, staleIdeo);
            int ideoUiRebound = ClientSyncApplier.ReconcileIdeoReferences(im, null, null, new List<Window> { reformDlg, styleDlg });
            if (ideoUiRebound != 3 || !ReferenceEquals(IdeoUIUtility.selected, liveIdeo) ||
                !ReferenceEquals(reformField.GetValue(reformDlg), liveIdeo) ||
                !ReferenceEquals(styleField.GetValue(styleDlg), liveIdeo))
                throw new Exception($"ReconcileIdeoReferences UI rebind mismatch: rebound={ideoUiRebound}");
        }
        finally
        {
            IdeoUIUtility.selected = prevSelIdeo;
        }

        var renZoneMgr = (ZoneManager)RuntimeHelpers.GetUninitializedObject(typeof(ZoneManager));
        var liveRenZone = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        var staleRenZone = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        liveRenZone.ID = 41; liveRenZone.zoneManager = renZoneMgr;
        staleRenZone.ID = 41; staleRenZone.zoneManager = renZoneMgr;
        typeof(ZoneManager).GetField("allZones", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renZoneMgr, new List<Zone> { liveRenZone });
        var renZoneDlg = (Dialog_RenameZone)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenameZone));
        var renZoneField = typeof(Dialog_Rename<Zone>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!;
        renZoneField.SetValue(renZoneDlg, staleRenZone);
        if (ClientSyncApplier.ReconcileOpenRenameZoneDialogs(renZoneMgr, new List<Window> { renZoneDlg }) != 1 ||
            !ReferenceEquals(renZoneField.GetValue(renZoneDlg), liveRenZone))
            throw new Exception("ReconcileOpenRenameZoneDialogs must rebind Dialog_RenameZone");

        var renPm = (PlanManager)RuntimeHelpers.GetUninitializedObject(typeof(PlanManager));
        var liveRenPlan = (Plan)RuntimeHelpers.GetUninitializedObject(typeof(Plan));
        var staleRenPlan = (Plan)RuntimeHelpers.GetUninitializedObject(typeof(Plan));
        typeof(Plan).GetField("ID", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(liveRenPlan, 88);
        typeof(Plan).GetField("ID", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(staleRenPlan, 88);
        liveRenPlan.planManager = renPm; staleRenPlan.planManager = renPm;
        typeof(PlanManager).GetField("allPlans", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renPm, new List<Plan> { liveRenPlan });
        var renPlanDlg = (Dialog_RenameBuildingStorage)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenameBuildingStorage));
        var renStoreField = typeof(Dialog_Rename<IRenameable>).GetField("renaming", BindingFlags.Instance | BindingFlags.NonPublic)!;
        renStoreField.SetValue(renPlanDlg, staleRenPlan);
        if (ClientSyncApplier.ReconcileOpenRenamePlanDialogs(renPm, new List<Window> { renPlanDlg }) != 1 ||
            !ReferenceEquals(renStoreField.GetValue(renPlanDlg), liveRenPlan))
            throw new Exception("ReconcileOpenRenamePlanDialogs must rebind Dialog_RenameBuildingStorage(Plan)");

        // 13. #64-U2: Spectator -> Controller roster promotion must reset all 3 client dedup hash caches.
        var cfgHashDict = (System.Collections.IDictionary)typeof(UniversalConfigDialogRelay).GetField("LastConfigHash", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var medHashField = typeof(GlobalAndDlcDialogSync).GetField("_lastMedicalDefaultsHash", BindingFlags.Static | BindingFlags.NonPublic)!;
        cfgHashDict[(ColonyStateActionKind.BillStackScribe, -1, "")] = 42UL;
        medHashField.SetValue(null, 99UL);
        filterHashDict["0:1:SpecTest"] = 77UL;
        try
        {
            CoopPresenceManager.Reset();
            bool promo1 = CoopPresenceManager.ApplyRemoteRoster(
                new[] { new RosterPlayerEntry(2, "P2", 10, false, IsSpectator: true, true) },
                localPeerIdOverride: 2);
            if (promo1 || !CoopPresenceManager.IsPeerSpectatorInRoster(2) || cfgHashDict.Count == 0 || filterHashDict.Count == 0)
                throw new Exception("Spectator roster entry must mark peer spectator without clearing caches");

            bool promo2 = CoopPresenceManager.ApplyRemoteRoster(
                new[] { new RosterPlayerEntry(2, "P2", 10, false, IsSpectator: false, true) },
                localPeerIdOverride: 2);
            if (!promo2 || CoopPresenceManager.IsPeerSpectatorInRoster(2) ||
                cfgHashDict.Count != 0 || (ulong)medHashField.GetValue(null)! != 0UL || filterHashDict.Count != 0)
                throw new Exception("Spectator -> Controller promotion must clear LastConfigHash, _lastMedicalDefaultsHash, and LastFilterHashByKey");
        }
        finally
        {
            CoopPresenceManager.Reset();
        }

        // 14. #80-1: Vanilla HediffWithComps carrying non-core mod HediffComp must be recognized as stateful mod hediff.
        var vanillaHwc = new HediffWithComps { comps = new List<HediffComp> { new HediffComp_Disappears() } };
        if (ExposableDiffSession.IsModStatefulHediff(vanillaHwc))
            throw new Exception("Vanilla HediffWithComps with only core HediffComps must NOT be classified as mod-stateful");
        var moddedHwc = new HediffWithComps { comps = new List<HediffComp> { new TestModHediffComp() } };
        if (!ExposableDiffSession.IsModStatefulHediff(moddedHwc))
            throw new Exception("HediffWithComps carrying a non-core HediffComp must be classified as mod-stateful");
        var vanillaDef = new HediffDef { defName = "TestVanillaHwc", hediffClass = typeof(HediffWithComps) };
        if (ExposableDiffSession.IsModStatefulHediffDef(vanillaDef))
            throw new Exception("Vanilla HediffDef with no non-core comps/mod must NOT be classified as mod-stateful");
        var modCompDef = new HediffDef
        {
            defName = "TestModHwc",
            hediffClass = typeof(HediffWithComps),
            comps = new List<HediffCompProperties> { new HediffCompProperties { compClass = typeof(TestModHediffComp) } }
        };
        if (!ExposableDiffSession.IsModStatefulHediffDef(modCompDef))
            throw new Exception("HediffDef with non-core HediffCompProperties must be classified as mod-stateful");

        // 15. #80-2: ApplyActiveMapTarget invokes actionWhenFinished on 1-stage and preserves chained stage-2 targeter.
        var fakeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var t1 = new Targeter();
        bool a1Ran = false, f1Ran = false;
        t1.BeginTargeting(
            new TargetingParameters { canTargetLocations = true },
            _ => a1Ran = true,
            null,
            () => f1Ran = true);
        RemotePromptBridge.ApplyActiveMapTarget(t1, fakeMap, new LocalTargetInfo(new IntVec3(5, 0, 5)));
        if (!a1Ran || !f1Ran || t1.IsTargeting)
            throw new Exception($"ApplyActiveMapTarget 1-stage failed: a1={a1Ran} f1={f1Ran} targeting={t1.IsTargeting}");

        var t2 = new Targeter();
        bool a2Ran = false, f2Ran = false;
        t2.BeginTargeting(
            new TargetingParameters { canTargetLocations = true },
            _ =>
            {
                a2Ran = true;
                t2.BeginTargeting(new TargetingParameters { canTargetLocations = true }, _ => { });
            },
            null,
            () => f2Ran = true);
        RemotePromptBridge.ApplyActiveMapTarget(t2, fakeMap, new LocalTargetInfo(new IntVec3(6, 0, 6)));
        if (!a2Ran || f2Ran || !t2.IsTargeting)
            throw new Exception($"ApplyActiveMapTarget 2-stage chain failed: a2={a2Ran} f2={f2Ran} targeting={t2.IsTargeting}");

        // 16. #80-4: Direct right-click Command (no menu option) vs RightClickFloatMenuOptions routing.
        var directRc = new GizmoInvokePayload(1, 0, 1, new[] { 1 }, "T", "L", 0f, false, 0, 0, -1, IsRightClick: true, RightClickOptionIndex: -1, RightClickOptionLabel: "");
        var menuRc = directRc with { RightClickOptionIndex = 0, RightClickOptionLabel = "Opt" };
        if (NativeUniversalExecutors.HasRightClickMenuOption(directRc) || !NativeUniversalExecutors.HasRightClickMenuOption(menuRc))
            throw new Exception("HasRightClickMenuOption must distinguish direct right-click ProcessInput from menu option");

        // 17. #80-6: Interactive non-core Command.GizmoOnGUI is observed without bypassing Command_ProcessInput_Prefix.
        var interactiveCmd = new TestInteractiveGizmoCommand();
        var visualCmd = new TestVisualOnlyGizmoCommand();
        if (!UniversalGizmoInteractionObserver.HasInteractiveModGizmoOnGui(interactiveCmd) ||
            !UniversalGizmoInteractionObserver.IsObservedGizmo(interactiveCmd) ||
            UniversalGizmoInteractionObserver.IsStatefulModCommand(interactiveCmd))
            throw new Exception("Interactive mod Command.GizmoOnGUI must be observed without marking IsStatefulModCommand");
        if (UniversalGizmoInteractionObserver.HasInteractiveModGizmoOnGui(visualCmd))
            throw new Exception("Pure visual mod Command.GizmoOnGUI must not trigger HasInteractiveModGizmoOnGui");

        // 18. #80-8: Child Dialog_MessageBox / FloatMenu inherits owning mod window via ChildModWindowOwner.
        var parentModWin = (Window)RuntimeHelpers.GetUninitializedObject(typeof(TestModOwnerWindow));
        var childBox = (Dialog_MessageBox)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));
        UniversalWindowSideEffectRelay.TrackChildPromptForTest(childBox, parentModWin);
        if (!UniversalWindowSideEffectRelay.TryGetChildModWindowOwner(childBox, out var resolvedOwner) ||
            !ReferenceEquals(resolvedOwner, parentModWin))
            throw new Exception("ChildModWindowOwner must resolve owning mod Window for child Dialog_MessageBox");

        // 19. #86-3: UniversalPawnTableSync.ShouldSnapshotDoCell accepts MouseDrag and held-button Repaint inside cellRect.
        var cell = new UnityEngine.Rect(10f, 20f, 40f, 30f);
        var inside = new UnityEngine.Vector2(25f, 35f);
        var outside = new UnityEngine.Vector2(5f, 35f);
        if (!UniversalPawnTableSync.ShouldSnapshotDoCell(cell, UnityEngine.EventType.MouseDrag, inside, isMouseButtonHeld: true) ||
            !UniversalPawnTableSync.ShouldSnapshotDoCell(cell, UnityEngine.EventType.Repaint, inside, isMouseButtonHeld: true) ||
            UniversalPawnTableSync.ShouldSnapshotDoCell(cell, UnityEngine.EventType.Repaint, inside, isMouseButtonHeld: false) ||
            UniversalPawnTableSync.ShouldSnapshotDoCell(cell, UnityEngine.EventType.MouseDrag, outside, isMouseButtonHeld: true))
            throw new Exception("ShouldSnapshotDoCell drag-paint / held-button Repaint gate mismatch");

        // 20. #86-R1 & #86-R3: FloatMenuInvoke exact clickPos/TargetThingId round-trip, UTF-8 safe >512B truncation, direct right-click Gizmo codec, and MatchOption OptionIndex tie-breaker.
        string longCjk = new string('测', 220); // 660 UTF-8 bytes > 512
        var fmLong = new FloatMenuInvokePayload(500L, 0, 7, 11, 10, new[] { 42 }, longCjk, 1, 12345L, 67890L, TargetThingId: 777, ClickX: 11.1f, ClickZ: 10.5f);
        byte[] fmWire = UniversalIntentProtocol.EncodeFloatMenu(fmLong);
        if (!UniversalIntentProtocol.TryDecodeFloatMenu(fmWire, out var fmDec) ||
            fmDec.TargetThingId != 777 || Math.Abs(fmDec.ClickX - 11.1f) > 0.001f || Math.Abs(fmDec.ClickZ - 10.5f) > 0.001f ||
            System.Text.Encoding.UTF8.GetByteCount(fmDec.OptionLabel) > UniversalIntentProtocol.MaxLabelBytes ||
            fmDec.OptionLabel.Contains('\uFFFD'))
            throw new Exception("FloatMenuInvoke extended clickPos/TargetThingId or UTF-8 truncation failed");

        var directRcWire = UniversalIntentProtocol.EncodeGizmo(directRc with { GizmoLabel = longCjk });
        if (!UniversalIntentProtocol.TryDecodeGizmo(directRcWire, out var directRcDec) ||
            !directRcDec.IsRightClick || directRcDec.RightClickOptionIndex != -1 || directRcDec.RightClickOptionLabel.Length != 0 ||
            System.Text.Encoding.UTF8.GetByteCount(directRcDec.GizmoLabel) > UniversalIntentProtocol.MaxLabelBytes)
            throw new Exception("Direct right-click GizmoInvoke codec or UTF-8 truncation failed");

        var labelIntField = typeof(FloatMenuOption).GetField("labelInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dup0 = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
        var dup1 = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
        labelIntField.SetValue(dup0, "SameLabel");
        labelIntField.SetValue(dup1, "SameLabel");
        if (!ReferenceEquals(IntentIdentity.MatchOption(new[] { dup0, dup1 }, "SameLabel", 0L, 0L, optionIndex: 1), dup1))
            throw new Exception("IntentIdentity.MatchOption must disambiguate duplicate identical labels via optionIndex");

        // 21. #86-R2: 2-step FloatMenu -> FloatMenu -> custom Mod Window replay codec & PendingMenuFloatMenuOrigins.
        var fmReplay = new RemoteLocalFloatMenuReplay(
            500L, 0, 11, 10, new[] { 42 }, "OpenSub", 2, 111L, 222L,
            TargetThingId: 777, ClickX: 11.1f, ClickZ: 10.5f,
            ChainedOptionIndex: 1, ChainedOptionLabel: "OpenShop", ChainedOptionKey: 333L, ChainedLanguageKey: 444L);
        byte[] fmRepWire = RemotePromptProtocol.EncodeLocalFloatMenuReplay(fmReplay);
        if (!RemotePromptProtocol.TryDecodeLocalFloatMenuReplay(fmRepWire, out var fmRepDec) || fmRepDec == null ||
            fmRepDec.TargetThingId != 777 || fmRepDec.ChainedOptionIndex != 1 || fmRepDec.ChainedOptionLabel != "OpenShop" ||
            fmRepDec.ChainedOptionKey != 333L || fmRepDec.ChainedLanguageKey != 444L)
            throw new Exception("RemoteLocalFloatMenuReplay chained FloatMenu codec round-trip failed");

        RemotePromptBridge.ClearPendingMenuGizmoOrigins();
        RemotePromptBridge.TrackPendingMenuFloatMenuOrigin(991L, fmLong, new[] { new RemoteMenuOptionDto("A", false, ""), new RemoteMenuOptionDto("OpenShop", false, "") }, new[] { 10L, 333L });
        var consumedFm = RemotePromptBridge.TryConsumeChainedMenuFloatMenuOrigin(991L, 1);
        if (consumedFm is not { ChainedOptionIndex: 1, ChainedOptionLabel: "OpenShop", ChainedOptionKey: 333L } ||
            consumedFm.Value.SourceFloatMenu.TargetThingId != 777)
            throw new Exception("TryConsumeChainedMenuFloatMenuOrigin must preserve SourceFloatMenu and bind chained option");

        // 22. #86-R4: HostSyncPublisher.NotifyMapRemoved & ClientSyncApplier.NotifyMapRemoved purge per-map caches.
        var pub = new HostSyncPublisher();
        var pendingSubstatesField = typeof(HostSyncPublisher).GetField("_pendingMapSubstates", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pendingSubstates = (HashSet<(int MapId, MapSubstateKind Kind)>)pendingSubstatesField.GetValue(pub)!;
        pendingSubstates.Add((5, MapSubstateKind.Zones));
        pendingSubstates.Add((6, MapSubstateKind.Zones));
        pub.NotifyMapRemoved(5);
        if (pendingSubstates.Contains((5, MapSubstateKind.Zones)) || !pendingSubstates.Contains((6, MapSubstateKind.Zones)))
            throw new Exception("HostSyncPublisher.NotifyMapRemoved must purge only removed mapId entries");
        var applierR4 = new ClientSyncApplier();
        var dirtyResFieldR4 = typeof(ClientSyncApplier).GetField("_dirtyResourceMapIds", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dirtyResR4 = (HashSet<int>)dirtyResFieldR4.GetValue(applierR4)!;
        dirtyResR4.Add(5);
        dirtyResR4.Add(6);
        applierR4.NotifyMapRemoved(5);
        if (dirtyResR4.Contains(5) || !dirtyResR4.Contains(6))
            throw new Exception("ClientSyncApplier.NotifyMapRemoved must purge removed mapId from _dirtyResourceMapIds");

        // 23. #80-L2: RemoteCameraJump codec round-trip + Host capture forwarding.
        var camJump = new RemoteCameraJump(777L, 0, MapId: 3, ThingId: 300592, CellX: 40, CellZ: 55, WorldObjectId: -1, TileId: -1, LayerId: 0, IsSelect: false, MovementMode: 0);
        byte[] camWire = RemotePromptProtocol.EncodeCameraJump(camJump);
        if (!RemotePromptProtocol.TryDecodeCameraJump(camWire, out var camDec) || camDec != camJump)
            throw new Exception("RemoteCameraJump codec round-trip mismatch");

        RemoteCameraJump? forwardedJump = null;
        int forwardedPeer = -1;
        RemotePromptBridge.TestCameraJumpOverride = (peer, j) => { forwardedPeer = peer; forwardedJump = j; };
        try
        {
            var jumpMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            jumpMap.uniqueID = 3;
            using var cap = RemotePromptBridge.EnterHostCapture(peerId: 2, hostEpoch: 777L, mapId: 0, targetThingIds: new[] { 300592 });
            bool fwd = RemotePromptBridge.TryForwardHostCameraJumpToPromptPeer(
                new RimWorld.Planet.GlobalTargetInfo(new IntVec3(40, 0, 55), jumpMap),
                isSelect: false,
                movementMode: 0);
            if (!fwd || forwardedPeer != 2 || forwardedJump is not { TargetKind: 1, MapId: 3, CellX: 40, CellZ: 55, IsSelect: false })
                throw new Exception($"TryForwardHostCameraJumpToPromptPeer failed: fwd={fwd} peer={forwardedPeer} jump={forwardedJump}");
        }
        finally
        {
            RemotePromptBridge.TestCameraJumpOverride = null;
        }

        // 24. #80-L1: TryRefreshZoneManagerInPlace preserves existing Zone C# object identity (SmartFarming/mod dictionary safety).
        var zMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        zMap.info = new MapInfo { Size = new IntVec3(10, 1, 10) };
        typeof(Map).GetField("cellIndices", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(zMap, new CellIndices(zMap));
        var zmL1 = new ZoneManager(zMap);
        var origZone = (Zone_Growing)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Growing));
        origZone.ID = 1;
        origZone.label = "OldZone";
        origZone.allowSow = true;
        origZone.cells = new List<IntVec3> { new IntVec3(2, 0, 2) };
        origZone.zoneManager = zmL1;
        zmL1.AllZones.Add(origZone);
        string zXml = "<RimCoopSave><allZones><li Class=\"Zone_Growing\"><ID>1</ID><label>UpdatedZone</label><allowSow>False</allowSow><cells><li>(2, 0, 2)</li><li>(3, 0, 2)</li></cells></li></allZones></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshZoneManagerInPlace(zmL1, zXml, zMap) ||
            zmL1.AllZones.Count != 1 ||
            !ReferenceEquals(zmL1.AllZones[0], origZone) ||
            origZone.label != "UpdatedZone" ||
            origZone.allowSow != false ||
            origZone.cells.Count != 2 ||
            !ReferenceEquals(zmL1.ZoneAt(new IntVec3(3, 0, 2)), origZone))
            throw new Exception("TryRefreshZoneManagerInPlace must preserve existing Zone C# instance identity and update fields/grid in-place");

        // 25. #96-1: ResolveExplicitFloatMenuTargetThingId never hijacks isGoto or unrelated options.
        var prevGame25 = Current.Game;
        try
        {
            var g25 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(g25, new List<Map> { zMap });
            Current.Game = g25;

            var gotoOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
            gotoOpt.isGoto = true;
            var plainOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
            var fakeTargetPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            fakeTargetPawn.thingIDNumber = 456;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeTargetPawn, (sbyte)0);
            gotoOpt.revalidateClickTarget = fakeTargetPawn;
            var revalOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
            revalOpt.revalidateClickTarget = fakeTargetPawn;
            var iconOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
            iconOpt.iconThing = fakeTargetPawn;
            if (UniversalIntentPatches.ResolveExplicitFloatMenuTargetThingId(gotoOpt) != -1 ||
                UniversalIntentPatches.ResolveExplicitFloatMenuTargetThingId(plainOpt) != -1 ||
                UniversalIntentPatches.ResolveExplicitFloatMenuTargetThingId(revalOpt) != 456 ||
                UniversalIntentPatches.ResolveExplicitFloatMenuTargetThingId(iconOpt) != 456)
                throw new Exception("ResolveExplicitFloatMenuTargetThingId must return -1 for isGoto/plain and thingIDNumber for explicit targets");
        }
        finally
        {
            Current.Game = prevGame25;
        }

        // 26. #80-L1 + #301-L1: TryRefreshModComponentPreservingGizmos reconciles existing child dictionary entries in place
        // (preserving C# identity + live Gizmos + invoking UpdateGizmos WITHOUT re-calling one-time FinalizeInit),
        // and invokes FinalizeInit only when a brand-new uninitialized entry has null Gizmo fields.
        var compL1 = new TestGizmoMapComponent(zMap);
        var origEntry1 = new TestGizmoZoneData { Flag = false, RuntimeGizmo = new Command_Action() };
        compL1.Entries[1] = origEntry1;
        if (!ClientSyncApplier.HasNonNullGizmoReference(compL1))
            throw new Exception("HasNonNullGizmoReference must detect Gizmo inside child Dictionary<int, IExposable> value");
        string compXml = "<RimCoopSave><entries><keys><li>1</li></keys><values><li><flag>True</flag></li></values></entries></RimCoopSave>";
        if (!ClientSyncApplier.TryRefreshModComponentPreservingGizmos(compL1, compXml, zMap) ||
            compL1.FinalizeInitCalls != 0 ||
            !ReferenceEquals(compL1.Entries[1], origEntry1) ||
            !compL1.Entries[1].Flag ||
            compL1.Entries[1].RuntimeGizmo == null ||
            origEntry1.UpdateGizmosCalls != 1)
            throw new Exception($"#301-L1 TryRefreshModComponentPreservingGizmos in-place failed: finalize={compL1.FinalizeInitCalls} sameRef={ReferenceEquals(compL1.Entries[1], origEntry1)} flag={compL1.Entries[1].Flag} updateCalls={origEntry1.UpdateGizmosCalls}");

        // Open-window rebase path (#111) preserves existing runtime Gizmos in place without duplicate FinalizeInit.
        ThingScribeSerializer.TrySerializeExposable(compL1, out string baseCompXml);
        string compXmlFalse = "<RimCoopSave><entries><keys><li>1</li></keys><values><li><flag>False</flag></li></values></entries></RimCoopSave>";
        if (!ExposableDiffSession.RebaseLiveExposableAgainstOpenBaseline(compL1, compXmlFalse, zMap, ref baseCompXml) ||
            compL1.FinalizeInitCalls != 0 ||
            !ReferenceEquals(compL1.Entries[1], origEntry1) ||
            compL1.Entries[1].Flag ||
            compL1.Entries[1].RuntimeGizmo == null ||
            origEntry1.UpdateGizmosCalls != 2)
            throw new Exception($"RebaseLiveExposableAgainstOpenBaseline gizmo preservation failed: finalize={compL1.FinalizeInitCalls} updateCalls={origEntry1.UpdateGizmosCalls}");

        // Brand-new dictionary entry (key 2) with null Gizmo field still falls back to FinalizeInit once (#80-L1).
        string compXmlWithNew = "<RimCoopSave><entries><keys><li>1</li><li>2</li></keys><values><li><flag>False</flag></li><li><flag>True</flag></li></values></entries></RimCoopSave>";
        if (!ClientSyncApplier.TryRefreshModComponentPreservingGizmos(compL1, compXmlWithNew, zMap) ||
            compL1.FinalizeInitCalls != 1 ||
            !compL1.Entries.TryGetValue(2, out var newEntry2) ||
            !newEntry2.Flag ||
            newEntry2.RuntimeGizmo == null)
            throw new Exception($"#80-L1 brand-new entry FinalizeInit fallback failed: finalize={compL1.FinalizeInitCalls}");

        // 27. #121-U1: GridDeltaKind.Pollution round-trip & coalescible classification.
        if (!HostSyncPublisher.IsCoalescibleGridKind(GridDeltaKind.Pollution))
            throw new Exception("GridDeltaKind.Pollution must be coalescible");
        var polBatch = new GridDeltaBatchMessage(555L, 0, new[] { new GridDeltaEntry(4, 7, GridDeltaKind.Pollution, string.Empty, 0f, true) });
        byte[] polWire = SyncWireCodec.EncodeGridDeltaBatch(polBatch);
        if (!SyncWireCodec.TryDecodeGridDeltaBatch(polWire, out var polDec) || polDec == null || polDec.Changes.Count != 1 ||
            polDec.Changes[0].Kind != GridDeltaKind.Pollution || !polDec.Changes[0].BoolValue)
            throw new Exception("GridDeltaKind.Pollution wire round-trip failed");

        // 28. #121-U5: Stateful mod Designator bool/int/enum mode fields encode & apply on cloned Designator without mutating original.
        var origModDes = new TestStatefulModDesignator { Adding = false, Brightness = 5, Mode = TestDesMode.Alt };
        if (!UniversalIntentPatches.TryEncodeCustomDesignatorDefFields(origModDes, out string encDesFields))
            throw new Exception("TryEncodeCustomDesignatorDefFields must encode bool/int/enum fields on non-core Designator");
        var hostSingletonDes = new TestStatefulModDesignator { Adding = true, Brightness = 0, Mode = TestDesMode.Default };
        var appliedDes = (TestStatefulModDesignator)NativeUniversalExecutors.ApplyCustomDesignatorDefFields(hostSingletonDes, encDesFields);
        if (ReferenceEquals(appliedDes, hostSingletonDes) ||
            !hostSingletonDes.Adding || hostSingletonDes.Brightness != 0 || hostSingletonDes.Mode != TestDesMode.Default ||
            appliedDes.Adding || appliedDes.Brightness != 5 || appliedDes.Mode != TestDesMode.Alt)
            throw new Exception($"ApplyCustomDesignatorDefFields mismatch: enc={encDesFields} applied=({appliedDes.Adding},{appliedDes.Brightness},{appliedDes.Mode})");

        // 29. #121-R3 & #121-R4: Pawn_EquipmentTracker/Pawn_ApparelTracker invalidate cross-ref cache & PurgePawnCustomCompHash cleans per-pawn entries.
        var fakeEq = (Pawn_EquipmentTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_EquipmentTracker));
        var fakeAp = (Pawn_ApparelTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_ApparelTracker));
        if (!ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(fakeEq) ||
            !ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(fakeAp))
            throw new Exception("ShouldInvalidateLiveCrossRefCacheAfterRefresh must include Pawn_EquipmentTracker and Pawn_ApparelTracker");

        var customCompHashField = typeof(ClientSyncApplier).GetField("_lastPawnCustomCompHash", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var customCompDict = (Dictionary<(int PawnId, int CompIndex), ulong>)customCompHashField.GetValue(applierR4)!;
        customCompDict[(42, 0)] = 100UL;
        customCompDict[(42, 1)] = 200UL;
        customCompDict[(99, 0)] = 300UL;
        applierR4.PurgePawnCustomCompHash(42);
        if (customCompDict.ContainsKey((42, 0)) || customCompDict.ContainsKey((42, 1)) || !customCompDict.ContainsKey((99, 0)))
            throw new Exception("PurgePawnCustomCompHash must remove all entries for the despawned pawn without touching other pawns");

        // 30. #127-R2 & #127-R3: ComputeConditionsSignature tracks MapBrightness/UniqueID/Duration, and ComputeResearchSignature tracks Anomaly knowledge projects.
        var gcm = new GameConditionManager(zMap);
        var condDef = new GameConditionDef { defName = "TestDarkness" };
        var cond = (GameCondition)RuntimeHelpers.GetUninitializedObject(typeof(GameCondition));
        cond.def = condDef; cond.startTick = 100; cond.Duration = 6000; cond.uniqueID = 1;
        gcm.ActiveConditions.Add(cond);
        ulong sigBright = HostSyncPublisher.ComputeConditionsSignature(gcm);
        var tracker = typeof(GameConditionManager).GetField("mapBrightnessTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gcm)!;
        tracker.GetType().GetField("brightness", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tracker, 0f);
        tracker.GetType().GetField("targetBrightness", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tracker, 0f);
        ulong sigDark = HostSyncPublisher.ComputeConditionsSignature(gcm);
        if (sigBright == sigDark)
            throw new Exception("ComputeConditionsSignature must change when MapBrightness transitions (e.g. UnnaturalDarkness Stage 2)");
        cond.Duration = 12000;
        if (HostSyncPublisher.ComputeConditionsSignature(gcm) == sigDark)
            throw new Exception("ComputeConditionsSignature must change when condition Duration changes");

        var rmR3 = new ResearchManager();
        var kpField = typeof(ResearchManager).GetField("currentAnomalyKnowledgeProjects", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var kCat = new KnowledgeCategoryDef { defName = "Basic" };
        var kProj1 = new ResearchProjectDef { defName = "DarkProjA" };
        var kProj2 = new ResearchProjectDef { defName = "DarkProjB" };
        kpField.SetValue(rmR3, new List<ResearchManager.KnowledgeCategoryProject> { new() { category = kCat, project = kProj1 } });
        ulong rmSig1 = HostSyncPublisher.ComputeResearchSignature(rmR3);
        ulong rmStruct1 = HostSyncPublisher.ComputeResearchStructuralSignature(rmR3);
        kpField.SetValue(rmR3, new List<ResearchManager.KnowledgeCategoryProject> { new() { category = kCat, project = kProj2 } });
        if (HostSyncPublisher.ComputeResearchSignature(rmR3) == rmSig1 ||
            HostSyncPublisher.ComputeResearchStructuralSignature(rmR3) == rmStruct1)
            throw new Exception("ComputeResearchSignature & ComputeResearchStructuralSignature must track currentAnomalyKnowledgeProjects");

        // 31. #127-U1..#127-U6: GrowthMoment NoTrait/trait round-trip, MechanitorControlGroup HostOnly relay, Royalty RefundPermits, TilePicker & DirectLocalClientCommand.
        if (WorldEventSync.GrowthMomentTrySetChoicesMethod == null)
            throw new Exception("WorldEventSync.GrowthMomentTrySetChoicesMethod must resolve ChoiceLetter_GrowthMoment.TrySetChoices");
        var fakeGm = (ChoiceLetter_GrowthMoment)RuntimeHelpers.GetUninitializedObject(typeof(ChoiceLetter_GrowthMoment));
        var sampleTraitDef = new TraitDef { defName = "TestKind" };
        var sampleTrait = new Trait(sampleTraitDef, 1);
        fakeGm.traitChoices = new List<Trait> { sampleTrait };
        string noTraitEnc = ColonyStateSync.EncodeGrowthMomentTrait(ChoiceLetter_GrowthMoment.NoTrait);
        if (noTraitEnc != ColonyStateSync.GrowthMomentNoTraitToken ||
            !ReferenceEquals(ColonyStateSync.ResolveGrowthMomentTrait(fakeGm, noTraitEnc), ChoiceLetter_GrowthMoment.NoTrait))
            throw new Exception("GrowthMoment NoTrait must round-trip via __NO_TRAIT__");
        string kindEnc = ColonyStateSync.EncodeGrowthMomentTrait(sampleTrait);
        if (kindEnc != "TestKind|1" || !ReferenceEquals(ColonyStateSync.ResolveGrowthMomentTrait(fakeGm, kindEnc), sampleTrait))
            throw new Exception($"GrowthMoment trait round-trip failed: {kindEnc}");

        var mechRelayMethod = typeof(ColonyStateSync).GetMethod(nameof(ColonyStateSync.ExecuteMechanitorControlGroupOnHost), BindingFlags.Public | BindingFlags.Static);
        var mechRelayAttr = mechRelayMethod?.GetCustomAttribute<RimCoopSyncAttribute>();
        if (mechRelayMethod == null || mechRelayAttr == null || mechRelayAttr.Mode != RelayMode.HostOnly)
            throw new Exception("ExecuteMechanitorControlGroupOnHost must be annotated with [RimCoopSync(RelayMode.HostOnly)]");
        foreach (var p in mechRelayMethod.GetParameters())
        {
            if (!UniversalActionRelay.IsWireTypeSupported(p.ParameterType, isTarget: false))
                throw new Exception($"ExecuteMechanitorControlGroupOnHost parameter {p.Name} ({p.ParameterType}) must be supported by UniversalActionRelay");
        }
        if (typeof(Pawn_RoyaltyTracker).GetMethod(nameof(Pawn_RoyaltyTracker.RefundPermits), new[] { typeof(int), typeof(Faction) }) == null)
            throw new Exception("Pawn_RoyaltyTracker.RefundPermits(int, Faction) must exist");
        if (typeof(TilePicker).GetMethod(nameof(TilePicker.StartTargeting_NewTemp)) == null)
            throw new Exception("TilePicker.StartTargeting_NewTemp must exist for RemotePromptBridge host isolation");

        var selectStorageCmd = (Command_SelectStorage)RuntimeHelpers.GetUninitializedObject(typeof(Command_SelectStorage));
        if (!UniversalIntentPatches.IsDirectLocalClientCommand(selectStorageCmd))
            throw new Exception("Command_SelectStorage must be a direct local client command");
        var fakeVat = (Building_GrowthVat)RuntimeHelpers.GetUninitializedObject(typeof(Building_GrowthVat));
        var vatMethod = typeof(Building_GrowthVat).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .First(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(void) && m.DeclaringType == typeof(Building_GrowthVat));
        var vatInspectAction = (Action)Delegate.CreateDelegate(typeof(Action), fakeVat, vatMethod);
        if (!UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "InspectGenes...", action = vatInspectAction }))
            throw new Exception("Building_GrowthVat InspectGenes... must be a direct local client command");
        if (UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "Cancel", action = vatInspectAction }))
            throw new Exception("Building_GrowthVat non-InspectGenes Command_Action must NOT be treated as local-only");
        var fakeConsole = (CompPilotConsole)RuntimeHelpers.GetUninitializedObject(typeof(CompPilotConsole));
        var consoleMethod = typeof(CompPilotConsole).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .First(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(void) && m.DeclaringType == typeof(CompPilotConsole));
        var consoleAction = (Action)Delegate.CreateDelegate(typeof(Action), fakeConsole, consoleMethod);
        if (!UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "ViewRange", action = consoleAction }))
            throw new Exception("CompPilotConsole ViewRange must be a direct local client command");
        if (UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "DEV: Launch instantly", action = consoleAction }))
            throw new Exception("CompPilotConsole DEV Launch must NOT be treated as local-only");

        // 32. #138 follow-ups: ResetPawnGeneTrackerCaches clears all 9 cached fields + Pawn_GeneTracker cross-ref domain + ulong bit-63 enum Designator round-trip.
        var fakeGeneTracker = (Pawn_GeneTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GeneTracker));
        if (!ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(fakeGeneTracker))
            throw new Exception("ShouldInvalidateLiveCrossRefCacheAfterRefresh must include Pawn_GeneTracker");
        typeof(Pawn_GeneTracker).GetField("cachedGenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, new List<Gene>());
        typeof(Pawn_GeneTracker).GetField("cachedHasCustomXenotype", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, (bool?)true);
        typeof(Pawn_GeneTracker).GetField("cachedGenesAffectAge", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, (bool?)true);
        typeof(Pawn_GeneTracker).GetField("cachedTattoosVisible", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, (bool?)false);
        typeof(Pawn_GeneTracker).GetField("cachedWaterCellCost", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, (int?)12);
        typeof(Pawn_GeneTracker).GetField("hasCachedWaterCost", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, true);
        var dmgDict = new Dictionary<DamageDef, float> { [new DamageDef { defName = "TestDmg" }] = 0.5f };
        typeof(Pawn_GeneTracker).GetField("cachedDamageFactors", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fakeGeneTracker, dmgDict);
        ThingScribeSerializer.ResetPawnGeneTrackerCaches(fakeGeneTracker);
        if (typeof(Pawn_GeneTracker).GetField("cachedGenes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fakeGeneTracker) != null ||
            typeof(Pawn_GeneTracker).GetField("cachedHasCustomXenotype", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fakeGeneTracker) != null ||
            (bool)typeof(Pawn_GeneTracker).GetField("hasCachedWaterCost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fakeGeneTracker)! ||
            dmgDict.Count != 0)
            throw new Exception("ResetPawnGeneTrackerCaches must clear cachedGenes, cachedHasCustomXenotype, hasCachedWaterCost, and cachedDamageFactors");

        var ulongDes = new TestStatefulModDesignator { HighBits = TestUlongDesFlags.TopBit };
        if (!UniversalIntentPatches.TryEncodeCustomDesignatorDefFields(ulongDes, out string encUlong))
            throw new Exception("TryEncodeCustomDesignatorDefFields must encode ulong enum with bit 63 set without OverflowException");
        var appliedUlong = (TestStatefulModDesignator)NativeUniversalExecutors.ApplyCustomDesignatorDefFields(
            new TestStatefulModDesignator { HighBits = TestUlongDesFlags.None }, encUlong);
        if (appliedUlong.HighBits != TestUlongDesFlags.TopBit)
            throw new Exception($"ulong enum bit-63 round-trip mismatch: {appliedUlong.HighBits} (enc={encUlong})");

        // 33. #151-R1..#151-R4: Door ClearReachabilityCache / Biosculpter biotunedTo / Bookcase cachedBeauty reflection bindings + AgentPerception.ResolveMap fail-closed on explicit missing mapId.
        if (ThingScribeSerializer.BuildingDoorClearReachabilityCacheMethod == null)
            throw new Exception("BuildingDoorClearReachabilityCacheMethod must resolve Building_Door.ClearReachabilityCache(Map)");
        if (ThingScribeSerializer.CompBiosculpterPodBiotunedToField == null)
            throw new Exception("CompBiosculpterPodBiotunedToField must resolve CompBiosculpterPod.biotunedTo");
        if (ThingScribeSerializer.BuildingBookcaseCachedBeautyField == null)
            throw new Exception("BuildingBookcaseCachedBeautyField must resolve Building_Bookcase.cachedBeauty");
        var prevGame33 = Current.Game;
        try
        {
            var g33 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(g33, new List<Map> { zMap });
            Current.Game = g33;
            var missingMapArgs = new System.Text.Json.Nodes.JsonObject { ["mapId"] = 99999 };
            if (RimCoop.Agent.AgentPerception.ResolveMap(missingMapArgs) != null)
                throw new Exception("AgentPerception.ResolveMap must fail closed (return null) when an explicit mapId does not match any live map");
            var matchingMapArgs = new System.Text.Json.Nodes.JsonObject { ["mapId"] = zMap.uniqueID };
            if (!ReferenceEquals(RimCoop.Agent.AgentPerception.ResolveMap(matchingMapArgs), zMap))
                throw new Exception("AgentPerception.ResolveMap must resolve an explicit matching mapId");
            if (!ReferenceEquals(RimCoop.Agent.AgentPerception.ResolveMap(new System.Text.Json.Nodes.JsonObject()), zMap))
                throw new Exception("AgentPerception.ResolveMap must still fall back to live map when mapId is omitted");
        }
        finally
        {
            Current.Game = prevGame33;
        }

        // 34. #151-U1..#151-U5: ITab_PenFood allowlisted, StorageGroupUtility SelectAllLinked local-only, CompFlickable.wantSwitchOn binding, UniversalPawnTableSync ShouldSnapshotHeader drag support.
        if (GenericITabCompSync.IsExcludedITabType(typeof(ITab_PenFood)))
            throw new Exception("ITab_PenFood must NOT be excluded from GenericITabCompSync");
        var sgMethod = typeof(StorageGroupUtility).GetNestedTypes(BindingFlags.NonPublic)
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .First(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(void));
        var sgTarget = RuntimeHelpers.GetUninitializedObject(sgMethod.DeclaringType!);
        var sgAction = (Action)Delegate.CreateDelegate(typeof(Action), sgTarget, sgMethod);
        if (!UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "SelectAllLinked", action = sgAction }))
            throw new Exception("StorageGroupUtility SelectAllLinked must be a direct local client command");
        if (UniversalIntentPatches.IsDirectLocalClientCommand(new Command_Action { defaultLabel = "LinkStorageSettings", action = sgAction }))
            throw new Exception("StorageGroupUtility non-SelectAllLinked command must NOT be treated as local-only");
        if (ColonyStateSync.CompFlickableWantSwitchOnField == null)
            throw new Exception("ColonyStateSync.CompFlickableWantSwitchOnField must resolve CompFlickable.wantSwitchOn");
        var hdrRect = new UnityEngine.Rect(0f, 0f, 40f, 24f);
        if (!UniversalPawnTableSync.ShouldSnapshotHeader(hdrRect, UnityEngine.EventType.MouseDrag, new UnityEngine.Vector2(90f, 10f), isMouseButtonHeld: true, isDraggingThisHeader: true))
            throw new Exception("ShouldSnapshotHeader must keep tracking MouseDrag even outside headerRect while dragging that header");
        if (UniversalPawnTableSync.ShouldSnapshotHeader(hdrRect, UnityEngine.EventType.MouseDrag, new UnityEngine.Vector2(90f, 10f), isMouseButtonHeld: true, isDraggingThisHeader: false))
            throw new Exception("ShouldSnapshotHeader must ignore MouseDrag outside headerRect when not dragging that header");

        // 35. #151-L1: IsNonCoreCopySettingsCommand matches non-core Command_Action with CopySettings icon, excludes core StorageSettingsClipboard and non-Copy icons.
        var fakeCopyTex = (UnityEngine.Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(UnityEngine.Texture2D));
        var fakeOtherTex = (UnityEngine.Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(UnityEngine.Texture2D));
        var modCopyCmd = new Command_Action { defaultLabel = "Copy settings", icon = fakeCopyTex, action = () => { } };
        var modPasteCmd = new Command_Action { defaultLabel = "Paste settings", icon = fakeOtherTex, action = () => { } };
        var coreCopyCmd = new Command_Action { defaultLabel = "Copy settings", icon = fakeCopyTex, action = sgAction };
        if (!UniversalIntentPatches.IsNonCoreCopySettingsCommand(modCopyCmd, fakeCopyTex))
            throw new Exception("IsNonCoreCopySettingsCommand must return true for non-core Command_Action using CopySettings icon");
        if (UniversalIntentPatches.IsNonCoreCopySettingsCommand(modPasteCmd, fakeCopyTex))
            throw new Exception("IsNonCoreCopySettingsCommand must return false when icon does not match CopySettings");
        if (UniversalIntentPatches.IsNonCoreCopySettingsCommand(coreCopyCmd, fakeCopyTex))
            throw new Exception("IsNonCoreCopySettingsCommand must return false for core RimWorld Command_Action");

        // 36. #161-R2, #161-R3, #161-U1, #161-U2: Pawn guest/guilt/ideo/royalty signature, EntityCodex/Analysis signatures & codec, FloatMenu QueueOrder wire round-trip, drafted exitMapOnArrival fallback.
        var sigPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        sigPawn.guest = (Pawn_GuestTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GuestTracker));
        sigPawn.guest.resistance = 12.0f;
        sigPawn.guilt = new Pawn_GuiltTracker(sigPawn);
        sigPawn.ideo = (Pawn_IdeoTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_IdeoTracker));
        typeof(Pawn_IdeoTracker).GetField("certaintyInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sigPawn.ideo, 0.80f);
        ulong pSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(sigPawn);
        sigPawn.guest.resistance = 8.5f;
        ulong pSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(sigPawn);
        sigPawn.guilt.awaitingExecution = true;
        ulong pSig3 = HostSyncPublisher.ComputePawnTradeInventorySignature(sigPawn);
        typeof(Pawn_IdeoTracker).GetField("certaintyInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sigPawn.ideo, 0.50f);
        ulong pSig4 = HostSyncPublisher.ComputePawnTradeInventorySignature(sigPawn);
        if (pSig1 == pSig2 || pSig2 == pSig3 || pSig3 == pSig4)
            throw new Exception("ComputePawnTradeInventorySignature must react to guest.resistance, guilt.awaitingExecution, and ideo.Certainty");

        var codex = (EntityCodex)RuntimeHelpers.GetUninitializedObject(typeof(EntityCodex));
        var discSet = new HashSet<ThingDef>();
        typeof(EntityCodex).GetField("discoveredEntities", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(codex, discSet);
        ulong cSig1 = HostSyncPublisher.ComputeEntityCodexSignature(codex);
        discSet.Add(new ThingDef { defName = "TestAnomalyEntity" });
        if (HostSyncPublisher.ComputeEntityCodexSignature(codex) == cSig1)
            throw new Exception("ComputeEntityCodexSignature must react to newly discovered entities");

        var am = new AnalysisManager();
        ulong aSig1 = HostSyncPublisher.ComputeAnalysisSignature(am);
        am.AddAnalysisTask(77, 3);
        ulong aSig2 = HostSyncPublisher.ComputeAnalysisSignature(am);
        am.TryIncrementAnalysisProgress(77, out _);
        if (aSig1 == aSig2 || HostSyncPublisher.ComputeAnalysisSignature(am) == aSig2)
            throw new Exception("ComputeAnalysisSignature must react to added and incremented analysis tasks");

        var ecWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1L, -1, MapSubstateKind.EntityCodex, "<a/>"));
        var anWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1L, -1, MapSubstateKind.Analysis, "<b/>"));
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(ecWire, out var ecDec) || ecDec?.Kind != MapSubstateKind.EntityCodex ||
            !SyncWireCodec.TryDecodeMapSubstateScribe(anWire, out var anDec) || anDec?.Kind != MapSubstateKind.Analysis)
            throw new Exception("SyncWireCodec must round-trip MapSubstateKind.EntityCodex and Analysis");

        var fmQueued = new FloatMenuInvokePayload(99L, 0, 5, 10, 20, new[] { 873 }, "Haul steel", 2, 123L, 456L, 500, 10.5f, 20.5f, QueueOrder: true);
        byte[] fmQueuedWire = UniversalIntentProtocol.EncodeFloatMenu(fmQueued);
        if (!UniversalIntentProtocol.TryDecodeFloatMenu(fmQueuedWire, out var fmQueuedDec) || !fmQueuedDec.QueueOrder || fmQueuedDec.TargetThingId != 500)
            throw new Exception("FloatMenuInvokePayload must round-trip QueueOrder=true");
        var fmNormal = fmQueued with { QueueOrder = false };
        byte[] fmNormalWire = UniversalIntentProtocol.EncodeFloatMenu(fmNormal);
        if (!UniversalIntentProtocol.TryDecodeFloatMenu(fmNormalWire, out var fmNormalDec) || fmNormalDec.QueueOrder)
            throw new Exception("FloatMenuInvokePayload must round-trip QueueOrder=false cleanly");

        var exitJob = new Verse.AI.Job { def = JobDefOf.Goto, exitMapOnArrival = true };
        if (MirrorCommandPatches.ShouldUseFastDraftedMoveOrder(sigPawn, exitJob))
            throw new Exception("Drafted Goto with exitMapOnArrival=true must NOT use fast MovePawn branch");

        // 37. #164-R2, #164-R3, #164-U1..U3: GasGrid signature & codec, GridDeltaKind.Sand/UnderTerrain codec & coalescing, Dialog CheckForErrors/Action bindings.
        var gasGrid = (GasGrid)RuntimeHelpers.GetUninitializedObject(typeof(GasGrid));
        typeof(GasGrid).GetField("gasDensity", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gasGrid, new uint[4]);
        typeof(GasGrid).GetField("anyGasEverAdded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gasGrid, false);
        if (HostSyncPublisher.ComputeGasGridSignature(gasGrid) != 0UL)
            throw new Exception("ComputeGasGridSignature must return 0 when CalculateGasEffects is false");
        typeof(GasGrid).GetField("anyGasEverAdded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gasGrid, true);
        ((uint[])typeof(GasGrid).GetField("gasDensity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gasGrid)!)[2] = 120u;
        ulong gasSig1 = HostSyncPublisher.ComputeGasGridSignature(gasGrid);
        ((uint[])typeof(GasGrid).GetField("gasDensity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gasGrid)!)[2] = 200u;
        if (gasSig1 == 0UL || HostSyncPublisher.ComputeGasGridSignature(gasGrid) == gasSig1)
            throw new Exception("ComputeGasGridSignature must react to gasDensity changes");

        var gasSubWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1L, 0, MapSubstateKind.GasGrid, "<g/>"));
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(gasSubWire, out var gasSubDec) || gasSubDec?.Kind != MapSubstateKind.GasGrid)
            throw new Exception("SyncWireCodec must round-trip MapSubstateKind.GasGrid");
        if (!HostSyncPublisher.IsCoalescibleGridKind(GridDeltaKind.Sand) || HostSyncPublisher.IsCoalescibleGridKind(GridDeltaKind.UnderTerrain))
            throw new Exception("Sand must be coalescible and UnderTerrain must be ordered");
        var sandUnderWire = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(1L, 0, new[]
        {
            new GridDeltaEntry(4, 5, GridDeltaKind.Sand, string.Empty, 0.75f, false),
            new GridDeltaEntry(6, 7, GridDeltaKind.UnderTerrain, "Soil", 0f, false)
        }));
        if (!SyncWireCodec.TryDecodeGridDeltaBatch(sandUnderWire, out var sandUnderDec) ||
            sandUnderDec == null || sandUnderDec.Changes.Count != 2 ||
            sandUnderDec.Changes[0].Kind != GridDeltaKind.Sand || Math.Abs(sandUnderDec.Changes[0].FloatValue - 0.75f) > 0.001f ||
            sandUnderDec.Changes[1].Kind != GridDeltaKind.UnderTerrain || sandUnderDec.Changes[1].DefName != "Soil")
            throw new Exception("SyncWireCodec must round-trip GridDeltaKind.Sand and UnderTerrain");

        if (RitualAndLaunchSync.LoadTransporters_CheckForErrorsMethod == null ||
            RitualAndLaunchSync.LoadTransporters_TryAcceptMethod == null ||
            RitualAndLaunchSync.BeginRitual_ActionField == null ||
            ColonyDialogAndCaravanSync.SplitCaravan_CheckForErrorsMethod == null)
            throw new Exception("Dialog_LoadTransporters, Dialog_BeginRitual.action, and Dialog_SplitCaravan.CheckForErrors bindings must resolve");

        // 38. #174-U2, #174-R1..R3: WorldRoutePlanner.ShouldStop binding, GridDeltaKind.DeepResource coalescing & wire round-trip, RoomTemperatures & WaterBodies wire + signatures.
        if (typeof(RimWorld.Planet.WorldRoutePlanner).GetProperty("ShouldStop", BindingFlags.Instance | BindingFlags.NonPublic)?.GetGetMethod(true) == null)
            throw new Exception("WorldRoutePlanner.ShouldStop getter must exist");
        if (HostSyncPublisher.RoomVacuumField == null)
            throw new Exception("HostSyncPublisher.RoomVacuumField must resolve Room.vacuum");
        if (!HostSyncPublisher.IsCoalescibleGridKind(GridDeltaKind.DeepResource))
            throw new Exception("GridDeltaKind.DeepResource must be coalescible");
        var deepWire = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(1L, 0, new[]
        {
            new GridDeltaEntry(12, 14, GridDeltaKind.DeepResource, "Steel", 300f, false)
        }));
        if (!SyncWireCodec.TryDecodeGridDeltaBatch(deepWire, out var deepDec) ||
            deepDec == null || deepDec.Changes.Count != 1 ||
            deepDec.Changes[0].Kind != GridDeltaKind.DeepResource || deepDec.Changes[0].DefName != "Steel" ||
            Math.Abs(deepDec.Changes[0].FloatValue - 300f) > 0.001f)
            throw new Exception("SyncWireCodec must round-trip GridDeltaKind.DeepResource");
        var rtWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1L, 0, MapSubstateKind.RoomTemperatures, "10,12,-10.5,0;"));
        var wbWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1L, 0, MapSubstateKind.WaterBodies, "3,4,42.5;"));
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(rtWire, out var rtDec) || rtDec?.Kind != MapSubstateKind.RoomTemperatures ||
            !SyncWireCodec.TryDecodeMapSubstateScribe(wbWire, out var wbDec) || wbDec?.Kind != MapSubstateKind.WaterBodies)
            throw new Exception("SyncWireCodec must round-trip MapSubstateKind.RoomTemperatures and WaterBodies");
        var wbTracker = (WaterBodyTracker)RuntimeHelpers.GetUninitializedObject(typeof(WaterBodyTracker));
        var wb1 = (WaterBody)RuntimeHelpers.GetUninitializedObject(typeof(WaterBody));
        wb1.rootCell = new IntVec3(5, 0, 6);
        typeof(WaterBody).GetField("population", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(wb1, 45.2f);
        typeof(WaterBodyTracker).GetField("bodies", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(wbTracker, new List<WaterBody> { wb1 });
        ulong wbSig1 = HostSyncPublisher.ComputeWaterBodiesSignature(wbTracker);
        string wbPayload1 = HostSyncPublisher.BuildWaterBodiesPayload(wbTracker);
        typeof(WaterBody).GetField("population", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(wb1, 30.0f);
        if (wbPayload1 != "5,6,45.2;" || HostSyncPublisher.ComputeWaterBodiesSignature(wbTracker) == wbSig1)
            throw new Exception($"WaterBodies signature/payload mismatch: payload='{wbPayload1}'");

        // 39. #179-R1 & #179-R2: FindHeldThingOnMapPawns resolves gear/inventory inside spawned Corpses; ApplyRoomTemperaturesPayload rejects NaN/Infinity without throwing.
        var corpseMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        corpseMap.listerThings = new ListerThings(ListerThingsUse.Global);
        var deadPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        deadPawn.stackCount = 1;
        deadPawn.equipment = new Pawn_EquipmentTracker(deadPawn);
        var corpseGun = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        corpseGun.thingIDNumber = 77441;
        corpseGun.stackCount = 1;
        var eqOwner = (ThingOwner<ThingWithComps>)typeof(Pawn_EquipmentTracker).GetField("equipment", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(deadPawn.equipment)!;
        ((List<ThingWithComps>)typeof(ThingOwner<ThingWithComps>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(eqOwner)!).Add(corpseGun);
        var spawnedCorpse = (Corpse)RuntimeHelpers.GetUninitializedObject(typeof(Corpse));
        spawnedCorpse.def = new ThingDef { defName = "Corpse_Human", thingClass = typeof(Corpse) };
        var corpseInner = new ThingOwner<Pawn>(spawnedCorpse, oneStackOnly: true);
        ((List<Pawn>)typeof(ThingOwner<Pawn>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(corpseInner)!).Add(deadPawn);
        typeof(Corpse).GetField("innerContainer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(spawnedCorpse, corpseInner);
        var corpseList = new List<Thing> { spawnedCorpse };
        ((List<Thing>[])typeof(ListerThings).GetField("listsByGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(corpseMap.listerThings)!)[(int)ThingRequestGroup.Corpse] = corpseList;
        if (!ReferenceEquals(UniversalTransferableRelay.FindHeldThingOnMapPawns(corpseMap, 77441), corpseGun))
            throw new Exception("FindHeldThingOnMapPawns must resolve equipment held inside spawned Corpses for Reform Caravan");
        ClientSyncApplier.ApplyRoomTemperaturesPayload(zMap, "0,0,NaN,Infinity;0,0,20,-Infinity;");

        // 40. #179-U1..U3: Dialog_ReformIdeo/ConfigureIdeo excluded from Host forcePause proxy; Dialog_GiveName never exposes raw C# type name; Dialog_ChooseNewWanderers proxy builds 3 options; ReconcileStorageGroupMembers clears stale Frame/Blueprint groups.
        var fakeReformIdeo = (Dialog_ReformIdeo)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ReformIdeo));
        fakeReformIdeo.forcePause = true;
        var fakeConfigIdeo = (Dialog_ConfigureIdeo)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ConfigureIdeo));
        fakeConfigIdeo.forcePause = true;
        if (WorldEventSync.IsSyncableHostForcePauseModal(fakeReformIdeo) || WorldEventSync.IsSyncableHostForcePauseModal(fakeConfigIdeo))
            throw new Exception("Dialog_ReformIdeo and Dialog_ConfigureIdeo must NOT be proxied as Host forcePause modals");
        var fakeGiveName = (Dialog_NamePlayerFactionAndSettlement)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePlayerFactionAndSettlement));
        WorldEventSync.BuildDialogGiveNameLocalizedText(fakeGiveName, useSecond: true, "Alpha", "Beta", out string gnTitle, out string gnBody);
        if (gnTitle.Contains("Dialog_", StringComparison.Ordinal) || gnBody.Contains("Dialog_", StringComparison.Ordinal))
            throw new Exception($"Dialog_GiveName proxy must never expose raw C# type name: title='{gnTitle}' body='{gnBody}'");
        WorldEventSync.BuildDialogChooseNewWanderersProxy(out _, out _, out var wandererOpts);
        if (wandererOpts.Count != 3)
            throw new Exception($"Dialog_ChooseNewWanderers proxy must have 3 options (Confirm/Randomize/Cancel), got {wandererOpts.Count}");
        var sgMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        sgMap.storageGroups = new StorageGroupManager(sgMap);
        sgMap.listerThings = new ListerThings(ListerThingsUse.Global);
        var staleBp = (Blueprint_Storage)RuntimeHelpers.GetUninitializedObject(typeof(Blueprint_Storage));
        ((IStorageGroupMember)staleBp).Group = (StorageGroup)RuntimeHelpers.GetUninitializedObject(typeof(StorageGroup));
        ((List<Thing>[])typeof(ListerThings).GetField("listsByGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sgMap.listerThings)!)[(int)ThingRequestGroup.Blueprint] = new List<Thing> { staleBp };
        ClientSyncApplier.ReconcileStorageGroupMembers(sgMap);
        if (((IStorageGroupMember)staleBp).Group != null)
            throw new Exception("ReconcileStorageGroupMembers must clear stale StorageGroup links on Blueprint_Storage");

        // 41. #182-L1: Drafted move with queue=true must bypass non-queueing FloatMenu shortcut so TryTakeOrderedJob(..., queueOrder=true) runs.
        var dummyMoveOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
        if (RimCoop.Agent.AgentGameplayActions.ShouldUseFloatMenuForDraftedMove(queueOrder: true, dummyMoveOpt) ||
            !RimCoop.Agent.AgentGameplayActions.ShouldUseFloatMenuForDraftedMove(queueOrder: false, dummyMoveOpt))
            throw new Exception("ShouldUseFloatMenuForDraftedMove must return false when queueOrder=true and true when queueOrder=false with moveOpt");

        // 42. #189-U1: VisitorTabBeforeState snapshots BillStackSig so direct Bills.Remove(bill) (e.g. unchecking Hemogen farm) is detected.
        var vst = new ColonyStateSync.VisitorTabBeforeState(sigPawn, MedicalCareCategory.Best, null, -1, 123456UL);
        if (vst.BillStackSig != 123456UL)
            throw new Exception("VisitorTabBeforeState must retain BillStackSig");

        // 43. #210-R1..R3 & #210-U1..U4: Ping bounds/cap + missing-map jump rejection + Reset clears ping/HUD transient state + chat modal occlusion + localized companion event & fallback player names.
        var prevGame43 = Current.Game;
        var prevProg43 = Current.ProgramState;
        try
        {
            var pingMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            pingMap.uniqueID = 4301;
            pingMap.info = new MapInfo { Size = new IntVec3(50, 1, 50) };
            var g43 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            const BindingFlags allInst43 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            typeof(Game).GetField("maps", allInst43)!.SetValue(g43, new List<Map> { pingMap });
            typeof(Game).GetField("currentMapIndex", allInst43)!.SetValue(g43, (sbyte)0);
            Current.Game = g43;
            Current.ProgramState = ProgramState.Playing;

            CoopPresenceManager.Reset();
            // Reject NaN, missing map, negative (-0.5 -> FloorToInt -1), and out-of-bounds
            if (CoopPresenceManager.ApplyPingLocally(new CoopEventPayload(1L, CoopEventKind.Ping, 2, 4301, float.NaN, 10f, 0, "P", "")))
                throw new Exception("ApplyPingLocally must reject NaN coordinates");
            if (CoopPresenceManager.ApplyPingLocally(new CoopEventPayload(1L, CoopEventKind.Ping, 2, 9999, 10f, 10f, 0, "P", "")))
                throw new Exception("ApplyPingLocally must reject missing mapId");
            if (CoopPresenceManager.ApplyPingLocally(new CoopEventPayload(1L, CoopEventKind.Ping, 2, 4301, -0.5f, 10f, 0, "P", "")))
                throw new Exception("ApplyPingLocally must reject negative fractional coordinates (-0.5f)");
            if (CoopPresenceManager.ApplyPingLocally(new CoopEventPayload(1L, CoopEventKind.Ping, 2, 4301, 50f, 10f, 0, "P", "")))
                throw new Exception("ApplyPingLocally must reject out-of-bounds coordinates");
            if (CoopPresenceManager.Pings.Count != 0)
                throw new Exception("Rejected pings must not enter ActivePings");

            // Cap at MaxActivePings (32)
            for (int p = 0; p < CoopPresenceManager.MaxActivePings + 8; p++)
            {
                if (!CoopPresenceManager.ApplyPingLocally(new CoopEventPayload(1L, CoopEventKind.Ping, 2, 4301, 10f, 10f, 0, "", $"L{p}")))
                    throw new Exception($"Valid ping #{p} should succeed");
            }
            if (CoopPresenceManager.Pings.Count != CoopPresenceManager.MaxActivePings)
                throw new Exception($"ActivePings must be capped at {CoopPresenceManager.MaxActivePings}, got {CoopPresenceManager.Pings.Count}");

            // Missing-map TryJumpToPing must fail closed (no CurrentMap fallback)
            if (RimCoop.UI.RimCoopPingOverlay.TryJumpToPing(9999, new IntVec3(10, 0, 10)))
                throw new Exception("TryJumpToPing must return false for missing mapId instead of falling back to CurrentMap");

            // CoopPresenceManager.Reset clears OffScreenHitboxes and RimCoopStatusHud drag/toast state
            var hitboxesField = typeof(RimCoop.UI.RimCoopPingOverlay).GetField("OffScreenHitboxes", BindingFlags.Static | BindingFlags.NonPublic)!;
            var hitboxesList = (System.Collections.IList)hitboxesField.GetValue(null)!;
            var hitboxType = typeof(RimCoop.UI.RimCoopPingOverlay).GetNestedType("OffScreenPingHitbox", BindingFlags.NonPublic)!;
            hitboxesList.Add(Activator.CreateInstance(hitboxType, new UnityEngine.Rect(0, 0, 10, 10), 4301, new IntVec3(10, 0, 10))!);
            var dragField = typeof(RimCoop.UI.RimCoopStatusHud).GetField("_draggingPill", BindingFlags.Static | BindingFlags.NonPublic)!;
            dragField.SetValue(null, true);
            CoopPresenceManager.Reset();
            if (hitboxesList.Count != 0 || (bool)dragField.GetValue(null)!)
                throw new Exception("CoopPresenceManager.Reset must clear RimCoopPingOverlay.OffScreenHitboxes and RimCoopStatusHud._draggingPill");

            // #210-U1: Fallback player display name & Companion event line must never expose raw Peer / snake_case type
            string fallbackPlayer = RimCoop.UI.RimCoopChatOverlay.ResolvePlayerDisplayName(3, "");
            if (fallbackPlayer.Contains("Peer", StringComparison.Ordinal))
                throw new Exception($"ResolvePlayerDisplayName must not expose 'Peer': got '{fallbackPlayer}'");
            var evJson = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "peer_joined",
                ["summary"] = "Peer #3 (Alice) joined.",
                ["data"] = new System.Text.Json.Nodes.JsonObject { ["peerId"] = 3, ["name"] = "Alice" }
            };
            string formattedEv = RimCoop.UI.Window_RimCoopCompanion.FormatCompanionEventLine(evJson);
            if (formattedEv.Contains("peer_joined", StringComparison.Ordinal) || formattedEv.Contains("Peer #", StringComparison.Ordinal) || !formattedEv.Contains("Alice", StringComparison.Ordinal))
                throw new Exception($"FormatCompanionEventLine must localize event type & summary: got '{formattedEv}'");

            // #210-U3: Foreground modal dialog above Window_RimCoopChat blocks chat Enter/Escape hijack
            var fakeChat = (RimCoop.UI.Window_RimCoopChat)RuntimeHelpers.GetUninitializedObject(typeof(RimCoop.UI.Window_RimCoopChat));
            fakeChat.layer = WindowLayer.Dialog;
            var fakeModal = (TestModOwnerWindow)RuntimeHelpers.GetUninitializedObject(typeof(TestModOwnerWindow));
            fakeModal.layer = WindowLayer.Dialog;
            var soloList = new List<Window> { fakeChat };
            var occludedList = new List<Window> { fakeChat, fakeModal };
            if (!RimCoop.UI.RimCoopChatOverlay.CanChatWindowClaimTopLevelKeys(fakeChat, soloList))
                throw new Exception("Topmost Window_RimCoopChat must be allowed to claim Enter/Escape");
            if (RimCoop.UI.RimCoopChatOverlay.CanChatWindowClaimTopLevelKeys(fakeChat, occludedList))
                throw new Exception("Occluded Window_RimCoopChat must NOT steal Enter/Escape from foreground Dialog window");
        }
        finally
        {
            CoopPresenceManager.Reset();
            Current.Game = prevGame43;
            Current.ProgramState = prevProg43;
        }

        // 44. #219-L1: RunAsLocalOnlyFeedback sets IsApplyingRemote without bumping RemoteApplyGeneration and suppresses Host Messages_Message_Postfix duplicate re-broadcast.
        long genBefore44 = MirrorSyncRuntime.RemoteApplyGeneration;
        bool insideRemote44 = false;
        MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
        {
            insideRemote44 = MirrorSyncRuntime.IsApplyingRemote;
        });
        if (!insideRemote44 || MirrorSyncRuntime.IsApplyingRemote || MirrorSyncRuntime.RemoteApplyGeneration != genBefore44)
            throw new Exception("RunAsLocalOnlyFeedback must toggle IsApplyingRemote cleanly in try/finally without bumping RemoteApplyGeneration");

        // 45. #230-R1..R4 & #230-U1..U4: Sync-boundary & local-UI isolation suite.
        // 45a (#230-R2): LocalUiScribeFilter strips local-UI fields, drops pure-UI diffs, and preserves recipient local UI coords/overlays.
        string hostMiaXml = "<comp><overlayPosX>120</overlayPosX><overlayPosY>80</overlayPosY><zoomiesSchedule>42</zoomiesSchedule><isOpen>True</isOpen><mineSightShowOreOverlay>True</mineSightShowOreOverlay></comp>";
        string clientMiaXml = "<comp><overlayPosX>940</overlayPosX><overlayPosY>610</overlayPosY><zoomiesSchedule>10</zoomiesSchedule><isOpen>False</isOpen><mineSightShowOreOverlay>False</mineSightShowOreOverlay></comp>";
        string strippedHostMia = LocalUiScribeFilter.StripLocalUiFields(hostMiaXml);
        if (strippedHostMia.Contains("overlayPos", StringComparison.Ordinal) ||
            strippedHostMia.Contains("isOpen", StringComparison.Ordinal) ||
            strippedHostMia.Contains("mineSightShowOreOverlay", StringComparison.Ordinal) ||
            !strippedHostMia.Contains("<zoomiesSchedule>42</zoomiesSchedule>", StringComparison.Ordinal))
        {
            throw new Exception($"StripLocalUiFields failed: '{strippedHostMia}'");
        }
        string uiOnlyMoved = "<comp><overlayPosX>999</overlayPosX><overlayPosY>610</overlayPosY><zoomiesSchedule>10</zoomiesSchedule><isOpen>True</isOpen><mineSightShowOreOverlay>True</mineSightShowOreOverlay></comp>";
        if (!ThingScribeSerializer.TryBuildExposableTopLevelDiff(clientMiaXml, uiOnlyMoved, out string uiOnlyDiff))
            throw new Exception("Expected raw diff for UI-only move");
        if (LocalUiScribeFilter.StripLocalUiFieldsFromDiff(uiOnlyDiff, out _))
            throw new Exception("Pure local-UI diff must be stripped to empty (0 network packets)");
        string splicedMia = LocalUiScribeFilter.PreserveRecipientLocalUiFields(hostMiaXml, clientMiaXml);
        if (!splicedMia.Contains("<zoomiesSchedule>42</zoomiesSchedule>", StringComparison.Ordinal) ||
            !splicedMia.Contains("<overlayPosX>940</overlayPosX>", StringComparison.Ordinal) ||
            !splicedMia.Contains("<overlayPosY>610</overlayPosY>", StringComparison.Ordinal) ||
            !splicedMia.Contains("<isOpen>False</isOpen>", StringComparison.Ordinal))
        {
            throw new Exception($"PreserveRecipientLocalUiFields must update gameplay while preserving Client local UI: '{splicedMia}'");
        }

        // 45b (#230-R1): PassiveModHud rejects draggable/closable/minimap windows, never adopts Client-opened HUDs, and respects Client dismissal until Host cycles off+on.
        var draggableHud = (TestDraggableModHud)RuntimeHelpers.GetUninitializedObject(typeof(TestDraggableModHud));
        draggableHud.layer = WindowLayer.GameUI;
        draggableHud.draggable = true;
        if (HostSyncPublisher.IsPassiveModHudWindow(draggableHud))
            throw new Exception("Draggable mod HUD must NOT be classified as a passive Host-synced HUD");
        var miniMapHud = (TestMiniMapHud)RuntimeHelpers.GetUninitializedObject(typeof(TestMiniMapHud));
        miniMapHud.layer = WindowLayer.GameUI;
        if (HostSyncPublisher.IsPassiveModHudWindow(miniMapHud))
            throw new Exception("MiniMap utility HUD must NOT be classified as a passive Host-synced HUD");

        var rootIntField45 = typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var prevRoot45 = rootIntField45.GetValue(null);
        try
        {
            var fakeRoot45 = (Root)RuntimeHelpers.GetUninitializedObject(typeof(Root_Play));
            var fakeUiRoot45 = (UIRoot)RuntimeHelpers.GetUninitializedObject(typeof(UIRoot_Play));
            fakeUiRoot45.windows = new WindowStack();
            fakeRoot45.uiRoot = fakeUiRoot45;
            rootIntField45.SetValue(null, fakeRoot45);
            if (Find.WindowStack == null)
                throw new Exception("Find.WindowStack must resolve via Current.rootInt in test fixture");
            var wsList45 = (List<Window>)typeof(WindowStack).GetField("windows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Find.WindowStack)!;
            {
                string passiveName = typeof(TestPassiveEventHud).FullName!;
                // 1) Pre-existing Client-opened window must NOT be adopted or closed when Host cycles off
                var clientLocalHud = new TestPassiveEventHud();
                wsList45.Add(clientLocalHud);
                ClientSyncApplier.ReconcilePassiveModHudWindows(passiveName);
                ClientSyncApplier.ReconcilePassiveModHudWindows("<none/>");
                if (!Find.WindowStack.IsOpen(clientLocalHud))
                    throw new Exception("ReconcilePassiveModHudWindows must never adopt or close a pre-existing Client-opened HUD");
                wsList45.Remove(clientLocalHud);

                // 2) Host-opened mirrored HUD dismissed by Client must stay dismissed until Host cycles off and back on
                ClientSyncApplier.ReconcilePassiveModHudWindows(passiveName);
                var mirroredWin = wsList45.FirstOrDefault(w => w is TestPassiveEventHud);
                if (mirroredWin == null)
                    throw new Exception("Host-opened passive HUD should open on Client");
                wsList45.Remove(mirroredWin); // Client closes it
                ClientSyncApplier.ReconcilePassiveModHudWindows(passiveName); // Host forceFull/pulse
                if (wsList45.Any(w => w is TestPassiveEventHud))
                    throw new Exception("Client-dismissed passive HUD must NOT be forcibly re-opened while Host still shows same HUD");
                ClientSyncApplier.ReconcilePassiveModHudWindows("<none/>"); // Host cycles off
                ClientSyncApplier.ReconcilePassiveModHudWindows(passiveName); // New event
                if (!wsList45.Any(w => w is TestPassiveEventHud))
                    throw new Exception("Passive HUD should open again after Host cycles it off and back on for a new event");
                wsList45.Clear();
            }

            // 45c (#230-R3): RebindOpenQuestsWindowSelection rebinds MainTabWindow_Quests.selected by Quest.id
            {
                var qWin = (MainTabWindow_Quests)RuntimeHelpers.GetUninitializedObject(typeof(MainTabWindow_Quests));
                var oldQ = (Quest)RuntimeHelpers.GetUninitializedObject(typeof(Quest));
                oldQ.id = 777;
                var newQ = (Quest)RuntimeHelpers.GetUninitializedObject(typeof(Quest));
                newQ.id = 777;
                var qSelField = typeof(MainTabWindow_Quests).GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic)!;
                qSelField.SetValue(qWin, oldQ);
                wsList45.Add(qWin);
                if (!WorldEventSync.RebindOpenQuestsWindowSelection(new List<Quest> { newQ }) ||
                    !ReferenceEquals(qSelField.GetValue(qWin), newQ))
                    throw new Exception("RebindOpenQuestsWindowSelection must rebind MainTabWindow_Quests.selected to matching live Quest");
                wsList45.Clear();
            }
        }
        finally
        {
            rootIntField45.SetValue(null, prevRoot45);
        }

        // 45d (#230-R4): Capture/Apply local visual PlaySettings preserves all 17 local visuals without touching gameplay flags.
        var clientPs = new PlaySettings { showRoofOverlay = true, showBeauty = true, showTemperatureOverlay = true, showVacuumOverlay = true, autoHomeArea = false, autoRebuild = false, useWorkPriorities = false };
        var savedVisuals = MirrorWorldBootstrap.CaptureLocalVisualPlaySettings(clientPs);
        var hostSnapshotPs = new PlaySettings { showRoofOverlay = false, showBeauty = false, showTemperatureOverlay = false, showVacuumOverlay = false, autoHomeArea = true, autoRebuild = true, useWorkPriorities = true };
        MirrorWorldBootstrap.ApplyLocalVisualPlaySettings(hostSnapshotPs, savedVisuals);
        if (!hostSnapshotPs.showRoofOverlay || !hostSnapshotPs.showBeauty || !hostSnapshotPs.showTemperatureOverlay || !hostSnapshotPs.showVacuumOverlay ||
            !hostSnapshotPs.autoHomeArea || !hostSnapshotPs.autoRebuild || !hostSnapshotPs.useWorkPriorities)
            throw new Exception("ApplyLocalVisualPlaySettings must restore Client visual overlays while preserving Host gameplay flags");

        // 45e (#230-U1..U4): Local gizmo classification, IL fallback, visual overlay reflection fields, and reverse-designation pass-through.
        if (ThingScribeSerializer.CompSubstructureFootprintDisplayField == null ||
            ThingScribeSerializer.CompToggleMeditationFociEnabledField == null)
            throw new Exception("Local visual overlay ThingComp fields must resolve non-null");
        var subComp = (CompSubstructureFootprint)RuntimeHelpers.GetUninitializedObject(typeof(CompSubstructureFootprint));
        var subToggle = new Command_Toggle
        {
            toggleAction = () => { _ = subComp.DisplaySubstructureOverlay; }
        };
        // Explicit declaring-type check via real CompToggleDrawAffectedMeditationFoci / CompSubstructureFootprint delegate
        var subCompMethod = typeof(CompSubstructureFootprint).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(void) && m.Name.Contains("b__", StringComparison.Ordinal));
        if (subCompMethod != null)
        {
            var realSubToggle = new Command_Toggle { toggleAction = (Action)Delegate.CreateDelegate(typeof(Action), subComp, subCompMethod) };
            if (!UniversalIntentPatches.IsDirectLocalClientCommand(realSubToggle))
                throw new Exception("CompSubstructureFootprint Command_Toggle must be classified as local-only");
        }
        var selectAllMethod = typeof(CompTransporter).GetMethod("SelectAllInGroup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dummyTransporter = (CompTransporter)RuntimeHelpers.GetUninitializedObject(typeof(CompTransporter));
        var selectAllCmd = new Command_Action { action = (Action)Delegate.CreateDelegate(typeof(Action), dummyTransporter, selectAllMethod) };
        if (!UniversalIntentPatches.IsDirectLocalClientCommand(selectAllCmd))
            throw new Exception("CompTransporter.SelectAllInGroup must be classified as local-only");

        Action pureSelectLambda = () => { Find.Selector.ClearSelection(); Find.Selector.Select(sigPawn); };
        if (!UniversalIntentPatches.IsPureLocalCommandAction(pureSelectLambda))
            throw new Exception("Pure Find.Selector lambda must pass IsPureLocalCommandAction");
        int localMut = 0;
        Action mutatingLambda = () => { localMut++; sigPawn.Destroy(); };
        if (UniversalIntentPatches.IsPureLocalCommandAction(mutatingLambda) || localMut != 0)
            throw new Exception("Mutating lambda must be rejected by IsPureLocalCommandAction (fail-closed)");

        // #230-U4: Reverse-designation Command_Action wrapping a client-local read-only Designator must run locally, while mutating reverse Designator must NOT.
        var roReverseDes = new TestReadOnlyReverseDesignator();
        var revGizmo = roReverseDes.CreateReverseDesignationGizmo(sigPawn);
        if (revGizmo == null || !UniversalIntentPatches.IsDirectLocalClientCommand(revGizmo))
            throw new Exception("Reverse-designation Command_Action wrapping a client-local read-only Designator must run locally");
        var mutReverseDes = new TestMutatingReverseDesignator();
        var mutRevGizmo = mutReverseDes.CreateReverseDesignationGizmo(sigPawn);
        if (mutRevGizmo == null || UniversalIntentPatches.IsDirectLocalClientCommand(mutRevGizmo))
            throw new Exception("Reverse-designation Command_Action wrapping a mutating Designator must NOT run locally");

        // 46a (#235-U1): Instance method writing `this.field = ...` AND calling CameraJumper.TryJump must return false (fail-closed!).
        var fakeInstanceMutator = new TestInstanceFieldMutatorWithCameraJump();
        if (UniversalIntentPatches.IsPureLocalCommandAction(fakeInstanceMutator.MutateAndJump))
            throw new Exception("Instance method writing this.field alongside CameraJumper.TryJump must NOT be classified pure-local");

        // 46b (#235-R1): LocalUiScribeFilter must NOT strip plural gameplay collections like <hediffOverlays> (populated, empty, or IsNull), while still stripping/preserving genuine scalar overlays & HiddenRecipe collections.
        string tabulaXml = "<comp><hediffOverlays><li>Hediff_1</li></hediffOverlays><mineSightShowOreOverlay>True</mineSightShowOreOverlay><depthOverlay>True</depthOverlay><overlayPosX>120</overlayPosX><ShowRoofGraphic>True</ShowRoofGraphic><projectionLayerVisible>True</projectionLayerVisible><isOpen>True</isOpen><NiceBillTabExpansion_HiddenRecipesEverywhere><li>Make_Shiv</li></NiceBillTabExpansion_HiddenRecipesEverywhere></comp>";
        string strippedTabula = LocalUiScribeFilter.StripLocalUiFields(tabulaXml);
        if (!strippedTabula.Contains("<hediffOverlays><li>Hediff_1</li></hediffOverlays>", StringComparison.Ordinal))
            throw new Exception($"StripLocalUiFields falsely stripped gameplay <hediffOverlays>: '{strippedTabula}'");
        if (strippedTabula.Contains("mineSightShowOreOverlay", StringComparison.Ordinal) ||
            strippedTabula.Contains("depthOverlay", StringComparison.Ordinal) ||
            strippedTabula.Contains("overlayPosX", StringComparison.Ordinal) ||
            strippedTabula.Contains("ShowRoofGraphic", StringComparison.Ordinal) ||
            strippedTabula.Contains("projectionLayerVisible", StringComparison.Ordinal) ||
            strippedTabula.Contains("isOpen", StringComparison.Ordinal) ||
            strippedTabula.Contains("NiceBillTabExpansion_HiddenRecipesEverywhere", StringComparison.Ordinal))
        {
            throw new Exception($"StripLocalUiFields missed a genuine local-UI field: '{strippedTabula}'");
        }
        string emptyAndNullTabula = "<comp><hediffOverlays /><otherOverlays IsNull=\"True\" /><customOverlay IsNull=\"True\" /></comp>";
        string strippedEmptyNull = LocalUiScribeFilter.StripLocalUiFields(emptyAndNullTabula);
        if (!strippedEmptyNull.Contains("hediffOverlays", StringComparison.Ordinal) ||
            !strippedEmptyNull.Contains("otherOverlays", StringComparison.Ordinal) ||
            !strippedEmptyNull.Contains("customOverlay", StringComparison.Ordinal))
        {
            throw new Exception($"StripLocalUiFields must not strip plural/IsNull collection overlays: '{strippedEmptyNull}'");
        }
        string clientHiddenRecipesXml = "<comp><hediffOverlays><li>Old</li></hediffOverlays><NiceBillTabExpansion_HiddenRecipesEverywhere><li>ClientHidden</li></NiceBillTabExpansion_HiddenRecipesEverywhere></comp>";
        string preservedTabula = LocalUiScribeFilter.PreserveRecipientLocalUiFields(tabulaXml, clientHiddenRecipesXml);
        if (!preservedTabula.Contains("<hediffOverlays><li>Hediff_1</li></hediffOverlays>", StringComparison.Ordinal) ||
            !preservedTabula.Contains("<NiceBillTabExpansion_HiddenRecipesEverywhere><li>ClientHidden</li></NiceBillTabExpansion_HiddenRecipesEverywhere>", StringComparison.Ordinal))
        {
            throw new Exception($"PreserveRecipientLocalUiFields must keep Host <hediffOverlays> while preserving Client <HiddenRecipes>: '{preservedTabula}'");
        }

        // 47. A1 + A2 (#247): State-only dialog sync (zero Host DialogOpen popup broadcast), selective non-pausing multiplayer dialogs, and letter auto-pause suppression without mutating Prefs.AutomaticPauseMode.
        // 47a: Host must NOT broadcast DialogOpen on Dialog_NodeTree / Dialog_GiveName / Dialog_GrowthMomentChoices / Dialog_NamePawn / Dialog_ChooseNewWanderers / mod forcePause dialogs.
        var nt47 = (Dialog_NodeTree)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NodeTree));
        nt47.forcePause = true;
        var gn47 = (Dialog_NamePlayerFactionAndSettlement)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePlayerFactionAndSettlement));
        gn47.forcePause = true;
        var gm47 = (Dialog_GrowthMomentChoices)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_GrowthMomentChoices));
        gm47.forcePause = true;
        var np47 = (Dialog_NamePawn)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePawn));
        np47.forcePause = true;
        var cw47 = (Dialog_ChooseNewWanderers)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ChooseNewWanderers));
        cw47.forcePause = true;
        var modWin47 = new TestModOwnerWindow { forcePause = true };
        var msg47 = (Dialog_MessageBox)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));
        msg47.forcePause = true;

        if (WorldEventSync.IsSyncableHostForcePauseModal(nt47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(gn47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(gm47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(np47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(cw47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(modWin47) ||
            WorldEventSync.IsSyncableHostForcePauseModal(msg47))
        {
            throw new Exception("A1: Host must NOT broadcast DialogOpen popups for event/naming/growth/wanderer/mod/gameplay dialogs");
        }

        // 47b: ShouldSuppressForcePauseInMultiplayer clears forcePause on event/choice/naming/config/mod dialogs in active MP,
        // while preserving forcePause on System Esc/Options/FileList/ModSettings/KeyBindings/Page/Credits/Debug/System-MessageBox
        // AND strong-snapshot Trade/Caravan/Transporter/Portal dialogs (and preserving all dialogs outside active MP).
        var emptyWins = new List<Window>();
        var escMenu47 = (MainTabWindow_Menu)RuntimeHelpers.GetUninitializedObject(typeof(MainTabWindow_Menu));
        var opts47 = (Dialog_Options)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_Options));
        var fileList47 = (Dialog_SaveFileList_Load)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_SaveFileList_Load));
        var modSettings47 = (Dialog_ModSettings)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ModSettings));
        var keyBind47 = (Dialog_KeyBindings)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_KeyBindings));
        var credits47 = (Screen_Credits)RuntimeHelpers.GetUninitializedObject(typeof(Screen_Credits));
        var trade47 = (Dialog_Trade)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_Trade));
        var formCaravan47 = (Dialog_FormCaravan)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_FormCaravan));
        var splitCaravan47 = (RimWorld.Planet.Dialog_SplitCaravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Dialog_SplitCaravan));
        var loadTrans47 = (Dialog_LoadTransporters)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_LoadTransporters));
        var enterPortal47 = (Dialog_EnterPortal)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_EnterPortal));
        var billCfg47 = (Dialog_BillConfig)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_BillConfig));
        var infoCard47 = (Dialog_InfoCard)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_InfoCard));
        var ritual47 = (Dialog_BeginRitual)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_BeginRitual));

        // Outside active MP -> never suppress forcePause
        if (WindowLifecycleHub.ShouldSuppressForcePauseInMultiplayer(nt47, activeMultiplayerOverride: false, openWindows: emptyWins))
            throw new Exception("A1: ShouldSuppressForcePauseInMultiplayer must NOT alter single-player / solo-host dialogs");

        // In active MP -> suppress forcePause on event/naming/growth/config/mod/gameplay dialogs
        Window[] mustSuppress = [nt47, gn47, gm47, np47, cw47, modWin47, msg47, billCfg47, infoCard47, ritual47];
        foreach (var w in mustSuppress)
        {
            if (!WindowLifecycleHub.ShouldSuppressForcePauseInMultiplayer(w, activeMultiplayerOverride: true, openWindows: emptyWins))
                throw new Exception($"A1: Expected forcePause suppression in active MP for {w.GetType().Name}");
        }

        // In active MP -> KEEP forcePause on System & Strong-Snapshot Trade/Loading dialogs
        Window[] mustPreserve = [escMenu47, opts47, fileList47, modSettings47, keyBind47, credits47, trade47, formCaravan47, splitCaravan47, loadTrans47, enterPortal47];
        foreach (var w in mustPreserve)
        {
            if (WindowLifecycleHub.ShouldSuppressForcePauseInMultiplayer(w, activeMultiplayerOverride: true, openWindows: emptyWins))
                throw new Exception($"A1: Expected forcePause to be PRESERVED in active MP for {w.GetType().Name}");
        }
        // System-menu confirmation MessageBox (when Dialog_Options is open) must KEEP forcePause
        if (WindowLifecycleHub.ShouldSuppressForcePauseInMultiplayer(msg47, activeMultiplayerOverride: true, openWindows: new List<Window> { opts47, msg47 }))
            throw new Exception("A1: System-menu confirmation Dialog_MessageBox must preserve forcePause");

        // 47c (A2): Letter auto-pause suppression activates ONLY inside ReceiveLetter during active MP and never mutates Prefs.AutomaticPauseMode.
        var prevAutoPause = Prefs.AutomaticPauseMode;
        if (WorldEventSync.ShouldSuppressLetterAutoPause(activeMultiplayerOverride: true))
            throw new Exception("A2: ShouldSuppressLetterAutoPause must be false outside ReceiveLetter");
        bool suppressedInMp = false;
        bool suppressedInSp = false;
        WorldEventSync.RunInsideLetterAutoPauseSuppressionForTest(() =>
        {
            suppressedInMp = WorldEventSync.ShouldSuppressLetterAutoPause(activeMultiplayerOverride: true);
            suppressedInSp = WorldEventSync.ShouldSuppressLetterAutoPause(activeMultiplayerOverride: false);
        });
        if (!suppressedInMp || suppressedInSp || WorldEventSync.ShouldSuppressLetterAutoPause(activeMultiplayerOverride: true))
            throw new Exception($"A2: Letter auto-pause suppression mismatch (mp={suppressedInMp}, sp={suppressedInSp})");
        if (Prefs.AutomaticPauseMode != prevAutoPause)
            throw new Exception("A2: Letter auto-pause suppression must NEVER mutate Prefs.AutomaticPauseMode");

        // 48. #257-U1..U4 & #257-R1..R3: ChoiceLetter Postpone/local-only/GrowthMoment + non-pausing Styling/Ritual guards + Multi-client Trade/PassiveHud/SnapshotBegin races.
        // 48a (#257-U2): IsLocalOnlyChoiceLetterOption classifies Postpone, GoToMainMenu, BabyBirth.Rename, and pure-local camera jump as local-only, rejecting mutating actions.
        var optPostpone = new DiaOption("Postpone") { action = null, resolveTree = true };
        var optMainMenu = new DiaOption("MainMenu") { action = GenScene.GoToMainMenu, resolveTree = true };
        var optPureJump = new DiaOption("Jump") { action = () => CameraJumper.TryJump(RimWorld.Planet.GlobalTargetInfo.Invalid), resolveTree = true };
        var optMutate = new DiaOption("Accept") { action = () => sigPawn.Destroy(), resolveTree = true };
        if (!ColonyStateSync.IsLocalOnlyChoiceLetterOption(optPostpone) ||
            !ColonyStateSync.IsLocalOnlyChoiceLetterOption(optMainMenu) ||
            !ColonyStateSync.IsLocalOnlyChoiceLetterOption(optPureJump) ||
            ColonyStateSync.IsLocalOnlyChoiceLetterOption(optMutate))
        {
            throw new Exception("IsLocalOnlyChoiceLetterOption classification mismatch");
        }
        var babyBirthLetter = (ChoiceLetter_BabyBirth)RuntimeHelpers.GetUninitializedObject(typeof(ChoiceLetter_BabyBirth));
        var babyRenameMi = typeof(ChoiceLetter_BabyBirth).GetMethod("Rename", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var optBabyRename = new DiaOption("Name") { action = (Action)Delegate.CreateDelegate(typeof(Action), babyBirthLetter, babyRenameMi), resolveTree = true };
        if (!ColonyStateSync.IsLocalOnlyChoiceLetterOption(optBabyRename))
            throw new Exception("ChoiceLetter_BabyBirth.Rename must be classified as local-only");

        // 48b (#257-U3): CloseOpenChoiceLetterWindows closes Dialog_GrowthMomentChoices by ChoiceLetter_GrowthMoment.ID, and Client RemoveLetter suppresses ChoiceLetter_GrowthMoment.
        var prevRoot48 = rootIntField45.GetValue(null);
        try
        {
            var fakeRoot48 = (Root)RuntimeHelpers.GetUninitializedObject(typeof(Root_Play));
            var fakeUiRoot48 = (UIRoot)RuntimeHelpers.GetUninitializedObject(typeof(UIRoot_Play));
            fakeUiRoot48.windows = new WindowStack();
            fakeRoot48.uiRoot = fakeUiRoot48;
            rootIntField45.SetValue(null, fakeRoot48);
            var wsList48 = (List<Window>)typeof(WindowStack).GetField("windows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Find.WindowStack)!;

            var gmLetter48 = (ChoiceLetter_GrowthMoment)RuntimeHelpers.GetUninitializedObject(typeof(ChoiceLetter_GrowthMoment));
            gmLetter48.ID = 4801;
            var gmDlg48 = (Dialog_GrowthMomentChoices)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_GrowthMomentChoices));
            typeof(Dialog_GrowthMomentChoices).GetField("letter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(gmDlg48, gmLetter48);
            wsList48.Add(gmDlg48);
            if (ColonyStateSync.CloseOpenChoiceLetterWindows(4801) != 1 || wsList48.Count != 0)
                throw new Exception("CloseOpenChoiceLetterWindows must close open Dialog_GrowthMomentChoices matching letter ID");
        }
        finally
        {
            rootIntField45.SetValue(null, prevRoot48);
        }

        // 48c (#257-U1): ChoiceLetterOption with resolveTree=true and non-removing action (e.g. Postpone/Charity cancel) must NOT delete letter from Find.LetterStack.
        var prevGame48 = Current.Game;
        try
        {
            var g48 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            g48.letterStack = new LetterStack();
            var keepLetter48 = new TestPostponeChoiceLetter { ID = 4802 };
            ((List<Letter>)typeof(LetterStack).GetField("letters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(g48.letterStack)!).Add(keepLetter48);
            Current.Game = g48;

            var postponeAct = new ColonyStateActionPayload(1L, -1, 1, ColonyStateActionKind.ChoiceLetterOption, 4802, 0, "Postpone", "");
            var applyLocalMi = typeof(ColonyStateSync).GetMethod("ApplyActionLocally", BindingFlags.Static | BindingFlags.NonPublic)!;
            applyLocalMi.Invoke(null, new object[] { postponeAct, true, 0 });
            if (!g48.letterStack.LettersListForReading.Contains(keepLetter48))
                throw new Exception("#257-U1: resolveTree=true option that did not remove the letter must NOT delete it from LetterStack");

            // #257-U3 Client RemoveLetter suppression on ChoiceLetter_GrowthMoment
            typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, new System.WeakReference<Game>(g48));
            var gmLetter48b = (ChoiceLetter_GrowthMoment)RuntimeHelpers.GetUninitializedObject(typeof(ChoiceLetter_GrowthMoment));
            if (WorldEventSync.LetterStack_RemoveLetter_Prefix(gmLetter48b))
                throw new Exception("#257-U3: Client LetterStack_RemoveLetter_Prefix must suppress local removal of ChoiceLetter_GrowthMoment");
            MirrorWorldBootstrap.ClearMirrorGameBinding();
        }
        finally
        {
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            Current.Game = prevGame48;
        }

        // 48d (#257-R1): ColonyStateSync.TryConsumeRemoteTradeInitiator rejects mismatched JobLoadId even when JobDefName matches!
        ColonyStateSync.ClearTrackedRemoteTradeJobs();
        var tradePawn48 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        tradePawn48.thingIDNumber = 4803;
        var tradeJobDef48 = new JobDef { defName = "TradeWithPawn" };
        var jobTracker48 = (Verse.AI.Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_JobTracker));
        var curJob48 = (Verse.AI.Job)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Job));
        curJob48.def = tradeJobDef48;
        curJob48.loadID = 602;
        jobTracker48.curJob = curJob48;
        tradePawn48.jobs = jobTracker48;
        ColonyStateSync.TrackRemoteOrderedTradeJob(tradePawn48, jobLoadId: 501, peerId: 2, jobDefName: "TradeWithPawn");
        if (ColonyStateSync.TryConsumeRemoteTradeInitiator(tradePawn48, out _, skipConnectivityCheckForTest: true))
            throw new Exception("#257-R1: Stale JobLoadId=501 must NOT match Host's new JobLoadId=602 even with identical JobDefName");
        ColonyStateSync.TrackRemoteOrderedTradeJob(tradePawn48, jobLoadId: 602, peerId: 2, jobDefName: "TradeWithPawn");
        if (!ColonyStateSync.TryConsumeRemoteTradeInitiator(tradePawn48, out int matchedPeer48, skipConnectivityCheckForTest: true) || matchedPeer48 != 2)
            throw new Exception("#257-R1: Exact JobLoadId=602 must still match Peer 2");
        ColonyStateSync.ClearTrackedRemoteTradeJobs();

        // 48e (#257-R2): HostSyncPublisher.NotifySnapshotStarted resets _lastPublishedPassiveModHuds and dirties (-1, ModComponents) when a passive HUD is active.
        var pub48 = new HostSyncPublisher();
        typeof(HostSyncPublisher).GetField("_latestPolledPassiveModHuds", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pub48, "SuperSword.BloodmoonClockHUD");
        typeof(HostSyncPublisher).GetField("_lastPublishedPassiveModHuds", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pub48, "SuperSword.BloodmoonClockHUD");
        pub48.NotifySnapshotStarted();
        if (typeof(HostSyncPublisher).GetField("_lastPublishedPassiveModHuds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pub48) != null)
            throw new Exception("#257-R2: NotifySnapshotStarted must reset _lastPublishedPassiveModHuds so late-joining peers receive active passive HUDs");

        // 48f (#257-R3): RequeuePeersMissingSnapshotBegin cancels & requeues peers that did not receive WorldSnapshotBegin synchronously.
        var waitingSet48 = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("ApprovedWaitingPeers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        waitingSet48.Remove(4809);
        int requeued48 = MirrorWorldBootstrap.RequeuePeersMissingSnapshotBegin(new[] { 4809 });
        bool wasRequeued48 = waitingSet48.Remove(4809);
        if (requeued48 != 1 || !wasRequeued48)
            throw new Exception("#257-R3: RequeuePeersMissingSnapshotBegin must re-add peers missing SnapshotStartedPeers into ApprovedWaitingPeers");

        // 49. #257-L1: IsCriticalAlertBroadcastMessage detects localized Alert_Critical ThreatBig messages (ZH & EN) and ignores normal gameplay messages.
        var zhCritMsg = new Message("严重警报: 崩溃风险（中）", MessageTypeDefOf.ThreatBig);
        var enCritMsg = new Message("Critical alert: Major break risk", MessageTypeDefOf.ThreatBig);
        var normalMsg = new Message("A trader caravan has arrived.", MessageTypeDefOf.NeutralEvent);
        if (!MirrorSyncPatches.IsCriticalAlertBroadcastMessage(zhCritMsg, "严重警报: __RIMCOOP_ALERT__") ||
            !MirrorSyncPatches.IsCriticalAlertBroadcastMessage(enCritMsg, "Critical alert: __RIMCOOP_ALERT__") ||
            MirrorSyncPatches.IsCriticalAlertBroadcastMessage(normalMsg, "Critical alert: __RIMCOOP_ALERT__"))
        {
            throw new Exception("#257-L1: IsCriticalAlertBroadcastMessage failed to distinguish Alert_Critical from ordinary messages");
        }

        // 50. #265-U1 & #265-R1: Host pure-local UI-input toasts (RejectInput/CautionInput/SilentInput) must not broadcast; GenExplosion visual event respects doVisualEffects & Host/IsApplyingRemote.
        var rejectMsg50 = new Message("Disabled", new MessageTypeDef { defName = "RejectInput" });
        var cautionMsg50 = new Message("Warning", new MessageTypeDef { defName = "CautionInput" });
        var silentMsg50 = new Message("Saved as foo", new MessageTypeDef { defName = "SilentInput" });
        var posMsg50 = new Message("Raid defeated", new MessageTypeDef { defName = "PositiveEvent" });
        var neutralMsg50 = new Message("Trader arrived", new MessageTypeDef { defName = "NeutralEvent" });
        var nullDefMsg50 = new Message("NoDef", null);
        if (!MirrorSyncPatches.IsLocalPlayerInputMessage(rejectMsg50) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(cautionMsg50) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(silentMsg50) ||
            MirrorSyncPatches.IsLocalPlayerInputMessage(posMsg50) ||
            MirrorSyncPatches.IsLocalPlayerInputMessage(neutralMsg50) ||
            MirrorSyncPatches.IsLocalPlayerInputMessage(nullDefMsg50))
        {
            throw new Exception("#265-U1: IsLocalPlayerInputMessage must match only RejectInput/CautionInput/SilentInput");
        }
        if (MirrorSyncPatches.ShouldPublishExplosionVisual(isHost: true, isApplyingRemote: false, zMap, doVisualEffects: false) ||
            MirrorSyncPatches.ShouldPublishExplosionVisual(isHost: false, isApplyingRemote: false, zMap, doVisualEffects: true) ||
            MirrorSyncPatches.ShouldPublishExplosionVisual(isHost: true, isApplyingRemote: true, zMap, doVisualEffects: true) ||
            !MirrorSyncPatches.ShouldPublishExplosionVisual(isHost: true, isApplyingRemote: false, zMap, doVisualEffects: true))
        {
            throw new Exception("#265-R1: ShouldPublishExplosionVisual must require Host && !IsApplyingRemote && map != null && doVisualEffects");
        }

        // 51. #275-L1: Host pure-local clipboard/screenshot/save/keybinding/color toasts emitted as NeutralEvent/PositiveEvent/TaskCompletion must not leak to Clients.
        var localExact51 = new[]
        {
            "复制存储设置到剪贴板。",
            "Storage settings copied to clipboard.",
            "Storage settings pasted from clipboard.",
            "Color copied to clipboard.",
            "Updated color from the clipboard."
        };
        var localTemplates51 = new[]
        {
            "Screenshot saved as: __RIMCOOP_LOCAL_MSG__",
            "截图已保存为：__RIMCOOP_LOCAL_MSG__",
            "Saved as __RIMCOOP_LOCAL_MSG__.",
            "Key binding overwritten: __RIMCOOP_LOCAL_MSG__",
            "Grabbed color: __RIMCOOP_LOCAL_MSG__"
        };
        var copyZhMsg51 = new Message("复制存储设置到剪贴板。", new MessageTypeDef { defName = "NeutralEvent" });
        var pasteEnMsg51 = new Message("Storage settings pasted from clipboard.", new MessageTypeDef { defName = "NeutralEvent" });
        var colorCopyMsg51 = new Message("Color copied to clipboard.", new MessageTypeDef { defName = "PositiveEvent" });
        var shotZhMsg51 = new Message(@"截图已保存为：C:\Users\Host\Desktop\shot.png", new MessageTypeDef { defName = "TaskCompletion" });
        var shotEnMsg51 = new Message(@"Screenshot saved as: C:\Users\Host\shot.png", new MessageTypeDef { defName = "TaskCompletion" });
        var savedAsMsg51 = new Message("Saved as autosave_1.", new MessageTypeDef { defName = "TaskCompletion" });
        var eyedropperMsg51 = new Message("Grabbed color: Blue", new MessageTypeDef { defName = "NeutralEvent" });
        var staticClipMsg51 = new Message("Copied to clipboard", new MessageTypeDef { defName = "NeutralEvent" });
        var raidMsg51 = new Message("A trader caravan has arrived.", new MessageTypeDef { defName = "NeutralEvent" });
        var billDoneMsg51 = new Message("Bill complete: Simple meal", new MessageTypeDef { defName = "TaskCompletion" });
        if (!MirrorSyncPatches.IsLocalPlayerInputMessage(copyZhMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(pasteEnMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(colorCopyMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(shotZhMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(shotEnMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(savedAsMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(eyedropperMsg51, localExact51, localTemplates51) ||
            !MirrorSyncPatches.IsLocalPlayerInputMessage(staticClipMsg51) ||
            MirrorSyncPatches.IsLocalPlayerInputMessage(raidMsg51, localExact51, localTemplates51) ||
            MirrorSyncPatches.IsLocalPlayerInputMessage(billDoneMsg51, localExact51, localTemplates51))
        {
            throw new Exception("#275-L1: IsLocalPlayerInputMessage failed to filter local clipboard/screenshot/save toasts while keeping gameplay events");
        }

        // 52. #286-R1 & #286-R2: Core visual dirty-scan detects Plant.Growth, Building.HitPoints, Filth.thickness, and CompRottable changes; Plant.Growth setter clears cachedLabelMouseover.
        var prevGame52 = Current.Game;
        var tempGame52 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame52, new List<Map> { zMap });
        Current.Game = tempGame52;
        try
        {
            var plantDef52 = new ThingDef
            {
                defName = "TestPlant52",
                thingClass = typeof(Plant),
                category = ThingCategory.Plant,
                useHitPoints = true,
                plant = new PlantProperties { harvestYield = 5f, harvestMinGrowth = 0.65f, growDays = 2f }
            };
            var plant52 = (Plant)RuntimeHelpers.GetUninitializedObject(typeof(Plant));
            plant52.def = plantDef52;
            plant52.thingIDNumber = 5201;
            plant52.HitPoints = 100;
            plant52.Growth = 0.10f;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plant52, (sbyte)0);
            if (!HostSyncPublisher.IsCoreVisualScanCandidate(plant52))
                throw new Exception("#286-R1: Spawned Plant must be a core visual scan candidate");
            ulong plantSig52A = HostSyncPublisher.ComputeCoreVisualSignature(plant52);
            plant52.Growth = 0.70f;
            ulong plantSig52B = HostSyncPublisher.ComputeCoreVisualSignature(plant52);
            if (plantSig52A == plantSig52B)
                throw new Exception("#286-R1: ComputeCoreVisualSignature must change when Plant.Growth crosses a 10% bucket");

            var plantLabelCacheField52 = typeof(Plant).GetField("cachedLabelMouseover", BindingFlags.Instance | BindingFlags.NonPublic);
            if (plantLabelCacheField52 != null)
            {
                plantLabelCacheField52.SetValue(plant52, "Stale 10%");
                plant52.Growth = plant52.Growth;
                if (plantLabelCacheField52.GetValue(plant52) != null)
                    throw new Exception("#286-R2: Plant.Growth self-assignment must clear cachedLabelMouseover");
            }

            var hitPointsField52 = typeof(Thing).GetField("hitPointsInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var bldDef52 = new ThingDef { defName = "TestWall52", thingClass = typeof(Building), category = ThingCategory.Building, useHitPoints = true, drawDamagedOverlay = false };
            var bld52 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
            bld52.def = bldDef52;
            bld52.thingIDNumber = 5202;
            hitPointsField52.SetValue(bld52, 100);
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bld52, (sbyte)0);
            if (!HostSyncPublisher.IsCoreVisualScanCandidate(bld52))
                throw new Exception("#286-R1: Spawned Building must be a core visual scan candidate");
            ulong bSig1 = HostSyncPublisher.ComputeCoreVisualSignature(bld52);
            ulong bStruct1 = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(bld52);
            hitPointsField52.SetValue(bld52, 55);
            if (HostSyncPublisher.ComputeCoreVisualSignature(bld52) == bSig1 ||
                HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(bld52) == bStruct1)
                throw new Exception("#286-R1: Building HitPoints change must change core visual & container signatures");

            var filth52 = (Filth)RuntimeHelpers.GetUninitializedObject(typeof(Filth));
            filth52.def = new ThingDef { defName = "TestFilth52", thingClass = typeof(Filth), category = ThingCategory.Filth };
            filth52.thingIDNumber = 5203;
            filth52.thickness = 1;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(filth52, (sbyte)0);
            ulong fSig1 = HostSyncPublisher.ComputeCoreVisualSignature(filth52);
            filth52.thickness = 3;
            if (!HostSyncPublisher.IsCoreVisualScanCandidate(filth52) || HostSyncPublisher.ComputeCoreVisualSignature(filth52) == fSig1)
                throw new Exception("#286-R1: Filth thickness change must be detected by core visual scan");
        }
        finally
        {
            Current.Game = prevGame52;
        }

        // 53. #286-R3: PawnInspectSyncMessage wire round-trip with trailing SkillsXml & MemoriesXml (and legacy empty compatibility) + Skills/Memories signatures.
        var inspectWithSm53 = new PawnInspectSyncMessage(
            12345L, 1, 5301, "Working", Array.Empty<PawnNeedEntry>(),
            "<hs/>", "", "", "<ab/>", "<en/>", null,
            SkillsXml: "<skills><li/></skills>", MemoriesXml: "<memories><li/></memories>");
        byte[] wireSm53 = SyncWireCodec.EncodePawnInspectSync(inspectWithSm53);
        if (!SyncWireCodec.TryDecodePawnInspectSync(wireSm53, out var decodedSm53) || decodedSm53 == null ||
            decodedSm53.SkillsXml != "<skills><li/></skills>" ||
            decodedSm53.MemoriesXml != "<memories><li/></memories>")
        {
            throw new Exception("#286-R3: PawnInspectSyncMessage failed to round-trip SkillsXml & MemoriesXml");
        }
        var inspectLegacy53 = new PawnInspectSyncMessage(12345L, 1, 5302, "Idle", Array.Empty<PawnNeedEntry>(), "", "", "");
        byte[] wireLegacy53 = SyncWireCodec.EncodePawnInspectSync(inspectLegacy53);
        if (!SyncWireCodec.TryDecodePawnInspectSync(wireLegacy53, out var decodedLegacy53) || decodedLegacy53 == null ||
            decodedLegacy53.SkillsXml != "" || decodedLegacy53.MemoriesXml != "")
        {
            throw new Exception("#286-R3: PawnInspectSyncMessage broke legacy empty SkillsXml/MemoriesXml round-trip");
        }

        var skillDef53 = new SkillDef { defName = "Construction" };
        var skillRec53 = (SkillRecord)RuntimeHelpers.GetUninitializedObject(typeof(SkillRecord));
        skillRec53.def = skillDef53;
        skillRec53.levelInt = 4;
        skillRec53.xpSinceLastLevel = 20f;
        var skillTracker53 = (Pawn_SkillTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_SkillTracker));
        skillTracker53.skills = new List<SkillRecord> { skillRec53 };
        var pawn53 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn53.skills = skillTracker53;
        ulong skSig1 = HostSyncPublisher.ComputeColonistSkillsSignature(pawn53);
        skillRec53.levelInt = 5;
        if (HostSyncPublisher.ComputeColonistSkillsSignature(pawn53) == skSig1)
            throw new Exception("#286-R3: ComputeColonistSkillsSignature must react to skill level changes");

        // 54. #286-U1: Peer-scoped host Dialog_Negotiation registration & OnPeerDisconnected cleanup.
        WorldEventSync.Reset();
        var negNode54 = new DiaNode("Greetings");
        var negDlg54 = new Dialog_Negotiation(null, null, negNode54, radioMode: true);
        if (!WorldEventSync.TryOpenPeerScopedDialogOnHost(negDlg54, peerId: 42))
            throw new Exception("#286-U1: TryOpenPeerScopedDialogOnHost must succeed for valid Dialog_Negotiation");
        var hostDialogIds54 = (Dictionary<Window, int>)typeof(WorldEventSync).GetField("HostDialogIds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        if (!hostDialogIds54.TryGetValue(negDlg54, out int negDlgId54) ||
            !WorldEventSync.TryGetPeerScopedDialogOwnerForTest(negDlgId54, out int owner54) || owner54 != 42)
            throw new Exception("#286-U1: Peer-scoped Dialog_Negotiation owner mismatch");
        WorldEventSync.OnPeerDisconnected(42);
        if (WorldEventSync.TryGetPeerScopedDialogOwnerForTest(negDlgId54, out _) || hostDialogIds54.ContainsKey(negDlg54))
            throw new Exception("#286-U1: OnPeerDisconnected must clean up peer-scoped host dialogs");

        // 55. #286-U2 & #286-U3: ReceiveTraderQuest action kind round-trips & Bill_Medical.Part defers AddBill until Part is assigned.
        var questAct55 = new ColonyStateActionPayload(999L, 1, 7, ColonyStateActionKind.ReceiveTraderQuest, 101, 202, "", "");
        byte[] questWire55 = ColonyStateProtocol.EncodeColonyStateAction(questAct55);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(questWire55, out var questDec55) ||
            questDec55.Kind != ColonyStateActionKind.ReceiveTraderQuest ||
            questDec55.TargetId != 101 || questDec55.IntParam != 202)
            throw new Exception("#286-U2: ReceiveTraderQuest ColonyStateAction round-trip failed");

        var partBill55 = (Bill_Medical)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Medical));
        partBill55.recipe = new RecipeDef { defName = "InstallPegLeg", targetsBodyPart = true };
        if (!ColonyStateSync.ShouldDeferAddBillBroadcast(partBill55))
            throw new Exception("#286-U3: AddBill must defer when Bill_Medical targetsBodyPart and Part is null");
        typeof(Bill_Medical).GetField("part", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(partBill55, new BodyPartRecord());
        if (ColonyStateSync.ShouldDeferAddBillBroadcast(partBill55))
            throw new Exception("#286-U3: AddBill must NOT defer once Bill_Medical.Part is populated");
        var nonPartBill55 = (Bill_Medical)RuntimeHelpers.GetUninitializedObject(typeof(Bill_Medical));
        nonPartBill55.recipe = new RecipeDef { defName = "Anesthetize", targetsBodyPart = false };
        if (ColonyStateSync.ShouldDeferAddBillBroadcast(nonPartBill55))
            throw new Exception("#286-U3: AddBill must NOT defer for non-body-part medical recipes");

        // 56. #286-U4, #286-U6, #286-U7: Prisoner gear drop allowed; Pawn_DraftController.FireAtWill refreshes from XML; GetAdditionalTargetingVerb checks apparel verbs.
        var playerFac56 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        var pirateFac56 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        var prisPawn56 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(prisPawn56, pirateFac56);
        var guest56 = (Pawn_GuestTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GuestTracker));
        typeof(Pawn_GuestTracker).GetField("hostFactionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(guest56, playerFac56);
        guest56.guestStatusInt = GuestStatus.Prisoner;
        prisPawn56.guest = guest56;
        if (Current.Game?.World?.factionManager != null)
        {
            var prevOfPlayer56 = typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Current.Game.World.factionManager);
            typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(Current.Game.World.factionManager, playerFac56);
            try
            {
                if (!ColonyDialogAndCaravanSync.CanApplyGearActionForPawn(prisPawn56))
                    throw new Exception("#286-U4: CanApplyGearActionForPawn must allow colony prisoners");
            }
            finally
            {
                typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(Current.Game.World.factionManager, prevOfPlayer56);
            }
        }

        var sharedVerbProps56 = new VerbProperties { label = "JumpPackVerb56" };
        var primaryVerb56 = new TestAvailableVerb56(sharedVerbProps56);
        var apparelVerb56 = new TestAvailableVerb56(sharedVerbProps56);
        var extraPawn56 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var apTracker56 = (Pawn_ApparelTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_ApparelTracker));
        var apItem56 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
        var verbOwnerComp56 = (CompApparelVerbOwner)RuntimeHelpers.GetUninitializedObject(typeof(CompApparelVerbOwner));
        var verbTracker56 = (VerbTracker)RuntimeHelpers.GetUninitializedObject(typeof(VerbTracker));
        typeof(VerbTracker).GetField("verbs", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(verbTracker56, new List<Verb> { apparelVerb56 });
        typeof(CompApparelVerbOwner).GetField("verbTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(verbOwnerComp56, verbTracker56);
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(apItem56, new List<ThingComp> { verbOwnerComp56 });
        var wornOwner56 = new ThingOwner<Apparel>(apTracker56);
        ((List<Apparel>)typeof(ThingOwner<Apparel>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wornOwner56)!).Add(apItem56);
        typeof(Pawn_ApparelTracker).GetField("wornApparel", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(apTracker56, wornOwner56);
        extraPawn56.apparel = apTracker56;
        if (!ReferenceEquals(RemotePromptBridge.GetAdditionalTargetingVerb(extraPawn56, primaryVerb56), apparelVerb56))
            throw new Exception("#286-U7: GetAdditionalTargetingVerb must fall back to pawn.apparel.AllApparelVerbs");

        // 57. #301-R1: Core visual signature detects CompPowerBattery, Building_FermentingBarrel, CompTempControl, CompRefuelable, CompHatcher, CompActivity, and CompStudiable changes.
        var batBld57 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        batBld57.def = new ThingDef { defName = "TestBattery57", thingClass = typeof(Building), category = ThingCategory.Building, useHitPoints = false };
        var batComp57 = (CompPowerBattery)RuntimeHelpers.GetUninitializedObject(typeof(CompPowerBattery));
        var tcComp57 = (CompTempControl)RuntimeHelpers.GetUninitializedObject(typeof(CompTempControl));
        tcComp57.targetTemperature = 21f;
        var refuelComp57 = (CompRefuelable)RuntimeHelpers.GetUninitializedObject(typeof(CompRefuelable));
        refuelComp57.props = new CompProperties_Refuelable { fuelCapacity = 50f };
        refuelComp57.allowAutoRefuel = true;
        var hatchComp57 = (CompHatcher)RuntimeHelpers.GetUninitializedObject(typeof(CompHatcher));
        hatchComp57.parent = batBld57;
        var actComp57 = (CompActivity)RuntimeHelpers.GetUninitializedObject(typeof(CompActivity));
        var studComp57 = (CompStudiable)RuntimeHelpers.GetUninitializedObject(typeof(CompStudiable));
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(batBld57, new List<ThingComp> { batComp57, tcComp57, refuelComp57, hatchComp57, actComp57, studComp57 });

        ulong s57Base = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        typeof(CompPowerBattery).GetField("storedEnergy", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(batComp57, 250f);
        ulong s57Bat = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Bat == s57Base) throw new Exception("#301-R1: CompPowerBattery.StoredEnergy change must alter signature");

        tcComp57.targetTemperature = 14f;
        ulong s57Tc = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Tc == s57Bat) throw new Exception("#301-R1: CompTempControl.targetTemperature change must alter signature");

        refuelComp57.allowAutoRefuel = false;
        ulong s57Refuel = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Refuel == s57Tc) throw new Exception("#301-R1: CompRefuelable.allowAutoRefuel change must alter signature");

        typeof(CompHatcher).GetField("gestateProgress", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hatchComp57, 0.5f);
        ulong s57Hatch = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Hatch == s57Refuel) throw new Exception("#301-R1: CompHatcher.gestateProgress change must alter signature");

        actComp57.suppressionEnabled = true;
        ulong s57Act = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Act == s57Hatch) throw new Exception("#301-R1: CompActivity change must alter signature");

        studComp57.studyPoints = 3.5f;
        ulong s57Stud = HostSyncPublisher.ComputeCoreVisualSignature(batBld57);
        if (s57Stud == s57Act) throw new Exception("#301-R1: CompStudiable change must alter signature");

        var barrel57 = (Building_FermentingBarrel)RuntimeHelpers.GetUninitializedObject(typeof(Building_FermentingBarrel));
        barrel57.def = new ThingDef { defName = "TestBarrel57", thingClass = typeof(Building_FermentingBarrel), category = ThingCategory.Building, useHitPoints = false };
        typeof(Building_FermentingBarrel).GetField("progressInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(barrel57, 0.1f);
        ulong s57Bar1 = HostSyncPublisher.ComputeCoreVisualSignature(barrel57);
        typeof(Building_FermentingBarrel).GetField("progressInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(barrel57, 0.6f);
        if (HostSyncPublisher.ComputeCoreVisualSignature(barrel57) == s57Bar1)
            throw new Exception("#301-R1: Building_FermentingBarrel.Progress change must alter signature");
        var barMatField57 = typeof(Building_FermentingBarrel).GetField("barFilledCachedMat", BindingFlags.Instance | BindingFlags.NonPublic);
        if (barMatField57 != null)
        {
            float p57 = barrel57.Progress;
            barrel57.Progress = -1f;
            barrel57.Progress = p57;
            if (barMatField57.GetValue(barrel57) != null)
                throw new Exception("#301-R1: Resetting Building_FermentingBarrel.Progress must clear barFilledCachedMat");
        }

        // 58. #301-R2, #301-R3, #301-R4: Biotech Gene_Hemogen signature, multi-select Abilities/Entropy signatures, and IsSyncablePawnInspectComp vanilla stateful comps.
        var hemoGene58 = (Gene_Hemogen)RuntimeHelpers.GetUninitializedObject(typeof(Gene_Hemogen));
        hemoGene58.def = new GeneDef { defName = "Hemogenic", shortHash = 5801 };
        typeof(Gene_Resource).GetField("cur", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hemoGene58, 0.8f);
        typeof(Gene_Resource).GetField("max", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hemoGene58, 1.0f);
        hemoGene58.targetValue = 0.5f;
        hemoGene58.hemogenPacksAllowed = true;
        var geneTracker58 = (Pawn_GeneTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GeneTracker));
        typeof(Pawn_GeneTracker).GetField("xenogenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(geneTracker58, new List<Gene> { hemoGene58 });
        typeof(Pawn_GeneTracker).GetField("endogenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(geneTracker58, new List<Gene>());
        var pawn58 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn58.genes = geneTracker58;
        ulong gSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn58);
        typeof(Gene_Resource).GetField("cur", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hemoGene58, 0.4f);
        ulong gSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn58);
        hemoGene58.hemogenPacksAllowed = false;
        ulong gSig3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn58);
        if (gSig1 == gSig2 || gSig2 == gSig3)
            throw new Exception("#301-R2: ComputePawnTradeInventorySignature must react to Gene_Hemogen value & toggle changes");

        var ab58 = (Ability)RuntimeHelpers.GetUninitializedObject(typeof(Ability));
        ab58.def = new AbilityDef { defName = "TestAb58", shortHash = 5802 };
        ab58.maxCharges = 3;
        typeof(Ability).GetField("charges", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ab58, 3);
        var abTracker58 = (Pawn_AbilityTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_AbilityTracker));
        abTracker58.abilities = new List<Ability> { ab58 };
        pawn58.abilities = abTracker58;
        ulong abSig1 = HostSyncPublisher.ComputeColonistAbilitiesSignature(pawn58);
        typeof(Ability).GetField("charges", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ab58, 2);
        if (HostSyncPublisher.ComputeColonistAbilitiesSignature(pawn58) == abSig1)
            throw new Exception("#301-R3: ComputeColonistAbilitiesSignature must react to ability charge changes");

        var pe58 = (Pawn_PsychicEntropyTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PsychicEntropyTracker));
        typeof(Pawn_PsychicEntropyTracker).GetField("currentEntropy", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pe58, 10f);
        typeof(Pawn_PsychicEntropyTracker).GetField("currentPsyfocus", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pe58, 0.5f);
        typeof(Pawn_PsychicEntropyTracker).GetField("targetPsyfocus", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pe58, 0.5f);
        pe58.limitEntropyAmount = true;
        pawn58.psychicEntropy = pe58;
        ulong peSig1 = HostSyncPublisher.ComputeColonistEntropySignature(pawn58);
        typeof(Pawn_PsychicEntropyTracker).GetField("currentPsyfocus", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pe58, 0.75f);
        if (HostSyncPublisher.ComputeColonistEntropySignature(pawn58) == peSig1)
            throw new Exception("#301-R3: ComputeColonistEntropySignature must react to psyfocus changes");

        if (!ThingScribeSerializer.IsSyncablePawnInspectComp((CompMilkable)RuntimeHelpers.GetUninitializedObject(typeof(CompMilkable))) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp((CompShearable)RuntimeHelpers.GetUninitializedObject(typeof(CompShearable))) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp((CompEggLayer)RuntimeHelpers.GetUninitializedObject(typeof(CompEggLayer))) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp(actComp57) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp(studComp57) ||
            ThingScribeSerializer.IsSyncablePawnInspectComp((CompForbiddable)RuntimeHelpers.GetUninitializedObject(typeof(CompForbiddable))))
        {
            throw new Exception("#301-R4: IsSyncablePawnInspectComp must allow stateful vanilla animal/Anomaly comps and reject unrelated vanilla comps");
        }

        // 59. #301-U1 & #301-U3: Pre-mutation CallGuard suppresses redundant SetBabyFoodAllowed broadcasts; OpenRemoteDialogStylingStation round-trips cleanly.
        var babyFoodDef59 = new ThingDef { defName = "BabyFood59" };
        var babyFoodTracker59 = (Pawn_FoodRestrictionTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_FoodRestrictionTracker));
        typeof(Pawn_FoodRestrictionTracker).GetField("allowedBabyFoodTypes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(babyFoodTracker59, new Dictionary<ThingDef, bool> { [babyFoodDef59] = true });
        var babyConsumablesField59 = typeof(ITab_Pawn_Feeding).GetField("babyConsumableFoods", BindingFlags.Static | BindingFlags.NonPublic);
        var prevConsumables59 = babyConsumablesField59?.GetValue(null);
        try
        {
            babyConsumablesField59?.SetValue(null, new List<ThingDef> { babyFoodDef59 });
            if (ColonyStateSync.IsBabyFoodAllowedChange(babyFoodTracker59, new object[] { babyFoodDef59, true }))
                throw new Exception("#301-U1: IsBabyFoodAllowedChange must return false when allowed state is unchanged");
            if (!ColonyStateSync.IsBabyFoodAllowedChange(babyFoodTracker59, new object[] { babyFoodDef59, false }))
                throw new Exception("#301-U1: IsBabyFoodAllowedChange must return true when allowed state actually flips");
        }
        finally
        {
            babyConsumablesField59?.SetValue(null, prevConsumables59);
        }

        var stylingAct59 = new ColonyStateActionPayload(999L, 2, 0, ColonyStateActionKind.OpenRemoteDialogStylingStation, 701, 702, "", "");
        byte[] stylingWire59 = ColonyStateProtocol.EncodeColonyStateAction(stylingAct59);
        if (!ColonyStateProtocol.TryDecodeColonyStateAction(stylingWire59, out var stylingDec59) ||
            stylingDec59.Kind != ColonyStateActionKind.OpenRemoteDialogStylingStation ||
            stylingDec59.TargetId != 701 || stylingDec59.IntParam != 702)
            throw new Exception("#301-U3: OpenRemoteDialogStylingStation ColonyStateAction round-trip failed");

        // 60. #301-U2 & #301-U4: ReconcileGenepackTargetContainers reconciles both load and uncheck cleanly; Caravan Launch group gizmo is recognized as local world gizmo.
        var gpDef60 = new ThingDef { defName = "Genepack", thingClass = typeof(Genepack), category = ThingCategory.Item };
        var prevGpDef60 = ThingDefOf.Genepack;
        ThingDefOf.Genepack = gpDef60;
        try
        {
            var bank60 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
            var gpComp60 = (CompGenepackContainer)RuntimeHelpers.GetUninitializedObject(typeof(CompGenepackContainer));
            gpComp60.parent = bank60;
            var gpWanted60 = (Genepack)RuntimeHelpers.GetUninitializedObject(typeof(Genepack));
            gpWanted60.def = gpDef60;
            var gpUnchecked60 = (Genepack)RuntimeHelpers.GetUninitializedObject(typeof(Genepack));
            gpUnchecked60.def = gpDef60;
            gpUnchecked60.targetContainer = bank60;
            gpComp60.leftToLoad = new List<Thing> { gpWanted60 };

            var map60 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            var lister60 = new ListerThings(ListerThingsUse.Global);
            lister60.Add(gpWanted60);
            lister60.Add(gpUnchecked60);
            map60.listerThings = lister60;

            GenericITabCompSync.ReconcileGenepackTargetContainers(map60, gpComp60, notifyHostRefresh: false);
            if (!ReferenceEquals(gpWanted60.targetContainer, bank60) || gpUnchecked60.targetContainer != null)
                throw new Exception("#301-U2: ReconcileGenepackTargetContainers must set wanted targetContainer and clear unchecked targetContainer");
        }
        finally
        {
            ThingDefOf.Genepack = prevGpDef60;
        }

        var launchGizmoMethod60 = typeof(RimWorld.Planet.Caravan).GetMethod("GetLaunchGizmo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (launchGizmoMethod60 != null)
        {
            var dummyCaravan60 = (RimWorld.Planet.Caravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan));
            var caravanActionMethod60 = typeof(RimWorld.Planet.Caravan).GetMethod("RecacheInventory", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)!;
            var launchCmd60 = new Command_Action
            {
                defaultLabel = "CommandLaunchGroup",
                action = (Action)Delegate.CreateDelegate(typeof(Action), dummyCaravan60, caravanActionMethod60)
            };
            if (!UniversalIntentPatches.IsLocalWorldGizmo(launchCmd60))
                throw new Exception("#301-U4: Caravan CommandLaunchGroup gizmo must be treated as local world gizmo");
        }

        // 61. #307-R1: ClientVisualTicker.StepSkyfallersAndFlyers advances incoming & reversed Skyfallers and PawnFlyers smoothly without triggering Impact/LeaveMap/RespawnPawn.
        var prevGame61 = Current.Game;
        var tempGame61 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame61, new List<Map> { zMap });
        Current.Game = tempGame61;
        try
        {
            var lister61 = new ListerThings(ListerThingsUse.Global);
            var incomingSky61 = (Skyfaller)RuntimeHelpers.GetUninitializedObject(typeof(Skyfaller));
            incomingSky61.def = new ThingDef { defName = "DropPodIncoming61", thingClass = typeof(Skyfaller), category = ThingCategory.Ethereal, skyfaller = new SkyfallerProperties { reversed = false } };
            incomingSky61.ticksToImpact = 10;
            incomingSky61.ageTicks = 0;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(incomingSky61, (sbyte)0);

            var leavingSky61 = (Skyfaller)RuntimeHelpers.GetUninitializedObject(typeof(Skyfaller));
            leavingSky61.def = new ThingDef { defName = "DropPodLeaving61", thingClass = typeof(Skyfaller), category = ThingCategory.Ethereal, skyfaller = new SkyfallerProperties { reversed = true } };
            leavingSky61.ticksToImpact = 215;
            leavingSky61.ageTicks = 215;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(leavingSky61, (sbyte)0);

            var flyer61 = (PawnFlyer)RuntimeHelpers.GetUninitializedObject(typeof(PawnFlyer));
            flyer61.def = new ThingDef { defName = "PawnFlyer61", thingClass = typeof(PawnFlyer), category = ThingCategory.Pawn };
            typeof(PawnFlyer).GetField("ticksFlying", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flyer61, 10);
            typeof(PawnFlyer).GetField("ticksFlightTime", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flyer61, 15);
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flyer61, (sbyte)0);

            lister61.Add(incomingSky61);
            lister61.Add(leavingSky61);
            lister61.Add(flyer61);

            ClientVisualTicker.StepSkyfallersAndFlyers(lister61, steps: 20);
            int flyerTicksAfter61 = (int)typeof(PawnFlyer).GetField("ticksFlying", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(flyer61)!;
            if (incomingSky61.ticksToImpact != 0 || leavingSky61.ticksToImpact != leavingSky61.LeaveMapAfterTicks || flyerTicksAfter61 != 15)
                throw new Exception($"#307-R1: StepSkyfallersAndFlyers clamping failed (in={incomingSky61.ticksToImpact}, out={leavingSky61.ticksToImpact}, flyer={flyerTicksAfter61})");
        }
        finally
        {
            Current.Game = prevGame61;
        }

        // 62. #307-R2 & #307-R3: Royalty title promotions/permit cooldowns/heir changes and Biotech child learning/growthPoints alter ComputePawnTradeInventorySignature.
        var fac62 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        fac62.loadID = 6201;
        var roy62 = (Pawn_RoyaltyTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_RoyaltyTracker));
        var title62 = (RoyalTitle)RuntimeHelpers.GetUninitializedObject(typeof(RoyalTitle));
        title62.faction = fac62;
        title62.def = new RoyalTitleDef { defName = "Acolyte", shortHash = 6210 };
        var permit62 = (FactionPermit)RuntimeHelpers.GetUninitializedObject(typeof(FactionPermit));
        typeof(FactionPermit).GetField("permit", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(permit62, new RoyalTitlePermitDef { defName = "CallTroopers", shortHash = 6220 });
        typeof(FactionPermit).GetField("lastUsedTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(permit62, -1);
        typeof(Pawn_RoyaltyTracker).GetField("titles", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(roy62, new List<RoyalTitle> { title62 });
        typeof(Pawn_RoyaltyTracker).GetField("factionPermits", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(roy62, new List<FactionPermit> { permit62 });
        typeof(Pawn_RoyaltyTracker).GetField("heirs", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(roy62, new Dictionary<Faction, Pawn>());
        var pawn62 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn62.royalty = roy62;

        ulong rSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn62);
        title62.def = new RoyalTitleDef { defName = "Knight", shortHash = 6211 };
        ulong rSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn62);
        typeof(FactionPermit).GetField("lastUsedTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(permit62, 50000);
        ulong rSig3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn62);
        if (rSig1 == rSig2 || rSig2 == rSig3)
            throw new Exception("#307-R3: ComputePawnTradeInventorySignature must react to Royalty title promotion & permit cooldown changes");

        // 63. #307-U1 & #307-U3: AutoSlaughterScribe calls Notify_ConfigChanged (cacheDirty = true); OpenRemoteDialogStylingStation rejects missing non-negative station IDs (prevents DevMode fallback).
        var prevGame63 = Current.Game;
        var tempGame63 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map63 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map63.uniqueID = 6301;
        var asMgr63 = (AutoSlaughterManager)RuntimeHelpers.GetUninitializedObject(typeof(AutoSlaughterManager));
        asMgr63.map = map63;
        asMgr63.configs = new List<AutoSlaughterConfig>();
        var cacheDirtyField63 = typeof(AutoSlaughterManager).GetField("cacheDirty", BindingFlags.Instance | BindingFlags.NonPublic)!;
        cacheDirtyField63.SetValue(asMgr63, false);
        map63.autoSlaughterManager = asMgr63;
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame63, new List<Map> { map63 });
        Current.Game = tempGame63;
        try
        {
            var asAct63 = new ColonyStateActionPayload(999L, 6301, 0, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, "", "<RimCoopSave><configs /></RimCoopSave>");
            if (!ColonyDialogAndCaravanSync.TryApplyAction(asAct63, isHost: true) ||
                cacheDirtyField63.GetValue(asMgr63) is not true)
                throw new Exception("#307-U1: AutoSlaughterScribe must invoke Notify_ConfigChanged so cacheDirty becomes true");
        }
        finally
        {
            Current.Game = prevGame63;
        }

        var dummyStation63 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        if (ColonyStateSync.CanOpenRemoteStylingStation(pawn62, stationThingId: 702, resolvedStation: null) ||
            !ColonyStateSync.CanOpenRemoteStylingStation(pawn62, stationThingId: 702, resolvedStation: dummyStation63) ||
            !ColonyStateSync.CanOpenRemoteStylingStation(pawn62, stationThingId: -1, resolvedStation: null) ||
            ColonyStateSync.CanOpenRemoteStylingStation(null, stationThingId: 702, resolvedStation: dummyStation63))
        {
            throw new Exception("#307-U3: CanOpenRemoteStylingStation must reject missing stationThing when stationThingId >= 0");
        }

        // 64. #320-L1: EnsureReusedPawnStubDef registers ONLY in DefDatabase<ThingDef>.defsByName (never AllDefs/defsList) and has race.Animal == false.
        var stubDef64 = ThingScribeSerializer.EnsureReusedPawnStubDef();
        var resolvedStub64 = DefDatabase<ThingDef>.GetNamedSilentFail("__RimCoop_ReusedPawnStub__");
        if (!ReferenceEquals(stubDef64, resolvedStub64) ||
            DefDatabase<ThingDef>.AllDefsListForReading.Contains(stubDef64) ||
            DefDatabase<ThingDef>.AllDefs.Contains(stubDef64) ||
            stubDef64.race == null ||
            stubDef64.race.Animal)
        {
            throw new Exception("#320-L1: __RimCoop_ReusedPawnStub__ must resolve via GetNamedSilentFail, stay absent from AllDefs, and have race.Animal == false");
        }

        // 65. #332-R1, #332-R2, #332-R3: OutfitStand cache refresh resets holdingWeaponCached & cachedBeauty; InspirationHandler & Pawn_MutantTracker alter ComputePawnTradeInventorySignature.
        var stand65 = (Building_OutfitStand)RuntimeHelpers.GetUninitializedObject(typeof(Building_OutfitStand));
        var standOwner65 = new ThingOwner<Thing>(stand65);
        typeof(Building_OutfitStand).GetField("innerContainer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(stand65, standOwner65);
        typeof(Building_OutfitStand).GetField("holdingWeaponCached", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(stand65, true);
        typeof(Building_OutfitStand).GetField("cachedBeauty", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(stand65, 42f);
        ThingScribeSerializer.RefreshOutfitStandVisualCache(stand65);
        bool standHoldingAfter65 = (bool)typeof(Building_OutfitStand).GetField("holdingWeaponCached", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stand65)!;
        float standBeautyAfter65 = (float)typeof(Building_OutfitStand).GetField("cachedBeauty", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stand65)!;
        if (standHoldingAfter65 || standBeautyAfter65 >= 0f)
            throw new Exception("#332-R1: RefreshOutfitStandVisualCache must clear stale holdingWeaponCached and reset cachedBeauty to -1f");

        var pawn65 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var ms65 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        var ih65 = (InspirationHandler)RuntimeHelpers.GetUninitializedObject(typeof(InspirationHandler));
        ms65.inspirationHandler = ih65;
        pawn65.mindState = ms65;
        ulong sig65A = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn65);
        var insp65 = (Inspiration)RuntimeHelpers.GetUninitializedObject(typeof(Inspiration));
        insp65.def = new InspirationDef { defName = "Inspired_Creativity", shortHash = 6501 };
        typeof(InspirationHandler).GetField("curState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ih65, insp65);
        ulong sig65B = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn65);
        var mut65 = (Pawn_MutantTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_MutantTracker));
        typeof(Pawn_MutantTracker).GetField("def", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mut65, new MutantDef { defName = "Ghoul", shortHash = 6502 });
        typeof(Pawn_MutantTracker).GetField("hasTurned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mut65, true);
        pawn65.mutant = mut65;
        ulong sig65C = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn65);
        if (sig65A == sig65B || sig65B == sig65C)
            throw new Exception("#332-R2/#332-R3: ComputePawnTradeInventorySignature must react to Inspiration and Mutant state changes");

        // 66. #332-R4: Synchronous _activeRemoteOrderPeerId takes precedence over stale PendingRemoteTradeJobsByPawnId from another peer.
        ColonyStateSync.ClearTrackedRemoteTradeJobs();
        var pawn66 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn66.thingIDNumber = 6601;
        var jobs66 = (Verse.AI.Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_JobTracker));
        var curJob66 = (Verse.AI.Job)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Job));
        curJob66.loadID = 9999;
        jobs66.curJob = curJob66;
        pawn66.jobs = jobs66;
        ColonyStateSync.TrackRemoteOrderedTradeJob(pawn66, jobLoadId: 1111, peerId: 10, jobDefName: "TradeWithPawn");
        using (ColonyStateSync.EnterRemoteTradeOrderScope(20))
        {
            if (!ColonyStateSync.TryConsumeRemoteTradeInitiator(pawn66, out int peer66, skipConnectivityCheckForTest: true) || peer66 != 20)
                throw new Exception($"#332-R4: Active synchronous peer (20) must not be sabotaged by stale deferred job from peer 10 (got peer={peer66})");
        }
        ColonyStateSync.ClearTrackedRemoteTradeJobs();

        // 67. #332-R5: Visual-only Stance_Warmup applies with verb == null and StepPawnStances ticks it down to Stance_Mobile without calling StanceTick/Expire.
        var prevGame67 = Current.Game;
        var tempGame67 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame67, new List<Map> { zMap });
        Current.Game = tempGame67;
        try
        {
            var pawn67 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn67.thingIDNumber = 6701;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn67, (sbyte)0);
            var stances67 = (Pawn_StanceTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_StanceTracker));
            stances67.pawn = pawn67;
            pawn67.stances = stances67;

            ClientVisualTicker.ApplyVisualPawnAimStance(pawn67, stanceKind: 1, new LocalTargetInfo(new IntVec3(5, 0, 5)), ticksLeft: 10, pieSizeFactor: 0.75f, drawAimPie: true, neverAimWeapon: false);
            if (pawn67.stances.curStance is not Stance_Warmup w67 || w67.verb != null || w67.ticksLeft != 10)
                throw new Exception("#332-R5: ApplyVisualPawnAimStance must set visual-only Stance_Warmup with verb == null");

            ClientVisualTicker.StepPawnStances(new[] { pawn67 }, steps: 4);
            if (pawn67.stances.curStance is not Stance_Warmup w67Mid || w67Mid.ticksLeft != 6)
                throw new Exception("#332-R5: StepPawnStances must decrement ticksLeft");

            ClientVisualTicker.StepPawnStances(new[] { pawn67 }, steps: 10);
            if (pawn67.stances.curStance is not Stance_Mobile)
                throw new Exception("#332-R5: StepPawnStances must revert to Stance_Mobile at ticksLeft <= 0");
        }
        finally
        {
            Current.Game = prevGame67;
        }

        // 68. #332-U1, #332-U2, #332-U4: Designator_Eyedropper is client-local read-only; HiddenItemsManager signature detects SetDiscovered; MapSubstateKind.HiddenItems round-trips.
        var eye68 = (Designator_Eyedropper)RuntimeHelpers.GetUninitializedObject(typeof(Designator_Eyedropper));
        if (!UniversalIntentPatches.IsClientLocalReadOnlyDesignator(eye68))
            throw new Exception("#332-U1: Designator_Eyedropper must be treated as client-local read-only");

        var hiddenDef68 = new ThingDef { defName = "Bioferrite68", shortHash = 6801, hiddenWhileUndiscovered = true };
        var hiddenMgr68 = (HiddenItemsManager)RuntimeHelpers.GetUninitializedObject(typeof(HiddenItemsManager));
        typeof(HiddenItemsManager).GetField("hiddenItemDefs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(hiddenMgr68, new Dictionary<ThingDef, bool> { [hiddenDef68] = true });
        ulong hSig1 = HostSyncPublisher.ComputeHiddenItemsSignature(hiddenMgr68);
        hiddenMgr68.SetDiscovered(hiddenDef68);
        ulong hSig2 = HostSyncPublisher.ComputeHiddenItemsSignature(hiddenMgr68);
        if (hSig1 == hSig2)
            throw new Exception("#332-U2: ComputeHiddenItemsSignature must change when an item is discovered");

        var hiddenWire68 = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1234L, -1, MapSubstateKind.HiddenItems, "<RimCoopSave/>"));
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(hiddenWire68, out var hiddenDec68) || hiddenDec68 == null || hiddenDec68.Kind != MapSubstateKind.HiddenItems)
            throw new Exception("#332-U2: MapSubstateKind.HiddenItems wire round-trip failed");

        var stanceWire68 = SyncWireCodec.EncodeVisualEventBatch(new VisualEventBatchMessage(1234L, 1, new[] { new VisualEventEntry(VisualEventKind.PawnAimStance, "873:30:901", 10f, 12f, 1f, 0x05) }));
        if (!SyncWireCodec.TryDecodeVisualEventBatch(stanceWire68, out var stanceDec68) || stanceDec68 == null || stanceDec68.Events.Count != 1 || stanceDec68.Events[0].Kind != VisualEventKind.PawnAimStance)
            throw new Exception("#332-R5: VisualEventKind.PawnAimStance wire round-trip failed");

        // 69. #347-R1 & #347-R2: SituationalThoughtHandler dirtying; held weapon/apparel CompShield/ICompWithCharges/CompBiocodable in ComputePawnTradeInventorySignature & ThingListMatchesInnerListXml.
        var pawn69 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn69.thingIDNumber = 6901;
        var eq69 = (Pawn_EquipmentTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_EquipmentTracker));
        var eqList69 = new ThingOwner<ThingWithComps>(eq69);
        typeof(Pawn_EquipmentTracker).GetField("equipment", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(eq69, eqList69);
        pawn69.equipment = eq69;
        var ap69 = (Pawn_ApparelTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_ApparelTracker));
        var apList69 = new ThingOwner<Apparel>(ap69);
        typeof(Pawn_ApparelTracker).GetField("wornApparel", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ap69, apList69);
        pawn69.apparel = ap69;

        var swordDef69 = new ThingDef { defName = "Sword69", shortHash = 6911, useHitPoints = true };
        var sword69 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        sword69.def = swordDef69;
        sword69.thingIDNumber = 6910;
        sword69.stackCount = 1;
        sword69.HitPoints = 100;
        var bio69 = (CompBiocodable)RuntimeHelpers.GetUninitializedObject(typeof(CompBiocodable));
        bio69.parent = sword69;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sword69, new List<ThingComp> { bio69 });
        ((List<ThingWithComps>)typeof(ThingOwner<ThingWithComps>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(eqList69)!).Add(sword69);

        var beltDef69 = new ThingDef { defName = "Belt69", shortHash = 6912, useHitPoints = true };
        var belt69 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
        belt69.def = beltDef69;
        belt69.thingIDNumber = 6920;
        belt69.stackCount = 1;
        belt69.HitPoints = 80;
        var shield69 = (CompShield)RuntimeHelpers.GetUninitializedObject(typeof(CompShield));
        shield69.parent = belt69;
        var shieldEnergyField69 = typeof(CompShield).GetField("energy", BindingFlags.Instance | BindingFlags.NonPublic)!;
        shieldEnergyField69.SetValue(shield69, 1.0f);
        var charged69 = (CompApparelReloadable)RuntimeHelpers.GetUninitializedObject(typeof(CompApparelReloadable));
        charged69.parent = belt69;
        var remChargesField69 = typeof(CompApparelVerbOwner_Charged).GetField("remainingCharges", BindingFlags.Instance | BindingFlags.NonPublic)!;
        remChargesField69.SetValue(charged69, 5);
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(belt69, new List<ThingComp> { shield69, charged69 });
        ((List<Apparel>)typeof(ThingOwner<Apparel>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(apList69)!).Add(belt69);

        ulong sig69A = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn69);
        shieldEnergyField69.SetValue(shield69, 0.25f);
        ulong sig69B = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn69);
        remChargesField69.SetValue(charged69, 2);
        ulong sig69C = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn69);
        typeof(CompBiocodable).GetField("biocoded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bio69, true);
        typeof(CompBiocodable).GetField("codedPawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bio69, pawn69);
        ulong sig69D = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn69);
        if (sig69A == sig69B || sig69B == sig69C || sig69C == sig69D)
            throw new Exception("#347-R2: ComputePawnTradeInventorySignature must react to CompShield energy, ICompWithCharges remainingCharges, and CompBiocodable state");

        var plainSword69 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        plainSword69.def = swordDef69;
        plainSword69.thingIDNumber = 6930;
        plainSword69.HitPoints = 100;
        var xml69Same = new System.Xml.XmlDocument();
        xml69Same.LoadXml($"<innerList><li><id>{plainSword69.ThingID}</id><health>100</health></li></innerList>");
        var xml69HpDiff = new System.Xml.XmlDocument();
        xml69HpDiff.LoadXml($"<innerList><li><id>{plainSword69.ThingID}</id><health>55</health></li></innerList>");
        var xml69Stateful = new System.Xml.XmlDocument();
        xml69Stateful.LoadXml($"<innerList><li><id>{sword69.ThingID}</id><health>100</health></li></innerList>");
        if (!ThingScribeSerializer.ThingListMatchesInnerListXml(new[] { plainSword69 }, xml69Same.DocumentElement) ||
            ThingScribeSerializer.ThingListMatchesInnerListXml(new[] { plainSword69 }, xml69HpDiff.DocumentElement) ||
            ThingScribeSerializer.ThingListMatchesInnerListXml(new[] { sword69 }, xml69Stateful.DocumentElement))
            throw new Exception("#347-R2: ThingListMatchesInnerListXml must reject <health> mismatches and stateful gear comps");

        // 70. #347-R3: Built-in combat/DLC comps in IsSyncablePawnInspectComp, IsPeriodicVitalsPollCandidate, and ComputeCoreVisualSignature.
        var piComp70 = (CompProjectileInterceptor)RuntimeHelpers.GetUninitializedObject(typeof(CompProjectileInterceptor));
        var ovComp70 = (CompOverseerSubject)RuntimeHelpers.GetUninitializedObject(typeof(CompOverseerSubject));
        var mpcComp70 = (CompMechPowerCell)RuntimeHelpers.GetUninitializedObject(typeof(CompMechPowerCell));
        if (!ThingScribeSerializer.IsSyncablePawnInspectComp(shield69) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp(piComp70) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp(ovComp70) ||
            !ThingScribeSerializer.IsSyncablePawnInspectComp(mpcComp70))
            throw new Exception("#347-R3: IsSyncablePawnInspectComp must include CompShield, CompProjectileInterceptor, CompOverseerSubject, CompMechPowerCell");

        var prevGame70 = Current.Game;
        var tempGame70 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame70, new List<Map> { zMap });
        Current.Game = tempGame70;
        try
        {
            var centurion70 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            centurion70.thingIDNumber = 7001;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(centurion70, (sbyte)0);
            typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(centurion70, new List<ThingComp> { piComp70 });
            var dummyPlayerFaction70 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            if (!HostSyncPublisher.IsPeriodicVitalsPollCandidate(centurion70, dummyPlayerFaction70))
                throw new Exception("#347-R3: IsPeriodicVitalsPollCandidate must include pawns with CompProjectileInterceptor");
        }
        finally
        {
            Current.Game = prevGame70;
        }

        var turret70 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        turret70.def = new ThingDef { defName = "MechShield70", shortHash = 7010 };
        piComp70.parent = turret70;
        piComp70.currentHitPoints = 500;
        var treeComp70 = (CompTreeConnection)RuntimeHelpers.GetUninitializedObject(typeof(CompTreeConnection));
        treeComp70.parent = turret70;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(turret70, new List<ThingComp> { piComp70, treeComp70 });
        ulong vis70A = HostSyncPublisher.ComputeCoreVisualSignature(turret70);
        piComp70.currentHitPoints = 120;
        ulong vis70B = HostSyncPublisher.ComputeCoreVisualSignature(turret70);
        typeof(CompTreeConnection).GetField("connectionStrength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(treeComp70, 0.75f);
        ulong vis70C = HostSyncPublisher.ComputeCoreVisualSignature(turret70);
        if (vis70A == vis70B || vis70B == vis70C)
            throw new Exception("#347-R3: ComputeCoreVisualSignature must react to CompProjectileInterceptor and CompTreeConnection state");

        // 71. #347-R4, #347-R5, #347-R6: ReconcileCaravanMirrorPath, AffectsResourceCounter, and BattleLog.cachedActiveEntries invalidation.
        var caravan71 = (RimWorld.Planet.Caravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan));
        var cp71 = (RimWorld.Planet.Caravan_PathFollower)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan_PathFollower));
        cp71.curPath = new RimWorld.Planet.WorldPath();
        caravan71.pather = cp71;
        ClientSyncApplier.ReconcileCaravanMirrorPath(caravan71, RimWorld.Planet.PlanetTile.Invalid, RimWorld.Planet.PlanetTile.Invalid, moving: false, tileChanged: false);
        if (cp71.curPath != null)
            throw new Exception("#347-R4: ReconcileCaravanMirrorPath must clear curPath when moving is false");

        var resThing71 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        resThing71.def = new ThingDef { defName = "Steel71", resourceReadoutPriority = ResourceCountPriority.Middle };
        resThing71.stackCount = 1;
        var nonResThing71 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        nonResThing71.def = new ThingDef { defName = "Rock71", resourceReadoutPriority = ResourceCountPriority.Uncounted };
        var storage71 = (Building_Storage)RuntimeHelpers.GetUninitializedObject(typeof(Building_Storage));
        storage71.def = new ThingDef { defName = "Shelf71", resourceReadoutPriority = ResourceCountPriority.Uncounted };
        var minified71 = (MinifiedThing)RuntimeHelpers.GetUninitializedObject(typeof(MinifiedThing));
        minified71.def = new ThingDef { defName = "Minified71", resourceReadoutPriority = ResourceCountPriority.Uncounted };
        var minOwner71 = new ThingOwner<Thing>(minified71, oneStackOnly: true);
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(minOwner71)!).Add(resThing71);
        typeof(MinifiedThing).GetField("innerContainer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(minified71, minOwner71);
        if (!ClientSyncApplier.AffectsResourceCounter(resThing71) ||
            !ClientSyncApplier.AffectsResourceCounter(storage71) ||
            !ClientSyncApplier.AffectsResourceCounter(minified71) ||
            ClientSyncApplier.AffectsResourceCounter(nonResThing71))
            throw new Exception("#347-R5: AffectsResourceCounter must match CountAsResource, ISlotGroupParent, and MinifiedThing(CountAsResource)");

        var prevGame71 = Current.Game;
        var tempGame71 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var battleLog71 = new BattleLog();
        var cachedEntriesField71 = typeof(BattleLog).GetField("cachedActiveEntries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        cachedEntriesField71.SetValue(battleLog71, new HashSet<LogEntry>());
        tempGame71.battleLog = battleLog71;
        var world71 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        tempGame71.World = world71;
        Current.Game = tempGame71;
        try
        {
            var wrb71 = new WorldReferenceBatch { Battles = true };
            if (!wrb71.Apply("<RimCoopSave><battles /><arrivals /></RimCoopSave>", new Dictionary<int, Pawn>()) ||
                cachedEntriesField71.GetValue(battleLog71) != null)
                throw new Exception("#347-R6: WorldReferenceBatch.Apply(Battles=true) must clear BattleLog.cachedActiveEntries");
        }
        finally
        {
            Current.Game = prevGame71;
        }

        // 72. #347-U1: Official DLC stateful GameComponents are syncable while unrelated core GameComponents stay excluded.
        if (!ThingScribeSerializer.IsSyncableComponentType(typeof(GameComponent_Anomaly)) ||
            !ThingScribeSerializer.IsSyncableComponentType(typeof(GameComponent_PsychicRitualManager)) ||
            !ThingScribeSerializer.IsSyncableComponentType(typeof(GameComponent_Bossgroup)) ||
            ThingScribeSerializer.IsSyncableComponentType(typeof(GameComponent_OnetimeNotification)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(GameComponent_Anomaly), typeof(GameComponent)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(GameComponent_PsychicRitualManager), typeof(GameComponent)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(GameComponent_Bossgroup), typeof(GameComponent)) ||
            HostSyncPublisher.IsStatefulModComponentType(typeof(GameComponent_OnetimeNotification), typeof(GameComponent)))
            throw new Exception("#347-U1: IsSyncableComponentType/IsStatefulModComponentType must accept Anomaly/PsychicRitualManager/Bossgroup and reject unrelated core GameComponents");

        // 73. #347-U2: Delayed world-map Caravan/Shuttle trade initiators track, consume (clearing siblings), cancel on non-trade StartPath, and clear on ForgetPeerTrades.
        ColonyStateSync.ClearTrackedRemoteTradeJobs();
        var sett73 = (RimWorld.Planet.Settlement)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Settlement));
        sett73.ID = 7301;
        var neg73A = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        neg73A.thingIDNumber = 7311;
        neg73A.stackCount = 1;
        var neg73B = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        neg73B.thingIDNumber = 7312;
        neg73B.stackCount = 1;
        var car73 = (RimWorld.Planet.Caravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan));
        var carPawns73 = new ThingOwner<Pawn>(car73);
        var carPawnsList73 = (List<Pawn>)typeof(ThingOwner<Pawn>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(carPawns73)!;
        carPawnsList73.Add(neg73A);
        carPawnsList73.Add(neg73B);
        car73.pawns = carPawns73;
        var pather73 = (RimWorld.Planet.Caravan_PathFollower)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan_PathFollower));
        typeof(RimWorld.Planet.Caravan_PathFollower).GetField("caravan", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pather73, car73);
        var tradeAction73 = new RimWorld.Planet.CaravanArrivalAction_Trade(sett73);
        ColonyStateSync.TrackPendingRemoteWorldTradeFromAction(pather73, new object?[] { RimWorld.Planet.PlanetTile.Invalid, tradeAction73, false, true }, peerId: 42);
        if (!ColonyStateSync.TryConsumeRemoteWorldTradeInitiator(sett73, neg73B, out int peer73, skipConnectivityCheckForTest: true) || peer73 != 42)
            throw new Exception($"#347-U2: TryConsumeRemoteWorldTradeInitiator must match caravan negotiator for peer 42 (got {peer73})");
        if (ColonyStateSync.TryConsumeRemoteWorldTradeInitiator(sett73, neg73A, out _, skipConnectivityCheckForTest: true))
            throw new Exception("#347-U2: Consuming one negotiator must clear sibling caravan entries for that settlement");
        var shuttleTrade73 = new RimWorld.Planet.TransportersArrivalAction_Trade(sett73, "MessageShuttleArrived");
        ColonyStateSync.TrackPendingRemoteWorldTradeFromAction(null, new object?[] { car73, RimWorld.Planet.PlanetTile.Invalid, shuttleTrade73 }, peerId: 55);
        ColonyStateSync.TrackPendingRemoteWorldTradeFromAction(pather73, new object?[] { RimWorld.Planet.PlanetTile.Invalid, null, false, true }, peerId: 55);
        if (ColonyStateSync.TryConsumeRemoteWorldTradeInitiator(sett73, neg73A, out _, skipConnectivityCheckForTest: true))
            throw new Exception("#347-U2: Non-trade StartPath must clear stale pending world trade entries");
        ColonyStateSync.ClearTrackedRemoteTradeJobs();

        // 74. #347-U4: Dialog_InfoCard awaitingExecution toggle emits PawnMedicalCareUpdate("awaitingExecution").
        var pawn74 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn74.thingIDNumber = 7401;
        var guilt74 = (Pawn_GuiltTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GuiltTracker));
        guilt74.awaitingExecution = false;
        pawn74.guilt = guilt74;
        var infoCard74 = (Dialog_InfoCard)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_InfoCard));
        typeof(Dialog_InfoCard).GetField("thing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(infoCard74, pawn74);
        var emitted74 = new List<(ColonyStateActionKind Kind, int TargetId, int IntParam, string DefName)>();
        var prevEmit74 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, targetId, intParam, defName, _) =>
            emitted74.Add((kind, targetId, intParam, defName));
        try
        {
            UniversalConfigDialogRelay.TrackInfoCardOpenForTest(infoCard74);
            guilt74.awaitingExecution = true;
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(infoCard74, advanceBaseline: false);
            if (emitted74.Count != 1 ||
                emitted74[0].Kind != ColonyStateActionKind.PawnMedicalCareUpdate ||
                emitted74[0].TargetId != 7401 ||
                emitted74[0].IntParam != 1 ||
                emitted74[0].DefName != "awaitingExecution")
                throw new Exception("#347-U4: Dialog_InfoCard awaitingExecution change must emit PawnMedicalCareUpdate(awaitingExecution=1)");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit74;
        }

        // 75. #359-L1: Pawn_StyleObserverTracker changes ComputePawnTradeInventorySignature & refreshes via TryRefreshPawnAllegianceInPlace; RefreshPawnRecentMemory is null-safe without throwing.
        var pawn75 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn75.def = new ThingDef { defName = "Human75", race = new RaceProperties() };
        pawn75.thingIDNumber = 7501;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn75, (sbyte)-1);
        pawn75.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms75 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms75.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        ms75.inspirationHandler = (InspirationHandler)RuntimeHelpers.GetUninitializedObject(typeof(InspirationHandler));
        pawn75.mindState = ms75;
        var so75 = new Pawn_StyleObserverTracker(pawn75);
        pawn75.styleObserver = so75;
        ulong sig75A = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn75);
        typeof(Pawn_StyleObserverTracker).GetField("styleDominanceThoughtIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(so75, 1);
        ulong sig75B = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn75);
        if (sig75A == sig75B)
            throw new Exception("#359-L1: ComputePawnTradeInventorySignature must react to Pawn_StyleObserverTracker.StyleDominanceThoughtIndex");
        var prevGame75 = Current.Game;
        var tempGame75 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var world75 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        world75.factionManager = new FactionManager();
        tempGame75.World = world75;
        Current.Game = tempGame75;
        try
        {
            if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(
                    pawn75,
                    "<RimCoopSave><thing><styleObserver><styleDominanceThoughtIndex>0</styleDominanceThoughtIndex></styleObserver></thing></RimCoopSave>",
                    null) ||
                so75.StyleDominanceThoughtIndex != 0)
            {
                throw new Exception($"#359-L1: TryRefreshPawnAllegianceInPlace must refresh pawn.styleObserver to 0 (got {so75.StyleDominanceThoughtIndex})");
            }
            if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(
                    pawn75,
                    "<RimCoopSave><thing><styleObserver /></thing></RimCoopSave>",
                    null) ||
                so75.StyleDominanceThoughtIndex != -1)
            {
                throw new Exception($"#359-L1: TryRefreshPawnAllegianceInPlace must reset pawn.styleObserver to -1 on default-omitted XML (got {so75.StyleDominanceThoughtIndex})");
            }
        }
        finally
        {
            Current.Game = prevGame75;
        }
        ClientVisualTicker.RefreshPawnRecentMemory(pawn75);

        // 76. #363-L1 & #363-L2: RefreshSituationalThoughts runs UpdateAllMoodThoughts + RecalculateState on cachedThoughts; ApplyMirroredDriverState toggles asleep & ActiveSkill cleanly.
        var prevGame76 = Current.Game;
        var tempGame76 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame76, new List<Map> { zMap });
        tempGame76.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        var prevSitDefs76 = ThoughtUtility.situationalNonSocialThoughtDefs;
        ThoughtUtility.situationalNonSocialThoughtDefs = new List<ThoughtDef>();
        Current.Game = tempGame76;
        try
        {
            var pawn76 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn76.def = new ThingDef { defName = "Human76", race = new RaceProperties() };
            pawn76.thingIDNumber = 7601;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn76, (sbyte)0);
            var needs76 = (Pawn_NeedsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_NeedsTracker));
            var mood76 = (Need_Mood)RuntimeHelpers.GetUninitializedObject(typeof(Need_Mood));
            var thoughts76 = (ThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(ThoughtHandler));
            var sit76 = new SituationalThoughtHandler(pawn76);
            thoughts76.situational = sit76;
            mood76.thoughts = thoughts76;
            needs76.mood = mood76;
            pawn76.needs = needs76;

            ThingScribeSerializer.RefreshSituationalThoughts(pawn76);
            var uncalcThought76 = new TestRecalcSituationalThought76
            {
                pawn = pawn76,
                def = new ThoughtDef
                {
                    defName = "TestSit76",
                    stages = new List<ThoughtStage> { new() { label = "ok", baseMoodEffect = -4f } }
                }
            };
            typeof(Thought_Situational).GetField("curStageIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uncalcThought76, -1);
            var cachedList76 = (List<Thought_Situational>)typeof(SituationalThoughtHandler)
                .GetField("cachedThoughts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sit76)!;
            cachedList76.Add(uncalcThought76);
            if (uncalcThought76.Active)
                throw new Exception("#363-L1: Test thought must start inactive (curStageIndex == -1)");
            int recalc76 = ThingScribeSerializer.RecalculateInactiveSituationalThoughts(sit76);
            if (recalc76 != 1 || !uncalcThought76.Active || uncalcThought76.RecalcCount < 1)
                throw new Exception($"#363-L1: RecalculateInactiveSituationalThoughts must activate freshly appended Precept thoughts (recalc={recalc76}, Active={uncalcThought76.Active}, RecalcCount={uncalcThought76.RecalcCount})");

            var jt76 = (Verse.AI.Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_JobTracker));
            var job76 = new Verse.AI.Job { loadID = 7610, def = new JobDef { defName = "TestJob76" } };
            jt76.curJob = job76;
            pawn76.jobs = jt76;
            WorkReservationSync.EnsurePassiveCurDriver(pawn76);
            var skill76 = new SkillDef { defName = "Cooking76" };
            WorkReservationSync.ApplyMirroredDriverState(pawn76, isAsleep: true, activeSkill: skill76);
            if (!pawn76.jobs.curDriver!.asleep || !ReferenceEquals(pawn76.jobs.curDriver.ActiveSkill, skill76))
                throw new Exception("#363-L2: ApplyMirroredDriverState must set asleep=true and passive Toil ActiveSkill");
            WorkReservationSync.ApplyMirroredDriverState(pawn76, isAsleep: false, activeSkill: null);
            if (pawn76.jobs.curDriver.asleep || pawn76.jobs.curDriver.ActiveSkill != null)
                throw new Exception("#363-L2: ApplyMirroredDriverState must clear asleep and ActiveSkill");
        }
        finally
        {
            ThoughtUtility.situationalNonSocialThoughtDefs = prevSitDefs76;
            Current.Game = prevGame76;
        }

        // 77. #369-L1 & #369-L2: ComputeColonistNeedsSignature detects Need_Beauty 0.154 -> 0.146 category crossing; RoomTemperatures uses 0.1C quantization (15.8 vs 16.0).
        var pawn77 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var needs77 = (Pawn_NeedsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_NeedsTracker));
        var beauty77 = (Need_Beauty)RuntimeHelpers.GetUninitializedObject(typeof(Need_Beauty));
        beauty77.def = new NeedDef { defName = "Beauty" };
        var curLevelIntField77 = typeof(Need).GetField("curLevelInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        typeof(Pawn_NeedsTracker).GetField("needs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(needs77, new List<Need> { beauty77 });
        pawn77.needs = needs77;
        curLevelIntField77.SetValue(beauty77, 0.154f);
        ulong nSig77A = HostSyncPublisher.ComputeColonistNeedsSignature(pawn77);
        curLevelIntField77.SetValue(beauty77, 0.146f);
        ulong nSig77B = HostSyncPublisher.ComputeColonistNeedsSignature(pawn77);
        if (nSig77A == nSig77B)
            throw new Exception("#369-L1: ComputeColonistNeedsSignature must detect Need_Beauty 0.154 -> 0.146 threshold crossing");

        var roomMap77 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var rg77 = (RegionGrid)RuntimeHelpers.GetUninitializedObject(typeof(RegionGrid));
        var room77 = (Room)RuntimeHelpers.GetUninitializedObject(typeof(Room));
        var d77 = (District)RuntimeHelpers.GetUninitializedObject(typeof(District));
        var tt77 = (RoomTempTracker)RuntimeHelpers.GetUninitializedObject(typeof(RoomTempTracker));
        typeof(RoomTempTracker).GetField("temperatureInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tt77, 15.8f);
        typeof(Room).GetField("tempTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(room77, tt77);
        typeof(Room).GetField("cachedCellCount", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(room77, 12);
        typeof(Room).GetField("districts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(room77, new List<District> { d77 });
        typeof(Room).GetField("ID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(room77, 77);
        typeof(District).GetField("regions", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(d77, new List<Region>());
        typeof(RegionGrid).GetField("allRooms", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(rg77, new List<Room> { room77 });
        roomMap77.regionGrid = rg77;
        ulong tSig77A = HostSyncPublisher.ComputeRoomTemperaturesSignature(roomMap77);
        typeof(RoomTempTracker).GetField("temperatureInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tt77, 16.0f);
        ulong tSig77B = HostSyncPublisher.ComputeRoomTemperaturesSignature(roomMap77);
        if (tSig77A == tSig77B)
            throw new Exception("#369-L2: ComputeRoomTemperaturesSignature must distinguish 15.8C from 16.0C (0.1C quantization)");

        // 78. #375-L1: SyncOutdoorRoomTemperatures updates UsesOutdoorTemperature rooms to live OutdoorTemp while leaving indoor rooms untouched.
        var outdoorRoom78 = (Room)RuntimeHelpers.GetUninitializedObject(typeof(Room));
        var od78 = (District)RuntimeHelpers.GetUninitializedObject(typeof(District));
        var ott78 = (RoomTempTracker)RuntimeHelpers.GetUninitializedObject(typeof(RoomTempTracker));
        typeof(RoomTempTracker).GetField("temperatureInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ott78, 13.0f);
        typeof(Room).GetField("tempTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(outdoorRoom78, ott78);
        typeof(Room).GetField("cachedCellCount", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(outdoorRoom78, 12);
        typeof(Room).GetField("cachedOpenRoofCount", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(outdoorRoom78, 12);
        typeof(Room).GetField("districts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(outdoorRoom78, new List<District> { od78 });
        typeof(District).GetField("regions", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(od78, new List<Region>());
        typeof(RegionGrid).GetField("allRooms", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(rg77, new List<Room> { room77, outdoorRoom78 });
        if (!ClientSyncApplier.SyncOutdoorRoomTemperatures(roomMap77, 10.7f) ||
            Math.Abs(outdoorRoom78.Temperature - 10.7f) > 0.01f ||
            Math.Abs(room77.Temperature - 16.0f) > 0.01f)
            throw new Exception($"#375-L1: SyncOutdoorRoomTemperatures must update outdoor room to 10.7C ({outdoorRoom78.Temperature}) and keep indoor room at 16.0C ({room77.Temperature})");
        if (ClientSyncApplier.SyncOutdoorRoomTemperatures(roomMap77, 10.7f))
            throw new Exception("#375-L1: SyncOutdoorRoomTemperatures must return false when already synced");

        // 79. #386-R3 & #386-R4: Pawn_TrainingTracker in ComputePawnTradeInventorySignature; HediffComp_TendDuration & HediffComp_Disappears in ComputeColonistHediffSignature.
        var trainDef79 = new TrainableDef { defName = "Haul79", shortHash = 7901 };
        DefDatabase<TrainableDef>.Add(trainDef79);
        try
        {
            var pawn79 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn79.thingIDNumber = 7901;
            var tr79 = (Pawn_TrainingTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_TrainingTracker));
            var wanted79 = new DefMap<TrainableDef, bool>();
            var steps79 = new DefMap<TrainableDef, int>();
            var learned79 = new DefMap<TrainableDef, bool>();
            typeof(Pawn_TrainingTracker).GetField("wantedTrainables", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tr79, wanted79);
            typeof(Pawn_TrainingTracker).GetField("steps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tr79, steps79);
            typeof(Pawn_TrainingTracker).GetField("learned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tr79, learned79);
            pawn79.training = tr79;
            ulong trSigA = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn79);
            steps79[trainDef79] = 3;
            ulong trSigB = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn79);
            learned79[trainDef79] = true;
            ulong trSigC = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn79);
            if (trSigA == trSigB || trSigB == trSigC)
                throw new Exception("#386-R3: ComputePawnTradeInventorySignature must react to Pawn_TrainingTracker steps & learned changes");
        }
        finally
        {
            typeof(DefDatabase<TrainableDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [trainDef79]);
        }

        var hPawn79 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var hTracker79 = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var hSet79 = (HediffSet)RuntimeHelpers.GetUninitializedObject(typeof(HediffSet));
        var hediff79 = (HediffWithComps)RuntimeHelpers.GetUninitializedObject(typeof(HediffWithComps));
        hediff79.def = new HediffDef { defName = "Plague79" };
        hediff79.Severity = 0.25f;
        var tdComp79 = (HediffComp_TendDuration)RuntimeHelpers.GetUninitializedObject(typeof(HediffComp_TendDuration));
        tdComp79.parent = hediff79;
        tdComp79.tendQuality = 0.4f;
        tdComp79.tendTicksLeft = 30000;
        var disComp79 = (HediffComp_Disappears)RuntimeHelpers.GetUninitializedObject(typeof(HediffComp_Disappears));
        disComp79.parent = hediff79;
        disComp79.ticksToDisappear = 20000;
        hediff79.comps = new List<HediffComp> { tdComp79, disComp79 };
        hSet79.hediffs = new List<Hediff> { hediff79 };
        hTracker79.hediffSet = hSet79;
        hPawn79.health = hTracker79;
        ulong hSig79A = HostSyncPublisher.ComputeColonistHediffSignature(hPawn79);
        tdComp79.tendQuality = 0.9f;
        ulong hSig79B = HostSyncPublisher.ComputeColonistHediffSignature(hPawn79);
        disComp79.ticksToDisappear = 5000;
        ulong hSig79C = HostSyncPublisher.ComputeColonistHediffSignature(hPawn79);
        if (hSig79A == hSig79B || hSig79B == hSig79C)
            throw new Exception("#386-R4: ComputeColonistHediffSignature must react to HediffComp_TendDuration.tendQuality and HediffComp_Disappears.ticksToDisappear");

        // 80. #386-R5: MapSubstateKind.HistoryStats wire round-trip, ComputeHistoryStatsSignature, and HistoryStatsSyncProxy preserving local Archive.
        var histWire80 = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(1234L, -1, MapSubstateKind.HistoryStats, "<RimCoopSave/>"));
        if (!SyncWireCodec.TryDecodeMapSubstateScribe(histWire80, out var histDec80) || histDec80 == null || histDec80.Kind != MapSubstateKind.HistoryStats)
            throw new Exception("#386-R5: MapSubstateKind.HistoryStats wire round-trip failed");
        var stats80A = new StatsRecord { numRaidsEnemy = 2, colonistsKilled = 0 };
        ulong hsSigA = HostSyncPublisher.ComputeHistoryStatsSignature(null, stats80A);
        stats80A.numRaidsEnemy = 3;
        ulong hsSigB = HostSyncPublisher.ComputeHistoryStatsSignature(null, stats80A);
        if (hsSigA == hsSigB)
            throw new Exception("#386-R5: ComputeHistoryStatsSignature must react to StatsRecord changes");

        var histEventDef80 = new HistoryEventDef { defName = "TestHistEv80", shortHash = 8001 };
        DefDatabase<HistoryEventDef>.Add(histEventDef80);
        var prevGame80 = Current.Game;
        var tempGame80 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame80, new List<Map>());
        var world80 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        world80.worldObjects = new RimWorld.Planet.WorldObjectsHolder();
        tempGame80.World = world80;
        Current.Game = tempGame80;
        try
        {
            var srcHist80 = (History)RuntimeHelpers.GetUninitializedObject(typeof(History));
            srcHist80.archive = new Archive();
            srcHist80.historyEventsManager = new HistoryEventsManager();
            srcHist80.mechanitorEverDied = true;
            typeof(History).GetField("autoRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(srcHist80, new List<HistoryAutoRecorderGroup>());
            var srcSw80 = (StoryWatcher)RuntimeHelpers.GetUninitializedObject(typeof(StoryWatcher));
            srcSw80.statsRecord = new StatsRecord { numRaidsEnemy = 7, colonistsKilled = 1 };

            var dstHist80 = (History)RuntimeHelpers.GetUninitializedObject(typeof(History));
            var localArchive80 = new Archive();
            dstHist80.archive = localArchive80;
            dstHist80.historyEventsManager = new HistoryEventsManager();
            typeof(History).GetField("autoRecorderGroups", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(dstHist80, new List<HistoryAutoRecorderGroup>());
            var dstSw80 = (StoryWatcher)RuntimeHelpers.GetUninitializedObject(typeof(StoryWatcher));
            dstSw80.statsRecord = new StatsRecord { numRaidsEnemy = 1, colonistsKilled = 0 };

            if (!ThingScribeSerializer.TrySerializeExposable(new ThingScribeSerializer.HistoryStatsSyncProxy(srcHist80, srcSw80), out string histXml80) ||
                !ThingScribeSerializer.TryRefreshExposableInPlace(new ThingScribeSerializer.HistoryStatsSyncProxy(dstHist80, dstSw80), histXml80, null) ||
                !dstHist80.mechanitorEverDied ||
                dstSw80.statsRecord.numRaidsEnemy != 7 ||
                dstSw80.statsRecord.colonistsKilled != 1 ||
                !ReferenceEquals(dstHist80.archive, localArchive80))
            {
                throw new Exception("#386-R5: HistoryStatsSyncProxy must sync History & StatsRecord in place while preserving Client local Archive");
            }
        }
        finally
        {
            Current.Game = prevGame80;
            typeof(DefDatabase<HistoryEventDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [histEventDef80]);
        }

        // 81. #386-R6: GameComponent_PawnDuplicator, OrbitalScannerWorldComponent, and TilePollutionComp are syncable; RecalculateGoodwillSituationsSafe is null-safe.
        if (!ThingScribeSerializer.IsSyncableComponentType(typeof(GameComponent_PawnDuplicator)) ||
            !ThingScribeSerializer.IsSyncableComponentType(typeof(RimWorld.Planet.OrbitalScannerWorldComponent)) ||
            !ThingScribeSerializer.IsSyncableComponentType(typeof(RimWorld.Planet.TilePollutionComp)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(GameComponent_PawnDuplicator), typeof(GameComponent)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(RimWorld.Planet.OrbitalScannerWorldComponent), typeof(RimWorld.Planet.WorldComponent)) ||
            !HostSyncPublisher.IsStatefulModComponentType(typeof(RimWorld.Planet.TilePollutionComp), typeof(RimWorld.Planet.WorldComponent)))
            throw new Exception("#386-R6: PawnDuplicator, OrbitalScannerWorldComponent, and TilePollutionComp must be syncable");
        ClientSyncApplier.RecalculateGoodwillSituationsSafe();

        // 82. #386-U1 & #386-U2: IsLiveRitualParticipant allows Downed when allowDowned==true; UniversalRitualPayload packs/unpacks obligationId & forcedRoles backward-compatibly; ResolveRitualObligation picks exact ID and respects explicit null (-1).
        var prevGame82 = Current.Game;
        var tempGame82 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame82, new List<Map> { zMap });
        Current.Game = tempGame82;
        try
        {
            var mother82 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            mother82.thingIDNumber = 8201;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mother82, (sbyte)0);
            var mh82 = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
            typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mh82, PawnHealthState.Down);
            mother82.health = mh82;
            if (RitualAndLaunchSync.IsLiveRitualParticipant(mother82, zMap, allowDowned: false) ||
                !RitualAndLaunchSync.IsLiveRitualParticipant(mother82, zMap, allowDowned: true))
                throw new Exception("#386-U1: IsLiveRitualParticipant must allow Downed pawns iff allowDowned is true");

            var obA82 = (RitualObligation)RuntimeHelpers.GetUninitializedObject(typeof(RitualObligation));
            obA82.ID = 101;
            var obB82 = (RitualObligation)RuntimeHelpers.GetUninitializedObject(typeof(RitualObligation));
            obB82.ID = 202;
            var ritual82 = (Precept_Ritual)RuntimeHelpers.GetUninitializedObject(typeof(Precept_Ritual));
            ritual82.activeObligations = new List<RitualObligation> { obA82, obB82 };
            if (!ReferenceEquals(RitualAndLaunchSync.ResolveRitualObligation(ritual82, 202), obB82) ||
                RitualAndLaunchSync.ResolveRitualObligation(ritual82, -1) != null ||
                !ReferenceEquals(RitualAndLaunchSync.ResolveRitualObligation(ritual82, -2), obA82))
                throw new Exception("#386-U2: ResolveRitualObligation must resolve exact ID, null for -1, and FirstOrDefault for legacy -2");

            if (!UniversalRitualPayload.TryUnpackRitual("-1,4,5,8201|mother:8201|8202||202|mother:8201", zMap,
                    out _, out int org82, out var rMap82, out _, out _, out int obId82, out var forced82) ||
                org82 != 8201 || obId82 != 202 || !forced82.TryGetValue("mother", out int forcedMother82) || forcedMother82 != 8201 ||
                !rMap82.TryGetValue("mother", out var mIds82) || mIds82.Count != 1)
                throw new Exception("#386-U1/#386-U2: TryUnpackRitual must round-trip obligationId and forcedRoles");

            if (!UniversalRitualPayload.TryUnpackRitual("-1,4,5,8201|mother:8201||", zMap,
                    out _, out _, out _, out _, out _, out int legacyOb82, out var legacyForced82) ||
                legacyOb82 != -2 || legacyForced82.Count != 0)
                throw new Exception("#386-U2: Legacy 4-part ritual payload must unpack with obligationId == -2 and empty forcedRoles");
        }
        finally
        {
            Current.Game = prevGame82;
        }

        // 83. #386-L1: ComputePawnTradeInventorySignature reacts to adult Pawn_AgeTracker biological age day increment & BirthAbsTicks changes.
        var pawn83 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        var age83 = (Pawn_AgeTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_AgeTracker));
        var ageBioField83 = typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var birthAbsField83 = typeof(Pawn_AgeTracker).GetField("birthAbsTicksInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ageBioField83.SetValue(age83, 35L * 60000L + 1000L);
        birthAbsField83.SetValue(age83, 100000L);
        pawn83.ageTracker = age83;
        ulong ageSig83A = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn83);
        ageBioField83.SetValue(age83, 36L * 60000L + 1000L);
        ulong ageSig83B = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn83);
        birthAbsField83.SetValue(age83, 200000L);
        ulong ageSig83C = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn83);
        if (ageSig83A == ageSig83B || ageSig83B == ageSig83C)
            throw new Exception("#386-L1: ComputePawnTradeInventorySignature must react to adult biological age day and BirthAbsTicks changes");

        // 84. #398-L1: StorageSettings_Changed_Postfix and ResolveStorageSettingsOwner must not touch Find.Selector/Find.MapUI during ProgramState.Entry / null Game.
        var prevProg84 = Current.ProgramState;
        var prevGame84 = Current.Game;
        Current.ProgramState = ProgramState.Entry;
        Current.Game = null;
        try
        {
            var orphanSettings84 = (StorageSettings)RuntimeHelpers.GetUninitializedObject(typeof(StorageSettings));
            if (ColonyStateSync.ResolveStorageSettingsOwner(orphanSettings84) != null)
                throw new Exception("#398-L1: ResolveStorageSettingsOwner must return null cleanly during ProgramState.Entry");
            ColonyStateSync.StorageSettings_Changed_Postfix(orphanSettings84);
        }
        finally
        {
            Current.ProgramState = prevProg84;
            Current.Game = prevGame84;
        }

        // 85. #409-U1 & #409-U2: ShipCountdown.CancelCountdown CallGuard/ClientIntercept & MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient.
        if (MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: false, isCurrentGameMirror: false,
                isMirrorWorldLoading: false, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: false, hasQueuedSnapshot: false, programState: ProgramState.Entry))
            throw new Exception("#409-U2: Connecting from Main Menu before first mirror load must NOT be torn down");
        if (MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: true, isCurrentGameMirror: false,
                isMirrorWorldLoading: true, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: false, hasQueuedSnapshot: false, programState: ProgramState.Entry) ||
            MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: true, isCurrentGameMirror: true,
                isMirrorWorldLoading: false, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: true, hasQueuedSnapshot: false, programState: ProgramState.Playing) ||
            MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: true, isCurrentGameMirror: true,
                isMirrorWorldLoading: false, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: false, hasQueuedSnapshot: false, programState: ProgramState.Playing))
            throw new Exception("#409-U2: Active mirror play or resync/loading transitions must NOT be torn down");
        if (!MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: true, isCurrentGameMirror: false,
                isMirrorWorldLoading: false, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: false, hasQueuedSnapshot: false, programState: ProgramState.Entry))
            throw new Exception("#409-U2: Client exiting mirror game to Main Menu must trigger teardown");
        if (!MirrorWorldBootstrap.ShouldStopAbandonedMirrorClient(
                isMirrorClient: true, hasActiveMirrorBinding: true, isCurrentGameMirror: false,
                isMirrorWorldLoading: false, anyLongEventNowOrWaiting: false,
                isReceivingSnapshot: false, hasQueuedSnapshot: false, programState: ProgramState.Playing))
            throw new Exception("#409-U2: Client loading a non-mirror Playing game must trigger teardown");

        var cancelCountdownMethod85 = typeof(ShipCountdown).GetMethod(nameof(ShipCountdown.CancelCountdown), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)!;
        var uarRegByMethod85 = (System.Collections.IDictionary)typeof(UniversalActionRelay).GetField("RegistryByMethod", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        bool hadCancelReg85 = uarRegByMethod85.Contains(cancelCountdownMethod85);
        if (!hadCancelReg85)
        {
            UniversalActionRelay.Register(
                cancelCountdownMethod85,
                RelayMode.HostAndBroadcast,
                callGuard: (_, _) => ShipCountdown.CountingDown);
            UniversalActionRelay.RegisterClientIntercept(cancelCountdownMethod85, (_, _, _) => false);
        }
        var cancelEntry85 = uarRegByMethod85[cancelCountdownMethod85]!;
        var cg85 = (Func<object?, object?[]?, bool>?)cancelEntry85.GetType().GetField("CallGuard")!.GetValue(cancelEntry85);
        var ci85 = (Func<object?, object?[]?, Action, bool>?)cancelEntry85.GetType().GetField("ClientIntercept")!.GetValue(cancelEntry85);
        if (cg85 == null || cg85(null, null) != ShipCountdown.CountingDown || ci85 == null || ci85(null, null, () => { }))
            throw new Exception("#409-U1: ShipCountdown.CancelCountdown must guard on CountingDown and intercept/drop on Mirror Client");

        // 86. #409-U3: TryExtractGravshipLaunchDialogContext extracts pilotPawn and consoleThing from Dialog_BeginGravshipLaunch.
        var gravDlg86 = (Dialog_BeginGravshipLaunch)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_BeginGravshipLaunch));
        var console86 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        console86.thingIDNumber = 8601;
        var pilot86 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pilot86.thingIDNumber = 8602;
        var assign86 = (RitualRoleAssignments)RuntimeHelpers.GetUninitializedObject(typeof(RitualRoleAssignments));
        typeof(RitualRoleAssignments).GetField("selectedPawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(assign86, pilot86);
        typeof(Dialog_BeginRitual).GetField("target", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gravDlg86, new TargetInfo(console86));
        typeof(Dialog_BeginRitual).GetField("assignments", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gravDlg86, assign86);
        if (!ColonyStateSync.TryExtractGravshipLaunchDialogContext(gravDlg86, out var outPilot86, out var outConsole86) ||
            !ReferenceEquals(outPilot86, pilot86) || !ReferenceEquals(outConsole86, console86))
            throw new Exception("#409-U3: TryExtractGravshipLaunchDialogContext must resolve pilotPawn from assignments.selectedPawn and consoleThing from target.Thing");

        // 87. #409-R1: StepWeatherAndConditionOverlays ticks curWeather, lastWeather (when transitioning), map + world GameCondition overlays, and deduplicates shared SkyOverlays.
        var sharedOv87 = new TestCountingSkyOverlay87();
        var lastOv87 = new TestCountingSkyOverlay87();
        var worldCondOv87 = new TestCountingSkyOverlay87();
        var curWeather87 = new WeatherDef { defName = "CurWeather87", workerClass = typeof(WeatherWorker), overlayClasses = new List<Type>() };
        var curWorker87 = curWeather87.Worker;
        curWorker87.overlays.Add(sharedOv87);
        var lastWeather87 = new WeatherDef { defName = "LastWeather87", workerClass = typeof(WeatherWorker), overlayClasses = new List<Type>() };
        var lastWorker87 = lastWeather87.Worker;
        lastWorker87.overlays.Add(sharedOv87);
        lastWorker87.overlays.Add(lastOv87);

        var map87 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var wm87 = (WeatherManager)RuntimeHelpers.GetUninitializedObject(typeof(WeatherManager));
        wm87.curWeather = curWeather87;
        wm87.lastWeather = lastWeather87;
        wm87.curWeatherAge = 1500; // TransitionLerpFactor = 0.5f (< 1f)
        map87.weatherManager = wm87;

        var worldGcm87 = (GameConditionManager)RuntimeHelpers.GetUninitializedObject(typeof(GameConditionManager));
        typeof(GameConditionManager).GetField("activeConditions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(worldGcm87, new List<GameCondition> { new TestOverlayGameCondition87(new List<SkyOverlay> { sharedOv87, worldCondOv87 }) });
        var mapGcm87 = (GameConditionManager)RuntimeHelpers.GetUninitializedObject(typeof(GameConditionManager));
        typeof(GameConditionManager).GetField("activeConditions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mapGcm87, new List<GameCondition> { new TestOverlayGameCondition87(new List<SkyOverlay> { sharedOv87 }) });
        var prevGame87 = Current.Game;
        var tempGame87 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var tempWorld87 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        tempWorld87.gameConditionManager = worldGcm87;
        typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tempGame87, tempWorld87);
        Current.Game = tempGame87;
        try
        {
            mapGcm87.ownerMap = map87;
            map87.gameConditionManager = mapGcm87;

            float expectedCurLerp87 = wm87.TransitionLerpFactor;
            ClientVisualTicker.StepWeatherAndConditionOverlays(map87);
            if (expectedCurLerp87 <= 0f || expectedCurLerp87 >= 1f ||
                sharedOv87.TickCount != 1 || Math.Abs(sharedOv87.LastLerp - expectedCurLerp87) > 0.001f ||
                lastOv87.TickCount != 1 || Math.Abs(lastOv87.LastLerp - (1f - expectedCurLerp87)) > 0.001f ||
                worldCondOv87.TickCount != 1 || Math.Abs(worldCondOv87.LastLerp - 1f) > 0.001f)
                throw new Exception($"#409-R1: StepWeatherAndConditionOverlays must deduplicate and tick cur/last weather & map+world condition overlays (shared={sharedOv87.TickCount}, last={lastOv87.TickCount}, world={worldCondOv87.TickCount})");
        }
        finally
        {
            Current.Game = prevGame87;
        }

        // 88. #409-R2: Verify WorldComponent_GravshipController reflection targets (landingMarker/landingMap/moveDesignator/cutsceneInProgress), CanCaptureHostWorldForCutsceneState, and headless safety when !PlayDataLoader.Loaded.
        var gcLandingMarkerField88 = typeof(WorldComponent_GravshipController).GetField("landingMarker", BindingFlags.Instance | BindingFlags.NonPublic);
        var gcLandingMapField88 = typeof(WorldComponent_GravshipController).GetField("landingMap", BindingFlags.Instance | BindingFlags.Public);
        var gcMoveDesField88 = typeof(WorldComponent_GravshipController).GetField("moveDesignator", BindingFlags.Instance | BindingFlags.NonPublic);
        var cutsceneField88 = typeof(WorldComponent_GravshipController).GetField("cutsceneInProgress", BindingFlags.Static | BindingFlags.NonPublic);
        if (gcLandingMarkerField88?.FieldType != typeof(GravshipLandingMarker) ||
            gcLandingMapField88?.FieldType != typeof(Map) ||
            gcMoveDesField88?.FieldType != typeof(Designator_MoveGravship) ||
            cutsceneField88?.FieldType != typeof(bool) ||
            MirrorWorldBootstrap.CanCaptureHostWorldForCutsceneState(true) ||
            !MirrorWorldBootstrap.CanCaptureHostWorldForCutsceneState(false))
            throw new Exception("#409-R2: WorldComponent_GravshipController fields must match and CutsceneInProgress must gate host snapshot capture");
        MirrorWorldBootstrap.ResetGravshipCutsceneState();
        ClientSyncApplier.ClearGravshipLandingConfirmationIfMatching(null);

        // 89. #409-R3: RefreshHoldingPlatformVisualsAndHarvesters primes/clears chains per Occupied and re-subscribes initialized harvester OnContentsChanged without duplicates.
        var platform89 = (Building_HoldingPlatform)RuntimeHelpers.GetUninitializedObject(typeof(Building_HoldingPlatform));
        platform89.innerContainer = new ThingOwner<Thing>(platform89);
        var attachComp89 = (CompAttachPoints)RuntimeHelpers.GetUninitializedObject(typeof(CompAttachPoints));
        attachComp89.parent = platform89;
        var bioHarv89 = (Building_BioferriteHarvester)RuntimeHelpers.GetUninitializedObject(typeof(Building_BioferriteHarvester));
        typeof(Building_BioferriteHarvester).GetField("initalized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bioHarv89, true);
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(platform89, new List<ThingComp> { attachComp89 });
        var heldEntity89 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        heldEntity89.thingIDNumber = 8901;
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(platform89.innerContainer)!).Add(heldEntity89);

        ThingScribeSerializer.RefreshHoldingPlatformVisualsAndHarvesters(platform89, new Thing[] { bioHarv89 });
        ThingScribeSerializer.RefreshHoldingPlatformVisualsAndHarvesters(platform89, new Thing[] { bioHarv89 }); // idempotent, no duplicate delegates
        var chainsAfterOcc89 = ThingScribeSerializer.BuildingHoldingPlatformChainsField!.GetValue(platform89);
        var onChanged89 = (Delegate?)typeof(ThingOwner).GetField("OnContentsChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(platform89.innerContainer);
        if (chainsAfterOcc89 == null || onChanged89 == null || onChanged89.GetInvocationList().Length != 1)
            throw new Exception("#409-R3: Occupied Building_HoldingPlatform refresh must prime chains and subscribe linked harvester OnContentsChanged once");
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(platform89.innerContainer)!).Clear();
        ThingScribeSerializer.RefreshHoldingPlatformVisualsAndHarvesters(platform89, new Thing[] { bioHarv89 });
        if (ThingScribeSerializer.BuildingHoldingPlatformChainsField!.GetValue(platform89) != null)
            throw new Exception("#409-R3: Unoccupied Building_HoldingPlatform refresh must clear chains to null");

        // 90. #409-R4: ComputeCoreVisualSignature reacts to all 10 DLC stateful building/comp types + GrowthVat graphic caches clear cleanly.
        var autoTable90 = (Building_MechGestator)RuntimeHelpers.GetUninitializedObject(typeof(Building_MechGestator));
        var mechBill90 = (Bill_ProductionMech)RuntimeHelpers.GetUninitializedObject(typeof(Bill_ProductionMech));
        typeof(Bill_Autonomous).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mechBill90, FormingState.Forming);
        mechBill90.formingTicks = 1200f;
        typeof(Building_WorkTableAutonomous).GetField("activeBill", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(autoTable90, mechBill90);
        ulong gSigA = HostSyncPublisher.ComputeCoreVisualSignature(autoTable90);
        mechBill90.formingTicks = 600f;
        ulong gSigB = HostSyncPublisher.ComputeCoreVisualSignature(autoTable90);
        typeof(Bill_Mech).GetField("gestationCycles", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mechBill90, 2);
        ulong gSigC = HostSyncPublisher.ComputeCoreVisualSignature(autoTable90);
        if (gSigA == gSigB || gSigB == gSigC)
            throw new Exception("#409-R4: Building_MechGestator formingTicks & GestationCyclesCompleted must alter ComputeCoreVisualSignature");

        // Building_MechCharger & CompBiosculpterPod have static SolidColorMaterials (.cctor requires Waylith shaders): verify exact cached FieldInfos exist.
        if (typeof(Building_MechCharger).GetField("currentlyChargingMech", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(Pawn) ||
            typeof(Building_MechCharger).GetField("wasteProduced", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(float) ||
            typeof(Building_MechCharger).GetField("wireExtensionTicks", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int) ||
            typeof(CompBiosculpterPod).GetField("biotunedTo", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(Pawn) ||
            typeof(CompBiosculpterPod).GetField("liquifiedNutrition", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(float) ||
            typeof(CompBiosculpterPod).GetField("autoAgeReversal", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool))
            throw new Exception("#409-R4: Building_MechCharger and CompBiosculpterPod private FieldInfos must match RimWorld 1.7 layout");

        var geneEx90 = (Building_GeneExtractor)RuntimeHelpers.GetUninitializedObject(typeof(Building_GeneExtractor));
        ulong geSigA = HostSyncPublisher.ComputeCoreVisualSignature(geneEx90);
        typeof(Building_GeneExtractor).GetField("ticksRemaining", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(geneEx90, 5000);
        ulong geSigB = HostSyncPublisher.ComputeCoreVisualSignature(geneEx90);
        if (geSigA == geSigB)
            throw new Exception("#409-R4: Building_GeneExtractor ticksRemaining must alter ComputeCoreVisualSignature");

        var scanner90 = (Building_SubcoreScanner)RuntimeHelpers.GetUninitializedObject(typeof(Building_SubcoreScanner));
        typeof(Building_Enterable).GetField("innerContainer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(scanner90, new ThingOwner<Thing>(scanner90));
        ulong scSigA = HostSyncPublisher.ComputeCoreVisualSignature(scanner90);
        typeof(Building_SubcoreScanner).GetField("fabricationTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(scanner90, 2500);
        ulong scSigB = HostSyncPublisher.ComputeCoreVisualSignature(scanner90);
        if (scSigA == scSigB)
            throw new Exception("#409-R4: Building_SubcoreScanner fabricationTicksLeft must alter ComputeCoreVisualSignature");

        var vat90 = (Building_GrowthVat)RuntimeHelpers.GetUninitializedObject(typeof(Building_GrowthVat));
        typeof(Building_Enterable).GetField("innerContainer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(vat90, new ThingOwner<Thing>(vat90));
        ulong vatSigA = HostSyncPublisher.ComputeCoreVisualSignature(vat90);
        typeof(Building_GrowthVat).GetField("embryoStarvation", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vat90, 0.35f);
        ulong vatSigB = HostSyncPublisher.ComputeCoreVisualSignature(vat90);
        if (vatSigA == vatSigB)
            throw new Exception("#409-R4: Building_GrowthVat embryoStarvation must alter ComputeCoreVisualSignature");

        var bioHarv90 = (Building_BioferriteHarvester)RuntimeHelpers.GetUninitializedObject(typeof(Building_BioferriteHarvester));
        ulong bhSigA = HostSyncPublisher.ComputeCoreVisualSignature(bioHarv90);
        bioHarv90.containedBioferrite = 12.5f;
        ulong bhSigB = HostSyncPublisher.ComputeCoreVisualSignature(bioHarv90);
        bioHarv90.unloadingEnabled = true;
        ulong bhSigC = HostSyncPublisher.ComputeCoreVisualSignature(bioHarv90);
        if (bhSigA == bhSigB || bhSigB == bhSigC)
            throw new Exception("#409-R4: Building_BioferriteHarvester containedBioferrite & unloadingEnabled must alter ComputeCoreVisualSignature");

        var compHolder90 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var atomizer90 = (CompAtomizer)RuntimeHelpers.GetUninitializedObject(typeof(CompAtomizer));
        atomizer90.parent = compHolder90;
        var super90 = (CompNeuralSupercharger)RuntimeHelpers.GetUninitializedObject(typeof(CompNeuralSupercharger));
        super90.parent = compHolder90;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(compHolder90, new List<ThingComp> { atomizer90, super90 });
        ulong cmpSigA = HostSyncPublisher.ComputeCoreVisualSignature(compHolder90);
        typeof(CompAtomizer).GetField("autoLoad", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(atomizer90, true);
        ulong cmpSigB = HostSyncPublisher.ComputeCoreVisualSignature(compHolder90);
        super90.allowGuests = true;
        ulong cmpSigC = HostSyncPublisher.ComputeCoreVisualSignature(compHolder90);
        typeof(CompRechargeable).GetField("ticksUntilCharged", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(super90, 5000);
        ulong cmpSigD = HostSyncPublisher.ComputeCoreVisualSignature(compHolder90);
        if (cmpSigA == cmpSigB || cmpSigB == cmpSigC || cmpSigC == cmpSigD)
            throw new Exception("#409-R4: CompAtomizer, CompRechargeable, and CompNeuralSupercharger fields must alter ComputeCoreVisualSignature");

        var gravEng90 = (Building_GravEngine)RuntimeHelpers.GetUninitializedObject(typeof(Building_GravEngine));
        ulong geEngSigA = HostSyncPublisher.ComputeCoreVisualSignature(gravEng90);
        gravEng90.cooldownCompleteTick = 90000;
        ulong geEngSigB = HostSyncPublisher.ComputeCoreVisualSignature(gravEng90);
        typeof(Building_GravEngine).GetField("gravshipName", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gravEng90, "Aurora");
        ulong geEngSigC = HostSyncPublisher.ComputeCoreVisualSignature(gravEng90);
        if (geEngSigA == geEngSigB || geEngSigB == geEngSigC)
            throw new Exception("#409-R4: Building_GravEngine cooldownCompleteTick & gravshipName must alter ComputeCoreVisualSignature");

        // 91. #409-R5: CompMechCarrier is included in ThingScribeSerializer.IsSyncablePawnInspectComp.
        var mechCarrier91 = (CompMechCarrier)RuntimeHelpers.GetUninitializedObject(typeof(CompMechCarrier));
        if (!ThingScribeSerializer.IsSyncablePawnInspectComp(mechCarrier91))
            throw new Exception("#409-R5: CompMechCarrier must be included in IsSyncablePawnInspectComp");

        // 92. #409-R6: MirrorSyncRuntime.ResetAll clears MapSoundThrottle; CommandSessionBridge.ResetSession clears UniversalWindowSideEffectRelay & UniversalIntentPatches transient state.
        if (!MirrorSyncPatches.ShouldPublishMapSound("TestSound92", 1, 2, 1000L) ||
            MirrorSyncPatches.ShouldPublishMapSound("TestSound92", 1, 2, 1010L))
            throw new Exception("#409-R6: MapSoundThrottle baseline failed");
        MirrorSyncRuntime.ResetAll();
        if (!MirrorSyncPatches.ShouldPublishMapSound("TestSound92", 1, 2, 1010L))
            throw new Exception("#409-R6: MirrorSyncRuntime.ResetAll must clear MapSoundThrottle");
        MirrorSyncPatches.ClearMapSoundThrottle();

        var activeModWinField92 = typeof(UniversalWindowSideEffectRelay).GetField("_activeModWindow", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dropDepthField92 = typeof(UniversalWindowSideEffectRelay).GetField("_inDropPodCaptureDepth", BindingFlags.Static | BindingFlags.NonPublic)!;
        activeModWinField92.SetValue(null, new TestModOwnerWindow());
        dropDepthField92.SetValue(null, 2);
        CommandSessionBridge.ResetSession();
        if (activeModWinField92.GetValue(null) != null || (int)dropDepthField92.GetValue(null)! != 0)
            throw new Exception("#409-R6: CommandSessionBridge.ResetSession must invoke full UniversalWindowSideEffectRelay.ResetSessionTracking()");

        // 93. #409-L1: ComputePawnTradeInventorySignature reacts to mindState lastRotStinkTick / lastTakeRecreationalDrugTick / lastHumanMeatIngestedTick; TryRefreshPawnAllegianceInPlace applies them from mindState XML.
        var pawn93 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn93.def = new ThingDef { defName = "Human93", race = new RaceProperties() };
        pawn93.thingIDNumber = 9301;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn93, (sbyte)-1);
        pawn93.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms93 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms93.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        ms93.lastRotStinkTick = -99999;
        ms93.lastTakeRecreationalDrugTick = -60000;
        ms93.lastHumanMeatIngestedTick = -99999;
        pawn93.mindState = ms93;
        ulong msSigA = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn93);
        ms93.lastRotStinkTick = 12000;
        ulong msSigB = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn93);
        ms93.lastTakeRecreationalDrugTick = 20000;
        ulong msSigC = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn93);
        ms93.lastHumanMeatIngestedTick = 30000;
        ulong msSigD = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn93);
        if (msSigA == msSigB || msSigB == msSigC || msSigC == msSigD)
            throw new Exception("#409-L1: ComputePawnTradeInventorySignature must react to lastRotStinkTick, lastTakeRecreationalDrugTick, and lastHumanMeatIngestedTick");

        ms93.lastRotStinkTick = -99999;
        ms93.lastTakeRecreationalDrugTick = -60000;
        ms93.lastHumanMeatIngestedTick = -99999;
        string msXml93 = "<RimCoopSave><thing Class=\"Pawn\"><mindState><wantsToTradeWithColony>True</wantsToTradeWithColony><lastRotStinkTick>15400</lastRotStinkTick><lastTakeRecreationalDrugTick>22500</lastTakeRecreationalDrugTick><lastHumanMeatIngestedTick>31000</lastHumanMeatIngestedTick></mindState></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(pawn93, msXml93, null) ||
            !ms93.wantsToTradeWithColony ||
            ms93.lastRotStinkTick != 15400 ||
            ms93.lastTakeRecreationalDrugTick != 22500 ||
            ms93.lastHumanMeatIngestedTick != 31000)
            throw new Exception($"#409-L1: TryRefreshPawnAllegianceInPlace must refresh mindState ticks (got rot={ms93.lastRotStinkTick}, drug={ms93.lastTakeRecreationalDrugTick}, human={ms93.lastHumanMeatIngestedTick})");

        // 94. #422-R1 & #422-R2: Wind/Water/Solar/Electroharvester & CompSchedule reflection targets + Electroharvester PowerOutput signature.
        if (ClientVisualTicker.WindPlantSpinPositionField?.FieldType != typeof(float) ||
            ClientVisualTicker.WaterPlantSpinPositionField?.FieldType != typeof(float) ||
            ClientVisualTicker.WaterPlantSpinRateField?.FieldType != typeof(float) ||
            typeof(CompPowerPlantWind).GetField("windPathBlockedCells", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(List<IntVec3>) ||
            typeof(CompPowerPlantWind).GetMethod("RecalculateBlockages", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null ||
            typeof(CompSchedule).GetMethod(nameof(CompSchedule.RecalculateAllowed), BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null) == null)
            throw new Exception("#422-R1/#422-R2: PowerPlantWind/Water & CompSchedule reflection targets must match RimWorld 1.7 layout");

        var electroBldg94 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var electroComp94 = (CompPowerPlantElectroharvester)RuntimeHelpers.GetUninitializedObject(typeof(CompPowerPlantElectroharvester));
        electroComp94.parent = electroBldg94;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(electroBldg94, new List<ThingComp> { electroComp94 });
        electroComp94.powerOutputInt = 100f;
        ulong epSigA = HostSyncPublisher.ComputeCoreVisualSignature(electroBldg94);
        electroComp94.powerOutputInt = 400f;
        ulong epSigB = HostSyncPublisher.ComputeCoreVisualSignature(electroBldg94);
        if (epSigA == epSigB)
            throw new Exception("#422-R1: CompPowerPlantElectroharvester PowerOutput must alter ComputeCoreVisualSignature");

        // 95. #422-R3: Building_TurretGun private FieldInfos & TurretTopTick exist cleanly.
        if (typeof(Building_TurretGun).GetField("burstCooldownTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int) ||
            typeof(Building_TurretGun).GetField("burstWarmupTicksLeft", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int) ||
            typeof(Building_TurretGun).GetField("holdFire", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(Building_TurretGun).GetField("burstActivated", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(TurretTop).GetMethod(nameof(TurretTop.TurretTopTick), BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null) == null)
            throw new Exception("#422-R3: Building_TurretGun and TurretTop reflection targets must match RimWorld 1.7 layout");

        // 96. #422-R4: CompExplosive (wickStarted/wickTicksLeft) & Building_Trap (autoRearm) alter ComputeCoreVisualSignature; CompExplosive non-Building is IsCoreVisualScanCandidate.
        var bomb96 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        bomb96.def = new ThingDef { defName = "Shell96", category = ThingCategory.Item, thingClass = typeof(ThingWithComps), selectable = true, useHitPoints = false };
        bomb96.thingIDNumber = 9601;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bomb96, (sbyte)0);
        var exp96 = (CompExplosive)RuntimeHelpers.GetUninitializedObject(typeof(CompExplosive));
        exp96.parent = bomb96;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(bomb96, new List<ThingComp> { exp96 });
        var prevGame96 = Current.Game;
        var tempGame96 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame96, new List<Map> { zMap });
        Current.Game = tempGame96;
        try
        {
            if (!HostSyncPublisher.IsCoreVisualScanCandidate(bomb96))
                throw new Exception("#422-R4: Spawned ThingWithComps with CompExplosive must be an IsCoreVisualScanCandidate");
        }
        finally
        {
            Current.Game = prevGame96;
        }
        ulong expSigA = HostSyncPublisher.ComputeCoreVisualSignature(bomb96);
        exp96.wickStarted = true;
        exp96.wickTicksLeft = 180;
        ulong expSigB = HostSyncPublisher.ComputeCoreVisualSignature(bomb96);
        exp96.wickTicksLeft = 60;
        ulong expSigC = HostSyncPublisher.ComputeCoreVisualSignature(bomb96);
        if (expSigA == expSigB || expSigB == expSigC)
            throw new Exception("#422-R4: CompExplosive wickStarted & wickTicksLeft must alter ComputeCoreVisualSignature");

        var trap96 = (Building_TrapDamager)RuntimeHelpers.GetUninitializedObject(typeof(Building_TrapDamager));
        ulong trapSigA = HostSyncPublisher.ComputeCoreVisualSignature(trap96);
        typeof(Building_Trap).GetField("autoRearm", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(trap96, true);
        ulong trapSigB = HostSyncPublisher.ComputeCoreVisualSignature(trap96);
        if (trapSigA == trapSigB)
            throw new Exception("#422-R4: Building_Trap autoRearm must alter ComputeCoreVisualSignature");

        // 97. #422-R5: Building_MultiTileDoor.tmpStuckOpen FieldInfo is cached and bool-typed.
        if (ClientVisualTicker.MultiTileDoorTmpStuckOpenField?.FieldType != typeof(bool))
            throw new Exception("#422-R5: MultiTileDoorTmpStuckOpenField must bind to Building_MultiTileDoor.tmpStuckOpen");

        // 98. #422-U1: Page_SelectStorytellerInGame is blocked by IsUnsafeMirrorEditorWindowType while Dialog_Options stays allowed.
        if (!UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(Page_SelectStorytellerInGame)) ||
            UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(Dialog_Options)))
            throw new Exception("#422-U1: Page_SelectStorytellerInGame must be classified unsafe on Mirror Client while Dialog_Options remains allowed");

        // 99. #422-U2: Dialog_ChooseNewWanderers proxy builds 3 options and TryOpenPeerScopedChooseNewWanderersOnHost rejects invalid args cleanly.
        WorldEventSync.BuildDialogChooseNewWanderersProxy(out _, out _, out var wandererOpts99);
        if (wandererOpts99 == null || wandererOpts99.Count != 3 ||
            WorldEventSync.TryOpenPeerScopedChooseNewWanderersOnHost(null, 5))
            throw new Exception("#422-U2: Dialog_ChooseNewWanderers proxy must provide Confirm/Randomize/Cancel and reject null dialog cleanly");

        // 100. #422-U3: Spectator client-side rollback reverts studyEnabled, trainingFlags, awaitingExecution, and slider header toggle without emitting.
        int spectatorEmits100 = 0;
        var prevEmitOverride100 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) => spectatorEmits100++;
        CoopPresenceManager.LocalSpectatorOverrideForTest = true;
        try
        {
            if (!CoopPresenceManager.IsLocalSpectator)
                throw new Exception("#422-U3: Test setup failed to activate IsLocalSpectator");

            var studThing100 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
            studThing100.thingIDNumber = 10001;
            var studComp100 = (CompStudiable)RuntimeHelpers.GetUninitializedObject(typeof(CompStudiable));
            studComp100.studyEnabled = true;
            GenericITabCompSync.EndStudyNotesCapture((studThing100, studComp100, Enabled: false, IsClient: true));
            if (studComp100.studyEnabled)
                throw new Exception("#422-U3: Spectator EndStudyNotesCapture must revert studyEnabled to baseline");

            var specPawn100 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            specPawn100.thingIDNumber = 10002;
            var ps100 = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
            ps100.followDrafted = true;
            ps100.animalDig = true;
            specPawn100.playerSettings = ps100;
            GenericITabCompSync.EndTrainingFlagsCapture((specPawn100, Packed: 0, IsClient: true));
            if (ps100.followDrafted || ps100.animalDig)
                throw new Exception("#422-U3: Spectator EndTrainingFlagsCapture must revert training flags to baseline");

            var guilt100 = (Pawn_GuiltTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GuiltTracker));
            guilt100.awaitingExecution = true;
            specPawn100.guilt = guilt100;
            GenericITabCompSync.EndCharacterGuiltCapture((specPawn100, AwaitingExecution: false, IsClient: true));
            if (guilt100.awaitingExecution)
                throw new Exception("#422-U3: Spectator EndCharacterGuiltCapture must revert awaitingExecution to baseline");

            var hemGizmo100 = (GeneGizmo_ResourceHemogen)RuntimeHelpers.GetUninitializedObject(typeof(GeneGizmo_ResourceHemogen));
            var hemGene100 = (Gene_Hemogen)RuntimeHelpers.GetUninitializedObject(typeof(Gene_Hemogen));
            hemGene100.hemogenPacksAllowed = true;
            typeof(GeneGizmo_Resource).GetField("gene", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hemGizmo100, hemGene100);
            UniversalGizmoSliderSync.RestoreSliderHeaderToggle(hemGizmo100, priorValue: false);
            if (hemGene100.hemogenPacksAllowed)
                throw new Exception("#422-U3: RestoreSliderHeaderToggle must revert Gene_Hemogen.hemogenPacksAllowed");

            if (spectatorEmits100 != 0)
                throw new Exception($"#422-U3: Spectator rollback must emit 0 outbound actions (got {spectatorEmits100})");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;
            UniversalConfigDialogRelay.TestEmitOverride = prevEmitOverride100;
        }

        // 101. #436-R1: ComputePawnTradeInventorySignature reacts to Pawn_StoryTracker (traits/title/hair/skinColorOverride), Pawn_StyleTracker (beard/tattoo/LookChangeDesired), and non-resource Pawn_GeneTracker (xenotype/genes); TryRefreshPawnAllegianceInPlace clears skinColorBase.
        var pawn101 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn101.def = new ThingDef { defName = "Human101", race = new RaceProperties() };
        pawn101.thingIDNumber = 10101;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn101, (sbyte)-1);
        pawn101.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms101 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms101.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        pawn101.mindState = ms101;
        var story101 = (Pawn_StoryTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_StoryTracker));
        story101.traits = new TraitSet(pawn101);
        story101.hairDef = new HairDef { defName = "HairA101", shortHash = 1011 };
        story101.title = "Scout";
        typeof(Pawn_StoryTracker).GetField("hairColor", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(story101, UnityEngine.Color.white);
        pawn101.story = story101;
        var style101 = (Pawn_StyleTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_StyleTracker));
        style101.beardDef = new BeardDef { defName = "BeardA101", shortHash = 1012 };
        pawn101.style = style101;
        var genes101 = (Pawn_GeneTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GeneTracker));
        var geneList101 = new List<Gene>();
        typeof(Pawn_GeneTracker).GetField("cachedGenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(genes101, geneList101);
        typeof(Pawn_GeneTracker).GetField("xenogenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(genes101, new List<Gene>());
        typeof(Pawn_GeneTracker).GetField("endogenes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(genes101, new List<Gene>());
        pawn101.genes = genes101;

        ulong stSig0 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        story101.traits.allTraits.Add(new Trait(new TraitDef { defName = "Brave101", shortHash = 1013 }, 1));
        ulong stSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        story101.title = "Commander";
        ulong stSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        style101.beardDef = new BeardDef { defName = "BeardB101", shortHash = 1014 };
        ulong stSig3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        var plainGene101 = (Gene)RuntimeHelpers.GetUninitializedObject(typeof(Gene));
        plainGene101.def = new GeneDef { defName = "DarkVision101", shortHash = 1015 };
        geneList101.Add(plainGene101);
        ulong stSig4 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        if (stSig0 == stSig1 || stSig1 == stSig2 || stSig2 == stSig3 || stSig3 == stSig4)
            throw new Exception("#436-R1: ComputePawnTradeInventorySignature must react to traits, title, style changes, and non-resource genes");

        ThingScribeSerializer.PawnStoryTrackerSkinColorBaseField!.SetValue(story101, (UnityEngine.Color?)UnityEngine.Color.red);
        string storyXml101 = "<RimCoopSave><thing Class=\"Pawn\"><story><title>Captain</title></story></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(pawn101, storyXml101, null) ||
            ThingScribeSerializer.PawnStoryTrackerSkinColorBaseField.GetValue(story101) != null)
            throw new Exception("#436-R1: TryRefreshPawnAllegianceInPlace must clear cached Pawn_StoryTracker.skinColorBase when story refreshes");

        // 102. #436-R2: ShouldResyncAnchoredGravshipTakeoff fires iff cutscene ended with a tracked live anchored map, no pending resync, and ready peers > 0.
        if (MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(true, true, true, false, 1) ||
            MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(false, false, true, false, 1) ||
            MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(false, true, false, false, 1) ||
            MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(false, true, true, true, 1) ||
            MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(false, true, true, false, 0) ||
            !MirrorWorldBootstrap.ShouldResyncAnchoredGravshipTakeoff(false, true, true, false, 1))
            throw new Exception("#436-R2: ShouldResyncAnchoredGravshipTakeoff decision matrix failed");
        if (typeof(WorldComponent_GravshipController).GetField("isTakeoff", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(WorldComponent_GravshipController).GetField("mapHasGravAnchor", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(WorldComponent_GravshipController).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(Map))
            throw new Exception("#436-R2: WorldComponent_GravshipController takeoff tracking FieldInfos must match RimWorld 1.7 layout");

        // 103. #436-R4: HostSyncPublisher.MaxPendingGridDeltasPerMap exceeds SyncWireCodec.MaxGridDeltasPerBatch (chunking supports >64x64 refogs).
        if (HostSyncPublisher.MaxPendingGridDeltasPerMap <= SyncWireCodec.MaxGridDeltasPerBatch)
            throw new Exception("#436-R4: MaxPendingGridDeltasPerMap must exceed MaxGridDeltasPerBatch to allow large Refog chunking");

        // 104. #436-U1: MirrorClientPatches.TryClearMirrorGodMode disables godMode only on Mirror Client when not applying remote, leaving Host/SP untouched.
        bool prevGod104 = DebugSettings.godMode;
        try
        {
            DebugSettings.godMode = true;
            if (MirrorClientPatches.TryClearMirrorGodMode(isCurrentGameMirror: false, isApplyingRemote: false) || !DebugSettings.godMode)
                throw new Exception("#436-U1: TryClearMirrorGodMode must not disable godMode on Host/Singleplayer");
            if (MirrorClientPatches.TryClearMirrorGodMode(isCurrentGameMirror: true, isApplyingRemote: true) || !DebugSettings.godMode)
                throw new Exception("#436-U1: TryClearMirrorGodMode must not disable godMode during remote apply");
            if (!MirrorClientPatches.TryClearMirrorGodMode(isCurrentGameMirror: true, isApplyingRemote: false) || DebugSettings.godMode)
                throw new Exception("#436-U1: TryClearMirrorGodMode must disable godMode on Mirror Client");
        }
        finally
        {
            DebugSettings.godMode = prevGod104;
        }

        // 105. #436-U2: AgentPolicy remote Spectator check denies all non-session categories while preserving session control.
        var specPolicy105 = new RimCoop.Agent.AgentPolicy();
        bool remoteSpec105 = true;
        specPolicy105.SetRemoteSpectatorCheck(() => remoteSpec105);
        if (specPolicy105.TryAuthorizeAction("build", null, out _) ||
            specPolicy105.TryAuthorizeAction("bill", null, out _) ||
            specPolicy105.TryAuthorizeAction("gizmo", null, out _) ||
            specPolicy105.TryAuthorizeAction("dialog", null, out _) ||
            !specPolicy105.TryAuthorizeAction("session", null, out _))
            throw new Exception("#436-U2: Remote spectator check must deny non-session agent actions and allow session control");
        remoteSpec105 = false;
        if (!specPolicy105.TryAuthorizeAction("build", null, out _) || !specPolicy105.TryAuthorizeAction("gizmo", null, out _))
            throw new Exception("#436-U2: Clearing remote spectator check must restore CoopPlayer agent authorization");

        // 106. #436-U3: MirrorWorldViewScope aligns Find.World.renderer.wantedMode on Mirror Client and restores prior mode on Dispose.
        var prevGame106 = Current.Game;
        var tempGame106 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var tempWorld106 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        var tempRenderer106 = (RimWorld.Planet.WorldRenderer)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.WorldRenderer));
        tempRenderer106.wantedMode = RimWorld.Planet.WorldRenderMode.Planet;
        tempWorld106.renderer = tempRenderer106;
        typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tempGame106, tempWorld106);
        Current.Game = tempGame106;
        var mirrorGameField106 = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevMirrorRef106 = mirrorGameField106.GetValue(null);
        try
        {
            mirrorGameField106.SetValue(null, new System.WeakReference<Game>(tempGame106));
            using (new RimCoop.Agent.AgentGameplayActions.MirrorWorldViewScope(wantWorldView: false))
            {
                if (tempRenderer106.wantedMode != RimWorld.Planet.WorldRenderMode.None)
                    throw new Exception("#436-U3: MirrorWorldViewScope(false) must switch wantedMode to None while active");
            }
            if (tempRenderer106.wantedMode != RimWorld.Planet.WorldRenderMode.Planet)
                throw new Exception("#436-U3: MirrorWorldViewScope must restore prior wantedMode on Dispose");
        }
        finally
        {
            mirrorGameField106.SetValue(null, prevMirrorRef106);
            Current.Game = prevGame106;
        }

        // 107. #436-U4: MultiplayerApiShim harvests soft-reflection Traverse.GetValue("RegisterSyncMethod") from instance constructors; playerSettings selfTend/medCare/hostilityResponse hash & refresh.
        int harvested107 = MultiplayerApiShim.TryHarvestExplicitMpRegistrationsFromType(typeof(TestTraverseMpBootstrap107));
        var setSelfTendMethod107 = typeof(TestTraverseMpBootstrap107).GetMethod(nameof(TestTraverseMpBootstrap107.SetSelfTendTest), BindingFlags.Public | BindingFlags.Static)!;
        if (harvested107 < 1 && !uarRegByMethod85.Contains(setSelfTendMethod107))
            throw new Exception("#436-U4: MultiplayerApiShim must harvest soft-reflection Traverse RegisterSyncMethod from instance constructors");

        var ps107 = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
        ps107.selfTend = false;
        ps107.medCare = MedicalCareCategory.NoCare;
        ps107.hostilityResponse = HostilityResponseMode.Flee;
        pawn101.playerSettings = ps107;
        ulong psSig0 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        ps107.selfTend = true;
        ulong psSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        ps107.medCare = MedicalCareCategory.Best;
        ulong psSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        ps107.hostilityResponse = HostilityResponseMode.Attack;
        ulong psSig3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn101);
        if (psSig0 == psSig1 || psSig1 == psSig2 || psSig2 == psSig3)
            throw new Exception("#436-U4: ComputePawnTradeInventorySignature must react to playerSettings.selfTend, medCare, and hostilityResponse");

        ps107.selfTend = false;
        ps107.medCare = MedicalCareCategory.NoCare;
        ps107.hostilityResponse = HostilityResponseMode.Flee;
        string psXml107 = "<RimCoopSave><thing Class=\"Pawn\"><playerSettings><selfTend>True</selfTend><medCare>HerbalOrWorse</medCare><hostilityResponse>Attack</hostilityResponse></playerSettings></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(pawn101, psXml107, null) ||
            !ps107.selfTend || ps107.medCare != MedicalCareCategory.HerbalOrWorse || ps107.hostilityResponse != HostilityResponseMode.Attack)
            throw new Exception("#436-U4: TryRefreshPawnAllegianceInPlace must refresh playerSettings selfTend, medCare, and hostilityResponse");

        // 108. #436-U5: UniversalGizmoInteractionObserver.BeginDropdownOptionCapture returns null for Spectator.
        CoopPresenceManager.LocalSpectatorOverrideForTest = true;
        try
        {
            var specOpt108 = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
            specOpt108.action = () => { };
            var specMenu108 = (FloatMenu)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenu));
            typeof(FloatMenu).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(specMenu108, new List<FloatMenuOption> { specOpt108 });
            UniversalGizmoInteractionObserver.TagDropdownMenuForTest(specMenu108, new List<(int, int)> { (1, 10801) });
            if (UniversalGizmoInteractionObserver.BeginDropdownOptionCapture(specOpt108) != null)
                throw new Exception("#436-U5: BeginDropdownOptionCapture must return null when IsLocalSpectator is true");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;
        }

        // 109. #450-R1 & #450-R2: Frame.workDone/storageGroup and UnfinishedThing.workLeft/Creator/BoundBill alter ComputeCoreVisualSignature.
        var uft109 = (UnfinishedThing)RuntimeHelpers.GetUninitializedObject(typeof(UnfinishedThing));
        uft109.workLeft = 1000f;
        ulong uftSigA = HostSyncPublisher.ComputeCoreVisualSignature(uft109);
        uft109.workLeft = 400f;
        ulong uftSigB = HostSyncPublisher.ComputeCoreVisualSignature(uft109);
        typeof(UnfinishedThing).GetField("creatorInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uft109, pawn101);
        ulong uftSigC = HostSyncPublisher.ComputeCoreVisualSignature(uft109);
        if (uftSigA == uftSigB || uftSigB == uftSigC)
            throw new Exception("#450-R2: UnfinishedThing workLeft & Creator must alter ComputeCoreVisualSignature");

        // Frame has [StaticConstructorOnStartup] MaterialPool.MatFrom; verify Frame.workDone & storageGroup fields exist cleanly.
        if (typeof(Frame).GetField(nameof(Frame.workDone), BindingFlags.Instance | BindingFlags.Public)?.FieldType != typeof(float) ||
            typeof(Frame).GetField(nameof(Frame.storageGroup), BindingFlags.Instance | BindingFlags.Public)?.FieldType != typeof(StorageGroup))
            throw new Exception("#450-R1: Frame.workDone and Frame.storageGroup fields must match RimWorld 1.7 layout");

        // 110. #450-R3: CompTemperatureRuinable is an IsCoreVisualScanCandidate and ruinedPercent/Ruined alters ComputeCoreVisualSignature.
        var egg110 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        egg110.def = new ThingDef { defName = "Egg110", category = ThingCategory.Item, thingClass = typeof(ThingWithComps), useHitPoints = false };
        egg110.thingIDNumber = 11001;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(egg110, (sbyte)0);
        var tr110 = (CompTemperatureRuinable)RuntimeHelpers.GetUninitializedObject(typeof(CompTemperatureRuinable));
        tr110.parent = egg110;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(egg110, new List<ThingComp> { tr110 });
        var prevGame110 = Current.Game;
        var tempGame110 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(tempGame110, new List<Map> { zMap });
        Current.Game = tempGame110;
        try
        {
            if (!HostSyncPublisher.IsCoreVisualScanCandidate(egg110))
                throw new Exception("#450-R3: ThingWithComps carrying CompTemperatureRuinable must be an IsCoreVisualScanCandidate");
        }
        finally
        {
            Current.Game = prevGame110;
        }
        var trPctField110 = typeof(CompTemperatureRuinable).GetField("ruinedPercent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ulong tr110SigA = HostSyncPublisher.ComputeCoreVisualSignature(egg110);
        trPctField110.SetValue(tr110, 0.45f);
        ulong tr110SigB = HostSyncPublisher.ComputeCoreVisualSignature(egg110);
        trPctField110.SetValue(tr110, 1.0f);
        ulong tr110SigC = HostSyncPublisher.ComputeCoreVisualSignature(egg110);
        if (tr110SigA == tr110SigB || tr110SigB == tr110SigC)
            throw new Exception("#450-R3: CompTemperatureRuinable ruinedPercent & Ruined must alter ComputeCoreVisualSignature");

        // 111. #450-R4: In-flight Gravship pawns are recognized by SnapshotPawnCollections.IsPawnAboardGravship & EntityLookup.FindPawnEverywhere, and TravellingTransporters pawns resolve via FindPawnEverywhere.
        var prevGame111 = Current.Game;
        var tempGame111 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var tempWorld111 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
        var tempWo111 = (RimWorld.Planet.WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.WorldObjectsHolder));
        var grav111 = (RimWorld.Planet.Gravship)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Gravship));
        var gsPawn111 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        gsPawn111.def = new ThingDef { defName = "Human111A" };
        gsPawn111.thingIDNumber = 11101;
        var gsPawnsField111 = typeof(RimWorld.Planet.Gravship).GetField("pawns", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var gsPawnsDict111 = (System.Collections.IDictionary)Activator.CreateInstance(gsPawnsField111.FieldType)!;
        gsPawnsDict111.Add(gsPawn111, Activator.CreateInstance(gsPawnsField111.FieldType.GetGenericArguments()[1])!);
        gsPawnsField111.SetValue(grav111, gsPawnsDict111);

        var podPawn111 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        podPawn111.def = new ThingDef { defName = "Human111B" };
        podPawn111.thingIDNumber = 11102;
        var tt111 = (RimWorld.Planet.TravellingTransporters)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.TravellingTransporters));
        var tpInfo111 = new ActiveTransporterInfo();
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tpInfo111.innerContainer)!).Add(podPawn111);
        typeof(RimWorld.Planet.TravellingTransporters).GetField("transporters", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(tt111, new List<ActiveTransporterInfo> { tpInfo111 });

        typeof(RimWorld.Planet.WorldObjectsHolder).GetField("worldObjects", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(tempWo111, new List<RimWorld.Planet.WorldObject> { grav111, tt111 });
        tempWorld111.worldObjects = tempWo111;
        typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tempGame111, tempWorld111);
        tempGame111.Gravship = grav111;
        Current.Game = tempGame111;
        try
        {
            if (!SnapshotPawnCollections.IsPawnAboardGravship(gsPawn111) ||
                SnapshotPawnCollections.IsPawnAboardGravship(podPawn111))
                throw new Exception("#450-R4: IsPawnAboardGravship must match aboard Gravship pawns only");
            if (!ReferenceEquals(EntityLookup.FindPawnEverywhere(-1, 11101), gsPawn111))
                throw new Exception("#450-R4: EntityLookup.FindPawnEverywhere must find pawns aboard in-flight Gravship");
            if (!ReferenceEquals(EntityLookup.FindPawnEverywhere(-1, 11102), podPawn111))
                throw new Exception("#450-R4: EntityLookup.FindPawnEverywhere must find pawns aboard TravellingTransporters");
        }
        finally
        {
            Current.Game = prevGame111;
        }

        // 112. #450-U1: RitualAndLaunchSync.ResolveTransporterThing falls back to carried, pawn-inventory, and corpse-held items.
        var map112 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map112.listerThings = new ListerThings(ListerThingsUse.Global);
        var mp112 = (MapPawns)RuntimeHelpers.GetUninitializedObject(typeof(MapPawns));
        var carrier112 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        carrier112.def = new ThingDef { defName = "Human112" };
        carrier112.thingIDNumber = 11200;
        var carriedItem112 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        carriedItem112.thingIDNumber = 11201;
        var invItem112 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        invItem112.thingIDNumber = 11202;
        carrier112.carryTracker = new Pawn_CarryTracker(carrier112);
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(carrier112.carryTracker.innerContainer)!).Add(carriedItem112);
        carrier112.inventory = new Pawn_InventoryTracker(carrier112);
        ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(carrier112.inventory.innerContainer)!).Add(invItem112);
        typeof(MapPawns).GetField("pawnsSpawned", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mp112, new List<Pawn> { carrier112 });
        map112.mapPawns = mp112;
        var emptyPods112 = new List<CompTransporter>();
        if (!ReferenceEquals(RitualAndLaunchSync.ResolveTransporterThing(map112, emptyPods112, 11201), carriedItem112) ||
            !ReferenceEquals(RitualAndLaunchSync.ResolveTransporterThing(map112, emptyPods112, 11202), invItem112))
            throw new Exception("#450-U1: ResolveTransporterThing must resolve carried and pawn-inventory items");

        // 113. #450-U2: ITab_Pawn_Health generic care capture handles health-tab replacement mods, avoids double-emit after DrawOverviewTab, and reverts on Spectator.
        var emitted113 = new List<(string DefName, int IntParam)>();
        var prevEmit113 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, intParam, defName, _) => emitted113.Add((defName, intParam));
        try
        {
            var pawn113 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn113.thingIDNumber = 11301;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn113, (sbyte)-1);
            var ps113 = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
            ps113.selfTend = false;
            ps113.medCare = MedicalCareCategory.HerbalOrWorse;
            pawn113.playerSettings = ps113;

            // (a) Mod health tab replacement (DrawOverviewTab skipped): EndHealthTabCareCapture emits both once.
            ColonyStateSync.ClearOverviewTabHandledFlags();
            ps113.selfTend = true;
            ps113.medCare = MedicalCareCategory.Best;
            GenericITabCompSync.EndHealthTabCareCapture((pawn113, MedicalCareCategory.HerbalOrWorse, false, true));
            if (emitted113.Count != 2 || emitted113[0] != ("selfTend", 1) || emitted113[1] != ("medCare", (int)MedicalCareCategory.Best))
                throw new Exception($"#450-U2: Health tab replacement capture must emit selfTend+medCare once each (got {emitted113.Count})");

            // (b) Vanilla DrawOverviewTab already fired inside FillTab: EndHealthTabCareCapture must NOT double-emit.
            emitted113.Clear();
            ColonyStateSync.ClearOverviewTabHandledFlags();
            ps113.selfTend = false;
            ps113.medCare = MedicalCareCategory.NoCare;
            ColonyStateSync.ApplyOverviewTabCarePostfix(pawn113, MedicalCareCategory.Best, true, isClient: true, canBroadcastFromHost: false);
            GenericITabCompSync.EndHealthTabCareCapture((pawn113, MedicalCareCategory.Best, true, true));
            if (emitted113.Count != 2)
                throw new Exception($"#450-U2: Vanilla DrawOverviewTab + EndHealthTabCareCapture must not double-emit (got {emitted113.Count})");

            // (c) Spectator rollback in BOTH ApplyOverviewTabCarePostfix and EndHealthTabCareCapture.
            emitted113.Clear();
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            ps113.selfTend = true;
            ps113.medCare = MedicalCareCategory.Best;
            ColonyStateSync.ApplyOverviewTabCarePostfix(pawn113, MedicalCareCategory.NoCare, false, isClient: true, canBroadcastFromHost: false);
            if (ps113.selfTend || ps113.medCare != MedicalCareCategory.NoCare || emitted113.Count != 0)
                throw new Exception("#450-U2: ApplyOverviewTabCarePostfix must revert selfTend/medCare on Spectator with 0 emits");
            ps113.selfTend = true;
            ps113.medCare = MedicalCareCategory.Best;
            GenericITabCompSync.EndHealthTabCareCapture((pawn113, MedicalCareCategory.NoCare, false, true));
            if (ps113.selfTend || ps113.medCare != MedicalCareCategory.NoCare || emitted113.Count != 0)
                throw new Exception("#450-U2: EndHealthTabCareCapture must revert selfTend/medCare on Spectator with 0 emits");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;
            ColonyStateSync.ClearOverviewTabHandledFlags();
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit113;
        }

        // 114. #450-U3: ClassifyUnsafeMirrorEditorWindowType follows depth < 4 & OpCodes.Ldftn callbacks to block multi-panel cheat editors without false positives.
        if (!UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(TestDeepCheatEditorWindow114)) ||
            UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(TestSafeNestedModWindow114)))
            throw new Exception("#450-U3: Depth-4 Ldftn BFS must block deep cheat editor windows while allowing safe multi-panel mod windows");

        // 115. #450-U4: ITab_Pawn_Gear ForcedApparel Add/Remove capture, Spectator rollback, and Host WornApparel reconciliation.
        var emitted115 = new List<(string DefName, string Xml)>();
        var prevEmit115 = UniversalConfigDialogRelay.TestEmitOverride;
        var prevGame115 = Current.Game;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, defName, xml) => emitted115.Add((defName, xml));
        try
        {
            var pawn115 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn115.def = new ThingDef { defName = "Human115" };
            pawn115.thingIDNumber = 11501;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn115, (sbyte)-1);
            pawn115.outfits = new Pawn_OutfitTracker(pawn115);
            pawn115.apparel = new Pawn_ApparelTracker(pawn115);
            var apA115 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
            apA115.thingIDNumber = 11510;
            var apB115 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
            apB115.thingIDNumber = 11520;
            var apNotWorn115 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
            apNotWorn115.thingIDNumber = 11599;
            var wornList115 = (List<Apparel>)typeof(ThingOwner<Apparel>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(typeof(Pawn_ApparelTracker).GetField("wornApparel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pawn115.apparel)!)!;
            wornList115.Add(apA115);
            wornList115.Add(apB115);

            // Spectator rollback
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            if (!GenericITabCompSync.TryCaptureForcedApparelSnapshot(pawn115, isClient: true, out var specSnap115))
                throw new Exception("#450-U4: TryCaptureForcedApparelSnapshot must succeed for pawn with outfits.forcedHandler");
            pawn115.outfits.forcedHandler.ForcedApparel.Add(apA115);
            GenericITabCompSync.EndForcedApparelCapture(specSnap115);
            if (pawn115.outfits.forcedHandler.ForcedApparel.Count != 0 || emitted115.Count != 0)
                throw new Exception("#450-U4: Spectator EndForcedApparelCapture must revert ForcedApparel with 0 emits");
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;

            // CoopPlayer Add -> emits CSV "11510"
            GenericITabCompSync.TryCaptureForcedApparelSnapshot(pawn115, isClient: true, out var addSnap115);
            pawn115.outfits.forcedHandler.ForcedApparel.Add(apA115);
            GenericITabCompSync.EndForcedApparelCapture(addSnap115);
            if (emitted115.Count != 1 || emitted115[0] != ("forcedApparelIds", "11510"))
                throw new Exception($"#450-U4: Adding ForcedApparel must emit forcedApparelIds=11510 (got {emitted115.Count})");

            // Host reconciliation via ColonyStateSync.TryApplyAction: ignores non-worn 11599, keeps worn 11510 & 11520, clears on ""
            var tempGame115 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var tempWorld115 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            var tempWp115 = new RimWorld.Planet.WorldPawns();
            ((HashSet<Pawn>)typeof(RimWorld.Planet.WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(tempWp115)!).Add(pawn115);
            tempWorld115.worldPawns = tempWp115;
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tempGame115, tempWorld115);
            Current.Game = tempGame115;

            var applyAdd115 = new ColonyStateActionPayload(1, -1, 1, ColonyStateActionKind.PawnMedicalCareUpdate, 11501, 0, "forcedApparelIds", "11520,11599,11510");
            if (!ColonyStateSync.ApplyActionLocally(applyAdd115, isHost: false) ||
                GenericITabCompSync.FormatForcedApparelIdsCsv(pawn115.outfits.forcedHandler.ForcedApparel) != "11510,11520")
                throw new Exception("#450-U4: forcedApparelIds apply must reconcile strictly against WornApparel");

            var applyClear115 = new ColonyStateActionPayload(1, -1, 2, ColonyStateActionKind.PawnMedicalCareUpdate, 11501, 0, "forcedApparelIds", "");
            if (!ColonyStateSync.ApplyActionLocally(applyClear115, isHost: false) ||
                pawn115.outfits.forcedHandler.ForcedApparel.Count != 0)
                throw new Exception("#450-U4: Empty forcedApparelIds apply must clear ForcedApparel");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = null;
            Current.Game = prevGame115;
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit115;
        }

        // 116. #469-R1: ComputePawnTradeInventorySignature hashes outfits/food/drugs/reading policy IDs & timetable.times; TryRefreshPawnAllegianceInPlace refreshes timetable/food/drugs/reading.
        var pawn116 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn116.def = new ThingDef { defName = "Human116", race = new RaceProperties() };
        pawn116.thingIDNumber = 11601;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn116, (sbyte)-1);
        pawn116.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms116 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms116.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        pawn116.mindState = ms116;
        pawn116.outfits = new Pawn_OutfitTracker(pawn116);
        pawn116.foodRestriction = new Pawn_FoodRestrictionTracker(pawn116);
        pawn116.drugs = new Pawn_DrugPolicyTracker(pawn116);
        pawn116.reading = new Pawn_ReadingTracker(pawn116);
        pawn116.timetable = (Pawn_TimetableTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_TimetableTracker));
        var taA116 = new TimeAssignmentDef { defName = "Work116", shortHash = 1161 };
        var taB116 = new TimeAssignmentDef { defName = "Sleep116", shortHash = 1162 };
        pawn116.timetable.times = new List<TimeAssignmentDef> { taA116, taA116 };

        ulong sig116_0 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        typeof(Pawn_OutfitTracker).GetField("curApparelPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pawn116.outfits, new ApparelPolicy(10, "Outfit10"));
        ulong sig116_1 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        typeof(Pawn_FoodRestrictionTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pawn116.foodRestriction, new FoodPolicy(20, "Food20"));
        ulong sig116_2 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        typeof(Pawn_DrugPolicyTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pawn116.drugs, new DrugPolicy(30, "Drug30"));
        ulong sig116_3 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        typeof(Pawn_ReadingTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pawn116.reading, new ReadingPolicy(40, "Read40"));
        ulong sig116_4 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        pawn116.timetable.times[1] = taB116;
        ulong sig116_5 = HostSyncPublisher.ComputePawnTradeInventorySignature(pawn116);
        if (sig116_0 == sig116_1 || sig116_1 == sig116_2 || sig116_2 == sig116_3 || sig116_3 == sig116_4 || sig116_4 == sig116_5)
            throw new Exception("#469-R1: ComputePawnTradeInventorySignature must react to outfits/food/drugs/reading policy IDs and timetable changes");

        // Fallback preservation when XML contains null policy ref for food/drugs/reading
        string policyFallbackXml116 = "<RimCoopSave><thing Class=\"Pawn\"><foodRestriction><curPolicy>null</curPolicy></foodRestriction><drugs><curPolicy>null</curPolicy></drugs><reading><curAssignment>null</curAssignment></reading></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(pawn116, policyFallbackXml116, null) ||
            typeof(Pawn_FoodRestrictionTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pawn116.foodRestriction) == null ||
            typeof(Pawn_DrugPolicyTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pawn116.drugs) == null ||
            typeof(Pawn_ReadingTracker).GetField("curPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pawn116.reading) == null)
            throw new Exception("#469-R1: TryRefreshPawnAllegianceInPlace must refresh food/drugs/reading while preserving prior non-null policy fallback");

        // 117. #469-R2: ClientSyncApplier.RebindReplacedPawnReferences rebinds stale Pawn refs across DirectRelations, Memories, Master, CompAssignableToPawn, and Precept_RoleSingle/Multi.
        var prevGame117 = Current.Game;
        try
        {
            var oldPawn117 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            oldPawn117.def = new ThingDef { defName = "Human117" };
            oldPawn117.thingIDNumber = 11701;
            var newPawn117 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            newPawn117.def = oldPawn117.def;
            newPawn117.thingIDNumber = 11701;

            ThingScribeSerializer.RememberRecentlyDespawnedPawn(oldPawn117);
            if (!ThingScribeSerializer.TryConsumeRecentlyDespawnedDifferentPawn(newPawn117.GetUniqueLoadID(), newPawn117))
                throw new Exception("#469-R2: TryConsumeRecentlyDespawnedDifferentPawn must detect distinct replacement pawn instance");

            var observer117 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            observer117.def = oldPawn117.def;
            observer117.thingIDNumber = 11702;
            observer117.relations = (Pawn_RelationsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_RelationsTracker));
            var directRel117 = new DirectPawnRelation(new PawnRelationDef { defName = "Spouse117" }, oldPawn117, 0);
            typeof(Pawn_RelationsTracker).GetField("directRelations", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(observer117.relations, new List<DirectPawnRelation> { directRel117 });
            var mem117 = (Thought_Memory)RuntimeHelpers.GetUninitializedObject(typeof(Thought_Memory));
            mem117.otherPawn = oldPawn117;
            var memHandler117 = (MemoryThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(MemoryThoughtHandler));
            typeof(MemoryThoughtHandler).GetField("memories", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(memHandler117, new List<Thought_Memory> { mem117 });
            var thoughtHandler117 = (ThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(ThoughtHandler));
            thoughtHandler117.memories = memHandler117;
            var mood117 = (Need_Mood)RuntimeHelpers.GetUninitializedObject(typeof(Need_Mood));
            mood117.thoughts = thoughtHandler117;
            var needs117 = (Pawn_NeedsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_NeedsTracker));
            needs117.mood = mood117;
            observer117.needs = needs117;
            var ps117 = (Pawn_PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PlayerSettings));
            var psMasterField117 = typeof(Pawn_PlayerSettings).GetField("master", BindingFlags.Instance | BindingFlags.NonPublic)!;
            psMasterField117.SetValue(ps117, oldPawn117);
            observer117.playerSettings = ps117;

            var bed117 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
            var cap117 = (CompAssignableToPawn)RuntimeHelpers.GetUninitializedObject(typeof(CompAssignableToPawn));
            var assignedList117 = new List<Pawn> { oldPawn117 };
            var uninstList117 = new List<Pawn> { oldPawn117 };
            typeof(CompAssignableToPawn).GetField("assignedPawns", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cap117, assignedList117);
            typeof(CompAssignableToPawn).GetField("uninstalledAssignedPawns", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cap117, uninstList117);
            typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bed117, new List<ThingComp> { cap117 });

            var map117 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            var mp117 = (MapPawns)RuntimeHelpers.GetUninitializedObject(typeof(MapPawns));
            typeof(MapPawns).GetField("pawnsSpawned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mp117, new List<Pawn> { observer117 });
            typeof(MapPawns).GetField("allPawnsUnspawnedResult", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mp117, new List<Pawn>());
            typeof(MapPawns).GetField("allPawnsResult", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mp117, new List<Pawn>());
            map117.mapPawns = mp117;
            var lb117 = new ListerBuildings();
            lb117.allBuildingsColonist.Add(bed117);
            map117.listerBuildings = lb117;

            var roleSingle117 = (Precept_RoleSingle)RuntimeHelpers.GetUninitializedObject(typeof(Precept_RoleSingle));
            roleSingle117.chosenPawn = new IdeoRoleInstance(roleSingle117) { pawn = oldPawn117 };
            var roleMulti117 = (Precept_RoleMulti)RuntimeHelpers.GetUninitializedObject(typeof(Precept_RoleMulti));
            roleMulti117.chosenPawns = new List<IdeoRoleInstance> { new IdeoRoleInstance(roleMulti117) { pawn = oldPawn117 } };
            var ideo117 = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
            typeof(Ideo).GetField("precepts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ideo117, new List<Precept> { roleSingle117, roleMulti117 });
            var im117 = (IdeoManager)RuntimeHelpers.GetUninitializedObject(typeof(IdeoManager));
            typeof(IdeoManager).GetField("ideos", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(im117, new List<Ideo> { ideo117 });

            var world117 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            world117.ideoManager = im117;
            world117.worldPawns = new RimWorld.Planet.WorldPawns();
            var game117 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(game117, new List<Map> { map117 });
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game117, world117);
            Current.Game = game117;

            int rebound117 = ClientSyncApplier.RebindReplacedPawnReferences(newPawn117);
            if (rebound117 < 7 ||
                !ReferenceEquals(directRel117.otherPawn, newPawn117) ||
                !ReferenceEquals(mem117.otherPawn, newPawn117) ||
                !ReferenceEquals(psMasterField117.GetValue(ps117), newPawn117) ||
                !ReferenceEquals(assignedList117[0], newPawn117) ||
                !ReferenceEquals(uninstList117[0], newPawn117) ||
                !ReferenceEquals(roleSingle117.chosenPawn.pawn, newPawn117) ||
                !ReferenceEquals(roleMulti117.chosenPawns[0].pawn, newPawn117))
                throw new Exception($"#469-R2: RebindReplacedPawnReferences failed to rebind all 7 reference sites (rebound={rebound117})");
        }
        finally
        {
            Current.Game = prevGame117;
        }

        // 118. #469-R3: ComputeIdeosSignature reacts to reformCount & lastTickRaidingApproved; RecacheIdeoBelieverCountFromPawns updates colonistBelieverCountCached.
        var ideo118 = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
        ideo118.id = 118;
        ideo118.name = "Fluid118";
        ideo118.development = new IdeoDevelopmentTracker(ideo118) { points = 5, reformCount = 1, lastTickRaidingApproved = -9999999 };
        var im118 = (IdeoManager)RuntimeHelpers.GetUninitializedObject(typeof(IdeoManager));
        typeof(IdeoManager).GetField("ideos", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(im118, new List<Ideo> { ideo118 });
        ulong ideoSigA = HostSyncPublisher.ComputeIdeosSignature(im118);
        ideo118.development.reformCount = 2;
        ulong ideoSigB = HostSyncPublisher.ComputeIdeosSignature(im118);
        ideo118.development.lastTickRaidingApproved = 50000;
        ulong ideoSigC = HostSyncPublisher.ComputeIdeosSignature(im118);
        if (ideoSigA == ideoSigB || ideoSigB == ideoSigC)
            throw new Exception("#469-R3: ComputeIdeosSignature must react to IdeoDevelopmentTracker.reformCount and lastTickRaidingApproved");

        var believer118 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        believer118.ideo = new Pawn_IdeoTracker(believer118);
        typeof(Pawn_IdeoTracker).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(believer118.ideo, ideo118);
        int cachedBelievers118 = ThingScribeSerializer.RecacheIdeoBelieverCountFromPawns(ideo118, new List<Pawn> { believer118 });
        if (cachedBelievers118 != 1 || (int)ThingScribeSerializer.IdeoColonistBelieverCountCachedField!.GetValue(ideo118)! != 1)
            throw new Exception("#469-R3: RecacheIdeoBelieverCountFromPawns must update colonistBelieverCountCached accurately");

        // 119. #469-U1: TradeSync.TryPrepareTrade matches non-first stacks in multi-stack Tradeables; EvaluateClientTradePreconditions handles EmptyAccept and CannotAfford.
        var steelDef119 = new ThingDef { defName = "Steel119", category = ThingCategory.Item, stackLimit = 75, tradeability = Tradeability.All };
        var stackA119 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        stackA119.def = steelDef119; stackA119.thingIDNumber = 11901; stackA119.stackCount = 75;
        var stackB119 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        stackB119.def = steelDef119; stackB119.thingIDNumber = 11902; stackB119.stackCount = 50;
        var tradeRow119 = new TestInteractiveTradeable119(steelDef119, new List<Thing> { stackA119, stackB119 }, new List<Thing>());
        if (!ColonyStateSync.TryPrepareTrade(new List<Tradeable> { tradeRow119 }, new List<TradeItemDelta> { new(11902, "Steel119", -25) }) ||
            tradeRow119.CountToTransfer != -25)
            throw new Exception("#469-U1: TryPrepareTrade must match any stack inside Tradeable.thingsColony, not only FirstThingColony");

        var silverDef119 = new ThingDef { defName = "Silver119", category = ThingCategory.Item, stackLimit = 500, tradeability = Tradeability.All };
        var silverStack119 = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        silverStack119.def = silverDef119; silverStack119.thingIDNumber = 11903; silverStack119.stackCount = 10;
        var emptyRow119 = new TestInteractiveTradeable119(steelDef119, new List<Thing> { stackA119 }, new List<Thing>());
        var silverRow119 = new TestCurrencyTradeable119(silverDef119, new List<Thing> { silverStack119 });
        if (ColonyStateSync.EvaluateClientTradePreconditions(new List<Tradeable> { emptyRow119 }, silverRow119, giftMode: false) != ColonyStateSync.TradeClientPrecheckOutcome.EmptyAccept)
            throw new Exception("#469-U1: EvaluateClientTradePreconditions must return EmptyAccept when 0 items selected");
        silverRow119.ForceTo(-50); // post-deal colony silver = 10 - 50 = -40 < 0
        if (ColonyStateSync.EvaluateClientTradePreconditions(new List<Tradeable> { tradeRow119 }, silverRow119, giftMode: false) != ColonyStateSync.TradeClientPrecheckOutcome.CannotAfford ||
            ColonyStateSync.EvaluateClientTradePreconditions(new List<Tradeable> { tradeRow119 }, silverRow119, giftMode: true) != ColonyStateSync.TradeClientPrecheckOutcome.Proceed)
            throw new Exception("#469-U1: EvaluateClientTradePreconditions must return CannotAfford on negative post-deal silver and Proceed in giftMode");

        // 120. #469-U2: RegisterExposable Spectator pre-open snapshot restores local mutations on close with 0 emits.
        var expTarget120 = new TestGizmoZoneData { Flag = false };
        var expWin120 = (TestSpectatorExposableWindow120)RuntimeHelpers.GetUninitializedObject(typeof(TestSpectatorExposableWindow120));
        expWin120.Target = expTarget120;
        UniversalConfigDialogRelay.RegisterExposable<TestSpectatorExposableWindow120>(
            "TestSpectatorExposable120",
            w => (-1, w.Target, ColonyStateActionKind.IdeoManagerScribe, "test120"));
        if (!UniversalConfigDialogRelay.TryCaptureSpectatorExposableSnapshot(expWin120))
            throw new Exception("#469-U2: TryCaptureSpectatorExposableSnapshot must capture registered exposable target");
        expTarget120.Flag = true;
        if (!UniversalConfigDialogRelay.TryRestoreSpectatorExposableSnapshot(expWin120) || expTarget120.Flag)
            throw new Exception("#469-U2: TryRestoreSpectatorExposableSnapshot must restore Spectator local mutations back to pre-open baseline");

        // 121. #469-U3 & #469-L1: ClassifyUnsafeMirrorEditorWindowType allows same-assembly mod dynamic DefDatabase<ModDef>.Add (e.g. ManaOdyssey SpellDef) and DefDatabase<TimeAssignmentDef>.Add/Remove (e.g. ProgressionEducation) while still blocking DefDatabase<ThingDef>.Add; FinalizeInitMutatesDynamicDefs detects dynamic-Def WorldComponents.
        if (UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(TestModDynamicDefWindow121)) ||
            UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(TestTimeAssignmentDefWindow121)) ||
            !UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(TestCoreDefMutatingWindow121)) ||
            !ClientSyncApplier.FinalizeInitMutatesDynamicDefs(typeof(TestDynamicDefWorldComponent121)) ||
            ClientSyncApplier.FinalizeInitMutatesDynamicDefs(typeof(TestGizmoMapComponent)))
            throw new Exception("#469-U3/#469-L1: Same-assembly non-core Def & TimeAssignmentDef must be allowed while core ThingDef remains blocked, and FinalizeInitMutatesDynamicDefs must identify dynamic-Def components");

        // 122. #469-U4: MultiplayerApiShim SyncContext.MapSelected binds via RegisterMapSelectedAction and dispatches cleanly for non-Pawn Building selection & multi-select null target.
        var mapSelMethod122 = typeof(TestMapSelectedBridge122).GetMethod(nameof(TestMapSelectedBridge122.EjectItem), BindingFlags.Static | BindingFlags.Public)!;
        if (!MultiplayerApiShim.TryRegisterMpSyncMethod(mapSelMethod122, syncContext: 2))
            throw new Exception("#469-U4: TryRegisterMpSyncMethod(syncContext: 2) must register static MapSelected method");
        var regByKey122 = (System.Collections.IDictionary)typeof(UniversalActionRelay).GetField("RegistryByKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        string key122 = UniversalRelayCodec.BuildMethodKey(mapSelMethod122);
        var entry122 = regByKey122[key122]!;
        if (!(bool)entry122.GetType().GetField("BindMapSelection")!.GetValue(entry122)! ||
            (bool)entry122.GetType().GetField("BindSelectedPawnSelection")!.GetValue(entry122)!)
            throw new Exception("#469-U4: SyncContext.MapSelected must set BindMapSelection=true and BindSelectedPawnSelection=false");

        // 123. #483-R1: CompLongRangeMineralScanner.targetMineable & CompScanner.daysWorkingSinceLastFinding alter ComputeCoreVisualSignature.
        var scanBldg123 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var lrScan123 = (CompLongRangeMineralScanner)RuntimeHelpers.GetUninitializedObject(typeof(CompLongRangeMineralScanner));
        lrScan123.parent = scanBldg123;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(scanBldg123, new List<ThingComp> { lrScan123 });
        var targetMineableField123 = typeof(CompLongRangeMineralScanner).GetField("targetMineable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var daysWorkingField123 = typeof(CompScanner).GetField("daysWorkingSinceLastFinding", BindingFlags.Instance | BindingFlags.NonPublic)!;
        targetMineableField123.SetValue(lrScan123, new ThingDef { defName = "MineableGold123", shortHash = 1231 });
        ulong scanSigA = HostSyncPublisher.ComputeCoreVisualSignature(scanBldg123);
        targetMineableField123.SetValue(lrScan123, new ThingDef { defName = "MineablePlasteel123", shortHash = 1232 });
        ulong scanSigB = HostSyncPublisher.ComputeCoreVisualSignature(scanBldg123);
        daysWorkingField123.SetValue(lrScan123, 0.75f);
        ulong scanSigC = HostSyncPublisher.ComputeCoreVisualSignature(scanBldg123);
        if (scanSigA == scanSigB || scanSigB == scanSigC)
            throw new Exception("#483-R1: CompLongRangeMineralScanner targetMineable & daysWorkingSinceLastFinding must alter ComputeCoreVisualSignature");

        // 124. #483-R2: Pawn_FlightTracker flightState/lerpTick alters ComputePawnTradeInventorySignature, refreshes via TryRefreshPawnAllegianceInPlace, and steps lerpTick cleanly in ClientVisualTicker.StepPawnFlightVisual.
        var bird124 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        bird124.def = new ThingDef { defName = "Crow124", race = new RaceProperties() };
        bird124.thingIDNumber = 12401;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bird124, (sbyte)-1);
        bird124.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms124 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms124.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        bird124.mindState = ms124;
        bird124.flight = new Pawn_FlightTracker(bird124);
        ulong flSig0 = HostSyncPublisher.ComputePawnTradeInventorySignature(bird124);
        string flightXml124 = "<RimCoopSave><thing Class=\"Pawn\"><flight><flightState>TakingOff</flightState><lerpTick>15</lerpTick></flight></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(bird124, flightXml124, null) || !bird124.flight.Flying)
            throw new Exception("#483-R2: TryRefreshPawnAllegianceInPlace must refresh Pawn_FlightTracker from <flight>");
        ulong flSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(bird124);
        ClientVisualTicker.StepPawnFlightVisual(bird124, 15);
        int steppedLerp124 = (int)ClientVisualTicker.PawnFlightLerpTickField!.GetValue(bird124.flight)!;
        ulong flSig2 = HostSyncPublisher.ComputePawnTradeInventorySignature(bird124);
        if (steppedLerp124 != 30 || flSig0 == flSig1 || flSig1 == flSig2)
            throw new Exception($"#483-R2: StepPawnFlightVisual & ComputePawnTradeInventorySignature failed (lerp={steppedLerp124})");

        // 125. #483-R3: WorkReservationSync WORK3 encodes & mirrors Job.swimming on Client.
        var swimJobDef125 = new JobDef { defName = "GoSwimming125" };
        DefDatabase<JobDef>.Add(swimJobDef125);
        var prevGame125 = Current.Game;
        try
        {
            var map125 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map125.uniqueID = 125;
            typeof(Map).GetField("info", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(map125, new MapInfo());
            map125.info.Size = new IntVec3(10, 1, 10);
            map125.listerThings = new ListerThings(ListerThingsUse.Global);
            map125.reservationManager = new Verse.AI.ReservationManager(map125);
            var mp125 = (MapPawns)RuntimeHelpers.GetUninitializedObject(typeof(MapPawns));
            var swimmer125 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            swimmer125.def = new ThingDef { defName = "Human125", race = new RaceProperties { intelligence = Intelligence.Humanlike } };
            swimmer125.thingIDNumber = 12501;
            swimmer125.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
            var ms125 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
            ms125.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
            swimmer125.mindState = ms125;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(swimmer125, (sbyte)0);
            var playerFaction125 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            playerFaction125.def = new FactionDef { defName = "Player125", isPlayer = true };
            typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(swimmer125, playerFaction125);
            swimmer125.jobs = new Verse.AI.Pawn_JobTracker(swimmer125);
            swimmer125.jobs.curJob = new Verse.AI.Job { def = swimJobDef125, loadID = 12599, swimming = true };
            typeof(MapPawns).GetField("pawnsSpawned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mp125, new List<Pawn> { swimmer125 });
            map125.mapPawns = mp125;
            var fm125 = new FactionManager();
            typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fm125, playerFaction125);
            var world125 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            world125.factionManager = fm125;
            var game125 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(game125, new List<Map> { map125 });
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game125, world125);
            Current.Game = game125;

            string work3 = WorkReservationSync.Capture(map125);
            if (!work3.StartsWith("WORK4:", StringComparison.Ordinal))
                throw new Exception($"#483-R3/#556-R2: WorkReservationSync.Capture must emit WORK4: payload (got '{work3}')");
            swimmer125.jobs.curJob = null;
            if (!WorkReservationSync.TryApply(map125, work3) || swimmer125.jobs.curJob == null || !swimmer125.jobs.curJob.swimming)
                throw new Exception("#483-R3: WorkReservationSync.TryApply must mirror Job.swimming=true on Client");

            // #556-R2: WORK4 mirrors pawn.jobs.jobQueue passively without StartJob.
            var queuedJobDef125 = new JobDef { defName = "HaulToCell125" };
            DefDatabase<JobDef>.Add(queuedJobDef125);
            swimmer125.jobs.jobQueue.EnqueueLast(new Verse.AI.Job { def = queuedJobDef125, loadID = 12577, targetA = new IntVec3(2, 0, 3), playerForced = true });
            string work4 = WorkReservationSync.Capture(map125);
            ((System.Collections.IList)typeof(Verse.AI.JobQueue).GetField("jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(swimmer125.jobs.jobQueue)!).Clear();
            if (!WorkReservationSync.TryApply(map125, work4) ||
                swimmer125.jobs.jobQueue.Count != 1 ||
                swimmer125.jobs.jobQueue[0].job.def != queuedJobDef125 ||
                swimmer125.jobs.jobQueue[0].job.loadID != 12577 ||
                !swimmer125.jobs.jobQueue[0].job.playerForced)
                throw new Exception($"#556-R2: WORK4 must mirror pawn.jobs.jobQueue (count={swimmer125.jobs.jobQueue.Count})");
        }
        finally
        {
            Current.Game = prevGame125;
        }

        // 126. #483-R4: ClientVisualTicker.StepPawnPostTickVisuals preserves Rand state and safely skips out-of-view / suspended pawns.
        Rand.PushState(126126);
        float expectedRand126 = Rand.Value;
        Rand.PopState();
        Rand.PushState(126126);
        try
        {
            ClientVisualTicker.StepPawnPostTickVisuals(new List<Pawn> { bird124 }, new CellRect(0, 0, 5, 5), 2);
            if (Rand.Value != expectedRand126)
                throw new Exception("#483-R4: StepPawnPostTickVisuals must preserve Rand state via Rand.PushState/PopState");
        }
        finally
        {
            Rand.PopState();
        }

        // 127. #483-R5: Pawn_CreepJoinerTracker flags & joinedTick alter ComputePawnTradeInventorySignature and refresh via TryRefreshPawnAllegianceInPlace.
        var creep127 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        creep127.def = new ThingDef { defName = "Human127", race = new RaceProperties() };
        creep127.thingIDNumber = 12701;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(creep127, (sbyte)-1);
        creep127.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        var ms127 = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
        ms127.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
        creep127.mindState = ms127;
        creep127.creepjoiner = (Pawn_CreepJoinerTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_CreepJoinerTracker));
        ulong cjSig0 = HostSyncPublisher.ComputePawnTradeInventorySignature(creep127);
        string creepXml127 = "<RimCoopSave><thing Class=\"Pawn\"><creepjoiner><entryLordEnded>True</entryLordEnded><joinedTick>12345</joinedTick></creepjoiner></thing></RimCoopSave>";
        if (!ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(creep127, creepXml127, null) || creep127.creepjoiner.joinedTick != 12345)
            throw new Exception("#483-R5: TryRefreshPawnAllegianceInPlace must refresh Pawn_CreepJoinerTracker from <creepjoiner>");
        ulong cjSig1 = HostSyncPublisher.ComputePawnTradeInventorySignature(creep127);
        if (cjSig0 == cjSig1)
            throw new Exception("#483-R5: ComputePawnTradeInventorySignature must react to Pawn_CreepJoinerTracker changes");

        // 128. #483-R6: Building_MusicalInstrument.currentPlayer alters ComputeCoreVisualSignature and Ideology ritual visual fields bind cleanly.
        var harp128 = (Building_MusicalInstrument)RuntimeHelpers.GetUninitializedObject(typeof(Building_MusicalInstrument));
        ulong harpSigA = HostSyncPublisher.ComputeCoreVisualSignature(harp128);
        typeof(Building_MusicalInstrument).GetField("currentPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(harp128, creep127);
        ulong harpSigB = HostSyncPublisher.ComputeCoreVisualSignature(harp128);
        if (harpSigA == harpSigB ||
            typeof(CompLightball).GetField("rotationMote", BindingFlags.Instance | BindingFlags.NonPublic) == null ||
            typeof(CompLightball).GetField("lightsMote", BindingFlags.Instance | BindingFlags.NonPublic) == null ||
            typeof(CompLoudspeaker).GetField("lightsMote", BindingFlags.Instance | BindingFlags.NonPublic) == null)
            throw new Exception("#483-R6: Building_MusicalInstrument currentPlayer signature and CompLightball/CompLoudspeaker reflection targets failed");

        // 129. #483-U1: HandleLocalDemotedToSpectator closes open trade/caravan/config/bill/recharge dialogs and rolls back pre-open snapshots; ApplyRemoteRoster fires demotion cleanly.
        var rechargeGroup129 = (MechanitorControlGroup)RuntimeHelpers.GetUninitializedObject(typeof(MechanitorControlGroup));
        rechargeGroup129.mechRechargeThresholds = new FloatRange(0.2f, 0.8f);
        var rechargeDlg129 = (Dialog_RechargeSettings)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RechargeSettings));
        typeof(Dialog_RechargeSettings).GetField("controlGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rechargeDlg129, rechargeGroup129);
        if (!UniversalConfigDialogRelay.TryCaptureSpectatorExposableSnapshot(rechargeDlg129))
            throw new Exception("#483-U1: TryCaptureSpectatorExposableSnapshot must capture Dialog_RechargeSettings");
        rechargeGroup129.mechRechargeThresholds = new FloatRange(0.05f, 0.95f);
        var tradeDlg129 = (Dialog_Trade)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_Trade));
        var modTradeDlg129 = (TestDynamicTradeWindow129)RuntimeHelpers.GetUninitializedObject(typeof(TestDynamicTradeWindow129));
        var prevGame129 = Current.Game;
        var game129 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var ps129 = new PlaySettings
        {
            defaultCareForColonist = MedicalCareCategory.Best,
            defaultCareForPrisoner = MedicalCareCategory.HerbalOrWorse
        };
        game129.playSettings = ps129;
        Current.Game = game129;
        try
        {
            var medDlg129 = (Dialog_MedicalDefaults)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MedicalDefaults));
            if (!UniversalConfigDialogRelay.TryCaptureSpectatorExposableSnapshot(medDlg129))
                throw new Exception("#491-U1: TryCaptureSpectatorExposableSnapshot must capture Dialog_MedicalDefaults");
            ps129.defaultCareForColonist = MedicalCareCategory.NoCare;
            ps129.defaultCareForPrisoner = MedicalCareCategory.NoMeds;

            var openWins129 = new List<Window> { tradeDlg129, modTradeDlg129, rechargeDlg129, medDlg129 };
            int closed129 = UniversalConfigDialogRelay.HandleLocalDemotedToSpectator(openWins129);
            if (closed129 != 4 || openWins129.Count != 0 ||
                ps129.defaultCareForColonist != MedicalCareCategory.Best ||
                ps129.defaultCareForPrisoner != MedicalCareCategory.HerbalOrWorse ||
                Math.Abs(rechargeGroup129.mechRechargeThresholds.min - 0.2f) > 0.001f ||
                Math.Abs(rechargeGroup129.mechRechargeThresholds.max - 0.8f) > 0.001f)
                throw new Exception($"#483-U1/#491-U1: HandleLocalDemotedToSpectator must close vanilla+modded trade/config dialogs and roll back MedicalDefaults & RechargeSettings (closed={closed129})");
        }
        finally
        {
            Current.Game = prevGame129;
        }

        // 130. #483-U2: TryExtractUniqueBoundWorldObject returns null for multi-WorldObject transfer dialogs (Caravan + non-core Outpost) and TransferableOneWay windows while allowing single non-core WorldObject dialogs.
        var singleWo130 = (TestCustomModWorldObject130)RuntimeHelpers.GetUninitializedObject(typeof(TestCustomModWorldObject130));
        var coreCaravan130 = (RimWorld.Planet.Caravan)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.Caravan));
        var dualWoWin130 = (TestDualWorldObjectTransferWindow130)RuntimeHelpers.GetUninitializedObject(typeof(TestDualWorldObjectTransferWindow130));
        dualWoWin130.Caravan = coreCaravan130;
        dualWoWin130.Outpost = singleWo130;
        var singleWoWin130 = (TestSingleWorldObjectConfigWindow130)RuntimeHelpers.GetUninitializedObject(typeof(TestSingleWorldObjectConfigWindow130));
        singleWoWin130.Outpost = singleWo130;
        var transferableWoWin130 = (TestTransferableWorldObjectWindow130)RuntimeHelpers.GetUninitializedObject(typeof(TestTransferableWorldObjectWindow130));
        transferableWoWin130.Outpost = singleWo130;
        transferableWoWin130.Transferables = new List<TransferableOneWay>();
        if (UniversalConfigDialogRelay.TryExtractUniqueBoundWorldObject(dualWoWin130) != null ||
            UniversalConfigDialogRelay.TryExtractUniqueBoundWorldObject(transferableWoWin130) != null ||
            !ReferenceEquals(UniversalConfigDialogRelay.TryExtractUniqueBoundWorldObject(singleWoWin130), singleWo130))
            throw new Exception("#483-U2: TryExtractUniqueBoundWorldObject must reject multi-WorldObject and TransferableOneWay dialogs while allowing single non-core WorldObject dialogs");

        // 131. #483-U3: Dialog_BillConfig SnapshotGlobalPanel captures non-core WorldComponent/GameComponent diffs on close (and skips emit for Spectators).
        var prevGame131 = Current.Game;
        var emitted131 = new List<(ColonyStateActionKind Kind, int Scope, string DefName)>();
        var prevEmit131 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, scope, defName, _) => emitted131.Add((kind, scope, defName));
        try
        {
            var world131 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            var modWc131 = new TestBillLinkedWorldComponent131(world131) { LinkCount = 1 };
            world131.components = new List<RimWorld.Planet.WorldComponent> { modWc131 };
            var game131 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            game131.components = new List<GameComponent>();
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(game131, new List<Map> { zMap });
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game131, world131);
            Current.Game = game131;

            var billDlg131 = (Dialog_BillConfig)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_BillConfig));
            typeof(UniversalConfigDialogRelay).GetMethod("SnapshotGlobalPanel", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { billDlg131 });
            modWc131.LinkCount = 2;
            UniversalConfigDialogRelay.FlushTrackedWindowDiffs(billDlg131, advanceBaseline: false);
            if (emitted131.Count != 1 || emitted131[0].Kind != ColonyStateActionKind.ModGlobalComponentScribe || emitted131[0].Scope != 1)
                throw new Exception($"#483-U3: Dialog_BillConfig global snapshot must flush WorldComponent edits on close (got {emitted131.Count})");
        }
        finally
        {
            Current.Game = prevGame131;
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit131;
        }

        // 132. #500-R1: CompHackable reflection targets & progress/autohack/hacked/lockout signature.
        if (typeof(CompHackable).GetField("lockedOutUntilTick", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int) ||
            typeof(CompHackable).GetField("lockedOutPermanently", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(CompHackable).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(float) ||
            typeof(CompHackable).GetField("hacked", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool) ||
            typeof(CompHackable).GetField("autohack", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool))
            throw new Exception("#500-R1: CompHackable private reflection targets must match RimWorld 1.7 layout");

        // 133. #500-R2: CompInteractable is syncable on Pawns and cooldownTicks/activeTicks/progress alter ComputeCoreVisualSignature.
        var interBldg133 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var interComp133 = (CompInteractableFoamTurret)RuntimeHelpers.GetUninitializedObject(typeof(CompInteractableFoamTurret));
        interComp133.parent = interBldg133;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(interBldg133, new List<ThingComp> { interComp133 });
        if (!ThingScribeSerializer.IsSyncablePawnInspectComp(interComp133))
            throw new Exception("#500-R2: CompInteractable must be accepted by IsSyncablePawnInspectComp");
        ulong interSigA = HostSyncPublisher.ComputeCoreVisualSignature(interBldg133);
        typeof(CompInteractable).GetField("cooldownTicks", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(interComp133, 600);
        ulong interSigB = HostSyncPublisher.ComputeCoreVisualSignature(interBldg133);
        interComp133.progress = 0.5f;
        ulong interSigC = HostSyncPublisher.ComputeCoreVisualSignature(interBldg133);
        if (interSigA == interSigB || interSigB == interSigC)
            throw new Exception("#500-R2: CompInteractable cooldownTicks & progress must alter ComputeCoreVisualSignature");

        // 134. #500-R3: CompCanBeDormant (building + Pawn inspect/vitals) & CompSendSignalOnCountdown & CompSendSignalOnMotion reflection/signature.
        var dormBldg134 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var dormComp134 = (CompCanBeDormant)RuntimeHelpers.GetUninitializedObject(typeof(CompCanBeDormant));
        var cdComp134 = (CompSendSignalOnCountdown)RuntimeHelpers.GetUninitializedObject(typeof(CompSendSignalOnCountdown));
        dormComp134.parent = dormBldg134;
        cdComp134.parent = dormBldg134;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dormBldg134, new List<ThingComp> { dormComp134, cdComp134 });
        if (!ThingScribeSerializer.IsSyncablePawnInspectComp(dormComp134))
            throw new Exception("#500-R3: CompCanBeDormant must be accepted by IsSyncablePawnInspectComp");
        ulong dormSigA = HostSyncPublisher.ComputeCoreVisualSignature(dormBldg134);
        dormComp134.wokeUpTick = 5000;
        ulong dormSigB = HostSyncPublisher.ComputeCoreVisualSignature(dormBldg134);
        cdComp134.ticksLeft = 1000;
        ulong dormSigC = HostSyncPublisher.ComputeCoreVisualSignature(dormBldg134);
        if (dormSigA == dormSigB || dormSigB == dormSigC ||
            typeof(CompSendSignalOnMotion).GetField("ticksUntilEnabled", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int))
            throw new Exception("#500-R3: CompCanBeDormant/CompSendSignalOnCountdown signature or CompSendSignalOnMotion reflection failed");

        // 135. #500-R4: CompSpawner, CompSpawnerPawn, and CompSpawnerHives countdowns alter ComputeCoreVisualSignature.
        var spBldg135 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var sp135 = (CompSpawner)RuntimeHelpers.GetUninitializedObject(typeof(CompSpawner));
        var spp135 = (CompSpawnerPawn)RuntimeHelpers.GetUninitializedObject(typeof(CompSpawnerPawn));
        var sph135 = (CompSpawnerHives)RuntimeHelpers.GetUninitializedObject(typeof(CompSpawnerHives));
        sp135.parent = spBldg135; spp135.parent = spBldg135; sph135.parent = spBldg135;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(spBldg135, new List<ThingComp> { sp135, spp135, sph135 });
        ulong spSig0 = HostSyncPublisher.ComputeCoreVisualSignature(spBldg135);
        typeof(CompSpawner).GetField("ticksUntilSpawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sp135, 1000);
        ulong spSig1 = HostSyncPublisher.ComputeCoreVisualSignature(spBldg135);
        spp135.nextPawnSpawnTick = 2000;
        ulong spSig2 = HostSyncPublisher.ComputeCoreVisualSignature(spBldg135);
        typeof(CompSpawnerHives).GetField("nextHiveSpawnTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sph135, 3000);
        ulong spSig3 = HostSyncPublisher.ComputeCoreVisualSignature(spBldg135);
        if (spSig0 == spSig1 || spSig1 == spSig2 || spSig2 == spSig3)
            throw new Exception("#500-R4: CompSpawner/CompSpawnerPawn/CompSpawnerHives must alter ComputeCoreVisualSignature");

        // 136. #500-R5: CompToxifier.pollutingProgressTicks & CompPlantHarmRadius.plantHarmAge alter ComputeCoreVisualSignature.
        var toxBldg136 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var tox136 = (CompToxifier)RuntimeHelpers.GetUninitializedObject(typeof(CompToxifier));
        var harm136 = (CompPlantHarmRadius)RuntimeHelpers.GetUninitializedObject(typeof(CompPlantHarmRadius));
        tox136.parent = toxBldg136; harm136.parent = toxBldg136;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(toxBldg136, new List<ThingComp> { tox136, harm136 });
        ulong toxSig0 = HostSyncPublisher.ComputeCoreVisualSignature(toxBldg136);
        typeof(CompToxifier).GetField("pollutingProgressTicks", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tox136, 1000);
        ulong toxSig1 = HostSyncPublisher.ComputeCoreVisualSignature(toxBldg136);
        typeof(CompPlantHarmRadius).GetField("plantHarmAge", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(harm136, 2400);
        ulong toxSig2 = HostSyncPublisher.ComputeCoreVisualSignature(toxBldg136);
        if (toxSig0 == toxSig1 || toxSig1 == toxSig2)
            throw new Exception("#500-R5: CompToxifier & CompPlantHarmRadius must alter ComputeCoreVisualSignature");

        // 137. #500-U1: RebindOpenIdeoUiReferences preserves Dialog_EditIdeoStyleItems editing Dialog_ReformIdeo.newIdeo draft while closing stale read-only views of deleted Ideos.
        var liveIdeo137 = new Ideo { id = 1371 };
        var draftNewIdeo137 = new Ideo { id = 1372 };
        var deletedIdeo137 = new Ideo { id = 1373 };
        var ideoMgr137 = new IdeoManager();
        ideoMgr137.Add(liveIdeo137);
        var reform137 = (Dialog_ReformIdeo)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ReformIdeo));
        typeof(Dialog_ReformIdeo).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(reform137, liveIdeo137);
        typeof(Dialog_ReformIdeo).GetField("newIdeo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(reform137, draftNewIdeo137);
        var styleDraft137 = (Dialog_EditIdeoStyleItems)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_EditIdeoStyleItems));
        typeof(Dialog_EditIdeoStyleItems).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(styleDraft137, draftNewIdeo137);
        typeof(Dialog_EditIdeoStyleItems).GetField("editMode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(styleDraft137, IdeoEditMode.Reform);
        var styleStale137 = (Dialog_EditIdeoStyleItems)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_EditIdeoStyleItems));
        typeof(Dialog_EditIdeoStyleItems).GetField("ideo", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(styleStale137, deletedIdeo137);
        typeof(Dialog_EditIdeoStyleItems).GetField("editMode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(styleStale137, IdeoEditMode.None);
        var wins137 = new List<Window> { reform137, styleDraft137, styleStale137 };
        ClientSyncApplier.ReconcileIdeoReferences(ideoMgr137, null, null, wins137);
        if (!wins137.Contains(reform137) || !wins137.Contains(styleDraft137) || wins137.Contains(styleStale137))
            throw new Exception("#500-U1: ReconcileIdeoReferences must preserve Dialog_EditIdeoStyleItems editing Dialog_ReformIdeo.newIdeo while closing stale IdeoEditMode.None views");

        // 138. #500-U2: IsSpectatorDemotionClosingWindow covers nested Ideo modals, gameplay mutation dialogs, Dialog_Rename<>, and Dialog_ManagePolicies<> while sparing read-only style viewer & Dialog_Options.
        var editPrecept138 = (Dialog_EditPrecept)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_EditPrecept));
        var styling138 = (Dialog_StylingStation)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_StylingStation));
        var xeno138 = (Dialog_CreateXenogerm)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_CreateXenogerm));
        var glower138 = (Dialog_GlowerColorPicker)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_GlowerColorPicker));
        var namePawn138 = (Dialog_NamePawn)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePawn));
        var renameZone138 = (Dialog_RenameZone)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_RenameZone));
        var manageApparel138 = (Dialog_ManageApparelPolicies)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_ManageApparelPolicies));
        var options138 = (Dialog_Options)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_Options));
        if (!UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(reform137) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(editPrecept138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(styleDraft137) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(styling138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(xeno138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(glower138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(namePawn138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(renameZone138) ||
            !UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(manageApparel138) ||
            UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(styleStale137) ||
            UniversalConfigDialogRelay.IsSpectatorDemotionClosingWindow(options138))
            throw new Exception("#500-U2: IsSpectatorDemotionClosingWindow coverage mismatch");

        // 139. #500-U3: RoyalTitlePermitWorker_CallShuttle caravan gizmo runs locally on Client (WorldTargeter) and ExecuteCaravanShuttleLaunch is registered in UniversalActionRelay.
        MethodInfo? shuttleLambda139 = null;
        Type? shuttleLambdaOwner139 = null;
        foreach (var nt in typeof(RoyalTitlePermitWorker_CallShuttle).GetNestedTypes(BindingFlags.NonPublic))
        {
            var m = nt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(mi => mi.ReturnType == typeof(void) && mi.GetParameters().Length == 0 && mi.Name.Contains("GetCaravanGizmos", StringComparison.Ordinal));
            if (m != null)
            {
                shuttleLambda139 = m;
                shuttleLambdaOwner139 = nt;
                break;
            }
        }
        if (shuttleLambda139 == null || shuttleLambdaOwner139 == null)
            throw new Exception("#500-U3: Expected compiler-generated GetCaravanGizmos action on RoyalTitlePermitWorker_CallShuttle");
        var shuttleCmd139 = new Command_Action
        {
            action = (Action)Delegate.CreateDelegate(typeof(Action), RuntimeHelpers.GetUninitializedObject(shuttleLambdaOwner139), shuttleLambda139)
        };
        if (!UniversalIntentPatches.IsLocalWorldGizmo(shuttleCmd139))
            throw new Exception("#500-U3: UniversalIntentPatches.IsLocalWorldGizmo must return true for RoyalTitlePermitWorker_CallShuttle caravan gizmo");
        UniversalActionRelay.RegisterAssemblyAttributes(typeof(RoyaltyAndAbilityRelaySync).Assembly);
        var execShuttle139 = typeof(RoyaltyAndAbilityRelaySync).GetMethod(nameof(RoyaltyAndAbilityRelaySync.ExecuteCaravanShuttleLaunch), BindingFlags.Static | BindingFlags.Public)!;
        string shuttleKey139 = UniversalRelayCodec.BuildMethodKey(execShuttle139);
        if (!regByKey122.Contains(shuttleKey139))
            throw new Exception("#500-U3: RoyaltyAndAbilityRelaySync.ExecuteCaravanShuttleLaunch must be registered in UniversalActionRelay");

        // 140. #518-R1: CompDeepDrill portionProgress & lastUsedTick alter ComputeCoreVisualSignature.
        var drillBldg140 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var drill140 = (CompDeepDrill)RuntimeHelpers.GetUninitializedObject(typeof(CompDeepDrill));
        drill140.parent = drillBldg140;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(drillBldg140, new List<ThingComp> { drill140 });
        ulong drillSig0 = HostSyncPublisher.ComputeCoreVisualSignature(drillBldg140);
        typeof(CompDeepDrill).GetField("portionProgress", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(drill140, 2500f);
        ulong drillSig1 = HostSyncPublisher.ComputeCoreVisualSignature(drillBldg140);
        if (drillSig0 == drillSig1 ||
            typeof(CompDeepDrill).GetField("lastUsedTick", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(int))
            throw new Exception("#518-R1: CompDeepDrill portionProgress must alter ComputeCoreVisualSignature and lastUsedTick must resolve");

        // 141. #518-R2: CompTransporter, CompLaunchable, and CompShuttle alter ComputeCoreVisualSignature.
        var podBldg141 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var tr141 = (CompTransporter)RuntimeHelpers.GetUninitializedObject(typeof(CompTransporter));
        var ln141 = (CompLaunchable)RuntimeHelpers.GetUninitializedObject(typeof(CompLaunchable));
        var sh141 = (CompShuttle)RuntimeHelpers.GetUninitializedObject(typeof(CompShuttle));
        tr141.parent = podBldg141; ln141.parent = podBldg141; sh141.parent = podBldg141;
        tr141.groupID = -1; tr141.massCapacityOverride = -1f; tr141.leftToLoad = new List<TransferableOneWay>();
        ln141.lastLaunchTick = -1;
        sh141.requiredItems = new List<ThingDefCount>(); sh141.requiredPawns = new List<Pawn>();
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(podBldg141, new List<ThingComp> { tr141, ln141, sh141 });
        ulong podSig0 = HostSyncPublisher.ComputeCoreVisualSignature(podBldg141);
        tr141.groupID = 42;
        ulong podSig1 = HostSyncPublisher.ComputeCoreVisualSignature(podBldg141);
        ln141.lastLaunchTick = 9000;
        ulong podSig2 = HostSyncPublisher.ComputeCoreVisualSignature(podBldg141);
        typeof(CompShuttle).GetField("autoload", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sh141, true);
        ulong podSig3 = HostSyncPublisher.ComputeCoreVisualSignature(podBldg141);
        if (podSig0 == podSig1 || podSig1 == podSig2 || podSig2 == podSig3 ||
            typeof(CompTransporter).GetField("notifiedCantLoadMore", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(bool))
            throw new Exception("#518-R2: CompTransporter/CompLaunchable/CompShuttle must alter ComputeCoreVisualSignature");

        // 142. #518-R3: CompHibernatable.endStartupTick alters ComputeCoreContainerAndHibernatableSignature.
        var hibBldg142 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var hib142 = (CompHibernatable)RuntimeHelpers.GetUninitializedObject(typeof(CompHibernatable));
        hib142.parent = hibBldg142;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(hibBldg142, new List<ThingComp> { hib142 });
        ulong hibSig0 = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(hibBldg142);
        typeof(CompHibernatable).GetField("endStartupTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hib142, 123456);
        ulong hibSig1 = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(hibBldg142);
        if (hibSig0 == hibSig1)
            throw new Exception("#518-R3: CompHibernatable.endStartupTick must alter ComputeCoreContainerAndHibernatableSignature");

        // 143. #518-R4: CompDeathrestBindable boundPawn & presenceTicks alter ComputeCoreVisualSignature.
        var drBldg143 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var dr143 = (CompDeathrestBindable)RuntimeHelpers.GetUninitializedObject(typeof(CompDeathrestBindable));
        dr143.parent = drBldg143;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(drBldg143, new List<ThingComp> { dr143 });
        ulong drSig0 = HostSyncPublisher.ComputeCoreVisualSignature(drBldg143);
        typeof(CompDeathrestBindable).GetField("boundPawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dr143, creep127);
        ulong drSig1 = HostSyncPublisher.ComputeCoreVisualSignature(drBldg143);
        dr143.presenceTicks = 1000;
        ulong drSig2 = HostSyncPublisher.ComputeCoreVisualSignature(drBldg143);
        if (drSig0 == drSig1 || drSig1 == drSig2)
            throw new Exception("#518-R4: CompDeathrestBindable boundPawn & presenceTicks must alter ComputeCoreVisualSignature");

        // 144. #518-R5: CompTerrainPump.progressTicks alters ComputeCoreVisualSignature.
        var tpBldg144 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var tp144 = (CompTerrainPump)RuntimeHelpers.GetUninitializedObject(typeof(CompTerrainPumpDry));
        tp144.parent = tpBldg144;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(tpBldg144, new List<ThingComp> { tp144 });
        ulong tpSig0 = HostSyncPublisher.ComputeCoreVisualSignature(tpBldg144);
        typeof(CompTerrainPump).GetField("progressTicks", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tp144, 1500);
        ulong tpSig1 = HostSyncPublisher.ComputeCoreVisualSignature(tpBldg144);
        if (tpSig0 == tpSig1)
            throw new Exception("#518-R5: CompTerrainPump.progressTicks must alter ComputeCoreVisualSignature");

        // 145. #518-U1: Dialog_NamePawn Cancel guard suppresses unchanged RenamePawn emission and ApplyRenamePawn clears babyNamingDeadline when IntParam == 1.
        var baby145 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        baby145.thingIDNumber = 14501;
        baby145.Name = new NameTriple("Alice", "Ali", "Smith");
        baby145.babyNamingDeadline = 50000;
        var nameDlg145 = (Dialog_NamePawn)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePawn));
        typeof(Dialog_NamePawn).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(nameDlg145, baby145);
        int emitCount145 = 0;
        int lastIntParam145 = -1;
        var prevEmit145 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, ip, _, _) =>
        {
            if (kind == ColonyStateActionKind.RenamePawn) { emitCount145++; lastIntParam145 = ip; }
        };
        try
        {
            RenameAndAnimalSync.CaptureNamePawnSnapshot(nameDlg145);
            RenameAndAnimalSync.HandleRenameDialogClose(nameDlg145, isClient: true);
            if (emitCount145 != 0)
                throw new Exception("#518-U1: Dialog_NamePawn Cancel (unchanged name/title/deadline) must NOT emit RenamePawn");
            RenameAndAnimalSync.CaptureNamePawnSnapshot(nameDlg145);
            baby145.Name = new NameTriple("Beth", "Bea", "Smith");
            baby145.babyNamingDeadline = -1;
            RenameAndAnimalSync.HandleRenameDialogClose(nameDlg145, isClient: true);
            if (emitCount145 != 1 || lastIntParam145 != 1)
                throw new Exception($"#518-U1: Accepting baby name must emit RenamePawn with IntParam=1 (count={emitCount145}, ip={lastIntParam145})");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit145;
        }

        // 146. #518-U2: ComputeAreasSignature reacts to Area label, color, and equal-count cell shifts (e.g. Invert()).
        var map146 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        typeof(Map).GetField("info", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(map146, new MapInfo { Size = new IntVec3(4, 1, 4) });
        map146.cellIndices = new CellIndices(map146);
        var am146 = new AreaManager(map146);
        var area146 = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        area146.areaManager = am146;
        area146.ID = 146;
        var areaGrid146 = new BoolGrid(map146);
        typeof(Area).GetField("innerGrid", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(area146, areaGrid146);
        typeof(Area_Allowed).GetField("labelInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(area146, "AreaA");
        typeof(Area_Allowed).GetField("colorInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(area146, new UnityEngine.Color(1f, 0f, 0f, 1f));
        areaGrid146.Set(new IntVec3(0, 0, 0), true);
        typeof(AreaManager).GetField("areas", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(am146, new List<Area> { area146 });
        ulong amSig0 = HostSyncPublisher.ComputeAreasSignature(am146);
        area146.SetLabel("AreaB");
        ulong amSig1 = HostSyncPublisher.ComputeAreasSignature(am146);
        area146.SetColor(new UnityEngine.Color(0f, 1f, 0f, 1f));
        ulong amSig2 = HostSyncPublisher.ComputeAreasSignature(am146);
        areaGrid146.Set(new IntVec3(0, 0, 0), false);
        areaGrid146.Set(new IntVec3(1, 0, 0), true);
        ulong amSig3 = HostSyncPublisher.ComputeAreasSignature(am146);
        if (amSig0 == amSig1 || amSig1 == amSig2 || amSig2 == amSig3)
            throw new Exception("#518-U2: ComputeAreasSignature must react to label, color, and equal-count cell shifts");

        // 147. #518-U3/#527-U1 & #518-U4: Spectator OutfitDatabase rollback uses "apparel" key (not "outfit") and rebinds pawn policy; LastClientHost/Port & AreaDrawerField exist.
        var prevGame147 = Current.Game;
        var prevWorld147 = typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic);
        try
        {
            var game147 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var world147 = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            world147.worldPawns = new RimWorld.Planet.WorldPawns();
            prevWorld147!.SetValue(game147, world147);
            var outfitDb147 = (OutfitDatabase)RuntimeHelpers.GetUninitializedObject(typeof(OutfitDatabase));
            var oldPol147 = new ApparelPolicy(1471, "OldPolicy");
            var newPol147 = new ApparelPolicy(1471, "LivePolicy");
            typeof(OutfitDatabase).GetField("outfits", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(outfitDb147, new List<ApparelPolicy> { newPol147 });
            game147.outfitDatabase = outfitDb147;
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(game147, new List<Map>());
            var pawn147 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            pawn147.thingIDNumber = 14701;
            pawn147.outfits = new Pawn_OutfitTracker(pawn147);
            typeof(Pawn_OutfitTracker).GetField("curApparelPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(pawn147.outfits, oldPol147);
            typeof(RimWorld.Planet.WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(world147.worldPawns, new HashSet<Pawn> { pawn147 });
            Current.Game = game147;
            int rebound147 = ClientSyncApplier.ReconcilePawnPolicyReferences("apparel");
            if (rebound147 != 1 || !ReferenceEquals(
                    typeof(Pawn_OutfitTracker).GetField("curApparelPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pawn147.outfits),
                    newPol147))
                throw new Exception($"#527-U1: ReconcilePawnPolicyReferences(\"apparel\") must rebind pawn policy (rebound={rebound147})");
        }
        finally
        {
            Current.Game = prevGame147;
        }
        if (ClientSyncApplier.AreaDrawerField == null ||
            typeof(HostSyncPublisher).GetField("BoolGridArrField", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) == null ||
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.LastClientHost), BindingFlags.Static | BindingFlags.Public) == null ||
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.LastClientPort), BindingFlags.Static | BindingFlags.Public) == null)
            throw new Exception("#518-U3/#518-U4/#527-R1: Expected AreaDrawerField, BoolGridArrField, and RimCoopSession.LastClientHost/LastClientPort");

        // 148. #518-L1: RegisterExposable uses per-window open baseline (afterHash != beforeHash) so stale LastConfigHash never swallows deletions/reverts; ResetSessionTracking clears LastConfigHash.
        var comp148 = new TestBillLinkedWorldComponent131((RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World))) { LinkCount = 1 };
        // Case 120 registers a different resolver for its own window type. Both dispatchers use the first match.
        var win148 = (TestPolicyWindow148)RuntimeHelpers.GetUninitializedObject(typeof(TestPolicyWindow148));
        win148.Target = comp148;
        int emits148 = 0;
        var prevEmit148 = UniversalConfigDialogRelay.TestEmitOverride;
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, _, defName, _) =>
        {
            if (kind == ColonyStateActionKind.PolicyDatabaseScribe && defName == "test148")
                emits148++;
        };
        try
        {
            UniversalConfigDialogRelay.RegisterExposable<TestPolicyWindow148>("Test148Exposable", w =>
                (-1, w.Target, ColonyStateActionKind.PolicyDatabaseScribe, "test148"));

            // Seed stale LastConfigHash with state LinkCount=1
            ThingScribeSerializer.TrySerializeExposable(comp148, out string xmlState1);
            UniversalConfigDialogRelay.RecordAppliedConfigHash(ColonyStateActionKind.PolicyDatabaseScribe, -1, "test148", xmlState1);

            // Simulate user opening dialog when state is LinkCount=2, deleting back to LinkCount=1, and closing.
            comp148.LinkCount = 2;
            UniversalConfigDialogRelay.CaptureExposableOpenBaseline(win148);
            comp148.LinkCount = 1;
            UniversalConfigDialogRelay.DispatchWindowCloseForTest(win148, isClient: true);
            if (emits148 != 1)
                throw new Exception($"#518-L1: Closing RegisterExposable dialog back to stale LastConfigHash must still emit when afterHash != beforeHash (emits={emits148})");

            // Opening and closing unchanged MUST NOT emit.
            UniversalConfigDialogRelay.CaptureExposableOpenBaseline(win148);
            UniversalConfigDialogRelay.DispatchWindowCloseForTest(win148, isClient: true);
            if (emits148 != 1)
                throw new Exception($"#518-L1: Closing unchanged RegisterExposable dialog must not emit (emits={emits148})");

            // ResetSessionTracking must clear LastConfigHash cleanly (no fallback suppression after reload).
            UniversalConfigDialogRelay.ResetSessionTracking();
            UniversalConfigDialogRelay.DispatchWindowCloseForTest(win148, isClient: true);
            if (emits148 != 2)
                throw new Exception($"#518-L1: ResetSessionTracking must clear LastConfigHash so post-reload emit is not suppressed (emits={emits148})");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = prevEmit148;
            var chKey148 = (System.Collections.IDictionary)typeof(UniversalConfigDialogRelay).GetField("CloseHandlersByKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            if (chKey148.Contains("Test148Exposable"))
            {
                var fn = chKey148["Test148Exposable"];
                chKey148.Remove("Test148Exposable");
                ((System.Collections.IList)typeof(UniversalConfigDialogRelay).GetField("CloseHandlers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Remove(fn);
            }
        }

        // 149. #545-U1: IsUnsafeMirrorEditorWindowType blocks mutating LudeonTK debug windows while allowing read-only Log/Inspector; TryClearMirrorDevPalette clears devPalette on Mirror Client only.
        if (!UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.Dialog_Debug)) ||
            !UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.Dialog_DevPalette)) ||
            !UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.Dialog_DebugOptionListLister)) ||
            !UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.EditWindow_TweakValues)) ||
            UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.EditWindow_Log)) ||
            UniversalWindowSideEffectRelay.IsUnsafeMirrorEditorWindowType(typeof(LudeonTK.EditWindow_DebugInspector)))
            throw new Exception("#545-U1: IsUnsafeMirrorEditorWindowType must block mutating LudeonTK debug windows and preserve read-only Log/Inspector");
        bool prevDevPalette149 = DebugSettings.devPalette;
        try
        {
            DebugSettings.devPalette = true;
            if (MirrorClientPatches.TryClearMirrorDevPalette(isCurrentGameMirror: false, isApplyingRemote: false) || !DebugSettings.devPalette)
                throw new Exception("#545-U1: TryClearMirrorDevPalette must not mutate Host/singleplayer");
            if (!MirrorClientPatches.TryClearMirrorDevPalette(isCurrentGameMirror: true, isApplyingRemote: false) || DebugSettings.devPalette)
                throw new Exception("#545-U1: TryClearMirrorDevPalette must disable DebugSettings.devPalette on Mirror Client");
        }
        finally
        {
            DebugSettings.devPalette = prevDevPalette149;
        }

        // 150. #545-R1..R3: Stance_Warmup.drawAimPie (bool) sets bit 0x04 in TrackAndEmitPawnAimStance; CompColorable alters held gear hash; Fire.fireSize & CompFireOverlayBase.startedGrowingAtTick alter ComputeCoreVisualSignature.
        var warmup150 = (Stance_Warmup)RuntimeHelpers.GetUninitializedObject(typeof(Stance_Warmup));
        warmup150.ticksLeft = 60;
        var drawAimPieField150 = typeof(Stance_Warmup).GetField("drawAimPie", BindingFlags.Instance | BindingFlags.NonPublic)!;
        drawAimPieField150.SetValue(warmup150, true);
        if (drawAimPieField150.FieldType != typeof(bool) || !(drawAimPieField150.GetValue(warmup150) is true))
            throw new Exception("#545-R1: Stance_Warmup.drawAimPie must be bool=true");

        var aimPawn150 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        aimPawn150.thingIDNumber = 15001;
        var stances150 = new Pawn_StanceTracker(aimPawn150);
        stances150.curStance = warmup150;
        aimPawn150.stances = stances150;
        var map150 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map150.uniqueID = 150;
        var pub150 = new HostSyncPublisher();
        var prevShouldPublish150 = typeof(HostSyncPublisher).GetProperty("ShouldPublish", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        typeof(HostSyncPublisher).GetMethod("TrackAndEmitPawnAimStance", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(pub150, new object[] { map150, aimPawn150 });
        var lastAim150 = (System.Collections.IDictionary)typeof(HostSyncPublisher).GetField("_lastPawnAimStances", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pub150)!;
        if (!lastAim150.Contains(15001))
            throw new Exception("#545-R1: TrackAndEmitPawnAimStance must record active warmup in _lastPawnAimStances");
        var aimTuple150 = lastAim150[15001]!;
        byte aimFlags150 = (byte)aimTuple150.GetType().GetField("Item2")!.GetValue(aimTuple150)!;
        if ((aimFlags150 & 4) == 0)
            throw new Exception($"#545-R1: PawnAimStance flags must include drawAimPie bit 0x04 (flags={aimFlags150})");

        // #545-R2: MixHeldGearItemComps includes CompColorable Active/Color/DesiredColor.
        var shirt150 = (Apparel)RuntimeHelpers.GetUninitializedObject(typeof(Apparel));
        shirt150.def = new ThingDef { defName = "Shirt150", graphicData = new GraphicData { color = UnityEngine.Color.white } };
        var colComp150 = (CompColorable)RuntimeHelpers.GetUninitializedObject(typeof(CompColorable));
        colComp150.parent = shirt150;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(shirt150, new List<ThingComp> { colComp150 });
        var mixGear150 = typeof(HostSyncPublisher).GetMethod("MixHeldGearItemComps", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] args150 = { 14695981039346656037uL, shirt150 };
        mixGear150.Invoke(null, args150);
        ulong gearH0 = (ulong)args150[0]!;
        typeof(CompColorable).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(colComp150, true);
        typeof(CompColorable).GetField("color", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(colComp150, new UnityEngine.Color(0.2f, 0.8f, 0.4f, 1f));
        args150[0] = 14695981039346656037uL;
        mixGear150.Invoke(null, args150);
        ulong gearH1 = (ulong)args150[0]!;
        colComp150.DesiredColor = new UnityEngine.Color(0.9f, 0.1f, 0.1f, 1f);
        args150[0] = 14695981039346656037uL;
        mixGear150.Invoke(null, args150);
        ulong gearH2 = (ulong)args150[0]!;
        if (gearH0 == gearH1 || gearH1 == gearH2)
            throw new Exception("#545-R2: MixHeldGearItemComps must react to CompColorable Active, Color, and DesiredColor");

        // #545-R3: Fire.fireSize & CompFireOverlayBase.startedGrowingAtTick alter ComputeCoreVisualSignature.
        var fire150 = (Fire)RuntimeHelpers.GetUninitializedObject(typeof(Fire));
        fire150.fireSize = 0.2f;
        ulong fireSig150A = HostSyncPublisher.ComputeCoreVisualSignature(fire150);
        fire150.fireSize = 1.4f;
        ulong fireSig150B = HostSyncPublisher.ComputeCoreVisualSignature(fire150);
        var torch150 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        var fo150 = (CompFireOverlay)RuntimeHelpers.GetUninitializedObject(typeof(CompFireOverlay));
        fo150.parent = torch150;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(torch150, new List<ThingComp> { fo150 });
        typeof(CompFireOverlayBase).GetField("startedGrowingAtTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fo150, -1);
        ulong torchSig150A = HostSyncPublisher.ComputeCoreVisualSignature(torch150);
        typeof(CompFireOverlayBase).GetField("startedGrowingAtTick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fo150, 12345);
        ulong torchSig150B = HostSyncPublisher.ComputeCoreVisualSignature(torch150);
        if (fireSig150A == fireSig150B || torchSig150A == torchSig150B)
            throw new Exception("#545-R3: Fire.fireSize and CompFireOverlayBase.startedGrowingAtTick must alter ComputeCoreVisualSignature");

        // 151. #556-U2: QuestsWindow_DoDismissButton_Postfix reverts quest.dismissed / quest.hiddenInUI when Client send fails (disconnected / not ready).
        var quest151 = new Quest { id = 15101, dismissed = false, hiddenInUI = false };
        var stateType151 = typeof(WorldEventSync).GetNestedType("QuestDismissBeforeState", BindingFlags.NonPublic)!;
        var before151 = Activator.CreateInstance(stateType151, new object?[] { quest151, false, false })!;
        quest151.dismissed = true;
        quest151.hiddenInUI = true;
        var prevMirrorGame151 = typeof(MirrorWorldBootstrap).GetField("_mirrorGame", BindingFlags.Static | BindingFlags.NonPublic);
        var prevGame151 = Current.Game;
        try
        {
            var game151 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            Current.Game = game151;
            prevMirrorGame151?.SetValue(null, game151);
            var postfix151 = typeof(WorldEventSync).GetMethod("QuestsWindow_DoDismissButton_Postfix", BindingFlags.Static | BindingFlags.NonPublic)!;
            postfix151.Invoke(null, new[] { before151 });
            if (MirrorWorldBootstrap.IsCurrentGameMirror && (quest151.dismissed || quest151.hiddenInUI))
                throw new Exception("#556-U2: QuestsWindow_DoDismissButton_Postfix must revert dismissed/hiddenInUI when Client send fails or Spectator");
        }
        finally
        {
            prevMirrorGame151?.SetValue(null, null);
            Current.Game = prevGame151;
        }
    }

    private enum TestDesMode { Default = 0, Alt = 2 }
    [Flags]
    private enum TestUlongDesFlags : ulong { None = 0UL, TopBit = 1UL << 63 }

    private sealed class TestAvailableVerb56 : Verb
    {
        public TestAvailableVerb56(VerbProperties props)
        {
            verbProps = props;
        }
        public override bool Available() => true;
        protected override bool TryCastShot() => true;
    }

    private sealed class TestStatefulModDesignator : Designator
    {
        public bool Adding = true;
        public int Brightness = 0;
        public TestDesMode Mode = TestDesMode.Default;
        public TestUlongDesFlags HighBits = TestUlongDesFlags.None;
        public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;
    }

    private sealed class TestGizmoZoneData : IExposable
    {
        public bool Flag;
        public Command_Action? RuntimeGizmo;
        public int UpdateGizmosCalls;
        private void UpdateGizmos() => UpdateGizmosCalls++;
        public void ExposeData() => Scribe_Values.Look(ref Flag, "flag", false);
    }

    private sealed class TestGizmoMapComponent : MapComponent
    {
        public Dictionary<int, TestGizmoZoneData> Entries = new();
        public int FinalizeInitCalls;
        public TestGizmoMapComponent(Map map) : base(map) { }
        public override void ExposeData() => Scribe_Collections.Look(ref Entries, "entries", LookMode.Value, LookMode.Deep);
        public override void FinalizeInit()
        {
            FinalizeInitCalls++;
            foreach (var v in Entries.Values)
                v.RuntimeGizmo ??= new Command_Action();
        }
    }

    private sealed class TestModHediffComp : HediffComp { }

    private sealed class TestInteractiveGizmoCommand : Command
    {
        public override GizmoResult GizmoOnGUI(UnityEngine.Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
        {
            if (UnityEngine.Event.current != null && UnityEngine.Event.current.button == 1)
                return new GizmoResult(GizmoState.Clear);
            return base.GizmoOnGUI(topLeft, maxWidth, parms);
        }
    }

    private sealed class TestVisualOnlyGizmoCommand : Command
    {
        public override GizmoResult GizmoOnGUI(UnityEngine.Vector2 topLeft, float maxWidth, GizmoRenderParms parms) =>
            base.GizmoOnGUI(topLeft, maxWidth, parms);
    }

    private sealed class TestModOwnerWindow : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestDraggableModHud : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestMiniMapHud : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestPassiveEventHud : Window
    {
        public TestPassiveEventHud()
        {
            layer = WindowLayer.GameUI;
            forcePause = false;
            absorbInputAroundWindow = false;
            closeOnAccept = false;
            closeOnCancel = false;
            draggable = false;
            doCloseX = false;
            resizeable = false;
        }
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestReadOnlyReverseDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 loc) => false;
        public override AcceptanceReport CanDesignateThing(Thing t) => true;
        public override void DesignateThing(Thing t) => Find.Selector.Select(t);
    }

    private sealed class TestMutatingReverseDesignator : Designator
    {
        public override AcceptanceReport CanDesignateCell(IntVec3 loc) => false;
        public override AcceptanceReport CanDesignateThing(Thing t) => true;
        public override void DesignateThing(Thing t) => t.Destroy();
    }

    private sealed class TestInstanceFieldMutatorWithCameraJump
    {
        public int MutatedCount;
        public void MutateAndJump()
        {
            MutatedCount++;
            CameraJumper.TryJump(RimWorld.Planet.GlobalTargetInfo.Invalid);
        }
    }

    private sealed class TestRecalcSituationalThought76 : Thought_Situational
    {
        public int RecalcCount;
        protected override ThoughtState CurrentStateInternal()
        {
            RecalcCount++;
            return ThoughtState.ActiveAtStage(0);
        }
    }

    private sealed class TestPostponeChoiceLetter : ChoiceLetter
    {
        public override IEnumerable<DiaOption> Choices
        {
            get
            {
                yield return new DiaOption("Postpone") { action = null, resolveTree = true };
            }
        }
    }

    private sealed class TestCountingSkyOverlay87 : SkyOverlay
    {
        public int TickCount;
        public float LastLerp;
        public override void TickOverlay(Map map, float lerpFactor)
        {
            TickCount++;
            LastLerp = lerpFactor;
        }
        public override void DrawOverlay(Map map) { }
        public override void SetOverlayColor(UnityEngine.Color color) { }
    }

    private sealed class TestOverlayGameCondition87 : GameCondition
    {
        private readonly List<SkyOverlay> _overlays;
        public TestOverlayGameCondition87(List<SkyOverlay> overlays) => _overlays = overlays;
        public override List<SkyOverlay> SkyOverlays(Map map) => _overlays;
    }

    private sealed class TestTraverseMpBootstrap107
    {
        public TestTraverseMpBootstrap107()
        {
            HarmonyLib.Traverse.Create(typeof(object))
                .Method("RegisterSyncMethod", new[] { typeof(Type), typeof(string), typeof(object[]) })
                .GetValue(new object?[] { typeof(TestTraverseMpBootstrap107), nameof(SetSelfTendTest), null });
        }

        public static void SetSelfTendTest(Pawn pawn, bool value)
        {
            if (pawn?.playerSettings != null)
                pawn.playerSettings.selfTend = value;
        }
    }

    private sealed class TestDeepCheatEditorWindow114 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) => TestDeepCheatPanel114.DrawSelectedTab();
    }

    private static class TestDeepCheatPanel114
    {
        public static Action? LastCallback;
        public static void DrawSelectedTab() => DrawButtons();
        private static void DrawButtons() => LastCallback = BeginTeleportCallback;
        private static void BeginTeleportCallback() => DispatchTool();
        private static void DispatchTool() => SetDebugTool();
        private static void SetDebugTool() => LudeonTK.DebugTools.curTool = null;
    }

    private sealed class TestSafeNestedModWindow114 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) => TestSafeNestedPanel114.DrawSelectedTab();
    }

    private static class TestSafeNestedPanel114
    {
        public static Action? LastCallback;
        public static int Counter;
        public static void DrawSelectedTab() => DrawButtons();
        private static void DrawButtons() => LastCallback = IncrementCallback;
        private static void IncrementCallback() => DispatchIncrement();
        private static void DispatchIncrement() => DoIncrement();
        private static void DoIncrement() => Counter++;
    }

    private sealed class TestInteractiveTradeable119 : Tradeable
    {
        private readonly ThingDef _def;
        public TestInteractiveTradeable119(ThingDef def, List<Thing> colony, List<Thing> trader)
        {
            _def = def;
            thingsColony = colony;
            thingsTrader = trader;
        }
        public override ThingDef ThingDef => _def;
        public override bool Interactive => true;
        public override bool IsCurrency => false;
        public override int GetMinimumToTransfer() => -thingsColony.Sum(t => t.stackCount);
        public override int GetMaximumToTransfer() => thingsTrader.Sum(t => t.stackCount);
    }

    private sealed class TestCurrencyTradeable119 : Tradeable
    {
        private readonly ThingDef _def;
        public TestCurrencyTradeable119(ThingDef def, List<Thing> colony)
        {
            _def = def;
            thingsColony = colony;
            thingsTrader = new List<Thing>();
        }
        public override ThingDef ThingDef => _def;
        public override bool IsCurrency => true;
    }

    private sealed class TestSpectatorExposableWindow120 : Window
    {
        public IExposable? Target;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestPolicyWindow148 : Window
    {
        public IExposable? Target;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestModDynamicDef121 : Def { }

    private sealed class TestModDynamicDefWindow121 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) => DefDatabase<TestModDynamicDef121>.Add((TestModDynamicDef121)null!);
    }

    private sealed class TestTimeAssignmentDefWindow121 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) => DefDatabase<TimeAssignmentDef>.Add((TimeAssignmentDef)null!);
    }

    private sealed class TestDynamicDefWorldComponent121 : RimWorld.Planet.WorldComponent
    {
        public TestDynamicDefWorldComponent121(RimWorld.Planet.World world) : base(world) { }
        public override void FinalizeInit(bool fromLoad) => DefDatabase<TimeAssignmentDef>.Add((TimeAssignmentDef)null!);
    }

    private sealed class TestCoreDefMutatingWindow121 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) => DefDatabase<ThingDef>.Add((ThingDef)null!);
    }

    private static class TestMapSelectedBridge122
    {
        public static int LastCount;
        public static void EjectItem(Thing item, int count) => LastCount = count;
    }

    private sealed class TestCustomModWorldObject130 : RimWorld.Planet.WorldObject { }

    private sealed class TestDualWorldObjectTransferWindow130 : Window
    {
        public RimWorld.Planet.Caravan? Caravan;
        public TestCustomModWorldObject130? Outpost;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestSingleWorldObjectConfigWindow130 : Window
    {
        public TestCustomModWorldObject130? Outpost;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestTransferableWorldObjectWindow130 : Window
    {
        public TestCustomModWorldObject130? Outpost;
        public List<TransferableOneWay>? Transferables;
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }

    private sealed class TestBillLinkedWorldComponent131 : RimWorld.Planet.WorldComponent
    {
        public int LinkCount;
        public TestBillLinkedWorldComponent131(RimWorld.Planet.World world) : base(world) { }
        public override void ExposeData() => Scribe_Values.Look(ref LinkCount, "linkCount", 0);
    }

    internal static void T6_01_SinglePassCrossRefSanitization()
    {
        var idsReadField = typeof(LoadIDsWantedBank).GetField("idsRead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var idListsReadField = typeof(LoadIDsWantedBank).GetField("idListsRead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var idRecordType = typeof(LoadIDsWantedBank).GetNestedType("IdRecord", BindingFlags.NonPublic)!;
        var idListRecordType = typeof(LoadIDsWantedBank).GetNestedType("IdListRecord", BindingFlags.NonPublic)!;
        var recTargetLoadIdField = idRecordType.GetField("targetLoadID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var recTargetTypeField = idRecordType.GetField("targetType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var listTargetLoadIdsField = idListRecordType.GetField("targetLoadIDs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var dirField = typeof(CrossRefHandler).GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var byLoadIdField = typeof(LoadedObjectDirectory).GetField("allObjectsByLoadID", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var directRelsField = typeof(Pawn_RelationsTracker).GetField("directRelations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var prefixMethod = typeof(TolerantMirrorScribePatches).GetMethod("CrossRefHandler_ResolveAllCrossReferences_Prefix", BindingFlags.Static | BindingFlags.NonPublic)!;
        var finalizerMethod = typeof(TolerantMirrorScribePatches).GetMethod("CrossRefHandler_ResolveAllCrossReferences_Finalizer", BindingFlags.Static | BindingFlags.NonPublic)!;

        object MakeIdRecord(string loadId, Type targetType)
        {
            object rec = Activator.CreateInstance(idRecordType)!;
            recTargetLoadIdField.SetValue(rec, loadId);
            recTargetTypeField.SetValue(rec, targetType);
            return rec;
        }

        object MakeIdListRecord(List<string> loadIds)
        {
            object rec = Activator.CreateInstance(idListRecordType)!;
            listTargetLoadIdsField.SetValue(rec, loadIds);
            return rec;
        }

        string ReadId(System.Collections.IDictionary ids, object key) =>
            (string)recTargetLoadIdField.GetValue(ids[key]!)!;

        // --- Test 1: Same Scribe batch cleans only once (2x -> 1x visit count & allocation tracking) ---
        ThingScribeSerializer.ResetCrossRefSanitizationDiagnostics();
        ThingScribeSerializer.ClearCrossRefSanitizationStamp();
        using (var scope = ThingScribeSerializer.BeginCrossRefBatchScope(ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental))
        {
            var crh = new CrossRefHandler();
            var ids = (System.Collections.IDictionary)idsReadField.GetValue(crh.loadIDs)!;
            var idLists = (System.Collections.IDictionary)idListsReadField.GetValue(crh.loadIDs)!;
            var dir = (LoadedObjectDirectory)dirField.GetValue(crh)!;
            var byLoadId = (Dictionary<string, ILoadReferenceable>)byLoadIdField.GetValue(dir)!;

            var livePawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            livePawn.thingIDNumber = 1001;
            livePawn.def = new ThingDef { defName = "Human" };
            byLoadId[livePawn.GetUniqueLoadID()] = livePawn;

            var ownerObj = (TestBillLinkedWorldComponent131)RuntimeHelpers.GetUninitializedObject(typeof(TestBillLinkedWorldComponent131));
            var kLive = ((IExposable)ownerObj, "liveRef");
            var kDangling = ((IExposable)ownerObj, "danglingRef");
            var kList = ((IExposable)ownerObj, "refList");
            ids[kLive] = MakeIdRecord(livePawn.GetUniqueLoadID(), typeof(Pawn));
            ids[kDangling] = MakeIdRecord("Thing_Human99999", typeof(Pawn));
            idLists[kList] = MakeIdListRecord(new List<string> { livePawn.GetUniqueLoadID(), "Thing_Human88888", livePawn.GetUniqueLoadID() });

            int firstCleaned = ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                crh,
                includeMirrorPolicies: true,
                mode: ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental);
            var statsAfterFirst = ThingScribeSerializer.GetCrossRefSanitizationStats();

            // Simulate ResolveAllCrossReferences prefix running in the same batch while tolerant mirror mode is active.
            using var mirrorScope = TolerantMirrorScribePatches.EnterMirrorScribeScope();
            prefixMethod.Invoke(null, [crh]);
            int secondCleaned = ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                crh,
                includeMirrorPolicies: true,
                mode: ThingScribeSerializer.CrossRefBatchMode.StandaloneTolerant);
            var statsAfterSecond = ThingScribeSerializer.GetCrossRefSanitizationStats();

            if (firstCleaned != 2 || secondCleaned != 0)
                throw new Exception($"T6-01 single-pass cleaned count mismatch: first={firstCleaned}, second={secondCleaned}");
            if (statsAfterFirst.PassCount != 1 || statsAfterSecond.PassCount != 1)
                throw new Exception($"T6-01 expected exactly 1 pass, got {statsAfterFirst.PassCount} -> {statsAfterSecond.PassCount}");
            if (statsAfterSecond.SingleRefVisitCount != 2 || statsAfterSecond.ListRefVisitCount != 1 || statsAfterSecond.ListItemVisitCount != 3)
                throw new Exception($"T6-01 expected 1x visits (single=2, list=1, items=3), got single={statsAfterSecond.SingleRefVisitCount}, list={statsAfterSecond.ListRefVisitCount}, items={statsAfterSecond.ListItemVisitCount}");
            if (statsAfterSecond.SkippedDuplicatePassCount < 2)
                throw new Exception($"T6-01 expected duplicate prefix/second call to be skipped, skipped={statsAfterSecond.SkippedDuplicatePassCount}");
            if (statsAfterFirst.LastMode != ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental || statsAfterFirst.LastAllocationDeltaBytes < 0)
                throw new Exception($"T6-01 unexpected stats mode={statsAfterFirst.LastMode}, alloc={statsAfterFirst.LastAllocationDeltaBytes}");

            scope.MarkSucceeded();
        }

        // --- Test 2: Same-batch forward references are NOT wrongly removed ---
        ThingScribeSerializer.ResetCrossRefSanitizationDiagnostics();
        ThingScribeSerializer.ClearCrossRefSanitizationStamp();
        using (var scope = ThingScribeSerializer.BeginCrossRefBatchScope(ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental))
        {
            var crh = new CrossRefHandler();
            var ids = (System.Collections.IDictionary)idsReadField.GetValue(crh.loadIDs)!;
            var idLists = (System.Collections.IDictionary)idListsReadField.GetValue(crh.loadIDs)!;

            var forwardPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            forwardPawn.thingIDNumber = 2002;
            forwardPawn.def = new ThingDef { defName = "Human" };

            var forwardFac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            forwardFac.loadID = 202;

            var forwardRel = new DirectPawnRelation { otherPawn = null };
            var relTracker = (Pawn_RelationsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_RelationsTracker));
            directRelsField.SetValue(relTracker, new List<DirectPawnRelation> { forwardRel });

            var forwardSocial = (Thought_MemorySocial)RuntimeHelpers.GetUninitializedObject(typeof(Thought_MemorySocial));
            var memHandler = (MemoryThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(MemoryThoughtHandler));
            typeof(MemoryThoughtHandler).GetField("memories", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(memHandler, new List<Thought_Memory> { forwardSocial });

            var owner = (TestBillLinkedWorldComponent131)RuntimeHelpers.GetUninitializedObject(typeof(TestBillLinkedWorldComponent131));
            var kRel = ((IExposable)forwardRel, "otherPawn");
            var kSocial = ((IExposable)forwardSocial, "otherPawn");
            var kFac = ((IExposable)owner, "faction");
            var kList = ((IExposable)owner, "refs");

            ids[kRel] = MakeIdRecord(forwardPawn.GetUniqueLoadID(), typeof(Pawn));
            ids[kSocial] = MakeIdRecord(forwardPawn.GetUniqueLoadID(), typeof(Pawn));
            ids[kFac] = MakeIdRecord(forwardFac.GetUniqueLoadID(), typeof(Faction));
            var listIds = new List<string> { forwardPawn.GetUniqueLoadID(), forwardFac.GetUniqueLoadID() };
            idLists[kList] = MakeIdListRecord(listIds);

            // Targets appear later in crossReferencingExposables (NOT in loadedObjectDirectory yet).
            crh.crossReferencingExposables.Add(relTracker);
            crh.crossReferencingExposables.Add(forwardRel);
            crh.crossReferencingExposables.Add(memHandler);
            crh.crossReferencingExposables.Add(forwardSocial);
            crh.crossReferencingExposables.Add(forwardPawn);
            crh.crossReferencingExposables.Add(forwardFac);

            int cleaned = ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                crh,
                includeMirrorPolicies: true,
                mode: ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental);

            if (cleaned != 0)
                throw new Exception($"T6-01 forward refs must not be removed/nulled, cleaned={cleaned}");
            if (((List<DirectPawnRelation>)directRelsField.GetValue(relTracker)!).Count != 1)
                throw new Exception("T6-01 forward DirectPawnRelation was wrongly pruned");
            if (memHandler.Memories.Count != 1)
                throw new Exception("T6-01 forward Thought_MemorySocial was wrongly pruned");
            if (ReadId(ids, kFac) != forwardFac.GetUniqueLoadID() || listIds[0] != forwardPawn.GetUniqueLoadID() || listIds[1] != forwardFac.GetUniqueLoadID())
                throw new Exception("T6-01 forward ordinary/list refs were wrongly altered");

            scope.MarkSucceeded();
        }

        // --- Test 3: Dangling kin/social memories removed; ordinary dangling refs nulled; list order stable; no re-inserted LogEntry key for pruned parent ---
        ThingScribeSerializer.ResetCrossRefSanitizationDiagnostics();
        ThingScribeSerializer.ClearCrossRefSanitizationStamp();
        using (var scope = ThingScribeSerializer.BeginCrossRefBatchScope(ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental))
        {
            var crh = new CrossRefHandler();
            var ids = (System.Collections.IDictionary)idsReadField.GetValue(crh.loadIDs)!;
            var idLists = (System.Collections.IDictionary)idListsReadField.GetValue(crh.loadIDs)!;
            var dir = (LoadedObjectDirectory)dirField.GetValue(crh)!;
            var byLoadId = (Dictionary<string, ILoadReferenceable>)byLoadIdField.GetValue(dir)!;

            var alivePawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            alivePawn.thingIDNumber = 3001;
            alivePawn.def = new ThingDef { defName = "Human" };
            byLoadId[alivePawn.GetUniqueLoadID()] = alivePawn;

            var badRel = new DirectPawnRelation();
            var goodRel = new DirectPawnRelation();
            var relTracker = (Pawn_RelationsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_RelationsTracker));
            directRelsField.SetValue(relTracker, new List<DirectPawnRelation> { badRel, goodRel });

            var badSocial = (Thought_MemorySocial)RuntimeHelpers.GetUninitializedObject(typeof(Thought_MemorySocial));
            var goodSocial = (Thought_MemorySocial)RuntimeHelpers.GetUninitializedObject(typeof(Thought_MemorySocial));
            var memHandler = (MemoryThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(MemoryThoughtHandler));
            typeof(MemoryThoughtHandler).GetField("memories", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(memHandler, new List<Thought_Memory> { badSocial, goodSocial });

            var owner = (TestBillLinkedWorldComponent131)RuntimeHelpers.GetUninitializedObject(typeof(TestBillLinkedWorldComponent131));
            var kBadRel = ((IExposable)badRel, "otherPawn");
            var kGoodRel = ((IExposable)goodRel, "otherPawn");
            var kBadSocial = ((IExposable)badSocial, "otherPawn");
            var kBadSocialLog = ((IExposable)badSocial, "combatLogEntry");
            var kGoodSocial = ((IExposable)goodSocial, "otherPawn");
            var kOrdDangling = ((IExposable)owner, "ordinaryDangling");
            var kOrdList = ((IExposable)owner, "orderedList");

            ids[kBadRel] = MakeIdRecord("Thing_Human90001", typeof(Pawn));
            ids[kGoodRel] = MakeIdRecord(alivePawn.GetUniqueLoadID(), typeof(Pawn));
            ids[kBadSocial] = MakeIdRecord("Thing_Human90002", typeof(Pawn));
            ids[kBadSocialLog] = MakeIdRecord("LogEntry_90003", typeof(LogEntry));
            ids[kGoodSocial] = MakeIdRecord(alivePawn.GetUniqueLoadID(), typeof(Pawn));
            ids[kOrdDangling] = MakeIdRecord("Thing_Human90004", typeof(Pawn));

            var orderedList = new List<string> { "Thing_Human90010", alivePawn.GetUniqueLoadID(), "Thing_Human90011", alivePawn.GetUniqueLoadID() };
            idLists[kOrdList] = MakeIdListRecord(orderedList);

            crh.crossReferencingExposables.Add(relTracker);
            crh.crossReferencingExposables.Add(badRel);
            crh.crossReferencingExposables.Add(goodRel);
            crh.crossReferencingExposables.Add(memHandler);
            crh.crossReferencingExposables.Add(badSocial);
            crh.crossReferencingExposables.Add(goodSocial);

            ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                crh,
                includeMirrorPolicies: true,
                mode: ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental);

            var relsAfter = (List<DirectPawnRelation>)directRelsField.GetValue(relTracker)!;
            if (relsAfter.Count != 1 || !ReferenceEquals(relsAfter[0], goodRel))
                throw new Exception("T6-01 dangling DirectPawnRelation must be removed while keeping valid relation");
            if (memHandler.Memories.Count != 1 || !ReferenceEquals(memHandler.Memories[0], goodSocial))
                throw new Exception("T6-01 dangling Thought_MemorySocial must be removed while keeping valid social memory");
            if (ids.Contains(kBadRel) || ids.Contains(kBadSocial) || ids.Contains(kBadSocialLog))
                throw new Exception("T6-01 pruned parent keys (including LogEntry ref on pruned social memory) must not remain or be re-inserted in idsRead");
            if (ReadId(ids, kOrdDangling) != "null")
                throw new Exception($"T6-01 ordinary dangling ref must be nulled, got {ReadId(ids, kOrdDangling)}");
            if (orderedList.Count != 4 || orderedList[0] != "null" || orderedList[1] != alivePawn.GetUniqueLoadID() || orderedList[2] != "null" || orderedList[3] != alivePawn.GetUniqueLoadID())
                throw new Exception("T6-01 list order must stay stable with dangling entries replaced by 'null' in place");

            scope.MarkSucceeded();
        }

        // --- Test 4: Exception exit & reused CrossRefHandler finalizer do NOT leave stale flags for next batch ---
        ThingScribeSerializer.ResetCrossRefSanitizationDiagnostics();
        ThingScribeSerializer.ClearCrossRefSanitizationStamp();
        var reusedCrh = new CrossRefHandler();
        var reusedIds = (System.Collections.IDictionary)idsReadField.GetValue(reusedCrh.loadIDs)!;
        var reusedOwner = (TestBillLinkedWorldComponent131)RuntimeHelpers.GetUninitializedObject(typeof(TestBillLinkedWorldComponent131));
        var kReuse = ((IExposable)reusedOwner, "ref");
        reusedIds[kReuse] = MakeIdRecord("Thing_Human77777", typeof(Pawn));

        // 4a. Nested scope aborts without MarkSucceeded() -> stamp cleared, aborted count incremented
        using (var outer = ThingScribeSerializer.BeginCrossRefBatchScope(ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental))
        {
            using (var inner = ThingScribeSerializer.BeginCrossRefBatchScope(ThingScribeSerializer.CrossRefBatchMode.NormalLoad))
            {
                ThingScribeSerializer.SanitizeCrossRefsBatchBeforeFinalize(
                    reusedCrh,
                    includeMirrorPolicies: true,
                    mode: ThingScribeSerializer.CrossRefBatchMode.MirrorIncremental);
                if (!ThingScribeSerializer.IsCrossRefStampedFor(reusedCrh))
                    throw new Exception("T6-01 expected stamp to be active inside inner scope");
                // Deliberately do NOT call inner.MarkSucceeded()
            }
            if (ThingScribeSerializer.IsCrossRefStampedFor(reusedCrh))
                throw new Exception("T6-01 aborted inner scope must clear stamp");
            outer.MarkSucceeded();
        }
        if (ThingScribeSerializer.GetCrossRefSanitizationStats().AbortedBatchCount != 1)
            throw new Exception("T6-01 aborted inner scope must increment AbortedBatchCount");

        // 4b. Standalone tolerant load on reused CrossRefHandler with identical counts: finalizer clears stamp & preserves exception
        reusedIds.Clear();
        reusedIds[kReuse] = MakeIdRecord("Thing_Human77778", typeof(Pawn));
        using (TolerantMirrorScribePatches.EnterMirrorScribeScope())
        {
            prefixMethod.Invoke(null, [reusedCrh]);
            if (ReadId(reusedIds, kReuse) != "null")
                throw new Exception("T6-01 first standalone batch must sanitize dangling ref");
            var simEx = new InvalidOperationException("simulated resolve failure");
            var retEx = (Exception?)finalizerMethod.Invoke(null, [reusedCrh, simEx]);
            if (!ReferenceEquals(retEx, simEx))
                throw new Exception("T6-01 finalizer must never swallow exceptions");
            if (ThingScribeSerializer.IsCrossRefStampedFor(reusedCrh))
                throw new Exception("T6-01 finalizer must clear stamp on exit/exception");

            // Next batch reuses exact same CrossRefHandler instance with identical counts (0 pending, 1 single ref, 0 lists)
            reusedIds.Clear();
            reusedIds[kReuse] = MakeIdRecord("Thing_Human77779", typeof(Pawn));
            prefixMethod.Invoke(null, [reusedCrh]);
            if (ReadId(reusedIds, kReuse) != "null")
                throw new Exception("T6-01 next batch reusing CrossRefHandler with identical counts must NOT reuse stale stamp");
            finalizerMethod.Invoke(null, [reusedCrh, null]);
        }
    }

    private sealed class TestDynamicTradeWindow129 : Window
    {
        public override void DoWindowContents(UnityEngine.Rect inRect) { }
    }
}
