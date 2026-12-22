using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using RimCoop.Core;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Sync;

[Flags]
public enum IntegrityMismatchFlags : byte
{
    None = 0,
    MissingOnClient = 1 << 0,
    ExtraGhostOnClient = 1 << 1,
    DefMismatch = 1 << 2,
    PawnHoldingDrift = 1 << 3,
    PawnHealthDrift = 1 << 4,
    ComponentValueDrift = 1 << 5,
    ReferenceDrift = 1 << 6
}

public enum StateIntegrityWireKind : byte
{
    ProbeRequest = 1,
    DigestReport = 2,
    RepairBatch = 3
}

public readonly record struct EntityIntegrityDigest(
    int ThingId,
    string DefName,
    bool IsPawn,
    ulong HoldingHash,
    ulong HealthHash,
    ulong CompValueHash,
    ulong ReferenceHash);

public sealed record SectorProbeRequest(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long RequiredStateSeq,
    bool IsReverify);

public sealed record SectorDigestReport(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long AppliedStateSeq,
    bool IsReverify,
    IReadOnlyList<EntityIntegrityDigest> Entities,
    IReadOnlySet<int>? SuppressedLocalThingIds = null);

public readonly record struct EntityIntegrityDiff(
    int ThingId,
    string HostDefName,
    IntegrityMismatchFlags Flags,
    Thing? HostThing);

