using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;
using Verse.AI;
using Reservation = Verse.AI.ReservationManager.Reservation;

internal static class WorkReservationChecks
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static void Run(Action<string, Action> run)
    {
        run("WorkReservations_JobIdentityAndRelease", () => Exercise("release"));
        run("WorkReservations_RejectPartialSnapshot", () => Exercise("malformed"));
        run("WorkReservations_DelayedTarget", () => Exercise("delayed"));
        run("WorkReservations_LeavesControl", () => Exercise("departed"));
        run("WorkReservations_PacketRetry", () => Exercise("retry"));
        run("WorkReservations_NewerSnapshotSupersedesRetry", () => Exercise("superseded"));
        run("WorkReservations_ResetDiscardsRetry", () => Exercise("reset"));
        run("WorkReservations_NativeBedAvailability", () => Exercise("bed"));
        run("WorkReservations_ExternalPredatorHuntSyncAndClear", () => Exercise("predator"));
    }

    private static void Exercise(string scenario)
    {
        var oldGame = Current.Game;
        var def = new JobDef { defName = "RimCoopTestWorkReservation" };
        DefDatabase<JobDef>.Add(def);
        try
        {
            var game = Bare<Game>();
            var map = Bare<Map>();
            map.uniqueID = 42;
            map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
            map.mapPawns = new MapPawns(map);
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.reservationManager = new ReservationManager(map);
            typeof(Game).GetField("maps", Fields)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            var faction = Bare<Faction>();
            faction.def = new FactionDef { isPlayer = true };
            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 73;
            pawn.def = new ThingDef { race = new RaceProperties { intelligence = Intelligence.Humanlike } };
            pawn.health = Bare<Pawn_HealthTracker>();
            pawn.mindState = Bare<Pawn_MindState>();
            pawn.mindState.mentalStateHandler = Bare<MentalStateHandler>();
            pawn.jobs = new Pawn_JobTracker(pawn);
            typeof(Thing).GetField("mapIndexOrState", Fields)!.SetValue(pawn, (sbyte)0);
            typeof(Thing).GetField("factionInt", Fields)!.SetValue(pawn, faction);
            ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", Fields)!.GetValue(map.mapPawns)!).Add(pawn);
            var item = Bare<Thing>();
            item.thingIDNumber = 74;
            map.listerThings.AllThings.Add(item);
            var cell = new IntVec3(8, 0, 4);
            var claims = map.reservationManager.ReservationsReadOnly;
            var outsider = Bare<Pawn>();
            outsider.thingIDNumber = 75;
            var unrelated = new Reservation(outsider, new Job { def = def, loadID = 90 }, 1, -1, cell, null);
            claims.Add(unrelated);
            string idle = WorkReservationSync.Capture(map);
            if (scenario == "predator")
            {
                var huntDef = JobDefOf.PredatorHunt ?? new JobDef { defName = "PredatorHunt" };
                bool addedHuntDef = DefDatabase<JobDef>.GetNamedSilentFail(huntDef.defName) == null;
                if (addedHuntDef) DefDatabase<JobDef>.Add(huntDef);
                var prevPredDef = JobDefOf.PredatorHunt;
                JobDefOf.PredatorHunt = huntDef;
                try
                {
                    var predator = Bare<Pawn>();
                    predator.thingIDNumber = 78;
                    predator.def = new ThingDef { race = new RaceProperties { intelligence = Intelligence.Animal } };
                    predator.health = Bare<Pawn_HealthTracker>();
                    typeof(Pawn_HealthTracker).GetField("healthState", Fields)!.SetValue(predator.health, PawnHealthState.Mobile);
                    predator.mindState = Bare<Pawn_MindState>();
                    predator.mindState.mentalStateHandler = Bare<MentalStateHandler>();
                    predator.jobs = new Pawn_JobTracker(predator);
                    typeof(Thing).GetField("mapIndexOrState", Fields)!.SetValue(predator, (sbyte)0);
                    ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", Fields)!.GetValue(map.mapPawns)!).Add(predator);

                    var huntJob = new Job { def = huntDef, loadID = 95, targetA = pawn };
                    predator.jobs.curJob = huntJob;
                    string huntingPayload = WorkReservationSync.Capture(map);

                    // Clear on mirror and verify PredatorHunt syncs with prey targetA intact.
                    predator.jobs.curJob = null;
                    predator.jobs.curDriver = null;
                    Check(WorkReservationSync.TryApply(map, huntingPayload, out bool predUnresolved) && !predUnresolved,
                        "predator hunt payload must apply cleanly");
                    Check(predator.CurJob?.def == huntDef && predator.CurJob.targetA.Thing == pawn,
                        "mirror predator must receive PredatorHunt CurJob targeting the player pawn");

                    // Once predator stops hunting, subsequent capture without it must retire the stale hunt job.
                    predator.jobs.curJob = null;
                    string stoppedPayload = WorkReservationSync.Capture(map);
                    predator.jobs.curJob = huntJob;
                    Check(WorkReservationSync.TryApply(map, stoppedPayload) && predator.CurJob == null,
                        "retiring predator hunt must clear stale mirror combat job");
                }
                finally
                {
                    JobDefOf.PredatorHunt = prevPredDef;
                    if (addedHuntDef)
                        typeof(DefDatabase<JobDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                            .Invoke(null, [huntDef]);
                }
                return;
            }
            if (scenario == "bed")
            {
                map.physicalInteractionReservationManager = new();
                var patient = Bare<Pawn>();
                patient.thingIDNumber = 76;
                patient.def = pawn.def;
                typeof(Thing).GetField("mapIndexOrState", Fields)!.SetValue(patient, (sbyte)0);
                typeof(Thing).GetField("factionInt", Fields)!.SetValue(patient, faction);
                var bed = Bare<Building_Bed>();
                bed.thingIDNumber = 77;
                bed.def = new ThingDef { category = ThingCategory.Building };
                bed.stackCount = 1;
                typeof(Thing).GetField("mapIndexOrState", Fields)!.SetValue(bed, (sbyte)0);
                map.listerThings.AllThings.AddRange([patient, bed]);
                bool Available() => map.reservationManager.CanReserve(patient, bed);
                Check(Available(), "unclaimed bed should be available");
                var rescue = new Job { def = def, loadID = 94, targetA = patient, targetB = bed, playerForced = true };
                pawn.jobs.curJob = rescue;
                claims.Add(new Reservation(pawn, rescue, 1, -1, patient, null));
                claims.Add(new Reservation(pawn, rescue, 1, -1, bed, null));
                var assigned = WorkReservationSync.Capture(map);
                Check(!Available(), "host patient must respect the rescuer's claim");
                claims.RemoveRange(1, 2);
                pawn.jobs.curJob = null;
                Check(Available() && WorkReservationSync.TryApply(map, assigned) && !Available(),
                    "native bed check must follow the host even while paused");
                Check(WorkReservationSync.TryApply(map, idle) && Available(), "bed must reopen after cancellation");
                return;
            }
            var job = new Job { def = def, loadID = 91, targetA = item, targetB = cell, count = 2, playerForced = true };
            var queued = new Job { def = def, loadID = 92 };
            pawn.jobs.curJob = job;
            claims.Add(new Reservation(pawn, job, 1, -1, cell, null));
            claims.Add(new Reservation(pawn, job, 3, 2, item, null));
            claims.Add(new Reservation(pawn, queued, 1, -1, item, null));
            string active = WorkReservationSync.Capture(map);
            Check(active != idle, "job and claims must change the payload");
            claims.RemoveRange(1, 3);
            var stale = new Job { def = def, loadID = 72 };
            pawn.jobs.curJob = stale;
            if (scenario is "retry" or "superseded" or "reset")
            {
                var mirror = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", BindingFlags.Static | BindingFlags.NonPublic)!;
                var previous = mirror.GetValue(null);
                var state = Current.ProgramState;
                try
                {
                    mirror.SetValue(null, new System.WeakReference<Game>(game));
                    Current.ProgramState = ProgramState.Playing;
                    var applier = new ClientSyncApplier();
                    bool Receive(string payload, long epoch = 1)
                    {
                        var bytes = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(
                            epoch, map.uniqueID, MapSubstateKind.WorkReservations, payload));
                        return applier.HandlePacket(1, new IncomingPacket(1, PacketType.MapSubstateScribe, bytes, bytes.Length));
                    }
                    map.listerThings.AllThings.RemoveAt(0);
                    Check(Receive(active) && pawn.CurJob == stale, "apply waits for target spawn");
                    Check(!Receive(idle, 2) && pawn.CurJob == stale, "reject another epoch");
                    if (scenario == "superseded") Check(Receive(idle), "new idle snapshot");
                    if (scenario == "reset") applier.Reset();
                    map.listerThings.AllThings.Add(item);
                    applier.TickUiMaintenance(Environment.TickCount64 + 500);
                    if (scenario == "retry")
                        Check(pawn.CurJob?.loadID == 91 && pawn.CurJob.targetA.Thing == item && claims.Count == 4,
                            "maintenance retries the original payload after spawn");
                    else Check(pawn.CurJob == (scenario == "reset" ? stale : null) && claims.SequenceEqual([unrelated]),
                        "a discarded payload must never resurrect a job");
                }
                finally
                {
                    mirror.SetValue(null, previous);
                    Current.ProgramState = state;
                }
                return;
            }
            if (scenario == "malformed")
            {
                Check(!WorkReservationSync.TryApply(map, active[..^4]), "truncated final claim");
                map.uniqueID++;
                Check(!WorkReservationSync.TryApply(map, active), "other map");
                Check(pawn.CurJob == stale && claims.SequenceEqual([unrelated]), "reject without partial writes");
                return;
            }
            if (scenario == "delayed")
            {
                map.listerThings.AllThings.RemoveAt(0);
                Check(WorkReservationSync.TryApply(map, active, out bool pending) && pending &&
                    pawn.CurJob == stale && claims.SequenceEqual([unrelated]), "defer until target arrives");
                map.listerThings.AllThings.Add(item);
            }
            Check(WorkReservationSync.TryApply(map, active, out bool unresolved) && !unresolved, "apply active job");
            var live = pawn.CurJob;
            Check(live?.loadID == 91 && live.targetA.Thing == item && live.targetB.Cell == cell &&
                live.count == 2 && live.playerForced, "native job and targets");
            Check(pawn.jobs.curDriver != null && ReferenceEquals(pawn.jobs.curDriver.job, live) &&
                ReferenceEquals(pawn.jobs.curDriver.pawn, pawn) && !pawn.jobs.curDriver.asleep,
                "passive curDriver must accompany mirrored curJob for ColonistBar.DrawIcons");
            var initialDriver = pawn.jobs.curDriver;
            Check(claims.Count == 4 && claims[0] == unrelated && claims[1].Job == live && claims[2].Job == live &&
                claims[2].StackCount == 2 && claims[2].MaxPawns == 3 && claims[3].Job.loadID == 92,
                "share current job, retain distinct queued job and unrelated claims");
            Check(WorkReservationSync.TryApply(map, active) && pawn.CurJob == live &&
                ReferenceEquals(pawn.jobs.curDriver, initialDriver) && claims.Count == 4,
                "replay preserves job and driver identity without duplicating reservations");
            if (scenario == "steady")
            {
                var skillDef = new SkillDef { defName = "RimCoop_TestSkill_363L2", skillLabel = "TestSkill" };
                DefDatabase<SkillDef>.Add(skillDef);
                try
                {
                    WorkReservationSync.ApplyMirroredDriverState(pawn, isAsleep: true, activeSkill: skillDef);
                    string asleepSkilled = WorkReservationSync.Capture(map);
                    WorkReservationSync.ApplyMirroredDriverState(pawn, isAsleep: false, activeSkill: null);
                    Check(!pawn.jobs.curDriver!.asleep && pawn.jobs.curDriver.ActiveSkill == null,
                        "#363-L2: reset driver asleep/ActiveSkill before replay");
                    Check(WorkReservationSync.TryApply(map, asleepSkilled) &&
                        pawn.jobs.curDriver.asleep &&
                        ReferenceEquals(pawn.jobs.curDriver.ActiveSkill, skillDef),
                        "#363-L2: WORK2 Capture/TryApply must round-trip curDriver.asleep and ActiveSkill");
                    Check(WorkReservationSync.TryApply(map, active) &&
                        !pawn.jobs.curDriver.asleep &&
                        pawn.jobs.curDriver.ActiveSkill == null,
                        "#363-L2: WORK2 replay with awake/no-skill must clear asleep and ActiveSkill");
                }
                finally
                {
                    typeof(DefDatabase<SkillDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                        .Invoke(null, [skillDef]);
                }
            }
            if (scenario == "departed")
            {
                var local = new Reservation(pawn, queued, 1, -1, cell, null);
                claims.Add(local);
                typeof(Thing).GetField("factionInt", Fields)!.SetValue(pawn, null);
                Check(WorkReservationSync.TryApply(map, WorkReservationSync.Capture(map)) &&
                    claims.SequenceEqual([unrelated, local]), "remove only mirror-owned claims for departed colonist");
                return;
            }
            Check(WorkReservationSync.TryApply(map, idle) && pawn.CurJob == null && pawn.jobs.curDriver == null &&
                claims.SequenceEqual([unrelated]), "release only this colonist's claims and clear old work");
        }
        finally
        {
            Current.Game = oldGame;
            typeof(DefDatabase<JobDef>).GetMethod("Remove", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [def]);
        }
    }
}
