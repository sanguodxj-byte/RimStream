using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

[Flags]
public enum DirectMotionFlags : byte
{
    None = 0,
    Moving = 1 << 0,
    Sprinting = 1 << 1,
    Sneaking = 1 << 2,
    DoorApproach = 1 << 3,
    RequestExitMap = 1 << 4
}

public readonly record struct DirectPawnMotionIntent(
    int MapId,
    int PawnId,
    float DrawX,
    float DrawZ,
    short CellX,
    short CellZ,
    byte Rot4,
    float LeanX,
    float LeanZ,
    DirectMotionFlags Flags,
    byte PackedDoorOffset = 0);

public readonly record struct ClientPredictionLease(
    int MapId,
    int PawnId,
    float DrawX,
    float DrawZ,
    short CellX,
    short CellZ,
    byte Rot4,
    DirectMotionFlags Flags,
    long ExpiresAtMs);

public enum KinematicStepStatus : byte
{
    Accepted = 0,
    ClampedToSpeedEnvelope = 1,
    BlockedByObstacleOrDoor = 2,
    RejectedInvalidOrUnauthorized = 3,
    ExitedMap = 4
}

public readonly record struct KinematicStepEvaluation(
    KinematicStepStatus Status,
    float AcceptedDrawX,
    float AcceptedDrawZ,
    IntVec3 AcceptedCell,
    bool TriggeredDoorOpen);

/// <summary>
/// R637 Funnel 1: Engine-level continuous direct pawn motion &amp; client prediction lease relay.
/// <list type="bullet">
/// <item>Provides a strictly monotonic fractional PLL sub-tick display clock on Mirror Clients so
/// frame-driven movement mods reading <see cref="TickManager.TicksGame"/> run smoothly at 60+ FPS when Host is unpaused.</item>
/// <item>Detects local player direct pawn motion on Mirror Clients and grants a short-lived (~180 ms)
/// sliding prediction lease so <c>PawnTweener</c> and <c>ApplyPawnPoseBatch</c> never rubber-band the locally driven pawn.</item>
/// <item>Streams compact 32-byte binary <see cref="DirectPawnMotionIntent"/> frames at up to 30 Hz to Host,
/// where an authoritative kinematic validator enforces speed envelopes, walkability, door opening, and map-edge exit.</item>
/// </list>
/// </summary>
public static class UniversalDirectMotionRelay
{
    public const string ChannelDirectMotion = "rimcoop.r637.direct_motion";
    public const int WireByteLength = 32;
    public const long DefaultLeaseDurationMs = 180L;
    public const long MinSendIntervalMs = 33L;
    public const int MaxInterpolatedLeadTicks = 12;
    public const float DefaultHardReconcileDistanceCells = 2.75f;
    public const float MaxSprintEnvelopeMultiplier = 3.6f;
    public const float MaxAbsoluteSpeedCellsPerSec = 24.0f;
    public const float JitterSlackCells = 1.85f;

