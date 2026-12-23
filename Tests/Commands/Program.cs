using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Gameplay;
using RimCoop.Net;
using RimWorld;
using UnityEngine;
using Verse;

int passed = 0;
int failed = 0;

void RunTest(string name, Action test)
{
    try
    {
        test();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception(msg);
}

// 1. Phase-1 CommandWireCodec round-trip
RunTest("Phase1_CommandWireCodec_RoundTrip", () =>
{
    byte[] raw = CommandWireCodec.EncodeCommand(100L, 1L, new ColonyOrder.MovePawn(0, 12, 34, 567, true));
    Assert(CommandWireCodec.TryDecodeCommand(raw, out var dec) && dec.HostEpoch == 100L && dec.Sequence == 1L, "MovePawn decode failed");

    byte[] wRaw = CommandWireCodec.EncodeCommand(100L, 2L, new ColonyOrder.PlaceWall(0, 15, 20, "BlocksGranite"));
    Assert(CommandWireCodec.TryDecodeCommand(wRaw, out var wDec) && wDec.Order is ColonyOrder.PlaceWall pw && pw.StuffDefName == "BlocksGranite", "PlaceWall decode failed");

    byte[] aRaw = CommandWireCodec.EncodeAck(100L, 2L);
    Assert(CommandWireCodec.TryDecodeAck(aRaw, out var aDec) && aDec.HostEpoch == 100L && aDec.ThroughSequence == 2L, "Ack decode failed");
});

// 2. Phase-1 ClientCommandOutbox monotonic sequence + epoch disconnect Unknown
RunTest("Phase1_ClientCommandOutbox_Sequence_And_Disconnect", () =>
{
    var sent = new List<(PacketType, byte[])>();
    var outbox = new ClientCommandOutbox();
    outbox.BindSession(555L, (t, b) => sent.Add((t, b)));

    Assert(outbox.TrySend(new ColonyOrder.MovePawn(0, 1, 2, 10, false), out long seq1) && seq1 == 1L, "First send failed");
    Assert(outbox.TrySend(new ColonyOrder.PlaceWall(0, 3, 4, "Steel"), out long seq2) && seq2 == 2L, "Second send failed");
    Assert(sent.Count == 2 && outbox.InFlightCount == 2, "Expected 2 in-flight commands");

    outbox.Reset();
    Assert(outbox.InFlightCount == 0, "Reset should clear active in-flight window");
});

RunTest("Review_SequenceSurvivesMapSwitchAndRestartsPerConnection", () =>
{
    var router = new HostCommandRouter();
    var outbox = new ClientCommandOutbox();
    var executed = new List<int>();
    for (int peer = 1; peer <= 2; peer++)
    {
        router.OpenWithSession(peer, 777, live => new ColonyOrderSession(777, null, live, order =>
        {
            executed.Add(order.MapId);
            return new OrderEffect(OrderStatus.Applied);
        }, _ => { }));
        outbox.BindSession(777, (type, data) =>
            router.HandlePacket(peer, type, data, (_, reply, bytes) => outbox.HandlePacket(reply, bytes)));
        for (int i = 1; i <= 100; i++)
        {
            Assert(outbox.TrySend(new ColonyOrder.MovePawn(i % 2, 1, 2, 10), out var seq) && seq == i, "send sequence");
            Assert(outbox.ConfirmedThrough == i && outbox.TrackedCommands.Count == 0, "receipt crossed connection boundary");
        }
        outbox.Reset();
        router.ClosePeer(peer);
    }
    Assert(executed.Count == 200 && executed.Count(x => x == 1) == 100, "orders lost across map or reconnect");
    Assert(outbox.RecentCommands.Count <= ClientCommandOutbox.MaxInFlight, "unbounded receipt history");
});

RunTest("Review_FailedEnqueueDoesNotBurnSequenceOrResendUnknown", () =>
{
    var box = new ClientCommandOutbox();
    var order = new ColonyOrder.MovePawn(1, 2, 3, 4);
    bool enabled = false;
    box.BindTransport(777, (_, _) => enabled);
    Assert(!box.TrySend(order, out var failed) && failed == 0 && box.InFlightCount == 0, "phantom send");
    enabled = true;
    Assert(box.TrySend(order, out var first) && first == 1, "sequence gap");
    box.BindTransport(777, (_, _) => true);
    Assert(!box.TryResend(first) && box.RecentCommands.Single().State == OutboxOrderState.OutcomeUnknown, "unknown replay");
});

RunTest("Review_WholeMapDragAndTradeReceiptWire", () =>
{
    var cells = Enumerable.Range(0, 250 * 300).Select(i => new GridCell(i % 250, i / 250)).ToArray();
    var drag = new DesignatorInvokePayload(777, 4, 2, "Home", "", "", 0, -1, cells, IsMultiCell: true);
    var bytes = UniversalIntentProtocol.EncodeDesignator(drag);
    Assert(UniversalIntentProtocol.TryDecodeDesignator(bytes, out var decoded) &&
        decoded.IsMultiCell && decoded.Cells.SequenceEqual(cells), "large drag truncated");
    Assert(!UniversalIntentProtocol.TryDecodeDesignator(bytes.AsSpan(0, bytes.Length - 1), out _), "truncated large drag");
    foreach (var outcome in Enum.GetValues<TradeOutcome>())
    {
        var result = new TradeResultPayload(777, 8, outcome);
        byte[] receipt = ColonyStateProtocol.EncodeTradeResult(result);
        Assert(ColonyStateProtocol.TryDecodeTradeResult(receipt, out var read) && read == result, "trade receipt mismatch");
        receipt[^1] = 255;
        Assert(!ColonyStateProtocol.TryDecodeTradeResult(receipt, out _), "unknown trade result");
    }
});

// 3. Phase-2 FloatMenuInvoke round-trip + UTF-8
RunTest("Phase2_FloatMenuInvoke_Codec_And_Bounds", () =>
{
    var fm = new FloatMenuInvokePayload(777L, 0, 1, 42, 88, new[] { 101, 202 }, "优先搬运 钢铁 x75", 3);
    byte[] raw = UniversalIntentProtocol.EncodeFloatMenu(fm);
    Assert(UniversalIntentProtocol.TryDecodeFloatMenu(raw, out var dec), "DecodeFloatMenu failed");
    Assert(dec.OptionLabel == "优先搬运 钢铁 x75" && dec.SelectedPawnIds.SequenceEqual(new[] { 101, 202 }), "FloatMenu fields mismatch");
    Assert(!UniversalIntentProtocol.TryDecodeFloatMenu(raw.AsSpan(0, 10), out _), "Truncated FloatMenu must fail");
});

// 4. Phase-2 GizmoInvoke (targeted VPE/GCF/Nivarian Command_Action_Gated)
RunTest("Phase2_GizmoInvoke_Targeted_And_Immediate", () =>
{
    var gz = new GizmoInvokePayload(888L, 2, 9, new[] { 5001 }, "Nivarian.Command_Action_Gated", "轨道空袭", -10.5f, true, 120, 64, 9999);
    byte[] raw = UniversalIntentProtocol.EncodeGizmo(gz);
    Assert(UniversalIntentProtocol.TryDecodeGizmo(raw, out var dec), "DecodeGizmo failed");
    Assert(dec.GizmoTypeName == "Nivarian.Command_Action_Gated" && dec.HasTarget && dec.TargetThingId == 9999, "Gizmo fields mismatch");
});

// 5. Phase-2 DesignatorInvoke (multi-cell & thing)
RunTest("Phase2_DesignatorInvoke_MultiCell_And_Thing", () =>
{
    var ds = new DesignatorInvokePayload(999L, 1, 5, "RimWorld.Designator_Build", "Turret_MiniTurret", "Plasteel", 2, -1, new[] { new GridCell(10, 20), new GridCell(11, 20) });
    byte[] raw = UniversalIntentProtocol.EncodeDesignator(ds);
    Assert(UniversalIntentProtocol.TryDecodeDesignator(raw, out var dec) && dec.Cells.Length == 2 && dec.Rotation == 2, "Designator multi-cell mismatch");

    var thingDs = new DesignatorInvokePayload(999L, 1, 6, "RimWorld.Designator_Haul", "", "", 0, 444, Array.Empty<GridCell>());
    byte[] tRaw = UniversalIntentProtocol.EncodeDesignator(thingDs);
    Assert(UniversalIntentProtocol.TryDecodeDesignator(tRaw, out var tDec) && tDec.TargetThingId == 444, "Designator thing mismatch");

    // Item 2 designators: rotated Bed with stuff, stuffless TerrainDef floor, Cancel multi-cell, Deconstruct single-cell & thing
    var bedDs = new DesignatorInvokePayload(999L, 1, 7, "RimWorld.Designator_Build", "Bed", "WoodLog", 1, -1, new[] { new GridCell(30, 40) });
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(bedDs), out var bedDec)
        && bedDec.BuildDefName == "Bed" && bedDec.StuffDefName == "WoodLog" && bedDec.Rotation == 1
        && bedDec.Cells.Length == 1 && bedDec.Cells[0].X == 30 && bedDec.Cells[0].Z == 40,
        "Rotated Bed Designator mismatch");

    var floorDs = new DesignatorInvokePayload(999L, 1, 8, "RimWorld.Designator_Build", "WoodPlankFloor", "", 0, -1, new[] { new GridCell(31, 40) });
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(floorDs), out var floorDec)
        && floorDec.BuildDefName == "WoodPlankFloor" && floorDec.StuffDefName == string.Empty,
        "Stuffless TerrainDef Floor Designator mismatch");

    var cancelDs = new DesignatorInvokePayload(999L, 1, 9, "RimWorld.Designator_Cancel", "", "", 0, -1, new[] { new GridCell(30, 40), new GridCell(31, 40) });
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(cancelDs), out var cancelDec)
        && cancelDec.DesignatorTypeName == "RimWorld.Designator_Cancel" && cancelDec.Cells.Length == 2,
        "Designator_Cancel multi-cell mismatch");

    var deconCellDs = new DesignatorInvokePayload(999L, 1, 10, "RimWorld.Designator_Deconstruct", "", "", 0, -1, new[] { new GridCell(32, 40) });
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(deconCellDs), out var deconCellDec)
        && deconCellDec.DesignatorTypeName == "RimWorld.Designator_Deconstruct" && deconCellDec.TargetThingId == -1 && deconCellDec.Cells.Length == 1,
        "Designator_Deconstruct single-cell mismatch");

    var deconThingDs = new DesignatorInvokePayload(999L, 1, 11, "RimWorld.Designator_Deconstruct", "", "", 0, 555, Array.Empty<GridCell>());
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(deconThingDs), out var deconThingDec)
        && deconThingDec.DesignatorTypeName == "RimWorld.Designator_Deconstruct" && deconThingDec.TargetThingId == 555,
        "Designator_Deconstruct thing mismatch");

    var areaDrag = new DesignatorInvokePayload(999L, 7, 12, "Fixture.InheritedAreaTool", "", "", 0, -1,
        new[] { new GridCell(33, 42) }, SelectedAreaId: 17, IsMultiCell: true, SelectedZoneId: 4, SelectedThingIds: [10, 20]);
    Assert(UniversalIntentProtocol.TryDecodeDesignator(UniversalIntentProtocol.EncodeDesignator(areaDrag), out var areaDec)
        && areaDec.MapId == 7 && areaDec.SelectedAreaId == 17 && areaDec.IsMultiCell && areaDec.Cells.Length == 1
        && areaDec.SelectedZoneId == 4 && areaDec.SelectedThingIds!.SequenceEqual(new[] { 10, 20 }),
        "A drag containing one cell must preserve its native dispatch and selection context");
});

// 6. Phase-2 CustomModSync (40)
RunTest("Phase2_CustomModSync_Codec", () =>
{
    byte[] payload = Encoding.UTF8.GetBytes("{\"psycast\":\"VPE_ChainLightning\"}");
    byte[] raw = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(1234L, 1, "vpe.psycast_tree", payload));
    Assert(UniversalIntentProtocol.TryDecodeCustomModSync(raw, out var dec) && dec.ChannelId == "vpe.psycast_tree" && dec.Data.SequenceEqual(payload), "CustomModSync mismatch");
});

// 7. Phase-2 UniversalIntentRouter dedup, epoch gating, peer isolation, custom mod handlers
RunTest("Phase2_UniversalIntentRouter_Dedup_Epoch_Isolation", () =>
{
    var router = new UniversalIntentRouter();
    router.BindHostEpoch(5000L);

    int fm = 0, gz = 0, ds = 0, cmH = 0, cmC = 0;
    router.FloatMenuExecutor = (_, _) => fm++;
    router.GizmoExecutor = (_, _) => gz++;
    router.DesignatorExecutor = (_, _) => ds++;
    router.RegisterCustomModHostHandler("gcf.cockpit", (_, _) => cmH++);
    router.RegisterCustomModClientHandler("nivarian.dialogue", _ => cmC++);

    byte[] fm1 = UniversalIntentProtocol.EncodeFloatMenu(new FloatMenuInvokePayload(5000L, 0, 1, 5, 5, new[] { 10 }, "Attack", 0));
    Assert(router.HandleHostPacket(1, PacketType.FloatMenuInvoke, fm1) == IntentDispatchOutcome.Executed, "First execute failed");
    Assert(router.HandleHostPacket(1, PacketType.FloatMenuInvoke, fm1) == IntentDispatchOutcome.DuplicateIgnored, "Duplicate must be ignored");
    Assert(router.HandleHostPacket(2, PacketType.FloatMenuInvoke, fm1) == IntentDispatchOutcome.Executed, "Peer 2 isolated execute failed");

    byte[] stale = UniversalIntentProtocol.EncodeGizmo(new GizmoInvokePayload(4999L, 0, 1, new[] { 10 }, "Cmd", "Go", 0f, false, 0, 0, -1));
    Assert(router.HandleHostPacket(1, PacketType.GizmoInvoke, stale) == IntentDispatchOutcome.RejectedEpochMismatch, "Stale epoch must reject");

    byte[] okGz = UniversalIntentProtocol.EncodeGizmo(new GizmoInvokePayload(5000L, 0, 1, new[] { 10 }, "Cmd", "Go", 0f, false, 0, 0, -1));
    byte[] okDs = UniversalIntentProtocol.EncodeDesignator(new DesignatorInvokePayload(5000L, 0, 1, "RimWorld.Designator_Mine", "", "", 0, -1, new[] { new GridCell(1, 1) }));
    byte[] okCm = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(5000L, 1, "gcf.cockpit", new byte[] { 1 }));
    byte[] clientCm = UniversalIntentProtocol.EncodeCustomModSync(new CustomModSyncPayload(5000L, 1, "nivarian.dialogue", new byte[] { 2 }));

    Assert(router.HandleHostPacket(1, PacketType.GizmoInvoke, okGz) == IntentDispatchOutcome.Executed, "Gizmo failed");
    Assert(router.HandleHostPacket(1, PacketType.DesignatorInvoke, okDs) == IntentDispatchOutcome.Executed, "Designator failed");
    Assert(router.HandleHostPacket(1, PacketType.CustomModSync, okCm) == IntentDispatchOutcome.Executed, "CustomModSync host failed");
    Assert(router.HandleClientPacket(5000L, PacketType.CustomModSync, clientCm) == IntentDispatchOutcome.Executed, "CustomModSync client failed");
    Assert(fm == 2 && gz == 1 && ds == 1 && cmH == 1 && cmC == 1, "Counts mismatch");
});

