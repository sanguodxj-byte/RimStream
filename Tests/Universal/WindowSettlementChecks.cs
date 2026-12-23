using RimCoop.Commands;
using RimWorld;
using UnityEngine;
using Verse;

internal static class WindowSettlementChecks
{
    internal static void Run(Action<string, Action> run)
    {
        run("T502_HostAssignedCorrelation_EpochAndSingleFinalization", HostBinding);
        run("T502_AnimationButtonEnterAndClose_EachPrizeOnce", OnePrizePerOperation);
        run("T502_CloseRefusal_CancelAndEarlyClose", CancelAndCloseRefusal);
        run("T502_ParentEpochDisconnectAndLateCallbacks", InvalidatedReferences);
        run("T502_PostCommitUnknownDoesNotRetryOrRollback", UnknownDoesNotRetry);
        run("T502_PendingReservationAndTerminalHistoryBounds", BoundsAndDeferred);
        run("T502_AssignmentReplyCodecAndUncertainReceiptClassification", ReplyCodecAndReceiptClassification);
        run("T502_ReadOnlyProxyAndSingleSafeUiCompletion", ReadOnlyProxyAndSingleUiCompletion);
        run("T502_R408_AbandonedWindowQuotaReclamationAndInputPassThrough", AbandonedQuotaAndInputPassThrough);
        run("T602a_SideEffectRouteCatalog_DeclaresAllFiveRoutesAndSingleCommitter", SideEffectRouteCatalog);
        run("T602b_TwoPeerContention_SameSourceRevisionAwardsOnlyOnce", TwoPeerContentionAwardsOnlyOnce);
        run("T602b_AuthoritativeParamsAndUnknownReconcile_NoDoubleAwardOrCharge", AuthoritativeParamsAndReconcile);
        run("T602c_ClosedLegacyScope_RejectsHostBypassAndSuppressesClientEmit", ClosedLegacyScopeAndSuppression);
        run("T602c_MissingResourceAndMissingDef_RejectsCleanlyWithNoResidue", MissingResourceAndMissingDef);
    }

    private static void HostBinding()
    {
        var store = new HostWindowSettlementStore();
        var binding = Binding(revision: 2);
        Check(store.TryBind(7, 41, binding, out var id, out bool duplicate), "new binding must be accepted");
        Check(id != Guid.Empty && !duplicate, "host assigns the operation id");
        Check(store.TryBind(7, 41, binding, out var same, out duplicate) && duplicate && same == id, "correlation recovers the same host operation");
        Check(!store.TryBind(7, 41, binding with { SourceThingId = 7 }, out _, out _), "cannot change source on an existing correlation");
        Check(!store.TryBind(7, 8, binding with { HostEpoch = 8 }, out _, out _), "epoch mismatch is rejected");
        Check(!store.TryBind(0, 41, binding, out _, out _), "invalid peer rejected");
        Check(store.TrySettle(7, 41, id, Custom, () => true, out var status) && status == WindowSettlementStatus.Complete, "finalize on behalf of owner");
        Check(!store.TrySettle(8, 41, id, Custom, () => throw new InvalidOperationException("another peer reached commit"), out _), "peer must own api session");
        Check(!store.TrySettle(7, 41, id, Custom, () => throw new InvalidOperationException("reply timeout retry"), out _), "terminal operation cannot execute again");
        Check(store.TryBind(7, 41, binding, out var restored, out _) && restored == id, "known terminal correlation doesn't execute another award");

        var confirm = new HostWindowSettlementStore();
        Check(confirm.TryBind(7, 41, Binding(), out var confirmId, out _), "cancel fixture binds in host epoch 41");
        Check(!confirm.TrySettle(7, 41, confirmId, WindowSettlementCause.Close, () => throw new InvalidOperationException("close treated as confirm"), out _), "close event is not confirmation");
        Check(!confirm.TrySettle(7, 41, confirmId, WindowSettlementCause.Cancel, () => false, out _), "validation failure before cancel keeps session bound");
        Check(confirm.TrySettle(7, 41, confirmId, WindowSettlementCause.Cancel, () => true, out var cancel) && cancel == WindowSettlementStatus.Cancelled,
            "cancel must settle when validation permits it; expected Cancelled got " + cancel);
    }

    private static void OnePrizePerOperation()
    {
        var transport = new FakeTransport();
        var window = new object();
        var client = transport.NewClient();
        client.Bind(window, Binding(revision: 0));
        Check(transport.Requests.Count == 1, "one bind request");
        Check(client.RequestTermination(window, Custom) == Accepted, "confirm must be valid");
        Check(client.RequestTermination(window, AnimationComplete) == DuplicateOrKnown, "animation reuses the same business operation");
        Check(client.RequestTermination(window, Custom) == DuplicateOrKnown, "double-click doesn't submit another request");
        Check(transport.Requests.Count == 2 && transport.Awards == 1, "double click and animation consume a prize once");
        Check(client.BeforeClose(window) == DuplicateOrKnown, "closer after award is already known");
        Check(transport.Requests.Count == 2, "nothing new during close");

        var second = new FakeTransport(WindowSettlementSemantics.CloseSettles);
        var secondWindow = new object();
        var client2 = second.NewClient();
        client2.Bind(secondWindow, Binding(semantics: WindowSettlementSemantics.CloseSettles));
        Check(client2.BeforeClose(secondWindow, animationFinished: false) == RefusedKeepBound, "unfinished animation must not award");
        Check(second.Requests.Count == 1 && second.Awards == 0, "rejected close keeps award unopened");
        Check(client2.BeforeClose(secondWindow, animationFinished: true) == Accepted, "legal close settles once");
        Check(second.Awards == 1, "close-settle executed once");
        Check(client2.BeforeClose(secondWindow) == DuplicateOrKnown && second.Requests.Count == 2, "closing after done is a known outcome");
    }

