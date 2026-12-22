using Verse;

namespace RimCoop.Commands;

/// <summary>Stable host-side identity. Use the same domain across operations touching the same resource.</summary>
public readonly record struct TransactionResource(string Domain, int Id, bool Shared = false)
{
    public static TransactionResource Entity(int thingId, bool shared = false) => new("thing", thingId, shared);
    internal bool Valid => !string.IsNullOrWhiteSpace(Domain) && Domain.Length <= 128 &&
        (Domain == "thing" ? Id > 0 : Id >= 0);
}

/// <summary>Register on both ends at startup. Delegates execute only on the host game thread.</summary>
public static class HostTransactions
{
    public static void Register(string action, Func<int, Map, InteractionOrder, TransactionResource[]> resources,
        Func<int, Map, InteractionOrder, bool> validate, Func<int, Map, InteractionOrder, bool> commit,
        Action<int, Map, InteractionOrder>? refresh = null,
        Func<int, Map, InteractionOrder, bool>? settled = null, int maxGameTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(validate);
        ArgumentNullException.ThrowIfNull(commit);
        if ((settled == null && maxGameTicks != 0) || (settled != null && maxGameTicks is < 1 or > 60000))
            throw new ArgumentOutOfRangeException(nameof(maxGameTicks));
        HostInteractionBus.Register(action, (peer, map, order) =>
        {
            if (!validate(peer, map, order)) return HostInteractionBus.Outcome.Denied;
            int? deadline = settled == null ? null : checked(Find.TickManager.TicksGame + maxGameTicks);
            if (!commit(peer, map, order)) return HostInteractionBus.Outcome.Denied;
            return new(true, settled == null ? null : () => settled(peer, map, order),
                refresh == null ? null : () => refresh(peer, map, order),
                ReleaseTick: deadline, Invalidated: () => map.Disposed);
        }, resources: resources, provider: commit.Method.DeclaringType);
    }

    /// <summary>True means queued. Only the authenticated host's completion runs onSuccess.</summary>
    public static bool Submit(InteractionOrder order, Action? onSuccess = null) =>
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
