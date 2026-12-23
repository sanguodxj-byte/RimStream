using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using Verse;

internal static class Round4RecoveryAndDigestChecks
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static ThingDef? _probeDef;
    private static ThingDef? _altDef;

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Round4 recovery/digest check failed: " + reason);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public sealed class R4ProbeCompProps : CompProperties
    {
        public R4ProbeCompProps() => compClass = typeof(R4ProbeComp);
    }

    public sealed class R4ProbeComp : ThingComp
    {
        public int Level;
        public Thing? LinkedTarget;

        public override void PostExposeData()
        {
            Scribe_Values.Look(ref Level, "level", 0);
            Scribe_References.Look(ref LinkedTarget, "linkedTarget");
        }
    }

    private static void EnsureDefs()
    {
        if (_probeDef != null) return;
        _probeDef = GetOrAddDef("R4_RecoveryProbeBuilding", new List<CompProperties> { new R4ProbeCompProps() });
        _altDef = GetOrAddDef("R4_RecoveryAltBuilding", null);
    }

    private static ThingDef GetOrAddDef(string defName, List<CompProperties>? comps)
    {
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        if (existing != null) return existing;
        var def = new ThingDef
        {
            defName = defName,
            label = defName,
            thingClass = typeof(Building),
            category = ThingCategory.Building,
            selectable = true,
            useHitPoints = false,
            comps = comps ?? new List<CompProperties>()
        };
        typeof(ThingDef).GetField("hasThingIDNumber", All)?.SetValue(def, true);
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    private static Map CreateMap(int mapId, int size = 200)
    {
        var map = Bare<Map>();
        map.uniqueID = mapId;
        map.info = new MapInfo { Size = new IntVec3(size, 1, size) };
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.mapPawns = Bare<MapPawns>();
        typeof(MapPawns).GetField("map", All)?.SetValue(map.mapPawns, map);
        typeof(MapPawns).GetField("pawnsSpawned", All)?.SetValue(map.mapPawns, new List<Pawn>());
        return map;
    }

    private static Game CreateSingleMapGame(Map map)
    {
        var game = Bare<Game>();
        game.uniqueIDsManager = new UniqueIDsManager();
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        game.currentMapIndex = 0;
        typeof(Map).GetField("mapIndexOrState", All)?.SetValue(map, (sbyte)0);
        return game;
    }

    private static ThingWithComps SpawnBuilding(Map map, ThingDef def, int thingId, IntVec3 pos, out R4ProbeComp? comp)
    {
        if (Current.Game?.uniqueIDsManager == null)
        {
            var g = Bare<Game>();
            g.uniqueIDsManager = new UniqueIDsManager();
            Current.Game = g;
        }
        var b = (ThingWithComps)ThingMaker.MakeThing(def);
        b.thingIDNumber = thingId;
        b.HitPoints = 100;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(b, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(b, pos);
        b.InitializeComps();
        comp = b.GetComp<R4ProbeComp>();
        map.listerThings.Add(b);
        return b;
    }

    internal static void Run(Action<string, Action> run)
    {
        EnsureDefs();
        run("R401_SnapshotFallbackAndPromotion_StrictlyEnforceHostApproval", VerifyR401ApprovalGates);
        run("R402_MidVerifyOrdinaryFrames_ContiguousOrder_ApplyFailureHalt_AndMultiPeerHashIsolation", VerifyR402ContiguousCatchupAndApplyGuard);
        run("R403_TypedDigestEvaluation_RejectsInvalidEpochRevisionMapScopeRound_AllowsValidEmptyMap", VerifyR403TypedReportValidation);
        run("R406_PagedFullMapDigest_8191_8192_8193_LargeMultiPage_OutOfOrder_Duplicate_AndTimeout", VerifyR406PagedFullMapDigest);
        run("ArchRevNew02_PostPass2PureNonStructuralDrift_PromotesWithTargetedRefresh_WhileStructuralFailsClosed", VerifyArchRevNew02SoftDriftVsStructural);
        run("T607a_DiagnosticsDistinguishHistoryEvictionGapBackpressureRejectionDisconnectTimeoutAndVerifyFail", VerifyT607aDiagnosticsSeparation);
        run("T607b_BudgetedCursorReplay_QueueFullRetention_LiveTail_Timeout_Disconnect_AndRoundRobinFairness", VerifyT607bBudgetedPumpAndFairness);
        run("T607c_SafeCoalescing_MergesContiguousSelfContainedRefreshes_RespectsOrderBoundaries_AndRefusesGapJump", VerifyT607cSafeCoalescingAndOrderBoundaries);
        run("T6QA04_RepairCallbackAppendingJournalWithoutDirectSend_DrainsContiguousRepairFramesBeforeReverify", VerifyT6QA04RepairJournalDrainBeforeReverify);
        run("T6QA04_ThingListMatchesInnerListXml_DetectsStackCountChange", VerifyT6QA04ThingListStackCountMatch);
    }

    private static void VerifyR401ApprovalGates()
    {
        var prevGame = Current.Game;
        var prevAutoApprove = RimCoop.UI.RimCoopMod.Settings != null ? RimCoop.UI.RimCoopMod.Settings.AutoApproveJoin : (bool?)null;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 4010;
            long epoch = 9101;
            long rev = 1;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);

            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev, mapId);
            var unapprovedPeer = new AuthenticatedPeer(7, Guid.NewGuid(), "UnapprovedGuest", 1_000, Guid.NewGuid());

            // 1. Unapproved ResumeRequestFullSnapshot must NOT trigger fallbackToFullSnapshot or queue snapshot.
            bool snapshotFallbackCalled = false;
            bool promoted = false;
            var sent = new List<(PacketType Type, byte[] Bytes)>();
            ShortDisconnectReplayService.Shared.RegisterAwaitingResumeOfferPeer(unapprovedPeer.PeerId, 1_000);

            byte[] reqFull = ShortDisconnectReplayService.EncodeRequestFullSnapshot(epoch);
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                unapprovedPeer,
                reqFull,
                1_010,
                isPeerApproved: false,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 0,
                (_, pt, b) => { sent.Add((pt, b)); return true; },
                _ => promoted = true,
                (_, _) => snapshotFallbackCalled = true);

            Check(!snapshotFallbackCalled && !promoted,
                "Unapproved ResumeRequestFullSnapshot must never trigger full-snapshot fallback or promotion");
            Check(sent.Count == 1 && sent[0].Bytes[0] == (byte)ReplayResumeWireKind.ResumeRejectedFallback,
                "Unapproved peer must receive explicit ResumeRejectedFallback(NotApproved) without world disclosure");

            // 2. Unapproved ResumeOffer (even with valid baseline) must be blocked before snapshot queue or approval memory.
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 1_000);
            var manifest = OfflineSession.Mods;
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 7, "1.7.5041", 1_020, unapprovedPeer.ResumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 1_050, out byte[] offerBytes), "build client offer");

            sent.Clear();
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                unapprovedPeer,
                offerBytes,
                1_050,
                isPeerApproved: false,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 0,
                (_, pt, b) => { sent.Add((pt, b)); return true; },
                _ => promoted = true,
                (_, _) => snapshotFallbackCalled = true);

            Check(!snapshotFallbackCalled && !promoted && ShortDisconnectReplayService.Shared.LastFallbackReason == ReplayFallbackReason.NotApproved,
                "Unapproved ResumeOffer must reject with NotApproved and 0 snapshot disclosures");

            // 3. Approved peer failing resume (e.g. world revision mismatch after save change) CAN enter approved full-snapshot fallback.
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 1_100);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 1_150, out byte[] staleRevOffer), "build stale-rev offer");

            // Advance world revision (simulating new save load)
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev + 1, mapId);
            ReplayFallbackReason observedFallback = ReplayFallbackReason.None;
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                unapprovedPeer,
                staleRevOffer,
                1_150,
                isPeerApproved: true,
                hasActivePeerTradeOnHost: false,
                hostActiveMapCount: 1,
                hostSingleMap: hostMap,
                currentPermissionsByte: 7,
                (_, _, _) => true,
                _ => promoted = true,
                (_, r) => { snapshotFallbackCalled = true; observedFallback = r; });

            Check(snapshotFallbackCalled && !promoted && observedFallback == ReplayFallbackReason.WorldRevisionMismatch,
                "Approved peer with mismatched world revision must safely fall back to full snapshot");
        }
        finally
        {
            if (prevAutoApprove.HasValue && RimCoop.UI.RimCoopMod.Settings != null)
                RimCoop.UI.RimCoopMod.Settings.AutoApproveJoin = prevAutoApprove.Value;
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyR402ContiguousCatchupAndApplyGuard()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 4020;
            long epoch = 9202;
            long rev = 1;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            Current.Game = CreateSingleMapGame(hostMap);
            var hObj = SpawnBuilding(hostMap, _probeDef!, 7101, new IntVec3(12, 0, 12), out var hComp);
            _ = SpawnBuilding(hostMap, _probeDef!, 7102, new IntVec3(14, 0, 12), out _);
            hComp!.Level = 10;

            Current.Game = CreateSingleMapGame(clientMap);
            var cObj = SpawnBuilding(clientMap, _probeDef!, 7101, new IntVec3(12, 0, 12), out var cComp);
            _ = SpawnBuilding(clientMap, _probeDef!, 7102, new IntVec3(14, 0, 12), out _);
            cComp!.Level = 5; // triggers pass-1 catchup repair

            // Seed frames 1..3 on Host; Client disconnected at seq=2.
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev, mapId);
            byte[] nop1 = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 88001, 0));
            byte[] nop2 = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 88002, 0));
            byte[] nop3 = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 88003, 0));
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, nop1, 100);
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, nop2, 110);
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, nop3, 120);

            var resumeKey = Guid.NewGuid();
            var manifest = OfflineSession.Mods;
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 2);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 130);
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 3, "1.7.5041", 150, resumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 160, out byte[] offer), "build R402 offer");

            var peer = new AuthenticatedPeer(3, Guid.NewGuid(), "CatchupPeer", 150, resumeKey);
            var wireToClient = new Queue<byte[]>();
            bool promoted = false;
            ReplayFallbackReason fallback = ReplayFallbackReason.None;

            Current.Game = CreateSingleMapGame(hostMap);
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, offer, 160, true, false, 1, hostMap, 7,
                (_, pt, b) => { if (pt == PacketType.ReplayResumeSync) wireToClient.Enqueue(b); return true; },
                _ => promoted = true,
                (_, r) => fallback = r), "accept offer");

            var appliedDespawnIds = new List<int>();
            bool ApplyFrame(IncomingPacket inner)
            {
                if (inner.Type == PacketType.ThingDespawn && SyncWireCodec.TryDecodeThingDespawn(inner.Payload, out var dm))
                {
                    appliedDespawnIds.Add(dm.ThingId);
                    var t = EntityLookup.FindThingOnMap(clientMap, dm.ThingId);
                    if (t != null) clientMap.listerThings.Remove(t);
                    return true;
                }
                if (inner.Type == PacketType.ThingRefreshScribe && SyncWireCodec.TryDecodeThingScribe(inner.Payload, out var sm) && sm != null)
                {
                    var t = EntityLookup.FindThingOnMap(clientMap, sm.ThingId);
                    return t != null && ThingScribeSerializer.TryRefreshThingInPlace(t, sm.XmlPayload, clientMap);
                }
                return false;
            }

            byte[]? pass1Report = null;
            Current.Game = CreateSingleMapGame(clientMap);
            while (wireToClient.Count > 0)
            {
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, wireToClient.Dequeue(),
                    (Func<IncomingPacket, bool>)ApplyFrame,
                    (pt, b) => { if (pt == PacketType.ReplayResumeSync) pass1Report = b; return true; },
                    static () => { },
                    static _ => { });
            }
            Check(pass1Report != null && ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 3,
                "Client must reach seq=3 and emit pass-1 report");

            // PROBE REPRO (probe.log L352): Append ordinary state frame seq=4 WHILE awaiting pass-1 verify report!
            Current.Game = CreateSingleMapGame(hostMap);
            var h7102 = EntityLookup.FindThingOnMap(hostMap, 7102)!;
            hostMap.listerThings.Remove(h7102);
            byte[] midVerifyDespawn4 = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 7102, 0));
            long seq4 = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, midVerifyDespawn4, 170);
            Check(seq4 == 4, "intermediate ordinary frame must be seq=4");

            // Host evaluates pass-1 report -> must deliver seq=4 BEFORE seq=5 catchup repair!
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, pass1Report!, 180, true, false, 1, hostMap, 7,
                (_, pt, b) => { if (pt == PacketType.ReplayResumeSync) wireToClient.Enqueue(b); return true; },
                _ => promoted = true,
                (_, r) => fallback = r,
                (map, diffs) =>
                {
                    Check(ThingScribeSerializer.TrySerializeThing(hObj, out string xml), "serialize 7101");
                    byte[] raw = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, map.uniqueID, 7101, 12, 12, 0, xml));
                    long seq5 = ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, map.uniqueID, raw, 180);
                    Check(seq5 == 5, "repair frame must be seq=5 after seq=4");
                    byte[] frameWire = ShortDisconnectReplayService.EncodeReplayFrameForPeer(
                        new ReplayJournalFrame(seq5, 180, map.uniqueID, PacketType.ThingRefreshScribe, raw));
                    wireToClient.Enqueue(frameWire);
                    return (true, frameWire.Length);
                }), "pass-1 repair handled");

            Check(!promoted && fallback == ReplayFallbackReason.None, "must wait for pass-2 after delivering seq=4 and seq=5");

            byte[]? pass2Report = null;
            bool clientReady = false;
            Current.Game = CreateSingleMapGame(clientMap);
            while (wireToClient.Count > 0)
            {
                byte[] pkt = wireToClient.Dequeue();
                // Feed duplicate of ResumeFrame to verify idempotency (applied exactly once)
                if (pkt[0] == (byte)ReplayResumeWireKind.ResumeFrame)
                {
                    Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                        epoch, pkt, (Func<IncomingPacket, bool>)ApplyFrame,
                        (pt, b) => { if (pt == PacketType.ReplayResumeSync) pass2Report = b; return true; },
                        () => clientReady = true, static _ => { }), "first delivery of ResumeFrame");
                    Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                        epoch, pkt, (Func<IncomingPacket, bool>)ApplyFrame,
                        static (_, _) => true, static () => { }, static _ => { }), "duplicate delivery ignored");
                }
                else
                {
                    ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                        epoch, pkt, (Func<IncomingPacket, bool>)ApplyFrame,
                        (pt, b) => { if (pt == PacketType.ReplayResumeSync) pass2Report = b; return true; },
                        () => clientReady = true, static _ => { });
                }
            }

            Check(appliedDespawnIds.Count(id => id == 7102) == 1 && EntityLookup.FindThingOnMap(clientMap, 7102) == null,
                "Intermediate frame seq=4 must be delivered and applied exactly once");
            Check(cObj.GetComp<R4ProbeComp>()?.Level == 10 && ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 5,
                "Client must converge both intermediate seq=4 and repair seq=5 contiguously");

            Current.Game = CreateSingleMapGame(hostMap);
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, pass2Report!, 200, true, false, 1, hostMap, 7,
                (_, pt, b) => { if (pt == PacketType.ReplayResumeSync) wireToClient.Enqueue(b); return true; },
                _ => promoted = true,
                (_, r) => fallback = r), "pass-2 promote");

            Current.Game = CreateSingleMapGame(clientMap);
            while (wireToClient.Count > 0)
            {
                ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, wireToClient.Dequeue(), (Func<IncomingPacket, bool>)ApplyFrame,
                    static (_, _) => true, () => clientReady = true, static _ => { });
            }
            Check(promoted && clientReady && fallback == ReplayFallbackReason.None,
                "Pass-2 must promote after contiguous seq=4 + seq=5 verification");

            // Negative case: Client apply failure MUST NOT advance ClientLastContiguousStateSeq!
            byte[] failingFrame = ShortDisconnectReplayService.EncodeReplayFrameForPeer(
                new ReplayJournalFrame(6, 210, mapId, PacketType.ThingRefreshScribe, [ 1, 2, 3 ]));
            bool failedResult = ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                epoch, failingFrame,
                (Func<IncomingPacket, bool>)(_ => false),
                static (_, _) => true,
                static () => { },
                static _ => { });
            Check(!failedResult &&
                  ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 5 &&
                  ShortDisconnectReplayService.Shared.ClientCatchupHasGap,
                "Failed inner frame apply must halt contiguous sequence at 5 and flag gap");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyR403TypedReportValidation()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();

            int mapId = 4030;
            long epoch = 9303;
            long rev = 0;
            var hostMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);

            // 1. Valid empty map (0 eligible entities) MUST evaluate as ValidMatch, not Invalid.
            var validEmpty = new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 10, false, Array.Empty<EntityIntegrityDigest>());
            var emptyEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, validEmpty, epoch, rev, peerId: 1,
                expectedSectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
                expectedAppliedStateSeq: 10);
            Check(emptyEval.Status == DigestReportEvaluationStatus.ValidMatch && emptyEval.Diffs.Count == 0,
                "Legitimate empty map with matching metadata must return ValidMatch");

            // 2. PROBE REPRO (probe.log L351): Host worldRevision=0 vs report worldRevision=1 MUST NOT evaluate as ValidMatch!
            var wrongRev = validEmpty with { WorldRevision = 1 };
            var revEval = SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, wrongRev, epoch, rev, peerId: 1,
                expectedSectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
                expectedAppliedStateSeq: 10);
            Check(revEval.Status != DigestReportEvaluationStatus.ValidMatch,
                "Mismatched worldRevision must never be treated as zero-diff ValidMatch");

            // 3. Mismatched epoch, mapId, partial sector scope, and stale seq must all be rejected.
            Check(SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, validEmpty with { HostEpoch = epoch + 1 }, epoch, rev, 1,
                SectorIntegrityReconciler.AllSectorsIndex, 10).Status != DigestReportEvaluationStatus.ValidMatch,
                "Mismatched HostEpoch must be rejected");
            Check(SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, validEmpty with { MapId = mapId + 1 }, epoch, rev, 1,
                SectorIntegrityReconciler.AllSectorsIndex, 10).Status != DigestReportEvaluationStatus.ValidMatch,
                "Mismatched MapId must be rejected");
            Check(SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, validEmpty with { SectorIndex = 0 }, epoch, rev, 1,
                SectorIntegrityReconciler.AllSectorsIndex, 10).Status != DigestReportEvaluationStatus.ValidMatch,
                "Single-sector report when full-map AllSectorsIndex is required must be rejected");
            Check(SectorIntegrityReconciler.Shared.EvaluateReportDetailed(
                hostMap, validEmpty with { AppliedStateSeq = 9 }, epoch, rev, 1,
                SectorIntegrityReconciler.AllSectorsIndex, 10).Status != DigestReportEvaluationStatus.ValidMatch,
                "Report with AppliedStateSeq behind expected target must be rejected");

            // 4. End-to-end replay guard: spoofed early IsReverify=true before repair & duplicate post-promote report cannot promote twice.
            var serverId = Guid.NewGuid();
            var resumeKey = Guid.NewGuid();
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev, mapId);
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 100);
            var manifest = OfflineSession.Mods;
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 4, "1.7.5041", 110, resumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 120, out byte[] offer), "build R403 offer");

            var peer = new AuthenticatedPeer(4, Guid.NewGuid(), "R403Peer", 110, resumeKey);
            int promoteCount = 0;
            ReplayFallbackReason fallback = ReplayFallbackReason.None;
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, offer, 120, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoteCount++, (_, r) => fallback = r), "offer accepted");

            // Spoofed IsReverify=true when RepairAttempted==false must be ignored without promoting.
            byte[] spoofedPass2Body = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 0, IsReverify: true, Array.Empty<EntityIntegrityDigest>()));
            byte[] spoofedPass2Wire = new byte[1 + spoofedPass2Body.Length];
            spoofedPass2Wire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReport;
            Buffer.BlockCopy(spoofedPass2Body, 0, spoofedPass2Wire, 1, spoofedPass2Body.Length);

            bool spoofResult = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, spoofedPass2Wire, 125, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoteCount++, (_, r) => fallback = r);
            Check(!spoofResult && promoteCount == 0 && fallback == ReplayFallbackReason.None,
                "Unexpected IsReverify=true report during pass-1 must be ignored without promoting");

            // Valid pass-1 report promotes once; duplicate report does NOT promote a second time.
            byte[] validBody = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 0, IsReverify: false, Array.Empty<EntityIntegrityDigest>()));
            byte[] validWire = new byte[1 + validBody.Length];
            validWire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReport;
            Buffer.BlockCopy(validBody, 0, validWire, 1, validBody.Length);

            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, validWire, 130, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoteCount++, (_, r) => fallback = r), "valid empty map promotes");
            bool dupResult = ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, validWire, 131, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoteCount++, (_, r) => fallback = r);
            Check(!dupResult && promoteCount == 1, "duplicate verify report must not promote twice");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyR406PagedFullMapDigest()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();

            // 1. Cover 8,191, 8,192, 8,193 (probe.log L391-392) and 12,500 entities with long Def names, out-of-order & duplicate delivery.
            int[] counts = [ 8_191, 8_192, 8_193, 12_500 ];
            foreach (int entityCount in counts)
            {
                var entities = new List<EntityIntegrityDigest>(entityCount);
                for (int i = 0; i < entityCount; i++)
                {
                    entities.Add(new EntityIntegrityDigest(
                        ThingId: 100_000 + i,
                        DefName: "LongWorkshopModPrefix_SyntheticBuildingDefName_" + (i % 64),
                        IsPawn: (i & 15) == 0,
                        HoldingHash: (ulong)i * 31UL,
                        HealthHash: (ulong)i * 17UL,
                        CompValueHash: (ulong)i * 13UL,
                        ReferenceHash: (ulong)i * 7UL));
                }

                var fullReport = new SectorDigestReport(
                    HostEpoch: 9406,
                    WorldRevision: 3,
                    MapId: 4060,
                    SectorIndex: SectorIntegrityReconciler.AllSectorsIndex,
                    AppliedStateSeq: 512,
                    IsReverify: false,
                    Entities: entities);

                var chunks = SectorIntegrityReconciler.PartitionDigestReportIntoChunks(fullReport, reportRoundId: 512);
                Check(chunks.Count >= 3, $"count={entityCount} must partition into >=3 bounded pages (actual={chunks.Count})");

                var reassembler = new SectorIntegrityReconciler.DigestReportReassembler();
                // Feed out-of-order (reverse) + duplicate page 1
                SectorDigestReport? assembled = null;
                for (int p = chunks.Count - 1; p >= 0; p--)
                {
                    byte[] encoded = SectorIntegrityReconciler.EncodeDigestReportChunk(chunks[p]);
                    Check(SectorIntegrityReconciler.TryDecodeDigestReportChunk(encoded, out var decoded) && decoded != null,
                        $"chunk {p}/{chunks.Count} must decode cleanly");

                    var status = reassembler.AddChunk(9, decoded!, encoded.Length, 1_000, out var done, out string reason);
                    if (p > 0)
                    {
                        Check(status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.Pending && done == null,
                            $"incomplete multi-page report must stay Pending (never evaluated early as partial deletions): {reason}");
                    }
                    else
                    {
                        Check(status == SectorIntegrityReconciler.DigestChunkAssemblyStatus.Complete && done != null,
                            $"final page must complete assembly: {reason}");
                        assembled = done;
                    }

                    if (p == 1)
                    {
                        var dupStatus = reassembler.AddChunk(9, decoded!, encoded.Length, 1_001, out _, out _);
                        Check(dupStatus == SectorIntegrityReconciler.DigestChunkAssemblyStatus.DuplicateIgnored,
                            "duplicate page before completion must be ignored idempotently");
                    }
                }

                Check(assembled != null && assembled.Entities.Count == entityCount &&
                      assembled.Entities[0].ThingId == 100_000 &&
                      assembled.Entities[entityCount - 1].ThingId == 100_000 + entityCount - 1,
                    $"reassembled report for {entityCount} entities must preserve exact order and count");
            }

            // 2. Dropped page + timeout must expire cleanly via CollectExpiredDigestChunkPeers without treating missing pages as deletions.
            int mapId = 4061;
            long epoch = 9407;
            var serverId = Guid.NewGuid();
            var resumeKey = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);
            _ = SpawnBuilding(hostMap, _probeDef!, 9901, new IntVec3(5, 0, 5), out _);

            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, 1, mapId);
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 2_000);
            var manifest = OfflineSession.Mods;
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 11, "1.7.5041", 2_010, resumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 2_020, out byte[] offer), "build R406 offer");

            var peer = new AuthenticatedPeer(11, Guid.NewGuid(), "PagedPeer", 2_010, resumeKey);
            bool promoted = false;
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, offer, 2_020, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoted = true, static (_, _) => { }), "offer accepted");

            // Send page 0 of 2 ONLY (page 1 dropped)
            var halfChunk = new SectorDigestReportChunk(epoch, 1, mapId, SectorIntegrityReconciler.AllSectorsIndex, 0, false, 1, PageIndex: 0, PageCount: 2, Array.Empty<EntityIntegrityDigest>());
            byte[] halfBody = SectorIntegrityReconciler.EncodeDigestReportChunk(halfChunk);
            byte[] halfWire = new byte[1 + halfBody.Length];
            halfWire[0] = (byte)ReplayResumeWireKind.ResumeVerifyReportChunk;
            Buffer.BlockCopy(halfBody, 0, halfWire, 1, halfBody.Length);

            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, halfWire, 2_050, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promoted = true, static (_, _) => { }), "page 0 buffered");
            Check(!promoted && ShortDisconnectReplayService.Shared.TryGetCatchingUpPeerState(peer.PeerId, out _),
                "peer with missing digest page must remain pending and not be evaluated");

            var expired = ShortDisconnectReplayService.Shared.CollectExpiredDigestChunkPeers(2_050 + SectorIntegrityReconciler.DigestChunkTimeoutMs + 10);
            Check(expired != null && expired.Contains(peer.PeerId) &&
                  !ShortDisconnectReplayService.Shared.TryGetCatchingUpPeerState(peer.PeerId, out _),
                "CollectExpiredDigestChunkPeers must reclaim timed-out partial reassembly session");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyArchRevNew02SoftDriftVsStructural()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 4080;
            long epoch = 9502;
            long rev = 1;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            Current.Game = CreateSingleMapGame(hostMap);
            var hObj = SpawnBuilding(hostMap, _probeDef!, 8201, new IntVec3(8, 0, 8), out var hComp);
            hComp!.Level = 50;

            Current.Game = CreateSingleMapGame(clientMap);
            var cObj = SpawnBuilding(clientMap, _probeDef!, 8201, new IntVec3(8, 0, 8), out var cComp);
            cComp!.Level = 10;

            // Case A: Residual pure ComponentValueDrift on pass-2 promotes with targeted refresh callback instead of 17 MB reload.
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev, mapId);
            var resumeKeyA = Guid.NewGuid();
            var manifest = OfflineSession.Mods;
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 100);
            var welcomeA = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 15, "1.7.5041", 110, resumeKeyA, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeA, 120, out byte[] offerA), "offer A");

            var peerA = new AuthenticatedPeer(15, Guid.NewGuid(), "SoftDriftPeer", 110, resumeKeyA);
            bool promotedA = false;
            ReplayFallbackReason fallbackA = ReplayFallbackReason.None;
            int refreshScheduledCount = 0;

            Current.Game = CreateSingleMapGame(hostMap);
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerA, offerA, 120, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promotedA = true, (_, r) => fallbackA = r);

            var clientDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            byte[] pass1Body = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 0, IsReverify: false, clientDigests));
            byte[] pass1Wire = [ (byte)ReplayResumeWireKind.ResumeVerifyReport, .. pass1Body ];

            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerA, pass1Wire, 130, true, false, 1, hostMap, 7,
                static (_, _, _) => true,
                _ => promotedA = true,
                (_, r) => fallbackA = r,
                (map, _) =>
                {
                    byte[] nop = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, map.uniqueID, 99991, 0));
                    ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, map.uniqueID, nop, 130);
                    return (true, 32);
                });
            Check(!promotedA && ShortDisconnectReplayService.Shared.CatchupInPlaceRepairsSent == 1, "pass-1 triggers repair");

            // Client still reports pure ComponentValueDrift on pass-2 (simulating continuously ticking modded comp)
            byte[] pass2SoftBody = SectorIntegrityReconciler.EncodeDigestReport(
                new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 1, IsReverify: true, clientDigests));
            byte[] pass2SoftWire = [ (byte)ReplayResumeWireKind.ResumeVerifyReport, .. pass2SoftBody ];

            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerA, pass2SoftWire, 140, true, false, 1, hostMap, 7,
                static (_, _, _) => true,
                _ => promotedA = true,
                (_, r) => fallbackA = r,
                onPostPass2NonStructuralDrift: (_, residual) => refreshScheduledCount += residual.Count);

            Check(promotedA && fallbackA == ReplayFallbackReason.None &&
                  refreshScheduledCount == 1 &&
                  ShortDisconnectReplayService.Shared.PostCatchupSoftDriftAcceptedCount == 1,
                "Pass-2 pure non-structural drift must promote and schedule post-resume targeted refresh");

            // Case B: Structural drift (MissingOnClient) on pass-2 MUST STILL fail closed into PostCatchupIntegrityMismatch!
            var resumeKeyB = Guid.NewGuid();
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 1);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 200);
            var welcomeB = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 16, "1.7.5041", 210, resumeKeyB, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcomeB, 220, out byte[] offerB), "offer B");

            var peerB = new AuthenticatedPeer(16, Guid.NewGuid(), "StructDriftPeer", 210, resumeKeyB);
            bool promotedB = false;
            ReplayFallbackReason fallbackB = ReplayFallbackReason.None;
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerB, offerB, 220, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promotedB = true, (_, r) => fallbackB = r);

            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerB,
                [ (byte)ReplayResumeWireKind.ResumeVerifyReport, .. SectorIntegrityReconciler.EncodeDigestReport(
                    new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 1, IsReverify: false, clientDigests)) ],
                230, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promotedB = true, (_, r) => fallbackB = r,
                (map, _) =>
                {
                    byte[] nop = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, map.uniqueID, 99992, 0));
                    ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, map.uniqueID, nop, 230);
                    return (true, 32);
                });

            // Now remove cObj on Client so pass-2 has MissingOnClient (structural!)
            clientMap.listerThings.Remove(cObj);
            var missingDigests = SectorIntegrityReconciler.Shared.CaptureSectorDigests(clientMap, SectorIntegrityReconciler.AllSectorsIndex);
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerB,
                [ (byte)ReplayResumeWireKind.ResumeVerifyReport, .. SectorIntegrityReconciler.EncodeDigestReport(
                    new SectorDigestReport(epoch, rev, mapId, SectorIntegrityReconciler.AllSectorsIndex, 2, IsReverify: true, missingDigests)) ],
                240, true, false, 1, hostMap, 7,
                static (_, _, _) => true, _ => promotedB = true, (_, r) => fallbackB = r,
                onPostPass2NonStructuralDrift: static (_, _) => { });

            Check(!promotedB && fallbackB == ReplayFallbackReason.PostCatchupIntegrityMismatch,
                "Pass-2 structural MissingOnClient mismatch must strictly fail closed to full snapshot");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyT607aDiagnosticsSeparation()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();

            int mapId = 6071;
            long epoch = 16071;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, 1, mapId);

            // 1. Eviction by age (>30s)
            byte[] small = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 1, 0));
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, small, 1_000);
            ShortDisconnectReplayService.Shared.PruneExpiredFrames(1_000 + ShortDisconnectReplayService.MaxRetentionWindowMs + 1);
            Check(ShortDisconnectReplayService.Shared.HistoryEvictedByAge == 1, "Age eviction must be tracked separately");

            // 2. Eviction by frame count (8192 cap)
            long t = 40_000;
            for (int i = 0; i < ShortDisconnectReplayService.MaxRetainedFrames + 5; i++)
                ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, small, t);
            Check(ShortDisconnectReplayService.Shared.HistoryEvictedByCount == 5, "Count eviction must be tracked separately");

            // 3. Oversize frame reset (> MaxRetainedBytes / 2)
            byte[] huge = new byte[ShortDisconnectReplayService.MaxRetainedBytes / 2 + 16];
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.MapSubstateScribe, mapId, huge, t + 1);
            Check(ShortDisconnectReplayService.Shared.HistoryResetOversizeFrameCount == 1, "Oversize frame reset must be counted separately");

            // 4. Queue-full backpressure vs explicit SendRejected vs HistoryGap
            ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, small, t + 2);
            long seqNow = ShortDisconnectReplayService.Shared.CurrentHostStateSeq;
            var resumeKey = Guid.NewGuid();
            var manifest = OfflineSession.Mods;
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 21, "1.7.5041", t + 10, resumeKey, manifest.FingerprintHex);
            var peer = new AuthenticatedPeer(21, Guid.NewGuid(), "DiagPeer", t + 10, resumeKey);

            // History gap offer (seq=0 after oversize reset)
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, t + 5);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, t + 10, out byte[] gapOffer), "build gap offer");
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, gapOffer, t + 10, true, false, 1, hostMap, 7,
                static (_, _, _) => true, static _ => { }, static (_, _) => { });
            Check(ShortDisconnectReplayService.Shared.HistoryGapCount == 1, "History gap must increment HistoryGapCount");

            // Queue-full backpressure (MUST NOT increment HistoryGapCount or SendRejectedCount)
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, 1, Guid.NewGuid(), mapId, 1, seqNow - 1);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, t + 15);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, t + 20, out byte[] okOffer), "build ok offer");
            int fallbackCount = 0;
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, okOffer, t + 20, true, false, 1, hostMap, 7,
                static (_, _, _) => true,
                static _ => { },
                (_, _) => fallbackCount++,
                queueProbe: static _ => new ReplayQueueSnapshot(HighPriorityDepth: 256, NormalDepth: 12, QueuedBytes: 512_000, IsConnected: true, CanEnqueueReliable: false, Known: true),
                isPeerConnected: static _ => true);

            Check(fallbackCount == 0 &&
                  ShortDisconnectReplayService.Shared.SendQueueBackpressureCount == 1 &&
                  ShortDisconnectReplayService.Shared.LastObservedHighPriorityDepth == 256 &&
                  ShortDisconnectReplayService.Shared.LastObservedNormalDepth == 12 &&
                  ShortDisconnectReplayService.Shared.LastObservedQueuedBytes == 512_000 &&
                  ShortDisconnectReplayService.Shared.LastSendFailureKind == ReplaySendFailureKind.QueueFullBackpressure &&
                  ShortDisconnectReplayService.Shared.HistoryGapCount == 1,
                "Queue full must record backpressure + queue depth/bytes without fallback or inflating HistoryGapCount");

            // Explicit rejection when queueProbe reports connected & capacity available
            ShortDisconnectReplayService.Shared.PumpCatchups(
                t + 25,
                static (_, _, _) => false,
                static _ => { },
                (_, _) => fallbackCount++,
                queueProbe: static _ => new ReplayQueueSnapshot(HighPriorityDepth: 2, NormalDepth: 0, QueuedBytes: 128, IsConnected: true, CanEnqueueReliable: true, Known: true),
                isPeerConnected: static _ => true);
            Check(fallbackCount == 1 &&
                  ShortDisconnectReplayService.Shared.SendRejectedCount == 1 &&
                  ShortDisconnectReplayService.Shared.LastSendFailureKind == ReplaySendFailureKind.SendRejected,
                "Send rejection with available queue must increment SendRejectedCount separately");

            // Invalid verify report increments VerificationFailedCount
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, [ (byte)ReplayResumeWireKind.ResumeVerifyReport, 0xFF ], t + 30, true, false, 1, hostMap, 7,
                static (_, _, _) => true, static _ => { }, static (_, _) => { });
            Check(ShortDisconnectReplayService.Shared.VerificationFailedCount == 1, "Invalid verify report must increment VerificationFailedCount");

            string summary = ShortDisconnectReplayService.Shared.FormatDiagnosticsSummary();
            Check(summary.Contains("sendBackpressure=1") && summary.Contains("sendReject=1") && summary.Contains("verifyFail=1"),
                "Diagnostics summary must expose separated causes");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyT607bBudgetedPumpAndFairness()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();

            int mapId = 6072;
            long epoch = 16072;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);
            Current.Game = CreateSingleMapGame(hostMap);
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, 1, mapId);

            // Seed 6 order-boundary despawn frames (1..6) so none coalesce.
            for (int i = 1; i <= 6; i++)
            {
                byte[] d = SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 50_000 + i, 0));
                ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingDespawn, mapId, d, 100 + i);
            }

            var manifest = OfflineSession.Mods;
            var peerA = new AuthenticatedPeer(31, Guid.NewGuid(), "PeerA", 200, Guid.NewGuid());
            var peerB = new AuthenticatedPeer(32, Guid.NewGuid(), "PeerB", 200, Guid.NewGuid());

            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 150);
            var wA = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 31, "1.7.5041", 200, peerA.ResumeKey, manifest.FingerprintHex);
            var wB = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 32, "1.7.5041", 200, peerB.ResumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(wA, 200, out byte[] offerA), "offerA");
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(wB, 200, out byte[] offerB), "offerB");

            var sentA = new List<byte[]>();
            var sentB = new List<byte[]>();
            bool queueFullA = false;
            bool connectedB = true;
            int fallbackA = 0;
            int fallbackB = 0;

            bool Send(int pid, PacketType _, byte[] b)
            {
                if (pid == 31) { if (queueFullA) return false; sentA.Add(b); return true; }
                if (pid == 32) { sentB.Add(b); return true; }
                return false;
            }

            ReplayQueueSnapshot Probe(int pid)
            {
                if (pid == 31)
                    return new ReplayQueueSnapshot(queueFullA ? 256 : 1, 0, queueFullA ? 200_000 : 128, true, !queueFullA, true);
                return new ReplayQueueSnapshot(1, 0, 128, connectedB, true, true);
            }

            // Budget = 2 frames per pump (Begin + frame 1 on initial call)
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerA, offerA, 200, true, false, 1, hostMap, 7, Send, static _ => { }, (_, _) => fallbackA++,
                queueProbe: Probe, isPeerConnected: static _ => true, maxFramesPerPump: 2);
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerB, offerB, 200, true, false, 1, hostMap, 7, Send, static _ => { }, (_, _) => fallbackB++,
                queueProbe: Probe, isPeerConnected: pid => pid == 31 || connectedB, maxFramesPerPump: 2);

            Check(sentA.Count == 2 && sentB.Count == 2 && fallbackA == 0 && fallbackB == 0,
                "Initial budgeted pump must emit exactly 2 packets per peer without fallback");

            // Now PeerA queue fills up; PeerB MUST still advance fairly!
            queueFullA = true;
            int pumped = ShortDisconnectReplayService.Shared.PumpCatchups(
                250, Send, static _ => { }, (_, _) => fallbackA++,
                queueProbe: Probe, isPeerConnected: pid => pid == 31 || connectedB, maxFramesPerPeer: 2);
            Check(pumped == 2 && sentA.Count == 2 && sentB.Count == 4,
                "Backpressured PeerA must retain cursor while PeerB advances fairly");

            // PeerB disconnects mid-catchup -> cleaned up without snapshot fallback
            connectedB = false;
            ShortDisconnectReplayService.Shared.PumpCatchups(
                260, Send, static _ => { }, (_, _) => fallbackB++,
                queueProbe: Probe, isPeerConnected: pid => pid == 31 || connectedB, maxFramesPerPeer: 2);
            Check(fallbackB == 0 &&
                  !ShortDisconnectReplayService.Shared.TryGetCatchingUpPeerState(32, out _) &&
                  ShortDisconnectReplayService.Shared.SendDisconnectedCount == 1,
                "Disconnected peer must be cleaned up cleanly without snapshot fallback");

            // PeerA queue recovers -> drains remaining frames and reaches AwaitingVerifyReport
            queueFullA = false;
            for (int step = 0; step < 5; step++)
            {
                ShortDisconnectReplayService.Shared.PumpCatchups(
                    300 + step * 10, Send, static _ => { }, (_, _) => fallbackA++,
                    queueProbe: Probe, isPeerConnected: static _ => true, maxFramesPerPeer: 2);
            }
            Check(fallbackA == 0 && sentA[^1][0] == (byte)ReplayResumeWireKind.ResumeVerifyRequest,
                "PeerA must resume from preserved cursor and finish with VerifyRequest");

            // Apply all PeerA packets on client -> verify strict 1..6 contiguity
            Current.Game = CreateSingleMapGame(clientMap);
            var appliedSeqs = new List<int>();
            byte[]? reportWire = null;
            for (int i = 0; i < sentA.Count; i++)
            {
                Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                    epoch, sentA[i],
                    (Func<IncomingPacket, bool>)(pkt =>
                    {
                        if (SyncWireCodec.TryDecodeThingDespawn(pkt.Payload, out var dm))
                            appliedSeqs.Add(dm.ThingId);
                        return true;
                    }),
                    (pt, b) => { if (pt == PacketType.ReplayResumeSync) reportWire = b; return true; },
                    static () => { }, static _ => { }),
                    $"client apply packet {i}");
            }
            Check(appliedSeqs.SequenceEqual([ 50_001, 50_002, 50_003, 50_004, 50_005, 50_006 ]) && reportWire != null,
                "Cursor-resumed packets must arrive in strict contiguous order 1..6");

            // Timeout test for a stalled peer
            var peerC = new AuthenticatedPeer(33, Guid.NewGuid(), "PeerC", 400, Guid.NewGuid());
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 390);
            var wC = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 33, "1.7.5041", 400, peerC.ResumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(wC, 400, out byte[] offerC), "offerC");
            int fallbackC = 0;
            ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peerC, offerC, 400, true, false, 1, hostMap, 7,
                static (_, _, _) => true, static _ => { }, (_, _) => fallbackC++,
                queueProbe: static _ => new ReplayQueueSnapshot(256, 0, 100_000, true, false, true),
                isPeerConnected: static _ => true, maxFramesPerPump: 2, maxCatchupDurationMs: 1_000);
            ShortDisconnectReplayService.Shared.PumpCatchups(
                1_500,
                static (_, _, _) => true, static _ => { }, (_, _) => fallbackC++,
                queueProbe: static _ => new ReplayQueueSnapshot(256, 0, 100_000, true, false, true),
                isPeerConnected: static _ => true, maxFramesPerPeer: 2, maxCatchupDurationMs: 1_000);
            Check(fallbackC == 1 && ShortDisconnectReplayService.Shared.SendTimeoutCount == 1 &&
                  ShortDisconnectReplayService.Shared.LastSendFailureKind == ReplaySendFailureKind.SendBudgetTimeout,
                "Stalled peer past maxCatchupDurationMs must time out cleanly with SendBudgetTimeout");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyT607cSafeCoalescingAndOrderBoundaries()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            int mapId = 6073;
            long epoch = 16073;

            byte[] MakeRefresh(int thingId, string xml) =>
                SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, mapId, thingId, 10, 10, 0, xml));

            const string SafeXmlV1 = "<thing><def>R4_RecoveryProbeBuilding</def><id>R4_RecoveryProbeBuilding100</id><level>1</level></thing>";
            const string SafeXmlV2 = "<thing><def>R4_RecoveryProbeBuilding</def><id>R4_RecoveryProbeBuilding100</id><level>2</level></thing>";
            const string SafeXmlV3 = "<thing><def>R4_RecoveryProbeBuilding</def><id>R4_RecoveryProbeBuilding100</id><level>3</level></thing>";
            const string CrossRefXml = "<thing><def>R4_RecoveryProbeBuilding</def><id>R4_RecoveryProbeBuilding100</id><linkedTarget>Thing_R4_RecoveryProbeBuilding200</linkedTarget></thing>";
            const string ContainerXml = "<thing><def>R4_RecoveryProbeBuilding</def><id>R4_RecoveryProbeBuilding100</id><parentHolder>Map_0</parentHolder></thing>";

            var frames = new List<ReplayJournalFrame>
            {
                // 1..3: contiguous self-contained refreshes for Thing 100 -> coalesced into [1..3]
                new(1, 100, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, SafeXmlV1)),
                new(2, 101, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, SafeXmlV2)),
                new(3, 102, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, SafeXmlV3)),
                // 4: order boundary (ThingDespawn)
                new(4, 103, mapId, PacketType.ThingDespawn, SyncWireCodec.EncodeThingDespawn(new ThingDespawnMessage(epoch, mapId, 200, 0))),
                // 5..6: cross-object reference & container transfer XML -> MUST NOT coalesce
                new(5, 104, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, CrossRefXml)),
                new(6, 105, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, ContainerXml)),
                // 7: order boundary (WorldEventSync)
                new(7, 106, mapId, PacketType.WorldEventSync, [ 1, 2, 3 ]),
                // 8..9: different ThingIds -> MUST NOT coalesce
                new(8, 107, mapId, PacketType.ThingRefreshScribe, MakeRefresh(100, SafeXmlV1)),
                new(9, 108, mapId, PacketType.ThingRefreshScribe, MakeRefresh(101, SafeXmlV1))
            };

            var plan = ShortDisconnectReplayService.BuildCoalescedReplayPlan(frames, allowCoalescing: true);
            Check(plan.Count == 7, $"Expected 7 plan items (only [1..3] merged), got {plan.Count}");
            Check(plan[0].IsCoalesced && plan[0].CoveredFromSeq == 1 && plan[0].CoveredThroughSeq == 3 && plan[0].SupersededCount == 2,
                "Frames 1..3 must merge into contiguous covered range [1..3]");
            Check(!plan[1].IsCoalesced && plan[1].CoveredFromSeq == 4, "Despawn boundary must remain intact");
            Check(!plan[2].IsCoalesced && plan[2].CoveredFromSeq == 5, "Cross-ref refresh must remain intact");
            Check(!plan[3].IsCoalesced && plan[3].CoveredFromSeq == 6, "Container refresh must remain intact");
            Check(!plan[4].IsCoalesced && plan[4].CoveredFromSeq == 7, "WorldEventSync boundary must remain intact");
            Check(!plan[5].IsCoalesced && plan[5].CoveredFromSeq == 8, "Different ThingId 100 must remain intact");
            Check(!plan[6].IsCoalesced && plan[6].CoveredFromSeq == 9, "Different ThingId 101 must remain intact");

            // Disabling coalescing preserves all 9 original frames
            var rawPlan = ShortDisconnectReplayService.BuildCoalescedReplayPlan(frames, allowCoalescing: false);
            Check(rawPlan.Count == 9 && rawPlan.All(static p => !p.IsCoalesced), "allowCoalescing=false must preserve all raw frames");

            // Client applies ResumeCoalescedFrame [1..3] and advances contiguously from 0 -> 3
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(Guid.NewGuid(), epoch, 1, Guid.NewGuid(), mapId, 1, 0);
            byte[] coalescedWire = ShortDisconnectReplayService.EncodeCoalescedReplayFrameForPeer(plan[0]);
            string? appliedXml = null;
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                epoch, coalescedWire,
                (Func<IncomingPacket, bool>)(pkt =>
                {
                    if (SyncWireCodec.TryDecodeThingScribe(pkt.Payload, out var sm) && sm != null)
                        appliedXml = sm.XmlPayload;
                    return true;
                }),
                static (_, _) => true, static () => { }, static _ => { }),
                "Client must apply valid ResumeCoalescedFrame [1..3]");
            Check(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 3 &&
                  appliedXml == SafeXmlV3,
                "Client must land on seq=3 with final state v3");

            // Negative case: gap before covered range [5..6] MUST be rejected without advancing seq
            var gapItem = new CoalescedReplayPlanItem(frames[2], CoveredFromSeq: 5, CoveredThroughSeq: 6, IsCoalesced: true, SupersededCount: 1);
            byte[] gapWire = ShortDisconnectReplayService.EncodeCoalescedReplayFrameForPeer(gapItem);
            bool gapOk = ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                epoch, gapWire,
                (Func<IncomingPacket, bool>)(_ => true),
                static (_, _) => true, static () => { }, static _ => { });
            Check(!gapOk &&
                  ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 3 &&
                  ShortDisconnectReplayService.Shared.ClientCatchupHasGap,
                "Client must refuse to skip sequence gap on ResumeCoalescedFrame");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyT6QA04RepairJournalDrainBeforeReverify()
    {
        var prevGame = Current.Game;
        try
        {
            ShortDisconnectReplayService.Shared.ResetAll();
            SectorIntegrityReconciler.Shared.Reset();
            TargetedIntegrityRepairer.Shared.Reset();

            int mapId = 4094;
            long epoch = 9604;
            long rev = 1;
            var serverId = Guid.NewGuid();
            var hostMap = CreateMap(mapId);
            var clientMap = CreateMap(mapId);

            Current.Game = CreateSingleMapGame(hostMap);
            _ = SpawnBuilding(hostMap, _probeDef!, 8401, new IntVec3(12, 0, 12), out var hComp);
            hComp!.Level = 77;

            Current.Game = CreateSingleMapGame(clientMap);
            _ = SpawnBuilding(clientMap, _probeDef!, 8401, new IntVec3(12, 0, 12), out var cComp);
            cComp!.Level = 11;

            Current.Game = CreateSingleMapGame(hostMap);
            ShortDisconnectReplayService.Shared.BindHostWorld(serverId, epoch, rev, mapId);
            var resumeKey = Guid.NewGuid();
            var manifest = OfflineSession.Mods;
            ShortDisconnectReplayService.Shared.RecordClientBaselineFromSnapshot(serverId, epoch, rev, Guid.NewGuid(), mapId, 1, 0);
            ShortDisconnectReplayService.Shared.CaptureClientDisconnectTicket(true, 1, mapId, false, 100);
            var welcome = new WelcomePayload(HandshakeCodec.CurrentProtocolVersion, serverId, epoch, 24, "1.7.5041", 110, resumeKey, manifest.FingerprintHex);
            Check(ShortDisconnectReplayService.Shared.TryBuildClientResumeOffer(welcome, 120, out byte[] offer), "T6QA04 offer");

            var peer = new AuthenticatedPeer(24, Guid.NewGuid(), "二十一字超长中文玩家名断线零重载追帧验收甲", 110, resumeKey);
            var wireToClient = new Queue<byte[]>();
            int allowedSendsRemaining = 100;
            bool promoted = false;
            ReplayFallbackReason fallback = ReplayFallbackReason.None;

            bool HostSend(int pid, PacketType pt, byte[] payload)
            {
                if (pid != peer.PeerId || pt != PacketType.ReplayResumeSync) return false;
                if (allowedSendsRemaining <= 0) return false;
                allowedSendsRemaining--;
                wireToClient.Enqueue(payload);
                return true;
            }

            // 1. Offer accepted -> sends Begin + VerifyRequest(seq=0)
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, offer, 120, true, false, 1, hostMap, 7,
                HostSend, _ => promoted = true, (_, r) => fallback = r), "T6QA04 offer handled");

            byte[]? clientReportWire = null;
            bool clientCompleted = false;
            void DrainClientInbox()
            {
                var savedHostGame = Current.Game;
                Current.Game = CreateSingleMapGame(clientMap);
                try
                {
                    while (wireToClient.Count > 0)
                    {
                        byte[] pkt = wireToClient.Dequeue();
                        Check(ShortDisconnectReplayService.Shared.HandlePacketOnClient(
                            epoch,
                            pkt,
                            (Func<IncomingPacket, bool>)(inner =>
                            {
                                if (inner.Type == PacketType.ThingRefreshScribe)
                                    cComp!.Level = 77;
                                return true;
                            }),
                            (pt, rep) =>
                            {
                                if (pt == PacketType.ReplayResumeSync)
                                    clientReportWire = rep;
                                return true;
                            },
                            () => clientCompleted = true,
                            _ => { }),
                            "T6QA04 client handle replay packet");
                    }
                }
                finally
                {
                    Current.Game = savedHostGame;
                }
            }

            DrainClientInbox();
            Check(clientReportWire != null, "T6QA04 pass-1 verify report emitted");

            // 2. Pass-1 report arrives with drift; repair callback appends 4 frames (seq 1..4) WITHOUT direct send,
            //    and backpressure blocks after 2 frames so SendingRepairFrames must pause and resume cleanly.
            byte[] pass1 = clientReportWire!;
            clientReportWire = null;
            allowedSendsRemaining = 2;

            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, pass1, 130, true, false, 1, hostMap, 7,
                HostSend,
                _ => promoted = true,
                (_, r) => fallback = r,
                (map, _) =>
                {
                    for (int k = 0; k < 4; k++)
                    {
                        byte[] raw = SyncWireCodec.EncodeThingScribe(new ThingScribeMessage(epoch, map.uniqueID, 8401, 12, 12, 0, "<RimCoopThing />"));
                        ShortDisconnectReplayService.Shared.AppendHostStateFrame(PacketType.ThingRefreshScribe, map.uniqueID, raw, 130 + k);
                    }
                    return (true, 0);
                }),
                "T6QA04 pass-1 triggers journal-backed repair plan");

            DrainClientInbox();
            Check(clientReportWire == null && ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 2,
                $"T6QA04 backpressure must pause after seq=2 before reverify request (actualSeq={ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq})");

            // 3. Relieve backpressure and pump remaining repair frames (3..4) + VerifyRequest(seq=4, isRepairReverify=true)
            allowedSendsRemaining = 100;
            ShortDisconnectReplayService.Shared.PumpCatchups(
                140, HostSend, _ => promoted = true, (_, r) => fallback = r);

            DrainClientInbox();
            Check(ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq == 4 && clientReportWire != null,
                $"T6QA04 client must reach seq=4 and emit pass-2 reverify report (actualSeq={ShortDisconnectReplayService.Shared.ClientLastContiguousStateSeq})");

            // 4. Pass-2 report arrives at exact targetSeq=4 -> promotes cleanly with zero fallback
            Check(ShortDisconnectReplayService.Shared.HandlePacketOnHost(
                peer, clientReportWire!, 150, true, false, 1, hostMap, 7,
                HostSend, _ => promoted = true, (_, r) => fallback = r),
                "T6QA04 pass-2 report promotes peer");
            DrainClientInbox();

            Check(promoted && clientCompleted && fallback == ReplayFallbackReason.None &&
                  ShortDisconnectReplayService.Shared.HistoryGapCount == 0 &&
                  ShortDisconnectReplayService.Shared.ResumeFallbackCount == 0,
                $"T6QA04 must promote with zero fallback (promoted={promoted}, clientCompleted={clientCompleted}, fallback={fallback})");
        }
        finally
        {
            Current.Game = prevGame;
            ShortDisconnectReplayService.Shared.ResetAll();
        }
    }

    private static void VerifyT6QA04ThingListStackCountMatch()
    {
        var mealDef = GetOrAddDef("R4_StackableMealProbe", null);
        mealDef.category = ThingCategory.Item;
        mealDef.thingClass = typeof(ThingWithComps);
        mealDef.stackLimit = 10;

        var meal = Bare<ThingWithComps>();
        meal.def = mealDef;
        meal.thingIDNumber = 77401;
        meal.stackCount = 5;

        var docSame = ThingScribeSerializer.LoadXmlSafe("<innerList><li><id>R4_StackableMealProbe77401</id><stackCount>5</stackCount></li></innerList>");
        var docChanged = ThingScribeSerializer.LoadXmlSafe("<innerList><li><id>R4_StackableMealProbe77401</id><stackCount>4</stackCount></li></innerList>");
        var docOmittedOne = ThingScribeSerializer.LoadXmlSafe("<innerList><li><id>R4_StackableMealProbe77401</id></li></innerList>");

        var list = new List<ThingWithComps> { meal };
        Check(ThingScribeSerializer.ThingListMatchesInnerListXml(list, docSame.DocumentElement),
            "Matching stackCount=5 must return true");
        Check(!ThingScribeSerializer.ThingListMatchesInnerListXml(list, docChanged.DocumentElement),
            "Changed stackCount=4 vs live 5 must return false so gear/holding tracker refreshes");
        Check(!ThingScribeSerializer.ThingListMatchesInnerListXml(list, docOmittedOne.DocumentElement),
            "Omitted stackCount (default 1) vs live 5 must return false");

        meal.stackCount = 1;
        Check(ThingScribeSerializer.ThingListMatchesInnerListXml(list, docOmittedOne.DocumentElement),
            "Omitted stackCount (default 1) vs live 1 must return true");
    }
}
