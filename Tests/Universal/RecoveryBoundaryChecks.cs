using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

internal static partial class SelfHealingOptimizationChecks
{
    private static IncomingPacket RecoveryPacket(PacketType type, byte[] bytes) =>
        new(0, type, bytes, bytes.Length);

    private static void WithRecoveryMap(Action<Map> action)
    {
        var previous = Current.Game;
        var state = Current.ProgramState;
        var field = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!;
        var oldMirror = field.GetValue(null);
        try
        {
            var map = CreateMap(5801, 128);
            Current.Game = CreateGameWithMaps(map);
            Current.ProgramState = ProgramState.Playing;
            field.SetValue(null, new System.WeakReference<Game>(Current.Game));
            action(map);
        }
        finally
        {
            field.SetValue(null, oldMirror);
            Current.Game = previous;
            Current.ProgramState = state;
        }
    }

    private static void RegisterRecoveryBoundaries(Action<string, Action> run)
    {
        run("Recovery01_ReplayDoesNotAcknowledgeRejectedActions", () => WithRecoveryMap(map =>
        {
            var a = new ClientSyncApplier();
            var replay = new ShortDisconnectReplayService();
            replay.RecordClientBaselineFromSnapshot(Guid.NewGuid(), 42, 1, Guid.NewGuid(), map.uniqueID, 0, 50);
            var act = new ColonyStateActionPayload(42, map.uniqueID, 1, ColonyStateActionKind.WorkPriority, 321, 2, "Cooking", "");
            var raw = ColonyStateProtocol.EncodeColonyStateAction(act);
            Check(ColonyStateProtocol.TryDecodeColonyStateAction(raw, out _), "Action must be wire-valid");
            var begin = (byte[])typeof(ShortDisconnectReplayService).GetMethod("EncodeBegin", All)!
                .Invoke(null, [42L, 1L, map.uniqueID, 51L, 51L, 1])!;
            var frame = ShortDisconnectReplayService.EncodeReplayFrameForPeer(new ReplayJournalFrame(
                51, 1000, map.uniqueID, PacketType.ColonyStateAction, raw));
            bool Feed(byte[] data) => replay.HandlePacketOnClient(42, data,
                p => a.ApplyReplayedInnerPacket(42, p), (_, _) => true, () => { }, _ => { });
            Check(Feed(begin) && !Feed(frame) && replay.ClientLastContiguousStateSeq == 50 &&
                  a.LastApplyResult.Outcome == ClientApplyOutcome.Failed, "Absent Pawn advanced the replay sequence");
            foreach (var type in new[] { PacketType.ColonyStateAction, PacketType.WorldEventSync, PacketType.ThingRefreshScribe })
                Check(!a.ApplyReplayedInnerPacket(42, RecoveryPacket(type, [1])), "Truncated replay accepted " + type);
            Check(!a.ApplyReplayedInnerPacket(43, RecoveryPacket(PacketType.ColonyStateAction, raw)), "Old epoch accepted");
        }));

        run("Recovery02_DespawnSettlesOnlyItsOwnDeferredRefresh", () => WithRecoveryMap(map =>
        {
            var a = new ClientSyncApplier();
            a.SuppressInspectRefresh(321, 30000);
            var deferred = a.HandlePacketCoreWithOutcome(42, RecoveryPacket(PacketType.ThingRefreshScribe,
                SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(42, map.uniqueID, 321, 2, 2, 0, "<thing/>"))));
            Check(deferred.Outcome == ClientApplyOutcome.Deferred && a.UnresolvedStateSeqCount == 1, "Missing deferred entry");
            ClientApplyResult Remove(int id) => a.HandlePacketCoreWithOutcome(42, RecoveryPacket(PacketType.ThingDespawn,
                SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(42, id, 321, 0))));
            Check(!Remove(999).CanAdvanceWatermark && a.UnresolvedStateSeqCount == 1, "Unrelated map closed a pending entry");
            long next = a.LastReceivedStateSeq + 1;
            a.RecordStateSeqOutcome(next, new(ClientApplyOutcome.Failed, map.uniqueID, 777));
            Check(Remove(map.uniqueID).IsLiveSuccess, "Despawn did not reach the target state");
            a.ClearInspectSuppression(321);
            a.FlushExpiredDeferredRefreshes(Environment.TickCount64 + 60000);
            a.AdvanceContiguousAppliedFromWatermark(next + 20);
            Check(a.UnresolvedStateSeqCount == 1 && a.LastContiguousAppliedStateSeq == next - 1,
                "Discard either blocked the watermark or skipped another failure");
            a.RecordStateSeqOutcome(next, new(ClientApplyOutcome.Applied, map.uniqueID, 777));
            Check(a.LastContiguousAppliedStateSeq == next + 20 && a.UnresolvedStateSeqCount == 0, "Watermark did not drain");
        }));

        run("Recovery03_RepairEvidenceDoesNotCrossSectors", () => WithRecoveryMap(map =>
        {
            var repair = new TargetedIntegrityRepairer();
            var item = SpawnThing<Thing>(map, _ComplItemDef!, 9321, new IntVec3(2, 0, 2), Rot4.North);
            int sector = SectorIntegrityReconciler.ComputeSectorIndex(map, item.Position);
            var report = new SectorDigestReport(42, 1, map.uniqueID, sector, 10, false, Array.Empty<EntityIntegrityDigest>());
            void Evaluate(SectorDigestReport sample)
            {
                var result = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(map, sample, 42, 1, 1);
                Check(repair.HandleEvaluatedDiffsOnHost(1, map, sample, result.Diffs, 42, 1, 12, 5000,
                    (_, _, _) => true, (_, reason) => throw new InvalidOperationException(reason)), "Repair rejected");
            }
            Evaluate(report);
            int Retries() => repair.GetEntityRetryCount(1, map.uniqueID, item.thingIDNumber);
            Check(Retries() == 1, "Repair not tracked");
            var clean = report with { IsReverify = true, AppliedStateSeq = 12, Entities = [SectorIntegrityReconciler.BuildEntityDigest(item)] };
            Evaluate(report with { SectorIndex = sector + 1, IsReverify = true, AppliedStateSeq = 12 });
            Evaluate(clean with { AppliedStateSeq = 11 });
            Evaluate(clean with { SuppressedLocalThingIds = new HashSet<int> { item.thingIDNumber } });
            Check(Retries() == 1 && repair.RepairsConverged == 0, "Unrelated, stale or suppressed report closed a repair");
            Evaluate(clean);
            Evaluate(clean);
            Check(Retries() == 0 && repair.RepairsConverged == 1, "Expected exactly one confirmed repair");
        }));

        run("Recovery04_SubstateFailureAndSparseGasMesh", () => WithRecoveryMap(map =>
        {
            var a = new ClientSyncApplier();
            var raw = SyncWireCodec.EncodeMapSubstateScribe(new(42, map.uniqueID, MapSubstateKind.GasGrid, "<gasGrid/>"));
            Check(!a.ApplyReplayedInnerPacket(42, RecoveryPacket(PacketType.MapSubstateScribe, raw)), "Missing grid accepted");
            foreach (var part in SubstateTransfer.Split(raw))
                Check(!a.ApplyReplayedInnerPacket(42, RecoveryPacket(PacketType.MapSubstateChunk, part)), "Assembled missing grid accepted");
            var grid = Bare<GasGrid>();
            typeof(GasGrid).GetField("gasDensity", All)!.SetValue(grid, new uint[] { 0, 1, 0, 2 });
            int[] changes = new int[2];
            Check(ClientSyncApplier.ChangedGasCells(grid, [0, 1, 0, 2], changes) == 0, "Unchanged cells redrawn");
            Check(ClientSyncApplier.ChangedGasCells(grid, [0, 0, 2, 2], changes) == 2 &&
                changes[0] == 1 && changes[1] == 2, "Did not catch gas addition and removal");
            Check(ClientSyncApplier.ChangedGasCells(grid, [1, 0, 1, 2], changes) == -1, "Dense fallback missing");
            Check(!TolerantMirrorScribePatches.QueueGraphicRecovery(Current.Game, new Thing(), "Verse.Hediff.ExposeData"),
                "Non-graphic failure queued for redraw");
        }));

        run("Recovery05_RemoteWorkAttributionDoesNotBlockShortDisconnectResume", () => WithRecoveryMap(map =>
        {
            var server = Guid.NewGuid();
            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 873;
            var jobs = Bare<Verse.AI.Pawn_JobTracker>();
            jobs.curJob = new Verse.AI.Job { loadID = 101 };
            pawn.jobs = jobs;

            bool RunScenario(string name, Action setup, bool clientPendingOps, out ShortDisconnectReplayService replay, out ReplayFallbackReason fallback)
            {
                ColonyStateSync.ForgetPeerTrades(1);
                ColonyStateSync.ForgetPeerTrades(2);
                ColonyStateSync.ResetTradeSession();
                var key = Guid.NewGuid();
                replay = new ShortDisconnectReplayService();
                replay.BindHostWorld(server, 42, 1, map.uniqueID);
                replay.NotifyHostPeerAuthenticated(1, key);
                replay.NotifyHostPeerReady(1);
                for (int i = 1; i <= 3; i++)
                {
                    replay.AppendHostStateFrame(PacketType.ThingDespawn, map.uniqueID,
                        SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(42, map.uniqueID, i + 100, 0)), 100 + i);
                }
                replay.RecordClientBaselineFromSnapshot(server, 42, 1, Guid.NewGuid(), map.uniqueID, 1, 2);
                setup();
                bool activeTradeAtDisconnect = ColonyStateSync.HasActivePeerTrade(1);
                replay.CaptureClientDisconnectTicket(true, 1, map.uniqueID, clientPendingOps, 130);
                replay.NotifyHostPeerDisconnecting(1, true, activeTradeAtDisconnect, 130);
                ColonyStateSync.ForgetPeerTrades(1);
                var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, server, 42, 3, "1.7.5041", 3130, key, new string('A', 64));
                Check(replay.TryBuildClientResumeOffer(welcome, 3130, out var offer), $"{name}: failed to build offer");
                var peer = new AuthenticatedPeer(3, Guid.NewGuid(), "Guest", 3130, key);
                ReplayFallbackReason captured = ReplayFallbackReason.None;
                bool accepted = replay.HandlePacketOnHost(peer, offer, 3130, true, ColonyStateSync.HasActivePeerTrade(3), 1, map, 7,
                    (_, _, _) => true, _ => { }, (_, r) => captured = r);
                fallback = captured;
                return accepted;
            }

            Check(RunScenario("NoOp", () => { }, false, out var r1, out var f1) &&
                  f1 == ReplayFallbackReason.None && !r1.LastPendingOpsUnackedCommands &&
                  !r1.LastPendingOpsActiveTrade && !r1.LastPendingOpsInterruptedUnresolvedTrade,
                "No-op short disconnect must resume");

            Check(RunScenario("SamePeerHaul", () => ColonyStateSync.TrackRemoteOrderedTradeJob(pawn, 101, 1, "HaulToCell"), false, out _, out var f2) &&
                  f2 == ReplayFallbackReason.None,
                "Same-peer HaulToCell must resume without reload");
            Check(RunScenario("SamePeerBuild", () => ColonyStateSync.TrackRemoteOrderedTradeJob(pawn, 101, 1, "ConstructFinishFrame"), false, out _, out var f3) &&
                  f3 == ReplayFallbackReason.None,
                "Same-peer ConstructFinishFrame must resume without reload");

            Check(RunScenario("OtherPeerWork", () => ColonyStateSync.TrackRemoteOrderedTradeJob(pawn, 101, 2, "HaulToCell"), false, out _, out var f4) &&
                  f4 == ReplayFallbackReason.None,
                "Other-peer work must resume without reload");

            Check(RunScenario("SettledTrade", () =>
            {
                ColonyStateSync.BeginActiveRemoteTradeSession(1, pawn.thingIDNumber, 9001, TradeTraderKind.Pawn, map.uniqueID, false, 120);
                var req = new TradeExecutePayload(42, map.uniqueID, 1, TradeTraderKind.Pawn, 9001, pawn.thingIDNumber, false, Array.Empty<TradeItemDelta>());
                var res = ColonyStateSync.SettleOnce(1, req, () => TradeOutcome.Completed);
                Check(res.Outcome == TradeOutcome.Completed, "Expected Completed receipt");
                ColonyStateSync.EndActiveRemoteTradeSession(1);
            }, false, out _, out var f5) && f5 == ReplayFallbackReason.None,
                "Settled trade must resume without reload");

            Check(!RunScenario("InterruptedTrade", () =>
            {
                ColonyStateSync.BeginActiveRemoteTradeSession(1, pawn.thingIDNumber, 9002, TradeTraderKind.Pawn, map.uniqueID, false, 120);
            }, false, out var r6, out var f6) &&
                  f6 == ReplayFallbackReason.PendingOperationsAtDisconnect &&
                  !r6.LastPendingOpsUnackedCommands &&
                  !r6.LastPendingOpsActiveTrade &&
                  r6.LastPendingOpsInterruptedUnresolvedTrade &&
                  r6.LastVerificationFailureDetail.Contains("hostInterruptedTrade=True", StringComparison.Ordinal),
                "Real interrupted trade must be blocked with interrupted-trade evidence");

            Check(!RunScenario("UnknownTradeReceipt", () =>
            {
                var req = new TradeExecutePayload(42, map.uniqueID, 2, TradeTraderKind.Pawn, 9003, pawn.thingIDNumber, false, Array.Empty<TradeItemDelta>());
                var res = ColonyStateSync.SettleOnce(1, req, () => throw new InvalidOperationException("boom"));
                Check(res.Outcome == TradeOutcome.Unknown, "Expected Unknown receipt");
            }, false, out var r7, out var f7) &&
                  f7 == ReplayFallbackReason.PendingOperationsAtDisconnect &&
                  r7.LastPendingOpsInterruptedUnresolvedTrade,
                "Unknown-outcome trade receipt must be blocked on disconnect");

            Check(!RunScenario("UnackedClientCmd", () => { }, true, out var r8, out var f8) &&
                  f8 == ReplayFallbackReason.PendingOperationsAtDisconnect &&
                  r8.LastPendingOpsUnackedCommands &&
                  !r8.LastPendingOpsActiveTrade &&
                  !r8.LastPendingOpsInterruptedUnresolvedTrade,
                "Unacked client command must remain blocked");

            ColonyStateSync.ClearTrackedRemoteTradeJobs();
            ColonyStateSync.ResetTradeSession();
            ColonyStateSync.TrackRemoteOrderedTradeJob(pawn, 101, 1, "TradeWithPawn");
            Check(ColonyStateSync.TryConsumeRemoteTradeInitiator(pawn, out int routedPeer, skipConnectivityCheckForTest: true) && routedPeer == 1,
                "Deferred trade dialog must route to initiating peer once");
            Check(!ColonyStateSync.TryConsumeRemoteTradeInitiator(pawn, out _, skipConnectivityCheckForTest: true),
                "Deferred trade attribution must not route twice");
            var settleReq = new TradeExecutePayload(42, map.uniqueID, 5, TradeTraderKind.Pawn, 9004, pawn.thingIDNumber, false, Array.Empty<TradeItemDelta>());
            int executions = 0;
            var first = ColonyStateSync.SettleOnce(1, settleReq, () => { executions++; return TradeOutcome.Completed; });
            var second = ColonyStateSync.SettleOnce(1, settleReq, () => { executions++; return TradeOutcome.Completed; });
            Check(executions == 1 && first.Outcome == TradeOutcome.Completed && second.Outcome == TradeOutcome.Completed,
                "Trade settlement must execute exactly once");
            ColonyStateSync.ResetTradeSession();
        }));
    }
}
