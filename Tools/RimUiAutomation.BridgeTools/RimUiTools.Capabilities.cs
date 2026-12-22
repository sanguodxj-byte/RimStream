using System.Reflection;
using RimBridgeServer.Sdk;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed record CapabilityCandidate(string type, string capability, string[] scenarios, string status = "NOT_RUN");
public sealed record AssemblyInventory(string name, string moduleId, CapabilityCandidate[] candidates, string[] errors);

/// <summary>Metadata only. Never instantiate mod types or evaluate property getters.</summary>
public static class CapabilityDiscovery
{
    public static CapabilityCandidate? Describe(Type type)
    {
        if (type.IsAbstract || type.ContainsGenericParameters || !type.IsClass) return null;
        CapabilityCandidate Row(string capability, params string[] scenarios) =>
            new(type.FullName ?? type.Name, capability, scenarios);
        CapabilityCandidate Component(Type root, string expose, params string[] updates)
        {
            var overrides = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.IsVirtual && m.DeclaringType != root && m.GetBaseDefinition().DeclaringType == root)
                .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            var scenarios = new List<string> {
                overrides.Contains(expose) ? "state.roundtrip" : "state.transient-review",
                updates.Any(overrides.Contains) ? "lifecycle.side-effects" : "lifecycle.load"
            };
            if (root == typeof(Gene) || root == typeof(AbilityComp) || root == typeof(HediffComp) || root == typeof(WorldObjectComp))
                scenarios.Add("relay.identity");
            foreach (string m in new[] { "CompGetGizmosExtra", "CompGetWornGizmosExtra", "CompGetGizmos",
                "GetGizmos", "CompFloatMenuOptions", "CompMultiSelectFloatMenuOptions", "GetFloatMenuOptions", "GetCaravanGizmos" })
                if (overrides.Contains(m)) scenarios.Add("ui." + m);
            return Row(root.Name, scenarios.ToArray());
        }

        if (typeof(MapComponent).IsAssignableFrom(type)) return Component(typeof(MapComponent), "ExposeData", "MapComponentUpdate", "MapComponentTick");
        if (typeof(GameComponent).IsAssignableFrom(type)) return Component(typeof(GameComponent), "ExposeData", "GameComponentUpdate", "GameComponentTick");
        if (typeof(WorldComponent).IsAssignableFrom(type)) return Component(typeof(WorldComponent), "ExposeData", "WorldComponentUpdate", "WorldComponentTick");
        if (typeof(ThingComp).IsAssignableFrom(type)) return Component(typeof(ThingComp), "PostExposeData", "CompTick", "CompTickInterval", "CompTickRare", "CompTickLong");
        if (typeof(HediffComp).IsAssignableFrom(type)) return Component(typeof(HediffComp), "CompExposeData", "CompPostTick", "CompPostTickInterval");
        if (typeof(AbilityComp).IsAssignableFrom(type)) return Component(typeof(AbilityComp), "PostExposeData", "CompTick", "CompTickInterval");
        if (typeof(Gene).IsAssignableFrom(type)) return Component(typeof(Gene), "ExposeData", "Tick", "TickInterval");
        if (typeof(WorldObjectComp).IsAssignableFrom(type)) return Component(typeof(WorldObjectComp), "PostExposeData", "CompTick", "CompTickInterval");
        if (typeof(Designator).IsAssignableFrom(type)) return Row("Designator", "designation.single", "designation.drag");
        if (typeof(Command_Toggle).IsAssignableFrom(type)) return Row("Toggle", "toggle.single", "toggle.mixed-group");
        if (typeof(Command_Target).IsAssignableFrom(type) || typeof(Command_VerbTarget).IsAssignableFrom(type))
            return Row("Target", "target.confirm", "target.cancel");
        if (typeof(Command).IsAssignableFrom(type)) return Row("Command", "command.native-vs-remote");
        if (typeof(Gizmo).IsAssignableFrom(type)) return Row("Gizmo", "command.native-vs-remote");
        if (typeof(ITab).IsAssignableFrom(type)) return Row("ITab", "inspect.edit", "inspect.concurrent-edit");
        if (typeof(Window).IsAssignableFrom(type)) return Row("Window", "window.confirm", "window.cancel");
        if (typeof(FloatMenuOptionProvider).IsAssignableFrom(type)) return Row("Menu", "menu.available", "menu.invalidated");
        return null;
    }

    public static AssemblyInventory Inspect(Assembly assembly)
    {
        var errors = new List<string>();
        var found = new List<CapabilityCandidate>();
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e)
        {
            types = e.Types;
            errors.Add($"partial type load ({types.Count(t => t == null)} unavailable)");
        }
        catch (Exception e)
        {
            types = [];
            errors.Add(e.GetType().Name);
        }
        foreach (var type in types)
        {
            if (type == null) continue;
            try { if (Describe(type) is { } candidate) found.Add(candidate); }
            catch (Exception e) { errors.Add($"{type.Name}: {e.GetType().Name}"); }
        }
        return new(assembly.GetName().Name ?? "", assembly.ManifestModule.ModuleVersionId.ToString(),
            found.OrderBy(c => c.type, StringComparer.Ordinal).ToArray(), errors.ToArray());
    }
}

public sealed partial class RimUiTools
{
#if RIMCOOP_CHECKS
    [Tool("rimcoop/discover_capabilities",
#else
    [Tool("rimui/discover_capabilities",
#endif
        Description = "Read loaded mod assemblies in load order. Returns candidate scenarios only. Does not invoke mod commands or edit the map.",
        ResultDescription = "{ ok, totalPackages, nextOffset, packages: [{ packageId, assemblies, status }] }")]
    public Task<object> DiscoverCapabilities(IRimBridgeContext ctx,
        [ToolParameter(Description = "First package index, zero based.", Required = false)] int offset = 0,
        [ToolParameter(Description = "Number of packages, 1 to 32.", Required = false)] int limit = 8,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            if (!PlayDataLoader.Loaded) return new { ok = false, error = "Play data not loaded" };
            var mods = LoadedModManager.RunningModsListForReading;
            if (offset < 0 || offset > mods.Count || limit < 1 || limit > 32)
                return new { ok = false, error = "Invalid offset or limit" };
            var packages = mods.Skip(offset).Take(limit).Select(mod =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var assemblies = mod.assemblies.loadedAssemblies.Select(CapabilityDiscovery.Inspect).ToArray();
                string status = assemblies.Any(a => a.errors.Length > 0) ? "PARTIAL"
                    : assemblies.Length == 0 ? "NO_ASSEMBLIES"
                    : assemblies.All(a => a.candidates.Length == 0) ? "NO_MATCH" : "NOT_RUN";
                return new { packageId = mod.PackageId, rootDir = mod.RootDir, name = mod.Name, assemblies, status };
            }).ToArray();
            int next = offset + packages.Length;
            return new { ok = true, totalPackages = mods.Count, nextOffset = next < mods.Count ? next : -1, packages };
        }, cancellationToken);
}
