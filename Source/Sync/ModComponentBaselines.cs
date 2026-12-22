using System.Text;

namespace RimCoop.Sync;

/// <summary>
/// State advances only when the corresponding bundle is enqueued. Automatic repair
/// reuses the normal XML scan and v8 full-record format, including for idle hosts.
/// </summary>
internal sealed class ModComponentBaselines
{
    internal const long RefreshAgeMs = 60_000;
    internal const int MaxRefreshBytes = 64 * 1024;
    internal readonly record struct Key(byte Scope, int MapId, string Type);
    internal readonly record struct Baseline(string Xml, long FullAt);
    private readonly Dictionary<Key, Baseline> delivered = new();
    private readonly Dictionary<int, long> lastRefresh = new();

    internal void Clear()
    {
        delivered.Clear();
        lastRefresh.Clear();
    }

    internal void RemoveMap(int mapId)
    {
        lastRefresh.Remove(mapId);
        List<Key>? toRemove = null;
        foreach (var k in delivered.Keys)
        {
            if (k.MapId == mapId)
                (toRemove ??= new List<Key>()).Add(k);
        }
        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                delivered.Remove(toRemove[i]);
        }
    }

    internal sealed class Batch(ModComponentBaselines owner, int mapId, long nowMs, bool force)
    {
        private readonly bool allowRefresh = !force &&
            (!owner.lastRefresh.TryGetValue(mapId, out var last) || nowMs - last >= HostSyncPublisher.ModComponentsPulseMs);
        private readonly List<(Key Key, Baseline Next)> pending = new();
        private (Key Key, string Xml, long Age, int Index)? oldest;
        private bool refreshed;
        internal readonly List<ModComponentStateEntry> Entries = new(8);
        internal string? Huds;

        internal void Add(byte scope, string type, string xml)
        {
            var key = new Key(scope, mapId, type);
            bool known = owner.delivered.TryGetValue(key, out var prior);
            bool send = HostSyncPublisher.TryEncodeModComponentDelta(prior.Xml, xml, force, out var wire);
            bool full = send && !wire.StartsWith(HostSyncPublisher.ModComponentDiffPrefix, StringComparison.Ordinal);
            long age = nowMs - prior.FullAt;
            if (allowRefresh && known && !full && age >= RefreshAgeMs &&
                (!oldest.HasValue || age > oldest.Value.Age) &&
                xml.Length <= MaxRefreshBytes && Encoding.UTF8.GetByteCount(xml) <= MaxRefreshBytes)
            {
                oldest = (key, xml, age, send ? Entries.Count : -1);
            }
            if (!send) return;
            pending.Add((key, new Baseline(xml, full ? nowMs : prior.FullAt)));
            Entries.Add(new ModComponentStateEntry(scope, type, wire));
        }

        // Called after ordinary entries and HUD updates. Never displace a real edit.
        internal void Finish()
        {
            if (oldest is not { } candidate) return;
            var entry = new ModComponentStateEntry(candidate.Key.Scope, candidate.Key.Type, candidate.Xml);
            var next = new Baseline(candidate.Xml, nowMs);
            if (candidate.Index >= 0)
            {
                Entries[candidate.Index] = entry;
                pending[candidate.Index] = (candidate.Key, next);
            }
            else if (Entries.Count < SyncWireCodec.MaxModComponentsPerBundle)
            {
                Entries.Add(entry);
                pending.Add((candidate.Key, next));
            }
            else return;
            refreshed = true;
        }

        internal void Commit()
        {
            foreach (var change in pending)
                owner.delivered[change.Key] = change.Next;
            if (refreshed) owner.lastRefresh[mapId] = nowMs;
        }
    }
}
