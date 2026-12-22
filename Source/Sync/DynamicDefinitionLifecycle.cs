using Verse;

namespace RimCoop.Sync;

// Reconcile references only after a successful native load. Never replay a delete/refund to clean up a replica.
internal static class DynamicDefinitionLifecycle
{
    internal sealed record Entry(string Key, Def Definition, Pawn Owner);
    private sealed record Binding(Func<object, IEnumerable<Entry>> Snapshot,
        Action<Pawn, Def, Def?> Rebind, Action<Def> Retire);
    private static readonly Dictionary<Type, Binding> Providers = new();
    internal static bool IsManaged(object component) => Providers.ContainsKey(component.GetType());
    internal static IEnumerable<Type> RegisteredTypes => Providers.Keys;
    [ThreadStatic] private static object? rebasing;

    // Rebase can load the remote XML and then the merged local draft. Neither
    // intermediate state should be allowed to retire a live definition.
    internal static bool Rebase(object component, Func<bool> load)
    {
        if (!TryBefore(component, out var finish)) return false;
        var prior = rebasing;
        rebasing = component;
        try { return load() && (finish?.Invoke() ?? true); }
        finally { rebasing = prior; }
    }

    internal static void Register(Type provider, Func<object, IEnumerable<Entry>> snapshot,
        Action<Pawn, Def, Def?> rebind, Action<Def> retire) =>
        Providers.Add(provider, new(snapshot, rebind, retire));

    internal static bool TryBefore(object component, out Func<bool>? finish)
    {
        finish = null;
        if (ReferenceEquals(component, rebasing) || !Providers.TryGetValue(component.GetType(), out var binding)) return true;
        try
        {
            var before = binding.Snapshot(component).ToDictionary(e => e.Key, StringComparer.Ordinal);
            finish = () =>
            {
                try
                {
                    Apply(before, binding.Snapshot(component), binding.Rebind, binding.Retire);
                    return true;
                }
                catch (Exception ex)
                {
                    SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Definitions.Reconcile", ex);
                    return false;
                }
            };
            return true;
        }
        catch (Exception ex)
        {
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "Definitions.Snapshot", ex);
            return false;
        }
    }

    internal static void Reconcile(IEnumerable<Entry> oldEntries, IEnumerable<Entry> newEntries,
        Action<Pawn, Def, Def?> rebind, Action<Def> retire)
    {
        // Ambiguous identities cannot safely be retired. Validate both sets before mutation.
        Apply(oldEntries.ToDictionary(e => e.Key, StringComparer.Ordinal), newEntries, rebind, retire);
    }

    private static void Apply(Dictionary<string, Entry> old, IEnumerable<Entry> newEntries,
        Action<Pawn, Def, Def?> rebind, Action<Def> retire)
    {
        var live = newEntries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        foreach (var (key, prior) in old)
        {
            if (live.TryGetValue(key, out var current))
            {
                if (ReferenceEquals(current.Owner, prior.Owner) && ReferenceEquals(prior.Definition, current.Definition)) continue;
                rebind(prior.Owner, prior.Definition, ReferenceEquals(current.Owner, prior.Owner) ? current.Definition : null);
            }
            else
            {
                rebind(prior.Owner, prior.Definition, null);
                retire(prior.Definition);
            }
        }
    }
}
