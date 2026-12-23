using System.Reflection;
using RimCoop.Net;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using RimCoop.Mirror;
using RimWorld;
using Verse;

internal static class HostMutationPlanChecks
{
    internal static void Run(Action<string, Action> run)
    {
        Register(run, "HostMutationPlan_T503_HostAuthorityAndTwoIndependentBusinesses", HostAuthorityAndIndependentBusinesses);
        Register(run, "HostMutationPlan_T503_CompetitionAndLockedRevisionRevalidation", CompetitionAndLockedRevision);
        Register(run, "HostMutationPlan_T503_CrossStackChangesAndExistingRepairGate", CrossStackChangesAndRepairGate);
        Register(run, "HostMutationPlan_T503_InvalidTargetOwnerCapabilityAndInventory", InvalidTargetOwnerCapabilityAndInventory);
        Register(run, "HostMutationPlan_T503_PostCommitExceptionAndLostReceipt", PostCommitExceptionAndLostReceipt);
        Register(run, "HostMutationPlan_T503_PartialUnknownAndDelayedResultFailure", PartialUnknownAndDelayedResultFailure);
        Register(run, "HostMutationPlan_T503_EarlyDuplicateAndDisconnectIsolation", EarlyDuplicateAndDisconnectIsolation);
        Register(run, "HostMutationPlan_T503_DuplicateOldSequenceAndEpochIsolation", DuplicateOldSequenceAndEpochIsolation);
        Register(run, "HostMutationPlan_T503_SameHostPlayersAndReadOnlyObserver", SameHostPlayersAndReadOnlyObserver);
        Register(run, "HostMutationPlan_T503_DelayedOwnershipAndGameTickLimit", DelayedOwnershipAndGameTickLimit);
        Register(run, "HostMutationPlan_T503_BoundedReceiptHistoryAndRetention", BoundedReceiptHistoryAndRetention);
        Register(run, "HostMutationPlan_T503_LegacyRegistrationUsesActualPlanPipeline", LegacyRegistrationUsesActualPlanPipeline);
        Register(run, "HostMutationPlan_T503_ImmediateInvalidatedCommitIsUnknown", ImmediateInvalidatedCommitIsUnknown);
        Register(run, "HostMutationPlan_T503_UnknownPublicationFailureDoesNotRepair", UnknownPublicationFailureDoesNotRepair);
        Register(run, "HostMutationPlan_T704a_AuthenticatedReconnectRetrievesOriginalTerminalStates", AuthenticatedReconnectRetrievesOriginalTerminalStates);
        Register(run, "HostMutationPlan_T704b_PendingDisconnectLateCallbackCompletesOnceAndRebinds", PendingDisconnectLateCallbackCompletesOnceAndRebinds);
        Register(run, "HostMutationPlan_T704b_CrossPlayerEpochAndOperationIdCredentialIsolation", CrossPlayerEpochAndOperationIdCredentialIsolation);
    }

    private static void HostAuthorityAndIndependentBusinesses()
    {
        using var route = new Route();
        var repair = new RepairBusiness();
        var removal = new GeneRemovalBusiness();
        route.Add(repair); route.Add(removal);
        // A deliberately forged source/member/revision in the input-only decision is not host authority.
        route.Submit(repair, "repair-one", ownerId: 119, memberId: 873, expected: 40001);
        Check(route.UiSucceeded == 1 && repair.NativeCalls == 1 && repair.Spent == 4,
            "ack drives the real client Submit completion once; " + string.Join(",", SyntheticTransport.Delivered));
        Check(repair.Preparations == 2 && repair.PriceUsed == 4 && repair.TargetRevision == 1,
            "host reads object/revision/inventory/price and commits exactly once");
        Check(repair.Stacks[0].stackCount == 2 && repair.Target.stackCount == 2,
            $"selected target state: stock={repair.Stacks[0].stackCount}, target={repair.Target.stackCount}, cost={repair.Spent}, revision={repair.TargetRevision}");
        route.PumpWindowReceipts();
        Check(route.UiSucceeded == 1, "queued protocol replies are consumed through the existing client receiver");

        route.Submit(removal, "gene-one");
        Check(removal.NativeCalls == 1 && removal.Removed && removal.Spent == 12 && removal.PriceUsed == 12,
            "independent gene-removal business applies the host operation result");
        Check(repair.NativeCalls == 1 && repair.Spent == 4, "one synthetic business never charges the other");
    }

    private static void CompetitionAndLockedRevision()
    {
        var ledger = new InteractionLedger();
        var map = Route.Map();
        var stack = GameFixture.Active.Thing(10, map);
        var resource = new TransactionResource("test.contested", stack.thingIDNumber);
        int commits = 0, validations = 0;
        HostMutationPlan Plan() => new([resource], [new HostMutationInput(resource, stack, 1, 3, 1)],
            [], 1, () =>
            {
                if (++validations == 1)
                    ledger.ExecutePlanned(7, 44, 10, map, "test.contested", "nested", true, Plan);
                return null;
            }, () => { commits++; stack.stackCount--; return HostMutationCommitResult.Committed; });
        var outer = ledger.ExecutePlanned(7, 43, 9, map, "test.contested", "outer", true, Plan);
        Check(outer == InteractionResult.Complete && commits == 1 && validations == 1,
            "reentrant competing request waits for neither an effect nor an exclusive lock");
        Check(ledger.PendingReceiptCount == 0, "rejected nested operation does not retain a stale idempotency entry");

        int prepares = 0;
        HostMutationPlan ChangedPlan()
        {
            if (++prepares == 2) stack.thingIDNumber = 999;
            return new HostMutationPlan([resource], [new HostMutationInput(resource, stack, stack.thingIDNumber, stack.stackCount, 1)],
                [], 1, () => null, () => { commits++; return HostMutationCommitResult.Committed; });
        }
        int before = commits;
        Check(ledger.ExecutePlanned(7, 45, 30, map, "test.contested", "changed", true, ChangedPlan) == InteractionResult.Rejected &&
            ledger.LastDenialReason == "plan-changed" && commits == before,
            $"locked identity: reason={ledger.LastDenialReason}, commits={commits}/{before}, prepares={prepares}");

        using var route = new Route();
        var revision = new RepairBusiness();
        revision.OnSecondPrepared = () => revision.TargetRevision++;
        route.Add(revision);
        var outcome = Host(route, revision, 7, 902, "revision-race");
        Check(outcome == InteractionResult.Rejected && revision.NativeCalls == 0 &&
            route.Ledger.LastDenialReason == "plan-changed", $"whole atomic plan mismatch rejects before native code: reason={route.Ledger.LastDenialReason}, result={outcome}, plans={string.Join(" || ", revision.Plans)}, native={revision.NativeCalls}");
        Check(Host(route, revision, 7, 903, "revision-retry") == InteractionResult.Complete &&
            revision.NativeCalls == 1, "a fresh comparison can acquire the released lock");
    }

