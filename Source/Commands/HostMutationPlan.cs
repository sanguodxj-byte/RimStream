using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using Verse;

namespace RimCoop.Commands;

/// <summary>A host-observed input stack. Counts and revisions are resolved locally, never supplied as authority by a client.</summary>
internal readonly record struct HostMutationInput(
    TransactionResource Resource,
    object? Stack,
    long Revision,
    int Available,
    int Amount,
    bool Exists = true);

/// <summary>A host-observed target and its owner/revision at the time the bounded plan was prepared.</summary>
internal readonly record struct HostMutationTarget(
    TransactionResource Resource,
    object? Target,
    long Revision,
    int OwnerId = 0,
    bool Exists = true);

internal enum HostMutationCommitState : byte { NotCommitted, Committed, Unknown }

internal readonly record struct HostMutationCommitResult(HostMutationCommitState State)
{
    public static HostMutationCommitResult NotCommitted => new(HostMutationCommitState.NotCommitted);
    public static HostMutationCommitResult Committed => new(HostMutationCommitState.Committed);
    public static HostMutationCommitResult Unknown => new(HostMutationCommitState.Unknown);
}

/// <summary>The complete publication scope. Dynamic definitions are published before referring entities and components.</summary>
internal sealed record HostMutationChangeSet
{
    public IReadOnlyList<Thing> SourceStacks { get; init; } = [];
    public IReadOnlyList<Thing> Targets { get; init; } = [];
    public IReadOnlyList<Thing> Holders { get; init; } = [];
    public IReadOnlyList<ThingComp> AssociatedComponents { get; init; } = [];
    public IReadOnlyList<EntityIntegrityDiff> Repairs { get; init; } = [];
    public Action? PublishDynamicDefinitions { get; init; }
    public Action? CustomRefresh { get; init; }
}

/// <summary>
/// A synchronous, read-only preparation product. The interaction ledger resolves it once for claiming and again
/// after all resources are leased. Equivalent observations and price are mandatory; Commit is invoked at most once.
/// </summary>
internal sealed class HostMutationPlan
{
    public HostMutationPlan(
        IReadOnlyList<TransactionResource> resources,
        IReadOnlyList<HostMutationInput> inputs,
        IReadOnlyList<HostMutationTarget> targets,
        long price,
        Func<string?> validate,
        Func<HostMutationCommitResult> commit)
    {
        Resources = resources ?? throw new ArgumentNullException(nameof(resources));
        Inputs = inputs ?? throw new ArgumentNullException(nameof(inputs));
        Targets = targets ?? throw new ArgumentNullException(nameof(targets));
        Price = price;
        Validate = validate ?? throw new ArgumentNullException(nameof(validate));
        Commit = commit ?? throw new ArgumentNullException(nameof(commit));
    }

    public IReadOnlyList<TransactionResource> Resources { get; }
    public IReadOnlyList<HostMutationInput> Inputs { get; }
    public IReadOnlyList<HostMutationTarget> Targets { get; }
    public long Price { get; }
    public Func<string?> Validate { get; }
    public Func<HostMutationCommitResult> Commit { get; }
    public Func<bool>? VerifyResult { get; init; }
    public Func<HostMutationChangeSet>? Changes { get; init; }
    public Func<bool>? Settled { get; init; }
    public int MaxGameTicks { get; init; }
    public Func<bool>? Invalidated { get; init; }

    internal static HostMutationPlan Legacy(
        Func<TransactionResource[]> resources,
        Func<bool> validate,
        Func<bool> commit,
        Func<HostMutationChangeSet>? changes,
        Func<bool>? settled,
        int maxGameTicks,
        Func<bool> invalidated) =>
        new(resources(), [], [], 0, () => validate() ? null : "provider-validation", () =>
            commit() ? HostMutationCommitResult.Committed : HostMutationCommitResult.NotCommitted)
        {
            Changes = changes,
            Settled = settled,
            MaxGameTicks = maxGameTicks,
            Invalidated = invalidated
        };

    internal string? StructuralError()
    {
        if (Resources.Count is < 1 or > 32) return "resource-count";
        if ((Settled == null && MaxGameTicks != 0) || (Settled != null && MaxGameTicks is < 1 or > 60000))
            return "settlement-bounds";
        var claimed = new HashSet<(string, int)>();
        foreach (var resource in Resources)
        {
            if (!resource.Valid) return "resource-identity";
            claimed.Add((resource.Domain, resource.Id));
        }
        foreach (var input in Inputs)
            if (!claimed.Contains((input.Resource.Domain, input.Resource.Id))) return "input-not-claimed";
        foreach (var target in Targets)
            if (!claimed.Contains((target.Resource.Domain, target.Resource.Id))) return "target-not-claimed";
        return null;
    }

