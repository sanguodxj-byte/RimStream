using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimWorld;
using Verse;

namespace RimCoop.Sync;

// One projection of transient component state. Only the host owns SpellRun and its gameplay callbacks.
internal sealed class ManaPresentationAdapter : RuntimePresentation
{
    private const byte Holding = 1, Speech = 2, Sense = 3;
    private static readonly ConditionalWeakTable<Map, HashSet<(int Actor, string Spell)>> ActiveHolds = new();
    internal override bool OwnsUpdate => false;
    internal override bool OwnsOnGui => false;
    private readonly Type run, spell, castComp, sensing, castDriver;
    private readonly FieldInfo speechRun, senses, current, caster, definition, start, mapField, castTicks,
        cancelled, holding, senseCaster, spot, radius, endTick, cast, steer;
    private readonly ConstructorInfo speechCtor;
    private readonly MethodInfo context, pick, check, stop, redirect;

    private const BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static MethodInfo Static(Type type, string name, params Type[] args) =>
        type.GetMethod(name, AllStatic, null, args, null) ?? throw new MissingMethodException(type.FullName, name);

    private static ThingComp? UniqueComp(ThingWithComps owner, Type type)
    {
        ThingComp? result = null;
        if (owner.AllComps == null) return null;
        foreach (var candidate in owner.AllComps)
        {
            if (!type.IsInstanceOfType(candidate)) continue;
            if (result != null) return null;
            result = candidate;
        }
        return result;
    }

    private static Pawn? ControlledPawn(int peer, Map map, int id) =>
        id > 0 && EntityLookup.FindThingOnMap(map, id) is Pawn { Spawned: true, Dead: false } p &&
        p.Map == map && p.Faction == Faction.OfPlayerSilentFail && p.Faction != null &&
        MirrorInteractionGuard.CanPeerMutateEntityOnHost(peer, p) ? p : null;

    internal ManaPresentationAdapter(Type type) : base(7, type, "speeches")
    {
        Type Lookup(string name) => type.Assembly.GetType("ManaOdyssey." + name, true)!;
        run = Lookup("SpellRun");
        spell = Lookup("SpellDef");
        castComp = Lookup("CompManaCast");
        castDriver = Lookup("JobDriver_ManaCast");
        speechRun = Field(Element, "run", run);
        speechCtor = Element.GetConstructor([run]) ?? throw new MissingMethodException("Speech constructor");
        senses = Field(type, "senses");
        sensing = senses.FieldType.GetGenericArguments().Single();
        senseCaster = Field(sensing, "caster", typeof(Pawn));
        spot = Field(sensing, "spot", typeof(IntVec3));
        radius = Field(sensing, "radius", typeof(float));
        endTick = Field(sensing, "endTick", typeof(int));
        current = Field(castComp, "current", run);
        caster = Field(run, "caster", typeof(Pawn));
        definition = Field(run, "spell", spell);
        mapField = Field(run, "map", typeof(Map));
        start = Field(run, "startTick", typeof(int));
        castTicks = Field(run, "castTicks", typeof(int));
        cancelled = Field(run, "cancelled", typeof(bool));
        holding = Field(run, "holding", typeof(bool));
        cast = Field(spell, "cast");
        steer = Field(cast.FieldType, "steer", typeof(bool));
        stop = Method(run, "EndHold", Type.EmptyTypes);
        redirect = Method(run, "Steer", [typeof(LocalTargetInfo)]);
        var ctx = Lookup("SpellContext");
        var aim = Lookup("ManaAim");
        context = Static(Lookup("ManaCastUtility"), "ContextFor", typeof(Pawn), spell);
        check = Static(aim, "CanAim", ctx, typeof(LocalTargetInfo));
        pick = Static(aim, "Pick", ctx, typeof(Action<LocalTargetInfo>), typeof(bool));
    }

    internal void BindControls()
    {
        if (!ModCompatRelayBridge.IsOptionalAdapterEnabled(ModCompatRelayBridge.AManaOdysseyAdapterId))
        {
            Log.Message("[RimCoop.ModCompat] ManaPresentationAdapter controls skipped because optional adapter 'AManaOdyssey' is disabled.");
            return;
        }
        static TransactionResource[] Resources(int peer, Map map, InteractionOrder order) =>
            [TransactionResource.Entity(order.OwnerId)];
        HostInteractionBus.Register("runtime.stop", Execute, resources: Resources, provider: castComp);
        HostInteractionBus.Register("runtime.steer", Execute, resources: Resources, provider: castComp);
    }

