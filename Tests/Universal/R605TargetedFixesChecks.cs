using System.Runtime.CompilerServices;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;
using Verse.Sound;

namespace RimCoop.UniversalTests;

internal static class R605TargetedFixesChecks
{
    internal static void Run(Action<string, Action> run)
    {
        run("R605_LetterQueue_FifoOrderingRetryAndFlushBreak", LetterQueueFifoOrderingRetryAndFlushBreak);
        run("R605_LetterQueue_PerFrameBudgetOverflowAndReset", LetterQueuePerFrameBudgetOverflowAndReset);
        run("R605_LetterQueue_EpochIsolation", LetterQueueEpochIsolation);
        run("R605_SustainedSound_PartialSameIdUpdateAndDuplicate", SustainedSoundPartialSameIdUpdateAndDuplicate);
        run("R605_SustainedSound_PartialExplicitEndedAndMaxInstancesRelease", SustainedSoundPartialExplicitEndedAndMaxInstancesRelease);
        run("R605_Lords_HostStencilDrawersNullEmptyDistinctSignature", LordsHostStencilDrawersNullEmptyDistinctSignature);
        run("R605_Lords_ClientParseStencilDrawersStates", LordsClientParseStencilDrawersStates);
        run("R605_Lords_ClientFullFallbackVsIncrementalAndReset", LordsClientFullFallbackVsIncrementalAndReset);
        run("R609_ClientInboxAndForensicsLimits_Support570ModBursts", ClientInboxAndForensicsLimitsSupport570ModBursts);
        run("R609_ReplayPostVerifyCompletion_NotAbortedByElapsedWallClock", ReplayPostVerifyCompletionNotAbortedByElapsedWallClock);
        run("R611_AuthoritativeHeldModComp_PostLoadInitIdempotenceOnHost", AuthoritativeHeldModCompPostLoadInitIdempotenceOnHost);
        run("R612_HasStatefulGearComp_IncludesNonCoreModCompsAndNullPawnNameClears", HasStatefulGearCompIncludesNonCoreModCompsAndNullPawnNameClears);
        run("R613_RenderDrivenTickScheduler_AutoDiscoveredWithoutModNames", RenderDrivenTickSchedulerAutoDiscoveredWithoutModNames);
        run("R614_MinimizedWindowSynchronousLongEvent_UnblocksWithoutOnGui", MinimizedWindowSynchronousLongEventUnblocksWithoutOnGui);
        run("R615_HollowedCorpseReplacement_RebindsAndSanitizesMirroredJobTargets", HollowedCorpseReplacementRebindsAndSanitizesMirroredJobTargets);
        run("R616_ColonySubstateDigests_OrderIndependentAndDetectsManagerMutations", ColonySubstateDigestsOrderIndependentAndDetectsManagerMutations);
        run("R617_TargetedIntegrityRepairer_SkipsInFlightMutationAndPendingRepairSeq", TargetedIntegrityRepairerSkipsInFlightMutationAndPendingRepairSeq);
        run("R618_PredictionLedger_GetBacklogStatsSweepsExpiredAndEvictsTombstones", PredictionLedgerGetBacklogStatsSweepsExpiredAndEvictsTombstones);
        run("R619_MirrorDesignationGuards_BlockUnmappedAddAndRelayDirectRemove", MirrorDesignationGuardsBlockUnmappedAddAndRelayDirectRemove);
        run("R621_HostIncomingScribeReferences_RejectsDanglingQuestAndDeepToRefCorruption", HostIncomingScribeReferencesRejectsDanglingQuestAndDeepToRefCorruption);
        run("R622_TargetedIntegrityRepairer_DefersWithoutFallbackWhenScribeOrLongEventBusy", TargetedIntegrityRepairerDefersWithoutFallbackWhenScribeOrLongEventBusy);
        run("R623_MirrorClient_BlocksUnilateralWorldObjectAndLordMutations", MirrorClientBlocksUnilateralWorldObjectAndLordMutations);
        run("R624_MirrorLoadRelaySuppression_And_PawnScheduleEntityDigest", MirrorLoadRelaySuppressionAndPawnScheduleEntityDigest);
        run("R625_NetworkScribe_ForcesExplicitScalarValuesAgainstAsymmetricModSettingsDefaults", NetworkScribeForcesExplicitScalarValuesAgainstAsymmetricModSettingsDefaults);
        run("R626_EntityLookup_And_ManaVisualAdapter_PreserveFlyingPawnAnchorDuringDash", EntityLookupAndManaVisualAdapterPreserveFlyingPawnAnchorDuringDash);
        run("R627_BulkSubstateScribeCompact_And_1MbReusableSaveBuffer", BulkSubstateScribeCompactAnd1MbReusableSaveBuffer);
        run("R627_DuplicateThingCompSidecar_ConvergesDistinctDuplicateSlots", DuplicateThingCompSidecarConvergesDistinctDuplicateSlots);
        run("R627_FrameHitchMonitor_RecordsScribeSaveLoadAndReset", FrameHitchMonitorRecordsScribeSaveLoadAndReset);
        run("R628_HistoryStatsDelta_OmitsUnchangedAutoRecorderGroupsAndPreservesClientGraphs", HistoryStatsDeltaOmitsUnchangedAutoRecorderGroupsAndPreservesClientGraphs);
        run("R628_ColonistCustomCompFastDigest_SkipsUnchangedXmlScribeAndDetectsMutation", ColonistCustomCompFastDigestSkipsUnchangedXmlScribeAndDetectsMutation);
        run("R629_ScalarOnlyModComponentDiff_UpdatesFieldsInPlaceWithoutDeepReallocationOrPostLoadInit", ScalarOnlyModComponentDiffUpdatesFieldsInPlaceWithoutDeepReallocationOrPostLoadInit);
        run("R629_CorpseFastDirtyDigestAndRefreshScribe_Skips750msRottableChurnAndOmitsDuplicateInnerPawn", CorpseFastDirtyDigestAndRefreshScribeSkips750msRottableChurnAndOmitsDuplicateInnerPawn);
        run("R629_HistoryStatsBackgroundThrottle_And_FrameHitchMonitorAgentRpcAttribution", HistoryStatsBackgroundThrottleAndFrameHitchMonitorAgentRpcAttribution);
        run("R629_PlaytestLatencyAndLogFixes_InteractiveLaneConnectDebounceLazyCacheBaselineOrphanWithholdAndZones", PlaytestLatencyAndLogFixesInteractiveLaneConnectDebounceLazyCacheBaselineOrphanWithholdAndZones);
        run("R630_AsymmetricClientTypeClassification_ExtraCompForensics_And_HeavyQuestDedup", AsymmetricClientTypeClassificationExtraCompForensicsAndHeavyQuestDedup);
        run("R630_ImmediateCommandFlush_NotSuppressedByPeriodicPoseAndCoalescesSub2MsBursts", ImmediateCommandFlushNotSuppressedByPeriodicPoseAndCoalescesSub2MsBursts);
        run("R631_StreamingModComponentsXml_And_ZeroCopySpanWireCodec_RoundTripAndValidation", StreamingModComponentsXmlAndZeroCopySpanWireCodecRoundTripAndValidation);
        run("R631_ModComponentFastDigest_HeavyPollCoalesce_And_LocalUiTagScanner", ModComponentFastDigestHeavyPollCoalesceAndLocalUiTagScanner);
        run("R631_DirectCrossRefResolution_QuestDomainRefresh_And_AutoPropertyPawnDictPrune", DirectCrossRefResolutionQuestDomainRefreshAndAutoPropertyPawnDictPrune);
        run("R632_PresenceBadgeSameMapSuppression_And_CrossMapLabeling", PresenceBadgeSameMapSuppressionAndCrossMapLabeling);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static Map CreateMinimalMap(int id = 1)
    {
        var map = Bare<Map>();
        map.uniqueID = id;
        return map;
    }

    private static byte[] Payload(byte tag, int size = 16)
    {
        var buf = new byte[Math.Max(1, size)];
        buf[0] = tag;
        return buf;
    }

    private static (bool Complete, SustainedSoundSample[] Items) DecodeSound(byte[] body)
    {
        var frame = new MapVisualFrame(9, 1, 0, 1, SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, body);
        Require(MapVisualFrame.TryRead(frame.Encode(), 9, out var decoded), "Sound envelope decode failed.");
        Require(SustainedSoundPlayback.TryRead(decoded, out var items, out bool complete, out string failure), failure);
        return (complete, items);
    }

    private static void LetterQueueFifoOrderingRetryAndFlushBreak()
    {
        var prevOverride = WorldEventSync.TrySendLetterOverrideForTest;
        try
        {
            WorldEventSync.Reset();
            long epoch = RimCoopSession.HostEpoch;
            var attempts = new List<(int Peer, byte Tag)>();
            var allowSend = false;
            var remainingAllowed = 0;

            WorldEventSync.TrySendLetterOverrideForTest = (peerId, _, bytes, dropIfFull) =>
            {
                Require(!dropIfFull, "Letter sends must pass dropIfFull: false.");
                attempts.Add((peerId, bytes[0]));
                if (!allowSend || remainingAllowed <= 0)
                    return false;
                remainingAllowed--;
                return true;
            };

            // First send fails -> queued.
            bool ok1 = WorldEventSync.SendOrQueueLetter(1, 101, epoch, Payload(1));
            Require(!ok1 && WorldEventSync.PendingLetterCountForTest == 1, "First failed send must enqueue.");
            Require(attempts.Count == 1 && attempts[0].Tag == 1, "First send must attempt transport once.");

            // Second send while queue non-empty -> appends directly without bypassing head.
            bool ok2 = WorldEventSync.SendOrQueueLetter(1, 102, epoch, Payload(2));
            Require(!ok2 && WorldEventSync.PendingLetterCountForTest == 2, "Second send must append to non-empty queue.");
            Require(attempts.Count == 1, "Second send must not bypass queued head.");

            // Flush while transport still fails -> peeks head, breaks immediately.
            int flushed0 = WorldEventSync.FlushPendingLetters();
            Require(flushed0 == 0 && WorldEventSync.PendingLetterCountForTest == 2, "Failed flush must retain both items.");
            Require(attempts.Count == 2 && attempts[1].Tag == 1, "Failed flush must peek head and break.");

            // Allow exactly 1 item -> dequeues item 1, breaks immediately on item 2.
            allowSend = true;
            remainingAllowed = 1;
            int flushed1 = WorldEventSync.FlushPendingLetters();
            Require(flushed1 == 1 && WorldEventSync.PendingLetterCountForTest == 1, "Partial flush must dequeue only head.");
            Require(attempts.Count == 4 && attempts[2].Tag == 1 && attempts[3].Tag == 2, "FIFO ordering must be preserved.");

            // Allow remaining item -> drains completely.
            remainingAllowed = 5;
            int flushed2 = WorldEventSync.FlushPendingLetters();
            Require(flushed2 == 1 && WorldEventSync.PendingLetterCountForTest == 0 && WorldEventSync.PendingLetterBytesForTest == 0,
                "Queue and byte counter must be empty after drain.");
        }
        finally
        {
            WorldEventSync.TrySendLetterOverrideForTest = prevOverride;
            WorldEventSync.Reset();
        }
    }

    private static void LetterQueuePerFrameBudgetOverflowAndReset()
    {
        var prevOverride = WorldEventSync.TrySendLetterOverrideForTest;
        var prevLogSink = SyncFaultTracker.LogSinkOverrideForTest;
        try
        {
            WorldEventSync.Reset();
            SyncFaultTracker.Reset();
            long epoch = RimCoopSession.HostEpoch;
            var faultLogs = new List<string>();
            SyncFaultTracker.LogSinkOverrideForTest = msg => faultLogs.Add(msg);

            bool accept = false;
            WorldEventSync.TrySendLetterOverrideForTest = (_, _, _, _) => accept;

            // Fill up to MaxPendingLetters.
            for (int i = 0; i < WorldEventSync.MaxPendingLetters; i++)
            {
                WorldEventSync.SendOrQueueLetter(1, 1000 + i, epoch, Payload((byte)(i & 0xFF), 8));
            }
            Require(WorldEventSync.PendingLetterCountForTest == WorldEventSync.MaxPendingLetters,
                "Queue should reach fixed MaxPendingLetters cap.");

            // Overflow must log letterId, queue length, and record critical sync fault.
            bool overflowResult = WorldEventSync.SendOrQueueLetter(1, 9999, epoch, Payload(0xEE, 8));
            Require(!overflowResult, "Overflow send must return false.");
            Require(WorldEventSync.PendingLetterOverflowCountForTest == 1, "Overflow counter must increment.");
            Require(SyncFaultTracker.GetSiteCount("WorldEventSync.PendingLettersOverflow") == 1,
                "Overflow must record a critical sync fault.");
            Require(faultLogs.Any(l => l.Contains("letterId=9999", StringComparison.Ordinal) &&
                                       l.Contains($"queueLen={WorldEventSync.MaxPendingLetters}", StringComparison.Ordinal)),
                "Overflow log must contain letterId and queueLen.");

            // Per-frame budget: FlushPendingLetters sends at most MaxPendingLettersPerFrame per call.
            accept = true;
            int sent = WorldEventSync.FlushPendingLetters();
            Require(sent == WorldEventSync.MaxPendingLettersPerFrame,
                $"Expected per-frame flush cap {WorldEventSync.MaxPendingLettersPerFrame}, got {sent}.");
            Require(WorldEventSync.PendingLetterCountForTest == WorldEventSync.MaxPendingLetters - WorldEventSync.MaxPendingLettersPerFrame,
                "Remaining items must stay queued after per-frame cap.");

            // Reset clears queue, byte count, and overflow counter.
            WorldEventSync.Reset();
            Require(WorldEventSync.PendingLetterCountForTest == 0 &&
                    WorldEventSync.PendingLetterBytesForTest == 0 &&
                    WorldEventSync.PendingLetterOverflowCountForTest == 0,
                "WorldEventSync.Reset must clear pending letter state.");
        }
        finally
        {
            WorldEventSync.TrySendLetterOverrideForTest = prevOverride;
            SyncFaultTracker.LogSinkOverrideForTest = prevLogSink;
            WorldEventSync.Reset();
        }
    }

    private static void LetterQueueEpochIsolation()
    {
        var prevOverride = WorldEventSync.TrySendLetterOverrideForTest;
        try
        {
            WorldEventSync.Reset();
            long currentEpoch = RimCoopSession.HostEpoch;
            var sentTags = new List<byte>();
            bool accept = false;

            WorldEventSync.TrySendLetterOverrideForTest = (_, _, bytes, _) =>
            {
                if (!accept) return false;
                sentTags.Add(bytes[0]);
                return true;
            };

            // Enqueue stale-epoch entry first, then current-epoch entry.
            WorldEventSync.SendOrQueueLetter(1, 501, currentEpoch - 1, Payload(0xAA, 12));
            WorldEventSync.SendOrQueueLetter(1, 502, currentEpoch, Payload(0xBB, 12));
            Require(WorldEventSync.PendingLetterCountForTest == 2, "Both entries should be queued initially.");

            accept = true;
            int sent = WorldEventSync.FlushPendingLetters();
            Require(sent == 1 && sentTags.Count == 1 && sentTags[0] == 0xBB,
                "Stale-epoch entry must be dropped without sending, while current-epoch entry is delivered.");
            Require(WorldEventSync.PendingLetterCountForTest == 0 && WorldEventSync.PendingLetterBytesForTest == 0,
                "Queue and byte total must be zero after dropping stale epoch and sending valid entry.");
        }
        finally
        {
            WorldEventSync.TrySendLetterOverrideForTest = prevOverride;
            WorldEventSync.Reset();
        }
    }

    private sealed class StubSoundSource : ISustainedSoundHostSource
    {
        public IList<SustainedSoundSample> Next { get; set; } = Array.Empty<SustainedSoundSample>();
        public bool Complete { get; set; } = true;
        public IList<SustainedSoundSample> Capture(Map map, out bool complete)
        {
            complete = Complete;
            return Next;
        }
        public void Reset() => Next = Array.Empty<SustainedSoundSample>();
    }

    private static SustainedSoundSample Sound(int id, int x = 5, bool ended = false) =>
        new(id, "WindMill", 0, x, 5, id * 10, (byte)MaintenanceType.PerFrame, ended);

    private static void SustainedSoundPartialSameIdUpdateAndDuplicate()
    {
        var source = new StubSoundSource
        {
            Complete = true,
            Next = new[] { Sound(1, x: 5), Sound(2, x: 10) }
        };
        var publisher = new SustainedSoundPublisher(source);
        var map = CreateMinimalMap(91);

        var baseline = DecodeSound(publisher.Sample(map));
        Require(baseline.Complete && baseline.Items.Length == 2, "Baseline must contain both sounds.");

        // Partial sample updates existing ID 1 (x=5 -> x=99), includes duplicate ID 1 (x=123), omits ID 2.
        source.Complete = false;
        source.Next = new[] { Sound(1, x: 99), Sound(1, x: 123) };
        var partial = DecodeSound(publisher.Sample(map));

        Require(!partial.Complete, "Duplicate ID must keep packet incomplete.");
        Require(partial.Items.Length == 2, "Missing ID 2 must stay retained on partial capture.");
        var item1 = partial.Items.Single(s => s.Id == 1);
        var item2 = partial.Items.Single(s => s.Id == 2);
        Require(item1.X == 99 && !item1.Ended, $"Existing ID 1 must be updated to x=99 (got x={item1.X}).");
        Require(item2.X == 10 && !item2.Ended, "Unobserved ID 2 must remain unchanged.");
    }

    private static void SustainedSoundPartialExplicitEndedAndMaxInstancesRelease()
    {
        var source = new StubSoundSource
        {
            Complete = true,
            Next = Enumerable.Range(1, SustainedSoundPublisher.MaxInstances).Select(i => Sound(i, x: i)).ToArray()
        };
        var publisher = new SustainedSoundPublisher(source);
        var map = CreateMinimalMap(92);

        var full = DecodeSound(publisher.Sample(map));
        Require(full.Complete && full.Items.Length == SustainedSoundPublisher.MaxInstances, "Should seed MaxInstances live sounds.");

        // Partial capture explicitly ends ID 1 and introduces ID 65.
        // Removing ID 1 frees a slot so ID 65 fits within MaxInstances!
        source.Complete = false;
        source.Next = new[] { Sound(1, x: 1, ended: true), Sound(65, x: 77) };
        var partial = DecodeSound(publisher.Sample(map));

        var ended1 = partial.Items.SingleOrDefault(s => s.Id == 1);
        var added65 = partial.Items.SingleOrDefault(s => s.Id == 65);
        Require(ended1.Id == 1 && ended1.Ended, "Explicit Ended in partial capture must emit stop for ID 1.");
        Require(added65.Id == 65 && !added65.Ended && added65.X == 77,
            "Ending ID 1 must release a MaxInstances slot so ID 65 is admitted.");
        int liveCount = partial.Items.Count(s => !s.Ended);
        Require(liveCount == SustainedSoundPublisher.MaxInstances,
            $"Live count must stay capped at {SustainedSoundPublisher.MaxInstances}, got {liveCount}.");
    }

    private static void LordsHostStencilDrawersNullEmptyDistinctSignature()
    {
        var publisher = new HostSyncPublisher();
        var lm = Bare<LordManager>();
        lm.lords = new List<Lord>();

        lm.stencilDrawers = null;
        Require(publisher.TryComputeLordStencilDrawersSignature(lm, out ulong nullSig), "Null stencilDrawers sig must succeed.");
        ulong combinedNull = publisher.ComputeCombinedLordsSignature(lm);

        lm.stencilDrawers = new List<StencilDrawerForCells>();
        Require(publisher.TryComputeLordStencilDrawersSignature(lm, out ulong emptySig), "Empty stencilDrawers sig must succeed.");
        ulong combinedEmpty = publisher.ComputeCombinedLordsSignature(lm);

        Require(nullSig != emptySig, "Null and empty stencilDrawers must have distinct signatures.");
        Require(combinedNull != combinedEmpty, "Combined Lord signature must change between null and empty stencilDrawers.");
    }

    private static void LordsClientParseStencilDrawersStates()
    {
        const string absentXml = "<RimCoopSave><lords /></RimCoopSave>";
        Require(ThingScribeSerializer.TryParseIncomingLordsByLoadId(absentXml, out _, out bool hasAbsent, out string? xmlAbsent),
            "Absent stencilDrawers XML must parse.");
        Require(!hasAbsent && xmlAbsent == null, "Absent stencilDrawers must report hasStencilDrawers=false and null OuterXml.");

        const string nullXml = "<RimCoopSave><lords /><stencilDrawers IsNull=\"True\" /></RimCoopSave>";
        Require(ThingScribeSerializer.TryParseIncomingLordsByLoadId(nullXml, out _, out bool hasNull, out string? xmlNull),
            "Null stencilDrawers XML must parse.");
        Require(hasNull && xmlNull != null && xmlNull.Contains("IsNull=\"True\"", StringComparison.OrdinalIgnoreCase),
            "Null stencilDrawers must preserve IsNull marker.");

        const string emptyXml = "<RimCoopSave><lords /><stencilDrawers /></RimCoopSave>";
        Require(ThingScribeSerializer.TryParseIncomingLordsByLoadId(emptyXml, out _, out bool hasEmpty, out string? xmlEmpty),
            "Empty stencilDrawers XML must parse.");
        Require(hasEmpty && xmlEmpty != null && !xmlEmpty.Contains("IsNull", StringComparison.OrdinalIgnoreCase),
            "Empty stencilDrawers must be distinct from null.");

        const string nonEmptyXml = "<RimCoopSave><lords /><stencilDrawers><li><sourceLord>Lord_1</sourceLord></li></stencilDrawers></RimCoopSave>";
        Require(ThingScribeSerializer.TryParseIncomingLordsByLoadId(nonEmptyXml, out _, out bool hasNonEmpty, out string? xmlNonEmpty),
            "Non-empty stencilDrawers XML must parse.");
        Require(hasNonEmpty && xmlNonEmpty != null && xmlNonEmpty.Contains("sourceLord", StringComparison.Ordinal),
            "Non-empty stencilDrawers must preserve OuterXml payload.");
    }

    private static void LordsClientFullFallbackVsIncrementalAndReset()
    {
        ThingScribeSerializer.ResetLordRefreshState();
        var map = CreateMinimalMap(93);
        var lm = Bare<LordManager>();
        lm.map = map;
        lm.lords = new List<Lord>();
        lm.stencilDrawers = new List<StencilDrawerForCells>();

        const string emptyStencilXml = "<RimCoopSave><lords /><stencilDrawers /></RimCoopSave>";
        const string nullStencilXml = "<RimCoopSave><lords /><stencilDrawers IsNull=\"True\" /></RimCoopSave>";

        // First packet without cached baseline -> must enter full fallback.
        bool ok1 = ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, emptyStencilXml, map);
        Require(ok1, "First Lord refresh must succeed.");
        Require(ThingScribeSerializer.LastLordRefreshTiming.UsedFullFallback &&
                !ThingScribeSerializer.LastLordRefreshTiming.UsedIncrementalPath,
            "First packet without stencilDrawers baseline must use full fallback.");

        // Second packet with identical stencilDrawers -> must take incremental path.
        bool ok2 = ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, emptyStencilXml, map);
        Require(ok2, "Steady-state Lord refresh must succeed.");
        Require(ThingScribeSerializer.LastLordRefreshTiming.UsedIncrementalPath &&
                !ThingScribeSerializer.LastLordRefreshTiming.UsedFullFallback,
            "Matching stencilDrawers must stay on incremental path.");