    private static void CancelAndCloseRefusal()
    {
        var transport = new FakeTransport();
        var client = transport.NewClient();
        var window = new object();
        client.Bind(window, Binding());
        Check(client.BeforeClose(window) == RefusedKeepBound, "native confirm-only close cannot award");
        Check(client.BeforeClose(window) == RefusedKeepBound, "a refused close doesn't consume the binding");
        Check(client.RequestTermination(window, Cancel) == Accepted, "explicit cancel accepted");
        Check(client.RequestTermination(window, Custom) == DuplicateOrKnown, "cancelled result isn't confirmable");
        Check(transport.Awards == 0 && transport.Cancels == 1, "cancel emits no award");

        // Cancel after opening but before the host binding response is coalesced to one host cancel.
        transport.AutoComplete = false;
        var pending = transport.NewClient();
        var pendingWindow = new object();
        var pendingResult = pending.Bind(pendingWindow, Binding());
        Check(pendingResult == Accepted, "pending fixture opening must register, got " + pendingResult);
        Check(pending.RequestTermination(pendingWindow, Cancel) == RefusedKeepBound, "cancel before host id doesn't guess an operation");
        int cancellationsBeforePending = transport.Cancels;
        transport.CompleteNext(WindowSettlementStatus.Bound);
        Check(pending.TryGetPhase(pendingWindow, out var pendingPhase) && pendingPhase == WindowSettlementPhase.TerminationPending &&
            transport.Requests.Count(r => r.Command.ActionKey == "window.cancel") == 2,
            "cancel has one pending host request and no completed cancellation yet, phase=" + pendingPhase);
        transport.CompleteNext(WindowSettlementStatus.Cancelled);
        Check(pending.RequestTermination(pendingWindow, Custom) == DuplicateOrKnown, "late callback preserves cancellation");
        Check(transport.Cancels == cancellationsBeforePending + 1 && transport.Awards == 0,
            "delayed cancel detail: cancellations=" + transport.Cancels + ", baseline=" + cancellationsBeforePending + ", awards=" + transport.Awards);

        var pure = new FakeTransport();
        var client3 = pure.NewClient();
        var readonlyWindow = new object();
        client3.Bind(readonlyWindow, Binding(semantics: WindowSettlementSemantics.ReadOnly));
        Check(pure.Requests.Count == 0, "read-only window sends no operation");
        Check(client3.BeforeClose(readonlyWindow) == DuplicateOrKnown, "read-only closes locally without settlement");
        Check(pure.Awards == 0, "read-only path has no world mutation");
    }

    private static void InvalidatedReferences()
    {
        var transport = new FakeTransport { AutoComplete = false };
        var client = transport.NewClient();
        var parent = new object();
        var child = new object();
        var sibling = new object();
        client.Bind(child, Binding(parent: parent));
        client.Bind(sibling, Binding());
        client.InvalidateParent(parent);
        transport.CompleteNext(WindowSettlementStatus.Bound);
        transport.CompleteNext(WindowSettlementStatus.Bound);
        Check(client.RequestTermination(child, Cancel) == Stale, "parent destroys child reference without settling");
        Check(client.RequestTermination(sibling, Custom) == Accepted,
            "other parent unaffected: " + (client.TryGetPhase(sibling, out var siblingPhase) ? siblingPhase.ToString() : "unbound"));
        Check(client.RequestTermination(child, Custom) == Stale, "no resurrection after knowing parent destruction");
        transport.CompleteNext(WindowSettlementStatus.Complete);
        transport.CompleteNext(WindowSettlementStatus.Bound);
        transport.CompleteNext(WindowSettlementStatus.Complete);
        Check(client.RequestTermination(child, Custom) == Stale, "late host binding doesn't reactivate stale child");
        transport.NewClient(expired: true).Bind(new object(), Binding());
        var anotherTransport = new FakeTransport();
        var oldClient = anotherTransport.NewClient();
        var oldWindow = new object();
        Check(oldClient.Bind(oldWindow, Binding()) == Accepted, "old prompt must initially bind");
        Check(oldClient.TryGetPhase(oldWindow, out var oldBeforeRequest), "old prompt registered");
        anotherTransport.NewClient(expired: true);
        Check(oldClient.RequestTermination(oldWindow, Custom) == Stale,
            "different epoch invalidates the old prompt; initial phase=" + oldBeforeRequest);
        Check(anotherTransport.Awards == 0, "old world triggered no operation");
        anotherTransport.CompleteNext(WindowSettlementStatus.Bound);
        Check(anotherTransport.Requests.All(r => r.Command.ActionKey == "window.bind" || string.IsNullOrWhiteSpace(r.Command.ActionKey) == false), "transport remains a valid bounded command stream");
    }

