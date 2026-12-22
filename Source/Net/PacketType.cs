namespace RimCoop.Net;

public enum PacketType : byte
{
    Hello = 1,
    Welcome = 2,
    Reject = 3,
    Ping = 4,
    Pong = 5,

    WorldSnapshotBegin = 10,
    WorldSnapshotChunk = 11,
    WorldSnapshotEnd = 12,
    WorldSnapshotReady = 13,
    DefCatalogSync = 14,

    TickSync = 20,
    PawnPoseBatch = 21,
    ThingSpawnScribe = 22,
    ThingDespawn = 23,
    ThingRefreshScribe = 24,
    GridDelta = 25,
    DesignationDelta = 26,
    VisualEventBatch = 27,
    InspectRefreshRequest = 28,
    MapSubstateScribe = 29,

    ClientCommand = 30,
    CommandReceipt = 31,
    CommandAck = 32,
    FloatMenuInvoke = 33,
    GizmoInvoke = 34,
    DesignatorInvoke = 35,
    TimeControlRequest = 36,
    ColonyStateAction = 37,
    PawnInspectSync = 38,
    TradeExecuteRequest = 39,

    CustomModSync = 40,
    WorldEventSync = 41,
    CoopEvent = 42,
    RemotePromptSync = 43,
    TradeResult = 44,
    MapSubstateChunk = 45,
    MapVisualFrame = 46,
    StateIntegritySync = 47,
    ReplayResumeSync = 48,
    PlaceholderMarkerSync = 49,
    IntentResult = 50
}