// 8. Regression: HostCommandRouter must authorize synchronously inside sessionFactory and revoke on ClosePeer
RunTest("HostCommandRouter_Synchronous_Authorization_During_Open", () =>
{
    var router = new HostCommandRouter();
    Func<bool>? capturedAuth = null;
    bool? immediateAuth = null;

    router.OpenWithSession(2, 6000L, stillAuthorized =>
    {
        capturedAuth = stillAuthorized;
        immediateAuth = stillAuthorized();
        if (!immediateAuth.Value)
            throw new UnauthorizedAccessException("stillAuthorized returned false synchronously during Open");
        return new ColonyOrderSession(6000L, 0, stillAuthorized, _ => new OrderEffect(OrderStatus.Applied), _ => { });
    });

    Assert(immediateAuth == true, "stillAuthorized must be true during Open");
    Assert(capturedAuth != null && capturedAuth(), "stillAuthorized must stay true while bound");

    router.ClosePeer(2);
    Assert(capturedAuth != null && !capturedAuth(), "stillAuthorized must flip false after ClosePeer");
    router.CloseAll();
});

// 9. Item 7 TimeControlPayload codec round-trip & malformed rejection
RunTest("Item7_TimeControl_Codec", () =>
{
    var speedMsg = new TimeControlPayload(7777L, 12, TimeControlAction.SetSpeed, 3);
    byte[] raw = ColonyStateProtocol.EncodeTimeControl(speedMsg);
    Assert(raw.Length == 15, "TimeControlPayload expected 15 bytes");
    Assert(ColonyStateProtocol.TryDecodeTimeControl(raw, out var dec)
        && dec.HostEpoch == 7777L && dec.Sequence == 12
        && dec.Action == TimeControlAction.SetSpeed && dec.Speed == 3,
        "TimeControl SetSpeed round-trip mismatch");

    var pauseMsg = new TimeControlPayload(7777L, 13, TimeControlAction.TogglePaused, 0);
    byte[] rawPause = ColonyStateProtocol.EncodeTimeControl(pauseMsg);
    Assert(ColonyStateProtocol.TryDecodeTimeControl(rawPause, out var decPause)
        && decPause.Action == TimeControlAction.TogglePaused,
        "TimeControl TogglePaused round-trip mismatch");

    Assert(!ColonyStateProtocol.TryDecodeTimeControl(new byte[14], out _), "Truncated TimeControl must fail");
    byte[] badAction = (byte[])raw.Clone();
    badAction[13] = 99;
    Assert(!ColonyStateProtocol.TryDecodeTimeControl(badAction, out _), "Unknown TimeControl action must fail");
});

// 10. Item 8 ColonyStateActionPayload codec round-trip (Work, Timetable, Policy, Research, BillStack, StorageSettings)
RunTest("Item8_ColonyStateAction_Codec", () =>
{
    var work = new ColonyStateActionPayload(8888L, 0, 21, ColonyStateActionKind.WorkPriority, 1001, 2, "Construction", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(work), out var wDec)
        && wDec.HostEpoch == 8888L && wDec.Kind == ColonyStateActionKind.WorkPriority
        && wDec.TargetId == 1001 && wDec.IntParam == 2 && wDec.DefName == "Construction" && wDec.XmlPayload == string.Empty,
        "WorkPriority round-trip mismatch");

    var bills = new ColonyStateActionPayload(8888L, 1, 22, ColonyStateActionKind.BillStackScribe, 2045, 0, string.Empty, "<billStack><bills /></billStack>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(bills), out var bDec)
        && bDec.Kind == ColonyStateActionKind.BillStackScribe && bDec.TargetId == 2045
        && bDec.XmlPayload == "<billStack><bills /></billStack>",
        "BillStackScribe round-trip mismatch");

    var storage = new ColonyStateActionPayload(8888L, 1, 23, ColonyStateActionKind.StorageSettingsScribe, 5, 1, string.Empty, "<settings><priority>Important</priority></settings>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(storage), out var sDec)
        && sDec.Kind == ColonyStateActionKind.StorageSettingsScribe && sDec.IntParam == 1
        && sDec.XmlPayload.Contains("Important"),
        "StorageSettingsScribe round-trip mismatch");

    Assert(!ColonyStateProtocol.TryDecodeColonyStateAction(new byte[10], out _), "Truncated ColonyStateAction must fail");

    var guest = new ColonyStateActionPayload(8888L, 0, 24, ColonyStateActionKind.GuestTrackerScribe, 3001, 0, string.Empty, "<guest><interactionMode>AttemptRecruit</interactionMode></guest>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(guest), out var gDec)
        && gDec.Kind == ColonyStateActionKind.GuestTrackerScribe && gDec.TargetId == 3001 && gDec.XmlPayload.Contains("AttemptRecruit"),
        "GuestTrackerScribe round-trip mismatch");

    var choiceOpt = new ColonyStateActionPayload(8888L, -1, 25, ColonyStateActionKind.ChoiceLetterOption, 42, 1, "Accept", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(choiceOpt), out var cDec)
        && cDec.Kind == ColonyStateActionKind.ChoiceLetterOption && cDec.TargetId == 42 && cDec.IntParam == 1 && cDec.DefName == "Accept",
        "ChoiceLetterOption round-trip mismatch");
});

// 11. Item 11 TradeExecutePayload codec round-trip & malformed rejection
RunTest("Item11_TradeExecute_Codec", () =>
{
    var req = new TradeExecutePayload(
        9999L,
        0,
        31,
        TradeTraderKind.PassingShip,
        701,
        1002,
        false,
        new[]
        {
            new TradeItemDelta(5001, "MedicineIndustrial", 5),
            new TradeItemDelta(5002, "WoodLog", -40)
        }, CurrencyToColony: 90, TraderShortfall: 15);
    byte[] raw = ColonyStateProtocol.EncodeTradeExecute(req);
    Assert(ColonyStateProtocol.TryDecodeTradeExecute(raw, out var dec) && dec != null
        && dec.HostEpoch == 9999L && dec.Sequence == 31
        && dec.TraderKind == TradeTraderKind.PassingShip && dec.TraderId == 701
        && dec.NegotiatorPawnId == 1002 && !dec.GiftMode && dec.CurrencyToColony == 90 && dec.TraderShortfall == 15
        && dec.Items.Count == 2
        && dec.Items[0].ThingId == 5001 && dec.Items[0].DefName == "MedicineIndustrial" && dec.Items[0].CountToTransfer == 5
        && dec.Items[1].ThingId == 5002 && dec.Items[1].CountToTransfer == -40,
        "TradeExecutePayload round-trip mismatch");

    Assert(!ColonyStateProtocol.TryDecodeTradeExecute(new byte[20], out _), "Truncated TradeExecute must fail");
    byte[] badKind = (byte[])raw.Clone();
    badKind[17] = 99;
    Assert(!ColonyStateProtocol.TryDecodeTradeExecute(badKind, out _), "Invalid TraderKind must fail");
});

// 12. Item 13 & Item 14 ColonyStateActionPayload round-trips (CaravanStartPath, RemoveMap, Royalty, Biotech, Anomaly)
RunTest("Item13_14_World_And_DLC_Actions_Codec", () =>
{
    var caravan = new ColonyStateActionPayload(9999L, -1, 41, ColonyStateActionKind.CaravanStartPath, 88, 12345, "0", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(caravan), out var cDec)
        && cDec.Kind == ColonyStateActionKind.CaravanStartPath && cDec.TargetId == 88 && cDec.IntParam == 12345 && cDec.DefName == "0",
        "CaravanStartPath round-trip mismatch");

    var remMap = new ColonyStateActionPayload(9999L, 3, 0, ColonyStateActionKind.RemoveMap, 3, 0, string.Empty, string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(remMap), out var rmDec)
        && rmDec.Kind == ColonyStateActionKind.RemoveMap && rmDec.MapId == 3,
        "RemoveMap round-trip mismatch");

    var permit = new ColonyStateActionPayload(9999L, 0, 42, ColonyStateActionKind.RoyaltyAddPermit, 1001, 5, "CallLaborerGang", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(permit), out var pDec)
        && pDec.Kind == ColonyStateActionKind.RoyaltyAddPermit && pDec.IntParam == 5 && pDec.DefName == "CallLaborerGang",
        "RoyaltyAddPermit round-trip mismatch");

    var mech = new ColonyStateActionPayload(9999L, 0, 43, ColonyStateActionKind.MechanitorTrackerScribe, 1001, 0, string.Empty, "<mechanitor><controlGroups /></mechanitor>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(mech), out var mDec)
        && mDec.Kind == ColonyStateActionKind.MechanitorTrackerScribe && mDec.XmlPayload.Contains("controlGroups"),
        "MechanitorTrackerScribe round-trip mismatch");

    var growth = new ColonyStateActionPayload(9999L, -1, 44, ColonyStateActionKind.GrowthMomentChoices, 77, 0, "Shooting,Construction", "Tough|0");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(growth), out var gDec)
        && gDec.Kind == ColonyStateActionKind.GrowthMomentChoices && gDec.DefName == "Shooting,Construction" && gDec.XmlPayload == "Tough|0",
        "GrowthMomentChoices round-trip mismatch");

    var holding = new ColonyStateActionPayload(9999L, 0, 45, ColonyStateActionKind.HoldingPlatformSettings, 4001, 0x101, string.Empty, string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(holding), out var hDec)
        && hDec.Kind == ColonyStateActionKind.HoldingPlatformSettings && hDec.IntParam == 0x101,
        "HoldingPlatformSettings round-trip mismatch");
});

// 13. Item 16 PeerPermissionManager (Controller vs Spectator, Mute, Concurrent Conflict Arbiter)
RunTest("Item16_PeerPermissionManager_Spectator_And_ConflictArbiter", () =>
{
    var pm = new PeerPermissionManager();
    pm.RegisterPeer(1);
    pm.RegisterPeer(2, PeerPermissions.Spectator);

    Assert(pm.CanControl(1) && pm.CanChat(1) && pm.CanPing(1) && !pm.IsSpectator(1),
        "Peer 1 should have default Controller permissions");
    Assert(!pm.CanControl(2) && pm.CanChat(2) && pm.CanPing(2) && pm.IsSpectator(2),
        "Peer 2 should be Spectator (no Control, Chat+Ping allowed)");
    Assert(pm.SpectatorRejectedCount == 1, $"Expected SpectatorRejectedCount=1, got {pm.SpectatorRejectedCount}");

    pm.SetPermissions(2, PeerPermissions.None);
    Assert(!pm.CanChat(2) && !pm.CanPing(2), "Muted peer should not be able to chat or ping");

    pm.SetSpectatorMode(1, spectator: true);
    Assert(pm.IsSpectator(1) && !pm.CanControl(1), "Peer 1 switched to Spectator should lose Control");
    pm.SetSpectatorMode(1, spectator: false);
    Assert(!pm.IsSpectator(1) && pm.CanControl(1), "Peer 1 restored to Controller should regain Control");

    long cellKey = PeerPermissionManager.MakeCellTargetKey(118, 134);
    long thingKey = PeerPermissionManager.MakeThingTargetKey(5001);
    Assert(cellKey != thingKey, "Cell target key and thing target key must not collide");

    Assert(pm.TryAcquireActionSlot(1, 0, thingKey, 1000), "First peer should acquire action slot");
    Assert(pm.TryAcquireActionSlot(1, 0, thingKey, 1050), "Same peer should re-acquire within window");
    Assert(!pm.TryAcquireActionSlot(2, 0, thingKey, 1100), "Different peer should be rejected within 150ms conflict window");
    Assert(pm.ConflictRejectedCount == 1, $"Expected ConflictRejectedCount=1, got {pm.ConflictRejectedCount}");
    Assert(pm.TryAcquireActionSlot(2, 0, thingKey, 1201), "Different peer should acquire after conflict window expires");
});

// 14. Item 17 CoopProtocol codec round-trip (Chat, Ping, Presence) & malformed rejection
RunTest("Item17_CoopProtocol_Codec", () =>
{
    var chat = new CoopEventPayload(7777L, CoopEventKind.Chat, 2, -1, 0f, 0f, -1, "Alice", "Hello RimCoop!");
    byte[] chatRaw = CoopProtocol.Encode(chat);
    Assert(CoopProtocol.TryDecode(chatRaw, out var cDec)
        && cDec.HostEpoch == 7777L && cDec.Kind == CoopEventKind.Chat
        && cDec.SenderPeerId == 2 && cDec.SenderName == "Alice" && cDec.Text == "Hello RimCoop!",
        "CoopProtocol Chat round-trip mismatch");

    var ping = new CoopEventPayload(7777L, CoopEventKind.Ping, 3, 0, 118.5f, 134.5f, -1, "Bob", string.Empty);
    Assert(CoopProtocol.TryDecode(CoopProtocol.Encode(ping), out var pDec)
        && pDec.Kind == CoopEventKind.Ping && pDec.MapId == 0
        && Math.Abs(pDec.PosX - 118.5f) < 1e-4f && Math.Abs(pDec.PosZ - 134.5f) < 1e-4f,
        "CoopProtocol Ping round-trip mismatch");

    var pres = new CoopEventPayload(7777L, CoopEventKind.Presence, 0, 1, 80f, 95f, 299, "Host", string.Empty);
    Assert(CoopProtocol.TryDecode(CoopProtocol.Encode(pres), out var prDec)
        && prDec.Kind == CoopEventKind.Presence && prDec.TargetId == 299 && prDec.SenderName == "Host",
        "CoopProtocol Presence round-trip mismatch");

    var cursor = new CoopEventPayload(7777L, CoopEventKind.Cursor, 2, 0, 121.25f, 136.75f, 1, "Alice", string.Empty);
    Assert(CoopProtocol.TryDecode(CoopProtocol.Encode(cursor), out var curDec)
        && curDec.Kind == CoopEventKind.Cursor && curDec.SenderPeerId == 2 && curDec.MapId == 0
        && Math.Abs(curDec.PosX - 121.25f) < 1e-4f && Math.Abs(curDec.PosZ - 136.75f) < 1e-4f
        && curDec.TargetId == 1 && curDec.SenderName == "Alice",
        "CoopProtocol Cursor round-trip mismatch");

    string longText = new string('x', 800);
    var longChat = new CoopEventPayload(7777L, CoopEventKind.Chat, 1, -1, 0f, 0f, -1, "LongUser", longText);
    Assert(CoopProtocol.TryDecode(CoopProtocol.Encode(longChat), out var lDec)
        && Encoding.UTF8.GetByteCount(lDec.Text) <= CoopProtocol.MaxTextBytes,
        "CoopProtocol must clamp oversized text to MaxTextBytes");

    string longCjk = new string('聊', 300);
    var cjkChat = new CoopEventPayload(7777L, CoopEventKind.Chat, 1, -1, 0f, 0f, -1, "中文玩家", longCjk);
    Assert(CoopProtocol.TryDecode(CoopProtocol.Encode(cjkChat), out var cjkDec)
        && Encoding.UTF8.GetByteCount(cjkDec.Text) <= CoopProtocol.MaxTextBytes
        && !cjkDec.Text.Contains('\uFFFD')
        && cjkDec.SenderName == "中文玩家",
        "CoopProtocol must truncate oversized CJK chat at a valid UTF-8 character boundary");

    Assert(!CoopProtocol.TryDecode(new byte[12], out _), "Truncated CoopEvent must fail");
    byte[] badKind = (byte[])chatRaw.Clone();
    badKind[9] = 99;
    Assert(!CoopProtocol.TryDecode(badKind, out _), "Invalid CoopEventKind must fail");
});

