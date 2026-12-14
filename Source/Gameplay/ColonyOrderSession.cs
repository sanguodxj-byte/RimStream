namespace RimStream.Gameplay;

public abstract record ColonyOrder(int MapId, int X, int Z)
{
    public sealed record MovePawn(int MapId, int X, int Z, int PawnId, bool Queue = false) : ColonyOrder(MapId, X, Z);
    public sealed record PlaceWall(int MapId, int X, int Z, string StuffDefName) : ColonyOrder(MapId, X, Z);
    public sealed record CancelWall(int MapId, int X, int Z, int BlueprintId) : ColonyOrder(MapId, X, Z);
}

public enum OrderStatus
{
    None, Applied, NoChange, InvalidOrder, WrongMap, TargetGone, NotAllowed, Unavailable, OutcomeUnknown
}

public enum ReceiptDisposition
{
    None, Recorded, Replayed, Closed, WrongEpoch, WrongThread, OutOfSequence, Conflict, Expired, Busy, AwaitingAck
}

public readonly record struct OrderEffect(OrderStatus Status, int ThingId = -1, int X = -1, int Z = -1);
public readonly record struct OrderReceipt(long SessionEpoch, long Sequence, ReceiptDisposition Disposition, OrderEffect Effect);

public sealed class ColonyOrderSession
{
    internal const int MaxPendingReceipts = 64;

    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly int? mapId;
    private readonly long hostEpoch;
    private readonly Action<Exception> onError;
    private readonly Dictionary<long, (ColonyOrder? Order, OrderEffect Effect)> pending = new();
    private Func<bool>? bindingIsLive;
    private Func<ColonyOrder, OrderEffect>? apply;
    private long lastSequence;
    private long confirmedThrough;
    private bool executing;

    internal ColonyOrderSession(long hostEpoch, int? mapId, Func<bool> bindingIsLive,
        Func<ColonyOrder, OrderEffect> apply, Action<Exception> onError)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hostEpoch);
        if (mapId.HasValue) ArgumentOutOfRangeException.ThrowIfNegative(mapId.Value);
        this.hostEpoch = hostEpoch;
        this.mapId = mapId;
        this.bindingIsLive = bindingIsLive ?? throw new ArgumentNullException(nameof(bindingIsLive));
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
        this.onError = onError ?? throw new ArgumentNullException(nameof(onError));
    }

    public OrderReceipt Submit(long epoch, long sequence, ColonyOrder? order)
    {
        OrderReceipt Reply(ReceiptDisposition disposition, OrderEffect? effect = null) =>
            new(epoch, sequence, disposition, effect ?? new OrderEffect(OrderStatus.None));

        void ReportFailure(Exception error)
        {
            // Diagnostics must not lose a terminal receipt.
            try { onError(error); } catch (Exception) { }
        }

        if (Environment.CurrentManagedThreadId != ownerThread) return Reply(ReceiptDisposition.WrongThread);
        if (epoch != hostEpoch) return Reply(ReceiptDisposition.WrongEpoch);
        if (apply == null) return Reply(ReceiptDisposition.Closed);
        if (executing) return Reply(ReceiptDisposition.Busy);
        executing = true;
        try
        {
            bool live;
            try
            {
                live = bindingIsLive!();
            }
            catch (Exception ex)
            {
                Close();
                ReportFailure(ex);
                return Reply(ReceiptDisposition.Closed);
            }
            if (!live || apply == null)
            {
                Close();
                return Reply(ReceiptDisposition.Closed);
            }
            if (sequence <= 0) return Reply(ReceiptDisposition.OutOfSequence);
            if (sequence <= confirmedThrough) return Reply(ReceiptDisposition.Expired);
            if (pending.TryGetValue(sequence, out var previous))
            {
                return Equals(order, previous.Order)
                    ? Reply(ReceiptDisposition.Replayed, previous.Effect)
                    : Reply(ReceiptDisposition.Conflict);
            }
            if (sequence - 1 != lastSequence) return Reply(ReceiptDisposition.OutOfSequence);
            if (pending.Count >= MaxPendingReceipts) return Reply(ReceiptDisposition.AwaitingAck);

            var effect = new OrderEffect(OrderStatus.OutcomeUnknown);
            // A handler may throw after changing the world; never execute that sequence twice.
            pending.Add(sequence, (order, effect));
            lastSequence = sequence;
            try
            {
                effect = order switch
                {
                    null => new(OrderStatus.InvalidOrder),
                    _ when mapId.HasValue && order.MapId != mapId.Value => new(OrderStatus.WrongMap),
                    _ when order.X < 0 || order.Z < 0 => new(OrderStatus.InvalidOrder),
                    ColonyOrder.MovePawn { PawnId: >= 0 } => apply(order),
                    ColonyOrder.PlaceWall wall when !string.IsNullOrWhiteSpace(wall.StuffDefName) => apply(order),
                    ColonyOrder.CancelWall { BlueprintId: >= 0 } => apply(order),
                    _ => new(OrderStatus.InvalidOrder)
                };
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
            if (apply == null) return Reply(ReceiptDisposition.Closed);
            pending[sequence] = (order, effect);
            return Reply(ReceiptDisposition.Recorded, effect);
        }
        finally
        {
            executing = false;
        }
    }

    public bool Acknowledge(long epoch, long throughSequence)
    {
        if (Environment.CurrentManagedThreadId != ownerThread || epoch != hostEpoch || apply == null || executing ||
            throughSequence < 0 || throughSequence > lastSequence) return false;
        while (confirmedThrough < throughSequence) pending.Remove(++confirmedThrough);
        return true;
    }

    public void Close()
    {
        if (Environment.CurrentManagedThreadId != ownerThread) throw new InvalidOperationException(nameof(ownerThread));
        apply = null;
        bindingIsLive = null;
        pending.Clear();
    }
}
