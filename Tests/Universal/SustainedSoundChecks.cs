using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;
using Verse.Sound;

namespace RimCoop.Sync;

internal static class SustainedSoundChecks
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    internal static void Run(Action<string, Action> run)
    {
        run("SustainedSound_HostFrozenIdentityBounds", HostFreeze);
        run("SustainedSound_ProtocolEpochOrder", Protocol);
        run("SustainedSound_OutOfOrderDuplicateMissedEndSameCell", Instances);
        run("SustainedSound_EntityMoveReplacementMissingResourcePause", Entities);
        run("SustainedSound_LateJoinMapSwitchDisconnectLimits", Maps);
        run("SustainedSound_ManagerUnavailableEntityRecovery", ManagerUnavailable);
        run("SustainedSound_LocalOwnershipProductionWiring", Ownership);
    }
    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    private static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Set(object target, string name, object? value)
    {
        for (Type? type = target.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, Flags) is { } field) { field.SetValue(target, value); return; }
        throw new MissingFieldException(target.GetType().FullName, name);
    }
    private static void Session()
    {
        SustainedSoundReceiver.ResetForTests();
        var game = Bare<Game>(); Set(game, "maps", new List<Map>()); Current.Game = game;
    }
    private static Map MapOf(int id, params Thing[] things)
    {
        var map = new Map { uniqueID = id };
        Set(map, "info", new MapInfo { Size = new IntVec3(100, 0, 100) });
        map.listerThings = new ListerThings(ListerThingsUse.Global, null); Current.Game.Maps.Add(map);
        foreach (Thing thing in things)
            if (thing.Spawned && ReferenceEquals(thing.Map, map)) map.listerThings.AllThings.Add(thing);
        return map;
    }
    private static Thing ThingOf(Map map, int id, int x)
    {
        var thing = Bare<Thing>(); thing.thingIDNumber = id; thing.def = new ThingDef { defName = "SoundFixture" };
        thing.SpawnSetup(map, false); Set(thing, "positionInt", new IntVec3(x, 0, 5));
        Require(thing.Spawned && ReferenceEquals(thing.Map, map), "real offline spawn");
        return thing;
    }
    private static SustainedSoundSample S(int id = 1, int actor = 0, int x = 5, string def = "WindMill", int birth = 11) => new(id, def, actor, x, 5, birth, (byte)MaintenanceType.PerFrame);
    private static byte[] Body(bool complete = true, params SustainedSoundSample[] samples)
    {
        var source = new CaptureSource { Next = samples, Complete = complete };
        return new SustainedSoundPublisher(source).Sample(MapOf(90));
    }
    private static (bool Complete, SustainedSoundSample[] Items) Decode(byte[] body)
    {
        var frame = new MapVisualFrame(9, 1, 0, 1, SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, body);
        Require(MapVisualFrame.TryRead(frame.Encode(), 9, out var decoded), "envelope");
        Require(SustainedSoundPlayback.TryRead(decoded, out var items, out bool complete, out string failure), failure);
        return (complete, items);
    }
    private static void HostFreeze()
    {
        Session(); CaptureSource source = new() { Next = new[] { S(), S(2, birth: 22) } };
        SustainedSoundPublisher publisher = new(source); Map first = MapOf(1), second = MapOf(2);
        byte[] a = publisher.Sample(first), b = publisher.Sample(first);
        Require(a.SequenceEqual(b) && Decode(a).Complete && Decode(a).Items[0].StartGeneration == 11, "frozen generation keepalive");
        Require(a.SequenceEqual(publisher.Sample(second)), "independent map frozen identity");
        source.Complete = false; source.Next = new[] { S(x: 6) };
        var partial = Decode(publisher.Sample(first)); Require(!partial.Complete && partial.Items.Length == 2 && partial.Items[1].Id == 2, "unknown never removed by missing pages: complete=" + partial.Complete + " items=" + string.Join(";", partial.Items.Select(s => $"{s.Id}:{s.Ended}")));
        source.Complete = false; source.Next = null;
        var frozen = Decode(publisher.Sample(first));
        Require(!frozen.Complete && frozen.Items.Length == 2, "unavailable enumeration freezes the complete live set without deletion");
        source.Complete = true; source.Next = new[] { S(), S(2, birth: 22) }; publisher.Sample(first);
        source.Next = Array.Empty<SustainedSoundSample>(); source.Complete = true; var ended = Decode(publisher.Sample(first));
        Require(ended.Complete && ended.Items.Single(s => s.Id == 2).Ended, "complete snapshot stops departed exactly once");
        source.Next = new[] { S(1) }; Require(Decode(publisher.Sample(first)).Items.Single().Ended == false, "one shot stop not tombstone");
        source.Next = Enumerable.Range(1, 129).Select(i => S(i)).ToArray(); publisher = new SustainedSoundPublisher(source);
        Require(!Decode(publisher.Sample(first)).Complete, "over-cap host scan never sent as deletion");
        source = new CaptureSource { Next = Enumerable.Range(1, 64).Select(i => S(i)).ToArray() };
        publisher = new SustainedSoundPublisher(source); publisher.Sample(first);
        source.Complete = false; source.Next = Enumerable.Range(1001, 64).Select(i => S(i)).ToArray();
        var overflow = Decode(publisher.Sample(first));
        Require(!overflow.Complete && overflow.Items.Length == 64 && overflow.Items.All(s => s.Id <= 64 && !s.Ended), "frozen plus incomplete page remains within the per-map cap");
        var empty = Body(); var incompleteEmpty = Body(false);
        Require(empty.Length == 2, $"shared empty envelope length={empty.Length}");
        Require(incompleteEmpty.Length == 0, $"incomplete known-empty suppression length={incompleteEmpty.Length}");
        Require(Decode(empty).Complete, $"complete-empty decode bytes={Convert.ToHexString(empty)}");
        Require(Body(false, S()).Length > 0, "non-empty partial packet");
        const int peakBody = 3 + 128 * (23 + 128), frameHeader = 27;
        var peak = Enumerable.Range(1, 128).Select(i => S(i, def: new string('a', 128)))
            .Select((sample, i) => i < 64 ? sample : sample with { Ended = true }).ToArray();
        var peakSource = new CaptureSource { Next = peak.Skip(64).Select(s => s with { Ended = false }).ToArray() };
        var peakPublisher = new SustainedSoundPublisher(peakSource); peakPublisher.Sample(first);
        peakSource.Next = peak.Take(64).ToArray(); var peakPacket = peakPublisher.Sample(first);
        Require(SustainedSoundPublisher.Id == MapVisualFrameType.SustainedSound &&
            SustainedSoundPublisher.Encode(peak, complete: false).Length == peakBody && peakPacket.Length == peakBody &&
            new MapVisualFrame(9, 1, 0, 1, SustainedSoundPublisher.Id, 1, peakPacket).Encode().Length == peakBody + frameHeader,
            $"protocol peak bound: channel={SustainedSoundPublisher.Id}, encoded={SustainedSoundPublisher.Encode(peak, complete: false).Length}, sampled={peakPacket.Length}/${Decode(peakPacket).Items.Length}, frame={new MapVisualFrame(9, 1, 0, 1, SustainedSoundPublisher.Id, 1, peakPacket).Encode().Length}, expectedBody={peakBody}");
    }
    private static SustainedFrameResult Receive(Map? map, long seq, byte[] body, long now, long epoch = 9, int mapId = 1)
        => SustainedSoundReceiver.ReceiveForTest(new MapVisualFrame(epoch, mapId, 0, seq, SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, body), now, map);
    private static void Protocol()
    {
        Session(); var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake); byte[] body = Body(true, S());
        var deferred = Receive(null, 1, body, 100);
        Require(deferred == SustainedFrameResult.Deferred && SustainedSoundReceiver.DeferredCount == 1, $"late join queue: {deferred}, count={SustainedSoundReceiver.DeferredCount}");
        Map map = MapOf(1);
        SustainedSoundReceiver.Tick(200, false); Require(SustainedSoundPlayback.Count == 1, "map replay");
        Require(Receive(map, 1, body, 200) == SustainedFrameResult.StaleOrAbandoned, "duplicate sequence");
        Require(Receive(map, 0, body, 201) == SustainedFrameResult.Rejected, "invalid sequence");
        Require(Receive(map, 100, body, 202, epoch: 8) == SustainedFrameResult.Rejected, "old epoch");
        Require(Receive(map, 1, body, 203, epoch: 10) == SustainedFrameResult.Applied, "new epoch");
        SustainedSoundReceiver.Reset();
        Require(Receive(map, 2, body, 204, epoch: 9) == SustainedFrameResult.Applied, "epoch lowered only after reset");
        var corrupt = (byte[])body.Clone(); corrupt[corrupt.Length - 2] = 255;
        Require(!SustainedSoundPlayback.TryRead(new MapVisualFrame(9, 1, 0, 2, SustainedSoundPublisher.Id, 1, corrupt), out _, out _), "trailing/malformed body rejected");
        var invalidFlag = (byte[])body.Clone(); invalidFlag[2] = 2;
        Require(!SustainedSoundPlayback.TryRead(new MapVisualFrame(9, 1, 0, 2, SustainedSoundPublisher.Id, 1, invalidFlag), out _, out _), "invalid completeness flag cannot delete live instances");
        Require(fake.EndsFor(1) == 1, "decode checks create no playback and previous reset handles end once");
    }
    private static void Instances()
    {
        Session(); var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake); Map map = MapOf(1);
        Require(Receive(map, 1, Body(true, S(), S(2)), 100) == SustainedFrameResult.Applied && SustainedSoundPlayback.Count == 2 && fake.CountAt(5) == 2, "same def cell distinct instances");
        SustainedSoundReceiver.Tick(160, false); Require(fake.Live(1).Maintains == 1, "PerFrame real maintenance seam");
        Require(Receive(map, 2, Body(false, S()), 200) == SustainedFrameResult.Applied, "incomplete empty");
        Require(SustainedSoundPlayback.Count == 2 && fake.EndsFor(1) == 0, "partial missing and duplicate do not end");
        Require(Receive(map, 3, Body(true, S()), 300) == SustainedFrameResult.Applied && fake.EndsFor(2) == 1, "subsequent authoritative stop");
        Require(Receive(map, 3, Body(true, S()), 400) == SustainedFrameResult.StaleOrAbandoned, "out of order duplicate");
        Require(fake.EndsFor(2) == 1, "no double fade");
        SustainedSoundReceiver.Tick(5301, false); Require(SustainedSoundPlayback.Count == 0 && fake.EndsFor(1) == 1, "timeout cleanup");
    }
    private static void Entities()
    {
        Session(); Map map = MapOf(1); Thing old = ThingOf(map, 1001, 3), replacement = ThingOf(map, 1002, 7); map.listerThings.AllThings.Add(old);
        var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake);
        Require(Receive(map, 1, Body(true, S(8, 1001, 3)), 100) == SustainedFrameResult.Applied && SustainedSoundPlayback.Count == 1, "known actor");
        Set(old, "positionInt", new IntVec3(4, 0, 5)); SustainedSoundReceiver.Tick(160, false);
        Require(fake.Live(8).Maintains == 1 && ReferenceEquals(fake.Live(8).Target.Thing, old), "movement maintain, not recreate");
        Set(replacement, "positionInt", new IntVec3(7, 0, 5)); map.listerThings.AllThings.Remove(old); map.listerThings.AllThings.Add(replacement);
        Require(Receive(map, 2, Body(true, S(8, 1002, 7)), 200) == SustainedFrameResult.Applied, "replace native attachment");
        Require(fake.Creates == 2 && fake.EndsFor(8) == 1, $"old handle retired exactly once: creates={fake.Creates} ends={fake.EndsFor(8)}");
        Require(Receive(map, 3, Body(true, S(8, 1002, 7), S(9, 400000, 7, "DoesNotExist")), 250) == SustainedFrameResult.Applied && SustainedSoundPlayback.Count == 1, $"missing resource silent: count={SustainedSoundPlayback.Count}, ends={fake.EndsFor(8)}, creates={fake.Creates}");
        SustainedSoundReceiver.Tick(10000, true); Require(SustainedSoundPlayback.Count == 1 && fake.EndsFor(8) == 1, "paused liveness deferred");
        SustainedSoundReceiver.Tick(6001, false); Require(SustainedSoundPlayback.Count == 0, "pause age shifted on resume");
    }
    private static void ManagerUnavailable()
    {
        Session(); Map map = MapOf(1); Thing actor = ThingOf(map, 1001, 3); map.listerThings.AllThings.Add(actor);
        var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake);
        var native = new SustainedSoundHostSource();
        typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, Bare<Root_Play>());
        Require(Find.SoundRoot == null, "offline root has no initialized audio device");
        IList<SustainedSoundSample> missing = native.Capture(map, out bool complete);
        Require(!complete && missing.Count == 0, "real missing sound root observation must be incomplete");
        Set(Current.Root, "soundRoot", Bare<SoundRoot>());
        Require(Find.SoundRoot?.sustainerManager?.AllSustainers == null, "real unattached sound manager fixture");
        missing = native.Capture(map, out complete);
        Require(!complete && missing.Count == 0, "real missing manager observation must be incomplete");
        var sample = S(8, 1001, 3); var source = new ManagerUnavailableSource { Sample = sample };
        var publisher = new SustainedSoundPublisher(source);
        Require(publisher.Sample(map).Length == 0, "unavailable manager with no old state emits no valid frame");
        source.Available = true;
        Require(Receive(map, 1, publisher.Sample(map), 100) == SustainedFrameResult.Applied &&
            fake.Creates == 1 && SustainedSoundPlayback.Count == 1, "initial attached entity playback");
        var handle = fake.Live(8);
        source.Available = false; var frozen = publisher.Sample(map);
        Require(!Decode(frozen).Complete && Receive(map, 2, frozen, 200) == SustainedFrameResult.Applied &&
            fake.Creates == 1 && fake.EndsFor(8) == 0 && ReferenceEquals(handle, fake.Live(8)),
            "manager loss preserves attached entity without stop or recreation");
        source.Available = true; var recoveredBody = publisher.Sample(map); var recovered = Decode(recoveredBody);
        Require(recovered.Complete && Receive(map, 3, recoveredBody, 300) == SustainedFrameResult.Applied &&
            fake.Creates == 1 && fake.EndsFor(8) == 0 && SustainedSoundPlayback.Count == 1 && ReferenceEquals(handle, fake.Live(8)),
            "manager recovery keeps the same entity attachment and instance");
        SustainedSoundReceiver.Reset(); Require(fake.EndsFor(8) == 1, "only intentional reset ends the owned instance");
    }
    private static void Maps()
    {
        Session(); var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake);
        Receive(null, 1, Body(true, S(1)), 100);
        SustainedSoundReceiver.Tick(10000, true); Require(SustainedSoundReceiver.DeferredCount == 1, "paused deferred frame does not expire");
        Map first = MapOf(1), second = MapOf(2); SustainedSoundReceiver.Tick(200, false);
        Receive(first, 2, Body(true, S(1)), 300); Receive(second, 1, Body(true, S(2)), 310, mapId: 2);
        Map replacement = MapOf(1);
        Require(Receive(replacement, 3, Body(true, S(1)), 400) == SustainedFrameResult.Applied && fake.EndsFor(1) == 1, $"map ref: result={Receive(replacement, 3, Body(true, S(1)), 400)} ends={fake.EndsFor(1)}");
        Require(Receive(first, 3, Body(true, S(1)), 410) == SustainedFrameResult.StaleOrAbandoned, "stale old map cannot rollback sequence");
        SustainedSoundReceiver.RemoveMap(1); Require(fake.EndsFor(1) == 2 && SustainedSoundPlayback.Count == 1, "map removal");
        SustainedSoundReceiver.Reset(); Require(SustainedSoundPlayback.Count == 0 && fake.EndsFor(2) == 1, "disconnect/round reset");
    }
    private static void Ownership()
    {
        Session(); Map map = MapOf(1); var existing = new Existing(); var fake = new Fake(); SustainedSoundPlayback.SetFactoryForTests(fake, existing);
        Require(Receive(map, 1, Body(true, S(1)), 100) == SustainedFrameResult.Applied && existing.Adoptions == 1 && fake.Creates == 0, $"adoption: creates={fake.Creates} tries={existing.Adoptions}");
        SustainedSoundReceiver.Tick(160, false); Require(existing.Ends == 0, "no unrelated local stop");
        Require(Receive(map, 2, Body(true, S(1, x: 6)), 200) == SustainedFrameResult.Applied && fake.Creates == 1, "fixed cell move not same instance");
        Require(existing.Adopted is { Ends: 1 } && existing.Ends == 0 && fake.EndsFor(1) == 0 && SustainedSoundPlayback.Count == 1, $"only adopted handle retires before replacement: adopted={existing.Adopted?.Ends}, external={existing.Ends}, owned={fake.EndsFor(1)}, active={SustainedSoundPlayback.Count}");
        SustainedSoundReceiver.Reset(); Require(existing.Adopted is { Ends: 1 } && existing.Ends == 0 && fake.EndsFor(1) == 1, $"owned reset exactly once: adopted={existing.Adopted?.Ends}, external={existing.Ends} owned={fake.EndsFor(1)} creates={fake.Creates}");
        SustainedSoundReceiver.Reset(); Require(existing.Adopted is { Ends: 1 } && fake.EndsFor(1) == 1, "repeated reset cannot re-end either handle");
        foreach ((Type target, string name) in new[]
        {
            (typeof(MapVisualPublisher), "Flush"), (typeof(MapVisualPublisher), "Invalidate"),
            (typeof(MapVisualPublisher), "Reset"), (typeof(MapVisualPublisher), "RemoveMap"),
            (typeof(MapVisualReceiver), "Receive"), (typeof(MapVisualReceiver), "Expire"),
            (typeof(MapVisualReceiver), "Reset"), (typeof(MapVisualReceiver), "RemoveMap"),
            (typeof(ClientVisualTicker), "UpdateOnMainThread")
        }) Require(target.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) != null, "sound bridge boundary " + target.Name + "." + name);
    }
    private sealed class CaptureSource : ISustainedSoundHostSource
    {
        internal IEnumerable<SustainedSoundSample>? Next = Array.Empty<SustainedSoundSample>(); internal bool Complete = true;
        public IList<SustainedSoundSample> Capture(Map map, out bool complete) { complete = Complete; return Next?.ToList()!; }
        public void Reset() => Next = Array.Empty<SustainedSoundSample>();
    }
    private sealed class ManagerUnavailableSource : ISustainedSoundHostSource
    {
        internal bool Available;
        internal SustainedSoundSample Sample;
        private readonly SustainedSoundHostSource native = new();
        public IList<SustainedSoundSample> Capture(Map map, out bool complete)
        {
            if (Available) { complete = true; return new[] { Sample }; }
            return native.Capture(map, out complete);
        }
        public void Reset() => native.Reset();
    }
    private sealed class Fake : ISustainedSoundPlayerFactory
    {
        private readonly List<FakeHandle> history = new(); internal int Creates;
        internal FakeHandle Live(int id) => history.Last(h => h.Id == id);
        internal int EndsFor(int id) => history.Where(h => h.Id == id).Sum(h => h.Ends);
        internal int CountAt(int cell) => history.Count(h => h.Target.Cell.x == cell && h.Ends == 0);
        public ISustainedSoundHandle? Create(Map map, SustainedSoundSample sample, Thing? actor)
        {
            if (sample.DefName.Contains("Exist")) return null;
            var resolved = actor == null ? new TargetInfo(new IntVec3(sample.X, 0, sample.Z), map) : new TargetInfo(actor);
            var h = new FakeHandle(sample.Id, resolved); history.Add(h); Creates++; return h;
        }
    }
    private sealed class FakeHandle : ISustainedSoundHandle
    {
        private readonly int id; internal TargetInfo Target; internal int Maintains, Ends;
        internal FakeHandle(int identity, TargetInfo target) { id = identity; Target = target; }
    internal int Id => id;
        public object? Anchor => Target.Thing;
        public bool Ended => Ends > 0;
        public void Maintain(TargetInfo target) { Target = target; Maintains++; }
        public void End() { Ends++; }
    }
    private sealed class Existing : ISustainedSoundExistingSources
    {
        internal int Adoptions, Ends, Maintains;
        internal FakeHandle? Adopted;
        public int MaxInstances => 128;
        public bool TryAdopt(SustainedSoundSample sample, Thing? actor, int x, int z, out ISustainedSoundHandle? adopted)
        {
            adopted = null;
            if (actor != null || x != 5) return false;
            adopted = Adopted = new FakeHandle(sample.Id, new TargetInfo(new IntVec3(x, 0, z), Current.Game.Maps[0])); Adoptions++; return true;
        }
        public void Maintain(ISustainedSoundHandle handle) => Maintains++;
        public void End(ISustainedSoundHandle handle) => Ends++;
    }
}
