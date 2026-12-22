using System.Diagnostics;
using System.Text;

namespace RimCoop.Gameplay;

public enum ColonyGovernanceMode : byte
{
    SharedColonyCoop = 0,
    IndependentMultiColony = 1
}

public enum ColonyTimeScale : byte
{
    Paused = 0,
    Normal1x = 1,
    Fast2x = 2,
    Superfast3x = 3
}

[Flags]
public enum AllianceGrantFlags : byte
{
    None = 0,
    ViewStatus = 1 << 0,
    CommandPawns = 1 << 1,
    TransferHoldings = 1 << 2,
    BuildAndModify = 1 << 3,
    ManageQuests = 1 << 4,
    FullCoManagement = ViewStatus | CommandPawns | TransferHoldings | BuildAndModify | ManageQuests
}

public enum ColonyEventKind : byte
{
    QuestDeadline = 1,
    ScheduledRaid = 2
}

public enum HoldingLocationKind : byte
{
    OnMap = 1,
    InCrossMapTransit = 2
}

public sealed record ColonyHoldingStack(
    int StackId,
    int OwnerColonyId,
    string DefName,
    int Count,
    HoldingLocationKind LocationKind,
    int MapOrTransferId);

public sealed record ColonyPawnRecord(
    int PawnId,
    int OwnerColonyId,
    HoldingLocationKind LocationKind,
    int MapOrTransferId);

public sealed record ScheduledColonyWorldEvent(
    int EventId,
    int TargetColonyId,
    ColonyEventKind Kind,
    string DefName,
    long TriggerAtColonyVirtualTick,
    bool Triggered);

public sealed record CrossMapTransitManifest(
    int TransferId,
    int OriginColonyId,
    int DestinationColonyId,
    int OriginMapId,
    int DestinationMapId,
    IReadOnlyList<int> PawnIds,
    IReadOnlyList<(int StackId, string DefName, int Count)> CargoStacks,
    long DepartureColonyVirtualTick,
    long ArrivalDestColonyVirtualTick,
    bool TransferOwnershipOnArrival);

/// <summary>
/// T2-08: Multi-colony & independent time system prototype and invariant verifier.
/// Preserves SharedColonyCoop as default while providing independent per-colony virtual clocks,
/// pause & offline hibernation, pawn/item ownership, revocable alliance grants, atomic cross-map
/// escrow transfers (0 duplication / 0 loss), per-colony quest & raid timers, save/load & reconnect
/// serialization, and step-cost performance telemetry.
/// </summary>
public sealed class MultiColonyAutonomySystem
{
    private sealed class ColonyState
    {
        public required int ColonyId { get; init; }
        public required string OwnerPlayerKey { get; init; }
        public required int HomeMapId { get; set; }
        public ColonyTimeScale DesiredSpeed { get; set; } = ColonyTimeScale.Normal1x;
        public bool IsOwnerOnline { get; set; } = true;
        public long VirtualTicks { get; set; }
        public bool IsHibernating => !IsOwnerOnline;
        public ColonyTimeScale EffectiveSpeed => IsHibernating ? ColonyTimeScale.Paused : DesiredSpeed;
    }

    private readonly Dictionary<int, ColonyState> _colonies = new();
    private readonly Dictionary<string, int> _colonyByPlayerKey = new(StringComparer.Ordinal);
    private readonly Dictionary<(int GrantorColonyId, int GranteeColonyId), AllianceGrantFlags> _alliances = new();
    private readonly Dictionary<int, ColonyPawnRecord> _pawns = new();
    private readonly Dictionary<int, ColonyHoldingStack> _holdings = new();
    private readonly Dictionary<int, CrossMapTransitManifest> _inTransit = new();
    private readonly Dictionary<int, ScheduledColonyWorldEvent> _events = new();
    private readonly List<int> _firedEventIdsLog = new();

    private long _globalWorldAstronomicalTick;
    private int _nextTransferId = 1;
    private int _nextEventId = 1;

    public ColonyGovernanceMode Mode { get; private set; } = ColonyGovernanceMode.SharedColonyCoop;
    public long GlobalWorldAstronomicalTick => _globalWorldAstronomicalTick;
    public IReadOnlyList<int> FiredEventIdsLog => _firedEventIdsLog;
    public double LastStepDurationMicroseconds { get; private set; }

