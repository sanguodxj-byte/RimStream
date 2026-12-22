using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

internal static class SchedulingChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(Action<string, Action> run)
    {
        run("Scheduling_DenseLookupSurvivesMutation", Lookup);
        run("Scheduling_AdaptiveCadence", Cadence);
        run("Scheduling_OrderedPeerBackpressure", () => Inbox().GetAwaiter().GetResult());
        run("Scheduling_SlowSnapshotDoesNotBlockOtherPeers", Snapshot);
        run("Scheduling_ComponentSlices", Components);
        run("Scheduling_ExactWireSizes", Wire);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Lookup()
    {
        var map = Bare<Map>();
        map.listerThings = new ListerThings(default);
        var all = map.listerThings.AllThings;
        for (int i = 0; i < 1000; i++)
        {
            var thing = Bare<Thing>();
            thing.thingIDNumber = i;
            all.Add(thing);
        }
        using (EntityLookup.BeginBatch())
        {
            for (int i = 0; i < 15; i++) Check(EntityLookup.FindThingOnMap(map, i) == all[i], "miss");
            var replacement = Bare<Thing>();
            replacement.thingIDNumber = 700;
            all[700] = replacement;
            Check(EntityLookup.FindThingOnMap(map, 700) == replacement, "stale instance");
            all.RemoveAt(0);
            using (EntityLookup.BeginBatch())
                Check(EntityLookup.FindThingOnMap(map, 700) == replacement, "moved slot");
            Check(EntityLookup.FindThingOnMap(map, 0) == null, "removed instance");
            all.RemoveAt(all.Count - 1);
            Check(EntityLookup.FindThingOnMap(map, 999) == null, "past end");
        }
        Check(EntityLookup.FindThingOnMap(map, 700) == all[699], "out of scope");
    }

    private static void Cadence()
    {
        foreach (double gap in new[] { 0.033, 0.050, 0.080, 0.125 })
        {
            var interp = new MirrorPawnInterpolator();
            int n = 0;
            float previous = 0;
            for (int frame = 0; frame <= 660; frame++)
            {
                double now = frame / 60d;
                while (n * gap <= now + 1e-8)
                {
                    interp.PushSample(1, n, n * gap, (float)(2 * n * gap), 0, out _);
                    n++;
                }
                Check(interp.TrySamplePosition(1, now, out float x, out _), "missing");
                Check(x >= previous && x <= (n - 1) * gap * 2 + 0.0001, "rewind/extrapolation");
                if (frame > 60) Check(Math.Abs(x - previous - 1f / 30) < 0.001, $"uneven motion {gap}");
                previous = x;
            }
            Check(interp.PushSample(1, ++n, 13, 99, 1, out bool snapped) && snapped &&
                interp.TrySamplePosition(1, 13, out float after, out _) && after == 99, "teleport");
        }
    }

    private static async Task Inbox()
    {
        var inbox = new HostPacketInbox();
        static IncomingPacket Packet(int peer, int order) => new(peer, PacketType.ClientCommand, [1], order);
        for (int i = 0; i < HostPacketInbox.PeerLimit; i++)
            await inbox.EnqueueAsync(Packet(1, i), default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var delayed = inbox.EnqueueAsync(Packet(1, 1024), cts.Token);
        Check(!delayed.IsCompleted, "exceeded cap");
        await inbox.EnqueueAsync(Packet(2, 3), cts.Token);
        Check(inbox.TryDequeue(out var a) && a is { PeerId: 1, WireBytes: 0 }, "first");
        await delayed;
        Check(inbox.TryDequeue(out var b) && b?.PeerId == 2, "starved a peer");
        using var cancelled = new CancellationTokenSource();
        var pending = inbox.EnqueueAsync(Packet(1, 1025), cancelled.Token);
        cancelled.Cancel();
        try { await pending; throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { }
        for (int i = 1; i <= 1024; i++)
            Check(inbox.TryDequeue(out var packet) && packet?.WireBytes == i, "order changed");
        await inbox.EnqueueAsync(Packet(3, 1), default);
        inbox.Retire(3);
        Check(inbox.Stats is { Count: 0, Bytes: 0, Waits: >= 2 } && !inbox.TryDequeue(out _), "stale queue");
    }

    private static void Snapshot()
    {
        var sender = new SnapshotSender();
        var receivers = new[] { new SnapshotReceiver(), new SnapshotReceiver() };
        byte[] data = new byte[8193];
        new Random(43).NextBytes(data);
        int finished = 0;
        for (int i = 0; i < 2; i++)
        {
            sender.QueueSnapshot(i + 1, 3, 14, data, 4096);
            receivers[i].BindEpoch(3);
            receivers[i].SnapshotCompleted += x => { Check(x.Data.SequenceEqual(data), "bytes"); finished++; };
        }
        bool Send(int peer, PacketType type, byte[] bytes) => receivers[peer - 1].HandlePacket(type, bytes);
        sender.PumpPaced(Send, id => id != 1);
        Check(receivers[0].ReceivedBytes == 0 && finished == 1 && sender.HasPendingSnapshot(1), "slow peer");
        sender.PumpPaced(Send, _ => true);
        Check(finished == 2 && sender.ActiveTransferCount == 0, "resume");
    }

    private sealed class Probe(Map map, int id) : MapComponent(map), ILoadReferenceable
    {
        internal int Saves;
        public string GetUniqueLoadID() => $"Probe_{id}";
        public override void ExposeData()
        {
            Saves++;
            int value = 1;
            Scribe_Values.Look(ref value, "value");
        }
    }

    private static void Components()
    {
        var previous = Current.Game;
        try
        {
            var game = Bare<Game>();
            var map = Bare<Map>();
            map.uniqueID = 71;
            map.components = Enumerable.Range(0, 26).Select(id => (MapComponent)new Probe(map, id)).ToList();
            typeof(Game).GetField("maps", Private)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            var publisher = new HostSyncPublisher();
            var capture = typeof(HostSyncPublisher).GetMethod("TryBuildModComponentsPayload", Private)!;
            var advance = typeof(HostSyncPublisher).GetMethod("AdvanceComponents", Private)!;
            var baselines = new ModComponentBaselines();
            var delivered = new HashSet<string>(StringComparer.Ordinal);
            int next = 0, rounds = 0;
            do
            {
                var batch = new ModComponentBaselines.Batch(baselines, 71, 1000, false);
                object[] args = [71, false, batch, "", 0];
                capture.Invoke(publisher, args);
                Check(SyncWireCodec.TryUnpackModComponentsXml((string)args[3], out var entries) &&
                    entries.Count is > 0 and <= 12 && entries.All(e => delivered.Add(e.TypeFullName)),
                    "empty slice or duplicate component identity");
                int before = next;
                next = (int)args[4];
                Check(next == 0 || (next > before && next - before <= 12), "slice size");
                batch.Commit();
                advance.Invoke(publisher, [71, next]);
                Check(++rounds <= 26, "no progress");
            } while (next != 0);
            Check(rounds >= 3 && map.components.Cast<Probe>().All(x => x.Saves == 1), "missed/duplicated component");
            Check(delivered.SetEquals(map.components.Select(ComponentIdentity.Key)), "missing component in slices");
            var forced = new ModComponentBaselines.Batch(baselines, 71, 1100, true);
            object[] full = [71, true, forced, "", 0];
            capture.Invoke(publisher, full);
            Check((int)full[4] == 0 && map.components.Cast<Probe>().All(x => x.Saves == 2), "forced drain");
            Check(SyncWireCodec.TryUnpackModComponentsXml((string)full[3], out var drained) &&
                drained.Count == delivered.Count && delivered.SetEquals(drained.Select(e => e.TypeFullName)),
                "forced drain changed component identities");
        }
        finally { Current.Game = previous; }
    }

    private static void Wire()
    {
        var pose = new PawnPoseEntry(1, 1, 2, 1, 3, 1, 1, 2, 30, 0.5f, PawnPoseFlags.Moving);
        var extended = pose with { ThingId = 2, Visual = new PawnRenderInputs(5, true, "动作", 13,
            new VisualChannel(1, 1, [1, 2], new VisualChannel(2, 3, [4])), 22) };
        var wire = SyncWireCodec.EncodePawnPoseBatch(new(1, 2, 14, [pose, extended]));
        Check(wire.Length == 18 + 60 + 2 + 4 + 12 + 4 + 1 + 13, "unexpected length");
        Check(SyncWireCodec.TryDecodePawnPoseBatch(wire, out var packet) &&
            packet!.Poses.SequenceEqual([pose, extended]), "visual inputs");
        for (int n = 0; n < wire.Length; n++)
            Check(!SyncWireCodec.TryDecodePawnPoseBatch(wire.AsSpan(0, n), out _), "truncation");
        var thing = new ThingScribeMessage(1, 1, 2, 0, 0, 1, "<thing>储物🌏</thing>");
        Check(SyncWireCodec.TryDecodeThingScribe(SyncWireCodec.EncodeThingScribe(thing), out var decoded) &&
            decoded == thing, "utf8");
    }
}
