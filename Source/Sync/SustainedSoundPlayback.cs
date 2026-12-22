using RimCoop.Core;
using Verse;
using Verse.Sound;
using System.Runtime.CompilerServices;

namespace RimCoop.Sync;

internal enum SustainedFrameResult { Rejected, Applied, StaleOrAbandoned, Deferred, DeferredFull }

internal interface ISustainedSoundHandle
{
    object? Anchor { get; }
    bool Ended { get; }
    void Maintain(TargetInfo target);
    void End();
}
internal interface ISustainedSoundPlayerFactory
{
    ISustainedSoundHandle? Create(Map map, SustainedSoundSample sample, Thing? actor);
}

internal interface ISustainedSoundExistingSources
{
    bool TryAdopt(SustainedSoundSample sample, Thing? actor, int x, int z, out ISustainedSoundHandle? adopted);
    void Maintain(ISustainedSoundHandle handle);
    void End(ISustainedSoundHandle handle);
}
internal sealed class ExistingSoundAdapter : ISustainedSoundHandle
{
    private readonly Sustainer source; private readonly ISustainedSoundExistingSources owner;
    internal ExistingSoundAdapter(Sustainer source, ISustainedSoundExistingSources owner) { this.source = source; this.owner = owner; }
    public object? Anchor => source.info.Maker.Thing;
    public bool Ended => source.Ended;
    public void Maintain(TargetInfo target) => owner.Maintain(this);
    public void End() => owner.End(this);
}

internal static class SustainedSoundFactory
{
    private static readonly ConditionalWeakTable<Sustainer, object> owned = new();
    private static readonly object Marker = new();
    internal static int Spawning;
    internal static bool Owns(Sustainer source) => owned.TryGetValue(source, out _);
    internal static ISustainedSoundHandle? Create(Map map, SustainedSoundSample sample, Thing? actor)
    {
        if (sample.Id <= 0 || sample.Ended || sample.ActorId < 0 || sample.ActorId > 0 != (actor != null) ||
            !Enum.IsDefined((MaintenanceType)sample.Maintenance) || map.Disposed) return null;
        if (actor != null && (!actor.Spawned || actor.Map != map)) return null;
        if (actor == null && (sample.X < 0 || sample.X >= map.Size.x || sample.Z < 0 || sample.Z >= map.Size.z)) return null;
        if (string.IsNullOrEmpty(sample.DefName) || sample.DefName.Length > 255) return null;
        SoundDef? def = DefDatabase<SoundDef>.GetNamedSilentFail(sample.DefName);
        if (def == null || !def.sustain || def.isUndefined || def.context != SoundContext.MapOnly ||
            def.subSounds == null || def.subSounds.Count == 0) return null;
        var target = actor != null ? new TargetInfo(actor) : new TargetInfo(new IntVec3(sample.X, 0, sample.Z), map);
        Spawning++;
        try
        {
            // TrySpawnSustainer uses the client engine's listener and audio settings.
            // Do not network a resource path or a type. Absent defs/resources are silent no-ops.
            var created = def.TrySpawnSustainer(SoundInfo.InMap(target, (MaintenanceType)sample.Maintenance));
            if (created == null) return null;
            owned.Add(created, Marker);
            return new Handle(created);
        }
        catch { return null; }
        finally { Spawning--; }
    }
    private sealed class Handle(Sustainer source) : ISustainedSoundHandle
    {
        public object? Anchor => source.info.Maker.Thing;
        public bool Ended => source.Ended;
        public void Maintain(TargetInfo target)
        {
            if (source.Ended) return;
            try
            {
                source.info = SoundInfo.InMap(target, source.info.Maintenance);
                if (source.info.Maintenance == MaintenanceType.PerFrame) source.Maintain();
            }
            catch { }
        }
        public void End()
        {
            try { if (!source.Ended) source.End(); }
            catch { }
            finally { owned.Remove(source); }
        }
    }
}