    public void SetGovernanceMode(ColonyGovernanceMode mode) => Mode = mode;

    public int RegisterColony(int colonyId, string ownerPlayerKey, int homeMapId, long initialVirtualTicks = 0)
    {
        if (colonyId <= 0) throw new ArgumentOutOfRangeException(nameof(colonyId));
        if (string.IsNullOrWhiteSpace(ownerPlayerKey)) throw new ArgumentException("Owner key required.", nameof(ownerPlayerKey));
        if (initialVirtualTicks < 0) throw new ArgumentOutOfRangeException(nameof(initialVirtualTicks));

        var state = new ColonyState
        {
            ColonyId = colonyId,
            OwnerPlayerKey = ownerPlayerKey.Trim(),
            HomeMapId = homeMapId,
            VirtualTicks = initialVirtualTicks,
            DesiredSpeed = ColonyTimeScale.Normal1x,
            IsOwnerOnline = true
        };
        _colonies[colonyId] = state;
        _colonyByPlayerKey[state.OwnerPlayerKey] = colonyId;
        return colonyId;
    }

    public long GetColonyVirtualTicks(int colonyId) =>
        _colonies.TryGetValue(colonyId, out var c) ? c.VirtualTicks : 0;

    public bool IsColonyHibernating(int colonyId) =>
        _colonies.TryGetValue(colonyId, out var c) && c.IsHibernating;

    public ColonyTimeScale GetEffectiveSpeed(int colonyId) =>
        _colonies.TryGetValue(colonyId, out var c) ? c.EffectiveSpeed : ColonyTimeScale.Paused;

    public bool TrySetColonySpeed(string actorPlayerKey, int targetColonyId, ColonyTimeScale speed)
    {
        if (!_colonies.TryGetValue(targetColonyId, out var target))
            return false;
        if (Mode == ColonyGovernanceMode.IndependentMultiColony &&
            !string.Equals(target.OwnerPlayerKey, actorPlayerKey, StringComparison.Ordinal))
        {
            return false;
        }
        target.DesiredSpeed = speed;
        return true;
    }

    public bool SetOwnerOnlineState(string ownerPlayerKey, bool isOnline)
    {
        if (!_colonyByPlayerKey.TryGetValue(ownerPlayerKey, out int colonyId) ||
            !_colonies.TryGetValue(colonyId, out var colony))
        {
            return false;
        }
        colony.IsOwnerOnline = isOnline;
        return true;
    }

    // ==================== Ownership & Revocable Alliance Grants ====================

    public void RegisterPawn(int pawnId, int ownerColonyId, int mapId)
    {
        if (!_colonies.ContainsKey(ownerColonyId))
            throw new InvalidOperationException($"Unknown colony {ownerColonyId}.");
        _pawns[pawnId] = new ColonyPawnRecord(pawnId, ownerColonyId, HoldingLocationKind.OnMap, mapId);
    }

    public void RegisterHoldingStack(int stackId, int ownerColonyId, string defName, int count, int mapId)
    {
        if (!_colonies.ContainsKey(ownerColonyId))
            throw new InvalidOperationException($"Unknown colony {ownerColonyId}.");
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        _holdings[stackId] = new ColonyHoldingStack(stackId, ownerColonyId, defName, count, HoldingLocationKind.OnMap, mapId);
    }

    public bool GrantAlliance(string grantorOwnerKey, int grantorColonyId, int granteeColonyId, AllianceGrantFlags grants)
    {
        if (!_colonies.TryGetValue(grantorColonyId, out var grantor) || !_colonies.ContainsKey(granteeColonyId))
            return false;
        if (!string.Equals(grantor.OwnerPlayerKey, grantorOwnerKey, StringComparison.Ordinal))
            return false;
        if (grants == AllianceGrantFlags.None)
            _alliances.Remove((grantorColonyId, granteeColonyId));
        else
            _alliances[(grantorColonyId, granteeColonyId)] = grants;
        return true;
    }

    public bool RevokeAlliance(string grantorOwnerKey, int grantorColonyId, int granteeColonyId) =>
        GrantAlliance(grantorOwnerKey, grantorColonyId, granteeColonyId, AllianceGrantFlags.None);

