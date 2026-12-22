using LudeonTK;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimCoop.UI;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Core;

public static class RimCoopDebugActions
{
    [DebugAction("RimCoop", "Log status", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogStatus()
    {
        var manifest = RimCoopSession.CaptureLocalModManifest();
        string fp = manifest.FingerprintHex.Length >= 16
            ? manifest.FingerprintHex[..16]
            : manifest.FingerprintHex;
        var pending = MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot();
        string pendingStr = pending.Count > 0 ? string.Join(",", pending) : "none";
        int mapId = Find.CurrentMap?.uniqueID ?? -1;
        int ticks = Current.Game?.tickManager?.TicksGame ?? -1;
        string dllPath = typeof(RimCoopSession).Assembly.Location;
        var hp = MirrorSyncRuntime.HostPublisher;
        var ca = MirrorSyncRuntime.ClientApplier;
        string selRender = BuildSelectedPawnRenderDiagnostic();
        string selShip = BuildShipEndgameDiagnostic();
        bool creditsWon = GetActiveCreditsWonFlag();
        var inbox = RimCoopSession.HostServer?.InboxStats ?? default;
        var mismatches = Commands.UniversalActionRelay.AuditRegistrations()
            .Where(item => !item.Installed).Select(item => item.Key).ToArray();
        if (mismatches.Length > 0)
            Log.Warning($"[RimCoop.ModCompat] Relay patch mismatches ({mismatches.Length}): {string.Join(", ", mismatches.Take(8))}");

        var compat = MirrorCompatibilityRegistry.GetSessionMetricsSnapshot(isHost: RimCoopSession.IsHost);
        string missingNames = MirrorSurrogateDefRegistry.MissingModNames.Count > 0
            ? string.Join(",", MirrorSurrogateDefRegistry.MissingModNames.Take(8))
            : "none";
        var verList = MirrorCompatibilityRegistry.GetClientVersionMismatchModNames();
        string verNames = verList.Count > 0 ? string.Join(",", verList.Take(8)) : "none";
        Log.Message(
            $"[RimCoop.ModCompat] active={MirrorCompatibilityRegistry.IsClientCompatibilityActive} " +
            $"missingMods={compat.MissingModCount} versionDiffMods={compat.VersionMismatchModCount} " +
            $"surrogates={MirrorSurrogateDefRegistry.ActiveSurrogateCount} readOnlyEntities={compat.ReadOnlyEntityCount} " +
            $"visualPlaceholders={compat.VisualPlaceholderCount} prunedItems={compat.SanitizedPrunedItemCount} " +
            $"rejectedWrites={compat.RejectedWriteCount} catalogRetries={compat.CatalogRetryCount} " +
            $"peerRecoveries={compat.SinglePeerRecoveryCount} lastRecovery=\"{compat.LastRecoveryOutcome}\" " +
            $"faultTotal={SyncFaultTracker.TotalFaultCount} missingList=\"{missingNames}\" versionList=\"{verNames}\"");

        long nowDiagMs = Environment.TickCount64;
        Log.Message(
            $"[RimCoop.Fault] isolatedActive={FeatureFaultRegistry.Shared.ActiveIsolatedCount(nowDiagMs)} " +
            $"totalTracked={FeatureFaultRegistry.Shared.Count} predictionsActive={Commands.PredictionLedger.Shared.Count} " +
            $"tracerEnabled={Commands.ModOperationTracer.Shared.Enabled} tracerRecords={Commands.ModOperationTracer.Shared.Count}");

        Log.Message(
            $"[RimCoop.Status] role={RimCoopSession.Role} port={RimCoopSession.HostPort} " +
            $"relayRegistered={Commands.UniversalActionRelay.RegisteredCount} relayMismatches={mismatches.Length} " +
            $"relayFailedAttempts={Commands.UniversalActionRelay.FailedInstallAttempts} " +
            $"epoch={RimCoopSession.HostEpoch} serverId={RimCoopSession.ServerId} " +
            $"peers={RimCoopSession.HostPeerCount} authPeers={RimCoopSession.AuthenticatedPeerCount} " +
            $"localPeerId={RimCoopSession.LocalPeerId} clientConnected={RimCoopSession.IsClientConnected} " +
            $"clientAuth={RimCoopSession.IsClientAuthenticated} rttMs={RimCoopSession.ClientRttMs} " +
            $"clientStatus=\"{RimCoopSession.ClientStatus}\" modCount={manifest.ActiveMods.Count} " +
            $"fingerprint={fp} isMirrorGame={MirrorWorldBootstrap.IsCurrentGameMirror} " +
            $"pendingPeers={pendingStr} programState={Current.ProgramState} mapId={mapId} " +
            $"ticksGame={ticks} shipCounting={ShipCountdown.CountingDown} creditsShowing={Screen_Credits.creditsShowing} creditsWon={creditsWon} " +
            $"pumpMs={RimCoopSession.LastNetworkPumpMs:F3} hPublishMs={hp.LastPublishMs:F3} " +
            $"hPoseMs={hp.LastPoseMs:F3} hSubstateMs={hp.LastSubstateMs:F3} " +
            $"hInbox={inbox.Count} hInboxBytes={inbox.Bytes} hInboxWaits={inbox.Waits} " +
            $"hRefreshMs={hp.LastRefreshMs:F3} hRefreshWait={hp.PendingRefreshCount} hRefreshYields={hp.RefreshYields} " +
            $"hModSliceMs={hp.LastComponentSliceMs:F3} hModYields={hp.ComponentYields} " +
            $"hSpawnEnq={hp.SpawnsEnqueued} hSpawnSent={hp.SpawnsSent} hSpawnSkip={hp.SpawnsSkipped} hSpawnFail={hp.SpawnsSerializeFailed} hDespawnSent={hp.DespawnsSent} " +
            $"cSpawnRecv={ca.SpawnsReceived} cSpawnOk={ca.SpawnsApplied} cSpawnDrop={ca.SpawnsDropped} cSpawnFail={ca.SpawnsDeserializeFailed} cDespawnOk={ca.DespawnsApplied} " +
            $"cPoses={ca.PosesApplied} selRender=\"{selRender}\" selShip=\"{selShip}\" hRecentSpawns=[{hp.RecentSpawnsSummary}] cRecentSpawns=[{ca.RecentSpawnsSummary}] dllPath=\"{dllPath}\"");
    }

    private static bool GetActiveCreditsWonFlag()
    {
        var wins = Find.WindowStack?.Windows;
        if (wins == null) return false;
        for (int i = 0; i < wins.Count; i++)
        {
            if (wins[i] is Screen_Credits sc && sc.wonGame)
                return true;
        }
        return false;
    }

    private static string BuildShipEndgameDiagnostic()
    {
        try
        {
            if (Current.ProgramState != ProgramState.Playing || Find.CurrentMap is not Map map)
                return "none";

            var core = map.listerBuildings?.AllBuildingsColonistOfClass<Building_ShipComputerCore>()?.LastOrDefault();
            var reactorDef = DefDatabase<ThingDef>.GetNamedSilentFail("Ship_Reactor");
            var reactor = reactorDef != null ? map.listerBuildings?.AllBuildingsColonistOfDef(reactorDef)?.LastOrDefault() : null;
            if (core == null && reactor == null)
                return "none";

            Building root = (Building?)core ?? reactor!;
            var attached = ShipUtility.ShipBuildingsAttachedTo(root);
            int attachedCount = attached?.Count ?? 0;
            int fails = ShipUtility.LaunchFailReasons(root).Count();
            string reactorState = reactor?.TryGetComp<CompHibernatable>()?.State?.defName ?? "none";
            int casketsTotal = 0;
            int casketsFull = 0;
            string occupant = "none";
            if (attached != null)
            {
                for (int i = 0; i < attached.Count; i++)
                {
                    if (attached[i] is Building_CryptosleepCasket casket && casket.def == ThingDefOf.Ship_CryptosleepCasket)
                    {
                        casketsTotal++;
                        if (casket.HasAnyContents)
                        {
                            casketsFull++;
                            occupant = casket.ContainedThing?.LabelShort ?? "occupied";
                        }
                    }
                }
            }
            return $"parts={attachedCount},fails={fails},reactor={reactorState},caskets={casketsFull}/{casketsTotal},occupant={occupant}";
        }
        catch (Exception ex)
        {
            return $"err:{ex.GetType().Name}";
        }
    }

    [DebugAction("RimCoop", "Fast-forward active ship reactor warmup", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void FastForwardActiveShipReactorWarmup()
    {
        var map = Find.CurrentMap;
        var reactorDef = DefDatabase<ThingDef>.GetNamedSilentFail("Ship_Reactor");
        if (map == null || reactorDef == null)
        {
            Log.Message("[RimCoop.ReactorWarmup] no_map");
            return;
        }

        var endTickField = typeof(CompHibernatable).GetField("endStartupTick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        int adjusted = 0;
        int targetTick = (Find.TickManager?.TicksGame ?? 0) + 20;
        foreach (var b in map.listerBuildings.AllBuildingsColonistOfDef(reactorDef))
        {
            var comp = b.TryGetComp<CompHibernatable>();
            if (comp != null && comp.State == HibernatableStateDefOf.Starting && endTickField != null)
            {
                endTickField.SetValue(comp, targetTick);
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(b, map);
                adjusted++;
            }
        }
        Log.Message($"[RimCoop.ReactorWarmup] adjusted={adjusted} targetTick={targetTick}");
    }

    private static string BuildSelectedPawnRenderDiagnostic()
    {
        try
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Selector?.SingleSelectedThing is not Pawn p)
                return "none";

            var map = p.Map;
            bool inDraw = false;
            if (map?.dynamicDrawManager != null)
            {
                var fi = typeof(DynamicDrawManager).GetField("drawThings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (fi?.GetValue(map.dynamicDrawManager) is System.Collections.IList dl)
                    inDraw = dl.Contains(p);
            }
            bool fogged = map != null && p.Position.InBounds(map) && p.Position.Fogged(map);
            bool resolved = p.Drawer?.renderer?.renderTree?.Resolved == true;
            bool hasBodyGfx = p.Drawer?.renderer?.BodyGraphic != null;
            int compNodes = 0;
            if (p.AllComps != null)
            {
                for (int i = 0; i < p.AllComps.Count; i++)
                {
                    var rn = p.AllComps[i]?.CompRenderNodes();
                    if (rn != null) compNodes += rn.Count;
                }
            }
            var dp = p.DrawPos;
            return $"{p.def?.defName ?? "?"}#{p.thingIDNumber}(spawned={p.Spawned},inDraw={inDraw},resolved={resolved},bodyGfx={hasBodyGfx},compNodes={compNodes},fog={fogged},pos={p.Position.x}/{p.Position.z},draw={dp.x:F2}/{dp.z:F2})";
        }
        catch (Exception ex)
        {
            return $"err:{ex.GetType().Name}";
        }
    }

    [DebugAction("RimCoop", "Approve pending peers", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ApprovePendingPeers()
    {
        var pending = MirrorWorldBootstrap.GetPendingDisclosurePeersSnapshot();
        int approved = 0;
        int queued = 0;
        foreach (int peerId in pending)
        {
            approved++;
            if (MirrorWorldBootstrap.ApprovePeerSnapshotDisclosure(peerId))
                queued++;
        }
        Log.Message($"[RimCoop.Approve] approved={approved} queued={queued}");
    }

    [DebugAction("RimCoop", "Disconnect", allowedGameStates = AllowedGameStates.Invalid)]
    private static void DisconnectSession()
    {
        RimCoopSession.StopAll();
        Log.Message("[RimCoop.Disconnect] stopped");
    }

    [DebugAction("RimCoop", "Reconnect client", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ReconnectClient()
    {
        RimCoopSession.StartClient(RimCoopMod.Settings.HostAddress, RimCoopMod.Settings.Port);
        Log.Message($"[RimCoop.Reconnect] connecting target={RimCoopMod.Settings.HostAddress}:{RimCoopMod.Settings.Port}");
    }

    [DebugAction("RimCoop", "Log active drawpos", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void LogActiveDrawPos()
    {
        var map = Find.CurrentMap;
        var colonists = map?.mapPawns?.FreeColonistsSpawned;
        if (colonists == null || colonists.Count == 0)
        {
            Log.Message("[RimCoop.DrawPos] none");
            return;
        }

        var parts = new List<string>(colonists.Count);
        foreach (var p in colonists)
        {
            if (p == null || !p.Spawned) continue;
            var dp = p.DrawPos;
            var tp = p.Drawer?.tweener?.TweenedPos ?? dp;
            float pct = p.pather?.MovePercentage ?? 0f;
            bool mv = p.pather?.Moving ?? false;
            parts.Add($"{p.thingIDNumber}:cell=({p.Position.x},{p.Position.z}),draw=({dp.x:F4},{dp.z:F4}),tween=({tp.x:F4},{tp.z:F4}),mv={mv},pct={pct:F3}");
        }
        Log.Message($"[RimCoop.DrawPos] tick={Find.TickManager?.TicksGame ?? -1} {string.Join(" | ", parts)}");
    }

    [DebugAction("RimCoop", "Start selected motion trace", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void StartSelectedMotionTrace()
    {
        var p = Find.Selector?.SingleSelectedThing as Pawn;
        if (p == null || !p.Spawned)
        {
            Log.Message("[RimCoop.MotionTrace] no_selected_pawn");
            return;
        }
        var dp = p.DrawPos;
        MirrorSyncRuntime.ClientApplier.StartMotionTrace(p.thingIDNumber);
        Log.Message($"[RimCoop.MotionTrace] started id={p.thingIDNumber} origin=({dp.x:F3},{dp.z:F3})");
    }

    [DebugAction("RimCoop", "Dump selected motion trace", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void DumpSelectedMotionTrace()
    {
        string dump = MirrorSyncRuntime.ClientApplier.DumpMotionTrace();
        Log.Message($"[RimCoop.MotionTrace] {dump}");
    }

    [DebugAction("RimCoop", "Log inspect probe", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void LogInspectProbe()
    {
        var p = Find.Selector?.SingleSelectedThing as Pawn
            ?? Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        int pawnId = p?.thingIDNumber ?? -1;
        string jobReport = p != null ? p.GetJobReport() : "none";
        float food = p?.needs?.food?.CurLevel ?? -1f;
        float rest = p?.needs?.rest?.CurLevel ?? -1f;
        float mood = p?.needs?.mood?.CurLevel ?? -1f;
        var haulDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Hauling");
        int haulPrio = (p?.workSettings != null && haulDef != null) ? p.workSettings.GetPriority(haulDef) : -1;
        string research = Find.ResearchManager?.GetProject()?.defName ?? "none";
        int letterCount = Find.LetterStack?.LettersListForReading?.Count ?? 0;
        string lastLetter = letterCount > 0 ? Find.LetterStack!.LettersListForReading[letterCount - 1].Label.ToString() : "none";
        int questCount = Find.QuestManager?.QuestsListForReading?.Count ?? 0;
        int openDialogs = Find.WindowStack?.Windows?.Count(w => w is Dialog_NodeTree) ?? 0;
        var map = Find.CurrentMap;
        int silver = map?.resourceCounter?.Silver ?? -1;
        string weather = map?.weatherManager?.curWeather?.defName ?? "none";
        var condList = map?.gameConditionManager?.ActiveConditions;
        string conditions = (condList != null && condList.Count > 0)
            ? string.Join(",", condList.Select(c => c.def?.defName ?? "?"))
            : "none";
        int fires = map?.listerThings?.ThingsOfDef(ThingDefOf.Fire)?.Count ?? 0;
        int medBills = p?.BillStack?.Count ?? -1;

        Log.Message(
            $"[RimCoop.Probe] pawnId={pawnId} job=\"{jobReport}\" food={food:F3} rest={rest:F3} mood={mood:F3} " +
            $"haulPrio={haulPrio} research={research} letters={letterCount} lastLetter=\"{lastLetter}\" " +
            $"quests={questCount} openDialogs={openDialogs} silver={silver} weather={weather} " +
            $"conditions={conditions} fires={fires} medBills={medBills}");
    }

    [DebugAction("RimCoop", "Probe toggle hauling work", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeToggleHaulingWork()
    {
        var p = Find.Selector?.SingleSelectedThing as Pawn
            ?? Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var haulDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Hauling");
        if (p?.workSettings == null || haulDef == null)
        {
            Log.Message("[RimCoop.ProbeWork] unavailable");
            return;
        }
        int cur = p.workSettings.GetPriority(haulDef);
        int next = cur > 0 ? 0 : 3;
        p.workSettings.SetPriority(haulDef, next);
        Log.Message($"[RimCoop.ProbeWork] pawnId={p.thingIDNumber} prev={cur} req={next}");
    }

    [DebugAction("RimCoop", "Probe set research Electricity", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetResearchElectricity()
    {
        var proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail("Electricity");
        if (proj == null || Find.ResearchManager == null)
        {
            Log.Message("[RimCoop.ProbeResearch] unavailable");
            return;
        }
        Find.ResearchManager.SetCurrentProject(proj);
        Log.Message($"[RimCoop.ProbeResearch] req={proj.defName}");
    }

    [DebugAction("RimCoop", "Probe send test letter", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSendTestLetter()
    {
        var p = Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var targets = p != null ? new LookTargets(p) : LookTargets.Invalid;
        Find.LetterStack?.ReceiveLetter(
            (TaggedString)"RimCoop Test Letter",
            (TaggedString)"Item 10 live letter sync verification.",
            LetterDefOf.NeutralEvent,
            targets);
        Log.Message($"[RimCoop.ProbeLetter] sent count={Find.LetterStack?.LettersListForReading?.Count ?? 0}");
    }

    [DebugAction("RimCoop", "Probe open test dialog", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeOpenTestDialog()
    {
        var node = new DiaNode((TaggedString)"RimCoop Item 10 dialog verification.");
        node.options.Add(new DiaOption("Option A")
        {
            resolveTree = true,
            action = () => Log.Message("[RimCoop.ProbeDialog] option_a_executed")
        });
        node.options.Add(new DiaOption("Option B")
        {
            resolveTree = true,
            action = () => Log.Message("[RimCoop.ProbeDialog] option_b_executed")
        });
        Find.WindowStack?.Add(new Dialog_NodeTree(node, delayInteractivity: false, radioMode: false, title: "RimCoop Test Dialog"));
        Log.Message("[RimCoop.ProbeDialog] opened");
    }

    [DebugAction("RimCoop", "Probe click dialog option A", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClickDialogOptionA()
    {
        var dlg = Find.WindowStack?.Windows?.OfType<Dialog_NodeTree>().LastOrDefault();
        if (dlg == null)
        {
            Log.Message("[RimCoop.ProbeDialogClick] no_dialog");
            return;
        }
        var curNode = typeof(Dialog_NodeTree)
            .GetField("curNode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(dlg) as DiaNode;
        var opt = curNode?.options?.FirstOrDefault();
        if (opt == null)
        {
            Log.Message("[RimCoop.ProbeDialogClick] no_option");
            return;
        }
        opt.action?.Invoke();
        if (opt.resolveTree) dlg.Close(doCloseSound: false);
        Log.Message("[RimCoop.ProbeDialogClick] invoked_option_0");
    }

    [DebugAction("RimCoop", "Probe spawn silver 50", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawnSilver50()
    {
        var map = Find.CurrentMap;
        var p = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || p == null) return;
        var cell = p.Position;
        if (map.zoneManager.ZoneAt(cell) == null)
        {
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(zone);
            zone.AddCell(cell);
        }
        var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
        silver.stackCount = 50;
        GenPlace.TryPlaceThing(silver, cell, map, ThingPlaceMode.Direct);
        map.resourceCounter?.UpdateResourceCounts();
        Log.Message($"[RimCoop.ProbeSilver] spawned at ({cell.x},{cell.z}) silver={map.resourceCounter?.Silver ?? -1}");
    }

    [DebugAction("RimCoop", "Probe weather and condition", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeWeatherAndCondition()
    {
        var map = Find.CurrentMap;
        if (map == null) return;
        var rainy = DefDatabase<WeatherDef>.GetNamedSilentFail("RainyThunderstorm")
            ?? DefDatabase<WeatherDef>.GetNamedSilentFail("Rain");
        if (rainy != null)
            map.weatherManager?.TransitionTo(rainy);
        var condDef = DefDatabase<GameConditionDef>.GetNamedSilentFail("SolarFlare");
        if (condDef != null && map.gameConditionManager != null && !map.gameConditionManager.ConditionIsActive(condDef))
        {
            var cond = GameConditionMaker.MakeCondition(condDef, 6000);
            map.gameConditionManager.RegisterCondition(cond);
        }
        Log.Message($"[RimCoop.ProbeEnv] weather={map.weatherManager?.curWeather?.defName} cond={condDef?.defName}");
    }

    [DebugAction("RimCoop", "Probe flame explosion", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeFlameExplosion()
    {
        var map = Find.CurrentMap;
        var p = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || p == null) return;
        var cell = p.Position + new IntVec3(5, 0, 0);
        if (!cell.InBounds(map)) cell = p.Position;
        GenExplosion.DoExplosion(cell, map, 1.9f, DamageDefOf.Flame, instigator: null, damAmount: 10);
        FireUtility.TryStartFireIn(cell, map, 0.5f, instigator: null);
        Log.Message($"[RimCoop.ProbeExplosion] cell=({cell.x},{cell.z}) fires={map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count}");
    }

    [DebugAction("RimCoop", "Probe add medical bill", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeAddMedicalBill()
    {
        var p = Find.Selector?.SingleSelectedThing as Pawn
            ?? Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail("Anesthetize");
        if (p?.BillStack == null || recipe == null)
        {
            Log.Message("[RimCoop.ProbeMedBill] unavailable");
            return;
        }
        var bill = new Bill_Medical(recipe, null);
        p.BillStack.AddBill(bill);
        Log.Message($"[RimCoop.ProbeMedBill] pawnId={p.thingIDNumber} count={p.BillStack.Count}");
    }

    [DebugAction("RimCoop", "Log world and DLC probe", allowedGameStates = AllowedGameStates.Playing)]
    private static void LogWorldAndDlcProbe()
    {
        int maps = Find.Maps?.Count ?? 0;
        int wos = Find.WorldObjects?.AllWorldObjects?.Count ?? 0;
        var caravans = Find.WorldObjects?.Caravans;
        int cCount = caravans?.Count ?? 0;
        int vCaravans = 0;
        int cId = -1;
        int cTile = -1;
        int cDest = -1;
        bool moving = false;
        if (cCount > 0)
        {
            Caravan primary = caravans![0];
            for (int i = 0; i < cCount; i++)
            {
                var c = caravans[i];
                if (c != null && string.Equals(c.GetType().FullName, "Vehicles.World.VehicleCaravan", StringComparison.Ordinal))
                {
                    vCaravans++;
                    primary = c;
                }
            }

            cId = primary.ID;
            cTile = primary.Tile.tileId;
            var vpField = HarmonyLib.AccessTools.Field(primary.GetType(), "vehiclePather");
            if (vpField != null)
            {
                object? vp = vpField.GetValue(primary);
                if (vp != null && HarmonyLib.AccessTools.Property(vp.GetType(), "Moving")?.GetValue(vp) is true)
                {
                    moving = true;
                    if (HarmonyLib.AccessTools.Property(vp.GetType(), "Destination")?.GetValue(vp) is PlanetTile dt)
                        cDest = dt.tileId;
                }
            }
            else if (primary.pather != null && primary.pather.Moving)
            {
                moving = true;
                cDest = primary.pather.Destination.tileId;
            }
        }
        var p = Find.Selector?.SingleSelectedThing as Pawn
            ?? Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        int permits = p?.royalty?.AllFactionPermits?.Count ?? 0;
        string dlcs = $"{(ModsConfig.RoyaltyActive ? "R" : "-")}{(ModsConfig.IdeologyActive ? "I" : "-")}{(ModsConfig.BiotechActive ? "B" : "-")}{(ModsConfig.AnomalyActive ? "A" : "-")}{(ModsConfig.OdysseyActive ? "O" : "-")}";
        Log.Message($"[RimCoop.WorldProbe] maps={maps} wos={wos} caravans={cCount} vCaravans={vCaravans} cId={cId} cTile={cTile} cDest={cDest} moving={moving} permits={permits} dlcs={dlcs}");
    }

    [DebugAction("RimCoop", "Probe spawn test caravan", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawnTestCaravan()
    {
        var map = Find.CurrentMap;
        if (map == null || Find.WorldGrid == null) return;
        var homeTile = map.Tile;
        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(homeTile, neighbors);
        PlanetTile spawnTile = homeTile;
        for (int i = 0; i < neighbors.Count; i++)
        {
            if (!Find.World.Impassable(neighbors[i]))
            {
                spawnTile = neighbors[i];
                break;
            }
        }
        var pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        var caravan = CaravanMaker.MakeCaravan(new[] { pawn }, Faction.OfPlayer, spawnTile, addToWorldPawnsIfNotAlready: true);
        Log.Message($"[RimCoop.ProbeCaravan] spawned id={caravan.ID} tile={caravan.Tile.tileId}");
    }

    [DebugAction("RimCoop", "Probe move first caravan", allowedGameStates = AllowedGameStates.Playing)]
    private static void ProbeMoveFirstCaravan()
    {
        var caravans = Find.WorldObjects?.Caravans;
        var caravan = caravans?.FirstOrDefault(c => c != null && string.Equals(c.GetType().FullName, "Vehicles.World.VehicleCaravan", StringComparison.Ordinal))
            ?? caravans?.FirstOrDefault();
        if (caravan == null || Find.WorldGrid == null)
        {
            Log.Message("[RimCoop.ProbeCaravanMove] no_caravan");
            return;
        }

        var vpField = HarmonyLib.AccessTools.Field(caravan.GetType(), "vehiclePather");
        PlanetTile curDest = PlanetTile.Invalid;
        if (vpField != null && vpField.GetValue(caravan) is object vp &&
            HarmonyLib.AccessTools.Property(vp.GetType(), "Destination")?.GetValue(vp) is PlanetTile vpDt)
        {
            curDest = vpDt;
        }
        else if (caravan.pather != null && caravan.pather.Moving)
        {
            curDest = caravan.pather.Destination;
        }

        var pathGridType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.WorldVehiclePathGrid");
        object? pathGrid = pathGridType != null ? HarmonyLib.AccessTools.Property(pathGridType, "Instance")?.GetValue(null) : null;
        var passableMethod = pathGridType != null ? HarmonyLib.AccessTools.Method(pathGridType, "Passable") : null;
        object? vDef = null;
        if (vpField != null && HarmonyLib.AccessTools.Property(caravan.GetType(), "VehiclesListForReading")?.GetValue(caravan) is System.Collections.IEnumerable vList)
        {
            foreach (var v in vList)
            {
                vDef = HarmonyLib.AccessTools.Property(v.GetType(), "VehicleDef")?.GetValue(v);
                if (vDef != null) break;
            }
        }

        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(caravan.Tile, neighbors);
        PlanetTile dest = PlanetTile.Invalid;
        PlanetTile fallbackDest = PlanetTile.Invalid;
        for (int i = 0; i < neighbors.Count; i++)
        {
            var nb = neighbors[i];
            if (nb == caravan.Tile) continue;
            bool ok = passableMethod != null && pathGrid != null && vDef != null
                ? passableMethod.Invoke(pathGrid, new object[] { nb, vDef }) is true
                : !Find.World.Impassable(nb);
            if (!ok) continue;

            if (!fallbackDest.Valid)
                fallbackDest = nb;
            if (nb != curDest)
            {
                dest = nb;
                break;
            }
        }
        if (!dest.Valid)
            dest = fallbackDest;

        if (!dest.Valid)
        {
            Log.Message("[RimCoop.ProbeCaravanMove] no_passable_neighbor");
            return;
        }

        var autoOrder = HarmonyLib.AccessTools.Method(typeof(WorldSelector), "AutoOrderToTileNow", new[] { typeof(Caravan), typeof(PlanetTile) });
        if (vpField != null && autoOrder != null)
            autoOrder.Invoke(null, new object[] { caravan, dest });
        else
            caravan.pather?.StartPath(dest, null, repathImmediately: true);
        Log.Message($"[RimCoop.ProbeCaravanMove] id={caravan.ID} dest={dest.tileId}");
    }

    [DebugAction("RimCoop", "Probe grant royalty permit", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeGrantRoyaltyPermit()
    {
        var p = Find.Selector?.SingleSelectedThing as Pawn
            ?? Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var empire = Faction.OfEmpire;
        var permit = DefDatabase<RoyalTitlePermitDef>.AllDefsListForReading.FirstOrDefault();
        if (p?.royalty == null || empire == null || permit == null)
        {
            Log.Message("[RimCoop.ProbePermit] unavailable");
            return;
        }
        p.royalty.AddPermit(permit, empire);
        Log.Message($"[RimCoop.ProbePermit] pawnId={p.thingIDNumber} permit={permit.defName} count={p.royalty.AllFactionPermits.Count}");
    }

    // ---- Supplement Probes: Item 11 Trade, Item 13 Multi-Map, Item 14 Biotech/Anomaly, Item 15 Host Reload ----

    [DebugAction("RimCoop", "Probe spawn pawn trader", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawnPawnTrader()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) return;

        var cell = CellFinder.StandableCellNear(col.Position, map, 3f);
        if (map.zoneManager.ZoneAt(cell) == null)
        {
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(zone);
            zone.AddCell(cell);
        }
        var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
        silver.stackCount = 500;
        GenPlace.TryPlaceThing(silver, cell, map, ThingPlaceMode.Near);
        map.resourceCounter?.UpdateResourceCounts();

        var faction = Find.FactionManager.AllFactionsListForReading
            .FirstOrDefault(f => !f.IsPlayer && !f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction)
            ?? Faction.OfPlayer;
        var traderKind = DefDatabase<TraderKindDef>.AllDefsListForReading
            .FirstOrDefault(t => !t.orbital && t.stockGenerators != null && t.stockGenerators.Count > 0);
        if (traderKind == null)
        {
            Log.Message("[RimCoop.ProbeTrader] no_trader_kind");
            return;
        }

        var trader = PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, faction);
        trader.trader = new Pawn_TraderTracker(trader);
        trader.trader.traderKind = traderKind;
        trader.mindState.wantsToTradeWithColony = true;
        var traderSilver = ThingMaker.MakeThing(ThingDefOf.Silver);
        traderSilver.stackCount = 1000;
        trader.inventory.innerContainer.TryAdd(traderSilver);
        var traderMed = ThingMaker.MakeThing(ThingDefOf.MedicineIndustrial);
        traderMed.stackCount = 5;
        trader.inventory.innerContainer.TryAdd(traderMed);

        var spawnCell = CellFinder.StandableCellNear(col.Position, map, 4f);
        GenSpawn.Spawn(trader, spawnCell, map);
        Log.Message($"[RimCoop.ProbeTrader] spawned traderId={trader.thingIDNumber} silver={map.resourceCounter?.Silver ?? -1}");
    }

    [DebugAction("RimCoop", "Probe execute client trade", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeExecuteClientTrade()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var trader = map?.mapPawns?.AllPawnsSpawned?.FirstOrDefault(p => p.trader != null && p.CanTradeNow);
        if (map == null || col == null || trader == null)
        {
            Log.Message($"[RimCoop.ProbeTradeExec] unavailable trader={trader?.thingIDNumber ?? -1}");
            return;
        }
        bool opened = false;
        try
        {
            TradeSession.SetupWith(trader, col, giftMode: false);
            opened = true;
            var deal = TradeSession.deal;
            Tradeable? pick = deal?.AllTradeables?.FirstOrDefault(t =>
                !t.IsCurrency && t.Interactive && t.ThingDef == ThingDefOf.MedicineIndustrial && t.CanAdjustBy(1).Accepted)
                ?? deal?.AllTradeables?.FirstOrDefault(t =>
                    !t.IsCurrency && t.Interactive && t.CanAdjustBy(-1).Accepted);
            if (pick == null)
            {
                Log.Message("[RimCoop.ProbeTradeExec] no_tradeable");
                return;
            }
            int dir = pick.CanAdjustBy(1).Accepted && pick.ThingDef == ThingDefOf.MedicineIndustrial ? 1 : -1;
            pick.AdjustBy(dir);
            deal!.UpdateCurrencyCount();
            bool ok = deal.TryExecute(out bool actuallyTraded);
            Log.Message($"[RimCoop.ProbeTradeExec] traderId={trader.thingIDNumber} def={pick.ThingDef?.defName} dir={dir} ok={ok} traded={actuallyTraded}");
        }
        finally
        {
            if (opened) TradeSession.Close();
        }
    }

    [DebugAction("RimCoop", "Probe add second map", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeAddSecondMap()
    {
        var home = Find.CurrentMap;
        if (home == null || Find.WorldGrid == null) return;
        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(home.Tile, neighbors);
        PlanetTile target = PlanetTile.Invalid;
        for (int i = 0; i < neighbors.Count; i++)
        {
            if (!Find.World.Impassable(neighbors[i]) && !Find.WorldObjects.AnyMapParentAt(neighbors[i]))
            {
                target = neighbors[i];
                break;
            }
        }
        if (!target.Valid)
        {
            Log.Message("[RimCoop.ProbeAddMap] no_free_tile");
            return;
        }
        var mp = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Ambush);
        mp.Tile = target;
        mp.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(mp);
        var newMap = GetOrGenerateMapUtility.GetOrGenerateMap(target, new IntVec3(50, 1, 50), null);
        if (newMap != null)
        {
            var scout = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            GenSpawn.Spawn(scout, newMap.Center, newMap);
        }
        Log.Message($"[RimCoop.ProbeAddMap] added mapId={newMap?.uniqueID ?? -1} totalMaps={Find.Maps?.Count ?? 0}");
    }

    [DebugAction("RimCoop", "Probe remove second map", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeRemoveSecondMap()
    {
        var maps = Find.Maps;
        if (maps == null || maps.Count < 2)
        {
            Log.Message($"[RimCoop.ProbeRemoveMap] no_extra_map totalMaps={maps?.Count ?? 0}");
            return;
        }
        var extra = maps[maps.Count - 1];
        int removedId = extra.uniqueID;
        var parent = extra.Parent;
        Current.Game.DeinitAndRemoveMap(extra, notifyPlayer: false);
        if (parent != null && parent.Spawned)
            Find.WorldObjects.Remove(parent);
        Log.Message($"[RimCoop.ProbeRemoveMap] removed mapId={removedId} totalMaps={Find.Maps?.Count ?? 0}");
    }

    [DebugAction("RimCoop", "Probe spawn mechanitor", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawnMechanitor()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null || !ModsConfig.BiotechActive)
        {
            Log.Message("[RimCoop.ProbeMech] unavailable");
            return;
        }
        var pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        pawn.health.AddHediff(HediffDefOf.MechlinkImplant, pawn.health.hediffSet.GetBrain());
        var cell = CellFinder.StandableCellNear(col.Position, map, 4f);
        GenSpawn.Spawn(pawn, cell, map);
        string mode = pawn.mechanitor?.controlGroups?.FirstOrDefault()?.WorkMode?.defName ?? "none";
        Log.Message($"[RimCoop.ProbeMech] spawned pawnId={pawn.thingIDNumber} workMode={mode}");
    }

    [DebugAction("RimCoop", "Probe set mech work mode", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetMechWorkMode()
    {
        var map = Find.CurrentMap;
        var mech = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => p.mechanitor?.controlGroups?.Count > 0);
        if (mech?.mechanitor == null)
        {
            Log.Message("[RimCoop.ProbeMechMode] no_mechanitor");
            return;
        }
        var group = mech.mechanitor.controlGroups[0];
        var next = group.WorkMode == MechWorkModeDefOf.Recharge ? MechWorkModeDefOf.Work : MechWorkModeDefOf.Recharge;
        group.SetWorkMode(next, GlobalTargetInfo.Invalid);
        Log.Message($"[RimCoop.ProbeMechMode] pawnId={mech.thingIDNumber} workMode={group.WorkMode?.defName ?? "none"}");
    }

    [DebugAction("RimCoop", "Probe spawn anomaly holding", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawnAnomalyHolding()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var platDef = DefDatabase<ThingDef>.GetNamedSilentFail("HoldingPlatform");
        var entityKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Sightstealer")
            ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("ShamblerSwarmer");
        if (map == null || col == null || !ModsConfig.AnomalyActive || platDef == null || entityKind == null)
        {
            Log.Message("[RimCoop.ProbeAnomaly] unavailable");
            return;
        }
        var cell = CellFinder.StandableCellNear(col.Position, map, 5f);
        var plat = (Building_HoldingPlatform)ThingMaker.MakeThing(platDef);
        plat.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(plat, cell, map);
        var entity = PawnGenerator.GeneratePawn(entityKind, Faction.OfEntities);
        var comp = entity.TryGetComp<CompHoldingPlatformTarget>();
        if (comp != null)
        {
            comp.targetHolder = plat;
            plat.GetDirectlyHeldThings().TryAdd(entity);
        }
        Log.Message($"[RimCoop.ProbeAnomaly] entityId={entity.thingIDNumber} mode={comp?.containmentMode} bio={comp?.extractBioferrite}");
    }

    [DebugAction("RimCoop", "Probe toggle anomaly containment", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeToggleAnomalyContainment()
    {
        var map = Find.CurrentMap;
        var plat = map?.listerBuildings?.AllBuildingsColonistOfClass<Building_HoldingPlatform>()?.FirstOrDefault(b => b.HeldPawn != null);
        var comp = plat?.HeldPawn?.TryGetComp<CompHoldingPlatformTarget>();
        if (comp == null)
        {
            Log.Message("[RimCoop.ProbeAnomalyToggle] no_held_entity");
            return;
        }
        comp.extractBioferrite = !comp.extractBioferrite;
        comp.containmentMode = EntityContainmentMode.Study;
        RimCoop.Commands.ColonyStateSync.SendHoldingPlatformSettingsFromClient(comp);
        Log.Message($"[RimCoop.ProbeAnomalyToggle] entityId={comp.parent.thingIDNumber} mode={comp.containmentMode} bio={comp.extractBioferrite}");
    }

    [DebugAction("RimCoop", "Log supplement probe", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void LogSupplementProbe()
    {
        var map = Find.CurrentMap;
        int maps = Find.Maps?.Count ?? 0;
        int silver = map != null ? map.listerThings.ThingsOfDef(ThingDefOf.Silver).Sum(t => t.stackCount) : -1;
        int med = map != null ? map.listerThings.ThingsOfDef(ThingDefOf.MedicineIndustrial).Sum(t => t.stackCount) : -1;
        var mech = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => p.mechanitor?.controlGroups?.Count > 0);
        string mechMode = mech?.mechanitor?.controlGroups[0]?.WorkMode?.defName ?? "none";
        var plat = map?.listerBuildings?.AllBuildingsColonistOfClass<Building_HoldingPlatform>()?.FirstOrDefault(b => b.HeldPawn != null);
        var comp = plat?.HeldPawn?.TryGetComp<CompHoldingPlatformTarget>();
        string anomMode = comp != null ? comp.containmentMode.ToString() : "none";
        bool anomBio = comp != null && comp.extractBioferrite;
        Log.Message($"[RimCoop.SuppProbe] epoch={RimCoopSession.HostEpoch} maps={maps} silver={silver} med={med} mechMode={mechMode} anomMode={anomMode} anomBio={anomBio}");
    }

    [DebugAction("RimCoop", "Probe host save test", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeHostSaveTest()
    {
        const string saveName = "__rimcoop_test_reload";
        GameDataSaveLoader.SaveGame(saveName);
        Log.Message($"[RimCoop.ProbeReload] saved name={saveName}");
    }

    [DebugAction("RimCoop", "Probe host reload test", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeHostReloadTest()
    {
        const string saveName = "__rimcoop_test_reload";
        GameDataSaveLoader.LoadGame(saveName);
        Log.Message($"[RimCoop.ProbeReload] loading name={saveName}");
    }

    [DebugAction("RimCoop", "Probe toggle peer1 spectator", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ProbeTogglePeer1Spectator()
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0)
        {
            Log.Message("[RimCoop.ProbePerm] no_peer");
            return;
        }
        int peerId = peers[0].PeerId;
        bool next = !PeerPermissionManager.Shared.IsSpectator(peerId);
        PeerPermissionManager.Shared.SetSpectatorMode(peerId, next);
        Log.Message($"[RimCoop.ProbePerm] peerId={peerId} spectator={PeerPermissionManager.Shared.IsSpectator(peerId)}");
    }

    [DebugAction("RimCoop", "Probe kick first peer", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ProbeKickFirstPeer()
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0)
        {
            Log.Message("[RimCoop.ProbeKick] no_peer");
            return;
        }
        int peerId = peers[0].PeerId;
        bool ok = RimCoopSession.KickPeer(peerId);
        Log.Message($"[RimCoop.ProbeKick] peerId={peerId} ok={ok}");
    }

    [DebugAction("RimCoop", "Probe send coop chat", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSendCoopChat()
    {
        CoopPresenceManager.SendChat("RimCoopHello");
        Log.Message($"[RimCoop.ProbeCoop] sent=chat count={CoopPresenceManager.RecentChat.Count}");
    }

    [DebugAction("RimCoop", "Probe send coop ping", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSendCoopPing()
    {
        var map = Find.CurrentMap;
        if (map == null)
        {
            Log.Message("[RimCoop.ProbeCoop] no_map");
            return;
        }
        CoopPresenceManager.SendMapPing(map, map.Center);
        Log.Message($"[RimCoop.ProbeCoop] sent=ping count={CoopPresenceManager.Pings.Count}");
    }

    [DebugAction("RimCoop", "Probe spawn 70 stress pawns", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSpawn70StressPawns()
    {
        var map = Find.CurrentMap;
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Rat")
            ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("Hare");
        if (map == null || kind == null)
        {
            Log.Message("[RimCoop.ProbeStress] unavailable");
            return;
        }
        int spawned = 0;
        for (int i = 0; i < 70; i++)
        {
            var cell = CellFinder.StandableCellNear(map.Center, map, 14f);
            if (!cell.IsValid) continue;
            var pawn = PawnGenerator.GeneratePawn(kind, null);
            GenSpawn.Spawn(pawn, cell, map);
            spawned++;
        }
        int totalPawns = Find.Maps?.Sum(m => m.mapPawns?.AllPawnsSpawnedCount ?? 0) ?? 0;
        Log.Message($"[RimCoop.ProbeStress] spawned={spawned} totalPawns={totalPawns}");
    }

    [DebugAction("RimCoop", "Log item16_18 probe", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogItem16To18Probe()
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        bool peer1Spec = peers.Count > 0 && PeerPermissionManager.Shared.IsSpectator(peers[0].PeerId);
        var chat = CoopPresenceManager.RecentChat;
        string lastChat = chat.Count > 0 ? chat[chat.Count - 1].Text : "none";
        int totalPawns = Find.Maps?.Sum(m => m.mapPawns?.AllPawnsSpawnedCount ?? 0) ?? 0;
        var hp = MirrorSyncRuntime.HostPublisher;
        var ca = MirrorSyncRuntime.ClientApplier;
        string speed = Find.TickManager != null ? Find.TickManager.CurTimeSpeed.ToString() : "none";
        Log.Message(
            $"[RimCoop.Probe16_18] speed={speed} peer1Spec={peer1Spec} " +
            $"specRej={PeerPermissionManager.Shared.SpectatorRejectedCount} " +
            $"confRej={PeerPermissionManager.Shared.ConflictRejectedCount} " +
            $"chatCount={chat.Count} lastChat=\"{lastChat}\" " +
            $"pingCount={CoopPresenceManager.Pings.Count} " +
            $"presCount={CoopPresenceManager.Presences.Count} " +
            $"cursorCount={CoopPresenceManager.Cursors.Count} " +
            $"totalPawns={totalPawns} poseMs={hp.CurrentPoseIntervalMs} " +
            $"subSent={hp.SubstatesSent} subDedup={hp.SubstatesDeduplicated} " +
            $"refDedup={hp.RefreshesDeduplicated} cPoses={ca.PosesApplied}");
    }

    [DebugAction("RimCoop", "Probe setup item25_28", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetupItem25To28()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) { Log.Message("[RimCoop.Probe25_28] no_map"); return; }

        // 25a: Wooden Bed (east of col)
        var bedCell = CellFinder.StandableCellNear(col.Position + new IntVec3(5, 0, 0), map, 3f);
        var bed = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.WoodLog);
        bed.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(bed, bedCell, map, Rot4.North, WipeMode.Vanish);

        // 25b: Player-faction Husky (north of col)
        var huskyKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Husky") ?? PawnKindDefOf.Muffalo;
        var huskyCell = CellFinder.StandableCellNear(col.Position + new IntVec3(0, 0, 5), map, 3f);
        var husky = PawnGenerator.GeneratePawn(huskyKind, Faction.OfPlayer);
        GenSpawn.Spawn(husky, huskyCell, map);

        // 26: 2-pawn World Caravan
        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(map.Tile, neighbors);
        var carTile = neighbors.FirstOrDefault(t => !Find.World.Impassable(t));
        if (carTile.Valid)
        {
            var p1 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            var p2 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            CaravanMaker.MakeCaravan(new[] { p1, p2 }, Faction.OfPlayer, carTile, addToWorldPawnsIfNotAlready: true);
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        }

        // 27: Fueled PodLauncher + TransportPod (west of col, far from reactor)
        var launcherDef = DefDatabase<ThingDef>.GetNamedSilentFail("PodLauncher");
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        int podId = -1;
        if (launcherDef != null && podDef != null)
        {
            var lCell = CellFinder.StandableCellNear(col.Position + new IntVec3(-8, 0, 0), map, 3f);
            var launcher = (Building)ThingMaker.MakeThing(launcherDef);
            launcher.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(launcher, lCell, map, Rot4.North, WipeMode.Vanish);
            launcher.TryGetComp<CompRefuelable>()?.Refuel(150f);

            var portCell = FuelingPortUtility.GetFuelingPortCell(launcher);
            var pod = (Building)ThingMaker.MakeThing(podDef);
            pod.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(pod, portCell.InBounds(map) ? portCell : lCell + IntVec3.North, map, Rot4.North, WipeMode.Vanish);
            var item = ThingMaker.MakeThing(ThingDefOf.WoodLog);
            item.stackCount = 5;
            var transporter = pod.TryGetComp<CompTransporter>();
            if (transporter != null)
            {
                transporter.groupID = Find.UniqueIDsManager.GetNextTransporterGroupID();
                transporter.GetDirectlyHeldThings().TryAdd(item);
            }
            podId = pod.thingIDNumber;
        }

        // 28: Ship_Reactor (south of col, far from bed and pod)
        var reactorDef = DefDatabase<ThingDef>.GetNamedSilentFail("Ship_Reactor");
        if (reactorDef != null)
        {
            var rCell = CellFinder.StandableCellNear(col.Position + new IntVec3(0, 0, -12), map, 3f);
            var reactor = (Building)ThingMaker.MakeThing(reactorDef);
            reactor.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(reactor, rCell, map, Rot4.North, WipeMode.Vanish);
        }

        Log.Message($"[RimCoop.Probe25_28] setup_done bedId={bed.thingIDNumber} huskyId={husky.thingIDNumber} podId={podId} caravans={Find.WorldObjects?.Caravans?.Count ?? 0}");
    }

    [DebugAction("RimCoop", "Probe client item25 actions", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem25Actions()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) return;

        // 25a: Assign bed to col0
        var bed = map.listerBuildings.AllBuildingsColonistOfDef(ThingDefOf.Bed).LastOrDefault();
        bed?.TryGetComp<CompAssignableToPawn>()?.TryAssignPawn(col);

        // 25b: Enable Obedience training on newly spawned Husky (LastOrDefault)
        var husky = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).LastOrDefault(p => p.RaceProps.Animal && p.training != null);
        if (husky != null)
            husky.training.SetWantedRecursive(TrainableDefOf.Obedience, true);

        // 25c: AutoSlaughter config change via Dialog_AutoSlaughter close
        if (map.autoSlaughterManager?.configs?.Count > 0)
        {
            var dlg = new Dialog_AutoSlaughter(map);
            Find.WindowStack.Add(dlg);
            map.autoSlaughterManager.configs[0].maxTotal = 7;
            Find.WindowStack.TryRemove(dlg, doCloseSound: false);
        }

        Log.Message($"[RimCoop.Probe25Act] bedId={bed?.thingIDNumber ?? -1} colId={col.thingIDNumber} huskyId={husky?.thingIDNumber ?? -1}");
    }

    [DebugAction("RimCoop", "Probe client item26 split caravan", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ProbeClientItem26SplitCaravan()
    {
        var car = Find.WorldObjects?.Caravans?.FirstOrDefault(c => c.Faction == Faction.OfPlayer && c.PawnsListForReading.Count >= 2);
        if (car == null) { Log.Message("[RimCoop.Probe26Split] no_caravan"); return; }

        var dlg = new Dialog_SplitCaravan(car);
        Find.WindowStack.Add(dlg);
        var transField = typeof(Dialog_SplitCaravan).GetField("transferables", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var list = transField?.GetValue(dlg) as List<TransferableOneWay>;
        if (list != null)
        {
            var pawnTow = list.FirstOrDefault(t => t.AnyThing is Pawn);
            pawnTow?.AdjustTo(1);
        }
        var splitMethod = typeof(Dialog_SplitCaravan).GetMethod("TrySplitCaravan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        object? res = splitMethod?.Invoke(dlg, null);
        Log.Message($"[RimCoop.Probe26Split] caravanId={car.ID} res={res}");
    }

    [DebugAction("RimCoop", "Probe client item27 launch pod", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem27LaunchPod()
    {
        var map = Find.CurrentMap;
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        var pod = map != null && podDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(podDef).LastOrDefault() : null;
        var launchable = pod?.TryGetComp<CompLaunchable>();
        if (map == null || launchable == null) { Log.Message("[RimCoop.Probe27Launch] no_pod"); return; }

        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(map.Tile, neighbors);
        var dest = neighbors.FirstOrDefault(t => !Find.World.Impassable(t));
        if (!dest.Valid) { Log.Message("[RimCoop.Probe27Launch] no_dest"); return; }

        launchable.TryLaunch(dest, new TransportersArrivalAction_FormCaravan());
        Log.Message($"[RimCoop.Probe27Launch] podId={pod!.thingIDNumber} dest={dest.tileId}");
    }

    [DebugAction("RimCoop", "Probe client item28 ship start", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem28ShipStart()
    {
        var map = Find.CurrentMap;
        var reactorDef = DefDatabase<ThingDef>.GetNamedSilentFail("Ship_Reactor");
        var reactor = map != null && reactorDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(reactorDef).LastOrDefault() : null;
        if (reactor == null) { Log.Message("[RimCoop.Probe28Start] no_reactor"); return; }
        ShipCountdown.InitiateCountdown(reactor);
        Log.Message($"[RimCoop.Probe28Start] reactorId={reactor.thingIDNumber} counting={ShipCountdown.CountingDown}");
    }

    [DebugAction("RimCoop", "Probe client item28 ship cancel", allowedGameStates = AllowedGameStates.Invalid)]
    private static void ProbeClientItem28ShipCancel()
    {
        ShipCountdown.CancelCountdown();
        Log.Message($"[RimCoop.Probe28Cancel] counting={ShipCountdown.CountingDown}");
    }

    [DebugAction("RimCoop", "Log item25_28 probe", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogItem25To28Probe()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        var bed = map?.listerBuildings?.AllBuildingsColonistOfDef(ThingDefOf.Bed)?.LastOrDefault();
        int bedOwnerId = bed?.TryGetComp<CompAssignableToPawn>()?.AssignedPawnsForReading?.FirstOrDefault()?.thingIDNumber ?? -1;
        var husky = map?.mapPawns?.SpawnedPawnsInFaction(Faction.OfPlayer)?.LastOrDefault(p => p.RaceProps.Animal && p.training != null);
        bool huskyObed = husky?.training?.GetWanted(TrainableDefOf.Obedience) ?? false;
        int autoMax0 = map?.autoSlaughterManager?.configs?.Count > 0 ? map.autoSlaughterManager.configs[0].maxTotal : -99;
        int caravans = Find.WorldObjects?.Caravans?.Count ?? 0;
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        int pods = (map != null && podDef != null) ? map.listerBuildings.AllBuildingsColonistOfDef(podDef).Count() : 0;
        Log.Message(
            $"[RimCoop.Probe25_28] col0Id={col?.thingIDNumber ?? -1} bedOwnerId={bedOwnerId} " +
            $"huskyObed={huskyObed} autoMax0={autoMax0} caravans={caravans} pods={pods} " +
            $"shipCounting={ShipCountdown.CountingDown}");
    }

    [DebugAction("RimCoop", "Probe setup item34_35", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetupItem34To35()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) { Log.Message("[RimCoop.Probe34_35] no_map"); return; }

        // 34c: Ensure at least 1 Stockpile zone exists
        if (map.zoneManager.AllZones.Count == 0)
        {
            var z = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(z);
            var zCell = CellFinder.StandableCellNear(col.Position + new IntVec3(3, 0, 3), map, 3f);
            if (zCell.IsValid) z.AddCell(zCell);
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(map, MapSubstateKind.Zones);
        }

        // 35a/b/c: Trained Husky with Obedience complete
        var huskyKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Husky") ?? PawnKindDefOf.Muffalo;
        var hCell = CellFinder.StandableCellNear(col.Position + new IntVec3(0, 0, 5), map, 3f);
        var husky = PawnGenerator.GeneratePawn(huskyKind, Faction.OfPlayer);
        GenSpawn.Spawn(husky, hCell, map);
        husky.training?.Train(TrainableDefOf.Obedience, col, complete: true);
        if (husky.playerSettings != null)
        {
            husky.playerSettings.Master = null;
            husky.playerSettings.followDrafted = false;
        }

        // 35d: WindTurbine + tree in its auto-cut zone
        var turbDef = DefDatabase<ThingDef>.GetNamedSilentFail("WindTurbine");
        var treeDef = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_TreeOak")
            ?? DefDatabase<ThingDef>.GetNamedSilentFail("Plant_TreePine")
            ?? DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Brambles");
        int turbId = -1;
        if (turbDef != null)
        {
            var tCell = CellFinder.StandableCellNear(col.Position + new IntVec3(-10, 0, 0), map, 4f);
            var turb = (Building)ThingMaker.MakeThing(turbDef);
            turb.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(turb, tCell, map, Rot4.North, WipeMode.Vanish);
            turbId = turb.thingIDNumber;
            var autoCut = turb.TryGetComp<CompAutoCut>();
            if (autoCut != null && treeDef != null)
            {
                autoCut.autoCut = true;
                var cutCell = autoCut.GetAutoCutCells().FirstOrDefault(c => c.InBounds(map) && c.Standable(map));
                if (cutCell.IsValid)
                {
                    var plant = ThingMaker.MakeThing(treeDef);
                    GenSpawn.Spawn(plant, cutCell, map, Rot4.North, WipeMode.Vanish);
                }
            }
        }

        Log.Message($"[RimCoop.Probe34_35] setup_done huskyId={husky.thingIDNumber} turbId={turbId} zones={map.zoneManager.AllZones.Count}");
    }

    [DebugAction("RimCoop", "Probe client item34_35 actions", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem34To35Actions()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) return;

        // 34a: Faction rename
        NamePlayerFactionDialogUtility.Named("RimCoopFaction");

        // 34b: Pawn rename via Dialog_NamePawn close
        var nameDlg = new Dialog_NamePawn(col, NameFilter.First | NameFilter.Nick | NameFilter.Last, NameFilter.None, null, null);
        Find.WindowStack.Add(nameDlg);
        col.Name = new NameTriple("Alex", "RimNick", "Star");
        Find.WindowStack.TryRemove(nameDlg, doCloseSound: false);

        // 34c: Zone rename via Dialog_RenameZone close
        var zone = map.zoneManager.AllZones.FirstOrDefault();
        if (zone != null)
        {
            var zDlg = new Dialog_RenameZone(zone);
            Find.WindowStack.Add(zDlg);
            var curNameField = typeof(Dialog_Rename<Zone>).GetField("curName", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            curNameField?.SetValue(zDlg, "RimDepot");
            zone.RenamableLabel = "RimDepot";
            Find.WindowStack.TryRemove(zDlg, doCloseSound: false);
        }

        // 35a/b/c: Husky Master, FollowDrafted, Slaughter designation
        var husky = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).LastOrDefault(p => p.RaceProps.Animal && p.playerSettings != null);
        if (husky != null)
        {
            husky.playerSettings.Master = col;

            var followWorker = new PawnColumnWorker_FollowDrafted();
            var setFollow = typeof(PawnColumnWorker_FollowDrafted).GetMethod("SetValue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            setFollow?.Invoke(followWorker, new object?[] { husky, true, null });

            var slaughterWorker = DefDatabase<PawnColumnDef>.GetNamedSilentFail("Slaughter")?.Worker ?? new PawnColumnWorker_Slaughter();
            var confirmSlaughter = typeof(PawnColumnWorker_Designator).GetMethod("DesignationConfirmed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            confirmSlaughter?.Invoke(slaughterWorker, new object?[] { husky });
        }

        // 35d: WindTurbine AutoCut CutNow
        var turbDef = DefDatabase<ThingDef>.GetNamedSilentFail("WindTurbine");
        var turb = turbDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(turbDef).LastOrDefault() : null;
        turb?.TryGetComp<CompAutoCut>()?.DesignatePlantsToCut();

        Log.Message($"[RimCoop.Probe34_35Act] colId={col.thingIDNumber} huskyId={husky?.thingIDNumber ?? -1} turbId={turb?.thingIDNumber ?? -1}");
    }

    [DebugAction("RimCoop", "Log item34_35 probe", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogItem34To35Probe()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        string factionName = Faction.OfPlayer?.Name ?? "none";
        string col0Nick = (col?.Name as NameTriple)?.Nick ?? col?.LabelShort ?? "none";
        string zone0Label = map?.zoneManager?.AllZones?.FirstOrDefault()?.RenamableLabel ?? "none";
        var husky = map?.mapPawns?.SpawnedPawnsInFaction(Faction.OfPlayer)?.LastOrDefault(p => p.RaceProps.Animal && p.playerSettings != null);
        int huskyMasterId = husky?.playerSettings?.Master?.thingIDNumber ?? -1;
        bool followDrafted = husky?.playerSettings?.followDrafted ?? false;
        bool huskySlaughter = husky != null && map?.designationManager?.DesignationOn(husky, DesignationDefOf.Slaughter) != null;
        int cutDes = map?.designationManager?.SpawnedDesignationsOfDef(DesignationDefOf.CutPlant)?.Count() ?? 0;
        Log.Message(
            $"[RimCoop.Probe34_35] col0Id={col?.thingIDNumber ?? -1} faction=\"{factionName}\" " +
            $"col0Nick=\"{col0Nick}\" zone0=\"{zone0Label}\" huskyMasterId={huskyMasterId} " +
            $"followDrafted={followDrafted} huskySlaughter={huskySlaughter} cutDes={cutDes}");
    }

    [DebugAction("RimCoop", "Probe setup item36_37", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetupItem36To37()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) { Log.Message("[RimCoop.Probe36_37] no_map"); return; }

        // 36a: TransportPod with WoodLog inside its innerContainer (uses ITab_ContentsTransporter : ITab_ContentsBase)
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        int podId = -1;
        if (podDef != null)
        {
            var pCell = CellFinder.StandableCellNear(col.Position + new IntVec3(5, 0, 0), map, 3f);
            var pod = (Building)ThingMaker.MakeThing(podDef);
            pod.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(pod, pCell, map, Rot4.North, WipeMode.Vanish);
            var wood = ThingMaker.MakeThing(ThingDefOf.WoodLog);
            wood.stackCount = 5;
            pod.TryGetComp<CompTransporter>()?.GetDirectlyHeldThings().TryAdd(wood);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pod, map);
            podId = pod.thingIDNumber;
        }

        // 36b: Wooden Wall for Designator_PaintBuilding (colorDef)
        var wCell = CellFinder.StandableCellNear(col.Position + new IntVec3(-5, 0, 0), map, 3f);
        var wall = (Building)ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
        wall.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(wall, wCell, map, Rot4.North, WipeMode.Vanish);

        // 37: Anomaly PitGate (MapPortal)
        var pitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PitGate");
        int pitId = -1;
        if (pitDef != null)
        {
            var gCell = CellFinder.StandableCellNear(col.Position + new IntVec3(0, 0, 8), map, 4f);
            var pit = (Building)ThingMaker.MakeThing(pitDef);
            GenSpawn.Spawn(pit, gCell, map, Rot4.North, WipeMode.Vanish);
            var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            pit.GetType().GetField("tickOpened", bf)?.SetValue(pit, Find.TickManager.TicksGame - 1000);
            pit.GetType().GetField("currentIncident", bf)?.SetValue(pit, null);
            pit.GetType().GetField("numIncidentsFired", bf)?.SetValue(pit, 1);
            pit.GetType().GetField("lastIncidentTick", bf)?.SetValue(pit, Find.TickManager.TicksGame);
            pit.GetType().GetField("nextIncidentTick", bf)?.SetValue(pit, -999999);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pit, map);
            pitId = pit.thingIDNumber;
        }

        Log.Message($"[RimCoop.Probe36_37] setup_done podId={podId} wallId={wall.thingIDNumber} pitId={pitId}");
    }

    [DebugAction("RimCoop", "Probe client item36_37 actions", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem36To37Actions()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) return;

        // 36a: Drop WoodLog from TransportPod via ITab_ContentsTransporter.OnDropThing
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        var pod = podDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(podDef).LastOrDefault() : null;
        if (pod != null)
        {
            Find.Selector.ClearSelection();
            Find.Selector.Select(pod, playSound: false, forceDesignatorDeselect: false);
            var tab = pod.GetInspectTabs()?.OfType<ITab_ContentsBase>().FirstOrDefault();
            var item = pod.TryGetComp<CompTransporter>()?.innerContainer?.FirstOrDefault();
            if (tab != null && item != null)
            {
                var dropM = typeof(ITab_ContentsBase).GetMethod("OnDropThing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(Thing), typeof(int) }, null);
                dropM?.Invoke(tab, new object[] { item, item.stackCount });
            }
        }

        // 36b: Paint wooden wall with a Structure ColorDef via Designator_PaintBuilding
        var wall = map.listerBuildings.AllBuildingsColonistOfDef(ThingDefOf.Wall).LastOrDefault();
        var colorDef = DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault(c => c.colorType == ColorType.Structure);
        if (wall != null && colorDef != null)
        {
            var paintDes = new Designator_PaintBuilding();
            var colorField = typeof(Designator_Paint).GetField("colorDef", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            colorField?.SetValue(paintDes, colorDef);
            paintDes.DesignateSingleCell(wall.Position);
        }

        // 37: Enter PitGate via Dialog_EnterPortal.TryAccept
        var pitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PitGate");
        var portal = pitDef != null ? map.listerThings.ThingsOfDef(pitDef).OfType<MapPortal>().LastOrDefault() : null;
        int portalTrCount = -1;
        if (portal != null)
        {
            var dlg = new Dialog_EnterPortal(portal);
            Find.WindowStack.Add(dlg);
            var transField = typeof(Dialog_EnterPortal).GetField("transferables", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var list = transField?.GetValue(dlg) as List<TransferableOneWay>;
            portalTrCount = list?.Count ?? -2;
            var pawnTr = list?.FirstOrDefault(t => t.AnyThing is Pawn);
            pawnTr?.AdjustTo(1);
            var itemTr = list?.FirstOrDefault(t => t.AnyThing != null && t.AnyThing is not Pawn && t.MaxCount > 0);
            itemTr?.AdjustTo(1);
            var acceptM = typeof(Dialog_EnterPortal).GetMethod("TryAccept", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            acceptM?.Invoke(dlg, null);
            Find.WindowStack.TryRemove(dlg, doCloseSound: false);
        }

        Log.Message($"[RimCoop.Probe36_37Act] podId={pod?.thingIDNumber ?? -1} wallId={wall?.thingIDNumber ?? -1} color={colorDef?.defName ?? "none"} portalId={portal?.thingIDNumber ?? -1} trCount={portalTrCount}");
    }

    [DebugAction("RimCoop", "Probe host open pitgate pocketmap", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeHostOpenPitGatePocketMap()
    {
        var map = Find.CurrentMap;
        var pitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PitGate");
        var portal = map != null && pitDef != null ? map.listerThings.ThingsOfDef(pitDef).OfType<MapPortal>().LastOrDefault() : null;
        if (portal == null) { Log.Message("[RimCoop.Probe37Pocket] no_portal"); return; }
        LongEventHandler.QueueLongEvent(() =>
        {
            var pocket = portal.GetOtherMap();
            Log.Message($"[RimCoop.Probe37Pocket] maps={Find.Maps?.Count ?? 0} pocketId={pocket?.uniqueID ?? -1}");
        }, "GeneratingMap", doAsynchronously: false, null);
        Log.Message($"[RimCoop.Probe37Pocket] queued portalId={portal.thingIDNumber}");
    }

    [DebugAction("RimCoop", "Log item36_37 probe", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogItem36To37Probe()
    {
        var map = Find.CurrentMap;
        var podDef = DefDatabase<ThingDef>.GetNamedSilentFail("TransportPod");
        var pod = map != null && podDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(podDef).LastOrDefault() : null;
        int podItems = pod?.TryGetComp<CompTransporter>()?.innerContainer?.Count ?? -1;
        var wall = map?.listerBuildings?.AllBuildingsColonistOfDef(ThingDefOf.Wall)?.LastOrDefault();
        var paintDes = wall != null ? map?.designationManager?.DesignationOn(wall, DesignationDefOf.PaintBuilding) : null;
        string paintColor = paintDes?.colorDef?.defName ?? "none";
        var pitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PitGate");
        var portal = map != null && pitDef != null ? map.listerThings.ThingsOfDef(pitDef).OfType<MapPortal>().LastOrDefault() : null;
        int portalLoad = portal?.leftToLoad?.Count ?? -1;
        int maps = Find.Maps?.Count ?? 0;
        Log.Message($"[RimCoop.Probe36_37] podItems={podItems} paintColor=\"{paintColor}\" portalLoad={portalLoad} maps={maps}");
    }

    [DebugAction("RimCoop", "Probe setup item38_40", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeSetupItem38To40()
    {
        var map = Find.CurrentMap;
        var col = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || col == null) return;

        // 39a: Spawn a fresh mechanitor colonist (with MechlinkImplant before spawn so Client gets mechanitor via ThingSpawn)
        var mechReq = new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer,
            forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false,
            fixedBiologicalAge: 28f, fixedChronologicalAge: 28f);
        var mechPawn = PawnGenerator.GeneratePawn(mechReq);
        if (HediffDefOf.MechlinkImplant != null)
            mechPawn.health.AddHediff(HediffDefOf.MechlinkImplant, mechPawn.health.hediffSet.GetBrain());
        var mCell = CellFinder.StandableCellNear(col.Position + new IntVec3(4, 0, 0), map, 4f);
        GenSpawn.Spawn(mechPawn, mCell, map, Rot4.South, WipeMode.Vanish);

        // 39b: Spawn a player baby pawn for ITab_Pawn_Feeding / SetAutofeeder
        var babyReq = new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer,
            forceGenerateNewPawn: true, allowDead: false, allowDowned: true, canGeneratePawnRelations: false,
            fixedBiologicalAge: 0.1f, fixedChronologicalAge: 0.1f);
        babyReq.AllowedDevelopmentalStages = DevelopmentalStage.Baby;
        var babyPawn = PawnGenerator.GeneratePawn(babyReq);
        var bCell = CellFinder.StandableCellNear(col.Position + new IntVec3(-4, 0, 0), map, 4f);
        GenSpawn.Spawn(babyPawn, bCell, map, Rot4.South, WipeMode.Vanish);

        // 40: Spawn StandingLamp for CompGlower custom color sync
        var lampDef = DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
        int lampId = -1;
        if (lampDef != null)
        {
            var lCell = CellFinder.StandableCellNear(col.Position + new IntVec3(0, 0, 5), map, 4f);
            var lamp = (Building)ThingMaker.MakeThing(lampDef);
            lamp.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(lamp, lCell, map, Rot4.North, WipeMode.Vanish);
            lampId = lamp.thingIDNumber;
        }

        Log.Message($"[RimCoop.Probe38_40] setup_done mechId={mechPawn.thingIDNumber} groups={mechPawn.mechanitor?.controlGroups?.Count ?? -1} babyId={babyPawn.thingIDNumber} lampId={lampId}");
    }

    [DebugAction("RimCoop", "Probe client item38_40 actions", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void ProbeClientItem38To40Actions()
    {
        var map = Find.CurrentMap;
        if (map == null) return;

        // 38a: Dialog_MedicalDefaults
        if (Find.PlaySettings != null)
        {
            var medDlg = new Dialog_MedicalDefaults();
            Find.WindowStack.Add(medDlg);
            Find.PlaySettings.defaultCareForColonist = MedicalCareCategory.NoCare;
            Find.WindowStack.TryRemove(medDlg, doCloseSound: false);
        }

        // 38b: Dialog_RewardPrefsConfig
        var firstFac = Find.FactionManager?.AllFactionsListForReading?.FirstOrDefault(f => f != null && !f.IsPlayer);
        if (firstFac != null)
        {
            var rewDlg = new Dialog_RewardPrefsConfig();
            Find.WindowStack.Add(rewDlg);
            firstFac.allowGoodwillRewards = !firstFac.allowGoodwillRewards;
            Find.WindowStack.TryRemove(rewDlg, doCloseSound: false);
        }

        // 39a: Dialog_RechargeSettings
        var mechPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.mechanitor?.controlGroups != null && p.mechanitor.controlGroups.Count > 0);
        var group = mechPawn?.mechanitor?.controlGroups?.FirstOrDefault();
        if (group != null)
        {
            var rechDlg = new Dialog_RechargeSettings(group);
            Find.WindowStack.Add(rechDlg);
            group.mechRechargeThresholds = new FloatRange(0.25f, 0.85f);
            Find.WindowStack.TryRemove(rechDlg, doCloseSound: false);
        }

        // 39b: Baby Autofeeder
        var baby = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.DevelopmentalStage.Baby());
        var adult = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.DevelopmentalStage.Baby());
        if (baby?.mindState != null && adult != null)
        {
            baby.mindState.SetAutofeeder(adult, AutofeedMode.Urgent);
        }

        // 40: CompGlower color
        var lampDef = DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
        var lamp = lampDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(lampDef).LastOrDefault() : null;
        var glower = lamp?.TryGetComp<CompGlower>();
        if (glower != null)
        {
            glower.GlowColor = new ColorInt(0, 255, 128, 0);
        }

        Log.Message($"[RimCoop.Probe38_40Act] facId={firstFac?.loadID ?? -1} mechId={mechPawn?.thingIDNumber ?? -1} babyId={baby?.thingIDNumber ?? -1} adultId={adult?.thingIDNumber ?? -1} lampId={lamp?.thingIDNumber ?? -1}");
    }

    [DebugAction("RimCoop", "Log item38_40 probe", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogItem38To40Probe()
    {
        var map = Find.CurrentMap;
        string medColonist = Find.PlaySettings?.defaultCareForColonist.ToString() ?? "none";
        var firstFac = Find.FactionManager?.AllFactionsListForReading?.FirstOrDefault(f => f != null && !f.IsPlayer);
        string facGoodwill = firstFac != null ? firstFac.allowGoodwillRewards.ToString() : "none";

        var mechPawn = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => p.mechanitor?.controlGroups != null && p.mechanitor.controlGroups.Count > 0);
        var group = mechPawn?.mechanitor?.controlGroups?.FirstOrDefault();
        string mechRange = group != null
            ? $"{group.mechRechargeThresholds.min:F2}-{group.mechRechargeThresholds.max:F2}"
            : "none";

        var baby = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => p.DevelopmentalStage.Baby());
        var adult = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => !p.DevelopmentalStage.Baby());
        string autofeed = (baby?.mindState != null && adult != null)
            ? baby.mindState.AutofeedSetting(adult).ToString()
            : "none";

        var lampDef = DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
        var lamp = map != null && lampDef != null ? map.listerBuildings.AllBuildingsColonistOfDef(lampDef).LastOrDefault() : null;
        var glower = lamp?.TryGetComp<CompGlower>();
        string lampColor = glower != null
            ? $"{glower.GlowColor.r},{glower.GlowColor.g},{glower.GlowColor.b}"
            : "none";

        Log.Message($"[RimCoop.Probe38_40] medColonist={medColonist} facGoodwill={facGoodwill} mechRange={mechRange} autofeed={autofeed} lampColor=\"{lampColor}\"");
    }

    [DebugAction("RimCoop", "Log verse errors", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogVerseErrors()
    {
        var errs = new List<string>();
        foreach (var m in Log.Messages)
        {
            if (m.type == LogMessageType.Error)
            {
                string txt = (m.text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                if (txt.Length > 260) txt = txt.Substring(0, 260);
                errs.Add(txt);
            }
        }
        string sample = errs.Count > 0 ? string.Join(" || ", errs.Take(5)) : "none";
        Log.Message($"[RimCoop.VerseErrors] count={errs.Count} sample={sample}");
    }

    [DebugAction("RimCoop", "VE Compat: Grant psycaster", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatGrantPsycaster()
    {
        var pawn = Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (pawn == null) { Log.Message("[RimCoop.VEProbe] no_colonist"); return; }

        var psylinkDef = DefDatabase<HediffDef>.GetNamedSilentFail("PsychicAmplifier");
        if (psylinkDef != null && !pawn.health.hediffSet.HasHediff(psylinkDef))
            pawn.health.AddHediff(psylinkDef, pawn.health.hediffSet.GetBrain());

        var hediffType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
        var vpeHediff = hediffType != null ? pawn.health.hediffSet.hediffs.FirstOrDefault(h => hediffType.IsInstanceOfType(h)) : null;
        if (vpeHediff == null && hediffType != null)
        {
            var vpeDef = DefDatabase<HediffDef>.GetNamedSilentFail("VPE_PsycastAbilityImplant");
            if (vpeDef != null) vpeHediff = pawn.health.AddHediff(vpeDef, pawn.health.hediffSet.GetBrain());
        }
        if (vpeHediff != null)
        {
            HarmonyLib.AccessTools.Field(vpeHediff.GetType(), "points")?.SetValue(vpeHediff, 5);
        }
        pawn.psychicEntropy?.OffsetPsyfocusDirectly(1f);
        Log.Message($"[RimCoop.VEProbe] granted pawn={pawn.LabelShortCap} hasVpeHediff={vpeHediff != null}");
    }

    [DebugAction("RimCoop", "VE Compat: Log psycaster", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatLogPsycaster()
    {
        var pawn = Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (pawn == null) { Log.Message("[RimCoop.VEProbe] no_colonist"); return; }

        var hediffType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
        var vpeHediff = hediffType != null ? pawn.health.hediffSet.hediffs.FirstOrDefault(h => hediffType.IsInstanceOfType(h)) : null;
        int lvl = -1, pts = -1, statPts = -1, paths = -1;
        if (vpeHediff != null)
        {
            lvl = (int)(HarmonyLib.AccessTools.Field(vpeHediff.GetType(), "level")?.GetValue(vpeHediff) ?? -1);
            pts = (int)(HarmonyLib.AccessTools.Field(vpeHediff.GetType(), "points")?.GetValue(vpeHediff) ?? -1);
            statPts = (int)(HarmonyLib.AccessTools.Field(vpeHediff.GetType(), "statUpgradePoints")?.GetValue(vpeHediff) ?? -1);
            var upList = HarmonyLib.AccessTools.Field(vpeHediff.GetType(), "unlockedPaths")?.GetValue(vpeHediff) as System.Collections.ICollection;
            paths = upList?.Count ?? 0;
        }

        var compType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities");
        var comp = compType != null ? pawn.AllComps.FirstOrDefault(c => compType.IsInstanceOfType(c)) : null;
        var abNames = new List<string>();
        if (comp != null && HarmonyLib.AccessTools.Property(compType, "LearnedAbilities")?.GetValue(comp) is System.Collections.IEnumerable abs)
        {
            foreach (var ab in abs)
            {
                var def = HarmonyLib.AccessTools.Field(ab.GetType(), "def")?.GetValue(ab) as Def;
                if (def != null) abNames.Add(def.defName);
            }
        }
        string jobName = pawn.CurJobDef?.defName ?? "none";
        float psyfocus = pawn.psychicEntropy?.CurrentPsyfocus ?? -1f;
        var protDef = DefDatabase<HediffDef>.GetNamedSilentFail("VPE_Protection");
        bool hasProt = protDef != null && pawn.health.hediffSet.HasHediff(protDef);
        Log.Message($"[RimCoop.VEProbe] state pawn={pawn.LabelShortCap} lvl={lvl} pts={pts} statPts={statPts} paths={paths} abilities=[{string.Join(",", abNames)}] psyfocus={psyfocus:F2} hasProt={hasProt} curJob={jobName}");
    }

    [DebugAction("RimCoop", "VE Compat: Client upgrade VPE", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatClientUpgradeVpe()
    {
        var pawn = Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (pawn == null) { Log.Message("[RimCoop.VEProbe] no_colonist"); return; }

        var hediffType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.Hediff_PsycastAbilities");
        var vpeHediff = hediffType != null ? pawn.health.hediffSet.hediffs.FirstOrDefault(h => hediffType.IsInstanceOfType(h)) : null;
        var pathDefType = GenTypes.GetTypeInAnyAssembly("VanillaPsycastsExpanded.PsycasterPathDef");
        var compType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities");
        var abDefType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.AbilityDef");
        var comp = compType != null ? pawn.AllComps.FirstOrDefault(c => compType.IsInstanceOfType(c)) : null;

        if (vpeHediff == null || comp == null || pathDefType == null || abDefType == null)
        {
            Log.Message($"[RimCoop.VEProbe] missing_refs hediff={vpeHediff != null} comp={comp != null}");
            return;
        }

        // 1. Spend 1 point + ImproveStats(1)
        HarmonyLib.AccessTools.Method(hediffType, "SpentPoints", new[] { typeof(int) })?.Invoke(vpeHediff, new object[] { 1 });
        HarmonyLib.AccessTools.Method(hediffType, "ImproveStats", new[] { typeof(int) })?.Invoke(vpeHediff, new object[] { 1 });

        // 2. Spend 1 point + UnlockPath(VPE_Archon or first path)
        var pathDef = GenDefDatabase.GetDefSilentFail(pathDefType, "VPE_Archon")
            ?? GenDefDatabase.GetAllDefsInDatabaseForDef(pathDefType).FirstOrDefault();
        if (pathDef != null)
        {
            HarmonyLib.AccessTools.Method(hediffType, "SpentPoints", new[] { typeof(int) })?.Invoke(vpeHediff, new object[] { 1 });
            HarmonyLib.AccessTools.Method(hediffType, "UnlockPath", new[] { pathDefType })?.Invoke(vpeHediff, new object[] { pathDef });
        }

        // 3. Spend 1 point + GiveAbility(VPE_WordofTrust or VPE_WordofProtection or first VPE ability)
        var abDef = GenDefDatabase.GetDefSilentFail(abDefType, "VPE_WordofProtection")
            ?? GenDefDatabase.GetDefSilentFail(abDefType, "VPE_WordofTrust")
            ?? GenDefDatabase.GetAllDefsInDatabaseForDef(abDefType).FirstOrDefault();
        if (abDef != null)
        {
            HarmonyLib.AccessTools.Method(hediffType, "SpentPoints", new[] { typeof(int) })?.Invoke(vpeHediff, new object[] { 1 });
            HarmonyLib.AccessTools.Method(compType, "GiveAbility", new[] { abDefType })?.Invoke(comp, new object[] { abDef });
        }

        Log.Message($"[RimCoop.VEProbe] triggered_upgrade path={pathDef?.defName ?? "none"} ability={abDef?.defName ?? "none"}");
    }

    [DebugAction("RimCoop", "VE Compat: Client cast VEF", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatClientCastVef()
    {
        var pawn = Find.CurrentMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (pawn == null) { Log.Message("[RimCoop.VEProbe] no_colonist"); return; }

        var compType = GenTypes.GetTypeInAnyAssembly("VEF.Abilities.CompAbilities");
        var comp = compType != null ? pawn.AllComps.FirstOrDefault(c => compType.IsInstanceOfType(c)) : null;
        if (comp == null) { Log.Message("[RimCoop.VEProbe] no_comp"); return; }

        object? targetAb = null;
        string abName = "none";
        if (HarmonyLib.AccessTools.Property(compType, "LearnedAbilities")?.GetValue(comp) is System.Collections.IEnumerable abs)
        {
            foreach (var ab in abs)
            {
                var def = HarmonyLib.AccessTools.Field(ab.GetType(), "def")?.GetValue(ab) as Def;
                if (def != null)
                {
                    targetAb = ab;
                    abName = def.defName;
                    break;
                }
            }
        }
        if (targetAb == null) { Log.Message("[RimCoop.VEProbe] no_learned_ability"); return; }

        var castMethod = HarmonyLib.AccessTools.Method(targetAb.GetType(), "CreateCastJob", new[] { typeof(GlobalTargetInfo[]) });
        castMethod?.Invoke(targetAb, new object[] { new[] { new GlobalTargetInfo(pawn) } });
        Log.Message($"[RimCoop.VEProbe] triggered_cast ability={abName} target={pawn.LabelShortCap}");
    }

    [DebugAction("RimCoop", "VE Compat: Spawn VVE", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatSpawnVve()
    {
        var map = Find.CurrentMap;
        var colonist = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || colonist == null) { Log.Message("[RimCoop.VVEProbe] no_map_or_colonist"); return; }

        var vehDefType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleDef");
        var vehPawnType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn");
        var spawnerType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleSpawner");
        if (vehDefType == null || vehPawnType == null || spawnerType == null)
        {
            Log.Message($"[RimCoop.VVEProbe] missing_types def={vehDefType != null} pawn={vehPawnType != null} spawner={spawnerType != null}");
            return;
        }

        var vdef = GenDefDatabase.GetDefSilentFail(vehDefType, "VVE_Bunsen")
            ?? GenDefDatabase.GetDefSilentFail(vehDefType, "VVE_BangBus")
            ?? GenDefDatabase.GetAllDefsInDatabaseForDef(vehDefType).FirstOrDefault();
        if (vdef == null) { Log.Message("[RimCoop.VVEProbe] no_vehicle_def"); return; }

        Thing? vehicle = null;
        foreach (var m in spawnerType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
        {
            if (m.Name != "GenerateVehicle") continue;
            var ps = m.GetParameters();
            if (ps.Length >= 2 && ps[0].ParameterType.IsAssignableFrom(vehDefType))
            {
                var args = new object?[ps.Length];
                args[0] = vdef;
                args[1] = Faction.OfPlayer;
                for (int i = 2; i < ps.Length; i++)
                    args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                vehicle = m.Invoke(null, args) as Thing;
                if (vehicle != null) break;
            }
        }
        if (vehicle == null) { Log.Message("[RimCoop.VVEProbe] generate_failed"); return; }

        var spawnCell = CellFinder.StandableCellNear(colonist.Position, map, 6f);
        GenSpawn.Spawn(vehicle, spawnCell, map, Rot4.North);
        var refuelable = (vehicle as ThingWithComps)?.TryGetComp<CompRefuelable>();
        if (refuelable != null)
            refuelable.Refuel(refuelable.Props.fuelCapacity);

        Log.Message($"[RimCoop.VVEProbe] spawned def={vdef.defName} id={vehicle.thingIDNumber} pos=({spawnCell.x},{spawnCell.z})");
    }

    [DebugAction("RimCoop", "VE Compat: Client board and fire VVE", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatClientBoardAndFireVve()
    {
        var map = Find.CurrentMap;
        var vehPawnType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn");
        if (map == null || vehPawnType == null) { Log.Message("[RimCoop.VVEProbe] no_map_or_type"); return; }

        var vehicle = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => vehPawnType.IsInstanceOfType(p));
        var colonist = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
        if (vehicle == null || colonist == null)
        {
            Log.Message($"[RimCoop.VVEProbe] missing_entities vehicle={vehicle != null} colonist={colonist != null}");
            return;
        }

        // 1. BoardPawn (Soft relay -> HostOnly)
        var boardMethod = HarmonyLib.AccessTools.Method(vehPawnType, "BoardPawn", new[] { typeof(Pawn) });
        boardMethod?.Invoke(vehicle, new object[] { colonist });

        // 2. Turret SetTarget (Soft relay -> HostOnly)
        bool turretTargeted = false;
        var compTurretsType = GenTypes.GetTypeInAnyAssembly("Vehicles.CompVehicleTurrets");
        var compTurrets = compTurretsType != null ? vehicle.AllComps.FirstOrDefault(c => compTurretsType.IsInstanceOfType(c)) : null;
        if (compTurrets != null && HarmonyLib.AccessTools.Property(compTurretsType, "Turrets")?.GetValue(compTurrets) is System.Collections.IEnumerable turrets)
        {
            foreach (var t in turrets)
            {
                var setTarget = HarmonyLib.AccessTools.Method(t.GetType(), "SetTarget", new[] { typeof(LocalTargetInfo) });
                if (setTarget != null)
                {
                    var tgtCell = vehicle.Position + new IntVec3(8, 0, 0);
                    setTarget.Invoke(t, new object[] { new LocalTargetInfo(tgtCell) });
                    turretTargeted = true;
                    break;
                }
            }
        }
        Log.Message($"[RimCoop.VVEProbe] client_board_fire vehicle={vehicle.def.defName} pawn={colonist.LabelShortCap} turretTargeted={turretTargeted}");
    }

    [DebugAction("RimCoop", "VE Compat: Log VVE", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void VeCompatLogVve()
    {
        var map = Find.CurrentMap;
        var vehPawnType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn");
        if (map == null || vehPawnType == null) { Log.Message("[RimCoop.VVEProbe] no_map_or_type"); return; }

        var vehicles = map.mapPawns.AllPawnsSpawned.Where(p => vehPawnType.IsInstanceOfType(p)).ToList();
        int aboard = 0;
        string turretTargetStr = "none";
        if (vehicles.Count > 0)
        {
            var v = vehicles[0];
            if (HarmonyLib.AccessTools.Property(vehPawnType, "AllPawnsAboard")?.GetValue(v) is System.Collections.ICollection col)
                aboard = col.Count;
            var compTurretsType = GenTypes.GetTypeInAnyAssembly("Vehicles.CompVehicleTurrets");
            var compTurrets = compTurretsType != null ? v.AllComps.FirstOrDefault(c => compTurretsType.IsInstanceOfType(c)) : null;
            if (compTurrets != null && HarmonyLib.AccessTools.Property(compTurretsType, "Turrets")?.GetValue(compTurrets) is System.Collections.IEnumerable turrets)
            {
                foreach (var t in turrets)
                {
                    var tgtProp = HarmonyLib.AccessTools.Property(t.GetType(), "Target") ?? HarmonyLib.AccessTools.Property(t.GetType(), "CurrentTarget");
                    var tgtField = HarmonyLib.AccessTools.Field(t.GetType(), "targetInfo");
                    object? tgtVal = tgtProp?.GetValue(t) ?? tgtField?.GetValue(t);
                    if (tgtVal != null) { turretTargetStr = tgtVal.ToString() ?? "set"; break; }
                }
            }
        }
        Log.Message($"[RimCoop.VVEProbe] state vehicles={vehicles.Count} aboard={aboard} turretTarget={turretTargetStr}");
    }

    [DebugAction("RimCoop", "VE Compat: Client configure and send vehicle caravan", allowedGameStates = AllowedGameStates.Playing)]
    private static void VeCompatClientConfigureAndSendVehicleCaravan() =>
        ConfigureAndSubmitOpenVehicleCaravanDialog(instant: false);

    [DebugAction("RimCoop", "VE Compat: Client instant send vehicle caravan", allowedGameStates = AllowedGameStates.Playing)]
    private static void VeCompatClientInstantSendVehicleCaravan() =>
        ConfigureAndSubmitOpenVehicleCaravanDialog(instant: true);

    private static void ConfigureAndSubmitOpenVehicleCaravanDialog(bool instant)
    {
        var dlg = Find.WindowStack?.WindowOfType<Dialog_FormCaravan>();
        var vehPawnType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehiclePawn");
        if (dlg?.transferables == null || vehPawnType == null)
        {
            Log.Message($"[RimCoop.VVEProbe] no_open_form_caravan dlg={dlg != null} vehType={vehPawnType != null}");
            return;
        }

        Pawn? selectedVehicle = null;
        Pawn? selectedDriver = null;
        for (int i = 0; i < dlg.transferables.Count; i++)
        {
            var tr = dlg.transferables[i];
            if (tr?.AnyThing is not Pawn pawn) continue;
            if (vehPawnType.IsInstanceOfType(pawn))
            {
                if (selectedVehicle == null)
                {
                    tr.AdjustTo(1);
                    selectedVehicle = pawn;
                }
            }
            else if (selectedDriver == null && pawn.IsFreeColonist && !pawn.Downed && !pawn.Dead)
            {
                tr.AdjustTo(1);
                selectedDriver = pawn;
            }
        }

        if (selectedVehicle == null || selectedDriver == null)
        {
            Log.Message($"[RimCoop.VVEProbe] missing_selection veh={selectedVehicle != null} driver={selectedDriver != null}");
            return;
        }

        // Assign driver into vehicle movement seat in CaravanHelper.assignedSeats
        bool seatAssigned = false;
        var caravanHelperType = GenTypes.GetTypeInAnyAssembly("Vehicles.CaravanHelper");
        var assignedSeatType = GenTypes.GetTypeInAnyAssembly("Vehicles.AssignedSeat");
        var handlersProp = HarmonyLib.AccessTools.Property(vehPawnType, "Handlers");
        var seatsObj = caravanHelperType != null ? HarmonyLib.AccessTools.Field(caravanHelperType, "assignedSeats")?.GetValue(null) : null;
        if (seatsObj != null && assignedSeatType != null && handlersProp?.GetValue(selectedVehicle) is System.Collections.IEnumerable handlers)
        {
            var setAssign = HarmonyLib.AccessTools.Method(seatsObj.GetType(), "SetAssignment");
            foreach (var h in handlers)
            {
                if (h == null) continue;
                var canOp = HarmonyLib.AccessTools.Method(h.GetType(), "CanOperateRole", new[] { typeof(Pawn) });
                var slotsOk = HarmonyLib.AccessTools.Property(h.GetType(), "AreSlotsAvailable");
                if ((slotsOk == null || slotsOk.GetValue(h) is true) &&
                    (canOp == null || canOp.Invoke(h, new object[] { selectedDriver }) is true))
                {
                    var ctor = assignedSeatType.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 2);
                    if (ctor != null && setAssign != null)
                    {
                        object seat = ctor.Invoke(new object[] { selectedDriver, h });
                        setAssign.Invoke(seatsObj, new object[] { seat });
                        seatAssigned = true;
                        break;
                    }
                }
            }
        }

        // Choose a passable neighbor destination tile & exit startingTile on Dialog_FormCaravan
        var map = HarmonyLib.AccessTools.Field(typeof(Dialog_FormCaravan), "map")?.GetValue(dlg) as Map ?? Find.CurrentMap;
        PlanetTile curTile = dlg.CurrentTile;
        PlanetTile destTile = PlanetTile.Invalid;
        PlanetTile startTile = PlanetTile.Invalid;
        var pathGridType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.WorldVehiclePathGrid");
        object? pathGrid = pathGridType != null ? HarmonyLib.AccessTools.Property(pathGridType, "Instance")?.GetValue(null) : null;
        var passableMethod = pathGridType != null ? HarmonyLib.AccessTools.Method(pathGridType, "Passable") : null;
        object? vDef = HarmonyLib.AccessTools.Property(vehPawnType, "VehicleDef")?.GetValue(selectedVehicle);

        if (Find.WorldGrid != null && curTile.Valid)
        {
            var neighbors = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(curTile, neighbors);
            for (int i = 0; i < neighbors.Count; i++)
            {
                var nb = neighbors[i];
                bool ok = passableMethod != null && pathGrid != null && vDef != null
                    ? passableMethod.Invoke(pathGrid, new object[] { nb, vDef }) is true
                    : !Find.World.Impassable(nb);
                if (ok)
                {
                    destTile = nb;
                    startTile = nb;
                    break;
                }
            }
        }

        HarmonyLib.AccessTools.Field(typeof(Dialog_FormCaravan), "destinationTile")?.SetValue(dlg, destTile);
        HarmonyLib.AccessTools.Field(typeof(Dialog_FormCaravan), "startingTile")?.SetValue(dlg, startTile);

        if (instant)
        {
            HarmonyLib.AccessTools.Method(typeof(Dialog_FormCaravan), "DebugTryFormCaravanInstantly")?.Invoke(dlg, null);
        }
        else
        {
            HarmonyLib.AccessTools.Method(typeof(Dialog_FormCaravan), "TrySend")?.Invoke(dlg, null);
        }

        bool msgBoxOpen = Find.WindowStack?.WindowOfType<Dialog_MessageBox>() != null;
        bool dlgStillOpen = Find.WindowStack?.IsOpen(dlg) ?? false;
        Log.Message(
            $"[RimCoop.VVEProbe] submit instant={instant} veh={selectedVehicle.thingIDNumber} driver={selectedDriver.thingIDNumber} " +
            $"seatAssigned={seatAssigned} start={startTile.tileId} dest={destTile.tileId} msgBoxOpen={msgBoxOpen} dlgStillOpen={dlgStillOpen} mapId={map?.uniqueID ?? -1}");
    }

    [DebugAction("RimCoop", "VE Compat: Client order vehicle caravan move", allowedGameStates = AllowedGameStates.Playing)]
    private static void VeCompatClientOrderVehicleCaravanMove()
    {
        var caravans = Find.WorldObjects?.Caravans;
        if (caravans == null || caravans.Count == 0 || Find.WorldGrid == null)
        {
            Log.Message("[RimCoop.VVEProbe] move_no_caravan");
            return;
        }

        Caravan? target = caravans.FirstOrDefault(c => c != null && string.Equals(c.GetType().FullName, "Vehicles.World.VehicleCaravan", StringComparison.Ordinal))
            ?? caravans[0];
        if (target == null)
        {
            Log.Message("[RimCoop.VVEProbe] move_null_caravan");
            return;
        }

        var pathGridType = GenTypes.GetTypeInAnyAssembly("Vehicles.World.WorldVehiclePathGrid");
        object? pathGrid = pathGridType != null ? HarmonyLib.AccessTools.Property(pathGridType, "Instance")?.GetValue(null) : null;
        var passableMethod = pathGridType != null ? HarmonyLib.AccessTools.Method(pathGridType, "Passable") : null;
        object? vDef = null;
        if (HarmonyLib.AccessTools.Property(target.GetType(), "VehiclesListForReading")?.GetValue(target) is System.Collections.IEnumerable vList)
        {
            foreach (var v in vList)
            {
                vDef = HarmonyLib.AccessTools.Property(v.GetType(), "VehicleDef")?.GetValue(v);
                if (vDef != null) break;
            }
        }

        var neighbors = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(target.Tile, neighbors);
        PlanetTile dest = PlanetTile.Invalid;
        for (int i = 0; i < neighbors.Count; i++)
        {
            var nb = neighbors[i];
            if (nb == target.Tile) continue;
            bool ok = passableMethod != null && pathGrid != null && vDef != null
                ? passableMethod.Invoke(pathGrid, new object[] { nb, vDef }) is true
                : !Find.World.Impassable(nb);
            if (ok)
            {
                dest = nb;
                break;
            }
        }

        if (!dest.Valid)
        {
            Log.Message($"[RimCoop.VVEProbe] move_no_passable_neighbor from={target.Tile.tileId}");
            return;
        }

        Find.WorldSelector?.ClearSelection();
        Find.WorldSelector?.Select(target);
        var autoOrder = HarmonyLib.AccessTools.Method(typeof(WorldSelector), "AutoOrderToTileNow", new[] { typeof(Caravan), typeof(PlanetTile) });
        if (autoOrder != null)
            autoOrder.Invoke(null, new object[] { target, dest });
        else
            target.pather?.StartPath(dest, null, repathImmediately: true);
        Log.Message($"[RimCoop.VVEProbe] ordered_move id={target.ID} type={target.GetType().Name} from={target.Tile.tileId} dest={dest.tileId}");
    }

    [DebugAction("RimCoop", "Nivarian Compat: Setup fixtures", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void NivarianCompatSetupFixtures()
    {
        var map = Find.CurrentMap;
        var anchor = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || anchor == null)
        {
            Log.Message("[RimCoop.NivarianProbe] no_map_or_anchor");
            return;
        }

        var flightDeckRes = DefDatabase<ResearchProjectDef>.GetNamedSilentFail("Nivarian_Aero_FlightDeck");
        if (flightDeckRes != null && !flightDeckRes.IsFinished)
            Find.ResearchManager?.FinishProject(flightDeckRes);

        IntVec3 FindOpenPad(IntVec3 center, int radiusOffset, int pad, IntVec3 avoid = default, int minAvoidDist = 0)
        {
            for (int r = radiusOffset; r <= radiusOffset + 32; r += 4)
            {
                foreach (var dir in new[] { new IntVec3(r, 0, 0), new IntVec3(-r, 0, 0), new IntVec3(0, 0, r), new IntVec3(0, 0, -r), new IntVec3(r, 0, r), new IntVec3(-r, 0, r), new IntVec3(r, 0, -r), new IntVec3(-r, 0, -r) })
                {
                    var c = center + dir;
                    if (minAvoidDist > 0 && c.DistanceTo(avoid) < minAvoidDist)
                        continue;
                    bool ok = true;
                    for (int dx = -pad; dx <= pad && ok; dx++)
                    {
                        for (int dz = -pad; dz <= pad; dz++)
                        {
                            var cell = new IntVec3(c.x + dx, 0, c.z + dz);
                            if (!cell.InBounds(map) || cell.Fogged(map) || !cell.Standable(map) || cell.Roofed(map) || cell.GetEdifice(map) != null || cell.GetThingList(map).Any(t => t is Building))
                            {
                                ok = false;
                                break;
                            }
                        }
                    }
                    if (ok) return c;
                }
            }
            return center + new IntVec3(minAvoidDist > 0 ? -12 : 8, 0, 0);
        }

        // 1. Spawn NivarianRace_Colonist in Faction.OfPlayer + wear DragonHornRocketLauncher + fill Nivarian_IcyCore
        var nivKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("NivarianRace_Colonist")
            ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.defName.Contains("Nivarian", StringComparison.OrdinalIgnoreCase) && k.RaceProps.Humanlike);
        Pawn? nivPawn = null;
        if (nivKind != null)
        {
            IntVec3 pCell = FindOpenPad(anchor.Position, 5, 1);
            nivPawn = PawnGenerator.GeneratePawn(nivKind, Faction.OfPlayer);
            GenSpawn.Spawn(nivPawn, pCell, map);
            var hatDef = DefDatabase<ThingDef>.GetNamedSilentFail("Nivarian_Ext_DragonHornRocketLauncher");
            if (hatDef != null && nivPawn.apparel != null)
            {
                ThingDef? stuff = hatDef.MadeFromStuff ? GenStuff.DefaultStuffFor(hatDef) : null;
                if (ThingMaker.MakeThing(hatDef, stuff) is Apparel hat)
                {
                    nivPawn.apparel.Wear(hat, dropReplacedApparel: true);
                }
            }
            var icyNeedDef = DefDatabase<NeedDef>.GetNamedSilentFail("Nivarian_IcyCore");
            var icyNeed = icyNeedDef != null ? nivPawn.needs?.TryGetNeed(icyNeedDef) : null;
            if (icyNeed != null)
                icyNeed.CurLevel = 1f;
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(nivPawn, map);
        }

        // 2. Spawn Nivarian_Aero_Bomber in Faction.OfPlayer + full fuel + nearby pilot colonist
        int bomberId = -1;
        IntVec3 bCell = FindOpenPad(anchor.Position, 10, 3);
        var bomberDef = DefDatabase<ThingDef>.GetNamedSilentFail("Nivarian_Aero_Bomber");
        Pawn? pilot = null;
        if (bomberDef != null)
        {
            var bomber = ThingMaker.MakeThing(bomberDef);
            bomber.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(bomber, bCell, map, Rot4.North);
            var refuel = bomber.TryGetComp<CompRefuelable>();
            refuel?.Refuel(refuel.Props.fuelCapacity);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(bomber, map);
            bomberId = bomber.thingIDNumber;

            pilot = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            GenSpawn.Spawn(pilot, bCell + new IntVec3(0, 0, 3), map);
        }

        // 3. Spawn Nivarian_SpaceElevator in Faction.OfPlayer (strictly separated from bomber)
        int elevatorId = -1;
        IntVec3 eCell = FindOpenPad(anchor.Position, 12, 3, avoid: bCell, minAvoidDist: 10);
        var elevDef = DefDatabase<ThingDef>.GetNamedSilentFail("Nivarian_SpaceElevator");
        if (elevDef != null)
        {
            ThingDef? stuff = elevDef.MadeFromStuff ? GenStuff.DefaultStuffFor(elevDef) : null;
            var elev = ThingMaker.MakeThing(elevDef, stuff);
            elev.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(elev, eCell, map, Rot4.North);
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(elev, map);
            elevatorId = elev.thingIDNumber;
        }

        Log.Message(
            $"[RimCoop.NivarianProbe] pawnId={nivPawn?.thingIDNumber ?? -1} bomberId={bomberId} bomberPos=({bCell.x},{bCell.z}) " +
            $"elevatorId={elevatorId} elevatorPos=({eCell.x},{eCell.z}) pilotId={pilot?.thingIDNumber ?? -1}");
    }

    [DebugAction("RimCoop", "Log surrogate status", allowedGameStates = AllowedGameStates.Invalid)]
    private static void LogSurrogateStatus()
    {
        var missing = MirrorSurrogateDefRegistry.MissingModNames;
        string sample = missing.Count > 0 ? string.Join(",", missing.Take(8)) : "none";
        Log.Message(
            $"[RimCoop.Surrogates] hasCatalog={MirrorSurrogateDefRegistry.HasActiveCatalog} " +
            $"active={MirrorSurrogateDefRegistry.ActiveSurrogateCount} missingMods={missing.Count} missingList=[{sample}]");
    }

    [DebugAction("RimCoop", "Asym test: Spawn modded fixtures", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void AsymTestSpawnModdedFixtures()
    {
        var map = Find.CurrentMap;
        var colonist = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || colonist == null)
        {
            Log.Message("[RimCoop.AsymSpawn] no_map_or_colonist");
            return;
        }

        static bool IsThirdParty(Def d) =>
            d.modContentPack != null &&
            !d.modContentPack.IsCoreMod &&
            !string.Equals(d.modContentPack.PackageId, "sanguodxj.rimcoop", StringComparison.OrdinalIgnoreCase);

        var allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        ThingDef? buildingDef = allDefs.FirstOrDefault(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Building && d.building != null &&
            d.size.x <= 3 && d.size.z <= 3 && !d.IsDoor && d.thingClass == typeof(Building));
        buildingDef ??= allDefs.FirstOrDefault(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Building && d.building != null &&
            d.size.x <= 3 && d.size.z <= 3 && !d.IsDoor);

        ThingDef? itemDef = allDefs.FirstOrDefault(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Item && d.useHitPoints && !d.IsCorpse && !d.IsApparel && !d.IsWeapon &&
            d.thingClass == typeof(ThingWithComps));
        itemDef ??= allDefs.FirstOrDefault(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Item && !d.IsCorpse);

        ThingDef? apparelDef = allDefs.FirstOrDefault(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.IsApparel && d.category == ThingCategory.Item);

        var allTerrains = DefDatabase<TerrainDef>.AllDefsListForReading;
        TerrainDef? terrainDef = allTerrains.FirstOrDefault(t =>
            IsThirdParty(t) && !t.IsWater && !t.isFoundation && t.affordances != null && t.affordances.Count > 0);
        terrainDef ??= allTerrains.FirstOrDefault(t => IsThirdParty(t) && !t.IsWater);

        int bId = 0; string bDef = "none"; IntVec3 bPos = colonist.Position;
        if (buildingDef != null)
        {
            ThingDef? stuff = buildingDef.MadeFromStuff ? GenStuff.DefaultStuffFor(buildingDef) : null;
            var bThing = ThingMaker.MakeThing(buildingDef, stuff);
            if (buildingDef.CanHaveFaction) bThing.SetFaction(Faction.OfPlayer);
            bPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(3, 0, 0), map, 5f);
            GenSpawn.Spawn(bThing, bPos, map, Rot4.South, WipeMode.Vanish);
            bId = bThing.thingIDNumber;
            bDef = buildingDef.defName;
        }

        int iId = 0; string iDef = "none"; IntVec3 iPos = colonist.Position;
        if (itemDef != null)
        {
            ThingDef? stuff = itemDef.MadeFromStuff ? GenStuff.DefaultStuffFor(itemDef) : null;
            var iThing = ThingMaker.MakeThing(itemDef, stuff);
            iPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(5, 0, 0), map, 5f);
            GenSpawn.Spawn(iThing, iPos, map, Rot4.North, WipeMode.Vanish);
            iId = iThing.thingIDNumber;
            iDef = itemDef.defName;
        }

        int aId = 0; string aDef = "none"; IntVec3 aPos = colonist.Position;
        if (apparelDef != null)
        {
            ThingDef? stuff = apparelDef.MadeFromStuff ? GenStuff.DefaultStuffFor(apparelDef) : null;
            var aThing = ThingMaker.MakeThing(apparelDef, stuff);
            aPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(5, 0, 2), map, 5f);
            GenSpawn.Spawn(aThing, aPos, map, Rot4.North, WipeMode.Vanish);
            aId = aThing.thingIDNumber;
            aDef = apparelDef.defName;
        }

        int vId = 0; string vDef = "none"; IntVec3 vPos = colonist.Position;
        var vehDefType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleDef");
        var spawnerType = GenTypes.GetTypeInAnyAssembly("Vehicles.VehicleSpawner");
        if (vehDefType != null && spawnerType != null)
        {
            var vdef = GenDefDatabase.GetDefSilentFail(vehDefType, "VVE_Bunsen")
                ?? GenDefDatabase.GetDefSilentFail(vehDefType, "VVE_BangBus")
                ?? GenDefDatabase.GetAllDefsInDatabaseForDef(vehDefType).FirstOrDefault();
            if (vdef != null)
            {
                Thing? vehicle = null;
                foreach (var m in spawnerType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name != "GenerateVehicle") continue;
                    var ps = m.GetParameters();
                    if (ps.Length >= 2 && ps[0].ParameterType.IsAssignableFrom(vehDefType))
                    {
                        var args = new object?[ps.Length];
                        args[0] = vdef;
                        args[1] = Faction.OfPlayer;
                        for (int i = 2; i < ps.Length; i++)
                            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                        vehicle = m.Invoke(null, args) as Thing;
                        if (vehicle != null) break;
                    }
                }
                if (vehicle != null)
                {
                    vPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(-5, 0, 0), map, 6f);
                    GenSpawn.Spawn(vehicle, vPos, map, Rot4.North, WipeMode.Vanish);
                    vId = vehicle.thingIDNumber;
                    vDef = vdef.defName;
                }
            }
        }

        int mId = 0; string mDef = "none"; IntVec3 mPos = colonist.Position;
        var miliraKind = DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(pk =>
            pk.modContentPack?.PackageId?.IndexOf("milira", StringComparison.OrdinalIgnoreCase) >= 0 &&
            pk.race?.race?.Humanlike == true);
        miliraKind ??= DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(pk =>
            IsThirdParty(pk) && pk.race?.race?.Humanlike == true);
        if (miliraKind != null)
        {
            var req = new PawnGenerationRequest(
                miliraKind, Faction.OfPlayer, PawnGenerationContext.NonPlayer,
                forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false);
            var mPawn = PawnGenerator.GeneratePawn(req);
            mPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(0, 0, 5), map, 5f);
            GenSpawn.Spawn(mPawn, mPos, map, Rot4.South, WipeMode.Vanish);
            mId = mPawn.thingIDNumber;
            mDef = miliraKind.defName;
        }

        string tDefName = "none";
        IntVec3 tPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(-3, 0, 4), map, 5f);
        if (terrainDef != null)
        {
            for (int dx = 0; dx < 2; dx++)
            {
                for (int dz = 0; dz < 2; dz++)
                {
                    var tc = tPos + new IntVec3(dx, 0, dz);
                    if (tc.InBounds(map))
                        map.terrainGrid.SetTerrain(tc, terrainDef);
                }
            }
            tDefName = terrainDef.defName;
        }

        Log.Message(
            $"[RimCoop.AsymSpawn] bId={bId} bDef={bDef} bPos=({bPos.x},{bPos.z}) " +
            $"iId={iId} iDef={iDef} iPos=({iPos.x},{iPos.z}) " +
            $"aId={aId} aDef={aDef} aPos=({aPos.x},{aPos.z}) " +
            $"vId={vId} vDef={vDef} vPos=({vPos.x},{vPos.z}) " +
            $"mId={mId} mDef={mDef} mPos=({mPos.x},{mPos.z}) " +
            $"tDef={tDefName} tPos=({tPos.x},{tPos.z})");
    }

    [DebugAction("RimCoop", "Asym test: Spawn runtime modded", allowedGameStates = AllowedGameStates.IsCurrentlyOnMap)]
    private static void AsymTestSpawnRuntimeModded()
    {
        var map = Find.CurrentMap;
        var colonist = map?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault();
        if (map == null || colonist == null)
        {
            Log.Message("[RimCoop.AsymRuntime] no_map_or_colonist");
            return;
        }

        static bool IsThirdParty(Def d) =>
            d.modContentPack != null &&
            !d.modContentPack.IsCoreMod &&
            !string.Equals(d.modContentPack.PackageId, "sanguodxj.rimcoop", StringComparison.OrdinalIgnoreCase);

        var allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        var rbDef = allDefs.Where(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Building && d.building != null &&
            d.size.x <= 3 && d.size.z <= 3 && !d.IsDoor && d.thingClass == typeof(Building))
            .Skip(1).FirstOrDefault()
            ?? allDefs.Where(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Building && d.building != null &&
            d.size.x <= 3 && d.size.z <= 3 && !d.IsDoor)
            .Skip(1).FirstOrDefault();

        var riDef = allDefs.Where(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Item && d.useHitPoints && !d.IsCorpse && !d.IsApparel && !d.IsWeapon &&
            d.thingClass == typeof(ThingWithComps))
            .Skip(1).FirstOrDefault()
            ?? allDefs.Where(d =>
            IsThirdParty(d) && !d.IsBlueprint && !d.IsFrame &&
            d.category == ThingCategory.Item && !d.IsCorpse)
            .Skip(1).FirstOrDefault();

        int rbId = 0; string rbDefName = "none"; IntVec3 rbPos = colonist.Position;
        if (rbDef != null)
        {
            ThingDef? stuff = rbDef.MadeFromStuff ? GenStuff.DefaultStuffFor(rbDef) : null;
            var rbThing = ThingMaker.MakeThing(rbDef, stuff);
            if (rbDef.CanHaveFaction) rbThing.SetFaction(Faction.OfPlayer);
            rbPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(0, 0, -5), map, 5f);
            GenSpawn.Spawn(rbThing, rbPos, map, Rot4.South, WipeMode.Vanish);
            rbId = rbThing.thingIDNumber;
            rbDefName = rbDef.defName;
        }

        int riId = 0; string riDefName = "none"; IntVec3 riPos = colonist.Position;
        if (riDef != null)
        {
            ThingDef? stuff = riDef.MadeFromStuff ? GenStuff.DefaultStuffFor(riDef) : null;
            var riThing = ThingMaker.MakeThing(riDef, stuff);
            riPos = CellFinder.StandableCellNear(colonist.Position + new IntVec3(2, 0, -5), map, 5f);
            GenSpawn.Spawn(riThing, riPos, map, Rot4.North, WipeMode.Vanish);
            riId = riThing.thingIDNumber;
            riDefName = riDef.defName;
        }

        Log.Message(
            $"[RimCoop.AsymRuntime] rbId={rbId} rbDef={rbDefName} rbPos=({rbPos.x},{rbPos.z}) " +
            $"riId={riId} riDef={riDefName} riPos=({riPos.x},{riPos.z})");
    }

    [DebugAction("RimCoop", "Asym test: Return to main menu", allowedGameStates = AllowedGameStates.Invalid)]
    private static void AsymTestReturnToMainMenu()
    {
        Log.Message("[RimCoop.AsymMenu] requested");
        GenScene.GoToMainMenu();
    }
}