    private static InteractionResult? Host(Route route, Business business, int peer, long id, string key, int tick = 0) =>
        route.Ledger.ExecutePlanned(peer, id, Environment.TickCount64, business.Map, business.Action, key, true,
            () => business.Prepare(peer, business.Map, new InteractionOrder(business.Action, business.Map.uniqueID, Key: key)), tick);

    private static void CrossStackChangesAndRepairGate()
    {
        using var route = new Route();
        var business = new RepairBusiness(1, 3);
        var holder = GameFixture.Active.Thing(400, business.Map);
        var component = new ProbeComp { parent = business.Target };
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(business.Target, new List<ThingComp> { component });
        business.OnCommit = () => component.Value++;
        var order = new List<string>();
        var change = new HostMutationChangeSet
        {
            SourceStacks = business.Stacks,
            Targets = [business.Target],
            Holders = [holder],
            AssociatedComponents = [component],
            PublishDynamicDefinitions = () => order.Add("definitions"),
            CustomRefresh = () => order.Add("other")
        };
        business.ChangeProvider = () => change;
        using var publisher = new RecordingPublisher(order);
        TargetedIntegrityRepairer.Shared.Reset();
        change = change with { Repairs = [new EntityIntegrityDiff(business.Target.thingIDNumber,
            business.Target.def.defName, IntegrityMismatchFlags.ComponentValueDrift, business.Target)] };
        long beforeFaults = SyncFaultTracker.TotalFaultCount;
        Check(Host(route, business, 7, 201, "cross-stack") == InteractionResult.Complete,
            $"cross-stack: reason={route.Ledger.LastDenialReason}, native={business.NativeCalls}, stock0={business.Stacks[0].stackCount}, stock1={business.Stacks[1].stackCount}," +
            $" faults={SyncFaultTracker.TotalFaultCount - beforeFaults}, route={route.DebugRoute(business)}");
        Check(business.Spent == 4 && business.Stacks[0].stackCount == 0 && business.Stacks[1].stackCount == 2,
            "two source stacks are reserved and deducted in the claimant allocation (1/1 + 3/1)");
        business.TargetExists = false;
        Check(Host(route, business, 7, 202, "another-key") == InteractionResult.Rejected && business.NativeCalls == 1,
            "a different correlation still can't fabricate a consumed source");
        Check(publisher.Things.Select(x => x.Id).Order().SequenceEqual(new[] { holder.thingIDNumber,
            business.Target.thingIDNumber }.Concat(business.Stacks.Select(x => x.thingIDNumber)).Order()),
            "source/target/holders use the actual current publisher path: " + string.Join(",", publisher.Things));
        Check(order.First() == "definitions" && order.Last() == "other" && order.IndexOf("thing") > 0,
            "dynamic definitions precede referring things");
        var stacks = ExposableDiffSession.CaptureThingComps(business.Target, nonCoreOnly: false);
        Check(component.Value == 1 && stacks.Any(x => x.BeforeXml.Contains("<t503Value>1</t503Value>", StringComparison.Ordinal)),
            "associated component baseline reflects real post-commit state");
        Check(TargetedIntegrityRepairer.Shared.RepairBatchesSent == 1 &&
            TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered == 0 &&
            SyncFaultTracker.TotalFaultCount == beforeFaults,
            $"targeted repair batch is sent once, without a snapshot fallback (batches={TargetedIntegrityRepairer.Shared.RepairBatchesSent}, fallbacks={TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered}, faults={SyncFaultTracker.TotalFaultCount - beforeFaults})");
    }

    private static void InvalidTargetOwnerCapabilityAndInventory()
    {
        using var route = new Route();
        var absent = new RepairBusiness { TargetExists = false };
        route.Add(absent);
        Check(Host(route, absent, 7, 301, "absent") == InteractionResult.Rejected && absent.NativeCalls == 0 && absent.Spent == 0,
            "vanished/invalid target can't be charged");
        var incapable = new GeneRemovalBusiness { Capable = false };
        route.Add(incapable);
        Check(Host(route, incapable, 8, 302, "not-capable") == InteractionResult.Rejected && incapable.Spent == 0,
            "host capability check is final");
        var wrongOwner = new GeneRemovalBusiness { HolderOwner = 7 };
        route.Add(wrongOwner);
        Check(route.Raw(8, wrongOwner, 303, "wrong-owner") == InteractionResult.Rejected && !wrongOwner.Removed && wrongOwner.Spent == 0,
            "an object can never be used through another player's holder");
        var shortInventory = new RepairBusiness(1);
        route.Add(shortInventory);
        Check(route.Raw(7, shortInventory, 304, "short-inventory") == InteractionResult.Rejected &&
            shortInventory.Stacks[0].stackCount == 1 && shortInventory.Spent == 0,
            "owned aggregate inventory completely covers deduction or rejects atomically");

        var ledger = new InteractionLedger();
        var other = new TransactionResource("test.foreign", 1001);
        var resource = new TransactionResource("test.declared", 1002);
        var stack = GameFixture.Active.Thing(1001, Route.Map());
        HostMutationPlan Foreign() => new([resource],
            [new HostMutationInput(other, stack, 0, 3, 1)], [], 0,
            () => null, () => throw new Exception("unreserved input executed"));
        Check(ledger.ExecutePlanned(7, 305, 1, Route.Map(), "test.bad", "foreign", true, Foreign) == InteractionResult.Rejected,
            "all inputs and targets belong to the explicit atomic resource set");
        HostMutationPlan Unbounded() => new([resource], [], [], 0, () => null, () => HostMutationCommitResult.Committed)
            { Settled = () => true, MaxGameTicks = int.MaxValue };
        Check(ledger.ExecutePlanned(7, 306, 1, Route.Map(), "test.bad", "timer", true, Unbounded) == InteractionResult.Rejected,
            "infinite/fixed waiting budgets are not admitted");
        Check(route.Raw(7, absent, 307, string.Empty) == InteractionResult.Rejected && absent.Preparations == 2,
            "anonymous missing correlation is rejected without a fresh observe");
    }

