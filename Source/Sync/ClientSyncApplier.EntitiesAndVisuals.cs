using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace RimCoop.Sync;

/// <summary>
/// ClientSyncApplier pawn pose/posture/inspect application, Thing spawn/refresh/despawn lifecycle, grid/designation deltas, and visual event batches.
/// </summary>
public sealed partial class ClientSyncApplier
{

    public void StartMotionTrace(int pawnId)
    {
        _motionTrace.Clear();
        MotionTraceRollbacks = 0;
        MotionTraceFrames = 0;
        _tracePawnId = pawnId;
    }

    public string DumpMotionTrace()
    {
        _tracePawnId = -1;
        int rollbacks = 0;
        float maxBackstep = 0f;
        if (_motionTrace.Count >= 2)
        {
            var first = _motionTrace[0];
            var last = _motionTrace[^1];
            double vx = last.X - first.X;
            double vz = last.Z - first.Z;
            double len = Math.Sqrt(vx * vx + vz * vz);
            if (len > 0.1)
            {
                double ux = vx / len;
                double uz = vz / len;
                double prevProj = 0.0;
                for (int i = 1; i < _motionTrace.Count; i++)
                {
                    var s = _motionTrace[i];
                    double proj = (s.X - first.X) * ux + (s.Z - first.Z) * uz;
                    double delta = proj - prevProj;
                    if (delta < -0.002)
                    {
                        rollbacks++;
                        maxBackstep = Math.Max(maxBackstep, (float)(-delta));
                    }
                    prevProj = proj;
                }
            }
        }
        MotionTraceRollbacks = rollbacks;
        double t0 = _motionTrace.Count > 0 ? _motionTrace[0].T : 0.0;
        var sampleStrs = new List<string>(24);
        int step = Math.Max(1, _motionTrace.Count / 16);
        for (int i = 0; i < _motionTrace.Count; i += step)
        {
            var s = _motionTrace[i];
            sampleStrs.Add($"t={(s.T - t0):F2}s:({s.X:F3},{s.Z:F3},mv={s.Moving})");
        }
        if (_motionTrace.Count > 1)
        {
            var last = _motionTrace[^1];
            sampleStrs.Add($"end={(last.T - t0):F2}s:({last.X:F3},{last.Z:F3},mv={last.Moving})");
        }
        string summary = $"frames={MotionTraceFrames} recorded={_motionTrace.Count} rollbacks={rollbacks} maxBack={maxBackstep:F4} [{string.Join(" | ", sampleStrs)}]";
        _motionTrace.Clear();
        return summary;
    }

    public bool TrySampleInterpolatedPose(Pawn pawn, out float x, out float z)
    {
        if (pawn == null || !pawn.Spawned)
        {
            x = 0f;
            z = 0f;
            return false;
        }
        double nowSec = NowSec();
        if (!_poseInterpolator.TrySamplePosition(pawn.thingIDNumber, nowSec, out x, out z))
            return false;

        if (_tracePawnId == pawn.thingIDNumber)
        {
            MotionTraceFrames++;
            if (_motionTrace.Count < 256)
                _motionTrace.Add((nowSec, x, z, pawn.pather?.Moving == true));
        }
        return true;
    }

    private static double NowSec() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void ApplyPawnPoseBatch(PawnPoseBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map?.mapPawns == null) return;

