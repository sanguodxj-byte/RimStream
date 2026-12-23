extern alias Runtime;
using ClientSyncApplier = Runtime::RimCoop.Sync.ClientSyncApplier;
using LiveFlags = Runtime::RimCoop.Sync.PawnPoseFlags;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimCoop.Sync;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

int passed = 0;
void Assert(bool cond, string name)
{
    if (!cond) throw new Exception("FAIL: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

const long epoch = 9001;

// 1. TickSync codec
{
    var msg = new TickSyncMessage(epoch, 123456, 2, 0);
    byte[] raw = SyncWireCodec.EncodeTickSync(msg);
    Assert(raw.Length == 17, "01 TickSync wire size is 17 bytes");
    Assert(SyncWireCodec.TryDecodeTickSync(raw, out var dec) && dec == msg, "02 TickSync round-trip exact");
    byte[] badSpeed = raw.ToArray();
    badSpeed[12] = 9;
    Assert(!SyncWireCodec.TryDecodeTickSync(badSpeed, out _), "03 TickSync rejects invalid TimeSpeed");
}

// 2. PawnPoseBatch codec (continuous DrawPos + HeadingDeg + pather progress for vanilla/Vehicle/GCF)
{
    var poses = new PawnPoseEntry[]
    {
        new(101, 10, 20, 11, 20, 1, 10.45f, 20.12f, 90.5f, 0.45f, PawnPoseFlags.Moving | PawnPoseFlags.Drafted),
        new(202, 55, 60, 55, 60, 2, 55.5f, 60.5f, 180.0f, 0f, PawnPoseFlags.Downed)
    };
    var msg = new PawnPoseBatchMessage(epoch, 0, 5000, poses);
    byte[] raw = SyncWireCodec.EncodePawnPoseBatch(msg);
    Assert(raw.Length == 18 + 2 * 30, "04 PawnPoseBatch compact 30 B/pawn (includes continuous DrawPos + HeadingDeg)");
    Assert(SyncWireCodec.TryDecodePawnPoseBatch(raw, out var dec) && dec != null &&
           dec.Poses.Count == 2 && dec.Poses[0].ThingId == 101 && dec.Poses[0].Flags == (PawnPoseFlags.Moving | PawnPoseFlags.Drafted) &&
           Math.Abs(dec.Poses[0].DrawX - 10.45f) < 0.0001f && Math.Abs(dec.Poses[0].HeadingDeg - 90.5f) < 0.0001f &&
           Math.Abs(dec.Poses[0].MoveProgress - 0.45f) < 0.0001f,
        "05 PawnPoseBatch round-trip exact");
    Assert(!SyncWireCodec.TryDecodePawnPoseBatch(raw[..^1], out _), "06 PawnPoseBatch rejects truncated payload");
}

// 3. ThingScribe & ThingDespawn codecs
{
    var msg = new ThingScribeMessage(epoch, 0, 777, 12, 34, 2, "<RimCoopThing><thing Class=\"Building\" /></RimCoopThing>");
    byte[] raw = SyncWireCodec.EncodeThingScribe(msg);
    Assert(SyncWireCodec.TryDecodeThingScribe(raw, out var dec) && dec == msg, "07 ThingScribe round-trip exact");

    var desp = new ThingDespawnMessage(epoch, 0, 777, (byte)DestroyMode.Vanish);
    byte[] rawDesp = SyncWireCodec.EncodeThingDespawn(desp);
    Assert(SyncWireCodec.TryDecodeThingDespawn(rawDesp, out var decDesp) && decDesp == desp, "08 ThingDespawn round-trip exact");
}

// 4. GridDeltaBatch codec
{
    var batch = new GridDeltaBatchMessage(epoch, 0, [
        new GridDeltaEntry(5, 6, GridDeltaKind.Terrain, "FlagstoneGranite", 0f, false),
        new GridDeltaEntry(5, 6, GridDeltaKind.Roof, "RoofConstructed", 0f, false),
        new GridDeltaEntry(7, 8, GridDeltaKind.Fog, "", 0f, false),
        new GridDeltaEntry(9, 10, GridDeltaKind.Snow, "", 0.75f, false),
        new GridDeltaEntry(11, 12, GridDeltaKind.Foundation, "Substructure", 0f, true),
        new GridDeltaEntry(11, 12, GridDeltaKind.Foundation, "", 0f, false)
    ]);
    byte[] raw = SyncWireCodec.EncodeGridDeltaBatch(batch);
    Assert(SyncWireCodec.TryDecodeGridDeltaBatch(raw, out var dec) && dec != null &&
           dec.Changes.Count == 6 && dec.Changes[0].DefName == "FlagstoneGranite" &&
           Math.Abs(dec.Changes[3].FloatValue - 0.75f) < 0.0001f &&
           dec.Changes[4].Kind == GridDeltaKind.Foundation && dec.Changes[4].DefName == "Substructure" && dec.Changes[4].BoolValue &&
           dec.Changes[5].Kind == GridDeltaKind.Foundation && dec.Changes[5].DefName == string.Empty && !dec.Changes[5].BoolValue,
        "09 GridDeltaBatch round-trip exact for Terrain/Roof/Fog/Snow/Foundation");
}

// 5. DesignationDeltaBatch, VisualEventBatch, InspectRefreshRequest codecs
{
    var desBatch = new DesignationDeltaBatchMessage(epoch, 0, [
        new DesignationDeltaEntry(true, "Mine", 15, 25, -1),
        new DesignationDeltaEntry(false, "Haul", 16, 26, 404)
    ]);
    byte[] rawDes = SyncWireCodec.EncodeDesignationDeltaBatch(desBatch);
    Assert(SyncWireCodec.TryDecodeDesignationDeltaBatch(rawDes, out var decDes) && decDes != null &&
           decDes.Changes.Count == 2 && decDes.Changes[1].TargetThingId == 404,
        "10 DesignationDeltaBatch round-trip exact");

    var visBatch = new VisualEventBatchMessage(epoch, 0, [
        new VisualEventEntry(VisualEventKind.Fleck, "Smoke", 12.5f, 34.25f, 1.5f, 0),
        new VisualEventEntry(VisualEventKind.Message, "Raid arrived", 0f, 0f, 1f, 1)
    ]);
    byte[] rawVis = SyncWireCodec.EncodeVisualEventBatch(visBatch);
    Assert(SyncWireCodec.TryDecodeVisualEventBatch(rawVis, out var decVis) && decVis != null &&
           decVis.Events.Count == 2 && decVis.Events[1].DefOrText == "Raid arrived",
        "11 VisualEventBatch round-trip exact");

    var req = new InspectRefreshRequestMessage(epoch, 0, 888);
    byte[] rawReq = SyncWireCodec.EncodeInspectRefreshRequest(req);
    Assert(SyncWireCodec.TryDecodeInspectRefreshRequest(rawReq, out var decReq) && decReq == req,
        "12 InspectRefreshRequest round-trip exact");
}

// 6. Real RimWorld 1.7 ThingScribeSerializer with live CrossRef Faction resolution & in-place refresh
{
    typeof(Prefs).GetField("data", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, new PrefsData());
    var customThingDef = new ThingDef
    {
        defName = "ModCustomTurret_Test",
        thingClass = typeof(Building),
        category = ThingCategory.Building,
        useHitPoints = true,
        statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 250f }]
    };
    DefDatabase<ThingDef>.Add(customThingDef);

    var playerFaction = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
    playerFaction.loadID = 42;

    var factionMgr = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
    typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(factionMgr, new List<Faction> { playerFaction });

    var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
    world.factionManager = factionMgr;

    var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
    typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(game, world);
    typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(game, new List<Map>());
    typeof(Current).GetField("gameInt", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, game);

    var original = new Building
    {
        def = customThingDef,
        thingIDNumber = 54321,
        HitPoints = 180
    };
    typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(original, playerFaction);

    Assert(ThingScribeSerializer.TrySerializeThing(original, out string xml) && xml.Contains("ModCustomTurret_Test"),
        "13 ThingScribeSerializer serializes arbitrary unknown Mod ThingDef to XML in memory");

    Assert(ThingScribeSerializer.TryDeserializeThing(xml, null, out var loaded) && loaded != null,
        "14 ThingScribeSerializer deserializes XML with live CrossRef resolution");
    Assert(loaded!.def == customThingDef && loaded.thingIDNumber == 54321 && loaded.HitPoints == 180,
        "15 Deserialized Thing preserves Def, thingIDNumber, and HitPoints");
    Assert(ReferenceEquals(loaded.Faction, playerFaction),
        "16 Deserialized Thing resolves Faction CrossRef to exact live Mirror Game Faction instance");

    // Mutate original HitPoints -> simulate spawned mapIndexOrState=0 -> TryRefreshThingInPlace preserves it
    var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    mapIdxField.SetValue(loaded, (sbyte)0);
    original.HitPoints = 95;
    Assert(ThingScribeSerializer.TrySerializeThing(original, out string updatedXml),
        "17 Re-serialize mutated Thing for ThingRefreshScribe");
    Assert(ThingScribeSerializer.TryRefreshThingInPlace(loaded, updatedXml, null) &&
           loaded.HitPoints == 95 && ReferenceEquals(loaded.Faction, playerFaction) &&
           Equals(mapIdxField.GetValue(loaded), (sbyte)0),
        "18 TryRefreshThingInPlace updates HitPoints in-place while preserving Faction CrossRef and mapIndexOrState");

    var fakePawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    Assert(!ThingScribeSerializer.TryRefreshThingInPlace(fakePawn, updatedXml, null),
        "19 TryRefreshThingInPlace rejects spawned Pawn cleanly without mutation");

    // 7. WoodLog-like stackable Item (ThingWithComps, stackLimit=75) round-trip + Mote filter check
    var woodDef = new ThingDef
    {
        defName = "WoodLog_Test",
        thingClass = typeof(ThingWithComps),
        category = ThingCategory.Item,
        stackLimit = 75,
        useHitPoints = true,
        tradeability = Tradeability.All,
        statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 150f }]
    };
    DefDatabase<ThingDef>.Add(woodDef);

    var wood = new ThingWithComps
    {
        def = woodDef,
        thingIDNumber = 98765,
        HitPoints = 150,
        stackCount = 17
    };
    typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wood, new IntVec3(111, 0, 114));

    Assert(ThingScribeSerializer.TrySerializeThing(wood, out string woodXml) && woodXml.Contains("WoodLog_Test"),
        "20 ThingScribeSerializer serializes stackable WoodLog-like ThingWithComps");
    var woodMsg = new ThingScribeMessage(epoch, 0, wood.thingIDNumber, 111, 114, 0, woodXml);
    byte[] woodWire = SyncWireCodec.EncodeThingScribe(woodMsg);
    Assert(SyncWireCodec.TryDecodeThingScribe(woodWire, out var decWoodMsg) && decWoodMsg != null &&
           decWoodMsg.PosX == 111 && decWoodMsg.PosZ == 114 && decWoodMsg.ThingId == 98765,
        "21 ThingScribeMessage preserves exact WoodLog PosX=111, PosZ=114, ThingId");
    Assert(ThingScribeSerializer.TryDeserializeThing(decWoodMsg!.XmlPayload, null, out var loadedWood) && loadedWood != null &&
           loadedWood.def == woodDef && loadedWood.thingIDNumber == 98765 && loadedWood.stackCount == 17 &&
           loadedWood.Position == new IntVec3(111, 0, 114),
        "22 Deserialized WoodLog preserves def, thingIDNumber, stackCount=17, and Position (111,0,114)");

    var moteDef = new ThingDef { defName = "Mote_Test", thingClass = typeof(MoteThrown), category = ThingCategory.Mote };
    var mote = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(MoteThrown));
    mote.def = moteDef;
    mote.thingIDNumber = -1;
    Assert(!mote.def.HasThingIDNumber && mote.thingIDNumber < 0 && wood.def.HasThingIDNumber && wood.thingIDNumber >= 0,
        "23 RimWorld 1.7 Mote lacks ThingIDNumber (-1) while WoodLog has valid ThingIDNumber");

    typeof(Current).GetField("gameInt", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
}

// 8. MirrorPawnInterpolator monotonic anti-rollback checks
{
    var interp = new MirrorPawnInterpolator();
    const int pawnId = 4201;

    // Simulate 30 Hz host updates walking monotonically +X over 0.33s while client samples at 120 FPS (every 8.33ms)
    double pushT = 10.0;
    float prevX = float.MinValue;
    int rollbacks = 0;
    for (int step = 0; step <= 10; step++)
    {
        float hostX = 100.5f + step * 0.2f;
        int hostTick = 1000 + step * 2;
        if (!interp.PushSample(pawnId, hostTick, pushT + step * 0.033, hostX, 50.5f, out bool snapped) || snapped != (step == 0))
            throw new Exception("24a PushSample forward monotonic update failed");

        for (int f = 0; f < 4; f++)
        {
            double sampleT = pushT + step * 0.033 + f * 0.00833;
            if (!interp.TrySamplePosition(pawnId, sampleT, out float sx, out _))
                throw new Exception("24b TrySamplePosition failed");
            if (sx < prevX - 1e-5f) rollbacks++;
            prevX = sx;
        }
    }
    Assert(rollbacks == 0, $"24 Monotonic 30Hz->120FPS motion has zero rollback (rollbacks={rollbacks})");

    // Stale out-of-order hostTick rejected without moving backwards (wall clock >= 10.36 > 10.35499)
    Assert(!interp.PushSample(pawnId, 1005, pushT + 0.36, 99.0f, 50.5f, out _),
        "25 Stale out-of-order HostTick rejected cleanly");
    Assert(interp.TrySamplePosition(pawnId, pushT + 0.36, out float afterStaleX, out _) && afterStaleX >= prevX - 1e-5f,
        "25b Stale packet does not cause position rollback");

    // Jitter stall (150ms pause) clamps cleanly at latest sample without overshoot or backward snap on resume
    Assert(interp.TrySamplePosition(pawnId, pushT + 0.50, out float clampedX, out _) && Math.Abs(clampedX - 102.5f) < 1e-4f,
        "26 Jitter stall clamps to latest authoritative sample without speculative overshoot");
    Assert(interp.PushSample(pawnId, 1028, pushT + 0.51, 102.7f, 50.5f, out _), "26b Resume after jitter");
    Assert(interp.TrySamplePosition(pawnId, pushT + 0.52, out float resumeX, out _) && resumeX >= clampedX - 1e-5f,
        "26c Post-jitter resume stays monotonic without snapping backward");

    // Teleport (> 3 cells) snaps immediately without sliding through old buffer
    Assert(interp.PushSample(pawnId, 1030, pushT + 0.55, 110.5f, 60.5f, out bool tpSnap) && tpSnap,
        "27 Teleport (>3 cells) triggers immediate snap");
    Assert(interp.TrySamplePosition(pawnId, pushT + 0.56, out float tpX, out float tpZ) &&
           Math.Abs(tpX - 110.5f) < 1e-4f && Math.Abs(tpZ - 60.5f) < 1e-4f,
        "28 Teleport snap lands on exact new coordinates immediately");
}

// 9. Item 6 MapSubstateScribeMessage & Item 9 PawnInspectSyncMessage wire codecs + generic IExposable Scribe
{
    var zoneMsg = new MapSubstateScribeMessage(epoch, 0, MapSubstateKind.Zones, "<zoneManager><allZones /></zoneManager>");
    byte[] zoneRaw = SyncWireCodec.EncodeMapSubstateScribe(zoneMsg);
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(zoneRaw, out var zoneDec) && zoneDec != null &&
           zoneDec.HostEpoch == epoch && zoneDec.MapId == 0 && zoneDec.Kind == MapSubstateKind.Zones &&
           zoneDec.XmlPayload == "<zoneManager><allZones /></zoneManager>",
        "29 MapSubstateScribeMessage Zones round-trip");

    var areaMsg = new MapSubstateScribeMessage(epoch, 2, MapSubstateKind.Areas, "<areaManager><areas /></areaManager>");
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(SyncWireCodec.EncodeMapSubstateScribe(areaMsg), out var areaDec) &&
           areaDec != null && areaDec.MapId == 2 && areaDec.Kind == MapSubstateKind.Areas,
        "30 MapSubstateScribeMessage Areas round-trip");

    Assert(!SyncWireCodec.TryDecodeMapSubstateScribe(new byte[8], out _),
        "31 MapSubstateScribeMessage rejects truncated payload");

    var inspectMsg = new PawnInspectSyncMessage(
        epoch,
        0,
        777,
        "Constructing Wall",
        new List<PawnNeedEntry>
        {
            new("Mood", 0.82f),
            new("Food", 0.65f),
            new("Rest", 0.41f)
        },
        "<hediffSet><hediffs /></hediffSet>",
        "<equipment><primary /></equipment>",
        "<apparel><wornApparel /></apparel>");
    byte[] inspectRaw = SyncWireCodec.EncodePawnInspectSync(inspectMsg);
    Assert(SyncWireCodec.TryDecodePawnInspectSync(inspectRaw, out var inspectDec) && inspectDec != null &&
           inspectDec.HostEpoch == epoch && inspectDec.PawnId == 777 &&
           inspectDec.JobReport == "Constructing Wall" &&
           inspectDec.Needs.Count == 3 &&
           inspectDec.Needs[0].DefName == "Mood" && Math.Abs(inspectDec.Needs[0].CurLevel - 0.82f) < 1e-5f &&
           inspectDec.HediffSetXml == "<hediffSet><hediffs /></hediffSet>" &&
           inspectDec.EquipmentXml == "<equipment><primary /></equipment>" &&
           inspectDec.ApparelXml == "<apparel><wornApparel /></apparel>",
        "32 PawnInspectSyncMessage full round-trip");

    Assert(!SyncWireCodec.TryDecodePawnInspectSync(new byte[12], out _),
        "33 PawnInspectSyncMessage rejects truncated payload");
    foreach (int carrier in new[] { 223568, -1 })
    {
        var patient = new PawnInspectSyncMessage(epoch, 2, 264919, "", [], "<hediffs/>", "", "",
            HealthOnlyCarrierId: carrier);
        var frame = SyncWireCodec.EncodePawnInspectSync(patient);
        Assert(SyncWireCodec.TryDecodePawnInspectSync(frame, out var update) &&
            update?.HealthOnlyCarrierId == carrier && update.HediffSetXml == patient.HediffSetXml &&
            update.Needs.Count == 0 && update.EquipmentXml == "" && inspectDec?.HealthOnlyCarrierId == null,
            $"Health-only inspection preserves carrier {carrier} and distinguishes full inspections");
        Assert(!SyncWireCodec.TryDecodePawnInspectSync(frame[..^1], out _) &&
            !SyncWireCodec.TryDecodePawnInspectSync([.. frame, 0], out _),
            $"Health-only inspection rejects truncated or trailing bytes for {carrier}");
        BitConverter.GetBytes(-2).CopyTo(frame, 20);
        Assert(!SyncWireCodec.TryDecodePawnInspectSync(frame, out _),
            $"Health-only inspection rejects invalid carrier replacing {carrier}");
    }

    // Generic IExposable Scribe serialize + in-place refresh
    var srcState = new DummyExposable { Count = 42, Label = "Stockpile_A" };
    Assert(ThingScribeSerializer.TrySerializeExposable(srcState, out string expXml) &&
           expXml.Contains("42") && expXml.Contains("Stockpile_A"),
        "34 TrySerializeExposable serializes generic IExposable");
    var dstState = new DummyExposable { Count = 1, Label = "Old" };
    Assert(ThingScribeSerializer.TryRefreshExposableInPlace(dstState, expXml, null) &&
           dstState.Count == 42 && dstState.Label == "Stockpile_A",
        "35 TryRefreshExposableInPlace refreshes generic IExposable in place");

    // Item 10: WorldEventProtocol round-trips (LetterReceive, DialogOpen, DialogOptionInvoke, truncated)
    var letterMsg = new WorldEventMessage(
        epoch, WorldEventKind.LetterReceive, 105, 291, 0, 120, 134, true,
        "ThreatBig", "Raid: Pirates", "A group of pirates has arrived.");
    byte[] letterRaw = WorldEventProtocol.Encode(letterMsg);
    Assert(WorldEventProtocol.TryDecode(letterRaw, out var letterDec) &&
           letterDec.HostEpoch == epoch && letterDec.Kind == WorldEventKind.LetterReceive &&
           letterDec.PrimaryId == 105 && letterDec.SecondaryId == 291 &&
           letterDec.CellX == 120 && letterDec.CellZ == 134 && letterDec.Flag &&
           letterDec.DefName == "ThreatBig" && letterDec.Title == "Raid: Pirates" &&
           letterDec.Text == "A group of pirates has arrived.",
        "36 WorldEventProtocol LetterReceive round-trip");

    var dlgMsg = new WorldEventMessage(
        epoch, WorldEventKind.DialogOpen, 7, 0, -1, 0, 0, false,
        string.Empty, "Orbital Trader", "Choose an option.",
        new List<DialogOptionInfo>
        {
            new(0, "Accept deal", false, string.Empty, true),
            new(1, "Decline", true, "Not enough silver", false)
        });
    byte[] dlgRaw = WorldEventProtocol.Encode(dlgMsg);
    Assert(WorldEventProtocol.TryDecode(dlgRaw, out var dlgDec) &&
           dlgDec.Kind == WorldEventKind.DialogOpen && dlgDec.PrimaryId == 7 &&
           dlgDec.Title == "Orbital Trader" && dlgDec.Options != null && dlgDec.Options.Count == 2 &&
           dlgDec.Options[0].Text == "Accept deal" && dlgDec.Options[0].ResolveTree &&
           dlgDec.Options[1].Disabled && dlgDec.Options[1].DisabledReason == "Not enough silver",
        "37 WorldEventProtocol DialogOpen with options round-trip");

    var invokeMsg = new WorldEventMessage(
        epoch, WorldEventKind.DialogOptionInvoke, 7, 0, -1, 0, 0, false,
        string.Empty, string.Empty, string.Empty);
    Assert(WorldEventProtocol.TryDecode(WorldEventProtocol.Encode(invokeMsg), out var invokeDec) &&
           invokeDec.Kind == WorldEventKind.DialogOptionInvoke && invokeDec.PrimaryId == 7 && invokeDec.SecondaryId == 0,
        "38 WorldEventProtocol DialogOptionInvoke round-trip");

    Assert(!WorldEventProtocol.TryDecode(new byte[10], out _),
        "39 WorldEventProtocol rejects truncated payload");

    // Item 12 Weather / WorldConditions MapSubstate & Explosion VisualEvent round-trips
    var weatherMsg = new MapSubstateScribeMessage(epoch, 0, MapSubstateKind.Weather, "<weatherManager><curWeather>Rain</curWeather></weatherManager>");
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(SyncWireCodec.EncodeMapSubstateScribe(weatherMsg), out var wDec) &&
           wDec != null && wDec.Kind == MapSubstateKind.Weather && wDec.XmlPayload.Contains("Rain"),
        "40 MapSubstateScribeMessage Weather round-trip");

    var condMsg = new MapSubstateScribeMessage(epoch, -1, MapSubstateKind.WorldConditions, "<gameConditionManager><activeConditions /></gameConditionManager>");
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(SyncWireCodec.EncodeMapSubstateScribe(condMsg), out var cDec) &&
           cDec != null && cDec.MapId == -1 && cDec.Kind == MapSubstateKind.WorldConditions,
        "41 MapSubstateScribeMessage WorldConditions round-trip");

    var expVis = new VisualEventBatchMessage(epoch, 0, new[] { new VisualEventEntry(VisualEventKind.Explosion, "Bomb", 105f, 112f, 4.9f, 0) });
    Assert(SyncWireCodec.TryDecodeVisualEventBatch(SyncWireCodec.EncodeVisualEventBatch(expVis), out var expDec) &&
           expDec != null && expDec.Events.Count == 1 && expDec.Events[0].Kind == VisualEventKind.Explosion &&
           expDec.Events[0].DefOrText == "Bomb" && Math.Abs(expDec.Events[0].Scale - 4.9f) < 1e-4f,
        "42 VisualEventBatch Explosion round-trip");

    // Item 13 WorldObjects MapSubstate round-trip
    var worldObjMsg = new MapSubstateScribeMessage(epoch, -1, MapSubstateKind.WorldObjects, "<worldObjects><worldObjects /></worldObjects>");
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(SyncWireCodec.EncodeMapSubstateScribe(worldObjMsg), out var woDec) &&
           woDec != null && woDec.MapId == -1 && woDec.Kind == MapSubstateKind.WorldObjects,
        "43 MapSubstateScribeMessage WorldObjects round-trip");

    // Item 18 Adaptive pose cadence & FNV-1a XML deduplication hash
    Assert(SyncPerfTuning.ComputeAdaptivePoseIntervalMs(0) == 33 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(25) == 33 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(26) == 50 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(60) == 50 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(61) == 80 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(120) == 80 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(121) == 125 &&
           SyncPerfTuning.ComputeAdaptivePoseIntervalMs(250) == 125,
        "44 SyncPerfTuning adaptive pose interval thresholds");

    ulong h1 = SyncPerfTuning.ComputeFnv1a64("<thing><hp>100</hp></thing>");
    ulong h2 = SyncPerfTuning.ComputeFnv1a64("<thing><hp>100</hp></thing>");
    ulong h3 = SyncPerfTuning.ComputeFnv1a64("<thing><hp>99</hp></thing>");
    Assert(h1 == h2 && h1 != h3 && h1 != SyncPerfTuning.ComputeFnv1a64(string.Empty),
        "45 SyncPerfTuning FNV-1a hash determinism and sensitivity");
}