internal static class SustainedSoundReceiver
{
    private sealed class Entry
    {
        internal SustainedSoundPlayback? Playback;
        internal (long Epoch, long Sequence) Latest;
        internal long LastFrame;
    internal long? PausedAt;
        internal int MapId;
        internal bool Deferred;
        internal SustainedSoundFrame Pending;
    }
    private readonly record struct SustainedSoundFrame(long Epoch, long Sequence, byte[] Body);
    private static readonly Dictionary<int, Entry> Entries = new();
    internal const int MaxMaps = 64, MaxDeferred = 16;
    private static long currentEpoch;
    internal static int DeferredCount => Entries.Values.Count(e => e.Deferred);

    internal static SustainedFrameResult ReceiveForTest(MapVisualFrame frame, long now, Map? map = null) =>
        ReceiveCore(frame, now, frame.Epoch, map);
    internal static bool Receive(MapVisualFrame frame, long now, long expectedEpoch) =>
        ReceiveCore(frame, now, expectedEpoch, null) != SustainedFrameResult.Rejected;

    private static SustainedFrameResult ReceiveCore(MapVisualFrame frame, long now, long expectedEpoch, Map? forcedMap, bool replay = false)
    {
        if (frame.Epoch != expectedEpoch || frame.Epoch < currentEpoch || frame.Channel != SustainedSoundPublisher.Id ||
            frame.Version != SustainedSoundPublisher.Version || !SustainedSoundPlayback.ValidateFrame(frame) ||
            !SustainedSoundPlayback.TryRead(frame, out var samples, out bool complete))
            return SustainedFrameResult.Rejected;
        if (!Entries.TryGetValue(frame.MapId, out var entry))
        {
            if (Entries.Count >= MaxMaps) return SustainedFrameResult.Rejected;
            Entries[frame.MapId] = entry = new() { MapId = frame.MapId, LastFrame = now };
        }
        if (!replay && (entry.Latest.Epoch > frame.Epoch || entry.Latest.Epoch == frame.Epoch && entry.Latest.Sequence >= frame.Sequence))
            return SustainedFrameResult.StaleOrAbandoned;
        Map? map = forcedMap;
        if (map == null || map.Disposed) map = SustainedSoundPlayback.ResolveMap(frame.MapId);
        if (map != null && map.uniqueID != frame.MapId) return SustainedFrameResult.Rejected;
        if (map == null || map.Disposed)
        {
            if (entry.Playback != null)
            {
                SustainedSoundPlayback.Entries.Remove(frame.MapId);
                entry.Playback.Clear();
            }
            if (!entry.Deferred && Entries.Values.Count(e => e.Deferred) >= MaxDeferred)
            { Entries.Remove(frame.MapId); return SustainedFrameResult.DeferredFull; }
            entry.Pending = new(frame.Epoch, frame.Sequence, frame.Body.ToArray());
            entry.Deferred = true; entry.LastFrame = now;
            entry.Latest = (frame.Epoch, frame.Sequence);
            currentEpoch = frame.Epoch;
            return SustainedFrameResult.Deferred;
        }
        if (entry.Playback is { } previous && !ReferenceEquals(previous.Map, map))
        { previous.Clear(); entry.Playback = null; }
        entry.Playback ??= SustainedSoundPlayback.GetOrCreate(map);
        if (!entry.Playback.ApplyDecoded(frame.MapId, samples, complete, now)) return SustainedFrameResult.Rejected;
        entry.Latest = (frame.Epoch, frame.Sequence);
        entry.LastFrame = now; entry.Deferred = false; entry.Pending = default;
        currentEpoch = frame.Epoch;
        return SustainedFrameResult.Applied;
    }

