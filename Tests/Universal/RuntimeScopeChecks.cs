using System.Reflection;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

/// <summary>Exercises the real scoped store, provider registry, packet codec and map playback.</summary>
internal static class RuntimeScopeChecks
{
    private const string Shape = "t5.runtime.scope";
    private const ushort FirstChannel = 4800;
    private const ushort SecondChannel = 4801;

    public static void Run(Action<string, Action> run)
    {
        Reset();
        run("ScopedRuntime_CodecAndLegacyCrossProviderIsolation", CodecAndLegacy);
        run("ScopedRuntime_LateExpiryCrossMapAndPlaybackFaults", LateExpiryAndFaults);
        run("ScopedRuntime_FragmentsDuplicatesOlderEpochsAndBudgets", FramesAndFragments);
        run("ScopedRuntime_StreamPumpFailureIsolationAndReconnect", StreamPumpAndIsolation);
        run("ScopedRuntime_AuthenticatedControlAndRequestIsolation", Controls);
        run("ScopedRuntime_AttachmentFailuresAndSessionCleanup", BindingFaults);
    }

    private static void CodecAndLegacy()
    {
        Reset();
        var store = new RuntimePresentationStore();
        using var world = new World(7, 8);
        var cell = Snapshot("cell", "object:11", RuntimePresentationScope.Cell, 7);
        var hud = Snapshot("hud", "global", RuntimePresentationScope.GlobalHud, -1);
        var cross = Snapshot("cell", "object:11", RuntimePresentationScope.CrossMap, 8, content: 2);
        Check(Frame(store, 1, Batch("cell", cell, cross), Batch("hud", hud)) && store.Count == 3 &&
              store.Snapshot(7).Select(s => (s.ProviderId, s.Scope)).SequenceEqual(
                  [("cell", RuntimePresentationScope.Cell), ("cell", RuntimePresentationScope.CrossMap), ("hud", RuntimePresentationScope.GlobalHud)]) &&
              store.Snapshot(8, false).SequenceEqual([cross, hud]) &&
              store.Snapshot(9, false).SequenceEqual([hud]) &&
              store.Snapshot(9).SequenceEqual([cross, hud]),
            "cell/cross-map/global visibility");
        Check(Frame(store, 1, Batch("cell", cell, cross), Batch("hud", hud)) && store.Count == 3, "multiple providers in one frame");
        Check(store.Apply(2, [1, 2, 3], 1, out _, out _) == 1 && store.Apply(1, Encode(2, 1, Batch("cell", cell)), 1, out _, out _) == 1 &&
              !(cell with { ContentVersion = -1 }).IsValid && !Batch("bad", cell with { ObjectEpoch = 0 }).IsValid,
            "malformed data/old epochs rejected without losing valid state");
        Check(!RuntimePresentationCodec.TryEncode(-1, 1, [Batch("cell", cell)], out _) &&
              !Batch("oversize", Snapshot("oversize", "obj", RuntimePresentationScope.GlobalHud, -1, payload: new string('x', 8193))).IsValid,
            "epoch and encoding limits are checked before admission");

        // This is the existing runtime reflection-isolation path from RuntimeRegistry.cs.
        RuntimeStateProviders.EnsurePresentationChannel();
        MapVisualRegistry.Unregister(FirstChannel);
        MapVisualRegistry.Unregister(SecondChannel);
        MapVisualRegistry.ClearFaults();
        RuntimeStateProviders.Register<LegacyContext>("t5.legacy.first", FirstChannel, 1,
            c => c.Signals, (c, s) => s.Actor == 101,
            (c, s, actor) => s.Value == 0 ? null : world.Attach(actor, s.Key));
        RuntimeStateProviders.Register<LegacyContextSecond>("t5.legacy.second", SecondChannel, 2,
            c => c.Signals, (c, s) => s.Actor == 102,
            (c, s, actor) => s.Value == 0 ? null : world.Attach(actor, s.Key));
        var hostA = world.Spawn(7, 101);
        var hostB = world.Spawn(7, 102);
        var clientA = world.Spawn(8, 101);
        var clientB = world.Spawn(8, 102);
        var firstHost = world.Component<LegacyContext>(7);
        var secondHost = world.Component<LegacyContextSecond>(7, second: true);
        firstHost.Signals.Add(new RuntimeSignal(3, 101, "first", 1, 1, Value: 1));
        secondHost.Signals.Add(new RuntimeSignal(3, 102, "second", 1, 1, Value: 1));
        var firstClient = world.Component<LegacyContext>(8);
        var secondClient = world.Component<LegacyContextSecond>(8, second: true);
        var providerA = MapVisualRegistry.Find(FirstChannel, 1)!;
        var providerB = MapVisualRegistry.Find(SecondChannel, 2)!;
        Check(providerA?.Channel == FirstChannel && providerA.Version == 1 &&
              providerB?.Channel == SecondChannel && providerB.Version == 2 &&
              providerA?.Type == typeof(LegacyContext) &&
              providerB?.Type == typeof(LegacyContextSecond) &&
              MapVisualRegistry.All.Count(a => a.Channel is FirstChannel or SecondChannel) == 2,
            "different component type, channel and provider version retain independent ownership " +
            $"(providers=[{string.Join(", ", MapVisualRegistry.All.Select(a => $"{a.Channel}/{a.Version}/{a.Type.FullName}"))}])");
        providerA = providerA ?? throw new MissingMemberException("first registered provider");
        providerB = providerB ?? throw new MissingMemberException("second registered provider");
        var publisher = new MapVisualPublisher();
        Check(firstHost.Signals.Count == 1 && secondHost.Signals.Count == 1 &&
              providerA.Capture(firstHost).Length > 2 && providerB.Capture(secondHost).Length > 2,
            $"both registered adapters capture their own signal list " +
            $"(first={firstHost.Signals.Count}/actor{firstHost.Signals.First().Actor}, " +
            $"second={secondHost.Signals.Count}/actor{secondHost.Signals.First().Actor}, " +
            $"faults={MapVisualRegistry.IsFaulted(FirstChannel)}/{MapVisualRegistry.IsFaulted(SecondChannel)})");
        byte[] packetA = publisher.Sample(providerA, firstHost, 70, 8, 70, 50) ?? throw new Exception("first frame missing");
        byte[] packetB = publisher.Sample(providerB, secondHost, 70, 8, 70, 50) ?? throw new Exception("second frame missing");
        var receiver = new MapVisualReceiver();
        bool decodedA = MapVisualFrame.TryRead(packetA, 70, out var ra);
        bool decodedB = MapVisualFrame.TryRead(packetB, 70, out var rb);
        bool receivedA = decodedA && receiver.Apply(providerA, firstClient, world.Map(8), ra, 50);
        bool receivedB = decodedB && receiver.Apply(providerB, secondClient, world.Map(8), rb, 50);
        Check(receivedA && receivedB &&
              world.Count(clientA, "first") == 1 && world.Count(clientB, "second") == 1 &&
              hostA != clientA && hostB != clientB,
            $"real frames bind to different existing Thing references (decode={decodedA}/{decodedB}, " +
            $"received={receivedA}/{receivedB}, frames={ra.MapId}/{rb.MapId}, maps={world.Map(8).uniqueID}/{(byte)world.Map(8).Index}, " +
            $"clients={firstClient.GetType().Name}/{secondClient.GetType().Name}, " +
            $"counts={world.Count(clientA, "first")}/{world.Count(clientB, "second")}, total={world.Total}");
        Check(!receiver.Apply(providerA, firstClient, world.Map(8), ra with { Body = [1, 0] }, 51) &&
              world.Count(clientA, "first") == 1 && world.Count(clientB, "second") == 1,
            "malformed client packet cannot erase another provider binding");
        receiver.Reset();
        MapVisualRegistry.SetFaulted(SecondChannel, true);
        publisher.Sample(providerB, secondHost, 70, 7, 71, 51);
        Check(MapVisualRegistry.Find(SecondChannel, 2) != null && MapVisualRegistry.Find(FirstChannel, 1) != null &&
              MapVisualRegistry.Unregister(SecondChannel), "second channel unregister is isolated");
        Check(world.Total == 0 && store.Count == 3, "legacy clear is separate from scoped state");
        Check(Throws<ArgumentException>(() => RuntimeStateProviders.Register<LegacyContext>("t5.duplicate", FirstChannel, 2,
            c => c.Signals, (c, s) => true, (c, s, a) => null)), "channel/schema duplicate is rejected");
        Check(MapVisualRegistry.Unregister(FirstChannel) && !MapVisualRegistry.Unregister(FirstChannel) &&
              MapVisualRegistry.Find(FirstChannel, 1) == null,
            "unregister and fault ownership are independent");
        store.Clear();
        MapVisualRegistry.ClearFaults();
    }

