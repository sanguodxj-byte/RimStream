using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Commands;

public static partial class ColonyStateSync
{
    private sealed record PendingTrade(int Sequence, TradeDeal Deal, Window? Window);
    private readonly record struct PendingRemoteTradeJob(int PeerId, int JobLoadId, string JobDefName, long CreatedAtMs);
    private readonly record struct PendingRemoteWorldTrade(int PeerId, long CreatedAtMs);
    private readonly record struct ActiveRemoteTradeSession(
        int PeerId,
        int NegotiatorPawnId,
        int TraderId,
        TradeTraderKind TraderKind,
        int MapId,
        bool GiftMode,
        long OpenedAtMs);
    private static PendingTrade? _pendingTrade;
    internal static bool HasPendingTrade => _pendingTrade != null;

    // R5-01: Only actual opened/unresolved remote trade sessions or unknown-outcome trade receipts
    // may block short-disconnect replay. Remote work attribution maps are strictly for delayed dialog routing.
    internal static bool HasActivePeerTrade(int peerId)
    {
        if (peerId <= 0) return false;
        if (ActiveRemoteTradeSessionsByPeerId.ContainsKey(peerId))
            return true;
        return TradeReceipts.TryGetValue(peerId, out var receipt) &&
               receipt.Outcome == TradeOutcome.Unknown;
    }

    internal static void BeginActiveRemoteTradeSession(
        int peerId,
        int negotiatorPawnId,
        int traderId,
        TradeTraderKind traderKind,
        int mapId,
        bool giftMode,
        long? openedAtMs = null)
    {
        if (peerId <= 0) return;
        ActiveRemoteTradeSessionsByPeerId[peerId] = new ActiveRemoteTradeSession(
            peerId,
            negotiatorPawnId,
            traderId,
            traderKind,
            mapId,
            giftMode,
            openedAtMs ?? Environment.TickCount64);
    }

    internal static void EndActiveRemoteTradeSession(int peerId)
    {
        if (peerId <= 0) return;
        ActiveRemoteTradeSessionsByPeerId.Remove(peerId);
    }

    // TCP orders requests. Only the highest sequence on this connection can be retried.
    private static readonly Dictionary<int, TradeResultPayload> TradeReceipts = new();
    private static readonly Dictionary<int, ActiveRemoteTradeSession> ActiveRemoteTradeSessionsByPeerId = new();
    private static readonly Dictionary<int, PendingRemoteTradeJob> PendingRemoteTradeJobsByPawnId = new();
    private static readonly Dictionary<(int SettlementId, int PawnId), PendingRemoteWorldTrade> PendingRemoteWorldTrades = new();
    private static readonly System.Reflection.FieldInfo? CaravanPatherCaravanField =
        AccessTools.Field(typeof(Caravan_PathFollower), "caravan");
    private static readonly System.Reflection.FieldInfo? CaravanTradeActionSettlementField =
        AccessTools.Field(typeof(CaravanArrivalAction_Trade), "settlement");
    private static readonly System.Reflection.FieldInfo? CaravanOfferGiftsActionSettlementField =
        AccessTools.Field(typeof(CaravanArrivalAction_OfferGifts), "settlement");
    private static readonly System.Reflection.FieldInfo? TransportersVisitSettlementField =
        AccessTools.Field(typeof(TransportersArrivalAction_VisitSettlement), "settlement");
    private static readonly System.Reflection.PropertyInfo? CompLaunchableTransportersInGroupProp =
        AccessTools.Property(typeof(CompLaunchable), "TransportersInGroup");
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
        ActiveRemoteTradeSessionsByPeerId.Remove(id);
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
        if (PendingRemoteWorldTrades.Count > 0)
        {
            var toRemove = new List<(int, int)>();
            foreach (var kv in PendingRemoteWorldTrades)
            {
                if (kv.Value.PeerId == id)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                PendingRemoteWorldTrades.Remove(toRemove[i]);
        }
    }