    public bool CanActorOperateOnColony(string actorPlayerKey, int targetOwnerColonyId, AllianceGrantFlags requiredGrant)
    {
        if (Mode == ColonyGovernanceMode.SharedColonyCoop)
            return !string.IsNullOrWhiteSpace(actorPlayerKey);

        if (!_colonyByPlayerKey.TryGetValue(actorPlayerKey, out int actorColonyId) ||
            !_colonies.TryGetValue(actorColonyId, out var actorColony) ||
            !actorColony.IsOwnerOnline)
        {
            return false;
        }
        if (actorColonyId == targetOwnerColonyId)
            return true;

        // Offline hibernating colonies lock holdings against non-owner mutation unless explicitly granted
        if (!_alliances.TryGetValue((targetOwnerColonyId, actorColonyId), out var flags))
            return false;
        return (flags & requiredGrant) == requiredGrant;
    }

    public bool TryCommandPawn(string actorPlayerKey, int pawnId)
    {
        if (!_pawns.TryGetValue(pawnId, out var pawn) || pawn.LocationKind != HoldingLocationKind.OnMap)
            return false;
        if (_colonies.TryGetValue(pawn.OwnerColonyId, out var ownerColony) && ownerColony.IsHibernating &&
            !string.Equals(ownerColony.OwnerPlayerKey, actorPlayerKey, StringComparison.Ordinal))
        {
            if (!CanActorOperateOnColony(actorPlayerKey, pawn.OwnerColonyId, AllianceGrantFlags.CommandPawns))
                return false;
        }
        return CanActorOperateOnColony(actorPlayerKey, pawn.OwnerColonyId, AllianceGrantFlags.CommandPawns);
    }

    // ==================== Independent Time & World Event Advancement ====================

    public int ScheduleColonyWorldEvent(int targetColonyId, ColonyEventKind kind, string defName, long delayVirtualTicks)
    {
        if (!_colonies.TryGetValue(targetColonyId, out var col))
            throw new InvalidOperationException($"Unknown colony {targetColonyId}.");
        if (delayVirtualTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(delayVirtualTicks));

        int id = _nextEventId++;
        _events[id] = new ScheduledColonyWorldEvent(
            id,
            targetColonyId,
            kind,
            defName,
            col.VirtualTicks + delayVirtualTicks,
            Triggered: false);
        return id;
    }

    public void StepBaseTicks(int baseSteps = 1)
    {
        if (baseSteps <= 0) return;
        long t0 = Stopwatch.GetTimestamp();

        for (int step = 0; step < baseSteps; step++)
        {
            _globalWorldAstronomicalTick++;

            foreach (var col in _colonies.Values)
            {
                long delta = (long)col.EffectiveSpeed;
                long nextTick = col.VirtualTicks + delta;
                if (nextTick < col.VirtualTicks)
                    throw new InvalidOperationException("Monotonic colony clock invariant violated (time rollback).");
                col.VirtualTicks = nextTick;
            }

            // Evaluate per-colony quest & raid timers strictly against each target colony's active virtual clock
            foreach (var (evId, ev) in _events.ToArray())
            {
                if (ev.Triggered || !_colonies.TryGetValue(ev.TargetColonyId, out var targetCol) || targetCol.IsHibernating)
                    continue;
                if (targetCol.VirtualTicks >= ev.TriggerAtColonyVirtualTick)
                {
                    _events[evId] = ev with { Triggered = true };
                    _firedEventIdsLog.Add(evId);
                }
            }
        }

        LastStepDurationMicroseconds = Stopwatch.GetElapsedTime(t0).TotalMicroseconds / baseSteps;
    }

    // ==================== Atomic Cross-Map Escrow Transport ====================

