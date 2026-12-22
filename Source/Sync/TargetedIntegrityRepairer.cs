using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Xml;
using RimCoop.Core;
using RimCoop.Net;
using RimWorld;
using Verse;

namespace RimCoop.Sync;

public enum RepairOpKind : byte
{
    SpawnOrReplace = 1,
    RefreshInPlace = 2,
    DespawnGhost = 3
}

public readonly record struct TargetedRepairOp(
    RepairOpKind Kind,
    int ThingId,
    string ExpectedDefName,
    short PosX,
    short PosZ,
    byte Rot4,
    long AuthoritativeStateSeq,
    string XmlPayload);

public sealed record TargetedRepairBatch(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long BatchStateSeq,
    IReadOnlyList<TargetedRepairOp> Operations);

/// <summary>
/// T2-02: Dependency-ordered bounded targeted auto-repair and post-repair re-verification controller.
/// Caps root objects (<= 16), wire bytes (<= 192 KiB), per-entity retries (<= 2), repair cadence (>= 500 ms),
/// and full-snapshot fallback cadence (>= 30s) while rejecting stale/late repairs and transport queue drops cleanly.
/// </summary>
public sealed class TargetedIntegrityRepairer
{
    public const int MaxRootObjectsPerBatch = 16;
    public const int MaxPayloadBytesPerBatch = 192 * 1024;
    public const int MaxSingleRootPayloadBytes = 2 * 1024 * 1024;
    public const int MaxDecodedOpsPerBatch = MaxRootObjectsPerBatch * 4;
    public const int MaxRetriesPerEntity = 2;
    public const long MinRepairIntervalMs = 500;
    public const long MinSnapshotFallbackIntervalMs = 30_000;
    public const long NonStructuralDriftSuppressMs = 10 * 60_000;