    private static void LateExpiryAndFaults()
    {
        var (store, world, install) = Store(7, 8);
        using var _ = install;
        using var maps = world;
        var cell = Probe.Add(store, world, "cell");
        var hud = Probe.Add(store, world, "hud");
        var initial = Snapshot("cell", "entity:11", RuntimePresentationScope.Cell, 7, expiry: 40);
        Check(Frame(store, 1, Batch("cell", initial), Batch("hud", Snapshot("hud", "global", RuntimePresentationScope.GlobalHud, -1))) &&
              cell.Attempts == 1 && cell.Bindings == 0 && hud.Bindings == 1, "late entity does not block global playback");
        store.Prune(0);
        Check(store.Count == 2 && world.Total == 1, "unresolved view retained for bounded retry");
        var actor = world.Spawn(7, 11);
        store.Prune(1);
        Check(cell.Bindings == 1 && cell.Attempts == 3 && world.Count(actor, "legacy") == 1,
            "late Thing is resolved by actual map lister lookup");
        Check(Frame(store, 1, Batch("cell", initial)) && cell.Bindings == 1,
            "complete duplicate does not rebuild");
        Check(Frame(store, 1, Batch("cell", 2, initial with { ContentVersion = 2 })) && cell.Bindings == 2 && cell.Detaches == 1 &&
              world.Count(actor, "legacy") == 1, "changed content replaces only its compatible visual attachment");
        Check(Frame(store, 1, Batch("cell", 3, initial with { ObjectEpoch = 2, Payload = "new" })) &&
              cell.Bindings == 3 && cell.Detaches == 2 && world.Count(actor, "new") == 1, "old object epoch detaches before rebind");
        Check(Frame(store, 1, Batch("cell", initial)) && store.Snapshot(7).Single(s => s.ProviderId == "cell").ObjectEpoch == 2, "older duplicate is rejected");
        world.Despawn(actor);
        var replacement = world.Spawn(7, 11);
        store.Prune(3);
        Check(cell.Bindings == 4 && cell.Detaches == 3 && world.Count(replacement, "new") == 1 && !ReferenceEquals(actor, replacement),
            "same ID but different real reference is an independent binding");
        store.Prune(39);
        Check(store.Count == 2 && cell.Detaches == 3, "not expired early");
        store.Prune(40);
        Check(store.Count == 1 && cell.Detaches == 4 && world.Total == 1 && hud.Detaches == 0, "age cleanup preserves HUD");
        var cross = Probe.Add(store, world, "cross");
        var remote = world.Spawn(8, 42);
        Check(Frame(store, 1, Batch("cross", Snapshot("cross", "entity:42", RuntimePresentationScope.CrossMap, 8))) &&
              cross.Bindings == 1 && world.Count(remote, "legacy") == 1, "cross-map state resolves its own map");
        store.RemoveMap(8);
        Check(cross.Detaches == 1 && world.Count(remote, "legacy") == 0 && hud.Detaches == 0, "map removal only removes matching maps");
        world.Spawn(8, 42);
        store.Prune(99);
        Check(cross.Bindings == 1, "removed map cannot inherit another current map");
        store.Clear();
        Check(store.Count == 0 && store.Attachments() == 0 && world.Total == 0 && hud.Detaches == 1, "clear drains real attachments");
    }

