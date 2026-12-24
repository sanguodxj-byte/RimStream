namespace RimCoop.Net;

public enum PacketDirection : byte
{
    ClientToHost = 1,
    HostToClient = 2,
    Bidirectional = 3
}

public readonly record struct PacketMeta(
    PacketType Type,
    bool IsControl,
    PacketDirection Direction,
    bool DeferDuringSnapshotLoad,
    bool RequiresMirrorReady);

/// <summary>
/// Single source of truth for packet classification (control vs stream dictionary bypass,
/// directionality, snapshot-load deferral, and client Mirror-world readiness gating).
/// Pure .NET with zero Verse dependency.
/// </summary>
public static class PacketDescriptor
{
    private static readonly Dictionary<PacketType, PacketMeta> Table = new()
    {
        // Control packets (always stateless uncompressed/LZ4, exempt from chained dictionary)
        [PacketType.Hello] = new(PacketType.Hello, true, PacketDirection.ClientToHost, false, false),
        [PacketType.Welcome] = new(PacketType.Welcome, true, PacketDirection.HostToClient, false, false),
        [PacketType.Reject] = new(PacketType.Reject, true, PacketDirection.HostToClient, false, false),
        [PacketType.Ping] = new(PacketType.Ping, true, PacketDirection.Bidirectional, false, false),
        [PacketType.Pong] = new(PacketType.Pong, true, PacketDirection.Bidirectional, false, false),

        // Bootstrap / Snapshot / Catalog transfer
        [PacketType.WorldSnapshotBegin] = new(PacketType.WorldSnapshotBegin, false, PacketDirection.HostToClient, false, false),
        [PacketType.WorldSnapshotChunk] = new(PacketType.WorldSnapshotChunk, false, PacketDirection.HostToClient, false, false),
        [PacketType.WorldSnapshotEnd] = new(PacketType.WorldSnapshotEnd, false, PacketDirection.HostToClient, false, false),
        [PacketType.WorldSnapshotReady] = new(PacketType.WorldSnapshotReady, false, PacketDirection.ClientToHost, false, false),
        [PacketType.DefCatalogSync] = new(PacketType.DefCatalogSync, false, PacketDirection.HostToClient, false, false),

        // Host -> Client live mirror sync stream (deferred while snapshot is downloading/loading)
        [PacketType.TickSync] = new(PacketType.TickSync, false, PacketDirection.HostToClient, true, true),
        [PacketType.PawnPoseBatch] = new(PacketType.PawnPoseBatch, false, PacketDirection.HostToClient, true, true),
        [PacketType.ThingSpawnScribe] = new(PacketType.ThingSpawnScribe, false, PacketDirection.HostToClient, true, true),
        [PacketType.ThingDespawn] = new(PacketType.ThingDespawn, false, PacketDirection.HostToClient, true, true),
        [PacketType.ThingRefreshScribe] = new(PacketType.ThingRefreshScribe, false, PacketDirection.HostToClient, true, true),
        [PacketType.GridDelta] = new(PacketType.GridDelta, false, PacketDirection.HostToClient, true, true),
        [PacketType.DesignationDelta] = new(PacketType.DesignationDelta, false, PacketDirection.HostToClient, true, true),
        [PacketType.MapVisualFrame] = new(PacketType.MapVisualFrame, false, PacketDirection.HostToClient, true, true),
        [PacketType.VisualEventBatch] = new(PacketType.VisualEventBatch, false, PacketDirection.HostToClient, true, true),
        [PacketType.InspectRefreshRequest] = new(PacketType.InspectRefreshRequest, false, PacketDirection.ClientToHost, false, true),
        [PacketType.MapSubstateScribe] = new(PacketType.MapSubstateScribe, false, PacketDirection.HostToClient, true, true),

        // Commands, Intents & World/UI Events
        [PacketType.ClientCommand] = new(PacketType.ClientCommand, false, PacketDirection.ClientToHost, false, true),
        [PacketType.CommandReceipt] = new(PacketType.CommandReceipt, false, PacketDirection.HostToClient, false, true),
        [PacketType.CommandAck] = new(PacketType.CommandAck, false, PacketDirection.ClientToHost, false, false),
        [PacketType.FloatMenuInvoke] = new(PacketType.FloatMenuInvoke, false, PacketDirection.ClientToHost, false, true),
        [PacketType.GizmoInvoke] = new(PacketType.GizmoInvoke, false, PacketDirection.ClientToHost, false, true),
        [PacketType.DesignatorInvoke] = new(PacketType.DesignatorInvoke, false, PacketDirection.ClientToHost, false, true),
        [PacketType.TimeControlRequest] = new(PacketType.TimeControlRequest, false, PacketDirection.ClientToHost, false, true),
        [PacketType.ColonyStateAction] = new(PacketType.ColonyStateAction, false, PacketDirection.Bidirectional, true, true),
        [PacketType.PawnInspectSync] = new(PacketType.PawnInspectSync, false, PacketDirection.HostToClient, true, true),
        [PacketType.TradeExecuteRequest] = new(PacketType.TradeExecuteRequest, false, PacketDirection.ClientToHost, false, true),
        [PacketType.TradeResult] = new(PacketType.TradeResult, false, PacketDirection.HostToClient, false, true),
        [PacketType.MapSubstateChunk] = new(PacketType.MapSubstateChunk, false, PacketDirection.HostToClient, true, true),
        [PacketType.CustomModSync] = new(PacketType.CustomModSync, false, PacketDirection.Bidirectional, true, true),
        [PacketType.WorldEventSync] = new(PacketType.WorldEventSync, false, PacketDirection.Bidirectional, true, true),
        [PacketType.CoopEvent] = new(PacketType.CoopEvent, false, PacketDirection.Bidirectional, false, true),
        [PacketType.RemotePromptSync] = new(PacketType.RemotePromptSync, false, PacketDirection.Bidirectional, false, true),
        [PacketType.StateIntegritySync] = new(PacketType.StateIntegritySync, false, PacketDirection.Bidirectional, false, true),
        [PacketType.ReplayResumeSync] = new(PacketType.ReplayResumeSync, false, PacketDirection.Bidirectional, false, false),
        [PacketType.PlaceholderMarkerSync] = new(PacketType.PlaceholderMarkerSync, false, PacketDirection.HostToClient, true, true),
        [PacketType.IntentResult] = new(PacketType.IntentResult, false, PacketDirection.HostToClient, false, true)
    };

