using Link = OfflineMirrorLink;
using static OfflineSession;
using RimStream.Commands;
using RimStream.Core;
using RimStream.Sync;
using RimStream.UI;
using Verse;

// Synthetic mod behavior. No package IDs, player saves, fixed entity IDs or UI labels.
internal static class BehaviorContracts
{
    private const long Start = 10_000;
    private const long Due = Start + 60_000;
    private enum Layout { Flat, Nested, Shared }
    private enum Scenario { Clean, Idle, OtherField, SameField, Forced }

    internal static void Run(Action<string, Action> run)
    {
        PawnRelayChecks.Run(run);
        WorldRelayChecks.Run(run);
        foreach (var layout in Enum.GetValues<Layout>())
        foreach (var scenario in Enum.GetValues<Scenario>())
            run($"Contract.Component.{layout}.{scenario}", () => WithLink(link => Convergence(link, layout, scenario)));
        run("Contract.Component.AutomaticNoDuplicateLoad", () => WithLink(Automatic));
        run("Contract.Settings.FirstLaunch", FirstLaunch);
        run("Contract.Settings.RoundTrip", SettingsRoundTrip);
        run("Contract.Settings.JoinAddress", Endpoints);
        run("Contract.Component.BudgetAndFairness", () => WithLink(Fairness));
        run("Contract.Component.FailedEnqueueRetry", () => WithLink(Retry));
        run("Contract.Component.OversizeKeepsDeltas", () => WithLink(Large));
        run("Contract.Component.WrongEpoch", () => WithLink(WrongEpoch));
        run("Contract.Component.MixedLifecycle", () => WithLink(Lifecycle));
        run("Contract.Component.ScopeResetAndBudget", ScopeReset);
        run("Contract.Component.FullBundlePrefersRealEdits", FullBundle);
        run("Contract.Group.RejectDistinctGroups", () => GroupOrder(true));
        run("Contract.Group.StableSortMergeAndDispatch", () => GroupOrder(false));
        foreach (bool activate in new[] { true, false })
        foreach (string states in new[] { "01", "10", "00", "11", "010", "101", "x01", "1x0", "xx" })
            run($"Contract.Toggle.{activate}.{states}", () => Toggle(activate, states));
    }

    private static void WithLink(Action<Link> exercise)
    {
        OfflineSession.WithHost(f => { using var link = new Link(f); exercise(link); });
    }

