using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;
using static OfflineSession;

internal static class InteractionSixChecks
{
    internal static void Run(Action<string, Action> run)
    {
        run("Interactions_WireBoundaries", Wire);
        run("Interactions_ConfirmationAndPrice", Confirm);
        run("Interactions_DelayedCompletionAndTimeout", Delay);
        run("Interactions_PausedReservationAndCancellation", PausedReservation);
        run("Interactions_OuterDefinitionRebaseOnly", OuterRebase);
        run("Interactions_HolderIdentity", Holder);
        run("Interactions_DefinitionReplacementAndRetirement", Definitions);
        run("Interactions_RuntimeAndTransientFrames", Presentation);
        run("Interactions_DirectCommandDefinitionIdentity", DirectCommands);
        run("Interactions_AuthenticatedCustomOrderAndReceipt", RoutedOrder);
        UniversalLayerChecks.Run(run);
    }

    private static void RoutedOrder()
    {
        int commits = 0;
        HostTransactions.Register("tests.payment", (_, map, _) => [new("account", 7), new("map", map.uniqueID)], (_, map, o) =>
        {
            Require(map == Find.CurrentMap, "wrong host map context");
            return o.Expected == 19;
        }, (_, _, _) => { commits++; return true; });
        WithHostQueue(f =>
        {
            var rootField = typeof(Current).GetField("rootInt", All)!;
            var old = rootField.GetValue(null);
            var ready = Read<HashSet<int>>(Bootstrap, "ReadyPeers");
            var started = Read<HashSet<int>>(Bootstrap, "SnapshotStartedPeers");
            var router = UniversalIntentRouter.Shared;
            var sink = SyncFaultTracker.LogSinkOverrideForTest;
            string detail = "";
            try
            {
                MirrorSyncRuntime.HostPublisher.Reset();
                SectorIntegrityReconciler.Shared.Reset();
                TargetedIntegrityRepairer.Shared.Reset();
                SyncFaultTracker.LogSinkOverrideForTest = s => detail = s;
                var root = Bare<Root_Play>();
                var ui = Bare<UIRoot_Play>();
                ui.mapUI = Bare<MapInterface>();
                root.uiRoot = ui;
                rootField.SetValue(null, root);
                Current.Game.currentMapIndex = 0;
                ready.Add(1); started.Add(1);
                router.BindHostEpoch(708);
                PeerPermissionManager.Shared.RegisterPeer(1, PeerPermissions.Default);
                using var decoder = new StatefulFrameCodec();
                InteractionResult Dispatch(int seq, long id, int price)
                {
                    var command = HostInteractionBus.Encode(id, new InteractionOrder("tests.payment", f.Map.uniqueID, Expected: price));
                    var packet = UniversalIntentProtocol.EncodeCustomModSync(new(708, seq, "rimcoop.interaction.v1", command));
                    Require(router.HandleHostPacket(1, PacketType.CustomModSync, packet) == IntentDispatchOutcome.Executed, "not dispatched");
                    byte[]? raw = null;
                    PacketType? receivedType = null;
                    while (f.Queue.TryDequeue(out var next))
                    {
                        if (next.Type == PacketType.StateIntegritySync) continue;
                        receivedType = next.Type;
                        raw = next.Payload;
                        break;
                    }
                    Require(raw != null && receivedType == PacketType.CustomModSync, "receipt absent");
                    Require(UniversalIntentProtocol.TryDecodeCustomModSync(raw!, out var reply) &&
                        reply.ChannelId == "rimcoop.interaction.result.v1" && reply.Data.Length == 9 &&
                        BitConverter.ToInt64(reply.Data, 0) == id, "unrelated receipt");
                    return (InteractionResult)reply.Data[8];
                }
                var first = Dispatch(1, 5, 19);
                Require(first == InteractionResult.Complete && commits == 1, $"first payment: {first}, commits={commits}, {detail}, ready={RimCoop.Mirror.MirrorWorldBootstrap.CanControl(1)}, map={Find.MapUI != null}, scribe={Scribe.mode}");
                Require(Dispatch(2, 5, 19) == InteractionResult.Rejected && commits == 1, "duplicate payment");
                Require(Dispatch(3, 6, 20) == InteractionResult.Rejected && commits == 1, "stale quote");
                PeerPermissionManager.Shared.SetSpectatorMode(1, true);
                Require(Dispatch(4, 7, 19) == InteractionResult.Rejected && commits == 1, "spectator");
            }
            finally
            {
                ready.Remove(1); started.Remove(1);
                SyncFaultTracker.LogSinkOverrideForTest = sink;
                rootField.SetValue(null, old);
            }
        });
    }