    internal static void Tick(long now, bool paused)
    {
        foreach (var pair in Entries.ToArray())
        {
            var entry = pair.Value;
            if (paused) entry.PausedAt ??= now;
            else if (entry.PausedAt is { } pauseStarted)
            { entry.LastFrame += Math.Max(0, now - pauseStarted); entry.PausedAt = null; }
            if (entry.Playback is { } playback && playback.Tick(now, paused))
            {
                entry.Playback = null;
                if (!entry.Deferred) { Entries.Remove(pair.Key); continue; }
            }
            if (entry.Deferred)
            {
                Map? map = SustainedSoundPlayback.ResolveMap(pair.Key);
                if (map != null && !map.Disposed)
                {
                    var pending = entry.Pending;
                    entry.Deferred = false;
                    entry.Latest = default;
                    ReceiveCore(new MapVisualFrame(pending.Epoch, pair.Key, 0, pending.Sequence,
                        SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, pending.Body), now, pending.Epoch, map, replay: true);
                }
                else if (!paused && now - entry.LastFrame >= SustainedSoundPlayback.KeepAliveMs)
                { Entries.Remove(pair.Key); continue; }
            }
        }
    }
    internal static SustainedFrameResult Receive(Map? map, long epoch, int mapId, long sequence, byte[] body, long now) =>
        ReceiveForTest(new MapVisualFrame(epoch, mapId, 0, sequence, SustainedSoundPublisher.Id,
            SustainedSoundPublisher.Version, body), now, map);
    internal static void Expire(long now) => Tick(now, Find.TickManager?.Paused ?? false);
    internal static void RemoveMap(int mapId)
    {
        if (Entries.Remove(mapId, out var entry)) entry.Playback?.Clear();
        if (SustainedSoundPlayback.Entries.TryGetValue(mapId, out var playback)) playback.Clear();
    }
    internal static void Reset()
    {
        foreach (var entry in Entries.Values) entry.Playback?.Clear();
        Entries.Clear();
        currentEpoch = 0;
        SustainedSoundPlayback.Reset();
    }
    internal static void ResetForTests() { Reset(); SustainedSoundPlayback.ResetForTests(); }
}

/// <summary>Concrete production playback, also exposing MapVisualPlayback for the real engine boundary.</summary>
internal sealed class SustainedSoundPlayback : MapVisualPlayback
{
    internal const int MaxInstances = 128, MaxBody = 64 * 1024, MaxWireRecords = 128;
    internal const long KeepAliveMs = 5000, MaintainTickMs = 60;
    internal static readonly Dictionary<int, SustainedSoundPlayback> Entries = new();
    internal static Func<long> Clock = () => Environment.TickCount64;
    internal static long Now => Clock();
    internal static bool IsSpawning => SustainedSoundFactory.Spawning > 0;
    internal static bool IsLocallyOwned(Sustainer source) => SustainedSoundFactory.Owns(source);
    internal static int Count => Entries.Values.Sum(p => p.active.Count);
    internal Map Map { get; }
    private sealed class Active { internal SustainedSoundSample Sample; internal ISustainedSoundHandle Handle = null!; }
    private readonly Dictionary<int, Active> active = new();
    private readonly Dictionary<int, long> retryAfter = new();
    private static ISustainedSoundPlayerFactory? factory;
    private static ISustainedSoundExistingSources? existing;
    private long seen;
    private long? pausedAt;
    private long nextMaintain;

    private SustainedSoundPlayback(Map map, long now) { Map = map; seen = now; }
    internal SustainedSoundPlayback(Map map) : this(map, Now) { }
    internal static Func<int, Map?> MapResolver = id => Current.Game?.Maps?.FirstOrDefault(m => m != null && m.uniqueID == id && !m.Disposed);
    internal static Map? ResolveMap(int mapId) => MapResolver(mapId);
    internal static SustainedSoundPlayback GetOrCreate(Map map)
    {
        if (Entries.TryGetValue(map.uniqueID, out var found) && ReferenceEquals(found.Map, map)) return found;
        if (Entries.Count >= SustainedSoundReceiver.MaxMaps) throw new InvalidOperationException("Sustained sound map limit");
        var created = new SustainedSoundPlayback(map, Now);
        Entries[map.uniqueID] = created;
        return created;
    }
    private static Thing? Actor(Map map, int id) => map.listerThings?.AllThings?.FirstOrDefault(t => t != null && t.thingIDNumber == id);

    internal static bool ValidateFrame(MapVisualFrame frame)
    {
        if (frame.Channel != SustainedSoundPublisher.Id || frame.Version != SustainedSoundPublisher.Version ||
            frame.MapId < 0 || frame.Epoch <= 0 || frame.Sequence <= 0 ||
            frame.Body is not { Length: >= 2 and <= MaxBody }) return false;
        int count = frame.Body[0] | frame.Body[1] << 8;
        return count <= MaxWireRecords && (count == 0 || frame.Body.Length >= 3 + count * 23);
    }
    internal static bool TryRead(MapVisualFrame frame, out SustainedSoundSample[] samples, out bool complete)
        => TryRead(frame, out samples, out complete, out _);