    private class Meter(Map map, Layout layout) : MapComponent(map)
    {
        private SyntheticStats stats = new();
        private int revision = 1;
        public int Energy { get => stats.Energy; set => stats.Energy = value; }
        public int Revision
        {
            get => layout == Layout.Shared ? stats.Revision : revision;
            set { if (layout == Layout.Shared) stats.Revision = value; else revision = value; }
        }
        public int Loads;
        public string? Padding = new string('x', 512);
        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars) Loads++;
            if (layout == Layout.Flat) Scribe_Values.Look(ref stats.Energy, "energy");
            else
            {
                SyntheticStats? nested = stats;
                Scribe_Deep.Look(ref nested, "stats");
                stats = nested ?? throw new InvalidOperationException("missing stats");
            }
            if (layout != Layout.Shared) Scribe_Values.Look(ref revision, "revision");
            Scribe_Values.Look(ref Padding, "padding");
        }
    }

    private sealed class SecondMeter(Map map) : Meter(map, Layout.Flat);

    private static void Convergence(Link link, Layout layout, Scenario scenario)
    {
        var (host, mirror) = link.Add(m => new Meter(m, layout));
        mirror.Energy = -1;
        link.Step(Start, "full");
        Require(mirror.Energy == 100, "initial sync missing");
        if (scenario != Scenario.Clean) mirror.Energy = 80;
        if (scenario is Scenario.Clean or Scenario.OtherField) host.Revision++;
        if (scenario == Scenario.SameField) host.Energy++;
        var mode = scenario switch { Scenario.Idle => "none", Scenario.Forced => "full", _ => "delta" };
        link.Step(Start+2000, mode, scenario == Scenario.Forced);
        bool drift = scenario == Scenario.Idle || scenario == Scenario.OtherField && layout != Layout.Shared;
        Require(mirror.Revision == host.Revision && mirror.Energy == (drift ? 80 : host.Energy), "unexpected immediate projection");
        if (drift)
        {
            link.Step(Due-2000, "none");
            link.Step(Due, "full");
            link.Step(Due+2000, "none");
        }
        Require(mirror.Energy == host.Energy && mirror.Revision == host.Revision &&
            host.Padding == mirror.Padding, $"host={host.Energy}/{host.Revision} mirror={mirror.Energy}/{mirror.Revision}");
    }

    private static void Automatic(Link link)
    {
        var (host, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        mirror.Energy = 70;
        link.Step(Start, "full");
        Require(mirror.Loads == 1 && mirror.Energy == 100, "initial full not applied");
        link.Step(Due, "full");
        Require(mirror.Loads == 1, "identical refresh reran load hooks");
        host.Revision++;
        link.Step(Due+2000, "delta");
        Require(mirror.Loads == 2 && mirror.Revision == 2, "normal delta skipped");
    }

    private static void FirstLaunch()
    {
        var settings = new RimStreamSettings();
        Require(settings.Port == 27480 && settings.HostAddress == "127.0.0.1" &&
            !settings.LoopbackOnly && settings.AutoApproveJoin && !settings.ShowOverlay,
            "unexpected first-launch defaults");
    }

    private static void SettingsRoundTrip()
    {
        var original = new RimStreamSettings
        {
            Port = 28792, HostAddress = "game.test", LoopbackOnly = true,
            AutoApproveJoin = false, ShowOverlay = true
        };
        var loaded = new RimStreamSettings();
        Require(ThingScribeSerializer.TrySerializeExposable(original, out var xml) &&
            ThingScribeSerializer.TryRefreshExposableInPlace(loaded, xml, null) &&
            loaded.Port == original.Port && loaded.HostAddress == original.HostAddress &&
            loaded.LoopbackOnly == original.LoopbackOnly && loaded.AutoApproveJoin == original.AutoApproveJoin &&
            loaded.ShowOverlay == original.ShowOverlay, "settings did not round-trip");
    }

    private static void Endpoints()
    {
        foreach (var (input, expectedHost, expectedPort) in new[] {
            (" game.test ", "game.test", 27480), ("127.0.0.1:28000", "127.0.0.1", 28000),
            ("game.test:1024", "game.test", 1024), ("[::1]:65535", "::1", 65535),
            ("2001:db8::1234", "2001:db8::1234", 27480), ("[::1]", "::1", 27480) })
            Require(Dialog_Multiplayer.ParseEndpoint(input, "27480", out var host, out int port) == null &&
                host == expectedHost && port == expectedPort, $"invalid parse {input}");
        foreach (var input in new[] { "", ":1234", "host:", "host:1023", "host:65536", "a b", "host:abc",
            "[::1]oops", "name:1234:5678", "https://game.test" })
            Require(Dialog_Multiplayer.ParseEndpoint(input, "27480", out _, out _) != null, $"accepted {input}");
    }

    private static void Fairness(Link link)
    {
        var (a, b) = link.Add(m => new Meter(m, Layout.Flat));
        var (_, c) = link.Add(m => new SecondMeter(m));
        link.Step(Start, "full,full");
        b.Energy = c.Energy = -1;
        a.Revision++;
        link.Step(Due, "full");
        Require(b.Energy == 100 && c.Energy == -1 && b.Revision == 2, "first refresh failed or exceeded budget");
        link.Step(Due+2000, "full");
        Require(c.Energy == 100, "starved second meter");
        link.Step(Due+4000, "none");
    }

    private static void Retry(Link link)
    {
        link.Add(m => new Meter(m, Layout.Flat));
        link.Step(Start, "full");
        Require(link.Host.Peers.TryRemove(1, out var peer), "missing peer");
        link.Step(Due, "none");
        link.Host.Peers[1] = peer!;
        link.Step(Due+500, "full");
        link.Step(Due+2000, "none");
    }

    private static void Large(Link link)
    {
        var (a, b) = link.Add(m => new Meter(m, Layout.Flat) { Padding = new string('界', 30_000) });
        link.Step(Start, "full");
        link.Step(Due, "none");
        a.Revision++;
        link.Step(Due+2000, "delta");
        Require(b.Revision == 2, "large record lost ordinary update");
    }

    private static void WrongEpoch(Link link)
    {
        var (_, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        mirror.Energy = 70;
        link.Send(Start);
        Require(link.Receive(stale: true) == "full" && mirror.Energy == 70, "old epoch mutated mirror");
    }

    private sealed class AnimatedMeter(Map map) : Meter(map, Layout.Flat)
    {
        public int Frames;
        public override void MapComponentUpdate()
        {
            Frames++;
            if (MirrorClientPatches.IsRunningMirrorModComponentUpdate) Energy -= 20;
        }
    }

    private static void Lifecycle(Link link)
    {
        var (a, b) = link.Add(m => new AnimatedMeter(m));
        link.Step(Start, "full");
        Require(MirrorClientPatches.RunMirrorModComponentUpdateSafely(b.GetType(), b.MapComponentUpdate) &&
            b.Energy == 80 && a.Energy == 100 && !MirrorClientPatches.IsRunningMirrorModComponentUpdate,
            "mixed update must run once in its own scope");
        link.Step(Due, "full");
        Require(b.Energy == 100 && b.Frames == 1 && a.Frames == 0, "refresh changed unsaved visual state");
    }

    private static void ScopeReset()
    {
        var store = new ModComponentBaselines();
        int Publish(int mapId, long now)
        {
            var batch = new ModComponentBaselines.Batch(store, mapId, now, false);
            foreach (byte scope in mapId == -1 ? new byte[] { 0, 1 } : new byte[] { 2 })
                batch.Add(scope, "Shared", "<root><value>10</value></root>");
            batch.Finish();
            batch.Commit();
            return batch.Entries.Count;
        }
        Require(Publish(-1, Start) == 2 && Publish(5, Start) == 1 && Publish(6, Start) == 1, "scope collision");
        Require(Publish(-1, Due) == 1 && Publish(-1, Due+500) == 0 && Publish(5, Due) == 1 &&
            Publish(6, Due) == 1 && Publish(-1, Due+1500) == 1, "scope budget or cadence");
        store.Clear();
        Require(Publish(-1, Due+1600) == 2, "reset leaked a baseline");
    }

    private static void FullBundle()
    {
        var store = new ModComponentBaselines();
        const string xml = "<root><x>1</x></root>";
        var seed = new ModComponentBaselines.Batch(store, 2, Start, false);
        seed.Add(2, "idle", xml);
        seed.Finish();
        seed.Commit();
        var full = new ModComponentBaselines.Batch(store, 2, Due, false);
        full.Add(2, "idle", xml);
        for (int i = 0; i < SyncWireCodec.MaxModComponentsPerBundle; i++) full.Add(2, $"new{i}", xml);
        full.Finish();
        full.Commit();
        Require(full.Entries.Count == SyncWireCodec.MaxModComponentsPerBundle &&
            full.Entries.All(e => e.TypeFullName != "idle"), "ordinary entry displaced by repair");
        var next = new ModComponentBaselines.Batch(store, 2, Due+500, false);
        next.Add(2, "idle", xml);
        next.Finish();
        Require(next.Entries.Count == 1, "deferred refresh incorrectly committed");
    }

    private sealed class OrderProbe(int index, List<string> trace) : Command
    {
        public override void MergeWith(Gizmo other) => trace.Add($"merge={((OrderProbe)other).Index}");
        private int Index => index;
        public override void ProcessInput(UnityEngine.Event input) => trace.Add(index.ToString());
        public override void ProcessGroupInput(UnityEngine.Event input, List<Gizmo> group) => trace.Add($"group={index}");
    }

    private static void GroupOrder(bool distinct)
    {
        var trace = new List<string>();
        List<Command> group = [
            new OrderProbe(0, trace) { Order = 2, defaultLabel = "Test" },
            new OrderProbe(1, trace) { Order = 1, defaultLabel = "Test" },
            new OrderProbe(2, trace) { Order = 1, defaultLabel = "Test", groupable = !distinct }
        ];
        bool executed = NativeUniversalExecutors.ReplayGroup(group, new UnityEngine.Event());
        Require(distinct ? !executed && trace.Count == 0 :
            executed && trace.SequenceEqual(["merge=2", "merge=0", "2", "0", "1", "group=1"]),
            $"unexpected group result {executed} [{string.Join(',', trace)}]");
    }

    private sealed class ToggleProbe : Command_Toggle
    {
        public required int Index;
        public required List<string> Trace;
        public override void ProcessInput(UnityEngine.Event ev) { Trace.Add(Index.ToString()); toggleAction(); }
        public override void ProcessGroupInput(UnityEngine.Event ev, List<Gizmo> group) => Trace.Add($"group={Index}/{group.Count}");
    }

    private static void Toggle(bool activate, string pattern)
    {
        var trace = new List<string>();
        var state = pattern.ToCharArray();
        var enabled = Enumerable.Range(0, state.Length).Where(i => state[i] != 'x').ToArray();
        var commands = Enumerable.Range(0, state.Length).Select(i => (Command)new ToggleProbe
        {
            Index = i, Trace = trace, Disabled = state[i] == 'x', activateIfAmbiguous = activate,
            defaultLabel = "Synthetic", isActive = () => state[i] == '1',
            toggleAction = () => state[i] = state[i] == '1' ? '0' : '1'
        }).ToList();
        // Independent truth table for the 1.7 mixed toggle rule. Disabled members stay in the group.
        string expected = pattern;
        var order = new List<string>();
        if (enabled.Length > 0)
        {
            char desired = enabled.All(i => state[i] == state[enabled[0]])
                ? (state[enabled[0]] == '1' ? '0' : '1') : activate ? '1' : '0';
            var changed = enabled.Where(i => state[i] != desired).ToArray();
            order.AddRange(changed.Skip(1).Append(changed[0]).Select(i => i.ToString()));
            order.Add($"group={changed[0]}/{state.Length}");
            expected = new string(state.Select(x => x == 'x' ? x : desired).ToArray());
        }
        NativeUniversalExecutors.ReplayGroup(commands, new UnityEngine.Event());
        Require(expected == new string(state) && trace.SequenceEqual(order),
            $"expected {expected} [{string.Join(',',order)}], got {new string(state)} [{string.Join(',',trace)}]");
    }
}

public sealed class SyntheticStats : IExposable
{
    public int Energy = 100, Revision = 1;
    public void ExposeData()
    {
        Scribe_Values.Look(ref Energy, "energy");
        Scribe_Values.Look(ref Revision, "innerRevision");
    }
}
