using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using RimCoop.Core;
using Verse;

namespace RimCoop.Sync;

public enum ScalarFieldKind : byte
{
    Int32 = 1,
    Single = 2,
    Boolean = 3,
    EnumInt32 = 4,
    IntRange = 5,
    FloatRange = 6
}

public readonly record struct ScalarFieldValue(
    ushort FieldIndex,
    ScalarFieldKind Kind,
    int IntA,
    int IntB,
    float FloatA,
    float FloatB)
{
    public static ScalarFieldValue FromInt32(ushort index, int value) =>
        new(index, ScalarFieldKind.Int32, value, 0, 0f, 0f);

    public static ScalarFieldValue FromSingle(ushort index, float value) =>
        new(index, ScalarFieldKind.Single, 0, 0, value, 0f);

    public static ScalarFieldValue FromBoolean(ushort index, bool value) =>
        new(index, ScalarFieldKind.Boolean, value ? 1 : 0, 0, 0f, 0f);

    public static ScalarFieldValue FromEnum(ushort index, int value) =>
        new(index, ScalarFieldKind.EnumInt32, value, 0, 0f, 0f);

    public static ScalarFieldValue FromIntRange(ushort index, IntRange range) =>
        new(index, ScalarFieldKind.IntRange, range.min, range.max, 0f, 0f);

    public static ScalarFieldValue FromFloatRange(ushort index, FloatRange range) =>
        new(index, ScalarFieldKind.FloatRange, 0, 0, range.min, range.max);
}

/// <summary>
/// T7-12: Strictly Host-&gt;Client authoritative compact scalar delta packet guarded by
/// (HostEpoch, MapId, ThingId, ThingSpawnGen, ComponentKey, SchemaHash, BaseRevision, TargetRevision).
/// Never exposes any Client-&gt;Host arbitrary field writeback.
/// </summary>
public sealed record ComponentScalarDeltaMessage(
    long HostEpoch,
    int MapId,
    int ThingId,
    uint ThingSpawnGen,
    string ComponentKey,
    ulong SchemaHash,
    uint BaseRevision,
    uint TargetRevision,
    IReadOnlyList<ScalarFieldValue> Fields);

public enum ComponentScalarDeltaApplyResult : byte
{
    Applied = 0,
    DroppedStale = 1,
    RejectedEpochMismatch = 2,
    RejectedSpawnGenMismatch = 3,
    RejectedBaselineMissing = 4,
    RejectedSchemaMismatch = 5,
    RejectedComponentMissing = 6,
    RejectedUnsafeType = 7,
    RejectedInvalidValue = 8
}

/// <summary>
/// T7-12: Provably side-effect-free scalar delta sync for explicitly verified ThingComp types.
/// Types with custom PostExposeData side effects, collections, or lifecycle hooks MUST stay on full Scribe XML.
/// </summary>
public static class ComponentScalarDeltaSync
{
    public const int MaxFieldsPerDelta = 64;
    public const int MaxComponentKeyBytes = 256;

    private static readonly Dictionary<Type, CompiledScalarSchema> SafeSchemas = new();
    private static readonly object SchemaGate = new();
    private static readonly object RevisionGate = new();

    private readonly record struct EntityCompKey(int MapId, int ThingId, string ComponentKey);

    private sealed class TrackedCompRevision
    {
        public uint SpawnGen;
        public ulong SchemaHash;
        public uint Revision;
    }

    private static readonly Dictionary<EntityCompKey, TrackedCompRevision> ClientRevisions = new();
    private static readonly Dictionary<EntityCompKey, TrackedCompRevision> HostRevisions = new();

    public sealed class CompiledScalarSchema
    {
        public Type CompType { get; }
        public ulong SchemaHash { get; }
        public IReadOnlyList<(ushort Index, ScalarFieldKind Kind, FieldInfo Field)> Fields { get; }

        internal CompiledScalarSchema(
            Type compType,
            ulong schemaHash,
            IReadOnlyList<(ushort Index, ScalarFieldKind Kind, FieldInfo Field)> fields)
        {
            CompType = compType;
            SchemaHash = schemaHash;
            Fields = fields;
        }
    }

