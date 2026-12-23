using System.Runtime.InteropServices;
using RimCoop.Core;
using RimCoop.Net;
using Verse;

namespace RimCoop.Sync;

internal sealed class MapDrawSender
{
    private MapDraw[] baseline = [], last = [];
    private long key, keyAt;
    private int stops;
    internal bool Force;
    internal readonly List<MapDraw> Commands = new(MapDrawFrame.Limit);
    internal int Frame = -1;
    internal long NextSample;
    internal bool Pending;
    private readonly HashSet<int> deferredPeers = new();

    internal void MarkPeerDeferred(int peerId) => deferredPeers.Add(peerId);

    internal bool ConsumePeerDeferred(int peerId) => deferredPeers.Remove(peerId);

    internal byte[]? Sample(long epoch, int map, int tick, ushort channel, ref long sequence, long now)
    {
        var draws = CollectionsMarshal.AsSpan(Commands);
        bool empty = draws.IsEmpty;
        bool refresh = Force || now - keyAt >= 500;
        if (empty && last.Length == 0 && (stops == 0 || !refresh)) return null;
        bool same = draws.Length == last.Length;
        for (int i = 0; same && i < draws.Length; i++)
        {
            same = draws[i].SameResource(last[i]);
            for (int j = 0; same && j < MapDraw.Floats; j++)
                same = draws[i].Value(j) == last[i].Value(j);
        }
        if (!refresh && same) return null;
        bool full = refresh || empty || key == 0 || draws.Length != baseline.Length;
        var body = MapDrawFrame.Encode(draws, full ? 0 : key, baseline);
        var packet = new MapVisualFrame(epoch, map, tick, ++sequence, channel, MapDrawFrame.Version, body).Encode();
        if (empty) stops = last.Length != 0 ? 2 : stops - 1;
        else stops = 0;
        last = draws.ToArray();
        if (full)
        {
            baseline = last;
            key = sequence;
            keyAt = now;
        }
        Force = false;
        return packet;
    }

    internal bool Idle => !Pending && last.Length == 0 && stops == 0;
}

internal sealed class MapDrawPublisher
{
    private readonly Dictionary<(Map Map, ushort Channel), MapDrawSender> streams = new();
    internal long SampleIntervalMs { get; set; } = 50;
    internal long ViewportDeferredDrawBytes { get; private set; }

    internal void Invalidate()
    {
        foreach (var stream in streams.Values) stream.Force = true;
    }

    internal void Reset()
    {
        streams.Clear();
        SampleIntervalMs = 50;
        ViewportDeferredDrawBytes = 0;
    }

    internal void RemoveMap(int mapId)
    {
        foreach (var key in streams.Keys.Where(k => k.Map == null || k.Map.uniqueID == mapId).ToArray())
            streams.Remove(key);
    }

    internal MapDrawSender? Begin(Map map, ushort channel, int frame, long now)
    {
        var key = (map, channel);
        if (!streams.TryGetValue(key, out var stream)) streams[key] = stream = new();
        if (now < stream.NextSample) return null;
        if (stream.Frame != frame)
        {
            stream.Frame = frame;
            stream.Commands.Clear();
            stream.Pending = true;
        }
        return stream.Pending ? stream : null;
    }

    internal void Flush(IReadOnlyList<AuthenticatedPeer> peers, long epoch, int tick, long now, ref long sequence)
    {
        foreach (var (key, stream) in streams)
        {
            var (map, channel) = key;
            if (map.Disposed) { streams.Remove(key); continue; }
            if (now < stream.NextSample) continue;
            if (map != Find.CurrentMap || !RimWorld.Planet.WorldRendererUtility.DrawingMap)
            {
                stream.Commands.Clear();
                stream.Pending = true;
            }
            if (!stream.Pending && now - stream.NextSample < 500) continue;
            if (!stream.Pending) stream.Commands.Clear();
            stream.Pending = false;
            stream.NextSample = now + Math.Max(50L, SampleIntervalMs);
            var packet = stream.Sample(epoch, map.uniqueID, tick, channel, ref sequence, now);
            if (packet != null)
            {
                var presences = CoopPresenceManager.Presences;
                foreach (var peer in peers)
                {
                    if (presences.TryGetValue(peer.PeerId, out var pres) &&
                        pres.LastSeenMs > 0 &&
                        now - pres.LastSeenMs <= CoopPresenceManager.PresenceTtlMs &&
                        pres.MapId >= 0 && pres.MapId != map.uniqueID)
                    {
                        ViewportDeferredDrawBytes += packet.Length;
                        stream.MarkPeerDeferred(peer.PeerId);
                        continue;
                    }
                    if (stream.ConsumePeerDeferred(peer.PeerId))
                    {
                        stream.Force = true;
                    }
                    if (!RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.MapVisualFrame, packet, dropIfFull: true))
                        stream.Force = true;
                }
            }
            if (stream.Idle && map != Find.CurrentMap) streams.Remove(key);
        }
    }
}

internal sealed class MapDrawPlayer
{
    private MapDraw[] baseline = [];
    private long sequence, key;
    private readonly HashSet<ulong> owners = new();
    internal bool HasOwner(ulong owner) => owners.Contains(owner);
    internal MapDraw[] Commands { get; private set; } = [];
    internal long LastSeen { get; private set; }

    internal bool Apply(MapVisualFrame frame, long now)
    {
        if (frame.Sequence <= sequence || !MapDrawFrame.Decode(frame.Body, key, baseline, out var draws, out bool full))
            return false;
        Commands = draws;
        owners.Clear();
        foreach (var draw in draws) owners.Add(draw.Owner);
        sequence = frame.Sequence;
        LastSeen = now;
        if (full)
        {
            key = sequence;
            baseline = draws;
        }
        return true;
    }

    // Track multiplicity. One local draw can satisfy at most one remote draw.
    internal ulong Match(in MapDraw local, ulong matched)
    {
        int limit = Math.Min(Commands.Length, 64);
        for (int i = 0; i < limit; i++)
            if ((matched & (1UL << i)) == 0 && Commands[i].MatchesLocal(local))
                return matched | (1UL << i);
        return matched;
    }
}

internal sealed class MapDrawReceiver
{
    private readonly Dictionary<(Map Map, ushort Channel), MapDrawPlayer> streams = new();

    internal bool Receive(Map map, MapVisualFrame frame, long now)
    {
        var key = (map, frame.Channel);
        if (streams.TryGetValue(key, out var player)) return player.Apply(frame, now);
        player = new();
        if (!player.Apply(frame, now)) return false;
        streams[key] = player;
        return true;
    }

    internal MapDrawPlayer? Active(Map map, ushort channel, long now) =>
        streams.TryGetValue((map, channel), out var player) && player.Commands.Length != 0 &&
        now - player.LastSeen < 1250 ? player : null;

    internal void Expire(long now)
    {
        foreach (var (key, player) in streams)
            if (key.Map == null || key.Map.Disposed || now - player.LastSeen >= 3000) streams.Remove(key);
    }

    internal void RemoveMap(int mapId)
    {
        foreach (var key in streams.Keys.Where(k => k.Map == null || k.Map.uniqueID == mapId).ToArray())
            streams.Remove(key);
    }

    internal void Reset() => streams.Clear();
}
