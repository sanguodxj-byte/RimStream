using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using static OfflineSession;
using HarmonyLib;
using RimStream.Commands;
using RimStream.Core;
using RimStream.Gameplay;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static class ReviewChecks
{
    private static object? Call(Type type, string name, params object?[] args) => type.GetMethod(name, All)!.Invoke(null, args);
    private static void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }

    internal static void Run(Action<string, Action> run)
    {
        run("Review_SpectatorResumeRetainsLatestPermission", () => WithHost(Resume));
        run("Review_ConnectionBindingsSurviveHostMapChange", () => WithHost(MapSwitch));
        run("Review_SnapshotBecomesStaleDuringTransfer", () => WithHost(StaleMap));
        run("Review_ComponentBaselineCommittedAfterEnqueue", () => WithHost(ComponentRetry));
        run("Review_OversizedSubstateReassemblesExactly", Fragments);
        run("Review_AbortedLoadCannotFreezeSinglePlayer", InterruptedLoad);
        run("Review_MirrorLoadBindsOnlyResolvedToken", LoadToken);
        run("Review_FullThingIdentityAndScopeRestoration", SnapshotIdentity);
        run("Review_TradeRejectsStaleOrPartialOffer", Offer);
        run("Review_TradeSessionRestoredAfterException", () => WithMirror(TradeRollback));
        run("Review_TradeDedupAndWindowWait", () => WithMirror(Trade));
        run("Review_SharedAdaptersAndMirrorSaveIsolation", () => WithMirror(Adapters));
    }

    private static void Resume(Fixture f)
    {
        Call(Session, "OnHostPeerAuthenticated", f.Peer);
        RimStreamSession.RememberApproval(f.Peer);
        PeerPermissionManager.Shared.SetSpectatorMode(1, true);
        Call(Session, "OnHostPeerDisconnected", 1);
        var returned = new AuthenticatedPeer(2, f.Peer.ClientNonce, "review", 1, f.Peer.ResumeKey);
        Call(Session, "OnHostPeerAuthenticated", returned);
        Check(f.Host.HasResumeApproval(returned) && !PeerPermissionManager.Shared.CanControl(2) &&
            PeerPermissionManager.Shared.CanChat(2), "resumed peer changed role");
    }

    private static void MapSwitch(Fixture f)
    {
        var auth = Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", f.Host);
        auth[2] = new AuthenticatedPeer(2, Guid.NewGuid(), "second", 0);
        var other = Bare<Map>();
        other.uniqueID = 10;
        Current.Game.Maps.Add(other);
        foreach (int id in new[] { 1, 2 })
        {
            PeerPermissionManager.Shared.RegisterPeer(id, PeerPermissions.Spectator);
            Call(typeof(CommandSessionBridge), "BindPeer", id);
        }
        for (int seq = 1; seq <= 3; seq++)
        {
            Current.Game.currentMapIndex = (sbyte)(seq % 2);
            foreach (int id in new[] { 1, 2 })
            {
                Call(typeof(CommandSessionBridge), "BindPeer", id);
                var wire = CommandWireCodec.EncodeCommand(708, seq, new ColonyOrder.MovePawn(9, 1, 2, 3));
                OrderReceipt receipt = default;
                HostCommandRouter.Shared.HandlePacket(id, PacketType.ClientCommand, wire,
                    (_, _, bytes) => CommandWireCodec.TryDecodeReceipt(bytes, out receipt));
                Check(receipt.Disposition == ReceiptDisposition.Recorded && receipt.Effect.Status == OrderStatus.NotAllowed,
                    "host camera change reset a peer sequence or spectator refusal was lost");
            }
        }
        Check(HostCommandRouter.Shared.ActivePeerCount == 2, "second peer unbound");
    }

    private static void StaleMap(Fixture f)
    {
        byte[] bytes = new byte[SnapshotProtocol.DefaultChunkSize * 9];
        var sha = SnapshotProtocol.ComputeSha256(bytes);
        var sender = Read<SnapshotSender>(Bootstrap, "Sender");
        void Queue(long revision) => Check((bool)Call(Bootstrap, "TryQueueCapturedSnapshotForPeer", 1,
            new[] { f.Peer }, bytes, sha, 10, revision)!, "queue failed");
        Guid Begin()
        {
            Guid id = default;
            sender.Pump((_, kind, data) =>
            {
                if (kind == PacketType.WorldSnapshotBegin && SnapshotProtocol.TryDecodeBegin(data, out var begin))
                    id = begin.SnapshotId;
                return true;
            });
            Check(id != Guid.Empty && sender.HasPendingSnapshot(1), "missing begin");
            return id;
        }
        void Finish() { while (sender.HasPendingSnapshot(1)) sender.Pump((_, _, _) => true); }
        void Ack(Guid id, byte[] hash) => MirrorWorldBootstrap.HandleSnapshotReady(1,
            SnapshotProtocol.EncodeEnd(new SnapshotEndPayload(708, id, 10, hash)));
        Queue(0);
        var old = Begin();
        MirrorWorldBootstrap.ResyncAllReadyPeers();
        MirrorWorldBootstrap.ResyncAllReadyPeers();
        MirrorWorldBootstrap.Tick();
        Finish();
        Ack(old, sha);
        Check(!MirrorWorldBootstrap.CanControl(1) && MirrorWorldBootstrap.ApprovedWaitingPeerCount == 1, "stale map accepted");
        Read<HashSet<int>>(Bootstrap, "ApprovedWaitingPeers").Clear();
        Queue(2);
        var current = Begin();
        Finish();
        Ack(old, sha);
        Ack(current, new byte[32]);
        Check(!MirrorWorldBootstrap.CanControl(1), "wrong snapshot accepted");
        Ack(current, sha);
        Check(MirrorWorldBootstrap.CanControl(1), "latest snapshot refused");
    }

    private static void ComponentRetry(Fixture f)
    {
        var comp = new StatefulModMapComponent(f.Map) { Energy = 10f };
        Set(typeof(Map), "components", new List<MapComponent> { comp }, f.Map);
        var pub = new HostSyncPublisher();
        var flush = typeof(HostSyncPublisher).GetMethod("FlushMapSubstates", All)!;
        void Send(long now) => flush.Invoke(pub, new object[] { new[] { f.Peer }, 708L, now, false });
        pub.NotifyMapSubstateDirty(f.Map, MapSubstateKind.ModComponents);
        f.Peers.TryRemove(1, out var peer);
        Send(1000);
        Check(pub.SubstatesSent == 0 && pub.SubstatesDeduplicated == 0, "failed send looked delivered");
        f.Peers[1] = peer!;
        Send(2000);
        Check(pub.SubstatesSent == 1 && f.Queue.Count == 1, "same version suppressed on retry");
        pub.NotifyMapSubstateDirty(f.Map, MapSubstateKind.ModComponents);
        Send(3000);
        Check(pub.SubstatesSent == 1 && pub.SubstatesDeduplicated == 1, "delivered baseline not committed");
    }

    private static void Fragments()
    {
        string xml = new string('x', SyncWireCodec.MaxXmlBytes) + "测试";
        byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(708, 9, MapSubstateKind.Areas, xml));
        var transfer = new SubstateTransfer();
        Check(!transfer.Accept(SubstateTransfer.Split(encoded).Skip(1).First(), out _), "accepted a gap");
        byte[]? complete = null;
        foreach (var part in SubstateTransfer.Split(encoded))
        {
            Check(complete == null && transfer.Accept(part, out complete), "partial transfer");
        }
        Check(complete != null && SyncWireCodec.TryDecodeMapSubstateScribe(complete, out var state) &&
            state?.XmlPayload == xml, "oversized payload changed");
    }

    private static void InterruptedLoad()
    {
        var prior = Current.Game;
        try
        {
            Set(Bootstrap, "_isLoadingMirror", true);
            Call(typeof(TolerantMirrorScribePatches), "GenScene_GoToMainMenu_Prefix");
            Check(!MirrorWorldBootstrap.IsMirrorWorldLoading, "loading stuck after menu");
            Set(Bootstrap, "_isLoadingMirror", true);
            RimStreamSession.StopAll();
            Current.Game = Bare<Game>();
            Call(typeof(MirrorClientPatches), "Game_FinalizeInit_Postfix", Current.Game);
            Check(!MirrorWorldBootstrap.IsCurrentGameMirror &&
                (bool)Call(typeof(MirrorClientPatches), "BlockOnActiveMirrorGame_Prefix")!, "normal game frozen");
        }
        finally { Current.Game = prior; MirrorWorldBootstrap.ClearMirrorGameBinding(); }
    }

    private static void LoadToken()
    {
        var previous = Current.Game;
        try
        {
            Current.Game = Bare<Game>();
            Set(Bootstrap, "_isLoadingMirror", true);
            Set(Bootstrap, "_pendingSaveToken", "new");
            Set(Bootstrap, "_loadedSnapshot", new SnapshotEndPayload(708, Guid.NewGuid(), 11, new byte[32]));
            Set(Bootstrap, "_resolvedLoadToken", "old");
            MirrorWorldBootstrap.NotifyMirrorLoadFinished(Current.Game);
            Check(!MirrorWorldBootstrap.IsCurrentGameMirror, "stale load bound to replacement game");
            Set(Bootstrap, "_resolvedLoadToken", "new");
            MirrorWorldBootstrap.NotifyMirrorLoadFinished(Current.Game);
            Check(MirrorWorldBootstrap.IsCurrentGameMirror && !MirrorWorldBootstrap.IsMirrorWorldLoading, "matching load ignored");
        }
        finally
        {
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            MirrorWorldBootstrap.ResetSession();
            Current.Game = previous;
        }
    }

    private static void SnapshotIdentity()
    {
        var t = Bare<Thing>();
        t.def = new ThingDef { defName = "ReviewRock", category = ThingCategory.Building, saveCompressible = true, useHitPoints = false };
        t.thingIDNumber = 12345;
        var set = new HashSet<Thing> { t };
        bool previous = Scribe.saver.savingForDebug;
        using (new MirrorWorldBootstrap.FullThingSaveScope())
        {
            Check(Scribe.saver.savingForDebug && !t.IsSaveCompressible(), "compressor active");
            Check(ThingScribeSerializer.TrySerializeThing(t, out var xml) && xml.Contains("<id>ReviewRock12345</id>"),
                "full record lost ID");
            Check(ClientSyncApplier.HasMatchingIdentity(t, xml) &&
                !ClientSyncApplier.HasMatchingIdentity(t, xml.Replace("12345", "12346")) &&
                !ClientSyncApplier.HasMatchingIdentity(t, xml.Replace("ReviewRock", "Other")), "collision guard");
        }
        Check(Scribe.saver.savingForDebug == previous && set.Contains(t) && t.thingIDNumber == 12345, "identity or saver changed");
    }

    private static void WithMirror(Action<BlockingCollection<byte[]>> test)
    {
        var game = Current.Game;
        var state = Current.ProgramState;
        var trade = (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode);
        using var q = new BlockingCollection<byte[]>(256);
        using var codec = new StatefulFrameCodec();
        try
        {
            var client = Bare<StreamClientConnection>();
            var cf = typeof(StreamClientConnection);
            Set(cf, "_gate", new object(), client);
            var link = Activator.CreateInstance(cf.GetNestedType("Link", All)!,
                new object[] { 1, FakePeer(q, codec), new ConcurrentQueue<IncomingPacket>() });
            Set(cf, "_active", link, client);
            var ch = new ClientHandshakeCoordinator(Mods);
            Set(typeof(ClientHandshakeCoordinator), "BoundGeneration", 1, ch);
            Set(typeof(ClientHandshakeCoordinator), "Phase", ClientHandshakePhase.Authenticated, ch);
            Set(typeof(ClientHandshakeCoordinator), "CurrentWelcome", new WelcomePayload(HandshakeCodec.CurrentProtocolVersion,
                Guid.NewGuid(), 708, 2, "1.7", 1, Guid.NewGuid(), Mods.FingerprintHex), ch);
            Set(Session, "Role", RimStreamRole.Client);
            Set(Session, "ClientConnection", client);
            Set(Session, "_clientHandshake", ch);
            Current.Game = Bare<Game>();
            Current.ProgramState = ProgramState.Playing;
            Set(Bootstrap, "_activeMirrorGame", new System.WeakReference<Game>(Current.Game));
            Set(Bootstrap, "_readyGeneration", 1);
            Check(MirrorWorldBootstrap.IsMirrorWorldReady, "fixture not ready");
            test(q);
        }
        finally
        {
            (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode) = trade;
            Set(Session, "ClientConnection", null);
            RimStreamSession.StopAll();
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            Current.Game = game;
            Current.ProgramState = state;
        }
    }

    private static Tradeable Row(int id)
    {
        var t = Bare<Thing>();
        t.thingIDNumber = id;
        t.def = new ThingDef { defName = "ReviewItem", category = ThingCategory.Item };
        t.stackCount = 4;
        var row = new Tradeable();
        row.thingsTrader.Add(t);
        return row;
    }

    private static void Offer()
    {
        var first = Row(10);
        var second = Row(11);
        var a = new TradeItemDelta(10, "ReviewItem", 2);
        var b = new TradeItemDelta(11, "ReviewItem", 1);
        var rows = new[] { first, second };
        foreach (var stale in new[] { b with { ThingId = 12 }, b with { CountToTransfer = 7 },
            b with { CountToTransfer = -1 }, b with { DefName = "Other" }, a })
            Check(!ColonyStateSync.TryPrepareTrade(rows, [a, stale]) && first.CountToTransfer == 0, "partial or wrong trade");
        Check(ColonyStateSync.TryPrepareTrade(rows, [a, b]) && second.CountToTransfer == 1, "valid offer rejected");
    }

    private static void TradeRollback(BlockingCollection<byte[]> _)
    {
        var original = TradeSession.deal = Bare<TradeDeal>();
        var trader = TradeSession.trader = Bare<Settlement>();
        var negotiator = TradeSession.playerNegotiator = Bare<Pawn>();
        TradeSession.giftMode = true;
        try
        {
            using var scope = new ColonyStateSync.TradeSessionScope();
            TradeSession.trader = Bare<Settlement>();
            TradeSession.playerNegotiator = Bare<Pawn>();
            TradeSession.deal = Bare<TradeDeal>();
            TradeSession.giftMode = false;
            throw new InvalidOperationException("simulated failure");
        }
        catch (InvalidOperationException) { }
        Check(TradeSession.deal == original && TradeSession.trader == trader &&
            TradeSession.playerNegotiator == negotiator && TradeSession.giftMode, "host session overwritten");
    }

    private static void Trade(BlockingCollection<byte[]> q)
    {
        var harmony = new Harmony("rimstream.review.trade");
        try
        {
            harmony.Patch(typeof(TradeDeal).GetMethod(nameof(TradeDeal.TryExecute))!,
                prefix: new HarmonyMethod(typeof(ColonyStateSync), "TradeDeal_TryExecute_Prefix"));
            var trader = Bare<TradeShip>();
            trader.def = new TraderKindDef { defName = "ReviewTrader" };
            Set(typeof(PassingShip), "loadID", 47, trader);
            TradeSession.trader = trader;
            TradeSession.playerNegotiator = Bare<Pawn>();
            TradeSession.playerNegotiator.thingIDNumber = 35;
            TradeSession.giftMode = false;
            var row = Row(77);
            Set(typeof(Tradeable), "countToTransfer", 1, row);
            var deal = TradeSession.deal = Bare<TradeDeal>();
            Set(typeof(TradeDeal), "tradeables", new List<Tradeable> { row }, deal);
            Check(!deal.TryExecute(out var traded) && !traded && !deal.TryExecute(out _) && q.Count == 1,
                "duplicate click sent a second request");
            int seq = UniversalIntentRouter.Shared.CurrentClientSequence;
            void Reply(int number) => ColonyStateSync.HandleTradeResult(708,
                ColonyStateProtocol.EncodeTradeResult(new TradeResultPayload(708, number, TradeOutcome.Rejected)));
            Reply(seq + 1);
            deal.TryExecute(out _);
            Check(q.Count == 1, "unrelated receipt unlocked pending offer");
            Reply(seq);
            deal.TryExecute(out _);
            Check(q.Count == 2, "rejection stranded window");
            int executions = 0;
            var request = new TradeExecutePayload(708, -1, 19, TradeTraderKind.Settlement, 47, 35, false, []);
            for (int i = 0; i < 2; i++)
                Check(ColonyStateSync.SettleOnce(2, request, () => { executions++; return TradeOutcome.Completed; })
                    .Outcome == TradeOutcome.Completed, "receipt not replayed");
            Check(executions == 1, "trade settled twice");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Service() => true;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<int> AsyncService(int n) => Task.FromResult(n);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Event(int n) { }

    private static void Adapters(BlockingCollection<byte[]> _)
    {
        Check(!(bool)Call(typeof(MirrorClientPatches), "BlockDuringMirrorLoad_Prefix")!, "permadeath rename allowed");
        object?[] args = { false };
        Check(!(bool)Call(typeof(MirrorClientPatches), "SavingDisabled_Prefix", args)! && args[0] is true, "manual mirror save enabled");
        var h = new Harmony("rimstream.review.relay");
        try
        {
            UniversalActionRelay.Initialize(h);
            MethodInfo FindMethod(string name) => typeof(ReviewChecks).GetMethod(name, All)!;
            int observed = 0;
            Check(UniversalActionRelay.SuppressMirrorService(FindMethod(nameof(Service))) && !Service(), "service not suppressed");
            Check(UniversalActionRelay.CaptureMirrorInput(FindMethod(nameof(AsyncService)),
                (_, a) => Task.FromResult(10 + (int)a[0]!)) && AsyncService(6).Result == 16, "async service not relayed");
            Check(UniversalActionRelay.ObserveCall(FindMethod(nameof(Event)), false, (_, a) => observed += (int)a[0]!), "observe");
            Event(2);
            MirrorSyncRuntime.RunAsRemoteApply(() => Event(3));
            Check(observed == 2, "observer recaptured remote changes");
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            Check(Service() && AsyncService(6).Result == 6, "single player intercepted");
        }
        finally { h.UnpatchAll(h.Id); }
    }
}
