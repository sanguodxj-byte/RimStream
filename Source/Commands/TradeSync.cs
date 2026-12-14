using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimStream.Commands;

public static partial class ColonyStateSync
{
    private sealed record PendingTrade(int Sequence, TradeDeal Deal, Window? Window);
    private readonly record struct PendingRemoteTradeJob(int PeerId, int JobLoadId, string JobDefName, long CreatedAtMs);
    private static PendingTrade? _pendingTrade;
    // TCP orders requests. Only the highest sequence on this connection can be retried.
    private static readonly Dictionary<int, TradeResultPayload> TradeReceipts = new();
    private static readonly Dictionary<int, PendingRemoteTradeJob> PendingRemoteTradeJobsByPawnId = new();
    private static int _activeRemoteOrderPeerId;

    internal readonly struct RemoteTradeOrderScope : IDisposable
    {
        private readonly int _prevPeerId;
        public RemoteTradeOrderScope(int peerId)
        {
            _prevPeerId = _activeRemoteOrderPeerId;
            _activeRemoteOrderPeerId = peerId;
        }
        public void Dispose() => _activeRemoteOrderPeerId = _prevPeerId;
    }

    internal static RemoteTradeOrderScope EnterRemoteTradeOrderScope(int peerId) => new(peerId);

    internal static void ForgetPeerTrades(int id)
    {
        TradeReceipts.Remove(id);
        if (PendingRemoteTradeJobsByPawnId.Count > 0)
        {
            var toRemove = new List<int>();
            foreach (var kv in PendingRemoteTradeJobsByPawnId)
            {
                if (kv.Value.PeerId == id)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                PendingRemoteTradeJobsByPawnId.Remove(toRemove[i]);
        }
    }

    internal static void ResetTradeSession()
    {
        TradeReceipts.Clear();
        PendingRemoteTradeJobsByPawnId.Clear();
        if (_pendingTrade == null) return;
        _pendingTrade = null;
        TradeFeedback("RimStream_TradeUnknown");
    }

    public static void ClearTrackedRemoteTradeJobs() => PendingRemoteTradeJobsByPawnId.Clear();

    public static bool IsTradeSessionWindow(Window? win)
    {
        if (win == null) return false;
        if (win is Dialog_Trade) return true;
        string typeName = win.GetType().FullName ?? win.GetType().Name;
        return typeName.Contains("DynamicTrade", StringComparison.OrdinalIgnoreCase) ||
               typeName.Contains("Dialog_Trade", StringComparison.OrdinalIgnoreCase) ||
               win.GetType().Name.Contains("TradeWindow", StringComparison.OrdinalIgnoreCase);
    }

    public static Window? FindActiveTradeWindow()
    {
        var windows = Find.WindowStack?.Windows;
        if (windows != null)
        {
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                if (IsTradeSessionWindow(windows[i]))
                    return windows[i];
            }
        }
        return Find.WindowStack?.WindowOfType<Dialog_Trade>();
    }

    public static void TrackRemoteOrderedTradeJob(Pawn? pawn, int jobLoadId, int peerId, string? jobDefName = null)
    {
        if (pawn == null || peerId <= 0 || (jobLoadId < 0 && string.IsNullOrEmpty(jobDefName))) return;
        string resolvedDef = jobDefName ?? pawn.CurJob?.def?.defName ?? string.Empty;
        PendingRemoteTradeJobsByPawnId[pawn.thingIDNumber] =
            new PendingRemoteTradeJob(peerId, jobLoadId, resolvedDef, Environment.TickCount64);
    }