    private static void FramesAndFragments()
    {
        var store = new RuntimePresentationStore();
        var groups = Enumerable.Range(1, 36).Select(i => Batch("p" + i,
            Snapshot("p" + i, "o" + i, RuntimePresentationScope.GlobalHud, -1, payload: new string('x', 600)))).ToArray();
        Check(RuntimePresentationCodec.TryEncode(8, 33, groups, out var bytes) && bytes.Length > 4096, "real payload above fragment threshold");
        int split = bytes.Length / 2;
        Check(store.ApplyFragment(8, 44, 2, 0, bytes[..split], 1) == 0 &&
              store.ApplyFragment(8, 44, 2, 0, bytes[..split], 2) == 1 && store.Count == 0 &&
              store.ApplyFragment(8, 44, 2, 1, bytes[split..], 3) == 0 && store.Count == 36 &&
              store.ApplyFragment(8, 44, 2, 1, bytes[split..], 4) == 1, "fragment reassembly/admission is atomic");
        var malformed = (byte[])bytes.Clone();
        malformed[2] = 88; // Invalid wire magic: malformed content must never be replayed.
        int oldEpoch = store.ApplyFragment(7, 60, 1, 0, bytes, 6);
        int badFirst = store.ApplyFragment(8, 45, 2, 0, malformed[..split], 5);
        int badSecond = store.ApplyFragment(8, 45, 2, 1, malformed[split..], 6);
        int badIndex = store.ApplyFragment(8, 46, 2, 2, bytes[split..], 7);
        Check(oldEpoch == 1 && badFirst == 0 && badSecond == 1 && badIndex == 1 && store.Count == 36,
            $"old/invalid fragments rejected: old={oldEpoch} first={badFirst} second={badSecond} index={badIndex}");
        Check(store.Prune(10_004) == 0 && store.Prune(-1) == 0, "negative time/no-session prune does not admit stale objects");
        store.RemoveMap(0);
        Check(store.Count == 36, "map removal cannot evict global HUD with ID -1");
        store.Clear();
        Check(store.Count == 0 && store.Prune(22_000) == 0, "cleanup clears fragment storage");
    }

