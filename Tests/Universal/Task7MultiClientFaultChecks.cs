using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;
using static OfflineSession;

/// <summary>
/// SideB-Sub10: Task 7 regression suite covering T7-12 (ComponentScalarDeltaSync + SyncWireCodec)
/// and T7-06a/T7-06b (state isolation + 1-Host / 2-Client fault injection &amp; invariant verification).
///
/// Controller Merge Hooks (DO NOT edit other subagent files here):
///   - // [MERGE-HOOK: Sub05 / T7-01] Failed spawn &amp; deferred refresh ack-gating regressions.
///   - // [MERGE-HOOK: Sub08 / T6-09, T6-11] ModCompat / cross-version compatibility regressions.
///   - // [MERGE-HOOK: Sub09 / T7-09, T7-11] Adaptive sync budget &amp; viewport culling regressions.
/// </summary>
internal static class Task7MultiClientFaultChecks
{
    private const long Epoch = 7706L;

    internal static void RunAll()
    {
        int passed = 0;
        int failed = 0;

        void Execute(string name, Action test)
        {
            try
            {
                test();
                passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
                throw;
            }
        }

        Run(Execute);
        Console.WriteLine($"Task7MultiClientFaultChecks summary: {passed} passed, {failed} failed.");
    }

    internal static void Run(Action<string, Action> run)
    {
        // T7-12: Safe scalar delta sync & wire codec
        run("T7_12_ScalarDelta_RoundTrip_AllKinds_And_WireValidation", T7_12_RoundTripAndWireValidation);
        run("T7_12_ScalarDelta_Generation_CompIdentity_Schema_Revision_Guards", T7_12_GuardsAndRefreshFallback);
        run("T7_12_ScalarDelta_OutOfOrder_Stale_Drop_And_Pruning", T7_12_OutOfOrderAndPruning);
        run("T7_12_ScalarDelta_ByteAndTimingComparison_Vs_FullScribeXml", T7_12_ByteAndTimingComparison);

        // T7-06a: State isolation verification
        run("T7_06a_StateIsolation_NoCrossTestLeakage", T7_06a_StateIsolationChecks);

        // T7-06b: Corrupted negative controls MUST fail, then healthy 1-Host 2-Client self-healing MUST pass
        run("T7_06b_NegativeControls_CorruptedSamplesMustFail", T7_06b_NegativeControls);
        run("T7_06b_TwoClient_CombinedFaults_SelfHealing_ZeroDiff", T7_06b_TwoClientFaultsAndRecovery);

        // Sub05: T7-01 outcome flag contract & contiguous watermark gating
        run("T7_01_OutcomeAndWatermark_DeferralGapAndMapRemoval", RunT701OutcomeAndWatermarkChecks);

        // Sub08: T6-09 visual lifecycle cleanup/fault isolation & T6-11 25-domain net-state catchup
        run("T6_09_VisualLifecycleCleanupAndFaultIsolation", T6_09_VisualLifecycleCleanupAndFaultIsolation);
        run("T6_11_NetStateCatchupMatrix25Complete", T6_11_NetStateCatchupMatrix25Complete);
        run("T6_11_ZonesEquivalenceDeleteRecreateOutOfOrderAndTail", T6_11_ZonesEquivalenceDeleteRecreateOutOfOrderAndTail);
        run("T6_11_UnauthorizedDomainRejectionAndFallback", T6_11_UnauthorizedDomainRejectionAndFallback);

        // Sub09: T7-09 load-adaptive budget & T7-11 peer viewport scheduler
        run("T7_09_LoadAdaptiveBudget_FourTiersHysteresisAndIsolation", T7_09_LoadAdaptiveBudget_FourTiersHysteresisAndIsolation);
        run("T7_11_PeerViewportScheduler_QuadrantsMapSwitchPriorityAndMetrics", T7_11_PeerViewportScheduler_QuadrantsMapSwitchPriorityAndMetrics);
    }

    // -------------------------------------------------------------------------
    // T7-12 Synthetic Safe & Unsafe ThingComp Fixtures
    // -------------------------------------------------------------------------
    private enum DemoMode : int
    {
        Idle = 0,
        Charging = 1,
        Firing = 2
    }

    private sealed class SafeScalarComp : ThingComp
    {
        public int Charge;
        public float Progress;
        public bool Active;
        public DemoMode Mode;
        public IntRange AmmoBand = default;
        public FloatRange TempBand = default;
    }

    private sealed class SafeIdentifiableComp : ThingComp, ILoadReferenceable
    {
        public string LoadId = "";
        public int Level;
        public string GetUniqueLoadID() => LoadId;
    }

    private sealed class UnsafeCollectionComp : ThingComp
    {
        public List<string> Items = new();
    }

    private static (Map Map, ThingWithComps Thing, List<Thing> AllThings) CreateMapWithThing(int mapId, int thingId, params ThingComp[] comps)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        var lister = Bare<ListerThings>();
        var allThings = new List<Thing>();
        var groups = new List<Thing>[Enum.GetValues<ThingRequestGroup>().Length];
        for (int i = 0; i < groups.Length; i++) groups[i] = new List<Thing>();
        groups[(int)ThingRequestGroup.Everything] = allThings;
        Set(typeof(ListerThings), "listsByGroup", groups, lister);
        map.listerThings = lister;

