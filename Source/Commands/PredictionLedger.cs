using System.Buffers.Binary;
using RimCoop.Net;

namespace RimCoop.Commands;

public enum PredictionPhase : byte
{
    AwaitingDecision = 1,
    AwaitingAuthority = 2,
    OutcomeUnknown = 3
}

public readonly record struct PredictionScope(long HostEpoch, Guid SnapshotId, int MapId, int MapGeneration);
public readonly record struct PredictionKey(PredictionScope Scope, PacketType Packet, long OriginalSequence) : IComparable<PredictionKey>
{
    public int CompareTo(PredictionKey other)
    {
        int epoch = Scope.HostEpoch.CompareTo(other.Scope.HostEpoch);
        if (epoch != 0) return epoch;
        int snap = Scope.SnapshotId.CompareTo(other.Scope.SnapshotId);
        if (snap != 0) return snap;
        int map = Scope.MapId.CompareTo(other.Scope.MapId);
        if (map != 0) return map;
        int generation = Scope.MapGeneration.CompareTo(other.Scope.MapGeneration);
        if (generation != 0) return generation;
        int packet = ((byte)Packet).CompareTo((byte)other.Packet);
        return packet != 0 ? packet : OriginalSequence.CompareTo(other.OriginalSequence);
    }
}

public readonly record struct PredictionCell(int X, int Z);

public enum IntentDecision : byte
{
    Rejected = 0,
    Accepted = 1,
    PartiallyAccepted = 2,
    Unknown = 3
}

public sealed record IntentResultEnvelope(
    PredictionScope Scope,
    PacketType OriginalPacket,
    long OriginalSequence,
    IntentDecision Decision,
    long AuthorityVersion,
    byte[] AcceptedCellMask,
    int NumericValue,
    string FieldName);

public sealed record PredictionView(
    PredictionKey Key,
    PredictionPhase Phase,
    string DisplayText,
    IReadOnlyList<PredictionCell> Cells,
    string TargetField,
    long AuthorityVersion,
    long ExpiresAtMs,
    int? NumericValue = null);

public sealed record PredictionBacklogStats(
    int PendingCount,
    int AwaitingDecisionCount,
    int AwaitingAuthorityCount,
    int OutcomeUnknownCount,
    long OldestPendingAgeMs,
    long MaxStateLagVersion,
    int ConfirmSampleCount,
    double? ConfirmP50Ms,
    double? ConfirmP95Ms,
    int VisibleSampleCount,
    double? VisibleP50Ms,
    double? VisibleP95Ms,
    bool IsPaused);

/// <summary>
/// Display-only prediction ledger. Preview values never enter ThingGrid, work queues, saves,
/// or authoritative simulation. Every request is bound to the confirmed host/snapshot/map generation.
/// </summary>
public sealed class PredictionLedger
{
    private sealed class Entry
    {
        public required PredictionKey Key;
        public required PredictionPhase Phase;
        public required string DisplayText;
        public required string TargetField;
        public required long CreatedAtMs;
        public required long ExpiresAtMs;
        public long? DecisionAtMs;
        public int? NumericValue;
        public IntentDecision? Decision;
        public long DecisionVersion;
        public long AuthorityVersion;
        public PredictionCell[] Cells = Array.Empty<PredictionCell>();
    }

    private const int MaxTimingSamples = 64;
    private readonly Dictionary<PredictionKey, Entry> _entries = new();
    private readonly Dictionary<PredictionScope, long> _scopeAuthorityWatermarks = new();
    private readonly Queue<double> _confirmSamplesMs = new();
    private readonly Queue<double> _visibleSamplesMs = new();
    private readonly int _capacity;
    private readonly long _timeoutMs;
    private int _version;

