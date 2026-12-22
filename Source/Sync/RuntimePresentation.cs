using System.Collections;
using System.Runtime.CompilerServices;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using Verse;

namespace RimCoop.Sync;

// Immutable host observations. No native jobs, delegates or gameplay ticks cross the wire.
public readonly record struct RuntimeSignal(byte Kind, int Actor, string Key, int Start, int Token,
    int X = 0, int Z = 0, float Value = 0, bool Flag = false)
{
    internal void WriteTo(BinaryWriter w)
    {
        w.Write(Kind); w.Write(Actor); MapVisualFrame.WriteName(w, Key);
        w.Write(Start); w.Write(Token); w.Write(X); w.Write(Z); w.Write(Value); w.Write(Flag);
    }

    internal static RuntimeSignal ReadFrom(BinaryReader r)
    {
        var signal = new RuntimeSignal(r.ReadByte(), r.ReadInt32(), MapVisualFrame.ReadName(r),
            r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadSingle(), r.ReadBoolean());
        if (signal.Actor <= 0 || signal.Start < 0 || !float.IsFinite(signal.Value))
            throw new InvalidDataException("Invalid presentation sample");
        return signal;
    }
}

internal abstract class RuntimePresentation : MapVisualAdapter
{
    internal sealed class RuntimeCommand : Command_Action { }

    // Commands are owned by the active playback. Clearing a channel must leave other providers intact.
    private static readonly ConditionalWeakTable<Map, Dictionary<ushort, Dictionary<int, List<RuntimeCommand>>>> Controls = new();
    private readonly List<RuntimeSignal> scratch = new();
    protected RuntimePresentation(ushort channel, Type type, string? field, byte version = 1) : base(channel, version, type, field)
    {
        UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate(IsRuntimeCommand);
    }

    private static bool IsRuntimeCommand(Command c) => c is RuntimeCommand;

    internal static void AppendControls(ref IEnumerable<Gizmo>? grid)
    {
        if (grid == null || !MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator ||
            Find.CurrentMap is not { } map || !Controls.TryGetValue(map, out var channels) ||
            Find.Selector?.SingleSelectedThing is not Pawn pawn || pawn.Map != map ||
            !MirrorInteractionGuard.EvaluateClientEntity(pawn).CanMutate) return;
        List<Gizmo>? expanded = null;
        foreach (var channel in channels.Values)
        {
            if (!channel.TryGetValue(pawn.thingIDNumber, out var commands)) continue;
            expanded ??= new List<Gizmo>(grid);
            foreach (var command in commands)
                if (!expanded.Contains(command)) expanded.Add(command);
        }
        if (expanded != null) grid = expanded;
    }

    protected abstract void Collect(MapComponent component, List<RuntimeSignal> output);
    protected sealed override IList CaptureItems(MapComponent component)
    {
        scratch.Clear();
        Collect(component, scratch);
        return scratch;
    }
    protected override bool Write(BinaryWriter writer, object item)
    {
        ((RuntimeSignal)item).WriteTo(writer);
        return true;
    }

    protected abstract class Playback(Map ownerMap, ushort channel) : MapVisualPlayback<RuntimeSignal>
    {
        protected readonly Map map = ownerMap;
        private sealed record Binding(Thing? Actor, Def? Definition, Action Detach);
        private readonly Dictionary<RuntimeSignal, Binding> owned = new();
        private readonly HashSet<RuntimeSignal> live = new();
        private readonly Dictionary<int, List<RuntimeCommand>> controls = new();
        protected override RuntimeSignal Read(BinaryReader reader, int tick) => RuntimeSignal.ReadFrom(reader);

        protected virtual Def? ResolveDefinition(RuntimeSignal signal) => null;
        protected virtual bool Expired(RuntimeSignal signal, int tick) => false;
        protected abstract Action? Attach(RuntimeSignal signal, Thing? actor, Def? definition);
        protected bool IsBound(RuntimeSignal signal, Thing actor, Def def) =>
            owned.TryGetValue(signal, out var current) && ReferenceEquals(current.Actor, actor) &&
            ReferenceEquals(current.Definition, def) && ReferenceEquals(ResolveDefinition(signal), def);

        private Thing? ResolveActor(int id) =>
            EntityLookup.FindThingOnMap(map, id) is { Spawned: true } t && t.Map == map ? t : null;

        protected sealed override void Reconcile(RuntimeSignal[] samples, int tick)
        {
            live.Clear();
            foreach (var signal in samples)
                if (!Expired(signal, tick)) live.Add(signal);
            foreach (var (signal, binding) in owned)
            {
                if (live.Contains(signal) && ReferenceEquals(binding.Actor, ResolveActor(signal.Actor)) &&
                    ReferenceEquals(binding.Definition, ResolveDefinition(signal))) continue;
                owned.Remove(signal);
                Detach(binding);
            }
            foreach (var signal in live)
            {
                if (owned.ContainsKey(signal)) continue;
                var actor = ResolveActor(signal.Actor);
                var def = ResolveDefinition(signal);
                if (Attach(signal, actor, def) is { } detach) owned.Add(signal, new(actor, def, detach));
            }
        }

        private static void Detach(Binding binding)
        {
            try { binding.Detach(); }
            catch (Exception ex)
            {
                SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "RuntimeState.Detach", ex);
            }
        }

        protected void SetControls(int actor, List<RuntimeCommand> buttons)
        {
            if (buttons.Count == 0) { controls.Remove(actor); return; }
            controls[actor] = buttons;
            Controls.GetOrCreateValue(map)[channel] = controls;
        }

        protected void RemoveControls(int actor) => controls.Remove(actor);
        internal override void Clear()
        {
            foreach (var binding in owned.Values) Detach(binding);
            owned.Clear();
            live.Clear();
            controls.Clear();
            if (Controls.TryGetValue(map, out var channels) &&
                channels.TryGetValue(channel, out var current) && ReferenceEquals(current, controls))
                channels.Remove(channel);
        }
    }
}
