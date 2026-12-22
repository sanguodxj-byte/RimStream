using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Net;
using RimCoop.Sync;
using UnityEngine;
using Verse;

internal static class MapVisualChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    internal static void Run(Action<string, Action> run)
    {
        run("MapVfx_FrameBoundsAndEpoch", Wire);
        run("MapVfx_BurstRecoveryAndOwnership", Bursts);
        run("MapVfx_ManaAdoptionAndClock", Mana);
        run("MapVfx_ParticleStyleAndText", Particles);
        run("MapVfx_TargetPreviewAndLine", Preview);
        run("MapVfx_TargetProviderRouting", ProviderRouting);
    }

    private static Map BareMap() => (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));

    private static void Wire()
    {
        var frame = new MapVisualFrame(5, 44, 80, 1, 2, 1, [0, 0]);
        var bytes = frame.Encode();
        Check(MapVisualFrame.TryRead(bytes, 5, out var decoded) && decoded.Tick == 80 && decoded.Channel == 2 &&
            decoded.MapId == 44 && decoded.Sequence == 1 && decoded.Version == 1, "Header lost");
        for (int i = 0; i < bytes.Length; i++)
            Check(!MapVisualFrame.TryRead(bytes[..i], 5, out _), "Accepted truncation");
        Check(!MapVisualFrame.TryRead(bytes, 4, out _), "Old epoch accepted");
        Check(!MapVisualFrame.TryRead([.. bytes, 1], 5, out _), "Trailing bytes");
        Check(!MapVisualFrame.TryRead((frame with { Body = [1, 1] }).Encode(), 5, out _), "Exceeded cap");
        Check(new MapVisualReceiver().Receive((frame with { Channel = 60000 }).Encode(), 5, 0),
            "Unknown channel should have been skipped");
        Check(PacketDescriptor.ShouldDeferDuringSnapshotLoad(PacketType.MapVisualFrame) &&
            PacketDescriptor.RequiresMirrorReady(PacketType.MapVisualFrame) &&
            PacketDescriptor.TryGet(PacketType.MapVisualFrame, out var meta) &&
            meta.Direction == PacketDirection.HostToClient, "Frame lost snapshot fence");
    }

    private readonly record struct Puff(Vector3 Location)
    {
        public readonly Vector3 pos = Location;
        public readonly float scale = 1.4f;
        public readonly int startTick = 12;
        public readonly object effect = Registry.All["SmokeVFX"];
    }

    private static class Registry
    {
        public static readonly Dictionary<string, object> All = new() { ["SmokeVFX"] = new() };
    }

    private sealed class BurstsOnMap(Map map) : MapComponent(map)
    {
        internal readonly List<Puff> _puffs = new();
    }

    private static void Bursts()
    {
        var map = BareMap();
        var host = new BurstsOnMap(map);
        var client = new BurstsOnMap(map);
        var adapter = new BurstVisualAdapter(typeof(BurstsOnMap), false, typeof(Registry));
        var publisher = new MapVisualPublisher();
        var receiver = new MapVisualReceiver();
        byte[]? Send(long now) => publisher.Sample(adapter, host, 7, 12, 40, now);
        MapVisualFrame Parse(byte[]? bytes)
        {
            if (bytes == null || !MapVisualFrame.TryRead(bytes, 7, out var result)) throw new Exception("No frame");
            return result;
        }
        bool Apply(MapVisualFrame frame, long now) => receiver.Apply(adapter, client, map, frame, now);

        var own = new Puff(new(1, 0, 1));
        client._puffs.Add(own);
        Check(Send(0) == null, "Idle traffic");
        host._puffs.Add(new Puff(new(3, 0, 8)));
        var first = Parse(Send(50));
        Check(Send(80) == null, "Unchanged frame resent");
        var heartbeat = Parse(Send(550));
        Check(Apply(heartbeat, 550) && !Apply(first, 560), "Recovery or ordering");
        Check(client._puffs.Count == 2 && client._puffs[1].pos.z == 8 && client._puffs[1].startTick == 12,
            "Telegraph was restarted");
        publisher.Invalidate();
        var catchup = Parse(Send(600));
        Check(Apply(catchup, 600) && client._puffs.Count == 2, "Snapshot doubled bursts");
        host._puffs.Clear();
        var lostStop = Parse(Send(660));
        var stop = Parse(Send(1160));
        Check(Apply(stop, 1160) && !Apply(lostStop, 1170) && client._puffs.SequenceEqual([own]), "Stop retry");
        for (int i = 0; i < 300; i++) host._puffs.Add(new Puff(new(7, 0, i)));
        var many = Parse(Send(1250));
        Check(Apply(many, 1250) && client._puffs.Count == 257, "Population cap");
        receiver.Expire(4300);
        Check(client._puffs.SequenceEqual([own]), "Timeout destroyed local effects or leaked a copy");
        receiver.Reset();
    }