    public PredictionLedger(int capacity = 256, long timeoutMs = 4_000)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (timeoutMs < 250) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        _capacity = capacity;
        _timeoutMs = timeoutMs;
    }

    public static PredictionLedger Shared { get; } = new();
    public int Count { get { lock (_entries) return _entries.Count; } }
    public int Version => _version;

    public bool TryBegin(
        PredictionKey key,
        string displayText,
        IEnumerable<PredictionCell>? cells,
        string targetField,
        long nowMs,
        int? numericValue = null,
        string? supersedeTargetPrefix = null)
    {
        ValidateKey(key, displayText, targetField, nowMs);
        var copied = CopyCells(cells);
        long expiresAt = nowMs > long.MaxValue - _timeoutMs ? long.MaxValue : nowMs + _timeoutMs;
        string boundedTarget = Bound(targetField);
        lock (_entries)
        {
            // A newer user action on the same target/field (or unqueued prefix) supersedes older previews, but never replays them.
            foreach (var supersededEntry in _entries.Values.Where(e =>
                         e.Phase != PredictionPhase.OutcomeUnknown &&
                         e.Key.Scope == key.Scope &&
                         (e.TargetField == boundedTarget ||
                          (!string.IsNullOrEmpty(supersedeTargetPrefix) &&
                           (e.TargetField == supersedeTargetPrefix ||
                            e.TargetField.StartsWith(supersedeTargetPrefix + ":", StringComparison.Ordinal))))).ToArray())
            {
                supersededEntry.Phase = PredictionPhase.OutcomeUnknown;
            }
            if (_entries.Count >= _capacity)
            {
                foreach (var item in _entries.Where(kv => kv.Value.Phase == PredictionPhase.OutcomeUnknown).Take(_entries.Count - _capacity + 1).ToArray())
                    _entries.Remove(item.Key);
            }
            if (_entries.Count >= _capacity) return false;
            _scopeAuthorityWatermarks.TryGetValue(key.Scope, out long observedWatermark);
            _entries[key] = new Entry
            {
                Key = key,
                Phase = PredictionPhase.AwaitingDecision,
                DisplayText = Bound(displayText),
                TargetField = boundedTarget,
                CreatedAtMs = nowMs,
                ExpiresAtMs = expiresAt,
                NumericValue = numericValue,
                AuthorityVersion = observedWatermark,
                Cells = copied
            };
            _version++;
            return true;
        }
    }

    public void Resolve(PredictionKey key, IntentDecision decision, long authorityVersion, long nowMs, byte[]? acceptedCellMask = null)
    {
        if (nowMs < 0 || authorityVersion < 0) return;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var entry) || entry.Phase == PredictionPhase.OutcomeUnknown) return;
            if (decision == IntentDecision.Unknown)
            {
                entry.Phase = PredictionPhase.OutcomeUnknown;
            }
            else if (decision == IntentDecision.Rejected)
            {
                RecordTimingSampleLocked(_confirmSamplesMs, nowMs - entry.CreatedAtMs);
                _entries.Remove(key);
            }
            else
            {
                entry.Decision = decision;
                entry.DecisionAtMs ??= nowMs;
                entry.DecisionVersion = authorityVersion;
                entry.Phase = PredictionPhase.AwaitingAuthority;
                RecordTimingSampleLocked(_confirmSamplesMs, nowMs - entry.CreatedAtMs);
                if (decision == IntentDecision.PartiallyAccepted && acceptedCellMask is { Length: > 0 } mask &&
                    mask.Length == (entry.Cells.Length + 7) / 8)
                {
                    entry.Cells = entry.Cells.Where((_, index) => (mask[index / 8] & (1 << (index % 8))) != 0).ToArray();
                }

                _scopeAuthorityWatermarks.TryGetValue(key.Scope, out long watermark);
                long effectiveObserved = Math.Max(entry.AuthorityVersion, watermark);
                entry.AuthorityVersion = effectiveObserved;
                if (effectiveObserved > 0 && effectiveObserved >= entry.DecisionVersion)
                {
                    RecordTimingSampleLocked(_visibleSamplesMs, nowMs - entry.CreatedAtMs);
                    _entries.Remove(key);
                }
            }
            _version++;
        }
    }

    public void RecordAuthority(PredictionKey key, long authorityVersion) =>
        RecordAuthorityCore(key, authorityVersion, nowMs: null);

    public void RecordAuthority(PredictionKey key, long authorityVersion, long nowMs) =>
        RecordAuthorityCore(key, authorityVersion, nowMs >= 0 ? nowMs : null);

    private void RecordAuthorityCore(PredictionKey key, long authorityVersion, long? nowMs)
    {
        if (authorityVersion < 0) return;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            if (authorityVersion >= entry.AuthorityVersion) entry.AuthorityVersion = authorityVersion;
            if (entry.Decision is IntentDecision.Accepted or IntentDecision.PartiallyAccepted &&
                entry.AuthorityVersion >= entry.DecisionVersion)
            {
                if (nowMs.HasValue)
                    RecordTimingSampleLocked(_visibleSamplesMs, nowMs.Value - entry.CreatedAtMs);
                _entries.Remove(key);
            }
            _version++;
        }
    }

    public void RecordScopeAuthority(PredictionScope scope, long authorityVersion) =>
        RecordScopeAuthorityCore(scope, authorityVersion, nowMs: null);

    public void RecordScopeAuthority(PredictionScope scope, long authorityVersion, long nowMs) =>
        RecordScopeAuthorityCore(scope, authorityVersion, nowMs >= 0 ? nowMs : null);

    private void RecordScopeAuthorityCore(PredictionScope scope, long authorityVersion, long? nowMs)
    {
        if (authorityVersion <= 0) return;
        lock (_entries)
        {
            if (_scopeAuthorityWatermarks.TryGetValue(scope, out long prev) && authorityVersion < prev)
                authorityVersion = prev;
            else
                _scopeAuthorityWatermarks[scope] = authorityVersion;

            bool changed = false;
            foreach (var pair in _entries.Where(kv => kv.Key.Scope == scope).ToArray())
            {
                var entry = pair.Value;
                if (authorityVersion > entry.AuthorityVersion)
                {
                    entry.AuthorityVersion = authorityVersion;
                    changed = true;
                }
                if (entry.Decision is IntentDecision.Accepted or IntentDecision.PartiallyAccepted &&
                    entry.AuthorityVersion >= entry.DecisionVersion)
                {
                    if (nowMs.HasValue)
                        RecordTimingSampleLocked(_visibleSamplesMs, nowMs.Value - entry.CreatedAtMs);
                    _entries.Remove(pair.Key);
                    changed = true;
                }
            }
            if (changed) _version++;
        }
    }

    /// <summary>
    /// Computes backlog and timing statistics using the caller's monotonic clock (nowMs).
    /// Pause state is recorded explicitly so game Tick deltas are never mistaken for backlog.
    /// </summary>
    public PredictionBacklogStats GetBacklogStats(long nowMs, bool isPaused = false)
    {
        Sweep(nowMs);
        int pending = 0;
        int awaitingDecision = 0;
        int awaitingAuthority = 0;
        int outcomeUnknown = 0;
        long oldestAgeMs = 0;
        long maxLagVersion = 0;
        List<double> confirmCopy;
        List<double> visibleCopy;

        lock (_entries)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Phase == PredictionPhase.OutcomeUnknown)
                {
                    outcomeUnknown++;
                    continue;
                }

                pending++;
                if (entry.Phase == PredictionPhase.AwaitingDecision)
                    awaitingDecision++;
                else if (entry.Phase == PredictionPhase.AwaitingAuthority)
                {
                    awaitingAuthority++;
                    long lag = entry.DecisionVersion - entry.AuthorityVersion;
                    if (lag > maxLagVersion) maxLagVersion = lag;
                }

                long age = nowMs >= entry.CreatedAtMs ? nowMs - entry.CreatedAtMs : 0;
                if (age > oldestAgeMs) oldestAgeMs = age;
            }

            confirmCopy = new List<double>(_confirmSamplesMs);
            visibleCopy = new List<double>(_visibleSamplesMs);
        }

        var confirmPct = ModOperationTracer.ComputePercentiles(confirmCopy);
        var visiblePct = ModOperationTracer.ComputePercentiles(visibleCopy);
        return new PredictionBacklogStats(
            pending,
            awaitingDecision,
            awaitingAuthority,
            outcomeUnknown,
            oldestAgeMs,
            maxLagVersion,
            confirmPct.SampleCount,
            confirmPct.P50Ms,
            confirmPct.P95Ms,
            visiblePct.SampleCount,
            visiblePct.P50Ms,
            visiblePct.P95Ms,
            isPaused);
    }

    private static void RecordTimingSampleLocked(Queue<double> ring, long elapsedMs)
    {
        if (elapsedMs < 0) return;
        while (ring.Count >= MaxTimingSamples)
            ring.Dequeue();
        ring.Enqueue(elapsedMs);
    }

    public bool TryGetPredictedNumericValue(PredictionScope scope, string targetField, long nowMs, out int numericValue)
    {
        numericValue = 0;
        if (string.IsNullOrWhiteSpace(targetField)) return false;
        Sweep(nowMs);
        string boundedTarget = Bound(targetField);
        lock (_entries)
        {
            Entry? latest = null;
            foreach (var entry in _entries.Values)
            {
                if (entry.Phase == PredictionPhase.OutcomeUnknown ||
                    entry.Key.Scope != scope ||
                    entry.TargetField != boundedTarget ||
                    !entry.NumericValue.HasValue)
                    continue;
                if (latest == null || entry.Key.CompareTo(latest.Key) > 0)
                    latest = entry;
            }
            if (latest?.NumericValue is not int val) return false;
            numericValue = val;
            return true;
        }
    }

    public void RetireTargetField(PredictionScope scope, string targetField)
    {
        if (string.IsNullOrWhiteSpace(targetField)) return;
        string bounded = Bound(targetField);
        lock (_entries)
        {
            bool removed = false;
            foreach (var pair in _entries.Where(kv => kv.Key.Scope == scope && kv.Value.TargetField == bounded).ToArray())
            {
                _entries.Remove(pair.Key);
                removed = true;
            }
            if (removed) _version++;
        }
    }

    public int Sweep(long nowMs)
    {
        if (nowMs < 0) return 0;
        int count = 0;
        lock (_entries)
        {
            List<PredictionKey>? toEvict = null;
            foreach (var pair in _entries)
            {
                var entry = pair.Value;
                if (nowMs >= entry.ExpiresAtMs && entry.Phase != PredictionPhase.OutcomeUnknown)
                {
                    entry.Phase = PredictionPhase.OutcomeUnknown;
                    count++;
                }

                long tombstoneDeadline = entry.ExpiresAtMs > long.MaxValue - _timeoutMs
                    ? long.MaxValue
                    : entry.ExpiresAtMs + _timeoutMs;
                if (entry.Phase == PredictionPhase.OutcomeUnknown && nowMs >= tombstoneDeadline)
                {
                    (toEvict ??= new()).Add(pair.Key);
                }
            }
            if (toEvict != null)
            {
                for (int i = 0; i < toEvict.Count; i++)
                    _entries.Remove(toEvict[i]);
                _version++;
            }
            else if (count > 0)
            {
                _version++;
            }
        }
        return count;
    }

    public IReadOnlyList<PredictionView> ForMap(long hostEpoch, Guid snapshotId, int mapId, int mapGeneration, long nowMs)
    {
        Sweep(nowMs);
        var scope = new PredictionScope(hostEpoch, snapshotId, mapId, mapGeneration);
        lock (_entries)
        {
            return _entries.Values.Where(e =>
                e.Phase != PredictionPhase.OutcomeUnknown &&
                e.Key.Scope == scope)
                .OrderBy(e => e.Key)
                .Select(e => new PredictionView(e.Key, e.Phase, e.DisplayText,
                    (PredictionCell[])e.Cells.Clone(), e.TargetField, e.AuthorityVersion, e.ExpiresAtMs, e.NumericValue)).ToArray();
        }
    }

    public void ResetScope(long? hostEpoch = null, Guid? snapshotId = null, int? mapId = null, int? mapGeneration = null)
    {
        lock (_entries)
        {
            foreach (var pair in _entries.ToArray())
            {
                var scope = pair.Key.Scope;
                if ((hostEpoch.HasValue && scope.HostEpoch != hostEpoch) ||
                    (snapshotId.HasValue && scope.SnapshotId != snapshotId) ||
                    (mapId.HasValue && scope.MapId != mapId) ||
                    (mapGeneration.HasValue && scope.MapGeneration != mapGeneration)) continue;
                _entries.Remove(pair.Key);
            }
            foreach (var scope in _scopeAuthorityWatermarks.Keys.ToArray())
            {
                if ((hostEpoch.HasValue && scope.HostEpoch != hostEpoch) ||
                    (snapshotId.HasValue && scope.SnapshotId != snapshotId) ||
                    (mapId.HasValue && scope.MapId != mapId) ||
                    (mapGeneration.HasValue && scope.MapGeneration != mapGeneration)) continue;
                _scopeAuthorityWatermarks.Remove(scope);
            }
            _version++;
        }
    }

    public void ClearAll()
    {
        lock (_entries)
        {
            _entries.Clear();
            _scopeAuthorityWatermarks.Clear();
            _confirmSamplesMs.Clear();
            _visibleSamplesMs.Clear();
            _version++;
        }
    }

    private static PredictionCell[] CopyCells(IEnumerable<PredictionCell>? cells)
    {
        if (cells == null) return Array.Empty<PredictionCell>();
        var result = cells.Where(c => c.X >= 0 && c.Z >= 0 && c.X <= short.MaxValue && c.Z <= short.MaxValue)
            .Take(4096).ToArray();
        return result;
    }

    private static void ValidateKey(PredictionKey key, string displayText, string targetField, long nowMs)
    {
        if (key.Scope.HostEpoch <= 0) throw new ArgumentOutOfRangeException(nameof(key));
        if (key.OriginalSequence <= 0) throw new ArgumentOutOfRangeException(nameof(key));
        if (string.IsNullOrWhiteSpace(displayText)) throw new ArgumentException("Display text required", nameof(displayText));
        if (string.IsNullOrWhiteSpace(targetField)) throw new ArgumentException("Target identity required", nameof(targetField));
        if (nowMs < 0) throw new ArgumentOutOfRangeException(nameof(nowMs));
        if (key.Packet is not (PacketType.DesignatorInvoke or PacketType.ColonyStateAction or PacketType.ClientCommand))
            throw new ArgumentOutOfRangeException(nameof(key));
    }

    private static string Bound(string text) => text.Length <= 160 ? text : text[..160];
}

