using RimCoop.Commands;
using RimCoop.Sync;
using Verse;

internal static class T7_07Checks
{
    internal static void Run(Action<string, Action> run)
    {
        run("T7_07a_ConcurrentSpacePause_BecomesIdempotentTargetState", ConcurrentSpacePauseIsIdempotent);
        run("T7_07a_TimeControlGuard_DedupAuthEpochAndHostLocalCollision", TimeControlGuardRules);
        run("T7_07b_ExposableMerge_DisjointMergeConflictAndDeletedTarget", ExposableMergeRules);
        run("T7_07b_ConcurrencyRuleMatrix_ExplicitOutcomes", ConcurrencyRuleMatrix);
    }

    private static void ConcurrentSpacePauseIsIdempotent()
    {
        // Both players see running (Normal) and press Space concurrently.
        var p1Desired = ColonyStateSync.ResolveDesiredSpeedForPauseToggle(false, TimeSpeed.Fast, TimeSpeed.Normal);
        var p2Desired = ColonyStateSync.ResolveDesiredSpeedForPauseToggle(false, TimeSpeed.Fast, TimeSpeed.Normal);
        Assert(p1Desired == TimeSpeed.Paused && p2Desired == TimeSpeed.Paused,
            "Both concurrent pause toggles from running state must resolve to TimeSpeed.Paused.");

        // Resuming from pause restores valid prePauseTimeSpeed, falling back to Normal if invalid.
        var resumeFast = ColonyStateSync.ResolveDesiredSpeedForPauseToggle(true, TimeSpeed.Fast, TimeSpeed.Paused);
        var resumeFallback = ColonyStateSync.ResolveDesiredSpeedForPauseToggle(true, TimeSpeed.Paused, TimeSpeed.Paused);
        Assert(resumeFast == TimeSpeed.Fast, "Unpause must restore valid prePauseTimeSpeed.");
        Assert(resumeFallback == TimeSpeed.Normal, "Unpause with invalid prePauseTimeSpeed must fall back to Normal.");

        ColonyStateSync.TimeControlGuard.Reset();
        var d1 = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            hostEpoch: 10, requestEpoch: 10, peerId: 1, sequence: 1,
            isAuthorized: true, action: TimeControlAction.SetSpeed, requestedSpeed: p1Desired,
            observedRevision: 0, currentlyPaused: false, currentSpeed: TimeSpeed.Normal, prePauseSpeed: TimeSpeed.Fast,
            out var s1, out var r1);
        Assert(d1 == ColonyStateSync.TimeControlDecision.Applied && s1 == TimeSpeed.Paused && r1 == 1,
            "First pause request must apply and advance revision.");