    private sealed class DirectAbility : Command
    {
        public Def? Ability;
    }

    private static void DirectCommands()
    {
        var a = new DirectAbility { Ability = new ThingDef { defName = "First" }, defaultLabel = "Same" };
        var b = new DirectAbility { Ability = new ThingDef { defName = "Second" }, defaultLabel = "Same" };
        var key = IntentIdentity.CommandKey(a);
        Require(key != 0 && key != IntentIdentity.CommandKey(b), "same-label operations collided");
        a.defaultLabel = "Translated";
        Require(IntentIdentity.CommandKey(a) == key, "localized label changed identity");
    }

    private static void Wire()
    {
        var o = new InteractionOrder("transfer", 7, 99, 31, 11, 42, "魔法", 22, 19);
        var raw = HostInteractionBus.Encode(123, o);
        Require(HostInteractionBus.TryRead(raw, out long id, out var decoded) && id == 123 && decoded == o, "order round trip");
        for (int i = 0; i < raw.Length; i++)
            Require(!HostInteractionBus.TryRead(raw[..i], out _, out _), "accepted a truncated command");
        Require(!HostInteractionBus.TryRead([..raw, 1], out _, out _) &&
            !HostInteractionBus.TryRead(new byte[281], out _, out _), "order length");
        Array.Clear(raw, 0, 8);
        Require(!HostInteractionBus.TryRead(raw, out _, out _), "zero id");
        var ledger = new InteractionLedger();
        Require(ledger.Claim(3, 41) && !ledger.Claim(3, 41) && !ledger.Claim(3, 1) &&
            ledger.Claim(4, 41) && ledger.Claim(3, 42), "duplicate, stale or peer isolation");
    }

    private static void Confirm()
    {
        int native = 0, submitted = 0, paid = 0;
        var box = Bare<Dialog_MessageBox>();
        box.buttonAAction = box.acceptAction = () => native++;
        box.cancelAction = () => { };
        HostInteractionBus.ReplaceConfirmation(box, () => submitted++);
        box.cancelAction();
        Require(submitted == 0, "cancel submitted");
        box.acceptAction(); box.buttonAAction();
        Require(native == 0 && submitted == 1, "accept and click double-executed");
        bool Pay() { paid++; return true; }
        Require(!HostInteractionBus.TryPayQuoted(25, 30, Pay) &&
            !HostInteractionBus.TryPayQuoted(0, 0, Pay) && paid == 0, "changed or invalid quote charged");
        Require(HostInteractionBus.TryPayQuoted(25, 25, Pay) && paid == 1, "exact payment");
        Require(!HostInteractionBus.TryPayQuoted(25, 25, () => false), "native rejection ignored");
    }

    private static void Delay()
    {
        var ledger = new InteractionLedger();
        int commits = 0;
        bool moved = false;
        var replies = new List<InteractionResult>();
        void Pump(long time) => ledger.Pump(time, (_, _, r) => replies.Add(r));
        var unit = new Item(8);
        ledger.Watch(1, 1, 100, () => moved, () => commits++, unit);
        Pump(101);
        Require(ledger.IsBusy(unit) && !ledger.IsBusy(new Item(8)), "cross-client resource reservation");
        Require(ledger.Count == 1 && replies.Count == 0 && commits == 0, "ack before native timer finished");
        moved = true;
        Pump(150); Pump(200);
        Require(!ledger.IsBusy(unit), "stale resource reservation");
        Require(ledger.Count == 0 && commits == 1 && replies.SequenceEqual(new[]{InteractionResult.Complete}), "completion repeated");
        ledger.Watch(1, 2, 200, () => false, () => commits++);
        Pump(60200);
        Require(commits == 1 && replies[^1] == InteractionResult.Unknown, "timeout reported success");
        ledger.Watch(2, 4, 300, () => true, () => commits++);
        ledger.Disconnect(2); Pump(60500);
        Require(commits == 1 && ledger.Count == 0, "stale callback");
        ledger.Watch(3, 1, 60600, () => true, () => commits++, unit);
        ledger.Disconnect(3);
        Require(ledger.IsBusy(unit), "disconnect released a pending native operation");
        Pump(60601);
        Require(commits == 2 && ledger.Count == 0 && replies.Count == 2, "detached operation sent stale receipt");
    }

