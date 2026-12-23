extern alias Runtime;
using System.Collections;
using System.Reflection;

namespace RimCoop.Sync;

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
/// Test-only bridge allowing standalone linked ThingScribeSerializer.ThingsAndComps.cs
/// in SyncChecks.csproj to invoke the real Runtime::RimCoop.Sync.SectorIntegrityReconciler
/// Scribe field-binding analyzer without pulling Host/Net/Mirror/UI sources into SyncChecks.
/// </summary>
internal static class SectorIntegrityReconciler
{
    private static readonly MethodInfo? GetBindingsMethod =
        typeof(Runtime::RimCoop.Sync.SectorIntegrityReconciler).GetMethod(
            "GetCachedCompScribeFieldBindings",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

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
