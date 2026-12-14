using RimStream.Commands;
using RimWorld;
using Verse;
using static OfflineSession;

internal static class PawnRelayChecks
{
    private sealed class HealthSwitch : HediffComp
    {
        public int Calls;
        public void Apply(Gene gene, AbilityComp ability)
        {
            if (gene.pawn != Pawn || ability.parent.pawn != Pawn) throw new InvalidOperationException();
            Calls++;
        }
    }
    private sealed class Effect : AbilityComp;
    private sealed class Other : AbilityComp;
    private sealed class InheritedGene : Gene;

    internal static void Run(Action<string,Action> run)
    {
        foreach (string kind in new[] { "Gene", "HediffComp", "AbilityComp" })
        {
            run("Contract.PawnRelay." + kind, () => Exercise(kind, "Mod_示例Ω"));
            run("Contract.PawnRelay." + kind + ".Detached", () =>
            {
                object obj = kind switch { "Gene" => new InheritedGene(), "HediffComp" => new HealthSwitch(), _ => new Effect() };
                int map = 9;
                Require(!UniversalActionRelay.TryEncodeValue(obj, out _, ref map), "detached reference encoded");
            });
        }
        run("Contract.PawnRelay.HostDispatch", Dispatch);
        run("Contract.PawnRelay.GrantedAbility", Granted);
    }

    private sealed class Graph
    {
        internal readonly Pawn Pawn = Bare<Pawn>();
        internal readonly InheritedGene Gene;
        internal readonly HealthSwitch Health;
        internal readonly Effect Effect;
        internal Graph(string name)
        {
            Pawn.thingIDNumber = 302;
            Pawn.def = new ThingDef { defName = "TestPawn", category = ThingCategory.Pawn, thingClass = typeof(Pawn) };
            Pawn.health = Bare<Pawn_HealthTracker>();
            Pawn.health.hediffSet = new HediffSet(Pawn);
            Pawn.genes = new Pawn_GeneTracker(Pawn);
            Pawn.abilities = new Pawn_AbilityTracker(Pawn);
            var gd = new GeneDef { defName = name };
            Gene = new InheritedGene { pawn=Pawn, def=gd, loadID=11 };
            Pawn.genes.Xenogenes.Add(new InheritedGene { pawn=Pawn, def=gd, loadID=12 });
            Pawn.genes.Endogenes.Add(Gene);
            var hd = new HediffDef { defName = name };
            var h = new HediffWithComps { pawn=Pawn, def=hd, loadID=21 };
            Health = new HealthSwitch { parent=h };
            h.comps.Add(Health);
            Pawn.health.hediffSet.hediffs.Add(h);
            Pawn.health.hediffSet.hediffs.Add(new HediffWithComps { pawn=Pawn, def=hd, loadID=22 });
            var ad = new AbilityDef { defName = name };
            var a = new Ability { pawn=Pawn, def=ad, Id=31, comps=[] };
            Effect = new Effect { parent=a };
            a.comps.Add(new Other { parent=a });
            a.comps.Add(Effect);
            Pawn.abilities.abilities.Add(a);
            Pawn.abilities.abilities.Add(new Ability { pawn=Pawn, def=ad, Id=32, comps=[] });
            // Seed the vanilla read cache. Its rebuild queries DLC globals unavailable outside the engine.
            Set(typeof(Pawn_AbilityTracker),"allAbilitiesCached",new List<Ability>(Pawn.abilities.abilities),Pawn.abilities);
            Set(typeof(Pawn_AbilityTracker),"allAbilitiesCachedDirty",false,Pawn.abilities);
        }
        internal object Target(string kind) => kind switch
        {
            "Gene" => Gene, "AbilityComp" => Effect, "HediffComp" => Health, _ => throw new ArgumentException(kind)
        };
    }

    private static RelayArgValue Encode(object value)
    {
        int map = 9;
        Require(UniversalActionRelay.TryEncodeValue(value, out var arg, ref map), "encode failed");
        return arg;
    }

    private static void WithGraph(string name, Action<Graph,Graph> test)
    {
        var old = Current.Game;
        try
        {
            var map = Bare<Map>();
            map.uniqueID = 9;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            Current.Game = Bare<Game>();
            Set(typeof(Game),"maps",new List<Map>{map},Current.Game);
            var client = new Graph(name);
            var host = new Graph(name);
            map.listerThings.AllThings.Add(host.Pawn);
            test(client,host);
        }
        finally { Current.Game = old; }
    }

