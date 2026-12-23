using System.Reflection;
using RimCoop.Commands;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Core;

internal enum CapabilityEvidence { Registered, Candidate, Review }
internal enum CoverageOutcome { UniversalPass, AdapterRequired, Degraded, Failed, Untested }
internal sealed record CapabilityFinding(CapabilityEvidence Evidence, string Feature, string Owner);
internal sealed record ModCapabilities(string Package, string Name, int Assemblies, int Types, CapabilityFinding[] Findings);
internal sealed record CoverageSample(string Dimension, string Target, CapabilityEvidence StaticEvidence, CoverageOutcome? ExecutedOutcome);
internal sealed record CoverageBreakdown(int TotalSamples, int UniversalPass, int AdapterRequired, int Degraded, int Failed, int Untested);
internal sealed record ModCoverageSummary(
    string ManifestLabel,
    int PackageCount,
    CoverageBreakdown Interaction,
    CoverageBreakdown State,
    CoverageBreakdown Presentation);

// A snapshot of registration metadata, not a compatibility score. Do not instantiate
// mod classes, inspect static values, load DLLs from disk or invoke gameplay methods.
internal sealed class ModCapabilityScanner
{
    private readonly Dictionary<Assembly, HashSet<CapabilityFinding>> bindings = new();
    private readonly HashSet<Type> projections = new();
    private readonly HashSet<(Type, string)> staticBindings = new();
    private readonly Dictionary<Assembly, (int Types, CapabilityFinding[] Findings)> cache = new();

    internal ModCapabilityScanner()
    {
        void Add(Type? type, string feature, bool installed = true)
        {
            if (type == null) return;
            if (!bindings.TryGetValue(type.Assembly, out var set)) bindings[type.Assembly] = set = new();
            set.Add(new(installed ? CapabilityEvidence.Registered : CapabilityEvidence.Review, feature, type.FullName ?? type.Name));
        }

        foreach (var (type, method, installed) in UniversalActionRelay.RegistrationDetails())
            Add(type, (installed ? "Relay." : "RelayMismatch.") + method, installed);
        foreach (var (action, type) in HostInteractionBus.Registrations) Add(type, "Transaction." + action);
        foreach (var type in HostInteractionBus.UnavailableInputs) Add(type, "DisabledInput", false);
        foreach (var type in DynamicDefinitionLifecycle.RegisteredTypes) Add(type, "DynamicDef");
        foreach (var type in PawnVisualRegistry.RegisteredTypes) Add(type, "PawnVisual");
        foreach (var adapter in MapVisualRegistry.All)
        {
            projections.Add(adapter.Type);
            Add(adapter.Type, (adapter is RuntimePresentation ? "RuntimeState" : "MapVisual") +
                $" #{adapter.Channel} v{adapter.Version}");
        }
        foreach (var (type, feature) in DeclarativeHudAndStaticSync.RegistrationDetails())
        {
            const string prefix = "SharedStatic.";
            if (feature.StartsWith(prefix, StringComparison.Ordinal)) staticBindings.Add((type, feature[prefix.Length..]));
            Add(type, feature);
        }
    }

    internal static ModCoverageSummary SummarizeCoverage(string manifestLabel, int packageCount, IEnumerable<CoverageSample> samples)
    {
        CoverageBreakdown Bucket(string dimension)
        {
            int total = 0, universal = 0, adapter = 0, degraded = 0, failed = 0, untested = 0;
            foreach (var sample in samples)
            {
                if (!string.Equals(sample.Dimension, dimension, StringComparison.OrdinalIgnoreCase)) continue;
                total++;
                // Static scan findings (Candidate/Review/Registered) without an executed runtime result NEVER count as pass.
                switch (sample.ExecutedOutcome)
                {
                    case CoverageOutcome.UniversalPass: universal++; break;
                    case CoverageOutcome.AdapterRequired: adapter++; break;
                    case CoverageOutcome.Degraded: degraded++; break;
                    case CoverageOutcome.Failed: failed++; break;
                    default: untested++; break;
                }
            }
            return new(total, universal, adapter, degraded, failed, untested);
        }

        return new(manifestLabel, packageCount, Bucket("Interaction"), Bucket("State"), Bucket("Presentation"));
    }

