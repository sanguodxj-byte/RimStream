using System.Security.Cryptography;
using System.Text;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

internal enum ContainerTransferScope : byte { Map, World }
internal enum ContainerTransferMode : byte { Full, SplitStack, Place, Dismiss, Handover = Full }
internal enum ContainerTransferInput : byte { DirectTarget, ContextMenu, WindowRow, DragDrop, LoadManifest }
internal enum ContainerTransferPhase : byte { Draft, Rejected, Waiting, Unknown, Complete }

// Descriptions are read-only addresses. A peer can never provide HostHolder/HostMember as an object graph.
internal readonly record struct ContainerTransferEndpoint(
    ContainerTransferScope Scope, int MapId, int RootId, string ComponentKey = "", string ChildHolderPath = "",
    int X = -1, int Z = -1, string SlotKey = "", string CapacityKey = "", bool IsReachable = true,
    bool ChangesSharedState = true, IThingHolder? HostHolder = null)
{
    internal string NestedPath => ChildHolderPath ?? "";
    internal bool IsValid => RootId >= 0 && (Scope == ContainerTransferScope.World ? MapId == -1 : MapId >= 0) &&
        ((X < 0 && Z < 0) || (X >= 0 && Z >= 0 && Scope == ContainerTransferScope.Map &&
            string.IsNullOrEmpty(ComponentKey) && string.IsNullOrEmpty(NestedPath)));
    internal bool IsMapPosition => Scope == ContainerTransferScope.Map && X >= 0 && Z >= 0;
    internal string StableIdentity => ((int)Scope) + ":" + MapId + ":" + RootId + ":" +
        (ComponentKey ?? "") + ":" + NestedPath + (IsMapPosition ? ":" + X + ":" + Z : "");
}

internal readonly record struct ContainerPlaceEndpoint(
    ContainerTransferScope Scope, int MapId, int X, int Z, int Rotation = 0, bool IsReachable = true)
{
    internal bool IsValid => Scope == ContainerTransferScope.Map && MapId >= 0 && X >= 0 && Z >= 0;
}

// This is a host observation, not an order. Count is the requested amount, AvailableCount its observed source total.
internal readonly record struct ContainerMemberRegistration(
    int ThingId, string Definition, int Count, string Revision, string ExpectedOwner,
    int AvailableCount, Thing? HostMember = null)
{
    internal bool Exists => ThingId > 0 && AvailableCount > 0 && Count > 0 && !string.IsNullOrEmpty(ExpectedOwner) &&
        !string.IsNullOrEmpty(Revision);
    internal bool Matches(ContainerMemberRegistration other) =>
        Matches(new ContainerMemberObservation(other.Exists, other.ThingId, other.ExpectedOwner, other.AvailableCount, other.Revision));
    internal bool Matches(ContainerMemberObservation other) => Exists && other.Exists && ThingId == other.ThingId &&
        ExpectedOwner == other.ExpectedOwner && AvailableCount == other.AvailableCount && Revision == other.Revision;
}
internal readonly record struct ContainerMemberObservation(
    bool Exists, int ThingId, string ExpectedOwner, int AvailableCount, string Revision)
{
    internal string Owner => ExpectedOwner;
    internal bool Matches(ContainerMemberRegistration other) => Exists && other.Exists && ThingId == other.ThingId &&
        ExpectedOwner == other.ExpectedOwner && AvailableCount == other.AvailableCount && Revision == other.Revision;
}
internal readonly record struct ContainerOwnership(int ThingId, string Owner, int Count);