// 15. Items 27, 28, 30, 32, 33 Rituals, Psychic Rituals, Ship & Transporter Launch codec round-trips
RunTest("Item27_28_30_32_33_Ritual_And_Launch_Actions_Codec", () =>
{
    var shipStart = new ColonyStateActionPayload(9999L, 0, 51, ColonyStateActionKind.ShipCountdownStart, 8001, 0, string.Empty, string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(shipStart), out var ssDec)
        && ssDec.Kind == ColonyStateActionKind.ShipCountdownStart && ssDec.TargetId == 8001,
        "ShipCountdownStart round-trip mismatch");

    var shipCancel = new ColonyStateActionPayload(9999L, -1, 52, ColonyStateActionKind.ShipCountdownCancel, 0, 0, string.Empty, string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(shipCancel), out var scDec)
        && scDec.Kind == ColonyStateActionKind.ShipCountdownCancel,
        "ShipCountdownCancel round-trip mismatch");

    var ritual = new ColonyStateActionPayload(9999L, 0, 53, ColonyStateActionKind.BeginRitual, 12, 0b1111, "GravshipLaunch", "9001,110,120,299|pilot:299|300,301|");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(ritual), out var rDec)
        && rDec.Kind == ColonyStateActionKind.BeginRitual && rDec.TargetId == 12 && rDec.IntParam == 0b1111
        && rDec.DefName == "GravshipLaunch" && rDec.XmlPayload.Contains("pilot:299"),
        "BeginRitual round-trip mismatch");

    var psychic = new ColonyStateActionPayload(9999L, 0, 54, ColonyStateActionKind.BeginPsychicRitual, 9101, 0, "VoidProvocation", "9101,105,115|Invoker:299;Chanter:300,301");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(psychic), out var pDec)
        && pDec.Kind == ColonyStateActionKind.BeginPsychicRitual && pDec.DefName == "VoidProvocation" && pDec.XmlPayload.Contains("Invoker:299"),
        "BeginPsychicRitual round-trip mismatch");

    var podLoad = new ColonyStateActionPayload(9999L, 0, 55, ColonyStateActionKind.TransporterLoad, 9201, 0, string.Empty, "9201,9202|299:1;5001:50");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(podLoad), out var plDec)
        && plDec.Kind == ColonyStateActionKind.TransporterLoad && plDec.XmlPayload == "9201,9202|299:1;5001:50",
        "TransporterLoad round-trip mismatch");

    var podLaunch = new ColonyStateActionPayload(9999L, 0, 56, ColonyStateActionKind.TransporterLaunch, 9201, 63496, string.Empty, "0|RimWorld.Planet.TransportersArrivalAction_FormCaravan|<arrival />");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(podLaunch), out var pnDec)
        && pnDec.Kind == ColonyStateActionKind.TransporterLaunch && pnDec.IntParam == 63496 && pnDec.XmlPayload.Contains("FormCaravan"),
        "TransporterLaunch round-trip mismatch");
});

// 16. Items 25 & 26 Deep Colony Dialogs, Gear, Training, AutoSlaughter, Policies & Caravan Form/Split codec round-trips
RunTest("Item25_26_DeepDialogs_And_Caravan_Actions_Codec", () =>
{
    var owner = new ColonyStateActionPayload(9999L, 0, 61, ColonyStateActionKind.AssignBuildingOwner, 4100, 299, "1", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(owner), out var oDec)
        && oDec.Kind == ColonyStateActionKind.AssignBuildingOwner && oDec.TargetId == 4100 && oDec.IntParam == 299 && oDec.DefName == "1",
        "AssignBuildingOwner round-trip mismatch");

    var train = new ColonyStateActionPayload(9999L, 0, 62, ColonyStateActionKind.TrainingWanted, 305, 1, "Haul", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(train), out var tDec)
        && tDec.Kind == ColonyStateActionKind.TrainingWanted && tDec.IntParam == 1 && tDec.DefName == "Haul",
        "TrainingWanted round-trip mismatch");

    var gear = new ColonyStateActionPayload(9999L, 0, 63, ColonyStateActionKind.GearAction, 299, 7701, "drop", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(gear), out var gDec)
        && gDec.Kind == ColonyStateActionKind.GearAction && gDec.IntParam == 7701 && gDec.DefName == "drop",
        "GearAction round-trip mismatch");

    var slaughter = new ColonyStateActionPayload(9999L, 0, 64, ColonyStateActionKind.AutoSlaughterScribe, 0, 0, string.Empty, "<autoSlaughterManager />");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(slaughter), out var slDec)
        && slDec.Kind == ColonyStateActionKind.AutoSlaughterScribe && slDec.XmlPayload == "<autoSlaughterManager />",
        "AutoSlaughterScribe round-trip mismatch");

    var policy = new ColonyStateActionPayload(9999L, -1, 65, ColonyStateActionKind.PolicyDatabaseScribe, 0, 0, "drug", "<drugPolicyDatabase />");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(policy), out var polDec)
        && polDec.Kind == ColonyStateActionKind.PolicyDatabaseScribe && polDec.DefName == "drug",
        "PolicyDatabaseScribe round-trip mismatch");

    var form = new ColonyStateActionPayload(9999L, 0, 66, ColonyStateActionKind.FormCaravan, 0, 0, string.Empty, "63496,0,3920,0|299:1;5001:30");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(form), out var fDec)
        && fDec.Kind == ColonyStateActionKind.FormCaravan && fDec.XmlPayload.Contains("63496,0,3920,0|299:1"),
        "FormCaravan round-trip mismatch");

    var split = new ColonyStateActionPayload(9999L, -1, 67, ColonyStateActionKind.SplitCaravan, 111, 0, string.Empty, "300:1;5002:10");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(split), out var spDec)
        && spDec.Kind == ColonyStateActionKind.SplitCaravan && spDec.TargetId == 111 && spDec.XmlPayload == "300:1;5002:10",
        "SplitCaravan round-trip mismatch");

    var modAct = new ColonyStateActionPayload(9999L, 0, 68, ColonyStateActionKind.AgentModAction, 785, 0, "isekai_allocate_stat", "{\"action\":\"isekai_allocate_stat\",\"pawnId\":785,\"stat\":\"Vitality\",\"amount\":5}");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(modAct), out var maDec)
        && maDec.Kind == ColonyStateActionKind.AgentModAction && maDec.TargetId == 785
        && maDec.DefName == "isekai_allocate_stat" && maDec.XmlPayload.Contains("\"Vitality\""),
        "AgentModAction round-trip mismatch");
});

// 17. Items 34 & 35 Generic Rename/Naming & Animals/Wildlife/Pen/AutoCut codec round-trips
RunTest("Item34_35_Rename_And_AnimalPenAutoCut_Actions_Codec", () =>
{
    var ren = new ColonyStateActionPayload(9999L, 0, 71, ColonyStateActionKind.RenameTarget, 42, 0, "Zone", "Main Freezer");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(ren), out var rnDec)
        && rnDec.Kind == ColonyStateActionKind.RenameTarget && rnDec.DefName == "Zone" && rnDec.XmlPayload == "Main Freezer",
        "RenameTarget round-trip mismatch");

    var renPawn = new ColonyStateActionPayload(9999L, 0, 72, ColonyStateActionKind.RenamePawn, 299, 0, "Triple", "Alice\nAce\nSmith\nPilot");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(renPawn), out var rpDec)
        && rpDec.Kind == ColonyStateActionKind.RenamePawn && rpDec.DefName == "Triple" && rpDec.XmlPayload.Contains("Ace"),
        "RenamePawn round-trip mismatch");

    var animalSet = new ColonyStateActionPayload(9999L, 0, 73, ColonyStateActionKind.PawnAnimalSettings, 305, 299, "Master", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(animalSet), out var asDec)
        && asDec.Kind == ColonyStateActionKind.PawnAnimalSettings && asDec.IntParam == 299 && asDec.DefName == "Master",
        "PawnAnimalSettings round-trip mismatch");

    var desToggle = new ColonyStateActionPayload(9999L, 0, 74, ColonyStateActionKind.PawnDesignationToggle, 305, 1, "Slaughter", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(desToggle), out var dtDec)
        && dtDec.Kind == ColonyStateActionKind.PawnDesignationToggle && dtDec.IntParam == 1 && dtDec.DefName == "Slaughter",
        "PawnDesignationToggle round-trip mismatch");

    var cutNow = new ColonyStateActionPayload(9999L, 0, 75, ColonyStateActionKind.AutoCutCutNow, 6100, 0, string.Empty, string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(cutNow), out var cnDec)
        && cnDec.Kind == ColonyStateActionKind.AutoCutCutNow && cnDec.TargetId == 6100,
        "AutoCutCutNow round-trip mismatch");

    var filterSync = new ColonyStateActionPayload(9999L, 0, 76, ColonyStateActionKind.CompAutoCutScribe, 6100, 1, "AutoCutFilter", "<filter />");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(filterSync), out var fsDec)
        && fsDec.Kind == ColonyStateActionKind.CompAutoCutScribe && fsDec.IntParam == 1 && fsDec.DefName == "AutoCutFilter",
        "CompAutoCutScribe round-trip mismatch");
});

// 18. Items 36 & 37 Container Drop, Fishing Zone & MapPortal Entry codec round-trips
RunTest("Item36_37_Container_Fishing_And_Portal_Actions_Codec", () =>
{
    var fish = new ColonyStateActionPayload(9999L, 0, 81, ColonyStateActionKind.FishingZoneSettings, 14, 0, string.Empty, "1|10|50|0.5|1|20");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(fish), out var fDec)
        && fDec.Kind == ColonyStateActionKind.FishingZoneSettings && fDec.TargetId == 14 && fDec.XmlPayload == "1|10|50|0.5|1|20",
        "FishingZoneSettings round-trip mismatch");

    var drop = new ColonyStateActionPayload(9999L, 0, 82, ColonyStateActionKind.ContainerDropThing, 7200, 3, "8801", "RimWorld.ITab_ContentsBooks");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(drop), out var dDec)
        && dDec.Kind == ColonyStateActionKind.ContainerDropThing && dDec.IntParam == 3 && dDec.DefName == "8801" && dDec.XmlPayload.Contains("ITab_ContentsBooks"),
        "ContainerDropThing round-trip mismatch");

    var portal = new ColonyStateActionPayload(9999L, 0, 83, ColonyStateActionKind.EnterPortal, 9500, 0, string.Empty, "299:1;300:1;5001:25");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(portal), out var pDec)
        && pDec.Kind == ColonyStateActionKind.EnterPortal && pDec.TargetId == 9500 && pDec.XmlPayload == "299:1;300:1;5001:25",
        "EnterPortal round-trip mismatch");
});

// 19. Items 30, 31, 38, 39, 40 Global Defaults & Biotech/Ideology Dialogs codec round-trips
RunTest("Item30_31_38_39_40_Global_And_DLC_Dialogs_Actions_Codec", () =>
{
    var med = new ColonyStateActionPayload(9999L, -1, 91, ColonyStateActionKind.MedicalDefaultsSync, 0, 0, string.Empty, "4|2|2|2|2|2|2|2|2|2|2");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(med), out var mDec)
        && mDec.Kind == ColonyStateActionKind.MedicalDefaultsSync && mDec.XmlPayload == "4|2|2|2|2|2|2|2|2|2|2",
        "MedicalDefaultsSync round-trip mismatch");

    var rew = new ColonyStateActionPayload(9999L, -1, 92, ColonyStateActionKind.RewardPrefsSync, 0, 0, string.Empty, "2:1:0;3:0:1");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(rew), out var rDec)
        && rDec.Kind == ColonyStateActionKind.RewardPrefsSync && rDec.XmlPayload == "2:1:0;3:0:1",
        "RewardPrefsSync round-trip mismatch");

    var gene = new ColonyStateActionPayload(9999L, 0, 93, ColonyStateActionKind.GeneAssemblyStart, 8100, 2, "Basic", "SuperSoldier|7001,7002");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(gene), out var gDec)
        && gDec.Kind == ColonyStateActionKind.GeneAssemblyStart && gDec.IntParam == 2 && gDec.XmlPayload == "SuperSoldier|7001,7002",
        "GeneAssemblyStart round-trip mismatch");

    var rech = new ColonyStateActionPayload(9999L, 0, 94, ColonyStateActionKind.MechRechargeThresholds, 299, 1, string.Empty, "0.15|0.85");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(rech), out var rcDec)
        && rcDec.Kind == ColonyStateActionKind.MechRechargeThresholds && rcDec.IntParam == 1 && rcDec.XmlPayload == "0.15|0.85",
        "MechRechargeThresholds round-trip mismatch");

    var feed = new ColonyStateActionPayload(9999L, 0, 95, ColonyStateActionKind.BabyAutofeeder, 401, 299, "2", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(feed), out var fdDec)
        && fdDec.Kind == ColonyStateActionKind.BabyAutofeeder && fdDec.IntParam == 299 && fdDec.DefName == "2",
        "BabyAutofeeder round-trip mismatch");

    var dryad = new ColonyStateActionPayload(9999L, 0, 96, ColonyStateActionKind.DryadCasteChange, 8200, 0, "Carrier", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(dryad), out var drDec)
        && drDec.Kind == ColonyStateActionKind.DryadCasteChange && drDec.DefName == "Carrier",
        "DryadCasteChange round-trip mismatch");

    var glow = new ColonyStateActionPayload(9999L, 0, 97, ColonyStateActionKind.GlowerColorSync, 8300, 1, "200,120,255,0", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(glow), out var glDec)
        && glDec.Kind == ColonyStateActionKind.GlowerColorSync && glDec.IntParam == 1 && glDec.DefName == "200,120,255,0",
        "GlowerColorSync round-trip mismatch");

    var style = new ColonyStateActionPayload(9999L, 0, 98, ColonyStateActionKind.StylingLookChange, 299, 0, string.Empty, "Shaved|NoBeard|NoTattoo_Face|NoTattoo_Body|0.5,0.2,0.1,1");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(style), out var stDec)
        && stDec.Kind == ColonyStateActionKind.StylingLookChange && stDec.XmlPayload.StartsWith("Shaved|"),
        "StylingLookChange round-trip mismatch");
});

