using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Sync;
using RimWorld;
using Verse;
using Verse.AI;

internal static class DownedPoseChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const PawnPoseFlags Body = PawnPoseFlags.Downed | PawnPoseFlags.DownedBodyAngle;
    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }

    internal static void Run(Action<string, Action> run)
    {
        run("DownedPose_CaptureWireAndApply", () => CaptureAndApply(Bare<Pawn>()));
        run("RenderInputs_IndependentVehicleFacingAndTilt", () => CaptureAndApply(Bare<Vehicle>()));
        run("DownedPose_NonFiniteAndLegacyWire", Wire);
        run("DownedPose_SnapshotReissuesStationaryAngles", Snapshot);
        run("RenderInputs_VisualRegistry", Registry);
        run("RenderInputs_AnimationAndRigWire", RenderWire);
        run("RenderInputs_AnimationStartRestartAndStop", Animation);
        run("RenderInputs_BedMasksAndDeadGuard", Posture);
        run("RenderInputs_AnimalWakeRestoresUprightBodyAtBothFacings", AnimalWake);
        if (Environment.GetEnvironmentVariable("RIMCOOP_TEST_RIG_ASSEMBLY") is { Length: > 0 } dll)
            run("RenderInputs_InstalledRigContract", () => CheckRig(dll));
    }

    private static void CaptureAndApply(Pawn pawn)
    {
        var previous = Current.Game;
        try
        {
            var game = Bare<Game>();
            var map = Bare<Map>();
            map.uniqueID = 2;
            map.info = new MapInfo { Size = new IntVec3(32, 1, 32) };
            map.mapPawns = new MapPawns(map);
            typeof(Game).GetField("maps", Private)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            if (pawn is Vehicle vehicle) vehicle.Angle = 294f;
            pawn.thingIDNumber = 73;
            pawn.health = Bare<Pawn_HealthTracker>();
            typeof(Pawn_HealthTracker).GetField("healthState", Private)!.SetValue(pawn.health, PawnHealthState.Down);
            pawn.pather = Bare<Pawn_PathFollower>();
            pawn.pather.lastMoveDirection = 45f;
            typeof(Thing).GetField("mapIndexOrState", Private)!.SetValue(pawn, (sbyte)0);
            typeof(Thing).GetField("positionInt", Private)!.SetValue(pawn, new IntVec3(8, 0, 9));
            ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", Private)!.GetValue(map.mapPawns)!).Add(pawn);
            var drawer = Bare<Pawn_DrawTracker>();
            drawer.renderer = Bare<PawnRenderer>();
            drawer.renderer.wiggler = Bare<PawnDownedWiggler>();
            drawer.tweener = new PawnTweener(pawn);
            // Reuse a prepared frame so capture needs no live pathfinding or renderer.
            typeof(PawnTweener).GetField("lastDrawFrame", Private)!.SetValue(drawer.tweener, RealTime.frameCount);
            typeof(Pawn).GetField("drawer", Private)!.SetValue(pawn, drawer);
            var wiggler = drawer.renderer.wiggler;
            var capture = typeof(HostSyncPublisher).GetMethod("CapturePawnPose", BindingFlags.Static | BindingFlags.NonPublic)!;
            PawnPoseEntry Capture() => (PawnPoseEntry)capture.Invoke(null, [pawn])!;
            wiggler.downedAngle = 110.19519f;
            var host = Capture();
            Check(host.Flags == (PawnPoseFlags.Downed | PawnPoseFlags.LayingPosture) && host.HeadingDeg == 45f && host.Visual.DownedAngle == wiggler.downedAngle, "Missing authoritative angle");
            wiggler.downedAngle = float.NaN;
            var fallback = Capture();
            Check(fallback.Flags == (PawnPoseFlags.Downed | PawnPoseFlags.LayingPosture) && fallback.HeadingDeg == 45f && fallback.Visual.DownedAngle == null, "Invalid angle escaped capture");

            var applier = new ClientSyncApplier();
            var apply = typeof(ClientSyncApplier).GetMethod("ApplyPawnPoseBatch", Private)!;
            void Apply(PawnPoseEntry pose, int tick)
            {
                byte[] bytes = SyncWireCodec.EncodePawnPoseBatch(new PawnPoseBatchMessage(1, 2, tick, [pose]));
                Check(SyncWireCodec.TryDecodePawnPoseBatch(bytes, out var msg) && msg!.Poses.Single() == pose, "Wire mismatch");
                apply.Invoke(applier, [msg]);
            }

            wiggler.downedAngle = 307.99582f;
            if (pawn is Vehicle before) before.Angle = 15f;
            Apply(host, 100);
            if (pawn is Vehicle after)
                Check(host.Visual.FacingAngle == 294f && after.Angle == 294f, "Vehicle angle conflated with tilt or path");
            Check(wiggler.downedAngle == host.Visual.DownedAngle && pawn.pather.lastMoveDirection == 45f,
                "Body correction missing or movement heading overwritten");
            Apply(host with { Visual = host.Visual with { DownedAngle = 87f } }, 99);
            Check(wiggler.downedAngle == host.Visual.DownedAngle, "Older pose rolled back the body correction");
            Apply(host with { Flags = PawnPoseFlags.Downed, HeadingDeg = 90f, Visual = default }, 101);
            Check(wiggler.downedAngle == host.Visual.DownedAngle && pawn.pather.lastMoveDirection == 90f,
                "Legacy heading overwrote body angle");
            Apply(host with { Flags = PawnPoseFlags.Moving | PawnPoseFlags.Downed, HeadingDeg = 180f, Visual = default }, 102);
            Check(wiggler.downedAngle == host.Visual.DownedAngle && pawn.pather.lastMoveDirection == 180f,
                "Crawling heading overwrote body angle");
            var moving = host with { Flags = PawnPoseFlags.Moving, HeadingDeg = 45f, MoveProgress = .25f,
                Visual = new(60f, true, null, 0, null) };
            Apply(moving, 103);
            Check(!pawn.Downed && pawn.pather.Moving && !pawn.pather.MovingNow &&
                pawn.pather.nextCellCostTotal == 60 && pawn.pather.nextCellCostLeft == 45,
                "Standing or blocked walk diverged from host");
            Apply(host, 102);
            Check(!pawn.Downed, "Older pose left pawn downed");
            Apply(moving with { Visual = moving.Visual with { Blocked = false } }, 104);
            Check(pawn.pather.MovingNow, "Unblocked walk did not resume");
            Apply(moving with { Visual = new(1f, false, null, 0, null) }, 105);
            ClientAnimationDriver.NormalizeMovingPawnPatherForAnimation(pawn, 105, false);
            Check(pawn.pather.nextCellCostTotal == 1f && pawn.pather.nextCellCostLeft == .75f,
                "Real one-tick movement was rescaled");
            Apply(host, 106);
            Check(pawn.Downed && !pawn.pather.MovingNow, "Downed transition did not stop walk");
        }
        finally { Current.Game = previous; }
    }

    private static void AnimalWake()
    {
        var previous = Current.Game;
        try
        {
            var game = Bare<Game>();
            var map = Bare<Map>();
            map.info = new MapInfo { Size = new IntVec3(32, 1, 32) };
            map.spawnedThings = new ThingOwner<Thing>(map);
            typeof(Game).GetField("maps", Private)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            foreach (var (id, angle) in new[] { (47571, 90f), (47572, 270f) })
            {
                var pawn = Bare<Pawn>();
                pawn.thingIDNumber = id;
                pawn.holdingOwner = map.spawnedThings;
                pawn.def = new ThingDef { race = new RaceProperties { intelligence = Intelligence.Animal } };
                pawn.health = Bare<Pawn_HealthTracker>();
                typeof(Pawn_HealthTracker).GetField("healthState", Private)!.SetValue(pawn.health, PawnHealthState.Mobile);
                pawn.jobs = Bare<Pawn_JobTracker>();
                pawn.jobs.posture = PawnPosture.LayingOnGroundNormal;
                pawn.jobs.curJob = new Job { def = new JobDef { defName = "LayDown" } };
                var drawer = Bare<Pawn_DrawTracker>();
                drawer.renderer = Bare<PawnRenderer>();
                typeof(PawnRenderer).GetField("pawn", Private)!.SetValue(drawer.renderer, pawn);
                typeof(Pawn).GetField("drawer", Private)!.SetValue(pawn, drawer);
                Check(drawer.renderer.BodyAngle(PawnRenderFlags.None) == angle, "Expected vanilla animal tilt");
                ClientSyncApplier.ReconcilePawnPostureFromPoseFlags(pawn, PawnPoseFlags.Moving);
                Check(pawn.CurJob == null && pawn.GetPosture() == PawnPosture.Standing &&
                    drawer.renderer.BodyAngle(PawnRenderFlags.None) == 0, "Animal remained tilted after waking");
                ClientSyncApplier.ReconcilePawnPostureFromPoseFlags(pawn, PawnPoseFlags.LayingPosture);
                Check(drawer.renderer.BodyAngle(PawnRenderFlags.None) == angle, "Real sleep tilt was suppressed");
            }
        }
        finally { Current.Game = previous; }
    }

    private static void Posture()
    {
        var flags = PawnPoseFlags.LayingPosture | PawnPoseFlags.LayingInBed | PawnPoseFlags.LayingFaceUp;
        Check(ClientSyncApplier.DecodePostureFromPoseFlags(flags) == PawnPosture.LayingInBedFaceUp,
            "Face-up bed lost one of the two posture masks");
        var pawn = Bare<Pawn>();
        pawn.health = Bare<Pawn_HealthTracker>();
        Check(pawn.Dead, "Expected dead fixture");
        ClientSyncApplier.ReconcilePawnPostureFromPoseFlags(pawn, PawnPoseFlags.Moving);
        Check(pawn.Dead, "A pose resurrected a corpse");
    }

    private sealed class Vehicle : Pawn
    {
        public float Angle { get; set; }
        public override UnityEngine.Vector3 DrawPos => new(8.5f, 0, 9.5f);
    }
    private sealed class Remote : ThingComp { }
    private sealed class Local : ThingComp
    {
        public int Simulations;
        public override void CompTick() => Simulations++;
        public override List<PawnRenderNode> CompRenderNodes() => [];
        public void FlushPendingGameplayOnMainThread() => Simulations++;
    }

    private static void Registry()
    {
        var pawn = Bare<Vehicle>();
        pawn.Angle = 322f;
        var local = new Local();
        var comps = new List<ThingComp> { new Remote(), local };
        typeof(ThingWithComps).GetField("comps", Private)!.SetValue(pawn, comps);
        var ticks = new List<int>();
        bool guarded = true;
        PawnVisualRegistry.RegisterHostDriven(123, 2, typeof(Remote), _ => [42], (_, payload, dt) =>
        {
            guarded &= ClientAnimationDriver.IsRunningMirrorVisualCompTick;
            ticks.Add(dt);
            return payload[0] == 42;
        });
        var inputs = ClientAnimationDriver.CaptureRenderInputs(pawn, false);
        Check(inputs.FacingAngle == 322f && inputs.Channels?.Id == 123 &&
            inputs == ClientAnimationDriver.CaptureRenderInputs(pawn, false), "Facing or structural equality lost");
        PawnOrientation.Apply(pawn, 10f);
        Check(pawn.Angle == 10f, "Continuous facing not restored");
        var channel = new VisualChannel(99, 1, [3], inputs.Channels);
        PawnVisualRegistry.Apply(pawn, channel, 5);
        PawnVisualRegistry.Apply(pawn, new VisualChannel(123, 3, [42]), 6);
        PawnVisualRegistry.Apply(pawn, channel, 9);
        PawnVisualRegistry.Apply(pawn, channel, 8);
        PawnVisualRegistry.Apply(pawn, channel, 9);
        PawnVisualRegistry.Apply(pawn, channel, 55);
        Check(guarded && ticks.SequenceEqual([0, 4, 0, 6]), "Version, guard, stale sample or clock bound failed");
        comps.Add(new Remote());
        Check(PawnVisualRegistry.Capture(pawn) == null, "Ambiguous component matched");
        PawnVisualRegistry.StepLocal(local, 1, false);
        PawnVisualRegistry.StepLocal(local, 2, false);
        ClientAnimationDriver.FlushPawnVisualCompsOnMainThread(pawn);
        ticks.Clear();
        PawnVisualRegistry.RegisterVisualUpdate(typeof(Local), (_, dt) =>
        {
            guarded &= ClientAnimationDriver.IsRunningMirrorVisualCompTick;
            ticks.Add(dt);
        });
        PawnVisualRegistry.StepLocal(local, 2, false);
        PawnVisualRegistry.StepLocal(local, 3, false);
        PawnVisualRegistry.StepLocal(local, 3, false);
        PawnVisualRegistry.StepLocal(local, 5, true);
        PawnVisualRegistry.StepLocal(local, 8, false);
        ClientAnimationDriver.Reset();
        PawnVisualRegistry.StepLocal(local, 12, false);
        Check(guarded && ticks.SequenceEqual([1, 3]) && local.Simulations == 0, "Unsafe local simulation or clock drift");
    }

    private static void RenderWire()
    {
        var rig = new RigPose("Attack", 3, 356, 8, 12, 16, 55, -4, 20, 30, 400, .02f, 0, -1, 0, 0, 7);
        var pose = new PawnPoseEntry { ThingId = 45, Flags = PawnPoseFlags.Moving, HeadingDeg = 10,
            Visual = new(18.5f, false, "Walk", 723, new VisualChannel(1, 1, RigPoseBridge.Encode(rig),
                new VisualChannel(8, 2, [9, 10])), 123f) };
        var normal = new PawnPoseEntry { ThingId = 46 };
        byte[] Encode(PawnPoseEntry entry) => SyncWireCodec.EncodePawnPoseBatch(new(4, 3, 750, [normal, entry]));
        var bytes = Encode(pose);
        Check(SyncWireCodec.TryDecodePawnPoseBatch(bytes, out var msg) && msg!.Poses.SequenceEqual([normal, pose]),
            "Animation inputs or independent heading failed to roundtrip");
        for (int i = 0; i < bytes.Length; i++)
            Check(!SyncWireCodec.TryDecodePawnPoseBatch(bytes.AsSpan(0, i), out _), "Accepted truncated render inputs");
        Check(RigPoseBridge.TryDecode(pose.Visual.Channels!.Data, out var decoded) && decoded == rig,
            "Rig payload changed");
        Check(!RigPoseBridge.TryDecode(RigPoseBridge.Encode(rig with { Turn = float.NaN }), out _),
            "Accepted non-finite rig pose");
        Check(!SyncWireCodec.TryDecodePawnPoseBatch(Encode(pose with { Visual = pose.Visual with
            { DownedAngle = 23f } }), out _), "Moving pawn accepted a downed angle");
        Check(!SyncWireCodec.TryDecodePawnPoseBatch(Encode(pose with { Visual = pose.Visual with
            { FacingAngle = float.NaN } }), out _), "Invalid facing");
        bytes[^7] = 1;
        Check(!SyncWireCodec.TryDecodePawnPoseBatch(bytes, out _), "Duplicate channel IDs accepted");
        Check(!SyncWireCodec.TryDecodePawnPoseBatch(Encode(pose with { Flags = PawnPoseFlags.None }), out _),
            "Accepted walking data on stationary pawn");
    }

    private static void Animation()
    {
        var pawn = Bare<Pawn>();
        var drawer = Bare<Pawn_DrawTracker>();
        typeof(Pawn).GetField("drawer", Private)!.SetValue(pawn, drawer);
        drawer.renderer = Bare<PawnRenderer>();
        var tree = drawer.renderer.renderTree = new PawnRenderTree(pawn);
        var clip = new AnimationDef { defName = "RimCoop_TestPose", startOnRandomTick = true, durationTicks = 90 };
        DefDatabase<AnimationDef>.Add(clip);
        try
        {
            tree.currentAnimation = clip;
            tree.animationStartTick = 302;
            var inputs = ClientAnimationDriver.CaptureRenderInputs(pawn, false);
            tree.currentAnimation = null;
            tree.animationStartTick = -99999;
            ClientAnimationDriver.ApplyRenderInputs(pawn, inputs, 305);
            Check(tree.currentAnimation == clip && tree.animationStartTick == 302, "Random phase was lost");
            tree.rootNode = Bare<PawnRenderNode>();
            ClientAnimationDriver.ApplyRenderInputs(pawn, inputs, 313);
            Check(tree.rootNode != null, "Unchanged clip dirtied the tree");
            ClientAnimationDriver.ApplyRenderInputs(pawn, inputs with { StartTick = 333 }, 335);
            Check(tree.animationStartTick == 333 && tree.rootNode == null, "Same clip restart was lost");
            ClientAnimationDriver.ApplyRenderInputs(pawn, default, 340);
            Check(!drawer.renderer.HasAnimation, "Stopped animation remained active");
        }
        finally
        {
            typeof(DefDatabase<AnimationDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [clip]);
        }
    }

    private static void CheckRig(string dll)
    {
        var type = Assembly.LoadFrom(dll).GetType("GiantCreatureFramework.CompGiantRig", true)!;
        var binding = new RigPoseBridge.Binding(type);
        var comp = (ThingComp)RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("currentHeadingDeg", Private)!.SetValue(comp, 359f);
        type.GetField("oneShotElapsedTicks", Private)!.SetValue(comp, 23f);
        var frame = binding.Read(comp);
        RigPoseBridge.Register();
        var pawn = Bare<Pawn>();
        typeof(ThingWithComps).GetField("comps", Private)!.SetValue(pawn, new List<ThingComp> { comp });
        var channel = PawnVisualRegistry.Capture(pawn);
        Check(channel is { Id: 1, Version: 1 } && RigPoseBridge.TryDecode(channel.Data, out var sample) &&
            sample == frame, "Installed rig was not registered or encoded");
        Check(frame.Heading == 359f && frame.Elapsed == 23f && frame.Clip == "", "Installed rig capture failed");
        var mirror = (ThingComp)RuntimeHelpers.GetUninitializedObject(type);
        var attack = frame with { State = 3, Heading = 1f, HeadingStep = 2f, LookTarget = 5f, Steering = 7 };
        Check(binding.RestoreInputs(mirror, attack) && binding.Read(mirror) == attack, "Rig phase or heading changed");
        var walk = attack with { State = 1, Walk = 21.3f, Elapsed = 0f, Steering = 1 };
        Check(binding.RestoreInputs(mirror, walk) && binding.Read(mirror) == walk, "Attack did not give way to walk");
        Check(!binding.RestoreInputs(mirror, attack with { State = 255 }) && binding.Read(mirror) == walk,
            "Unknown rig state partially changed the live rig");
    }

    private static void Wire()
    {
        var body = new PawnPoseEntry(73, 8, 9, 8, 9, 0, 8.5f, 9.5f, 110.19519f, 0, Body);
        var legacy = body with { ThingId = 74, Flags = PawnPoseFlags.Downed, HeadingDeg = 270f };
        byte[] Encode(float angle) => SyncWireCodec.EncodePawnPoseBatch(
            new PawnPoseBatchMessage(1, 2, 100, [legacy, body with { HeadingDeg = angle }]));
        byte[] bytes = Encode(body.HeadingDeg);
        Check(bytes.Length == 18 + 2 * 30 && bytes[47] == 4 && bytes[^1] == 20,
            "Legacy pose layout or flag assignments changed");
        Check(SyncWireCodec.TryDecodePawnPoseBatch(bytes, out var msg) && msg!.Poses.SequenceEqual([legacy, body]),
            "Mixed pose batch did not preserve angle semantics");
        foreach (float angle in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            Check(!SyncWireCodec.TryDecodePawnPoseBatch(Encode(angle), out var bad) && bad == null,
                "Non-finite angle accepted a partial pose batch");
    }

    private static void Snapshot()
    {
        var publisher = new HostSyncPublisher();
        var poses = (Dictionary<int, PawnPoseEntry>)typeof(HostSyncPublisher).GetField("_lastPawnPoses", Private)!
            .GetValue(publisher)!;
        poses[1] = new PawnPoseEntry { ThingId = 1, Flags = PawnPoseFlags.Downed, Visual = new() { DownedAngle = 110.19519f } };
        poses[2] = poses[1] with { ThingId = 2, Flags = PawnPoseFlags.Moving, Visual = default };
        poses[3] = poses[1] with { ThingId = 3, Flags = PawnPoseFlags.Downed | PawnPoseFlags.Drafted };
        publisher.NotifySnapshotStarted();
        Check(poses.Count == 1 && poses.ContainsKey(2) &&
              typeof(HostSyncPublisher).GetField("_forcePoseFlush", Private)!.GetValue(publisher) is true,
            "New mirror must receive stationary angles without invalidating unrelated movement");
    }
}