internal sealed record ContainerTransferPlan(
    ContainerMemberRegistration Member, ContainerTransferEndpoint Source,
    ContainerTransferEndpoint? Destination, ContainerTransferMode Mode)
{
    internal ContainerTransferPhase Phase { get; private set; }

    internal static string StableHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 8));
    internal static int Hash32(string value) => BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0) & int.MaxValue;

    internal static ContainerMemberRegistration Observe(Thing? member)
    {
        if (member == null || member.thingIDNumber <= 0 || member.stackCount <= 0 || member.Destroyed ||
            member.def == null || member.ParentHolder is not IThingHolder owner ||
            !ComponentReferences.HasUniqueOwner(member) || !TryDescribe(member, owner, out var address)) return default;
        string definition = member.def.defName ?? "";
        string revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            member.thingIDNumber + "|" + definition + "|" + member.stackCount + "|" + address.StableIdentity)));
        return new(member.thingIDNumber, definition, member.stackCount, revision, address.StableIdentity,
            member.stackCount, member);
    }

    internal static bool TryRegister(Thing? member, int count, out ContainerMemberRegistration registration)
    {
        registration = Observe(member);
        if (!registration.Exists || count > registration.AvailableCount) return false;
        registration = registration with { Count = count };
        return Matches(member, registration);
    }
    internal static bool Matches(Thing? member, ContainerMemberRegistration expected) => Observe(member).Matches(expected);
    internal static bool TryDescribeSource(Thing? member, out ContainerTransferEndpoint endpoint)
    {
        endpoint = default;
        return member?.ParentHolder is IThingHolder owner && ComponentReferences.HasUniqueOwner(member) &&
            TryDescribe(member, owner, out endpoint);
    }

    internal static bool DescribeHolder(IThingHolder holder, out ContainerTransferEndpoint endpoint)
    {
        endpoint = default;
        if (!ComponentReferences.TryDescribeHolder(holder, out var address)) return false;
        endpoint = new(address.World ? ContainerTransferScope.World : ContainerTransferScope.Map,
            address.MapId, address.RootId, address.ComponentKey, address.NestedPath);
        return true;
    }

    internal static ContainerTransferEndpoint? ResolveEndpoint(in ContainerTransferEndpoint endpoint) =>
        endpoint.IsValid && !endpoint.IsMapPosition ? endpoint : null;

    private static ComponentHolderAddress HolderAddress(ContainerTransferEndpoint endpoint) =>
        new(endpoint.Scope == ContainerTransferScope.World, endpoint.MapId, endpoint.RootId,
            endpoint.ComponentKey ?? "", endpoint.NestedPath ?? "");

    private static object? HostHolder(ContainerTransferEndpoint endpoint, bool member) =>
        ComponentReferences.ResolveHolder(Current.Game, HolderAddress(endpoint));

    private static bool ResolveHost(ContainerTransferEndpoint endpoint, out IThingHolder? holder)
    {
        holder = null;
        return endpoint.IsValid && !endpoint.IsMapPosition &&
            ComponentReferences.SameHost(HolderAddress(endpoint), endpoint.HostHolder, out holder);
    }

    internal static IThingHolder? ResolveHostHolder(ContainerTransferEndpoint endpoint)
    {
        return ResolveHost(endpoint, out IThingHolder? holder) ? holder : null;
    }

    // Only components/roots reachable from a registered uniqueMember are addressable. This is not an object-injection API.
    private static bool TryDescribe(Thing member, IThingHolder owner, out ContainerTransferEndpoint address)
    {
        address = default;
        return DescribeHolder(owner, out address);
    }

    internal static bool TryCreate(Thing? member, int count, IThingHolder? destination,
        ContainerPlaceEndpoint? place, out ContainerTransferPlan plan, string slot = "", string capacity = "",
        ContainerTransferMode? mode = null, bool reachable = true)
    {
        plan = null!;
        if (!reachable || !TryRegister(member, count, out var registration) ||
            !TryDescribeSource(member, out var source)) return false;
        ContainerTransferEndpoint? target = null;
        if (destination != null)
        {
            if (!DescribeHolder(destination, out var address)) return false;
            target = address with { HostHolder = destination, SlotKey = slot, CapacityKey = capacity, IsReachable = reachable };
        }
        if (place is { IsReachable: false }) return false;
        if (place != null && (!place.Value.IsValid || source.Scope != ContainerTransferScope.Map ||
                              place.Value.MapId != source.MapId)) return false;
        var actualMode = mode ?? (place != null ? ContainerTransferMode.Place :
            count == registration.AvailableCount ? ContainerTransferMode.Full : ContainerTransferMode.SplitStack);
        if (place != null && actualMode != ContainerTransferMode.Place) return false;
        var destinationOrPlace = place == null ? target : new ContainerTransferEndpoint(source.Scope, place.Value.MapId,
            source.RootId, X: place.Value.X, Z: place.Value.Z, IsReachable: place.Value.IsReachable,
            SlotKey: slot, CapacityKey: capacity);
        return TryCreate(actualMode, source, destinationOrPlace, registration, out plan);
    }

    // Read-only structural construction. Execution additionally resolves every live member and endpoint on the host.
    internal static bool TryCreate(ContainerTransferMode mode, ContainerTransferEndpoint source,
        ContainerTransferEndpoint? destination, ContainerMemberRegistration member, out ContainerTransferPlan plan)
    {
        plan = null!;
        if (!source.IsValid || !source.IsReachable || !member.Exists || member.Count > member.AvailableCount ||
            member.ExpectedOwner != source.StableIdentity) return false;
        bool full = mode is ContainerTransferMode.Full or ContainerTransferMode.Dismiss;
        if ((full && member.Count != member.AvailableCount) ||
            (mode == ContainerTransferMode.SplitStack && member.Count == member.AvailableCount)) return false;
        if (mode is ContainerTransferMode.Full or ContainerTransferMode.SplitStack)
        {
            if (destination is not { IsValid: true, IsReachable: true, IsMapPosition: false }) return false;
        }
        else if (mode == ContainerTransferMode.Place)
        {
            if (destination is not { IsValid: true, IsReachable: true, IsMapPosition: true } to ||
                source.Scope != ContainerTransferScope.Map || source.MapId != to.MapId) return false;
        }
        else if (mode != ContainerTransferMode.Dismiss || destination != null) return false;
        plan = new(member, source, destination, mode);
        return true;
    }

    internal IThingHolder? HostOwner => Member.HostMember?.ParentHolder as IThingHolder;
    internal bool Revalidate() => Phase is not ContainerTransferPhase.Rejected and not ContainerTransferPhase.Unknown
        and not ContainerTransferPhase.Complete && Member.HostMember is { } live && Matches(live, Member) && Same(Source) &&
        (Destination is not { } destination || Same(destination));
    private static bool Same(ContainerTransferEndpoint endpoint) => endpoint.IsValid && endpoint.IsReachable &&
        (endpoint.HostHolder == null || ResolveHost(endpoint, out _));

    internal TransactionResource[] Resources()
    {
        var resources = new Dictionary<(string, int), TransactionResource>();
        Add(resources, TransactionResource.Entity(Member.ThingId));
        Add(resources, Holder(Source, Source.ChangesSharedState));
        if (Destination is { } target)
        {
            Add(resources, Holder(target, target.ChangesSharedState));
            // Without exact capacity metadata, serialize every mutation beneath the same registered root.
            // The identity is deliberately not a fabricated count or a Capacity=1 claim.
            string capacity = string.IsNullOrEmpty(target.CapacityKey)
                ? $"{(byte)target.Scope}:{target.MapId}:{target.RootId}" : target.CapacityKey;
            Add(resources, new("container.capacity", StableResourceId(capacity)));
            if (target.SlotKey.Length > 0 && target.StableIdentity != Source.StableIdentity)
                Add(resources, new("container.slot", StableResourceId(target.StableIdentity + "|" + target.SlotKey)));
        }
        if (Mode is ContainerTransferMode.Dismiss or ContainerTransferMode.Place)
            Add(resources, new("container.map.lifecycle", Source.MapId));
        return Sorted(resources);
    }
    private static TransactionResource Holder(ContainerTransferEndpoint endpoint, bool share) =>
        new("container.holder", StableResourceId(endpoint.StableIdentity), share);
    internal static int StableResourceId(string key) => key.Length <= 100 ? Hash32(key) : Hash32(StableHash(key));
    private static TransactionResource[] Sorted(Dictionary<(string, int), TransactionResource> values) =>
        values.Values.OrderBy(r => r.Domain, StringComparer.Ordinal).ThenBy(r => r.Id).ToArray();
    private static void Add(Dictionary<(string, int), TransactionResource> resources, TransactionResource value)
    {
        var key = (value.Domain, value.Id);
        resources[key] = resources.TryGetValue(key, out var old) ? old with { Shared = old.Shared && value.Shared } : value;
    }

    // Delayed/synchronous legacy providers share one lifecycle. Unknown commits are never rolled back by removing another visible stack.
    // Planned registration adapter: the existing HostInteractionBus owns permissions, idempotency,
    // the atomic lease and receipts. This method only describes host observations; it never executes a transfer.
    internal static bool TryPrepareHostMutation(IReadOnlyList<ContainerTransferPlan> transfers,
        Func<bool> permitted, Func<HostMutationCommitResult> commit, out HostMutationPlan? mutation,
        Func<bool>? verify = null, Func<HostMutationChangeSet>? changes = null,
        Func<bool>? settled = null, int maxGameTicks = 0, Func<bool>? invalidated = null)
    {
        mutation = null;
        if (transfers == null || transfers.Count == 0 || transfers.Count > 32 || permitted == null || commit == null ||
            (settled == null && maxGameTicks != 0) || (settled != null && maxGameTicks is < 1 or > 60000)) return false;
        var resources = new Dictionary<(string, int), TransactionResource>();
        var seen = new HashSet<int>();
        foreach (var transfer in transfers)
        {
            if (transfer == null || !transfer.Revalidate() || !seen.Add(transfer.Member.ThingId)) return false;
            foreach (var resource in transfer.Resources())
            {
                var key = (resource.Domain, resource.Id);
                resources[key] = resources.TryGetValue(key, out var prior) ? prior with { Shared = prior.Shared && resource.Shared } : resource;
            }
        }
        if (resources.Count is < 1 or > 32 ||
            !TryRevisionCodes(transfers, out var revisions)) return false;
        var inputs = transfers.Select((transfer, index) => new HostMutationInput(TransactionResource.Entity(transfer.Member.ThingId),
            transfer.Member.HostMember, revisions[index], transfer.Member.AvailableCount,
            transfer.Member.Count)).ToArray();
        var targets = transfers.Where(transfer => transfer.Destination is { })
            .GroupBy(transfer => transfer.Destination!.Value.StableIdentity, StringComparer.Ordinal)
            .Select(group =>
            {
                var transfer = group.First();
                return new HostMutationTarget(Holder(transfer.Destination!.Value, false),
                    ResolveHostHolder(transfer.Destination.Value), 0,
                    transfer.Destination.Value.RootId);
            }).ToArray();
        if (targets.Any(target => target.Target == null) || inputs.Any(input => input.Stack == null) ||
            !inputs.All(input => resources.ContainsKey((input.Resource.Domain, input.Resource.Id))) ||
            !targets.All(target => resources.ContainsKey((target.Resource.Domain, target.Resource.Id)))) return false;
        mutation = new(resources.Values.OrderBy(resource => resource.Domain, StringComparer.Ordinal).ThenBy(resource => resource.Id).ToArray(),
            inputs, targets, 0,
            () => permitted() && transfers.All(transfer => transfer.Revalidate()) ? null : "container-stale-owner-count-or-target",
            () => !permitted() || transfers.Any(transfer => !transfer.Revalidate())
                ? HostMutationCommitResult.NotCommitted : commit())
        {
            // Native void commits without an ownership assertion remain Unknown; HostTransactions must not replay them as success.
            VerifyResult = verify ?? (() => false),
            Changes = changes,
            Settled = settled,
            MaxGameTicks = maxGameTicks,
            Invalidated = () => RootInvalidated(transfers) || invalidated?.Invoke() == true
        };
        return true;
    }

    private static bool TryRevisionCodes(IReadOnlyList<ContainerTransferPlan> transfers, out long[] revisions)
    {
        revisions = new long[transfers.Count];
        for (int i = 0; i < revisions.Length; i++)
        {
            string revision = transfers[i].Member.Revision;
            if (revision.Length != 64 || !long.TryParse(revision.AsSpan(0, 16),
                    System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out revisions[i]))
                return false;
        }
        return true;
    }

    private static bool RootInvalidated(IEnumerable<ContainerTransferPlan> transfers) => transfers.Any(transfer =>
        transfer.Source.Scope == ContainerTransferScope.World
            ? RimCoop.Core.EntityLookup.FindUniqueWorldObject(transfer.Source.RootId) is not { Destroyed: false }
            : Current.Game?.Maps?.Any(map => map.uniqueID == transfer.Source.MapId && !map.Disposed) != true);

    internal HostInteractionBus.Outcome Begin(Func<ContainerMemberObservation> observe, Func<bool> allowed,
        Func<bool> commit, Func<bool>? settled = null, Action? refresh = null, object? resource = null,
        int? releaseTick = null, Func<bool>? invalidated = null)
    {
        if (Phase != ContainerTransferPhase.Draft || !Member.Matches(observe()) || !Source.IsReachable ||
            Destination is { IsReachable: false } || !allowed())
        {
            Phase = ContainerTransferPhase.Rejected;
            return HostInteractionBus.Outcome.Denied;
        }
        try
        {
            if (!commit()) { Phase = ContainerTransferPhase.Rejected; return HostInteractionBus.Outcome.Denied; }
        }
        catch { Phase = ContainerTransferPhase.Unknown; return HostInteractionBus.Outcome.Uncertain; }
        if (invalidated?.Invoke() == true) { Phase = ContainerTransferPhase.Unknown; return HostInteractionBus.Outcome.Uncertain; }
        if (settled == null)
        {
            Phase = ContainerTransferPhase.Complete;
            return new(true, Refresh: refresh, Resource: resource, ReleaseTick: releaseTick);
        }
        Phase = ContainerTransferPhase.Waiting;
        return new(true, () =>
        {
            if (Phase != ContainerTransferPhase.Waiting) return false;
            if (invalidated?.Invoke() == true) { Phase = ContainerTransferPhase.Unknown; return false; }
            bool done;
            try { done = settled(); }
            catch { Phase = ContainerTransferPhase.Unknown; return false; }
            if (done) { Phase = ContainerTransferPhase.Complete; refresh?.Invoke(); }
            return done;
        }, null, resource, releaseTick, () =>
        {
            if (invalidated?.Invoke() != true) return false;
            Phase = ContainerTransferPhase.Unknown;
            return true;
        });
    }

    internal static bool HasSingleLegalOwnership(IEnumerable<ContainerOwnership> observed,
        IReadOnlyDictionary<int, int> expected)
    {
        if (expected.Count == 0 || expected.Any(item => item.Key <= 0 || item.Value <= 0)) return false;
        var unique = new Dictionary<int, ContainerOwnership>();
        foreach (var item in observed)
            if (item.ThingId <= 0 || item.Count <= 0 || string.IsNullOrWhiteSpace(item.Owner) || !unique.TryAdd(item.ThingId, item))
                return false;
        return unique.Count == expected.Count && unique.All(item => expected.TryGetValue(item.Key, out int count) &&
            item.Value.Count == count);
    }

    internal static bool ReconcileVisibleMembers(IEnumerable<ContainerMemberRegistration> known,
        IEnumerable<ContainerMemberRegistration> visible, string owner, bool complete,
        out List<ContainerMemberRegistration> result)
    {
        result = new();
        var old = known.ToArray();
        var current = visible.ToArray();
        var ids = new HashSet<int>();
        if (old.Any(member => !member.Exists || !ids.Add(member.ThingId))) return false;
        ids.Clear();
        var knownIds = old.Select(member => member.ThingId).ToHashSet();
        foreach (var member in current)
            if (!member.Exists || member.ExpectedOwner != owner || !ids.Add(member.ThingId) ||
                (knownIds.Contains(member.ThingId) && old.Single(x => x.ThingId == member.ThingId).ExpectedOwner != owner))
            {
                result.Clear();
                return false;
            }
        result.AddRange(current);
        result.AddRange(old.Where(member => member.ExpectedOwner != owner &&
            current.All(visibleMember => member.ThingId != visibleMember.ThingId)));
        // A partial/cache-trimmed view never proves disappearance of an invisible member. Only complete own-root snapshots may remove.
        if (!complete) result.AddRange(old.Where(member => member.ExpectedOwner == owner &&
            current.All(visibleMember => member.ThingId != visibleMember.ThingId)));
        return true;
    }
}

