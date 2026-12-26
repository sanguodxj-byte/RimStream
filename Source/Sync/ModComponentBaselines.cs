using System.Text;

namespace RimCoop.Sync;

/// <summary>
/// State advances only when the corresponding bundle is enqueued. Automatic repair
/// reuses the normal XML scan and v8 full-record format, including for idle hosts.
/// </summary>
internal sealed class ModComponentBaselines
{
    internal const long RefreshAgeMs = 60_000;
    internal const long HeavyUnchangedPollIntervalMs = 4_500;
    internal const long MaxAdaptiveHeavyPollIntervalMs = 30_000;
    internal const long MaxAdaptiveUltraHeavyPollIntervalMs = 45_000;
    internal const int UltraHeavyXmlChars = 512 * 1024;
    internal const int MaxRefreshBytes = 64 * 1024;
    internal readonly record struct Key(byte Scope, int MapId, string Type);
    internal readonly record struct Baseline(
        string Xml,
        long FullAt,
        ulong? FastDigest = null,
        long LastCheckedAtMs = 0,
        int UnchangedHeavyChecks = 0);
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

        internal bool TryShouldSkipUnchangedFastDigest(byte scope, string type, ulong fastDigest)
        {
            if (force)
                return false;
            var key = new Key(scope, mapId, type);
            if (!owner.delivered.TryGetValue(key, out var prior) ||
                !prior.FastDigest.HasValue ||
                prior.FastDigest.Value != fastDigest)
            {
                return false;
            }
            long age = nowMs - prior.FullAt;
            if (allowRefresh && age >= RefreshAgeMs && prior.Xml.Length <= MaxRefreshBytes)
                return false;
            return true;
        }

        internal bool HasDeliveredBaseline(byte scope, string type) =>
            owner.delivered.ContainsKey(new Key(scope, mapId, type));

        internal bool TryShouldThrottleHeavyPoll(byte scope, string type, bool isPaused = false)
        {
            if (force)
                return false;
            var key = new Key(scope, mapId, type);
            if (!owner.delivered.TryGetValue(key, out var prior) ||
                prior.Xml.Length <= MaxRefreshBytes ||
                prior.LastCheckedAtMs <= 0)
            {
                return false;
            }
            if (isPaused && prior.UnchangedHeavyChecks >= 1)
                return true;

            bool ultraHeavy = prior.Xml.Length >= UltraHeavyXmlChars;
            long baseInterval = ultraHeavy ? HeavyUnchangedPollIntervalMs * 2 : HeavyUnchangedPollIntervalMs;
            int shift = Math.Clamp(prior.UnchangedHeavyChecks, 0, 3);
            long maxCap = ultraHeavy ? MaxAdaptiveUltraHeavyPollIntervalMs : MaxAdaptiveHeavyPollIntervalMs;
            long effectiveInterval = Math.Min(maxCap, baseInterval << shift);
            return nowMs >= prior.LastCheckedAtMs &&
                   nowMs - prior.LastCheckedAtMs < effectiveInterval;
        }

        internal void Add(byte scope, string type, string xml, ulong? fastDigest = null)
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
            if (!send)
            {
                if (known)
                {
                    int nextUnchanged = xml.Length > MaxRefreshBytes
                        ? Math.Min(prior.UnchangedHeavyChecks + 1, 8)
                        : 0;
                    owner.delivered[key] = prior with
                    {
                        FastDigest = fastDigest ?? prior.FastDigest,
                        LastCheckedAtMs = nowMs,
                        UnchangedHeavyChecks = nextUnchanged
                    };
                }
                return;
            }
            pending.Add((key, new Baseline(xml, full ? nowMs : prior.FullAt, fastDigest, nowMs, UnchangedHeavyChecks: 0)));
            Entries.Add(new ModComponentStateEntry(scope, type, wire));
        }

        // Called after ordinary entries and HUD updates. Never displace a real edit.
        internal void Finish()
        {
            if (oldest is not { } candidate) return;
            var entry = new ModComponentStateEntry(candidate.Key.Scope, candidate.Key.Type, candidate.Xml);
            ulong? preservedDigest = owner.delivered.TryGetValue(candidate.Key, out var prior) ? prior.FastDigest : null;
            var next = new Baseline(candidate.Xml, nowMs, preservedDigest, nowMs);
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
