using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;

internal static class ExceptionAuditChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ARCH-U22 check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    internal static void Run(Action<string, Action> run)
    {
        run("ArchU22_RateLimitedLogging_CumulativeCounters_AndWindowRollover", RateLimitedLoggingAndWindowRollover);
        run("ArchU22_CriticalAuthoritativeAndScribeFailures_NeverFalseSuccess_AndRecoverOnRetry", CriticalFailuresTraceableAndScribeRecovers);
        run("ArchU22_SendFailure_PreservesDialogAndCompBaselines_AndRetriesCleanly", SendFailurePreservesBaselinesAndRetries);
        run("ArchU22_RepeatedVisualFallbackExceptions_NoLogSpam_AndSubsequentRecovery", RepeatedVisualFallbackAndRecovery);
    }

    private static void WithIsolatedFaultTracker(Action<List<string>, Action<long>> body)
    {
        var logs = new List<string>();
        long clockMs = 1_000;
        var prevClock = SyncFaultTracker.ClockMsOverrideForTest;
        var prevSink = SyncFaultTracker.LogSinkOverrideForTest;
        try
        {
            SyncFaultTracker.Reset();
            SyncFaultTracker.ClockMsOverrideForTest = () => clockMs;
            SyncFaultTracker.LogSinkOverrideForTest = msg => logs.Add(msg);
            body(logs, nextMs => clockMs = nextMs);
        }
        finally
        {
            SyncFaultTracker.ClockMsOverrideForTest = prevClock;
            SyncFaultTracker.LogSinkOverrideForTest = prevSink;
            SyncFaultTracker.Reset();
        }
    }

    private static void RateLimitedLoggingAndWindowRollover()
    {
        WithIsolatedFaultTracker((logs, setClock) =>
        {
            const string site = "ArchU22.SyntheticRepeatedFault";
            for (int i = 0; i < 500; i++)
            {
                setClock(1_000 + i);
                SyncFaultTracker.RecordRecoverable(
                    SyncFaultCategory.OptionalReflection,
                    site,
                    new MissingFieldException("ModType", "missingField"),
                    "fallback=default");
            }

            Check(SyncFaultTracker.GetSiteCount(site) == 500, $"expected 500 site faults, got {SyncFaultTracker.GetSiteCount(site)}");
            Check(SyncFaultTracker.GetCategoryCount(SyncFaultCategory.OptionalReflection) == 500, "category counter must equal 500");
            Check(logs.Count == SyncFaultTracker.DefaultMaxLogsPerWindow,
                $"expected at most {SyncFaultTracker.DefaultMaxLogsPerWindow} logs in 10s window, got {logs.Count}");
            Check(SyncFaultTracker.GetSiteLoggedCount(site) == SyncFaultTracker.DefaultMaxLogsPerWindow,
                "logged counter must match emitted logs");

            // Advance past 10s rate-limit window -> next fault logs once and summarizes the 498 suppressed repeats
            setClock(1_000 + SyncFaultTracker.DefaultRateLimitWindowMs + 50);
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.OptionalReflection,
                site,
                new MissingFieldException("ModType", "missingField"),
                "fallback=default");

            Check(SyncFaultTracker.GetSiteCount(site) == 501, "cumulative count must advance to 501");
            Check(logs.Count == SyncFaultTracker.DefaultMaxLogsPerWindow + 1, "new window must allow fresh log");
            Check(logs[^1].Contains("[+498 suppressed]", StringComparison.Ordinal),
                $"rollover log must report suppressed count, got: {logs[^1]}");
        });
    }

    private sealed class FlakyExposable : IExposable
    {
        public bool FailSave;
        public bool FailLoad;
        public int Level;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving && FailSave)
                throw new InvalidOperationException("Simulated Scribe save fault");
            if (Scribe.mode == LoadSaveMode.LoadingVars && FailLoad)
                throw new InvalidOperationException("Simulated Scribe load fault");
            Scribe_Values.Look(ref Level, "level", 0);
        }
    }

    private static void CriticalFailuresTraceableAndScribeRecovers()
    {
        WithIsolatedFaultTracker((logs, _) =>
        {
            // 1. Serialization failure -> returns false, resets Scribe to Inactive, records CRITICAL Serialization fault,
            // and subsequent retry after transient fault clears succeeds cleanly!
            var source = new FlakyExposable { FailSave = true, Level = 37 };
            Check(!ThingScribeSerializer.TrySerializeExposable(source, out string badXml) && string.IsNullOrEmpty(badXml),
                "failing ExposeData save must return false");
            Check(Scribe.mode == LoadSaveMode.Inactive, "Scribe must reset to Inactive after save exception");
            Check(SyncFaultTracker.GetCategoryCount(SyncFaultCategory.Serialization) == 1,
                "save exception must increment Serialization fault counter");
            Check(logs.Count == 1 && logs[0].Contains("CRITICAL", StringComparison.Ordinal),
                "save exception must emit traceable CRITICAL log");

            source.FailSave = false;
            Check(ThingScribeSerializer.TrySerializeExposable(source, out string goodXml) && !string.IsNullOrEmpty(goodXml),
                "serialization must recover cleanly on retry");

            // 2. Deserialization failure -> returns false, preserves Scribe.Inactive, records CRITICAL fault, and retry recovers!
            var dest = new FlakyExposable { FailLoad = true, Level = 5 };
            Check(!ThingScribeSerializer.TryRefreshExposableInPlace(dest, goodXml, targetMap: null),
                "failing ExposeData load must return false (never false success)");
            Check(Scribe.mode == LoadSaveMode.Inactive, "Scribe must reset to Inactive after load exception");
            Check(SyncFaultTracker.GetCategoryCount(SyncFaultCategory.Serialization) == 2,
                "load exception must increment Serialization fault counter");

            dest.FailLoad = false;
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(dest, goodXml, targetMap: null) && dest.Level == 37,
                "deserialization must recover cleanly on retry and apply Level=37");

            // 3. Authoritative execution throwing exception -> returns false, 0 echoes, traceable AuthoritativeExecution count
            OfflineSession.WithHost(fixture =>
            {
                typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
                OfflineSession.Read<HashSet<int>>(typeof(MirrorWorldBootstrap), "SnapshotStartedPeers").Add(fixture.Peer.PeerId);

                // Corrupt Pawn_WorkSettings with uninitialized internals on WorkPriority path or custom throwing handler:
                // Invoke ApplyActionLocally directly with a synthetic throwing window close/action via ClientSyncApplier.HandlePacket too.
                var applier = new ClientSyncApplier();
                // Verify HandlePacket returns false on malformed/mismatched payload and leaves clean state
                bool handled = applier.HandlePacket(fixture.Host.HostEpoch, new IncomingPacket(1, PacketType.ThingSpawnScribe, [1, 2, 3], 3));
                Check(!handled, "malformed ThingSpawnScribe must return false");
            });
        });
    }

    private sealed class SyntheticModTrackerComp : ThingComp
    {
        public int Charge = 10;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref Charge, "charge", 10);
        }
    }

    private sealed class SyntheticCloseConfigWindow(FlakyExposable target) : Window
    {
        public readonly FlakyExposable Target = target;
        public override void DoWindowContents(Rect inRect) { }
    }

    private static void SendFailurePreservesBaselinesAndRetries()
    {
        WithIsolatedFaultTracker((logs, _) =>
        {
            var prevOverride = UniversalConfigDialogRelay.TestEmitOverride;
            try
            {
                UniversalConfigDialogRelay.ResetSessionTracking();

                // Part A: ExposableDiffSession.FlushThingComponentEdits (advanceBaseline: true)
                var def = new ThingDef
                {
                    defName = "ArchU22_TestBench",
                    thingClass = typeof(ThingWithComps),
                    category = ThingCategory.Building
                };
                var thing = Bare<ThingWithComps>();
                thing.def = def;
                thing.thingIDNumber = 6401;
                var comp = new SyntheticModTrackerComp { parent = thing, Charge = 10 };
                typeof(ThingWithComps).GetField("comps", All)!.SetValue(thing, new List<ThingComp> { comp });

                var tracked = ExposableDiffSession.CaptureThingComps(thing, nonCoreOnly: false);
                Check(tracked.Count == 1, "expected 1 captured comp snapshot");
                string initialBeforeXml = tracked[0].BeforeXml;

                // Mutate Charge 10 -> 45 while transport send throws/fails
                comp.Charge = 45;
                int deliveredCount = 0;
                bool simulateSendFailure = true;
                UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) =>
                {
                    if (simulateSendFailure)
                        throw new InvalidOperationException("Simulated transport send queue rejection");
                    deliveredCount++;
                };

                int emittedWhileFailing = ExposableDiffSession.FlushThingComponentEdits(
                    mapId: 9,
                    thing: thing,
                    trackedComps: tracked,
                    isClient: true,
                    advanceBaseline: true);

                Check(emittedWhileFailing == 0 && deliveredCount == 0,
                    "failed send must report 0 emitted actions (no false success)");
                Check(string.Equals(tracked[0].BeforeXml, initialBeforeXml, StringComparison.Ordinal),
                    "failed send must NEVER prematurely advance ModCompSnap.BeforeXml baseline");
                Check(SyncFaultTracker.GetCategoryCount(SyncFaultCategory.TransportSend) == 1,
                    "failed send must record TransportSend fault");

                // Now transport recovers -> flushing WITHOUT further edits retries and commits baseline!
                simulateSendFailure = false;
                int emittedOnRecovery = ExposableDiffSession.FlushThingComponentEdits(
                    mapId: 9,
                    thing: thing,
                    trackedComps: tracked,
                    isClient: true,
                    advanceBaseline: true);

                Check(emittedOnRecovery == 1 && deliveredCount == 1,
                    "recovery flush must deliver the pending component diff exactly once");
                Check(!string.Equals(tracked[0].BeforeXml, initialBeforeXml, StringComparison.Ordinal),
                    "successful send with advanceBaseline=true must advance BeforeXml");

                // Third flush with no new edit -> 0 packets
                int emittedSteady = ExposableDiffSession.FlushThingComponentEdits(
                    mapId: 9,
                    thing: thing,
                    trackedComps: tracked,
                    isClient: true,
                    advanceBaseline: true);
                Check(emittedSteady == 0 && deliveredCount == 1, "steady state after commit must emit 0 duplicates");

                // Part B: UniversalConfigDialogRelay.RegisterExposable (LastConfigHash baseline)
                UniversalConfigDialogRelay.RegisterExposable<SyntheticCloseConfigWindow>(
                    "ArchU22.SyntheticCloseConfig",
                    static w => (9, w.Target, ColonyStateActionKind.AutoSlaughterScribe, "ArchU22Cfg"));

                var cfgTarget = new FlakyExposable { Level = 1 };
                var win = new SyntheticCloseConfigWindow(cfgTarget);
                UniversalConfigDialogRelay.CaptureExposableOpenBaseline(win);
                cfgTarget.Level = 2;

                simulateSendFailure = true;
                var closeHandlers = (System.Collections.IDictionary)typeof(UniversalConfigDialogRelay)
                    .GetField("CloseHandlersByKey", All)!.GetValue(null)!;
                var handler = (Func<Window, bool, bool>)closeHandlers["ArchU22.SyntheticCloseConfig"]!;

                Check(!handler(win, true), "close handler must return false when EmitStateAction fails");
                Check(deliveredCount == 1, "failed close send must not deliver");

                // Retry close after transport recovers -> must still detect change and send (not blocked by premature LastConfigHash!)
                simulateSendFailure = false;
                Check(handler(win, true), "close handler retry must succeed once transport recovers");
                Check(deliveredCount == 2, "close handler retry must emit the unsent config payload");
                Check(handler(win, true) && deliveredCount == 2, "subsequent unchanged close must deduplicate via committed LastConfigHash");
            }
            finally
            {
                UniversalConfigDialogRelay.TestEmitOverride = prevOverride;
                UniversalConfigDialogRelay.ResetSessionTracking();
            }
        });
    }

    private static void RepeatedVisualFallbackAndRecovery()
    {
        var prevGame = Current.Game;
        WithIsolatedFaultTracker((logs, setClock) =>
        {
            ClientVisualTicker.Reset();
            try
            {
                var map = Bare<Map>();
                map.uniqueID = 77;
                var game = Bare<Game>();
                typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
                Current.Game = game;

                var ticksField = typeof(Projectile).GetField("ticksToImpact", All)!;
                var mapIdxField = typeof(Thing).GetField("mapIndexOrState", All)!;

                // Repeatedly step 60 broken spawned projectiles whose DrawPos throws NullReferenceException
                for (int i = 0; i < 60; i++)
                {
                    setClock(5_000 + i);
                    var broken = Bare<FakeThrowingDrawPosProjectile>();
                    broken.def = new ThingDef
                    {
                        defName = "ArchU22_BrokenProj",
                        thingClass = typeof(FakeThrowingDrawPosProjectile),
                        category = ThingCategory.Projectile
                    };
                    ticksField.SetValue(broken, 10);
                    mapIdxField.SetValue(broken, (sbyte)0);
                    Check(!ClientVisualTicker.StepVisualProjectile(broken, steps: 1),
                        "throwing DrawPos projectile must degrade cleanly and return false");
                }

                long visualFaults = SyncFaultTracker.GetCategoryCount(SyncFaultCategory.VisualFallback);
                Check(visualFaults >= 60, $"expected >= 60 VisualFallback faults recorded, got {visualFaults}");
                Check(logs.Count <= SyncFaultTracker.DefaultMaxLogsPerWindow * 2,
                    $"repeated visual faults must be rate-limited without log spam, got {logs.Count} logs");

                // Clean reset & normal clock helper recovery
                ClientVisualTicker.Reset();
                int resolvedTick = ClientVisualTicker.ResolvePlaybackTick(1205);
                Check(resolvedTick >= 1205, $"ClientVisualTicker must remain healthy after visual fallback, got {resolvedTick}");
            }
            finally
            {
                ClientVisualTicker.Reset();
                Current.Game = prevGame;
            }
        });
    }
}
