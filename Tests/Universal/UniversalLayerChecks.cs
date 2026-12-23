using System.Reflection;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using Verse;
using static OfflineSession;

internal static class UniversalLayerChecks
{
    internal static void Run(Action<string, Action> run)
    {
        run("UniversalLayers_AtomicResourceClaims", ResourceClaims);
        run("UniversalLayers_MultiPeerDelayedAndReset", Delayed);
        run("UniversalLayers_RuntimeProviderLifecycle", Runtime);
        run("UniversalLayers_CapabilityEvidenceAndNoUserCode", Scan);
    }

    private static void ResourceClaims()
    {
        var coordinator = new HostTransactionCoordinator();
        var a = TransactionResource.Entity(5);
        var b = new TransactionResource("inventory", 5);
        var c = new TransactionResource("wallet", 1);
        var first = coordinator.Acquire([a, b, a]);
        Require(first != null && coordinator.Count == 2, "keys not deduplicated");
        Require(coordinator.Acquire([c, b]) == null && coordinator.Count == 2, "partial reservation on collision");
        using var other = coordinator.Acquire([c]);
        Require(other != null && coordinator.Count == 3, "unrelated operation blocked");
        Require(coordinator.Acquire([]) == null && coordinator.Acquire([default]) == null &&
            coordinator.Acquire([TransactionResource.Entity(0)]) == null &&
            coordinator.Acquire(Enumerable.Repeat(a, 33).ToArray()) == null, "invalid claim");
        coordinator.Reset();
        using var fresh = coordinator.Acquire([a]);
        first!.Dispose();
        Require(fresh != null && coordinator.Count == 1, "stale release crossed session");
        var shared = b with { Shared = true };
        using var one = coordinator.Acquire([shared, TransactionResource.Entity(11)]);
        using var two = coordinator.Acquire([shared, TransactionResource.Entity(12)]);
        Require(one != null && two != null && coordinator.Acquire([b]) == null, "independent members blocked or parent writable");
        one!.Dispose();
        one.Dispose();
        Require(coordinator.Acquire([b]) == null, "double release removed another reader");
        two!.Dispose();
        using var exclusive = coordinator.Acquire([shared, b, shared]);
        Require(exclusive != null && coordinator.Acquire([shared]) == null, "shared duplicate overrode exclusive");
    }

    private static void Delayed()
    {
        int commits = 0, flushes = 0, receipts = 0;
        bool complete = false;
        var ledger = new InteractionLedger(() => flushes++);
        var member = TransactionResource.Entity(23);
        var source = TransactionResource.Entity(10);
        HostInteractionBus.Outcome Commit() { commits++; return HostInteractionBus.Outcome.Done; }
        void Reply(int peer, long id, InteractionResult status) { receipts++; }
        Require(ledger.Execute(1, 1, 1, [member, source], () =>
        {
            Require(ledger.Execute(2, 2, 1, [source], Commit) == InteractionResult.Rejected, "reentrant conflict");
            return new(true, () => complete, ReleaseTick: 90);
        }) == null, "deferred receipt expected");
        ledger.Pump(70_000, Reply, 10);
        ledger.Disconnect(1);
        Require(ledger.Execute(2, 3, 70_001, [member], Commit) == InteractionResult.Rejected &&
            ledger.Execute(2, 4, 70_002, [source], Commit) == InteractionResult.Rejected &&
            receipts == 1 && commits == 0, "timeout released live timer");
        complete = true;
        ledger.Pump(80_000, Reply, 60);
        Require(receipts == 1 && flushes == 1 && ledger.Count == 0, "late completion did not refresh exactly once");
        try { ledger.Execute(2, 5, 80_001, [source], () => throw new InvalidOperationException("native")); }
        catch (InvalidOperationException ex) when (ex.Message == "native") { }
        Require(ledger.Execute(2, 6, 80_002, [source, member], Commit) == InteractionResult.Complete &&
            commits == 1, "lost reservation or replayed commit");
        Require(ledger.Execute(2, 7, 82_000, [member], () => new(true, () => false, ReleaseTick: 99)) == null,
            "second deferred receipt");
        ledger.Clear();
        Require(ledger.Execute(3, 1, 83_000, [member], Commit) == InteractionResult.Complete, "reset retained locks");
    }

    private sealed class Projection(Map map) : MapComponent(map)
    {
        internal RuntimeSignal[] Samples = [];
        internal int Active;
        public override void ExposeData() { }
    }