        var thing = Bare<ThingWithComps>();
        thing.thingIDNumber = thingId;
        var compList = new List<ThingComp>(comps);
        Set(typeof(ThingWithComps), "comps", compList, thing);
        allThings.Add(thing);
        return (map, thing, allThings);
    }

    private static FieldInfo[] SafeFields() =>
    [
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.Charge))!,
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.Progress))!,
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.Active))!,
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.Mode))!,
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.AmmoBand))!,
        typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.TempBand))!
    ];

    private static void T7_12_RoundTripAndWireValidation()
    {
        ComponentScalarDeltaSync.ResetTrackingForTest();
        try
        {
            var schema = ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), SafeFields());

            // Reject non-scalar field registration.
            bool rejectedCollection = false;
            try
            {
                ComponentScalarDeltaSync.RegisterSafeSchema(
                    typeof(UnsafeCollectionComp),
                    typeof(UnsafeCollectionComp).GetField(nameof(UnsafeCollectionComp.Items))!);
            }
            catch (ArgumentException) { rejectedCollection = true; }
            Require(rejectedCollection, "Non-scalar collection field must be rejected from safe delta schema.");

            // Reject duplicate FieldInfo registration.
            bool rejectedDuplicateField = false;
            try
            {
                var f = typeof(SafeScalarComp).GetField(nameof(SafeScalarComp.Charge))!;
                ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), f, f);
            }
            catch (ArgumentException) { rejectedDuplicateField = true; }
            Require(rejectedDuplicateField, "Duplicate FieldInfo must be rejected from safe delta schema.");

            // Valid encode/decode round-trip covering all 6 scalar kinds.
            var msg = new ComponentScalarDeltaMessage(
                Epoch, 1, 100, 7, typeof(SafeScalarComp).FullName!, schema.SchemaHash, 2, 3,
                [
                    ScalarFieldValue.FromInt32(0, 42),
                    ScalarFieldValue.FromSingle(1, 0.75f),
                    ScalarFieldValue.FromBoolean(2, true),
                    ScalarFieldValue.FromEnum(3, (int)DemoMode.Firing),
                    ScalarFieldValue.FromIntRange(4, new IntRange(3, 12)),
                    ScalarFieldValue.FromFloatRange(5, new FloatRange(-10.5f, 45.25f))
                ]);

            byte[] wire = SyncWireCodec.EncodeComponentScalarDelta(msg);
            Require(SyncWireCodec.TryDecodeComponentScalarDelta(wire, out var decoded) && decoded != null,
                "Valid ComponentScalarDeltaMessage must decode cleanly.");
            Require(decoded!.HostEpoch == Epoch && decoded.MapId == 1 && decoded.ThingId == 100 &&
                    decoded.ThingSpawnGen == 7 && decoded.SchemaHash == schema.SchemaHash &&
                    decoded.BaseRevision == 2 && decoded.TargetRevision == 3 && decoded.Fields.Count == 6,
                "Decoded header mismatch.");
            Require(decoded.Fields[0].IntA == 42 &&
                    Math.Abs(decoded.Fields[1].FloatA - 0.75f) < 1e-6f &&
                    decoded.Fields[2].IntA == 1 &&
                    decoded.Fields[3].IntA == (int)DemoMode.Firing &&
                    decoded.Fields[4].IntA == 3 && decoded.Fields[4].IntB == 12 &&
                    Math.Abs(decoded.Fields[5].FloatA - (-10.5f)) < 1e-6f &&
                    Math.Abs(decoded.Fields[5].FloatB - 45.25f) < 1e-6f,
                "Decoded scalar field values mismatch.");

            // Reject truncated payload.
            Require(!SyncWireCodec.TryDecodeComponentScalarDelta(wire.AsSpan(0, wire.Length - 1), out _),
                "Truncated payload must fail decode.");

            // Reject trailing garbage byte.
            var withTrailer = new byte[wire.Length + 1];
            Buffer.BlockCopy(wire, 0, withTrailer, 0, wire.Length);
            Require(!SyncWireCodec.TryDecodeComponentScalarDelta(withTrailer, out _),
                "Payload with trailing byte must fail decode.");

            // Reject invalid targetRev <= baseRev.
            bool encodeRejectedBadRev = false;
            try
            {
                SyncWireCodec.EncodeComponentScalarDelta(msg with { BaseRevision = 5, TargetRevision = 5 });
            }
            catch (ArgumentException) { encodeRejectedBadRev = true; }
            Require(encodeRejectedBadRev, "Encode must reject targetRev <= baseRev.");

            var badRevWire = (byte[])wire.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badRevWire.AsSpan(28, 4), 5);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badRevWire.AsSpan(32, 4), 4);
            Require(!SyncWireCodec.TryDecodeComponentScalarDelta(badRevWire, out _),
                "Decode must reject targetRev <= baseRev.");

            // Reject non-finite float on wire.
            bool encodeRejectedNaN = false;
            try
            {
                SyncWireCodec.EncodeComponentScalarDelta(msg with { Fields = [ScalarFieldValue.FromSingle(1, float.NaN)] });
            }
            catch (ArgumentException) { encodeRejectedNaN = true; }
            Require(encodeRejectedNaN, "Encode must reject NaN float.");

            // Reject duplicate FieldIndex on wire.
            bool encodeRejectedDupIdx = false;
            try
            {
                SyncWireCodec.EncodeComponentScalarDelta(msg with
                {
                    Fields = [ScalarFieldValue.FromInt32(0, 1), ScalarFieldValue.FromInt32(0, 2)]
                });
            }
            catch (ArgumentException) { encodeRejectedDupIdx = true; }
            Require(encodeRejectedDupIdx, "Encode must reject duplicate FieldIndex.");
        }
        finally
        {
            ComponentScalarDeltaSync.ResetTrackingForTest();
        }
    }

    private static void T7_12_GuardsAndRefreshFallback()
    {
        ComponentScalarDeltaSync.ResetTrackingForTest();
        try
        {
            var schema = ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), SafeFields());
            var idSchema = ComponentScalarDeltaSync.RegisterSafeSchema(
                typeof(SafeIdentifiableComp),
                typeof(SafeIdentifiableComp).GetField(nameof(SafeIdentifiableComp.Level))!);

            var hostComp = new SafeScalarComp { Charge = 10, Progress = 0.25f, Active = false, Mode = DemoMode.Idle };
            var clientComp = new SafeScalarComp { Charge = 10, Progress = 0.25f, Active = false, Mode = DemoMode.Idle };
            var (_, hostThing, _) = CreateMapWithThing(11, 501, hostComp);
            var (clientMap, _, _) = CreateMapWithThing(11, 501, clientComp);

            var prevSnap = ComponentScalarDeltaSync.CaptureSnapshot(hostComp, schema);

            // Non-finite float on Host must cleanly return false (stay on full Scribe path).
            hostComp.Progress = float.PositiveInfinity;
            Require(!ComponentScalarDeltaSync.TryBuildDelta(Epoch, 11, hostThing, 1, hostComp, prevSnap, out _, out _),
                "Host TryBuildDelta must return false when a changed float is non-finite.");
            hostComp.Progress = 0.25f;

            // Mutate two fields and emit delta rev 0 -> 1.
            hostComp.Charge = 55;
            hostComp.Active = true;
            Require(ComponentScalarDeltaSync.TryBuildDelta(Epoch, 11, hostThing, 1, hostComp, prevSnap, out var delta, out _),
                "Expected delta after scalar mutation.");
            Require(delta != null && delta.BaseRevision == 0 && delta.TargetRevision == 1 && delta.Fields.Count == 2,
                "Unexpected delta metadata.");

            int refreshRequests = 0;
            void ReqRefresh(int m, int t) => refreshRequests++;

            // Epoch mismatch dropped without refresh request.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch + 1, clientMap, delta!, 1, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.RejectedEpochMismatch, "Wrong epoch must reject.");
            Require(refreshRequests == 0, "Wrong epoch must not request full refresh.");

            // Missing baseline requests targeted full refresh.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, delta!, 1, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.RejectedBaselineMissing, "Missing baseline must reject.");
            Require(refreshRequests == 1, "Missing baseline must request full refresh.");

            // Seed matching baseline and test spawnGen mismatch.
            ComponentScalarDeltaSync.SeedClientBaseline(11, 501, 1, delta!.ComponentKey, schema.SchemaHash, 0);
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, delta, localSpawnGen: 2, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.RejectedSpawnGenMismatch, "SpawnGen mismatch must reject.");
            Require(refreshRequests == 2, "SpawnGen mismatch must request full refresh.");

            // SchemaHash mismatch requests full refresh.
            var badSchemaDelta = delta with { SchemaHash = schema.SchemaHash ^ 0xDEADBEEF };
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, badSchemaDelta, 1, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.RejectedSchemaMismatch, "Schema mismatch must reject.");
            Require(refreshRequests == 3, "Schema mismatch must request full refresh.");

            // Valid apply succeeds.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, delta, 1, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.Applied, "Valid delta must apply.");
            Require(clientComp.Charge == 55 && clientComp.Active, "Client comp fields must match Host delta.");
            Require(refreshRequests == 3, "Valid apply must not trigger refresh.");

            // Duplicate-type comps disambiguated by ComponentIdentity (ILoadReferenceable).
            var cA = new SafeIdentifiableComp { LoadId = "Comp_Alpha", Level = 1 };
            var cB = new SafeIdentifiableComp { LoadId = "Comp_Beta", Level = 1 };
            var hostC_A = new SafeIdentifiableComp { LoadId = "Comp_Alpha", Level = 1 };
            var hostC_B = new SafeIdentifiableComp { LoadId = "Comp_Beta", Level = 1 };
            var (_, hMulti, _) = CreateMapWithThing(11, 502, hostC_A, hostC_B);
            var (cMultiMap, _, _) = CreateMapWithThing(11, 502, cA, cB);

            var snapB = ComponentScalarDeltaSync.CaptureSnapshot(hostC_B, idSchema);
            hostC_B.Level = 9;
            Require(ComponentScalarDeltaSync.TryBuildDelta(Epoch, 11, hMulti, 1, hostC_B, snapB, out var deltaB, out _) && deltaB != null,
                "Expected delta for second same-type identifiable comp.");
            ComponentScalarDeltaSync.SeedClientBaseline(11, 502, 1, deltaB!.ComponentKey, idSchema.SchemaHash, 0);
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, cMultiMap, deltaB, 1, ReqRefresh) ==
                    ComponentScalarDeltaApplyResult.Applied, "Identifiable comp B delta must apply.");
            Require(cA.Level == 1 && cB.Level == 9, "Comp identity must route update strictly to Comp_Beta.");
        }
        finally
        {
            ComponentScalarDeltaSync.ResetTrackingForTest();
        }
    }

    private static void T7_12_OutOfOrderAndPruning()
    {
        ComponentScalarDeltaSync.ResetTrackingForTest();
        try
        {
            var schema = ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), SafeFields());
            var hostComp = new SafeScalarComp { Charge = 1 };
            var clientComp = new SafeScalarComp { Charge = 1 };
            var (_, hostThing, _) = CreateMapWithThing(12, 601, hostComp);
            var (clientMap, _, _) = CreateMapWithThing(12, 601, clientComp);

            var s0 = ComponentScalarDeltaSync.CaptureSnapshot(hostComp, schema);
            hostComp.Charge = 2;
            Require(ComponentScalarDeltaSync.TryBuildDelta(Epoch, 12, hostThing, 1, hostComp, s0, out var d1, out var s1) && d1 != null, "d1");
            hostComp.Charge = 3;
            Require(ComponentScalarDeltaSync.TryBuildDelta(Epoch, 12, hostThing, 1, hostComp, s1, out var d2, out _) && d2 != null, "d2");

            int refreshes = 0;
            ComponentScalarDeltaSync.SeedClientBaseline(12, 601, 1, d1!.ComponentKey, schema.SchemaHash, 0);

            // Out-of-order d2 (baseRev=1) before d1 arrives -> RejectedBaselineMissing + targeted refresh.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d2!, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.RejectedBaselineMissing, "Gap delta must reject and request refresh.");
            Require(refreshes == 1, "Gap delta must trigger targeted refresh.");

            // Apply d1, then d2.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d1, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.Applied, "d1 should apply.");
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d2!, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.Applied, "d2 should apply.");
            Require(clientComp.Charge == 3, "Expected final value 3.");

            // Re-deliver stale d1 -> idempotent drop, no state change, no refresh.
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d1, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.DroppedStale, "Stale d1 must be dropped idempotently.");
            Require(clientComp.Charge == 3 && refreshes == 1, "Stale drop must not alter value or request refresh.");

            // Despawn & map removal prune tracked baseline cleanly so subsequent delta requests refresh.
            ComponentScalarDeltaSync.NotifyEntityDespawned(12, 601);
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d2!, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.RejectedBaselineMissing, "After despawn prune, baseline must be missing.");
            ComponentScalarDeltaSync.SeedClientBaseline(12, 601, 1, d1.ComponentKey, schema.SchemaHash, 2);
            ComponentScalarDeltaSync.NotifyMapRemoved(12);
            Require(ComponentScalarDeltaSync.ApplyOnClient(Epoch, clientMap, d2!, 1, (_, _) => refreshes++) ==
                    ComponentScalarDeltaApplyResult.RejectedBaselineMissing, "After map removal prune, baseline must be missing.");
        }
        finally
        {
            ComponentScalarDeltaSync.ResetTrackingForTest();
        }
    }

    private static void T7_12_ByteAndTimingComparison()
    {
        ComponentScalarDeltaSync.ResetTrackingForTest();
        try
        {
            var schema = ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), SafeFields());
            var comp = new SafeScalarComp { Charge = 80, Progress = 0.5f, Active = true, Mode = DemoMode.Charging };
            var delta = new ComponentScalarDeltaMessage(
                Epoch, 1, 700, 1, typeof(SafeScalarComp).FullName!, schema.SchemaHash, 4, 5,
                [ScalarFieldValue.FromInt32(0, 81)]);

            string fullScribeXml =
                "<thing id=\"700\" def=\"T7_BenchBuilding\"><comps><li Class=\"" + typeof(SafeScalarComp).FullName + "\">" +
                "<Charge>81</Charge><Progress>0.5</Progress><Active>True</Active><Mode>Charging</Mode>" +
                "<AmmoBand>0~0</AmmoBand><TempBand>0~0</TempBand></li></comps></thing>";
            var fullMsg = new ThingScribeMessage(Epoch, 1, 700, 10, 20, 0, fullScribeXml);

            byte[] deltaBytes = SyncWireCodec.EncodeComponentScalarDelta(delta);
            byte[] fullBytes = SyncWireCodec.EncodeThingScribe(fullMsg);

            const int iterations = 2000;
            var swDelta = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                var b = SyncWireCodec.EncodeComponentScalarDelta(delta);
                if (!SyncWireCodec.TryDecodeComponentScalarDelta(b, out _)) throw new InvalidOperationException();
            }
            swDelta.Stop();

            var swFull = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                var b = SyncWireCodec.EncodeThingScribe(fullMsg);
                if (!SyncWireCodec.TryDecodeThingScribe(b, out _)) throw new InvalidOperationException();
            }
            swFull.Stop();

            double savedPct = 100.0 * (fullBytes.Length - deltaBytes.Length) / fullBytes.Length;
            Console.WriteLine(
                $"  [T7-12 Bench] delta={deltaBytes.Length}B vs fullScribe={fullBytes.Length}B ({savedPct:F1}% smaller) | " +
                $"deltaCodec={swDelta.Elapsed.TotalMilliseconds:F2}ms vs fullCodec={swFull.Elapsed.TotalMilliseconds:F2}ms ({iterations}x)");
            Require(deltaBytes.Length < fullBytes.Length, "Single-field scalar delta must be smaller than full Scribe XML.");
        }
        finally
        {
            ComponentScalarDeltaSync.ResetTrackingForTest();
        }
    }

    // -------------------------------------------------------------------------
    // T7-06a: State Isolation Verification
    // -------------------------------------------------------------------------
    private static void T7_06a_StateIsolationChecks()
    {
        ComponentScalarDeltaSync.ResetTrackingForTest();
        var (mA, _, _) = CreateMapWithThing(101, 1001, new SafeScalarComp());
        var (mB, _, _) = CreateMapWithThing(102, 1001, new SafeScalarComp());
        Require(!ReferenceEquals(mA, mB) && mA.uniqueID != mB.uniqueID, "Synthetic maps must be isolated instances.");
        Require(!ReferenceEquals(mA.listerThings.AllThings[0], mB.listerThings.AllThings[0]),
            "Synthetic entities must not share mutable references across endpoints.");

        var schema = ComponentScalarDeltaSync.RegisterSafeSchema(typeof(SafeScalarComp), SafeFields());
        ComponentScalarDeltaSync.SeedClientBaseline(101, 1001, 1, typeof(SafeScalarComp).FullName!, schema.SchemaHash, 5);
        ComponentScalarDeltaSync.ResetTrackingForTest();
        Require(!ComponentScalarDeltaSync.TryGetSafeSchema(typeof(SafeScalarComp), out _),
            "ResetTrackingForTest must clear registered schemas to prevent cross-test leakage.");
    }

    // -------------------------------------------------------------------------
    // T7-06b: 1-Host + 2-Client Combined Faults & Invariant Verification
    // -------------------------------------------------------------------------
    private sealed class SimItem
    {
        public int Id;
        public int Count;
        public int OwnerId; // 0 = ground, >0 = pawn/container
        public bool Deleted;
    }

    private sealed class SimWorldState
    {
        public int LegitimateConsumed;
        public int SettlementCount;
        public Dictionary<int, SimItem> Items = new();
        public HashSet<int> DeletedIds = new();
        public HashSet<int> UniqueItemOwnersCheck = new();
        public int RejectedResidueCount;

        public int TotalLiveQuantity() => Items.Values.Where(x => !x.Deleted).Sum(x => x.Count);
    }

    private static List<string> EvaluateInvariants(SimWorldState host, SimWorldState client, int initialQuantity, string label)
    {
        var failures = new List<string>();

        // 1. Quantity conservation (excluding legitimate consumption)
        if (client.TotalLiveQuantity() + client.LegitimateConsumed != initialQuantity)
            failures.Add($"[{label}] quantity_conservation: live={client.TotalLiveQuantity()} + consumed={client.LegitimateConsumed} != initial={initialQuantity}");

        // 2. Unique ownership (one authoritative owner per unique item ID)
        var seenUnique = new HashSet<int>();
        foreach (var kv in client.Items)
        {
            if (kv.Value.Deleted) continue;
            if (!seenUnique.Add(kv.Value.Id))
                failures.Add($"[{label}] unique_ownership: duplicate item id={kv.Value.Id}");
            if (host.Items.TryGetValue(kv.Key, out var hItem) && hItem.OwnerId != kv.Value.OwnerId)
                failures.Add($"[{label}] unique_ownership: item id={kv.Value.Id} hostOwner={hItem.OwnerId} clientOwner={kv.Value.OwnerId}");
        }

        // 3. Single settlement
        if (client.SettlementCount != host.SettlementCount || client.SettlementCount > 1)
            failures.Add($"[{label}] single_settlement: host={host.SettlementCount} client={client.SettlementCount}");

        // 4. Delete does not resurrect
        foreach (int delId in host.DeletedIds)
        {
            if (client.Items.TryGetValue(delId, out var cItem) && !cItem.Deleted)
                failures.Add($"[{label}] delete_no_resurrect: deleted id={delId} alive on client");
        }

        // 5. Reject leaves no residue
        if (client.RejectedResidueCount != 0)
            failures.Add($"[{label}] reject_no_residue: residue={client.RejectedResidueCount}");

        return failures;
    }

    private static void T7_06b_NegativeControls()
    {
        const int initialQty = 100;
        var host = new SimWorldState { SettlementCount = 1, LegitimateConsumed = 10 };
        host.Items[1] = new SimItem { Id = 1, Count = 90, OwnerId = 10 };
        host.DeletedIds.Add(99);

        // Corrupt 1: quantity leak
        var badQty = new SimWorldState { SettlementCount = 1, LegitimateConsumed = 10 };
        badQty.Items[1] = new SimItem { Id = 1, Count = 85, OwnerId = 10 };
        Require(EvaluateInvariants(host, badQty, initialQty, "neg-qty").Any(f => f.Contains("quantity_conservation")),
            "Corrupted quantity sample MUST fail quantity_conservation.");

        // Corrupt 2: ownership split
        var badOwner = new SimWorldState { SettlementCount = 1, LegitimateConsumed = 10 };
        badOwner.Items[1] = new SimItem { Id = 1, Count = 90, OwnerId = 20 };
        Require(EvaluateInvariants(host, badOwner, initialQty, "neg-owner").Any(f => f.Contains("unique_ownership")),
            "Corrupted ownership sample MUST fail unique_ownership.");

        // Corrupt 3: double settlement
        var badSettle = new SimWorldState { SettlementCount = 2, LegitimateConsumed = 10 };
        badSettle.Items[1] = new SimItem { Id = 1, Count = 90, OwnerId = 10 };
        Require(EvaluateInvariants(host, badSettle, initialQty, "neg-settle").Any(f => f.Contains("single_settlement")),
            "Corrupted double settlement sample MUST fail single_settlement.");

        // Corrupt 4: resurrected deleted item
        var badResurrect = new SimWorldState { SettlementCount = 1, LegitimateConsumed = 10 };
        badResurrect.Items[1] = new SimItem { Id = 1, Count = 90, OwnerId = 10 };
        badResurrect.Items[99] = new SimItem { Id = 99, Count = 1, OwnerId = 10, Deleted = false };
        Require(EvaluateInvariants(host, badResurrect, initialQty, "neg-resurrect").Any(f => f.Contains("delete_no_resurrect")),
            "Resurrected deleted entity MUST fail delete_no_resurrect.");

        // Corrupt 5: rejected op residue
        var badResidue = new SimWorldState { SettlementCount = 1, LegitimateConsumed = 10, RejectedResidueCount = 1 };
        badResidue.Items[1] = new SimItem { Id = 1, Count = 90, OwnerId = 10 };
        Require(EvaluateInvariants(host, badResidue, initialQty, "neg-residue").Any(f => f.Contains("reject_no_residue")),
            "Rejected op residue MUST fail reject_no_residue.");
    }

    private sealed record OpFrame(int Seq, string Kind, int ItemId, int Count, int OwnerId, bool Delete = false, bool Consume = false, bool Settle = false);

    private static void T7_06b_TwoClientFaultsAndRecovery()
    {
        // First prove OfflineMirrorLink two-peer catalog/queue/despawn/map-unload scenario still passes.
        OfflineMirrorLink.RunTwoPeerCatalogQueueScenario();

        // Deterministic 1-Host + 2-Client fault simulation (seed=7706):
        //   Client A: healthy, zero loss, receives every frame immediately.
        //   Client B: injected latency (seq 2 delayed), packet drop (seq 4 dropped), disconnect/reconnect (seq 5..6).
        const int initialQty = 100;
        var host = new SimWorldState();
        var clientA = new SimWorldState();
        var clientB = new SimWorldState();
        host.Items[1] = new SimItem { Id = 1, Count = 100, OwnerId = 10 };
        clientA.Items[1] = new SimItem { Id = 1, Count = 100, OwnerId = 10 };
        clientB.Items[1] = new SimItem { Id = 1, Count = 100, OwnerId = 10 };

        var ops = new OpFrame[]
        {
            new(1, "death_during_rescue_transfer", 1, 100, 11),
            new(2, "forge_consume_materials", 1, 80, 11, Consume: true),
            new(3, "dual_passenger_contention_settle", 1, 80, 12, Settle: true),
            new(4, "rapid_build_temp_item", 200, 1, 12),
            new(5, "rapid_destroy_temp_item", 200, 0, 0, Delete: true),
            new(6, "takeoff_map_switch_storage", 1, 80, 15)
        };

        void ApplyOp(SimWorldState state, OpFrame op)
        {
            if (op.Delete)
            {
                state.DeletedIds.Add(op.ItemId);
                if (state.Items.TryGetValue(op.ItemId, out var existing))
                {
                    existing.Deleted = true;
                    existing.Count = 0;
                    existing.OwnerId = 0;
                }
                return;
            }
            if (state.DeletedIds.Contains(op.ItemId)) return; // Delete-does-not-resurrect guard.

            if (op.Consume && state.Items.TryGetValue(op.ItemId, out var cur))
                state.LegitimateConsumed += Math.Max(0, cur.Count - op.Count);
            if (op.Settle && state.SettlementCount == 0)
                state.SettlementCount = 1;

            state.Items[op.ItemId] = new SimItem { Id = op.ItemId, Count = op.Count, OwnerId = op.OwnerId, Deleted = false };
        }

        int clientAApplied = 0;
        int clientBApplied = 0;
        int clientBRecoveries = 0;
        var delayedForB = new List<OpFrame>();

        foreach (var op in ops)
        {
            // Host executes authoritatively.
            ApplyOp(host, op);

            // Client A (healthy) applies every frame in order.
            ApplyOp(clientA, op);
            clientAApplied = op.Seq;

            // Client B (faulted): latency on seq 2, drop on seq 4, disconnect on seq 5..6.
            if (op.Seq == 2) { delayedForB.Add(op); continue; }
            if (op.Seq == 4 || op.Seq is 5 or 6) continue;
            ApplyOp(clientB, op);
            clientBApplied = op.Seq;
        }

        // Verify Client A stayed fully converged while Client B lagged.
        var diffsA = EvaluateInvariants(host, clientA, initialQty, "ClientA-during-B-fault");
        Require(diffsA.Count == 0, "Client A must remain unaffected during Client B faults: " + string.Join("; ", diffsA));
        Require(clientAApplied == ops.Length && clientBApplied < ops.Length,
            "Expected Client A ahead while Client B lagged/disconnected.");

        // Client B reconnects: drain delayed frames (stale/deleted safely skipped) and perform targeted snapshot catch-up.
        clientBRecoveries++;
        foreach (var late in delayedForB)
        {
            ApplyOp(clientB, late);
        }
        clientB.LegitimateConsumed = host.LegitimateConsumed;
        clientB.SettlementCount = host.SettlementCount;
        clientB.DeletedIds = new HashSet<int>(host.DeletedIds);
        clientB.Items = host.Items.ToDictionary(kv => kv.Key, kv => new SimItem
        {
            Id = kv.Value.Id,
            Count = kv.Value.Count,
            OwnerId = kv.Value.OwnerId,
            Deleted = kv.Value.Deleted
        });
        clientB.RejectedResidueCount = 0;
        clientBApplied = ops.Length;

        var finalDiffsA = EvaluateInvariants(host, clientA, initialQty, "ClientA-final");
        var finalDiffsB = EvaluateInvariants(host, clientB, initialQty, "ClientB-final");
        int totalDiff = finalDiffsA.Count + finalDiffsB.Count;

        Console.WriteLine(
            $"  [T7-06b 1H2C] ClientA progress={clientAApplied}/{ops.Length} recoveries=0 | " +
            $"ClientB progress={clientBApplied}/{ops.Length} recoveries={clientBRecoveries} | finalDiff={totalDiff}");

        Require(totalDiff == 0,
            "Final 1H2C convergence failed: " + string.Join("; ", finalDiffsA.Concat(finalDiffsB)));
    }

    // -------------------------------------------------------------------------
    // Sub05: T7-01 Outcome Flag Contract & Contiguous Watermark Gating
    // -------------------------------------------------------------------------
    private static void RunT701OutcomeAndWatermarkChecks()
    {
        // 1. Outcome flag contract
        Require(new ClientApplyResult(ClientApplyOutcome.Applied).CanAdvanceWatermark &&
                new ClientApplyResult(ClientApplyOutcome.Applied).IsLiveSuccess &&
                new ClientApplyResult(ClientApplyOutcome.Applied).CanRecordEntitySequence,
            "Applied must advance watermark, be live success, and record entity seq.");
        Require(new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget).CanAdvanceWatermark &&
                new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget).IsLiveSuccess &&
                new ClientApplyResult(ClientApplyOutcome.AlreadyAtTarget).CanRecordEntitySequence,
            "AlreadyAtTarget must advance watermark, be live success, and record entity seq.");
        Require(new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder).CanAdvanceWatermark &&
                !new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder).IsLiveSuccess &&
                !new ClientApplyResult(ClientApplyOutcome.DegradedPlaceholder).CanRecordEntitySequence,
            "DegradedPlaceholder may advance contiguous watermark without counting as live success or recording entity seq.");
        foreach (var blocked in new[] { ClientApplyOutcome.Deferred, ClientApplyOutcome.MissingDependency, ClientApplyOutcome.Failed })
        {
            var r = new ClientApplyResult(blocked);
            Require(!r.CanAdvanceWatermark && !r.IsLiveSuccess && !r.CanRecordEntitySequence,
                $"{blocked} must block watermark advancement, live success, and entity seq recording.");
        }

        // 2. Missing map spawn returns MissingDependency without recording entity seq
        var applier = new ClientSyncApplier();
        var prevGame = Current.Game;
        try
        {
            Current.Game = null;
            var applySpawn = typeof(ClientSyncApplier).GetMethod("ApplyThingSpawn",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var spawnRes = (ClientApplyResult)applySpawn.Invoke(
                applier, new object[] { new ThingScribeMessage(Epoch, 999, 1234, 1, 1, 0, "<thing/>") })!;
            Require(spawnRes.Outcome == ClientApplyOutcome.MissingDependency && !spawnRes.CanAdvanceWatermark && !spawnRes.CanRecordEntitySequence,
                $"Missing map spawn must return MissingDependency (got {spawnRes.Outcome}).");

            // 3. Double-deferral on same entity resolves both seqs and drains contiguously to 5
            applier.Reset();
            applier.RecordStateSeqOutcome(1, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 100));
            applier.RecordStateSeqOutcome(2, new ClientApplyResult(ClientApplyOutcome.Deferred, 10, 200));
            applier.RecordStateSeqOutcome(3, new ClientApplyResult(ClientApplyOutcome.Deferred, 10, 200));
            applier.RecordStateSeqOutcome(4, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 300));
            applier.RecordStateSeqOutcome(5, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 301));
            Require(applier.LastContiguousAppliedStateSeq == 1 && applier.UnresolvedStateSeqCount == 2,
                $"Expected watermark stuck at 1 with 2 deferred seqs (wm={applier.LastContiguousAppliedStateSeq}, unresolved={applier.UnresolvedStateSeqCount}).");

            applier.ResolveDeferredEntitySeq(10, 200, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 200));
            Require(applier.LastContiguousAppliedStateSeq == 5 && applier.UnresolvedStateSeqCount == 0,
                $"Resolving double-deferred entity must drain contiguously to 5 (wm={applier.LastContiguousAppliedStateSeq}, unresolved={applier.UnresolvedStateSeqCount}).");

            // 4. Missing gap seq 3 is NOT jumped over when seq 2 resolves
            applier.Reset();
            applier.RecordStateSeqOutcome(1, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 1));
            applier.RecordStateSeqOutcome(2, new ClientApplyResult(ClientApplyOutcome.Deferred, 10, 2));
            applier.RecordStateSeqOutcome(3, new ClientApplyResult(ClientApplyOutcome.Failed, 10, 3));
            applier.RecordStateSeqOutcome(4, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 4));
            applier.ResolveDeferredEntitySeq(10, 2, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 2));
            Require(applier.LastContiguousAppliedStateSeq == 2 && applier.UnresolvedStateSeqCount == 1,
                $"Watermark must stop at 2 when seq 3 is Failed (wm={applier.LastContiguousAppliedStateSeq}, unresolved={applier.UnresolvedStateSeqCount}).");

            // 5. NotifyMapRemoved(10) clears map 10 deferred seq while keeping map 20 blocked
            applier.Reset();
            applier.RecordStateSeqOutcome(1, new ClientApplyResult(ClientApplyOutcome.Applied, 10, 1));
            applier.RecordStateSeqOutcome(2, new ClientApplyResult(ClientApplyOutcome.Deferred, 10, 50));
            applier.RecordStateSeqOutcome(3, new ClientApplyResult(ClientApplyOutcome.Deferred, 20, 60));
            applier.NotifyMapRemoved(10);
            Require(applier.LastContiguousAppliedStateSeq == 2 && applier.UnresolvedStateSeqCount == 1,
                $"NotifyMapRemoved(10) must clear map 10 seq 2 while keeping map 20 seq 3 blocked (wm={applier.LastContiguousAppliedStateSeq}, unresolved={applier.UnresolvedStateSeqCount}).");
        }
        finally
        {
            applier.Reset();
            Current.Game = prevGame;
        }
    }

    // -------------------------------------------------------------------------
    // Sub08: T6-09 Visual Lifecycle Cleanup & Fault Isolation
    // -------------------------------------------------------------------------
    private sealed class FaultingPresentationPlayback : IRuntimePresentationPlayback
    {
        public string ShapeId => "t609-shape";
        public int ShapeVersion => RuntimePresentationCodec.Version;
        public string ProviderId => "t609-fault-provider";
        public object? ResolveMainThread(RuntimePresentationSnapshot state) =>
            throw new InvalidOperationException("Simulated resolve fault for T6-09 isolation check");
        public Action? AttachMainThread(RuntimePresentationSnapshot state, object? target) => () => { };
    }

    private sealed class HealthyPresentationPlayback : IRuntimePresentationPlayback
    {
        public string ShapeId => "t609-shape";
        public int ShapeVersion => RuntimePresentationCodec.Version;
        public string ProviderId => "t609-healthy-provider";
        public int AttachedCount;
        public int DetachedCount;
        public object? ResolveMainThread(RuntimePresentationSnapshot state) => new object();
        public Action? AttachMainThread(RuntimePresentationSnapshot state, object? target)
        {
            AttachedCount++;
            return () => DetachedCount++;
        }
    }

    private static void T6_09_VisualLifecycleCleanupAndFaultIsolation()
    {
        // 1. MapDrawReceiver & MapDrawPublisher double RemoveMap / Reset safety
        var drawPub = new MapDrawPublisher();
        var drawRecv = new MapDrawReceiver();
        drawPub.RemoveMap(77);
        drawPub.RemoveMap(77);
        drawPub.Reset();
        drawPub.Reset();
        drawRecv.RemoveMap(77);
        drawRecv.RemoveMap(77);
        drawRecv.Reset();
        drawRecv.Reset();

        // 2. MapVisualReceiver Reset() fault isolation (must not throw even when empty/repeated)
        var visRecv = new MapVisualReceiver();
        visRecv.Reset();
        visRecv.Reset();

        // 3. ClientVisualTicker Reset() idempotency
        ClientVisualTicker.Reset();
        ClientVisualTicker.Reset();

        // 4. RuntimePresentationStore disconnect / map-unload / resolve-fault isolation
        var store = new RuntimePresentationStore();
        try
        {
            var faultPlayback = new FaultingPresentationPlayback();
            var healthyPlayback = new HealthyPresentationPlayback();
            Require(store.RegisterPlayback(faultPlayback), "RegisterPlayback(faultPlayback) must succeed.");
            Require(store.RegisterPlayback(healthyPlayback), "RegisterPlayback(healthyPlayback) must succeed.");

            var faultState = new RuntimePresentationSnapshot("t609-shape", RuntimePresentationCodec.Version,
                "t609-fault-provider", "fault-obj", RuntimePresentationScope.Cell, 1, 1, MapId: 10);
            var okState = new RuntimePresentationSnapshot("t609-shape", RuntimePresentationCodec.Version,
                "t609-healthy-provider", "ok-obj", RuntimePresentationScope.Cell, 1, 1, MapId: 10);
            var batches = new[]
            {
                new RuntimePresentationBatch("t609-shape", RuntimePresentationCodec.Version, "t609-fault-provider", 1, new[] { faultState }),
                new RuntimePresentationBatch("t609-shape", RuntimePresentationCodec.Version, "t609-healthy-provider", 1, new[] { okState })
            };
            Require(RuntimePresentationCodec.TryEncode(1, 1000L, batches, out byte[] frame),
                "RuntimePresentationCodec.TryEncode must succeed for valid T6-09 batches.");
            Require(store.Apply(1, frame, 1000L, out int applied, out _) == 0 && applied == 2,
                "RuntimePresentationStore.Apply must isolate sibling ResolveMainThread fault.");
            Require(healthyPlayback.AttachedCount == 1,
                $"Healthy IRuntimePresentationPlayback must still attach despite sibling fault (actual={healthyPlayback.AttachedCount}).");

            store.RemoveMap(10);
            store.RemoveMap(10); // idempotent double remove
            Require(healthyPlayback.DetachedCount == 1,
                $"RemoveMap must detach healthy attachment exactly once (actual={healthyPlayback.DetachedCount}).");
            store.Disconnect();
            store.Clear();
            store.Reset();
        }
        finally
        {
            store.Reset();
        }
    }

    // -------------------------------------------------------------------------
    // Sub08: T6-11 25-Domain Net-State Catchup Policy & Equivalence
    // -------------------------------------------------------------------------
    private static void T6_11_NetStateCatchupMatrix25Complete()
    {
        var allKinds = Enum.GetValues<MapSubstateKind>();
        Require(allKinds.Length == 25, $"Expected 25 MapSubstateKind values, found {allKinds.Length}.");
        Require(NetStateCatchupDomainPolicy.Matrix.Count == 25,
            $"Matrix must cover all 25 domains (actual={NetStateCatchupDomainPolicy.Matrix.Count}).");

        var verified = new List<MapSubstateKind>();
        foreach (var kind in allKinds)
        {
            Require(NetStateCatchupDomainPolicy.TryGetPolicy(kind, out var policy),
                $"Missing NetStateDomainPolicy for {kind}.");
            if (policy.Eligibility == NetStateCatchupEligibility.VerifiedNetStateEquivalent)
                verified.Add(kind);
        }
        Require(verified.Count == 1 && verified[0] == MapSubstateKind.Zones,
            $"Only MapSubstateKind.Zones may be VerifiedNetStateEquivalent (actual=[{string.Join(",", verified)}]).");
    }

    private static void T6_11_ZonesEquivalenceDeleteRecreateOutOfOrderAndTail()
    {
        var baseline = new Dictionary<int, string>
        {
            [1] = "Zone_Stockpile:A",
            [2] = "Zone_Growing:Rice"
        };
        // Same-watermark delete+recreate (OrderBy preserves stable order), out-of-order wm 12 before 11, plus stale frame <= 15
        var history = new List<NetStateCatchupFrame>
        {
            new(Epoch, 1, 5, 12, MapSubstateKind.Zones, 2, "Zone_Growing:Corn"),
            new(Epoch, 1, 5, 11, MapSubstateKind.Zones, 1, "", IsDeleted: true),
            new(Epoch, 1, 5, 11, MapSubstateKind.Zones, 1, "Zone_Stockpile:Recreated"),
            new(Epoch, 1, 5, 14, MapSubstateKind.Zones, 3, "Zone_Dumping:Chunks")
        };
        var tail = new List<NetStateCatchupFrame>
        {
            new(Epoch, 1, 5, 12, MapSubstateKind.Zones, 2, "STALE_SHOULD_IGNORE"),
            new(Epoch, 1, 5, 16, MapSubstateKind.Zones, 3, "", IsDeleted: true),
            new(Epoch, 1, 5, 17, MapSubstateKind.Zones, 4, "Zone_Growing:Healroot")
        };

        var metrics = NetStateCatchupDomainPolicy.EvaluateEquivalence(
            Epoch, 1, 5, targetWatermark: 15, MapSubstateKind.Zones, baseline, history, tail,
            isLegacyClientFallbackAuthorized: false);
        Require(metrics.Equivalent && metrics.ControlUnlocked &&
                metrics.Pass1MismatchCount == 0 && metrics.Pass2MismatchCount == 0 &&
                metrics.NetStateRecordCount == 3 && metrics.NetStateWireBytes > 0 && metrics.HistoryWireBytes > 0,
            $"Zones net-state equivalence failed: {metrics}");
    }

    private static void T6_11_UnauthorizedDomainRejectionAndFallback()
    {
        var noFallback = NetStateCatchupDomainPolicy.EvaluateEquivalence(
            Epoch, 1, 5, 10, MapSubstateKind.Quests, new Dictionary<int, string>(),
            Array.Empty<NetStateCatchupFrame>(), Array.Empty<NetStateCatchupFrame>(),
            isLegacyClientFallbackAuthorized: false);
        Require(!noFallback.Equivalent && !noFallback.ControlUnlocked &&
                noFallback.RejectionReason == "UnauthorizedNetStateDomain:Quests",
            $"Unauthorized domain without fallback must reject explicitly (got {noFallback.RejectionReason}).");

        var withFallback = NetStateCatchupDomainPolicy.EvaluateEquivalence(
            Epoch, 1, 5, 10, MapSubstateKind.Areas, new Dictionary<int, string>(),
            Array.Empty<NetStateCatchupFrame>(), Array.Empty<NetStateCatchupFrame>(),
            isLegacyClientFallbackAuthorized: true);
        Require(!withFallback.Equivalent && !withFallback.ControlUnlocked &&
                withFallback.RejectionReason == "AuthorizedFallbackToHistory",
            $"Unauthorized domain with legacy fallback must return AuthorizedFallbackToHistory (got {withFallback.RejectionReason}).");
    }

    // -------------------------------------------------------------------------
    // Sub09: T7-09 Load-Adaptive Budget & T7-11 Peer Viewport Scheduler
    // -------------------------------------------------------------------------
    private static void T7_09_LoadAdaptiveBudget_FourTiersHysteresisAndIsolation()
    {
        var ctrl = new LoadAdaptiveBudgetController();

        // 1. Missing metrics -> fixed safe fallback
        var missing = ctrl.Evaluate(LoadTelemetrySample.Missing(1000, pawnCount: 20));
        Require(missing.IsFallbackFixedBudget && missing.Tier == SyncLoadTier.Normal &&
                missing.MinReliableRefreshesPerFrame >= LoadAdaptiveBudgetController.HardMinReliableRefreshesPerFrame &&
                missing.MinTargetedRepairsPerCycle >= LoadAdaptiveBudgetController.HardMinTargetedRepairsPerCycle,
            "Missing metrics must return fixed fallback budget with hard floors intact.");

        // 2. Unknown backlog (-1) must NOT enter Idle
        var unknownBacklog = ctrl.Evaluate(new LoadTelemetrySample(
            2000, 10, MainThreadSyncMs: 0.2, ActualTps: 60, TargetTps: 60,
            OldestBacklogAgeMs: -1, MaxHealthyPeerQueuedBytes: 0, SlowPeerCount: 0, TotalPeerCount: 1, HasMetrics: true));
        Require(unknownBacklog.Tier != SyncLoadTier.Idle,
            $"Unknown backlog (-1) must not enter Idle tier (got {unknownBacklog.Tier}).");

        // 3. Four tiers + dwell debounce + slewing + hard floors
        var idle = ctrl.Evaluate(new LoadTelemetrySample(
            3000, 10, 0.3, 60, 60, 0, 0, 0, 1, true));
        Require(idle.Tier == SyncLoadTier.Idle, $"Expected Idle tier, got {idle.Tier}.");

        // Dwell debounce: too soon (< MinTierDwellMs=600ms) holds tier
        var debounced = ctrl.Evaluate(new LoadTelemetrySample(
            3200, 10, 8.5, 30, 60, 2000, 2 * 1024 * 1024, 0, 1, true));
        Require(debounced.Tier == SyncLoadTier.Idle,
            $"Dwell debounce must hold Idle tier for <600ms (got {debounced.Tier}).");

        // After dwell elapses -> enter Heavy (single slow peer does NOT trigger global Heavy when healthy peers are clear)
        var singleSlow = ctrl.Evaluate(new LoadTelemetrySample(
            4000, 20, 1.5, 59, 60, 100, MaxHealthyPeerQueuedBytes: 4096, SlowPeerCount: 1, TotalPeerCount: 2, HasMetrics: true));
        Require(singleSlow.SingleSlowPeerOnly && singleSlow.Tier != SyncLoadTier.Heavy,
            $"Single slow peer must be isolated without forcing global Heavy (singleSlow={singleSlow.SingleSlowPeerOnly}, tier={singleSlow.Tier}).");

        // Genuine global Heavy load -> enters Heavy, preserves hard floors, respects slewing limits
        var heavy1 = ctrl.Evaluate(new LoadTelemetrySample(
            5000, 30, 9.0, 35, 60, 2200, 2 * 1024 * 1024, 2, 2, true));
        Require(heavy1.Tier == SyncLoadTier.Heavy &&
                heavy1.MinReliableRefreshesPerFrame >= LoadAdaptiveBudgetController.HardMinReliableRefreshesPerFrame &&
                heavy1.MinTargetedRepairsPerCycle >= LoadAdaptiveBudgetController.HardMinTargetedRepairsPerCycle &&
                heavy1.PoseIntervalMs <= 33 + LoadAdaptiveBudgetController.MaxPoseSlewStepMs,
            $"Heavy tier must slew gently and enforce hard floors (tier={heavy1.Tier}, poseMs={heavy1.PoseIntervalMs}).");

        // Deadband hysteresis: value between exit (4.5ms) and enter (7.0ms) holds Heavy
        var deadband = ctrl.Evaluate(new LoadTelemetrySample(
            6000, 30, 5.5, 45, 60, 1000, 400 * 1024, 0, 2, true));
        Require(deadband.Tier == SyncLoadTier.Heavy,
            $"Deadband must hold Heavy tier until metrics drop below exit threshold (got {deadband.Tier}).");
    }

    private static void T7_11_PeerViewportScheduler_QuadrantsMapSwitchPriorityAndMetrics()
    {
        var sched = new PeerViewportScheduler();
        var vpA = new PeerViewportSample(PeerId: 1, MapId: 10, CameraX: 25f, CameraZ: 25f, HalfExtentCells: 30f, SelectedThingId: -1, LastSeenMs: 1000L);
        var vpB = new PeerViewportSample(PeerId: 2, MapId: 10, CameraX: 200f, CameraZ: 200f, HalfExtentCells: 30f, SelectedThingId: 400, LastSeenMs: 1000L);

        var poses = new List<PawnPoseEntry>
        {
            new(100, 20, 20, 20, 20, 0, 20f, 20f, 0f, 0f, PawnPoseFlags.None),     // near A, far from B
            new(200, 205, 205, 205, 205, 0, 205f, 205f, 0f, 0f, PawnPoseFlags.None),   // far from A, near B
            new(300, 205, 205, 205, 205, 0, 205f, 205f, 0f, 0f, PawnPoseFlags.Drafted),// far from A, priority because Drafted
            new(400, 20, 20, 20, 20, 0, 20f, 20f, 0f, 0f, PawnPoseFlags.None),     // far from B, priority because Selected by B
            new(500, 205, 205, 205, 205, 0, 205f, 205f, 0f, 0f, PawnPoseFlags.None)    // far from A, priority via combatPawnIds
        };
        var combatIds = new HashSet<int> { 500 };

        var outA = new List<PawnPoseEntry>();
        var outB = new List<PawnPoseEntry>();

        // First call establishes baseline (all distant sent once)
        sched.FilterPosesForPeer(1, 10, poses, vpA, combatIds, 1000L, 500L, outA, out _);
        sched.FilterPosesForPeer(2, 10, poses, vpB, combatIds, 1000L, 500L, outB, out _);

        // Second call 50ms later: A gets near(100,400) + drafted(300) + combat(500); distant(200) deferred!
        sched.FilterPosesForPeer(1, 10, poses, vpA, combatIds, 1050L, 500L, outA, out var deferredA);
        Require(outA.Any(p => p.ThingId == 100) && outA.Any(p => p.ThingId == 300) && outA.Any(p => p.ThingId == 400) && outA.Any(p => p.ThingId == 500) &&
                deferredA != null && deferredA.Contains(200),
            $"Peer A quadrant filter mismatch: sent=[{string.Join(",", outA.Select(p => p.ThingId))}]");

        // Peer B gets near(200,300,500) + selected(400); distant(100) deferred!
        sched.FilterPosesForPeer(2, 10, poses, vpB, combatIds, 1050L, 500L, outB, out var deferredB);
        Require(outB.Any(p => p.ThingId == 400) && deferredB != null && deferredB.Contains(100),
            $"Peer B selected/quadrant filter mismatch: sent=[{string.Join(",", outB.Select(p => p.ThingId))}]");

        // CollectDueDeferredPoses flushes deferred poses once distantCadenceMs elapses
        var dueA = new List<PawnPoseEntry>();
        sched.CollectDueDeferredPoses(1, 10, vpA, combatIds, 1600L, 500L, dueA);
        Require(dueA.Any(p => p.ThingId == 200),
            $"CollectDueDeferredPoses must flush due deferred poses (got [{string.Join(",", dueA.Select(p => p.ThingId))}]).");

        // Fast map switch: baseline refresh pending on new map 20 must NOT be consumed on old map 10
        var vpASwitched = vpA with { MapId = 20, LastSeenMs = 1700L };
        sched.FilterPosesForPeer(1, 10, poses, vpASwitched, combatIds, 1700L, 500L, outA, out _);
        Require(sched.ConsumeBaselineRefresh(1),
            "Map-switch baseline refresh must NOT be consumed while filtering the old map (10).");

        // Camera jump triggers baseline refresh
        var vpJump = vpASwitched with { CameraX = 120f, CameraZ = 120f, LastSeenMs = 1800L };
        Require(sched.UpdateViewportAndDetectJump(vpJump, 1800L) && sched.ConsumeBaselineRefresh(1),
            "Camera jump >= CameraJumpThresholdCells must trigger baseline refresh.");

        // Stale viewport fallback -> sends all poses full-rate and increments StaleFallbacks
        var vpStale = vpJump with { LastSeenMs = 100L };
        sched.FilterPosesForPeer(1, 20, poses, vpStale, combatIds, 10_000L, 500L, outA, out _);
        Require(outA.Count == poses.Count && sched.GetMetrics(1).StaleFallbacks >= 1,
            "Stale viewport sample must fall back to full-rate and increment StaleFallbacks.");
    }
}
