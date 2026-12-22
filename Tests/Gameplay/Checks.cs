using RimCoop.Gameplay;

internal static class Checks
{
    private static int passed;

    private static void Expect(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++passed}: {name}");
    }

    public static async Task Main()
    {
        var executions = 0;
        var reported = 0;
        var unavailable = new ColonyOrderSession(14, 0,
            () => throw new InvalidOperationException(), _ => new(OrderStatus.Applied, ++executions),
            _ => { reported++; });
        var denied = unavailable.Submit(14, 1, new ColonyOrder.MovePawn(0, 1, 1, 0));
        Expect(denied.Disposition == ReceiptDisposition.Closed && denied.Effect.ThingId == -1 &&
            executions == 0 && reported == 1 && !unavailable.Acknowledge(14, 0),
            "an unavailable authorization check closes the session without a world action or entity");

        var probes = 0;
        var mutations = 0;
        var nested = ReceiptDisposition.None;
        var move = new ColonyOrder.MovePawn(0, 3, 3, 0);
        ColonyOrderSession? guarded = null;
        guarded = new ColonyOrderSession(14, 0, () =>
        {
            if (++probes == 1) nested = guarded!.Submit(14, 1, move).Disposition;
            return true;
        }, _ => new(OrderStatus.Applied, ++mutations), _ => { });
        Expect(guarded.Submit(14, 1, move).Effect.Status == OrderStatus.Applied &&
            nested == ReceiptDisposition.Busy && mutations == 1,
            "authorization callbacks cannot recursively submit an order");
        ColonyOrderSession? closing = null;
        closing = new ColonyOrderSession(14, 0, () => true, _ =>
        {
            closing!.Close();
            return new(OrderStatus.Applied, ++mutations);
        }, _ => { });
        Expect(closing.Submit(14, 1, move).Disposition == ReceiptDisposition.Closed &&
            closing.Submit(14, 1, move).Disposition == ReceiptDisposition.Closed && mutations == 2,
            "closing inside an action neither revives a receipt nor retries the mutation");

        var builds = 0;
        var session = new ColonyOrderSession(14, 0, () => true, order =>
            new OrderEffect(OrderStatus.Applied, ++builds, order.X, order.Z), _ => { });
        var wall = new ColonyOrder.PlaceWall(0, 9, 12, "WoodLog");
        var first = session.Submit(14, 1, wall);
        var retry = session.Submit(14, 1, wall with { });
        Expect(first.Disposition == ReceiptDisposition.Recorded && first.Effect.Status == OrderStatus.Applied,
            "new wall produces a terminal result");
        Expect(builds == 1 && retry.Disposition == ReceiptDisposition.Replayed && retry.Effect == first.Effect,
            "retry returns the original blueprint ID without placing another wall");
        await SessionChecks.Run(Expect);
        MultiColonyAutonomyChecks.Run(Expect);
        Console.WriteLine($"{passed} checks passed");
    }
}