    internal string? ValidateNow()
    {
        if (StructuralError() is { } structural) return structural;
        foreach (var input in Inputs)
        {
            if (!input.Exists || input.Stack == null) return "input-missing";
            if (input.Amount <= 0 || input.Available < input.Amount) return "input-unavailable";
        }
        foreach (var target in Targets)
            if (!target.Exists || target.Target == null) return "target-missing";
        string? reason = Validate();
        return string.IsNullOrEmpty(reason) ? reason : reason[..Math.Min(reason.Length, 96)];
    }

    internal bool SameContract(HostMutationPlan other)
    {
        if (StructuralError() != null || other.StructuralError() != null || Price != other.Price ||
            Resources.Count != other.Resources.Count || Inputs.Count != other.Inputs.Count ||
            Targets.Count != other.Targets.Count) return false;
        var leftResources = Resources.OrderBy(r => r.Domain, StringComparer.Ordinal).ThenBy(r => r.Id).ThenBy(r => r.Shared).ToArray();
        var rightResources = other.Resources.OrderBy(r => r.Domain, StringComparer.Ordinal).ThenBy(r => r.Id).ThenBy(r => r.Shared).ToArray();
        for (int i = 0; i < leftResources.Length; i++)
            if (leftResources[i] != rightResources[i]) return false;
        return SameInputs(Inputs, other.Inputs) && SameTargets(Targets, other.Targets);
    }

    private static bool SameInputs(IReadOnlyList<HostMutationInput> left, IReadOnlyList<HostMutationInput> right)
    {
        var a = left.OrderBy(x => x.Resource.Domain, StringComparer.Ordinal).ThenBy(x => x.Resource.Id).ToArray();
        var b = right.OrderBy(x => x.Resource.Domain, StringComparer.Ordinal).ThenBy(x => x.Resource.Id).ToArray();
        for (int i = 0; i < a.Length; i++)
            if (a[i].Resource != b[i].Resource || !ReferenceEquals(a[i].Stack, b[i].Stack) ||
                a[i].Revision != b[i].Revision || a[i].Available != b[i].Available ||
                a[i].Amount != b[i].Amount || a[i].Exists != b[i].Exists) return false;
        return true;
    }

    private static bool SameTargets(IReadOnlyList<HostMutationTarget> left, IReadOnlyList<HostMutationTarget> right)
    {
        var a = left.OrderBy(x => x.Resource.Domain, StringComparer.Ordinal).ThenBy(x => x.Resource.Id).ToArray();
        var b = right.OrderBy(x => x.Resource.Domain, StringComparer.Ordinal).ThenBy(x => x.Resource.Id).ToArray();
        for (int i = 0; i < a.Length; i++)
            if (a[i].Resource != b[i].Resource || !ReferenceEquals(a[i].Target, b[i].Target) ||
                a[i].Revision != b[i].Revision || a[i].OwnerId != b[i].OwnerId ||
                a[i].Exists != b[i].Exists) return false;
        return true;
    }
}

/// <summary>Pre-commit component baselines; retained by a delayed native operation until its single publication.</summary>
internal sealed class HostMutationCapture
{
    internal Dictionary<ThingWithComps, List<ExposableDiffSession.ModCompSnap>> Components { get; } =
        new(ReferenceEqualityComparer.Instance);

    internal static HostMutationCapture Capture(HostMutationChangeSet? changes)
    {
        var capture = new HostMutationCapture();
        if (changes == null) return capture;
        var things = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        foreach (var thing in changes.SourceStacks.Concat(changes.Targets).Concat(changes.Holders))
            things.Add(thing);
        foreach (var component in changes.AssociatedComponents)
            if (component.parent != null) things.Add(component.parent);
        foreach (var thing in things.OfType<ThingWithComps>())
            capture.Components[thing] = ExposableDiffSession.CaptureThingComps(thing, nonCoreOnly: thing is Pawn);
        return capture;
    }
}

internal static class HostMutationPublisher
{
    internal static void Publish(Map map, HostMutationChangeSet? changes, HostMutationCapture capture)
    {
        if (changes == null) return;
        changes.PublishDynamicDefinitions?.Invoke();
        var published = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        foreach (var thing in changes.SourceStacks.Concat(changes.Targets).Concat(changes.Holders))
            published.Add(thing);
        foreach (var component in changes.AssociatedComponents)
            if (component.parent != null) published.Add(component.parent);
        foreach (var thing in published)
            MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(thing, thing.MapHeld ?? map);
        foreach (var (thing, snapshots) in capture.Components)
            ExposableDiffSession.FlushThingCompsDiff(thing.MapHeld?.uniqueID ?? map.uniqueID, thing, snapshots,
                isClient: false, advanceBaseline: false, nonCoreOnlyOnPawn: thing is Pawn);
        changes.CustomRefresh?.Invoke();
    }