    private static void PostCommitExceptionAndLostReceipt()
    {
        using var route = new Route();
        var thrown = new RepairBusiness();
        thrown.AfterEffect = () => throw new InvalidOperationException("native effect threw after debit");
        route.Add(thrown);
        Check(route.Raw(7, thrown, 501, "after-effect") == InteractionResult.Unknown,
            "post-commit exception is classified Unknown, not pre-commit Rejected");
        Check(thrown.NativeCalls == 1 && thrown.Spent == 4 && thrown.TargetRevision == 1, "single partial host effect remains");
        thrown.TargetExists = false;
        Check(route.Raw(7, thrown, 502, "after-effect") == InteractionResult.Unknown && thrown.NativeCalls == 1,
            "destroyed state cannot prevent replay of the saved uncertain result");

        using var lostRoute = new Route();
        var dropped = new RepairBusiness();
        lostRoute.Add(dropped);
        SyntheticTransport.DropNextReply = true;
        lostRoute.Submit(dropped, "lost-receipt", ownerId: 0);
        Check(dropped.NativeCalls == 1 && SyntheticTransport.Delivered.Count == 0 && lostRoute.UiSucceeded == 0,
            $"lost reply: native={dropped.NativeCalls}, sent={SyntheticTransport.Attempts.Count}, delivered={SyntheticTransport.Delivered.Count}, success={lostRoute.UiSucceeded}, faults={SyncFaultTracker.TotalFaultCount}, route={lostRoute.DebugRoute(dropped)}, reason={lostRoute.Ledger.LastDenialReason}");
        Check(lostRoute.Raw(7, dropped, 700, "lost-receipt") == InteractionResult.Complete && dropped.NativeCalls == 1,
            $"confirmation retry reads the exact host outcome instead of another debit: native={dropped.NativeCalls}, plans={string.Join(" || ", dropped.Plans)}, attempts={SyntheticTransport.Attempts.Count}, delivered={SyntheticTransport.Delivered.Count}, reason={lostRoute.Ledger.LastDenialReason}");
        Check(lostRoute.UiSucceeded == 0 && dropped.NativeCalls == 1 && SyntheticTransport.Delivered.Count == 1, $"lost first response plus a host resend never writes client UI twice: native={dropped.NativeCalls}, delivered={SyntheticTransport.Delivered.Count}");
    }

    private static void PartialUnknownAndDelayedResultFailure()
    {
        using var route = new Route();
        var partial = new RepairBusiness { AfterEffect = () => HostMutationCommitResult.Unknown };
        partial.ChangeProvider = () => new HostMutationChangeSet
        {
            Repairs = [new EntityIntegrityDiff(partial.Target.thingIDNumber,
                partial.Target.def.defName, IntegrityMismatchFlags.ComponentValueDrift, partial.Target)]
        };
        route.Add(partial);
        TargetedIntegrityRepairer.Shared.Reset();
        Check(Host(route, partial, 7, 801, "partial") == InteractionResult.Unknown && partial.NativeCalls == 1,
            "explicit partial native outcome is not mislabeled success");
        Check(TargetedIntegrityRepairer.Shared.RepairBatchesSent == 0, $"unknown repair gate: reason={route.Ledger.LastDenialReason}, repair={TargetedIntegrityRepairer.Shared.RepairBatchesSent}, native={partial.NativeCalls}");
        Check(Host(route, partial, 7, 802, "partial") == InteractionResult.Unknown && partial.Spent == 4 && partial.NativeCalls == 1,
            "retry neither rolls back an effect nor charges again");

        var invalid = new RepairBusiness { Settled = () => false, Invalidated = () => true };
        route.Add(invalid);
        Check(Host(route, invalid, 7, 803, "delayed-invalidation") == null && invalid.NativeCalls == 1,
            "delayed native effect started exactly once");
        List<InteractionResult> completions = new();
        route.Ledger.Pump(Environment.TickCount64, (pid, request, result) => completions.Add(result));
        Check(invalid.Verifications == 1 && route.Ledger.Count == 0 && completions.SequenceEqual([InteractionResult.Unknown]),
            $"invalidation: verify={invalid.Verifications}, waiting={route.Ledger.Count}, replies={SyntheticTransport.Attempts.Count}, native={invalid.NativeCalls}, plans={string.Join(" || ", invalid.Plans)}, faults={SyncFaultTracker.TotalFaultCount}");
        Check(invalid.NativeCalls == 1, "no rerun on invalidation");
    }

    private static void EarlyDuplicateAndDisconnectIsolation()
    {
        using var route = new Route();
        var pending = new RepairBusiness { Settled = () => false };
        route.Add(pending);
        Check(Host(route, pending, 7, 801, "pending") == null && pending.NativeCalls == 1,
            "an outstanding native claim produces no premature reply");
        Check(Host(route, pending, 7, 802, "pending") == null && pending.NativeCalls == 1 && SyntheticTransport.Attempts.Count == 0,
            $"early receipt: native={pending.NativeCalls}, sent={SyntheticTransport.Attempts.Count}");
        route.Ledger.Disconnect(7);
        pending.Settled = () => true;
        route.Ledger.Pump(Environment.TickCount64, static (pid, request, result) => SyntheticTransport.Receive(pid, request, result));
        Check(pending.NativeCalls == 1 && SyntheticTransport.Attempts.Count == 0,
            "late completion must not send to a recycled connection");
        Check(Host(route, pending, 7, 803, "pending") == InteractionResult.Unknown && pending.NativeCalls == 1,
            "new connection can't inherit the old success receipt");
        Check(route.Ledger.PendingReceiptCount == 0 && route.Ledger.MutationReceiptCount >= 1,
            "disconnected in-flight result has an immutable unknown cache");
        Check(Host(route, pending, 9, 804, "pending") == InteractionResult.Rejected && pending.NativeCalls == 1,
            "different peer has an independent idempotency scope and cannot use the still-held resource");
    }

    private static void DuplicateOldSequenceAndEpochIsolation()
    {
        using var route = new Route();
        var business = new RepairBusiness();
        route.Add(business);
        SyntheticTransport.Receive(7, 4001, InteractionResult.Unknown);
        Check(route.UiSucceeded == 0 && business.NativeCalls == 0, "a reply arriving before a request cannot claim an operation");
        Check(route.Raw(7, business, 401, "operation") == InteractionResult.Complete, "first sequence executes");
        Check(route.Raw(7, business, 401, "operation") == InteractionResult.Rejected && business.NativeCalls == 1,
            "exact duplicate after completion does not execute");
        Check(route.Raw(7, business, 400, "operation") == InteractionResult.Rejected && business.NativeCalls == 1,
            "older frame never establishes a different business effect");
        Check(route.Raw(7, business, 400, "older-key") == InteractionResult.Rejected && business.NativeCalls == 1,
            "older incoming sequence cannot be used to bypass a new confirmation key");
        Check(route.RawRawHostEpoch(7, business, 402, "old-epoch", RimCoopSession.HostEpoch - 1) == null &&
            business.NativeCalls == 1, "epoch mismatch never reaches the resource planner");
        Route.BumpHostEpoch();
        route.PumpWindowReceipts();
        Check(route.Raw(7, business, 403, "operation") == InteractionResult.Complete && business.NativeCalls == 1,
            "a new epoch doesn't revive an already consumed object after sequence reset");
        business.TargetExists = false;
        int finalCommitCount = business.NativeCalls;
        Check(route.Raw(8, business, 403, "operation") == InteractionResult.Rejected && business.NativeCalls == finalCommitCount,
            "peer scope does not copy another player's confirmation");
    }

