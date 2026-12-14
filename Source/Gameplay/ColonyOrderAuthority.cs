using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimStream.Gameplay;

/// <summary>Binds orders from an authorized player to a particular running colony.</summary>
public static class ColonyOrderAuthority
{
    /// <summary>Open one binding on the game thread after the host has admitted the connection.</summary>
    /// <param name="hostEpoch">The positive epoch issued by the host for this binding.</param>
    /// <param name="map">The authoritative map, resolved by the host rather than the client.</param>
    /// <param name="stillAuthorized">Host-owned check that this connection still controls this colony in this epoch.</param>
    /// <returns>The main-thread order and receipt endpoint for this player.</returns>
    public static ColonyOrderSession Open(long hostEpoch, Map map, Func<bool> stillAuthorized)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(stillAuthorized);
        if (!UnityData.IsInMainThread) throw new InvalidOperationException(nameof(UnityData.IsInMainThread));
        var game = Current.Game;
        if (Current.ProgramState != ProgramState.Playing || game == null || game.CurrentMap != map ||
            map.Disposed || !game.Maps.Contains(map)) throw new ArgumentException(nameof(map));

        var colony = new BoundColony(game, map);
        if (!stillAuthorized()) throw new UnauthorizedAccessException();
        return new ColonyOrderSession(hostEpoch, map.uniqueID, () => colony.IsLive() && stillAuthorized(),
            colony.Apply, ex => Log.Error(ex.ToString()));
    }

    internal static OrderEffect ApplyOnCurrentMap(Game game, Map map, ColonyOrder order)
    {
        if (!UnityData.IsInMainThread || Current.Game != game || order.MapId != map.uniqueID ||
            map.Disposed || !game.Maps.Contains(map)) return new(OrderStatus.WrongMap);
        return new BoundColony(game, map).Apply(order);
    }

    internal static Blueprint_Build? FindWallBlueprint(IReadOnlyList<Thing> things, IntVec3 cell, ThingDef wall, int id)
    {
        for (int i = 0; i < things.Count; i++)
            if (things[i] is Blueprint_Build bp && bp.thingIDNumber == id && bp.Position == cell && bp.BuildDef == wall)
                return bp;
        return null;
    }

    internal readonly ref struct OrderInputScope
    {
        private readonly Event? saved;

        public OrderInputScope()
        {
            // The job must use only the requesting player's queue flag.
            saved = Event.current;
            Event.current = null;
        }

        public void Dispose() => Event.current = saved;
    }

    private sealed class BoundColony(Game game, Map map)
    {
        private Designator_Build? build;
        private Designator_Cancel? cancel;

        internal bool IsLive() =>
            Current.ProgramState == ProgramState.Playing && Current.Game == game && !map.Disposed && game.Maps.Contains(map);

        internal OrderEffect Apply(ColonyOrder order)
        {
            // Designator.Map and the native float-menu checks read the current map. Never switch it here.
            if (game.CurrentMap != map) return new(OrderStatus.WrongMap);
            var cell = new IntVec3(order.X, 0, order.Z);
            if (!cell.InBounds(map)) return new(OrderStatus.InvalidOrder);
            if (TutorSystem.TutorialMode) return new(OrderStatus.NotAllowed);
            return order switch
            {
                ColonyOrder.MovePawn move => Move(move, cell),
                ColonyOrder.PlaceWall wall => Place(wall, cell),
                ColonyOrder.CancelWall wall => Cancel(wall, cell),
                _ => new(OrderStatus.InvalidOrder)
            };
        }

        private OrderEffect Move(ColonyOrder.MovePawn order, IntVec3 cell)
        {
            Pawn? pawn = null;
            foreach (var candidate in map.mapPawns.AllPawnsSpawned)
            {
                if (candidate.thingIDNumber != order.PawnId) continue;
                pawn = candidate;
                break;
            }
            if (pawn == null || !pawn.Spawned || pawn.Map != map || pawn.Dead) return new(OrderStatus.TargetGone);
            if (!pawn.IsColonistPlayerControlled || !pawn.Drafted || !pawn.CanTakeOrder ||
                !FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn(pawn).Accepted) return new(OrderStatus.NotAllowed);
            if (pawn.IsMutant && pawn.mutant.Def.whitelistedFloatMenuProviders is { } providers &&
                !providers.Contains(typeof(FloatMenuOptionProvider_DraftedMove))) return new(OrderStatus.NotAllowed);
            if (map.exitMapGrid.IsExitCell(cell)) return new(OrderStatus.NotAllowed);

            var near = CellFinder.StandableCellNear(cell, map, 2.9f);
            if (!near.IsValid || near == pawn.Position || !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, near).Accepted)
                return new(OrderStatus.NotAllowed);
            var dest = RCellFinder.BestOrderedGotoDestNear(near, pawn);
            if (!dest.InBounds(map) || map.exitMapGrid.IsExitCell(dest) ||
                !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, dest).Accepted)
                return new(OrderStatus.NotAllowed);
            if (pawn.Position == dest)
            {
                if (pawn.CurJobDef != JobDefOf.Goto) return new(OrderStatus.NoChange, pawn.thingIDNumber, dest.x, dest.z);
                using (new OrderInputScope()) pawn.jobs.EndCurrentJob(JobCondition.Succeeded);
                if (FleckDefOf.FeedbackGoto != null && map.flecks != null)
                    FleckMaker.Static(dest, map, FleckDefOf.FeedbackGoto);
                return new(OrderStatus.Applied, pawn.thingIDNumber, dest.x, dest.z);
            }
            if (pawn.CurJobDef == JobDefOf.Goto && pawn.CurJob.targetA.Cell == dest)
                return new(OrderStatus.NoChange, pawn.thingIDNumber, dest.x, dest.z);

            var job = JobMaker.MakeJob(JobDefOf.Goto, dest);
            using (new OrderInputScope())
            {
                if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, requestQueueing: order.Queue))
                    return new(OrderStatus.NotAllowed);
            }
            if (FleckDefOf.FeedbackGoto != null && map.flecks != null)
                FleckMaker.Static(dest, map, FleckDefOf.FeedbackGoto);
            return new(OrderStatus.Applied, pawn.thingIDNumber, dest.x, dest.z);
        }

        private OrderEffect Place(ColonyOrder.PlaceWall order, IntVec3 cell)
        {
            var wall = ThingDefOf.Wall;
            if (cell.Fogged(map) || cell.GetEdifice(map) != null || wall.size.x != 1 || wall.size.z != 1)
                return new(OrderStatus.NotAllowed);
            var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(order.StuffDefName);
            if (stuff?.stuffProps == null || !stuff.stuffProps.CanMake(wall) || DebugSettings.godMode ||
                !map.resourceCounter.AllCountedAmounts.ContainsKey(stuff) || map.listerThings.ThingsOfDef(stuff).Count == 0)
                return new(OrderStatus.NotAllowed);

            var allowed = BuildCopyCommandUtility.FindAllowedDesignator(wall);
            if (allowed == null || allowed.GetType() != typeof(Designator_Build) || allowed.Disabled ||
                !game.Rules.DesignatorAllowed(allowed) || wall.GetStatValueAbstract(StatDefOf.WorkToBuild, stuff) <= 0f)
                return new(OrderStatus.NotAllowed);

            foreach (var thing in cell.GetThingList(map))
            {
                if (thing is Blueprint or Frame) return new(OrderStatus.NotAllowed);
            }
            // Only the per-player designator receives the selected material.
            build ??= new Designator_Build(wall);
            build.SetStuffDef(stuff);
            if (!build.Visible || build.Disabled || !build.CanDesignateCell(cell).Accepted) return new(OrderStatus.NotAllowed);
            build.DesignateSingleCell(cell);

            foreach (var thing in cell.GetThingList(map))
            {
                if (thing is Blueprint_Build bp && bp.BuildDef == wall && bp.stuffToUse == stuff &&
                    bp.Faction == Faction.OfPlayer && bp.Position == cell)
                    return new(OrderStatus.Applied, bp.thingIDNumber, cell.x, cell.z);
            }
            return new(OrderStatus.OutcomeUnknown);
        }

        private OrderEffect Cancel(ColonyOrder.CancelWall order, IntVec3 cell)
        {
            if (cell.Fogged(map)) return new(OrderStatus.NotAllowed);
            var target = FindWallBlueprint(cell.GetThingList(map), cell, ThingDefOf.Wall, order.BlueprintId);
            if (target == null || !target.Spawned || target.Map != map) return new(OrderStatus.TargetGone);
            if (target.Faction != Faction.OfPlayer) return new(OrderStatus.NotAllowed);

            cancel ??= new Designator_Cancel();
            if (cancel.Disabled || !cancel.Visible || !game.Rules.DesignatorAllowed(cancel) ||
                !cancel.CanDesignateThing(target).Accepted) return new(OrderStatus.NotAllowed);
            cancel.DesignateThing(target);
            return target.Destroyed
                ? new(OrderStatus.Applied, order.BlueprintId, cell.x, cell.z)
                : new(OrderStatus.OutcomeUnknown);
        }
    }
}