public static class IntentResultProtocol
{
    public const byte WireVersion = 1;
    public const int MaxAcceptedCellMaskBytes = 512;
    public const int MaxFieldNameBytes = 64;
    private static readonly HashSet<PacketType> SupportedPackets =
    [
        PacketType.DesignatorInvoke, PacketType.ColonyStateAction, PacketType.ClientCommand
    ];

    public static byte[] Encode(IntentResultEnvelope envelope)
    {
        Validate(envelope);
        using var stream = new MemoryStream(96 + envelope.AcceptedCellMask.Length);
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(WireVersion);
            writer.Write(envelope.Scope.HostEpoch);
            writer.Write(envelope.Scope.SnapshotId.ToByteArray());
            writer.Write(envelope.Scope.MapId);
            writer.Write(envelope.Scope.MapGeneration);
            writer.Write((byte)envelope.OriginalPacket);
            writer.Write(envelope.OriginalSequence);
            writer.Write((byte)envelope.Decision);
            writer.Write(envelope.AuthorityVersion);
            writer.Write((ushort)envelope.AcceptedCellMask.Length);
            writer.Write(envelope.AcceptedCellMask);
            writer.Write(envelope.NumericValue);
            var field = System.Text.Encoding.UTF8.GetBytes(envelope.FieldName);
            writer.Write((byte)field.Length);
            writer.Write(field);
        }
        return stream.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out IntentResultEnvelope envelope)
    {
        envelope = null!;
        try
        {
            if (data.Length < 61) return false;
            int offset = 0;
            byte version = data[offset++];
            if (version != WireVersion) return false;
            long epoch = ReadInt64(data, ref offset);
            var snapshot = new Guid(data.Slice(offset, 16)); offset += 16;
            int mapId = ReadInt32(data, ref offset);
            int generation = ReadInt32(data, ref offset);
            var original = (PacketType)data[offset++];
            long sequence = ReadInt64(data, ref offset);
            var decision = (IntentDecision)data[offset++];
            if (!Enum.IsDefined(decision)) return false;
            long authority = ReadInt64(data, ref offset);
            ushort maskLength = ReadUInt16(data, ref offset);
            if (maskLength > MaxAcceptedCellMaskBytes || offset + maskLength + 5 > data.Length) return false;
            var mask = data.Slice(offset, maskLength).ToArray(); offset += maskLength;
            int numeric = ReadInt32(data, ref offset);
            byte nameLength = data[offset++];
            if (nameLength <= 0 || offset + nameLength != data.Length) return false;
            string name = System.Text.Encoding.UTF8.GetString(data.Slice(offset, nameLength));
            var candidate = new IntentResultEnvelope(
                new PredictionScope(epoch, snapshot, mapId, generation), original, sequence,
                decision, authority, mask, numeric, name);
            Validate(candidate);
            envelope = candidate;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    private static void Validate(IntentResultEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Scope.HostEpoch <= 0 || envelope.Scope.SnapshotId == Guid.Empty ||
            envelope.OriginalSequence <= 0 || envelope.AuthorityVersion < 0)
            throw new ArgumentOutOfRangeException(nameof(envelope));
        if (!SupportedPackets.Contains(envelope.OriginalPacket)) throw new ArgumentOutOfRangeException(nameof(envelope));
        if (!Enum.IsDefined(envelope.Decision)) throw new ArgumentOutOfRangeException(nameof(envelope));
        if (envelope.AcceptedCellMask == null || envelope.AcceptedCellMask.Length > MaxAcceptedCellMaskBytes)
            throw new ArgumentOutOfRangeException(nameof(envelope));
        int nameLength = System.Text.Encoding.UTF8.GetByteCount(envelope.FieldName ?? string.Empty);
        if (nameLength <= 0 || nameLength > MaxFieldNameBytes) throw new ArgumentOutOfRangeException(nameof(envelope));
        if (envelope.Decision == IntentDecision.PartiallyAccepted &&
            (envelope.AcceptedCellMask.Length == 0 || envelope.AcceptedCellMask.All(b => b == 0)))
            throw new ArgumentException("Partial acceptance requires at least one accepted-cell bit", nameof(envelope));
    }

    private static int ReadInt32(ReadOnlySpan<byte> buffer, ref int offset)
    {
        if (offset + 4 > buffer.Length) throw new EndOfStreamException();
        int value = BinaryPrimitives.ReadInt32LittleEndian(buffer[offset..]); offset += 4; return value;
    }
    private static long ReadInt64(ReadOnlySpan<byte> buffer, ref int offset)
    {
        if (offset + 8 > buffer.Length) throw new EndOfStreamException();
        long value = BinaryPrimitives.ReadInt64LittleEndian(buffer[offset..]); offset += 8; return value;
    }
    private static ushort ReadUInt16(ReadOnlySpan<byte> buffer, ref int offset)
    {
        if (offset + 2 > buffer.Length) throw new EndOfStreamException();
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(buffer[offset..]); offset += 2; return value;
    }
}