    internal static void Repair(int peer, Map map, IReadOnlyList<EntityIntegrityDiff> diffs)
    {
        if (peer <= 0 || map.Disposed || diffs.Count == 0) return;
        long epoch = RimCoopSession.HostEpoch;
        long revision = MirrorWorldBootstrap.CurrentWorldRevision;
        long sequence = ShortDisconnectReplayService.Shared.CurrentHostStateSeq;
        var report = new SectorDigestReport(epoch, revision, map.uniqueID, SectorIntegrityReconciler.AllSectorsIndex,
            sequence, IsReverify: false, Array.Empty<EntityIntegrityDigest>());
        // Deliberately use the existing controller: its root limits, retries, cooldown and snapshot fallback remain authoritative.
        TargetedIntegrityRepairer.Shared.HandleEvaluatedDiffsOnHost(peer, map, report, diffs, epoch, revision,
            sequence, Environment.TickCount64,
            static (pid, type, bytes) => RimCoopSession.TrySendToPeer(pid, type, bytes, dropIfFull: false),
            static (pid, reason) => MirrorWorldBootstrap.FallbackToFullSnapshotForPeer(pid, reason));
    }
}

internal enum HostMutationQueryState : byte
{
    NotFound = 0,
    Pending = 1,
    Complete = 2,
    Rejected = 3,
    Unknown = 4
}

internal readonly record struct HostMutationQueryResult(
    HostMutationQueryState State,
    InteractionResult? Result,
    string Reason,
    long HostEpoch,
    Guid PlayerIdentity)
{
    internal bool NeedsReconciliation => State == HostMutationQueryState.Unknown;
    internal static HostMutationQueryResult NotFound => new(HostMutationQueryState.NotFound, null, string.Empty, 0, Guid.Empty);
}

internal readonly record struct HostMutationActorKey(
    long HostEpoch,
    Guid PlayerIdentity,
    int LegacyPeer,
    string Action,
    string Key)
{
    internal bool IsAuthenticatedPlayer => PlayerIdentity != Guid.Empty;

    internal static HostMutationActorKey ForAuthenticated(long hostEpoch, Guid playerIdentity, string action, string key) =>
        new(hostEpoch, playerIdentity, 0, action, key);

    internal static HostMutationActorKey ForLegacyPeer(int peer, string action, string key) =>
        new(0, Guid.Empty, peer, action, key);
}

/// <summary>
/// Bounded, per-ledger idempotency history. Authenticated same-room players are keyed by
/// (HostEpoch, PlayerIdentity, Action, Key); PeerId is only the current reply address.
/// Legacy callers without a player identity remain isolated to their single PeerId.
/// </summary>
internal sealed class HostMutationReceiptCache
{
    internal const int MaxEntries = 256;
    internal const long LifetimeMs = 5 * 60_000;
    private sealed record Entry(
        HostMutationActorKey Id,
        int ReplyPeer,
        long Updated,
        InteractionResult? Result,
        string Reason);
    private readonly Dictionary<HostMutationActorKey, Entry> entries = new();
    internal int Count => entries.Count;
    internal int PendingCount => entries.Values.Count(e => e.Result == null);

    internal bool TryGet(int peer, string action, string key, long now, out InteractionResult? result) =>
        TryGet(HostMutationActorKey.ForLegacyPeer(peer, action, key), now, out result, out _);

    internal bool TryGet(long hostEpoch, Guid playerIdentity, string action, string key, long now,
        out InteractionResult? result, out string reason)
    {
        result = null;
        reason = string.Empty;
        if (hostEpoch <= 0 || playerIdentity == Guid.Empty) return false;
        return TryGet(HostMutationActorKey.ForAuthenticated(hostEpoch, playerIdentity, action, key), now, out result, out reason);
    }

    internal bool TryQuery(long hostEpoch, Guid playerIdentity, string action, string key, long now,
        out HostMutationQueryResult query)
    {
        query = HostMutationQueryResult.NotFound;
        if (hostEpoch <= 0 || playerIdentity == Guid.Empty || string.IsNullOrEmpty(action) || string.IsNullOrEmpty(key))
            return false;
        var id = HostMutationActorKey.ForAuthenticated(hostEpoch, playerIdentity, action, key);
        if (!entries.TryGetValue(id, out var entry)) return false;
        if (entry.Result is { } known)
        {
            if (now - entry.Updated >= LifetimeMs)
            {
                entries.Remove(id);
                return false;
            }
            var state = known switch
            {
                InteractionResult.Complete => HostMutationQueryState.Complete,
                InteractionResult.Rejected => HostMutationQueryState.Rejected,
                _ => HostMutationQueryState.Unknown
            };
            string reason = known == InteractionResult.Unknown && string.IsNullOrEmpty(entry.Reason)
                ? "reconcile-required"
                : entry.Reason;
            query = new HostMutationQueryResult(state, known, reason, hostEpoch, playerIdentity);
            return true;
        }
        query = new HostMutationQueryResult(HostMutationQueryState.Pending, null, string.Empty, hostEpoch, playerIdentity);
        return true;
    }