    public static bool TryGet(PacketType type, out PacketMeta meta) => Table.TryGetValue(type, out meta);

    public static bool IsControl(PacketType type) =>
        Table.TryGetValue(type, out var meta) ? meta.IsControl : (byte)type < (byte)PacketType.WorldSnapshotBegin;

    /// <summary>
    /// Control frames and low-latency interactive player input / receipt / prompt / time packets
    /// that carry no state-stream ordering dependency on bulk background Scribe substates or snapshot chunks.
    /// </summary>
    public static bool IsInteractiveOrControl(PacketType type) =>
        IsControl(type) ||
        type is PacketType.InspectRefreshRequest
            or PacketType.ClientCommand
            or PacketType.CommandReceipt
            or PacketType.CommandAck
            or PacketType.FloatMenuInvoke
            or PacketType.GizmoInvoke
            or PacketType.DesignatorInvoke
            or PacketType.TimeControlRequest
            or PacketType.TradeExecuteRequest
            or PacketType.TradeResult
            or PacketType.CoopEvent
            or PacketType.RemotePromptSync
            or PacketType.IntentResult;

    public static bool ShouldDeferDuringSnapshotLoad(PacketType type) =>
        Table.TryGetValue(type, out var meta) && meta.DeferDuringSnapshotLoad;

    public static bool RequiresMirrorReady(PacketType type) =>
        !Table.TryGetValue(type, out var meta) || meta.RequiresMirrorReady;
}