    private static void StreamPumpAndIsolation()
    {
        Reset();
        using var host = new HostScope(50);
        var (store, world, install) = Store(80);
        using var _ = install;
        using var maps = world;
        var actor = world.Spawn(80, 91);
        var healthy = new Provider(world, "pump.healthy", "entity:91", RuntimePresentationScope.Cell, 80);
        var failing = new Provider(world, "pump.fault", "entity:91", RuntimePresentationScope.Cell, 80);
        var hud = new Provider(world, "pump.hud", "global", RuntimePresentationScope.GlobalHud, -1);
        var transport = new Transport(host);
        using var subscriptions = new Cleanup(transport.Dispose, () =>
        {
            host.Dispose();
            foreach (var p in new[] { healthy, failing, hud }) RuntimeStateProviders.Unregister(p.ProviderId);
            RuntimeStateProviders.DisconnectScopedPresentation();
        });
        Check(RuntimeStateProviders.Register(healthy) && RuntimeStateProviders.Register(failing) && RuntimeStateProviders.Register(hud),
            "real provider registrations own corresponding playback registrations");
        host.Tick(1000);
        Check(healthy.Captures == 1 && failing.Captures == 1 && hud.Captures == 1 && store.Count == 3 &&
              world.Count(actor, "pump.healthy.legacy") == 1, "NetworkPumped publishes encoded frames through CustomModSync router");
        failing.ThrowCapture = true;
        host.Tick(2000);
        Check(!RuntimeStateProviders.Unregister(failing.ProviderId) && store.Count == 2 && healthy.Detaches == 0 &&
              world.Count(actor, "pump.healthy.legacy") == 1, "capture fault retires only its provider");
        int before = healthy.Captures;
        int beforeFrames = transport.PublishedFrames;
        host.Tick(3000);
        Check(healthy.Captures == before + 1 && transport.PublishedFrames == beforeFrames && store.Count == 2,
            "unchanged complete frame neither emits nor binds twice");
        healthy.Next("next");
        host.Tick(4000);
        Check(healthy.Bindings == 2 && healthy.Detaches == 1 && world.Count(actor, "pump.healthy.next") == 1,
            "provider generation changes existing visual in place");
        host.Stop();
        host.Tick(5000);
        Check(healthy.Captures == before + 2 && store.Count == 0 && world.Total == 0, "offline pump and disconnect do not reaply or retain state");
        host.Start(51);
        var late = new Provider(world, "pump.late", "global", RuntimePresentationScope.GlobalHud, -1);
        Check(RuntimeStateProviders.Register(late), "late provider registration");
        RuntimeStateProviders.RepublishScoped(5100);
        Check(late.Emitted == 1 && store.HostEpoch == host.Epoch && store.Snapshot(-1).Any(s => s.ProviderId == "pump.late"), "late joiner receives replay in new host epoch");
        host.Start(52);
        transport.Flags(false, false);
        RuntimeStateProviders.RepublishScoped(5200);
        Check(store.HostEpoch == 0 && store.Count == 0 && world.Total == 0 && late.Emitted == 2,
            $"a real host session reset is retained until an unready client can admit another epoch " +
            $"(epoch={store.HostEpoch}/{host.Epoch}, count={store.Count}, total={world.Total}, emitted={late.Emitted})");
        healthy.Next("after-reconnect");
        transport.Flags(true, true);
        RuntimeStateProviders.RepublishScoped(5300);
        host.Tick(5400);
        Check(late.Captures >= 3 && healthy.Captures >= before + 3 && store.HostEpoch == host.Epoch &&
              store.Snapshot(-1).Any(s => s.ProviderId == "pump.late") &&
              world.Count(actor, "pump.healthy.after-reconnect") == 1 && world.Total == 3,
            "ready live client can capture/replay without false transport lifetime");
        host.Stop();
        Check(store.Count == 0 && store.Attachments() == 0, "final session disconnect drains complete lifecycle");
    }

    private static void Controls()
    {
        Reset();
        using var host = new HostScope(80);
        var (store, world, install) = Store();
        using var _ = install;
        using var ownerWorld = world;
        using var transport = new Transport(host, controlRouting: true);
        var owner = new Provider(world, "control.owner", "focus", RuntimePresentationScope.GlobalHud, -1);
        int calls = 0;
        string? observed = null;
        Check(RuntimeStateProviders.Register(owner, c =>
        {
            calls++;
            owner.LastArgument = c.Argument;
            observed = host.Session(c.PeerId)?.PlayerName;
        }), "production control handler registration");
        host.Tick(1000);
        Check(store.Count == 1, "live presentation is admitted before issuing control");
        RuntimePresentationControlView Current(RuntimePresentationControlView previous) => previous with
        { RunId = (long)(typeof(RuntimePresentationStore).GetMethod("ActiveRunId", OfflineSession.All)!.Invoke(store, [owner.ProviderId]) ?? 0) };
        host.Authenticate(7, "controller");
        GrantControl(7);
        var view = new RuntimePresentationControlView(7, host.Epoch, 1, host.Session(7)!.ClientNonce,
            Shape, RuntimePresentationCodec.Version, owner.ProviderId, "focus", RuntimePresentationScope.GlobalHud, -1,
            1, 1, "set", "focus");
        Check(transport.Control(Current(view)) && calls == 1 && observed == "controller" && owner.LastArgument == "focus",
            $"authenticated peer matches live nonce and current presentation (calls={calls}, observed={observed}, " +
            $"arg={owner.LastArgument}, epoch={host.Epoch}/{store.HostEpoch}/{RimCoopSession.HostEpoch}/{UniversalIntentRouter.Shared.ActiveHostEpoch}, " +
            $"has={store.HasCurrent(Current(view), 1000)}, peer={host.Session(7)?.ClientNonce}, viewNonce={Current(view).ConnectionNonce}, " +
            $"run={Current(view).RunId}, permission={PeerPermissionManager.Shared.CanControl(7)}, " +
            $"states={string.Join(";", store.Snapshot().Select(s => $"{s.ProviderId}/{s.ObjectEpoch}/{s.ContentVersion}"))}");
        Check(transport.ReplayControl() && calls == 1, "router duplicates cannot execute control twice");
        host.Authenticate(8, "other");
        GrantControl(8);
        var bad = new RuntimePresentationControlView(8, host.Epoch, 1, host.Session(7)!.ClientNonce,
            Shape, RuntimePresentationCodec.Version, owner.ProviderId, "focus", RuntimePresentationScope.GlobalHud, -1,
            1, 1, "set view", "other");
        bad = Current(bad);
        Check(transport.Control(bad) && calls == 1, "wire acceptance is separate from wrong peer/nonce authorization");
        host.DisconnectPeer(7);
        Check(!transport.Control(view) && calls == 1 && owner.LastArgument == "focus",
            "offline nonce no longer grants control");
        host.Authenticate(9, "read-only");
        PeerPermissionManager.Shared.RegisterPeer(9, PeerPermissions.Spectator);
        var forbidden = view with { PeerId = 9, ConnectionNonce = host.Session(9)!.ClientNonce };
        forbidden = Current(forbidden);
        Check(transport.Control(forbidden) && calls == 1,
            "wire may be accepted but the real permission ledger must reject a non-control peer");
        GrantControl(9);
        Check(transport.Control(forbidden) && calls == 2 && owner.LastArgument == "focus",
            "fresh nonce/new identity does not inherit old peer authority");
        var missing = forbidden with { ProviderId = "control.missing", Action = "erase" };
        Check(!transport.Control(missing) && calls == 2, "unknown provider is rejected before routing and cannot execute a fallback owner");
        var old = forbidden with { ObjectEpoch = 99 };
        Check(!transport.Control(old) && calls == 2, "old presented object cannot issue control");
        RuntimeStateProviders.Unregister(owner.ProviderId);
        Check(!RuntimeStateProviders.Unregister(owner.ProviderId), "control provider removal is idempotent");
    }