internal static class ContainerTransferSubmission
{
    // One native window/order owns one receipt regardless of which input gesture submitted it.
    private static readonly HashSet<(string Action, string Key)> InFlight = new();
    static ContainerTransferSubmission()
    {
        RimCoop.Commands.CommandSessionBridge.SessionReset += () => { lock (InFlight) InFlight.Clear(); };
    }
    internal static bool Submit(ContainerTransferInput input, InteractionOrder order, bool nativeManifestHandled,
        Func<InteractionOrder, Action?, Action<InteractionResult>?, bool> send)
    {
        if (nativeManifestHandled || !Enum.IsDefined(input) || string.IsNullOrEmpty(order.Action) ||
            string.IsNullOrWhiteSpace(order.Key) || send == null) return false;
        var key = (order.Action, order.Key);
        lock (InFlight) if (!InFlight.Add(key)) return false;
        void Complete() { lock (InFlight) InFlight.Remove(key); }
        void Success() => Complete();
        void Failed(InteractionResult result)
        {
            Complete();
            // An unknown result releases only the in-flight guard; it never closes a native window.
            HostInteractionBus.Notify(result);
        }
        try
        {
            bool submitted = send(order, Success, Failed);
            if (!submitted) Complete();
            return submitted;
        }
        catch (Exception ex)
        {
            Complete();
            SyncFaultTracker.RecordRecoverable(SyncFaultCategory.RemoteApply, "ContainerTransfer.Submit", ex);
            return false;
        }
    }
    internal static bool Submit(ContainerTransferInput input, InteractionOrder order, bool nativeManifestHandled, bool pending = false) =>
        Submit(input, order, nativeManifestHandled || pending,
            (request, success, failure) => HostInteractionBus.Submit(request, success, failure: failure));
}

// Server-only observations. A serialized request can never supply a Thing, holder, callback or actor.

