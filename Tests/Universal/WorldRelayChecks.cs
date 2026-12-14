using static OfflineSession;
using RimStream.Commands;
using RimStream.Sync;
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
}