    private static void BindingFaults()
    {
        var (store, world, install) = Store(80, 90);
        using var _ = install;
        using var maps = world;
        var actor = world.Spawn(80, 810);
        var good = Probe.Add(store, world, "good");
        var bad = Probe.Add(store, world, "bad");
        var failure = Probe.Add(store, world, "resolve");
        failure.ThrowResolve = true;
        Check(Frame(store, 90, Batch("good", Snapshot("good", "entity:810", RuntimePresentationScope.Cell, 80)),
            Batch("bad", Snapshot("bad", "entity:810", RuntimePresentationScope.Cell, 80)),
            Batch("resolve", Snapshot("resolve", "entity:810", RuntimePresentationScope.Cell, 80))) &&
              good.Bindings == 1 && bad.Bindings == 1 && failure.Attempts == 1, "resolve failure isolated");
        good.ThrowAttach = true;
        bool goodChanged = Frame(store, 90,
            Batch("good", 2, Snapshot("good", "entity:810", RuntimePresentationScope.Cell, 80, content: 2)),
            Batch("bad", Snapshot("bad", "entity:810", RuntimePresentationScope.Cell, 80)));
        Check(goodChanged && good.Detaches == 1 && bad.Detaches == 0 && world.Count(actor, "legacy") == 1 &&
              store.CanRegister(new Probe.Player(good, "good")) && !store.CanRegister(new Probe.Player(bad, "bad")),
            $"failed bind retires its own registration, not an unrelated provider (changed={goodChanged}, good={good.Detaches}, bad={bad.Detaches}, total={world.Total}, after-good={store.CanRegister(new Probe.Player(good, "good"))}, after-bad={store.CanRegister(new Probe.Player(bad, "bad"))}, good-fault={SyncFaultTracker.GetSiteCount(good.FaultKey)}, bad-fault={SyncFaultTracker.GetSiteCount(bad.FaultKey)}, " +
            $"attempts={good.Attempts}/{bad.Attempts}, bindings={good.Bindings}/{bad.Bindings}, " +
            $"actor={actor.Spawned}@{actor.Map?.uniqueID}, resolved-good={ReferenceEquals(good.Resolve(store.Snapshot(80, false).First(s => s.ProviderId == "good")), actor)}, " +
            $"states=[{string.Join(";", store.Snapshot().Select(s => $"{s.ProviderId}/{s.Payload}/{s.MapId}"))}])");
        bad.ThrowAttach = true;
        Check(Frame(store, 90, Batch("bad", 2, Snapshot("bad", "entity:810", RuntimePresentationScope.Cell, 80, content: 2))) &&
              bad.Detaches == 1 && world.Total == 0, "failed display catches up to host absence");
        store.Clear();
        var disposing = Probe.Add(store, world, "detach");
        Check(Frame(store, 90, Batch("detach", Snapshot("detach", "entity:810", RuntimePresentationScope.Cell, 80)))
            && disposing.Bindings == 1, "live attachment before teardown");
        disposing.ThrowDispose = true;
        long faults = SyncFaultTracker.GetSiteCount(disposing.FaultKey);
        store.Clear();
        Check(store.Count == 0 && store.Attachments() == 0 && world.Total == 0 && disposing.Detaches == 1 &&
            SyncFaultTracker.GetSiteCount(disposing.FaultKey) > faults,
            "detach faults are recorded without retaining any next generation");
    }