    private static void PausedReservation()
    {
        var ledger = new InteractionLedger();
        int responses = 0, refreshes = 0;
        var unit = new Item(44);
        bool complete = false;
        void Reply(int peer, long id, InteractionResult result)
        {
            Require(peer == 1 && result == InteractionResult.Unknown, "unexpected deferred receipt");
            responses++;
        }
        ledger.Watch(1, 1, 10, () => complete, () => refreshes++, unit, 202);
        ledger.Pump(60_010, Reply, 100);
        ledger.Pump(300_000, Reply, 100);
        Require(responses == 1 && ledger.IsBusy(unit), "paused timer lost reservation or repeated timeout");
        complete = true;
        ledger.Pump(300_500, Reply, 142);
        Require(responses == 1 && refreshes == 1 && !ledger.IsBusy(unit), "late completion failed");
        ledger.Watch(1, 2, 301_000, () => false, () => refreshes++, unit, 244);
        ledger.Pump(301_100, Reply, 244);
        Require(responses == 2 && refreshes == 1 && !ledger.IsBusy(unit), "cancelled timer blocked later work");
    }

    private sealed class TestOuterDef : Def { }
    private sealed class Provider { internal Def? Live; }
    private static void OuterRebase()
    {
        var pawn = Bare<Pawn>();
        DynamicDefinitionProvider.RegisterProvider(typeof(TestOuterDef), () => new TestOuterDef());
        var stableDef = new TestOuterDef { defName = "Test_OuterRebase_Def" };
        if (DefDatabase<TestOuterDef>.GetNamedSilentFail(stableDef.defName) == null)
            DefDatabase<TestOuterDef>.Add(stableDef);
        var provider = new Provider { Live = stableDef };
        int reads = 0, writes = 0, retired = 0;
        DynamicDefinitionLifecycle.Register(typeof(Provider), obj =>
        {
            reads++;
            return ((Provider)obj).Live is { } def ? [new("stable", def, pawn)] : [];
        }, (_, _, replacement) => { if (replacement != null) writes++; }, _ => retired++);
        Require(DynamicDefinitionLifecycle.Rebase(provider, () =>
        {
            provider.Live = null;
            Require(DynamicDefinitionLifecycle.TryBefore(provider, out var inner) && inner == null, "nested cleanup");
            provider.Live = stableDef;
            return true;
        }), "rebase failed");
        Require(reads == 2 && writes == 0 && retired == 0, "intermediate retirement");
        Require(!DynamicDefinitionLifecycle.Rebase(provider, () => false) &&
            DynamicDefinitionLifecycle.TryBefore(provider, out var next) && next != null, "leaked rebase scope");
    }

    private sealed record Item(int Id);
    private static void Holder()
    {
        var a = new Item(12);
        var b = new Item(23);
        int invoked = 0;
        HostInteractionBus.Outcome Move(Item[] list, bool allowed) =>
            ContainerOrder.Begin(list, 12, x => x.Id, _ => allowed, x => { invoked++; return ReferenceEquals(a, x); },
                x => !list.Contains(x), () => { });
        Require(!Move([b], true).Accepted && !Move([a, new Item(12)], true).Accepted &&
            !Move([a], false).Accepted && invoked == 0, "foreign, duplicate or denied member executed");
        var move = Move([b,a], true);
        Require(move.Accepted && !move.Settled!() && invoked == 1, "reordered holder");
    }

