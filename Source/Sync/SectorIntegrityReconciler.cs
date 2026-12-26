using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Xml;
using RimCoop.Core;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Sync;

[Flags]
public enum IntegrityMismatchFlags : byte
{
    None = 0,
    MissingOnClient = 1 << 0,
    ExtraGhostOnClient = 1 << 1,
    DefMismatch = 1 << 2,
    PawnHoldingDrift = 1 << 3,
    PawnHealthDrift = 1 << 4,
    ComponentValueDrift = 1 << 5,
    ReferenceDrift = 1 << 6
}

public enum StateIntegrityWireKind : byte
{
    ProbeRequest = 1,
    DigestReport = 2,
    RepairBatch = 3,
    DigestReportChunk = 4,
    SubstateDigestReport = 5,
    CompFieldForensicsRequest = 6,
    CompFieldForensicsReport = 7
}

public enum FieldDriftCause : byte
{
    PendingConfirmation = 0,
    MissingComponent = 1,
    AmbiguousDuplicateIdentity = 2,
    OmittedDefault = 3,
    UnreadyReference = 4,
    PostLoadOverwrite = 5
}

public sealed record CompFieldForensicsRequest(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int ThingId,
    long RequiredStateSeq,
    bool NonCoreOnly);

public readonly record struct CompFieldSnapshotEntry(
    string CompKey,
    string CompTypeName,
    bool IsDuplicateIdentity,
    string FieldName,
    string NormalizedValue,
    bool IsDefaultOrNull,
    bool IsUnreadyRef);

public sealed record CompFieldForensicsReport(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int ThingId,
    long AppliedStateSeq,
    IReadOnlyList<CompFieldSnapshotEntry> Entries,
    bool Truncated);

public sealed record FieldDiffForensicsResult(
    FieldDriftCause Cause,
    string CompKey,
    string FieldPath,
    string HostValue,
    string ClientValue,
    bool IsComparable,
    string Note = "");

public enum DigestReportEvaluationStatus : byte
{
    ValidMatch = 0,
    ValidWithDiffs = 1,
    InvalidReport = 2,
    IncomparableContext = 3
}

public sealed record DigestReportEvaluationResult(
    DigestReportEvaluationStatus Status,
    List<EntityIntegrityDiff> Diffs,
    string Reason = "");

public sealed record SectorDigestReportChunk(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long AppliedStateSeq,
    bool IsReverify,
    long ReportRoundId,
    int PageIndex,
    int PageCount,
    IReadOnlyList<EntityIntegrityDigest> Entities,
    IReadOnlySet<int>? SuppressedLocalThingIds = null);

public readonly record struct EntityIntegrityDigest(
    int ThingId,
    string DefName,
    bool IsPawn,
    ulong HoldingHash,
    ulong HealthHash,
    ulong CompValueHash,
    ulong ReferenceHash);

public sealed record SectorProbeRequest(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long RequiredStateSeq,
    bool IsReverify);

public sealed record SectorDigestReport(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long AppliedStateSeq,
    bool IsReverify,
    IReadOnlyList<EntityIntegrityDigest> Entities,
    IReadOnlySet<int>? SuppressedLocalThingIds = null);

public sealed record MapSubstateIntegrityReport(
    long HostEpoch,
    long WorldRevision,
    int MapId,
    int SectorIndex,
    long AppliedStateSeq,
    bool HasTerrain,
    ulong TerrainHash,
    uint[]? TerrainMicroTiles,
    bool HasRoof,
    ulong RoofHash,
    uint[]? RoofMicroTiles,
    bool HasZones,
    ulong ZonesHash,
    bool HasAreas,
    ulong AreasHash,
    bool HasGameConditions,
    ulong GameConditionsHash);

public readonly record struct EntityIntegrityDiff(
    int ThingId,
    string HostDefName,
    IntegrityMismatchFlags Flags,
    Thing? HostThing,
    ulong HostCompValueHash = 0,
    ulong ClientCompValueHash = 0);

/// <summary>
/// T2-01: Sector-partitioned proactive Host/Client state integrity reconciler.
/// Compares stable Pawn holdings (inventory/equipment/apparel/carry), Pawn health (Dead/Downed/Hediffs),
/// Building/ThingWithComps stable component values (keyed via ComponentIdentity), and cross-references,
/// while strictly excluding pure animations, camera, local UI fields, inspect-suppressed edits, and in-flight unapplied sequences.
/// </summary>
public sealed class SectorIntegrityReconciler
{
    public const int GridDim = 4;
    public const int SectorCount = GridDim * GridDim; // 16 spatial sectors (0..15); -1 means full map
    public const int AllSectorsIndex = -1;
    public const int MaxEntitiesPerDigestPage = 4_096;
    public const int MaxDigestPageWireBytes = 256 * 1024;
    public const int MaxDigestChunkReassemblyBytes = 32 * 1024 * 1024;
    public const int MaxDigestChunkPages = 256;
    public const long DigestChunkTimeoutMs = 10_000;
    public const long DefaultSectorProbeIntervalMs = 250;
    public const long SteadyCleanSectorProbeIntervalMs = 750;
    public const long MutationFastProbeWindowMs = 4_000;
    public const long MaxDeferredProbeWaitMs = 1_500;
    private const ulong FnvOffset = SyncHash.OffsetBasis;
    private const ulong FnvPrime = SyncHash.Prime;

