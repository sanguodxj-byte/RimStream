using System.Runtime.CompilerServices;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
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
}
