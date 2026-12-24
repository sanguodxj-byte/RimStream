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
    DespawnGhost = 3,
    RefreshCompInPlace = 4
}

public enum RepairRetrySkipReason : byte
{
    None = 0,
    StaleSequence = 1,
    SendOrApplyFailure = 2,
    PendingDependency = 3,
    ReverifyMismatch = 4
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
    public const long NonStructuralRepairCooldownMs = 1_500;
    public const int MaxDeferredBindings = 256;
    public const int MaxDeferredBindingBytes = 256 * 1024;
    public const long DeferredBindingTtlMs = 30_000;

    public enum DeferredBindOutcome : byte
    {
        Waiting = 0,
        Bound = 1,
        TargetDestroyed = 2,
        MissingModOrTypeMismatch = 3,
        Overflowed = 4
    }

    public readonly record struct DeferredBindingKey(
        long HostEpoch,
        int MapId,
        int OwnerThingId,
        string FieldName,
        int TargetThingId);

    private sealed record DeferredBindingEntry(
        string XmlPayload,
        int EstimatedBytes,
        long RegisteredAtMs,
        long AuthoritativeStateSeq);

    private readonly Dictionary<(int PeerId, int MapId, int ThingId), int> _entityRetryCounts = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), int> _preservedUnresolvedRetries = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), string> _lastEntityDriftEvidence = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), long> _lastForensicsRequestAtMs = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), CompFieldForensicsReport> _latestClientForensics = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), ulong> _confirmedClientExtraCompHostHashes = new();
    private readonly record struct PendingRepair(long Epoch, long Revision, int Sector, long Sequence, long SentMs, bool ExpectAbsent, int RequiredMatches = 1, int ConsecutiveMatches = 0, bool SawReverify = false);
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), PendingRepair> _pendingRepairs = new();
    private readonly HashSet<(int PeerId, int MapId, int ThingId)> _deferredDependencyEntities = new();
    private readonly HashSet<(int PeerId, int MapId, int ThingId)> _staleSeqHeldEntities = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), long> _suppressedCompDriftUntilMs = new();
    private readonly Dictionary<(int PeerId, int MapId, int ThingId), ulong> _lastThrottledHostCompHash = new();
    private readonly HashSet<(int PeerId, int MapId, int ThingId)> _loggedNonStructuralThrottle = new();
    private readonly Dictionary<(int PeerId, int MapId, int SectorIndex), long> _lastSectorRepairAtMs = new();
    private readonly Dictionary<int, long> _lastPeerSnapshotFallbackMs = new();
    private readonly Dictionary<(int MapId, int ThingId), long> _clientEntityAuthoritativeSeq = new();
    private readonly Dictionary<DeferredBindingKey, DeferredBindingEntry> _deferredBindings = new();
    private readonly Dictionary<(long HostEpoch, int MapId, int TargetThingId), HashSet<DeferredBindingKey>> _deferredByTarget = new();
    private readonly HashSet<(long HostEpoch, int MapId, int TargetThingId)> _destroyedTargets = new();
    private int _deferredBindingBytes;

    public static TargetedIntegrityRepairer Shared { get; } = new();

    public long RepairBatchesSent { get; private set; }
    public long RepairOpsApplied { get; private set; }
    public long RepairsConverged { get; private set; }
    public long TotalRepairBytesSent { get; private set; }
    public long StaleOpsSkipped { get; private set; }
    public long QueueRejections { get; private set; }
    public long RetryStaleSeqSkipped { get; private set; }
    public long RetrySendOrApplyFailures { get; private set; }
    public long RetryPendingDependencies { get; private set; }
    public long RetryGenuineReverifyMismatches { get; private set; }
    public long DeferredBindingsWaiting => _deferredBindings.Count;
    public int DeferredBindingBytes => _deferredBindingBytes;
    public long DeferredBindingsBound { get; private set; }
    public long DeferredBindingsExpired { get; private set; }
    public long DeferredBindingsOverflowed { get; private set; }
    public long SnapshotFallbacksTriggered { get; private set; }
    public long SnapshotFallbacksThrottled { get; private set; }
    public string LastFallbackReason { get; private set; } = string.Empty;
    public string LastFieldDiffDiagnostic { get; private set; } = string.Empty;
    public double LastRepairApplyDurationMs { get; private set; }
    public long LastPlanSerializationCount { get; private set; }
    public long LastPlanCacheHits { get; private set; }
    public long LastPlanEstimatedBytes { get; private set; }
    public double LastPlanDurationMs { get; private set; }
    public long TotalEntitySerializations { get; private set; }
    public long CompScopedRepairsSent { get; private set; }
    public long CompScopedRepairsApplied { get; private set; }
    public long ForensicsRequestsSent { get; private set; }
    public long ForensicsReportsEvaluated { get; private set; }
    public static int LastPawnXmlParseCount { get; private set; }
    public static int LastPawnHealthLoadCount { get; private set; }
    public static int LastPawnCacheInvalidationCount { get; private set; }
    public static int LastPawnInitCount { get; private set; }
    public static long TotalPawnHealthLoads { get; private set; }

    public const string CompRepairPayloadPrefix = "__RIMCOOP_COMP__:";

    public static string PackCompRepairPayload(string compKey, string compXml) =>
        $"{CompRepairPayloadPrefix}{compKey}\n{compXml}";

    public static bool TryUnpackCompRepairPayload(string payload, out string compKey, out string compXml)
    {
        compKey = string.Empty;
        compXml = string.Empty;
        if (string.IsNullOrEmpty(payload) || !payload.StartsWith(CompRepairPayloadPrefix, StringComparison.Ordinal))
            return false;
        int nl = payload.IndexOf('\n', CompRepairPayloadPrefix.Length);
        if (nl <= CompRepairPayloadPrefix.Length || nl + 1 >= payload.Length)
            return false;
        compKey = payload[CompRepairPayloadPrefix.Length..nl];
        compXml = payload[(nl + 1)..];
        return true;
    }

    public int GetUnresolvedDriftRetryCount(int peerId, int mapId, int thingId)
    {
        var key = (peerId, mapId, thingId);
        int active = _entityRetryCounts.TryGetValue(key, out int a) ? a : 0;
        int preserved = _preservedUnresolvedRetries.TryGetValue(key, out int p) ? p : 0;
        return active + preserved;
    }

    public string GetLastEntityDriftEvidence(int peerId, int mapId, int thingId) =>
        _lastEntityDriftEvidence.TryGetValue((peerId, mapId, thingId), out var ev) ? ev : string.Empty;

    public FieldDiffForensicsResult HandleClientForensicsReportOnHost(
        int peerId,
        Map hostMap,
        CompFieldForensicsReport clientReport,
        long hostEpoch,
        long worldRevision,
        long minComparableSeq)
    {
        ForensicsReportsEvaluated++;
        var eKey = (peerId, clientReport.MapId, clientReport.ThingId);
        if (clientReport.HostEpoch == hostEpoch && clientReport.WorldRevision == worldRevision && clientReport.MapId == hostMap.uniqueID)
            _latestClientForensics[eKey] = clientReport;

        var hostThing = EntityLookup.FindThingOnMap(hostMap, clientReport.ThingId);
        var hostReport = hostThing != null
            ? SectorIntegrityReconciler.CaptureCompFieldForensics(
                hostThing,
                hostEpoch,
                worldRevision,
                hostMap.uniqueID,
                Math.Max(minComparableSeq, clientReport.AppliedStateSeq),
                nonCoreOnly: hostThing is Pawn,
                filterForPeerId: peerId)
            : null;
        var res = SectorIntegrityReconciler.CompareCompFieldSnapshots(
            hostReport,
            clientReport,
            hostEpoch,
            worldRevision,
            hostMap.uniqueID,
            minComparableSeq);
        if (res.IsComparable && res.Cause != FieldDriftCause.PendingConfirmation)
        {
            string formatted = $"cause={res.Cause},comp={res.CompKey},field={res.FieldPath},host={res.HostValue},client={res.ClientValue}";
            _lastEntityDriftEvidence[eKey] = formatted;
            LastFieldDiffDiagnostic = formatted;
            if (res.Cause == FieldDriftCause.MissingComponent &&
                string.Equals(res.Note, "extraCompOnClient", StringComparison.Ordinal) &&
                hostThing != null)
            {
                var hostDigest = SectorIntegrityReconciler.BuildEntityDigestForPeer(hostThing, peerId);
                _confirmedClientExtraCompHostHashes[eKey] = hostDigest.CompValueHash;
            }
            else
            {
                _confirmedClientExtraCompHostHashes.Remove(eKey);
            }
        }
        return res;
    }

    public void Reset()
    {
        _entityRetryCounts.Clear();
        _preservedUnresolvedRetries.Clear();
        _lastEntityDriftEvidence.Clear();
        _lastForensicsRequestAtMs.Clear();
        _latestClientForensics.Clear();
        _confirmedClientExtraCompHostHashes.Clear();
        _pendingRepairs.Clear();
        _deferredDependencyEntities.Clear();
        _staleSeqHeldEntities.Clear();
        _suppressedCompDriftUntilMs.Clear();
        _lastThrottledHostCompHash.Clear();
        _loggedNonStructuralThrottle.Clear();
        _lastSectorRepairAtMs.Clear();
        _lastPeerSnapshotFallbackMs.Clear();
        _clientEntityAuthoritativeSeq.Clear();
        _deferredBindings.Clear();
        _deferredByTarget.Clear();
        _destroyedTargets.Clear();
        _deferredBindingBytes = 0;
        RepairBatchesSent = 0;
        RepairOpsApplied = 0;
        RepairsConverged = 0;
        TotalRepairBytesSent = 0;
        StaleOpsSkipped = 0;
        QueueRejections = 0;
        RetryStaleSeqSkipped = 0;
        RetrySendOrApplyFailures = 0;
        RetryPendingDependencies = 0;
        RetryGenuineReverifyMismatches = 0;
        DeferredBindingsBound = 0;
        DeferredBindingsExpired = 0;
        DeferredBindingsOverflowed = 0;
        SnapshotFallbacksTriggered = 0;
        SnapshotFallbacksThrottled = 0;
        LastFallbackReason = string.Empty;
        LastFieldDiffDiagnostic = string.Empty;
        LastRepairApplyDurationMs = 0;
        LastPlanSerializationCount = 0;
        LastPlanCacheHits = 0;
        LastPlanEstimatedBytes = 0;
        LastPlanDurationMs = 0;
        TotalEntitySerializations = 0;
        CompScopedRepairsSent = 0;
        CompScopedRepairsApplied = 0;
        ForensicsRequestsSent = 0;
        ForensicsReportsEvaluated = 0;
        LastPawnXmlParseCount = 0;
        LastPawnHealthLoadCount = 0;
        LastPawnCacheInvalidationCount = 0;
        LastPawnInitCount = 0;
        TotalPawnHealthLoads = 0;
    }

    public void ClearClientState()
    {
        _clientEntityAuthoritativeSeq.Clear();
        _deferredBindings.Clear();
        _deferredByTarget.Clear();
        _destroyedTargets.Clear();
        _deferredBindingBytes = 0;
    }

    public DeferredBindOutcome RegisterDeferredBinding(
        long hostEpoch,
        int mapId,
        int ownerThingId,
        string fieldName,
        int targetThingId,
        string xmlPayload,
        long authoritativeStateSeq,
        long nowMs)
    {
        PruneExpiredDeferredBindings(nowMs);
        if (hostEpoch <= 0 || mapId < 0 || ownerThingId <= 0 || targetThingId <= 0 || string.IsNullOrEmpty(fieldName))
            return DeferredBindOutcome.MissingModOrTypeMismatch;
        if (_destroyedTargets.Contains((hostEpoch, mapId, targetThingId)))
            return DeferredBindOutcome.TargetDestroyed;

        var key = new DeferredBindingKey(hostEpoch, mapId, ownerThingId, fieldName, targetThingId);
        int estimatedBytes = (xmlPayload?.Length ?? 0) * sizeof(char) + fieldName.Length * sizeof(char) + 64;

        if (_deferredBindings.TryGetValue(key, out var existing))
        {
            int nextBytes = _deferredBindingBytes - existing.EstimatedBytes + estimatedBytes;
            if (nextBytes > MaxDeferredBindingBytes)
            {
                DeferredBindingsOverflowed++;
                return DeferredBindOutcome.Overflowed;
            }
            _deferredBindingBytes = nextBytes;
            _deferredBindings[key] = new DeferredBindingEntry(xmlPayload ?? string.Empty, estimatedBytes, nowMs, authoritativeStateSeq);
            return DeferredBindOutcome.Waiting;
        }

        if (_deferredBindings.Count >= MaxDeferredBindings ||
            _deferredBindingBytes + estimatedBytes > MaxDeferredBindingBytes)
        {
            DeferredBindingsOverflowed++;
            return DeferredBindOutcome.Overflowed;
        }

        _deferredBindings[key] = new DeferredBindingEntry(xmlPayload ?? string.Empty, estimatedBytes, nowMs, authoritativeStateSeq);
        _deferredBindingBytes += estimatedBytes;
        var targetKey = (hostEpoch, mapId, targetThingId);
        if (!_deferredByTarget.TryGetValue(targetKey, out var set))
        {
            set = new HashSet<DeferredBindingKey>();
            _deferredByTarget[targetKey] = set;
        }
        set.Add(key);
        return DeferredBindOutcome.Waiting;
    }

    public int NotifyTargetThingArrived(long hostEpoch, Map? map, int targetThingId, long nowMs)
    {
        if (map == null || map.Disposed || hostEpoch <= 0 || targetThingId <= 0)
            return 0;
        PruneExpiredDeferredBindings(nowMs);
        var targetKey = (hostEpoch, map.uniqueID, targetThingId);
        _destroyedTargets.Remove(targetKey);
        if (!_deferredByTarget.TryGetValue(targetKey, out var waitingKeys) || waitingKeys.Count == 0)
            return 0;

        var snapshotKeys = waitingKeys.ToArray();
        int boundCount = 0;
        for (int i = 0; i < snapshotKeys.Length; i++)
        {
            var key = snapshotKeys[i];
            if (!_deferredBindings.TryGetValue(key, out var entry))
                continue;
            var owner = EntityLookup.FindThingOnMap(map, key.OwnerThingId);
            if (owner == null)
            {
                RemoveDeferredBindingEntry(key);
                continue;
            }
            if (TryRebindUnresolvedThingReferences(map, owner, entry.XmlPayload))
            {
                // All cross-references in owner's XML payload resolved; clear every waiting deferred entry
                // for this owner so an earlier target that arrived while another target was still missing
                // cannot leak until TTL expiry or block RecordClientEntitySequence.
                int clearedForOwner = RemoveDeferredBindingsForOwner(hostEpoch, map.uniqueID, key.OwnerThingId);
                if (clearedForOwner == 0)
                {
                    RemoveDeferredBindingEntry(key);
                    clearedForOwner = 1;
                }
                RecordClientEntitySequence(map.uniqueID, key.OwnerThingId, entry.AuthoritativeStateSeq);
                DeferredBindingsBound += clearedForOwner;
                boundCount += clearedForOwner;
            }
        }
        return boundCount;
    }

    public int NotifyTargetThingDestroyed(long hostEpoch, int mapId, int targetThingId)
    {
        if (hostEpoch <= 0 || mapId < 0 || targetThingId <= 0)
            return 0;
        var targetKey = (hostEpoch, mapId, targetThingId);
        _destroyedTargets.Add(targetKey);
        if (!_deferredByTarget.TryGetValue(targetKey, out var waitingKeys) || waitingKeys.Count == 0)
            return 0;
        var snapshot = waitingKeys.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
            RemoveDeferredBindingEntry(snapshot[i]);
        return snapshot.Length;
    }

    public bool HasWaitingDeferredBindingsForOwner(long hostEpoch, int mapId, int ownerThingId)
    {
        foreach (var k in _deferredBindings.Keys)
        {
            if (k.HostEpoch == hostEpoch && k.MapId == mapId && k.OwnerThingId == ownerThingId)
                return true;
        }
        return false;
    }

    public int PruneExpiredDeferredBindings(long nowMs)
    {
        if (_deferredBindings.Count == 0)
            return 0;
        List<DeferredBindingKey>? expired = null;
        foreach (var kv in _deferredBindings)
        {
            if (nowMs >= kv.Value.RegisteredAtMs && nowMs - kv.Value.RegisteredAtMs > DeferredBindingTtlMs)
                (expired ??= new()).Add(kv.Key);
        }
        if (expired == null)
            return 0;
        for (int i = 0; i < expired.Count; i++)
        {
            RemoveDeferredBindingEntry(expired[i]);
            DeferredBindingsExpired++;
        }
        return expired.Count;
    }

    private int RemoveDeferredBindingsForOwner(long hostEpoch, int mapId, int ownerThingId)
    {
        if (_deferredBindings.Count == 0)
            return 0;
        List<DeferredBindingKey>? toRemove = null;
        foreach (var k in _deferredBindings.Keys)
        {
            if (k.HostEpoch == hostEpoch && k.MapId == mapId && k.OwnerThingId == ownerThingId)
                (toRemove ??= new()).Add(k);
        }
        if (toRemove == null)
            return 0;
        for (int i = 0; i < toRemove.Count; i++)
            RemoveDeferredBindingEntry(toRemove[i]);
        return toRemove.Count;
    }

    private void RemoveDeferredBindingEntry(DeferredBindingKey key)
    {
        if (_deferredBindings.Remove(key, out var entry))
        {
            _deferredBindingBytes = Math.Max(0, _deferredBindingBytes - entry.EstimatedBytes);
        }
        var targetKey = (key.HostEpoch, key.MapId, key.TargetThingId);
        if (_deferredByTarget.TryGetValue(targetKey, out var set))
        {
            set.Remove(key);
            if (set.Count == 0)
                _deferredByTarget.Remove(targetKey);
        }
    }

    private bool TryDeferMissingCrossBatchThingReferences(
        long hostEpoch,
        Map map,
        Thing owner,
        string xmlPayload,
        long authoritativeStateSeq,
        long nowMs)
    {
        if (string.IsNullOrWhiteSpace(xmlPayload) || xmlPayload.IndexOf("Thing_", StringComparison.Ordinal) < 0)
            return false;

        try
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var sr = new StringReader(xmlPayload))
            using (var xr = XmlReader.Create(sr, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                doc.Load(xr);
            }
            var root = doc.DocumentElement;
            if (root == null) return false;
            XmlNode thingNode = root["thing"] ?? (XmlNode)root;

            int missingRegistered = 0;
            List<DeferredBindingKey>? addedThisCall = null;
            foreach (XmlNode child in thingNode.ChildNodes)
            {
                if (child is not XmlElement el)
                    continue;
                if (!el.HasChildNodes || el.FirstChild is not XmlElement)
                {
                    if (TryExtractUnresolvedMapThingId(map, el.InnerText, out int targetTid))
                    {
                        var outc = RegisterDeferredBinding(hostEpoch, map.uniqueID, owner.thingIDNumber, el.Name, targetTid, xmlPayload, authoritativeStateSeq, nowMs);
                        if (outc != DeferredBindOutcome.Waiting)
                        {
                            if (addedThisCall != null)
                            {
                                for (int r = 0; r < addedThisCall.Count; r++)
                                    RemoveDeferredBindingEntry(addedThisCall[r]);
                            }
                            return false;
                        }
                        (addedThisCall ??= new()).Add(new DeferredBindingKey(hostEpoch, map.uniqueID, owner.thingIDNumber, el.Name, targetTid));
                        missingRegistered++;
                    }
                }
                else
                {
                    foreach (XmlNode li in el.ChildNodes)
                    {
                        if (li is XmlElement liEl && TryExtractUnresolvedMapThingId(map, liEl.InnerText, out int listTid))
                        {
                            var outc = RegisterDeferredBinding(hostEpoch, map.uniqueID, owner.thingIDNumber, el.Name, listTid, xmlPayload, authoritativeStateSeq, nowMs);
                            if (outc != DeferredBindOutcome.Waiting)
                            {
                                if (addedThisCall != null)
                                {
                                    for (int r = 0; r < addedThisCall.Count; r++)
                                        RemoveDeferredBindingEntry(addedThisCall[r]);
                                }
                                return false;
                            }
                            (addedThisCall ??= new()).Add(new DeferredBindingKey(hostEpoch, map.uniqueID, owner.thingIDNumber, el.Name, listTid));
                            missingRegistered++;
                        }
                    }
                }
            }
            return missingRegistered > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtractUnresolvedMapThingId(Map map, string? rawText, out int targetThingId)
    {
        targetThingId = 0;
        if (string.IsNullOrWhiteSpace(rawText))
            return false;
        string trimmed = rawText.Trim();
        if (!trimmed.StartsWith("Thing_", StringComparison.Ordinal))
            return false;
        int lastUnderscore = trimmed.LastIndexOf('_');
        if (lastUnderscore <= 5 || lastUnderscore + 1 >= trimmed.Length)
            return false;
        if (!int.TryParse(trimmed.AsSpan(lastUnderscore + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int tid) || tid <= 0)
            return false;
        if (EntityLookup.FindThingOnMap(map, tid) != null)
            return false;
        targetThingId = tid;
        return true;
    }

    public void RecordClientEntitySequence(int mapId, int thingId, long stateSeq)
    {
        if (mapId < 0 || thingId < 0 || stateSeq <= 0) return;
        if (!_clientEntityAuthoritativeSeq.TryGetValue((mapId, thingId), out long prev) || stateSeq > prev)
            _clientEntityAuthoritativeSeq[(mapId, thingId)] = stateSeq;
    }

    public long GetClientEntitySequence(int mapId, int thingId) =>
        _clientEntityAuthoritativeSeq.TryGetValue((mapId, thingId), out long seq) ? seq : 0;

    internal static string DescribeDriftFieldEvidence(
        Thing? hostThing,
        Thing? clientThing,
        bool nonCoreOnly,
        out bool isVerifiedDiff)
    {
        if (hostThing != null &&
            clientThing != null &&
            string.Equals(hostThing.def?.defName, clientThing.def?.defName, StringComparison.Ordinal) &&
            SectorIntegrityReconciler.TryDescribeFirstFieldDiff(hostThing, clientThing, nonCoreOnly, out string firstDiff))
        {
            isVerifiedDiff = true;
            return $"firstDiff={firstDiff}";
        }

        isVerifiedDiff = false;
        string hostSample = SectorIntegrityReconciler.DescribeCompDigestFields(
            hostThing,
            nonCoreOnly: nonCoreOnly,
            maxEntries: 1);
        return $"hostSampleField={hostSample} (pendingClientConfirmation)";
    }

    public int GetEntityRetryCount(int peerId, int mapId, int thingId) =>
        _entityRetryCounts.TryGetValue((peerId, mapId, thingId), out int count) ? count : 0;

    public void RecordEntityRepairOutcome(int peerId, int mapId, int thingId, RepairRetrySkipReason reason)
    {
        var eKey = (peerId, mapId, thingId);
        switch (reason)
        {
            case RepairRetrySkipReason.StaleSequence:
                RetryStaleSeqSkipped++;
                _staleSeqHeldEntities.Add(eKey);
                break;
            case RepairRetrySkipReason.SendOrApplyFailure:
                RetrySendOrApplyFailures++;
                break;
            case RepairRetrySkipReason.PendingDependency:
                RetryPendingDependencies++;
                _deferredDependencyEntities.Add(eKey);
                break;
            case RepairRetrySkipReason.ReverifyMismatch:
                RetryGenuineReverifyMismatches++;
                _deferredDependencyEntities.Remove(eKey);
                _staleSeqHeldEntities.Remove(eKey);
                _entityRetryCounts[eKey] = (_entityRetryCounts.TryGetValue(eKey, out int prev) ? prev : 0) + 1;
                break;
        }
    }

    private const IntegrityMismatchFlags NonStructuralDriftMask =
        IntegrityMismatchFlags.ComponentValueDrift |
        IntegrityMismatchFlags.PawnHealthDrift |
        IntegrityMismatchFlags.PawnHoldingDrift;

    internal static bool HasDirectlyHeldNonCoreCompItems(Thing? hostThing)
    {
        if (hostThing == null) return false;
        static bool HolderHasModCompItem(IThingHolder holder)
        {
            ThingOwner? held = null;
            try { held = holder.GetDirectlyHeldThings(); } catch { }
            if (held == null || held.Count == 0) return false;
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i] is ThingWithComps { AllComps: { Count: > 0 } itemComps })
                {
                    for (int c = 0; c < itemComps.Count; c++)
                    {
                        var comp = itemComps[c];
                        if (comp != null && ThingScribeSerializer.IsNonCoreModType(comp.GetType()))
                            return true;
                    }
                }
            }
            return false;
        }

        if (hostThing is not Pawn && hostThing is IThingHolder directHolder && HolderHasModCompItem(directHolder))
            return true;
        if (hostThing is not Pawn && hostThing is ThingWithComps { AllComps: { Count: > 0 } comps })
        {
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is IThingHolder compHolder && HolderHasModCompItem(compHolder))
                    return true;
            }
        }
        return false;
    }

    internal static bool IsThrottleableInPlaceDrift(Thing? hostThing, IntegrityMismatchFlags flags)
    {
        if (flags == IntegrityMismatchFlags.None)
            return false;
        var allowed = NonStructuralDriftMask;
        if (HasDirectlyHeldNonCoreCompItems(hostThing))
            allowed |= IntegrityMismatchFlags.ReferenceDrift;
        return (flags & allowed) != 0 && (flags & ~allowed) == 0;
    }

    public bool IsSuppressedNonStructuralDrift(
        int peerId,
        int mapId,
        int thingId,
        IntegrityMismatchFlags flags,
        long nowMs,
        Thing? hostThing = null)
    {
        if (!IsThrottleableInPlaceDrift(hostThing, flags))
            return false;
        return _suppressedCompDriftUntilMs.TryGetValue((peerId, mapId, thingId), out long suppressUntilMs) &&
               nowMs < suppressUntilMs;
    }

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
        Action<int, string> triggerFullSnapshotFallback,
        Func<int, Thing?>? clientThingLookup = null,
        Func<int, byte[], bool>? sendForensicsToPeer = null)
    {
        var sectorKey = (peerId, report.MapId, report.SectorIndex);
        if (report.HostEpoch == hostEpoch && report.WorldRevision == worldRevision &&
            report.MapId == hostMap.uniqueID && report.AppliedStateSeq <= currentStateSeq &&
            _pendingRepairs.Count > 0)
        {
            HashSet<int>? stillDriftingIds = null;
            if (diffs.Count > 0)
            {
                stillDriftingIds = new HashSet<int>(diffs.Count);
                for (int i = 0; i < diffs.Count; i++)
                    stillDriftingIds.Add(diffs[i].ThingId);
            }
            if (ConfirmReportedRepairs(peerId, report, stillDriftingIds, out bool countTowardConverged) &&
                countTowardConverged && diffs.Count == 0)
            {
                RepairsConverged++;
            }
        }
        if (diffs.Count == 0)
        {
            if (report.HostEpoch != hostEpoch || report.WorldRevision != worldRevision ||
                report.MapId != hostMap.uniqueID || report.AppliedStateSeq > currentStateSeq)
                return false;
            if (nowMs >= 0 && FeatureFaultRegistry.Shared.Count > 0)
            {
                FeatureFaultRegistry.Shared.NotifyAuthoritativeReconciliationConverged(
                    nowMs,
                    Math.Max(1L, hostEpoch).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    FeatureFaultRole.Host, verified: key => key.MapId == report.MapId &&
                        key.TargetId > 0 && report.SuppressedLocalThingIds?.Contains(key.TargetId) != true &&
                        report.Entities.Any(e => e.ThingId == key.TargetId) &&
                        SectorIntegrityReconciler.Shared.GetEntityMutationSeq(report.MapId, key.TargetId) <= report.AppliedStateSeq,
                    verifiedThrough: report.AppliedStateSeq);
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

        // R622: If Host Scribe is currently active or a synchronous LongEvent (such as Autosaver.DoAutosave)
        // is queued/running, TrySaveXml intentionally defers serialization. Defer repair planning cleanly
        // without incrementing per-entity retry counts or triggering RepairSerializeFailed full-world snapshots.
        if (ThingScribeSerializer.IsScribeOrLongEventBusy)
        {
            return true;
        }

        // Filter suppressed non-structural value/health drift entities and check retry exhaustion BEFORE
        // enforcing MaxRootObjectsPerBatch, so a cluster of suppressed ticking/mod comps or continuously
        // ticking Hediff severities (e.g. hives/glowpods/larvae) does not falsely trip RootObjectCountExceeded
        // or force a 17 MB full-world snapshot reload loop.
        List<EntityIntegrityDiff>? activeDiffs = null;
        for (int i = 0; i < diffs.Count; i++)
        {
            var d = diffs[i];
            var eKey = (peerId, report.MapId, d.ThingId);
            bool isNonStructuralDriftOnly = IsThrottleableInPlaceDrift(d.HostThing, d.Flags);
            if (d.Flags == IntegrityMismatchFlags.ComponentValueDrift &&
                _confirmedClientExtraCompHostHashes.TryGetValue(eKey, out ulong confirmedHostHash))
            {
                if (confirmedHostHash == d.HostCompValueHash)
                {
                    _lastThrottledHostCompHash[eKey] = d.HostCompValueHash;
                    _suppressedCompDriftUntilMs[eKey] = nowMs + NonStructuralDriftSuppressMs;
                    _entityRetryCounts.Remove(eKey);
                    _pendingRepairs.Remove(eKey);
                    continue;
                }
                _confirmedClientExtraCompHostHashes.Remove(eKey);
            }
            if (isNonStructuralDriftOnly &&
                d.HostCompValueHash != 0UL &&
                _lastThrottledHostCompHash.TryGetValue(eKey, out ulong prevThrottledHostHash) &&
                prevThrottledHostHash != 0UL &&
                prevThrottledHostHash != d.HostCompValueHash)
            {
                // R627: Real authoritative Host state changed since last throttle -> wake immediately.
                _suppressedCompDriftUntilMs.Remove(eKey);
                _preservedUnresolvedRetries.Remove(eKey);
                _lastThrottledHostCompHash.Remove(eKey);
            }
            if (isNonStructuralDriftOnly &&
                _suppressedCompDriftUntilMs.TryGetValue(eKey, out long suppressUntilMs) &&
                nowMs < suppressUntilMs)
            {
                continue;
            }

            if (_staleSeqHeldEntities.Contains(eKey) || _deferredDependencyEntities.Contains(eKey))
            {
                // Stale sequence or waiting cross-batch dependency does not count toward structural retry exhaustion.
                activeDiffs ??= new List<EntityIntegrityDiff>(diffs.Count);
                activeDiffs.Add(d);
                continue;
            }

            // R617: Do not count or re-dispatch repairs for entities whose normal authoritative spawn/mutation
            // delta or already-dispatched targeted repair batch has not yet reached report.AppliedStateSeq.
            if (SectorIntegrityReconciler.Shared.GetEntityMutationSeq(report.MapId, d.ThingId) > report.AppliedStateSeq)
            {
                RetryStaleSeqSkipped++;
                continue;
            }
            if (!report.IsReverify &&
                _pendingRepairs.TryGetValue(eKey, out var pendingInFlight) &&
                pendingInFlight.Epoch == hostEpoch &&
                pendingInFlight.Revision == worldRevision &&
                report.AppliedStateSeq < pendingInFlight.Sequence &&
                nowMs >= pendingInFlight.SentMs &&
                nowMs - pendingInFlight.SentMs < MinRepairIntervalMs)
            {
                RetryStaleSeqSkipped++;
                continue;
            }

            int priorAttempts = _entityRetryCounts.TryGetValue(eKey, out int c) ? c : 0;
            bool missingFreshForensics =
                !_latestClientForensics.TryGetValue(eKey, out var existingForensics) ||
                existingForensics.HostEpoch != hostEpoch ||
                existingForensics.WorldRevision != worldRevision ||
                existingForensics.AppliedStateSeq < report.AppliedStateSeq;
            if (sendForensicsToPeer != null &&
                isNonStructuralDriftOnly && (missingFreshForensics || priorAttempts >= 1 || report.IsReverify) && d.HostThing != null)
            {
                // Request rate-limited client field forensics as soon as an uncached drift target is spotted
                // so retry #1 and throttle diagnostics already possess confirmed field-level evidence.
                if (!_lastForensicsRequestAtMs.TryGetValue(eKey, out long lastReqMs) ||
                    nowMs - lastReqMs >= SectorIntegrityReconciler.MinForensicsIntervalMs)
                {
                    _lastForensicsRequestAtMs[eKey] = nowMs;
                    var freq = new CompFieldForensicsRequest(
                        hostEpoch,
                        worldRevision,
                        report.MapId,
                        d.ThingId,
                        report.AppliedStateSeq,
                        NonCoreOnly: d.HostThing is Pawn);
                    if (sendForensicsToPeer(peerId, SectorIntegrityReconciler.EncodeForensicsRequest(freq)))
                        ForensicsRequestsSent++;
                }
            }
            if (priorAttempts >= MaxRetriesPerEntity)
            {
                // A non-structural ComponentValueDrift / continuous PawnHealthDrift that fails to converge
                // after targeted RefreshInPlace retries must NOT trigger a 17 MB full-world snapshot reload loop
                // that tears down the Client's live Game every 30s.
                if (isNonStructuralDriftOnly)
                {
                    int totalUnresolved = (_preservedUnresolvedRetries.TryGetValue(eKey, out int prevPres) ? prevPres : 0) + priorAttempts;
                    _preservedUnresolvedRetries[eKey] = totalUnresolved;
                    _lastThrottledHostCompHash[eKey] = d.HostCompValueHash;
                    // R627: Cycle #1 resumes promptly after NonStructuralRepairCooldownMs (1,500 ms) for transient
                    // tick races; repeated identical non-converging cycles back off exponentially up to 10 minutes
                    // so un-scribable mod runtime fields never churn full-Pawn XML Scribe every 1.5s forever.
                    int cycle = Math.Max(1, totalUnresolved / MaxRetriesPerEntity);
                    long cooldownMs = cycle <= 1
                        ? NonStructuralRepairCooldownMs
                        : Math.Min(NonStructuralDriftSuppressMs, NonStructuralRepairCooldownMs * (1L << Math.Min(9, cycle - 1)));
                    _suppressedCompDriftUntilMs[eKey] = nowMs + cooldownMs;
                    _entityRetryCounts.Remove(eKey);
                    _pendingRepairs.Remove(eKey);
                    _deferredDependencyEntities.Remove(eKey);
                    _staleSeqHeldEntities.Remove(eKey);
                    string compHint = DescribeNonCoreComps(d.HostThing);
                    Thing? clientThing = clientThingLookup?.Invoke(d.ThingId);
                    string fieldEvidence = _lastEntityDriftEvidence.TryGetValue(eKey, out var cachedForensics) && !string.IsNullOrEmpty(cachedForensics)
                        ? cachedForensics
                        : DescribeDriftFieldEvidence(
                            d.HostThing,
                            clientThing,
                            nonCoreOnly: d.HostThing is Pawn,
                            out _);
                    _lastEntityDriftEvidence[eKey] = fieldEvidence;
                    LastFieldDiffDiagnostic = fieldEvidence;
                    if (_loggedNonStructuralThrottle.Add(eKey))
                    {
                        Log.Message(
                            $"[RimCoop.Mirror] Throttling repeated non-structural {d.Flags} targeted refresh for peer {peerId} (full-snapshot fallback suppressed; thingId={d.ThingId}, def={d.HostDefName}, {fieldEvidence}, hostHash=0x{d.HostCompValueHash:X16}, clientHash=0x{d.ClientCompValueHash:X16}, comps={compHint}, attempts={priorAttempts}, cooldownMs={NonStructuralRepairCooldownMs}).");
                    }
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

        // Per-plan cache (strictly scoped to this single HandleEvaluatedDiffsOnHost call — never reused across rounds).
        long planStarted = Stopwatch.GetTimestamp();
        int planSerializations = 0;
        int planCacheHits = 0;
        var xmlCache = new Dictionary<(int Id, bool IncludeInnerPawn), (bool Ok, string Xml)>(diffs.Count);
        var depCache = new Dictionary<int, List<Thing>>();
        const int BatchHeaderWireBytes = 1 + 8 + 8 + 4 + 4 + 8 + 4; // 37 bytes

        bool TrySerializeCached(Thing thing, bool includeEmbeddedInnerPawn, out string xml)
        {
            var cacheKey = (thing.thingIDNumber, includeEmbeddedInnerPawn);
            if (xmlCache.TryGetValue(cacheKey, out var cached))
            {
                planCacheHits++;
                xml = cached.Xml;
                return cached.Ok;
            }
            planSerializations++;
            TotalEntitySerializations++;
            bool ok = ThingScribeSerializer.TrySerializeThing(thing, out xml, includeEmbeddedInnerPawn);
            xmlCache[cacheKey] = (ok, ok ? xml : string.Empty);
            return ok;
        }

        List<Thing> GetDepsCached(Thing root)
        {
            int id = root.thingIDNumber;
            if (depCache.TryGetValue(id, out var cached))
            {
                planCacheHits++;
                return cached;
            }
            var list = new List<Thing>();
            foreach (var dep in EnumerateDirectThingDependencies(root))
                list.Add(dep);
            depCache[id] = list;
            return list;
        }

        bool TryCollectDeltaOpsForRoot(
            EntityIntegrityDiff d,
            HashSet<int> alreadyScheduled,
            out List<TargetedRepairOp> deltaSpawn,
            out List<TargetedRepairOp> deltaRefresh,
            out List<TargetedRepairOp> deltaDespawn,
            out int deltaWireBytes,
            out int failedId)
        {
            deltaSpawn = new List<TargetedRepairOp>();
            deltaRefresh = new List<TargetedRepairOp>();
            deltaDespawn = new List<TargetedRepairOp>();
            deltaWireBytes = 0;
            failedId = -1;
            var localAdded = new HashSet<int>();

            // 1. Referenced dependencies first so cross-references bind on pass 1
            if (d.HostThing != null && (d.Flags & IntegrityMismatchFlags.ReferenceDrift) != 0)
            {
                var deps = GetDepsCached(d.HostThing);
                for (int j = 0; j < deps.Count; j++)
                {
                    var dep = deps[j];
                    if (dep.Map != hostMap || alreadyScheduled.Contains(dep.thingIDNumber) || localAdded.Contains(dep.thingIDNumber))
                        continue;
                    bool depHasDiff = diffById.TryGetValue(dep.thingIDNumber, out var depDiff);
                    bool depInSameReportedSector =
                        report.SectorIndex == SectorIntegrityReconciler.AllSectorsIndex ||
                        SectorIntegrityReconciler.ComputeSectorIndex(hostMap, dep.Position) == report.SectorIndex;
                    if (!depHasDiff && depInSameReportedSector)
                        continue;
                    if (!localAdded.Add(dep.thingIDNumber))
                        continue;
                    bool depMissing = !depInSameReportedSector ||
                                      (depHasDiff &&
                                       (depDiff.Flags & (IntegrityMismatchFlags.MissingOnClient | IntegrityMismatchFlags.DefMismatch)) != 0);
                    if (!TrySerializeCached(dep, includeEmbeddedInnerPawn: depMissing, out string depXml))
                        continue;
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
                    deltaWireBytes += EstimateRepairOpWireBytes(op);
                    if (kind == RepairOpKind.SpawnOrReplace) deltaSpawn.Add(op);
                    else deltaRefresh.Add(op);
                }
            }

            // 2. Root operation itself
            if (!alreadyScheduled.Contains(d.ThingId) && localAdded.Add(d.ThingId))
            {
                if ((d.Flags & IntegrityMismatchFlags.ExtraGhostOnClient) != 0)
                {
                    var op = new TargetedRepairOp(
                        RepairOpKind.DespawnGhost,
                        d.ThingId,
                        d.HostDefName,
                        0, 0, 0,
                        currentStateSeq,
                        string.Empty);
                    deltaWireBytes += EstimateRepairOpWireBytes(op);
                    deltaDespawn.Add(op);
                }
                else if (d.HostThing != null && !d.HostThing.Destroyed && d.HostThing.Spawned)
                {
                    bool needSpawnOrReplace = (d.Flags & (IntegrityMismatchFlags.MissingOnClient | IntegrityMismatchFlags.DefMismatch)) != 0;
                    // R5-04: Component-scoped targeted repair when drift is purely ComponentValueDrift (or known unique comp diff),
                    // component identity is provably unique, and dependencies are ready — skipping Pawn hediffSet & unrelated comps!
                    if (!needSpawnOrReplace &&
                        d.Flags == IntegrityMismatchFlags.ComponentValueDrift &&
                        TryPlanSingleCompScopedRepair(peerId, report, d.HostThing, hostEpoch, worldRevision, clientThingLookup?.Invoke(d.ThingId), out string targetCompKey, out string compXml, out bool deferWaitOnly))
                    {
                        if (deferWaitOnly)
                        {
                            RecordEntityRepairOutcome(peerId, report.MapId, d.ThingId, RepairRetrySkipReason.PendingDependency);
                            return true;
                        }
                        var compOp = new TargetedRepairOp(
                            RepairOpKind.RefreshCompInPlace,
                            d.ThingId,
                            d.HostThing.def?.defName ?? string.Empty,
                            (short)d.HostThing.Position.x,
                            (short)d.HostThing.Position.z,
                            d.HostThing.Rotation.AsByte,
                            currentStateSeq,
                            PackCompRepairPayload(targetCompKey, compXml));
                        deltaWireBytes += EstimateRepairOpWireBytes(compOp);
                        deltaRefresh.Add(compOp);
                        return true;
                    }

                    if (!TrySerializeCached(d.HostThing, includeEmbeddedInnerPawn: needSpawnOrReplace, out string xml))
                    {
                        failedId = d.ThingId;
                        return false;
                    }
                    var op = new TargetedRepairOp(
                        needSpawnOrReplace ? RepairOpKind.SpawnOrReplace : RepairOpKind.RefreshInPlace,
                        d.ThingId,
                        d.HostThing.def?.defName ?? string.Empty,
                        (short)d.HostThing.Position.x,
                        (short)d.HostThing.Position.z,
                        d.HostThing.Rotation.AsByte,
                        currentStateSeq,
                        xml);
                    deltaWireBytes += EstimateRepairOpWireBytes(op);
                    if (needSpawnOrReplace) deltaSpawn.Add(op);
                    else deltaRefresh.Add(op);
                }
            }

            return true;
        }

        // Fast path: entire sector's repair plan fits within a single standard 16-op / 192 KiB batch
        if (diffs.Count <= MaxRootObjectsPerBatch)
        {
            var fastScheduled = new HashSet<int>();
            var fastSpawn = new List<TargetedRepairOp>();
            var fastRefresh = new List<TargetedRepairOp>();
            var fastDespawn = new List<TargetedRepairOp>();
            int fastBytes = BatchHeaderWireBytes;

            for (int i = 0; i < diffs.Count; i++)
            {
                if (!TryCollectDeltaOpsForRoot(
                        diffs[i],
                        fastScheduled,
                        out var dSpawn,
                        out var dRefresh,
                        out var dDespawn,
                        out int dBytes,
                        out int failedThingId))
                {
                    LastPlanSerializationCount = planSerializations;
                    LastPlanCacheHits = planCacheHits;
                    LastPlanEstimatedBytes = 0;
                    LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                    if (ThingScribeSerializer.IsScribeOrLongEventBusy)
                        return true;
                    TriggerRateLimitedSnapshotFallback(
                        peerId,
                        $"RepairSerializeFailed(thingId={failedThingId})",
                        nowMs,
                        triggerFullSnapshotFallback);
                    return false;
                }

                for (int k = 0; k < dSpawn.Count; k++) { fastScheduled.Add(dSpawn[k].ThingId); fastSpawn.Add(dSpawn[k]); }
                for (int k = 0; k < dRefresh.Count; k++) { fastScheduled.Add(dRefresh[k].ThingId); fastRefresh.Add(dRefresh[k]); }
                for (int k = 0; k < dDespawn.Count; k++) { fastScheduled.Add(dDespawn[k].ThingId); fastDespawn.Add(dDespawn[k]); }
                fastBytes += dBytes;
            }

            int fastCount = fastSpawn.Count + fastRefresh.Count + fastDespawn.Count;
            if (fastCount == 0)
            {
                LastPlanSerializationCount = planSerializations;
                LastPlanCacheHits = planCacheHits;
                LastPlanEstimatedBytes = 0;
                LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                return true;
            }

            if (fastCount <= MaxRootObjectsPerBatch && fastBytes <= MaxPayloadBytesPerBatch)
            {
                orderedOps = new List<TargetedRepairOp>(fastCount);
                orderedOps.AddRange(fastSpawn);
                orderedOps.AddRange(fastRefresh);
                orderedOps.AddRange(fastDespawn);
                var fullBatch = new TargetedRepairBatch(hostEpoch, worldRevision, report.MapId, report.SectorIndex, currentStateSeq, orderedOps);
                byte[] fullWire = EncodeRepairBatch(fullBatch);
                if (fullWire.Length <= MaxPayloadBytesPerBatch)
                {
                    selectedDiffs = activeDiffs;
                    wire = fullWire;
                    LastPlanSerializationCount = planSerializations;
                    LastPlanCacheHits = planCacheHits;
                    LastPlanEstimatedBytes = fastBytes;
                    LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                    goto SendBatch;
                }
            }
        }

        // Chunked multi-pass path: greedily pack a non-empty subset (<= 16 ops, <= 192 KiB; or 1 oversized
        // modded root entity + its missing dependencies up to MaxSingleRootPayloadBytes = 2 MiB) using the
        // per-plan cache and incremental byte accounting so every object is serialized at most once per plan.
        var prioritized = new List<EntityIntegrityDiff>(diffs.Count);
        for (int i = 0; i < diffs.Count; i++)
            prioritized.Add(diffs[i]);
        prioritized.Sort(static (a, b) => GetRepairDiffPriority(a.Flags).CompareTo(GetRepairDiffPriority(b.Flags)));

        selectedDiffs = new List<EntityIntegrityDiff>(Math.Min(MaxRootObjectsPerBatch, prioritized.Count));
        var committedScheduled = new HashSet<int>();
        var committedSpawn = new List<TargetedRepairOp>();
        var committedRefresh = new List<TargetedRepairOp>();
        var committedDespawn = new List<TargetedRepairOp>();
        int committedOpsCount = 0;
        int committedWireBytes = BatchHeaderWireBytes;

        for (int i = 0; i < prioritized.Count; i++)
        {
            if (selectedDiffs.Count >= MaxRootObjectsPerBatch)
                break;

            if (!TryCollectDeltaOpsForRoot(
                    prioritized[i],
                    committedScheduled,
                    out var dSpawn,
                    out var dRefresh,
                    out var dDespawn,
                    out int dBytes,
                    out int failedId))
            {
                LastPlanSerializationCount = planSerializations;
                LastPlanCacheHits = planCacheHits;
                LastPlanEstimatedBytes = 0;
                LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                if (ThingScribeSerializer.IsScribeOrLongEventBusy)
                    return true;
                TriggerRateLimitedSnapshotFallback(
                    peerId,
                    $"RepairSerializeFailed(thingId={failedId})",
                    nowMs,
                    triggerFullSnapshotFallback);
                return false;
            }

            int deltaOpsCount = dSpawn.Count + dRefresh.Count + dDespawn.Count;
            if (deltaOpsCount == 0)
                continue;

            bool isSingleRoot = selectedDiffs.Count == 0;
            int maxOpsAllowed = isSingleRoot ? MaxDecodedOpsPerBatch : MaxRootObjectsPerBatch;
            int maxBytesAllowed = isSingleRoot ? MaxSingleRootPayloadBytes : MaxPayloadBytesPerBatch;
            int nextOpsCount = committedOpsCount + deltaOpsCount;
            int nextWireBytes = committedWireBytes + dBytes;

            if (nextOpsCount > maxOpsAllowed)
            {
                if (isSingleRoot)
                {
                    LastPlanSerializationCount = planSerializations;
                    LastPlanCacheHits = planCacheHits;
                    LastPlanEstimatedBytes = nextWireBytes;
                    LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                    TriggerRateLimitedSnapshotFallback(
                        peerId,
                        $"ExpandedRepairObjectCountExceeded({nextOpsCount}>{maxOpsAllowed})",
                        nowMs,
                        triggerFullSnapshotFallback);
                    return false;
                }
                continue;
            }

            if (nextWireBytes > maxBytesAllowed)
            {
                if (isSingleRoot)
                {
                    LastPlanSerializationCount = planSerializations;
                    LastPlanCacheHits = planCacheHits;
                    LastPlanEstimatedBytes = nextWireBytes;
                    LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;
                    TriggerRateLimitedSnapshotFallback(
                        peerId,
                        $"RepairBytesExceeded({nextWireBytes}>{maxBytesAllowed})",
                        nowMs,
                        triggerFullSnapshotFallback);
                    return false;
                }
                continue;
            }

            selectedDiffs.Add(prioritized[i]);
            for (int k = 0; k < dSpawn.Count; k++) { committedScheduled.Add(dSpawn[k].ThingId); committedSpawn.Add(dSpawn[k]); }
            for (int k = 0; k < dRefresh.Count; k++) { committedScheduled.Add(dRefresh[k].ThingId); committedRefresh.Add(dRefresh[k]); }
            for (int k = 0; k < dDespawn.Count; k++) { committedScheduled.Add(dDespawn[k].ThingId); committedDespawn.Add(dDespawn[k]); }
            committedOpsCount = nextOpsCount;
            committedWireBytes = nextWireBytes;
        }

        LastPlanSerializationCount = planSerializations;
        LastPlanCacheHits = planCacheHits;
        LastPlanEstimatedBytes = committedWireBytes;
        LastPlanDurationMs = Stopwatch.GetElapsedTime(planStarted).TotalMilliseconds;

        if (committedOpsCount == 0)
            return true;

        orderedOps = new List<TargetedRepairOp>(committedOpsCount);
        orderedOps.AddRange(committedSpawn);
        orderedOps.AddRange(committedRefresh);
        orderedOps.AddRange(committedDespawn);
        var selectedBatch = new TargetedRepairBatch(hostEpoch, worldRevision, report.MapId, report.SectorIndex, currentStateSeq, orderedOps);
        wire = EncodeRepairBatch(selectedBatch);

        int finalMaxBytes = selectedDiffs.Count == 1 ? MaxSingleRootPayloadBytes : MaxPayloadBytesPerBatch;
        if (wire.Length > finalMaxBytes)
        {
            TriggerRateLimitedSnapshotFallback(
                peerId,
                $"RepairBytesExceeded({wire.Length}>{finalMaxBytes})",
                nowMs,
                triggerFullSnapshotFallback);
            return false;
        }

    SendBatch:
        // Send repair batch; if peer send queue rejects, do NOT burn retry counter or trigger snapshot reload!
        if (!sendToPeer(peerId, PacketType.StateIntegritySync, wire))
        {
            QueueRejections++;
            RetrySendOrApplyFailures++;
            return false;
        }

        var compScopedRootIds = new HashSet<int>();
        for (int i = 0; i < orderedOps.Count; i++)
        {
            if (orderedOps[i].Kind == RepairOpKind.RefreshCompInPlace)
            {
                compScopedRootIds.Add(orderedOps[i].ThingId);
                CompScopedRepairsSent++;
            }
        }
        _lastSectorRepairAtMs[sectorKey] = nowMs;
        for (int i = 0; i < selectedDiffs.Count; i++)
        {
            var eKey = (peerId, report.MapId, selectedDiffs[i].ThingId);
            int reqMatches = compScopedRootIds.Contains(selectedDiffs[i].ThingId) ? 2 : 1;
            _pendingRepairs[eKey] = new PendingRepair(hostEpoch, worldRevision, report.SectorIndex,
                currentStateSeq, nowMs, (selectedDiffs[i].Flags & IntegrityMismatchFlags.ExtraGhostOnClient) != 0, RequiredMatches: reqMatches, ConsecutiveMatches: 0);
            if (_staleSeqHeldEntities.Remove(eKey) || _deferredDependencyEntities.Contains(eKey))
                continue;
            int prev = _entityRetryCounts.TryGetValue(eKey, out int p) ? p : 0;
            if (prev > 0 || report.IsReverify)
                RetryGenuineReverifyMismatches++;
            _entityRetryCounts[eKey] = prev + 1;
        }

        RepairBatchesSent++;
        TotalRepairBytesSent += wire.Length;
        return true;
    }

    private static int EstimateRepairOpWireBytes(TargetedRepairOp op) =>
        1 + 4 +
        SectorIntegrityReconciler.EstimateBinaryWriterStringBytes(op.ExpectedDefName) +
        2 + 2 + 1 + 8 +
        SectorIntegrityReconciler.EstimateBinaryWriterStringBytes(op.XmlPayload);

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

    internal static string DescribeNonCoreComps(Thing? thing)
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
        bool clearOmittedNulls = existing is Pawn ||
            (ThingScribeSerializer.IsKeepCompsPatchInstalled &&
             ThingScribeSerializer.CanKeepCompsInPlace(existing as ThingWithComps));
        _ = ThingScribeSerializer.TryRebindUnresolvedCompThingReferences(
            map,
            existing,
            xml,
            out string diag,
            clearOmittedNullPersistedRefs: clearOmittedNulls,
            out int unresolvedReferenceCount);
        LastBindingDiagnostic = diag;
        return unresolvedReferenceCount == 0;
    }

    public bool ApplyRepairBatchOnClient(
        TargetedRepairBatch batch,
        long expectedEpoch,
        long clientWorldRevision,
        ref long clientAppliedStateSeq,
        Func<PacketType, byte[], bool>? sendReverifyToHost = null,
        long maxConfirmedStateSeq = long.MaxValue)
    {
        if (batch.HostEpoch != expectedEpoch || batch.WorldRevision != clientWorldRevision)
            return false;
        var map = EntityLookup.FindMap(batch.MapId);
        if (map == null || map.Disposed)
            return false;

        bool allOpsApplied = true;
        long started = Stopwatch.GetTimestamp();
        int opCount = batch.Operations.Count;
        // 0 = stale/skipped, 1 = applied in this batch, 2 = failed
        byte[] opStates = opCount > 0 ? new byte[opCount] : Array.Empty<byte>();
        long nowMs = Math.Max(0L, Environment.TickCount64);
        PruneExpiredDeferredBindings(nowMs);
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            for (int i = 0; i < opCount; i++)
            {
                var op = batch.Operations[i];
                long knownSeq = GetClientEntitySequence(batch.MapId, op.ThingId);
                if (op.AuthoritativeStateSeq < knownSeq)
                {
                    StaleOpsSkipped++;
                    RetryStaleSeqSkipped++;
                    opStates[i] = 0;
                    continue;
                }

                if (ApplySingleRepairOp(map, op))
                {
                    opStates[i] = 1;
                    if (op.Kind == RepairOpKind.DespawnGhost)
                        NotifyTargetThingDestroyed(batch.HostEpoch, map.uniqueID, op.ThingId);
                }
                else
                {
                    opStates[i] = 2;
                    RetrySendOrApplyFailures++;
                    allOpsApplied = false;
                }
            }

            // Rebind cross-entity Thing references in a single pass AFTER all entities in this batch
            // have been spawned/refreshed/despawned, so forward or mutual references (A <-> B) succeed
            // without premature failure or redundant intermediate XML DOM parsing.
            for (int i = 0; i < opCount; i++)
            {
                if (opStates[i] != 1) continue;
                var op = batch.Operations[i];
                if (op.Kind != RepairOpKind.DespawnGhost)
                {
                    NotifyTargetThingArrived(batch.HostEpoch, map, op.ThingId, nowMs);
                    var existing = EntityLookup.FindThingOnMap(map, op.ThingId);
                    if (existing == null && UI.MirrorPlaceholderRenderer.HasActiveMarker(map.uniqueID, op.ThingId, out _))
                    {
                        // Degraded placeholder marker has no live Thing instance to rebind.
                    }
                    else if (existing == null)
                    {
                        RetrySendOrApplyFailures++;
                        allOpsApplied = false;
                        continue;
                    }
                    else if (op.Kind == RepairOpKind.RefreshCompInPlace)
                    {
                        if (TryUnpackCompRepairPayload(op.XmlPayload, out string cKey, out string cXml))
                        {
                            if (!ThingScribeSerializer.TryRefreshSingleCompInPlace(existing, cKey, cXml, map, out int unres, out string missField, out int missTarget) || unres > 0)
                            {
                                if (unres > 0 && missTarget > 0)
                                {
                                    RegisterDeferredBinding(batch.HostEpoch, map.uniqueID, existing.thingIDNumber, missField, missTarget, cXml, op.AuthoritativeStateSeq, nowMs);
                                    RetryPendingDependencies++;
                                    allOpsApplied = false;
                                    continue;
                                }
                                RetrySendOrApplyFailures++;
                                allOpsApplied = false;
                                continue;
                            }
                            CompScopedRepairsApplied++;
                        }
                    }
                    else if (!TryRebindUnresolvedThingReferences(map, existing, op.XmlPayload))
                    {
                        if (TryDeferMissingCrossBatchThingReferences(batch.HostEpoch, map, existing, op.XmlPayload, op.AuthoritativeStateSeq, nowMs))
                        {
                            RetryPendingDependencies++;
                            allOpsApplied = false;
                            continue;
                        }
                        RetrySendOrApplyFailures++;
                        allOpsApplied = false;
                        continue;
                    }
                }

                RecordClientEntitySequence(batch.MapId, op.ThingId, op.AuthoritativeStateSeq);
                RepairOpsApplied++;
            }
        });

        if (allOpsApplied)
        {
            if (batch.BatchStateSeq > clientAppliedStateSeq)
                clientAppliedStateSeq = batch.BatchStateSeq;
        }

        LastRepairApplyDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // Post-repair re-verification report back to Host (chunk-aware for > 4,096-entity sectors/maps)
        if (sendReverifyToHost != null)
        {
            var digests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(map, batch.SectorIndex);
            var report = new SectorDigestReport(
                batch.HostEpoch,
                clientWorldRevision,
                batch.MapId,
                batch.SectorIndex,
                Math.Min(clientAppliedStateSeq, maxConfirmedStateSeq),
                IsReverify: true,
                digests);
            SectorIntegrityReconciler.Shared.SendStateIntegrityDigestReport(report, sendReverifyToHost);
        }

        return allOpsApplied;
    }

    private static void SafeDespawnOrRemoveFromMap(Map map, Thing existing)
    {
        map.designationManager?.RemoveAllDesignationsOn(existing);
        if (existing.Spawned && map.thingGrid != null && map.regionGrid != null && map.cellIndices.NumGridCells > 0)
        {
            existing.DeSpawn(DestroyMode.Vanish);
        }
        else
        {
            if (existing.Spawned && map.thingGrid != null && map.cellIndices is { NumGridCells: > 0 } && existing.Position.InBounds(map))
            {
                try { map.thingGrid.Deregister(existing); } catch { }
            }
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
                    if (sameDef)
                    {
                        RelocateSpawnedStaticThingIfNeeded(map, existing, op.PosX, op.PosZ, op.Rot4);
                        return RefreshExistingEntityInPlace(map, existing, op.XmlPayload);
                    }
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
                    if (map.thingGrid != null && map.regionGrid != null && map.cellIndices.NumGridCells > 0 && pos.InBounds(map))
                    {
                        GenSpawn.Spawn(created, pos, map, rot, WipeMode.Vanish, respawningAfterLoad: true);
                        UI.MirrorPlaceholderRenderer.RemoveOnLiveSpawn(map.uniqueID, created.thingIDNumber);
                    }
                    else
                    {
                        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?.SetValue(created, (sbyte)Math.Max(0, Current.Game?.Maps?.IndexOf(map) ?? 0));
                        ThingPositionBackingField?.SetValue(created, pos);
                        ThingRotationBackingField?.SetValue(created, rot);
                        map.listerThings?.Add(created);
                        if (map.thingGrid != null && map.cellIndices is { NumGridCells: > 0 } && pos.InBounds(map))
                            map.thingGrid.Register(created);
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
                RelocateSpawnedStaticThingIfNeeded(map, existing, op.PosX, op.PosZ, op.Rot4);
                return RefreshExistingEntityInPlace(map, existing, op.XmlPayload);
            }
            case RepairOpKind.RefreshCompInPlace:
            {
                if (existing == null || !string.Equals(existing.def?.defName, op.ExpectedDefName, StringComparison.Ordinal))
                    return false;
                if (!TryUnpackCompRepairPayload(op.XmlPayload, out string compKey, out string compXml))
                    return false;
                RelocateSpawnedStaticThingIfNeeded(map, existing, op.PosX, op.PosZ, op.Rot4);
                // Actual single-comp refresh + reference check executes once in the post-batch pass of ApplyRepairBatchOnClient
                return ThingScribeSerializer.TryResolveUniqueCompByKey(existing, compKey, out _, out _);
            }
            default:
                return false;
        }
    }

    private static readonly FieldInfo? ThingPositionBackingField =
        typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ThingRotationBackingField =
        typeof(Thing).GetField("rotationInt", BindingFlags.Instance | BindingFlags.NonPublic);

    private static void RelocateSpawnedStaticThingIfNeeded(Map map, Thing existing, short posX, short posZ, byte rot4)
    {
        if (existing is Pawn)
            return;

        var desiredPos = new IntVec3(posX, 0, posZ);
        var desiredRot = new Rot4((byte)(rot4 & 0x3));
        bool posChanged = existing.Position.x != desiredPos.x || existing.Position.z != desiredPos.z;
        bool rotChanged = existing.Rotation != desiredRot;
        if (!posChanged && !rotChanged)
            return;

        var oldPos = existing.Position;
        bool gridSafe = existing.Spawned && map.thingGrid != null && map.cellIndices is { NumGridCells: > 0 };
        if (gridSafe && oldPos.InBounds(map))
        {
            try { map.thingGrid!.Deregister(existing); } catch { }
        }

        ThingPositionBackingField?.SetValue(existing, desiredPos);
        ThingRotationBackingField?.SetValue(existing, desiredRot);

        if (gridSafe && desiredPos.InBounds(map))
        {
            try { map.thingGrid!.Register(existing); } catch { }
        }

        if (map.mapDrawer != null)
        {
            if (oldPos.InBounds(map)) map.mapDrawer.MapMeshDirty(oldPos, MapMeshFlagDefOf.Things);
            if (desiredPos.InBounds(map)) map.mapDrawer.MapMeshDirty(desiredPos, MapMeshFlagDefOf.Things);
        }

        if (existing is ThingWithComps { AllComps: { Count: > 0 } comps })
        {
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is CompFacility fac)
                    try { fac.Notify_ThingChanged(); } catch { }
                else if (comps[i] is CompAffectedByFacilities aff)
                    try { aff.Notify_ThingChanged(); } catch { }
            }
        }
    }

    private static readonly FieldInfo? PawnHealthStateField =
        typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private bool TryPlanSingleCompScopedRepair(
        int peerId,
        SectorDigestReport report,
        Thing hostThing,
        long hostEpoch,
        long worldRevision,
        Thing? directClientThing,
        out string targetCompKey,
        out string compXml,
        out bool deferWaitOnly)
    {
        targetCompKey = string.Empty;
        compXml = string.Empty;
        deferWaitOnly = false;

        CompFieldForensicsReport? clientSnap = null;
        var eKey = (peerId, report.MapId, hostThing.thingIDNumber);
        if (directClientThing != null)
        {
            clientSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(
                directClientThing, hostEpoch, worldRevision, report.MapId, report.AppliedStateSeq, nonCoreOnly: hostThing is Pawn);
        }
        else if (_latestClientForensics.TryGetValue(eKey, out var cached))
        {
            clientSnap = cached;
        }
        if (clientSnap == null)
            return false;

        var hostSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(
            hostThing,
            hostEpoch,
            worldRevision,
            report.MapId,
            Math.Max(report.AppliedStateSeq, clientSnap.AppliedStateSeq),
            nonCoreOnly: hostThing is Pawn,
            filterForPeerId: peerId);
        var forensics = SectorIntegrityReconciler.CompareCompFieldSnapshots(
            hostSnap, clientSnap, hostEpoch, worldRevision, report.MapId, minComparableSeq: clientSnap.AppliedStateSeq);
        if (!forensics.IsComparable)
            return false;

        if (forensics.Cause == FieldDriftCause.UnreadyReference)
        {
            deferWaitOnly = true;
            return true;
        }
        if (forensics.Cause is FieldDriftCause.AmbiguousDuplicateIdentity or FieldDriftCause.MissingComponent or FieldDriftCause.PendingConfirmation)
            return false; // Escalate cleanly to full entity RefreshInPlace without guessing

        // Ensure all differing fields belong to the SAME unique ComponentIdentity
        var clientByKey = new Dictionary<(string CompKey, string FieldName), CompFieldSnapshotEntry>(clientSnap.Entries.Count);
        for (int i = 0; i < clientSnap.Entries.Count; i++)
            clientByKey.TryAdd((clientSnap.Entries[i].CompKey, clientSnap.Entries[i].FieldName), clientSnap.Entries[i]);

        string? singleDiffComp = null;
        for (int i = 0; i < hostSnap.Entries.Count; i++)
        {
            var he = hostSnap.Entries[i];
            if (!clientByKey.TryGetValue((he.CompKey, he.FieldName), out var ce))
                return false;
            if (string.Equals(he.NormalizedValue, ce.NormalizedValue, StringComparison.Ordinal))
                continue;
            if (he.IsDuplicateIdentity || ce.IsDuplicateIdentity)
                return false;
            if (singleDiffComp == null)
                singleDiffComp = he.CompKey;
            else if (!string.Equals(singleDiffComp, he.CompKey, StringComparison.Ordinal))
                return false; // Multiple distinct components differ -> escalate to single-pass entity refresh
        }

        if (string.IsNullOrEmpty(singleDiffComp) ||
            string.Equals(singleDiffComp, "<entity>", StringComparison.Ordinal))
        {
            return false;
        }
        if (!ThingScribeSerializer.TryResolveUniqueCompByKey(hostThing, singleDiffComp, out var resolvedComp, out bool isAmbiguous) ||
            isAmbiguous ||
            resolvedComp == null ||
            HasCrossEntityRepairInvariants(resolvedComp))
        {
            return false;
        }
        if (!ThingScribeSerializer.TrySerializeSingleComp(hostThing, singleDiffComp, out compXml))
            return false;

        targetCompKey = singleDiffComp;
        return true;
    }

    /// <summary>
    /// Components maintaining bidirectional cross-entity invariants (e.g. Bed.assignedPawns &lt;-&gt; Pawn.ownership.OwnedBed,
    /// facility link tables, or nested IThingHolder containers) must escalate to KeepComps entity-level RefreshInPlace
    /// so cross-entity reconciliation hooks (such as ReconcileAssignableBuildingPawnOwnershipBeforeFinalize) run atomically.
    /// </summary>
    internal static bool HasCrossEntityRepairInvariants(ThingComp comp) =>
        comp is CompAssignableToPawn or CompAffectedByFacilities or CompFacility or IThingHolder;

    private static bool RefreshExistingEntityInPlace(Map map, Thing existing, string xml)
    {
        if (existing is Pawn pawn)
        {
            // R5-02: Refresh Pawn allegiance/holdings/health/comps in place in a single pass with unified step flags.
            // Completed steps (especially Pawn.health.hediffSet) are NEVER parsed or loaded a second time.
            var res = ThingScribeSerializer.TryRefreshPawnAllegianceInPlaceDetailed(pawn, xml, map);
            int xmlParses = res.XmlParseCount;
            int healthLoads = res.HealthLoadCount;
            int cacheInvals = res.CacheInvalidationCount;
            int inits = res.InitCount;
            bool refreshed = res.Succeeded;

            if (!refreshed && (res.CompletedSteps & ThingScribeSerializer.PawnRefreshStepFlags.XmlParsed) == 0)
            {
                refreshed = ThingScribeSerializer.TryRefreshThingInPlace(pawn, xml, map);
                if (refreshed)
                {
                    xmlParses++;
                    inits++;
                }
            }

            bool needFallbackHealth = (res.CompletedSteps & ThingScribeSerializer.PawnRefreshStepFlags.HealthApplied) == 0;
            bool needFallbackComps = (res.CompletedSteps & ThingScribeSerializer.PawnRefreshStepFlags.CompsApplied) == 0;
            if (needFallbackHealth || needFallbackComps)
            {
                xmlParses++;
                var doc = ThingScribeSerializer.LoadXmlSafe(xml);
                var thingEl = doc.DocumentElement?["thing"] ?? doc.DocumentElement;
                if (thingEl != null)
                {
                    if (needFallbackHealth)
                    {
                        var healthEl = thingEl["healthTracker"];
                        if (healthEl != null && pawn.health != null &&
                            !string.Equals(healthEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
                        {
                            string? hsText = healthEl["healthState"]?.InnerText?.Trim();
                            if (!string.IsNullOrEmpty(hsText) &&
                                Enum.TryParse<PawnHealthState>(hsText, ignoreCase: true, out var parsedHs))
                            {
                                PawnHealthStateField?.SetValue(pawn.health, parsedHs);
                            }

                            if (pawn.health.hediffSet != null &&
                                healthEl["hediffSet"] is { } hediffSetEl &&
                                !string.Equals(hediffSetEl.GetAttribute("IsNull"), "True", StringComparison.OrdinalIgnoreCase))
                            {
                                healthLoads++;
                                if (!ThingScribeSerializer.TryRefreshExposableElementInPlace(pawn.health.hediffSet, hediffSetEl, map))
                                    refreshed = false;
                                else if (pawn.RaceProps?.body != null)
                                {
                                    cacheInvals++;
                                    try { pawn.health.hediffSet.DirtyCache(); }
                                    catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "TargetedIntegrityRepairer.HediffDirtyCache", ex); }
                                }
                            }
                        }
                    }

                    if (needFallbackComps && thingEl is System.Xml.XmlElement pawnThingEl)
                    {
                        ThingScribeSerializer.RefreshSyncablePawnCompsFromThingElement(pawn, pawnThingEl, xml, map);
                    }
                }
            }

            LastPawnXmlParseCount = xmlParses;
            LastPawnHealthLoadCount = healthLoads;
            LastPawnCacheInvalidationCount = cacheInvals;
            LastPawnInitCount = inits;
            TotalPawnHealthLoads += healthLoads;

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
                    var fi = persistedFields[f];
                    if (fi.Name == "parent")
                        continue;

                    if (typeof(Thing).IsAssignableFrom(fi.FieldType))
                    {
                        Thing? dep = null;
                        try { dep = fi.GetValue(c) as Thing; } catch { }
                        if (dep != null && !ReferenceEquals(dep, root))
                            yield return dep;
                    }
                    else if (fi.FieldType != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(fi.FieldType))
                    {
                        System.Collections.IEnumerable? seq = null;
                        try { seq = fi.GetValue(c) as System.Collections.IEnumerable; } catch { }
                        if (seq == null) continue;
                        foreach (object? elem in seq)
                        {
                            if (elem is Thing depElem && !ReferenceEquals(depElem, root))
                                yield return depElem;
                        }
                    }
                }
            }
        }
    }

    public void RemovePeerState(int peerId)
    {
        ClearPeerSectorRetries(peerId, mapId: -1);
        foreach (var key in _pendingRepairs.Keys.Where(k => k.PeerId == peerId).ToArray())
            _pendingRepairs.Remove(key);
        _lastPeerSnapshotFallbackMs.Remove(peerId);
        if (_suppressedCompDriftUntilMs.Count > 0)
        {
            List<(int PeerId, int MapId, int ThingId)>? remSup = null;
            foreach (var k in _suppressedCompDriftUntilMs.Keys)
            {
                if (k.PeerId == peerId)
                    (remSup ??= new()).Add(k);
            }
            if (remSup != null)
            {
                for (int i = 0; i < remSup.Count; i++)
                    _suppressedCompDriftUntilMs.Remove(remSup[i]);
            }
        }
        if (_lastSectorRepairAtMs.Count > 0)
        {
            List<(int PeerId, int MapId, int SectorIndex)>? remSec = null;
            foreach (var k in _lastSectorRepairAtMs.Keys)
            {
                if (k.PeerId == peerId)
                    (remSec ??= new()).Add(k);
            }
            if (remSec != null)
            {
                for (int i = 0; i < remSec.Count; i++)
                    _lastSectorRepairAtMs.Remove(remSec[i]);
            }
        }
    }

    public int PruneStaleEntries(long nowMs, IReadOnlyList<Map>? activeMaps = null)
    {
        int removed = 0;
        Dictionary<int, Map>? liveMapsById = null;
        if (activeMaps != null)
        {
            liveMapsById = new Dictionary<int, Map>(activeMaps.Count);
            for (int i = 0; i < activeMaps.Count; i++)
            {
                if (activeMaps[i] is { Disposed: false } m)
                    liveMapsById[m.uniqueID] = m;
            }
        }

        foreach (var (key, pending) in _pendingRepairs)
        {
            if (nowMs - pending.SentMs <= NonStructuralDriftSuppressMs &&
                (liveMapsById == null || liveMapsById.ContainsKey(key.MapId))) continue;
            ForgetRepair(key);
            removed++;
        }
        if (_suppressedCompDriftUntilMs.Count > 0)
        {
            List<(int PeerId, int MapId, int ThingId)>? rem = null;
            foreach (var (k, untilMs) in _suppressedCompDriftUntilMs)
            {
                bool deadMapOrThing = liveMapsById != null &&
                    (!liveMapsById.TryGetValue(k.MapId, out var m) || EntityLookup.FindThingOnMap(m, k.ThingId) == null);
                if (nowMs >= untilMs || deadMapOrThing)
                    (rem ??= new()).Add(k);
            }
            if (rem != null)
            {
                for (int i = 0; i < rem.Count; i++)
                {
                    if (_suppressedCompDriftUntilMs.Remove(rem[i]))
                        removed++;
                }
            }
        }

        if (_lastSectorRepairAtMs.Count > 0)
        {
            List<(int PeerId, int MapId, int SectorIndex)>? rem = null;
            foreach (var (k, lastMs) in _lastSectorRepairAtMs)
            {
                bool deadMap = liveMapsById != null && !liveMapsById.ContainsKey(k.MapId);
                if (deadMap || nowMs - lastMs > NonStructuralDriftSuppressMs)
                    (rem ??= new()).Add(k);
            }
            if (rem != null)
            {
                for (int i = 0; i < rem.Count; i++)
                {
                    if (_lastSectorRepairAtMs.Remove(rem[i]))
                        removed++;
                }
            }
        }

        if (liveMapsById != null && _entityRetryCounts.Count > 0)
        {
            List<(int PeerId, int MapId, int ThingId)>? rem = null;
            foreach (var k in _entityRetryCounts.Keys)
            {
                if (!liveMapsById.ContainsKey(k.MapId))
                    (rem ??= new()).Add(k);
            }
            if (rem != null)
            {
                for (int i = 0; i < rem.Count; i++)
                {
                    if (_entityRetryCounts.Remove(rem[i]))
                        removed++;
                }
            }
        }

        if (liveMapsById != null && _clientEntityAuthoritativeSeq.Count > 0)
        {
            List<(int MapId, int ThingId)>? rem = null;
            foreach (var k in _clientEntityAuthoritativeSeq.Keys)
            {
                if (!liveMapsById.TryGetValue(k.MapId, out var m) || EntityLookup.FindThingOnMap(m, k.ThingId) == null)
                    (rem ??= new()).Add(k);
            }
            if (rem != null)
            {
                for (int i = 0; i < rem.Count; i++)
                {
                    if (_clientEntityAuthoritativeSeq.Remove(rem[i]))
                        removed++;
                }
            }
        }

        return removed;
    }

    private void ForgetRepair((int PeerId, int MapId, int ThingId) key)
    {
        _pendingRepairs.Remove(key);
        _entityRetryCounts.Remove(key);
        _preservedUnresolvedRetries.Remove(key);
        _lastEntityDriftEvidence.Remove(key);
        _latestClientForensics.Remove(key);
        _confirmedClientExtraCompHostHashes.Remove(key);
        _deferredDependencyEntities.Remove(key);
        _staleSeqHeldEntities.Remove(key);
    }

    private bool ConfirmReportedRepairs(
        int peerId,
        SectorDigestReport report,
        HashSet<int>? stillDriftingIds,
        out bool countTowardConverged)
    {
        bool confirmed = false;
        countTowardConverged = false;
        HashSet<int>? seen = null;
        List<((int PeerId, int MapId, int ThingId) Key, PendingRepair Next)>? updates = null;
        List<(int PeerId, int MapId, int ThingId)>? toForget = null;
        foreach (var (key, pending) in _pendingRepairs)
        {
            if (key.PeerId != peerId || key.MapId != report.MapId || pending.Epoch != report.HostEpoch ||
                pending.Revision != report.WorldRevision || report.AppliedStateSeq < pending.Sequence ||
                (report.SectorIndex != SectorIntegrityReconciler.AllSectorsIndex && report.SectorIndex != pending.Sector) ||
                report.SuppressedLocalThingIds?.Contains(key.ThingId) == true ||
                SectorIntegrityReconciler.Shared.GetEntityMutationSeq(key.MapId, key.ThingId) > report.AppliedStateSeq)
                continue;

            if (stillDriftingIds != null && stillDriftingIds.Contains(key.ThingId))
            {
                if (pending.ConsecutiveMatches != 0)
                    (updates ??= new()).Add((key, pending with { ConsecutiveMatches = 0 }));
                continue;
            }

            seen ??= report.Entities.Select(e => e.ThingId).ToHashSet();
            if (seen.Contains(key.ThingId) == pending.ExpectAbsent) continue;
            bool sawRev = pending.SawReverify || report.IsReverify;
            int nextMatches = pending.ConsecutiveMatches + 1;
            if (nextMatches >= Math.Max(1, pending.RequiredMatches))
            {
                (toForget ??= new()).Add(key);
                confirmed = true;
                if (sawRev)
                    countTowardConverged = true;
            }
            else
            {
                (updates ??= new()).Add((key, pending with { ConsecutiveMatches = nextMatches, SawReverify = sawRev }));
            }
        }
        if (updates != null)
        {
            for (int i = 0; i < updates.Count; i++)
                _pendingRepairs[updates[i].Key] = updates[i].Next;
        }
        if (toForget != null)
        {
            for (int i = 0; i < toForget.Count; i++)
                ForgetRepair(toForget[i]);
        }
        return confirmed;
    }

    private void ClearPeerSectorRetries(int peerId, int mapId)
    {
        if (_entityRetryCounts.Count > 0)
        {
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
        RemovePeerMapHashSetEntries(_deferredDependencyEntities, peerId, mapId);
        RemovePeerMapHashSetEntries(_staleSeqHeldEntities, peerId, mapId);
    }

    private static void RemovePeerMapHashSetEntries(
        HashSet<(int PeerId, int MapId, int ThingId)> set,
        int peerId,
        int mapId)
    {
        if (set.Count == 0) return;
        List<(int PeerId, int MapId, int ThingId)>? rem = null;
        foreach (var k in set)
        {
            if (k.PeerId == peerId && (mapId < 0 || k.MapId == mapId))
                (rem ??= new()).Add(k);
        }
        if (rem != null)
        {
            for (int i = 0; i < rem.Count; i++)
                set.Remove(rem[i]);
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
                if (kind is < RepairOpKind.SpawnOrReplace or > RepairOpKind.RefreshCompInPlace)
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