    public static CompiledScalarSchema RegisterSafeSchema(Type compType, params FieldInfo[] orderedFields)
    {
        ArgumentNullException.ThrowIfNull(compType);
        ArgumentNullException.ThrowIfNull(orderedFields);
        if (!typeof(ThingComp).IsAssignableFrom(compType))
            throw new ArgumentException($"Type {compType.FullName} is not a ThingComp.", nameof(compType));
        if (orderedFields.Length == 0 || orderedFields.Length > MaxFieldsPerDelta)
            throw new ArgumentOutOfRangeException(nameof(orderedFields));

        var compiled = new List<(ushort, ScalarFieldKind, FieldInfo)>(orderedFields.Length);
        var seenFields = new HashSet<FieldInfo>();
        var sigBuilder = new StringBuilder(128);
        sigBuilder.Append(compType.FullName ?? compType.Name).Append(';');

        for (int i = 0; i < orderedFields.Length; i++)
        {
            var f = orderedFields[i];
            if (f == null || f.IsStatic || f.IsInitOnly || f.DeclaringType == null || !f.DeclaringType.IsAssignableFrom(compType))
                throw new ArgumentException($"Invalid instance mutable field at index {i} for {compType.FullName}.", nameof(orderedFields));
            if (!seenFields.Add(f))
                throw new ArgumentException($"Duplicate field {f.Name} at index {i} for {compType.FullName}.", nameof(orderedFields));

            ScalarFieldKind kind = ClassifyFieldType(f.FieldType)
                ?? throw new ArgumentException($"Unsupported non-scalar field {f.Name} ({f.FieldType.FullName}).", nameof(orderedFields));

            compiled.Add(((ushort)i, kind, f));
            sigBuilder.Append(i).Append(':').Append((byte)kind).Append(':').Append(f.Name).Append(':').Append(f.FieldType.FullName).Append(';');
        }

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sigBuilder.ToString()));
        ulong schemaHash = BinaryPrimitives.ReadUInt64LittleEndian(hashBytes);
        var schema = new CompiledScalarSchema(compType, schemaHash, compiled);
        lock (SchemaGate)
        {
            SafeSchemas[compType] = schema;
        }
        return schema;
    }

    public static bool TryGetSafeSchema(Type compType, out CompiledScalarSchema? schema)
    {
        lock (SchemaGate)
        {
            return SafeSchemas.TryGetValue(compType, out schema);
        }
    }

    public static ScalarFieldKind? ClassifyFieldType(Type fieldType)
    {
        if (fieldType == typeof(int)) return ScalarFieldKind.Int32;
        if (fieldType == typeof(float)) return ScalarFieldKind.Single;
        if (fieldType == typeof(bool)) return ScalarFieldKind.Boolean;
        if (fieldType.IsEnum && Enum.GetUnderlyingType(fieldType) == typeof(int)) return ScalarFieldKind.EnumInt32;
        if (fieldType == typeof(IntRange)) return ScalarFieldKind.IntRange;
        if (fieldType == typeof(FloatRange)) return ScalarFieldKind.FloatRange;
        return null;
    }

    public static void ResetTrackingForTest()
    {
        lock (RevisionGate)
        {
            ClientRevisions.Clear();
            HostRevisions.Clear();
        }
        lock (SchemaGate)
        {
            SafeSchemas.Clear();
        }
    }

    public static void SeedClientBaseline(int mapId, int thingId, uint spawnGen, string compKey, ulong schemaHash, uint revision)
    {
        var key = new EntityCompKey(mapId, thingId, compKey);
        lock (RevisionGate)
        {
            ClientRevisions[key] = new TrackedCompRevision { SpawnGen = spawnGen, SchemaHash = schemaHash, Revision = revision };
        }
    }

    public static void NotifyEntityDespawned(int mapId, int thingId)
    {
        lock (RevisionGate)
        {
            PruneByEntity(ClientRevisions, mapId, thingId);
            PruneByEntity(HostRevisions, mapId, thingId);
        }
    }

    public static void NotifyMapRemoved(int mapId)
    {
        lock (RevisionGate)
        {
            PruneByMap(ClientRevisions, mapId);
            PruneByMap(HostRevisions, mapId);
        }
    }

    private static void PruneByMap(Dictionary<EntityCompKey, TrackedCompRevision> dict, int mapId)
    {
        if (dict.Count == 0) return;
        List<EntityCompKey>? remove = null;
        foreach (var k in dict.Keys)
        {
            if (k.MapId == mapId)
                (remove ??= new List<EntityCompKey>(8)).Add(k);
        }
        if (remove == null) return;
        for (int i = 0; i < remove.Count; i++) dict.Remove(remove[i]);
    }

    private static void PruneByEntity(Dictionary<EntityCompKey, TrackedCompRevision> dict, int mapId, int thingId)
    {
        if (dict.Count == 0) return;
        List<EntityCompKey>? remove = null;
        foreach (var k in dict.Keys)
        {
            if (k.MapId == mapId && k.ThingId == thingId)
                (remove ??= new List<EntityCompKey>(4)).Add(k);
        }
        if (remove == null) return;
        for (int i = 0; i < remove.Count; i++) dict.Remove(remove[i]);
    }

    public static ScalarFieldValue[] CaptureSnapshot(ThingComp comp, CompiledScalarSchema schema)
    {
        var fields = schema.Fields;
        var snap = new ScalarFieldValue[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            var (idx, kind, fi) = fields[i];
            snap[i] = ReadScalar(idx, kind, fi, comp);
        }
        return snap;
    }

    public static bool TryBuildDelta(
        long hostEpoch,
        int mapId,
        ThingWithComps parent,
        uint spawnGen,
        ThingComp comp,
        IReadOnlyList<ScalarFieldValue> previousValues,
        out ComponentScalarDeltaMessage? delta,
        out ScalarFieldValue[] nextValues)
    {
        delta = null;
        nextValues = Array.Empty<ScalarFieldValue>();
        if (hostEpoch <= 0 || parent == null || comp == null) return false;
        if (!TryGetSafeSchema(comp.GetType(), out var schema) || schema == null) return false;
        if (!ComponentIdentity.TryGetUniqueKey(parent.AllComps, comp, out string compKey)) return false;

        var fields = schema.Fields;
        nextValues = new ScalarFieldValue[fields.Count];
        List<ScalarFieldValue>? changed = null;

        for (int i = 0; i < fields.Count; i++)
        {
            var (idx, kind, fi) = fields[i];
            var cur = ReadScalar(idx, kind, fi, comp);
            nextValues[i] = cur;
            if (i >= previousValues.Count || !cur.Equals(previousValues[i]))
            {
                if (!IsFiniteScalar(cur)) return false;
                (changed ??= new List<ScalarFieldValue>(4)).Add(cur);
            }
        }

        if (changed == null || changed.Count == 0) return false;

        uint baseRev;
        uint targetRev;
        var key = new EntityCompKey(mapId, parent.thingIDNumber, compKey);
        lock (RevisionGate)
        {
            if (!HostRevisions.TryGetValue(key, out var tracked) || tracked.SpawnGen != spawnGen || tracked.SchemaHash != schema.SchemaHash)
            {
                tracked = new TrackedCompRevision { SpawnGen = spawnGen, SchemaHash = schema.SchemaHash, Revision = 0 };
                HostRevisions[key] = tracked;
            }
            if (tracked.Revision == uint.MaxValue) return false;

            baseRev = tracked.Revision;
            targetRev = baseRev + 1;
            tracked.Revision = targetRev;
        }

        delta = new ComponentScalarDeltaMessage(
            hostEpoch,
            mapId,
            parent.thingIDNumber,
            spawnGen,
            compKey,
            schema.SchemaHash,
            baseRev,
            targetRev,
            changed);
        return true;
    }

    public static ComponentScalarDeltaApplyResult ApplyOnClient(
        long expectedEpoch,
        Map? map,
        ComponentScalarDeltaMessage msg,
        uint localSpawnGen,
        Action<int, int>? requestFullThingRefresh = null)
    {
        if (msg.HostEpoch != expectedEpoch || msg.HostEpoch <= 0)
            return ComponentScalarDeltaApplyResult.RejectedEpochMismatch;
        if (map == null || map.uniqueID != msg.MapId)
            return ComponentScalarDeltaApplyResult.RejectedComponentMissing;

        var thing = EntityLookup.FindThingOnMap(map, msg.ThingId) as ThingWithComps;
        if (thing == null)
            return ComponentScalarDeltaApplyResult.RejectedComponentMissing;

        if (msg.ThingSpawnGen != localSpawnGen)
        {
            requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
            return ComponentScalarDeltaApplyResult.RejectedSpawnGenMismatch;
        }

        var comp = ComponentIdentity.Resolve(thing, msg.ComponentKey);
        if (comp == null)
        {
            requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
            return ComponentScalarDeltaApplyResult.RejectedComponentMissing;
        }

        if (!TryGetSafeSchema(comp.GetType(), out var schema) || schema == null)
        {
            requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
            return ComponentScalarDeltaApplyResult.RejectedUnsafeType;
        }

        if (schema.SchemaHash != msg.SchemaHash)
        {
            requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
            return ComponentScalarDeltaApplyResult.RejectedSchemaMismatch;
        }

        if (msg.Fields == null || msg.Fields.Count == 0 || msg.Fields.Count > MaxFieldsPerDelta)
        {
            requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
            return ComponentScalarDeltaApplyResult.RejectedSchemaMismatch;
        }

        var key = new EntityCompKey(msg.MapId, msg.ThingId, msg.ComponentKey);
        uint trackedRev;
        lock (RevisionGate)
        {
            if (!ClientRevisions.TryGetValue(key, out var tracked) || tracked.SpawnGen != localSpawnGen)
            {
                requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
                return ComponentScalarDeltaApplyResult.RejectedBaselineMissing;
            }

            if (msg.TargetRevision <= tracked.Revision)
                return ComponentScalarDeltaApplyResult.DroppedStale;

            if (tracked.SchemaHash != msg.SchemaHash)
            {
                requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
                return ComponentScalarDeltaApplyResult.RejectedSchemaMismatch;
            }

            if (msg.BaseRevision != tracked.Revision || msg.TargetRevision <= msg.BaseRevision)
            {
                requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
                return ComponentScalarDeltaApplyResult.RejectedBaselineMissing;
            }
            trackedRev = tracked.Revision;
        }

        var fields = schema.Fields;
        ulong seenFieldMask = 0;
        for (int i = 0; i < msg.Fields.Count; i++)
        {
            var entry = msg.Fields[i];
            if (entry.FieldIndex >= fields.Count || fields[entry.FieldIndex].Kind != entry.Kind)
            {
                requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
                return ComponentScalarDeltaApplyResult.RejectedSchemaMismatch;
            }
            ulong bit = 1UL << entry.FieldIndex;
            if ((seenFieldMask & bit) != 0)
            {
                requestFullThingRefresh?.Invoke(msg.MapId, msg.ThingId);
                return ComponentScalarDeltaApplyResult.RejectedSchemaMismatch;
            }
            seenFieldMask |= bit;
            if (!IsFiniteScalar(entry))
            {
                return ComponentScalarDeltaApplyResult.RejectedInvalidValue;
            }
        }

        for (int i = 0; i < msg.Fields.Count; i++)
        {
            var entry = msg.Fields[i];
            WriteScalar(fields[entry.FieldIndex].Field, comp, entry);
        }

        lock (RevisionGate)
        {
            if (ClientRevisions.TryGetValue(key, out var tracked) &&
                tracked.SpawnGen == localSpawnGen &&
                tracked.SchemaHash == msg.SchemaHash &&
                tracked.Revision == trackedRev)
            {
                tracked.Revision = msg.TargetRevision;
            }
        }
        return ComponentScalarDeltaApplyResult.Applied;
    }

    internal static bool IsFiniteScalar(ScalarFieldValue entry) => entry.Kind switch
    {
        ScalarFieldKind.Single => float.IsFinite(entry.FloatA),
        ScalarFieldKind.FloatRange => float.IsFinite(entry.FloatA) && float.IsFinite(entry.FloatB),
        _ => true
    };

    private static ScalarFieldValue ReadScalar(ushort index, ScalarFieldKind kind, FieldInfo fi, ThingComp comp)
    {
        return kind switch
        {
            ScalarFieldKind.Int32 => ScalarFieldValue.FromInt32(index, (int)fi.GetValue(comp)!),
            ScalarFieldKind.Single => ScalarFieldValue.FromSingle(index, (float)fi.GetValue(comp)!),
            ScalarFieldKind.Boolean => ScalarFieldValue.FromBoolean(index, (bool)fi.GetValue(comp)!),
            ScalarFieldKind.EnumInt32 => ScalarFieldValue.FromEnum(index, Convert.ToInt32(fi.GetValue(comp))),
            ScalarFieldKind.IntRange => ScalarFieldValue.FromIntRange(index, (IntRange)fi.GetValue(comp)!),
            ScalarFieldKind.FloatRange => ScalarFieldValue.FromFloatRange(index, (FloatRange)fi.GetValue(comp)!),
            _ => throw new NotSupportedException($"Unsupported scalar kind {kind}.")
        };
    }

    private static void WriteScalar(FieldInfo fi, ThingComp comp, ScalarFieldValue entry)
    {
        switch (entry.Kind)
        {
            case ScalarFieldKind.Int32:
                fi.SetValue(comp, entry.IntA);
                break;
            case ScalarFieldKind.Single:
                fi.SetValue(comp, entry.FloatA);
                break;
            case ScalarFieldKind.Boolean:
                fi.SetValue(comp, entry.IntA != 0);
                break;
            case ScalarFieldKind.EnumInt32:
                fi.SetValue(comp, Enum.ToObject(fi.FieldType, entry.IntA));
                break;
            case ScalarFieldKind.IntRange:
                fi.SetValue(comp, new IntRange(entry.IntA, entry.IntB));
                break;
            case ScalarFieldKind.FloatRange:
                fi.SetValue(comp, new FloatRange(entry.FloatA, entry.FloatB));
                break;
            default:
                throw new NotSupportedException($"Unsupported scalar kind {entry.Kind}.");
        }
    }
}