    internal static void ResetTradeSession()
    {
        TradeReceipts.Clear();
        ActiveRemoteTradeSessionsByPeerId.Clear();
        PendingRemoteTradeJobsByPawnId.Clear();
        PendingRemoteWorldTrades.Clear();
        if (_pendingTrade == null) return;
        _pendingTrade = null;
        TradeFeedback("RimCoop_TradeUnknown");
    }

    public static void ClearTrackedRemoteTradeJobs()
    {
        PendingRemoteTradeJobsByPawnId.Clear();
        PendingRemoteWorldTrades.Clear();
    }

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

    internal static void TrackPendingRemoteWorldTradeFromCaravan(Caravan? caravan, int peerId)
    {
        if (peerId <= 0 || caravan?.pather == null)
            return;
        var pawns = caravan.PawnsListForReading;
        if (pawns == null || pawns.Count == 0)
            return;

        ClearPendingWorldTradesForPawns(pawns);
        Settlement? settlement = caravan.pather.ArrivalAction switch
        {
            CaravanArrivalAction_Trade tradeAct => CaravanTradeActionSettlementField?.GetValue(tradeAct) as Settlement,
            CaravanArrivalAction_OfferGifts giftAct => CaravanOfferGiftsActionSettlementField?.GetValue(giftAct) as Settlement,
            _ => null
        };
        if (settlement != null && settlement.ID >= 0)
            RecordPendingRemoteWorldTradePawns(settlement, pawns, peerId);
    }

    internal static void TrackPendingRemoteWorldTradeFromAction(object? target, object?[]? args, int peerId)
    {
        if (peerId <= 0 || args == null) return;

        if (target is Caravan_PathFollower pather && args.Length >= 2)
        {
            var caravan = CaravanPatherCaravanField?.GetValue(pather) as Caravan;
            var pawns = caravan?.PawnsListForReading;
            if (pawns == null || pawns.Count == 0) return;

            ClearPendingWorldTradesForPawns(pawns);
            Settlement? settlement = args[1] switch
            {
                CaravanArrivalAction_Trade tradeAct => CaravanTradeActionSettlementField?.GetValue(tradeAct) as Settlement,
                CaravanArrivalAction_OfferGifts giftAct => CaravanOfferGiftsActionSettlementField?.GetValue(giftAct) as Settlement,
                _ => null
            };
            if (settlement != null && settlement.ID >= 0)
                RecordPendingRemoteWorldTradePawns(settlement, pawns, peerId);
            return;
        }

        if (target is CompLaunchable launchable && args.Length >= 2 && args[1] is TransportersArrivalAction_Trade launchTrade)
        {
            var settlement = TransportersVisitSettlementField?.GetValue(launchTrade) as Settlement;
            if (settlement == null || settlement.ID < 0) return;

            var transporters = CompLaunchableTransportersInGroupProp?.GetValue(launchable) as List<CompTransporter>;
            if (transporters == null) return;
            for (int i = 0; i < transporters.Count; i++)
            {
                var tp = transporters[i];
                if (tp == null) continue;
                ThingOwner? held = tp.innerContainer;
                if (CaravanShuttleUtility.IsCaravanShuttle(tp) && tp.parent?.GetCaravan() is { } shuttleCaravan)
                {
                    RecordPendingRemoteWorldTradePawns(settlement, shuttleCaravan.PawnsListForReading, peerId);
                }
                else if (held != null)
                {
                    for (int j = 0; j < held.Count; j++)
                    {
                        if (held[j] is Pawn p && IsEligibleWorldTradeNegotiator(p))
                        {
                            PendingRemoteWorldTrades[(settlement.ID, p.thingIDNumber)] =
                                new PendingRemoteWorldTrade(peerId, Environment.TickCount64);
                        }
                    }
                }
            }
            return;
        }

        if (target == null && args.Length >= 3 && args[0] is Caravan launchCaravan && args[2] is TransportersArrivalAction_Trade shuttleTrade)
        {
            var settlement = TransportersVisitSettlementField?.GetValue(shuttleTrade) as Settlement;
            if (settlement != null && settlement.ID >= 0)
            {
                RecordPendingRemoteWorldTradePawns(settlement, launchCaravan.PawnsListForReading, peerId);
            }
        }
    }