        var lookup = BuildPawnLookup(map);
        double nowSec = NowSec();
        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
        PosesApplied++;
        MirrorSyncRuntime.RunVisualPlayback(() =>
        {
            for (int i = 0; i < msg.Poses.Count; i++)
            {
                var entry = msg.Poses[i];
                if (!lookup.TryGetValue(entry.ThingId, out var pawn) || !pawn.Spawned)
                {
                    if (UI.MirrorPlaceholderRenderer.HasActiveMarker(msg.MapId, entry.ThingId, out var pawnMarker) &&
                        (pawnMarker.PosX != entry.CellX || pawnMarker.PosZ != entry.CellZ || pawnMarker.Rot4 != (entry.Rot4 & 0x3)))
                    {
                        UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                            msg.MapId,
                            entry.ThingId,
                            ClampCoord(entry.CellX),
                            ClampCoord(entry.CellZ),
                            (byte)(entry.Rot4 & 0x3),
                            pawnMarker.SizeX,
                            pawnMarker.SizeZ,
                            pawnMarker.Category,
                            pawnMarker.Reason,
                            pawnMarker.DefName,
                            pawnMarker.Label,
                            pawnMarker.SourcePackageName);
                    }
                    continue;
                }

                if (!_poseInterpolator.PushSample(entry.ThingId, msg.HostTick, nowSec, entry.DrawX, entry.DrawZ, out bool snapped, resetAndSnap: MirrorWorldBootstrap.IsReplayingDeferredUpdates))
                    continue;

                if (Commands.UniversalDirectMotionRelay.ShouldSkipRemotePoseApplication(
                        entry.ThingId,
                        entry.DrawX,
                        entry.DrawZ,
                        entry.Flags,
                        NetClock.NowMs))
                {
                    if (pawn.drafter != null)
                    {
                        bool drafted = (entry.Flags & PawnPoseFlags.Drafted) != 0;
                        if (pawn.drafter.Drafted != drafted)
                            pawn.drafter.Drafted = drafted;
                    }
                    continue;
                }

                var cell = new IntVec3(entry.CellX, 0, entry.CellZ);
                if (cell.InBounds(map) && pawn.Position != cell)
                {
                    pawn.Position = cell;
                    if (pawn.TryGetComp<CompAttachBase>() is { attachments: { Count: > 0 } atts })
                    {
                        for (int a = 0; a < atts.Count; a++)
                        {
                            var att = atts[a];
                            if (att != null && att.Spawned && att.Position != cell)
                                att.Position = cell;
                        }
                    }
                }

                var rot = new Rot4(entry.Rot4);
                if (pawn.Rotation != rot)
                {
                    pawn.Rotation = rot;
                }
                PawnPosture targetPosture = ReconcilePawnPostureFromPoseFlags(pawn, entry.Flags);
                if (entry.Visual.DownedAngle is float angle && targetPosture != PawnPosture.Standing &&
                    pawn.Drawer?.renderer?.wiggler is { } wiggler)
                    wiggler.downedAngle = angle;
                if (entry.Visual.FacingAngle is float facing) PawnOrientation.Apply(pawn, facing);

                if (pawn.pather != null)
                {
                    bool moving = (entry.Flags & PawnPoseFlags.Moving) != 0;
                    PatherMovingField?.SetValue(pawn.pather, moving);
                    pawn.pather.lastMoveDirection = entry.HeadingDeg;
                    var next = new IntVec3(entry.NextX, 0, entry.NextZ);
                    float clampedProgress = Math.Clamp(entry.MoveProgress, 0f, 1f);
                    if (moving && next.InBounds(map))
                    {
                        pawn.pather.nextCell = next;
                        ClientAnimationDriver.ApplyMoveCost(pawn.pather, entry.Visual.MoveCost, clampedProgress);
                        CachedMovePercentageField?.SetValue(pawn.pather, clampedProgress);
                        CachedWillCollideField?.SetValue(pawn.pather, entry.Visual.Blocked);
                        if (!entry.Visual.Blocked) LastMovedTickField?.SetValue(pawn.pather, curTick);
                        AdvanceClientVisualPath(pawn.pather, pawn.Position);
                    }
                    else
                    {
                        pawn.pather.nextCell = pawn.Position;
                        pawn.pather.nextCellCostLeft = 0f;
                        CachedMovePercentageField?.SetValue(pawn.pather, 0f);
                        CachedWillCollideField?.SetValue(pawn.pather, false);
                        ReleaseClientVisualPath(pawn.pather);
                    }
                }

                // Snap PawnTweener immediately only on first sight or teleport (> 3 cells);
                // continuous motion is smoothly interpolated frame-by-frame via PreDrawPosCalculation.
                if (snapped && pawn.Drawer?.tweener != null && TweenerPosField != null)
                {
                    var cur = pawn.Drawer.tweener.TweenedPos;
                    TweenerPosField.SetValue(pawn.Drawer.tweener, new Vector3(entry.DrawX, cur.y, entry.DrawZ));
                }

                if (pawn.drafter != null)
                {
                    bool drafted = (entry.Flags & PawnPoseFlags.Drafted) != 0;
                    if (pawn.drafter.Drafted != drafted)
                        pawn.drafter.Drafted = drafted;
                }
                ClientAnimationDriver.ApplyRenderInputs(pawn, entry.Visual, msg.HostTick);
            }
        });
    }

    private ClientApplyResult ApplyThingSpawn(ThingScribeMessage msg)
    {
        SpawnsReceived++;
        Map? map = FindMapById(msg.MapId);
        if (map == null)
        {
            SpawnsDropped++;
            RecordRecentSpawn($"noMap:#{msg.ThingId}@({msg.PosX},{msg.PosZ})map={msg.MapId}");
            Log.Warning($"[RimCoop.Sync.Client] ApplyThingSpawn map not found: mapId={msg.MapId} thingId={msg.ThingId}");
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.ThingId, "spawnMissingMap");
        }

        var pos = new IntVec3(msg.PosX, 0, msg.PosZ);
        if (!pos.InBounds(map))
        {
            SpawnsDropped++;
            RecordRecentSpawn($"oob:#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
            Log.Warning($"[RimCoop.Sync.Client] ApplyThingSpawn out of bounds: ({msg.PosX},{msg.PosZ}) thingId={msg.ThingId}");
            return new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "spawnOutOfBounds");
        }

        Thing? existing = FindThingById(map, msg.ThingId);
        _stagedArrivals.Remove(msg.ThingId, out var arrival);
        if (existing?.def?.saveCompressible == true)
        {
            // Full snapshot records are already indexed. Reject a true ThingID/def identity
            // collision, refresh in place when stationary, and fall through to DeSpawn + Spawn
            // when the same saveCompressible stack (e.g. hauled resource) relocated to a new cell.
            if (!HasMatchingIdentity(existing, msg.XmlPayload))
            {
                RimCoopSession.ClientConnection?.Reconnect();
                return new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "compressibleIdentityMismatch");
            }
            if (existing.Position == pos)
            {
                return ApplyThingRefreshImmediate(msg, map, existing);
            }
        }
        if (existing is Pawn existingPawn)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() =>
            {
                if (existingPawn.Position != pos) existingPawn.Position = pos;
                existingPawn.Rotation = new Rot4(msg.Rot4);
                InitializeRuntimeSpawnedPawnOnMainThread(existingPawn, map);
                SpawnsApplied++;
                string defName = existingPawn.def?.defName ?? "?";
                RecordRecentSpawn($"refreshPawn:{defName}#{msg.ThingId}@({existingPawn.Position.x},{existingPawn.Position.z})");
            });
            TargetedIntegrityRepairer.Shared.NotifyTargetThingArrived(msg.HostEpoch, map, msg.ThingId, Math.Max(0L, Environment.TickCount64));
            return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId, msg.ThingId);
        }

        if (existing == null &&
            arrival == null &&
            UI.MirrorPlaceholderRenderer.HasActiveMarker(msg.MapId, msg.ThingId, out var existingMarker) &&
            !CanAttemptPlaceholderUpgrade(existingMarker))
        {
            UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                msg.MapId,
                msg.ThingId,
                ClampCoord(msg.PosX),
                ClampCoord(msg.PosZ),
                (byte)(msg.Rot4 & 0x3),
                existingMarker.SizeX,
                existingMarker.SizeZ,
                existingMarker.Category,
                existingMarker.Reason,
                existingMarker.DefName,
                existingMarker.Label,
                existingMarker.SourcePackageName,
                allowReplaceTombstoneOnFreshSpawn: true);
            RecordRecentSpawn($"updateMarker:{existingMarker.DefName}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
            return new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, msg.MapId, msg.ThingId, "activePlaceholderUpdated");
        }

        Thing? thing = arrival;
        SanitizeReport? spawnReport = null;
        bool deserOk = thing != null;
        if (thing == null)
        {
            using (new TolerantMirrorScribePatches.IncrementalSanitizeScope(msg.MapId, SanitizeHolderKind.Thing, msg.ThingId))
            {
                deserOk = ThingScribeSerializer.TryDeserializeThing(msg.XmlPayload, map, out thing) && thing != null;
                spawnReport = TolerantMirrorScribePatches.ConsumeLastIncrementalSanitizeReport();
            }
        }

        if (spawnReport != null)
        {
            MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                msg.HostEpoch,
                msg.MapId,
                thing is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing,
                msg.ThingId,
                spawnReport,
                MirrorDataDomain.AllWritable,
                out var removedSeeds);
            CommitSpawnMarkerSeeds(msg, removedSeeds);
        }

        if (!deserOk || thing == null)
        {
            if (existing == null && TryDegradeFailedSpawnToPlaceholder(msg, null, null))
            {
                RecordRecentSpawn($"placeholder:#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                return new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, msg.MapId, msg.ThingId, "spawnDeserPlaceholder");
            }
            SpawnsDeserializeFailed++;
            RecordRecentSpawn($"deserFail:#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
            Log.Warning($"[RimCoop.Sync] ApplyThingSpawn deserialize failed for thingId={msg.ThingId} at ({msg.PosX},{msg.PosZ})");
            return new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "spawnDeserializeFailed");
        }

        ClientApplyResult spawnOutcome = new(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "spawnNotCompleted");
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            try
            {
                string replaceNote = string.Empty;
                if (existing != null)
                {
                    if (existing.def != thing.def && !IsCompatibleDefTransition(existing, thing))
                    {
                        // Never renumber a live hash key or delete an unrelated entity.
                        Log.Warning($"[RimCoop.Sync] Conflicting ThingID {msg.ThingId} on map {msg.MapId} (existing={existing.def?.defName ?? "?"}, incoming={thing.def?.defName ?? "?"}), reloading mirror.");
                        RimCoopSession.ClientConnection?.Reconnect();
                        spawnOutcome = new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "conflictingThingIdDef");
                        return;
                    }
                    replaceNote = $" replaced={existing.def?.defName ?? "?"}({existing.GetType().Name})@({existing.Position.x},{existing.Position.z})";
                    map.designationManager?.RemoveAllDesignationsOn(existing);
                    if (existing.Spawned)
                        existing.DeSpawn(DestroyMode.Vanish);
                    ReconcileMapTooltipGiverList(map);
                }

                bool hadPriorPawnInstance = existing is Pawn existingSameMapPawn && !ReferenceEquals(existingSameMapPawn, thing);
                if (thing is Pawn preSpawnPawn)
                {
                    if (RemoveDuplicatePawnOutsideTargetMap(preSpawnPawn, map))
                        hadPriorPawnInstance = true;
                    if (ThingScribeSerializer.TryConsumeRecentlyDespawnedDifferentPawn(preSpawnPawn.GetUniqueLoadID(), preSpawnPawn))
                        hadPriorPawnInstance = true;
                    TolerantMirrorScribePatches.SanitizePawn(preSpawnPawn);
                    EnsurePlayerPawnWorkSettingsInitialized(preSpawnPawn);
                }

                var spawned = GenSpawn.Spawn(thing, pos, map, new Rot4(msg.Rot4), WipeMode.Vanish, respawningAfterLoad: true);
                if (spawned != null)
                {
                    UI.MirrorPlaceholderRenderer.RemoveOnLiveSpawn(map.uniqueID, spawned.thingIDNumber);
                    CaptureEntityConfirmedBaselines(map.uniqueID, spawned);
                    SpawnsApplied++;
                    if (AffectsResourceCounter(spawned)) _dirtyResourceMapIds.Add(map.uniqueID);
                    if (spawned is Pawn spawnedPawn)
                    {
                        ThingScribeSerializer.ForgetRecentlyDespawnedPawn(spawnedPawn.GetUniqueLoadID());
                        ThingScribeSerializer.RegisterLiveCrossRefObject(spawnedPawn);
                        RebindReplacedPawnReferences(spawnedPawn);
                        InitializeRuntimeSpawnedPawnOnMainThread(spawnedPawn, map);
                        if (spawnedPawn.RaceProps?.Humanlike == true && spawnedPawn.ideo?.Ideo != null)
                            ThingScribeSerializer.TryRecacheIdeoBelieverCount(spawnedPawn.ideo.Ideo, isHost: false);
                        Find.ColonistBar?.MarkColonistsDirty();
                    }
                    else
                    {
                        InitializeRuntimeSpawnedNonPawnThingOnMainThread(spawned, map);
                        WorkReservationSync.RebindReplacedThingInJobs(spawned, map);
                        if (spawned is Corpse)
                            ReconcileMapTooltipGiverList(map);
                    }
                    TargetedIntegrityRepairer.Shared.NotifyTargetThingArrived(msg.HostEpoch, map, spawned.thingIDNumber, Math.Max(0L, Environment.TickCount64));
                    string defName = spawned.def?.defName ?? "?";
                    RecordRecentSpawn($"spawn:{defName}#{spawned.thingIDNumber}x{spawned.stackCount}@({spawned.Position.x},{spawned.Position.z})");
                    spawnOutcome = new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId, spawned.thingIDNumber);
                }
                else
                {
                    UnwindFailedSpawnThing(map, thing);
                    if (TryDegradeFailedSpawnToPlaceholder(msg, thing, null))
                    {
                        RecordRecentSpawn($"placeholderNull:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                        spawnOutcome = new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, msg.MapId, msg.ThingId, "spawnNullPlaceholder");
                        return;
                    }
                    SpawnsDeserializeFailed++;
                    RecordRecentSpawn($"spawnNull:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                    Log.Warning($"[RimCoop.Sync.Client] ApplyThingSpawn GenSpawn.Spawn returned null for def={thing.def?.defName ?? "?"} id={msg.ThingId} at ({msg.PosX},{msg.PosZ}){replaceNote}");
                    spawnOutcome = new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "genSpawnReturnedNull");
                }
            }
            catch (Exception ex)
            {
                UnwindFailedSpawnThing(map, thing);
                if (TryDegradeFailedSpawnToPlaceholder(msg, thing, ex))
                {
                    RecordRecentSpawn($"placeholderEx:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                    spawnOutcome = new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, msg.MapId, msg.ThingId, "spawnExceptionPlaceholder");
                    return;
                }
                SpawnsDeserializeFailed++;
                RecordRecentSpawn($"spawnEx:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                Log.Warning($"[RimCoop.Sync] ApplyThingSpawn GenSpawn.Spawn failed for thingId={msg.ThingId}: {ex.Message}");
                spawnOutcome = new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "genSpawnException");
            }
        });
        return spawnOutcome;
    }

    /// <summary>
    /// PLAY-20: Completes post-SpawnSetup main-thread lifecycle for runtime-deserialized Pawns spawned with
    /// respawningAfterLoad: true during ProgramState.Playing (drawable registration, pather/tweener reset,
    /// initial pose-interpolator seed at cell center, player-faction unfog, clean PawnRenderTree rebuild,
    /// and main-thread visual comp dynamic mesh upload).
    /// </summary>
    internal void InitializeRuntimeSpawnedPawnOnMainThread(Pawn? spawnedPawn, Map? map)
    {
        if (spawnedPawn == null)
            return;

        TolerantMirrorScribePatches.SanitizePawn(spawnedPawn);
        EnsurePlayerPawnWorkSettingsInitialized(spawnedPawn);

        Vector3 exactPos = spawnedPawn.Position.ToVector3Shifted();
        int curTick = Current.Game?.tickManager?.TicksGame ?? 0;
        if (spawnedPawn.thingIDNumber >= 0)
        {
            _poseInterpolator.Remove(spawnedPawn.thingIDNumber);
            _poseInterpolator.PushSample(spawnedPawn.thingIDNumber, curTick, NowSec(), exactPos.x, exactPos.z, out _);
        }

        if (spawnedPawn.pather != null)
        {
            PatherMovingField?.SetValue(spawnedPawn.pather, false);
            CachedMovePercentageField?.SetValue(spawnedPawn.pather, 0f);
            CachedWillCollideField?.SetValue(spawnedPawn.pather, false);
            try
            {
                if (spawnedPawn.Spawned)
                    spawnedPawn.pather.ResetToCurrentPosition();
                else
                    spawnedPawn.pather.nextCell = spawnedPawn.Position;
            }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch16", ex);
                spawnedPawn.pather.nextCell = spawnedPawn.Position;
            }
        }

        try { spawnedPawn.rotationTracker?.Notify_Spawned(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch1", ex); }
        if (spawnedPawn.def?.race != null)
        {
            try
            {
                spawnedPawn.Drawer?.Notify_Spawned();
                if (spawnedPawn.Drawer?.tweener != null && TweenerPosField != null)
                {
                    Vector3 cur = spawnedPawn.Drawer.tweener.TweenedPos;
                    TweenerPosField.SetValue(spawnedPawn.Drawer.tweener, new Vector3(exactPos.x, cur.y, exactPos.z));
                }
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch2", ex); }
        }

        if (map != null && spawnedPawn.Spawned)
        {
            if (map.dynamicDrawManager != null &&
                spawnedPawn.def != null &&
                spawnedPawn.def.drawerType != DrawerType.None &&
                spawnedPawn.def.drawerType != DrawerType.MapMeshOnly &&
                DynamicDrawThingsField?.GetValue(map.dynamicDrawManager) is System.Collections.IList drawList &&
                !drawList.Contains(spawnedPawn))
            {
                try { map.dynamicDrawManager.RegisterDrawable(spawnedPawn); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch3", ex); }
            }

            try
            {
                var playerFaction = Faction.OfPlayerSilentFail;
                if (((playerFaction != null && spawnedPawn.Faction == playerFaction) || spawnedPawn.IsPlayerControlled) &&
                    spawnedPawn.Position.InBounds(map) &&
                    spawnedPawn.Position.Fogged(map))
                {
                    FloodFillerFog.FloodUnfog(spawnedPawn.Position, map);
                }
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch4", ex); }
        }

        try
        {
            if (spawnedPawn.ageTracker != null && spawnedPawn.def?.race?.lifeStageAges is { Count: > 0 })
                _ = spawnedPawn.ageTracker.CurLifeStageIndex;
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch5", ex); }
        ThingScribeSerializer.RefreshSituationalThoughts(spawnedPawn);

        if (spawnedPawn.def?.race != null)
        {
            try
            {
                var renderer = spawnedPawn.Drawer?.renderer;
                if (renderer?.renderTree != null)
                {
                    renderer.renderTree.SetDirty();
                    if (spawnedPawn.Spawned)
                    {
                        renderer.EnsureGraphicsInitialized();
                        TolerantMirrorScribePatches.EnsurePawnSilhouetteDataPopulated(renderer, spawnedPawn, exactPos);
                    }
                }
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch6", ex); }
            try { PortraitsCache.SetDirty(spawnedPawn); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch7", ex); }
        }

        if (spawnedPawn.Spawned)
        {
            ClientAnimationDriver.FlushPawnVisualCompsOnMainThread(spawnedPawn);
        }
    }

    internal static bool ShouldInitializePawnWorkSettings(Pawn? pawn) =>
        ThingScribeSerializer.ShouldInitializePawnWorkSettings(pawn);

    internal static void EnsurePlayerPawnWorkSettingsInitialized(Pawn? pawn) =>
        ThingScribeSerializer.EnsurePlayerPawnWorkSettingsInitialized(pawn);

    /// <summary>
    /// PLAY-22: Completes post-SpawnSetup lifecycle for runtime-deserialized non-Pawn Things spawned with
    /// <c>respawningAfterLoad: true</c> during <see cref="ProgramState.Playing"/>. When RimWorld loads a full save,
    /// <see cref="Map.FinalizeInit"/> (and mod prefixes on <c>Map.FinalizeInit</c> such as <c>PreFinalizeInit()</c>)
    /// runs after <c>SpawnSetup(..., respawningAfterLoad: true)</c> before section meshes print; for single runtime
    /// spawns into an already-live map, we mirror that contract in O(1) via type-cached delegates + <c>PostMapInit()</c>.
    /// </summary>
    internal static void InitializeRuntimeSpawnedNonPawnThingOnMainThread(Thing? spawned, Map? map)
    {
        if (spawned == null)
            return;

        if (map?.dynamicDrawManager != null &&
            spawned.def != null &&
            spawned.def.drawerType != DrawerType.None &&
            spawned.def.drawerType != DrawerType.MapMeshOnly &&
            DynamicDrawThingsField?.GetValue(map.dynamicDrawManager) is System.Collections.IList nonPawnDrawList &&
            !nonPawnDrawList.Contains(spawned))
        {
            try { map.dynamicDrawManager.RegisterDrawable(spawned); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch8", ex); }
        }

        try
        {
            TryGetPreFinalizeInitInvoker(spawned.GetType())?.Invoke(spawned);
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch9", ex); }

        if (spawned is ThingWithComps twc && twc.AllComps is { Count: > 0 } comps)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (comp == null) continue;
                if (comp is CompPower spawnedPower)
                    ThingScribeSerializer.ReconcileSpawnedCompPowerConnector(spawnedPower, map);
                try
                {
                    TryGetPreFinalizeInitInvoker(comp.GetType())?.Invoke(comp);
                }
                catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch10", ex); }
            }
        }

        try
        {
            spawned.PostMapInit();
        }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch11", ex); }

        if (map?.mapDrawer != null && spawned.Spawned && spawned.Position.InBounds(map))
        {
            try
            {
                map.mapDrawer.MapMeshDirty(spawned.Position, MapMeshFlagDefOf.Things);
            }
            catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch12", ex); }
        }
    }

    internal static Action<object>? TryGetPreFinalizeInitInvoker(Type? type)
    {
        if (type == null)
            return null;

        return PreFinalizeInitInvokerCache.GetOrAdd(type, static t =>
        {
            if (!ThingScribeSerializer.IsNonCoreModType(t))
                return null;

            var method = t.GetMethod(
                "PreFinalizeInit",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                Type.EmptyTypes,
                modifiers: null);

            if (method == null || method.ReturnType != typeof(void))
                return null;

            return target => method.Invoke(target, null);
        });
    }

    /// <summary>
    /// Removes stale (null, destroyed, unspawned, wrong-map) or duplicate Thing entries from
    /// <see cref="Map.tooltipGiverList"/> so <see cref="TooltipGiverList.DispenseAllThingTooltips"/>
    /// never dereferences a null <see cref="Thing.Map"/> inside <c>GridsUtility.Fogged</c> after a
    /// pawn dies, enters a corpse/container, or transitions through Scribe on a Mirror Client.
    /// </summary>
    internal static int ReconcileMapTooltipGiverList(Map? map)
    {
        if (map?.tooltipGiverList == null || TooltipGiverListGiversField == null)
            return 0;
        if (TooltipGiverListGiversField.GetValue(map.tooltipGiverList) is not List<Thing> givers || givers.Count == 0)
            return 0;

        int removed = 0;
        TooltipGiverSeenScratch.Clear();
        try
        {
            for (int i = givers.Count - 1; i >= 0; i--)
            {
                var thing = givers[i];
                if (thing == null ||
                    thing.Destroyed ||
                    !thing.Spawned ||
                    !ReferenceEquals(thing.Map, map) ||
                    !TooltipGiverSeenScratch.Add(thing))
                {
                    givers.RemoveAt(i);
                    removed++;
                }
            }
        }
        finally
        {
            TooltipGiverSeenScratch.Clear();
        }
        return removed;
    }

    private void RecordRecentSpawn(string entry)
    {
        if (_recentSpawns.Count >= MaxRecentSpawnLogs)
            _recentSpawns.Dequeue();
        _recentSpawns.Enqueue(entry);
    }

    private readonly Dictionary<(long HostEpoch, int PawnId), ulong> _lastPawnImmunityHash = new();

    private ClientApplyResult ApplyThingDespawn(ThingDespawnMessage msg)
    {
        var outcome = ApplyThingDespawnCore(msg);
        CompleteSupersededRefresh(msg.MapId, msg.ThingId, outcome);
        return outcome;
    }

    private ClientApplyResult ApplyThingDespawnCore(ThingDespawnMessage msg)
    {
        _stagedArrivals.Remove(msg.ThingId);
        _lastPawnInspectXml.Remove(msg.ThingId);
        _lastPawnExtraInspectHash.Remove(msg.ThingId);
        _lastPawnImmunityHash.Remove((msg.HostEpoch, msg.ThingId));
        _liveJobReports.Remove(msg.ThingId);
        PurgePawnCustomCompHash(msg.ThingId);
        _poseInterpolator.Remove(msg.ThingId);
        _inspectSuppressUntilMs.Remove(msg.ThingId);
        UI.MirrorPlaceholderRenderer.RecordDespawn(msg.MapId, msg.ThingId);
        TargetedIntegrityRepairer.Shared.NotifyTargetThingDestroyed(msg.HostEpoch, msg.MapId, msg.ThingId);
        ComponentScalarDeltaSync.NotifyEntityDespawned(msg.MapId, msg.ThingId);
        Map? map = FindMapById(msg.MapId);
        if (map == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.ThingId, "despawnMissingMap");

        Thing? existing = FindThingById(map, msg.ThingId);
        if (existing == null || !existing.Spawned)
            return new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget, msg.MapId, msg.ThingId);

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            bool wasResource = AffectsResourceCounter(existing);
            if (existing is Pawn despawnedPawn)
            {
                ThingScribeSerializer.RememberRecentlyDespawnedPawn(despawnedPawn);
            }
            else if (existing is Corpse { InnerPawn: { } despawnedInnerPawn })
            {
                ThingScribeSerializer.RememberRecentlyDespawnedPawn(despawnedInnerPawn);
            }
            if (existing is AttachableThing attachable && attachable.parent != null)
            {
                try { attachable.parent.TryGetComp<CompAttachBase>()?.RemoveAttachment(attachable); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch13", ex); }
                attachable.parent = null;
            }
            bool wasPawnOrCorpse = existing is Pawn || existing is Corpse;
            Ideo? despawnedHumanlikeIdeo = existing is Pawn despawnedHuman && despawnedHuman.RaceProps?.Humanlike == true
                ? despawnedHuman.ideo?.Ideo
                : null;
            map.designationManager?.RemoveAllDesignationsOn(existing);
            existing.DeSpawn((DestroyMode)msg.DestroyMode);
            if (existing is Corpse despawnedCorpse && map.mapPawns?.AllPawnsSpawned is { } livePawnsForCorpse)
            {
                for (int pi = 0; pi < livePawnsForCorpse.Count; pi++)
                {
                    if (livePawnsForCorpse[pi]?.carryTracker?.CarriedThing is { } cThing && cThing.thingIDNumber == despawnedCorpse.thingIDNumber)
                        WorkReservationSync.RebindReplacedThingInJobs(cThing, map);
                    WorkReservationSync.SanitizePawnJobTargets(livePawnsForCorpse[pi]);
                }
            }
            if (existing is GravshipLandingMarker despawnedMarker)
                ClearGravshipLandingConfirmationIfMatching(despawnedMarker);
            ReconcileMapTooltipGiverList(map);
            DespawnsApplied++;
            if (wasResource) _dirtyResourceMapIds.Add(map.uniqueID);
            if (despawnedHumanlikeIdeo != null)
                ThingScribeSerializer.TryRecacheIdeoBelieverCount(despawnedHumanlikeIdeo, isHost: false);
            if (wasPawnOrCorpse) Find.ColonistBar?.MarkColonistsDirty();
        });
        return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId, msg.ThingId);
    }

    internal static bool ClearGravshipLandingConfirmationIfMatching(
        GravshipLandingMarker? despawnedMarker,
        WorldComponent_GravshipController? controllerOverride = null)
    {
        if (!PlayDataLoader.Loaded)
            return false;
        var gc = controllerOverride ?? (Current.Game?.World != null ? Find.GravshipController : null);
        if (gc == null || GravshipControllerLandingMarkerField == null)
            return false;

        var activeMarker = GravshipControllerLandingMarkerField.GetValue(gc) as GravshipLandingMarker;
        if (activeMarker == null)
            return false;

        if (!ReferenceEquals(activeMarker, despawnedMarker) && !activeMarker.Destroyed && activeMarker.Spawned)
            return false;

        GravshipControllerLandingMarkerField.SetValue(gc, null);
        gc.landingMap = null;
        GravshipControllerMoveDesignatorField?.SetValue(gc, null);
        return true;
    }

    private ClientApplyResult ApplyThingRefresh(ThingScribeMessage msg)
    {
        long nowMs = Environment.TickCount64;
        if (!ShortDisconnectReplayService.Shared.IsClientCatchingUp && IsInspectSuppressed(msg.ThingId, nowMs))
        {
            Map? deferredMap = FindMapById(msg.MapId);
            Thing? capturedTarget = deferredMap != null ? FindThingById(deferredMap, msg.ThingId) : null;
            _deferredSuppressedRefreshes[msg.ThingId] = (msg, capturedTarget, null);
            RefreshesDeferred++;
            return new ClientApplyResult(ClientApplyOutcome.Deferred, msg.MapId, msg.ThingId, "inspectSuppressed");
        }

        Map? map = FindMapById(msg.MapId);
        if (map == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.ThingId, "refreshMissingMap");

        Thing? existing = FindThingById(map, msg.ThingId);
        if (existing == null)
        {
            if (UI.MirrorPlaceholderRenderer.HasActiveMarker(msg.MapId, msg.ThingId, out var marker))
            {
                if (!CanAttemptPlaceholderUpgrade(marker))
                {
                    UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                        msg.MapId,
                        msg.ThingId,
                        ClampCoord(msg.PosX),
                        ClampCoord(msg.PosZ),
                        (byte)(msg.Rot4 & 0x3),
                        marker.SizeX,
                        marker.SizeZ,
                        marker.Category,
                        marker.Reason,
                        marker.DefName,
                        marker.Label,
                        marker.SourcePackageName);
                    return new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder, msg.MapId, msg.ThingId, "refreshActivePlaceholder");
                }
            }
            else if (UI.MirrorPlaceholderRenderer.HasTombstone(msg.MapId, msg.ThingId))
            {
                // Stale ThingRefresh after explicit ThingDespawn must not resurrect a removed entity.
                return new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget, msg.MapId, msg.ThingId, "tombstoned");
            }
            return ApplyThingSpawn(msg);
        }

        return ApplyThingRefreshImmediate(msg, map, existing);
    }

    private void TryApplyDeferredRefresh(ThingScribeMessage msg, Thing? capturedTarget, PawnInspectSyncMessage? patient)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            RefreshesDeferredDiscarded++;
            ResolveDeferredEntitySeq(msg.MapId, msg.ThingId, new ClientApplyResult(ClientApplyOutcome.Failed, msg.MapId, msg.ThingId, "notPlaying"));
            return;
        }

        Map? map = FindMapById(msg.MapId);
        Thing? current = map != null ? FindThingById(map, msg.ThingId) : null;
        if (current == null || !current.Spawned || (capturedTarget != null && !ReferenceEquals(current, capturedTarget)))
        {
            RefreshesDeferredDiscarded++;
            ResolveDeferredEntitySeq(
                msg.MapId,
                msg.ThingId,
                new ClientApplyResult(
                    current == null ? ClientApplyOutcome.AlreadyAtTarget : ClientApplyOutcome.Failed,
                    msg.MapId,
                    msg.ThingId,
                    "deferredTargetReplacedOrRemoved"));
            return;
        }

        var res = ApplyThingRefreshImmediate(msg, map!, current);
        if (patient != null)
        {
            var patientRes = ApplyPawnInspectSync(patient);
            if (res.IsLiveSuccess && !patientRes.CanAdvanceWatermark)
                res = patientRes;
        }
        ResolveDeferredEntitySeq(msg.MapId, msg.ThingId, res);
        if (res.IsLiveSuccess)
        {
            RefreshesDeferredApplied++;
            if (res.CanRecordEntitySequence)
            {
                long safeSeq = UnresolvedStateSeqCount == 0
                    ? Math.Max(LastContiguousAppliedStateSeq, ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq)
                    : LastContiguousAppliedStateSeq;
                if (safeSeq > 0)
                    TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(msg.MapId, msg.ThingId, safeSeq);
            }
        }
        else
        {
            RefreshesDeferredDiscarded++;
        }
    }

    internal static bool HasMatchingIdentity(Thing existing, string xml)
    {
        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            if (!reader.ReadToFollowing("thing")) return false;
            using var thing = reader.ReadSubtree();
            string? def = null, id = null;
            while (thing.Read())
            {
                if (thing.Depth != 1 || thing.NodeType != System.Xml.XmlNodeType.Element) continue;
                if (thing.Name == "def") def = thing.ReadString();
                else if (thing.Name == "id") id = thing.ReadString();
                if (def != null && id != null)
                {
                    if (def == existing.def.defName && id == existing.ThingID)
                        return true;
                    if (!existing.def.saveCompressible &&
                        MirrorCompatibilityRegistry.IsClientCompatibilityActive &&
                        string.Equals(id, $"{def}{existing.thingIDNumber}", StringComparison.Ordinal) &&
                        MirrorSurrogateDefRegistry.TryResolveMissingDefName(typeof(ThingDef), def, out string mappedDef) &&
                        string.Equals(mappedDef, existing.def.defName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                    return false;
                }
            }
        }
        catch (System.Xml.XmlException) { }
        return false;
    }

    private ClientApplyResult ApplyThingRefreshImmediate(ThingScribeMessage msg, Map map, Thing existing)
    {
        if (existing.def?.saveCompressible == true && !HasMatchingIdentity(existing, msg.XmlPayload))
        {
            RimCoopSession.ClientConnection?.Reconnect();
            return new ClientApplyResult(ClientApplyOutcome.Failed, map.uniqueID, msg.ThingId, "compressibleIdentityMismatch");
        }

        ClientApplyResult outcome = new(ClientApplyOutcome.Failed, map.uniqueID, msg.ThingId, "refreshNotCompleted");
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (existing is Pawn existingPawn)
            {
                SanitizeReport? pawnReport;
                bool pawnOk;
                using (new TolerantMirrorScribePatches.IncrementalSanitizeScope(
                           map.uniqueID, SanitizeHolderKind.Pawn, existingPawn.thingIDNumber, existingPawn.def?.defName))
                {
                    pawnOk = ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(existingPawn, msg.XmlPayload, map);
                    pawnReport = TolerantMirrorScribePatches.ConsumeLastIncrementalSanitizeReport();
                }
                if (pawnReport != null)
                {
                    MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                        msg.HostEpoch,
                        map.uniqueID,
                        SanitizeHolderKind.Pawn,
                        existingPawn.thingIDNumber,
                        pawnReport,
                        MirrorDataDomain.AllWritable,
                        out _);
                }
                if (!TargetedIntegrityRepairer.TryRebindUnresolvedThingReferences(map, existingPawn, msg.XmlPayload))
                {
                    outcome = new ClientApplyResult(ClientApplyOutcome.MissingDependency, map.uniqueID, msg.ThingId, "unresolvedPawnCompRef");
                    return;
                }
                if (pawnOk)
                {
                    if (existingPawn.carryTracker?.CarriedThing is { } refreshedCarried)
                        WorkReservationSync.RebindReplacedThingInJobs(refreshedCarried, map);
                    WorkReservationSync.SanitizePawnJobTargets(existingPawn);
                    CaptureEntityConfirmedBaselines(map.uniqueID, existingPawn);
                }
                outcome = new ClientApplyResult(pawnOk ? ClientApplyOutcome.Applied : ClientApplyOutcome.Failed, map.uniqueID, msg.ThingId);
                return;
            }

            SanitizeReport? thingReport;
            bool refreshed;
            using (new TolerantMirrorScribePatches.IncrementalSanitizeScope(
                       map.uniqueID, SanitizeHolderKind.Thing, existing.thingIDNumber, existing.def?.defName))
            {
                refreshed = Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots
                    ? Commands.UniversalConfigDialogRelay.RefreshRemoteThingWithWindowRebase(map, existing, msg.XmlPayload)
                    : ThingScribeSerializer.TryRefreshThingInPlace(existing, msg.XmlPayload, map);
                thingReport = TolerantMirrorScribePatches.ConsumeLastIncrementalSanitizeReport();
            }
            if (thingReport != null)
            {
                MirrorCompatibilityRegistry.CommitIncrementalSanitizeReport(
                    msg.HostEpoch,
                    map.uniqueID,
                    SanitizeHolderKind.Thing,
                    existing.thingIDNumber,
                    thingReport,
                    MirrorDataDomain.AllWritable,
                    out _);
            }
            if (refreshed)
            {
                if (!TargetedIntegrityRepairer.TryRebindUnresolvedThingReferences(map, existing, msg.XmlPayload))
                {
                    outcome = new ClientApplyResult(ClientApplyOutcome.MissingDependency, map.uniqueID, msg.ThingId, "unresolvedThingCompRef");
                    return;
                }
                CaptureEntityConfirmedBaselines(map.uniqueID, existing);
                if (AffectsResourceCounter(existing))
                    _dirtyResourceMapIds.Add(map.uniqueID);
                if (existing is IBillGiver refreshedGiver)
                    ReconcileOpenBillDialogs(refreshedGiver);
                outcome = new ClientApplyResult(ClientApplyOutcome.Applied, map.uniqueID, msg.ThingId);
            }
        });
        return outcome;
    }

    private static bool IsCompatibleDefTransition(Thing existing, Thing incoming)
    {
        if (existing.def == incoming.def) return true;
        if (!MirrorCompatibilityRegistry.IsClientCompatibilityActive) return false;
        if (existing.def?.saveCompressible == true || incoming.def?.saveCompressible == true)
            return false;
        return MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(existing.def, out _) ||
               MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(incoming.def, out _);
    }

    private static short ClampCoord(int value) =>
        (short)Math.Clamp(value, -4096, 4096);

    private static bool CanAttemptPlaceholderUpgrade(in UI.MirrorPlaceholderRecord marker)
    {
        if (MirrorCompatibilityRegistry.ClientCatalogRevision <= marker.CreatedAtCatalogRevision)
            return false;
        if (string.IsNullOrWhiteSpace(marker.DefName))
            return false;
        var td = DefDatabase<ThingDef>.GetNamedSilentFail(marker.DefName);
        return td != null && td.thingClass != null && MirrorSurrogateDefRegistry.IsSafeSurrogateTargetClass(td.thingClass, td, null);
    }

    private static void CommitSpawnMarkerSeeds(in ThingScribeMessage msg, IReadOnlyList<RemovedEntityMarkerSeed> seeds)
    {
        if (seeds == null || seeds.Count == 0) return;
        for (int i = 0; i < seeds.Count; i++)
        {
            var s = seeds[i];
            int thingId = s.ThingId > 0 ? s.ThingId : msg.ThingId;
            if (thingId <= 0) continue;
            short px = s.HasPosition ? s.PosX : ClampCoord(msg.PosX);
            short pz = s.HasPosition ? s.PosZ : ClampCoord(msg.PosZ);
            byte rot = s.HasPosition ? s.Rot4 : (byte)(msg.Rot4 & 0x3);
            UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                msg.MapId,
                thingId,
                px,
                pz,
                rot,
                s.SizeX,
                s.SizeZ,
                s.Category,
                s.Reason,
                s.DefName,
                s.Label,
                s.SourcePackageName,
                allowReplaceTombstoneOnFreshSpawn: true);
        }
    }

    private static bool TryDegradeFailedSpawnToPlaceholder(in ThingScribeMessage msg, Thing? failedThing, Exception? ex)
    {
        bool isDegradedThing = failedThing?.def != null && MirrorSurrogateDefRegistry.IsDegradedOrSurrogate(failedThing.def, out _);
        if (!MirrorWorldBootstrap.IsCurrentGameMirror ||
            (!MirrorCompatibilityRegistry.IsClientCompatibilityActive && !isDegradedThing))
        {
            return false;
        }

        if (ex != null || failedThing != null)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.RemoteApply,
                "ClientSyncApplier.SpawnDegradeToPlaceholder",
                ex,
                failedThing?.def?.defName ?? $"thingId={msg.ThingId}");
        }

        if (UI.MirrorPlaceholderRenderer.HasActiveMarker(msg.MapId, msg.ThingId, out _))
            return true;

        string defName = failedThing?.def?.defName ?? ExtractXmlThingDefName(msg.XmlPayload);
        byte sizeX = (byte)Math.Clamp(failedThing?.def?.size.x ?? 1, 1, 32);
        byte sizeZ = (byte)Math.Clamp(failedThing?.def?.size.z ?? 1, 1, 32);
        byte category = (byte)(failedThing?.def?.category ?? ThingCategory.Building);
        string label = failedThing?.def?.label ?? defName;
        string pkgName = string.Empty;
        var reason = MirrorCompatibilityRegistry.IsClientWaitingForInitialCatalog
            ? DefDegradationReason.CatalogPending
            : DefDegradationReason.UnsafeInstantiation;

        if (!string.IsNullOrEmpty(defName) &&
            MirrorCompatibilityRegistry.TryGetClientDefDegradation("ThingDef", defName, out var degInfo))
        {
            if (!string.IsNullOrWhiteSpace(degInfo.Label))
                label = degInfo.Label;
            pkgName = degInfo.SourcePackageName;
            if (degInfo.Reason != DefDegradationReason.None)
                reason = degInfo.Reason;
        }

        return UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            msg.MapId,
            msg.ThingId,
            ClampCoord(msg.PosX),
            ClampCoord(msg.PosZ),
            (byte)(msg.Rot4 & 0x3),
            sizeX,
            sizeZ,
            category,
            reason,
            string.IsNullOrWhiteSpace(defName) ? $"Thing_{msg.ThingId}" : defName,
            string.IsNullOrWhiteSpace(label) ? $"#{msg.ThingId}" : label,
            pkgName,
            allowReplaceTombstoneOnFreshSpawn: true);
    }

    private static string ExtractXmlThingDefName(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return string.Empty;
        try
        {
            using var reader = System.Xml.XmlReader.Create(
                new StringReader(xml),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            if (reader.ReadToFollowing("def"))
                return reader.ReadElementContentAsString().Trim();
        }
        catch
        {
            // Malformed fragment falls back to synthetic placeholder tag.
        }
        return string.Empty;
    }

    private static void UnwindFailedSpawnThing(Map map, Thing? thing)
    {
        if (thing == null) return;
        try
        {
            if (thing.Spawned)
                thing.DeSpawn(DestroyMode.Vanish);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ClientSyncApplier.UnwindFailedSpawn.DeSpawn", ex);
        }

        try
        {
            if (map.listerThings != null && map.listerThings.Contains(thing))
                map.listerThings.Remove(thing);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ClientSyncApplier.UnwindFailedSpawn.Lister", ex);
        }

        try
        {
            if (map.thingGrid != null && thing.def != null && thing.Position.InBounds(map))
                map.thingGrid.Deregister(thing);
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ClientSyncApplier.UnwindFailedSpawn.Grid", ex);
        }

        try
        {
            if (map.dynamicDrawManager != null &&
                DynamicDrawThingsField?.GetValue(map.dynamicDrawManager) is System.Collections.IList drawList &&
                drawList.Contains(thing))
            {
                drawList.Remove(thing);
            }
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ClientSyncApplier.UnwindFailedSpawn.Draw", ex);
        }

        ReconcileMapTooltipGiverList(map);
    }

    internal static void CaptureEntityConfirmedBaselines(int mapId, Thing entity)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorCompatibilityRegistry.IsClientCompatibilityActive)
            return;
        var kind = entity is Pawn ? SanitizeHolderKind.Pawn : SanitizeHolderKind.Thing;
        if (entity is IBillGiver giver && giver.BillStack != null)
        {
            Commands.MirrorPartialStateGuard.CaptureConfirmedClientBaseline(
                mapId, kind, entity.thingIDNumber, MirrorDataDomain.Bills, giver.BillStack);
        }
        if (entity is IStoreSettingsParent storeParent && storeParent.GetStoreSettings() is { } settings)
        {
            Commands.MirrorPartialStateGuard.CaptureConfirmedClientBaseline(
                mapId, kind, entity.thingIDNumber, MirrorDataDomain.StorageFilter, settings);
        }
    }

    internal static bool AffectsResourceCounter(Thing? thing)
    {
        if (thing == null) return false;
        if (thing.def?.CountAsResource == true || thing is ISlotGroupParent) return true;
        return thing is MinifiedThing minified && minified.InnerThing?.def?.CountAsResource == true;
    }

    private static ClientApplyResult ApplyGridDeltaBatch(GridDeltaBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, Reason: "gridMissingMap");

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            bool foundationChanged = false;
            for (int i = 0; i < msg.Changes.Count; i++)
            {
                var c = msg.Changes[i];
                var cell = new IntVec3(c.X, 0, c.Z);
                if (!cell.InBounds(map)) continue;

                switch (c.Kind)
                {
                    case GridDeltaKind.Terrain:
                        var tDef = DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                        if (tDef != null)
                        {
                            MirrorClientPatches.BeginSuppressMirrorSignals();
                            try
                            {
                                map.terrainGrid?.SetTerrain(cell, tDef);
                            }
                            finally
                            {
                                MirrorClientPatches.EndSuppressMirrorSignals();
                            }
                            map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        }
                        break;

                    case GridDeltaKind.Roof:
                        var rDef = string.IsNullOrEmpty(c.DefName) ? null : DefDatabase<RoofDef>.GetNamedSilentFail(c.DefName);
                        map.roofGrid?.SetRoof(cell, rDef);
                        map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Roofs);
                        break;

                    case GridDeltaKind.Fog:
                        if (c.BoolValue)
                            map.fogGrid?.Refog(new CellRect(cell.x, cell.z, 1, 1));
                        else
                            map.fogGrid?.Unfog(cell);
                        map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.FogOfWar);
                        break;

                    case GridDeltaKind.Snow:
                        map.snowGrid?.SetDepth(cell, Math.Clamp(c.FloatValue, 0f, 1f));
                        map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Snow);
                        break;

                    case GridDeltaKind.Foundation:
                        if (c.BoolValue)
                        {
                            var fDef = string.IsNullOrEmpty(c.DefName) ? null : DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                            if (fDef != null && fDef.isFoundation && map.terrainGrid != null)
                            {
                                if (map.terrainGrid.UnderTerrainAt(cell) != null)
                                    map.terrainGrid.RemoveTopLayer(cell, doLeavings: false);
                                map.terrainGrid.SetFoundation(cell, fDef);
                                foundationChanged = true;
                            }
                        }
                        else if (map.terrainGrid?.FoundationAt(cell) != null)
                        {
                            map.terrainGrid.RemoveFoundation(cell, doLeavings: false);
                            foundationChanged = true;
                        }
                        map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        break;

                    case GridDeltaKind.TerrainRemoveTopLayer:
                        if (map.terrainGrid != null && map.terrainGrid.UnderTerrainAt(cell) != null)
                        {
                            map.terrainGrid.RemoveTopLayer(cell, doLeavings: false);
                            map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        }
                        break;

                    case GridDeltaKind.TempTerrain:
                        var tmpDef = string.IsNullOrEmpty(c.DefName) ? null : DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                        if (tmpDef != null && tmpDef.temporary && map.terrainGrid != null)
                        {
                            map.terrainGrid.SetTempTerrain(cell, tmpDef);
                            map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        }
                        break;

                    case GridDeltaKind.TempTerrainRemove:
                        if (map.terrainGrid?.TempTerrainAt(cell) != null)
                        {
                            map.terrainGrid.RemoveTempTerrain(cell, doLeavings: false, preventDestroyEffects: c.BoolValue);
                            map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        }
                        break;

                    case GridDeltaKind.TerrainColor:
                        if (map.terrainGrid != null)
                        {
                            var colDef = string.IsNullOrEmpty(c.DefName) ? null : DefDatabase<ColorDef>.GetNamedSilentFail(c.DefName);
                            map.terrainGrid.SetTerrainColor(cell, colDef);
                            map.mapDrawer?.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                        }
                        break;

                    case GridDeltaKind.Pollution:
                        map.pollutionGrid?.SetPolluted(cell, c.BoolValue, silent: true);
                        break;

                    case GridDeltaKind.Sand:
                        if (ModsConfig.OdysseyActive)
                            map.sandGrid?.SetDepth(cell, c.FloatValue);
                        break;

                    case GridDeltaKind.UnderTerrain:
                        if (map.terrainGrid != null && !string.IsNullOrEmpty(c.DefName))
                        {
                            var underDef = DefDatabase<TerrainDef>.GetNamedSilentFail(c.DefName);
                            if (underDef != null)
                                map.terrainGrid.SetUnderTerrain(cell, underDef);
                        }
                        break;

                    case GridDeltaKind.DeepResource:
                        if (map.deepResourceGrid != null)
                        {
                            int cnt = Math.Max(0, Mathf.RoundToInt(c.FloatValue));
                            ThingDef? oreDef = cnt > 0 && !string.IsNullOrEmpty(c.DefName)
                                ? DefDatabase<ThingDef>.GetNamedSilentFail(c.DefName)
                                : null;
                            map.deepResourceGrid.SetAt(cell, oreDef, oreDef != null ? cnt : 0);
                        }
                        break;
                }
            }

            if (foundationChanged)
            {
                map.substructureGrid?.MarkDirty();
                ThingScribeSerializer.RefreshMapGravshipFacilities(map);
            }
        });
        return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId);
    }

    private static readonly Dictionary<int, Thing> DesignationThingIndexScratch = new(64);

    private static ClientApplyResult ApplyDesignationDeltaBatch(DesignationDeltaBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map?.designationManager == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, Reason: "designationMissingMap");

        int thingTargetCount = 0;
        for (int i = 0; i < msg.Changes.Count; i++)
        {
            if (msg.Changes[i].TargetThingId >= 0)
            {
                thingTargetCount++;
                if (thingTargetCount >= BatchThingIndexThreshold)
                    break;
            }
        }
        bool useIndex = thingTargetCount >= BatchThingIndexThreshold;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (useIndex)
                EntityLookup.PopulateThingIndex(map, DesignationThingIndexScratch);
            try
            {
                for (int i = 0; i < msg.Changes.Count; i++)
                {
                    var d = msg.Changes[i];
                    var desDef = DefDatabase<DesignationDef>.GetNamedSilentFail(d.DefName);
                    if (desDef == null) continue;

                    LocalTargetInfo target;
                    if (d.TargetThingId >= 0)
                    {
                        Thing? t = useIndex
                            ? (DesignationThingIndexScratch.TryGetValue(d.TargetThingId, out var indexed) ? indexed : null)
                            : FindThingById(map, d.TargetThingId);
                        if (t == null)
                        {
                            if (!d.IsAdd)
                            {
                                var allDes = map.designationManager.AllDesignations;
                                if (allDes != null)
                                {
                                    for (int di = allDes.Count - 1; di >= 0; di--)
                                    {
                                        var stale = allDes[di];
                                        if (stale != null &&
                                            stale.def == desDef &&
                                            stale.target.HasThing &&
                                            stale.target.Thing?.thingIDNumber == d.TargetThingId)
                                        {
                                            map.designationManager.RemoveDesignation(stale);
                                        }
                                    }
                                }
                            }
                            continue;
                        }
                        target = new LocalTargetInfo(t);
                    }
                    else
                    {
                        var cell = new IntVec3(d.X, 0, d.Z);
                        if (!cell.InBounds(map)) continue;
                        target = new LocalTargetInfo(cell);
                    }

                    Designation? existing = target.HasThing
                        ? map.designationManager.DesignationOn(target.Thing, desDef)
                        : map.designationManager.DesignationAt(target.Cell, desDef);
                    if (d.IsAdd)
                    {
                        var colorDef = string.IsNullOrEmpty(d.ColorDefName)
                            ? null
                            : DefDatabase<ColorDef>.GetNamedSilentFail(d.ColorDefName);
                        if (existing == null)
                            map.designationManager.AddDesignation(new Designation(target, desDef, colorDef));
                        else if (colorDef != null)
                            existing.colorDef = colorDef;
                    }
                    else
                    {
                        if (existing != null)
                            map.designationManager.RemoveDesignation(existing);
                    }
                }
            }
            finally
            {
                if (useIndex)
                    DesignationThingIndexScratch.Clear();
            }
        });
        return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId);
    }

    internal static bool ShouldSkipTransientVisualEventDuringCatchup(VisualEventKind kind, bool isReplayingDeferred) =>
        isReplayingDeferred && kind is VisualEventKind.Fleck
            or VisualEventKind.Sound
            or VisualEventKind.Explosion
            or VisualEventKind.ProjectileLaunch
            or VisualEventKind.FeedbackMote
            or VisualEventKind.FloatingText
            or VisualEventKind.Particle;

    private static ClientApplyResult ApplyVisualEventBatch(VisualEventBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, Reason: "visualEventMissingMap");

        MirrorSyncRuntime.RunVisualPlayback(() =>
        {
            bool isReplayingDeferred = MirrorWorldBootstrap.IsReplayingDeferredUpdates;
            for (int i = 0; i < msg.Events.Count; i++)
            {
                var e = msg.Events[i];
                if (ShouldSkipTransientVisualEventDuringCatchup(e.Kind, isReplayingDeferred))
                    continue;
                switch (e.Kind)
                {
                    case VisualEventKind.FloatingText:
                    case VisualEventKind.Particle:
                        MapParticles.Replay(map, e);
                        break;
                    case VisualEventKind.Fleck:
                        var fleckDef = DefDatabase<FleckDef>.GetNamedSilentFail(e.DefOrText);
                        if (fleckDef != null)
                        {
                            FleckMaker.Static(new Vector3(e.PosX, 0f, e.PosZ), map, fleckDef, e.Scale > 0f ? e.Scale : 1f);
                        }
                        break;

                    case VisualEventKind.Sound:
                        var soundDef = DefDatabase<SoundDef>.GetNamedSilentFail(e.DefOrText);
                        if (soundDef != null)
                        {
                            var cell = new IntVec3((int)e.PosX, 0, (int)e.PosZ);
                            if (cell.InBounds(map))
                                soundDef.PlayOneShot(SoundInfo.InMap(new TargetInfo(cell, map)));
                            else if (Find.CurrentMap == map)
                                soundDef.PlayOneShot(SoundInfo.OnCamera());
                        }
                        break;

                    case VisualEventKind.Message:
                        Messages.Message(e.DefOrText, MessageTypeDefOf.NeutralEvent, historical: false);
                        break;

                    case VisualEventKind.Letter:
                        Find.LetterStack?.ReceiveLetter("RimCoop", e.DefOrText, LetterDefOf.NeutralEvent);
                        break;

                    case VisualEventKind.Explosion:
                    {
                        var cell = new IntVec3((int)e.PosX, 0, (int)e.PosZ);
                        float radius = e.Scale > 0f ? e.Scale : 2f;
                        // Explosion audio is already delivered accurately via VisualEventKind.Sound
                        // (respecting doSoundEffects and custom explosionSound overrides).
                        if (cell.InBounds(map))
                        {
                            FleckMaker.Static(new Vector3(e.PosX, 0f, e.PosZ), map, FleckDefOf.ExplosionFlash, radius * 2f);
                            if (Find.CurrentMap == map)
                                Find.CameraDriver?.shaker?.DoShake(Mathf.Clamp(radius * 0.15f, 0.2f, 2f));
                        }
                        break;
                    }

                    case VisualEventKind.ProjectileLaunch:
                    {
                        if (!SyncWireCodec.TryUnpackProjectileLaunch(e.DefOrText, out string projDefName, out float destX, out float destZ, out string? projXml))
                            break;
                        var projDef = DefDatabase<ThingDef>.GetNamedSilentFail(projDefName);
                        if (projDef?.projectile == null)
                            break;
                        var startCell = new IntVec3(
                            Math.Clamp(Mathf.FloorToInt(e.PosX), 0, map.Size.x - 1),
                            0,
                            Math.Clamp(Mathf.FloorToInt(e.PosZ), 0, map.Size.z - 1));
                        Thing? made;
                        if (!string.IsNullOrEmpty(projXml))
                        {
                            if (!ThingScribeSerializer.TryDeserializeThing(projXml, map, out made) || made == null)
                                break;
                        }
                        else
                        {
                            try
                            {
                                made = ThingMaker.MakeThing(projDef);
                            }
                            catch (Exception ex)
                            {
                                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch17", ex);
                                break;
                            }
                        }
                        if (made is Projectile proj)
                        {
                            float alt = projDef.Altitude;
                            bool configured = ClientVisualTicker.ConfigureVisualProjectile(
                                proj,
                                new Vector3(e.PosX, alt, e.PosZ),
                                new Vector3(destX, alt, destZ),
                                Math.Max(1, Mathf.RoundToInt(e.Scale)));
                            if (!configured || !ClientVisualTicker.IsRenderSafeProjectile(proj))
                                break;

                            ClientVisualTicker.AssignClientVisualThingId(proj);
                            GenSpawn.Spawn(proj, startCell, map);
                            if (startCell.GetEdifice(map) is Building_TurretGun turret && turret.Top != null)
                            {
                                var aimDelta = new Vector3(destX, 0f, destZ) - turret.DrawPos;
                                if (aimDelta.MagnitudeHorizontalSquared() > 0.0001f)
                                    turret.Top.CurRotation = aimDelta.AngleFlat();
                            }
                            if (!ClientVisualTicker.IsRenderSafeProjectile(proj))
                            {
                                try
                                {
                                    if (!proj.Destroyed && proj.Spawned)
                                        proj.Destroy(DestroyMode.Vanish);
                                }
                                catch (Exception ex)
                                {
                                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch18", ex);
                                }
                                break;
                            }
                            ClientVisualTicker.TrackVisualProjectile(proj);
                        }
                        break;
                    }

                    case VisualEventKind.WorkProgress:
                    {
                        if (SyncWireCodec.TryUnpackWorkProgress(e.DefOrText, out int barKey, out float offsetZ))
                        {
                            ClientVisualTicker.UpsertClientProgressBar(
                                map,
                                barKey,
                                e.PosX,
                                e.PosZ,
                                e.Scale,
                                offsetZ,
                                e.MessageTypeId != 0);
                        }
                        break;
                    }

                    case VisualEventKind.FeedbackMote:
                    {
                        var moteDef = DefDatabase<ThingDef>.GetNamedSilentFail(e.DefOrText);
                        if (moteDef != null)
                        {
                            var loc = new Vector3(e.PosX, 0f, e.PosZ);
                            if (loc.InBounds(map))
                            {
                                MoteMaker.MakeStaticMote(loc, map, moteDef, e.Scale > 0f ? e.Scale : 1f, makeOffscreen: true);
                            }
                        }
                        break;
                    }

                    case VisualEventKind.PawnAimStance:
                    {
                        if (string.IsNullOrEmpty(e.DefOrText))
                            break;
                        string[] parts = e.DefOrText.Split(':');
                        if (parts.Length < 3 ||
                            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pawnId) ||
                            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ticksLeft) ||
                            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetThingId))
                        {
                            break;
                        }
                        Pawn? pawn = FindSpawnedPawnById(map, pawnId);
                        if (pawn?.stances == null)
                            break;

                        byte stanceKind = (byte)(e.MessageTypeId & 0x03);
                        bool drawAimPie = (e.MessageTypeId & 0x04) != 0;
                        bool neverAimWeapon = (e.MessageTypeId & 0x08) != 0;
                        LocalTargetInfo focusTarg = LocalTargetInfo.Invalid;
                        if (targetThingId >= 0 && FindThingById(map, targetThingId) is { Spawned: true } targThing)
                        {
                            focusTarg = new LocalTargetInfo(targThing);
                        }
                        else
                        {
                            var targCell = new IntVec3(Mathf.RoundToInt(e.PosX), 0, Mathf.RoundToInt(e.PosZ));
                            if (targCell.InBounds(map))
                                focusTarg = new LocalTargetInfo(targCell);
                        }

                        ClientVisualTicker.ApplyVisualPawnAimStance(
                            pawn,
                            stanceKind,
                            focusTarg,
                            ticksLeft,
                            e.Scale,
                            drawAimPie,
                            neverAimWeapon);
                        break;
                    }

                    case VisualEventKind.PawnPathDest:
                    {
                        if (!int.TryParse(e.DefOrText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pawnId))
                            break;
                        Pawn? pawn = FindSpawnedPawnById(map, pawnId);
                        if (pawn?.pather == null)
                            break;

                        ReleaseClientVisualPath(pawn.pather);
                        bool moving = e.Scale > 0.5f;
                        if (moving)
                        {
                            var destCell = new IntVec3(Mathf.RoundToInt(e.PosX), 0, Mathf.RoundToInt(e.PosZ));
                            if (destCell.InBounds(map))
                            {
                                var peMode = Enum.IsDefined(typeof(PathEndMode), e.MessageTypeId)
                                    ? (PathEndMode)e.MessageTypeId
                                    : PathEndMode.OnCell;
                                var destTarget = new LocalTargetInfo(destCell);
                                PatherDestinationField?.SetValue(pawn.pather, destTarget);
                                PatherPeModeField?.SetValue(pawn.pather, peMode);
                                pawn.pather.curPathJobIsStale = false;
                                if (map.pathFinder != null)
                                {
                                    try
                                    {
                                        PawnPath path = map.pathFinder.FindPathNow(pawn.Position, destTarget, pawn, null, peMode);
                                        if (path != null && path.Found)
                                        {
                                            pawn.pather.curPath = path;
                                            AdvanceClientVisualPath(pawn.pather, pawn.Position);
                                        }
                                        else
                                        {
                                            path?.ReleaseToPool();
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch19", ex);
                                    }
                                }
                            }
                        }
                        else
                        {
                            PatherDestinationField?.SetValue(pawn.pather, LocalTargetInfo.Invalid);
                        }
                        break;
                    }
                }
            }
        });
        return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId);
    }

    private static Pawn? FindSpawnedPawnById(Map map, int pawnId)
    {
        var pawns = map.mapPawns?.AllPawnsSpawned;
        if (pawns == null) return null;
        for (int i = 0; i < pawns.Count; i++)
        {
            if (pawns[i]?.thingIDNumber == pawnId)
                return pawns[i];
        }
        return null;
    }

    private static void ReleaseClientVisualPath(Pawn_PathFollower pather)
    {
        if (pather.curPath != null)
        {
            try { pather.curPath.ReleaseToPool(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch14", ex); }
            pather.curPath = null;
        }
    }

    private static void AdvanceClientVisualPath(Pawn_PathFollower pather, IntVec3 pawnPos)
    {
        var path = pather.curPath;
        if (path == null || !path.Found)
            return;

        int guard = 0;
        while (path.NodesLeftCount > 1 && guard++ < 8)
        {
            if (path.Peek(0) == pawnPos)
            {
                path.ConsumeNextNode();
                continue;
            }
            if (path.NodesLeftCount > 2 && path.Peek(1) == pawnPos)
            {
                path.ConsumeNextNode();
                path.ConsumeNextNode();
                continue;
            }
            break;
        }
    }

    internal static PawnPosture DecodePostureFromPoseFlags(PawnPoseFlags flags)
    {
        if ((flags & (PawnPoseFlags.LayingPosture | PawnPoseFlags.Downed | PawnPoseFlags.Dead)) == 0)
            return PawnPosture.Standing;
        if ((flags & PawnPoseFlags.LayingInBed) != 0)
            return (flags & PawnPoseFlags.LayingFaceUp) != 0 ? PawnPosture.LayingInBedFaceUp : PawnPosture.LayingInBed;
        if ((flags & PawnPoseFlags.LayingFaceUp) != 0)
            return PawnPosture.LayingOnGroundFaceUp;
        return PawnPosture.LayingOnGroundNormal;
    }

    internal static PawnPosture ReconcilePawnPostureFromPoseFlags(Pawn pawn, PawnPoseFlags flags)
    {
        PawnPosture targetPosture = DecodePostureFromPoseFlags(flags);
        bool changed = (flags & PawnPoseFlags.Dead) == 0 &&
            ThingScribeSerializer.MirrorLivingMobility(pawn.health, (flags & PawnPoseFlags.Downed) != 0);
        if (pawn.jobs != null)
        {
            if (pawn.jobs.posture != targetPosture)
            {
                pawn.jobs.posture = targetPosture;
                changed = true;
            }

            // Non-colonist pawns (wild monsters, animals, insects, raiders) are not driven by WorkReservationSync.
            // When they wake up into Standing posture on Host, clear any stale snapshot LayDown job/driver on Client
            // so neither vanilla PawnRenderer nor animation mods (e.g. Yayo's Animation) render them sideways.
            if (targetPosture == PawnPosture.Standing && !pawn.IsColonistPlayerControlled)
            {
                bool staleSleepJob = pawn.jobs.curDriver?.asleep == true ||
                    string.Equals(pawn.jobs.curJob?.def?.defName, "LayDown", StringComparison.Ordinal);
                if (staleSleepJob)
                {
                    pawn.jobs.curJob = null;
                    pawn.jobs.curDriver = null;
                    changed = true;
                }
            }

        }
        if (changed)
        {
            try { pawn.Drawer?.renderer?.renderTree?.SetDirty(); } catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "ClientSyncApplier.Entities.Catch15", ex); }
        }
        return targetPosture;
    }

    internal static Pawn? ResolvePatient(Map map, int pawnId, int carrierId)
    {
        if (map.mapPawns?.AllPawnsSpawned is not { } pawns) return null;
        Pawn? match = null;
        foreach (var p in pawns)
        {
            if (p == null || !p.Spawned || p.Map != map) continue;
            if (p.thingIDNumber == pawnId)
            {
                if (carrierId != -1 || match != null) return null;
                match = p;
            }
            if (p.carryTracker?.CarriedThing is not Pawn held || held.thingIDNumber != pawnId) continue;
            if (match != null || p.thingIDNumber != carrierId || held.Spawned || held.Destroyed ||
                held.ParentHolder != p.carryTracker || p.carryTracker.pawn != p) return null;
            match = held;
        }
        return match;
    }

    private ClientApplyResult ApplyPawnInspectSync(PawnInspectSyncMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null)
            return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.PawnId, "inspectMissingMap");
        Pawn pawn;
        if (msg.HealthOnlyCarrierId is int carrier)
        {
            if (carrier >= 0 && _deferredSuppressedRefreshes.TryGetValue(carrier, out var deferred)
                && deferred.Msg.MapId == msg.MapId)
            {
                _deferredSuppressedRefreshes[carrier] = (deferred.Msg, deferred.CapturedTarget, msg);
                return new ClientApplyResult(ClientApplyOutcome.Deferred, msg.MapId, msg.PawnId, "carrierDeferred");
            }
            if (ResolvePatient(map, msg.PawnId, carrier) is not { } patient)
                return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.PawnId, "patientMissing");
            pawn = patient;
        }
        else
        {
            if (FindThingById(map, msg.PawnId) is not Pawn spawned || !spawned.Spawned)
                return new ClientApplyResult(ClientApplyOutcome.MissingDependency, msg.MapId, msg.PawnId, "pawnNotSpawned");
            pawn = spawned;
            bool isCustomCompDeltaOnly = msg.Needs.Count == 0 &&
                string.IsNullOrEmpty(msg.JobReport) &&
                string.IsNullOrEmpty(msg.HediffSetXml) &&
                string.IsNullOrEmpty(msg.EquipmentXml) &&
                string.IsNullOrEmpty(msg.ApparelXml) &&
                string.IsNullOrEmpty(msg.AbilitiesXml) &&
                string.IsNullOrEmpty(msg.PsychicEntropyXml) &&
                string.IsNullOrEmpty(msg.SkillsXml) &&
                string.IsNullOrEmpty(msg.MemoriesXml) &&
                string.IsNullOrEmpty(msg.ImmunityXml) &&
                msg.CustomComps is { Count: > 0 };
            if (!isCustomCompDeltaOnly)
            {
                if (!string.IsNullOrEmpty(msg.JobReport))
                    _liveJobReports[msg.PawnId] = msg.JobReport;
                else
                    _liveJobReports.Remove(msg.PawnId);
            }
        }

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (pawn.needs?.AllNeeds != null && msg.Needs.Count > 0)
            {
                var allNeeds = pawn.needs.AllNeeds;
                for (int i = 0; i < msg.Needs.Count; i++)
                {
                    var entry = msg.Needs[i];
                    for (int j = 0; j < allNeeds.Count; j++)
                    {
                        if (allNeeds[j]?.def != null &&
                            string.Equals(allNeeds[j].def.defName, entry.DefName, StringComparison.Ordinal))
                        {
                            allNeeds[j].CurLevel = entry.CurLevel;
                            break;
                        }
                    }
                }
            }

            _lastPawnInspectXml.TryGetValue(msg.PawnId, out var prevXml);
            bool graphicsDirty = false;
            bool abilitiesDirty = false;

            if (!string.IsNullOrEmpty(msg.HediffSetXml) &&
                !string.Equals(prevXml.HediffXml, msg.HediffSetXml, StringComparison.Ordinal) &&
                pawn.health?.hediffSet != null)
            {
                bool hediffOk = Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots
                    ? Commands.UniversalConfigDialogRelay.RefreshRemotePawnHediffSetWithWindowRebase(msg.MapId, pawn, msg.HediffSetXml, map)
                    : ThingScribeSerializer.TryRefreshExposableInPlace(pawn.health.hediffSet, msg.HediffSetXml, map);
                if (hediffOk)
                {
                    pawn.health.hediffSet.DirtyCache();
                    prevXml.HediffXml = msg.HediffSetXml;
                    graphicsDirty = true;
                    abilitiesDirty = true;
                }
            }

            if (!string.IsNullOrEmpty(msg.EquipmentXml) &&
                !string.Equals(prevXml.EquipXml, msg.EquipmentXml, StringComparison.Ordinal) &&
                pawn.equipment != null)
            {
                if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.equipment, msg.EquipmentXml, map))
                {
                    if (!msg.HealthOnlyCarrierId.HasValue)
                        prevXml.EquipXml = msg.EquipmentXml;
                    graphicsDirty = true;
                    abilitiesDirty = true;
                }
            }

            if (!string.IsNullOrEmpty(msg.ApparelXml) &&
                !string.Equals(prevXml.ApparelXml, msg.ApparelXml, StringComparison.Ordinal) &&
                pawn.apparel != null)
            {
                if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.apparel, msg.ApparelXml, map))
                {
                    if (!msg.HealthOnlyCarrierId.HasValue)
                        prevXml.ApparelXml = msg.ApparelXml;
                    pawn.health?.capacities?.Notify_CapacityLevelsDirty();
                    if (ModsConfig.BiotechActive)
                        pawn.mechanitor?.Notify_ApparelChanged();
                    graphicsDirty = true;
                    abilitiesDirty = true;
                }
            }

            _lastPawnInspectXml[msg.PawnId] = prevXml;

            _lastPawnExtraInspectHash.TryGetValue(msg.PawnId, out var prevExtra);
            ulong nextAbilitiesHash = prevExtra.AbilitiesHash;
            ulong nextEntropyHash = prevExtra.EntropyHash;
            ulong nextSkillsHash = prevExtra.SkillsHash;
            ulong nextMemoriesHash = prevExtra.MemoriesHash;

            if (!string.IsNullOrEmpty(msg.AbilitiesXml) && pawn.abilities != null)
            {
                ulong h = SyncPerfTuning.ComputeFnv1a64(msg.AbilitiesXml);
                if (h != prevExtra.AbilitiesHash)
                {
                    if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.abilities, msg.AbilitiesXml, map))
                    {
                        nextAbilitiesHash = h;
                        abilitiesDirty = true;
                    }
                }
            }

            if (abilitiesDirty)
                pawn.abilities?.Notify_TemporaryAbilitiesChanged();

            if (!string.IsNullOrEmpty(msg.PsychicEntropyXml) && pawn.psychicEntropy != null)
            {
                ulong h = SyncPerfTuning.ComputeFnv1a64(msg.PsychicEntropyXml);
                if (h != prevExtra.EntropyHash)
                {
                    if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.psychicEntropy, msg.PsychicEntropyXml, map))
                        nextEntropyHash = h;
                }
            }

            if (!string.IsNullOrEmpty(msg.SkillsXml) && pawn.skills != null)
            {
                ulong h = SyncPerfTuning.ComputeFnv1a64(msg.SkillsXml);
                if (h != prevExtra.SkillsHash)
                {
                    if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.skills, msg.SkillsXml, map))
                        nextSkillsHash = h;
                }
            }

            if (!string.IsNullOrEmpty(msg.MemoriesXml) && pawn.needs?.mood?.thoughts?.memories is { } memories)
            {
                ulong h = SyncPerfTuning.ComputeFnv1a64(msg.MemoriesXml);
                if (h != prevExtra.MemoriesHash)
                {
                    if (ThingScribeSerializer.TryRefreshExposableInPlace(memories, msg.MemoriesXml, map))
                        nextMemoriesHash = h;
                }
            }
            _lastPawnExtraInspectHash[msg.PawnId] = (nextAbilitiesHash, nextEntropyHash, nextSkillsHash, nextMemoriesHash);

            if (!string.IsNullOrEmpty(msg.ImmunityXml) && pawn.health?.immunity != null)
            {
                ulong immH = SyncPerfTuning.ComputeFnv1a64(msg.ImmunityXml);
                var immKey = (msg.HostEpoch, msg.PawnId);
                if (!_lastPawnImmunityHash.TryGetValue(immKey, out ulong prevImmH) || prevImmH != immH)
                {
                    if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.health.immunity, msg.ImmunityXml, map))
                    {
                        if (_lastPawnImmunityHash.Count > 4096)
                            _lastPawnImmunityHash.Clear();
                        _lastPawnImmunityHash[immKey] = immH;
                    }
                }
            }

            if (msg.CustomComps is { Count: > 0 } customComps)
            {
                for (int i = 0; i < customComps.Count; i++)
                {
                    var cc = customComps[i];
                    if (string.IsNullOrEmpty(cc.Xml)) continue;
                    ulong h = SyncPerfTuning.ComputeFnv1a64(cc.Xml);
                    var compKey = (msg.PawnId, cc.CompIndex);
                    if (_lastPawnCustomCompHash.TryGetValue(compKey, out ulong prevCompHash) && prevCompHash == h)
                        continue;

                    bool compOk = Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots
                        ? Commands.UniversalConfigDialogRelay.RefreshRemotePawnCustomCompWithWindowRebase(msg.MapId, pawn, cc.CompIndex, cc.CompTypeFullName, cc.Xml, map)
                        : ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawn, cc.CompIndex, cc.CompTypeFullName, cc.Xml, map);
                    if (compOk)
                    {
                        _lastPawnCustomCompHash[compKey] = h;
                        graphicsDirty = true;
                    }
                }
            }

            ClientVisualTicker.RefreshPawnRecentMemory(pawn);
            ThingScribeSerializer.RefreshSituationalThoughts(pawn);

            if (graphicsDirty)
            {
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }
        });
        return new ClientApplyResult(ClientApplyOutcome.Applied, msg.MapId, msg.PawnId);
    }
}
