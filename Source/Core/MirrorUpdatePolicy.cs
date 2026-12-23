using System.Collections.Concurrent;
using RimCoop.Mirror;
using RimCoop.Sync;
using Verse;

namespace RimCoop.Core;

internal enum MirrorUpdateExecution
{
    ExistingProtection,
    ReadOnly,
    RegisteredVisualProvider,
}

internal sealed record MirrorUpdateDecision(
    Type Type,
    ComponentEntryKind Entry,
    ComponentEffectKind Kind,
    MirrorUpdateExecution Execution,
    bool IsReadOnly,
    string Reason,
    ComponentEffectReport Analysis)
{
    internal string ReportKey => Entry == ComponentEntryKind.Update ? "ComponentUpdateEffect" : "ComponentOnGuiEffect";
    internal string ReportValue => $"{Kind}:{Execution}:{Reason}";
}

/// <summary>Maps bounded analysis to a conservative entry-point decision. It never selects a method by text alone to invoke remotely.</summary>
internal static class MirrorUpdatePolicy
{
    private static readonly ConcurrentDictionary<(Type, ComponentEntryKind), MirrorUpdateDecision> Decisions = new();
    private static long _cacheHits;

    internal static int CachedDecisionCount => Decisions.Count;
    internal static long CacheHitCount => Interlocked.Read(ref _cacheHits);

    /// <summary>Installs or updates the live mirror policy decision for an entry point.</summary>
    internal static MirrorUpdateDecision AnalyzeAtBindingOrScan(Type type, ComponentEntryKind entry, bool hasSafeVisualProvider = false)
    {
        var result = Evaluate(type, entry, hasSafeVisualProvider);
        Decisions[(type, entry)] = result;
        return result;
    }

    /// <summary>
    /// Returns the currently bound live decision for reporting, or computes a temporary
    /// decision without mutating or removing the live policy cache.
    /// </summary>
    internal static MirrorUpdateDecision InspectForReport(Type type, ComponentEntryKind entry, bool hasSafeVisualProvider = false)
    {
        if (Decisions.TryGetValue((type, entry), out var bound))
            return bound;
        return Evaluate(type, entry, hasSafeVisualProvider);
    }

    internal static bool TryGetDecision(Type type, ComponentEntryKind entry, out MirrorUpdateDecision decision)
    {
        if (Decisions.TryGetValue((type, entry), out decision!))
        {
            Interlocked.Increment(ref _cacheHits);
            return true;
        }
        decision = null!;
        return false;
    }

    internal static MirrorUpdateDecision Evaluate(Type type, ComponentEntryKind entry, bool hasSafeVisualProvider = false)
    {
        var report = ComponentEffectAnalysis.Analyze(type, entry);
        var kind = Classify(report);
        var execution = MirrorUpdateExecution.ExistingProtection;
        bool readOnly = false;
        string reason = "send through the existing mirror safety and fault boundary";
        if (report.Certainty == ComponentEffectCertainty.Incomplete || report.Has(ComponentEffectFlags.Unresolved))
            reason = "unresolved IL or budget limit: preserve existing protection";
        else if (kind == ComponentEffectKind.InputAndWorldMutation && !report.Has(ComponentEffectFlags.Display))
        {
            execution = MirrorUpdateExecution.ReadOnly;
            readOnly = true;
            reason = "input-driven world mutation on a mirror client: only the requesting host action may settle it";
        }
        else if (hasSafeVisualProvider && report.Has(ComponentEffectFlags.Display))
        {
            readOnly = true;
            execution = MirrorUpdateExecution.RegisteredVisualProvider;
            reason = "display owned by the registered visual provider; retain authoritative input and side-effect protection";
        }
        return new MirrorUpdateDecision(type, entry, kind, execution, readOnly, reason, report);
    }

    internal static ComponentEffectKind Classify(ComponentEffectReport report)
    {
        bool display = report.Has(ComponentEffectFlags.Display);
        bool input = report.Has(ComponentEffectFlags.InputRead);
        bool world = report.Has(ComponentEffectFlags.WorldMutation);
        if (world && input) return ComponentEffectKind.InputAndWorldMutation;
        if (world || report.Has(ComponentEffectFlags.Unresolved)) return display ? ComponentEffectKind.Mixed : ComponentEffectKind.UnknownWorldMutation;
        if (display && input) return ComponentEffectKind.Mixed;
        if (display) return ComponentEffectKind.DisplayOnly;
        if (input) return ComponentEffectKind.InputOnly;
        return ComponentEffectKind.UnknownWorldMutation;
    }

    internal static bool ShouldExecute(Type type, ComponentEntryKind entry)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (!TryGetDecision(type, entry, out var decision) || !decision.IsReadOnly) return true;
        if (decision.Execution == MirrorUpdateExecution.RegisteredVisualProvider &&
            (!MapVisualRegistry.Enabled || !MapVisualRegistry.Owns(type, entry)))
            return true;
        return false;
    }

    internal static void BindLoadedMirrorGame(Game? game)
    {
        if (game == null || !MirrorWorldBootstrap.IsCurrentGameMirror) return;
        var types = new HashSet<Type>();
        if (game.components != null)
            foreach (var component in game.components) if (component != null) types.Add(component.GetType());
        if (game.Maps != null)
            foreach (var map in game.Maps)
                if (map?.components != null)
                    foreach (var component in map.components) if (component != null) types.Add(component.GetType());
        if (game.World?.components != null)
            foreach (var component in game.World.components) if (component != null) types.Add(component.GetType());
        bool safeVisual = MapVisualRegistry.Enabled;
        foreach (var type in types)
        {
            if (!ThingScribeSerializer.IsNonCoreModType(type)) continue;
            foreach (ComponentEntryKind kind in Enum.GetValues<ComponentEntryKind>())
            {
                if (!ComponentEffectAnalysis.EntryMethods(type, kind).Any()) continue;
                AnalyzeAtBindingOrScan(type, kind, safeVisual && MapVisualRegistry.Owns(type, kind));
            }
        }
    }

    internal static void ResetForTests()
    {
        Decisions.Clear();
        Interlocked.Exchange(ref _cacheHits, 0);
        ComponentEffectAnalysis.ResetForTests();
    }
}