    private readonly Dictionary<(int PeerId, int MapId, int ThingId), int> _entityRetryCounts = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), long> _suppressedCompDriftUntilMs = new();
    private readonly Dictionary<(int PeerId, int MapId, int SectorIndex), long> _lastSectorRepairAtMs = new();
    private readonly Dictionary<int, long> _lastPeerSnapshotFallbackMs = new();
    private readonly Dictionary<(int MapId, int ThingId), long> _clientEntityAuthoritativeSeq = new();

    public static TargetedIntegrityRepairer Shared { get; } = new();

    public long RepairBatchesSent { get; private set; }
    public long RepairOpsApplied { get; private set; }
    public long RepairsConverged { get; private set; }
    public long TotalRepairBytesSent { get; private set; }
    public long StaleOpsSkipped { get; private set; }
    public long QueueRejections { get; private set; }
    public long SnapshotFallbacksTriggered { get; private set; }
    public long SnapshotFallbacksThrottled { get; private set; }
    public string LastFallbackReason { get; private set; } = string.Empty;
    public double LastRepairApplyDurationMs { get; private set; }

    public void Reset()
    {
        _entityRetryCounts.Clear();
        _suppressedCompDriftUntilMs.Clear();
        _lastSectorRepairAtMs.Clear();
        _lastPeerSnapshotFallbackMs.Clear();
        _clientEntityAuthoritativeSeq.Clear();
        RepairBatchesSent = 0;
        RepairOpsApplied = 0;
        RepairsConverged = 0;
        TotalRepairBytesSent = 0;
        StaleOpsSkipped = 0;
        QueueRejections = 0;
        SnapshotFallbacksTriggered = 0;
        SnapshotFallbacksThrottled = 0;
        LastFallbackReason = string.Empty;
        LastRepairApplyDurationMs = 0;
    }

    public void ClearClientState()
    {
        _clientEntityAuthoritativeSeq.Clear();
    }

    public void RecordClientEntitySequence(int mapId, int thingId, long stateSeq)
    {
        if (mapId < 0 || thingId < 0 || stateSeq <= 0) return;
        if (!_clientEntityAuthoritativeSeq.TryGetValue((mapId, thingId), out long prev) || stateSeq > prev)
            _clientEntityAuthoritativeSeq[(mapId, thingId)] = stateSeq;
    }

    public long GetClientEntitySequence(int mapId, int thingId) =>
        _clientEntityAuthoritativeSeq.TryGetValue((mapId, thingId), out long seq) ? seq : 0;

    public bool HandleEvaluatedDiffsOnHost(
        int peerId,
        Map hostMap,
        SectorDigestReport report,
        IReadOnlyList<EntityIntegrityDiff> diffs,
        long hostEpoch,
        long worldRevision,
        long currentStateSeq,
        long nowMs,
        Func<int, PacketType, byte[], bool> sendToPeer,
        Action<int, string> triggerFullSnapshotFallback)
    {
        var sectorKey = (peerId, report.MapId, report.SectorIndex);
        if (diffs.Count == 0)
        {
            if (report.IsReverify)
            {
                RepairsConverged++;
                ClearPeerSectorRetries(peerId, report.MapId);
            }
            return true;
        }

        // Enforce per-sector cooldown unless this is an immediate reverify check that found persistent failure
        if (!report.IsReverify &&
            _lastSectorRepairAtMs.TryGetValue(sectorKey, out long lastRepairMs) &&
            nowMs - lastRepairMs < MinRepairIntervalMs)
        {
            return false;
        }

        // Filter suppressed non-structural value/health drift entities and check retry exhaustion BEFORE
        // enforcing MaxRootObjectsPerBatch, so a cluster of suppressed ticking/mod comps or continuously
        // ticking Hediff severities (e.g. hives/glowpods/larvae) does not falsely trip RootObjectCountExceeded
        // or force a 17 MB full-world snapshot reload loop.
        const IntegrityMismatchFlags NonStructuralDriftMask =
            IntegrityMismatchFlags.ComponentValueDrift | IntegrityMismatchFlags.PawnHealthDrift;
        List<EntityIntegrityDiff>? activeDiffs = null;
        for (int i = 0; i < diffs.Count; i++)
        {
            var d = diffs[i];
            var eKey = (peerId, report.MapId, d.ThingId);
            bool isNonStructuralDriftOnly =
                (d.Flags & NonStructuralDriftMask) != 0 &&
                (d.Flags & ~NonStructuralDriftMask) == 0;
            if (isNonStructuralDriftOnly &&
                _suppressedCompDriftUntilMs.TryGetValue(eKey, out long suppressUntilMs) &&
                nowMs < suppressUntilMs)
            {
                continue;
            }

            int priorAttempts = _entityRetryCounts.TryGetValue(eKey, out int c) ? c : 0;
            if (priorAttempts >= MaxRetriesPerEntity)
            {
                // A non-structural ComponentValueDrift / continuous PawnHealthDrift that fails to converge
                // after targeted RefreshInPlace retries must NOT trigger a 17 MB full-world snapshot reload loop
                // that tears down the Client's live Game every 30s.
                if (isNonStructuralDriftOnly)
                {
                    _suppressedCompDriftUntilMs[eKey] = nowMs + NonStructuralDriftSuppressMs;
                    // Clear stale retry count so a future structural/holding/reference drift on this entity
                    // still gets a full targeted in-place repair attempt instead of immediately
                    // escalating to a full-world snapshot fallback.
                    _entityRetryCounts.Remove(eKey);
                    string compHint = DescribeNonCoreComps(d.HostThing);
                    Log.WarningOnce(
                        $"[RimCoop.Mirror] Suppressing repeated full-snapshot fallback for peer {peerId} on non-converging {d.Flags} (thingId={d.ThingId}, def={d.HostDefName}, comps={compHint}, attempts={priorAttempts}) for {NonStructuralDriftSuppressMs / 1000}s.",
                        unchecked(7842000 + d.ThingId));
                    continue;
                }

                TriggerRateLimitedSnapshotFallback(
                    peerId,
                    $"EntityRetryExhausted(thingId={d.ThingId},flags={d.Flags},attempts={priorAttempts})",
                    nowMs,
                    triggerFullSnapshotFallback);
                return false;
            }

            activeDiffs ??= new List<EntityIntegrityDiff>(diffs.Count);
            activeDiffs.Add(d);
        }

        if (activeDiffs == null || activeDiffs.Count == 0)
            return true;
        diffs = activeDiffs;

        var diffById = new Dictionary<int, EntityIntegrityDiff>(diffs.Count);
        for (int i = 0; i < diffs.Count; i++)
            diffById[diffs[i].ThingId] = diffs[i];

        List<EntityIntegrityDiff> selectedDiffs;
        List<TargetedRepairOp> orderedOps;
        byte[] wire;

        // Fast path: entire sector's repair plan fits within a single standard 16-op / 192 KiB batch
        if (diffs.Count <= MaxRootObjectsPerBatch)
        {
            if (!TryBuildRepairPlanForSubset(
                    hostMap,
                    report.SectorIndex,
                    diffs,
                    diffById,
                    currentStateSeq,
                    out var fullOps,
                    out int failedThingId))
            {
                TriggerRateLimitedSnapshotFallback(
                    peerId,
                    $"RepairSerializeFailed(thingId={failedThingId})",
                    nowMs,
                    triggerFullSnapshotFallback);
                return false;
            }

            if (fullOps.Count == 0)
                return true;

            if (fullOps.Count <= MaxRootObjectsPerBatch)
            {
                var fullBatch = new TargetedRepairBatch(hostEpoch, worldRevision, report.MapId, report.SectorIndex, currentStateSeq, fullOps);
                byte[] fullWire = EncodeRepairBatch(fullBatch);
                if (fullWire.Length <= MaxPayloadBytesPerBatch)
                {
                    selectedDiffs = activeDiffs;
                    orderedOps = fullOps;
                    wire = fullWire;
                    goto SendBatch;
                }
            }
        }

        // Chunked multi-pass path: greedily pack a non-empty subset (<= 16 ops, <= 192 KiB; or 1 oversized
        // modded root entity + its missing dependencies up to MaxSingleRootPayloadBytes = 2 MiB) so multi-pawn
        // 570-Mod refreshes repair cleanly across consecutive Reverify passes instead of triggering a 17 MB world reload.
        var prioritized = new List<EntityIntegrityDiff>(diffs.Count);
        for (int i = 0; i < diffs.Count; i++)
            prioritized.Add(diffs[i]);
        prioritized.Sort(static (a, b) => GetRepairDiffPriority(a.Flags).CompareTo(GetRepairDiffPriority(b.Flags)));

        selectedDiffs = new List<EntityIntegrityDiff>(Math.Min(MaxRootObjectsPerBatch, prioritized.Count));
        orderedOps = new List<TargetedRepairOp>();
        wire = Array.Empty<byte>();

        for (int i = 0; i < prioritized.Count; i++)
        {
            if (selectedDiffs.Count >= MaxRootObjectsPerBatch)
                break;

            selectedDiffs.Add(prioritized[i]);
            if (!TryBuildRepairPlanForSubset(
                    hostMap,
                    report.SectorIndex,
                    selectedDiffs,
                    diffById,
                    currentStateSeq,
                    out var candidateOps,
                    out int failedId))
            {
                TriggerRateLimitedSnapshotFallback(
                    peerId,
                    $"RepairSerializeFailed(thingId={failedId})",
                    nowMs,
                    triggerFullSnapshotFallback);
                return false;
            }

            if (candidateOps.Count == 0)
            {
                selectedDiffs.RemoveAt(selectedDiffs.Count - 1);
                continue;
            }

            bool isSingleRoot = selectedDiffs.Count == 1;
            int maxOpsAllowed = isSingleRoot ? MaxDecodedOpsPerBatch : MaxRootObjectsPerBatch;
            int maxBytesAllowed = isSingleRoot ? MaxSingleRootPayloadBytes : MaxPayloadBytesPerBatch;

            if (candidateOps.Count > maxOpsAllowed)
            {
                selectedDiffs.RemoveAt(selectedDiffs.Count - 1);
                if (isSingleRoot)
                {
                    TriggerRateLimitedSnapshotFallback(
                        peerId,
                        $"ExpandedRepairObjectCountExceeded({candidateOps.Count}>{maxOpsAllowed})",
                        nowMs,
                        triggerFullSnapshotFallback);
                    return false;
                }
                continue;
            }

            var candidateBatch = new TargetedRepairBatch(hostEpoch, worldRevision, report.MapId, report.SectorIndex, currentStateSeq, candidateOps);
            byte[] candidateWire = EncodeRepairBatch(candidateBatch);
            if (candidateWire.Length > maxBytesAllowed)
            {
                selectedDiffs.RemoveAt(selectedDiffs.Count - 1);
                if (isSingleRoot)
                {
                    TriggerRateLimitedSnapshotFallback(
                        peerId,
                        $"RepairBytesExceeded({candidateWire.Length}>{maxBytesAllowed})",
                        nowMs,
                        triggerFullSnapshotFallback);
                    return false;
                }
                continue;
            }

            orderedOps = candidateOps;
            wire = candidateWire;
        }

        if (orderedOps.Count == 0 || wire.Length == 0)
            return true;

    SendBatch:
        // Send repair batch; if peer send queue rejects, do NOT burn retry counter or trigger snapshot reload!
        if (!sendToPeer(peerId, PacketType.StateIntegritySync, wire))
        {
            QueueRejections++;
            return false;
        }

        _lastSectorRepairAtMs[sectorKey] = nowMs;
        for (int i = 0; i < selectedDiffs.Count; i++)
        {
            var eKey = (peerId, report.MapId, selectedDiffs[i].ThingId);
            _entityRetryCounts[eKey] = (_entityRetryCounts.TryGetValue(eKey, out int prev) ? prev : 0) + 1;
        }

        RepairBatchesSent++;
        TotalRepairBytesSent += wire.Length;
        return true;
    }

    private static int GetRepairDiffPriority(IntegrityMismatchFlags flags)
    {
        if ((flags & (IntegrityMismatchFlags.MissingOnClient | IntegrityMismatchFlags.DefMismatch)) != 0)
            return 0;
        if ((flags & IntegrityMismatchFlags.ExtraGhostOnClient) != 0)
            return 1;
        if ((flags & (IntegrityMismatchFlags.ReferenceDrift | IntegrityMismatchFlags.PawnHoldingDrift)) != 0)
            return 2;
        return 3;
    }

    private static bool TryBuildRepairPlanForSubset(
        Map hostMap,
        int reportSectorIndex,
        IReadOnlyList<EntityIntegrityDiff> subset,
        IReadOnlyDictionary<int, EntityIntegrityDiff> allDiffById,
        long currentStateSeq,
        out List<TargetedRepairOp> orderedOps,
        out int failedSerializeThingId)
    {
        failedSerializeThingId = -1;
        var spawnOps = new List<TargetedRepairOp>();
        var refreshOps = new List<TargetedRepairOp>();
        var despawnOps = new List<TargetedRepairOp>();
        var scheduledIds = new HashSet<int>();

        // 1. Schedule referenced dependencies first so cross-references bind on pass 1
        for (int i = 0; i < subset.Count; i++)
        {
            var d = subset[i];
            if (d.HostThing == null || (d.Flags & IntegrityMismatchFlags.ReferenceDrift) == 0)
                continue;
            foreach (var dep in EnumerateDirectThingDependencies(d.HostThing))
            {
                if (dep.Map != hostMap || scheduledIds.Contains(dep.thingIDNumber))
                    continue;
                bool depHasDiff = allDiffById.TryGetValue(dep.thingIDNumber, out var depDiff);
                bool depInSameReportedSector =
                    reportSectorIndex == SectorIntegrityReconciler.AllSectorsIndex ||
                    SectorIntegrityReconciler.ComputeSectorIndex(hostMap, dep.Position) == reportSectorIndex;
                // Skip re-serializing same-sector bystanders that Client already reported as present and clean
                if (!depHasDiff && depInSameReportedSector)
                    continue;
                if (!scheduledIds.Add(dep.thingIDNumber))
                    continue;
                if (!ThingScribeSerializer.TrySerializeThing(dep, out string depXml))
                    continue;
                bool depMissing = depHasDiff &&
                                  (depDiff.Flags & (IntegrityMismatchFlags.MissingOnClient | IntegrityMismatchFlags.DefMismatch)) != 0;
                var kind = depMissing ? RepairOpKind.SpawnOrReplace : RepairOpKind.RefreshInPlace;
                var op = new TargetedRepairOp(
                    kind,
                    dep.thingIDNumber,
                    dep.def?.defName ?? string.Empty,
                    (short)dep.Position.x,
                    (short)dep.Position.z,
                    dep.Rotation.AsByte,
                    currentStateSeq,
                    depXml);
                if (kind == RepairOpKind.SpawnOrReplace) spawnOps.Add(op);
                else refreshOps.Add(op);
            }
        }

        // 2. Schedule root operations
        for (int i = 0; i < subset.Count; i++)
        {
            var d = subset[i];
            if (!scheduledIds.Add(d.ThingId))
                continue;

            if ((d.Flags & IntegrityMismatchFlags.ExtraGhostOnClient) != 0)
            {
                despawnOps.Add(new TargetedRepairOp(
                    RepairOpKind.DespawnGhost,
                    d.ThingId,
                    d.HostDefName,
                    0, 0, 0,
                    currentStateSeq,
                    string.Empty));
                continue;
            }

            if (d.HostThing == null || d.HostThing.Destroyed || !d.HostThing.Spawned)
                continue;

            if (!ThingScribeSerializer.TrySerializeThing(d.HostThing, out string xml))
            {
                failedSerializeThingId = d.ThingId;
                orderedOps = new List<TargetedRepairOp>();
                return false;
            }

            bool needSpawnOrReplace = (d.Flags & (IntegrityMismatchFlags.MissingOnClient | IntegrityMismatchFlags.DefMismatch)) != 0;
            var op = new TargetedRepairOp(
                needSpawnOrReplace ? RepairOpKind.SpawnOrReplace : RepairOpKind.RefreshInPlace,
                d.ThingId,
                d.HostThing.def?.defName ?? string.Empty,
                (short)d.HostThing.Position.x,
                (short)d.HostThing.Position.z,
                d.HostThing.Rotation.AsByte,
                currentStateSeq,
                xml);
            if (needSpawnOrReplace) spawnOps.Add(op);
            else refreshOps.Add(op);
        }

        orderedOps = new List<TargetedRepairOp>(spawnOps.Count + refreshOps.Count + despawnOps.Count);
        orderedOps.AddRange(spawnOps);
        orderedOps.AddRange(refreshOps);
        orderedOps.AddRange(despawnOps);
        return true;
    }

    private static string DescribeNonCoreComps(Thing? thing)
    {
        if (thing is not ThingWithComps { AllComps: { Count: > 0 } comps })
            return "none";
        StringBuilder? sb = null;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c == null) continue;
            Type ct = c.GetType();
            if (!ThingScribeSerializer.IsNonCoreModType(ct))
                continue;
            sb ??= new StringBuilder();
            if (sb.Length > 0) sb.Append(',');
            sb.Append(ct.Name);
        }
        return sb is { Length: > 0 } ? sb.ToString() : "core";
    }

    private static string _bindingDiagnostic = string.Empty;
    public static string LastBindingDiagnostic
    {
        get => _bindingDiagnostic;
        private set => _bindingDiagnostic = value.Length <= 512 ? value : value[..512];
    }

    internal static bool TryRebindUnresolvedThingReferences(Map map, Thing? existing, string xml)
    {
        bool ok = ThingScribeSerializer.TryRebindUnresolvedCompThingReferences(map, existing, xml, out string diag);
        LastBindingDiagnostic = diag;
        return ok;
    }

    public bool ApplyRepairBatchOnClient(
        TargetedRepairBatch batch,
        long expectedEpoch,
        long clientWorldRevision,
        ref long clientAppliedStateSeq,
        Func<PacketType, byte[], bool>? sendReverifyToHost = null)
    {
        if (batch.HostEpoch != expectedEpoch || batch.WorldRevision != clientWorldRevision)
            return false;
        var map = EntityLookup.FindMap(batch.MapId);
        if (map == null || map.Disposed)
            return false;

        bool allOpsApplied = true;
        long started = Stopwatch.GetTimestamp();
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            for (int i = 0; i < batch.Operations.Count; i++)
            {
                var op = batch.Operations[i];
                long knownSeq = GetClientEntitySequence(batch.MapId, op.ThingId);
                if (op.AuthoritativeStateSeq < knownSeq)
                {
                    StaleOpsSkipped++;
                    continue;
                }

                bool applied = ApplySingleRepairOp(map, op);
                applied &= TryRebindUnresolvedThingReferences(map, EntityLookup.FindThingOnMap(map, op.ThingId)!, op.XmlPayload);
                if (!applied) allOpsApplied = false;
                else
                {
                    RecordClientEntitySequence(batch.MapId, op.ThingId, op.AuthoritativeStateSeq);
                    RepairOpsApplied++;
                }
            }
        });

        foreach (var op in batch.Operations)
        {
            if (op.Kind == RepairOpKind.DespawnGhost) continue;
            var existing = EntityLookup.FindThingOnMap(map, op.ThingId);
            if (existing == null && UI.MirrorPlaceholderRenderer.HasActiveMarker(map.uniqueID, op.ThingId, out _)) continue;
            if (existing == null || !TryRebindUnresolvedThingReferences(map, existing, op.XmlPayload)) allOpsApplied = false;
        }

        if (allOpsApplied && batch.BatchStateSeq > clientAppliedStateSeq)
            clientAppliedStateSeq = batch.BatchStateSeq;

        LastRepairApplyDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // Post-repair re-verification report back to Host
        if (sendReverifyToHost != null)
        {
            var digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(map, batch.SectorIndex);
            var report = new SectorDigestReport(
                batch.HostEpoch,
                clientWorldRevision,
                batch.MapId,
                batch.SectorIndex,
                clientAppliedStateSeq,
                IsReverify: true,
                digests);
            sendReverifyToHost(PacketType.StateIntegritySync, SectorIntegrityReconciler.EncodeDigestReport(report));
        }

        return allOpsApplied;
    }

    private static void SafeDespawnOrRemoveFromMap(Map map, Thing existing)
    {
        map.designationManager?.RemoveAllDesignationsOn(existing);
        if (existing.Spawned && map.thingGrid != null && map.cellIndices.NumGridCells > 0)
        {
            existing.DeSpawn(DestroyMode.Vanish);
        }
        else
        {
            map.listerThings?.Remove(existing);
            typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(existing, (sbyte)-2);
        }
    }

    private static bool ApplySingleRepairOp(Map map, TargetedRepairOp op)
    {
        var existing = EntityLookup.FindThingOnMap(map, op.ThingId);
        switch (op.Kind)
        {
            case RepairOpKind.DespawnGhost:
            {
                if (existing != null && !existing.Destroyed)
                {
                    SafeDespawnOrRemoveFromMap(map, existing);
                }
                ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
                return EntityLookup.FindThingOnMap(map, op.ThingId) == null;
            }

            case RepairOpKind.SpawnOrReplace:
            {
                if (existing != null)
                {
                    bool sameDef = string.Equals(existing.def?.defName, op.ExpectedDefName, StringComparison.Ordinal);
                    if (sameDef) return RefreshExistingEntityInPlace(map, existing, op.XmlPayload);
                    SafeDespawnOrRemoveFromMap(map, existing);
                    ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
                }

                if (existing == null && UI.MirrorPlaceholderRenderer.HasActiveMarker(map.uniqueID, op.ThingId, out var activePlaceholder))
                {
                    UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                        map.uniqueID,
                        op.ThingId,
                        (short)Math.Clamp((int)op.PosX, -4096, 4096),
                        (short)Math.Clamp((int)op.PosZ, -4096, 4096),
                        (byte)(op.Rot4 & 0x3),
                        activePlaceholder.SizeX,
                        activePlaceholder.SizeZ,
                        activePlaceholder.Category,
                        activePlaceholder.Reason,
                        activePlaceholder.DefName,
                        activePlaceholder.Label,
                        activePlaceholder.SourcePackageName);
                    return true;
                }

                if (ThingScribeSerializer.TryDeserializeThing(op.XmlPayload, map, out var created) && created != null)
                {
                    created.thingIDNumber = op.ThingId;
                    var pos = new IntVec3(op.PosX, 0, op.PosZ);
                    var rot = new Rot4(op.Rot4);
                    if (map.thingGrid != null && map.cellIndices.NumGridCells > 0 && pos.InBounds(map))
                    {
                        GenSpawn.Spawn(created, pos, map, rot, WipeMode.Vanish, respawningAfterLoad: true);
                        UI.MirrorPlaceholderRenderer.RemoveOnLiveSpawn(map.uniqueID, created.thingIDNumber);
                    }
                    else
                    {
                        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?.SetValue(created, (sbyte)Math.Max(0, Current.Game?.Maps?.IndexOf(map) ?? 0));
                        typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?.SetValue(created, pos);
                        map.listerThings?.Add(created);
                    }
                    ThingScribeSerializer.RegisterLiveCrossRefObject(created);
                    return true;
                }
                return false;
            }

            case RepairOpKind.RefreshInPlace:
            {
                if (existing == null) return ApplySingleRepairOp(map, op with { Kind = RepairOpKind.SpawnOrReplace });
                if (!string.Equals(existing.def?.defName, op.ExpectedDefName, StringComparison.Ordinal))
                    return ApplySingleRepairOp(map, op with { Kind = RepairOpKind.SpawnOrReplace });
                return RefreshExistingEntityInPlace(map, existing, op.XmlPayload);
            }
            default:
                return false;
        }
    }

    private static readonly FieldInfo? PawnHealthStateField =
        typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static bool RefreshExistingEntityInPlace(Map map, Thing existing, string xml)
    {
        if (existing is Pawn pawn)
        {
            // Refresh Pawn allegiance/holdings/health/comps in place without disturbing undisturbed objects
            bool refreshed = ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(pawn, xml, map);
            if (!refreshed) refreshed = ThingScribeSerializer.TryRefreshThingInPlace(pawn, xml, map);

            var doc = ThingScribeSerializer.LoadXmlSafe(xml);
            var thingEl = doc.DocumentElement?["thing"] ?? doc.DocumentElement;
            if (thingEl != null)
            {
                var healthEl = thingEl["healthTracker"];
                if (healthEl != null && pawn.health != null)
                {
                    string? hsText = healthEl["healthState"]?.InnerText?.Trim();
                    if (!string.IsNullOrEmpty(hsText) &&
                        Enum.TryParse<PawnHealthState>(hsText, ignoreCase: true, out var parsedHs))
                    {
                        PawnHealthStateField?.SetValue(pawn.health, parsedHs);
                    }
                    else
                    {
                        PawnHealthStateField?.SetValue(pawn.health, PawnHealthState.Mobile);
                    }

                    if (pawn.health.hediffSet != null && healthEl["hediffSet"] is { } hediffSetEl)
                    {
                        ThingScribeSerializer.TryRefreshExposableElementInPlace(pawn.health.hediffSet, hediffSetEl, map);
                        pawn.health.hediffSet.DirtyCache();
                    }
                }

                if (pawn.AllComps is { Count: > 0 } comps)
                {
                    string outerThingXml = "<saveable>" + thingEl.OuterXml + "</saveable>";
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var comp = comps[i];
                        if (comp != null && ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                            ThingScribeSerializer.TryRefreshThingCompInPlace(comp, outerThingXml, map);
                    }
                }
            }

            MirrorSyncRuntime.ClientApplier.InvalidatePawnInspectXmlCache(pawn.thingIDNumber);
            return refreshed;
        }

        return ThingScribeSerializer.TryRefreshThingInPlace(existing, xml, map);
    }

    private static IEnumerable<Thing> EnumerateDirectThingDependencies(Thing root)
    {
        if (root is Building_Bed bed && bed.OwnersForReading is { } owners)
        {
            for (int i = 0; i < owners.Count; i++)
                if (owners[i] != null) yield return owners[i];
        }
        if (root is ThingWithComps { AllComps: { Count: > 0 } comps })
        {
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                if (c is CompAffectedByFacilities af && af.LinkedFacilitiesListForReading is { } linked)
                {
                    for (int j = 0; j < linked.Count; j++)
                        if (linked[j] != null) yield return linked[j];
                }
                if (c is CompAssignableToPawn ap && ap.AssignedPawnsForReading is { } assigned)
                {
                    for (int j = 0; j < assigned.Count; j++)
                        if (assigned[j] != null) yield return assigned[j];
                }
                var persistedFields = SectorIntegrityReconciler.GetPersistedDigestFields(c.GetType());
                for (int f = 0; f < persistedFields.Length; f++)
                {
                    if (persistedFields[f].Name == "parent" || !typeof(Thing).IsAssignableFrom(persistedFields[f].FieldType))
                        continue;
                    Thing? dep = null;
                    try { dep = persistedFields[f].GetValue(c) as Thing; } catch { }
                    if (dep != null && !ReferenceEquals(dep, root))
                        yield return dep;
                }
            }
        }
    }

    private void ClearPeerSectorRetries(int peerId, int mapId)
    {
        if (_entityRetryCounts.Count == 0) return;
        List<(int PeerId, int MapId, int ThingId)>? remove = null;
        foreach (var k in _entityRetryCounts.Keys)
        {
            if (k.PeerId == peerId && (mapId < 0 || k.MapId == mapId))
                (remove ??= new()).Add(k);
        }
        if (remove != null)
        {
            for (int i = 0; i < remove.Count; i++)
                _entityRetryCounts.Remove(remove[i]);
        }
    }

    private void TriggerRateLimitedSnapshotFallback(
        int peerId,
        string reason,
        long nowMs,
        Action<int, string> triggerFullSnapshotFallback)
    {
        LastFallbackReason = reason;
        if (_lastPeerSnapshotFallbackMs.TryGetValue(peerId, out long prevMs) &&
            nowMs - prevMs < MinSnapshotFallbackIntervalMs)
        {
            SnapshotFallbacksThrottled++;
            return;
        }
        _lastPeerSnapshotFallbackMs[peerId] = nowMs;
        SnapshotFallbacksTriggered++;
        triggerFullSnapshotFallback(peerId, reason);
    }

    // ==================== Wire Codec ====================

    public static byte[] EncodeRepairBatch(TargetedRepairBatch batch)
    {
        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.RepairBatch);
        w.Write(batch.HostEpoch);
        w.Write(batch.WorldRevision);
        w.Write(batch.MapId);
        w.Write(batch.SectorIndex);
        w.Write(batch.BatchStateSeq);
        w.Write(batch.Operations.Count);
        for (int i = 0; i < batch.Operations.Count; i++)
        {
            var op = batch.Operations[i];
            w.Write((byte)op.Kind);
            w.Write(op.ThingId);
            w.Write(op.ExpectedDefName ?? string.Empty);
            w.Write(op.PosX);
            w.Write(op.PosZ);
            w.Write(op.Rot4);
            w.Write(op.AuthoritativeStateSeq);
            w.Write(op.XmlPayload ?? string.Empty);
        }
        return ms.ToArray();
    }

    public static bool TryDecodeRepairBatch(ReadOnlySpan<byte> payload, out TargetedRepairBatch? batch)
    {
        batch = null;
        if (payload.Length < 37 || payload[0] != (byte)StateIntegrityWireKind.RepairBatch)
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
            long batchSeq = r.ReadInt64();
            int count = r.ReadInt32();
            if (count < 0 || count > MaxDecodedOpsPerBatch)
                return false;
            var ops = new List<TargetedRepairOp>(count);
            for (int i = 0; i < count; i++)
            {
                var kind = (RepairOpKind)r.ReadByte();
                if (kind is < RepairOpKind.SpawnOrReplace or > RepairOpKind.DespawnGhost)
                    return false;
                int id = r.ReadInt32();
                string def = r.ReadString();
                short px = r.ReadInt16();
                short pz = r.ReadInt16();
                byte rot = r.ReadByte();
                long seq = r.ReadInt64();
                string xml = r.ReadString();
                ops.Add(new TargetedRepairOp(kind, id, def, px, pz, rot, seq, xml));
            }
            if (ms.Position != ms.Length)
                return false;
            batch = new TargetedRepairBatch(epoch, rev, mapId, sector, batchSeq, ops);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "TargetedIntegrityRepairer.DecodeBatch", ex);
            return false;
        }
    }
}
