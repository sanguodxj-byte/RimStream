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

internal abstract partial class RuntimePresentation : MapVisualAdapter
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

    protected abstract class Playback(Map ownerMap, ushort wireChannel) : MapVisualPlayback<RuntimeSignal>
    {
        protected readonly Map map = ownerMap;
        protected readonly ushort WireChannel = wireChannel;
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
            Controls.GetOrCreateValue(map)[WireChannel] = controls;
        }

        protected void RemoveControls(int actor) => controls.Remove(actor);
        internal override void Clear()
        {
            foreach (var binding in owned.Values) Detach(binding);
            owned.Clear();
            live.Clear();
            controls.Clear();
            if (Controls.TryGetValue(map, out var channels) &&
                channels.TryGetValue(WireChannel, out var current) && ReferenceEquals(current, controls))
                channels.Remove(WireChannel);
        }
    }
}

/// <summary>A separate schema; MapVisualFrame wire versions and legacy playbacks do not change.</summary>
public static class RuntimePresentationCodec
{
    public const byte Version = 1;
    public const int MaxFrameBytes = UniversalIntentProtocol.MaxCustomPayloadBytes;
    private const string Magic = "RPS";
    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);
    internal static int Utf8Length(string text)
    {
        try { return Utf8.GetByteCount(text); }
        catch { return -1; }
    }
    internal static bool ValidName(string? text) => !string.IsNullOrWhiteSpace(text) && Utf8Length(text) is > 0 and <= 96;
    internal static (string, int, string, RuntimePresentationScope, int, string) Identity(RuntimePresentationSnapshot s) =>
        (s.ShapeId, s.ShapeVersion, s.ProviderId, s.Scope, s.MapId, s.ObjectId);
    internal static (string, int, string, RuntimePresentationScope, int, string) Identity(in RuntimePresentationControlView c) =>
        (c.ShapeId, c.ShapeVersion, c.ProviderId, c.Scope, c.MapId, c.ObjectId);

    public static bool TryEncode(long epoch, long now, IReadOnlyList<RuntimePresentationBatch> batches, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (epoch <= 0 || now < 0 || batches.Count == 0 || batches.Count > 64 || batches.Any(b => b == null || !b.IsValid)) return false;
        try
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8);
            Name(writer, Magic, 3); writer.Write(Version); writer.Write(epoch); writer.Write(now); writer.Write((byte)batches.Count);
            foreach (var batch in batches)
            {
                Name(writer, batch.ShapeId, 96); writer.Write(batch.ShapeVersion); Name(writer, batch.ProviderId, 96);
                writer.Write(batch.ProviderEpoch); writer.Write(batch.Active); writer.Write((ushort)batch.States.Count);
                foreach (var state in batch.States)
                {
                    Name(writer, state.ObjectId, 96); writer.Write((byte)state.Scope); writer.Write(state.MapId);
                    writer.Write(state.ObjectEpoch); writer.Write(state.ContentVersion); writer.Write(state.ExpiresAtMs);
                    byte[] payload = Utf8.GetBytes(state.Payload);
                    if (payload.Length > 8192) return false;
                    writer.Write((ushort)payload.Length); writer.Write(payload);
                }
            }
            writer.Flush();
            if (stream.Length > MaxFrameBytes) return false;
            data = stream.ToArray();
            return true;
        }
        catch { return false; }
    }

    public static bool TryDecode(ReadOnlySpan<byte> bytes, out long epoch, out long now, out IReadOnlyList<RuntimePresentationBatch> batches)
    {
        epoch = 0; now = -1; batches = Array.Empty<RuntimePresentationBatch>();
        if (bytes.Length < 20 || bytes.Length > MaxFrameBytes) return false;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes.ToArray(), false));
            if (Name(reader, 3) != Magic || reader.ReadByte() != Version) return false;
            epoch = reader.ReadInt64();
            if (epoch <= 0) return false;
            now = reader.ReadInt64();
            int count = reader.ReadByte();
            if (now < 0 || count == 0 || count > 64) return false;
            var decoded = new List<RuntimePresentationBatch>(count);
            var providers = new HashSet<string>(StringComparer.Ordinal);
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                string shape = Name(reader, 96); int version = reader.ReadInt32();
                string provider = Name(reader, 96); long providerEpoch = reader.ReadInt64();
                bool active = reader.ReadBoolean(); int records = reader.ReadUInt16();
                total += records;
                if (total > 256) return false;
                var states = new RuntimePresentationSnapshot[records];
                for (int j = 0; j < records; j++)
                {
                    string id = Name(reader, 96); var scope = (RuntimePresentationScope)reader.ReadByte(); int map = reader.ReadInt32();
                    long objectEpoch = reader.ReadInt64(), contentVersion = reader.ReadInt64(), expiry = reader.ReadInt64();
                    int length = reader.ReadUInt16();
                    if (length > 8192) return false;
                    byte[] payload = reader.ReadBytes(length);
                    if (payload.Length != length) return false;
                    states[j] = new(shape, version, provider, id, scope, objectEpoch, contentVersion, expiry, map,
                        Utf8.GetString(payload));
                }
                var batch = new RuntimePresentationBatch(shape, version, provider, providerEpoch, states, active);
                if (!batch.IsValid || !providers.Add(provider)) return false;
                decoded.Add(batch);
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length) return false;
            batches = decoded;
            return true;
        }
        catch { epoch = 0; now = -1; batches = Array.Empty<RuntimePresentationBatch>(); return false; }
    }

    public static byte[] EncodeControl(in RuntimePresentationControlView c)
    {
        static string S(string? v) => Convert.ToBase64String(Utf8.GetBytes(v ?? string.Empty));
        return Utf8.GetBytes(string.Join("\n", Version, c.HostEpoch, c.RunId, c.ConnectionNonce.ToString("N"), S(c.ShapeId),
            c.ShapeVersion, S(c.ProviderId), S(c.ObjectId), (byte)c.Scope, c.MapId, c.ObjectEpoch, c.ContentVersion, S(c.Action), S(c.Argument)));
    }

    public static bool TryDecodeControl(ReadOnlySpan<byte> bytes, long expectedEpoch, out RuntimePresentationControlView c)
    {
        c = default;
        if (expectedEpoch <= 0 || bytes.Length == 0 || bytes.Length > 4096) return false;
        try
        {
            string[] f = Utf8.GetString(bytes).Split('\n');
            if (f.Length != 14 || !int.TryParse(f[0], out int schema) || schema != Version ||
                !long.TryParse(f[1], out long epoch) || epoch != expectedEpoch || !long.TryParse(f[2], out long run) || run <= 0 ||
                !Guid.TryParseExact(f[3], "N", out Guid nonce) || nonce == Guid.Empty || !int.TryParse(f[5], out int version) || version != Version ||
                !TryText(f[4], out string shape) || !TryText(f[6], out string provider) || !TryText(f[7], out string id) ||
                !byte.TryParse(f[8], out byte scope) || !int.TryParse(f[9], out int map) || !long.TryParse(f[10], out long objectEpoch) ||
                !long.TryParse(f[11], out long contentVersion) || !TryText(f[12], out string action) || !TryText(f[13], out string argument, true)) return false;
            var state = new RuntimePresentationSnapshot(shape, version, provider, id, (RuntimePresentationScope)scope,
                objectEpoch, contentVersion, MapId: map);
            if (!state.IsValid || action.Length > 128 || argument.Length > 1024) return false;
            c = new(0, epoch, run, nonce, shape, version, provider, id, state.Scope, map, objectEpoch, contentVersion, action, argument);
            return true;
        }
        catch { return false; }
    }

    internal static RuntimePresentationControlView ToView(this in RuntimePresentationControlView c, int peer) => c with { PeerId = peer };
    internal static bool ControlMatches(RuntimePresentationBatch? batch, in RuntimePresentationControlView c, long now)
    {
        if (now < 0 || batch is not { Active: true } || batch.ProviderId != c.ProviderId ||
            batch.ShapeId != c.ShapeId || batch.ShapeVersion != c.ShapeVersion || batch.ProviderEpoch != c.RunId)
            return false;
        foreach (var state in batch.States)
            if (state.ObjectId == c.ObjectId && state.Scope == c.Scope && state.MapId == c.MapId &&
                state.ObjectEpoch == c.ObjectEpoch && state.ContentVersion == c.ContentVersion &&
                (state.ExpiresAtMs == 0 || state.ExpiresAtMs > now)) return true;
        return false;
    }

    private static bool TryText(string encoded, out string value, bool empty = false)
    {
        value = string.Empty;
        try { value = Utf8.GetString(Convert.FromBase64String(encoded)); } catch { return false; }
        return !string.IsNullOrEmpty(value) || empty;
    }
    private static void Name(BinaryWriter writer, string text, int max)
    {
        byte[] b = Utf8.GetBytes(text ?? throw new InvalidDataException());
        if (b.Length == 0 || b.Length > max) throw new InvalidDataException();
        writer.Write((ushort)b.Length); writer.Write(b);
    }
    private static string Name(BinaryReader reader, int max)
    {
        int count = reader.ReadUInt16();
        if (count == 0 || count > max) throw new InvalidDataException();
        byte[] text = reader.ReadBytes(count);
        if (text.Length != count) throw new InvalidDataException();
        return Utf8.GetString(text);
    }
}

