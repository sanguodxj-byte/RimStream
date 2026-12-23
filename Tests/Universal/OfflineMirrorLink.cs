using System.Reflection;
using static OfflineSession;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using Verse;

// Same-process simulated endpoints own separate Game/Map and component instances.
// The clock and queue are controllable. Publication, LZ4 framing and client dispatch are real.
internal sealed class OfflineMirrorLink : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo Flush = typeof(HostSyncPublisher).GetMethod("FlushMapSubstates", Private)!;
    private static readonly MethodInfo Poll = typeof(HostSyncPublisher).GetMethod("CheckStatefulModComponents", Private)!;
    private static readonly FieldInfo Binding = typeof(MirrorWorldBootstrap).GetField("_activeMirrorGame",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly StatefulFrameCodec decoder = new();
    private readonly HostSyncPublisher publisher = new();
    private readonly ClientSyncApplier client = new();
    private readonly Game mirrorGame = Bare<Game>();
    private readonly Map mirrorMap = Bare<Map>();
    private readonly List<MapComponent> hostComponents = new(), mirrorComponents = new();
    internal readonly OfflineSession.QueueFixture Host;

    internal OfflineMirrorLink(OfflineSession.QueueFixture host)
    {
        Host = host;
        mirrorMap.uniqueID = host.Map.uniqueID;
        typeof(Game).GetField("maps", Private)!.SetValue(mirrorGame, new List<Map> { mirrorMap });
        var field = typeof(Map).GetField("components", Private | BindingFlags.Public)!;
        field.SetValue(host.Map, hostComponents);
        field.SetValue(mirrorMap, mirrorComponents);
    }

    internal (T, T) Add<T>(Func<Map, T> make) where T : MapComponent
    {
        var a = make(Host.Map);
        var b = make(mirrorMap);
        hostComponents.Add(a);
        mirrorComponents.Add(b);
        return (a, b);
    }

    internal void Send(long now, bool force = false)
    {
        Poll.Invoke(publisher, [now, force]);
        Flush.Invoke(publisher, [new[] { Host.Peer }, 708L, now, force]);
    }

    internal string Receive(bool stale = false)
    {
        if (!Host.Queue.TryDequeue(out var frame)) return "none";
        Require(Host.Queue.Count == 0 && frame.Type == PacketType.MapSubstateScribe, "unexpected packet");
        var bytes = frame.Payload;
        Require(SyncWireCodec.TryDecodeMapSubstateScribe(bytes, out var msg) && msg != null, "invalid frame");
        Require(SyncWireCodec.TryUnpackModComponentsXml(msg!.XmlPayload, out var entries), "invalid bundle");
        WithMirror(() =>
        {
            bool handled = client.HandlePacket(stale ? 709 : 708, new IncomingPacket(1, PacketType.MapSubstateScribe, bytes, bytes.Length));
            Require(handled != stale, "unexpected epoch handling");
        });
        return string.Join(",", entries.Select(x => x.Xml.StartsWith("DIFF:", StringComparison.Ordinal) ? "delta" : "full"));
    }

    internal void WithMirror(Action action)
    {
        var previous = Current.Game;
        var oldBinding = Binding.GetValue(null);
        try
        {
            Current.Game = mirrorGame;
            Binding.SetValue(null, new System.WeakReference<Game>(mirrorGame));
            action();
        }
        finally
        {
            Binding.SetValue(null, oldBinding);
            Current.Game = previous;
        }
    }

    internal void Step(long now, string expected, bool force = false)
    {
        Send(now, force);
        string actual = Receive();
        Require(actual == expected, $"t={now} expected {expected}, got {actual}");
    }

    private static readonly MethodInfo RemoveInjectedThingDefMethod = typeof(DefDatabase<ThingDef>)
        .GetMethod("Remove", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static void RemoveInjectedThingDef(ThingDef def)
    {
        if (!DefDatabase<ThingDef>.AllDefsListForReading.Contains(def)) return;
        RemoveInjectedThingDefMethod.Invoke(null, [def]);
    }

    /// <summary>
    /// T4-04 &amp; T4-08C: Two-peer (FullPeer + AsymmetricPeer) catalog-ordered publication,
    /// catalog enqueue failure injection, retry without duplicate committed keys, held-spawn
    /// cancellation on despawn, and map-unload pruning while FullPeer continues uninterrupted.
    /// </summary>
    internal static void RunTwoPeerCatalogQueueScenario()
    {
        string hCore = new('a', 64);
        string hMissing = new('b', 64);
        var hostManifest = new ModManifest("1.7",
        [
            new ModEntry("ludeon.rimworld", "Core", hCore),
            new ModEntry("author.missingpack", "Missing Pack", hMissing)
        ], defsHash: new string('c', 64));
        var asymManifest = new ModManifest("1.7",
        [
            new ModEntry("ludeon.rimworld", "Core", hCore)
        ], defsHash: new string('d', 64));
        Require(ModManifest.EvaluateCompatibility(hostManifest, asymManifest, out _, out _, out var asymReport) &&
                !asymReport.IsExactMatch && asymReport.MissingOnClient.Count == 1,
            "expected asymmetric ModCompatibilityReport with 1 missing package");

        var prevGame = Current.Game;
        var prevState = Current.ProgramState;
        var fullQueue = new Queue<StreamPeer.QueuedFrame>();
        var asymQueue = new Queue<StreamPeer.QueuedFrame>();
        using var fullSendCodec = new StatefulFrameCodec();
        using var asymSendCodec = new StatefulFrameCodec();
        using var fullRecvCodec = new StatefulFrameCodec();
        using var asymRecvCodec = new StatefulFrameCodec();

        ModContentPack? fakePack = null;
        ThingDef? modBuildingA = null;
        ThingDef? modBuildingB = null;
        ThingDef? modBuildingC = null;

        try
        {
            HostDefCatalogBuilder.ResetAll();
            var map = Bare<Map>();
            map.uniqueID = 77;
            Current.Game = Bare<Game>();
            Set(typeof(Game), "maps", new List<Map> { map }, Current.Game);
            Current.ProgramState = ProgramState.Playing;

            fakePack = Bare<ModContentPack>();
            Set(typeof(ModContentPack), "packageIdPlayerFacingInt", "author.missingpack", fakePack);
            Set(typeof(ModContentPack), "packageIdInt", "author.missingpack", fakePack);
            Set(typeof(ModContentPack), "nameInt", "Missing Pack", fakePack);

            static ThingDef RegisterTempModDef(string defName, ModContentPack pack)
            {
                var existing = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (existing != null)
                {
                    existing.modContentPack = pack;
                    return existing;
                }
                var td = new ThingDef
                {
                    defName = defName,
                    label = defName,
                    thingClass = typeof(ThingWithComps),
                    category = ThingCategory.Building,
                    size = new IntVec2(2, 2),
                    selectable = true,
                    modContentPack = pack
                };
                DefDatabase<ThingDef>.Add(td);
                return td;
            }

            modBuildingA = RegisterTempModDef("T408C_MissingReactorA", fakePack);
            modBuildingB = RegisterTempModDef("T408C_MissingReactorB", fakePack);
            modBuildingC = RegisterTempModDef("T408C_MissingReactorC", fakePack);

            // Prepare Host session with Peer 1 (FullPeer) and Peer 2 (AsymmetricPeer)
            const long epoch = 708L;
            var server = Bare<StreamHostServer>();
            var peersMap = new System.Collections.Concurrent.ConcurrentDictionary<int, StreamPeer>();
            Set(typeof(StreamHostServer), "_peers", peersMap, server);
            var coordinator = new HostHandshakeCoordinator(Guid.NewGuid(), epoch, hostManifest);
            var fullPeer = new AuthenticatedPeer(1, Guid.NewGuid(), "FullPlayer", 0, Guid.NewGuid(), hostManifest, ModCompatibilityReport.ExactMatch);
            var asymPeer = new AuthenticatedPeer(2, Guid.NewGuid(), "AsymPlayer", 0, Guid.NewGuid(), asymManifest, asymReport);
            var authDict = Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", coordinator);
            authDict[1] = fullPeer;
            authDict[2] = asymPeer;
            peersMap[1] = FakePeer(fullQueue, fullSendCodec);
            peersMap[2] = FakePeer(asymQueue, asymSendCodec);

            Set(Session, "Role", RimCoop.Core.RimCoopRole.Host);
            Set(Session, "HostServer", server);
            Set(Session, "_hostHandshake", coordinator);
            Set(Bootstrap, "_hostWorld", Current.Game);
            Read<HashSet<int>>(Bootstrap, "SnapshotStartedPeers").Add(1);
            Read<HashSet<int>>(Bootstrap, "SnapshotStartedPeers").Add(2);

            // Initialize initial catalog rule tables WITHOUT pre-committing our incremental defs
            HostDefCatalogBuilder.ResetAll();
            RemoveInjectedThingDef(modBuildingA);
            RemoveInjectedThingDef(modBuildingB);
            RemoveInjectedThingDef(modBuildingC);
            var initBatch = HostDefCatalogBuilder.PrepareInitialCatalogForPeer(asymPeer, epoch);
            HostDefCatalogBuilder.CommitPreparedCatalog(initBatch);
            DefDatabase<ThingDef>.Add(modBuildingA);
            DefDatabase<ThingDef>.Add(modBuildingB);
            DefDatabase<ThingDef>.Add(modBuildingC);

            var pub = new HostSyncPublisher();
            var peers = new[] { fullPeer, asymPeer };

            static ThingWithComps MakeDummyThing(ThingDef def, int id)
            {
                var t = Bare<ThingWithComps>();
                t.def = def;
                t.thingIDNumber = id;
                return t;
            }

            static List<(PacketType Type, byte[] Body)> DrainFrames(
                Queue<StreamPeer.QueuedFrame> q,
                StatefulFrameCodec recv)
            {
                var list = new List<(PacketType, byte[])>();
                while (q.TryDequeue(out var item))
                {
                    if (item.Type == PacketType.Ping && item.Payload.Length == 0) continue; // synthetic congestion filler
                    list.Add((item.Type, item.Payload));
                }
                return list;
            }

            // 1. Saturate AsymmetricPeer's high-priority queue (HighQueueCapacity) so DefCatalogSync enqueue fails, while FullPeer stays open
            for (int i = 0; i < StreamPeer.HighQueueCapacity; i++)
                asymQueue.Enqueue(new StreamPeer.QueuedFrame(PacketType.Ping, [], 0, 0, false));

            var thingA = MakeDummyThing(modBuildingA, 8801);
            byte[] spawnBytesA1 = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(epoch, map.uniqueID, 8801, 10, 20, 0, "<thing id='8801' rev='1'/>"));
            pub.PublishCatalogOrderedThingPacket(peers, thingA, map.uniqueID, 8801, PacketType.ThingSpawnScribe, spawnBytesA1, epoch);

            // FullPeer immediately receives ThingSpawnScribe with zero catalog packet and zero stall
            var fullBatch1 = DrainFrames(fullQueue, fullRecvCodec);
            Require(fullBatch1.Any(p => p.Type == PacketType.ThingSpawnScribe) &&
                    fullBatch1.All(p => p.Type != PacketType.DefCatalogSync),
                "FullPeer must receive ThingSpawnScribe immediately without DefCatalogSync or stall");

            // AsymmetricPeer's catalog key MUST NOT have been committed prematurely on failed enqueue,
            // and retry metric must increment
            Require(HostDefCatalogBuilder.TryPrepareIncrementalForThing(asymPeer, thingA, epoch, out var uncommittedCheck) &&
                    uncommittedCheck != null && uncommittedCheck.Payload.Entries.Any(e => e.DefName == modBuildingA.defName),
                "Failed catalog enqueue must NOT prematurely commit SentCatalogKeysByPeer");

            // Coalesce a refresh onto the held spawn while Peer 2 is still congested
            byte[] refreshBytesA2 = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(epoch, map.uniqueID, 8801, 12, 24, 1, "<thing id='8801' rev='2'/>"));
            pub.PublishCatalogOrderedThingPacket([asymPeer], thingA, map.uniqueID, 8801, PacketType.ThingRefreshScribe, refreshBytesA2, epoch);

            // 2. Relieve congestion on AsymmetricPeer (increase capacity so catalog + coalesced spawn fit)
            var expandedAsymQueue = new Queue<StreamPeer.QueuedFrame>();
            Set(typeof(StreamPeer), "_highPriorityQueue", expandedAsymQueue, peersMap[2]);
            Set(typeof(StreamPeer), "_normalQueue", expandedAsymQueue, peersMap[2]);

            // Trigger drain by publishing a vanilla update (no new catalog needed)
            var vanillaDef = new ThingDef { defName = "T408C_VanillaCrate", thingClass = typeof(ThingWithComps), category = ThingCategory.Item };
            var vanillaThing = MakeDummyThing(vanillaDef, 8899);
            byte[] vanillaSpawn = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(epoch, map.uniqueID, 8899, 5, 5, 0, "<thing id='8899'/>"));
            pub.PublishCatalogOrderedThingPacket(peers, vanillaThing, map.uniqueID, 8899, PacketType.ThingSpawnScribe, vanillaSpawn, epoch);

            var asymDrained = DrainFrames(expandedAsymQueue, asymRecvCodec)
                .Where(p => p.Type != PacketType.ReplayResumeSync)
                .ToList();
            int catIdx = asymDrained.FindIndex(p => p.Type == PacketType.DefCatalogSync);
            int spawnIdx = asymDrained.FindIndex(p => p.Type == PacketType.ThingSpawnScribe);
            Require(catIdx >= 0 && spawnIdx > catIdx,
                $"AsymmetricPeer must receive DefCatalogSync BEFORE held ThingSpawnScribe (catIdx={catIdx}, spawnIdx={spawnIdx})");

            Require(SyncWireCodec.TryDecodeThingScribe(asymDrained[spawnIdx].Body, out var coalescedMsg) &&
                    coalescedMsg != null && coalescedMsg.PosX == 12 && coalescedMsg.PosZ == 24 && coalescedMsg.Rot4 == 1,
                "Held ThingSpawnScribe + ThingRefreshScribe must coalesce to latest state while keeping ThingSpawnScribe type");

            // Now that catalog committed on successful send, preparing again for modBuildingA yields false (no duplicate catalog send!)
            Require(!HostDefCatalogBuilder.TryPrepareIncrementalForThing(asymPeer, thingA, epoch, out _),
                "Committed catalog key must not be re-staged on subsequent updates for the same ThingDef");

            // 3. Held spawn cancelled if entity despawns before catalog hold drains
            var tinyQueueB = new Queue<StreamPeer.QueuedFrame>();
            for (int i = 0; i < StreamPeer.HighQueueCapacity; i++)
                tinyQueueB.Enqueue(new StreamPeer.QueuedFrame(PacketType.Ping, [], 0, 0, false));
            Set(typeof(StreamPeer), "_highPriorityQueue", tinyQueueB, peersMap[2]);
            Set(typeof(StreamPeer), "_normalQueue", tinyQueueB, peersMap[2]);

            var thingB = MakeDummyThing(modBuildingB, 8802);
            byte[] spawnB = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(epoch, map.uniqueID, 8802, 30, 30, 0, "<thing id='8802'/>"));
            pub.PublishCatalogOrderedThingPacket([asymPeer], thingB, map.uniqueID, 8802, PacketType.ThingSpawnScribe, spawnB, epoch);
            pub.CancelHeldPeerUpdatesOnDespawn(map.uniqueID, 8802);

            Set(typeof(StreamPeer), "_highPriorityQueue", expandedAsymQueue, peersMap[2]);
            Set(typeof(StreamPeer), "_normalQueue", expandedAsymQueue, peersMap[2]);
            pub.PublishCatalogOrderedThingPacket([asymPeer], vanillaThing, map.uniqueID, 8899, PacketType.ThingRefreshScribe, vanillaSpawn, epoch);
            var afterCancel = DrainFrames(expandedAsymQueue, asymRecvCodec);
            bool leaked8802 = afterCancel.Any(p =>
                p.Type == PacketType.ThingSpawnScribe &&
                SyncWireCodec.TryDecodeThingScribe(p.Body, out var m) && m?.ThingId == 8802);
            Require(!leaked8802, "CancelHeldPeerUpdatesOnDespawn must cancel pending held ThingSpawnScribe for despawned entity");

            // 4. Map unload prunes held updates for that map without affecting other peers
            var tinyQueueC = new Queue<StreamPeer.QueuedFrame>();
            for (int i = 0; i < StreamPeer.HighQueueCapacity; i++)
                tinyQueueC.Enqueue(new StreamPeer.QueuedFrame(PacketType.Ping, [], 0, 0, false));
            Set(typeof(StreamPeer), "_highPriorityQueue", tinyQueueC, peersMap[2]);
            Set(typeof(StreamPeer), "_normalQueue", tinyQueueC, peersMap[2]);

            var thingC = MakeDummyThing(modBuildingC, 8803);
            byte[] spawnC = SyncWireCodec.EncodeThingScribe(
                new ThingScribeMessage(epoch, 999, 8803, 1, 1, 0, "<thing id='8803'/>"));
            pub.PublishCatalogOrderedThingPacket([asymPeer], thingC, 999, 8803, PacketType.ThingSpawnScribe, spawnC, epoch);
            pub.NotifyMapRemoved(999);

            Set(typeof(StreamPeer), "_highPriorityQueue", expandedAsymQueue, peersMap[2]);
            Set(typeof(StreamPeer), "_normalQueue", expandedAsymQueue, peersMap[2]);
            pub.PublishCatalogOrderedThingPacket([asymPeer], vanillaThing, map.uniqueID, 8899, PacketType.ThingRefreshScribe, vanillaSpawn, epoch);
            var afterMapPrune = DrainFrames(expandedAsymQueue, asymRecvCodec);
            bool leaked999 = afterMapPrune.Any(p =>
                p.Type == PacketType.ThingSpawnScribe &&
                SyncWireCodec.TryDecodeThingScribe(p.Body, out var m) && m?.MapId == 999);
            Require(!leaked999, "NotifyMapRemoved must prune held compatibility updates belonging to unloaded map");
        }
        finally
        {
            if (modBuildingA != null) RemoveInjectedThingDef(modBuildingA);
            if (modBuildingB != null) RemoveInjectedThingDef(modBuildingB);
            if (modBuildingC != null) RemoveInjectedThingDef(modBuildingC);
            HostDefCatalogBuilder.ResetAll();
            Set(Session, "HostServer", null);
            RimCoop.Core.RimCoopSession.StopAll();
            Current.Game = prevGame;
            Current.ProgramState = prevState;
        }
    }

    public void Dispose() => decoder.Dispose();
}
