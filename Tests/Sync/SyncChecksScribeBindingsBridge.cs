extern alias Runtime;
using System.Collections;
using System.Reflection;
using Verse;

namespace RimCoop.Sync;

/// <summary>
/// Test-only bridge allowing standalone linked ThingScribeSerializer.ThingsAndComps.cs
/// and CompSchemaRegistry.cs in SyncChecks.csproj to invoke Runtime::RimCoop.Sync.SectorIntegrityReconciler's
/// pure-IL Scribe field-binding analyzer without prematurely initializing 0Harmony-dependent runtime types
/// (such as ClientAnimationDriver) before SyncChecks loads 0Harmony.dll.
/// </summary>
internal static class SectorIntegrityReconciler
{
    private static readonly MethodInfo? GetBindingsMethod =
        typeof(Runtime::RimCoop.Sync.SectorIntegrityReconciler).GetMethod(
            "GetCachedCompScribeFieldBindings",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

    internal static FieldInfo[] GetPersistedDigestFields(Type compType)
    {
        var fallback = new List<FieldInfo>();
        for (Type? t = compType; t != null && t != typeof(ThingComp) && t != typeof(object); t = t.BaseType)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                if (f.IsInitOnly || f.IsLiteral || f.IsDefined(typeof(UnsavedAttribute), inherit: true))
                    continue;
                fallback.Add(f);
            }
        }
        return fallback.ToArray();
    }

    internal static FieldInfo[] GetDirtyScanDigestFields(Type compType, out bool isProvablyCovered)
    {
        isProvablyCovered = false;
        return Array.Empty<FieldInfo>();
    }

    internal static Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>? GetCachedCompScribeFieldBindings(Type compType)
    {
        if (GetBindingsMethod?.Invoke(null, [compType]) is not IDictionary rawDict)
            return null;

        var result = new Dictionary<(Module Module, int MetadataToken), CompScribeFieldBinding>(rawDict.Count);
        foreach (DictionaryEntry entry in rawDict)
        {
            if (entry.Key is not ValueTuple<Module, int> key || entry.Value == null)
                continue;
            var vt = entry.Value.GetType();
            string? xmlLabel = vt.GetProperty("XmlLabel")?.GetValue(entry.Value) as string;
            bool hasLabel = vt.GetProperty("HasProvableLabel")?.GetValue(entry.Value) is true;
            bool hasDefault = vt.GetProperty("HasProvableDefault")?.GetValue(entry.Value) is true;
            object? defaultVal = vt.GetProperty("DefaultValue")?.GetValue(entry.Value);
            bool isAmbiguous = vt.GetProperty("IsAmbiguous")?.GetValue(entry.Value) is true;
            result[key] = new CompScribeFieldBinding(xmlLabel, hasLabel, hasDefault, defaultVal, isAmbiguous);
        }
        return result;
    }
}
