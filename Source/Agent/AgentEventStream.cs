using System.Text.Json.Nodes;

namespace RimCoop.Agent;

public readonly record struct AgentEventEntry(
    long Sequence,
    long UtcUnixMs,
    int GameTick,
    string Type,
    string Summary,
    JsonObject? Data);

/// <summary>
/// Thread-safe bounded incremental event log for companion and automated-playtest observation loops.
/// </summary>
public sealed class AgentEventStream
{
    public const int DefaultCapacity = 512;

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly List<AgentEventEntry> _entries;
    private long _nextSeq;

    public AgentEventStream(int capacity = DefaultCapacity)
    {
        _capacity = Math.Clamp(capacity, 32, 4096);
        _entries = new List<AgentEventEntry>(_capacity);
    }

    public long LatestSequence
    {
        get { lock (_gate) return _nextSeq; }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public long Publish(string type, string summary, int gameTick = 0, JsonObject? data = null)
    {
        long seq;
        lock (_gate)
        {
            seq = ++_nextSeq;
            var entry = new AgentEventEntry(
                Sequence: seq,
                UtcUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                GameTick: gameTick,
                Type: string.IsNullOrWhiteSpace(type) ? "event" : type.Trim(),
                Summary: summary ?? string.Empty,
                Data: data);

            if (_entries.Count >= _capacity)
                _entries.RemoveAt(0);
            _entries.Add(entry);
        }
        return seq;
    }

    public JsonObject Poll(long sinceSeq = 0, int limit = 50, string? typeFilter = null)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        HashSet<string>? allowedTypes = null;
        if (!string.IsNullOrWhiteSpace(typeFilter))
        {
            allowedTypes = new HashSet<string>(
                typeFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        List<AgentEventEntry> matched = new(Math.Min(clampedLimit, 64));
        long latest;
        long oldestAvailable;

        lock (_gate)
        {
            latest = _nextSeq;
            oldestAvailable = _entries.Count > 0 ? _entries[0].Sequence : latest;
            for (int i = 0; i < _entries.Count && matched.Count < clampedLimit; i++)
            {
                var e = _entries[i];
                if (e.Sequence <= sinceSeq) continue;
                if (allowedTypes != null && !allowedTypes.Contains(e.Type)) continue;
                matched.Add(e);
            }
        }

        var arr = new JsonArray();
        for (int i = 0; i < matched.Count; i++)
        {
            var e = matched[i];
            var obj = new JsonObject
            {
                ["seq"] = e.Sequence,
                ["utcUnixMs"] = e.UtcUnixMs,
                ["gameTick"] = e.GameTick,
                ["type"] = e.Type,
                ["summary"] = e.Summary
            };
            if (e.Data != null)
                obj["data"] = e.Data.DeepClone();
            arr.Add(obj);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["latestSeq"] = latest,
            ["oldestAvailableSeq"] = oldestAvailable,
            ["returned"] = matched.Count,
            ["events"] = arr
        };
    }
}