#pragma warning disable CS0649 // Fields written by the reflection adapter.
    private struct Cut { public bool disc; public float x, z, nx, nz, r; }
    private struct State
    {
        public double age, release, rot, scale, travelX, travelY, travelTime, bendX, bendY;
        public uint seed;
        public int level;
    }
    private sealed class Instance
    {
        public int id = 1, startTick = 12, nextShake, nextSound;
        public Def def = null!;
        public Thing? attachedTo;
        public Vector3 pos, offset;
        public bool dead, over, unpaused, standing, quiet, silent, tinted;
        public Color tintA, tintB;
        public float fade = 1f, fadeRate;
        public double lead, rate = 1d;
        public List<Cut>? cuts;
        public State state = new() { seed = 100, release = double.PositiveInfinity, level = 1, scale = 1 };
    }
#pragma warning restore CS0649

    private sealed class Visuals(Map map) : MapComponent(map)
    {
        public readonly List<Instance> instances = new();
        internal void Add(Def def, Vector3 pos, float rotation, float scale, Vector3 travel, float seconds,
            uint seed, int level, Vector3 bend) => instances.Add(new Instance { def = def, pos = pos });
    }

    private static void Mana()
    {
        var map = BareMap();
        var host = new Visuals(map);
        var client = new Visuals(map);
        var def = new ThingDef { defName = "SampleSpell" };
        var adapter = new ManaVisualAdapter(typeof(Visuals), s => s == def.defName ? def : null);
        var v = new Instance
        {
            def = def, pos = new(9, 0, 1), offset = new(0, .5f, 0), nextShake = 3,
            tinted = true, tintA = Color.red, tintB = Color.blue, standing = true, lead = .25, rate = 1.5,
            cuts = [new Cut { disc = true, x = 4, r = 9 }],
            state = new State { seed = 91, scale = 2, rot = 42, travelX = 9, travelY = 11, travelTime = .6,
                bendX = 2, bendY = -3, level = 3, release = double.PositiveInfinity }
        };
        host.instances.Add(v);
        host.instances.Add(new Instance { def = def, id = 4, unpaused = true });
        var preview = new Instance { def = def, unpaused = true, pos = v.pos };
        var zone = new Instance { def = def, pos = v.pos };
        client.instances.AddRange([preview, zone]);
        var player = adapter.Create(map, client);
        MapVisualFrame Frame() => new(1, 1, 72, 1, 1, 1, adapter.Capture(host));
        var frame = Frame();
        Check(player.Apply(frame) && client.instances.Count == 2 && zone.state.seed == 91 && !preview.dead,
            "SpawnSetup duplication or leaked cursor");
        Check(zone.state.age >= 1.75 && zone.rate == 1.5 && zone.nextShake == 3 && zone.nextSound == int.MaxValue &&
            zone.state.bendY == -3 && zone.state.travelY == 11 && zone.state.rot == 42 &&
            zone.cuts is [{ r: 9 }] && zone.tintA == Color.red && zone.standing, "Incorrect phase, tint, geometry or cue");
        v.state.release = 2;
        v.state.travelX = 5;
        v.fadeRate = 3;
        host.instances.Add(new Instance { id = 8, def = def, pos = new(8, 0, 8) });
        var second = Frame();
        for (int i = 0; i < second.Body.Length; i++)
            Check(!player.Apply(second with { Body = second.Body[..i] }), "Partial frame accepted");
        Check(double.IsPositiveInfinity(zone.state.release) && client.instances.Count == 2, "Partial frame mutated live effects");
        v.rate = double.NaN;
        Check(!player.Apply(Frame()), "Nonfinite timing");
        v.rate = 1.5;
        Check(player.Apply(second) && player.Apply(second) && client.instances.Count == 3 && zone.state.release == 2 &&
            zone.state.travelX == 5 && zone.fadeRate == 3, "Retarget, release or duplicate failure");
        var lateSpawn = new Instance { def = def, pos = new(8, 0, 8) };
        client.instances.Add(lateSpawn);
        Check(player.Apply(second) && client.instances[2].dead && !lateSpawn.dead && lateSpawn.state.seed == 100,
            "Delayed entity spawn duplicated a mirrored instance");
        host.instances[2].id = 1;
        Check(!player.Apply(Frame()) && !lateSpawn.dead, "Conflicting IDs changed a live frame");
        host.instances[2].id = 8;
        v.dead = true;
        Check(player.Apply(Frame()) && zone.dead && !client.instances.Last().dead, "Wrong spell retired");
        player.Clear();
        Check(!preview.dead && client.instances.Last().dead, "Reset leaked a loop or removed a local preview");
    }

    private static void Particles()
    {
        var text = new MoteText { text = "+10 XP", textColor = Color.red, overrideTimeBeforeStartFadeout = 2.5f };
        var entry = MapParticles.Capture(text)!.Value;
        var fleck = MapParticles.Capture(new FleckCreationData
        {
            def = new FleckDef { defName = "LightningGlow" }, rotationRate = 50, velocityAngle = 42,
            instanceColor = Color.blue, scale = 3, velocitySpeed = 1.2f
        });
        var bytes = SyncWireCodec.EncodeVisualEventBatch(new(4, 7, [entry, fleck]));
        Check(SyncWireCodec.TryDecodeVisualEventBatch(bytes, out var result) && result!.Events.SequenceEqual([entry, fleck]),
            "Lost particle style");
        Check(!SyncWireCodec.TryDecodeVisualEventBatch(bytes[..^1], out _) && !MapParticles.Supports("ExplosionFlash") &&
            MapParticles.Supports("PsycastAreaEffect"), "Unsafe particle");
        text.text = new string('x', 513);
        Check(MapParticles.Capture(text) == null, "Oversize floating text");
    }

    private sealed class SampleProvider() : TargetVisualBridge.Provider(60300, typeof(MapVisualChecks).Assembly)
    {
        internal TargetVisualHint? Hint;
        internal override TargetVisualHint? Capture(Delegate action, Pawn caster) =>
            action.Method.Name == nameof(Preview) ? Hint : null;
        internal override TargetVisualBridge.Preview? Resolve(TargetVisualHint hint, Pawn caster, Map map) =>
            new(_ => { }, _ => { }, _ => { });
    }

    private static void ProviderRouting()
    {
        var provider = new SampleProvider();
        Check(TargetVisualBridge.Register(provider) && !TargetVisualBridge.Register(new SampleProvider()), "duplicate provider");
        OfflineSession.WithHost(f =>
        {
            var pawn = OfflineSession.Bare<Pawn>();
            OfflineSession.Set(typeof(Thing), "mapIndexOrState", (sbyte)0, pawn);
            Action action = Preview;
            provider.Hint = new(1, "wrong-channel");
            Check(TargetVisualBridge.Capture(action, pawn) == null, "accepted another provider's channel");
            provider.Hint = new(provider.Channel, "preview", 3, -1);
            Check(TargetVisualBridge.Capture(action, pawn) == null, "accepted malformed line");
            provider.Hint = new(provider.Channel, "preview", 3, 7);
            var hint = TargetVisualBridge.Capture(action, pawn);
            Check(hint == provider.Hint && TargetVisualBridge.Resolve(hint, pawn, f.Map) != null, "registered preview missing");
            Check(TargetVisualBridge.Resolve(hint, pawn, BareMap()) == null &&
                TargetVisualBridge.Resolve(new(60400, "unknown"), pawn, f.Map) == null, "cross-map or unknown preview");
            provider.Hint = null;
        });
    }

    private static void Preview()
    {
        var hint = new TargetVisualHint(1, "MO_Spell_Fire_WallOfFire", 10, 4);
        var open = new RemoteMapTargetOpen(1, 5, 7, [31], new(0, 0, 0, -1, 31, []), hint);
        var bytes = RemotePromptProtocol.EncodeMapTargetOpen(open);
        Check(RemotePromptProtocol.TryDecodeMapTargetOpen(bytes, out var decoded) && decoded!.Visual == hint,
            "Line preview lost first cell");
        Check(!RemotePromptProtocol.TryDecodeMapTargetOpen(bytes[..^1], out _), "Truncated preview accepted");
    }
}
