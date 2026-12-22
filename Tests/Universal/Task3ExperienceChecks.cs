using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Net;
using Verse;

internal static class Task3ExperienceChecks
{
    private static readonly Guid Snapshot = Guid.Parse("aaaaaaa1-aaaa-aaa1-aaaa-aaaaaaaaaaa1");

    internal static void Run(Action<string, Action> runTest)
    {
        runTest("Task301_T2RecoveryImplementationReuse", CheckReusedRecovery);
        runTest("Task302_PredictionScopeDecisionOrderingAndWire", CheckPrediction);
        runTest("Task302_TargetThingDesignator_AuthorityWatermark_AndQueuedMoves", CheckTargetThingAuthorityAndQueuedMoves);
        runTest("Task303_FaultIsolationProbeRecoveryAndUncertainNoRetry", CheckFaultIsolation);
        runTest("Task303_MirrorComponentBoundary_ZeroNormalFrameThrash_AndProbeFailureReisolate", CheckMirrorComponentFaultBoundary);
        runTest("Task302_HostIntentIdempotencyAndStaleSequence", CheckHostIntentIdempotency);
        runTest("Task302_FramePublishPrecedesDecisionAndBackpressure", CheckIntentOutbox);
        runTest("Task302_IntentProtocolMetadata", CheckIntentProtocol);
    }

    private static void CheckReusedRecovery()
    {
        var source = typeof(RimCoop.Sync.SectorIntegrityReconciler);
        var repair = typeof(RimCoop.Sync.TargetedIntegrityRepairer);
        var replay = typeof(RimCoop.Sync.ShortDisconnectReplayService);
        Require(source.Assembly == repair.Assembly && repair.Assembly == replay.Assembly,
            "T3-01 must reuse T2-01/02 implementation and repair/replay lifecycle");
        Require(typeof(Task3Session).GetMethod("CreateRecoveryEngine") == null,
            "T3-01 must not create a duplicate recovery engine");
    }

    private static void CheckPrediction()
    {
        var ledger = new PredictionLedger(capacity: 8, timeoutMs: 250);
        var scope = new PredictionScope(1, Snapshot, 1, 2);
        var old = new PredictionKey(scope, PacketType.DesignatorInvoke, 1);
        var newer = new PredictionKey(scope, PacketType.DesignatorInvoke, 2);
        Require(ledger.TryBegin(old, "old", [new PredictionCell(1, 2)], "build:cell", 0), "Initial preview");
        Require(ledger.TryBegin(newer, "new", [new PredictionCell(3, 4)], "build:cell", 1), "Latest preview replaces previous same-field preview");
        ledger.Resolve(old, IntentDecision.Rejected, 2, 3);
        Require(ledger.ForMap(1, Snapshot, 1, 2, 3).Count == 1 && ledger.ForMap(1, Snapshot, 1, 2, 3)[0].DisplayText == "new",
            "Old rejection must not remove newer request");
        ledger.Resolve(newer, IntentDecision.Accepted, 4, 4);
        ledger.RecordAuthority(newer, 3);
        Require(ledger.ForMap(1, Snapshot, 1, 2, 4).Count == 1, "Accepted result waits for the corresponding authority version");
        ledger.RecordAuthority(newer, 4);
        Require(ledger.ForMap(1, Snapshot, 1, 2, 4).Count == 0, "Matching authority completes latest prediction");
        var other = new PredictionKey(scope with { MapId = 5 }, PacketType.DesignatorInvoke, 7);
        ledger.TryBegin(other, "other-map", null, "draw:area", 5);
        Require(ledger.ForMap(1, Snapshot, 5, 2, 5).Count == 1, "Another map fixture is established");
        ledger.ResetScope(1, Snapshot, 1, 2);
        Require(ledger.ForMap(1, Snapshot, 5, 2, 5).Count == 1, "Other map must be retained");
        Require(ledger.ForMap(1, Snapshot, 1, 2, 5).Count == 0, "Replaced map clears its previews only");
        var partial = new PredictionKey(scope, PacketType.DesignatorInvoke, 8);
        ledger.TryBegin(partial, "partial", [new PredictionCell(1, 1), new PredictionCell(2, 2)], "draw:area", 5);
        ledger.Resolve(partial, IntentDecision.PartiallyAccepted, 5, 5, [1]);
        var retained = ledger.ForMap(scope.HostEpoch, scope.SnapshotId, scope.MapId, scope.MapGeneration, 5);
        Require(retained.Count == 1 && retained[0].Cells.Count == 1 && retained[0].Cells[0] == new PredictionCell(1, 1),
            "Partial decision keeps only host-accepted cells");
        ledger.RecordAuthority(partial, 5);
        ledger.ResetScope(1, Snapshot, 5, 2);
        Require(ledger.ForMap(1, Snapshot, 1, 2, 5).Count == 0 && ledger.ForMap(1, Snapshot, 5, 2, 5).Count == 0,
            "Both completed and cleared previews are removed");
        ledger.ClearAll();

        var unknown = new PredictionKey(scope with { MapGeneration = 3 }, PacketType.DesignatorInvoke, 3);
        ledger.TryBegin(unknown, "wait", null, "draw:area", 10);
        Require(ledger.Sweep(260) == 1 && ledger.ForMap(1, Snapshot, 1, 3, 260).Count == 0,
            "Timeout is unknown; it is never an implicit success or a retry");
        var wire = IntentResultProtocol.Encode(new IntentResultEnvelope(scope, PacketType.DesignatorInvoke,
            3, IntentDecision.Unknown, 4, Array.Empty<byte>(), 0, "build:cell"));
        Require(IntentResultProtocol.TryDecode(wire, out var result) && result.Scope == scope &&
                result.OriginalSequence == 3 && result.Decision == IntentDecision.Unknown, "Intent result identity roundtrip");
        Require(!IntentResultProtocol.TryDecode(wire[..^1], out _), "Truncated intent must be rejected");
    }