    private static readonly FieldInfo? TweenerPosField =
        typeof(PawnTweener).GetField("tweenedPos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? TweenerLastDrawFrameField =
        typeof(PawnTweener).GetField("lastDrawFrame", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? TweenerLastDrawTickField =
        typeof(PawnTweener).GetField("lastDrawTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? LeanerShootOffsetField =
        typeof(PawnLeaner).GetField("shootSourceOffset", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherPawnField =
        typeof(Pawn_PathFollower).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PatherLastMovedTickField =
        typeof(Pawn_PathFollower).GetField("lastMovedTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private readonly record struct HostDirectPoseLease(
        int PeerId,
        int MapId,
        float DrawX,
        float DrawZ,
        DirectMotionFlags Flags,
        long UpdatedAtMs,
        long ExpiresAtMs);

    private readonly record struct LastSentMotionSample(
        float DrawX,
        float DrawZ,
        short CellX,
        short CellZ,
        byte Rot4,
        float LeanX,
        float LeanZ,
        DirectMotionFlags Flags,
        long SentAtMs);

    private static readonly object Gate = new();
    private static readonly Dictionary<int, ClientPredictionLease> ClientLeases = new();
    private static readonly Dictionary<int, LastSentMotionSample> ClientLastSent = new();
    private static readonly HashSet<int> ClientDirtyDirectPawns = new();
    private static readonly HashSet<int> ClientPendingExitMapPawns = new();
    private static readonly HashSet<int> ClientPendingDoorPawns = new();
    private static readonly Dictionary<int, (short X, short Z)> ClientPendingDoorCells = new();
    private static readonly Dictionary<int, HostDirectPoseLease> HostDirectLeases = new();
    private static readonly Dictionary<(int PeerId, int PawnId), long> HostLastPacketMs = new();

    private static int _lastAuthHostTick = -1;
    private static TimeSpeed _lastAuthHostSpeed = TimeSpeed.Normal;
    private static float _clientSubTickRemainder;
    private static bool _channelsRegistered;
    private static bool _patched;

    [ThreadStatic] private static int _directControlUpdateDepth;

    public static bool IsInDirectControlUpdateScope => _directControlUpdateDepth > 0;
    public static Func<string, byte[], bool>? TestSendToHostOverride { get; set; }

    public static void EnsureChannelsRegistered()
    {
        if (_channelsRegistered) return;
        _channelsRegistered = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelDirectMotion, HandleDirectMotionOnHost);
    }

    public static void ApplyAll(Harmony harmony)
    {
        EnsureChannelsRegistered();
        if (_patched) return;
        _patched = true;

        var rootPlayUpdate = AccessTools.Method(typeof(Root_Play), nameof(Root_Play.Update));
        if (rootPlayUpdate != null)
        {
            harmony.Patch(
                rootPlayUpdate,
                prefix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Root_Play_Update_Prefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Root_Play_Update_Postfix)) { priority = Priority.Last });
        }

        var patherStopDead = AccessTools.Method(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StopDead));
        if (patherStopDead != null)
        {
            harmony.Patch(
                patherStopDead,
                postfix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Pawn_PathFollower_StopDead_Postfix)));
        }

        var setPosition = AccessTools.PropertySetter(typeof(Thing), nameof(Thing.Position));
        if (setPosition != null)
        {
            harmony.Patch(
                setPosition,
                postfix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Thing_SetPosition_Postfix)));
        }

        var doorManualOpen = AccessTools.Method(typeof(Building_Door), nameof(Building_Door.StartManualOpenBy), new[] { typeof(Pawn) });
        if (doorManualOpen != null)
        {
            harmony.Patch(
                doorManualOpen,
                prefix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Building_Door_StartManualOpenBy_Prefix)) { priority = Priority.First });
        }

        var doorApproaching = AccessTools.Method(typeof(Building_Door), nameof(Building_Door.Notify_PawnApproaching), new[] { typeof(Pawn), typeof(float) });
        if (doorApproaching != null)
        {
            harmony.Patch(
                doorApproaching,
                prefix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Building_Door_Notify_PawnApproaching_Prefix)) { priority = Priority.First });
        }

        var pawnExitMap = AccessTools.Method(typeof(Pawn), nameof(Pawn.ExitMap), new[] { typeof(bool), typeof(Rot4) });
        if (pawnExitMap != null)
        {
            harmony.Patch(
                pawnExitMap,
                prefix: new HarmonyMethod(typeof(UniversalDirectMotionRelay), nameof(Pawn_ExitMap_Prefix)) { priority = Priority.First });
        }
    }

    public static void ResetSessionState()
    {
        lock (Gate)
        {
            ClientLeases.Clear();
            ClientLastSent.Clear();
            ClientDirtyDirectPawns.Clear();
            ClientPendingExitMapPawns.Clear();
            ClientPendingDoorPawns.Clear();
            ClientPendingDoorCells.Clear();
            HostDirectLeases.Clear();
            HostLastPacketMs.Clear();
            _lastAuthHostTick = -1;
            _lastAuthHostSpeed = TimeSpeed.Normal;
            _clientSubTickRemainder = 0f;
        }
    }

    public static void OnHostPeerDisconnected(int peerId)
    {
        if (peerId <= 0) return;
        lock (Gate)
        {
            if (HostDirectLeases.Count > 0)
            {
                List<int>? removePawns = null;
                foreach (var kv in HostDirectLeases)
                {
                    if (kv.Value.PeerId == peerId)
                        (removePawns ??= new List<int>(2)).Add(kv.Key);
                }
                if (removePawns != null)
                {
                    for (int i = 0; i < removePawns.Count; i++)
                        HostDirectLeases.Remove(removePawns[i]);
                }
            }
            if (HostLastPacketMs.Count > 0)
            {
                List<(int PeerId, int PawnId)>? removeKeys = null;
                foreach (var key in HostLastPacketMs.Keys)
                {
                    if (key.PeerId == peerId)
                        (removeKeys ??= new List<(int, int)>(2)).Add(key);
                }
                if (removeKeys != null)
                {
                    for (int i = 0; i < removeKeys.Count; i++)
                        HostLastPacketMs.Remove(removeKeys[i]);
                }
            }
        }
    }

    // ==================== 1. Monotonic Sub-Tick Client Display Clock PLL ====================

    public static int StepMonotonicSubTickPll(
        int currentDisplayTick,
        int authoritativeHostTick,
        bool isPaused,
        float tickRateMultiplier,
        float deltaTime,
        ref float fractionalRemainder,
        int maxLeadTicks = MaxInterpolatedLeadTicks)
    {
        if (authoritativeHostTick < 0)
            return currentDisplayTick;

        if (isPaused || tickRateMultiplier <= 0f || !float.IsFinite(deltaTime) || deltaTime <= 0f)
        {
            fractionalRemainder = 0f;
            return currentDisplayTick;
        }

        int lead = currentDisplayTick - authoritativeHostTick;
        if (lead < -60 || lead > 90)
        {
            fractionalRemainder = 0f;
            return authoritativeHostTick;
        }

        float clampedDt = Math.Min(deltaTime, 0.1f);
        float rateScale = lead <= 0
            ? 1.0f
            : (lead >= maxLeadTicks ? 0.0f : 1.0f - 0.55f * (lead / (float)maxLeadTicks));

        fractionalRemainder += clampedDt * 60f * tickRateMultiplier * rateScale;
        int wholeStep = (int)fractionalRemainder;
        if (wholeStep <= 0)
            return currentDisplayTick;

        fractionalRemainder -= wholeStep;
        int targetCap = authoritativeHostTick + maxLeadTicks;
        int nextTick = currentDisplayTick + wholeStep;
        if (nextTick > targetCap)
        {
            nextTick = Math.Max(currentDisplayTick, targetCap);
            fractionalRemainder = 0f;
        }
        return nextTick;
    }

    public static int ResolveMonotonicTickSyncTarget(int currentDisplayTick, int incomingHostTick, TimeSpeed speed)
    {
        lock (Gate)
        {
            _lastAuthHostTick = incomingHostTick;
            _lastAuthHostSpeed = speed;
            if (speed == TimeSpeed.Paused)
            {
                _clientSubTickRemainder = 0f;
                return incomingHostTick;
            }
        }

        int lead = currentDisplayTick - incomingHostTick;
        if (lead > 0 && lead <= MaxInterpolatedLeadTicks)
            return currentDisplayTick;
        return incomingHostTick;
    }

    internal static void AdvanceClientDisplayClock(TickManager? tm, float deltaTime)
    {
        if (tm == null || !MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady)
            return;

        int curTick = tm.TicksGame;
        int nextTick;
        lock (Gate)
        {
            if (_lastAuthHostTick < 0)
                _lastAuthHostTick = curTick;
            bool paused = tm.Paused || _lastAuthHostSpeed == TimeSpeed.Paused;
            nextTick = StepMonotonicSubTickPll(
                curTick,
                _lastAuthHostTick,
                paused,
                tm.TickRateMultiplier,
                deltaTime,
                ref _clientSubTickRemainder);
        }

        if (nextTick > curTick)
        {
            tm.DebugSetTicksGame(nextTick);
            ClientSyncApplier.AdvanceMirrorWeatherAges(curTick, nextTick);
        }
    }

    // ==================== 2. Client Direct-Motion Prediction Lease ====================

    public static void RecordClientDirectMotion(
        int mapId,
        int pawnId,
        float drawX,
        float drawZ,
        int cellX,
        int cellZ,
        byte rot4,
        DirectMotionFlags flags,
        long nowMs,
        long leaseDurationMs = DefaultLeaseDurationMs)
    {
        if (pawnId < 0 || !float.IsFinite(drawX) || !float.IsFinite(drawZ))
            return;

        lock (Gate)
        {
            ClientLeases[pawnId] = new ClientPredictionLease(
                mapId,
                pawnId,
                drawX,
                drawZ,
                (short)Math.Clamp(cellX, short.MinValue, short.MaxValue),
                (short)Math.Clamp(cellZ, short.MinValue, short.MaxValue),
                (byte)(rot4 & 0x3),
                flags,
                nowMs + Math.Max(30L, leaseDurationMs));
        }
    }

    public static void RevokeClientPredictionLease(int pawnId)
    {
        lock (Gate)
            ClientLeases.Remove(pawnId);
    }

    public static bool HasActiveClientPredictionLease(int pawnId, long nowMs, out ClientPredictionLease lease)
    {
        if (pawnId < 0)
        {
            lease = default;
            return false;
        }
        lock (Gate)
        {
            if (ClientLeases.TryGetValue(pawnId, out lease))
            {
                if (nowMs <= lease.ExpiresAtMs)
                    return true;
                ClientLeases.Remove(pawnId);
            }
        }
        lease = default;
        return false;
    }

    public static bool ShouldBypassRemotePoseOverride(Pawn? pawn, long nowMs)
    {
        if (pawn == null || pawn.Dead || pawn.Downed)
            return false;
        return HasActiveClientPredictionLease(pawn.thingIDNumber, nowMs, out _);
    }

    public static bool ShouldSkipRemotePoseApplication(
        int pawnId,
        float hostDrawX,
        float hostDrawZ,
        PawnPoseFlags hostFlags,
        long nowMs,
        float hardReconcileDistCells = DefaultHardReconcileDistanceCells)
    {
        if (!HasActiveClientPredictionLease(pawnId, nowMs, out var lease))
            return false;

        if ((hostFlags & (PawnPoseFlags.Dead | PawnPoseFlags.Downed)) != 0)
        {
            RevokeClientPredictionLease(pawnId);
            return false;
        }

        float dx = hostDrawX - lease.DrawX;
        float dz = hostDrawZ - lease.DrawZ;
        if (dx * dx + dz * dz > hardReconcileDistCells * hardReconcileDistCells)
        {
            RevokeClientPredictionLease(pawnId);
            return false;
        }
        return true;
    }

    public static bool TryGetHostAuthoritativeDirectPose(Pawn? pawn, long nowMs, out float drawX, out float drawZ)
    {
        drawX = 0f;
        drawZ = 0f;
        if (pawn == null || pawn.thingIDNumber < 0)
            return false;

        lock (Gate)
        {
            if (HostDirectLeases.TryGetValue(pawn.thingIDNumber, out var lease))
            {
                if (nowMs <= lease.ExpiresAtMs && (pawn.Map?.uniqueID ?? -1) == lease.MapId)
                {
                    drawX = lease.DrawX;
                    drawZ = lease.DrawZ;
                    return true;
                }
                HostDirectLeases.Remove(pawn.thingIDNumber);
            }
        }
        return false;
    }

    // ==================== 3. Binary Wire Codec ====================

    public static byte PackDoorOffset(int pawnCellX, int pawnCellZ, int doorCellX, int doorCellZ)
    {
        int dx = doorCellX - pawnCellX;
        int dz = doorCellZ - pawnCellZ;
        if (dx < -3 || dx > 4 || dz < -3 || dz > 4)
            return 0;
        return (byte)(0x80 | (((dx + 3) & 0x7) << 3) | ((dz + 3) & 0x7));
    }

    public static bool TryUnpackDoorCell(int pawnCellX, int pawnCellZ, byte packedDoorOffset, out IntVec3 doorCell)
    {
        if ((packedDoorOffset & 0x80) == 0)
        {
            doorCell = default;
            return false;
        }
        int dx = ((packedDoorOffset >> 3) & 0x7) - 3;
        int dz = (packedDoorOffset & 0x7) - 3;
        doorCell = new IntVec3(pawnCellX + dx, 0, pawnCellZ + dz);
        return true;
    }

    public static byte[] EncodeDirectMotionIntent(in DirectPawnMotionIntent intent)
    {
        var buf = new byte[WireByteLength];
        using var ms = new MemoryStream(buf, writable: true);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write(intent.MapId);
        w.Write(intent.PawnId);
        w.Write(intent.DrawX);
        w.Write(intent.DrawZ);
        w.Write(intent.CellX);
        w.Write(intent.CellZ);
        w.Write((byte)(intent.Rot4 & 0x3));
        w.Write(intent.LeanX);
        w.Write(intent.LeanZ);
        w.Write((byte)intent.Flags);
        w.Write(intent.PackedDoorOffset);
        return buf;
    }

    public static bool TryDecodeDirectMotionIntent(ReadOnlySpan<byte> bytes, out DirectPawnMotionIntent intent)
    {
        intent = default;
        if (bytes.Length != WireByteLength || bytes[0] != 1)
            return false;

        int mapId = BitConverter.ToInt32(bytes.Slice(1, 4));
        int pawnId = BitConverter.ToInt32(bytes.Slice(5, 4));
        float drawX = BitConverter.ToSingle(bytes.Slice(9, 4));
        float drawZ = BitConverter.ToSingle(bytes.Slice(13, 4));
        short cellX = BitConverter.ToInt16(bytes.Slice(17, 2));
        short cellZ = BitConverter.ToInt16(bytes.Slice(19, 2));
        byte rot4 = bytes[21];
        float leanX = BitConverter.ToSingle(bytes.Slice(22, 4));
        float leanZ = BitConverter.ToSingle(bytes.Slice(26, 4));
        var flags = (DirectMotionFlags)bytes[30];
        byte packedDoorOffset = bytes[31];

        if (mapId < 0 || pawnId < 0 || rot4 > 3)
            return false;
        if (!float.IsFinite(drawX) || !float.IsFinite(drawZ) || !float.IsFinite(leanX) || !float.IsFinite(leanZ))
            return false;

        intent = new DirectPawnMotionIntent(
            mapId,
            pawnId,
            drawX,
            drawZ,
            cellX,
            cellZ,
            rot4,
            Math.Clamp(leanX, -1.5f, 1.5f),
            Math.Clamp(leanZ, -1.5f, 1.5f),
            flags,
            packedDoorOffset);
        return true;
    }

    // ==================== 4. Pure Kinematic Validator & Host Applier ====================

    public static float ComputeMaxAllowedStepDistance(float baseCellsPerSec, long elapsedMs)
    {
        float safeBase = float.IsFinite(baseCellsPerSec) && baseCellsPerSec > 0.1f ? baseCellsPerSec : 4.6f;
        float maxSpeed = Math.Min(safeBase * MaxSprintEnvelopeMultiplier, MaxAbsoluteSpeedCellsPerSec);
        float dtSec = Math.Clamp(elapsedMs, 16L, 450L) / 1000f;
        return maxSpeed * dtSec + JitterSlackCells;
    }

    public static KinematicStepEvaluation EvaluateKinematicStep(
        IntVec3 currentCell,
        float currentDrawX,
        float currentDrawZ,
        in DirectPawnMotionIntent intent,
        float maxStepDistance,
        int mapSizeX,
        int mapSizeZ,
        Func<IntVec3, bool> isWalkable,
        Func<IntVec3, (bool HasDoor, bool CanOpen, bool BlocksUntilOpen)> inspectDoor,
        Func<IntVec3, bool>? isExitCell = null)
    {
        if (mapSizeX <= 0 || mapSizeZ <= 0 ||
            !float.IsFinite(intent.DrawX) || !float.IsFinite(intent.DrawZ) ||
            !float.IsFinite(currentDrawX) || !float.IsFinite(currentDrawZ))
        {
            return new KinematicStepEvaluation(KinematicStepStatus.RejectedInvalidOrUnauthorized, currentDrawX, currentDrawZ, currentCell, false);
        }

        float targetX = Math.Clamp(intent.DrawX, 0.05f, mapSizeX - 0.05f);
        float targetZ = Math.Clamp(intent.DrawZ, 0.05f, mapSizeZ - 0.05f);
        float dx = targetX - currentDrawX;
        float dz = targetZ - currentDrawZ;
        float distSq = dx * dx + dz * dz;
        bool clamped = false;

        if (distSq > maxStepDistance * maxStepDistance && distSq > 0.0001f)
        {
            float scale = maxStepDistance / MathF.Sqrt(distSq);
            targetX = currentDrawX + dx * scale;
            targetZ = currentDrawZ + dz * scale;
            clamped = true;
        }

        var desiredCell = clamped
            ? new IntVec3((int)MathF.Floor(targetX), 0, (int)MathF.Floor(targetZ))
            : new IntVec3(intent.CellX, 0, intent.CellZ);

        // Keep sub-tile DrawPos within 1.15 cells of the logical cell so DrawPos cannot visually clip into walls.
        var drawCell = new IntVec3((int)MathF.Floor(targetX), 0, (int)MathF.Floor(targetZ));
        if (Math.Abs(drawCell.x - desiredCell.x) > 1 || Math.Abs(drawCell.z - desiredCell.z) > 1)
            desiredCell = drawCell;

        if (desiredCell.x < 0 || desiredCell.z < 0 || desiredCell.x >= mapSizeX || desiredCell.z >= mapSizeZ)
            return new KinematicStepEvaluation(KinematicStepStatus.BlockedByObstacleOrDoor, currentDrawX, currentDrawZ, currentCell, false);

        // Sweep intermediate cells from currentCell to desiredCell so multi-cell steps never tunnel through walls.
        IntVec3 lastValidCell = currentCell;
        bool triggeredDoor = false;
        int steps = Math.Max(Math.Abs(desiredCell.x - currentCell.x), Math.Abs(desiredCell.z - currentCell.z));
        for (int s = 1; s <= steps; s++)
        {
            float t = s / (float)steps;
            var probe = new IntVec3(
                (int)MathF.Round(currentCell.x + (desiredCell.x - currentCell.x) * t),
                0,
                (int)MathF.Round(currentCell.z + (desiredCell.z - currentCell.z) * t));
            if (probe == lastValidCell) continue;

            var doorInfo = inspectDoor(probe);
            if (doorInfo.HasDoor)
            {
                if (!doorInfo.CanOpen)
                {
                    Vector3 fallbackCenter = lastValidCell.ToVector3Shifted();
                    return new KinematicStepEvaluation(KinematicStepStatus.BlockedByObstacleOrDoor, fallbackCenter.x, fallbackCenter.z, lastValidCell, triggeredDoor);
                }
                if (doorInfo.BlocksUntilOpen)
                {
                    triggeredDoor = true;
                    float edgeX = Math.Clamp(targetX, lastValidCell.x + 0.15f, lastValidCell.x + 0.85f);
                    float edgeZ = Math.Clamp(targetZ, lastValidCell.z + 0.15f, lastValidCell.z + 0.85f);
                    return new KinematicStepEvaluation(KinematicStepStatus.BlockedByObstacleOrDoor, edgeX, edgeZ, lastValidCell, TriggeredDoorOpen: true);
                }
                triggeredDoor = true;
            }

            if (!isWalkable(probe))
            {
                Vector3 fallbackCenter = lastValidCell.ToVector3Shifted();
                return new KinematicStepEvaluation(KinematicStepStatus.BlockedByObstacleOrDoor, fallbackCenter.x, fallbackCenter.z, lastValidCell, triggeredDoor);
            }

            lastValidCell = probe;
        }

        // Pre-door contact & lookahead door approach: when a client controller stops at the pre-door threshold
        // (desiredCell == currentCell, steps == 0) while requesting door opening or approaching an autodoor,
        // inspect the explicit packed door cell (or facing neighbor fallback) so Host initiates opening immediately.
        if (TryUnpackDoorCell(intent.CellX, intent.CellZ, intent.PackedDoorOffset, out IntVec3 explicitDoorCell) &&
            explicitDoorCell.x >= 0 && explicitDoorCell.z >= 0 &&
            explicitDoorCell.x < mapSizeX && explicitDoorCell.z < mapSizeZ &&
            Math.Abs(explicitDoorCell.x - lastValidCell.x) <= 2 &&
            Math.Abs(explicitDoorCell.z - lastValidCell.z) <= 2)
        {
            var explicitDoorInfo = inspectDoor(explicitDoorCell);
            if (explicitDoorInfo.HasDoor && explicitDoorInfo.CanOpen)
                triggeredDoor = true;
        }
        else if (!triggeredDoor && (intent.Flags & DirectMotionFlags.DoorApproach) != 0)
        {
            IntVec3 facingProbe = lastValidCell + new Rot4((byte)(intent.Rot4 & 0x3)).FacingCell;
            if (facingProbe.x >= 0 && facingProbe.z >= 0 && facingProbe.x < mapSizeX && facingProbe.z < mapSizeZ)
            {
                var facingDoorInfo = inspectDoor(facingProbe);
                if (facingDoorInfo.HasDoor && facingDoorInfo.CanOpen)
                    triggeredDoor = true;
            }
        }

        // Also verify the sub-tile cell under (targetX, targetZ) is walkable so pawn sprite doesn't embed into an adjacent wall.
        if (drawCell != lastValidCell)
        {
            var drawDoor = inspectDoor(drawCell);
            bool drawCellOk = drawCell.x >= 0 && drawCell.z >= 0 && drawCell.x < mapSizeX && drawCell.z < mapSizeZ &&
                              isWalkable(drawCell) && (!drawDoor.HasDoor || (drawDoor.CanOpen && !drawDoor.BlocksUntilOpen));
            if (!drawCellOk)
            {
                targetX = Math.Clamp(targetX, lastValidCell.x + 0.16f, lastValidCell.x + 0.84f);
                targetZ = Math.Clamp(targetZ, lastValidCell.z + 0.16f, lastValidCell.z + 0.84f);
            }
        }

        bool onEdge = lastValidCell.x == 0 || lastValidCell.z == 0 || lastValidCell.x == mapSizeX - 1 || lastValidCell.z == mapSizeZ - 1;
        if ((intent.Flags & DirectMotionFlags.RequestExitMap) != 0 && onEdge && isExitCell?.Invoke(lastValidCell) == true)
        {
            return new KinematicStepEvaluation(KinematicStepStatus.ExitedMap, targetX, targetZ, lastValidCell, triggeredDoor);
        }

        return new KinematicStepEvaluation(
            clamped ? KinematicStepStatus.ClampedToSpeedEnvelope : KinematicStepStatus.Accepted,
            targetX,
            targetZ,
            lastValidCell,
            triggeredDoor);
    }

    internal static void HandleDirectMotionOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || peerId <= 0 || packet.Data == null)
            return;
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId))
            return;
        if (!TryDecodeDirectMotionIntent(packet.Data, out var intent))
            return;

        ValidateAndApplyOnHost(peerId, intent, NetClock.NowMs);
    }

    internal static bool ValidateAndApplyOnHost(int peerId, in DirectPawnMotionIntent intent, long nowMs)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return false;
        if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(intent.PawnId, peerId))
            return false;

        Map? map = EntityLookup.FindMap(intent.MapId);
        if (map == null || map.Disposed)
            return false;

        if (EntityLookup.FindThingOnMap(map, intent.PawnId) is not Pawn pawn ||
            !pawn.Spawned || pawn.Dead || pawn.Downed || pawn.InMentalState)
        {
            return false;
        }
        if (!ColonyStateSync.CanPlayerOrderPawn(pawn) || !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, pawn))
            return false;

        long elapsedMs;
        lock (Gate)
        {
            var key = (peerId, pawn.thingIDNumber);
            elapsedMs = HostLastPacketMs.TryGetValue(key, out long prevMs) ? Math.Max(16L, nowMs - prevMs) : 100L;
            HostLastPacketMs[key] = nowMs;
        }

        float baseSpeed;
        try { baseSpeed = 60f / Math.Max(1f, pawn.TicksPerMoveCardinal); }
        catch { baseSpeed = 4.6f; }

        Vector3 curDraw = pawn.DrawPos;
        float maxStep = ComputeMaxAllowedStepDistance(baseSpeed, elapsedMs);
        Building_Door? approachedDoor = null;
        Building_Door? doorToOpen = null;

        var eval = EvaluateKinematicStep(
            pawn.Position,
            curDraw.x,
            curDraw.z,
            intent,
            maxStep,
            map.Size.x,
            map.Size.z,
            cell => cell.InBounds(map) && cell.WalkableBy(map, pawn),
            cell =>
            {
                if (!cell.InBounds(map)) return (false, false, false);
                var door = cell.GetDoor(map);
                if (door == null) return (false, false, false);
                bool canOpen = door.PawnCanOpen(pawn);
                // Allow a small 4-tick visual completion tolerance once openInt is already true on Host so a 1..3 tick
                // ClientVisualTicker lead never rejects entry onto an already-opened slow door.
                bool blocks = canOpen && door.SlowsPawns && (!door.Open || door.TicksTillFullyOpened > 4);
                if (canOpen)
                {
                    approachedDoor ??= door;
                    if (!door.Open)
                        doorToOpen ??= door;
                }
                return (true, canOpen, blocks);
            },
            cell => map.exitMapGrid != null && map.exitMapGrid.IsExitCell(cell));

        if (eval.Status == KinematicStepStatus.RejectedInvalidOrUnauthorized)
            return false;

        bool doorMutatedOnHost = false;
        if (approachedDoor != null && approachedDoor.PawnCanOpen(pawn))
        {
            bool wasOpen = approachedDoor.Open;
            approachedDoor.Notify_PawnApproaching(pawn, 1f);
            if (!wasOpen && approachedDoor.Open)
                doorMutatedOnHost = true;
        }
        if (doorToOpen != null && !doorToOpen.Open && doorToOpen.PawnCanOpen(pawn))
        {
            doorToOpen.StartManualOpenBy(pawn);
            map.fogGrid?.Notify_PawnEnteringDoor(doorToOpen, pawn);
            doorMutatedOnHost = true;
        }

        var rot = new Rot4((byte)(intent.Rot4 & 0x3));
        if (eval.Status == KinematicStepStatus.ExitedMap)
        {
            lock (Gate)
                HostDirectLeases.Remove(pawn.thingIDNumber);
            pawn.ExitMap(allowedToJoinOrCreateCaravan: true, rot);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            return true;
        }

        bool isMoving = (intent.Flags & DirectMotionFlags.Moving) != 0;
        if (isMoving && pawn.pather?.curPath != null)
            pawn.pather.StopDead();

        bool cellChanged = pawn.Position != eval.AcceptedCell;
        if (cellChanged && eval.AcceptedCell.InBounds(map))
        {
            pawn.Position = eval.AcceptedCell;
            pawn.Notify_Teleported(endCurrentJob: false, resetTweenedPos: false);
            if (pawn.pather != null)
                pawn.pather.nextCell = eval.AcceptedCell;
        }

        if (eval.AcceptedCell.InBounds(map) &&
            eval.AcceptedCell.GetDoor(map) is { } occupiedDoor &&
            occupiedDoor.PawnCanOpen(pawn))
        {
            occupiedDoor.Notify_PawnApproaching(pawn, 1f);
            if (occupiedDoor.Open && occupiedDoor.TicksTillFullyOpened is > 0 and <= 4)
            {
                ClientVisualTicker.SetDoorTicksSinceOpen(occupiedDoor, ClientVisualTicker.ResolveDoorTicksToOpen(occupiedDoor));
            }
            map.fogGrid?.Notify_PawnEnteringDoor(occupiedDoor, pawn);
        }

        if (pawn.Rotation != rot)
            pawn.Rotation = rot;

        if (pawn.Drawer?.tweener is { } tweener && TweenerPosField != null)
        {
            Vector3 cur = tweener.TweenedPos;
            TweenerPosField.SetValue(tweener, new Vector3(eval.AcceptedDrawX, cur.y, eval.AcceptedDrawZ));
            TweenerLastDrawFrameField?.SetValue(tweener, RealTime.frameCount);
            TweenerLastDrawTickField?.SetValue(tweener, GenTicks.TicksGame);
        }

        if (pawn.Drawer?.leaner is { } leaner && LeanerShootOffsetField != null)
        {
            var snappedLean = new IntVec3(
                (int)MathF.Round(Math.Clamp(intent.LeanX, -1f, 1f)),
                0,
                (int)MathF.Round(Math.Clamp(intent.LeanZ, -1f, 1f)));
            LeanerShootOffsetField.SetValue(leaner, snappedLean);
        }

        if (isMoving && pawn.pather != null)
            PatherLastMovedTickField?.SetValue(pawn.pather, GenTicks.TicksGame);

        lock (Gate)
        {
            if (isMoving || eval.TriggeredDoorOpen || eval.Status != KinematicStepStatus.BlockedByObstacleOrDoor)
            {
                HostDirectLeases[pawn.thingIDNumber] = new HostDirectPoseLease(
                    peerId,
                    map.uniqueID,
                    eval.AcceptedDrawX,
                    eval.AcceptedDrawZ,
                    intent.Flags,
                    nowMs,
                    nowMs + DefaultLeaseDurationMs);
            }
            else
            {
                HostDirectLeases.Remove(pawn.thingIDNumber);
            }
        }

        if (cellChanged || !isMoving || doorMutatedOnHost || eval.TriggeredDoorOpen)
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();

        return true;
    }

    // ==================== 5. Client Frame Capture & 30 Hz Pump ====================

    private static void Root_Play_Update_Prefix()
    {
        if (MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady)
        {
            AdvanceClientDisplayClock(Current.Game?.tickManager, Time.deltaTime);
            PeerPossessionRegistry.Shared.UpdateClientPossessionFrameBeforePhysics(NetClock.NowMs);
            _directControlUpdateDepth++;
        }
    }

    private static void Root_Play_Update_Postfix()
    {
        if (_directControlUpdateDepth > 0)
            _directControlUpdateDepth = Math.Max(0, _directControlUpdateDepth - 1);

        if (MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady)
            PumpClientDirectMotion(NetClock.NowMs);
    }

    private static void Pawn_PathFollower_StopDead_Postfix(Pawn_PathFollower __instance)
    {
        if (!IsEligibleClientDirectMutationContext())
            return;
        if (PatherPawnField?.GetValue(__instance) is Pawn pawn && CanTrackClientDirectPawn(pawn))
        {
            lock (Gate)
                ClientDirtyDirectPawns.Add(pawn.thingIDNumber);
        }
    }

    private static void Thing_SetPosition_Postfix(Thing __instance)
    {
        if (__instance is not Pawn pawn || !IsEligibleClientDirectMutationContext())
            return;
        if (CanTrackClientDirectPawn(pawn))
        {
            lock (Gate)
                ClientDirtyDirectPawns.Add(pawn.thingIDNumber);
        }
    }

    private static bool Building_Door_StartManualOpenBy_Prefix(Building_Door __instance, Pawn opener)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (__instance != null && opener != null && CanTrackClientDirectPawn(opener))
        {
            lock (Gate)
            {
                ClientDirtyDirectPawns.Add(opener.thingIDNumber);
                ClientPendingDoorPawns.Add(opener.thingIDNumber);
                ClientPendingDoorCells[opener.thingIDNumber] = ((short)__instance.Position.x, (short)__instance.Position.z);
            }
        }
        // Authoritative door opening runs on Host and replicates back via Thing/Door state.
        return false;
    }

    private static bool Building_Door_Notify_PawnApproaching_Prefix(Building_Door __instance, Pawn p)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (__instance != null && p != null && CanTrackClientDirectPawn(p))
        {
            lock (Gate)
            {
                ClientDirtyDirectPawns.Add(p.thingIDNumber);
                ClientPendingDoorPawns.Add(p.thingIDNumber);
                ClientPendingDoorCells[p.thingIDNumber] = ((short)__instance.Position.x, (short)__instance.Position.z);
            }
        }
        // Block unsynced local autodoor opening / friendly-touch tick mutation on Mirror Client; Host executes it authoritatively.
        return false;
    }

    private static bool Pawn_ExitMap_Prefix(Pawn __instance)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return true;
        if (__instance != null && CanTrackClientDirectPawn(__instance))
        {
            lock (Gate)
            {
                ClientDirtyDirectPawns.Add(__instance.thingIDNumber);
                ClientPendingExitMapPawns.Add(__instance.thingIDNumber);
            }
            PumpClientDirectMotion(NetClock.NowMs, forceImmediate: true);
        }
        return false;
    }

    private static bool IsEligibleClientDirectMutationContext() =>
        _directControlUpdateDepth > 0 &&
        MirrorWorldBootstrap.IsCurrentGameMirror &&
        MirrorWorldBootstrap.IsMirrorWorldReady &&
        !MirrorSyncRuntime.IsApplyingRemote &&
        !ClientAnimationDriver.IsRunningMirrorVisualCompTick &&
        !CoopPresenceManager.IsLocalSpectator;

    private static bool CanTrackClientDirectPawn(Pawn? pawn) =>
        pawn is { Spawned: true, Dead: false, Downed: false, Map: not null } &&
        ColonyStateSync.CanPlayerOrderPawn(pawn) &&
        !PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(pawn.thingIDNumber, PeerPossessionRegistry.Shared.EffectiveLocalPeerId);

    internal static void PumpClientDirectMotion(long nowMs, bool forceImmediate = false)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator)
            return;

        var map = Find.CurrentMap;
        if (map == null) return;

        List<int>? candidateIds = null;
        if (PeerPossessionRegistry.Shared.GetLocallyPossessedPawnId() is { } possessedId && possessedId >= 0)
            (candidateIds ??= new List<int>(2)).Add(possessedId);

        lock (Gate)
        {
            if (ClientDirtyDirectPawns.Count > 0)
            {
                candidateIds ??= new List<int>(ClientDirtyDirectPawns.Count + 1);
                foreach (int id in ClientDirtyDirectPawns)
                {
                    if (!candidateIds.Contains(id))
                        candidateIds.Add(id);
                }
                ClientDirtyDirectPawns.Clear();
            }
        }

        if (candidateIds == null || candidateIds.Count == 0)
            return;

        for (int i = 0; i < candidateIds.Count; i++)
        {
            int pawnId = candidateIds[i];
            if (EntityLookup.FindThingOnMap(map, pawnId) is not Pawn pawn || !CanTrackClientDirectPawn(pawn))
                continue;

            SampleAndSendClientPawnMotion(map, pawn, nowMs, forceImmediate);
        }
    }

    private static void SampleAndSendClientPawnMotion(Map map, Pawn pawn, long nowMs, bool forceImmediate)
    {
        Vector3 drawPos = pawn.Drawer?.tweener?.TweenedPos ?? pawn.DrawPos;
        IntVec3 cell = pawn.Position;
        byte rot4 = (byte)(pawn.Rotation.AsByte & 0x3);
        IntVec3 leanVec = (pawn.Drawer?.leaner != null && LeanerShootOffsetField?.GetValue(pawn.Drawer.leaner) is IntVec3 lv)
            ? lv
            : IntVec3.Zero;

        bool pendingExit;
        bool pendingDoor;
        bool hasPendingDoorCell;
        (short X, short Z) pendingDoorCell;
        LastSentMotionSample prev;
        bool hasPrev;
        lock (Gate)
        {
            pendingExit = ClientPendingExitMapPawns.Remove(pawn.thingIDNumber);
            pendingDoor = ClientPendingDoorPawns.Remove(pawn.thingIDNumber);
            hasPendingDoorCell = ClientPendingDoorCells.Remove(pawn.thingIDNumber, out pendingDoorCell);
            hasPrev = ClientLastSent.TryGetValue(pawn.thingIDNumber, out prev);
        }

        float movedSq = hasPrev
            ? (drawPos.x - prev.DrawX) * (drawPos.x - prev.DrawX) + (drawPos.z - prev.DrawZ) * (drawPos.z - prev.DrawZ)
            : 0f;
        bool posChanged = movedSq > 0.0001f || !hasPrev || cell.x != prev.CellX || cell.z != prev.CellZ;
        bool orientChanged = !hasPrev || rot4 != prev.Rot4 || MathF.Abs(leanVec.x - prev.LeanX) > 0.01f || MathF.Abs(leanVec.z - prev.LeanZ) > 0.01f;
        bool wasMoving = hasPrev && (prev.Flags & DirectMotionFlags.Moving) != 0;

        if (!posChanged && !orientChanged && !wasMoving && !pendingExit && !pendingDoor && !forceImmediate)
            return;

        var flags = DirectMotionFlags.None;
        if (movedSq > 0.0001f || (hasPrev && (cell.x != prev.CellX || cell.z != prev.CellZ)))
            flags |= DirectMotionFlags.Moving;
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
            flags |= DirectMotionFlags.Sprinting;
        if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
            flags |= DirectMotionFlags.Sneaking;
        if (pendingDoor)
            flags |= DirectMotionFlags.DoorApproach;
        if (pendingExit)
            flags |= DirectMotionFlags.RequestExitMap;

        bool stoppingTransition = wasMoving && (flags & DirectMotionFlags.Moving) == 0;
        bool cellTransition = hasPrev && (cell.x != prev.CellX || cell.z != prev.CellZ);

        if ((flags & DirectMotionFlags.Moving) != 0 || orientChanged || pendingDoor)
        {
            RecordClientDirectMotion(map.uniqueID, pawn.thingIDNumber, drawPos.x, drawPos.z, cell.x, cell.z, rot4, flags, nowMs);
        }

        if (!forceImmediate && !stoppingTransition && !cellTransition && !pendingExit && !pendingDoor &&
            hasPrev && nowMs - prev.SentAtMs < MinSendIntervalMs)
        {
            return;
        }

        // First baseline sample when taking control without moving should not spam packets until actual input occurs.
        if (!hasPrev && !forceImmediate && !pendingExit && !pendingDoor)
        {
            lock (Gate)
            {
                ClientLastSent[pawn.thingIDNumber] = new LastSentMotionSample(
                    drawPos.x, drawPos.z, (short)cell.x, (short)cell.z, rot4, leanVec.x, leanVec.z, DirectMotionFlags.None, nowMs);
            }
            return;
        }

        byte packedDoorOffset = hasPendingDoorCell
            ? PackDoorOffset(cell.x, cell.z, pendingDoorCell.X, pendingDoorCell.Z)
            : (byte)0;

        var intent = new DirectPawnMotionIntent(
            map.uniqueID,
            pawn.thingIDNumber,
            drawPos.x,
            drawPos.z,
            (short)cell.x,
            (short)cell.z,
            rot4,
            leanVec.x,
            leanVec.z,
            flags,
            packedDoorOffset);

        byte[] wire = EncodeDirectMotionIntent(intent);
        bool sent = TestSendToHostOverride != null
            ? TestSendToHostOverride(ChannelDirectMotion, wire)
            : CommandSessionBridge.SendCustomModToHost(ChannelDirectMotion, wire);

        if (sent)
        {
            lock (Gate)
            {
                ClientLastSent[pawn.thingIDNumber] = new LastSentMotionSample(
                    drawPos.x, drawPos.z, (short)cell.x, (short)cell.z, rot4, leanVec.x, leanVec.z, flags, nowMs);
            }
        }
    }
}
