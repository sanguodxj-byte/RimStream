using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class Round4RepairAndKeepCompsChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static ThingDef? _focusWallDef;
    private static ThingDef? _heavyBuildingDef;
    private static ThingDef? _pawnDef;
    private static ThingDef? _harPawnDef;
    private static ThingDef? _t605BuildingDef;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Round4 repair/KeepComps check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public sealed class R4KeepRefCompProps : CompProperties
    {
        public R4KeepRefCompProps() => compClass = typeof(R4KeepRefComp);
    }

    /// <summary>
    /// Models both conditional/omitted null Scribe_References (when a mod or patch skips writing null tags)
    /// and standard Scribe_References alongside unpersisted runtime cache pointers.
    /// </summary>
    public sealed class R4KeepRefComp : ThingComp
    {
        public Pawn? LastUser;
        public Thing? SiblingAnchor;
        public string PayloadText = string.Empty;

        [Unsaved(false)]
        public Thing? UnsavedCachedFocusTarget;
        public Thing? UnpersistedScratchPointer;
        public int UnsavedFrameCounter;

        public bool OmitNullLastUserOnSave = true;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref PayloadText, "payloadText", string.Empty);
            Scribe_References.Look(ref SiblingAnchor, "siblingAnchor");
            if (Scribe.mode != LoadSaveMode.Saving || !OmitNullLastUserOnSave || LastUser != null)
            {
                Scribe_References.Look(ref LastUser, "lastUser");
            }
        }
    }

    private static void EnsureDefs()
    {
        if (_focusWallDef != null) return;
        _focusWallDef = GetOrAddDef("R4_FocusWallBuilding", typeof(Building), ThingCategory.Building, new List<CompProperties> { new R4KeepRefCompProps() });
        _heavyBuildingDef = GetOrAddDef("R4_HeavyBatchBuilding", typeof(Building), ThingCategory.Building, new List<CompProperties> { new R4KeepRefCompProps() });
        _pawnDef = GetOrAddDef("R4_SyntheticUserPawn", typeof(Pawn), ThingCategory.Pawn, null);
        _pawnDef.race = new RaceProperties { intelligence = Intelligence.Humanlike };
    }

    private static ThingDef GetOrAddDef(string defName, Type thingClass, ThingCategory category, List<CompProperties>? comps)
    {
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        if (existing != null) return existing;
        var def = new ThingDef
        {
            defName = defName,
            label = defName,
            thingClass = thingClass,
            category = category,
            selectable = true,
            useHitPoints = false,
            comps = comps ?? new List<CompProperties>()
        };
        typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    private static Map CreateMap(int mapId, int size = 200)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo { Size = new IntVec3(size, 1, size) };
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", All)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }

    private static Game CreateSingleMapGame(Map map)
    {
        var game = Bare<Game>();
        game.uniqueIDsManager = new UniqueIDsManager();
        game.signalManager = new SignalManager();
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        game.currentMapIndex = 0;
        typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)0);
        return game;
    }

    private static ThingWithComps SpawnBuilding(Map map, ThingDef def, int thingId, IntVec3 pos, out R4KeepRefComp comp)
    {
        if (Current.Game?.uniqueIDsManager == null)
        {
            var g = Bare<Game>();
            g.uniqueIDsManager = new UniqueIDsManager();
            Current.Game = g;
        }
        var b = (ThingWithComps)ThingMaker.MakeThing(def);
        b.thingIDNumber = thingId;
        b.HitPoints = 100;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
        b.InitializeComps();
        comp = b.GetComp<R4KeepRefComp>()!;
        map.listerThings.Add(b);
        return b;
    }

    private static Pawn SpawnPawn(Map map, int thingId, IntVec3 pos)
    {
        var pawn = Bare<Pawn>();
        pawn.def = _pawnDef!;
        pawn.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, pos);
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, new List<ThingComp>());
        pawn.inventory = new Pawn_InventoryTracker(pawn);
        pawn.equipment = new Pawn_EquipmentTracker(pawn);
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        pawn.health = new Pawn_HealthTracker(pawn);
        map.listerThings.Add(pawn);
        if (typeof(MapPawns).GetField("pawnsSpawned", All)?.GetValue(map.mapPawns) is List<Pawn> list)
            list.Add(pawn);
        return pawn;
    }

    internal static void Run(Action<string, Action> run)
    {
        EnsureDefs();
        run("R407_CachedRepairBatchPlanning_SerializesEachEntityAtMostOnce_AndSendFailurePreservesRetries", VerifyR407SingleSerializationAndSendGuard);
        run("ArchRevNew01_KeepCompsInPlaceRefresh_ClearsOmittedAndExplicitNullPersistedThingRefs_PreservesRuntimeCache", VerifyArchRevNew01KeepCompsOmittedNullRefClear);
        run("T703a_HarAppearanceRefresh_PreservesSkinColor_AndNonHarKeepsNull", VerifyT703aHarAppearanceAndNonHarNullSkin);
        run("T703b_AlienComp_AddonColors_PreservesLegitimateNullSlots", VerifyT703bAddonColorsPreservesNulls);
        run("T703c_CrossBatchDeferredBinding_MultiDepBindsAndDestroysAndEnforcesCaps", VerifyT703cCrossBatchDeferredBindingCapsAndLifecycle);
        run("T605_KeepCompsDefaultsAndAliases", VerifyT605KeepCompsDefaultsAndAliases);
        run("T605_FastDigestDirtyScan", VerifyT605FastDigestDirtyScan);
        run("ArchRevNew02_UnprovableOmittedAndEligibility", VerifyArchRevNew02UnprovableOmittedAndEligibility);
        run("T5QA09_PostExposeScratchAndPostLoadHelperClobber_NullEmptyRefList_AndMarkerCompVisualGate", VerifyT5QA09PostExposeClobberAndVisualScanGate);
        run("R502_SinglePawnHealthLoad_MissingHealthNodePreservesState_AndPartialFailHonesty", VerifyR502SinglePawnHealthLoad);
        run("R503_DualEndFieldForensics_PendingConfirmation_AndFiveCauses", VerifyR503DualEndFieldForensics);
        run("R504_CompScopedRepair_SkipsHediffAndSiblings_DuplicateEscalates_AndTwoComparableReverifies", VerifyR504CompScopedRepairAndDoubleReverify);
        run("R505_R506_ScribeTimingBatchCacheInvalidation_AndIncrementalLordRefresh", VerifyR505AndR506ScribeAndLords);
        run("R601_LordsDefaultZeroOmittedId_MonotonicTickInPlace_TriggerTicksPassed_AndLazySnapshotSeed", VerifyR601LordsDefaultZeroAndMonotonicTicks);
        run("R602_TwoTierCrossRefModWriteBack_NegativeCache_AndIncrementalWorldReferencesBattlesRelations", VerifyR602CrossRefWriteBackAndIncrementalWorldRefs);
        run("R603_OffMainThreadPresentationRecovery_BookSubclassRecolour_AndParentContainerMeshDirty", VerifyR603PresentationRecoveryAndContainerDirty);
        run("R604_CrossEntityCompEscalation_IntrinsicForensicsSymmetry_AndFirstSightingForensics", VerifyR604CrossEntityEscalationAndIntrinsicForensics);
        run("R605_CrossEpochWatermarkReset_AndHeldModCompThrottleWithoutSnapshotReload", VerifyR605CrossEpochWatermarkAndHeldModCompThrottle);
    }

    private static void VerifyR407SingleSerializationAndSendGuard()
    {
        var prevGame = Current.Game;
        try
        {
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();

            int mapId = 4070;
            var hostMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);

            // 1. Shared dependency referenced across Sector boundary by 20 mismatched roots (forcing chunked path > 16 ops).
            var sharedDep = SpawnBuilding(hostMap, _heavyBuildingDef!, 5000, new IntVec3(180, 0, 180), out var depComp);
            depComp.PayloadText = new string('D', 2048);

            var diffs = new List<EntityIntegrityDiff>();
            for (int i = 0; i < 20; i++)
            {
                int id = 5100 + i;
                var root = SpawnBuilding(hostMap, _heavyBuildingDef!, id, new IntVec3(10 + (i % 10), 0, 10 + (i / 10)), out var comp);
                comp.SiblingAnchor = sharedDep;
                comp.PayloadText = new string((char)('A' + (i % 20)), 4096);
                diffs.Add(new EntityIntegrityDiff(id, root.def.defName, IntegrityMismatchFlags.ReferenceDrift | IntegrityMismatchFlags.ComponentValueDrift, root));
            }

            // Sector 0 report while sharedDep sits in distant sector (180,180) so dependency expansion pulls sharedDep once and hits cache 19 times!
            int sector0 = SectorIntegrityReconciler.ComputeSectorIndex(hostMap, new IntVec3(10, 0, 10));
            var report = new SectorDigestReport(9707, 1, mapId, sector0, 100, IsReverify: false, Array.Empty<EntityIntegrityDigest>());

            // A) Send queue rejection (sendToPeer returns false): must serialize each candidate at most once AND consume 0 retry counts!
            byte[]? capturedWire = null;
            bool fallbackTriggered = false;
            bool sentFail = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 2,
                hostMap,
                report,
                diffs,
                hostEpoch: 9707,
                worldRevision: 1,
                currentStateSeq: 100,
                nowMs: 5_000,
                sendToPeer: static (_, _, _) => false,
                triggerFullSnapshotFallback: (_, _) => fallbackTriggered = true);

            Check(!sentFail && !fallbackTriggered && TargetedIntegrityRepairer.Shared.QueueRejections == 1,
                "Queue rejection must return false without triggering snapshot fallback");
            Check(TargetedIntegrityRepairer.Shared.LastPlanSerializationCount <= 21,
                $"Each entity in a 20-root + shared-dep plan must be serialized at most once (serializations={TargetedIntegrityRepairer.Shared.LastPlanSerializationCount})");

            // B) Retry immediately after send failure: must NOT be blocked by sector cooldown or retry exhaustion!
            bool sentOk = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 2,
                hostMap,
                report,
                diffs,
                hostEpoch: 9707,
                worldRevision: 1,
                currentStateSeq: 101,
                nowMs: 5_010,
                sendToPeer: (_, _, wire) => { capturedWire = wire; return true; },
                triggerFullSnapshotFallback: (_, _) => fallbackTriggered = true);

            Check(sentOk && capturedWire != null && !fallbackTriggered,
                "Subsequent send after transport queue rejection must succeed cleanly");
            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(capturedWire!, out var decodedBatch) && decodedBatch != null,
                "Encoded repair batch must decode cleanly");
            Check(decodedBatch!.Operations.Count <= TargetedIntegrityRepairer.MaxRootObjectsPerBatch &&
                  decodedBatch.Operations[0].ThingId == 5000,
                "Shared cross-sector dependency (5000) must be scheduled strictly before its referencers");

            // B2) <= 16 roots whose total payload exceeds 192 KiB: Fast Path serializes each once, overflows into Chunked Path,
            // and Chunked Path reuses the per-plan serialization cache with ZERO duplicate serializations!
            var mediumDiffs = new List<EntityIntegrityDiff>();
            for (int i = 0; i < 10; i++)
            {
                int id = 5300 + i;
                var medRoot = SpawnBuilding(hostMap, _heavyBuildingDef!, id, new IntVec3(30 + i, 0, 30), out var medComp);
                medComp.SiblingAnchor = sharedDep;
                medComp.PayloadText = new string((char)('M' + i), 28 * 1024); // 10 * 28 KiB > 192 KiB, count=10 <= 16
                mediumDiffs.Add(new EntityIntegrityDiff(id, medRoot.def.defName, IntegrityMismatchFlags.ReferenceDrift | IntegrityMismatchFlags.ComponentValueDrift, medRoot));
            }
            int medSector = SectorIntegrityReconciler.ComputeSectorIndex(hostMap, new IntVec3(30, 0, 30));
            var medReport = new SectorDigestReport(9707, 1, mapId, medSector, 102, IsReverify: false, Array.Empty<EntityIntegrityDigest>());
            bool medSent = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 2,
                hostMap,
                medReport,
                mediumDiffs,
                hostEpoch: 9707,
                worldRevision: 1,
                currentStateSeq: 102,
                nowMs: 12_000,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (_, _) => fallbackTriggered = true);
            Check(medSent && !fallbackTriggered &&
                  TargetedIntegrityRepairer.Shared.LastPlanSerializationCount == 11 &&
                  TargetedIntegrityRepairer.Shared.LastPlanCacheHits >= 6,
                $"Fast-path -> chunked-path fallback must serialize 11 unique objects once and hit cache in chunked pass (serializations={TargetedIntegrityRepairer.Shared.LastPlanSerializationCount}, cacheHits={TargetedIntegrityRepairer.Shared.LastPlanCacheHits})");

            // C) Oversized single entity (> 192 KiB and <= 2 MiB) + unfittable second entity: each serialized at most once, oversized root packed alone.
            var bigBuilding = SpawnBuilding(hostMap, _heavyBuildingDef!, 5500, new IntVec3(12, 0, 12), out var bigComp);
            bigComp.PayloadText = new string('X', 260 * 1024); // > 192 KiB, <= 2 MiB
            var extraBuilding = SpawnBuilding(hostMap, _heavyBuildingDef!, 5501, new IntVec3(13, 0, 12), out var extraComp);
            extraComp.PayloadText = new string('Y', 16 * 1024);

            var oversizedDiffs = new List<EntityIntegrityDiff>
            {
                new(5500, bigBuilding.def.defName, IntegrityMismatchFlags.ComponentValueDrift, bigBuilding),
                new(5501, extraBuilding.def.defName, IntegrityMismatchFlags.ComponentValueDrift, extraBuilding)
            };

            byte[]? oversizedWire = null;
            bool oversizedOk = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 2,
                hostMap,
                report with { IsReverify = true },
                oversizedDiffs,
                hostEpoch: 9707,
                worldRevision: 1,
                currentStateSeq: 103,
                nowMs: 20_000,
                sendToPeer: (_, _, wire) => { oversizedWire = wire; return true; },
                triggerFullSnapshotFallback: (_, _) => fallbackTriggered = true);

            Check(oversizedOk && oversizedWire != null && !fallbackTriggered &&
                  TargetedIntegrityRepairer.Shared.LastPlanSerializationCount == 2,
                $"Oversized single-root plan must serialize the 2 candidates once each (actual={TargetedIntegrityRepairer.Shared.LastPlanSerializationCount})");
            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(oversizedWire!, out var bigBatch) &&
                  bigBatch != null && bigBatch.Operations.Count == 1 && bigBatch.Operations[0].ThingId == 5500,
                "Oversized root (>192 KiB) must be isolated in its own single-root batch while deferring 5501 to next pass");

            // D) Non-structural drift retry exhaustion permanently suppresses 17 MB full-snapshot fallback while
            //    resuming targeted RefreshInPlace immediately after NonStructuralRepairCooldownMs (never a 10-minute blackout).
            TargetedIntegrityRepairer.Shared.Reset();
            var tickDiff = new List<EntityIntegrityDiff>
            {
                new(5501, extraBuilding.def.defName, IntegrityMismatchFlags.ComponentValueDrift, extraBuilding)
            };
            int nonStructWireSent = 0;
            bool nonStructFallback = false;
            _ = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, report, tickDiff, hostEpoch: 9707, worldRevision: 1, currentStateSeq: 200, nowMs: 30_000,
                sendToPeer: (_, _, _) => { nonStructWireSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => nonStructFallback = true);
            _ = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, report with { IsReverify = true }, tickDiff, hostEpoch: 9707, worldRevision: 1, currentStateSeq: 201, nowMs: 30_600,
                sendToPeer: (_, _, _) => { nonStructWireSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => nonStructFallback = true);
            // 3rd consecutive check hits MaxRetriesPerEntity (2): suppresses snapshot fallback and enters brief cooldown
            bool throttledOk = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, report with { IsReverify = true }, tickDiff, hostEpoch: 9707, worldRevision: 1, currentStateSeq: 202, nowMs: 31_200,
                sendToPeer: (_, _, _) => { nonStructWireSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => nonStructFallback = true);
            Check(throttledOk && !nonStructFallback && nonStructWireSent == 2,
                $"Non-structural retry exhaustion must suppress full-snapshot fallback and enter brief cooldown (sent={nonStructWireSent}, fallback={nonStructFallback})");
            // Within cooldown (+500 ms < NonStructuralRepairCooldownMs), no wire batch is emitted
            _ = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, report, tickDiff, hostEpoch: 9707, worldRevision: 1, currentStateSeq: 203, nowMs: 31_200 + 500,
                sendToPeer: (_, _, _) => { nonStructWireSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => nonStructFallback = true);
            Check(nonStructWireSent == 2 && !nonStructFallback,
                "Non-structural drift must remain throttled inside NonStructuralRepairCooldownMs");
            // Immediately after NonStructuralRepairCooldownMs (+1,500 ms), targeted in-place repair resumes cleanly!
            bool resumedOk = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 3, hostMap, report, tickDiff, hostEpoch: 9707, worldRevision: 1, currentStateSeq: 204,
                nowMs: 31_200 + TargetedIntegrityRepairer.NonStructuralRepairCooldownMs,
                sendToPeer: (_, _, _) => { nonStructWireSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => nonStructFallback = true);
            Check(resumedOk && nonStructWireSent == 3 && !nonStructFallback,
                $"Non-structural targeted repair must resume after NonStructuralRepairCooldownMs ({TargetedIntegrityRepairer.NonStructuralRepairCooldownMs} ms) instead of 10-minute blackout");

            // E) HandleClientProbeOrDeferred preserves an active waiting AllSectorsIndex deferred probe against single-sector overwrite.
            SectorIntegrityReconciler.Shared.Reset();
            var allProbe = new SectorProbeRequest(HostEpoch: 9707, WorldRevision: 1, MapId: hostMap.uniqueID, SectorIndex: SectorIntegrityReconciler.AllSectorsIndex, RequiredStateSeq: 500, IsReverify: false);
            var singleProbe = new SectorProbeRequest(HostEpoch: 9707, WorldRevision: 1, MapId: hostMap.uniqueID, SectorIndex: 2, RequiredStateSeq: 505, IsReverify: false);
            bool sentEarly = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                allProbe, nowMs: 1_000, clientWorldRevision: 1, clientAppliedStateSeq: 490, isInspectSuppressed: null, sendToHost: static (_, _) => true);
            Check(!sentEarly, "AllSectors probe with RequiredStateSeq=500 must defer when clientAppliedStateSeq=490");
            _ = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                singleProbe, nowMs: 1_250, clientWorldRevision: 1, clientAppliedStateSeq: 495, isInspectSuppressed: null, sendToHost: static (_, _) => true);
            bool sentWhenReady = SectorIntegrityReconciler.Shared.HandleClientProbeOrDeferred(
                incoming: null, nowMs: 1_400, clientWorldRevision: 1, clientAppliedStateSeq: 500, isInspectSuppressed: null, sendToHost: static (_, _) => true);
            Check(sentWhenReady && SectorIntegrityReconciler.Shared.LastCompletedClientProbe?.SectorIndex == SectorIntegrityReconciler.AllSectorsIndex,
                "Waiting AllSectors deferred probe must not be overwritten by an intervening single-sector probe");
        }
        finally
        {
            Current.Game = prevGame;
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyArchRevNew01KeepCompsOmittedNullRefClear()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        var harmony = new Harmony("rimcoop.tests.r4.keepcomps");
        var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))!;
        harmony.Patch(
            initCompsMethod,
            prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
        try
        {
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;

            int mapId = 4090;
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            // Host setup: Wall 2427 has LastUser == null (omitted in XML!) and SiblingAnchor == Anchor 2500.
            Current.Game = CreateSingleMapGame(hostMap);
            var hAnchor = SpawnBuilding(hostMap, _focusWallDef!, 2500, new IntVec3(20, 0, 20), out _);
            _ = SpawnPawn(hostMap, 2204, new IntVec3(21, 0, 20));
            _ = SpawnBuilding(hostMap, _focusWallDef!, 2600, new IntVec3(25, 0, 20), out _);
            var hWall = SpawnBuilding(hostMap, _focusWallDef!, 2427, new IntVec3(22, 0, 20), out var hComp);
            hComp.LastUser = null;
            hComp.SiblingAnchor = hAnchor;
            hComp.OmitNullLastUserOnSave = true;

            Check(ThingScribeSerializer.TrySerializeThing(hWall, out string hostWallXml) &&
                  !hostWallXml.Contains("<lastUser>", StringComparison.Ordinal),
                "Host XML must omit <lastUser> tag when LastUser is null and omitted on save");

            // Client setup: Wall 2427 had LastUser mutated to Pawn 2204 (ARCH-REV-QA-03 comp_ref injection),
            // plus [Unsaved] and unpersisted runtime pointers that KeepComps MUST preserve!
            Current.Game = CreateSingleMapGame(clientMap);
            var cAnchor = SpawnBuilding(clientMap, _focusWallDef!, 2500, new IntVec3(20, 0, 20), out _);
            var cPawn2204 = SpawnPawn(clientMap, 2204, new IntVec3(21, 0, 20));
            var cRuntimeMarker = SpawnBuilding(clientMap, _focusWallDef!, 2600, new IntVec3(25, 0, 20), out _);
            var cWall = SpawnBuilding(clientMap, _focusWallDef!, 2427, new IntVec3(22, 0, 20), out var cCompBefore);

            cCompBefore.LastUser = cPawn2204;
            cCompBefore.SiblingAnchor = null; // also verify sibling non-null reference binds cleanly to cAnchor!
            cCompBefore.UnsavedCachedFocusTarget = cRuntimeMarker;
            cCompBefore.UnpersistedScratchPointer = cRuntimeMarker;
            cCompBefore.UnsavedFrameCounter = 777;

            // Verify reconciler detects ReferenceDrift before repair
            Current.Game = CreateSingleMapGame(hostMap);
            var clientPreDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var preEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(9801, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 10, false, clientPreDigests),
                9801, 1, peerId: 1,
                expectedSectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
                expectedAppliedStateSeq: 10);
            Check(preEval.Status == DigestReportEvaluationStatus.ValidWithDiffs &&
                  preEval.Diffs.Any(d => d.ThingId == 2427 && (d.Flags & IntegrityMismatchFlags.ReferenceDrift) != 0),
                "T2-01 must detect 2427:ReferenceDrift when Client LastUser=2204 vs Host LastUser=null");

            // Apply KeepComps in-place refresh on Client
            Current.Game = CreateSingleMapGame(clientMap);
            Check(ThingScribeSerializer.TryRefreshThingInPlace(cWall, hostWallXml, clientMap),
                "KeepComps TryRefreshThingInPlace must succeed");

            var cCompAfter = cWall.GetComp<R4KeepRefComp>()!;
            Check(ReferenceEquals(cCompBefore, cCompAfter),
                "KeepComps must preserve the exact ThingComp instance in AllComps");
            Check(cCompAfter.LastUser == null,
                "KeepComps in-place refresh MUST clear omitted null persisted Thing reference (LastUser 2204 -> null)");
            Check(ReferenceEquals(cCompAfter.SiblingAnchor, cAnchor),
                "KeepComps in-place refresh must bind non-null SiblingAnchor -> 2500");
            Check(ReferenceEquals(cCompAfter.UnsavedCachedFocusTarget, cRuntimeMarker) &&
                  ReferenceEquals(cCompAfter.UnpersistedScratchPointer, cRuntimeMarker) &&
                  cCompAfter.UnsavedFrameCounter == 777,
                "KeepComps must preserve [Unsaved] and unpersisted runtime cache pointers/counters untouched");

            // Re-verify 0 ReferenceDrift between Host and Client after KeepComps refresh!
            Current.Game = CreateSingleMapGame(hostMap);
            var clientPostDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            var postEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap,
                new SectorDigestReport(9801, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 11, true, clientPostDigests),
                9801, 1, peerId: 1,
                expectedSectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
                expectedAppliedStateSeq: 11);
            Check(postEval.Status == DigestReportEvaluationStatus.ValidMatch && postEval.Diffs.Count == 0,
                "Wall 2427 must converge to 0 ReferenceDrift in 1 KeepComps refresh pass");
        }
        finally
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = prevKeepPatch;
            harmony.Unpatch(initCompsMethod, HarmonyPatchType.Prefix, harmony.Id);
            Current.Game = prevGame;
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    // ==================== Sub02: T7-03 ====================

    private static void EnsureHarPawnDef()
    {
        if (_harPawnDef != null) return;
        var alienProps = new CompProperties { compClass = typeof(AlienRace.AlienPartGenerator.AlienComp) };
        _harPawnDef = GetOrAddDef("R4_HarSyntheticPawn", typeof(Pawn), ThingCategory.Pawn, new List<CompProperties> { alienProps });
        _harPawnDef.race = new RaceProperties { intelligence = Intelligence.Humanlike };
    }

    private static Pawn SpawnStoryPawn(Map map, ThingDef def, int thingId, IntVec3 pos, bool withAlienComp)
    {
        var pawn = Bare<Pawn>();
        pawn.def = def;
        pawn.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, pos);
        var comps = new List<ThingComp>();
        if (withAlienComp)
        {
            var ac = new AlienRace.AlienPartGenerator.AlienComp { parent = pawn };
            comps.Add(ac);
        }
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(pawn, comps);
        pawn.story = new Pawn_StoryTracker(pawn);
        pawn.inventory = new Pawn_InventoryTracker(pawn);
        pawn.equipment = new Pawn_EquipmentTracker(pawn);
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        pawn.health = new Pawn_HealthTracker(pawn);
        map.listerThings.Add(pawn);
        if (typeof(MapPawns).GetField("pawnsSpawned", All)?.GetValue(map.mapPawns) is List<Pawn> list)
            list.Add(pawn);
        return pawn;
    }

    private static void VerifyT703aHarAppearanceAndNonHarNullSkin()
    {
        var prevGame = Current.Game;
        try
        {
            EnsureHarPawnDef();
            var map = CreateMap(7031);
            Current.Game = CreateSingleMapGame(map);

            var skinField = typeof(Pawn_StoryTracker).GetField("skinColorBase", All)!;
            var priorSkin = new UnityEngine.Color(0.85f, 0.72f, 0.61f, 1.0f);

            // 1. HAR pawn with <skinColorBase IsNull="True" /> preserves prior valid skinColorBase without fabricating genes.
            var harPawn = SpawnStoryPawn(map, _harPawnDef!, 70301, new IntVec3(5, 0, 5), withAlienComp: true);
            skinField.SetValue(harPawn.story, priorSkin);
            string nullSkinStoryXml = "<RimCoopThing><thing><story><skinColorBase IsNull=\"True\" /></story></thing></RimCoopThing>";
            bool okHar = ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(harPawn, nullSkinStoryXml, map);
            Check(okHar, "T7-03a: HAR appearance refresh must succeed");
            var harAfter = skinField.GetValue(harPawn.story);
            Check(harAfter is UnityEngine.Color c &&
                  Math.Abs(c.r - priorSkin.r) < 0.001f &&
                  Math.Abs(c.g - priorSkin.g) < 0.001f &&
                  Math.Abs(c.b - priorSkin.b) < 0.001f,
                $"T7-03a: HAR pawn must preserve prior skinColorBase on IsNull story XML (actual={harAfter})");
            Check(harPawn.genes == null, "T7-03a: HAR pawn recovery must not fabricate genes");

            // 2. Non-HAR pawn (#436-R1) keeps skinColorBase == null for lazy recompute.
            var nonHarPawn = SpawnStoryPawn(map, _pawnDef!, 70302, new IntVec3(6, 0, 5), withAlienComp: false);
            skinField.SetValue(nonHarPawn.story, priorSkin);
            bool okNonHar = ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(nonHarPawn, nullSkinStoryXml, map);
            Check(okNonHar, "T7-03a: Non-HAR appearance refresh must succeed");
            Check(skinField.GetValue(nonHarPawn.story) == null,
                "T7-03a (#436-R1): Non-HAR pawn must keep skinColorBase == null when story XML has IsNull");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyT703bAddonColorsPreservesNulls()
    {
        var prevGame = Current.Game;
        try
        {
            EnsureHarPawnDef();
            var map = CreateMap(7032);
            Current.Game = CreateSingleMapGame(map);

            var harPawn = SpawnStoryPawn(map, _harPawnDef!, 70311, new IntVec3(8, 0, 8), withAlienComp: true);
            var alienComp = harPawn.GetComp<AlienRace.AlienPartGenerator.AlienComp>()!;
            alienComp.addonColors.Add(null); // legitimate null slot
            alienComp.addonColors.Add(null); // slot to be hydrated from XML
            alienComp.addonColors.Add(new UnityEngine.Color(0.2f, 0.4f, 0.6f, 1.0f)); // already populated

            string addonXml =
                "<RimCoopThing><thing><addonColors>" +
                "<li IsNull=\"True\" />" +
                "<li>RGBA(0.900, 0.100, 0.300, 1.000)</li>" +
                "<li>RGBA(0.200, 0.400, 0.600, 1.000)</li>" +
                "</addonColors></thing></RimCoopThing>";

            bool ok = ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(harPawn, addonXml, map);
            Check(ok, "T7-03b: HAR addonColors appearance refresh must succeed");
            Check(alienComp.addonColors.Count == 3, "T7-03b: addonColors count must remain 3");
            Check(alienComp.addonColors[0] == null, "T7-03b: Legitimate null addonColors slot must stay null");
            Check(alienComp.addonColors[1].HasValue &&
                  Math.Abs(alienComp.addonColors[1]!.Value.r - 0.9f) < 0.01f &&
                  Math.Abs(alienComp.addonColors[1]!.Value.g - 0.1f) < 0.01f,
                $"T7-03b: Non-null XML slot must hydrate addonColors[1] (actual={alienComp.addonColors[1]})");
            Check(alienComp.addonColors[2].HasValue &&
                  Math.Abs(alienComp.addonColors[2]!.Value.b - 0.6f) < 0.01f,
                "T7-03b: Existing populated addonColors[2] must be preserved");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyT703cCrossBatchDeferredBindingCapsAndLifecycle()
    {
        var prevGame = Current.Game;
        var repairer = TargetedIntegrityRepairer.Shared;
        try
        {
            repairer.Reset();
            var map = CreateMap(7033);
            Current.Game = CreateSingleMapGame(map);
            const long epoch = 7033L;

            // 1. Multi-dep atomic arrival binding on same owner.
            var owner = SpawnBuilding(map, _focusWallDef!, 8000, new IntVec3(10, 0, 10), out var ownerComp);
            var depA = SpawnBuilding(map, _focusWallDef!, 8001, new IntVec3(11, 0, 10), out _);
            var depB = SpawnPawn(map, 8002, new IntVec3(12, 0, 10));
            map.listerThings.Remove(depA);
            map.listerThings.Remove(depB);

            string ownerXml =
                $"<RimCoopThing><thing><def>{_focusWallDef!.defName}</def><id>{_focusWallDef.defName}8000</id>" +
                $"<siblingAnchor>Thing_{_focusWallDef.defName}8001</siblingAnchor>" +
                $"<lastUser>Thing_{_pawnDef!.defName}8002</lastUser></thing></RimCoopThing>";

            var regA = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 8000, "siblingAnchor", 8001, ownerXml, 10, 1_000);
            var regB = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 8000, "lastUser", 8002, ownerXml, 10, 1_000);
            Check(regA == TargetedIntegrityRepairer.DeferredBindOutcome.Waiting &&
                  regB == TargetedIntegrityRepairer.DeferredBindOutcome.Waiting &&
                  repairer.DeferredBindingsWaiting == 2,
                "T7-03c: Both missing deps must register as Waiting");

            // Arriving only depA keeps owner waiting until depB also arrives.
            map.listerThings.Add(depA);
            int boundAfterA = repairer.NotifyTargetThingArrived(epoch, map, 8001, 1_100);
            Check(boundAfterA == 0 && repairer.HasWaitingDeferredBindingsForOwner(epoch, map.uniqueID, 8000),
                "T7-03c: Single dep arrival must not prematurely bind while second dep is missing");

            // Arriving depB binds atomically and clears BOTH waiting entries.
            map.listerThings.Add(depB);
            int boundAfterB = repairer.NotifyTargetThingArrived(epoch, map, 8002, 1_200);
            Check(boundAfterB == 2 && !repairer.HasWaitingDeferredBindingsForOwner(epoch, map.uniqueID, 8000) &&
                  repairer.DeferredBindingsWaiting == 0 &&
                  ReferenceEquals(ownerComp.SiblingAnchor, depA) &&
                  ReferenceEquals(ownerComp.LastUser, depB),
                $"T7-03c: Second dep arrival must bind both refs and clear both entries (bound={boundAfterB}, waiting={repairer.DeferredBindingsWaiting})");

            // 2. Destroy cleanup rejects subsequent re-registration for destroyed target.
            repairer.RegisterDeferredBinding(epoch, map.uniqueID, 8010, "siblingAnchor", 8011, "<x/>", 11, 2_000);
            int clearedOnDestroy = repairer.NotifyTargetThingDestroyed(epoch, map.uniqueID, 8011);
            Check(clearedOnDestroy == 1 && repairer.DeferredBindingsWaiting == 0,
                "T7-03c: NotifyTargetThingDestroyed must purge waiting bindings");
            var afterDestroy = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 8010, "siblingAnchor", 8011, "<x/>", 12, 2_100);
            Check(afterDestroy == TargetedIntegrityRepairer.DeferredBindOutcome.TargetDestroyed,
                "T7-03c: Destroyed target must return TargetDestroyed on registration");

            // 3. 30s TTL expiry.
            repairer.RegisterDeferredBinding(epoch, map.uniqueID, 8020, "siblingAnchor", 8021, "<x/>", 13, 10_000);
            int expired = repairer.PruneExpiredDeferredBindings(10_000 + TargetedIntegrityRepairer.DeferredBindingTtlMs + 1);
            Check(expired == 1 && repairer.DeferredBindingsExpired == 1 && repairer.DeferredBindingsWaiting == 0,
                "T7-03c: Entries older than 30s TTL must expire cleanly");

            // 4. 256-entry cap -> Overflowed.
            repairer.Reset();
            for (int i = 0; i < TargetedIntegrityRepairer.MaxDeferredBindings; i++)
            {
                var r = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 9000 + i, "f", 19000 + i, "a", 1, 50_000);
                Check(r == TargetedIntegrityRepairer.DeferredBindOutcome.Waiting, $"T7-03c: Entry {i} within 256 cap must succeed");
            }
            var overCount = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 9999, "f", 19999, "a", 1, 50_000);
            Check(overCount == TargetedIntegrityRepairer.DeferredBindOutcome.Overflowed &&
                  repairer.DeferredBindingsOverflowed == 1,
                "T7-03c: 257th entry must return Overflowed");

            // 5. 256 KiB byte cap -> Overflowed.
            repairer.Reset();
            string hugePayload = new string('Z', 140 * 1024); // ~280 KiB in UTF-16 chars
            var overBytes = repairer.RegisterDeferredBinding(epoch, map.uniqueID, 9500, "f", 19500, hugePayload, 1, 60_000);
            Check(overBytes == TargetedIntegrityRepairer.DeferredBindOutcome.Overflowed &&
                  repairer.DeferredBindingsOverflowed == 1 &&
                  repairer.DeferredBindingsWaiting == 0,
                "T7-03c: Payload exceeding 256 KiB byte cap must return Overflowed");
        }
        finally
        {
            repairer.Reset();
            Current.Game = prevGame;
        }
    }

    // ==================== Sub03: T6-05 ====================

    public sealed class T605ScribeBindingCompProps : CompProperties
    {
        public T605ScribeBindingCompProps() => compClass = typeof(T605ScribeBindingComp);
    }

    public sealed class T605ScribeBindingComp : ThingComp
    {
        public int NonZeroDefault = -1;
        public bool fixGenderPostSpawn;
        public int DynamicField = 99;
        public string LabelText = "init";
        public float Ratio = 1.25f;
        public List<int> IntItems = new() { 1, 2, 3 };
        public bool UseDynamicLabel;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref NonZeroDefault, "nonZeroDefault", -1);
            Scribe_Values.Look(ref fixGenderPostSpawn, "fixAlienGenderPostSpawn", false);
            string dynLabel = UseDynamicLabel ? ("dyn_" + (parent?.thingIDNumber ?? 0)) : "staticDynField";
            Scribe_Values.Look(ref DynamicField, dynLabel, 0);
            Scribe_Values.Look(ref LabelText, "labelText", string.Empty);
            Scribe_Values.Look(ref Ratio, "ratio", 0f);
            Scribe_Collections.Look(ref IntItems, "intItems", LookMode.Value);
        }
    }

    private static ThingWithComps SpawnT605Building(Map map, int thingId, IntVec3 pos, out T605ScribeBindingComp comp)
    {
        _t605BuildingDef ??= GetOrAddDef("T605_ScribeBindingBuilding", typeof(Building), ThingCategory.Building,
            new List<CompProperties> { new T605ScribeBindingCompProps() });
        var b = (ThingWithComps)ThingMaker.MakeThing(_t605BuildingDef);
        b.thingIDNumber = thingId;
        b.HitPoints = 100;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
        b.InitializeComps();
        comp = b.GetComp<T605ScribeBindingComp>()!;
        map.listerThings.Add(b);
        return b;
    }

    private static void VerifyT605KeepCompsDefaultsAndAliases()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        var harmony = new Harmony("rimcoop.tests.t605.keepcomps");
        var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))!;
        harmony.Patch(
            initCompsMethod,
            prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
        try
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;
            var map = CreateMap(6051);
            Current.Game = CreateSingleMapGame(map);

            // 1. Non-zero default (-1) omitted in XML resets stale 7 -> -1, and alias fixGenderPostSpawn <-> fixAlienGenderPostSpawn binds cleanly.
            var clientBld = SpawnT605Building(map, 60501, new IntVec3(10, 0, 10), out var clientComp);
            clientComp.NonZeroDefault = 7;
            clientComp.fixGenderPostSpawn = false;
            clientComp.DynamicField = 99;
            clientComp.UseDynamicLabel = true;

            string xml =
                "<RimCoopThing><thing><def>T605_ScribeBindingBuilding</def><id>T605_ScribeBindingBuilding60501</id>" +
                "<fixAlienGenderPostSpawn>True</fixAlienGenderPostSpawn></thing></RimCoopThing>";

            bool complete = ThingScribeSerializer.TryRebindUnresolvedCompThingReferences(
                map, clientBld, xml, out string diagnostic, clearOmittedNullPersistedRefs: true);
            Check(clientComp.NonZeroDefault == -1,
                $"T6-05: Omitted non-zero default field must reset to -1 (actual={clientComp.NonZeroDefault})");
            Check(clientComp.DynamicField == 99,
                $"T6-05: Dynamic/ambiguous Scribe label must preserve 99 (actual={clientComp.DynamicField})");
            Check(!complete && diagnostic.Contains("unprovableOmitted=", StringComparison.Ordinal),
                $"T6-05: Dynamic/ambiguous field must return complete=false with unprovableOmitted= (complete={complete}, diag={diagnostic})");
            // Verify alias XML <fixAlienGenderPostSpawn> binds via TryRefreshThingInPlace (full KeepComps Scribe path)
            clientComp.UseDynamicLabel = false;
            clientComp.fixGenderPostSpawn = false;
            bool fullOk = ThingScribeSerializer.TryRefreshThingInPlace(clientBld, xml, map);
            Check(fullOk && clientComp.fixGenderPostSpawn,
                "T6-05: Alias XML <fixAlienGenderPostSpawn> must bind to fixGenderPostSpawn via KeepComps refresh");
        }
        finally
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = prevKeepPatch;
            harmony.Unpatch(initCompsMethod, HarmonyPatchType.Prefix, harmony.Id);
            Current.Game = prevGame;
        }
    }

    private static void VerifyT605FastDigestDirtyScan()
    {
        var prevGame = Current.Game;
        var prevRole = RimCoopSession.Role;
        try
        {
            var map = CreateMap(6052);
            Current.Game = CreateSingleMapGame(map);
            var bld = SpawnT605Building(map, 60511, new IntVec3(12, 0, 12), out var comp);

            var pub = new HostSyncPublisher();
            var scanMethod = typeof(HostSyncPublisher).GetMethod("ScanModThingsForDirtyState", All)!;

            // Baseline: 1 XML serialization
            scanMethod.Invoke(pub, [1000L]);
            int baselineSerializations = pub.DirtyScanXmlSerializations;
            Check(baselineSerializations == 1, $"T6-05: Baseline dirty scan must serialize once (actual={baselineSerializations})");

            // 10 unchanged rescans -> DirtyScanFastDigestSkips >= 10 with 0 extra XML serializations
            for (int i = 1; i <= 10; i++)
                scanMethod.Invoke(pub, [1000L + i * 1000L]);
            Check(pub.DirtyScanFastDigestSkips >= 10 && pub.DirtyScanXmlSerializations == 1,
                $"T6-05: 10 unchanged rescans must hit fast-digest skip with 0 extra XML (skips={pub.DirtyScanFastDigestSkips}, xml={pub.DirtyScanXmlSerializations})");

            // Single-field mutations must produce zero false negatives (digest changes immediately)
            bool DigestChanged(Action mutate, string label)
            {
                Check(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(bld, out ulong before),
                    $"T6-05 ({label}): fast digest before mutation must succeed");
                mutate();
                Check(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(bld, out ulong after),
                    $"T6-05 ({label}): fast digest after mutation must succeed");
                return before != after;
            }

            Check(DigestChanged(() => comp.NonZeroDefault = 42, "scalar int"), "T6-05: scalar int mutation missed by fast digest");
            Check(DigestChanged(() => comp.LabelText = "changed", "string"), "T6-05: string mutation missed by fast digest");
            Check(DigestChanged(() => comp.Ratio = 3.75f, "float"), "T6-05: float mutation missed by fast digest");
            Check(DigestChanged(() => comp.IntItems.Add(99), "readonly List<int>"), "T6-05: readonly List<int> mutation missed by fast digest");
            Check(DigestChanged(() => typeof(Thing).GetField("positionInt", All)!.SetValue(bld, new IntVec3(13, 0, 12)), "Position.x"),
                "T6-05: Position.x mutation missed by fast digest");
        }
        finally
        {
            typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
            Current.Game = prevGame;
        }
    }

    private sealed class ArchRevNew02MarkerOnlyComp : ThingComp
    {
        public override void PostExposeData()
        {
        }
    }

    private static void VerifyArchRevNew02UnprovableOmittedAndEligibility()
    {
        var prevGame = Current.Game;
        bool prevKeepPatch = ThingScribeSerializer.IsKeepCompsPatchInstalled;
        try
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = true;
            var map = CreateMap(6092);
            Current.Game = CreateSingleMapGame(map);

            // Root Cause A: unprovableOmitted > 0 with unresolvedReferenceCount == 0 must return true
            // from TargetedIntegrityRepairer.TryRebindUnresolvedThingReferences while keeping the
            // 5-arg ThingScribeSerializer overload returning false with unprovableOmitted=.
            var bld = SpawnT605Building(map, 60921, new IntVec3(8, 0, 8), out var comp);
            comp.UseDynamicLabel = true;
            comp.DynamicField = 77;
            string omittedXml =
                "<RimCoopThing><thing><def>T605_ScribeBindingBuilding</def><id>T605_ScribeBindingBuilding60921</id></thing></RimCoopThing>";

            bool rawComplete = ThingScribeSerializer.TryRebindUnresolvedCompThingReferences(
                map, bld, omittedXml, out string rawDiag, clearOmittedNullPersistedRefs: true);
            Check(!rawComplete && rawDiag.Contains("unprovableOmitted=", StringComparison.Ordinal),
                $"ARCH-REV-NEW-02: 5-arg overload must stay false with unprovableOmitted= (ok={rawComplete}, diag={rawDiag})");

            bool targetedOk = TargetedIntegrityRepairer.TryRebindUnresolvedThingReferences(map, bld, omittedXml);
            Check(targetedOk && comp.DynamicField == 77,
                $"ARCH-REV-NEW-02: TargetedIntegrityRepairer must return true when unresolvedReferenceCount==0 (ok={targetedOk}, field={comp.DynamicField}, diag={TargetedIntegrityRepairer.LastBindingDiagnostic})");

            // Missing real Thing reference must still yield unresolvedReferenceCount > 0 and return false.
            var refBld = SpawnBuilding(map, _focusWallDef!, 60922, new IntVec3(9, 0, 8), out _);
            string badRefXml =
                "<RimCoopThing><thing><def>R4_FocusWall</def><id>R4_FocusWall60922</id>" +
                "<siblingAnchor>Thing_R4_FocusWall999999</siblingAnchor></thing></RimCoopThing>";
            _ = ThingScribeSerializer.TryRebindUnresolvedCompThingReferences(
                map, refBld, badRefXml, out string badDiag, clearOmittedNullPersistedRefs: true, out int unresolvedRefCount);
            Check(unresolvedRefCount > 0,
                $"ARCH-REV-NEW-02: Unresolved Thing reference must report unresolvedReferenceCount > 0 (count={unresolvedRefCount}, diag={badDiag})");
            Check(!TargetedIntegrityRepairer.TryRebindUnresolvedThingReferences(map, refBld, badRefXml),
                "ARCH-REV-NEW-02: TargetedIntegrityRepairer must return false when a real Thing reference is unresolved");

            // Root Cause B: Plant / Filth / saveCompressible marker-only ThingWithComps excluded; Building eligible.
            Check(SectorIntegrityReconciler.IsEligibleIntegrityEntity(bld),
                "ARCH-REV-NEW-02: Building must remain eligible for SectorIntegrityReconciler");

            var plantThing = SpawnMarkerThing(map, 60923, new IntVec3(10, 0, 8), ThingCategory.Plant, saveCompressible: true);
            Check(!SectorIntegrityReconciler.IsEligibleIntegrityEntity(plantThing),
                "ARCH-REV-NEW-02: Plant with marker comp must be excluded from SectorIntegrityReconciler");

            var filthThing = SpawnMarkerThing(map, 60924, new IntVec3(11, 0, 8), ThingCategory.Filth, saveCompressible: true);
            Check(!SectorIntegrityReconciler.IsEligibleIntegrityEntity(filthThing),
                "ARCH-REV-NEW-02: Filth with marker comp must be excluded from SectorIntegrityReconciler");

            var compressibleMarker = SpawnMarkerThing(map, 60925, new IntVec3(12, 0, 8), ThingCategory.None, saveCompressible: true);
            Check(!SectorIntegrityReconciler.IsEligibleIntegrityEntity(compressibleMarker),
                "ARCH-REV-NEW-02: saveCompressible non-Building ThingWithComps with zero-digest marker comp must be excluded");
        }
        finally
        {
            ThingScribeSerializer.IsKeepCompsPatchInstalled = prevKeepPatch;
            Current.Game = prevGame;
        }
    }

    private static ThingWithComps SpawnMarkerThing(Map map, int thingId, IntVec3 pos, ThingCategory category, bool saveCompressible)
    {
        var def = new ThingDef
        {
            defName = "ARCHREV02_Marker_" + thingId,
            category = category,
            saveCompressible = saveCompressible,
            thingClass = typeof(ThingWithComps),
            size = IntVec2.One,
            selectable = true,
            useHitPoints = true,
        };
        var thing = Bare<ThingWithComps>();
        thing.def = def;
        thing.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(thing, pos);
        var markerComp = new ArchRevNew02MarkerOnlyComp { parent = thing };
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(thing, new List<ThingComp> { markerComp });
        map.listerThings.AllThings.Add(thing);
        return thing;
    }

    private sealed class T5Qa09PostLoadClobberComp : ThingComp
    {
        public bool IsEnabled;
        public bool DerivedDisabled;
        public int CurrentLevel = 1;
        public int SchemaMigrationVersion;
        public bool StatBonusesDirty;
        public bool SaveFormatFlag;
        public List<Pawn>? TrackedSoldiers = new();
        public List<ThingDef>? TrackedDefs = new();

        public override void PostExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                SaveFormatFlag = true;
            Scribe_Values.Look(ref IsEnabled, "isEnabled", false);
            Scribe_Values.Look(ref DerivedDisabled, "disabled", false);
            Scribe_Values.Look(ref CurrentLevel, "currentLevel", 1);
            Scribe_Values.Look(ref SchemaMigrationVersion, "schemaVer", 0);
            Scribe_Collections.Look(ref TrackedSoldiers, "soldiers", LookMode.Reference);
            Scribe_Collections.Look(ref TrackedDefs, "defs", LookMode.Def);
            StatBonusesDirty = true;
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                RefreshDerivedDisabled();
                MigrateSchema();
            }
        }

        private void RefreshDerivedDisabled() => DerivedDisabled = true;

        private void MigrateSchema()
        {
            if (SchemaMigrationVersion < 1)
                SchemaMigrationVersion = 1;
        }
    }

    private sealed class SaveTimeLazyManaSnapshotComp : ThingComp
    {
        public float manaAt = float.MaxValue;
        public int manaTick;
        public int PostLoadClampedTier = 1;
        public List<string> ReadySpells = new();
        public float CurrentMana = 100f;
        public float MaxMana = 100f;

        public override void PostExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (ReadySpells.Count == 0 && CurrentMana >= MaxMana)
                    return;
                manaAt = CurrentMana;
                manaTick = 1234;
            }
            Scribe_Values.Look(ref manaAt, "moMana", float.MaxValue);
            Scribe_Values.Look(ref manaTick, "moManaTick", 0);
            Scribe_Values.Look(ref PostLoadClampedTier, "tier", 1);
            Scribe_Collections.Look(ref ReadySpells, "ready", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && PostLoadClampedTier < 1)
                PostLoadClampedTier = 1;
        }
    }

    private static void VerifyT5QA09PostExposeClobberAndVisualScanGate()
    {
        var prevGame = Current.Game;
        try
        {
            var fields = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(T5Qa09PostLoadClobberComp))
                .Select(static f => f.Name)
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            Check(fields.SequenceEqual(["CurrentLevel", "IsEnabled", "TrackedDefs", "TrackedSoldiers"]),
                $"T5QA09: Expected only authoritative persisted fields [CurrentLevel, IsEnabled, TrackedDefs, TrackedSoldiers], got [{string.Join(", ", fields)}]");

            var map = CreateMap(60950);
            Current.Game = CreateSingleMapGame(map);

            var hostPawn = SpawnPawn(map, 7101, new IntVec3(4, 0, 4));
            var clientPawn = SpawnPawn(map, 7102, new IntVec3(5, 0, 4));
            var hComp = new T5Qa09PostLoadClobberComp
            {
                parent = hostPawn,
                IsEnabled = true,
                CurrentLevel = 3,
                DerivedDisabled = false,
                SchemaMigrationVersion = 0,
                StatBonusesDirty = false,
                SaveFormatFlag = false,
                TrackedSoldiers = new List<Pawn>(),
                TrackedDefs = new List<ThingDef>()
            };
            var cComp = new T5Qa09PostLoadClobberComp
            {
                parent = clientPawn,
                IsEnabled = true,
                CurrentLevel = 3,
                DerivedDisabled = true,
                SchemaMigrationVersion = 1,
                StatBonusesDirty = true,
                SaveFormatFlag = true,
                TrackedSoldiers = null,
                TrackedDefs = null
            };
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(hostPawn)!).Add(hComp);
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(clientPawn)!).Add(cComp);

            var hDigest = SectorIntegrityReconciler.BuildEntityDigest(hostPawn);
            var cDigest = SectorIntegrityReconciler.BuildEntityDigest(clientPawn);
            Check(hDigest.CompValueHash == cDigest.CompValueHash && hDigest.ReferenceHash == cDigest.ReferenceHash,
                $"T5QA09: PostLoadInit-clobbered scalars, scratch Stfld flags, and null-vs-empty lists must produce identical digests (hostVal=0x{hDigest.CompValueHash:X16}, clientVal=0x{cDigest.CompValueHash:X16}, hostRef=0x{hDigest.ReferenceHash:X16}, clientRef=0x{cDigest.ReferenceHash:X16})");

            // Deteriorating item with zero-field marker comp (e.g. RawBerries / Corpse with CompManaWarded)
            // must pass IsCoreVisualScanCandidate while skipping XML mod dirty-scan, and report HitPoints diff.
            var itemA = SpawnMarkerThing(map, 7103, new IntVec3(6, 0, 4), ThingCategory.Item, saveCompressible: true);
            var itemB = SpawnMarkerThing(map, 7104, new IntVec3(6, 0, 4), ThingCategory.Item, saveCompressible: true);
            itemA.HitPoints = 48;
            itemB.HitPoints = 49;
            Check(HostSyncPublisher.IsCoreVisualScanCandidate(itemA),
                "T5QA09: useHitPoints item carrying zero-field marker comp must remain a core visual dirty-scan candidate");
            Check(!HostSyncPublisher.HasStatefulNonCoreModTypeOrComp(itemA) && !HostSyncPublisher.IsDirtyScanCandidate(itemA),
                "T5QA09: item carrying only zero-field marker comp must not clog stateful XML mod dirty-scan");
            Check(SectorIntegrityReconciler.TryDescribeFirstFieldDiff(itemA, itemB, nonCoreOnly: false, out string hpDiff) &&
                  hpDiff.Contains("HitPoints", StringComparison.Ordinal),
                $"T5QA09: TryDescribeFirstFieldDiff must report intrinsic HitPoints drift, got '{hpDiff}'");

            // Save-time lazy snapshot fields (Stfld before Ldflda in PostExposeData, omitted on early-return when Mana >= MaxMana)
            // must be excluded so Host stale manaAt=42.5f at full mana matches Client deserialized float.MaxValue,
            // while PostLoadInit clamping fields (Ldflda first, Stfld after) and ReadySpells remain hashed.
            var manaFields = SectorIntegrityReconciler.GetPersistedDigestFields(typeof(SaveTimeLazyManaSnapshotComp))
                .Select(static f => f.Name)
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            Check(manaFields.SequenceEqual(["PostLoadClampedTier", "ReadySpells"]),
                $"SaveTimeLazyManaSnapshotComp: Expected [PostLoadClampedTier, ReadySpells], got [{string.Join(", ", manaFields)}]");
            var hMage = SpawnPawn(map, 7105, new IntVec3(7, 0, 4));
            var cMage = SpawnPawn(map, 7106, new IntVec3(8, 0, 4));
            var hMana = new SaveTimeLazyManaSnapshotComp { parent = hMage, manaAt = 42.5f, manaTick = 1200, PostLoadClampedTier = 2 };
            var cMana = new SaveTimeLazyManaSnapshotComp { parent = cMage, manaAt = float.MaxValue, manaTick = 0, PostLoadClampedTier = 2 };
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(hMage)!).Add(hMana);
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(cMage)!).Add(cMana);
            Check(SectorIntegrityReconciler.BuildEntityDigest(hMage).CompValueHash == SectorIntegrityReconciler.BuildEntityDigest(cMage).CompValueHash,
                "SaveTimeLazyManaSnapshotComp: Full-mana early-return Host manaAt=42.5f vs Client float.MaxValue must produce identical digest");
            cMana.PostLoadClampedTier = 3;
            Check(SectorIntegrityReconciler.BuildEntityDigest(hMage).CompValueHash != SectorIntegrityReconciler.BuildEntityDigest(cMage).CompValueHash,
                "SaveTimeLazyManaSnapshotComp: Authoritative post-load clamped field mutation must change CompValueHash");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    public sealed class R5CountingCompProps : CompProperties
    {
        public R5CountingCompProps() => compClass = typeof(R5CountingComp);
    }

    public sealed class R5CountingComp : ThingComp
    {
        public int FirstSame = 10;
        public int MiddleSame = 20;
        public int LastField = 30;
        public Thing? LinkedRef;
        public int ExposeLoadCalls;

        public override void PostExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                ExposeLoadCalls++;
            Scribe_Values.Look(ref FirstSame, "firstSame", 0);
            Scribe_Values.Look(ref MiddleSame, "middleSame", 0);
            Scribe_Values.Look(ref LastField, "lastField", 0);
            Scribe_References.Look(ref LinkedRef, "linkedRef");
        }
    }

    private static void VerifyR502SinglePawnHealthLoad()
    {
        var prevGame = Current.Game;
        try
        {
            TargetedIntegrityRepairer.Shared.Reset();
            var map = CreateMap(7502);
            Current.Game = CreateSingleMapGame(map);

            var pawn = SpawnPawn(map, 75021, new IntVec3(10, 0, 10));
            var hsField = typeof(Pawn_HealthTracker).GetField("healthState", All)!;
            hsField.SetValue(pawn.health, PawnHealthState.Down);

            // 1. Single targeted repair with <healthTracker><hediffSet> must parse XML once and load hediffSet ONCE (not twice!).
            string xmlWithHealth =
                "<RimCoopThing><thing><def>R4_SyntheticUserPawn</def><id>R4_SyntheticUserPawn75021</id>" +
                "<healthTracker><healthState>Mobile</healthState><hediffSet><hediffs /></hediffSet></healthTracker></thing></RimCoopThing>";
            var op = new TargetedRepairOp(RepairOpKind.RefreshInPlace, 75021, _pawnDef!.defName, 10, 10, 0, 100, xmlWithHealth);
            var batch = new TargetedRepairBatch(9502, 1, map.uniqueID, 0, 100, [op]);
            long clientSeq = 99;
            bool ok = TargetedIntegrityRepairer.Shared.ApplyRepairBatchOnClient(batch, 9502, 1, ref clientSeq);
            Check(ok && TargetedIntegrityRepairer.LastPawnXmlParseCount == 1 && TargetedIntegrityRepairer.LastPawnHealthLoadCount == 1,
                $"R5-02: Single Pawn repair must parse XML once and load health once (xmlParses={TargetedIntegrityRepairer.LastPawnXmlParseCount}, healthLoads={TargetedIntegrityRepairer.LastPawnHealthLoadCount})");
            Check((PawnHealthState)hsField.GetValue(pawn.health)! == PawnHealthState.Mobile,
                "R5-02: Explicit <healthState>Mobile</healthState> must apply");

            // 2. Missing <healthState> node must NOT overwrite existing PawnHealthState.Down with Mobile!
            hsField.SetValue(pawn.health, PawnHealthState.Down);
            string xmlMissingHealthState =
                "<RimCoopThing><thing><def>R4_SyntheticUserPawn</def><id>R4_SyntheticUserPawn75021</id>" +
                "<healthTracker><hediffSet><hediffs /></hediffSet></healthTracker></thing></RimCoopThing>";
            var resMissingHs = ThingScribeSerializer.TryRefreshPawnAllegianceInPlaceDetailed(pawn, xmlMissingHealthState, map);
            Check(resMissingHs.Succeeded && (PawnHealthState)hsField.GetValue(pawn.health)! == PawnHealthState.Down,
                "R5-02: Missing <healthState> must preserve existing PawnHealthState.Down");

            // 3. Invalid XML / IsNull hediffSet failure must not masquerade as success when malformed
            var badRes = ThingScribeSerializer.TryRefreshPawnAllegianceInPlaceDetailed(pawn, "<RimCoopThing><noThing/></RimCoopThing>", map);
            Check(!badRes.Succeeded && badRes.FailedSteps != ThingScribeSerializer.PawnRefreshStepFlags.None,
                "R5-02: Missing <thing> root must return Succeeded=false with FailedSteps populated");
        }
        finally
        {
            Current.Game = prevGame;
            TargetedIntegrityRepairer.Shared.Reset();
        }
    }

    private static void VerifyR503DualEndFieldForensics()
    {
        var prevGame = Current.Game;
        try
        {
            var map = CreateMap(7503);
            Current.Game = CreateSingleMapGame(map);

            var hostPawn = SpawnPawn(map, 75031, new IntVec3(5, 0, 5));
            var clientPawn = SpawnPawn(map, 75031, new IntVec3(5, 0, 5));
            var hComp = new R5CountingComp { parent = hostPawn, FirstSame = 10, MiddleSame = 20, LastField = 99 };
            var cComp = new R5CountingComp { parent = clientPawn, FirstSame = 10, MiddleSame = 20, LastField = 30 };
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(hostPawn)!).Add(hComp);
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(clientPawn)!).Add(cComp);

            // 1. Single-side evidence must explicitly mark hostSampleField + pendingClientConfirmation (never blaming first field)
            string singleSide = TargetedIntegrityRepairer.DescribeDriftFieldEvidence(hostPawn, null, nonCoreOnly: false, out bool verifiedSingle);
            Check(!verifiedSingle &&
                  singleSide.StartsWith("hostSampleField=", StringComparison.Ordinal) &&
                  singleSide.Contains("pendingClientConfirmation", StringComparison.Ordinal),
                $"R5-03: Single-side evidence must mark hostSampleField + pendingClientConfirmation, got '{singleSide}'");

            // 2. Mismatched WorldRevision or stale AppliedStateSeq -> PendingConfirmation
            var hSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(hostPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            var cStale = SectorIntegrityReconciler.CaptureCompFieldForensics(clientPawn, 100, 2, map.uniqueID, 40, nonCoreOnly: false);
            var staleRes = SectorIntegrityReconciler.CompareCompFieldSnapshots(hSnap, cStale, 100, 2, map.uniqueID, minComparableSeq: 50);
            Check(!staleRes.IsComparable && staleRes.Cause == FieldDriftCause.PendingConfirmation,
                "R5-03: Stale client sequence must be classified as PendingConfirmation");

            // 3. First fields equal, last field differs -> PostLoadOverwrite on exact LastField + wire round-trip
            var cComparable = SectorIntegrityReconciler.CaptureCompFieldForensics(clientPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            byte[] wire = SectorIntegrityReconciler.EncodeForensicsReport(cComparable);
            Check(SectorIntegrityReconciler.TryDecodeForensicsReport(wire, out var cDecoded) && cDecoded != null,
                "R5-03: Forensics report wire round-trip must succeed");
            var diffRes = SectorIntegrityReconciler.CompareCompFieldSnapshots(hSnap, cDecoded, 100, 2, map.uniqueID, minComparableSeq: 50);
            Check(diffRes.IsComparable && diffRes.Cause == FieldDriftCause.PostLoadOverwrite &&
                  diffRes.FieldPath == "R5CountingComp.LastField" && diffRes.HostValue == "99" && diffRes.ClientValue == "30",
                $"R5-03: Expected exact R5CountingComp.LastField 99 vs 30, got {diffRes}");

            // 4. OmittedDefault (Host=0/null, Client=30)
            hComp.LastField = 0;
            var hDefSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(hostPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            var omitRes = SectorIntegrityReconciler.CompareCompFieldSnapshots(hDefSnap, cDecoded, 100, 2, map.uniqueID, minComparableSeq: 50);
            Check(omitRes.Cause == FieldDriftCause.OmittedDefault, $"R5-03: Expected OmittedDefault, got {omitRes.Cause}");

            // 5. MissingComponent & AmbiguousDuplicateIdentity & UnreadyReference
            var emptyPawn = SpawnPawn(map, 75031, new IntVec3(5, 0, 5));
            var cMissingSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(emptyPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            Check(SectorIntegrityReconciler.CompareCompFieldSnapshots(hSnap, cMissingSnap, 100, 2, map.uniqueID, 50).Cause == FieldDriftCause.MissingComponent,
                "R5-03: Missing component on client must report MissingComponent");

            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(hostPawn)!).Add(new R5CountingComp { parent = hostPawn, LastField = 77 });
            ((List<ThingComp>)typeof(ThingWithComps).GetField("comps", All)!.GetValue(clientPawn)!).Add(new R5CountingComp { parent = clientPawn, LastField = 88 });
            var hDup = SectorIntegrityReconciler.CaptureCompFieldForensics(hostPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            var cDup = SectorIntegrityReconciler.CaptureCompFieldForensics(clientPawn, 100, 2, map.uniqueID, 50, nonCoreOnly: false);
            Check(SectorIntegrityReconciler.CompareCompFieldSnapshots(hDup, cDup, 100, 2, map.uniqueID, 50).Cause == FieldDriftCause.AmbiguousDuplicateIdentity,
                "R5-03: Duplicate component identity must report AmbiguousDuplicateIdentity");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyR504CompScopedRepairAndDoubleReverify()
    {
        var prevGame = Current.Game;
        try
        {
            var repairer = new TargetedIntegrityRepairer();
            int mapId = 7504;
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            var multiCompDef = GetOrAddDef(
                "R504_MultiCompBuilding",
                typeof(Building),
                ThingCategory.Building,
                new List<CompProperties> { new R4KeepRefCompProps(), new R5CountingCompProps() });

            Current.Game = CreateSingleMapGame(hostMap);
            var hBld = (ThingWithComps)ThingMaker.MakeThing(multiCompDef);
            hBld.thingIDNumber = 8401;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(hBld, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(hBld, new IntVec3(12, 0, 12));
            hBld.InitializeComps();
            hostMap.listerThings.Add(hBld);
            var hSibling = hBld.GetComp<R4KeepRefComp>()!;
            var hTarget = hBld.GetComp<R5CountingComp>()!;
            hSibling.PayloadText = "sibling_stable";
            hTarget.LastField = 555;

            Current.Game = CreateSingleMapGame(clientMap);
            var cBld = (ThingWithComps)ThingMaker.MakeThing(multiCompDef);
            cBld.thingIDNumber = 8401;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(cBld, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(cBld, new IntVec3(12, 0, 12));
            cBld.InitializeComps();
            clientMap.listerThings.Add(cBld);
            var cSibling = cBld.GetComp<R4KeepRefComp>()!;
            var cTarget = cBld.GetComp<R5CountingComp>()!;
            cSibling.PayloadText = "sibling_stable";
            cSibling.UnsavedFrameCounter = 999;
            cTarget.LastField = 111; // Only R5CountingComp drifted!

            int sector = SectorIntegrityReconciler.ComputeSectorIndex(hostMap, new IntVec3(12, 0, 12));
            Current.Game = CreateSingleMapGame(clientMap);
            var cDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sector);
            var report = new SectorDigestReport(9504, 1, mapId, sector, 20, IsReverify: false, cDigests);

            Current.Game = CreateSingleMapGame(hostMap);
            var eval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(hostMap, report, 9504, 1, peerId: 1);
            byte[]? wire = null;
            bool planned = repairer.HandleEvaluatedDiffsOnHost(
                1, hostMap, report, eval.Diffs, 9504, 1, 21, 5_000,
                (_, _, bytes) => { wire = bytes; return true; },
                (_, reason) => throw new InvalidOperationException(reason),
                clientThingLookup: id => id == 8401 ? cBld : null);

            Check(planned && wire != null && repairer.CompScopedRepairsSent == 1,
                "R5-04: Unique single-component drift must emit RefreshCompInPlace");
            Check(TargetedIntegrityRepairer.TryDecodeRepairBatch(wire!, out var batch) &&
                  batch != null && batch.Operations.Count == 1 && batch.Operations[0].Kind == RepairOpKind.RefreshCompInPlace,
                "R5-04: Wire batch must decode as RepairOpKind.RefreshCompInPlace");

            // Apply on Client: ONLY R5CountingComp reloads (ExposeLoadCalls == 1), sibling R4KeepRefComp instance & scratch untouched!
            Current.Game = CreateSingleMapGame(clientMap);
            long clientSeq = 20;
            Check(repairer.ApplyRepairBatchOnClient(batch!, 9504, 1, ref clientSeq) &&
                  cTarget.LastField == 555 && cTarget.ExposeLoadCalls == 1 &&
                  ReferenceEquals(cBld.GetComp<R4KeepRefComp>(), cSibling) &&
                  cSibling.UnsavedFrameCounter == 999,
                "R5-04: RefreshCompInPlace must update only target component without reloading sibling components");

            // Reverify #1: comparable clean report advances ConsecutiveMatches to 1, NOT settled yet!
            var cleanDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, sector);
            var clean1 = new SectorDigestReport(9504, 1, mapId, sector, 21, IsReverify: true, cleanDigests);
            Current.Game = CreateSingleMapGame(hostMap);
            repairer.HandleEvaluatedDiffsOnHost(1, hostMap, clean1, Array.Empty<EntityIntegrityDiff>(), 9504, 1, 21, 5_600, static (_, _, _) => true, static (_, _) => { });
            Check(repairer.RepairsConverged == 0 && repairer.GetUnresolvedDriftRetryCount(1, mapId, 8401) == 1,
                "R5-04: First comparable clean reverify must NOT prematurely settle component repair");

            // Reverify #2: second consecutive comparable clean report settles recovery once and clears retries!
            var clean2 = new SectorDigestReport(9504, 1, mapId, sector, 22, IsReverify: false, cleanDigests);
            repairer.HandleEvaluatedDiffsOnHost(1, hostMap, clean2, Array.Empty<EntityIntegrityDiff>(), 9504, 1, 22, 6_200, static (_, _, _) => true, static (_, _) => { });
            Check(repairer.RepairsConverged == 1 && repairer.GetUnresolvedDriftRetryCount(1, mapId, 8401) == 0,
                "R5-04: Second consecutive comparable clean check must settle recovery and clear retry count");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyR505AndR506ScribeAndLords()
    {
        var prevGame = Current.Game;
        try
        {
            ThingScribeSerializer.ResetSessionState();
            var map = CreateMap(7505);
            Current.Game = CreateSingleMapGame(map);

            // R5-05: Segmented Scribe timing + batch reference index reuse + exception/reset invalidation
            var anchor = SpawnBuilding(map, _focusWallDef!, 8501, new IntVec3(4, 0, 4), out _);
            var b1 = SpawnBuilding(map, _focusWallDef!, 8502, new IntVec3(5, 0, 4), out var c1);
            var b2 = SpawnBuilding(map, _focusWallDef!, 8503, new IntVec3(6, 0, 4), out var c2);
            c1.SiblingAnchor = anchor;
            c2.SiblingAnchor = anchor;
            string xml2 = string.Empty;
            Check(ThingScribeSerializer.TrySerializeThing(b1, out string xml1) &&
                  ThingScribeSerializer.TrySerializeThing(b2, out xml2),
                "R5-05: Serialize test buildings");

            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();
            ThingScribeSerializer.ResetScribeTimingDiagnostics();

            c1.SiblingAnchor = null;
            c2.SiblingAnchor = null;
            Check(ThingScribeSerializer.TryRefreshThingInPlace(b1, xml1, map) &&
                  ThingScribeSerializer.TryRefreshThingInPlace(b2, xml2, map),
                "R5-05: Consecutive refreshes on same Game+Map must succeed");
            var snap = ThingScribeSerializer.GetScribeTimingSnapshot();
            Check(snap.LoadCalls >= 2 && snap.DirectoryBuildCount == 1 && ThingScribeSerializer.LiveCrossRefCacheHitCount >= 1 &&
                  ReferenceEquals(b1.GetComp<R4KeepRefComp>()?.SiblingAnchor, anchor) &&
                  ReferenceEquals(b2.GetComp<R4KeepRefComp>()?.SiblingAnchor, anchor),
                $"R5-05: Expected 1 directory build and >=1 cache hit across consecutive same-map refreshes (loads={snap.LoadCalls}, builds={snap.DirectoryBuildCount}, hits={ThingScribeSerializer.LiveCrossRefCacheHitCount})");

            // Switching Game reference must immediately invalidate and rebuild directory without cross-save residue
            var mapOther = CreateMap(7506);
            Current.Game = CreateSingleMapGame(mapOther);
            var anchorOther = SpawnBuilding(mapOther, _focusWallDef!, 8501, new IntVec3(4, 0, 4), out _);
            var bOther = SpawnBuilding(mapOther, _focusWallDef!, 8502, new IntVec3(5, 0, 4), out _);
            Check(ThingScribeSerializer.TryRefreshThingInPlace(bOther, xml1, mapOther) &&
                  ReferenceEquals(bOther.GetComp<R4KeepRefComp>()?.SiblingAnchor, anchorOther) &&
                  !ReferenceEquals(bOther.GetComp<R4KeepRefComp>()?.SiblingAnchor, anchor),
                "R5-05: Switching Current.Game must invalidate cached reference index with zero cross-save residue");

            // R5-06: Incremental LordManager refresh by stable loadID preserves unchanged Lord instance + atomic rollback on malformed XML
            Current.Game = CreateSingleMapGame(map);
            var lm = Bare<Verse.AI.Group.LordManager>();
            lm.map = map;
            lm.lords = new List<Verse.AI.Group.Lord>();
            string twoLordsXml1 =
                "<RimCoopSave><lords>" +
                "<li><loadID>11</loadID><numPawnsEverGained>1</numPawnsEverGained><ticksInToil>10</ticksInToil></li>" +
                "<li><loadID>12</loadID><numPawnsEverGained>2</numPawnsEverGained><ticksInToil>20</ticksInToil></li>" +
                "</lords></RimCoopSave>";
            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, twoLordsXml1, map) && lm.lords.Count == 2,
                "R5-06: Initial full LordManager seed must load 2 Lords");
            var lord11Before = lm.lords[0];
            var lord12Before = lm.lords[1];

            // 1) Monotonic ticksInToil-only change (20 -> 45): BOTH Lord instances are preserved in O(1) with ticksInToil updated in place!
            string twoLordsXmlTickOnly =
                "<RimCoopSave><lords>" +
                "<li><loadID>11</loadID><numPawnsEverGained>1</numPawnsEverGained><ticksInToil>10</ticksInToil></li>" +
                "<li><loadID>12</loadID><numPawnsEverGained>2</numPawnsEverGained><ticksInToil>45</ticksInToil></li>" +
                "</lords></RimCoopSave>";
            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, twoLordsXmlTickOnly, map) && lm.lords.Count == 2,
                "R5-06: Monotonic tick-only LordManager refresh must succeed");
            var ltTick = ThingScribeSerializer.LastLordRefreshTiming;
            Check(ltTick.UsedIncrementalPath && ltTick.KeptUnchangedCount == 2 && ltTick.ChangedOrAddedCount == 0 &&
                  ReferenceEquals(lm.lords[0], lord11Before) && ReferenceEquals(lm.lords[1], lord12Before) &&
                  lm.lords[1].ticksInToil == 45,
                $"R5-06: Tick-only update must preserve BOTH Lord instances in O(1) (kept={ltTick.KeptUnchangedCount}, changed={ltTick.ChangedOrAddedCount})");

            // 2) Structural mutation on Lord 12 (numPawnsEverGained 2 -> 3); Lord 11 structure unchanged -> ONLY Lord 12 deserializes!
            string twoLordsXml2 =
                "<RimCoopSave><lords>" +
                "<li><loadID>11</loadID><numPawnsEverGained>1</numPawnsEverGained><ticksInToil>10</ticksInToil></li>" +
                "<li><loadID>12</loadID><numPawnsEverGained>3</numPawnsEverGained><ticksInToil>45</ticksInToil></li>" +
                "</lords></RimCoopSave>";
            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, twoLordsXml2, map) && lm.lords.Count == 2,
                "R5-06: Incremental LordManager structural refresh must succeed");
            var lt = ThingScribeSerializer.LastLordRefreshTiming;
            Check(lt.UsedIncrementalPath && lt.KeptUnchangedCount == 1 && lt.ChangedOrAddedCount == 1 &&
                  ReferenceEquals(lm.lords[0], lord11Before) && !ReferenceEquals(lm.lords[1], lord12Before) &&
                  lm.lords[1].numPawnsEverGained == 3 && lm.lords[1].ticksInToil == 45,
                $"R5-06: Unchanged Lord 11 must preserve exact instance while structurally changed Lord 12 updates (kept={lt.KeptUnchangedCount}, changed={lt.ChangedOrAddedCount})");

            // Zero-change fast path: 0 changed, both instances preserved, and SignalManager has zero duplicate receivers!
            var lord12After = lm.lords[1];
            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, twoLordsXml2, map) &&
                  ThingScribeSerializer.LastLordRefreshTiming.KeptUnchangedCount == 2 &&
                  ThingScribeSerializer.LastLordRefreshTiming.ChangedOrAddedCount == 0 &&
                  ReferenceEquals(lm.lords[0], lord11Before) && ReferenceEquals(lm.lords[1], lord12After) &&
                  Find.SignalManager.receivers.Count(r => ReferenceEquals(r, lord11Before)) == 1 &&
                  Find.SignalManager.receivers.Count(r => ReferenceEquals(r, lord12After)) == 1 &&
                  !Find.SignalManager.receivers.Contains(lord12Before),
                "R5-06: Identical Lord XML must hit zero-rebuild fast path with exact single SignalManager registration");
        }
        finally
        {
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
        }
    }

    public sealed class R6UnitGroupLike : IExposable, ILoadReferenceable
    {
        public int GroupId;
        public string Label = string.Empty;

        public void ExposeData()
        {
            Scribe_Values.Look(ref GroupId, "groupId", 0);
            Scribe_Values.Look(ref Label, "label", string.Empty);
        }

        public string GetUniqueLoadID() => $"UnitGroup_{GroupId}";
    }

    public sealed class R6UnitGroupMapComp : MapComponent
    {
        public List<R6UnitGroupLike> Groups = new();
        public R6UnitGroupMapComp(Map map) : base(map) { }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref Groups, "groups", LookMode.Deep);
        }
    }

    public sealed class R6GroupConsumerExposable : IExposable
    {
        public R6UnitGroupLike? Group;
        public List<R6UnitGroupLike> GroupList = new();

        public void ExposeData()
        {
            Scribe_References.Look(ref Group, "group");
            Scribe_Collections.Look(ref GroupList, "groupList", LookMode.Reference);
        }
    }

    public sealed class R6ExposableBookComp : ThingComp, IExposable
    {
        public void ExposeData() => PostExposeData();
    }

    public sealed class R6GrimoireBookLike : Book
    {
        public int RecolourCalls;
        public Graphic? CustomSpineBuilt;

        public override void Notify_ColorChanged()
        {
            base.Notify_ColorChanged();
            RecolourCalls++;
            CustomSpineBuilt = Bare<Graphic_Single>();
            typeof(Thing).GetField("graphicInt", All)!.SetValue(this, CustomSpineBuilt);
            typeof(Book).GetField("verticalGraphic", All)!.SetValue(this, CustomSpineBuilt);
        }
    }

    public sealed class R6BookcaseHolderBuilding : Building, IThingHolder
    {
        public ThingOwner<Thing> Inner;

        public R6BookcaseHolderBuilding()
        {
            Inner = new ThingOwner<Thing>(this);
        }

        public ThingOwner GetDirectlyHeldThings() => Inner;
        public void GetChildHolders(List<IThingHolder> outChildren) { }
    }

    private static void VerifyR601LordsDefaultZeroAndMonotonicTicks()
    {
        var prevGame = Current.Game;
        try
        {
            ThingScribeSerializer.ResetSessionState();
            var map = CreateMap(7601);
            Current.Game = CreateSingleMapGame(map);
            var lm = Bare<Verse.AI.Group.LordManager>();
            lm.map = map;
            lm.lords = new List<Verse.AI.Group.Lord>();

            // Reject malformed duplicate omitted loadID (two <li>s both defaulting to loadID == 0)
            string dupOmittedXml = "<RimCoopSave><lords><li><ticksInToil>1</ticksInToil></li><li><ticksInToil>2</ticksInToil></li></lords></RimCoopSave>";
            Check(!ThingScribeSerializer.TryParseIncomingLordsByLoadId(dupOmittedXml, out _),
                "R6-01: Duplicate omitted <loadID> (two loadID=0 entries) must be rejected cleanly");

            // Build authoritative Host LordManager with loadID == 0 (which real Scribe omits!), loadID == 1, and loadID == 54
            var hostLm = Bare<Verse.AI.Group.LordManager>();
            hostLm.map = map;
            hostLm.lords = new List<Verse.AI.Group.Lord>();
            hostLm.stencilDrawers = new List<StencilDrawerForCells>();
            static Verse.AI.Group.Lord MakeRealLord(Verse.AI.Group.LordManager mgr, int id, int pawnsGained, int ticks, out Verse.AI.Group.Trigger_TicksPassed trigOut)
            {
                var l = new Verse.AI.Group.Lord
                {
                    lordManager = mgr,
                    loadID = id,
                    numPawnsEverGained = pawnsGained,
                    ticksInToil = ticks
                };
                var g = new Verse.AI.Group.StateGraph();
                var toil = new Verse.AI.Group.LordToil_DefendPoint();
                g.AddToil(toil);
                trigOut = new Verse.AI.Group.Trigger_TicksPassed(5000)
                {
                    data = new Verse.AI.Group.TriggerData_TicksPassed { ticksPassed = 1200 }
                };
                var tr = new Verse.AI.Group.Transition(toil, toil);
                tr.AddTrigger(trigOut);
                g.AddTransition(tr);
                typeof(Verse.AI.Group.Lord).GetField("graph", All)!.SetValue(l, g);
                typeof(Verse.AI.Group.Lord).GetField("curLordToil", All)!.SetValue(l, toil);
                return l;
            }

            var hostL0 = MakeRealLord(hostLm, 0, 4, 3506308, out var hostTrig0);
            var hostL1 = MakeRealLord(hostLm, 1, 4, 3506308, out _);
            var hostL54 = MakeRealLord(hostLm, 54, 5, 741726, out _);
            hostLm.lords.Add(hostL0);
            hostLm.lords.Add(hostL1);
            hostLm.lords.Add(hostL54);

            Check(ThingScribeSerializer.TrySerializeExposable(hostLm, out string initialXml) &&
                  !initialXml.Contains("<loadID>0</loadID>", StringComparison.Ordinal),
                "R6-01: Real Scribe serialization of Lord with loadID == 0 omits <loadID> tag");

            // Pre-populate Client LordManager identically (as after loading a full snapshot) with empty _lordXmlFingerprints
            var clientL0 = MakeRealLord(lm, 0, 4, 3506308, out var clientTrig0);
            var clientL1 = MakeRealLord(lm, 1, 4, 3506308, out _);
            var clientL54 = MakeRealLord(lm, 54, 5, 741726, out _);
            lm.lords.Add(clientL0);
            lm.lords.Add(clientL1);
            lm.lords.Add(clientL54);
            lm.stencilDrawers = new List<StencilDrawerForCells>();
            ThingScribeSerializer.ResetLordRefreshState();

            // Advance monotonic tick counters on Host (+250 ticks on all 3 Lords + TriggerData_TicksPassed on loadID=0)
            hostL0.ticksInToil = 3506558;
            hostL0.lastPawnHarmTick = 12345;
            ((Verse.AI.Group.TriggerData_TicksPassed)hostTrig0.data).ticksPassed = 1450;
            hostL1.ticksInToil = 3506558;
            hostL54.ticksInToil = 741976;
            Check(ThingScribeSerializer.TrySerializeExposable(hostLm, out string nextTickXml),
                "R6-01: Serialize next-tick Host LordManager");

            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, nextTickXml, map),
                "R6-01: First post-snapshot Lords packet with omitted loadID=0 and no stencilDrawers baseline must succeed via full fallback seeding");
            var snap1 = ThingScribeSerializer.LastLordRefreshTiming;
            Check(!snap1.UsedIncrementalPath && snap1.UsedFullFallback &&
                  lm.lords.Count == 3 &&
                  lm.lords[0].loadID == 0 && lm.lords[1].loadID == 1 && lm.lords[2].loadID == 54 &&
                  lm.lords[0].ticksInToil == 3506558 && lm.lords[0].lastPawnHarmTick == 12345 &&
                  lm.lords[2].ticksInToil == 741976,
                $"R6-01: Expected first packet without stencilDrawers baseline to seed via full fallback while preserving loadID=0 (inc={snap1.UsedIncrementalPath}, full={snap1.UsedFullFallback}, count={lm.lords.Count})");

            var seededL0 = lm.lords[0];
            var seededL1 = lm.lords[1];
            var seededL54 = lm.lords[2];
            // Re-attach the synthetic StateGraph on the freshly deserialized Lords (Lord.lordJob is null in this unit test)
            // so the second packet exercises TriggerData_TicksPassed in-place update on the live graphs.
            static Verse.AI.Group.TriggerData_TicksPassed AttachSyntheticGraph(Verse.AI.Group.Lord targetLord, int initialTicksPassed)
            {
                var sg = new Verse.AI.Group.StateGraph();
                var st = new Verse.AI.Group.LordToil_DefendPoint();
                sg.AddToil(st);
                var td = new Verse.AI.Group.TriggerData_TicksPassed { ticksPassed = initialTicksPassed };
                var trig = new Verse.AI.Group.Trigger_TicksPassed(5000) { data = td };
                var tr = new Verse.AI.Group.Transition(st, st);
                tr.AddTrigger(trig);
                sg.AddTransition(tr);
                typeof(Verse.AI.Group.Lord).GetField("graph", All)!.SetValue(targetLord, sg);
                typeof(Verse.AI.Group.Lord).GetField("curLordToil", All)!.SetValue(targetLord, st);
                return td;
            }
            var seededTrigData0 = AttachSyntheticGraph(seededL0, 1450);
            _ = AttachSyntheticGraph(seededL1, 1200);
            _ = AttachSyntheticGraph(seededL54, 1200);

            // Advance monotonic tick counters a second time with unchanged stencilDrawers
            hostL0.ticksInToil = 3506808;
            hostL0.lastPawnHarmTick = 12595;
            ((Verse.AI.Group.TriggerData_TicksPassed)hostTrig0.data).ticksPassed = 1700;
            hostL1.ticksInToil = 3506808;
            hostL54.ticksInToil = 742226;
            Check(ThingScribeSerializer.TrySerializeExposable(hostLm, out string secondTickXml),
                "R6-01: Serialize second-tick Host LordManager");

            Check(ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, secondTickXml, map),
                "R6-01: Second Lords packet with unchanged stencilDrawers and monotonic tick advance must succeed");
            var snap2 = ThingScribeSerializer.LastLordRefreshTiming;
            Check(snap2.UsedIncrementalPath && !snap2.UsedFullFallback &&
                  snap2.KeptUnchangedCount == 3 && snap2.ChangedOrAddedCount == 0 && snap2.RemovedCount == 0 &&
                  ReferenceEquals(lm.lords[0], seededL0) && ReferenceEquals(lm.lords[1], seededL1) && ReferenceEquals(lm.lords[2], seededL54) &&
                  seededL0.loadID == 0 && seededL1.loadID == 1 && seededL54.loadID == 54 &&
                  seededL0.ticksInToil == 3506808 && seededL0.lastPawnHarmTick == 12595 &&
                  seededTrigData0.ticksPassed == 1700 &&
                  seededL54.ticksInToil == 742226,
                $"R6-01: Expected O(1) incremental preservation of all 3 Lords including loadID=0 & TriggerData_TicksPassed on second packet (inc={snap2.UsedIncrementalPath}, kept={snap2.KeptUnchangedCount}, changed={snap2.ChangedOrAddedCount})");
        }
        finally
        {
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
        }
    }

    private static void VerifyR602CrossRefWriteBackAndIncrementalWorldRefs()
    {
        var prevGame = Current.Game;
        try
        {
            ThingScribeSerializer.ResetSessionState();
            var map = CreateMap(7602);
            var game = CreateSingleMapGame(map);
            Current.Game = game;

            var group2 = new R6UnitGroupLike { GroupId = 2, Label = "HiveAlpha" };
            var groupComp = new R6UnitGroupMapComp(map);
            groupComp.Groups.Add(group2);
            map.components ??= new List<MapComponent>();
            map.components.Add(groupComp);

            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();

            // 1. First load builds Tier-1 once, resolves UnitGroup_2 via Tier-2 ComponentReferences, and writes it back to Tier-1
            var src = new R6GroupConsumerExposable { Group = group2, GroupList = [group2] };
            Check(ThingScribeSerializer.TrySerializeExposable(src, out string groupXml), "R6-02: Serialize R6GroupConsumerExposable");

            var dst1 = new R6GroupConsumerExposable();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(dst1, groupXml, map) &&
                  ReferenceEquals(dst1.Group, group2) && dst1.GroupList.Count == 1 && ReferenceEquals(dst1.GroupList[0], group2) &&
                  ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
                $"R6-02: Initial mod ILoadReferenceable load must resolve UnitGroup_2 with 1 initial cache build (got {ThingScribeSerializer.LiveCrossRefFullRebuildCount})");

            // Advance past 250ms LiveCrossRefCacheTtlMs: because Tier-2 ComponentReferences runs BEFORE Tier-1 rebuild,
            // subsequent loads (even after owner collection replacement!) hit live owner in <0.02ms with ZERO world cache rebuilds!
            Thread.Sleep(275);
            var replacedGroup2 = new R6UnitGroupLike { GroupId = 2, Label = "HiveAlphaRebound" };
            groupComp.Groups = new List<R6UnitGroupLike> { replacedGroup2 };
            var dst2 = new R6GroupConsumerExposable();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(dst2, groupXml, map) &&
                  ReferenceEquals(dst2.Group, replacedGroup2) &&
                  ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
                $"R6-02: Tier-2 pre-rebuild resolution must rebind replaced owner collection AND prevent 250ms world cache rebuild thrashing (rebuilds={ThingScribeSerializer.LiveCrossRefFullRebuildCount})");

            // 2. Negative cache prevents 250ms thrashing on absent IDs, and RegisterLiveCrossRefObject immediately evicts negative entry
            string missingGroupXml = "<RimCoopSave><group>UnitGroup_999</group></RimCoopSave>";
            var miss1 = new R6GroupConsumerExposable();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(miss1, missingGroupXml, map) &&
                  miss1.Group == null &&
                  ThingScribeSerializer.LiveCrossRefFullRebuildCount == 2,
                "R6-02: First miss after TTL rebuilds once and records negative cache entry");
            Thread.Sleep(275);
            var miss2 = new R6GroupConsumerExposable();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(miss2, missingGroupXml, map) &&
                  miss2.Group == null &&
                  ThingScribeSerializer.LiveCrossRefFullRebuildCount == 2,
                $"R6-02: Negative cache must suppress repeated >250ms rebuilds for confirmed-absent loadID (rebuilds={ThingScribeSerializer.LiveCrossRefFullRebuildCount})");

            var lateGroup999 = new R6UnitGroupLike { GroupId = 999, Label = "LateSpawned" };
            groupComp.Groups.Add(lateGroup999);
            ThingScribeSerializer.RegisterLiveCrossRefObject(lateGroup999);
            var hit999 = new R6GroupConsumerExposable();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(hit999, missingGroupXml, map) &&
                  ReferenceEquals(hit999.Group, lateGroup999) &&
                  ThingScribeSerializer.LiveCrossRefFullRebuildCount == 2,
                "R6-02: RegisterLiveCrossRefObject must evict negative cache entry and resolve in O(1) without rebuild");

            // 3. WorldReferenceBatch incremental Battles & RelationshipRecords preserve live object identities without clearing unmodified archive
            var world = Bare<RimWorld.Planet.World>();
            var fm = Bare<FactionManager>();
            typeof(FactionManager).GetField("allFactions", All)!.SetValue(fm, new List<Faction>());
            world.factionManager = fm;
            var wp = Bare<RimWorld.Planet.WorldPawns>();
            typeof(RimWorld.Planet.WorldPawns).GetField("pawnsAlive", All)!.SetValue(wp, new HashSet<Pawn>());
            typeof(RimWorld.Planet.WorldPawns).GetField("pawnsMothballed", All)!.SetValue(wp, new HashSet<Pawn>());
            typeof(RimWorld.Planet.WorldPawns).GetField("pawnsDead", All)!.SetValue(wp, new HashSet<Pawn>());
            typeof(RimWorld.Planet.WorldPawns).GetField("pawnsForcefullyKeptAsWorldPawns", All)!.SetValue(wp, new HashSet<Pawn>());
            world.worldPawns = wp;
            var im = Bare<IdeoManager>();
            typeof(IdeoManager).GetField("ideos", All)!.SetValue(im, new List<Ideo>());
            world.ideoManager = im;
            game.World = world;
            game.battleLog = Bare<BattleLog>();
            var liveBattles = new List<Battle>();
            typeof(BattleLog).GetField("battles", All)!.SetValue(game.battleLog, liveBattles);
            game.relationshipRecords = Bare<RelationshipRecords>();
            var liveRelDict = new Dictionary<int, RelationshipRecord>();
            typeof(RelationshipRecords).GetField("records", All)!.SetValue(game.relationshipRecords, liveRelDict);

            var keptBattle = new Battle();
            typeof(Battle).GetField("loadID", All)!.SetValue(keptBattle, 10);
            typeof(Battle).GetField("creationTimestamp", All)!.SetValue(keptBattle, 1000);
            var mutatedBattle = new Battle();
            typeof(Battle).GetField("loadID", All)!.SetValue(mutatedBattle, 11);
            typeof(Battle).GetField("creationTimestamp", All)!.SetValue(mutatedBattle, 2000);
            var removedBattle = new Battle();
            typeof(Battle).GetField("loadID", All)!.SetValue(removedBattle, 12);
            liveBattles.Add(mutatedBattle);
            liveBattles.Add(keptBattle);
            liveBattles.Add(removedBattle);

            var keptRel = new RelationshipRecord(1, Gender.Female, "Alice");
            var updatedRel = new RelationshipRecord(2, Gender.Male, "Bob");
            var removedRel = new RelationshipRecord(3, Gender.Male, "Old");
            liveRelDict[1] = keptRel;
            liveRelDict[2] = updatedRel;
            liveRelDict[3] = removedRel;

            var deltaSourceBattle = new Battle();
            typeof(Battle).GetField("loadID", All)!.SetValue(deltaSourceBattle, 11);
            typeof(Battle).GetField("creationTimestamp", All)!.SetValue(deltaSourceBattle, 2500);
            typeof(Battle).GetField("battleName", All)!.SetValue(deltaSourceBattle, "SiegeUpdated");
            var addedSourceBattle = new Battle();
            typeof(Battle).GetField("loadID", All)!.SetValue(addedSourceBattle, 13);
            typeof(Battle).GetField("creationTimestamp", All)!.SetValue(addedSourceBattle, 3000);

            var deltaSourceRel = new RelationshipRecord(2, Gender.Male, "Bobby");
            var addedSourceRel = new RelationshipRecord(4, Gender.Female, " Clara");

            var outBatch = new WorldReferenceBatch();
            outBatch.BattlesUpsert.Add(deltaSourceBattle);
            outBatch.BattlesUpsert.Add(addedSourceBattle);
            outBatch.BattlesRemovedIds.Add("Battle_12");
            outBatch.RelationsUpsert.Add(deltaSourceRel);
            outBatch.RelationsUpsert.Add(addedSourceRel);
            outBatch.RelationsRemovedIds.Add(3);

            Check(ThingScribeSerializer.TrySerializeExposable(outBatch, out string batchXml) &&
                  batchXml.Contains("<battlesUpsert>", StringComparison.Ordinal) &&
                  !batchXml.Contains("<battles>", StringComparison.Ordinal) &&
                  batchXml.Contains("<relationsUpsert>", StringComparison.Ordinal) &&
                  !batchXml.Contains("<relations>", StringComparison.Ordinal),
                "R6-02: Incremental WorldReferenceBatch must emit <battlesUpsert>/<relationsUpsert> without full archive tags");

            var inBatch = new WorldReferenceBatch();
            Check(inBatch.Apply(batchXml, new Dictionary<int, Pawn>()), "R6-02: Incremental WorldReferenceBatch.Apply must succeed");
            Check(liveBattles.Count == 3 &&
                  ReferenceEquals(liveBattles.First(b => b.GetUniqueLoadID() == "Battle_10"), keptBattle) &&
                  ReferenceEquals(liveBattles.First(b => b.GetUniqueLoadID() == "Battle_11"), mutatedBattle) &&
                  mutatedBattle.CreationTimestamp == 2500 &&
                  liveBattles.Any(b => b.GetUniqueLoadID() == "Battle_13") &&
                  !liveBattles.Any(b => b.GetUniqueLoadID() == "Battle_12"),
                "R6-02: Incremental Battles delta must preserve live Battle object identities, insert new Battle, and remove evicted Battle");
            Check(liveRelDict.Count == 3 &&
                  ReferenceEquals(liveRelDict[1], keptRel) &&
                  ReferenceEquals(liveRelDict[2], updatedRel) &&
                  updatedRel.Name == "Bobby" &&
                  liveRelDict.ContainsKey(4) &&
                  !liveRelDict.ContainsKey(3),
                "R6-02: Incremental Relations delta must preserve live RelationshipRecord identities in place and apply add/remove");
        }
        finally
        {
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
        }
    }

    private static void VerifyR603PresentationRecoveryAndContainerDirty()
    {
        var prevGame = Current.Game;
        try
        {
            var map = CreateMap(7603);
            var game = CreateSingleMapGame(map);
            Current.Game = game;

            var bookcaseDef = new ThingDef
            {
                defName = "R6_BookcaseDef",
                thingClass = typeof(R6BookcaseHolderBuilding),
                category = ThingCategory.Building,
                drawerType = DrawerType.MapMeshAndRealTime
            };
            var bookDef = new ThingDef
            {
                defName = "R6_GrimoireBookDef",
                thingClass = typeof(R6GrimoireBookLike),
                category = ThingCategory.Item,
                drawerType = DrawerType.MapMeshOnly
            };

            var bookcase = new R6BookcaseHolderBuilding { def = bookcaseDef, thingIDNumber = 76030 };
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(bookcase, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(bookcase, new IntVec3(6, 0, 6));
            map.listerThings.Add(bookcase);

            var book = new R6GrimoireBookLike { def = bookDef, thingIDNumber = 76031 };
            // Poison both Thing.graphicInt and Book.verticalGraphic with BaseContent.BadGraphic (or stale pre-load graphic)
            var staleOrBad = BaseContent.BadGraphic ?? Bare<Graphic_Single>();
            typeof(Thing).GetField("graphicInt", All)!.SetValue(book, staleOrBad);
            typeof(Book).GetField("verticalGraphic", All)!.SetValue(book, staleOrBad);
            book.holdingOwner = bookcase.Inner;
            ((List<Thing>)typeof(ThingOwner<Thing>).GetField("innerList", All)!.GetValue(bookcase.Inner)!).Add(book);

            // Verify QueueGraphicRecovery covers Recolour / GraphicColoredFor / off-main-thread & ThingComp.parent, while rejecting Hediff
            Check(!RimCoop.Mirror.TolerantMirrorScribePatches.QueueGraphicRecovery(game, book, "at Verse.Hediff.ExposeData()"),
                "R6-03: Non-presentation trace must still be rejected");
            Check(RimCoop.Mirror.TolerantMirrorScribePatches.QueueGraphicRecovery(
                    game,
                    book,
                    "at Verse.GraphicData.GraphicColoredFor(Thing t)\n   at ManaOdyssey.Grimoires.GrimoireBook.Recolour()"),
                "R6-03: Off-main-thread Recolour/GraphicColoredFor trace must queue graphic recovery");
            var compOnBook = new R6ExposableBookComp { parent = book };
            Check(RimCoop.Mirror.TolerantMirrorScribePatches.QueueGraphicRecovery(
                    game,
                    compOnBook,
                    "at Verse.MaterialPool.MatFrom()"),
                "R6-03: ThingComp presentation failure must queue parent Thing for recovery");

            Check(RimCoop.Mirror.TolerantMirrorScribePatches.RecoverThingPresentationOnMainThread(book),
                "R6-03: RecoverThingPresentationOnMainThread must succeed for Book inside Building_Bookcase container");
            Check(book.RecolourCalls == 1 &&
                  book.CustomSpineBuilt != null &&
                  !ReferenceEquals(book.CustomSpineBuilt, staleOrBad) &&
                  ReferenceEquals(typeof(Thing).GetField("graphicInt", All)!.GetValue(book), book.CustomSpineBuilt) &&
                  ReferenceEquals(typeof(Book).GetField("verticalGraphic", All)!.GetValue(book), book.CustomSpineBuilt),
                "R6-03: BadGraphic must be cleared across hierarchy fields and Notify_ColorChanged() must rebuild spine & body Graphic");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void VerifyR604CrossEntityEscalationAndIntrinsicForensics()
    {
        var prevGame = Current.Game;
        try
        {
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();
            var map = CreateMap(7604);
            Current.Game = CreateSingleMapGame(map);

            // 1. Pure non-Pawn Thing stack (0 ThingComps, like RawRice/Propolis) intrinsic stackCount/HitPoints drift
            var riceDef = new ThingDef
            {
                defName = "R6_RawRiceDef",
                thingClass = typeof(Thing),
                category = ThingCategory.Item,
                stackLimit = 75,
                useHitPoints = true
            };
            var hostRice = new Thing { def = riceDef, thingIDNumber = 76041, stackCount = 75, HitPoints = 100 };
            var clientRice = new Thing { def = riceDef, thingIDNumber = 76041, stackCount = 42, HitPoints = 100 };
            var hRiceSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(hostRice, 1, 1, map.uniqueID, 10, nonCoreOnly: false);
            var cRiceSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(clientRice, 1, 1, map.uniqueID, 10, nonCoreOnly: false);
            var riceDiff = SectorIntegrityReconciler.CompareCompFieldSnapshots(hRiceSnap, cRiceSnap, 1, 1, map.uniqueID, minComparableSeq: 10);
            Check(riceDiff.IsComparable &&
                  riceDiff.Cause == FieldDriftCause.PostLoadOverwrite &&
                  riceDiff.CompKey == "<entity>" &&
                  riceDiff.FieldPath == "Thing.stackCount" &&
                  riceDiff.HostValue == "75" && riceDiff.ClientValue == "42",
                $"R6-04: Pure Thing stackCount drift must pinpoint <entity> Thing.stackCount instead of PendingConfirmation (got {riceDiff})");

            // 2. CompStyleable local fog-of-war everSeenByPlayer asymmetry must NOT produce false-positive forensics diff
            var hostStyled = SpawnBuilding(map, _focusWallDef!, 76042, new IntVec3(2, 0, 2), out _);
            var clientStyled = SpawnBuilding(map, _focusWallDef!, 76042, new IntVec3(2, 0, 2), out _);
            var hStyle = new CompStyleable { parent = hostStyled, props = new CompProperties_Styleable(), everSeenByPlayer = true };
            var cStyle = new CompStyleable { parent = clientStyled, props = new CompProperties_Styleable(), everSeenByPlayer = false };
            hostStyled.AllComps.Add(hStyle);
            clientStyled.AllComps.Add(cStyle);
            var hStyleSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(hostStyled, 1, 1, map.uniqueID, 10, nonCoreOnly: false);
            var cStyleSnap = SectorIntegrityReconciler.CaptureCompFieldForensics(clientStyled, 1, 1, map.uniqueID, 10, nonCoreOnly: false);
            var styleCmp = SectorIntegrityReconciler.CompareCompFieldSnapshots(hStyleSnap, cStyleSnap, 1, 1, map.uniqueID, minComparableSeq: 10);
            Check(styleCmp.IsComparable && styleCmp.Cause == FieldDriftCause.PendingConfirmation,
                $"R6-04: CompStyleable.everSeenByPlayer fog-of-war difference must be excluded symmetrically from forensics (got {styleCmp})");

            // 3. CompAssignableToPawn (Bed ownership invariant) must escalate out of RefreshCompInPlace to full entity RefreshInPlace,
            // AND uncached first-sighting drift (priorAttempts == 0) must immediately send CompFieldForensicsRequest!
            var assignProps = new CompProperties_AssignableToPawn { maxAssignedPawnsCount = 2, compClass = typeof(CompAssignableToPawn) };
            var bedLikeDef = GetOrAddDef(
                "R604_BedLikeAssignableBuilding",
                typeof(Building),
                ThingCategory.Building,
                new List<CompProperties> { assignProps, new R4KeepRefCompProps() });

            var hostBedLike = (ThingWithComps)ThingMaker.MakeThing(bedLikeDef);
            hostBedLike.thingIDNumber = 76043;
            hostBedLike.HitPoints = 100;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(hostBedLike, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(hostBedLike, new IntVec3(3, 0, 3));
            hostBedLike.InitializeComps();
            map.listerThings.Add(hostBedLike);

            var clientMap = CreateMap(map.uniqueID);
            var clientBedLike = (ThingWithComps)ThingMaker.MakeThing(bedLikeDef);
            clientBedLike.thingIDNumber = 76043;
            clientBedLike.HitPoints = 100;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(clientBedLike, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(clientBedLike, new IntVec3(3, 0, 3));
            clientBedLike.InitializeComps();
            clientMap.listerThings.Add(clientBedLike);

            var hAssign = hostBedLike.GetComp<CompAssignableToPawn>()!;
            var cAssign = clientBedLike.GetComp<CompAssignableToPawn>()!;
            var assignedListField = typeof(CompAssignableToPawn).GetField("assignedPawns", All)!;
            var bedOwnerPawn = SpawnPawn(map, 76049, new IntVec3(4, 0, 3));
            _ = SpawnPawn(clientMap, 76049, new IntVec3(4, 0, 3));
            ((List<Pawn>)assignedListField.GetValue(hAssign)!).Add(bedOwnerPawn);
            ((List<Pawn>)assignedListField.GetValue(cAssign)!).Clear();

            Check(TargetedIntegrityRepairer.HasCrossEntityRepairInvariants(hAssign),
                "R6-04: CompAssignableToPawn must be classified as cross-entity invariant component");

            // Test both ComponentValueDrift (triggers first-sighting forensics + escalation check)
            // and real EvaluateReportDetailed digest flow
            var bedReport = new SectorDigestReport(1, 1, map.uniqueID, 0, 25, IsReverify: false, []);
            var bedDiff = new EntityIntegrityDiff(
                76043,
                bedLikeDef.defName,
                IntegrityMismatchFlags.ComponentValueDrift,
                hostBedLike,
                0xAA,
                0xBB);
            TargetedRepairBatch? sentBatch = null;
            int forensicsSent = 0;
            bool handled = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 1,
                hostMap: map,
                report: bedReport,
                diffs: [bedDiff],
                hostEpoch: 1,
                worldRevision: 1,
                currentStateSeq: 26,
                nowMs: 10_000,
                sendToPeer: (_, pt, payload) =>
                {
                    if (pt == PacketType.StateIntegritySync)
                        TargetedIntegrityRepairer.TryDecodeRepairBatch(payload, out sentBatch);
                    return true;
                },
                triggerFullSnapshotFallback: (_, _) => { },
                clientThingLookup: id => id == 76043 ? clientBedLike : null,
                sendForensicsToPeer: (_, _) => { forensicsSent++; return true; });

            Check(handled && forensicsSent == 1,
                $"R6-04: Uncached first-sighting non-structural drift (priorAttempts == 0) must dispatch CompFieldForensicsRequest immediately (sent={forensicsSent})");
            Check(sentBatch != null && sentBatch.Operations.Count >= 1 &&
                  sentBatch.Operations.All(op => op.Kind != RepairOpKind.RefreshCompInPlace) &&
                  sentBatch.Operations.Any(op => op.ThingId == 76043 && op.Kind == RepairOpKind.RefreshInPlace),
                $"R6-04: CompAssignableToPawn drift must escalate to entity RefreshInPlace instead of isolated RefreshCompInPlace");
        }
        finally
        {
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();
            Current.Game = prevGame;
        }
    }

    private static void VerifyR605CrossEpochWatermarkAndHeldModCompThrottle()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            MirrorSyncRuntime.ClientApplier.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();

            // 1. Simulate epoch E1 reaching high StateSeq = 30172 (WorldRevision = 1),
            // followed by Host restarting room on epoch E2 with WorldRevision = 1 and StateSeq = 5.
            using (var ms1 = new MemoryStream(40))
            using (var w1 = new BinaryWriter(ms1, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                w1.Write((byte)ReplayResumeWireKind.StateSeqWatermark);
                w1.Write(1001L); // epoch E1
                w1.Write(1L);    // worldRevision 1
                w1.Write(0);     // mapId
                w1.Write(1);     // topoGen
                w1.Write(30172L);
                Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    1001L, ms1.ToArray(), _ => true, (_, _) => true, () => { }, _ => { }),
                    "R6-05: E1 watermark 30172 must apply");
            }
            MirrorSyncRuntime.ClientApplier.AdvanceContiguousAppliedFromWatermark(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq);
            TargetedIntegrityRepairer.Shared.RecordClientEntitySequence(0, 751073, 30173L);
            Check(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 30172L &&
                  MirrorSyncRuntime.ClientApplier.LastContiguousAppliedStateSeq == 30172L,
                "R6-05: Precondition E1 sequence must reach 30172");

            // Switching to epoch E2 (with identical WorldRevision = 1 and lower StateSeq = 5) must reset client watermarks & entity seqs!
            using (var ms2 = new MemoryStream(40))
            using (var w2 = new BinaryWriter(ms2, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                w2.Write((byte)ReplayResumeWireKind.StateSeqWatermark);
                w2.Write(2002L); // epoch E2
                w2.Write(1L);    // worldRevision STILL 1!
                w2.Write(0);
                w2.Write(1);
                w2.Write(5L);
                Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    2002L, ms2.ToArray(), _ => true, (_, _) => true, () => { }, _ => { }),
                    "R6-05: E2 watermark 5 must apply");
            }
            MirrorSyncRuntime.ClientApplier.AdvanceContiguousAppliedFromWatermark(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq);
            Check(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 5L &&
                  MirrorSyncRuntime.ClientApplier.LastContiguousAppliedStateSeq == 5L &&
                  TargetedIntegrityRepairer.Shared.GetClientEntitySequence(0, 751073) == 0L,
                $"R6-05: Epoch change (WorldRevision=1 -> 1) must reset ClientLastContiguousStateSeq to 5 (got {ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq}) and clear stale entity sequence (got {TargetedIntegrityRepairer.Shared.GetClientEntitySequence(0, 751073)})");

            // 2. Repeated PawnHoldingDrift (e.g. carried item with continuously ticking mod ThingComp) must repair twice
            // and then throttle on attempt 3 WITHOUT triggering a 16 MB full-world snapshot fallback!
            EnsureDefs();
            var map = CreateMap(9605);
            Current.Game = CreateSingleMapGame(map);
            var pawn = (Pawn)ThingMaker.MakeThing(_pawnDef);
            pawn.thingIDNumber = 751073;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, new IntVec3(5, 0, 5));
            map.listerThings.Add(pawn);

            int fallbacks = 0;
            var holdingDiff = new EntityIntegrityDiff(751073, _pawnDef!.defName, IntegrityMismatchFlags.PawnHoldingDrift, pawn);
            var rep = new SectorDigestReport(2002L, 1L, map.uniqueID, 0, 10L, false, Array.Empty<EntityIntegrityDigest>());
            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(1, map.uniqueID, 751073, RepairRetrySkipReason.ReverifyMismatch);
            TargetedIntegrityRepairer.Shared.RecordEntityRepairOutcome(1, map.uniqueID, 751073, RepairRetrySkipReason.ReverifyMismatch);

            bool ok = TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(
                peerId: 1,
                hostMap: map,
                report: rep with { IsReverify = true },
                diffs: [holdingDiff],
                hostEpoch: 2002L,
                worldRevision: 1L,
                currentStateSeq: 12L,
                nowMs: 20_000L,
                sendToPeer: static (_, _, _) => true,
                triggerFullSnapshotFallback: (_, _) => fallbacks++);

            Check(ok && fallbacks == 0 &&
                  TargetedIntegrityRepairer.Shared.SnapshotFallbacksTriggered == 0 &&
                  TargetedIntegrityRepairer.Shared.IsSuppressedNonStructuralDrift(1, map.uniqueID, 751073, IntegrityMismatchFlags.PawnHoldingDrift, 20_100L, pawn),
                $"R6-05: Repeated PawnHoldingDrift on spawned Pawn must throttle cleanly without triggering full-world snapshot reload (fallbacks={fallbacks})");
        }
        finally
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            MirrorSyncRuntime.ClientApplier.Reset();
            TargetedIntegrityRepairer.Shared.Reset();
            SectorIntegrityReconciler.Shared.Reset();
            Current.Game = prevGame;
        }
    }
}

namespace AlienRace
{
    public static class AlienPartGenerator
    {
        public sealed class AlienComp : ThingComp
        {
            public List<UnityEngine.Color?> addonColors = new();

            public override void PostExposeData()
            {
                Scribe_Collections.Look(ref addonColors, "addonColors", LookMode.Value);
            }
        }
    }
}
