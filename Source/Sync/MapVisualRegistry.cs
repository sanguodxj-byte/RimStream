using System.Collections;
using System.Reflection;
using RimCoop.Core;
using RimCoop.Net;
using Verse;

namespace RimCoop.Sync;

// Registration is local and main-thread only. Each adapter owns a render list,
// never a gameplay tick or a scheduled action.
internal static class MapVisualRegistry
{
    private static readonly Dictionary<ushort, MapVisualAdapter> Channels = new();
    private static readonly HashSet<ushort> Faulted = new();
    internal static IEnumerable<MapVisualAdapter> All => Channels.Values;
    internal static bool Enabled => Channels.Count != 0;

    internal static void SetFaulted(ushort channel, bool faulted)
    {
        if (faulted) Faulted.Add(channel);
        else Faulted.Remove(channel);
    }

    internal static bool IsFaulted(ushort channel) => Faulted.Contains(channel);
    internal static void ClearFaults() => Faulted.Clear();

    internal static bool Owns(Type type)
    {
        foreach (var adapter in Channels.Values)
            if (adapter.OwnsDraws && !Faulted.Contains(adapter.Channel) && adapter.Type.IsAssignableFrom(type)) return true;
        return false;
    }

    internal static bool Owns(Type type, ComponentEntryKind entry)
    {
        foreach (var adapter in Channels.Values)
            if (adapter.Owns(entry) && !Faulted.Contains(adapter.Channel) && adapter.Type.IsAssignableFrom(type)) return true;
        return false;
    }

    internal static MapVisualAdapter? Find(ushort id, byte version) =>
        Channels.TryGetValue(id, out var adapter) && adapter.Version == version ? adapter : null;

    internal static void Register(MapVisualAdapter adapter)
    {
        if (adapter.Channel is 0 or MapDrawFrame.Update or MapDrawFrame.Draw or MapDrawFrame.GameUpdate || adapter.Version == 0 ||
            Channels.Values.Any(a => (a.Type.IsAssignableFrom(adapter.Type) || adapter.Type.IsAssignableFrom(a.Type)) &&
                (a.OwnsDraws && adapter.OwnsDraws || a.OwnsUpdate && adapter.OwnsUpdate || a.OwnsOnGui && adapter.OwnsOnGui)))
            throw new ArgumentException("Invalid or duplicate map visual adapter");
        Channels.Add(adapter.Channel, adapter);
    }

    internal static bool Unregister(ushort channel)
    {
        if (!Channels.Remove(channel)) return false;
        Faulted.Remove(channel);
        return true;
    }

    internal static void Bind(string assembly, string name, Func<Type, MapVisualAdapter> create)
    {
        try
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == assembly)?.GetType(name);
            if (type == null) return;
            Register(create(type));
            Log.Message($"[RimCoop.ModCompat] Map visual channel ready for {name}");
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.ModCompat] Map visual channel unavailable for {name}: {ex.GetBaseException().Message}");
        }
    }
}

internal abstract class MapVisualAdapter
{
    private readonly FieldInfo? list;
    internal virtual bool OwnsDraws => true;
    internal virtual bool OwnsUpdate => OwnsDraws;
    internal virtual bool OwnsOnGui => OwnsDraws;
    internal bool Owns(ComponentEntryKind entry) => entry == ComponentEntryKind.Update ? OwnsUpdate : OwnsOnGui;
    internal readonly ushort Channel;
    internal readonly byte Version;
    internal readonly Type Type;
    protected readonly Type Element;
    internal static readonly byte[] Empty = [0, 0];

    protected MapVisualAdapter(ushort channel, byte version, Type type, string? field)
    {
        Channel = channel;
        Version = version;
        Type = type;
        if (!typeof(MapComponent).IsAssignableFrom(type)) throw new ArgumentException(nameof(type));
        if (field == null) { Element = typeof(void); return; }
        list = Field(type, field);
        if (!list.FieldType.IsGenericType ||
            list.FieldType.GetGenericTypeDefinition() != typeof(List<>))
            throw new InvalidOperationException("Expected a map component with a List<T> field");
        Element = list.FieldType.GetGenericArguments()[0];
    }