// 10. G3 Single ThingComp Scribe + Top-Level XML Diff/Merge + In-Place Refresh (no PostDeSpawn/PostSpawnSetup)
{
    var compsField = typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var buildingDef = new ThingDef { defName = "ModProcessor_Test", thingClass = typeof(ThingWithComps), category = ThingCategory.Building };

    var clientComp = new DummyProcessorLikeComp { FuelTicks = 100, AutoMode = false, TargetQuality = "Normal", RuntimeSpeedFactor = 1.2f };
    var hostComp = new DummyProcessorLikeComp { FuelTicks = 888, AutoMode = false, TargetQuality = "Normal", RuntimeSpeedFactor = 1.75f };
    var siblingComp = new DummySiblingComp { SiblingTag = "Intact" };

    var clientBuilding = new ThingWithComps { def = buildingDef, thingIDNumber = 7701 };
    var hostBuilding = new ThingWithComps { def = buildingDef, thingIDNumber = 7701 };
    clientComp.parent = clientBuilding;
    hostComp.parent = hostBuilding;
    siblingComp.parent = hostBuilding;
    compsField.SetValue(clientBuilding, new List<ThingComp> { clientComp });
    compsField.SetValue(hostBuilding, new List<ThingComp> { hostComp, siblingComp });

    Assert(ThingScribeSerializer.TrySerializeThingComp(clientComp, out string baseXml),
        "46 TrySerializeThingComp serializes single ThingComp");

    clientComp.TargetQuality = "Masterwork";
    clientComp.AutoMode = true;
    Assert(ThingScribeSerializer.TrySerializeThingComp(clientComp, out string editedXml),
        "47 Re-serialize mutated ThingComp");
    Assert(ThingScribeSerializer.TryBuildExposableTopLevelDiff(baseXml, editedXml, out string diffXml) &&
           diffXml.Contains("targetQuality") && diffXml.Contains("autoMode") && !diffXml.Contains("fuelTicks"),
        "48 TryBuildExposableTopLevelDiff emits only changed top-level tags");

    Assert(ThingScribeSerializer.TrySerializeThingComp(hostComp, out string liveHostXml),
        "49 Serialize live Host ThingComp");
    Assert(ThingScribeSerializer.TryMergeExposableTopLevelDiff(liveHostXml, diffXml, out string mergedXml),
        "50 TryMergeExposableTopLevelDiff merges client diff into live Host XML");

    Assert(ThingScribeSerializer.TryRefreshThingCompInPlace(hostBuilding, 0, typeof(DummyProcessorLikeComp).FullName!, mergedXml, null) &&
           hostComp.TargetQuality == "Masterwork" && hostComp.AutoMode &&
           hostComp.FuelTicks == 888 && Math.Abs(hostComp.RuntimeSpeedFactor - 1.75f) < 1e-5f &&
           hostComp.PostDeSpawnCalls == 0 && hostComp.PostSpawnSetupCalls == 0 &&
           ReferenceEquals(hostBuilding.AllComps[0], hostComp) &&
           ReferenceEquals(hostBuilding.AllComps[1], siblingComp) && siblingComp.SiblingTag == "Intact",
        "51 TryRefreshThingCompInPlace updates changed fields while preserving Host live FuelTicks, runtime speedFactor, sibling comps, and avoiding PostDeSpawn/PostSpawnSetup");

    // Reverted-to-default tag omitted by Scribe_Values must record rimcoop_removed and reset Host value
    clientComp.AutoMode = false;
    string revertDiffXml = string.Empty;
    Assert(ThingScribeSerializer.TrySerializeThingComp(clientComp, out string revertedXml) &&
           ThingScribeSerializer.TryBuildExposableTopLevelDiff(editedXml, revertedXml, out revertDiffXml) &&
           revertDiffXml.Contains("rimcoop_removed") && revertDiffXml.Contains("autoMode"),
        "52 TryBuildExposableTopLevelDiff tracks removed/defaulted top-level XML nodes");
    string hostMergedRevert = string.Empty;
    Assert(ThingScribeSerializer.TrySerializeThingComp(hostComp, out string hostXmlBeforeRevert) &&
           ThingScribeSerializer.TryMergeExposableTopLevelDiff(hostXmlBeforeRevert, revertDiffXml, out hostMergedRevert) &&
           ThingScribeSerializer.TryRefreshThingCompInPlace(hostBuilding, 0, typeof(DummyProcessorLikeComp).FullName!, hostMergedRevert, null) &&
           !hostComp.AutoMode && hostComp.FuelTicks == 888 && hostComp.TargetQuality == "Masterwork",
        "53 TryMergeExposableTopLevelDiff resets defaulted fields on Host while preserving live FuelTicks");

    // Idempotent re-apply + negative guards
    Assert(ThingScribeSerializer.TryRefreshThingCompInPlace(hostBuilding, 0, typeof(DummyProcessorLikeComp).FullName!, hostMergedRevert, null) &&
           !hostComp.AutoMode && hostComp.FuelTicks == 888 && hostComp.TargetQuality == "Masterwork",
        "54 TryRefreshThingCompInPlace is idempotent");
    Assert(!ThingScribeSerializer.TryRefreshThingCompInPlace(hostBuilding, 0, typeof(DummySiblingComp).FullName!, hostMergedRevert, null),
        "55 TryRefreshThingCompInPlace rejects mismatched compTypeFullName");
    Assert(!ThingScribeSerializer.TryRefreshThingCompInPlace(hostBuilding, 5, typeof(DummyProcessorLikeComp).FullName!, hostMergedRevert, null),
        "56 TryRefreshThingCompInPlace rejects out-of-range compIndex");
    var pawnParent = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    compsField.SetValue(pawnParent, new List<ThingComp> { new DummySiblingComp { parent = pawnParent } });
    Assert(!ThingScribeSerializer.TryRefreshThingCompInPlace(pawnParent, 0, typeof(DummySiblingComp).FullName!, "<RimCoopExposable />", null),
        "57 TryRefreshThingCompInPlace rejects Pawn ThingWithComps");

    // 58–61. U5 TryRefreshPawnCustomCompInPlace refreshes non-core Mod Pawn comps while rejecting core vanilla comps
    var modPawnComp = new DummyProcessorLikeComp { parent = pawnParent, FuelTicks = 500, AutoMode = false, TargetQuality = "Good", RuntimeSpeedFactor = 2.5f };
    var vanillaCoreComp = new CompForbiddable { parent = pawnParent };
    compsField.SetValue(pawnParent, new List<ThingComp> { modPawnComp, vanillaCoreComp });

    Assert(ThingScribeSerializer.IsNonCoreModType(typeof(DummyProcessorLikeComp)) &&
           !ThingScribeSerializer.IsNonCoreModType(typeof(CompForbiddable)),
        "58 IsNonCoreModType distinguishes third-party Mod comps from Assembly-CSharp core comps");

    Assert(ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(
               pawnParent, 0, typeof(DummyProcessorLikeComp).FullName!,
               "<RimCoopExposable><fuelTicks>500</fuelTicks><autoMode>True</autoMode><targetQuality>Legendary</targetQuality></RimCoopExposable>", null) &&
           modPawnComp.AutoMode && modPawnComp.TargetQuality == "Legendary" &&
           modPawnComp.FuelTicks == 500 && Math.Abs(modPawnComp.RuntimeSpeedFactor - 2.5f) < 1e-5f,
        "59 TryRefreshPawnCustomCompInPlace refreshes non-core Mod ThingComp on Pawn in place");

    Assert(!ThingScribeSerializer.TryRefreshPawnCustomCompInPlace(
               pawnParent, 1, typeof(CompForbiddable).FullName!, "<RimCoopExposable />", null),
        "60 TryRefreshPawnCustomCompInPlace rejects core vanilla ThingComp on Pawn");

    // 61–62. U5 Extended PawnInspectSync codec (AbilitiesXml, PsychicEntropyXml, CustomComps + legacy compatibility)
    var legacyInspect = new PawnInspectSyncMessage(epoch, 0, 299, "Hauling wood.", [new PawnNeedEntry("Food", 0.8f)], "<h/>", "<e/>", "<a/>");
    byte[] legacyRaw = SyncWireCodec.EncodePawnInspectSync(legacyInspect);
    Assert(SyncWireCodec.TryDecodePawnInspectSync(legacyRaw, out var decLegacy) && decLegacy != null &&
           decLegacy.AbilitiesXml == string.Empty && decLegacy.PsychicEntropyXml == string.Empty && decLegacy.CustomComps == null,
        "61 PawnInspectSync backward-compatible compact wire format when extended fields are empty");

    var extendedInspect = new PawnInspectSyncMessage(
        epoch, 0, 299, "Casting ability.",
        [new PawnNeedEntry("Food", 0.75f)],
        "<h/>", "<e/>", "<a/>",
        AbilitiesXml: "<RimCoopExposable><abilities /></RimCoopExposable>",
        PsychicEntropyXml: "<RimCoopExposable><currentEntropy>12.5</currentEntropy></RimCoopExposable>",
        CustomComps: [new PawnCustomCompEntry(0, typeof(DummyProcessorLikeComp).FullName!, "<RimCoopExposable><autoMode>True</autoMode></RimCoopExposable>")]);
    byte[] extRaw = SyncWireCodec.EncodePawnInspectSync(extendedInspect);
    Assert(SyncWireCodec.TryDecodePawnInspectSync(extRaw, out var decExt) && decExt != null &&
           decExt.AbilitiesXml.Contains("abilities") &&
           decExt.PsychicEntropyXml.Contains("12.5") &&
           decExt.CustomComps is { Count: 1 } ccs &&
           ccs[0].CompIndex == 0 && ccs[0].CompTypeFullName == typeof(DummyProcessorLikeComp).FullName,
        "62 PawnInspectSync extended AbilitiesXml + PsychicEntropyXml + CustomComps round-trip exact");

    // 63–64. U6 MapSubstateKind.ModComponents XML bundle pack/unpack & wire round-trip
    var modCompEntries = new ModComponentStateEntry[]
    {
        new(0, "NivarianStarryRoad.NivarianStarryRoadGameComponent", "<RimCoopExposable><stage>3</stage></RimCoopExposable>"),
        new(1, "Vehicles.VehicleWorldObjectsHolder", "<RimCoopExposable><active>True</active></RimCoopExposable>"),
        new(2, "Milira.MapComponent_SunLightFuel", "<RimCoopExposable><energy>420.5</energy></RimCoopExposable>")
    };
    string packedModComps = SyncWireCodec.PackModComponentsXml(modCompEntries);
    var modSubMsg = new MapSubstateScribeMessage(epoch, -1, MapSubstateKind.ModComponents, packedModComps);
    byte[] modSubRaw = SyncWireCodec.EncodeMapSubstateScribe(modSubMsg);
    Assert(SyncWireCodec.TryDecodeMapSubstateScribe(modSubRaw, out var decModSub) && decModSub != null &&
           decModSub.Kind == MapSubstateKind.ModComponents &&
           SyncWireCodec.TryUnpackModComponentsXml(decModSub.XmlPayload, out var unpackedModComps) &&
           unpackedModComps.Count == 3 &&
           unpackedModComps[0].Scope == 0 && unpackedModComps[0].Xml.Contains("<stage>3</stage>") &&
           unpackedModComps[2].Scope == 2 && unpackedModComps[2].TypeFullName == "Milira.MapComponent_SunLightFuel",
        "63 MapSubstateKind.ModComponents bundle pack/wire/unpack round-trip exact");
    Assert(!SyncWireCodec.TryUnpackModComponentsXml("<RimCoopModComponents><Component scope=\"9\" type=\"X\">a</Component></RimCoopModComponents>", out _),
        "64 TryUnpackModComponentsXml rejects out-of-range component scope");

    // 65. U4 TrySerializeJob / TryDeserializeJob polymorphic Job Scribe round-trip
    var fakeJobDef = new JobDef { defName = "RimCoop_TestPolymorphicJob" };
    DefDatabase<JobDef>.Add(fakeJobDef);
    var customJob = new DummyModJob
    {
        def = fakeJobDef,
        targetA = new LocalTargetInfo(new IntVec3(42, 0, 77)),
        loadID = 9001,
        count = 15,
        playerForced = true,
        SeatIndex = 3,
        ModeTag = "CockpitAssign"
    };
    Assert(ThingScribeSerializer.TrySerializeJob(customJob, out string jobXml) &&
           ThingScribeSerializer.TryDeserializeJob(jobXml, null, out var loadedJob) &&
           loadedJob is DummyModJob loadedModJob &&
           loadedModJob.def == fakeJobDef &&
           loadedModJob.targetA.Cell == new IntVec3(42, 0, 77) &&
           loadedModJob.count == 15 &&
           loadedModJob.playerForced &&
           loadedModJob.SeatIndex == 3 &&
           loadedModJob.ModeTag == "CockpitAssign",
        "65 TrySerializeJob / TryDeserializeJob preserves custom Mod Job subclass fields and LocalTargetInfo");

    // 66. UL-16 PowerNet duplicate CompPowerTrader guard during TryRefreshThingInPlace
    {
        var prevGame = Current.Game;
        bool prevAdaptive = Prefs.AdaptiveTrainingEnabled;
        try
        {
            Prefs.AdaptiveTrainingEnabled = false;
            var fixedSettings = new StorageSettings();
            typeof(StorageSettings).GetField("cachedEverStorableFixedSettings", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, fixedSettings);
            var basePowerField = typeof(CompProperties_Power).GetField("basePowerConsumption", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var txCompProps = new CompProperties_Power
            {
                compClass = typeof(CompPowerTrader),
                transmitsPower = true,
                showPowerNeededIfOff = false
            };
            basePowerField.SetValue(txCompProps, -1000f);

            var connCompProps = new CompProperties_Power
            {
                compClass = typeof(CompPowerTrader),
                transmitsPower = false,
                showPowerNeededIfOff = false
            };
            basePowerField.SetValue(connCompProps, 200f);

            var txDef = new ThingDef
            {
                defName = "RimCoop_TestPowerTransmitter_66",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                useHitPoints = true,
                building = new BuildingProperties { allowWireConnection = true },
                statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 200f }],
                comps = [txCompProps]
            };
            var connDef = new ThingDef
            {
                defName = "RimCoop_TestPowerConnector_66",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                useHitPoints = true,
                building = new BuildingProperties { allowWireConnection = true },
                statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 150f }],
                comps = [connCompProps]
            };
            DefDatabase<ThingDef>.Add(txDef);
            DefDatabase<ThingDef>.Add(connDef);

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 66;
            map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
            map.cellIndices = new CellIndices(map);
            map.thingGrid = new ThingGrid(map);
            map.mapDrawer = (MapDrawer)RuntimeHelpers.GetUninitializedObject(typeof(MapDrawer));
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.powerNetGrid = new PowerNetGrid(map);
            map.powerNetManager = new PowerNetManager(map);
            var overlayDrawer = (OverlayDrawer)RuntimeHelpers.GetUninitializedObject(typeof(OverlayDrawer));
            typeof(OverlayDrawer).GetField("overlaysToDraw", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(overlayDrawer, new Dictionary<Thing, OverlayTypes>());
            typeof(OverlayDrawer).GetField("overlayHandles", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(overlayDrawer, new Dictionary<Thing, ThingOverlaysHandle>());
            map.overlayDrawer = overlayDrawer;

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            var posField = typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var txBuilding = new Building { def = txDef, thingIDNumber = 70001, HitPoints = 200 };
            posField.SetValue(txBuilding, new IntVec3(4, 0, 4));
            mapIdxField.SetValue(txBuilding, (sbyte)0);
            txBuilding.InitializeComps();
            map.thingGrid.Register(txBuilding);
            map.listerThings.AllThings.Add(txBuilding);

            var txPower = txBuilding.GetComp<CompPowerTrader>();
            txPower.PostSpawnSetup(respawningAfterLoad: false);
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            Assert(txPower.transNet != null, "66a Transmitter must form initial PowerNet");

            var connBuilding = new Building { def = connDef, thingIDNumber = 70002, HitPoints = 150 };
            posField.SetValue(connBuilding, new IntVec3(6, 0, 4));
            mapIdxField.SetValue(connBuilding, (sbyte)0);
            connBuilding.InitializeComps();
            map.thingGrid.Register(connBuilding);
            map.listerThings.AllThings.Add(connBuilding);

            var oldConnPower = connBuilding.GetComp<CompPowerTrader>();
            oldConnPower.ConnectToTransmitter(txPower);
            // Queue stale RegisterConnector on oldComp just before in-place Thing refresh
            map.powerNetManager.Notify_ConnectorWantsConnect(oldConnPower);

            var hostConn = new Building { def = connDef, thingIDNumber = 70002, HitPoints = 120 };
            posField.SetValue(hostConn, new IntVec3(6, 0, 4));
            hostConn.InitializeComps();
            hostConn.GetComp<CompPowerTrader>().connectParent = txPower;
            Assert(ThingScribeSerializer.TrySerializeThing(hostConn, out string connXml),
                "66b Serialize connector Thing with connectParent reference");

            Assert(ThingScribeSerializer.TryRefreshThingInPlace(connBuilding, connXml, map),
                "66c TryRefreshThingInPlace on spawned connector Building must succeed");

            var newConnPower = connBuilding.GetComp<CompPowerTrader>();
            Assert(!ReferenceEquals(oldConnPower, newConnPower), "66d InitializeComps must replace CompPowerTrader instance");

            var delayedField = typeof(PowerNetManager).GetField("delayedActions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var daCompField = typeof(PowerNetManager).GetNestedType("DelayedAction", BindingFlags.NonPublic)!
                .GetField("compPower", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var delayedList = (System.Collections.IList)delayedField.GetValue(map.powerNetManager)!;
            bool hasStaleOldComp = false;
            for (int i = 0; i < delayedList.Count; i++)
            {
                if (ReferenceEquals(daCompField.GetValue(delayedList[i]!), oldConnPower))
                    hasStaleOldComp = true;
            }
            Assert(!hasStaleOldComp, "66e DelayedActions must not retain stale oldComp after TryRefreshThingInPlace");

            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var net = txPower.PowerNet!;
            Assert(net.connectors.Count == 1 && ReferenceEquals(net.connectors[0], newConnPower),
                $"66f PowerNet.connectors must hold only newConnPower (count={net.connectors.Count})");
            Assert(net.powerComps.Count == 2 && net.powerComps.Count(c => ReferenceEquals(c, newConnPower)) == 1,
                $"66g PowerNet.powerComps must have no duplicate CompPowerTrader (count={net.powerComps.Count})");

            // Also verify transmitter in-place refresh does not orphan or duplicate nets/connectors
            var hostTx = new Building { def = txDef, thingIDNumber = 70001, HitPoints = 180 };
            posField.SetValue(hostTx, new IntVec3(4, 0, 4));
            hostTx.InitializeComps();
            Assert(ThingScribeSerializer.TrySerializeThing(hostTx, out string txXml) &&
                   ThingScribeSerializer.TryRefreshThingInPlace(txBuilding, txXml, map),
                "66h TryRefreshThingInPlace on spawned transmitter Building must succeed");
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var refreshedTxPower = txBuilding.GetComp<CompPowerTrader>();
            Assert(refreshedTxPower.transNet != null &&
                   refreshedTxPower.transNet.powerComps.Count(c => ReferenceEquals(c, refreshedTxPower)) == 1 &&
                   refreshedTxPower.transNet.powerComps.Count(c => ReferenceEquals(c, newConnPower)) == 1,
                "66i Transmitter refresh must rebuild PowerNet cleanly without duplicate powerComps");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // 67. UL-02 TryRefreshZoneManagerInPlace clears HaulDestinationManager before ZoneManager.ExposeData reload
    {
        var prevGame = Current.Game;
        bool prevAdaptive = Prefs.AdaptiveTrainingEnabled;
        try
        {
            Prefs.AdaptiveTrainingEnabled = false;
            var fixedSettings = new StorageSettings();
            typeof(StorageSettings).GetField("cachedEverStorableFixedSettings", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, fixedSettings);
            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 67;
            map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
            map.cellIndices = new CellIndices(map);
            map.thingGrid = new ThingGrid(map);
            map.mapDrawer = (MapDrawer)RuntimeHelpers.GetUninitializedObject(typeof(MapDrawer));
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.listerHaulables = new ListerHaulables(map);
            map.listerMergeables = new ListerMergeables(map);
            map.haulDestinationManager = new HaulDestinationManager(map);
            map.zoneManager = new ZoneManager(map);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            game.uniqueIDsManager = new UniqueIDsManager();
            game.playSettings = new PlaySettings { autoHomeArea = false };
            Current.Game = game;

            var oldZone = new Zone_Stockpile
            {
                zoneManager = map.zoneManager,
                ID = 101,
                label = "Stockpile zone 1",
                settings = new StorageSettings()
            };
            oldZone.settings.owner = oldZone;
            var cells = new[]
            {
                new IntVec3(4, 0, 4),
                new IntVec3(5, 0, 4),
                new IntVec3(4, 0, 5),
                new IntVec3(5, 0, 5)
            };
            for (int i = 0; i < cells.Length; i++)
                oldZone.AddCell(cells[i]);
            map.zoneManager.RegisterZone(oldZone);

            Assert(map.haulDestinationManager.AllHaulDestinationsListForReading.Count == 1 &&
                   map.haulDestinationManager.AllGroupsListForReading.Count == 1,
                "67a Initial Zone_Stockpile must register 1 HaulDestination and 1 SlotGroup");

            // Serialize updated ZoneManager (mutated priority) and refresh in place
            oldZone.settings.Priority = StoragePriority.Important;
            Assert(ThingScribeSerializer.TrySerializeExposable(map.zoneManager, out string zoneXml),
                "67b Serialize ZoneManager");
            oldZone.settings.Priority = StoragePriority.Normal;

            Assert(ThingScribeSerializer.TryRefreshZoneManagerInPlace(map.zoneManager, zoneXml, map),
                "67c TryRefreshZoneManagerInPlace must succeed without SlotGroup overwrite error");

            Assert(map.zoneManager.AllZones.Count == 1, "67d ZoneManager.AllZones count must stay 1");
            var newZone = map.zoneManager.AllZones[0] as Zone_Stockpile;
            Assert(newZone != null && ReferenceEquals(newZone, oldZone) &&
                   newZone.settings.Priority == StoragePriority.Important,
                "67e ZoneManager must preserve Zone_Stockpile instance identity while updating settings in place");
            Assert(map.haulDestinationManager.AllHaulDestinationsListForReading.Count == 1 &&
                   ReferenceEquals(map.haulDestinationManager.AllHaulDestinationsListForReading[0], newZone),
                "67f HaulDestinationManager must contain only new Zone_Stockpile");
            Assert(map.haulDestinationManager.AllGroupsListForReading.Count == 1 &&
                   ReferenceEquals(map.haulDestinationManager.AllGroupsListForReading[0], newZone!.GetSlotGroup()),
                "67g HaulDestinationManager.AllGroupsListForReading must contain only new SlotGroup");
            for (int i = 0; i < cells.Length; i++)
            {
                Assert(ReferenceEquals(map.haulDestinationManager.SlotGroupAt(cells[i]), newZone!.GetSlotGroup()),
                    $"67h Cell {cells[i]} groupGrid must point to new SlotGroup");
            }

            // 67i: Deleting a Zone_Stockpile via TryRefreshZoneManagerInPlace must NOT double-remove from
            // HaulDestinationManager (zero "Removing haul destination that isn't registered" Log.Error)
            // and must clear groupGrid cleanly even when a replacement zone occupies overlapping cells.
            int logCountBeforeDelete = Log.Messages.Count();
            string emptyZonesXml = "<RimCoopSave><allZones /></RimCoopSave>";
            Assert(ThingScribeSerializer.TryRefreshZoneManagerInPlace(map.zoneManager, emptyZonesXml, map),
                "67i TryRefreshZoneManagerInPlace empty allZones must succeed");
            int unregisteredErrors = Log.Messages
                .Skip(logCountBeforeDelete)
                .Count(m => m != null && m.text != null && m.text.Contains("Removing haul destination that isn't registered", StringComparison.Ordinal));
            Assert(unregisteredErrors == 0,
                $"67j Deleting Zone_Stockpile must emit 0 unregistered haul destination Log.Errors (actual={unregisteredErrors})");
            Assert(map.zoneManager.AllZones.Count == 0 &&
                   map.haulDestinationManager.AllHaulDestinationsListForReading.Count == 0 &&
                   map.haulDestinationManager.AllGroupsListForReading.Count == 0,
                "67k Deleted Zone_Stockpile must be completely removed from ZoneManager and HaulDestinationManager");
            for (int i = 0; i < cells.Length; i++)
            {
                Assert(map.haulDestinationManager.SlotGroupAt(cells[i]) == null,
                    $"67l Cell {cells[i]} groupGrid must be cleared to null after Zone_Stockpile deletion");
            }
        }
        finally
        {
            Prefs.AdaptiveTrainingEnabled = prevAdaptive;
            Current.Game = prevGame;
        }
    }

    // 68. Item 29 Pawn_AbilityTracker cache invalidation after TryRefreshExposableInPlace
    {
        var prevGame = Current.Game;
        var savePathField = typeof(GenFilePaths).GetField("saveDataPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var modsPathField = typeof(GenFilePaths).GetField("modsFolderPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var officialModsPathField = typeof(GenFilePaths).GetField("officialModsFolderPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? prevSavePath = (string?)savePathField.GetValue(null);
        string? prevModsPath = (string?)modsPathField.GetValue(null);
        string? prevOfficialModsPath = (string?)officialModsPathField.GetValue(null);
        string? prevUnityDataPath = UnityData.dataPath;
        string tempSaveDir = Path.Combine(Path.GetTempPath(), $"rimcoop_synccheck_{Guid.NewGuid():N}");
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

            var abDef = new AbilityDef
            {
                defName = "RimCoop_TestPsycast_68",
                verbProperties = new VerbProperties { verbClass = typeof(Verb_CastAbility) }
            };
            DefDatabase<AbilityDef>.Add(abDef);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map>());
            game.currentMapIndex = -1;
            game.uniqueIDsManager = new UniqueIDsManager();
            Current.Game = game;

            var hostPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            hostPawn.abilities = new Pawn_AbilityTracker(hostPawn);
            var hostAbility = new Ability(hostPawn, abDef) { Id = 801 };
            hostPawn.abilities.abilities.Add(hostAbility);
            Assert(ThingScribeSerializer.TrySerializeExposable(hostPawn.abilities, out string abilitiesXml),
                "68a Serialize host Pawn_AbilityTracker");

            var clientPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            clientPawn.abilities = new Pawn_AbilityTracker(clientPawn);

            // Warm up client cache (sets allAbilitiesCachedDirty = false while empty)
            Assert(clientPawn.abilities.AllAbilitiesForReading.Count == 0,
                "68b Client Pawn_AbilityTracker cache warmed up empty");

            Assert(ThingScribeSerializer.TryRefreshExposableInPlace(clientPawn.abilities, abilitiesXml, null),
                "68c TryRefreshExposableInPlace on Pawn_AbilityTracker must succeed");
            clientPawn.abilities.Notify_TemporaryAbilitiesChanged();

            Assert(clientPawn.abilities.AllAbilitiesForReading.Count == 1 &&
                   clientPawn.abilities.AllAbilitiesForReading[0].def == abDef,
                "68d Client AllAbilitiesForReading must immediately include refreshed AbilityDef after Notify_TemporaryAbilitiesChanged");

            // 69. Item 32/33 ResearchManager completion + gravEngineInspected sync & Harmony patch coverage
            var projDef = new ResearchProjectDef
            {
                defName = "RimCoop_TestPsychicRituals_69",
                baseCost = 100f
            };
            DefDatabase<ResearchProjectDef>.Add(projDef);

            var hostGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hostGame, new List<Map>());
            hostGame.currentMapIndex = -1;
            hostGame.signalManager = new SignalManager();
            hostGame.researchManager = new ResearchManager();
            Current.Game = hostGame;

            Assert(!projDef.IsFinished, "69a Test research project starts unfinished");
            hostGame.researchManager.FinishProject(projDef, doCompletionDialog: false, researcher: null, doCompletionLetter: false);
            hostGame.researchManager.gravEngineInspected = true;
            Assert(projDef.IsFinished && hostGame.researchManager.gravEngineInspected,
                "69b Host FinishProject + gravEngineInspected applied");
            Assert(ThingScribeSerializer.TrySerializeExposable(hostGame.researchManager, out string researchXml),
                "69c Serialize Host ResearchManager");

            var clientGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(clientGame, new List<Map>());
            clientGame.currentMapIndex = -1;
            clientGame.researchManager = new ResearchManager();
            Current.Game = clientGame;

            Assert(!projDef.IsFinished && !clientGame.researchManager.gravEngineInspected,
                "69d Client ResearchManager starts unfinished and uninspected");
            Assert(ThingScribeSerializer.TryRefreshExposableInPlace(clientGame.researchManager, researchXml, null),
                "69e TryRefreshExposableInPlace on Client ResearchManager must succeed");
            Assert(projDef.IsFinished && clientGame.researchManager.gravEngineInspected,
                "69f Client ResearchProjectDef.IsFinished and gravEngineInspected must reflect Host completion");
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
    }

    // 70. Item 33 CompFacility stale-link cleanup during TryRefreshThingInPlace
    {
        var prevGame = Current.Game;
        try
        {
            var hostBuildingDef = new ThingDef
            {
                defName = "RimCoop_TestAffectedHost_70",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                useHitPoints = true,
                statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 200f }]
            };
            var facDef = new ThingDef
            {
                defName = "RimCoop_TestFacility_70",
                thingClass = typeof(Building),
                category = ThingCategory.Building,
                useHitPoints = true,
                statBases = [new StatModifier { stat = new StatDef { defName = "MaxHitPoints" }, value = 150f }]
            };
            facDef.comps =
            [
                new CompProperties_Facility
                {
                    compClass = typeof(FakeTestFacilityComp),
                    linkableBuildings = [hostBuildingDef],
                    maxSimultaneous = 1,
                    maxDistance = 12f
                }
            ];
            DefDatabase<ThingDef>.Add(hostBuildingDef);
            DefDatabase<ThingDef>.Add(facDef);

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 70;
            map.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
            map.cellIndices = new CellIndices(map);
            map.thingGrid = new ThingGrid(map);
            map.mapDrawer = (MapDrawer)RuntimeHelpers.GetUninitializedObject(typeof(MapDrawer));
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var overlayDrawer = (OverlayDrawer)RuntimeHelpers.GetUninitializedObject(typeof(OverlayDrawer));
            typeof(OverlayDrawer).GetField("overlaysToDraw", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(overlayDrawer, new Dictionary<Thing, OverlayTypes>());
            typeof(OverlayDrawer).GetField("overlayHandles", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(overlayDrawer, new Dictionary<Thing, ThingOverlaysHandle>());
            map.overlayDrawer = overlayDrawer;

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            var posField = typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var affectedBuilding = new Building { def = hostBuildingDef, thingIDNumber = 71001, HitPoints = 200 };
            posField.SetValue(affectedBuilding, new IntVec3(5, 0, 5));
            mapIdxField.SetValue(affectedBuilding, (sbyte)0);
            map.listerThings.Add(affectedBuilding);

            var facilityBuilding = new Building { def = facDef, thingIDNumber = 71002, HitPoints = 150 };
            posField.SetValue(facilityBuilding, new IntVec3(7, 0, 5));
            mapIdxField.SetValue(facilityBuilding, (sbyte)0);
            facilityBuilding.InitializeComps();
            map.listerThings.Add(facilityBuilding);

            var oldFacComp = facilityBuilding.GetComp<FakeTestFacilityComp>();
            oldFacComp.SimulatedTarget = affectedBuilding;
            oldFacComp.Notify_NewLink(affectedBuilding);
            Assert(oldFacComp.LinkedBuildings.Count == 1 && ReferenceEquals(oldFacComp.LinkedBuildings[0], affectedBuilding),
                "70a Initial CompFacility must hold link to affectedBuilding");

            var hostFacCopy = new Building { def = facDef, thingIDNumber = 71002, HitPoints = 120 };
            posField.SetValue(hostFacCopy, new IntVec3(7, 0, 5));
            hostFacCopy.InitializeComps();
            Assert(ThingScribeSerializer.TrySerializeThing(hostFacCopy, out string facXml),
                "70b Serialize updated facility Thing");

            Assert(ThingScribeSerializer.TryRefreshThingInPlace(facilityBuilding, facXml, map),
                "70c TryRefreshThingInPlace on spawned facility Building must succeed");

            var newFacComp = facilityBuilding.GetComp<FakeTestFacilityComp>();
            Assert(!ReferenceEquals(oldFacComp, newFacComp), "70d InitializeComps must replace CompFacility instance");
            Assert(oldFacComp.LinkedBuildings.Count == 0,
                "70e CleanupOldCompFacilityBeforeRefresh must clear stale LinkedBuildings on old CompFacility");
            Assert(facilityBuilding.HitPoints == 120 && newFacComp.PostSpawnSetupCalled,
                "70f Refreshed facility must update HitPoints and invoke PostSpawnSetup on new CompFacility");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // 71. Q3-B2a SeedLiveCrossReferenceDirectory nested IThingHolder/ILoadReferenceable (VehicleRoleHandler pattern)
    {
        var prevGame = Current.Game;
        try
        {
            var holderDef = new ThingDef
            {
                defName = "RimCoop_TestHolderParent_71",
                thingClass = typeof(FakeParentHolderThing),
                category = ThingCategory.Building
            };
            DefDatabase<ThingDef>.Add(holderDef);

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 71;
            map.listerThings = new ListerThings(ListerThingsUse.Global);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            var childHandler = new FakeChildRoleHandler("FakeRoleHandler_71");
            var parentHolder = new FakeParentHolderThing
            {
                def = holderDef,
                thingIDNumber = 72001,
                ChildHandler = childHandler
            };
            map.listerThings.Add(parentHolder);

            var hostReservation = new FakeReservationExposable
            {
                Claimants = new Dictionary<FakeChildRoleHandler, int> { [childHandler] = 42 }
            };
            Assert(ThingScribeSerializer.TrySerializeExposable(hostReservation, out string resXml) &&
                   resXml.Contains("FakeRoleHandler_71"),
                "71a Serialize IExposable referencing nested IThingHolder+ILoadReferenceable child");

            var clientReservation = new FakeReservationExposable();
            Assert(ThingScribeSerializer.TryRefreshExposableInPlace(clientReservation, resXml, map),
                "71b TryRefreshExposableInPlace must resolve nested IThingHolder child reference without null key");
            Assert(clientReservation.Claimants != null &&
                   clientReservation.Claimants.Count == 1 &&
                   clientReservation.Claimants.TryGetValue(childHandler, out int seatVal) &&
                   seatVal == 42,
                "71c Deserialized dictionary must resolve exact live FakeChildRoleHandler instance");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // 72. Live Biotech cross-ref regression: saveCompressible Things (e.g. stone chunks) must NOT pollute allThingsByThingID
    {
        var prevGame = Current.Game;
        try
        {
            var chunkDef = new ThingDef
            {
                defName = "RimCoop_TestChunk_72",
                thingClass = typeof(Thing),
                category = ThingCategory.Item,
                saveCompressible = true
            };
            var mechDef = new ThingDef
            {
                defName = "RimCoop_ClientMech_72",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                saveCompressible = false
            };
            DefDatabase<ThingDef>.Add(chunkDef);
            DefDatabase<ThingDef>.Add(mechDef);

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 72;
            map.listerThings = new ListerThings(ListerThingsUse.Global);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            var chunk = new Thing { def = chunkDef, thingIDNumber = 11514 };
            map.listerThings.Add(chunk);

            // 72a: Direct check on SeedLiveCrossReferenceDirectory: saveCompressible chunk is in byLoadId but NOT byThingId
            var crossRefDirField = typeof(CrossRefHandler).GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var byLoadIdField = typeof(LoadedObjectDirectory).GetField("allObjectsByLoadID", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var byThingIdField = typeof(LoadedObjectDirectory).GetField("allThingsByThingID", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var seedMethod = typeof(ThingScribeSerializer).GetMethod("SeedLiveCrossReferenceDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;

            var tempDir = new LoadedObjectDirectory();
            var prevCrossRefs = Scribe.loader.crossRefs;
            try
            {
                Scribe.loader.crossRefs = new CrossRefHandler();
                crossRefDirField.SetValue(Scribe.loader.crossRefs, tempDir);
                seedMethod.Invoke(null, new object?[] { map });

                var byLoadId = (Dictionary<string, ILoadReferenceable>)byLoadIdField.GetValue(tempDir)!;
                var byThingId = (Dictionary<int, ILoadReferenceable>)byThingIdField.GetValue(tempDir)!;
                Assert(byLoadId.TryGetValue(chunk.GetUniqueLoadID(), out var loadedChunk) && ReferenceEquals(loadedChunk, chunk),
                    "72a saveCompressible Thing must still be seeded into allObjectsByLoadID by exact GetUniqueLoadID");
                Assert(!byThingId.ContainsKey(11514),
                    "72b saveCompressible Thing must NOT be seeded into allThingsByThingID (prevents Pawn InvalidCastException on colliding ID)");
            }
            finally
            {
                Scribe.loader.crossRefs = prevCrossRefs;
            }

            const string xmlWithHostPawnAndChunk = "<RimCoopExposable><targetPawn>Thing_HostMech_11514</targetPawn><exactChunk>Thing_RimCoop_TestChunk_7211514</exactChunk></RimCoopExposable>";
            var clientOnlyChunk = new FakePawnAndChunkRefExposable();
            Assert(ThingScribeSerializer.TryRefreshExposableInPlace(clientOnlyChunk, xmlWithHostPawnAndChunk, map),
                "72c TryRefreshExposableInPlace with colliding host Pawn ID and client saveCompressible chunk must succeed");
            Assert(clientOnlyChunk.TargetPawn == null && ReferenceEquals(clientOnlyChunk.ExactChunk, chunk),
                "72d Missing Pawn must stay null without casting chunk while exactChunk resolves via byLoadId");

            // 72e: Adding non-compressible Pawn with colliding thingIDNumber=11514 AFTER chunk must claim byThingId[11514]
            var clientMech = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            clientMech.def = mechDef;
            clientMech.thingIDNumber = 11514;
            clientMech.health = (Pawn_HealthTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_HealthTracker));
            clientMech.health.surgeryBills = new BillStack(clientMech);
            map.listerThings.Add(clientMech);

            var clientWithMech = new FakePawnAndChunkRefExposable();
            Assert(ThingScribeSerializer.TryRefreshExposableInPlace(clientWithMech, xmlWithHostPawnAndChunk, map),
                "72e TryRefreshExposableInPlace with both saveCompressible chunk and non-compressible Pawn on ID 11514 must succeed");
            Assert(ReferenceEquals(clientWithMech.TargetPawn, clientMech) && ReferenceEquals(clientWithMech.ExactChunk, chunk),
                "72f Non-compressible Pawn must resolve via allThingsByThingID[11514] unblocked by chunk, while chunk resolves via allObjectsByLoadID");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // 73. FIX-C10: Building faction migration (listerBuildings + listerBuildingsRepairable), cached ThingComp field rebind & Odyssey GravEngine/CompGravshipFacility refresh
    {
        var prevGame = Current.Game;
        try
        {
            var maxHpStat = StatDefOf.MaxHitPoints ?? new StatDef { defName = "MaxHitPoints", workerClass = typeof(StatWorker), defaultBaseValue = 300f };
            maxHpStat.workerClass ??= typeof(StatWorker);
            StatDefOf.MaxHitPoints = maxHpStat;
            var bldDef = new ThingDef
            {
                defName = "RimCoop_GravLikeBuilding_73",
                thingClass = typeof(FakeCachedCompBuilding),
                category = ThingCategory.Building,
                useHitPoints = true,
                building = new BuildingProperties { isNaturalRock = false, repairable = true },
                statBases = [new StatModifier { stat = maxHpStat, value = 300f }],
                comps = [new CompProperties { compClass = typeof(DummyProcessorLikeComp) }]
            };
            DefDatabase<ThingDef>.Add(bldDef);

            var playerFac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            playerFac.loadID = 7301;
            playerFac.def = new FactionDef { defName = "PlayerColony_73", isPlayer = true };

            var otherFac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            otherFac.loadID = 7302;
            otherFac.def = new FactionDef { defName = "Ancients_73", isPlayer = false };

            var facMgr = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
            typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(facMgr, new List<Faction> { playerFac, otherFac });
            typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(facMgr, playerFac);

            var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
            world.factionManager = facMgr;

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 73;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.listerBuildings = new ListerBuildings();
            map.listerBuildingsRepairable = new ListerBuildingsRepairable();

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(game, world);
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            Assert(ReferenceEquals(Faction.OfPlayer, playerFac), "73-pre Faction.OfPlayer resolves to test playerFaction");

            var factionField = typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Client starts with neutral/unclaimed building (Faction == null -> in allBuildingsNonColonist)
            var clientBld = new FakeCachedCompBuilding
            {
                def = bldDef,
                thingIDNumber = 73001,
                HitPoints = 180
            };
            clientBld.InitializeComps();
            var initialCachedComp = clientBld.CachedComp;
            Assert(initialCachedComp != null, "73-pre FakeCachedCompBuilding caches initial ThingComp instance");
            mapIdxField.SetValue(clientBld, (sbyte)0);
            map.listerThings.Add(clientBld);
            map.listerBuildings.Add(clientBld);

            Assert(map.listerBuildings.allBuildingsNonColonist.Contains(clientBld) &&
                   !map.listerBuildings.allBuildingsColonist.Contains(clientBld),
                "73a-pre Unclaimed Building starts in allBuildingsNonColonist");

            // Host claims / inspects building -> Faction becomes playerFac and comp state updates
            var hostBld = new FakeCachedCompBuilding
            {
                def = bldDef,
                thingIDNumber = 73001,
                HitPoints = 180
            };
            hostBld.InitializeComps();
            hostBld.CachedComp!.FuelTicks = 777;
            factionField.SetValue(hostBld, playerFac);
            Assert(ThingScribeSerializer.TrySerializeThing(hostBld, out string claimedXml),
                "73a-ser Host serializes player-claimed Building");

            Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientBld, claimedXml, map),
                "73a TryRefreshThingInPlace succeeds on null -> Faction.OfPlayer transition");
            Assert(ReferenceEquals(clientBld.Faction, playerFac),
                $"73a-1 clientBld.Faction resolves to playerFac (actual={clientBld.Faction?.loadID})");
            Assert(!map.listerBuildings.allBuildingsNonColonist.Contains(clientBld) &&
                   map.listerBuildings.allBuildingsColonist.Contains(clientBld) &&
                   map.listerBuildings.AllBuildingsColonistOfClass<FakeCachedCompBuilding>().Contains(clientBld),
                "73a-2 Building migrates cleanly from allBuildingsNonColonist into allBuildingsColonist");

            // Seed playerFac repairables bucket directly (StatWorker is uninitialized in headless mode) to verify 73b DeSpawn cleanup under prevFaction
            var repDict = (Dictionary<Faction, List<Thing>>)typeof(ListerBuildingsRepairable)
                .GetField("repairables", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(map.listerBuildingsRepairable)!;
            var repSetDict = (Dictionary<Faction, HashSet<Thing>>)typeof(ListerBuildingsRepairable)
                .GetField("repairablesSet", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(map.listerBuildingsRepairable)!;
            repDict[playerFac] = new List<Thing> { clientBld };
            repSetDict[playerFac] = new HashSet<Thing> { clientBld };
            Assert(map.listerBuildingsRepairable.Contains(playerFac, clientBld),
                "73a-3 Building seeded in playerFac listerBuildingsRepairable");

            // 73c: Cached ThingComp field on Building subclass must point to live new comp, NOT dead old comp
            var liveCompAfterClaim = clientBld.GetComp<DummyProcessorLikeComp>();
            Assert(liveCompAfterClaim != null &&
                   !ReferenceEquals(liveCompAfterClaim, initialCachedComp) &&
                   ReferenceEquals(clientBld.CachedComp, liveCompAfterClaim) &&
                   clientBld.CachedComp!.FuelTicks == 777,
                "73c Cached ThingComp field on Building subclass is rebound from torn-down old comp to live deserialized comp");

            // 73b: Transition Faction.OfPlayer -> otherFac cleans player repairables & colonist list without leaking
            typeof(Thing).GetField("cachedMaxHitPoints", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(hostBld, 300);
            factionField.SetValue(hostBld, otherFac);
            Assert(ThingScribeSerializer.TrySerializeThing(hostBld, out string nonPlayerXml),
                "73b-ser Host serializes non-player Building");
            typeof(Thing).GetField("cachedMaxHitPoints", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(clientBld, 300);
            Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientBld, nonPlayerXml, map),
                "73b TryRefreshThingInPlace succeeds on Faction.OfPlayer -> otherFac transition");
            Assert(ReferenceEquals(clientBld.Faction, otherFac) &&
                   !map.listerBuildings.allBuildingsColonist.Contains(clientBld) &&
                   map.listerBuildings.allBuildingsNonColonist.Contains(clientBld) &&
                   !map.listerBuildingsRepairable.Contains(playerFac, clientBld),
                "73b Building migrates back to allBuildingsNonColonist and removes stale entry from previous faction repairables");

            // 73d: RefreshMapGravshipFacilities resets paused-tick lastGotEnginesTick cache, dirties substructure & binds engine
            var ge = (Building_GravEngine)RuntimeHelpers.GetUninitializedObject(typeof(Building_GravEngine));
            ge.substructureDirty = false;
            typeof(Building_GravEngine).GetField("gravshipComponentsDirty", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(ge, false);
            map.listerBuildings.allBuildingsNonColonist.Add(ge);

            var consoleBld = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
            var cgf = new CompGravshipFacility { parent = consoleBld };
            typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(consoleBld, new List<ThingComp> { cgf });
            var lastGotTickField = typeof(CompGravshipFacility).GetField("lastGotEnginesTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            lastGotTickField.SetValue(cgf, 500);
            cgf.LinkedBuildings.Add(ge);
            map.listerBuildings.allBuildingsColonist.Add(consoleBld);

            ThingScribeSerializer.RefreshMapGravshipFacilities(map);
            Assert(ge.substructureDirty &&
                   Equals(lastGotTickField.GetValue(cgf), -1) &&
                   ReferenceEquals(cgf.engine, ge),
                "73d RefreshMapGravshipFacilities dirties non-colonist/colonist GravEngine, resets lastGotEnginesTick=-1, and binds engine");

            // 73e: MirrorSyncPatches in built RimCoop.dll declares Thing_SetFaction_Postfix and resolves Thing.SetFaction / SetFactionDirect
            var setFacTarget = typeof(Thing).GetMethod(nameof(Thing.SetFaction), BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Faction), typeof(Pawn) }, null);
            var setFacDirectTarget = typeof(Thing).GetMethod(nameof(Thing.SetFactionDirect), BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Faction) }, null);
            string builtDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\1.7\Assemblies\RimCoop.dll"));
            var rimCoopAsm = File.Exists(builtDll) ? Assembly.LoadFrom(builtDll) : null;
            var setFacHook = rimCoopAsm?.GetType("RimCoop.Sync.MirrorSyncPatches")?.GetMethod("Thing_SetFaction_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(setFacTarget != null && setFacDirectTarget != null && setFacHook != null,
                "73e MirrorSyncPatches resolves Thing.SetFaction, Thing.SetFactionDirect, and Thing_SetFaction_Postfix");
        }
        finally
        {
            Current.Game = prevGame;
        }
    }

    // 74. ARCH-P0 KeepComps eligibility & Building_Door ticksSinceOpen preservation across spawned refresh
    {
        var compListDef = new ThingDef
        {
            defName = "TestKeepCompsBuilding",
            thingClass = typeof(Building),
            category = ThingCategory.Building,
            comps = new List<CompProperties>
            {
                new() { compClass = typeof(DummyProcessorLikeComp) },
                new() { compClass = typeof(DummySiblingComp) }
            }
        };
        var matchingBld = new Building { def = compListDef, thingIDNumber = 74001 };
        matchingBld.InitializeComps();
        Assert(ThingScribeSerializer.CanKeepCompsInPlace(matchingBld),
            "74a CanKeepCompsInPlace returns true when live AllComps match def.comps 1:1");

        var extraCompBld = new Building { def = compListDef, thingIDNumber = 74002 };
        extraCompBld.InitializeComps();
        extraCompBld.AllComps.Add(new DummySiblingComp { parent = extraCompBld });
        Assert(!ThingScribeSerializer.CanKeepCompsInPlace(extraCompBld),
            "74b CanKeepCompsInPlace returns false when dynamic extra ThingComp mismatches def.comps count");
        Assert(ThingScribeSerializer.ThingWithComps_InitializeComps_Prefix(matchingBld),
            "74c ThingWithComps_InitializeComps_Prefix allows normal InitializeComps outside KeepComps scope");

        // 74d: Spawned Building_Door preserves local ticksSinceOpen across open/close refresh so ClientVisualTicker interpolates smoothly
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = 74;
        var prevGame = Current.Game;
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
        Current.Game = game;
        var prevDoorSpeed = StatDefOf.DoorOpenSpeed;
        try
        {
            StatDefOf.DoorOpenSpeed = new StatDef { defName = "DoorOpenSpeed", defaultBaseValue = 1f, workerClass = typeof(ConstantOneStatWorker) };
            var doorDef = DefDatabase<ThingDef>.GetNamedSilentFail("TestSlidingDoor");
            if (doorDef == null)
            {
                doorDef = new ThingDef
                {
                    defName = "TestSlidingDoor",
                    thingClass = typeof(Building_Door),
                    category = ThingCategory.Building,
                    drawerType = DrawerType.RealtimeOnly,
                    useHitPoints = false,
                    building = new BuildingProperties
                    {
                        unpoweredDoorOpenSpeedFactor = 1f,
                        poweredDoorOpenSpeedFactor = 1f
                    }
                };
                DefDatabase<ThingDef>.Add(doorDef);
            }

            var openField = typeof(Building_Door).GetField("openInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var ticksSinceField = typeof(Building_Door).GetField("ticksSinceOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var mapIdxField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var hostDoor = new Building_Door { def = doorDef, thingIDNumber = 74010 };
            openField.SetValue(hostDoor, true);
            Assert(ThingScribeSerializer.TrySerializeThing(hostDoor, out string openDoorXml),
                "74d-1 Host serializes opened Building_Door");

            var clientDoor = new Building_Door { def = doorDef, thingIDNumber = 74010 };
            mapIdxField.SetValue(clientDoor, (sbyte)0);
            openField.SetValue(clientDoor, false);
            ticksSinceField.SetValue(clientDoor, 0);

            Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientDoor, openDoorXml, map),
                "74d-2 Client refreshes spawned Building_Door false -> true");
            Assert(clientDoor.Open && Equals(ticksSinceField.GetValue(clientDoor), 0),
                $"74d-3 Spawned Building_Door open refresh preserves ticksSinceOpen=0 for smooth slide-open (actual={ticksSinceField.GetValue(clientDoor)})");

            ticksSinceField.SetValue(clientDoor, 32);
            openField.SetValue(hostDoor, false);
            Assert(ThingScribeSerializer.TrySerializeThing(hostDoor, out string closedDoorXml),
                "74d-4 Host serializes closed Building_Door");
            Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientDoor, closedDoorXml, map),
                "74d-5 Client refreshes spawned Building_Door true -> false");
            Assert(!clientDoor.Open && Equals(ticksSinceField.GetValue(clientDoor), 32),
                $"74d-6 Spawned Building_Door close refresh preserves ticksSinceOpen=32 for smooth slide-close (actual={ticksSinceField.GetValue(clientDoor)})");
        }
        finally
        {
            StatDefOf.DoorOpenSpeed = prevDoorSpeed;
            Current.Game = prevGame;
        }
    }

    // 75. FIX-C11 & ARCH-P1 built RimCoop.dll verification (fuel consumption quantization, BroadcastCompSignal & Door hooks, ClientVisualTicker)
    {
        string builtDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\1.7\Assemblies\RimCoop.dll"));
        var rimCoopAsm = File.Exists(builtDll) ? Assembly.LoadFrom(builtDll) : null;
        var patchesType = rimCoopAsm?.GetType("RimCoop.Sync.MirrorSyncPatches");
        var shouldPubMethod = patchesType?.GetMethod("ShouldPublishFuelConsumptionDelta", BindingFlags.Static | BindingFlags.Public);
        Assert(shouldPubMethod != null, "75a MirrorSyncPatches exposes ShouldPublishFuelConsumptionDelta");

        bool InvokeFuelPred(float prev, float cur, float amt) =>
            (bool)shouldPubMethod!.Invoke(null, new object[] { prev, cur, amt })!;

        Assert(!InvokeFuelPred(19.99f, 19.98f, 0.01f),
            "75a-1 Sub-integer tick trickle within same integer bucket does not spam refresh");
        Assert(InvokeFuelPred(19.01f, 18.99f, 0.02f),
            "75a-2 Crossing integer fuel unit boundary triggers quantized refresh");
        Assert(InvokeFuelPred(20.0f, 19.2f, 0.8f),
            "75a-3 Discrete burst consumption (>= 0.5) triggers immediate refresh");
        Assert(InvokeFuelPred(0.004f, 0f, 0.004f),
            "75a-4 Reaching zero fuel triggers immediate refresh");

        var broadcastTarget = typeof(ThingWithComps).GetMethod(nameof(ThingWithComps.BroadcastCompSignal), BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string) }, null);
        var consumeTarget = typeof(CompRefuelable).GetMethod(nameof(CompRefuelable.ConsumeFuel), BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(float) }, null);
        var doorOpenTarget = typeof(Building_Door).GetMethod("DoorOpen", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
        var doorCloseTarget = typeof(Building_Door).GetMethod("DoorTryClose", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

        var broadcastHook = patchesType?.GetMethod("ThingWithComps_BroadcastCompSignal_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
        var consumeHook = patchesType?.GetMethod("CompRefuelable_ConsumeFuel_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
        var doorOpenHook = patchesType?.GetMethod("Building_Door_DoorOpen_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
        var doorCloseHook = patchesType?.GetMethod("Building_Door_DoorTryClose_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
        var visualTickerType = rimCoopAsm?.GetType("RimCoop.Sync.ClientVisualTicker");

        Assert(broadcastTarget != null && consumeTarget != null && doorOpenTarget != null && doorCloseTarget != null &&
               broadcastHook != null && consumeHook != null && doorOpenHook != null && doorCloseHook != null &&
               visualTickerType != null,
            "75b MirrorSyncPatches resolves BroadcastCompSignal, CompRefuelable.ConsumeFuel, Building_Door open/close hooks, and ClientVisualTicker");
    }

    // 76. FIX-C13: Corpse deserialization & in-place refresh with recently-despawned Client Pawn and embedded rimCoopInnerPawn fallback
    {
        var prevGame = Current.Game;
        var prevMaxHp = StatDefOf.MaxHitPoints;
        try
        {
            var maxHpStat = StatDefOf.MaxHitPoints ?? new StatDef { defName = "MaxHitPoints", workerClass = typeof(ConstantOneStatWorker), defaultBaseValue = 100f };
            maxHpStat.workerClass = typeof(ConstantOneStatWorker);
            StatDefOf.MaxHitPoints = maxHpStat;

            var corpseDef = new ThingDef
            {
                defName = "RimCoop_Corpse_76",
                thingClass = typeof(Corpse),
                category = ThingCategory.Item,
                selectable = true,
                comps = []
            };
            var pawnDef = new ThingDef
            {
                defName = "RimCoop_TestPawn_76",
                thingClass = typeof(FakeEmbeddedTestPawn),
                category = ThingCategory.Pawn,
                race = new RaceProperties { corpseDef = corpseDef },
                comps = []
            };
            var pawnKindDef = new PawnKindDef
            {
                defName = "RimCoop_TestPawnKind_76",
                race = pawnDef
            };
            DefDatabase<ThingDef>.Add(corpseDef);
            DefDatabase<ThingDef>.Add(pawnDef);
            DefDatabase<PawnKindDef>.Add(pawnKindDef);

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 76;
            map.listerThings = new ListerThings(ListerThingsUse.Global);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            game.currentMapIndex = 0;
            Current.Game = game;

            ThingScribeSerializer.ClearRecentlyDespawnedPawns();

            // 76a-d: Same-frame / prior-packet ThingDespawn(pawn) followed by ThingSpawnScribe(corpse) preserves live Client Pawn identity & prevents Corpse.Bugged
            var hostDeadPawn = new FakeEmbeddedTestPawn
            {
                def = pawnDef,
                kindDef = pawnKindDef,
                thingIDNumber = 76901
            };
            hostDeadPawn.health = new Pawn_HealthTracker(hostDeadPawn);
            hostDeadPawn.health.SetDead();

            var hostCorpse = new Corpse
            {
                def = corpseDef,
                thingIDNumber = 76902
            };
            hostCorpse.InnerPawn = hostDeadPawn;
            Assert(!hostCorpse.Bugged, "76a Host Corpse with InnerPawn is not Bugged");
            Assert(ThingScribeSerializer.TrySerializeThing(hostCorpse, out string corpseXml) &&
                   corpseXml.Contains("<rimCoopInnerPawn"),
                "76a-2 TrySerializeThing embeds rimCoopInnerPawn fallback alongside Corpse");

            // Client pawn was still alive when ApplyThingDespawn removed it from map.listerThings right before ApplyThingSpawn(corpse)
            var clientLivePawn = new FakeEmbeddedTestPawn
            {
                def = pawnDef,
                kindDef = pawnKindDef,
                thingIDNumber = 76901
            };
            clientLivePawn.health = new Pawn_HealthTracker(clientLivePawn);
            Assert(!clientLivePawn.Dead, "76b-pre Client Pawn starts alive at moment of ThingDespawn");
            ThingScribeSerializer.RememberRecentlyDespawnedPawn(clientLivePawn);

            Assert(ThingScribeSerializer.TryDeserializeThing(corpseXml, map, out Thing? deserializedThing) &&
                   deserializedThing is Corpse clientCorpse,
                "76b Client deserializes Corpse after Pawn despawn");
            var resolvedClientCorpse = (Corpse)deserializedThing!;
            Assert(!resolvedClientCorpse.Bugged && ReferenceEquals(resolvedClientCorpse.InnerPawn, clientLivePawn),
                "76c Client Corpse is NOT Bugged and preserves exact existing Client Pawn object reference");
            Assert(clientLivePawn.Dead,
                "76c-2 Existing Client Pawn inside Corpse transitions cleanly to Dead health state");

            map.listerThings.Add(resolvedClientCorpse);
            Assert(ThingScribeSerializer.TryRefreshThingInPlace(resolvedClientCorpse, corpseXml, map) &&
                   !resolvedClientCorpse.Bugged &&
                   ReferenceEquals(resolvedClientCorpse.InnerPawn, clientLivePawn),
                "76d TryRefreshThingInPlace (InspectRefresh) on existing Corpse preserves InnerPawn without turning Bugged");
            map.listerThings.Remove(resolvedClientCorpse);

            // 76e-f: Never-seen off-map/pre-spawned Corpse (Pawn never existed on Client) reconstructs InnerPawn from embedded rimCoopInnerPawn
            ThingScribeSerializer.ClearRecentlyDespawnedPawns();
            var hostUnseenPawn = new FakeEmbeddedTestPawn
            {
                def = pawnDef,
                kindDef = pawnKindDef,
                thingIDNumber = 76999
            };
            hostUnseenPawn.health = new Pawn_HealthTracker(hostUnseenPawn);
            hostUnseenPawn.health.SetDead();

            var hostUnseenCorpse = new Corpse
            {
                def = corpseDef,
                thingIDNumber = 77000
            };
            hostUnseenCorpse.InnerPawn = hostUnseenPawn;
            Assert(ThingScribeSerializer.TrySerializeThing(hostUnseenCorpse, out string unseenCorpseXml),
                "76e Host serializes unseen-pawn Corpse");

            bool ok76f = ThingScribeSerializer.TryDeserializeThing(unseenCorpseXml, map, out Thing? unseenDeserialized);
            var unseenCorpse = unseenDeserialized as Corpse;
            Assert(ok76f &&
                   unseenCorpse is { Bugged: false, InnerPawn: FakeEmbeddedTestPawn { thingIDNumber: 76999, Dead: true } },
                $"76f Client deserializes unseen-pawn Corpse via embedded rimCoopInnerPawn (ok={ok76f}, bugged={unseenCorpse?.Bugged}, innerType={unseenCorpse?.InnerPawn?.GetType().Name}, id={unseenCorpse?.InnerPawn?.thingIDNumber}, dead={unseenCorpse?.InnerPawn?.Dead}, xml={unseenCorpseXml})");
        }
        finally
        {
            ThingScribeSerializer.ClearRecentlyDespawnedPawns();
            StatDefOf.MaxHitPoints = prevMaxHp;
            Current.Game = prevGame;
        }
    }

    // 77. FIX-C14: Pawn faction recruitment/transition migrates MapPawns registries in place, preserves pose, and immediately invalidates MainButtonWorker_ToggleMechTab 180-tick cache
    {
        var prevGame = Current.Game;
        var prevRoot = Current.Root;
        var biotechField = typeof(ModsConfig).GetField("biotechActive", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool prevBiotech = (bool)biotechField.GetValue(null)!;
        var mainThreadIdField = typeof(UnityData).GetField("mainThreadId", BindingFlags.Static | BindingFlags.NonPublic)!;
        typeof(UnityDataInitializer).GetField("initializing", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(null, true);
        int prevMainThreadId = (int)mainThreadIdField.GetValue(null)!;
        try
        {
            mainThreadIdField.SetValue(null, Environment.CurrentManagedThreadId);
            var rootPlay = (Root_Play)RuntimeHelpers.GetUninitializedObject(typeof(Root_Play));
            var uiRootPlay = (UIRoot_Play)RuntimeHelpers.GetUninitializedObject(typeof(UIRoot_Play));
            uiRootPlay.mapUI = (MapInterface)RuntimeHelpers.GetUninitializedObject(typeof(MapInterface));
            rootPlay.uiRoot = uiRootPlay;
            typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, rootPlay);
            biotechField.SetValue(null, true);

            var mechFlesh = FleshTypeDefOf.Mechanoid ?? new FleshTypeDef { defName = "Mechanoid" };
            FleshTypeDefOf.Mechanoid = mechFlesh;

            var raceProps = new RaceProperties { intelligence = Intelligence.ToolUser };
            typeof(RaceProperties).GetField("fleshType", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(raceProps, mechFlesh);

            var mechPawnDef = new ThingDef
            {
                defName = "RimCoop_MilianLikeMech_77",
                thingClass = typeof(FakeAllegianceTestPawn),
                category = ThingCategory.Pawn,
                race = raceProps,
                comps = []
            };
            var mechKindDef = new PawnKindDef
            {
                defName = "RimCoop_MilianLikeKind_77",
                race = mechPawnDef
            };
            DefDatabase<ThingDef>.Add(mechPawnDef);
            DefDatabase<PawnKindDef>.Add(mechKindDef);

            var playerFacDef = new FactionDef { defName = "RimCoop_PlayerColony_77", isPlayer = true };
            var hostileFacDef = new FactionDef { defName = "RimCoop_HostileMech_77", isPlayer = false };
            var playerFac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            playerFac.def = playerFacDef;
            playerFac.loadID = 7701;
            var hostileFac = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            hostileFac.def = hostileFacDef;
            hostileFac.loadID = 7702;

            var factionManager = new FactionManager();
            var allFactionsField = typeof(FactionManager).GetField("allFactions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            allFactionsField.SetValue(factionManager, new List<Faction> { playerFac, hostileFac });
            typeof(FactionManager).GetField("ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(factionManager, playerFac);

            var world = (RimWorld.Planet.World)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.World));
            world.factionManager = factionManager;
            var worldUi = (WorldInterface)RuntimeHelpers.GetUninitializedObject(typeof(WorldInterface));
            worldUi.routePlanner = (RimWorld.Planet.WorldRoutePlanner)RuntimeHelpers.GetUninitializedObject(typeof(RimWorld.Planet.WorldRoutePlanner));
            worldUi.tilePicker = (TilePicker)RuntimeHelpers.GetUninitializedObject(typeof(TilePicker));
            world.UI = worldUi;

            var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            map.uniqueID = 77;
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            map.passingShipManager = new PassingShipManager(map);
            map.components = new List<MapComponent>();
            map.mapPawns = new MapPawns(map);

            var tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
            typeof(TickManager).GetField("ticksGameInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(tickManager, 5000);

            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, new List<Map> { map });
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game, world);
            game.tickManager = tickManager;
            game.currentMapIndex = 0;
            Current.Game = game;

            var mapIndexField = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var posField = typeof(Thing).GetField("positionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var rotField = typeof(Thing).GetField("rotationInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var facField = typeof(Thing).GetField("factionInt", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var hostMech = new FakeAllegianceTestPawn
            {
                def = mechPawnDef,
                kindDef = mechKindDef,
                thingIDNumber = 77120
            };
            hostMech.health = new Pawn_HealthTracker(hostMech);
            hostMech.mindState = new Pawn_MindState(hostMech);
            facField.SetValue(hostMech, playerFac);

            var clientMech = new FakeAllegianceTestPawn
            {
                def = mechPawnDef,
                kindDef = mechKindDef,
                thingIDNumber = 77120
            };
            clientMech.health = new Pawn_HealthTracker(clientMech);
            clientMech.mindState = new Pawn_MindState(clientMech);
            facField.SetValue(clientMech, hostileFac);
            mapIndexField.SetValue(clientMech, (sbyte)0);
            posField.SetValue(clientMech, new IntVec3(42, 0, 58));
            rotField.SetValue(clientMech, Rot4.East);
            map.listerThings.Add(clientMech);
            map.mapPawns.RegisterPawn(clientMech);

            var mechTabDef = new MainButtonDef
            {
                defName = "RimCoop_Mechs_77",
                workerClass = typeof(MainButtonWorker_ToggleMechTab)
            };
            DefDatabase<MainButtonDef>.Add(mechTabDef);
            var mechWorker = (MainButtonWorker_ToggleMechTab)mechTabDef.Worker;

            Assert(map.mapPawns.SpawnedPawnsInFaction(hostileFac).Contains(clientMech) &&
                   !map.mapPawns.SpawnedPawnsInFaction(playerFac).Contains(clientMech) &&
                   !map.mapPawns.SpawnedColonyMechs.Contains(clientMech),
                "77a Hostile mech initially registered only under hostileFac in Client MapPawns");
            Assert(mechWorker.Disabled && !mechWorker.Visible,
                "77b MainButtonWorker_ToggleMechTab initially caches Disabled=true at tick 5000 before recruitment");

            Assert(ThingScribeSerializer.TrySerializeThing(hostMech, out string recruitedPawnXml),
                "77c Host serializes recruited player-faction mech");

            // At exact same TicksGame=5000 (0 ticks elapsed / paused or < 180 ticks), apply allegiance refresh on Client
            Assert(ThingScribeSerializer.TryRefreshPawnAllegianceInPlace(clientMech, recruitedPawnXml, map),
                "77d TryRefreshPawnAllegianceInPlace succeeds on live spawned Client Pawn");

            Assert(ReferenceEquals(clientMech.Faction, playerFac) &&
                   clientMech.Position == new IntVec3(42, 0, 58) &&
                   clientMech.Rotation == Rot4.East,
                "77e Client Pawn updates Faction to playerFac while preserving exact Position and Rotation");
            Assert(!map.mapPawns.SpawnedPawnsInFaction(hostileFac).Contains(clientMech) &&
                   map.mapPawns.SpawnedPawnsInFaction(playerFac).Contains(clientMech) &&
                   map.mapPawns.SpawnedColonyMechs.Contains(clientMech),
                "77f Client MapPawns migrates mech from hostileFac into SpawnedPawnsInFaction(OfPlayer) and SpawnedColonyMechs (unlocking Milian_Config)");
            Assert(!mechWorker.Disabled && mechWorker.Visible,
                "77g MainButtonWorker_ToggleMechTab 180-tick cache invalidated immediately at same tick 5000 (Mechs tab Visible=true)");

            string builtDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\1.7\Assemblies\RimCoop.dll"));
            var rimCoopAsm = File.Exists(builtDll) ? Assembly.LoadFrom(builtDll) : null;
            var patchesType = rimCoopAsm?.GetType("RimCoop.Sync.MirrorSyncPatches");
            var guestHook = patchesType?.GetMethod("Pawn_GuestTracker_SetGuestStatus_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
            var relHook = patchesType?.GetMethod("Pawn_RelationsTracker_Mutated_Postfix", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(guestHook != null && relHook != null,
                "77h MirrorSyncPatches exposes Pawn_GuestTracker and Pawn_RelationsTracker Host refresh hooks");
        }
        finally
        {
            mainThreadIdField.SetValue(null, prevMainThreadId);
            biotechField.SetValue(null, prevBiotech);
            typeof(Current).GetField("rootInt", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, prevRoot);
            Current.Game = prevGame;
        }
    }

    // 78. FIX-C15: ReleasePooledWorldPaths prevents WorldPathPool leak across repeated WorldObjects refreshes
    //     for both vanilla Caravan_PathFollower.curPath and custom Mod WorldObject sub-pather WorldPath fields.
    {
        var prevGame78 = Current.Game;
        try
        {
            var game78 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var world78 = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
            world78.worldObjects = new WorldObjectsHolder();
            typeof(Game).GetField("worldInt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game78, world78);
            Current.Game = game78;

            var pool = new WorldPathPool();
            var poolPathsField = typeof(WorldPathPool).GetField("paths", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var caravanSpawnedIndexField = typeof(WorldObject).GetField("spawnedIndex", BindingFlags.Instance | BindingFlags.NonPublic);

            for (int cycle = 0; cycle < 10; cycle++)
            {
                var customCaravan = (FakeCustomPatherCaravan)RuntimeHelpers.GetUninitializedObject(typeof(FakeCustomPatherCaravan));
                customCaravan.pather = new Caravan_PathFollower(customCaravan);
                caravanSpawnedIndexField?.SetValue(customCaravan, 0);

                var vanillaPath = pool.GetEmptyWorldPath();
                var customSubPath = pool.GetEmptyWorldPath();
                customCaravan.pather.curPath = vanillaPath;
                customCaravan.vehiclePather = new FakeSubVehiclePather { curPath = customSubPath };

                int released = ThingScribeSerializer.ReleasePooledWorldPathsFromObject(customCaravan);
                Assert(released == 2 && !vanillaPath.inUse && !customSubPath.inUse &&
                       customCaravan.pather.curPath == null && customCaravan.vehiclePather.curPath == null,
                    $"78a Cycle {cycle}: ReleasePooledWorldPathsFromObject releases both vanilla and custom sub-pather WorldPaths");
            }

            var pooledList = (System.Collections.ICollection)poolPathsField.GetValue(pool)!;
            Assert(pooledList.Count == 2,
                $"78b After 10 refresh cycles (20 paths acquired), WorldPathPool reuses the exact 2 slots without growing or leaking (actual={pooledList.Count})");
            Assert(ThingScribeSerializer.ReleasePooledWorldPathsFromObject(null) == 0,
                "78c ReleasePooledWorldPathsFromObject handles null safely");
        }
        finally
        {
            Current.Game = prevGame78;
        }
    }

    // 79-82. Batch 4.3 runtime hooks via compiled RimCoop.dll
    {
        string builtDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\1.7\Assemblies\RimCoop.dll"));
        var rimCoopAsm = File.Exists(builtDll) ? Assembly.LoadFrom(builtDll) : null;
        Assert(rimCoopAsm != null, "79pre Loaded built RimCoop.dll for Sync integration checks");

        var worldEventType = rimCoopAsm!.GetType("RimCoop.Sync.WorldEventSync")!;
        var hostPubType = rimCoopAsm.GetType("RimCoop.Sync.HostSyncPublisher")!;
        var clientAppType = rimCoopAsm.GetType("RimCoop.Sync.ClientSyncApplier")!;
        var patchesType = rimCoopAsm.GetType("RimCoop.Sync.MirrorSyncPatches")!;

        const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // 79. WorldEventSync lossless Letter Scribe round-trip, corrupt fallback guard & dead hook removal
        string letterPrefix = (string)worldEventType.GetField("ScribedLetterPrefix", AnyStatic)!.GetValue(null)!;
        var buildLetterPayload = worldEventType.GetMethod("BuildLetterPayloadText", AnyStatic)!;
        var tryDeserLetter = worldEventType.GetMethod("TryDeserializeScribedLetter", AnyStatic)!;

        var srcLetter = new FakeCustomLetter
        {
            ID = 8123,
            CustomBadge = "VFE-Signal-Alpha",
            BonusCharge = 42
        };

        string letterPayload = (string)buildLetterPayload.Invoke(null, [srcLetter])!;
        Assert(letterPayload.StartsWith(letterPrefix, StringComparison.Ordinal),
            "79a WorldEventSync.BuildLetterPayloadText emits SCRIBE: payload for serializable custom Letter");

        object?[] deserArgs = [letterPayload, null, null];
        bool deserOk = (bool)tryDeserLetter.Invoke(null, deserArgs)!;
        Assert(deserOk &&
               deserArgs[2] is FakeCustomLetter parsedCustom &&
               parsedCustom.ID == 8123 &&
               parsedCustom.CustomBadge == "VFE-Signal-Alpha" &&
               parsedCustom.BonusCharge == 42,
            "79b WorldEventSync.TryDeserializeScribedLetter restores custom Letter fields accurately");

        object?[] badArgs = [letterPrefix + "<bad><unclosed", null, null];
        bool badOk = (bool)tryDeserLetter.Invoke(null, badArgs)!;
        Assert(!badOk && badArgs[2] == null,
            "79c WorldEventSync.TryDeserializeScribedLetter rejects corrupt XML cleanly without throwing");

        var deadDismiss = worldEventType.GetMethod("Quest_Dismiss_Prefix", AnyStatic);
        Assert(deadDismiss == null,
            "79d Dead Quest_Dismiss_Prefix method is removed from WorldEventSync");

        // 80. ModComponents per-component DIFF: delta encoding & live merge
        string diffPrefix = (string)hostPubType.GetField("ModComponentDiffPrefix", AnyStatic)!.GetValue(null)!;
        var tryEncodeDelta = hostPubType.GetMethod("TryEncodeModComponentDelta", AnyStatic)!;
        var tryResolveDelta = clientAppType.GetMethod("TryResolveIncomingModComponentXml", AnyStatic)!;

        var mcHostComp = new DummyExposable { Count = 10, Label = "stable-sector-alpha-0123456789" };
        Assert(ThingScribeSerializer.TrySerializeExposable(mcHostComp, out string mcBaselineXml),
            "80a Baseline mod component serialized");

        object?[] unchArgs = [mcBaselineXml, mcBaselineXml, false, null];
        Assert(!(bool)tryEncodeDelta.Invoke(null, unchArgs)!,
            "80b Unchanged mod component is skipped when forceFull=false");

        mcHostComp.Count = 77;
        Assert(ThingScribeSerializer.TrySerializeExposable(mcHostComp, out string mcUpdatedXml),
            "80c Updated mod component serialized");

        object?[] deltaArgs = [mcBaselineXml, mcUpdatedXml, false, null];
        bool deltaOk = (bool)tryEncodeDelta.Invoke(null, deltaArgs)!;
        string wireDelta = deltaArgs[3] as string ?? string.Empty;
        Assert(deltaOk &&
               wireDelta.StartsWith(diffPrefix, StringComparison.Ordinal) &&
               wireDelta.Length < mcUpdatedXml.Length,
            "80d Changed mod component emits smaller DIFF: payload");

        object?[] forcedArgs = [mcBaselineXml, mcUpdatedXml, true, null];
        bool forcedOk = (bool)tryEncodeDelta.Invoke(null, forcedArgs)!;
        Assert(forcedOk && string.Equals(forcedArgs[3] as string, mcUpdatedXml, StringComparison.Ordinal),
            "80e forceFull=true emits full XML payload");

        var mcClientComp = new DummyExposable { Count = 10, Label = "stable-sector-alpha-0123456789" };
        object?[] resolveArgs = [mcClientComp, wireDelta, null];
        bool resolveOk = (bool)tryResolveDelta.Invoke(null, resolveArgs)!;
        string mcMergedXml = resolveArgs[2] as string ?? string.Empty;
        Assert(resolveOk &&
               ThingScribeSerializer.TryRefreshExposableInPlace(mcClientComp, mcMergedXml, null) &&
               mcClientComp.Count == 77 &&
               mcClientComp.Label == "stable-sector-alpha-0123456789",
            "80f ClientSyncApplier.TryResolveIncomingModComponentXml merges DIFF: into live state accurately");

        object?[] badResolveArgs = [mcClientComp, diffPrefix + "<broken", null];
        Assert(!(bool)tryResolveDelta.Invoke(null, badResolveArgs)!,
            "80g ClientSyncApplier.TryResolveIncomingModComponentXml rejects malformed DIFF: payload");

        // 81. HostSyncPublisher budgeted dirty-hash scanner constants & candidate filter
        long cooldownMs = (long)hostPubType.GetField("DirtyScanCooldownMs", AnyStatic)!.GetValue(null)!;
        double budgetMs = (double)hostPubType.GetField("DirtyScanBudgetMs", AnyStatic)!.GetValue(null)!;
        int maxPerFrame = (int)hostPubType.GetField("DirtyScanMaxEntitiesPerFrame", AnyStatic)!.GetValue(null)!;
        Assert(cooldownMs == 750 && budgetMs <= 1.0 && maxPerFrame == 12,
            "81a Dirty-hash scanner stays strictly budgeted (<=1.0ms, <=12/frame, 750ms cooldown)");

        var prevGame81 = Current.Game;
        try
        {
            var game81 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var dummyMap81 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            typeof(Game).GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(game81, new List<Map> { dummyMap81 });
            Current.Game = game81;

            var isCandidate = hostPubType.GetMethod("IsDirtyScanCandidate", AnyStatic)!;
            var mapIdxField81 = typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var unspawnedModBuilding = (FakeParentHolderThing)RuntimeHelpers.GetUninitializedObject(typeof(FakeParentHolderThing));
            unspawnedModBuilding.def = new ThingDef { defName = "TestModBench", category = ThingCategory.Building, useHitPoints = true };
            unspawnedModBuilding.thingIDNumber = 500;
            mapIdxField81.SetValue(unspawnedModBuilding, (sbyte)-1);
            Assert(!(bool)isCandidate.Invoke(null, [unspawnedModBuilding])!,
                "81b Unspawned mod Thing is ignored by dirty-hash scanner");

            mapIdxField81.SetValue(unspawnedModBuilding, (sbyte)0);
            Assert((bool)isCandidate.Invoke(null, [unspawnedModBuilding])!,
                "81c Spawned mod Thing subclass is accepted as dirty-hash scanner candidate");

            var spawnedModPawn = (FakeLifeStageSensitivePawn)RuntimeHelpers.GetUninitializedObject(typeof(FakeLifeStageSensitivePawn));
            spawnedModPawn.def = new ThingDef { defName = "TestModPawn", category = ThingCategory.Pawn };
            spawnedModPawn.thingIDNumber = 501;
            mapIdxField81.SetValue(spawnedModPawn, (sbyte)0);
            typeof(ThingWithComps).GetField("comps", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
                spawnedModPawn,
                new List<ThingComp> { new DummyProcessorLikeComp { parent = spawnedModPawn } });
            Assert(!(bool)isCandidate.Invoke(null, [spawnedModPawn])!,
                "81d Spawned Pawn with non-core ThingComps is excluded from dirty-hash scanner");
        }
        finally
        {
            Current.Game = prevGame81;
        }

        // 85. Live singleton IExposable reuse inside TryRefreshExposableInPlace (OberoniaAurea/PLAMilira singleton guard)
        {
            string harmonyDll = @"D:\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll";
            if (!File.Exists(harmonyDll))
                throw new FileNotFoundException("0Harmony.dll not found for singleton regression check", harmonyDll);
            var harmonyAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony")
                ?? Assembly.LoadFrom(harmonyDll);
            var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
            var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
            var tolerantType = rimCoopAsm.GetType("RimCoop.Mirror.TolerantMirrorScribePatches", throwOnError: true)!;
            var rimSerializerType = rimCoopAsm.GetType("RimCoop.Sync.ThingScribeSerializer", throwOnError: true)!;

            var tryResolveSingleton = rimSerializerType.GetMethod("TryResolveLiveSingletonExposable", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
            var rimTrySerialize = rimSerializerType.GetMethod("TrySerializeExposable", BindingFlags.Public | BindingFlags.Static)!;
            var rimTryRefresh = rimSerializerType.GetMethod("TryRefreshExposableInPlace", BindingFlags.Public | BindingFlags.Static)!;
            var createInstTarget = typeof(ScribeExtractor).GetMethod("CreateInstance", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type), typeof(object[]) }, null)!;
            var createInstPrefix = tolerantType.GetMethod("ScribeExtractor_CreateInstance_Prefix", BindingFlags.NonPublic | BindingFlags.Static)!;

            string hId = $"RimCoop.Sync.SingletonTest.{Guid.NewGuid():N}";
            object harmony = Activator.CreateInstance(harmonyType, hId)!;
            var patchM = harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!;
            var unpatchM = harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!;

            FakeSingletonSubHandler.Reset();
            try
            {
                object?[] nullArgs = [typeof(FakeSingletonSubHandler), null, null];
                Assert(!(bool)tryResolveSingleton.Invoke(null, nullArgs)!,
                    "85a TryResolveLiveSingletonExposable returns false when Instance is null");

                var liveSingleton = new FakeSingletonSubHandler { Score = 10, Tag = "client-initial" };
                object?[] liveArgs = [typeof(FakeSingletonSubHandler), null, null];
                Assert((bool)tryResolveSingleton.Invoke(null, liveArgs)! && ReferenceEquals(liveArgs[2], liveSingleton),
                    "85b TryResolveLiveSingletonExposable resolves non-null singleton Instance");

                object?[] ctorArgs = [typeof(FakeSingletonSubHandler), new object[] { 1 }, null];
                Assert(!(bool)tryResolveSingleton.Invoke(null, ctorArgs)!,
                    "85c TryResolveLiveSingletonExposable skips types called with constructor arguments");

                object?[] thingArgs = [typeof(FakeParentHolderThing), null, null];
                Assert(!(bool)tryResolveSingleton.Invoke(null, thingArgs)!,
                    "85d TryResolveLiveSingletonExposable ignores Thing subclasses");

                var hmPrefix = Activator.CreateInstance(harmonyMethodType, createInstPrefix)!;
                harmonyMethodType.GetField("priority", BindingFlags.Public | BindingFlags.Instance)!.SetValue(hmPrefix, 800);
                patchM.Invoke(harmony, new object?[] { createInstTarget, hmPrefix, null, null, null });

                var hostSub = (FakeSingletonSubHandler)RuntimeHelpers.GetUninitializedObject(typeof(FakeSingletonSubHandler));
                hostSub.Score = 99;
                hostSub.Tag = "host-updated";
                var hostParent = new FakeSingletonParentExposable { Handler = hostSub, ForceSkipSetOnLoad = true };

                object?[] serArgs = [new FakeSingletonParentExposable { Handler = hostParent.Handler }, null];
                bool serOk = (bool)rimTrySerialize.Invoke(null, serArgs)!;
                string parentXml = serArgs[1] as string ?? string.Empty;
                Assert(serOk && parentXml.Contains("<score>99</score>", StringComparison.Ordinal),
                    "85e Host parent exposable with singleton sub-object serialized");

                var clientParent = new FakeSingletonParentExposable { Handler = liveSingleton };
                object?[] refArgs = [clientParent, parentXml, null];
                bool refreshOk = (bool)rimTryRefresh.Invoke(null, refArgs)!;
                Assert(refreshOk &&
                       ReferenceEquals(clientParent.Handler, liveSingleton) &&
                       ReferenceEquals(FakeSingletonSubHandler.Instance, liveSingleton) &&
                       liveSingleton.Score == 99 &&
                       liveSingleton.Tag == "host-updated",
                    "85f TryRefreshExposableInPlace reuses live singleton via ScribeExtractor.CreateInstance Prefix without throwing constructor error");
            }
            finally
            {
                unpatchM.Invoke(harmony, new object?[] { hId });
                FakeSingletonSubHandler.Reset();
            }
        }

        // 82. MirrorSyncPatches SnowGrid/FogGrid.Refog/Messages/SoundStarter thresholds, throttling & patch hooks
        var shouldSnow = patchesType.GetMethod("ShouldPublishSnowDelta", AnyStatic)!;
        Assert(!(bool)shouldSnow.Invoke(null, [0.50f, 0.51f])! &&
               (bool)shouldSnow.Invoke(null, [0.50f, 0.56f])! &&
               (bool)shouldSnow.Invoke(null, [0.02f, 0.0f])! &&
               (bool)shouldSnow.Invoke(null, [0.0f, 0.01f])!,
            "82a ShouldPublishSnowDelta filters micro-melt jitter while capturing boundary transitions");

        patchesType.GetMethod("ClearMapSoundThrottle", AnyStatic)!.Invoke(null, null);
        var shouldSound = patchesType.GetMethod("ShouldPublishMapSound", AnyStatic)!;
        Assert((bool)shouldSound.Invoke(null, ["Gunshot_Shot", 10, 20, 1000L])! &&
               !(bool)shouldSound.Invoke(null, ["Gunshot_Shot", 10, 20, 1050L])! &&
               (bool)shouldSound.Invoke(null, ["Gunshot_Shot", 10, 20, 1100L])! &&
               (bool)shouldSound.Invoke(null, ["Gunshot_Shot", 11, 20, 1050L])!,
            "82b ShouldPublishMapSound enforces per-(def,cell) 100ms throttle window");

        Assert(patchesType.GetMethod("SnowGrid_CheckVisualOrPathCostChange_Postfix", AnyStatic) != null &&
               patchesType.GetMethod("FogGrid_Refog_Postfix", AnyStatic) != null &&
               patchesType.GetMethod("Messages_Message_Postfix", AnyStatic) != null &&
               patchesType.GetMethod("SoundStarter_PlayOneShot_Postfix", AnyStatic) != null,
            "82c MirrorSyncPatches exposes SnowGrid, FogGrid.Refog, Messages.Message and SoundStarter.PlayOneShot hooks");

        // 83. FIX-C16: TryRefreshThingInPlace & TryDeserializeThing guard ProgramState.MapInitializing and warm up held/standalone Pawn life stages
        const System.Reflection.BindingFlags AnyInstance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        ProgramState prevState83 = Current.ProgramState;
        Game? prevGame83 = Current.Game;
        try
        {
            var game83 = (Game)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var world83 = (World)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(World));
            var facMgr83 = new FactionManager();
            var playerFacDef83 = new FactionDef { defName = "RimCoop_PlayerFac_83", isPlayer = true };
            var playerFac83 = (Faction)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Faction));
            playerFac83.def = playerFacDef83;
            playerFac83.loadID = 8301;
            ((List<Faction>)typeof(FactionManager).GetField("allFactions", AnyInstance)!.GetValue(facMgr83)!).Add(playerFac83);
            world83.factionManager = facMgr83;
            typeof(Game).GetField("worldInt", AnyInstance)!.SetValue(game83, world83);
            Current.Game = game83;

            var adultStageDef83 = new LifeStageDef
            {
                defName = "RimCoop_AdultStage_83",
                workerClass = typeof(LifeStageWorker_HumanlikeAdult),
                developmentalStage = DevelopmentalStage.Adult,
            };
            var pawnDef83 = new ThingDef
            {
                defName = "RimCoop_ColonistPawn_83",
                thingClass = typeof(FakeLifeStageSensitivePawn),
                category = ThingCategory.Pawn,
                race = new RaceProperties
                {
                    intelligence = Intelligence.Humanlike,
                    lifeStageAges =
                    [
                        new LifeStageAge { def = adultStageDef83, minAge = 0f },
                    ],
                },
            };
            var pawnKind83 = new PawnKindDef
            {
                defName = "RimCoop_ColonistKind_83",
                race = pawnDef83,
            };
            var holderDef83 = new ThingDef
            {
                defName = "RimCoop_AeroHolder_83",
                thingClass = typeof(FakeTransporterHolderBuilding),
                category = ThingCategory.Building,
                useHitPoints = true,
            };
            if (DefDatabase<PawnCapacityDef>.DefCount == 0)
            {
                DefDatabase<PawnCapacityDef>.Add(new PawnCapacityDef { defName = "RimCoop_TestCap_83" });
            }
            if (DefDatabase<ThingDef>.GetNamedSilentFail(pawnDef83.defName) == null)
                DefDatabase<ThingDef>.Add(pawnDef83);
            if (DefDatabase<PawnKindDef>.GetNamedSilentFail(pawnKind83.defName) == null)
                DefDatabase<PawnKindDef>.Add(pawnKind83);
            if (DefDatabase<ThingDef>.GetNamedSilentFail(holderDef83.defName) == null)
                DefDatabase<ThingDef>.Add(holderDef83);

            var thingFacField83 = typeof(Thing).GetField("factionInt", AnyInstance)!;
            var cachedStageField83 = typeof(Pawn_AgeTracker).GetField("cachedLifeStageIndex", AnyInstance)!;

            var hostPilot = new FakeLifeStageSensitivePawn
            {
                def = pawnDef83,
                kindDef = pawnKind83,
                thingIDNumber = 83100,
                stackCount = 1,
                QueryLifeStageDuringPostLoad = true,
            };
            thingFacField83.SetValue(hostPilot, playerFac83);
            hostPilot.ageTracker = new Pawn_AgeTracker(hostPilot);
            typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", AnyInstance)!.SetValue(hostPilot.ageTracker, 25L * 3600000L);
            typeof(Pawn_AgeTracker).GetField("growth", AnyInstance)!.SetValue(hostPilot.ageTracker, 1f);

            var hostHolder = new FakeTransporterHolderBuilding
            {
                def = holderDef83,
                thingIDNumber = 83200,
                stackCount = 1,
                HitPoints = 450,
            };
            thingFacField83.SetValue(hostHolder, playerFac83);
            ((List<FakeLifeStageSensitivePawn>)typeof(ThingOwner<FakeLifeStageSensitivePawn>).GetField("innerList", AnyInstance)!.GetValue(hostHolder.InnerContainer)!).Add(hostPilot);
            hostPilot.holdingOwner = hostHolder.InnerContainer;

            Assert(ThingScribeSerializer.TrySerializeThing(hostHolder, out string holderXml83) && !string.IsNullOrEmpty(holderXml83),
                "83a Host serializes IThingHolder building with boarded Humanlike colonist Pawn");

            var clientHolder = new FakeTransporterHolderBuilding
            {
                def = holderDef83,
                thingIDNumber = 83200,
                HitPoints = 400,
            };
            thingFacField83.SetValue(clientHolder, playerFac83);

            Current.ProgramState = ProgramState.Playing;
            bool refreshOk83 = ThingScribeSerializer.TryRefreshThingInPlace(clientHolder, holderXml83, targetMap: null);
            Assert(refreshOk83 && Current.ProgramState == ProgramState.Playing && clientHolder.InnerContainer.Count == 1,
                "83b TryRefreshThingInPlace succeeds on boarded Humanlike colonist without LifeStageWorker_HumanlikeAdult NRE and restores ProgramState.Playing");

            var boardedClientPilot = clientHolder.InnerContainer[0];
            Assert(!boardedClientPilot.PostLoadThrew &&
                   (int)cachedStageField83.GetValue(boardedClientPilot.ageTracker)! == 0 &&
                   boardedClientPilot.ageTracker.CurLifeStageIndex == 0,
                $"83c Boarded colonist Pawn has cachedLifeStageIndex warmed up cleanly (>= 0) with zero PostLoadInit exception (threw={boardedClientPilot.PostLoadThrew}, cached={cachedStageField83.GetValue(boardedClientPilot.ageTracker)}, err={boardedClientPilot.PostLoadErr})");

            var standaloneHostPawn = new FakeLifeStageSensitivePawn
            {
                def = pawnDef83,
                kindDef = pawnKind83,
                thingIDNumber = 83101,
                stackCount = 1,
                QueryLifeStageDuringPostLoad = false,
            };
            thingFacField83.SetValue(standaloneHostPawn, playerFac83);
            standaloneHostPawn.ageTracker = new Pawn_AgeTracker(standaloneHostPawn);
            typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", AnyInstance)!.SetValue(standaloneHostPawn.ageTracker, 25L * 3600000L);
            typeof(Pawn_AgeTracker).GetField("growth", AnyInstance)!.SetValue(standaloneHostPawn.ageTracker, 1f);

            Assert(ThingScribeSerializer.TrySerializeThing(standaloneHostPawn, out string standaloneXml83) &&
                   ThingScribeSerializer.TryDeserializeThing(standaloneXml83, targetMap: null, out Thing? loadedPawnThing83) &&
                   loadedPawnThing83 is FakeLifeStageSensitivePawn loadedClientPawn83 &&
                   Current.ProgramState == ProgramState.Playing &&
                   (int)cachedStageField83.GetValue(loadedClientPawn83.ageTracker)! == 0 &&
                   loadedClientPawn83.ageTracker.CurLifeStageIndex == 0,
                "83d TryDeserializeThing warms up standalone colonist Pawn cachedLifeStageIndex before returning to ProgramState.Playing");
        }
        finally
        {
            Current.ProgramState = prevState83;
            Current.Game = prevGame83;
        }
    }
}

// 84. SYNC-P0b: LookMode.Deep omits duplicate <rimCoopInnerPawn> AND TryRefreshThingInPlace preserves
//     exact C# object reference identity of container-held & recently-despawned Pawns across repeated refreshes
{
    const System.Reflection.BindingFlags AnyInstance =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
    var prevGame84 = Current.Game;
    var prevState84 = Current.ProgramState;
    var holderDef84 = DefDatabase<ThingDef>.GetNamedSilentFail("RimCoop_AeroHolder_83");
    var pawnDef84 = DefDatabase<ThingDef>.GetNamedSilentFail("RimCoop_ColonistPawn_83");
    var pawnKind84 = DefDatabase<PawnKindDef>.GetNamedSilentFail("RimCoop_ColonistKind_83");
    Assert(holderDef84 != null && pawnDef84 != null && pawnKind84 != null,
        "84a SYNC-P0b reuses Check 83 Humanlike + transporter holder fixtures");

    try
    {
        Current.ProgramState = ProgramState.Playing;
        var hostPod = new FakeTransporterHolderBuilding { def = holderDef84, thingIDNumber = 84001 };
        hostPod.HitPoints = 180;
        var hostBoardedPawn = new FakeLifeStageSensitivePawn
        {
            def = pawnDef84!,
            kindDef = pawnKind84!,
            thingIDNumber = 84100,
            stackCount = 1,
            QueryLifeStageDuringPostLoad = true
        };
        hostBoardedPawn.ageTracker = new Pawn_AgeTracker(hostBoardedPawn);
        typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", AnyInstance)!.SetValue(hostBoardedPawn.ageTracker, 24L * 3600000L);
        typeof(Pawn_AgeTracker).GetField("growth", AnyInstance)!.SetValue(hostBoardedPawn.ageTracker, 1f);
        ((List<FakeLifeStageSensitivePawn>)typeof(ThingOwner<FakeLifeStageSensitivePawn>).GetField("innerList", AnyInstance)!.GetValue(hostPod.InnerContainer)!).Add(hostBoardedPawn);
        hostBoardedPawn.holdingOwner = hostPod.InnerContainer;

        Assert(ThingScribeSerializer.TrySerializeThing(hostPod, out string podXml1) &&
               !podXml1.Contains("<rimCoopInnerPawn", StringComparison.Ordinal),
            "84b LookMode.Deep ThingOwner omits duplicate <rimCoopInnerPawn> XML payload");

        // Simulate colonist having just despawned on Mirror Client right before boarding the pod
        var clientLiveColonist = new FakeLifeStageSensitivePawn
        {
            def = pawnDef84!,
            kindDef = pawnKind84!,
            thingIDNumber = 84100,
            stackCount = 1,
            QueryLifeStageDuringPostLoad = true
        };
        clientLiveColonist.ageTracker = new Pawn_AgeTracker(clientLiveColonist);
        typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", AnyInstance)!.SetValue(clientLiveColonist.ageTracker, 24L * 3600000L);
        typeof(Pawn_AgeTracker).GetField("growth", AnyInstance)!.SetValue(clientLiveColonist.ageTracker, 1f);
        ThingScribeSerializer.RememberRecentlyDespawnedPawn(clientLiveColonist);

        var clientPod = new FakeTransporterHolderBuilding { def = holderDef84, thingIDNumber = 84001 };
        clientPod.HitPoints = 100;

        // Refresh #1 (from RecentlyDespawnedPawns -> pod InnerContainer)
        Assert(ThingScribeSerializer.TryRefreshThingInPlace(clientPod, podXml1, targetMap: null) &&
               clientPod.HitPoints == 180 &&
               clientPod.InnerContainer.Count == 1 &&
               ReferenceEquals(clientPod.InnerContainer[0], clientLiveColonist) &&
               ReferenceEquals(clientLiveColonist.holdingOwner, clientPod.InnerContainer),
            "84c First TryRefreshThingInPlace binds exact live RecentlyDespawnedPawn reference into ThingOwner without re-instantiating");

        // Refresh #2 & #3 (250ms inspect refresh loop while pod is selected)
        hostPod.HitPoints = 165;
        Assert(ThingScribeSerializer.TrySerializeThing(hostPod, out string podXml2) &&
               ThingScribeSerializer.TryRefreshThingInPlace(clientPod, podXml2, targetMap: null) &&
               clientPod.HitPoints == 165 &&
               clientPod.InnerContainer.Count == 1 &&
               ReferenceEquals(clientPod.InnerContainer[0], clientLiveColonist) &&
               ReferenceEquals(clientLiveColonist.holdingOwner, clientPod.InnerContainer),
            "84d Repeated TryRefreshThingInPlace preserves exact held Pawn object identity and updates holdingOwner");
    }
    finally
    {
        ThingScribeSerializer.ClearRecentlyDespawnedPawns();
        Current.ProgramState = prevState84;
        Current.Game = prevGame84;
    }
}

// 85. PLAY-04: KeepComps overlay refresh invokes both UpdateOverlays() and CompForbiddable-style UpdateOverlayHandle()
{
    var fakeForbidComp = new FakeForbiddableOverlayComp { Forbidden = true, OverlayShown = false };
    int invoked1 = ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(fakeForbidComp);
    Assert(invoked1 == 1 && fakeForbidComp.UpdateOverlayHandleCalls == 1 && fakeForbidComp.OverlayShown,
        "85a InvokeCompUpdateOverlaysIfPresent invokes private UpdateOverlayHandle() when forbidden turns true");

    fakeForbidComp.Forbidden = false;
    int invoked2 = ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(fakeForbidComp);
    Assert(invoked2 == 1 && fakeForbidComp.UpdateOverlayHandleCalls == 2 && !fakeForbidComp.OverlayShown,
        "85b InvokeCompUpdateOverlaysIfPresent clears stale red-X overlay when forbidden turns false");

    var dualComp = new FakeDualOverlayComp();
    int invokedDual = ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(dualComp);
    Assert(invokedDual == 2 && dualComp.UpdateOverlaysCalls == 1 && dualComp.UpdateOverlayHandleCalls == 1,
        "85c InvokeCompUpdateOverlaysIfPresent invokes both UpdateOverlays() and UpdateOverlayHandle()");

    var plainComp = new DummySiblingComp();
    Assert(ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(plainComp) == 0,
        "85d InvokeCompUpdateOverlaysIfPresent returns 0 for comps without overlay refresh methods");

    var realForbidComp = new CompForbiddable();
    long serFaultsBefore85e = SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch87");
    int realInvoked = ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(realForbidComp);
    Assert(realInvoked == 0 && SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch87") == serFaultsBefore85e,
        "85e InvokeCompUpdateOverlaysIfPresent guards detached RimWorld.CompForbiddable with 0 Catch87 faults");

    // 85f. R2-BUG-05: Spawned CompAutoPowered building WITHOUT CompFlickable returns 0 cleanly without Catch87 NRE
    var prevGame85 = Current.Game;
    var prevState85 = Current.ProgramState;
    try
    {
        const BindingFlags Any85 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var map85 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map85.uniqueID = 8501;
        map85.overlayDrawer = new OverlayDrawer();
        map85.gameConditionManager = new GameConditionManager(map85);
        var game85 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        typeof(Game).GetField("maps", Any85)!.SetValue(game85, new List<Map> { map85 });
        Current.Game = game85;
        Current.ProgramState = ProgramState.Playing;

        var lightDef85 = new ThingDef { defName = "RimCoop_TestAutoPoweredNoFlick_85", thingClass = typeof(Building), category = ThingCategory.Building };
        var lightBldg85 = (Building)RuntimeHelpers.GetUninitializedObject(typeof(Building));
        lightBldg85.def = lightDef85;
        typeof(Thing).GetField("mapIndexOrState", Any85)!.SetValue(lightBldg85, (sbyte)0);
        var autoPowered85 = new CompLightball { parent = lightBldg85, props = new CompProperties_Lightball() };
        typeof(ThingWithComps).GetField("comps", Any85)!.SetValue(lightBldg85, new List<ThingComp> { autoPowered85 });

        long serBefore85f = SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch87");
        int autoInvoked = ThingScribeSerializer.InvokeCompUpdateOverlaysIfPresent(autoPowered85);
        Assert(autoInvoked == 0 && SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch87") == serBefore85f,
            "85f InvokeCompUpdateOverlaysIfPresent skips CompAutoPowered without CompFlickable cleanly (0 Catch87 faults)");

        // 85g. R2-BUG-04: WarmUpDeserializedPawnLifeStages enforces internal ProgramState.MapInitializing when called during Playing
        var adultStageDef85 = new LifeStageDef
        {
            defName = "RimCoop_TestHumanlikeAdult_85",
            workerClass = typeof(LifeStageWorker_HumanlikeAdult),
            developmentalStage = DevelopmentalStage.Adult,
            visible = true
        };
        var pawnDef85 = new ThingDef
        {
            defName = "RimCoop_TestHumanPawn_85",
            thingClass = typeof(Pawn),
            category = ThingCategory.Pawn,
            race = new RaceProperties
            {
                intelligence = Intelligence.Humanlike,
                lifeStageAges = new List<LifeStageAge>
                {
                    new LifeStageAge { def = adultStageDef85, minAge = 0f }
                }
            }
        };
        var pawn85 = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pawn85.def = pawnDef85;
        var age85 = (Pawn_AgeTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_AgeTracker));
        typeof(Pawn_AgeTracker).GetField("pawn", Any85)!.SetValue(age85, pawn85);
        typeof(Pawn_AgeTracker).GetField("ageBiologicalTicksInt", Any85)!.SetValue(age85, 72_000_000L);
        typeof(Pawn_AgeTracker).GetField("cachedLifeStageIndex", Any85)!.SetValue(age85, -1);
        pawn85.ageTracker = age85;

        long serBefore85g = SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch88");
        ThingScribeSerializer.WarmUpDeserializedPawnLifeStages(pawn85);
        int warmedStageIdx = (int)typeof(Pawn_AgeTracker).GetField("cachedLifeStageIndex", Any85)!.GetValue(age85)!;
        Assert(warmedStageIdx == 0 &&
               Current.ProgramState == ProgramState.Playing &&
               SyncFaultTracker.GetSiteCount("ThingScribeSerializer.Things.Catch88") == serBefore85g,
            "85g WarmUpDeserializedPawnLifeStages warms LifeStageWorker_HumanlikeAdult during ProgramState.Playing with 0 Catch88 faults and restores ProgramState");
    }
    finally
    {
        Current.ProgramState = prevState85;
        Current.Game = prevGame85;
    }
}

// 86. PLAY-03: SeedLiveCrossReferenceDirectory O(1) zero-wanted skip, targeted O(K) cache hit,
// 250ms missing-ref cooldown, incremental RegisterLiveCrossRefObject, and invalidation
{
    var prevGame86 = Current.Game;
    const BindingFlags AnyInstance86 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    try
    {
        var game86 = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var world86 = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        var facMgr86 = new FactionManager();
        var facDef86 = new FactionDef { defName = "RimCoop_Play03FacDef_86", isPlayer = true };
        var fac86 = new Faction { def = facDef86, loadID = 8601 };
        ((List<Faction>)typeof(FactionManager).GetField("allFactions", AnyInstance86)!.GetValue(facMgr86)!).Add(fac86);
        world86.factionManager = facMgr86;
        typeof(Game).GetField("worldInt", AnyInstance86)!.SetValue(game86, world86);
        Current.Game = game86;

        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();

        // 86a. Zero-wanted-refs XML skips directory scan in O(1)
        var plainSrc = new DummyExposable { Count = 7, Label = "no-refs" };
        Assert(ThingScribeSerializer.TrySerializeExposable(plainSrc, out string plainXml86),
            "86a-pre Serialized DummyExposable with zero references");
        var plainDst = new DummyExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(plainDst, plainXml86, targetMap: null) &&
               plainDst.Count == 7 &&
               ThingScribeSerializer.LiveCrossRefZeroSkipCount == 1 &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 0,
            "86a Zero-wanted-refs deserialization takes O(1) skip path with 0 cache rebuilds");

        // 86b. First wanted ref builds cache once and resolves exact live Faction
        var refSrc = new FakeFactionAndThingRefExposable { RefFaction = fac86 };
        Assert(ThingScribeSerializer.TrySerializeExposable(refSrc, out string facRefXml86),
            "86b-pre Serialized FakeFactionAndThingRefExposable");
        var refDst1 = new FakeFactionAndThingRefExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(refDst1, facRefXml86, targetMap: null) &&
               ReferenceEquals(refDst1.RefFaction, fac86) &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            "86b First wanted reference rebuilds live cache once and resolves exact Faction instance");

        // 86c. Second wanted ref hits cache in O(K) with zero rebuilds
        var refDst2 = new FakeFactionAndThingRefExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(refDst2, facRefXml86, targetMap: null) &&
               ReferenceEquals(refDst2.RefFaction, fac86) &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1 &&
               ThingScribeSerializer.LiveCrossRefCacheHitCount == 1,
            "86c Repeated wanted reference resolves from live cache without full map rescan");

        // 86d. Permanently missing historical ref does not thrash cache within 250ms TTL
        string missingRefXml86 = "<rimCoopExposable><refFaction>Faction_999999</refFaction></rimCoopExposable>";
        var missingDst1 = new FakeFactionAndThingRefExposable();
        var missingDst2 = new FakeFactionAndThingRefExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(missingDst1, missingRefXml86, targetMap: null) &&
               ThingScribeSerializer.TryRefreshExposableInPlace(missingDst2, missingRefXml86, targetMap: null) &&
               missingDst1.RefFaction == null &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            "86d Unresolvable historical reference respects 250ms cooldown without repeated full rebuilds");

        // 86e. RegisterLiveCrossRefObject makes newly spawned Thing resolvable without rebuilding cache
        var spawnedThing86 = new Building
        {
            def = new ThingDef { defName = "RimCoop_Play03Bench_86", category = ThingCategory.Building },
            thingIDNumber = 86200,
        };
        ThingScribeSerializer.RegisterLiveCrossRefObject(spawnedThing86);
        var thingRefSrc = new FakeFactionAndThingRefExposable { RefFaction = fac86, RefThing = spawnedThing86 };
        Assert(ThingScribeSerializer.TrySerializeExposable(thingRefSrc, out string thingRefXml86),
            "86e-pre Serialized FakeFactionAndThingRefExposable with newly registered Thing");
        var thingRefDst = new FakeFactionAndThingRefExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(thingRefDst, thingRefXml86, targetMap: null) &&
               ReferenceEquals(thingRefDst.RefThing, spawnedThing86) &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 1,
            "86e RegisterLiveCrossRefObject resolves newly spawned Thing in O(1) with 0 cache rebuilds");

        // 86f. InvalidateLiveCrossReferenceCache forces fresh rebuild on next wanted ref
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        var refDst3 = new FakeFactionAndThingRefExposable();
        Assert(ThingScribeSerializer.TryRefreshExposableInPlace(refDst3, facRefXml86, targetMap: null) &&
               ReferenceEquals(refDst3.RefFaction, fac86) &&
               ThingScribeSerializer.LiveCrossRefFullRebuildCount == 2,
            "86f InvalidateLiveCrossReferenceCache triggers clean rebuild on next wanted reference");

        // 86g. Non-Thing reference-container refreshes (Zone/Area/WorldObjects/Quests) invalidate cache,
        // while high-frequency non-container substates (Weather/Research/custom exposables) preserve cache.
        Assert(ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(
                   (ZoneManager)RuntimeHelpers.GetUninitializedObject(typeof(ZoneManager))) &&
               ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(
                   (AreaManager)RuntimeHelpers.GetUninitializedObject(typeof(AreaManager))) &&
               ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(
                   (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder))) &&
               ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(
                   (QuestManager)RuntimeHelpers.GetUninitializedObject(typeof(QuestManager))) &&
               !ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(
                   (WeatherManager)RuntimeHelpers.GetUninitializedObject(typeof(WeatherManager))) &&
               !ThingScribeSerializer.ShouldInvalidateLiveCrossRefCacheAfterRefresh(refDst3),
            "86g ShouldInvalidateLiveCrossRefCacheAfterRefresh targets only reference-container managers");
    }
    finally
    {
        ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
        ThingScribeSerializer.ResetLiveCrossReferenceDiagnostics();
        Current.Game = prevGame86;
    }
}

// 87. PLAY-03 & PLAY-09: ClientAnimationDriver pather cost normalization, generic visual render-node
// CompTick classification, side-effect scope nesting, and 3-fault circuit breaker
{
    string builtDll87 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\1.7\Assemblies\RimCoop.dll"));
    var rimCoopAsm87 = File.Exists(builtDll87) ? Assembly.LoadFrom(builtDll87) : null;
    Assert(rimCoopAsm87 != null, "87pre Loaded built RimCoop.dll for ClientAnimationDriver checks");

    const BindingFlags AnyStatic87 = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags AnyInstance87 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    var driverType = rimCoopAsm87!.GetType("RimCoop.Sync.ClientAnimationDriver", throwOnError: true)!;
    var mirrorPatchesType = rimCoopAsm87.GetType("RimCoop.Core.MirrorClientPatches", throwOnError: true)!;

    var computeCost = driverType.GetMethod("ComputeEffectiveMoveCostTicks", AnyStatic87)!;
    var normalizePather = driverType.GetMethod("NormalizeMovingPawnPatherForAnimation", AnyStatic87)!;
    var isVisualComp = driverType.GetMethod("IsVisualRenderNodeTickCompType", AnyStatic87)!;
    var runVisualSafely = driverType.GetMethod("RunVisualRenderNodeCompTickSafely", AnyStatic87)!;
    var isFaulted = driverType.GetMethod("IsVisualCompFaulted", AnyStatic87)!;
    var resetDriver = driverType.GetMethod("Reset", AnyStatic87)!;
    var isRunningVisualProp = driverType.GetProperty("IsRunningMirrorVisualCompTick", AnyStatic87)!;
    var isRunningModProp = mirrorPatchesType.GetProperty("IsRunningMirrorModComponentUpdate", AnyStatic87)!;

    // 87a. Effective move cost keeps vanilla scale untouched and rescales normalized 1f to cardinal/diagonal ticks
    float untouched = (float)computeCost.Invoke(null, [null, new IntVec3(10, 0, 10), new IntVec3(11, 0, 10), 15f])!;
    float cardinal = (float)computeCost.Invoke(null, [null, new IntVec3(10, 0, 10), new IntVec3(11, 0, 10), 1f])!;
    float diagonal = (float)computeCost.Invoke(null, [null, new IntVec3(10, 0, 10), new IntVec3(11, 0, 11), 1f])!;
    Assert(Math.Abs(untouched - 15f) < 0.001f &&
           Math.Abs(cardinal - 13f) < 0.001f &&
           Math.Abs(diagonal - 18.384776f) < 0.01f,
        $"87a ComputeEffectiveMoveCostTicks preserves vanilla cost ({untouched}) and rescales normalized 1f to cardinal ({cardinal}) / diagonal ({diagonal})");

    // 87b. NormalizeMovingPawnPatherForAnimation preserves MovedPercent and refreshes lastMovedTick only when unpaused
    var movingPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    typeof(Thing).GetField("positionInt", AnyInstance87)!.SetValue(movingPawn, new IntVec3(10, 0, 10));
    var pather = (Pawn_PathFollower)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_PathFollower));
    typeof(Pawn_PathFollower).GetField("moving", AnyInstance87)!.SetValue(pather, true);
    var lastMovedField = typeof(Pawn_PathFollower).GetField("lastMovedTick", AnyInstance87)!;
    lastMovedField.SetValue(pather, 100);
    pather.nextCell = new IntVec3(11, 0, 10);
    pather.nextCellCostTotal = 1f;
    pather.nextCellCostLeft = 0.35f; // MovedPercent = 0.65
    movingPawn.pather = pather;

    bool changedPaused = (bool)normalizePather.Invoke(null, [movingPawn, 150, true])!;
    float movedPctAfterPaused = 1f - (pather.nextCellCostLeft / pather.nextCellCostTotal);
    int lastMovedAfterPaused = (int)lastMovedField.GetValue(pather)!;
    bool changedUnpaused = (bool)normalizePather.Invoke(null, [movingPawn, 150, false])!;
    int lastMovedAfterUnpaused = (int)lastMovedField.GetValue(pather)!;
    Assert(changedPaused &&
           pather.nextCellCostTotal >= 12.9f &&
           Math.Abs(movedPctAfterPaused - 0.65f) < 0.001f &&
           lastMovedAfterPaused == 100 &&
           changedUnpaused &&
           lastMovedAfterUnpaused == 150,
        $"87b NormalizeMovingPawnPatherForAnimation preserves MovedPercent ({movedPctAfterPaused:F3}), fixes cost ({pather.nextCellCostTotal:F1}), and refreshes lastMovedTick only when unpaused");

    // 87c. Generic visual render-node CompTick classifier (zero mod hardcoding)
    Assert((bool)isVisualComp.Invoke(null, [typeof(FakeVisualRigComp)])! &&
           !(bool)isVisualComp.Invoke(null, [typeof(CompForbiddable)])! &&
           !(bool)isVisualComp.Invoke(null, [typeof(FakeTickOnlyComp)])! &&
           !(bool)isVisualComp.Invoke(null, [typeof(FakeRenderOnlyComp)])!,
        "87c IsVisualRenderNodeTickCompType matches only non-core comps overriding both CompRenderNodes() and CompTick()");

    // 87d. Scope nesting (VisualCompTick + ModComponentUpdate) and 3-fault circuit breaker + Reset
    resetDriver.Invoke(null, null);
    bool observedVisualScope = false;
    bool observedModScope = false;
    bool okTick = (bool)runVisualSafely.Invoke(null, [typeof(FakeVisualRigComp), (Action)(() =>
    {
        observedVisualScope = (bool)isRunningVisualProp.GetValue(null)!;
        observedModScope = (bool)isRunningModProp.GetValue(null)!;
    })])!;
    Assert(okTick && observedVisualScope && observedModScope &&
           !(bool)isRunningVisualProp.GetValue(null)! &&
           !(bool)isRunningModProp.GetValue(null)!,
        "87d-1 RunVisualRenderNodeCompTickSafely enters both VisualCompTick and ModComponentUpdate scopes and restores both");

    int faultExecs = 0;
    Action failingTick = () => { faultExecs++; throw new InvalidOperationException("simulated visual comp fault"); };
    Assert(!(bool)runVisualSafely.Invoke(null, [typeof(FakeVisualRigComp), failingTick])! &&
           !(bool)isFaulted.Invoke(null, [typeof(FakeVisualRigComp)])! &&
           !(bool)runVisualSafely.Invoke(null, [typeof(FakeVisualRigComp), failingTick])! &&
           !(bool)isFaulted.Invoke(null, [typeof(FakeVisualRigComp)])! &&
           !(bool)runVisualSafely.Invoke(null, [typeof(FakeVisualRigComp), failingTick])! &&
           (bool)isFaulted.Invoke(null, [typeof(FakeVisualRigComp)])! &&
           !(bool)runVisualSafely.Invoke(null, [typeof(FakeVisualRigComp), failingTick])! &&
           faultExecs == 3,
        "87d-2 Visual render-node CompTick circuit breaker trips after 3 consecutive faults and skips further calls");

    resetDriver.Invoke(null, null);
    Assert(!(bool)isFaulted.Invoke(null, [typeof(FakeVisualRigComp)])!,
        "87d-3 ClientAnimationDriver.Reset clears tripped visual comp circuit breaker");
}

// 88. Non-colonist monster/animal PawnPosture & stale LayDown job reconciliation from PawnPoseFlags
{
    var decodePosture = typeof(ClientSyncApplier).GetMethod(
        "DecodePostureFromPoseFlags",
        BindingFlags.Static | BindingFlags.NonPublic)!;
    var reconcilePosture = typeof(ClientSyncApplier).GetMethod(
        "ReconcilePawnPostureFromPoseFlags",
        BindingFlags.Static | BindingFlags.NonPublic)!;

    Assert((PawnPosture)decodePosture.Invoke(null, [LiveFlags.None])! == PawnPosture.Standing &&
           (PawnPosture)decodePosture.Invoke(null, [LiveFlags.LayingPosture])! == PawnPosture.LayingOnGroundNormal &&
           (PawnPosture)decodePosture.Invoke(null, [LiveFlags.LayingPosture | LiveFlags.LayingInBed])! == PawnPosture.LayingInBed &&
           (PawnPosture)decodePosture.Invoke(null, [LiveFlags.LayingPosture | LiveFlags.LayingFaceUp])! == PawnPosture.LayingOnGroundFaceUp,
        "88a DecodePostureFromPoseFlags maps Standing / LayingOnGroundNormal / LayingInBed / LayingOnGroundFaceUp");

    var monster = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
    var jobs = (Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_JobTracker));
    jobs.posture = PawnPosture.LayingOnGroundNormal;
    jobs.curJob = new Job { def = new JobDef { defName = "LayDown" } };
    monster.jobs = jobs;

    var resolvedWake = (PawnPosture)reconcilePosture.Invoke(null, [monster, LiveFlags.Moving])!;
    Assert(resolvedWake == PawnPosture.Standing &&
           monster.jobs.posture == PawnPosture.Standing &&
           monster.jobs.curJob == null &&
           monster.jobs.curDriver == null,
        "88b ReconcilePawnPostureFromPoseFlags wakes sleeping non-colonist monster to Standing and clears stale LayDown job");

    var huntJob = new Job { def = new JobDef { defName = "PredatoryHunt" } };
    monster.jobs.curJob = huntJob;
    var resolvedHunt = (PawnPosture)reconcilePosture.Invoke(null, [monster, LiveFlags.None])!;
    Assert(resolvedHunt == PawnPosture.Standing &&
           ReferenceEquals(monster.jobs.curJob, huntJob),
        "88c ReconcilePawnPostureFromPoseFlags preserves non-LayDown job when Standing");

    var resolvedSleep = (PawnPosture)reconcilePosture.Invoke(null, [monster, LiveFlags.LayingPosture | LiveFlags.DownedBodyAngle])!;
    Assert(resolvedSleep == PawnPosture.LayingOnGroundNormal &&
           monster.jobs.posture == PawnPosture.LayingOnGroundNormal,
        "88d ReconcilePawnPostureFromPoseFlags restores LayingOnGroundNormal when monster lays down again");
}

// 89. Editable LocalPlayerName resolution (ModSettings.PlayerName + CLI override + fallback)
{
    string savedSetting = Runtime::RimCoop.UI.RimCoopMod.Settings.PlayerName;
    try
    {
        Runtime::RimCoop.Core.RimCoopSession.ClearLocalPlayerNameOverride();
        Runtime::RimCoop.UI.RimCoopMod.Settings.PlayerName = "  Gemini  ";
        Assert(Runtime::RimCoop.Core.RimCoopSession.LocalPlayerName == "Gemini",
            "89a RimCoopSession.LocalPlayerName resolves trimmed RimCoopMod.Settings.PlayerName");

        Runtime::RimCoop.Core.RimCoopSession.SetLocalPlayerNameOverride("  GPT  ");
        Assert(Runtime::RimCoop.Core.RimCoopSession.LocalPlayerName == "GPT",
            "89b RimCoopSession.SetLocalPlayerNameOverride takes precedence until cleared");

        Runtime::RimCoop.Core.RimCoopSession.ClearLocalPlayerNameOverride();
        Assert(Runtime::RimCoop.Core.RimCoopSession.LocalPlayerName == "Gemini",
            "89c RimCoopSession.ClearLocalPlayerNameOverride restores ModSettings.PlayerName");

        Runtime::RimCoop.UI.RimCoopMod.Settings.PlayerName = "   ";
        Assert(!string.IsNullOrWhiteSpace(Runtime::RimCoop.Core.RimCoopSession.LocalPlayerName),
            "89d RimCoopSession.LocalPlayerName falls back cleanly when ModSettings.PlayerName is blank");
    }
    finally
    {
        Runtime::RimCoop.Core.RimCoopSession.ClearLocalPlayerNameOverride();
        Runtime::RimCoop.UI.RimCoopMod.Settings.PlayerName = savedSetting;
    }
}

// 90. CoopPresenceManager virtual cursor smooth interpolation, drag metadata, and remote broadcast sample
{
    Runtime::RimCoop.Sync.CoopPresenceManager.Reset();
    try
    {
        string packed = Runtime::RimCoop.Sync.CoopPresenceManager.FormatCursorMetadata(true, 118.5f, 108.25f, "建造");
        Assert(packed == "D:118.50,108.25|建造", $"90a FormatCursorMetadata encodes drag origin and label ({packed})");
        Runtime::RimCoop.Sync.CoopPresenceManager.ParseCursorMetadata(packed, out bool hasDrag, out float dsx, out float dsz, out string lbl);
        Assert(hasDrag && Math.Abs(dsx - 118.5f) < 0.01f && Math.Abs(dsz - 108.25f) < 0.01f && lbl == "建造",
            "90b ParseCursorMetadata round-trips drag origin and label");

        long t0 = 50_000;
        Runtime::RimCoop.Sync.CoopPresenceManager.SetVirtualCursorMap(
            mapId: 7, targetX: 100f, targetZ: 100f, durationMs: 0, nowOverrideMs: t0);
        Runtime::RimCoop.Sync.CoopPresenceManager.SetVirtualCursorMap(
            mapId: 7, targetX: 110f, targetZ: 120f, durationMs: 400,
            isLeftDown: true, isDragging: true, dragStartX: 100f, dragStartZ: 100f,
            ttlMs: 3000, label: "规划", nowOverrideMs: t0 + 10);

        bool midOk = Runtime::RimCoop.Sync.CoopPresenceManager.TryGetVirtualCursorMapSample(
            t0 + 210, 7,
            out float mx, out float mz, out bool mLeft, out bool mRight, out bool mDrag,
            out float mDsx, out float mDsz, out string mLbl);
        Assert(midOk && Math.Abs(mx - 105f) < 0.1f && Math.Abs(mz - 110f) < 0.1f &&
               mLeft && !mRight && mDrag && Math.Abs(mDsx - 100f) < 0.01f && Math.Abs(mDsz - 100f) < 0.01f && mLbl == "规划",
            $"90c VirtualCursorMap interpolates midpoint smoothly and exports drag flags ({mx:F2},{mz:F2})");

        bool wrongMap = Runtime::RimCoop.Sync.CoopPresenceManager.TryGetVirtualCursorMapSample(
            t0 + 210, 99, out _, out _, out _, out _, out _, out _, out _, out _);
        Assert(!wrongMap, "90d VirtualCursorMap sample respects active mapId filter");

        bool expired = Runtime::RimCoop.Sync.CoopPresenceManager.TryGetVirtualCursorMapSample(
            t0 + 5000, 7, out _, out _, out _, out _, out _, out _, out _, out _);
        Assert(!expired, "90e VirtualCursorMap sample expires cleanly after TTL");

        Runtime::RimCoop.Sync.CoopPresenceManager.ClearVirtualCursor();
        Assert(!Runtime::RimCoop.Sync.CoopPresenceManager.GetVirtualCursorSnapshot(t0 + 200).Active,
            "90f ClearVirtualCursor deactivates local virtual cursor");
    }
    finally
    {
        Runtime::RimCoop.Sync.CoopPresenceManager.Reset();
    }
}

// 91. Task 4 (T4-08 D) single-representation entity vs. placeholder marker lifecycle, tombstone anti-resurrection, and saveCompressible identity collision protection
{
    Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ClearAll();
    Runtime::RimCoop.Mirror.MirrorCompatibilityRegistry.ClearClientState();
    try
    {
        Runtime::RimCoop.Mirror.MirrorCompatibilityRegistry.BeginClientSession(
            hostEpoch: 708L,
            isAsymmetricManifest: true);

        // 91a. Initial placeholder marker creation & rotated non-square footprint
        bool created = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            mapId: 9,
            thingId: 6601,
            posX: 40,
            posZ: 50,
            rot4: 1, // East: 3x2 rotated -> 2x3
            sizeX: 3,
            sizeZ: 2,
            category: (byte)ThingCategory.Building,
            reason: Runtime::RimCoop.Mirror.DefDegradationReason.MissingPackage,
            defName: "ModTurret_Heavy",
            label: "重型炮塔",
            sourcePackageName: "author.heavyturret",
            explicitRevision: 10UL);
        Assert(created && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 1,
            "91a UpsertDirectMarker registers visual placeholder marker (ActiveCount == 1)");
        Assert(Runtime::RimCoop.UI.MirrorPlaceholderRenderer.TryFindMarkerAtCell(9, new IntVec3(40, 0, 50), out var m0) &&
               m0.OccupiedRect.Width == 2 && m0.OccupiedRect.Height == 3,
            "91b Rotated non-square 3x2 placeholder computes accurate 2x3 OccupiedRect");

        // 91c. Stale revision rejected; newer revision updates pose/rotation in-place (single representation)
        bool staleIgnored = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            9, 6601, 10, 10, 0, 3, 2, (byte)ThingCategory.Building,
            Runtime::RimCoop.Mirror.DefDegradationReason.MissingPackage,
            "ModTurret_Heavy", "重型炮塔", "author.heavyturret", explicitRevision: 9UL);
        Assert(!staleIgnored &&
               Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasActiveMarker(9, 6601, out var mUnchanged) &&
               mUnchanged.PosX == 40 && mUnchanged.PosZ == 50,
            "91c Stale marker revision (<10) is ignored without overwriting newer pose");

        var moveBatch = new Runtime::RimCoop.Net.PlaceholderMarkerBatchPayload(
            708L, 9, 0,
            [
                new Runtime::RimCoop.Net.PlaceholderMarkerWireEntry(
                    Runtime::RimCoop.Net.PlaceholderMarkerOp.Upsert,
                    6601, 11UL, 44, 52, 0, 3, 2, (byte)ThingCategory.Building,
                    Runtime::RimCoop.Net.PlaceholderMarkerReason.MissingPackage,
                    "ModTurret_Heavy", "重型炮塔", "author.heavyturret")
            ]);
        int appliedMove = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ApplyWireBatch(moveBatch);
        Assert(appliedMove == 1 && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 1 &&
               Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasActiveMarker(9, 6601, out var mMoved) &&
               mMoved.PosX == 44 && mMoved.PosZ == 52 && mMoved.Rot4 == 0,
            "91d ApplyWireBatch updates position/rotation in O(1) while keeping ActiveCount == 1");

        // 91e. Despawn / container entry records tombstone and prevents stale wire packet resurrection
        bool despawned = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.RecordDespawn(9, 6601, explicitRevision: 15UL);
        Assert(despawned && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0 &&
               Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasTombstone(9, 6601) &&
               Runtime::RimCoop.UI.MirrorPlaceholderRenderer.IsTombstonedAtOrAbove(9, 6601, 15UL),
            "91e RecordDespawn clears active marker and records deletion tombstone at rev=15");

        int staleResurrect = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ApplyWireBatch(moveBatch); // rev=11 <= 15
        Assert(staleResurrect == 0 && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0,
            "91f Stale Upsert (rev=11 <= tombstone 15) cannot resurrect removed object");

        // 91g. Same-ID new spawn allowed on fresh spawn, and immediately evicted upon live Thing spawn (zero dual display)
        bool freshSpawn = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            9, 6601, 60, 70, 0, 2, 2, (byte)ThingCategory.Building,
            Runtime::RimCoop.Mirror.DefDegradationReason.CatalogPending,
            "ModTurret_Heavy", "重型炮塔", "author.heavyturret",
            explicitRevision: 16UL, allowReplaceTombstoneOnFreshSpawn: true);
        Assert(freshSpawn && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 1,
            "91g Fresh spawn with higher revision replaces tombstone cleanly");

        bool evicted = Runtime::RimCoop.UI.MirrorPlaceholderRenderer.RemoveOnLiveSpawn(9, 6601);
        Assert(evicted && Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0 &&
               !Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasTombstone(9, 6601),
            "91h RemoveOnLiveSpawn enforces single-representation invariant (ActiveCount == 0 when live entity spawns)");

        // 91i. Map removal & session ClearAll leave zero residual markers
        Runtime::RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            101, 7701, 12, 12, 0, 1, 1, (byte)ThingCategory.Item,
            Runtime::RimCoop.Mirror.DefDegradationReason.MissingPackage, "ModItemA", "A", "pkg");
        Runtime::RimCoop.UI.MirrorPlaceholderRenderer.UpsertDirectMarker(
            202, 7702, 15, 15, 0, 1, 1, (byte)ThingCategory.Item,
            Runtime::RimCoop.Mirror.DefDegradationReason.MissingPackage, "ModItemB", "B", "pkg");
        Runtime::RimCoop.UI.MirrorPlaceholderRenderer.RemoveMap(101);
        Assert(!Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasActiveMarker(101, 7701, out _) &&
               Runtime::RimCoop.UI.MirrorPlaceholderRenderer.HasActiveMarker(202, 7702, out _),
            "91i RemoveMap prunes only the unloaded map's markers and tombstones");
        Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ClearAll();
        Assert(Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ActiveCount == 0,
            "91j ClearAll leaves 0 residual visual markers");

        // 91k. Real saveCompressible identity collision is strictly detected and NOT masked by compatible mode
        var wallDef = new ThingDef
        {
            defName = "SyncCheck_CompressibleWall",
            thingClass = typeof(ThingWithComps),
            category = ThingCategory.Building,
            saveCompressible = true
        };
        var wallThing = (ThingWithComps)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
        wallThing.def = wallDef;
        wallThing.thingIDNumber = 9055;

        var hasMatchMethod = typeof(Runtime::RimCoop.Sync.ClientSyncApplier).GetMethod(
            "HasMatchingIdentity",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        bool exactMatch = (bool)hasMatchMethod.Invoke(null, [wallThing, "<thing><def>SyncCheck_CompressibleWall</def><id>SyncCheck_CompressibleWall9055</id></thing>"])!;
        bool collidedDef = (bool)hasMatchMethod.Invoke(null, [wallThing, "<thing><def>OtherModWall</def><id>OtherModWall9055</id></thing>"])!;
        Assert(exactMatch && !collidedDef,
            "91k saveCompressible identity collision returns false even in asymmetric compatibility session");
    }
    finally
    {
        Runtime::RimCoop.UI.MirrorPlaceholderRenderer.ClearAll();
        Runtime::RimCoop.Mirror.MirrorCompatibilityRegistry.ClearClientState();
    }
}

