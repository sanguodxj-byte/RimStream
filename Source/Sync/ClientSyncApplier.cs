using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace RimStream.Sync;

/// <summary>
/// Mirror Client applier for M3 generic incremental packets.
/// Applies Host-authoritative ticks, pawn poses, single-Thing Scribe spawns/despawns/refreshes,
/// grid deltas, designation deltas, and visual events onto the live native Mirror Game/Map.
/// </summary>
public sealed class ClientSyncApplier
{
    private static readonly FieldInfo? CurTimeSpeedField =
        typeof(TickManager).GetField("curTimeSpeed", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherMovingField =
        typeof(Pawn_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherDestinationField =
        typeof(Pawn_PathFollower).GetField("destination", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherPeModeField =
        typeof(Pawn_PathFollower).GetField("peMode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherCurPathJobIsStaleField =
        typeof(Pawn_PathFollower).GetField("curPathJobIsStale", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CachedMovePercentageField =
        typeof(Pawn_PathFollower).GetField("cachedMovePercentage", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CachedWillCollideField =
        typeof(Pawn_PathFollower).GetField("cachedWillCollideNextCell", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LastMovedTickField =
        typeof(Pawn_PathFollower).GetField("lastMovedTick", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? TweenerPosField =
        typeof(PawnTweener).GetField("tweenedPos", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DynamicDrawThingsField =
        typeof(DynamicDrawManager).GetField("drawThings", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? AreaDrawerField =
        typeof(Area).GetField("drawer", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchCurrentProjField =
        typeof(ResearchManager).GetField("currentProj", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ResearchProgressField =
        typeof(ResearchManager).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherMovingField =
        typeof(Caravan_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherDestTileField =
        typeof(Caravan_PathFollower).GetField("destTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherNextTileField =
        typeof(Caravan_PathFollower).GetField("nextTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostLeftField =
        typeof(Caravan_PathFollower).GetField("nextTileCostLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? CaravanPatherCostTotalField =
        typeof(Caravan_PathFollower).GetField("nextTileCostTotal", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? TransporterTraveledPctField =
        typeof(TravellingTransporters).GetField("traveledPct", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? WorldObjectTileField =
        typeof(WorldObject).GetField("tile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly Dictionary<Type, FieldInfo?> CustomWorldTraveledPctCache = new();
    private static readonly Dictionary<Type, PropertyInfo?> CustomPawnAnglePropCache = new();
    private static readonly ConcurrentDictionary<Type, Action<object>?> PreFinalizeInitInvokerCache = new();
    private static readonly Dictionary<string, Window> SyncedPassiveModHudWindows = new(StringComparer.Ordinal);
    private static readonly HashSet<string> FaultedPassiveModHudTypes = new(StringComparer.Ordinal);

    private readonly MirrorPawnInterpolator _poseInterpolator = new();
    private readonly Dictionary<int, Pawn> _pawnLookupScratch = new(32);
    private readonly Dictionary<int, string> _liveJobReports = new(16);
    private readonly Dictionary<int, (string HediffXml, string EquipXml, string ApparelXml)> _lastPawnInspectXml = new(16);
    private readonly Dictionary<int, (ulong AbilitiesHash, ulong EntropyHash)> _lastPawnExtraInspectHash = new(16);
    private readonly Dictionary<(int PawnId, int CompIndex), ulong> _lastPawnCustomCompHash = new(32);
    private readonly List<(double T, float X, float Z, bool Moving)> _motionTrace = new();
    private int _tracePawnId = -1;
    public int MotionTraceRollbacks { get; private set; }
    public int MotionTraceFrames { get; private set; }
    private long _lastInspectRequestMs;
    private int _lastRequestedThingId = -1;
    private readonly Dictionary<int, long> _inspectSuppressUntilMs = new();
    private readonly Dictionary<int, (ThingScribeMessage Msg, Thing? CapturedTarget, PawnInspectSyncMessage? Patient)> _deferredSuppressedRefreshes = new();
    private readonly List<int> _expiredDeferredRefreshIdsScratch = new();
    private bool _resourceCounterDirty;
    private long _lastResourceRefreshMs;
    private readonly Queue<string> _recentSpawns = new();
    private const int MaxRecentSpawnLogs = 16;

    public int SpawnsReceived { get; private set; }
    public int SpawnsDeserializeFailed { get; private set; }
    public int SpawnsApplied { get; private set; }
    public int SpawnsDropped { get; private set; }
    public int DespawnsApplied { get; private set; }
    public int PosesApplied { get; private set; }
    public int RefreshesDeferred { get; private set; }
    public int RefreshesDeferredApplied { get; private set; }
    public int RefreshesDeferredDiscarded { get; private set; }
    public int WorldObjectMoveDeltasApplied { get; private set; }
    public int ResearchDeltasApplied { get; private set; }
    public string RecentSpawnsSummary => _recentSpawns.Count == 0 ? "none" : string.Join("; ", _recentSpawns);

    public const long InspectRefreshIntervalMs = 120;
    public const long ResourceRefreshIntervalMs = 150;

    private readonly SubstateTransfer _substates = new();

    public void Reset()
    {
        _substates.Reset();
        _lastInspectRequestMs = 0;
        _lastRequestedThingId = -1;
        _inspectSuppressUntilMs.Clear();
        _deferredSuppressedRefreshes.Clear();
        _expiredDeferredRefreshIdsScratch.Clear();
        _resourceCounterDirty = false;
        _lastResourceRefreshMs = 0;
        _recentSpawns.Clear();
        _pawnLookupScratch.Clear();
        _liveJobReports.Clear();
        _lastPawnInspectXml.Clear();
        _lastPawnExtraInspectHash.Clear();
        _lastPawnCustomCompHash.Clear();
        _poseInterpolator.Clear();
        _motionTrace.Clear();
        _tracePawnId = -1;
        MotionTraceRollbacks = 0;
        MotionTraceFrames = 0;
        SpawnsReceived = 0;
        SpawnsDeserializeFailed = 0;
        SpawnsApplied = 0;
        SpawnsDropped = 0;
        DespawnsApplied = 0;
        PosesApplied = 0;
        RefreshesDeferred = 0;
        RefreshesDeferredApplied = 0;
        RefreshesDeferredDiscarded = 0;
        WorldObjectMoveDeltasApplied = 0;
        ResearchDeltasApplied = 0;
        ThingScribeSerializer.ClearRecentlyDespawnedPawns();
        ClearSyncedPassiveModHudWindows();
        FaultedPassiveModHudTypes.Clear();
    }

    public bool TryGetLiveJobReport(int pawnId, out string report)
    {
        return _liveJobReports.TryGetValue(pawnId, out report!) && !string.IsNullOrEmpty(report);
    }

    public void SuppressInspectRefresh(int thingId, long durationMs = 350)
    {
        if (thingId < 0 || durationMs <= 0) return;
        // A rejected edit may return the same authoritative health state as the last poll.
        if (_lastPawnInspectXml.TryGetValue(thingId, out var inspect))
            _lastPawnInspectXml[thingId] = (string.Empty, inspect.EquipXml, inspect.ApparelXml);
        long until = Environment.TickCount64 + durationMs;
        if (!_inspectSuppressUntilMs.TryGetValue(thingId, out long prev) || until > prev)
            _inspectSuppressUntilMs[thingId] = until;
    }

    public void ClearInspectSuppression(int thingId)
    {
        if (thingId < 0) return;
        _inspectSuppressUntilMs.Remove(thingId);
        if (_deferredSuppressedRefreshes.Remove(thingId, out var deferred))
            TryApplyDeferredRefresh(deferred.Msg, deferred.CapturedTarget, deferred.Patient);
    }

    private bool IsInspectSuppressed(int thingId, long nowMs)
    {
        if (!_inspectSuppressUntilMs.TryGetValue(thingId, out long until)) return false;
        if (nowMs < until) return true;
        _inspectSuppressUntilMs.Remove(thingId);
        return false;
    }

    public void FlushExpiredDeferredRefreshes(long nowMs)
    {
        if (_deferredSuppressedRefreshes.Count == 0) return;
        _expiredDeferredRefreshIdsScratch.Clear();
        foreach (int thingId in _deferredSuppressedRefreshes.Keys)
        {
            if (!IsInspectSuppressed(thingId, nowMs))
                _expiredDeferredRefreshIdsScratch.Add(thingId);
        }

        for (int i = 0; i < _expiredDeferredRefreshIdsScratch.Count; i++)
        {
            int thingId = _expiredDeferredRefreshIdsScratch[i];
            if (_deferredSuppressedRefreshes.Remove(thingId, out var deferred))
                TryApplyDeferredRefresh(deferred.Msg, deferred.CapturedTarget, deferred.Patient);
        }
    }

    public void TickInspectRefresh(long nowMs)
    {
        if (!RimStreamSession.IsMirrorClient || !RimStreamSession.IsClientAuthenticated) return;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || Current.ProgramState != ProgramState.Playing || Current.Game?.CurrentMap == null) return;

        FlushExpiredDeferredRefreshes(nowMs);

        var selected = Find.Selector?.SingleSelectedThing;
        if (selected == null || !selected.Spawned || selected.Map == null)
        {
            _lastRequestedThingId = -1;
            return;
        }
        if (IsInspectSuppressed(selected.thingIDNumber, nowMs)) return;

        long interval = selected is Pawn ? 250 : InspectRefreshIntervalMs;
        bool selectionChanged = selected.thingIDNumber != _lastRequestedThingId;
        if (!selectionChanged && nowMs - _lastInspectRequestMs < interval) return;

        _lastInspectRequestMs = nowMs;
        _lastRequestedThingId = selected.thingIDNumber;

        var req = new InspectRefreshRequestMessage(RimStreamSession.HostEpoch, selected.Map.uniqueID, selected.thingIDNumber);
        RimStreamSession.TrySendToHost(PacketType.InspectRefreshRequest, SyncWireCodec.EncodeInspectRefreshRequest(req), dropIfFull: true);
    }

    public void TickUiMaintenance(long nowMs)
    {
        if (Current.ProgramState == ProgramState.Playing && Current.Game != null)
            FlushExpiredDeferredRefreshes(nowMs);
        if (!_resourceCounterDirty || nowMs - _lastResourceRefreshMs < ResourceRefreshIntervalMs) return;
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing) return;
        _resourceCounterDirty = false;
        _lastResourceRefreshMs = nowMs;
        Current.Game?.CurrentMap?.resourceCounter?.UpdateResourceCounts();
    }

    public bool HandlePacket(long expectedEpoch, IncomingPacket packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            if (packet.Type == PacketType.ThingSpawnScribe)
            {
                SpawnsDropped++;
                RecordRecentSpawn($"drop:notReady(mirror={MirrorWorldBootstrap.IsCurrentGameMirror},state={Current.ProgramState})");
                Log.Warning($"[RimStream.Sync.Client] Dropped ThingSpawnScribe before apply: isMirror={MirrorWorldBootstrap.IsCurrentGameMirror} state={Current.ProgramState}");
            }
            return false;
        }

        switch (packet.Type)
        {
            case PacketType.TickSync:
                if (SyncWireCodec.TryDecodeTickSync(packet.Payload, out var tickMsg) && tickMsg.HostEpoch == expectedEpoch)
                {
                    ApplyTickSync(tickMsg);
                    return true;
                }
                return false;

            case PacketType.PawnPoseBatch:
                if (SyncWireCodec.TryDecodePawnPoseBatch(packet.Payload, out var poseMsg) && poseMsg != null && poseMsg.HostEpoch == expectedEpoch)
                {
                    ApplyPawnPoseBatch(poseMsg);
                    return true;
                }
                return false;

            case PacketType.ThingSpawnScribe:
                if (SyncWireCodec.TryDecodeThingScribe(packet.Payload, out var spawnMsg) && spawnMsg != null && spawnMsg.HostEpoch == expectedEpoch)
                {
                    ApplyThingSpawn(spawnMsg);
                    return true;
                }
                SpawnsDropped++;
                RecordRecentSpawn($"drop:decodeOrEpoch(len={packet.Payload.Length})");
                Log.Warning($"[RimStream.Sync.Client] Dropped ThingSpawnScribe: decode or epoch mismatch (len={packet.Payload.Length}, expectedEpoch={expectedEpoch})");
                return false;

            case PacketType.ThingDespawn:
                if (SyncWireCodec.TryDecodeThingDespawn(packet.Payload, out var despawnMsg) && despawnMsg.HostEpoch == expectedEpoch)
                {
                    ApplyThingDespawn(despawnMsg);
                    return true;
                }
                return false;

            case PacketType.ThingRefreshScribe:
                if (SyncWireCodec.TryDecodeThingScribe(packet.Payload, out var refreshMsg) && refreshMsg != null && refreshMsg.HostEpoch == expectedEpoch)
                {
                    ApplyThingRefresh(refreshMsg);
                    return true;
                }
                return false;

            case PacketType.GridDelta:
                if (SyncWireCodec.TryDecodeGridDeltaBatch(packet.Payload, out var gridMsg) && gridMsg != null && gridMsg.HostEpoch == expectedEpoch)
                {
                    ApplyGridDeltaBatch(gridMsg);
                    return true;
                }
                return false;

            case PacketType.DesignationDelta:
                if (SyncWireCodec.TryDecodeDesignationDeltaBatch(packet.Payload, out var desMsg) && desMsg != null && desMsg.HostEpoch == expectedEpoch)
                {
                    ApplyDesignationDeltaBatch(desMsg);
                    return true;
                }
                return false;

            case PacketType.VisualEventBatch:
                if (SyncWireCodec.TryDecodeVisualEventBatch(packet.Payload, out var visMsg) && visMsg != null && visMsg.HostEpoch == expectedEpoch)
                {
                    ApplyVisualEventBatch(visMsg);
                    return true;
                }
                return false;

            case PacketType.MapSubstateChunk:
                if (!_substates.Accept(packet.Payload, out var complete))
                {
                    _substates.Reset();
                    RimStreamSession.ClientConnection?.Reconnect();
                    return false;
                }
                if (complete == null) return true;
                if (!SyncWireCodec.TryDecodeMapSubstateScribe(complete, out var assembled) ||
                    assembled == null || assembled.HostEpoch != expectedEpoch)
                {
                    RimStreamSession.ClientConnection?.Reconnect();
                    return false;
                }
                ApplyMapSubstateScribe(assembled);
                return true;

            case PacketType.MapSubstateScribe:
                if (SyncWireCodec.TryDecodeMapSubstateScribe(packet.Payload, out var subMsg) && subMsg != null && subMsg.HostEpoch == expectedEpoch)
                {
                    ApplyMapSubstateScribe(subMsg);
                    return true;
                }
                return false;

            case PacketType.PawnInspectSync:
                if (SyncWireCodec.TryDecodePawnInspectSync(packet.Payload, out var pawnInspectMsg) && pawnInspectMsg != null && pawnInspectMsg.HostEpoch == expectedEpoch)
                {
                    ApplyPawnInspectSync(pawnInspectMsg);
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static void ApplyTickSync(TickSyncMessage msg)
    {
        var tm = Current.Game?.tickManager;
        if (tm == null) return;
        tm.DebugSetTicksGame(msg.TicksGame);
        CurTimeSpeedField?.SetValue(tm, (TimeSpeed)msg.TimeSpeed);
        Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, msg.TicksGame.TicksToSeconds());
    }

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
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            for (int i = 0; i < msg.Poses.Count; i++)
            {
                var entry = msg.Poses[i];
                if (!lookup.TryGetValue(entry.ThingId, out var pawn) || !pawn.Spawned) continue;

                if (!_poseInterpolator.PushSample(entry.ThingId, msg.HostTick, nowSec, entry.DrawX, entry.DrawZ, out bool snapped))
                    continue;

                var cell = new IntVec3(entry.CellX, 0, entry.CellZ);
                if (cell.InBounds(map) && pawn.Position != cell)
                {
                    pawn.Position = cell;
                }

                var rot = new Rot4(entry.Rot4);
                if (pawn.Rotation != rot)
                {
                    pawn.Rotation = rot;
                }
                TryApplyCustomPawnAngle(pawn, entry.HeadingDeg);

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
                        pawn.pather.nextCellCostTotal = 1f;
                        pawn.pather.nextCellCostLeft = 1f - clampedProgress;
                        CachedMovePercentageField?.SetValue(pawn.pather, clampedProgress);
                        CachedWillCollideField?.SetValue(pawn.pather, false);
                        LastMovedTickField?.SetValue(pawn.pather, curTick);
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
            }
        });
    }

    private void ApplyThingSpawn(ThingScribeMessage msg)
    {
        SpawnsReceived++;
        Map? map = FindMapById(msg.MapId);
        if (map == null)
        {
            SpawnsDropped++;
            RecordRecentSpawn($"noMap:#{msg.ThingId}@({msg.PosX},{msg.PosZ})map={msg.MapId}");
            Log.Warning($"[RimStream.Sync.Client] ApplyThingSpawn map not found: mapId={msg.MapId} thingId={msg.ThingId}");
            return;
        }

        var pos = new IntVec3(msg.PosX, 0, msg.PosZ);
        if (!pos.InBounds(map))
        {
            SpawnsDropped++;
            RecordRecentSpawn($"oob:#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
            Log.Warning($"[RimStream.Sync.Client] ApplyThingSpawn out of bounds: ({msg.PosX},{msg.PosZ}) thingId={msg.ThingId}");
            return;
        }

        Thing? existing = FindThingById(map, msg.ThingId);
        if (_deferredSuppressedRefreshes.Remove(msg.ThingId))
            RefreshesDeferredDiscarded++;
        if (existing?.def?.saveCompressible == true)
        {
            // Full snapshot records are already indexed. A duplicate spawn may refresh
            // the same object, but must never renumber or replace a different resident.
            if (existing.Position != pos)
            {
                RimStreamSession.ClientConnection?.Reconnect();
                return;
            }
            ApplyThingRefreshImmediate(msg, map, existing);
            return;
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
                Log.Message($"[RimStream.Sync.Client] ThingSpawn kept existing pawn def={defName} id={msg.ThingId} pos=({existingPawn.Position.x},{existingPawn.Position.z})");
            });
            return;
        }

        if (!ThingScribeSerializer.TryDeserializeThing(msg.XmlPayload, map, out var thing) || thing == null)
        {
            SpawnsDeserializeFailed++;
            RecordRecentSpawn($"deserFail:#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
            Log.Warning($"[RimStream.Sync] ApplyThingSpawn deserialize failed for thingId={msg.ThingId} at ({msg.PosX},{msg.PosZ})");
            return;
        }

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            try
            {
                string replaceNote = string.Empty;
                if (existing != null)
                {
                    if (existing.def != thing.def)
                    {
                        // Never renumber a live hash key or delete an unrelated entity.
                        Log.Warning($"[RimStream.Sync] Conflicting ThingID {msg.ThingId} on map {msg.MapId}, reloading mirror.");
                        RimStreamSession.ClientConnection?.Reconnect();
                        return;
                    }
                    replaceNote = $" replaced={existing.def?.defName ?? "?"}({existing.GetType().Name})@({existing.Position.x},{existing.Position.z})";
                    if (existing.Spawned)
                        existing.DeSpawn(DestroyMode.Vanish);
                }

                if (thing is Pawn preSpawnPawn)
                {
                    ThingScribeSerializer.ForgetRecentlyDespawnedPawn(preSpawnPawn.GetUniqueLoadID());
                    TolerantMirrorScribePatches.SanitizePawn(preSpawnPawn);
                    EnsurePlayerPawnWorkSettingsInitialized(preSpawnPawn);
                }

                var spawned = GenSpawn.Spawn(thing, pos, map, new Rot4(msg.Rot4), WipeMode.Vanish, respawningAfterLoad: true);
                if (spawned != null)
                {
                    SpawnsApplied++;
                    if (spawned.def?.CountAsResource == true) _resourceCounterDirty = true;
                    if (spawned is Pawn spawnedPawn)
                    {
                        InitializeRuntimeSpawnedPawnOnMainThread(spawnedPawn, map);
                        Find.ColonistBar?.MarkColonistsDirty();
                    }
                    else
                    {
                        InitializeRuntimeSpawnedNonPawnThingOnMainThread(spawned, map);
                    }
                    string defName = spawned.def?.defName ?? "?";
                    RecordRecentSpawn($"spawn:{defName}#{spawned.thingIDNumber}x{spawned.stackCount}@({spawned.Position.x},{spawned.Position.z})");
                    Log.Message($"[RimStream.Sync.Client] ThingSpawn applied def={defName}({spawned.GetType().Name}) id={spawned.thingIDNumber} stack={spawned.stackCount} msgPos=({msg.PosX},{msg.PosZ}) actualPos=({spawned.Position.x},{spawned.Position.z}){replaceNote}");
                }
                else
                {
                    SpawnsDeserializeFailed++;
                    RecordRecentSpawn($"spawnNull:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                    Log.Warning($"[RimStream.Sync.Client] ApplyThingSpawn GenSpawn.Spawn returned null for def={thing.def?.defName ?? "?"} id={msg.ThingId} at ({msg.PosX},{msg.PosZ}){replaceNote}");
                }
            }
            catch (Exception ex)
            {
                SpawnsDeserializeFailed++;
                RecordRecentSpawn($"spawnEx:{thing.def?.defName ?? "?"}#{msg.ThingId}@({msg.PosX},{msg.PosZ})");
                Log.Warning($"[RimStream.Sync] ApplyThingSpawn GenSpawn.Spawn failed for thingId={msg.ThingId}: {ex.Message}");
            }
        });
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
            catch
            {
                spawnedPawn.pather.nextCell = spawnedPawn.Position;
            }
        }

        try { spawnedPawn.rotationTracker?.Notify_Spawned(); } catch { }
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
            catch { }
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
                try { map.dynamicDrawManager.RegisterDrawable(spawnedPawn); } catch { }
            }

            try
            {
                if ((spawnedPawn.Faction == Faction.OfPlayer || spawnedPawn.IsPlayerControlled) &&
                    spawnedPawn.Position.InBounds(map) &&
                    spawnedPawn.Position.Fogged(map))
                {
                    FloodFillerFog.FloodUnfog(spawnedPawn.Position, map);
                }
            }
            catch { }
        }

        try
        {
            if (spawnedPawn.ageTracker != null && spawnedPawn.def?.race?.lifeStageAges is { Count: > 0 })
                _ = spawnedPawn.ageTracker.CurLifeStageIndex;
        }
        catch { }

        if (spawnedPawn.def?.race != null)
        {
            try
            {
                var renderer = spawnedPawn.Drawer?.renderer;
                if (renderer?.renderTree != null)
                {
                    renderer.renderTree.SetDirty();
                    if (spawnedPawn.Spawned)
                        renderer.EnsureGraphicsInitialized();
                }
            }
            catch { }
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
            try { map.dynamicDrawManager.RegisterDrawable(spawned); } catch { }
        }

        try
        {
            TryGetPreFinalizeInitInvoker(spawned.GetType())?.Invoke(spawned);
        }
        catch { }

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
                catch { }
            }
        }

        try
        {
            spawned.PostMapInit();
        }
        catch { }

        if (map?.mapDrawer != null && spawned.Spawned && spawned.Position.InBounds(map))
        {
            try
            {
                map.mapDrawer.MapMeshDirty(spawned.Position, MapMeshFlagDefOf.Things);
            }
            catch { }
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

    private void RecordRecentSpawn(string entry)
    {
        if (_recentSpawns.Count >= MaxRecentSpawnLogs)
            _recentSpawns.Dequeue();
        _recentSpawns.Enqueue(entry);
    }

    private void ApplyThingDespawn(ThingDespawnMessage msg)
    {
        _lastPawnInspectXml.Remove(msg.ThingId);
        _lastPawnExtraInspectHash.Remove(msg.ThingId);
        _poseInterpolator.Remove(msg.ThingId);
        _inspectSuppressUntilMs.Remove(msg.ThingId);
        if (_deferredSuppressedRefreshes.Remove(msg.ThingId))
            RefreshesDeferredDiscarded++;
        Map? map = FindMapById(msg.MapId);
        if (map == null) return;

        Thing? existing = FindThingById(map, msg.ThingId);
        if (existing == null || !existing.Spawned) return;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            bool wasResource = existing.def?.CountAsResource == true;
            if (existing is Pawn despawnedPawn)
            {
                ThingScribeSerializer.RememberRecentlyDespawnedPawn(despawnedPawn);
            }
            bool wasPawn = existing is Pawn;
            existing.DeSpawn((DestroyMode)msg.DestroyMode);
            DespawnsApplied++;
            if (wasResource) _resourceCounterDirty = true;
            if (wasPawn) Find.ColonistBar?.MarkColonistsDirty();
        });
    }

    private void ApplyThingRefresh(ThingScribeMessage msg)
    {
        long nowMs = Environment.TickCount64;
        if (IsInspectSuppressed(msg.ThingId, nowMs))
        {
            Map? deferredMap = FindMapById(msg.MapId);
            Thing? capturedTarget = deferredMap != null ? FindThingById(deferredMap, msg.ThingId) : null;
            _deferredSuppressedRefreshes[msg.ThingId] = (msg, capturedTarget, null);
            RefreshesDeferred++;
            return;
        }

        _deferredSuppressedRefreshes.Remove(msg.ThingId);
        Map? map = FindMapById(msg.MapId);
        if (map == null) return;

        Thing? existing = FindThingById(map, msg.ThingId);
        if (existing == null)
        {
            ApplyThingSpawn(msg);
            return;
        }

        ApplyThingRefreshImmediate(msg, map, existing);
    }

    private void TryApplyDeferredRefresh(ThingScribeMessage msg, Thing? capturedTarget, PawnInspectSyncMessage? patient)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            RefreshesDeferredDiscarded++;
            return;
        }

        Map? map = FindMapById(msg.MapId);
        Thing? current = map != null ? FindThingById(map, msg.ThingId) : null;
        if (current == null || !current.Spawned || (capturedTarget != null && !ReferenceEquals(current, capturedTarget)))
        {
            RefreshesDeferredDiscarded++;
            return;
        }

        ApplyThingRefreshImmediate(msg, map!, current);
        if (patient != null) ApplyPawnInspectSync(patient);
        RefreshesDeferredApplied++;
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
                if (def != null && id != null) return def == existing.def.defName && id == existing.ThingID;
            }
        }
        catch (System.Xml.XmlException) { }
        return false;
    }

    private void ApplyThingRefreshImmediate(ThingScribeMessage msg, Map map, Thing existing)
    {
        if (existing.def?.saveCompressible == true && !HasMatchingIdentity(existing, msg.XmlPayload))
        {
            RimStreamSession.ClientConnection?.Reconnect();
            return;
        }
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (existing is Pawn existingPawn)
            {
                ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(existingPawn, msg.XmlPayload, map);
                return;
            }

            if (ThingScribeSerializer.TryRefreshThingInPlace(existing, msg.XmlPayload, map) &&
                existing.def?.CountAsResource == true)
            {
                _resourceCounterDirty = true;
            }
        });
    }

    private static void ApplyGridDeltaBatch(GridDeltaBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null) return;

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
                            map.terrainGrid?.SetTerrain(cell, tDef);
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
                }
            }

            if (foundationChanged)
            {
                map.substructureGrid?.MarkDirty();
                ThingScribeSerializer.RefreshMapGravshipFacilities(map);
            }
        });
    }

    private static readonly Dictionary<int, Thing> DesignationThingIndexScratch = new(64);
    private const int BatchThingIndexThreshold = 4;

    private static void ApplyDesignationDeltaBatch(DesignationDeltaBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map?.designationManager == null) return;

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
                        if (t == null) continue;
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
    }

    private static void ApplyVisualEventBatch(VisualEventBatchMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null) return;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            for (int i = 0; i < msg.Events.Count; i++)
            {
                var e = msg.Events[i];
                switch (e.Kind)
                {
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
                            soundDef.PlayOneShot(cell.InBounds(map) ? SoundInfo.InMap(new TargetInfo(cell, map)) : SoundInfo.OnCamera());
                        }
                        break;

                    case VisualEventKind.Message:
                        Messages.Message(e.DefOrText, MessageTypeDefOf.NeutralEvent, historical: false);
                        break;

                    case VisualEventKind.Letter:
                        Find.LetterStack?.ReceiveLetter("RimStream", e.DefOrText, LetterDefOf.NeutralEvent);
                        break;

                    case VisualEventKind.Explosion:
                    {
                        var cell = new IntVec3((int)e.PosX, 0, (int)e.PosZ);
                        float radius = e.Scale > 0f ? e.Scale : 2f;
                        var damDef = string.IsNullOrEmpty(e.DefOrText) ? null : DefDatabase<DamageDef>.GetNamedSilentFail(e.DefOrText);
                        var expSound = damDef?.soundExplosion ?? DefDatabase<SoundDef>.GetNamedSilentFail("Explosion_Bomb");
                        if (expSound != null)
                        {
                            expSound.PlayOneShot(cell.InBounds(map) ? SoundInfo.InMap(new TargetInfo(cell, map)) : SoundInfo.OnCamera());
                        }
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
                        if (!SyncWireCodec.TryUnpackProjectileLaunch(e.DefOrText, out string projDefName, out float destX, out float destZ))
                            break;
                        var projDef = DefDatabase<ThingDef>.GetNamedSilentFail(projDefName);
                        if (projDef?.projectile == null)
                            break;
                        var startCell = new IntVec3(
                            Math.Clamp(Mathf.FloorToInt(e.PosX), 0, map.Size.x - 1),
                            0,
                            Math.Clamp(Mathf.FloorToInt(e.PosZ), 0, map.Size.z - 1));
                        Thing? made;
                        try
                        {
                            made = ThingMaker.MakeThing(projDef);
                        }
                        catch
                        {
                            break;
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

                            GenSpawn.Spawn(proj, startCell, map);
                            if (!ClientVisualTicker.IsRenderSafeProjectile(proj))
                            {
                                try
                                {
                                    if (!proj.Destroyed && proj.Spawned)
                                        proj.Destroy(DestroyMode.Vanish);
                                }
                                catch
                                {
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
                                PatherCurPathJobIsStaleField?.SetValue(pawn.pather, false);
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
                                    catch
                                    {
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
            try { pather.curPath.ReleaseToPool(); } catch { }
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

    private void ApplyMapSubstateScribe(MapSubstateScribeMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            switch (msg.Kind)
            {
                case MapSubstateKind.Zones:
                    if (map?.zoneManager != null)
                    {
                        ThingScribeSerializer.TryRefreshZoneManagerInPlace(map.zoneManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.Areas:
                    if (map?.areaManager != null &&
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.areaManager, msg.XmlPayload, map))
                    {
                        var areas = map.areaManager.AllAreas;
                        for (int i = 0; i < areas.Count; i++)
                        {
                            (AreaDrawerField?.GetValue(areas[i]) as CellBoolDrawer)?.SetDirty();
                        }
                    }
                    break;

                case MapSubstateKind.Research:
                    if (Find.ResearchManager != null)
                    {
                        if (msg.XmlPayload.StartsWith(HostSyncPublisher.ResearchDeltaPrefix, StringComparison.Ordinal))
                        {
                            if (TryApplyResearchDeltaPayload(Find.ResearchManager, msg.XmlPayload))
                                ResearchDeltasApplied++;
                        }
                        else
                        {
                            ThingScribeSerializer.TryRefreshExposableInPlace(Find.ResearchManager, msg.XmlPayload, map);
                        }
                    }
                    break;

                case MapSubstateKind.Weather:
                    if (map?.weatherManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.weatherManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.GameConditions:
                    if (map?.gameConditionManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.gameConditionManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.WorldConditions:
                    if (Find.World?.gameConditionManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.World.gameConditionManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.Quests:
                    WorldEventSync.ApplyQuestManagerOnClient(msg.XmlPayload, bundled: true);
                    break;

                case MapSubstateKind.WorldPawns:
                    if (Find.WorldPawns != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.WorldPawns, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.WorldObjects:
                    if (Find.WorldObjects != null)
                    {
                        if (msg.XmlPayload.StartsWith(HostSyncPublisher.WorldObjectMovePrefix, StringComparison.Ordinal))
                        {
                            if (TryApplyWorldObjectMovePayload(Find.WorldObjects, msg.XmlPayload))
                                WorldObjectMoveDeltasApplied++;
                        }
                        else
                        {
                            ThingScribeSerializer.TryRefreshWorldObjectsInPlace(Find.WorldObjects, msg.XmlPayload, map);
                        }
                    }
                    break;

                case MapSubstateKind.ModComponents:
                    ApplyModComponentsBundle(msg.XmlPayload, map);
                    break;

                case MapSubstateKind.Lords:
                    if (map?.lordManager != null)
                    {
                        ThingScribeSerializer.TryRefreshLordManagerInPlace(map.lordManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.PassingShips:
                    if (map?.passingShipManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(map.passingShipManager, msg.XmlPayload, map);
                    }
                    break;

                case MapSubstateKind.Ideos:
                    if (Find.IdeoManager != null)
                    {
                        ThingScribeSerializer.TryRefreshExposableInPlace(Find.IdeoManager, msg.XmlPayload, map);
                    }
                    break;
            }
        });
    }

    /// <summary>
    /// PERF-05: Applies an incremental RESDELTA payload directly to ResearchManager without full Scribe.
    /// </summary>
    internal static bool TryApplyResearchDeltaPayload(ResearchManager? rm, string payload)
    {
        if (rm == null || string.IsNullOrEmpty(payload) ||
            !payload.StartsWith(HostSyncPublisher.ResearchDeltaPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string body = payload.Substring(HostSyncPublisher.ResearchDeltaPrefix.Length);
        string[] lines = body.Split('\n');
        string curDefName = lines.Length > 0 ? lines[0].Trim() : string.Empty;

        if (ResearchCurrentProjField != null)
        {
            ResearchProjectDef? curProj = string.IsNullOrEmpty(curDefName)
                ? null
                : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(curDefName);
            ResearchCurrentProjField.SetValue(rm, curProj);
        }

        if (lines.Length > 1 && ResearchProgressField?.GetValue(rm) is Dictionary<ResearchProjectDef, float> prog)
        {
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || eq >= line.Length - 1) continue;
                string defName = line.Substring(0, eq);
                if (!int.TryParse(line.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits))
                    continue;
                var proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defName);
                if (proj != null)
                    prog[proj] = BitConverter.Int32BitsToSingle(bits);
            }
        }

        return true;
    }

    private static PlanetTile BuildPlanetTile(int tileId, int layerId)
    {
        return tileId < 0 ? PlanetTile.Invalid : new PlanetTile(tileId, layerId);
    }

    /// <summary>
    /// PERF-01: Applies a compact WORLDMOVE payload directly to existing WorldObjects in place
    /// without replacing WorldObjectsHolder or invalidating the live cross-reference cache.
    /// </summary>
    internal static bool TryApplyWorldObjectMovePayload(WorldObjectsHolder? holder, string payload)
    {
        var all = holder?.AllWorldObjects;
        if (all == null || string.IsNullOrEmpty(payload) ||
            !payload.StartsWith(HostSyncPublisher.WorldObjectMovePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string body = payload.Substring(HostSyncPublisher.WorldObjectMovePrefix.Length);
        string[] lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return false;

        int applied = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string[] parts = lines[i].Split('|');
            if (parts.Length < 11) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) continue;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tileId)) continue;
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int layerId)) continue;
            bool moving = parts[3] == "1";
            if (parts[3] is not ("0" or "1") || (parts.Length > 11 && parts[11] is not ("0" or "1"))) continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int destTileId)) continue;
            if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int destLayerId)) continue;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nextTileId)) continue;
            if (!int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nextLayerId)) continue;
            if (!int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out int costLeftBits)) continue;
            if (!int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out int costTotalBits)) continue;
            if (!int.TryParse(parts[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out int traveledPctBits)) continue;

            WorldObject? target = null;
            for (int j = 0; j < all.Count; j++)
            {
                if (all[j] != null && all[j].ID == id)
                {
                    target = all[j];
                    break;
                }
            }
            if (target == null)
                continue;

            var newTile = BuildPlanetTile(tileId, layerId);
            if (target.Tile != newTile)
            {
                if (Find.World?.worldObjects != null)
                    target.Tile = newTile;
                else
                    WorldObjectTileField?.SetValue(target, newTile);
            }

            if (target is Caravan caravan && caravan.pather != null)
            {
                CaravanPatherMovingField?.SetValue(caravan.pather, moving);
                // Legacy movement rows omit pause. Preserve it until a stop or a fresh authoritative value.
                if (!moving || parts.Length > 11)
                {
                    bool paused = moving && parts[11] == "1";
                    if (HostSyncPublisher.CaravanPatherPausedField?.GetValue(caravan.pather) is bool old && old != paused)
                    {
                        HostSyncPublisher.CaravanPatherPausedField.SetValue(caravan.pather, paused);
                        caravan.Notify_DestinationOrPauseStatusChanged();
                    }
                }
                CaravanPatherDestTileField?.SetValue(caravan.pather, BuildPlanetTile(destTileId, destLayerId));
                CaravanPatherNextTileField?.SetValue(caravan.pather, BuildPlanetTile(nextTileId, nextLayerId));
                CaravanPatherCostLeftField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(costLeftBits));
                CaravanPatherCostTotalField?.SetValue(caravan.pather, BitConverter.Int32BitsToSingle(costTotalBits));
            }
            else
            {
                float traveledPct = BitConverter.Int32BitsToSingle(traveledPctBits);
                if (!float.IsNaN(traveledPct))
                {
                    if (target is TravellingTransporters)
                    {
                        TransporterTraveledPctField?.SetValue(target, traveledPct);
                    }
                    else
                    {
                        var type = target.GetType();
                        if (!CustomWorldTraveledPctCache.TryGetValue(type, out var field))
                        {
                            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                            for (Type? cur = type; cur != null && cur != typeof(WorldObject) && cur != typeof(object); cur = cur.BaseType)
                            {
                                var f = cur.GetField("traveledPct", Flags | BindingFlags.DeclaredOnly);
                                if (f != null && f.FieldType == typeof(float))
                                {
                                    field = f;
                                    break;
                                }
                            }
                            CustomWorldTraveledPctCache[type] = field;
                        }
                        field?.SetValue(target, traveledPct);
                    }
                }
            }

            applied++;
        }

        return applied > 0;
    }

    internal static bool TryResolveIncomingModComponentXml(
        IExposable comp,
        string incomingXml,
        out string resolvedXml)
    {
        if (string.IsNullOrEmpty(incomingXml))
        {
            resolvedXml = string.Empty;
            return false;
        }

        if (incomingXml.StartsWith(HostSyncPublisher.ModComponentDiffPrefix, StringComparison.Ordinal))
        {
            string diffXml = incomingXml.Substring(HostSyncPublisher.ModComponentDiffPrefix.Length);
            if (!ThingScribeSerializer.TrySerializeExposable(comp, out string liveXml))
            {
                resolvedXml = string.Empty;
                return false;
            }
            return ThingScribeSerializer.TryMergeExposableTopLevelDiff(liveXml, diffXml, out resolvedXml);
        }

        resolvedXml = incomingXml;
        return true;
    }

    private static void ApplyComponentRecord(ModComponentStateEntry entry, IExposable component, Map? map)
    {
        // Skip identical full records without running load hooks. Open windows
        // still need the authoritative baseline, even when it matches a local edit.
        if (!Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots &&
            entry.Xml.Length <= ModComponentBaselines.MaxRefreshBytes &&
            !entry.Xml.StartsWith(HostSyncPublisher.ModComponentDiffPrefix, StringComparison.Ordinal) &&
            ThingScribeSerializer.TrySerializeExposable(component, out var live) &&
            string.Equals(live, entry.Xml, StringComparison.Ordinal))
            return;

        if (TryResolveIncomingModComponentXml(component, entry.Xml, out string resolved))
            Commands.UniversalConfigDialogRelay.RefreshRemoteGlobalComponentWithWindowRebase(
                entry.Scope, entry.Scope == 2 ? map?.uniqueID ?? -1 : -1, entry.TypeFullName, component, resolved, map);
    }

    private static void ApplyModComponentsBundle(string payload, Map? targetMap)
    {
        if (!SyncWireCodec.TryUnpackModComponentsXml(payload, out var entries))
            return;

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            switch (e.Scope)
            {
                case 0:
                {
                    var gameComps = Current.Game?.components;
                    if (gameComps == null) break;
                    for (int j = 0; j < gameComps.Count; j++)
                    {
                        var gc = gameComps[j];
                        if (gc != null &&
                            ThingScribeSerializer.IsNonCoreModType(gc.GetType()) &&
                            string.Equals(gc.GetType().FullName, e.TypeFullName, StringComparison.Ordinal))
                        {
                            ApplyComponentRecord(e, gc, targetMap);
                            break;
                        }
                    }
                    break;
                }

                case 1:
                {
                    var worldComps = Current.Game?.World?.components;
                    if (worldComps == null) break;
                    for (int j = 0; j < worldComps.Count; j++)
                    {
                        var wc = worldComps[j];
                        if (wc != null &&
                            ThingScribeSerializer.IsNonCoreModType(wc.GetType()) &&
                            string.Equals(wc.GetType().FullName, e.TypeFullName, StringComparison.Ordinal))
                        {
                            ApplyComponentRecord(e, wc, targetMap);
                            break;
                        }
                    }
                    break;
                }

                case 2:
                {
                    var mapComps = targetMap?.components;
                    if (mapComps == null) break;
                    for (int j = 0; j < mapComps.Count; j++)
                    {
                        var mc = mapComps[j];
                        if (mc != null &&
                            ThingScribeSerializer.IsNonCoreModType(mc.GetType()) &&
                            string.Equals(mc.GetType().FullName, e.TypeFullName, StringComparison.Ordinal))
                        {
                            ApplyComponentRecord(e, mc, targetMap);
                            break;
                        }
                    }
                    break;
                }

                case HostSyncPublisher.PassiveModHudScope:
                {
                    if (string.Equals(e.TypeFullName, HostSyncPublisher.PassiveModHudEntryKey, StringComparison.Ordinal))
                    {
                        ReconcilePassiveModHudWindows(e.Xml);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// PLAY-11: Reconciles passive non-core Mod <see cref="WindowLayer.GameUI"/> HUD windows on the Mirror Client
    /// (such as <c>SuperSword.BloodmoonClockHUD</c>) whose Host counterparts are mounted from blocked Tick loops.
    /// </summary>
    internal static void ReconcilePassiveModHudWindows(string? payload)
    {
        var windowStack = Find.WindowStack;
        if (windowStack == null) return;

        var desired = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(payload))
        {
            string[] lines = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(lines[i], "<none/>", StringComparison.Ordinal))
                    desired.Add(lines[i]);
            }
        }

        if (SyncedPassiveModHudWindows.Count > 0)
        {
            List<string>? toRemove = null;
            foreach (var kv in SyncedPassiveModHudWindows)
            {
                if (!desired.Contains(kv.Key))
                {
                    toRemove ??= new List<string>(2);
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    string key = toRemove[i];
                    if (SyncedPassiveModHudWindows.TryGetValue(key, out var oldWin))
                    {
                        SyncedPassiveModHudWindows.Remove(key);
                        if (oldWin != null && windowStack.IsOpen(oldWin))
                        {
                            MirrorSyncRuntime.RunAsRemoteApply(() => windowStack.TryRemove(oldWin, doCloseSound: false));
                        }
                    }
                }
            }
        }

        foreach (string typeFullName in desired)
        {
            if (FaultedPassiveModHudTypes.Contains(typeFullName))
                continue;

            var hudType = ThingScribeSerializer.ResolveTypeInLoadedAssemblies(typeFullName);
            if (hudType == null || hudType.IsAbstract || !typeof(Window).IsAssignableFrom(hudType) ||
                !ThingScribeSerializer.IsNonCoreModType(hudType))
            {
                continue;
            }

            bool alreadyOpen = false;
            var openWins = windowStack.Windows;
            if (openWins != null)
            {
                for (int i = 0; i < openWins.Count; i++)
                {
                    if (openWins[i]?.GetType() == hudType)
                    {
                        alreadyOpen = true;
                        SyncedPassiveModHudWindows[typeFullName] = openWins[i];
                        break;
                    }
                }
            }
            if (alreadyOpen) continue;

            try
            {
                MirrorClientPatches.RunWithinMirrorModComponentScope(() =>
                {
                    if (Activator.CreateInstance(hudType, nonPublic: true) is Window created &&
                        HostSyncPublisher.IsPassiveModHudWindow(created))
                    {
                        MirrorSyncRuntime.RunAsRemoteApply(() => windowStack.Add(created));
                        SyncedPassiveModHudWindows[typeFullName] = created;
                    }
                });
            }
            catch (Exception ex)
            {
                FaultedPassiveModHudTypes.Add(typeFullName);
                Log.Warning($"[RimStream.Sync.Client] Disabled passive Mod HUD mirror for '{typeFullName}' after instantiation fault: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void ClearSyncedPassiveModHudWindows()
    {
        if (SyncedPassiveModHudWindows.Count == 0) return;
        var windowStack = Find.WindowStack;
        if (windowStack != null)
        {
            foreach (var kv in SyncedPassiveModHudWindows)
            {
                if (kv.Value != null && windowStack.IsOpen(kv.Value))
                {
                    try { windowStack.TryRemove(kv.Value, doCloseSound: false); } catch { }
                }
            }
        }
        SyncedPassiveModHudWindows.Clear();
    }

    private static void TryApplyCustomPawnAngle(Pawn pawn, float headingDeg)
    {
        var type = pawn.GetType();
        if (type == typeof(Pawn) || float.IsNaN(headingDeg) || float.IsInfinity(headingDeg))
            return;

        if (!CustomPawnAnglePropCache.TryGetValue(type, out var prop))
        {
            var candidate = type.GetProperty("Angle", BindingFlags.Instance | BindingFlags.Public);
            prop = candidate != null && candidate.PropertyType == typeof(float) && candidate.CanRead && candidate.CanWrite
                ? candidate
                : null;
            CustomPawnAnglePropCache[type] = prop;
        }
        if (prop == null) return;

        try
        {
            if (prop.GetValue(pawn) is float cur && Math.Abs(cur - headingDeg) > 0.01f)
                prop.SetValue(pawn, headingDeg);
        }
        catch { }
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

    private void ApplyPawnInspectSync(PawnInspectSyncMessage msg)
    {
        Map? map = FindMapById(msg.MapId);
        if (map == null) return;
        Pawn pawn;
        if (msg.HealthOnlyCarrierId is int carrier)
        {
            if (carrier >= 0 && _deferredSuppressedRefreshes.TryGetValue(carrier, out var deferred)
                && deferred.Msg.MapId == msg.MapId)
            {
                _deferredSuppressedRefreshes[carrier] = (deferred.Msg, deferred.CapturedTarget, msg);
                return;
            }
            if (ResolvePatient(map, msg.PawnId, carrier) is not { } patient) return;
            pawn = patient;
        }
        else
        {
            if (FindThingById(map, msg.PawnId) is not Pawn spawned || !spawned.Spawned) return;
            pawn = spawned;
            if (!string.IsNullOrEmpty(msg.JobReport))
                _liveJobReports[msg.PawnId] = msg.JobReport;
            else
                _liveJobReports.Remove(msg.PawnId);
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
                if (ThingScribeSerializer.TryRefreshExposableInPlace(pawn.health.hediffSet, msg.HediffSetXml, map))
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
                    graphicsDirty = true;
                    abilitiesDirty = true;
                }
            }

            _lastPawnInspectXml[msg.PawnId] = msg.HealthOnlyCarrierId.HasValue
                ? prevXml : (prevXml.HediffXml, msg.EquipmentXml, msg.ApparelXml);

            _lastPawnExtraInspectHash.TryGetValue(msg.PawnId, out var prevExtra);
            ulong nextAbilitiesHash = prevExtra.AbilitiesHash;
            ulong nextEntropyHash = prevExtra.EntropyHash;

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
            _lastPawnExtraInspectHash[msg.PawnId] = (nextAbilitiesHash, nextEntropyHash);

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

                    if (ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(pawn, cc.CompIndex, cc.CompTypeFullName, cc.Xml, map))
                    {
                        _lastPawnCustomCompHash[compKey] = h;
                        graphicsDirty = true;
                    }
                }
            }

            if (Commands.UniversalConfigDialogRelay.HasActiveWindowSnapshots)
            {
                Commands.UniversalConfigDialogRelay.RebaseOpenPawnSnapshotsAfterRemoteInspect(msg.MapId, pawn);
            }

            if (graphicsDirty)
            {
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }
        });
    }

    private static Map? FindMapById(int mapId) => EntityLookup.FindMap(mapId);

    private static Thing? FindThingById(Map map, int thingId) => EntityLookup.FindThingOnMap(map, thingId);

    private Dictionary<int, Pawn> BuildPawnLookup(Map map)
    {
        _pawnLookupScratch.Clear();
        var pawns = map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p != null) _pawnLookupScratch[p.thingIDNumber] = p;
        }
        return _pawnLookupScratch;
    }
}
