using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Net;
using Verse;
using Verse.Sound;

namespace RimCoop.Sync;

internal static class MapVisualFrameType
{
    internal const ushort SustainedSound = 51;
}

/// <summary>Stable host instance identity. ActorId zero is a fixed-cell source, not an invented actor.</summary>
internal readonly record struct SustainedSoundSample(
    int Id, string DefName, int ActorId, int X, int Z, int StartGeneration, byte Maintenance, bool Ended = false)
{
    internal SustainedSoundSample AsEnded() => this with { Ended = true };
}

internal interface ISustainedSoundHostSource
{
    IList<SustainedSoundSample> Capture(Map map, out bool complete);
    void Reset();
}

/// <summary>Read-only main-thread sampling. Never call Maintain/End on a host Sustainer here.</summary>
internal sealed class SustainedSoundHostSource : ISustainedSoundHostSource
{
    private sealed record Identity(int Id, int Generation);
    private sealed record Observation(Identity Identity, SustainedSoundSample Sample, int MapId, bool Unknown);
    private readonly ConditionalWeakTable<Sustainer, Identity> identities = new();
    private readonly Dictionary<Sustainer, Observation> observed = new(ReferenceEqualityComparer.Instance);
    private int nextId, generation;
    internal const int MaxScannedInstances = 1024;

    internal static bool PreservesLocal(Sustainer source)
    {
        for (Thing? thing = source.info.Maker.Thing; thing != null;)
        {
            if (thing is RimWorld.Building_MusicalInstrument) return true;
            Thing? parent = thing.ParentHolder as Thing;
            if (parent == null || ReferenceEquals(parent, thing)) break;
            thing = parent;
        }
        return false;
    }

    private static bool Excluded(Sustainer source) =>
        source.def == null || !source.def.sustain || source.def.isUndefined ||
        source.def.context != SoundContext.MapOnly || string.IsNullOrEmpty(source.def.defName) ||
        MapVisualFrame.Utf8.GetByteCount(source.def.defName) > 128 || source.info.testPlay || ReferenceEquals(source.def.testSustainer, source) ||
        source.info.Maker is not { IsValid: true } || PreservesLocal(source) ||
        SustainedSoundPlayback.IsSpawning || SustainedSoundPlayback.IsLocallyOwned(source);

    public IList<SustainedSoundSample> Capture(Map map, out bool complete)
    {
        var result = new List<SustainedSoundSample>();
        complete = true;
        var all = Find.SoundRoot?.sustainerManager?.AllSustainers;
        if (all == null) { complete = false; return result; } // Unavailable observation is never an authoritative empty set.
        var seen = new HashSet<Sustainer>(ReferenceEqualityComparer.Instance);
        int scanned = 0;
        try
        {
            foreach (var source in all)
            {
                if (++scanned > MaxScannedInstances) { complete = false; break; }
                if (source == null || Excluded(source)) continue;
                TargetInfo maker = source.info.Maker;
                int mapId = maker.Map?.uniqueID ?? -1;
                var previous = observed.GetValueOrDefault(source);
                if (mapId != map.uniqueID && previous?.MapId != map.uniqueID) continue;
                if (source.Ended)
                {
                    if (previous != null && !previous.Unknown) result.Add(previous.Sample.AsEnded());
                    observed.Remove(source);
                    continue;
                }
                if (!maker.IsValid || maker.Map != map) continue;
                seen.Add(source);
                Thing? actor = maker.Thing;
                if (actor != null && (actor.thingIDNumber <= 0 || !actor.Spawned || actor.Map != map)) { complete = false; continue; }
                var identity = identities.GetValue(source, _ => new Identity(NextId(), ++generation));
                IntVec3 cell = maker.Cell;
                var sample = new SustainedSoundSample(identity.Id, source.def.defName, actor?.thingIDNumber ?? 0,
                    cell.x, cell.z, identity.Generation, (byte)source.info.Maintenance);
                // Off-camera sounds and non-active maps remain alive-but-unknown.
                // A zero local host volume is intentionally NOT a deletion signal.
                bool unknown = !source.info.IsOnCamera || Find.CurrentMap != map;
                observed[source] = new(identity, sample, map.uniqueID, unknown);
                if (unknown) complete = false;
                else result.Add(sample);
                if (result.Count > SustainedSoundPublisher.MaxInstances) { complete = false; break; }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            complete = false;
            Log.WarningOnce("[RimCoop.ModCompat] Sustained sound sampling incomplete: " + ex.GetBaseException().Message, 7841261);
        }
        foreach (var pair in observed.ToArray())
        {
            if (pair.Key.Ended || Excluded(pair.Key) || pair.Value.MapId != map.uniqueID) { observed.Remove(pair.Key); continue; }
            if (!seen.Contains(pair.Key)) complete = false; // Removal without Ended is not proof of deletion.
        }
        return result;
    }

    private int NextId()
    {
        if (nextId == int.MaxValue) throw new InvalidOperationException("Sustained sound identity exhausted");
        return ++nextId;
    }
    public void Reset() { identities.Clear(); observed.Clear(); nextId = generation = 0; }
}

/// <summary>Full, immutable per-map snapshots and one-shot explicit stop records.</summary>
internal sealed class SustainedSoundPublisher
{
    internal const ushort Id = MapVisualFrameType.SustainedSound;
    internal const byte Version = 1;
    internal const int MaxInstances = 64, MaxSamplesPerMap = 64;
    internal const long KeepAliveMs = 1000;
    internal const long SampleIntervalMs = 50;
    private readonly ISustainedSoundHostSource source;
    private readonly Dictionary<int, SustainedSoundSample[]> snapshots = new();
    internal ISustainedSoundHostSource Source => source;
    internal SustainedSoundPublisher(ISustainedSoundHostSource? source = null) => this.source = source ?? new SustainedSoundHostSource();