    private static void CheckTargetThingAuthorityAndQueuedMoves()
    {
        try
        {
            Task3Session.ResetClient();
            var scope = new PredictionScope(9, Snapshot, 3, 120);
            Task3Session.BindSnapshotScopeForTest(9, Snapshot, 120);

            // 1. Single-target DesignatorInvoke (TargetThingId >= 0, empty Cells[]) must encode Accepted without Partial mask exception
            var targetPayload = new DesignatorInvokePayload(
                9, 3, 11, "RimWorld.Designator_Deconstruct",
                string.Empty, string.Empty, 0, 404, Array.Empty<GridCell>());
            var acceptedEnv = Task3Session.BuildDesignatorResultEnvelope(scope, targetPayload, [new IntVec3(12, 0, 15)], unknown: false, authorityVersion: 7);
            byte[] encoded = IntentResultProtocol.Encode(acceptedEnv);
            bool decodedOk = IntentResultProtocol.TryDecode(encoded, out var decoded);
            Require(acceptedEnv.Decision == IntentDecision.Accepted && acceptedEnv.AcceptedCellMask.Length == 0 &&
                    decodedOk && decoded.AuthorityVersion == 7,
                "TargetThingId>=0 designator acceptance must emit Accepted with empty mask and valid wire encoding");

            var rejectedEnv = Task3Session.BuildDesignatorResultEnvelope(scope, targetPayload, Array.Empty<IntVec3>(), unknown: false, authorityVersion: 7);
            Require(rejectedEnv.Decision == IntentDecision.Rejected, "TargetThingId>=0 with 0 accepted cells must emit Rejected");

            // 2. Client receiving Accepted IntentResult stays in AwaitingAuthority until authoritative state reaches AuthorityVersion
            Task3Session.RegisterSubmittedDesignator(targetPayload);
            Task3Session.ApplyIntentResultEnvelopeOnClient(decoded, expectedHostEpoch: 9, observedClientStateSeq: 5, nowMs: 100);
            var activeBeforeAuth = PredictionLedger.Shared.ForMap(9, Snapshot, 3, 120, 100);
            Require(activeBeforeAuth.Count == 1 && activeBeforeAuth[0].Phase == PredictionPhase.AwaitingAuthority,
                "Accepted IntentResult must remain in AwaitingAuthority while client state seq (5) < AuthorityVersion (7)");
            Task3Session.NotifyAuthoritativeStateApplied(3, 7);
            Require(PredictionLedger.Shared.ForMap(9, Snapshot, 3, 120, 101).Count == 0,
                "Advancing authoritative state seq to 7 must retire AwaitingAuthority preview");

            // 3. Authority watermark arriving BEFORE IntentResult immediately completes upon Resolve
            var sliderAction = new ColonyStateActionPayload(9, 3, 12, ColonyStateActionKind.WorkPriority, 55, 1, "Doctor", string.Empty);
            Task3Session.RegisterSubmittedColonyAction(sliderAction);
            Require(Task3Session.TryGetPredictedColonyActionValue(3, ColonyStateActionKind.WorkPriority, 55, "Doctor", out int predPrio) && predPrio == 1,
                "Predicted numeric WorkPriority value must be queryable while pending");
            Task3Session.NotifyAuthoritativeStateApplied(3, 10);
            var earlyAuthEnv = new IntentResultEnvelope(scope, PacketType.ColonyStateAction, 12, IntentDecision.Accepted, 9, Array.Empty<byte>(), 1, "Doctor");
            Task3Session.ApplyIntentResultEnvelopeOnClient(earlyAuthEnv, expectedHostEpoch: 9, observedClientStateSeq: 10, nowMs: 110);
            Require(!Task3Session.TryGetPredictedColonyActionValue(3, ColonyStateActionKind.WorkPriority, 55, "Doctor", out _),
                "When authoritative state seq (10) already reached AuthorityVersion (9), Resolve retires prediction immediately");

            // 4. Queued drafted moves preserve multiple waypoints; unqueued move supersedes entire pawn chain
            Task3Session.RegisterDraftedMove(21, 9, 3, pawnId: 77, x: 10, z: 10, queued: false);
            Task3Session.RegisterDraftedMove(22, 9, 3, pawnId: 77, x: 15, z: 10, queued: true);
            Task3Session.RegisterDraftedMove(23, 9, 3, pawnId: 77, x: 20, z: 15, queued: true);
            Require(PredictionLedger.Shared.ForMap(9, Snapshot, 3, 120, 120).Count == 3,
                "Shift-queued drafted moves must retain all queued waypoints simultaneously");
            Task3Session.RegisterDraftedMove(24, 9, 3, pawnId: 77, x: 5, z: 5, queued: false);
            var afterReplace = PredictionLedger.Shared.ForMap(9, Snapshot, 3, 120, 121);
            Require(afterReplace.Count == 1 && afterReplace[0].Cells[0] == new PredictionCell(5, 5),
                "Unqueued drafted move must supersede all prior unqueued and queued waypoints for that pawn");
        }
        finally
        {
            Task3Session.ResetClient();
        }
    }