// 20. UniversalActionRelay & UniversalFilterRelay wire codec + safety limits
RunTest("UniversalActionRelay_And_FilterRelay_Codec", () =>
{
    var m1 = typeof(string).GetMethod(nameof(string.IndexOf), new[] { typeof(char) })!;
    var m2 = typeof(string).GetMethod(nameof(string.IndexOf), new[] { typeof(string) })!;
    string k1 = UniversalRelayCodec.BuildMethodKey(m1);
    string k2 = UniversalRelayCodec.BuildMethodKey(m2);
    Assert(k1 != k2 && k1.Contains("System.Char") && k2.Contains("System.String"),
        "BuildMethodKey must distinguish overloads");

    var args = new[]
    {
        RelayArgValue.NullValue,
        RelayArgValue.FromBool(true),
        RelayArgValue.FromInt32(-42),
        RelayArgValue.FromInt64(9876543210123L),
        RelayArgValue.FromFloat(3.25f),
        RelayArgValue.FromDouble(2.718281828),
        RelayArgValue.FromString("hello RimCoop"),
        RelayArgValue.FromEnum("RimCoop.Commands.RelayMode", 1L),
        RelayArgValue.FromDef("Verse.ThingDef", "Steel"),
        RelayArgValue.FromThing(0, 12345),
        RelayArgValue.FromThingComp(0, 12345, "RimWorld.CompGlower"),
        RelayArgValue.FromZone(0, 77),
        RelayArgValue.FromArea(0, 88),
        RelayArgValue.FromWorldObject(501),
        RelayArgValue.FromFaction(12),
        RelayArgValue.FromList("System.Int32", new[]
        {
            RelayArgValue.FromIntVec3(10, 0, 20),
            RelayArgValue.FromRot4(2),
            RelayArgValue.FromColor(0.25f, 0.5f, 0.75f, 1f),
            RelayArgValue.FromColorInt(100, 150, 200, 255),
            RelayArgValue.FromFloatRange(0.1f, 0.9f),
            RelayArgValue.FromPlanetTile(4096, 1),
            RelayArgValue.FromExposableXml("Verse.ThingFilter", "<filter />"),
            RelayArgValue.FromPawnTracker(0, 299, "RimWorld.Pawn_WorkSettings"),
            RelayArgValue.FromAbility(0, 299, 701, "Farskip"),
            RelayArgValue.FromLocalTargetCell(12, 0, 34),
            RelayArgValue.FromLocalTargetThing(0, 555),
            RelayArgValue.FromLocalTargetInvalid(),
            RelayArgValue.FromGlobalTargetWorldObject(808),
            RelayArgValue.FromGlobalTargetTile(12345, 0),
            RelayArgValue.FromGlobalTargetCell(0, 44, 55),
            RelayArgValue.FromGlobalTargetThing(0, 666)
        })
    };

    var env = new RelayCallEnvelope(
        MethodKey: "RimWorld.CompShuttle::Send()",
        Mode: RelayMode.HostAndBroadcast,
        Target: RelayArgValue.FromThingComp(0, 9001, "RimWorld.CompShuttle"),
        Args: args);

    string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
    Assert(UniversalRelayCodec.TryDecodeEnvelopeFromBase64(b64, out var dec), "Base64 envelope decode failed");
    Assert(dec.MethodKey == env.MethodKey && dec.Mode == RelayMode.HostAndBroadcast, "Envelope header mismatch");
    Assert(dec.Target.Kind == RelayArgKind.ThingComp && dec.Target.IntB == 9001 && dec.Target.StrA == "RimWorld.CompShuttle", "Target mismatch");
    Assert(dec.Args.Length == args.Length, "Arg count mismatch");
    Assert(dec.Args[0].Kind == RelayArgKind.Null, "Null arg mismatch");
    Assert(dec.Args[1].Kind == RelayArgKind.Bool && dec.Args[1].IntA == 1, "Bool arg mismatch");
    Assert(dec.Args[2].Kind == RelayArgKind.Int32 && dec.Args[2].IntA == -42, "Int32 arg mismatch");
    Assert(dec.Args[3].Kind == RelayArgKind.Int64 && dec.Args[3].LongVal == 9876543210123L, "Int64 arg mismatch");
    Assert(dec.Args[4].Kind == RelayArgKind.Float && Math.Abs(dec.Args[4].DoubleVal - 3.25) < 0.0001, "Float arg mismatch");
    Assert(dec.Args[6].Kind == RelayArgKind.String && dec.Args[6].StrA == "hello RimCoop", "String arg mismatch");
    Assert(dec.Args[8].Kind == RelayArgKind.Def && dec.Args[8].StrA == "Verse.ThingDef" && dec.Args[8].StrB == "Steel", "Def arg mismatch");
    Assert(dec.Args[15].Kind == RelayArgKind.List && dec.Args[15].Items is { Length: 16 }, "List arg mismatch");
    var listItems = dec.Args[15].Items!;
    Assert(listItems[0].Kind == RelayArgKind.IntVec3 && listItems[0].IntC == 20, "IntVec3 mismatch");
    Assert(listItems[5].Kind == RelayArgKind.PlanetTile && listItems[5].IntA == 4096 && listItems[5].IntB == 1, "PlanetTile mismatch");
    Assert(listItems[7].Kind == RelayArgKind.PawnTracker && listItems[7].IntB == 299, "PawnTracker mismatch");
    Assert(listItems[8].Kind == RelayArgKind.Ability && listItems[8].IntB == 299 && listItems[8].IntC == 701 && listItems[8].StrA == "Farskip", "Ability mismatch");
    Assert(listItems[9].Kind == RelayArgKind.LocalTargetInfo && listItems[9].IntA == 1 && listItems[9].IntB == 12 && listItems[9].IntD == 34, "LocalTargetCell mismatch");
    Assert(listItems[10].Kind == RelayArgKind.LocalTargetInfo && listItems[10].IntA == 2 && listItems[10].IntC == 555, "LocalTargetThing mismatch");
    Assert(listItems[11].Kind == RelayArgKind.LocalTargetInfo && listItems[11].IntA == 0, "LocalTargetInvalid mismatch");
    Assert(listItems[12].Kind == RelayArgKind.GlobalTargetInfo && listItems[12].IntA == 2 && listItems[12].IntB == 808, "GlobalTargetWorldObject mismatch");
    Assert(listItems[13].Kind == RelayArgKind.GlobalTargetInfo && listItems[13].IntA == 4 && listItems[13].IntB == 12345, "GlobalTargetTile mismatch");
    Assert(listItems[14].Kind == RelayArgKind.GlobalTargetInfo && listItems[14].IntA == 3 && listItems[14].IntC == 44 && listItems[14].IntD == 55, "GlobalTargetCell mismatch");
    Assert(listItems[15].Kind == RelayArgKind.GlobalTargetInfo && listItems[15].IntA == 1 && listItems[15].IntC == 666, "GlobalTargetThing mismatch");

    // Truncated / malformed / bad Base64 rejection
    byte[] raw = UniversalRelayCodec.EncodeEnvelope(env);
    Assert(!UniversalRelayCodec.TryDecodeEnvelope(raw.AsSpan(0, 3), out _), "Short payload must fail");
    Assert(!UniversalRelayCodec.TryDecodeEnvelope(raw.AsSpan(0, raw.Length - 5), out _), "Truncated payload must fail");
    Assert(!UniversalRelayCodec.TryDecodeEnvelopeFromBase64("!!!not-base64!!!", out _), "Invalid base64 must fail");

    // Excessive nesting depth rejection
    var deep = RelayArgValue.FromList("x", new[] {
        RelayArgValue.FromList("x", new[] {
            RelayArgValue.FromList("x", new[] {
                RelayArgValue.FromList("x", new[] { RelayArgValue.FromInt32(1) })
            })
        })
    });
    bool threwDepth = false;
    try
    {
        UniversalRelayCodec.EncodeEnvelope(new RelayCallEnvelope("A::B()", RelayMode.HostOnly, RelayArgValue.NullValue, new[] { deep }));
    }
    catch (InvalidOperationException)
    {
        threwDepth = true;
    }
    Assert(threwDepth, "Excessive nesting depth must be rejected");

    // ColonyStateProtocol integration for kinds 51 & 52
    var relayAct = new ColonyStateActionPayload(9999L, 0, 101, ColonyStateActionKind.UniversalMethodRelay, 0, 0, env.MethodKey, b64);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(relayAct), out var rDec)
        && rDec.Kind == ColonyStateActionKind.UniversalMethodRelay && rDec.XmlPayload == b64,
        "UniversalMethodRelay ColonyStateAction round-trip mismatch");

    var filtAct = new ColonyStateActionPayload(9999L, 0, 102, ColonyStateActionKind.UniversalFilterSync, 6100, 0, "ThingComp|RimWorld.CompAutoCut|autoCutFilter", "<filter />");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(filtAct), out var flDec)
        && flDec.Kind == ColonyStateActionKind.UniversalFilterSync && flDec.DefName.StartsWith("ThingComp|") && flDec.XmlPayload == "<filter />",
        "UniversalFilterSync ColonyStateAction round-trip mismatch");
});

// 21. G2 RemotePromptProtocol round-trips (FloatMenu, Slider, RightClick Gizmo) & text model
RunTest("G2_RemotePromptProtocol_And_RightClickGizmo_Codec", () =>
{
    var rcGz = new GizmoInvokePayload(
        9001L, 0, 12, new[] { 3001, 3002 },
        "ProcessorFramework.Command_Quality", "Quality", 10f,
        HasTarget: false, TargetCellX: 0, TargetCellZ: 0, TargetThingId: -1,
        IsRightClick: true, RightClickOptionIndex: 4, RightClickOptionLabel: "Excellent");
    byte[] rcBytes = UniversalIntentProtocol.EncodeGizmo(rcGz);
    Assert(UniversalIntentProtocol.TryDecodeGizmo(rcBytes, out var rcDec)
        && rcDec.IsRightClick && rcDec.RightClickOptionIndex == 4 && rcDec.RightClickOptionLabel == "Excellent"
        && rcDec.SelectedThingIds.SequenceEqual(new[] { 3001, 3002 }),
        "Right-click GizmoInvoke round-trip mismatch");

    var menuOpen = new RemoteFloatMenuOpen(
        9001L, 77L, 0, new[] { 4010 }, "Select Quest",
        new[]
        {
            new RemoteMenuOptionDto("Ruined Keep", false, "Difficulty: 2"),
            new RemoteMenuOptionDto("Locked Relic", true, "Missing silver")
        });
    byte[] moBytes = RemotePromptProtocol.EncodeFloatMenuOpen(menuOpen);
    Assert(RemotePromptProtocol.TryDecodeFloatMenuOpen(moBytes, out var moDec) && moDec != null
        && moDec.PromptSessionId == 77L && moDec.Title == "Select Quest"
        && moDec.Options.Length == 2 && !moDec.Options[0].Disabled && moDec.Options[1].Disabled
        && moDec.Options[1].Tooltip == "Missing silver",
        "FloatMenuOpen round-trip mismatch");

    var menuReply = new RemoteFloatMenuSelect(9001L, 77L, 0);
    Assert(RemotePromptProtocol.TryDecodeFloatMenuSelect(RemotePromptProtocol.EncodeFloatMenuSelect(menuReply), out var mrDec)
        && mrDec.PromptSessionId == 77L && mrDec.OptionIndex == 0,
        "FloatMenuSelect round-trip mismatch");

    // Small-range exact sampling + large-range numeric template extraction
    RemotePromptProtocol.BuildSliderTextModel(0, 75, x => $"Target fuel: {x}", out string smallTpl, out int[] sVals, out string[] sTexts);
    Assert(smallTpl == string.Empty && sVals.Length == 76 && sTexts[50] == "Target fuel: 50",
        "Small-range slider should preserve exact integer mapping");

    RemotePromptProtocol.BuildSliderTextModel(0, 5000, x => $"Storage cap: {x} units", out string bigTpl, out int[] bVals, out string[] bTexts);
    Assert(bigTpl == "Storage cap: {0} units" && bVals.Length == 0,
        "Large-range numeric slider should extract exact template");

    var sliderOpen = new RemoteSliderOpen(9001L, 88L, 1, new[] { 5010, 5011 }, 0, 5000, 1200, 1f, 24f, bigTpl, bVals, bTexts);
    Assert(RemotePromptProtocol.TryDecodeSliderOpen(RemotePromptProtocol.EncodeSliderOpen(sliderOpen), out var soDec) && soDec != null
        && soDec.StartingValue == 1200 && Math.Abs(soDec.ExtraBottomSpace - 24f) < 0.01f
        && RemotePromptProtocol.ResolveSliderText(soDec, 2345) == "Storage cap: 2345 units",
        "SliderOpen round-trip & template resolution mismatch");

    var sliderConfirm = new RemoteSliderConfirm(9001L, 88L, 2345);
    Assert(RemotePromptProtocol.TryDecodeSliderConfirm(RemotePromptProtocol.EncodeSliderConfirm(sliderConfirm), out var scDec)
        && scDec.PromptSessionId == 88L && scDec.Value == 2345,
        "SliderConfirm round-trip mismatch");

    var localReplay = new RemoteLocalGizmoReplay(
        9001L, 0, new[] { 4001, 4002 },
        "RimWorld.Command_Action", "Set owner", 12.5f, false, -1, "");
    byte[] lrBytes = RemotePromptProtocol.EncodeLocalGizmoReplay(localReplay);
    Assert(RemotePromptProtocol.TryDecodeLocalGizmoReplay(lrBytes, out var lrDec) && lrDec != null
        && lrDec.HostEpoch == 9001L && lrDec.MapId == 0
        && lrDec.SelectedThingIds.Length == 2 && lrDec.SelectedThingIds[0] == 4001 && lrDec.SelectedThingIds[1] == 4002
        && lrDec.GizmoTypeName == "RimWorld.Command_Action"
        && lrDec.GizmoLabel == "Set owner"
        && Math.Abs(lrDec.GizmoOrder - 12.5f) < 0.01f
        && !lrDec.IsRightClick
        && lrDec.RightClickOptionIndex == -1,
        "LocalGizmoReplay round-trip mismatch");
    Assert(!RemotePromptProtocol.TryDecodeLocalGizmoReplay(lrBytes.AsSpan(0, 8), out _),
        "Truncated LocalGizmoReplay must fail");

    Assert(!RemotePromptProtocol.TryDecodeFloatMenuOpen(moBytes.AsSpan(0, 10), out _), "Truncated FloatMenuOpen must fail");
    Assert(!RemotePromptProtocol.TryDecodeSliderConfirm(new byte[10], out _), "Truncated SliderConfirm must fail");
});

