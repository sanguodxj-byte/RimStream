using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

int passed = 0;
int failed = 0;

typeof(Prefs).GetField("data", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, new PrefsData());

int interactionIndex = Array.IndexOf(args, "--interaction-six");
if (interactionIndex >= 0)
{
    InteractionSixChecks.Run(RunTest);
    if (interactionIndex + 1 < args.Length && !args[interactionIndex + 1].StartsWith('-'))
        InteractionSixChecks.Native(args[interactionIndex + 1], RunTest);
    Console.WriteLine($"UniversalChecks summary: {passed} passed, {failed} failed.");
    Environment.ExitCode = failed == 0 && passed > 0 ? 0 : 1;
    return;
}

int workshopIndex = Array.IndexOf(args, "--workshop");
if (workshopIndex >= 0)
{
    WorkshopChecks.Run(args[workshopIndex+1],RunTest);
    Console.WriteLine($"UniversalChecks summary: {passed} passed, {failed} failed.");
    Environment.ExitCode = failed == 0 ? 0 : 1;
    return;
}

if (args.Contains("--contracts"))
{
    BehaviorContracts.Run(RunTest);
    Console.WriteLine($"UniversalChecks summary: {passed} passed, {failed} failed.");
    Environment.ExitCode = failed > 0 || passed == 0 ? 1 : 0;
    return;
}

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
        Console.WriteLine($"[FAIL] {name}: {ex}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
}

static Thing MakeSyntheticThing(int id, int stackCount)
{
    var t = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
    t.thingIDNumber = id;
    t.stackCount = stackCount;
    return t;
}

static TransferableOneWay MakeTransferable(int countToTransfer, params Thing[] stacks)
{
    var tow = (TransferableOneWay)RuntimeHelpers.GetUninitializedObject(typeof(TransferableOneWay));
    tow.things = new List<Thing>(stacks);
    var countField = typeof(TransferableOneWay).GetField("countToTransfer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    if (countField != null)
    {
        countField.SetValue(tow, countToTransfer);
    }
    else
    {
        tow.AdjustTo(countToTransfer);
    }
    return tow;
}

// ==================== Suite 1: UniversalTransferableRelay ====================

RunTest("Transferable_PackAndParse_MultiStackSplit", () =>
{
    var t1 = MakeSyntheticThing(1001, 50);
    var t2 = MakeSyntheticThing(1002, 40);
    var t3 = MakeSyntheticThing(1003, 10);

    var towMulti = MakeTransferable(70, t1, t2); // 50 from t1 + 20 from t2
    var towZero = MakeTransferable(0, t3);
    var towNegative = MakeTransferable(-3, MakeSyntheticThing(1004, 15));
    var towEmpty = MakeTransferable(5);

    var list = new List<TransferableOneWay> { null!, towZero, towMulti, towNegative, towEmpty };
    string packed = UniversalTransferableRelay.PackTransferables(list);
    Assert(packed == "1001:50;1002:20", $"Expected multi-stack split '1001:50;1002:20', got '{packed}'");

    var parsed = UniversalTransferableRelay.ParseEntries(packed);
    Assert(parsed.Count == 2, $"Expected 2 parsed entries, got {parsed.Count}");
    Assert(parsed[0] == (1001, 50) && parsed[1] == (1002, 20), "Parsed tuples mismatch");

    bool threw = false;
    try
    {
        UniversalTransferableRelay.AppendSelectedTransferables(null!, list);
    }
    catch (ArgumentNullException)
    {
        threw = true;
    }
    Assert(threw, "AppendSelectedTransferables(null, ...) must throw ArgumentNullException");
});

RunTest("Transferable_ParseEntries_MalformedAndBoundaries", () =>
{
    Assert(UniversalTransferableRelay.ParseEntries("").Count == 0, "Empty string should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries(null!).Count == 0, "Null string should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries(";;").Count == 0, "Semicolons only should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries("abc").Count == 0, "Missing colon should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries(":5").Count == 0, "Missing id should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries("10:").Count == 0, "Missing count should return empty list");
    Assert(UniversalTransferableRelay.ParseEntries("10:0").Count == 0, "Zero count should be rejected");
    Assert(UniversalTransferableRelay.ParseEntries("10:-2").Count == 0, "Negative count should be rejected");
    Assert(UniversalTransferableRelay.ParseEntries("10:xyz").Count == 0, "Non-integer count should be rejected");

    var mixed = UniversalTransferableRelay.ParseEntries("bad;101:3;102:0;:9;103:7;104:-1;");
    Assert(mixed.Count == 2 && mixed[0] == (101, 3) && mixed[1] == (103, 7), "Mixed valid/malformed entries mismatch");
});

RunTest("Transferable_TilePair_RoundTripAndInvalid", () =>
{
    var a = new PlanetTile(421, 0);
    var b = new PlanetTile(987, 0);
    string packed = UniversalTransferableRelay.PackTilePair(a, b);
    Assert(packed == "421,0,987,0", $"Unexpected packed tile pair: {packed}");
    Assert(UniversalTransferableRelay.TryUnpackTilePair(packed, out var ua, out var ub), "Valid pair must unpack");
    Assert(ua.Valid && ua.tileId == 421 && ub.Valid && ub.tileId == 987, "Unpacked tile ids mismatch");

    string mixedPacked = UniversalTransferableRelay.PackTilePair(a, PlanetTile.Invalid);
    Assert(UniversalTransferableRelay.TryUnpackTilePair(mixedPacked, out var ma, out var mb), "Mixed valid/invalid must unpack");
    Assert(ma.Valid && ma.tileId == 421 && !mb.Valid, "Mixed valid/invalid unpack mismatch");

    string bothInvalid = UniversalTransferableRelay.PackTilePair(PlanetTile.Invalid, PlanetTile.Invalid);
    Assert(UniversalTransferableRelay.TryUnpackTilePair(bothInvalid, out var ia, out var ib), "Both invalid must unpack cleanly");
    Assert(!ia.Valid && !ib.Valid, "Both invalid should remain invalid");

    Assert(!UniversalTransferableRelay.TryUnpackTilePair("", out _, out _), "Empty header must fail");
    Assert(!UniversalTransferableRelay.TryUnpackTilePair("1,0,2", out _, out _), "Short header must fail");
    Assert(!UniversalTransferableRelay.TryUnpackTilePair("x,0,1,0", out _, out _), "Non-numeric header must fail");
});

// ==================== Suite 2: UniversalConfigDialogRelay ====================

RunTest("ConfigDialog_HandlerOrder_And_Idempotency", () =>
{
    UniversalConfigDialogRelay.ResetForTest();
    try
    {
        bool threwKey = false;
        try { UniversalConfigDialogRelay.RegisterCloseHandler("   ", (_, _) => true); }
        catch (ArgumentException) { threwKey = true; }
        Assert(threwKey, "Blank key must throw ArgumentException");

        bool threwNull = false;
        try { UniversalConfigDialogRelay.RegisterCloseHandler("k1", null!); }
        catch (ArgumentNullException) { threwNull = true; }
        Assert(threwNull, "Null handler must throw ArgumentNullException");

        var trace = new List<string>();
        UniversalConfigDialogRelay.RegisterCloseHandler("h1", (_, _) => { trace.Add("h1"); return false; });
        UniversalConfigDialogRelay.RegisterCloseHandler("h2", (_, _) => { trace.Add("h2-first"); return true; });
        UniversalConfigDialogRelay.RegisterCloseHandler("h2", (_, _) => { trace.Add("h2-dup"); return true; }); // duplicate key ignored
        UniversalConfigDialogRelay.RegisterCloseHandler("h3", (_, _) => { trace.Add("h3"); return true; });

        var win = (Window)RuntimeHelpers.GetUninitializedObject(typeof(FakeConfigWindow));
        bool handled = UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true);
        Assert(handled, "Dispatch should return true when h2 handles");
        Assert(trace.SequenceEqual(new[] { "h1", "h2-first" }), "Expected h1 then h2-first, stopping before h3");

        trace.Clear();
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            bool blocked = UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true);
            Assert(!blocked && trace.Count == 0, "Remote apply must suppress close dispatch");
        });
    }
    finally
    {
        UniversalConfigDialogRelay.ResetForTest();
    }
});

RunTest("ConfigDialog_RegisterExposable_HashDedup_And_Mutation", () =>
{
    UniversalConfigDialogRelay.ResetForTest();
    try
    {
        var emissions = new List<(bool isClient, int mapId, ColonyStateActionKind kind, string defName, string xml)>();
        UniversalConfigDialogRelay.TestEmitOverride = (isClient, mapId, kind, _, _, defName, xml) =>
            emissions.Add((isClient, mapId, kind, defName, xml));

        UniversalConfigDialogRelay.RegisterExposable<FakeConfigWindow>("fake-config", w =>
            (7, w.Data, ColonyStateActionKind.AutoSlaughterScribe, "FakePolicy"));

        var data = new FakeConfigData { Level = 3, Label = "alpha" };
        var win = (FakeConfigWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeConfigWindow));
        win.Data = data;

        var otherWin = (OtherDummyWindow)RuntimeHelpers.GetUninitializedObject(typeof(OtherDummyWindow));
        Assert(!UniversalConfigDialogRelay.DispatchWindowCloseForTest(otherWin, isClient: true), "Unmatched window must return false");
        Assert(emissions.Count == 0, "Unmatched window must emit nothing");

        var nullDataWin = (FakeConfigWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeConfigWindow));
        nullDataWin.Data = null;
        Assert(UniversalConfigDialogRelay.DispatchWindowCloseForTest(nullDataWin, isClient: true), "Null target window still consumes handler");
        Assert(emissions.Count == 0, "Null target must emit nothing");

        Assert(UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true), "First valid close handled");
        Assert(emissions.Count == 1, "First valid close must emit 1 packet");
        Assert(emissions[0].isClient && emissions[0].mapId == 7 && emissions[0].defName == "FakePolicy", "Emission metadata mismatch");
        Assert(emissions[0].xml.Contains("<level>3</level>") && emissions[0].xml.Contains("alpha"), "Serialized XML missing values");

        // Second identical close -> FNV-1a dedup skips emit
        Assert(UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true), "Duplicate close handled");
        Assert(emissions.Count == 1, "Unchanged config close must be deduplicated");

        // Mutate state -> emits new packet
        data.Level = 9;
        data.Label = "beta";
        Assert(UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true), "Mutated close handled");
        Assert(emissions.Count == 2, "Mutated config must emit new packet");
        Assert(emissions[1].xml.Contains("<level>9</level>") && emissions[1].xml.Contains("beta"), "Updated XML missing values");

        // Mutate again while IsApplyingRemote = true -> suppressed
        data.Level = 99;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            Assert(!UniversalConfigDialogRelay.DispatchWindowCloseForTest(win, isClient: true), "Remote apply must return false");
        });
        Assert(emissions.Count == 2, "Remote apply must emit nothing");
    }
    finally
    {
        UniversalConfigDialogRelay.ResetForTest();
    }
});

// ==================== Suite 3: UniversalRitualPayload ====================

RunTest("RitualPayload_RoleMap_And_IntList_EdgeCases", () =>
{
    var entries = new List<KeyValuePair<string, IEnumerable<Pawn>>>
    {
        new("", new[] { (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn)) }),
        new("emptyList", Array.Empty<Pawn>()),
        new("leader", new Pawn[] { MakeFakePawn(10), null!, MakeFakePawn(11) }),
        new("moralist", new[] { MakeFakePawn(12) }),
    };
    var sb = new StringBuilder();
    UniversalRitualPayload.AppendRoleMap(sb, entries);
    string raw = sb.ToString();
    Assert(raw == "leader:10,11;moralist:12", $"Unexpected AppendRoleMap output: '{raw}'");

    var parsedRoles = UniversalRitualPayload.ParseRoleMap("nosep;:1,2;r:;r:abc;ok:1,bad,2;" + raw);
    Assert(parsedRoles.Count == 3, $"Expected 3 valid roles, got {parsedRoles.Count}");
    Assert(parsedRoles["ok"].SequenceEqual(new[] { 1, 2 }), "Role 'ok' parse mismatch");
    Assert(parsedRoles["leader"].SequenceEqual(new[] { 10, 11 }), "Role 'leader' parse mismatch");
    Assert(parsedRoles["moralist"].SequenceEqual(new[] { 12 }), "Role 'moralist' parse mismatch");

    var pawnSb = new StringBuilder();
    UniversalRitualPayload.AppendPawnIds(pawnSb, new[] { MakeFakePawn(20), MakeFakePawn(21) });
    Assert(pawnSb.ToString() == "20,21", "AppendPawnIds mismatch");
    Assert(UniversalRitualPayload.ParseIntList("").Count == 0, "Empty int list must be empty");
    Assert(UniversalRitualPayload.ParseIntList("5,bad,8,").SequenceEqual(new[] { 5, 8 }), "ParseIntList mixed mismatch");
});

RunTest("RitualPayload_TryUnpackRitual_And_PsychicRitual", () =>
{
    string packed = "-1,12,34,77|leader:10,11;moralist:12|20,21|LeaderRole";
    Assert(UniversalRitualPayload.TryUnpackRitual(packed, null!, out var target, out int orgId, out var roles, out var spectators, out string roleChange),
        "Valid ritual must unpack");
    Assert(!target.HasThing && target.Cell == new IntVec3(12, 0, 34), "Target cell mismatch");
    Assert(orgId == 77, "Organizer ID mismatch");
    Assert(roles["leader"].SequenceEqual(new[] { 10, 11 }) && roles["moralist"].SequenceEqual(new[] { 12 }), "Roles mismatch");
    Assert(spectators.SequenceEqual(new[] { 20, 21 }), "Spectators mismatch");
    Assert(roleChange == "LeaderRole", "RoleChange defName mismatch");

    // Empty spectators and empty roleChange
    Assert(UniversalRitualPayload.TryUnpackRitual("-1,1,2,3|leader:9||", null!, out _, out int org2, out var r2, out var sp2, out string rc2),
        "Ritual with empty spectators and roleChange must unpack");
    Assert(org2 == 3 && r2["leader"].SequenceEqual(new[] { 9 }) && sp2.Count == 0 && rc2 == string.Empty, "Minimal ritual mismatch");

    // Psychic ritual
    string psy = "-1,5,9|invoker:100;chanter:101,102";
    Assert(UniversalRitualPayload.TryUnpackPsychicRitual(psy, null!, out var psyTarget, out var psyRoles), "Valid psychic ritual must unpack");
    Assert(!psyTarget.HasThing && psyTarget.Cell == new IntVec3(5, 0, 9), "Psychic target cell mismatch");
    Assert(psyRoles["invoker"].SequenceEqual(new[] { 100 }) && psyRoles["chanter"].SequenceEqual(new[] { 101, 102 }), "Psychic roles mismatch");

    // Malformed rejections
    Assert(!UniversalRitualPayload.TryUnpackRitual("", null!, out _, out _, out _, out _, out _), "Empty ritual rejected");
    Assert(!UniversalRitualPayload.TryUnpackRitual("-1,1,2,3|only2", null!, out _, out _, out _, out _, out _), "Short ritual rejected");
    Assert(!UniversalRitualPayload.TryUnpackRitual("x,1,2,3|a:1||", null!, out _, out _, out _, out _, out _), "Non-numeric ritual header rejected");
    Assert(!UniversalRitualPayload.TryUnpackPsychicRitual("", null!, out _, out _), "Empty psychic ritual rejected");
    Assert(!UniversalRitualPayload.TryUnpackPsychicRitual("-1,5,9", null!, out _, out _), "Short psychic ritual rejected");
    Assert(!UniversalRitualPayload.TryUnpackPsychicRitual("-1,x,9|a:1", null!, out _, out _), "Bad header psychic ritual rejected");
});

// ==================== Suite 4: UniversalActionRelay ====================

RunTest("ActionRelay_Register_And_AttributeDiscovery", () =>
{
    int before = UniversalActionRelay.RegisteredCount;
    int added = UniversalActionRelay.RegisterAssemblyAttributes(typeof(SyntheticRelayTarget).Assembly);
    Assert(added >= 2, $"Expected >=2 [RimCoopSync] methods discovered, got {added}");
    Assert(UniversalActionRelay.RegisteredCount == before + added, "RegisteredCount increment mismatch");

    // Duplicate registration returns false
    Assert(!UniversalActionRelay.Register(typeof(SyntheticRelayTarget), nameof(SyntheticRelayTarget.StaticBroadcastOp)),
        "Duplicate Register must return false");

    // Missing method returns false cleanly
    Assert(!UniversalActionRelay.Register(typeof(SyntheticRelayTarget), "DoesNotExist"),
        "Missing method Register must return false");
});

RunTest("ActionRelay_ValueEncodeDecode_RoundTrip", () =>
{
    int mapId = -1;
    void CheckRoundTrip<T>(T value, Func<T?, T?, bool>? equals = null, Type? expectedType = null)
    {
        Assert(UniversalActionRelay.TryEncodeValue(value, out var encoded, ref mapId), $"Encode failed for {typeof(T).Name}");
        var env = new RelayCallEnvelope("TestMethod", RelayMode.HostAndBroadcast, RelayArgValue.NullValue, new[] { encoded });
        string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
        Assert(UniversalRelayCodec.TryDecodeEnvelopeFromBase64(b64, out var decEnv) && decEnv.Args.Length == 1, $"Envelope roundtrip failed for {typeof(T).Name}");
        Assert(UniversalActionRelay.TryDecodeValue(decEnv.Args[0], expectedType ?? typeof(T), mapId, out object? raw), $"Decode failed for {typeof(T).Name}");
        T? decoded = raw == null ? default : (T)raw;
        bool ok = equals != null ? equals(value, decoded) : EqualityComparer<T>.Default.Equals(value, decoded);
        Assert(ok, $"Value mismatch after round-trip for {typeof(T).Name}: expected={value}, got={decoded}");
    }

    CheckRoundTrip<string?>(null);
    CheckRoundTrip(true);
    CheckRoundTrip(-42);
    CheckRoundTrip(9876543210123L);
    CheckRoundTrip(3.5f, (a, b) => Math.Abs(a - b) < 0.0001f);
    CheckRoundTrip(-123.456789);
    CheckRoundTrip("hello_rimcoop");
    CheckRoundTrip(SyntheticMode.Omega);
    CheckRoundTrip(SyntheticMode.Omega, expectedType: typeof(Enum));
    CheckRoundTrip(new IntVec3(12, 0, -45));
    CheckRoundTrip(Rot4.West);
    CheckRoundTrip(new Color(0.25f, 0.5f, 0.75f, 0.9f),
        (a, b) => Math.Abs(a.r - b.r) < 0.001f && Math.Abs(a.g - b.g) < 0.001f && Math.Abs(a.b - b.b) < 0.001f && Math.Abs(a.a - b.a) < 0.001f);
    CheckRoundTrip(new ColorInt(10, 20, 30, 255));
    CheckRoundTrip(new FloatRange(1.25f, 8.75f));
    CheckRoundTrip(new PlanetTile(333, 0), (a, b) => a.tileId == b.tileId);
    CheckRoundTrip(LocalTargetInfo.Invalid);
    CheckRoundTrip(new LocalTargetInfo(new IntVec3(7, 0, 19)));
    CheckRoundTrip(GlobalTargetInfo.Invalid);
    CheckRoundTrip(new GlobalTargetInfo(new PlanetTile(88, 0)), (a, b) => a.Tile.tileId == b.Tile.tileId);
    CheckRoundTrip(new List<int> { 1, 2, 3, -9 }, (a, b) => a != null && b != null && a.SequenceEqual(b));
    CheckRoundTrip(new List<int> { 7, 8 }, (a, b) => a != null && b != null && a.SequenceEqual(b), expectedType: typeof(System.Collections.IList));
    CheckRoundTrip(new List<string> { "x", "y" }, (a, b) => a != null && b != null && a.SequenceEqual(b));
    CheckRoundTrip(new List<IntVec3> { new(1, 0, 2), new(3, 0, 4) }, (a, b) => a != null && b != null && a.SequenceEqual(b));
    CheckRoundTrip(new FakeConfigData { Level = 42, Label = "scribe-arg" },
        (a, b) => a != null && b != null && a.Level == b.Level && a.Label == b.Label);
    CheckRoundTrip(new FakeConfigData { Level = 77, Label = "poly-arg" },
        (a, b) => a != null && b != null && a.Level == b.Level && a.Label == b.Label,
        expectedType: typeof(IExposable));
});

RunTest("ActionRelay_TryApplyAction_HostVsClient_And_CustomTarget", () =>
{
    UniversalActionRelay.RegisterAssemblyAttributes(typeof(SyntheticRelayTarget).Assembly);

    // 1. HostAndBroadcast method runs on BOTH Host and Client
    var mBroadcast = typeof(SyntheticRelayTarget).GetMethod(nameof(SyntheticRelayTarget.StaticBroadcastOp), BindingFlags.Public | BindingFlags.Static)!;
    string keyBroadcast = UniversalRelayCodec.BuildMethodKey(mBroadcast);
    var envBroadcast = new RelayCallEnvelope(keyBroadcast, RelayMode.HostAndBroadcast, RelayArgValue.NullValue,
        new[] { RelayArgValue.FromInt32(15), RelayArgValue.FromString("hi") });
    var actBroadcast = new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostAndBroadcast, "",
        UniversalRelayCodec.EncodeEnvelopeToBase64(envBroadcast));

    SyntheticRelayTarget.BroadcastCalls.Clear();
    Assert(UniversalActionRelay.TryApplyAction(actBroadcast, isHost: true), "Host must apply HostAndBroadcast");
    Assert(UniversalActionRelay.TryApplyAction(actBroadcast, isHost: false), "Client must apply HostAndBroadcast");
    Assert(SyntheticRelayTarget.BroadcastCalls.Count == 2 &&
           SyntheticRelayTarget.BroadcastCalls[0] == (15, "hi") &&
           SyntheticRelayTarget.BroadcastCalls[1] == (15, "hi"),
        "HostAndBroadcast invocation trace mismatch");

    // 2. HostOnly method runs ONLY on Host, Client returns true without invoking
    var mHostOnly = typeof(SyntheticRelayTarget).GetMethod(nameof(SyntheticRelayTarget.StaticHostOnlyOp), BindingFlags.Public | BindingFlags.Static)!;
    string keyHostOnly = UniversalRelayCodec.BuildMethodKey(mHostOnly);
    var envHostOnly = new RelayCallEnvelope(keyHostOnly, RelayMode.HostOnly, RelayArgValue.NullValue,
        new[] { RelayArgValue.FromBool(true) });
    var actHostOnly = new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostOnly, "",
        UniversalRelayCodec.EncodeEnvelopeToBase64(envHostOnly));

    SyntheticRelayTarget.HostOnlyCalls = 0;
    Assert(UniversalActionRelay.TryApplyAction(actHostOnly, isHost: false), "Client must accept HostOnly cleanly without running");
    Assert(SyntheticRelayTarget.HostOnlyCalls == 0, "Client must NOT execute HostOnly method");
    Assert(UniversalActionRelay.TryApplyAction(actHostOnly, isHost: true), "Host must execute HostOnly method");
    Assert(SyntheticRelayTarget.HostOnlyCalls == 1, "Host should have executed HostOnly once");

    // 3. Instance method with custom target encoder/resolver
    var customStore = new Dictionary<int, SyntheticInstanceObj>
    {
        [77] = new SyntheticInstanceObj { Id = 77, Value = "init" }
    };
    var instMethod = typeof(SyntheticInstanceObj).GetMethod(nameof(SyntheticInstanceObj.SetValue), BindingFlags.Public | BindingFlags.Instance)!;
    UniversalActionRelay.Register(
        instMethod,
        RelayMode.HostAndBroadcast,
        obj => RelayArgValue.FromInt32(((SyntheticInstanceObj)obj!).Id),
        val => customStore.TryGetValue(val.IntA, out var hit) ? hit : null);

    var envInst = new RelayCallEnvelope(
        UniversalRelayCodec.BuildMethodKey(instMethod),
        RelayMode.HostAndBroadcast,
        RelayArgValue.FromInt32(77),
        new[] { RelayArgValue.FromString("updated") });
    var actInst = new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.UniversalMethodRelay, 0, 1, "",
        UniversalRelayCodec.EncodeEnvelopeToBase64(envInst));
    Assert(UniversalActionRelay.TryApplyAction(actInst, isHost: true), "Custom-target instance invoke must succeed");
    Assert(customStore[77].Value == "updated", "Custom target object should be mutated");

    // 4. Malformed rejections
    Assert(!UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.WorkPriority, 0, 0, "", ""), true), "Wrong kind rejected");
    Assert(!UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalMethodRelay, 0, 0, "", "!!!not-base64!!!"), true), "Bad base64 rejected");
    var envUnknown = new RelayCallEnvelope("Missing.Type::Missing", RelayMode.HostAndBroadcast, RelayArgValue.NullValue, Array.Empty<RelayArgValue>());
    Assert(!UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalMethodRelay, 0, 0, "",
        UniversalRelayCodec.EncodeEnvelopeToBase64(envUnknown)), true), "Unknown method key rejected");
    var envBadArity = new RelayCallEnvelope(keyBroadcast, RelayMode.HostAndBroadcast, RelayArgValue.NullValue, Array.Empty<RelayArgValue>());
    Assert(!UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalMethodRelay, 0, 0, "",
        UniversalRelayCodec.EncodeEnvelopeToBase64(envBadArity)), true), "Wrong arg count rejected");
});

RunTest("ActionRelay_RealHarmonyPatch_PassthroughAndRemoteBypass", () =>
{
    var harmony = new Harmony("RimCoop.UniversalChecks.Relay");
    UniversalActionRelay.Initialize(harmony);
    UniversalActionRelay.RegisterAssemblyAttributes(typeof(SyntheticRelayTarget).Assembly);

    SyntheticRelayTarget.BroadcastCalls.Clear();
    // Neither mirror client nor broadcasting host -> passthrough executes original method
    SyntheticRelayTarget.StaticBroadcastOp(55, "local");
    Assert(SyntheticRelayTarget.BroadcastCalls.Count == 1 && SyntheticRelayTarget.BroadcastCalls[0] == (55, "local"),
        "Offline passthrough via Harmony-patched method failed");

    // IsApplyingRemote == true -> passthrough executes original method cleanly
    MirrorSyncRuntime.RunAsRemoteApply(() =>
    {
        SyntheticRelayTarget.StaticBroadcastOp(66, "remote");
        Assert(SyntheticRelayTarget.BroadcastCalls.Count == 2 && SyntheticRelayTarget.BroadcastCalls[1] == (66, "remote"),
            "IsApplyingRemote passthrough via Harmony-patched method failed");
    });
});

// ==================== Suite 5: UniversalFilterRelay ====================

RunTest("FilterRelay_ReflectionFieldDiscovery_And_TryApplyRejections", () =>
{
    var tryFindMethod = typeof(UniversalFilterRelay).GetMethod("TryFindFilterField", BindingFlags.NonPublic | BindingFlags.Static)!;
    var readMethod = typeof(UniversalFilterRelay).GetMethod("ReadFilterField", BindingFlags.NonPublic | BindingFlags.Static)!;
    Assert(tryFindMethod != null && readMethod != null, "UniversalFilterRelay private helpers missing");

    var privateBaseFilter = (ThingFilter)RuntimeHelpers.GetUninitializedObject(typeof(ThingFilter));
    var ownFilter = (ThingFilter)RuntimeHelpers.GetUninitializedObject(typeof(ThingFilter));
    var storageFilter = (ThingFilter)RuntimeHelpers.GetUninitializedObject(typeof(ThingFilter));
    var unrelatedFilter = (ThingFilter)RuntimeHelpers.GetUninitializedObject(typeof(ThingFilter));
    var storage = (StorageSettings)RuntimeHelpers.GetUninitializedObject(typeof(StorageSettings));
    storage.filter = storageFilter;

    var obj = new FakeFilterDerived(privateBaseFilter)
    {
        OwnFilter = ownFilter,
        OwnedStorage = storage
    };

    // Direct ThingFilter field
    object?[] args1 = [obj, ownFilter, null];
    Assert((bool)tryFindMethod!.Invoke(null, args1)!, "Should discover OwnFilter");
    Assert((string)args1[2]! == nameof(FakeFilterDerived.OwnFilter), "OwnFilter field name mismatch");
    Assert(ReferenceEquals(readMethod!.Invoke(null, [obj, (string)args1[2]!]), ownFilter), "ReadFilterField OwnFilter ref mismatch");

    // Inherited private ThingFilter field
    object?[] args2 = [obj, privateBaseFilter, null];
    Assert((bool)tryFindMethod.Invoke(null, args2)!, "Should discover inherited private ThingFilter");
    Assert(ReferenceEquals(readMethod.Invoke(null, [obj, (string)args2[2]!]), privateBaseFilter), "ReadFilterField private base ref mismatch");

    // StorageSettings.filter wrapper field
    object?[] args3 = [obj, storageFilter, null];
    Assert((bool)tryFindMethod.Invoke(null, args3)!, "Should discover StorageSettings.filter field");
    Assert(ReferenceEquals(readMethod.Invoke(null, [obj, (string)args3[2]!]), storageFilter), "ReadFilterField StorageSettings ref mismatch");

    // Unrelated ThingFilter must not match
    object?[] args4 = [obj, unrelatedFilter, null];
    Assert(!(bool)tryFindMethod.Invoke(null, args4)!, "Unrelated ThingFilter must return false");

    // TryApplyAction boundary rejections
    Assert(!UniversalFilterRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.WorkPriority, 1, 0, "ZoneStore", "<x/>")),
        "Wrong kind must reject");
    Assert(!UniversalFilterRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalFilterSync, 1, 0, "", "<x/>")),
        "Empty DefName must reject");
    Assert(!UniversalFilterRelay.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalFilterSync, 1, 0, "ZoneStore", "")),
        "Empty XmlPayload must reject");
    Assert(!UniversalFilterRelay.TryApplyAction(new ColonyStateActionPayload(1, 999, 0, ColonyStateActionKind.UniversalFilterSync, 1, 0, "ZoneStore", "<x/>")),
        "Unknown MapId must reject cleanly");
});

// ==================== Suite 6: GenericITabCompSync ====================

RunTest("GenericITabCompSync_PayloadCodec_And_ExclusionPolicy", () =>
{
    string packed = GenericITabCompSync.EncodeThingCompXmlPayload("RimWorld.CompRefuelable", "<RimCoopScribe><targetFuelLevel>35</targetFuelLevel></RimCoopScribe>");
    Assert(GenericITabCompSync.TryDecodeThingCompXmlPayload(packed, out string compType, out string diffXml), "Valid payload must decode");
    Assert(compType == "RimWorld.CompRefuelable" && diffXml.Contains("<targetFuelLevel>35</targetFuelLevel>"), "Decoded ThingComp payload mismatch");

    Assert(!GenericITabCompSync.TryDecodeThingCompXmlPayload("", out _, out _), "Empty rejected");
    Assert(!GenericITabCompSync.TryDecodeThingCompXmlPayload("NoNewline", out _, out _), "Missing newline rejected");
    Assert(!GenericITabCompSync.TryDecodeThingCompXmlPayload("\n<xml/>", out _, out _), "Empty comp type rejected");
    Assert(!GenericITabCompSync.TryDecodeThingCompXmlPayload("CompA\n   ", out _, out _), "Whitespace xml rejected");

    var isExcluded = typeof(GenericITabCompSync).GetMethod("IsExcludedITabType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
    Assert(isExcluded != null, "IsExcludedITabType missing");
    Assert((bool)isExcluded!.Invoke(null, [typeof(ITab_Storage)])!, "ITab_Storage must be excluded");
    Assert((bool)isExcluded.Invoke(null, [typeof(ITab_Bills)])!, "ITab_Bills must be excluded");
    Assert((bool)isExcluded.Invoke(null, [typeof(ITab_Pawn_Gear)])!, "ITab_Pawn_Gear must be excluded");
    Assert((bool)isExcluded.Invoke(null, [typeof(ITab_PenAnimals)])!, "ITab_PenAnimals (subclass of ITab_PenBase) must be excluded");
    Assert((bool)isExcluded.Invoke(null, [typeof(ITab_ContentsTransporter)])!, "ITab_ContentsTransporter (subclass of ITab_ContentsBase) must be excluded");
    Assert(!(bool)isExcluded.Invoke(null, [typeof(FakeModBuildingITab)])!, "Arbitrary Mod ITab subclass must NOT be excluded");

    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.WorkPriority, 1, 0, "", packed), true), "Wrong kind rejected");
    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.ThingCompScribe, 1, 0, "", packed), true), "Negative MapId rejected");
    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.ThingCompScribe, -1, 0, "", packed), true), "Negative TargetId rejected");
    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.ThingCompScribe, 1, -1, "", packed), true), "Negative CompIndex rejected");
    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.ThingCompScribe, 1, 0, "", "bad"), true), "Bad payload rejected");
});

// ==================== Suite 7: U1–U6 Universal Layer Extensions ====================

RunTest("U1_TargetingParameters_BitPacking_RoundTrip", () =>
{
    var src = new TargetingParameters
    {
        canTargetLocations = true,
        canTargetSelf = false,
        canTargetPawns = true,
        canTargetFires = true,
        canTargetBuildings = false,
        canTargetItems = true,
        canTargetAnimals = false,
        canTargetHumans = true,
        canTargetMechs = true,
        canTargetPlants = false,
        canTargetSubhumans = true,
        canTargetEntities = true,
        onlyTargetFlammables = true,
        mustBeSelectable = true,
        neverTargetDoors = true,
        neverTargetIncapacitated = false,
        neverTargetHostileFaction = true,
        onlyTargetSameIdeo = true,
        onlyTargetThingsAffectingRegions = false,
        onlyTargetDamagedThings = true,
        mapObjectTargetsMustBeAutoAttackable = false,
        onlyTargetIncapacitatedPawns = true,
        onlyTargetColonistsOrPrisoners = false,
        onlyTargetColonistsOrPrisonersOrSlaves = true,
        onlyTargetColonistsOrPrisonersOrSlavesAllowMinorMentalBreaks = true,
        onlyTargetControlledPawns = true,
        onlyTargetColonists = false,
        onlyTargetPrisonersOfColony = false,
        onlyTargetPsychicSensitive = true,
        onlyTargetAnimaTrees = false,
        canTargetBloodfeeders = true,
        onlyRepairableMechs = false,
        onlyTargetDoors = false,
        canTargetCorpses = true,
        onlyTargetCorpses = false,
        thingCategory = ThingCategory.Item,
        mapBoundsContractedBy = 7
    };
    var fakeCaster = MakeFakePawn(404);
    var dto = RemotePromptBridge.PackTargetingParameters(src, fakeCaster);
    Assert(dto.CasterPawnId == 404 && dto.MapBoundsContractedBy == 7 && dto.ThingCategory == (int)ThingCategory.Item,
        "Packed TargetingParameters metadata mismatch");

    var dst = RemotePromptBridge.UnpackTargetingParameters(dto, null, out var outCaster);
    Assert(outCaster == null, "Null map must yield null caster safely");
    Assert(dst.canTargetLocations == src.canTargetLocations &&
           dst.canTargetSelf == src.canTargetSelf &&
           dst.canTargetPawns == src.canTargetPawns &&
           dst.canTargetFires == src.canTargetFires &&
           dst.canTargetBuildings == src.canTargetBuildings &&
           dst.canTargetItems == src.canTargetItems &&
           dst.canTargetMechs == src.canTargetMechs &&
           dst.canTargetSubhumans == src.canTargetSubhumans &&
           dst.canTargetEntities == src.canTargetEntities &&
           dst.onlyTargetFlammables == src.onlyTargetFlammables &&
           dst.neverTargetDoors == src.neverTargetDoors &&
           dst.onlyTargetPsychicSensitive == src.onlyTargetPsychicSensitive &&
           dst.canTargetBloodfeeders == src.canTargetBloodfeeders &&
           dst.canTargetCorpses == src.canTargetCorpses &&
           dst.onlyTargetCorpses == src.onlyTargetCorpses &&
           dst.thingCategory == ThingCategory.Item &&
           dst.mapBoundsContractedBy == 7,
        "Unpacked TargetingParameters 35-bit field fidelity mismatch");
});

RunTest("U2_UniversalGizmoSliderSync_Codec_And_Guards", () =>
{
    string encoded = UniversalGizmoSliderSync.EncodeSliderPayload(
        "VEF.Buildings.Gizmo_SetSecondaryFuelLevel",
        "Secondary fuel\nline2",
        -98.5f,
        0.625f,
        new[] { 101, 102, 103 });
    Assert(UniversalGizmoSliderSync.TryDecodeSliderPayload(
               encoded,
               out string gType,
               out string title,
               out float order,
               out float target,
               out int[] ids) &&
           gType == "VEF.Buildings.Gizmo_SetSecondaryFuelLevel" &&
           title == "Secondary fuel line2" &&
           order == -98.5f &&
           target == 0.625f &&
           ids.SequenceEqual(new[] { 101, 102, 103 }),
        "UniversalGizmoSliderSync bit-exact payload round-trip failed");

    Assert(!UniversalGizmoSliderSync.TryDecodeSliderPayload("", out _, out _, out _, out _, out _), "Empty slider payload must reject");
    Assert(!UniversalGizmoSliderSync.TryDecodeSliderPayload("A\nB\n0\n0\n-5", out _, out _, out _, out _, out _), "Negative thingId must reject");
    int nanBits = BitConverter.SingleToInt32Bits(float.NaN);
    Assert(!UniversalGizmoSliderSync.TryDecodeSliderPayload($"A\nB\n0\n{nanBits}\n1", out _, out _, out _, out _, out _), "NaN target must reject");
    Assert(!UniversalGizmoSliderSync.TryApplyAction(new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.UniversalGizmoSlider, 101, 0, "", encoded), true),
        "Negative MapId must reject cleanly");
});

RunTest("U3_UniversalPawnTableSync_ExclusionPolicy", () =>
{
    Assert(UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_Designator)), "Base Designator worker must be excluded");
    Assert(UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_Slaughter)), "Slaughter designator worker must be excluded");
    Assert(UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_Hunt)), "Hunt designator worker must be excluded");
    Assert(!UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_FollowDrafted)), "FollowDrafted must be covered universally");
    Assert(!UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_FollowFieldwork)), "FollowFieldwork must be covered universally");

    Assert(!UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_AnimalDig)), "AnimalDig must be covered universally");
    Assert(!UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(PawnColumnWorker_AnimalForage)), "AnimalForage must be covered universally");
    Assert(!UniversalPawnTableSync.IsExcludedCheckboxWorkerType(typeof(FakeModCheckboxColumnWorker)), "Third-party Mod checkbox worker must be covered universally");

    Assert(!UniversalPawnTableSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.UniversalPawnColumnCheckbox, -1, 1, "AnimalDig", ""), true),
        "Negative pawn TargetId must reject cleanly");
});

RunTest("U6_StatefulModComponentDetection", () =>
{
    Assert(!HostSyncPublisher.IsStatefulModComponentType(typeof(StatelessModGameComponent), typeof(GameComponent)),
        "Mod GameComponent without ExposeData override must be skipped with zero Scribe cost");
    Assert(HostSyncPublisher.IsStatefulModComponentType(typeof(StatefulModGameComponent), typeof(GameComponent)),
        "Mod GameComponent overriding ExposeData must be detected as stateful");
    Assert(!HostSyncPublisher.IsStatefulModComponentType(typeof(StatelessModMapComponent), typeof(MapComponent)),
        "Mod MapComponent without ExposeData override must be skipped");
    Assert(HostSyncPublisher.IsStatefulModComponentType(typeof(StatefulModMapComponent), typeof(MapComponent)),
        "Mod MapComponent overriding ExposeData must be detected as stateful");
});

RunTest("ArchU7_NonCoreITabPawnAllowed_And_HediffRelayCodec", () =>
{
    var isExcluded = typeof(GenericITabCompSync).GetMethod("IsExcludedITabType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
    Assert(isExcluded != null, "IsExcludedITabType missing");
    Assert((bool)isExcluded!.Invoke(null, [typeof(ITab_Pawn_Gear)])!, "Core ITab_Pawn_Gear must stay excluded");
    Assert((bool)isExcluded.Invoke(null, [typeof(ITab_Pawn_Health)])!, "Core ITab_Pawn_Health must stay excluded");
    Assert(!(bool)isExcluded.Invoke(null, [typeof(ITab_Pawn_FakeModPsycasts)])!,
        "Third-party Mod ITab_Pawn_* subclass must NOT be excluded");

    var hVal = RelayArgValue.FromHediff(2, 405, 88, "VPE_PsycastAbilities");
    var env = new RelayCallEnvelope("HediffTest::Improve", RelayMode.HostOnly, hVal, [RelayArgValue.FromInt32(3)]);
    string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
    Assert(UniversalRelayCodec.TryDecodeEnvelopeFromBase64(b64, out var decEnv), "Hediff relay envelope must decode");
    Assert(decEnv.Target.Kind == RelayArgKind.Hediff &&
           decEnv.Target.IntA == 2 &&
           decEnv.Target.IntB == 405 &&
           decEnv.Target.IntC == 88 &&
           decEnv.Target.StrA == "VPE_PsycastAbilities",
        "RelayArgKind.Hediff wire round-trip mismatch");

    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, -1, 0, ColonyStateActionKind.PawnHediffScribe, 1, 1, "H", "bad"), true),
        "Negative MapId PawnHediffScribe must reject");
    Assert(!GenericITabCompSync.TryApplyAction(new ColonyStateActionPayload(1, 0, 0, ColonyStateActionKind.PawnHediffScribe, -1, 1, "H", "bad"), true),
        "Negative TargetId PawnHediffScribe must reject");
});

RunTest("ArchU8_PawnAppearancePayload_And_UniquePawnWindowBinding", () =>
{
    var color = new Color(0.25f, 0.5f, 0.75f, 1.0f);
    string triplePacked = UniversalConfigDialogRelay.EncodePawnAppearancePayload(2, "Alice", "Ali", "Smith", "Flowy", color);
    Assert(UniversalConfigDialogRelay.TryDecodePawnAppearancePayload(
               triplePacked, out byte nk, out string f, out string n, out string l, out string hd, out var hc) &&
           nk == 2 && f == "Alice" && n == "Ali" && l == "Smith" && hd == "Flowy" &&
           Math.Abs(hc.r - 0.25f) < 0.001f && Math.Abs(hc.g - 0.5f) < 0.001f && Math.Abs(hc.b - 0.75f) < 0.001f,
        "NameTriple appearance payload round-trip mismatch");

    string singlePacked = UniversalConfigDialogRelay.EncodePawnAppearancePayload(1, "Unit7", "", "", "Short", Color.red);
    Assert(UniversalConfigDialogRelay.TryDecodePawnAppearancePayload(
               singlePacked, out byte snk, out string sf, out _, out _, out string shd, out _) &&
           snk == 1 && sf == "Unit7" && shd == "Short",
        "NameSingle appearance payload round-trip mismatch");

    Assert(!UniversalConfigDialogRelay.TryDecodePawnAppearancePayload("", out _, out _, out _, out _, out _, out _),
        "Empty appearance payload must reject");
    Assert(!UniversalConfigDialogRelay.TryDecodePawnAppearancePayload("not-base64!!!", out _, out _, out _, out _, out _, out _),
        "Invalid base64 appearance payload must reject");

    var p1 = MakeFakePawn(101);
    var p2 = MakeFakePawn(102);

    var zeroWin = (FakeZeroPawnWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeZeroPawnWindow));
    Assert(UniversalConfigDialogRelay.TryExtractUniqueBoundPawn(zeroWin) == null, "Zero-pawn window must return null");

    var singleWin = (FakeSinglePawnWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeSinglePawnWindow));
    singleWin.SetPawn(p1);
    Assert(ReferenceEquals(UniversalConfigDialogRelay.TryExtractUniqueBoundPawn(singleWin), p1),
        "Single-pawn private field window must resolve exact bound Pawn");

    var twoWin = (FakeTwoPawnWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeTwoPawnWindow));
    twoWin.First = p1;
    twoWin.Second = p2;
    Assert(UniversalConfigDialogRelay.TryExtractUniqueBoundPawn(twoWin) == null,
        "Multi-pawn window must return null rather than guessing");
});

RunTest("ArchU9_TransferableRelay_ExtractWindowTransferables", () =>
{
    var s1 = MakeSyntheticThing(2001, 25);
    var s2 = MakeSyntheticThing(2002, 30);
    var tow = MakeTransferable(40, s1, s2);

    var cargoWin = (FakeCustomCargoWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeCustomCargoWindow));
    cargoWin.SetTransferables([tow]);

    Assert(UniversalTransferableRelay.TryExtractWindowTransferables(cargoWin, out var extracted) && extracted != null && extracted.Count == 1,
        "TryExtractWindowTransferables must extract private List<TransferableOneWay>");
    Assert(UniversalTransferableRelay.TryPackWindowTransferables(cargoWin, out string packed) && packed == "2001:25;2002:15",
        $"TryPackWindowTransferables mismatch: got '{packed}'");

    var otherWin = (OtherDummyWindow)RuntimeHelpers.GetUninitializedObject(typeof(OtherDummyWindow));
    Assert(!UniversalTransferableRelay.TryPackWindowTransferables(otherWin, out _),
        "Window without List<TransferableOneWay> must return false");
});

RunTest("ArchU18a_PriorityFirst_PreemptsNormalBlockingPrefix", () =>
{
    var harmony = new Harmony("rimcoop.test.arch_u18a");
    var target = AccessTools.Method(typeof(FakeModBlockingTarget), nameof(FakeModBlockingTarget.Invoke));
    var modBlocker = new HarmonyMethod(typeof(FakeModBlockingTarget), nameof(FakeModBlockingTarget.ThirdPartyNormalBlockerPrefix));
    var rimCoopFirst = new HarmonyMethod(typeof(FakeModBlockingTarget), nameof(FakeModBlockingTarget.RimCoopFirstPrefix))
    {
        priority = Priority.First
    };
    harmony.Patch(target, prefix: modBlocker);
    harmony.Patch(target, prefix: rimCoopFirst);
    try
    {
        FakeModBlockingTarget.FirstRan = 0;
        FakeModBlockingTarget.BlockerRan = 0;
        FakeModBlockingTarget.OriginalRan = 0;
        new FakeModBlockingTarget().Invoke();
        Assert(FakeModBlockingTarget.FirstRan == 1, "Priority.First prefix must run before normal-priority blocker");
        Assert(FakeModBlockingTarget.BlockerRan == 0, "Normal-priority mod blocker must not swallow Priority.First interception");
        Assert(FakeModBlockingTarget.OriginalRan == 0, "Original should not run when Priority.First intercepts");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.arch_u18a");
    }
});

RunTest("ArchU15_UniqueBoundThingAndWorldObjectExtraction", () =>
{
    var t1 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
    var t2 = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
    var comp1 = (ThingComp)RuntimeHelpers.GetUninitializedObject(typeof(FakeModThingComp));
    comp1.parent = t1;

    var compWin = (FakeCompBoundWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeCompBoundWindow));
    compWin.Comp = comp1;
    Assert(ReferenceEquals(UniversalConfigDialogRelay.TryExtractUniqueBoundThingWithComps(compWin), t1),
        "Window holding a ThingComp should resolve to its parent ThingWithComps");

    var ambigWin = (FakeTwoThingWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeTwoThingWindow));
    ambigWin.A = t1;
    ambigWin.B = t2;
    Assert(UniversalConfigDialogRelay.TryExtractUniqueBoundThingWithComps(ambigWin) == null,
        "Window holding two distinct ThingWithComps must return null");

    var wo = (RimWorld.Planet.WorldObject)RuntimeHelpers.GetUninitializedObject(typeof(FakeModWorldObject));
    var woWin = (FakeWorldObjectWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeWorldObjectWindow));
    woWin.Target = wo;
    Assert(ReferenceEquals(UniversalConfigDialogRelay.TryExtractUniqueBoundWorldObject(woWin), wo),
        "Window holding a non-core WorldObject should extract it uniquely");
});

RunTest("RelayProtocol_ComponentAndBillAndIntRange_WireRoundTrip", () =>
{
    var args = new[]
    {
        RelayArgValue.FromGameComponent("MyMod.GameComponent_Test"),
        RelayArgValue.FromWorldComponent("MyMod.WorldComponent_Test"),
        RelayArgValue.FromMapComponent(3, "MyMod.MapComponent_Test"),
        RelayArgValue.FromBill(2, 998, 1, 777),
        RelayArgValue.FromIntRange(-5, 42)
    };

    var env = new RelayCallEnvelope("MyMod.Target::Op()", RelayMode.HostOnly, RelayArgValue.FromMapComponent(3, "MyMod.MapComp"), args);
    string b64 = UniversalRelayCodec.EncodeEnvelopeToBase64(env);
    Assert(UniversalRelayCodec.TryDecodeEnvelopeFromBase64(b64, out var dec), "Decode envelope must succeed");
    Assert(dec.Target.Kind == RelayArgKind.MapComponent && dec.Target.IntA == 3 && dec.Target.StrA == "MyMod.MapComp", "MapComponent target round-trip");
    Assert(dec.Args.Length == 5, "Arg count must match");
    Assert(dec.Args[0].Kind == RelayArgKind.GameComponent && dec.Args[0].StrA == "MyMod.GameComponent_Test", "GameComponent arg");
    Assert(dec.Args[1].Kind == RelayArgKind.WorldComponent && dec.Args[1].StrA == "MyMod.WorldComponent_Test", "WorldComponent arg");
    Assert(dec.Args[2].Kind == RelayArgKind.MapComponent && dec.Args[2].IntA == 3 && dec.Args[2].StrA == "MyMod.MapComponent_Test", "MapComponent arg");
    Assert(dec.Args[3].Kind == RelayArgKind.Bill && dec.Args[3].IntA == 2 && dec.Args[3].IntB == 998 && dec.Args[3].IntC == 1 && dec.Args[3].IntD == 777, "Bill arg");
    Assert(dec.Args[4].Kind == RelayArgKind.IntRange && dec.Args[4].IntA == -5 && dec.Args[4].IntB == 42, "IntRange arg");

    int mapId = -1;
    Assert(UniversalActionRelay.TryEncodeValue(new IntRange(10, 20), out var encIr, ref mapId) && encIr.Kind == RelayArgKind.IntRange, "Encode IntRange");
    Assert(UniversalActionRelay.TryDecodeValue(encIr, typeof(IntRange), -1, out var decIrObj) && decIrObj is IntRange ir && ir.min == 10 && ir.max == 20, "Decode IntRange");
});

RunTest("GenericITabCompSync_AllowsNonCoreDerivedVisitorStorageBillsTabsWithCustomFillTab", () =>
{
    Assert(!GenericITabCompSync.IsExcludedITabType(typeof(FakeModGuestVisitorTab)),
        "Non-core ITab_Pawn_Visitor subclass declaring FillTab (e.g. Hospitality.ITab_Pawn_Guest) must be allowed");
    Assert(!GenericITabCompSync.IsExcludedITabType(typeof(FakeModFuelStorageTab)),
        "Non-core ITab_Storage subclass declaring FillTab (e.g. Rimatomics.ITab_FuelStorage) must be allowed");
    Assert(!GenericITabCompSync.IsExcludedITabType(typeof(FakeModRefineryBillsTab)),
        "Non-core ITab_Bills subclass declaring FillTab (e.g. Rimefeller.ITab_ResourceConsole) must be allowed");
    Assert(!GenericITabCompSync.IsExcludedITabType(typeof(FakeModCustomContentsTab)),
        "Non-core ITab_ContentsBase subclass declaring FillTab must be allowed");
    Assert(GenericITabCompSync.IsExcludedITabType(typeof(FakeModPlainContentsTab)),
        "Non-core ITab_ContentsBase subclass without FillTab override must stay excluded");
});

RunTest("ArchU9_CargoWindowAutoDiscovery_RegistersSingleOwnerAcceptAndRejectsAmbiguous", () =>
{
    var harmony = new Harmony("rimcoop.test.arch_u9_auto");
    try
    {
        Assert(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeVehicleCargoWindow)),
            "Single-Thing + List<TransferableOneWay> + Accept() window must auto-register");
        Assert(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeCompProvisionsWindow)),
            "Single-ThingComp + List<TransferableOneWay> + TryDispatchLoadJobs() window must auto-register");
        Assert(!UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeAmbiguousTwoOwnerCargoWindow)),
            "Two-owner window must be rejected");
        Assert(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeWorldOutpostCargoWindow)),
            "Two-WorldObject (Caravan + Outpost) cargo window must auto-register under M4");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.arch_u9_auto");
    }
});

RunTest("ArchU12_MultiplayerApiShim_AttributeFiltering_And_ExplicitBootstrapHarvest", () =>
{
    var harmony = new Harmony("rimcoop.test.arch_u12");
    UniversalActionRelay.Initialize(harmony);
    try
    {
        var validInst = AccessTools.Method(typeof(FakeMpAnnotatedBuilding), nameof(FakeMpAnnotatedBuilding.StartupReactor));
        var validStatic = AccessTools.Method(typeof(FakeMpAnnotatedBuilding), nameof(FakeMpAnnotatedBuilding.SetRodSlot));
        var invalidNonVoid = AccessTools.Method(typeof(FakeMpAnnotatedBuilding), nameof(FakeMpAnnotatedBuilding.RollRandomPartner));
        var invalidByRef = AccessTools.Method(typeof(FakeMpAnnotatedBuilding), nameof(FakeMpAnnotatedBuilding.MutateByRef));

        Assert(MultiplayerApiShim.IsEligibleMpSyncMethod(validInst), "Void Building instance [SyncMethod] must be eligible");
        Assert(MultiplayerApiShim.IsEligibleMpSyncMethod(validStatic), "Void static (Building, int, float) [SyncMethod] must be eligible");
        Assert(!MultiplayerApiShim.IsEligibleMpSyncMethod(invalidNonVoid), "Non-void RNG [SyncMethod] must be rejected on Mirror Client");
        Assert(!MultiplayerApiShim.IsEligibleMpSyncMethod(invalidByRef), "ByRef [SyncMethod] must be rejected");

        Assert(MultiplayerApiShim.TryRegisterMpSyncMethod(validInst), "Register validInst");
        Assert(MultiplayerApiShim.TryRegisterMpSyncMethod(validStatic), "Register validStatic");
        Assert(MultiplayerApiShim.TryRegisterMpSyncField(typeof(FakeMpAnnotatedBuilding), nameof(FakeMpAnnotatedBuilding.ControlRodTarget)),
            "Register valid [SyncField]");

        var bld = (FakeMpAnnotatedBuilding)RuntimeHelpers.GetUninitializedObject(typeof(FakeMpAnnotatedBuilding));
        bld.ControlRodTarget = 0.75f;
        MultiplayerApiShim.BeginWatchScope();
        MultiplayerApiShim.TrackWatchedField(typeof(FakeMpAnnotatedBuilding), bld, nameof(FakeMpAnnotatedBuilding.ControlRodTarget));
        MultiplayerApiShim.EndWatchScope();

        // Batch 1.3: Verify Zone / Area / WorldObject / Faction / PawnTracker holders encode uniformly for MultiplayerApiShim
        int hMapId = 2;
        var zoneHolder = (Zone_Stockpile)RuntimeHelpers.GetUninitializedObject(typeof(Zone_Stockpile));
        zoneHolder.ID = 77;
        Assert(UniversalActionRelay.IsWireTypeSupported(typeof(Zone_Stockpile), isTarget: true) &&
               UniversalActionRelay.TryEncodeValue(zoneHolder, out var zoneVal, ref hMapId) && zoneVal.Kind == RelayArgKind.Zone,
            "Zone holder must encode via UniversalActionRelay");
        var areaHolder = (Area_Allowed)RuntimeHelpers.GetUninitializedObject(typeof(Area_Allowed));
        areaHolder.ID = 88;
        Assert(UniversalActionRelay.IsWireTypeSupported(typeof(Area_Allowed), isTarget: true) &&
               UniversalActionRelay.TryEncodeValue(areaHolder, out var areaVal, ref hMapId) && areaVal.Kind == RelayArgKind.Area,
            "Area holder must encode via UniversalActionRelay");
        var woHolder = (Caravan)RuntimeHelpers.GetUninitializedObject(typeof(Caravan));
        woHolder.ID = 99;
        Assert(UniversalActionRelay.IsWireTypeSupported(typeof(Caravan), isTarget: true) &&
               UniversalActionRelay.TryEncodeValue(woHolder, out var woVal, ref hMapId) && woVal.Kind == RelayArgKind.WorldObject,
            "WorldObject holder must encode via UniversalActionRelay");
        var facHolder = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        facHolder.loadID = 55;
        Assert(UniversalActionRelay.IsWireTypeSupported(typeof(Faction), isTarget: true) &&
               UniversalActionRelay.TryEncodeValue(facHolder, out var facVal, ref hMapId) && facVal.Kind == RelayArgKind.Faction,
            "Faction holder must encode via UniversalActionRelay");
        var ownerPawn = MakeFakePawn(321);
        var trackerHolder = ownerPawn.workSettings = new Pawn_WorkSettings(ownerPawn);
        Assert(UniversalActionRelay.IsWireTypeSupported(typeof(Pawn_WorkSettings), isTarget: true) &&
               UniversalActionRelay.TryEncodeValue(trackerHolder, out var trackerVal, ref hMapId) && trackerVal.Kind == RelayArgKind.PawnTracker,
            "PawnTracker holder must encode via UniversalActionRelay");

        string[] realModDlls =
        [
            @"D:\Steam\steamapps\workshop\content\294100\836308268\1.7\Assemblies\BadHygiene.dll",
            @"D:\Steam\steamapps\workshop\content\294100\1127530465\1.7\Assemblies\Rimatomics.dll",
            @"D:\Steam\steamapps\workshop\content\294100\1321849735\1.7\Assemblies\Rimefeller.dll",
            @"D:\Steam\steamapps\workshop\content\294100\3509486825\1.7\Assemblies\Hospitality.dll"
        ];

        string[] existingDlls = realModDlls.Where(File.Exists).ToArray();
        if (existingDlls.Length > 0)
        {
            var searchDirs = existingDlls.Select(Path.GetDirectoryName).Distinct()
                .Append(@"D:\Steam\steamapps\common\RimWorld")
                .Append(@"D:\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies")
                .ToArray();
            var loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                if (name.Name == null) return null;
                if (loaded.TryGetValue(name.Name, out var a)) return a;
                foreach (var dir in searchDirs)
                {
                    if (dir == null) continue;
                    string cand = Path.Combine(dir, name.Name + ".dll");
                    if (File.Exists(cand))
                    {
                        var asm = ctx.LoadFromAssemblyPath(cand);
                        loaded[name.Name] = asm;
                        return asm;
                    }
                }
                return null;
            };

            int beforeMethods = MultiplayerApiShim.BridgedMethodCount;
            int beforeFields = MultiplayerApiShim.BridgedFieldCount;
            foreach (var dll in existingDlls)
            {
                var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
                loaded[asm.GetName().Name!] = asm;
                MultiplayerApiShim.ScanAssembly(asm);
            }
            int deltaMethods = MultiplayerApiShim.BridgedMethodCount - beforeMethods;
            int deltaFields = MultiplayerApiShim.BridgedFieldCount - beforeFields;
            Assert(deltaMethods >= 80, $"Expected >= 80 real [SyncMethod]/RegisterSyncMethod hooks bridged, got {deltaMethods}");
            Assert(deltaFields >= 20, $"Expected >= 20 real [SyncField]/RegisterSyncField hooks bridged, got {deltaFields}");
        }
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.arch_u12");
    }
});

RunTest("ArchU13_And_ArchU18b_SelectedPawnSlotAndColorableRegistration", () =>
{
    var harmony = new Harmony("rimcoop.test.arch_u13_u18b");
    UniversalActionRelay.Initialize(harmony);
    try
    {
        var slotMethod = AccessTools.Method(typeof(FakeHotkeySlotDispatcher), nameof(FakeHotkeySlotDispatcher.TryCastForSelectedPawn));
        Assert(slotMethod != null && UniversalActionRelay.RegisterSelectedPawnSlotAction(slotMethod, injectHostTicksGameLastArg: true),
            "RegisterSelectedPawnSlotAction must succeed");
        ModCompatRelayBridge.ApplyAll(harmony);
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.arch_u13_u18b");
    }
});

RunTest("ReviewFix1_ColonyStateHostEcho_SuppressesDuplicatePostfixAndHostOnlyRelay", () =>
{
    var hostOnlyRelay = new ColonyStateActionPayload(
        1, 0, 1, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostOnly, string.Empty, "payload");
    var broadcastRelay = new ColonyStateActionPayload(
        1, 0, 2, ColonyStateActionKind.UniversalMethodRelay, 0, (int)RelayMode.HostAndBroadcast, string.Empty, "payload");
    var plantAct = new ColonyStateActionPayload(
        1, 0, 3, ColonyStateActionKind.PlantDefToGrow, 10, 1, "Plant_Rice", string.Empty);
    var appearanceAct = new ColonyStateActionPayload(
        1, 0, 4, ColonyStateActionKind.PawnAppearanceWindowSync, 5, 0, "Human", "b64");

    Assert(!ColonyStateSync.ShouldEchoAfterHostApply(hostOnlyRelay, broadcastsEmittedDuringApply: 0),
        "HostOnly UniversalMethodRelay must never echo back to clients");
    Assert(!ColonyStateSync.ShouldEchoAfterHostApply(broadcastRelay, broadcastsEmittedDuringApply: 1),
        "HostAndBroadcast UniversalMethodRelay that already emitted via Postfix must not double-broadcast");
    Assert(!ColonyStateSync.ShouldEchoAfterHostApply(plantAct, broadcastsEmittedDuringApply: 1),
        "PlantDefToGrow whose Host Postfix already broadcast must not double-broadcast");
    Assert(ColonyStateSync.ShouldEchoAfterHostApply(appearanceAct, broadcastsEmittedDuringApply: 0),
        "Actions without a Host Postfix (0 broadcasts during apply) must echo once to clients");
});

RunTest("ReviewFix2_PawnTableDoCell_HitTestsClickedCellOnly", () =>
{
    var rect = new Rect(100f, 50f, 40f, 30f);
    Assert(UniversalPawnTableSync.ShouldSnapshotDoCell(rect, EventType.MouseDown, new Vector2(120f, 65f)),
        "MouseDown inside cell rect must snapshot");
    Assert(!UniversalPawnTableSync.ShouldSnapshotDoCell(rect, EventType.MouseDown, new Vector2(99f, 65f)),
        "MouseDown outside cell rect must be skipped to prevent O(Rows*Cols) XML serialization");
    Assert(!UniversalPawnTableSync.ShouldSnapshotDoCell(rect, EventType.Repaint, new Vector2(120f, 65f)),
        "Repaint frames must never snapshot DoCell");
});

RunTest("ReviewFix3_MultiplayerApiShim_IntermediateStructWriteback", () =>
{
    var holder = new FakeStructChainHolder { Settings = new FakeNestedStruct { Threshold = 0.25f, Count = 2 } };
    var fSettings = AccessTools.Field(typeof(FakeStructChainHolder), nameof(FakeStructChainHolder.Settings))!;
    var fThreshold = AccessTools.Field(typeof(FakeNestedStruct), nameof(FakeNestedStruct.Threshold))!;
    object boxedStruct = fSettings.GetValue(holder)!;

    MultiplayerApiShim.SetFieldChainValue(
        new object[] { holder, boxedStruct },
        new[] { fSettings, fThreshold },
        0.85f);

    Assert(Math.Abs(holder.Settings.Threshold - 0.85f) < 0.0001f && holder.Settings.Count == 2,
        $"Expected intermediate struct field writeback 0.85f, got {holder.Settings.Threshold}");
});

RunTest("ReviewFix4_OpenWindowBaselineRebase_PreventsStaleRollbackAndPreservesLocalEdit", () =>
{
    var comp = new FakeRebaseExposable { TickCounter = 100, UserToggle = false };
    Assert(ThingScribeSerializer.TrySerializeExposable(comp, out string baseline), "Initial serialize");

    // Case A: User has NOT edited the open window; Host advances TickCounter 100 -> 250
    var remote1 = new FakeRebaseExposable { TickCounter = 250, UserToggle = false };
    Assert(ThingScribeSerializer.TrySerializeExposable(remote1, out string remoteXml1), "Remote1 serialize");
    Assert(UniversalConfigDialogRelay.RebaseLiveExposableAgainstOpenBaseline(comp, remoteXml1, null, ref baseline),
        "Rebase without local edit must succeed");
    Assert(comp.TickCounter == 250 && !comp.UserToggle, "Live comp must advance to Host TickCounter=250");
    Assert(ThingScribeSerializer.TrySerializeExposable(comp, out string afterCloseNoEdit) &&
           string.Equals(baseline, afterCloseNoEdit, StringComparison.Ordinal),
        "Closing unedited window after background Host refresh must produce 0 diff (no stale rollback)");

    // Case B: User toggles UserToggle=true inside open window, THEN Host advances TickCounter 250 -> 400 before close
    comp.UserToggle = true;
    var remote2 = new FakeRebaseExposable { TickCounter = 400, UserToggle = false };
    Assert(ThingScribeSerializer.TrySerializeExposable(remote2, out string remoteXml2), "Remote2 serialize");
    Assert(UniversalConfigDialogRelay.RebaseLiveExposableAgainstOpenBaseline(comp, remoteXml2, null, ref baseline),
        "Rebase with in-progress local edit must succeed");
    Assert(comp.TickCounter == 400 && comp.UserToggle,
        "Both Host TickCounter=400 and open-window UserToggle=true must be preserved");
    Assert(ThingScribeSerializer.TrySerializeExposable(comp, out string afterCloseWithEdit), "After close serialize");
    Assert(ThingScribeSerializer.TryBuildExposableTopLevelDiff(baseline, afterCloseWithEdit, out string closeDiff), "Build close diff");
    Assert(closeDiff.Contains("userToggle", StringComparison.Ordinal) &&
           !closeDiff.Contains("tickCounter", StringComparison.Ordinal),
        $"Window close diff must emit only userToggle without rolling back tickCounter: {closeDiff}");
});

RunTest("ReviewFix5And6_InheritedCargoWindowAndStrictBlueprintDesignator", () =>
{
    var harmony = new Harmony("rimcoop.test.review_u9_u18b");
    try
    {
        Assert(UniversalTransferableRelay.TryAutoRegisterCargoWindow(harmony, typeof(FakeDerivedCargoWindow)),
            "Concrete cargo window inheriting Accept() + PackInstantly() from mod base class must auto-register");
        Assert(UniversalTransferableRelay.IsRegisteredCargoWindow(typeof(FakeDerivedCargoWindow)),
            "IsRegisteredCargoWindow must recognize registered cargo dialog");

        var bpDes = (Designator)RuntimeHelpers.GetUninitializedObject(typeof(FakeBlueprintModDesignator));
        var nonBpParameterizedDes = (Designator)RuntimeHelpers.GetUninitializedObject(typeof(FakeParameterizedTerraformDesignator));
        Assert(UniversalIntentPatches.IsExpandableBlueprintDesignator(bpDes),
            "Blueprint mod designator must be expandable");
        Assert(!UniversalIntentPatches.IsExpandableBlueprintDesignator(nonBpParameterizedDes),
            "Arbitrary parameterized non-blueprint Architect Designator must NOT execute locally on Mirror Client");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.review_u9_u18b");
    }
});

RunTest("ReviewFix7_UniversalGizmoSlider_OwnerExtractionAndDirectTargetAndAutoRefuel", () =>
{
    var harmony = new Harmony("rimcoop.test.review_u2_slider");
    try
    {
        UniversalGizmoSliderSync.ApplyAll(harmony);
        Assert(!harmony.GetPatchedMethods().Any(m => m.DeclaringType == typeof(PsychicEntropyGizmo) ||
            m.DeclaringType == typeof(MechCarrierGizmo)), "Direct controls must use the shared grid hook");
        var launcher = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        launcher.thingIDNumber = 7788;
        var compRefuel = (CompRefuelable)RuntimeHelpers.GetUninitializedObject(typeof(CompRefuelable));
        compRefuel.parent = launcher;
        var fuelGizmo = new Gizmo_SetFuelLevel(compRefuel);

        var extracted = UniversalGizmoSliderSync.TryExtractSliderOwnerThing(fuelGizmo);
        Assert(ReferenceEquals(extracted, launcher),
            "TryExtractSliderOwnerThing must extract parent Building from Gizmo_SetFuelLevel.refuelable");

        var togglePatches = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Gizmo_SetFuelLevel), "ToggleAutoRefuel"));
        Assert(togglePatches != null && togglePatches.Prefixes.Count > 0,
            "Vanilla Gizmo_SetFuelLevel.ToggleAutoRefuel must be universally patched");

        var targetPatches = Harmony.GetPatchInfo(AccessTools.DeclaredPropertySetter(typeof(Gizmo_SetFuelLevel), "Target"));
        Assert(targetPatches != null && targetPatches.Prefixes.Count > 0 && targetPatches.Postfixes.Count > 0,
            "Gizmo_SetFuelLevel.set_Target must have direct fallback prefix/postfix hooks");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.review_u2_slider");
    }
});

RunTest("ArchU20a_FactionMetaDiff_CodecAndNoOpGuard", () =>
{
    var c1 = new Color(0.125f, 0.375f, 0.875f, 1.0f);
    string packed = UniversalConfigDialogRelay.EncodeFactionMetaPayload("Iron Vanguard", c1);
    Assert(UniversalConfigDialogRelay.TryDecodeFactionMetaPayload(packed, out string decName, out Color decColor) &&
           decName == "Iron Vanguard" &&
           BitConverter.SingleToInt32Bits(decColor.r) == BitConverter.SingleToInt32Bits(c1.r) &&
           BitConverter.SingleToInt32Bits(decColor.g) == BitConverter.SingleToInt32Bits(c1.g) &&
           BitConverter.SingleToInt32Bits(decColor.b) == BitConverter.SingleToInt32Bits(c1.b) &&
           BitConverter.SingleToInt32Bits(decColor.a) == BitConverter.SingleToInt32Bits(c1.a),
        "FactionMeta codec bit-exact round-trip failed");

    Assert(!UniversalConfigDialogRelay.TryDecodeFactionMetaPayload("", out _, out _), "Empty FactionMeta must reject");
    Assert(!UniversalConfigDialogRelay.TryDecodeFactionMetaPayload("bad-b64!!!", out _, out _), "Malformed base64 FactionMeta must reject");
    using (var ms = new MemoryStream())
    {
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write("BadNaN");
            w.Write(float.NaN);
            w.Write(0.5f);
            w.Write(0.5f);
            w.Write(1.0f);
        }
        Assert(!UniversalConfigDialogRelay.TryDecodeFactionMetaPayload(Convert.ToBase64String(ms.ToArray()), out _, out _),
            "NaN RGBA FactionMeta must reject");
    }

    var prevGame = Current.Game;
    UniversalConfigDialogRelay.ResetForTest();
    try
    {
        var emissions = new List<(bool isClient, int mapId, ColonyStateActionKind kind, int targetId, int intParam, string defName, string xml)>();
        UniversalConfigDialogRelay.TestEmitOverride = (isClient, mapId, kind, targetId, intParam, defName, xml) =>
            emissions.Add((isClient, mapId, kind, targetId, intParam, defName, xml));

        var f1 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        f1.loadID = 10;
        f1.Name = "Alpha League";
        f1.color = new Color(0.2f, 0.4f, 0.6f, 1.0f);

        var f2 = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        f2.loadID = 20;
        f2.Name = "Beta Pact";
        f2.color = new Color(0.8f, 0.1f, 0.1f, 1.0f);

        var fm = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
        typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fm, new List<Faction> { f1, f2 });

        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        world.factionManager = fm;
        world.components = new List<WorldComponent>();

        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map>());
        game.currentMapIndex = -1;
        game.World = world;
        game.components = new List<GameComponent>();
        game.playSettings = new PlaySettings();
        game.researchManager = new ResearchManager();
        Current.Game = game;

        var win = (OtherDummyWindow)RuntimeHelpers.GetUninitializedObject(typeof(OtherDummyWindow));
        UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(win);

        // No-op flush -> 0 packets
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: false);
        Assert(emissions.Count == 0, $"Expected 0 packets on no-op faction close, got {emissions.Count}");

        // Mutate f1 only -> 1 Scope=5 packet
        var newColor = new Color(0.75f, 0.25f, 0.5f, 1.0f);
        f1.Name = "Renamed Alpha";
        f1.color = newColor;
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
        Assert(emissions.Count == 1, $"Expected 1 FactionMeta diff packet, got {emissions.Count}");
        Assert(emissions[0].kind == ColonyStateActionKind.ModGlobalComponentScribe &&
               emissions[0].targetId == 10 &&
               emissions[0].intParam == 5 &&
               emissions[0].defName == "FactionMeta",
            "FactionMeta emitted metadata mismatch");

        // Apply on Host/Client target by loadID
        f1.Name = "Stale Name";
        f1.color = Color.black;
        var applyPayload = new ColonyStateActionPayload(
            1, emissions[0].mapId, 1, emissions[0].kind, emissions[0].targetId, emissions[0].intParam, emissions[0].defName, emissions[0].xml);
        Assert(UniversalConfigDialogRelay.TryApplyAction(applyPayload, isHost: true), "TryApplyAction Scope=5 must succeed");
        Assert(f1.Name == "Renamed Alpha" &&
               BitConverter.SingleToInt32Bits(f1.Color.r) == BitConverter.SingleToInt32Bits(newColor.r) &&
               BitConverter.SingleToInt32Bits(f1.Color.g) == BitConverter.SingleToInt32Bits(newColor.g) &&
               BitConverter.SingleToInt32Bits(f1.Color.b) == BitConverter.SingleToInt32Bits(newColor.b),
            "TryApplyAction Scope=5 must restore exact faction Name and color");

        // Post-baseline flush without further changes -> 0 packets
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: false);
        Assert(emissions.Count == 1, "Baseline-advanced faction flush must emit 0 packets when unchanged");
    }
    finally
    {
        Current.Game = prevGame;
        UniversalConfigDialogRelay.ResetForTest();
    }
});

RunTest("ArchU20b_WindowIncidentAndDropPod_CodecAndBaselineAdvance", () =>
{
    // 1. Scope=6 IncidentParms codec
    var incIn = new UniversalWindowSideEffectRelay.IncidentParmsPayload(
        UniversalWindowSideEffectRelay.IncidentTargetKind.Map,
        3,
        1450.5f,
        42,
        true,
        new IntVec3(88, 0, 102),
        "Supply Drop",
        "Supplies arrived from orbital network.",
        true,
        true,
        false,
        (byte)Rot4.East.AsByte,
        90);
    string incEnc = UniversalWindowSideEffectRelay.EncodeIncidentParmsPayload(incIn);
    Assert(UniversalWindowSideEffectRelay.TryDecodeIncidentParmsPayload(incEnc, out var incOut) &&
           incOut == incIn,
        "Scope=6 IncidentParms codec round-trip mismatch");

    Assert(!UniversalWindowSideEffectRelay.TryDecodeIncidentParmsPayload("", out _), "Empty IncidentParms must reject");
    Assert(!UniversalWindowSideEffectRelay.TryDecodeIncidentParmsPayload("!!!bad!!!", out _), "Invalid base64 IncidentParms must reject");

    // Scope=6 client echo suppression (isHost: false returns true without executing)
    var incClientEcho = new ColonyStateActionPayload(
        1, 3, 0, ColonyStateActionKind.ModGlobalComponentScribe, 0, 6, "ResourcePodCrash", incEnc);
    Assert(UniversalConfigDialogRelay.TryApplyAction(incClientEcho, isHost: false),
        "Scope=6 client echo must return true safely without executing");

    // 2. Scope=7 WindowSpawnBatch codec & bounds
    string xmlA = "<RimCoopThing><thing Class=\"ThingWithComps\"><def>Silver</def><stackCount>250</stackCount></thing></RimCoopThing>";
    string xmlB = "<RimCoopThing><thing Class=\"ThingWithComps\"><def>MedicineIndustrial</def><stackCount>10</stackCount><customNote>line1\nline2|pipe</customNote></thing></RimCoopThing>";
    var batchDrop = new UniversalWindowSideEffectRelay.WindowSpawnBatchPayload(
        0, 64, 72, 2, 110, false, true, true, true, false, 7, 0, false, new[] { xmlA, xmlB });
    Assert(UniversalWindowSideEffectRelay.TryEncodeWindowSpawnBatchPayload(batchDrop, out string batchEnc),
        "Valid Scope=7 DropPod batch must encode");
    Assert(UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(batchEnc, out var batchDec) &&
           batchDec.Mode == 0 && batchDec.CellX == 64 && batchDec.CellZ == 72 &&
           batchDec.OpenDelay == 110 && batchDec.LeaveSlag && batchDec.CanRoofPunch && batchDec.Forbid &&
           !batchDec.AllowFogged && batchDec.FactionLoadId == 7 &&
           batchDec.ThingXmls.Count == 2 && batchDec.ThingXmls[0] == xmlA && batchDec.ThingXmls[1] == xmlB,
        "Scope=7 DropPod batch round-trip mismatch");

    var batchDirect = new UniversalWindowSideEffectRelay.WindowSpawnBatchPayload(
        1, 12, 34, (byte)Rot4.West.AsByte, 0, false, false, false, false, false, -1, (byte)WipeMode.VanishOrMoveAside, true, new[] { xmlA });
    Assert(UniversalWindowSideEffectRelay.TryEncodeWindowSpawnBatchPayload(batchDirect, out string directEnc) &&
           UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(directEnc, out var directDec) &&
           directDec.Mode == 1 && directDec.RotByte == Rot4.West.AsByte &&
           directDec.WipeModeByte == (byte)WipeMode.VanishOrMoveAside && directDec.ForbidLeavings,
        "Scope=7 DirectSpawn batch round-trip mismatch");

    // Bounds enforcement (>64 items, >384 KiB XML, invalid Mode/WipeMode)
    var tooMany = Enumerable.Repeat(xmlA, UniversalWindowSideEffectRelay.MaxDropPodThingsPerBatch + 1).ToArray();
    Assert(!UniversalWindowSideEffectRelay.TryEncodeWindowSpawnBatchPayload(batchDrop with { ThingXmls = tooMany }, out _),
        "Batch exceeding 64 things must reject");
    string hugeXml = "<RimCoopThing>" + new string('x', UniversalWindowSideEffectRelay.MaxDropPodBatchXmlBytes + 64) + "</RimCoopThing>";
    Assert(!UniversalWindowSideEffectRelay.TryEncodeWindowSpawnBatchPayload(batchDrop with { ThingXmls = new[] { hugeXml } }, out _),
        "Batch exceeding 384 KiB XML must reject");
    Assert(!UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload("WSB1|9|0|0|0|0|0|-1|0|1\n4\n<x/>\n", out _),
        "Invalid Mode in WSB1 header must reject");

    // 3. ReassignFreshHostThingIds collision guard
    int nextHostId = 5000;
    var clientThing = MakeSyntheticThing(101, 5);
    UniversalWindowSideEffectRelay.ReassignFreshHostThingIds(clientThing, () => nextHostId++);
    Assert(clientThing.thingIDNumber == 5000, $"Expected reassigned Host ID 5000, got {clientThing.thingIDNumber}");

    var clientPawn = MakeFakePawn(102);
    var clientGear = MakeSyntheticThing(103, 1);
    clientPawn.equipment = (Pawn_EquipmentTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_EquipmentTracker));
    typeof(Pawn_EquipmentTracker).GetField("equipment", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(clientPawn.equipment, new ThingOwner<ThingWithComps>(clientPawn.equipment));
    var gearTwc = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
    gearTwc.thingIDNumber = 104;
    clientPawn.equipment.AllEquipmentListForReading.Add(gearTwc);
    UniversalWindowSideEffectRelay.ReassignFreshHostThingIds(clientPawn, () => nextHostId++);
    Assert(clientPawn.thingIDNumber == 5001 && gearTwc.thingIDNumber == 5002,
        "ReassignFreshHostThingIds must assign fresh Host IDs to Pawn and owned equipment");

    // Nested IThingHolder chain: Skyfaller -> ActiveTransporter -> ActiveTransporterInfo -> cargo Thing
    var skyfaller = (Skyfaller)RuntimeHelpers.GetUninitializedObject(typeof(Skyfaller));
    skyfaller.thingIDNumber = 201;
    skyfaller.innerContainer = new ThingOwner<Thing>(skyfaller);

    var activePod = (ActiveTransporter)RuntimeHelpers.GetUninitializedObject(typeof(ActiveTransporter));
    activePod.thingIDNumber = 202;
    var podInfo = new ActiveTransporterInfo();
    typeof(ActiveTransporter).GetField("contents", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activePod, podInfo);

    var podCargo = MakeSyntheticThing(203, 15);
    var innerListField = typeof(ThingOwner<Thing>).GetField("innerList", BindingFlags.Instance | BindingFlags.NonPublic)!;
    ((List<Thing>)innerListField.GetValue(podInfo.innerContainer)!).Add(podCargo);
    ((List<Thing>)innerListField.GetValue(skyfaller.innerContainer)!).Add(activePod);

    UniversalWindowSideEffectRelay.ReassignFreshHostThingIds(skyfaller, () => nextHostId++);
    Assert(skyfaller.thingIDNumber == 5003 && activePod.thingIDNumber == 5004 && podCargo.thingIDNumber == 5005,
        $"Nested IThingHolder IDs must all be reassigned cleanly, got ({skyfaller.thingIDNumber}, {activePod.thingIDNumber}, {podCargo.thingIDNumber})");

    // 4. Consecutive shop clicks with advanceBaseline: true (no stale point diff re-send)
    var prevGame = Current.Game;
    UniversalConfigDialogRelay.ResetForTest();
    try
    {
        var emissions = new List<(bool isClient, int mapId, ColonyStateActionKind kind, int targetId, int intParam, string defName, string xml)>();
        UniversalConfigDialogRelay.TestEmitOverride = (isClient, mapId, kind, targetId, intParam, defName, xml) =>
            emissions.Add((isClient, mapId, kind, targetId, intParam, defName, xml));

        var fm = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
        typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fm, new List<Faction>());

        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        world.factionManager = fm;
        world.components = new List<WorldComponent>();

        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map>());
        game.currentMapIndex = -1;
        var shopComp = new StatefulModGameComponent(game) { Stage = 1000 };
        game.World = world;
        game.components = new List<GameComponent> { shopComp };
        game.playSettings = new PlaySettings();
        game.researchManager = new ResearchManager();
        Current.Game = game;

        var shopWin = (OtherDummyWindow)RuntimeHelpers.GetUninitializedObject(typeof(OtherDummyWindow));
        UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(shopWin);

        // Click 1: deduct 100 -> 900
        shopComp.Stage = 900;
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(shopWin, advanceBaseline: true);
        Assert(emissions.Count == 1 && emissions[0].intParam == 0 && emissions[0].xml.Contains("<stage>900</stage>"),
            "Click 1 must emit Stage=900 diff");

        // Click 2 without closing: deduct 100 -> 800
        shopComp.Stage = 800;
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(shopWin, advanceBaseline: true);
        Assert(emissions.Count == 2 && emissions[1].intParam == 0 && emissions[1].xml.Contains("<stage>800</stage>"),
            "Click 2 must emit Stage=800 diff without re-sending Stage=900");

        // Close without further edits: 0 packets
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(shopWin, advanceBaseline: false);
        Assert(emissions.Count == 2, "Closing shop after baseline advance must emit 0 packets");
    }
    finally
    {
        Current.Game = prevGame;
        UniversalConfigDialogRelay.ResetForTest();
    }

    // 5. Harmony patch resolution on RimWorld 1.7 (.NET 10 DeclaredMethod compliance)
    var harmony = new Harmony("rimcoop.test.arch_u20_patches");
    try
    {
        UniversalConfigDialogRelay.EnsurePatched(harmony);
        var innerGui = AccessTools.DeclaredMethod(typeof(Window), "InnerWindowOnGUI", new[] { typeof(int) });
        var incExec = AccessTools.DeclaredMethod(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute), new[] { typeof(IncidentParms) });
        var dropNear = AccessTools.DeclaredMethod(
            typeof(DropPodUtility),
            nameof(DropPodUtility.DropThingsNear),
            new[]
            {
                typeof(IntVec3), typeof(Map), typeof(IEnumerable<Thing>), typeof(int),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(Faction)
            });
        var genSpawn = AccessTools.DeclaredMethod(
            typeof(GenSpawn),
            nameof(GenSpawn.Spawn),
            new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4),
                typeof(WipeMode), typeof(bool), typeof(bool)
            });
        Assert(innerGui != null && Harmony.GetPatchInfo(innerGui)?.Prefixes.Count > 0 && Harmony.GetPatchInfo(innerGui)?.Finalizers.Count > 0,
            "Window.InnerWindowOnGUI must be patched with Prefix + Finalizer");
        Assert(incExec != null && Harmony.GetPatchInfo(incExec)?.Prefixes.Count > 0,
            "IncidentWorker.TryExecute must be patched with Prefix");
        Assert(dropNear != null && Harmony.GetPatchInfo(dropNear)?.Prefixes.Count > 0,
            "DropPodUtility.DropThingsNear must be patched with Prefix");
        Assert(genSpawn != null && Harmony.GetPatchInfo(genSpawn)?.Prefixes.Count > 0,
            "GenSpawn.Spawn must be patched with Prefix");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.arch_u20_patches");
        typeof(UniversalConfigDialogRelay).GetField("_patched", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
    }
});

RunTest("UL10_GizmoSliderSync_EmptyHostSelector_UsesRemoteActionContext", () =>
{
    var prevGame = Current.Game;
    var rootField = typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.NonPublic)!;
    var prevRoot = rootField.GetValue(null);
    try
    {
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 4;
        map.listerThings = new ListerThings(ListerThingsUse.Global);

        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });
        game.currentMapIndex = 0;

        var uiRoot = (UIRoot_Play)RuntimeHelpers.GetUninitializedObject(typeof(UIRoot_Play));
        uiRoot.mapUI = (MapInterface)RuntimeHelpers.GetUninitializedObject(typeof(MapInterface));
        uiRoot.mapUI.selector = new Selector(); // Host selection is EMPTY (Count == 0)
        uiRoot.mapUI.targeter = new Targeter();
        uiRoot.mapUI.designatorManager = new DesignatorManager();

        var rootPlay = (Root_Play)RuntimeHelpers.GetUninitializedObject(typeof(Root_Play));
        rootPlay.uiRoot = uiRoot;
        rootField.SetValue(null, rootPlay);
        Current.Game = game;

        var slider = new FakeSelectionGatedSlider { TargetValue = 1.0f, TitleText = "Fuel target" };
        var building = (FakeSelectionGatedSliderThing)RuntimeHelpers.GetUninitializedObject(typeof(FakeSelectionGatedSliderThing));
        building.thingIDNumber = 9001;
        building.Slider = slider;
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(building, (sbyte)0);
        map.listerThings.AllThings.Add(building);

        Assert(Find.Selector.SelectedObjects.Count == 0, "Host selector must start empty");
        Assert(!building.GetGizmos().Any(), "Selection-gated gizmo must not yield when Host selector is empty");

        string payload = UniversalGizmoSliderSync.EncodeSliderPayload(
            typeof(FakeSelectionGatedSlider).FullName!,
            "Fuel target",
            slider.Order,
            0.5f,
            new[] { 9001 });
        var act = new ColonyStateActionPayload(
            1, 4, 1, ColonyStateActionKind.UniversalGizmoSlider, 9001, BitConverter.SingleToInt32Bits(0.5f), nameof(FakeSelectionGatedSlider), payload);

        Assert(UniversalGizmoSliderSync.TryApplyAction(act, isHost: false),
            "TryApplyAction must locate selection-gated gizmo via RemoteActionContext when Host selector is empty");
        Assert(Math.Abs(slider.TargetValue - 0.5f) < 0.0001f, $"Expected TargetValue=0.5f, got {slider.TargetValue}");
        Assert(Find.Selector.SelectedObjects.Count == 0, "Host selector must be restored to empty after TryApplyAction");

        UniversalGizmoSliderSync.ExecuteSliderToggleAutoRefuel(
            building,
            typeof(FakeSelectionGatedSlider).FullName!,
            "Fuel target",
            slider.Order);
        Assert(slider.AutoRefuel, "ExecuteSliderToggleAutoRefuel must invoke ToggleAutoRefuel via RemoteActionContext");
        Assert(Find.Selector.SelectedObjects.Count == 0, "Host selector must be restored to empty after ToggleAutoRefuel");
    }
    finally
    {
        Current.Game = prevGame;
        rootField.SetValue(null, prevRoot);
    }
});

RunTest("Item32_ResearchAndGravEngine_MirrorSyncPatches_Coverage", () =>
{
    var harmony = new Harmony("rimcoop.test.sync_research_patches");
    try
    {
        MirrorSyncPatches.ApplyAll(harmony);

        // Universal Layer 2: ResearchManager no longer installs 5 separate Postfix patches;
        // HostSyncPublisher.ComputeResearchSignature detects all progress/techprint/knowledge/project mutations with 0 patches.
        var rm = new ResearchManager();
        var p1 = new ResearchProjectDef { defName = "RimCoop_TestProj_Alpha" };
        var progField = typeof(ResearchManager).GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var techField = typeof(ResearchManager).GetField("techprints", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var knowField = typeof(ResearchManager).GetField("anomalyKnowledge", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var curField = typeof(ResearchManager).GetField("currentProj", BindingFlags.Instance | BindingFlags.NonPublic)!;

        ulong s0 = HostSyncPublisher.ComputeResearchSignature(rm);
        curField.SetValue(rm, p1);
        ulong s1 = HostSyncPublisher.ComputeResearchSignature(rm);
        ((Dictionary<ResearchProjectDef, float>)progField.GetValue(rm)!)[p1] = 250f;
        ulong s2 = HostSyncPublisher.ComputeResearchSignature(rm);
        ((Dictionary<ResearchProjectDef, int>)techField.GetValue(rm)!)[p1] = 2;
        ulong s3 = HostSyncPublisher.ComputeResearchSignature(rm);
        ((Dictionary<ResearchProjectDef, float>)knowField.GetValue(rm)!)[p1] = 12.5f;
        ulong s4 = HostSyncPublisher.ComputeResearchSignature(rm);
        rm.gravEngineInspected = true;
        ulong s5 = HostSyncPublisher.ComputeResearchSignature(rm);

        Assert(s0 != s1 && s1 != s2 && s2 != s3 && s3 != s4 && s4 != s5,
            "HostSyncPublisher.ComputeResearchSignature must detect project, progress, techprint, anomalyKnowledge, and gravEngineInspected changes");

        var gravInspect = AccessTools.DeclaredMethod(typeof(Building_GravEngine), nameof(Building_GravEngine.Inspect), new[] { typeof(bool) });
        Assert(gravInspect != null && Harmony.GetPatchInfo(gravInspect)?.Postfixes.Count > 0,
            "Building_GravEngine.Inspect(bool) must be patched with Postfix");

        var setFoundation = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetFoundation), new[] { typeof(IntVec3), typeof(TerrainDef) });
        var remFoundation = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.RemoveFoundation), new[] { typeof(IntVec3), typeof(bool) });
        Assert(setFoundation != null && Harmony.GetPatchInfo(setFoundation)?.Postfixes.Count > 0,
            "TerrainGrid.SetFoundation must be patched with Postfix");
        Assert(remFoundation != null && Harmony.GetPatchInfo(remFoundation)?.Postfixes.Count > 0,
            "TerrainGrid.RemoveFoundation must be patched with Postfix");
    }
    finally
    {
        ThingScribeSerializer.IsKeepCompsPatchInstalled = false;
        harmony.UnpatchAll("rimcoop.test.sync_research_patches");
        typeof(MirrorSyncPatches).GetField("_patched", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
        typeof(WorldEventSync).GetField("_patched", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
    }
});

RunTest("Item30_RitualRoleAssignments_AnimalAndPreassignOverride", () =>
{
    var prevGame = Current.Game;
    var savePathField = typeof(GenFilePaths).GetField("saveDataPath", BindingFlags.Static | BindingFlags.NonPublic)!;
    var modsPathField = typeof(GenFilePaths).GetField("modsFolderPath", BindingFlags.Static | BindingFlags.NonPublic)!;
    var officialModsPathField = typeof(GenFilePaths).GetField("officialModsFolderPath", BindingFlags.Static | BindingFlags.NonPublic)!;
    string? prevSavePath = (string?)savePathField.GetValue(null);
    string? prevModsPath = (string?)modsPathField.GetValue(null);
    string? prevOfficialModsPath = (string?)officialModsPathField.GetValue(null);
    string? prevUnityDataPath = UnityData.dataPath;
    string tempSaveDir = Path.Combine(Path.GetTempPath(), $"rimcoop_ritualcheck_{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(tempSaveDir);
        Directory.CreateDirectory(Path.Combine(tempSaveDir, "Mods"));
        string coreAboutDir = Path.Combine(tempSaveDir, "Data", "Core", "About");
        Directory.CreateDirectory(coreAboutDir);
        File.WriteAllText(
            Path.Combine(coreAboutDir, "About.xml"),
            "<ModMetaData><packageId>ludeon.rimworld</packageId><name>Core</name><supportedVersions><li>1.7</li></supportedVersions></ModMetaData>");
        UnityData.dataPath = Path.Combine(tempSaveDir, "RimWorld_Data");
        savePathField.SetValue(null, tempSaveDir);
        modsPathField.SetValue(null, Path.Combine(tempSaveDir, "Mods"));
        officialModsPathField.SetValue(null, Path.Combine(tempSaveDir, "Data"));

        var playerFaction = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        playerFaction.loadID = 1;
        playerFaction.def = new FactionDef { isPlayer = true };
        playerFaction.ideos = new FactionIdeosTracker(playerFaction);

        var fm = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
        typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fm, new List<Faction> { playerFaction });
        typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fm, playerFaction);

        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        world.factionManager = fm;

        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map>());
        game.currentMapIndex = -1;
        game.World = world;
        Current.Game = game;

        var organicFlesh = new FleshTypeDef { defName = "Normal_Test", isOrganic = true };
        var fleshTypeField = typeof(RaceProperties).GetField("fleshType", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Pawn MakeRitualPawn(int id, bool isAnimal)
        {
            var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            p.thingIDNumber = id;
            var race = new RaceProperties
            {
                intelligence = isAnimal ? Intelligence.Animal : Intelligence.Humanlike
            };
            fleshTypeField.SetValue(race, organicFlesh);
            p.def = new ThingDef { race = race };
            typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, playerFaction);
            p.health = new Pawn_HealthTracker(p) { hediffSet = new HediffSet(p) };
            p.mindState = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
            p.mindState.mentalStateHandler = (Verse.AI.MentalStateHandler)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.MentalStateHandler));
            return p;
        }

        var colonistA = MakeRitualPawn(301, isAnimal: false);
        var colonistB = MakeRitualPawn(302, isAnimal: false);
        var spectatorC = MakeRitualPawn(303, isAnimal: false);
        var animalElsa = MakeRitualPawn(304, isAnimal: true);

        var priestRole = new FakeTestRitualRole { id = "moralist", maxCount = 1, IsAnimalRole = false };
        var sacrificeRole = new FakeTestRitualRole { id = "sacrifice", maxCount = 1, IsAnimalRole = true };
        var behaviorDef = new RitualBehaviorDef { roles = new List<RitualRole> { priestRole, sacrificeRole } };
        var ritual = (Precept_Ritual)RuntimeHelpers.GetUninitializedObject(typeof(Precept_Ritual));
        ritual.def = new PreceptDef { allowSpectatorsFromOtherIdeos = true };
        ritual.behavior = new FakeTestRitualBehaviorWorker { def = behaviorDef };

        var allPawns = new List<Pawn> { colonistA, colonistB, spectatorC, animalElsa };
        var assignments = new RitualRoleAssignments(ritual, TargetInfo.Invalid);
        assignments.Setup(allPawns, new List<Pawn>(), null, null, colonistA);

        // Simulate Setup/FillPawns pre-assigning colonistA to maxCount=1 priestRole and spectatorC as spectator
        Assert(assignments.TryAssign(colonistA, priestRole, out _), "Pre-assign colonistA to maxCount=1 role");
        Assert(assignments.TryAssignSpectate(spectatorC), "Pre-assign spectatorC");

        var resolvedRoles = new Dictionary<string, List<Pawn>>(StringComparer.Ordinal)
        {
            ["moralist"] = new List<Pawn> { colonistB },
            ["sacrifice"] = new List<Pawn> { animalElsa }
        };
        var resolvedSpectators = new List<Pawn> { colonistA };

        RitualAndLaunchSync.ApplyClientRitualAssignments(assignments, resolvedRoles, resolvedSpectators);

        Assert(ReferenceEquals(assignments.FirstAssignedPawn(priestRole), colonistB),
            "Client-selected colonistB must override maxCount=1 pre-assignment");
        Assert(ReferenceEquals(assignments.FirstAssignedPawn(sacrificeRole), animalElsa),
            "Client-selected animal sacrifice Elsa must be assigned cleanly");
        Assert(assignments.PawnSpectating(colonistA) && !assignments.PawnSpectating(spectatorC),
            "Spectator list must match client exactly after clearing pre-assignments");
        Assert(assignments.Participants.Contains(animalElsa) &&
               assignments.Participants.Contains(colonistB) &&
               assignments.Participants.Contains(colonistA) &&
               !assignments.Participants.Contains(spectatorC),
            "Participants must include animal sacrifice + exact client roles/spectators without stale pre-assignments");
    }
    finally
    {
        Current.Game = prevGame;
        UnityData.dataPath = prevUnityDataPath;
        savePathField.SetValue(null, prevSavePath);
        modsPathField.SetValue(null, prevModsPath);
        officialModsPathField.SetValue(null, prevOfficialModsPath);
        try { if (Directory.Exists(tempSaveDir)) Directory.Delete(tempSaveDir, recursive: true); } catch { }
    }
});

// ==================== 39. ARCH-P0 KeepComps In-Place Identity & PowerNet Connector Reload ====================
RunTest("ArchP0_KeepComps_InPlaceIdentityAndPowerNetConnectorReload", () =>
{
    var harmony = new Harmony("rimcoop.tests.keepcomps");
    var initCompsMethod = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps));
    Assert(initCompsMethod != null, "ThingWithComps.InitializeComps must resolve");
    bool prevInstalled = ThingScribeSerializer.IsKeepCompsPatchInstalled;
    var prevGame = Current.Game;

    var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
    map.uniqueID = 3901;
    map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
    map.cellIndices = new CellIndices(map);
    map.thingGrid = new ThingGrid(map);
    map.mapDrawer = (MapDrawer)RuntimeHelpers.GetUninitializedObject(typeof(MapDrawer));
    map.listerThings = new ListerThings(ListerThingsUse.Global);
    map.listerBuildings = new ListerBuildings();
    map.powerNetGrid = new PowerNetGrid(map);
    map.powerNetManager = new PowerNetManager(map);
    var overlayDrawer = (OverlayDrawer)RuntimeHelpers.GetUninitializedObject(typeof(OverlayDrawer));
    typeof(OverlayDrawer).GetField("overlaysToDraw", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(overlayDrawer, new Dictionary<Thing, OverlayTypes>());
    typeof(OverlayDrawer).GetField("overlayHandles", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(overlayDrawer, new Dictionary<Thing, ThingOverlaysHandle>());
    map.overlayDrawer = overlayDrawer;
    var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
    var facMgr = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
    typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(facMgr, new List<Faction>());
    world.factionManager = facMgr;
    var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
    typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
    game.currentMapIndex = 0;
    game.World = world;
    Current.Game = game;

    harmony.Patch(
        initCompsMethod!,
        prefix: new HarmonyMethod(typeof(ThingScribeSerializer), nameof(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix)));
    ThingScribeSerializer.IsKeepCompsPatchInstalled = true;

    try
    {
        var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Part A: Custom ThingComp preserves exact object reference in place with 0 PostDeSpawn / 0 PostSpawnSetup churn
        var bldDef = DefDatabase<ThingDef>.GetNamedSilentFail("TestKeepCompBench");
        if (bldDef == null)
        {
            bldDef = new ThingDef
            {
                defName = "TestKeepCompBench",
                thingClass = typeof(FakeKeepCompBuilding),
                category = ThingCategory.Building,
                drawerType = DrawerType.RealtimeOnly,
                useHitPoints = false,
                comps = new List<CompProperties>
                {
                    new() { compClass = typeof(FakeKeepStatefulComp) }
                }
            };
            DefDatabase<ThingDef>.Add(bldDef);
        }

        var clientBld = new FakeKeepCompBuilding { def = bldDef, thingIDNumber = 39010 };
        clientBld.InitializeComps();
        mapIdxField.SetValue(clientBld, (sbyte)0);
        map.listerThings.AllThings.Add(clientBld);
        var originalComp = clientBld.CachedComp;
        Assert(originalComp != null, "Client building has initial FakeKeepStatefulComp");
        originalComp!.RuntimeTransientHandle = "KeepAliveTransientRef";

        var hostBld = new FakeKeepCompBuilding { def = bldDef, thingIDNumber = 39010 };
        hostBld.InitializeComps();
        hostBld.CachedComp!.Charge = 92;
        hostBld.CachedComp.Mode = "Overdrive";
        Assert(ThingScribeSerializer.TrySerializeThing(hostBld, out string benchXml), "Host serializes FakeKeepCompBuilding");

        Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientBld, benchXml, map), "KeepComps TryRefreshThingInPlace succeeds");
        var afterComp = clientBld.GetComp<FakeKeepStatefulComp>();
        Assert(ReferenceEquals(originalComp, afterComp) && ReferenceEquals(originalComp, clientBld.CachedComp),
            "KeepComps must preserve exact ThingComp object reference in place");
        Assert(afterComp!.Charge == 92 && afterComp.Mode == "Overdrive",
            "KeepComps must update Scribe fields on kept ThingComp via PostExposeData");
        Assert(afterComp.RuntimeTransientHandle == "KeepAliveTransientRef" &&
               afterComp.DeSpawnCount == 0 &&
               afterComp.SpawnSetupCount == 0,
            "KeepComps must preserve transient runtime handles with 0 PostDeSpawn and 0 PostSpawnSetup calls");

        // Part B: CompPower connector detaches & reconnects cleanly with 0 duplicate PowerNet registrations, while transmitter keeps PowerNet
        var transProps = new CompProperties_Power { compClass = typeof(CompPowerTrader), transmitsPower = true };
        var transDef = DefDatabase<ThingDef>.GetNamedSilentFail("TestKeepPowerConduit");
        if (transDef == null)
        {
            transDef = new ThingDef
            {
                defName = "TestKeepPowerConduit",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                drawerType = DrawerType.RealtimeOnly,
                useHitPoints = false,
                building = new BuildingProperties(),
                comps = new List<CompProperties> { transProps }
            };
            DefDatabase<ThingDef>.Add(transDef);
        }
        var connProps = new CompProperties_Power { compClass = typeof(CompPowerTrader), transmitsPower = false };
        var connDef = DefDatabase<ThingDef>.GetNamedSilentFail("TestKeepPowerConsole");
        if (connDef == null)
        {
            connDef = new ThingDef
            {
                defName = "TestKeepPowerConsole",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                drawerType = DrawerType.RealtimeOnly,
                useHitPoints = false,
                building = new BuildingProperties { allowWireConnection = true },
                comps = new List<CompProperties> { connProps }
            };
            DefDatabase<ThingDef>.Add(connDef);
        }

        var posField = typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var clientTrans = new Building { def = transDef, thingIDNumber = 39020 };
        posField.SetValue(clientTrans, new IntVec3(4, 0, 4));
        clientTrans.InitializeComps();
        mapIdxField.SetValue(clientTrans, (sbyte)0);
        map.thingGrid.Register(clientTrans);
        map.listerThings.AllThings.Add(clientTrans);
        var clientTransComp = clientTrans.GetComp<CompPower>();
        var powerNet = new PowerNet(new[] { clientTransComp });
        map.powerNetManager.RegisterPowerNet(powerNet);

        var clientConn = new Building { def = connDef, thingIDNumber = 39021 };
        posField.SetValue(clientConn, new IntVec3(6, 0, 4));
        clientConn.InitializeComps();
        mapIdxField.SetValue(clientConn, (sbyte)0);
        map.thingGrid.Register(clientConn);
        map.listerThings.AllThings.Add(clientConn);
        var clientConnComp = clientConn.GetComp<CompPowerTrader>();
        clientConnComp.ConnectToTransmitter(clientTransComp);
        Assert(powerNet.connectors.Count == 1 && clientTransComp.connectChildren.Count == 1,
            "Pre-condition: connector registered once in PowerNet");

        var hostTrans = new Building { def = transDef, thingIDNumber = 39020 };
        mapIdxField.SetValue(hostTrans, (sbyte)0);
        hostTrans.InitializeComps();
        var hostConn = new Building { def = connDef, thingIDNumber = 39021 };
        mapIdxField.SetValue(hostConn, (sbyte)0);
        hostConn.InitializeComps();
        var hostConnComp = hostConn.GetComp<CompPowerTrader>();
        hostConnComp.connectParent = hostTrans.GetComp<CompPower>();
        typeof(CompPowerTrader).GetField("powerOnInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(hostConnComp, false);

        Assert(ThingScribeSerializer.TrySerializeThing(hostConn, out string connXml), "Serialize connected CompPowerTrader");
        Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientConn, connXml, map), "KeepComps refresh CompPowerTrader connector");
        Assert(ReferenceEquals(clientConnComp, clientConn.GetComp<CompPowerTrader>()),
            "CompPowerTrader instance preserved in place");
        Assert(ReferenceEquals(clientConnComp.connectParent, clientTransComp) &&
               powerNet.connectors.Count == 1 &&
               powerNet.powerComps.Count == 2 &&
               clientTransComp.connectChildren?.Count == 1 &&
               !clientConnComp.PowerOn,
            "KeepComps connector reload reconnects cleanly with 0 duplicate PowerNet entries and updated powerOnInt");

        Assert(ThingScribeSerializer.TrySerializeThing(hostTrans, out string transXml), "Serialize transmitter");
        Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientTrans, transXml, map), "KeepComps refresh transmitter");
        Assert(ReferenceEquals(clientTransComp, clientTrans.GetComp<CompPower>()) &&
               ReferenceEquals(clientTransComp.transNet, powerNet) &&
               clientTransComp.connectChildren?.Count == 1,
            "KeepComps transmitter refresh keeps existing PowerNet and connectChildren untouched");
    }
    finally
    {
        ThingScribeSerializer.IsKeepCompsPatchInstalled = prevInstalled;
        harmony.Unpatch(initCompsMethod!, HarmonyPatchType.Prefix, harmony.Id);
        Current.Game = prevGame;
    }
});

// ==================== 40. ARCH-P1 ClientVisualTicker Door Smooth Open/Close Interpolation ====================
RunTest("ArchP1_ClientVisualTicker_DoorSlideOpenAndClose", () =>
{
    var door = (Building_Door)RuntimeHelpers.GetUninitializedObject(typeof(Building_Door));
    var openField = typeof(Building_Door).GetField("openInt", BindingFlags.Instance | BindingFlags.NonPublic)!;

    openField.SetValue(door, true);
    ClientVisualTicker.SetDoorTicksSinceOpen(door, 0);

    Assert(ClientVisualTicker.StepDoorVisualTicks(door, steps: 15, fallbackTicksToOpen: 45),
        "Open door advances ticksSinceOpen from 0 -> 15");
    Assert(ClientVisualTicker.GetDoorTicksSinceOpen(door) == 15, "ticksSinceOpen == 15");

    Assert(ClientVisualTicker.StepDoorVisualTicks(door, steps: 40, fallbackTicksToOpen: 45),
        "Open door clamps ticksSinceOpen at targetMax=45");
    Assert(ClientVisualTicker.GetDoorTicksSinceOpen(door) == 45, "ticksSinceOpen == 45");
    Assert(!ClientVisualTicker.StepDoorVisualTicks(door, steps: 1, fallbackTicksToOpen: 45),
        "Fully opened door returns false on redundant visual step");

    openField.SetValue(door, false);
    Assert(ClientVisualTicker.StepDoorVisualTicks(door, steps: 20, fallbackTicksToOpen: 45),
        "Closing door decrements ticksSinceOpen from 45 -> 25");
    Assert(ClientVisualTicker.GetDoorTicksSinceOpen(door) == 25, "ticksSinceOpen == 25");

    Assert(ClientVisualTicker.StepDoorVisualTicks(door, steps: 30, fallbackTicksToOpen: 45),
        "Closing door clamps ticksSinceOpen at 0");
    Assert(ClientVisualTicker.GetDoorTicksSinceOpen(door) == 0, "ticksSinceOpen == 0");
    Assert(!ClientVisualTicker.StepDoorVisualTicks(door, steps: 1, fallbackTicksToOpen: 45),
        "Fully closed door returns false on redundant visual step");
});

// ==================== 41. ARCH-U20a Extended FactionMeta (Leader, Symmetric Relations & Settlement Mat) ====================
RunTest("ArchU20a_ExtendedFactionMeta_LeaderRelationsAndSettlementMat", () =>
{
    UniversalConfigDialogRelay.ResetForTest();
    var prevGame = Current.Game;
    try
    {
        var facA = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        facA.loadID = 10;
        facA.Name = "Alpha Pact";
        facA.color = new Color(0.2f, 0.3f, 0.4f, 1f);
        var leaderA = MakeFakePawn(41001);
        leaderA.Name = new NameTriple("aria", "Aria", "vance");
        facA.leader = leaderA;

        var facB = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        facB.loadID = 20;
        facB.Name = "Beta Union";
        facB.color = new Color(0.7f, 0.2f, 0.2f, 1f);

        var relField = typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        relField.SetValue(facA, new List<FactionRelation>
        {
            new() { other = facB, baseGoodwill = 0, kind = FactionRelationKind.Neutral }
        });
        relField.SetValue(facB, new List<FactionRelation>
        {
            new() { other = facA, baseGoodwill = 0, kind = FactionRelationKind.Neutral }
        });

        var facMgr = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
        typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(facMgr, new List<Faction> { facA, facB });

        var settlement = (Settlement)RuntimeHelpers.GetUninitializedObject(typeof(Settlement));
        typeof(WorldObject).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settlement, facA);
        var cachedMatField = typeof(Settlement).GetField("cachedMat", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dummyMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        cachedMatField.SetValue(settlement, dummyMat);

        var worldObjects = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
        typeof(WorldObjectsHolder).GetField("settlements", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(worldObjects, new List<Settlement> { settlement });

        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        world.factionManager = facMgr;
        world.worldObjects = worldObjects;
        world.components = new List<WorldComponent>();
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map>());
        game.currentMapIndex = -1;
        game.World = world;
        game.components = new List<GameComponent>();
        game.playSettings = new PlaySettings();
        game.researchManager = new ResearchManager();
        Current.Game = game;

        var emitted = new List<(int TargetId, int Scope, string DefName, string Xml)>();
        UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, targetId, intParam, defName, xml) =>
            emitted.Add((targetId, intParam, defName, xml));

        var win = (FakeZeroPawnWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeZeroPawnWindow));
        UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(win);

        // Mutate leader name, color, and symmetric relation (Dialog_ModifyFaction + Dialog_ModifyFactionRelation)
        facA.color = new Color(0.9f, 0.5f, 0.1f, 1f);
        facA.leader.Name = new NameTriple("Kael", "Sol", "Vance");
        facA.RelationWith(facB).baseGoodwill = 85;
        facA.RelationWith(facB).kind = FactionRelationKind.Ally;
        facB.RelationWith(facA).baseGoodwill = 85;
        facB.RelationWith(facA).kind = FactionRelationKind.Ally;

        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
        Assert(emitted.Count == 1 && emitted[0].Scope == 5 && emitted[0].TargetId == 10,
            $"Symmetric faction relation + leader/color edit must emit exactly 1 deduplicated Scope=5 packet (actual={emitted.Count})");

        // Re-flushing with no further changes emits 0 packets
        UniversalConfigDialogRelay.FlushTrackedWindowDiffs(win, advanceBaseline: true);
        Assert(emitted.Count == 1, "Second flush after advanceBaseline emits 0 duplicate packets");

        // Decode v2 payload and apply onto fresh target factions
        Assert(UniversalConfigDialogRelay.TryDecodeFactionMetaPayload(emitted[0].Xml, out UniversalConfigDialogRelay.FactionMetaPayload decoded),
            "TryDecodeFactionMetaPayload decodes v2 extended payload");
        Assert(decoded.LeaderNameKind == 2 && decoded.LeaderNick == "Sol" &&
               decoded.Relations.Count == 1 && decoded.Relations[0].OtherFactionLoadId == 20 &&
               decoded.Relations[0].BaseGoodwill == 85 && decoded.Relations[0].Kind == FactionRelationKind.Ally,
            "Decoded v2 FactionMetaPayload carries leader NameTriple and changed FactionRelation");

        // Reset live values to old values and apply via ApplyFactionMetaToLive
        facA.color = new Color(0.2f, 0.3f, 0.4f, 1f);
        facA.leader.Name = new NameTriple("aria", "Aria", "vance");
        facA.RelationWith(facB).baseGoodwill = -10;
        facA.RelationWith(facB).kind = FactionRelationKind.Neutral;
        facB.RelationWith(facA).baseGoodwill = -10;
        facB.RelationWith(facA).kind = FactionRelationKind.Neutral;
        Assert(cachedMatField.GetValue(settlement) != null, "Pre-condition: Settlement.cachedMat is populated");

        UniversalConfigDialogRelay.ApplyFactionMetaToLive(facA, decoded, new[] { facA, facB });
        Assert(facA.leader.Name is NameTriple nt && nt.Nick == "Sol" &&
               facA.RelationWith(facB).baseGoodwill == 85 &&
               facA.RelationWith(facB).kind == FactionRelationKind.Ally &&
               facB.RelationWith(facA).baseGoodwill == 85 &&
               facB.RelationWith(facA).kind == FactionRelationKind.Ally &&
               cachedMatField.GetValue(settlement) == null,
            "ApplyFactionMetaToLive updates leader name, symmetric goodwill/kind on both factions, and clears Settlement.cachedMat");
    }
    finally
    {
        UniversalConfigDialogRelay.ResetForTest();
        Current.Game = prevGame;
    }
});

// ==================== 42. ARCH-U20b Deferred Post-GenSpawn Cargo Capture & Scope=8 LaunchThingsOfType ====================
RunTest("ArchU20b_DeferredPostGenSpawnMutationAndLaunchThingsScope8", () =>
{
    UniversalConfigDialogRelay.ResetForTest();
    var prevGame = Current.Game;
    try
    {
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 4201;
        map.components = new List<MapComponent>();
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var ptsComp = new StatefulModGameComponent(game) { Stage = 100 };
        game.components = new List<GameComponent> { ptsComp };
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
        game.currentMapIndex = 0;
        game.playSettings = new PlaySettings();
        game.researchManager = new ResearchManager();
        Current.Game = game;

        var emitted = new List<(int MapId, int TargetId, int Scope, string DefName, string Xml)>();
        UniversalConfigDialogRelay.TestEmitOverride = (_, mapId, _, targetId, intParam, defName, xml) =>
            emitted.Add((mapId, targetId, intParam, defName, xml));

        var flyerDef = new ThingDef
        {
            defName = "CMC_TestDeliveryAirplane",
            thingClass = typeof(FakeDeliveryFlyerThing),
            category = ThingCategory.Ethereal,
            destroyable = true,
            useHitPoints = false
        };
        if (DefDatabase<ThingDef>.GetNamedSilentFail(flyerDef.defName) == null)
            DefDatabase<ThingDef>.Add(flyerDef);

        var shopWin = (FakeZeroPawnWindow)RuntimeHelpers.GetUninitializedObject(typeof(FakeZeroPawnWindow));
        UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(shopWin);

        FakeDeliveryFlyerThing? createdFlyer = null;
        UniversalConfigDialogRelay.SimulateModWindowGuiFrameForTest(shopWin, () =>
        {
            // 1. GenSpawn.Spawn is called BEFORE SetupFlight attaches cargo AND before post-spawn point deduction
            createdFlyer = new FakeDeliveryFlyerThing { def = flyerDef, thingIDNumber = 42999, CargoManifest = "EMPTY_BEFORE_SETUP" };
            bool allowOriginal = UniversalConfigDialogRelay.InvokeGenSpawnPrefixForTest(
                createdFlyer,
                new IntVec3(12, 0, 18),
                map,
                Rot4.East,
                WipeMode.Vanish,
                forbidLeavings: false,
                out Thing retThing);
            Assert(!allowOriginal && ReferenceEquals(retThing, createdFlyer) && !createdFlyer.Destroyed,
                "GenSpawn_Spawn_Prefix suppresses client spawn while keeping flyer alive until GUI frame finalizer");

            // 2. Post-GenSpawn SetupFlight attaches cargo + GameComponent deducts points
            createdFlyer.CargoManifest = "CMC_Cargo_ChargeRifle_x3";
            ptsComp.Stage = 60;
        });

        Assert(createdFlyer != null && createdFlyer.Destroyed,
            "Deferred client flyer instance is destroyed cleanly at end of GUI frame");
        Assert(emitted.Count == 2 && emitted[0].Scope == 0 && emitted[1].Scope == 7,
            $"End-of-frame finalizer must emit Scope=0 point diff then Scope=7 direct spawn (actual={emitted.Count})");
        Assert(UniversalWindowSideEffectRelay.TryDecodeWindowSpawnBatchPayload(emitted[1].Xml, out var batch) &&
               batch.Mode == 1 &&
               batch.CellX == 12 &&
               batch.CellZ == 18 &&
               batch.ThingXmls.Count == 1 &&
               batch.ThingXmls[0].Contains("CMC_Cargo_ChargeRifle_x3", StringComparison.Ordinal),
            "Deferred Scope=7 ThingXml must capture post-GenSpawn SetupFlight CargoManifest mutation");

        // Part B: Scope=8 TradeUtility.LaunchThingsOfType (CeleTech Window_TradeShuttle early-call silver fee)
        emitted.Clear();
        var silverDef = DefDatabase<ThingDef>.GetNamedSilentFail("Silver") ?? new ThingDef { defName = "Silver" };
        UniversalConfigDialogRelay.SimulateModWindowGuiFrameForTest(shopWin, () =>
        {
            bool allowSilverDestroy = UniversalConfigDialogRelay.InvokeLaunchThingsPrefixForTest(silverDef, 350, map, trader: null);
            Assert(!allowSilverDestroy, "Window LaunchThingsOfType(trader=null) must be intercepted on Client");

            var dummyTrader = (TradeShip)RuntimeHelpers.GetUninitializedObject(typeof(TradeShip));
            bool allowTradeShip = UniversalConfigDialogRelay.InvokeLaunchThingsPrefixForTest(silverDef, 100, map, trader: dummyTrader);
            Assert(allowTradeShip, "TradeShip-backed LaunchThingsOfType must not be hijacked by Scope=8");
        });

        Assert(emitted.Count == 1 &&
               emitted[0].Scope == 8 &&
               emitted[0].MapId == 4201 &&
               emitted[0].TargetId == 350 &&
               emitted[0].DefName == "Silver",
            "Scope=8 emits authoritative LaunchThingsOfType(Silver, 350) action to Host");
    }
    finally
    {
        UniversalConfigDialogRelay.ResetForTest();
        Current.Game = prevGame;
    }
});

RunTest("Batch2_UniversalPrimitives_Array_Policy_WoTracker_DeepExposable_LocalFloatMenu_HediffFull", () =>
{
    // 1. Nullable ColorInt? & T[] array wire support + encode/decode roundtrip
    Assert(UniversalActionRelay.IsWireTypeSupported(typeof(ColorInt?), isTarget: false), "Nullable ColorInt? must be supported");
    Assert(UniversalActionRelay.IsWireTypeSupported(typeof(int[]), isTarget: false), "1D int[] array must be supported");
    Assert(UniversalActionRelay.IsWireTypeSupported(typeof(GlobalTargetInfo[]), isTarget: false), "1D GlobalTargetInfo[] array must be supported");

    int mapId = -1;
    var srcArr = new[] { 11, 22, 33 };
    Assert(UniversalActionRelay.TryEncodeValue(srcArr, out var encodedArr, ref mapId), "Encode int[] must succeed");
    Assert(UniversalActionRelay.TryDecodeValue(encodedArr, typeof(int[]), -1, out var decodedArrObj) &&
           decodedArrObj is int[] decArr && decArr.Length == 3 && decArr[0] == 11 && decArr[2] == 33,
        "Decode int[] roundtrip must preserve values");

    // 2. Policy & WorldObjectTracker wire codec roundtrip
    var policyVal = RelayArgValue.FromPolicy(2, 42);
    var woTrackerVal = RelayArgValue.FromWorldObjectTracker(77, "Vehicles.World.VehicleCaravan_PathFollower");
    var env = new RelayCallEnvelope(
        "Fake.Method()", RelayMode.HostAndBroadcast, woTrackerVal, new[] { policyVal });
    byte[] envBytes = UniversalRelayCodec.EncodeEnvelope(env);
    Assert(UniversalRelayCodec.TryDecodeEnvelope(envBytes, out var envOut) &&
           envOut.Target.Kind == RelayArgKind.WorldObjectTracker &&
           envOut.Target.IntA == 77 &&
           envOut.Target.StrA == "Vehicles.World.VehicleCaravan_PathFollower" &&
           envOut.Args.Length == 1 &&
           envOut.Args[0].Kind == RelayArgKind.Policy &&
           envOut.Args[0].IntA == 2 &&
           envOut.Args[0].IntB == 42,
        "Policy & WorldObjectTracker wire codec roundtrip must match");

    // 3. Polymorphic Scribe_Deep roundtrip for abstract base hierarchy
    FakeAbstractPolymorphicBase srcPoly = new FakeConcretePolymorphicChild { Code = 7, Tag = "ArrivalTest" };
    Assert(ThingScribeSerializer.TrySerializeDeepExposable(srcPoly, out string deepXml) &&
           deepXml.Contains("FakeConcretePolymorphicChild", StringComparison.Ordinal),
        "TrySerializeDeepExposable must preserve concrete class name");
    Assert(ThingScribeSerializer.TryDeserializeDeepExposable<FakeAbstractPolymorphicBase>(deepXml, null, out var decPoly) &&
           decPoly is FakeConcretePolymorphicChild decChild &&
           decChild.Code == 7 &&
           decChild.Tag == "ArrivalTest",
        "TryDeserializeDeepExposable must reconstruct concrete subclass");

    // 4. RemotePromptKind.LocalFloatMenuReplay roundtrip
    var fmReplay = new RemoteLocalFloatMenuReplay(
        1234L,
        0,
        10,
        20,
        new[] { 42 },
        "Open Mod Menu",
        1);
    byte[] fmBytes = RemotePromptProtocol.EncodeLocalFloatMenuReplay(fmReplay);
    Assert(RemotePromptProtocol.TryDecodeLocalFloatMenuReplay(fmBytes, out var fmOut) &&
           fmOut != null &&
           fmOut.HostEpoch == 1234L &&
           fmOut.MapId == 0 &&
           fmOut.ClickCellX == 10 &&
           fmOut.ClickCellZ == 20 &&
           fmOut.SelectedPawnIds.Length == 1 &&
           fmOut.SelectedPawnIds[0] == 42 &&
           fmOut.OptionLabel == "Open Mod Menu" &&
           fmOut.OptionIndex == 1,
        "RemoteLocalFloatMenuReplay codec roundtrip must match");

    // 5. ExposableDiffSession newly-added non-core Hediff "FULL:" detection & GenericITabCompSync apply
    var prevGame = Current.Game;
    try
    {
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        typeof(Map).GetField("uniqueID")?.SetValue(map, 4301);
        var listerThings = new ListerThings(ListerThingsUse.Region);
        typeof(Map).GetField("listerThings")?.SetValue(map, listerThings);
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(game, new List<Map> { map });
        Current.Game = game;

        var pawn = MakeFakePawn(9801);
        pawn.def = new ThingDef
        {
            defName = "RimCoop_FakeRace",
            race = new RaceProperties { body = new BodyDef { corePart = new BodyPartRecord() } }
        };
        typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(pawn, (sbyte)0);
        var drawTracker = (Pawn_DrawTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_DrawTracker));
        var renderer = (PawnRenderer)RuntimeHelpers.GetUninitializedObject(typeof(PawnRenderer));
        typeof(PawnRenderer).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(renderer, pawn);
        typeof(PawnRenderer).GetField("woundOverlays", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(renderer, new PawnWoundDrawer(pawn));
        drawTracker.renderer = renderer;
        typeof(Pawn).GetField("drawer", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(pawn, drawTracker);
        listerThings.AllThings.Add(pawn);

        var health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        typeof(Pawn_HealthTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(health, pawn);
        health.capacities = new PawnCapacitiesHandler(pawn);
        health.summaryHealth = new SummaryHealthHandler(pawn);
        var hediffSet = new HediffSet(pawn);
        health.hediffSet = hediffSet;
        pawn.health = health;

        var trackedHediffs = ExposableDiffSession.CapturePawnHediffs(pawn, nonCoreOnly: true);
        Assert(trackedHediffs.Count == 0, "Baseline hediffs initially empty");

        var hediffDef = DefDatabase<HediffDef>.GetNamedSilentFail("RimCoop_FakeModHediff")
            ?? new HediffDef { defName = "RimCoop_FakeModHediff", hediffClass = typeof(FakeModBatchHediff) };
        if (DefDatabase<HediffDef>.GetNamedSilentFail("RimCoop_FakeModHediff") == null)
            DefDatabase<HediffDef>.Add(hediffDef);

        var addedHediff = new FakeModBatchHediff
        {
            loadID = 551,
            def = hediffDef,
            pawn = pawn,
            PowerLevel = 99
        };
        hediffSet.hediffs.Add(addedHediff);

        var emittedActions = new List<ColonyStateActionPayload>();
        UniversalConfigDialogRelay.TestEmitOverride = (isClient, mId, kind, tId, iParam, dName, xPayload) =>
        {
            emittedActions.Add(new ColonyStateActionPayload(1L, mId, 0, kind, tId, iParam, dName, xPayload));
        };

        ExposableDiffSession.FlushPawnHediffsDiff(
            4301, pawn, trackedHediffs, isClient: true, advanceBaseline: true, detectAddedNonCoreHediffs: true);

        Assert(emittedActions.Count == 1 &&
               emittedActions[0].Kind == ColonyStateActionKind.PawnHediffScribe &&
               emittedActions[0].IntParam == 551 &&
               GenericITabCompSync.TryDecodeThingCompXmlPayload(emittedActions[0].XmlPayload, out string hTypeName, out string hXml) &&
               hXml.StartsWith("FULL:", StringComparison.Ordinal) &&
               hTypeName.Contains("FakeModBatchHediff", StringComparison.Ordinal),
            "Newly-added non-core Hediff must emit FULL: XML payload");

        // Remove on Pawn and verify GenericITabCompSync apply recreates & adds it cleanly
        if (DefDatabase<PawnCapacityDef>.DefCount == 0)
            DefDatabase<PawnCapacityDef>.Add(new PawnCapacityDef { defName = "RimCoop_FakeCap" });
        hediffSet.hediffs.Remove(addedHediff);
        Assert(GenericITabCompSync.TryApplyAction(emittedActions[0], isHost: true),
            "GenericITabCompSync must apply FULL: Hediff creation");
        Assert(hediffSet.hediffs.Count == 1 &&
               hediffSet.hediffs[0] is FakeModBatchHediff appliedH &&
               appliedH.loadID == 551 &&
               appliedH.PowerLevel == 99,
            "Applied FULL: Hediff must be restored with loadID and exposed state");
    }
    finally
    {
        UniversalConfigDialogRelay.ResetForTest();
        Current.Game = prevGame;
    }
});

// ==================== Test 44: PLAY-06 Non-Core Mod Component Update & Side-Effect Guard ====================
RunTest("Play06_MirrorModComponentUpdate_FilterFaultCircuitBreakerAndSideEffectGuard", () =>
{
    MirrorClientPatches.ResetMirrorModUpdateFaults();
    try
    {
        // 1. Core vanilla RimWorld/Verse component types must remain blocked on Mirror Client,
        // while non-core Mod component types are allowed to run their frame Update().
        Assert(!MirrorClientPatches.ShouldRunMirrorComponentUpdate(null), "Null component type must not run");
        Assert(!MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(GameComponent_OnetimeNotification)),
            "Core RimWorld GameComponent must remain blocked on Mirror Client");
        Assert(!MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(MapComponent)),
            "Core Verse MapComponent must remain blocked on Mirror Client");
        Assert(!MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(WorldComponent)),
            "Core RimWorld.Planet WorldComponent must remain blocked on Mirror Client");
        Assert(MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(FakeKeepStatefulComp)),
            "Non-core Mod component type must be eligible for Mirror Client Update()");

        // 2. Running a healthy non-core Mod update sets IsRunningMirrorModComponentUpdate during execution
        // and restores it to false afterward.
        bool sawGuardActive = false;
        Assert(!MirrorClientPatches.IsRunningMirrorModComponentUpdate, "Guard must be false before update");
        bool ok = MirrorClientPatches.RunMirrorModComponentUpdateSafely(typeof(FakeKeepStatefulComp), () =>
        {
            sawGuardActive = MirrorClientPatches.IsRunningMirrorModComponentUpdate;
        });
        Assert(ok && sawGuardActive && !MirrorClientPatches.IsRunningMirrorModComponentUpdate,
            "Healthy Mod component update must set guard true inside callback and restore false after");

        // 3. Two transient faults followed by a success must reset the consecutive fault counter (not tripped).
        for (int i = 0; i < MirrorClientPatches.MaxConsecutiveMirrorUpdateFaults - 1; i++)
        {
            bool r = MirrorClientPatches.RunMirrorModComponentUpdateSafely(typeof(FakeKeepStatefulComp),
                () => throw new InvalidOperationException("transient"));
            Assert(!r && !MirrorClientPatches.IsRunningMirrorModComponentUpdate,
                "Faulted update must return false and restore guard in finally");
            Assert(!MirrorClientPatches.IsMirrorComponentUpdateFaulted(typeof(FakeKeepStatefulComp)),
                "Circuit breaker must not trip before reaching MaxConsecutiveMirrorUpdateFaults");
        }
        Assert(MirrorClientPatches.RunMirrorModComponentUpdateSafely(typeof(FakeKeepStatefulComp), () => { }),
            "Successful update must reset consecutive fault counter");

        // 4. Three consecutive faults must trip the circuit breaker and prevent further invocations.
        for (int i = 0; i < MirrorClientPatches.MaxConsecutiveMirrorUpdateFaults; i++)
        {
            MirrorClientPatches.RunMirrorModComponentUpdateSafely(typeof(FakeKeepStatefulComp),
                () => throw new NullReferenceException("persistent fault"));
        }
        Assert(MirrorClientPatches.IsMirrorComponentUpdateFaulted(typeof(FakeKeepStatefulComp)),
            "Circuit breaker must trip after 3 consecutive faults");
        Assert(!MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(FakeKeepStatefulComp)),
            "Tripped component type must be skipped by ShouldRunMirrorComponentUpdate");

        int postTripCalls = 0;
        Assert(!MirrorClientPatches.RunMirrorModComponentUpdateSafely(typeof(FakeKeepStatefulComp), () => postTripCalls++),
            "Tripped component type must not execute again");
        Assert(postTripCalls == 0, "Tripped component callback must not be invoked");

        // 5. Reset restores eligibility cleanly.
        MirrorClientPatches.ResetMirrorModUpdateFaults();
        Assert(MirrorClientPatches.ShouldRunMirrorComponentUpdate(typeof(FakeKeepStatefulComp)),
            "ResetMirrorModUpdateFaults must clear tripped circuit breaker");

        // 6. Side-effect guard suppresses accidental world mutations during Mirror Mod Update() only.
        Assert(UniversalWindowSideEffectRelay.ShouldSuppressMirrorModUpdateSideEffect(true, false, true),
            "Must suppress accidental world mutations during Mirror Client Mod Update()");
        Assert(!UniversalWindowSideEffectRelay.ShouldSuppressMirrorModUpdateSideEffect(false, false, true),
            "Must not suppress on Host / single-player");
        Assert(!UniversalWindowSideEffectRelay.ShouldSuppressMirrorModUpdateSideEffect(true, true, true),
            "Must not suppress while applying remote Host sync");
        Assert(!UniversalWindowSideEffectRelay.ShouldSuppressMirrorModUpdateSideEffect(true, false, false),
            "Must not suppress outside Mod component Update()");
    }
    finally
    {
        MirrorClientPatches.ResetMirrorModUpdateFaults();
    }
});

// ==================== Test 45: PLAY-02 Host Prompt / ImmediateWindow / Message / Camera Isolation ====================
RunTest("Play02_RemotePromptHostIsolation_ImmediateWindowMessageAndCameraGuard", () =>
{
    var routedMessages = new List<(int PeerId, long Epoch, int MapId, string Text)>();
    RemotePromptBridge.TestUnicastMessageOverride = (peerId, epoch, mapId, text) =>
        routedMessages.Add((peerId, epoch, mapId, text));
    try
    {
        var immediateWin = (Window)RuntimeHelpers.GetUninitializedObject(typeof(ImmediateWindow));
        var genericWin = (Window)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));

        // Outside capture scope: nothing intercepted, nothing routed, camera jump allowed.
        Assert(!RemotePromptBridge.IsCapturingHostPrompt, "Capture scope must be inactive initially");
        Assert(!RemotePromptBridge.TryInterceptWindowAdd(immediateWin), "ImmediateWindow must not be intercepted outside capture");
        Assert(!RemotePromptBridge.TryRouteHostMessageToPromptPeer("ignored", 5), "Messages must not route outside capture");
        Assert(!RemotePromptBridge.ShouldSuppressHostCameraJump(isHost: true, isCapturingHostPrompt: false),
            "Host camera jump must be allowed outside capture");
        Assert(!MirrorSyncPatches.ShouldSuppressHostMessageForRemotePrompt(isHost: true, isApplyingRemote: false, isCapturingHostPrompt: false),
            "Host Messages.Message must be allowed outside capture");

        // Inside Host capture scope (e.g., ChoiceLetterOption / DialogOptionInvoke / GizmoInvoke):
        var scope = RemotePromptBridge.EnterHostCapture(peerId: 7, hostEpoch: 42, mapId: 3, Array.Empty<int>());
        try
        {
            Assert(RemotePromptBridge.IsCapturingHostPrompt, "Capture scope must be active");
            Assert(RemotePromptBridge.TryInterceptWindowAdd(immediateWin),
                "ImmediateWindow must be blocked on Host during IsCapturingHostPrompt (PLAY-02)");
            Assert(RemotePromptBridge.TryInterceptWindowAdd(genericWin),
                "Modal/viewer Window must be blocked on Host during IsCapturingHostPrompt (PLAY-02)");

            Assert(MirrorSyncPatches.ShouldSuppressHostMessageForRemotePrompt(isHost: true, isApplyingRemote: false, isCapturingHostPrompt: true),
                "Host Messages.Message must be suppressed during remote prompt capture");
            Assert(!MirrorSyncPatches.ShouldSuppressHostMessageForRemotePrompt(isHost: false, isApplyingRemote: false, isCapturingHostPrompt: true),
                "Non-Host Messages.Message must not be suppressed");
            Assert(!MirrorSyncPatches.ShouldSuppressHostMessageForRemotePrompt(isHost: true, isApplyingRemote: true, isCapturingHostPrompt: true),
                "Remote-apply Messages.Message must not be suppressed");

            Assert(RemotePromptBridge.TryRouteHostMessageToPromptPeer("Entity codex locked", -1),
                "Valid message must unicast to requesting peer");
            Assert(!RemotePromptBridge.TryRouteHostMessageToPromptPeer("   ", -1),
                "Whitespace-only message must be ignored");
            Assert(routedMessages.Count == 1 &&
                   routedMessages[0].PeerId == 7 &&
                   routedMessages[0].Epoch == 42 &&
                   routedMessages[0].MapId == 3 &&
                   routedMessages[0].Text == "Entity codex locked",
                "Unicast message must target requesting peer with scope epoch and mapId");

            Assert(RemotePromptBridge.ShouldSuppressHostCameraJump(isHost: true, isCapturingHostPrompt: true),
                "Host camera jump must be suppressed during IsCapturingHostPrompt");
            Assert(!RemotePromptBridge.ShouldSuppressHostCameraJump(isHost: false, isCapturingHostPrompt: true),
                "Client camera jump must not be suppressed");
        }
        finally
        {
            RemotePromptBridge.FinishCaptureScope(scope);
        }

        Assert(!RemotePromptBridge.IsCapturingHostPrompt, "Capture scope must be cleanly cleared after FinishCaptureScope");
    }
    finally
    {
        RemotePromptBridge.TestUnicastMessageOverride = null;
    }
});

RunTest("Play08_ProjectileLaunch_CodecAndHarmlessVisualTickerFlight", () =>
{
    string packed = SyncWireCodec.PackProjectileLaunch("Bullet_BoltActionRifle", 42.5f, 88.25f);
    Assert(SyncWireCodec.TryUnpackProjectileLaunch(packed, out string defName, out float dx, out float dz),
        "PackProjectileLaunch must unpack cleanly");
    Assert(defName == "Bullet_BoltActionRifle" && MathF.Abs(dx - 42.5f) < 1e-4f && MathF.Abs(dz - 88.25f) < 1e-4f,
        $"Unexpected unpacked values: {defName}, {dx}, {dz}");
    Assert(!SyncWireCodec.TryUnpackProjectileLaunch("badpayload", out _, out _, out _),
        "Malformed projectile payload must fail");
    Assert(!SyncWireCodec.TryUnpackProjectileLaunch("Bullet|NaN|1.0", out _, out _, out _),
        "NaN projectile destination must fail");

    var batch = new VisualEventBatchMessage(
        99,
        1,
        new[]
        {
            new VisualEventEntry(VisualEventKind.ProjectileLaunch, packed, 10.25f, 20.5f, 12f, 0)
        });
    byte[] bytes = SyncWireCodec.EncodeVisualEventBatch(batch);
    Assert(SyncWireCodec.TryDecodeVisualEventBatch(bytes, out var decoded) && decoded != null && decoded.Events.Count == 1,
        "VisualEventBatch with ProjectileLaunch must roundtrip");
    Assert(decoded!.Events[0].Kind == VisualEventKind.ProjectileLaunch &&
           decoded.Events[0].DefOrText == packed &&
           MathF.Abs(decoded.Events[0].Scale - 12f) < 1e-4f,
        "Decoded ProjectileLaunch entry mismatch");

    var proj = (FakeVisualProjectile)RuntimeHelpers.GetUninitializedObject(typeof(FakeVisualProjectile));
    Assert(ClientVisualTicker.ConfigureVisualProjectile(proj, new Vector3(10f, 0f, 20f), new Vector3(42f, 0f, 88f), 5),
        "ConfigureVisualProjectile must succeed");
    Assert(ClientVisualTicker.TryReadProjectileFlightState(proj, out var orig, out var dest, out int ticks) &&
           MathF.Abs(orig.x - 10f) < 1e-4f && MathF.Abs(dest.z - 88f) < 1e-4f && ticks == 5,
        "TryReadProjectileFlightState must reflect configured state");

    Assert(ClientVisualTicker.StepVisualProjectile(proj, 2), "Projectile should still be in flight after 2/5 ticks");
    Assert(ClientVisualTicker.TryReadProjectileFlightState(proj, out _, out _, out ticks) && ticks == 3,
        $"Expected 3 ticks remaining, got {ticks}");
    Assert(ClientVisualTicker.StepVisualProjectile(proj, 2), "Projectile should still be in flight after 4/5 ticks");
    Assert(!ClientVisualTicker.StepVisualProjectile(proj, 1), "Projectile should finish on arrival tick");
    Assert(proj.ImpactCount == 0, $"Visual projectile must never call Impact(), got {proj.ImpactCount}");

    // Custom Projectile subclasses (e.g. ExposeData/Graphic overrides) pack full Scribe XML (>512 bytes safe, '|' safe)
    string largeXml = "<thing Class=\"CustomProj\"><headType>Female_AverageNormal</headType><note>a|b</note><pad>"
                      + new string('x', 700) + "</pad></thing>";
    string packedWithXml = SyncWireCodec.PackProjectileLaunch("FlyingHead", 12.5f, 34.25f, largeXml);
    Assert(SyncWireCodec.TryUnpackProjectileLaunch(packedWithXml, out string xmlDef, out float xdx, out float xdz, out string? unpackedXml),
        "PackProjectileLaunch with serialized XML must unpack cleanly");
    Assert(xmlDef == "FlyingHead" && MathF.Abs(xdx - 12.5f) < 1e-4f && MathF.Abs(xdz - 34.25f) < 1e-4f && unpackedXml == largeXml,
        "Unpacked serialized ProjectileLaunch XML mismatch");

    var xmlBatch = new VisualEventBatchMessage(100, 1, new[]
    {
        new VisualEventEntry(VisualEventKind.ProjectileLaunch, packedWithXml, 5f, 6f, 18f, 0)
    });
    byte[] xmlBytes = SyncWireCodec.EncodeVisualEventBatch(xmlBatch);
    Assert(SyncWireCodec.TryDecodeVisualEventBatch(xmlBytes, out var decodedXmlBatch) &&
           decodedXmlBatch != null &&
           decodedXmlBatch.Events.Count == 1 &&
           decodedXmlBatch.Events[0].DefOrText == packedWithXml,
        "VisualEventBatch must roundtrip >512B serialized ProjectileLaunch payload");

    Assert(!ClientVisualTicker.NeedsSerializedLaunchState(typeof(Bullet)),
        "Standard vanilla Bullet must not require serialized launch state");
    Assert(!ClientVisualTicker.NeedsSerializedLaunchState(typeof(Projectile_Explosive)),
        "Standard vanilla Projectile_Explosive must not require serialized launch state");
    Assert(ClientVisualTicker.NeedsSerializedLaunchState(typeof(FakeCustomExposeProjectile)),
        "Custom Projectile overriding ExposeData with custom instance state must require serialized launch state");
    Assert(!ClientVisualTicker.NeedsSerializedLaunchState(typeof(FakeFieldlessExposeOnlyProjectile)),
        "Custom Projectile overriding ExposeData with no custom visual overrides and no instance fields must use lightweight MakeThing");
});

RunTest("CrossRefSanitizer_NullifiesCrossTypeThingIdCollisions_PreservesValidRefs", () =>
{
    var crossRefs = new CrossRefHandler();
    var slateDef = new ThingDef { defName = "Slate" };
    var slate1 = (Mineable)RuntimeHelpers.GetUninitializedObject(typeof(Mineable));
    slate1.def = slateDef;
    slate1.thingIDNumber = 346499;
    var slate2 = (Mineable)RuntimeHelpers.GetUninitializedObject(typeof(Mineable));
    slate2.def = slateDef;
    slate2.thingIDNumber = 346621;

    crossRefs.crossReferencingExposables.Add(slate1);
    crossRefs.crossReferencingExposables.Add(slate2);

    var dummyParent = new DummyExposableParent();
    // Stale mod references from a prior loaded world colliding with uncompressed FullThingSaveScope Slate IDs
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_FH_Whipspike346499", typeof(Pawn), "stalePawn", dummyParent);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Corpse_Yuran_Race_Miko346621", typeof(Corpse), "staleCorpse", dummyParent);
    // Valid exact match and same-type back-compat fallback must be preserved
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Slate346499", typeof(Mineable), "validExact", dummyParent);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_OldSlateAlias346499", typeof(Mineable), "validSameTypeFallback", dummyParent);
    // List reference containing one cross-def collision and one valid reference
    crossRefs.loadIDs.RegisterLoadIDListReadFromXml(
        new List<string> { "Thing_FH_Whipspike346499", "Thing_Slate346499" },
        "refList",
        dummyParent);

    int cleaned = ThingScribeSerializer.SanitizeUnresolvedCrossRefsBeforeFinalize(crossRefs);
    Assert(cleaned == 3, $"Expected exactly 3 cross-type collisions nullified, got {cleaned}");
    Assert(crossRefs.loadIDs.Take<Pawn>("stalePawn", dummyParent) == "null",
        "Cross-type Pawn->Mineable numeric ThingID collision must be nullified");
    Assert(crossRefs.loadIDs.Take<Corpse>("staleCorpse", dummyParent) == "null",
        "Cross-type Corpse->Mineable numeric ThingID collision must be nullified");
    Assert(crossRefs.loadIDs.Take<Mineable>("validExact", dummyParent) == "Thing_Slate346499",
        "Valid exact Thing loadID must be preserved");
    Assert(crossRefs.loadIDs.Take<Mineable>("validSameTypeFallback", dummyParent) == "Thing_OldSlateAlias346499",
        "Valid same-type back-compat fallback must be preserved");
    var listOut = crossRefs.loadIDs.TakeList("refList", dummyParent);
    Assert(listOut.Count == 2 && listOut[0] == "null" && listOut[1] == "Thing_Slate346499",
        $"List ref collision not sanitized cleanly: [{string.Join(", ", listOut)}]");
});

RunTest("WorldReferenceBatch_MirrorReciprocalRelations_PopulatesSymmetricFactionPairs", () =>
{
    var relsField = typeof(Faction).GetField("relations", BindingFlags.Instance | BindingFlags.NonPublic)!;
    Faction MakeFaction(int id)
    {
        var f = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        f.loadID = id;
        relsField.SetValue(f, new List<FactionRelation>());
        return f;
    }

    var empire = MakeFaction(1);
    var hive = MakeFaction(2);
    var questRaiders = MakeFaction(99);

    // Host serialized questRaiders with forward relations to empire & hive; Client skipped updating existing factions.
    var qRels = (List<FactionRelation>)relsField.GetValue(questRaiders)!;
    qRels.Add(new FactionRelation { other = empire, kind = FactionRelationKind.Hostile, baseGoodwill = -100 });
    qRels.Add(new FactionRelation { other = hive, kind = FactionRelationKind.Hostile, baseGoodwill = -80 });

    Assert(empire.RelationWith(questRaiders, allowNull: true) == null, "Precondition: empire lacks relation");
    Assert(hive.RelationWith(questRaiders, allowNull: true) == null, "Precondition: hive lacks relation");

    WorldReferenceBatch.MirrorReciprocalRelations(questRaiders, new[] { empire, hive, questRaiders });

    var empRel = empire.RelationWith(questRaiders, allowNull: true);
    var hiveRel = hive.RelationWith(questRaiders, allowNull: true);
    Assert(empRel != null && empRel.kind == FactionRelationKind.Hostile && empRel.baseGoodwill == -100,
        "Empire must receive reciprocal Hostile/-100 relation with newly added faction");
    Assert(hiveRel != null && hiveRel.kind == FactionRelationKind.Hostile && hiveRel.baseGoodwill == -80,
        "Hive must receive reciprocal Hostile/-80 relation with newly added faction");

    // Idempotent second pass must not duplicate entries
    WorldReferenceBatch.MirrorReciprocalRelations(questRaiders, new[] { empire, hive, questRaiders });
    Assert(((List<FactionRelation>)relsField.GetValue(empire)!).Count == 1,
        "MirrorReciprocalRelations must be idempotent without duplicating relations");
});

RunTest("Play05_FeedbackMote_PathDest_And_WorkProgress_CodecsAndPolicies", () =>
{
    string packedBar = SyncWireCodec.PackWorkProgress(123456, -0.5f);
    Assert(SyncWireCodec.TryUnpackWorkProgress(packedBar, out int barKey, out float offsetZ) &&
           barKey == 123456 && MathF.Abs(offsetZ - (-0.5f)) < 1e-4f,
        "PackWorkProgress must roundtrip key and negative offsetZ");
    Assert(!SyncWireCodec.TryUnpackWorkProgress("notanint|0.5", out _, out _),
        "Malformed WorkProgress payload must fail");

    Assert(MirrorSyncPatches.ShouldPublishFeedbackMote("Mote_FeedbackGoto"), "Mote_FeedbackGoto must publish");
    Assert(MirrorSyncPatches.ShouldPublishFeedbackMote("Mote_FeedbackEquip"), "Mote_Feedback* must publish");
    Assert(!MirrorSyncPatches.ShouldPublishFeedbackMote("Mote_ProgressBar"), "Mote_ProgressBar is synced via WorkProgress");
    Assert(!MirrorSyncPatches.ShouldPublishFeedbackMote("Mote_Smoke"), "Unrelated motes must not publish as feedback");
    Assert(!MirrorSyncPatches.ShouldPublishFeedbackMote(null), "Null defName must not publish");

    Assert(HostSyncPublisher.QuantizeWorkProgress(-0.2f) == 0, "Negative progress must clamp to 0");
    Assert(HostSyncPublisher.QuantizeWorkProgress(0.50f) == 25, "0.50 must quantize to 25");
    Assert(HostSyncPublisher.QuantizeWorkProgress(0.505f) == 25, "0.505 must stay in same 2% bucket");
    Assert(HostSyncPublisher.QuantizeWorkProgress(0.52f) == 26, "0.52 must advance to next 2% bucket");
    Assert(HostSyncPublisher.QuantizeWorkProgress(1.5f) == 50, "Progress > 1 must clamp to 50");

    var batch = new VisualEventBatchMessage(
        101,
        2,
        new[]
        {
            new VisualEventEntry(VisualEventKind.WorkProgress, packedBar, 15.5f, 30.5f, 0.62f, 1),
            new VisualEventEntry(VisualEventKind.WorkProgress, packedBar, 15.5f, 30.5f, -1f, 0),
            new VisualEventEntry(VisualEventKind.FeedbackMote, "Mote_FeedbackGoto", 18.5f, 22.5f, 1f, 0),
            new VisualEventEntry(VisualEventKind.PawnPathDest, "4201", 55f, 66f, 1f, (byte)Verse.AI.PathEndMode.OnCell),
            new VisualEventEntry(VisualEventKind.PawnPathDest, "4201", 55f, 66f, 0f, 0)
        });
    byte[] bytes = SyncWireCodec.EncodeVisualEventBatch(batch);
    Assert(SyncWireCodec.TryDecodeVisualEventBatch(bytes, out var decoded) && decoded != null && decoded.Events.Count == 5,
        "VisualEventBatch with PLAY-05 events must roundtrip");
    Assert(decoded!.Events[0].Kind == VisualEventKind.WorkProgress && decoded.Events[0].MessageTypeId == 1,
        "WorkProgress active entry mismatch");
    Assert(decoded.Events[1].Kind == VisualEventKind.WorkProgress && decoded.Events[1].Scale < 0f,
        "WorkProgress clear sentinel mismatch");
    Assert(decoded.Events[2].Kind == VisualEventKind.FeedbackMote && decoded.Events[2].DefOrText == "Mote_FeedbackGoto",
        "FeedbackMote entry mismatch");
    Assert(decoded.Events[3].Kind == VisualEventKind.PawnPathDest && decoded.Events[3].Scale > 0.5f && decoded.Events[4].Scale < 0.5f,
        "PawnPathDest moving/stopped entries mismatch");
});

RunTest("Round2_UniversalLayer1_InspectTabBaseSingleClosureHub", () =>
{
    var closureMethod = GenericITabCompSync.ResolveInspectTabGuiClosureMethod(out var tabField);
    Assert(closureMethod != null && tabField != null && typeof(InspectTabBase).IsAssignableFrom(tabField.FieldType),
        "ResolveInspectTabGuiClosureMethod must resolve InspectTabBase.DoTabGUI ImmediateWindow delegate");

    var harmony = new Harmony("rimcoop.test.ul1_itab_hub");
    try
    {
        typeof(GenericITabCompSync).GetField("_patched", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
        GenericITabCompSync.ApplyAll(harmony);
        var patched = harmony.GetPatchedMethods().ToList();
        // Only InspectTabBase closure (+ WindowStack.Add/TryRemove if not already patched by hub)
        Assert(patched.Contains(closureMethod!), "InspectTabBase closure method must be patched");
        Assert(!patched.Any(m => m.Name == "FillTab"),
            "Zero per-subclass FillTab methods may be patched under Universal Layer 1");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.ul1_itab_hub");
        typeof(GenericITabCompSync).GetField("_patched", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
    }
});

RunTest("Round2_Play10_Play11_Play13_Play14_Play15_Play16_Play17_Play18", () =>
{
    // PLAY-10: Command_SetPlantToGrow runs directly on Mirror Client so vanilla FloatMenu & Nice Plants Menu Dialog_PlantBrowser work natively
    var plantCmd = (Command)RuntimeHelpers.GetUninitializedObject(typeof(Command_SetPlantToGrow));
    Assert(UniversalIntentPatches.IsDirectLocalClientCommand(plantCmd),
        "PLAY-10: Command_SetPlantToGrow must be a direct local client command");

    // PLAY-11: Passive non-core Mod HUD window classifier & payload collector
    var passiveHud = new FakePassiveBloodmoonHudWindow();
    var modalWin = new FakeForcePauseModModalWindow();
    Assert(HostSyncPublisher.IsPassiveModHudWindow(passiveHud),
        "PLAY-11: Passive GameUI non-pausing non-core Window with parameterless ctor must classify as passive Mod HUD");
    Assert(!HostSyncPublisher.IsPassiveModHudWindow(modalWin),
        "PLAY-11: forcePause modal must NOT classify as passive Mod HUD");
    string hudPayload = HostSyncPublisher.CollectActivePassiveModHudPayload(new Window[] { modalWin, passiveHud, passiveHud });
    Assert(hudPayload == typeof(FakePassiveBloodmoonHudWindow).FullName,
        $"PLAY-11: Expected deduplicated passive HUD payload, got '{hudPayload}'");

    // PLAY-13: UniversalActionRelay callGuard rejects guarded invocations cleanly
    Assert(UniversalActionRelay.Register(
        typeof(FakeGuardedRelayTarget),
        nameof(FakeGuardedRelayTarget.ApplyLevel),
        new[] { typeof(int) },
        RelayMode.HostOnly,
        customTargetEncoder: static _ => RelayArgValue.NullValue,
        customTargetResolver: static _ => FakeGuardedRelayTarget.Shared,
        callGuard: static (_, args) => args is { Length: 1 } && args[0] is int lvl && lvl > 0),
        "PLAY-13: Guarded method registration must succeed");
    FakeGuardedRelayTarget.Shared.AppliedLevel = 0;
    int mapId = -1;
    Assert(UniversalActionRelay.TryEncodeValue(-5, out var negArg, ref mapId),
        "PLAY-13: Relay negative arg encoding must succeed");
    Assert(UniversalActionRelay.TryEncodeValue(7, out var posArg, ref mapId),
        "PLAY-13: Relay positive arg encoding must succeed");
    string methodKey = UniversalRelayCodec.BuildMethodKey(typeof(FakeGuardedRelayTarget).GetMethod(nameof(FakeGuardedRelayTarget.ApplyLevel))!);
    string blockedB64 = UniversalRelayCodec.EncodeEnvelopeToBase64(new RelayCallEnvelope(methodKey, RelayMode.HostOnly, RelayArgValue.NullValue, new[] { negArg }));
    string allowedB64 = UniversalRelayCodec.EncodeEnvelopeToBase64(new RelayCallEnvelope(methodKey, RelayMode.HostOnly, RelayArgValue.NullValue, new[] { posArg }));
    Assert(!UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, -1, 1, ColonyStateActionKind.UniversalMethodRelay, 0, 0, "", blockedB64), isHost: true) &&
           FakeGuardedRelayTarget.Shared.AppliedLevel == 0,
        "PLAY-13: CallGuard must block negative level on Host");
    Assert(UniversalActionRelay.TryApplyAction(new ColonyStateActionPayload(1, -1, 2, ColonyStateActionKind.UniversalMethodRelay, 0, 0, "", allowedB64), isHost: true) &&
           FakeGuardedRelayTarget.Shared.AppliedLevel == 7,
        "PLAY-13: CallGuard must allow positive level on Host");

    // PLAY-14: Temporarily withhold unarchived LetterStack letters during snapshot save and restore exact indices
    var archivedA = (Letter)RuntimeHelpers.GetUninitializedObject(typeof(StandardLetter));
    archivedA.ID = 101;
    var unarchivedGc = (Letter)RuntimeHelpers.GetUninitializedObject(typeof(StandardLetter));
    unarchivedGc.ID = 102;
    var archivedB = (Letter)RuntimeHelpers.GetUninitializedObject(typeof(StandardLetter));
    archivedB.ID = 103;
    var stackLetters = new List<Letter> { archivedA, unarchivedGc, archivedB };
    var archiveList = new List<IArchivable> { archivedA, archivedB };
    var withheld = MirrorWorldBootstrap.TemporarilyWithholdUnarchivedLetters(stackLetters, archiveList);
    Assert(withheld is { Count: 1 } && stackLetters.Count == 2 && !stackLetters.Contains(unarchivedGc),
        "PLAY-14: Unarchived letter must be withheld before Scribe save");
    MirrorWorldBootstrap.RestoreWithheldLetters(stackLetters, withheld);
    Assert(stackLetters.Count == 3 &&
           ReferenceEquals(stackLetters[0], archivedA) &&
           ReferenceEquals(stackLetters[1], unarchivedGc) &&
           ReferenceEquals(stackLetters[2], archivedB),
        "PLAY-14: RestoreWithheldLetters must restore exact original order and indices");

    // PLAY-15: Effective synced time speed when force-paused + forcePause modal classification
    Assert(HostSyncPublisher.ComputeEffectiveSyncedTimeSpeed(TimeSpeed.Normal, isEffectivelyPaused: true) == (byte)TimeSpeed.Paused &&
           HostSyncPublisher.ComputeEffectiveSyncedTimeSpeed(TimeSpeed.Fast, isEffectivelyPaused: false) == (byte)TimeSpeed.Fast,
        "PLAY-15: Effective time speed must report Paused whenever TickManager.Paused (including forcePause modals) is true");
    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(modalWin) &&
           !WorldEventSync.IsSyncableHostForcePauseModal(passiveHud),
        "A1 State-Only Policy: Host modals and passive HUDs must NOT auto-broadcast DialogOpen popups to Clients");

    // PLAY-16: ScrubNullGizmosInPlace removes null gizmos before SortStable
    var cmdA = new Command_Action { defaultLabel = "A", hotKey = null };
    var cmdB = new Command_Action { defaultLabel = "B", hotKey = null };
    IEnumerable<Gizmo>? dirtyList = new List<Gizmo> { null!, cmdA, null!, cmdB };
    int removed = TolerantMirrorScribePatches.ScrubNullGizmosInPlace(ref dirtyList);
    Assert(removed == 2 && dirtyList is List<Gizmo> { Count: 2 } cleaned && cleaned[0] == cmdA && cleaned[1] == cmdB,
        "PLAY-16: ScrubNullGizmosInPlace must remove null entries in place from List<Gizmo>");

    // PLAY-17: Block rogue client-local GC / ReceiveLetter during Mirror loading & active Mirror game unless remote apply
    Assert(MirrorClientPatches.ShouldBlockMirrorMutationUnlessRemote(isMirrorLoading: true, isCurrentGameMirror: false, isApplyingRemote: false) &&
           MirrorClientPatches.ShouldBlockMirrorMutationUnlessRemote(isMirrorLoading: false, isCurrentGameMirror: true, isApplyingRemote: false) &&
           !MirrorClientPatches.ShouldBlockMirrorMutationUnlessRemote(isMirrorLoading: false, isCurrentGameMirror: true, isApplyingRemote: true) &&
           !MirrorClientPatches.ShouldBlockMirrorMutationUnlessRemote(isMirrorLoading: false, isCurrentGameMirror: false, isApplyingRemote: false),
        "PLAY-17: Mirror mutation guard must block loading/mirror local calls and allow remote apply & singleplayer");
    Assert(WorldEventSync.ShouldBlockClientLocalLetterReceive(true, false, false) &&
           !WorldEventSync.ShouldBlockClientLocalLetterReceive(false, true, true),
        "PLAY-17: LetterStack.ReceiveLetter mirror guard must block client-local letters during mirror load");

    // PLAY-18: WindowLifecycleHub WindowStack_Add_Prefix blocks null Window before vanilla InsertAtCorrectPositionInList NRE
    var addPrefix = typeof(WindowLifecycleHub).GetMethod("WindowStack_Add_Prefix", BindingFlags.Static | BindingFlags.NonPublic)!;
    Assert(!(bool)addPrefix.Invoke(null, new object?[] { null })!,
        "PLAY-18: WindowLifecycleHub.WindowStack_Add_Prefix must return false when Window is null");
});

RunTest("Round4_Play05FeedbackFleck_CausalLetterLifecycle_InventoryIngest_ZeroAllocUpdate", () =>
{
    // 1. FIX-R4-1 (PLAY-05): RimWorld 1.7 FeedbackGoto / FeedbackShoot / FeedbackEquip are FleckDefs via FleckMaker.Static
    Assert(MirrorSyncPatches.ShouldPublishFeedbackFleck("FeedbackGoto"),
        "FIX-R4-1: FeedbackGoto fleck must publish");
    Assert(MirrorSyncPatches.ShouldPublishFeedbackFleck("FeedbackShoot"),
        "FIX-R4-1: FeedbackShoot fleck must publish");
    Assert(MirrorSyncPatches.ShouldPublishFeedbackFleck("FeedbackEquip"),
        "FIX-R4-1: FeedbackEquip fleck must publish");
    Assert(!MirrorSyncPatches.ShouldPublishFeedbackFleck("AirPuff") &&
           !MirrorSyncPatches.ShouldPublishFeedbackFleck("DustPuff") &&
           !MirrorSyncPatches.ShouldPublishFeedbackFleck(null),
        "FIX-R4-1: Ambient dust/air flecks and null must NOT publish");

    // 2. FIX-R4-2: FlushPendingLifecycleBeforeWorldEvent is non-reentrant and safe when offline / empty
    MirrorSyncRuntime.HostPublisher.FlushPendingLifecycleBeforeWorldEvent();

    // 3. FIX-R4-3: FoodUtility.IngestFromInventoryNow is patched instead of [Obsolete] ITab_Pawn_Gear.InterfaceIngest
    var harmony = new Harmony("rimcoop.test.r4_ingest");
    try
    {
        ColonyDialogAndCaravanSync.ApplyAll(harmony);
        var patched = harmony.GetPatchedMethods().ToList();
        var foodIngest = AccessTools.DeclaredMethod(typeof(FoodUtility), nameof(FoodUtility.IngestFromInventoryNow), new[] { typeof(Pawn), typeof(Thing) });
        var obsoleteGearIngest = AccessTools.DeclaredMethod(typeof(ITab_Pawn_Gear), "InterfaceIngest", new[] { typeof(Thing) });
        Assert(foodIngest != null && patched.Contains(foodIngest),
            "FIX-R4-3: FoodUtility.IngestFromInventoryNow must be patched universally");
        Assert(obsoleteGearIngest == null || !patched.Contains(obsoleteGearIngest),
            "FIX-R4-3: [Obsolete] ITab_Pawn_Gear.InterfaceIngest must NOT be patched");
    }
    finally
    {
        harmony.UnpatchAll("rimcoop.test.r4_ingest");
    }

    // 4. FIX-R4-4 (PLAY-19): Zero-delegate generic RunMirrorModComponentUpdateSafely overload executes and enforces circuit breaker
    MirrorClientPatches.ResetMirrorModUpdateFaults();
    int counter = 0;
    Assert(MirrorClientPatches.RunMirrorModComponentUpdateSafely(
        typeof(FakePassiveBloodmoonHudWindow),
        new Action(() => counter++),
        static a => a()) && counter == 1,
        "FIX-R4-4: Generic static-invoker overload must invoke non-core target cleanly");

    // 5. FIX-R4-5 (PLAY-15): Client native forcePause Mod modal binds to pending Dialog_NodeTree proxy without duplicate stacking
    WorldEventSync.Reset();
    try
    {
        var placeholder = (Dialog_NodeTree)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NodeTree));
        var nativeModal = new FakeForcePauseModModalWindow();
        string modalFullName = typeof(FakeForcePauseModModalWindow).FullName!;
        WorldEventSync.RegisterPendingClientProxyForTest(77, modalFullName, placeholder);
        Assert(WorldEventSync.IsClientWindowBoundToDialogId(placeholder, 77),
            "FIX-R4-5: Placeholder Dialog_NodeTree must start bound to dialogId=77");

        Assert(WorldEventSync.TryBindNativeClientModalToPendingProxy(nativeModal, out var toClose) &&
               ReferenceEquals(toClose, placeholder),
            "FIX-R4-5: Matching native Mod forcePause modal must replace pending Dialog_NodeTree placeholder");
        Assert(!WorldEventSync.IsClientWindowBoundToDialogId(placeholder, 77) &&
               WorldEventSync.IsClientWindowBoundToDialogId(nativeModal, 77),
            "FIX-R4-5: Placeholder must be unbound before close so only native modal triggers DialogClose(77) when dismissed");
    }
    finally
    {
        WorldEventSync.Reset();
    }
});

RunTest("Play20_VisualCompMainThreadFlush_ZeroArgAndOptionalBoolOverloads", () =>
{
    ClientAnimationDriver.Reset();
    try
    {
        Assert(ClientAnimationDriver.IsVisualRenderNodeTickCompType(typeof(FakeGiantRigOptionalBoolFlushComp)),
            "PLAY-20: Skeletal visual ThingComp with CompRenderNodes+CompTick must be classified");
        Assert(ClientAnimationDriver.IsVisualRenderNodeTickCompType(typeof(FakeGiantRigZeroArgFlushComp)),
            "PLAY-20: Zero-arg flush visual ThingComp must be classified");

        var boolComp = new FakeGiantRigOptionalBoolFlushComp();
        Assert(ClientAnimationDriver.FlushVisualRenderNodeCompOnMainThread(boolComp),
            "PLAY-20: FlushPendingDynamicMeshesOnMainThread(bool ignoreViewportCull = false) must be discovered and invoked");
        Assert(boolComp.FlushCalls == 1 && boolComp.LastIgnoreViewportCull == false,
            "PLAY-20: Optional bool parameter must receive false (honoring viewport cull) during unpaused main-thread flush");

        var zeroComp = new FakeGiantRigZeroArgFlushComp();
        Assert(ClientAnimationDriver.FlushVisualRenderNodeCompOnMainThread(zeroComp) && zeroComp.FlushCalls == 1,
            "PLAY-20: Zero-arg FlushPendingDynamicMeshesOnMainThread() must be invoked");

        var pawn = MakeFakePawn(27556);
        typeof(ThingWithComps)
            .GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pawn, new List<ThingComp> { boolComp, zeroComp });
        ClientAnimationDriver.FlushPawnVisualCompsOnMainThread(pawn);
        Assert(boolComp.FlushCalls == 2 && zeroComp.FlushCalls == 2,
            "PLAY-20: FlushPawnVisualCompsOnMainThread must flush all visual render-node comps on a pawn");
    }
    finally
    {
        ClientAnimationDriver.Reset();
    }
});

RunTest("Play20_HostGridDeltaChunking_PreservesLargeFloodUnfogBatches", () =>
{
    var entries = new List<GridDeltaEntry>(9005);
    for (int i = 0; i < 9005; i++)
    {
        entries.Add(new GridDeltaEntry((short)(i % 250), (short)(i / 250), GridDeltaKind.Fog, "", 0f, false));
    }

    var chunks = HostSyncPublisher.SliceGridDeltaBatches(entries).ToList();
    Assert(chunks.Count == 3, $"PLAY-20: 9005 grid deltas must split into 3 wire-safe batches, got {chunks.Count}");
    Assert(chunks[0].Count == SyncWireCodec.MaxGridDeltasPerBatch &&
           chunks[1].Count == SyncWireCodec.MaxGridDeltasPerBatch &&
           chunks[2].Count == 9005 - 2 * SyncWireCodec.MaxGridDeltasPerBatch,
        "PLAY-20: Chunk sizes must match MaxGridDeltasPerBatch (4096, 4096, 813)");

    int totalDecoded = 0;
    foreach (var chunk in chunks)
    {
        byte[] wire = SyncWireCodec.EncodeGridDeltaBatch(new GridDeltaBatchMessage(1L, 0, chunk));
        Assert(SyncWireCodec.TryDecodeGridDeltaBatch(wire, out var decoded) && decoded != null,
            "PLAY-20: Each sliced GridDelta batch must encode and decode cleanly");
        totalDecoded += decoded!.Changes.Count;
    }
    Assert(totalDecoded == 9005, $"PLAY-20: Total decoded cells must equal 9005 without loss, got {totalDecoded}");
});

RunTest("Play20_RuntimeSpawnedPawnRenderInitializer_SeedsInterpolatorAndResetsPather", () =>
{
    var applier = new ClientSyncApplier();
    var pawn = MakeFakePawn(27556);
    typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pawn, new IntVec3(122, 0, 99));
    var pather = (Verse.AI.Pawn_PathFollower)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_PathFollower));
    typeof(Verse.AI.Pawn_PathFollower).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pather, pawn);
    typeof(Verse.AI.Pawn_PathFollower).GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pather, true);
    pather.nextCell = new IntVec3(10, 0, 20);
    pawn.pather = pather;

    applier.InitializeRuntimeSpawnedPawnOnMainThread(pawn, map: null);

    bool movingAfter = (bool)typeof(Verse.AI.Pawn_PathFollower)
        .GetField("moving", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(pather)!;
    Assert(!movingAfter && pather.nextCell == new IntVec3(122, 0, 99),
        $"PLAY-20: Runtime-spawned pawn pather must reset moving=false and nextCell=(122,0,99), got moving={movingAfter} nextCell={pather.nextCell}");

    var interp = (MirrorPawnInterpolator)typeof(ClientSyncApplier)
        .GetField("_poseInterpolator", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(applier)!;
    double nowSec = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
    Assert(interp.TrySamplePosition(27556, nowSec, out float sx, out float sz) &&
           Math.Abs(sx - 122.5f) < 0.01f && Math.Abs(sz - 99.5f) < 0.01f,
        $"PLAY-20: Pose interpolator must be seeded immediately at cell center (122.5, 99.5), got ({sx}, {sz})");
});

// ==================== 54-56. Full-Game Victory Endings & Ship Lifecycle Guards ====================
RunTest("Endgame_MirrorShipCountdownClamp_PreventsLocalClientCountdownEndedAndClearsOnCredits", () =>
{
    var timeLeftField = typeof(ShipCountdown).GetField("timeLeft", BindingFlags.Static | BindingFlags.NonPublic)!;
    var shipRootField = typeof(ShipCountdown).GetField("shipRoot", BindingFlags.Static | BindingFlags.NonPublic)!;
    try
    {
        var dummyRoot = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        shipRootField.SetValue(null, dummyRoot);
        timeLeftField.SetValue(null, 0.02f);

        // Non-mirror Host must never have its countdown clamped
        Assert(!RitualAndLaunchSync.ClampMirrorShipCountdown(isMirrorGame: false, creditsShowing: false),
            "Host countdown must not be clamped");
        Assert(ReferenceEquals(shipRootField.GetValue(null), dummyRoot), "Host shipRoot must remain intact");

        // Mirror Client near zero clamps to MirrorClientMinCountdownSeconds and clears shipRoot
        Assert(RitualAndLaunchSync.ClampMirrorShipCountdown(isMirrorGame: true, creditsShowing: false),
            "Mirror Client countdown < 0.25s must clamp to prevent local CountdownEnded() race/NRE");
        float clamped = (float)timeLeftField.GetValue(null)!;
        Assert(Math.Abs(clamped - RitualAndLaunchSync.MirrorClientMinCountdownSeconds) < 0.001f &&
               ShipCountdown.CountingDown &&
               shipRootField.GetValue(null) == null,
            $"Mirror Client must stay CountingDown at 0.25s with shipRoot=null, got timeLeft={clamped}");

        // Once authoritative Screen_Credits opens on Client, countdown resets cleanly to -1000f
        Assert(RitualAndLaunchSync.ClampMirrorShipCountdown(isMirrorGame: true, creditsShowing: true),
            "Mirror Client countdown must clear when Screen_Credits is showing");
        Assert(!ShipCountdown.CountingDown, "ShipCountdown.CountingDown must be false after credits open");
    }
    finally
    {
        RitualAndLaunchSync.ResetShipCountdownState();
    }
});

RunTest("Endgame_IsDirtyScanCandidate_IncludesCoreCasketsAndCompHibernatable", () =>
{
    var prevGame = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var dummyMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { dummyMap });
        Current.Game = game;

        var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1. Core Building_CryptosleepCasket (IThingHolder) must be dirty-scanned so boarded colonists sync without manual selection
        var casket = (Building_CryptosleepCasket)RuntimeHelpers.GetUninitializedObject(typeof(Building_CryptosleepCasket));
        casket.def = new ThingDef { defName = "Ship_CryptosleepCasket", category = ThingCategory.Building };
        casket.thingIDNumber = 60101;
        mapIdxField.SetValue(casket, (sbyte)0);
        Assert(HostSyncPublisher.IsDirtyScanCandidate(casket),
            "Core spawned Building_CryptosleepCasket (IThingHolder) must be accepted by IsDirtyScanCandidate");

        // 2. Core Corpse (also IThingHolder) must remain excluded to avoid battlefield corpse scan overhead
        var corpse = (Corpse)RuntimeHelpers.GetUninitializedObject(typeof(Corpse));
        corpse.def = new ThingDef { defName = "Corpse_Human", category = ThingCategory.Item };
        corpse.thingIDNumber = 60102;
        mapIdxField.SetValue(corpse, (sbyte)0);
        Assert(!HostSyncPublisher.IsDirtyScanCandidate(corpse),
            "Spawned Corpse must remain excluded from IsDirtyScanCandidate");

        // 3. Core Ship_Reactor with CompHibernatable must be dirty-scanned so 15-day warmup completion syncs automatically
        var reactor = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        reactor.def = new ThingDef { defName = "Ship_Reactor", category = ThingCategory.Building };
        reactor.thingIDNumber = 60103;
        mapIdxField.SetValue(reactor, (sbyte)0);
        var hib = (CompHibernatable)RuntimeHelpers.GetUninitializedObject(typeof(CompHibernatable));
        hib.parent = reactor;
        typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(reactor, new List<ThingComp> { hib });
        Assert(HostSyncPublisher.IsDirtyScanCandidate(reactor),
            "Core spawned Ship_Reactor with CompHibernatable must be accepted by IsDirtyScanCandidate");
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("Endgame_RelayRegistrations_CoverHibernatableStartupCustomCountdownAndShowCredits", () =>
{
    var harmony = new Harmony("rimcoop.test.endgame.relay");
    RitualAndLaunchSync.ApplyAll(harmony);

    var regField = typeof(UniversalActionRelay).GetField("RegistryByKey", BindingFlags.Static | BindingFlags.NonPublic)!;
    var reg = (System.Collections.IDictionary)regField.GetValue(null)!;

    string kShipBld = UniversalRelayCodec.BuildMethodKey(
        typeof(ShipCountdown).GetMethod(nameof(ShipCountdown.InitiateCountdown), new[] { typeof(Building) })!);
    string kShipStr = UniversalRelayCodec.BuildMethodKey(
        typeof(ShipCountdown).GetMethod(nameof(ShipCountdown.InitiateCountdown), new[] { typeof(string) })!);
    string kHibStart = UniversalRelayCodec.BuildMethodKey(
        typeof(CompHibernatable).GetMethod(nameof(CompHibernatable.Startup), Type.EmptyTypes)!);
    string kShowCredits = UniversalRelayCodec.BuildMethodKey(
        typeof(GameVictoryUtility).GetMethod(nameof(GameVictoryUtility.ShowCredits),
            new[] { typeof(string), typeof(SongDef), typeof(bool), typeof(float) })!);

    Assert(reg.Contains(kShipBld), "ShipCountdown.InitiateCountdown(Building) registered in UniversalActionRelay");
    Assert(reg.Contains(kShipStr), "ShipCountdown.InitiateCountdown(string) registered in UniversalActionRelay");
    Assert(reg.Contains(kHibStart), "CompHibernatable.Startup() registered in UniversalActionRelay");
    Assert(reg.Contains(kShowCredits), "GameVictoryUtility.ShowCredits(...) registered in UniversalActionRelay");
});

RunTest("Play21_PrepareDeepHeldPawnStubAndCoreSignature_ZeroModCompStubAndZeroXmlScan", () =>
{
    var livePawn = MakeFakePawn(3970);
    livePawn.def = new ThingDef { defName = "Axolotl", thingClass = typeof(Pawn), category = ThingCategory.Pawn };
    var candidates = new Dictionary<string, Pawn>(StringComparer.Ordinal)
    {
        ["Axolotl3970"] = livePawn
    };

    var doc = new System.Xml.XmlDocument();
    doc.LoadXml("<thing><innerContainer><innerList><li Class=\"Pawn\"><def>Axolotl</def><id>Axolotl3970</id><story><childhood>Test</childhood></story></li></innerList></innerContainer></thing>");
    var reused = ThingScribeSerializer.PrepareDeepHeldPawnStubsInXml(doc.DocumentElement!, candidates);
    Assert(reused.Count == 1 && ReferenceEquals(reused[3970], livePawn),
        "PLAY-21: PrepareDeepHeldPawnStubsInXml must map thingIDNumber=3970 to livePawn");

    var li = (System.Xml.XmlElement)doc.SelectSingleNode("//li")!;
    Assert(li["def"]?.InnerText == "__RimCoop_ReusedPawnStub__" && li["story"] == null,
        $"PLAY-21: Reused pawn stub XML must replace modded race def with zero-comp stub def, got def={li["def"]?.InnerText}");
    var stubDef = DefDatabase<ThingDef>.GetNamedSilentFail("__RimCoop_ReusedPawnStub__");
    Assert(stubDef != null && (stubDef.comps == null || stubDef.comps.Count == 0),
        "PLAY-21: Stub ThingDef must have zero ThingComps so modded race PostExposeData never runs on uninitialized stubs");

    var casket = new Building_CryptosleepCasket();
    casket.def = new ThingDef { defName = "Ship_CryptosleepCasket", category = ThingCategory.Building };
    ulong sigEmpty = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(casket);
    ((ThingOwner<Thing>)casket.GetDirectlyHeldThings()).InnerListForReading.Add(livePawn);
    ulong sigLoaded = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(casket);
    Assert(sigEmpty != sigLoaded, "PLAY-21: Core container structural signature must change immediately when a pawn boards");

    var bank = new LoadIDsWantedBank();
    var detachedStub = MakeFakePawn(4417);
    var keptOwner = MakeFakePawn(4418);
    bank.RegisterLoadIDReadFromXml(null, typeof(Faction), "/deadlifeDustFaction", detachedStub);
    bank.RegisterLoadIDListReadFromXml(new List<string> { "Faction_1" }, "/stubFactions", detachedStub);
    bank.RegisterLoadIDReadFromXml("Faction_2", typeof(Faction), "/keptFaction", keptOwner);
    int purged = ThingScribeSerializer.PurgeWantedLoadIdsForDetachedObjects(
        bank,
        new HashSet<object>(ReferenceEqualityComparer.Instance) { detachedStub });
    Assert(purged == 2, $"PLAY-21: Expected 2 purged stub loadID entries, got {purged}");
    Assert(bank.Take<Faction>("/keptFaction", keptOwner) == "Faction_2",
        "PLAY-21: Non-detached parent loadID entry must remain intact after stub purge");
    Assert(SyncPerfTuning.WorldPawnsSubstateCoalesceMs >= 5000 && SyncPerfTuning.HeavyCasketDirtyScanCooldownMs >= 3000,
        "PLAY-21: WorldPawns & heavy casket cooldown constants must guard against main-thread Scribe storms");
});

RunTest("SanitizeUnresolvedLogEntryRefs_NullifiesOnlyMissingLogEntries", () =>
{
    var crossRefs = new CrossRefHandler();
    var parent = new FakeVerbListComponent();
    var resolvedLog = (LogEntry)RuntimeHelpers.GetUninitializedObject(typeof(BattleLogEntry_StateTransition));
    typeof(LogEntry).GetField("logID", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(resolvedLog, 777);
    string existingId = resolvedLog.GetUniqueLoadID();
    var dir = (LoadedObjectDirectory)typeof(CrossRefHandler)
        .GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(crossRefs)!;
    dir.RegisterLoaded(resolvedLog);

    crossRefs.loadIDs.RegisterLoadIDReadFromXml("LogEntry_680802_30", typeof(LogEntry), "/combatLogEntry", parent);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml(existingId, typeof(LogEntry), "/existingLogEntry", parent);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Faction_99", typeof(Faction), "/factionRef", parent);

    int sanitized = ThingScribeSerializer.SanitizeUnresolvedLogEntryRefsBeforeFinalize(crossRefs);
    Assert(sanitized == 1, $"Expected exactly 1 unresolved LogEntry sanitized, got {sanitized}");
    Assert(crossRefs.loadIDs.Take<LogEntry>("/combatLogEntry", parent) == "null",
        "Unresolved LogEntry reference must become 'null' to prevent WARN stack-trace storms");
    Assert(crossRefs.loadIDs.Take<LogEntry>("/existingLogEntry", parent) == existingId,
        "Existing LogEntry present in loadedObjectDirectory must remain intact");
    Assert(crossRefs.loadIDs.Take<Faction>("/factionRef", parent) == "Faction_99",
        "Non-LogEntry references must never be altered");
});

RunTest("SanitizeUnresolvedMirrorRefs_PrunesOrphanRelationsAndSocialMemoriesAndNullifiesJobLord", () =>
{
    var crossRefs = new CrossRefHandler();
    var dir = (LoadedObjectDirectory)typeof(CrossRefHandler)
        .GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(crossRefs)!;

    // Register one existing pawn and one existing lord in loadedObjectDirectory
    var existingPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    existingPawn.thingIDNumber = 1001;
    existingPawn.def = new ThingDef { defName = "Human" };
    dir.RegisterLoaded(existingPawn);
    string existingPawnId = existingPawn.GetUniqueLoadID();

    var existingLord = (Verse.AI.Group.Lord)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Group.Lord));
    existingLord.loadID = 9;
    dir.RegisterLoaded(existingLord);
    string existingLordId = existingLord.GetUniqueLoadID();

    // 1. DirectPawnRelation: one orphan, one resolved
    var orphanRel = new DirectPawnRelation();
    var validRel = new DirectPawnRelation();
    var relTracker = (Pawn_RelationsTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_RelationsTracker));
    typeof(Pawn_RelationsTracker).GetField("directRelations", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(relTracker, new List<DirectPawnRelation> { orphanRel, validRel });

    // 2. Thought_MemorySocial: one orphan, one resolved; plus non-social Thought_Memory with orphan otherPawn
    var orphanSocial = new Thought_MemorySocial();
    var validSocial = new Thought_MemorySocial();
    var orphanPlainMem = new Thought_Memory();
    var memHandler = (MemoryThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(MemoryThoughtHandler));
    typeof(MemoryThoughtHandler).GetField("memories", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(memHandler, new List<Thought_Memory> { orphanSocial, validSocial, orphanPlainMem });

    // 3. Verse.AI.Job: one orphan Lord_6, one resolved Lord_9
    var orphanLordJob = new Verse.AI.Job();
    var validLordJob = new Verse.AI.Job();

    crossRefs.crossReferencingExposables.Add(relTracker);
    crossRefs.crossReferencingExposables.Add(orphanRel);
    crossRefs.crossReferencingExposables.Add(validRel);
    crossRefs.crossReferencingExposables.Add(memHandler);
    crossRefs.crossReferencingExposables.Add(orphanSocial);
    crossRefs.crossReferencingExposables.Add(validSocial);
    crossRefs.crossReferencingExposables.Add(orphanPlainMem);
    crossRefs.crossReferencingExposables.Add(orphanLordJob);
    crossRefs.crossReferencingExposables.Add(validLordJob);

    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human48340", typeof(Pawn), "/otherPawn", orphanRel);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml(existingPawnId, typeof(Pawn), "/otherPawn", validRel);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human48340", typeof(Pawn), "/otherPawn", orphanSocial);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml(existingPawnId, typeof(Pawn), "/otherPawn", validSocial);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human48340", typeof(Pawn), "/otherPawn", orphanPlainMem);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml("Lord_6", typeof(Verse.AI.Group.Lord), "/lord", orphanLordJob);
    crossRefs.loadIDs.RegisterLoadIDReadFromXml(existingLordId, typeof(Verse.AI.Group.Lord), "/lord", validLordJob);

    int cleaned = ThingScribeSerializer.SanitizeUnresolvedDirectRelationsBeforeFinalize(crossRefs);
    Assert(cleaned == 4, $"Expected 4 unresolved mirror refs cleaned (1 rel + 1 social mem + 1 plain mem + 1 job lord), got {cleaned}");

    var keptRels = (List<DirectPawnRelation>)typeof(Pawn_RelationsTracker)
        .GetField("directRelations", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(relTracker)!;
    Assert(keptRels.Count == 1 && ReferenceEquals(keptRels[0], validRel),
        "Orphan DirectPawnRelation must be pruned while resolved relation remains");

    Assert(memHandler.Memories.Count == 2 &&
           memHandler.Memories.Contains(validSocial) &&
           memHandler.Memories.Contains(orphanPlainMem) &&
           !memHandler.Memories.Contains(orphanSocial),
        "Orphan Thought_MemorySocial must be pruned while resolved social memory and non-social Thought_Memory remain");

    Assert(!crossRefs.crossReferencingExposables.Contains(orphanRel) &&
           !crossRefs.crossReferencingExposables.Contains(orphanSocial),
        "Pruned orphan objects must be removed from crossReferencingExposables");

    Assert(crossRefs.loadIDs.Take<Pawn>("/otherPawn", validRel) == existingPawnId,
        "Resolved DirectPawnRelation loadID must remain intact");
    Assert(crossRefs.loadIDs.Take<Pawn>("/otherPawn", validSocial) == existingPawnId,
        "Resolved Thought_MemorySocial loadID must remain intact");
    Assert(crossRefs.loadIDs.Take<Pawn>("/otherPawn", orphanPlainMem) == "null",
        "Unresolved non-social Thought_Memory otherPawn must become 'null'");
    Assert(crossRefs.loadIDs.Take<Verse.AI.Group.Lord>("/lord", orphanLordJob) == "null",
        "Unresolved Job.lord loadID must become 'null'");
    Assert(crossRefs.loadIDs.Take<Verse.AI.Group.Lord>("/lord", validLordJob) == existingLordId,
        "Resolved Job.lord loadID must remain intact");

    // 4. RelationshipRecord.references (idListsRead) even when idsRead is empty!
    var relCrossRefs = new CrossRefHandler();
    var relDir = (LoadedObjectDirectory)typeof(CrossRefHandler)
        .GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(relCrossRefs)!;
    relDir.RegisterLoaded(existingPawn);
    var relRecord = new RelationshipRecord(123, Gender.Female, "TestRel");
    relCrossRefs.crossReferencingExposables.Add(relRecord);
    relCrossRefs.loadIDs.RegisterLoadIDListReadFromXml(
        new List<string> { existingPawnId, "Thing_Human48356" },
        "/references",
        relRecord);
    int relCleaned = ThingScribeSerializer.SanitizeUnresolvedDirectRelationsBeforeFinalize(relCrossRefs);
    Assert(relCleaned == 1, $"Expected 1 orphan pawn ref cleaned from RelationshipRecord.references, got {relCleaned}");
    var resolvedList = relCrossRefs.loadIDs.TakeList("/references", relRecord);
    Assert(resolvedList.Count == 2 && resolvedList[0] == existingPawnId && resolvedList[1] == "null",
        $"RelationshipRecord.references must keep resolved pawn '{existingPawnId}' and nullify orphan pawn, got [{string.Join(", ", resolvedList)}]");
});

RunTest("Play22_RuntimeSpawnedNonPawnThing_InvokesPreFinalizeInitBeforePostMapInit", () =>
{
    var logOrder = new List<string>();
    var building = new FakeDiagonalDoorPreFinalizeBuilding { CallLog = logOrder };
    var comp = new FakePreFinalizeComp { CallLog = logOrder, parent = building };
    typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(building, new List<ThingComp> { comp });

    Assert(ClientSyncApplier.TryGetPreFinalizeInitInvoker(typeof(Thing)) == null,
        "PLAY-22: Core Verse.Thing must return null PreFinalizeInit invoker");
    var inv1 = ClientSyncApplier.TryGetPreFinalizeInitInvoker(typeof(FakeDiagonalDoorPreFinalizeBuilding));
    var inv2 = ClientSyncApplier.TryGetPreFinalizeInitInvoker(typeof(FakeDiagonalDoorPreFinalizeBuilding));
    Assert(inv1 != null && ReferenceEquals(inv1, inv2),
        "PLAY-22: Non-core Thing PreFinalizeInit invoker must be discovered and cached per concrete Type");

    ClientSyncApplier.InitializeRuntimeSpawnedNonPawnThingOnMainThread(building, map: null);
    string joined = string.Join("->", logOrder);
    Assert(joined == "Building.PreFinalizeInit->Comp.PreFinalizeInit->Building.PostMapInit->Comp.PostMapInit",
        $"PLAY-22: Expected PreFinalizeInit before PostMapInit across Thing and ThingComp, got: {joined}");
});

RunTest("Play23_And_Play24_DialogGiveNameForcePauseSync_And_CommitHandler", () =>
{
    var fakeGiveName = (FakeTestDialogGiveName)RuntimeHelpers.GetUninitializedObject(typeof(FakeTestDialogGiveName));
    fakeGiveName.forcePause = true;
    typeof(Dialog_GiveName).GetField("curName", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(fakeGiveName, "Starward Pact");
    typeof(Dialog_GiveName).GetField("useSecondName", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(fakeGiveName, true);
    typeof(Dialog_GiveName).GetField("curSecondName", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(fakeGiveName, "Haven Bastion");
    typeof(Dialog_GiveName).GetField("nameGenerator", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(fakeGiveName, (Func<string>)(() => "Rerolled Faction"));
    typeof(Dialog_GiveName).GetField("secondNameGenerator", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(fakeGiveName, (Func<string>)(() => "Rerolled Settlement"));

    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(fakeGiveName),
        "A1 State-Only Policy: Core Dialog_GiveName subclasses must stay local to Host (only resulting name state syncs)");

    bool closedOnReroll = WorldEventSync.TryHandleHostDialogGiveNameAction(fakeGiveName, dialogId: 9901, optionIdx: 1);
    Assert(!closedOnReroll, "PLAY-24: Option 1 (Randomize) must keep Dialog_GiveName open and reroll names");

    bool closedOnOk = WorldEventSync.TryHandleHostDialogGiveNameAction(fakeGiveName, dialogId: 9901, optionIdx: 0);
    Assert(closedOnOk && fakeGiveName.CommittedFirst == "Rerolled Faction" && fakeGiveName.CommittedSecond == "Rerolled Settlement",
        $"PLAY-24: Option 0 (OK) must commit both rerolled faction & settlement names, got '{fakeGiveName.CommittedFirst}' / '{fakeGiveName.CommittedSecond}'");

    // PLAY-23: Null-safe guard on non-player / uninitialized pawn workSettings
    ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(null);
});

RunTest("Play25_DialogMessageBoxForcePauseSync_And_SystemMenuExclusion", () =>
{
    int accepted = 0;
    int rejected = 0;
    var msgBox = (Dialog_MessageBox)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_MessageBox));
    msgBox.forcePause = true;
    msgBox.text = (TaggedString)"是否接受来自神殿的援军？";
    msgBox.buttonAText = "接受";
    msgBox.buttonAAction = () => accepted++;
    msgBox.buttonBText = "拒绝";
    msgBox.buttonBAction = () => rejected++;

    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(msgBox),
        "A1 State-Only Policy: Gameplay Dialog_MessageBox must stay local to Host and not broadcast DialogOpen popups");

    var optionsWindow = (Dialog_Options)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_Options));
    Assert(WorldEventSync.IsHostSystemMenuOpen(new List<Window> { optionsWindow, msgBox }),
        "PLAY-25: Dialog_Options on WindowStack must mark Host system menu open");

    var opts = WorldEventSync.BuildDialogMessageBoxOptions(msgBox);
    Assert(opts.Count == 2 && opts[0].Index == 0 && opts[0].Text == "接受" && opts[1].Index == 1 && opts[1].Text == "拒绝",
        "PLAY-25: BuildDialogMessageBoxOptions must preserve button A/B indices and labels");

    Assert(WorldEventSync.TryHandleHostDialogMessageBoxAction(msgBox, dialogId: 9902, optionIdx: 0) && accepted == 1 && rejected == 0,
        "PLAY-25: Option 0 must invoke buttonAAction");
    Assert(WorldEventSync.TryHandleHostDialogMessageBoxAction(msgBox, dialogId: 9902, optionIdx: 1) && accepted == 1 && rejected == 1,
        "PLAY-25: Option 1 must invoke buttonBAction");
});

RunTest("Play26_GlobalExposableRefreshIndexesAllGameMaps_And_WorldPawnsSig", () =>
{
    Assert(ThingScribeSerializer.TryExtractThingIdNumber("Thing_Alien_Miho42073", out int extractedId) && extractedId == 42073,
        $"PLAY-26: TryExtractThingIdNumber must extract 42073 from Thing_Alien_Miho42073, got {extractedId}");
    Assert(ThingScribeSerializer.TryExtractThingIdNumber("Faction_12", out int facId) && facId == 12,
        "PLAY-26: TryExtractThingIdNumber must continue extracting underscore-suffixed IDs");

    var prevGame = Current.Game;
    ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        var mihoDef = new ThingDef { defName = "Alien_Miho", thingClass = typeof(Pawn), category = ThingCategory.Pawn, saveCompressible = false };
        var pawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn.def = mihoDef;
        pawn.thingIDNumber = 42073;
        pawn.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        pawn.health.surgeryBills = new BillStack(pawn);
        map.listerThings.Add(pawn);

        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });
        Current.Game = game;

        var srcComp = new FakePawnIntDictComponent();
        srcComp.EnvoyJoinTimes[pawn] = 92273;
        Assert(ThingScribeSerializer.TrySerializeExposable(srcComp, out string compXml),
            "PLAY-26: Serialize FakePawnIntDictComponent");

        var dstComp = new FakePawnIntDictComponent();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dstComp, compXml, targetMap: null),
            "PLAY-26: TryRefreshExposableInPlace(targetMap: null) must succeed");
        Assert(dstComp.EnvoyJoinTimes.Count == 1 && dstComp.EnvoyJoinTimes.TryGetValue(pawn, out int joinTick) && joinTick == 92273,
            $"PLAY-26: Global GameComponent/WorldComponent refresh (targetMap: null) must resolve spawned Map Pawn Thing_Alien_Miho42073 without null dictionary key (count={dstComp.EnvoyJoinTimes.Count})");

        var wp = new WorldPawns();
        var aliveSet = (HashSet<Pawn>)typeof(WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(wp)!;
        aliveSet.Add(MakeFakePawn(877));
        ulong sig1 = HostSyncPublisher.ComputeWorldPawnsSignature(wp);
        aliveSet.Add(MakeFakePawn(878));
        ulong sig2 = HostSyncPublisher.ComputeWorldPawnsSignature(wp);
        Assert(sig1 != 0UL && sig1 != sig2,
            "PLAY-26: ComputeWorldPawnsSignature must change whenever WorldPawns membership changes");
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        Current.Game = prevGame;
    }
});

RunTest("Play27_DialogGrowthMomentChoices_And_DialogNamePawn_UniversalForcePauseSync", () =>
{
    var growthDlg = (Dialog_GrowthMomentChoices)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_GrowthMomentChoices));
    growthDlg.forcePause = true;
    var letter = (ChoiceLetter_GrowthMoment)RuntimeHelpers.GetUninitializedObject(typeof(ChoiceLetter_GrowthMoment));
    letter.pawn = MakeFakePawn(922);
    letter.passionGainsCount = 1;
    var s1 = new SkillDef { defName = "Intellectual", label = "intellectual" };
    var s2 = new SkillDef { defName = "Construction", label = "construction" };
    letter.passionChoices = new List<SkillDef> { s1, s2 };
    typeof(Dialog_GrowthMomentChoices).GetField("letter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
        .SetValue(growthDlg, letter);
    typeof(Dialog_GrowthMomentChoices).GetField("text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
        .SetValue(growthDlg, (TaggedString)"Patton reached age 14!");
    var chosenList = new List<SkillDef>();
    typeof(Dialog_GrowthMomentChoices).GetField("chosenPassions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
        .SetValue(growthDlg, chosenList);

    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(growthDlg),
        "A1 State-Only Policy: Dialog_GrowthMomentChoices must stay local to Host (letter & resulting choices sync via state)");
    WorldEventSync.BuildDialogGrowthMomentProxy(growthDlg, out _, out string body, out var opts);
    Assert(body.Contains("Patton reached age 14!", StringComparison.Ordinal) &&
           opts.Any(o => o.Index == 0) &&
           opts.Any(o => o.Index == 100) &&
           opts.Any(o => o.Index == 101),
        "PLAY-27: GrowthMoment proxy must expose OK and interactive passion choices");

    bool closedOnToggle = WorldEventSync.TryHandleHostDialogGrowthMomentAction(growthDlg, dialogId: 9903, optionIdx: 101);
    Assert(!closedOnToggle && chosenList.Count == 1 && ReferenceEquals(chosenList[0], s2),
        "PLAY-27: Selecting passion index 101 must keep dialog open and record chosen SkillDef");

    var namePawnDlg = (Dialog_NamePawn)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NamePawn));
    namePawnDlg.forcePause = true;
    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(namePawnDlg),
        "A1 State-Only Policy: Dialog_NamePawn must stay local to Host (resulting name syncs via RenamePawn)");
});

RunTest("Play28_PruneNullDictionaryKeyEntriesInXml_RemovesDestroyedPawnNullKeys", () =>
{
    var prevGame = Current.Game;
    ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        var mihoDef = new ThingDef { defName = "Alien_Miho", thingClass = typeof(Pawn), category = ThingCategory.Pawn, saveCompressible = false };
        var pawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn.def = mihoDef;
        pawn.thingIDNumber = 42073;
        pawn.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        pawn.health.surgeryBills = new BillStack(pawn);
        map.listerThings.Add(pawn);
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });
        Current.Game = game;

        const string destroyedKeyXml =
            "<RimCoopExposable><envoyJoinTimes><keys><li>Thing_Alien_Miho42073</li><li>null</li><li IsNull=\"True\" /></keys><values><li>240000</li><li>300000</li><li>360000</li></values></envoyJoinTimes></RimCoopExposable>";
        var dst = new FakePawnIntDictComponent();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dst, destroyedKeyXml, targetMap: null),
            "PLAY-28: Refreshing dictionary with Host-serialized destroyed '<li>null</li>' key must succeed");
        Assert(dst.EnvoyJoinTimes.Count == 1 && dst.EnvoyJoinTimes.TryGetValue(pawn, out int val) && val == 240000,
            $"PLAY-28: Valid key Thing_Alien_Miho42073->240000 must remain intact while null keys are pruned (count={dst.EnvoyJoinTimes.Count})");
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        Current.Game = prevGame;
    }
});

RunTest("Scribe_PreservesCompoundVerbIdsAlongsideInvalidThingRefs", () =>
{
    var doc = new System.Xml.XmlDocument();
    doc.LoadXml("""
        <thing><verbTracker><verbs>
          <li><loadID>Thing_Megaspider41267_0_Slash</loadID><currentTarget><thing>Thing_Mote_Text</thing></currentTarget></li>
          <li><loadID>Thing_Megaspider41267_1_Smash</loadID><currentDestination><thing>Thing_Human8</thing></currentDestination></li>
        </verbs></verbTracker></thing>
        """);
    int changes = ThingScribeSerializer.SanitizeUnnumberedThingRefsInXml(doc.DocumentElement);
    Assert(changes == 1 && doc.SelectSingleNode("//currentTarget/thing")!.InnerText == "null" &&
        doc.SelectSingleNode("//currentDestination/thing")!.InnerText == "Thing_Human8" &&
        doc.SelectSingleNode("//li[1]/loadID")!.InnerText == "Thing_Megaspider41267_0_Slash" &&
        doc.SelectSingleNode("//li[2]/loadID")!.InnerText == "Thing_Megaspider41267_1_Smash",
        $"Expected only the invalid Thing reference to be rewritten, got {changes} changes");
});

RunTest("Play29_SanitizeUnnumberedThingRefsInXml_PreventsMoteTextFormatException", () =>
{
    var prevGame = Current.Game;
    ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        var mihoDef = new ThingDef { defName = "Alien_Miho", thingClass = typeof(Pawn), category = ThingCategory.Pawn, saveCompressible = false };
        var pawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn.def = mihoDef;
        pawn.thingIDNumber = 42073;
        pawn.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        pawn.health.surgeryBills = new BillStack(pawn);
        map.listerThings.Add(pawn);
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });
        Current.Game = game;

        const string moteRefXml =
            "<RimCoopExposable><targetThing>Thing_Mote_Text</targetThing><negThing>Thing_Mote_Speech-1</negThing><envoyJoinTimes><keys><li>Thing_Alien_Miho42073</li><li>Thing_Mote_Text</li></keys><values><li>240000</li><li>702011</li></values></envoyJoinTimes></RimCoopExposable>";
        var dst = new FakeMoteRefAndDictComponent();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dst, moteRefXml, targetMap: null),
            "PLAY-29: Refreshing component containing unnumbered Thing_Mote_Text reference must succeed without FormatException");
        Assert(dst.TargetThing == null && dst.NegThing == null,
            "PLAY-29: Unnumbered Thing_Mote_Text and negative-ID Thing_Mote_Speech-1 references must resolve cleanly to null");
        Assert(dst.EnvoyJoinTimes.Count == 1 && dst.EnvoyJoinTimes.TryGetValue(pawn, out int val) && val == 240000,
            "PLAY-29: Unnumbered Thing_Mote_Text dictionary key must be sanitized to null and pruned cleanly");
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        Current.Game = prevGame;
    }
});

RunTest("Play30_DuplicateNullVerbLoadIds_DeduplicatedWithoutLoadedObjectDirectoryCollision", () =>
{
    const string twoNullVerbsXml =
        "<RimCoopExposable><verbs><li Class=\"Verb_MeleeAttackDamage\"><loadID>null</loadID></li><li Class=\"Verb_MeleeAttackDamage\" /></verbs></RimCoopExposable>";
    var holder = new FakeVerbListComponent();
    Assert(ThingScribeSerializer.TryRefreshExposableInPlace(holder, twoNullVerbsXml, targetMap: null),
        "PLAY-30: Refreshing component with multiple null-loadID Verb_MeleeAttackDamage entries must succeed");
    Assert(holder.Verbs.Count == 2 &&
           !string.IsNullOrEmpty(holder.Verbs[0].loadID) &&
           !string.IsNullOrEmpty(holder.Verbs[1].loadID) &&
           holder.Verbs[0].GetUniqueLoadID() != holder.Verbs[1].GetUniqueLoadID(),
        "PLAY-30: Both null-loadID Verbs must receive distinct non-empty loadIDs and complete ResolvingCrossRefs without Verb_null collision");
});

RunTest("Play31_PreSpawnAndColonistShouldInitializeWorkSettings_CoversPlayerAndSlavePawns", () =>
{
    var p = MakeFakePawn(71635);
    p.workSettings = new Pawn_WorkSettings(p);
    Assert(!ClientSyncApplier.ShouldInitializePawnWorkSettings(p),
        "PLAY-31: Non-player uninitialized pawn without player faction must not force workSettings initialization");

    var playerFaction = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
    playerFaction.def = new FactionDef { isPlayer = true, defName = "PlayerColony" };
    typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, playerFaction);
    Assert(ClientSyncApplier.ShouldInitializePawnWorkSettings(p),
        "PLAY-31: Player-faction / quest-joiner pawn must qualify for pre-Spawn workSettings initialization");
});

RunTest("Play32_DetachedVerbWithUnlabeledVerbProps_ToStringDoesNotThrowNreAfterPrepareCrossRefs", () =>
{
    var verb = new Verb_MeleeAttackDamage
    {
        verbProps = new VerbProperties { label = string.Empty }
    };
    var crossRefs = new CrossRefHandler();
    crossRefs.crossReferencingExposables.Add(verb);

    int fixedCount = ThingScribeSerializer.PrepareCrossReferencingExposablesBeforeFinalize(crossRefs);
    Assert(fixedCount >= 2 && verb.verbTracker != null && !string.IsNullOrEmpty(verb.loadID),
        "PLAY-32: Detached Verb must receive non-null ownerless VerbTracker and synthetic loadID before ResolvingCrossRefs");

    string rendered = verb.ToString();
    Assert(!string.IsNullOrEmpty(rendered) && rendered.Contains("Verb_MeleeAttackDamage", StringComparison.Ordinal),
        $"PLAY-32: Verb.ToString() must succeed without NullReferenceException, got: {rendered}");
});

RunTest("Play33_ForceCorpseInnerPawnDead_SetsHealthStateDeadDirectly", () =>
{
    var p = MakeFakePawn(42073);
    p.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
    typeof(Pawn_HealthTracker).GetField("pawn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p.health, p);
    typeof(Pawn_HealthTracker).GetField("healthState", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(p.health, PawnHealthState.Mobile);
    Assert(!p.Dead, "PLAY-33 precondition: Fake pawn starts Mobile");

    ThingScribeSerializer.ForceCorpseInnerPawnDead(p);
    Assert(p.Dead, "PLAY-33: ForceCorpseInnerPawnDead must transition Corpse inner Pawn to Dead state");
});

RunTest("Play34_ShouldBlockMirrorJobMutation_BlocksAllMirrorJobMutationsIncludingRemoteApplySideEffects", () =>
{
    Assert(MirrorClientPatches.ShouldBlockMirrorJobMutation(
            isRunningVisualCompTick: false,
            isMirrorLoading: false,
            isCurrentGameMirror: true,
            isApplyingRemote: false),
        "PLAY-34: Local Mirror Client StartJob/EndCurrentJob outside RunAsRemoteApply must be blocked (prevents SearchAndDestroy 10-jobs-in-one-tick)");

    Assert(MirrorClientPatches.ShouldBlockMirrorJobMutation(
            isRunningVisualCompTick: false,
            isMirrorLoading: false,
            isCurrentGameMirror: true,
            isApplyingRemote: true),
        "PLAY-34: Mirror Client must also block StartJob/EndCurrentJob side effects during RunAsRemoteApply (jobs sync exclusively via Scribe ExposeData)");

    Assert(!MirrorClientPatches.ShouldBlockMirrorJobMutation(
            isRunningVisualCompTick: false,
            isMirrorLoading: false,
            isCurrentGameMirror: false,
            isApplyingRemote: false),
        "PLAY-34: Host/singleplayer StartJob/EndCurrentJob must remain unblocked");
});

RunTest("Play35_LargeLateGameMapSubstateAndQuestManagerScribe_RoundTripsMultiMegabytePayloads", () =>
{
    Assert(SyncWireCodec.MaxXmlBytes >= 16 * 1024 * 1024, "PLAY-35: SyncWireCodec.MaxXmlBytes must allow >= 16 MiB late-game WorldPawns/ModComponents XML");
    Assert(RimCoop.Net.FrameCodec.MaxRawPayloadBytes >= 32 * 1024 * 1024, "PLAY-35: FrameCodec.MaxRawPayloadBytes must exceed SyncWireCodec.MaxXmlBytes");

    string largeXml = "<worldPawns>" + new string('X', 3 * 1024 * 1024) + "</worldPawns>";
    var subMsg = new MapSubstateScribeMessage(77L, -1, MapSubstateKind.WorldPawns, largeXml);
    byte[] rawSub = SyncWireCodec.EncodeMapSubstateScribe(subMsg);
    byte[] framedSub = RimCoop.Net.FrameCodec.Encode(RimCoop.Net.PacketType.MapSubstateScribe, rawSub, out int wireBytes);
    Assert(wireBytes < rawSub.Length / 10, "PLAY-35: LZ4 framing compresses multi-MiB MapSubstate XML tightly on the wire");
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(rawSub, out var decSub) && decSub != null && decSub.XmlPayload.Length == largeXml.Length,
        "PLAY-35: 3 MiB+ WorldPawns MapSubstateScribeMessage must encode & decode without InvalidDataException");
    _ = framedSub;

    var questMsg = new WorldEventMessage(77L, WorldEventKind.QuestManagerScribe, 0, 0, -1, 0, 0, false, string.Empty, string.Empty, largeXml);
    byte[] rawQuest = WorldEventProtocol.Encode(questMsg);
    Assert(WorldEventProtocol.TryDecode(rawQuest, out var decQuest) && decQuest.Text.Length == largeXml.Length,
        "PLAY-35: 3 MiB+ QuestManagerScribe WorldEventMessage must encode & decode cleanly");
});

RunTest("Play36_ResolvePendingQuestChoicesBeforeAccept_PreSelectsUnresolvedQuestPartChoice", () =>
{
    var quest = new Quest { id = 3601 };
    var qp = new QuestPart_Choice();
    var c0 = new QuestPart_Choice.Choice { rewards = new List<Reward> { new Reward_Goodwill { amount = 10 } } };
    var c1 = new QuestPart_Choice.Choice { rewards = new List<Reward> { new Reward_RoyalFavor { amount = 8 } } };
    qp.choices.Add(c0);
    qp.choices.Add(c1);
    quest.AddPart(qp);

    var clientQuest = new Quest { id = 3601 };
    var clientQp = new QuestPart_Choice();
    clientQp.choices.Add(new QuestPart_Choice.Choice { rewards = new List<Reward> { new Reward_RoyalFavor { amount = 8 } } });
    clientQuest.AddPart(clientQp);
    string sig = WorldEventSync.CaptureChosenQuestChoiceSignature(clientQuest);

    int resolved = WorldEventSync.ResolvePendingQuestChoicesBeforeAccept(quest, sig);
    Assert(resolved == 1 && qp.choices.Count == 1 && ReferenceEquals(qp.choices[0], c1),
        "PLAY-36: ResolvePendingQuestChoicesBeforeAccept must narrow QuestPart_Choice.choices to the chosen reward before Quest.Accept");
});

RunTest("Play37_Play38_NormalizeFactionRandomKey_MakesRemainderNonNegativeIncludingIntMinValue", () =>
{
    var fNeg = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
    fNeg.randomKey = -137;
    TolerantMirrorScribePatches.NormalizeFactionRandomKey(fNeg);
    Assert(fNeg.randomKey == 137 && (fNeg.randomKey % 10) >= 0,
        "PLAY-38: Negative Faction.randomKey must normalize to positive so PawnNameColorUtility.PawnNameColorOf never indexes < 0");

    var fMin = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
    fMin.randomKey = int.MinValue;
    TolerantMirrorScribePatches.NormalizeFactionRandomKey(fMin);
    Assert(fMin.randomKey == 0 && (fMin.randomKey % 10) == 0,
        "PLAY-38: int.MinValue Faction.randomKey must normalize safely to 0 without signed overflow");
});

RunTest("Perf02_SubstateCommitAfterSend_DoesNotPoisonHashOnSendFailure", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    var prevState = Current.ProgramState;
    var prevRole = RimCoopSession.Role;
    var prevServer = RimCoopSession.HostServer;
    var prevHandshake = typeof(RimCoopSession).GetField("_hostHandshake", All)!.GetValue(null);
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 402;
        map.areaManager = new AreaManager(map);
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        Current.ProgramState = ProgramState.Playing;

        var server = (RimCoop.Net.StreamHostServer)RuntimeHelpers.GetUninitializedObject(typeof(RimCoop.Net.StreamHostServer));
        var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, RimCoop.Net.StreamPeer>();
        typeof(RimCoop.Net.StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
        var handshake = new HostHandshakeCoordinator(Guid.NewGuid(), 402L, new ModManifest("1.7", new[] { new ModEntry("test", "test", new string('1', 64)) }));
        var authDict = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", All)!.GetValue(handshake)!;
        authDict[1] = new AuthenticatedPeer(1, Guid.NewGuid(), "perf02-peer", 0);

        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, RimCoopRole.Host);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, server);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, handshake);

        var pub = new HostSyncPublisher();
        pub.NotifyMapSubstateDirty(map, MapSubstateKind.Areas);
        var flushMethod = typeof(HostSyncPublisher).GetMethod("FlushMapSubstates", All)!;
        var peerList = authDict.Values.ToArray();

        // Peer 1 is absent from _peers so TrySendToPeer returns false (sent == 0).
        flushMethod.Invoke(pub, new object[] { peerList, 402L, 1000L, false });
        var pending = (HashSet<(int, MapSubstateKind)>)typeof(HostSyncPublisher).GetField("_pendingMapSubstates", All)!.GetValue(pub)!;
        var hashes = (Dictionary<(int, MapSubstateKind), ulong>)typeof(HostSyncPublisher).GetField("_lastSubstateHash", All)!.GetValue(pub)!;
        Assert(pub.SubstatesSent == 0, "PERF-02: SubstatesSent must remain 0 when no peer accepted packet");
        Assert(pending.Contains((402, MapSubstateKind.Areas)), "PERF-02: Failed substate send must stay dirty in _pendingMapSubstates for retry");
        Assert(!hashes.ContainsKey((402, MapSubstateKind.Areas)), "PERF-02: Failed substate send must not commit _lastSubstateHash");

        // Now attach a live peer queue and retry at the same timestamp (no false cooldown block).
        var livePeer = (RimCoop.Net.StreamPeer)RuntimeHelpers.GetUninitializedObject(typeof(RimCoop.Net.StreamPeer));
        var q = new Queue<RimCoop.Net.StreamPeer.QueuedFrame>();
        typeof(RimCoop.Net.StreamPeer).GetField("_highPriorityQueue", All)!.SetValue(livePeer, q);
        typeof(RimCoop.Net.StreamPeer).GetField("_normalQueue", All)!.SetValue(livePeer, q);
        typeof(RimCoop.Net.StreamPeer).GetField("_sendGate", All)!.SetValue(livePeer, new object());
        typeof(RimCoop.Net.StreamPeer).GetField("_codec", All)!.SetValue(livePeer, new RimCoop.Net.StatefulFrameCodec());
        typeof(RimCoop.Net.StreamPeer).GetField("_stats", All)!.SetValue(livePeer, new RimCoop.Net.NetStats());
        peers[1] = livePeer;

        flushMethod.Invoke(pub, new object[] { peerList, 402L, 1000L, false });
        Assert(pub.SubstatesSent == 1 && q.Count == 1, "PERF-02: Retry must deliver substate immediately once peer accepts");
        Assert(hashes.ContainsKey((402, MapSubstateKind.Areas)), "PERF-02: Hash must be committed after successful send");
    }
    finally
    {
        Current.Game = prevGame;
        Current.ProgramState = prevState;
        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, prevServer);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, prevHandshake);
    }
});

RunTest("Perf06_CheckMovingWorldObjects_ThrottlesIdleScanToOneHz", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        var wo = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
        typeof(WorldObjectsHolder).GetField("worldObjects", All)!.SetValue(wo, new List<WorldObject>());
        typeof(WorldObjectsHolder).GetField("travellingTransporters", All)!.SetValue(wo, new List<TravellingTransporters>());
        world.worldObjects = wo;
        game.World = world;
        Current.Game = game;

        var pub = new HostSyncPublisher();
        var checkMethod = typeof(HostSyncPublisher).GetMethod("CheckMovingWorldObjects", All)!;

        for (long t = 1000; t < 1950; t += 16)
            checkMethod.Invoke(pub, new object[] { t });
        Assert(pub.WorldObjectMoveChecks == 1, $"PERF-06: Expected 1 idle scan within 1000ms window, got {pub.WorldObjectMoveChecks}");

        checkMethod.Invoke(pub, new object[] { 2000L });
        Assert(pub.WorldObjectMoveChecks == 2, $"PERF-06: Expected 2nd scan at >=1000ms elapsed, got {pub.WorldObjectMoveChecks}");
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("Perf07_ReliableQueues_GridCoalescing_AndDesignationSlicing", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var pub = new HostSyncPublisher();

    // 64 revisions of 1024 snow cells + 1 roof -> must coalesce to 1025 entries without losing roof.
    for (int i = 0; i < 65536; i++)
        pub.EnqueueGridDeltaCore(7, (short)(i % 32), (short)((i / 32) % 32), GridDeltaKind.Snow, floatValue: (i / 1024) % 2);
    pub.EnqueueGridDeltaCore(7, 99, 99, GridDeltaKind.Roof, defName: "RoofConstructed");

    // Terrain and Foundation at the same cell must preserve chronological order (not coalesced).
    pub.EnqueueGridDeltaCore(7, 5, 5, GridDeltaKind.Terrain, defName: "Soil");
    pub.EnqueueGridDeltaCore(7, 5, 5, GridDeltaKind.Terrain, defName: "Concrete");

    var pendingGrids = (Dictionary<int, List<GridDeltaEntry>>)typeof(HostSyncPublisher).GetField("_pendingGrids", All)!.GetValue(pub)!;
    var list = pendingGrids[7];
    Assert(list.Count == 1027, $"PERF-07: Expected 1024 coalesced snow + 1 roof + 2 terrain = 1027, got {list.Count}");
    Assert(list.Any(e => e.Kind == GridDeltaKind.Roof && e.X == 99 && e.Z == 99), "PERF-07: Roof delta must not be evicted by snow revisions");
    Assert(list.Count(e => e.Kind == GridDeltaKind.Terrain && e.X == 5 && e.Z == 5) == 2, "PERF-07: Order-dependent Terrain deltas must not be coalesced");

    // 1600 designations must slice into 1024 + 576 without dropping any entries.
    for (int i = 0; i < 1600; i++)
        pub.EnqueueDesignationDeltaCore(7, new DesignationDeltaEntry(true, "Mine", (short)(i % 40), (short)(i / 40), -1, string.Empty));
    var pendingDes = (Dictionary<int, List<DesignationDeltaEntry>>)typeof(HostSyncPublisher).GetField("_pendingDesignations", All)!.GetValue(pub)!;
    var chunks = HostSyncPublisher.SliceDesignationDeltaBatches(pendingDes[7]).ToList();
    Assert(chunks.Count == 2 && chunks[0].Count == SyncWireCodec.MaxDesignationsPerBatch && chunks[1].Count == 576,
        $"PERF-07: Expected 2 designation chunks (1024 + 576), got {chunks.Count} chunks totaling {chunks.Sum(c => c.Count)}");
    Assert(pub.DesignationsDropped == 0 && pub.GridDeltasDropped == 0, "PERF-07: Burst within expanded caps must report 0 drops");
});

RunTest("GridDelta_WritesDuringEncodingStayInNextBatch", () =>
{
    var publisher = new HostSyncPublisher();
    publisher.EnqueueGridDeltaCore(2, 1, 2, GridDeltaKind.Fog, boolValue: true);
    var first = publisher.TakeGridDeltas()![2];
    using var cursor = first.GetEnumerator();
    Assert(cursor.MoveNext(), "First batch should contain a fog change");
    Parallel.For(0, 4096, i =>
    {
        publisher.EnqueueGridDeltaCore(2, 1, 2, GridDeltaKind.Fog, boolValue: false);
        publisher.EnqueueGridDeltaCore(2, (short)i, 0, GridDeltaKind.Terrain, "Soil");
    });
    Assert(!cursor.MoveNext() && first.Count == 1 && first[0].BoolValue,
        "An active reader must retain a stable frame during concurrent writes");
    var second = publisher.TakeGridDeltas()![2];
    Assert(second.Count == 4097 && second.Count(e => e.Kind == GridDeltaKind.Fog && !e.BoolValue) == 1 &&
        second.Where(e => e.Kind == GridDeltaKind.Terrain).Select(e => e.X).Distinct().Count() == 4096,
        "All terrain changes and the latest fog change must survive the frame swap");
    Assert(publisher.TakeGridDeltas() == null, "No duplicate frame after draining");
    publisher.EnqueueGridDeltaCore(2, 1, 2, GridDeltaKind.Fog);
    publisher.Reset();
    Assert(publisher.TakeGridDeltas() == null, "Reset must invalidate pending grids and indices");
});

RunTest("PatientHealth_SnapshotKeepsDeliveryWindowUntilWorldReset", () =>
{
    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
    var publisher = new HostSyncPublisher();
    var type = typeof(HostSyncPublisher);
    var tracked = (System.Collections.IDictionary)type.GetField("_patients", fields)!.GetValue(publisher)!;
    var sampleType = tracked.GetType().GetGenericArguments()[1];
    var key = (MapId: 2, PawnId: 20);
    var delivered = Activator.CreateInstance(sampleType, -1, 1000, 640, 123UL)!;
    tracked.Add(key, delivered);
    var reset = type.GetMethod("ResetPublisher", fields)!;
    reset.Invoke(publisher, [false]);
    reset.Invoke(publisher, [false]);
    Assert(delivered.Equals(tracked[key]), "Snapshot retries must keep the original delivery deadline and sample");
    publisher.Reset();
    Assert(tracked.Count == 0, "A new world must not inherit patients with reused map and pawn IDs");
});

RunTest("PatientHealth_RequiresUniqueCurrentMapAndCarrier", () =>
{
    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
    var previous = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 2;
        map.mapPawns = new MapPawns(map);
        typeof(Game).GetField("maps", fields)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        var list = (List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", fields)!.GetValue(map.mapPawns)!;
        var carrier = MakeFakePawn(10);
        var patient = MakeFakePawn(20);
        var index = typeof(Thing).GetField("mapIndexOrState", fields)!;
        index.SetValue(carrier, (sbyte)0);
        index.SetValue(patient, (sbyte)-1);
        list.Add(carrier);
        carrier.carryTracker = new Pawn_CarryTracker(carrier);
        carrier.carryTracker.innerContainer.InnerListForReading.Add(patient);
        Assert(ClientSyncApplier.ResolvePatient(map, 20, 10) == null, "Missing owner must be rejected");
        patient.holdingOwner = carrier.carryTracker.innerContainer;
        Assert(ClientSyncApplier.ResolvePatient(map, 20, 10) == patient &&
            ClientSyncApplier.ResolvePatient(map, 20, 11) == null &&
            ClientSyncApplier.ResolvePatient(map, 20, -1) == null, "Only the exact carrier may match");
        list.Add(carrier);
        Assert(ClientSyncApplier.ResolvePatient(map, 20, 10) == null, "Ambiguous patient must be rejected");
        list.RemoveAt(1);
        carrier.carryTracker.innerContainer.InnerListForReading.Clear();
        patient.holdingOwner = null;
        index.SetValue(patient, (sbyte)0);
        list.Add(patient);
        Assert(ClientSyncApplier.ResolvePatient(map, 20, 10) == null &&
            ClientSyncApplier.ResolvePatient(map, 20, -1) == patient, "Drop invalidates stale pickup updates");
    }
    finally { Current.Game = previous; }
});

RunTest("Perf08_FlushPawnPoses_SlowPeerRecoversFinalStationaryPose", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    var prevState = Current.ProgramState;
    var prevRole = RimCoopSession.Role;
    var prevServer = RimCoopSession.HostServer;
    var prevHandshake = typeof(RimCoopSession).GetField("_hostHandshake", All)!.GetValue(null);
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 408;
        map.mapPawns = new MapPawns(map);
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        Current.ProgramState = ProgramState.Playing;

        var server = (RimCoop.Net.StreamHostServer)RuntimeHelpers.GetUninitializedObject(typeof(RimCoop.Net.StreamHostServer));
        var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, RimCoop.Net.StreamPeer>();
        typeof(RimCoop.Net.StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
        var handshake = new HostHandshakeCoordinator(Guid.NewGuid(), 408L, new ModManifest("1.7", new[] { new ModEntry("test", "test", new string('1', 64)) }));
        var authDict = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", All)!.GetValue(handshake)!;
        var queues = new List<Queue<RimCoop.Net.StreamPeer.QueuedFrame>>();
        for (int id = 1; id <= 2; id++)
        {
            var sp = (RimCoop.Net.StreamPeer)RuntimeHelpers.GetUninitializedObject(typeof(RimCoop.Net.StreamPeer));
            var q = new Queue<RimCoop.Net.StreamPeer.QueuedFrame>();
            typeof(RimCoop.Net.StreamPeer).GetField("_highPriorityQueue", All)!.SetValue(sp, q);
            typeof(RimCoop.Net.StreamPeer).GetField("_normalQueue", All)!.SetValue(sp, q);
            typeof(RimCoop.Net.StreamPeer).GetField("_sendGate", All)!.SetValue(sp, new object());
            typeof(RimCoop.Net.StreamPeer).GetField("_codec", All)!.SetValue(sp, new RimCoop.Net.StatefulFrameCodec());
            typeof(RimCoop.Net.StreamPeer).GetField("_stats", All)!.SetValue(sp, new RimCoop.Net.NetStats());
            peers[id] = sp;
            authDict[id] = new AuthenticatedPeer(id, Guid.NewGuid(), "pose-peer-" + id, 0);
            queues.Add(q);
        }

        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, RimCoopRole.Host);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, server);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, handshake);

        var pawn = (FakePerf08Pawn)RuntimeHelpers.GetUninitializedObject(typeof(FakePerf08Pawn));
        pawn.def = new ThingDef { defName = "Perf08Pawn", thingClass = typeof(FakePerf08Pawn), category = ThingCategory.Pawn };
        pawn.thingIDNumber = 40801;
        pawn.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        pawn.PosX = 10f;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, new IntVec3(10, 0, 10));
        ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", All)!.GetValue(map.mapPawns)!).Add(pawn);

        var pub = new HostSyncPublisher();
        var flushPoses = typeof(HostSyncPublisher).GetMethod("FlushPawnPoses", All)!;
        var peerList = authDict.Values.ToArray();

        // Initial pose delivered to both peers.
        flushPoses.Invoke(pub, new object[] { peerList, 408L });
        Assert(queues[0].Count == 1 && queues[1].Count == 1, "PERF-08: Both peers must receive initial pose");
        foreach (var q in queues) while (q.TryDequeue(out _)) { }

        // Saturate peer 2's low-priority queue (cap 32) and move pawn to final resting spot.
        for (int i = 0; i < 32; i++) queues[1].Enqueue(new RimCoop.Net.StreamPeer.QueuedFrame(RimCoop.Net.PacketType.Ping, Array.Empty<byte>(), 0, 0, true));
        pawn.PosX = 11f;
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, new IntVec3(11, 0, 10));
        flushPoses.Invoke(pub, new object[] { peerList, 408L });
        Assert(queues[0].Count == 1 && queues[1].Count == 32 && pub.PoseSendDropped == 1,
            "PERF-08: Peer 1 must receive final pose while congested peer 2 drops it");

        // Drain queues and flush while pawn stays stationary.
        foreach (var q in queues) while (q.TryDequeue(out _)) { }
        flushPoses.Invoke(pub, new object[] { peerList, 408L });
        Assert(queues[0].Count == 0 && queues[1].Count == 1,
            $"PERF-08: Congested peer 2 must receive catch-up pose once queue drains (peer1={queues[0].Count}, peer2={queues[1].Count})");

        // Subsequent stationary flushes must emit nothing to either peer.
        foreach (var q in queues) while (q.TryDequeue(out _)) { }
        flushPoses.Invoke(pub, new object[] { peerList, 408L });
        Assert(queues[0].Count == 0 && queues[1].Count == 0, "PERF-08: No duplicate catch-up poses after recovery");
    }
    finally
    {
        Current.Game = prevGame;
        Current.ProgramState = prevState;
        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, prevServer);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, prevHandshake);
    }
});

RunTest("Perf09_ClientSyncApplier_DefersSuppressedRefreshAndAppliesOnExpiry", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    var prevState = Current.ProgramState;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 409;
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        Current.ProgramState = ProgramState.Playing;

        var thing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        thing.def = new ThingDef { defName = "Perf09Item", thingClass = typeof(Thing), category = ThingCategory.Item, stackLimit = 75 };
        thing.thingIDNumber = 40901;
        thing.stackCount = 10;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)0);
        map.listerThings.AllThings.Add(thing);

        var applier = new ClientSyncApplier();
        applier.SuppressInspectRefresh(40901, 350);

        DefDatabase<ThingDef>.Add(thing.def);
        thing.stackCount = 22;
        Assert(ThingScribeSerializer.TrySerializeThing(thing, out string xml1), "PERF-09: Failed to serialize msg1");
        thing.stackCount = 37;
        Assert(ThingScribeSerializer.TrySerializeThing(thing, out string xml2), "PERF-09: Failed to serialize msg2");
        thing.stackCount = 10;

        var applyRefresh = typeof(ClientSyncApplier).GetMethod("ApplyThingRefresh", All)!;
        var msg1 = new ThingScribeMessage(409L, 409, 40901, 5, 5, 0, xml1);
        var msg2 = new ThingScribeMessage(409L, 409, 40901, 5, 5, 0, xml2);
        applyRefresh.Invoke(applier, new object[] { msg1 });
        applyRefresh.Invoke(applier, new object[] { msg2 });

        Assert(applier.RefreshesDeferred == 2 && applier.RefreshesDeferredApplied == 0,
            "PERF-09: Suppressed refreshes must be deferred/coalesced rather than applied immediately");

        // Before expiry, TickUiMaintenance must not apply the deferred refresh.
        long nowMs = Environment.TickCount64;
        applier.TickUiMaintenance(nowMs + 50);
        Assert(applier.RefreshesDeferredApplied == 0, "PERF-09: Deferred refresh must wait until suppression window expires");

        // After expiry, TickUiMaintenance must apply the latest coalesced refresh even when _resourceCounterDirty == false.
        applier.TickUiMaintenance(nowMs + 500);
        Assert(applier.RefreshesDeferredApplied == 1, $"PERF-09: Expected 1 deferred refresh applied after expiry, got {applier.RefreshesDeferredApplied}");

        // Despawn while suppressed must discard pending deferred refresh cleanly.
        applier.SuppressInspectRefresh(40901, 350);
        applyRefresh.Invoke(applier, new object[] { msg1 });
        var applyDespawn = typeof(ClientSyncApplier).GetMethod("ApplyThingDespawn", All)!;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(thing, (sbyte)-1); // already despawned so DeSpawn isn't called on bare Thing
        applyDespawn.Invoke(applier, new object[] { new ThingDespawnMessage(409L, 409, 40901, (byte)DestroyMode.Vanish) });
        Assert(applier.RefreshesDeferredDiscarded == 1, "PERF-09: Despawn must discard any queued deferred refresh for that Thing");
    }
    finally
    {
        Current.Game = prevGame;
        Current.ProgramState = prevState;
    }
});

RunTest("Perf04_Perf12_DirtyScanXmlReuse_AndInspectSerializeCache", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    var prevState = Current.ProgramState;
    var prevRole = RimCoopSession.Role;
    var prevServer = RimCoopSession.HostServer;
    var prevHandshake = typeof(RimCoopSession).GetField("_hostHandshake", All)!.GetValue(null);
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 412;
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        Current.ProgramState = ProgramState.Playing;

        var server = (StreamHostServer)RuntimeHelpers.GetUninitializedObject(typeof(StreamHostServer));
        var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, StreamPeer>();
        typeof(StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
        var handshake = new HostHandshakeCoordinator(Guid.NewGuid(), 412L, new ModManifest("1.7", new[] { new ModEntry("test", "test", new string('1', 64)) }));
        var authDict = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", All)!.GetValue(handshake)!;
        var queues = new List<Queue<StreamPeer.QueuedFrame>>();
        for (int id = 1; id <= 2; id++)
        {
            var sp = (StreamPeer)RuntimeHelpers.GetUninitializedObject(typeof(StreamPeer));
            var q = new Queue<StreamPeer.QueuedFrame>();
            typeof(StreamPeer).GetField("_highPriorityQueue", All)!.SetValue(sp, q);
            typeof(StreamPeer).GetField("_normalQueue", All)!.SetValue(sp, q);
            typeof(StreamPeer).GetField("_sendGate", All)!.SetValue(sp, new object());
            typeof(StreamPeer).GetField("_codec", All)!.SetValue(sp, new StatefulFrameCodec());
            typeof(StreamPeer).GetField("_stats", All)!.SetValue(sp, new NetStats());
            peers[id] = sp;
            authDict[id] = new AuthenticatedPeer(id, Guid.NewGuid(), "perf12-peer-" + id, 0);
            queues.Add(q);
        }

        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, RimCoopRole.Host);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, server);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, handshake);

        var item = (FakePerfCountingThing)RuntimeHelpers.GetUninitializedObject(typeof(FakePerfCountingThing));
        item.def = new ThingDef { defName = "PerfCountingItem", thingClass = typeof(FakePerfCountingThing), category = ThingCategory.Item, stackLimit = 75 };
        item.thingIDNumber = 41201;
        item.stackCount = 1;
        item.Value = 10;
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(item, (sbyte)0);
        map.listerThings.AllThings.Add(item);

        var pub = new HostSyncPublisher();
        var peerList = authDict.Values.ToArray();

        // PERF-12: 24 simultaneous inspect request pairs from 2 peers -> 48 responses, only 1 ExposeData(Saving)!
        byte[] reqPayload = SyncWireCodec.EncodeInspectRefreshRequest(new InspectRefreshRequestMessage(412L, 412, 41201));
        item.SaveCalls = 0;
        for (int i = 0; i < 24; i++)
        {
            pub.HandleInspectRefreshRequest(peerList[0], reqPayload);
            pub.HandleInspectRefreshRequest(peerList[1], reqPayload);
        }
        Assert(queues[0].Count == 24 && queues[1].Count == 24, "PERF-12: Both peers must receive all 24 inspect responses");
        Assert(item.SaveCalls <= 2 && pub.InspectSerializeCacheHits >= 46,
            $"PERF-12: Expected <=2 saves and >=46 cache hits for 48 simultaneous inspect requests, got saves={item.SaveCalls}, hits={pub.InspectSerializeCacheHits}");

        // PERF-04: Dirty scan baseline + 1 mutation -> dirty scan saves once, FlushThingRefreshes reuses XML (0 extra saves)!
        foreach (var q in queues) while (q.TryDequeue(out _)) { }
        var scanMethod = typeof(HostSyncPublisher).GetMethod("ScanModThingsForDirtyState", All)!;
        var flushRefreshMethod = typeof(HostSyncPublisher).GetMethod("FlushThingRefreshes", All)!;
        scanMethod.Invoke(pub, new object[] { 1000L }); // establish baseline hash
        item.Value = 99;
        item.SaveCalls = 0;
        scanMethod.Invoke(pub, new object[] { 2000L });
        int savesAfterScan = item.SaveCalls;
        flushRefreshMethod.Invoke(pub, new object[] { peerList, 412L, 32 });
        int savesAfterFlush = item.SaveCalls;
        Assert(savesAfterScan == 1 && savesAfterFlush == 1 && pub.DirtyScanXmlReused == 1,
            $"PERF-04: Expected 1 save in scan and 0 extra saves in flush (reused=1), got scan={savesAfterScan}, flush={savesAfterFlush}, reused={pub.DirtyScanXmlReused}");
        Assert(queues[0].Count == 1 && queues[1].Count == 1, "PERF-04: Both peers must receive refreshed Thing");
    }
    finally
    {
        Current.Game = prevGame;
        Current.ProgramState = prevState;
        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, prevServer);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, prevHandshake);
    }
});

RunTest("Perf10_EntityLookup_PopulateThingIndex_MatchesLinearLookup", () =>
{
    var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
    map.uniqueID = 410;
    map.listerThings = new ListerThings(ListerThingsUse.Global);
    var def = new ThingDef { defName = "Perf10Item", thingClass = typeof(Thing), category = ThingCategory.Item };
    for (int i = 1; i <= 200; i++)
    {
        var t = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
        t.def = def;
        t.thingIDNumber = i * 7;
        map.listerThings.AllThings.Add(t);
    }

    var index = new Dictionary<int, Thing>(64);
    EntityLookup.PopulateThingIndex(map, index);
    Assert(index.Count == 200, $"PERF-10: Expected 200 indexed things, got {index.Count}");
    for (int i = 1; i <= 200; i += 19)
    {
        int id = i * 7;
        Assert(ReferenceEquals(index[id], EntityLookup.FindThingOnMap(map, id)), "PERF-10: Indexed lookup must return exact same reference");
    }
});

RunTest("Perf11_RequestImmediateFlush_SharesSingleFrameBudgetAndPoseThrottle", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var prevGame = Current.Game;
    var prevState = Current.ProgramState;
    var prevRole = RimCoopSession.Role;
    var prevServer = RimCoopSession.HostServer;
    var prevHandshake = typeof(RimCoopSession).GetField("_hostHandshake", All)!.GetValue(null);
    var prevReadyPeers = (HashSet<int>)typeof(MirrorWorldBootstrap).GetField("SnapshotStartedPeers", All)!.GetValue(null)!;
    bool hadPeer1 = prevReadyPeers.Contains(1);
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 411;
        game.World = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.mapPawns = new MapPawns(map);
        typeof(Game).GetField("maps", All)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        Current.ProgramState = ProgramState.Playing;

        var server = (StreamHostServer)RuntimeHelpers.GetUninitializedObject(typeof(StreamHostServer));
        var peers = new System.Collections.Concurrent.ConcurrentDictionary<int, StreamPeer>();
        typeof(StreamHostServer).GetField("_peers", All)!.SetValue(server, peers);
        var handshake = new HostHandshakeCoordinator(Guid.NewGuid(), 411L, new ModManifest("1.7", new[] { new ModEntry("test", "test", new string('1', 64)) }));
        var authDict = (Dictionary<int, AuthenticatedPeer>)typeof(HostHandshakeCoordinator).GetField("_authenticated", All)!.GetValue(handshake)!;
        var sp = (StreamPeer)RuntimeHelpers.GetUninitializedObject(typeof(StreamPeer));
        var q = new Queue<StreamPeer.QueuedFrame>();
        typeof(StreamPeer).GetField("_highPriorityQueue", All)!.SetValue(sp, q);
        typeof(StreamPeer).GetField("_normalQueue", All)!.SetValue(sp, q);
        typeof(StreamPeer).GetField("_sendGate", All)!.SetValue(sp, new object());
        typeof(StreamPeer).GetField("_codec", All)!.SetValue(sp, new StatefulFrameCodec());
        typeof(StreamPeer).GetField("_stats", All)!.SetValue(sp, new NetStats());
        peers[1] = sp;
        authDict[1] = new AuthenticatedPeer(1, Guid.NewGuid(), "perf11-peer", 0);
        prevReadyPeers.Add(1);

        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, RimCoopRole.Host);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, server);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, handshake);

        var def = new ThingDef { defName = "Perf11Item", thingClass = typeof(FakePerfCountingThing), category = ThingCategory.Item };
        for (int i = 0; i < 100; i++)
        {
            var t = (FakePerfCountingThing)RuntimeHelpers.GetUninitializedObject(typeof(FakePerfCountingThing));
            t.def = def;
            t.thingIDNumber = 41100 + i;
            typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(t, (sbyte)0);
            map.listerThings.AllThings.Add(t);
        }

        var pawn = (FakePerf08Pawn)RuntimeHelpers.GetUninitializedObject(typeof(FakePerf08Pawn));
        pawn.def = new ThingDef { defName = "Perf11Pawn", thingClass = typeof(FakePerf08Pawn), category = ThingCategory.Pawn };
        pawn.thingIDNumber = 41201;
        pawn.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
        typeof(Thing).GetField("mapIndexOrState", All)!.SetValue(pawn, (sbyte)0);
        typeof(Thing).GetField("positionInt", All)!.SetValue(pawn, new IntVec3(10, 0, 10));
        ((List<Pawn>)typeof(MapPawns).GetField("pawnsSpawned", All)!.GetValue(map.mapPawns)!).Add(pawn);

        var pub = new HostSyncPublisher();
        // Use a fixed clock so JIT and GC do not inadvertently start a second frame.
        for (int i = 0; i < 32; i++)
        {
            pawn.PosX = 10f + i * 0.01f;
            pub.RequestImmediateFlushAt(5000);
        }
        Assert(pub.PosesBatchesSent == 1 && q.Count(frame => frame.Type == PacketType.PawnPoseBatch) == 1,
            $"PERF-11: exactly one pose publication in the frame (poses={pub.PosesBatchesSent}, all frames={q.Count})");
        Assert(pub.DirtyScanEvaluated > 0 && pub.DirtyScanEvaluated <= HostSyncPublisher.DirtyScanMaxEntitiesPerFrame,
            $"PERF-11: 32 back-to-back RequestImmediateFlush calls must share 12-entity frame budget, got {pub.DirtyScanEvaluated}");
    }
    finally
    {
        if (!hadPeer1) prevReadyPeers.Remove(1);
        Current.Game = prevGame;
        Current.ProgramState = prevState;
        typeof(RimCoopSession).GetProperty("Role", All)!.SetValue(null, prevRole);
        typeof(RimCoopSession).GetProperty("HostServer", All)!.SetValue(null, prevServer);
        typeof(RimCoopSession).GetField("_hostHandshake", All)!.SetValue(null, prevHandshake);
    }
});

RunTest("Perf13_ClientTransportInbox_BoundsUnpumpedBackpressure", () =>
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var client = (StreamClientConnection)RuntimeHelpers.GetUninitializedObject(typeof(StreamClientConnection));
    typeof(StreamClientConnection).GetField("_gate", All)!.SetValue(client, new object());
    var inbox = new System.Collections.Concurrent.ConcurrentQueue<IncomingPacket>();
    var receive = typeof(StreamClientConnection).GetMethod("Receive", All)!;

    // Enqueue (MaxClientInboxPackets + 256) x 2 KiB reliable delta packets -> must cap at 16384 packets (32 MiB) and flag overflow.
    int pktSize = StreamClientConnection.MaxClientInboxBytes / StreamClientConnection.MaxClientInboxPackets;
    for (int i = 0; i < StreamClientConnection.MaxClientInboxPackets + 256; i++)
        receive.Invoke(client, new object[] { inbox, new IncomingPacket(1, PacketType.ThingRefreshScribe, new byte[pktSize], 0) });

    Assert(inbox.Count == StreamClientConnection.MaxClientInboxPackets,
        $"PERF-13: Expected inbox capped at {StreamClientConnection.MaxClientInboxPackets}, got {inbox.Count}");
    Assert(client.InboxBytes <= StreamClientConnection.MaxClientInboxBytes && client.InboxOverflowed,
        "PERF-13: Client inbox bytes must stay <= 32 MiB and flag InboxOverflowed");

    // Control / snapshot packets must still be admitted even when delta inbox is at cap.
    receive.Invoke(client, new object[] { inbox, new IncomingPacket(1, PacketType.WorldSnapshotBegin, new byte[64], 0) });
    Assert(inbox.Count == StreamClientConnection.MaxClientInboxPackets + 1,
        "PERF-13: Control/snapshot packets must never be dropped by delta backpressure cap");
});

RunTest("Perf14_SnapshotSender_ReusesPrecomputedSha256AndPumpsOnce", () =>
{
    byte[] data = new byte[1024 * 1024];
    byte[] sha = SnapshotProtocol.ComputeSha256(data);
    var sender = new SnapshotSender();
    for (int peerId = 1; peerId <= 4; peerId++)
        sender.QueueSnapshot(peerId, 414L, 100, data, sha);

    var chunksPerPeer = new int[4];
    sender.Pump((peerId, type, _) =>
    {
        if (type == PacketType.WorldSnapshotChunk)
            chunksPerPeer[peerId - 1]++;
        return true;
    });
    Assert(chunksPerPeer.All(c => c == SnapshotSender.DefaultMaxChunksPerPump),
        $"PERF-14: Single pump after multi-peer enqueue must dispatch uniform 4 chunks/peer, got [{string.Join(",", chunksPerPeer)}]");
});

RunTest("PERF-01: WorldObject movement delta separates from structural signature and roundtrips in place", () =>
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    var holderHost = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
    var holderClient = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));

    static Caravan MakeCaravan(int id, int tileId, bool moving, int destTileId, int nextTileId, float costLeft, float costTotal)
    {
        var c = (Caravan)RuntimeHelpers.GetUninitializedObject(typeof(Caravan));
        c.ID = id;
        c.def = new WorldObjectDef { defName = "Caravan" };
        typeof(WorldObject).GetField("tile", Flags)?.SetValue(c, new PlanetTile(tileId, 0));
        c.pather = (Caravan_PathFollower)RuntimeHelpers.GetUninitializedObject(typeof(Caravan_PathFollower));
        typeof(Caravan_PathFollower).GetField("caravan", Flags)?.SetValue(c.pather, c);
        typeof(Caravan_PathFollower).GetField("moving", Flags)?.SetValue(c.pather, moving);
        typeof(Caravan_PathFollower).GetField("destTile", Flags)?.SetValue(c.pather, new PlanetTile(destTileId, 0));
        typeof(Caravan_PathFollower).GetField("nextTile", Flags)?.SetValue(c.pather, new PlanetTile(nextTileId, 0));
        typeof(Caravan_PathFollower).GetField("nextTileCostLeft", Flags)?.SetValue(c.pather, costLeft);
        typeof(Caravan_PathFollower).GetField("nextTileCostTotal", Flags)?.SetValue(c.pather, costTotal);
        c.tweener = new Caravan_Tweener(c);
        return c;
    }

    var hostCaravan = MakeCaravan(77, 100, true, 120, 101, 450.5f, 1000f);
    var clientCaravan = MakeCaravan(77, 100, false, -1, -1, 0f, 0f);
    var tweenedPosField = typeof(Caravan_Tweener).GetField("tweenedPos", Flags)!;
    tweenedPosField.SetValue(hostCaravan.tweener, new Vector3(1.25f, 2.5f, 3.75f));
    tweenedPosField.SetValue(clientCaravan.tweener, new Vector3(-4f, -5f, -6f));
    typeof(WorldObjectsHolder).GetField("worldObjects", Flags)!.SetValue(holderHost, new List<WorldObject> { hostCaravan });
    typeof(WorldObjectsHolder).GetField("worldObjects", Flags)!.SetValue(holderClient, new List<WorldObject> { clientCaravan });

    ulong structBefore = HostSyncPublisher.ComputeWorldObjectsStructureSignature(holderHost);
    ulong moveBefore = HostSyncPublisher.ComputeWorldObjectsMovementSignature(holderHost);

    // Advance tile + pather cost without changing world object roster or caravan members
    typeof(WorldObject).GetField("tile", Flags)?.SetValue(hostCaravan, new PlanetTile(101, 0));
    typeof(Caravan_PathFollower).GetField("nextTile", Flags)?.SetValue(hostCaravan.pather, new PlanetTile(102, 0));
    typeof(Caravan_PathFollower).GetField("nextTileCostLeft", Flags)?.SetValue(hostCaravan.pather, 312.25f);

    ulong structAfterMove = HostSyncPublisher.ComputeWorldObjectsStructureSignature(holderHost);
    ulong moveAfterMove = HostSyncPublisher.ComputeWorldObjectsMovementSignature(holderHost);
    Assert(structBefore == structAfterMove,
        "PERF-01: Pure caravan tile/pather movement must not change structural signature.");
    Assert(moveBefore != moveAfterMove,
        "PERF-01: Caravan movement must change movement signature.");

    Assert(HostSyncPublisher.TryBuildWorldObjectMovePayload(holderHost, out string payload),
        "PERF-01: Moving vanilla caravan must build WORLDMOVE payload.");
    Assert(payload.StartsWith(HostSyncPublisher.WorldObjectMovePrefix, StringComparison.Ordinal) && payload.Length < 220,
        $"PERF-01: WORLDMOVE payload must be compact, got len={payload.Length}");

    Assert(ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, payload),
        "PERF-01: Client must apply WORLDMOVE payload in place.");
    Assert(clientCaravan.Tile.tileId == 101, $"PERF-01: Client tile should update to 101, got {clientCaravan.Tile.tileId}");
    Assert(typeof(Caravan_PathFollower).GetField("moving", Flags)?.GetValue(clientCaravan.pather) is true,
        "PERF-01: Client caravan pather should be marked moving.");
    Assert(clientCaravan.pather.Destination.tileId == 120,
        $"PERF-01: Client destination should be 120, got {clientCaravan.pather.Destination.tileId}");
    Assert(Math.Abs((float)typeof(Caravan_PathFollower).GetField("nextTileCostLeft", Flags)!.GetValue(clientCaravan.pather)! - 312.25f) < 0.001f,
        "PERF-01: Client nextTileCostLeft should match host bit-exact.");
    Assert(clientCaravan.tweener.TweenedPos == new Vector3(1.25f, 2.5f, 3.75f),
        $"PERF-01: Client Caravan_Tweener position should match host, got {clientCaravan.tweener.TweenedPos}.");

    // The rendered position itself is part of the movement signature. This catches
    // a mirror whose world icon is stuck while pather cost remains unchanged.
    var movedTweenedPos = new Vector3(8.5f, 9.5f, 10.5f);
    tweenedPosField.SetValue(hostCaravan.tweener, movedTweenedPos);
    Assert(HostSyncPublisher.ComputeWorldObjectsMovementSignature(holderHost) != moveAfterMove,
        "PERF-01: Caravan tweener movement must dirty the movement signature.");
    Assert(HostSyncPublisher.TryBuildWorldObjectMovePayload(holderHost, out var movedPayload) &&
           ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, movedPayload) &&
           clientCaravan.tweener.TweenedPos == movedTweenedPos,
        "PERF-01: Updated Caravan tweener position must round-trip.");

    ulong beforePause = HostSyncPublisher.ComputeWorldObjectsMovementSignature(holderHost);
    var pause = typeof(Caravan_PathFollower).GetField("paused", Flags)!;
    pause.SetValue(hostCaravan.pather, true);
    Assert(HostSyncPublisher.ComputeWorldObjectsMovementSignature(holderHost) != beforePause &&
           HostSyncPublisher.ComputeWorldObjectsStructureSignature(holderHost) == structBefore,
        "Pausing must dirty movement without changing world membership.");
    Assert(HostSyncPublisher.TryBuildWorldObjectMovePayload(holderHost, out var paused) &&
           ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, paused) &&
           pause.GetValue(clientCaravan.pather) is true, "Pause must reach the existing client pather.");
    var baselineObjects = new List<WorldObject>();
    var baselineHolder = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
    typeof(WorldObjectsHolder).GetField("worldObjects", Flags)!.SetValue(baselineHolder, baselineObjects);
    Assert(!HostSyncPublisher.TryBuildWorldObjectMovePayload(baselineHolder, out _, caravansOnly: true),
        "Empty worlds must not send a movement baseline.");
    baselineObjects.Add((TravellingTransporters)RuntimeHelpers.GetUninitializedObject(typeof(TravellingTransporters)));
    Assert(!HostSyncPublisher.TryBuildWorldObjectMovePayload(baselineHolder, out _, caravansOnly: true),
        "A caravan baseline must exclude other moving world objects.");
    baselineObjects.Add(hostCaravan);
    Assert(HostSyncPublisher.TryBuildWorldObjectMovePayload(baselineHolder, out var baseline, caravansOnly: true) && baseline == paused,
        "A paused caravan must receive its complete position baseline in a mixed world.");
    string[] pausedFields = paused.Split('|');
    string legacyWithPause = string.Join('|', pausedFields.Take(12));
    string legacyWithoutPause = string.Join('|', pausedFields.Take(11));
    Assert(pausedFields.Length == 15, "Caravan movement must include all three visual coordinates.");
    Assert(ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, legacyWithPause) &&
           pause.GetValue(clientCaravan.pather) is true && clientCaravan.tweener.TweenedPos == movedTweenedPos,
        "Legacy twelve-field rows must apply pause and leave the icon position intact.");
    foreach (var tail in new[] { "|0", "|0|0", "|0|0|NaN", "|0|2139095040|0", "|-4194304|0|0", "|0|0|0|0" })
    {
        Assert(!ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, legacyWithPause[..^1] + "0" + tail) &&
               pause.GetValue(clientCaravan.pather) is true && clientCaravan.tweener.TweenedPos == movedTweenedPos,
            "Malformed or nonfinite coordinate tails must not change the pather or icon.");
    }
    pausedFields[11] = "9";
    Assert(!ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, string.Join('|', pausedFields)) &&
           pause.GetValue(clientCaravan.pather) is true, "Invalid pause flags must not mutate movement.");
    Assert(ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, legacyWithoutPause) &&
           pause.GetValue(clientCaravan.pather) is true, "Legacy eleven-field rows must preserve pause.");
    Assert(ClientSyncApplier.TryApplyWorldObjectMovePayload(holderClient, payload) &&
           pause.GetValue(clientCaravan.pather) is false, "Resume must clear the client pause flag.");

    // Adding a new world object MUST change structural signature
    var extra = MakeCaravan(78, 200, false, -1, -1, 0f, 0f);
    ((List<WorldObject>)typeof(WorldObjectsHolder).GetField("worldObjects", Flags)!.GetValue(holderHost)!).Add(extra);
    ulong structAfterAdd = HostSyncPublisher.ComputeWorldObjectsStructureSignature(holderHost);
    Assert(structAfterAdd != structBefore,
        "PERF-01: Adding a new WorldObject must change structural signature.");
});

RunTest("Quest dependencies resolve unspawned ship things after both cache rebuild and incremental refresh", () =>
{
    var original = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        game.transportShipManager = new TransportShipManager();
        Current.Game = game;
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        var ship = new TransportShip { loadID = 14 };
        game.transportShipManager.RegisterShipObject(ship);
        foreach (int id in new[] { 264920, 264921 })
        {
            ship.shipThing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
            ship.shipThing.def = new ThingDef { defName = "TestShuttle", category = ThingCategory.Item, thingClass = typeof(Thing) };
            ship.shipThing.thingIDNumber = id;
            if (id == 264921)
                Assert(ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(game.transportShipManager), "Refresh ship domain");
            var source = new FakeMoteRefAndDictComponent { TargetThing = ship.shipThing };
            var dest = new FakeMoteRefAndDictComponent();
            Assert(ThingScribeSerializer.TrySerializeExposable(source, out var xml) &&
                   ThingScribeSerializer.TryRefreshExposableInPlace(dest, xml, null) &&
                   ReferenceEquals(dest.TargetThing, ship.shipThing), "Resolve the live unspawned shuttle by reference.");
        }
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        Current.Game = original;
    }
});

RunTest("PERF-03: Domain-scoped live cross-ref cache refresh avoids full map rebuild", () =>
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    var prevGame = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        var woh = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
        var woList = new List<WorldObject>();
        typeof(WorldObjectsHolder).GetField("worldObjects", Flags)!.SetValue(woh, woList);
        world.worldObjects = woh;
        typeof(Game).GetField("worldInt", Flags)?.SetValue(game, world);

        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        var def = new ThingDef { defName = "Perf03Thing", category = ThingCategory.Item, thingClass = typeof(Thing), saveCompressible = false };
        for (int i = 1; i <= 64; i++)
        {
            var t = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
            t.def = def;
            t.thingIDNumber = 5000 + i;
            map.listerThings.AllThings.Add(t);
        }
        typeof(Game).GetField("maps", Flags)!.SetValue(game, new List<Map> { map });
        Current.Game = game;

        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();

        var targetThing = map.listerThings.AllThings[63];
        var holderRef = new FakeMoteRefAndDictComponent { TargetThing = targetThing };
        Assert(ThingScribeSerializer.TrySerializeExposable(holderRef, out string thingXml), "PERF-03: serialize ref failed");

        var dest1 = new FakeMoteRefAndDictComponent();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dest1, thingXml, null), "PERF-03: initial resolve failed");
        Assert(ReferenceEquals(dest1.TargetThing, targetThing), "PERF-03: initial ref mismatch");
        Assert(ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            $"PERF-03: Expected 1 initial full rebuild, got {ThingScribeSerializer.LiveCrossRefFullRebuildCount}");

        // Now add a new WorldObject and perform domain-scoped refresh (no map scan!)
        var newWo = (Caravan)RuntimeHelpers.GetUninitializedObject(typeof(Caravan));
        newWo.ID = 901;
        newWo.def = new WorldObjectDef { defName = "Caravan" };
        woList.Add(newWo);

        Assert(ThingScribeSerializer.TryRefreshLiveCrossRefDomainInPlace(woh),
            "PERF-03: Domain-scoped refresh for WorldObjectsHolder must succeed.");
        Assert(ThingScribeSerializer.LiveCrossRefDomainRefreshCount == 1,
            $"PERF-03: Expected 1 domain refresh, got {ThingScribeSerializer.LiveCrossRefDomainRefreshCount}");
        Assert(ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            $"PERF-03: Domain refresh must not trigger full rebuild, got {ThingScribeSerializer.LiveCrossRefFullRebuildCount}");

        // Resolving the map Thing again must hit the warm cache with 0 additional full rebuilds
        var dest2 = new FakeMoteRefAndDictComponent();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dest2, thingXml, null), "PERF-03: post-domain resolve failed");
        Assert(ReferenceEquals(dest2.TargetThing, targetThing), "PERF-03: map Thing ref lost after domain refresh");
        Assert(ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            $"PERF-03: Warm map Thing resolve after domain refresh must keep rebuilds=1, got {ThingScribeSerializer.LiveCrossRefFullRebuildCount}");
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        Current.Game = prevGame;
    }
});

RunTest("PERF-05: Research progress delta roundtrips bit-exact and completion triggers structural signature change", () =>
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    var projA = new ResearchProjectDef { defName = "RimCoopPerf05ProjA", baseCost = 1000f };
    var projB = new ResearchProjectDef { defName = "RimCoopPerf05ProjB", baseCost = 500f };
    var defsList = (List<ResearchProjectDef>?)typeof(DefDatabase<ResearchProjectDef>).GetField("defsList", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
    var defsByName = (Dictionary<string, ResearchProjectDef>?)typeof(DefDatabase<ResearchProjectDef>).GetField("defsByName", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
    defsList?.Add(projA);
    defsList?.Add(projB);
    if (defsByName != null) { defsByName[projA.defName] = projA; defsByName[projB.defName] = projB; }

    try
    {
        var curField = typeof(ResearchManager).GetField("currentProj", Flags)!;
        var progField = typeof(ResearchManager).GetField("progress", Flags)!;

        var hostRm = (ResearchManager)RuntimeHelpers.GetUninitializedObject(typeof(ResearchManager));
        var clientRm = (ResearchManager)RuntimeHelpers.GetUninitializedObject(typeof(ResearchManager));
        var hostProg = new Dictionary<ResearchProjectDef, float> { [projA] = 100f, [projB] = 200f };
        var clientProg = new Dictionary<ResearchProjectDef, float> { [projA] = 100f, [projB] = 200f };
        progField.SetValue(hostRm, hostProg);
        progField.SetValue(clientRm, clientProg);
        curField.SetValue(hostRm, projA);
        curField.SetValue(clientRm, null);

        var prevBits = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [projA.defName] = BitConverter.SingleToInt32Bits(100f),
            [projB.defName] = BitConverter.SingleToInt32Bits(200f),
        };
        ulong structBefore = HostSyncPublisher.ComputeResearchStructuralSignature(hostRm);

        // Tick progress on projA only (not yet finished)
        hostProg[projA] = 245.75f;
        ulong structAfterTick = HostSyncPublisher.ComputeResearchStructuralSignature(hostRm);
        Assert(structBefore == structAfterTick,
            "PERF-05: In-progress float tick must not change structural research signature.");

        Assert(HostSyncPublisher.TryBuildResearchDeltaPayload(hostRm, string.Empty, prevBits, out string delta, out bool hasChange),
            "PERF-05: TryBuildResearchDeltaPayload must succeed.");
        Assert(hasChange, "PERF-05: Changed progress must report hasChange=true.");
        Assert(delta.StartsWith(HostSyncPublisher.ResearchDeltaPrefix, StringComparison.Ordinal),
            "PERF-05: Delta must start with RESDELTA: prefix.");
        Assert(delta.Contains(projA.defName, StringComparison.Ordinal) && !delta.Contains(projB.defName, StringComparison.Ordinal),
            $"PERF-05: Delta must include only changed project A, got: {delta}");

        Assert(ClientSyncApplier.TryApplyResearchDeltaPayload(clientRm, delta),
            "PERF-05: Client must apply RESDELTA payload.");
        Assert(ReferenceEquals(curField.GetValue(clientRm), projA),
            "PERF-05: Client currentProj must match projA.");
        Assert(BitConverter.SingleToInt32Bits(clientProg[projA]) == BitConverter.SingleToInt32Bits(245.75f),
            $"PERF-05: Client projA progress must be bit-exact 245.75f, got {clientProg[projA]}");
        Assert(BitConverter.SingleToInt32Bits(clientProg[projB]) == BitConverter.SingleToInt32Bits(200f),
            "PERF-05: Unchanged projB progress must remain intact.");

        // Completing projA MUST change structural signature so full Scribe reconciles unlocks
        hostProg[projA] = 1000f;
        ulong structAfterComplete = HostSyncPublisher.ComputeResearchStructuralSignature(hostRm);
        Assert(structAfterComplete != structBefore,
            "PERF-05: Project completion must change structural research signature.");
    }
    finally
    {
        defsList?.Remove(projA);
        defsList?.Remove(projB);
        defsByName?.Remove(projA.defName);
        defsByName?.Remove(projB.defName);
    }
});

RunTest("Play40_And_Play41_ProjectileExclusion_And_ChoiceLetterWindowTracking", () =>
{
    var itemThing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
    itemThing.def = new ThingDef { defName = "TestItem_Play41", category = ThingCategory.Item };
    itemThing.thingIDNumber = 1001;
    Assert(HostSyncPublisher.IsSyncableThing(itemThing),
        "PLAY-41: Regular Item Thing with valid thingIDNumber must remain syncable.");

    var bullet = (FakeVisualProjectile)RuntimeHelpers.GetUninitializedObject(typeof(FakeVisualProjectile));
    bullet.def = new ThingDef { defName = "TestBullet_Play41", category = ThingCategory.Projectile };
    bullet.thingIDNumber = 1002;
    Assert(bullet.def.HasThingIDNumber,
        "PLAY-41 precondition: RimWorld BaseProjectile category has HasThingIDNumber == true.");
    Assert(!HostSyncPublisher.IsSyncableThing(bullet),
        "PLAY-41: Projectile instances must be excluded from HostSyncPublisher.IsSyncableThing.");

    var projCatThing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
    projCatThing.def = bullet.def;
    projCatThing.thingIDNumber = 1003;
    Assert(!HostSyncPublisher.IsSyncableThing(projCatThing),
        "PLAY-41: Any Thing with ThingCategory.Projectile must be excluded from IsSyncableThing.");

    Assert(!ClientVisualTicker.IsRenderSafeProjectile(null),
        "PLAY-41: Null projectile must not be render-safe.");
    Assert(!ClientVisualTicker.IsRenderSafeProjectile(bullet),
        "PLAY-41: Projectile with null def.projectile must not be render-safe.");

    var throwingProj = (FakeThrowingDrawPosProjectile)RuntimeHelpers.GetUninitializedObject(typeof(FakeThrowingDrawPosProjectile));
    throwingProj.def = new ThingDef
    {
        defName = "TestThrowingProj_Play41",
        category = ThingCategory.Projectile,
        projectile = (ProjectileProperties)RuntimeHelpers.GetUninitializedObject(typeof(ProjectileProperties))
    };
    Assert(!ClientVisualTicker.IsRenderSafeProjectile(throwingProj),
        "PLAY-41: Projectile whose DrawPos throws NullReferenceException must be rejected by IsRenderSafeProjectile.");

    ColonyStateSync.ClearTrackedChoiceLetterWindows();
    var fakeWin = (Dialog_NodeTree)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NodeTree));
    ColonyStateSync.TrackOpenChoiceLetterWindow(7788, fakeWin);
    ColonyStateSync.TrackOpenChoiceLetterWindow(7788, fakeWin); // idempotent
    Assert(ColonyStateSync.CloseOpenChoiceLetterWindows(7788) == 0,
        "PLAY-40: CloseOpenChoiceLetterWindows must cleanly untrack without throwing when WindowStack is absent.");
    ColonyStateSync.ClearTrackedChoiceLetterWindows();
});

RunTest("Play42_LordsAndPassingShipsCodec_And_PawnTradeInventorySignatures", () =>
{
    foreach (var kind in new[] { MapSubstateKind.Lords, MapSubstateKind.PassingShips })
    {
        var msg = new MapSubstateScribeMessage(42L, 2, kind, "<substate><lords /></substate>");
        byte[] encoded = SyncWireCodec.EncodeMapSubstateScribe(msg);
        Assert(SyncWireCodec.TryDecodeMapSubstateScribe(encoded, out var decoded) && decoded != null,
            $"PLAY-42: MapSubstateScribeMessage round-trip must succeed for {kind}.");
        Assert(decoded!.Kind == kind && decoded.MapId == 2 && decoded.HostEpoch == 42L &&
               decoded.XmlPayload == "<substate><lords /></substate>",
            $"PLAY-42: Decoded MapSubstateScribeMessage fields must match for {kind}.");
    }

    var traderPawn = MakeFakePawn(234325);
    traderPawn.mindState = (Verse.AI.Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_MindState));
    traderPawn.mindState.wantsToTradeWithColony = false;
    traderPawn.trader = new Pawn_TraderTracker(traderPawn)
    {
        traderKind = new TraderKindDef { defName = "Caravan_Outlander_CombatSupplier" }
    };
    traderPawn.inventory = new Pawn_InventoryTracker(traderPawn);

    ulong sigBeforeReady = HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn);
    traderPawn.mindState.wantsToTradeWithColony = true;
    ulong sigAfterReady = HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn);
    Assert(sigBeforeReady != sigAfterReady,
        "PLAY-42: wantsToTradeWithColony false -> true transition must change ComputePawnTradeInventorySignature.");

    var rifle = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
    rifle.def = new ThingDef { defName = "Gun_HellcatRifle", category = ThingCategory.Item, stackLimit = 1 };
    rifle.thingIDNumber = 990001;
    rifle.stackCount = 1;
    rifle.HitPoints = 100;
    traderPawn.inventory.innerContainer.InnerListForReading.Add(rifle);
    ulong sigWithItem = HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn);
    Assert(sigWithItem != sigAfterReady,
        "PLAY-42: Inventory container item addition/removal must change ComputePawnTradeInventorySignature.");

    rifle.stackCount = 2;
    ulong sigWithStackChange = HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn);
    Assert(sigWithStackChange != sigWithItem,
        "PLAY-42: Inventory item stackCount mutation after partial trade must change ComputePawnTradeInventorySignature.");

    traderPawn.carryTracker = new Pawn_CarryTracker(traderPawn);
    var patient = MakeFakePawn(264914);
    traderPawn.carryTracker.innerContainer.InnerListForReading.Add(patient);
    Assert(HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn) != sigWithStackChange,
        "Carrying a downed pawn must invalidate the carrier even if inventory is unchanged.");
    traderPawn.carryTracker.innerContainer.InnerListForReading.Clear();
    Assert(HostSyncPublisher.ComputePawnTradeInventorySignature(traderPawn) == sigWithStackChange,
        "Dropping the pawn must restore the empty carry signature.");

    var lm = (Verse.AI.Group.LordManager)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Group.LordManager));
    lm.lords = new List<Verse.AI.Group.Lord>();
    ulong emptyLordsSig = HostSyncPublisher.ComputeLordsSignature(lm);
    var lord = (Verse.AI.Group.Lord)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Group.Lord));
    lord.loadID = 17;
    lord.ownedPawns = new List<Pawn> { traderPawn };
    lord.ownedBuildings = new List<Building>();
    lord.extraForbiddenThings = new List<Thing>();
    lm.lords.Add(lord);
    ulong oneLordSig = HostSyncPublisher.ComputeLordsSignature(lm);
    Assert(emptyLordsSig != oneLordSig,
        "PLAY-42: Adding a caravan Lord to LordManager must change ComputeLordsSignature.");

    lord.extraForbiddenThings.Add(rifle);
    ulong forbiddenChangedSig = HostSyncPublisher.ComputeLordsSignature(lm);
    Assert(forbiddenChangedSig != oneLordSig,
        "PLAY-42: Adding bought item to Lord.extraForbiddenThings must change ComputeLordsSignature.");
});

RunTest("Play43_RemoteOrderedTradeJob_RoutesDialogTradeToInitiatingClientPeer", () =>
{
    ColonyStateSync.ClearTrackedRemoteTradeJobs();
    var negotiator = MakeFakePawn(223568);
    negotiator.jobs = (Verse.AI.Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Pawn_JobTracker));
    var job = new Verse.AI.Job { loadID = 4455 };
    negotiator.jobs.curJob = job;

    ColonyStateSync.TrackRemoteOrderedTradeJob(negotiator, 4455, peerId: 3);
    Assert(ColonyStateSync.TryConsumeRemoteTradeInitiator(negotiator, out int consumedPeer, skipConnectivityCheckForTest: true) &&
           consumedPeer == 3,
        "PLAY-43: Matching active job loadID must resolve initiating remote client peerId once.");
    Assert(!ColonyStateSync.TryConsumeRemoteTradeInitiator(negotiator, out _, skipConnectivityCheckForTest: true),
        "PLAY-43: Consumed remote trade job entry must not fire twice.");

    // Mismatched job loadID (e.g. Host overrode the job with a Host-ordered trade) must NOT hijack Host's Dialog_Trade.
    ColonyStateSync.TrackRemoteOrderedTradeJob(negotiator, 4455, peerId: 3);
    negotiator.jobs.curJob = new Verse.AI.Job { loadID = 9999 };
    Assert(!ColonyStateSync.TryConsumeRemoteTradeInitiator(negotiator, out _, skipConnectivityCheckForTest: true),
        "PLAY-43: Replaced job loadID must not misattribute Host trade to remote client.");

    var traderPawn = MakeFakePawn(234325);
    Assert(ColonyStateSync.TryEncodeTraderTarget(traderPawn, out var tKind, out int tId, out _) &&
           tKind == TradeTraderKind.Pawn && tId == 234325,
        "PLAY-43: TryEncodeTraderTarget must encode Pawn trader kind and thingIDNumber.");

    var dynTradeWin = new Window_DynamicTradeFake();
    Assert(ColonyStateSync.IsTradeSessionWindow(dynTradeWin),
        "PLAY-43: Dynamic Trade Interface Window_DynamicTrade replacement must be recognized as a trade session window.");
    Assert(!WorldEventSync.IsSyncableHostForcePauseModal(dynTradeWin),
        "PLAY-43: Window_DynamicTrade must NOT be broadcast as a generic forcePause Dialog_NodeTree proxy.");
    ColonyStateSync.ClearTrackedRemoteTradeJobs();

    // PLAY-44: Local player UI picker/config windows (e.g. NicePlantsMenu.Dialog_PlantBrowser holding List<IPlantToGrowSettable>,
    // DubsMintMenus bill browsers holding BillStack/IBillGiver, or RimCoop's own Dialog_Multiplayer) must NOT be broadcast
    // as bogus 1-button Dialog_NodeTree proxies onto peer screens when opened on Host.
    var plantBrowserWin = new FakeDialogPlantBrowserWindow();
    var billBrowserWin = new FakeDialogBillBrowserWindow();
    Assert(WorldEventSync.IsLocalPlayerUiPickerOrConfigWindow(typeof(FakeDialogPlantBrowserWindow)) &&
           !WorldEventSync.IsSyncableHostForcePauseModal(plantBrowserWin),
        "PLAY-44: Modded plant browser holding List<IPlantToGrowSettable> must not broadcast bogus Dialog_NodeTree proxy to Client.");
    Assert(WorldEventSync.IsLocalPlayerUiPickerOrConfigWindow(typeof(FakeDialogBillBrowserWindow)) &&
           !WorldEventSync.IsSyncableHostForcePauseModal(billBrowserWin),
        "PLAY-44: Modded bill browser holding BillStack/IBillGiver must not broadcast bogus Dialog_NodeTree proxy to Client.");

    // PLAY-45: NewQuestLetter / ChoiceLetter quest cross-reference extraction & post-QuestManagerScribe rebinding
    string sampleQuestLetterPayload = "SCRIBE:<letter Class=\"NewQuestLetter\"><ID>8</ID><quest>Quest_42</quest></letter>";
    Assert(WorldEventSync.TryExtractScribedQuestId(sampleQuestLetterPayload, out int extractedQid) && extractedQid == 42,
        "PLAY-45: TryExtractScribedQuestId must extract Quest_N integer ID from scribed letter XML.");
    var fakeNewQuestLetter = (NewQuestLetter)RuntimeHelpers.GetUninitializedObject(typeof(NewQuestLetter));
    fakeNewQuestLetter.ID = 8;
    fakeNewQuestLetter.quest = null;
    var liveQuest42 = (Quest)RuntimeHelpers.GetUninitializedObject(typeof(Quest));
    liveQuest42.id = 42;
    var qidMap = new Dictionary<int, int> { [8] = 42 };
    int rebound = WorldEventSync.RebindLettersToLiveQuests(new List<Letter> { fakeNewQuestLetter }, new List<Quest> { liveQuest42 }, qidMap);
    Assert(rebound == 1 && ReferenceEquals(fakeNewQuestLetter.quest, liveQuest42),
        "PLAY-45: RebindLettersToLiveQuests must restore ChoiceLetter.quest to live Quest instance so Client sees 'View Quest' option.");

    // PLAY-48: Transient Designator_Install (& mod subclasses) resolution for Client MinifiedThing install / Building reinstall
    Assert(NativeUniversalExecutors.IsInstallDesignatorType(typeof(Designator_Install)) &&
           NativeUniversalExecutors.IsInstallDesignatorType(typeof(FakeModInstallDesignator)) &&
           !NativeUniversalExecutors.IsInstallDesignatorType(typeof(Designator_Build)),
        "PLAY-48: IsInstallDesignatorType must recognize Designator_Install and concrete mod subclasses only.");
    var fakeBatteryDef = new ThingDef { defName = "VanometricPowerCell" };
    var installPayloadOk = new DesignatorInvokePayload(
        1, 0, 1,
        typeof(FakeModInstallDesignator).AssemblyQualifiedName!,
        "VanometricPowerCell", "", 2,
        -1, new[] { new GridCell(122, 123) },
        -1, false, -1, new[] { 3793 });
    var installPayloadMismatch = installPayloadOk with { BuildDefName = "Bed" };
    var resolvedInstall = NativeUniversalExecutors.TryCreateInstallDesignator(installPayloadOk, t =>
    {
        var inst = (FakeModInstallDesignator)RuntimeHelpers.GetUninitializedObject(t);
        inst.FakePlacingDef = fakeBatteryDef;
        return inst;
    });
    var rejectedInstall = NativeUniversalExecutors.TryCreateInstallDesignator(installPayloadMismatch, t =>
    {
        var inst = (FakeModInstallDesignator)RuntimeHelpers.GetUninitializedObject(t);
        inst.FakePlacingDef = fakeBatteryDef;
        return inst;
    });
    Assert(resolvedInstall != null && ReferenceEquals(resolvedInstall.PlacingDef, fakeBatteryDef) && rejectedInstall == null,
        "PLAY-48: TryCreateInstallDesignator must resolve install designator when PlacingDef matches BuildDefName and reject mismatches.");

    // PLAY-49 & PLAY-50: MapSubstateKind.Ideos wire roundtrip, ComputeIdeosSignature obligation sensitivity, & nested Precept/RitualObligation cross-ref caching
    var ideosWire = SyncWireCodec.EncodeMapSubstateScribe(new MapSubstateScribeMessage(7, -1, MapSubstateKind.Ideos, "<ideos />"));
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(ideosWire, out var decodedIdeos) &&
           decodedIdeos != null && decodedIdeos.Kind == MapSubstateKind.Ideos && decodedIdeos.MapId == -1,
        "PLAY-50: MapSubstateKind.Ideos must round-trip cleanly over SyncWireCodec.");
    var fakeIdeoMgr = (IdeoManager)RuntimeHelpers.GetUninitializedObject(typeof(IdeoManager));
    var fakeIdeo = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
    fakeIdeo.id = 11;
    fakeIdeo.name = "美狐神道";
    var fakeFuneralRitual = (Precept_Ritual)RuntimeHelpers.GetUninitializedObject(typeof(Precept_Ritual));
    Traverse.Create(fakeFuneralRitual).Field("ID").SetValue(901);
    fakeFuneralRitual.ideo = fakeIdeo;
    fakeFuneralRitual.activeObligations = new List<RitualObligation>();
    Traverse.Create(fakeIdeo).Field("precepts").SetValue(new List<Precept> { fakeFuneralRitual });
    Traverse.Create(fakeIdeoMgr).Field("ideos").SetValue(new List<Ideo> { fakeIdeo });
    ulong sigBeforeFuneral = HostSyncPublisher.ComputeIdeosSignature(fakeIdeoMgr);
    var fakeObligation = (RitualObligation)RuntimeHelpers.GetUninitializedObject(typeof(RitualObligation));
    fakeObligation.ID = 501;
    fakeFuneralRitual.activeObligations.Add(fakeObligation);
    ulong sigAfterFuneral = HostSyncPublisher.ComputeIdeosSignature(fakeIdeoMgr);
    Assert(sigBeforeFuneral != 0UL && sigAfterFuneral != sigBeforeFuneral,
        "PLAY-50: ComputeIdeosSignature must change when a funeral RitualObligation is added to Precept_Ritual.activeObligations.");
    var domainKeys = new List<(string LoadId, int? ThingId)>();
    ThingScribeSerializer.CacheIdeoAndNestedReferenceables(fakeIdeo, domainKeys, overwriteExisting: true);
    Assert(domainKeys.Exists(k => k.LoadId == fakeIdeo.GetUniqueLoadID()) &&
           domainKeys.Exists(k => k.LoadId == fakeFuneralRitual.GetUniqueLoadID()) &&
           domainKeys.Exists(k => k.LoadId == fakeObligation.GetUniqueLoadID()),
        "PLAY-49: CacheIdeoAndNestedReferenceables must index Ideo, Precept_Ritual, and RitualObligation so Client LordJob_Ritual resolves ritual reference without NRE.");
});

RunTest("PLAY-51: ReconcileSpawnedCompPowerConnector prevents duplicate connectChildren when transmitter transNet is pending rebuild", () =>
{
    var txProps = new CompProperties_Power { compClass = typeof(CompPowerTransmitter) };
    Traverse.Create(txProps).Field("transmitsPower").SetValue(true);
    var txParent = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
    txParent.def = new ThingDef { defName = "FakeConduit_Play51", comps = new List<CompProperties> { txProps } };
    var txComp = new CompPowerTransmitter { parent = txParent, props = txProps };

    var consoleProps = new CompProperties_Power { compClass = typeof(CompPowerTrader) };
    var consoleParent = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
    consoleParent.def = new ThingDef { defName = "FakeCommsConsole_Play51", comps = new List<CompProperties> { consoleProps } };
    var consoleComp = new CompPowerTrader { parent = consoleParent, props = consoleProps };

    // Simulate Scribe PostExposeData having attached consoleComp twice onto a transmitter whose transNet is still null:
    txComp.connectChildren = new List<CompPower> { consoleComp, consoleComp };
    consoleComp.connectParent = txComp;
    Assert(txComp.PowerNet == null && consoleComp.PowerNet == null,
        "Precondition: transmitter transNet is pending delayedActions rebuild.");

    ThingScribeSerializer.ReconcileSpawnedCompPowerConnector(consoleComp, spawnedMap: null);
    Assert(consoleComp.connectParent == null && (txComp.connectChildren == null || txComp.connectChildren.Count == 0),
        "PLAY-51: Connector attached to a transmitter without a live PowerNet must detach cleanly so ConnectConnector cannot double-register it.");

    // Also verify deduplication when transmitter already has a live PowerNet and spawned parent:
    var liveNet = (PowerNet)RuntimeHelpers.GetUninitializedObject(typeof(PowerNet));
    txComp.transNet = liveNet;
    Traverse.Create(txParent).Field("mapIndexOrState").SetValue((sbyte)0);
    txComp.connectChildren = new List<CompPower> { consoleComp, consoleComp };
    consoleComp.connectParent = txComp;
    ThingScribeSerializer.ReconcileSpawnedCompPowerConnector(consoleComp, spawnedMap: null);
    Assert(ReferenceEquals(consoleComp.connectParent, txComp) &&
           txComp.connectChildren != null &&
           txComp.connectChildren.Count == 1 &&
           ReferenceEquals(txComp.connectChildren[0], consoleComp),
        "PLAY-51: Connector attached to a live transmitter PowerNet must deduplicate connectChildren to a single entry.");
});

RunTest("PLAY-52: RemoteFloatMenuOpen preserves FloatMenu behavior flags and gates first-frame distant auto-vanish until cursor enters proximity", () =>
{
    var dtoOpts = new[]
    {
        new RemoteMenuOptionDto("殖民者专用", false, string.Empty),
        new RemoteMenuOptionDto("囚犯专用", false, string.Empty),
        new RemoteMenuOptionDto("奴隶专用", false, string.Empty)
    };
    var openFixed = new RemoteFloatMenuOpen(7, 42, 0, new[] { 32780 }, string.Empty, dtoOpts, GivesColonistOrders: true, VanishIfMouseDistant: false);
    byte[] wireFixed = RemotePromptProtocol.EncodeFloatMenuOpen(openFixed);
    Assert(RemotePromptProtocol.TryDecodeFloatMenuOpen(wireFixed, out var decodedFixed) && decodedFixed != null &&
           decodedFixed.GivesColonistOrders && !decodedFixed.VanishIfMouseDistant,
        "PLAY-52: RemoteFloatMenuOpen codec must round-trip GivesColonistOrders=true and VanishIfMouseDistant=false.");

    var openVanish = new RemoteFloatMenuOpen(7, 43, 0, new[] { 32780 }, "BedOwner", dtoOpts, GivesColonistOrders: false, VanishIfMouseDistant: true);
    byte[] wireVanish = RemotePromptProtocol.EncodeFloatMenuOpen(openVanish);
    Assert(RemotePromptProtocol.TryDecodeFloatMenuOpen(wireVanish, out var decodedVanish) && decodedVanish != null &&
           !decodedVanish.GivesColonistOrders && decodedVanish.VanishIfMouseDistant,
        "PLAY-52: RemoteFloatMenuOpen codec must round-trip VanishIfMouseDistant=true.");

    var clientMenu = (RemotePromptBridge.ClientRemoteFloatMenu)RuntimeHelpers.GetUninitializedObject(typeof(RemotePromptBridge.ClientRemoteFloatMenu));
    Traverse.Create(clientMenu).Field("_hostVanishIfMouseDistant").SetValue(true);
    Traverse.Create(clientMenu).Field("_cursorEnteredProximity").SetValue(false);
    Traverse.Create(clientMenu).Field("vanishIfMouseDistant").SetValue(false);
    clientMenu.windowRect = new Rect(3f, 632f, 117f, 88f);

    // Distant initial cursor (e.g., hotkey press or Root.Update packet arrival): must NOT arm vanishIfMouseDistant yet.
    Assert(!clientMenu.UpdateProximityVanishGate(new Vector2(600f, 300f)) && !clientMenu.CursorEnteredProximity,
        "PLAY-52: Distant initial cursor must not prematurely arm vanishIfMouseDistant on frame 1.");

    // Once cursor enters menu proximity, vanishIfMouseDistant arms so subsequent move-away closes normally.
    Assert(clientMenu.UpdateProximityVanishGate(new Vector2(50f, 650f)) && clientMenu.CursorEnteredProximity,
        "PLAY-52: Cursor entering menu proximity must arm vanishIfMouseDistant.");
});

RunTest("PLAY-53: Core CompAssignableToPawn dirty signature and in-place Building_Bed refresh reconcile reciprocal Pawn_Ownership before PostLoadInit", () =>
{
    var assignProps = new CompProperties_AssignableToPawn
    {
        compClass = typeof(CompAssignableToPawn_Bed),
        maxAssignedPawnsCount = 2
    };
    var bedDef = new ThingDef
    {
        defName = "FakeDoubleBed_Play53",
        thingClass = typeof(Building_Bed),
        category = ThingCategory.Building,
        building = new BuildingProperties { bed_humanlike = true },
        comps = new List<CompProperties> { assignProps }
    };
    var pawnDef = new ThingDef
    {
        defName = "FakeMihoColonist_Play53",
        thingClass = typeof(Pawn),
        category = ThingCategory.Pawn,
        race = new RaceProperties { intelligence = Intelligence.Humanlike }
    };

    Building_Bed MakeBed(int id)
    {
        var b = (Building_Bed)RuntimeHelpers.GetUninitializedObject(typeof(Building_Bed));
        b.def = bedDef;
        b.thingIDNumber = id;
        Traverse.Create(b).Field("mapIndexOrState").SetValue((sbyte)0);
        var comp = new CompAssignableToPawn_Bed { parent = b, props = assignProps };
        Traverse.Create(comp).Field("assignedPawns").SetValue(new List<Pawn>());
        Traverse.Create(comp).Field("uninstalledAssignedPawns").SetValue(new List<Pawn>());
        Traverse.Create(b).Field("comps").SetValue(new List<ThingComp> { comp });
        return b;
    }

    Pawn MakePawn(int id)
    {
        var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        p.def = pawnDef;
        p.thingIDNumber = id;
        p.ownership = new Pawn_Ownership(p);
        return p;
    }

    var fakeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
    fakeMap.uniqueID = 0;

    var prevGame = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { fakeMap });
        Current.Game = game;

        var coreBed = MakeBed(43117);
        var pHuifu = MakePawn(785);
        var pGuangxi = MakePawn(789);

        Assert(!HostSyncPublisher.HasNonCoreModTypeOrComp(coreBed) && HostSyncPublisher.IsDirtyScanCandidate(coreBed),
            "PLAY-53: Pure Core Building_Bed with CompAssignableToPawn_Bed must be included in HostSyncPublisher dirty scan.");

        ulong sigEmpty = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(coreBed);
        coreBed.CompAssignableToPawn.ForceAddPawn(pGuangxi);
        ulong sigOne = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(coreBed);
        coreBed.CompAssignableToPawn.ForceAddPawn(pHuifu);
        ulong sigTwo = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(coreBed);
        Traverse.Create(coreBed).Field("medicalInt").SetValue(true);
        ulong sigMed = HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature(coreBed);
        Assert(sigEmpty != sigOne && sigOne != sigTwo && sigTwo != sigMed,
            "PLAY-53: ComputeCoreContainerAndHibernatableSignature must change across assigned pawn list and medical flag mutations.");

        // Verify Client in-place refresh reconciles Pawn_Ownership before CompAssignableToPawn_Bed.PostLoadInit prunes owners:
        var clientOldSingleBed = MakeBed(35630);
        var clientDoubleBed = MakeBed(43117);
        var cHuifu = MakePawn(785);
        var cGuangxi = MakePawn(789);
        clientOldSingleBed.CompAssignableToPawn.ForceAddPawn(cHuifu);
        Traverse.Create(cHuifu.ownership).Field("intOwnedBed").SetValue(clientOldSingleBed);
        Assert(ReferenceEquals(cHuifu.ownership.OwnedBed, clientOldSingleBed) && cGuangxi.ownership.OwnedBed == null,
            "Precondition: Client Huifu still points to old single bed while Guangxi has null OwnedBed.");

        var lister = new ListerThings(ListerThingsUse.Global);
        lister.AllThings.AddRange(new Thing[] { cHuifu, cGuangxi, clientOldSingleBed, clientDoubleBed });
        fakeMap.listerThings = lister;

        string twoOwnersXml =
            "<RimCoopThing><thing Class=\"RimWorld.Building_Bed\">" +
            $"<def>FakeDoubleBed_Play53</def><id>{clientDoubleBed.ThingID}</id>" +
            $"<assignedPawns><li>{cHuifu.GetUniqueLoadID()}</li><li>{cGuangxi.GetUniqueLoadID()}</li></assignedPawns>" +
            "</thing></RimCoopThing>";
        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(twoOwnersXml);
        ThingScribeSerializer.ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(
            clientDoubleBed,
            doc.DocumentElement!["thing"],
            fakeMap,
            clientDoubleBed.CompAssignableToPawn.AssignedPawnsForReading);

        Assert(ReferenceEquals(cHuifu.ownership.OwnedBed, clientDoubleBed) &&
               ReferenceEquals(cGuangxi.ownership.OwnedBed, clientDoubleBed) &&
               !clientOldSingleBed.CompAssignableToPawn.AssignedPawnsForReading.Contains(cHuifu),
            "PLAY-53: ReconcileAssignableBuildingPawnOwnershipBeforeFinalize must detach old bed and link both lovers' OwnedBed before PostLoadInit.");

        // Simulate subsequent unassign of Huifu leaving only Guangxi:
        clientDoubleBed.CompAssignableToPawn.ForceAddPawn(cHuifu);
        clientDoubleBed.CompAssignableToPawn.ForceAddPawn(cGuangxi);
        string oneOwnerXml =
            "<RimCoopThing><thing Class=\"RimWorld.Building_Bed\">" +
            $"<def>FakeDoubleBed_Play53</def><id>{clientDoubleBed.ThingID}</id>" +
            $"<assignedPawns><li>{cGuangxi.GetUniqueLoadID()}</li></assignedPawns>" +
            "</thing></RimCoopThing>";
        var doc2 = new System.Xml.XmlDocument();
        doc2.LoadXml(oneOwnerXml);
        ThingScribeSerializer.ReconcileAssignableBuildingPawnOwnershipBeforeFinalize(
            clientDoubleBed,
            doc2.DocumentElement!["thing"],
            fakeMap,
            clientDoubleBed.CompAssignableToPawn.AssignedPawnsForReading.ToArray());

        Assert(cHuifu.ownership.OwnedBed == null && ReferenceEquals(cGuangxi.ownership.OwnedBed, clientDoubleBed),
            "PLAY-53: Unassigned pawn must have Client Pawn_Ownership.OwnedBed cleared while remaining owner stays linked.");
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("PLAY-54: DetachCompPowerConnectorBeforeKeepRefresh and ReconcileSpawnedCompPowerConnector purge stale old-PowerNet and queued-DeregisterTransmitter memberships during same-tick conduit replacement", () =>
{
    var txProps = new CompProperties_Power { compClass = typeof(CompPowerTransmitter) };
    Traverse.Create(txProps).Field("transmitsPower").SetValue(true);

    CompPowerTransmitter MakeTransmitter(string defName, bool spawned)
    {
        var p = new Building { def = new ThingDef { defName = defName, comps = new List<CompProperties> { txProps } } };
        p.InitializeComps();
        var comp = p.GetComp<CompPowerTransmitter>();
        Traverse.Create(p).Field("mapIndexOrState").SetValue(spawned ? (sbyte)0 : (sbyte)-1);
        return comp;
    }

    var traderProps = new CompProperties_Power { compClass = typeof(CompPowerTrader) };
    Traverse.Create(traderProps).Field("transmitsPower").SetValue(false);
    var consoleThing = new Building { def = new ThingDef { defName = "FakeCommsConsole_Play54", comps = new List<CompProperties> { traderProps } } };
    consoleThing.InitializeComps();
    var consoleComp = consoleThing.GetComp<CompPowerTrader>();
    Traverse.Create(consoleThing).Field("mapIndexOrState").SetValue((sbyte)0);

    var fakeMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
    fakeMap.uniqueID = 0;
    var pnm = new PowerNetManager(fakeMap);
    fakeMap.powerNetManager = pnm;

    var prevGame = Current.Game;
    var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
    Traverse.Create(fakeGame).Field("maps").SetValue(new List<Map> { fakeMap });
    Current.Game = fakeGame;
    try
    {
        var txOld = MakeTransmitter("FakePowerConduit_Old", spawned: false);
        var txOther = MakeTransmitter("FakePowerConduit_Other", spawned: true);

        var oldNet = (PowerNet)RuntimeHelpers.GetUninitializedObject(typeof(PowerNet));
        oldNet.powerNetManager = pnm;
        oldNet.connectors = new List<CompPower> { consoleComp };
        oldNet.transmitters = new List<CompPower> { txOld, txOther };
        oldNet.powerComps = new List<CompPowerTrader> { consoleComp };
        oldNet.batteryComps = new List<CompPowerBattery>();
        txOld.transNet = oldNet;
        txOther.transNet = oldNet;
        pnm.AllNetsListForReading.Add(oldNet);

        // Simulate T_old.DeSpawn() -> LostConnectParent() before UpdatePowerNetsAndConnections_First() runs:
        // connectParent is null, but consoleComp still lingers in oldNet.connectors AND txOld.connectChildren
        // inside delayedActions (DeregisterTransmitter = 1), plus RegisterConnector = 2 queued for consoleComp.
        txOld.connectChildren = new List<CompPower> { consoleComp };
        consoleComp.connectParent = null;

        var delayedList = (System.Collections.IList)typeof(PowerNetManager)
            .GetField("delayedActions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pnm)!;
        var daType = typeof(PowerNetManager).GetNestedType("DelayedAction", BindingFlags.NonPublic)!;
        var enumType = typeof(PowerNetManager).GetNestedType("DelayedActionType", BindingFlags.NonPublic)!;

        object MakeDelayedAction(int enumVal, CompPower cp)
        {
            object boxed = Activator.CreateInstance(daType)!;
            daType.GetField("type", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(boxed, Enum.ToObject(enumType, enumVal));
            daType.GetField("compPower", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(boxed, cp);
            return boxed;
        }

        delayedList.Add(MakeDelayedAction(1, txOld));       // DeregisterTransmitter(txOld)
        delayedList.Add(MakeDelayedAction(2, consoleComp)); // RegisterConnector(consoleComp)

        ThingScribeSerializer.DetachCompPowerConnectorBeforeKeepRefresh(consoleComp, fakeMap);

        Assert(!oldNet.connectors.Contains(consoleComp) &&
               !oldNet.powerComps.Contains(consoleComp) &&
               (txOld.connectChildren == null || !txOld.connectChildren.Contains(consoleComp)) &&
               delayedList.Count == 1,
            "PLAY-54: DetachCompPowerConnectorBeforeKeepRefresh must purge connector from oldNet.connectors, despawned txOld.connectChildren, and queued connector delayedActions even when connectParent was already cleared.");

        // Simulate PostLoadInit reconnecting consoleComp to live sibling transmitter txOther:
        consoleComp.ConnectToTransmitter(txOther, reconnectingAfterLoading: true);
        ThingScribeSerializer.ReconcileSpawnedCompPowerConnector(consoleComp, fakeMap);

        Assert(ReferenceEquals(consoleComp.connectParent, txOther) &&
               txOther.connectChildren != null &&
               txOther.connectChildren.Count == 1 &&
               oldNet.connectors.Count == 1 &&
               ReferenceEquals(oldNet.connectors[0], consoleComp) &&
               (txOld.connectChildren == null || txOld.connectChildren.Count == 0),
            "PLAY-54: Reconnected connector must appear once in txOther.connectChildren and oldNet.connectors with zero residual membership in txOld.");

        // Verify that if a connector resolves onto a transmitter queued for DeregisterTransmitter, Reconcile detaches cleanly:
        txOld.connectChildren = new List<CompPower> { consoleComp };
        consoleComp.connectParent = txOld;
        ThingScribeSerializer.ReconcileSpawnedCompPowerConnector(consoleComp, fakeMap);

        Assert(consoleComp.connectParent == null && (txOld.connectChildren == null || txOld.connectChildren.Count == 0),
            "PLAY-54: Connector pointing at a transmitter queued for DeregisterTransmitter must detach cleanly for next-frame reconnect.");
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("PLAY-55: CanRelayPawnWorkPriority blocks outbound uninitialized Pawn_WorkSettings and initializes or safely gates remote SetPriority replay before ThingSpawn arrives", () =>
{
    var wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Play55_SyntheticHauling");
    if (wt == null)
    {
        wt = new WorkTypeDef { defName = "Play55_SyntheticHauling", naturalPriority = 100 };
        DefDatabase<WorkTypeDef>.Add(wt);
        Traverse.Create(typeof(DefDatabase<WorkTypeDef>)).Method("SetIndices").GetValue();
    }

    var prevGame = Current.Game;
    try
    {
        var fakeGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        Traverse.Create(fakeGame).Field("questManagerInt").SetValue(new QuestManager());
        fakeGame.playSettings = new PlaySettings { useWorkPriorities = true };
        Current.Game = fakeGame;

        var uninitPawn = MakeFakePawn(50610);
        uninitPawn.def = new ThingDef
        {
            defName = "Play55_Humanlike",
            thingClass = typeof(Pawn),
            race = new RaceProperties { intelligence = Intelligence.Humanlike }
        };
        uninitPawn.workSettings = new Pawn_WorkSettings(uninitPawn);

        Assert(!uninitPawn.workSettings.EverWork,
            "PLAY-55: Fresh quest/refugee Pawn_WorkSettings must start with EverWork == false");

        // 1. Outbound (IsApplyingRemote == false): must never relay or broadcast uninitialized Pawn_WorkSettings
        Assert(!ColonyStateSync.CanRelayPawnWorkPriority(uninitPawn.workSettings, new object?[] { wt, 3 }),
            "PLAY-55: Outbound CanRelayPawnWorkPriority must block uninitialized Pawn_WorkSettings");
        Assert(!uninitPawn.workSettings.EverWork,
            "PLAY-55: Outbound check must not mutate uninitialized Pawn_WorkSettings");

        // 2. Inbound remote replay (IsApplyingRemote == true): lazily initializes EverWork (or blocks cleanly if uninitializable) so SetPriority never hits ConfirmInitializedDebug Log.Error
        bool remoteGuardResult = false;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            remoteGuardResult = ColonyStateSync.CanRelayPawnWorkPriority(uninitPawn.workSettings, new object?[] { wt, 3 });
        });

        Assert(remoteGuardResult == uninitPawn.workSettings.EverWork,
            "PLAY-55: Remote CanRelayPawnWorkPriority may only return true once Pawn_WorkSettings.EverWork is initialized");
        if (remoteGuardResult)
        {
            uninitPawn.workSettings.SetPriority(wt, 3);
            Assert(uninitPawn.workSettings.GetPriority(wt) == 3,
                "PLAY-55: Lazily initialized Pawn_WorkSettings must accept SetPriority(3) cleanly without Log.Error");
        }
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("PLAY-56: Two-step Gizmo -> FloatMenu -> custom Mod Window chains SourceGizmo origin into LocalGizmoReplay and selects exact FloatMenuOption", () =>
{
    var srcGizmo = new GizmoInvokePayload(
        HostEpoch: 42,
        MapId: 0,
        Sequence: 9,
        SelectedThingIds: new[] { 785 },
        GizmoTypeName: "Verse.Command_Action",
        GizmoLabel: "血月点数",
        GizmoOrder: 0,
        HasTarget: false,
        TargetCellX: 0,
        TargetCellZ: 0,
        TargetThingId: -1,
        IsRightClick: false,
        RightClickOptionIndex: -1,
        RightClickOptionLabel: string.Empty);

    var dtos = new[]
    {
        new RemoteMenuOptionDto("贡献血月点数", false, string.Empty),
        new RemoteMenuOptionDto("打开血月商店", false, string.Empty)
    };

    RemotePromptBridge.TrackPendingMenuGizmoOrigin(9001L, srcGizmo, dtos);
    var chained = RemotePromptBridge.TryConsumeChainedMenuGizmoOrigin(9001L, selectedOptionIndex: 1);
    Assert(chained is { IsRightClick: false, RightClickOptionIndex: 1, RightClickOptionLabel: "打开血月商店" },
        "PLAY-56: Chained Gizmo origin must preserve IsRightClick=false and bind selected FloatMenu option index + label");
    Assert(RemotePromptBridge.TryConsumeChainedMenuGizmoOrigin(9001L, selectedOptionIndex: 1) == null,
        "PLAY-56: Pending menu Gizmo origin must be single-use");

    var prevHook = RemotePromptBridge.TestUnicastMessageOverride;
    try
    {
        RemotePromptBridge.TestUnicastMessageOverride = static (_, _, _, _) => { };
        var scope = RemotePromptBridge.EnterHostCapture(
            peerId: 2,
            hostEpoch: 42,
            mapId: 0,
            targetThingIds: new[] { 785 },
            sourceGizmo: chained);
        try
        {
            bool intercepted = RemotePromptBridge.TryInterceptWindowAdd(new FakeDialogBillBrowserWindow());
            Assert(intercepted,
                "PLAY-56: Host WindowStack.Add inside chained FloatMenu -> custom Mod Window must be intercepted without leaking onto Host");
        }
        finally
        {
            RemotePromptBridge.FinishCaptureScope(scope);
        }
        Assert(RemotePromptBridge.LastCaptureIntercepted,
            "PLAY-56: Chained SourceGizmo must mark capture scope intercepted and emit LocalGizmoReplay");
    }
    finally
    {
        RemotePromptBridge.TestUnicastMessageOverride = prevHook;
    }

    static FloatMenuOption MakeHeadlessFloatMenuOption(string label, Action act)
    {
        var opt = (FloatMenuOption)RuntimeHelpers.GetUninitializedObject(typeof(FloatMenuOption));
        Traverse.Create(opt).Field("labelInt").SetValue(label);
        opt.action = act;
        return opt;
    }

    int openedShopCount = 0;
    var rawOpts = new List<FloatMenuOption?>
    {
        MakeHeadlessFloatMenuOption("贡献血月点数", () => { }),
        MakeHeadlessFloatMenuOption("打开血月商店", () => { openedShopCount++; })
    };
    var matchedOpt = RemotePromptBridge.SelectChainedFloatMenuOption(
        rawOpts,
        chained!.Value.RightClickOptionIndex,
        chained.Value.RightClickOptionLabel,
        chained.Value.OptionKey,
        chained.Value.LanguageKey);
    Assert(matchedOpt != null && matchedOpt.Label == "打开血月商店",
        "PLAY-56: SelectChainedFloatMenuOption must resolve '打开血月商店'");
    matchedOpt!.action();
    Assert(openedShopCount == 1,
        "PLAY-56: Selected chained FloatMenuOption action must execute once");
});

RunTest("PLAY-57: Cell-only or despawned AttackMelee targets are rejected cleanly across OrderedJob and Melee Verb Targeter", () =>
{
    var prevGame = Current.Game;
    try
    {
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(game, new List<Map> { map });
        Current.Game = game;

        var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var attacker = MakeFakePawn(33455);
        var enemy = MakeFakePawn(52839);
        mapIdxField.SetValue(attacker, (sbyte)0);
        mapIdxField.SetValue(enemy, (sbyte)0);

        var attackMeleeDef = new JobDef { defName = "AttackMelee" };
        var gotoDef = new JobDef { defName = "Goto" };

        static Verse.AI.Job MakeHeadlessJob(JobDef def, LocalTargetInfo targetA)
        {
            var j = (Verse.AI.Job)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Job));
            j.def = def;
            j.targetA = targetA;
            return j;
        }

        var cellOnlyMelee = MakeHeadlessJob(attackMeleeDef, new LocalTargetInfo(new IntVec3(114, 0, 100)));
        Assert(!ColonyStateSync.IsValidOrderedJobForPawn(attacker, cellOnlyMelee),
            "PLAY-57: Cell-only AttackMelee job must be rejected to prevent FollowAndMeleeAttack NullReferenceException");

        var selfMelee = MakeHeadlessJob(attackMeleeDef, new LocalTargetInfo(attacker));
        Assert(!ColonyStateSync.IsValidOrderedJobForPawn(attacker, selfMelee),
            "PLAY-57: Self-targeted AttackMelee job must be rejected");

        var validMelee = MakeHeadlessJob(attackMeleeDef, new LocalTargetInfo(enemy));
        Assert(ColonyStateSync.IsValidOrderedJobForPawn(attacker, validMelee),
            "PLAY-57: Spawned enemy Pawn target must be accepted for AttackMelee");

        mapIdxField.SetValue(enemy, (sbyte)-1);
        Assert(!ColonyStateSync.IsValidOrderedJobForPawn(attacker, validMelee),
            "PLAY-57: Unspawned/dead enemy target that disappeared in transit must be rejected for AttackMelee");

        var cellGoto = MakeHeadlessJob(gotoDef, new LocalTargetInfo(new IntVec3(114, 0, 102)));
        Assert(ColonyStateSync.IsValidOrderedJobForPawn(attacker, cellGoto),
            "PLAY-57: Non-melee cell jobs such as Goto must remain valid");

        var meleeVerb = (Verb_MeleeAttackDamage)RuntimeHelpers.GetUninitializedObject(typeof(Verb_MeleeAttackDamage));
        meleeVerb.caster = attacker;
        var resolvedEmptyCell = NativeUniversalExecutors.ResolveTargetingSourceTarget(
            meleeVerb, map, new LocalTargetInfo(new IntVec3(114, 0, 100)));
        Assert(!resolvedEmptyCell.IsValid,
            "PLAY-57: Melee Verb targeting an empty cell with no valid Thing must resolve to LocalTargetInfo.Invalid");

        mapIdxField.SetValue(enemy, (sbyte)0);
        var resolvedEnemy = NativeUniversalExecutors.ResolveTargetingSourceTarget(
            meleeVerb, map, new LocalTargetInfo(enemy));
        Assert(resolvedEnemy.HasThing && ReferenceEquals(resolvedEnemy.Thing, enemy),
            "PLAY-57: Melee Verb targeting a live spawned enemy Pawn must preserve the Thing target");

        var rangedVerb = (Verb_Shoot)RuntimeHelpers.GetUninitializedObject(typeof(Verb_Shoot));
        rangedVerb.caster = attacker;
        var resolvedRangedCell = NativeUniversalExecutors.ResolveTargetingSourceTarget(
            rangedVerb, map, new LocalTargetInfo(new IntVec3(114, 0, 100)));
        Assert(resolvedRangedCell.IsValid && !resolvedRangedCell.HasThing && resolvedRangedCell.Cell == new IntVec3(114, 0, 100),
            "PLAY-57: Non-melee Verb targeting a ground cell must pass through unchanged");
    }
    finally
    {
        Current.Game = prevGame;
    }
});

RunTest("PLAY-58: Multi-page Dialog_NodeTree GotoNode transition re-arms ConsumedHostDialogIds for follow-up Client option invoke", () =>
{
    int page1Runs = 0;
    int page2Runs = 0;
    var page2 = new DiaNode((TaggedString)"Page 2");
    var opt2 = (DiaOption)RuntimeHelpers.GetUninitializedObject(typeof(DiaOption));
    opt2.resolveTree = true;
    opt2.action = () => { page2Runs++; };
    page2.options.Add(opt2);

    var page1 = new DiaNode((TaggedString)"Page 1");
    var opt1 = (DiaOption)RuntimeHelpers.GetUninitializedObject(typeof(DiaOption));
    opt1.link = page2;
    opt1.action = () => { page1Runs++; };
    page1.options.Add(opt1);

    var dlg = (Dialog_NodeTree)RuntimeHelpers.GetUninitializedObject(typeof(Dialog_NodeTree));
    var curNodeField = typeof(Dialog_NodeTree).GetField("curNode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    curNodeField.SetValue(dlg, page1);
    opt1.dialog = dlg;
    opt2.dialog = dlg;

    var consumedField = typeof(WorldEventSync).GetField("ConsumedHostDialogIds", BindingFlags.Static | BindingFlags.NonPublic)!;
    var consumed = (HashSet<int>)consumedField.GetValue(null)!;

    const int testDialogId = 58099;
    try
    {
        consumed.Add(testDialogId);
        bool closedOnPage1 = WorldEventSync.TryHandleHostDialogNodeTreeAction(dlg, testDialogId, optionIdx: 0);
        Assert(!closedOnPage1 && page1Runs == 1 && ReferenceEquals(curNodeField.GetValue(dlg), page2),
            "PLAY-58: First option invoke on multi-page Dialog_NodeTree must run page 1 action, advance curNode to page 2, and report dialog still open");
        Assert(!consumed.Contains(testDialogId),
            "PLAY-58: GotoNode transition must clear ConsumedHostDialogIds so page 2 remains interactive");

        consumed.Add(testDialogId);
        bool closedOnPage2 = WorldEventSync.TryHandleHostDialogNodeTreeAction(dlg, testDialogId, optionIdx: 0);
        Assert(closedOnPage2 && page2Runs == 1,
            "PLAY-58: Second option invoke on page 2 with same dialogId must execute page 2 action and close terminal node");
    }
    finally
    {
        consumed.Remove(testDialogId);
    }
});

// ==================== PLAY-59: Caravan Reform Loot Transfer, Temporary Map Cleanup & Packing Spot ====================
RunTest("Play59_CaravanReformTransfersItemsChecksMapRemovalAndSkipsAlreadyCarriedInventory", () =>
{
    Assert(!ColonyDialogAndCaravanSync.ShouldTransferCaravanItemsImmediately(0),
        "PLAY-59: Normal home-map caravan formation (mode=0) uses LordJob_FormAndSendCaravan packing jobs rather than immediate teleport");
    Assert(ColonyDialogAndCaravanSync.ShouldTransferCaravanItemsImmediately(1),
        "PLAY-59: Reform caravan (mode=1) MUST transfer selected encounter-map loot into pawn inventories before exiting map");
    Assert(ColonyDialogAndCaravanSync.ShouldTransferCaravanItemsImmediately(2),
        "PLAY-59: Instant caravan send (mode=2) MUST transfer selected items into pawn inventories");

    Assert(!ColonyDialogAndCaravanSync.ShouldCheckRemoveMapAfterCaravanExit(0) &&
           ColonyDialogAndCaravanSync.ShouldCheckRemoveMapAfterCaravanExit(1) &&
           !ColonyDialogAndCaravanSync.ShouldCheckRemoveMapAfterCaravanExit(2),
        "PLAY-59: Only Reform caravan (mode=1) should trigger map.Parent.CheckRemoveMapNow() on temporary encounter maps");

    string packed = ColonyDialogAndCaravanSync.PackVehicleFormationMeta(new IntVec3(120, 0, 114), new IntVec3(199, 0, 80), string.Empty);
    Assert(ColonyDialogAndCaravanSync.TryUnpackVehicleFormationMeta(packed, out IntVec3 mp, out IntVec3 ex, out var seats) &&
           mp == new IntVec3(120, 0, 114) && ex == new IntVec3(199, 0, 80) && seats.Count == 0,
        "PLAY-59: Client-resolved caravan packing spot and directional exit spot must round-trip cleanly without vehicle seats");
});

CompatibilityChecks.Run(RunTest);
RunTest("Compat_HostServiceExchange_BoundedSessionAndTimeout", () =>
{
    var cancelled = new List<string>();
    var exchange = new HostServiceExchange<string>(2, 100, cancelled.Add, maxReplies: 2);
    int a = exchange.Begin("a", 10, 1);
    int b = exchange.Begin("b", 10, 2);
    Assert(a > 0 && b != a && exchange.Begin("overflow", 10, 3) == 0, "Request limit failed");
    Assert(exchange.Take(a, 9, 5) == null && exchange.Take(a, 10, 5) == "a" &&
        exchange.Take(a, 10, 6) == null, "Wrong session or duplicate result");
    exchange.Expire(10, 102);
    Assert(cancelled.SequenceEqual(["b"]) && exchange.Take(b, 10, 103) == null, "Idle timeout failed");
    int late = exchange.Begin("late", 10, 110);
    Assert(exchange.Take(late, 10, 210) == null && cancelled.Last() == "late", "Accepted late result");
    exchange.Begin("stale", 10, 211);
    exchange.Begin("current", 11, 212);
    Assert(cancelled.Last() == "stale", "Old session leaked");
    Assert(exchange.Enqueue(1, 10, [1]) && exchange.Enqueue(2, 11, [2]) &&
        !exchange.Enqueue(3, 11, [3]), "Reply queue exceeded capacity");
    var sent = new List<int>();
    exchange.Drain(11, (peer, epoch, data) => sent.Add(peer));
    Assert(sent.SequenceEqual([2]), "Incorrect host epoch delivered");
    exchange.Enqueue(3, 11, [3]);
    exchange.Reset();
    exchange.Drain(11, (peer, epoch, data) => sent.Add(peer));
    Assert(sent.Count == 1 && cancelled.SequenceEqual(["b", "late", "stale", "current"]), "Reset leaked requests");
});

WorkReservationChecks.Run(RunTest);
ComponentReferenceChecks.Run(RunTest);
RunTest("Mirror_RepairInjectedCostFormatterByType", MirrorReferenceChecks.CostLocals);
RunTest("Mirror_DesignatorCircuitBreaksConsecutiveFailures", MirrorReferenceChecks.Circuit);
RunTest("Mirror_WorldReferencesBeforeLordGraph", MirrorReferenceChecks.References);
RunTest("Mirror_Round1FixesAndReflectionAudit", MirrorReferenceChecks.Round1Fixes);
RunTest("Mirror_Round2Fixes", MirrorReferenceChecks.Round2Fixes);
RunTest("Mirror_Round3Fixes", MirrorReferenceChecks.Round3Fixes);
RunTest("Mirror_Round4Fixes", MirrorReferenceChecks.Round4Fixes);
RunTest("Mirror_T6_01_SinglePassCrossRefSanitization", MirrorReferenceChecks.T6_01_SinglePassCrossRefSanitization);
RunTest("Mirror_FactionGenerationRequiresAuthorityDuringAndAfterLoad", FactionIsolationChecks.Run);
RunTest("Mirror_FilthSurvivesLaterChunkSpawn", () =>
{
    var filth = new Filth { def = new ThingDef { category = ThingCategory.Filth } };
    var other = new Filth { def = filth.def };
    var rock = new Thing { def = new ThingDef { category = ThingCategory.Item, passability = Traversability.PassThroughOnly } };
    var item = new Thing { def = new ThingDef { category = ThingCategory.Item } };
    Assert(GenSpawn.SpawningWipes(rock.def, filth.def) && !GenSpawn.SpawningWipes(filth.def, rock.def),
        "Native wipe direction has changed");
    var loaded = new List<Thing> { item, filth, other, rock };
    TolerantMirrorScribePatches.LoadSurfaceDetailsLast(loaded);
    TolerantMirrorScribePatches.LoadSurfaceDetailsLast(loaded);
    Assert(loaded.Count == 4 && ReferenceEquals(loaded[0], item) && ReferenceEquals(loaded[1], rock) &&
        ReferenceEquals(loaded[2], filth) && ReferenceEquals(loaded[3], other), "Mirror spawn order is unstable");
});
RunTest("Mirror_FilthInsideRotatedBuildingSurvivesSecondSpawnPass", () =>
{
    var def = new ThingDef { category = ThingCategory.Filth };
    var ruin = new Building
    {
        def = new ThingDef { category = ThingCategory.Building, size = new IntVec2(1, 3), passability = Traversability.PassThroughOnly },
        Position = new IntVec3(8, 0, 9), Rotation = Rot4.East
    };
    var floor = new Building
    {
        def = new ThingDef { category = ThingCategory.Building, passability = Traversability.Standable },
        Position = new IntVec3(8, 0, 10)
    };
    var normal = new Filth { def = def, Position = floor.Position };
    var edge = new Filth { def = def, Position = new IntVec3(9, 0, 9) };
    var center = new Filth { def = def, Position = ruin.Position };
    Assert(GenSpawn.SpawningWipes(ruin.def, def) && !GenSpawn.SpawningWipes(def, ruin.def), "Unexpected native wipe direction");
    var loaded = new List<Thing> { normal, ruin, edge, floor, center };
    var deferred = TolerantMirrorScribePatches.LoadSurfaceDetailsLast(loaded);
    Assert(loaded.SequenceEqual(new Thing[] { ruin, floor, normal }) &&
           deferred != null && deferred.SequenceEqual(new[] { edge, center }), "Incorrect building footprint or duplicate");
    Assert(TolerantMirrorScribePatches.LoadSurfaceDetailsLast(loaded) == null, "Repeated partition removed more details");
    loaded = new List<Thing> { ruin, edge };
    Assert(TolerantMirrorScribePatches.LoadSurfaceDetailsLast(loaded)?.Single() == edge && loaded.Count == 1,
        "Native second pass still wipes a detail already last in the list");
});
DownedPoseChecks.Run(RunTest);
MapVisualChecks.Run(RunTest);
MapDrawChecks.Run(RunTest);
SchedulingChecks.Run(RunTest);
ReviewChecks.Run(RunTest);
InteractionSixChecks.Run(RunTest);
CompatM1ToM5Checks.Run(RunTest);
BehaviorContracts.Run(RunTest);
AgentServerChecks.Run(RunTest);
GenericRelayAndPlayLogChecks.Run(RunTest);
CompatBridgeAuditChecks.Run(RunTest);
SyncSplitLifecycleChecks.Run(RunTest);
ExceptionAuditChecks.Run(RunTest);
Task2ConsistencyAndReplayChecks.Run(RunTest);
Task2DiagnosticsAndSyncChecks.Run(RunTest);
Edge17To22Checks.Run(RunTest);
Edge01To16Checks.Run(RunTest);
Task4CompatibilityChecks.Run(RunTest);
Task3ExperienceChecks.Run(RunTest);
ComponentEffectChecks.Run(RunTest);
MultiProviderChecks.Run(RunTest);
WindowSettlementChecks.Run(RunTest);
RimCoop.UniversalTests.DynamicDefinitionProviderChecks.Run(RunTest);
SustainedSoundChecks.Run(RunTest);
HostMutationPlanChecks.Run(RunTest);
ContainerTransferChecks.Run(RunTest);
RimCoop.Tests.ModInputBindingChecks.Run(RunTest);
RuntimeScopeChecks.Run(RunTest);
AsyncServiceOwnershipChecks.Run(RunTest);
T7_07Checks.Run(RunTest);
Task7MultiClientFaultChecks.Run(RunTest);
RimCoop.UniversalTests.R605TargetedFixesChecks.Run(RunTest);
RimCoop.UniversalTests.SteamRoomServiceChecks.Run(RunTest);
RimCoop.UniversalTests.LocalizationParityChecks.Run(RunTest);
RimCoop.UniversalTests.R634PlaytestBugFixesChecks.Run(RunTest);
RimCoop.UniversalTests.R635WorldSiteEntryChecks.Run(RunTest);
RimCoop.UniversalTests.R636SubMapSyncOptimizationChecks.Run(RunTest);
RimCoop.UniversalTests.R637UniversalDirectControlChecks.Run(RunTest);
Console.WriteLine($"UniversalChecks summary: {passed} passed, {failed} failed.");
Environment.Exit(failed > 0 ? 1 : 0);

// ==================== Synthetic Test Doubles ====================

static Pawn MakeFakePawn(int id)
{
    var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    p.thingIDNumber = id;
    return p;
}

public enum SyntheticMode
{
    Alpha = 0,
    Omega = 7
}

public sealed class FakeConfigData : IExposable
{
    public int Level;
    public string Label = string.Empty;

    public void ExposeData()
    {
        Scribe_Values.Look(ref Level, "level", 0);
        Scribe_Values.Look(ref Label, "label", string.Empty);
    }
}

public sealed class FakeConfigWindow : Window
{
    public FakeConfigData? Data;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class OtherDummyWindow : Window
{
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class SyntheticInstanceObj
{
    public int Id;
    public string Value = string.Empty;

    public void SetValue(string next) => Value = next;
}

public static class SyntheticRelayTarget
{
    public static readonly List<(int n, string s)> BroadcastCalls = new();
    public static int HostOnlyCalls;

    [RimCoopSync(RelayMode.HostAndBroadcast)]
    public static void StaticBroadcastOp(int n, string s)
    {
        BroadcastCalls.Add((n, s));
    }

    [RimCoopSync(RelayMode.HostOnly)]
    public static void StaticHostOnlyOp(bool flag)
    {
        if (flag) HostOnlyCalls++;
    }
}

public class FakeFilterBase
{
    private readonly ThingFilter _privateBaseFilter;
    public FakeFilterBase(ThingFilter tf) => _privateBaseFilter = tf;
}

public sealed class FakeFilterDerived : FakeFilterBase
{
    public ThingFilter? OwnFilter;
    public StorageSettings? OwnedStorage;
    public FakeFilterDerived(ThingFilter baseFilter) : base(baseFilter) { }
}

public sealed class FakeModBuildingITab : ITab
{
    protected override void FillTab() { }
}

public sealed class FakeModCheckboxColumnWorker : PawnColumnWorker_Checkbox
{
    protected override bool GetValue(Pawn pawn) => false;
    protected override void SetValue(Pawn pawn, bool value, PawnTable table) { }
}

public sealed class StatelessModGameComponent : GameComponent
{
    public StatelessModGameComponent(Game game) { }
}

public sealed class StatefulModGameComponent : GameComponent
{
    public int Stage;
    public StatefulModGameComponent(Game game) { }
    public override void ExposeData()
    {
        Scribe_Values.Look(ref Stage, "stage", 0);
    }
}

public sealed class StatelessModMapComponent : MapComponent
{
    public StatelessModMapComponent(Map map) : base(map) { }
}

public sealed class StatefulModMapComponent : MapComponent
{
    public float Energy;
    public StatefulModMapComponent(Map map) : base(map) { }
    public override void ExposeData()
    {
        Scribe_Values.Look(ref Energy, "energy", 0f);
    }
}

public sealed class ITab_Pawn_FakeModPsycasts : ITab
{
    protected override void FillTab() { }
}

public sealed class FakeZeroPawnWindow : Window
{
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeSinglePawnWindow : Window
{
    private Pawn? _bound;
    public void SetPawn(Pawn p) => _bound = p;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeTwoPawnWindow : Window
{
    public Pawn? First;
    public Pawn? Second;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeCustomCargoWindow : Window
{
    private List<TransferableOneWay>? _items;
    public void SetTransferables(List<TransferableOneWay> items) => _items = items;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeModBlockingTarget
{
    public static int FirstRan;
    public static int BlockerRan;
    public static int OriginalRan;

    public void Invoke() => OriginalRan++;

    public static bool ThirdPartyNormalBlockerPrefix()
    {
        BlockerRan++;
        return false;
    }

    public static bool RimCoopFirstPrefix()
    {
        FirstRan++;
        return false;
    }
}

public sealed class FakeModThingComp : ThingComp { }

public sealed class FakeCompBoundWindow : Window
{
    public ThingComp? Comp;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeTwoThingWindow : Window
{
    public ThingWithComps? A;
    public ThingWithComps? B;
    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeModWorldObject : RimWorld.Planet.WorldObject { }

public sealed class FakeWorldObjectWindow : Window
{
    public RimWorld.Planet.WorldObject? Target;
    public override void DoWindowContents(Rect inRect) { }
}

namespace Multiplayer.API
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class SyncMethodAttribute : Attribute
    {
        public int context;
        public SyncMethodAttribute(int context = 0) => this.context = context;
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SyncFieldAttribute : Attribute { }
}

public sealed class FakeModGuestVisitorTab : ITab_Pawn_Visitor
{
    protected override void FillTab() { }
}

public sealed class FakeModFuelStorageTab : ITab_Storage
{
    protected override void FillTab() { }
}

public sealed class FakeModRefineryBillsTab : ITab_Bills
{
    protected override void FillTab() { }
}

public sealed class FakeModCustomContentsTab : ITab_ContentsBase
{
    public override IList<Thing> container => Array.Empty<Thing>();
    protected override void FillTab() { }
}

public sealed class FakeModPlainContentsTab : ITab_ContentsBase
{
    public override IList<Thing> container => Array.Empty<Thing>();
}

public sealed class FakeVehicleCargoWindow : Window
{
    public Pawn? Vehicle;
    public List<TransferableOneWay> Transferables = new();
    public override void DoWindowContents(Rect inRect) { }
    private void Accept() { }
}

public sealed class FakeCompProvisionsWindow : Window
{
    public ThingComp? Comp;
    public List<TransferableOneWay> Transferables = new();
    public override void DoWindowContents(Rect inRect) { }
    private bool TryDispatchLoadJobs() => true;
}

public sealed class FakeAmbiguousTwoOwnerCargoWindow : Window
{
    public Pawn? A;
    public Pawn? B;
    public List<TransferableOneWay> Transferables = new();
    public override void DoWindowContents(Rect inRect) { }
    private void Accept() { }
}

public sealed class FakeWorldOutpostCargoWindow : Window
{
    public Caravan? Caravan;
    public WorldObject? Outpost;
    public List<TransferableOneWay> Transferables = new();
    public override void DoWindowContents(Rect inRect) { }
    private void Accept() { }
}

public sealed class FakeMpAnnotatedBuilding : Building
{
    [Multiplayer.API.SyncField]
    public float ControlRodTarget;

    [Multiplayer.API.SyncMethod]
    public void StartupReactor() { }

    [Multiplayer.API.SyncMethod]
    public static void SetRodSlot(FakeMpAnnotatedBuilding reactor, int slot, float level) { }

    [Multiplayer.API.SyncMethod]
    public static Pawn? RollRandomPartner(Pawn p) => p;

    [Multiplayer.API.SyncMethod]
    public static void MutateByRef(Pawn p, ref int count) { count++; }
}

public enum FakeHotkeySlot
{
    None = 0,
    Q = 1,
    E = 2
}

public static class FakeHotkeySlotDispatcher
{
    public static void TryCastForSelectedPawn(FakeHotkeySlot slot, int tick) { }
}

public struct FakeNestedStruct
{
    public float Threshold;
    public int Count;
}

public sealed class FakeStructChainHolder
{
    public FakeNestedStruct Settings;
}

public sealed class FakeRebaseExposable : IExposable
{
    public int TickCounter;
    public bool UserToggle;

    public void ExposeData()
    {
        Scribe_Values.Look(ref TickCounter, "tickCounter", 0);
        Scribe_Values.Look(ref UserToggle, "userToggle", false);
    }
}

public abstract class FakeModCargoWindowBase : Window
{
    public Pawn? Carrier;
    public List<TransferableOneWay> Transferables = new();
    public override void DoWindowContents(Rect inRect) { }
    protected void Accept() { }
    protected void PackInstantly() { }
}

public sealed class FakeDerivedCargoWindow : FakeModCargoWindowBase { }

public sealed class FakeBlueprintModDesignator : Designator
{
    public FakeBlueprintModDesignator(string blueprintName) { }
    public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
}

public sealed class FakeParameterizedTerraformDesignator : Designator
{
    public FakeParameterizedTerraformDesignator(TerrainDef target) { }
    public override AcceptanceReport CanDesignateCell(IntVec3 c) => true;
}

public sealed class FakeSelectionGatedSlider : Gizmo_Slider
{
    public float TargetValue;
    public string TitleText = string.Empty;
    public bool AutoRefuel;
    private bool _dragging;

    protected override float Target
    {
        get => TargetValue;
        set => TargetValue = value;
    }

    protected override float ValuePercent => TargetValue;
    protected override string Title => TitleText;
    protected override bool DraggingBar
    {
        get => _dragging;
        set => _dragging = value;
    }

    protected override string GetTooltip() => string.Empty;
    public void ToggleAutoRefuel() => AutoRefuel = !AutoRefuel;
}

public sealed class FakeSelectionGatedSliderThing : Building
{
    public FakeSelectionGatedSlider? Slider;

    public override IEnumerable<Gizmo> GetGizmos()
    {
        if (Slider != null &&
            Find.Selector.SelectedObjects.Count == 1 &&
            ReferenceEquals(Find.Selector.SelectedObjects[0], this))
        {
            yield return Slider;
        }
    }
}

public sealed class FakeTestRitualRole : RitualRole
{
    public bool IsAnimalRole;
    public override bool Animal => IsAnimalRole;

    public override bool AppliesToPawn(Pawn p, out string reason, TargetInfo selectedTarget, LordJob_Ritual? ritual = null, RitualRoleAssignments? assignments = null, Precept_Ritual? precept = null, bool skipReason = false)
    {
        reason = null!;
        if (p?.RaceProps == null) return false;
        return IsAnimalRole ? p.RaceProps.Animal : p.RaceProps.Humanlike;
    }

    public override bool AppliesToRole(Precept_Role? role, out string reason, Precept_Ritual? ritual = null, Pawn? pawn = null, bool skipReason = false)
    {
        reason = null!;
        return true;
    }
}

public sealed class FakeTestRitualBehaviorWorker : RitualBehaviorWorker
{
    public override bool PawnCanFillRole(Pawn pawn, RitualRole role, out string reason, TargetInfo ritualTarget)
    {
        reason = null!;
        return true;
    }
}

public sealed class FakeKeepStatefulComp : ThingComp
{
    public int Charge;
    public string Mode = "Idle";
    public string RuntimeTransientHandle = string.Empty;
    public int DeSpawnCount;
    public int SpawnSetupCount;

    public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish) => DeSpawnCount++;
    public override void PostSpawnSetup(bool respawningAfterLoad) => SpawnSetupCount++;

    public override void PostExposeData()
    {
        Scribe_Values.Look(ref Charge, "charge", 0);
        Scribe_Values.Look(ref Mode, "mode", "Idle");
    }
}

public sealed class FakeKeepCompBuilding : Building
{
    private FakeKeepStatefulComp? _cached;
    public FakeKeepStatefulComp? CachedComp => _cached ??= GetComp<FakeKeepStatefulComp>();
}

public sealed class FakeDeliveryFlyerThing : Thing
{
    public string CargoManifest = string.Empty;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref CargoManifest, "cargoManifest", string.Empty);
    }
}

public abstract class FakeAbstractPolymorphicBase : IExposable
{
    public int Code;
    public virtual void ExposeData() => Scribe_Values.Look(ref Code, "code", 0);
}

public sealed class FakeConcretePolymorphicChild : FakeAbstractPolymorphicBase
{
    public string Tag = string.Empty;
    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref Tag, "tag", string.Empty);
    }
}

public sealed class FakeModBatchHediff : Hediff
{
    public int PowerLevel;
    public override void PostAdd(DamageInfo? dinfo) { }
    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref PowerLevel, "powerLevel", 0);
    }
}

public sealed class FakeVisualProjectile : Projectile
{
    public int ImpactCount;
    protected override void Impact(Thing hitThing, bool blockedByShield = false) => ImpactCount++;
}

public sealed class FakeCustomExposeProjectile : Projectile
{
    public string? CustomVisualTag;
    public override void ExposeData() => base.ExposeData();
}

public sealed class FakeFieldlessExposeOnlyProjectile : Bullet
{
    public static int LastImpactedCount;
    public override void ExposeData() => base.ExposeData();
}

public sealed class DummyExposableParent : IExposable
{
    public void ExposeData() { }
}

public sealed class FakePassiveBloodmoonHudWindow : Window
{
    public FakePassiveBloodmoonHudWindow()
    {
        layer = WindowLayer.GameUI;
        forcePause = false;
        absorbInputAroundWindow = false;
        closeOnAccept = false;
        closeOnCancel = false;
        doCloseX = false;
        doCloseButton = false;
    }

    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeForcePauseModModalWindow : Window
{
    public FakeForcePauseModModalWindow()
    {
        layer = WindowLayer.Dialog;
        forcePause = true;
        absorbInputAroundWindow = true;
        optionalTitle = "Fox Contact Modal";
    }

    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeGuardedRelayTarget
{
    public static readonly FakeGuardedRelayTarget Shared = new();
    public int AppliedLevel;
    public void ApplyLevel(int level) => AppliedLevel = level;
}

public sealed class FakeGiantRigOptionalBoolFlushComp : ThingComp
{
    public int FlushCalls;
    public bool? LastIgnoreViewportCull;

    public override List<PawnRenderNode>? CompRenderNodes() => null;
    public override void CompTick() { }

    public void FlushPendingDynamicMeshesOnMainThread(bool ignoreViewportCull = false)
    {
        FlushCalls++;
        LastIgnoreViewportCull = ignoreViewportCull;
    }
}

public sealed class FakeGiantRigZeroArgFlushComp : ThingComp
{
    public int FlushCalls;

    public override List<PawnRenderNode>? CompRenderNodes() => null;
    public override void CompTick() { }

    public void FlushPendingDynamicMeshesOnMainThread()
    {
        FlushCalls++;
    }
}

public sealed class FakeDiagonalDoorPreFinalizeBuilding : Building
{
    public List<string>? CallLog;

    public void PreFinalizeInit() => CallLog?.Add("Building.PreFinalizeInit");

    public override void PostMapInit()
    {
        CallLog?.Add("Building.PostMapInit");
        base.PostMapInit();
    }
}

public sealed class FakePreFinalizeComp : ThingComp
{
    public List<string>? CallLog;

    public void PreFinalizeInit() => CallLog?.Add("Comp.PreFinalizeInit");

    public override void PostMapInit()
    {
        CallLog?.Add("Comp.PostMapInit");
    }
}

public sealed class FakeTestDialogGiveName : Dialog_GiveName
{
    public string CommittedFirst = string.Empty;
    public string CommittedSecond = string.Empty;

    protected override bool IsValidName(string s) => !string.IsNullOrWhiteSpace(s);
    protected override bool IsValidSecondName(string s) => !string.IsNullOrWhiteSpace(s);
    protected override void Named(string s) => CommittedFirst = s;
    protected override void NamedSecond(string s) => CommittedSecond = s;
}

public sealed class FakePawnIntDictComponent : IExposable
{
    public Dictionary<Pawn, int> EnvoyJoinTimes = new();
    private List<Pawn>? _keysWorking;
    private List<int>? _valsWorking;

    public void ExposeData()
    {
        Scribe_Collections.Look(ref EnvoyJoinTimes, "envoyJoinTimes", LookMode.Reference, LookMode.Value, ref _keysWorking, ref _valsWorking);
        EnvoyJoinTimes ??= new Dictionary<Pawn, int>();
    }
}

public sealed class FakeMoteRefAndDictComponent : IExposable
{
    public Thing? TargetThing;
    public Thing? NegThing;
    public Dictionary<Pawn, int> EnvoyJoinTimes = new();
    private List<Pawn>? _keysWorking;
    private List<int>? _valsWorking;

    public void ExposeData()
    {
        Scribe_References.Look(ref TargetThing, "targetThing");
        Scribe_References.Look(ref NegThing, "negThing");
        Scribe_Collections.Look(ref EnvoyJoinTimes, "envoyJoinTimes", LookMode.Reference, LookMode.Value, ref _keysWorking, ref _valsWorking);
        EnvoyJoinTimes ??= new Dictionary<Pawn, int>();
    }
}

public sealed class FakeVerbListComponent : IExposable
{
    public List<Verb> Verbs = new();

    public void ExposeData()
    {
        Scribe_Collections.Look(ref Verbs, "verbs", LookMode.Deep);
        Verbs ??= new List<Verb>();
    }
}

public sealed class FakePerf08Pawn : Pawn
{
    public float PosX;
    public override Vector3 DrawPos => new Vector3(PosX, 0f, 10f);
}

public sealed class FakePerfCountingThing : Thing
{
    public int Value;
    public int SaveCalls;

    public override void ExposeData()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
            SaveCalls++;
        Scribe_Values.Look(ref Value, "value", 0);
    }
}

public sealed class FakeThrowingDrawPosProjectile : Projectile
{
    public override Vector3 DrawPos => throw new NullReferenceException("Simulated unconfigured mod projectile NRE");
}

public sealed class Window_DynamicTradeFake : Window
{
    public Window_DynamicTradeFake()
    {
        forcePause = true;
    }

    public override void DoWindowContents(Rect inRect) { }
}

public sealed class FakeDialogPlantBrowserWindow : Window
{
    private readonly List<IPlantToGrowSettable> _plantZones = new();

    public FakeDialogPlantBrowserWindow()
    {
        forcePause = true;
    }

    public override void DoWindowContents(Rect inRect) => _ = _plantZones.Count;
}

public sealed class FakeDialogBillBrowserWindow : Window
{
    private readonly BillStack? _billStack;

    public FakeDialogBillBrowserWindow(BillStack? stack = null)
    {
        _billStack = stack;
        forcePause = true;
    }

    public override void DoWindowContents(Rect inRect) => _ = _billStack;
}

public sealed class FakeModInstallDesignator : Designator_Install
{
    public BuildableDef? FakePlacingDef;

    public override BuildableDef? PlacingDef => FakePlacingDef;
}