    private static void CheckFaultIsolation()
    {
        var registry = new FeatureFaultRegistry();
        var key = Key("Gui");
        for (int i = 0; i < 3; i++) registry.ReportFailure(key, "SyntheticFault", 0, FeatureFaultOperation.ReadOnlyOrLocal);
        Require(registry.Evaluate(key, 999, FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.Paused &&
                registry.ActiveIsolatedCount(999) == 1,
            "Failure threshold isolates the affected feature");
        Require(registry.Evaluate(key, 0, FeatureFaultOperation.MayHaveExecuted, out bool recon) ==
                FeatureIsolationAction.Paused && recon, "Uncertain execution must be reconciled, not retried");
        Require(registry.Evaluate(key, 1000, FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.ProbeAllowed &&
                registry.IsProbeInFlight(key),
            "Cooldown permits one read-only recovery probe");
        Require(registry.Evaluate(key, 1000, FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.Paused,
            "Simultaneous probes are blocked");
        registry.ReportProbeResult(key, true, 1001);
        Require(registry.Evaluate(key, 1001, FeatureFaultOperation.ReadOnlyOrLocal, out _) == FeatureIsolationAction.Allowed &&
                registry.ActiveIsolatedCount(1001) == 0,
            "Successful probe restores the feature");
        int executions = 0;
        bool success = registry.Execute(Key("Trade"), FeatureFaultOperation.MayHaveExecuted, 2000,
            () => { executions++; throw new InvalidOperationException(); }, out string? rejection);
        Require(!success && executions == 1 && rejection?.Contains("reconciliation") == true,
            "An uncertain failure is reported once, without an automatic second execution");
        Require(registry.Evaluate(Key("Trade"), 3000, FeatureFaultOperation.MayHaveExecuted, out recon) ==
                FeatureIsolationAction.Paused && recon, "Uncertain result remains a reconciliation request");
        Require(registry.Snapshot().Single(f => f.Identity.Capability == "Gui").FirstFailureMs == 0,
            "Fault diagnostics retain the first occurrence time");
    }

    private sealed class SyntheticFaultyMirrorComp : GameComponent
    {
        public SyntheticFaultyMirrorComp(Game game) { }
    }

    private static void CheckMirrorComponentFaultBoundary()
    {
        try
        {
            MirrorClientPatches.ResetMirrorModUpdateFaults();
            long v0 = FeatureFaultRegistry.Shared.ChangeVersion;
            // Normal healthy execution must NOT increment FeatureFaultRegistry.ChangeVersion every frame
            Require(MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeof(SyntheticFaultyMirrorComp), static () => { }),
                "Healthy OnGUI component must run");
            Require(FeatureFaultRegistry.Shared.ChangeVersion == v0,
                "Normal healthy frames must not mutate FeatureFaultRegistry.ChangeVersion");

            // 3 consecutive faults isolate the component
            for (int i = 0; i < 3; i++)
            {
                MirrorClientPatches.RunMirrorComponentOnGuiSafely(
                    typeof(SyntheticFaultyMirrorComp),
                    static () => throw new InvalidOperationException("boom"));
            }
            Require(MirrorClientPatches.IsMirrorComponentOnGuiFaulted(typeof(SyntheticFaultyMirrorComp)),
                "3 consecutive OnGUI faults must isolate component type");
            int ranWhileIsolated = 0;
            Require(!MirrorClientPatches.RunMirrorComponentOnGuiSafely(typeof(SyntheticFaultyMirrorComp), () => ranWhileIsolated++) &&
                    ranWhileIsolated == 0,
                "Isolated component must remain paused during cooldown");
        }
        finally
        {
            MirrorClientPatches.ResetMirrorModUpdateFaults();
        }
    }

    private static void CheckHostIntentIdempotency()
    {
        var cache = new HostPredictedIntentLedger(capacity: 4, ttlMs: 1000);
        var scope = new PredictionScope(1, Snapshot, 1, 2);
        var otherMapScope = scope with { MapId = 9 };
        var first = new PredictionKey(scope, PacketType.DesignatorInvoke, 1);
        var second = new PredictionKey(scope, PacketType.DesignatorInvoke, 2);
        byte[] wire = IntentResultProtocol.Encode(new IntentResultEnvelope(scope,
            PacketType.DesignatorInvoke, 1, IntentDecision.Accepted, 2, Array.Empty<byte>(), 0, "build"));
        Require(cache.Admit(7, first, 0, out _) == IntentAdmission.Execute, "First valid request executes once");
        Require(cache.Admit(7, first, 1, out var pending) == IntentAdmission.Duplicate && pending == null,
            "Duplicate in-progress request must not execute again");
        cache.Record(7, first, wire, 100);
        Require(cache.Admit(7, first, 101, out var known) == IntentAdmission.Duplicate && known!.SequenceEqual(wire),
            "A committed duplicate returns only the known result");
        Require(cache.Admit(7, second, 102, out _) == IntentAdmission.Execute, "A newer sequence can execute");
        cache.Record(7, second, wire, 102);
        Require(cache.Admit(7, new PredictionKey(otherMapScope, PacketType.DesignatorInvoke, 1), 103, out _) == IntentAdmission.Execute,
            "HighWater must be scoped per PredictionScope so another map/generation sequence=1 is not falsely superseded");
        Require(cache.Admit(7, first, 103, out var retained) == IntentAdmission.Duplicate && retained!.SequenceEqual(wire),
            "Older cached request still returns its own recorded result");
        // Recording after TTL expiry must update the stored Peer in place (never orphan a dangling Peer instance)
        cache.Record(7, second, wire, 1250);
        Require(cache.Admit(7, second, 1251, out var postExpiryRecorded) == IntentAdmission.Duplicate && postExpiryRecorded != null,
            "Record after entry expiry must persist on the tracked peer");
        Require(cache.Admit(7, first, 1300, out _) == IntentAdmission.Superseded,
            "Expired old request is rejected, not treated as a first execution");
        Require(cache.Admit(8, first, 1300, out _) == IntentAdmission.Execute,
            "A different authenticated peer has independent intent identity");
        cache.Reset(7);
        Require(cache.Admit(7, first, 1301, out _) == IntentAdmission.Execute,
            "Disconnect clears that peer's intent history");
    }

    private static void CheckIntentOutbox()
    {
        var queue = new HostIntentResultOutbox(capacity: 2, ttlMs: 1000);
        var scope = new PredictionScope(1, Snapshot, 1, 2);
        var key = new PredictionKey(scope, PacketType.DesignatorInvoke, 1);
        byte[] wire = IntentResultProtocol.Encode(new IntentResultEnvelope(scope, PacketType.DesignatorInvoke,
            1, IntentDecision.Accepted, 2, Array.Empty<byte>(), 0, "build"));
        Require(queue.Enqueue(7, key, wire, 0), "Valid decision queues");
        var order = new List<string> { "authoritative-publish" };
        queue.Drain(7, _ => true,
            (peer, data) => { order.Add("decision-send"); return true; },
            (k, data) => order.Add("record-result"), 0);
        Require(order.SequenceEqual(new[] { "authoritative-publish", "record-result", "decision-send" }) && queue.Count == 0,
            "Decision is sent only after the authoritative publish pass");

        Require(queue.Enqueue(7, key with { OriginalSequence = 2 }, wire, 10), "Next decision queues");
        Require(queue.Count == 1, "Enqueue must not emit before drain");
        queue.Drain(7, _ => true, (_, _) => false, (_, _) => { }, 11);
        Require(queue.Count == 1, "Backpressured decision stays queued without replaying the action");
        queue.Drain(7, _ => true, (_, _) => true, (_, _) => { }, 12);
        Require(queue.Count == 0, "Receipt-only retry is drained on a later publish pass");
        Require(queue.Enqueue(7, key with { OriginalSequence = 3 }, wire, 100), "Expiry fixture queues");
        queue.Drain(7, _ => true, (_, _) => throw new InvalidOperationException("Expired result must not send"),
            (_, _) => throw new InvalidOperationException("Expired result must not be recorded"), 1100);
        Require(queue.Count == 0, "Expired pending results are bounded and dropped");
        Require(queue.Enqueue(8, key, wire, 2000), "Independent peer queues");
        queue.Drain(7, _ => false, (_, _) => throw new InvalidOperationException("Foreign peer cannot drain"),
            (_, _) => { }, 2001);
        Require(queue.Count == 1, "One peer cannot drain another peer's result");
        queue.Reset(8);
        Require(queue.Count == 0, "Disconnect clears only the affected peer's pending receipt");
    }

    private static void CheckIntentProtocol()
    {
        Require(HandshakeCodec.CurrentProtocolVersion == 14, "IntentResult requires negotiated protocol v14");
        Require(PacketDescriptor.TryGet(PacketType.IntentResult, out _), "IntentResult must be registered");
        Require(!Enum.TryParse<PacketType>("ProxyInvoke", out _) && !Enum.TryParse<PacketType>("CacheManifest", out _),
            "Removed task packet types must not remain in the active protocol");
    }

    private static FeatureFaultKey Key(string capability) => new("test-session", FeatureFaultRole.Client,
        "test.mod", "Widget", capability, "paint");
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