    private sealed class Provider(World world, string id, string objectId, RuntimePresentationScope scope, int map)
        : IRuntimePresentationProvider, IRuntimePresentationPlayback
    {
        public string ProviderId => id;
        public string ShapeId => Shape;
        public int ShapeVersion => RuntimePresentationCodec.Version;
        public int Captures { get; private set; }
        public int Emitted { get; private set; }
        public int Bindings => Probe.Bindings;
        public int Detaches => Probe.Detaches;
        public bool ThrowCapture { get; set; }
        public string? LastArgument { get; set; }
        private long epoch = 1;
        private string payload = "legacy";
        private readonly Probe Probe = new(world, id);
        public RuntimePresentationBatch CaptureMainThread(long nowMs)
        {
            Captures++;
            if (ThrowCapture) throw new InvalidOperationException("capture fault");
            Emitted++;
            return new RuntimePresentationBatch(Shape, 1, id, epoch, [Snapshot(id, objectId, scope, map, epoch, epoch, id + "." + payload)]);
        }
        public void Next(string next) { epoch++; payload = next; }
        public object? ResolveMainThread(RuntimePresentationSnapshot state) => Probe.Resolve(state);
        public Action? AttachMainThread(RuntimePresentationSnapshot state, object? target) => Probe.Attach(state, target);
    }

    private sealed class Probe(World world, string id)
    {
        internal int Attempts { get; private set; }
        internal int Bindings { get; private set; }
        internal int Detaches { get; set; }
        internal bool ThrowResolve, ThrowAttach, ThrowDispose;
        internal string FaultKey => "RuntimeState.Playback." + id;
        internal object? Resolve(RuntimePresentationSnapshot state)
        {
            Attempts++;
            if (ThrowResolve) throw new InvalidDataException("target resolve");
            if (!state.ObjectId.StartsWith("entity:", StringComparison.Ordinal)) return null;
            var map = EntityLookup.FindMap(state.MapId);
            return EntityLookup.FindThingOnMap(map, int.Parse(state.ObjectId.AsSpan(7))) is { Spawned: true } target && target.Map == map
                ? target : null;
        }
        internal Action? Attach(RuntimePresentationSnapshot state, object? target)
        {
            if (state.ObjectId.StartsWith("entity:", StringComparison.Ordinal) && target is not Thing) return null;
            if (ThrowAttach) throw new InvalidOperationException("test bind failure");
            Bindings++;
            string content = state.Payload;
            var detach = world.Attach(target as Thing, content);
            return () => { try { if (ThrowDispose) throw new InvalidOperationException("detach fault"); } finally { Detaches++; detach(); } };
        }
        internal static Probe Add(RuntimePresentationStore store, World world, string id)
        {
            var probe = new Probe(world, id);
            Check(store.RegisterPlayback(new Player(probe, id)), "register actual playback " + id);
            return probe;
        }
        internal sealed class Player(Probe probe, string id) : IRuntimePresentationPlayback
        {
            public string ShapeId => Shape;
            public int ShapeVersion => RuntimePresentationCodec.Version;
            public string ProviderId => id;
            public object? ResolveMainThread(RuntimePresentationSnapshot state) => probe.Resolve(state);
            public Action? AttachMainThread(RuntimePresentationSnapshot state, object? target) => probe.Attach(state, target);
        }
    }

    private static (RuntimePresentationStore Store, World World, IDisposable Install) Store(params int[] maps)
    {
        var world = new World(maps);
        var store = RuntimePresentation.Scoped;
        store.Reset();
        return (store, world, new Cleanup(store.Reset));
    }
    private static RuntimePresentationBatch Batch(string id, params RuntimePresentationSnapshot[] states) => Batch(id, 1, states);
    private static RuntimePresentationBatch Batch(string id, long providerEpoch, params RuntimePresentationSnapshot[] states) => new(Shape, 1, id, providerEpoch, states);
    private static RuntimePresentationSnapshot Snapshot(string id, string objectId, RuntimePresentationScope scope, int map,
        long epoch = 1, long content = 1, string payload = "legacy", long expiry = 0) =>
        new(Shape, 1, id, objectId, scope, epoch, content, expiry, map, payload);
    private static byte[] Encode(long epoch, long now, params RuntimePresentationBatch[] batches)
    {
        Check(RuntimePresentationCodec.TryEncode(epoch, now, batches, out var bytes), "wire fixture encodes");
        return bytes;
    }
    private static bool Frame(RuntimePresentationStore s, long epoch, params RuntimePresentationBatch[] b) => s.Apply(epoch, Encode(epoch, 1, b), 1, out _, out _) == 0;
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static bool Throws<T>(Action action) where T : Exception { try { action(); return false; } catch (T) { return true; } }
    private static int Attachments(this RuntimePresentationStore store) =>
        ((System.Collections.ICollection)typeof(RuntimePresentationStore).GetField("attachments", OfflineSession.All)!
            .GetValue(store)!).Count;
    private static void GrantControl(int peerId) =>
        PeerPermissionManager.Shared.RegisterPeer(peerId, PeerPermissions.Default);
    private static void Reset()
    {
        RuntimeStateProviders.ResetScopedPresentation();
        FeatureFaultRegistry.Shared.Reset();
        PeerPermissionManager.Shared.Reset();
    }

    private class LegacyContext(Map map) : MapComponent(map)
    {
        internal List<RuntimeSignal> Signals { get; } = [];
    }

    private sealed class LegacyContextSecond(Map map) : MapComponent(map)
    {
        internal List<RuntimeSignal> Signals { get; } = [];
    }