    internal static bool TryConsumeRemoteTradeInitiator(
        Pawn? negotiator,
        out int peerId,
        bool skipConnectivityCheckForTest = false)
    {
        peerId = 0;
        if (negotiator == null)
            return false;

        if (!PendingRemoteTradeJobsByPawnId.TryGetValue(negotiator.thingIDNumber, out var entry))
        {
            if (_activeRemoteOrderPeerId > 0 &&
                (skipConnectivityCheckForTest ||
                 (MirrorWorldBootstrap.CanControl(_activeRemoteOrderPeerId) &&
                  PeerPermissionManager.Shared.CanControl(_activeRemoteOrderPeerId))))
            {
                peerId = _activeRemoteOrderPeerId;
                return true;
            }
            return false;
        }

        PendingRemoteTradeJobsByPawnId.Remove(negotiator.thingIDNumber);
        if (Environment.TickCount64 - entry.CreatedAtMs > 300_000L)
            return false;
        if (negotiator.CurJob != null)
        {
            bool idMatches = entry.JobLoadId >= 0 && negotiator.CurJob.loadID == entry.JobLoadId;
            bool defMatches = !string.IsNullOrEmpty(entry.JobDefName) &&
                              string.Equals(negotiator.CurJob.def?.defName, entry.JobDefName, StringComparison.Ordinal);
            if (!idMatches && !defMatches)
                return false;
        }
        if (!skipConnectivityCheckForTest &&
            (!MirrorWorldBootstrap.CanControl(entry.PeerId) || !PeerPermissionManager.Shared.CanControl(entry.PeerId)))
        {
            return false;
        }

        peerId = entry.PeerId;
        return true;
    }

    internal static bool TryEncodeTraderTarget(ITrader? trader, out TradeTraderKind kind, out int traderId, out int mapId)
    {
        kind = default;
        traderId = -1;
        mapId = -1;
        if (trader is Pawn traderPawn)
        {
            kind = TradeTraderKind.Pawn;
            traderId = traderPawn.thingIDNumber;
            mapId = traderPawn.MapHeld?.uniqueID ?? -1;
            return traderId >= 0;
        }
        if (trader is PassingShip ship)
        {
            kind = TradeTraderKind.PassingShip;
            traderId = GetPassingShipLoadId(ship);
            mapId = ship.Map?.uniqueID ?? -1;
            return traderId >= 0;
        }
        if (trader is Settlement settlement)
        {
            kind = TradeTraderKind.Settlement;
            traderId = settlement.ID;
            mapId = -1;
            return traderId >= 0;
        }
        return false;
    }

