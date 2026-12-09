using RimStream.Gameplay;

internal static class SessionChecks
{
    public static async Task Run(Action<bool, string> expect)
    {
        long epoch = 104;
        var calls = 0;
        var errors = 0;
        var authorized = true;
        var wall = new ColonyOrder.PlaceWall(0, 4, 9, "WoodLog");
        var move = new ColonyOrder.MovePawn(0, 8, 6, 0);
        var cancel = new ColonyOrder.CancelWall(0, 4, 9, 33);
        OrderEffect Apply(ColonyOrder order) => new(OrderStatus.Applied, ++calls, order.X, order.Z);
        var a = new ColonyOrderSession(epoch, 0, () => authorized, Apply, _ => errors++);
        var b = new ColonyOrderSession(epoch + 1, 0, () => true, Apply, _ => errors++);

        expect(a.Submit(epoch + 1, 1, wall).Disposition == ReceiptDisposition.WrongEpoch, "foreign host epoch rejected");
        expect(a.Submit(epoch, 0, wall).Disposition == ReceiptDisposition.OutOfSequence, "zero sequence rejected");
        expect(a.Submit(epoch, 2, move).Disposition == ReceiptDisposition.OutOfSequence && calls == 0,
            "gap does not advance the sequence or run a later action");
        var first = a.Submit(epoch, 1, wall);
        expect(first.Disposition == ReceiptDisposition.Recorded && calls == 1, "first action admitted after gap");
        expect(a.Submit(epoch, 1, wall with { StuffDefName = "Steel" }).Disposition == ReceiptDisposition.Conflict && calls == 1,
            "a changed material cannot reuse a sequence");
        expect(b.Submit(epoch + 1, 1, move).Disposition == ReceiptDisposition.Recorded && calls == 2,
            "two players use the same sequence independently");
        expect(a.Submit(epoch, 2, move).Effect.Status == OrderStatus.Applied && calls == 3,
            "entity and map ID zero are valid");
        expect(a.Submit(epoch, 1, wall with { }).Effect == first.Effect && calls == 3,
            "lost older receipt recoverable after a later action");
        expect(!a.Acknowledge(epoch + 1, 2) && !a.Acknowledge(epoch, 3), "foreign and future acknowledgements ignored");
        expect(a.Acknowledge(epoch, 1) && a.Acknowledge(epoch, 1) && a.Acknowledge(epoch, 0),
            "cumulative acknowledgements tolerate repeated and delayed delivery");
        expect(a.Submit(epoch, 1, wall).Disposition == ReceiptDisposition.Expired && calls == 3,
            "retired actions never execute again");
        expect(a.Submit(epoch, 2, move).Disposition == ReceiptDisposition.Replayed && calls == 3,
            "retiring an older result keeps newer results");
        expect(a.Submit(epoch, 3, cancel with { MapId = 1 }).Effect.Status == OrderStatus.WrongMap,
            "foreign map rejected before world access");
        expect(a.Submit(epoch, 4, cancel with { BlueprintId = -1 }).Effect.Status == OrderStatus.InvalidOrder,
            "invalid blueprint identity rejected");
        expect(a.Submit(epoch, 5, wall with { StuffDefName = " " }).Effect.Status == OrderStatus.InvalidOrder &&
               a.Submit(epoch, 6, move with { X = -1 }).Effect.Status == OrderStatus.InvalidOrder &&
               a.Submit(epoch, 7, null).Effect.Status == OrderStatus.InvalidOrder && calls == 3,
            "malformed orders never reach the world handler");

        authorized = false;
        expect(a.Submit(epoch, 2, move).Disposition == ReceiptDisposition.Closed, "revocation also fences cached results");
        authorized = true;
        expect(a.Submit(epoch, 8, wall).Disposition == ReceiptDisposition.Closed && calls == 3,
            "restoring a boolean cannot reopen an expired binding");
        expect(b.Submit(epoch + 1, 2, cancel).Effect.Status == OrderStatus.Applied && calls == 4,
            "revoking one player does not stop another");
        b.Close();
        expect(b.Submit(epoch + 1, 3, move).Disposition == ReceiptDisposition.Closed, "explicit close fences late input");

        var attempts = 0;
        var faults = new ColonyOrderSession(epoch, 0, () => true, _ =>
        {
            attempts++;
            throw new InvalidOperationException();
        }, _ => errors++);
        var uncertain = faults.Submit(epoch, 1, wall);
        var recovered = faults.Submit(epoch, 1, wall);
        expect(uncertain.Effect.Status == OrderStatus.OutcomeUnknown && recovered.Disposition == ReceiptDisposition.Replayed &&
               recovered.Effect == uncertain.Effect && attempts == 1 && errors == 1,
            "a handler fault after entering the world is not called a rejection or retried");

        var denied = new ColonyOrderSession(epoch, 0, () => true, _ =>
        {
            attempts++;
            return new OrderEffect(OrderStatus.TargetGone);
        }, _ => errors++);
        var gone = denied.Submit(epoch, 1, cancel);
        expect(gone.Effect.Status == OrderStatus.TargetGone && denied.Submit(epoch, 1, cancel).Effect == gone.Effect &&
               attempts == 2, "a rejected cancellation keeps its result when the tile changes");

        var dispatches = 0;
        var bounded = new ColonyOrderSession(epoch, 0, () => true, _ => new OrderEffect(OrderStatus.Applied, ++dispatches), _ => { });
        long seq = 1;
        for (; seq <= ColonyOrderSession.MaxPendingReceipts; seq++)
            if (bounded.Submit(epoch, seq, move).Disposition != ReceiptDisposition.Recorded) throw new InvalidOperationException();
        expect(bounded.Submit(epoch, seq, move).Disposition == ReceiptDisposition.AwaitingAck &&
               dispatches == seq - 1, "no unacknowledged outcome is discarded under pressure");
        expect(bounded.Submit(epoch, 1, move).Disposition == ReceiptDisposition.Replayed, "oldest retained result is still recoverable");
        expect(bounded.Acknowledge(epoch, 1) && bounded.Submit(epoch, seq, move).Disposition == ReceiptDisposition.Recorded &&
               dispatches == seq, "retry after acknowledging space runs the waiting order exactly once");

        ColonyOrderSession? reentrant = null;
        var nested = ReceiptDisposition.None;
        reentrant = new ColonyOrderSession(epoch, 0, () => true, _ =>
        {
            nested = reentrant!.Submit(epoch, 2, move).Disposition;
            return new OrderEffect(OrderStatus.Applied, 0);
        }, _ => { });
        expect(reentrant.Submit(epoch, 1, move).Effect.Status == OrderStatus.Applied && nested == ReceiptDisposition.Busy,
            "callbacks cannot execute a second action inside the first");

        var threadCalls = 0;
        var threadBound = new ColonyOrderSession(epoch, 0, () => true, _ => new OrderEffect(OrderStatus.Applied, ++threadCalls), _ => { });
        var foreign = await Task.Run(() => threadBound.Submit(epoch, 1, move));
        expect(foreign.Disposition == ReceiptDisposition.WrongThread && threadCalls == 0,
            "transport worker cannot invoke a game mutation");
    }
}
