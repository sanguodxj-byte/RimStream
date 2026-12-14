using System.Reflection;
using HarmonyLib;
using RimStream.Core;
using RimStream.Gameplay;
using RimStream.Mirror;
using RimStream.Sync;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimStream.Commands;

/// <summary>
/// Installs the shared intent interception, the fast colonist Goto path, and the universal ordered-job relay.
/// </summary>
public static class MirrorCommandPatches
{
    private static readonly FieldInfo? JobTrackerPawnField =
        typeof(Pawn_JobTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic);

    public static void ApplyAll(Harmony harmony)
    {
        var tryTakeOrderedJob = AccessTools.Method(
            typeof(Pawn_JobTracker),
            nameof(Pawn_JobTracker.TryTakeOrderedJob));
        if (tryTakeOrderedJob != null)
        {
            harmony.Patch(
                tryTakeOrderedJob,
                prefix: new HarmonyMethod(typeof(MirrorCommandPatches), nameof(Pawn_JobTracker_TryTakeOrderedJob_Prefix)) { priority = Priority.First });
        }

        UniversalIntentPatches.ApplyAll(harmony);
        ColonyStateSync.ApplyAll(harmony);
    }

    [HarmonyPriority(Priority.First)]
    private static bool Pawn_JobTracker_TryTakeOrderedJob_Prefix(
        Pawn_JobTracker __instance,
        Job job,
        JobTag? tag,
        bool requestQueueing,
        ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        __result = false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        var pawn = JobTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || job?.def == null)
            return false;

        if (job.def == JobDefOf.Goto && pawn.IsColonistPlayerControlled && pawn.Drafted)
        {
            var dest = job.targetA.Cell;
            if (!dest.InBounds(pawn.Map)) return false;

            var order = new ColonyOrder.MovePawn(pawn.Map.uniqueID, dest.x, dest.z, pawn.thingIDNumber, requestQueueing);
            __result = ClientCommandOutbox.Shared.TrySend(order, out _);
            return false;
        }

        // Universal ordered-job relay for player-faction non-colonist pawns (mechs, ghouls, giants, vehicles, animals)
        // and jobs issued directly by local ITab / Window UI buttons.
        if (!ColonyStateSync.CanPlayerOrderPawn(pawn) ||
            !ColonyStateSync.IsValidOrderedJobForPawn(pawn, job))
            return false;
        if (!ThingScribeSerializer.TrySerializeJob(job, out string jobXml))
            return false;

        int packedFlags = (requestQueueing ? 1 : 0) | (((int)(tag ?? JobTag.Misc)) << 1);
        ColonyStateSync.SendClientStateAction(
            pawn.Map.uniqueID,
            ColonyStateActionKind.UniversalOrderedJob,
            pawn.thingIDNumber,
            packedFlags,
            job.def.defName,
            jobXml);
        __result = true;
        return false;
    }

}