// 22. G2 RemotePromptManager session ownership, bounds, single-use, cap, TTL & disconnect cleanup
RunTest("G2_RemotePromptManager_Lifecycle_And_Security", () =>
{
    var mgr = new RemotePromptManager(maxPendingPerPeer: 3, sessionTtlMs: 5000);
    mgr.BindHostEpoch(100L);

    int menuExecuted = 0;
    long menuSid = mgr.RegisterFloatMenu(1, 100L, 0, new[] { 10 }, new Action?[] { () => menuExecuted++, null }, nowMs: 1000);

    // Wrong peer must be rejected and must NOT consume the session
    Assert(!mgr.TryConsumeFloatMenu(2, new RemoteFloatMenuSelect(100L, menuSid, 0), 1100, out _, out _),
        "Peer 2 must not consume Peer 1 FloatMenu session");
    // Out-of-range option must be rejected
    Assert(!mgr.TryConsumeFloatMenu(1, new RemoteFloatMenuSelect(100L, menuSid, 5), 1100, out _, out _),
        "Out-of-range FloatMenu index must fail");
    // Valid owner consumes once
    Assert(mgr.TryConsumeFloatMenu(1, new RemoteFloatMenuSelect(100L, menuSid, 0), 1200, out var menuTarget, out var act)
        && act != null && menuTarget.TargetThingIds.SequenceEqual(new[] { 10 }),
        "Valid FloatMenu reply should succeed");
    act!();
    Assert(menuExecuted == 1, "FloatMenu callback must run");
    // Replay must fail (single-use)
    Assert(!mgr.TryConsumeFloatMenu(1, new RemoteFloatMenuSelect(100L, menuSid, 0), 1201, out _, out _),
        "Replayed FloatMenu session must fail");

    int sliderValue = -1;
    long sliderSid = mgr.RegisterSlider(1, 100L, 1, new[] { 20, 21 }, 10, 50, v => sliderValue = v, nowMs: 2000);
    // Out-of-bounds value must be rejected without consuming
    Assert(!mgr.TryConsumeSlider(1, new RemoteSliderConfirm(100L, sliderSid, 99), 2100, out _, out _, out _),
        "Slider value above max must fail");
    Assert(!mgr.TryConsumeSlider(1, new RemoteSliderConfirm(100L, sliderSid, 5), 2100, out _, out _, out _),
        "Slider value below min must fail");
    Assert(mgr.TryConsumeSlider(1, new RemoteSliderConfirm(100L, sliderSid, 35), 2200, out var slTarget, out var confirm, out int val)
        && confirm != null && val == 35 && slTarget.MapId == 1,
        "Valid slider confirm should succeed");
    confirm!(val);
    Assert(sliderValue == 35, "Slider confirmAction should apply exact value");

    // TTL expiration
    long expiredSid = mgr.RegisterSlider(1, 100L, 0, new[] { 30 }, 0, 10, _ => { }, nowMs: 3000);
    Assert(!mgr.TryConsumeSlider(1, new RemoteSliderConfirm(100L, expiredSid, 5), 9000, out _, out _, out _),
        "Expired prompt session must fail after TTL");

    // Per-peer capacity cap (maxPendingPerPeer=3) evicts oldest
    long s1 = mgr.RegisterFloatMenu(2, 100L, 0, new[] { 1 }, new Action?[] { () => { } }, nowMs: 10000);
    long s2 = mgr.RegisterFloatMenu(2, 100L, 0, new[] { 2 }, new Action?[] { () => { } }, nowMs: 10001);
    long s3 = mgr.RegisterFloatMenu(2, 100L, 0, new[] { 3 }, new Action?[] { () => { } }, nowMs: 10002);
    long s4 = mgr.RegisterFloatMenu(2, 100L, 0, new[] { 4 }, new Action?[] { () => { } }, nowMs: 10003);
    Assert(!mgr.TryConsumeFloatMenu(2, new RemoteFloatMenuSelect(100L, s1, 0), 10004, out _, out _),
        "Oldest session above per-peer cap should be evicted");
    Assert(mgr.ActiveSessionCount == 3, $"Expected 3 active sessions for peer 2, got {mgr.ActiveSessionCount}");

    // Peer disconnect & Epoch change cleanup
    mgr.OnPeerDisconnected(2);
    Assert(mgr.ActiveSessionCount == 0, "OnPeerDisconnected should purge all pending sessions for peer 2");
    _ = s2; _ = s3; _ = s4;

    mgr.RegisterFloatMenu(1, 100L, 0, new[] { 5 }, new Action?[] { () => { } }, nowMs: 11000);
    mgr.BindHostEpoch(101L);
    Assert(mgr.ActiveSessionCount == 0, "BindHostEpoch must purge previous epoch sessions");
});

// 23. G3 ColonyStateActionKind.ThingCompScribe long component name + top-level XML diff round-trip
RunTest("G3_ThingCompScribe_ColonyStateAction_Codec", () =>
{
    string longCompType = "ProcessorFramework.DeeplyNestedNamespace.ForModCompat.CompProcessor_ExtendedCustom";
    string diffXml = "<RimCoopExposable rimcoop_removed=\"PF_emptyNow\"><PF_enabledProcesses /></RimCoopExposable>";
    string packed = longCompType + "\n" + diffXml;
    var act = new ColonyStateActionPayload(
        9001L, 0, 105, ColonyStateActionKind.ThingCompScribe, 6401, 2, "CompProcessor_ExtendedCustom", packed);
    byte[] raw = ColonyStateProtocol.EncodeColonyStateAction(act);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(raw, out var dec)
        && dec.Kind == ColonyStateActionKind.ThingCompScribe
        && dec.TargetId == 6401 && dec.IntParam == 2
        && dec.XmlPayload == packed,
        "ThingCompScribe ColonyStateAction round-trip mismatch");
});

// 24. U1 RemotePromptProtocol MapTarget & WorldTarget open/confirm codecs + bounds rejections
RunTest("U1_RemotePromptProtocol_MapAndWorldTarget_Codec", () =>
{
    var tpDto = new RemoteTargetingParamsDto(
        Flags: (1UL << 0) | (1UL << 2) | (1UL << 4) | (1UL << 28) | (1UL << 34),
        ThingCategory: 3,
        MapBoundsContractedBy: 4,
        TargetSpecificThingId: 8801,
        CasterPawnId: 299,
        OnlyTargetFactionIds: new[] { 12, 34 });
    var mapOpen = new RemoteMapTargetOpen(9001L, 101L, 0, new[] { 299, 300 }, tpDto);
    byte[] moRaw = RemotePromptProtocol.EncodeMapTargetOpen(mapOpen);
    Assert(RemotePromptProtocol.TryPeekKind(moRaw, out var moKind) && moKind == RemotePromptKind.MapTargetOpen,
        "TryPeekKind MapTargetOpen failed");
    Assert(RemotePromptProtocol.TryDecodeMapTargetOpen(moRaw, out var moDec) && moDec != null
        && moDec.HostEpoch == 9001L && moDec.PromptSessionId == 101L && moDec.MapId == 0
        && moDec.TargetThingIds.SequenceEqual(new[] { 299, 300 })
        && moDec.Params.Flags == tpDto.Flags
        && moDec.Params.ThingCategory == 3
        && moDec.Params.MapBoundsContractedBy == 4
        && moDec.Params.TargetSpecificThingId == 8801
        && moDec.Params.CasterPawnId == 299
        && moDec.Params.OnlyTargetFactionIds.SequenceEqual(new[] { 12, 34 }),
        "MapTargetOpen round-trip mismatch");

    var mapConfirm = new RemoteMapTargetConfirm(9001L, 101L, 118, 134, 7002);
    byte[] mcRaw = RemotePromptProtocol.EncodeMapTargetConfirm(mapConfirm);
    Assert(mcRaw.Length == 30 && RemotePromptProtocol.TryDecodeMapTargetConfirm(mcRaw, out var mcDec)
        && mcDec.PromptSessionId == 101L && mcDec.CellX == 118 && mcDec.CellZ == 134 && mcDec.TargetThingId == 7002,
        "MapTargetConfirm round-trip mismatch");

    var worldOpen = new RemoteWorldTargetOpen(9001L, 102L, 0, new[] { 9201 }, CanTargetTiles: true,
        CloseWorldTabWhenFinished: true, OriginTileId: 63496, OriginLayerId: 1, ShowCancelButton: true);
    byte[] woRaw = RemotePromptProtocol.EncodeWorldTargetOpen(worldOpen);
    Assert(RemotePromptProtocol.TryPeekKind(woRaw, out var woKind) && woKind == RemotePromptKind.WorldTargetOpen,
        "TryPeekKind WorldTargetOpen failed");
    Assert(RemotePromptProtocol.TryDecodeWorldTargetOpen(woRaw, out var woDec) && woDec != null
        && woDec.PromptSessionId == 102L && woDec.CanTargetTiles && woDec.CloseWorldTabWhenFinished
        && woDec.OriginTileId == 63496 && woDec.OriginLayerId == 1 && woDec.ShowCancelButton,
        "WorldTargetOpen round-trip mismatch");

    var worldConfirm = new RemoteWorldTargetConfirm(9001L, 102L, 64012, 1, 55);
    byte[] wcRaw = RemotePromptProtocol.EncodeWorldTargetConfirm(worldConfirm);
    Assert(wcRaw.Length == 30 && RemotePromptProtocol.TryDecodeWorldTargetConfirm(wcRaw, out var wcDec)
        && wcDec.PromptSessionId == 102L && wcDec.TileId == 64012 && wcDec.LayerId == 1 && wcDec.WorldObjectId == 55,
        "WorldTargetConfirm round-trip mismatch");

    Assert(!RemotePromptProtocol.TryDecodeMapTargetOpen(moRaw.AsSpan(0, 12), out _), "Truncated MapTargetOpen must fail");
    Assert(!RemotePromptProtocol.TryDecodeMapTargetConfirm(new byte[20], out _), "Truncated MapTargetConfirm must fail");
    Assert(!RemotePromptProtocol.TryDecodeWorldTargetOpen(woRaw.AsSpan(0, 10), out _), "Truncated WorldTargetOpen must fail");
    Assert(!RemotePromptProtocol.TryDecodeWorldTargetConfirm(new byte[29], out _), "Truncated WorldTargetConfirm must fail");
});

// 25. U1 RemotePromptManager MapTarget & WorldTarget multi-step chaining, peer isolation & single-use security
RunTest("U1_RemotePromptManager_MapAndWorldTarget_Chaining_And_Security", () =>
{
    var mgr = new RemotePromptManager(maxPendingPerPeer: 4, sessionTtlMs: 5000);
    mgr.BindHostEpoch(200L);

    (int x1, int z1, int x2, int z2) recordedLine = default;
    long step2Sid = -1;

    // Simulate 2-step chained MapTarget -> MapTarget (e.g. Nivarian CompBomberAirStrike or VPE 2-step ability)
    long step1Sid = mgr.RegisterMapTarget(1, 200L, 0, new[] { 501 }, (cx1, cz1, _) =>
    {
        step2Sid = mgr.RegisterMapTarget(1, 200L, 0, new[] { 501 }, (cx2, cz2, _) =>
        {
            recordedLine = (cx1, cz1, cx2, cz2);
        }, nowMs: 1100);
    }, nowMs: 1000);

    // Wrong peer or wrong kind must NOT consume step 1
    Assert(!mgr.TryConsumeMapTarget(2, new RemoteMapTargetConfirm(200L, step1Sid, 10, 20, -1), 1050, out _, out _),
        "Peer 2 must not consume Peer 1 MapTarget");
    Assert(!mgr.TryConsumeWorldTarget(1, new RemoteWorldTargetConfirm(200L, step1Sid, 10, 0, -1), 1050, out _, out _),
        "WorldTarget reply must not consume MapTarget session");

    Assert(mgr.TryConsumeMapTarget(1, new RemoteMapTargetConfirm(200L, step1Sid, 15, 25, -1), 1080, out var t1, out var c1)
        && c1 != null && t1.TargetThingIds.SequenceEqual(new[] { 501 }),
        "Step 1 MapTarget consume failed");
    c1!(15, 25, -1);
    Assert(step2Sid > step1Sid, "Step 1 callback should have chained Step 2 MapTarget session");

    // Step 1 replay must fail
    Assert(!mgr.TryConsumeMapTarget(1, new RemoteMapTargetConfirm(200L, step1Sid, 15, 25, -1), 1085, out _, out _),
        "Replayed Step 1 MapTarget must fail");

    Assert(mgr.TryConsumeMapTarget(1, new RemoteMapTargetConfirm(200L, step2Sid, 45, 65, -1), 1150, out _, out var c2) && c2 != null,
        "Step 2 MapTarget consume failed");
    c2!(45, 65, -1);
    Assert(recordedLine == (15, 25, 45, 65), "2-step chained MapTarget coordinates mismatch");

    // Simulate WorldTarget -> FloatMenu chaining (e.g. CompLaunchable / Vehicle world arrival menu)
    long menuSid = -1;
    int launchedToTile = -1;
    long worldSid = mgr.RegisterWorldTarget(1, 200L, 0, new[] { 900 }, (tileId, _, _) =>
    {
        menuSid = mgr.RegisterFloatMenu(1, 200L, 0, new[] { 900 }, new Action?[]
        {
            () => launchedToTile = tileId
        }, nowMs: 2100);
    }, nowMs: 2000);

    Assert(mgr.TryConsumeWorldTarget(1, new RemoteWorldTargetConfirm(200L, worldSid, 33445, 0, -1), 2050, out _, out var cw) && cw != null,
        "WorldTarget consume failed");
    cw!(33445, 0, -1);
    Assert(menuSid > 0, "WorldTarget callback should have registered FloatMenu");
    Assert(mgr.TryConsumeFloatMenu(1, new RemoteFloatMenuSelect(200L, menuSid, 0), 2150, out _, out var cm) && cm != null,
        "Chained FloatMenu after WorldTarget consume failed");
    cm!();
    Assert(launchedToTile == 33445, "WorldTarget -> FloatMenu chain did not execute arrival callback");
});