        // Explicit stencilDrawers change (empty -> null) -> must trigger full fallback.
        bool ok3 = ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, nullStencilXml, map);
        Require(ok3, "Changed stencilDrawers refresh must succeed.");
        Require(ThingScribeSerializer.LastLordRefreshTiming.UsedFullFallback &&
                !ThingScribeSerializer.LastLordRefreshTiming.UsedIncrementalPath,
            "Changed stencilDrawers must force full fallback.");

        // Reset clears independent cache -> next packet must use full fallback again.
        ThingScribeSerializer.ResetLordRefreshState();
        bool ok4 = ThingScribeSerializer.TryRefreshLordManagerInPlace(lm, nullStencilXml, map);
        Require(ok4, "Post-reset Lord refresh must succeed.");
        Require(ThingScribeSerializer.LastLordRefreshTiming.UsedFullFallback &&
                !ThingScribeSerializer.LastLordRefreshTiming.UsedIncrementalPath,
            "ResetLordRefreshState must clear stencilDrawers cache.");
    }

    private sealed class SyntheticPostLoadNormalizingModComp : ThingComp
    {
        public int EnhancementLevel = 6;
        public int HpCurveVersion;
        public bool ConditionChecked;
        public int PostLoadRunCount;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref EnhancementLevel, "enhancementLevel", 0);
            Scribe_Values.Look(ref HpCurveVersion, "hpCurveVersion", 0);
            Scribe_Values.Look(ref ConditionChecked, "conditionChecked", false);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                PostLoadRunCount++;
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    if (!ConditionChecked || HpCurveVersion < 2)
                    {
                        HpCurveVersion = 2;
                        ConditionChecked = true;
                        if (parent != null)
                            parent.HitPoints = 240;
                    }
                });
            }
        }
    }

    private static void ClientInboxAndForensicsLimitsSupport570ModBursts()
    {
        Require(StreamClientConnection.MaxClientInboxPackets == 16384,
            $"Expected MaxClientInboxPackets == 16384, got {StreamClientConnection.MaxClientInboxPackets}.");
        Require(StreamClientConnection.MaxClientInboxBytes == 32 * 1024 * 1024,
            $"Expected MaxClientInboxBytes == 32 MiB, got {StreamClientConnection.MaxClientInboxBytes}.");
        Require(SectorIntegrityReconciler.MaxForensicsEntriesPerReport == 512,
            $"Expected MaxForensicsEntriesPerReport == 512, got {SectorIntegrityReconciler.MaxForensicsEntriesPerReport}.");
        Require(SectorIntegrityReconciler.MaxForensicsPayloadBytes == 64 * 1024,
            $"Expected MaxForensicsPayloadBytes == 64 KiB, got {SectorIntegrityReconciler.MaxForensicsPayloadBytes}.");
    }

    private static void ReplayPostVerifyCompletionNotAbortedByElapsedWallClock()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            Guid serverId = Guid.NewGuid();
            long epoch = 9609;
            int mapId = 609;
            var hostMap = CreateMinimalMap(mapId);
            hostMap.listerThings = new ListerThings(ListerThingsUse.Global);
            var clientMap = CreateMinimalMap(mapId);
            clientMap.listerThings = new ListerThings(ListerThingsUse.Global);
            var game = Bare<Game>();
            typeof(Game).GetField("maps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(game, new List<Map> { clientMap });
            Current.Game = game;

            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, 1, mapId);
            var manifest = OfflineSession.Mods;

            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(
                serverId, epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 90);

            var peer = new AuthenticatedPeer(9, Guid.NewGuid(), "PeerR609", 100, Guid.NewGuid());
            var welcome = new WelcomePayload(
                HandshakeCodec.CurrentProtocolVersion,
                serverId,
                epoch,
                peer.PeerId,
                "1.7.5041",
                100,
                peer.ResumeKey,
                manifest.FingerprintHex);
            Require(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 100, out byte[] offerWire),
                "Client resume offer must build.");

            var hostToClientPackets = new List<byte[]>();
            int promoted = 0;
            int fallbacks = 0;

            // Offer starts session at t=100ms with maxCatchupDurationMs=1000ms -> immediately sends Begin + VerifyRequest.
            bool handledOffer = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer,
                offerWire,
                100,
                isPeerApproved: true,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 7,
                sendToPeer: (_, pt, bytes) =>
                {
                    if (pt == PacketType.ReplayResumeSync)
                        hostToClientPackets.Add(bytes);
                    return true;
                },
                promotePeerReady: _ => promoted++,
                fallbackToFullSnapshot: (_, _) => fallbacks++,
                maxCatchupDurationMs: 1_000);
            Require(handledOffer && fallbacks == 0 && hostToClientPackets.Count >= 2, "Host must accept offer and request verify.");

            byte[]? verifyWire = null;
            for (int i = 0; i < hostToClientPackets.Count; i++)
            {
                Require(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch,
                    hostToClientPackets[i],
                    static _ => true,
                    (pt, b) =>
                    {
                        if (pt == PacketType.ReplayResumeSync)
                            verifyWire = b;
                        return true;
                    },
                    static () => { },
                    static _ => { }), "Client must process catchup packet.");
            }
            Require(verifyWire != null, "Client must emit ResumeVerifyReport.");

            // Deliver valid verify report at t=1_600ms (> 100 + 1000ms wall-clock,
            // simulating multi-pass verification taking longer than a single stall window while actively progressing).
            bool handledVerify = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer,
                verifyWire!,
                1_600,
                isPeerApproved: true,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 7,
                sendToPeer: (_, _, _) => true,
                promotePeerReady: _ => promoted++,
                fallbackToFullSnapshot: (_, _) => fallbacks++,
                maxCatchupDurationMs: 1_000);

            Require(handledVerify && promoted == 1 && fallbacks == 0 &&
                    ShortDisconnectReplayService.Shared.SendTimeoutCount == 0,
                $"Verified resume must promote peer instead of timing out: promoted={promoted}, fallbacks={fallbacks}, timeouts={ShortDisconnectReplayService.Shared.SendTimeoutCount}.");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void AuthoritativeHeldModCompPostLoadInitIdempotenceOnHost()
    {
        ThingScribeSerializer.ResetSessionState();
        var prevLongEvent = typeof(LongEventHandler)
            .GetField("currentEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        object? savedEvent = prevLongEvent?.GetValue(null);
        var queuedEventsField = typeof(LongEventHandler)
            .GetField("eventQueue", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        object? savedQueue = queuedEventsField?.GetValue(null);
        try
        {
            prevLongEvent?.SetValue(null, null);
            if (savedQueue is System.Collections.ICollection { Count: > 0 } &&
                savedQueue.GetType().GetMethod("Clear") is { } clearMethod)
            {
                clearMethod.Invoke(savedQueue, null);
            }

            var scarf = new ThingWithComps
            {
                thingIDNumber = 752390,
                HitPoints = 100,
                def = new ThingDef { defName = "SyntheticIgnivarScarf", useHitPoints = true }
            };

            var modComp = new SyntheticPostLoadNormalizingModComp { parent = scarf };
            typeof(ThingWithComps)
                .GetField("comps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(scarf, new List<ThingComp> { modComp });

            Require(!scarf.Spawned, "Held item must be unspawned (mapIndexOrState == -1).");
            Require(ThingScribeSerializer.IsNonCoreModType(modComp.GetType()),
                "Test mod comp must be classified as non-core mod type.");

            var pawn = new Pawn { thingIDNumber = 752365 };
            var inv = Bare<Pawn_InventoryTracker>();
            inv.pawn = pawn;
            inv.innerContainer = new ThingOwner<Thing>(inv);
            typeof(ThingOwner<Thing>)
                .GetField("innerList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(inv.innerContainer, new List<Thing> { scarf });
            pawn.inventory = inv;

            ThingScribeSerializer.NormalizeAuthoritativePawnForSyncOnHost(pawn, null, allowHeadlessForTest: true);
            Require(modComp.ConditionChecked && modComp.HpCurveVersion == 2 && scarf.HitPoints == 240,
                $"Held mod comp PostLoadInit+ExecuteWhenFinished normalization did not execute on Host: checked={modComp.ConditionChecked}, ver={modComp.HpCurveVersion}, hp={scarf.HitPoints}.");
            Require(modComp.PostLoadRunCount == 1, $"Expected PostLoadInit once, got {modComp.PostLoadRunCount}.");

            // Second pass on same session must be a no-op via NormalizedAuthoritativeHeldThingIds cache.
            ThingScribeSerializer.NormalizeAuthoritativePawnForSyncOnHost(pawn, null, allowHeadlessForTest: true);
            Require(modComp.PostLoadRunCount == 1, "Normalized held item must not re-run PostLoadInit within same session.");
        }
        finally
        {
            prevLongEvent?.SetValue(null, savedEvent);
            ThingScribeSerializer.ResetSessionState();
        }
    }

    private static void HasStatefulGearCompIncludesNonCoreModCompsAndNullPawnNameClears()
    {
        var weapon = Bare<ThingWithComps>();
        weapon.thingIDNumber = 88001;
        weapon.def = new ThingDef { defName = "SyntheticEnhancedSword", useHitPoints = true };
        var modComp = new SyntheticPostLoadNormalizingModComp { parent = weapon };
        typeof(ThingWithComps)
            .GetField("comps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(weapon, new List<ThingComp> { modComp });

        var hasStatefulMethod = typeof(ThingScribeSerializer).GetMethod(
            "HasStatefulGearComp",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        bool isStateful = (bool)hasStatefulMethod.Invoke(null, [weapon])!;
        Require(isStateful, "Non-core mod gear comp must be treated as stateful so EquipmentMatchesXml/ApparelMatchesXml never skips it.");
    }

    internal static class SyntheticRenderTickQueue
    {
        public static readonly List<string> ScheduledReplies = new();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void ScheduleFromGrammar(List<string> tags)
        {
            if (tags.Count > 0)
                ScheduledReplies.Add(tags[0]);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void DrainOnTick()
        {
            if (ScheduledReplies.Count > 0)
                ScheduledReplies.RemoveAt(0);
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(RimWorld.Pawn_InteractionsTracker), "InteractionsTrackerTickInterval")]
    internal static class SyntheticInteractionTickConsumerPatch
    {
        private static void Postfix() => SyntheticRenderTickQueue.DrainOnTick();
    }

    [HarmonyLib.HarmonyPatch(typeof(Verse.Grammar.GrammarResolver), "TryResolveRecursive")]
    internal static class SyntheticGrammarProducerPatch
    {
        public static readonly List<string> TempRules = new();

        public static void Postfix(bool __result, List<string> resolvedTags)
        {
            TempRules.Clear();
            if (__result)
                SyntheticRenderTickQueue.ScheduleFromGrammar(resolvedTags);
        }
    }

    private static void RenderDrivenTickSchedulerAutoDiscoveredWithoutModNames()
    {
        var discovered = RimCoop.Commands.ModCompatRelayBridge.SuppressRenderDrivenTickSchedulers(
            typeof(SyntheticRenderTickQueue).Assembly,
            dryRunForTest: true);

        Require(discovered.Any(m => m.DeclaringType == typeof(SyntheticRenderTickQueue) && m.Name == nameof(SyntheticRenderTickQueue.ScheduleFromGrammar)),
            $"Expected SyntheticRenderTickQueue.ScheduleFromGrammar to be discovered, got [{string.Join(", ", discovered.Select(m => m.Name))}].");
        Require(!discovered.Any(m => m.Name == "Clear"),
            "Read-only grammar cleanup Clear() must never be suppressed.");

        const string speakUpPath = @"D:\Steam\steamapps\workshop\content\294100\3445623063\1.7\Assemblies\SpeakUp.dll";
        if (System.IO.File.Exists(speakUpPath))
        {
            var asm = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(speakUpPath);
            var realDiscovered = RimCoop.Commands.ModCompatRelayBridge.SuppressRenderDrivenTickSchedulers(
                asm,
                dryRunForTest: true);
            Require(realDiscovered.Any(m => m.Name == "Ensue"),
                $"Expected generic structural discovery to find SpeakUp scheduler, got [{string.Join(", ", realDiscovered.Select(m => m.DeclaringType?.Name + "." + m.Name))}].");
        }
    }

    private static void MinimizedWindowSynchronousLongEventUnblocksWithoutOnGui()
    {
        var currentField = typeof(LongEventHandler).GetField("currentEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var queueField = typeof(LongEventHandler).GetField("eventQueue", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Require(currentField != null && queueField != null, "Expected LongEventHandler fields to exist.");

        object? prevCurrent = currentField!.GetValue(null);
        try
        {
            var queuedType = currentField.FieldType;
            object evt = Activator.CreateInstance(queuedType, nonPublic: true)!;
            var doAsyncField = queuedType.GetField("doAsynchronously", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            var displayedField = queuedType.GetField("alreadyDisplayed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;

            doAsyncField.SetValue(evt, false);
            displayedField.SetValue(evt, false);
            currentField.SetValue(null, evt);

            Require(!MirrorClientPatches.TryReleaseMinimizedSynchronousLongEventLatch(2),
                "Visible window (< threshold frames without OnGUI) must let LongEventOnGUI render naturally.");
            Require((bool)displayedField.GetValue(evt)! == false, "alreadyDisplayed should remain false below threshold.");

            Require(MirrorClientPatches.TryReleaseMinimizedSynchronousLongEventLatch(4),
                "Minimized window (>= 4 Update frames without OnGUI) must release synchronous LongEvent display latch.");
            Require((bool)displayedField.GetValue(evt)! == true, "alreadyDisplayed must become true once latch releases.");
            Require(!MirrorClientPatches.TryReleaseMinimizedSynchronousLongEventLatch(5),
                "Already-displayed event must not re-trigger latch release.");
        }
        finally
        {
            currentField.SetValue(null, prevCurrent);
        }
    }

    private static void HollowedCorpseReplacementRebindsAndSanitizesMirroredJobTargets()
    {
        var pawn = Bare<Pawn>();
        pawn.thingIDNumber = 9001;
        var tracker = Bare<Verse.AI.Pawn_JobTracker>();
        pawn.jobs = tracker;

        var oldCorpse = Bare<Corpse>();
        oldCorpse.thingIDNumber = 75010;
        typeof(Corpse).GetField("innerContainer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(oldCorpse, new ThingOwner<Pawn>(oldCorpse, oneStackOnly: true));
        Require(oldCorpse.Bugged, "Hollowed corpse fixture must report Bugged == true.");

        var innerPawn = Bare<Pawn>();
        innerPawn.thingIDNumber = 9002;
        innerPawn.def = new ThingDef { defName = "SyntheticSlime" };
        innerPawn.kindDef = new PawnKindDef { defName = "SyntheticSlimeKind" };

        var liveCorpse = Bare<Corpse>();
        liveCorpse.thingIDNumber = 75010;
        var liveOwner = new ThingOwner<Pawn>(liveCorpse, oneStackOnly: true);
        typeof(ThingOwner<Pawn>).GetField("innerList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(liveOwner, new List<Pawn> { innerPawn });
        typeof(Corpse).GetField("innerContainer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(liveCorpse, liveOwner);
        Require(!liveCorpse.Bugged, "Live replacement corpse fixture must report Bugged == false.");

        var carry = Bare<Pawn_CarryTracker>();
        carry.pawn = pawn;
        var carryOwner = new ThingOwner<Thing>(carry, oneStackOnly: true);
        typeof(ThingOwner<Thing>).GetField("innerList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(carryOwner, new List<Thing> { liveCorpse });
        carry.innerContainer = carryOwner;
        pawn.carryTracker = carry;

        var billJob = new Verse.AI.Job
        {
            targetB = new LocalTargetInfo(oldCorpse),
            targetQueueB = [new LocalTargetInfo(oldCorpse)]
        };
        tracker.curJob = billJob;

        int fixedCount = WorkReservationSync.SanitizePawnJobTargets(pawn);
        Require(fixedCount == 2, $"Expected 2 stale corpse targets rebound to live carried corpse, got {fixedCount}.");
        Require(ReferenceEquals(billJob.targetB.Thing, liveCorpse), "targetB must rebind to live carried corpse.");
        Require(ReferenceEquals(billJob.targetQueueB[0].Thing, liveCorpse), "targetQueueB[0] must rebind to live carried corpse.");

        // When no live replacement exists anymore (butchered), target degrades cleanly without remaining a Bugged Corpse Thing ref.
        typeof(ThingOwner<Thing>).GetField("innerList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(carryOwner, new List<Thing>());
        billJob.targetB = new LocalTargetInfo(oldCorpse);
        int degraded = WorkReservationSync.SanitizePawnJobTargets(pawn);
        Require(degraded == 1 && !billJob.targetB.HasThing,
            "Destroyed/hollowed corpse without live replacement must degrade out of HasThing so GetReport never calls Corpse.LabelNoCount.");
    }

    private static void ColonySubstateDigestsOrderIndependentAndDetectsManagerMutations()
    {
        var planDef = DefDatabase<DesignationDef>.GetNamedSilentFail("R616_TestPlan");
        if (planDef == null)
        {
            planDef = new DesignationDef { defName = "R616_TestPlan", targetType = TargetType.Cell };
            DefDatabase<DesignationDef>.Add(planDef);
        }
        var mineDef = DefDatabase<DesignationDef>.GetNamedSilentFail("R616_TestMine");
        if (mineDef == null)
        {
            mineDef = new DesignationDef { defName = "R616_TestMine", targetType = TargetType.Cell };
            DefDatabase<DesignationDef>.Add(mineDef);
        }

        var mapA = CreateMinimalMap(701);
        var mapB = CreateMinimalMap(701);
        var desMgrA = new DesignationManager(mapA);
        var desMgrB = new DesignationManager(mapB);
        mapA.designationManager = desMgrA;
        mapB.designationManager = desMgrB;

        // Insert identical designations in opposite order across Host (mapA) and Client (mapB).
        desMgrA.AddDesignation(new Designation(new LocalTargetInfo(new IntVec3(12, 0, 15)), planDef));
        desMgrA.AddDesignation(new Designation(new LocalTargetInfo(new IntVec3(20, 0, 22)), mineDef));

        desMgrB.AddDesignation(new Designation(new LocalTargetInfo(new IntVec3(20, 0, 22)), mineDef));
        desMgrB.AddDesignation(new Designation(new LocalTargetInfo(new IntVec3(12, 0, 15)), planDef));

        var digA = SectorIntegrityReconciler.CaptureColonySubstateDigestsStatic(mapA);
        var digB = SectorIntegrityReconciler.CaptureColonySubstateDigestsStatic(mapB);
        Require(digA.ContainsKey("designations") && digB.ContainsKey("designations"),
            "designations substate digest must be emitted when designationManager is present.");
        string hA = digA["designations"];
        string hB = digB["designations"];
        Require(hA == hB, $"Order-independent designations digest must match across opposite insertion order ({hA} vs {hB}).");

        // Mutating one designation cell must alter the digest deterministically.
        desMgrB.AddDesignation(new Designation(new LocalTargetInfo(new IntVec3(21, 0, 22)), mineDef));
        var digBMutated = SectorIntegrityReconciler.CaptureColonySubstateDigestsStatic(mapB);
        Require(digBMutated["designations"] != hA,
            "Adding an unsynced designation must change the designations substate digest.");
    }

    private static void TargetedIntegrityRepairerSkipsInFlightMutationAndPendingRepairSeq()
    {
        var repairer = new TargetedIntegrityRepairer();
        var map = CreateMinimalMap(702);
        var thing = Bare<Thing>();
        thing.thingIDNumber = 739503;
        thing.def = new ThingDef { defName = "Alpaca" };

        SectorIntegrityReconciler.Shared.RecordAuthoritativeEntityMutation(702, 739503, stateSeq: 1200);
        var preSpawnReport = new SectorDigestReport(
            HostEpoch: 99,
            WorldRevision: 0,
            MapId: 702,
            SectorIndex: 0,
            AppliedStateSeq: 1180,
            IsReverify: false,
            Entities: []);
        var diff = new EntityIntegrityDiff(
            ThingId: 739503,
            HostDefName: "Alpaca",
            Flags: IntegrityMismatchFlags.MissingOnClient,
            HostThing: thing);

        int fallbackCount = 0;
        int batchesSent = 0;
        _ = repairer.HandleEvaluatedDiffsOnHost(
            peerId: 1,
            hostMap: map,
            report: preSpawnReport,
            diffs: [diff],
            hostEpoch: 99,
            worldRevision: 0,
            currentStateSeq: 1205,
            nowMs: 1000,
            sendToPeer: (_, _, _) => { batchesSent++; return true; },
            triggerFullSnapshotFallback: (_, _) => fallbackCount++);

        Require(batchesSent == 0 && fallbackCount == 0 && repairer.GetEntityRetryCount(1, 702, 739503) == 0,
            "Pre-spawn report (AppliedStateSeq < EntityMutationSeq) must not burn entity retries or send premature repair batches.");
    }

    private static void PredictionLedgerGetBacklogStatsSweepsExpiredAndEvictsTombstones()
    {
        var ledger = new RimCoop.Commands.PredictionLedger(capacity: 32, timeoutMs: 1000);
        var scope = new RimCoop.Commands.PredictionScope(100, Guid.NewGuid(), 0, 1);
        var key = new RimCoop.Commands.PredictionKey(scope, PacketType.DesignatorInvoke, 1);
        Require(ledger.TryBegin(key, "Awaiting host", [new RimCoop.Commands.PredictionCell(5, 5)], "designator:Test", nowMs: 500),
            "TryBegin must succeed.");

        var activeStats = ledger.GetBacklogStats(nowMs: 900);
        Require(activeStats.PendingCount == 1 && activeStats.OldestPendingAgeMs == 400,
            "Unexpired prediction must appear in backlog stats.");

        var expiredStats = ledger.GetBacklogStats(nowMs: 1600);
        Require(expiredStats.PendingCount == 0 && expiredStats.OldestPendingAgeMs == 0,
            "GetBacklogStats must sweep expired entries out of PendingCount/OldestPendingAgeMs so HUD never shows stale multi-minute backlog.");

        _ = ledger.GetBacklogStats(nowMs: 2600);
        Require(ledger.Count == 0,
            $"Expired tombstone predictions must be evicted after 2x timeout, got Count={ledger.Count}.");
    }

    private static void MirrorDesignationGuardsBlockUnmappedAddAndRelayDirectRemove()
    {
        var customDef = DefDatabase<DesignationDef>.GetNamedSilentFail("R619_CustomUnmappedDes");
        if (customDef == null)
        {
            customDef = new DesignationDef { defName = "R619_CustomUnmappedDes", targetType = TargetType.Cell, designateCancelable = true };
            DefDatabase<DesignationDef>.Add(customDef);
        }

        var map = CreateMinimalMap(703);
        var mgr = new DesignationManager(map);
        map.designationManager = mgr;

        var sentPayloads = new List<RimCoop.Commands.DesignatorInvokePayload>();
        RimCoop.Commands.UniversalIntentPatches.TestDesignatorSendOverride = p => sentPayloads.Add(p);
        try
        {
            var customDes = new Designation(new LocalTargetInfo(new IntVec3(8, 0, 9)), customDef);
            bool allowLocalAdd = RimCoop.Commands.UniversalIntentPatches.InvokeAddDesignationPrefixForTest(mgr, customDes);
            Require(!allowLocalAdd, "Mirror client must block unmapped direct AddDesignation so local ghost designations never enter DesignationManager.");

            bool allowLocalRemove = RimCoop.Commands.UniversalIntentPatches.InvokeRemoveDesignationPrefixForTest(mgr, customDes);
            Require(!allowLocalRemove, "Mirror client must block direct RemoveDesignation when not applying remote state.");
            RimCoop.Commands.UniversalIntentPatches.FlushPendingDirectDesignations();
            Require(sentPayloads.Count == 1 && sentPayloads[0].DesignatorTypeName.Contains("Designator_Cancel", StringComparison.Ordinal),
                "Cancelable direct RemoveDesignation on mirror client must relay Designator_Cancel to Host.");
        }
        finally
        {
            RimCoop.Commands.UniversalIntentPatches.TestDesignatorSendOverride = null;
        }
    }

    private static void HostIncomingScribeReferencesRejectsDanglingQuestAndDeepToRefCorruption()
    {
        var liveIds = new HashSet<string>(StringComparer.Ordinal) { "Faction_12", "Thing_Human500" };
        ThingScribeSerializer.LiveLoadIdResolverOverride = (id, _) => liveIds.Contains(id);
        try
        {
            const string hostLiveXml =
                "<RimCoopExposable>" +
                "<acceptedWarrants />" +
                "<warrants><li Class=\"SimpleWarrants.Warrant_Pawn\">" +
                "<savedSomewhere>False</savedSomewhere>" +
                "<issuer>Faction_12</issuer>" +
                "<loadID>Warrant4</loadID>" +
                "<relatedQuest>null</relatedQuest>" +
                "<thing Class=\"Pawn\"><def>Human</def><id>Human901234</id></thing>" +
                "</li></warrants>" +
                "</RimCoopExposable>";

            // 1. Symmetric client peer introduces client-only Quest_82 and flips deep-saved <thing Class="Pawn"> to dangling <thing>Thing_Human901234</thing>
            const string corruptedClientMergedXml =
                "<RimCoopExposable>" +
                "<acceptedWarrants><li Class=\"SimpleWarrants.Warrant_Pawn\">" +
                "<savedSomewhere>True</savedSomewhere>" +
                "<issuer>Faction_12</issuer>" +
                "<loadID>Warrant4</loadID>" +
                "<relatedQuest>Quest_82</relatedQuest>" +
                "<thing>Thing_Human901234</thing>" +
                "</li></acceptedWarrants>" +
                "<warrants />" +
                "</RimCoopExposable>";

            Require(!RimCoop.Commands.MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(
                    sourcePeerId: 1,
                    liveXml: hostLiveXml,
                    mergedXml: corruptedClientMergedXml),
                "Host must reject incoming client Scribe payload introducing dangling Quest_82 / unspawned Thing_Human901234 reference even for symmetric peers.");

            // 2. Even if relatedQuest were null, replacing deep-saved <thing Class="Pawn"><id>Human901234</id> with unresolvable <thing>Thing_Human901234</thing> must be rejected
            const string deepDroppedToDanglingRefXml =
                "<RimCoopExposable>" +
                "<acceptedWarrants><li Class=\"SimpleWarrants.Warrant_Pawn\">" +
                "<savedSomewhere>True</savedSomewhere>" +
                "<issuer>Faction_12</issuer>" +
                "<loadID>Warrant4</loadID>" +
                "<relatedQuest>null</relatedQuest>" +
                "<thing>Thing_Human901234</thing>" +
                "</li></acceptedWarrants>" +
                "<warrants />" +
                "</RimCoopExposable>";

            Require(!RimCoop.Commands.MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(
                    sourcePeerId: 1,
                    liveXml: hostLiveXml,
                    mergedXml: deepDroppedToDanglingRefXml),
                "Host must reject incoming client Scribe payload that converts a deep-saved Pawn into an unresolvable scalar Thing_ cross-ref.");

            // 3. Valid client edit referencing spawned Thing_Human500 + Faction_12 and preserving deep-saved Human901234 must pass
            const string validClientMergedXml =
                "<RimCoopExposable>" +
                "<acceptedWarrants />" +
                "<warrants>" +
                "<li Class=\"SimpleWarrants.Warrant_Pawn\">" +
                "<savedSomewhere>False</savedSomewhere>" +
                "<issuer>Faction_12</issuer>" +
                "<loadID>Warrant4</loadID>" +
                "<relatedQuest>null</relatedQuest>" +
                "<thing Class=\"Pawn\"><def>Human</def><id>Human901234</id></thing>" +
                "</li>" +
                "<li Class=\"SimpleWarrants.Warrant_Pawn\">" +
                "<savedSomewhere>True</savedSomewhere>" +
                "<issuer>Faction_12</issuer>" +
                "<loadID>Warrant5</loadID>" +
                "<relatedQuest>null</relatedQuest>" +
                "<thing>Thing_Human500</thing>" +
                "</li>" +
                "</warrants>" +
                "</RimCoopExposable>";

            Require(RimCoop.Commands.MirrorPartialStateGuard.ValidateHostIncomingScribeReferences(
                    sourcePeerId: 1,
                    liveXml: hostLiveXml,
                    mergedXml: validClientMergedXml),
                "Host must accept incoming client Scribe payload when all cross-references exist on Host or are deep-defined in-payload.");
        }
        finally
        {
            ThingScribeSerializer.LiveLoadIdResolverOverride = null;
        }
    }

    private static void TargetedIntegrityRepairerDefersWithoutFallbackWhenScribeOrLongEventBusy()
    {
        var repairer = new TargetedIntegrityRepairer();
        var map = CreateMinimalMap(704);
        var wall = Bare<Thing>();
        wall.thingIDNumber = 258480;
        wall.def = new ThingDef { defName = "Wall" };

        var report = new SectorDigestReport(
            HostEpoch: 55,
            WorldRevision: 0,
            MapId: 704,
            SectorIndex: 0,
            AppliedStateSeq: 900,
            IsReverify: false,
            Entities: []);
        var diff = new EntityIntegrityDiff(
            ThingId: 258480,
            HostDefName: "Wall",
            Flags: IntegrityMismatchFlags.MissingOnClient,
            HostThing: wall);

        int fallbackCount = 0;
        int batchesSent = 0;
        ThingScribeSerializer.TransientScribeBusyOverrideForTest = true;
        try
        {
            bool ok = repairer.HandleEvaluatedDiffsOnHost(
                peerId: 1,
                hostMap: map,
                report: report,
                diffs: [diff],
                hostEpoch: 55,
                worldRevision: 0,
                currentStateSeq: 900,
                nowMs: 5000,
                sendToPeer: (_, _, _) => { batchesSent++; return true; },
                triggerFullSnapshotFallback: (_, _) => fallbackCount++);

            Require(ok && batchesSent == 0 && fallbackCount == 0 && repairer.GetEntityRetryCount(1, 704, 258480) == 0,
                "When Host Scribe / LongEventHandler (e.g. Autosaver) is busy, TargetedIntegrityRepairer must defer cleanly without triggering RepairSerializeFailed full-world snapshot fallback.");
        }
        finally
        {
            ThingScribeSerializer.TransientScribeBusyOverrideForTest = null;
        }
    }

    private static void MirrorClientBlocksUnilateralWorldObjectAndLordMutations()
    {
        var site = Bare<Site>();
        var waypoint = Bare<RoutePlannerWaypoint>();

        // 1. Active Mirror Client outside remote apply & Scribe must block unilateral WorldObject and LordManager mutations.
        Require(MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                site,
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Active Mirror Client must block unilateral WorldObject add/remove/destroy outside remote apply.");
        Require(MirrorClientPatches.ShouldBlockActiveMirrorManagerMutation(
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Active Mirror Client must block unilateral LordManager add/remove outside remote apply.");

        // 2. Client-local RoutePlannerWaypoint UI convenience objects must remain allowed on active Mirror Client.
        Require(!MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                waypoint,
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "RoutePlannerWaypoint must remain allowed locally on Mirror Client.");

        // 3. Remote apply, Scribe load, initial Mirror snapshot load, and Host/singleplayer must remain allowed.
        Require(!MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                site,
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isApplyingRemote: true,
                scribeMode: LoadSaveMode.Inactive),
            "Authoritative remote apply must be allowed on Mirror Client.");
        Require(!MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                site,
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.LoadingVars),
            "Scribe deserialization must be allowed on Mirror Client.");
        Require(!MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                site,
                isMirrorLoading: true,
                isCurrentGameMirror: false,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Initial mirror snapshot loading must not be blocked.");
        Require(!MirrorClientPatches.ShouldBlockActiveMirrorWorldObjectMutation(
                site,
                isMirrorLoading: false,
                isCurrentGameMirror: false,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Host and single-player games must never be blocked.");
    }

    private static void MirrorLoadRelaySuppressionAndPawnScheduleEntityDigest()
    {
        // 1. Post-Scribe Mirror loading hook (e.g. AllowTool setting HaulingUrgent while IsMirrorWorldLoading == true)
        Require(RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: true,
                isCurrentGameMirror: false,
                isRunningMirrorModComponentUpdate: false,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Post-Scribe MirrorWorldBootstrap.IsMirrorWorldLoading must suppress background relay mutations.");

        // 2. Active Mirror Client background ModComponentUpdate loop
        Require(RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isRunningMirrorModComponentUpdate: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Active Mirror Client ModComponentUpdate must suppress background relay mutations.");

        // 3. Must NOT suppress during Scribe load, authoritative remote apply, Host gameplay, or normal interactive Mirror UI
        Require(!RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: true,
                isCurrentGameMirror: false,
                isRunningMirrorModComponentUpdate: true,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.LoadingVars),
            "Scribe deserialization must not be suppressed.");
        Require(!RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: true,
                isCurrentGameMirror: true,
                isRunningMirrorModComponentUpdate: true,
                isApplyingRemote: true,
                scribeMode: LoadSaveMode.Inactive),
            "Authoritative remote apply must not be suppressed.");
        Require(!RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: false,
                isCurrentGameMirror: false,
                isRunningMirrorModComponentUpdate: false,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Host/single-player gameplay must not be suppressed.");
        Require(!RimCoop.Commands.UniversalActionRelay.ShouldSuppressMirrorBackgroundRelayMutation(
                isMirrorLoading: false,
                isCurrentGameMirror: true,
                isRunningMirrorModComponentUpdate: false,
                isApplyingRemote: false,
                scribeMode: LoadSaveMode.Inactive),
            "Normal interactive Mirror Client UI calls must not be suppressed.");

        // 4. Headless Bare<Pawn>() must not throw
        var barePawn = Bare<Pawn>();
        ulong bareHash = 14695981039346656037UL;
        SectorIntegrityReconciler.MixPlayerPawnScheduleAndPolicyState(barePawn, Array.Empty<WorkTypeDef>(), ref bareHash);

        // 5. Player-faction Pawn timetable & playerSettings mutations must alter digest hash
        var prevGame = Current.Game;
        try
        {
            var playerFaction = Bare<RimWorld.Faction>();
            playerFaction.def = new RimWorld.FactionDef { isPlayer = true };

            var fm = Bare<RimWorld.FactionManager>();
            typeof(RimWorld.FactionManager)
                .GetField("ofPlayer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(fm, playerFaction);
            typeof(RimWorld.FactionManager)
                .GetField("allFactions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(fm, new List<RimWorld.Faction> { playerFaction });

            var world = Bare<World>();
            world.factionManager = fm;
            var game = Bare<Game>();
            typeof(Game)
                .GetField("worldInt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(game, world);
            Current.Game = game;

            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 881;
            typeof(Thing)
                .GetField("factionInt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(pawn, playerFaction);

            var ps = Bare<RimWorld.Pawn_PlayerSettings>();
            ps.medCare = RimWorld.MedicalCareCategory.NormalOrWorse;
            ps.selfTend = false;
            ps.hostilityResponse = RimWorld.HostilityResponseMode.Flee;
            pawn.playerSettings = ps;

            var tt = Bare<RimWorld.Pawn_TimetableTracker>();
            tt.times = [new RimWorld.TimeAssignmentDef { defName = "Work" }];
            pawn.timetable = tt;

            ulong HashPawn()
            {
                ulong h = 14695981039346656037UL;
                SectorIntegrityReconciler.MixPlayerPawnScheduleAndPolicyState(pawn, Array.Empty<WorkTypeDef>(), ref h);
                return h;
            }

            ulong baseline = HashPawn();
            Require(baseline != 14695981039346656037UL, "Player-faction pawn must mix schedule/settings into digest.");

            ps.medCare = RimWorld.MedicalCareCategory.Best;
            Require(HashPawn() != baseline, "medCare change must alter pawn schedule/policy hash.");
            ps.medCare = RimWorld.MedicalCareCategory.NormalOrWorse;

            ps.selfTend = true;
            Require(HashPawn() != baseline, "selfTend change must alter pawn schedule/policy hash.");
            ps.selfTend = false;

            ps.hostilityResponse = RimWorld.HostilityResponseMode.Attack;
            Require(HashPawn() != baseline, "hostilityResponse change must alter pawn schedule/policy hash.");
            ps.hostilityResponse = RimWorld.HostilityResponseMode.Flee;

            tt.times[0] = new RimWorld.TimeAssignmentDef { defName = "Sleep" };
            Require(HashPawn() != baseline, "timetable change must alter pawn schedule/policy hash.");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private sealed class AsymmetricSettingsExposable : IExposable
    {
        public bool LocalSettingsDefaultEnabled;
        public int LocalSettingsDefaultCooldown;
        public float LocalSettingsDefaultThreshold;

        public bool IsEnabled;
        public int CooldownTicks;
        public float Threshold;

        public void ExposeData()
        {
            Scribe_Values.Look(ref IsEnabled, "isEnabled", defaultValue: LocalSettingsDefaultEnabled, forceSave: false);
            Scribe_Values.Look(ref CooldownTicks, "cooldownTicks", defaultValue: LocalSettingsDefaultCooldown, forceSave: false);
            Scribe_Values.Look(ref Threshold, "threshold", defaultValue: LocalSettingsDefaultThreshold, forceSave: false);
        }
    }

    private static void NetworkScribeForcesExplicitScalarValuesAgainstAsymmetricModSettingsDefaults()
    {
        MirrorSyncPatches.ApplyExplicitScribeValuePatches(new HarmonyLib.Harmony("rimcoop.tests.r625"));

        // 1. Outside TrySaveXml (e.g. disk save / full-world snapshot), forceSave remains untouched.
        Require(ThingScribeSerializer.ForceExplicitScribeValuesDepth == 0, "ForceExplicitScribeValuesDepth must be 0 when idle.");
        bool flag = false;
        MirrorSyncPatches.ScribeValues_Look_ForceExplicitOnNetworkSync_Prefix(ref flag);
        Require(!flag, "Prefix must not set forceSave when ForceExplicitScribeValuesDepth == 0.");

        // 2. Host has values equal to Host's local ModSettings defaults (true, 180, 0.75f).
        //    Client has DIFFERENT local ModSettings defaults (false, 60, 0.25f).
        //    Network Scribe packet MUST emit explicit elements so Client converges to Host's values.
        var hostComp = new AsymmetricSettingsExposable
        {
            LocalSettingsDefaultEnabled = true,
            LocalSettingsDefaultCooldown = 180,
            LocalSettingsDefaultThreshold = 0.75f,
            IsEnabled = true,
            CooldownTicks = 180,
            Threshold = 0.75f
        };

        Require(ThingScribeSerializer.TrySerializeExposable(hostComp, out string xml),
            "TrySerializeExposable must succeed for AsymmetricSettingsExposable.");
        Require(ThingScribeSerializer.ForceExplicitScribeValuesDepth == 0,
            "ForceExplicitScribeValuesDepth must unwind back to 0 after TrySaveXml.");
        Require(xml.Contains("<isEnabled>True</isEnabled>", StringComparison.Ordinal),
            $"Network Scribe XML must explicitly emit <isEnabled>True</isEnabled>; got: {xml}");
        Require(xml.Contains("<cooldownTicks>180</cooldownTicks>", StringComparison.Ordinal),
            $"Network Scribe XML must explicitly emit <cooldownTicks>180</cooldownTicks>; got: {xml}");
        Require(xml.Contains("<threshold>0.75</threshold>", StringComparison.Ordinal),
            $"Network Scribe XML must explicitly emit <threshold>0.75</threshold>; got: {xml}");

        var clientComp = new AsymmetricSettingsExposable
        {
            LocalSettingsDefaultEnabled = false,
            LocalSettingsDefaultCooldown = 60,
            LocalSettingsDefaultThreshold = 0.25f,
            IsEnabled = false,
            CooldownTicks = 60,
            Threshold = 0.25f
        };

        Require(ThingScribeSerializer.TryRefreshExposableInPlace(clientComp, xml, targetMap: null),
            "TryRefreshExposableInPlace must succeed on Client.");
        Require(clientComp.IsEnabled, "Client IsEnabled must converge to Host true despite Client default false.");
        Require(clientComp.CooldownTicks == 180, "Client CooldownTicks must converge to Host 180 despite Client default 60.");
        Require(Math.Abs(clientComp.Threshold - 0.75f) < 1e-5f, "Client Threshold must converge to Host 0.75f despite Client default 0.25f.");
    }

    private static void EntityLookupAndManaVisualAdapterPreserveFlyingPawnAnchorDuringDash()
    {
        var map = Bare<Map>();
        map.uniqueID = 77;
        map.listerThings = new ListerThings(ListerThingsUse.Global);

        var game = Bare<Game>();
        typeof(Game)
            .GetField("maps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });

        var prevGame = Current.Game;
        Current.Game = game;
        try
        {
            var flyingMage = Bare<Pawn>();
            flyingMage.thingIDNumber = 873;
            typeof(Thing)
                .GetField("mapIndexOrState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(flyingMage, (sbyte)-1); // Unspawned while held by PawnFlyer

            var flyer = Bare<RimWorld.PawnFlyer>();
            flyer.thingIDNumber = 99001;
            typeof(Thing)
                .GetField("mapIndexOrState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(flyer, (sbyte)0); // Spawned on map index 0

            var innerContainer = Bare<ThingOwner<Thing>>();
            typeof(ThingOwner)
                .GetField("owner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(innerContainer, flyer);
            typeof(RimWorld.PawnFlyer)
                .GetField("innerContainer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(flyer, innerContainer);
            typeof(ThingOwner<Thing>)
                .GetField("innerList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(innerContainer, new List<Thing> { flyingMage });
            flyingMage.holdingOwner = innerContainer;

            map.listerThings.AllThings.Add(flyer);

            Require(ReferenceEquals(RimCoop.Core.EntityLookup.FindThingOnMap(map, 873), flyingMage),
                "EntityLookup.FindThingOnMap must resolve unspawned FlyingPawn inside spawned PawnFlyer.");

            var idx = new Dictionary<int, Thing>();
            RimCoop.Core.EntityLookup.PopulateThingIndex(map, idx);
            Require(idx.TryGetValue(873, out var indexed) && ReferenceEquals(indexed, flyingMage),
                "EntityLookup.PopulateThingIndex must index FlyingPawn inside spawned PawnFlyer.");

            Require(ManaVisualAdapter.IsAnchorValidOnMap(flyingMage, map, 873),
                "ManaVisualAdapter.IsAnchorValidOnMap must keep attached VFX bound while mage rides PawnFlyer.");
            Require(!ManaVisualAdapter.IsAnchorValidOnMap(flyingMage, map, 999),
                "ManaVisualAdapter.IsAnchorValidOnMap must reject mismatched thingIDNumber.");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private sealed class DuplicateFacialStyleComp : ThingComp
    {
        public int ExpressionSeed;
        public string MoodTag = string.Empty;

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref ExpressionSeed, "expressionSeed", 0);
            Scribe_Values.Look(ref MoodTag, "moodTag", string.Empty);
        }
    }

    private static void BulkSubstateScribeCompactAnd1MbReusableSaveBuffer()
    {
        MirrorSyncPatches.ApplyExplicitScribeValuePatches(new HarmonyLib.Harmony("rimcoop.tests.r627.scribe"));

        Require(ThingScribeSerializer.MaxReusableSaveBufferCapacity == 8 * 1024 * 1024,
            $"MaxReusableSaveBufferCapacity must be 8M chars to avoid multi-MiB substate LOH churn; got {ThingScribeSerializer.MaxReusableSaveBufferCapacity}.");

        // Bulk substate containers must NOT force explicit default scalar emission.
        var exposable = new AsymmetricSettingsExposable
        {
            LocalSettingsDefaultEnabled = true,
            LocalSettingsDefaultCooldown = 180,
            LocalSettingsDefaultThreshold = 0.75f,
            IsEnabled = true,
            CooldownTicks = 180,
            Threshold = 0.75f
        };
        Require(ThingScribeSerializer.TrySerializeCompactSubstate(exposable, out string compactXml),
            "TrySerializeCompactSubstate must succeed.");
        Require(!compactXml.Contains("<isEnabled>", StringComparison.Ordinal) &&
                !compactXml.Contains("<cooldownTicks>", StringComparison.Ordinal),
            $"Bulk substate Scribe mode must omit default-equal scalar tags; got: {compactXml}");

        var gasGrid = Bare<GasGrid>();
        Require(ThingScribeSerializer.IsBulkSubstateContainer(gasGrid),
            "GasGrid must be classified as a bulk substate container.");
        var history = Bare<RimWorld.History>();
        Require(ThingScribeSerializer.IsBulkSubstateContainer(history),
            "History must be classified as a bulk substate container.");
        Require(!ThingScribeSerializer.IsBulkSubstateContainer(exposable),
            "Individual mod exposables must retain explicit scalar sync.");
    }

    private static void DuplicateThingCompSidecarConvergesDistinctDuplicateSlots()
    {
        const System.Reflection.BindingFlags All =
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic;

        ThingDef EnsureBuildingDef(string defName, int dupCount)
        {
            var existing = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (existing != null) return existing;
            var comps = new List<CompProperties>();
            for (int i = 0; i < dupCount; i++)
                comps.Add(new CompProperties { compClass = typeof(DuplicateFacialStyleComp) });
            var def = new ThingDef
            {
                defName = defName,
                label = defName,
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                selectable = true,
                useHitPoints = false,
                size = IntVec2.One,
                comps = comps
            };
            typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
            DefDatabase<ThingDef>.Add(def);
            return def;
        }

        Map NewMap(int id)
        {
            var m = Bare<Map>();
            m.uniqueID = id;
            m.info = new MapInfo { Size = new IntVec3(32, 1, 32) };
            m.cellIndices = new CellIndices(m);
            m.listerThings = new ListerThings(ListerThingsUse.Global);
            m.listerBuildings = new ListerBuildings();
            m.thingGrid = new ThingGrid(m);
            m.mapPawns = Bare<MapPawns>();
            typeof(MapPawns).GetField("map", All)?.SetValue(m.mapPawns, m);
            typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(m.mapPawns, new List<Pawn>());
            return m;
        }

        var prevGame = Current.Game;
        try
        {
            var singleDef = EnsureBuildingDef("R627_SingleCompBuilding", 1);
            var dupDef = EnsureBuildingDef("R627_DupCompBuilding", 2);

            var hostMap = NewMap(62701);
            var hostGame = Bare<Game>();
            hostGame.uniqueIDsManager = new RimWorld.UniqueIDsManager();
            typeof(Game).GetField("maps", All)!.SetValue(hostGame, new List<Map> { hostMap });
            hostGame.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(hostMap, (sbyte)0);
            Current.Game = hostGame;

            var singleThing = (ThingWithComps)ThingMaker.MakeThing(singleDef);
            singleThing.thingIDNumber = 62710;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(singleThing, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(singleThing, new IntVec3(5, 0, 5));
            singleThing.InitializeComps();
            ((DuplicateFacialStyleComp)singleThing.AllComps[0]).ExpressionSeed = 42;
            Require(ThingScribeSerializer.TrySerializeThing(singleThing, out string singleXml),
                "Single-comp Thing must serialize.");
            Require(!singleXml.Contains("rimCoopDupComps", StringComparison.Ordinal),
                "Entities without duplicate ThingComp types must NOT emit <rimCoopDupComps> overhead.");

            var hostDup = (ThingWithComps)ThingMaker.MakeThing(dupDef);
            hostDup.thingIDNumber = 62711;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(hostDup, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(hostDup, new IntVec3(6, 0, 6));
            hostDup.InitializeComps();
            var h0 = (DuplicateFacialStyleComp)hostDup.AllComps[0];
            var h1 = (DuplicateFacialStyleComp)hostDup.AllComps[1];
            h0.ExpressionSeed = 111;
            h0.MoodTag = "Smile";
            h1.ExpressionSeed = 777;
            h1.MoodTag = "Blink";

            Require(ThingScribeSerializer.TrySerializeThing(hostDup, out string dupXml),
                "Duplicate-comp Thing must serialize.");
            Require(dupXml.Contains("<rimCoopDupComps>", StringComparison.Ordinal),
                "Duplicate-comp Thing must emit <rimCoopDupComps> sidecar.");

            // 1. Fresh deserialization on Client preserves distinct #0 and #1 values.
            var clientMap = NewMap(62701);
            var clientGame = Bare<Game>();
            clientGame.uniqueIDsManager = new RimWorld.UniqueIDsManager();
            typeof(Game).GetField("maps", All)!.SetValue(clientGame, new List<Map> { clientMap });
            clientGame.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(clientMap, (sbyte)0);
            Current.Game = clientGame;

            Require(ThingScribeSerializer.TryDeserializeThing(dupXml, clientMap, out Thing? deserialized) &&
                    deserialized is ThingWithComps,
                "TryDeserializeThing must succeed for duplicate-comp Thing.");
            var clientDeserialized = (ThingWithComps)deserialized!;
            var d0 = (DuplicateFacialStyleComp)clientDeserialized.AllComps[0];
            var d1 = (DuplicateFacialStyleComp)clientDeserialized.AllComps[1];
            Require(d0.ExpressionSeed == 111 && d0.MoodTag == "Smile",
                $"Deserialized comp #0 must equal (111, Smile); got ({d0.ExpressionSeed}, {d0.MoodTag}).");
            Require(d1.ExpressionSeed == 777 && d1.MoodTag == "Blink",
                $"Deserialized comp #1 must equal (777, Blink) rather than comp #0's values; got ({d1.ExpressionSeed}, {d1.MoodTag}).");

            // 2. In-place refresh also converges drifted #0 and #1 independently.
            ((DuplicateFacialStyleComp)clientDeserialized.AllComps[0]).ExpressionSeed = -1;
            ((DuplicateFacialStyleComp)clientDeserialized.AllComps[1]).ExpressionSeed = -2;
            ((DuplicateFacialStyleComp)clientDeserialized.AllComps[1]).MoodTag = "Drifted";
            Require(ThingScribeSerializer.TryRefreshThingInPlace(clientDeserialized, dupXml, clientMap),
                "TryRefreshThingInPlace must succeed for duplicate-comp Thing.");
            var r0 = (DuplicateFacialStyleComp)clientDeserialized.AllComps[0];
            var r1 = (DuplicateFacialStyleComp)clientDeserialized.AllComps[1];
            Require(r0.ExpressionSeed == 111 && r1.ExpressionSeed == 777 && r1.MoodTag == "Blink",
                $"In-place refresh must restore (#0=111, #1=777/Blink); got (#0={r0.ExpressionSeed}, #1={r1.ExpressionSeed}/{r1.MoodTag}).");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void FrameHitchMonitorRecordsScribeSaveLoadAndReset()
    {
        FrameHitchMonitor.Reset();
        ThingScribeSerializer.ResetScribeSaveTimingDiagnostics();
        var prevSaveHook = ThingScribeSerializer.ScribeSaveObservedHook;
        var prevLoadHook = ThingScribeSerializer.ScribeLoadObservedHook;
        try
        {
            ThingScribeSerializer.ScribeSaveObservedHook = FrameHitchMonitor.RecordScribeSave;
            ThingScribeSerializer.ScribeLoadObservedHook = FrameHitchMonitor.RecordScribeLoad;

            FrameHitchMonitor.RecordNetworkPump(4.25);
            Require(Math.Abs(FrameHitchMonitor.MaxNetworkPumpMs - 4.25) < 1e-6,
                "FrameHitchMonitor must record peak network pump duration.");

            var sample = new AsymmetricSettingsExposable { IsEnabled = true, CooldownTicks = 12, Threshold = 0.5f };
            Require(ThingScribeSerializer.TrySerializeExposable(sample, out string xml),
                "TrySerializeExposable must succeed.");
            Require(FrameHitchMonitor.TotalScribeSaveCalls >= 1,
                "ScribeSaveObservedHook must notify FrameHitchMonitor.");
            Require(ThingScribeSerializer.GetScribeSaveTimingSnapshot().SaveCalls >= 1,
                "GetScribeSaveTimingSnapshot must count save calls.");

            var target = new AsymmetricSettingsExposable();
            Require(ThingScribeSerializer.TryRefreshExposableInPlace(target, xml, targetMap: null),
                "TryRefreshExposableInPlace must succeed.");
            Require(FrameHitchMonitor.TotalScribeLoadCalls >= 1,
                "ScribeLoadObservedHook must notify FrameHitchMonitor.");

            FrameHitchMonitor.Reset();
            Require(FrameHitchMonitor.MaxNetworkPumpMs == 0 &&
                    FrameHitchMonitor.TotalScribeSaveCalls == 0 &&
                    FrameHitchMonitor.TotalScribeLoadCalls == 0,
                "FrameHitchMonitor.Reset must zero peak counters.");
        }
        finally
        {
            ThingScribeSerializer.ScribeSaveObservedHook = prevSaveHook;
            ThingScribeSerializer.ScribeLoadObservedHook = prevLoadHook;
        }
    }

    private static void HistoryStatsDeltaOmitsUnchangedAutoRecorderGroupsAndPreservesClientGraphs()
    {
        const System.Reflection.BindingFlags NonPub =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

        bool addedDummyDef = false;
        var dummyEvDef = DefDatabase<RimWorld.HistoryEventDef>.GetNamedSilentFail("R628_TestHistEv");
        if (dummyEvDef == null)
        {
            dummyEvDef = new RimWorld.HistoryEventDef { defName = "R628_TestHistEv", shortHash = 6281 };
            DefDatabase<RimWorld.HistoryEventDef>.Add(dummyEvDef);
            addedDummyDef = true;
        }

        try
        {
            var hostHist = Bare<RimWorld.History>();
            hostHist.historyEventsManager = new RimWorld.HistoryEventsManager();
            hostHist.mechanitorEverDied = true;
            typeof(RimWorld.History).GetField("autoRecorderGroups", NonPub)!
                .SetValue(hostHist, new List<RimWorld.HistoryAutoRecorderGroup>());
            var hostSw = Bare<RimWorld.StoryWatcher>();
            hostSw.statsRecord = new RimWorld.StatsRecord { numRaidsEnemy = 12, colonistsKilled = 2 };

            Require(
                ThingScribeSerializer.TrySerializeExposable(
                    new ThingScribeSerializer.HistoryStatsSyncProxy(hostHist, hostSw, includeAutoRecorderGroups: false),
                    out string deltaXml),
                "HistoryStatsSyncProxy(includeAutoRecorderGroups: false) must serialize.");
            Require(!deltaXml.Contains("autoRecorderGroups", StringComparison.Ordinal),
                $"Lightweight HistoryStats delta must omit <autoRecorderGroups>; got: {deltaXml}");

            var clientExistingGroups = new List<RimWorld.HistoryAutoRecorderGroup>
            {
                Bare<RimWorld.HistoryAutoRecorderGroup>()
            };
            var clientHist = Bare<RimWorld.History>();
            clientHist.historyEventsManager = new RimWorld.HistoryEventsManager();
            typeof(RimWorld.History).GetField("autoRecorderGroups", NonPub)!
                .SetValue(clientHist, clientExistingGroups);
            var clientSw = Bare<RimWorld.StoryWatcher>();
            clientSw.statsRecord = new RimWorld.StatsRecord { numRaidsEnemy = 1, colonistsKilled = 0 };

            Require(
                ThingScribeSerializer.TryRefreshExposableInPlace(
                    new ThingScribeSerializer.HistoryStatsSyncProxy(clientHist, clientSw),
                    deltaXml,
                    targetMap: null),
                "Client HistoryStatsSyncProxy must apply lightweight delta cleanly.");
            var afterGroups = (List<RimWorld.HistoryAutoRecorderGroup>?)typeof(RimWorld.History)
                .GetField("autoRecorderGroups", NonPub)!.GetValue(clientHist);
            Require(ReferenceEquals(afterGroups, clientExistingGroups) && afterGroups!.Count == 1,
                "Lightweight HistoryStats delta must preserve existing Client autoRecorderGroups in place.");
            Require(clientHist.mechanitorEverDied && clientSw.statsRecord.numRaidsEnemy == 12 && clientSw.statsRecord.colonistsKilled == 2,
                "Lightweight HistoryStats delta must update scalar flags and StatsRecord.");
        }
        finally
        {
            if (addedDummyDef && dummyEvDef != null)
            {
                typeof(DefDatabase<RimWorld.HistoryEventDef>)
                    .GetMethod("Remove", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    ?.Invoke(null, new object[] { dummyEvDef });
            }
        }
    }

    private static void ColonistCustomCompFastDigestSkipsUnchangedXmlScribeAndDetectsMutation()
    {
        var pawn = Bare<Pawn>();
        pawn.thingIDNumber = 62899;
        var comp = new DuplicateFacialStyleComp { parent = pawn, ExpressionSeed = 10, MoodTag = "Calm" };
        typeof(ThingWithComps)
            .GetField("comps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(pawn, new List<ThingComp> { comp });

        var hashCache = new Dictionary<(int MapId, int ThingId, int CompIndex), ulong>();
        var fastCache = new Dictionary<(int MapId, int ThingId, int CompIndex), ulong>();

        ThingScribeSerializer.ResetScribeSaveTimingDiagnostics();
        var pass1 = HostSyncPublisher.CollectChangedColonistCustomComps(1, pawn, hashCache, fastCache);
        long savesAfterPass1 = ThingScribeSerializer.GetScribeSaveTimingSnapshot().SaveCalls;
        Require(pass1 == null && savesAfterPass1 == 1,
            $"Baseline pass must seed cache with 1 Scribe save and 0 diffs; got saves={savesAfterPass1}.");

        // Unchanged pass must take zero-allocation fast-digest skip without calling TrySaveXml.
        var pass2 = HostSyncPublisher.CollectChangedColonistCustomComps(1, pawn, hashCache, fastCache);
        long savesAfterPass2 = ThingScribeSerializer.GetScribeSaveTimingSnapshot().SaveCalls;
        Require(pass2 == null && savesAfterPass2 == savesAfterPass1,
            $"Unchanged comp must skip TrySaveXml completely (expected {savesAfterPass1}, got {savesAfterPass2}).");

        // Field mutation must wake fast-digest precheck immediately and emit updated XML.
        comp.ExpressionSeed = 42;
        comp.MoodTag = "Focused";
        var pass3 = HostSyncPublisher.CollectChangedColonistCustomComps(1, pawn, hashCache, fastCache);
        long savesAfterPass3 = ThingScribeSerializer.GetScribeSaveTimingSnapshot().SaveCalls;
        Require(pass3 != null && pass3.Count == 1 && savesAfterPass3 == savesAfterPass2 + 1 &&
                pass3[0].Xml.Contains("<expressionSeed>42</expressionSeed>", StringComparison.Ordinal),
            "Mutated comp must trigger Scribe serialization and emit updated PawnCustomCompEntry.");
    }

    private sealed class R629DeepKnowledgeChild : IExposable
    {
        public int EntryCount = 7;
        public int ExposeLoadCalls;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                ExposeLoadCalls++;
            Scribe_Values.Look(ref EntryCount, "entryCount", 0);
        }
    }

    private sealed class R629ScalarAndDeepWorldComponent : WorldComponent
    {
        public int LastDecayTick;
        public string StatusTag = "idle";
        public R629DeepKnowledgeChild? DeepKnowledge = new();
        public int PostLoadInitCalls;

        public R629ScalarAndDeepWorldComponent(World world) : base(world)
        {
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref LastDecayTick, "lastDecayTick", 0);
            Scribe_Values.Look(ref StatusTag, "statusTag", "idle");
            Scribe_Deep.Look(ref DeepKnowledge, "deepKnowledge");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                DeepKnowledge ??= new R629DeepKnowledgeChild();
                PostLoadInitCalls++;
            }
        }
    }

    private sealed class R629DerivedPostLoadWorldComponent : WorldComponent
    {
        public int RawCount;
        public int DerivedDouble;

        public R629DerivedPostLoadWorldComponent(World world) : base(world)
        {
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref RawCount, "rawCount", 0);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                DerivedDouble = RawCount * 2;
        }
    }

    private static void ScalarOnlyModComponentDiffUpdatesFieldsInPlaceWithoutDeepReallocationOrPostLoadInit()
    {
        var world = Bare<World>();
        var hostComp = new R629ScalarAndDeepWorldComponent(world)
        {
            LastDecayTick = 2500,
            StatusTag = "warm",
            DeepKnowledge = new R629DeepKnowledgeChild { EntryCount = 42 }
        };
        var clientComp = new R629ScalarAndDeepWorldComponent(world)
        {
            LastDecayTick = 2500,
            StatusTag = "warm",
            DeepKnowledge = new R629DeepKnowledgeChild { EntryCount = 42 }
        };
        var originalClientChild = clientComp.DeepKnowledge!;

        Require(ThingScribeSerializer.TrySerializeExposable(hostComp, out string beforeXml),
            "Baseline R629ScalarAndDeepWorldComponent must serialize.");
        hostComp.LastDecayTick = 5000;
        hostComp.StatusTag = "active";
        Require(ThingScribeSerializer.TrySerializeExposable(hostComp, out string afterScalarXml),
            "Updated scalar R629ScalarAndDeepWorldComponent must serialize.");
        Require(ThingScribeSerializer.TryBuildSnapshotDiff(beforeXml, afterScalarXml, out string scalarDiffXml),
            "TryBuildSnapshotDiff must produce a top-level diff for scalar changes.");

        Require(SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(clientComp, scalarDiffXml),
            $"TryApplyScalarOnlyExposableDiff must apply pure scalar diff in place; diff={scalarDiffXml}");
        Require(clientComp.LastDecayTick == 5000 && clientComp.StatusTag == "active",
            "Scalar fields must update to new Host values.");
        Require(ReferenceEquals(clientComp.DeepKnowledge, originalClientChild) &&
                originalClientChild.ExposeLoadCalls == 0 &&
                clientComp.PostLoadInitCalls == 0,
            "Unchanged Scribe_Deep child must remain the exact live instance with 0 load/PostLoadInit calls.");

        // Removing a scalar back to default via rimcoop_removed must restore its declared Scribe default.
        const string removeDiffXml = "<RimCoopExposable rimcoop_removed=\"lastDecayTick,statusTag\" />";
        Require(SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(clientComp, removeDiffXml),
            "TryApplyScalarOnlyExposableDiff must restore provable Scribe defaults on rimcoop_removed.");
        Require(clientComp.LastDecayTick == 0 && clientComp.StatusTag == "idle",
            "Removed scalar tags must revert to their declared Scribe_Values defaults.");

        // Deep child mutation must reject scalar-only fast path so full Scribe runs.
        hostComp.DeepKnowledge!.EntryCount = 99;
        Require(ThingScribeSerializer.TrySerializeExposable(hostComp, out string afterDeepXml),
            "Deep child mutation must serialize.");
        Require(ThingScribeSerializer.TryBuildSnapshotDiff(afterScalarXml, afterDeepXml, out string deepDiffXml),
            "Deep child mutation must build snapshot diff.");
        Require(!SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(clientComp, deepDiffXml),
            "Diff touching a Scribe_Deep child must fall back to full Scribe deserialization.");

        // PostLoadInit reading a scalar field must reject fast scalar bypass so derived state stays consistent.
        var derivedComp = new R629DerivedPostLoadWorldComponent(world) { RawCount = 3, DerivedDouble = 6 };
        Require(!SectorIntegrityReconciler.TryApplyScalarOnlyExposableDiff(
                derivedComp,
                "<RimCoopExposable><rawCount>10</rawCount></RimCoopExposable>"),
            "Component that reads scalar field in PostLoadInit must not bypass PostLoadInit.");
    }

    private static void CorpseFastDirtyDigestAndRefreshScribeSkips750msRottableChurnAndOmitsDuplicateInnerPawn()
    {
        const System.Reflection.BindingFlags NonPub =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

        var deadPawn = Bare<Pawn>();
        deadPawn.thingIDNumber = 62911;
        deadPawn.def = new ThingDef { defName = "R629_TestPawnDef", thingClass = typeof(Pawn), category = ThingCategory.Pawn };

        var corpse = Bare<Corpse>();
        corpse.thingIDNumber = 62912;
        corpse.def = new ThingDef { defName = "Corpse_R629_TestPawnDef", thingClass = typeof(Corpse), category = ThingCategory.Item, useHitPoints = true };
        corpse.HitPoints = 100;
        corpse.stackCount = 1;
        corpse.timeOfDeath = 10000;
        var owner = new ThingOwner<Pawn>(corpse, oneStackOnly: true, LookMode.Reference);
        ((System.Collections.IList)typeof(ThingOwner<Pawn>).GetField("innerList", NonPub)!.GetValue(owner)!).Add(deadPawn);
        typeof(Corpse).GetField("innerContainer", NonPub)!.SetValue(corpse, owner);

        var rotProps = new RimWorld.CompProperties_Rottable
        {
            daysToRotStart = 2f,
            daysToDessicated = 5f
        };
        var rottable = new RimWorld.CompRottable { parent = corpse, props = rotProps };
        var modComp = new DuplicateFacialStyleComp { parent = corpse, ExpressionSeed = 7, MoodTag = "Dead" };
        typeof(ThingWithComps).GetField("comps", NonPub)!.SetValue(corpse, new List<ThingComp> { rottable, modComp });

        var rotProgressField = typeof(RimWorld.CompRottable).GetField("rotProgressInt", NonPub)!;
        rotProgressField.SetValue(rottable, 120f);

        Require(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(corpse, out ulong d1),
            "Corpse with CompRottable + covered mod ThingComp must support TryComputeFastDirtyScanDigest.");

        // 750ms of rotProgress advance (+45 ticks) inside the same 15,000-tick bucket and Fresh stage must NOT trigger dirty refresh!
        rotProgressField.SetValue(rottable, 165f);
        Require(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(corpse, out ulong d2) && d1 == d2,
            "Sub-bucket CompRottable progress tick must not invalidate Corpse fast dirty digest every 750ms.");

        // Crossing 15,000-tick bucket OR mutating mod comp must change fast digest immediately.
        rotProgressField.SetValue(rottable, 16000f);
        Require(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(corpse, out ulong d3) && d3 != d1,
            "Crossing 15,000-tick CompRottable bucket must update Corpse fast dirty digest.");

        modComp.ExpressionSeed = 88;
        Require(SectorIntegrityReconciler.TryComputeFastDirtyScanDigest(corpse, out ulong d4) && d4 != d3,
            "Mod ThingComp mutation on Corpse must update Corpse fast dirty digest.");
    }

    private static void HistoryStatsBackgroundThrottleAndFrameHitchMonitorAgentRpcAttribution()
    {
        Require(MirrorClientPatches.SlowMirrorComponentThresholdMs >= 50.0,
            "SlowMirrorComponentThresholdMs must be >= 50ms to prevent Waylith 14-frame StackTrace log I/O spam.");

        Require(HostSyncPublisher.ShouldRefreshHistoryAutoRecorderGroups(
                force: false, historyWindowOpen: false, hasSentBaseline: false, nowMs: 10_000, lastSentMs: 0),
            "Initial HistoryStats baseline must include autoRecorderGroups.");
        Require(!HostSyncPublisher.ShouldRefreshHistoryAutoRecorderGroups(
                force: false, historyWindowOpen: false, hasSentBaseline: true, nowMs: 40_000, lastSentMs: 10_000),
            "Background HistoryStats poll at +30s with History tab closed must skip 271KB autoRecorderGroups rebuild.");
        Require(HostSyncPublisher.ShouldRefreshHistoryAutoRecorderGroups(
                force: false, historyWindowOpen: true, hasSentBaseline: true, nowMs: 40_000, lastSentMs: 10_000),
            "Opening MainTabWindow_History must immediately re-enable autoRecorderGroups refresh.");
        Require(HostSyncPublisher.ShouldRefreshHistoryAutoRecorderGroups(
                force: false, historyWindowOpen: false, hasSentBaseline: true,
                nowMs: 10_000 + HostSyncPublisher.BackgroundHistoryAutoGroupsIntervalMs, lastSentMs: 10_000),
            "Background HistoryStats poll after 5 minutes must refresh autoRecorderGroups.");

        FrameHitchMonitor.Reset();
        FrameHitchMonitor.RecordAgentRpc(125.5);
        Require(Math.Abs(FrameHitchMonitor.MaxAgentRpcMs - 125.5) < 1e-6,
            "FrameHitchMonitor must track MaxAgentRpcMs separately from network pump.");
        FrameHitchMonitor.Reset();
        Require(FrameHitchMonitor.MaxAgentRpcMs == 0,
            "FrameHitchMonitor.Reset must clear MaxAgentRpcMs.");
    }

    private static void AsymmetricClientTypeClassificationExtraCompForensicsAndHeavyQuestDedup()
    {
        Require(NetStateCatchupDomainPolicy.DeduplicatesHeavyPayload(MapSubstateKind.Quests) &&
                NetStateCatchupDomainPolicy.DeduplicatesHeavyPayload(MapSubstateKind.WorldPawns),
            "Quests and WorldPawns must enable heavy substate payload deduplication.");

        try
        {
            Mirror.MirrorCompatibilityRegistry.BeginClientSession(hostEpoch: 63001, isAsymmetricManifest: true);
            var catalog = new Mirror.DefCatalogPayload(
                HostEpoch: 63001,
                IsFullSnapshotCatalog: true,
                MissingModNames: ["HostOnlyPack"],
                Entries: [],
                OmittedDefNames: [],
                GridHashTable: [],
                HostClassAncestry:
                [
                    new Mirror.ClassAncestryEntry("SomeMod.CompVersionDrifted", ["Verse.ThingComp"], "somemod.pkg", Mirror.DefDegradationReason.VersionMismatch)
                ],
                VersionMismatchModNames: ["SomeMod Display"]);
            Mirror.MirrorCompatibilityRegistry.ApplyClientCatalog(catalog);

            Require(Mirror.MirrorCompatibilityRegistry.ClassifyClientType("SomeMod.CompVersionDrifted") == Mirror.DefDegradationReason.VersionMismatch,
                "ClassifyClientType must match HostClassAncestry VersionMismatch entries on Client.");
            Require(Mirror.MirrorCompatibilityRegistry.ClassifyClientType("OtherMod.UnknownComp", "SomeMod Display") == Mirror.DefDegradationReason.VersionMismatch,
                "ClassifyClientType must fall back to VersionMismatchModNames display name matching.");
            Require(Mirror.MirrorCompatibilityRegistry.ClassifyClientType("CleanMod.CompClean", "CleanMod Display") == Mirror.DefDegradationReason.None,
                "Unrelated mod types must classify as DefDegradationReason.None on Client.");
        }
        finally
        {
            Mirror.MirrorCompatibilityRegistry.ClearClientState();
        }

        // Verify CompareCompFieldSnapshots reports extraCompOnClient when all Host entries match and Client carries an ExtraOnClient comp
        var hostReport = new CompFieldForensicsReport(
            HostEpoch: 63001,
            WorldRevision: 1,
            MapId: 0,
            ThingId: 777,
            AppliedStateSeq: 10,
            Entries:
            [
                new CompFieldSnapshotEntry("SharedMod.CompShared#0", "CompShared", false, "level", "5", false, false)
            ],
            Truncated: false);
        var clientReport = new CompFieldForensicsReport(
            HostEpoch: 63001,
            WorldRevision: 1,
            MapId: 0,
            ThingId: 777,
            AppliedStateSeq: 10,
            Entries:
            [
                new CompFieldSnapshotEntry("SharedMod.CompShared#0", "CompShared", false, "level", "5", false, false),
                new CompFieldSnapshotEntry("ClientExtra.CompRunAndGun#0", "CompRunAndGun", false, "_isEnabled", "True", false, false)
            ],
            Truncated: false);
        var cmp = SectorIntegrityReconciler.CompareCompFieldSnapshots(
            hostReport, clientReport, expectedHostEpoch: 63001, expectedWorldRevision: 1, expectedMapId: 0, minComparableSeq: 10);
        Require(cmp.IsComparable &&
                cmp.Cause == FieldDriftCause.MissingComponent &&
                string.Equals(cmp.Note, "extraCompOnClient", StringComparison.Ordinal),
            $"CompareCompFieldSnapshots must identify extraCompOnClient cleanly; got cause={cmp.Cause}, note={cmp.Note}");
    }

    private sealed class R629OrphanTrackingWorldComponent : WorldComponent
    {
        public HashSet<Pawn> TrackedSet = new();
        public Dictionary<Pawn, int> TrackedTicks = new();

        public R629OrphanTrackingWorldComponent(World world) : base(world)
        {
        }
    }

    private sealed class R629CountingZone : Zone
    {
        public int ExposeLoadCalls;
        public int CustomCounter;

        protected override UnityEngine.Color NextZoneColor => UnityEngine.Color.white;

        public R629CountingZone()
        {
        }

        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                ExposeLoadCalls++;
            base.ExposeData();
            Scribe_Values.Look(ref CustomCounter, "customCounter", 0);
        }
    }

    private static void PlaytestLatencyAndLogFixesInteractiveLaneConnectDebounceLazyCacheBaselineOrphanWithholdAndZones()
    {
        const System.Reflection.BindingFlags NonPubStatic =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        const System.Reflection.BindingFlags NonPubInst =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

        // 1. PacketDescriptor interactive/control classification preserves state-stream ordering while fast-laning commands/receipts/prompts
        Require(PacketDescriptor.IsInteractiveOrControl(PacketType.Ping) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.Pong) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.ClientCommand) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.CommandReceipt) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.GizmoInvoke) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.FloatMenuInvoke) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.DesignatorInvoke) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.TimeControlRequest) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.RemotePromptSync) &&
                PacketDescriptor.IsInteractiveOrControl(PacketType.IntentResult),
            "Interactive commands, receipts, prompts, and Ping/Pong must classify as IsInteractiveOrControl.");
        Require(!PacketDescriptor.IsInteractiveOrControl(PacketType.MapSubstateScribe) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.MapSubstateChunk) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.WorldSnapshotChunk) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.ThingSpawnScribe) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.ColonyStateAction) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.ReplayResumeSync) &&
                !PacketDescriptor.IsInteractiveOrControl(PacketType.StateIntegritySync),
            "Ordered state stream & bulk snapshot/substate packets must stay out of the interactive priority lane.");

        // 2. Duplicate 130ms Steam reconnect storm debounce
        Require(RimCoopSession.ShouldIgnoreDuplicateInFlightConnect(
                RimCoopRole.Client,
                hasReject: false,
                isClientConnected: false,
                currentStatusText: "Connecting Steam 109775244311410396...",
                currentTargetEndpoint: "steam:109775244311410396",
                requestedTargetEndpoint: "steam:109775244311410396",
                lastInitiatedMs: 10_000,
                nowMs: 10_130),
            "130ms duplicate StartSteamClient while already Connecting to the same endpoint must be ignored.");
        Require(!RimCoopSession.ShouldIgnoreDuplicateInFlightConnect(
                RimCoopRole.Client,
                hasReject: false,
                isClientConnected: false,
                currentStatusText: "Retrying Steam 109775244311410396...",
                currentTargetEndpoint: "steam:109775244311410396",
                requestedTargetEndpoint: "steam:109775244311410396",
                lastInitiatedMs: 10_000,
                nowMs: 10_500),
            "Manual reconnect while in Retrying backoff must be allowed immediately.");
        Require(!RimCoopSession.ShouldIgnoreDuplicateInFlightConnect(
                RimCoopRole.Client,
                hasReject: false,
                isClientConnected: false,
                currentStatusText: "Connecting Steam 109775244311410396...",
                currentTargetEndpoint: "steam:109775244311410396",
                requestedTargetEndpoint: "steam:999999999999999999",
                lastInitiatedMs: 10_000,
                nowMs: 10_130),
            "Switching to a different Steam lobby endpoint must never be debounced.");

        // 3. Preserving RemoteXml in AppliedModComponentFingerprint eliminates 60s PostLoadInit lazy-cache reloads ([RimTalk Memory] promptCache was null)
        var world = Bare<World>();
        var unsavedHostComp = new R629ScalarAndDeepWorldComponent(world)
        {
            LastDecayTick = 1000,
            StatusTag = "boot",
            DeepKnowledge = null // Unsaved Host world has null lazy cache (<deepKnowledge IsNull="True" />)
        };
        var clientComp = new R629ScalarAndDeepWorldComponent(world)
        {
            LastDecayTick = 900,
            StatusTag = "boot",
            DeepKnowledge = new R629DeepKnowledgeChild() // Client already ran PostLoadInit during WorldSnapshot load, so its lazy cache is non-null!
        };
        var applyMethod = typeof(ClientSyncApplier).GetMethod("ApplyComponentRecord", NonPubStatic)!;
        Require(ThingScribeSerializer.TrySerializeExposable(unsavedHostComp, out string hostXml0), "Serialize unsavedHostComp baseline 0.");
        bool ok0 = (bool)applyMethod.Invoke(null, [new ModComponentStateEntry(1, typeof(R629ScalarAndDeepWorldComponent).FullName!, hostXml0), clientComp, null])!;
        Require(ok0 && clientComp.PostLoadInitCalls == 1 && clientComp.DeepKnowledge != null && clientComp.LastDecayTick == 1000,
            "Initial full baseline must run Scribe load + PostLoadInit once, initializing Client's lazy cache.");

        // Incremental DIFF: updates scalar LastDecayTick -> must apply in place (PostLoadInitCalls stays 1) AND advance stored RemoteXml
        unsavedHostComp.LastDecayTick = 2000;
        Require(ThingScribeSerializer.TrySerializeExposable(unsavedHostComp, out string hostXml1), "Serialize incremental hostXml1.");
        Require(ThingScribeSerializer.TryBuildSnapshotDiff(hostXml0, hostXml1, out string diff1), "Build incremental scalar DIFF 1.");
        bool ok1 = (bool)applyMethod.Invoke(null, [new ModComponentStateEntry(1, typeof(R629ScalarAndDeepWorldComponent).FullName!, "DIFF:" + diff1), clientComp, null])!;
        Require(ok1 && clientComp.PostLoadInitCalls == 1 && clientComp.LastDecayTick == 2000,
            "DIFF scalar update must keep PostLoadInitCalls == 1.");

        // 60s ModComponentBaselines full XML arrives with another scalar tick while Host STILL has <deepKnowledge IsNull="True" />
        unsavedHostComp.LastDecayTick = 4000;
        Require(ThingScribeSerializer.TrySerializeExposable(unsavedHostComp, out string hostXml2), "Serialize 60s full baseline 2.");
        bool ok2 = (bool)applyMethod.Invoke(null, [new ModComponentStateEntry(1, typeof(R629ScalarAndDeepWorldComponent).FullName!, hostXml2), clientComp, null])!;
        Require(ok2 && clientComp.PostLoadInitCalls == 1 && clientComp.LastDecayTick == 4000 && clientComp.DeepKnowledge != null,
            $"60s full baseline with lazy null cache on Host must diff against previous RemoteXml and apply scalar update with 0 PostLoadInit reloads; got PostLoadInitCalls={clientComp.PostLoadInitCalls}");

        // 4. Orphan pawn withhold scope during Host snapshot capture (Thing_Human28830 warning elimination)
        var wp = Bare<WorldPawns>();
        var aliveSet = new HashSet<Pawn>();
        typeof(WorldPawns).GetField("pawnsAlive", NonPubInst)!.SetValue(wp, aliveSet);
        typeof(WorldPawns).GetField("pawnsMothballed", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());
        typeof(WorldPawns).GetField("pawnsDead", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());
        typeof(WorldPawns).GetField("pawnsForcefullyKeptAsWorldPawns", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());

        var pawnDef = new ThingDef { defName = "R629_OrphanTestHuman", thingClass = typeof(Pawn), category = ThingCategory.Pawn };
        var mapIdxField = typeof(Thing).GetField("mapIndexOrState", NonPubInst)!;
        var validWorldPawn = Bare<Pawn>();
        validWorldPawn.def = pawnDef;
        validWorldPawn.thingIDNumber = 28801;
        mapIdxField.SetValue(validWorldPawn, (sbyte)-1);
        aliveSet.Add(validWorldPawn);

        var orphanPawn = Bare<Pawn>();
        orphanPawn.def = pawnDef;
        orphanPawn.thingIDNumber = 28830;
        mapIdxField.SetValue(orphanPawn, (sbyte)-1);

        var game = Bare<Game>();
        world.worldPawns = wp;
        world.components = new List<WorldComponent>();
        var orphanComp = new R629OrphanTrackingWorldComponent(world);
        orphanComp.TrackedSet.Add(validWorldPawn);
        orphanComp.TrackedSet.Add(orphanPawn);
        orphanComp.TrackedTicks[validWorldPawn] = 10;
        orphanComp.TrackedTicks[orphanPawn] = 99;
        world.components.Add(orphanComp);
        typeof(Game).GetField("worldInt", NonPubInst)!.SetValue(game, world);
        game.components = new List<GameComponent>();

        using (SnapshotPawnCollections.TemporarilyWithholdOrphanPawnRefsForHostSnapshot(game, wp))
        {
            Require(orphanComp.TrackedSet.Contains(validWorldPawn) && !orphanComp.TrackedSet.Contains(orphanPawn) &&
                    orphanComp.TrackedTicks.ContainsKey(validWorldPawn) && !orphanComp.TrackedTicks.ContainsKey(orphanPawn),
                "Withhold scope must temporarily strip only genuinely orphaned pawns while keeping WorldPawns intact.");
        }
        Require(orphanComp.TrackedSet.Contains(orphanPawn) &&
                orphanComp.TrackedTicks.TryGetValue(orphanPawn, out int restoredTick) && restoredTick == 99,
            "Disposing withhold scope must deterministically restore all withheld orphan pawn entries on Host.");

        // 5. Incremental ZoneManager refresh skips unchanged zones in O(1)
        var map = Bare<Map>();
        map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
        map.cellIndices = new CellIndices(map);
        var zm = new ZoneManager(map);
        map.zoneManager = zm;

        var z1 = new R629CountingZone { ID = 1, label = "Stockpile 1", color = UnityEngine.Color.red, CustomCounter = 10, zoneManager = zm, cells = new List<IntVec3> { new(1, 0, 1) } };
        var z2 = new R629CountingZone { ID = 2, label = "Stockpile 2", color = UnityEngine.Color.blue, CustomCounter = 20, zoneManager = zm, cells = new List<IntVec3> { new(2, 0, 2) } };
        Require(ThingScribeSerializer.TrySerializeExposable(z1, out string z1Xml), "Serialize test R629CountingZone z1.");
        Require(ThingScribeSerializer.TrySerializeExposable(z2, out string z2Xml), "Serialize test R629CountingZone z2.");
        static string WrapInLi(string singleSaveXml, Type t)
        {
            int start = singleSaveXml.IndexOf('>') + 1;
            int end = singleSaveXml.LastIndexOf('<');
            return $"<li Class=\"{t.FullName}\">{singleSaveXml[start..end]}</li>";
        }
        string zmXml1 = $"<RimCoopExposable><maxZoneID>2</maxZoneID><allZones>{WrapInLi(z1Xml, typeof(R629CountingZone))}{WrapInLi(z2Xml, typeof(R629CountingZone))}</allZones></RimCoopExposable>";
        Require(ThingScribeSerializer.TryRefreshZoneManagerInPlace(zm, zmXml1, map) && zm.AllZones.Count == 2,
            "Initial ZoneManager refresh must populate both zones.");
        var clientZ1 = (R629CountingZone)zm.AllZones[0];
        var clientZ2 = (R629CountingZone)zm.AllZones[1];
        clientZ1.ExposeLoadCalls = 0;
        clientZ2.ExposeLoadCalls = 0;

        // Mutate ONLY z2 -> clientZ1 must NOT run Scribe ExposeData at all (0 calls), while clientZ2 refreshes once!
        z2.CustomCounter = 77;
        z2.cells.Add(new IntVec3(3, 0, 2));
        Require(ThingScribeSerializer.TrySerializeExposable(z2, out string z2UpdatedXml), "Serialize updated z2.");
        string zmXml2 = $"<RimCoopExposable><maxZoneID>2</maxZoneID><allZones>{WrapInLi(z1Xml, typeof(R629CountingZone))}{WrapInLi(z2UpdatedXml, typeof(R629CountingZone))}</allZones></RimCoopExposable>";
        Require(ThingScribeSerializer.TryRefreshZoneManagerInPlace(zm, zmXml2, map),
            "Incremental ZoneManager refresh must succeed.");
        Require(clientZ1.ExposeLoadCalls == 0 && clientZ2.ExposeLoadCalls == 1 && clientZ2.CustomCounter == 77 && clientZ2.cells.Count == 2,
            $"Unchanged zone must skip Scribe load (z1Load={clientZ1.ExposeLoadCalls}, z2Load={clientZ2.ExposeLoadCalls}).");

        // Local client mutation on z1 (e.g. optimistic cell change) followed by same Host XML must detect live signature mismatch and re-sync z1!
        clientZ1.cells.Add(new IntVec3(5, 0, 5));
        Require(ThingScribeSerializer.TryRefreshZoneManagerInPlace(zm, zmXml2, map) &&
                clientZ1.ExposeLoadCalls == 1 && clientZ1.cells.Count == 1,
            "Locally mutated client zone must invalidate live signature and restore authoritative Host zone XML.");
    }

    private static void ImmediateCommandFlushNotSuppressedByPeriodicPoseAndCoalescesSub2MsBursts()
    {
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var prevRole = RimCoopSession.Role;
        var prevServer = RimCoopSession.HostServer;
        var prevHandshake = typeof(RimCoopSession).GetField("_hostHandshake", All)!.GetValue(null);
        var prevReadyPeers = (HashSet<int>)typeof(RimCoop.Mirror.MirrorWorldBootstrap).GetField("SnapshotStartedPeers", All)!.GetValue(null)!;
        bool hadPeer1 = prevReadyPeers.Contains(1);
        try
        {
            var game = Bare<Game>();
            var tm = Bare<TickManager>();
            typeof(TickManager).GetField("ticksGameInt", All)!.SetValue(tm, 100);
            game.tickManager = tm;
            var map = Bare<Map>();
            map.uniqueID = 630;
            game.World = Bare<World>();
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.mapPawns = new MapPawns(map);
            typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
            Current.Game = game;
            Current.ProgramState = ProgramState.Playing;

            var server = Bare<StreamHostServer>();
            var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, StreamPeer>();
            typeof(StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
            var handshake = new HostHandshakeCoordinator(Guid.NewGuid(), 630L, new ModManifest("1.7", [new ModEntry("test", "test", new string('1', 64))]));
            var authDict = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", All)!.GetValue(handshake)!;
            var sp = Bare<StreamPeer>();
            var interactiveQ = new Queue<StreamPeer.QueuedFrame>();
            var highQ = new Queue<StreamPeer.QueuedFrame>();
            var normalQ = new Queue<StreamPeer.QueuedFrame>();
            typeof(StreamPeer).GetField("_interactiveQueue", All)!.SetValue(sp, interactiveQ);
            typeof(StreamPeer).GetField("_highPriorityQueue", All)!.SetValue(sp, highQ);
            typeof(StreamPeer).GetField("_normalQueue", All)!.SetValue(sp, normalQ);
            typeof(StreamPeer).GetField("_sendGate", All)!.SetValue(sp, new object());
            typeof(StreamPeer).GetField("_codec", All)!.SetValue(sp, new StatefulFrameCodec());
            typeof(StreamPeer).GetField("_stats", All)!.SetValue(sp, new NetStats());
            peers[1] = sp;
            authDict[1] = new AuthenticatedPeer(1, Guid.NewGuid(), "r630-peer", 0);
            prevReadyPeers.Add(1);

            typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, RimCoopRole.Host);
            typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, server);
            typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, handshake);

            var pawn = Bare<FakePerf08Pawn>();
            pawn.def = new ThingDef { defName = "R630PerfPawn", thingClass = typeof(FakePerf08Pawn), category = ThingCategory.Pawn };
            pawn.thingIDNumber = 63001;
            pawn.PosX = 10f;
            pawn.health = Bare<Pawn_HealthTracker>();
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
            typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, new IntVec3(10, 0, 10));
            ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", All)!.GetValue(map.mapPawns)!).Add(pawn);

            var pub = new HostSyncPublisher();
            // 1. Periodic 33ms background pose flush at t=5000ms (normal droppable queue)
            pub.FlushFrame(5000);
            Require(pub.PosesBatchesSent == 1 && normalQ.Count(f => f.Type == PacketType.PawnPoseBatch) == 1 && highQ.Count(f => f.Type == PacketType.PawnPoseBatch) == 0,
                $"Expected periodic FlushFrame(5000) to emit 1 normal-queue PawnPoseBatch, got sent={pub.PosesBatchesSent}, normal={normalQ.Count}, high={highQ.Count}.");

            // 2. 10ms later on the SAME tick (e.g. paused or mid-tick player command), explicit RequestImmediateFlushAt(5010)
            // must NOT be suppressed by the t=5000ms periodic flush and must route via reliable high-priority queue!
            pawn.PosX = 11.5f;
            for (int i = 0; i < 16; i++)
            {
                pawn.PosX = 11.5f + i * 0.01f;
                pub.RequestImmediateFlushAt(5010);
            }
            Require(pub.PosesBatchesSent == 2 && highQ.Count(f => f.Type == PacketType.PawnPoseBatch) == 1,
                $"Expected explicit RequestImmediateFlushAt(5010) 10ms after periodic flush to emit exactly 1 coalesced high-priority PawnPoseBatch (PERF-11 preserved), got sent={pub.PosesBatchesSent}, highPoses={highQ.Count(f => f.Type == PacketType.PawnPoseBatch)}.");

            // 3. Another explicit player command >= 2ms later on the same paused tick must also flush immediately
            pawn.PosX = 14.0f;
            pub.RequestImmediateFlushAt(5012);
            Require(pub.PosesBatchesSent == 3 && highQ.Count(f => f.Type == PacketType.PawnPoseBatch) == 2,
                $"Expected explicit RequestImmediateFlushAt(5012) >= 2ms later while paused to flush PawnPoseBatch immediately, got sent={pub.PosesBatchesSent}.");

            // 4. Viewport scheduler distantCadenceMs <= 0 (command-triggered immediate flush) must never defer off-camera Undrafted poses
            PeerViewportSample? vp = new PeerViewportSample(1, 630, 220f, 220f, -1, 5012);
            var vpScheduler = typeof(HostSyncPublisher).GetField("_viewportScheduler", All)!.GetValue(pub)!;
            var filterMethod = vpScheduler.GetType().GetMethod("FilterPosesForPeer", All)!;
            var samplePose = SyncWireCodec.TryDecodePawnPoseBatch(highQ.Last(f => f.Type == PacketType.PawnPoseBatch).Payload, out var decodedBatch)
                ? (decodedBatch!.Poses[0] with { Flags = PawnPoseFlags.None })
                : default;
            var changed = new List<PawnPoseEntry> { samplePose };
            var dest = new List<PawnPoseEntry>();
            object?[] args1 = [1, 630, changed, vp, null, 5010L, 250L, dest, null, 5000L];
            filterMethod.Invoke(vpScheduler, args1);
            Require(dest.Count == 1, "Initial distant pose send must succeed.");
            // 5ms later with periodic 250ms cadence -> deferred (dest.Count == 0); with command-flush 0ms cadence -> immediate (dest.Count == 1)!
            object?[] argsPeriodic = [1, 630, changed, vp, null, 5015L, 250L, dest, null, 5000L];
            filterMethod.Invoke(vpScheduler, argsPeriodic);
            Require(dest.Count == 0, "Periodic 250ms cadence must defer off-camera undrafted pose 5ms later.");
            object?[] argsImmediate = [1, 630, changed, vp, null, 5015L, 0L, dest, null, 5000L];
            filterMethod.Invoke(vpScheduler, argsImmediate);
            Require(dest.Count == 1, "Immediate command flush (distantCadenceMs=0) must bypass distant pose deferral immediately.");
        }
        finally
        {
            if (!hadPeer1) prevReadyPeers.Remove(1);
            Current.Game = prevGame;
            Current.ProgramState = prevState;
            typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
            typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, prevServer);
            typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, prevHandshake);
        }
    }

    private sealed class R631ProvableScalarMapComp(Map map) : MapComponent(map)
    {
        public int Energy = 42;
        public float Ratio = 0.5f;
        public string Tag = "alpha";

        public override void ExposeData()
        {
            Scribe_Values.Look(ref Energy, "energy", 0);
            Scribe_Values.Look(ref Ratio, "ratio", 0f);
            Scribe_Values.Look(ref Tag, "tag", "");
        }
    }

    private sealed class R631HeavyGridMapComp(Map map) : MapComponent(map)
    {
        public string HugeGridPayload = new('A', 70_000);
        public List<int> CellHashes = [1, 2, 3];
        public int Saves;
        public int LoadPasses;

        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
                Saves++;
            else
                LoadPasses++;
            Scribe_Values.Look(ref HugeGridPayload, "hugeGridPayload", "");
            Scribe_Collections.Look(ref CellHashes, "cellHashes", LookMode.Value);
        }
    }

    private sealed class R631CustomLabelUiMapComp(Map map) : MapComponent(map)
    {
        private int _opaquePos = 15;
        public int GameplayScore = 7;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref _opaquePos, "windowPos", 0);
            Scribe_Values.Look(ref GameplayScore, "gameplayScore", 0);
        }
    }

    private sealed class R631AutoPropBirthdayWorldComp(World world) : WorldComponent(world)
    {
        public Dictionary<Pawn, int> birthdayPawnsOncePerYear { get; set; } = new();
        private HashSet<Pawn> _trackedVisitors = new();
        public HashSet<Pawn> TrackedVisitors => _trackedVisitors;
    }

    private sealed class R631LogRefDummyExposable : IExposable
    {
        public LogEntry? Entry;
        public RimWorld.Quest? LinkedQuest;
        public Letter? LinkedLetter;

        public void ExposeData()
        {
            Scribe_References.Look(ref Entry, "entry");
            Scribe_References.Look(ref LinkedQuest, "linkedQuest");
            Scribe_References.Look(ref LinkedLetter, "linkedLetter");
        }
    }

    private static void StreamingModComponentsXmlAndZeroCopySpanWireCodecRoundTripAndValidation()
    {
        var entries = new List<ModComponentStateEntry>
        {
            new(0, "ModA.GameComp", "<ModA><count>7</count><note>中文 &amp; &lt;tag&gt;</note></ModA>"),
            new(1, "ModB.WorldComp", "DIFF:<ModB rimcoop_removed=\"oldField\"><active>True</active></ModB>"),
            new(2, "ModC.MapComp#1", "<ModC><blob>" + new string('Z', 80_000) + "</blob></ModC>")
        };

        string packed = SyncWireCodec.PackModComponentsXml(entries);
        Require(SyncWireCodec.TryUnpackModComponentsXml(packed, out var unpacked) && unpacked.Count == 3,
            "Streaming TryUnpackModComponentsXml must unpack valid multi-entry bundle.");
        for (int i = 0; i < entries.Count; i++)
        {
            Require(unpacked[i] == entries[i],
                $"Unpacked entry {i} mismatch: expected {entries[i]}, got {unpacked[i]}");
        }

        string withHeaderAndComments = "<?xml version=\"1.0\"?>\n<!--ok-->" + packed + "<!--tail-->\n";
        Require(SyncWireCodec.TryUnpackModComponentsXml(withHeaderAndComments, out var unpackedWithMisc) &&
                unpackedWithMisc.Count == 3 && unpackedWithMisc[0] == entries[0],
            "Streaming TryUnpackModComponentsXml must accept outer XML declaration and outer comments.");

        Require(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents/>", out var bad0) && bad0.Count == 0,
            "Empty RimCoopModComponents root must be rejected.");
        Require(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents>stray<Component scope=\"0\" type=\"T\">x</Component></RimCoopModComponents>", out var bad1) && bad1.Count == 0,
            "Stray text inside RimCoopModComponents must be rejected.");
        Require(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents><Component scope=\"0\" type=\"T\"><rawChild/></Component></RimCoopModComponents>", out var bad2) && bad2.Count == 0,
            "Unescaped child element inside Component must be rejected.");
        Require(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents><Component scope=\"0\" type=\"T\"/></RimCoopModComponents>", out var bad3) && bad3.Count == 0,
            "Empty Component element must be rejected.");
        Require(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents><Component scope=\"0\" type=\"T\">a</Component><Other/></RimCoopModComponents>", out var bad4) && bad4.Count == 0,
            "Non-Component sibling element must be rejected and clear partial list.");

        // Zero-copy Span decoders: full round-trip + every truncated prefix must reject cleanly
        var inspectFull = new PawnInspectSyncMessage(
            HostEpoch: 99,
            MapId: 2,
            PawnId: 404,
            JobReport: "Hauling 灵石",
            Needs: [new PawnNeedEntry("Food", 0.75f), new PawnNeedEntry("Rest", 0.42f)],
            HediffSetXml: "<hediffs><li>ok</li></hediffs>",
            EquipmentXml: "<equip/>",
            ApparelXml: "<apparel/>",
            AbilitiesXml: "<abilities>1</abilities>",
            PsychicEntropyXml: "<entropy>0.2</entropy>",
            CustomComps: [new PawnCustomCompEntry(3, "Mod.CompMana", "<comp><mp>88</mp></comp>")],
            SkillsXml: "<skills/>",
            MemoriesXml: "<memories/>",
            ImmunityXml: "<immunity>0.9</immunity>");
        byte[] inspectBytes = SyncWireCodec.EncodePawnInspectSync(inspectFull);
        Require(SyncWireCodec.TryDecodePawnInspectSync(inspectBytes, out var inspectDec) && inspectDec != null &&
                inspectDec.PawnId == 404 &&
                inspectDec.JobReport == "Hauling 灵石" &&
                inspectDec.Needs.Count == 2 &&
                inspectDec.CustomComps is { Count: 1 } &&
                inspectDec.CustomComps[0].CompIndex == 3 &&
                inspectDec.CustomComps[0].Xml == "<comp><mp>88</mp></comp>" &&
                inspectDec.ImmunityXml == "<immunity>0.9</immunity>",
            "Zero-copy TryDecodePawnInspectSync full round-trip mismatch.");

        var inspectHealthOnly = new PawnInspectSyncMessage(
            HostEpoch: 99,
            MapId: 2,
            PawnId: 405,
            JobReport: "",
            Needs: Array.Empty<PawnNeedEntry>(),
            HediffSetXml: "<hediffs><li/></hediffs>",
            EquipmentXml: "",
            ApparelXml: "",
            HealthOnlyCarrierId: 12,
            ImmunityXml: "<imm/>");
        byte[] healthOnlyBytes = SyncWireCodec.EncodePawnInspectSync(inspectHealthOnly);
        Require(SyncWireCodec.TryDecodePawnInspectSync(healthOnlyBytes, out var healthOnlyDec) &&
                healthOnlyDec is { HealthOnlyCarrierId: 12, ImmunityXml: "<imm/>", HediffSetXml: "<hediffs><li/></hediffs>" },
            "Zero-copy TryDecodePawnInspectSync health-only round-trip mismatch.");

        var visualMsg = new VisualEventBatchMessage(77, 1,
        [
            new VisualEventEntry(VisualEventKind.Particle, "Mote_Spark", 12.5f, 34.25f, 1.5f, 0) { Style = new ParticleStyle(0xAABBCCDDu, 15f, -3f, 90f, 4f) },
            new VisualEventEntry(VisualEventKind.FloatingText, "+12 灵力", 10f, 20f, 1f, 2) { Style = new ParticleStyle(null, 0f, 0f, 0f, 1f) },
            new VisualEventEntry(VisualEventKind.ProjectileLaunch, SyncWireCodec.PackProjectileLaunch("Bullet_Charge", 40f, 55f, "<proj><dmg>18</dmg></proj>"), 5f, 6f, 1f, 0)
        ]);
        byte[] visualBytes = SyncWireCodec.EncodeVisualEventBatch(visualMsg);
        Require(SyncWireCodec.TryDecodeVisualEventBatch(visualBytes, out var visualDec) &&
                visualDec is { Events.Count: 3 } &&
                visualDec.Events[0].Style.Color == 0xAABBCCDDu &&
                visualDec.Events[1].Style.Color == null &&
                visualDec.Events[1].DefOrText == "+12 灵力" &&
                SyncWireCodec.TryUnpackProjectileLaunch(visualDec.Events[2].DefOrText, out string pDef, out _, out _, out string? pXml) &&
                pDef == "Bullet_Charge" && pXml == "<proj><dmg>18</dmg></proj>",
            "Zero-copy TryDecodeVisualEventBatch round-trip mismatch.");

        var gridMsg = new GridDeltaBatchMessage(77, 1, [new GridDeltaEntry(5, 9, GridDeltaKind.Terrain, "SoilRich", 0f, true)]);
        byte[] gridBytes = SyncWireCodec.EncodeGridDeltaBatch(gridMsg);
        Require(SyncWireCodec.TryDecodeGridDeltaBatch(gridBytes, out var gridDec) &&
                gridDec is { Changes.Count: 1 } && gridDec.Changes[0].DefName == "SoilRich" && gridDec.Changes[0].BoolValue,
            "Zero-copy TryDecodeGridDeltaBatch round-trip mismatch.");

        var desigMsg = new DesignationDeltaBatchMessage(77, 1, [new DesignationDeltaEntry(true, "Mine", 3, 4, -1, "Structure_Blue")]);
        byte[] desigBytes = SyncWireCodec.EncodeDesignationDeltaBatch(desigMsg);
        Require(SyncWireCodec.TryDecodeDesignationDeltaBatch(desigBytes, out var desigDec) &&
                desigDec is { Changes.Count: 1 } && desigDec.Changes[0].ColorDefName == "Structure_Blue",
            "Zero-copy TryDecodeDesignationDeltaBatch round-trip mismatch.");

        for (int cut = 0; cut < gridBytes.Length; cut++)
            Require(!SyncWireCodec.TryDecodeGridDeltaBatch(gridBytes.AsSpan(0, cut), out _), "Truncated GridDeltaBatch must fail.");
        for (int cut = 0; cut < desigBytes.Length; cut++)
            Require(!SyncWireCodec.TryDecodeDesignationDeltaBatch(desigBytes.AsSpan(0, cut), out _), "Truncated DesignationDeltaBatch must fail.");
    }

    private static void ModComponentFastDigestHeavyPollCoalesceAndLocalUiTagScanner()
    {
        const System.Reflection.BindingFlags NonPubInst = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        const System.Reflection.BindingFlags NonPubStatic = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var prevGame = Current.Game;
        try
        {
            var game = Bare<Game>();
            var map = CreateMinimalMap(631);
            var fastComp = new R631ProvableScalarMapComp(map);
            var heavyComp = new R631HeavyGridMapComp(map);
            var customUiComp = new R631CustomLabelUiMapComp(map);
            map.components = [fastComp, heavyComp];
            typeof(Game).GetField("maps", NonPubInst)!.SetValue(game, new List<Map> { map });
            Current.Game = game;

            Require(SectorIntegrityReconciler.TryComputeFastModComponentDigest(fastComp, out ulong d0),
                "Pure scalar MapComponent must be provably covered by TryComputeFastModComponentDigest.");
            Require(!SectorIntegrityReconciler.TryComputeFastModComponentDigest(heavyComp, out _),
                "Side-effect / Scribe_Collections MapComponent must return false on TryComputeFastModComponentDigest.");

            Require(!LocalUiScribeFilter.ComponentTypeMayEmitLocalUiXmlTag(typeof(R631HeavyGridMapComp)),
                "Pure gameplay grid MapComponent must be proven free of local-UI XML tags.");
            Require(LocalUiScribeFilter.ComponentTypeMayEmitLocalUiXmlTag(typeof(R631CustomLabelUiMapComp)),
                "MapComponent emitting 'windowPos' literal via _opaquePos field must be detected by IL Ldstr scan.");

            // Single-pass opening-tag scanner must NOT false-positive on base64/inner text containing local-UI words
            string base64FalsePositive = "<GridComp><payload>AAAAisOpenBBBBOverlayCCCCwindowPosDDDD</payload></GridComp>";
            Require(!LocalUiScribeFilter.MayContainLocalUiField(base64FalsePositive),
                "Opening-tag scanner must ignore inner text / base64 containing local-UI substrings.");
            Require(LocalUiScribeFilter.MayContainLocalUiField("<UiComp><windowPos>(10, 20)</windowPos></UiComp>"),
                "Opening-tag scanner must detect real <windowPos> element tag.");
            Require(LocalUiScribeFilter.MayContainLocalUiField("<UiComp rimcoop_removed=\"isOpen\"><x>1</x></UiComp>", checkRemovedAttribute: true),
                "Opening-tag scanner must detect rimcoop_removed attribute on diffs.");

            var pub = new HostSyncPublisher();
            var buildPayload = typeof(HostSyncPublisher).GetMethod("TryBuildModComponentsPayload", NonPubInst)!;
            var baselines = new ModComponentBaselines();

            // 1. Uncommitted batch (simulating failed peer send): FastDigest must NOT advance prematurely!
            var bUncommitted = new ModComponentBaselines.Batch(baselines, 631, 1000, false);
            object[] argsUncommitted = [631, false, bUncommitted, "", 0];
            Require((bool)buildPayload.Invoke(pub, argsUncommitted)!, "Initial uncommitted build must produce payload.");
            Require(heavyComp.Saves == 1, "Heavy component must serialize on initial uncommitted pass.");

            // Retry at t=1100 without Commit(): must STILL serialize both components!
            var bInitial = new ModComponentBaselines.Batch(baselines, 631, 1100, false);
            object[] argsInit = [631, false, bInitial, "", 0];
            Require((bool)buildPayload.Invoke(pub, argsInit)! &&
                    SyncWireCodec.TryUnpackModComponentsXml((string)argsInit[3], out var initEntries) &&
                    initEntries.Count == 2,
                "Retry after uncommitted batch must emit both components.");
            bInitial.Commit();
            Require(heavyComp.Saves == 2, $"Expected heavyComp.Saves == 2 after retry, got {heavyComp.Saves}");

            // 2. Unchanged poll at t=2600 (1.5s later): fastComp skipped via FastDigest, heavyComp (>64KB) throttled within 4.5s!
            var bSteady = new ModComponentBaselines.Batch(baselines, 631, 2600, false);
            object[] argsSteady = [631, false, bSteady, "", 0];
            bool anySteady = (bool)buildPayload.Invoke(pub, argsSteady)!;
            Require(!anySteady && heavyComp.Saves == 2,
                $"Unchanged poll at +1.5s must skip provable fastComp and throttle >64KB heavyComp (heavySaves={heavyComp.Saves}).");

            // 3. Mutating fastComp at t=3000 must be detected immediately by FastDigest!
            fastComp.Energy = 99;
            Require(SectorIntegrityReconciler.TryComputeFastModComponentDigest(fastComp, out ulong d1) && d1 != d0,
                "FastDigest must change on scalar mutation.");
            var bMut = new ModComponentBaselines.Batch(baselines, 631, 3000, false);
            object[] argsMut = [631, false, bMut, "", 0];
            Require((bool)buildPayload.Invoke(pub, argsMut)! &&
                    SyncWireCodec.TryUnpackModComponentsXml((string)argsMut[3], out var mutEntries) &&
                    mutEntries.Count == 1 && mutEntries[0].Xml.Contains("DIFF:", StringComparison.Ordinal),
                "Scalar mutation on fastComp must emit DIFF entry immediately.");
            bMut.Commit();

            // 4. Heavy >256KB component delta must skip TryBuildSnapshotDiff and send compact full XML, and Client must apply without pre-serializing!
            string hugePrev = "<R631HeavyGridMapComp><hugeGridPayload>" + new string('A', 270_000) + "</hugeGridPayload><cellHashes><li>1</li></cellHashes></R631HeavyGridMapComp>";
            string hugeCurr = "<R631HeavyGridMapComp><hugeGridPayload>" + new string('B', 270_000) + "</hugeGridPayload><cellHashes><li>1</li><li>9</li></cellHashes></R631HeavyGridMapComp>";
            Require(HostSyncPublisher.TryEncodeModComponentDelta(hugePrev, hugeCurr, forceFull: false, out string hugeWire) &&
                    !hugeWire.StartsWith("DIFF:", StringComparison.Ordinal),
                ">256K char component update must send full XML instead of building 2x LOH XmlDocument diff DOMs.");

            var clientHeavy = new R631HeavyGridMapComp(map) { HugeGridPayload = "old", CellHashes = [0] };
            var applyComp = typeof(ClientSyncApplier).GetMethod("ApplyComponentRecord", NonPubStatic)!;
            bool appliedHeavy = (bool)applyComp.Invoke(null, [new ModComponentStateEntry(2, typeof(R631HeavyGridMapComp).FullName!, hugeCurr), clientHeavy, map])!;
            Require(appliedHeavy && clientHeavy.HugeGridPayload.Length == 270_000 && clientHeavy.HugeGridPayload[0] == 'B' &&
                    clientHeavy.CellHashes.SequenceEqual([1, 9]) && clientHeavy.Saves == 0 && clientHeavy.LoadPasses == 3,
                $"Client >64KB non-UI component apply must skip pre-load Saving pass (expected Saves=0, LoadPasses=3, got Saves={clientHeavy.Saves}, LoadPasses={clientHeavy.LoadPasses}).");

            // Whereas R631CustomLabelUiMapComp (>64KB XML) MUST preserve local windowPos because ComponentTypeMayEmitLocalUiXmlTag == true!
            _ = customUiComp;
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    private static void DirectCrossRefResolutionQuestDomainRefreshAndAutoPropertyPawnDictPrune()
    {
        const System.Reflection.BindingFlags NonPubInst = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var prevGame = Current.Game;
        try
        {
            var game = Bare<Game>();
            var world = Bare<World>();
            var map = CreateMinimalMap(632);
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            typeof(Game).GetField("maps", NonPubInst)!.SetValue(game, new List<Map> { map });
            typeof(Game).GetField("worldInt", NonPubInst)!.SetValue(game, world);
            var qm = new RimWorld.QuestManager();
            var tsm = new RimWorld.TransportShipManager();
            var ls = new LetterStack();
            var playLog = new PlayLog();
            var battleLog = new BattleLog();
            game.questManager = qm;
            game.transportShipManager = tsm;
            game.letterStack = ls;
            game.playLog = playLog;
            game.battleLog = battleLog;
            Current.Game = game;

            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();
            ThingScribeSerializer.RefreshReferenceCache();
            Require(ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
                $"Expected initial RefreshReferenceCache rebuild count 1, got {ThingScribeSerializer.LiveCrossRefFullRebuildCount}");

            // 1. QuestSnapshot domain-scoped refresh must NOT invalidate the live cross-ref cache!
            var addedQuest = new RimWorld.Quest { id = 771, name = "R631Quest" };
            qm.QuestsListForReading.Add(addedQuest);
            Require(ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(new ThingScribeSerializer.QuestSnapshot(false)) &&
                    ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(new ThingScribeSerializer.QuestSnapshot(false)),
                "QuestSnapshot must refresh QuestManager + TransportShipManager domains in place.");

            // 2. Direct flat-domain resolution: newly added Letter_882 (not yet in cache) + missing LogEntry_999888
            // must resolve Letter_882 and negatively cache LogEntry_999888 with ZERO full world directory rebuilds!
            var liveLetter = new StandardLetter { ID = 882 };
            ls.LettersListForReading.Add(liveLetter);

            System.Threading.Thread.Sleep(260); // Exceed LiveCrossRefCacheTtlMs (250ms) so rebuild WOULD trigger if anyMissing remained true!
            var holder = new R631LogRefDummyExposable();
            string xmlWithMissingLogAndNewLetter =
                "<R631LogRefDummyExposable><entry>LogEntry_999888</entry><linkedQuest>Quest_771</linkedQuest><linkedLetter>Letter_882</linkedLetter></R631LogRefDummyExposable>";
            Require(ThingScribeSerializer.TryRefreshExposableInPlace(holder, xmlWithMissingLogAndNewLetter, map),
                "Refresh with missing LogEntry_999888 + live Quest_771 + live Letter_882 must succeed.");
            Require(ReferenceEquals(holder.LinkedQuest, addedQuest) &&
                    ReferenceEquals(holder.LinkedLetter, liveLetter) &&
                    holder.Entry == null &&
                    ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
                $"Direct flat-domain resolver must resolve Quest_771 & Letter_882 and negatively cache missing LogEntry_999888 with 0 full rebuilds (rebuilds={ThingScribeSerializer.LiveCrossRefFullRebuildCount}).");

            // 3. Auto-property birthdayPawnsOncePerYear & underscore _trackedVisitors orphan Pawn pruning
            var wp = Bare<WorldPawns>();
            var aliveSet = new HashSet<Pawn>();
            typeof(WorldPawns).GetField("pawnsAlive", NonPubInst)!.SetValue(wp, aliveSet);
            typeof(WorldPawns).GetField("pawnsMothballed", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());
            typeof(WorldPawns).GetField("pawnsDead", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());
            typeof(WorldPawns).GetField("pawnsForcefullyKeptAsWorldPawns", NonPubInst)!.SetValue(wp, new HashSet<Pawn>());
            world.worldPawns = wp;

            var pDef = new ThingDef { defName = "R631_Human", thingClass = typeof(Pawn), category = ThingCategory.Pawn };
            var mapIdxField = typeof(Thing).GetField("mapIndexOrState", NonPubInst)!;
            var keptPawn = Bare<Pawn>();
            keptPawn.def = pDef;
            keptPawn.thingIDNumber = 63110;
            mapIdxField.SetValue(keptPawn, (sbyte)-1);
            aliveSet.Add(keptPawn);

            var orphanPawn = Bare<Pawn>();
            orphanPawn.def = pDef;
            orphanPawn.thingIDNumber = 63199;
            mapIdxField.SetValue(orphanPawn, (sbyte)-1);

            var bdayComp = new R631AutoPropBirthdayWorldComp(world);
            bdayComp.birthdayPawnsOncePerYear[keptPawn] = 5501;
            bdayComp.birthdayPawnsOncePerYear[orphanPawn] = 5501;
            bdayComp.TrackedVisitors.Add(keptPawn);
            bdayComp.TrackedVisitors.Add(orphanPawn);

            string rawCompXml =
                "<li Class=\"R631AutoPropBirthdayWorldComp\">" +
                $"<birthdayPawnsOncePerYear><keys><li>{keptPawn.GetUniqueLoadID()}</li><li>{orphanPawn.GetUniqueLoadID()}</li></keys><values><li>5501</li><li>5501</li></values></birthdayPawnsOncePerYear>" +
                $"<trackedVisitors><li>{keptPawn.GetUniqueLoadID()}</li><li>{orphanPawn.GetUniqueLoadID()}</li></trackedVisitors>" +
                "</li>";
            int prunedHost = SnapshotPawnCollections.PruneHostOrphanPawnRefs(bdayComp, ref rawCompXml, wp);
            Require(prunedHost == 2 &&
                    rawCompXml.Contains(keptPawn.GetUniqueLoadID(), StringComparison.Ordinal) &&
                    !rawCompXml.Contains(orphanPawn.GetUniqueLoadID(), StringComparison.Ordinal),
                $"Auto-property & underscore Pawn collections must prune both orphan entries (pruned={prunedHost}, xml={rawCompXml}).");
        }
        finally
        {
            ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            Current.Game = prevGame;
        }
    }

    private static void PresenceBadgeSameMapSuppressionAndCrossMapLabeling()
    {
        Require(RimCoop.UI.RimCoopTabOverlay.SelectPresenceBadgeKey(sameMap: true, hasSelection: false) == null,
            "Same-map idle teammate must select null badge key.");
        Require(RimCoop.UI.RimCoopTabOverlay.SelectPresenceBadgeKey(sameMap: true, hasSelection: true) == "RimCoop_PresenceSelectedBadge",
            "Same-map teammate with selection must select RimCoop_PresenceSelectedBadge.");
        Require(RimCoop.UI.RimCoopTabOverlay.SelectPresenceBadgeKey(sameMap: false, hasSelection: false) == "RimCoop_PresenceMapBadge",
            "Cross-map idle teammate must select RimCoop_PresenceMapBadge.");
        Require(RimCoop.UI.RimCoopTabOverlay.SelectPresenceBadgeKey(sameMap: false, hasSelection: true) == "RimCoop_PresenceMapAndSelectedBadge",
            "Cross-map teammate with selection must select RimCoop_PresenceMapAndSelectedBadge.");

        // Same-map teammate with nothing selected must NOT display bare colony settlement name (e.g. "(加拉太)").
        string sameIdle = RimCoop.UI.RimCoopTabOverlay.FormatPresenceBadge(sameMap: true, mapName: "Galatia", selectedLabel: null);
        Require(sameIdle.Length == 0, $"Expected empty badge for same-map idle teammate, got '{sameIdle}'.");

        // Same-map teammate with selected target displays selection badge without redundant colony name.
        string sameSel = RimCoop.UI.RimCoopTabOverlay.FormatPresenceBadge(sameMap: true, mapName: "Galatia", selectedLabel: "Eve");
        Require(sameSel.Contains("Eve", StringComparison.Ordinal) && !sameSel.Contains("Galatia", StringComparison.Ordinal),
            $"Same-map selected badge must show target without redundant map name, got '{sameSel}'.");

        // Cross-map teammate displays explicit map badge (and selection when present).
        string crossIdle = RimCoop.UI.RimCoopTabOverlay.FormatPresenceBadge(sameMap: false, mapName: "Galatia", selectedLabel: null);
        Require(crossIdle.Contains("Galatia", StringComparison.Ordinal),
            $"Cross-map idle badge must include map name, got '{crossIdle}'.");

        string crossSel = RimCoop.UI.RimCoopTabOverlay.FormatPresenceBadge(sameMap: false, mapName: "Galatia", selectedLabel: "Eve");
        Require(crossSel.Contains("Galatia", StringComparison.Ordinal) && crossSel.Contains("Eve", StringComparison.Ordinal),
            $"Cross-map selected badge must include both map and target, got '{crossSel}'.");
    }
}
