using System.Runtime.CompilerServices;
using RimCoop.Core;
using RimCoop.Net;
using RimWorld;
using Verse;
using Verse.AI;
using Reservation = Verse.AI.ReservationManager.Reservation;

namespace RimCoop.Sync;

// A job report only affects the inspect string. Work scanners consult the actual
// reservation list and CurJob, including while the simulation is paused.
internal static class WorkReservationSync
{
    private const string LegacyPrefix = "WORK1:";
    private const string LegacyV2Prefix = "WORK2:";
    private const string LegacyV3Prefix = "WORK3:";
    private const string Prefix = "WORK4:";
    private const int MaxActors = 4096, MaxClaims = 65536, MaxQueuedJobsPerPawn = 64, MaxBytes = 4 * 1024 * 1024;
    private static readonly ConditionalWeakTable<ReservationManager, HashSet<Reservation>> MirroredClaims = new();
    private static readonly ConditionalWeakTable<Map, HashSet<int>> MirroredExternalActors = new();
    private static readonly ConditionalWeakTable<JobDriver, Toil> PassiveActiveSkillToils = new();
    private static readonly System.Reflection.FieldInfo? JobDriverToilsField =
        typeof(JobDriver).GetField("toils", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? JobDriverCurToilIndexField =
        typeof(JobDriver).GetField("curToilIndex", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo? JobQueueJobsField =
        typeof(JobQueue).GetField("jobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static bool Controlled(Pawn p) => p.jobs != null && p.IsColonistPlayerControlled;

    internal static bool IsTrackedExternalCombatJob(Pawn? p)
    {
        if (p?.jobs == null || p.Dead || p.IsColonistPlayerControlled)
            return false;

        var job = p.CurJob;
        var def = job?.def;
        if (def == null)
            return false;

        if (def == JobDefOf.PredatorHunt &&
            job!.targetA.Thing is Pawn prey &&
            prey.Faction?.IsPlayer == true)
        {
            return true;
        }

        if ((def == JobDefOf.AttackMelee || def == JobDefOf.AttackStatic) &&
            job!.targetA.Thing is Pawn target &&
            target.Faction?.IsPlayer == true)
        {
            return true;
        }

        return false;
    }

    private static bool ShouldCaptureActor(Pawn p) => Controlled(p) || IsTrackedExternalCombatJob(p);

    internal static string Capture(Map map)
    {
        if (map.mapPawns == null || map.reservationManager == null) return string.Empty;
        var claims = map.reservationManager.ReservationsReadOnly;
        if (claims.Count > MaxClaims) return string.Empty;
        var grouped = claims.ToLookup(r => r.Claimant);
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(map.uniqueID);
        w.Write(0);
        int n = 0;
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            bool controlled = Controlled(pawn);
            if (!controlled && !IsTrackedExternalCombatJob(pawn)) continue;
            if (++n > MaxActors) return string.Empty;
            w.Write(pawn.thingIDNumber);
            var current = pawn.CurJob;
            w.Write(current != null);
            if (current != null)
            {
                if (current.def == null) return string.Empty;
                WriteJob(w, current);
                WriteTarget(w, current.targetA);
                WriteTarget(w, current.targetB);
                WriteTarget(w, current.targetC);
                w.Write(current.count);
                w.Write(current.playerForced);
                WireBuf.WriteUInt16String(w, current.workGiverDef?.defName);
                var curDriver = pawn.jobs!.curDriver;
                w.Write(curDriver?.asleep == true);
                WireBuf.WriteUInt16String(w, TryReadActiveSkill(curDriver)?.defName);
                w.Write(current.swimming);
            }
            var rows = controlled
                ? grouped[pawn].Where(static r => r?.Job?.def != null).ToList()
                : new List<Reservation>();
            w.Write(rows.Count);
            foreach (var r in rows)
            {
                WriteJob(w, r.Job);
                WriteTarget(w, r.Target);
                w.Write(r.MaxPawns);
                w.Write(r.StackCount);
                WireBuf.WriteUInt16String(w, r.Layer?.defName);
            }
            var qJobs = new List<Job>();
            if (controlled && pawn.jobs?.jobQueue is { Count: > 0 } jq)
            {
                int qCap = Math.Min(jq.Count, MaxQueuedJobsPerPawn);
                for (int qi = 0; qi < qCap; qi++)
                {
                    var qj = jq[qi]?.job;
                    if (qj?.def != null)
                        qJobs.Add(qj);
                }
            }
            w.Write(qJobs.Count);
            for (int qi = 0; qi < qJobs.Count; qi++)
            {
                var qj = qJobs[qi];
                WriteJob(w, qj);
                WriteTarget(w, qj.targetA);
                WriteTarget(w, qj.targetB);
                WriteTarget(w, qj.targetC);
                w.Write(qj.playerForced);
            }
            if (stream.Length > MaxBytes) return string.Empty;
        }
        stream.Position = sizeof(int);
        w.Write(n);
        return Prefix + Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void WriteJob(BinaryWriter w, Job job)
    {
        w.Write(job.loadID);
        WireBuf.WriteUInt16String(w, job.def.defName);
    }

    private static void WriteTarget(BinaryWriter w, LocalTargetInfo target)
    {
        if (target.HasThing) w.Write(target.Thing.thingIDNumber);
        else if (!target.IsValid) w.Write(-1);
        else
        {
            w.Write(-2);
            w.Write(target.Cell.x);
            w.Write(target.Cell.z);
        }
    }

    private readonly record struct CurrentJob(Job Job, LocalTargetInfo A, LocalTargetInfo B,
        LocalTargetInfo C, int Count, bool Forced, WorkGiverDef? Giver, bool HasDriverState, bool IsAsleep, SkillDef? ActiveSkill, bool IsSwimming);

    internal static bool TryApply(Map map, string payload) => TryApply(map, payload, out _);

    internal static bool TryApply(Map map, string payload, out bool unresolved)
    {
        unresolved = false;
        if (map.mapPawns == null || map.reservationManager == null || string.IsNullOrEmpty(payload) ||
            payload.Length > MaxBytes * 2) return false;
        bool hasDriverState;
        bool hasSwimmingState;
        bool hasJobQueue;
        int prefixLen;
        if (payload.StartsWith(Prefix, StringComparison.Ordinal))
        {
            hasDriverState = true;
            hasSwimmingState = true;
            hasJobQueue = true;
            prefixLen = Prefix.Length;
        }
        else if (payload.StartsWith(LegacyV3Prefix, StringComparison.Ordinal))
        {
            hasDriverState = true;
            hasSwimmingState = true;
            hasJobQueue = false;
            prefixLen = LegacyV3Prefix.Length;
        }
        else if (payload.StartsWith(LegacyV2Prefix, StringComparison.Ordinal))
        {
            hasDriverState = true;
            hasSwimmingState = false;
            hasJobQueue = false;
            prefixLen = LegacyV2Prefix.Length;
        }
        else if (payload.StartsWith(LegacyPrefix, StringComparison.Ordinal))
        {
            hasDriverState = false;
            hasSwimmingState = false;
            hasJobQueue = false;
            prefixLen = LegacyPrefix.Length;
        }
        else
        {
            return false;
        }
        try
        {
            var bytes = Convert.FromBase64String(payload[prefixLen..]);
            if (bytes.Length > MaxBytes) return false;
            using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
            if (reader.ReadInt32() != map.uniqueID) return false;
            int actors = reader.ReadInt32();
            if (!WireBuf.ValidateCount(actors, 0, MaxActors)) return false;
            var things = new Dictionary<int, Thing>();
            EntityLookup.PopulateThingIndex(map, things);
            foreach (var p in map.mapPawns.AllPawnsSpawned)
            {
                things[p.thingIDNumber] = p;
                if (p.carryTracker?.CarriedThing is { } item) things[item.thingIDNumber] = item;
                if (p.inventory?.innerContainer is { } inventory)
                    foreach (var held in inventory) things.TryAdd(held.thingIDNumber, held);
            }
            var seen = new HashSet<int>();
            var staged = new Dictionary<Pawn, CurrentJob?>();
            var stagedQueues = new Dictionary<Pawn, List<Job>>();
            var stagedControlled = new HashSet<Pawn>();
            var incoming = new List<Reservation>();
            int total = 0;
            for (int i = 0; i < actors; i++)
            {
                int actorId = reader.ReadInt32();
                if (actorId < 0 || !seen.Add(actorId)) return false;
                var pawn = things.GetValueOrDefault(actorId) as Pawn;
                bool isControlled = pawn != null && Controlled(pawn) && pawn.Map == map;
                bool ready = pawn != null && pawn.jobs != null && pawn.Map == map;
                var jobs = new Dictionary<int, Job>();
                if (ready && pawn!.CurJob is { } old) jobs[old.loadID] = old;
                CurrentJob? current = null;
                int first = incoming.Count;
                bool jobReady = ready;
                if (ReadFlag(reader))
                {
                    var job = ReadJob(ref jobReady);
                    var a = ReadTarget(ref jobReady);
                    var b = ReadTarget(ref jobReady);
                    var c = ReadTarget(ref jobReady);
                    int count = reader.ReadInt32();
                    bool forced = ReadFlag(reader);
                    var giver = ReadDef<WorkGiverDef>(ref jobReady);
                    bool isAsleep = false;
                    SkillDef? activeSkill = null;
                    bool isSwimming = false;
                    if (hasDriverState)
                    {
                        isAsleep = ReadFlag(reader);
                        if (!WireBuf.TryReadUInt16String(reader, out var skillName, 1024)) throw new InvalidDataException();
                        if (skillName.Length > 0)
                            activeSkill = DefDatabase<SkillDef>.GetNamedSilentFail(skillName);
                        if (hasSwimmingState)
                            isSwimming = ReadFlag(reader);
                    }
                    if (job != null) current = new(job, a, b, c, count, forced, giver, hasDriverState, isAsleep, activeSkill, isSwimming);
                }
                int rows = reader.ReadInt32();
                if (!WireBuf.ValidateCount(rows, 0, MaxClaims - total)) return false;
                total += rows;
                bool claimsReady = isControlled;
                for (int j = 0; j < rows; j++)
                {
                    bool rowReady = isControlled;
                    var job = ReadJob(ref rowReady);
                    var target = ReadTarget(ref rowReady);
                    int max = reader.ReadInt32(), stack = reader.ReadInt32();
                    var layer = ReadDef<ReservationLayerDef>(ref rowReady);
                    if (max < -1 || stack < -1) return false;
                    if (rowReady && target.IsValid && job != null && max >= 1 && stack != 0)
                        incoming.Add(new Reservation(pawn!, job, max, stack, target, layer));
                    else if (isControlled && max >= 1 && stack != 0)
                        claimsReady = false;
                }
                List<Job>? queuedForPawn = null;
                if (hasJobQueue)
                {
                    int qCount = reader.ReadInt32();
                    if (!WireBuf.ValidateCount(qCount, 0, MaxQueuedJobsPerPawn)) return false;
                    queuedForPawn = new List<Job>(qCount);
                    for (int qi = 0; qi < qCount; qi++)
                    {
                        bool qOk = isControlled;
                        var qJob = ReadJob(ref qOk);
                        var qA = ReadTarget(ref qOk);
                        var qB = ReadTarget(ref qOk);
                        var qC = ReadTarget(ref qOk);
                        bool qForced = ReadFlag(reader);
                        if (qOk && qJob != null)
                        {
                            qJob.targetA = qA;
                            qJob.targetB = qB;
                            qJob.targetC = qC;
                            qJob.playerForced = qForced;
                            queuedForPawn.Add(qJob);
                        }
                    }
                }
                // Apply CurJob independently of reservation rows so one transient unresolved
                // reservation target never leaves a mirror colonist frozen in a stale combat job.
                if (ready && jobReady)
                {
                    staged.Add(pawn!, current);
                    if (isControlled)
                    {
                        stagedControlled.Add(pawn!);
                        if (hasJobQueue && queuedForPawn != null)
                            stagedQueues[pawn!] = queuedForPawn;
                    }
                }
                if (!ready || !jobReady || (isControlled && !claimsReady))
                {
                    unresolved = true;
                    if (!isControlled || !claimsReady)
                        incoming.RemoveRange(first, incoming.Count - first);
                }

                T? ReadDef<T>(ref bool okFlag) where T : Def
                {
                    if (!WireBuf.TryReadUInt16String(reader, out var name, 1024)) throw new InvalidDataException();
                    if (name.Length == 0) return null;
                    var def = DefDatabase<T>.GetNamedSilentFail(name);
                    if (def == null) okFlag = false;
                    return def;
                }

                Job? ReadJob(ref bool okFlag)
                {
                    int id = reader.ReadInt32();
                    var def = ReadDef<JobDef>(ref okFlag);
                    if (id < 0 || def == null) { okFlag = false; return null; }
                    if (jobs.TryGetValue(id, out var job))
                    {
                        if (job.def != def) okFlag = false;
                        return job;
                    }
                    // Job(def) would advance the mirror's unique ID counter.
                    return jobs[id] = new Job { def = def, loadID = id };
                }

                LocalTargetInfo ReadTarget(ref bool okFlag)
                {
                    int id = reader.ReadInt32();
                    if (id == -1) return LocalTargetInfo.Invalid;
                    if (id == -2)
                    {
                        var cell = new IntVec3(reader.ReadInt32(), 0, reader.ReadInt32());
                        if (!cell.InBounds(map)) throw new InvalidDataException();
                        return cell;
                    }
                    if (id < 0) throw new InvalidDataException();
                    if (things.TryGetValue(id, out var thing) && !thing.Destroyed && thing is not Corpse { Bugged: true })
                        return thing;
                    okFlag = false;
                    return LocalTargetInfo.Invalid;
                }
            }
            if (reader.BaseStream.Position != bytes.Length) return false;
            // Do not run StartJob, cleanup, reservation callbacks, or third-party toils.
            // Keep an existing driver's private state only while its job survives.
            var externalTracked = MirroredExternalActors.GetOrCreateValue(map);
            var retiredExternal = new List<int>();
            foreach (int prevExtId in externalTracked)
            {
                if (seen.Contains(prevExtId))
                    continue;
                retiredExternal.Add(prevExtId);
                if (things.GetValueOrDefault(prevExtId) is Pawn extPawn &&
                    extPawn.jobs != null &&
                    !Controlled(extPawn))
                {
                    bool wasSwimming = extPawn.jobs.curJob?.swimming == true;
                    extPawn.jobs.curJob = null;
                    extPawn.jobs.curDriver = null;
                    if (wasSwimming)
                    {
                        try { extPawn.Drawer?.renderer?.renderTree?.SetDirty(); } catch { }
                    }
                }
            }
            foreach (int id in retiredExternal)
                externalTracked.Remove(id);

            foreach (var (pawn, state) in staged)
            {
                if (!stagedControlled.Contains(pawn))
                    externalTracked.Add(pawn.thingIDNumber);

                var tracker = pawn.jobs;
                bool prevSwimming = tracker.curJob?.swimming == true;
                if (state is { } s)
                {
                    s.Job.targetA = s.A;
                    s.Job.targetB = s.B;
                    s.Job.targetC = s.C;
                    s.Job.count = s.Count;
                    s.Job.playerForced = s.Forced;
                    s.Job.workGiverDef = s.Giver;
                    s.Job.swimming = s.IsSwimming;
                }
                if (tracker.curJob == state?.Job)
                {
                    if (prevSwimming != (tracker.curJob?.swimming == true))
                    {
                        try { pawn.Drawer?.renderer?.renderTree?.SetDirty(); } catch { }
                    }
                    EnsurePassiveCurDriver(pawn);
                    if (state is { HasDriverState: true } sameState)
                        ApplyMirroredDriverState(pawn, sameState.IsAsleep, sameState.ActiveSkill);
                    if (hasJobQueue && stagedQueues.TryGetValue(pawn, out var sameQueue) && tracker.jobQueue != null)
                    {
                        if (JobQueueJobsField?.GetValue(tracker.jobQueue) is List<QueuedJob> rawSameQueue)
                            rawSameQueue.Clear();
                        else
                            tracker.jobQueue.Clear(pawn, canReturnToPool: false);
                        for (int qi = 0; qi < sameQueue.Count; qi++)
                            tracker.jobQueue.EnqueueLast(sameQueue[qi]);
                    }
                    continue;
                }
                bool prevHadMoodState = tracker.curDriver != null &&
                    (tracker.curDriver.asleep || TryReadActiveSkill(tracker.curDriver) != null);
                tracker.curJob = state?.Job;
                tracker.curDriver = null;
                if (prevSwimming != (tracker.curJob?.swimming == true))
                {
                    try { pawn.Drawer?.renderer?.renderTree?.SetDirty(); } catch { }
                }
                EnsurePassiveCurDriver(pawn);
                if (state is { HasDriverState: true } newState)
                {
                    ApplyMirroredDriverState(pawn, newState.IsAsleep, newState.ActiveSkill);
                    if (prevHadMoodState && !newState.IsAsleep && newState.ActiveSkill == null)
                        ThingScribeSerializer.RefreshSituationalThoughts(pawn);
                }
                else if (prevHadMoodState)
                {
                    ThingScribeSerializer.RefreshSituationalThoughts(pawn);
                }
                if (hasJobQueue && stagedQueues.TryGetValue(pawn, out var mirroredQueue) && tracker.jobQueue != null)
                {
                    if (JobQueueJobsField?.GetValue(tracker.jobQueue) is List<QueuedJob> rawQueue)
                        rawQueue.Clear();
                    else
                        tracker.jobQueue.Clear(pawn, canReturnToPool: false);
                    for (int qi = 0; qi < mirroredQueue.Count; qi++)
                        tracker.jobQueue.EnqueueLast(mirroredQueue[qi]);
                }
            }
            var live = map.reservationManager.ReservationsReadOnly;
            // If a colonist leaves player control, retire only the claims we installed.
            // Unresolved actors still present in the packet keep their last good state.
            var mirrored = MirroredClaims.GetOrCreateValue(map.reservationManager);
            live.RemoveAll(r => r.Claimant != null && (stagedControlled.Contains(r.Claimant) ||
                (mirrored.Contains(r) && !seen.Contains(r.Claimant.thingIDNumber))));
            mirrored.IntersectWith(live);
            mirrored.UnionWith(incoming);
            live.AddRange(incoming);
            return true;
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException)
        {
            return false;
        }
    }

    private sealed class PassiveMirrorJobDriver : JobDriver
    {
        public override bool TryMakePreToilReservations(bool errorOnFailed) => true;
        protected override IEnumerable<Toil> MakeNewToils() => Array.Empty<Toil>();
    }

    internal static void EnsurePassiveCurDriver(Pawn? pawn)
    {
        if (pawn?.jobs is not { } tracker) return;
        SanitizePawnJobTargets(pawn);
        var job = tracker.curJob;
        if (job == null)
        {
            tracker.curDriver = null;
            return;
        }
        if (tracker.curDriver != null &&
            ReferenceEquals(tracker.curDriver.job, job) &&
            ReferenceEquals(tracker.curDriver.pawn, pawn))
        {
            return;
        }

        JobDriver? driver = null;
        if (job.def?.driverClass is { IsAbstract: false } driverType &&
            typeof(JobDriver).IsAssignableFrom(driverType))
        {
            try
            {
                driver = job.MakeDriver(pawn);
            }
            catch
            {
                driver = null;
            }
        }

        driver ??= new PassiveMirrorJobDriver
        {
            pawn = pawn,
            job = job
        };
        tracker.curDriver = driver;
    }

    internal static SkillDef? TryReadActiveSkill(JobDriver? driver)
    {
        if (driver == null) return null;
        try
        {
            return driver.ActiveSkill;
        }
        catch
        {
            return null;
        }
    }

    internal static void ApplyMirroredDriverState(Pawn? pawn, bool isAsleep, SkillDef? activeSkill)
    {
        var driver = pawn?.jobs?.curDriver;
        if (driver == null) return;

        bool changed = driver.asleep != isAsleep;
        driver.asleep = isAsleep;

        SkillDef? prevSkill = TryReadActiveSkill(driver);
        if (!ReferenceEquals(prevSkill, activeSkill) &&
            JobDriverToilsField != null &&
            JobDriverCurToilIndexField != null)
        {
            if (activeSkill != null)
            {
                var passiveToil = new Toil { activeSkill = () => activeSkill };
                PassiveActiveSkillToils.Remove(driver);
                PassiveActiveSkillToils.Add(driver, passiveToil);
                JobDriverToilsField.SetValue(driver, new List<Toil> { passiveToil });
                JobDriverCurToilIndexField.SetValue(driver, 0);
                changed = true;
            }
            else
            {
                if (PassiveActiveSkillToils.TryGetValue(driver, out _))
                {
                    PassiveActiveSkillToils.Remove(driver);
                    JobDriverToilsField.SetValue(driver, new List<Toil>());
                }
                JobDriverCurToilIndexField.SetValue(driver, -1);
                changed = true;
            }
        }

        if (changed)
            ThingScribeSerializer.RefreshSituationalThoughts(pawn);
    }

    internal static int RebindReplacedThingInJobs(Thing? replacement, Map? preferredMap = null) =>
        ThingScribeSerializer.RebindReplacedThingInPawnJobs(replacement, preferredMap);

    internal static int SanitizePawnJobTargets(Pawn? pawn)
    {
        if (pawn?.jobs == null) return 0;
        int fixedCount = SanitizeSingleJobTargets(pawn, pawn.jobs.curJob);
        if (pawn.jobs.jobQueue != null && JobQueueJobsField?.GetValue(pawn.jobs.jobQueue) is List<QueuedJob> qList)
        {
            for (int qi = 0; qi < qList.Count; qi++)
                fixedCount += SanitizeSingleJobTargets(pawn, qList[qi]?.job);
        }
        return fixedCount;
    }

    private static int SanitizeSingleJobTargets(Pawn pawn, Job? job)
    {
        if (job == null) return 0;
        int count = 0;
        if (TrySanitizeSlot(pawn, ref job.targetA)) count++;
        if (TrySanitizeSlot(pawn, ref job.targetB)) count++;
        if (TrySanitizeSlot(pawn, ref job.targetC)) count++;
        count += SanitizeTargetList(pawn, job.targetQueueA);
        count += SanitizeTargetList(pawn, job.targetQueueB);
        return count;
    }

    private static bool TrySanitizeSlot(Pawn pawn, ref LocalTargetInfo slot)
    {
        if (!slot.HasThing || slot.Thing is not { } cur)
            return false;
        bool invalidThing = cur.Destroyed || cur is Corpse { Bugged: true };
        if (!invalidThing)
            return false;

        Thing? live = TryResolveLiveSameIdThing(pawn, cur.thingIDNumber, cur);
        if (live != null)
        {
            slot = new LocalTargetInfo(live);
            return true;
        }

        IntVec3 fallbackCell = cur.PositionHeld;
        slot = fallbackCell.IsValid ? new LocalTargetInfo(fallbackCell) : LocalTargetInfo.Invalid;
        return true;
    }

    private static int SanitizeTargetList(Pawn pawn, List<LocalTargetInfo>? list)
    {
        if (list == null) return 0;
        int count = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var item = list[i];
            if (!TrySanitizeSlot(pawn, ref item))
                continue;
            if (item.IsValid)
                list[i] = item;
            else
                list.RemoveAt(i);
            count++;
        }
        return count;
    }

    private static Thing? TryResolveLiveSameIdThing(Pawn pawn, int thingId, Thing staleInstance)
    {
        if (thingId <= 0) return null;
        if (pawn.carryTracker?.CarriedThing is { } carried &&
            !ReferenceEquals(carried, staleInstance) &&
            carried.thingIDNumber == thingId &&
            !carried.Destroyed &&
            carried is not Corpse { Bugged: true })
        {
            return carried;
        }

        var inv = pawn.inventory?.innerContainer;
        if (inv != null)
        {
            for (int i = 0; i < inv.Count; i++)
            {
                var held = inv[i];
                if (held != null &&
                    !ReferenceEquals(held, staleInstance) &&
                    held.thingIDNumber == thingId &&
                    !held.Destroyed &&
                    held is not Corpse { Bugged: true })
                {
                    return held;
                }
            }
        }

        if (pawn.Map is { } map)
        {
            var onMap = EntityLookup.FindThingOnMap(map, thingId);
            if (onMap != null &&
                !ReferenceEquals(onMap, staleInstance) &&
                !onMap.Destroyed &&
                onMap is not Corpse { Bugged: true })
            {
                return onMap;
            }
        }

        return null;
    }

    private static bool ReadFlag(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException()
    };
}