    private static void Definitions()
    {
        var owner = Bare<Pawn>();
        var one = Bare<ThingDef>(); one.defName = "Test_DynDef_One";
        var next = Bare<ThingDef>(); next.defName = "Test_DynDef_Next";
        var removed = Bare<ThingDef>(); removed.defName = "Test_DynDef_Removed";
        var before = new DynamicDefinitionLifecycle.Entry[] { new("same", one, owner), new("gone", removed, owner) };
        var after = new DynamicDefinitionLifecycle.Entry[] { new("same", next, owner) };
        var order = new List<string>();
        void Bind(Pawn? p, Def old, Def? replacement)
        {
            Require(ReferenceEquals(owner, p), "owner mismatch");
            Require(ReferenceEquals(old, one) ? ReferenceEquals(next, replacement) : replacement == null, "wrong replacement");
            order.Add("bind");
        }
        void Retire(Def d) { Require(ReferenceEquals(d, removed), "retired live def"); order.Add("retire"); }
        DynamicDefinitionLifecycle.Reconcile(before, after, Bind, Retire);
        DynamicDefinitionLifecycle.Reconcile(after, after, Bind, Retire);
        Require(order.SequenceEqual(new[]{"bind","bind","retire"}), "reference cleanup must precede retirement");
        try { DynamicDefinitionLifecycle.Reconcile(before, [after[0], after[0]], Bind, Retire); throw new Exception("ambiguous identity"); }
        catch (ArgumentException) { Require(order.Count == 3, "partial mutation"); }
    }

    private sealed class SamplePlayer : MapVisualPlayback<RuntimeSignal>
    {
        internal RuntimeSignal[] Live = [];
        protected override RuntimeSignal Read(BinaryReader reader, int tick) => RuntimeSignal.ReadFrom(reader);
        protected override void Reconcile(RuntimeSignal[] samples, int tick) => Live = samples;
        internal override void Clear() => Live = [];
    }

    private static void Presentation()
    {
        var records = new[] { new RuntimeSignal(1, 5, "beam", 77, 121, Flag:true),
            new RuntimeSignal(2, 5, "call", 70, 90), new RuntimeSignal(3, 5, "mark", 0, 220, 3, 5, 8.5f) };
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((ushort)records.Length);
        foreach (var record in records) record.WriteTo(writer);
        var frame = new MapVisualFrame(40, 9, 79, 33, 7, 1, buffer.ToArray());
        var player = new SamplePlayer();
        Require(player.Apply(frame) && records.SequenceEqual(player.Live), "lost token, announcement or coordinates");
        Require(!player.Apply(frame with { Body = frame.Body[..^1] }) && records.SequenceEqual(player.Live), "partial frame modified state");
        Require(player.Apply(frame with { Body = [0,0] }) && player.Live.Length == 0, "stop not applied");
    }