    protected static FieldInfo Field(Type type, string name, Type? expected = null)
    {
        FieldInfo? f = null;
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            f = cur.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) break;
        }
        if (f == null || (expected != null && f.FieldType != expected))
            throw new MissingFieldException(type.FullName, name);
        return f;
    }

    protected static MethodInfo Method(Type type, string name, Type[] parameterTypes)
    {
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var m = cur.GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly,
                binder: null,
                types: parameterTypes,
                modifiers: null);
            if (m != null) return m;
        }
        throw new MissingMethodException(type.FullName, name);
    }

    internal MapComponent? Resolve(Map map)
    {
        MapComponent? found = null;
        if (map.components != null)
        {
            foreach (var component in map.components)
            {
                if (component == null || !Type.IsInstanceOfType(component)) continue;
                if (found != null) return null;
                found = component;
            }
        }
        return found;
    }

    protected IList Items(MapComponent component) => (IList)list!.GetValue(component)!;

    // A provider may project multiple transient lists into one bounded snapshot.
    protected virtual IList CaptureItems(MapComponent component) => Items(component);

    internal byte[] Capture(MapComponent component)
    {
        var items = CaptureItems(component);
        if (items.Count == 0) return Empty;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        ushort count = 0;
        for (int i = Math.Max(0, items.Count - MapVisualFrame.MaxInstances); i < items.Count; i++)
        {
            long offset = stream.Position;
            if (items[i] is not { } item || !Write(writer, item)) continue;
            if (stream.Position > MapVisualFrame.MaxBody)
            {
                stream.SetLength(offset);
                break;
            }
            count++;
        }
        if (count == 0) return Empty;
        stream.Position = 0;
        writer.Write(count);
        return stream.ToArray();
    }

    protected abstract bool Write(BinaryWriter writer, object item);
    internal abstract MapVisualPlayback Create(Map map, MapComponent component);
}

internal abstract class MapVisualPlayback
{
    internal abstract bool Apply(MapVisualFrame frame);
    internal abstract void Clear();
}

internal abstract class MapVisualPlayback<T> : MapVisualPlayback
{
    protected abstract T Read(BinaryReader reader, int tick);
    protected abstract void Reconcile(T[] samples, int tick);
    protected virtual bool Valid(T[] samples) => true;

    internal sealed override bool Apply(MapVisualFrame frame)
    {
        // Validate the entire snapshot before modifying a single live instance.
        T[] samples;
        try
        {
            using var stream = new MemoryStream(frame.Body, writable: false);
            using var reader = new BinaryReader(stream);
            int count = reader.ReadUInt16();
            if (count > MapVisualFrame.MaxInstances) return false;
            samples = new T[count];
            for (int i = 0; i < count; i++) samples[i] = Read(reader, frame.Tick);
            if (stream.Position != stream.Length) return false;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            return false;
        }
        if (!Valid(samples)) return false;
        Reconcile(samples, frame.Tick);
        return true;
    }
}

internal sealed class MapVisualPublisher
{
    private sealed class State
    {
        internal byte[] Last = MapVisualAdapter.Empty;
        internal long SentAt;
        internal bool Force;
        internal int EmptyRetries;
    }

    private readonly Dictionary<(int Map, ushort Channel), State> states = new();
    private long sequence, lastSample, lastPrune;
    internal readonly MapDrawPublisher Draws = new();
    internal bool Owns(Type type) => MapVisualRegistry.Owns(type);
    internal bool Owns(Type type, ComponentEntryKind entry) => MapVisualRegistry.Owns(type, entry);

    internal void Invalidate()
    {
        Draws.Invalidate();
        foreach (var state in states.Values) state.Force = true;
        lastSample = 0;
    }

    internal void Reset(bool newWorld)
    {
        Draws.Reset();
        if (newWorld) MapVisualRegistry.ClearFaults();
        states.Clear();
        lastSample = 0;
        if (newWorld) sequence = 0;
    }

