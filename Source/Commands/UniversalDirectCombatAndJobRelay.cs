using System.Reflection;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop.Commands;

public enum DirectCombatWireOp : byte
{
    VerbCast = 1,
    MeleeAttack = 2
}

public enum DirectJobWireOp : byte
{
    StartForcedJob = 1,
    EndCurrentJob = 2
}

public readonly record struct DirectVerbCastPayload(
    int MapId,
    int CasterPawnId,
    int EquipmentThingId,
    int AbilityId,
    string VerbLoadId,
    int VerbIndex,
    int TargetThingId,
    short TargetCellX,
    short TargetCellZ,
    int DestThingId,
    short DestCellX,
    short DestCellZ,
    byte CastFlags);

public readonly record struct DirectMeleeAttackPayload(
    int MapId,
    int CasterPawnId,
    int TargetThingId);

/// <summary>
/// R637 Funnel 2: Engine-level player-input direct combat and forced-job relay.
/// Strictly separates passive background visual/component ticks (which remain blocked on Mirror Clients)
/// from active local player UI/direct-control input, forwarding player-initiated calls to
/// <see cref="Verb.TryStartCastOn(LocalTargetInfo, LocalTargetInfo, bool, bool, bool, bool)"/>,
/// <see cref="Pawn_MeleeVerbs.TryMeleeAttack"/>,
/// <see cref="Pawn_JobTracker.StartJob"/>, and <see cref="Pawn_JobTracker.EndCurrentJob"/>
/// authoritatively to Host.
/// </summary>
public static class UniversalDirectCombatAndJobRelay
{
    public const string ChannelDirectCombat = "rimcoop.r637.direct_combat";
    public const string ChannelDirectJob = "rimcoop.r637.direct_job";
    public const float MaxDirectMeleeDistanceCells = 2.85f;
    private const long EndJobDedupeWindowMs = 180L;

    private static readonly FieldInfo? JobTrackerPawnField =
        typeof(Pawn_JobTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? MeleeVerbsPawnField =
        typeof(Pawn_MeleeVerbs).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly object Gate = new();
    private static readonly Dictionary<int, (int JobLoadId, long SentAtMs)> LastEndJobSentByPawn = new();
    private static bool _channelsRegistered;
    private static bool _patched;

    [ThreadStatic] private static int _testForceInputScopeDepth;
    [ThreadStatic] private static int _verbPrefixDepth;

    public static Func<bool>? TestIsClientOverride { get; set; }
    public static Func<bool>? TestIsSpectatorOverride { get; set; }
    public static Func<string, byte[], bool>? TestSendToHostOverride { get; set; }

    public static void EnsureChannelsRegistered()
    {
        if (_channelsRegistered) return;
        _channelsRegistered = true;
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelDirectCombat, HandleDirectCombatOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelDirectJob, HandleDirectJobOnHost);
    }

    public static void ApplyAll(Harmony harmony)
    {
        EnsureChannelsRegistered();
        if (_patched) return;
        _patched = true;

        var verbTryStartCast6 = AccessTools.Method(
            typeof(Verb),
            nameof(Verb.TryStartCastOn),
            new[]
            {
                typeof(LocalTargetInfo), typeof(LocalTargetInfo),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool)
            });
        if (verbTryStartCast6 != null)
        {
            harmony.Patch(
                verbTryStartCast6,
                prefix: new HarmonyMethod(typeof(UniversalDirectCombatAndJobRelay), nameof(Verb_TryStartCastOn6_Prefix)) { priority = Priority.First });
        }

        var tryMeleeAttack = AccessTools.Method(
            typeof(Pawn_MeleeVerbs),
            nameof(Pawn_MeleeVerbs.TryMeleeAttack),
            new[] { typeof(Thing), typeof(Verb), typeof(bool) });
        if (tryMeleeAttack != null)
        {
            harmony.Patch(
                tryMeleeAttack,
                prefix: new HarmonyMethod(typeof(UniversalDirectCombatAndJobRelay), nameof(Pawn_MeleeVerbs_TryMeleeAttack_Prefix)) { priority = Priority.First });
        }