    private sealed class World : IDisposable
    {
        private readonly Game? previous;
        private readonly Dictionary<int, Map> maps = [];
        private readonly Dictionary<(int, bool), MapComponent> components = [];
        private readonly HashSet<Visual> visuals = [];
        internal World(params int[] ids)
        {
            previous = Current.Game;
            Current.Game = OfflineSession.Bare<Game>();
            OfflineSession.Set(typeof(Game), "maps", new List<Map>(), Current.Game);
            foreach (int id in ids) Add(id);
        }
        internal Map Map(int id) => maps[id];
        internal int Total => visuals.Count;
        internal int Count(Thing? actor, string payload) => visuals.Count(v => ReferenceEquals(v.Actor, actor) && v.Payload == payload);
        internal Thing? Find(int map, int id) => maps[map].listerThings.AllThings.SingleOrDefault(t => t.thingIDNumber == id);
        internal Thing Spawn(int map, int id)
        {
            var thing = OfflineSession.Bare<Thing>();
            thing.def = new ThingDef { defName = "T5ScopeThing" + id, label = "runtime visual target", thingClass = typeof(Thing), category = ThingCategory.Item, stackLimit = 1 };
            thing.thingIDNumber = id;
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(thing, (sbyte)maps[map].Index);
            maps[map].listerThings.Add(thing);
            return thing;
        }
        internal void Despawn(Thing actor)
        {
            int before = maps.Count(m => m.Value.listerThings.AllThings.Contains(actor));
            Check(before == 1, "real map ownership before despawn");
            actor.Map!.listerThings.Remove(actor);
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(actor, (sbyte)-1);
        }
        internal T Component<T>(int map, bool second = false) where T : MapComponent
        {
            var key = (map, second);
            if (!components.TryGetValue(key, out var value))
            {
                value = (T)Activator.CreateInstance(typeof(T), maps[map])!;
                components.Add(key, value);
                maps[map].components.Add(value);
            }
            return (T)value;
        }
        internal Action Attach(Thing? actor, string payload)
        {
            var visual = new Visual(actor, payload);
            visuals.Add(visual);
            return () => visuals.Remove(visual);
        }
        private void Add(int id)
        {
            var map = OfflineSession.Bare<Map>();
            map.uniqueID = id;
            map.info = new MapInfo { Size = new IntVec3(25, 1, 25) };
            map.cellIndices = new CellIndices(map);
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.components = [];
            Current.Game.Maps.Add(map);
            maps.Add(id, map);
            int index = Current.Game.Maps.Count - 1;
            Current.Game.currentMapIndex = (sbyte)index;
            Check(map.Index == index && map.uniqueID == id, "map registered with real uniqueID and index");
        }
        public void Dispose() { visuals.Clear(); Current.Game = previous; }
        private sealed class Visual(Thing? actor, string payload)
        {
            internal Thing? Actor => actor;
            internal string Payload => payload;
        }
    }

    private sealed class HostScope : IDisposable
    {
        private static readonly FieldInfo LoadedField = typeof(PlayDataLoader).GetField("loadedInt", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException("PlayDataLoader.loadedInt");
        private HostHandshakeCoordinator handshake = null!;
        private readonly bool wasLoaded = PlayDataLoader.Loaded;
        private bool active;
        private readonly ProgramState previousProgramState = Current.ProgramState;
        private readonly List<ModContentPack>? previousRunning;
        private readonly ModContentPack? fixturePack;
        internal HostScope(int epoch)
        {
            LoadedField.SetValue(null, false);
            previousRunning = (List<ModContentPack>?)typeof(LoadedModManager)
                .GetField("runningMods", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            OfflineSession.Set(typeof(LoadedModManager), "runningMods", previousRunning ?? [], null);
            fixturePack = ManifestMod();
            RimCoopSession.InvalidateManifestCache();
            LoadedField.SetValue(null, true);
            Start(epoch);
        }
        internal long Epoch { get; private set; }
        internal void Start(int epoch)
        {
            active = true;
            LoadedField.SetValue(null, false);
            RimCoopSession.StartHost(0, loopbackOnly: true);
            LoadedField.SetValue(null, true);
            Current.ProgramState = ProgramState.Playing;
            handshake = OfflineSession.Read<HostHandshakeCoordinator>(OfflineSession.Session, "_hostHandshake");
            Epoch = handshake.RotateEpoch(epoch);
            UniversalIntentRouter.Shared.BindHostEpoch(Epoch);
            RuntimeStateProviders.ScopedHostEpochForTest = Epoch;
        }
        internal void Tick(long now)
        {
            RuntimeStateProviders.ScopedNowForTest = () => now;
            if (!active) return;
            RimCoopSession.TickNetwork();
        }
        internal void Authenticate(int peerId, string name)
        {
            var hello = new HelloPayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), name, handshake.HostManifest);
            Check(ModManifest.EvaluateCompatibility(handshake.HostManifest, hello.Manifest,
                out _, out _, out var compatibility), "valid external handshake manifest");
            var welcome = handshake.RegisterExternalAuthenticatedPeer(peerId, hello, compatibility, 1000);
            Check(welcome.AssignedPeerId == peerId && welcome.HostEpoch == Epoch, "real coordinator authenticates a valid Hello");
        }
        internal AuthenticatedPeer? Session(int peerId)
        {
            handshake.TryGetAuthenticatedPeer(peerId, out var peer);
            return peer;
        }
        internal void DisconnectPeer(int peerId) => handshake.RemoveExternalAuthenticatedPeer(peerId);
        internal void Stop()
        {
            if (!active) return;
            active = false;
            RuntimeStateProviders.ScopedHostEpochForTest = null;
            RuntimeStateProviders.DisconnectScopedPresentation();
            RimCoopSession.StopAll();
        }
        public void Dispose()
        {
            Stop();
            RuntimeStateProviders.ResetScopedPresentation();
            LoadedField.SetValue(null, wasLoaded);
            Current.ProgramState = previousProgramState;
            RuntimeStateProviders.ScopedNowForTest = null;
            LoadedModManager.RunningModsListForReading?.Remove(fixturePack!);
            if (previousRunning != null)
                OfflineSession.Set(typeof(LoadedModManager), "runningMods", previousRunning, null);
            RimCoopSession.InvalidateManifestCache();
        }