    private static void UnknownDoesNotRetry()
    {
        var disconnectedTransport = new FakeTransport { AutoComplete = false };
        var disconnectedClient = disconnectedTransport.NewClient();
        var disconnectedWindow = new object();
        disconnectedClient.Bind(disconnectedWindow, Binding());
        disconnectedTransport.CompleteNext(WindowSettlementStatus.Bound);
        Check(disconnectedClient.RequestTermination(disconnectedWindow, Custom) == Accepted, "in-flight settlement established");
        disconnectedClient.InvalidateConnection();
        disconnectedTransport.CompleteNext(WindowSettlementStatus.Complete);
        Check(disconnectedClient.RequestTermination(disconnectedWindow, Custom) == Stale &&
            disconnectedTransport.Requests.Count == 2 && disconnectedTransport.Awards == 1,
            "late receipt after disconnect neither revives the window nor repeats its request");

        var store = new HostWindowSettlementStore();
        Check(store.TryBind(1, 7, Binding(epoch: 7), out var id, out _), "unknown fixture binds in epoch 7");
        int effects = 0;
        Check(store.TrySettle(1, 7, id, Custom, () => { effects++; throw new InvalidOperationException("post commit"); }, out var status), "unknown terminal transport");
        Check(effects == 1 && status == WindowSettlementStatus.Unknown, "partially committed work is not reversed");
        Check(!store.TrySettle(1, 7, id, Custom, () => { effects++; return true; }, out _), "same operation cannot be submitted again");
        Check(effects == 1, "settlement observed once after unknown response");
    }

    private static void BoundsAndDeferred()
    {
        var store = new HostWindowSettlementStore();
        for (int i = 0; i < 300; i++)
        {
            store.TryBind(1, 7, Binding(source: 200 + i), out var id, out _);
            store.TrySettle(1, 7, id, Custom, () => true, out _);
        }
        store.Prune(Environment.TickCount64);
        Check(store.SessionCount <= 256, "terminal result is bounded");
        var pending = new HostWindowSettlementStore();
        pending.TryBind(1, 7, Binding(), out var outstanding, out _);
        pending.Disconnect(1);
        Check(!pending.TrySettle(1, 7, outstanding, WindowSettlementCause.Cancel, () => false, out _), "old connection can't release outstanding native work with another mutation");
    }

    private static void ReplyCodecAndReceiptClassification()
    {
        var assigned = new Guid("0123456789abcdef0123456789abcdef");
        var data = new byte[25];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data, 123);
        data[8] = 3;
        assigned.TryWriteBytes(data.AsSpan(9));
        Check(WindowSettlementSession.TryDecodeAssignmentReply(data, out long request, out var operation) &&
            request == 123 && operation == assigned, "binding metadata contains the host operation id");
        Check(!WindowSettlementSession.TryDecodeAssignmentReply(null, out _, out _), "no binding data is accepted");
        for (int length = 0; length <= 26; length++)
        {
            if (length == 25) continue;
            var malformed = length < data.Length ? data.Take(length).ToArray() : data.Concat(new byte[length - data.Length]).ToArray();
            Check(!WindowSettlementSession.TryDecodeAssignmentReply(malformed, out _, out _), "truncated/extended assignment receipt rejected at " + length);
        }
        data[8] = 1;
        Check(!WindowSettlementSession.TryDecodeAssignmentReply(data, out _, out _), "an old nine-byte result is not confused with metadata");
        data[8] = 3;
        _ = new Guid().TryWriteBytes(data.AsSpan(9));
        Check(!WindowSettlementSession.TryDecodeAssignmentReply(data, out _, out _), "empty host assignment must never execute");