    internal void RemoveMap(int mapId)
    {
        Draws.RemoveMap(mapId);
        foreach (var key in states.Keys)
            if (key.Map == mapId) states.Remove(key);
    }

    internal void Flush(IReadOnlyList<AuthenticatedPeer> peers, long epoch, long now)
    {
        Draws.Flush(peers, epoch, Current.Game?.tickManager?.TicksGame ?? 0, now, ref sequence);
        if (!MapVisualRegistry.Enabled || now - lastSample < 50 || Current.Game?.Maps is not { } maps) return;
        lastSample = now;
        if (now - lastPrune >= 10000)
        {
            lastPrune = now;
            foreach (var key in states.Keys)
                if (EntityLookup.FindMap(key.Map) == null) states.Remove(key);
        }
        int tick = Current.Game.tickManager?.TicksGame ?? 0;
        foreach (var map in maps)
        {
            if (map == null || map.Disposed) continue;
            foreach (var adapter in MapVisualRegistry.All)
            {
                if (adapter.Resolve(map) is not { } component) continue;
                try
                {
                    var frame = Sample(adapter, component, epoch, map.uniqueID, tick, now);
                    if (frame == null) continue;
                    foreach (var peer in peers)
                        if (!RimCoopSession.TrySendToPeer(peer.PeerId, PacketType.MapVisualFrame, frame, dropIfFull: true))
                            states[(map.uniqueID, adapter.Channel)].Force = true;
                }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimCoop.ModCompat] Send {adapter.Type}: {ex.GetBaseException().Message}", 7841010 + adapter.Channel);
                }
            }
        }
    }

    private static FeatureFaultKey VisualSampleFaultKey(Type adapterType, ushort channel, long epoch) => new(
        Math.Max(1L, epoch).ToString(System.Globalization.CultureInfo.InvariantCulture),
        FeatureFaultRole.Host,
        adapterType.Assembly.GetName().Name ?? "unknown",
        adapterType.FullName ?? adapterType.Name,
        "MapVisualSample:" + channel,
        "host-visual");

    internal byte[]? Sample(MapVisualAdapter adapter, MapComponent component, long epoch, int map, int tick, long now)
    {
        var key = (map, adapter.Channel);
        bool isolationEnabled = UI.RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true;
        var faultKey = VisualSampleFaultKey(adapter.Type, adapter.Channel, epoch);
        bool wasProbe = false;
        bool recoveredThisSample = false;

        if (MapVisualRegistry.IsFaulted(adapter.Channel) && isolationEnabled && now >= 0)
        {
            var decision = FeatureFaultRegistry.Shared.Evaluate(faultKey, now, FeatureFaultOperation.ReadOnlyOrLocal, out _);
            if (decision == FeatureIsolationAction.ProbeAllowed)
            {
                wasProbe = true;
                MapVisualRegistry.SetFaulted(adapter.Channel, false);
            }
        }

        byte[] body;
        try
        {
            body = MapVisualRegistry.IsFaulted(adapter.Channel) ? MapVisualAdapter.Empty : adapter.Capture(component);
            if (wasProbe)
            {
                FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, true, Math.Max(0L, now));
                recoveredThisSample = true;
            }
        }
        catch (Exception ex)
        {
            MapVisualRegistry.SetFaulted(adapter.Channel, true);
            body = MapVisualAdapter.Empty;
            if (isolationEnabled && now >= 0)
            {
                string reason = ex.GetType().Name + ": " + ex.GetBaseException().Message;
                if (wasProbe)
                {
                    FeatureFaultRegistry.Shared.ReportProbeResult(faultKey, false, now, reason);
                }
                else
                {
                    for (int f = 0; f < FeatureFaultRegistry.DefaultFailureThreshold; f++)
                        FeatureFaultRegistry.Shared.ReportFailure(faultKey, reason, now, FeatureFaultOperation.ReadOnlyOrLocal);
                }
            }
            Log.WarningOnce($"[RimCoop.ModCompat] {adapter.Type} switched to map draw fallback: {ex.GetBaseException().Message}",
                7841030 + adapter.Channel);
        }
        if (!states.TryGetValue(key, out var state))
        {
            if (body.Length == 2 && !recoveredThisSample) return null;
            states[key] = state = new();
        }
        if (recoveredThisSample)
            state.Force = true;
        bool changed = !body.AsSpan().SequenceEqual(state.Last);
        bool empty = body.Length == 2;
        if (!changed && !state.Force && (now - state.SentAt < 500 || (empty && state.EmptyRetries == 0))) return null;
        if (empty && changed) state.EmptyRetries = 2;
        else if (empty && state.EmptyRetries > 0) state.EmptyRetries--;
        var data = new MapVisualFrame(epoch, map, tick, ++sequence, adapter.Channel, adapter.Version, body).Encode();
        state.SentAt = now;
        state.Last = body;
        state.Force = false;
        return data;
    }
}