// 26. U2/U3/U4 New Universal ColonyStateActionKind wire round-trips (54, 55, 56)
RunTest("U2_U3_U4_UniversalColonyStateKinds_Codec", () =>
{
    var sliderAct = new ColonyStateActionPayload(
        9001L, 0, 201, ColonyStateActionKind.UniversalGizmoSlider, 4100, 0,
        "Gizmo_SetFuelLevel", "RimWorld.Gizmo_SetFuelLevel\nTarget fuel level\n-100\n1117126656\n4100,4101");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(sliderAct), out var sDec)
        && sDec.Kind == ColonyStateActionKind.UniversalGizmoSlider && sDec.TargetId == 4100,
        "UniversalGizmoSlider ColonyStateAction round-trip mismatch");

    var colAct = new ColonyStateActionPayload(
        9001L, 0, 202, ColonyStateActionKind.UniversalPawnColumnCheckbox, 299, 1,
        "AnimalDig", "RimWorld.PawnColumnWorker_AnimalDig");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(colAct), out var cDec)
        && cDec.Kind == ColonyStateActionKind.UniversalPawnColumnCheckbox && cDec.IntParam == 1 && cDec.DefName == "AnimalDig",
        "UniversalPawnColumnCheckbox ColonyStateAction round-trip mismatch");

    var jobAct = new ColonyStateActionPayload(
        9001L, 0, 203, ColonyStateActionKind.UniversalOrderedJob, 305, 1,
        "Goto", "<RimCoopJob><job><def>Goto</def></job></RimCoopJob>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(jobAct), out var jDec)
        && jDec.Kind == ColonyStateActionKind.UniversalOrderedJob && jDec.TargetId == 305 && jDec.DefName == "Goto",
        "UniversalOrderedJob ColonyStateAction round-trip mismatch");

    var plantAct = new ColonyStateActionPayload(
        9001L, 0, 204, ColonyStateActionKind.PlantDefToGrow, 17, 1,
        "Plant_Rice", string.Empty);
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(plantAct), out var pDec)
        && pDec.Kind == ColonyStateActionKind.PlantDefToGrow && pDec.TargetId == 17 && pDec.IntParam == 1 && pDec.DefName == "Plant_Rice",
        "PlantDefToGrow ColonyStateAction round-trip mismatch");

    var globalAct = new ColonyStateActionPayload(
        9001L, -1, 205, ColonyStateActionKind.ModGlobalComponentScribe, 42, 3,
        "FakeOutpost", "FakeMod.FakeOutpost\n<RimCoopDiff><level>3</level></RimCoopDiff>");
    Assert(ColonyStateProtocol.TryDecodeColonyStateAction(ColonyStateProtocol.EncodeColonyStateAction(globalAct), out var gDec)
        && gDec.Kind == ColonyStateActionKind.ModGlobalComponentScribe && gDec.TargetId == 42 && gDec.IntParam == 3 && gDec.DefName == "FakeOutpost",
        "ModGlobalComponentScribe ColonyStateAction round-trip mismatch");
});