    private static void SameHostPlayersAndReadOnlyObserver()
    {
        using var route = new Route();
        var first = new RepairBusiness();
        var second = new GeneRemovalBusiness { HolderOwner = 9 };
        route.Add(first); route.Add(second);
        Check(route.Raw(7, first, 1, "same-correlation") == InteractionResult.Complete &&
            route.Raw(9, second, 1, "same-correlation") == InteractionResult.Complete,
            "two host peers may use the same client-local sequence and confirmation");
        Check(first.NativeCalls == 1 && second.NativeCalls == 1 && first.Spent == 4 && second.Spent == 12,
            "prices and results remain peer-local despite same-host execution");
        // The permission manager executes before any factory or coordinator acquisition.
        var before = first.Preparations;
        PeerPermissionManager.Shared.SetSpectatorMode(4, true);
        Check(route.Raw(4, first, 2, "read-only") == InteractionResult.Rejected && first.Preparations == before,
            "spectator/read-only peer cannot run a plan factory");
        Check(!route.Ledger.Claim(0, 1), "peer zero can never be a native actor");
        PeerPermissionManager.Shared.SetSpectatorMode(4, false);
    }

    private static void DelayedOwnershipAndGameTickLimit()
    {
        var ledger = new InteractionLedger();
        var resource = new TransactionResource("test.delay", 88);
        int native = 0, reconcile = 0, replies = 0;
        bool complete = false;
        HostMutationPlan Plan() => new([resource], [], [], 0, () => null, () => { native++; return HostMutationCommitResult.Committed; })
            {
                Settled = () => complete,
                MaxGameTicks = 120,
                Changes = () => new HostMutationChangeSet { CustomRefresh = () => reconcile++ }
            };
        Check(ledger.ExecutePlanned(7, 44, 1000, Route.Map(), "delay", "claim", true, Plan, 500) == null,
            "committed asynchronous operation retains host ownership");
        ledger.Pump(70_000, (_, _, _) => replies++, 600);
        Check(ledger.Count == 1 && replies == 1, "wall-clock yields one Unknown but doesn't abandon the live game-tick budget");
        ledger.Pump(70_000, (_, _, _) => replies++, 619);
        Check(ledger.Count == 1 && reconcile == 0, "nothing refreshes before settlement");
        ledger.Pump(70_000, (_, _, _) => replies++, 620);
        Check(ledger.Count == 0 && replies == 1 && reconcile == 1 && native == 1,
            $"expiry: count={ledger.Count}, replies={replies}, reconcile={reconcile}, native={native}");
        complete = true; reconcile = 0;
        HostMutationPlan SynchronousNewPeerPlan() => new([resource], [], [], 0, () => null, () => HostMutationCommitResult.Committed)
        { Changes = () => new HostMutationChangeSet { CustomRefresh = () => reconcile++ } };
        Check(ledger.ExecutePlanned(8, 55, 70_001, Route.Map(), "delay", "new-peer", true, SynchronousNewPeerPlan, 1) == InteractionResult.Complete &&
            reconcile == 1, "other actors acquire the released plan without inheriting the old timer");
    }

    private static void BoundedReceiptHistoryAndRetention()
    {
        var cache = new HostMutationReceiptCache();
        for (int i = 0; i < HostMutationReceiptCache.MaxEntries; i++)
            Check(cache.Begin(7, "business", "key-" + i, 1000), "in-range receipt " + i);
        Check(!cache.Begin(7, "business", "overflow", 1000), "the next in-flight receipt is capped");
        Check(cache.Count == 256 && cache.PendingCount == 256 && !cache.Begin(8, "business", "overflow", 1001),
            "unacknowledged histories have a hard cap");
        for (int i = 0; i < 256; i++) cache.Complete(7, "business", "key-" + i, InteractionResult.Unknown, 2000);
        Check(cache.PendingCount == 0 && cache.Count == 256, "bounded unknown outcomes stay distinct from pre-commit rejection");
        cache.Prune(2000 + HostMutationReceiptCache.LifetimeMs);
        Check(cache.Count <= 256, "expired terminal records free their quota");
        cache.Begin(4, "business", "key-1", 3000);
        cache.Complete(4, "business", "key-1", InteractionResult.Complete, 3001);
        Check(cache.Count == 1,
            "same correlation in a different peer is not overwritten");
        cache.Disconnect(4, 3002);
        Check(cache.TryGet(4, "business", "key-1", 3003, out var disconnected) && disconnected == InteractionResult.Unknown,
            "recycled peer legacy result is Unknown");
        cache.Clear();
        Check(cache.Count == 0 && cache.PendingCount == 0, "session reset clears all correlation state");
    }

    private static void ImmediateInvalidatedCommitIsUnknown()
    {
        var map = Route.Map();
        int commits = 0, repairs = 0, flushed = 0;
        var ledger = new InteractionLedger(null, (_, _, _) => flushed++,
            (_, _, _) => repairs++);
        var plan = new HostMutationPlan([new TransactionResource("test.unit", map.uniqueID)], [], [], 0, () => null, () =>
        {
            commits++;
            return HostMutationCommitResult.Committed;
        }) { Invalidated = () => true };
        Check(ledger.ExecutePlanned(7, 700, 1, map, "invalidated", "key", true, () => plan) == InteractionResult.Unknown,
            "a committed object invalidated by the native operation is Unknown");
        Check(ledger.ExecutePlanned(7, 701, 2, map, "invalidated", "key", true,
            () => throw new InvalidOperationException("must replay cached Unknown")) == InteractionResult.Unknown,
            "delayed duplicate must not promote Unknown to Complete");
        Check(commits == 1 && repairs == 0 && flushed == 1 && ledger.PendingReceiptCount == 0,
            "unknown commit refreshes once and never admits repair evidence");
    }

    private static void UnknownPublicationFailureDoesNotRepair()
    {
        var map = Route.Map();
        int commits = 0, repairs = 0;
        var ledger = new InteractionLedger(null, (_, _, _) => throw new InvalidOperationException("post-commit publication failure"),
            (_, _, _) => repairs++);
        var plan = SyncPlan(map, () =>
        {
            commits++;
            return HostMutationCommitResult.Committed;
        });
        Check(ledger.ExecutePlanned(7, 702, 1, map, "publish-failure", "key", true,
            () => plan) == InteractionResult.Unknown && commits == 1 && repairs == 0,
            "a host-side publication failure is Unknown, without repair");
        Check(ledger.ExecutePlanned(7, 703, 2, map, "publish-failure", "key", true,
            () => throw new InvalidOperationException("must not execute twice")) == InteractionResult.Unknown && commits == 1,
            "publication failure cannot cause a repeated deduction");
    }