    public bool TryBeginCrossMapTransfer(
        string actorPlayerKey,
        int originColonyId,
        int destColonyId,
        IReadOnlyList<int> pawnIds,
        IReadOnlyList<(int StackId, int TransferCount)> requestedStacks,
        long transitDestVirtualTicks,
        bool transferOwnershipOnArrival,
        out int transferId)
    {
        transferId = 0;
        if (!_colonies.TryGetValue(originColonyId, out var origin) ||
            !_colonies.TryGetValue(destColonyId, out var dest))
        {
            return false;
        }
        if (!CanActorOperateOnColony(actorPlayerKey, originColonyId, AllianceGrantFlags.TransferHoldings))
            return false;

        // Validate all pawns exist on origin map and belong to authorized colony
        for (int i = 0; i < pawnIds.Count; i++)
        {
            if (!_pawns.TryGetValue(pawnIds[i], out var pr) ||
                pr.LocationKind != HoldingLocationKind.OnMap ||
                pr.MapOrTransferId != origin.HomeMapId ||
                !CanActorOperateOnColony(actorPlayerKey, pr.OwnerColonyId, AllianceGrantFlags.CommandPawns))
            {
                return false;
            }
        }

        // Validate all item stacks exist on origin map with sufficient count
        for (int i = 0; i < requestedStacks.Count; i++)
        {
            var (stackId, reqCount) = requestedStacks[i];
            if (reqCount <= 0 ||
                !_holdings.TryGetValue(stackId, out var st) ||
                st.LocationKind != HoldingLocationKind.OnMap ||
                st.MapOrTransferId != origin.HomeMapId ||
                st.Count < reqCount ||
                !CanActorOperateOnColony(actorPlayerKey, st.OwnerColonyId, AllianceGrantFlags.TransferHoldings))
            {
                return false;
            }
        }

        // Atomic escrow commit
        int tid = _nextTransferId++;
        for (int i = 0; i < pawnIds.Count; i++)
        {
            var pr = _pawns[pawnIds[i]];
            _pawns[pr.PawnId] = pr with { LocationKind = HoldingLocationKind.InCrossMapTransit, MapOrTransferId = tid };
        }

        var cargoList = new List<(int StackId, string DefName, int Count)>(requestedStacks.Count);
        for (int i = 0; i < requestedStacks.Count; i++)
        {
            var (stackId, reqCount) = requestedStacks[i];
            var st = _holdings[stackId];
            if (st.Count == reqCount)
            {
                _holdings[stackId] = st with { LocationKind = HoldingLocationKind.InCrossMapTransit, MapOrTransferId = tid };
                cargoList.Add((stackId, st.DefName, reqCount));
            }
            else
            {
                // Split off a dedicated escrow stack ID without losing or duplicating a single unit!
                _holdings[stackId] = st with { Count = st.Count - reqCount };
                int splitId = FindNextFreeStackId(stackId);
                _holdings[splitId] = new ColonyHoldingStack(splitId, st.OwnerColonyId, st.DefName, reqCount, HoldingLocationKind.InCrossMapTransit, tid);
                cargoList.Add((splitId, st.DefName, reqCount));
            }
        }

        _inTransit[tid] = new CrossMapTransitManifest(
            tid,
            originColonyId,
            destColonyId,
            origin.HomeMapId,
            dest.HomeMapId,
            pawnIds.ToArray(),
            cargoList.AsReadOnly(),
            origin.VirtualTicks,
            dest.VirtualTicks + Math.Max(0, transitDestVirtualTicks),
            transferOwnershipOnArrival);

        transferId = tid;
        return true;
    }

    public bool TryCompleteCrossMapArrival(int transferId)
    {
        if (!_inTransit.Remove(transferId, out var manifest) ||
            !_colonies.TryGetValue(manifest.DestinationColonyId, out var dest))
        {
            return false;
        }

        for (int i = 0; i < manifest.PawnIds.Count; i++)
        {
            int pid = manifest.PawnIds[i];
            if (_pawns.TryGetValue(pid, out var pr))
            {
                _pawns[pid] = pr with
                {
                    OwnerColonyId = manifest.TransferOwnershipOnArrival ? manifest.DestinationColonyId : pr.OwnerColonyId,
                    LocationKind = HoldingLocationKind.OnMap,
                    MapOrTransferId = dest.HomeMapId
                };
            }
        }

        for (int i = 0; i < manifest.CargoStacks.Count; i++)
        {
            int sid = manifest.CargoStacks[i].StackId;
            if (_holdings.TryGetValue(sid, out var st))
            {
                _holdings[sid] = st with
                {
                    OwnerColonyId = manifest.TransferOwnershipOnArrival ? manifest.DestinationColonyId : st.OwnerColonyId,
                    LocationKind = HoldingLocationKind.OnMap,
                    MapOrTransferId = dest.HomeMapId
                };
            }
        }
        return true;
    }

