using System.Collections;
using System.Reflection;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using UnityEngine;
using Verse;
using Outcome = RimCoop.Commands.HostInteractionBus.Outcome;

namespace RimCoop.Commands;

// Optional bindings only. All input, transport, deduplication, loading and presentation use shared hooks.
internal static class ManaInteractionBridge
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    internal static MethodInfo Static(Type type, string name, params Type[] args) =>
        type.GetMethod(name, All & ~BindingFlags.Instance, null, args, null) ?? throw new MissingMethodException(type.FullName, name);
    private static MethodInfo Instance(Type type, string name, params Type[] args) =>
        type.GetMethod(name, All & ~BindingFlags.Static, null, args, null) ?? throw new MissingMethodException(type.FullName, name);
    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, All) ?? throw new MissingFieldException(type.FullName, name);
    private static Type Required(Assembly module, string name) => module.GetType("ManaOdyssey." + name, true)!;

    internal static ThingComp? UniqueComp(ThingWithComps owner, Type type)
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

    internal static Pawn? ControlledPawn(int peer, Map map, int id) =>
        id > 0 && EntityLookup.FindThingOnMap(map, id) is Pawn { Spawned: true, Dead: false } p &&
        p.Map == map && p.Faction == Faction.OfPlayerSilentFail && p.Faction != null &&
        MirrorInteractionGuard.CanPeerMutateEntityOnHost(peer, p) ? p : null;

    internal static bool IsBound { get; private set; }

    internal static void ResetBoundFlagForTest() => IsBound = false;

    internal static void Bind(Assembly module)
    {
        if (!ModCompatRelayBridge.IsOptionalAdapterEnabled(ModCompatRelayBridge.AManaOdysseyAdapterId))
        {
            Log.Message("[RimCoop.ModCompat] ManaInteractionBridge skipped because optional adapter 'AManaOdyssey' is disabled.");
            return;
        }
        IsBound = true;
        // Install read-only fallbacks first, independently of private field/method availability.
        if (module.GetType("ManaOdyssey.Command_ShadowKeep") is { } command)
            HostInteractionBus.RegisterTargetCommand(command, null);
        foreach (string name in new[] { "Window_Spellforge", "Window_ShadowKeep" })
            if (module.GetType("ManaOdyssey.Hud." + name) is { } window)
                HostInteractionBus.RegisterWindowInput(window, null);
        if (module.GetType("ManaOdyssey.Hud.Window_CouncilLetter") is { } letter)
            HostInteractionBus.RegisterConfirmation(letter, (_, _) => Reject);
        void Optional(string feature, Action install)
        {
            try { install(); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.OptionalReflection, "Interaction.Bind." + feature, ex);
            }
        }
        Optional("Payment", () => BindPayment(module));
        Optional("Forge", () => new Forge(module).Register());
        Optional("Container", () => new Army(module).Register());
    }

    private static void Reject() => HostInteractionBus.Notify(InteractionResult.Rejected);

    private static void CloseAfterSuccess(Window window)
    {
        if (window.IsOpen) window.Close(false);
    }

    private static bool OwnedBy(Window window, Action? callback)
    {
        for (var t = callback?.Method.DeclaringType; t != null; t = t.DeclaringType)
            if (t.IsInstanceOfType(window)) return true;
        return false;
    }

    private static void BindPayment(Assembly module)
    {
        Type manager = Required(module, "Council.GameComponent_Notoriety");
        Type window = Required(module, "Hud.Window_CouncilLetter");
        var get = Static(manager, "get_Self");
        var getMap = Static(manager, "get_BribeMap");
        var fee = Instance(manager, "BribeFee");
        var pay = Instance(manager, "Bribe");
        HostInteractionBus.RegisterConfirmation(window, (owner, box) =>
        {
            if (!OwnedBy(owner, box.buttonAAction) || box.buttonADestructive) return Reject;
            if (get.Invoke(null, null) is not { } state || getMap.Invoke(null, null) is not Map map ||
                fee.Invoke(state, null) is not int quoted) return () => HostInteractionBus.Notify(InteractionResult.Rejected);
            var order = new InteractionOrder("council.pay", map.uniqueID, Expected: quoted);
            return () =>
            {
                if (!ReferenceEquals(map, getMap.Invoke(null, null))) { HostInteractionBus.Notify(InteractionResult.Rejected); return; }
                HostInteractionBus.Submit(order, () => CloseAfterSuccess(owner));
            };
        });
        HostInteractionBus.Register("council.pay", (peer, map, request) =>
        {
            if (MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, manager) != DefDegradationReason.None ||
                !map.IsPlayerHome || getMap.Invoke(null, null) != map || get.Invoke(null, null) is not { } state ||
                fee.Invoke(state, null) is not int amount || !HostInteractionBus.TryPayQuoted(request.Expected,
                    amount, () => pay.Invoke(state, null) is true)) return Outcome.Denied;
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.ModComponents);
            return Outcome.Done;
        }, resources: (_, map, _) => [new("mana.council", 0), new("silver", map.uniqueID)], provider: manager);
    }

    private sealed class Army
    {
        private readonly Type window, compType, command;
        private readonly FieldInfo commandPawn, commandArmy;
        private readonly MethodInfo learnedKeep;
        private readonly Type core;
        private readonly FieldInfo mage, army;
        private readonly FieldInfo keep, soldiers;
        private readonly MethodInfo store, summon, dismiss;

        internal Army(Assembly assembly)
        {
            window = Required(assembly, "Hud.Window_ShadowKeep");
            command = Required(assembly, "Command_ShadowKeep");
            commandPawn = Field(command, "pawn");
            commandArmy = Field(command, "army");
            core = Required(assembly, "Core.CompManaCore");
            learnedKeep = Static(command, "SpellOf", core);
            mage = Field(window, "mage");
            army = Field(window, "army");
            compType = Required(assembly, "CompDeathMagic");
            // The native getters allocate a container or prune dead pawns. UI reads must not mutate the mirror.
            keep = Field(compType, "keep");
            soldiers = Field(compType, "soldiers");
            var api = Required(assembly, "DeathMagic");
            store = Static(api, "Store", typeof(Pawn), typeof(Pawn), compType);
            summon = Static(api, "Summon", typeof(Pawn), typeof(Pawn), compType);
            dismiss = Static(api, "Dismiss", typeof(Pawn), typeof(Pawn), compType);
        }

        internal void Register()
        {
            WindowLifecycleHub.RegisterAddPrefix("RimCoop.Container." + window.FullName, Open);
            foreach (var action in new[] { "army.store", "army.summon", "army.dismiss" })
                HostInteractionBus.Register(action, Execute, resources: (_, _, order) =>
                    [TransactionResource.Entity(order.MemberId), TransactionResource.Entity(order.SourceId, shared: true),
                        TransactionResource.Entity(order.OwnerId, shared: true)], provider: compType);
            HostInteractionBus.RegisterTargetCommand(command, PickMember);
            HostInteractionBus.MarkWindowReplaced(window);
        }

        private void PickMember(Command cmd)
        {
            if (commandPawn.GetValue(cmd) is not Pawn { Spawned: true } actor || actor.Map != Find.CurrentMap ||
                !MirrorInteractionGuard.EvaluateClientEntity(actor).CanMutate) { Reject(); return; }
            var map = actor.Map;
            int source = (commandArmy.GetValue(cmd) as ThingComp)?.parent?.thingIDNumber ?? actor.thingIDNumber;
            if (Resolve(actor, source) is not { } comp || !MirrorInteractionGuard.EvaluateClientEntity(comp.parent).CanMutate)
            { Reject(); return; }
            bool Allowed(Pawn member) => actor.Spawned && actor.Map == map && Find.CurrentMap == map &&
                ReferenceEquals(Resolve(actor, source), comp) && member.Spawned && member.Map == map &&
                !member.Dead && Members(comp, false).Contains(member) &&
                MirrorInteractionGuard.EvaluateClientEntity(member).CanMutate;
            if (!Members(comp, false).Any(Allowed)) { Reject(); return; }
            Find.Targeter.BeginTargeting(new TargetingParameters
            {
                canTargetPawns = true, canTargetBuildings = false, canTargetItems = false,
                canTargetLocations = false, mapObjectTargetsMustBeAutoAttackable = false,
                validator = t => t.Thing is Pawn member && Allowed(member)
            }, t =>
            {
                if (t.Thing is Pawn member && Allowed(member))
                    HostInteractionBus.Submit(new("army.store", map.uniqueID, actor.thingIDNumber, source, member.thingIDNumber));
                else Reject();
            });
        }

        private ThingComp? Resolve(Pawn actor, int source)
        {
            if (source == actor.thingIDNumber) return UniqueComp(actor, compType);
            if (actor.equipment?.Primary is { } weapon && weapon.thingIDNumber == source)
                return UniqueComp(weapon, compType);
            var apparel = actor.apparel?.WornApparel?.FirstOrDefault(a => a.thingIDNumber == source);
            return apparel == null ? null : UniqueComp(apparel, compType);
        }

        private IEnumerable<Pawn> Members(ThingComp comp, bool inside) =>
            (inside ? keep : soldiers).GetValue(comp) is IEnumerable items ? items.OfType<Pawn>() : [];

        private bool Open(Window w)
        {
            if (!window.IsInstanceOfType(w) || !MirrorWorldBootstrap.IsCurrentGameMirror) return true;
            if (!MirrorWorldBootstrap.IsMirrorWorldReady || mage.GetValue(w) is not Pawn { Spawned: true } actor ||
                !MirrorInteractionGuard.EvaluateClientEntity(actor).CanMutate) return false;
            var map = actor.Map;
            int source = (army.GetValue(w) as ThingComp)?.parent?.thingIDNumber ?? actor.thingIDNumber;
            IReadOnlyList<ContainerOrderWindow.Row>? Read()
            {
                if (!actor.Spawned || actor.Map != map || map.Disposed || Resolve(actor, source) is not { } comp ||
                    !MirrorInteractionGuard.EvaluateClientEntity(actor).CanMutate ||
                    !MirrorInteractionGuard.EvaluateClientEntity(comp.parent).CanMutate) return null;
                var rows = new List<ContainerOrderWindow.Row>();
                foreach (var p in Members(comp, true))
                    if (!p.Dead && !p.Destroyed) rows.Add(new(p.thingIDNumber, p.LabelShortCap, true));
                foreach (var p in Members(comp, false))
                    if (p.Spawned && !p.Dead && p.Map == map) rows.Add(new(p.thingIDNumber, p.LabelShortCap, false));
                return rows;
            }
            InteractionOrder Order(int id, bool inside, bool remove) =>
                new(remove ? "army.dismiss" : inside ? "army.summon" : "army.store",
                    map.uniqueID, actor.thingIDNumber, source, id);
            Find.WindowStack.Add(new ContainerOrderWindow("RimCoop_HeldUnits".Translate(actor.LabelShortCap), Read, Order));
            return false;
        }

        private Outcome Execute(int peer, Map map, InteractionOrder request)
        {
            var actor = ControlledPawn(peer, map, request.OwnerId);
            if (actor == null || !actor.IsColonistPlayerControlled || Resolve(actor, request.SourceId) is not { } comp ||
                (comp.parent == actor && learnedKeep.Invoke(null, [UniqueComp(actor, core)]) == null) ||
                MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, compType) != DefDegradationReason.None ||
                !MirrorInteractionGuard.CanPeerMutateEntityOnHost(peer, comp.parent)) return Outcome.Denied;
            bool inside = request.Action != "army.store";
            var operation = inside ? (request.Action == "army.summon" ? summon : dismiss) : store;
            bool Allowed(Pawn unit) => unit != actor && !unit.Dead && !unit.Destroyed &&
                (inside ? !unit.Spawned : unit.Spawned && unit.Map == map) &&
                (inside ? Members(comp, false).Contains(unit) : !Members(comp, true).Contains(unit)) &&
                MirrorInteractionGuard.CanPeerMutateEntityOnHost(peer, unit);
            bool Start(Pawn unit) => operation.Invoke(null, [actor, unit, comp]) is not false;
            bool Done(Pawn unit) => operation == dismiss ? unit.Destroyed :
                operation == store ? !unit.Spawned && Members(comp, true).Contains(unit) :
                unit.Spawned && unit.Map == map && !Members(comp, true).Contains(unit);
            var result = ContainerOrder.Begin(Members(comp, inside), request.MemberId, p => p.thingIDNumber,
                Allowed, Start, Done, () => Refresh(actor, map));
            // Native Store/Summon timers take 36/42 game ticks. Allow a full extra
            // second after their due tick before retiring a cancelled operation.
            return !result.Accepted ? result : result with
            {
                ReleaseTick = Find.TickManager.TicksGame + 102,
                Invalidated = () => map.Disposed || comp.parent.Destroyed
            };
        }
    }

    private static void Refresh(Pawn owner, Map map)
    {
        if (!owner.Spawned || owner.Map != map || map.Disposed) return;
        HostSyncPublisher.PublishPawnCorrection(map, owner, null);
    }

    private sealed class Forge
    {
        private readonly Type window, manager, spell, coreType, castType;
        private readonly FieldInfo lookedAt, mage, owner, id;
        private readonly MethodInfo get, all, name, delete, unregister, cost, inscribe, controlAt;
        private readonly FieldInfo hot, scale, built, same, can, draft, nextId;
        private readonly FieldInfo current, requests, preparedSpell, contextSpell;
        private readonly int primaryButton, noButton;
        private readonly ManaRecipeCodec codec;
        private readonly FieldInfo[] dictionaries, sets, caches;

        internal Forge(Assembly assembly)
        {
            window = Required(assembly, "Hud.Window_Spellforge");
            manager = Required(assembly, "Forge.GameComponent_Spellforge");
            var recipe = Required(assembly, "Forge.SpellRecipe");
            codec = new ManaRecipeCodec(recipe);
            inscribe = Instance(manager, "Inscribe", recipe, typeof(Pawn));
            nextId = Field(manager, "nextId");
            hot = Field(window, "hot");
            scale = Field(window, "s");
            draft = Field(window, "recipe");
            built = Field(window, "b");
            same = Field(built.FieldType, "same");
            can = Field(built.FieldType, "can");
            primaryButton = (int)Field(window, "IdAct").GetRawConstantValue()!;
            noButton = (int)Field(window, "IdNone").GetRawConstantValue()!;
            controlAt = Instance(window, "ControlAt", typeof(Vector2));
            spell = Required(assembly, "SpellDef");
            coreType = Required(assembly, "Core.CompManaCore");
            castType = Required(assembly, "CompManaCast");
            current = Field(castType, "current");
            requests = Field(castType, "requests");
            preparedSpell = Field(castType, "preparedSpell");
            contextSpell = Field(Required(assembly, "SpellContext"), "spell");
            lookedAt = Field(window, "lookedAt");
            mage = Field(window, "pawn");
            owner = Field(recipe, "owner");
            id = Field(recipe, "id");
            get = Static(manager, "get_Get");
            all = Instance(manager, "get_All");
            name = Instance(recipe, "get_DefName");
            delete = Instance(manager, "Delete", recipe);
            unregister = Static(manager, "Unregister", spell);
            cost = Static(Required(assembly, "Forge.Spellforge"), "Cost", recipe);
            dictionaries = [Field(coreType, "spells"), Field(castType, "ready"), Field(castType, "uiReady")];
            sets = [Field(castType, "autoCast"), Field(castType, "hidden")];
            caches = [Field(coreType, "bonuses"), Field(coreType, "castable")];
        }

        internal void Register()
        {
            DynamicDefinitionLifecycle.Register(manager, Entries, Rebind, definition =>
            {
                if (ReferenceEquals(GenDefDatabase.GetDefSilentFail(spell, definition.defName), definition))
                    unregister.Invoke(null, [definition]);
            });
            static TransactionResource[] Resources(int peer, Map map, InteractionOrder order) =>
                [new("mana.spellbook", 0), TransactionResource.Entity(order.OwnerId)];
            HostInteractionBus.Register("definition.retire", Execute, resources: Resources, provider: manager);
            HostInteractionBus.Register("definition.create", Execute, draft: true, resources: Resources, provider: manager);
            HostInteractionBus.RegisterConfirmation(window, (w, box) =>
            {
                if (!box.buttonADestructive || !OwnedBy(w, box.buttonAAction)) return Reject;
                if (lookedAt.GetValue(w) is not { } r || mage.GetValue(w) is not Pawn { Spawned: true } p ||
                    owner.GetValue(r) != p || !MirrorInteractionGuard.EvaluateClientEntity(p).CanMutate)
                    return () => HostInteractionBus.Notify(InteractionResult.Rejected);
                var order = new InteractionOrder("definition.retire", p.Map.uniqueID, p.thingIDNumber,
                    MemberId: (int)id.GetValue(r)!, Expected: (int)cost.Invoke(null, [r])!, Key: RecipeKey(r));
                return () =>
                {
                    if (!ReferenceEquals(lookedAt.GetValue(w), r) || !p.Spawned || p.Map.uniqueID != order.MapId ||
                        RecipeKey(r) != order.Key ||
                        !MirrorInteractionGuard.EvaluateClientEntity(p).CanMutate)
                    {
                        HostInteractionBus.Notify(InteractionResult.Rejected);
                        return;
                    }
                    UniversalConfigDialogRelay.FlushTrackedWindowDiffs(w, advanceBaseline: true);
                    HostInteractionBus.Submit(order, () => CloseAfterSuccess(w));
                };
            });
            HostInteractionBus.RegisterWindowInput(window, OnInput);
        }

        private string RecipeKey(object recipe) => name.Invoke(recipe, null) + "/" + codec.Fingerprint(recipe);

        private void OnInput(Window w)
        {
            var ev = Event.current;
            if (ev.type != EventType.MouseUp || ev.button != 0 || (int)hot.GetValue(w)! != primaryButton) return;
            var state = built.GetValue(w);
            if (state != null && same.GetValue(state) is true) return; // Native confirmation is bound separately.
            // Consume the release before native Inscribe can assign a mirror-local ID.
            hot.SetValue(w, noButton);
            var point = ev.mousePosition;
            ev.Use();
            float zoom = (float)scale.GetValue(w)!;
            if (!(zoom > 0) || (int)controlAt.Invoke(w, [point / zoom])! != primaryButton) return;
            if (state == null || can.GetValue(state) is not true ||
                mage.GetValue(w) is not Pawn { Spawned: true } pawn ||
                !MirrorInteractionGuard.EvaluateClientEntity(pawn).CanMutate ||
                get.Invoke(null, null) is not { } provider || draft.GetValue(w) is not { } recipe)
            { Reject(); return; }
            var order = new InteractionOrder("definition.create", pawn.Map.uniqueID, pawn.thingIDNumber,
                SourceId: (int)nextId.GetValue(provider)!, Expected: (int)cost.Invoke(null, [recipe])!,
                Key: Convert.ToBase64String(codec.Encode(recipe)));
            HostInteractionBus.Submit(order, () => CloseAfterSuccess(w));
        }

        private IEnumerable<object> Recipes(object component) => ((IEnumerable)all.Invoke(component, null)!).Cast<object>();

        private Outcome Execute(int peer, Map map, InteractionOrder order)
        {
            var pawn = ControlledPawn(peer, map, order.OwnerId);
            if (pawn == null || MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peer, manager) != DefDegradationReason.None ||
                get.Invoke(null, null) is not { } component) return Outcome.Denied;
            var baseline = ExposableDiffSession.CaptureGlobalComponent((IExposable)component);
            if (baseline == null) return Outcome.Denied;
            if (order.Action == "definition.create")
            {
                // A stale draft must not spend points twice. The native host allocates the ID.
                if (order.SourceId <= 0 || order.SourceId != (int)nextId.GetValue(component)! ||
                    codec.Decode(order.Key) is not { } proposal ||
                    (int)cost.Invoke(null, [proposal])! != order.Expected ||
                    !codec.Allowed(pawn, proposal, d => MirrorPartialStateGuard.ClassifyDefOnHost(peer, d) == DefDegradationReason.None) ||
                    inscribe.Invoke(component, [proposal, pawn]) is not Def) return Outcome.Denied;
            }
            else
            {
                var recipe = ContainerOrder.Unique(Recipes(component), order.MemberId, r => (int)id.GetValue(r)!);
                if (recipe == null || owner.GetValue(recipe) != pawn || RecipeKey(recipe) != order.Key ||
                    (int)cost.Invoke(null, [recipe])! != order.Expected ||
                    delete.Invoke(component, [recipe]) is not true) return Outcome.Denied;
            }
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.ModComponents);
            // Register dynamic Defs before the owner snapshot resolves LookMode.Def.
            if (baseline.TryBuildEdit(out _, out string encoded))
                ColonyStateSync.EmitStateAction(false, baseline.MapId, ColonyStateActionKind.ModGlobalComponentScribe,
                    0, baseline.Scope, baseline.ShortName, encoded);
            Refresh(pawn, map);
            return Outcome.Done;
        }

        private IEnumerable<DynamicDefinitionLifecycle.Entry> Entries(object component)
        {
            foreach (object recipe in Recipes(component))
                if (owner.GetValue(recipe) is Pawn p && name.Invoke(recipe, null) is string key &&
                    GenDefDatabase.GetDefSilentFail(spell, key) is { } def)
                    yield return new(key, def, p);
        }

        private void Rebind(Pawn pawn, Def previous, Def? replacement)
        {
            var core = UniqueComp(pawn, coreType);
            var castComp = UniqueComp(pawn, castType);
            foreach (var field in dictionaries)
            {
                var comp = field.DeclaringType == coreType ? core : castComp;
                if (comp == null || field.GetValue(comp) is not IDictionary entries || !entries.Contains(previous)) continue;
                object? value = entries[previous];
                entries.Remove(previous);
                if (replacement != null && !entries.Contains(replacement)) entries[replacement] = value;
            }
            if (castComp != null)
            {
                if (requests.GetValue(castComp) is IDictionary queue)
                    foreach (var key in queue.Keys.Cast<object>().ToArray())
                        if (queue[key] is { } context && ReferenceEquals(contextSpell.GetValue(context), previous))
                        {
                            if (replacement == null) queue.Remove(key);
                            else contextSpell.SetValue(context, replacement);
                        }
                if (current.GetValue(castComp) is { } run && ReferenceEquals(contextSpell.GetValue(run), previous))
                {
                    if (replacement == null) current.SetValue(castComp, null);
                    else contextSpell.SetValue(run, replacement);
                }
                if (ReferenceEquals(preparedSpell.GetValue(castComp), previous))
                    preparedSpell.SetValue(castComp, replacement);
                foreach (var field in sets)
                    if (field.GetValue(castComp) is { } set &&
                        Instance(field.FieldType, "Remove", spell).Invoke(set, [previous]) is true && replacement != null)
                        Instance(field.FieldType, "Add", spell).Invoke(set, [replacement]);
            }
            if (core != null) foreach (var field in caches) field.SetValue(core, null);
        }
    }
}