    // Optional local workshop integration. The normal build and suites have no content assembly dependency.
    internal static void Native(string path, Action<string, Action> run)
    {
        // The workshop package also targets 1.6. Standalone test processes lack the game's Unity module resolver.
        static Assembly? Resolve(object? _, ResolveEventArgs args) => new AssemblyName(args.Name).Name switch
        {
            "UnityEngine.CoreModule" => typeof(UnityEngine.Vector3).Assembly,
            "UnityEngine.IMGUIModule" => typeof(UnityEngine.Event).Assembly,
            _ => null
        };
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path));
            run("Interactions_ManaAssemblyBindings", () => CheckNativeBindings(assembly));
            run("Interactions_ManaSenseLateAndReplacedActor", () => CheckSenseRebind(assembly));
            run("Interactions_ManaDraftIdentityAndWire", () => CheckRecipe(assembly));
            run("Interactions_ManaForgeActualDefLifecycle", () => CheckForge(assembly));
            run("Interactions_ManaNativeDelayedCallback", () => CheckNativeDelay(assembly));
            run("UniversalLayers_ManaCapabilityScan", () => UniversalLayerChecks.CheckMana(assembly));
        }
        finally { AppDomain.CurrentDomain.AssemblyResolve -= Resolve; }
    }

    private static void CheckNativeBindings(Assembly assembly)
    {
            Type T(string name) => assembly.GetType("ManaOdyssey." + name, true)!;
            Require(assembly.GetName().Name == "AManaOdyssey", "unexpected assembly");
            var command = (Command)RuntimeHelpers.GetUninitializedObject(T("Command_Spell"));
            var spell = (Def)RuntimeHelpers.GetUninitializedObject(T("SpellDef"));
            spell.defName = "TestSpell";
            Set(command.GetType(), "spell", spell, command);
            Require(IntentIdentity.CommandKey(command) != 0, "real custom spell has no operation identity");
            long errors = SyncFaultTracker.TotalFaultCount;
            ManaInteractionBridge.Bind(assembly);
            Require(HostInteractionBus.OwnsTargetCommand((Command)RuntimeHelpers.GetUninitializedObject(T("Command_ShadowKeep"))) &&
                !HostInteractionBus.OwnsTargetCommand(command), "container target route missing or too broad");
            var adapter = new ManaPresentationAdapter(T("MapComponent_ManaCast"));
            adapter.BindControls();
            _ = new ManaVisualAdapter(T("Vfx.MapComponent_Vfx"));
            Require(SyncFaultTracker.TotalFaultCount == errors, "optional binding failed");
            var map = Bare<Map>();
            map.uniqueID = 91;
            map.info = new MapInfo { Size = new IntVec3(100, 1, 100) };
            var host = (MapComponent)Activator.CreateInstance(adapter.Type, map)!;
            var mirror = (MapComponent)Activator.CreateInstance(adapter.Type, map)!;
            var pawn = Bare<Pawn>();
            pawn.thingIDNumber = 19;
            var controller = (ThingComp)RuntimeHelpers.GetUninitializedObject(T("CompManaCast"));
            controller.parent = pawn;
            Set(typeof(ThingWithComps), "comps", new List<ThingComp> { controller }, pawn);
            pawn.jobs = Bare<Verse.AI.Pawn_JobTracker>();
            pawn.jobs.curJob = Bare<Verse.AI.Job>();
            pawn.jobs.curJob.loadID = 37;
            var active = RuntimeHelpers.GetUninitializedObject(T("SpellRun"));
            Set(active.GetType(), "startTick", 93, active);
            Set(active.GetType(), "holding", true, active);
            Set(active.GetType(), "caster", pawn, active);
            Set(active.GetType(), "spell", spell, active);
            Set(controller.GetType(), "current", active, controller);
            Require(adapter.HeldState(pawn) is { Token: 37, Actor: 19, Start: 93, Key: "TestSpell" }, "missing held operation");
            Set(active.GetType(), "holding", false, active);
            Require(adapter.HeldState(pawn) == null, "stopped spell still active");
            var senses = adapter.Type.GetField("senses", All)!;
            var item = Activator.CreateInstance(senses.FieldType.GenericTypeArguments[0])!;
            Set(item.GetType(), "caster", pawn, item);
            Set(item.GetType(), "spot", new IntVec3(5,0,9), item);
            Set(item.GetType(), "radius", 12f, item);
            Set(item.GetType(), "endTick", 400, item);
            ((IList)senses.GetValue(host)!).Add(item);
            byte[] data = adapter.Capture(host);
            var player = adapter.Create(map, mirror);
            var frame = new MapVisualFrame(17, 91, 100, 1, 7, 1, data);
            var list = (IList)senses.GetValue(mirror)!;
            Require(player.Apply(frame) && player.Apply(frame) && list.Count == 1, "native repeated mark");
            player.Clear();
            Require(list.Count == 0 && ((IList)senses.GetValue(host)!).Count == 1, "clearing client touched host");
    }

    private static void CheckSenseRebind(Assembly assembly)
    {
        WithHost(f =>
        {
            var map = f.Map;
            map.info = new MapInfo { Size = new IntVec3(100, 1, 100) };
            map.listerThings = Bare<ListerThings>();
            var things = new List<Thing>();
            Set(typeof(ListerThings), "listsByGroup", new List<Thing>[] { [], [], things }, map.listerThings);
            var type = assembly.GetType("ManaOdyssey.MapComponent_ManaCast", true)!;
            var adapter = new ManaPresentationAdapter(type);
            var mirror = (MapComponent)Activator.CreateInstance(type, map)!;
            var player = adapter.Create(map, mirror);
            var list = Read<IList>(type, "senses", mirror);
            using var body = new MemoryStream();
            using var writer = new BinaryWriter(body);
            writer.Write((ushort)1);
            new RuntimeSignal(3, 119, "sense", 0, 400, 3, 5, 12).WriteTo(writer);
            var frame = new MapVisualFrame(708, map.uniqueID, 100, 1, 7, 1, body.ToArray());
            void Check(Pawn? expected)
            {
                Require(player.Apply(frame) && list.Count == 1, "sense count");
                var item = list[0]!;
                Require(ReferenceEquals(item.GetType().GetField("caster", All)!.GetValue(item), expected), "stale sense caster");
            }
            Check(null);
            for (int i = 0; i < 2; i++)
            {
                var actor = Bare<Pawn>();
                actor.thingIDNumber = 119;
                Set(typeof(Thing), "mapIndexOrState", (sbyte)0, actor);
                things.Clear();
                things.Add(actor);
                Check(actor);
            }
            things.Clear();
            Check(null);
            player.Clear();
            Require(list.Count == 0, "late actor cleanup failed");
        });
    }

    private static void CheckRecipe(Assembly assembly)
    {
        var type = assembly.GetType("ManaOdyssey.Forge.SpellRecipe", true)!;
        var link = assembly.GetType("ManaOdyssey.Forge.SpellLink", true)!;
        var codec = new ManaRecipeCodec(type);
        var recipe = Activator.CreateInstance(type)!;
        var step = Activator.CreateInstance(link)!;
        Set(type, "id", 27, recipe);
        Set(link, "affinity", "Mana", step);
        Set(link, "look", "Magic_Bolt", step);
        Read<IList>(type, "links", recipe).Add(step);
        Read<IList>(type, "words", recipe)[1] = "星辰";
        string key = codec.Fingerprint(recipe);
        var bytes = codec.Encode(recipe);
        var encoded = Convert.ToBase64String(bytes);
        var copy = codec.Decode(encoded);
        Require(copy != null && codec.Fingerprint(copy) == key && Read<int>(type, "id", copy) == -1,
            "owner-supplied ID or unstable draft roundtrip");
        Set(link, "focus", 1, step);
        Require(codec.Fingerprint(recipe) != key, "different same-tier recipes matched");
        Require(codec.Decode("invalid") == null && codec.Decode(Convert.ToBase64String(bytes[..^1])) == null &&
            codec.Decode(Convert.ToBase64String([..bytes, 0])) == null, "malformed draft");
        bytes[0] = 99;
        Require(codec.Decode(Convert.ToBase64String(bytes)) == null, "invalid tier");
        var order = new InteractionOrder("definition.create", 1, Key: new string('a', 4096));
        Require(HostInteractionBus.TryRead(HostInteractionBus.Encode(1, order), out _, out var read) &&
            read == order, "extended draft length");
        try { HostInteractionBus.Encode(2, order with { Action = "army.store" }); throw new Exception("ordinary key too long"); }
        catch (InvalidDataException) { }
    }

    private static void CheckForge(Assembly assembly)
    {
        Type T(string name) => assembly.GetType("ManaOdyssey." + name, true)!;
        object New(string name) => RuntimeHelpers.GetUninitializedObject(T(name));
        var pawn = Bare<Pawn>();
        var core = (ThingComp)New("Core.CompManaCore");
        var cast = (ThingComp)New("CompManaCast");
        core.parent = pawn; cast.parent = pawn;
        Set(typeof(ThingWithComps), "comps", new List<ThingComp> { core, cast }, pawn);
        var recipe = New("Forge.SpellRecipe");
        Set(recipe.GetType(), "id", 381, recipe);
        Set(recipe.GetType(), "owner", pawn, recipe);
        var provider = New("Forge.GameComponent_Spellforge");
        IList recipes = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(recipe.GetType()))!;
        recipes.Add(recipe);
        Set(provider.GetType(), "recipes", recipes, provider);
        var prior = (Def)New("SpellDef");
        prior.defName = (string)recipe.GetType().GetProperty("DefName")!.GetValue(recipe)!;
        var db = typeof(DefDatabase<>).MakeGenericType(prior.GetType());
        var lookup = Read<IDictionary>(db, "defsByName");
        var learned = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(prior.GetType(), typeof(int)))!;
        Set(core.GetType(), "spells", learned, core);
        var cooldown = (IDictionary)Activator.CreateInstance(learned.GetType())!;
        Set(cast.GetType(), "ready", cooldown, cast);
        learned[prior] = 3;
        cooldown[prior] = 700;
        var queued = New("SpellContext");
        var active = New("SpellRun");
        var contextType = T("SpellContext");
        Set(contextType, "spell", prior, queued);
        Set(contextType, "spell", prior, active);
        var requests = (IDictionary)Activator.CreateInstance(cast.GetType().GetField("requests", All)!.FieldType)!;
        requests.Add(17, queued);
        Set(cast.GetType(), "requests", requests, cast);
        Set(cast.GetType(), "current", active, cast);
        Set(cast.GetType(), "preparedSpell", prior, cast);
        Require(!lookup.Contains(prior.defName), "test spell already present");
        lookup.Add(prior.defName, prior);
        try
        {
            Require(DynamicDefinitionLifecycle.TryBefore(provider, out var finish) && finish != null, "definition provider not wired");
            var replacement = (Def)New("SpellDef");
            replacement.defName = prior.defName;
            lookup[prior.defName] = replacement;
            Require(finish!(), "replacement failed");
            Require(Read<Def>(contextType, "spell", queued) == replacement &&
                Read<Def>(contextType, "spell", active) == replacement &&
                Read<Def>(cast.GetType(), "preparedSpell", cast) == replacement, "queued or active reference stale");
            Require(!learned.Contains(prior) && (int)learned[replacement]! == 3 &&
                !cooldown.Contains(prior) && (int)cooldown[replacement]! == 700, "stale spell references");
            Require(DynamicDefinitionLifecycle.TryBefore(provider, out var remove) && remove != null, "definition snapshot failed");
            recipes.Clear();
            Require(remove!(), "retirement failed");
            Require(requests.Count == 0 && cast.GetType().GetField("current", All)!.GetValue(cast) == null &&
                cast.GetType().GetField("preparedSpell", All)!.GetValue(cast) == null, "retired run retained");
            Require(learned.Count == 0 && cooldown.Count == 0 && !lookup.Contains(prior.defName),
                "native unregister or owner cleanup failed");
        }
        finally { lookup.Remove(prior.defName); }
    }

    private static void CheckNativeDelay(Assembly assembly)
    {
        var type = assembly.GetType("ManaOdyssey.MapComponent_ManaCast", true)!;
        var component = Activator.CreateInstance(type, Bare<Map>())!;
        var after = type.GetMethod("After", All)!;
        var ledger = new InteractionLedger();
        int invoked = 0, refreshed = 0;
        bool complete = false;
        WithHost(_ =>
        {
            Current.Game.tickManager = Bare<TickManager>();
            var member = new Item(32);
            var outcome = ContainerOrder.Begin(new[] {member}, member.Id, x => x.Id, _ => true,
                _ =>
                {
                    after.Invoke(component, new object[] { 42, (Action)(() => { invoked++; complete = true; }) });
                    return true;
                }, _ => complete, () => refreshed++);
            ledger.Watch(2, 8, 0, outcome.Settled!, outcome.Refresh!, outcome.Resource);
            ledger.Pump(1, (_, _, _) => throw new Exception("premature acknowledgement"));
            var queue = Read<IList>(type, "timed", component);
            Require(queue.Count == 1 && invoked == 0 && refreshed == 0, "timer was not deferred");
            var timer = queue[0]!;
            Require(Read<int>(timer.GetType(), "tick", timer) == Find.TickManager.TicksGame + 42, "wrong due tick");
            // Drive only the captured action. Running the full mod tick here would require a live map.
            Read<Action>(timer.GetType(), "action", timer)();
            int replies = 0;
            ledger.Pump(100, (_, _, result) => { if (result == InteractionResult.Complete) replies++; });
            Require(invoked == 1 && refreshed == 1 && replies == 1, "timer completion");
        });
    }
}