// 27. Round 3 W3-A1: ARCH-U19 ColorRelayDesignator IL classification & capture depth
RunTest("ArchU19_ColorRelayDesignator_ClassificationAndCapture", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var patchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches", throwOnError: true)!;
    var routerType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentRouter", throwOnError: true)!;

    var isColorRelay = patchesType.GetMethod("IsClientColorRelayDesignator", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    var runCapture = patchesType.GetMethod("RunClientColorRelayCapture", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    var isInsideProp = patchesType.GetProperty("IsInsideColorRelayCapture", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    object routerShared = routerType.GetProperty("Shared", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
    var nextSeqMethod = routerType.GetMethod("NextClientSequence", BindingFlags.Instance | BindingFlags.Public)!;
    var currentSeqProp = routerType.GetProperty("CurrentClientSequence", BindingFlags.Instance | BindingFlags.Public)!;

    bool Classify(Type desType)
    {
        var inst = (Designator)RuntimeHelpers.GetUninitializedObject(desType);
        return (bool)isColorRelay.Invoke(null, new object?[] { inst })!;
    }

    Assert(Classify(typeof(MockPaletteColorDesignator)), "Direct CompColorable.SetColor designator must classify true");
    Assert(Classify(typeof(MockInheritedColorDesignator)), "Inherited paint designator (like DubRoss.Designator_PaintWallTool) must classify true");
    Assert(Classify(typeof(MockHelperDisableColorDesignator)), "1-level private helper CompColorable.Disable designator must classify true");
    Assert(!Classify(typeof(MockSpawnerAndColorDesignator)), "Designator calling GenSpawn.Spawn must classify false");
    Assert(!Classify(typeof(MockVanillaPaintDesignator)), "Designator_Paint subclass must classify false");
    Assert(!Classify(typeof(MockPlainDesignator)), "Non-color designator must classify false");
    Assert(!(bool)isColorRelay.Invoke(null, new object?[] { null })!, "Null designator must classify false");

    // Capture scope + CurrentClientSequence delta + try/finally unwind safety
    Assert(!(bool)isInsideProp.GetValue(null)!, "Must not be inside color relay capture initially");
    int seq0 = (int)currentSeqProp.GetValue(routerShared)!;
    bool observedInside = false;
    bool emitted = (bool)runCapture.Invoke(null, new object[]
    {
        (Action)(() =>
        {
            observedInside = (bool)isInsideProp.GetValue(null)!;
            nextSeqMethod.Invoke(routerShared, null);
        })
    })!;
    int seq1 = (int)currentSeqProp.GetValue(routerShared)!;
    Assert(observedInside && emitted && seq1 == seq0 + 1, "Color relay capture must execute inside depth guard and detect sequence advance");
    Assert(!(bool)isInsideProp.GetValue(null)!, "Color relay depth must reset after capture");

    // No-op target (no CompColorable call -> sequence unchanged -> returns false)
    bool emittedNoOp = (bool)runCapture.Invoke(null, new object[] { (Action)(() => { }) })!;
    int seq2 = (int)currentSeqProp.GetValue(routerShared)!;
    Assert(!emittedNoOp && seq2 == seq1, "No-op capture must return false without advancing sequence");

    // Exception safety inside capture
    bool emittedOnThrow = (bool)runCapture.Invoke(null, new object[]
    {
        (Action)(() => throw new InvalidOperationException("simulated failure"))
    })!;
    Assert(!emittedOnThrow && !(bool)isInsideProp.GetValue(null)!, "Color relay depth must unwind cleanly on exception");

    // W3-A2: RegisterLocalOnlyFloatMenuPredicate + ShouldAllowLocalOnlyFloatMenu
    var regFloatPred = patchesType.GetMethod("RegisterLocalOnlyFloatMenuPredicate", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
    var allowFloat = patchesType.GetMethod("ShouldAllowLocalOnlyFloatMenu", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
    regFloatPred.Invoke(null, new object[] { (Func<FloatMenuOption, bool>)(opt => opt.Label == "__RimTalkMockLocal__") });
    var labelIntField = typeof(FloatMenuOption).GetField("labelInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var localOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
    labelIntField.SetValue(localOpt, "__RimTalkMockLocal__");
    var normalOpt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
    labelIntField.SetValue(normalOpt, "NormalWork");
    Assert((bool)allowFloat.Invoke(null, new object[] { localOpt })!, "Local-only FloatMenu predicate must match");
    Assert(!(bool)allowFloat.Invoke(null, new object[] { normalOpt })!, "Non-matching FloatMenuOption must not be allowed");
});

// 28. RimTalkCompatBridge PlayLog companion metadata, dialogue argument adapters, and persona result bounds
RunTest("RimTalk_WireCodecs_And_Bounds", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var bridgeType = rimCoopAsm.GetType("RimCoop.Commands.RimTalkCompatBridge", throwOnError: true)!;

    // Transport uses WorldEventSync and UniversalActionRelay rather than dedicated wire structs or channels.
    foreach (string removedType in new[]
    {
        "RimCoop.Commands.RimTalkUtteranceMessage",
        "RimCoop.Commands.RimTalkCustomDialogueMessage",
        "RimCoop.Commands.RimTalkPersonaMessage",
        "RimCoop.Commands.RimTalkSmartGenRequest",
        "RimCoop.Commands.RimTalkSmartGenResponse"
    })
    {
        Assert(rimCoopAsm.GetType(removedType, throwOnError: false) == null,
            $"Removed custom wire type {removedType} must not exist");
    }
    Assert(bridgeType.GetField("ChannelUtterance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
           bridgeType.GetField("ChannelCustomDialogue", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
           bridgeType.GetField("ChannelPersona", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
           bridgeType.GetField("ChannelPersonaSmartGenReq", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
           bridgeType.GetField("ChannelPersonaSmartGenResp", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
        "RimTalkCompatBridge must not define custom wire channels");

    // 1. PlayLog companion metadata pack/unpack (preserving pipe characters in text and enforcing bounds)
    var packMeta = bridgeType.GetMethod("PackPlayLogCompanionMeta", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    var unpackMeta = bridgeType.GetMethod("TryUnpackPlayLogCompanionMeta", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    string packed = (string)packMeta.Invoke(null, new object[] { 7, 3, 4, true, "你好|今天天气不错！" })!;
    object?[] unpackArgs = { packed, 0, 0, 0, false, null };
    Assert((bool)unpackMeta.Invoke(null, unpackArgs)!, "Unpack PlayLog companion metadata failed");
    Assert((int)unpackArgs[1]! == 7 && (int)unpackArgs[2]! == 3 && (int)unpackArgs[3]! == 4 &&
           (bool)unpackArgs[4]! && (string)unpackArgs[5]! == "你好|今天天气不错！",
        "PlayLog companion metadata round-trip mismatch");

    Assert(!(bool)unpackMeta.Invoke(null, new object?[] { "BAD|1|2|3|0|hi", 0, 0, 0, false, null })!,
        "Invalid companion prefix must be rejected");
    Assert(!(bool)unpackMeta.Invoke(null, new object?[] { "RT1|1|2|3|2|hi", 0, 0, 0, false, null })!,
        "Out-of-range directive flag must be rejected");
    Assert(!(bool)unpackMeta.Invoke(null, new object?[] { "RT1|1|2|3|0|", 0, 0, 0, false, null })!,
        "Empty companion text must be rejected");

    // 2. DispatchDialogue custom arg encoder/resolver (180 KiB image cap & text clamp)
    var relayValType = rimCoopAsm.GetType("RimCoop.Commands.RelayArgValue", throwOnError: true)!;
    var relayCodecType = rimCoopAsm.GetType("RimCoop.Commands.UniversalRelayCodec", throwOnError: true)!;
    var asyncRespType = rimCoopAsm.GetType("RimCoop.Commands.AsyncRpcResponseEnvelope", throwOnError: true)!;
    var fromString = relayValType.GetMethod("FromString", BindingFlags.Static | BindingFlags.Public)!;
    var fromFloat = relayValType.GetMethod("FromFloat", BindingFlags.Static | BindingFlags.Public)!;
    var fromList = relayValType.GetMethod("FromList", BindingFlags.Static | BindingFlags.Public)!;
    var kindProp = relayValType.GetProperty("Kind", BindingFlags.Instance | BindingFlags.Public)!;

    var encArg = bridgeType.GetMethod("EncodeDispatchDialogueArg", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    var resArg = bridgeType.GetMethod("TryResolveDispatchDialogueArg", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    string exact180KiB = new string('A', 180 * 1024);
    object?[] encExact = { 4, exact180KiB, null, 0 };
    Assert(!(bool)encArg.Invoke(null, encExact)!, "Exact 180 KiB image must pass through default string encoder");

    string over180KiB = new string('A', (180 * 1024) + 1);
    object?[] encOver = { 4, over180KiB, null, 0 };
    Assert((bool)encArg.Invoke(null, encOver)!, "Over-180 KiB image must be intercepted by custom encoder");
    Assert(encOver[2] != null && string.Equals(kindProp.GetValue(encOver[2])?.ToString(), "Null", StringComparison.Ordinal),
        "Over-180 KiB image must fall back to null (text-only)");

    object?[] resExact = { 4, fromString.Invoke(null, new object?[] { exact180KiB }), typeof(string), 0, null };
    Assert((bool)resArg.Invoke(null, resExact)!, "Exact 180 KiB image must resolve cleanly");
    Assert(string.Equals(resExact[4] as string, exact180KiB, StringComparison.Ordinal),
        "Exact 180 KiB image content mismatch");

    object?[] resOver = { 4, fromString.Invoke(null, new object?[] { over180KiB }), typeof(string), 0, null };
    Assert((bool)resArg.Invoke(null, resOver)!, "Over-180 KiB image decode must safely resolve to null");
    Assert(resOver[4] == null, "Host resolver must strip >180 KiB image attachment");

    // 3. Async GeneratePersona result value codec & chattiness [0,1] bounds
    var encPersona = bridgeType.GetMethod("EncodePersonalityDataValues", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    var decPersona = bridgeType.GetMethod("TryDecodePersonalityDataValues", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    object encodedVal = encPersona.Invoke(null, new object?[] { "沉稳寡言的机械师", 0.35f })!;
    object respEnv = Activator.CreateInstance(asyncRespType, 42, true, encodedVal)!;
    var encodeAsyncResp = relayCodecType.GetMethod("EncodeAsyncResponse", BindingFlags.Static | BindingFlags.Public)!;
    byte[] respWire = (byte[])encodeAsyncResp.Invoke(null, new[] { respEnv })!;
    Assert(UniversalRelayCodec.TryDecodeAsyncResponse(respWire, out var respDec) &&
           respDec.RequestId == 42 && respDec.Success &&
           respDec.Result.Kind == RelayArgKind.List && respDec.Result.Items is { Length: 2 } &&
           respDec.Result.Items[0].StrA == "沉稳寡言的机械师" &&
           MathF.Abs((float)respDec.Result.Items[1].DoubleVal - 0.35f) < 1e-5f,
        "AsyncRpcResponseEnvelope carrying personality values must round-trip");

    object?[] decArgs = { encodedVal, null, 0f };
    Assert((bool)decPersona.Invoke(null, decArgs)!, "Decode personality values failed");
    Assert((string)decArgs[1]! == "沉稳寡言的机械师" && MathF.Abs((float)decArgs[2]! - 0.35f) < 1e-5f,
        "Personality values round-trip mismatch");

    Array badItems = Array.CreateInstance(relayValType, 2);
    badItems.SetValue(fromString.Invoke(null, new object?[] { "test" }), 0);
    badItems.SetValue(fromFloat.Invoke(null, new object?[] { 1.5f }), 1);
    object badChatVal = fromList.Invoke(null, new object?[] { "System.Object", badItems })!;
    Assert(!(bool)decPersona.Invoke(null, new object?[] { badChatVal, null, 0f })!,
        "Out-of-range chattiness (>1.0) must be rejected");
});

// 29. Live QA fix (#57/#58): Empty blueprint sandbox opening local window or changing SelectedDesignator stays local
RunTest("ArchU18b_EmptyBlueprintSandbox_LocalWindowOrDesignatorSwitch_StaysLocal", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var patchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches", throwOnError: true)!;
    var shouldTreatHandled = patchesType.GetMethod(
        "ShouldTreatEmptyBlueprintSandboxAsHandled",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    var desA = (Designator)RuntimeHelpers.GetUninitializedObject(typeof(MockPlainDesignator));
    var desB = (Designator)RuntimeHelpers.GetUninitializedObject(typeof(MockPaletteColorDesignator));

    // Case 1: 0 blueprints, 0 plans, 0 temp map artifacts, local window opened (e.g. Dialog_NameBlueprint) -> handled locally (true)
    Assert((bool)shouldTreatHandled.Invoke(null, new object?[] { 0, 0, 0, 0, 1, 2, desA, desA })!,
        "Opening local window with 0 map changes must be treated as handled locally");

    // Case 2: 0 blueprints, 0 plans, 0 temp map artifacts, SelectedDesignator changed -> handled locally (true)
    Assert((bool)shouldTreatHandled.Invoke(null, new object?[] { 0, 0, 0, 0, 1, 1, desA, desB })!,
        "Switching SelectedDesignator with 0 map changes must be treated as handled locally");

    // Case 3: 0 blueprints, 0 plans, no window opened and no SelectedDesignator change -> NOT handled (false, fallback allowed)
    Assert(!(bool)shouldTreatHandled.Invoke(null, new object?[] { 0, 0, 0, 0, 1, 1, desA, desA })!,
        "No map change and no local UI/selection change must return false");

    // Case 4: Temp map artifacts were created/destroyed (e.g. unconvertible blueprint) even if window opened -> NOT short-circuited
    Assert(!(bool)shouldTreatHandled.Invoke(null, new object?[] { 0, 0, 1, 0, 1, 2, desA, desA })!,
        "Non-empty temp blueprint artifacts must not hit empty-sandbox UI shortcut");
});

RunTest("ArchU18b_InvokeWithFallbackGuiEvent_NullEventCurrentGuard", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var patchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches")
        ?? throw new InvalidOperationException("UniversalIntentPatches not found");
    var invokeWithEvent = patchesType.GetMethod("InvokeWithFallbackGuiEvent", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("InvokeWithFallbackGuiEvent not found");

    var prevEvent = Event.current;
    try
    {
        // Case 1: Outside IMGUI pass (Event.current == null), accessing Event.current.shift (Blueprints.Designator_Blueprint) must not NRE
        Event.current = null!;
        bool observedNonNull = false;
        bool observedShift = true;
        invokeWithEvent.Invoke(null, new object[]
        {
            new Action(() =>
            {
                observedNonNull = Event.current != null;
                observedShift = Event.current!.shift;
            })
        });
        Assert(observedNonNull && !observedShift, "Fallback Event.current must prevent NullReferenceException on Event.current.shift");
        Assert(Event.current == null, "Injected fallback Event.current must be cleaned up back to null in finally");

        // Case 2: Inside real IMGUI pass (Event.current != null), existing Event instance & modifiers must be preserved
        var realGuiEvent = new Event { shift = true };
        Event.current = realGuiEvent;
        bool shiftPreserved = false;
        invokeWithEvent.Invoke(null, new object[]
        {
            new Action(() =>
            {
                shiftPreserved = ReferenceEquals(Event.current, realGuiEvent) && Event.current.shift;
            })
        });
        Assert(shiftPreserved && ReferenceEquals(Event.current, realGuiEvent),
            "Existing non-null Event.current must be preserved untouched");
    }
    finally
    {
        Event.current = prevEvent!;
    }
});

RunTest("FixC12_GravEngineInspectMultiplayerSilentAndCommandRitualLocal", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var mirrorPatchesType = rimCoopAsm.GetType("RimCoop.Sync.MirrorSyncPatches", throwOnError: true)!;
    var shouldSuppress = mirrorPatchesType.GetMethod(
        "ShouldSuppressGravEngineModalOnInspect",
        BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException("ShouldSuppressGravEngineModalOnInspect not found");

    // 1. Active multiplayer Host + DEV godMode ("DEV: Inspect now" in Item 33): suppress modal Dialog_NodeTree, 0 letter
    object?[] argsGodMode = { true, 1, false, false, false, true, false };
    bool suppressedGod = (bool)shouldSuppress.Invoke(null, argsGodMode)!;
    Assert(suppressedGod && !(bool)argsGodMode[6]!,
        "Multiplayer Host in godMode must suppress blocking Dialog_NodeTree without emitting letter");

    // 2. Active multiplayer Host + normal colonist inspection (godMode=false): suppress modal Dialog_NodeTree, emit synced letter
    object?[] argsNormal = { true, 2, false, false, false, false, false };
    bool suppressedNormal = (bool)shouldSuppress.Invoke(null, argsNormal)!;
    Assert(suppressedNormal && (bool)argsNormal[6]!,
        "Multiplayer Host normal inspection must suppress blocking Dialog_NodeTree and emit synced LetterStack letter");

    // 3. Single-player or Host with 0 peers: preserve vanilla modal Dialog_NodeTree behavior
    object?[] argsSinglePlayer = { false, 0, false, false, false, false, false };
    Assert(!(bool)shouldSuppress.Invoke(null, argsSinglePlayer)!,
        "Single-player must not alter Building_GravEngine.Inspect silent flag");
    object?[] argsNoPeers = { true, 0, false, false, false, false, false };
    Assert(!(bool)shouldSuppress.Invoke(null, argsNoPeers)!,
        "Host with 0 authenticated peers must not alter Building_GravEngine.Inspect silent flag");

    // 4. Already-inspected or explicitly silent calls must not re-emit letters
    object?[] argsAlreadyInspected = { true, 1, false, false, true, false, false };
    Assert(!(bool)shouldSuppress.Invoke(null, argsAlreadyInspected)!,
        "Already-inspected GravEngine must not emit duplicate letter");

    var inspectTarget = typeof(Building_GravEngine).GetMethod(nameof(Building_GravEngine.Inspect), BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null);
    var inspectPrefix = mirrorPatchesType.GetMethod("Building_GravEngine_Inspect_Prefix", BindingFlags.NonPublic | BindingFlags.Static);
    var inspectPostfix = mirrorPatchesType.GetMethod("Building_GravEngine_Inspect_Postfix", BindingFlags.NonPublic | BindingFlags.Static);
    Assert(inspectTarget != null && inspectPrefix != null && inspectPostfix != null,
        "Building_GravEngine.Inspect Prefix and Postfix hooks must both resolve cleanly");

    // 5. Command_Ritual (Ideology rituals + Odyssey Precept_GravshipLaunch Launch...) runs locally on Mirror Client
    var intentPatchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches", throwOnError: true)!;
    var isDirectLocal = intentPatchesType.GetMethod("IsDirectLocalClientCommand", BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException("IsDirectLocalClientCommand not found");

    var ritualCmd = (Command)RuntimeHelpers.GetUninitializedObject(typeof(Command_Ritual));
    var abilityCmd = (Command)RuntimeHelpers.GetUninitializedObject(typeof(Command_Ability));
    var actionCmd = (Command)RuntimeHelpers.GetUninitializedObject(typeof(Command_Action));

    Assert((bool)isDirectLocal.Invoke(null, new object?[] { ritualCmd })!,
        "Command_Ritual (including Odyssey Launch...) must execute locally on Mirror Client without Host GizmoInvoke round-trip");
    Assert((bool)isDirectLocal.Invoke(null, new object?[] { abilityCmd })!,
        "Command_Ability must continue executing locally on Mirror Client");
    Assert(!(bool)isDirectLocal.Invoke(null, new object?[] { actionCmd })!,
        "Generic Command_Action must not be blanket-whitelisted as direct local command");
});

// 32. FIX-C15: VehicleCaravan formation metadata codec & custom WorldObject pather movement detection
RunTest("FixC15_VehicleCaravanMetaCodecAndCustomWorldPatherMoving", () =>
{
    var asm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var caravanSyncType = asm.GetType("RimCoop.Commands.ColonyDialogAndCaravanSync", throwOnError: true)!;
    var packMethod = caravanSyncType.GetMethod("PackVehicleFormationMeta", BindingFlags.Public | BindingFlags.Static)!;
    var unpackMethod = caravanSyncType.GetMethod("TryUnpackVehicleFormationMeta", BindingFlags.Public | BindingFlags.Static)!;

    string packed = (string)packMethod.Invoke(
        null,
        new object?[] { new IntVec3(120, 0, 145), new IntVec3(249, 0, 130), "901:36926:driver,902:36926:passenger" })!;
    Assert(packed == "120,145;249,130|901:36926:driver,902:36926:passenger", $"Unexpected packed meta: {packed}");

    object?[] unpackArgs = { packed, null, null, null };
    bool ok = (bool)unpackMethod.Invoke(null, unpackArgs)!;
    var mp = (IntVec3)unpackArgs[1]!;
    var ex = (IntVec3)unpackArgs[2]!;
    var seats = (System.Collections.IList)unpackArgs[3]!;
    Assert(ok && mp.x == 120 && mp.z == 145 && ex.x == 249 && ex.z == 130 && seats.Count == 2,
        "Unpacked VehicleCaravan formation meta mismatch");

    // Invalid coordinates + empty seats round-trip
    string packedInvalid = (string)packMethod.Invoke(
        null,
        new object?[] { IntVec3.Invalid, IntVec3.Invalid, string.Empty })!;
    object?[] invalidArgs = { packedInvalid, null, null, null };
    bool okInv = (bool)unpackMethod.Invoke(null, invalidArgs)!;
    Assert(okInv && !((IntVec3)invalidArgs[1]!).IsValid && !((IntVec3)invalidArgs[2]!).IsValid && ((System.Collections.IList)invalidArgs[3]!).Count == 0,
        "Invalid IntVec3 round-trip mismatch");

    // HostSyncPublisher.IsWorldObjectMoving custom vehiclePather & traveledPct detection
    var hostPubType = asm.GetType("RimCoop.Sync.HostSyncPublisher", throwOnError: true)!;
    var isMovingMethod = hostPubType.GetMethod("IsWorldObjectMoving", BindingFlags.Public | BindingFlags.Static)!;

    var mockCaravan = (RimWorld.Planet.Caravan)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MockVehicleCaravanWorldObject));
    // Simulate real VehicleCaravan where unused base Caravan.pather initializes moving=true while vehiclePather.Moving==false
    mockCaravan.pather = new RimWorld.Planet.Caravan_PathFollower(mockCaravan);
    typeof(RimWorld.Planet.WorldObject).GetField("spawnedIndex", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mockCaravan, 0);
    var patherField = typeof(MockVehicleCaravanWorldObject).GetField("vehiclePather", BindingFlags.Instance | BindingFlags.Public)!;
    var customPather = new MockCustomVehiclePather { Moving = false };
    patherField.SetValue(mockCaravan, customPather);

    Assert(!(bool)isMovingMethod.Invoke(null, new object?[] { mockCaravan })!,
        "Idle MockVehicleCaravanWorldObject must not report moving even when unused base Caravan.pather defaults moving=true");
    customPather.Moving = true;
    Assert((bool)isMovingMethod.Invoke(null, new object?[] { mockCaravan })!,
        "Active MockVehicleCaravanWorldObject with vehiclePather.Moving==true must report moving");

    var mockShuttle = (RimWorld.Planet.WorldObject)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MockCustomShuttleWorldObject));
    var pctField = typeof(MockCustomShuttleWorldObject).GetField("traveledPct", BindingFlags.Instance | BindingFlags.NonPublic)!;
    pctField.SetValue(mockShuttle, 0.42f);
    Assert((bool)isMovingMethod.Invoke(null, new object?[] { mockShuttle })!,
        "Custom WorldObject with 0 < traveledPct < 1 must report moving");
});

// 33. FIX-C17: Designator_Build state (entDef/stuffDef/placingRot) preserved when Priority.First cancels and third-party Postfix runs
RunTest("FixC17_DesignatorBuildStatePreservedAcrossThirdPartyPostfix", () =>
{
    var rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    var harmonyAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony")
        ?? rimCoopAsm.GetReferencedAssemblies()
            .Select(n => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == n.Name))
            .FirstOrDefault(a => a?.GetName().Name == "0Harmony")
        ?? throw new InvalidOperationException("0Harmony assembly not loaded");

    var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
    var intentPatchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches", throwOnError: true)!;
    var bootstrapType = rimCoopAsm.GetType("RimCoop.Mirror.MirrorWorldBootstrap", throwOnError: true)!;

    var singlePrefixMethod = intentPatchesType.GetMethod("Designator_DesignateSingleCell_Prefix", BindingFlags.NonPublic | BindingFlags.Static)!;
    var multiPrefixMethod = intentPatchesType.GetMethod("Designator_DesignateMultiCell_Prefix", BindingFlags.NonPublic | BindingFlags.Static)!;
    var restorePostfixMethod = intentPatchesType.GetMethod("Designator_RestoreState_Postfix", BindingFlags.NonPublic | BindingFlags.Static)!;
    var activeMirrorGameField = bootstrapType.GetField("_activeMirrorGame", BindingFlags.NonPublic | BindingFlags.Static)!;

    string harmonyId = $"RimCoop.Test.FixC17.{Guid.NewGuid():N}";
    object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;
    var patchMethod = harmonyType.GetMethod("Patch", new[]
    {
        typeof(MethodBase),
        harmonyMethodType,
        harmonyMethodType,
        harmonyMethodType,
        harmonyMethodType
    })!;
    var unpatchAllMethod = harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!;

    object MakeHm(MethodInfo m, int? prio = null)
    {
        var hm = Activator.CreateInstance(harmonyMethodType, m)!;
        if (prio.HasValue)
            harmonyMethodType.GetField("priority", BindingFlags.Public | BindingFlags.Instance)!.SetValue(hm, prio.Value);
        return hm;
    }

    var prevGame = Current.Game;
    var prevMirrorRef = activeMirrorGameField.GetValue(null);
    MockNanameDesignatorBuild.ResetCounters();
    try
    {
        var dummyGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        Current.Game = dummyGame;
        activeMirrorGameField.SetValue(null, new System.WeakReference<Game>(dummyGame));

        var singleTarget = typeof(MockNanameDesignatorBuild).GetMethod(nameof(MockNanameDesignatorBuild.DesignateSingleCell), new[] { typeof(IntVec3) })!;
        var multiTarget = typeof(MockNanameDesignatorBuild).GetMethod(nameof(MockNanameDesignatorBuild.DesignateMultiCell), new[] { typeof(IEnumerable<IntVec3>) })!;
        var thirdPrefix = typeof(MockNanameDesignatorBuild).GetMethod(nameof(MockNanameDesignatorBuild.NanameStylePrefix), BindingFlags.Public | BindingFlags.Static)!;
        var thirdPostfix = typeof(MockNanameDesignatorBuild).GetMethod(nameof(MockNanameDesignatorBuild.NanameStylePostfix), BindingFlags.Public | BindingFlags.Static)!;

        // First=800, Normal=400, Last=0 (mirrors real runtime registration order + priority)
        var placingGetter = typeof(Designator_Build).GetProperty(nameof(Designator_Build.PlacingDef))!.GetMethod!;
        var fallback = intentPatchesType.GetMethod("Build_PlacingDef_Postfix", BindingFlags.NonPublic | BindingFlags.Static)!;
        patchMethod.Invoke(harmony, new object?[] { placingGetter, null, MakeHm(fallback), null, null });
        patchMethod.Invoke(harmony, new object?[] { singleTarget, MakeHm(singlePrefixMethod, 800), null, null, MakeHm(restorePostfixMethod, 0) });
        patchMethod.Invoke(harmony, new object?[] { singleTarget, MakeHm(thirdPrefix), MakeHm(thirdPostfix), null, null });
        patchMethod.Invoke(harmony, new object?[] { multiTarget, MakeHm(multiPrefixMethod, 800), null, null, MakeHm(restorePostfixMethod, 0) });
        patchMethod.Invoke(harmony, new object?[] { multiTarget, MakeHm(thirdPrefix), MakeHm(thirdPostfix), null, null });

        var benchDef = new ThingDef { defName = "MockSimpleResearchBench" };
        var stuffDef = new ThingDef { defName = "MockWoodLog" };
        var designator = (MockNanameDesignatorBuild)RuntimeHelpers.GetUninitializedObject(typeof(MockNanameDesignatorBuild));
        typeof(Designator_Build).GetField("entDef", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(designator, benchDef);
        typeof(Designator_Build).GetField("stuffDef", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(designator, stuffDef);
        typeof(Designator_Place).GetField("placingRot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(designator, Rot4.East);

        designator.DesignateSingleCell(new IntVec3(10, 0, 10));
        Assert(MockNanameDesignatorBuild.OriginalCalls == 0,
            "Mirror intercept must block original DesignateSingleCell");
        Assert(MockNanameDesignatorBuild.ThirdPartyPrefixCalls == 0,
            "Priority.First Prefix must skip lower-priority third-party Prefix");
        Assert(MockNanameDesignatorBuild.ThirdPartyPostfixNullClobberCount == 1,
            "Third-party Postfix must actually run with null __state to exercise the NanameFloors regression");
        Assert(ReferenceEquals(MockNanameDesignatorBuild.ObservedAfterClear, benchDef),
            "A later build postfix must see the original definition before the final restore");
        Assert(ReferenceEquals(designator.PlacingDef, benchDef) && ReferenceEquals(designator.StuffDef, stuffDef) &&
               (Rot4)typeof(Designator_Place).GetField("placingRot", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(designator)! == Rot4.East,
            "Priority.Last Postfix must restore entDef, stuffDef, and placingRot after NanameFloors Postfix nulls entDef on DesignateSingleCell");

        designator.DesignateMultiCell(new[] { new IntVec3(11, 0, 11) });
        Assert(MockNanameDesignatorBuild.OriginalCalls == 0 &&
               MockNanameDesignatorBuild.ThirdPartyPostfixNullClobberCount == 2 &&
               ReferenceEquals(designator.PlacingDef, benchDef) &&
               ReferenceEquals(designator.StuffDef, stuffDef),
            "Finalizer must restore entDef and stuffDef on DesignateMultiCell");
        typeof(Designator_Build).GetField("entDef", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(designator, null);
        Assert(designator.PlacingDef == null, "Definition fallback escaped the forwarded build operation");
    }
    finally
    {
        unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });
        activeMirrorGameField.SetValue(null, prevMirrorRef);
        Current.Game = prevGame;
    }
});

// PLAY-01a: GizmoInvokePayload supports SelectedZoneId with empty SelectedThingIds + legacy wire compatibility
RunTest("Play01_GizmoZoneSelection_CodecAndBounds", () =>
{
    var zoneGizmo = new GizmoInvokePayload(
        HostEpoch: 901L,
        MapId: 0,
        Sequence: 12,
        SelectedThingIds: Array.Empty<int>(),
        GizmoTypeName: "Verse.Command_Toggle",
        GizmoLabel: "Allow sowing",
        GizmoOrder: 0f,
        HasTarget: false,
        TargetCellX: 0,
        TargetCellZ: 0,
        TargetThingId: -1,
        SelectedZoneId: 42);
    byte[] raw = UniversalIntentProtocol.EncodeGizmo(zoneGizmo);
    Assert(UniversalIntentProtocol.TryDecodeGizmo(raw, out var dec), "Zone Gizmo decode failed");
    Assert(dec.SelectedThingIds.Length == 0 && dec.SelectedZoneId == 42 && dec.GizmoLabel == "Allow sowing",
        "Zone Gizmo fields mismatch");

    // Legacy wire frame without trailing 4-byte SelectedZoneId still decodes when SelectedThingIds is non-empty
    var thingGizmo = new GizmoInvokePayload(901L, 0, 13, new[] { 77 }, "Verse.Command_Action", "Cancel", 0f, false, 0, 0, -1);
    byte[] thingRaw = UniversalIntentProtocol.EncodeGizmo(thingGizmo);
    Assert(UniversalIntentProtocol.TryDecodeGizmo(thingRaw.AsSpan(0, thingRaw.Length - 4), out var legacyDec)
        && legacyDec.SelectedThingIds.SequenceEqual(new[] { 77 }) && legacyDec.SelectedZoneId == -1,
        "Legacy Gizmo wire frame without SelectedZoneId must still decode");

    // Empty SelectedThingIds with SelectedZoneId == -1 must be rejected
    bool threw = false;
    try
    {
        UniversalIntentProtocol.EncodeGizmo(new GizmoInvokePayload(901L, 0, 14, Array.Empty<int>(), "Verse.Command_Action", "Cancel", 0f, false, 0, 0, -1, SelectedZoneId: -1));
    }
    catch (ArgumentOutOfRangeException)
    {
        threw = true;
    }
    Assert(threw, "EncodeGizmo must reject empty SelectedThingIds when SelectedZoneId < 0");
});

// PLAY-01b: BuildCopyCommandUtility commands stay local on Mirror Client; generic commands forward to Host
RunTest("Play01_BuildCopyCommand_IsDirectLocalClientCommand", () =>
{
    Assembly rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    Type patchesType = rimCoopAsm.GetType("RimCoop.Commands.UniversalIntentPatches", throwOnError: true)!;
    MethodInfo isDirectMethod = patchesType.GetMethod("IsDirectLocalClientCommand", BindingFlags.Public | BindingFlags.Static)!;
    MethodInfo isBuildCopyMethod = patchesType.GetMethod("IsBuildCopyCommand", BindingFlags.Public | BindingFlags.Static)!;

    var buildCopyAction = new Command_Action
    {
        defaultLabel = "Build copy",
        action = BuildCopyCommandUtility.ClearCache
    };
    var normalAction = new Command_Action
    {
        defaultLabel = "Cancel",
        action = () => { }
    };

    Assert((bool)isBuildCopyMethod.Invoke(null, new object?[] { buildCopyAction })!,
        "Command_Action bound to BuildCopyCommandUtility must be recognized as BuildCopyCommand");
    Assert((bool)isDirectMethod.Invoke(null, new object?[] { buildCopyAction })!,
        "BuildCopyCommand must be allowed locally on Mirror Client");
    Assert(!(bool)isBuildCopyMethod.Invoke(null, new object?[] { normalAction })!,
        "Regular Command_Action must not be misclassified as BuildCopyCommand");
    Assert(!(bool)isDirectMethod.Invoke(null, new object?[] { normalAction })!,
        "Regular Command_Action must still forward to Host");
});

// PLAY-01c: NativeUniversalExecutors.MatchCommand handles exact, dynamic normalized labels, custom subclasses, and ambiguity guard
RunTest("Play01_MatchCommand_DynamicLabels_And_AmbiguityGuard", () =>
{
    Assembly rimCoopAsm = RimCoopRuntimeLoader.LoadRimCoopAssembly();
    Type execType = rimCoopAsm.GetType("RimCoop.Commands.NativeUniversalExecutors", throwOnError: true)!;
    MethodInfo matchMethod = execType.GetMethod("MatchCommand", BindingFlags.NonPublic | BindingFlags.Static)!;

    var cancelCmd = new Command_Action { defaultLabel = "Cancel", Order = -100f };
    var reloadCmd = new Command_Action { defaultLabel = "Reload (13/20)", Order = 5f };
    var shieldCmd = new Command_Action { defaultLabel = "Shield: 85%", Order = 6f };
    var otherCmd = new Command_Action { defaultLabel = "Deconstruct", Order = 0f };
    var plantCmd = new MockCustomPlantCommand { defaultLabel = "Corn", Order = -30f };
    var gizmos = new Gizmo?[] { cancelCmd, reloadCmd, shieldCmd, otherCmd, plantCmd };

    // Tier 1: Exact label match
    var m1 = (Command?)matchMethod.Invoke(null, new object?[] { gizmos, typeof(Command_Action).FullName!, "Cancel", -100f });
    Assert(ReferenceEquals(m1, cancelCmd), "Tier 1 exact match failed for Cancel");

    // Tier 2: Dynamic parenthesized counter & colon-numeric suffix
    var m2 = (Command?)matchMethod.Invoke(null, new object?[] { gizmos, typeof(Command_Action).FullName!, "Reload (12/20)", 5f });
    Assert(ReferenceEquals(m2, reloadCmd), "Tier 2 dynamic normalized match failed for Reload (12/20) -> Reload (13/20)");

    var m3 = (Command?)matchMethod.Invoke(null, new object?[] { gizmos, typeof(Command_Action).FullName!, "Shield: 84%", 6f });
    Assert(ReferenceEquals(m3, shieldCmd), "Tier 2 dynamic normalized match failed for Shield: 84% -> Shield: 85%");

    // Tier 3: Unique custom Command subclass whose entire label changed
    var m4 = (Command?)matchMethod.Invoke(null, new object?[] { gizmos, typeof(MockCustomPlantCommand).FullName!, "Rice", -30f });
    Assert(ReferenceEquals(m4, plantCmd), "Tier 3 unique custom Command subclass fallback failed");

    // Ambiguity / no-match guard for generic Command_Action
    var m5 = (Command?)matchMethod.Invoke(null, new object?[] { gizmos, typeof(Command_Action).FullName!, "NonExistent", 0f });
    Assert(m5 == null, "Generic Command_Action must not falsely match unrelated command at same Order");
});

Console.WriteLine($"CommandChecks: {passed}/{passed + failed} passed.");
return failed == 0 ? 0 : 1;

file static class RimCoopRuntimeLoader
{
    private static Assembly? _rimCoopAsm;

    public static Assembly LoadRimCoopAssembly()
    {
        if (_rimCoopAsm != null) return _rimCoopAsm;

        string repoRoot = FindRepoRoot();
        string rimCoopDll = Path.Combine(repoRoot, "1.7", "Assemblies", "RimCoop.dll");
        if (!File.Exists(rimCoopDll))
            throw new FileNotFoundException("RimCoop.dll not found; build Source/RimCoop.csproj first.", rimCoopDll);

        string? rimWorldDir = Environment.GetEnvironmentVariable("RimWorldDir");
        if (string.IsNullOrWhiteSpace(rimWorldDir))
            rimWorldDir = @"D:\Steam\steamapps\common\RimWorld";

        string harmonyDll = @"D:\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll";
        var ctx = new IsolatedContext(rimWorldDir, harmonyDll);
        _rimCoopAsm = ctx.LoadFromAssemblyPath(rimCoopDll);
        return _rimCoopAsm;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Source", "RimCoop.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate RimCoop repository root.");
    }

    private sealed class IsolatedContext(string rimWorldDir, string harmonyDll) : AssemblyLoadContext("RimCoopCommandChecks", isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? name = assemblyName.Name;
            if (string.IsNullOrEmpty(name)) return null;

            // Share core RimWorld/Unity types with CommandChecks default ALC so test Designator subclasses match typeof(Designator)
            if (name is "Assembly-CSharp" or "RimWorld" or "UnityStubs")
                return null;

            if (name == "0Harmony" && File.Exists(harmonyDll))
                return LoadFromAssemblyPath(harmonyDll);

            string candidate = Path.Combine(rimWorldDir, name + ".dll");
            if (File.Exists(candidate))
                return LoadFromAssemblyPath(candidate);

            return null;
        }
    }
}

file class MockPaletteColorDesignator : Designator
{
    public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;

    public override void DesignateThing(Thing t)
    {
        t?.TryGetComp<CompColorable>()?.SetColor(Color.cyan);
    }
}

file class MockInheritedColorDesignator : MockPaletteColorDesignator
{
}

file class MockHelperDisableColorDesignator : Designator
{
    public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;

    public override void DesignateSingleCell(IntVec3 c)
    {
        DisableHelper(null);
    }

    private void DisableHelper(Thing? t)
    {
        t?.TryGetComp<CompColorable>()?.Disable();
    }
}

file class MockSpawnerAndColorDesignator : Designator
{
    public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;

    public override void DesignateThing(Thing t)
    {
        t?.TryGetComp<CompColorable>()?.SetColor(Color.red);
        GenSpawn.Spawn(t!, IntVec3.Zero, null!);
    }
}

file class MockVanillaPaintDesignator : Designator_Paint
{
    protected override Texture2D IconTopTex => null!;
    public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;
    protected override int NumHighlightedCells() => 0;
    public override void DesignateThing(Thing t) => t?.TryGetComp<CompColorable>()?.SetColor(Color.white);
}

file class MockPlainDesignator : Designator
{
    public override AcceptanceReport CanDesignateCell(IntVec3 loc) => true;

    public override void DesignateThing(Thing t)
    {
        _ = t?.thingIDNumber;
    }
}

file sealed class MockCustomVehiclePather
{
    public bool Moving { get; set; }
}

file sealed class MockVehicleCaravanWorldObject : RimWorld.Planet.Caravan
{
    public MockCustomVehiclePather? vehiclePather = null;
}

file sealed class MockCustomShuttleWorldObject : RimWorld.Planet.WorldObject
{
    private float traveledPct = 0f;
    public float ReadPct() => traveledPct;
}

file sealed class MockNanameDesignatorBuild : Designator_Build
{
    public static int OriginalCalls;
    public static int ThirdPartyPrefixCalls;
    public static int ThirdPartyPostfixNullClobberCount;
    public static BuildableDef? ObservedAfterClear;

    public MockNanameDesignatorBuild() : base(new ThingDef()) { }

    public static void ResetCounters()
    {
        OriginalCalls = 0;
        ThirdPartyPrefixCalls = 0;
        ThirdPartyPostfixNullClobberCount = 0;
        ObservedAfterClear = null;
    }

    public override void DesignateSingleCell(IntVec3 c)
    {
        OriginalCalls++;
    }

    public override void DesignateMultiCell(IEnumerable<IntVec3> cells)
    {
        OriginalCalls++;
    }

    public static void NanameStylePrefix(ref BuildableDef? ___entDef, ref BuildableDef? __state)
    {
        ThirdPartyPrefixCalls++;
        __state = ___entDef;
    }

    public static void NanameStylePostfix(Designator_Build __instance, ref BuildableDef? ___entDef, BuildableDef? __state)
    {
        if (__state == null)
            ThirdPartyPostfixNullClobberCount++;
        ___entDef = __state;
        ObservedAfterClear = __instance.PlacingDef;
    }
}

file sealed class MockCustomPlantCommand : Command
{
    public override void ProcessInput(Event ev) { }
}