    private sealed class ProjectionAdapter(ushort channel, byte version)
        : RuntimePresentation(channel, typeof(Projection), null, version)
    {
        internal override bool OwnsDraws => false;
        protected override void Collect(MapComponent component, List<RuntimeSignal> output)
        {
            foreach (var s in ((Projection)component).Samples)
            {
                if (s.Kind != 1) throw new InvalidDataException("Invalid signal");
                output.Add(s);
                if (output.Count == MapVisualFrame.MaxInstances) break;
            }
        }
        internal override MapVisualPlayback Create(Map map, MapComponent component) => new Player(map, Channel, (Projection)component);
        private sealed class Player(Map owner, ushort wireChannel, Projection target) : Playback(owner, wireChannel)
        {
            protected override bool Valid(RuntimeSignal[] samples) => samples.All(s => s.Kind == 1);
            protected override Action? Attach(RuntimeSignal signal, Thing? actor, Def? definition)
            {
                target.Active++;
                return () => target.Active--;
            }
        }
    }

    private static void Runtime()
    {
        const ushort channel = 51007;
        MapVisualRegistry.Register(new ProjectionAdapter(channel, 2));
        var adapter = MapVisualRegistry.Find(channel, 2)!;
        Require(adapter != null && !MapVisualRegistry.Owns(typeof(Projection)) &&
            MapVisualRegistry.Find(channel, 3) == null, "passive provider swallowed rendering or version mismatch");
        var receiver = new MapVisualReceiver();
        var map = Bare<Map>();
        var host = new Projection(map);
        var mirror = new Projection(map);
        var sample = new RuntimeSignal(1, 4, "charge", 10, 18);
        host.Samples = [sample, sample];
        var body = adapter!.Capture(host);
        bool Apply(long seq, byte[] bytes, Projection target) =>
            receiver.Apply(adapter, target, map, new MapVisualFrame(10, 7, 12, seq, channel, 2, bytes), seq);
        Require(Apply(1, body, mirror) && Apply(2, body, mirror) && mirror.Active == 1, "duplicate projection");
        var bad = body.ToArray();
        bad[2] = 9;
        Require(!Apply(3, bad, mirror) && !Apply(3, body[..^1], mirror) && mirror.Active == 1,
            "invalid kind or truncated frame changed live state");
        var replacement = new Projection(map);
        Require(!Apply(1, body, replacement) && mirror.Active == 1, "old packet evicted current component");
        Require(Apply(4, body, replacement) && mirror.Active == 0 && replacement.Active == 1, "component rebind failed");
        Require(Apply(5, [0, 0], replacement) && replacement.Active == 0, "empty frame retained display");
        Require(Apply(6, body, replacement), "second sample");
        receiver.Expire(3010);
        Require(replacement.Active == 0 && host.Active == 0, "expiration touched wrong component");
        host.Samples = Enumerable.Range(0, 300).Select(n => sample with { Token = n }).ToArray();
        Require(BitConverter.ToUInt16(adapter.Capture(host)) == MapVisualFrame.MaxInstances, "signal count unbounded");
    }

    private static class StaticFixture
    {
        static StaticFixture() => throw new InvalidOperationException("scanner must not run a type initializer");
        public static int Value = 1;
    }

    private static void Scan()
    {
        var scanner = new ModCapabilityScanner();
        var asm = typeof(Projection).Assembly;
        var report = scanner.Scan("test.layers", "Layers", [asm, asm]);
        Require(report.Assemblies == 1 && report.Findings.Any(f => f.Owner == typeof(StaticFixture).FullName &&
            f.Feature == "MutableStatic.Value" && f.Evidence == CapabilityEvidence.Review), "missing static diagnostic");
        Require(report.Findings.Any(f => f.Owner == typeof(Projection).FullName && f.Evidence == CapabilityEvidence.Candidate &&
            f.Feature == "Global.Scribe"), "missing Scribe candidate");
        Require(report.Findings.Any(f => f.Owner == typeof(Projection).FullName && f.Evidence == CapabilityEvidence.Registered &&
            f.Feature.StartsWith("RuntimeState")), "registered provider absent");
        Require(report.Findings.SequenceEqual(scanner.Scan("test.layers", "Layers", [asm]).Findings) &&
            scanner.Scan("empty", "Empty", []).Findings.Length == 0, "unstable report or XML-only false positive");
    }

    internal static void CheckMana(Assembly assembly)
    {
        var report = new ModCapabilityScanner().Scan("JellyCreative.AManaOdyssey", "Mana", [assembly]);
        Require(report.Findings.Any(f => f.Feature == "Transaction.army.store") &&
            report.Findings.Any(f => f.Feature == "Transaction.definition.create") &&
            report.Findings.Any(f => f.Feature == "DynamicDef") &&
            report.Findings.Any(f => f.Feature == "Command" && f.Owner.EndsWith(".Command_Spell")) &&
            !report.Findings.Any(f => f.Feature == "DisabledInput"), "native adapter report inaccurate");
        Console.WriteLine($"Mana scan: {report.Types} types, " +
            string.Join(", ", report.Findings.GroupBy(f => f.Evidence).Select(g => $"{g.Key}={g.Count()}")));
    }
}