    internal ModCapabilities Scan(string package, string name, IEnumerable<Assembly> assemblies)
    {
        var found = new HashSet<CapabilityFinding>();
        int count = 0, types = 0;
        foreach (var assembly in assemblies.Distinct())
        {
            count++;
            if (!cache.TryGetValue(assembly, out var result))
                cache[assembly] = result = Inspect(assembly);
            types += result.Types;
            found.UnionWith(result.Findings);
        }
        return new(package, name, count, types, found.OrderBy(f => f.Evidence)
            .ThenBy(f => f.Feature, StringComparer.Ordinal).ThenBy(f => f.Owner, StringComparer.Ordinal).ToArray());
    }

    private (int Types, CapabilityFinding[] Findings) Inspect(Assembly assembly)
    {
        var found = bindings.TryGetValue(assembly, out var bound) ? new HashSet<CapabilityFinding>(bound) : new();
        var label = assembly.GetName().Name ?? "?";
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.OfType<Type>().ToArray();
            found.Add(new(CapabilityEvidence.Review, "PartialTypeLoad", label));
        }
        catch (Exception ex)
        {
            found.Add(new(CapabilityEvidence.Review, ex.GetType().Name, label));
            return (0, found.ToArray());
        }
        foreach (var type in types)
        {
            try { InspectType(type, found); }
            catch (Exception ex)
            {
                found.Add(new(CapabilityEvidence.Review, "Metadata." + ex.GetType().Name, type.Name));
            }
        }
        return (types.Length, found.ToArray());
    }

    private void InspectType(Type type, HashSet<CapabilityFinding> found)
    {
        if (type.IsInterface || type.ContainsGenericParameters || type.IsEnum || type.Name.StartsWith('<')) return;
        void Add(string feature, CapabilityEvidence evidence = CapabilityEvidence.Candidate) =>
            found.Add(new(evidence, feature, type.FullName ?? type.Name));
        const BindingFlags fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var f in type.GetFields(fields))
            if (!f.IsLiteral && !f.IsInitOnly && !f.Name.StartsWith('<') &&
                !staticBindings.Contains((type, f.Name)) &&
                (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string)))
                Add("MutableStatic." + f.Name, CapabilityEvidence.Review);
        if (type.IsAbstract) return;
        if (typeof(Designator).IsAssignableFrom(type)) Add("Designator");
        else if (typeof(Command).IsAssignableFrom(type)) Add("Command");
        else if (typeof(Gizmo).IsAssignableFrom(type)) Add("CustomGizmo", CapabilityEvidence.Review);
        if (typeof(ITab).IsAssignableFrom(type)) Add("ITab");
        if (typeof(Window).IsAssignableFrom(type))
        {
            if (UniversalTransferableRelay.IsRegisteredCargoWindow(type)) Add("CargoWindow", CapabilityEvidence.Registered);
            else Add("Window");
        }

        bool comp = typeof(ThingComp).IsAssignableFrom(type);
        bool global = typeof(MapComponent).IsAssignableFrom(type) || typeof(GameComponent).IsAssignableFrom(type) ||
            typeof(WorldComponent).IsAssignableFrom(type);
        if (!comp && !global) return;
        const BindingFlags methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var expose = type.GetMethod(comp ? "PostExposeData" : "ExposeData", methods, null, Type.EmptyTypes, null);
        var owner = expose?.DeclaringType;
        if (owner != null && owner.Assembly != typeof(ThingComp).Assembly && expose!.IsVirtual &&
            expose.GetBaseDefinition().DeclaringType != owner)
            Add(comp ? "ThingComp.Scribe" : "Global.Scribe");
        foreach (var entry in new[] { ComponentEntryKind.Update, ComponentEntryKind.OnGui })
        {
            if (!ComponentEffectAnalysis.EntryMethods(type, entry).Any()) continue;
            var decision = MirrorUpdatePolicy.InspectForReport(type, entry, MapVisualRegistry.Owns(type, entry));
            Add(decision.ReportKey + "." + decision.Kind + "." + decision.Execution,
                decision.Analysis.Certainty == ComponentEffectCertainty.Incomplete ? CapabilityEvidence.Review : CapabilityEvidence.Candidate);
        }
        if (!global || MapVisualRegistry.Owns(type)) return;
        if (type.GetMethods(methods | BindingFlags.DeclaredOnly).Any(m => m.IsVirtual &&
            m.Name is "MapComponentUpdate" or "MapComponentOnGUI" or "MapComponentDraw" or
                "GameComponentUpdate" or "GameComponentOnGUI" or "WorldComponentUpdate" or "WorldComponentOnGUI"))
            Add("TransientUI", CapabilityEvidence.Review);
    }
}