    internal static void Exercise(string kind, string name) => WithGraph(name, (client, host) =>
    {
        object from = client.Target(kind), expected = host.Target(kind);
        var type = from.GetType();
        Require(UniversalActionRelay.IsWireTypeSupported(type,true) && UniversalActionRelay.IsWireTypeSupported(type,false), "unsupported type");
        var value = Encode(from);
        var bytes = UniversalRelayCodec.EncodeEnvelope(new("Test::Relay()",RelayMode.HostOnly,value,[value]));
        Require(UniversalRelayCodec.TryDecodeEnvelope(bytes,out var env) && env.Args.Single()==value && env.Target==value,
            "wire identity changed");
        bool Read(RelayArgValue v, Type t) => UniversalActionRelay.TryDecodeValue(v,t,9,out var obj) && ReferenceEquals(obj,expected);
        void Reject(RelayArgValue v, Type t) => Require(!UniversalActionRelay.TryDecodeValue(v,t,9,out _),"accepted stale or ambiguous reference");
        host.Pawn.health.hediffSet.hediffs.Reverse();
        host.Pawn.abilities.abilities.Reverse();
        host.Pawn.abilities.AllAbilitiesForReading.Reverse();
        host.Effect.parent.comps.Reverse();
        Require(Read(env.Target,type) && Read(env.Args[0],typeof(object)), "cross-graph resolution failed");
        Reject(value with { StrA = name+"X" },type);
        Reject(value with { IntC = 9999 },type);
        Reject(value,typeof(Other));
        Reject(value with { StrB = "WrongType" },type);
        Reject(value with { IntB = 9998 },type);
        var invalid = UniversalRelayCodec.EncodeEnvelope(env with { Target=value with { IntC = -1 } });
        Require(!UniversalRelayCodec.TryDecodeEnvelope(invalid,out _),"negative member ID accepted");
        if (kind == "Gene")
        {
            host.Pawn.genes.Xenogenes[0].loadID = 11;
            Reject(value,type);
            host.Pawn.genes.Xenogenes[0].loadID = 12;
            host.Pawn.genes.Endogenes.Clear();
        }
        else if (kind == "HediffComp")
        {
            host.Health.parent.comps.Add(new HealthSwitch {parent=host.Health.parent});
            Reject(value,type);
            host.Health.parent.comps.RemoveAt(1);
            host.Pawn.health.hediffSet.hediffs.Remove(host.Health.parent);
        }
        else
        {
            host.Effect.parent.comps.Add(new Effect {parent=host.Effect.parent});
            Reject(value,type);
            host.Effect.parent.comps.RemoveAt(2);
            host.Effect.parent.comps.Remove(host.Effect);
        }
        Reject(value,type);
    });

    private static void Dispatch() => WithGraph("Dispatch", (client, host) =>
    {
        var method = typeof(HealthSwitch).GetMethod(nameof(HealthSwitch.Apply))!;
        Require(UniversalActionRelay.Register(method, RelayMode.HostOnly),"registration failed");
        var envelope = new RelayCallEnvelope(UniversalRelayCodec.BuildMethodKey(method),RelayMode.HostOnly,
            Encode(client.Health),[Encode(client.Gene),Encode(client.Effect)]);
        var act = new ColonyStateActionPayload(1,9,0,ColonyStateActionKind.UniversalMethodRelay,0,0,"",
            UniversalRelayCodec.EncodeEnvelopeToBase64(envelope));
        Require(UniversalActionRelay.TryApplyAction(act,false) && host.Health.Calls==0,"client mutated state");
        Require(UniversalActionRelay.TryApplyAction(act,true) && host.Health.Calls==1 && client.Health.Calls==0,"host dispatch failed");
        host.Effect.parent.comps.Clear();
        Require(!UniversalActionRelay.TryApplyAction(act,true) && host.Health.Calls==1,"stale argument invoked");
    });

    private static void Granted() => WithGraph("Granted", (client,host) =>
    {
        var ability = host.Effect.parent;
        host.Pawn.abilities.abilities.Remove(ability);
        Require(host.Pawn.abilities.AllAbilitiesForReading.Contains(ability), "grant absent in read cache");
        host.Health.parent.def.abilities = [ability.def];
        Set(typeof(Hediff),"abilities",new List<Ability>{ability},host.Health.parent);
        Require(UniversalActionRelay.TryDecodeValue(Encode(client.Effect.parent),typeof(Ability),9,out var a) &&
            ReferenceEquals(a,ability),"granted ability missing");
        Require(UniversalActionRelay.TryDecodeValue(Encode(client.Effect),typeof(Effect),9,out var e) &&
            ReferenceEquals(e,host.Effect),"granted ability component missing");
    });
}