internal sealed class MapVisualReceiver
{
    private sealed class Entry(Map map, MapComponent component, MapVisualPlayback player)
    {
        internal readonly Map Map = map;
        internal readonly MapComponent Component = component;
        internal readonly MapVisualPlayback Player = player;
        internal long Sequence, LastSeen;
    }

    private readonly Dictionary<(int Map, ushort Channel), Entry> entries = new();

    internal readonly MapDrawReceiver Draws = new();

    internal bool Receive(byte[] bytes, long epoch, long now)
    {
        if (!MapVisualFrame.TryRead(bytes, epoch, out var frame)) return false;
        if (frame.Channel is MapDrawFrame.Update or MapDrawFrame.Draw or MapDrawFrame.GameUpdate)
        {
            if (frame.Version != MapDrawFrame.Version) return true;
            var target = EntityLookup.FindMap(frame.MapId);
            return target != null && !target.Disposed && Draws.Receive(target, frame, now);
        }
        var adapter = MapVisualRegistry.Find(frame.Channel, frame.Version);
        if (adapter == null) return true;
        var map = EntityLookup.FindMap(frame.MapId);
        if (map == null || map.Disposed || adapter.Resolve(map) is not { } component) return false;
        bool applied = false;
        MirrorSyncRuntime.RunVisualPlayback(() =>
            ClientAnimationDriver.RunVisualRenderNodeCompTickSafely(adapter.Type,
                () => applied = Apply(adapter, component, map, frame, now)));
        return applied;
    }

    internal bool Apply(MapVisualAdapter adapter, MapComponent component, Map map, MapVisualFrame frame, long now)
    {
        var key = (frame.MapId, frame.Channel);
        entries.TryGetValue(key, out var entry);
        if (entry != null && entry.Map == map && frame.Sequence <= entry.Sequence) return false;
        if (entry == null || entry.Map != map || !ReferenceEquals(entry.Component, component))
        {
            if (entry != null) SafeClear(entry.Player, frame.Channel);
            entries[key] = entry = new(map, component, adapter.Create(map, component));
        }
        if (frame.Sequence <= entry.Sequence || !entry.Player.Apply(frame)) return false;
        entry.Sequence = frame.Sequence;
        entry.LastSeen = now;
        return true;
    }

    internal void Expire(long now)
    {
        Draws.Expire(now);
        foreach (var (key, entry) in entries)
        {
            if (now - entry.LastSeen < 3000 && !entry.Map.Disposed) continue;
            entries.Remove(key);
            SafeClear(entry.Player, key.Channel);
        }
    }

    internal void Reset()
    {
        Draws.Reset();
        var toClear = entries.ToArray();
        entries.Clear();
        foreach (var (key, entry) in toClear) SafeClear(entry.Player, key.Channel);
    }

    internal void RemoveMap(int mapId)
    {
        Draws.RemoveMap(mapId);
        foreach (var (key, entry) in entries)
        {
            if (key.Map != mapId) continue;
            entries.Remove(key);
            SafeClear(entry.Player, key.Channel);
        }
    }

    private static void SafeClear(MapVisualPlayback player, ushort channel)
    {
        try { player.Clear(); }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(
                SyncFaultCategory.VisualFallback,
                $"MapVisualReceiver.Clear:{channel}",
                ex);
        }
    }
}