// 92. Sync performance & incremental WorldReferenceBatch checks (92a..92f)
{
    var prevGame = Current.Game;
    try
    {
        // 92a. Zero-copy SanitizeUnresolvedCrossRefsBeforeFinalize resolves live byLoadId/byThingId AND pending batch exposables while nullifying cross-type numeric collisions
        var crossRefs = new CrossRefHandler();
        var dirField = typeof(CrossRefHandler).GetField("loadedObjectDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dir = (LoadedObjectDirectory)dirField.GetValue(crossRefs)!;

        var stoneDef = new ThingDef { defName = "Slate", thingClass = typeof(Mineable), category = ThingCategory.Building, saveCompressible = false };
        var pawnDef = new ThingDef { defName = "Human", thingClass = typeof(Pawn), category = ThingCategory.Pawn, saveCompressible = false };

        var liveStone = (Mineable)RuntimeHelpers.GetUninitializedObject(typeof(Mineable));
        liveStone.def = stoneDef;
        liveStone.thingIDNumber = 41001;
        dir.RegisterLoaded(liveStone);

        var pendingPawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
        pendingPawn.def = pawnDef;
        pendingPawn.thingIDNumber = 41002;
        crossRefs.crossReferencingExposables.Add(pendingPawn);

        var parentHolder = new DummyExposable();
        crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Slate41001", typeof(Mineable), "liveExact", parentHolder);
        crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human41002", typeof(Pawn), "pendingExact", parentHolder);
        crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human41001", typeof(Pawn), "collidedType", parentHolder);
        crossRefs.loadIDs.RegisterLoadIDReadFromXml("Thing_Human99999", typeof(Pawn), "missingPawn", parentHolder);
        crossRefs.loadIDs.RegisterLoadIDListReadFromXml(
            new List<string> { "Thing_Slate41001", "Thing_Human41002", "Thing_Other41001" },
            "mixedList",
            parentHolder);

        int sanitizedCount = ThingScribeSerializer.SanitizeUnresolvedCrossRefsBeforeFinalize(crossRefs);
        Assert(sanitizedCount == 3, $"92a SanitizeUnresolvedCrossRefsBeforeFinalize nullifies 3 invalid/collided refs without copying LoadedObjectDirectory (got {sanitizedCount})");
        Assert(crossRefs.loadIDs.Take<Mineable>("liveExact", parentHolder) == "Thing_Slate41001" &&
               crossRefs.loadIDs.Take<Pawn>("pendingExact", parentHolder) == "Thing_Human41002" &&
               crossRefs.loadIDs.Take<Pawn>("collidedType", parentHolder) == "null" &&
               crossRefs.loadIDs.Take<Pawn>("missingPawn", parentHolder) == "null",
            "92b Zero-copy cross-ref sanitizer preserves live & pending exact matches and nullifies cross-type numeric collisions");
        var listAfter = crossRefs.loadIDs.TakeList("mixedList", parentHolder);
        Assert(listAfter.Count == 3 && listAfter[0] == "Thing_Slate41001" && listAfter[1] == "Thing_Human41002" && listAfter[2] == "null",
            "92c Zero-copy list cross-ref sanitizer preserves live & pending items and nullifies mismatched def numeric fallback");

        // 92d. WorldReferenceBatch ApplyIncrementalWorldPawnDelta adds alive & destroyed/dead pawns and evicts removed IDs without TickMothballed/full-world Scribe
        var wp = new WorldPawns();
        var aliveSet = (HashSet<Pawn>)typeof(WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wp)!;
        var deadSet = (HashSet<Pawn>)typeof(WorldPawns).GetField("pawnsDead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wp)!;

        Pawn MakeBareWorldPawn(int tid, bool destroyed = false)
        {
            var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
            p.def = pawnDef;
            p.thingIDNumber = tid;
            if (destroyed)
            {
                typeof(Thing).GetField("mapIndexOrState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, (sbyte)-2);
            }
            return p;
        }

        var oldAlive = MakeBareWorldPawn(51001);
        var toEvict = MakeBareWorldPawn(51002);
        aliveSet.Add(oldAlive);
        aliveSet.Add(toEvict);

        var computeWpSig = typeof(Runtime::RimCoop.Sync.HostSyncPublisher).GetMethod(
            "ComputeWorldPawnsSignature",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        ulong wpSigAlive = (ulong)computeWpSig.Invoke(null, [wp])!;

        var newAlive = MakeBareWorldPawn(51003);
        var transitionedDead = MakeBareWorldPawn(51001, destroyed: true);
        var wrbType = typeof(Runtime::RimCoop.Sync.HostSyncPublisher).Assembly.GetType("RimCoop.Sync.WorldReferenceBatch")!;
        var applyDelta = wrbType.GetMethod(
            "ApplyIncrementalWorldPawnDelta",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        bool deltaOk = (bool)applyDelta.Invoke(
            null,
            [wp, new List<int> { 51002 }, new List<Pawn> { newAlive, transitionedDead }])!;

        Assert(deltaOk &&
               !aliveSet.Contains(toEvict) &&
               !aliveSet.Contains(oldAlive) &&
               aliveSet.Contains(newAlive) &&
               deadSet.Contains(transitionedDead),
            "92d ApplyIncrementalWorldPawnDelta evicts removed IDs, transitions dead/destroyed world pawns to pawnsDead, and adds new alive pawns");

        // Verify ComputeWorldPawnsSignature distinguishes alive vs dead membership even for identical thingIDNumber sets
        var wpOnlyAlive = new WorldPawns();
        ((HashSet<Pawn>)typeof(WorldPawns).GetField("pawnsAlive", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wpOnlyAlive)!)
            .Add(MakeBareWorldPawn(51001));
        var wpOnlyDead = new WorldPawns();
        ((HashSet<Pawn>)typeof(WorldPawns).GetField("pawnsDead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wpOnlyDead)!)
            .Add(MakeBareWorldPawn(51001, destroyed: true));
        ulong sigOnlyAlive = (ulong)computeWpSig.Invoke(null, [wpOnlyAlive])!;
        ulong sigOnlyDead = (ulong)computeWpSig.Invoke(null, [wpOnlyDead])!;
        Assert(wpSigAlive != 0UL && sigOnlyAlive != sigOnlyDead,
            "92e ComputeWorldPawnsSignature distinguishes pawnsAlive vs pawnsDead state for the same thingIDNumber");

        // 92f. Room temperature thought refresh gating suppresses 21C heater deadband chatter while firing on >=0.95C drift or comfort/vacuum threshold crossings
        var shouldRefreshThoughts = typeof(Runtime::RimCoop.Sync.ClientSyncApplier).GetMethod(
            "ShouldRefreshRoomTemperatureThoughts",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        bool HeaterChatter(float a, float b, float va = 0f, float vb = 0f) =>
            (bool)shouldRefreshThoughts.Invoke(null, [a, b, va, vb])!;

        Assert(!HeaterChatter(21.0f, 21.3f) &&
               !HeaterChatter(21.0f, 20.7f) &&
               HeaterChatter(21.0f, 22.0f) &&
               HeaterChatter(16.5f, 15.5f) &&
               HeaterChatter(25.5f, 26.5f) &&
               HeaterChatter(21.0f, 21.0f, 0.0f, 0.04f),
            "92f ShouldRefreshRoomTemperatureThoughts suppresses 21C heater deadband oscillation and triggers on >=0.95C drift, comfort threshold crossing, and vacuum shift");

        // 92g. T6-04: Mirror client 0-tick lazy room-temp / vacuum thought invalidation, non-selected pawns,
        // room transitions, room rebuilds, outdoor jitter gating, and exact Scanned/Invalidated/Recomputed counters.
        {
            var csaType = typeof(Runtime::RimCoop.Sync.ClientSyncApplier);
            var mspType = typeof(Runtime::RimCoop.Sync.MirrorSyncPatches);
            var hspType = typeof(Runtime::RimCoop.Sync.HostSyncPublisher);
            var bf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var bi = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            var resetDiag = csaType.GetMethod("ResetRoomTemperatureThoughtDiagnostics", bf)!;
            var applyRoomTemps = csaType.GetMethod("ApplyRoomTemperaturesPayload", bf)!;
            var flushForRead = csaType.GetMethod("FlushPendingRoomTempThoughtsForRead", bf)!;
            var isDirty = csaType.GetMethod("IsPawnRoomTempThoughtDirty", bf)!;
            var markOutdoor = csaType.GetMethod("MarkOutdoorRoomTempThoughtsIfNeeded", bf)!;
            var appendPrefix = mspType.GetMethod("SituationalThoughtHandler_AppendMoodThoughts_Prefix", bf)!;
            var getAllPrefix = mspType.GetMethod("ThoughtHandler_GetAllMoodThoughts_Prefix", bf)!;
            var roomVacField = (FieldInfo?)hspType.GetProperty("RoomVacuumField", bf)?.GetValue(null);

            int GetScanned() => (int)csaType.GetProperty("RoomTempPawnsScanned", bf)!.GetValue(null)!;
            int GetInvalidated() => (int)csaType.GetProperty("RoomTempPawnsInvalidated", bf)!.GetValue(null)!;
            int GetRecomputed() => (int)csaType.GetProperty("RoomTempThoughtsRecomputed", bf)!.GetValue(null)!;

            var testMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            testMap.uniqueID = 927;
            testMap.info = new MapInfo { Size = new IntVec3(16, 1, 16) };
            testMap.cellIndices = new CellIndices(testMap);
            var testRegGrid = (RegionGrid)RuntimeHelpers.GetUninitializedObject(typeof(RegionGrid));
            var regCells = new Region[testMap.info.Size.x * testMap.info.Size.z];
            typeof(RegionGrid).GetField("map", bi)!.SetValue(testRegGrid, testMap);
            typeof(RegionGrid).GetField("regionGrid", bi)!.SetValue(testRegGrid, regCells);
            typeof(RegionGrid).GetField("allRooms", bi)?.SetValue(testRegGrid, new List<Room>());
            testMap.regionGrid = testRegGrid;
            testMap.regionDirtyer = new RegionDirtyer(testMap);
            testMap.regionAndRoomUpdater = new RegionAndRoomUpdater(testMap);
            testMap.regionAndRoomUpdater.Enabled = false;

            var testMapPawns = (MapPawns)RuntimeHelpers.GetUninitializedObject(typeof(MapPawns));
            var humanlikes = new List<Pawn>();
            typeof(MapPawns).GetField("map", bi)!.SetValue(testMapPawns, testMap);
            typeof(MapPawns).GetField("pawnsSpawned", bi)!.SetValue(testMapPawns, humanlikes);
            typeof(MapPawns).GetField("humanlikeSpawnedPawnsResult", bi)!.SetValue(testMapPawns, new List<Pawn>());
            testMap.mapPawns = testMapPawns;

            var roomPawnDef = new ThingDef
            {
                defName = "Human_T604",
                thingClass = typeof(Pawn),
                category = ThingCategory.Pawn,
                saveCompressible = false,
                race = new RaceProperties { intelligence = Intelligence.Humanlike }
            };

            var testGame = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            testGame.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
            typeof(Game).GetField("maps", bi)!.SetValue(testGame, new List<Map> { testMap });
            Current.Game = testGame;

            Room MakeRoom(int id, float temp, float vacuum, bool outdoor)
            {
                var room = (Room)RuntimeHelpers.GetUninitializedObject(typeof(Room));
                room.ID = id;
                var tracker = (RoomTempTracker)RuntimeHelpers.GetUninitializedObject(typeof(RoomTempTracker));
                typeof(RoomTempTracker).GetField("room", bi)!.SetValue(tracker, room);
                typeof(RoomTempTracker).GetField("temperatureInt", bi)!.SetValue(tracker, temp);
                typeof(Room).GetField("tempTracker", bi)!.SetValue(room, tracker);
                typeof(Room).GetField("districts", bi)!.SetValue(room, new List<District>());
                typeof(Room).GetField("cachedOpenRoofCount", bi)!.SetValue(room, outdoor ? 1 : 0);
                typeof(Room).GetField("cachedCellCount", bi)!.SetValue(room, 1);
                roomVacField?.SetValue(room, vacuum);
                (typeof(RegionGrid).GetField("allRooms", bi)!.GetValue(testRegGrid) as List<Room>)!.Add(room);
                return room;
            }

            void BindCellToRoom(IntVec3 cell, Room room, bool outdoor = false)
            {
                var reg = (Region)RuntimeHelpers.GetUninitializedObject(typeof(Region));
                var dist = (District)RuntimeHelpers.GetUninitializedObject(typeof(District));
                typeof(District).GetField("mapIndex", bi)!.SetValue(dist, (sbyte)0);
                typeof(District).GetField("roomInt", bi)!.SetValue(dist, room);
                typeof(District).GetField("regions", bi)!.SetValue(dist, new List<Region> { reg });
                typeof(District).GetField("numRegionsTouchingMapEdge", bi)!.SetValue(dist, outdoor ? 1 : 0);
                typeof(District).GetField("cachedOpenRoofCount", bi)!.SetValue(dist, outdoor ? 1 : 0);
                typeof(District).GetField("cachedCellCount", bi)!.SetValue(dist, 1);
                typeof(Region).GetField("type", bi)!.SetValue(reg, RegionType.Normal);
                typeof(Region).GetField("mapIndex", bi)!.SetValue(reg, (sbyte)0);
                typeof(Region).GetField("districtInt", bi)!.SetValue(reg, dist);
                typeof(Region).GetField("valid", bi)!.SetValue(reg, true);
                typeof(Region).GetField("touchesMapEdge", bi)!.SetValue(reg, outdoor);
                typeof(Region).GetField("cachedCellCount", bi)!.SetValue(reg, 1);
                var districts = (List<District>)typeof(Room).GetField("districts", bi)!.GetValue(room)!;
                districts.Add(dist);
                regCells[testMap.cellIndices.CellToIndex(cell)] = reg;
            }

            Pawn MakeRoomPawn(int tid, IntVec3 pos)
            {
                var p = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
                p.def = roomPawnDef;
                p.thingIDNumber = tid;
                typeof(Thing).GetField("mapIndexOrState", bi)!.SetValue(p, (sbyte)0);
                typeof(Thing).GetField("positionInt", bi)!.SetValue(p, pos);
                return p;
            }

            var roomA = MakeRoom(1, 21.0f, 0.0f, outdoor: false);
            var roomB = MakeRoom(2, 21.0f, 0.0f, outdoor: false);
            var roomOutdoor = MakeRoom(3, 21.0f, 0.0f, outdoor: true);
            var cellA = new IntVec3(2, 0, 2);
            var cellB = new IntVec3(6, 0, 2);
            var cellOut = new IntVec3(10, 0, 2);
            BindCellToRoom(cellA, roomA, outdoor: false);
            BindCellToRoom(cellB, roomB, outdoor: false);
            BindCellToRoom(cellOut, roomOutdoor, outdoor: true);

            // Non-selected pawns in Room A, Room B, and Outdoor
            var pawnA = MakeRoomPawn(92701, cellA);
            var pawnB = MakeRoomPawn(92702, cellB);
            var pawnOut = MakeRoomPawn(92703, cellOut);
            humanlikes.Add(pawnA);
            humanlikes.Add(pawnB);
            humanlikes.Add(pawnOut);

            // Set up MirrorClient flag for prefix hooks
            var mirrorBootType = csaType.Assembly.GetType("RimCoop.Mirror.MirrorWorldBootstrap")!;
            var isMirrorProp = mirrorBootType.GetProperty("IsCurrentGameMirror", bf);
            var isMirrorField = mirrorBootType.GetField("_isCurrentGameMirror", bf);

            // Initialize baseline room tracking with 0 simulation ticks
            resetDiag.Invoke(null, null);
            bool initFlushA = (bool)flushForRead.Invoke(null, [pawnA])!;
            bool initFlushB = (bool)flushForRead.Invoke(null, [pawnB])!;
            bool initFlushOut = (bool)flushForRead.Invoke(null, [pawnOut])!;
            Assert(!initFlushA && !initFlushB && !initFlushOut &&
                   GetScanned() == 0 && GetInvalidated() == 0 && GetRecomputed() == 0,
                "92g-1 Initial 0-tick read baseline records pawn rooms with 0 invalidations and 0 recomputes");

            // 1) 21C micro-jitter causes 0 scanned, 0 invalidated, 0 recomputed
            applyRoomTemps.Invoke(null, [testMap, "2,2,21.2,0.0;2,2,20.8,0.0;2,2,21.3,0.0;2,2,20.7,0.0"]);
            Assert(GetScanned() == 0 && GetInvalidated() == 0 && GetRecomputed() == 0 &&
                   !(bool)isDirty.Invoke(null, [pawnA])!,
                $"92g-2 21C micro-jitter produces 0 scanned/invalidated/recomputed (got {GetScanned()}/{GetInvalidated()}/{GetRecomputed()})");

            // 2) Cold threshold crossing (21.0 -> 10.0) invalidates only Room A's non-selected pawn, 0 eager recomputes
            resetDiag.Invoke(null, null);
            applyRoomTemps.Invoke(null, [testMap, "2,2,10.0,0.0"]);
            Assert(GetScanned() == 3 && GetInvalidated() == 1 && GetRecomputed() == 0 &&
                   (bool)isDirty.Invoke(null, [pawnA])! &&
                   !(bool)isDirty.Invoke(null, [pawnB])! &&
                   !(bool)isDirty.Invoke(null, [pawnOut])!,
                $"92g-3 Cold crossing scans 3, invalidates only pawnA (1), recomputes 0 eagerly (got {GetScanned()}/{GetInvalidated()}/{GetRecomputed()})");

            // First read via FlushPendingRoomTempThoughtsForRead recomputes once; second read is a no-op
            bool coldRead1 = (bool)flushForRead.Invoke(null, [pawnA])!;
            bool coldRead2 = (bool)flushForRead.Invoke(null, [pawnA])!;
            Assert(coldRead1 && !coldRead2 && GetRecomputed() == 1 && !(bool)isDirty.Invoke(null, [pawnA])!,
                $"92g-4 Cold crossing lazily recomputes once on first read and skips second read (recomputed={GetRecomputed()})");

            // 3) Hot threshold crossing (10.0 -> 35.0) + room-transition double-count guard
            resetDiag.Invoke(null, null);
            applyRoomTemps.Invoke(null, [testMap, "2,2,35.0,0.0"]);
            Assert(GetScanned() == 3 && GetInvalidated() == 1 && GetRecomputed() == 0 && (bool)isDirty.Invoke(null, [pawnA])!,
                $"92g-5 Hot crossing invalidates pawnA without eager recompute (got {GetScanned()}/{GetInvalidated()}/{GetRecomputed()})");

            // Move ALREADY-DIRTY pawnA to Room B before first read: must NOT double-count RoomTempPawnsInvalidated!
            typeof(Thing).GetField("positionInt", bi)!.SetValue(pawnA, cellB);
            bool hotMoveFlush = (bool)flushForRead.Invoke(null, [pawnA])!;
            Assert(hotMoveFlush && GetInvalidated() == 1 && GetRecomputed() == 1,
                $"92g-6 Moving already-dirty pawnA to Room B flushes once without double-counting invalidations (inv={GetInvalidated()}, rec={GetRecomputed()})");

            // 4) Vacuum threshold crossing (0.0 -> 0.30) on Room B (now holding pawnA and pawnB)
            resetDiag.Invoke(null, null);
            applyRoomTemps.Invoke(null, [testMap, "6,2,21.0,0.30"]);
            Assert(GetScanned() == 3 && GetInvalidated() == 2 && GetRecomputed() == 0 &&
                   (bool)isDirty.Invoke(null, [pawnA])! && (bool)isDirty.Invoke(null, [pawnB])!,
                $"92g-7 Vacuum crossing (0.0->0.30) invalidates both non-selected pawns in Room B with 0 eager recomputes (got {GetScanned()}/{GetInvalidated()}/{GetRecomputed()})");

            // Read pawnB via AppendMoodThoughts prefix / GetAllMoodThoughts prefix (direct invocation check)
            var sitHandler = (SituationalThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(SituationalThoughtHandler));
            typeof(SituationalThoughtHandler).GetField("pawn", bi)!.SetValue(sitHandler, pawnB);
            var thoughtHandler = (ThoughtHandler)RuntimeHelpers.GetUninitializedObject(typeof(ThoughtHandler));
            typeof(ThoughtHandler).GetField("pawn", bi)!.SetValue(thoughtHandler, pawnA);
            if (isMirrorField != null) isMirrorField.SetValue(null, true);
            bool canTestMirrorPrefix = isMirrorProp?.GetValue(null) is true;
            if (canTestMirrorPrefix)
            {
                appendPrefix.Invoke(null, [sitHandler]);
                getAllPrefix.Invoke(null, [thoughtHandler]);
            }
            else
            {
                flushForRead.Invoke(null, [pawnB]);
                flushForRead.Invoke(null, [pawnA]);
            }
            if (isMirrorField != null) isMirrorField.SetValue(null, false);
            Assert(GetRecomputed() == 2 && !(bool)isDirty.Invoke(null, [pawnA])! && !(bool)isDirty.Invoke(null, [pawnB])!,
                $"92g-8 Lazy thought-read hooks flush both Room B pawns exactly once (recomputed={GetRecomputed()})");

            // 5) Room rebuild (new Room instance at same cell with identical 21C) triggers invalidation + recompute on first read
            resetDiag.Invoke(null, null);
            var rebuiltRoomB = MakeRoom(202, 21.0f, 0.0f, outdoor: false);
            BindCellToRoom(cellB, rebuiltRoomB);
            bool rebuildFlush = (bool)flushForRead.Invoke(null, [pawnB])!;
            Assert(rebuildFlush && GetInvalidated() == 1 && GetRecomputed() == 1,
                $"92g-9 Room rebuild at same cell invalidates and recomputes pawnB once on first read (inv={GetInvalidated()}, rec={GetRecomputed()})");

            // 6) Outdoor room lazy invalidation: first call marks outdoor pawn only; micro-jitter marks 0; large shift marks outdoor pawn only
            resetDiag.Invoke(null, null);
            int outInit = (int)markOutdoor.Invoke(null, [testMap, 21.0f])!;
            int outJitter = (int)markOutdoor.Invoke(null, [testMap, 21.2f])!;
            Assert(outInit == 1 && outJitter == 0 && GetRecomputed() == 0 &&
                   (bool)isDirty.Invoke(null, [pawnOut])! && !(bool)isDirty.Invoke(null, [pawnB])!,
                $"92g-10 Outdoor lazy invalidation marks only outdoor pawn on init, 0 on jitter, 0 eager recomputes (init={outInit}, jitter={outJitter}, rec={GetRecomputed()})");
            flushForRead.Invoke(null, [pawnOut]);
            resetDiag.Invoke(null, null);
            int outShift = (int)markOutdoor.Invoke(null, [testMap, 5.0f])!;
            Assert(outShift == 1 && GetScanned() == 3 && GetInvalidated() == 1 && GetRecomputed() == 0,
                $"92g-11 Outdoor threshold shift invalidates only outdoor pawn without eager recompute (shift={outShift}, {GetScanned()}/{GetInvalidated()}/{GetRecomputed()})");
        }
    }
    finally
    {
        Current.Game = prevGame;
    }
}

Console.WriteLine($"ALL {passed} M3 SYNC CHECKS PASSED.");

sealed class DummyExposable : IExposable
{
    public int Count;
    public string Label = string.Empty;

    public void ExposeData()
    {
        Scribe_Values.Look(ref Count, "count", 0);
        Scribe_Values.Look(ref Label, "label", string.Empty);
    }
}

sealed class DummyProcessorLikeComp : ThingComp
{
    public int FuelTicks;
    public bool AutoMode;
    public string TargetQuality = "Normal";
    public float RuntimeSpeedFactor;
    public int PostDeSpawnCalls;
    public int PostSpawnSetupCalls;

    public override void PostSpawnSetup(bool respawningAfterLoad) => PostSpawnSetupCalls++;
    public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish) => PostDeSpawnCalls++;

    public override void PostExposeData()
    {
        Scribe_Values.Look(ref FuelTicks, "fuelTicks", 0);
        Scribe_Values.Look(ref AutoMode, "autoMode", false);
        Scribe_Values.Look(ref TargetQuality, "targetQuality", "Normal");
    }
}

sealed class DummySiblingComp : ThingComp
{
    public string SiblingTag = string.Empty;

    public override void PostExposeData()
    {
        Scribe_Values.Look(ref SiblingTag, "siblingTag", string.Empty);
    }
}

sealed class DummyModJob : Job, IExposable
{
    public int SeatIndex;
    public string ModeTag = string.Empty;

    public DummyModJob() { }
    public DummyModJob(JobDef def, LocalTargetInfo targetA) : base(def, targetA) { }

    public new void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref SeatIndex, "seatIndex", 0);
        Scribe_Values.Look(ref ModeTag, "modeTag", string.Empty);
    }
}

sealed class FakeChildRoleHandler(string loadId) : IThingHolder, ILoadReferenceable
{
    public IThingHolder? ParentHolder { get; set; }
    public string GetUniqueLoadID() => loadId;
    public ThingOwner? GetDirectlyHeldThings() => null;
    public void GetChildHolders(List<IThingHolder> outChildren) { }
}

sealed class FakeParentHolderThing : Building, IThingHolder
{
    public FakeChildRoleHandler? ChildHandler;
    public new IThingHolder? ParentHolder => null;
    public ThingOwner? GetDirectlyHeldThings() => null;
    public void GetChildHolders(List<IThingHolder> outChildren)
    {
        if (ChildHandler != null)
        {
            ChildHandler.ParentHolder = this;
            outChildren.Add(ChildHandler);
        }
    }
}

sealed class FakeTestFacilityComp : CompFacility
{
    public Thing? SimulatedTarget;
    public bool PostSpawnSetupCalled;

    public override void PostSpawnSetup(bool respawningAfterLoad)
    {
        PostSpawnSetupCalled = true;
    }

    public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
    {
        // Simulate CompFacility.PostDeSpawn relinking while parent is still in listerThings
        if (SimulatedTarget != null && !LinkedBuildings.Contains(SimulatedTarget))
            Notify_NewLink(SimulatedTarget);
    }
}

sealed class FakeReservationExposable : IExposable
{
    public Dictionary<FakeChildRoleHandler, int>? Claimants;
    private List<FakeChildRoleHandler>? _claimantKeys;
    private List<int>? _claimantValues;

    public void ExposeData()
    {
        Scribe_Collections.Look(ref Claimants, "claimants", LookMode.Reference, LookMode.Value, ref _claimantKeys, ref _claimantValues);
    }
}

sealed class FakePawnAndChunkRefExposable : IExposable
{
    public Pawn? TargetPawn;
    public Thing? ExactChunk;

    public void ExposeData()
    {
        Scribe_References.Look(ref TargetPawn, "targetPawn");
        Scribe_References.Look(ref ExactChunk, "exactChunk");
    }
}

sealed class FakeCachedCompBuilding : Building
{
    private DummyProcessorLikeComp? _cachedComp;

    public DummyProcessorLikeComp? CachedComp => _cachedComp ??= GetComp<DummyProcessorLikeComp>();
}

sealed class ConstantOneStatWorker : StatWorker
{
    public override float GetValueUnfinalized(StatRequest req, bool applyPostProcess = true) => 1f;
    public override void FinalizeValue(StatRequest req, ref float val, bool applyPostProcess) => val = 1f;
}

sealed class FakeEmbeddedTestPawn : Pawn
{
    public override void ExposeData()
    {
        Scribe_Defs.Look(ref def, "def");
        Scribe_Values.Look(ref thingIDNumber, "id", -1);
        Scribe_Values.Look(ref stackCount, "stackCount", 1);
        Scribe_Defs.Look(ref kindDef, "kindDef");
        bool isDead = health != null && Dead;
        Scribe_Values.Look(ref isDead, "isDead", false);
        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            health ??= new Pawn_HealthTracker(this);
            if (isDead)
            {
                health.SetDead();
            }
        }
    }
}

sealed class FakeAllegianceTestPawn : Pawn
{
    public override void ExposeData()
    {
        Scribe_Defs.Look(ref def, "def");
        Scribe_Values.Look(ref thingIDNumber, "id", -1);
        var fac = Faction;
        Scribe_References.Look(ref fac, "faction");
        Scribe_Defs.Look(ref kindDef, "kindDef");
    }
}

sealed class FakeSubVehiclePather
{
    public WorldPath? curPath;
}

sealed class FakeCustomPatherCaravan : Caravan
{
    public FakeSubVehiclePather? vehiclePather;
}

sealed class FakeCustomLetter : StandardLetter
{
    public string CustomBadge = string.Empty;
    public int BonusCharge;

    public override void ExposeData()
    {
        Scribe_Values.Look(ref ID, "id", 0);
        Scribe_Values.Look(ref CustomBadge, "customBadge", string.Empty);
        Scribe_Values.Look(ref BonusCharge, "bonusCharge", 0);
    }
}

sealed class FakeLifeStageSensitivePawn : Pawn
{
    public bool QueryLifeStageDuringPostLoad = true;
    public bool PostLoadThrew;
    public string PostLoadErr = string.Empty;

    public override void ExposeData()
    {
        Scribe_Defs.Look(ref def, "def");
        if (def != null)
            health ??= new Pawn_HealthTracker(this);
        Scribe_Values.Look(ref thingIDNumber, "id", -1);
        Scribe_Values.Look(ref stackCount, "stackCount", 1);
        var fac = Faction;
        Scribe_References.Look(ref fac, "faction");
        if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs || Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            typeof(Thing).GetField("factionInt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(this, fac);
        }
        Scribe_Defs.Look(ref kindDef, "kindDef");
        Scribe_Values.Look(ref QueryLifeStageDuringPostLoad, "queryOnPostLoad", true);
        Scribe_Deep.Look(ref ageTracker, "ageTracker", this);

        if (Scribe.mode == LoadSaveMode.PostLoadInit && QueryLifeStageDuringPostLoad && ageTracker != null)
        {
            try
            {
                // Simulates Pawn_IdeoTracker.ExposeData(PostLoadInit) -> Certainty -> ageTracker.CurLifeStageIndex
                // AFTER Pawn_AgeTracker.ExposeData(PostLoadInit) resets cachedLifeStageIndex = -1.
                typeof(Pawn_AgeTracker)
                    .GetField("cachedLifeStageIndex", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(ageTracker, -1);
                _ = ageTracker.CurLifeStageIndex;
            }
            catch (Exception ex)
            {
                PostLoadThrew = true;
                PostLoadErr = ex.ToString();
                throw;
            }
        }
    }
}

sealed class FakeTransporterHolderBuilding : Building, IThingHolder
{
    public ThingOwner<FakeLifeStageSensitivePawn> InnerContainer;

    public FakeTransporterHolderBuilding()
    {
        InnerContainer = new ThingOwner<FakeLifeStageSensitivePawn>(this, oneStackOnly: false, LookMode.Deep);
    }

    public ThingOwner GetDirectlyHeldThings() => InnerContainer;

    public void GetChildHolders(List<IThingHolder> outChildren)
    {
    }

    public override void ExposeData()
    {
        Scribe_Defs.Look(ref def, "def");
        Scribe_Values.Look(ref thingIDNumber, "id", -1);
        int hp = HitPoints;
        Scribe_Values.Look(ref hp, "health", 100);
        HitPoints = hp;
        var fac = Faction;
        Scribe_References.Look(ref fac, "faction");
        if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs || Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            typeof(Thing).GetField("factionInt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(this, fac);
        }
        Scribe_Deep.Look(ref InnerContainer, "innerContainer", this);
    }
}

sealed class FakeSingletonSubHandler : IExposable
{
    public static FakeSingletonSubHandler? Instance { get; private set; }
    public int Score;
    public string Tag = string.Empty;

    public FakeSingletonSubHandler()
    {
        if (Instance != null)
            throw new InvalidOperationException("Instance is not null when constructing FakeSingletonSubHandler.");
        Instance = this;
    }

    public static void ClearForHostSideBuild(FakeSingletonSubHandler liveClientInstance)
    {
        Instance = liveClientInstance;
    }

    public static void Reset() => Instance = null;

    public void ExposeData()
    {
        Scribe_Values.Look(ref Score, "score", 0);
        Scribe_Values.Look(ref Tag, "tag", string.Empty);
    }
}

sealed class FakeSingletonParentExposable : IExposable
{
    public FakeSingletonSubHandler? Handler;
    public bool ForceSkipSetOnLoad;

    public void ExposeData()
    {
        Scribe_Deep.Look(ref Handler, "handler");
    }
}

sealed class FakeForbiddableOverlayComp : ThingComp
{
    public bool Forbidden;
    public bool OverlayShown;
    public int UpdateOverlayHandleCalls;

    private void UpdateOverlayHandle()
    {
        UpdateOverlayHandleCalls++;
        OverlayShown = Forbidden;
    }
}

sealed class FakeDualOverlayComp : ThingComp
{
    public int UpdateOverlaysCalls;
    public int UpdateOverlayHandleCalls;

    private void UpdateOverlays() => UpdateOverlaysCalls++;
    private void UpdateOverlayHandle() => UpdateOverlayHandleCalls++;
}

sealed class FakeFactionAndThingRefExposable : IExposable
{
    public Faction? RefFaction;
    public Thing? RefThing;

    public void ExposeData()
    {
        Scribe_References.Look(ref RefFaction, "refFaction");
        Scribe_References.Look(ref RefThing, "refThing");
    }
}

sealed class FakeVisualRigComp : ThingComp
{
    public override List<PawnRenderNode> CompRenderNodes() => new();
    public override void CompTick() { }
}

sealed class FakeTickOnlyComp : ThingComp
{
    public override void CompTick() { }
}

sealed class FakeRenderOnlyComp : ThingComp
{
    public override List<PawnRenderNode> CompRenderNodes() => new();
}
