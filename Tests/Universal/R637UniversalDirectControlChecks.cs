using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.UniversalTests;

internal static class R637UniversalDirectControlChecks
{
    private static T Bare<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static Pawn MakePawn(int id)
    {
        var p = Bare<Pawn>();
        p.thingIDNumber = id;
        return p;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"R637 check failed: {message}");
    }

    public enum FakeForcedOutcome
    {
        None = 0,
        ForceAccept = 1,
        ForceReject = 2
    }

    public sealed class FakePossessionAvatar
    {
        public Pawn? pawn;
        public int TickCalls;

        public FakePossessionAvatar() { }
        public FakePossessionAvatar(Pawn p) => pawn = p;

        public void Tick() => TickCalls++;
    }

    public static class FakePossessionModState
    {
        public static FakePossessionAvatar? Avatar;
        public static Pawn? lastAvatarPawn;
        public static bool DrawingTopRightGizmos;
        public static UnityEngine.Vector3? CameraLockPosition;
        public static HashSet<int> seekAtWillPawns = new();
        public static FakeForcedOutcome forcedInteraction = FakeForcedOutcome.None;
        public static bool skipDialog;
        public static int CleanupCalls;

        public static void SetAvatar(Pawn p, bool showMessage = false)
        {
            _ = showMessage;
            lastAvatarPawn = p;
            Avatar = new FakePossessionAvatar(p);
        }

        public static void ClearAvatar()
        {
            Avatar = null;
            CameraLockPosition = null;
        }

        public static void CleanupPawnState(Pawn p)
        {
            if (p != null)
                CleanupCalls++;
        }

        public static void Reset()
        {
            Avatar = null;
            lastAvatarPawn = null;
            DrawingTopRightGizmos = false;
            CameraLockPosition = null;
            seekAtWillPawns = new HashSet<int>();
            forcedInteraction = FakeForcedOutcome.None;
            skipDialog = false;
            CleanupCalls = 0;
        }
    }

    internal static void Run(Action<string, Action> run)
    {
        run("R637_MonotonicSubTickClockPll_ZeroBackwardJumpsSmooth60HzAndPauseFreeze", () =>
        {
            UniversalDirectMotionRelay.ResetSessionState();
            float rem = 0f;
            int displayTick = 1000;
            int hostTick = 1000;

            // Paused must never advance display tick.
            for (int f = 0; f < 10; f++)
            {
                int next = UniversalDirectMotionRelay.StepMonotonicSubTickPll(
                    displayTick, hostTick, isPaused: true, tickRateMultiplier: 0f, deltaTime: 1f / 60f, ref rem);
                Require(next == 1000 && rem == 0f, "Paused clock must remain frozen at 1000.");
            }

            // Simulate 60 FPS client with Host sending TickSync every 6 frames (~100 ms) at 1x speed.
            for (int frame = 1; frame <= 120; frame++)
            {
                int prev = displayTick;
                displayTick = UniversalDirectMotionRelay.StepMonotonicSubTickPll(
                    displayTick, hostTick, isPaused: false, tickRateMultiplier: 1f, deltaTime: 1f / 60f, ref rem);
                Require(displayTick >= prev, $"Display tick stepped backward at frame {frame}: {prev} -> {displayTick}");
                Require(displayTick - hostTick <= UniversalDirectMotionRelay.MaxInterpolatedLeadTicks,
                    $"Display tick exceeded max lead cap ({displayTick} vs host {hostTick}).");

                if (frame % 6 == 0)
                {
                    hostTick += 6;
                    int synced = UniversalDirectMotionRelay.ResolveMonotonicTickSyncTarget(displayTick, hostTick, TimeSpeed.Normal);
                    Require(synced >= displayTick, $"TickSync caused backward jump: {displayTick} -> {synced}");
                    displayTick = synced;
                }
            }

            Require(Math.Abs(displayTick - hostTick) <= 2,
                $"After 2 seconds at 1x 60Hz, displayTick ({displayTick}) must track hostTick ({hostTick}) tightly.");
        });

        run("R637_DirectMotionCodecAndPredictionLease_AntiRubberBandAndHardDivergenceSnap", () =>
        {
            UniversalDirectMotionRelay.ResetSessionState();
            try
            {
                var intent = new DirectPawnMotionIntent(
                    MapId: 2,
                    PawnId: 405,
                    DrawX: 34.625f,
                    DrawZ: 78.125f,
                    CellX: 34,
                    CellZ: 78,
                    Rot4: 1,
                    LeanX: 1f,
                    LeanZ: 0f,
                    Flags: DirectMotionFlags.Moving | DirectMotionFlags.Sprinting);

                byte[] wire = UniversalDirectMotionRelay.EncodeDirectMotionIntent(intent);
                Require(wire.Length == UniversalDirectMotionRelay.WireByteLength, "Wire length must be fixed 32 bytes.");
                Require(UniversalDirectMotionRelay.TryDecodeDirectMotionIntent(wire, out var decoded), "Valid wire must decode.");
                Require(decoded == intent, $"Decoded intent mismatch: {decoded} vs {intent}");

                // Corrupt float -> NaN must reject
                byte[] badNan = (byte[])wire.Clone();
                BitConverter.TryWriteBytes(badNan.AsSpan(9, 4), float.NaN);
                Require(!UniversalDirectMotionRelay.TryDecodeDirectMotionIntent(badNan, out _), "NaN DrawX must fail decode.");

                // Prediction lease suppresses small RTT lag rubber-banding (< 2.75 cells)
                UniversalDirectMotionRelay.RecordClientDirectMotion(
                    2, 405, 34.6f, 78.1f, 34, 78, 1, DirectMotionFlags.Moving, nowMs: 5000L);
                Require(UniversalDirectMotionRelay.HasActiveClientPredictionLease(405, 5100L, out _),
                    "Prediction lease must remain active within 180 ms window.");
                Require(UniversalDirectMotionRelay.ShouldSkipRemotePoseApplication(
                        405, hostDrawX: 33.4f, hostDrawZ: 78.1f, PawnPoseFlags.Moving, nowMs: 5100L),
                    "Normal RTT lag (< 2.75 cells) must not rubber-band locally driven pawn.");

                // Large divergence (> 2.75 cells, e.g. Host stun/wall clamp/teleport) must revoke lease & reconcile
                Require(!UniversalDirectMotionRelay.ShouldSkipRemotePoseApplication(
                        405, hostDrawX: 28.0f, hostDrawZ: 78.1f, PawnPoseFlags.None, nowMs: 5120L),
                    "Hard divergence (> 2.75 cells) must force authoritative snap.");
                Require(!UniversalDirectMotionRelay.HasActiveClientPredictionLease(405, 5120L, out _),
                    "Hard divergence must revoke client prediction lease.");

                // Downed flag must also immediately revoke lease
                UniversalDirectMotionRelay.RecordClientDirectMotion(
                    2, 405, 34.6f, 78.1f, 34, 78, 1, DirectMotionFlags.Moving, nowMs: 6000L);
                Require(!UniversalDirectMotionRelay.ShouldSkipRemotePoseApplication(
                        405, hostDrawX: 34.5f, hostDrawZ: 78.1f, PawnPoseFlags.Downed, nowMs: 6050L),
                    "Downed flag from Host must immediately override prediction lease.");

                // Lease expiry after 180 ms
                UniversalDirectMotionRelay.RecordClientDirectMotion(
                    2, 406, 10.5f, 10.5f, 10, 10, 0, DirectMotionFlags.Moving, nowMs: 7000L);
                Require(!UniversalDirectMotionRelay.HasActiveClientPredictionLease(406, 7250L, out _),
                    "Prediction lease must expire cleanly after 180 ms.");
            }
            finally
            {
                UniversalDirectMotionRelay.ResetSessionState();
            }
        });

        run("R637_KinematicValidator_SpeedEnvelopeAntiWallhackDoorOpenAndMapExit", () =>
        {
            var walls = new HashSet<IntVec3> { new(12, 0, 10) };
            var slowClosedDoors = new HashSet<IntVec3> { new(10, 0, 12) };
            var lockedDoors = new HashSet<IntVec3> { new(8, 0, 10) };
            var exitCells = new HashSet<IntVec3> { new(0, 0, 10) };

            bool Walkable(IntVec3 c) => !walls.Contains(c);
            (bool HasDoor, bool CanOpen, bool BlocksUntilOpen) InspectDoor(IntVec3 c)
            {
                if (slowClosedDoors.Contains(c)) return (true, true, true);
                if (lockedDoors.Contains(c)) return (true, false, true);
                return (false, false, false);
            }

            float maxStep = UniversalDirectMotionRelay.ComputeMaxAllowedStepDistance(4.6f, 50L);

            // 1. Valid smooth sub-tile move
            var validIntent = new DirectPawnMotionIntent(0, 1, 10.8f, 10.5f, 10, 10, 1, 0f, 0f, DirectMotionFlags.Moving);
            var okEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(10, 0, 10), 10.5f, 10.5f, validIntent, maxStep, 50, 50, Walkable, InspectDoor);
            Require(okEval.Status == KinematicStepStatus.Accepted && MathF.Abs(okEval.AcceptedDrawX - 10.8f) < 0.001f,
                "Smooth sub-tile step on walkable cell must be accepted.");

            // 2. Multi-cell wallhack attempt across wall at (12, 0, 10) from (10, 0, 10) -> (13, 0, 10)
            var wallhackIntent = new DirectPawnMotionIntent(0, 1, 13.5f, 10.5f, 13, 10, 1, 0f, 0f, DirectMotionFlags.Moving);
            var wallEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(10, 0, 10), 10.5f, 10.5f, wallhackIntent, 5.0f, 50, 50, Walkable, InspectDoor);
            Require(wallEval.Status == KinematicStepStatus.BlockedByObstacleOrDoor && wallEval.AcceptedCell == new IntVec3(11, 0, 10),
                $"Wallhack step across (12,0,10) must stop at (11,0,10), got {wallEval.AcceptedCell} ({wallEval.Status}).");

            // 3. Speedhack 40-cell teleport in 50ms must clamp to maxStep envelope
            var speedhackIntent = new DirectPawnMotionIntent(0, 1, 45.5f, 20.5f, 45, 20, 1, 0f, 0f, DirectMotionFlags.Moving);
            var speedEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(10, 0, 20), 10.5f, 20.5f, speedhackIntent, maxStep, 50, 50, Walkable, InspectDoor);
            Require(speedEval.Status == KinematicStepStatus.ClampedToSpeedEnvelope &&
                    speedEval.AcceptedDrawX <= 10.5f + maxStep + 0.01f,
                $"Speedhack jump must be clamped to maxStep ({maxStep}), got DrawX={speedEval.AcceptedDrawX}.");

            // 4. Slow closed door that pawn CAN open triggers TriggeredDoorOpen while holding pre-door cell
            var doorIntent = new DirectPawnMotionIntent(0, 1, 10.5f, 12.2f, 10, 12, 0, 0f, 0f, DirectMotionFlags.Moving | DirectMotionFlags.DoorApproach);
            var doorEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(10, 0, 11), 10.5f, 11.8f, doorIntent, maxStep, 50, 50, Walkable, InspectDoor);
            Require(doorEval.Status == KinematicStepStatus.BlockedByObstacleOrDoor &&
                    doorEval.TriggeredDoorOpen &&
                    doorEval.AcceptedCell == new IntVec3(10, 0, 11),
                "Approaching closed slow door must trigger door opening while holding pre-door cell (10,0,11).");

            // 5. Locked enemy door must NOT trigger door open
            var lockedIntent = new DirectPawnMotionIntent(0, 1, 8.5f, 10.5f, 8, 10, 3, 0f, 0f, DirectMotionFlags.Moving);
            var lockedEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(9, 0, 10), 9.2f, 10.5f, lockedIntent, maxStep, 50, 50, Walkable, InspectDoor);
            Require(lockedEval.Status == KinematicStepStatus.BlockedByObstacleOrDoor && !lockedEval.TriggeredDoorOpen,
                "Unopenable door must block without triggering door open.");

            // 6. Map-edge exit cell with RequestExitMap flag
            var exitIntent = new DirectPawnMotionIntent(0, 1, 0.3f, 10.5f, 0, 10, 3, 0f, 0f, DirectMotionFlags.Moving | DirectMotionFlags.RequestExitMap);
            var exitEval = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(1, 0, 10), 1.2f, 10.5f, exitIntent, maxStep, 50, 50, Walkable, InspectDoor, c => exitCells.Contains(c));
            Require(exitEval.Status == KinematicStepStatus.ExitedMap && exitEval.AcceptedCell == new IntVec3(0, 0, 10),
                "Stepping onto valid map exit cell with RequestExitMap must return ExitedMap.");
        });

        run("R637_DirectCombatAndForcedJobCodec_InputScopeVsBackgroundSimulation", () =>
        {
            var reg = PeerPossessionRegistry.Shared;
            reg.ResetForTest();
            UniversalDirectCombatAndJobRelay.ResetForTest();
            try
            {
                var myPawn = MakePawn(701);
                var otherPeerPawn = MakePawn(702);

                reg.TestIsHostOverride = () => true;
                reg.TestCanControlPeerOverride = _ => true;
                Require(reg.TryClaimPawnOnHost(peerId: 1, pawnId: 701, out _), "Peer 1 claim 701");
                Require(reg.TryClaimPawnOnHost(peerId: 2, pawnId: 702, out _), "Peer 2 claim 702");

                reg.TestIsHostOverride = () => false;
                reg.TestIsClientOverride = () => true;
                reg.TestLocalPeerIdOverride = () => 1;
                UniversalDirectCombatAndJobRelay.TestIsClientOverride = () => true;
                UniversalDirectCombatAndJobRelay.TestIsSpectatorOverride = () => false;

                // Without player input scope (passive frame / background tick), must return false
                Require(!UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(myPawn),
                    "Background simulation frame without player input event must be rejected.");

                // Inside active player input scope: myPawn allowed, otherPeerPawn rejected, spectator rejected
                using (UniversalDirectCombatAndJobRelay.EnterPlayerInputScopeForTest())
                {
                    Require(UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(myPawn),
                        "Local player input on own possessed pawn must be permitted.");
                    Require(!UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(otherPeerPawn),
                        "Local player input must never hijack another peer's possessed pawn.");

                    UniversalDirectCombatAndJobRelay.TestIsSpectatorOverride = () => true;
                    Require(!UniversalDirectCombatAndJobRelay.IsInLocalPlayerInputScope(myPawn),
                        "Spectator peer must never pass IsInLocalPlayerInputScope.");
                    UniversalDirectCombatAndJobRelay.TestIsSpectatorOverride = () => false;
                }

                // Wire round-trips for VerbCast, MeleeAttack, StartForcedJob, EndCurrentJob
                var vc = new DirectVerbCastPayload(1, 701, 9001, -1, "Verb_9001_0", 0, 888, 22, 33, -1, -1, -1, 0x06);
                byte[] vcBytes = UniversalDirectCombatAndJobRelay.EncodeVerbCastPayload(vc);
                Require(UniversalDirectCombatAndJobRelay.TryDecodeCombatPayload(vcBytes, out var op1, out var vcOut, out _) &&
                        op1 == DirectCombatWireOp.VerbCast && vcOut == vc,
                    "DirectVerbCastPayload round-trip mismatch.");

                var ma = new DirectMeleeAttackPayload(1, 701, 889);
                byte[] maBytes = UniversalDirectCombatAndJobRelay.EncodeMeleeAttackPayload(ma);
                Require(UniversalDirectCombatAndJobRelay.TryDecodeCombatPayload(maBytes, out var op2, out _, out var maOut) &&
                        op2 == DirectCombatWireOp.MeleeAttack && maOut == ma,
                    "DirectMeleeAttackPayload round-trip mismatch.");

                byte[] sjBytes = UniversalDirectCombatAndJobRelay.EncodeStartForcedJobPayload(1, 701, true, "Mine", "<job><def>Mine</def></job>");
                Require(UniversalDirectCombatAndJobRelay.TryDecodeJobPayload(sjBytes, out var jOp1, out int jm1, out int jp1, out bool jIgn, out string jDef, out string jXml) &&
                        jOp1 == DirectJobWireOp.StartForcedJob && jm1 == 1 && jp1 == 701 && jIgn && jDef == "Mine" && jXml == "<job><def>Mine</def></job>",
                    "StartForcedJob wire round-trip mismatch.");

                byte[] ejBytes = UniversalDirectCombatAndJobRelay.EncodeEndCurrentJobPayload(1, 701);
                Require(UniversalDirectCombatAndJobRelay.TryDecodeJobPayload(ejBytes, out var jOp2, out int jm2, out int jp2, out _, out _, out _) &&
                        jOp2 == DirectJobWireOp.EndCurrentJob && jm2 == 1 && jp2 == 701,
                    "EndCurrentJob wire round-trip mismatch.");
            }
            finally
            {
                UniversalDirectCombatAndJobRelay.ResetForTest();
                reg.ResetForTest();
            }
        });

        run("R637_ContainerMutationCodec_All7TransactionKindsAndSplitOriginTracking", () =>
        {
            UniversalContainerMutationRelay.ResetForTest();
            try
            {
                foreach (ContainerTxKind kind in Enum.GetValues<ContainerTxKind>())
                {
                    var tx = new ContainerMutationTransaction(
                        Kind: kind,
                        MapId: 3,
                        ActorPawnId: 101,
                        SourceThingId: 5001,
                        SourceDefName: "MealSurvivalPack",
                        SourceWasMapSpawned: kind != ContainerTxKind.TransferBetweenHolders,
                        SourceHolder: new ContainerHolderRef(ContainerHolderKind.PawnCarry, 101, string.Empty),
                        DestHolder: new ContainerHolderRef(ContainerHolderKind.MapThingComp, 900, "CompThingContainer#0"),
                        TargetThingId: 901,
                        CellX: 42,
                        CellZ: 64,
                        RotByte: 2,
                        ModeByte: 1,
                        Count: 15,
                        FlagA: true);

                    byte[] bytes = UniversalContainerMutationRelay.EncodeTransaction(tx);
                    Require(UniversalContainerMutationRelay.TryDecodeTransaction(bytes, out var decoded) && decoded == tx,
                        $"ContainerMutationTransaction round-trip failed for {kind}.");
                }

                var detached = Bare<Thing>();
                detached.thingIDNumber = 99999;
                detached.stackCount = 5;
                var origin = new UniversalContainerMutationRelay.SplitOriginRecord(
                    MapId: 3,
                    SourceThingId: 5001,
                    DefName: "Steel",
                    WasMapSpawned: true,
                    SourceCell: new IntVec3(12, 0, 15),
                    SourceHolder: default,
                    IsFreshClientSplitClone: true);

                UniversalContainerMutationRelay.TrackSplitOriginForTest(detached, origin);
                Require(UniversalContainerMutationRelay.TryGetSplitOrigin(detached, out var found) &&
                        found.SourceThingId == 5001 && found.IsFreshClientSplitClone,
                    "SplitOriginRecord must remain bound to detached split clone.");
            }
            finally
            {
                UniversalContainerMutationRelay.ResetForTest();
            }
        });

        run("R637_PeerPossessionRegistry_MultiPeerIsolationWorldExposeScrubAndDeclarativeBinding", () =>
        {
            var reg = PeerPossessionRegistry.Shared;
            reg.ResetForTest();
            FakePossessionModState.Reset();
            try
            {
                var hostPawn = MakePawn(101);
                var clientPawn = MakePawn(202);
                var pawnsById = new Dictionary<int, Pawn> { [101] = hostPawn, [202] = clientPawn };

                var spec = new StaticPossessionBindingSpec(
                    ProviderId: "FakeAvatarMod",
                    StateType: typeof(FakePossessionModState),
                    AvatarType: typeof(FakePossessionAvatar),
                    AvatarStaticFieldName: nameof(FakePossessionModState.Avatar),
                    AvatarPawnFieldName: nameof(FakePossessionAvatar.pawn),
                    LastAvatarPawnFieldName: nameof(FakePossessionModState.lastAvatarPawn),
                    DrawingGizmosFlagFieldName: nameof(FakePossessionModState.DrawingTopRightGizmos),
                    CameraLockNullableFieldName: nameof(FakePossessionModState.CameraLockPosition),
                    SetAvatarMethodName: nameof(FakePossessionModState.SetAvatar),
                    ClearAvatarMethodName: nameof(FakePossessionModState.ClearAvatar),
                    AvatarTickMethodName: nameof(FakePossessionAvatar.Tick),
                    CleanupPawnMethodName: nameof(FakePossessionModState.CleanupPawnState),
                    SharedPawnSetFieldName: nameof(FakePossessionModState.seekAtWillPawns),
                    ForcedInteractionFieldName: nameof(FakePossessionModState.forcedInteraction),
                    SkipDialogFieldName: nameof(FakePossessionModState.skipDialog));

                var provider = new DeclarativeStaticPossessionProvider(spec, harmony: null);
                reg.RegisterProvider(provider);
                reg.TestPawnResolverOverride = (_, id) => pawnsById.GetValueOrDefault(id);

                byte[]? lastBroadcast = null;
                reg.TestIsHostOverride = () => true;
                reg.TestIsClientOverride = () => false;
                reg.TestCanControlPeerOverride = pid => pid == 1; // Peer 1 can control, Peer 2 is spectator
                reg.TestBroadcastOverride = (_, bytes) => lastBroadcast = bytes;

                // 1. Host (Peer 0) claims 101; Client (Peer 1) claims 202 simultaneously
                FakePossessionModState.SetAvatar(hostPawn);
                Require(reg.TryClaimPawnOnHost(PeerPossessionRegistry.HostPeerId, 101, out _), "Host must claim 101.");
                Require(reg.TryClaimPawnOnHost(1, 202, out _), "Client Peer 1 must claim 202 simultaneously.");
                Require(FakePossessionModState.Avatar?.pawn == hostPawn,
                    "Client Peer 1 claiming 202 on Host must NEVER overwrite Host Peer 0's local Avatar (101)!");

                // 2. Peer 1 cannot steal Host's Pawn 101, and Spectator Peer 2 cannot claim anything
                Require(!reg.TryClaimPawnOnHost(1, 101, out string rej1) && rej1 == "PawnAlreadyPossessedByOtherPeer",
                    "Peer 1 must be blocked from stealing Host's possessed Pawn 101.");
                Require(!reg.TryClaimPawnOnHost(2, 202, out string rej2) && rej2 == "SpectatorCannotPossess",
                    "Spectator Peer 2 must be blocked from claiming any pawn.");

                // 3. Per-peer Host context rotation swaps Avatar to Peer 1's 202 + unmasks DrawingTopRightGizmos, then restores Host's 101
                using (reg.EnterHostPeerContext(peerId: 1, unmaskGizmoQuery: true))
                {
                    Require(FakePossessionModState.Avatar?.pawn == clientPawn,
                        "Inside Peer 1 scope, static Avatar must point to Peer 1's Pawn 202.");
                    Require(FakePossessionModState.DrawingTopRightGizmos,
                        "unmaskGizmoQuery=true must temporarily set DrawingTopRightGizmos=true.");
                }
                Require(FakePossessionModState.Avatar?.pawn == hostPawn && !FakePossessionModState.DrawingTopRightGizmos,
                    "Exiting Peer 1 scope must restore Host Peer 0's Pawn 101 and DrawingTopRightGizmos=false.");

                // 4. TickRemotePeersOnHost ticks Peer 1's Avatar without disturbing Host's Avatar
                reg.TickRemotePeersOnHost();
                Require(FakePossessionModState.Avatar?.pawn == hostPawn, "Host Avatar preserved after remote peer tick.");

                // 5. Shared int set (seekAtWillPawns) sync + World.ExposeData scrub on Mirror Client!
                Require(reg.ToggleSharedIntMemberOnHost(1, nameof(FakePossessionModState.seekAtWillPawns), 303, true),
                    "ToggleSharedIntMemberOnHost must succeed.");
                Require(lastBroadcast != null, "Possession sync broadcast must be emitted.");

                // Switch simulated role to Mirror Client (Peer 1) right after loading World.ExposeData that leaked Host's Pawn 101!
                reg.TestIsHostOverride = () => false;
                reg.TestIsClientOverride = () => true;
                reg.TestLocalPeerIdOverride = () => 1;
                FakePossessionModState.Avatar = new FakePossessionAvatar(hostPawn); // Simulated World.ExposeData PS_Avatar leak!

                reg.HandleSyncOnClient(new CustomModSyncPayload(1L, 1, PeerPossessionRegistry.ChannelPossessionSync, lastBroadcast!));
                Require(FakePossessionModState.Avatar?.pawn == clientPawn,
                    "Client Peer 1 must scrub Host's leaked Pawn 101 and bind strictly to Peer 1's own Pawn 202.");
                Require(FakePossessionModState.seekAtWillPawns.Contains(303),
                    "Client must receive synced seekAtWillPawns set.");

                // Simulate another Mirror Client (Peer 3, possessing nobody) loading the same snapshot with Host's leaked Pawn 101
                reg.TestLocalPeerIdOverride = () => 3;
                FakePossessionModState.Avatar = new FakePossessionAvatar(hostPawn);
                reg.OnClientMirrorWorldLoaded();
                Require(FakePossessionModState.Avatar == null,
                    "Unpossessed Client Peer 3 must scrub Host's leaked World.ExposeData Avatar to null on snapshot load.");
            }
            finally
            {
                FakePossessionModState.Reset();
                reg.ResetForTest();
            }
        });

        run("R637_PossessedInteractionPromptRouting_RoutesToOwningRemotePeerAndAppliesChoice", () =>
        {
            var reg = PeerPossessionRegistry.Shared;
            reg.ResetForTest();
            FakePossessionModState.Reset();
            try
            {
                var hostPawn = MakePawn(101);
                var clientPawn = MakePawn(202);
                var suitorPawn = MakePawn(303);

                var spec = new StaticPossessionBindingSpec(
                    ProviderId: "FakeAvatarMod",
                    StateType: typeof(FakePossessionModState),
                    AvatarType: typeof(FakePossessionAvatar),
                    AvatarStaticFieldName: nameof(FakePossessionModState.Avatar),
                    AvatarPawnFieldName: nameof(FakePossessionAvatar.pawn),
                    ForcedInteractionFieldName: nameof(FakePossessionModState.forcedInteraction),
                    SkipDialogFieldName: nameof(FakePossessionModState.skipDialog));
                var provider = new DeclarativeStaticPossessionProvider(spec, harmony: null);
                reg.RegisterProvider(provider);

                var pawnsMap = new Dictionary<int, Pawn> { [101] = hostPawn, [202] = clientPawn, [303] = suitorPawn };
                reg.TestPawnResolverOverride = (_, id) => pawnsMap.GetValueOrDefault(id);
                reg.TestBroadcastOverride = (_, _) => { };
                reg.TestIsHostOverride = () => true;
                reg.TestCanControlPeerOverride = _ => true;
                Require(reg.TryClaimPawnOnHost(0, 101, out string r0), $"Host claim 101 failed: {r0}");
                Require(reg.TryClaimPawnOnHost(1, 202, out string r1), $"Peer 1 claim 202 failed: {r1}");

                // RomanceAttempt targeting Host's own pawn (Peer 0) stays local on Host (not routed remotely)
                Require(!reg.ShouldRouteInteractionPromptToRemotePeer(suitorPawn, hostPawn, "RomanceAttempt", out int hostOwnerOut),
                    $"Prompt targeting Host Peer 0's own pawn must stay local on Host (ownerOut={hostOwnerOut}, hostId={hostPawn.thingIDNumber}).");

                // RomanceAttempt targeting Peer 1's pawn (202) routes strictly to Peer 1
                Require(reg.ShouldRouteInteractionPromptToRemotePeer(suitorPawn, clientPawn, "RomanceAttempt", out int targetPeer) &&
                        targetPeer == 1,
                    "RomanceAttempt targeting Peer 1's pawn must route to Peer 1.");

                int sentToPeer = -1;
                byte[]? promptWire = null;
                reg.TestSendToPeerOverride = (pid, ch, data) =>
                {
                    if (ch == PeerPossessionRegistry.ChannelPossessionPrompt)
                    {
                        sentToPeer = pid;
                        promptWire = data;
                    }
                };

                Require(reg.TryQueueRemoteInteractionPromptOnHost(1, suitorPawn, clientPawn, "MarriageProposal") &&
                        sentToPeer == 1 && promptWire != null,
                    "Host must queue and send MarriageProposal prompt strictly to Peer 1.");

                Require(PeerPossessionRegistry.TryDecodePromptWire(promptWire!, out var decodedPrompt) &&
                        decodedPrompt.InitiatorPawnId == 303 &&
                        decodedPrompt.RecipientPawnId == 202 &&
                        decodedPrompt.InteractionDefName == "MarriageProposal",
                    "Decoded PossessionPromptWire mismatch.");

                // Verify forced choice scope sets ForceReject (2) + skipDialog=true during execution and restores afterward
                FakeForcedOutcome observedDuringExec = FakeForcedOutcome.None;
                bool observedSkipDuringExec = false;
                provider.ApplyForcedInteractionChoiceScope(2, () =>
                {
                    observedDuringExec = FakePossessionModState.forcedInteraction;
                    observedSkipDuringExec = FakePossessionModState.skipDialog;
                });
                Require(observedDuringExec == FakeForcedOutcome.ForceReject && observedSkipDuringExec,
                    "Choice code 2 must set ForcedInteractionOutcome.ForceReject and skipDialog=true inside scope.");
                Require(FakePossessionModState.forcedInteraction == FakeForcedOutcome.None && !FakePossessionModState.skipDialog,
                    "Forced interaction fields must restore cleanly after scope exit.");
            }
            finally
            {
                FakePossessionModState.Reset();
                reg.ResetForTest();
            }
        });

        run("R637_PerspectiveShiftOptionalAdapter_RegisteredAndRespectsDisableToggle", () =>
        {
            string? prevEnv = Environment.GetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS");
            try
            {
                ModCompatRelayBridge.ResetOptionalAdapterStateForTest();
                var entry = ModCompatRelayBridge.OptionalAdapters.FirstOrDefault(a => a.AdapterId == "PerspectiveShift");
                Require(entry != null &&
                        entry.TargetAssembly == "PerspectiveShift" &&
                        entry.Dependencies.Contains("PeerPossessionRegistry") &&
                        entry.FallbackBehavior.Length > 0 &&
                        !string.IsNullOrWhiteSpace(entry.MigrationCondition),
                    "PerspectiveShift must be registered in ModCompatRelayBridge.OptionalAdapters with complete metadata.");

                int calls = 0;
                ModCompatRelayBridge.SetOptionalAdapterEnabledForTest("PerspectiveShift", false);
                Require(ModCompatRelayBridge.TryApplyOptionalAdapter("PerspectiveShift", targetPresent: true, () => calls++) ==
                        ModCompatRelayBridge.OptionalAdapterState.Disabled && calls == 0,
                    "Disabled PerspectiveShift adapter must skip binding while keeping generic funnels active.");

                ModCompatRelayBridge.SetOptionalAdapterEnabledForTest("PerspectiveShift", true);
                Require(ModCompatRelayBridge.TryApplyOptionalAdapter("PerspectiveShift", targetPresent: true, () => calls++) ==
                        ModCompatRelayBridge.OptionalAdapterState.Active && calls == 1,
                    "Enabled PerspectiveShift adapter must activate cleanly.");
            }
            finally
            {
                Environment.SetEnvironmentVariable("RIMCOOP_DISABLE_ADAPTERS", prevEnv);
                ModCompatRelayBridge.ResetOptionalAdapterStateForTest();
            }
        });

        run("R637_AllHarmonyPatches_ApplyAndJitCleanlyOnNet10CoreClr", () =>
        {
            var harmony = new HarmonyLib.Harmony("rimcoop.r637.offline_jit_audit");
            PeerPossessionRegistry.ApplyAll(harmony);
            UniversalDirectMotionRelay.ApplyAll(harmony);
            UniversalDirectCombatAndJobRelay.ApplyAll(harmony);
            UniversalContainerMutationRelay.ApplyAll(harmony);

            var patched = harmony.GetPatchedMethods().ToList();
            Require(patched.Count >= 14, $"Expected >= 14 R637 Harmony-patched engine methods, got {patched.Count}.");
            foreach (var m in patched)
            {
                Require(!m.IsAbstract, $"Patched method {m.DeclaringType?.FullName}.{m.Name} must never be abstract.");
            }

            // Exercise patched ThingOwner<Thing>.TryAdd directly on .NET 10 CoreCLR to verify dynamic trampoline JIT.
            var dummyOwner = new ThingOwner<Thing>();
            Require(!dummyOwner.TryAdd(null!, canMergeWithExistingStacks: true), "Null TryAdd(Thing,bool) trampoline execution check.");
            Require(dummyOwner.TryAdd(null!, count: 1, canMergeWithExistingStacks: true) == 0, "Null TryAdd(Thing,int,bool) trampoline execution check.");
        });

        run("R637_DevPseudoTranslationAndSnapshotScrub_CrossPeerGizmoMatchAndZeroHostAvatarLeak", () =>
        {
            // 1. Cross-peer DevMode pseudolocalization language key discrimination
            long zhNormal = IntentIdentity.LanguageKey("ChineseSimplified", devPseudoTranslation: false);
            long zhDevPseudo = IntentIdentity.LanguageKey("ChineseSimplified", devPseudoTranslation: true);
            Require(zhNormal != 0 && zhDevPseudo != 0 && zhNormal != zhDevPseudo,
                "Non-default language with DevMode pseudolocalization must produce a distinct LanguageKey.");
            Require(IntentIdentity.Translated(zhDevPseudo, zhNormal),
                "IntentIdentity.Translated must recognize DevMode pseudolocalized vs normal labels on same folderName.");

            Action sharedCallback = static () => { };
            var hostCmd = new Command_Action { defaultLabel = "Inhabit character", action = sharedCallback };
            var clientPseudoCmd = new Command_Action { defaultLabel = "Iƞĥàþìṭ çĥàṟàçṭèṟ", action = sharedCallback };
            long cmdKey = IntentIdentity.CommandKey(clientPseudoCmd);
            Require(cmdKey != 0 && cmdKey == IntentIdentity.CommandKey(hostCmd),
                "Deterministic callback CommandKey must match across pseudolocalized and plain labels.");

            var hostOpt = Bare<FloatMenuOption>();
            hostOpt.action = sharedCallback;
            var clientPseudoOpt = Bare<FloatMenuOption>();
            clientPseudoOpt.action = sharedCallback;
            long optKey = IntentIdentity.OptionKey(clientPseudoOpt);
            Require(optKey != 0 && optKey == IntentIdentity.OptionKey(hostOpt),
                "Deterministic callback OptionKey must match across pseudolocalized and plain labels.");

            // MatchOption uses IntentIdentity.Language for local side; verify Translated(zhDevPseudo, zhNormal) enables key fallback
            long enNormal = IntentIdentity.LanguageKey("English", devPseudoTranslation: false);
            Require(!IntentIdentity.Translated(enNormal, enNormal),
                "Same English language without pseudolocalization must not flag Translated.");

            // 2. Host snapshot scrub scope clears Avatar & lastAvatarPawn during capture and restores afterward
            var reg = PeerPossessionRegistry.Shared;
            reg.ResetForTest();
            FakePossessionModState.Reset();
            try
            {
                var hostPawn = MakePawn(885);
                FakePossessionModState.SetAvatar(hostPawn);
                Require(FakePossessionModState.Avatar?.pawn == hostPawn && FakePossessionModState.lastAvatarPawn == hostPawn,
                    "Precondition: Host Avatar and lastAvatarPawn must point to pawn 885.");

                var spec = new StaticPossessionBindingSpec(
                    ProviderId: "FakeAvatarMod",
                    StateType: typeof(FakePossessionModState),
                    AvatarType: typeof(FakePossessionAvatar),
                    AvatarStaticFieldName: nameof(FakePossessionModState.Avatar),
                    AvatarPawnFieldName: nameof(FakePossessionAvatar.pawn),
                    LastAvatarPawnFieldName: nameof(FakePossessionModState.lastAvatarPawn));
                reg.RegisterProvider(new DeclarativeStaticPossessionProvider(spec, harmony: null));

                using (reg.EnterHostSnapshotScrubScope())
                {
                    Require(FakePossessionModState.Avatar == null && FakePossessionModState.lastAvatarPawn == null,
                        "During Host network snapshot capture, static Avatar and lastAvatarPawn must be scrubbed to null.");
                }

                Require(FakePossessionModState.Avatar?.pawn == hostPawn && FakePossessionModState.lastAvatarPawn == hostPawn,
                    "After Host network snapshot capture finishes, static Avatar and lastAvatarPawn must be restored intact.");
            }
            finally
            {
                FakePossessionModState.Reset();
                reg.ResetForTest();
            }
        });

        run("R637_ClientDoorApproachAndInteractingDoorRelease_ZeroFreezeAtPreDoorThreshold", () =>
        {
            // 1. PackedDoorOffset round-trip across all 8 neighbors + 32-byte wire invariance
            for (int dx = -2; dx <= 2; dx++)
            {
                for (int dz = -2; dz <= 2; dz++)
                {
                    byte packed = UniversalDirectMotionRelay.PackDoorOffset(40, 55, 40 + dx, 55 + dz);
                    Require(packed != 0 &&
                            UniversalDirectMotionRelay.TryUnpackDoorCell(40, 55, packed, out var unpacked) &&
                            unpacked == new IntVec3(40 + dx, 0, 55 + dz),
                        $"PackDoorOffset failed for delta ({dx},{dz}).");
                }
            }
            Require(UniversalDirectMotionRelay.PackDoorOffset(10, 10, 25, 10) == 0,
                "Far door delta must return 0 (no packed offset).");

            byte northDoorPacked = UniversalDirectMotionRelay.PackDoorOffset(10, 11, 10, 12);
            var preDoorIntent = new DirectPawnMotionIntent(
                MapId: 1,
                PawnId: 512,
                DrawX: 10.5f,
                DrawZ: 11.82f,
                CellX: 10,
                CellZ: 11,
                Rot4: 0, // North
                LeanX: 0f,
                LeanZ: 0f,
                Flags: DirectMotionFlags.DoorApproach,
                PackedDoorOffset: northDoorPacked);

            byte[] wire = UniversalDirectMotionRelay.EncodeDirectMotionIntent(preDoorIntent);
            Require(wire.Length == UniversalDirectMotionRelay.WireByteLength, "Wire length must remain fixed 32 bytes.");
            Require(UniversalDirectMotionRelay.TryDecodeDirectMotionIntent(wire, out var decoded) && decoded == preDoorIntent,
                "DirectPawnMotionIntent with PackedDoorOffset must round-trip losslessly.");

            // 2. EvaluateKinematicStep with steps == 0 (pre-door halt where desiredCell == currentCell == (10,0,11))
            // MUST inspect explicit door cell (10,0,12) and return TriggeredDoorOpen = true!
            var inspectedCells = new List<IntVec3>();
            var slowDoorCell = new IntVec3(10, 0, 12);
            float maxStep = UniversalDirectMotionRelay.ComputeMaxAllowedStepDistance(4.6f, 33L);
            var evalExplicit = UniversalDirectMotionRelay.EvaluateKinematicStep(
                currentCell: new IntVec3(10, 0, 11),
                currentDrawX: 10.5f,
                currentDrawZ: 11.75f,
                in preDoorIntent,
                maxStepDistance: maxStep,
                mapSizeX: 50,
                mapSizeZ: 50,
                isWalkable: static _ => true,
                inspectDoor: c =>
                {
                    inspectedCells.Add(c);
                    return c == slowDoorCell ? (true, true, true) : (false, false, false);
                });
            Require(evalExplicit.TriggeredDoorOpen && inspectedCells.Contains(slowDoorCell),
                "Pre-door threshold packet (steps == 0) must inspect packed door cell (10,0,12) and set TriggeredDoorOpen=true.");

            // Also verify facing-cell fallback when DoorApproach flag is set without PackedDoorOffset
            var fallbackIntent = preDoorIntent with { PackedDoorOffset = 0 };
            inspectedCells.Clear();
            var evalFacing = UniversalDirectMotionRelay.EvaluateKinematicStep(
                new IntVec3(10, 0, 11), 10.5f, 11.75f, in fallbackIntent, maxStep, 50, 50,
                static _ => true,
                c =>
                {
                    inspectedCells.Add(c);
                    return c == slowDoorCell ? (true, true, true) : (false, false, false);
                });
            Require(evalFacing.TriggeredDoorOpen && inspectedCells.Contains(slowDoorCell),
                "DoorApproach flag without PackedDoorOffset must probe facing cell and trigger door open.");

            // 3. Client interactingDoor release lifecycle (prevents permanent freeze when TickManager.DoSingleTick is suppressed)
            Require(!DeclarativeStaticPossessionProvider.ShouldReleaseClientInteractingDoor(
                    doorDestroyedOrUnspawned: false, slowsPawns: true, canOpen: true,
                    isOpen: false, ticksTillFullyOpened: 45, pawnToDoorDistSqCells: 1, elapsedWaitMs: 60L),
                "Must hold briefly (<450ms) while waiting for Host openInt=true replication.");
            Require(!DeclarativeStaticPossessionProvider.ShouldReleaseClientInteractingDoor(
                    doorDestroyedOrUnspawned: false, slowsPawns: true, canOpen: true,
                    isOpen: true, ticksTillFullyOpened: 18, pawnToDoorDistSqCells: 1, elapsedWaitMs: 250L),
                "Must hold while slow door is actively sliding open (ticksTillFullyOpened > 0).");
            Require(DeclarativeStaticPossessionProvider.ShouldReleaseClientInteractingDoor(
                    doorDestroyedOrUnspawned: false, slowsPawns: true, canOpen: true,
                    isOpen: true, ticksTillFullyOpened: 0, pawnToDoorDistSqCells: 1, elapsedWaitMs: 750L),
                "Must release immediately once door is open and ticksTillFullyOpened == 0.");
            Require(DeclarativeStaticPossessionProvider.ShouldReleaseClientInteractingDoor(
                    doorDestroyedOrUnspawned: false, slowsPawns: true, canOpen: true,
                    isOpen: false, ticksTillFullyOpened: 45, pawnToDoorDistSqCells: 1, elapsedWaitMs: 500L),
                "Must release after 450ms fallback if openInt never flipped true so pawn can never permanently freeze.");
            Require(DeclarativeStaticPossessionProvider.ShouldReleaseClientInteractingDoor(
                    doorDestroyedOrUnspawned: false, slowsPawns: false, canOpen: true,
                    isOpen: false, ticksTillFullyOpened: 0, pawnToDoorDistSqCells: 1, elapsedWaitMs: 10L),
                "Fast autodoors (!slowsPawns) must never hold interactingDoor.");
        });

        run("R637_AvatarCornerGizmoLayout_WideManaBarAndHeavySpellGridStay100PercentInViewport", () =>
        {
            // Simulate Darcy Walnut's mage loadout: 212px Gizmo_ManaBar + 30 non-shrinkable 75px spell/command gizmos + 4 shrunk abilities
            var widths = new List<float>(31) { 212f };
            for (int i = 0; i < 30; i++)
                widths.Add(75f);

            (float W, float H)[] resolutions = [(1920f, 1080f), (1366f, 768f)];
            foreach (var (sw, sh) in resolutions)
            {
                for (int corner = 0; corner < 4; corner++)
                {
                    var plan = AvatarCornerGizmoLayout.Solve(
                        corner: corner,
                        screenWidth: sw,
                        screenHeight: sh,
                        avatarUiScale: 1.0f,
                        pinnedNeedsCount: 4,
                        regularDesiredWidths: widths,
                        shrunkCount: 4,
                        shrunkSize: 38.5f);

                    Require(plan.ScreenBounds.xMin >= 9.5f && plan.ScreenBounds.xMax <= sw - 9.5f,
                        $"ScreenBounds horizontal overflow at {sw}x{sh} corner={corner}: {plan.ScreenBounds}");
                    Require(plan.ScreenBounds.yMin >= AvatarCornerGizmoLayout.TopHudSafeMargin - 0.5f,
                        $"ScreenBounds top HUD collision at {sw}x{sh} corner={corner}: yMin={plan.ScreenBounds.yMin}");
                    Require(plan.ScreenBounds.yMax <= sh - 47.5f,
                        $"ScreenBounds bottom overflow at {sw}x{sh} corner={corner}: yMax={plan.ScreenBounds.yMax}");

                    // Verify the 212px wide Gizmo_ManaBar (slot 0) keeps its full 212px unscaled width and never overflows right edge!
                    var manaSlot = plan.RegularSlots[0];
                    Require(manaSlot.UnscaledWidth >= 211.5f,
                        $"Wide 212px mana bar was squished to {manaSlot.UnscaledWidth}px at {sw}x{sh} corner={corner}.");

                    if (!plan.RequiresScroll)
                    {
                        for (int i = 0; i < plan.RegularSlots.Count; i++)
                        {
                            var s = plan.RegularSlots[i];
                            float leftPx = s.UnscaledX * plan.EffectiveScale;
                            float rightPx = (s.UnscaledX + s.UnscaledWidth) * plan.EffectiveScale;
                            float topPx = s.UnscaledY * plan.EffectiveScale;
                            float botPx = (s.UnscaledY + s.UnscaledHeight) * plan.EffectiveScale;
                            Require(leftPx >= 9.5f && rightPx <= sw - 9.5f && topPx >= 41.5f && botPx <= sh - 47.5f,
                                $"Slot {i} overflowed screen at {sw}x{sh} corner={corner}: [{leftPx},{topPx}..{rightPx},{botPx}]");
                        }
                    }
                }
            }

            // Extreme 95-gizmo stress test on 1280x720 at 1.25x UI scale -> must activate clipped scroll viewport cleanly inside screen
            var hugeWidths = Enumerable.Repeat(75f, 95).ToList();
            hugeWidths[0] = 212f;
            var scrollPlan = AvatarCornerGizmoLayout.Solve(
                corner: 0,
                screenWidth: 1280f,
                screenHeight: 720f,
                avatarUiScale: 1.25f,
                pinnedNeedsCount: 4,
                regularDesiredWidths: hugeWidths,
                shrunkCount: 0);
            Require(scrollPlan.RequiresScroll &&
                    scrollPlan.ScreenBounds.xMin >= 9.5f &&
                    scrollPlan.ScreenBounds.xMax <= 1270.5f &&
                    scrollPlan.ScreenBounds.yMin >= 41.5f &&
                    scrollPlan.ScreenBounds.yMax <= 720f - (4 * 40f * 1.25f + 45f) - 47.5f,
                $"95-gizmo 720p scroll fallback violated safe viewport bounds: {scrollPlan.ScreenBounds}");

            // Custom dragged top-right status pill clearance (e.g. StatusHudOffsetY = 54, pill height = 26 -> clearance = 88f)
            var pillClearedPlan = AvatarCornerGizmoLayout.Solve(
                corner: 0,
                screenWidth: 2560f,
                screenHeight: 1377.33f,
                avatarUiScale: 1.0f,
                pinnedNeedsCount: 4,
                regularDesiredWidths: widths,
                shrunkCount: 0,
                shrunkSize: 38.5f,
                topHudClearanceY: 88f);
            Require(pillClearedPlan.ScreenBounds.yMin >= 87.5f &&
                    pillClearedPlan.ScreenBounds.xMax <= 2550.5f &&
                    pillClearedPlan.ScreenBounds.yMax <= 1377.33f - 48f - (4 * 40f + 45f) + 0.5f,
                $"Status-pill top clearance failed: {pillClearedPlan.ScreenBounds}");
        });
    }
}