    private static bool IsEligibleWorldTradeNegotiator(Pawn? pawn) =>
        pawn != null && (pawn.def?.race == null || pawn.def.race.Humanlike);

    private static void RecordPendingRemoteWorldTradePawns(Settlement settlement, List<Pawn>? pawns, int peerId)
    {
        if (settlement == null || settlement.ID < 0 || pawns == null || peerId <= 0) return;
        long nowMs = Environment.TickCount64;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (IsEligibleWorldTradeNegotiator(p))
            {
                PendingRemoteWorldTrades[(settlement.ID, p.thingIDNumber)] = new PendingRemoteWorldTrade(peerId, nowMs);
            }
        }
    }

    private static void ClearPendingWorldTradesForPawns(List<Pawn> pawns)
    {
        if (PendingRemoteWorldTrades.Count == 0 || pawns.Count == 0) return;
        var pawnIds = new HashSet<int>();
        for (int i = 0; i < pawns.Count; i++)
        {
            if (pawns[i] != null) pawnIds.Add(pawns[i].thingIDNumber);
        }
        if (pawnIds.Count == 0) return;
        var toRemove = new List<(int, int)>();
        foreach (var kv in PendingRemoteWorldTrades)
        {
            if (pawnIds.Contains(kv.Key.PawnId))
                toRemove.Add(kv.Key);
        }
        for (int i = 0; i < toRemove.Count; i++)
            PendingRemoteWorldTrades.Remove(toRemove[i]);
    }

    internal static bool TryConsumeRemoteWorldTradeInitiator(
        Settlement? settlement,
        Pawn? negotiator,
        out int peerId,
        bool skipConnectivityCheckForTest = false)
    {
        peerId = 0;
        if (settlement == null || settlement.ID < 0 || negotiator == null)
            return false;

        var key = (settlement.ID, negotiator.thingIDNumber);
        if (!PendingRemoteWorldTrades.TryGetValue(key, out var entry))
            return false;

        // Clear all pending entries for this settlement + peer (sibling caravan pawns).
        var toRemove = new List<(int, int)> { key };
        foreach (var kv in PendingRemoteWorldTrades)
        {
            if (kv.Key.SettlementId == settlement.ID && kv.Value.PeerId == entry.PeerId && kv.Key != key)
                toRemove.Add(kv.Key);
        }
        for (int i = 0; i < toRemove.Count; i++)
            PendingRemoteWorldTrades.Remove(toRemove[i]);

        if (Environment.TickCount64 - entry.CreatedAtMs > 1_800_000L)
            return false;
        if (!skipConnectivityCheckForTest &&
            (!MirrorWorldBootstrap.CanControl(entry.PeerId) || !PeerPermissionManager.Shared.CanControl(entry.PeerId)))
        {
            return false;
        }

        peerId = entry.PeerId;
        return true;
    }

    internal static bool TryConsumeRemoteTradeInitiator(
        Pawn? negotiator,
        out int peerId,
        bool skipConnectivityCheckForTest = false)
    {
        peerId = 0;
        if (negotiator == null)
            return false;

        if (_activeRemoteOrderPeerId > 0 &&
            (skipConnectivityCheckForTest ||
             (MirrorWorldBootstrap.CanControl(_activeRemoteOrderPeerId) &&
              PeerPermissionManager.Shared.CanControl(_activeRemoteOrderPeerId))))
        {
            PendingRemoteTradeJobsByPawnId.Remove(negotiator.thingIDNumber);
            peerId = _activeRemoteOrderPeerId;
            return true;
        }

        if (!PendingRemoteTradeJobsByPawnId.TryGetValue(negotiator.thingIDNumber, out var entry))
            return false;

        PendingRemoteTradeJobsByPawnId.Remove(negotiator.thingIDNumber);
        if (Environment.TickCount64 - entry.CreatedAtMs > 300_000L)
            return false;
        if (negotiator.CurJob != null)
        {
            bool matches = entry.JobLoadId >= 0
                ? negotiator.CurJob.loadID == entry.JobLoadId
                : (!string.IsNullOrEmpty(entry.JobDefName) &&
                   string.Equals(negotiator.CurJob.def?.defName, entry.JobDefName, StringComparison.Ordinal));
            if (!matches)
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

    internal const string GravshipLaunchDialogTag = "GravshipLaunch";

    private static readonly System.Reflection.FieldInfo? DialogNegotiationNegotiatorField =
        AccessTools.Field(typeof(Dialog_Negotiation), "negotiator");
    private static readonly System.Reflection.FieldInfo? DialogStylingStationPawnField =
        AccessTools.Field(typeof(Dialog_StylingStation), "pawn");
    private static readonly System.Reflection.FieldInfo? DialogStylingStationThingField =
        AccessTools.Field(typeof(Dialog_StylingStation), "stylingStation");
    private static readonly System.Reflection.FieldInfo? DialogBeginRitualTargetField =
        AccessTools.Field(typeof(Dialog_BeginRitual), "target");
    private static readonly System.Reflection.FieldInfo? DialogBeginRitualAssignmentsField =
        AccessTools.Field(typeof(Dialog_BeginRitual), "assignments");
    private static readonly System.Reflection.FieldInfo? DialogBeginRitualOrganizerField =
        AccessTools.Field(typeof(Dialog_BeginRitual), "organizer");
    private static readonly System.Reflection.FieldInfo? RitualRoleAssignmentsSelectedPawnField =
        AccessTools.Field(typeof(RitualRoleAssignments), "selectedPawn");

    internal static bool TryExtractGravshipLaunchDialogContext(
        Dialog_BeginGravshipLaunch? dialog,
        out Pawn? pilotPawn,
        out Thing? consoleThing)
    {
        pilotPawn = null;
        consoleThing = null;
        if (dialog == null)
            return false;

        consoleThing = DialogBeginRitualTargetField?.GetValue(dialog) is TargetInfo ti ? ti.Thing : null;
        var assignments = DialogBeginRitualAssignmentsField?.GetValue(dialog) as RitualRoleAssignments;
        pilotPawn = (assignments != null ? RitualRoleAssignmentsSelectedPawnField?.GetValue(assignments) as Pawn : null)
                    ?? (DialogBeginRitualOrganizerField?.GetValue(dialog) as Pawn);

        if (pilotPawn == null && consoleThing?.Map?.mapPawns?.FreeColonistsSpawned is { } colonists)
        {
            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p?.CurJob?.def == JobDefOf.PilotConsole &&
                    ReferenceEquals(p.CurJob.targetA.Thing, consoleThing))
                {
                    pilotPawn = p;
                    break;
                }
            }
        }

        return pilotPawn != null && consoleThing != null;
    }

    internal static bool WindowStack_Add_RemoteDialogTrade_Prefix(Window __0)
    {
        if (__0 is Dialog_BeginGravshipLaunch gravDlg &&
            RimCoopSession.IsHost && !MirrorSyncRuntime.IsApplyingRemote && RimCoopSession.HostEpoch > 0)
        {
            if (TryExtractGravshipLaunchDialogContext(gravDlg, out var pilotPawn, out var consoleThing) &&
                pilotPawn != null && consoleThing != null &&
                TryConsumeRemoteTradeInitiator(pilotPawn, out int gravPeerId))
            {
                int gravMapId = consoleThing.MapHeld?.uniqueID ?? pilotPawn.MapHeld?.uniqueID ?? -1;
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                var openGrav = new ColonyStateActionPayload(
                    RimCoopSession.HostEpoch,
                    gravMapId,
                    0,
                    ColonyStateActionKind.OpenRemoteDialogStylingStation,
                    pilotPawn.thingIDNumber,
                    consoleThing.thingIDNumber,
                    GravshipLaunchDialogTag,
                    string.Empty);
                RimCoopSession.TrySendToPeer(gravPeerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(openGrav));
                return false;
            }
            return true;
        }
        if (__0 is Dialog_Negotiation negotiation &&
            RimCoopSession.IsHost && !MirrorSyncRuntime.IsApplyingRemote && RimCoopSession.HostEpoch > 0)
        {
            var negPawn = DialogNegotiationNegotiatorField?.GetValue(negotiation) as Pawn;
            if (negPawn != null &&
                TryConsumeRemoteTradeInitiator(negPawn, out int negPeerId) &&
                WorldEventSync.TryOpenPeerScopedDialogOnHost(negotiation, negPeerId))
            {
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                return false;
            }
            return true;
        }
        if (__0 is Dialog_StylingStation styling &&
            RimCoopSession.IsHost && !MirrorSyncRuntime.IsApplyingRemote && RimCoopSession.HostEpoch > 0)
        {
            var stylePawn = DialogStylingStationPawnField?.GetValue(styling) as Pawn;
            var stationThing = DialogStylingStationThingField?.GetValue(styling) as Thing;
            if (stylePawn != null && TryConsumeRemoteTradeInitiator(stylePawn, out int stylePeerId))
            {
                int styleMapId = stationThing?.MapHeld?.uniqueID ?? stylePawn.MapHeld?.uniqueID ?? -1;
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                var openStyling = new ColonyStateActionPayload(
                    RimCoopSession.HostEpoch,
                    styleMapId,
                    0,
                    ColonyStateActionKind.OpenRemoteDialogStylingStation,
                    stylePawn.thingIDNumber,
                    stationThing?.thingIDNumber ?? -1,
                    string.Empty,
                    string.Empty);
                RimCoopSession.TrySendToPeer(stylePeerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(openStyling));
                return false;
            }
            return true;
        }
        if (!IsTradeSessionWindow(__0)) return true;
        if (!RimCoopSession.IsHost || MirrorSyncRuntime.IsApplyingRemote || RimCoopSession.HostEpoch <= 0)
            return true;

        var negotiator = TradeSession.playerNegotiator;
        var trader = TradeSession.trader;
        bool giftMode = TradeSession.giftMode;
        if (negotiator == null || trader == null)
            return true;
        bool isRemote = TryConsumeRemoteTradeInitiator(negotiator, out int peerId) ||
            (trader is Settlement tradeSettlement && TryConsumeRemoteWorldTradeInitiator(tradeSettlement, negotiator, out peerId));
        if (!isRemote)
            return true;

        if (!TryEncodeTraderTarget(trader, out var traderKind, out int traderId, out int traderMapId))
            return true;

        int mapId = traderMapId >= 0 ? traderMapId : (negotiator.MapHeld?.uniqueID ?? -1);
        TradeSession.Close();

        if (Current.Game?.tickManager != null && !Current.Game.tickManager.Paused)
            Current.Game.tickManager.CurTimeSpeed = TimeSpeed.Paused;
        if (traderKind == TradeTraderKind.Settlement)
            MirrorSyncRuntime.HostPublisher.FlushWorldTradeSubstatesToPeerNow(peerId);
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

        int packedFlags = ((int)traderKind & 0xFF) | (giftMode ? 0x100 : 0);
        var openMsg = new ColonyStateActionPayload(
            RimCoopSession.HostEpoch,
            mapId,
            0,
            ColonyStateActionKind.OpenRemoteDialogTrade,
            negotiator.thingIDNumber,
            packedFlags,
            traderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.Empty);
        if (RimCoopSession.TrySendToPeer(peerId, PacketType.ColonyStateAction, ColonyStateProtocol.EncodeColonyStateAction(openMsg)))
            BeginActiveRemoteTradeSession(peerId, negotiator.thingIDNumber, traderId, traderKind, mapId, giftMode);
        return false;
    }

    private static void TradeFeedback(string key)
    {
        if (Current.ProgramState == ProgramState.Playing && Find.WindowStack != null)
            Messages.Message(key.Translate(), key switch
            {
                "RimCoop_TradeCompleted" => MessageTypeDefOf.PositiveEvent,
                "RimCoop_TradeWaiting" => MessageTypeDefOf.NeutralEvent,
                _ => MessageTypeDefOf.RejectInput
            }, historical: false);
    }

    // Gifts invert the positive direction. Never substitute a similar row when
    // the player's chosen stack, quality group or transfer direction has changed.
    private static Thing? SourceThing(Tradeable row, int count) =>
        (count > 0) == (row.PositiveCountDirection == TransferablePositiveCountDirection.Source)
            ? row.FirstThingTrader : row.FirstThingColony;

    private static List<Thing>? SourceThings(Tradeable row, int count) =>
        (count > 0) == (row.PositiveCountDirection == TransferablePositiveCountDirection.Source)
            ? row.thingsTrader : row.thingsColony;

    private static bool ContainsSourceThing(Tradeable row, int count, int thingId)
    {
        var list = SourceThings(row, count);
        if (list != null && list.Count > 0)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i]?.thingIDNumber == thingId)
                    return true;
            }
            return false;
        }
        return SourceThing(row, count)?.thingIDNumber == thingId;
    }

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
                if (!ContainsSourceThing(row, item.CountToTransfer, item.ThingId) ||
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
        catch (Exception ex) { Log.Warning($"[RimCoop.Trade] Failed to settle trade: {ex}"); }
        return TradeReceipts[peerId] = result;
    }

    public static void HandleTradeExecuteOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!ColonyStateProtocol.TryDecodeTradeExecute(payload, out var req) || req == null ||
            req.HostEpoch != RimCoopSession.HostEpoch) return;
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
            if (!MirrorInteractionGuard.CanPeerExecuteTradeOnHost(peerId, trader, pawn, req.Items))
                return TradeOutcome.Rejected;
            return ExecuteIsolatedTrade(trader, pawn, req);
        });
        if (result.Outcome != TradeOutcome.Unknown)
            EndActiveRemoteTradeSession(peerId);
        if (!RimCoopSession.TrySendToPeer(peerId, PacketType.TradeResult, ColonyStateProtocol.EncodeTradeResult(result)))
            RimCoopSession.HostServer?.DisconnectPeer(peerId);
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

    internal static bool TradeUtility_ReceiveQuestFromTrader_Prefix(Pawn trader, Pawn negotiator)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (trader == null || negotiator == null || !MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0)
            return false;
        var trDec = MirrorInteractionGuard.EvaluateClientEntity(trader);
        if (!trDec.CanMutate) { MirrorInteractionGuard.NotifyBlockedOnce(trDec.LocalizedReason); return false; }
        var negDec = MirrorInteractionGuard.EvaluateClientEntity(negotiator);
        if (!negDec.CanMutate) { MirrorInteractionGuard.NotifyBlockedOnce(negDec.LocalizedReason); return false; }
        int mapId = trader.MapHeld?.uniqueID ?? negotiator.MapHeld?.uniqueID ?? -1;
        SendClientStateAction(
            mapId,
            ColonyStateActionKind.ReceiveTraderQuest,
            trader.thingIDNumber,
            negotiator.thingIDNumber,
            string.Empty,
            string.Empty);
        return false;
    }

    internal static void HandleTradeResult(long epoch, ReadOnlySpan<byte> payload)
    {
        if (_pendingTrade is not { } pending || !ColonyStateProtocol.TryDecodeTradeResult(payload, out var result) ||
            epoch != result.HostEpoch || result.Sequence != pending.Sequence) return;
        _pendingTrade = null;
        TradeFeedback(result.Outcome switch
        {
            TradeOutcome.Completed => "RimCoop_TradeCompleted",
            TradeOutcome.Unknown => "RimCoop_TradeUnknown",
            _ => "RimCoop_TradeRejected"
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
            catch (Exception ex) { Log.Warning($"[RimCoop.Trade] Offer refresh failed: {ex.Message}"); }
        }
        Find.WindowStack?.TryRemove(pending.Window);
        if (TradeSession.Active)
            TradeSession.Close();
    }
}
