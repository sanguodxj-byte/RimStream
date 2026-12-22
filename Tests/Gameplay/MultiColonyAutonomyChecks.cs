using RimCoop.Gameplay;

internal static class MultiColonyAutonomyChecks
{
    public static void Run(Action<bool, string> expect)
    {
        var sys = new MultiColonyAutonomySystem();

        // 0. Default SharedColonyCoop governance mode preserved
        expect(sys.Mode == ColonyGovernanceMode.SharedColonyCoop,
            "[T2-08] SharedColonyCoop remains the default governance mode");

        // Switch to IndependentMultiColony with two distinct colonies (Colony 1 on Map 10, Colony 2 on Map 20)
        sys.SetGovernanceMode(ColonyGovernanceMode.IndependentMultiColony);
        sys.RegisterColony(1, "player-alpha", homeMapId: 10, initialVirtualTicks: 1_000);
        sys.RegisterColony(2, "player-beta", homeMapId: 20, initialVirtualTicks: 1_000);

        sys.RegisterPawn(pawnId: 101, ownerColonyId: 1, mapId: 10);
        sys.RegisterPawn(pawnId: 201, ownerColonyId: 2, mapId: 20);
        sys.RegisterHoldingStack(stackId: 501, ownerColonyId: 1, defName: "Silver", count: 500, mapId: 10);
        sys.RegisterHoldingStack(stackId: 502, ownerColonyId: 2, defName: "Silver", count: 300, mapId: 20);

        // 1. Asymmetric time speeds: Colony 1 at 3x, Colony 2 at 1x + per-colony raid & quest timers
        expect(sys.TrySetColonySpeed("player-alpha", 1, ColonyTimeScale.Superfast3x) &&
               sys.TrySetColonySpeed("player-beta", 2, ColonyTimeScale.Normal1x) &&
               !sys.TrySetColonySpeed("player-beta", 1, ColonyTimeScale.Paused),
            "[T2-08] Each colony owner sets independent speed; unauthorized cross-colony speed change rejected");

        int raidCol1 = sys.ScheduleColonyWorldEvent(1, ColonyEventKind.ScheduledRaid, "Raid_Pirates", delayVirtualTicks: 120);
        int questCol2 = sys.ScheduleColonyWorldEvent(2, ColonyEventKind.QuestDeadline, "Quest_TradeRequest", delayVirtualTicks: 120);

        // Step 50 base steps: Colony 1 advances +150 (1000 -> 1150, raid fires at 1120!), Colony 2 advances +50 (1000 -> 1050, quest NOT fired yet!)
        sys.StepBaseTicks(50);
        expect(sys.GetColonyVirtualTicks(1) == 1_150 &&
               sys.GetColonyVirtualTicks(2) == 1_050 &&
               sys.Events[raidCol1].Triggered &&
               !sys.Events[questCol2].Triggered,
            "[T2-08] Asymmetric dual-colony clocks advance 3x vs 1x and fire per-colony raid timer accurately");
        expect(sys.LastStepDurationMicroseconds < 500.0,
            $"[T2-08] Per-step multi-colony scheduler overhead stays low ({sys.LastStepDurationMicroseconds:F2} us/step)");

        // 2. One side pauses, then goes offline (hibernation), then returns -> zero time rollback, offline raid frozen
        expect(sys.TrySetColonySpeed("player-beta", 2, ColonyTimeScale.Paused), "[T2-08] Colony 2 pauses independently");
        sys.StepBaseTicks(20);
        expect(sys.GetColonyVirtualTicks(1) == 1_210 && sys.GetColonyVirtualTicks(2) == 1_050,
            "[T2-08] Paused Colony 2 holds virtual clock at 1050 while Colony 1 advances to 1210");

        expect(sys.TrySetColonySpeed("player-beta", 2, ColonyTimeScale.Fast2x) &&
               sys.SetOwnerOnlineState("player-beta", isOnline: false) &&
               sys.IsColonyHibernating(2),
            "[T2-08] Colony 2 enters offline hibernation when owner disconnects");
        sys.StepBaseTicks(100);
        expect(sys.GetColonyVirtualTicks(2) == 1_050 && !sys.Events[questCol2].Triggered,
            "[T2-08] Offline hibernating Colony 2 freezes virtual clock and quest deadline without background decay");
        expect(!sys.TryCommandPawn("player-alpha", 201),
            "[T2-08] Unallied player cannot command offline hibernating colony's pawns");

        // Colony 2 owner returns online -> resumes at Fast2x without time rollback, quest fires once 1120 is reached
        expect(sys.SetOwnerOnlineState("player-beta", isOnline: true) && !sys.IsColonyHibernating(2),
            "[T2-08] Colony 2 exits hibernation cleanly on owner reconnect");
        sys.StepBaseTicks(40); // +80 ticks -> 1130 >= 1120
        expect(sys.GetColonyVirtualTicks(2) == 1_130 && sys.Events[questCol2].Triggered,
            "[T2-08] Reconnected Colony 2 resumes monotonically from 1050 -> 1130 and triggers quest on schedule");

        // 3. Alliance grant & immediate revocation (zero privilege escalation)
        expect(!sys.TryCommandPawn("player-beta", 101),
            "[T2-08] Cross-colony pawn command denied before alliance grant");
        expect(sys.GrantAlliance("player-alpha", 1, 2, AllianceGrantFlags.CommandPawns | AllianceGrantFlags.TransferHoldings) &&
               sys.TryCommandPawn("player-beta", 101),
            "[T2-08] Explicit alliance grant authorizes cross-colony pawn control");
        expect(sys.RevokeAlliance("player-alpha", 1, 2) &&
               !sys.TryCommandPawn("player-beta", 101),
            "[T2-08] Alliance revocation immediately blocks cross-colony pawn control");

        // 4. Atomic cross-map transport: conservation of items & pawns (zero duplication, zero loss)
        int initialSilverTotal = sys.ComputeTotalItemUnitsAcrossAllMapsAndTransit("Silver");
        expect(initialSilverTotal == 800, "[T2-08] Initial total Silver across colonies is 800");

        expect(sys.TryBeginCrossMapTransfer(
                "player-alpha",
                originColonyId: 1,
                destColonyId: 2,
                pawnIds: new[] { 101 },
                requestedStacks: new[] { (501, 200) },
                transitDestVirtualTicks: 30,
                transferOwnershipOnArrival: true,
                out int transferId) && transferId > 0,
            "[T2-08] Cross-map partial stack + envoy pawn transfer begins atomically");

        // While in transit: total Silver MUST still be 800 (300 remaining on Map 10, 200 in transit, 300 on Map 20), and Pawn 101 cannot be commanded on ground
        expect(sys.ComputeTotalItemUnitsAcrossAllMapsAndTransit("Silver") == 800 &&
               sys.Holdings[501].Count == 300 &&
               !sys.TryCommandPawn("player-alpha", 101),
            "[T2-08] In-transit cargo preserves exact 800 Silver conservation and locks in-flight pawn from map commands");

        // Save/Load & Reconnect snapshot round-trip WHILE cargo is mid-transit!
        byte[] savedBytes = sys.ExportSnapshotBytes();
        var reloaded = new MultiColonyAutonomySystem();
        reloaded.ImportSnapshotBytes(savedBytes);

        expect(reloaded.GetColonyVirtualTicks(1) == sys.GetColonyVirtualTicks(1) &&
               reloaded.GetColonyVirtualTicks(2) == sys.GetColonyVirtualTicks(2) &&
               reloaded.ComputeTotalItemUnitsAcrossAllMapsAndTransit("Silver") == 800 &&
               !reloaded.TryCommandPawn("player-beta", 101),
            "[T2-08] Save/load & reconnect snapshot preserves clocks, in-transit cargo, and revoked alliance");

        // Complete arrival on reloaded state -> verify ownership handoff & conservation (800 Silver, 2 pawns)
        expect(reloaded.TryCompleteCrossMapArrival(transferId) &&
               reloaded.ComputeTotalItemUnitsAcrossAllMapsAndTransit("Silver") == 800 &&
               reloaded.TotalTrackedPawnCount == 2 &&
               reloaded.Pawns[101].OwnerColonyId == 2 &&
               reloaded.Pawns[101].MapOrTransferId == 20 &&
               reloaded.TryCommandPawn("player-beta", 101) &&
               !reloaded.TryCommandPawn("player-alpha", 101),
            "[T2-08] Cross-map arrival transfers ownership cleanly to Colony 2 with 0 duplication and 0 loss");

        // 5. Monotonic anti-rollback guard rejects stale snapshot import onto newer runtime state
        reloaded.StepBaseTicks(10);
        bool rejectedRollback = false;
        try
        {
            reloaded.ImportSnapshotBytes(savedBytes);
        }
        catch (InvalidOperationException)
        {
            rejectedRollback = true;
        }
        expect(rejectedRollback, "[T2-08] Snapshot import rejects stale state that would cause time rollback");
    }
}