    internal static bool TryRead(MapVisualFrame frame, out SustainedSoundSample[] samples, out bool complete, out string failure)
    {
        samples = []; complete = false; failure = "none";
        if (!ValidateFrame(frame)) return false;
        int count = frame.Body[0] | frame.Body[1] << 8;
        if (frame.Body.Length == 2 && count == 0) { complete = true; return true; }
        if (frame.Body.Length < 3 + count * 23) return false;
        try
        {
            using var stream = new MemoryStream(frame.Body, writable: false);
            using var reader = new BinaryReader(stream);
            reader.ReadUInt16(); int flag = reader.ReadByte();
            if (flag > 1) { failure = "invalid complete flag"; return false; }
            complete = flag == 1;
            var ids = new HashSet<int>();
            var read = new SustainedSoundSample[count];
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadInt32(); string def = MapVisualFrame.ReadName(reader);
                int actor = reader.ReadInt32(), x = reader.ReadInt32(), z = reader.ReadInt32(), generation = reader.ReadInt32();
                byte maintenance = reader.ReadByte(); bool ended = reader.ReadBoolean();
                if (id <= 0 || generation <= 0 || actor < 0 || def.Any(char.IsControl) ||
                    !Enum.IsDefined(typeof(MaintenanceType), (byte)maintenance) || !ids.Add(id) ||
                    actor == 0 && (Math.Abs((long)x) > 1000000 || Math.Abs((long)z) > 1000000))
                {
                    failure = $"record {i}: {id} {def} actor={actor} at={x},{z} generation={generation} maintenance={maintenance} ended={ended}; offset={stream.Position}";
                    return false;
                }
                read[i] = new(id, def, actor, x, z, generation, maintenance, ended);
            }
            if (stream.Position != stream.Length) { failure = $"trailing bytes {stream.Position}/{stream.Length}"; return false; }
            samples = read;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or OverflowException)
        { failure = ex.GetBaseException().Message; return false; }
    }

    internal override bool Apply(MapVisualFrame frame) => !Map.Disposed &&
        TryRead(frame, out var samples, out bool complete) && ApplyDecoded(Map.uniqueID, samples, complete, Now);

    internal bool ApplyDecoded(int mapId, SustainedSoundSample[] samples, bool complete, long now)
    {
        if (Map.Disposed || mapId != Map.uniqueID || Map.uniqueID < 0 || samples.Count(s => !s.Ended) > SustainedSoundPublisher.MaxInstances) return false;
        foreach (var sample in samples)
        {
            if (sample.Ended) Retire(sample.Id);
        }
        if (complete)
        {
            foreach (int id in active.Keys.Where(id => !samples.Any(s => s.Id == id && !s.Ended)).ToArray()) Retire(id);
            foreach (int id in retryAfter.Keys.Where(id => !samples.Any(s => s.Id == id && !s.Ended)).ToArray()) retryAfter.Remove(id);
        }
        foreach (var sample in samples.Where(s => !s.Ended))
        {
            if (active.TryGetValue(sample.Id, out var old))
            {
                if (old.Sample.DefName == sample.DefName && old.Sample.ActorId == sample.ActorId &&
                    old.Sample.StartGeneration == sample.StartGeneration && old.Sample.Maintenance == sample.Maintenance &&
                    (sample.ActorId > 0 || old.Sample.X == sample.X && old.Sample.Z == sample.Z))
                { old.Sample = sample; continue; }
                Retire(sample.Id); // Resource/continuity/attachment replacement: movement alone never retires.
            }
            Begin(sample, now);
        }
        seen = now;
        if (pausedAt.HasValue) pausedAt = now;
        return true;
    }

    private void Begin(SustainedSoundSample sample, long now)
    {
        while (Count >= MaxInstances)
        {
            var oldest = Entries.Values.SelectMany(p => p.active.Keys.Select(id => (Playback: p, Id: id)))
                .OrderBy(p => p.Playback.seen).ThenBy(p => p.Id).FirstOrDefault();
            if (oldest.Playback == null) return;
            oldest.Playback.Retire(oldest.Id);
        }
        if (active.Count >= SustainedSoundPublisher.MaxInstances)
        { retryAfter[sample.Id] = now + SustainedSoundPublisher.KeepAliveMs; return; }
        if (retryAfter.TryGetValue(sample.Id, out long retry) && now < retry) return;
        retryAfter.Remove(sample.Id);
        Thing? actor = sample.ActorId > 0 ? Actor(Map, sample.ActorId) : null;
        if (sample.ActorId > 0 && (actor == null || !actor.Spawned || actor.Map != Map))
        { retryAfter[sample.Id] = now + SustainedSoundPublisher.KeepAliveMs; return; }
        try
        {
            if (existing != null && existing.TryAdopt(sample, actor, sample.X, sample.Z, out var adopted) && adopted != null)
            {
                active[sample.Id] = new() { Sample = sample, Handle = adopted };
                return;
            }
            ISustainedSoundHandle? handle = factory == null ? SustainedSoundFactory.Create(Map, sample, actor) : factory.Create(Map, sample, actor);
            if (handle is ExistingSoundAdapter local && local.Anchor is { } localAnchor && !ReferenceEquals(localAnchor, actor))
            { retryAfter[sample.Id] = now + SustainedSoundPublisher.KeepAliveMs; return; }
            // Never hand an adopted local Sustainer to the owned-instance End boundary.
            if (handle?.Anchor is { } anchor && !ReferenceEquals(anchor, actor)) { handle.End(); return; }
            if (handle != null) active[sample.Id] = new() { Sample = sample, Handle = handle };
            else retryAfter[sample.Id] = now + SustainedSoundPublisher.KeepAliveMs;
        }
        catch { retryAfter[sample.Id] = now + SustainedSoundPublisher.KeepAliveMs; }
    }

    private void Retire(int id)
    {
        if (!active.TryGetValue(id, out var old)) return;
        active.Remove(id);
        retryAfter.Remove(id);
        try { old.Handle.End(); } catch { }
    }
    internal bool Tick(long now, bool paused)
    {
        if (Map.Disposed) { Clear(); return true; }
        if (paused) { pausedAt ??= now; return false; }
        if (pausedAt is { } since) { seen += Math.Max(0, now - since); pausedAt = null; }
        bool maintain = now >= nextMaintain;
        if (maintain) nextMaintain = now + MaintainTickMs;
        foreach (var pair in active.ToArray())
        {
            try
            {
                if (pair.Value.Handle.Ended) { Retire(pair.Key); continue; }
                var sample = pair.Value.Sample;
                Thing? actor = sample.ActorId > 0 ? Actor(Map, sample.ActorId) : null;
                if (sample.ActorId > 0 && (actor == null || !actor.Spawned || actor.Map != Map))
                { Retire(pair.Key); continue; }
                var target = actor != null ? new TargetInfo(actor) : new TargetInfo(new IntVec3(sample.X, 0, sample.Z), Map);
                if (maintain) pair.Value.Handle.Maintain(target);
            }
            catch { Retire(pair.Key); }
        }
        if (now - seen >= KeepAliveMs) { Clear(); return true; }
        return false;
    }
    internal override void Clear()
    {
        foreach (int id in active.Keys.ToArray()) Retire(id);
        retryAfter.Clear();
        if (ReferenceEquals(Entries.GetValueOrDefault(Map.uniqueID), this)) Entries.Remove(Map.uniqueID);
    }
    internal static void SetFactoryForTests(ISustainedSoundPlayerFactory? value, ISustainedSoundExistingSources? existingSources = null)
    { factory = value; existing = existingSources; }
    internal static void Reset()
    {
        foreach (var playback in Entries.Values.ToArray()) playback.Clear();
        Entries.Clear();

    }
    internal static void ResetForTests()
    { Reset(); factory = null; existing = null; MapResolver = id => Current.Game?.Maps?.FirstOrDefault(m => m != null && m.uniqueID == id && !m.Disposed); Clock = () => Environment.TickCount64; }
}

