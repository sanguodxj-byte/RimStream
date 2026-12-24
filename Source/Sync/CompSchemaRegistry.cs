using System.Collections.Concurrent;
using System.Reflection;
using RimWorld;
using Verse;

namespace RimCoop.Sync;

/// <summary>
/// Provable Scribe XML binding extracted for a single <see cref="ThingComp"/> field (T6-05a).
/// </summary>
internal readonly record struct CompScribeFieldBinding(
    string? XmlLabel,
    bool HasProvableLabel,
    bool HasProvableDefault,
    object? DefaultValue,
    bool IsAmbiguous)
{
    internal static CompScribeFieldBinding Ambiguous => new(null, false, false, null, true);
}

/// <summary>
/// Precomputed metadata for a single persisted field on a <see cref="ThingComp"/>.
/// Shared across digest computation, dirty scanning, Scribe XML omitted-default reset,
/// cross-reference rebinding, and scalar delta sync.
/// </summary>
internal readonly record struct CompFieldSchema(
    FieldInfo Field,
    bool IsThingReference,
    bool IsNonThingLoadReference,
    bool IsThingReferenceList,
    bool IsOmittedDefaultResetEligible,
    bool IsFastDigestable,
    ScalarFieldKind? ScalarKind,
    bool HasScribeBinding,
    CompScribeFieldBinding ScribeBinding);

/// <summary>
/// Immutable, cached per-type persisted schema for a <see cref="ThingComp"/>.
/// </summary>
internal sealed class CompTypeSchema
{
    public Type CompType { get; }
    public FieldInfo[] PersistedFields { get; }
    public FieldInfo[] DirtyScanFields { get; }
    public bool IsDirtyScanProvablyCovered { get; }
    public IReadOnlyDictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>? ScribeBindings { get; }
    public CompFieldSchema[] Fields { get; }
    public bool IsCustomAppearanceColorComp { get; }
    public FieldInfo[] NullableColorFields { get; }
    public FieldInfo[] NullableColorListFields { get; }
    public (FieldInfo Field, ScalarFieldKind Kind)[] ScalarFields { get; }

    internal CompTypeSchema(
        Type compType,
        FieldInfo[] persistedFields,
        FieldInfo[] dirtyScanFields,
        bool isDirtyScanProvablyCovered,
        IReadOnlyDictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>? scribeBindings,
        CompFieldSchema[] fields,
        bool isCustomAppearanceColorComp,
        FieldInfo[] nullableColorFields,
        FieldInfo[] nullableColorListFields,
        (FieldInfo Field, ScalarFieldKind Kind)[] scalarFields)
    {
        CompType = compType;
        PersistedFields = persistedFields;
        DirtyScanFields = dirtyScanFields;
        IsDirtyScanProvablyCovered = isDirtyScanProvablyCovered;
        ScribeBindings = scribeBindings;
        Fields = fields;
        IsCustomAppearanceColorComp = isCustomAppearanceColorComp;
        NullableColorFields = nullableColorFields;
        NullableColorListFields = nullableColorListFields;
        ScalarFields = scalarFields;
    }

    public bool HasNullableColorFields =>
        NullableColorFields.Length > 0 || NullableColorListFields.Length > 0;
}

/// <summary>
/// Single authoritative per-type <see cref="ThingComp"/> schema registry unifying field classification,
/// Scribe IL binding lookup, omitted-default reset eligibility, nullable color schema detection,
/// fast dirty-scan eligibility, and default-instance value resolution across
/// <see cref="SectorIntegrityReconciler"/>, <see cref="ThingScribeSerializer"/>,
/// <see cref="ComponentScalarDeltaSync"/>, and <see cref="TargetedIntegrityRepairer"/>.
/// </summary>
internal static class CompSchemaRegistry
{
    private static readonly ConcurrentDictionary<Type, CompTypeSchema> SchemaCache = new();
    private static readonly ConcurrentDictionary<Type, object?> DefaultCompInstanceCache = new();

    internal static CompTypeSchema Get(Type compType)
    {
        ArgumentNullException.ThrowIfNull(compType);
        return SchemaCache.GetOrAdd(compType, BuildSchema);
    }