    private bool TryGet(HostMutationActorKey id, long now, out InteractionResult? result, out string reason)
    {
        result = null;
        reason = string.Empty;
        if (!entries.TryGetValue(id, out var entry)) return false;
        if (entry.Result is { } known)
        {
            if (now - entry.Updated >= LifetimeMs)
            {
                entries.Remove(id);
                return false;
            }
            result = known;
            reason = entry.Reason;
        }
        return true;
    }

    internal bool Begin(int peer, string action, string key, long now) =>
        Begin(HostMutationActorKey.ForLegacyPeer(peer, action, key), peer, now);

    internal bool Begin(long hostEpoch, Guid playerIdentity, int replyPeer, string action, string key, long now) =>
        hostEpoch > 0 && playerIdentity != Guid.Empty &&
        Begin(HostMutationActorKey.ForAuthenticated(hostEpoch, playerIdentity, action, key), replyPeer, now);

    private bool Begin(HostMutationActorKey id, int replyPeer, long now)
    {
        Prune(now);
        if (entries.ContainsKey(id)) return false;
        if (entries.Count >= MaxEntries) return false;
        entries.Add(id, new(id, replyPeer, now, null, string.Empty));
        return true;
    }

    internal void Complete(int peer, string action, string key, InteractionResult result, long now, string reason = "") =>
        Complete(HostMutationActorKey.ForLegacyPeer(peer, action, key), result, now, reason);

    internal bool Complete(long hostEpoch, Guid playerIdentity, string action, string key, InteractionResult result, long now, string reason = "") =>
        hostEpoch > 0 && playerIdentity != Guid.Empty &&
        Complete(HostMutationActorKey.ForAuthenticated(hostEpoch, playerIdentity, action, key), result, now, reason);

    private bool Complete(HostMutationActorKey id, InteractionResult result, long now, string reason)
    {
        if (!entries.TryGetValue(id, out var entry) || entry.Result != null) return false;
        string boundedReason = string.IsNullOrEmpty(reason) ? string.Empty : reason[..Math.Min(reason.Length, 96)];
        entries[id] = entry with { Result = result, Updated = now, Reason = boundedReason };
        Prune(now);
        return true;
    }

    internal void RebindReplyPeer(long hostEpoch, Guid playerIdentity, string action, string key, int newPeer)
    {
        if (hostEpoch <= 0 || playerIdentity == Guid.Empty) return;
        var id = HostMutationActorKey.ForAuthenticated(hostEpoch, playerIdentity, action, key);
        if (entries.TryGetValue(id, out var entry))
            entries[id] = entry with { ReplyPeer = newPeer > 0 ? newPeer : 0 };
    }

    internal void Prune(long now)
    {
        foreach (var pair in entries.Where(p => p.Value.Result != null && now - p.Value.Updated >= LifetimeMs).ToArray())
            entries.Remove(pair.Key);
        int excess = entries.Count - MaxEntries;
        if (excess <= 0) return;
        foreach (var entry in entries.Values.Where(e => e.Result != null)
                     .OrderBy(e => e.Updated)
                     .ThenBy(e => e.Id.HostEpoch)
                     .ThenBy(e => e.Id.PlayerIdentity)
                     .ThenBy(e => e.Id.LegacyPeer)
                     .ThenBy(e => e.Id.Action, StringComparer.Ordinal)
                     .ThenBy(e => e.Id.Key, StringComparer.Ordinal)
                     .Take(excess).ToArray())
            entries.Remove(entry.Id);
    }

    internal void Disconnect(int peer, long now)
    {
        foreach (var pair in entries.ToArray())
        {
            var entry = pair.Value;
            if (entry.Id.IsAuthenticatedPlayer)
            {
                // Keep authenticated same-room terminal and in-flight entries intact; only clear the old reply address.
                if (entry.ReplyPeer == peer)
                    entries[pair.Key] = entry with { ReplyPeer = 0 };
            }
            else if (entry.Id.LegacyPeer == peer)
            {
                entries[pair.Key] = entry with { Result = InteractionResult.Unknown, Updated = now, ReplyPeer = 0 };
            }
        }
    }

    internal void Clear() => entries.Clear();
}
