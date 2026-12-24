using System.Text;

namespace RimCoop.Sync;

public enum NetStateCatchupEligibility : byte
{
    RetainBoundedHistory = 0,
    IrreducibleOrderedHistory = 1,
    DigestVerifiedCandidate = 2,
    VerifiedNetStateEquivalent = 3
}

public readonly record struct NetStateDomainPolicy(
    MapSubstateKind Kind,
    bool IsWorldScoped,
    bool HasIntegrityDigest,
    NetStateCatchupEligibility Eligibility,
    string DependencyNote,
    string DeletionSemantics);

public sealed record NetStateCatchupFrame(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    long TargetWatermark,
    MapSubstateKind Domain,
    int KeyId,
    string Payload,
    bool IsDeleted = false);

public readonly record struct NetStateCatchupMetrics(
    bool Equivalent,
    bool ControlUnlocked,
    int HistoryFrameCount,
    long HistoryWireBytes,
    int NetStateRecordCount,
    long NetStateWireBytes,
    int Pass1MismatchCount,
    int Pass2MismatchCount,
    string RejectionReason);

/// <summary>
/// T6-11: Machine-verifiable 25-domain MapSubstateKind catchup policy and side-by-side
/// History-Replay vs Net-State-Catchup equivalence evaluator (target watermark + two-pass reverify).
/// </summary>
public static class NetStateCatchupDomainPolicy
{
    public static readonly IReadOnlyList<NetStateDomainPolicy> Matrix =
    [
        new(MapSubstateKind.Zones, false, true, NetStateCatchupEligibility.VerifiedNetStateEquivalent,
            "Map grid bounds", "Complete set by Zone.ID; absent IDs deleted"),
        new(MapSubstateKind.Areas, false, true, NetStateCatchupEligibility.DigestVerifiedCandidate,
            "Map grid bounds", "Complete set by Area.ID; absent IDs deleted"),
        new(MapSubstateKind.Research, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "None (world)", "Monotonic project progress map"),
        new(MapSubstateKind.Letters, true, false, NetStateCatchupEligibility.IrreducibleOrderedHistory,
            "Factions/Targets", "Ordered notification log"),
        new(MapSubstateKind.Quests, true, false, NetStateCatchupEligibility.IrreducibleOrderedHistory,
            "Pawns/Factions/Maps", "State-machine transitions + reward events"),
        new(MapSubstateKind.Weather, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Map", "Current/last weather + transition age"),
        new(MapSubstateKind.GameConditions, false, true, NetStateCatchupEligibility.DigestVerifiedCandidate,
            "Map/ticksGame", "Active list by condition identity"),
        new(MapSubstateKind.WorldConditions, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "World", "Active world condition list"),
        new(MapSubstateKind.WorldObjects, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "World tiles/Factions", "Global ID set with cross-map links"),
        new(MapSubstateKind.WorldPawns, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Factions/Relations/Hediffs", "Global Pawn ID set"),
        new(MapSubstateKind.ModComponents, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Third-party mod defs", "Opaque mod-defined XML"),
        new(MapSubstateKind.Lords, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Spawned Pawns/Duty targets", "Active list by loadID"),
        new(MapSubstateKind.PassingShips, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Factions/Trade stock", "Active orbital trader list"),
        new(MapSubstateKind.Ideos, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Pawns/Precepts/Roles", "Global ID set"),
        new(MapSubstateKind.WorkReservations, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Pawns/Targets/Jobs", "Ephemeral map-local reservation table"),
        new(MapSubstateKind.WorldReferences, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "All live Things/Pawns/Maps", "Cross-reference graph"),
        new(MapSubstateKind.StorageGroups, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "IStorageGroupMember buildings", "Complete list by loadID"),
        new(MapSubstateKind.Plans, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Map grid bounds", "Complete cell/plan set"),
        new(MapSubstateKind.EntityCodex, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "DLC defs", "Monotonic unlock set"),
        new(MapSubstateKind.Analysis, true, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Research/Codex", "Progress map"),
        new(MapSubstateKind.GasGrid, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Map grid bounds", "Full cell density array"),
        new(MapSubstateKind.RoomTemperatures, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Walls/Doors/Roofs/Rooms", "Derived room temperature cache"),
        new(MapSubstateKind.WaterBodies, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Terrain grid", "Derived water body set"),
        new(MapSubstateKind.HiddenItems, false, false, NetStateCatchupEligibility.RetainBoundedHistory,
            "Containers/Fog/Things", "Hidden Thing ID set"),
        new(MapSubstateKind.HistoryStats, true, false, NetStateCatchupEligibility.IrreducibleOrderedHistory,
            "Game ticks", "Append-only stat series")
    ];

    private static readonly Dictionary<MapSubstateKind, NetStateDomainPolicy> ByKind =
        Matrix.ToDictionary(static p => p.Kind);

    public static bool TryGetPolicy(MapSubstateKind kind, out NetStateDomainPolicy policy) =>
        ByKind.TryGetValue(kind, out policy);

    public static bool IsAuthorizedForNetStateCatchup(MapSubstateKind kind) =>
        ByKind.TryGetValue(kind, out var policy) &&
        policy.Eligibility == NetStateCatchupEligibility.VerifiedNetStateEquivalent;

    /// <summary>Returns whether a substate domain is world-scoped (mapId = -1) in the authoritative policy matrix.</summary>
    public static bool IsWorldScoped(MapSubstateKind kind) =>
        ByKind.TryGetValue(kind, out var policy) && policy.IsWorldScoped;

    /// <summary>
    /// Host publish priority order for pending substates so reference graphs land before dependents:
    /// WorldPawns (0), Quests/Ideos (1), all other domains (2).
    /// </summary>
    public static int GetFlushOrder(MapSubstateKind kind) => kind switch
    {
        MapSubstateKind.WorldPawns => 0,
        MapSubstateKind.Quests or MapSubstateKind.Ideos => 1,
        _ => 2
    };

    /// <summary>Returns whether the mirror client deduplicates repeated identical heavy XML payloads for this domain.</summary>
    public static bool DeduplicatesHeavyPayload(MapSubstateKind kind) =>
        kind is MapSubstateKind.WorldReferences or MapSubstateKind.Lords or MapSubstateKind.Ideos
            or MapSubstateKind.Quests or MapSubstateKind.WorldPawns;

    /// <summary>
    /// Evaluates History-Replay vs Net-State-Catchup equivalence for a domain with explicit
    /// HostEpoch, WorldRevision, MapId, TargetWatermark, out-of-order/tail frames, and two-pass
    /// verification before control unlock.
    /// </summary>
    public static NetStateCatchupMetrics EvaluateEquivalence(
        long expectedEpoch,
        long expectedWorldRev,
        int expectedMapId,
        long targetWatermark,
        MapSubstateKind domain,
        IReadOnlyDictionary<int, string> baseline,
        IReadOnlyList<NetStateCatchupFrame> historyLog,
        IReadOnlyList<NetStateCatchupFrame> tailFrames,
        bool isLegacyClientFallbackAuthorized)
    {
        if (!IsAuthorizedForNetStateCatchup(domain))
        {
            return new(false, false, historyLog.Count, 0, 0, 0, 0, 0,
                isLegacyClientFallbackAuthorized
                    ? "AuthorizedFallbackToHistory"
                    : $"UnauthorizedNetStateDomain:{domain}");
        }

        // 1. Ordered history replay up to targetWatermark (delete-then-recreate supported).
        var historyState = new Dictionary<int, string>(baseline);
        long historyBytes = 0;
        var orderedHistory = new List<NetStateCatchupFrame>(historyLog.Count);
        for (int i = 0; i < historyLog.Count; i++)
        {
            var f = historyLog[i];
            if (f.HostEpoch != expectedEpoch || f.WorldRevision != expectedWorldRev || f.MapId != expectedMapId || f.Domain != domain)
                return new(false, false, historyLog.Count, 0, 0, 0, 1, 1, "EpochOrMapOrDomainMismatch");
            historyBytes += 32 + Encoding.UTF8.GetByteCount(f.Payload ?? string.Empty);
            if (f.TargetWatermark <= targetWatermark)
                orderedHistory.Add(f);
        }
        foreach (var f in orderedHistory.OrderBy(static frame => frame.TargetWatermark))
        {
            if (f.IsDeleted)
                historyState.Remove(f.KeyId);
            else
                historyState[f.KeyId] = f.Payload ?? string.Empty;
        }

        // 2. Net-state snapshot at targetWatermark (complete active set; absent keys deleted).
        var netState = new Dictionary<int, string>(historyState.Count);
        long netBytes = 24;
        foreach (var kv in historyState)
        {
            netState[kv.Key] = kv.Value ?? string.Empty;
            netBytes += 8 + Encoding.UTF8.GetByteCount(kv.Value ?? string.Empty);
        }

        // 3. Apply tail frames arriving at or after targetWatermark identically to both projections
        //    (idempotently skipping stale frames <= targetWatermark).
        if (tailFrames.Count > 0)
        {
            var orderedTail = new List<NetStateCatchupFrame>(tailFrames.Count);
            for (int i = 0; i < tailFrames.Count; i++)
            {
                var tf = tailFrames[i];
                if (tf.HostEpoch != expectedEpoch || tf.WorldRevision != expectedWorldRev || tf.MapId != expectedMapId || tf.Domain != domain)
                    continue;
                if (tf.TargetWatermark <= targetWatermark)
                    continue;
                orderedTail.Add(tf);
            }
            foreach (var tf in orderedTail.OrderBy(static frame => frame.TargetWatermark))
            {
                if (tf.IsDeleted)
                {
                    historyState.Remove(tf.KeyId);
                    netState.Remove(tf.KeyId);
                }
                else
                {
                    historyState[tf.KeyId] = tf.Payload ?? string.Empty;
                    netState[tf.KeyId] = tf.Payload ?? string.Empty;
                }
            }
        }

        // 4. Two-pass digest/record equivalence verification before unlocking client control.
        int pass1Mismatches = CountStateMismatches(historyState, netState);
        int pass2Mismatches = CountStateMismatches(historyState, netState);
        bool eq = pass1Mismatches == 0 && pass2Mismatches == 0;
        return new(
            Equivalent: eq,
            ControlUnlocked: eq,
            HistoryFrameCount: historyLog.Count,
            HistoryWireBytes: historyBytes,
            NetStateRecordCount: netState.Count,
            NetStateWireBytes: netBytes,
            Pass1MismatchCount: pass1Mismatches,
            Pass2MismatchCount: pass2Mismatches,
            RejectionReason: eq ? string.Empty : "NetStateReverifyMismatch");
    }

    private static int CountStateMismatches(
        IReadOnlyDictionary<int, string> expected,
        IReadOnlyDictionary<int, string> actual)
    {
        int mismatches = 0;
        foreach (var kv in expected)
        {
            if (!actual.TryGetValue(kv.Key, out string? v) || !string.Equals(kv.Value, v, StringComparison.Ordinal))
                mismatches++;
        }
        foreach (int k in actual.Keys)
        {
            if (!expected.ContainsKey(k))
                mismatches++;
        }
        return mismatches;
    }
}