    internal static void ClearCacheForTest()
    {
        SchemaCache.Clear();
        DefaultCompInstanceCache.Clear();
    }

    internal static bool IsThingReferenceListFieldType(Type fieldType) =>
        fieldType.IsGenericType &&
        fieldType.GetGenericTypeDefinition() == typeof(List<>) &&
        typeof(Thing).IsAssignableFrom(fieldType.GetGenericArguments()[0]);

    internal static bool IsOmittedDefaultResetEligibleFieldType(Type fieldType)
    {
        if (fieldType == typeof(string) || typeof(Def).IsAssignableFrom(fieldType))
            return true;
        if (!fieldType.IsValueType)
            return false;
        // Skip Nullable<T> so omitted optional structs like Color? are not unexpectedly nulled out
        // when a comp expects a non-null fallback (e.g., color channels).
        if (Nullable.GetUnderlyingType(fieldType) != null)
            return false;
        if (fieldType.IsPrimitive || fieldType.IsEnum)
            return true;
        return fieldType == typeof(IntRange) || fieldType == typeof(FloatRange);
    }

    internal static bool IsProvablyFastDigestableType(Type fieldType)
    {
        Type t = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        if (t == typeof(bool) || t == typeof(byte) || t == typeof(sbyte) ||
            t == typeof(short) || t == typeof(ushort) || t == typeof(int) ||
            t == typeof(uint) || t == typeof(long) || t == typeof(ulong) ||
            t == typeof(float) || t == typeof(double) || t == typeof(string) ||
            t.IsEnum || typeof(Def).IsAssignableFrom(t) ||
            t == typeof(IntVec3) || t == typeof(IntRange) || t == typeof(FloatRange) ||
            t == typeof(UnityEngine.Color) ||
            typeof(Thing).IsAssignableFrom(t))
        {
            return true;
        }
        if (typeof(ILoadReferenceable).IsAssignableFrom(t) &&
            !typeof(IExposable).IsAssignableFrom(t))
        {
            return true;
        }
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
        {
            Type elem = t.GetGenericArguments()[0];
            return elem == typeof(int) || elem == typeof(float) || elem == typeof(bool) ||
                   elem == typeof(string) || elem.IsEnum ||
                   typeof(Def).IsAssignableFrom(elem) ||
                   typeof(Thing).IsAssignableFrom(elem);
        }
        return false;
    }

    internal static ScalarFieldKind? ClassifyScalarFieldType(Type fieldType)
    {
        if (fieldType == typeof(int)) return ScalarFieldKind.Int32;
        if (fieldType == typeof(float)) return ScalarFieldKind.Single;
        if (fieldType == typeof(bool)) return ScalarFieldKind.Boolean;
        if (fieldType.IsEnum && Enum.GetUnderlyingType(fieldType) == typeof(int)) return ScalarFieldKind.EnumInt32;
        if (fieldType == typeof(IntRange)) return ScalarFieldKind.IntRange;
        if (fieldType == typeof(FloatRange)) return ScalarFieldKind.FloatRange;
        return null;
    }

