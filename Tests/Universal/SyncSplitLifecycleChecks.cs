using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class SyncSplitLifecycleChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ARCH-U21 check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    internal static void Run(Action<string, Action> run)
    {
        run("ArchU21_CancelledOrRejectedColonyAction_NeverEchoesOrBroadcasts", CancelledOperationDoesNotEcho);
        run("ArchU21_ValidOperation_ExecutesExactlyOnce_AndSuppressesDuplicateEcho", ValidOperationExecutesOnce);
        run("ArchU21_CrossReferenceRecovery_AfterCacheResetAndIncrementalRegistration", CrossReferenceRecovery);
        run("ArchU21_MapSwitchAndRemoval_PrunesHostAndClientQueuesAndDeferredRefreshes", MapRemovalPrunesQueuesAndDeferrals);
        run("ArchU21_ReconnectAndSessionReset_ClearsAllSplitSyncStateCleanly", ReconnectAndSessionResetCleanup);
        run("Task4_PlaceholderAndEntityLifecycle_SingleRepresentationAndClientApplierTransition", PlaceholderAndEntityLifecycleTransition);
    }

    private sealed class SplitRelayProbeComp : ThingComp
    {
        public int Value;
        public int ExecCount;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ApplySyncedValue(int next)
        {
            ExecCount++;
            Value = next;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ApplyHostOnlyValue(int next)
        {
            ExecCount++;
            Value = next;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ApplyWithInnerBroadcast(int next)
        {
            ExecCount++;
            Value = next;
            ColonyStateSync.BroadcastColonyState(new ColonyStateActionPayload(
                RimCoopSession.HostEpoch,
                parent?.Map?.uniqueID ?? 0,
                0,
                ColonyStateActionKind.PlaySettingsToggleSync,
                0,
                next,
                "inner",
                string.Empty));
        }
    }

    private static (ThingWithComps Thing, SplitRelayProbeComp Comp) MakeSpawnedProbeThing(Map map, int thingId)
    {
        var def = new ThingDef
        {
            defName = "ArchU21_ProbeThing_" + thingId,
            thingClass = typeof(ThingWithComps),
            category = ThingCategory.Building,
            selectable = true
        };
        var thing = Bare<ThingWithComps>();
        thing.def = def;
        thing.thingIDNumber = thingId;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)0);

        var comp = new SplitRelayProbeComp { parent = thing };
        typeof(ThingWithComps).GetField("comps", All)!.SetValue(thing, new List<ThingComp> { comp });
        map.listerThings.Add(thing);
        return (thing, comp);
    }

    private static void EnsureRelayPatchedAndRegistered()
    {
        var harmony = new Harmony("rimcoop.tests.arch.u21");
        UniversalActionRelay.Initialize(harmony);
        UniversalActionRelay.Register(
            typeof(SplitRelayProbeComp),
            nameof(SplitRelayProbeComp.ApplySyncedValue),
            [typeof(int)],
            RelayMode.HostAndBroadcast,
            callGuard: static (_, args) => args is [int v] && v >= 0);
        UniversalActionRelay.Register(
            typeof(SplitRelayProbeComp),
            nameof(SplitRelayProbeComp.ApplyHostOnlyValue),
            [typeof(int)],
            RelayMode.HostOnly,
            callGuard: static (_, args) => args is [int v] && v >= 0);
        UniversalActionRelay.Register(
            typeof(SplitRelayProbeComp),
            nameof(SplitRelayProbeComp.ApplyWithInnerBroadcast),
            [typeof(int)],
            RelayMode.HostOnly);
    }

    private static byte[] BuildUniversalRelayPacket(long epoch, int mapId, ThingComp comp, MethodInfo method, RelayMode mode, int argVal)
    {
        string methodKey = UniversalRelayCodec.BuildMethodKey(method);
        var env = new RelayCallEnvelope(
            methodKey,
            mode,
            RelayArgValue.FromThingComp(mapId, comp.parent.thingIDNumber, comp.GetType().FullName!),
            [RelayArgValue.FromInt32(argVal)]);
        string packed = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        var act = new ColonyStateActionPayload(
            epoch,
            mapId,
            1,
            ColonyStateActionKind.UniversalMethodRelay,
            0,
            (int)mode,
            methodKey,
            packed);
        return ColonyStateProtocol.EncodeColonyStateAction(act);
    }

    private static void MarkPeerPublishable(int peerId)
    {
        OfflineSession.Read<HashSet<int>>(typeof(MirrorWorldBootstrap), "SnapshotStartedPeers").Add(peerId);
    }

    private static void CancelledOperationDoesNotEcho()
    {
        EnsureRelayPatchedAndRegistered();
        OfflineSession.WithHost(fixture =>
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            fixture.Map.listerThings = new ListerThings(ListerThingsUse.Global);
            MarkPeerPublishable(fixture.Peer.PeerId);

            var (_, comp) = MakeSpawnedProbeThing(fixture.Map, 9101);
            var method = AccessTools.Method(typeof(SplitRelayProbeComp), nameof(SplitRelayProbeComp.ApplySyncedValue))!;

            // 1. Guard-cancelled operation (negative value rejected by callGuard) -> 0 executions, 0 echoes
            byte[] cancelledBytes = BuildUniversalRelayPacket(
                RimCoopSession.HostEpoch, fixture.Map.uniqueID, comp, method, RelayMode.HostAndBroadcast, -5);
            ColonyStateSync.HandleColonyStateOnHost(fixture.Peer.PeerId, cancelledBytes);
            Check(comp.ExecCount == 0 && comp.Value == 0, "guard-cancelled operation must not execute on host");
            Check(fixture.Queue.Count == 0, "guard-cancelled operation must never echo to clients");

            // 2. Missing-target operation (unknown thingId) -> 0 executions, 0 echoes
            var missingAct = new ColonyStateActionPayload(
                RimCoopSession.HostEpoch,
                fixture.Map.uniqueID,
                2,
                ColonyStateActionKind.HoldingPlatformSettings,
                999999,
                1,
                string.Empty,
                string.Empty);
            ColonyStateSync.HandleColonyStateOnHost(
                fixture.Peer.PeerId,
                ColonyStateProtocol.EncodeColonyStateAction(missingAct));
            Check(fixture.Queue.Count == 0, "missing-target rejected operation must not echo");

            // 3. Stale-epoch operation -> 0 executions, 0 echoes
            byte[] staleEpochBytes = BuildUniversalRelayPacket(
                RimCoopSession.HostEpoch + 99, fixture.Map.uniqueID, comp, method, RelayMode.HostAndBroadcast, 42);
            ColonyStateSync.HandleColonyStateOnHost(fixture.Peer.PeerId, staleEpochBytes);
            Check(comp.ExecCount == 0 && fixture.Queue.Count == 0, "stale-epoch packet must be ignored without echo");
        });
    }

    private static void ValidOperationExecutesOnce()
    {
        EnsureRelayPatchedAndRegistered();
        OfflineSession.WithHost(fixture =>
        {
            typeof(UnityData).GetField("mainThreadId", All)?.SetValue(null, Environment.CurrentManagedThreadId);
            fixture.Map.listerThings = new ListerThings(ListerThingsUse.Global);
            MarkPeerPublishable(fixture.Peer.PeerId);

            var (_, comp) = MakeSpawnedProbeThing(fixture.Map, 9102);

            // 1. HostAndBroadcast executes once on Host and emits exactly 1 broadcast echo
            var mSync = AccessTools.Method(typeof(SplitRelayProbeComp), nameof(SplitRelayProbeComp.ApplySyncedValue))!;
            ColonyStateSync.HandleColonyStateOnHost(
                fixture.Peer.PeerId,
                BuildUniversalRelayPacket(RimCoopSession.HostEpoch, fixture.Map.uniqueID, comp, mSync, RelayMode.HostAndBroadcast, 77));
            static int DrainColonyStatePackets(System.Collections.Concurrent.BlockingCollection<byte[]> q)
            {
                int count = 0;
                while (q.TryTake(out var frame))
                {
                    if (frame.Length >= FrameCodec.HeaderSize && (PacketType)frame[4] == PacketType.ColonyStateAction)
                        count++;
                }
                return count;
            }

            Check(comp.ExecCount == 1 && comp.Value == 77, $"expected 1 execution with Value=77, got count={comp.ExecCount}, val={comp.Value}");
            int syncEchoes = DrainColonyStatePackets(fixture.Queue);
            Check(syncEchoes == 1, $"expected exactly 1 ColonyStateAction broadcast echo, got {syncEchoes}");

            // 2. HostOnly executes once on Host and emits 0 echoes
            var mHostOnly = AccessTools.Method(typeof(SplitRelayProbeComp), nameof(SplitRelayProbeComp.ApplyHostOnlyValue))!;
            ColonyStateSync.HandleColonyStateOnHost(
                fixture.Peer.PeerId,
                BuildUniversalRelayPacket(RimCoopSession.HostEpoch, fixture.Map.uniqueID, comp, mHostOnly, RelayMode.HostOnly, 88));
            Check(comp.ExecCount == 2 && comp.Value == 88, "HostOnly operation must execute once on Host");
            int hostOnlyEchoes = DrainColonyStatePackets(fixture.Queue);
            Check(hostOnlyEchoes == 0, $"HostOnly operation must emit 0 ColonyStateAction echoes, got {hostOnlyEchoes}");

            // 3. Action that emits an inner broadcast during ApplyActionLocally must NOT also trigger outer echo,
            // and ShouldEchoAfterHostApply must suppress outer echo whenever broadcastsEmittedDuringApply > 0.
            var echoCandidate = new ColonyStateActionPayload(
                RimCoopSession.HostEpoch, fixture.Map.uniqueID, 1, ColonyStateActionKind.PlaySettingsToggleSync, 0, 1, string.Empty, string.Empty);
            Check(ColonyStateSync.ShouldEchoAfterHostApply(echoCandidate, 0),
                "ShouldEchoAfterHostApply must allow echo when 0 inner broadcasts occurred");
            Check(!ColonyStateSync.ShouldEchoAfterHostApply(echoCandidate, 1),
                "ShouldEchoAfterHostApply must suppress duplicate outer echo when an inner broadcast already fired");

            var mInner = AccessTools.Method(typeof(SplitRelayProbeComp), nameof(SplitRelayProbeComp.ApplyWithInnerBroadcast))!;
            ColonyStateSync.HandleColonyStateOnHost(
                fixture.Peer.PeerId,
                BuildUniversalRelayPacket(RimCoopSession.HostEpoch, fixture.Map.uniqueID, comp, mInner, RelayMode.HostAndBroadcast, 99));
            Check(comp.ExecCount == 3 && comp.Value == 99, "inner-broadcasting action must execute once");
            int innerEchoes = DrainColonyStatePackets(fixture.Queue);
            Check(innerEchoes == 1, $"inner-broadcasting action must emit only 1 ColonyStateAction packet, got {innerEchoes}");
        });
    }

    private sealed class CrossRefProbeHolder : IExposable
    {
        public Thing? Linked;
        public int Marker;

        public void ExposeData()
        {
            Scribe_Values.Look(ref Marker, "marker", 0);
            Scribe_References.Look(ref Linked, "linked");
        }
    }

    private static void CrossReferenceRecovery()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        try
        {
            ThingScribeSerializer.ResetSessionState();
            var map = Bare<Map>();
            map.uniqueID = 41;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var game = Bare<Game>();
            typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;
            Current.ProgramState = ProgramState.Playing;

            var def = new ThingDef
            {
                defName = "ArchU21_CrossRefBeacon",
                thingClass = typeof(ThingWithComps),
                category = ThingCategory.Building
            };
            var sourceTarget = Bare<ThingWithComps>();
            sourceTarget.def = def;
            sourceTarget.thingIDNumber = 7301;

            var sourceHolder = new CrossRefProbeHolder { Linked = sourceTarget, Marker = 19 };
            Check(ThingScribeSerializer.TrySerializeExposable(sourceHolder, out string xml) && !string.IsNullOrEmpty(xml),
                "TrySerializeExposable should serialize reference holder");

            // Stage A: Target is NOT yet spawned on client map -> resolves cleanly to null without corrupting Scribe state
            var clientHolder = new CrossRefProbeHolder();
            Check(ThingScribeSerializer.TryRefreshExposableInPlace(clientHolder, xml, map),
                "TryRefreshExposableInPlace should succeed with unresolved target sanitized");
            Check(clientHolder.Marker == 19 && clientHolder.Linked == null,
                "unresolved cross-reference must degrade cleanly to null");
            Check(Scribe.mode == LoadSaveMode.Inactive, "Scribe must return to Inactive after unresolved refresh");

            // Stage B: Target spawns on client map and registers incrementally -> reference recovers to exact live instance
            var clientTarget = Bare<ThingWithComps>();
            clientTarget.def = def;
            clientTarget.thingIDNumber = 7301;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(clientTarget, (sbyte)0);

            // Warm cache while empty, then test incremental RegisterLiveCrossRefObject recovery
            ThingScribeSerializer.SeedLiveCrossReferenceDirectory(map);
            Scribe.loader.crossRefs.Clear(errorIfNotEmpty: false);

            map.listerThings.Add(clientTarget);
            ThingScribeSerializer.RegisterLiveCrossRefObject(clientTarget);

            Check(ThingScribeSerializer.TryRefreshExposableInPlace(clientHolder, xml, map),
                "TryRefreshExposableInPlace should succeed after target registration");
            Check(ReferenceEquals(clientHolder.Linked, clientTarget),
                "cross-reference must recover to exact live Thing instance after incremental registration");
        }
        finally
        {
            ThingScribeSerializer.ResetSessionState();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    private static void MapRemovalPrunesQueuesAndDeferrals()
    {
        var pub = new HostSyncPublisher();
        var dummyThingA = Bare<ThingWithComps>();
        dummyThingA.thingIDNumber = 111;
        var dummyThingB = Bare<ThingWithComps>();
        dummyThingB.thingIDNumber = 222;

        var pendingSpawns = (Queue<(int MapId, Thing Thing)>)typeof(HostSyncPublisher).GetField("_pendingSpawns", All)!.GetValue(pub)!;
        var pendingRefreshes = (Queue<(int MapId, Thing Thing)>)typeof(HostSyncPublisher).GetField("_pendingRefreshes", All)!.GetValue(pub)!;
        var pendingDespawns = (Queue<ThingDespawnMessage>)typeof(HostSyncPublisher).GetField("_pendingDespawns", All)!.GetValue(pub)!;
        var particleCounts = (Dictionary<int, int>)typeof(HostSyncPublisher).GetField("_particleCounts", All)!.GetValue(pub)!;
        var pendingSubstates = (HashSet<(int MapId, MapSubstateKind Kind)>)typeof(HostSyncPublisher).GetField("_pendingMapSubstates", All)!.GetValue(pub)!;

        pendingSpawns.Enqueue((101, dummyThingA));
        pendingSpawns.Enqueue((202, dummyThingB));
        pendingRefreshes.Enqueue((101, dummyThingA));
        pendingRefreshes.Enqueue((202, dummyThingB));
        pendingDespawns.Enqueue(new ThingDespawnMessage(1, 101, 111, 0));
        pendingDespawns.Enqueue(new ThingDespawnMessage(1, 202, 222, 0));
        particleCounts[101] = 15;
        particleCounts[202] = 4;
        pendingSubstates.Add((101, MapSubstateKind.Zones));
        pendingSubstates.Add((202, MapSubstateKind.Zones));
        pub.EnqueueGridDeltaCore(101, 2, 3, GridDeltaKind.Roof, "RoofConstructed");
        pub.EnqueueGridDeltaCore(202, 4, 5, GridDeltaKind.Roof, "RoofConstructed");

        pub.NotifyMapRemoved(101);

        Check(pendingSpawns.Count == 1 && pendingSpawns.Peek().MapId == 202, "HostSyncPublisher must prune removed map from _pendingSpawns");
        Check(pendingRefreshes.Count == 1 && pendingRefreshes.Peek().MapId == 202, "HostSyncPublisher must prune removed map from _pendingRefreshes");
        Check(pendingDespawns.Count == 1 && pendingDespawns.Peek().MapId == 202, "HostSyncPublisher must prune removed map from _pendingDespawns");
        Check(!particleCounts.ContainsKey(101) && particleCounts[202] == 4, "HostSyncPublisher must prune removed map from _particleCounts");
        Check(!pendingSubstates.Contains((101, MapSubstateKind.Zones)) && pendingSubstates.Contains((202, MapSubstateKind.Zones)),
            "HostSyncPublisher must prune removed map from _pendingMapSubstates");

        var grids = pub.TakeGridDeltas();
        Check(grids != null && !grids.ContainsKey(101) && grids.ContainsKey(202),
            "HostSyncPublisher must prune removed map from _pendingGrids");

        // ClientSyncApplier map removal pruning (including deferred suppressed refreshes!)
        var applier = new ClientSyncApplier();
        var dirtyRes = (HashSet<int>)typeof(ClientSyncApplier).GetField("_dirtyResourceMapIds", All)!.GetValue(applier)!;
        var pendingWork = (IDictionary)typeof(ClientSyncApplier).GetField("_pendingWork", All)!.GetValue(applier)!;
        var deferred = (IDictionary)typeof(ClientSyncApplier).GetField("_deferredSuppressedRefreshes", All)!.GetValue(applier)!;

        dirtyRes.Add(101);
        dirtyRes.Add(202);
        pendingWork[101] = ("w1", 100L, 1);
        pendingWork[202] = ("w2", 100L, 1);

        applier.SuppressInspectRefresh(111, 5000);
        applier.SuppressInspectRefresh(222, 5000);
        var msg101 = new ThingScribeMessage(1, 101, 111, 0, 0, 0, "<thing />");
        var msg202 = new ThingScribeMessage(1, 202, 222, 0, 0, 0, "<thing />");
        deferred[111] = (msg101, (Thing?)null, (PawnInspectSyncMessage?)null);
        deferred[222] = (msg202, (Thing?)null, (PawnInspectSyncMessage?)null);

        applier.NotifyMapRemoved(101);

        Check(!dirtyRes.Contains(101) && dirtyRes.Contains(202), "ClientSyncApplier must prune removed map from _dirtyResourceMapIds");
        Check(!pendingWork.Contains(101) && pendingWork.Contains(202), "ClientSyncApplier must prune removed map from _pendingWork");
        Check(!deferred.Contains(111) && deferred.Contains(222), "ClientSyncApplier must prune removed map from _deferredSuppressedRefreshes");
        Check(applier.RefreshesDeferredDiscarded == 1, "ClientSyncApplier must increment RefreshesDeferredDiscarded for pruned map entries");
    }

    private static void ReconnectAndSessionResetCleanup()
    {
        // Dirty all 4 split subsystems with transient session artifacts
        var fakeWin = new FakeDialogPlantBrowserWindow();
        ColonyStateSync.TrackOpenChoiceLetterWindow(555, fakeWin);
        typeof(ColonyStateSync).GetField("_storageSettingsSuppressDepth", All)!.SetValue(null, 3);

        var hostPub = MirrorSyncRuntime.HostPublisher;
        var lastPoses = (IDictionary)typeof(HostSyncPublisher).GetField("_lastPawnPoses", All)!.GetValue(hostPub)!;
        lastPoses[888] = new PawnPoseEntry(888, 1, 2, 1, 2, 0, 1f, 2f, 0f, 0f, PawnPoseFlags.None);

        var clientApp = MirrorSyncRuntime.ClientApplier;
        var liveReports = (Dictionary<int, string>)typeof(ClientSyncApplier).GetField("_liveJobReports", All)!.GetValue(clientApp)!;
        liveReports[888] = "Hauling wood.";
        clientApp.SuppressInspectRefresh(888, 10_000);

        var despawnedPawn = Bare<Pawn>();
        despawnedPawn.def = new ThingDef { defName = "Human", thingClass = typeof(Pawn) };
        despawnedPawn.thingIDNumber = 888;
        ThingScribeSerializer.RememberRecentlyDespawnedPawn(despawnedPawn);

        // Trigger full session reset (as happens on disconnect / StopAll / reconnect)
        CommandSessionBridge.ResetSession();
        MirrorSyncRuntime.ResetAll();

        var openLetters = (IDictionary)typeof(ColonyStateSync).GetField("OpenChoiceLetterWindowsById", All)!.GetValue(null)!;
        int suppressDepth = (int)typeof(ColonyStateSync).GetField("_storageSettingsSuppressDepth", All)!.GetValue(null)!;
        Check(openLetters.Count == 0 && suppressDepth == 0, "ColonyStateSync.ResetSessionState must clear open choice windows and suppress depth");
        Check(lastPoses.Count == 0, "MirrorSyncRuntime.ResetAll must reset HostSyncPublisher pose baselines");
        Check(!clientApp.TryGetLiveJobReport(888, out _), "ClientSyncApplier.Reset must clear live job reports");
        var suppressMap = (IDictionary)typeof(ClientSyncApplier).GetField("_inspectSuppressUntilMs", All)!.GetValue(clientApp)!;
        Check(suppressMap.Count == 0, "ClientSyncApplier.Reset must clear inspect suppression windows");
        var recentDespawned = (IDictionary)typeof(ThingScribeSerializer).GetField("RecentlyDespawnedPawns", All)!.GetValue(null)!;
        Check(recentDespawned.Count == 0 && !ThingScribeSerializer.IsInPlaceExposableRefreshActive,
            "ThingScribeSerializer.ResetSessionState must clear RecentlyDespawnedPawns and refresh depth");
    }

    private static void PlaceholderAndEntityLifecycleTransition()
    {
        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var bindingField = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame", All)!;
        var prevBinding = bindingField.GetValue(null);
        try
        {
            RimCoop.UI.MirrorPlaceholderRenderer.ClearAll();
            MirrorCompatibilityRegistry.ClearClientState();

            var map = Bare<Map>();
            map.uniqueID = 64;
            map.info = new MapInfo { Size = new IntVec3(100, 1, 100) };
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var game = Bare<Game>();
            typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)0);

            Current.Game = game;
            Current.ProgramState = ProgramState.Playing;
            bindingField.SetValue(null, new System.WeakReference<Game>(game));

            MirrorCompatibilityRegistry.BeginClientSession(708L, isAsymmetricManifest: true);

            var applier = new ClientSyncApplier();

            // 1. Apply PlaceholderMarkerSync packet -> marker appears (ActiveCount == 1), zero Thing in ListerThings
            var wireUpsert = RimCoop.Net.PlaceholderMarkerCodec.Encode(
                new RimCoop.Net.PlaceholderMarkerBatchPayload(
                    708L, 64, 0,
                    [
                        new RimCoop.Net.PlaceholderMarkerWireEntry(
                            RimCoop.Net.PlaceholderMarkerOp.Upsert,
                            ThingId: 4401, Revision: 1UL, PosX: 20, PosZ: 30, Rot4: 0, SizeX: 2, SizeZ: 2,
                            Category: (byte)ThingCategory.Building,
                            Reason: RimCoop.Net.PlaceholderMarkerReason.MissingPackage,
                            DefName: "ModGenerator_Unknown", Label: "Unknown Gen", SourcePackageName: "author.unknown")
                    ]));
            Check(applier.HandlePacket(708L, new IncomingPacket(0, PacketType.PlaceholderMarkerSync, wireUpsert, wireUpsert.Length)),
                "ClientSyncApplier must accept PacketType.PlaceholderMarkerSync");
            Check(RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 1 && map.listerThings.AllThings.Count == 0,
                "Visual placeholder exists in overlay registry without polluting Map.listerThings");

            // 2. ThingRefreshScribe on active non-upgradable marker updates pose in O(1) without attempting Scribe deserialization
            byte[] moveRefresh = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(708L, 64, 4401, 24, 34, 2, "<malformed_xml_never_parsed_while_marker_locked"));
            Check(applier.HandlePacket(708L, new IncomingPacket(0, PacketType.ThingRefreshScribe, moveRefresh, moveRefresh.Length)),
                "ClientSyncApplier handles ThingRefreshScribe for active placeholder");
            Check(RimCoop.UI.MirrorPlaceholderRenderer.HasActiveMarker(64, 4401, out var moved) &&
                  moved.PosX == 24 && moved.PosZ == 34 && moved.Rot4 == 2 &&
                  RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 1,
                "ThingRefreshScribe updates placeholder coordinates/rotation in O(1) without Scribe retry");

            // 3. ThingDespawn removes placeholder and records tombstone; stale ThingRefreshScribe cannot resurrect it
            byte[] despawn = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(708L, 64, 4401, 0));
            Check(applier.HandlePacket(708L, new IncomingPacket(0, PacketType.ThingDespawn, despawn, despawn.Length)),
                "ClientSyncApplier handles ThingDespawn for placeholder");
            Check(RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0 &&
                  RimCoop.UI.MirrorPlaceholderRenderer.HasTombstone(64, 4401),
                "ThingDespawn removes placeholder and records tombstone");

            applier.HandlePacket(708L, new IncomingPacket(0, PacketType.ThingRefreshScribe, moveRefresh, moveRefresh.Length));
            Check(RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0,
                "Stale ThingRefreshScribe after ThingDespawn must not resurrect deleted placeholder");

            // 4. NotifyMapRemoved & Reset clean up 100% of markers and compatibility state
            RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
                64, 4402, 10, 10, 0, 1, 1, (byte)ThingCategory.Item,
                DefDegradationReason.MissingPackage, "ModCrate", "Crate", "author.unknown");
            applier.NotifyMapRemoved(64);
            Check(RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0,
                "ClientSyncApplier.NotifyMapRemoved clears map placeholders");
        }
        finally
        {
            RimCoop.UI.MirrorPlaceholderRenderer.ClearAll();
            MirrorCompatibilityRegistry.ClearClientState();
            bindingField.SetValue(null, prevBinding);
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }
}