    private static HostMutationPlan SyncPlan(Map map, Func<HostMutationCommitResult> commit) =>
        new(new[] { new TransactionResource("test.unit", map.uniqueID) }, [], [], 0, () => null, commit);

    private static void AuthenticatedReconnectRetrievesOriginalTerminalStates()
    {
        var map = Route.Map();
        var ledger = new InteractionLedger();
        long epoch = 9001;
        var playerA = Guid.NewGuid();
        int completeCommits = 0, rejectedCommits = 0, unknownCommits = 0;

        var okPlan = new HostMutationPlan([new TransactionResource("t704.ok", 1)], [], [], 0, () => null, () =>
        {
            completeCommits++;
            return HostMutationCommitResult.Committed;
        });
        var rejectPlan = new HostMutationPlan([new TransactionResource("t704.rej", 2)], [], [], 0, () => null, () =>
        {
            rejectedCommits++;
            return HostMutationCommitResult.NotCommitted;
        });
        var unknownPlan = new HostMutationPlan([new TransactionResource("t704.unk", 3)], [], [], 0, () => null, () =>
        {
            unknownCommits++;
            return HostMutationCommitResult.Unknown;
        });

        Check(ledger.ExecutePlanned(7, 1, 1000, map, "t704.op", "ok-1", true, () => okPlan, 0, epoch, playerA) == InteractionResult.Complete,
            "initial authenticated complete executes");
        Check(ledger.ExecutePlanned(7, 2, 1001, map, "t704.op", "rej-1", true, () => rejectPlan, 0, epoch, playerA) == InteractionResult.Rejected,
            "initial authenticated reject executes");
        Check(ledger.ExecutePlanned(7, 3, 1002, map, "t704.op", "unk-1", true, () => unknownPlan, 0, epoch, playerA) == InteractionResult.Unknown,
            "initial authenticated unknown executes");

        ledger.Disconnect(7);

        // Reconnect with a completely different PeerId (19) in the same HostEpoch and PlayerIdentity.
        var qOk = ledger.QueryOperation(epoch, playerA, "t704.op", "ok-1", 1050, rebindReplyPeer: 19);
        Check(qOk.State == HostMutationQueryState.Complete && qOk.Result == InteractionResult.Complete && !qOk.NeedsReconciliation,
            $"reconnected player retrieves original Complete state: {qOk}");
        var qRej = ledger.QueryOperation(epoch, playerA, "t704.op", "rej-1", 1051, rebindReplyPeer: 19);
        Check(qRej.State == HostMutationQueryState.Rejected && qRej.Result == InteractionResult.Rejected &&
            qRej.Reason == "native-not-committed",
            $"reconnected player retrieves original Rejected state and reason: {qRej}");
        var qUnk = ledger.QueryOperation(epoch, playerA, "t704.op", "unk-1", 1052, rebindReplyPeer: 19);
        Check(qUnk.State == HostMutationQueryState.Unknown && qUnk.Result == InteractionResult.Unknown &&
            qUnk.NeedsReconciliation && !string.IsNullOrEmpty(qUnk.Reason),
            $"reconnected player retrieves Unknown state requiring reconciliation: {qUnk}");

        // Replaying the same keys on new PeerId 19 must not re-run Commit().
        Check(ledger.ExecutePlanned(19, 1, 1060, map, "t704.op", "ok-1", true, () => okPlan, 0, epoch, playerA) == InteractionResult.Complete &&
            completeCommits == 1, "reconnected replay returns cached Complete without second commit");
        Check(ledger.ExecutePlanned(19, 2, 1061, map, "t704.op", "rej-1", true, () => rejectPlan, 0, epoch, playerA) == InteractionResult.Rejected &&
            ledger.LastDenialReason == "native-not-committed" && rejectedCommits == 1,
            "reconnected replay returns cached Rejected reason without second commit");
        Check(ledger.ExecutePlanned(19, 3, 1062, map, "t704.op", "unk-1", true, () => unknownPlan, 0, epoch, playerA) == InteractionResult.Unknown &&
            unknownCommits == 1, "reconnected replay returns cached Unknown without second commit");
    }

    private static void PendingDisconnectLateCallbackCompletesOnceAndRebinds()
    {
        var map = Route.Map();
        var ledger = new InteractionLedger();
        long epoch = 9002;
        var playerA = Guid.NewGuid();
        bool settledLate = false;
        int commitsLate = 0;
        var repliesLate = new List<(int Peer, long Req, InteractionResult Result)>();

        HostMutationPlan LatePlan() => new([new TransactionResource("t704.late", 10)], [], [], 0, () => null, () =>
        {
            commitsLate++;
            return HostMutationCommitResult.Committed;
        })
        {
            Settled = () => settledLate,
            MaxGameTicks = 500
        };

        Check(ledger.ExecutePlanned(7, 11, 2000, map, "t704.delay", "late-1", true, LatePlan, 100, epoch, playerA) == null,
            "delayed authenticated operation enters pending state");
        ledger.Disconnect(7);

        var qPending = ledger.QueryOperation(epoch, playerA, "t704.delay", "late-1", 2050);
        Check(qPending.State == HostMutationQueryState.Pending && qPending.Result == null,
            "disconnected in-flight authenticated operation remains Pending instead of prematurely Unknown");

        // Late settlement while disconnected: completes receipt once, does NOT send to old PeerId 7.
        settledLate = true;
        ledger.Pump(2100, (pid, req, res) => repliesLate.Add((pid, req, res)), 120);
        Check(repliesLate.Count == 0 && commitsLate == 1 && ledger.Count == 0,
            "late completion after disconnect never sends to old PeerId");
        var qCompleted = ledger.QueryOperation(epoch, playerA, "t704.delay", "late-1", 2150);
        Check(qCompleted.State == HostMutationQueryState.Complete && qCompleted.Result == InteractionResult.Complete,
            "late callback finalizes original receipt as Complete once");

        // A second Pump or duplicate Complete cannot mutate or double-complete the receipt.
        var cache = new HostMutationReceiptCache();
        Check(cache.Begin(epoch, playerA, 7, "t704.delay", "once", 3000), "cache begin once");
        Check(cache.Complete(epoch, playerA, "t704.delay", "once", InteractionResult.Complete, 3001), "first completion succeeds");
        Check(!cache.Complete(epoch, playerA, "t704.delay", "once", InteractionResult.Unknown, 3002), "second late completion rejected");
        Check(cache.TryQuery(epoch, playerA, "t704.delay", "once", 3003, out var onceResult) &&
            onceResult.State == HostMutationQueryState.Complete, "terminal state stays immutable");

        // Reconnect before settlement: query rebinds reply address to new PeerId 24.
        bool settledRebind = false;
        var repliesRebind = new List<(int Peer, long Req, InteractionResult Result)>();
        HostMutationPlan RebindPlan() => new([new TransactionResource("t704.rebind", 11)], [], [], 0, () => null,
            () => HostMutationCommitResult.Committed)
        {
            Settled = () => settledRebind,
            MaxGameTicks = 500
        };
        Check(ledger.ExecutePlanned(7, 21, 4000, map, "t704.delay", "rebind-1", true, RebindPlan, 200, epoch, playerA) == null,
            "rebind operation starts on old PeerId 7");
        ledger.Disconnect(7);
        var qRebind = ledger.QueryOperation(epoch, playerA, "t704.delay", "rebind-1", 4050, rebindReplyPeer: 24);
        Check(qRebind.State == HostMutationQueryState.Pending, "query before settlement returns Pending and rebinds");
        settledRebind = true;
        ledger.Pump(4100, (pid, req, res) => repliesRebind.Add((pid, req, res)), 220);
        Check(repliesRebind.Count == 1 && repliesRebind[0].Peer == 24 && repliesRebind[0].Result == InteractionResult.Complete,
            "settlement replies to rebound PeerId 24, never old PeerId 7");
    }