    internal static bool WindowStack_Add_RemoteDialogTrade_Prefix(Window __0)
    {
        if (!IsTradeSessionWindow(__0)) return true;
        if (!RimStreamSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || RimStreamSession.HostEpoch <= 0)
            return true;

        var negotiator = TradeSession.playerNegotiator;
        var trader = TradeSession.trader;
        bool giftMode = TradeSession.giftMode;
        if (negotiator == null || trader == null || !TryConsumeRemoteTradeInitiator(negotiator, out int peerId))
            return true;

        if (!TryEncodeTraderTarget(trader, out var traderKind, out int traderId, out int traderMapId))
            return true;

        int mapId = traderMapId >= 0 ? traderMapId : (negotiator.MapHeld?.uniqueID ?? -1);
        TradeSession.Close();

        if (Current.Game?.tickManager != null && !Current.Game.tickManager.Paused)
            Current.Game.tickManager.CurTimeSpeed = TimeSpeed.Paused;
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

        int packedFlags = ((int)traderKind & 0xFF) | (giftMode ? 0x100 : 0);
        var openMsg = new ColonyStateActionPayload(
            RimStreamSession.HostEpoch,
            mapId,
            0,
            ColonyStateActionKind.OpenRemoteDialogTrade,
            negotiator.thingIDNumber,
            packedFlags,
            traderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.Empty);
        RimStreamSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(openMsg));
        return false;
    }

    private static void TradeFeedback(string key)
    {
        if (Current.ProgramState == ProgramState.Playing && Find.WindowStack != null)
            Messages.Message(key.Translate(), key switch
            {
                "RimStream_TradeCompleted" => MessageTypeDefOf.PositiveEvent,
                "RimStream_TradeWaiting" => MessageTypeDefOf.NeutralEvent,
                _ => MessageTypeDefOf.RejectInput
            }, historical: false);
    }

    // Gifts invert the positive direction. Never substitute a similar row when
    // the player's chosen stack, quality group or transfer direction has changed.
    private static Thing? SourceThing(Tradeable row, int count) =>
        (count > 0) == (row.PositiveCountDirection == TransferablePositiveCountDirection.Source)
            ? row.FirstThingTrader : row.FirstThingColony;

    internal static bool TryCollectTradeItems(IReadOnlyList<Tradeable> rows, out List<TradeItemDelta> items)
    {
        items = new List<TradeItemDelta>();
        foreach (var row in rows)
        {
            if (row == null || row.CountToTransfer == 0 || (row.IsCurrency && !TradeSession.giftMode)) continue;
            var thing = SourceThing(row, row.CountToTransfer);
            string? def = row.ThingDef?.defName;
            if (items.Count >= ColonyStateProtocol.MaxTradeItems || thing == null || thing.thingIDNumber < 0 ||
                string.IsNullOrEmpty(def) || System.Text.Encoding.UTF8.GetByteCount(def) > ColonyStateProtocol.MaxDefNameBytes)
                return false;
            items.Add(new TradeItemDelta(thing.thingIDNumber, def, row.CountToTransfer));
        }
        return items.Count != 0;
    }

    internal static bool TryPrepareTrade(IReadOnlyList<Tradeable> rows, IReadOnlyList<TradeItemDelta> items)
    {
        if (items.Count is 0 or > ColonyStateProtocol.MaxTradeItems) return false;
        var changes = new Dictionary<Tradeable, int>(ReferenceEqualityComparer.Instance);
        foreach (var item in items)
        {
            if (item.ThingId < 0 || item.CountToTransfer == 0 || string.IsNullOrEmpty(item.DefName)) return false;
            Tradeable? match = null;
            foreach (var row in rows)
            {
                if (SourceThing(row, item.CountToTransfer)?.thingIDNumber != item.ThingId ||
                    row.ThingDef?.defName != item.DefName) continue;
                if (match != null) return false;
                match = row;
            }
            if (match == null || !match.Interactive || (!TradeSession.giftMode && match.IsCurrency) ||
                item.CountToTransfer < match.GetMinimumToTransfer() || item.CountToTransfer > match.GetMaximumToTransfer() ||
                !match.CanAdjustTo(item.CountToTransfer).Accepted || !changes.TryAdd(match, item.CountToTransfer))
                return false;
        }
        foreach (var change in changes) change.Key.AdjustTo(change.Value);
        return changes.All(pair => pair.Key.CountToTransfer == pair.Value);
    }

    internal static TradeResultPayload SettleOnce(int peerId, TradeExecutePayload req, Func<TradeOutcome> execute)
    {
        if (TradeReceipts.TryGetValue(peerId, out var last) && last.HostEpoch == req.HostEpoch &&
            last.Sequence >= req.Sequence)
            return last.Sequence == req.Sequence ? last : new(req.HostEpoch, req.Sequence, TradeOutcome.Rejected);
        // Reserve before invoking game code. An exception after a transfer must never replay it.
        var result = new TradeResultPayload(req.HostEpoch, req.Sequence, TradeOutcome.Unknown);
        TradeReceipts[peerId] = result;
        try { result = result with { Outcome = execute() }; }
        catch (Exception ex) { Log.Warning($"[RimStream.Trade] Failed to settle trade: {ex}"); }
        return TradeReceipts[peerId] = result;
    }

    public static void HandleTradeExecuteOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!ColonyStateProtocol.TryDecodeTradeExecute(payload, out var req) || req == null ||
            req.HostEpoch != RimStreamSession.HostEpoch) return;
        var result = SettleOnce(peerId, req, () =>
        {
            if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing ||
                !MirrorWorldBootstrap.CanControl(peerId) || !PeerPermissionManager.Shared.CanControl(peerId) ||
                TradeSession.Active || FindActiveTradeWindow() != null)
                return TradeOutcome.Rejected;
            var trader = ResolveTrader(req.MapId, req.TraderKind, req.TraderId);
            var pawn = FindPawn(req.MapId, req.NegotiatorPawnId);
            if (trader == null || !trader.CanTradeNow || pawn == null || pawn.Dead || !CanPlayerOrderPawn(pawn) ||
                (req.MapId >= 0 && pawn.MapHeld?.uniqueID != req.MapId))
                return TradeOutcome.Rejected;
            return ExecuteIsolatedTrade(trader, pawn, req);
        });
        if (!RimStreamSession.TrySendToPeer(peerId, PacketType.TradeResult, ColonyStateProtocol.EncodeTradeResult(result)))
            RimStreamSession.HostServer?.DisconnectPeer(peerId);
        if (result.Outcome != TradeOutcome.Rejected) MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    internal readonly struct TradeSessionScope : IDisposable
    {
        private readonly (ITrader Trader, Pawn Pawn, TradeDeal Deal, bool Gift) _previous;
        public TradeSessionScope() =>
            _previous = (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode);
        public void Dispose() =>
            (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode) = _previous;
    }

    private static TradeOutcome ExecuteIsolatedTrade(ITrader trader, Pawn pawn, TradeExecutePayload req)
    {
        using (new TradeSessionScope())
        {
            TradeSession.SetupWith(trader, pawn, req.GiftMode);
            var deal = TradeSession.deal;
            if (!TryPrepareTrade(deal.AllTradeables, req.Items)) return TradeOutcome.Rejected;
            deal.UpdateCurrencyCount();
            // Vanilla asks for consent to a trader shortfall before TryExecute.
            // Honor that exact quote, never a different price or a larger shortfall.
            if (!req.GiftMode && (deal.CurrencyTradeable is not { } currency ||
                currency.CountPostDealFor(Transactor.Colony) < 0 ||
                currency.CountToTransferToSource != req.CurrencyToColony ||
                Math.Max(0, -currency.CountPostDealFor(Transactor.Trader)) != req.TraderShortfall))
                return TradeOutcome.Rejected;
            if (!deal.TryExecute(out bool traded)) return TradeOutcome.Rejected;
            if (traded) pawn.GetCaravan()?.RecacheInventory();
            return TradeOutcome.Completed;
        }
    }

    internal static void HandleTradeResult(long epoch, ReadOnlySpan<byte> payload)
    {
        if (_pendingTrade is not { } pending || !ColonyStateProtocol.TryDecodeTradeResult(payload, out var result) ||
            epoch != result.HostEpoch || result.Sequence != pending.Sequence) return;
        _pendingTrade = null;
        TradeFeedback(result.Outcome switch
        {
            TradeOutcome.Completed => "RimStream_TradeCompleted",
            TradeOutcome.Unknown => "RimStream_TradeUnknown",
            _ => "RimStream_TradeRejected"
        });
        if (pending.Window == null || pending.Deal != TradeSession.deal ||
            FindActiveTradeWindow() != pending.Window) return;
        if (result.Outcome == TradeOutcome.Rejected && TradeSession.trader?.CanTradeNow == true)
        {
            try
            {
                pending.Deal.Reset();
                if (pending.Window is Dialog_Trade vanillaTradeWin)
                {
                    AccessTools.Method(typeof(Dialog_Trade), "CacheTradeables")?.Invoke(vanillaTradeWin, null);
                    return;
                }
            }
            catch (Exception ex) { Log.Warning($"[RimStream.Trade] Offer refresh failed: {ex.Message}"); }
        }
        Find.WindowStack?.TryRemove(pending.Window);
        if (TradeSession.Active)
            TradeSession.Close();
    }
}