/// <summary>
/// Stores immutable snapshots and owns only attachments returned by registered playbacks.
/// Complete provider batches replace that provider, never another provider's records.
/// </summary>
public sealed class RuntimePresentationStore
{
    private sealed record Entry(RuntimePresentationSnapshot State, long CapturedAt);
    private sealed record Attachment(RuntimePresentationSnapshot State, object? Target, Action Detach);
    public readonly record struct Fragment(int Count, long Created, Dictionary<int, byte[]> Parts);
    private readonly Dictionary<(string, int, string, RuntimePresentationScope, int, string), Entry> entries = new();
    private readonly Dictionary<(string, int, string, RuntimePresentationScope, int, string), Attachment> attachments = new();
    private readonly Dictionary<string, RuntimePresentationBatch> batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IRuntimePresentationPlayback> playbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<(long, long), Fragment> fragments = new();
    private readonly Dictionary<(long, long), long> completedFragments = new();
    private readonly HashSet<int> removedMaps = new();
    private long hostEpoch;
    private bool offline;
    public long HostEpoch => hostEpoch;
    internal long? ActiveRunId(string providerId) => batches.TryGetValue(providerId, out var batch) && batch.Active ? batch.ProviderEpoch : null;
    /// <summary>Reconnection is admitted only by an active, ready client after authenticating a newer host epoch.</summary>
    internal bool BeginMirrorSession(long epoch)
    {
        if (epoch <= 0 || epoch <= hostEpoch) return false;
        fragments.Clear();
        completedFragments.Clear();
        removedMaps.Clear();
        offline = false;
        return true;
    }