    private static readonly Dictionary<Type, FieldInfo[]> CompDigestFieldsCache = new();
    private static readonly Dictionary<Type, bool> CompDigestUsedFallbackCache = new();
    private static readonly Dictionary<Type, (FieldInfo[] Fields, bool IsProvablyCovered)> CompDirtyScanFieldsCache = new();
    private static readonly Dictionary<Type, Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>?> CompScribeBindingsCache = new();
    private static readonly object FieldCacheGate = new();
    private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
    private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];
    private static long _unpersistedRuntimeFieldsExcluded;
    private static long _tickAccumulatorFieldsExcluded;

    static SectorIntegrityReconciler()
    {
        var opFields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < opFields.Length; i++)
        {
            if (opFields[i].GetValue(null) is not OpCode op)
                continue;
            ushort val = (ushort)op.Value;
            if (val < 0x100)
                SingleByteOpCodes[val] = op;
            else if ((val & 0xFF00) == 0xFE00)
                MultiByteOpCodes[val & 0xFF] = op;
        }
    }

    public static long UnpersistedRuntimeFieldsExcluded => Interlocked.Read(ref _unpersistedRuntimeFieldsExcluded);
    public static long TickAccumulatorFieldsExcluded => Interlocked.Read(ref _tickAccumulatorFieldsExcluded);
    internal static FieldInfo[] GetPersistedDigestFields(Type compType) => GetDigestFields(compType);

    internal static Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>? GetCachedCompScribeFieldBindings(Type compType)
    {
        lock (FieldCacheGate)
        {
            if (CompScribeBindingsCache.TryGetValue(compType, out var cached))
                return cached;
            var computed = TryCollectCompScribeFieldBindings(compType, out var bindings) ? bindings : null;
            CompScribeBindingsCache[compType] = computed;
            return computed;
        }
    }

    internal static FieldInfo[] GetDirtyScanDigestFields(Type compType, out bool isProvablyCovered)
    {
        lock (FieldCacheGate)
        {
            if (CompDirtyScanFieldsCache.TryGetValue(compType, out var cached))
            {
                isProvablyCovered = cached.IsProvablyCovered;
                return cached.Fields;
            }

            if (!OverridesPostExposeData(compType))
            {
                var empty = Array.Empty<FieldInfo>();
                CompDirtyScanFieldsCache[compType] = (empty, true);
                isProvablyCovered = true;
                return empty;
            }

            bool hasExactScribeSet = TryCollectPostExposeDataFields(compType, out var scribeFieldTokens);
            if (!hasExactScribeSet)
            {
                var empty = Array.Empty<FieldInfo>();
                CompDirtyScanFieldsCache[compType] = (empty, false);
                isProvablyCovered = false;
                return empty;
            }

            var list = new List<FieldInfo>();
            bool allTypesCovered = true;
            for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.IsStatic || f.Name is "parent" or "props")
                        continue;
                    if (f.IsInitOnly && (f.FieldType.IsValueType || f.FieldType == typeof(string)))
                        continue;
                    if (!scribeFieldTokens.Contains((f.Module, f.MetadataToken)))
                        continue;
                    if (!IsProvablyFastDigestableType(f.FieldType))
                    {
                        allTypesCovered = false;
                        break;
                    }
                    list.Add(f);
                }
                if (!allTypesCovered)
                    break;
            }

            if (!allTypesCovered)
            {
                var empty = Array.Empty<FieldInfo>();
                CompDirtyScanFieldsCache[compType] = (empty, false);
                isProvablyCovered = false;
                return empty;
            }

            list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            var arr = list.ToArray();
            CompDirtyScanFieldsCache[compType] = (arr, true);
            isProvablyCovered = true;
            return arr;
        }
    }

    private static bool IsProvablyFastDigestableType(Type fieldType) =>
        CompSchemaRegistry.IsProvablyFastDigestableType(fieldType);

    /// <summary>
    /// T6-05b..d: Computes an exact, zero-false-negative fast field digest for a mod ThingWithComps
    /// when every ThingComp on the entity has a provably covered PostExposeData field set and the Thing
    /// class itself is a standard core class. Returns false whenever any comp or field is opaque/dynamic
    /// so ScanModThingsForDirtyState falls back safely to budgeted XML serialization.
    /// </summary>
    internal static bool TryComputeFastDirtyScanDigest(Thing? thing, out ulong digest)
    {
        digest = FnvOffset;
        if (thing is not ThingWithComps twc || thing is Pawn)
            return false;
        if (ThingScribeSerializer.IsNonCoreModType(twc.GetType()))
            return false;
        if (twc is IThingHolder)
        {
            if (twc.GetType() != typeof(Corpse) || twc is not Corpse corpse)
                return false;
            if (!TryMixCorpseDirtyScanState(corpse, ref digest))
                return false;
        }

        Mix(ref digest, (ulong)twc.stackCount);
        Mix(ref digest, (ulong)twc.HitPoints);
        Mix(ref digest, (ulong)(uint)twc.Position.x);
        Mix(ref digest, (ulong)(uint)twc.Position.y);
        Mix(ref digest, (ulong)(uint)twc.Position.z);
        Mix(ref digest, twc.Rotation.AsByte);

        var comps = twc.AllComps;
        if (comps == null || comps.Count == 0)
            return true;

        for (int c = 0; c < comps.Count; c++)
        {
            var comp = comps[c];
            if (comp == null) continue;
            if (!TryComputeFastSingleCompDigest(comp, out ulong compDigest))
                return false;
            Mix(ref digest, compDigest);
        }
        return true;
    }

    private static readonly FieldInfo? CorpseOperationsBillStackField =
        typeof(Corpse).GetField("operationsBillStack", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool TryMixCorpseDirtyScanState(Corpse corpse, ref ulong digest)
    {
        if (CorpseOperationsBillStackField?.GetValue(corpse) is BillStack { Count: > 0 })
            return false;

        Mix(ref digest, (ulong)(uint)corpse.timeOfDeath);
        Mix(ref digest, corpse.everBuriedInSarcophagus ? 2UL : 1UL);

        ThingOwner? held;
        try { held = corpse.GetDirectlyHeldThings(); }
        catch { return false; }

        Pawn? inner = held is { Count: > 0 } ? held[0] as Pawn : null;
        if (inner == null)
        {
            Mix(ref digest, 0xDEADBEEF00000000UL);
            return true;
        }

        Mix(ref digest, (ulong)(uint)inner.thingIDNumber);
        Mix(ref digest, (ulong)(uint)(inner.apparel?.WornApparelCount ?? 0));
        Mix(ref digest, (ulong)(uint)(inner.equipment?.AllEquipmentListForReading?.Count ?? 0));
        Mix(ref digest, (ulong)(uint)(inner.inventory?.innerContainer?.Count ?? 0));
        Mix(ref digest, (ulong)(uint)(inner.health?.hediffSet?.hediffs?.Count ?? 0));
        return true;
    }

    internal static bool TryComputeFastSingleCompDigest(ThingComp? comp, out ulong digest)
    {
        digest = FnvOffset;
        if (comp == null)
            return false;
        Type ct = comp.GetType();
        if (ct == typeof(CompRottable) && comp is CompRottable rottable)
        {
            if (rottable.parent == null || rottable.props == null)
                return false;
            MixString(ref digest, ct.FullName ?? ct.Name);
            Mix(ref digest, (ulong)rottable.Stage);
            Mix(ref digest, rottable.disabled ? 2UL : 1UL);
            Mix(ref digest, (uint)(int)(rottable.RotProgress / 15000f));
            return true;
        }
        var fields = GetDirtyScanDigestFields(ct, out bool covered);
        if (!covered)
            return false;
        MixString(ref digest, ct.FullName ?? ct.Name);
        for (int f = 0; f < fields.Length; f++)
        {
            var fi = fields[f];
            object? val;
            try { val = fi.GetValue(comp); }
            catch { return false; }
            if (!TryMixExactFieldValueForDirtyScan(fi.Name, val, ref digest))
                return false;
        }
        return true;
    }

    private readonly record struct FastScalarExposableBinding(
        FieldInfo Field,
        bool HasDefault,
        object? DefaultValue);

    private static readonly Dictionary<string, FastScalarExposableBinding> EmptyFastScalarBindings =
        new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<Type, Dictionary<string, FastScalarExposableBinding>> FastScalarExposableBindingsCache = new();
    private static readonly ConcurrentDictionary<Type, (FieldInfo[] Fields, bool IsCovered)> ModComponentFastDigestFieldsCache = new();
    private static readonly ConcurrentDictionary<Type, bool> ModComponentLocalUiTagsCache = new();

    internal static bool MayComponentExposeLocalUiXmlTags(Type? compType)
    {
        if (compType == null || compType.IsValueType)
            return true;
        return ModComponentLocalUiTagsCache.GetOrAdd(compType, ComputeMayComponentExposeLocalUiXmlTags);
    }

    private static bool ComputeMayComponentExposeLocalUiXmlTags(Type rootType)
    {
        for (Type? cur = rootType;
             cur != null &&
             cur != typeof(GameComponent) &&
             cur != typeof(WorldComponent) &&
             cur != typeof(MapComponent) &&
             cur != typeof(object);
             cur = cur.BaseType)
        {
            var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                string fn = fields[i].Name;
                if (LocalUiScribeFilter.IsLocalUiFieldName(fn))
                    return true;
                if (fn.Length > 1 && fn[0] == '_' && LocalUiScribeFilter.IsLocalUiFieldName(fn.AsSpan(1)))
                    return true;
                if (fn.Length > 2 && fn[0] == '<')
                {
                    int close = fn.IndexOf('>');
                    if (close > 1 && LocalUiScribeFilter.IsLocalUiFieldName(fn.AsSpan(1, close - 1)))
                        return true;
                }
            }
        }

        var visited = new HashSet<MethodBase>();
        for (Type? cur = rootType;
             cur != null &&
             cur != typeof(GameComponent) &&
             cur != typeof(WorldComponent) &&
             cur != typeof(MapComponent) &&
             cur != typeof(object);
             cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "ExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;
            if (ScanMethodForLocalUiXmlTags(rootType, method, visited, depth: 0))
                return true;
        }
        return false;
    }

    private static bool ScanMethodForLocalUiXmlTags(Type rootType, MethodBase method, HashSet<MethodBase> visited, int depth)
    {
        if (depth > 3)
            return true;
        if (!visited.Add(method))
            return false;

        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return true; }
        if (il == null || il.Length == 0)
            return false;
        if (!TryDecodeIlWithOperands(il, out var ops))
            return true;

        for (int i = 0; i < ops.Count; i++)
        {
            var ins = ops[i];
            var op = ins.OpCode;
            if (op == OpCodes.Ldstr)
            {
                string? str;
                try { str = method.Module.ResolveString(ins.IntOperand); }
                catch { return true; }
                if (LocalUiScribeFilter.IsLocalUiFieldName(str))
                    return true;
                continue;
            }
            if (op == OpCodes.Calli)
                return true;
            if (op == OpCodes.Call || op == OpCodes.Callvirt)
            {
                if (!TryResolveIlMember(method, ins.IntOperand, out var mem) ||
                    mem is not MethodBase callee ||
                    callee.DeclaringType is not { } cDecl)
                {
                    return true;
                }
                if (cDecl == typeof(GameComponent) ||
                    cDecl == typeof(WorldComponent) ||
                    cDecl == typeof(MapComponent) ||
                    cDecl == typeof(object))
                {
                    continue;
                }
                if (callee.Name == "ExposeData" && callee.GetParameters().Length == 0 && cDecl.IsAssignableFrom(rootType))
                    continue;

                bool isSafeSystemOrScribe =
                    cDecl == typeof(Scribe) ||
                    cDecl.Name is "Scribe_Values" or "Scribe_Defs" or "Scribe_References" or "Scribe_Deep" or "Scribe_Collections" or
                                  "ScribeSaver" or "ScribeLoader" or "DataExposeUtility" or "Log" or "BackCompatibility" or "GenText" ||
                    cDecl.Namespace?.StartsWith("System", StringComparison.Ordinal) == true ||
                    cDecl.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) == true;
                if (isSafeSystemOrScribe)
                    continue;

                if (cDecl.IsAssignableFrom(rootType) ||
                    (cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootType)))
                {
                    if (callee.IsAbstract || (callee.IsVirtual && !callee.IsFinal && cDecl != rootType))
                        return true;
                    if (ScanMethodForLocalUiXmlTags(rootType, callee, visited, depth + 1))
                        return true;
                    continue;
                }
                return true;
            }
        }
        return false;
    }

    internal static bool TryComputeFastModComponentDigest(IExposable? comp, out ulong digest)
    {
        digest = FnvOffset;
        if (comp == null)
            return false;
        Type ct = comp.GetType();
        if (ct.IsValueType)
            return false;
        var (fields, covered) = ModComponentFastDigestFieldsCache.GetOrAdd(ct, BuildModComponentFastDigestFields);
        if (!covered)
            return false;
        MixString(ref digest, ct.FullName ?? ct.Name);
        for (int i = 0; i < fields.Length; i++)
        {
            var fi = fields[i];
            object? val;
            try { val = fi.GetValue(comp); }
            catch { return false; }
            if (!TryMixExactFieldValueForDirtyScan(fi.Name, val, ref digest))
                return false;
        }
        return true;
    }

    private static (FieldInfo[] Fields, bool IsCovered) BuildModComponentFastDigestFields(Type rootType)
    {
        var seenTokens = new HashSet<(Module Module, int Token)>();
        var fields = new List<FieldInfo>();

        for (Type? cur = rootType;
             cur != null &&
             cur != typeof(GameComponent) &&
             cur != typeof(WorldComponent) &&
             cur != typeof(MapComponent) &&
             cur != typeof(object);
             cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "ExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;

            byte[]? il;
            try { il = method.GetMethodBody()?.GetILAsByteArray(); }
            catch { return (Array.Empty<FieldInfo>(), false); }
            if (il == null || il.Length == 0)
                continue;
            if (!TryDecodeIlWithOperands(il, out var ops))
                return (Array.Empty<FieldInfo>(), false);

            for (int i = 0; i < ops.Count; i++)
            {
                var ins = ops[i];
                var op = ins.OpCode;
                if (op == OpCodes.Nop)
                    continue;

                if (op == OpCodes.Stfld || op == OpCodes.Stsfld || op == OpCodes.Ldsflda ||
                    op == OpCodes.Ldloca || op == OpCodes.Ldloca_S || op == OpCodes.Calli ||
                    op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
                {
                    return (Array.Empty<FieldInfo>(), false);
                }

                if (op == OpCodes.Ldfld || op == OpCodes.Ldflda)
                {
                    if (!TryResolveIlMember(method, ins.IntOperand, out var fMem) ||
                        fMem is not FieldInfo { IsStatic: false, DeclaringType: { } fDecl } fi ||
                        !fDecl.IsAssignableFrom(rootType) ||
                        !IsProvablyFastDigestableType(fi.FieldType))
                    {
                        return (Array.Empty<FieldInfo>(), false);
                    }
                    if (seenTokens.Add((fi.Module, fi.MetadataToken)))
                        fields.Add(fi);
                    continue;
                }

                if (op == OpCodes.Ldsfld)
                {
                    if (!TryResolveIlMember(method, ins.IntOperand, out var sfMem) ||
                        sfMem is not FieldInfo { IsStatic: true } sf)
                    {
                        return (Array.Empty<FieldInfo>(), false);
                    }
                    bool safeStatic =
                        (sf.DeclaringType == typeof(Scribe) && sf.Name == nameof(Scribe.mode)) ||
                        (sf.DeclaringType == typeof(string) && sf.Name == nameof(string.Empty)) ||
                        sf.IsLiteral;
                    if (!safeStatic)
                        return (Array.Empty<FieldInfo>(), false);
                    continue;
                }

                if (op == OpCodes.Newobj)
                {
                    if (!TryResolveIlMember(method, ins.IntOperand, out var ctorMem) ||
                        ctorMem is not ConstructorInfo { DeclaringType: { } ctorDecl } ||
                        (ctorDecl != typeof(IntRange) && ctorDecl != typeof(FloatRange) &&
                         ctorDecl != typeof(Color) && ctorDecl != typeof(Vector2) && ctorDecl != typeof(Vector3)))
                    {
                        return (Array.Empty<FieldInfo>(), false);
                    }
                    continue;
                }

                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                {
                    if (!TryResolveIlMember(method, ins.IntOperand, out var callMem) ||
                        callMem is not MethodBase callee ||
                        callee.DeclaringType is not { } cDecl)
                    {
                        return (Array.Empty<FieldInfo>(), false);
                    }
                    bool isSafeBaseExpose =
                        callee.Name == "ExposeData" &&
                        callee.GetParameters().Length == 0 &&
                        cDecl.IsAssignableFrom(cur);
                    bool isSafeScribeLook =
                        cDecl.Name is "Scribe_Values" or "Scribe_Defs" or "Scribe_References" &&
                        callee.Name == "Look";
                    bool isSafeScribeMode =
                        cDecl == typeof(Scribe) && callee.Name == "get_mode";
                    if (!isSafeBaseExpose && !isSafeScribeLook && !isSafeScribeMode)
                        return (Array.Empty<FieldInfo>(), false);
                    continue;
                }
            }
        }

        fields.Sort(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.DeclaringType?.FullName, b.DeclaringType?.FullName);
            return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
        });
        return (fields.Count == 0 ? Array.Empty<FieldInfo>() : fields.ToArray(), true);
    }

    internal const int MaxFastScalarDiffXmlChars = 262_144;

    /// <summary>
    /// R629: Universally applies a top-level <see cref="ThingScribeSerializer.TryBuildSnapshotDiff"/> delta directly
    /// to an <see cref="IExposable"/> component in place when every changed/removed XML element maps 1:1 to a provably
    /// side-effect-free <see cref="Scribe_Values.Look{T}"/> scalar field on the component's <c>ExposeData()</c> IL.
    /// Preserves all unchanged <see cref="Scribe_Deep"/> and <see cref="Scribe_Collections"/> sub-object graphs in O(1)
    /// without invoking <c>SaveableFromNode</c> or re-running <c>PostLoadInit</c> on unchanged trees.
    /// </summary>
    internal static bool TryApplyScalarOnlyExposableDiff(IExposable? target, string diffXml)
    {
        if (target == null || string.IsNullOrWhiteSpace(diffXml) || diffXml.Length > MaxFastScalarDiffXmlChars)
            return false;

        Type rootType = target.GetType();
        if (rootType.IsValueType)
            return false;

        var bindings = FastScalarExposableBindingsCache.GetOrAdd(rootType, BuildFastScalarExposableBindings);
        if (bindings.Count == 0)
            return false;

        XmlElement? patch;
        try
        {
            patch = ThingScribeSerializer.LoadXmlSafe(diffXml).DocumentElement;
        }
        catch
        {
            return false;
        }
        if (patch == null || patch.HasAttribute("rimcoop_before"))
            return false;

        var staged = new List<(FieldInfo Field, object? Value)>(4);
        var seenTags = new HashSet<string>(StringComparer.Ordinal);

        string removedAttr = patch.GetAttribute("rimcoop_removed");
        if (!string.IsNullOrEmpty(removedAttr))
        {
            string[] removedNames = removedAttr.Split(',', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < removedNames.Length; i++)
            {
                string rName = removedNames[i].Trim();
                if (string.IsNullOrEmpty(rName) || !seenTags.Add(rName))
                    return false;
                if (!bindings.TryGetValue(rName, out var rb) || !rb.HasDefault)
                    return false;
                staged.Add((rb.Field, rb.DefaultValue));
            }
        }

        for (XmlNode? node = patch.FirstChild; node != null; node = node.NextSibling)
        {
            if (node.NodeType is XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace or XmlNodeType.Comment)
                continue;
            if (node is not XmlElement el)
                return false;
            if (!seenTags.Add(el.Name))
                return false;
            if (!bindings.TryGetValue(el.Name, out var b))
                return false;

            bool isExplicitNull = false;
            if (el.HasAttributes)
            {
                if (el.Attributes.Count != 1)
                    return false;
                string? nullAttr = el.GetAttribute("IsNull");
                if (!string.Equals(nullAttr, "true", StringComparison.OrdinalIgnoreCase))
                    return false;
                isExplicitNull = true;
            }

            for (XmlNode? sub = el.FirstChild; sub != null; sub = sub.NextSibling)
            {
                if (sub is XmlElement)
                    return false;
            }

            object? parsed;
            if (isExplicitNull)
            {
                if (b.Field.FieldType.IsValueType && Nullable.GetUnderlyingType(b.Field.FieldType) == null)
                    return false;
                parsed = null;
            }
            else if (!TryParseFastScribeScalarValue(b.Field.FieldType, el.InnerText, out parsed))
            {
                return false;
            }

            staged.Add((b.Field, parsed));
        }

        for (int i = 0; i < staged.Count; i++)
        {
            var (field, value) = staged[i];
            field.SetValue(target, value);
        }
        return true;
    }

    private static Dictionary<string, FastScalarExposableBinding> BuildFastScalarExposableBindings(Type rootType)
    {
        var rawCandidates = new List<(FieldInfo Field, string Label, bool HasDefault, object? DefaultValue)>();
        var fieldAccessCounts = new Dictionary<(Module Module, int Token), int>();
        var fieldScribeBindCounts = new Dictionary<(Module Module, int Token), int>();
        var labelCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonScalarLabels = new HashSet<string>(StringComparer.Ordinal);
        bool foundExpose = false;

        for (Type? cur = rootType;
             cur != null &&
             cur != typeof(GameComponent) &&
             cur != typeof(WorldComponent) &&
             cur != typeof(MapComponent) &&
             cur != typeof(ThingComp) &&
             cur != typeof(object);
             cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "ExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;

            foundExpose = true;
            byte[]? il;
            try { il = method.GetMethodBody()?.GetILAsByteArray(); }
            catch { return EmptyFastScalarBindings; }
            if (il == null || il.Length == 0)
                continue;
            if (!TryDecodeIlWithOperands(il, out var ops))
                return EmptyFastScalarBindings;

            var stack = new List<ScribeEvalSlot>(16);
            Dictionary<int, object?>? knownLocals = null;
            for (int i = 0; i < ops.Count; i++)
            {
                var ins = ops[i];
                var op = ins.OpCode;
                if (op == OpCodes.Nop)
                    continue;

                if ((op == OpCodes.Ldfld || op == OpCodes.Stfld || op == OpCodes.Ldflda) &&
                    TryResolveIlMember(method, ins.IntOperand, out var fMem) &&
                    fMem is FieldInfo { IsStatic: false, DeclaringType: { } fDecl } fi &&
                    fDecl.IsAssignableFrom(rootType))
                {
                    var fKey = (fi.Module, fi.MetadataToken);
                    fieldAccessCounts[fKey] = fieldAccessCounts.GetValueOrDefault(fKey) + 1;
                    if (op == OpCodes.Ldflda)
                    {
                        if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                        stack.Add(new ScribeEvalSlot(false, null, true, fi));
                        continue;
                    }
                    if (op == OpCodes.Ldfld)
                    {
                        if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                        stack.Add(new ScribeEvalSlot(false, null, false, null));
                        continue;
                    }
                    stack.Clear();
                    continue;
                }

                if (op == OpCodes.Ldstr)
                {
                    string? s = null;
                    try { s = method.Module.ResolveString(ins.IntOperand); } catch { }
                    stack.Add(new ScribeEvalSlot(s != null, s, false, null));
                    continue;
                }
                if (op == OpCodes.Ldnull)
                {
                    stack.Add(new ScribeEvalSlot(true, null, false, null));
                    continue;
                }
                if (op == OpCodes.Ldsfld && TryResolveIlMember(method, ins.IntOperand, out var sfMem) &&
                    sfMem is FieldInfo { IsStatic: true } sf)
                {
                    if (sf.DeclaringType == typeof(string) && sf.Name == nameof(string.Empty))
                        stack.Add(new ScribeEvalSlot(true, string.Empty, false, null));
                    else if (sf.IsLiteral || (sf.IsInitOnly && (sf.FieldType == typeof(IntRange) || sf.FieldType == typeof(FloatRange))))
                    {
                        try { stack.Add(new ScribeEvalSlot(true, sf.GetValue(null), false, null)); }
                        catch { stack.Add(new ScribeEvalSlot(false, null, false, null)); }
                    }
                    else
                        stack.Add(new ScribeEvalSlot(false, null, false, null));
                    continue;
                }
                if (TryReadIlConstantInt(ins, out int cInt))
                {
                    stack.Add(new ScribeEvalSlot(true, cInt, false, null));
                    continue;
                }
                if (op == OpCodes.Ldc_I8)
                {
                    stack.Add(new ScribeEvalSlot(true, ins.LongOperand, false, null));
                    continue;
                }
                if (op == OpCodes.Ldc_R4)
                {
                    stack.Add(new ScribeEvalSlot(true, BitConverter.Int32BitsToSingle(ins.IntOperand), false, null));
                    continue;
                }
                if (op == OpCodes.Ldc_R8)
                {
                    stack.Add(new ScribeEvalSlot(true, BitConverter.Int64BitsToDouble(ins.LongOperand), false, null));
                    continue;
                }
                if (op == OpCodes.Ldloca_S || op == OpCodes.Ldloca)
                {
                    stack.Add(new ScribeEvalSlot(false, null, false, null, LocalAddrIndex: ins.IntOperand & 0xFFFF));
                    continue;
                }
                if (op == OpCodes.Initobj)
                {
                    if (stack.Count > 0)
                    {
                        var addr = stack[stack.Count - 1];
                        stack.RemoveAt(stack.Count - 1);
                        if (addr.LocalAddrIndex >= 0 && TryResolveIlType(method, ins.IntOperand, out var initType) && initType != null && initType.IsValueType)
                        {
                            try { (knownLocals ??= new())[addr.LocalAddrIndex] = Activator.CreateInstance(initType); }
                            catch { knownLocals?.Remove(addr.LocalAddrIndex); }
                        }
                    }
                    continue;
                }
                if (TryGetLdlocIndex(ins, out int ldIdx))
                {
                    if (knownLocals != null && knownLocals.TryGetValue(ldIdx, out var locVal))
                        stack.Add(new ScribeEvalSlot(true, locVal, false, null));
                    else
                        stack.Add(new ScribeEvalSlot(false, null, false, null));
                    continue;
                }
                if (TryGetStlocIndex(ins, out int stIdx))
                {
                    if (stack.Count > 0)
                    {
                        var top = stack[stack.Count - 1];
                        stack.RemoveAt(stack.Count - 1);
                        if (top.IsKnown) (knownLocals ??= new())[stIdx] = top.Value;
                        else knownLocals?.Remove(stIdx);
                    }
                    continue;
                }
                if (op == OpCodes.Newobj)
                {
                    if (TryResolveIlMember(method, ins.IntOperand, out var ctorMem) && ctorMem is ConstructorInfo ctor)
                    {
                        int pLen = ctor.GetParameters().Length;
                        if (ctor.DeclaringType == typeof(IntRange) && pLen == 2 && stack.Count >= 2 &&
                            stack[stack.Count - 2] is { IsKnown: true, Value: int irMin } &&
                            stack[stack.Count - 1] is { IsKnown: true, Value: int irMax })
                        {
                            stack.RemoveRange(stack.Count - 2, 2);
                            stack.Add(new ScribeEvalSlot(true, new IntRange(irMin, irMax), false, null));
                            continue;
                        }
                        if (ctor.DeclaringType == typeof(FloatRange) && pLen == 2 && stack.Count >= 2 &&
                            stack[stack.Count - 2] is { IsKnown: true, Value: float frMin } &&
                            stack[stack.Count - 1] is { IsKnown: true, Value: float frMax })
                        {
                            stack.RemoveRange(stack.Count - 2, 2);
                            stack.Add(new ScribeEvalSlot(true, new FloatRange(frMin, frMax), false, null));
                            continue;
                        }
                    }
                    stack.Clear();
                    continue;
                }
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                {
                    if (!TryResolveIlMember(method, ins.IntOperand, out var callMem) ||
                        callMem is not MethodBase callee ||
                        callee.DeclaringType is not { } cDecl)
                    {
                        return EmptyFastScalarBindings;
                    }

                    if (callee.Name is "EnterNode" or "ExitNode")
                        return EmptyFastScalarBindings;

                    if (cDecl.Name == "Scribe_Values" && callee.Name == "Look")
                    {
                        int take = callee.GetParameters().Length;
                        int start = stack.Count - take;
                        if (start < 0 || take < 2)
                            return EmptyFastScalarBindings;
                        var targetSlot = stack[start];
                        var labelSlot = stack[start + 1];
                        if (targetSlot.IsFieldRef && targetSlot.Field != null &&
                            labelSlot.IsKnown && labelSlot.Value is string { Length: > 0 } label)
                        {
                            var fKey = (targetSlot.Field.Module, targetSlot.Field.MetadataToken);
                            fieldScribeBindCounts[fKey] = fieldScribeBindCounts.GetValueOrDefault(fKey) + 1;
                            labelCounts[label] = labelCounts.GetValueOrDefault(label) + 1;

                            bool hasDef = false;
                            object? defVal = null;
                            if (take == 2)
                            {
                                hasDef = TryGetClrDefaultValue(targetSlot.Field.FieldType, out defVal);
                            }
                            else if (take >= 3)
                            {
                                var defSlot = stack[start + 2];
                                if (defSlot.IsKnown && TryConvertScribeDefaultValue(targetSlot.Field.FieldType, defSlot.Value, out defVal))
                                    hasDef = true;
                            }
                            rawCandidates.Add((targetSlot.Field, label, hasDef, defVal));
                        }
                        else
                        {
                            return EmptyFastScalarBindings;
                        }
                        stack.Clear();
                        continue;
                    }

                    if (cDecl.Name is "Scribe_Deep" or "Scribe_Collections" or "Scribe_Defs" or "Scribe_References" or "DataExposeUtility")
                    {
                        int take = callee.GetParameters().Length;
                        int start = stack.Count - take;
                        if (start >= 0)
                        {
                            for (int p = 0; p < take; p++)
                            {
                                if (stack[start + p] is { IsKnown: true, Value: string { Length: > 0 } sLabel })
                                    nonScalarLabels.Add(sLabel);
                            }
                        }
                        stack.Clear();
                        continue;
                    }

                    bool isSafeBaseExpose = callee.Name == "ExposeData" && callee.GetParameters().Length == 0 && cDecl.IsAssignableFrom(cur);
                    bool isSafeEngineCall =
                        cDecl == typeof(Scribe) ||
                        cDecl == typeof(Log) ||
                        cDecl == typeof(GenDate) ||
                        cDecl == typeof(Find) ||
                        cDecl.Namespace?.StartsWith("System", StringComparison.Ordinal) == true;
                    if (!isSafeBaseExpose && !isSafeEngineCall)
                        return EmptyFastScalarBindings;

                    stack.Clear();
                    continue;
                }
                if (op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
                {
                    stack.Clear();
                    knownLocals?.Clear();
                    continue;
                }
                if (op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 ||
                    op == OpCodes.Ldarg_S || op == OpCodes.Ldarg)
                {
                    stack.Add(new ScribeEvalSlot(false, null, false, null));
                    continue;
                }
                if (op == OpCodes.Pop && stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                if (op == OpCodes.Conv_I1 || op == OpCodes.Conv_I2 || op == OpCodes.Conv_I4 ||
                    op == OpCodes.Conv_I8 || op == OpCodes.Conv_R4 || op == OpCodes.Conv_R8 ||
                    op == OpCodes.Conv_U1 || op == OpCodes.Conv_U2 || op == OpCodes.Conv_U4 ||
                    op == OpCodes.Conv_U8 || op == OpCodes.Box)
                {
                    continue;
                }
                stack.Clear();
            }
        }

        if (!foundExpose || rawCandidates.Count == 0)
            return EmptyFastScalarBindings;

        var result = new Dictionary<string, FastScalarExposableBinding>(StringComparer.Ordinal);
        for (int i = 0; i < rawCandidates.Count; i++)
        {
            var (field, label, hasDef, defVal) = rawCandidates[i];
            if (field.IsInitOnly || !IsSupportedFastScalarFieldType(field.FieldType))
                continue;
            var fKey = (field.Module, field.MetadataToken);
            if (fieldScribeBindCounts.GetValueOrDefault(fKey) != 1 ||
                fieldAccessCounts.GetValueOrDefault(fKey) != 1)
            {
                continue;
            }
            if (labelCounts.GetValueOrDefault(label) != 1 || nonScalarLabels.Contains(label))
                continue;
            result[label] = new FastScalarExposableBinding(field, hasDef, defVal);
        }
        return result.Count == 0 ? EmptyFastScalarBindings : result;
    }

    private static bool TryGetClrDefaultValue(Type t, out object? value)
    {
        if (!t.IsValueType)
        {
            value = null;
            return true;
        }
        try
        {
            value = Activator.CreateInstance(t);
            return true;
        }
        catch
        {
            value = null;
            return false;
        }
    }

    private static bool IsSupportedFastScalarFieldType(Type t)
    {
        Type core = Nullable.GetUnderlyingType(t) ?? t;
        return core == typeof(bool) ||
               core == typeof(byte) ||
               core == typeof(sbyte) ||
               core == typeof(short) ||
               core == typeof(ushort) ||
               core == typeof(int) ||
               core == typeof(uint) ||
               core == typeof(long) ||
               core == typeof(ulong) ||
               core == typeof(float) ||
               core == typeof(double) ||
               core == typeof(string) ||
               core.IsEnum ||
               core == typeof(IntVec3) ||
               core == typeof(IntRange) ||
               core == typeof(FloatRange) ||
               core == typeof(Color);
    }

    private static bool TryParseFastScribeScalarValue(Type fieldType, string rawText, out object? parsed)
    {
        parsed = null;
        Type? nullableInner = Nullable.GetUnderlyingType(fieldType);
        Type core = nullableInner ?? fieldType;
        if (core == typeof(string))
        {
            parsed = rawText ?? string.Empty;
            return true;
        }

        string trimmed = rawText?.Trim() ?? string.Empty;
        if (nullableInner != null && string.IsNullOrEmpty(trimmed))
        {
            parsed = null;
            return true;
        }

        var inv = CultureInfo.InvariantCulture;
        if (core == typeof(bool) && bool.TryParse(trimmed, out bool b)) { parsed = b; return true; }
        if (core == typeof(int) && int.TryParse(trimmed, NumberStyles.Integer, inv, out int i32)) { parsed = i32; return true; }
        if (core == typeof(uint) && uint.TryParse(trimmed, NumberStyles.Integer, inv, out uint u32)) { parsed = u32; return true; }
        if (core == typeof(long) && long.TryParse(trimmed, NumberStyles.Integer, inv, out long i64)) { parsed = i64; return true; }
        if (core == typeof(ulong) && ulong.TryParse(trimmed, NumberStyles.Integer, inv, out ulong u64)) { parsed = u64; return true; }
        if (core == typeof(short) && short.TryParse(trimmed, NumberStyles.Integer, inv, out short i16)) { parsed = i16; return true; }
        if (core == typeof(ushort) && ushort.TryParse(trimmed, NumberStyles.Integer, inv, out ushort u16)) { parsed = u16; return true; }
        if (core == typeof(byte) && byte.TryParse(trimmed, NumberStyles.Integer, inv, out byte u8)) { parsed = u8; return true; }
        if (core == typeof(sbyte) && sbyte.TryParse(trimmed, NumberStyles.Integer, inv, out sbyte i8)) { parsed = i8; return true; }
        if (core == typeof(float) && float.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, inv, out float f32)) { parsed = f32; return true; }
        if (core == typeof(double) && double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, inv, out double f64)) { parsed = f64; return true; }
        if (core.IsEnum && Enum.TryParse(core, trimmed, ignoreCase: true, out object? enumVal)) { parsed = enumVal; return true; }

        try
        {
            parsed = ParseHelper.FromString(trimmed, core);
            return parsed != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMixExactFieldValueForDirtyScan(string fieldName, object? val, ref ulong hash)
    {
        MixString(ref hash, fieldName);
        if (val == null)
        {
            Mix(ref hash, 0xDEADBEEFCAFE0000UL);
            return true;
        }
        switch (val)
        {
            case bool b:
                Mix(ref hash, b ? 2UL : 1UL);
                return true;
            case byte u8:
                Mix(ref hash, u8);
                return true;
            case sbyte i8:
                Mix(ref hash, (ulong)i8);
                return true;
            case short i16:
                Mix(ref hash, (ulong)i16);
                return true;
            case ushort u16:
                Mix(ref hash, u16);
                return true;
            case int i32:
                Mix(ref hash, (ulong)i32);
                return true;
            case uint u32:
                Mix(ref hash, u32);
                return true;
            case long i64:
                Mix(ref hash, (ulong)i64);
                return true;
            case ulong u64:
                Mix(ref hash, u64);
                return true;
            case float f32:
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(f32));
                return true;
            case double f64:
                Mix(ref hash, (ulong)BitConverter.DoubleToInt64Bits(f64));
                return true;
            case string s:
                MixString(ref hash, s);
                return true;
            case Def def:
                MixString(ref hash, def.defName);
                return true;
            case Enum ev:
                Mix(ref hash, (ulong)Convert.ToInt64(ev));
                return true;
            case IntVec3 cell:
                Mix(ref hash, (ulong)(uint)cell.x);
                Mix(ref hash, (ulong)(uint)cell.y);
                Mix(ref hash, (ulong)(uint)cell.z);
                return true;
            case IntRange ir:
                Mix(ref hash, (ulong)ir.min);
                Mix(ref hash, (ulong)ir.max);
                return true;
            case FloatRange fr:
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(fr.min));
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(fr.max));
                return true;
            case UnityEngine.Color col:
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(col.r));
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(col.g));
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(col.b));
                Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(col.a));
                return true;
            case Thing th:
                Mix(ref hash, (ulong)(th.Destroyed ? -2 : th.thingIDNumber));
                return true;
            case ILoadReferenceable lr:
                string uid;
                try { uid = lr.GetUniqueLoadID() ?? string.Empty; }
                catch { return false; }
                MixString(ref hash, uid);
                return true;
            case IList list:
                if (list.Count > 64)
                    return false;
                Mix(ref hash, (ulong)list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    if (!TryMixExactFieldValueForDirtyScan("#", list[i], ref hash))
                        return false;
                }
                return true;
            default:
                return false;
        }
    }

    private readonly record struct ScribeIlInstruction(OpCode OpCode, int IntOperand, long LongOperand);
    private readonly record struct ScribeEvalSlot(bool IsKnown, object? Value, bool IsFieldRef, FieldInfo? Field, int LocalAddrIndex = -1);

    private static bool TryCollectCompScribeFieldBindings(
        Type rootCompType,
        out Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding> bindings)
    {
        bindings = new Dictionary<(Module, int), CompScribeFieldBinding>();
        var visited = new HashSet<MethodBase>();
        bool foundAny = false;
        for (Type? cur = rootCompType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "PostExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null) continue;
            foundAny = true;
            if (!CollectScribeBindingsFromMethodIl(rootCompType, method, visited, bindings, depth: 0))
                return false;
        }
        return foundAny;
    }

    private static bool CollectScribeBindingsFromMethodIl(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding> bindings,
        int depth)
    {
        if (depth > 4) return false;
        if (!visited.Add(method)) return true;
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return false; }
        if (il == null || il.Length == 0) return true;
        if (!TryDecodeIlWithOperands(il, out var ops)) return false;

        var stack = new List<ScribeEvalSlot>(16);
        Dictionary<int, object?>? knownLocals = null;
        for (int i = 0; i < ops.Count; i++)
        {
            var ins = ops[i];
            var op = ins.OpCode;
            if (op == OpCodes.Nop)
                continue;

            if (op == OpCodes.Ldflda && TryResolveIlMember(method, ins.IntOperand, out var refMember) &&
                refMember is FieldInfo { IsStatic: false, DeclaringType: { } fDecl } rf &&
                fDecl != typeof(ThingComp) && fDecl.IsAssignableFrom(rootCompType))
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                stack.Add(new ScribeEvalSlot(false, null, true, rf));
                continue;
            }
            if (op == OpCodes.Ldstr)
            {
                string? s = null;
                try { s = method.Module.ResolveString(ins.IntOperand); } catch { }
                stack.Add(new ScribeEvalSlot(s != null, s, false, null));
                continue;
            }
            if (op == OpCodes.Ldnull)
            {
                stack.Add(new ScribeEvalSlot(true, null, false, null));
                continue;
            }
            if (op == OpCodes.Ldsfld && TryResolveIlMember(method, ins.IntOperand, out var sfMember) &&
                sfMember is FieldInfo { IsStatic: true } sf)
            {
                if (sf.DeclaringType == typeof(string) && sf.Name == nameof(string.Empty))
                    stack.Add(new ScribeEvalSlot(true, string.Empty, false, null));
                else if (sf.IsLiteral || (sf.IsInitOnly && (sf.FieldType == typeof(IntRange) || sf.FieldType == typeof(FloatRange))))
                {
                    try { stack.Add(new ScribeEvalSlot(true, sf.GetValue(null), false, null)); }
                    catch { stack.Add(new ScribeEvalSlot(false, null, false, null)); }
                }
                else
                    stack.Add(new ScribeEvalSlot(false, null, false, null));
                continue;
            }
            if (TryReadIlConstantInt(ins, out int cInt))
            {
                stack.Add(new ScribeEvalSlot(true, cInt, false, null));
                continue;
            }
            if (op == OpCodes.Ldc_I8)
            {
                stack.Add(new ScribeEvalSlot(true, ins.LongOperand, false, null));
                continue;
            }
            if (op == OpCodes.Ldc_R4)
            {
                stack.Add(new ScribeEvalSlot(true, BitConverter.Int32BitsToSingle(ins.IntOperand), false, null));
                continue;
            }
            if (op == OpCodes.Ldc_R8)
            {
                stack.Add(new ScribeEvalSlot(true, BitConverter.Int64BitsToDouble(ins.LongOperand), false, null));
                continue;
            }
            if (op == OpCodes.Ldloca_S || op == OpCodes.Ldloca)
            {
                int locIdx = ins.IntOperand & 0xFFFF;
                stack.Add(new ScribeEvalSlot(false, null, false, null, LocalAddrIndex: locIdx));
                continue;
            }
            if (op == OpCodes.Initobj)
            {
                if (stack.Count > 0)
                {
                    var addr = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    if (addr.LocalAddrIndex >= 0 && TryResolveIlType(method, ins.IntOperand, out var initType) && initType != null && initType.IsValueType)
                    {
                        try
                        {
                            (knownLocals ??= new())[addr.LocalAddrIndex] = Activator.CreateInstance(initType);
                        }
                        catch { knownLocals?.Remove(addr.LocalAddrIndex); }
                    }
                }
                continue;
            }
            if (TryGetLdlocIndex(ins, out int ldLocIdx))
            {
                if (knownLocals != null && knownLocals.TryGetValue(ldLocIdx, out var locVal))
                    stack.Add(new ScribeEvalSlot(true, locVal, false, null));
                else
                    stack.Add(new ScribeEvalSlot(false, null, false, null));
                continue;
            }
            if (TryGetStlocIndex(ins, out int stLocIdx))
            {
                if (stack.Count > 0)
                {
                    var top = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    if (top.IsKnown)
                        (knownLocals ??= new())[stLocIdx] = top.Value;
                    else
                        knownLocals?.Remove(stLocIdx);
                }
                continue;
            }
            if (op == OpCodes.Newobj)
            {
                if (TryResolveIlMember(method, ins.IntOperand, out var ctorMember) && ctorMember is ConstructorInfo ctor)
                {
                    int pLen = ctor.GetParameters().Length;
                    if (ctor.DeclaringType == typeof(IntRange) && pLen == 2 && stack.Count >= 2 &&
                        stack[stack.Count - 2] is { IsKnown: true, Value: int irMin } &&
                        stack[stack.Count - 1] is { IsKnown: true, Value: int irMax })
                    {
                        stack.RemoveRange(stack.Count - 2, 2);
                        stack.Add(new ScribeEvalSlot(true, new IntRange(irMin, irMax), false, null));
                        continue;
                    }
                    if (ctor.DeclaringType == typeof(FloatRange) && pLen == 2 && stack.Count >= 2 &&
                        stack[stack.Count - 2] is { IsKnown: true, Value: float frMin } &&
                        stack[stack.Count - 1] is { IsKnown: true, Value: float frMax })
                    {
                        stack.RemoveRange(stack.Count - 2, 2);
                        stack.Add(new ScribeEvalSlot(true, new FloatRange(frMin, frMax), false, null));
                        continue;
                    }
                }
                stack.Clear();
                continue;
            }
            if (op == OpCodes.Call || op == OpCodes.Callvirt)
            {
                if (!TryResolveIlMember(method, ins.IntOperand, out var callMember))
                    return false;
                if (callMember is not MethodBase callee || callee.DeclaringType is not { } cDecl)
                {
                    stack.Clear();
                    continue;
                }
                if (cDecl.Name is "Scribe_Values" or "Scribe_Defs" or "Scribe_References" && callee.Name == "Look")
                {
                    int take = callee.GetParameters().Length;
                    int start = stack.Count - take;
                    if (start >= 0 && take >= 2)
                    {
                        var targetSlot = stack[start];
                        var labelSlot = stack[start + 1];
                        if (targetSlot.IsFieldRef && targetSlot.Field != null)
                        {
                            var key = (targetSlot.Field.Module, targetSlot.Field.MetadataToken);
                            bool hasLabel = labelSlot.IsKnown && labelSlot.Value is string { Length: > 0 };
                            string? label = hasLabel ? (string)labelSlot.Value! : null;
                            bool hasDefault = false;
                            object? defaultVal = null;
                            if (cDecl.Name == "Scribe_Values" && take >= 3)
                            {
                                var defSlot = stack[start + 2];
                                if (defSlot.IsKnown && TryConvertScribeDefaultValue(targetSlot.Field.FieldType, defSlot.Value, out defaultVal))
                                    hasDefault = true;
                            }
                            else if (cDecl.Name is "Scribe_Defs" or "Scribe_References")
                            {
                                hasDefault = true;
                                defaultVal = null;
                            }
                            MergeCompScribeBinding(bindings, key, new CompScribeFieldBinding(label, hasLabel, hasDefault, defaultVal, false));
                        }
                    }
                    stack.Clear();
                    continue;
                }
                if (cDecl != typeof(ThingComp) && cDecl != typeof(object) &&
                    (cDecl.IsAssignableFrom(rootCompType) || (cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootCompType))))
                {
                    if (!CollectScribeBindingsFromMethodIl(rootCompType, callee, visited, bindings, depth + 1))
                        return false;
                }
                stack.Clear();
                continue;
            }
            if (op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
            {
                stack.Clear();
                knownLocals?.Clear();
                continue;
            }
            if (op == OpCodes.Ldfld)
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                stack.Add(new ScribeEvalSlot(false, null, false, null));
                continue;
            }
            if (op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 ||
                op == OpCodes.Ldarg_S || op == OpCodes.Ldarg)
            {
                stack.Add(new ScribeEvalSlot(false, null, false, null));
                continue;
            }
            if (op == OpCodes.Pop && stack.Count > 0)
            {
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (op == OpCodes.Conv_I1 || op == OpCodes.Conv_I2 || op == OpCodes.Conv_I4 ||
                op == OpCodes.Conv_I8 || op == OpCodes.Conv_R4 || op == OpCodes.Conv_R8 ||
                op == OpCodes.Conv_U1 || op == OpCodes.Conv_U2 || op == OpCodes.Conv_U4 ||
                op == OpCodes.Conv_U8 || op == OpCodes.Box)
            {
                continue;
            }
            stack.Clear();
        }
        return true;
    }

    private static void MergeCompScribeBinding(
        Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding> map,
        (Module Module, int MetadataToken) key,
        CompScribeFieldBinding incoming)
    {
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = incoming;
            return;
        }
        if (existing.IsAmbiguous) return;
        bool sameLabel = existing.HasProvableLabel && incoming.HasProvableLabel &&
                         string.Equals(existing.XmlLabel, incoming.XmlLabel, StringComparison.Ordinal);
        bool sameDefault = existing.HasProvableDefault && incoming.HasProvableDefault &&
                           Equals(existing.DefaultValue, incoming.DefaultValue);
        map[key] = (sameLabel && sameDefault) ? existing : CompScribeFieldBinding.Ambiguous;
    }

    private static bool TryConvertScribeDefaultValue(Type fieldType, object? raw, out object? converted)
    {
        converted = null;
        if (raw == null)
        {
            if (!fieldType.IsValueType || Nullable.GetUnderlyingType(fieldType) != null)
                return true;
            return false;
        }
        if (fieldType.IsInstanceOfType(raw))
        {
            converted = raw;
            return true;
        }
        try
        {
            if (fieldType == typeof(bool) && raw is int bi) { converted = bi != 0; return true; }
            if (fieldType == typeof(int) && raw is int ii) { converted = ii; return true; }
            if (fieldType == typeof(uint)) { converted = Convert.ToUInt32(raw); return true; }
            if (fieldType == typeof(long)) { converted = Convert.ToInt64(raw); return true; }
            if (fieldType == typeof(ulong)) { converted = Convert.ToUInt64(raw); return true; }
            if (fieldType == typeof(short)) { converted = Convert.ToInt16(raw); return true; }
            if (fieldType == typeof(ushort)) { converted = Convert.ToUInt16(raw); return true; }
            if (fieldType == typeof(byte)) { converted = Convert.ToByte(raw); return true; }
            if (fieldType == typeof(sbyte)) { converted = Convert.ToSByte(raw); return true; }
            if (fieldType == typeof(float)) { converted = Convert.ToSingle(raw); return true; }
            if (fieldType == typeof(double)) { converted = Convert.ToDouble(raw); return true; }
            if (fieldType == typeof(string) && raw is string s) { converted = s; return true; }
            if (fieldType.IsEnum && raw is int ei) { converted = Enum.ToObject(fieldType, ei); return true; }
        }
        catch { }
        return false;
    }

    private static bool TryReadIlConstantInt(ScribeIlInstruction ins, out int value)
    {
        var op = ins.OpCode;
        if (op == OpCodes.Ldc_I4_M1) { value = -1; return true; }
        if (op == OpCodes.Ldc_I4_0) { value = 0; return true; }
        if (op == OpCodes.Ldc_I4_1) { value = 1; return true; }
        if (op == OpCodes.Ldc_I4_2) { value = 2; return true; }
        if (op == OpCodes.Ldc_I4_3) { value = 3; return true; }
        if (op == OpCodes.Ldc_I4_4) { value = 4; return true; }
        if (op == OpCodes.Ldc_I4_5) { value = 5; return true; }
        if (op == OpCodes.Ldc_I4_6) { value = 6; return true; }
        if (op == OpCodes.Ldc_I4_7) { value = 7; return true; }
        if (op == OpCodes.Ldc_I4_8) { value = 8; return true; }
        if (op == OpCodes.Ldc_I4_S || op == OpCodes.Ldc_I4) { value = ins.IntOperand; return true; }
        value = 0;
        return false;
    }

    private static bool TryGetLdlocIndex(ScribeIlInstruction ins, out int index)
    {
        var op = ins.OpCode;
        if (op == OpCodes.Ldloc_0) { index = 0; return true; }
        if (op == OpCodes.Ldloc_1) { index = 1; return true; }
        if (op == OpCodes.Ldloc_2) { index = 2; return true; }
        if (op == OpCodes.Ldloc_3) { index = 3; return true; }
        if (op == OpCodes.Ldloc_S || op == OpCodes.Ldloc) { index = ins.IntOperand & 0xFFFF; return true; }
        index = -1;
        return false;
    }

    private static bool TryGetStlocIndex(ScribeIlInstruction ins, out int index)
    {
        var op = ins.OpCode;
        if (op == OpCodes.Stloc_0) { index = 0; return true; }
        if (op == OpCodes.Stloc_1) { index = 1; return true; }
        if (op == OpCodes.Stloc_2) { index = 2; return true; }
        if (op == OpCodes.Stloc_3) { index = 3; return true; }
        if (op == OpCodes.Stloc_S || op == OpCodes.Stloc) { index = ins.IntOperand & 0xFFFF; return true; }
        index = -1;
        return false;
    }

    private static bool TryResolveIlMember(MethodBase method, int token, out MemberInfo? member)
    {
        member = null;
        try
        {
            Type[] typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
            member = method.Module.ResolveMember(token, typeArgs, methodArgs);
            return member != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveIlType(MethodBase method, int token, out Type? type)
    {
        type = null;
        try
        {
            Type[] typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
            type = method.Module.ResolveType(token, typeArgs, methodArgs);
            return type != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeIlWithOperands(byte[] bytes, out List<ScribeIlInstruction> list)
    {
        list = new List<ScribeIlInstruction>();
        for (int pos = 0; pos < bytes.Length;)
        {
            byte first = bytes[pos++];
            OpCode op;
            if (first == 0xFE)
            {
                if (pos >= bytes.Length) return false;
                op = MultiByteOpCodes[bytes[pos++]];
            }
            else
            {
                op = SingleByteOpCodes[first];
            }
            if (op.Size == 0) return false;

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    list.Add(new(op, 0, 0));
                    break;
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineBrTarget:
                    if (pos + 1 > bytes.Length) return false;
                    list.Add(new(op, (sbyte)bytes[pos], 0));
                    pos += 1;
                    break;
                case OperandType.ShortInlineVar:
                    if (pos + 1 > bytes.Length) return false;
                    list.Add(new(op, bytes[pos], 0));
                    pos += 1;
                    break;
                case OperandType.InlineVar:
                    if (pos + 2 > bytes.Length) return false;
                    list.Add(new(op, BitConverter.ToUInt16(bytes, pos), 0));
                    pos += 2;
                    break;
                case OperandType.ShortInlineR:
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                    if (pos + 4 > bytes.Length) return false;
                    list.Add(new(op, BitConverter.ToInt32(bytes, pos), 0));
                    pos += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    if (pos + 8 > bytes.Length) return false;
                    list.Add(new(op, 0, BitConverter.ToInt64(bytes, pos)));
                    pos += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (pos + 4 > bytes.Length) return false;
                    int count = BitConverter.ToInt32(bytes, pos);
                    if (count < 0 || pos + 4 + count * 4 > bytes.Length) return false;
                    list.Add(new(op, 0, 0));
                    pos += 4 + count * 4;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    internal static bool DidCompUseFallbackFieldScan(Type compType)
    {
        GetDigestFields(compType);
        lock (FieldCacheGate)
            return CompDigestUsedFallbackCache.TryGetValue(compType, out bool fb) && fb;
    }

    internal static string DescribeCompDigestFields(Thing? thing, bool nonCoreOnly = false, int maxEntries = 10)
    {
        if (thing is not ThingWithComps { AllComps: { Count: > 0 } comps })
            return "none";

        StringBuilder? sb = null;
        int written = 0;
        for (int i = 0; i < comps.Count && written < maxEntries; i++)
        {
            var comp = comps[i];
            if (comp == null) continue;
            Type ct = comp.GetType();
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(ct))
                continue;
            if (IsDynamicallyInjectedNonDefComp(thing, comp, ct))
                continue;

            var fields = GetDigestFields(ct);
            if (fields.Length == 0) continue;
            bool fallback = DidCompUseFallbackFieldScan(ct);

            for (int f = 0; f < fields.Length && written < maxEntries; f++)
            {
                var fi = fields[f];
                string valHint;
                try
                {
                    object? raw = fi.GetValue(comp);
                    valHint = raw switch
                    {
                        null => "null",
                        bool b => b ? "T" : "F",
                        int iv => iv.ToString(),
                        long lv => lv.ToString(),
                        float fv => fv.ToString("0.###"),
                        string sv => sv.Length <= 16 ? sv : sv[..16] + "...",
                        Def def => def.defName,
                        Enum ev => ev.ToString(),
                        IntVec3 cell => $"({cell.x},{cell.z})",
                        IntRange ir => $"{ir.min}~{ir.max}",
                        IList list => $"list[{list.Count}]",
                        Thing t => $"Thing#{t.thingIDNumber}",
                        _ => raw.GetType().Name
                    };
                }
                catch
                {
                    valHint = "<err>";
                }

                sb ??= new StringBuilder();
                if (sb.Length > 0) sb.Append(',');
                sb.Append(ct.Name);
                if (fallback) sb.Append("[fb]");
                sb.Append('.');
                sb.Append(fi.Name);
                sb.Append('=');
                sb.Append(valHint);
                written++;
            }
        }
        return sb is { Length: > 0 } ? sb.ToString() : "empty";
    }

    internal static bool TryDescribeFirstFieldDiff(
        Thing? hostThing,
        Thing? clientThing,
        bool nonCoreOnly,
        out string firstDiff)
    {
        firstDiff = string.Empty;
        if (hostThing == null || clientThing == null)
            return false;

        if (!nonCoreOnly && hostThing is not Pawn && clientThing is not Pawn)
        {
            if (hostThing.Position != clientThing.Position)
            {
                firstDiff = $"Position: host=({hostThing.Position.x},{hostThing.Position.z}) vs client=({clientThing.Position.x},{clientThing.Position.z})";
                return true;
            }
            if (hostThing.Rotation != clientThing.Rotation)
            {
                firstDiff = $"Rotation: host={hostThing.Rotation.AsByte} vs client={clientThing.Rotation.AsByte}";
                return true;
            }
            int hStack = hostThing.def is { stackLimit: > 1 } ? Math.Max(0, hostThing.stackCount) : 1;
            int cStack = clientThing.def is { stackLimit: > 1 } ? Math.Max(0, clientThing.stackCount) : 1;
            if (hStack != cStack)
            {
                firstDiff = $"stackCount: host={hStack} vs client={cStack}";
                return true;
            }
            if (hostThing.def?.useHitPoints == true && Math.Max(0, hostThing.HitPoints) != Math.Max(0, clientThing.HitPoints))
            {
                firstDiff = $"HitPoints: host={hostThing.HitPoints} vs client={clientThing.HitPoints}";
                return true;
            }
            if (hostThing is ThingWithComps hTwc && clientThing is ThingWithComps cTwc &&
                hTwc.GetComp<CompRottable>() is { } hRot && cTwc.GetComp<CompRottable>() is { } cRot &&
                hRot.Stage != cRot.Stage)
            {
                firstDiff = $"CompRottable.Stage: host={hRot.Stage} vs client={cRot.Stage}";
                return true;
            }
        }

        if (hostThing is not ThingWithComps { AllComps: { Count: > 0 } hostComps } ||
            clientThing is not ThingWithComps { AllComps: { Count: > 0 } clientComps })
            return false;

        Dictionary<string, ThingComp>? clientCompsByKey = null;
        if (hostComps.Count != clientComps.Count)
        {
            clientCompsByKey = new Dictionary<string, ThingComp>(clientComps.Count, StringComparer.Ordinal);
            for (int c = 0; c < clientComps.Count; c++)
            {
                if (clientComps[c] is { } ccEntry)
                    clientCompsByKey[ComponentIdentity.Key(ccEntry)] = ccEntry;
            }
        }

        for (int i = 0; i < hostComps.Count; i++)
        {
            var hc = hostComps[i];
            if (hc == null) continue;
            Type ct = hc.GetType();
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(ct))
                continue;
            if (IsDynamicallyInjectedNonDefComp(hostThing, hc, ct))
                continue;

            ThingComp? cc = null;
            if (clientCompsByKey == null && i < clientComps.Count && clientComps[i]?.GetType() == ct)
            {
                cc = clientComps[i];
            }
            else
            {
                if (clientCompsByKey == null)
                {
                    clientCompsByKey = new Dictionary<string, ThingComp>(clientComps.Count, StringComparer.Ordinal);
                    for (int c = 0; c < clientComps.Count; c++)
                    {
                        if (clientComps[c] is { } ccEntry)
                            clientCompsByKey[ComponentIdentity.Key(ccEntry)] = ccEntry;
                    }
                }
                if (clientCompsByKey.TryGetValue(ComponentIdentity.Key(hc), out var matched) && matched.GetType() == ct)
                    cc = matched;
            }
            if (cc == null) continue;

            var fields = GetDigestFields(ct);
            for (int f = 0; f < fields.Length; f++)
            {
                var fi = fields[f];
                object? hv;
                object? cv;
                try { hv = fi.GetValue(hc); cv = fi.GetValue(cc); }
                catch { continue; }
                if (AreDigestFieldValuesEquivalent(hv, cv)) continue;
                firstDiff = $"{ct.Name}.{fi.Name}: host={FormatDigestDiagnosticValue(hv)} vs client={FormatDigestDiagnosticValue(cv)}";
                return true;
            }
        }
        return false;
    }

    private static bool AreDigestFieldValuesEquivalent(object? hv, object? cv)
    {
        if (ReferenceEquals(hv, cv)) return true;
        if (hv == null && cv is IList { Count: 0 }) return true;
        if (cv == null && hv is IList { Count: 0 }) return true;
        if (hv == null || cv == null) return false;
        if (hv is float hf && cv is float cf)
        {
            int hq = (int)MathF.Round(Math.Clamp(hf, -1_000_000f, 1_000_000f) * 100f);
            int cq = (int)MathF.Round(Math.Clamp(cf, -1_000_000f, 1_000_000f) * 100f);
            return hq == cq;
        }
        if (hv is Thing ht && cv is Thing ct)
        {
            int hid = ht.Destroyed ? -2 : ht.thingIDNumber;
            int cid = ct.Destroyed ? -2 : ct.thingIDNumber;
            return hid == cid;
        }
        if (hv is Def hd && cv is Def cd)
            return string.Equals(hd.defName, cd.defName, StringComparison.Ordinal);
        if (hv is ILoadReferenceable hlr && cv is ILoadReferenceable clr)
        {
            try { return string.Equals(hlr.GetUniqueLoadID(), clr.GetUniqueLoadID(), StringComparison.Ordinal); }
            catch { return false; }
        }
        if (hv is IList hList && cv is IList cList)
        {
            if (hList.Count != cList.Count) return false;
            for (int i = 0; i < hList.Count; i++)
            {
                if (!AreDigestFieldValuesEquivalent(hList[i], cList[i]))
                    return false;
            }
            return true;
        }
        return Equals(hv, cv);
    }

    private static string FormatDigestDiagnosticValue(object? raw) => raw switch
    {
        null => "null",
        bool b => b ? "T" : "F",
        int iv => iv.ToString(),
        long lv => lv.ToString(),
        float fv => fv.ToString("0.###"),
        string sv => sv.Length <= 24 ? sv : sv[..24] + "...",
        Def def => def.defName,
        Enum ev => ev.ToString(),
        IntVec3 cell => $"({cell.x},{cell.z})",
        IntRange ir => $"{ir.min}~{ir.max}",
        IList list => $"list[{list.Count}]",
        Thing t => $"Thing#{t.thingIDNumber}",
        _ => raw.GetType().Name
    };

    public const int MaxForensicsEntriesPerReport = 512;
    public const int MaxForensicsPayloadBytes = 64 * 1024;
    public const long MinForensicsIntervalMs = 5_000;

    private static bool IsDefaultOrEmptyFieldValue(object? raw) => raw switch
    {
        null => true,
        bool b => !b,
        int iv => iv == 0,
        long lv => lv == 0L,
        float fv => MathF.Abs(fv) < 0.005f,
        string sv => sv.Length == 0,
        IList list => list.Count == 0,
        _ => false
    };

    private static string NormalizeForensicsValue(object? raw, Map? liveMap, out bool isUnreadyRef)
    {
        isUnreadyRef = false;
        if (raw == null) return "null";
        if (raw is float f)
        {
            int q = (int)MathF.Round(Math.Clamp(f, -1_000_000f, 1_000_000f) * 100f);
            return q.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (raw is Thing t)
        {
            if (t.Destroyed) return "Thing#-2";
            if (t.thingIDNumber < 0 || (liveMap != null && !t.Spawned && EntityLookup.FindThingOnMap(liveMap, t.thingIDNumber) == null))
                isUnreadyRef = true;
            return $"Thing#{t.thingIDNumber}";
        }
        if (raw is Def d) return d.defName;
        if (raw is ILoadReferenceable lr)
        {
            try
            {
                string id = lr.GetUniqueLoadID();
                if (string.IsNullOrWhiteSpace(id) || id.EndsWith("_null", StringComparison.Ordinal))
                {
                    isUnreadyRef = true;
                    return "<unready>";
                }
                return id;
            }
            catch
            {
                isUnreadyRef = true;
                return "<unready>";
            }
        }
        if (raw is IList list)
        {
            if (list.Count == 0) return "list[0]";
            var sb = new StringBuilder();
            sb.Append("list[").Append(list.Count).Append(':');
            int cap = Math.Min(list.Count, 8);
            for (int i = 0; i < cap; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(NormalizeForensicsValue(list[i], liveMap, out bool elemUnready));
                if (elemUnready) isUnreadyRef = true;
            }
            sb.Append(']');
            return sb.ToString();
        }
        return FormatDigestDiagnosticValue(raw);
    }

    private static bool TryCaptureCanonicalCoreCompForensics(
        ThingComp comp,
        string key,
        string typeName,
        bool dup,
        Map? liveMap,
        List<CompFieldSnapshotEntry> entries,
        int maxEntries,
        out bool truncated)
    {
        bool isTruncated = false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool AddEntry(string fieldName, string norm, bool isDefault, bool unready = false)
        {
            if (entries.Count >= maxEntries)
            {
                isTruncated = true;
                return false;
            }
            entries.Add(new CompFieldSnapshotEntry(key, typeName, dup, fieldName, norm, isDefault, unready));
            return true;
        }

        bool matched = true;
        switch (comp)
        {
            case CompRefuelable refuel:
                if (AddEntry("allowAutoRefuel", refuel.allowAutoRefuel ? "T" : "F", !refuel.allowAutoRefuel))
                {
                    string fuelNorm = refuel.Fuel > 0f
                        ? $">0:{Math.Max(0, (int)MathF.Floor(refuel.Fuel)).ToString(inv)}"
                        : "0";
                    if (AddEntry("fuelBucket", fuelNorm, refuel.Fuel <= 0f) && refuel.props != null)
                    {
                        int qTarget = (int)MathF.Round(refuel.TargetFuelLevel * 4f);
                        AddEntry("targetFuelQ4", qTarget.ToString(inv), qTarget == 0);
                    }
                }
                break;

            case CompPowerBattery battery:
                int eBucket = (int)(battery.StoredEnergy / 10f);
                AddEntry("storedEnergyDiv10", eBucket.ToString(inv), eBucket == 0);
                break;

            case CompTempControl tempControl:
                int tRound = (int)MathF.Round(tempControl.targetTemperature);
                AddEntry("targetTemperature", tRound.ToString(inv), tRound == 0);
                break;

            case CompPowerTrader powerTrader:
                AddEntry("powerOn", powerTrader.PowerOn ? "T" : "F", !powerTrader.PowerOn);
                break;

            case CompFlickable flickable:
                if (AddEntry("switchIsOn", flickable.SwitchIsOn ? "T" : "F", !flickable.SwitchIsOn))
                    AddEntry("wantsFlick", flickable.WantsFlick() ? "T" : "F", !flickable.WantsFlick());
                break;

            case CompBreakdownable breakdownable:
                AddEntry("brokenDown", breakdownable.BrokenDown ? "T" : "F", !breakdownable.BrokenDown);
                break;

            case CompGlower glower:
                if (glower.parent != null && glower.props != null &&
                    AddEntry("glows", glower.Glows ? "T" : "F", !glower.Glows))
                {
                    ColorInt gc = glower.GlowColor;
                    if (AddEntry("glowColor", $"{gc.r},{gc.g},{gc.b},{gc.a}", false))
                    {
                        int rQ20 = (int)MathF.Round(glower.GlowRadius * 20f);
                        AddEntry("glowRadiusQ20", rQ20.ToString(inv), rQ20 == 0);
                    }
                }
                break;

            case CompStyleable styleable:
                string sDef = styleable.styleDef?.defName ?? "null";
                if (AddEntry("styleDef", sDef, styleable.styleDef == null))
                {
                    string pNorm = NormalizeForensicsValue(styleable.SourcePrecept, liveMap, out bool pUnready);
                    AddEntry("sourcePrecept", pNorm, styleable.SourcePrecept == null, pUnready);
                }
                break;

            case CompRottable rottable:
                AddEntry("stage", rottable.Stage.ToString(), rottable.Stage == RotStage.Fresh);
                break;

            default:
                matched = false;
                break;
        }
        truncated = isTruncated;
        return matched;
    }

    internal static CompFieldForensicsReport CaptureCompFieldForensics(
        Thing? thing,
        long hostEpoch,
        long worldRevision,
        int mapId,
        long appliedStateSeq,
        bool nonCoreOnly,
        int maxEntries = MaxForensicsEntriesPerReport,
        int filterForPeerId = 0)
    {
        var entries = new List<CompFieldSnapshotEntry>();
        bool truncated = false;
        if (thing == null)
            return new CompFieldForensicsReport(hostEpoch, worldRevision, mapId, -1, appliedStateSeq, entries, false);

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!nonCoreOnly && thing is not Pawn)
        {
            // Align 1:1 with MixStaticNonPawnIntrinsicState so intrinsic Thing value drift (Position, Rotation,
            // stackCount, HitPoints) on non-Pawn items/buildings (including pure Thing stacks with 0 ThingComps)
            // never falls into false "allCapturedFieldsEqual" -> PendingConfirmation.
            string entityType = thing.GetType().Name;
            void AddIntrinsic(string field, string val, bool isDefault)
            {
                if (entries.Count >= maxEntries) { truncated = true; return; }
                entries.Add(new CompFieldSnapshotEntry("<entity>", entityType, false, field, val, isDefault, false));
            }
            AddIntrinsic("position", $"{thing.Position.x.ToString(inv)},{thing.Position.z.ToString(inv)}", thing.Position == IntVec3.Zero);
            AddIntrinsic("rotation", thing.Rotation.AsByte.ToString(inv), thing.Rotation.AsByte == 0);
            int effectiveStack = thing.def is { stackLimit: > 1 } ? Math.Max(0, thing.stackCount) : 1;
            AddIntrinsic("stackCount", effectiveStack.ToString(inv), effectiveStack <= 1);
            if (thing.def?.useHitPoints == true)
            {
                int hp = Math.Max(0, thing.HitPoints);
                AddIntrinsic("hitPoints", hp.ToString(inv), hp == 0);
            }
        }

        if (truncated || thing is not ThingWithComps { AllComps: { Count: > 0 } comps })
            return new CompFieldForensicsReport(hostEpoch, worldRevision, mapId, thing.thingIDNumber, appliedStateSeq, entries, truncated);

        Map? liveMap = thing.Map;
        var keyCounts = new Dictionary<string, int>(comps.Count, StringComparer.Ordinal);
        for (int i = 0; i < comps.Count; i++)
        {
            if (comps[i] == null) continue;
            string k = ComponentIdentity.Key(comps[i]);
            keyCounts[k] = (keyCounts.TryGetValue(k, out int c) ? c : 0) + 1;
        }

        bool filterClientAsym = filterForPeerId == 0 &&
                                Mirror.MirrorWorldBootstrap.IsCurrentGameMirror &&
                                Mirror.MirrorCompatibilityRegistry.IsClientCompatibilityActive;
        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null) continue;
            Type ct = comp.GetType();
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(ct)) continue;
            if (filterForPeerId > 0 && Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(filterForPeerId, ct) != Mirror.DefDegradationReason.None)
                continue;
            if (filterClientAsym && Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnClient(ct) != Mirror.DefDegradationReason.None)
                continue;
            if (IsDynamicallyInjectedNonDefComp(thing, comp, ct)) continue;

            string key = ComponentIdentity.Key(comp);
            bool dup = keyCounts.TryGetValue(key, out int kc) && kc > 1;
            if (!dup && TryCaptureCanonicalCoreCompForensics(comp, key, ct.Name, dup, liveMap, entries, maxEntries, out truncated))
            {
                if (truncated) break;
                continue;
            }
            var fields = GetDigestFields(ct);
            if (dup && fields.Length == 0)
            {
                if (entries.Count >= maxEntries) { truncated = true; break; }
                entries.Add(new CompFieldSnapshotEntry(key, ct.Name, true, "<identity>", "<dup>", false, false));
                continue;
            }
            for (int f = 0; f < fields.Length; f++)
            {
                if (entries.Count >= maxEntries) { truncated = true; break; }
                var fi = fields[f];
                object? raw;
                try { raw = fi.GetValue(comp); }
                catch { continue; }
                string norm = NormalizeForensicsValue(raw, liveMap, out bool unready);
                entries.Add(new CompFieldSnapshotEntry(
                    key,
                    ct.Name,
                    dup,
                    fi.Name,
                    norm,
                    IsDefaultOrEmptyFieldValue(raw),
                    unready));
            }
            if (truncated) break;
        }

        return new CompFieldForensicsReport(hostEpoch, worldRevision, mapId, thing.thingIDNumber, appliedStateSeq, entries, truncated);
    }

    internal static FieldDiffForensicsResult CompareCompFieldSnapshots(
        CompFieldForensicsReport? hostReport,
        CompFieldForensicsReport? clientReport,
        long expectedHostEpoch,
        long expectedWorldRevision,
        int expectedMapId,
        long minComparableSeq,
        bool clientHasWaitingDeferredBinding = false)
    {
        if (hostReport == null || clientReport == null)
            return new FieldDiffForensicsResult(FieldDriftCause.PendingConfirmation, string.Empty, string.Empty, string.Empty, string.Empty, false, "singleSideOnly");

        if (hostReport.HostEpoch != expectedHostEpoch || clientReport.HostEpoch != expectedHostEpoch ||
            hostReport.WorldRevision != expectedWorldRevision || clientReport.WorldRevision != expectedWorldRevision ||
            hostReport.MapId != expectedMapId || clientReport.MapId != expectedMapId ||
            hostReport.ThingId != clientReport.ThingId ||
            clientReport.AppliedStateSeq < minComparableSeq ||
            hostReport.AppliedStateSeq < minComparableSeq)
        {
            return new FieldDiffForensicsResult(FieldDriftCause.PendingConfirmation, string.Empty, string.Empty, string.Empty, string.Empty, false, "incomparableContext");
        }

        var clientComps = new HashSet<string>(StringComparer.Ordinal);
        var clientByKey = new Dictionary<(string CompKey, string FieldName), CompFieldSnapshotEntry>(clientReport.Entries.Count);
        for (int i = 0; i < clientReport.Entries.Count; i++)
        {
            var ce = clientReport.Entries[i];
            clientComps.Add(ce.CompKey);
            clientByKey.TryAdd((ce.CompKey, ce.FieldName), ce);
        }

        var hostComps = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < hostReport.Entries.Count; i++)
        {
            var he = hostReport.Entries[i];
            hostComps.Add(he.CompKey);
            if (!clientComps.Contains(he.CompKey))
            {
                return new FieldDiffForensicsResult(
                    FieldDriftCause.MissingComponent,
                    he.CompKey,
                    $"{he.CompTypeName}.<missingOnClient>",
                    "present",
                    "missing",
                    true,
                    "missingOnClient");
            }

            if (!clientByKey.TryGetValue((he.CompKey, he.FieldName), out var ce))
                continue;

            if (string.Equals(he.NormalizedValue, ce.NormalizedValue, StringComparison.Ordinal))
                continue;

            string path = $"{he.CompTypeName}.{he.FieldName}";
            if (he.IsDuplicateIdentity || ce.IsDuplicateIdentity)
                return new FieldDiffForensicsResult(FieldDriftCause.AmbiguousDuplicateIdentity, he.CompKey, path, he.NormalizedValue, ce.NormalizedValue, true, "duplicateCompIdentity");
            if (he.IsUnreadyRef || ce.IsUnreadyRef ||
                (clientHasWaitingDeferredBinding && he.NormalizedValue.StartsWith("Thing#", StringComparison.Ordinal) && ce.NormalizedValue == "null") ||
                (he.NormalizedValue.StartsWith("Thing#", StringComparison.Ordinal) && ce.NormalizedValue == "null" && !he.IsDefaultOrNull))
            {
                if (clientHasWaitingDeferredBinding || he.IsUnreadyRef || ce.IsUnreadyRef)
                    return new FieldDiffForensicsResult(FieldDriftCause.UnreadyReference, he.CompKey, path, he.NormalizedValue, ce.NormalizedValue, true, "unreadyReference");
            }
            if (he.IsDefaultOrNull && !ce.IsDefaultOrNull)
                return new FieldDiffForensicsResult(FieldDriftCause.OmittedDefault, he.CompKey, path, he.NormalizedValue, ce.NormalizedValue, true, "omittedDefaultOnHost");

            return new FieldDiffForensicsResult(FieldDriftCause.PostLoadOverwrite, he.CompKey, path, he.NormalizedValue, ce.NormalizedValue, true, "valueMismatch");
        }

        for (int i = 0; i < clientReport.Entries.Count; i++)
        {
            var ce = clientReport.Entries[i];
            if (!hostComps.Contains(ce.CompKey))
            {
                return new FieldDiffForensicsResult(
                    FieldDriftCause.MissingComponent,
                    ce.CompKey,
                    $"{ce.CompTypeName}.<extraOnClient>",
                    "missing",
                    "present",
                    true,
                    "extraCompOnClient");
            }
        }

        return new FieldDiffForensicsResult(FieldDriftCause.PendingConfirmation, string.Empty, string.Empty, string.Empty, string.Empty, true, "allCapturedFieldsEqual");
    }

    public static byte[] EncodeForensicsRequest(CompFieldForensicsRequest req)
    {
        using var ms = new MemoryStream(40);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.CompFieldForensicsRequest);
        w.Write(req.HostEpoch);
        w.Write(req.WorldRevision);
        w.Write(req.MapId);
        w.Write(req.ThingId);
        w.Write(req.RequiredStateSeq);
        w.Write(req.NonCoreOnly);
        return ms.ToArray();
    }

    public static bool TryDecodeForensicsRequest(ReadOnlySpan<byte> payload, out CompFieldForensicsRequest? req)
    {
        req = null;
        if (payload.Length < 34 || payload[0] != (byte)StateIntegrityWireKind.CompFieldForensicsRequest)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            req = new CompFieldForensicsRequest(
                r.ReadInt64(),
                r.ReadInt64(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt64(),
                r.ReadBoolean());
            return ms.Position == ms.Length;
        }
        catch { return false; }
    }

    public static byte[] EncodeForensicsReport(CompFieldForensicsReport rep)
    {
        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.CompFieldForensicsReport);
        w.Write(rep.HostEpoch);
        w.Write(rep.WorldRevision);
        w.Write(rep.MapId);
        w.Write(rep.ThingId);
        w.Write(rep.AppliedStateSeq);
        int count = Math.Min(rep.Entries.Count, MaxForensicsEntriesPerReport);
        bool truncated = rep.Truncated || rep.Entries.Count > count;
        var kept = new List<CompFieldSnapshotEntry>(count);
        int estimatedBytes = 40;
        for (int i = 0; i < count; i++)
        {
            var e = rep.Entries[i];
            int eb = EstimateBinaryWriterStringBytes(e.CompKey) +
                     EstimateBinaryWriterStringBytes(e.CompTypeName) +
                     EstimateBinaryWriterStringBytes(e.FieldName) +
                     EstimateBinaryWriterStringBytes(e.NormalizedValue) + 3;
            if (estimatedBytes + eb > MaxForensicsPayloadBytes)
            {
                truncated = true;
                break;
            }
            estimatedBytes += eb;
            kept.Add(e);
        }
        w.Write(truncated);
        w.Write(kept.Count);
        for (int i = 0; i < kept.Count; i++)
        {
            var e = kept[i];
            w.Write(e.CompKey);
            w.Write(e.CompTypeName);
            w.Write(e.IsDuplicateIdentity);
            w.Write(e.FieldName);
            w.Write(e.NormalizedValue);
            w.Write(e.IsDefaultOrNull);
            w.Write(e.IsUnreadyRef);
        }
        return ms.ToArray();
    }

    public static bool TryDecodeForensicsReport(ReadOnlySpan<byte> payload, out CompFieldForensicsReport? rep)
    {
        rep = null;
        if (payload.Length < 38 || payload.Length > MaxForensicsPayloadBytes + 128 ||
            payload[0] != (byte)StateIntegrityWireKind.CompFieldForensicsReport)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int thingId = r.ReadInt32();
            long seq = r.ReadInt64();
            bool truncated = r.ReadBoolean();
            int count = r.ReadInt32();
            if (count < 0 || count > MaxForensicsEntriesPerReport)
                return false;
            var entries = new List<CompFieldSnapshotEntry>(count);
            for (int i = 0; i < count; i++)
            {
                entries.Add(new CompFieldSnapshotEntry(
                    r.ReadString(),
                    r.ReadString(),
                    r.ReadBoolean(),
                    r.ReadString(),
                    r.ReadString(),
                    r.ReadBoolean(),
                    r.ReadBoolean()));
            }
            if (ms.Position != ms.Length)
                return false;
            rep = new CompFieldForensicsReport(epoch, rev, mapId, thingId, seq, entries, truncated);
            return true;
        }
        catch { return false; }
    }

    private readonly Dictionary<(int MapId, int ThingId), long> _hostEntityMutationSeq = new();
    private readonly Dictionary<int, long> _hostMapSubstateMutationSeq = new();
    private readonly Dictionary<int, int> _hostSectorCursorByMap = new();
    private readonly DigestReportReassembler _steadyDigestReassembler = new();
    private int _hostMapProbeCursor;
    private long _lastHostProbeMs;
    private long _lastHostMaintenanceMs;
    private long _steadyReportRoundSeq;

    private SectorProbeRequest? _clientDeferredProbe;
    private long _clientDeferredAtMs;
    internal SectorProbeRequest? LastCompletedClientProbe { get; private set; }

    [ThreadStatic] private static List<EntityIntegrityDigest>? _scratchDigests;
    [ThreadStatic] private static HashSet<int>? _scratchSuppressed;
    [ThreadStatic] private static List<(int Id, string Def, int Count, int Hp, ulong CompVal, ulong CompRef)>? _scratchThingList;
    [ThreadStatic] private static List<(int LoadId, string Def, int PartIdx, int QuantizedSev)>? _scratchHealthList;
    [ThreadStatic] private static MemoryStream? _scratchEncodeMs;
    [ThreadStatic] private static BinaryWriter? _scratchEncodeWriter;

    public static SectorIntegrityReconciler Shared { get; } = new();

    public long ProbesSent { get; private set; }
    public long ReportsEvaluated { get; private set; }
    public long MismatchesDetected { get; private set; }
    public long SkippedInFlightEntities { get; private set; }
    public long DeferredInFlightProbes { get; private set; }
    public double LastScanDurationMs { get; private set; }
    public long TotalWireBytes { get; private set; }
    public long SubstateReportsEvaluated { get; private set; }
    public long SubstateGridCellsRepaired { get; private set; }
    public long SubstateManagersRepaired { get; private set; }
    public const int MinForcedAllSectorsProbeIntervalMs = 1_200;
    public int ActiveSteadyChunkSessions => _steadyDigestReassembler.ActiveSessionCount;
    private bool _forceImmediateAllSectorsProbe;
    private long _lastForcedAllSectorsProbeMs;
    private long _lastAuthoritativeMutationAtMs;
    private int _consecutiveCleanEvaluations;

    public void RequestImmediateAllSectorsProbe()
    {
        _forceImmediateAllSectorsProbe = true;
        _consecutiveCleanEvaluations = 0;
    }

    public void Reset()
    {
        _forceImmediateAllSectorsProbe = false;
        _lastForcedAllSectorsProbeMs = 0;
        _lastAuthoritativeMutationAtMs = 0;
        _consecutiveCleanEvaluations = 0;
        _hostEntityMutationSeq.Clear();
        _hostMapSubstateMutationSeq.Clear();
        _hostSectorCursorByMap.Clear();
        _steadyDigestReassembler.ResetAll();
        _hostMapProbeCursor = 0;
        _lastHostProbeMs = 0;
        _lastHostMaintenanceMs = 0;
        _steadyReportRoundSeq = 0;
        _clientDeferredProbe = null;
        _clientDeferredAtMs = 0;
        LastCompletedClientProbe = null;
        ProbesSent = 0;
        ReportsEvaluated = 0;
        MismatchesDetected = 0;
        SkippedInFlightEntities = 0;
        DeferredInFlightProbes = 0;
        LastScanDurationMs = 0;
        TotalWireBytes = 0;
        SubstateReportsEvaluated = 0;
        SubstateGridCellsRepaired = 0;
        SubstateManagersRepaired = 0;
    }

    public void ClearClientState()
    {
        _clientDeferredProbe = null;
        _clientDeferredAtMs = 0;
        LastCompletedClientProbe = null;
    }

    public void ResetPeer(int peerId) => _steadyDigestReassembler.ResetPeer(peerId);

    public List<int>? CollectExpiredSteadyDigestPeers(long nowMs, long timeoutMs = DigestChunkTimeoutMs) =>
        _steadyDigestReassembler.CollectExpiredPeers(nowMs, timeoutMs);

    public void RecordAuthoritativeMapSubstateMutation(int mapId, long stateSeq)
    {
        if (mapId < 0 || stateSeq <= 0) return;
        _hostMapSubstateMutationSeq[mapId] = stateSeq;
        _lastAuthoritativeMutationAtMs = Environment.TickCount64;
        _consecutiveCleanEvaluations = 0;
    }

    public long GetMapSubstateMutationSeq(int mapId) =>
        _hostMapSubstateMutationSeq.TryGetValue(mapId, out long seq) ? seq : 0;

    public void NotifyMapRemoved(int mapId)
    {
        _hostSectorCursorByMap.Remove(mapId);
        _hostMapSubstateMutationSeq.Remove(mapId);
        if (_clientDeferredProbe is { } pending && pending.MapId == mapId)
            _clientDeferredProbe = null;
        if (LastCompletedClientProbe is { } completed && completed.MapId == mapId)
            LastCompletedClientProbe = null;
        if (_hostEntityMutationSeq.Count > 0)
        {
            List<(int MapId, int ThingId)>? remove = null;
            foreach (var key in _hostEntityMutationSeq.Keys)
            {
                if (key.MapId == mapId)
                    (remove ??= new()).Add(key);
            }
            if (remove != null)
            {
                for (int i = 0; i < remove.Count; i++)
                    _hostEntityMutationSeq.Remove(remove[i]);
            }
        }
    }

    public void RecordAuthoritativeEntityMutation(int mapId, int thingId, long stateSeq)
    {
        if (mapId < 0 || thingId < 0 || stateSeq <= 0) return;
        _hostEntityMutationSeq[(mapId, thingId)] = stateSeq;
        _lastAuthoritativeMutationAtMs = Environment.TickCount64;
        _consecutiveCleanEvaluations = 0;
    }

    public long GetEntityMutationSeq(int mapId, int thingId) =>
        _hostEntityMutationSeq.TryGetValue((mapId, thingId), out long seq) ? seq : 0;

    public static int ComputeSectorIndex(Map map, IntVec3 pos)
    {
        int w = Math.Max(1, map.Size.x);
        int h = Math.Max(1, map.Size.z);
        int sx = Math.Clamp(pos.x * GridDim / w, 0, GridDim - 1);
        int sz = Math.Clamp(pos.z * GridDim / h, 0, GridDim - 1);
        return sz * GridDim + sx;
    }

    public static bool IsNearSectorBoundary(Map map, IntVec3 pos, int sectorIndex, int marginCells = 8)
    {
        int maxX = Math.Max(0, map.Size.x - 1);
        int maxZ = Math.Max(0, map.Size.z - 1);
        if (ComputeSectorIndex(map, new IntVec3(Math.Max(0, pos.x - marginCells), 0, pos.z)) != sectorIndex) return true;
        if (ComputeSectorIndex(map, new IntVec3(Math.Min(maxX, pos.x + marginCells), 0, pos.z)) != sectorIndex) return true;
        if (ComputeSectorIndex(map, new IntVec3(pos.x, 0, Math.Max(0, pos.z - marginCells))) != sectorIndex) return true;
        if (ComputeSectorIndex(map, new IntVec3(pos.x, 0, Math.Min(maxZ, pos.z + marginCells))) != sectorIndex) return true;
        return false;
    }

    public static bool IsEligibleIntegrityEntity(Thing? thing)
    {
        if (thing == null || thing.Destroyed || !thing.Spawned || !HostSyncPublisher.IsSyncableThing(thing))
            return false;
        if (thing is Pawn)
            return true;
        if (thing is RimWorld.Plant or RimWorld.Filth ||
            thing.def?.category is ThingCategory.Plant or ThingCategory.Filth)
            return false;
        if (thing.def?.category == ThingCategory.Item)
            return true;
        if (thing is Building)
            return true;
        if (thing is not ThingWithComps { AllComps.Count: > 0 } twc)
            return false;
        if (thing.def?.saveCompressible == true)
            return HasDigestRelevantComponent(twc);
        return true;
    }

    private static bool HasDigestRelevantComponent(ThingWithComps twc)
    {
        var comps = twc.AllComps;
        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null)
                continue;
            if (comp is IThingHolder or CompAffectedByFacilities or CompAssignableToPawn)
                return true;
            if (GetDigestFields(comp.GetType()).Length > 0)
                return true;
        }
        return false;
    }

    public List<EntityIntegrityDigest> CaptureSectorDigests(
        Map? map,
        int sectorIndex,
        Func<int, bool>? isLocallySuppressed = null,
        HashSet<int>? suppressedOut = null)
    {
        var list = new List<EntityIntegrityDigest>();
        CaptureSectorDigestsInto(map, sectorIndex, list, isLocallySuppressed, suppressedOut);
        return list;
    }

    private void CaptureSectorDigestsInto(
        Map? map,
        int sectorIndex,
        List<EntityIntegrityDigest> target,
        Func<int, bool>? isLocallySuppressed = null,
        HashSet<int>? suppressedOut = null)
    {
        target.Clear();
        if (map == null || map.Disposed || map.listerThings?.AllThings is not { } allThings)
            return;

        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < allThings.Count; i++)
        {
            var thing = allThings[i];
            if (!IsEligibleIntegrityEntity(thing))
                continue;
            if (sectorIndex != AllSectorsIndex && ComputeSectorIndex(map, thing.Position) != sectorIndex)
                continue;
            if (isLocallySuppressed != null && isLocallySuppressed(thing.thingIDNumber))
            {
                suppressedOut?.Add(thing.thingIDNumber);
                continue;
            }
            target.Add(BuildEntityDigest(thing));
        }

        target.Sort(static (a, b) => a.ThingId.CompareTo(b.ThingId));
        LastScanDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public static EntityIntegrityDigest BuildEntityDigest(Thing thing)
    {
        string defName = thing.def?.defName ?? thing.GetType().Name;
        if (thing is Pawn pawn)
        {
            ulong hold = ComputePawnHoldingHash(pawn);
            ulong health = ComputePawnHealthHash(pawn);
            ComputeThingCompHashes(pawn, nonCoreOnly: true, out ulong compVal, out ulong compRef);
            MixPlayerPawnScheduleAndPolicyState(pawn, DefDatabase<WorkTypeDef>.AllDefsListForReading, ref compVal);
            return new EntityIntegrityDigest(pawn.thingIDNumber, defName, true, hold, health, compVal, compRef);
        }

        ComputeThingCompHashes(thing, nonCoreOnly: false, out ulong bCompVal, out ulong bCompRef);
        MixStaticNonPawnIntrinsicState(thing, ref bCompVal);
        MixBuildingDirectReferences(thing, ref bCompRef);
        return new EntityIntegrityDigest(thing.thingIDNumber, defName, false, 0UL, 0UL, bCompVal, bCompRef);
    }

    private static void MixStaticNonPawnIntrinsicState(Thing thing, ref ulong valHash)
    {
        Mix(ref valHash, (ulong)(uint)thing.Position.x);
        Mix(ref valHash, (ulong)(uint)thing.Position.z);
        Mix(ref valHash, thing.Rotation.AsByte);
        int effectiveStack = thing.def is { stackLimit: > 1 } ? Math.Max(0, thing.stackCount) : 1;
        Mix(ref valHash, (ulong)(uint)effectiveStack);
        if (thing.def?.useHitPoints == true)
            Mix(ref valHash, (ulong)(uint)Math.Max(0, thing.HitPoints));
    }

    public List<EntityIntegrityDiff> EvaluateReport(
        Map? hostMap,
        SectorDigestReport report,
        long currentHostEpoch,
        long currentWorldRevision,
        int peerId = 0) =>
        EvaluateReportDetailed(hostMap, report, currentHostEpoch, currentWorldRevision, peerId).Diffs;

    public DigestReportEvaluationResult EvaluateReportDetailed(
        Map? hostMap,
        SectorDigestReport? report,
        long currentHostEpoch,
        long currentWorldRevision,
        int peerId = 0,
        int? expectedSectorIndex = null,
        long? expectedAppliedStateSeq = null)
    {
        var diffs = new List<EntityIntegrityDiff>();
        if (report == null || report.Entities == null)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.InvalidReport, diffs, "Report or Entities is null");

        if (report.SectorIndex < AllSectorsIndex || report.SectorIndex >= SectorCount)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.InvalidReport, diffs, $"Invalid sector index {report.SectorIndex}");

        if (hostMap == null || hostMap.Disposed)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, "Host map unavailable or disposed");

        if (report.HostEpoch != currentHostEpoch)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, $"HostEpoch mismatch ({report.HostEpoch} != {currentHostEpoch})");

        if (report.WorldRevision != currentWorldRevision)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, $"WorldRevision mismatch ({report.WorldRevision} != {currentWorldRevision})");

        if (hostMap.uniqueID != report.MapId)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, $"MapId mismatch ({report.MapId} != {hostMap.uniqueID})");

        if (expectedSectorIndex.HasValue && report.SectorIndex != expectedSectorIndex.Value)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, $"SectorIndex mismatch ({report.SectorIndex} != {expectedSectorIndex.Value})");

        if (expectedAppliedStateSeq.HasValue && report.AppliedStateSeq != expectedAppliedStateSeq.Value)
            return new DigestReportEvaluationResult(DigestReportEvaluationStatus.IncomparableContext, diffs, $"AppliedStateSeq mismatch ({report.AppliedStateSeq} != {expectedAppliedStateSeq.Value})");

        bool isPeerAsymmetric = peerId > 0 && Mirror.MirrorCompatibilityRegistry.IsHostPeerAsymmetric(peerId);
        ReportsEvaluated++;
        var hostEntities = new Dictionary<int, (Thing Thing, EntityIntegrityDigest Digest)>();
        var allThings = hostMap.listerThings?.AllThings;
        if (allThings != null)
        {
            for (int i = 0; i < allThings.Count; i++)
            {
                var t = allThings[i];
                if (!IsEligibleIntegrityEntity(t))
                    continue;
                if (report.SectorIndex != AllSectorsIndex && ComputeSectorIndex(hostMap, t.Position) != report.SectorIndex)
                    continue;
                if (isPeerAsymmetric && IsHostEntityDegradedForPeer(peerId, t))
                    continue;
                hostEntities[t.thingIDNumber] = (t, isPeerAsymmetric ? BuildEntityDigestForPeer(t, peerId) : BuildEntityDigest(t));
            }
        }

        var clientById = new Dictionary<int, EntityIntegrityDigest>(report.Entities.Count);
        for (int i = 0; i < report.Entities.Count; i++)
        {
            var ce = report.Entities[i];
            clientById[ce.ThingId] = ce;
        }

        // 1. Compare Host authoritative entities against Client report
        foreach (var (thingId, hostPair) in hostEntities)
        {
            if (report.SuppressedLocalThingIds != null && report.SuppressedLocalThingIds.Contains(thingId))
            {
                SkippedInFlightEntities++;
                continue;
            }
            if (GetEntityMutationSeq(report.MapId, thingId) > report.AppliedStateSeq)
            {
                SkippedInFlightEntities++;
                continue;
            }

            if (!clientById.TryGetValue(thingId, out var clientDigest))
            {
                // Symmetric to Section 2 (line 1477): during a single-sector probe (SectorIndex != AllSectorsIndex),
                // a Pawn standing within <= 8 cells of an internal sector boundary may reside 1-2 tiles across the
                // sector line on Client between throttled wander PawnSnapshot updates. Defer single-sector
                // MissingOnClient so wandering wildlife never triggers a false full-snapshot reload; AllSectorsIndex
                // probes still verify 100% of Pawns across the entire map without boundary deferral.
                if (report.SectorIndex != AllSectorsIndex &&
                    hostPair.Thing is Pawn boundaryPawn &&
                    IsNearSectorBoundary(hostMap, boundaryPawn.Position, report.SectorIndex, marginCells: 8))
                {
                    SkippedInFlightEntities++;
                    continue;
                }
                diffs.Add(new EntityIntegrityDiff(thingId, hostPair.Digest.DefName, IntegrityMismatchFlags.MissingOnClient, hostPair.Thing));
                continue;
            }

            IntegrityMismatchFlags flags = IntegrityMismatchFlags.None;
            if (!string.Equals(hostPair.Digest.DefName, clientDigest.DefName, StringComparison.Ordinal) ||
                hostPair.Digest.IsPawn != clientDigest.IsPawn)
            {
                flags |= IntegrityMismatchFlags.DefMismatch;
            }
            else
            {
                if (hostPair.Digest.HoldingHash != clientDigest.HoldingHash)
                    flags |= IntegrityMismatchFlags.PawnHoldingDrift;
                if (hostPair.Digest.HealthHash != clientDigest.HealthHash)
                    flags |= IntegrityMismatchFlags.PawnHealthDrift;
                if (hostPair.Digest.CompValueHash != clientDigest.CompValueHash)
                    flags |= IntegrityMismatchFlags.ComponentValueDrift;
                if (hostPair.Digest.ReferenceHash != clientDigest.ReferenceHash)
                    flags |= IntegrityMismatchFlags.ReferenceDrift;
            }

            if (flags != IntegrityMismatchFlags.None)
                diffs.Add(new EntityIntegrityDiff(
                    thingId,
                    hostPair.Digest.DefName,
                    flags,
                    hostPair.Thing,
                    hostPair.Digest.CompValueHash,
                    clientDigest.CompValueHash));
        }

        // 2. Check for orphan extra ghost entities on Client that do not exist on Host
        foreach (var (clientThingId, clientDigest) in clientById)
        {
            if (hostEntities.ContainsKey(clientThingId))
                continue;
            if (GetEntityMutationSeq(report.MapId, clientThingId) > report.AppliedStateSeq)
            {
                SkippedInFlightEntities++;
                continue;
            }
            // Verify a Pawn didn't merely walk into an adjacent sector on Host; for non-Pawn static entities
            // (buildings and ground items), cross-sector displacement is real position drift that must be relocated.
            if (EntityLookup.FindThingOnMap(hostMap, clientThingId) is { Spawned: true } hostElsewhere)
            {
                if (isPeerAsymmetric && IsHostEntityDegradedForPeer(peerId, hostElsewhere))
                    continue;
                if (hostElsewhere is Pawn)
                    continue;
                string hostDef = hostElsewhere.def?.defName ?? hostElsewhere.GetType().Name;
                IntegrityMismatchFlags crossFlags =
                    string.Equals(hostDef, clientDigest.DefName, StringComparison.Ordinal) && !clientDigest.IsPawn
                        ? IntegrityMismatchFlags.ComponentValueDrift
                        : IntegrityMismatchFlags.DefMismatch;
                diffs.Add(new EntityIntegrityDiff(clientThingId, hostDef, crossFlags, hostElsewhere));
                continue;
            }

            diffs.Add(new EntityIntegrityDiff(clientThingId, clientDigest.DefName, IntegrityMismatchFlags.ExtraGhostOnClient, null));
        }

        diffs.Sort(static (a, b) => a.ThingId.CompareTo(b.ThingId));
        MismatchesDetected += diffs.Count;
        if (diffs.Count == 0)
        {
            if (_consecutiveCleanEvaluations < 10_000)
                _consecutiveCleanEvaluations++;
        }
        else
        {
            _consecutiveCleanEvaluations = 0;
        }
        var status = diffs.Count == 0 ? DigestReportEvaluationStatus.ValidMatch : DigestReportEvaluationStatus.ValidWithDiffs;
        return new DigestReportEvaluationResult(status, diffs);
    }

    private static bool IsHostEntityDegradedForPeer(int peerId, Thing? thing)
    {
        if (peerId <= 0 || thing == null) return false;
        if (thing.def != null && Commands.MirrorPartialStateGuard.ClassifyDefOnHost(peerId, thing.def) != Mirror.DefDegradationReason.None)
            return true;
        return Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(peerId, thing.GetType()) != Mirror.DefDegradationReason.None;
    }

    internal static EntityIntegrityDigest BuildEntityDigestForPeer(Thing thing, int peerId)
    {
        string defName = thing.def?.defName ?? thing.GetType().Name;
        if (thing is Pawn pawn)
        {
            ulong hold = ComputePawnHoldingHash(pawn, peerId);
            ulong health = ComputePawnHealthHash(pawn, peerId);
            ComputeThingCompHashes(pawn, nonCoreOnly: true, out ulong compVal, out ulong compRef, peerId);
            return new EntityIntegrityDigest(pawn.thingIDNumber, defName, true, hold, health, compVal, compRef);
        }

        ComputeThingCompHashes(thing, nonCoreOnly: false, out ulong bCompVal, out ulong bCompRef, peerId);
        MixStaticNonPawnIntrinsicState(thing, ref bCompVal);
        MixBuildingDirectReferences(thing, ref bCompRef, peerId);
        return new EntityIntegrityDigest(thing.thingIDNumber, defName, false, 0UL, 0UL, bCompVal, bCompRef);
    }

    public void TickHostProbes(
        long nowMs,
        long hostEpoch,
        long worldRevision,
        long currentStateSeq,
        IReadOnlyList<AuthenticatedPeer> readyPeers,
        Func<int, PacketType, byte[], bool> sendToPeer)
    {
        bool forceAll = _forceImmediateAllSectorsProbe &&
                        (_lastForcedAllSectorsProbeMs == 0 || nowMs - _lastForcedAllSectorsProbeMs >= MinForcedAllSectorsProbeIntervalMs);
        var maps = Current.Game?.Maps;
        int liveMapCount = maps?.Count ?? 0;
        bool inCleanSteadyState =
            _consecutiveCleanEvaluations >= SectorCount * Math.Max(1, liveMapCount) &&
            (_lastAuthoritativeMutationAtMs <= 0 || nowMs < _lastAuthoritativeMutationAtMs || nowMs - _lastAuthoritativeMutationAtMs >= MutationFastProbeWindowMs);
        long effectiveProbeIntervalMs = inCleanSteadyState
            ? SteadyCleanSectorProbeIntervalMs
            : DefaultSectorProbeIntervalMs;
        if (readyPeers.Count == 0 || (!forceAll && nowMs - _lastHostProbeMs < effectiveProbeIntervalMs))
            return;
        if (maps == null || maps.Count == 0)
            return;

        if (nowMs - _lastHostMaintenanceMs >= DigestChunkTimeoutMs)
        {
            _lastHostMaintenanceMs = nowMs;
            _steadyDigestReassembler.CollectExpiredPeers(nowMs);
            TargetedIntegrityRepairer.Shared.PruneStaleEntries(nowMs, maps);
        }

        Map? map = null;
        int mapCount = maps.Count;
        int startIdx = ((_hostMapProbeCursor % mapCount) + mapCount) % mapCount;
        for (int offset = 0; offset < mapCount; offset++)
        {
            int idx = (startIdx + offset) % mapCount;
            if (maps[idx] is { Disposed: false } candidate)
            {
                map = candidate;
                _hostMapProbeCursor = (idx + 1) % mapCount;
                break;
            }
        }
        if (map == null)
            return;

        _lastHostProbeMs = nowMs;
        int probeSector;
        if (forceAll)
        {
            _forceImmediateAllSectorsProbe = false;
            _lastForcedAllSectorsProbeMs = nowMs;
            probeSector = AllSectorsIndex;
        }
        else
        {
            int cursor = _hostSectorCursorByMap.TryGetValue(map.uniqueID, out int prev) ? prev : 0;
            _hostSectorCursorByMap[map.uniqueID] = (cursor + 1) % SectorCount;
            probeSector = cursor;
        }

        var probe = new SectorProbeRequest(hostEpoch, worldRevision, map.uniqueID, probeSector, currentStateSeq, IsReverify: false);
        byte[] wire = EncodeProbeRequest(probe);
        for (int i = 0; i < readyPeers.Count; i++)
        {
            if (sendToPeer(readyPeers[i].PeerId, PacketType.StateIntegritySync, wire))
            {
                ProbesSent++;
                TotalWireBytes += wire.Length;
            }
        }
    }

    public bool SendStateIntegrityDigestReport(
        SectorDigestReport report,
        Func<PacketType, byte[], bool> sendToHost)
    {
        int entityCount = report.Entities?.Count ?? 0;
        if (entityCount <= MaxEntitiesPerDigestPage)
        {
            byte[] singleWire = EncodeDigestReport(report);
            if (singleWire.Length <= MaxDigestPageWireBytes)
            {
                if (sendToHost(PacketType.StateIntegritySync, singleWire))
                {
                    TotalWireBytes += singleWire.Length;
                    return true;
                }
                return false;
            }
        }

        long roundId = Interlocked.Increment(ref _steadyReportRoundSeq);
        var chunks = PartitionDigestReportIntoChunks(report, roundId);
        for (int i = 0; i < chunks.Count; i++)
        {
            byte[] chunkWire = EncodeDigestReportChunk(chunks[i]);
            if (!sendToHost(PacketType.StateIntegritySync, chunkWire))
                return false;
            TotalWireBytes += chunkWire.Length;
        }
        return true;
    }

    public DigestChunkAssemblyStatus TryReceiveSteadyDigestReportOrChunk(
        int peerId,
        ReadOnlySpan<byte> payload,
        long nowMs,
        out SectorDigestReport? completedReport,
        out string failureReason)
    {
        completedReport = null;
        failureReason = string.Empty;
        if (!TryPeekWireKind(payload, out var kind))
        {
            failureReason = "Invalid wire kind";
            return DigestChunkAssemblyStatus.Rejected;
        }

        if (kind == StateIntegrityWireKind.DigestReport)
        {
            if (TryDecodeDigestReport(payload, out completedReport) && completedReport != null)
                return DigestChunkAssemblyStatus.Complete;
            failureReason = "Failed to decode DigestReport";
            return DigestChunkAssemblyStatus.Rejected;
        }

        if (kind == StateIntegrityWireKind.DigestReportChunk)
        {
            if (!TryDecodeDigestReportChunk(payload, out var chunk) || chunk == null)
            {
                _steadyDigestReassembler.ResetPeer(peerId);
                failureReason = "Failed to decode DigestReportChunk";
                return DigestChunkAssemblyStatus.Rejected;
            }
            return _steadyDigestReassembler.AddChunk(peerId, chunk, payload.Length, nowMs, out completedReport, out failureReason);
        }

        failureReason = $"Unexpected wire kind {kind}";
        return DigestChunkAssemblyStatus.Rejected;
    }

    public bool HandleClientProbeOrDeferred(
        SectorProbeRequest? incoming,
        long nowMs,
        long clientWorldRevision,
        long clientAppliedStateSeq,
        Func<int, bool>? isInspectSuppressed,
        Func<PacketType, byte[], bool> sendToHost)
    {
        LastCompletedClientProbe = null;
        if (incoming != null)
        {
            bool preserveWaitingAllSectors =
                _clientDeferredProbe is { SectorIndex: AllSectorsIndex } waitingAll &&
                waitingAll.WorldRevision == clientWorldRevision &&
                nowMs - _clientDeferredAtMs <= MaxDeferredProbeWaitMs &&
                incoming.SectorIndex != AllSectorsIndex;
            if (!preserveWaitingAllSectors)
            {
                _clientDeferredProbe = incoming;
                _clientDeferredAtMs = nowMs;
            }
        }

        if (_clientDeferredProbe is not { } probe)
            return false;

        if (probe.WorldRevision != clientWorldRevision)
        {
            _clientDeferredProbe = null;
            return false;
        }

        if (clientAppliedStateSeq < probe.RequiredStateSeq)
        {
            if (nowMs - _clientDeferredAtMs > MaxDeferredProbeWaitMs)
                _clientDeferredProbe = null;
            else if (incoming != null)
                DeferredInFlightProbes++;
            return false;
        }

        _clientDeferredProbe = null;
        var map = EntityLookup.FindMap(probe.MapId);
        if (map == null || map.Disposed)
            return false;

        var suppressed = _scratchSuppressed ??= new HashSet<int>();
        suppressed.Clear();
        var digests = _scratchDigests ??= new List<EntityIntegrityDigest>();
        digests.Clear();
        bool sent;
        try
        {
            CaptureSectorDigestsInto(map, probe.SectorIndex, digests, isInspectSuppressed, suppressed);
            var report = new SectorDigestReport(
                probe.HostEpoch,
                clientWorldRevision,
                probe.MapId,
                probe.SectorIndex,
                clientAppliedStateSeq,
                probe.IsReverify,
                digests,
                suppressed);
            sent = SendStateIntegrityDigestReport(report, sendToHost);
        }
        finally
        {
            digests.Clear();
            suppressed.Clear();
        }
        if (sent)
            LastCompletedClientProbe = probe;
        return sent;
    }

    // ==================== Hashing Helpers ====================

    private static void Mix(ref ulong h, ulong v) => SyncHash.Mix(ref h, v);

    private static void MixString(ref ulong h, string? s) => SyncHash.MixStringOrZero(ref h, s);

    private static ulong ComputePawnHoldingHash(Pawn pawn, int filterForPeerId = 0)
    {
        ulong h = FnvOffset;
        MixThingList(ref h, pawn.inventory?.innerContainer, filterForPeerId, depth: 0, includeChildComps: true);
        MixThingList(ref h, pawn.equipment?.AllEquipmentListForReading, filterForPeerId, depth: 0, includeChildComps: true);
        MixThingList(ref h, pawn.apparel?.WornApparel, filterForPeerId, depth: 0, includeChildComps: true);
        var carried = pawn.carryTracker?.CarriedThing;
        if (carried != null && !(filterForPeerId > 0 && IsHostEntityDegradedForPeer(filterForPeerId, carried)))
        {
            Mix(ref h, (ulong)carried.thingIDNumber);
            MixString(ref h, carried.def?.defName);
            Mix(ref h, (ulong)carried.stackCount);
            int carriedHp = carried.def?.useHitPoints == true ? Math.Max(0, carried.HitPoints) : -1;
            Mix(ref h, (ulong)(uint)(carriedHp + 1));
            if (carried is ThingWithComps { AllComps.Count: > 0 })
            {
                ComputeThingCompHashesCore(carried, nonCoreOnly: false, out ulong cVal, out ulong cRef, filterForPeerId, depth: 1);
                Mix(ref h, cVal);
                Mix(ref h, cRef);
            }
        }
        else
        {
            Mix(ref h, 0xFF00FFUL);
        }
        return h;
    }

    private static void MixThingList(ref ulong h, IEnumerable<Thing>? items, int filterForPeerId = 0, int depth = 0, bool includeChildComps = false)
    {
        if (items == null)
        {
            Mix(ref h, 0);
            return;
        }
        var sorted = depth == 0
            ? (_scratchThingList ??= new List<(int Id, string Def, int Count, int Hp, ulong CompVal, ulong CompRef)>())
            : new List<(int Id, string Def, int Count, int Hp, ulong CompVal, ulong CompRef)>();
        sorted.Clear();
        try
        {
            foreach (var item in items)
            {
                if (item == null) continue;
                if (filterForPeerId > 0 && IsHostEntityDegradedForPeer(filterForPeerId, item))
                    continue;
                int hp = item.def?.useHitPoints == true ? Math.Max(0, item.HitPoints) : -1;
                ulong itemVal = 0UL;
                ulong itemRef = 0UL;
                // Reference edges (IThingHolder, Bed owners, LinkedFacilities, AssignedPawns) must hash
                // structural identity (Id, Def, Count, Hp) for Pawns, never recursively mixing a Pawn's
                // non-core mod comp values (e.g. CompRunAndGun._disabled on a Pawn inside
                // AncientCryptosleepCasket or Corpse) into the parent's structural ReferenceHash.
                // Direct Pawn holding lists (inventory/equipment/apparel) and non-Pawn stored items
                // keep full child comp hashing so deep container item drift (SelfHealOpt04) is still caught.
                if ((includeChildComps || item is not Pawn) && depth < 3 && item is ThingWithComps { AllComps.Count: > 0 })
                {
                    ComputeThingCompHashesCore(item, nonCoreOnly: false, out itemVal, out itemRef, filterForPeerId, depth + 1);
                }
                sorted.Add((item.thingIDNumber, item.def?.defName ?? string.Empty, item.stackCount, hp, itemVal, itemRef));
            }
            sorted.Sort(static (a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : string.CompareOrdinal(a.Def, b.Def));
            Mix(ref h, (ulong)sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                Mix(ref h, (ulong)sorted[i].Id);
                MixString(ref h, sorted[i].Def);
                Mix(ref h, (ulong)sorted[i].Count);
                Mix(ref h, (ulong)(uint)(sorted[i].Hp + 1));
                Mix(ref h, sorted[i].CompVal);
                Mix(ref h, sorted[i].CompRef);
            }
        }
        finally
        {
            sorted.Clear();
        }
    }

    private static ulong ComputePawnHealthHash(Pawn pawn, int filterForPeerId = 0)
    {
        ulong h = FnvOffset;
        Mix(ref h, pawn.Dead ? 1UL : 0UL);
        Mix(ref h, pawn.Downed ? 1UL : 0UL);
        var hediffs = pawn.health?.hediffSet?.hediffs;
        if (hediffs == null || hediffs.Count == 0)
        {
            Mix(ref h, 0);
            return h;
        }

        var playerFaction = Current.Game?.World?.factionManager?.OfPlayer;
        bool isBackgroundNonPlayerPawn =
            playerFaction != null &&
            pawn.Faction != playerFaction &&
            !pawn.IsColonist &&
            !pawn.IsPrisonerOfColony &&
            !pawn.IsSlaveOfColony &&
            pawn.HostFaction != playerFaction;

        var entries = _scratchHealthList ??= new List<(int LoadId, string Def, int PartIdx, int QuantizedSev)>();
        entries.Clear();
        bool filterClientAsym = filterForPeerId == 0 &&
                                Mirror.MirrorWorldBootstrap.IsCurrentGameMirror &&
                                Mirror.MirrorCompatibilityRegistry.IsClientCompatibilityActive;
        try
        {
            for (int i = 0; i < hediffs.Count; i++)
            {
                var hd = hediffs[i];
                if (hd == null) continue;
                if (filterForPeerId > 0 &&
                    ((hd.def != null && Commands.MirrorPartialStateGuard.ClassifyDefOnHost(filterForPeerId, hd.def) != Mirror.DefDegradationReason.None) ||
                     Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(filterForPeerId, hd.GetType()) != Mirror.DefDegradationReason.None))
                {
                    continue;
                }
                if (filterClientAsym &&
                    ((hd.def != null && Commands.MirrorPartialStateGuard.ClassifyDefOnClient(hd.def) != Mirror.DefDegradationReason.None) ||
                     Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnClient(hd.GetType()) != Mirror.DefDegradationReason.None))
                {
                    continue;
                }

                // Background wildlife/insects tick continuous Hediff.Severity on Host between passive refreshes;
                // track structural Hediff identity + stage transitions for them, and 0.1-quantized severity for colony pawns.
                int qSev = isBackgroundNonPlayerPawn
                    ? hd.CurStageIndex
                    : (int)MathF.Round(Math.Clamp(hd.Severity, -1000f, 10000f) * 10f);
                entries.Add((hd.loadID, hd.def?.defName ?? string.Empty, hd.Part?.Index ?? -1, qSev));
            }
            entries.Sort(static (a, b) => a.LoadId != b.LoadId ? a.LoadId.CompareTo(b.LoadId) : string.CompareOrdinal(a.Def, b.Def));
            Mix(ref h, (ulong)entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                Mix(ref h, (ulong)entries[i].LoadId);
                MixString(ref h, entries[i].Def);
                Mix(ref h, (ulong)(entries[i].PartIdx + 2));
                Mix(ref h, (ulong)entries[i].QuantizedSev);
            }
        }
        finally
        {
            entries.Clear();
        }
        return h;
    }

    private static void ComputeThingCompHashes(Thing thing, bool nonCoreOnly, out ulong valHash, out ulong refHash, int filterForPeerId = 0) =>
        ComputeThingCompHashesCore(thing, nonCoreOnly, out valHash, out refHash, filterForPeerId, depth: 0);

    private static void ComputeThingCompHashesCore(
        Thing thing,
        bool nonCoreOnly,
        out ulong valHash,
        out ulong refHash,
        int filterForPeerId,
        int depth)
    {
        valHash = FnvOffset;
        refHash = FnvOffset;
        if (thing is not ThingWithComps { AllComps: { Count: > 0 } comps })
            return;

        bool filterClientAsym = filterForPeerId == 0 &&
                                Mirror.MirrorWorldBootstrap.IsCurrentGameMirror &&
                                Mirror.MirrorCompatibilityRegistry.IsClientCompatibilityActive;
        for (int i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            if (comp == null) continue;
            Type ct = comp.GetType();
            if (nonCoreOnly && !ThingScribeSerializer.IsNonCoreModType(ct))
                continue;
            if (filterForPeerId > 0 && Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnHost(filterForPeerId, ct) != Mirror.DefDegradationReason.None)
                continue;
            if (filterClientAsym && Commands.MirrorPartialStateGuard.ClassifyRuntimeTypeOnClient(ct) != Mirror.DefDegradationReason.None)
                continue;
            if (IsDynamicallyInjectedNonDefComp(thing, comp, ct))
                continue;

            ulong compVal = FnvOffset;
            ulong compRef = FnvOffset;
            bool hasVal = false;
            bool hasRef = false;

            if (comp is CompAffectedByFacilities af && af.LinkedFacilitiesListForReading is { } linked)
            {
                MixThingList(ref compRef, linked, filterForPeerId, depth);
                hasRef = true;
            }
            if (comp is CompAssignableToPawn ap && ap.AssignedPawnsForReading is { } assigned)
            {
                MixThingList(ref compRef, assigned, filterForPeerId, depth);
                hasRef = true;
            }
            if (comp is IThingHolder holder && depth < 3)
            {
                ThingOwner? held = null;
                try { held = holder.GetDirectlyHeldThings(); } catch { }
                MixThingList(ref compRef, held, filterForPeerId, depth);
                hasRef = true;
            }

            if (!TryMixCanonicalCoreCompDigest(comp, ref compVal, ref compRef, ref hasVal, ref hasRef))
            {
                var fields = GetDigestFields(ct);
                for (int f = 0; f < fields.Length; f++)
                {
                    var fi = fields[f];
                    object? raw;
                    try { raw = fi.GetValue(comp); }
                    catch { continue; }
                    MixFieldValueOrRef(fi.Name, fi.FieldType, raw, ref compVal, ref compRef, ref hasVal, ref hasRef);
                }
            }

            if (hasVal || hasRef)
            {
                string key = ComponentIdentity.Key(comp);
                if (hasVal)
                {
                    MixString(ref valHash, key);
                    Mix(ref valHash, compVal);
                }
                if (hasRef)
                {
                    MixString(ref refHash, key);
                    Mix(ref refHash, compRef);
                }
            }
        }
    }

    private static bool IsDynamicallyInjectedNonDefComp(Thing thing, ThingComp comp, Type compType)
    {
        // Items and buildings instantiate their canonical ThingComps strictly from ThingDef.comps during InitializeComps().
        // Mods such as DubsPaintShop (CustCol) or MVCF lazily append extra ThingComps to AllComps on demand when rendered
        // or equipped on one side only; ThingWithComps.ExposeData() cannot create absent non-def comps on Client.
        if (thing is Pawn || thing.def == null)
            return false;
        if (thing.def.comps is not { Count: > 0 } defComps)
            return PlayDataLoader.Loaded && thing.def.modContentPack != null;

        for (int i = 0; i < defComps.Count; i++)
        {
            var props = defComps[i];
            if (props == null) continue;
            if (ReferenceEquals(comp.props, props))
                return false;
            var declaredClass = props.compClass;
            if (declaredClass != null &&
                (declaredClass == compType || declaredClass.IsAssignableFrom(compType) || compType.IsAssignableFrom(declaredClass)))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryMixCanonicalCoreCompDigest(
        ThingComp comp,
        ref ulong valHash,
        ref ulong refHash,
        ref bool hasVal,
        ref bool hasRef)
    {
        switch (comp)
        {
            case CompRefuelable refuel:
                MixQuantizedRefuelableState(
                    refuel.allowAutoRefuel,
                    refuel.Fuel,
                    refuel.props != null,
                    refuel.props != null ? refuel.TargetFuelLevel : 0f,
                    ref valHash);
                hasVal = true;
                return true;

            case CompPowerBattery battery:
                Mix(ref valHash, (ulong)(int)(battery.StoredEnergy / 10f));
                hasVal = true;
                return true;

            case CompTempControl tempControl:
                Mix(ref valHash, (ulong)(int)MathF.Round(tempControl.targetTemperature));
                hasVal = true;
                return true;

            case CompPowerTrader powerTrader:
                Mix(ref valHash, powerTrader.PowerOn ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompFlickable flickable:
                Mix(ref valHash, flickable.SwitchIsOn ? 1UL : 0UL);
                Mix(ref valHash, flickable.WantsFlick() ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompBreakdownable breakdownable:
                Mix(ref valHash, breakdownable.BrokenDown ? 1UL : 0UL);
                hasVal = true;
                return true;

            case CompGlower glower:
                if (glower.parent != null && glower.props != null)
                {
                    Mix(ref valHash, glower.Glows ? 1UL : 0UL);
                    ColorInt gc = glower.GlowColor;
                    uint packed = (uint)(gc.r & 0xFF) | ((uint)(gc.g & 0xFF) << 8) | ((uint)(gc.b & 0xFF) << 16) | ((uint)(gc.a & 0xFF) << 24);
                    Mix(ref valHash, packed);
                    Mix(ref valHash, (ulong)(int)MathF.Round(glower.GlowRadius * 20f));
                    hasVal = true;
                }
                return true;

            case CompStyleable styleable:
                // Exclude local fog-of-war UI discovery flag (everSeenByPlayer); track styleDef and SourcePrecept reference.
                MixString(ref valHash, styleable.styleDef?.defName ?? string.Empty);
                hasVal = true;
                if (styleable.SourcePrecept is { } precept)
                {
                    string id = string.Empty;
                    try { id = precept.GetUniqueLoadID() ?? string.Empty; } catch { }
                    MixString(ref refHash, id);
                }
                else
                {
                    Mix(ref refHash, 0xDEADBEEFUL);
                }
                hasRef = true;
                return true;

            case CompRottable rottable:
                Mix(ref valHash, (ulong)Convert.ToInt64(rottable.Stage));
                hasVal = true;
                return true;

            default:
                return false;
        }
    }

    internal static void MixQuantizedRefuelableState(
        bool allowAutoRefuel,
        float fuel,
        bool hasProps,
        float targetFuelLevel,
        ref ulong valHash)
    {
        // Align strictly with MirrorSyncPatches.ShouldPublishFuelConsumptionDelta (1.0-unit integer fuel bucket + >0 transition)
        Mix(ref valHash, allowAutoRefuel ? 1UL : 0UL);
        Mix(ref valHash, fuel > 0f ? 1UL : 0UL);
        Mix(ref valHash, (ulong)Math.Max(0, (int)MathF.Floor(fuel)));
        if (hasProps)
            Mix(ref valHash, (ulong)(int)MathF.Round(targetFuelLevel * 4f));
    }

    private static void MixBuildingDirectReferences(Thing thing, ref ulong refHash, int filterForPeerId = 0)
    {
        if (thing is Building_Bed bed && bed.OwnersForReading is { } owners)
            MixThingList(ref refHash, owners, filterForPeerId);
        if (thing is IThingHolder holder)
        {
            ThingOwner? held = null;
            try { held = holder.GetDirectlyHeldThings(); } catch { }
            MixThingList(ref refHash, held, filterForPeerId);
        }
    }

    private static void MixFieldValueOrRef(
        string fieldName,
        Type declaredType,
        object? val,
        ref ulong valHash,
        ref ulong refHash,
        ref bool hasVal,
        ref bool hasRef)
    {
        if (val is Thing t)
        {
            MixString(ref refHash, fieldName);
            Mix(ref refHash, (ulong)(t.Destroyed ? -2 : t.thingIDNumber));
            hasRef = true;
            return;
        }
        if (val is ILoadReferenceable lr && val is not Def)
        {
            MixString(ref refHash, fieldName);
            string id = string.Empty;
            try { id = lr.GetUniqueLoadID() ?? string.Empty; } catch { }
            MixString(ref refHash, id);
            hasRef = true;
            return;
        }
        if (typeof(Thing).IsAssignableFrom(declaredType) ||
            (typeof(ILoadReferenceable).IsAssignableFrom(declaredType) && !typeof(Def).IsAssignableFrom(declaredType)))
        {
            MixString(ref refHash, fieldName);
            Mix(ref refHash, 0xDEADBEEFUL); // null reference in reference-typed field
            hasRef = true;
            return;
        }

        if (typeof(IList).IsAssignableFrom(declaredType))
        {
            bool listHasRefElem =
                declaredType.IsGenericType &&
                declaredType.GetGenericArguments() is { Length: 1 } ga &&
                (typeof(Thing).IsAssignableFrom(ga[0]) ||
                 (typeof(ILoadReferenceable).IsAssignableFrom(ga[0]) && !typeof(Def).IsAssignableFrom(ga[0])));
            if (val == null)
            {
                if (listHasRefElem)
                {
                    MixString(ref refHash, fieldName);
                    Mix(ref refHash, 0UL);
                    hasRef = true;
                }
                else
                {
                    MixString(ref valHash, fieldName);
                    Mix(ref valHash, 0UL);
                    hasVal = true;
                }
                return;
            }
            if (val is IList list && list.Count <= 64)
            {
                if (listHasRefElem)
                {
                    MixString(ref refHash, fieldName);
                    Mix(ref refHash, (ulong)list.Count);
                    hasRef = true;
                }
                else
                {
                    MixString(ref valHash, fieldName);
                    Mix(ref valHash, (ulong)list.Count);
                    hasVal = true;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Thing lt)
                    {
                        MixString(ref refHash, fieldName);
                        Mix(ref refHash, (ulong)(lt.Destroyed ? -2 : lt.thingIDNumber));
                        hasRef = true;
                    }
                    else if (list[i] is ILoadReferenceable llr && list[i] is not Def)
                    {
                        MixString(ref refHash, fieldName);
                        string refId = string.Empty;
                        try { refId = llr.GetUniqueLoadID() ?? string.Empty; } catch { }
                        MixString(ref refHash, refId);
                        hasRef = true;
                    }
                    else if (list[i] is Def ld)
                    {
                        MixString(ref valHash, fieldName);
                        MixString(ref valHash, ld.defName);
                        hasVal = true;
                    }
                    else if (list[i] is int li)
                    {
                        Mix(ref valHash, (ulong)li);
                        hasVal = true;
                    }
                    else if (list[i] is string ls)
                    {
                        MixString(ref valHash, ls);
                        hasVal = true;
                    }
                }
            }
            return;
        }

        switch (val)
        {
            case null:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, 0);
                hasVal = true;
                break;
            case bool b:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, b ? 1UL : 0UL);
                hasVal = true;
                break;
            case int iv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)iv);
                hasVal = true;
                break;
            case long lv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)lv);
                hasVal = true;
                break;
            case float fv:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)(int)MathF.Round(Math.Clamp(fv, -1_000_000f, 1_000_000f) * 100f));
                hasVal = true;
                break;
            case string sv:
                MixString(ref valHash, fieldName);
                MixString(ref valHash, sv);
                hasVal = true;
                break;
            case Def def:
                MixString(ref valHash, fieldName);
                MixString(ref valHash, def.defName);
                hasVal = true;
                break;
            case Enum ev:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)Convert.ToInt64(ev));
                hasVal = true;
                break;
            case IntVec3 cell:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)((cell.x * 397) ^ cell.z));
                hasVal = true;
                break;
            case IntRange range:
                MixString(ref valHash, fieldName);
                Mix(ref valHash, (ulong)range.min);
                Mix(ref valHash, (ulong)range.max);
                hasVal = true;
                break;
        }
    }

    private static FieldInfo[] GetDigestFields(Type compType)
    {
        lock (FieldCacheGate)
        {
            if (CompDigestFieldsCache.TryGetValue(compType, out var cached))
                return cached;

            // 1. Visual render-node comps (e.g. Facial Animation / skeletal rig comps) are locally driven
            //    on Mirror Client by ClientAnimationDriver and carry pure presentation state.
            // 2. Any ThingComp that never overrides PostExposeData() has zero Scribe-persisted fields,
            //    so RefreshInPlace via Scribe XML can never converge runtime-only cache fields on it.
            if (ClientAnimationDriver.IsVisualRenderNodeTickCompType(compType) ||
                !OverridesPostExposeData(compType))
            {
                var empty = Array.Empty<FieldInfo>();
                CompDigestFieldsCache[compType] = empty;
                return empty;
            }

            bool hasExactScribeSet = TryCollectPostExposeDataFields(compType, out var scribeFieldTokens);
            HashSet<(Module Module, int MetadataToken)>? tickAccumulatorTokens = CollectTickMutatedNumericFields(compType);
            HashSet<(Module Module, int MetadataToken)>? postLoadClobberedTokens = CollectPostLoadHelperOverwrittenValueFields(compType);

            var list = new List<FieldInfo>();
            for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
            {
                var fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.IsStatic || f.IsInitOnly || IsExcludedVisualOrLocalUiField(f))
                        continue;
                    if (hasExactScribeSet && !scribeFieldTokens.Contains((f.Module, f.MetadataToken)))
                    {
                        Interlocked.Increment(ref _unpersistedRuntimeFieldsExcluded);
                        continue;
                    }
                    if (tickAccumulatorTokens != null && tickAccumulatorTokens.Contains((f.Module, f.MetadataToken)))
                    {
                        Interlocked.Increment(ref _tickAccumulatorFieldsExcluded);
                        continue;
                    }
                    if (f.FieldType.IsValueType &&
                        postLoadClobberedTokens != null &&
                        postLoadClobberedTokens.Contains((f.Module, f.MetadataToken)))
                    {
                        Interlocked.Increment(ref _unpersistedRuntimeFieldsExcluded);
                        continue;
                    }
                    list.Add(f);
                }
            }
            list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            var arr = list.ToArray();
            CompDigestFieldsCache[compType] = arr;
            CompDigestUsedFallbackCache[compType] = !hasExactScribeSet;
            return arr;
        }
    }

    private static readonly (string Name, Type[] Params)[] CompTickEntryPoints =
    [
        ("CompTick", Type.EmptyTypes),
        ("CompTickRare", Type.EmptyTypes),
        ("CompTickLong", Type.EmptyTypes),
        ("CompTickInterval", [typeof(int)])
    ];

    private static HashSet<(Module Module, int MetadataToken)>? CollectTickMutatedNumericFields(Type compType)
    {
        HashSet<(Module Module, int MetadataToken)>? mutated = null;
        HashSet<MethodBase>? visited = null;

        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            for (int i = 0; i < CompTickEntryPoints.Length; i++)
            {
                var ep = CompTickEntryPoints[i];
                var m = cur.GetMethod(
                    ep.Name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    binder: null,
                    types: ep.Params,
                    modifiers: null);
                if (m == null)
                    continue;
                visited ??= new HashSet<MethodBase>();
                mutated ??= new HashSet<(Module, int)>();
                ScanTickMethodIlForNumericWrites(compType, m, visited, mutated, depth: 0);
            }
        }
        return mutated;
    }

    private static void ScanTickMethodIlForNumericWrites(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> mutatedNumericTokens,
        int depth)
    {
        if (depth > 3 || !visited.Add(method))
            return;

        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return; }
        if (il == null || il.Length == 0)
            return;

        Module module = method.Module;
        Type[] typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;

        int pos = 0;
        while (pos < il.Length)
        {
            OpCode op;
            byte code = il[pos++];
            if (code == 0xFE)
            {
                if (pos >= il.Length) break;
                op = MultiByteOpCodes[il[pos++]];
            }
            else
            {
                op = SingleByteOpCodes[code];
            }

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    pos += 1;
                    break;
                case OperandType.InlineVar:
                    pos += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    pos += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (pos + 4 > il.Length) return;
                    int count = BitConverter.ToInt32(il, pos);
                    pos += 4 + Math.Max(0, count) * 4;
                    break;
                case OperandType.InlineField:
                    if (pos + 4 > il.Length) return;
                    int fToken = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    if (op == OpCodes.Stfld || op == OpCodes.Ldflda)
                    {
                        try
                        {
                            var rf = module.ResolveField(fToken, typeArgs, methodArgs);
                            if (rf is { IsStatic: false, DeclaringType: { } fDecl } &&
                                fDecl != typeof(ThingComp) &&
                                fDecl.IsAssignableFrom(rootCompType) &&
                                IsContinuousNumericAccumulatorType(rf.FieldType))
                            {
                                mutatedNumericTokens.Add((rf.Module, rf.MetadataToken));
                            }
                        }
                        catch { }
                    }
                    break;
                case OperandType.InlineMethod:
                    if (pos + 4 > il.Length) return;
                    int mToken = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    try
                    {
                        var callee = module.ResolveMethod(mToken, typeArgs, methodArgs);
                        if (callee?.DeclaringType is { } cDecl &&
                            cDecl != typeof(ThingComp) &&
                            cDecl != typeof(object) &&
                            (cDecl.IsAssignableFrom(rootCompType) ||
                             (cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootCompType))))
                        {
                            ScanTickMethodIlForNumericWrites(rootCompType, callee, visited, mutatedNumericTokens, depth + 1);
                        }
                    }
                    catch { }
                    break;
                default:
                    pos += 4;
                    break;
            }
        }
    }

    private static bool IsContinuousNumericAccumulatorType(Type fieldType) =>
        fieldType == typeof(float) ||
        fieldType == typeof(double) ||
        fieldType == typeof(int) ||
        fieldType == typeof(long);

    private static HashSet<(Module Module, int MetadataToken)>? CollectPostLoadHelperOverwrittenValueFields(Type compType)
    {
        HashSet<(Module Module, int MetadataToken)>? clobbered = null;
        var visitedRoot = new HashSet<MethodBase>();
        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "PostExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;
            CollectPostLoadHelperStfldFromExposeIl(compType, method, visitedRoot, ref clobbered, depth: 0);
        }
        return clobbered;
    }

    private static void CollectPostLoadHelperStfldFromExposeIl(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        ref HashSet<(Module Module, int MetadataToken)>? clobbered,
        int depth)
    {
        if (depth > 4 || !visited.Add(method))
            return;
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return; }
        if (il == null || il.Length == 0 || !TryDecodeIlWithOperands(il, out var ops))
            return;

        HashSet<(Module Module, int MetadataToken)>? seenLdflda = null;
        for (int i = 0; i < ops.Count; i++)
        {
            var ins = ops[i];
            if (ins.OpCode == OpCodes.Ldflda)
            {
                if (TryResolveIlMember(method, ins.IntOperand, out var lMember) &&
                    lMember is FieldInfo { IsStatic: false } lfi)
                {
                    seenLdflda ??= new HashSet<(Module, int)>();
                    seenLdflda.Add((lfi.Module, lfi.MetadataToken));
                }
                continue;
            }
            if (ins.OpCode == OpCodes.Stfld)
            {
                // Save-time derived snapshot fields (e.g. CompManaCast: if (Scribe.mode == Saving) { if (Mana >= MaxMana) return; manaAt = Mana; } Scribe_Values.Look(ref manaAt, "moMana", float.MaxValue))
                // overwrite their backing field via Stfld BEFORE Scribe_Values.Look(ref field) (Ldflda). When Saving early-returns at full/default state,
                // Host retains stale pre-save backing cache while LoadingVars loads defaultValue. Post-load clamping (Ldflda first, Stfld after) is unaffected.
                if (TryResolveIlMember(method, ins.IntOperand, out var sMember) &&
                    sMember is FieldInfo { IsStatic: false, FieldType.IsValueType: true, DeclaringType: { } sDecl } sfi &&
                    sDecl != typeof(ThingComp) &&
                    sDecl.IsAssignableFrom(rootCompType) &&
                    (seenLdflda == null || !seenLdflda.Contains((sfi.Module, sfi.MetadataToken))))
                {
                    clobbered ??= new HashSet<(Module, int)>();
                    clobbered.Add((sfi.Module, sfi.MetadataToken));
                }
                continue;
            }
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                continue;
            if (!TryResolveIlMember(method, ins.IntOperand, out var member) ||
                member is not MethodBase callee ||
                callee.DeclaringType is not { } cDecl)
            {
                continue;
            }
            if (cDecl == typeof(ThingComp) || cDecl == typeof(object))
                continue;
            if (!cDecl.IsAssignableFrom(rootCompType) &&
                !(cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootCompType)))
            {
                continue;
            }

            var helperVisited = new HashSet<MethodBase>();
            var helperStflds = new HashSet<(Module Module, int MetadataToken)>();
            if (!MethodTreeInvokesScribe(rootCompType, callee, helperVisited, helperStflds, depth: 0))
            {
                if (helperStflds.Count > 0)
                {
                    clobbered ??= new HashSet<(Module, int)>();
                    clobbered.UnionWith(helperStflds);
                }
            }
            else
            {
                CollectPostLoadHelperStfldFromExposeIl(rootCompType, callee, visited, ref clobbered, depth + 1);
            }
        }
    }

    private static bool MethodTreeInvokesScribe(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> stfldTokens,
        int depth)
    {
        if (depth > 3 || !visited.Add(method))
            return false;
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return false; }
        if (il == null || il.Length == 0 || !TryDecodeIlWithOperands(il, out var ops))
            return false;

        bool invokesScribe = false;
        for (int i = 0; i < ops.Count; i++)
        {
            var ins = ops[i];
            if (ins.OpCode == OpCodes.Stfld)
            {
                if (TryResolveIlMember(method, ins.IntOperand, out var fMember) &&
                    fMember is FieldInfo { IsStatic: false, FieldType.IsValueType: true, DeclaringType: { } fDecl } fi &&
                    fDecl != typeof(ThingComp) &&
                    fDecl.IsAssignableFrom(rootCompType))
                {
                    stfldTokens.Add((fi.Module, fi.MetadataToken));
                }
            }
            else if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
            {
                if (!TryResolveIlMember(method, ins.IntOperand, out var cMember) ||
                    cMember is not MethodBase callee ||
                    callee.DeclaringType is not { } cDecl)
                {
                    continue;
                }
                if (cDecl.Name.StartsWith("Scribe", StringComparison.Ordinal))
                {
                    invokesScribe = true;
                }
                else if (cDecl != typeof(ThingComp) && cDecl != typeof(object) &&
                         (cDecl.IsAssignableFrom(rootCompType) ||
                          (cDecl.DeclaringType != null && cDecl.DeclaringType.IsAssignableFrom(rootCompType))))
                {
                    if (MethodTreeInvokesScribe(rootCompType, callee, visited, stfldTokens, depth + 1))
                        invokesScribe = true;
                }
            }
        }
        return invokesScribe;
    }

    private static bool TryCollectPostExposeDataFields(
        Type compType,
        out HashSet<(Module Module, int MetadataToken)> persistedFieldTokens)
    {
        persistedFieldTokens = new HashSet<(Module, int)>();
        var visitedMethods = new HashSet<MethodBase>();
        bool foundAnyBody = false;

        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            var method = cur.GetMethod(
                "PostExposeData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
                continue;
            foundAnyBody = true;
            if (!ScanMethodIlForPersistedFields(compType, method, visitedMethods, persistedFieldTokens, depth: 0))
            {
                // Opaque external serializer helper or unreadable IL body: fall back conservatively to all non-excluded fields.
                return false;
            }
        }

        return foundAnyBody;
    }

    private static bool ScanMethodIlForPersistedFields(
        Type rootCompType,
        MethodBase method,
        HashSet<MethodBase> visited,
        HashSet<(Module Module, int MetadataToken)> fieldTokens,
        int depth) => ComponentEffectAnalysis.TryCollectPersistedFields(rootCompType, method, visited, fieldTokens, depth);

    private static bool OverridesPostExposeData(Type compType)
    {
        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.GetMethod(
                    "PostExposeData",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null) != null)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsExcludedVisualOrLocalUiField(FieldInfo f)
    {
        string name = f.Name;
        if (name is "parent" or "props")
            return true;
        if (f.IsDefined(typeof(UnsavedAttribute), inherit: true))
            return true;
        if (HasExcludedVisualOrLocalUiToken(name))
            return true;

        Type ft = f.FieldType;
        if (typeof(Delegate).IsAssignableFrom(ft) ||
            typeof(Gizmo).IsAssignableFrom(ft) ||
            typeof(Material).IsAssignableFrom(ft) ||
            typeof(Mesh).IsAssignableFrom(ft) ||
            typeof(Texture).IsAssignableFrom(ft) ||
            typeof(Graphic).IsAssignableFrom(ft))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Token-boundary identifier matcher so short render/UI/tick stems (e.g. "mat", "anim", "mote", "draw", "tick", "age")
    /// match camelCase/snake_case tokens like <c>cachedMat</c>, <c>animTimer</c>, <c>attachedMote</c>, <c>age</c>
    /// without falsely excluding gameplay fields such as <c>linkedAnimal</c>, <c>materialCost</c>, <c>hematogen</c>,
    /// <c>damage</c>, <c>curStage</c>, <c>remoteTarget</c>, <c>ticket</c>, or <c>withdrawn</c>.
    /// </summary>
    internal static bool HasExcludedVisualOrLocalUiToken(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        // Unambiguous multi-word / long compounds safe for case-insensitive substring check
        if (name.Contains("overlay", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("sustainer", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("gizmo", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("filtertext", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("timestamp", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("rotprog", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("cooldown", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("countdown", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("lifespan", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("lastkeepdisplaytick", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("portrait", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("glowonint", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> span = name.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && !char.IsLetter(span[i]))
                i++;
            if (i >= span.Length)
                break;

            int start = i;
            if (char.IsUpper(span[i]))
            {
                i++;
                if (i < span.Length && char.IsUpper(span[i]))
                {
                    // Acronym run: stop before the uppercase letter that starts a following TitleCase word (e.g. "UIScale" -> "UI" | "Scale")
                    while (i < span.Length && char.IsUpper(span[i]))
                    {
                        if (i + 1 < span.Length && char.IsLower(span[i + 1]))
                            break;
                        i++;
                    }
                }
                else
                {
                    while (i < span.Length && char.IsLower(span[i]))
                        i++;
                }
            }
            else
            {
                while (i < span.Length && char.IsLower(span[i]))
                    i++;
            }

            if (IsExcludedSingleIdentifierToken(span.Slice(start, i - start)))
                return true;
        }

        return false;
    }

    private static bool IsExcludedSingleIdentifierToken(ReadOnlySpan<char> token)
    {
        return token.Length switch
        {
            3 => token.Equals("mat", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("age", StringComparison.OrdinalIgnoreCase),
            4 => token.Equals("mats", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("draw", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("mesh", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("mote", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("anim", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("tick", StringComparison.OrdinalIgnoreCase),
            5 => token.Equals("cache", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("draws", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("drawn", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("motes", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("fleck", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("anims", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("sound", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("hover", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("ticks", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("timer", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("blink", StringComparison.OrdinalIgnoreCase),
            6 => token.Equals("cached", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("drawer", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("meshes", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("flecks", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("sounds", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("scroll", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("search", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("ticker", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("timers", StringComparison.OrdinalIgnoreCase),
            7 => token.Equals("drawing", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("graphic", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("hovered", StringComparison.OrdinalIgnoreCase),
            8 => token.Equals("graphics", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("animator", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("scrolled", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("hovering", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("selected", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("blinking", StringComparison.OrdinalIgnoreCase),
            9 => token.Equals("animation", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("scrolling", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("scrollbar", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("collapsed", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("selection", StringComparison.OrdinalIgnoreCase),
            10 => token.Equals("animations", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    // ==================== Wire Codec (PacketType.StateIntegritySync = 47) ====================

    public static byte[] EncodeProbeRequest(SectorProbeRequest req)
    {
        using var ms = new MemoryStream(36);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.ProbeRequest);
        w.Write(req.HostEpoch);
        w.Write(req.WorldRevision);
        w.Write(req.MapId);
        w.Write(req.SectorIndex);
        w.Write(req.RequiredStateSeq);
        w.Write(req.IsReverify);
        return ms.ToArray();
    }

    public static byte[] EncodeDigestReport(SectorDigestReport rep)
    {
        var ms = _scratchEncodeMs ??= new MemoryStream(1024);
        var w = _scratchEncodeWriter ??= new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        ms.SetLength(0);
        ms.Position = 0;
        int needed = 64 + rep.Entities.Count * 44;
        if (ms.Capacity < needed)
            ms.Capacity = needed;
        w.Write((byte)StateIntegrityWireKind.DigestReport);
        w.Write(rep.HostEpoch);
        w.Write(rep.WorldRevision);
        w.Write(rep.MapId);
        w.Write(rep.SectorIndex);
        w.Write(rep.AppliedStateSeq);
        w.Write(rep.IsReverify);
        w.Write(rep.Entities.Count);
        for (int i = 0; i < rep.Entities.Count; i++)
        {
            var e = rep.Entities[i];
            w.Write(e.ThingId);
            w.Write(e.DefName ?? string.Empty);
            w.Write(e.IsPawn);
            w.Write(e.HoldingHash);
            w.Write(e.HealthHash);
            w.Write(e.CompValueHash);
            w.Write(e.ReferenceHash);
        }
        int supCount = rep.SuppressedLocalThingIds?.Count ?? 0;
        w.Write(supCount);
        if (rep.SuppressedLocalThingIds != null)
        {
            foreach (int id in rep.SuppressedLocalThingIds)
                w.Write(id);
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryPeekWireKind(ReadOnlySpan<byte> payload, out StateIntegrityWireKind kind)
    {
        if (payload.Length < 1)
        {
            kind = default;
            return false;
        }
        kind = (StateIntegrityWireKind)payload[0];
        return kind is StateIntegrityWireKind.ProbeRequest
            or StateIntegrityWireKind.DigestReport
            or StateIntegrityWireKind.RepairBatch
            or StateIntegrityWireKind.DigestReportChunk
            or StateIntegrityWireKind.SubstateDigestReport;
    }

    internal static int EstimateBinaryWriterStringBytes(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 1;
        int utf8Len = Encoding.UTF8.GetByteCount(value);
        int prefixLen = 1;
        uint n = (uint)utf8Len;
        while (n >= 0x80)
        {
            prefixLen++;
            n >>= 7;
        }
        return prefixLen + utf8Len;
    }

    private static int EstimateDigestEntryBytes(EntityIntegrityDigest e) =>
        4 + EstimateBinaryWriterStringBytes(e.DefName) + 1 + 8 + 8 + 8 + 8;

    public static List<SectorDigestReportChunk> PartitionDigestReportIntoChunks(
        SectorDigestReport report,
        long reportRoundId,
        int maxEntitiesPerPage = MaxEntitiesPerDigestPage,
        int maxPageWireBytes = MaxDigestPageWireBytes)
    {
        const int chunkHeaderFixedBytes = 1 + 8 + 8 + 4 + 4 + 8 + 1 + 8 + 4 + 4 + 4 + 4; // +entityCount +supCount
        int safeMaxEntities = Math.Max(1, maxEntitiesPerPage);
        int safeMaxBytes = Math.Max(chunkHeaderFixedBytes + 64, maxPageWireBytes);
        int totalEntities = report.Entities?.Count ?? 0;

        if (totalEntities == 0)
        {
            return new List<SectorDigestReportChunk>(1)
            {
                new SectorDigestReportChunk(
                    report.HostEpoch,
                    report.WorldRevision,
                    report.MapId,
                    report.SectorIndex,
                    report.AppliedStateSeq,
                    report.IsReverify,
                    reportRoundId,
                    PageIndex: 0,
                    PageCount: 1,
                    Array.Empty<EntityIntegrityDigest>(),
                    report.SuppressedLocalThingIds)
            };
        }

        var pageSlices = new List<List<EntityIntegrityDigest>>();
        var current = new List<EntityIntegrityDigest>(Math.Min(safeMaxEntities, totalEntities));
        int currentBytes = chunkHeaderFixedBytes;
        for (int i = 0; i < totalEntities; i++)
        {
            var e = report.Entities![i];
            int entryBytes = EstimateDigestEntryBytes(e);
            if (current.Count > 0 && (current.Count >= safeMaxEntities || currentBytes + entryBytes > safeMaxBytes))
            {
                pageSlices.Add(current);
                current = new List<EntityIntegrityDigest>(Math.Min(safeMaxEntities, totalEntities - i));
                currentBytes = chunkHeaderFixedBytes;
            }
            current.Add(e);
            currentBytes += entryBytes;
        }
        if (current.Count > 0)
            pageSlices.Add(current);

        int pageCount = pageSlices.Count;
        var chunks = new List<SectorDigestReportChunk>(pageCount);
        for (int p = 0; p < pageCount; p++)
        {
            var sup = p == pageCount - 1 ? report.SuppressedLocalThingIds : null;
            chunks.Add(new SectorDigestReportChunk(
                report.HostEpoch,
                report.WorldRevision,
                report.MapId,
                report.SectorIndex,
                report.AppliedStateSeq,
                report.IsReverify,
                reportRoundId,
                PageIndex: p,
                PageCount: pageCount,
                pageSlices[p],
                sup));
        }
        return chunks;
    }

    public static byte[] EncodeDigestReportChunk(SectorDigestReportChunk chunk)
    {
        using var ms = new MemoryStream(64 + chunk.Entities.Count * 44);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.DigestReportChunk);
        w.Write(chunk.HostEpoch);
        w.Write(chunk.WorldRevision);
        w.Write(chunk.MapId);
        w.Write(chunk.SectorIndex);
        w.Write(chunk.AppliedStateSeq);
        w.Write(chunk.IsReverify);
        w.Write(chunk.ReportRoundId);
        w.Write(chunk.PageIndex);
        w.Write(chunk.PageCount);
        w.Write(chunk.Entities.Count);
        for (int i = 0; i < chunk.Entities.Count; i++)
        {
            var e = chunk.Entities[i];
            w.Write(e.ThingId);
            w.Write(e.DefName ?? string.Empty);
            w.Write(e.IsPawn);
            w.Write(e.HoldingHash);
            w.Write(e.HealthHash);
            w.Write(e.CompValueHash);
            w.Write(e.ReferenceHash);
        }
        int supCount = chunk.SuppressedLocalThingIds?.Count ?? 0;
        w.Write(supCount);
        if (chunk.SuppressedLocalThingIds != null)
        {
            foreach (int id in chunk.SuppressedLocalThingIds)
                w.Write(id);
        }
        return ms.ToArray();
    }

    public static bool TryDecodeDigestReportChunk(ReadOnlySpan<byte> payload, out SectorDigestReportChunk? chunk)
    {
        chunk = null;
        if (payload.Length < 54 || payload[0] != (byte)StateIntegrityWireKind.DigestReportChunk)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long appliedSeq = r.ReadInt64();
            bool reverify = r.ReadBoolean();
            long roundId = r.ReadInt64();
            int pageIndex = r.ReadInt32();
            int pageCount = r.ReadInt32();
            int count = r.ReadInt32();
            if (sector < AllSectorsIndex || sector >= SectorCount ||
                pageCount < 1 || pageCount > MaxDigestChunkPages ||
                pageIndex < 0 || pageIndex >= pageCount ||
                count < 0 || count > MaxEntitiesPerDigestPage)
            {
                return false;
            }
            var list = new List<EntityIntegrityDigest>(count);
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32();
                string def = r.ReadString();
                bool isPawn = r.ReadBoolean();
                ulong hold = r.ReadUInt64();
                ulong health = r.ReadUInt64();
                ulong comp = r.ReadUInt64();
                ulong rf = r.ReadUInt64();
                list.Add(new EntityIntegrityDigest(id, def, isPawn, hold, health, comp, rf));
            }
            HashSet<int>? suppressed = null;
            if (ms.Position < ms.Length)
            {
                int supCount = r.ReadInt32();
                if (supCount < 0 || supCount > 4096)
                    return false;
                if (supCount > 0)
                {
                    suppressed = new HashSet<int>(supCount);
                    for (int i = 0; i < supCount; i++)
                        suppressed.Add(r.ReadInt32());
                }
            }
            if (ms.Position != ms.Length)
                return false;
            chunk = new SectorDigestReportChunk(epoch, rev, mapId, sector, appliedSeq, reverify, roundId, pageIndex, pageCount, list, suppressed);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeReportChunk", ex);
            return false;
        }
    }

    public enum DigestChunkAssemblyStatus : byte
    {
        Pending = 0,
        Complete = 1,
        DuplicateIgnored = 2,
        Rejected = 3
    }

    public sealed class DigestReportReassembler
    {
        private sealed class SessionBuffer
        {
            public long ReportRoundId;
            public long HostEpoch;
            public long WorldRevision;
            public int MapId;
            public int SectorIndex;
            public long AppliedStateSeq;
            public bool IsReverify;
            public int PageCount;
            public int ReceivedCount;
            public long TotalEntities;
            public long TotalEstimatedBytes;
            public long StartedAtMs;
            public SectorDigestReportChunk?[] Pages = Array.Empty<SectorDigestReportChunk?>();
        }

        private readonly Dictionary<int, SessionBuffer> _sessions = new();

        public int ActiveSessionCount => _sessions.Count;

        public void ResetAll() => _sessions.Clear();

        public void ResetPeer(int peerId) => _sessions.Remove(peerId);

        public List<int>? CollectExpiredPeers(long nowMs, long timeoutMs = DigestChunkTimeoutMs)
        {
            if (_sessions.Count == 0) return null;
            List<int>? expired = null;
            foreach (var (peerId, buf) in _sessions)
            {
                if (nowMs - buf.StartedAtMs > timeoutMs)
                    (expired ??= new()).Add(peerId);
            }
            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                    _sessions.Remove(expired[i]);
            }
            return expired;
        }

        public DigestChunkAssemblyStatus AddChunk(
            int peerId,
            SectorDigestReportChunk chunk,
            int estimatedWireBytes,
            long nowMs,
            out SectorDigestReport? completedReport,
            out string failureReason)
        {
            completedReport = null;
            failureReason = string.Empty;

            if (chunk.PageCount < 1 || chunk.PageCount > MaxDigestChunkPages ||
                chunk.PageIndex < 0 || chunk.PageIndex >= chunk.PageCount ||
                chunk.Entities == null || chunk.Entities.Count > MaxEntitiesPerDigestPage)
            {
                _sessions.Remove(peerId);
                failureReason = "Invalid chunk bounds";
                return DigestChunkAssemblyStatus.Rejected;
            }

            if (_sessions.TryGetValue(peerId, out var existing))
            {
                if (nowMs - existing.StartedAtMs > DigestChunkTimeoutMs)
                {
                    _sessions.Remove(peerId);
                    existing = null;
                }
                else if (chunk.ReportRoundId < existing.ReportRoundId)
                {
                    failureReason = "Stale chunk round";
                    return DigestChunkAssemblyStatus.DuplicateIgnored;
                }
                else if (chunk.ReportRoundId > existing.ReportRoundId)
                {
                    // New round supersedes incomplete prior buffer cleanly
                    _sessions.Remove(peerId);
                    existing = null;
                }
            }

            if (existing == null)
            {
                existing = new SessionBuffer
                {
                    ReportRoundId = chunk.ReportRoundId,
                    HostEpoch = chunk.HostEpoch,
                    WorldRevision = chunk.WorldRevision,
                    MapId = chunk.MapId,
                    SectorIndex = chunk.SectorIndex,
                    AppliedStateSeq = chunk.AppliedStateSeq,
                    IsReverify = chunk.IsReverify,
                    PageCount = chunk.PageCount,
                    StartedAtMs = nowMs,
                    Pages = new SectorDigestReportChunk?[chunk.PageCount]
                };
                _sessions[peerId] = existing;
            }
            else
            {
                if (existing.HostEpoch != chunk.HostEpoch ||
                    existing.WorldRevision != chunk.WorldRevision ||
                    existing.MapId != chunk.MapId ||
                    existing.SectorIndex != chunk.SectorIndex ||
                    existing.AppliedStateSeq != chunk.AppliedStateSeq ||
                    existing.IsReverify != chunk.IsReverify ||
                    existing.PageCount != chunk.PageCount)
                {
                    _sessions.Remove(peerId);
                    failureReason = "Chunk metadata mismatch";
                    return DigestChunkAssemblyStatus.Rejected;
                }
            }

            if (existing.Pages[chunk.PageIndex] != null)
                return DigestChunkAssemblyStatus.DuplicateIgnored;

            long nextBytes = existing.TotalEstimatedBytes + Math.Max(0, estimatedWireBytes);
            if (nextBytes > MaxDigestChunkReassemblyBytes)
            {
                _sessions.Remove(peerId);
                failureReason = $"Digest chunk reassembly exceeded memory cap ({nextBytes}>{MaxDigestChunkReassemblyBytes})";
                return DigestChunkAssemblyStatus.Rejected;
            }

            existing.Pages[chunk.PageIndex] = chunk;
            existing.ReceivedCount++;
            existing.TotalEntities += chunk.Entities.Count;
            existing.TotalEstimatedBytes = nextBytes;

            if (existing.ReceivedCount < existing.PageCount)
                return DigestChunkAssemblyStatus.Pending;

            var merged = new List<EntityIntegrityDigest>((int)Math.Min(int.MaxValue, existing.TotalEntities));
            HashSet<int>? mergedSuppressed = null;
            for (int p = 0; p < existing.PageCount; p++)
            {
                var page = existing.Pages[p]!;
                for (int i = 0; i < page.Entities.Count; i++)
                    merged.Add(page.Entities[i]);
                if (page.SuppressedLocalThingIds is { Count: > 0 })
                {
                    mergedSuppressed ??= new HashSet<int>();
                    foreach (int id in page.SuppressedLocalThingIds)
                        mergedSuppressed.Add(id);
                }
            }

            _sessions.Remove(peerId);
            completedReport = new SectorDigestReport(
                existing.HostEpoch,
                existing.WorldRevision,
                existing.MapId,
                existing.SectorIndex,
                existing.AppliedStateSeq,
                existing.IsReverify,
                merged,
                mergedSuppressed);
            return DigestChunkAssemblyStatus.Complete;
        }
    }

    public static bool TryDecodeProbeRequest(ReadOnlySpan<byte> payload, out SectorProbeRequest? req)
    {
        req = null;
        if (payload.Length < 34 || payload[0] != (byte)StateIntegrityWireKind.ProbeRequest)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long reqSeq = r.ReadInt64();
            bool reverify = r.ReadBoolean();
            if (sector < AllSectorsIndex || sector >= SectorCount)
                return false;
            req = new SectorProbeRequest(epoch, rev, mapId, sector, reqSeq, reverify);
            return ms.Position == ms.Length;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeProbe", ex);
            return false;
        }
    }

    public static bool TryDecodeDigestReport(ReadOnlySpan<byte> payload, out SectorDigestReport? rep)
    {
        rep = null;
        if (payload.Length < 38 || payload[0] != (byte)StateIntegrityWireKind.DigestReport)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long appliedSeq = r.ReadInt64();
            bool reverify = r.ReadBoolean();
            int count = r.ReadInt32();
            if (count < 0 || count > 8192 || sector < AllSectorsIndex || sector >= SectorCount)
                return false;
            var list = new List<EntityIntegrityDigest>(count);
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32();
                string def = r.ReadString();
                bool isPawn = r.ReadBoolean();
                ulong hold = r.ReadUInt64();
                ulong health = r.ReadUInt64();
                ulong comp = r.ReadUInt64();
                ulong rf = r.ReadUInt64();
                list.Add(new EntityIntegrityDigest(id, def, isPawn, hold, health, comp, rf));
            }
            HashSet<int>? suppressed = null;
            if (ms.Position < ms.Length)
            {
                int supCount = r.ReadInt32();
                if (supCount < 0 || supCount > 4096)
                    return false;
                if (supCount > 0)
                {
                    suppressed = new HashSet<int>(supCount);
                    for (int i = 0; i < supCount; i++)
                        suppressed.Add(r.ReadInt32());
                }
            }
            if (ms.Position != ms.Length)
                return false;
            rep = new SectorDigestReport(epoch, rev, mapId, sector, appliedSeq, reverify, list, suppressed);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeReport", ex);
            return false;
        }
    }

    // ==================== Map Substate & Sector Grid Self-Healing ====================

    public const int MicroTileGridDim = 4;
    public const int MicroTileCount = MicroTileGridDim * MicroTileGridDim; // 16 micro-tiles per sector

    private static readonly FieldInfo? TerrainTopGridField =
        typeof(TerrainGrid).GetField("topGrid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static TerrainDef? SafeTerrainAt(TerrainGrid? tGrid, int cellIdx)
    {
        if (tGrid == null || cellIdx < 0) return null;
        try
        {
            return tGrid.TerrainAt(cellIdx);
        }
        catch
        {
            if (TerrainTopGridField?.GetValue(tGrid) is TerrainDef?[] top && (uint)cellIdx < (uint)top.Length)
                return top[cellIdx];
            return null;
        }
    }

    private static uint HashDefToken32(Def? def)
    {
        if (def == null) return 0u;
        if (def.shortHash != 0) return def.shortHash;
        string? name = def.defName;
        if (string.IsNullOrEmpty(name)) return 1u;
        uint h = 2166136261u;
        for (int i = 0; i < name.Length; i++)
        {
            h ^= name[i];
            h *= 16777619u;
        }
        return h == 0u ? 1u : h;
    }

    private static uint Mix32(uint h, uint v)
    {
        h ^= v;
        return h * 16777619u;
    }

    private static ulong PackCellHash(int x, int z)
    {
        ulong v = ((ulong)(uint)x << 32) | (uint)z;
        v ^= v >> 30;
        v *= 0xBF58476D1CE4E5B9UL;
        v ^= v >> 27;
        v *= 0x94D049BB133111EBUL;
        return v ^ (v >> 31);
    }

    internal static (int MinX, int MaxX, int MinZ, int MaxZ) GetSectorScanBounds(Map map, int sectorIndex)
    {
        int w = Math.Max(1, map.Size.x);
        int h = Math.Max(1, map.Size.z);
        if (sectorIndex == AllSectorsIndex)
            return (0, w - 1, 0, h - 1);

        int sx = Math.Clamp(sectorIndex % GridDim, 0, GridDim - 1);
        int sz = Math.Clamp(sectorIndex / GridDim, 0, GridDim - 1);
        int minX = Math.Max(0, sx * w / GridDim - 1);
        int maxX = Math.Min(w - 1, (sx + 1) * w / GridDim + 1);
        int minZ = Math.Max(0, sz * h / GridDim - 1);
        int maxZ = Math.Min(h - 1, (sz + 1) * h / GridDim + 1);
        return (minX, maxX, minZ, maxZ);
    }

    private static int ComputeMicroTileIndex(int x, int z, int minX, int spanX, int minZ, int spanZ)
    {
        int mx = spanX <= 1 ? 0 : Math.Clamp((x - minX) * MicroTileGridDim / spanX, 0, MicroTileGridDim - 1);
        int mz = spanZ <= 1 ? 0 : Math.Clamp((z - minZ) * MicroTileGridDim / spanZ, 0, MicroTileGridDim - 1);
        return mz * MicroTileGridDim + mx;
    }

    public MapSubstateIntegrityReport? CaptureMapSubstateDigest(
        Map? map,
        long hostEpoch,
        long worldRevision,
        int sectorIndex,
        long appliedStateSeq)
    {
        if (map == null || map.Disposed || sectorIndex < AllSectorsIndex || sectorIndex >= SectorCount)
            return null;

        bool hasGridIndices = map.cellIndices is { NumGridCells: > 0 } && map.Size.x > 0 && map.Size.z > 0;
        bool hasTerrain = hasGridIndices && map.terrainGrid != null;
        bool hasRoof = hasGridIndices && map.roofGrid != null;
        uint[]? terrainTiles = null;
        uint[]? roofTiles = null;
        ulong terrainHash = FnvOffset;
        ulong roofHash = FnvOffset;

        if (hasTerrain || hasRoof)
        {
            var (minX, maxX, minZ, maxZ) = GetSectorScanBounds(map, sectorIndex);
            int spanX = Math.Max(1, maxX - minX + 1);
            int spanZ = Math.Max(1, maxZ - minZ + 1);
            if (hasTerrain)
            {
                terrainTiles = new uint[MicroTileCount];
                Array.Fill(terrainTiles, 2166136261u);
            }
            if (hasRoof)
            {
                roofTiles = new uint[MicroTileCount];
                Array.Fill(roofTiles, 2166136261u);
            }

            var cellIndices = map.cellIndices!;
            var tGrid = map.terrainGrid;
            var rGrid = map.roofGrid;
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (sectorIndex != AllSectorsIndex && ComputeSectorIndex(map, cell) != sectorIndex)
                        continue;

                    int cellIdx = cellIndices.CellToIndex(x, z);
                    if (cellIdx < 0 || cellIdx >= cellIndices.NumGridCells)
                        continue;

                    int mt = ComputeMicroTileIndex(x, z, minX, spanX, minZ, spanZ);
                    uint coordToken = (uint)((x & 0xFFFF) | ((z & 0xFFFF) << 16));
                    if (hasTerrain)
                    {
                        uint tTok = HashDefToken32(SafeTerrainAt(tGrid, cellIdx));
                        terrainTiles![mt] = Mix32(Mix32(terrainTiles[mt], coordToken), tTok);
                    }
                    if (hasRoof)
                    {
                        uint rTok = HashDefToken32(rGrid!.RoofAt(cellIdx));
                        roofTiles![mt] = Mix32(Mix32(roofTiles[mt], coordToken), rTok);
                    }
                }
            }

            if (hasTerrain)
            {
                for (int i = 0; i < MicroTileCount; i++)
                    Mix(ref terrainHash, terrainTiles![i]);
            }
            if (hasRoof)
            {
                for (int i = 0; i < MicroTileCount; i++)
                    Mix(ref roofHash, roofTiles![i]);
            }
        }

        bool includeSubstates = sectorIndex == 0 || sectorIndex == AllSectorsIndex;
        bool hasZones = false;
        ulong zonesHash = FnvOffset;
        bool hasAreas = false;
        ulong areasHash = FnvOffset;
        bool hasConds = false;
        ulong condsHash = FnvOffset;

        if (includeSubstates)
        {
            if (map.zoneManager?.AllZones is { } allZones)
            {
                hasZones = true;
                var orderedZones = new List<Zone>(allZones.Count);
                for (int i = 0; i < allZones.Count; i++)
                {
                    if (allZones[i] != null)
                        orderedZones.Add(allZones[i]);
                }
                orderedZones.Sort(static (a, b) => a.ID.CompareTo(b.ID));
                Mix(ref zonesHash, (ulong)orderedZones.Count);
                for (int i = 0; i < orderedZones.Count; i++)
                {
                    var z = orderedZones[i];
                    Mix(ref zonesHash, (ulong)(uint)z.ID);
                    MixString(ref zonesHash, z.GetType().FullName);
                    MixString(ref zonesHash, z.label);
                    Mix(ref zonesHash, z.Hidden ? 1UL : 0UL);
                    ulong xorCells = 0UL;
                    ulong sumCells = 0UL;
                    int cellCount = z.cells?.Count ?? 0;
                    if (z.cells != null)
                    {
                        for (int c = 0; c < cellCount; c++)
                        {
                            ulong ch = PackCellHash(z.cells[c].x, z.cells[c].z);
                            xorCells ^= ch;
                            unchecked { sumCells += ch; }
                        }
                    }
                    Mix(ref zonesHash, (ulong)cellCount);
                    Mix(ref zonesHash, xorCells);
                    Mix(ref zonesHash, sumCells);
                    if (z is Zone_Growing growing)
                    {
                        MixString(ref zonesHash, growing.GetPlantDefToGrow()?.defName);
                        Mix(ref zonesHash, growing.allowSow ? 1UL : 0UL);
                        Mix(ref zonesHash, growing.allowCut ? 1UL : 0UL);
                    }
                }
            }

            if (map.areaManager?.AllAreas is { } allAreas)
            {
                hasAreas = true;
                var orderedAreas = new List<Area>(allAreas.Count);
                for (int i = 0; i < allAreas.Count; i++)
                {
                    if (allAreas[i] != null)
                        orderedAreas.Add(allAreas[i]);
                }
                orderedAreas.Sort(static (a, b) => a.ID.CompareTo(b.ID));
                Mix(ref areasHash, (ulong)orderedAreas.Count);
                for (int i = 0; i < orderedAreas.Count; i++)
                {
                    var a = orderedAreas[i];
                    Mix(ref areasHash, (ulong)(uint)a.ID);
                    MixString(ref areasHash, a.GetType().FullName);
                    MixString(ref areasHash, a.Label);
                    ulong xorCells = 0UL;
                    ulong sumCells = 0UL;
                    int count = 0;
                    foreach (var c in a.ActiveCells)
                    {
                        ulong ch = PackCellHash(c.x, c.z);
                        xorCells ^= ch;
                        unchecked { sumCells += ch; }
                        count++;
                    }
                    Mix(ref areasHash, (ulong)count);
                    Mix(ref areasHash, xorCells);
                    Mix(ref areasHash, sumCells);
                }
            }

            if (map.gameConditionManager?.ActiveConditions is { } conds)
            {
                hasConds = true;
                var orderedConds = new List<GameCondition>(conds.Count);
                for (int i = 0; i < conds.Count; i++)
                {
                    if (conds[i] != null)
                        orderedConds.Add(conds[i]);
                }
                orderedConds.Sort(static (a, b) => a.uniqueID.CompareTo(b.uniqueID));
                Mix(ref condsHash, (ulong)orderedConds.Count);
                for (int i = 0; i < orderedConds.Count; i++)
                {
                    var gc = orderedConds[i];
                    Mix(ref condsHash, (ulong)(uint)gc.uniqueID);
                    MixString(ref condsHash, gc.def?.defName);
                    Mix(ref condsHash, gc.Permanent ? 1UL : 0UL);
                }
            }
        }

        if (!hasTerrain && !hasRoof && !hasZones && !hasAreas && !hasConds)
            return null;

        return new MapSubstateIntegrityReport(
            hostEpoch,
            worldRevision,
            map.uniqueID,
            sectorIndex,
            appliedStateSeq,
            hasTerrain,
            terrainHash,
            terrainTiles,
            hasRoof,
            roofHash,
            roofTiles,
            hasZones,
            zonesHash,
            hasAreas,
            areasHash,
            hasConds,
            condsHash);
    }

    public bool TrySendClientSubstateDigest(
        Map? map,
        long hostEpoch,
        long clientWorldRevision,
        int sectorIndex,
        long clientAppliedStateSeq,
        Func<PacketType, byte[], bool> sendToHost)
    {
        var subReport = CaptureMapSubstateDigest(map, hostEpoch, clientWorldRevision, sectorIndex, clientAppliedStateSeq);
        if (subReport == null)
            return false;
        byte[] wire = EncodeSubstateDigestReport(subReport);
        if (sendToHost(PacketType.StateIntegritySync, wire))
        {
            TotalWireBytes += wire.Length;
            return true;
        }
        return false;
    }

    public bool ReconcileMapSubstateDigestOnHost(
        int peerId,
        Map? hostMap,
        MapSubstateIntegrityReport? clientReport,
        long currentHostEpoch,
        long currentWorldRevision,
        Func<int, PacketType, byte[], bool> sendToPeer)
    {
        if (clientReport == null || hostMap == null || hostMap.Disposed || currentHostEpoch <= 0)
            return false;
        if (clientReport.HostEpoch != currentHostEpoch ||
            clientReport.WorldRevision != currentWorldRevision ||
            clientReport.MapId != hostMap.uniqueID)
        {
            return false;
        }
        if (GetMapSubstateMutationSeq(clientReport.MapId) > clientReport.AppliedStateSeq)
        {
            SkippedInFlightEntities++;
            return false;
        }

        var hostDigest = CaptureMapSubstateDigest(
            hostMap,
            currentHostEpoch,
            currentWorldRevision,
            clientReport.SectorIndex,
            clientReport.AppliedStateSeq);
        if (hostDigest == null)
            return false;

        SubstateReportsEvaluated++;
        bool anyRepaired = false;

        bool terrainDiff = clientReport.HasTerrain && hostDigest.HasTerrain && clientReport.TerrainHash != hostDigest.TerrainHash;
        bool roofDiff = clientReport.HasRoof && hostDigest.HasRoof && clientReport.RoofHash != hostDigest.RoofHash;
        if (terrainDiff || roofDiff)
        {
            var (minX, maxX, minZ, maxZ) = GetSectorScanBounds(hostMap, clientReport.SectorIndex);
            int spanX = Math.Max(1, maxX - minX + 1);
            int spanZ = Math.Max(1, maxZ - minZ + 1);
            var cellIndices = hostMap.cellIndices!;
            var changes = new List<GridDeltaEntry>();

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (clientReport.SectorIndex != AllSectorsIndex &&
                        ComputeSectorIndex(hostMap, cell) != clientReport.SectorIndex)
                    {
                        continue;
                    }

                    int cellIdx = cellIndices.CellToIndex(x, z);
                    if (cellIdx < 0 || cellIdx >= cellIndices.NumGridCells)
                        continue;

                    int mt = ComputeMicroTileIndex(x, z, minX, spanX, minZ, spanZ);
                    if (terrainDiff &&
                        (clientReport.TerrainMicroTiles == null ||
                         hostDigest.TerrainMicroTiles == null ||
                         clientReport.TerrainMicroTiles[mt] != hostDigest.TerrainMicroTiles[mt]))
                    {
                        var tDef = SafeTerrainAt(hostMap.terrainGrid, cellIdx);
                        if (!string.IsNullOrEmpty(tDef?.defName))
                            changes.Add(new GridDeltaEntry((short)x, (short)z, GridDeltaKind.Terrain, tDef.defName, 0f, false));
                    }

                    if (roofDiff &&
                        (clientReport.RoofMicroTiles == null ||
                         hostDigest.RoofMicroTiles == null ||
                         clientReport.RoofMicroTiles[mt] != hostDigest.RoofMicroTiles[mt]))
                    {
                        var rDef = hostMap.roofGrid?.RoofAt(cellIdx);
                        changes.Add(new GridDeltaEntry((short)x, (short)z, GridDeltaKind.Roof, rDef?.defName ?? string.Empty, 0f, false));
                    }
                }
            }

            for (int offset = 0; offset < changes.Count; offset += SyncWireCodec.MaxGridDeltasPerBatch)
            {
                int take = Math.Min(SyncWireCodec.MaxGridDeltasPerBatch, changes.Count - offset);
                var slice = offset == 0 && take == changes.Count ? changes : changes.GetRange(offset, take);
                byte[] gridWire = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(currentHostEpoch, hostMap.uniqueID, slice));
                if (sendToPeer(peerId, PacketType.GridDelta, gridWire))
                {
                    SubstateGridCellsRepaired += slice.Count;
                    TotalWireBytes += gridWire.Length;
                    anyRepaired = true;
                }
            }
        }

        void TrySendSubstateRepair(MapSubstateKind kind, IExposable? exposable)
        {
            if (exposable == null || !ThingScribeSerializer.TrySerializeExposable(exposable, out string xml))
                return;
            byte[] subWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(currentHostEpoch, hostMap.uniqueID, kind, xml));
            if (sendToPeer(peerId, PacketType.MapSubstateScribe, subWire))
            {
                SubstateManagersRepaired++;
                TotalWireBytes += subWire.Length;
                anyRepaired = true;
            }
        }

        if (clientReport.HasZones && hostDigest.HasZones && clientReport.ZonesHash != hostDigest.ZonesHash)
            TrySendSubstateRepair(MapSubstateKind.Zones, hostMap.zoneManager);

        if (clientReport.HasAreas && hostDigest.HasAreas && clientReport.AreasHash != hostDigest.AreasHash)
            TrySendSubstateRepair(MapSubstateKind.Areas, hostMap.areaManager);

        if (clientReport.HasGameConditions && hostDigest.HasGameConditions && clientReport.GameConditionsHash != hostDigest.GameConditionsHash)
            TrySendSubstateRepair(MapSubstateKind.GameConditions, hostMap.gameConditionManager);

        return anyRepaired;
    }

    public static byte[] EncodeSubstateDigestReport(MapSubstateIntegrityReport rep)
    {
        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)StateIntegrityWireKind.SubstateDigestReport);
        w.Write(rep.HostEpoch);
        w.Write(rep.WorldRevision);
        w.Write(rep.MapId);
        w.Write(rep.SectorIndex);
        w.Write(rep.AppliedStateSeq);

        byte flags = 0;
        if (rep.HasTerrain && rep.TerrainMicroTiles is { Length: MicroTileCount }) flags |= 1 << 0;
        if (rep.HasRoof && rep.RoofMicroTiles is { Length: MicroTileCount }) flags |= 1 << 1;
        if (rep.HasZones) flags |= 1 << 2;
        if (rep.HasAreas) flags |= 1 << 3;
        if (rep.HasGameConditions) flags |= 1 << 4;
        w.Write(flags);

        if ((flags & (1 << 0)) != 0)
        {
            w.Write(rep.TerrainHash);
            for (int i = 0; i < MicroTileCount; i++)
                w.Write(rep.TerrainMicroTiles![i]);
        }
        if ((flags & (1 << 1)) != 0)
        {
            w.Write(rep.RoofHash);
            for (int i = 0; i < MicroTileCount; i++)
                w.Write(rep.RoofMicroTiles![i]);
        }
        if ((flags & (1 << 2)) != 0)
            w.Write(rep.ZonesHash);
        if ((flags & (1 << 3)) != 0)
            w.Write(rep.AreasHash);
        if ((flags & (1 << 4)) != 0)
            w.Write(rep.GameConditionsHash);

        return ms.ToArray();
    }

    public static bool TryDecodeSubstateDigestReport(ReadOnlySpan<byte> payload, out MapSubstateIntegrityReport? rep)
    {
        rep = null;
        if (payload.Length < 34 || payload[0] != (byte)StateIntegrityWireKind.SubstateDigestReport)
            return false;
        try
        {
            using var ms = new MemoryStream(payload.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            _ = r.ReadByte();
            long epoch = r.ReadInt64();
            long rev = r.ReadInt64();
            int mapId = r.ReadInt32();
            int sector = r.ReadInt32();
            long appliedSeq = r.ReadInt64();
            byte flags = r.ReadByte();
            if (sector < AllSectorsIndex || sector >= SectorCount || (flags & ~0x1F) != 0)
                return false;

            bool hasTerrain = (flags & (1 << 0)) != 0;
            ulong terrainHash = 0UL;
            uint[]? terrainTiles = null;
            if (hasTerrain)
            {
                terrainHash = r.ReadUInt64();
                terrainTiles = new uint[MicroTileCount];
                for (int i = 0; i < MicroTileCount; i++)
                    terrainTiles[i] = r.ReadUInt32();
            }

            bool hasRoof = (flags & (1 << 1)) != 0;
            ulong roofHash = 0UL;
            uint[]? roofTiles = null;
            if (hasRoof)
            {
                roofHash = r.ReadUInt64();
                roofTiles = new uint[MicroTileCount];
                for (int i = 0; i < MicroTileCount; i++)
                    roofTiles[i] = r.ReadUInt32();
            }

            bool hasZones = (flags & (1 << 2)) != 0;
            ulong zonesHash = hasZones ? r.ReadUInt64() : 0UL;

            bool hasAreas = (flags & (1 << 3)) != 0;
            ulong areasHash = hasAreas ? r.ReadUInt64() : 0UL;

            bool hasConds = (flags & (1 << 4)) != 0;
            ulong condsHash = hasConds ? r.ReadUInt64() : 0UL;

            if (ms.Position != ms.Length)
                return false;

            rep = new MapSubstateIntegrityReport(
                epoch, rev, mapId, sector, appliedSeq,
                hasTerrain, terrainHash, terrainTiles,
                hasRoof, roofHash, roofTiles,
                hasZones, zonesHash,
                hasAreas, areasHash,
                hasConds, condsHash);
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.Serialization, "SectorIntegrityReconciler.DecodeSubstateReport", ex);
            return false;
        }
    }

    public Dictionary<string, string> CaptureColonySubstateDigests(Map? map) =>
        CaptureColonySubstateDigestsStatic(map, this);

    public static Dictionary<string, string> CaptureColonySubstateDigestsStatic(Map? map, SectorIntegrityReconciler? reconciler = null)
    {
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        if (map == null || map.Disposed)
            return digests;

        var inst = reconciler ?? Shared;
        var baseReport = inst.CaptureMapSubstateDigest(map, hostEpoch: 1, worldRevision: 1, sectorIndex: AllSectorsIndex, appliedStateSeq: 0);
        if (baseReport != null)
        {
            if (baseReport.HasTerrain) digests["terrain"] = baseReport.TerrainHash.ToString("X16");
            if (baseReport.HasRoof) digests["roof"] = baseReport.RoofHash.ToString("X16");
            if (baseReport.HasZones) digests["zones"] = baseReport.ZonesHash.ToString("X16");
            if (baseReport.HasAreas) digests["areas"] = baseReport.AreasHash.ToString("X16");
            if (baseReport.HasGameConditions) digests["game_conditions"] = baseReport.GameConditionsHash.ToString("X16");
        }

        // 6. Designations (order-independent commutative XOR+SUM)
        if (map.designationManager?.AllDesignations is { } allDes)
        {
            ulong desH = FnvOffset;
            ulong xorDes = 0UL;
            ulong sumDes = 0UL;
            int countDes = 0;
            for (int i = 0; i < allDes.Count; i++)
            {
                var d = allDes[i];
                if (d?.def == null) continue;
                ulong itemH = FnvOffset;
                MixString(ref itemH, d.def.defName);
                if (d.target.HasThing && d.target.Thing != null)
                {
                    Mix(ref itemH, 1UL);
                    Mix(ref itemH, (ulong)(uint)d.target.Thing.thingIDNumber);
                }
                else
                {
                    Mix(ref itemH, 0UL);
                    Mix(ref itemH, PackCellHash(d.target.Cell.x, d.target.Cell.z));
                }
                MixString(ref itemH, d.colorDef?.defName);
                xorDes ^= itemH;
                unchecked { sumDes += itemH; }
                countDes++;
            }
            Mix(ref desH, (ulong)countDes);
            Mix(ref desH, xorDes);
            Mix(ref desH, sumDes);
            digests["designations"] = desH.ToString("X16");
        }

        // 7. Plans (order-independent across Plan instances and cells)
        if (map.planManager?.AllPlans is { } allPlans)
        {
            ulong planH = FnvOffset;
            ulong xorPlans = 0UL;
            ulong sumPlans = 0UL;
            int countPlans = 0;
            for (int i = 0; i < allPlans.Count; i++)
            {
                var p = allPlans[i];
                if (p == null) continue;
                ulong ph = FnvOffset;
                MixString(ref ph, p.GetUniqueLoadID());
                MixString(ref ph, p.label);
                Mix(ref ph, p.Hidden ? 1UL : 0UL);
                MixString(ref ph, p.Color?.defName);
                ulong xorCells = 0UL;
                ulong sumCells = 0UL;
                int cellCount = 0;
                foreach (IntVec3 c in p)
                {
                    ulong ch = PackCellHash(c.x, c.z);
                    xorCells ^= ch;
                    unchecked { sumCells += ch; }
                    cellCount++;
                }
                Mix(ref ph, (ulong)cellCount);
                Mix(ref ph, xorCells);
                Mix(ref ph, sumCells);
                xorPlans ^= ph;
                unchecked { sumPlans += ph; }
                countPlans++;
            }
            Mix(ref planH, (ulong)countPlans);
            Mix(ref planH, xorPlans);
            Mix(ref planH, sumPlans);
            digests["plans"] = planH.ToString("X16");
        }

        // 8. Storage settings (Zone_Stockpile + IStoreSettingsParent buildings + StorageGroups)
        {
            ulong storeH = FnvOffset;
            bool anyStorage = false;
            if (map.zoneManager?.AllZones is { } zList)
            {
                anyStorage = true;
                var stockpiles = new List<Zone_Stockpile>();
                for (int i = 0; i < zList.Count; i++)
                {
                    if (zList[i] is Zone_Stockpile zs)
                        stockpiles.Add(zs);
                }
                stockpiles.Sort(static (a, b) => a.ID.CompareTo(b.ID));
                Mix(ref storeH, (ulong)stockpiles.Count);
                for (int i = 0; i < stockpiles.Count; i++)
                {
                    Mix(ref storeH, (ulong)(uint)stockpiles[i].ID);
                    MixStorageSettings(ref storeH, stockpiles[i].GetStoreSettings());
                }
            }
            if (map.listerThings?.AllThings is { } allThingsForStorage)
            {
                anyStorage = true;
                var parents = new List<(int Id, IStoreSettingsParent Parent)>();
                for (int i = 0; i < allThingsForStorage.Count; i++)
                {
                    var t = allThingsForStorage[i];
                    if (t is { Spawned: true, Destroyed: false } && t is IStoreSettingsParent sp)
                        parents.Add((t.thingIDNumber, sp));
                }
                parents.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                Mix(ref storeH, (ulong)parents.Count);
                for (int i = 0; i < parents.Count; i++)
                {
                    Mix(ref storeH, (ulong)(uint)parents[i].Id);
                    MixStorageSettings(ref storeH, parents[i].Parent.GetStoreSettings());
                }
            }
            if (anyStorage)
                digests["storage_settings"] = storeH.ToString("X16");
        }

        // 9. BillStacks on all spawned IBillGiver entities
        if (map.listerThings?.AllThings is { } allThingsForBills)
        {
            ulong billH = FnvOffset;
            var givers = new List<(int Id, BillStack Stack)>();
            for (int i = 0; i < allThingsForBills.Count; i++)
            {
                var t = allThingsForBills[i];
                if (t is { Spawned: true, Destroyed: false } && t is IBillGiver bg && bg.BillStack?.Bills != null)
                    givers.Add((t.thingIDNumber, bg.BillStack));
            }
            givers.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            Mix(ref billH, (ulong)givers.Count);
            for (int i = 0; i < givers.Count; i++)
            {
                Mix(ref billH, (ulong)(uint)givers[i].Id);
                var bills = givers[i].Stack.Bills;
                Mix(ref billH, (ulong)bills.Count);
                for (int bi = 0; bi < bills.Count; bi++)
                {
                    var b = bills[bi];
                    if (b == null) continue;
                    MixString(ref billH, b.recipe?.defName);
                    Mix(ref billH, b.suspended ? 1UL : 0UL);
                    if (b is Bill_Production bp)
                    {
                        MixString(ref billH, bp.repeatMode?.defName);
                        Mix(ref billH, (ulong)(uint)bp.repeatCount);
                        Mix(ref billH, (ulong)(uint)bp.targetCount);
                        Mix(ref billH, bp.pauseWhenSatisfied ? 1UL : 0UL);
                        Mix(ref billH, bp.paused ? 1UL : 0UL);
                        Mix(ref billH, (ulong)(uint)Math.Clamp((int)MathF.Round(bp.ingredientSearchRadius * 10f), 0, 100000));
                    }
                }
            }
            digests["bill_stacks"] = billH.ToString("X16");
        }

        // 10. Pawn schedules, work priorities, player settings & assigned policy IDs
        if (map.mapPawns?.AllPawnsSpawned is { } spawnedPawns)
        {
            ulong schedH = FnvOffset;
            var playerPawns = new List<Pawn>();
            for (int i = 0; i < spawnedPawns.Count; i++)
            {
                var p = spawnedPawns[i];
                if (p != null && !p.Destroyed && p.Faction != null && p.Faction.IsPlayer)
                    playerPawns.Add(p);
            }
            playerPawns.Sort(static (a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            var workDefs = DefDatabase<WorkTypeDef>.AllDefsListForReading;
            Mix(ref schedH, (ulong)playerPawns.Count);
            for (int i = 0; i < playerPawns.Count; i++)
            {
                var p = playerPawns[i];
                Mix(ref schedH, (ulong)(uint)p.thingIDNumber);
                MixPlayerPawnScheduleAndPolicyState(p, workDefs, ref schedH);
            }
            digests["pawn_schedules"] = schedH.ToString("X16");
        }

        // 11. Global Colony Policy Databases (Apparel, Food, Drug, Reading)
        if (Current.Game is { } game)
        {
            ulong polH = FnvOffset;
            bool anyPol = false;
            if (game.outfitDatabase?.AllOutfits is { } outfits)
            {
                anyPol = true;
                var sorted = outfits.Where(static x => x != null).OrderBy(static x => x.id).ToList();
                Mix(ref polH, (ulong)sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    Mix(ref polH, (ulong)(uint)sorted[i].id);
                    MixString(ref polH, sorted[i].label);
                    MixThingFilterDefs(ref polH, sorted[i].filter);
                }
            }
            if (game.foodRestrictionDatabase?.AllFoodRestrictions is { } foods)
            {
                anyPol = true;
                var sorted = foods.Where(static x => x != null).OrderBy(static x => x.id).ToList();
                Mix(ref polH, (ulong)sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    Mix(ref polH, (ulong)(uint)sorted[i].id);
                    MixString(ref polH, sorted[i].label);
                    MixThingFilterDefs(ref polH, sorted[i].filter);
                }
            }
            if (game.drugPolicyDatabase?.AllPolicies is { } drugs)
            {
                anyPol = true;
                var sorted = drugs.Where(static x => x != null).OrderBy(static x => x.id).ToList();
                Mix(ref polH, (ulong)sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    var dp = sorted[i];
                    Mix(ref polH, (ulong)(uint)dp.id);
                    MixString(ref polH, dp.label);
                    ulong xorDrugs = 0UL;
                    ulong sumDrugs = 0UL;
                    int drugCount = 0;
                    for (int di = 0; di < dp.Count; di++)
                    {
                        var entry = dp[di];
                        if (entry?.drug?.defName == null) continue;
                        ulong eh = FnvOffset;
                        MixString(ref eh, entry.drug.defName);
                        Mix(ref eh, entry.allowedForAddiction ? 1UL : 0UL);
                        Mix(ref eh, entry.allowedForJoy ? 1UL : 0UL);
                        Mix(ref eh, (ulong)(uint)entry.takeToInventory);
                        xorDrugs ^= eh;
                        unchecked { sumDrugs += eh; }
                        drugCount++;
                    }
                    Mix(ref polH, (ulong)drugCount);
                    Mix(ref polH, xorDrugs);
                    Mix(ref polH, sumDrugs);
                }
            }
            if (game.readingPolicyDatabase?.AllReadingPolicies is { } readings)
            {
                anyPol = true;
                var sorted = readings.Where(static x => x != null).OrderBy(static x => x.id).ToList();
                Mix(ref polH, (ulong)sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    Mix(ref polH, (ulong)(uint)sorted[i].id);
                    MixString(ref polH, sorted[i].label);
                    MixThingFilterDefs(ref polH, sorted[i].defFilter);
                    MixThingFilterDefs(ref polH, sorted[i].effectFilter);
                }
            }
            if (anyPol)
                digests["policies"] = polH.ToString("X16");
        }

        // 12. Research active project/finished set & WorldObjects structural presence
        {
            ulong rwH = FnvOffset;
            bool anyRw = false;
            if (Current.Game?.researchManager is { } rm)
            {
                anyRw = true;
                MixString(ref rwH, rm.GetProject()?.defName ?? "none");
                var allProj = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
                ulong xorFin = 0UL;
                ulong sumFin = 0UL;
                int finCount = 0;
                if (allProj != null)
                {
                    for (int i = 0; i < allProj.Count; i++)
                    {
                        var rp = allProj[i];
                        if (rp == null || !rp.IsFinished) continue;
                        ulong fh = FnvOffset;
                        MixString(ref fh, rp.defName);
                        xorFin ^= fh;
                        unchecked { sumFin += fh; }
                        finCount++;
                    }
                }
                Mix(ref rwH, (ulong)finCount);
                Mix(ref rwH, xorFin);
                Mix(ref rwH, sumFin);
            }
            if (Current.Game?.World?.worldObjects?.AllWorldObjects is { } worldObjs)
            {
                anyRw = true;
                var sortedWo = new List<RimWorld.Planet.WorldObject>(worldObjs.Count);
                for (int i = 0; i < worldObjs.Count; i++)
                {
                    if (worldObjs[i] != null)
                        sortedWo.Add(worldObjs[i]);
                }
                sortedWo.Sort(static (a, b) => a.ID.CompareTo(b.ID));
                Mix(ref rwH, (ulong)sortedWo.Count);
                for (int i = 0; i < sortedWo.Count; i++)
                {
                    var wo = sortedWo[i];
                    Mix(ref rwH, (ulong)(uint)wo.ID);
                    MixString(ref rwH, wo.def?.defName);
                    Mix(ref rwH, wo.Tile.Valid ? (ulong)(uint)wo.Tile.tileId : ulong.MaxValue);
                    Mix(ref rwH, (ulong)(uint)(wo.Faction?.loadID ?? -1));
                }
            }
            if (anyRw)
                digests["research_and_world"] = rwH.ToString("X16");
        }

        return digests;
    }

    private static void MixStorageSettings(ref ulong h, StorageSettings? settings)
    {
        if (settings == null)
        {
            Mix(ref h, 0UL);
            return;
        }
        Mix(ref h, 1UL);
        Mix(ref h, (ulong)(uint)settings.Priority);
        MixThingFilterDefs(ref h, settings.filter);
    }

    private static void MixThingFilterDefs(ref ulong h, ThingFilter? filter)
    {
        if (filter == null)
        {
            Mix(ref h, 0UL);
            return;
        }
        ulong xorDefs = 0UL;
        ulong sumDefs = 0UL;
        int count = 0;
        foreach (var td in filter.AllowedThingDefs)
        {
            if (td?.defName == null) continue;
            ulong dh = FnvOffset;
            MixString(ref dh, td.defName);
            xorDefs ^= dh;
            unchecked { sumDefs += dh; }
            count++;
        }
        Mix(ref h, (ulong)count);
        Mix(ref h, xorDefs);
        Mix(ref h, sumDefs);
        var hp = filter.AllowedHitPointsPercents;
        Mix(ref h, (ulong)(uint)Math.Clamp((int)MathF.Round(hp.min * 100f), 0, 100));
        Mix(ref h, (ulong)(uint)Math.Clamp((int)MathF.Round(hp.max * 100f), 0, 100));
        var qr = filter.AllowedQualityLevels;
        Mix(ref h, (ulong)(uint)qr.min);
        Mix(ref h, (ulong)(uint)qr.max);
    }

    internal static void MixPlayerPawnScheduleAndPolicyState(Pawn? pawn, IReadOnlyList<WorkTypeDef>? workDefs, ref ulong schedH)
    {
        if (pawn == null || pawn.Destroyed)
            return;

        bool isPlayer = false;
        try { isPlayer = pawn.Faction is { IsPlayer: true }; }
        catch { return; }
        if (!isPlayer)
            return;

        try
        {
            if (pawn.workSettings is { EverWork: true, Initialized: true } ws && workDefs != null)
            {
                Mix(ref schedH, 1UL);
                for (int wi = 0; wi < workDefs.Count; wi++)
                {
                    var wd = workDefs[wi];
                    if (wd == null) continue;
                    MixString(ref schedH, wd.defName);
                    Mix(ref schedH, (ulong)(uint)ws.GetPriority(wd));
                }
            }
            else
            {
                Mix(ref schedH, 0UL);
            }
        }
        catch { }

        try
        {
            if (pawn.timetable?.times is { } times)
            {
                Mix(ref schedH, (ulong)times.Count);
                for (int ti = 0; ti < times.Count; ti++)
                    MixString(ref schedH, times[ti]?.defName);
            }
        }
        catch { }

        try
        {
            if (pawn.playerSettings is { } ps)
            {
                Mix(ref schedH, (ulong)(uint)ps.medCare);
                Mix(ref schedH, ps.selfTend ? 1UL : 0UL);
                Mix(ref schedH, (ulong)(uint)ps.hostilityResponse);
                int areaId = -1;
                try { areaId = ps.AreaRestrictionInPawnCurrentMap?.ID ?? -1; } catch { }
                Mix(ref schedH, (ulong)(uint)areaId);
                Mix(ref schedH, (ulong)(uint)(ps.Master?.thingIDNumber ?? -1));
            }
        }
        catch { }

        if (Current.Game != null)
        {
            try { Mix(ref schedH, (ulong)(uint)(pawn.outfits?.CurrentApparelPolicy?.id ?? -1)); } catch { }
            try { Mix(ref schedH, (ulong)(uint)(pawn.foodRestriction?.CurrentFoodPolicy?.id ?? -1)); } catch { }
            try { Mix(ref schedH, (ulong)(uint)(pawn.drugs?.CurrentPolicy?.id ?? -1)); } catch { }
            try { Mix(ref schedH, (ulong)(uint)(pawn.reading?.CurrentPolicy?.id ?? -1)); } catch { }
        }
    }
}