    internal byte[] Sample(Map map)
    {
        if (!snapshots.TryGetValue(map.uniqueID, out var active)) active = [];
        IList<SustainedSoundSample>? current = null;
        bool complete = false;
        try { current = source.Capture(map, out complete); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException) { }
        // Camera/scope culling, mutation during enumeration and over-limit scans
        // can neither introduce nor delete a sound; replay the last frozen live set.
        // Upsert visible facts, but preserve every unknown previous instance. An incomplete page is not deletion.
        if (current == null) return Encode(active, false);
        if (current.Count > MaxInstances) { current = current.Take(MaxInstances).ToArray(); complete = false; }
        var byId = new Dictionary<int, SustainedSoundSample>();
        if (!complete) foreach (var old in active) byId[old.Id] = old;
        var stops = new List<SustainedSoundSample>();
        foreach (var sample in current)
        {
            if (!byId.ContainsKey(sample.Id) && !sample.Ended && byId.Count >= MaxInstances)
            { complete = false; continue; } // Retain frozen live instances; never overflow or infer deletion.
            if (!byId.TryAdd(sample.Id, sample)) { complete = false; continue; }
            if (sample.Ended) { stops.Add(sample.AsEnded()); byId.Remove(sample.Id); }
        }
        foreach (var old in active)
            if (!byId.ContainsKey(old.Id) && !stops.Any(s => s.Id == old.Id)) stops.Add(old.AsEnded());
        snapshots[map.uniqueID] = byId.Values.Where(s => !s.Ended).ToArray();
        if (!complete && snapshots[map.uniqueID].Length == 0 && stops.Count == 0) return [];
        var transmitted = byId.Values.Concat(stops).ToArray();
        return Encode(transmitted, complete);
    }

    internal static byte[] Encode(IReadOnlyList<SustainedSoundSample> samples, bool complete)
    {
        using var stream = new MemoryStream(512);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)samples.Count);
        if (samples.Count == 0) return stream.ToArray();
        writer.Write((byte)(complete ? 1 : 0));
        foreach (var sample in samples)
        {
            writer.Write(sample.Id); MapVisualFrame.WriteName(writer, sample.DefName);
            writer.Write(sample.ActorId); writer.Write(sample.X); writer.Write(sample.Z);
            writer.Write(sample.StartGeneration); writer.Write(sample.Maintenance); writer.Write(sample.Ended);
        }
        return stream.ToArray();
    }
    internal void RemoveMap(int mapId) => snapshots.Remove(mapId);
    internal void Reset() { snapshots.Clear(); source.Reset(); }
}

/// <summary>Optional engine-level wiring; no per-item, per-source or third-party-mod patch.</summary>
internal static class SustainedSoundMirrorBridge
{
    private sealed class HostMap
    {
        internal byte[] Live = [], Stop = [];
        internal long NextSample, LastSent;
        internal int StopRepetitions, Retries;
    }
    private static readonly Dictionary<int, HostMap> maps = new();
    private static readonly SustainedSoundPublisher publisher = new();
    private static bool patched;
    private static long sequence;
    internal static bool IsPatched => patched;
    internal static SustainedSoundPublisher PublisherForTests => publisher;