    public int Count => entries.Count;
    internal int AttachedCount => attachments.Count;
    public long? AcceptedAt { get; private set; }

    public bool CanRegister(IRuntimePresentationPlayback playback)
    {
        if (playback == null || playback.ShapeVersion != RuntimePresentationCodec.Version ||
            !RuntimePresentationCodec.ValidName(playback.ProviderId) ||
            !RuntimePresentationCodec.ValidName(playback.ShapeId)) return false;
        return !playbacks.ContainsKey(playback.ProviderId);
    }

    public bool RegisterPlayback(IRuntimePresentationPlayback playback)
    {
        if (!CanRegister(playback)) return false;
        playbacks.Add(playback.ProviderId, playback);
        return true;
    }

    public bool UnregisterPlayback(string providerId, IRuntimePresentationPlayback? expected = null)
    {
        if (!playbacks.TryGetValue(providerId, out var playback) ||
            (expected != null && !ReferenceEquals(playback, expected))) return false;
        playbacks.Remove(providerId);
        DetachWhere(key => key.Item3 == providerId);
        return true;
    }

    public int Apply(long expectedEpoch, ReadOnlySpan<byte> frame, long now, out int applied, out int removed, string label = "")
    {
        applied = removed = 0;
        if (!RuntimePresentationCodec.TryDecode(frame, out long epoch, out _, out var incoming) ||
            expectedEpoch <= 0 || expectedEpoch < hostEpoch || epoch != expectedEpoch || now < 0 || offline) return 1;

        bool newEpoch = hostEpoch != epoch;
        var candidateEntries = newEpoch ? new() : new Dictionary<(string, int, string, RuntimePresentationScope, int, string), Entry>(entries);
        var candidateBatches = newEpoch ? new() : new Dictionary<string, RuntimePresentationBatch>(batches, StringComparer.Ordinal);
        foreach (var batch in incoming)
        {
            if (playbacks.TryGetValue(batch.ProviderId, out var registered) &&
                (registered.ShapeId != batch.ShapeId || registered.ShapeVersion != batch.ShapeVersion)) continue;
            if (candidateBatches.TryGetValue(batch.ProviderId, out var previous) &&
                (previous.ShapeId != batch.ShapeId || previous.ShapeVersion != batch.ShapeVersion ||
                 previous.ProviderEpoch > batch.ProviderEpoch ||
                 (previous.ProviderEpoch == batch.ProviderEpoch && !SameBatch(previous, batch)))) continue;
            if (candidateBatches.TryGetValue(batch.ProviderId, out previous) && SameBatch(previous, batch)) continue;
            if (batch.Active && !newEpoch && batch.States.Any(state => entries.TryGetValue(RuntimePresentationCodec.Identity(state), out var prior) &&
                (prior.State.ObjectEpoch > state.ObjectEpoch ||
                 (prior.State.ObjectEpoch == state.ObjectEpoch && prior.State.ContentVersion > state.ContentVersion))))
                continue; // A late historical complete snapshot must not erase its own newer replacement.

            if (!batch.Active)
            {
                foreach (var key in candidateEntries.Keys.Where(key => key.Item3 == batch.ProviderId).ToArray())
                    candidateEntries.Remove(key);
                candidateBatches[batch.ProviderId] = batch;
                continue;
            }

            var keys = batch.States.Select(RuntimePresentationCodec.Identity).ToHashSet();
            foreach (var key in candidateEntries.Keys.Where(key => key.Item3 == batch.ProviderId && !keys.Contains(key)).ToArray())
                candidateEntries.Remove(key);
            foreach (var state in batch.States)
            {
                if (state.ExpiresAtMs > 0 && state.ExpiresAtMs <= now) continue;
                if (newEpoch ? removedMaps.Contains(state.MapId) : state.Scope != RuntimePresentationScope.GlobalHud &&
                    removedMaps.Contains(state.MapId))
                {
                    // New epochs clear removedMaps below; the old set must not filter a fresh world.
                    if (!newEpoch) continue;
                }
                var key = RuntimePresentationCodec.Identity(state);
                candidateEntries.TryGetValue(key, out var existing);
                if (existing != null &&
                    (existing.State.ObjectEpoch > state.ObjectEpoch ||
                     existing.State.ObjectEpoch == state.ObjectEpoch &&
                     (existing.State.ContentVersion > state.ContentVersion ||
                      existing.State.ContentVersion == state.ContentVersion && existing.State != state))) continue;
                candidateEntries[key] = new(state, now);
            }
            candidateBatches[batch.ProviderId] = batch;
        }

        // No live object changed until every batch decoded and all candidate transitions succeeded.
        if (newEpoch)
        {
            DetachWhere(_ => true);
            fragments.Clear();
            completedFragments.Clear();
            removedMaps.Clear();
            entries.Clear();
        }
        // Validate expiry and object generations before detaching any currently bound state.
        foreach (var (key, value) in candidateEntries.ToArray())
            if (value.State.ExpiresAtMs > 0 && value.State.ExpiresAtMs <= now) candidateEntries.Remove(key);
        foreach (var key in entries.Keys.Where(key => !candidateEntries.ContainsKey(key)).ToArray())
        {
            Detach(key);
            entries.Remove(key);
            removed++;
        }
        foreach (var (key, value) in candidateEntries)
        {
            if (!entries.TryGetValue(key, out var existing)) applied++;
            else if (existing.State != value.State) applied++;
            entries[key] = value;
        }
        batches.Clear();
        foreach (var (id, batch) in candidateBatches) batches[id] = batch;
        if (newEpoch)
        {
            hostEpoch = epoch;
        }
        offline = false;
        AcceptedAt = now;
        Reconcile(now);
        return 0;
    }