    private object? Active(Pawn pawn)
    {
        var comp = UniqueComp(pawn, castComp);
        var value = comp == null ? null : current.GetValue(comp);
        return value != null && holding.GetValue(value) is true && cancelled.GetValue(value) is false &&
            ReferenceEquals(caster.GetValue(value), pawn) ? value : null;
    }

    private bool CanSteer(Def def) => cast.GetValue(def) is { } settings && steer.GetValue(settings) is true;

    private HostInteractionBus.Outcome Execute(int peer, Map map, InteractionOrder order)
    {
        var pawn = ControlledPawn(peer, map, order.OwnerId);
        if (pawn == null || pawn.Downed || pawn.CurJob?.loadID != order.Expected ||
            MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, castComp) != Mirror.DefDegradationReason.None ||
            Active(pawn) is not { } active || (int)start.GetValue(active)! != order.SourceId ||
            definition.GetValue(active) is not Def def || def.defName != order.Key ||
            !ReferenceEquals(mapField.GetValue(active), map)) return HostInteractionBus.Outcome.Denied;
        if (order.Action == "runtime.stop")
        {
            stop.Invoke(active, null);
            return HostInteractionBus.Outcome.Done;
        }
        var cell = new IntVec3(order.X, 0, order.Z);
        if (!CanSteer(def) || !cell.InBounds(map) ||
            !MirrorInteractionGuard.CanPeerTargetOnHost(peer, map.uniqueID, cell.x, cell.z, order.MemberId))
            return HostInteractionBus.Outcome.Denied;
        LocalTargetInfo target = cell;
        if (order.MemberId > 0)
        {
            var t = EntityLookup.FindThingOnMap(map, order.MemberId);
            if (t == null || !t.Spawned || t.Map != map ||
                !MirrorInteractionGuard.CanPeerTargetOnHost(peer, map.uniqueID, t.Position.x, t.Position.z, order.MemberId))
                return HostInteractionBus.Outcome.Denied;
            target = t;
        }
        var ctx = context.Invoke(null, [pawn, def]);
        if (ctx == null || check.Invoke(null, [ctx, target]) is not true) return HostInteractionBus.Outcome.Denied;
        redirect.Invoke(active, [target]);
        return HostInteractionBus.Outcome.Done;
    }

    protected override void Collect(MapComponent component, List<RuntimeSignal> output)
    {
        var map = component.map;
        if (map.mapPawns?.AllPawnsSpawned is { } actors)
        {
            foreach (var p in actors)
            {
                if (output.Count >= MapVisualFrame.MaxInstances) return;
                if (p.CurJob?.def?.driverClass is not { } driver || !castDriver.IsAssignableFrom(driver) ||
                    p.Faction == null || p.Faction != Faction.OfPlayerSilentFail || HeldState(p) is not { } active) continue;
                output.Add(active);
            }
        }
        foreach (var item in Items(component))
        {
            if (output.Count >= MapVisualFrame.MaxInstances) return;
            if (item == null || speechRun.GetValue(item) is not { } speech ||
                caster.GetValue(speech) is not Pawn p || !p.Spawned || p.Map != map ||
                definition.GetValue(speech) is not Def def) continue;
            output.Add(new(Speech, p.thingIDNumber, def.defName, (int)start.GetValue(speech)!,
                (int)castTicks.GetValue(speech)!, Flag: cancelled.GetValue(speech) is true));
        }
        foreach (var item in (IList)senses.GetValue(component)!)
        {
            if (output.Count >= MapVisualFrame.MaxInstances) return;
            if (item == null || senseCaster.GetValue(item) is not Pawn p || spot.GetValue(item) is not IntVec3 at) continue;
            output.Add(new(Sense, p.thingIDNumber, "sense", 0, (int)endTick.GetValue(item)!, at.x, at.z, (float)radius.GetValue(item)!));
        }
    }

    internal RuntimeSignal? HeldState(Pawn pawn)
    {
        if (pawn.CurJob == null || Active(pawn) is not { } active || definition.GetValue(active) is not Def def)
            return null;
        return new RuntimeSignal(Holding, pawn.thingIDNumber, def.defName, (int)start.GetValue(active)!,
            pawn.CurJob.loadID, Flag: CanSteer(def));
    }

    internal static bool IsHolding(Map map, int actor, string spellName) =>
        ActiveHolds.TryGetValue(map, out var active) && active.Contains((actor, spellName));

    internal override MapVisualPlayback Create(Map map, MapComponent component) => new Player(this, map, component);

    private sealed class Player(ManaPresentationAdapter api, Map ownerMap, MapComponent component) : Playback(ownerMap, api.Channel)
    {
        protected override bool Valid(RuntimeSignal[] samples) => samples.All(s => s.Kind switch
        {
            Holding => s.Token >= 0,
            Speech => s.Token >= 0,
            Sense => s.Value is > 0 and <= 1000 && new IntVec3(s.X, 0, s.Z).InBounds(map),
            _ => false
        });

        protected override bool Expired(RuntimeSignal s, int tick) => s.Kind == Sense && tick >= s.Token;
        protected override Def? ResolveDefinition(RuntimeSignal s) =>
            s.Kind == Sense ? null : GenDefDatabase.GetDefSilentFail(api.spell, s.Key);

        protected override Action? Attach(RuntimeSignal s, Thing? actor, Def? def)
        {
            var pawn = actor as Pawn;
            if (s.Kind == Sense)
            {
                var item = Activator.CreateInstance(api.sensing)!;
                api.senseCaster.SetValue(item, pawn);
                api.spot.SetValue(item, new IntVec3(s.X, 0, s.Z));
                api.radius.SetValue(item, s.Value);
                api.endTick.SetValue(item, s.Token);
                var list = (IList)api.senses.GetValue(component)!;
                list.Add(item);
                return () => list.Remove(item);
            }
            if (pawn == null || def == null) return null;
            if (s.Kind == Holding)
            {
                var holds = ActiveHolds.GetOrCreateValue(map);
                var holdKey = (s.Actor, s.Key);
                holds.Add(holdKey);
                SetControls(s.Actor, Buttons(s, pawn, def));
                return () =>
                {
                    holds.Remove(holdKey);
                    RemoveControls(s.Actor);
                };
            }
            // A presentation-only descriptor for the native text renderer. Never attach it to a pawn.
            object descriptor = Activator.CreateInstance(api.run)!;
            api.caster.SetValue(descriptor, pawn);
            api.mapField.SetValue(descriptor, map);
            api.definition.SetValue(descriptor, def);
            api.start.SetValue(descriptor, s.Start);
            api.castTicks.SetValue(descriptor, s.Token);
            api.cancelled.SetValue(descriptor, s.Flag);
            object speech = api.speechCtor.Invoke([descriptor]);
            var speeches = api.Items(component);
            speeches.Add(speech);
            return () => speeches.Remove(speech);
        }

        private List<RuntimeCommand> Buttons(RuntimeSignal s, Pawn pawn, Def def)
        {
            var order = new InteractionOrder("runtime.stop", map.uniqueID, s.Actor, s.Start, Expected: s.Token, Key: s.Key);
            bool StillCurrent() => IsBound(s, pawn, def) &&
                pawn.Spawned && pawn.Map == map && Find.CurrentMap == map &&
                !CoopPresenceManager.IsLocalSpectator && MirrorInteractionGuard.EvaluateClientEntity(pawn).CanMutate;
            string fallbackLabel = def.label ?? def.defName;
            var buttons = new List<RuntimeCommand>
            {
                new() { defaultLabel = LanguageDatabase.activeLanguage != null ? "RimCoop_RuntimeStop".Translate(def.LabelCap) : fallbackLabel,
                    groupable = false,
                    icon = TexCommand.ClearPrioritizedWork,
                    action = () => { if (StillCurrent()) HostInteractionBus.Submit(order); } }
            };
            if (s.Flag)
                buttons.Add(new RuntimeCommand
                {
                    defaultLabel = LanguageDatabase.activeLanguage != null ? "RimCoop_RuntimeSteer".Translate(def.LabelCap) : fallbackLabel,
                    groupable = false,
                    icon = TexCommand.Attack,
                    action = () =>
                    {
                        if (!StillCurrent() || api.context.Invoke(null, [pawn, def]) is not { } ctx) return;
                        Action<LocalTargetInfo> picked = t =>
                        {
                            if (!StillCurrent() || !t.IsValid) return;
                            HostInteractionBus.Submit(order with { Action = "runtime.steer",
                                MemberId = t.Thing?.thingIDNumber ?? -1, X = t.Cell.x, Z = t.Cell.z });
                        };
                        if (Find.Targeter?.IsTargeting == true)
                            Find.Targeter.StopTargeting();
                        api.pick.Invoke(null, [ctx, picked, false]);
                    }
                });
            return buttons;
        }

    }
}
