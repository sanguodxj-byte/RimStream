using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimCoop.UI;
using Verse;

namespace RimCoop.Commands;

/// <summary>Task 3 prediction lifecycle. Local previews never authoritatively mutate game state.</summary>
public static class Task3Session
{
    private static bool _initialized;
    private static long _confirmedSnapshotEpoch;
    private static Guid _confirmedSnapshotId;
    private static int _confirmedSnapshotTick;
    private static readonly HostPredictedIntentLedger HostIntents = new();
    private static readonly HostIntentResultOutbox IntentResultOutbox = new();
    private static readonly Dictionary<long, PredictionScope> MoveScopes = new();
    private static readonly Dictionary<(int MapId, int PawnId), int> QueuedMoveCounters = new();
    private static int _displayedPreviewMapId = -1;

    internal static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        RimCoopSession.ClientPacketReceived += OnClientPacket;
        RimCoopSession.ClientDisconnected += _ =>
        {
            if (MirrorWorldBootstrap.IsCurrentGameMirror && ShortDisconnectReplayService.Shared.HasResumableClientTicket)
                SuspendClientForResume();
            else
                ResetClient();
        };
        CommandSessionBridge.SessionReset += ResetClient;
        RimCoopSession.HostPeerDisconnected += peerId =>
        {
            HostIntents.Reset(peerId);
            IntentResultOutbox.Reset(peerId);
        };
    }

    public static bool TryGetCurrentSnapshotId(out Guid snapshotId)
    {
        snapshotId = _confirmedSnapshotId;
        return MirrorWorldBootstrap.IsMirrorWorldReady && snapshotId != Guid.Empty;
    }

    internal static void OnSnapshotCompleted(CompletedSnapshot snapshot)
    {
        if (_confirmedSnapshotId != Guid.Empty && _confirmedSnapshotId != snapshot.SnapshotId)
        {
            PredictionLedger.Shared.ClearAll();
            MoveScopes.Clear();
            QueuedMoveCounters.Clear();
        }
        _confirmedSnapshotEpoch = snapshot.HostEpoch;
        _confirmedSnapshotId = snapshot.SnapshotId;
        _confirmedSnapshotTick = snapshot.HostTick;
    }

    internal static void BindSnapshotScopeForTest(long hostEpoch, Guid snapshotId, int snapshotTick)
    {
        _confirmedSnapshotEpoch = hostEpoch;
        _confirmedSnapshotId = snapshotId;
        _confirmedSnapshotTick = snapshotTick;
    }

    private static bool CurrentScope(long epoch, int mapId, out PredictionScope scope)
    {
        scope = new(epoch, _confirmedSnapshotId, mapId, _confirmedSnapshotTick);
        return epoch > 0 && epoch == _confirmedSnapshotEpoch && _confirmedSnapshotId != Guid.Empty && mapId >= 0;
    }

    private static string TranslateOrFallback(string key, string fallback) =>
        LanguageDatabase.activeLanguage != null && key.CanTranslate() ? key.Translate().ToString() : fallback;

    public static void RegisterSubmittedDesignator(in DesignatorInvokePayload payload)
    {
        if (!(RimCoopMod.Settings?.EnableActionPrediction ?? true)) return;
        if (!CurrentScope(payload.HostEpoch, payload.MapId, out var scope)) return;
        PredictionCell[] cells = payload.Cells?.Select(c => new PredictionCell(c.X, c.Z)).ToArray() ?? Array.Empty<PredictionCell>();
        string targetField = $"designator:{payload.DesignatorTypeName}";
        if (cells.Length == 0 && payload.TargetThingId >= 0)
        {
            targetField = $"designator:{payload.DesignatorTypeName}:thing:{payload.TargetThingId}";
            var map = EntityLookup.FindMap(payload.MapId);
            var target = map != null ? EntityLookup.FindThingOnMap(map, payload.TargetThingId) : null;
            if (target != null)
            {
                var rect = target.def != null ? GenAdj.OccupiedRect(target.Position, target.Rotation, target.def.size) : CellRect.SingleCell(target.Position);
                var list = new List<PredictionCell>(Math.Max(1, rect.Area));
                foreach (var c in rect)
                    if (c.x >= 0 && c.z >= 0) list.Add(new PredictionCell(c.x, c.z));
                cells = list.Count > 0 ? list.ToArray() : [new PredictionCell(target.Position.x, target.Position.z)];
            }
        }
        string label = TranslateOrFallback("RimCoop_PredictionAwaitingHost", "Awaiting host");
        PredictionLedger.Shared.TryBegin(
            new PredictionKey(scope, PacketType.DesignatorInvoke, payload.Sequence),
            label,
            cells,
            targetField,
            Environment.TickCount64);
    }

    public static void RegisterSubmittedColonyAction(in ColonyStateActionPayload action)
    {
        if (!(RimCoopMod.Settings?.EnableActionPrediction ?? true)) return;
        if (action.Kind is not (ColonyStateActionKind.UniversalGizmoSlider or ColonyStateActionKind.WorkPriority) ||
            !CurrentScope(action.HostEpoch, action.MapId, out var scope)) return;
        PredictionLedger.Shared.TryBegin(
            new PredictionKey(scope, PacketType.ColonyStateAction, action.Sequence),
            action.IntParam.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null,
            $"{action.Kind}:{action.TargetId}:{action.DefName}",
            Environment.TickCount64,
            numericValue: action.IntParam);
    }

    public static bool TryGetPredictedColonyActionValue(
        int mapId,
        ColonyStateActionKind kind,
        int targetId,
        string defName,
        out int numericValue)
    {
        numericValue = 0;
        if (!(RimCoopMod.Settings?.EnableActionPrediction ?? true) ||
            !CurrentScope(_confirmedSnapshotEpoch, mapId, out var scope))
            return false;
        return PredictionLedger.Shared.TryGetPredictedNumericValue(
            scope,
            $"{kind}:{targetId}:{defName}",
            Environment.TickCount64,
            out numericValue);
    }

    public static void RegisterDraftedMove(long sequence, long hostEpoch, int mapId, int pawnId, int x, int z, bool queued = false)
    {
        if (!(RimCoopMod.Settings?.EnableActionPrediction ?? true)) return;
        if (sequence <= 0 || !CurrentScope(hostEpoch, mapId, out var scope) || MoveScopes.Count >= 256 || MoveScopes.ContainsKey(sequence)) return;

        string pawnKey = (mapId, pawnId) switch { var k => $"pawn:{k.pawnId}" };
        string targetField;
        string? supersedePrefix;
        string label;
        if (!queued)
        {
            QueuedMoveCounters.Remove((mapId, pawnId));
            targetField = pawnKey;
            supersedePrefix = pawnKey;
            label = TranslateOrFallback("RimCoop_PredictionMoving", "Moving");
        }
        else
        {
            int step = (QueuedMoveCounters.TryGetValue((mapId, pawnId), out int prev) ? prev : 1) + 1;
            QueuedMoveCounters[(mapId, pawnId)] = step;
            targetField = $"{pawnKey}:q:{sequence}";
            supersedePrefix = null;
            label = LanguageDatabase.activeLanguage != null && "RimCoop_PredictionMovingQueued".CanTranslate()
                ? "RimCoop_PredictionMovingQueued".Translate(step).ToString()
                : $"Queued #{step}";
        }

        if (PredictionLedger.Shared.TryBegin(
                new PredictionKey(scope, PacketType.ClientCommand, sequence),
                label,
                [new PredictionCell(x, z)],
                targetField,
                Environment.TickCount64,
                supersedeTargetPrefix: supersedePrefix))
        {
            MoveScopes.Add(sequence, scope);
        }
    }

    public static void NotifyColonyActionAppliedOnClient(in ColonyStateActionPayload appliedAction)
    {
        if (_confirmedSnapshotEpoch <= 0 || _confirmedSnapshotId == Guid.Empty)
            return;
        if (appliedAction.Kind is ColonyStateActionKind.UniversalGizmoSlider or ColonyStateActionKind.WorkPriority &&
            CurrentScope(_confirmedSnapshotEpoch, appliedAction.MapId, out var scope))
        {
            PredictionLedger.Shared.RetireTargetField(
                scope,
                $"{appliedAction.Kind}:{appliedAction.TargetId}:{appliedAction.DefName}");
        }
    }

    public static void NotifyAuthoritativeStateApplied(int mapId, long authorityStateSeq)
    {
        if (authorityStateSeq <= 0 || _confirmedSnapshotEpoch <= 0 || _confirmedSnapshotId == Guid.Empty)
            return;
        if (mapId >= 0)
        {
            PredictionLedger.Shared.RecordScopeAuthority(
                new PredictionScope(_confirmedSnapshotEpoch, _confirmedSnapshotId, mapId, _confirmedSnapshotTick),
                authorityStateSeq);
        }
        else if (_displayedPreviewMapId >= 0)
        {
            PredictionLedger.Shared.RecordScopeAuthority(
                new PredictionScope(_confirmedSnapshotEpoch, _confirmedSnapshotId, _displayedPreviewMapId, _confirmedSnapshotTick),
                authorityStateSeq);
        }
    }

    internal static bool TryBeginHostIntent(int peerId, long epoch, int mapId, long sequence,
        PacketType packet, string fieldName, out byte[]? decisionPacket)
    {
        decisionPacket = null;
        if (sequence <= 0 || !RimCoopSession.IsHost ||
            !MirrorWorldBootstrap.TryGetPredictionScope(peerId, epoch, mapId, out var scope)) return true;
        var key = new PredictionKey(scope, packet, sequence);
        var admission = HostIntents.Admit(peerId, key, Environment.TickCount64, out decisionPacket);
        if (admission == IntentAdmission.Execute) return true;
        if (admission == IntentAdmission.Superseded)
        {
            var rejected = new IntentResultEnvelope(scope, packet, sequence, IntentDecision.Unknown,
                Math.Max(0L, ShortDisconnectReplayService.Shared.CurrentHostStateSeq),
                Array.Empty<byte>(), 0, PackageContentStamp.TruncateUtf8(string.IsNullOrWhiteSpace(fieldName) ? "intent" : fieldName, 64));
            decisionPacket = IntentResultProtocol.Encode(rejected);
        }
        return false;
    }

    public static void PublishColonyResult(int peerId, in ColonyStateActionPayload input, bool applied) =>
        SendResult(peerId, input.HostEpoch, input.MapId, PacketType.ColonyStateAction, input.Sequence,
            applied ? IntentDecision.Accepted : IntentDecision.Rejected, Array.Empty<byte>(), input.IntParam,
            string.IsNullOrWhiteSpace(input.DefName) ? input.Kind.ToString() : input.DefName);

    internal static IntentResultEnvelope BuildDesignatorResultEnvelope(
        PredictionScope scope,
        in DesignatorInvokePayload input,
        IReadOnlyList<IntVec3> acceptedCells,
        bool unknown,
        long authorityVersion)
    {
        int inputCellCount = input.Cells?.Length ?? 0;
        bool isSingleTargetThing = input.TargetThingId >= 0 || inputCellCount == 0;
        byte[] mask = Array.Empty<byte>();
        IntentDecision decision;
        if (unknown)
        {
            decision = IntentDecision.Unknown;
        }
        else if (isSingleTargetThing)
        {
            decision = acceptedCells.Count > 0 ? IntentDecision.Accepted : IntentDecision.Rejected;
        }
        else
        {
            var acceptedSet = acceptedCells.Select(c => (c.x, c.z)).ToHashSet();
            int matchedBits = 0;
            byte[] candidateMask = new byte[(inputCellCount + 7) / 8];
            for (int i = 0; i < inputCellCount; i++)
            {
                if (acceptedSet.Contains((input.Cells![i].X, input.Cells[i].Z)))
                {
                    candidateMask[i / 8] |= (byte)(1 << (i % 8));
                    matchedBits++;
                }
            }

            if (matchedBits == 0)
            {
                decision = IntentDecision.Rejected;
            }
            else if (matchedBits == inputCellCount)
            {
                decision = IntentDecision.Accepted;
            }
            else
            {
                decision = IntentDecision.PartiallyAccepted;
                mask = candidateMask;
            }
        }

        string safeField = PackageContentStamp.TruncateUtf8(
            string.IsNullOrWhiteSpace(input.DesignatorTypeName) ? "designator" : input.DesignatorTypeName, 64);
        return new IntentResultEnvelope(
            scope,
            PacketType.DesignatorInvoke,
            input.Sequence,
            decision,
            Math.Max(0L, authorityVersion),
            mask,
            0,
            safeField);
    }

    public static void PublishDesignatorResult(int peerId, in DesignatorInvokePayload input,
        IReadOnlyList<IntVec3> acceptedCells, bool unknown)
    {
        if (peerId <= 0 || input.Sequence <= 0 || !RimCoopSession.IsHost || input.HostEpoch != RimCoopSession.HostEpoch ||
            !MirrorWorldBootstrap.TryGetPredictionScope(peerId, input.HostEpoch, input.MapId, out var scope))
            return;
        long authorityVersion = ComputeHostAuthorityVersion();
        var envelope = BuildDesignatorResultEnvelope(scope, input, acceptedCells, unknown, authorityVersion);
        byte[] packetBytes = IntentResultProtocol.Encode(envelope);
        IntentResultOutbox.Enqueue(peerId, new PredictionKey(scope, PacketType.DesignatorInvoke, input.Sequence), packetBytes, Environment.TickCount64);
    }

    private static long ComputeHostAuthorityVersion() =>
        Math.Max(1L, ShortDisconnectReplayService.Shared.CurrentHostStateSeq);

    private static void SendResult(int peerId, long epoch, int mapId, PacketType packet, long sequence,
        IntentDecision decision, byte[] mask, int number, string field)
    {
        if (peerId <= 0 || sequence <= 0 || !RimCoopSession.IsHost || epoch != RimCoopSession.HostEpoch ||
            !MirrorWorldBootstrap.TryGetPredictionScope(peerId, epoch, mapId, out var scope)) return;
        long authorityVersion = decision is IntentDecision.Accepted or IntentDecision.PartiallyAccepted
            ? ComputeHostAuthorityVersion()
            : Math.Max(0L, ShortDisconnectReplayService.Shared.CurrentHostStateSeq);
        string safeField = PackageContentStamp.TruncateUtf8(string.IsNullOrWhiteSpace(field) ? "intent" : field, 64);
        var result = new IntentResultEnvelope(scope, packet, sequence, decision, authorityVersion, mask, number, safeField);
        byte[] packetBytes = IntentResultProtocol.Encode(result);
        IntentResultOutbox.Enqueue(peerId, new PredictionKey(scope, packet, sequence), packetBytes, Environment.TickCount64);
    }

    internal static void FlushHostIntentResults()
    {
        if (!RimCoopSession.IsHost) return;
        long nowMs = Environment.TickCount64;
        HostIntents.Sweep(nowMs);
        foreach (int peerId in MirrorWorldBootstrap.GetPredictionReadyPeerIds())
        {
            IntentResultOutbox.Drain(peerId,
                key => MirrorWorldBootstrap.TryGetPredictionScope(peerId, key.Scope.HostEpoch, key.Scope.MapId, out var scope) && scope == key.Scope,
                (peer, data) => RimCoopSession.TrySendToPeer(peer, PacketType.IntentResult, data, dropIfFull: false),
                (key, data) => HostIntents.Record(peerId, key, data, nowMs), nowMs);
        }
    }

    internal static void ApplyIntentResultEnvelopeOnClient(IntentResultEnvelope result, long expectedHostEpoch, long observedClientStateSeq, long nowMs)
    {
        if (result.Scope.HostEpoch != expectedHostEpoch ||
            result.Scope.SnapshotId != _confirmedSnapshotId ||
            result.Scope.MapGeneration != _confirmedSnapshotTick)
            return;
        var key = new PredictionKey(result.Scope, result.OriginalPacket, result.OriginalSequence);
        if (observedClientStateSeq > 0)
            PredictionLedger.Shared.RecordScopeAuthority(result.Scope, observedClientStateSeq);
        PredictionLedger.Shared.Resolve(key, result.Decision, result.AuthorityVersion, nowMs, result.AcceptedCellMask);
    }

    private static void OnClientPacket(WelcomePayload welcome, IncomingPacket packet)
    {
        if (packet.Type == PacketType.IntentResult && IntentResultProtocol.TryDecode(packet.Payload, out var result))
        {
            ApplyIntentResultEnvelopeOnClient(
                result,
                welcome.HostEpoch,
                ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq,
                Environment.TickCount64);
            return;
        }
        if (packet.Type != PacketType.CommandReceipt || !CommandWireCodec.TryDecodeReceipt(packet.Payload, out var receipt) ||
            !MoveScopes.TryGetValue(receipt.Sequence, out var scope) || receipt.SessionEpoch != welcome.HostEpoch) return;
        var moveKey = new PredictionKey(scope, PacketType.ClientCommand, receipt.Sequence);
        bool applied = receipt.Disposition is ReceiptDisposition.Recorded or ReceiptDisposition.Replayed &&
                       receipt.Effect.Status == OrderStatus.Applied;
        bool noChange = receipt.Disposition is ReceiptDisposition.Recorded or ReceiptDisposition.Replayed &&
                        receipt.Effect.Status == OrderStatus.NoChange;
        var moveDecision = receipt.Disposition == ReceiptDisposition.Expired
            ? IntentDecision.Unknown
            : (applied || noChange) ? IntentDecision.Accepted : IntentDecision.Rejected;
        long observedSeq = ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq;
        long requiredSeq = noChange ? observedSeq : Math.Max(1L, observedSeq + 1L);
        PredictionLedger.Shared.Resolve(moveKey, moveDecision, requiredSeq, Environment.TickCount64);
        if (noChange)
            PredictionLedger.Shared.RecordAuthority(moveKey, requiredSeq);
        MoveScopes.Remove(receipt.Sequence);
    }

    public static void Pump()
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror) return;
        long now = Environment.TickCount64;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || CoopPresenceManager.IsLocalSpectator || Find.CurrentMap is null)
        {
            PredictionLedger.Shared.ClearAll();
            MoveScopes.Clear();
            QueuedMoveCounters.Clear();
            _displayedPreviewMapId = -1;
            return;
        }
        PredictionLedger.Shared.Sweep(now);
        if (Find.CurrentMap is { } map)
        {
            long observedSeq = ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq;
            if (observedSeq > 0)
                NotifyAuthoritativeStateApplied(map.uniqueID, observedSeq);

            if (_displayedPreviewMapId != map.uniqueID)
            {
                if (_displayedPreviewMapId >= 0)
                {
                    PredictionLedger.Shared.ResetScope(mapId: _displayedPreviewMapId);
                    foreach (var previous in MoveScopes.Where(entry => entry.Value.MapId == _displayedPreviewMapId).ToArray())
                        MoveScopes.Remove(previous.Key);
                    foreach (var qk in QueuedMoveCounters.Keys.Where(k => k.MapId == _displayedPreviewMapId).ToArray())
                        QueuedMoveCounters.Remove(qk);
                }
                _displayedPreviewMapId = map.uniqueID;
            }
            if (RimCoopMod.Settings?.EnableActionPrediction ?? true)
            {
                var predictions = PredictionLedger.Shared.ForMap(_confirmedSnapshotEpoch, _confirmedSnapshotId,
                    map.uniqueID, _confirmedSnapshotTick, now);
                PredictionOverlay.DrawActiveOnGUI(predictions);
            }
            if (RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true)
            {
                FeatureFaultOverlay.DrawActiveOnGUI(FeatureFaultRegistry.Shared);
            }
        }
    }

    internal static void SuspendClientForResume()
    {
        PredictionLedger.Shared.ClearAll();
        MoveScopes.Clear();
        QueuedMoveCounters.Clear();
        _displayedPreviewMapId = -1;
    }

    internal static void ResetClient()
    {
        PredictionLedger.Shared.ClearAll();
        MoveScopes.Clear();
        QueuedMoveCounters.Clear();
        FeatureFaultRegistry.Shared.Reset();
        _confirmedSnapshotEpoch = 0;
        _confirmedSnapshotId = Guid.Empty;
        _confirmedSnapshotTick = 0;
        _displayedPreviewMapId = -1;
        FeatureFaultOverlay.Clear();
    }

    internal static void ResetHost()
    {
        PredictionLedger.Shared.ClearAll();
        MoveScopes.Clear();
        QueuedMoveCounters.Clear();
        FeatureFaultRegistry.Shared.Reset();
        HostIntents.ResetAll();
        IntentResultOutbox.ResetAll();
        _displayedPreviewMapId = -1;
        FeatureFaultOverlay.Clear();
    }
}