/// <summary>
/// T2-01: Sector-partitioned proactive Host/Client state integrity reconciler.
/// Compares stable Pawn holdings (inventory/equipment/apparel/carry), Pawn health (Dead/Downed/Hediffs),
/// Building/ThingWithComps stable component values (keyed via ComponentIdentity), and cross-references,
/// while strictly excluding pure animations, camera, local UI fields, inspect-suppressed edits, and in-flight unapplied sequences.
/// </summary>
public sealed class SectorIntegrityReconciler
{
    public const int GridDim = 4;
    public const int SectorCount = GridDim * GridDim; // 16 spatial sectors (0..15); -1 means full map
    public const int AllSectorsIndex = -1;
    public const long DefaultSectorProbeIntervalMs = 250;
    public const long MaxDeferredProbeWaitMs = 1_500;
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private static readonly Dictionary<Type, FieldInfo[]> CompDigestFieldsCache = new();
    private static readonly object FieldCacheGate = new();
    private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
    private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];
    private static long _unpersistedRuntimeFieldsExcluded;
    private static long _tickAccumulatorFieldsExcluded;

    static SectorIntegrityReconciler()
    {
        var opFields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < opFields.Length; i++)
        {
            if (opFields[i].GetValue(null) is not OpCode op)
                continue;
            ushort val = (ushort)op.Value;
            if (val < 0x100)
                SingleByteOpCodes[val] = op;
            else if ((val & 0xFF00) == 0xFE00)
                MultiByteOpCodes[val & 0xFF] = op;
        }
    }

    public static long UnpersistedRuntimeFieldsExcluded => Interlocked.Read(ref _unpersistedRuntimeFieldsExcluded);
    public static long TickAccumulatorFieldsExcluded => Interlocked.Read(ref _tickAccumulatorFieldsExcluded);
    internal static FieldInfo[] GetPersistedDigestFields(Type compType) => GetDigestFields(compType);

    private readonly Dictionary<(int MapId, int ThingId), long> _hostEntityMutationSeq = new();
    private readonly Dictionary<int, int> _hostSectorCursorByMap = new();
    private long _lastHostProbeMs;

    private SectorProbeRequest? _clientDeferredProbe;
    private long _clientDeferredAtMs;

    public static SectorIntegrityReconciler Shared { get; } = new();

    public long ProbesSent { get; private set; }
    public long ReportsEvaluated { get; private set; }
    public long MismatchesDetected { get; private set; }
    public long SkippedInFlightEntities { get; private set; }
    public long DeferredInFlightProbes { get; private set; }
    public double LastScanDurationMs { get; private set; }
    public long TotalWireBytes { get; private set; }

    public void Reset()
    {
        _hostEntityMutationSeq.Clear();
        _hostSectorCursorByMap.Clear();
        _lastHostProbeMs = 0;
        _clientDeferredProbe = null;
        _clientDeferredAtMs = 0;
        ProbesSent = 0;
        ReportsEvaluated = 0;
        MismatchesDetected = 0;
        SkippedInFlightEntities = 0;
        DeferredInFlightProbes = 0;
        LastScanDurationMs = 0;
        TotalWireBytes = 0;
    }

    public void ClearClientState()
    {
        _clientDeferredProbe = null;
        _clientDeferredAtMs = 0;
    }

    public void NotifyMapRemoved(int mapId)
    {
        _hostSectorCursorByMap.Remove(mapId);
        if (_clientDeferredProbe is { } pending && pending.MapId == mapId)
            _clientDeferredProbe = null;
        if (_hostEntityMutationSeq.Count > 0)
        {
            List<(int MapId, int ThingId)>? remove = null;
            foreach (var key in _hostEntityMutationSeq.Keys)
            {
                if (key.MapId == mapId)
                    (remove ??= new()).Add(key);
            }
            if (remove != null)
            {
                for (int i = 0; i < remove.Count; i++)
                    _hostEntityMutationSeq.Remove(remove[i]);
            }
        }
    }

    public void RecordAuthoritativeEntityMutation(int mapId, int thingId, long stateSeq)
    {
        if (mapId < 0 || thingId < 0 || stateSeq <= 0) return;
        _hostEntityMutationSeq[(mapId, thingId)] = stateSeq;
    }

    public long GetEntityMutationSeq(int mapId, int thingId) =>
        _hostEntityMutationSeq.TryGetValue((mapId, thingId), out long seq) ? seq : 0;

    public static int ComputeSectorIndex(Map map, IntVec3 pos)
    {
        int w = Math.Max(1, map.Size.x);
        int h = Math.Max(1, map.Size.z);
        int sx = Math.Clamp(pos.x * GridDim / w, 0, GridDim - 1);
        int sz = Math.Clamp(pos.z * GridDim / h, 0, GridDim - 1);
        return sz * GridDim + sx;
    }

    public static bool IsEligibleIntegrityEntity(Thing? thing)
    {
        if (thing == null || thing.Destroyed || !thing.Spawned || !HostSyncPublisher.IsSyncableThing(thing))
            return false;
        if (thing is Pawn)
            return true;
        if (thing.def?.saveCompressible == true && thing is not ThingWithComps { AllComps.Count: > 0 })
            return false;
        return thing is Building or ThingWithComps { AllComps.Count: > 0 };
    }

    public List<EntityIntegrityDigest> CaptureSectorDigests(
        Map? map,
        int sectorIndex,
        Func<int, bool>? isLocallySuppressed = null,
        HashSet<int>? suppressedOut = null)
    {
        var list = new List<EntityIntegrityDigest>();
        if (map == null || map.Disposed || map.listerThings?.AllThings is not { } allThings)
            return list;

        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < allThings.Count; i++)
        {
            var thing = allThings[i];
            if (!IsEligibleIntegrityEntity(thing))
                continue;
            if (sectorIndex != AllSectorsIndex && ComputeSectorIndex(map, thing.Position) != sectorIndex)
                continue;
            if (isLocallySuppressed != null && isLocallySuppressed(thing.thingIDNumber))
            {
                suppressedOut?.Add(thing.thingIDNumber);
                continue;
            }
            list.Add(BuildEntityDigest(thing));
        }

        list.Sort(static (a, b) => a.ThingId.CompareTo(b.ThingId));
        LastScanDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return list;
    }

    public static EntityIntegrityDigest BuildEntityDigest(Thing thing)
    {
        string defName = thing.def?.defName ?? thing.GetType().Name;
        if (thing is Pawn pawn)
        {
            ulong hold = ComputePawnHoldingHash(pawn);
            ulong health = ComputePawnHealthHash(pawn);
            ComputeThingCompHashes(pawn, nonCoreOnly: true, out ulong compVal, out ulong compRef);
            return new EntityIntegrityDigest(pawn.thingIDNumber, defName, true, hold, health, compVal, compRef);
        }

        ComputeThingCompHashes(thing, nonCoreOnly: false, out ulong bCompVal, out ulong bCompRef);
        MixBuildingDirectReferences(thing, ref bCompRef);
        return new EntityIntegrityDigest(thing.thingIDNumber, defName, false, 0UL, 0UL, bCompVal, bCompRef);
    }

    public List<EntityIntegrityDiff> EvaluateReport(
        Map? hostMap,
        SectorDigestReport report,
        long currentHostEpoch,
        long currentWorldRevision,
        int peerId = 0)
    {
        var diffs = new List<EntityIntegrityDiff>();
        if (hostMap == null || hostMap.Disposed ||
            report.HostEpoch != currentHostEpoch ||
            report.WorldRevision != currentWorldRevision ||
            hostMap.uniqueID != report.MapId)
        {
            return diffs;
        }

        bool isPeerAsymmetric = peerId > 0 && Mirror.MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId);
        ReportsEvaluated++;
        var hostEntities = new Dictionary<int, (Thing Thing, EntityIntegrityDigest Digest)>();
        var allThings = hostMap.listerThings?.AllThings;
        if (allThings != null)
        {
            for (int i = 0; i < allThings.Count; i++)
            {
                var t = allThings[i];
                if (!IsEligibleIntegrityEntity(t))
                    continue;
                if (report.SectorIndex != AllSectorsIndex && ComputeSectorIndex(hostMap, t.Position) != report.SectorIndex)
                    continue;
                if (isPeerAsymmetric && IsHostEntityDegradedForPeer(peerId, t))
                    continue;
                hostEntities[t.thingIDNumber] = (t, isPeerAsymmetric ? BuildEntityDigestForPeer(t, peerId) : BuildEntityDigest(t));
            }
        }

        var clientById = new Dictionary<int, EntityIntegrityDigest>(report.Entities.Count);
        for (int i = 0; i < report.Entities.Count; i++)
        {
            var ce = report.Entities[i];
            clientById[ce.ThingId] = ce;
        }

        // 1. Compare Host authoritative entities against Client report
        foreach (var (thingId, hostPair) in hostEntities)
        {
            if (report.SuppressedLocalThingIds != null && report.SuppressedLocalThingIds.Contains(thingId))
            {
                SkippedInFlightEntities++;
                continue;
            }
            if (GetEntityMutationSeq(report.MapId, thingId) > report.AppliedStateSeq)
            {
                SkippedInFlightEntities++;
                continue;
            }

            if (!clientById.TryGetValue(thingId, out var clientDigest))
            {
                diffs.Add(new EntityIntegrityDiff(thingId, hostPair.Digest.DefName, IntegrityMismatchFlags.MissingOnClient, hostPair.Thing));
                continue;
            }

            IntegrityMismatchFlags flags = IntegrityMismatchFlags.None;
            if (!string.Equals(hostPair.Digest.DefName, clientDigest.DefName, StringComparison.Ordinal) ||
                hostPair.Digest.IsPawn != clientDigest.IsPawn)
            {
                flags |= IntegrityMismatchFlags.DefMismatch;
            }
            else
            {
                if (hostPair.Digest.HoldingHash != clientDigest.HoldingHash)
                    flags |= IntegrityMismatchFlags.PawnHoldingDrift;
                if (hostPair.Digest.HealthHash != clientDigest.HealthHash)
                    flags |= IntegrityMismatchFlags.PawnHealthDrift;
                if (hostPair.Digest.CompValueHash != clientDigest.CompValueHash)
                    flags |= IntegrityMismatchFlags.ComponentValueDrift;
                if (hostPair.Digest.ReferenceHash != clientDigest.ReferenceHash)
                    flags |= IntegrityMismatchFlags.ReferenceDrift;
            }

            if (flags != IntegrityMismatchFlags.None)
                diffs.Add(new EntityIntegrityDiff(thingId, hostPair.Digest.DefName, flags, hostPair.Thing));
        }

        // 2. Check for orphan extra ghost entities on Client that do not exist on Host
        foreach (var (clientThingId, clientDigest) in clientById)
        {
            if (hostEntities.ContainsKey(clientThingId))
                continue;
            if (GetEntityMutationSeq(report.MapId, clientThingId) > report.AppliedStateSeq)
            {
                SkippedInFlightEntities++;
                continue;
            }
            // Verify the entity didn't merely walk into an adjacent sector on Host!
            if (EntityLookup.FindThingOnMap(hostMap, clientThingId) is { Spawned: true } hostElsewhere)
            {
                if (isPeerAsymmetric && IsHostEntityDegradedForPeer(peerId, hostElsewhere))
                    continue;
                continue;
            }

            diffs.Add(new EntityIntegrityDiff(clientThingId, clientDigest.DefName, IntegrityMismatchFlags.ExtraGhostOnClient, null));
        }

        diffs.Sort(static (a, b) => a.ThingId.CompareTo(b.ThingId));
        MismatchesDetected += diffs.Count;
        return diffs;
    }

    private static bool IsHostEntityDegradedForPeer(int peerId, Thing? thing)
    {
        if (peerId <= 0 || thing == null) return false;
        if (thing.def != null && Commands.MirrorPartialStateGuard.ClassifyDefOnHost(peerId, thing.def) != Mirror.DefDegradationReason.None)
            return true;
        return Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, thing.GetType()) != Mirror.DefDegradationReason.None;
    }

    private static EntityIntegrityDigest BuildEntityDigestForPeer(Thing thing, int peerId)
    {
        string defName = thing.def?.defName ?? thing.GetType().Name;
        if (thing is Pawn pawn)
        {
            ulong hold = ComputePawnHoldingHash(pawn, peerId);
            ulong health = ComputePawnHealthHash(pawn, peerId);
            ComputeThingCompHashes(pawn, nonCoreOnly: true, out ulong compVal, out ulong compRef, peerId);
            return new EntityIntegrityDigest(pawn.thingIDNumber, defName, true, hold, health, compVal, compRef);
        }

        ComputeThingCompHashes(thing, nonCoreOnly: false, out ulong bCompVal, out ulong bCompRef, peerId);
        MixBuildingDirectReferences(thing, ref bCompRef);
        return new EntityIntegrityDigest(thing.thingIDNumber, defName, false, 0UL, 0UL, bCompVal, bCompRef);
    }

    public void TickHostProbes(
        long nowMs,
        long hostEpoch,
        long worldRevision,
        long currentStateSeq,
        IReadOnlyList<AuthenticatedPeer> readyPeers,
        Func<int, PacketType, byte[], bool> sendToPeer)
    {
        if (readyPeers.Count == 0 || nowMs - _lastHostProbeMs < DefaultSectorProbeIntervalMs)
            return;
        var maps = Current.Game?.Maps;
        if (maps == null || maps.Count == 0)
            return;

        _lastHostProbeMs = nowMs;
        var map = Current.Game?.CurrentMap ?? maps[0];
        if (map == null || map.Disposed)
            return;

        int cursor = _hostSectorCursorByMap.TryGetValue(map.uniqueID, out int prev) ? prev : 0;
        _hostSectorCursorByMap[map.uniqueID] = (cursor + 1) % SectorCount;

        var probe = new SectorProbeRequest(hostEpoch, worldRevision, map.uniqueID, cursor, currentStateSeq, IsReverify: false);
        byte[] wire = EncodeProbeRequest(probe);
        for (int i = 0; i < readyPeers.Count; i++)
        {
            if (sendToPeer(readyPeers[i].PeerId, PacketType.StateIntegritySync, wire))
            {
                ProbesSent++;
                TotalWireBytes += wire.Length;
            }
        }
    }

    public bool HandleClientProbeOrDeferred(
        SectorProbeRequest? incoming,
        long nowMs,
        long clientWorldRevision,
        long clientAppliedStateSeq,
        Func<int, bool>? isInspectSuppressed,
        Func<PacketType, byte[], bool> sendToHost)
    {
        if (incoming != null)
        {
            _clientDeferredProbe = incoming;
            _clientDeferredAtMs = nowMs;
        }

        if (_clientDeferredProbe is not { } probe)
            return false;

        if (probe.WorldRevision != clientWorldRevision)
        {
            _clientDeferredProbe = null;
            return false;
        }

        if (clientAppliedStateSeq < probe.RequiredStateSeq)
        {
            if (nowMs - _clientDeferredAtMs > MaxDeferredProbeWaitMs)
                _clientDeferredProbe = null;
            else if (incoming != null)
                DeferredInFlightProbes++;
            return false;
        }

        _clientDeferredProbe = null;
        var map = EntityLookup.FindMap(probe.MapId);
        if (map == null || map.Disposed)
            return false;

        var suppressed = new HashSet<int>();
        var digests = CaptureSectorDigests(map, probe.SectorIndex, isInspectSuppressed, suppressed);
        var report = new SectorDigestReport(
            probe.HostEpoch,
            clientWorldRevision,
            probe.MapId,
            probe.SectorIndex,
            clientAppliedStateSeq,
            probe.IsReverify,
            digests,
            suppressed);
        byte[] wire = EncodeDigestReport(report);
        if (sendToHost(PacketType.StateIntegritySync, wire))
        {
            TotalWireBytes += wire.Length;
            return true;
        }
        return false;
    }

    // ==================== Hashing Helpers ====================

    private static void Mix(ref ulong h, ulong v)
    {
        h ^= v;
        h *= FnvPrime;
    }

    private static void MixString(ref ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            Mix(ref h, 0);
            return;
        }
        for (int i = 0; i < s.Length; i++)
            Mix(ref h, s[i]);
    }

    private static ulong ComputePawnHoldingHash(Pawn pawn, int filterForPeerId = 0)
    {
        ulong h = FnvOffset;
        MixThingList(ref h, pawn.inventory?.innerContainer, filterForPeerId);
        MixThingList(ref h, pawn.equipment?.AllEquipmentListForReading, filterForPeerId);
        MixThingList(ref h, pawn.apparel?.WornApparel, filterForPeerId);
        var carried = pawn.carryTracker?.CarriedThing;
        if (carried != null && !(filterForPeerId > 0 && IsHostEntityDegradedForPeer(filterForPeerId, carried)))
        {
            Mix(ref h, (ulong)carried.thingIDNumber);
            MixString(ref h, carried.def?.defName);
            Mix(ref h, (ulong)carried.stackCount);
        }
        else
        {
            Mix(ref h, 0xFF00FFUL);
        }
        return h;
    }

    private static void MixThingList(ref ulong h, IEnumerable<Thing>? items, int filterForPeerId = 0)
    {
        if (items == null)
        {
            Mix(ref h, 0);
            return;
        }
        var sorted = new List<(int Id, string Def, int Count)>();
        foreach (var item in items)
        {
            if (item == null) continue;
            if (filterForPeerId > 0 && IsHostEntityDegradedForPeer(filterForPeerId, item))
                continue;
            sorted.Add((item.thingIDNumber, item.def?.defName ?? string.Empty, item.stackCount));
        }
        sorted.Sort(static (a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : string.CompareOrdinal(a.Def, b.Def));
        Mix(ref h, (ulong)sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            Mix(ref h, (ulong)sorted[i].Id);
            MixString(ref h, sorted[i].Def);
            Mix(ref h, (ulong)sorted[i].Count);
        }
    }

    private static ulong ComputePawnHealthHash(Pawn pawn, int filterForPeerId = 0)
    {
        ulong h = FnvOffset;
        Mix(ref h, pawn.Dead ? 1UL : 0UL);
        Mix(ref h, pawn.Downed ? 1UL : 0UL);
        var hediffs = pawn.health?.hediffSet?.hediffs;
        if (hediffs == null || hediffs.Count == 0)
        {
            Mix(ref h, 0);
            return h;
        }

        var playerFaction = Current.Game?.World?.factionManager?.OfPlayer;
        bool isBackgroundNonPlayerPawn =
            playerFaction != null &&
            pawn.Faction != playerFaction &&
            !pawn.IsColonist &&
            !pawn.IsPrisonerOfColony &&
            !pawn.IsSlaveOfColony &&
            pawn.HostFaction != playerFaction;

        var entries = new List<(int LoadId, string Def, int PartIdx, int QuantizedSev)>(hediffs.Count);
        for (int i = 0; i < hediffs.Count; i++)
        {
            var hd = hediffs[i];
            if (hd == null) continue;
            if (filterForPeerId > 0 &&
                ((hd.def != null && Commands.MirrorPartialStateGuard.ClassifyDefOnHost(filterForPeerId, hd.def) != Mirror.DefDegradationReason.None) ||
                 Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(filterForPeerId, hd.GetType()) != Mirror.DefDegradationReason.None))
            {
                continue;
            }

            // Background wildlife/insects tick continuous Hediff.Severity on Host between passive refreshes;
            // track structural Hediff identity + stage transitions for them, and 0.1-quantized severity for colony pawns.
            int qSev = isBackgroundNonPlayerPawn
                ? hd.CurStageIndex
                : (int)MathF.Round(Math.Clamp(hd.Severity, -1000f, 10000f) * 10f);
            entries.Add((hd.loadID, hd.def?.defName ?? string.Empty, hd.Part?.Index ?? -1, qSev));
        }
        entries.Sort(static (a, b) => a.LoadId != b.LoadId ? a.LoadId.CompareTo(b.LoadId) : string.CompareOrdinal(a.Def, b.Def));
        Mix(ref h, (ulong)entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            Mix(ref h, (ulong)entries[i].LoadId);
            MixString(ref h, entries[i].Def);
            Mix(ref h, (ulong)(entries[i].PartIdx + 2));
            Mix(ref h, (ulong)entries[i].QuantizedSev);
        }
        return h;
    }

    private static void ComputeThingCompHashes(Thing thing, bool nonCoreOnly, out ulong valHash, out ulong refHash, int filterForPeerId = 0)
    {
        valHash = FnvOffset;
        refHash = FnvOffset;
        if (thing is not ThingWithComps { AllComps: { Count: > 0 } comps })
            return;

        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null) continue;
            Type ct = comp.GetType();
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(ct))
                continue;
            if (filterForPeerId > 0 && Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(filterForPeerId, ct) != Mirror.DefDegradationReason.None)
                continue;
            if (IsDynamicallyInjectedNonDefComp(thing, comp, ct))
                continue;

            ulong compVal = FnvOffset;
            ulong compRef = FnvOffset;
            bool hasVal = false;
            bool hasRef = false;

            if (comp is CompAffectedByFacilities af && af.LinkedFacilitiesListForReading is { } linked)
            {
                MixThingList(ref compRef, linked, filterForPeerId);
                hasRef = true;
            }
            if (comp is CompAssignableToPawn ap && ap.AssignedPawnsForReading is { } assigned)
            {
                MixThingList(ref compRef, assigned, filterForPeerId);
                hasRef = true;
            }
            if (comp is IThingHolder holder)
            {
                ThingOwner? held = null;
                try { held = holder.GetDirectlyHeldThings(); } catch { }
                MixThingList(ref compRef, held, filterForPeerId);
                hasRef = true;
            }

            if (!TryMixCanonicalCoreCompDigest(comp, ref compVal, ref compRef, ref hasVal, ref hasRef))
            {
                var fields = GetDigestFields(ct);
                for (int f = 0; f < fields.Length; f++)
                {
                    var fi = fields[f];
                    object? raw;
                    try { raw = fi.GetValue(comp); }
                    catch { continue; }
                    MixFieldValueOrRef(fi.Name, fi.FieldType, raw, ref compVal, ref compRef, ref hasVal, ref hasRef);
                }
            }

            if (hasVal || hasRef)
            {
                string key = ComponentIdentity.Key(comp);
                if (hasVal)
                {
                    MixString(ref valHash, key);
                    Mix(ref valHash, compVal);
                }
                if (hasRef)
                {
                    MixString(ref refHash, key);
                    Mix(ref refHash, compRef);
                }
            }
        }
    }

    private static bool IsDynamicallyInjectedNonDefComp(Thing thing, ThingComp comp, Type compType)
    {
        // Items and buildings instantiate their canonical ThingComps strictly from ThingDef.comps during InitializeComps().
        // Mods such as DubsPaintShop (CustCol) or MVCF lazily append extra ThingComps to AllComps on demand when rendered
        // or equipped on one side only; ThingWithComps.ExposeData() cannot create absent non-def comps on Client.
        if (thing is Pawn || thing.def?.comps is not { Count: > 0 } defComps)
            return false;

        for (int i = 0; i < defComps.Count; i++)
        {
            var props = defComps[i];
            if (props == null) continue;
            if (ReferenceEquals(comp.props, props))
                return false;
            var declaredClass = props.compClass;
            if (declaredClass != null &&
                (declaredClass == compType || declaredClass.IsAssignableFrom(compType) || compType.IsAssignableFrom(declaredClass)))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryMixCanonicalCoreCompDigest(
        ThingComp comp,
        ref ulong valHash,
        ref ulong refHash,
        ref bool hasVal,
        ref bool hasRef)
    {
        switch (comp)
        {
            case CompRefuelable refuel:
                MixQuantizedRefuelableState(
                    refuel.allowAutoRefuel,
                    refuel.Fuel,
                    refuel.props != null,
                    refuel.props != null ? refuel.TargetFuelLevel : 0f,
                    ref valHash);
                hasVal = true;
                return true;

            case CompPowerBattery battery:
                Mix(ref valHash, (ulong)(int)(battery.StoredEnergy / 10f));
                hasVal = true;
                return true;

            case CompTempControl tempControl:
                Mix(ref valHash, (ulong)(int)MathF.Round(tempControl.targetTemperature));
                hasVal = true;
                return true;

            case CompPowerTrader powerTrader:
                Mix(ref valHash, powerTrader.PowerOn ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompFlickable flickable:
                Mix(ref valHash, flickable.SwitchIsOn ? 1UL : 0UL);
                Mix(ref valHash, flickable.WantsFlick() ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompBreakdownable breakdownable:
                Mix(ref valHash, breakdownable.BrokenDown ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompGlower glower:
                if (glower.parent != null && glower.props != null)
                {
                    Mix(ref valHash, glower.Glows ? 1UL : 0UL);
                    ColorInt gc = glower.GlowColor;
                    uint packed = (uint)(gc.r & 0xFF) | ((uint)(gc.g & 0xFF) << 8) | ((uint)(gc.b & 0xFF) << 16) | ((uint)(gc.a & 0xFF) << 24);
                    Mix(ref valHash, packed);
                    Mix(ref valHash, (ulong)(int)MathF.Round(glower.GlowRadius * 20f));
                    hasVal = true;
                }
                return true;

            case CompStyleable styleable:
                // Exclude local fog-of-war UI discovery flag (everSeenByPlayer); track styleDef and SourcePrecept reference.
                MixString(ref valHash, styleable.styleDef?.defName ?? string.Empty);
                hasVal = true;
                if (styleable.SourcePrecept is { } precept)
                {
                    string id = string.Empty;
                    try { id = precept.GetUniqueLoadID() ?? string.Empty; } catch { }
                    MixString(ref refHash, id);
                }
                else
                {
                    Mix(ref refHash, 0xDEADBEEFUL);
                }
                hasRef = true;
                return true;

            case CompRottable rottable:
                Mix(ref valHash, (ulong)Convert.ToInt64(rottable.Stage));
                hasVal = true;
                return true;

            default:
                return false;
        }
    }

    internal static void MixQuantizedRefuelableState(
        bool allowAutoRefuel,
        float fuel,
        bool hasProps,
        float targetFuelLevel,
        ref ulong valHash)
    {
        // Align strictly with MirrorSyncPatches.ShouldPublishFuelConsumptionDelta (1.0-unit integer fuel bucket + >0 transition)
        Mix(ref valHash, allowAutoRefuel ? 1UL : 0UL);
        Mix(ref valHash, fuel > 0f ? 1UL : 0UL);
        Mix(ref valHash, (ulong)Math.Max(0, (int)MathF.Floor(fuel)));
        if (hasProps)
            Mix(ref valHash, (ulong)(int)MathF.Round(targetFuelLevel * 4f));
    }

    private static void MixBuildingDirectReferences(Thing thing, ref ulong refHash)
    {
        if (thing is Building_Bed bed && bed.OwnersForReading is { } owners)
            MixThingList(ref refHash, owners);
        if (thing is IThingHolder holder)
        {
            ThingOwner? held = null;
            try { held = holder.GetDirectlyHeldThings(); } catch { }
            MixThingList(ref refHash, held);
        }
    }

    private static void MixFieldValueOrRef(
        string fieldName,
        Type declaredType,
        object? val,
        ref ulong valHash,
        ref ulong refHash,
        ref bool hasVal,
        ref bool hasRef)
    {
        if (val is Thing t)
        {
            MixString(ref refHash, fieldName);
            Mix(ref refHash, (ulong)(t.Destroyed ? -2 : t.thingIDNumber));
            hasRef = true;
            return;
        }
        if (val is ILoadReferenceable lr && val is not Def)
        {
            MixString(ref refHash, fieldName);
            string id = string.Empty;
            try { id = lr.GetUniqueLoadID() ?? string.Empty; } catch { }
            MixString(ref refHash, id);
            hasRef = true;
            return;
        }
        if (typeof(Thing).IsAssignableFrom(declaredType) ||
            (typeof(ILoadReferenceable).IsAssignableFrom(declaredType) && !typeof(Def).IsAssignableFrom(declaredType)))
        {
            MixString(ref refHash, fieldName);
            Mix(ref refHash, 0xDEADBEEFUL); // null reference in reference-typed field
            hasRef = true;
            return;
        }

        switch (val)
        {
            case null:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, 0);
                hasVal = true;
                break;
            case bool b:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, b ? 1UL : 0UL);
                hasVal = true;
                break;
            case int iv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)iv);
                hasVal = true;
                break;
            case long lv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)lv);
                hasVal = true;
                break;
            case float fv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)(int)MathF.Round(Math.Clamp(fv, -1_000_000f, 1_000_000f) * 100f));
                hasVal = true;
                break;
            case string sv:
                MixString(ref valHash, fieldName);
                MixString(ref valHash, sv);
                hasVal = true;
                break;
            case Def def:
                MixString(ref valHash, fieldName);
                MixString(ref valHash, def.defName);
                hasVal = true;
                break;
            case Enum ev:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)Convert.ToInt64(ev));
                hasVal = true;
                break;
            case IntVec3 cell:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)((cell.x * 397) ^ cell.z));
                hasVal = true;
                break;
            case IList list when list.Count <= 64:
                bool listHasRefElem =
                    declaredType.IsGenericType &&
                    declaredType.GetGenericArguments() is { Length: 1 } ga &&
                    (typeof(Thing).IsAssignableFrom(ga[0]) ||
                     (typeof(ILoadReferenceable).IsAssignableFrom(ga[0]) && !typeof(Def).IsAssignableFrom(ga[0])));
                if (listHasRefElem)
                {
                    MixString(ref refHash, fieldName);
                    Mix(ref refHash, (ulong)list.Count);
                    hasRef = true;
                }
                else
                {
                    MixString(ref valHash, fieldName);
                    Mix(ref valHash, (ulong)list.Count);
                    hasVal = true;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Thing lt)
                    {
                        MixString(ref refHash, fieldName);
                        Mix(ref refHash, (ulong)(lt.Destroyed ? -2 : lt.thingIDNumber));
                        hasRef = true;
                    }
                    else if (list[i] is ILoadReferenceable llr && list[i] is not Def)
                    {
                        MixString(ref refHash, fieldName);
                        string refId = string.Empty;
                        try { refId = llr.GetUniqueLoadID() ?? string.Empty; } catch { }
                        MixString(ref refHash, refId);
                        hasRef = true;
                    }
                    else if (list[i] is Def ld)
                    {
                        MixString(ref valHash, fieldName);
                        MixString(ref valHash, ld.defName);
                        hasVal = true;
                    }
                    else if (list[i] is int li)
                    {
                        Mix(ref valHash, (ulong)li);
                        hasVal = true;
                    }
                    else if (list[i] is string ls)
                    {
                        MixString(ref valHash, ls);
                        hasVal = true;
                    }
                }
                break;
        }
    }

    private static FieldInfo[] GetDigestFields(Type compType)
    {
        lock (FieldCacheGate)
        {
            if (CompDigestFieldsCache.TryGetValue(compType, out var cached))
                return cached;

            // 1. Visual render-node comps (e.g. Facial Animation / skeletal rig comps) are locally driven
            //    on Mirror Client by ClientAnimationDriver and carry pure presentation state.
            // 2. Any ThingComp that never overrides PostExposeData() has zero Scribe-persisted fields,
            //    so RefreshInPlace via Scribe XML can never converge runtime-only cache fields on it.
            if (ClientAnimationDriver.IsVisualRenderNodeTickCompType(compType) ||
                !OverridesPostExposeData(compType))
            {
                var empty = Array.Empty<FieldInfo>();
                CompDigestFieldsCache[compType] = empty;
                return empty;
            }

            bool hasExactScribeSet = TryCollectPostExposeDataFields(compType, out var scribeFieldTokens);
            HashSet<(Module Module, int MetadataToken)>? tickAccumulatorTokens = CollectTickMutatedNumericFields(compType);

            var list = new List<FieldInfo>();
            for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.IsStatic || f.IsInitOnly || IsExcludedVisualOrLocalUiField(f))
                        continue;
                    if (hasExactScribeSet && !scribeFieldTokens.Contains((f.Module, f.MetadataToken)))
                    {
                        Interlocked.Increment(ref _unpersistedRuntimeFieldsExcluded);
                        continue;
                    }
                    if (tickAccumulatorTokens != null && tickAccumulatorTokens.Contains((f.Module, f.MetadataToken)))
                    {
                        Interlocked.Increment(ref _tickAccumulatorFieldsExcluded);
                        continue;
                    }
                    list.Add(f);
                }
            }
            list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            var arr = list.ToArray();
            CompDigestFieldsCache[compType] = arr;
            return arr;
        }
    }

    private static readonly (string Name, Type[] Params)[] CompTickEntryPoints =
    [
        ("CompTick", Type.EmptyTypes),
        ("CompTickRare", Type.EmptyTypes),
        ("CompTickLong", Type.EmptyTypes),
        ("CompTickInterval", [typeof(int)])
    ];

    private static HashSet<(Module Module, int MetadataToken)>? CollectTickMutatedNumericFields(Type compType)
    {
        HashSet<(Module Module, int MetadataToken)>? mutated = null;
        HashSet<MethodBase>? visited = null;

        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            for (int i = 0; i < CompTickEntryPoints.Length; i++)
            {
                var ep = CompTickEntryPoints[i];
                var m = cur.GetMethod(
                    ep.Name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    binder: null,
                    types: ep.Params,
                    modifiers: null);
                if (m == null)
                    continue;
                visited ??= new HashSet<MethodBase>();
                mutated ??= new HashSet<(Module, int)>();
                ScanTickMethodIlForNumericWrites(compType, m, visited, mutated, depth: 0);
            }
        }
        return mutated;
    }

    private static void ScanTickMethodIlForNumericWrites(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> mutatedNumericTokens,
        int depth)
    {
        if (depth > 3 || !visited.Add(method))
            return;

        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return; }
        if (il == null || il.Length == 0)
            return;

        Module module = method.Module;
        Type[] typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;

        int pos = 0;
        while (pos < il.Length)
        {
            OpCode op;
            byte code = il[pos++];
            if (code == 0xFE)
            {
                if (pos >= il.Length) break;
                op = MultiByteOpCodes[il[pos++]];
            }
            else
            {
                op = SingleByteOpCodes[code];
            }

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    pos += 1;
                    break;
                case OperandType.InlineVar:
                    pos += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    pos += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (pos + 4 > il.Length) return;
                    int count = BitConverter.ToInt32(il, pos);
                    pos += 4 + Math.Max(0, count) * 4;
                    break;
                case OperandType.InlineField:
                    if (pos + 4 > il.Length) return;
                    int fToken = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    if (op == OpCodes.Stfld || op == OpCodes.Ldflda)
                    {
                        try
                        {
                            var rf = module.ResolveField(fToken, typeArgs, methodArgs);
                            if (rf is { IsStatic: false, DeclaringType: { } fDecl } &&
                                fDecl != typeof(ThingComp) &&
                                fDecl.IsAssignableFrom(rootCompType) &&
                                IsContinuousNumericAccumulatorType(rf.FieldType))
                            {
                                mutatedNumericTokens.Add((rf.Module, rf.MetadataToken));
                            }
                        }
                        catch { }
                    }
                    break;
                case OperandType.InlineMethod:
                    if (pos + 4 > il.Length) return;
                    int mToken = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    try
                    {
                        var callee = module.ResolveMethod(mToken, typeArgs, methodArgs);
                        if (callee?.DeclaringType is { } cDecl &&
                            cDecl != typeof(ThingComp) &&
                            cDecl != typeof(object) &&
                            (cDecl.IsAssignableFrom(rootCompType) ||
                             (cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootCompType))))
                        {
                            ScanTickMethodIlForNumericWrites(rootCompType, callee, visited, mutatedNumericTokens, depth + 1);
                        }
                    }
                    catch { }
                    break;
                default:
                    pos += 4;
                    break;
            }
        }
    }

    private static bool IsContinuousNumericAccumulatorType(Type fieldType) =>
        fieldType == typeof(float) ||
        fieldType == typeof(double) ||
        fieldType == typeof(int) ||
        fieldType == typeof(long);

    private static bool TryCollectPostExposeDataFields(
        Type compType,
        out HashSet<(Module Module, int MetadataToken)> persistedFieldTokens)
    {
        persistedFieldTokens = new HashSet<(Module, int)>();
        var visitedMethods = new HashSet<MethodBase>();
        bool foundAnyBody = false;

        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "PostExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;
            foundAnyBody = true;
            if (!ScanMethodIlForPersistedFields(compType, method, visitedMethods, persistedFieldTokens, depth: 0))
            {
                // Opaque external serializer helper or unreadable IL body: fall back conservatively to all non-excluded fields.
                return false;
            }
        }

        return foundAnyBody;
    }

    private static bool ScanMethodIlForPersistedFields(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> fieldTokens,
        int depth) => ComponentEffectAnalysis.TryCollectPersistedFields(rootCompType, method, visited, fieldTokens, depth);

    private static bool OverridesPostExposeData(Type compType)
    {
        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.GetMethod(
                    "PostExposeData",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null) != null)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsExcludedVisualOrLocalUiField(FieldInfo f)
    {
        string name = f.Name;
        if (name is "parent" or "props")
            return true;
        if (f.IsDefined(typeof(UnsavedAttribute), inherit: true))
            return true;
        // Exclude animation, render, overlay, sound, gizmo, scroll, search, and passive monotonic tick/age/cooldown counters universally
        string lower = name.ToLowerInvariant();
        if (lower.Contains("cache") || lower.Contains("draw") || lower.Contains("graphic") ||
            lower.Contains("mesh") || lower.Contains("mat") || lower.Contains("overlay") ||
            lower.Contains("sustainer") || lower.Contains("sound") || lower.Contains("mote") ||
            lower.Contains("fleck") || lower.Contains("anim") || lower.Contains("gizmo") ||
            lower.Contains("scroll") || lower.Contains("search") || lower.Contains("filtertext") ||
            lower.Contains("collapsed") || lower.Contains("hover") || lower.Contains("selected") ||
            lower.Contains("tick") || lower.Contains("timestamp") || lower.Contains("rotprogress") ||
            lower.Contains("timer") || lower.Contains("cooldown") || lower.Contains("countdown") ||
            lower.Contains("lifespan") || lower.Contains("blink") ||
            lower.Contains("portrait") || lower is "glowonint" or "age")
        {
            return true;
        }

        Type ft = f.FieldType;
        if (typeof(Delegate).IsAssignableFrom(ft) ||
            typeof(Gizmo).IsAssignableFrom(ft) ||
            typeof(Material).IsAssignableFrom(ft) ||
            typeof(Mesh).IsAssignableFrom(ft) ||
            typeof(Texture).IsAssignableFrom(ft) ||
            typeof(Graphic).IsAssignableFrom(ft))
        {
            return true;
        }
        return false;
    }

    // ==================== Wire Codec (PacketType.StateIntegritySync = 47) ====================

    public static byte[] EncodeProbeRequest(SectorProbeRequest req)
    {
        using var ms = new MemoryStream(36);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.ProbeRequest);
        w.Write(req.HostEpoch);
        w.Write(req.WorldRevision);
        w.Write(req.MapId);
        w.Write(req.SectorIndex);
        w.Write(req.RequiredStateSeq);
        w.Write(req.IsReverify);
        return ms.ToArray();
    }

    public static byte[] EncodeDigestReport(SectorDigestReport rep)
    {
        using var ms = new MemoryStream(64 + rep.Entities.Count * 44);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.DigestReport);
        w.Write(rep.HostEpoch);
        w.Write(rep.WorldRevision);
        w.Write(rep.MapId);
        w.Write(rep.SectorIndex);
        w.Write(rep.AppliedStateSeq);
        w.Write(rep.IsReverify);
        w.Write(rep.Entities.Count);
        for (int i = 0; i < rep.Entities.Count; i++)
        {
            var e = rep.Entities[i];
            w.Write(e.ThingId);
            w.Write(e.DefName ?? string.Empty);
            w.Write(e.IsPawn);
            w.Write(e.HoldingHash);
            w.Write(e.HealthHash);
            w.Write(e.CompValueHash);
            w.Write(e.ReferenceHash);
        }
        int supCount = rep.SuppressedLocalThingIds?.Count ?? 0;
        w.Write(supCount);
        if (rep.SuppressedLocalThingIds != null)
        {
            foreach (int id in rep.SuppressedLocalThingIds)
                w.Write(id);
        }
        return ms.ToArray();
    }

    public static bool TryPeekWireKind(ReadOnlySpan<byte> payload, out StateIntegrityWireKind kind)
    {
        if (payload.Length < 1)
        {
            kind = default;
            return false;
        }
        kind = (StateIntegrityWireKind)payload[0];
        return kind is StateIntegrityWireKind.ProbeRequest or StateIntegrityWireKind.DigestReport or StateIntegrityWireKind.RepairBatch;
    }

    public static bool TryDecodeProbeRequest(ReadOnlySpan<byte> payload, out SectorProbeRequest? req)
    {
        req = null;
        if (payload.Length < 34 || payload[0] != (byte)StateIntegrityWireKind.ProbeRequest)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long reqSeq = r.ReadInt64();
            bool reverify = r.ReadBoolean();
            if (sector < AllSectorsIndex || sector >= SectorCount)
                return false;
            req = new SectorProbeRequest(epoch, rev, mapId, sector, reqSeq, reverify);
            return ms.Position == ms.Length;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeProbe", ex);
            return false;
        }
    }

    public static bool TryDecodeDigestReport(ReadOnlySpan<byte> payload, out SectorDigestReport? rep)
    {
        rep = null;
        if (payload.Length < 38 || payload[0] != (byte)StateIntegrityWireKind.DigestReport)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long appliedSeq = r.ReadInt64();
            bool reverify = r.ReadBoolean();
            int count = r.ReadInt32();
            if (count < 0 || count > 8192 || sector < AllSectorsIndex || sector >= SectorCount)
                return false;
            var list = new List<EntityIntegrityDigest>(count);
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32();
                string def = r.ReadString();
                bool isPawn = r.ReadBoolean();
                ulong hold = r.ReadUInt64();
                ulong health = r.ReadUInt64();
                ulong comp = r.ReadUInt64();
                ulong rf = r.ReadUInt64();
                list.Add(new EntityIntegrityDigest(id, def, isPawn, hold, health, comp, rf));
            }
            HashSet<int>? suppressed = null;
            if (ms.Position < ms.Length)
            {
                int supCount = r.ReadInt32();
                if (supCount < 0 || supCount > 4096)
                    return false;
                if (supCount > 0)
                {
                    suppressed = new HashSet<int>(supCount);
                    for (int i = 0; i < supCount; i++)
                        suppressed.Add(r.ReadInt32());
                }
            }
            if (ms.Position != ms.Length)
                return false;
            rep = new SectorDigestReport(epoch, rev, mapId, sector, appliedSeq, reverify, list, suppressed);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeReport", ex);
            return false;
        }
    }
}