        // Second player's concurrent pause request sees revision 0 and target Paused -> idempotent no-op (never resumes).
        var d2 = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            hostEpoch: 10, requestEpoch: 10, peerId: 2, sequence: 1,
            isAuthorized: true, action: TimeControlAction.SetSpeed, requestedSpeed: p2Desired,
            observedRevision: 0, currentlyPaused: true, currentSpeed: TimeSpeed.Paused, prePauseSpeed: TimeSpeed.Fast,
            out var s2, out var r2);
        Assert(d2 == ColonyStateSync.TimeControlDecision.IdempotentNoOp && s2 == TimeSpeed.Paused && r2 == 1,
            "Second concurrent pause request must complete idempotently without flipping back to running.");
    }

    private static void TimeControlGuardRules()
    {
        ColonyStateSync.TimeControlGuard.Reset();

        // Wrong epoch rejected.
        var wrongEpoch = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            10, 9, 1, 1, true, TimeControlAction.SetSpeed, TimeSpeed.Fast, 0,
            false, TimeSpeed.Normal, TimeSpeed.Normal, out var ws, out _);
        Assert(wrongEpoch == ColonyStateSync.TimeControlDecision.WrongEpochRejected && ws == TimeSpeed.Normal,
            "Mismatched epoch must be rejected.");

        // Unauthorized peer rejected.
        var unauth = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            10, 10, 3, 1, false, TimeControlAction.SetSpeed, TimeSpeed.Fast, 0,
            false, TimeSpeed.Normal, TimeSpeed.Normal, out _, out _);
        Assert(unauth == ColonyStateSync.TimeControlDecision.UnauthorizedRejected,
            "Unauthorized peer must be rejected.");

        // Valid request applied, duplicate ignored.
        var ok = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            10, 10, 1, 5, true, TimeControlAction.SetSpeed, TimeSpeed.Fast, 0,
            false, TimeSpeed.Normal, TimeSpeed.Normal, out var okSpeed, out var okRev);
        Assert(ok == ColonyStateSync.TimeControlDecision.Applied && okSpeed == TimeSpeed.Fast && okRev == 1,
            "Valid request must apply.");

        var dup = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            10, 10, 1, 5, true, TimeControlAction.SetSpeed, TimeSpeed.Superfast, 1,
            false, TimeSpeed.Fast, TimeSpeed.Normal, out var dupSpeed, out var dupRev);
        Assert(dup == ColonyStateSync.TimeControlDecision.DuplicateIgnored && dupSpeed == TimeSpeed.Fast && dupRev == 1,
            "Duplicate (peerId, sequence) must be ignored.");

        // Host local input advances revision; late remote request with older observedRevision is rejected.
        long localRev = ColonyStateSync.TimeControlGuard.RecordHostLocalInput(10, TimeSpeed.Paused);
        Assert(localRev == 2, "Host local input must advance authoritative revision.");

        var stale = ColonyStateSync.TimeControlGuard.EvaluateHostRequest(
            10, 10, 2, 2, true, TimeControlAction.SetSpeed, TimeSpeed.Superfast, 1,
            true, TimeSpeed.Paused, TimeSpeed.Fast, out var staleSpeed, out var staleRev);
        Assert(stale == ColonyStateSync.TimeControlDecision.StaleRevisionRejected && staleSpeed == TimeSpeed.Paused && staleRev == 2,
            "Stale remote input colliding with newer host-local input must be rejected with current value.");
    }

    private static void ExposableMergeRules()
    {
        const string baseXml = "<RimCoopExposable><a>1</a><b>2</b></RimCoopExposable>";
        const string hostChangedB = "<RimCoopExposable><a>1</a><b>99</b></RimCoopExposable>";
        const string clientChangedA = "<RimCoopExposable><a>42</a><b>2</b></RimCoopExposable>";
        const string clientChangedB = "<RimCoopExposable><a>1</a><b>77</b></RimCoopExposable>";

        Assert(ThingScribeSerializer.TryBuildExposableTopLevelDiff(baseXml, clientChangedA, out var diffA),
            "Diff A build failed.");
        Assert(ThingScribeSerializer.TryBuildExposableTopLevelDiff(baseXml, clientChangedB, out var diffB),
            "Diff B build failed.");

        // Disjoint fields merge cleanly.
        var merged = ExposableDiffSession.TryMergeExposableEdit(hostChangedB, diffA, targetExists: true);
        Assert(merged.Outcome == ConcurrentOutcome.MergedDisjointFields &&
               merged.EffectiveXml.Contains("<a>42</a>") &&
               merged.EffectiveXml.Contains("<b>99</b>"),
            "Disjoint field edits must merge.");

        // Same field modified from stale base returns current authoritative value and conflict field path.
        var conflict = ExposableDiffSession.TryMergeExposableEdit(hostChangedB, diffB, targetExists: true);
        Assert(conflict.Outcome == ConcurrentOutcome.ConflictReturnedCurrentValue &&
               conflict.EffectiveXml == hostChangedB &&
               conflict.ConflictingFields.Contains("b"),
            "Conflicting same-field edit must return current value and conflicting field name.");

        // Same target value is idempotent.
        var echo = ExposableDiffSession.TryMergeExposableEdit(clientChangedA, diffA, targetExists: true);
        Assert(echo.Outcome == ConcurrentOutcome.IdempotentNoOp && echo.EffectiveXml == clientChangedA,
            "Identical target state must complete idempotently.");

        // Deleted target invalidates late edit.
        var deleted = ExposableDiffSession.TryMergeExposableEdit(hostChangedB, diffA, targetExists: false);
        Assert(deleted.Outcome == ConcurrentOutcome.StaleTargetDeleted && deleted.EffectiveXml.Length == 0,
            "Late edit to deleted target must be invalidated.");
    }

    private static void ConcurrencyRuleMatrix()
    {
        Assert(ExposableDiffSession.ResolveConcurrencyOutcome(ConcurrencyRuleKind.IdempotentTarget, true, matchesDesiredState: true).Outcome == ConcurrentOutcome.IdempotentNoOp,
            "IdempotentTarget matching desired state must be IdempotentNoOp.");
        Assert(ExposableDiffSession.ResolveConcurrencyOutcome(ConcurrencyRuleKind.HostArbitratedItem, true).Outcome == ConcurrentOutcome.HostArbitrated,
            "HostArbitratedItem must return HostArbitrated.");
        Assert(ExposableDiffSession.ResolveConcurrencyOutcome(ConcurrencyRuleKind.ExistingTransaction, true).Outcome == ConcurrentOutcome.RouteToExistingTransaction,
            "ExistingTransaction must return RouteToExistingTransaction.");
        Assert(ExposableDiffSession.ResolveConcurrencyOutcome(ConcurrencyRuleKind.DiscardIfDeleted, false).Outcome == ConcurrentOutcome.StaleTargetDeleted,
            "DiscardIfDeleted on missing target must return StaleTargetDeleted.");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }
}