    internal static bool IsNullableColorListType(Type ft)
    {
        if (!typeof(System.Collections.IList).IsAssignableFrom(ft))
            return false;
        if (ft.IsArray)
            return ft.GetElementType() == typeof(UnityEngine.Color?);
        for (Type? cur = ft; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(List<>))
                return cur.GetGenericArguments()[0] == typeof(UnityEngine.Color?);
        }
        return false;
    }

    internal static object? GetPersistedFieldDefaultValue(Type compType, FieldInfo field)
    {
        var defaultInstance = DefaultCompInstanceCache.GetOrAdd(compType, static t =>
        {
            try { return Activator.CreateInstance(t); }
            catch { return null; }
        });
        if (defaultInstance != null)
        {
            try { return field.GetValue(defaultInstance); }
            catch { }
        }
        return GetPersistedFieldDefaultValue(field.FieldType);
    }

    internal static object? GetPersistedFieldDefaultValue(Type fieldType)
    {
        if (!fieldType.IsValueType)
            return null;
        if (fieldType.IsEnum)
            return Enum.ToObject(fieldType, 0);
        return Activator.CreateInstance(fieldType);
    }

    private static CompTypeSchema BuildSchema(Type compType)
    {
        FieldInfo[] persistedFields = SectorIntegrityReconciler.GetPersistedDigestFields(compType);
        FieldInfo[] dirtyScanFields = SectorIntegrityReconciler.GetDirtyScanDigestFields(compType, out bool dirtyCovered);
        var scribeBindings = SectorIntegrityReconciler.GetCachedCompScribeFieldBindings(compType);

        var fieldSchemas = new CompFieldSchema[persistedFields.Length];
        List<(FieldInfo Field, ScalarFieldKind Kind)>? scalarFields = null;

        for (int i = 0; i < persistedFields.Length; i++)
        {
            var pf = persistedFields[i];
            Type ft = pf.FieldType;
            bool isThingRef = typeof(Thing).IsAssignableFrom(ft);
            bool isNonThingLoadRef = !isThingRef &&
                                     typeof(ILoadReferenceable).IsAssignableFrom(ft) &&
                                     !typeof(Def).IsAssignableFrom(ft);
            bool isThingRefList = !isThingRef && !isNonThingLoadRef && IsThingReferenceListFieldType(ft);
            bool omittedEligible = IsOmittedDefaultResetEligibleFieldType(ft);
            bool fastDigestable = IsProvablyFastDigestableType(ft);
            ScalarFieldKind? scalarKind = (!pf.IsStatic && !pf.IsInitOnly) ? ClassifyScalarFieldType(ft) : null;

            CompScribeFieldBinding binding = default;
            bool hasBinding = scribeBindings != null &&
                              scribeBindings.TryGetValue((pf.Module, pf.MetadataToken), out binding);

            fieldSchemas[i] = new CompFieldSchema(
                Field: pf,
                IsThingReference: isThingRef,
                IsNonThingLoadReference: isNonThingLoadRef,
                IsThingReferenceList: isThingRefList,
                IsOmittedDefaultResetEligible: omittedEligible,
                IsFastDigestable: fastDigestable,
                ScalarKind: scalarKind,
                HasScribeBinding: hasBinding,
                ScribeBinding: binding);

            if (scalarKind.HasValue)
                (scalarFields ??= new List<(FieldInfo, ScalarFieldKind)>()).Add((pf, scalarKind.Value));
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        List<FieldInfo>? nullableColorFields = null;
        List<FieldInfo>? nullableColorListFields = null;
        bool hasColorChannels = false;

        for (Type? cur = compType; cur != null && cur != typeof(ThingComp) && cur != typeof(object); cur = cur.BaseType)
        {
            var declared = cur.GetFields(flags | BindingFlags.DeclaredOnly);
            for (int i = 0; i < declared.Length; i++)
            {
                var field = declared[i];
                if (field.IsInitOnly || field.IsLiteral || field.Name == "parent")
                    continue;

                Type ft = field.FieldType;
                if (ft == typeof(UnityEngine.Color?))
                {
                    (nullableColorFields ??= new List<FieldInfo>()).Add(field);
                }
                else if (IsNullableColorListType(ft))
                {
                    (nullableColorListFields ??= new List<FieldInfo>()).Add(field);
                }
                else if (string.Equals(field.Name, "colorChannels", StringComparison.Ordinal))
                {
                    hasColorChannels = true;
                }
            }
        }

        var colorScalars = nullableColorFields?.ToArray() ?? Array.Empty<FieldInfo>();
        var colorLists = nullableColorListFields?.ToArray() ?? Array.Empty<FieldInfo>();
        bool isCustomAppearance = ThingScribeSerializer.IsNonCoreModType(compType) &&
                                  (colorScalars.Length > 0 || colorLists.Length > 0 || hasColorChannels);

        return new CompTypeSchema(
            compType: compType,
            persistedFields: persistedFields,
            dirtyScanFields: dirtyScanFields,
            isDirtyScanProvablyCovered: dirtyCovered,
            scribeBindings: scribeBindings,
            fields: fieldSchemas,
            isCustomAppearanceColorComp: isCustomAppearance,
            nullableColorFields: colorScalars,
            nullableColorListFields: colorLists,
            scalarFields: scalarFields?.ToArray() ?? Array.Empty<(FieldInfo, ScalarFieldKind)>());
    }
}
