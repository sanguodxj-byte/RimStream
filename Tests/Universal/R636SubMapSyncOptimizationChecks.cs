using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using Verse;

namespace RimCoop.UniversalTests;

internal static class R636SubMapSyncOptimizationChecks
{
    private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static T Bare<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"R636 check failed: {message}");
    }

    internal static void Run(Action<string, Action> run)
    {
        run("R636_SnapshotWireCompression_GzipRoundTripPassThroughAndBombCap", () =>
        {
            var sb = new StringBuilder(512 * 1024);
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><savegame><meta><gameVersion>1.7</gameVersion></meta><game><maps>");
            for (int i = 0; i < 4000; i++)
            {
                sb.Append("<thing Class=\"Pawn\"><def>Human</def><id>Human_").Append(10000 + i)
                  .Append("</id><pos>(").Append(i % 250).Append(", 0, ").Append((i / 250) % 250)
                  .Append(")</pos><faction>Faction_PlayerColony</faction></thing>");
            }
            sb.Append("</maps></game></savegame>");

            byte[] rawXml = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] compressed = SnapshotProtocol.CompressPayloadForWire(rawXml);
            Require(SnapshotProtocol.IsGzipWirePayload(compressed), "Large XML snapshot must compress to GZip wire payload.");
            Require(compressed.Length * 4 < rawXml.Length,
                $"Expected >4x compression on structured RimWorld XML (raw={rawXml.Length}, compressed={compressed.Length}).");

            Require(SnapshotProtocol.TryDecompressWirePayload(compressed, out byte[] restored),
                "Decompressing valid GZip wire snapshot must succeed.");
            Require(restored.AsSpan().SequenceEqual(rawXml),
                "Decompressed snapshot bytes must match original XML byte-for-byte.");

            // Uncompressed legacy/raw XML pass-through without copy
            byte[] smallRaw = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><savegame><game /></savegame>");
            Require(!SnapshotProtocol.IsGzipWirePayload(smallRaw), "Raw XML must not be misidentified as GZip.");
            Require(SnapshotProtocol.TryDecompressWirePayload(smallRaw, out byte[] passthrough) &&
                    ReferenceEquals(passthrough, smallRaw),
                "Uncompressed XML must pass through TryDecompressWirePayload without copying.");

            // Strict maxDecompressedBytes zip-bomb cap
            Require(!SnapshotProtocol.TryDecompressWirePayload(compressed, out _, maxDecompressedBytes: rawXml.Length / 2),
                "TryDecompressWirePayload must fail closed when decompressed bytes exceed maxDecompressedBytes.");
        });

        run("R636_EmptyFullCatalog_ClearsFalsePositiveAsymmetricSession", () =>
        {
            try
            {
                MirrorCompatibilityRegistry.BeginClientSession(963601L, isAsymmetricManifest: true);
                Require(MirrorCompatibilityRegistry.IsClientCompatibilityActive,
                    "Initial asymmetric handshake flag starts in waiting-for-catalog state.");

                var emptyFullCatalog = new DefCatalogPayload(
                    HostEpoch: 963601L,
                    IsFullSnapshotCatalog: true,
                    MissingModNames: Array.Empty<string>(),
                    Entries: Array.Empty<SurrogateDefEntry>(),
                    OmittedDefNames: Array.Empty<string>(),
                    GridHashTable: Array.Empty<GridHashMapping>());

                MirrorCompatibilityRegistry.ApplyClientCatalog(emptyFullCatalog);
                Require(!MirrorCompatibilityRegistry.IsClientCompatibilityActive,
                    "Empty full-snapshot catalog (0 missing/versionDiff/entries/omitted) must clear false-positive _clientAsymmetricSession.");

                // Re-verify non-empty full catalog still activates compatibility mode
                MirrorCompatibilityRegistry.BeginClientSession(963602L, isAsymmetricManifest: false);
                var realAsymCatalog = new DefCatalogPayload(
                    HostEpoch: 963602L,
                    IsFullSnapshotCatalog: true,
                    MissingModNames: new[] { "SomeMissingMod" },
                    Entries: Array.Empty<SurrogateDefEntry>(),
                    OmittedDefNames: Array.Empty<string>(),
                    GridHashTable: Array.Empty<GridHashMapping>());
                MirrorCompatibilityRegistry.ApplyClientCatalog(realAsymCatalog);
                Require(MirrorCompatibilityRegistry.IsClientCompatibilityActive,
                    "Full catalog with actual missing mods must keep IsClientCompatibilityActive enabled.");
            }
            finally
            {
                MirrorCompatibilityRegistry.ClearClientState();
            }
        });

        run("R636_GeneratingPlanetVisualLongEvent_DoesNotBlockClientCatchup", () =>
        {
            Require(
                MirrorWorldBootstrap.IsNonBlockingVisualLongEvent(
                    isLoadingMirror: false,
                    programState: ProgramState.Playing,
                    queuedEventCount: 0,
                    hasCurrentEvent: true,
                    currentDoAsynchronously: false,
                    currentHasEnumerator: true,
                    currentEventTextKey: "GeneratingPlanet"),
                "GeneratingPlanet enumerator coroutine after LoadGame completes must be classified as non-blocking.");

            Require(
                !MirrorWorldBootstrap.IsNonBlockingVisualLongEvent(
                    isLoadingMirror: true,
                    programState: ProgramState.Playing,
                    queuedEventCount: 0,
                    hasCurrentEvent: true,
                    currentDoAsynchronously: false,
                    currentHasEnumerator: true,
                    currentEventTextKey: "GeneratingPlanet"),
                "Active mirror load must always remain blocking.");

            Require(
                !MirrorWorldBootstrap.IsNonBlockingVisualLongEvent(
                    isLoadingMirror: false,
                    programState: ProgramState.Playing,
                    queuedEventCount: 1,
                    hasCurrentEvent: true,
                    currentDoAsynchronously: false,
                    currentHasEnumerator: true,
                    currentEventTextKey: "GeneratingPlanet"),
                "Any queued follow-up LongEvent must remain blocking.");

            Require(
                !MirrorWorldBootstrap.IsNonBlockingVisualLongEvent(
                    isLoadingMirror: false,
                    programState: ProgramState.Playing,
                    queuedEventCount: 0,
                    hasCurrentEvent: true,
                    currentDoAsynchronously: true,
                    currentHasEnumerator: false,
                    currentEventTextKey: "LoadingLongEvent"),
                "LoadingLongEvent must remain blocking.");
        });

        run("R636_IncrementalAddMapXmlDetectionAndTopologyGuard", () =>
        {
            byte[] incBytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><rimcoopAddMap><meta /><baseMapIds>0</baseMapIds></rimcoopAddMap>");
            byte[] fullBytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><savegame><meta /><game /></savegame>");
            Require(MirrorWorldBootstrap.IsIncrementalAddMapSnapshotXml(incBytes),
                "<rimcoopAddMap> root must be detected as incremental AddMap payload.");
            Require(!MirrorWorldBootstrap.IsIncrementalAddMapSnapshotXml(fullBytes),
                "<savegame> root must not be detected as incremental AddMap payload.");

            var baseSet = new HashSet<int>();
            var addedSet = new HashSet<int>();
            Require(ThingScribeSerializer.TryParseMapIdSetCsv("0, 2", baseSet) && baseSet.SetEquals(new[] { 0, 2 }),
                "TryParseMapIdSetCsv must parse comma-separated map IDs.");
            Require(ThingScribeSerializer.TryParseMapIdSetCsv("5", addedSet) && addedSet.SetEquals(new[] { 5 }),
                "TryParseMapIdSetCsv must parse single map ID.");

            Require(ThingScribeSerializer.DoesClientBaseMapTopologyMatch(new[] { 0, 2 }, baseSet, addedSet),
                "Exact base map ID set match must succeed.");
            Require(!ThingScribeSerializer.DoesClientBaseMapTopologyMatch(new[] { 0 }, baseSet, addedSet),
                "Missing expected base map on Client must fail topology check.");
            Require(!ThingScribeSerializer.DoesClientBaseMapTopologyMatch(new[] { 0, 2, 9 }, baseSet, addedSet),
                "Unexpected extra map on Client must fail topology check.");
            Require(!ThingScribeSerializer.DoesClientBaseMapTopologyMatch(new[] { 0, 5 }, new HashSet<int> { 0, 5 }, addedSet),
                "Already-present added map ID on Client must fail topology check.");
        });

        run("R636_IncrementalAddMapPayload_FailsClosedOnTopologyMismatchWithoutMutatingMaps", () =>
        {
            var map0 = Bare<Map>();
            map0.uniqueID = 0;
            var liveMaps = new List<Map> { map0 };

            string mismatchXml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<rimcoopAddMap>" +
                "<baseMapIds>0,1</baseMapIds>" +
                "<addedMapIds>2</addedMapIds>" +
                "<hostTick>500</hostTick>" +
                "<currentMapId>2</currentMapId>" +
                "<addedMaps />" +
                "</rimcoopAddMap>";

            bool ok = ThingScribeSerializer.TryApplyIncrementalAddMapPayload(
                Encoding.UTF8.GetBytes(mismatchXml),
                sanitizeXmlNodes: false,
                liveMaps,
                out var attached,
                out _,
                out string reason);

            Require(!ok && attached.Count == 0, "Mismatched base topology must fail closed.");
            Require(reason.Contains("base_topology_mismatch", StringComparison.Ordinal),
                $"Expected base_topology_mismatch diagnostic, got '{reason}'.");
            Require(liveMaps.Count == 1 && ReferenceEquals(liveMaps[0], map0),
                "Failed incremental payload must leave existing liveGameMaps completely untouched.");
        });

        run("R636_FullResyncSupersedesPendingIncrementalAddMap", () =>
        {
            var pendingIncField = typeof(MirrorWorldBootstrap).GetField("PendingIncrementalMapIds", AllFlags)!;
            var resyncPendingField = typeof(MirrorWorldBootstrap).GetField("_resyncPending", AllFlags)!;
            var pendingSet = (HashSet<int>)pendingIncField.GetValue(null)!;

            var cachedManifestField = typeof(RimCoopSession).GetField("_cachedLocalManifest", AllFlags)!;
            object? prevManifest = cachedManifestField.GetValue(null);
            RimCoopSession.StopAll();
            pendingSet.Clear();
            resyncPendingField.SetValue(null, false);
            try
            {
                var manifest = new RimCoop.Net.ModManifest(
                    "1.7.0",
                    new List<RimCoop.Net.ModEntry> { new("core.fixture", "Fixture Core", new string('a', 64)) },
                    new string('b', 64));
                cachedManifestField.SetValue(null, manifest);
                RimCoopSession.StartHost(0, loopbackOnly: true);
                Require(RimCoopSession.IsHost, "Expected RimCoopSession.StartHost(0) to activate Host mode.");

                MirrorWorldBootstrap.RequestIncrementalAddMapForReadyPeers(7);
                Require(pendingSet.Contains(7), "RequestIncrementalAddMapForReadyPeers must record mapId=7.");

                MirrorWorldBootstrap.ResyncAllReadyPeers();
                Require(pendingSet.Count == 0 && (bool)resyncPendingField.GetValue(null)!,
                    "ResyncAllReadyPeers must supersede and clear PendingIncrementalMapIds.");
            }
            finally
            {
                pendingSet.Clear();
                resyncPendingField.SetValue(null, false);
                RimCoopSession.StopAll();
                cachedManifestField.SetValue(null, prevManifest);
            }
        });

        run("R636_KindToDefType_CoversAllGridHashSurrogateDefKinds", () =>
        {
            foreach (SurrogateDefKind kind in Enum.GetValues<SurrogateDefKind>())
            {
                Type? mapped = MirrorSurrogateDefRegistry.KindToDefType(kind);
                Require(mapped != null && typeof(Def).IsAssignableFrom(mapped),
                    $"SurrogateDefKind.{kind} must map to a valid Def type so matching-mod grid shortHashes skip XML sanitization.");
            }
        });

        run("R637_PortalLinkSpecAndReconcilePocketMaps_KeepPocketMapParentWithoutWorldObjects", () =>
        {
            Require(ThingScribeSerializer.TryParsePortalLinkSpec("0|751234|3|760001", out int pmId, out int ptId, out int pkId, out int exId) &&
                    pmId == 0 && ptId == 751234 && pkId == 3 && exId == 760001,
                "Valid portal link spec must parse map, portal, pocket map, and exit IDs.");
            Require(ThingScribeSerializer.TryParsePortalLinkSpec("0|751234|3|-1", out pmId, out ptId, out pkId, out exId) && exId == -1,
                "Portal link spec with missing exit (-1) must remain valid.");
            Require(!ThingScribeSerializer.TryParsePortalLinkSpec("0|bad|3|1", out _, out _, out _, out _) &&
                    !ThingScribeSerializer.TryParsePortalLinkSpec("-1|1|3|1", out _, out _, out _, out _) &&
                    !ThingScribeSerializer.TryParsePortalLinkSpec("0|1|3", out _, out _, out _, out _),
                "Malformed portal link specs must fail closed.");

            // Verify ReconcilePocketMaps preserves & adds PocketMapParent residing on liveMap.info.parent
            // even when it is NOT present in WorldObjectsHolder.AllWorldObjects (vanilla PocketMapUtility & IsekaiDungeons).
            var pmp = Bare<RimWorld.Planet.PocketMapParent>();
            pmp.ID = 9001;
            var liveMap = Bare<Map>();
            liveMap.uniqueID = 5;
            liveMap.info = new MapInfo { isPocketMap = true, parent = pmp };

            var pocketMaps = new List<RimWorld.Planet.PocketMapParent>();
            int changes = ThingScribeSerializer.ReconcilePocketMaps(
                pocketMaps,
                Array.Empty<RimWorld.Planet.WorldObject>(),
                new List<Map> { liveMap });
            Require(changes == 1 && pocketMaps.Count == 1 && ReferenceEquals(pocketMaps[0], pmp),
                "ReconcilePocketMaps must keep/add live PocketMapParent from Map.info.parent even when absent from AllWorldObjects.");
        });

        run("R638_InterpolatorResetAndSnap_ClearsSamplesAndLastRenderTime", () =>
        {
            var interp = new MirrorPawnInterpolator();
            Require(interp.PushSample(42, 100, 1.0, 10f, 10f, out bool s1) && s1, "Initial sample must snap.");
            Require(interp.PushSample(42, 110, 1.1, 11f, 10f, out bool s2) && !s2, "Continuous sample must interpolate.");
            Require(interp.TrySamplePosition(42, 1.15, out float rx, out _) && rx < 11f, "Mid-window sample should trail latest.");

            // Catch-up resetAndSnap must bypass <= 3-cell smoothing, reset LastRenderTime, and still reject older hostTick.
            Require(!interp.PushSample(42, 105, 2.0, 99f, 99f, out _, resetAndSnap: true),
                "resetAndSnap must still reject out-of-order older hostTick.");
            Require(interp.PushSample(42, 120, 2.0, 12f, 10f, out bool s3, resetAndSnap: true) && s3,
                "resetAndSnap must snap even within 3 cells.");
            Require(interp.TrySamplePosition(42, 2.0, out float snappedX, out float snappedZ) &&
                    Math.Abs(snappedX - 12f) < 1e-4f && Math.Abs(snappedZ - 10f) < 1e-4f,
                $"Expected exact snapped (12, 10), got ({snappedX}, {snappedZ}).");

            // Next live sample resumes normal smooth interpolation without stale LastRenderTime lock.
            Require(interp.PushSample(42, 130, 2.1, 13f, 10f, out bool s4, resetAndSnap: false) && !s4,
                "Subsequent live sample after resetAndSnap must interpolate smoothly.");
            Require(interp.TrySamplePosition(42, 2.115, out float liveX, out _) && liveX >= 12f && liveX < 13f,
                $"Expected smooth live interpolation in [12, 13), got {liveX}.");
        });

        run("R638_TransientVisualEventsAndSupersededTickSync_Gating", () =>
        {
            VisualEventKind[] transient =
            {
                VisualEventKind.Fleck,
                VisualEventKind.Sound,
                VisualEventKind.Explosion,
                VisualEventKind.ProjectileLaunch,
                VisualEventKind.FeedbackMote,
                VisualEventKind.FloatingText,
                VisualEventKind.Particle
            };
            VisualEventKind[] stateful =
            {
                VisualEventKind.Message,
                VisualEventKind.Letter,
                VisualEventKind.WorkProgress,
                VisualEventKind.PawnAimStance,
                VisualEventKind.PawnPathDest
            };
            foreach (var k in transient)
            {
                Require(ClientSyncApplier.ShouldSkipTransientVisualEventDuringCatchup(k, isReplayingDeferred: true),
                    $"Transient kind {k} should skip during deferred catch-up.");
                Require(!ClientSyncApplier.ShouldSkipTransientVisualEventDuringCatchup(k, isReplayingDeferred: false),
                    $"Transient kind {k} must never skip during live play.");
            }
            foreach (var k in stateful)
            {
                Require(!ClientSyncApplier.ShouldSkipTransientVisualEventDuringCatchup(k, isReplayingDeferred: true),
                    $"Stateful/UI kind {k} must never skip during deferred catch-up.");
            }

            Require(MirrorWorldBootstrap.ShouldSkipSupersededTickSync(RimCoop.Net.PacketType.TickSync, 1),
                "Earlier TickSync with another TickSync still queued must skip.");
            Require(!MirrorWorldBootstrap.ShouldSkipSupersededTickSync(RimCoop.Net.PacketType.TickSync, 0),
                "Final queued TickSync must always execute in place.");
            Require(!MirrorWorldBootstrap.ShouldSkipSupersededTickSync(RimCoop.Net.PacketType.ThingSpawnScribe, 5),
                "Non-TickSync packets must never skip via TickSync coalescing.");

            Require(Math.Abs(MirrorWorldBootstrap.ComputeDeferredDrainBudgetMs(10, 0) - 6.0) < 1e-4 &&
                    Math.Abs(MirrorWorldBootstrap.ComputeDeferredDrainBudgetMs(300, 0) - 12.0) < 1e-4 &&
                    Math.Abs(MirrorWorldBootstrap.ComputeDeferredDrainBudgetMs(1200, 0) - 20.0) < 1e-4 &&
                    MirrorWorldBootstrap.ComputeDeferredDrainBudgetMs(1200, 5000) > 20.0 &&
                    MirrorWorldBootstrap.ComputeDeferredDrainBudgetMs(1200, 60000) <= 36.0,
                "ComputeDeferredDrainBudgetMs must scale cleanly and cap at 36 ms.");
        });

        run("R638_HostSyncAutoPauseStateMachine_RespectsManualPauseAndUnpause", () =>
        {
            bool autoPaused = false;
            bool userOverrode = false;
            TimeSpeed saved = TimeSpeed.Normal;

            // 1. Running Fast -> sync starts -> pauses and saves Fast.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Fast,
                ref autoPaused, ref userOverrode, ref saved, out var next);
            Require(next == TimeSpeed.Paused && autoPaused && !userOverrode && saved == TimeSpeed.Fast,
                "Sync start while running Fast must pause and remember Fast.");

            // 2. Sync ends while paused -> resumes Fast.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, false, true, true, TimeSpeed.Paused,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == TimeSpeed.Fast && !autoPaused && !userOverrode,
                "Sync end must restore saved Fast speed.");

            // 3. Already paused before sync -> never claims autoPaused, never unpauses on finish.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, true, TimeSpeed.Paused,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused, "Already-paused host must not be claimed by auto-pause.");
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, false, true, true, TimeSpeed.Paused,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused, "Sync end must keep manual pause.");

            // 4. Player manually unpauses mid-sync -> must not re-pause until sync finishes.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Superfast,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == TimeSpeed.Paused && autoPaused && saved == TimeSpeed.Superfast,
                "Sync start while Superfast must pause.");
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Normal,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused && userOverrode,
                "Manual unpause mid-sync must set userOverrode and release autoPaused.");
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Normal,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused && userOverrode,
                "Subsequent tick during same sync must not re-pause after manual override.");
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, false, true, false, TimeSpeed.Normal,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused && !userOverrode,
                "Sync completion must reset userOverrode.");

            // 5. Disabling setting mid-sync resumes saved speed.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Fast,
                ref autoPaused, ref userOverrode, ref saved, out next);
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                false, true, true, true, TimeSpeed.Paused,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == TimeSpeed.Fast && !autoPaused,
                "Disabling AutoPauseHostDuringSync mid-sync must resume saved speed.");

            // 6. Leaving Playing clears flags without changing speed.
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, true, false, TimeSpeed.Fast,
                ref autoPaused, ref userOverrode, ref saved, out next);
            MirrorWorldBootstrap.EvaluateHostSyncAutoPauseState(
                true, true, false, true, TimeSpeed.Paused,
                ref autoPaused, ref userOverrode, ref saved, out next);
            Require(next == null && !autoPaused && !userOverrode,
                "Leaving Playing must clear auto-pause tracking cleanly.");
        });
    }
}
