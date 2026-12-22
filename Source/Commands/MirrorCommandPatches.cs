using System.Reflection;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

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

    [ThreadStatic]
    private static bool _forceQueueOrderedJobOnHost;

    private sealed class HostQueueOrderScope : IDisposable
    {
        private readonly bool _prev;
        private bool _disposed;
        public HostQueueOrderScope(bool queueOrder)
        {
            _prev = _forceQueueOrderedJobOnHost;
            _forceQueueOrderedJobOnHost = queueOrder;
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _forceQueueOrderedJobOnHost = _prev;
        }
    }

    internal static IDisposable? EnterHostQueueOrderScope(bool queueOrder) =>
        queueOrder ? new HostQueueOrderScope(true) : null;

    internal static bool ShouldUseFastDraftedMoveOrder(Pawn pawn, Job job)
    {
        if (job.def != JobDefOf.Goto || !pawn.IsColonistPlayerControlled || !pawn.Drafted)
            return false;
        if (job.exitMapOnArrival)
            return false;
        var map = pawn.Map;
        if (map?.exitMapGrid != null && job.targetA.Cell.InBounds(map) && map.exitMapGrid.IsExitCell(job.targetA.Cell))
            return false;
        return true;
    }

    [HarmonyPriority(Priority.First)]
    private static bool Pawn_JobTracker_TryTakeOrderedJob_Prefix(
        Pawn_JobTracker __instance,
        Job job,
        JobTag? tag,
        ref bool requestQueueing,
        ref bool __result)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (_forceQueueOrderedJobOnHost)
                requestQueueing = true;
            return true;
        }
        if (MirrorSyncRuntime.IsApplyingRemote)
            return true;

        __result = false;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady) return false;
        var pawn = JobTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || job?.def == null)
            return false;
        if (!MirrorInteractionGuard.ShouldAllowClientOrderedJob(pawn, job))
            return false;

        bool effectiveQueue = requestQueueing || (KeyBindingDefOf.QueueOrder?.IsDownEvent ?? false);

        if (ShouldUseFastDraftedMoveOrder(pawn, job))
        {
            var dest = job.targetA.Cell;
            if (!dest.InBounds(pawn.Map)) return false;

            var order = new ColonyOrder.MovePawn(pawn.Map.uniqueID, dest.x, dest.z, pawn.thingIDNumber, effectiveQueue);
            __result = ClientCommandOutbox.Shared.TrySend(order, out long assignedSequence);
            if (__result)
                Task3Session.RegisterDraftedMove(assignedSequence, ClientCommandOutbox.Shared.HostEpoch,
                    pawn.Map.uniqueID, pawn.thingIDNumber, dest.x, dest.z, effectiveQueue);
            return false;
        }

        // Universal ordered-job relay for player-faction non-colonist pawns (mechs, ghouls, giants, vehicles, animals),
        // drafted map-exit Goto orders (exitMapOnArrival), and jobs issued directly by local ITab / Window UI buttons.
        if (!ColonyStateSync.CanPlayerOrderPawn(pawn) ||
            !ColonyStateSync.IsValidOrderedJobForPawn(pawn, job))
            return false;
        if (!ThingScribeSerializer.TrySerializeJob(job, out string jobXml))
            return false;

        int packedFlags = (effectiveQueue ? 1 : 0) | (((int)(tag ?? JobTag.Misc)) << 1);
        __result = ColonyStateSync.SendClientStateAction(
            pawn.Map.uniqueID,
            ColonyStateActionKind.UniversalOrderedJob,
            pawn.thingIDNumber,
            packedFlags,
            job.def.defName,
            jobXml);
        return false;
    }

}
