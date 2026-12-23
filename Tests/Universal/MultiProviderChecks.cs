using System.Reflection;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using RimWorld;
using Verse;
using static OfflineSession;

internal static class MultiProviderChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, Action> run)
    {
        run("Capabilities.SharedComponentIndependentOwnershipAndFaults", MapOwners);
        run("Capabilities.PreviewSelectsExactlyOneProvider", TargetPreviews);
        run("Capabilities.DelayedSettlementDowngradesPublishFailure", DelayedPublishFailure);
        run("Capabilities.WindowSettlementCancelAndPinnedProvider", WindowSettlementCancelAndPin);
        run("Capabilities.CargoManifestMatchesWireLimit", CargoManifestWireLimit);
        run("Capabilities.DynamicDefinitionAtomicPreflightAndRetirementRollback", DynamicDefPreflightAndRollback);
        run("Capabilities.PlayLogMultipleHooksReceiveOwnMetadata", MultiPlayLogHooks);
        run("Capabilities.PawnVisualIndependentChannelsAndClocks", PawnVisualMultiChannel);
    }

    private sealed class Preview(ushort channel, Delegate target) : TargetVisualBridge.Provider(channel, typeof(Preview).Assembly)
    {
        internal override TargetVisualHint? Capture(Delegate action, Pawn caster) =>
            target.Equals(action) ? new(Channel, "scope") : null;
        internal override TargetVisualBridge.Preview? Resolve(TargetVisualHint hint, Pawn caster, Map map) => null;
    }

    private static void TargetPreviews()
    {
        Action first = static () => { };
        Action second = static () => { };
        var pawn = Bare<Pawn>();
        var a = new Preview(58122, first);
        var b = new Preview(58123, second);
        var ambiguous = new Preview(58124, first);
        try
        {
            Require(TargetVisualBridge.Register(a) && TargetVisualBridge.Register(b), "independent previews in the same assembly rejected");
            Require(TargetVisualBridge.Capture(first, pawn)?.Channel == a.Channel && TargetVisualBridge.Capture(second, pawn)?.Channel == b.Channel,
                "selection depended on provider order");
            Require(TargetVisualBridge.Register(ambiguous) && TargetVisualBridge.Capture(first, pawn) == null &&
                TargetVisualBridge.Capture(second, pawn)?.Channel == b.Channel, "ambiguous provider selection leaked into another capability");
            TargetVisualBridge.Unregister(a);
            Require(TargetVisualBridge.Capture(first, pawn)?.Channel == ambiguous.Channel, "unregistration left a stale selection");
        }
        finally
        {
            TargetVisualBridge.Unregister(a);
            TargetVisualBridge.Unregister(b);
            TargetVisualBridge.Unregister(ambiguous);
        }
    }

    private sealed class Gauge(Map map) : MapComponent(map)
    {
        internal readonly List<int> readings = [17];
    }

    private sealed class Overlay(ushort channel, bool draws) : MapVisualAdapter(channel, 1, typeof(Gauge), "readings")
    {
        internal bool Failed;
        internal override bool OwnsDraws => draws;
        protected override bool Write(BinaryWriter writer, object item)
        {
            if (Failed) throw new InvalidOperationException("invalid sample");
            writer.Write((int)item);
            return true;
        }
        internal override MapVisualPlayback Create(Map map, MapComponent component) => throw new NotSupportedException();
    }

    private static void MapOwners()
    {
        var owner = new Overlay(58120, true);
        var passive = new Overlay(58121, false);
        var component = new Gauge(Bare<Map>());
        var publisher = new MapVisualPublisher();
        foreach (bool reverse in new[] { false, true })
        {
            try
            {
                MapVisualRegistry.Register(reverse ? passive : owner);
                MapVisualRegistry.Register(reverse ? owner : passive);
                Require(publisher.Owns(typeof(Gauge)) && publisher.Owns(typeof(Gauge), ComponentEntryKind.Update), "missing draw owner");
                Require(publisher.Sample(passive, component, 710, 9, 20, 100) != null, "passive capture missing");
                passive.Failed = true;
                Require(publisher.Sample(passive, component, 710, 9, 21, 200) != null, "failed attachment was not cleared");
                Require(publisher.Owns(typeof(Gauge)) && publisher.Sample(owner, component, 710, 9, 21, 200) != null,
                    "one failed sampler silenced a different capability");
                MapVisualRegistry.Unregister(passive.Channel);
                Require(MapVisualRegistry.Find(owner.Channel, 1) == owner, "removing one capability detached the other");
            }
            finally
            {
                MapVisualRegistry.Unregister(owner.Channel);
                MapVisualRegistry.Unregister(passive.Channel);
                publisher.Reset(true);
                passive.Failed = false;
            }
        }
    }

    private static void DelayedPublishFailure()
    {
        bool settled = false;
        int commits = 0;
        var replies = new List<(int Peer, long Id, InteractionResult Result)>();
        var map = Bare<Map>();
        map.uniqueID = 33;
        var ledger = new InteractionLedger(
            publisher: (_, _, _) => throw new InvalidOperationException("simulated publish fault"));
        HostMutationPlan Prepare() => new(
            [new TransactionResource("delay.test", 7)],
            [],
            [],
            0,
            () => null,
            () => { commits++; return HostMutationCommitResult.Committed; })
        {
            Settled = () => settled,
            MaxGameTicks = 50,
            Changes = () => new HostMutationChangeSet()
        };

        var immediate = ledger.ExecutePlanned(1, 10, 100, map, "delay.op", "confirm-1", true, Prepare, gameTick: 1);
        Require(immediate == null && commits == 1, "delayed operation did not enter watch queue");
        settled = true;
        ledger.Pump(200, (peer, id, result) => replies.Add((peer, id, result)), gameTick: 2);
        Require(replies.Count == 1 && replies[0].Result == InteractionResult.Unknown,
            "delayed publish failure replied Complete instead of Unknown");
        var replay = ledger.ExecutePlanned(1, 11, 201, map, "delay.op", "confirm-1", true, Prepare, gameTick: 3);
        Require(replay == InteractionResult.Unknown && commits == 1,
            "delayed publish failure cached Complete instead of Unknown");
    }

    private sealed class SettlementWindowA : Window { public override void DoWindowContents(UnityEngine.Rect inRect) { } }
    private sealed class SettlementWindowB : Window { public override void DoWindowContents(UnityEngine.Rect inRect) { } }

    private static void WindowSettlementCancelAndPin()
    {
        var roleProp = typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.Role), All)!;
        var hostServerProp = typeof(RimCoopSession).GetProperty(nameof(RimCoopSession.HostServer), All)!;
        var hostHsField = typeof(RimCoopSession).GetField("_hostHandshake", All)!;
        var oldRole = RimCoopSession.Role;
        var oldHostServer = RimCoopSession.HostServer;
        var oldHostHs = hostHsField.GetValue(null);
        var map = Bare<Map>();
        map.uniqueID = 41;
        int commitsA = 0, cancelsA = 0, commitsB = 0;
        bool acceptB = false;
        var customResources = new[] { new TransactionResource("custom.wallet", 99) };
        var hostBind = typeof(WindowSettlementSession).GetMethod("HostBind", All)!;
        var hostCancel = typeof(WindowSettlementSession).GetMethod("HostCancel", All)!;
        var hostConfirm = typeof(WindowSettlementSession).GetMethod("HostConfirm", All)!;
        var resourcesMethod = typeof(WindowSettlementSession).GetMethod("Resources", All)!;
        try
        {
            WindowSettlementSession.ResetForTests();
            roleProp.SetValue(null, RimCoopRole.Host);
            hostServerProp.SetValue(null, Bare<RimCoop.Net.StreamHostServer>());
            hostHsField.SetValue(null, new RimCoop.Net.HostHandshakeCoordinator(Guid.NewGuid(), 505L, Mods));
            WindowSettlementSession.Register<SettlementWindowA>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => null,
                (_, _, s) => s.SourceThingId == 10,
                commit: (_, _, _) => { commitsA++; return HostInteractionBus.Outcome.Done; },
                nativeCloseHandled: true,
                onCancel: (_, _, _) => { cancelsA++; return HostInteractionBus.Outcome.Done; },
                resources: (_, _, _) => customResources);
            WindowSettlementSession.Register<SettlementWindowB>(
                WindowSettlementSemantics.ConfirmOnly,
                _ => null,
                (_, _, s) => acceptB && s.SourceThingId == 10,
                commit: (_, _, _) => { commitsB++; return HostInteractionBus.Outcome.Done; },
                nativeCloseHandled: true);

            string corr1 = Guid.NewGuid().ToString("N");
            var bindOrder1 = new InteractionOrder("window.bind", 41, 7, 10, 0, 1, corr1);
            var bindOut1 = (HostInteractionBus.Outcome)hostBind.Invoke(null, [3, map, bindOrder1])!;
            Require(bindOut1.Accepted, "first window bind failed");
            Guid op1 = WindowSettlementSession.ResolveOperationId(3, bindOrder1);
            Require(op1 != Guid.Empty, "bound operation id missing");

            var cancelOrder = new InteractionOrder("window.cancel", 41, 7, 10, 0, 1, op1.ToString("N"));
            var claimed = (TransactionResource[])resourcesMethod.Invoke(null, [3, map, cancelOrder])!;
            Require(claimed.Length == 1 && claimed[0] == customResources[0], "provider-declared resources were ignored");

            // Enabling a second matching provider after bind must not steal or make the bound session ambiguous.
            acceptB = true;
            var cancelOut = (HostInteractionBus.Outcome)hostCancel.Invoke(null, [3, map, cancelOrder])!;
            Require(cancelOut.Accepted && commitsA == 0 && commitsB == 0 && cancelsA == 1,
                $"cancel invoked commit or lost pinned provider (commitsA={commitsA}, commitsB={commitsB}, cancelsA={cancelsA})");

            // Confirm on a newly bound session still pins uniquely when only one provider matches at bind time.
            acceptB = false;
            string corr2 = Guid.NewGuid().ToString("N");
            var bindOrder2 = new InteractionOrder("window.bind", 41, 7, 10, 0, 2, corr2);
            Require(((HostInteractionBus.Outcome)hostBind.Invoke(null, [3, map, bindOrder2])!).Accepted, "second bind failed");
            Guid op2 = WindowSettlementSession.ResolveOperationId(3, bindOrder2);
            acceptB = true;
            var confirmOrder = new InteractionOrder("window.confirm", 41, 7, 10, 0, 2, op2.ToString("N"));
            Require(((HostInteractionBus.Outcome)hostConfirm.Invoke(null, [3, map, confirmOrder])!).Accepted &&
                commitsA == 1 && commitsB == 0, "confirm did not dispatch to pinned provider");
        }
        finally
        {
            WindowSettlementSession.ResetForTests();
            roleProp.SetValue(null, oldRole);
            hostServerProp.SetValue(null, oldHostServer);
            hostHsField.SetValue(null, oldHostHs);
        }
    }

    private static void CargoManifestWireLimit()
    {
        typeof(UniversalTransferableRelay).GetMethod("EnsureCargoTransactions", All)!.Invoke(null, null);
        string packed = string.Join(";", Enumerable.Range(1000, 20).Select(id => $"{id}:5"));
        Require(CargoRequestCodec.TryOrder("transferable.cargo.map", 3, "TestMod.Dialog_MultiCargoTransfer",
            "TryAccept", [4001], ["TestMod.CompCustomCargo#1"], packed, 77, out var order),
            "realistic cargo manifest rejected by CargoRequestCodec");
        Require(order.Key.Length > HostInteractionBus.StandardKeyLimit && order.Key.Length <= HostInteractionBus.DraftKeyLimit,
            "manifest test did not exercise >160 byte key range");
        byte[] wire = HostInteractionBus.Encode(12, order);
        Require(HostInteractionBus.TryRead(wire, out long req, out var decoded) && req == 12 && decoded == order,
            "HostInteractionBus rejected CargoRequestCodec order");
        Require(CargoRequestCodec.TryRead(decoded, false, 77, out var parsed) && parsed.Packed == packed,
            "CargoRequestCodec failed roundtrip");

        string oversized = new string('x', 2049);
        Require(!CargoRequestCodec.TryOrder("transferable.cargo.map", 3, "W", "M", [1], [""], oversized, 77, out _),
            "oversized packed manifest was accepted");
    }

    private sealed class RetireProbeDef : Def { }
    private sealed class RetireProbeHolder
    {
        public RetireProbeDef? Primary;
        public RetireProbeDef? UnrelatedNull;
    }

    private static void DynamicDefPreflightAndRollback()
    {
        var prevRoots = DynamicDefinitionLifecycle.ComponentRoots;
        var prevPawnMigrate = DynamicDefinitionLifecycle.MigratePawnReferences;
        var prevPawnResolver = DynamicDefinitionLifecycle.PawnResolver;
        try
        {
            DynamicDefinitionLifecycle.ClearOwnership();
            DynamicDefinitionProvider.RegisterProvider(typeof(RetireProbeDef), () => new RetireProbeDef());
            var def = new RetireProbeDef { defName = "MultiCap_RetireRollback", label = "probe" };
            var holder = new RetireProbeHolder { Primary = def, UnrelatedNull = null };
            DynamicDefinitionLifecycle.ComponentRoots = () => [holder];
            DynamicDefinitionLifecycle.MigratePawnReferences = (_, _) => { };
            DynamicDefinitionLifecycle.PawnResolver = () => null;

            string key = DynamicDefinitionProvider.StableKey(typeof(RetireProbeDef).FullName!, def.defName);
            DynamicDefinitionLifecycle.ObserveCandidate(def, key, "owner-a");
            Require(DynamicDefinitionLifecycle.TryCommit(null, def, "owner-a"), "setup commit failed");

            // Retire fails during applyReferences -> rollback must restore Primary and leave UnrelatedNull == null!
            bool retired = DynamicDefinitionLifecycle.TryCommitBatch(
                [new DynamicDefinitionLifecycle.DynamicDefinitionMigration(key, "owner-a", def, null)],
                [],
                () => false);
            Require(!retired, "failing retirement unexpectedly committed");
            Require(ReferenceEquals(holder.Primary, def), "retirement rollback did not restore primary reference");
            Require(holder.UnrelatedNull == null, "retirement rollback polluted an unrelated null field");
        }
        finally
        {
            DynamicDefinitionLifecycle.ClearOwnership();
            DynamicDefinitionLifecycle.ComponentRoots = prevRoots;
            DynamicDefinitionLifecycle.MigratePawnReferences = prevPawnMigrate;
            DynamicDefinitionLifecycle.PawnResolver = prevPawnResolver;
        }
    }

    private sealed class DualPlayLogEntry : LogEntry
    {
        public string Note = string.Empty;
        public override bool Concerns(Thing t) => false;
        public override IEnumerable<Thing> GetConcerns() => Array.Empty<Thing>();
        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Note, "note", string.Empty);
        }
        protected override string ToGameStringFromPOV_Worker(Thing pov, bool forceLog) => Note;
    }

    private static void MultiPlayLogHooks()
    {
        var prevGame = Current.Game;
        const string hookA = "MultiProviderChecks.PlayLog.A";
        const string hookB = "MultiProviderChecks.PlayLog.B";
        string gotA = string.Empty, gotB = string.Empty;
        try
        {
            var hostEntry = Bare<DualPlayLogEntry>();
            hostEntry.Note = "shared-entry";
            typeof(LogEntry).GetField("logID", All)!.SetValue(hostEntry, 9401);
            typeof(LogEntry).GetField("ticksAbs", All)!.SetValue(hostEntry, 360900);

            WorldEventSync.RegisterPlayLogHooks(hookA,
                beforeHostPublish: e => e is DualPlayLogEntry ? "alpha:payload" : null,
                beforeClientAdd: (_, meta, _) => gotA = meta);
            WorldEventSync.RegisterPlayLogHooks(hookB,
                beforeHostPublish: e => e is DualPlayLogEntry ? "beta:payload" : null,
                beforeClientAdd: (_, meta, _) => gotB = meta);

            Require(WorldEventSync.TryBuildPlayLogEntryMessage(hostEntry, 77L, 2100, out var msg),
                "multi-hook playlog build failed");
            var clientGame = Bare<Game>();
            clientGame.playLog = new PlayLog();
            clientGame.tickManager = new TickManager();
            clientGame.uniqueIDsManager = new UniqueIDsManager();
            typeof(Game).GetField("maps", All)!.SetValue(clientGame, new List<Map>());
            typeof(Game).GetField("currentMapIndex", All)!.SetValue(clientGame, (sbyte)-1);
            Current.Game = clientGame;

            Require(WorldEventSync.ApplyPlayLogEntryAddedOnClient(msg), "multi-hook playlog apply failed");
            Require(gotA == "alpha:payload" && gotB == "beta:payload",
                $"second playlog hook lost metadata (gotA='{gotA}', gotB='{gotB}')");
        }
        finally
        {
            WorldEventSync.UnregisterPlayLogHooks(hookA);
            WorldEventSync.UnregisterPlayLogHooks(hookB);
            Current.Game = prevGame;
        }
    }

    private sealed class SharedPawnVisualComp : ThingComp { }

    private static void PawnVisualMultiChannel()
    {
        const ushort ch1 = 58130;
        const ushort ch2 = 58131;
        var pawn = Bare<Pawn>();
        var comp = new SharedPawnVisualComp { parent = pawn };
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, new List<ThingComp> { comp });
        int delta1 = -1, delta2 = -1;
        try
        {
            PawnVisualRegistry.RegisterHostDriven(ch1, 1, typeof(SharedPawnVisualComp), _ => [1], (_, _, dt) => { delta1 = dt; return true; });
            PawnVisualRegistry.RegisterHostDriven(ch2, 1, typeof(SharedPawnVisualComp), _ => [2], (_, _, dt) => { delta2 = dt; return true; });
            var captured = PawnVisualRegistry.Capture(pawn);
            Require(captured != null && captured.Id == ch1 && captured.Next != null && captured.Next.Id == ch2,
                "two host-driven channels on the same ThingComp did not both capture");

            PawnVisualRegistry.Apply(pawn, new VisualChannel(ch1, 1, [1]), 10);
            PawnVisualRegistry.Apply(pawn, new VisualChannel(ch2, 1, [2]), 10);
            PawnVisualRegistry.Apply(pawn, new VisualChannel(ch1, 1, [1]), 14);
            PawnVisualRegistry.Apply(pawn, new VisualChannel(ch2, 1, [2]), 16);
            Require(delta1 == 4 && delta2 == 6, $"channels shared playback clock (delta1={delta1}, delta2={delta2})");
        }
        finally
        {
            PawnVisualRegistry.UnregisterHostDriven(ch1);
            PawnVisualRegistry.UnregisterHostDriven(ch2);
            PawnVisualRegistry.Reset();
        }
    }
}