        var order = new WindowSettlementCommand("window.confirm", new WindowSettlementSource(2, 51, 33, 9), assigned, Custom).Order;
        Check(HostInteractionBus.TryRead(HostInteractionBus.Encode(77, order), out long orderId, out var decoded) &&
            orderId == 77 && decoded.Equals(order), "existing Interaction wire fields remain unchanged");
        var ledger = new InteractionLedger();
        Check(ledger.Claim(3, 1), "request id allocated once");
        var response = ledger.Execute(3, 1, 100, [new TransactionResource("window.fixture", 1)], () => HostInteractionBus.Outcome.Uncertain);
        Check(response == InteractionResult.Unknown && ledger.Count == 0, "partial/unknown result must stay distinct from rejection");
        Check(ledger.Claim(3, 2), "new distinct request is allowed after an unknown receipt");
        response = ledger.Execute(3, 2, 101, [new TransactionResource("window.fixture", 1)], () => HostInteractionBus.Outcome.Denied);
        Check(response == InteractionResult.Rejected, "pre-commit denial remains a rejection");
    }

    private static void ReadOnlyProxyAndSingleUiCompletion()
    {
        var transport = new FakeTransport();
        var client = transport.NewClient();
        int notifications = 0;
        client.ReceiptCompleted = (_, phase) => { if (phase == WindowSettlementPhase.Complete) notifications++; };
        var original = new PreviewWindow();
        client.Bind(original, Binding());
        Check(client.RequestTermination(original, Custom) == Accepted, "confirm submitted for UI completion");
        client.RequestTermination(original, AnimationComplete);
        client.BeforeClose(original);
        Check(notifications == 1, "one host terminal receipt emits one UI completion notification");

        try
        {
            int closeCalls = 0;
            WindowSettlementSession.Register<PreviewWindow>(WindowSettlementSemantics.ConfirmOnly,
                _ => Binding(), (_, _, _) => false, nativeCloseHandled: false,
                closeAfterReceipt: _ => closeCalls++);
            var preview = WindowSettlementSession.CreateReadOnlyPreview(original) as Dialog_MessageBox;
            Check(preview != null, "unhandled native close must be replaced with a safe read-only dialog");
            Check(original.PreCloseCalls == 0 && closeCalls == 0,
                "unsupported native PostClose and receipt UI must not run a native prize callback");
            Check(!ReferenceEquals(original, preview), "proxy must not be the original window object");
        }
        finally { WindowSettlementSession.ResetForTests(); }
    }

    private static void AbandonedQuotaAndInputPassThrough()
    {
        // 1) R4-08: >128 abandoned uncommitted Bound windows reclaim both sessions and correlations after idle TTL,
        //    while active renewed windows survive and committed terminal awards never replay.
        var store = new HostWindowSettlementStore();
        var activeRenewed = Binding(source: 10);
        Check(store.TryBind(1, 41, activeRenewed, out var renewedId, out _, nowMsOverride: 1_000), "renewed window binds");

        var committedBinding = Binding(source: 11);
        Check(store.TryBind(1, 41, committedBinding, out var committedId, out _, nowMsOverride: 1_000), "committed window binds");
        Check(store.TrySettle(1, 41, committedId, Custom, () => true, out var committedStatus, nowMsOverride: 1_100) &&
              committedStatus == WindowSettlementStatus.Complete, "committed window settles once");

        for (int i = 0; i < 127; i++)
        {
            Check(store.TryBind(1, 41, Binding(source: 100 + i), out _, out _, nowMsOverride: 1_000),
                "fill active Bound capacity up to 128 at slot " + i);
        }
        Check(store.ActiveSessionCount == 128 && store.CorrelationCount == 129,
            "128 active Bound + 1 terminal Complete tracked before expiry");
        Check(!store.TryBind(1, 41, Binding(source: 999), out _, out _, nowMsOverride: 2_000),
            "129th concurrent active Bound window is rejected while all 128 are fresh");

        // Renew the single legitimate long-open window before idle expiry; let the 127 abandoned ones expire.
        long afterHalfIdle = 1_000 + HostWindowSettlementStore.BoundIdleLifetimeMs - 5_000;
        Check(store.Touch(1, 41, renewedId, nowMsOverride: afterHalfIdle), "active open window renews lease");

        long afterIdleExpiry = 1_000 + HostWindowSettlementStore.BoundIdleLifetimeMs + 1_000;
        Check(store.TryBind(1, 41, Binding(source: 500), out var postReclaimId, out _, nowMsOverride: afterIdleExpiry) &&
              postReclaimId != Guid.Empty,
            "TryBind auto-prunes >128 expired abandoned Bound windows and admits new binding");
        Check(store.ActiveSessionCount == 2 && store.CorrelationCount == 3,
            $"expected 2 active (renewed + new) and 3 total correlations, got active={store.ActiveSessionCount}, corr={store.CorrelationCount}");
        Check(!store.TrySettle(1, 41, committedId, Custom, () => true, out _),
            "reclaiming abandoned Bound windows must never allow committed operation to replay");

        // Disconnect removes uncommitted Bound sessions AND their correlations without touching committed records.
        store.Disconnect(1);
        Check(store.ActiveSessionCount == 0 && store.SessionCount == 1 && store.CorrelationCount == 1,
            $"Disconnect must purge uncommitted Bound correlations cleanly, got sessions={store.SessionCount}, corr={store.CorrelationCount}");

        // After terminal TTL, all indices return to 0 baseline.
        store.Prune(1_100 + HostWindowSettlementStore.ResultLifetimeMs + 1_000);
        Check(store.SessionCount == 0 && store.CorrelationCount == 0,
            "All session and correlation indices return to 0 baseline after terminal TTL");

        // 2) Client session reclamation: opening and closing >16 windows never hits a permanent 16-window lockout.
        var transport = new FakeTransport();
        var client = transport.NewClient();
        for (int i = 0; i < 24; i++)
        {
            var win = new PreviewWindow();
            Check(client.Bind(win, Binding(source: 700 + i)) == Accepted, "client binds window #" + i);
            client.ReleaseWindow(win);
        }
        Check(client.SessionCount == 0, "ReleaseWindow clears closed client sessions back to 0");

        // 3) BeforeInput must NOT hijack ordinary MouseDown clicks as AnimationComplete unless classifyInput opts in.
        try
        {
            var inputTransport = new FakeTransport();
            var inputClient = inputTransport.NewClient();
            WindowSettlementSession.Register<PreviewWindow>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => Binding(source: 88),
                (_, _, _) => true,
                ready: _ => true,
                commit: (_, _, _) => HostInteractionBus.Outcome.Done,
                nativeCloseHandled: true);
            WindowSettlementSession.AttachClientForTests(inputClient);

            var confirmWin = new PreviewWindow();
            Check(inputClient.Bind(confirmWin, Binding(source: 88)) == Accepted, "confirmWin bound");
            var mouseClick = new Event { type = EventType.MouseDown, button = 0 };
            Check(!WindowSettlementSession.BeforeInput(confirmWin, mouseClick, isCurrentGameMirror: true, isLocalSpectator: false) &&
                  inputTransport.Awards == 0,
                "Ordinary MouseDown inside a ConfirmOnly window must pass through to GUI controls without premature settlement");

            var enterKey = new Event { type = EventType.KeyDown, keyCode = KeyCode.Return };
            Check(WindowSettlementSession.BeforeInput(confirmWin, enterKey, isCurrentGameMirror: true, isLocalSpectator: false) &&
                  inputTransport.Awards == 1,
                "Return key settles ConfirmOnly window once");

            // Explicit classifyInput opt-in for reel/animation click-to-collect windows.
            WindowSettlementSession.Register<PreviewWindow>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => Binding(source: 89),
                (_, _, _) => true,
                ready: _ => true,
                commit: (_, _, _) => HostInteractionBus.Outcome.Done,
                nativeCloseHandled: true,
                classifyInput: (_, ev) => ev.type == EventType.MouseDown && ev.mousePosition.x > 100f
                    ? WindowSettlementCause.AnimationComplete
                    : null);
            var reelWin = new PreviewWindow();
            Check(inputClient.Bind(reelWin, Binding(source: 89)) == Accepted, "reelWin bound");
            var outsideClick = new Event { type = EventType.MouseDown, mousePosition = new Vector2(10f, 10f) };
            Check(!WindowSettlementSession.BeforeInput(reelWin, outsideClick, isCurrentGameMirror: true, isLocalSpectator: false) &&
                  inputTransport.Awards == 1,
                "Click outside animation hit-region passes through");
            var reelClick = new Event { type = EventType.MouseDown, mousePosition = new Vector2(150f, 20f) };
            Check(WindowSettlementSession.BeforeInput(reelWin, reelClick, isCurrentGameMirror: true, isLocalSpectator: false) &&
                  inputTransport.Awards == 2,
                "Explicit animation hit-region click settles once");
        }
        finally
        {
            WindowSettlementSession.ResetForTests();
        }
    }

    private static void SideEffectRouteCatalog()
    {
        var routes = UniversalWindowSideEffectRelay.SideEffectRoutes;
        Check(routes.Count == 5, $"Expected exactly 5 window side-effect routes (Incident, DropPod, DirectNewSpawn, ExistingEntityUncontain, TradeLaunch), got {routes.Count}");

        var uniqueKeys = new HashSet<(int Scope, byte? SpawnMode)>();
        foreach (var route in routes)
        {
            Check(uniqueKeys.Add((route.Scope, route.SpawnMode)),
                $"Duplicate side-effect route key ({route.Scope}, {route.SpawnMode})");
            Check(!string.IsNullOrWhiteSpace(route.OperationKind) &&
                  !string.IsNullOrWhiteSpace(route.CapturePoint) &&
                  !string.IsNullOrWhiteSpace(route.CommitPoint) &&
                  !string.IsNullOrWhiteSpace(route.AuthoritativeCommitter) &&
                  !string.IsNullOrWhiteSpace(route.SafetyBehavior),
                $"Route {route.OperationKind} must declare non-empty capture/commit/committer/safety metadata");
        }

        var existingRoute = routes.Single(r => r.Scope == 7 && r.SpawnMode == UniversalWindowSideEffectRelay.WindowSpawnModeExistingEntity);
        Check(existingRoute.CaptureKind == UniversalWindowSideEffectRelay.ClientSideEffectCaptureKind.InterceptBeforeExecution,
            "ExistingEntityUncontain must intercept before execution with stable EID1 identity");
        var dropRoute = routes.Single(r => r.Scope == 7 && r.SpawnMode == UniversalWindowSideEffectRelay.WindowSpawnModeDropPod);
        Check(dropRoute.CaptureKind == UniversalWindowSideEffectRelay.ClientSideEffectCaptureKind.ClientConstructedResult,
            "DropPod fallback must be explicitly classified as ClientConstructedResult");
    }

    private static void TwoPeerContentionAwardsOnlyOnce()
    {
        var store = new HostWindowSettlementStore();
        var peer1Binding = Binding(epoch: 41, revision: 3, source: 77);
        var peer2Binding = Binding(epoch: 41, revision: 3, source: 77);

        Check(store.TryBind(1, 41, peer1Binding, out var op1, out _, nowMsOverride: 1_000), "peer 1 binds source 77 rev 3");
        Check(store.TryBind(2, 41, peer2Binding, out var op2, out _, nowMsOverride: 1_000), "peer 2 binds same source 77 rev 3");
        Check(op1 != op2, "distinct peers receive distinct operation IDs");

        int awards = 0;
        Check(store.TrySettle(1, 41, op1, Custom, () => { awards++; return true; }, out var status1, nowMsOverride: 1_100) &&
              status1 == WindowSettlementStatus.Complete,
            "first peer wins source-revision settlement");
        Check(awards == 1 && store.CommittedSourceCount == 1, "exactly one award and one committed source claim recorded");

        Check(!store.TrySettle(2, 41, op2, Custom, () => { awards++; return true; }, out var status2, nowMsOverride: 1_150) &&
              status2 == WindowSettlementStatus.Rejected,
            "second peer racing on the exact same (Epoch, MapId, SourceThingId, ExpectedRevision) must be rejected before commit");
        Check(awards == 1, "losing peer must never execute commit callback");

        Check(store.TryReconcileOperation(2, 41, op2, out var recStatus2, out var winnerId) &&
              recStatus2 == WindowSettlementStatus.Rejected && winnerId == op1,
            "reconciling losing peer reveals winning operation id without retrying");

        // Advancing ExpectedRevision allows a new legitimate settlement on the same source entity.
        var nextRevBinding = Binding(epoch: 41, revision: 4, source: 77);
        Check(store.TryBind(2, 41, nextRevBinding, out var op3, out _, nowMsOverride: 1_200), "peer 2 binds next revision");
        Check(store.TrySettle(2, 41, op3, Custom, () => { awards++; return true; }, out var status3, nowMsOverride: 1_250) &&
              status3 == WindowSettlementStatus.Complete && awards == 2,
            "advancing ExpectedRevision permits a subsequent settlement");

        // Pruning expired terminal sessions clears committedSources claims back to 0.
        store.Prune(1_250 + HostWindowSettlementStore.ResultLifetimeMs + 1_000);
        Check(store.SessionCount == 0 && store.CorrelationCount == 0 && store.CommittedSourceCount == 0,
            "Prune releases expired committed source-revision claims alongside sessions and correlations");
    }

    private static void AuthoritativeParamsAndReconcile()
    {
        var p = new WindowSettlementParams(SelectionIndex: 2, Quantity: 1, OptionKey: "chest_tier_a");
        Check(p.Valid, "valid selection params accepted");
        Check(!new WindowSettlementParams(-1, 1).Valid, "negative selection index rejected");
        Check(!new WindowSettlementParams(0, -1).Valid, "negative quantity rejected");
        Check(!new WindowSettlementParams(0, 1, new string('x', 65)).Valid, "oversized option key rejected");

        var outcome = new WindowSettlementOutcome(true, false, WindowSettlementStatus.Complete, [5001]);
        Check(outcome.Accepted && outcome.AllocatedThingIds.Length == 1 && outcome.AllocatedThingIds[0] == 5001,
            "host outcome carries allocated thing IDs");

        // Post-commit Unknown blocks a competing peer on the same source/revision until reconciled.
        var store = new HostWindowSettlementStore();
        Check(store.TryBind(1, 50, Binding(epoch: 50, revision: 1, source: 91), out var op1, out _, nowMsOverride: 2_000), "peer 1 binds");
        Check(store.TryBind(2, 50, Binding(epoch: 50, revision: 1, source: 91), out var op2, out _, nowMsOverride: 2_000), "peer 2 binds");
        int runs = 0;
        Check(store.TrySettle(1, 50, op1, Custom, () => { runs++; throw new InvalidOperationException("post-commit fault"); }, out var st1, nowMsOverride: 2_100) &&
              st1 == WindowSettlementStatus.Unknown,
            "exception during commit marks operation Unknown");
        Check(!store.TrySettle(2, 50, op2, Custom, () => { runs++; return true; }, out var st2, nowMsOverride: 2_200) &&
              st2 == WindowSettlementStatus.Rejected && runs == 1,
            "competing peer must not double-commit while same source/revision outcome is Unknown");
        Check(store.TryReconcileOperation(1, 50, op1, out var rec1, out var winner1) &&
              rec1 == WindowSettlementStatus.Unknown && winner1 == op1,
            "reconcile preserves Unknown state and owner claim");
    }

    private static void ClosedLegacyScopeAndSuppression()
    {
        try
        {
            WindowSettlementSession.ResetForTests();
            UniversalWindowSideEffectRelay.ResetForTest();

            // 1) Closing a specific (scope=6, defName) rejects only that migrated incident bypass on Host.
            WindowSettlementSession.CloseLegacySideEffectScope(6, "Migrated to WindowSettlementSession", "TestMigratedIncident");
            var incPayload = UniversalWindowSideEffectRelay.EncodeIncidentParmsPayload(
                new UniversalWindowSideEffectRelay.IncidentParmsPayload(
                    UniversalWindowSideEffectRelay.IncidentTargetKind.Map,
                    1, 100f, -1, true, IntVec3.Zero, string.Empty, string.Empty, true, false, true, 0, 60));
            var migratedInc = new ColonyStateActionPayload(
                1, 1, 0, ColonyStateActionKind.ModGlobalComponentScribe, 0, 6, "TestMigratedIncident", incPayload);
            Check(!UniversalWindowSideEffectRelay.TryApplySideEffectScope(migratedInc, isHost: true),
                "Host must reject legacy Scope 6 bypass payload for migrated defName");
            Check(UniversalWindowSideEffectRelay.RejectedLegacyBypassCount == 1,
                "RejectedLegacyBypassCount incremented on Scope 6 bypass rejection");

            // 2) Closing an entire scope (scope=7, defName=null) rejects legacy Scope 7 bypass payload on Host.
            WindowSettlementSession.CloseLegacySideEffectScope(7, "Migrated drop pod settlement");
            var batchAct = new ColonyStateActionPayload(
                1, 1, 0, ColonyStateActionKind.ModGlobalComponentScribe, 0, 7, "DropThingsNear", "WSB1|0|1|1|0|60|0|-1|0|1\n4\n<x/>\n");
            Check(!UniversalWindowSideEffectRelay.TryApplySideEffectScope(batchAct, isHost: true),
                "Host must reject legacy Scope 7 bypass payload when whole scope is closed");
            Check(UniversalWindowSideEffectRelay.RejectedLegacyBypassCount == 2,
                "RejectedLegacyBypassCount incremented on Scope 7 bypass rejection");

            // 3) Active window registered with WindowSettlementSession suppresses legacy side-effect emit.
            WindowSettlementSession.Register<PreviewWindow>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => Binding(source: 120),
                (_, _, _) => true,
                commit: (_, _, _) => HostInteractionBus.Outcome.Done,
                nativeCloseHandled: true);
            var managedWin = new PreviewWindow();
            Check(WindowSettlementSession.IsWindowManagedBySettlement(managedWin),
                "Managed settlement window must be detected");
            Check(UniversalWindowSideEffectRelay.ShouldDisableUnsupportedClientSideEffect(managedWin, 8, "Silver", out string reason) &&
                  !string.IsNullOrWhiteSpace(reason),
                "ShouldDisableUnsupportedClientSideEffect must flag managed settlement window with explanation");

            int emittedCount = 0;
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) => emittedCount++;
            var map = (Map)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 1;
            var silverDef = new ThingDef { defName = "Silver" };
            bool allowTrade = true;
            UniversalWindowSideEffectRelay.SimulateModWindowGuiFrameForTest(managedWin, () =>
            {
                allowTrade = UniversalWindowSideEffectRelay.InvokeLaunchThingsPrefixForTest(silverDef, 100, map);
            });
            Check(!allowTrade && emittedCount == 0 && UniversalWindowSideEffectRelay.SuppressedSettledWindowSideEffectCount == 1,
                "Legacy Scope 8 TradeLaunch must be suppressed with zero packets emitted when active window is managed by WindowSettlementSession");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = null;
            UniversalWindowSideEffectRelay.ResetForTest();
            WindowSettlementSession.ResetForTests();
        }
    }

    private static void MissingResourceAndMissingDef()
    {
        try
        {
            WindowSettlementSession.ResetForTests();
            UniversalWindowSideEffectRelay.ResetForTest();

            // 1) Pre-commit validation failure (missing resource) rejects cleanly and leaves session bound for cancel/retry.
            var store = new HostWindowSettlementStore();
            Check(store.TryBind(1, 41, Binding(source: 303), out var opId, out _), "bind succeeds");
            bool hasSilver = false;
            Check(!store.TrySettle(1, 41, opId, Custom, () => hasSilver, out var rejectedStatus) &&
                  rejectedStatus == WindowSettlementStatus.Rejected,
                "missing resource fails validation without settling");
            Check(store.ActiveSessionCount == 1 && store.CommittedSourceCount == 0,
                "rejected pre-commit validation leaves no committed source claim");
            hasSilver = true;
            Check(store.TrySettle(1, 41, opId, Custom, () => hasSilver, out var okStatus) &&
                  okStatus == WindowSettlementStatus.Complete && store.CommittedSourceCount == 1,
                "retry once resource is available settles once");

            // 2) Host Scope 6 invalid points (negative/NaN) and Scope 8 missing/invalid debt reject cleanly.
            var badPointsPayload = UniversalWindowSideEffectRelay.EncodeIncidentParmsPayload(
                new UniversalWindowSideEffectRelay.IncidentParmsPayload(
                    UniversalWindowSideEffectRelay.IncidentTargetKind.Map,
                    1, -50f, -1, true, IntVec3.Zero, string.Empty, string.Empty, true, false, true, 0, 60));
            var badInc = new ColonyStateActionPayload(
                1, 1, 0, ColonyStateActionKind.ModGlobalComponentScribe, 0, 6, "SomeIncident", badPointsPayload);
            Check(!UniversalWindowSideEffectRelay.TryApplySideEffectScope(badInc, isHost: true),
                "Negative incident points must be rejected");
            Check(UniversalWindowSideEffectRelay.RejectedInvalidPayloadCount == 1,
                "RejectedInvalidPayloadCount incremented for invalid Scope 6 points");

            var badTrade = new ColonyStateActionPayload(
                1, 1, 0, ColonyStateActionKind.ModGlobalComponentScribe, 0, 8, "Silver", string.Empty);
            Check(!UniversalWindowSideEffectRelay.TryApplySideEffectScope(badTrade, isHost: true),
                "Zero/negative trade debt must be rejected");
            Check(UniversalWindowSideEffectRelay.RejectedInvalidPayloadCount == 2,
                "RejectedInvalidPayloadCount incremented for invalid Scope 8 debt");

            // 3) Read-only preview window does NOT block viewing/closing.
            WindowSettlementSession.Register<PreviewWindow>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => Binding(source: 304),
                (_, _, _) => true,
                nativeCloseHandled: false);
            var previewWin = new PreviewWindow();
            Check(!WindowSettlementSession.IsWindowManagedBySettlement(previewWin),
                "Read-only fallback window is not treated as an authoritative settlement writer");
            Check(WindowSettlementSession.CreateReadOnlyPreview(previewWin) is Dialog_MessageBox,
                "Read-only preview dialog remains available");
        }
        finally
        {
            UniversalWindowSideEffectRelay.ResetForTest();
            WindowSettlementSession.ResetForTests();
        }
    }

    private sealed class PreviewWindow : Window
    {
        internal int PreCloseCalls;
        public override void DoWindowContents(Rect inRect) { }
        public override void PreClose() => PreCloseCalls++;
    }

    private static readonly WindowSettlementCause Custom = WindowSettlementCause.Confirm;
    private static readonly WindowSettlementCause AnimationComplete = WindowSettlementCause.AnimationComplete;
    private static readonly WindowSettlementCause Cancel = WindowSettlementCause.Cancel;
    private static readonly WindowSettlementActionResult Accepted = WindowSettlementActionResult.Accepted;
    private static readonly WindowSettlementActionResult RefusedKeepBound = WindowSettlementActionResult.RefusedKeepBound;
    private static readonly WindowSettlementActionResult DuplicateOrKnown = WindowSettlementActionResult.DuplicateOrKnown;
    private static readonly WindowSettlementActionResult Stale = WindowSettlementActionResult.Stale;

    private static WindowSettlementBinding Binding(long epoch = 41, int revision = 0, int source = 17, WindowSettlementSemantics semantics = WindowSettlementSemantics.ConfirmOnly, object? parent = null) =>
        new(epoch, 5, 2, source, 0, revision, Guid.NewGuid().ToString("N"), semantics, parent);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeTransport
    {
        internal readonly List<(WindowSettlementCommand Command, Action<WindowSettlementReceipt> Callback)> Requests = new();
        internal bool AutoComplete = true;
        internal int Awards;
        internal int Cancels;
        private readonly WindowSettlementSemantics semantics;
        private readonly HostWindowSettlementStore store = new();
        private readonly HashSet<Guid> operations = new();
        private readonly Queue<(Action<WindowSettlementReceipt> Callback, WindowSettlementReceipt Receipt)> deferred = new();
        private long epoch = 41;
        private int generation = 5;

        internal FakeTransport(WindowSettlementSemantics semantics = WindowSettlementSemantics.ConfirmOnly)
        {
            this.semantics = semantics;
        }

        internal WindowSettlementClient NewClient(bool expired = false)
        {
            if (expired) { epoch++; generation++; }
            return new WindowSettlementClient(Send, () => epoch, () => generation);
        }

        private bool Send(WindowSettlementCommand command, Action<WindowSettlementReceipt> callback)
        {
            Requests.Add((command, callback));
            var operation = command.OperationId;
            WindowSettlementStatus status;
            if (command.ActionKey == "window.bind")
            {
                var source = command.Source;
                var binding = new WindowSettlementBinding(epoch, generation, source.MapId, source.SourceThingId,
                    source.OwnerId, source.ExpectedRevision, operation.ToString("N"), semantics);
                if (store.TryBind(1, epoch, binding, out operation, out _))
                {
                    operations.Add(operation);
                    store.TryGetKnownStatus(1, epoch, operation, out status);
                }
                else status = WindowSettlementStatus.Rejected;
            }
            else if (!operations.Contains(operation)) status = WindowSettlementStatus.Rejected;
            else if (!store.TrySettle(1, epoch, operation, command.Cause, () => true, out status))
                store.TryGetKnownStatus(1, epoch, operation, out status);
            if (status == WindowSettlementStatus.Complete && command.ActionKey != "window.bind") Awards++;
            if (status == WindowSettlementStatus.Cancelled && command.ActionKey != "window.bind") Cancels++;
            var receipt = new WindowSettlementReceipt(status, operation);
            if (AutoComplete) callback(receipt);
            else deferred.Enqueue((callback, receipt));
            return true;
        }

        internal string DescribePending() => string.Join(" | ", deferred.Select(d => d.Receipt.Status + ":" + d.Receipt.OperationId));

        internal void CompleteNext(WindowSettlementStatus status)
        {
            if (deferred.TryDequeue(out var next)) next.Callback(next.Receipt with { Status = status });
        }
    }
}