    private static void CrossPlayerEpochAndOperationIdCredentialIsolation()
    {
        var map = Route.Map();
        var ledger = new InteractionLedger();
        long epoch = 9003;
        var playerA = Guid.NewGuid();
        var playerB = Guid.NewGuid();

        var plan = SyncPlan(map, () => HostMutationCommitResult.Committed);
        Check(ledger.ExecutePlanned(7, 1, 5000, map, "t704.iso", "secret-op", true, () => plan, 0, epoch, playerA) == InteractionResult.Complete,
            "player A executes secret-op");

        // Another authenticated player cannot query player A's operation.
        Check(ledger.QueryOperation(epoch, playerB, "t704.iso", "secret-op", 5010).State == HostMutationQueryState.NotFound,
            "player B cannot query player A receipt");
        // Different room generation (HostEpoch) cannot query.
        Check(ledger.QueryOperation(epoch + 1, playerA, "t704.iso", "secret-op", 5010).State == HostMutationQueryState.NotFound,
            "different HostEpoch cannot query old generation receipt");
        // Operation ID alone (empty player identity) cannot query.
        Check(ledger.QueryOperation(epoch, Guid.Empty, "t704.iso", "secret-op", 5010).State == HostMutationQueryState.NotFound,
            "empty player identity cannot use operation ID as credential");

        // HostInteractionBus.TryQueryForPeer denies unauthenticated/uncontrolled peer.
        using var route = new Route();
        Check(!HostInteractionBus.TryQueryForPeer(99, "t704.iso", "secret-op", out _),
            "unauthenticated peer cannot query via HostInteractionBus");

        // Query wire codec round-trip and malformed payload rejection.
        byte[] encodedQuery = HostInteractionBus.EncodeQuery(77, "t704.iso", "secret-op");
        Check(HostInteractionBus.TryReadQuery(encodedQuery, out long reqId, out string action, out string key) &&
            reqId == 77 && action == "t704.iso" && key == "secret-op",
            "query encode/decode round-trip");
        Check(!HostInteractionBus.TryReadQuery([1, 2, 3], out _, out _, out _),
            "truncated query rejected");

        var reply = new HostMutationQueryResult(HostMutationQueryState.Rejected, InteractionResult.Rejected,
            "native-not-committed", epoch, playerA);
        byte[] encodedReply = HostInteractionBus.EncodeQueryReply(77, reply);
        Check(HostInteractionBus.TryDecodeQueryReply(encodedReply, out long replyReq, out var state, out var res, out string reason) &&
            replyReq == 77 && state == HostMutationQueryState.Rejected && res == InteractionResult.Rejected &&
            reason == "native-not-committed",
            "query reply encode/decode round-trip");
        Check(!HostInteractionBus.TryDecodeQueryReply([1, 2, 3], out _, out _, out _, out _),
            "truncated query reply rejected");
    }

    private static void LegacyRegistrationUsesActualPlanPipeline()
    {
        using var route = new Route();
        Route.Map();
        string action = "test.legacy-" + Guid.NewGuid().ToString("N");
        int validate = 0, commit = 0, refresh = 0;
        HostTransactions.Register(action, (_, map, _) => [new TransactionResource("test.legacy", map.uniqueID)],
            (_, _, _) => { validate++; return true; },
            (_, _, _) => { commit++; return true; },
            (_, _, _) => refresh++);
        Check(HostInteractionBus.Registrations.Any(x => x.Key == action), "old API stays registered in HostInteractionBus");
    }

    private static class SyntheticTransport
    {
        internal static readonly List<(int Peer, long Request, InteractionResult Result)> Attempts = new();
        internal static readonly List<long> Delivered = new();
        internal static bool DropNextReply;
        internal static void Reset()
        {
            Attempts.Clear();
            Delivered.Clear();
            DropNextReply = false;
        }
        internal static void Receive(int peer, long request, InteractionResult result)
        {
            Attempts.Add((peer, request, result));
            if (DropNextReply) { DropNextReply = false; return; }
            Delivered.Add(request);
        }
        internal static void DrainInbound() { }
    }