    internal static void ApplyAll(Harmony harmony)
    {
        if (patched) return;
        static MethodInfo Method(Type type, string name) =>
            type.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) ??
            throw new MissingMethodException(type.FullName, name);
        void Postfix(Type type, string name, string handler) => harmony.Patch(Method(type, name),
            postfix: new HarmonyMethod(typeof(SustainedSoundMirrorBridge), handler));
        void Prefix(Type type, string name, string handler) => harmony.Patch(Method(type, name),
            prefix: new HarmonyMethod(typeof(SustainedSoundMirrorBridge), handler));
        Postfix(typeof(MapVisualPublisher), nameof(MapVisualPublisher.Flush), nameof(HostFlush));
        Postfix(typeof(MapVisualPublisher), nameof(MapVisualPublisher.Invalidate), nameof(Invalidate));
        Postfix(typeof(MapVisualPublisher), nameof(MapVisualPublisher.Reset), nameof(HostReset));
        Postfix(typeof(MapVisualPublisher), nameof(MapVisualPublisher.RemoveMap), nameof(HostRemove));
        Prefix(typeof(MapVisualReceiver), nameof(MapVisualReceiver.Receive), nameof(Receive));
        Prefix(typeof(MapVisualReceiver), nameof(MapVisualReceiver.Expire), nameof(ClientExpire));
        Prefix(typeof(MapVisualReceiver), nameof(MapVisualReceiver.Reset), nameof(ClientReset));
        Prefix(typeof(MapVisualReceiver), nameof(MapVisualReceiver.RemoveMap), nameof(ClientRemove));
        Postfix(typeof(ClientVisualTicker), nameof(ClientVisualTicker.UpdateOnMainThread), nameof(Tick));
        patched = true;
    }

    private static void HostFlush(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long now)
    {
        if (epoch <= 0 || peers.Count == 0 || RimCoopSession.IsMirrorClient) return;
        var game = Current.Game;
        if (game?.Maps is not { } maps) return;
        foreach (var map in maps)
        {
            if (map == null || map.Disposed) continue;
            if (!SustainedSoundMirrorBridge.maps.TryGetValue(map.uniqueID, out var state))
                SustainedSoundMirrorBridge.maps[map.uniqueID] = state = new();
            if (now < state.NextSample) continue;
            state.NextSample = now + SustainedSoundPublisher.SampleIntervalMs;
            byte[] previousLive = state.Live;
            byte[] body = publisher.Sample(map);
            if (body.Length == 0) continue; // Incomplete with no known source: skip, never forge authoritative empty.
            var decodedFrame = new MapVisualFrame(epoch, map.uniqueID, 0, 1,
                SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, body);
            if (!SustainedSoundPlayback.TryRead(decodedFrame, out var samples, out bool complete))
            { state.Retries = 2; continue; }
            var stops = samples.Where(s => s.Ended).ToArray();
            if (stops.Length != 0)
            { state.Stop = SustainedSoundPublisher.Encode(stops, complete: false); state.StopRepetitions = 3; }
            state.Live = SustainedSoundPublisher.Encode(samples.Where(s => !s.Ended).ToArray(), complete);
            bool isStop = state.StopRepetitions > 0;
            byte[] transmit = isStop ? state.Stop : state.Live;
            bool changed = stops.Length != 0 || !state.Live.AsSpan().SequenceEqual(previousLive);
            if (!changed && state.StopRepetitions == 0 && state.Retries == 0 && now - state.LastSent < SustainedSoundPublisher.KeepAliveMs) continue;
            byte[] frame = new MapVisualFrame(epoch, map.uniqueID, Current.Game.tickManager?.TicksGame ?? 0,
                ++sequence, SustainedSoundPublisher.Id, SustainedSoundPublisher.Version, transmit).Encode();
            bool ok = true;
            foreach (var peer in peers)
                if (!RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.MapVisualFrame, frame, dropIfFull: true)) ok = false;
            if (state.StopRepetitions > 0) state.StopRepetitions--;
            if (!ok) { state.Retries = 3; if (isStop) state.StopRepetitions = 3; }
            else if (state.Retries > 0) state.Retries--;
            state.LastSent = now;
        }
    }
    private static void Invalidate() { foreach (var state in maps.Values) state.Retries = 1; }
    private static void HostReset() { publisher.Reset(); maps.Clear(); sequence = 0; }
    private static void HostRemove(int mapId) { publisher.RemoveMap(mapId); maps.Remove(mapId); }
    private static bool Receive(byte[] bytes, long epoch, long now, ref bool __result)
    {
        if (!MapVisualFrame.TryRead(bytes, epoch, out var frame) || frame.Channel != SustainedSoundPublisher.Id) return true;
        __result = SustainedSoundReceiver.Receive(frame, now, epoch);
        return false;
    }
    private static void ClientExpire(long now) => SustainedSoundReceiver.Expire(now);
    private static void ClientReset() => SustainedSoundReceiver.Reset();
    private static void ClientRemove(int mapId) => SustainedSoundReceiver.RemoveMap(mapId);
    private static void Tick()
    {
        try { SustainedSoundReceiver.Tick(SustainedSoundPlayback.Now, Find.TickManager?.Paused ?? false); }
        catch (Exception ex) { SyncFaultTracker.RecordRecoverable(SyncFaultCategory.VisualFallback, nameof(SustainedSoundReceiver), ex); }
    }
}

