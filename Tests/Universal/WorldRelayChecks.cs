using static OfflineSession;
using System.Reflection;
using System.Xml;
using RimCoop.Commands;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static class WorldRelayChecks
{
    private sealed class Switch : WorldObjectComp
    {
        public int Value = 0;
        public void SetFrom(Switch other) => Value += other.Value;
    }
    private sealed class Slot(string id) : WorldObjectComp, ILoadReferenceable
    {
        public string GetUniqueLoadID() => id;
    }
    private sealed class GamePart : GameComponent;
    private sealed class WorldPart(World world) : WorldComponent(world);
    private sealed class MapPart(Map map) : MapComponent(map);

    internal static void Run(Action<string,Action> run)
    {
        run("Contract.World.OwnerAndSlot",()=>Exercise("Synthetic_远行队"));
        run("Contract.World.Detached",()=>WithWorld((fixture,list)=>
        {
            var owner = Create("Removed",1);
            var c = Add(owner,new Switch());
            list.Add(owner);
            owner.AllComps.Clear();
            int map = -1;
            Require(!UniversalActionRelay.TryEncodeValue(c,out _,ref map),"detached slot encoded");
            owner.AllComps.Add(c);
            list.Clear();
            Require(!UniversalActionRelay.TryEncodeValue(c,out _,ref map),"removed owner encoded");
        }));
        run("Contract.World.DuplicateWorldId",()=>WithWorld((fixture,list)=>
        {
            var owner = Create("Base",9);
            list.Add(owner);
            var value=Encode(owner);
            Require(ReadValue(value,typeof(WorldObject))==owner,"world object missing");
            Require(ReadValue(value,typeof(Caravan))==null,"wrong receiver type");
            list.Add(Create("Other",9));
            Require(ReadValue(value,typeof(WorldObject))==null,"duplicate ID picked first object");
            Require(ReadValue(RelayArgValue.FromGlobalTargetWorldObject(9),typeof(GlobalTargetInfo))==null,
                "global target accepted duplicate ID");
        }));
        run("Contract.World.HostAndFields",Dispatch);
        foreach (string scope in new[] {"Game","World","Map"})
        {
            run("Contract.World."+scope+".ExactType",()=>Scoped(scope,false));
            run("Contract.World."+scope+".Duplicate",()=>Scoped(scope,true));
        }
        run("Contract.World.T6_03_WorldPawns_IncrementalBoundary_0_1_16_17_AndLifecycle", VerifyWorldPawnsIncrementalBoundaries);
        run("Contract.World.T6_03_WorldPawns_SameFrameQuestAndPawnChange_ConsistentRefs", VerifySameFrameQuestAndPawnConsistency);
        run("Contract.World.T6_03_WorldPawns_SingleReceiverSendFailure_PreservesPerPeerRetry", VerifySingleReceiverSendFailurePreservesRetry);
        run("Contract.World.T6_03_WorldPawns_FullSnapshotFallback_LogsReasonAndBytes", VerifyFullSnapshotFallbackLogsReasonAndBytes);
        run("Contract.World.T6_06_Ideos_InPlaceReform_And_NewIdeoMixedDelta_NoDuplicateNextCycle", VerifyIdeoInPlaceReformAndMixedDelta);
    }

    private static void WithWorld(Action<Fixture,List<WorldObject>> test) => WithHost(f =>
    {
        var world = Bare<World>();
        world.worldObjects = Bare<WorldObjectsHolder>();
        var list = new List<WorldObject>();
        Set(typeof(WorldObjectsHolder),"worldObjects",list,world.worldObjects);
        Current.Game.World = world;
        Current.Game.components = [];
        world.components = [];
        f.Map.components = [];
        test(f,list);
    });

    private static WorldObject Create(string name,int id)
    {
        var owner = Bare<WorldObject>();
        owner.ID = id;
        owner.def = new WorldObjectDef { defName=name };
        Set(typeof(WorldObject),"comps",new List<WorldObjectComp>(),owner);
        return owner;
    }

    private static T Add<T>(WorldObject owner, T c) where T:WorldObjectComp
    {
        c.parent=owner;
        owner.AllComps.Add(c);
        return c;
    }

    private static RelayArgValue Encode(object obj)
    {
        int map=-1;
        Require(UniversalActionRelay.IsWireTypeSupported(obj.GetType(),true) &&
            UniversalActionRelay.IsWireTypeSupported(obj.GetType(),false),"type not supported");
        Require(UniversalActionRelay.TryEncodeValue(obj,out var v,ref map),"encode failed");
        return v;
    }

    private static object? ReadValue(RelayArgValue arg, Type expected) =>
        UniversalActionRelay.TryDecodeValue(arg,expected,9,out var obj) ? obj : null;

    internal static void Exercise(string name) => WithWorld((fixture,list)=>
    {
        var client=Create(name,77);
        list.Add(client);
        var source=Add(client,new Switch());
        Add(client,new Slot("a"));
        var slot=Add(client,new Slot("b"));
        var value=Encode(source);
        var stable=Encode(slot);
        var bytes=UniversalRelayCodec.EncodeEnvelope(new("Test::World()",RelayMode.HostOnly,value,[stable]));
        Require(UniversalRelayCodec.TryDecodeEnvelope(bytes,out var env) && env.Target==value &&
            env.Args.Single()==stable,"component identity changed on wire");
        Require(!UniversalRelayCodec.TryDecodeEnvelope(bytes.AsSpan(0,bytes.Length-1),out _),"truncated message accepted");
        foreach (var bad in new[] { value with {IntA=-1}, value with {StrA=""}, value with {StrB=""} })
            Require(!UniversalRelayCodec.TryDecodeEnvelope(UniversalRelayCodec.EncodeEnvelope(env with {Target=bad}),out _),
                "invalid world component identity");
        list.Clear();
        var host=Create(name,77);
        list.Add(host);
        var b=Add(host,new Slot("b"));
        Add(host,new Slot("a"));
        var target=Add(host,new Switch());
        Require(ReadValue(env.Target,typeof(Switch))==target && ReadValue(env.Args[0],typeof(object))==b,
            "component not resolved on independent host");
        Require(ReadValue(value,typeof(Slot))==null && ReadValue(value with {StrA=name+"Changed"},typeof(object))==null,
            "wrong component type or owner definition accepted");
        Add(host,new Slot("b"));
        Add(host,new Switch());
        Require(ReadValue(stable,typeof(Slot))==null && ReadValue(value,typeof(Switch))==null,"ambiguous slot selected");
        int map=-1;
        Require(!UniversalActionRelay.TryEncodeValue(target,out _,ref map),"ambiguous source encoded");
        host.AllComps.RemoveAt(host.AllComps.Count-1);
        list.Add(Create(name,77));
        Require(ReadValue(value,typeof(Switch))==null,"ambiguous owner selected");
        list.Clear();
        Require(ReadValue(value,typeof(Switch))==null,"vanished owner accepted");
    });

    private static void Dispatch() => WithWorld((fixture,list)=>
    {
        var first=Create("First",41);
        var second=Create("Second",42);
        list.AddRange([first,second]);
        var target=Add(first,new Switch());
        var arg=Add(second,new Switch { Value=4 });
        var method=typeof(Switch).GetMethod(nameof(Switch.SetFrom))!;
        Require(UniversalActionRelay.Register(method,RelayMode.HostOnly),"registration failed");
        var env=new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method),RelayMode.HostOnly,Encode(target),[Encode(arg)]);
        var action=new ColonyStateActionPayload(708,-1,1,ColonyStateActionKind.UniversalMethodRelay,0,0,"",
            UniversalRelayCodec.EncodeEnvelopeToBase64(env));
        var pub=MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        try
        {
            Require(UniversalActionRelay.TryApplyAction(action,false) && target.Value==0,"client executed host-only action");
            Require(UniversalActionRelay.TryApplyAction(action,true) && target.Value==4,"host did not execute once");
            Require(Read<bool>(typeof(HostSyncPublisher),"_worldObjectsFullSyncPending",pub),"missing authoritative world refresh");
            pub.Reset();
            var field=new RelayCallEnvelope(nameof(Switch.Value),RelayMode.HostAndBroadcast,env.Target,[RelayArgValue.FromInt32(8)]);
            MultiplayerApiShim.ApplySyncedFieldEnvelope(-1,UniversalRelayCodec.EncodeEnvelopeToBase64(field));
            Require(target.Value==8 && Read<bool>(typeof(HostSyncPublisher),"_worldObjectsFullSyncPending",pub),
                "watched field failed to refresh owner");
            pub.Reset();
            list.Remove(second);
            Require(!UniversalActionRelay.TryApplyAction(action,true) && target.Value==8 &&
                !Read<bool>(typeof(HostSyncPublisher),"_worldObjectsFullSyncPending",pub),"stale argument invoked or dirtied world");
        }
        finally { pub.Reset(); }
    });

    private static void Scoped(string scope,bool duplicate) => WithWorld((f,objects) =>
    {
        var game=Current.Game;
        var world=game.World;
        object AddPart()
        {
            switch(scope)
            {
                case "Game": var g=new GamePart(); game.components.Add(g); return g;
                case "World": var w=new WorldPart(world); world.components.Add(w); return w;
                default: var m=new MapPart(f.Map); f.Map.components.Add(m); return m;
            }
        }
        object obj=AddPart();
        var arg=Encode(obj);
        Require(ReadValue(arg,typeof(object))==obj,"exact component missing");
        if (duplicate)
        {
            AddPart();
            Require(ReadValue(arg,obj.GetType())==null,"duplicate component picked first");
            int map=9;
            Require(!UniversalActionRelay.TryEncodeValue(obj,out _,ref map),"duplicate source encoded");
        }
        else
        {
            Require(ReadValue(arg,typeof(Switch))==null,"wrong expected type");
            Require(ReadValue(arg with { StrA="Unknown.Component" },obj.GetType())==null,"unknown type redirected");
            if(scope=="Map") Require(ReadValue(arg with { IntA=77 },typeof(object))==null,"wrong map resolved");
        }
    });

    private static WorldPawns CreateEmptyWorldPawns()
    {
        var wp = Bare<WorldPawns>();
        Set(typeof(WorldPawns), "pawnsAlive", new HashSet<Pawn>(), wp);
        Set(typeof(WorldPawns), "pawnsMothballed", new HashSet<Pawn>(), wp);
        Set(typeof(WorldPawns), "pawnsDead", new HashSet<Pawn>(), wp);
        Set(typeof(WorldPawns), "pawnsForcefullyKeptAsWorldPawns", new HashSet<Pawn>(), wp);
        return wp;
    }

    private static HashSet<Pawn> WpSet(WorldPawns wp, string fieldName) =>
        (HashSet<Pawn>)typeof(WorldPawns).GetField(fieldName, All)!.GetValue(wp)!;

    private static Pawn MakeSimpleWorldPawn(int id, bool dead = false)
    {
        var def = DefDatabase<ThingDef>.GetNamedSilentFail("T6_WorldRelay_Pawn");
        if (def == null)
        {
            def = new ThingDef
            {
                defName = "T6_WorldRelay_Pawn",
                label = "T6_WorldRelay_Pawn",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                useHitPoints = false,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };
            DefDatabase<ThingDef>.Add(def);
        }
        var p = Bare<Pawn>();
        p.def = def;
        p.thingIDNumber = id;
        Set(typeof(Thing), "mapIndexOrState", (sbyte)-1, p);
        p.health = new Pawn_HealthTracker(p);
        if (dead)
            Set(typeof(Pawn_HealthTracker), "healthState", PawnHealthState.Dead, p.health);
        return p;
    }

    private static void SetupWorldForPublisher(QueueFixture f, out WorldPawns wp, out IdeoManager im)
    {
        var world = Bare<World>();
        world.worldObjects = Bare<WorldObjectsHolder>();
        Set(typeof(WorldObjectsHolder), "worldObjects", new List<WorldObject>(), world.worldObjects);
        var fm = Bare<FactionManager>();
        Set(typeof(FactionManager), "allFactions", new List<Faction>(), fm);
        world.factionManager = fm;
        wp = CreateEmptyWorldPawns();
        world.worldPawns = wp;
        im = Bare<IdeoManager>();
        Set(typeof(IdeoManager), "ideos", new List<Ideo>(), im);
        world.ideoManager = im;
        Current.Game.World = world;
        Current.Game.battleLog = Bare<BattleLog>();
        Set(typeof(BattleLog), "battles", new List<Battle>(), Current.Game.battleLog);
        Current.Game.relationshipRecords = Bare<RelationshipRecords>();
        Set(typeof(RelationshipRecords), "records", new Dictionary<int, RelationshipRecord>(), Current.Game.relationshipRecords);
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        var tsm = Bare<TransportShipManager>();
        Set(typeof(TransportShipManager), "ships", new List<TransportShip>(), tsm);
        Current.Game.transportShipManager = tsm;
        var qm = Bare<QuestManager>();
        Set(typeof(QuestManager), "allQuests", new List<Quest>(), qm);
        Current.Game.questManager = qm;
        var rcm = Bare<ResearchManager>();
        Current.Game.researchManager = rcm;
        Read<HashSet<int>>(typeof(MirrorWorldBootstrap), "SnapshotStartedPeers").Add(f.Peer.PeerId);
    }

    private static bool CallPublishReferences(HostSyncPublisher pub, IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs, bool force = false)
    {
        var m = typeof(HostSyncPublisher).GetMethod("PublishReferences", All)!;
        return (bool)m.Invoke(pub, [peers, epoch, nowMs, force])!;
    }

    private static void CallFlushMapSubstates(HostSyncPublisher pub, IReadOnlyList<AuthenticatedPeer> peers, long epoch, long nowMs, bool force = false)
    {
        var m = typeof(HostSyncPublisher).GetMethod("FlushMapSubstates", All)!;
        m.Invoke(pub, [peers, epoch, nowMs, force]);
    }

    private static List<MapSubstateScribeMessage> DrainSubstateMessages(QueueFixture f)
    {
        var list = new List<MapSubstateScribeMessage>();
        while (f.Queue.Count > 0)
        {
            var frame = f.Queue.Dequeue();
            if (frame.Type == PacketType.MapSubstateScribe &&
                SyncWireCodec.TryDecodeMapSubstateScribe(frame.Payload, out var msg) &&
                msg != null)
            {
                list.Add(msg);
            }
        }
        return list;
    }

    private static void VerifyWorldPawnsIncrementalBoundaries() => WithHostQueue(f =>
    {
        SetupWorldForPublisher(f, out var wp, out _);
        var pub = MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        var peers = new[] { f.Peer };
        var alive = WpSet(wp, "pawnsAlive");
        var dead = WpSet(wp, "pawnsDead");
        try
        {
            // Initial baseline (0 world pawns)
            Require(CallPublishReferences(pub, peers, 1, 1000, force: true), "initial baseline failed");
            DrainSubstateMessages(f);

            // 0 changes -> zero packets in steady state
            Require(CallPublishReferences(pub, peers, 1, 2000, force: false), "0-change steady state failed");
            Require(DrainSubstateMessages(f).Count == 0, "0-change steady state emitted duplicate packet");

            // 1 pawn entering -> incremental worldPawnsAdded (no full pawnsAlive)
            var p1 = MakeSimpleWorldPawn(9001);
            alive.Add(p1);
            Require(CallPublishReferences(pub, peers, 1, 3000, force: false), "1-add publish failed");
            var msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].Kind == MapSubstateKind.WorldReferences &&
                    msgs[0].XmlPayload.Contains("<worldPawnsAdded>", StringComparison.Ordinal) &&
                    !msgs[0].XmlPayload.Contains("<pawnsAlive>", StringComparison.Ordinal),
                "1 pawn entering must use incremental delta, not full snapshot");

            // 1 pawn dying -> incremental worldPawnsAdded (transition alive -> dead)
            alive.Remove(p1);
            Set(typeof(Pawn_HealthTracker), "healthState", PawnHealthState.Dead, p1.health);
            dead.Add(p1);
            Require(CallPublishReferences(pub, peers, 1, 4000, force: false), "1-death publish failed");
            msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].XmlPayload.Contains("<worldPawnsAdded>", StringComparison.Ordinal) &&
                    !msgs[0].XmlPayload.Contains("<pawnsAlive>", StringComparison.Ordinal),
                "1 pawn dying must use incremental delta");

            // 1 pawn removed -> incremental worldPawnsRemoved
            dead.Remove(p1);
            Require(CallPublishReferences(pub, peers, 1, 5000, force: false), "1-remove publish failed");
            msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].XmlPayload.Contains("<worldPawnsRemoved>", StringComparison.Ordinal) &&
                    !msgs[0].XmlPayload.Contains("<pawnsAlive>", StringComparison.Ordinal),
                "1 pawn leaving/removed must use incremental remove delta");

            // 16 pawns entering -> stays incremental (exact boundary)
            for (int i = 0; i < 16; i++) alive.Add(MakeSimpleWorldPawn(9100 + i));
            Require(CallPublishReferences(pub, peers, 1, 6000, force: false), "16-add publish failed");
            msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].XmlPayload.Contains("<worldPawnsAdded>", StringComparison.Ordinal) &&
                    !msgs[0].XmlPayload.Contains("<pawnsAlive>", StringComparison.Ordinal),
                "16 pawns entering must stay on incremental path");

            // 17 pawns entering -> falls back to full World snapshot with reason=DeltaExceededLimit and bytes>0
            for (int i = 0; i < 17; i++) alive.Add(MakeSimpleWorldPawn(9200 + i));
            Require(CallPublishReferences(pub, peers, 1, 7000, force: false), "17-add publish failed");
            msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].XmlPayload.Contains("<pawnsAlive>", StringComparison.Ordinal),
                "17 pawns entering must fall back to full World snapshot");
            Require(pub.LastWorldPawnsFallbackReason == "DeltaExceededLimit" && pub.LastWorldPawnsFallbackBytes > 0,
                $"expected DeltaExceededLimit fallback metadata, got reason='{pub.LastWorldPawnsFallbackReason}' bytes={pub.LastWorldPawnsFallbackBytes}");

            // Next steady-state cycle -> zero duplicate packet
            Require(CallPublishReferences(pub, peers, 1, 8000, force: false), "post-17 steady state failed");
            Require(DrainSubstateMessages(f).Count == 0, "post-17 steady state emitted duplicate packet");
        }
        finally { pub.Reset(); }
    });

    private static void VerifySameFrameQuestAndPawnConsistency() => WithHostQueue(f =>
    {
        SetupWorldForPublisher(f, out var wp, out _);
        var pub = MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        var peers = new[] { f.Peer };
        var alive = WpSet(wp, "pawnsAlive");
        try
        {
            // Seed baseline at nowMs = 1000
            Require(CallPublishReferences(pub, peers, 1, 1000, force: true), "baseline failed");
            DrainSubstateMessages(f);

            // Same-frame (within 250ms poll interval, without manual NotifyMapSubstateDirty):
            // add a world pawn and call PublishQuests immediately.
            var qp = MakeSimpleWorldPawn(9301);
            alive.Add(qp);
            Require(pub.PublishQuests(1050), "PublishQuests failed");
            var msgs = DrainSubstateMessages(f);
            bool embeddedInQuest = msgs.Any(m => m.Kind == MapSubstateKind.Quests && m.XmlPayload.Contains("pawnsAlive", StringComparison.Ordinal));
            int wpIdx = msgs.FindIndex(m => m.Kind == MapSubstateKind.WorldReferences &&
                m.XmlPayload.Contains("<worldPawnsAdded>", StringComparison.Ordinal) &&
                (m.XmlPayload.Contains(qp.GetUniqueLoadID(), StringComparison.Ordinal) ||
                 m.XmlPayload.Contains($"<id>{qp.ThingID}</id>", StringComparison.Ordinal)));
            int questIdx = msgs.FindIndex(m => m.Kind == MapSubstateKind.Quests);
            Require(embeddedInQuest || (wpIdx >= 0 && questIdx > wpIdx),
                $"same-frame quest + pawn drift must either emit WorldReferences before Quests or embed WorldPawns inside QuestSnapshot (count={msgs.Count}, kinds=[{string.Join(",", msgs.Select(m => m.Kind))}], wpIdx={wpIdx}, questIdx={questIdx}, qpId={qp.GetUniqueLoadID()}, fb='{pub.LastWorldPawnsFallbackReason}', wpHasAdded={msgs.Any(m => m.XmlPayload.Contains("<worldPawnsAdded>", StringComparison.Ordinal))})");
            if (embeddedInQuest)
            {
                Require(pub.LastWorldPawnsFallbackReason == "EmbeddedInQuestSnapshot" && pub.LastWorldPawnsFallbackBytes > 0,
                    "EmbeddedInQuestSnapshot fallback metadata must be recorded");
            }

            // Next PublishReferences cycle after poll window must produce 0 duplicate packets
            // because PublishQuests updated _referenceBaseline.World and _knownHostWorldPawnDeadById.
            Require(CallPublishReferences(pub, peers, 1, 2000, force: false), "post-quest publish failed");
            Require(DrainSubstateMessages(f).Count == 0, "post-quest cycle emitted duplicate WorldPawns packet");
        }
        finally { pub.Reset(); }
    });

    private static void VerifySingleReceiverSendFailurePreservesRetry() => WithHostQueue(f =>
    {
        SetupWorldForPublisher(f, out var wp, out _);
        var pub = MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        // Peer 2 is authenticated in coordinator but NOT present in server._peers so TrySendToPeer returns false for peer 2.
        var peer2 = new AuthenticatedPeer(2, Guid.NewGuid(), "failing-peer", 0, Guid.NewGuid());
        Read<Dictionary<int, AuthenticatedPeer>>(typeof(HostHandshakeCoordinator), "_authenticated", f.Host)[2] = peer2;
        Read<HashSet<int>>(typeof(MirrorWorldBootstrap), "SnapshotStartedPeers").Add(2);
        var peers = new[] { f.Peer, peer2 };
        var alive = WpSet(wp, "pawnsAlive");
        try
        {
            Require(CallPublishReferences(pub, peers, 1, 1000, force: true), "baseline failed");
            DrainSubstateMessages(f);

            alive.Add(MakeSimpleWorldPawn(9401));
            Require(CallPublishReferences(pub, peers, 1, 2000, force: false), "partial-fail publish should succeed for peer1");
            var msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].Kind == MapSubstateKind.WorldReferences, "peer1 must receive WorldReferences");

            Require(pub.HasPendingPeerSubstateRetry(-1, MapSubstateKind.WorldPawns, 2),
                "failed peer 2 must retain retry eligibility");
            Require(!pub.HasPendingPeerSubstateRetry(-1, MapSubstateKind.WorldPawns, 1),
                "successful peer 1 must NOT be marked for retry");

            // Non-force FlushMapSubstates must NOT emit a duplicate full WorldPawns packet during peer retry.
            CallFlushMapSubstates(pub, peers, 1, 12000, force: false);
            var flushMsgs = DrainSubstateMessages(f);
            Require(!flushMsgs.Any(m => m.Kind == MapSubstateKind.WorldPawns),
                "FlushMapSubstates must not emit duplicate full WorldPawns packet while PublishReferences owns retry");
        }
        finally { pub.Reset(); }
    });

    private static void VerifyFullSnapshotFallbackLogsReasonAndBytes() => WithHostQueue(f =>
    {
        SetupWorldForPublisher(f, out var wp, out _);
        var pub = MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        var peers = new[] { f.Peer };
        var alive = WpSet(wp, "pawnsAlive");
        try
        {
            Require(CallPublishReferences(pub, peers, 1, 1000, force: true), "baseline failed");
            DrainSubstateMessages(f);

            // Force index invalidation while adding 1 pawn -> must fall back with IndexUnavailable + exact bytes.
            Set(typeof(HostSyncPublisher), "_hasKnownHostWorldPawnIndex", false, pub);
            alive.Add(MakeSimpleWorldPawn(9501));
            Require(CallPublishReferences(pub, peers, 1, 2000, force: false), "index-invalid fallback failed");
            Require(f.Queue.Count > 0, "expected MapSubstateScribe packet");
            var pkt = f.Queue.Dequeue();
            Require(pkt.Type == PacketType.MapSubstateScribe, "expected MapSubstateScribe packet");
            Require(pub.LastWorldPawnsFallbackReason == "IndexUnavailable",
                $"expected IndexUnavailable, got '{pub.LastWorldPawnsFallbackReason}'");
            Require(pub.LastWorldPawnsFallbackBytes == pkt.Payload.Length,
                $"expected fallback bytes {pkt.Payload.Length}, got {pub.LastWorldPawnsFallbackBytes}");
        }
        finally { pub.Reset(); }
    });

    private static Ideo MakeTestIdeo(int id, string name, int devPoints, int reformCount, string iconDefName, string memeDefName)
    {
        var icon = DefDatabase<IdeoIconDef>.GetNamedSilentFail(iconDefName) ?? new IdeoIconDef { defName = iconDefName };
        if (DefDatabase<IdeoIconDef>.GetNamedSilentFail(iconDefName) == null) DefDatabase<IdeoIconDef>.Add(icon);
        var meme = DefDatabase<MemeDef>.GetNamedSilentFail(memeDefName) ?? new MemeDef { defName = memeDefName };
        if (DefDatabase<MemeDef>.GetNamedSilentFail(memeDefName) == null) DefDatabase<MemeDef>.Add(meme);
        var ideo = Bare<Ideo>();
        ideo.id = id;
        ideo.name = name;
        ideo.iconDef = icon;
        ideo.memes = [meme];
        ideo.development = new IdeoDevelopmentTracker(ideo) { points = devPoints, reformCount = reformCount };
        Set(typeof(Ideo), "precepts", new List<Precept>(), ideo);
        Set(typeof(Ideo), "thingStyleCategories", new List<ThingStyleCategoryWithPriority>(), ideo);
        Set(typeof(Ideo), "style", new IdeoStyleTracker(ideo), ideo);
        return ideo;
    }

    private static void VerifyIdeoInPlaceReformAndMixedDelta() => WithHostQueue(f =>
    {
        SetupWorldForPublisher(f, out _, out var im);
        var pub = MirrorSyncRuntime.HostPublisher;
        pub.Reset();
        var peers = new[] { f.Peer };
        var ideoList = im.IdeosListForReading;
        try
        {
            var ideo1 = MakeTestIdeo(1, "Alpha", 2, 0, "T6_IconA", "T6_MemeA");
            ideoList.Add(ideo1);
            ulong sigInitial = HostSyncPublisher.ComputeIdeosSignature(im);

            // Initial baseline
            Require(CallPublishReferences(pub, peers, 1, 1000, force: true), "ideo baseline failed");
            DrainSubstateMessages(f);

            // Same-ID in-place reform (name / icon / memes / dev points / reformCount)
            var iconB = DefDatabase<IdeoIconDef>.GetNamedSilentFail("T6_IconB") ?? new IdeoIconDef { defName = "T6_IconB" };
            if (DefDatabase<IdeoIconDef>.GetNamedSilentFail("T6_IconB") == null) DefDatabase<IdeoIconDef>.Add(iconB);
            var memeB = DefDatabase<MemeDef>.GetNamedSilentFail("T6_MemeB") ?? new MemeDef { defName = "T6_MemeB" };
            if (DefDatabase<MemeDef>.GetNamedSilentFail("T6_MemeB") == null) DefDatabase<MemeDef>.Add(memeB);

            ideo1.name = "AlphaReformed";
            Require(HostSyncPublisher.ComputeIdeosSignature(im) != sigInitial, "name reform did not change signature");
            sigInitial = HostSyncPublisher.ComputeIdeosSignature(im);

            ideo1.iconDef = iconB;
            Require(HostSyncPublisher.ComputeIdeosSignature(im) != sigInitial, "icon reform did not change signature");
            sigInitial = HostSyncPublisher.ComputeIdeosSignature(im);

            ideo1.memes = [memeB];
            Require(HostSyncPublisher.ComputeIdeosSignature(im) != sigInitial, "meme reform did not change signature");
            sigInitial = HostSyncPublisher.ComputeIdeosSignature(im);

            ideo1.development.points = 7;
            Require(HostSyncPublisher.ComputeIdeosSignature(im) != sigInitial, "dev points change did not change signature");
            sigInitial = HostSyncPublisher.ComputeIdeosSignature(im);

            ideo1.development.reformCount = 2;
            Require(HostSyncPublisher.ComputeIdeosSignature(im) != sigInitial, "reformCount change did not change signature");

            // Mixed delta: same-ID reform on Ideo_1 + newly added Ideo_2
            var ideo2 = MakeTestIdeo(2, "Beta", 1, 0, "T6_IconA", "T6_MemeA");
            ideoList.Add(ideo2);

            Require(CallPublishReferences(pub, peers, 1, 2000, force: false), "mixed ideo delta publish failed");
            var msgs = DrainSubstateMessages(f);
            Require(msgs.Count == 1 && msgs[0].Kind == MapSubstateKind.WorldReferences &&
                    msgs[0].XmlPayload.Contains("<ideos>", StringComparison.Ordinal) &&
                    msgs[0].XmlPayload.Contains("AlphaReformed", StringComparison.Ordinal) &&
                    msgs[0].XmlPayload.Contains("Beta", StringComparison.Ordinal),
                "mixed ideo delta must contain both reformed Ideo_1 and newly added Ideo_2");

            // Next cycle must produce ZERO duplicate full packets
            Require(CallPublishReferences(pub, peers, 1, 3000, force: false), "post-ideo steady state failed");
            Require(DrainSubstateMessages(f).Count == 0, "post-ideo steady state emitted duplicate packet");

            // Verify NotifyIdeoBaselineCommitted prevents duplicate send after external commit
            ideo1.name = "AlphaExternal";
            pub.NotifyIdeoBaselineCommitted("<ideos/>", HostSyncPublisher.ComputeIdeosSignature(im));
            Require(CallPublishReferences(pub, peers, 1, 4000, force: false), "post-NotifyIdeoBaselineCommitted failed");
            Require(DrainSubstateMessages(f).Count == 0, "NotifyIdeoBaselineCommitted failed to suppress duplicate packet");
        }
        finally { pub.Reset(); }
    });
}