    private static bool SameBatch(RuntimePresentationBatch a, RuntimePresentationBatch b) =>
        a.Active == b.Active && a.ShapeId == b.ShapeId && a.ShapeVersion == b.ShapeVersion &&
        a.ProviderEpoch == b.ProviderEpoch && a.States.Count == b.States.Count &&
        a.States.All(state => b.States.Contains(state));

    public int ApplyFragment(long expectedEpoch, long frameId, int count, int index, byte[] bytes, long now)
    {
        if (expectedEpoch <= 0 || expectedEpoch < hostEpoch || offline || frameId == 0 || count <= 0 || count > 32 ||
            index < 0 || index >= count || bytes == null || now < 0 ||
            bytes.Length > RuntimePresentationCodec.MaxFrameBytes) return 1;
        var key = (expectedEpoch, frameId);
        if (completedFragments.ContainsKey(key)) return 1;
        if (!fragments.TryGetValue(key, out var pending))
        {
            if (fragments.Count >= 64 || (count > 1 && index == count - 1)) return 1;
            pending = new Fragment(count, now, new Dictionary<int, byte[]>());
        }
        else if (pending.Count != count) return 1;
        if (pending.Parts.ContainsKey(index) ||
            pending.Parts.Sum(part => part.Value.Length) + bytes.Length > RuntimePresentationCodec.MaxFrameBytes) return 1;
        pending.Parts.Add(index, (byte[])bytes.Clone());
        if (pending.Parts.Count != count)
        {
            fragments[key] = pending;
            return 0;
        }
        fragments.Remove(key);
        var complete = new byte[pending.Parts.Sum(part => part.Value.Length)];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            pending.Parts[i].CopyTo(complete, offset);
            offset += pending.Parts[i].Length;
        }
        int result = Apply(expectedEpoch, complete, now, out _, out _);
        if (result == 0) completedFragments[key] = now;
        return result;
    }

    public int Prune(long now)
    {
        if (now < 0) return 0;
        int count = 0;
        foreach (var pending in fragments.Where(part => now >= part.Value.Created && now - part.Value.Created >= 10000).ToArray())
            fragments.Remove(pending.Key);
        foreach (var complete in completedFragments.Where(part => now >= part.Value && now - part.Value >= 10000).ToArray())
            completedFragments.Remove(complete.Key);
        foreach (var (key, entry) in entries.Where(pair => pair.Value.State.ExpiresAtMs > 0 &&
                     pair.Value.State.ExpiresAtMs <= now).ToArray())
        {
            Detach(key);
            entries.Remove(key);
            count++;
        }
        // Prune is also the bounded main-thread retry point for late entities and same-ID replacements.
        Reconcile(now);
        return count;
    }

    public void RemoveMap(int mapId)
    {
        if (mapId < 0) return;
        removedMaps.Add(mapId);
        foreach (var (key, _) in entries.Where(pair => pair.Key.Item5 == mapId &&
                     pair.Key.Item4 != RuntimePresentationScope.GlobalHud).ToArray())
        {
            Detach(key);
            entries.Remove(key);
        }
    }

    private void Reconcile(long now)
    {
        foreach (var (key, entry) in entries.OrderBy(pair => pair.Key.Item3, StringComparer.Ordinal).ThenBy(pair => pair.Key.Item6, StringComparer.Ordinal).ToArray())
        {
            var state = entry.State;
            if (state.ExpiresAtMs > 0 && state.ExpiresAtMs <= now) continue;
            if (!playbacks.TryGetValue(state.ProviderId, out var playback) ||
                playback.ShapeId != state.ShapeId || playback.ShapeVersion != state.ShapeVersion)
            {
                Detach(key);
                continue;
            }
            object? target = null;
            try { target = playback.ResolveMainThread(state); }
            catch (Exception ex)
            {
                RecordPlaybackFault(state.ProviderId, ex);
                UnregisterPlayback(state.ProviderId, playback);
                continue;
            }
            attachments.TryGetValue(key, out var attachment);
            if (attachment != null && attachment.State == state && ReferenceEquals(attachment.Target, target)) continue;
            if (attachment != null) Detach(key);
            Action? detach;
            try { detach = playback.AttachMainThread(state, target); }
            catch (Exception ex)
            {
                RecordPlaybackFault(state.ProviderId, ex);
                UnregisterPlayback(state.ProviderId, playback);
                continue;
            }
            if (detach == null) continue;
            if (!playbacks.TryGetValue(state.ProviderId, out var current) || !ReferenceEquals(current, playback))
            {
                try { detach(); } catch (Exception ex) { RecordPlaybackFault(state.ProviderId, ex); }
                continue;
            }
            attachments[key] = new(state, target, detach);
        }
        // Entries may have been replaced without changing their shape/provider identity.
        var currentKeys = entries.Keys.ToHashSet();
        foreach (var key in attachments.Keys.Where(key => !currentKeys.Contains(key)).ToArray()) Detach(key);
    }

    private void DetachWhere(Func<(string, int, string, RuntimePresentationScope, int, string), bool> predicate)
    {
        foreach (var key in attachments.Keys.Where(predicate).ToArray()) Detach(key);
    }

    private void Detach((string, int, string, RuntimePresentationScope, int, string) key)
    {
        if (!attachments.Remove(key, out var attachment)) return;
        try { attachment.Detach(); }
        catch (Exception ex) { RecordPlaybackFault(key.Item3, ex); }
    }

    private static void RecordPlaybackFault(string providerId, Exception ex) =>
        SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, "RuntimeState.Playback." + providerId, ex);

    /// <summary>Disconnect detaches visuals but retains ordering watermarks for a same-session resume.</summary>
    public void Disconnect()
    {
        DetachWhere(_ => true);
        entries.Clear();
        fragments.Clear();
        offline = true;
    }

    /// <summary>Session/world reset detaches visuals but keeps locally registered replay implementations.</summary>
    public void Clear()
    {
        Disconnect();
        batches.Clear();
        completedFragments.Clear();
        removedMaps.Clear();
        hostEpoch = 0;
        offline = false;
    }

    internal void Reset()
    {
        Clear();
        playbacks.Clear();
    }

    public bool HasCurrent(in RuntimePresentationControlView c, long now) =>
        now >= 0 && c.HostEpoch == hostEpoch && batches.TryGetValue(c.ProviderId, out var batch) &&
        RuntimePresentationCodec.ControlMatches(batch, c, now) &&
        entries.ContainsKey(RuntimePresentationCodec.Identity(c));

    public RuntimePresentationSnapshot[] Snapshot(int? map = null, bool crossMap = true) =>
        entries.Values.Select(entry => entry.State).Where(state => map == null || state.Scope == RuntimePresentationScope.GlobalHud ||
            (crossMap && state.Scope == RuntimePresentationScope.CrossMap) || state.MapId == map)
            .OrderBy(state => state.ProviderId, StringComparer.Ordinal).ThenBy(state => state.ObjectId, StringComparer.Ordinal).ToArray();
}

internal abstract partial class RuntimePresentation
{
    internal static RuntimePresentationStore Scoped { get; } = new();
    internal static void ResetSession() => Scoped.Clear();
}