    private sealed class Route : IDisposable
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static long _epoch = 500;
        private long _nextReqId;
        internal int UiSucceeded;
        internal readonly InteractionLedger Ledger;
        internal Route()
        {
            SyntheticTransport.Reset();
            HostInteractionBus.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            SetHostEpoch(_epoch);
            Ledger = (InteractionLedger)(typeof(HostInteractionBus).GetField("Ledger", All)?.GetValue(null)
                ?? throw new InvalidOperationException("actual host ledger absent"));
        }
        internal static void BumpHostEpoch() => SetHostEpoch(++_epoch);
        private static StreamHostServer CreateFakeHostServer()
        {
            var server = (StreamHostServer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(StreamHostServer));
            typeof(StreamHostServer).GetField("_cts", All)!.SetValue(server, new CancellationTokenSource());
            var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, StreamPeer>();
            peers[7] = OfflineSession.FakePeer(new Queue<StreamPeer.QueuedFrame>(), new StatefulFrameCodec());
            typeof(StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
            typeof(StreamHostServer).GetField("_lifecycle", All)!.SetValue(server, new object());
            typeof(StreamHostServer).GetField("_notices", All)!.SetValue(server, Activator.CreateInstance(typeof(StreamHostServer).GetField("_notices", All)!.FieldType, [StreamHostServer.PeerNoticeCapacity]));
            return server;
        }
        private static void SetHostEpoch(long epoch)
        {
            var manifest = new ModManifest("1.7", [new ModEntry("ludeon.rimworld", "Core", new string('a', 64))]);
            var hs = new HostHandshakeCoordinator(Guid.NewGuid(), epoch, manifest);
            var auth = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator)
                .GetField("_authenticated", All)!.GetValue(hs)!;
            auth[7] = new AuthenticatedPeer(7, Guid.NewGuid(), "HostPeer", 1, Guid.NewGuid());
            typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, hs);
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.HostServer), All)!.SetValue(null, CreateFakeHostServer());
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.Role), All)!.SetValue(null, RimCoopRole.Host);
        }
        internal static Map Map() => GameFixture.Active.CreateMap(55);
        internal void Add(Business business) { HostTransactions.Register(business.Action, business.Prepare); }
        internal void Submit(Business business, string key, int ownerId = 7, int memberId = 0, int expected = 0)
        {
            var order = new InteractionOrder(business.Action, business.Map.uniqueID, ownerId, MemberId: memberId,
                Expected: expected, Key: key);
            var result = Raw(7, business, ++_nextReqId, key);
            if (result == InteractionResult.Complete && !SyntheticTransport.DropNextReply && SyntheticTransport.Delivered.Count > 0)
                OnSuccess();
        }
        internal void OnSuccess() => UiSucceeded++;
        internal InteractionResult? Raw(int peer, Business business, long id, string key)
        {
            if (peer <= 0 || PeerPermissionManager.Shared.IsSpectator(peer))
                return InteractionResult.Rejected;
            if (!Ledger.Claim(peer, id))
                return InteractionResult.Rejected;
            var res = Ledger.ExecutePlanned(peer, id, Environment.TickCount64, business.Map, business.Action, key, true,
                () => business.Prepare(peer, business.Map, new InteractionOrder(business.Action, business.Map.uniqueID, Key: key)));
            if (res.HasValue) SyntheticTransport.Receive(peer, id, res.Value);
            return res;
        }
        internal string DebugRoute(Business business) =>
            $"preparations={business.Preparations}, registered={HostInteractionBus.Registrations.Any(x => x.Key == business.Action)}, handlers={string.Join(",", HostInteractionBus.Registrations.Select(r => r.Key))}, faults={SyncFaultTracker.TotalFaultCount}, plans={string.Join(" || ", business.Plans)}, mapSame={ReferenceEquals(EntityLookup.FindMap(business.Map.uniqueID), business.Map)}";
        internal InteractionResult? RawRawHostEpoch(int inPeer, Business business, long id, string key, long epoch)
        {
            if (epoch != RimCoopSession.HostEpoch) return null;
            return Raw(inPeer, business, id, key);
        }
        internal void PumpWindowReceipts()
        {
            Ledger.Pump(Environment.TickCount64, static (pid, req, res) => SyntheticTransport.Receive(pid, req, res));
        }
        public void Dispose()
        {
            PeerPermissionManager.Shared.SetSpectatorMode(4, false);
            HostInteractionBus.Reset();
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.HostServer), All)!.SetValue(null, null);
            typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.Role), All)!.SetValue(null, RimCoopRole.Off);
        }
    }

    internal abstract class Business
    {
        private static int sequence;
        internal readonly Map Map = GameFixture.Active.CreateMap(NextMap());
        internal readonly string Action = "t503.mutation." + ++sequence;
        internal int NativeCalls, Preparations, Spent, Verifications;
        internal long PriceUsed;
        internal bool TargetExists = true, Capable = true;
        internal Func<string?>? PreparedInvalidation = null;
        internal Func<bool>? Settled;
        internal Func<bool>? Invalidated;
        internal Action? OnCommit;
        internal Func<HostMutationCommitResult>? AfterEffect;
        internal Action? OnSecondPrepared;
        internal Func<HostMutationChangeSet>? ChangeProvider;
        private static int uniqueMaps;
        private static int NextMap()
        {
            int id = 100 + ++uniqueMaps;
            return id;
        }
        internal List<string> Plans { get; } = new();
        internal HostMutationPlan Prepare(int peer, Map map, InteractionOrder order)
        {
            Preparations++;
            if (Preparations == 2) OnSecondPrepared?.Invoke();
            var inputs = Inputs();
            var targets = Targets(peer);
            long price = HostPrice(inputs);
            var revision = Revision;
            var plan = new HostMutationPlan(Resources(), inputs, targets, price,
                () => PreparedInvalidation?.Invoke() ?? Validate(peer, inputs, targets),
                () =>
                {
                    NativeCalls++;
                    ApplyNativeEffect(peer, inputs, price);
                    OnCommit?.Invoke();
                    Verifications++;
                    return AfterEffect?.Invoke() ?? HostMutationCommitResult.Committed;
                })
            {
                VerifyResult = () => TargetExists && ReferenceEquals(map, Map),
                Changes = ChangeProvider,
                Settled = Settled,
                MaxGameTicks = Settled == null ? 0 : 15_000,
                Invalidated = Invalidated
            };
            Plans.Add($"price={price}, rev={revision}, inputs={string.Join(";", inputs.Select(x => $"{x.Resource.Id}/{x.Available}/{x.Amount}/{x.Exists}"))}, targets={string.Join(";", targets.Select(x => $"{x.Resource.Id}/{x.OwnerId}/{x.Revision}/{x.Exists}"))}");
            return plan;
        }
        internal abstract int Revision { get; }
        protected abstract List<TransactionResource> Resources();
        protected abstract List<HostMutationInput> Inputs();
        protected abstract List<HostMutationTarget> Targets(int peer);
        protected abstract long HostPrice(IReadOnlyList<HostMutationInput> inputs);
        protected abstract string? Validate(int peer, IReadOnlyList<HostMutationInput> inputs, IReadOnlyList<HostMutationTarget> targets);
        protected abstract void ApplyNativeEffect(int peer, IReadOnlyList<HostMutationInput> inputs, long price);
    }

    private sealed class RepairBusiness : Business
    {
        internal readonly Thing[] Stacks;
        internal readonly ThingWithComps Target;
        internal int TargetRevision;
        internal RepairBusiness(params int[] counts)
        {
            Stacks = (counts.Length == 0 ? [4] : counts).Select((count, i) =>
                GameFixture.Active.Thing(500 + i, Map, count)).ToArray();
            Target = GameFixture.Active.Thing(700, Map);
        }
        internal override int Revision => TargetRevision;
        protected override List<TransactionResource> Resources() => Stacks.Select(x => new TransactionResource("test.stack", x.thingIDNumber))
            .Append(new TransactionResource("test.target", Target.thingIDNumber)).ToList();
        protected override List<HostMutationInput> Inputs()
        {
            var result = new List<HostMutationInput>();
            int needed = 2;
            foreach (var stack in Stacks)
            {
                if (needed == 0) break;
                int amount = Math.Min(needed, stack.stackCount);
                if (amount <= 0) continue;
                // Every stack is separately reserved, although its participation is in the atomic aggregate.
                result.Add(new HostMutationInput(new TransactionResource("test.stack", stack.thingIDNumber), stack,
                    stack.stackCount, stack.stackCount, amount, stack.Spawned));
                needed -= amount;
            }
            return result;
        }
        protected override List<HostMutationTarget> Targets(int peer) =>
            [new HostMutationTarget(new TransactionResource("test.target", Target.thingIDNumber), Target, TargetRevision, 7,
                Target.Spawned && TargetExists)];
        protected override long HostPrice(IReadOnlyList<HostMutationInput> inputs) => inputs.Sum(x => x.Amount) + 2;
        protected override string? Validate(int peer, IReadOnlyList<HostMutationInput> inputs, IReadOnlyList<HostMutationTarget> targets) =>
            TargetExists && Capable && inputs.Sum(x => x.Amount) == 2 && TargetRevision == targets[0].Revision ? null : "host validation";
        protected override void ApplyNativeEffect(int peer, IReadOnlyList<HostMutationInput> inputs, long price)
        {
            foreach (var input in inputs)
            {
                ((Thing)input.Stack!).stackCount -= input.Amount;
                Spent += input.Amount;
            }
            Spent += 2;
            Target.stackCount++;
            TargetRevision++;
            PriceUsed = price;
        }
    }

    private sealed class GeneRemovalBusiness : Business
    {
        internal readonly Thing Essence;
        internal readonly ThingWithComps Holder;
        internal int HolderOwner = 7;
        internal bool Removed;
        internal GeneRemovalBusiness()
        {
            Essence = GameFixture.Active.Thing(800, Map, 6);
            Holder = GameFixture.Active.Thing(900, Map);
        }
        internal override int Revision => Removed ? 1 : 0;
        protected override List<TransactionResource> Resources() => [new("test.gene.input", Essence.thingIDNumber), new("test.gene.holder", Holder.thingIDNumber)];
        protected override List<HostMutationInput> Inputs() => [new(new TransactionResource("test.gene.input", Essence.thingIDNumber), Essence, Removed ? 1 : 0, Essence.stackCount, 6, Essence.Spawned)];
        protected override List<HostMutationTarget> Targets(int peer) => [new(new TransactionResource("test.gene.holder", Holder.thingIDNumber), Holder, Revision, peer, Holder.Spawned && TargetExists)];
        protected override long HostPrice(IReadOnlyList<HostMutationInput> inputs) => 12;
        protected override string? Validate(int peer, IReadOnlyList<HostMutationInput> inputs, IReadOnlyList<HostMutationTarget> targets) =>
            TargetExists && Capable && HolderOwner == peer && !Removed && targets[0].OwnerId == HolderOwner ? null : "host gene owner/capability";
        protected override void ApplyNativeEffect(int peer, IReadOnlyList<HostMutationInput> inputs, long price)
        {
            ((Thing)inputs[0].Stack!).stackCount -= inputs[0].Amount;
            Removed = true; Spent = (int)price; PriceUsed = price;
        }
    }

    private sealed class GameFixture : IDisposable
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        internal static GameFixture Active = null!;
        private readonly Game? previousGame;
        private readonly GameFixture? previousActive;
        private readonly ProgramState previousProgramState;
        private readonly List<Map> maps = [];

        internal GameFixture()
        {
            previousGame = Current.Game;
            previousActive = Active;
            previousProgramState = Current.ProgramState;
            Current.Game = OfflineSession.Bare<Game>();
            Current.ProgramState = ProgramState.Playing;
            Active = this;
            UpdateMaps();
        }

        internal Map CreateMap(int id)
        {
            if (maps.Find(x => x.uniqueID == id) is { } existing) return existing;
            var map = OfflineSession.Bare<Map>();
            map.uniqueID = id;
            map.info = new MapInfo { Size = new IntVec3(25, 1, 25) };
            map.cellIndices = new CellIndices(map);
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.listerBuildings = new ListerBuildings();
            map.components = [];
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)maps.Count);
            maps.Add(map);
            UpdateMaps();
            return map;
        }

        internal ThingWithComps Thing(int id, Map map, int count = 1, bool spawned = true)
        {
            var thing = OfflineSession.Bare<ThingWithComps>();
            thing.def = new ThingDef { defName = "T503_Resource", label = "T503 resource", category = ThingCategory.Item, thingClass = typeof(ThingWithComps) };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(thing.def, true);
            thing.thingIDNumber = id;
            thing.stackCount = count;
            if (spawned)
            {
                if (map.listerThings.AllThings.Any(x => x.thingIDNumber == id)) throw new InvalidOperationException("duplicate fixture identity");
                typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)map.Index);
                map.listerThings.Add(thing);
            }
            return thing;
        }

        internal void Despawn(Thing thing)
        {
            thing.Map?.listerThings.Remove(thing);
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)-1);
        }

        private void UpdateMaps() => typeof(Game).GetField("maps", All)!.SetValue(Current.Game, maps.ToList());

        public void Dispose()
        {
            Current.Game = previousGame;
            Current.ProgramState = previousProgramState;
            Active = previousActive!;
        }
    }

    private sealed class ProbeComp : ThingComp
    {
        internal int Value;
        public override void PostExposeData() => Scribe_Values.Look(ref Value, "t503Value");
    }

    private sealed class RecordingPublisher : IDisposable
    {
        private readonly List<string> order;
        private readonly HostSyncPublisher realPublisher;

        public RecordingPublisher(List<string> order)
        {
            this.order = order;
            realPublisher = MirrorSyncRuntime.HostPublisher;
            realPublisher.ThingRefreshedQueuedForTest += NotifyThingRefreshed;
        }

        internal List<(int Id, int MapId)> Things { get; } = new();
        internal void NotifyThingRefreshed(Thing thing, Map map)
        {
            Things.Add((thing.thingIDNumber, map.uniqueID));
            order.Add("thing");
        }

        public void Dispose()
        {
            realPublisher.ThingRefreshedQueuedForTest -= NotifyThingRefreshed;
        }
    }

    private static void Register(Action<string, Action> run, string name, Action test) =>
        run(name, () => { using var game = new GameFixture(); test(); });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