    public int ComputeTotalItemUnitsAcrossAllMapsAndTransit(string defName)
    {
        int sum = 0;
        foreach (var st in _holdings.Values)
        {
            if (string.Equals(st.DefName, defName, StringComparison.Ordinal))
                sum += st.Count;
        }
        return sum;
    }

    public int TotalTrackedPawnCount => _pawns.Count;
    public IReadOnlyDictionary<int, ColonyPawnRecord> Pawns => _pawns;
    public IReadOnlyDictionary<int, ColonyHoldingStack> Holdings => _holdings;
    public IReadOnlyDictionary<int, ScheduledColonyWorldEvent> Events => _events;

    // ==================== Save / Load & Reconnect State Persistence ====================

    public byte[] ExportSnapshotBytes()
    {
        using var ms = new MemoryStream(512);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)1); // version
        w.Write((byte)Mode);
        w.Write(_globalWorldAstronomicalTick);
        w.Write(_nextTransferId);
        w.Write(_nextEventId);

        w.Write(_colonies.Count);
        foreach (var c in _colonies.Values)
        {
            w.Write(c.ColonyId);
            w.Write(c.OwnerPlayerKey);
            w.Write(c.HomeMapId);
            w.Write((byte)c.DesiredSpeed);
            w.Write(c.IsOwnerOnline);
            w.Write(c.VirtualTicks);
        }

        w.Write(_alliances.Count);
        foreach (var ((g1, g2), flags) in _alliances)
        {
            w.Write(g1);
            w.Write(g2);
            w.Write((byte)flags);
        }

        w.Write(_pawns.Count);
        foreach (var p in _pawns.Values)
        {
            w.Write(p.PawnId);
            w.Write(p.OwnerColonyId);
            w.Write((byte)p.LocationKind);
            w.Write(p.MapOrTransferId);
        }

        w.Write(_holdings.Count);
        foreach (var h in _holdings.Values)
        {
            w.Write(h.StackId);
            w.Write(h.OwnerColonyId);
            w.Write(h.DefName);
            w.Write(h.Count);
            w.Write((byte)h.LocationKind);
            w.Write(h.MapOrTransferId);
        }

        w.Write(_inTransit.Count);
        foreach (var tr in _inTransit.Values)
        {
            w.Write(tr.TransferId);
            w.Write(tr.OriginColonyId);
            w.Write(tr.DestinationColonyId);
            w.Write(tr.OriginMapId);
            w.Write(tr.DestinationMapId);
            w.Write(tr.PawnIds.Count);
            for (int i = 0; i < tr.PawnIds.Count; i++) w.Write(tr.PawnIds[i]);
            w.Write(tr.CargoStacks.Count);
            for (int i = 0; i < tr.CargoStacks.Count; i++)
            {
                w.Write(tr.CargoStacks[i].StackId);
                w.Write(tr.CargoStacks[i].DefName);
                w.Write(tr.CargoStacks[i].Count);
            }
            w.Write(tr.DepartureColonyVirtualTick);
            w.Write(tr.ArrivalDestColonyVirtualTick);
            w.Write(tr.TransferOwnershipOnArrival);
        }

        w.Write(_events.Count);
        foreach (var ev in _events.Values)
        {
            w.Write(ev.EventId);
            w.Write(ev.TargetColonyId);
            w.Write((byte)ev.Kind);
            w.Write(ev.DefName);
            w.Write(ev.TriggerAtColonyVirtualTick);
            w.Write(ev.Triggered);
        }

        return ms.ToArray();
    }

    public void ImportSnapshotBytes(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        byte ver = r.ReadByte();
        if (ver != 1) throw new InvalidDataException($"Unsupported MultiColony snapshot version {ver}.");

        var nextMode = (ColonyGovernanceMode)r.ReadByte();
        long nextGlobalTick = r.ReadInt64();
        if (nextGlobalTick < _globalWorldAstronomicalTick)
            throw new InvalidOperationException("Rejected snapshot import that would roll back global world clock.");

        int nextTid = r.ReadInt32();
        int nextEid = r.ReadInt32();

        int colCount = r.ReadInt32();
        var loadedCols = new Dictionary<int, ColonyState>(colCount);
        var loadedByPlayer = new Dictionary<string, int>(colCount, StringComparer.Ordinal);
        for (int i = 0; i < colCount; i++)
        {
            int cid = r.ReadInt32();
            string owner = r.ReadString();
            int homeMap = r.ReadInt32();
            var speed = (ColonyTimeScale)r.ReadByte();
            bool online = r.ReadBoolean();
            long vTicks = r.ReadInt64();
            if (_colonies.TryGetValue(cid, out var existing) && vTicks < existing.VirtualTicks)
                throw new InvalidOperationException($"Rejected snapshot import that would roll back Colony #{cid} virtual clock ({vTicks} < {existing.VirtualTicks}).");

            var cs = new ColonyState
            {
                ColonyId = cid,
                OwnerPlayerKey = owner,
                HomeMapId = homeMap,
                DesiredSpeed = speed,
                IsOwnerOnline = online,
                VirtualTicks = vTicks
            };
            loadedCols[cid] = cs;
            loadedByPlayer[owner] = cid;
        }

        Mode = nextMode;
        _globalWorldAstronomicalTick = nextGlobalTick;
        _nextTransferId = nextTid;
        _nextEventId = nextEid;
        _colonies.Clear();
        _colonyByPlayerKey.Clear();
        foreach (var (k, v) in loadedCols) _colonies[k] = v;
        foreach (var (k, v) in loadedByPlayer) _colonyByPlayerKey[k] = v;

        _alliances.Clear();
        int alCount = r.ReadInt32();
        for (int i = 0; i < alCount; i++)
            _alliances[(r.ReadInt32(), r.ReadInt32())] = (AllianceGrantFlags)r.ReadByte();

        _pawns.Clear();
        int pCount = r.ReadInt32();
        for (int i = 0; i < pCount; i++)
        {
            int pid = r.ReadInt32();
            _pawns[pid] = new ColonyPawnRecord(pid, r.ReadInt32(), (HoldingLocationKind)r.ReadByte(), r.ReadInt32());
        }

        _holdings.Clear();
        int hCount = r.ReadInt32();
        for (int i = 0; i < hCount; i++)
        {
            int sid = r.ReadInt32();
            _holdings[sid] = new ColonyHoldingStack(sid, r.ReadInt32(), r.ReadString(), r.ReadInt32(), (HoldingLocationKind)r.ReadByte(), r.ReadInt32());
        }

        _inTransit.Clear();
        int trCount = r.ReadInt32();
        for (int i = 0; i < trCount; i++)
        {
            int tid = r.ReadInt32();
            int origCol = r.ReadInt32();
            int dstCol = r.ReadInt32();
            int origMap = r.ReadInt32();
            int dstMap = r.ReadInt32();
            int pLen = r.ReadInt32();
            var pids = new int[pLen];
            for (int j = 0; j < pLen; j++) pids[j] = r.ReadInt32();
            int cLen = r.ReadInt32();
            var cargo = new List<(int, string, int)>(cLen);
            for (int j = 0; j < cLen; j++) cargo.Add((r.ReadInt32(), r.ReadString(), r.ReadInt32()));
            long dep = r.ReadInt64();
            long arr = r.ReadInt64();
            bool xferOwn = r.ReadBoolean();
            _inTransit[tid] = new CrossMapTransitManifest(tid, origCol, dstCol, origMap, dstMap, pids, cargo.AsReadOnly(), dep, arr, xferOwn);
        }

        _events.Clear();
        int evCount = r.ReadInt32();
        for (int i = 0; i < evCount; i++)
        {
            int eid = r.ReadInt32();
            _events[eid] = new ScheduledColonyWorldEvent(eid, r.ReadInt32(), (ColonyEventKind)r.ReadByte(), r.ReadString(), r.ReadInt64(), r.ReadBoolean());
        }
    }

    private int FindNextFreeStackId(int seed)
    {
        int id = Math.Max(10000, seed + 10000);
        while (_holdings.ContainsKey(id))
            id++;
        return id;
    }
}