        // Run ahead of MirrorClientPatches.BlockJobMutationOnMirror_Prefix (Priority.First = 800) so
        // genuine player-input forced job starts/cancellations forward to Host while still returning false locally.
        const int PreBlockPriority = Priority.First + 100;
        foreach (var method in typeof(Pawn_JobTracker).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.Name == nameof(Pawn_JobTracker.StartJob))
            {
                var parms = method.GetParameters();
                if (parms.Length >= 2 && parms[0].ParameterType == typeof(Job) && parms[1].ParameterType == typeof(JobCondition))
                {
                    harmony.Patch(
                        method,
                        prefix: new HarmonyMethod(typeof(UniversalDirectCombatAndJobRelay), nameof(Pawn_JobTracker_StartJob_Prefix)) { priority = PreBlockPriority });
                }
            }
            else if (method.Name == nameof(Pawn_JobTracker.EndCurrentJob))
            {
                var parms = method.GetParameters();
                if (parms.Length >= 1 && parms[0].ParameterType == typeof(JobCondition))
                {
                    harmony.Patch(
                        method,
                        prefix: new HarmonyMethod(typeof(UniversalDirectCombatAndJobRelay), nameof(Pawn_JobTracker_EndCurrentJob_Prefix)) { priority = PreBlockPriority });
                }
            }
        }
    }

    public static void ResetSessionState()
    {
        lock (Gate)
            LastEndJobSentByPawn.Clear();
    }

    internal static void ResetForTest()
    {
        ResetSessionState();
        TestIsClientOverride = null;
        TestIsSpectatorOverride = null;
        TestSendToHostOverride = null;
    }

    public static IDisposable EnterPlayerInputScopeForTest() => new TestInputScope();

    private sealed class TestInputScope : IDisposable
    {
        private bool _disposed;
        public TestInputScope() => _testForceInputScopeDepth++;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _testForceInputScopeDepth = Math.Max(0, _testForceInputScopeDepth - 1);
        }
    }

    // ==================== 1. Input vs. Background Simulation Discrimination ====================

    public static bool IsInAnyLocalPlayerOrModWindowInputScope()
    {
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient) return false;
        if (TestIsSpectatorOverride?.Invoke() ?? CoopPresenceManager.IsLocalSpectator)
            return false;
        if (_testForceInputScopeDepth > 0)
            return true;
        if (MirrorSyncRuntime.IsApplyingRemote ||
            ClientAnimationDriver.IsRunningMirrorVisualCompTick ||
            MirrorWorldBootstrap.IsMirrorWorldLoading)
        {
            return false;
        }
        if (TestIsClientOverride == null && !MirrorWorldBootstrap.IsMirrorWorldReady)
            return false;
        if (UniversalWindowSideEffectRelay.ActiveModWindowForTest != null)
            return true;

        var ev = Event.current;
        if (ev != null && ev.type is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.KeyUp)
            return true;

        return UniversalDirectMotionRelay.IsInDirectControlUpdateScope &&
               !MirrorClientPatches.IsRunningMirrorModComponentUpdate;
    }

    public static bool IsInLocalPlayerInputScope(Pawn? pawn)
    {
        if (pawn == null || !IsInAnyLocalPlayerOrModWindowInputScope())
            return false;

        int localPeer = PeerPossessionRegistry.Shared.EffectiveLocalPeerId;
        if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(pawn.thingIDNumber, localPeer))
            return false;

        if (_testForceInputScopeDepth > 0)
            return true;

        var ev = Event.current;
        if (ev != null && ev.type is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.KeyUp)
            return true;

        // Outside OnGUI events (i.e. inside Root_Play.Update), only allow direct job cancellation/actions
        // for the pawn explicitly possessed by this local client.
        return UniversalDirectMotionRelay.IsInDirectControlUpdateScope &&
               !MirrorClientPatches.IsRunningMirrorModComponentUpdate &&
               PeerPossessionRegistry.Shared.IsLocallyPossessed(pawn.thingIDNumber);
    }

    // ==================== 2. Wire Codecs ====================

    public static byte[] EncodeVerbCastPayload(in DirectVerbCastPayload p)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)DirectCombatWireOp.VerbCast);
        w.Write(p.MapId);
        w.Write(p.CasterPawnId);
        w.Write(p.EquipmentThingId);
        w.Write(p.AbilityId);
        w.Write(p.VerbLoadId ?? string.Empty);
        w.Write(p.VerbIndex);
        w.Write(p.TargetThingId);
        w.Write(p.TargetCellX);
        w.Write(p.TargetCellZ);
        w.Write(p.DestThingId);
        w.Write(p.DestCellX);
        w.Write(p.DestCellZ);
        w.Write(p.CastFlags);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeMeleeAttackPayload(in DirectMeleeAttackPayload p)
    {
        var buf = new byte[14];
        buf[0] = 1;
        buf[1] = (byte)DirectCombatWireOp.MeleeAttack;
        BitConverter.TryWriteBytes(buf.AsSpan(2, 4), p.MapId);
        BitConverter.TryWriteBytes(buf.AsSpan(6, 4), p.CasterPawnId);
        BitConverter.TryWriteBytes(buf.AsSpan(10, 4), p.TargetThingId);
        return buf;
    }

    public static bool TryDecodeCombatPayload(
        byte[] data,
        out DirectCombatWireOp op,
        out DirectVerbCastPayload verbCast,
        out DirectMeleeAttackPayload melee)
    {
        op = default;
        verbCast = default;
        melee = default;
        if (data == null || data.Length < 14 || data[0] != 1)
            return false;

        op = (DirectCombatWireOp)data[1];
        try
        {
            if (op == DirectCombatWireOp.MeleeAttack)
            {
                if (data.Length != 14) return false;
                int mapId = BitConverter.ToInt32(data, 2);
                int casterId = BitConverter.ToInt32(data, 6);
                int targetId = BitConverter.ToInt32(data, 10);
                if (mapId < 0 || casterId < 0 || targetId < 0) return false;
                melee = new DirectMeleeAttackPayload(mapId, casterId, targetId);
                return true;
            }
            if (op == DirectCombatWireOp.VerbCast)
            {
                using var ms = new MemoryStream(data, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                _ = r.ReadByte();
                int mapId = r.ReadInt32();
                int casterId = r.ReadInt32();
                int eqId = r.ReadInt32();
                int abId = r.ReadInt32();
                string verbLoadId = r.ReadString();
                int verbIdx = r.ReadInt32();
                int targThingId = r.ReadInt32();
                short targX = r.ReadInt16();
                short targZ = r.ReadInt16();
                int destThingId = r.ReadInt32();
                short destX = r.ReadInt16();
                short destZ = r.ReadInt16();
                byte flags = r.ReadByte();
                if (mapId < 0 || casterId < 0 || verbLoadId.Length > 128)
                    return false;
                verbCast = new DirectVerbCastPayload(
                    mapId, casterId, eqId, abId, verbLoadId, verbIdx,
                    targThingId, targX, targZ, destThingId, destX, destZ, flags);
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    public static byte[] EncodeStartForcedJobPayload(int mapId, int pawnId, bool ignoreDesignations, string jobDefName, string jobXml)
    {
        using var ms = new MemoryStream(256 + (jobXml?.Length ?? 0));
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1);
        w.Write((byte)DirectJobWireOp.StartForcedJob);
        w.Write(mapId);
        w.Write(pawnId);
        w.Write(ignoreDesignations);
        w.Write(jobDefName ?? string.Empty);
        w.Write(jobXml ?? string.Empty);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] EncodeEndCurrentJobPayload(int mapId, int pawnId)
    {
        var buf = new byte[10];
        buf[0] = 1;
        buf[1] = (byte)DirectJobWireOp.EndCurrentJob;
        BitConverter.TryWriteBytes(buf.AsSpan(2, 4), mapId);
        BitConverter.TryWriteBytes(buf.AsSpan(6, 4), pawnId);
        return buf;
    }

    public static bool TryDecodeJobPayload(
        byte[] data,
        out DirectJobWireOp op,
        out int mapId,
        out int pawnId,
        out bool ignoreDesignations,
        out string jobDefName,
        out string jobXml)
    {
        op = default;
        mapId = -1;
        pawnId = -1;
        ignoreDesignations = false;
        jobDefName = string.Empty;
        jobXml = string.Empty;
        if (data == null || data.Length < 10 || data[0] != 1)
            return false;

        op = (DirectJobWireOp)data[1];
        try
        {
            if (op == DirectJobWireOp.EndCurrentJob)
            {
                if (data.Length != 10) return false;
                mapId = BitConverter.ToInt32(data, 2);
                pawnId = BitConverter.ToInt32(data, 6);
                return mapId >= 0 && pawnId >= 0;
            }
            if (op == DirectJobWireOp.StartForcedJob)
            {
                using var ms = new MemoryStream(data, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                _ = r.ReadByte();
                _ = r.ReadByte();
                mapId = r.ReadInt32();
                pawnId = r.ReadInt32();
                ignoreDesignations = r.ReadBoolean();
                jobDefName = r.ReadString();
                jobXml = r.ReadString();
                if (mapId < 0 || pawnId < 0 || string.IsNullOrEmpty(jobDefName) || string.IsNullOrEmpty(jobXml))
                    return false;
                if (Encoding.UTF8.GetByteCount(jobXml) > ColonyStateProtocol.MaxXmlBytes)
                    return false;
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    // ==================== 3. Client Harmony Prefixes ====================

    private static bool Verb_TryStartCastOn6_Prefix(
        Verb __instance,
        LocalTargetInfo castTarg,
        LocalTargetInfo destTarg,
        bool surpriseAttack,
        bool canHitNonTargetPawns,
        bool preventFriendlyFire,
        bool nonInterruptingSelfCast,
        ref bool __result)
    {
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        if (_verbPrefixDepth > 0)
            return false;

        Pawn? caster = __instance?.CasterPawn;
        if (caster == null)
            return true;

        // Never execute local projectile spawns or warmup stances on Mirror Clients.
        __result = false;
        if (!IsInLocalPlayerInputScope(caster) || !caster.Spawned || caster.Map == null || !ColonyStateSync.CanPlayerOrderPawn(caster))
            return false;
        if (!castTarg.IsValid)
            return false;

        _verbPrefixDepth++;
        try
        {
            int eqId = __instance!.EquipmentSource?.thingIDNumber ?? -1;
            int abilityId = (__instance is IAbilityVerb av && av.Ability != null) ? av.Ability.Id : -1;
            string verbLoadId = __instance.loadID ?? string.Empty;
            int verbIdx = FindVerbIndexOnPawn(caster, __instance);

            byte flags = 0;
            if (surpriseAttack) flags |= 1 << 0;
            if (canHitNonTargetPawns) flags |= 1 << 1;
            if (preventFriendlyFire) flags |= 1 << 2;
            if (nonInterruptingSelfCast) flags |= 1 << 3;
            if (destTarg.IsValid) flags |= 1 << 4;

            var payload = new DirectVerbCastPayload(
                caster.Map.uniqueID,
                caster.thingIDNumber,
                eqId,
                abilityId,
                verbLoadId,
                verbIdx,
                castTarg.HasThing ? castTarg.Thing.thingIDNumber : -1,
                (short)castTarg.Cell.x,
                (short)castTarg.Cell.z,
                destTarg.HasThing ? destTarg.Thing.thingIDNumber : -1,
                (short)(destTarg.IsValid ? destTarg.Cell.x : -1),
                (short)(destTarg.IsValid ? destTarg.Cell.z : -1),
                flags);

            __result = SendToHost(ChannelDirectCombat, EncodeVerbCastPayload(payload));
        }
        finally
        {
            _verbPrefixDepth--;
        }
        return false;
    }

    private static bool Pawn_MeleeVerbs_TryMeleeAttack_Prefix(
        Pawn_MeleeVerbs __instance,
        Thing? target,
        ref bool __result)
    {
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        __result = false;
        Pawn? caster = MeleeVerbsPawnField?.GetValue(__instance) as Pawn;
        if (caster == null || target == null || !caster.Spawned || caster.Map == null || !target.Spawned)
            return false;
        if (!IsInLocalPlayerInputScope(caster) || !ColonyStateSync.CanPlayerOrderPawn(caster))
            return false;

        var payload = new DirectMeleeAttackPayload(caster.Map.uniqueID, caster.thingIDNumber, target.thingIDNumber);
        __result = SendToHost(ChannelDirectCombat, EncodeMeleeAttackPayload(payload));
        return false;
    }

    private static bool Pawn_JobTracker_StartJob_Prefix(
        Pawn_JobTracker __instance,
        Job? newJob,
        JobCondition lastJobEndCondition)
    {
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        Pawn? pawn = JobTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || newJob?.def == null || !pawn.Spawned || pawn.Map == null)
            return false;
        if (lastJobEndCondition is not (JobCondition.InterruptForced or JobCondition.InterruptOptional))
            return false;
        if (!IsInLocalPlayerInputScope(pawn) || !ColonyStateSync.CanPlayerOrderPawn(pawn))
            return false;
        if (!MirrorInteractionGuard.ShouldAllowClientOrderedJob(pawn, newJob) ||
            !ColonyStateSync.IsValidOrderedJobForPawn(pawn, newJob))
        {
            return false;
        }
        if (!ThingScribeSerializer.TrySerializeJob(newJob, out string jobXml))
            return false;

        _ = SendToHost(
            ChannelDirectJob,
            EncodeStartForcedJobPayload(pawn.Map.uniqueID, pawn.thingIDNumber, newJob.ignoreDesignations, newJob.def.defName, jobXml));
        return false;
    }

    private static bool Pawn_JobTracker_EndCurrentJob_Prefix(
        Pawn_JobTracker __instance,
        JobCondition condition)
    {
        bool isClient = TestIsClientOverride?.Invoke() ?? MirrorWorldBootstrap.IsCurrentGameMirror;
        if (!isClient || MirrorSyncRuntime.IsApplyingRemote)
            return true;

        Pawn? pawn = JobTrackerPawnField?.GetValue(__instance) as Pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || condition != JobCondition.InterruptForced)
            return false;
        if (pawn.CurJob == null || !IsInLocalPlayerInputScope(pawn) || !ColonyStateSync.CanPlayerOrderPawn(pawn))
            return false;

        // Only forward EndCurrentJob for the pawn actively inhabited or selected by this local player
        // (never for collateral bystander reservation-clearing loops).
        bool isDirectSubject = PeerPossessionRegistry.Shared.IsLocallyPossessed(pawn.thingIDNumber) ||
                               _testForceInputScopeDepth > 0 ||
                               (Find.Selector != null && Find.Selector.IsSelected(pawn));
        if (!isDirectSubject)
            return false;

        long nowMs = Environment.TickCount64;
        int curJobId = pawn.CurJob.loadID;
        lock (Gate)
        {
            if (LastEndJobSentByPawn.TryGetValue(pawn.thingIDNumber, out var prev) &&
                prev.JobLoadId == curJobId &&
                nowMs - prev.SentAtMs < EndJobDedupeWindowMs)
            {
                return false;
            }
            LastEndJobSentByPawn[pawn.thingIDNumber] = (curJobId, nowMs);
        }

        _ = SendToHost(ChannelDirectJob, EncodeEndCurrentJobPayload(pawn.Map.uniqueID, pawn.thingIDNumber));
        return false;
    }

    // ==================== 4. Host Authoritative Execution ====================

    internal static void HandleDirectCombatOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || peerId <= 0 || packet.Data == null)
            return;
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId))
            return;
        if (!TryDecodeCombatPayload(packet.Data, out var op, out var verbCast, out var melee))
            return;

        if (op == DirectCombatWireOp.MeleeAttack)
        {
            ExecuteMeleeAttackOnHost(peerId, melee);
        }
        else if (op == DirectCombatWireOp.VerbCast)
        {
            ExecuteVerbCastOnHost(peerId, verbCast);
        }
    }

    private static void ExecuteMeleeAttackOnHost(int peerId, in DirectMeleeAttackPayload p)
    {
        if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(p.CasterPawnId, peerId))
            return;
        Map? map = EntityLookup.FindMap(p.MapId);
        if (map == null || map.Disposed) return;

        if (EntityLookup.FindThingOnMap(map, p.CasterPawnId) is not Pawn caster ||
            !caster.Spawned || caster.Dead || caster.Downed || caster.InMentalState ||
            !ColonyStateSync.CanPlayerOrderPawn(caster) ||
            !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, caster))
        {
            return;
        }
        if (caster.WorkTagIsDisabled(WorkTags.Violent) || caster.stances?.curStance is Stance_Busy)
            return;

        Thing? target = EntityLookup.FindThingOnMap(map, p.TargetThingId);
        if (target == null || !target.Spawned || target.Map != map || target == caster)
            return;
        if (!MirrorInteractionGuard.CanPeerTargetOnHost(peerId, map.uniqueID, target.Position.x, target.Position.z, target.thingIDNumber))
            return;
        if (caster.Position.DistanceTo(target.Position) > MaxDirectMeleeDistanceCells)
            return;

        using (PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId))
        {
            FaceTowards(caster, target.DrawPos);
            caster.meleeVerbs?.TryMeleeAttack(target);
        }
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static void ExecuteVerbCastOnHost(int peerId, in DirectVerbCastPayload p)
    {
        if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(p.CasterPawnId, peerId))
            return;
        Map? map = EntityLookup.FindMap(p.MapId);
        if (map == null || map.Disposed) return;

        if (EntityLookup.FindThingOnMap(map, p.CasterPawnId) is not Pawn caster ||
            !caster.Spawned || caster.Dead || caster.Downed || caster.InMentalState ||
            !ColonyStateSync.CanPlayerOrderPawn(caster) ||
            !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, caster))
        {
            return;
        }
        if (caster.stances?.curStance is Stance_Busy)
            return;

        LocalTargetInfo castTarget;
        if (p.TargetThingId >= 0)
        {
            Thing? t = EntityLookup.FindThingOnMap(map, p.TargetThingId);
            if (t == null || !t.Spawned || t.Map != map) return;
            castTarget = new LocalTargetInfo(t);
        }
        else
        {
            var c = new IntVec3(p.TargetCellX, 0, p.TargetCellZ);
            if (!c.InBounds(map)) return;
            castTarget = new LocalTargetInfo(c);
        }

        if (!MirrorInteractionGuard.CanPeerTargetOnHost(
                peerId,
                map.uniqueID,
                castTarget.Cell.x,
                castTarget.Cell.z,
                castTarget.HasThing ? castTarget.Thing.thingIDNumber : -1))
        {
            return;
        }

        LocalTargetInfo destTarget = LocalTargetInfo.Invalid;
        if ((p.CastFlags & (1 << 4)) != 0)
        {
            if (p.DestThingId >= 0 && EntityLookup.FindThingOnMap(map, p.DestThingId) is { Spawned: true } dt && dt.Map == map)
            {
                destTarget = new LocalTargetInfo(dt);
            }
            else
            {
                var dc = new IntVec3(p.DestCellX, 0, p.DestCellZ);
                if (dc.InBounds(map))
                    destTarget = new LocalTargetInfo(dc);
            }
        }

        using (PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId))
        {
            Verb? verb = ResolveHostVerb(caster, p, castTarget);
            if (verb == null || !verb.Available())
                return;
            if (!verb.verbProps.IsMeleeAttack && caster.WorkTagIsDisabled(WorkTags.Shooting))
                return;
            if (caster.WorkTagIsDisabled(WorkTags.Violent) && verb.HarmsHealth())
                return;
            if (!verb.CanHitTarget(castTarget))
                return;

            Vector3 targetPos = castTarget.HasThing ? castTarget.Thing.DrawPos : castTarget.Cell.ToVector3Shifted();
            FaceTowards(caster, targetPos);
            verb.TryStartCastOn(
                castTarget,
                destTarget,
                surpriseAttack: false,
                canHitNonTargetPawns: (p.CastFlags & (1 << 1)) != 0,
                preventFriendlyFire: (p.CastFlags & (1 << 2)) != 0,
                nonInterruptingSelfCast: (p.CastFlags & (1 << 3)) != 0);
        }
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    internal static void HandleDirectJobOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimCoopSession.IsHost || peerId <= 0 || packet.Data == null)
            return;
        if (!PeerPermissionManager.Shared.CanControl(peerId) || !MirrorWorldBootstrap.CanControl(peerId))
            return;
        if (!TryDecodeJobPayload(packet.Data, out var op, out int mapId, out int pawnId, out bool ignoreDesignations, out _, out string jobXml))
            return;
        if (PeerPossessionRegistry.Shared.IsPossessedByOtherPeer(pawnId, peerId))
            return;

        Map? map = EntityLookup.FindMap(mapId);
        if (map == null || map.Disposed) return;

        if (EntityLookup.FindThingOnMap(map, pawnId) is not Pawn pawn ||
            !pawn.Spawned || pawn.Dead || pawn.jobs == null ||
            !ColonyStateSync.CanPlayerOrderPawn(pawn) ||
            !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peerId, pawn))
        {
            return;
        }

        using (PeerPossessionRegistry.Shared.EnterHostPeerContext(peerId))
        {
            if (op == DirectJobWireOp.EndCurrentJob)
            {
                if (pawn.CurJob != null && pawn.CurJob.def?.playerInterruptible != false)
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                return;
            }

            if (op == DirectJobWireOp.StartForcedJob)
            {
                if (!ThingScribeSerializer.TryDeserializeJob(jobXml, map, out var hostJob) ||
                    hostJob == null ||
                    !ColonyStateSync.IsValidOrderedJobForPawn(pawn, hostJob))
                {
                    return;
                }
                if (Find.UniqueIDsManager != null)
                    hostJob.loadID = Find.UniqueIDsManager.GetNextJobID();
                if (ignoreDesignations)
                    hostJob.ignoreDesignations = true;
                hostJob.playerForced = true;

                if (hostJob.targetA.HasThing && hostJob.targetA.Thing is { Spawned: true } targetThing)
                {
                    ReleaseNonPossessedReservationsForForcedTarget(map, pawn, targetThing);
                }

                pawn.jobs.StartJob(hostJob, JobCondition.InterruptForced, jobGiver: null, resumeCurJobAfterwards: false, cancelBusyStances: true);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
            }
        }
    }

    private static void ReleaseNonPossessedReservationsForForcedTarget(Map map, Pawn actor, Thing target)
    {
        if (map.reservationManager == null) return;
        var reservers = new HashSet<Pawn>();
        map.reservationManager.ReserversOf(target, reservers);
        foreach (var r in reservers)
        {
            if (r == null || r == actor || PeerPossessionRegistry.Shared.IsPossessedByAnyPeer(r.thingIDNumber))
                continue;
            r.jobs?.EndCurrentJob(JobCondition.InterruptForced);
            map.reservationManager.ReleaseClaimedBy(r, r.CurJob);
        }
    }

    private static void FaceTowards(Pawn pawn, Vector3 targetPos)
    {
        Vector3 delta = targetPos - pawn.DrawPos;
        delta.y = 0f;
        if (delta.sqrMagnitude > 0.01f)
        {
            float angle = Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg;
            while (angle < 0f) angle += 360f;
            while (angle >= 360f) angle -= 360f;
            pawn.Rotation = Rot4.FromAngleFlat(angle);
        }
    }

    private static int FindVerbIndexOnPawn(Pawn caster, Verb verb)
    {
        var all = CollectCandidateVerbs(caster);
        for (int i = 0; i < all.Count; i++)
        {
            if (ReferenceEquals(all[i], verb))
                return i;
        }
        return -1;
    }

    private static Verb? ResolveHostVerb(Pawn caster, in DirectVerbCastPayload p, LocalTargetInfo target)
    {
        if (p.AbilityId >= 0 && caster.abilities?.abilities != null)
        {
            for (int i = 0; i < caster.abilities.abilities.Count; i++)
            {
                var ab = caster.abilities.abilities[i];
                if (ab != null && ab.Id == p.AbilityId && ab.verb != null)
                    return ab.verb;
            }
        }

        var candidates = CollectCandidateVerbs(caster);
        if (!string.IsNullOrEmpty(p.VerbLoadId))
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (string.Equals(candidates[i].loadID, p.VerbLoadId, StringComparison.Ordinal))
                    return candidates[i];
            }
        }

        if (p.EquipmentThingId >= 0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].EquipmentSource?.thingIDNumber == p.EquipmentThingId)
                    return candidates[i];
            }
        }

        if (p.VerbIndex >= 0 && p.VerbIndex < candidates.Count)
            return candidates[p.VerbIndex];

        return caster.TryGetAttackVerb(target.Thing, allowManualCastWeapons: true);
    }

    private static List<Verb> CollectCandidateVerbs(Pawn caster)
    {
        var list = new List<Verb>(8);
        var eqVerbs = caster.equipment?.AllEquipmentVerbs;
        if (eqVerbs != null)
        {
            foreach (var v in eqVerbs)
            {
                if (v != null && !list.Contains(v))
                    list.Add(v);
            }
        }
        var innate = caster.VerbTracker?.AllVerbs;
        if (innate != null)
        {
            for (int i = 0; i < innate.Count; i++)
            {
                var v = innate[i];
                if (v != null && !list.Contains(v))
                    list.Add(v);
            }
        }
        var abilities = caster.abilities?.abilities;
        if (abilities != null)
        {
            for (int i = 0; i < abilities.Count; i++)
            {
                var v = abilities[i]?.verb;
                if (v != null && !list.Contains(v))
                    list.Add(v);
            }
        }
        return list;
    }

    private static bool SendToHost(string channel, byte[] data)
    {
        if (TestSendToHostOverride != null)
            return TestSendToHostOverride(channel, data);
        return CommandSessionBridge.SendCustomModToHost(channel, data);
    }
}
