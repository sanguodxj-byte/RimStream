using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using static OfflineSession;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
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
        run("Review_ComponentBaselineCommittedAfterEnqueue", () => WithHostQueue(ComponentRetry));
        run("Review_OversizedSubstateReassemblesExactly", Fragments);
        run("Review_AbortedLoadCannotFreezeSinglePlayer", InterruptedLoad);
        run("Review_MirrorLoadBindsOnlyResolvedToken", LoadToken);
        run("Review_FullThingIdentityAndScopeRestoration", SnapshotIdentity);
        run("Review_TradeRejectsStaleOrPartialOffer", Offer);
        run("Review_TradeSessionRestoredAfterException", () => WithMirror(TradeRollback));
        run("Review_TradeDedupAndWindowWait", () => WithMirror(Trade));
        run("Review_SharedAdaptersAndMirrorSaveIsolation", () => WithMirror(Adapters));
        run("Review_RelayFailedPatchCanRetry", FailedPatch);
        run("Review_RelaySubmissionReflectsTransport", () => WithMirror(Submission));
        run("Review_RelayCancelledOriginalCannotEcho", () => WithHostQueue(Cancelled));
        run("Review_AsymmetricExposableOverwriteRejectedWithUnicastOnlyCorrection", () => WithHostQueue(AsymmetricExposableProtection));
    }

    private static bool rejectPatch;
    private static IEnumerable<CodeInstruction> RejectPatch(IEnumerable<CodeInstruction> instructions) =>
        rejectPatch ? throw new InvalidOperationException("synthetic incompatible transpiler") : instructions;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RetryTarget(int value) { }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<int> RetryAsync(int value) => Task.FromResult(value);

    private static void FailedPatch()
    {
        var h = new Harmony("rimcoop.review.registration");
        var mod = new Harmony("rimcoop.review.incompatible");
        UniversalActionRelay.Initialize(h);
        try
        {
            foreach (bool async in new[] { false, true })
            {
                var method = typeof(ReviewChecks).GetMethod(async ? nameof(RetryAsync) : nameof(RetryTarget), All)!;
                bool Register() => async ? UniversalActionRelay.RegisterAsyncHostService(method)
                    : UniversalActionRelay.Register(method);
                mod.Patch(method, transpiler: new HarmonyMethod(typeof(ReviewChecks), nameof(RejectPatch)));
                int before = UniversalActionRelay.RegisteredCount;
                int failures = UniversalActionRelay.FailedInstallAttempts;
                rejectPatch = true;
                Check(!Register() && UniversalActionRelay.RegisteredCount == before, "failed install retained its key");
                Check(UniversalActionRelay.FailedInstallAttempts == failures + 1, "registration failure was not counted");
                rejectPatch = false;
                Check(Register() && UniversalActionRelay.RegisteredCount == before + 1, "retry blocked by stale method");
                Check(Harmony.GetPatchInfo(method)!.Prefixes.Count(p => p.owner == h.Id) == 1, "duplicate or missing relay");
                bool Installed() => UniversalActionRelay.AuditRegistrations()
                    .Single(item => item.Key == UniversalRelayCodec.BuildMethodKey(method)).Installed;
                Check(Installed(), "registration audit missed a live hook");
                h.Unpatch(method, HarmonyPatchType.Prefix, h.Id);
                Check(!Installed(), "registration audit missed a removed prefix");
            }
        }
        finally
        {
            rejectPatch = false;
            mod.UnpatchAll(mod.Id);
            h.UnpatchAll(h.Id);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Submit(int value) => throw new InvalidOperationException("mirror executed a host action");

    private static void Submission(Queue<StreamPeer.QueuedFrame> queue)
    {
        var h = new Harmony("rimcoop.review.submission");
        UniversalActionRelay.Initialize(h);
        var prior = CoopPresenceManager.LocalSpectatorOverrideForTest;
        try
        {
            Set(typeof(Game), "maps", new List<Map>(), Current.Game);
            Current.Game.currentMapIndex = -1;
            Check(UniversalActionRelay.Register(typeof(ReviewChecks).GetMethod(nameof(Submit), All)!, RelayMode.HostOnly), "submit hook");
            CoopPresenceManager.LocalSpectatorOverrideForTest = true;
            Check(!Submit(1) && queue.Count == 0, "spectator reported success");
            CoopPresenceManager.LocalSpectatorOverrideForTest = false;
            Set(typeof(StreamClientConnection), "_inboxOverflowed", 1, RimCoopSession.ClientConnection);
            Check(!Submit(2) && queue.Count == 0, "refused enqueue reported success");
            Set(typeof(StreamClientConnection), "_inboxOverflowed", 0, RimCoopSession.ClientConnection);
            Check(Submit(3) && queue.Count == 1, "accepted enqueue not reported exactly once");
        }
        finally
        {
            CoopPresenceManager.LocalSpectatorOverrideForTest = prior;
            h.UnpatchAll(h.Id);
        }
    }

    private static int executed;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Cancellable(int n) => executed += n;
    private static bool AllowPositive(int n) => n > 0;

    private static void Cancelled(QueueFixture fixture)
    {
        var h = new Harmony("rimcoop.review.cancelled");
        UniversalActionRelay.Initialize(h);
        var started = Read<HashSet<int>>(Bootstrap, "SnapshotStartedPeers");
        started.Add(fixture.Peer.PeerId);
        try
        {
            executed = 0;
            int after = 0, applied = 0;
            var method = typeof(ReviewChecks).GetMethod(nameof(Cancellable), All)!;
            Check(UniversalActionRelay.Register(method, afterHostExecute: (_, _) => after++,
                afterRemoteApply: (_, _) => applied++), "cancel relay registration");
            h.Patch(method, prefix: new HarmonyMethod(typeof(ReviewChecks), nameof(AllowPositive)) { priority = Priority.Last });
            ColonyStateActionPayload Action(int n) => new(708, 9, 1, ColonyStateActionKind.UniversalMethodRelay,
                0, (int)RelayMode.HostAndBroadcast, "", UniversalRelayCodec.EncodeEnvelopeToBase64(
                    new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method), RelayMode.HostAndBroadcast,
                        RelayArgValue.NullValue, [RelayArgValue.FromInt32(n)])));
            Cancellable(-1);
            Check(!UniversalActionRelay.TryApplyAction(Action(-2), true), "cancelled call eligible for fallback echo");
            Check(executed == 0 && after == 0 && applied == 0 && fixture.Queue.Count == 0, "cancelled call leaked");
            Check(UniversalActionRelay.TryApplyAction(Action(2), true) &&
                executed == 2 && after == 1 && applied == 1 && fixture.Queue.Count == 1, "valid relay after cancellation");
        }
        finally
        {
            started.Remove(fixture.Peer.PeerId);
            h.UnpatchAll(h.Id);
        }
    }

    private static void Resume(Fixture f)
    {
        Call(Session, "OnHostPeerAuthenticated", f.Peer);
        RimCoopSession.RememberApproval(f.Peer);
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

    private static void ComponentRetry(QueueFixture f)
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
            RimCoopSession.StopAll();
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

    private static void WithMirror(Action<Queue<StreamPeer.QueuedFrame>> test)
    {
        var game = Current.Game;
        var state = Current.ProgramState;
        var trade = (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode);
        var q = new Queue<StreamPeer.QueuedFrame>();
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
            Set(Session, "Role", RimCoopRole.Client);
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
            RimCoopSession.StopAll();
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

    private static void TradeRollback(Queue<StreamPeer.QueuedFrame> _)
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

    private static void Trade(Queue<StreamPeer.QueuedFrame> q)
    {
        var harmony = new Harmony("rimcoop.review.trade");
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
    private static Task<int> ReplacedAsyncService(int n) => Task.FromResult(n);
    private static bool ThirdPartyReplaceAsync_Prefix(int n, ref Task<int> __result)
    {
        __result = Task.FromResult(900 + n);
        return false;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Event(int n) { }

    private static void Adapters(Queue<StreamPeer.QueuedFrame> _)
    {
        Check(!(bool)Call(typeof(MirrorClientPatches), "BlockDuringMirrorLoad_Prefix")!, "permadeath rename allowed");
        object?[] args = { false };
        Check(!(bool)Call(typeof(MirrorClientPatches), "SavingDisabled_Prefix", args)! && args[0] is true, "manual mirror save enabled");
        var h = new Harmony("rimcoop.review.relay");
        var hMod = new Harmony("thirdparty.replace.prefix");
        try
        {
            UniversalActionRelay.Initialize(h);
            MethodInfo FindMethod(string name) => typeof(ReviewChecks).GetMethod(name, All)!;
            var replacedMethod = FindMethod(nameof(ReplacedAsyncService));
            hMod.Patch(replacedMethod, prefix: new HarmonyMethod(FindMethod(nameof(ThirdPartyReplaceAsync_Prefix))));
            int observed = 0;
            Check(UniversalActionRelay.SuppressMirrorService(FindMethod(nameof(Service))) && !Service(), "service not suppressed");
            Check(UniversalActionRelay.CaptureMirrorInput(FindMethod(nameof(AsyncService)),
                (_, a) => Task.FromResult(10 + (int)a[0]!)) && AsyncService(6).Result == 16, "async service not relayed");
            Check(UniversalActionRelay.CaptureMirrorInput(replacedMethod,
                (_, a) => Task.FromResult(20 + (int)a[0]!)) && ReplacedAsyncService(6).Result == 26,
                "third-party replacing prefix preempted mirror relay");
            Check(UniversalActionRelay.ObserveCall(FindMethod(nameof(Event)), false, (_, a) => observed += (int)a[0]!), "observe");
            Event(2);
            MirrorSyncRuntime.RunAsRemoteApply(() => Event(3));
            Check(observed == 2, "observer recaptured remote changes");
            MirrorWorldBootstrap.ClearMirrorGameBinding();
            Check(Service() && AsyncService(6).Result == 6, "single player intercepted");
            Check(ReplacedAsyncService(6).Result == 906, "single player / host third-party prefix blocked");
        }
        finally
        {
            hMod.UnpatchAll(hMod.Id);
            h.UnpatchAll(h.Id);
        }
    }

    private sealed class ReviewProtectedListHolder : IExposable
    {
        public List<string> Entries = new();
        public void ExposeData() => Scribe_Collections.Look(ref Entries, "entries", LookMode.Value);
    }

    private static void AsymmetricExposableProtection(QueueFixture f)
    {
        ThingDef? hiddenDef = null;
        try
        {
            MirrorCompatibilityRegistry.ClearAllHostState();
            var pack = Bare<ModContentPack>();
            Set(typeof(ModContentPack), "packageIdPlayerFacingInt", "review.hiddenmod", pack);
            Set(typeof(ModContentPack), "packageIdInt", "review.hiddenmod", pack);
            Set(typeof(ModContentPack), "nameInt", "Review Hidden Mod", pack);

            hiddenDef = new ThingDef
            {
                defName = "Review_HiddenModToken",
                thingClass = typeof(ThingWithComps),
                category = ThingCategory.Item,
                modContentPack = pack
            };
            DefDatabase<ThingDef>.Add(hiddenDef);

            MirrorCompatibilityRegistry.RegisterHostPeerCompatibility(
                f.Peer.PeerId, 708L, isExactMatch: false, orderOnlyDiff: false,
                [("review.hiddenmod", "Review Hidden Mod")], null);

            var live = new ReviewProtectedListHolder { Entries = ["VanillaAlpha", "Review_HiddenModToken", "VanillaOmega"] };
            var partialClient = new ReviewProtectedListHolder { Entries = ["VanillaAlpha", "VanillaOmega"] };
            Check(ThingScribeSerializer.TrySerializeExposable(partialClient, out string partialXml), "serialize partial");
            Check(ThingScribeSerializer.TrySerializeExposable(live, out string fullXml), "serialize full");

            var badAct = new ColonyStateActionPayload(
                708L, f.Map.uniqueID, 9, ColonyStateActionKind.StorageSettingsScribe, 1, 0, string.Empty, partialXml);
            Check(!MirrorPartialStateGuard.ValidateHostFullExposableWrite(f.Peer.PeerId, badAct, live),
                "ValidateHostFullExposableWrite must reject partial payload dropping hidden mod def");
            Check(f.Queue.Count == 1, "ValidateHostFullExposableWrite must unicast authoritative correction to origin peer");
            while (f.Queue.TryDequeue(out _)) { }

            var okAct = badAct with { XmlPayload = fullXml };
            Check(MirrorPartialStateGuard.ValidateHostFullExposableWrite(f.Peer.PeerId, okAct, live) && f.Queue.Count == 0,
                "ValidateHostFullExposableWrite must accept payload preserving all protected tokens");
        }
        finally
        {
            if (hiddenDef != null) typeof(DefDatabase<ThingDef>).GetMethod("Remove", All)?.Invoke(null, [hiddenDef]);
            MirrorCompatibilityRegistry.ClearAllHostState();
        }
    }
}
