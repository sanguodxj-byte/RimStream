using Verse;

namespace RimCoop.Commands;

/// <summary>Stable host-side identity. Use the same domain across operations touching the same resource.</summary>
internal readonly record struct TransactionResource(string Domain, int Id, bool Shared = false)
{
    internal static TransactionResource Entity(int thingId, bool shared = false) => new("thing", thingId, shared);
    internal bool Valid => !string.IsNullOrWhiteSpace(Domain) && Domain.Length <= 128 &&
        (Domain == "thing" ? Id > 0 : Id >= 0);
}

internal static class HostTransactions
{
    internal static void Register(string action, Func<int, Map, InteractionOrder, TransactionResource[]> resources,
        Func<int, Map, InteractionOrder, bool> validate, Func<int, Map, InteractionOrder, bool> commit,
        Action<int, Map, InteractionOrder>? refresh = null,
        Func<int, Map, InteractionOrder, bool>? settled = null, int maxGameTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(validate);
        ArgumentNullException.ThrowIfNull(commit);
        if ((settled == null && maxGameTicks != 0) || (settled != null && maxGameTicks is < 1 or > 60000))
            throw new ArgumentOutOfRangeException(nameof(maxGameTicks));
        HostInteractionBus.RegisterPlanned(action, (peer, map, order) => HostMutationPlan.Legacy(
            () => resources(peer, map, order),
            () => validate(peer, map, order),
            () => commit(peer, map, order),
            refresh == null ? null : () => new HostMutationChangeSet { CustomRefresh = () => refresh(peer, map, order) },
            settled == null ? null : () => settled(peer, map, order),
            maxGameTicks,
            () => map.Disposed), provider: commit.Method.DeclaringType, deduplicate: false);
    }

    internal static void Register(string action, Func<int, Map, InteractionOrder, HostMutationPlan> prepare, bool largeKey = false)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        HostInteractionBus.RegisterPlanned(action, prepare, provider: prepare.Method.DeclaringType, deduplicate: true, draft: largeKey);
    }

    internal static bool Submit(InteractionOrder order, Action? onSuccess = null) =>
        HostInteractionBus.Submit(order, onSuccess);
}

// Called only on the game thread. Reserve every key before any provider mutation,
// including mutations that can re-enter an action. Never wait or partially acquire.
internal sealed class HostTransactionCoordinator
{
    // Positive counts are shared dependencies, -1 is exclusive ownership.
    private Dictionary<(string Domain, int Id), int> owners = new();
    internal int Count => owners.Count;
    internal sealed class Lease(Dictionary<(string, int), int> table, Dictionary<(string, int), bool> keys) : IDisposable
    {
        private bool released;
        public void Dispose()
        {
            if (released) return;
            released = true;
            foreach (var key in keys.Keys)
            {
                if (table[key] > 1) table[key]--;
                else table.Remove(key);
            }
        }
    }

    internal Lease? Acquire(TransactionResource[]? resources)
    {
        if (resources == null || resources.Length is 0 or > 32) return null;
        var keys = new Dictionary<(string, int), bool>(resources.Length);
        foreach (var resource in resources)
        {
            if (!resource.Valid) return null;
            var key = (resource.Domain, resource.Id);
            if (owners.TryGetValue(key, out int count) && (count < 0 || !resource.Shared)) return null;
            keys[key] = resource.Shared && keys.GetValueOrDefault(key, true);
        }
        foreach (var (key, shared) in keys)
            owners[key] = shared ? owners.GetValueOrDefault(key) + 1 : -1;
        return new Lease(owners, keys);
    }

    internal void Reset() => owners = new();
}