        private static ModContentPack ManifestMod()
        {
            string root = Path.Combine(Path.GetTempPath(), "RimStreamOfflineMods", "Core");
            Directory.CreateDirectory(root);
            var pack = OfflineSession.Bare<ModContentPack>();
            OfflineSession.Set(typeof(ModContentPack), "rootDirInt", new DirectoryInfo(root), pack);
            OfflineSession.Set(typeof(ModContentPack), "packageIdInt", "ludeon.rimworld", pack);
            OfflineSession.Set(typeof(ModContentPack), "packageIdPlayerFacingInt", "Ludeon.RimWorld", pack);
            OfflineSession.Set(typeof(ModContentPack), "nameInt", "Core", pack);
            pack.foldersToLoadDescendingOrder = [root];
            var running = LoadedModManager.RunningModsListForReading
                ?? throw new InvalidOperationException("real isolated mod list is available");
            if (!running.Contains(pack)) running.Add(pack);
            return pack;
        }
    }

    private sealed class Transport : IDisposable
    {
        private readonly HostScope host;
        private readonly bool controlRouting;
        private int currentPeer;
        private bool active = true, ready = true;
        internal int PublishedFrames { get; private set; }
        private byte[]? lastControlFrame;
        private int lastControlPeer;
        internal Transport(HostScope host, bool controlRouting = false)
        {
            this.host = host;
            RuntimeStateProviders.EnsurePresentationChannel();
            this.controlRouting = controlRouting;
            RuntimeStateProviders.ScopedHostCanControlForTest = PeerPermissionManager.Shared.CanControl;
            RuntimeStateProviders.ScopedHostConnectionValidForTest = peer => host.Session(peer) != null;
            RuntimeStateProviders.ScopedConnectionNoncesForTest = peer =>
                host.Session(peer) is { } session ? new[] { session.ClientNonce } : Array.Empty<Guid>();
            RuntimeStateProviders.ScopedClientActiveForTest = () => active;
            RuntimeStateProviders.ScopedClientReadyForTest = () => ready;
            RuntimeStateProviders.ScopedPublishForTest = Publish;
            if (controlRouting) RuntimeStateProviders.ScopedSendControlForTest = SendControl;
        }
        internal void Flags(bool isActive, bool isReady) { active = isActive; ready = isReady; }
        internal bool Control(in RuntimePresentationControlView view)
        {
            currentPeer = view.PeerId;
            return RuntimeStateProviders.QueuePresentationControl(view);
        }
        internal bool ReplayControl()
        {
            if (lastControlFrame == null) return false;
            return UniversalIntentRouter.Shared.HandleHostPacket(lastControlPeer, PacketType.CustomModSync, lastControlFrame) ==
                IntentDispatchOutcome.DuplicateIgnored;
        }
        private void Publish(string channel, byte[] content)
        {
            PublishedFrames++;
            RuntimeStateProviders.EnsurePresentationChannel();
            var frame = UniversalIntentProtocol.EncodeCustomModSync(
                new CustomModSyncPayload(host.Epoch, UniversalIntentRouter.Shared.NextHostCustomSequence(), channel, content));
            var outcome = UniversalIntentRouter.Shared.HandleClientPacket(host.Epoch, PacketType.CustomModSync, frame);
            Check(outcome == IntentDispatchOutcome.Executed, "real client CustomModSync receiver: " + outcome);
        }
        private bool SendControl(byte[] bytes)
        {
            if (host.Session(currentPeer) == null) return false;
            RuntimeStateProviders.EnsurePresentationChannel();
            lastControlFrame = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(host.Epoch,
                UniversalIntentRouter.Shared.NextClientSequence(), RuntimeStateProviders.ControlChannel, bytes));
            lastControlPeer = currentPeer;
            var outcome = UniversalIntentRouter.Shared.HandleHostPacket(currentPeer, PacketType.CustomModSync, lastControlFrame);
            return outcome == IntentDispatchOutcome.Executed;
        }
        public void Dispose() { }
    }

    private sealed class Cleanup(params Action[] actions) : IDisposable { public void Dispose() { foreach (var a in actions.Reverse()) a(); } }
}
