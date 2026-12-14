using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using RimStream.Mirror;
using RimStream.Net;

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

// 1. Protocol codec round-trip (Begin, Chunk, End) + bounds rejection
RunTest("ProtocolCodec_RoundTrip_And_Bounds", () =>
{
    var id = Guid.NewGuid();
    byte[] raw = Encoding.UTF8.GetBytes("<savegame><meta/><game><tick>12345</tick></game></savegame>");
    byte[] hash = SHA256.HashData(raw);

    var begin = new SnapshotBeginPayload(42L, id, raw.Length, SnapshotProtocol.DefaultChunkSize, 1, 12345, hash);
    byte[] bBytes = SnapshotProtocol.EncodeBegin(begin);
    Assert(SnapshotProtocol.TryDecodeBegin(bBytes, out var beginOut), "DecodeBegin failed");
    Assert(beginOut.HostEpoch == 42L && beginOut.SnapshotId == id && beginOut.HostTick == 12345 && beginOut.TotalBytes == raw.Length && beginOut.ChunkCount == 1, "Begin fields mismatch");
    Assert(beginOut.Sha256.AsSpan().SequenceEqual(hash), "Begin SHA-256 mismatch");

    byte[] cBytes = SnapshotProtocol.EncodeChunk(42L, id, 0, raw);
    Assert(SnapshotProtocol.TryDecodeChunk(cBytes, out var chunkOut), "DecodeChunk failed");
    Assert(chunkOut.HostEpoch == 42L && chunkOut.SnapshotId == id && chunkOut.ChunkIndex == 0 && chunkOut.Data.AsSpan().SequenceEqual(raw), "Chunk mismatch");

    var end = new SnapshotEndPayload(42L, id, 12345, hash);
    byte[] eBytes = SnapshotProtocol.EncodeEnd(end);
    Assert(SnapshotProtocol.TryDecodeEnd(eBytes, out var endOut), "DecodeEnd failed");
    Assert(endOut.HostEpoch == 42L && endOut.SnapshotId == id && endOut.HostTick == 12345 && endOut.Sha256.AsSpan().SequenceEqual(hash), "End mismatch");

    Assert(!SnapshotProtocol.TryDecodeBegin(bBytes.AsSpan(0, 10), out _), "Truncated Begin should fail");
    Assert(!SnapshotProtocol.TryDecodeChunk(cBytes.AsSpan(0, 10), out _), "Truncated Chunk should fail");
    Assert(!SnapshotProtocol.TryDecodeEnd(eBytes.AsSpan(0, 10), out _), "Truncated End should fail");
});

// 2. Multi-chunk paced transfer + SHA-256 verify
RunTest("MultiChunk_PacedTransfer_And_SHA256Verify", () =>
{
    byte[] payload = new byte[700 * 1024];
    RandomNumberGenerator.Fill(payload);

    var sender = new SnapshotSender();
    var receiver = new SnapshotReceiver();
    receiver.BindEpoch(1001L);

    CompletedSnapshot? completed = null;
    string? failure = null;
    receiver.SnapshotCompleted += s => completed = s;
    receiver.SnapshotFailed += r => failure = r;

    sender.QueueSnapshot(peerId: 7, hostEpoch: 1001L, hostTick: 88888, snapshotBytes: payload);
    int packetsSent = 0;
    for (int i = 0; i < 20 && sender.ActiveTransferCount > 0; i++)
    {
        sender.Pump((peerId, type, data) =>
        {
            Assert(peerId == 7, "Unexpected peerId");
            packetsSent++;
            receiver.HandlePacket(type, data);
            return true;
        });
    }

    Assert(failure == null && completed.HasValue, $"Transfer failed: {failure}");
    Assert(completed!.Value.Data.AsSpan().SequenceEqual(payload), "Payload mismatch");
    Assert(packetsSent == 5, $"Expected 5 packets, got {packetsSent}");
});

// 3. Backpressure retry
RunTest("Sender_Backpressure_Retry_NoDataLoss", () =>
{
    byte[] payload = new byte[600 * 1024];
    RandomNumberGenerator.Fill(payload);

    var sender = new SnapshotSender();
    var receiver = new SnapshotReceiver();
    receiver.BindEpoch(2002L);

    CompletedSnapshot? completed = null;
    receiver.SnapshotCompleted += s => completed = s;

    sender.QueueSnapshot(3, 2002L, 123, payload);
    int attempts = 0;
    for (int i = 0; i < 40 && sender.ActiveTransferCount > 0; i++)
    {
        sender.Pump((_, type, data) =>
        {
            attempts++;
            if (attempts % 2 == 1) return false;
            receiver.HandlePacket(type, data);
            return true;
        });
    }

    Assert(completed.HasValue && completed.Value.Data.AsSpan().SequenceEqual(payload), "Backpressure retry corrupted data");
});

// 4. Tampered chunk rejected by SHA-256
RunTest("Receiver_Rejects_TamperedChunk_SHA256Mismatch", () =>
{
    byte[] payload = Encoding.UTF8.GetBytes(new string('A', 300 * 1024));
    var sender = new SnapshotSender();
    var receiver = new SnapshotReceiver();
    receiver.BindEpoch(3003L);

    bool completed = false;
    string? failReason = null;
    receiver.SnapshotCompleted += _ => completed = true;
    receiver.SnapshotFailed += r => failReason = r;

    sender.QueueSnapshot(1, 3003L, 55, payload);
    bool tampered = false;
    while (sender.ActiveTransferCount > 0)
    {
        sender.Pump((_, type, data) =>
        {
            byte[] copy = data.ToArray();
            if (type == PacketType.WorldSnapshotChunk && !tampered)
            {
                copy[^1] ^= 0xFF;
                tampered = true;
            }
            receiver.HandlePacket(type, copy);
            return true;
        });
    }

    Assert(!completed && failReason != null && failReason.Contains("SHA-256", StringComparison.OrdinalIgnoreCase), "Tampered chunk must fail SHA-256");
});

// 5. Out-of-order chunk rejected
RunTest("Receiver_Rejects_OutOfOrderChunk", () =>
{
    var id = Guid.NewGuid();
    byte[] full = new byte[300 * 1024];
    byte[] hash = SHA256.HashData(full);

    var receiver = new SnapshotReceiver();
    receiver.BindEpoch(4004L);

    string? failReason = null;
    receiver.SnapshotFailed += r => failReason = r;

    receiver.HandlePacket(PacketType.WorldSnapshotBegin, SnapshotProtocol.EncodeBegin(new SnapshotBeginPayload(4004L, id, full.Length, SnapshotProtocol.DefaultChunkSize, 2, 10, hash)));
    receiver.HandlePacket(PacketType.WorldSnapshotChunk, SnapshotProtocol.EncodeChunk(4004L, id, 1, new byte[44 * 1024]));

    Assert(failReason != null && failReason.Contains("Out-of-order", StringComparison.OrdinalIgnoreCase), "Out-of-order chunk must fail");
});

// 6. Stale HostEpoch dropped
RunTest("Receiver_Drops_StaleHostEpoch", () =>
{
    var id = Guid.NewGuid();
    byte[] raw = Encoding.UTF8.GetBytes("<savegame/>");
    byte[] hash = SHA256.HashData(raw);

    var receiver = new SnapshotReceiver();
    receiver.BindEpoch(5005L);

    bool fired = false;
    receiver.SnapshotCompleted += _ => fired = true;
    receiver.SnapshotFailed += _ => fired = true;

    receiver.HandlePacket(PacketType.WorldSnapshotBegin, SnapshotProtocol.EncodeBegin(new SnapshotBeginPayload(9999L, id, raw.Length, SnapshotProtocol.DefaultChunkSize, 1, 1, hash)));
    Assert(!receiver.IsReceiving && !fired, "Stale epoch must be ignored");
});

// 7. Peer disconnect cancels transfer
RunTest("Sender_CancelPeer_DropsTransfer", () =>
{
    byte[] payload = new byte[600 * 1024];
    var sender = new SnapshotSender();
    sender.QueueSnapshot(10, 6006L, 1, payload);
    sender.QueueSnapshot(20, 6006L, 1, payload);
    sender.CancelPeer(10);
    Assert(sender.ActiveTransferCount == 1, "Expected 1 remaining transfer");
});

// 8. DefCatalogCodec round-trip (full & incremental) and invalid rejection
RunTest("DefCatalogCodec_RoundTrip_And_RejectsInvalid", () =>
{
    var payload = new DefCatalogPayload(
        HostEpoch: 777L,
        IsFullSnapshotCatalog: true,
        MissingModNames: ["Vehicle Framework", "Milira Race"],
        Entries:
        [
            new SurrogateDefEntry(
                SurrogateDefKind.Thing,
                "VVE_Bunsen",
                12345,
                "Bunsen",
                Category: 2,
                SizeX: 3,
                SizeZ: 5,
                Passability: 2,
                AltitudeLayer: 10,
                FillPercent: 0.75f,
                StackLimit: 1,
                MaxHitPoints: 450,
                ColorRgba: 0x336699FFu,
                Flags: (ushort)(SurrogateThingFlags.Selectable | SurrogateThingFlags.IsVehicle),
                RelatedDefName: "VVE_BunsenKind"),
            new SurrogateDefEntry(
                SurrogateDefKind.Terrain,
                "Milira_Floor",
                23456,
                "Milira Tile",
                Category: 0,
                SizeX: 1,
                SizeZ: 1,
                Passability: 0,
                AltitudeLayer: 0,
                FillPercent: 0f,
                StackLimit: 1,
                MaxHitPoints: 0,
                ColorRgba: 0xFFD700FFu,
                Flags: 0,
                RelatedDefName: string.Empty)
        ],
        OmittedDefNames: ["Mod_QuestDef", "Mod_ResearchProject", "Mod_Ability"],
        GridHashTable:
        [
            new GridHashMapping(SurrogateDefKind.Terrain, 23456, "Milira_Floor"),
            new GridHashMapping(SurrogateDefKind.Thing, 54321, "GraniteWall")
        ]);

    byte[] wire = DefCatalogCodec.Encode(payload);
    Assert(DefCatalogCodec.TryDecode(wire, out var decoded) && decoded != null, "TryDecode failed");
    Assert(decoded!.HostEpoch == 777L && decoded.IsFullSnapshotCatalog, "Epoch or Full flag mismatch");
    Assert(decoded.MissingModNames.Count == 2 && decoded.MissingModNames[0] == "Vehicle Framework", "MissingModNames mismatch");
    Assert(decoded.Entries.Count == 2 && decoded.Entries[0].DefName == "VVE_Bunsen" && decoded.Entries[0].SizeX == 3 && decoded.Entries[0].SizeZ == 5, "Entries mismatch");
    Assert((decoded.Entries[0].Flags & (ushort)SurrogateThingFlags.IsVehicle) != 0, "Flags mismatch");
    Assert(decoded.OmittedDefNames.Count == 3 && decoded.OmittedDefNames[2] == "Mod_Ability", "OmittedDefNames mismatch");
    Assert(decoded.GridHashTable.Count == 2 && decoded.GridHashTable[1].HostShortHash == 54321, "GridHashTable mismatch");

    Assert(!DefCatalogCodec.TryDecode(wire.AsSpan(0, 12), out _), "Truncated DefCatalog should fail");
    byte[] badVer = wire.ToArray();
    badVer[0] = 99;
    Assert(!DefCatalogCodec.TryDecode(badVer, out _), "Wrong WireVersion should fail");
    byte[] trailing = new byte[wire.Length + 1];
    Buffer.BlockCopy(wire, 0, trailing, 0, wire.Length);
    Assert(!DefCatalogCodec.TryDecode(trailing, out _), "Trailing garbage should fail");
});

// 9. MirrorXmlSanitizer handles missing classes, dictionaries, unsafe lists, BodyDef parts, PlanetLayers & Base64 grids
RunTest("MirrorXmlSanitizer_FullSanitizationSuite", () =>
{
    static byte[] DeflateCompress(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    static byte[] DeflateDecompress(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var ds = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        ds.CopyTo(output);
        return output.ToArray();
    }

    byte[] plainTerrainBytes = new byte[4];
    BinaryPrimitives.WriteUInt16LittleEndian(plainTerrainBytes.AsSpan(0, 2), 111); // host ModTerrain -> client 1110
    BinaryPrimitives.WriteUInt16LittleEndian(plainTerrainBytes.AsSpan(2, 2), 222); // host collision -> client 2220
    string plainTerrainB64 = Convert.ToBase64String(plainTerrainBytes);

    byte[] compressedRoofBytes = new byte[4];
    BinaryPrimitives.WriteUInt16LittleEndian(compressedRoofBytes.AsSpan(0, 2), 0);
    BinaryPrimitives.WriteUInt16LittleEndian(compressedRoofBytes.AsSpan(2, 2), 333);
    string deflatedRoofB64 = Convert.ToBase64String(DeflateCompress(compressedRoofBytes));

    string xml = $@"<savegame><game>
      <components>
        <li Class=""Vanilla.Comp"" />
        <li Class=""MissingMod.GameComp""><secret>1</secret></li>
      </components>
      <customManager Class=""MissingMod.CustomManager""><x>42</x></customManager>
      <world>
        <grid>
          <planetLayers>
            <keys><li>0</li><li>1</li></keys>
            <values>
              <li Class=""SurfaceLayer""><def>Surface</def><isRootSurface>True</isRootSurface><layerId>0</layerId>
                <connections><keys><li>PlanetLayer_1</li></keys><values><li><fuelCost>1</fuelCost></li></values></connections>
                <zoomOutToLayer>PlanetLayer_1</zoomOutToLayer>
              </li>
              <li Class=""OrbitLayer""><def>Orbit</def><isRootSurface>False</isRootSurface><layerId>1</layerId></li>
            </values>
          </planetLayers>
        </grid>
        <worldObjects>
          <li Class=""Settlement""><tile>100,0</tile></li>
          <li Class=""OrbitSite""><tile>5,1</tile></li>
        </worldObjects>
      </world>
      <maps><li>
        <things>
          <li Class=""Vehicles.VehiclePawn""><def>VVE_Bunsen</def>
            <health><hediffSet><hediffs>
              <li Class=""MissingMod.Hediff""><def>MissingHediff</def><part><body>MissingBody</body><index>4</index></part></li>
            </hediffs></hediffSet></health>
            <abilities><abilities>
              <li><def>Mod_Ability</def></li>
              <li><def>Vanilla_Ability</def></li>
            </abilities></abilities>
          </li>
          <li Class=""MissingMod.TransientMote""><def>Mod_TransientMote</def></li>
        </things>
        <terrainGrid>
          <topGrid>{plainTerrainB64}</topGrid>
        </terrainGrid>
        <roofGrid>
          <roofsDeflate>{deflatedRoofB64}</roofsDeflate>
        </roofGrid>
        <researchManager><progress>
          <keys><li>Mod_Research</li><li>VanillaBiomeA</li><li>ModBiome1</li><li>ModBiome2</li></keys>
          <values><li>0.5</li><li>1.0</li><li>0.2</li><li>0.8</li></values>
        </progress></researchManager>
      </li></maps>
    </game></savegame>";

    var ctx = new MirrorXmlSanitizerContext
    {
        TypeExists = t => t is "Vanilla.Comp" or "SurfaceLayer" or "Settlement" or "Building" or "Pawn" or "Hediff",
        ResolveMissingClass = (cls, parent, defName) => cls switch
        {
            "Vehicles.VehiclePawn" => "Pawn",
            "MissingMod.Hediff" => "Hediff",
            _ => null
        },
        RemapShortHash = (kind, h) => (kind, h) switch
        {
            (SurrogateDefKind.Terrain, 111) => 1110,
            (SurrogateDefKind.Terrain, 222) => 2220,
            (SurrogateDefKind.Roof, 333) => 3330,
            _ => h
        },
        IsOmittedDefName = d => d is "Mod_Ability" or "Mod_TransientMote" or "Mod_Research",
        TryGetFallbackDefName = d => d is "ModBiome1" or "ModBiome2" ? "TemperateForest" : null,
        BodyDefExists = b => b == "Human",
        PlanetLayerDefExists = l => l == "Surface"
    };

    byte[] outBytes = MirrorXmlSanitizer.SanitizeXmlBytes(Encoding.UTF8.GetBytes(xml), ctx, out var stats);
    var doc = new XmlDocument();
    doc.LoadXml(Encoding.UTF8.GetString(outBytes));

    Assert(stats.PlanetLayersPruned == 1, $"Expected 1 planetLayer pruned, got {stats.PlanetLayersPruned}");
    Assert(stats.MissingClassesRewritten == 2, $"Expected 2 rewritten classes, got {stats.MissingClassesRewritten}");
    Assert(stats.MissingStandaloneNulled == 1, $"Expected 1 standalone nulled, got {stats.MissingStandaloneNulled}");
    Assert(stats.BodyPartsPruned == 1, $"Expected 1 body part pruned, got {stats.BodyPartsPruned}");
    Assert(stats.GridsRemapped == 2, $"Expected 2 grids remapped, got {stats.GridsRemapped}");

    // Check components only has Vanilla.Comp
    var comps = doc.SelectNodes("//game/components/li")!;
    Assert(comps.Count == 1 && comps[0]!.Attributes!["Class"]!.Value == "Vanilla.Comp", "Missing GameComponent not removed");

    // Check standalone customManager has IsNull="True" and no Class
    var customMgr = doc.SelectSingleNode("//game/customManager")!;
    Assert(customMgr.Attributes!["Class"] == null && customMgr.Attributes!["IsNull"]?.Value == "True", "Standalone node should be nulled");

    // Check PlanetLayer 1, its connection, zoomOutToLayer ref, and worldObject on layer 1 all sanitized
    Assert(doc.SelectNodes("//planetLayers/keys/li")!.Count == 1, "Orbit layer not removed");
    Assert(doc.SelectNodes("//connections/keys/li")!.Count == 0, "Dangling layer connection not removed");
    Assert(doc.SelectSingleNode("//zoomOutToLayer")!.InnerText == "null", "zoomOutToLayer not reset to null");
    Assert(doc.SelectNodes("//worldObjects/li")!.Count == 1, "Orbit worldObject not pruned");

    // Check VehiclePawn downgraded to Pawn, Hediff downgraded to Hediff without <part>, TransientMote removed, Mod_Ability pruned
    var things = doc.SelectNodes("//things/li")!;
    Assert(things.Count == 1 && things[0]!.Attributes!["Class"]!.Value == "Pawn", "VehiclePawn should downgrade to Pawn");
    var hediff = doc.SelectSingleNode("//hediffs/li")!;
    Assert(hediff.Attributes!["Class"]!.Value == "Hediff" && hediff["part"] == null, "Hediff downgrade or <part> removal failed");
    var abilities = doc.SelectNodes("//abilities/abilities/li")!;
    Assert(abilities.Count == 1 && abilities[0]!["def"]!.InnerText == "Vanilla_Ability", "Mod_Ability not pruned");

    // Check research progress dictionary pruned Mod_Research and deduped ModBiome2->TemperateForest keeping VanillaBiomeA + 1 TemperateForest
    var dictKeys = doc.SelectNodes("//researchManager/progress/keys/li")!;
    var dictVals = doc.SelectNodes("//researchManager/progress/values/li")!;
    Assert(dictKeys.Count == 2 && dictVals.Count == 2, $"Expected 2 surviving dict entries, got {dictKeys.Count}");
    Assert(dictKeys[0]!.InnerText == "VanillaBiomeA" && dictKeys[1]!.InnerText == "ModBiome1", "Dict key pruning/dedup wrong");

    // Check remapped plain and compressed ushort grids
    byte[] remappedTerrain = Convert.FromBase64String(doc.SelectSingleNode("//terrainGrid/topGrid")!.InnerText);
    Assert(BinaryPrimitives.ReadUInt16LittleEndian(remappedTerrain.AsSpan(0, 2)) == 1110 &&
           BinaryPrimitives.ReadUInt16LittleEndian(remappedTerrain.AsSpan(2, 2)) == 2220, "Plain terrain grid remap wrong");

    byte[] remappedRoof = DeflateDecompress(Convert.FromBase64String(doc.SelectSingleNode("//roofGrid/roofsDeflate")!.InnerText));
    Assert(BinaryPrimitives.ReadUInt16LittleEndian(remappedRoof.AsSpan(0, 2)) == 0 &&
           BinaryPrimitives.ReadUInt16LittleEndian(remappedRoof.AsSpan(2, 2)) == 3330, "Deflate roof grid remap wrong");

    // Check UTF-8 BOM snapshot bytes (matches RimWorld ScribeSaver.InitSaving output) sanitize cleanly
    byte[] bomPrefix = [0xEF, 0xBB, 0xBF];
    byte[] declBody = System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + xml);
    byte[] bomInput = new byte[bomPrefix.Length + declBody.Length];
    Buffer.BlockCopy(bomPrefix, 0, bomInput, 0, bomPrefix.Length);
    Buffer.BlockCopy(declBody, 0, bomInput, bomPrefix.Length, declBody.Length);
    byte[] bomOutBytes = MirrorXmlSanitizer.SanitizeXmlBytes(bomInput, ctx, out var bomStats);
    string bomOutStr = System.Text.Encoding.UTF8.GetString(bomOutBytes);
    Assert(bomOutStr.StartsWith("<?xml", StringComparison.Ordinal) && bomOutStr.Contains("encoding=\"utf-8\"", StringComparison.OrdinalIgnoreCase),
        "SanitizeXmlBytes must preserve utf-8 declaration and strip BOM cleanly");
    Assert(bomStats.MissingClassesRewritten >= 1 && bomStats.GridsRemapped == 2, "BOM sanitization stats mismatch");
});

// 10. MirrorXmlSanitizer handles DLC Assembly-CSharp classes, container callbacks, tag fallbacks, and curDriver/curJob nulling
RunTest("MirrorXmlSanitizer_ExtendedDlcAndContainerPruning", () =>
{
    string xml = @"<savegame><game>
      <tutor><learningReadout><activeConcepts><li>ModConcept</li><li>VanillaConcept</li></activeConcepts><selectedConcept>ModConcept</selectedConcept></learningReadout></tutor>
      <scenario><parts>
        <li Class=""ScenPart_PlanetLayer""><layer>Orbit</layer><settingsDef>OrbitSettings</settingsDef></li>
        <li Class=""ScenPart_ConfigPage_ConfigureStartingPawns""><def>ConfigurePawns</def></li>
      </parts></scenario>
      <entityCodex><hiddenCategories><keys><li>ModCat</li><li>VanillaCat</li></keys><values><li>True</li><li>False</li></values></hiddenCategories></entityCodex>
      <researchManager><progress><keys><li>DlcResearch</li><li>CoreResearch</li></keys><values><li>0.5</li><li>1.0</li></values></progress></researchManager>
      <drugPolicyDatabase><policies><li><drugs>
        <li><drug>ModDrug</drug><allowedForJoy>True</allowedForJoy></li>
        <li><drug>SmokeleafJoint</drug><allowedForJoy>True</allowedForJoy></li>
      </drugs></li></policies></drugPolicyDatabase>
      <ideoManager><ideos><li>
        <culture>ModCulture</culture>
        <thingStyleCategories><li><category>ModStyle</category></li><li><category>Rustic</category></li></thingStyleCategories>
        <precepts>
          <li Class=""Precept_GravshipLaunch""><def>GravshipLaunch</def></li>
          <li Class=""Precept""><def>VanillaPrecept</def></li>
        </precepts>
      </li></ideos></ideoManager>
      <components><li Class=""GameComponent_Anomaly""><monolith>Thing_VoidMonolith43247</monolith></li></components>
      <maps><li><things>
        <thing Class=""Missing.MapThing""><def>OmittedMapThingDef</def></thing>
        <li Class=""Building_VoidMonolith""><def>VoidMonolith</def></li>
        <li Class=""Pawn""><def>Human</def>
          <story><childhood>MiliraChild</childhood><adulthood>MiliraAdult</adulthood></story>
          <health><hediffSet><hediffs>
            <li Class=""Hediff_Injury""><def>Cut</def><part><body>MiliraBody</body><index>3</index></part></li>
            <li Class=""Hediff_Injury""><def>Cut</def><part><body>Human</body><index>0</index></part></li>
          </hediffs></hediffSet></health>
          <needs><needs><li><def>ModNeed</def></li><li><def>Food</def></li></needs></needs>
          <royalty><titles><li><def>ModTitle</def></li></titles></royalty>
          <mechanitor><controlGroups /></mechanitor>
          <jobs><curJob><def>Wait</def></curJob><curDriver Class=""MissingMod.JobDriver"" /></jobs>
        </li>
      </things></li></maps>
    </game></savegame>";

    var ctx = new MirrorXmlSanitizerContext
    {
        IsOmittedDefName = d => d == "OmittedMapThingDef",
        TypeExists = t => t is "Precept_GravshipLaunch" or "Precept" or "Building_VoidMonolith" or "Building" or "Pawn" or "ScenPart_PlanetLayer" or "ScenPart_ConfigPage_ConfigureStartingPawns" or "GameComponent_Anomaly" or "Hediff_Injury",
        BodyDefExists = b => b == "Human",
        PlanetLayerDefExists = l => l == "Surface",
        DictionaryKeyExists = (dict, k) => (dict, k) switch
        {
            ("hiddenCategories", "ModCat") => false,
            ("progress", "DlcResearch") => false,
            _ => true
        },
        DefExistsForContainer = (container, d) => (container, d) switch
        {
            ("activeConcepts", "ModConcept") => false,
            ("parts_settingsDef", "OrbitSettings") => false,
            ("drugs", "ModDrug") => false,
            ("thingStyleCategories", "ModStyle") => false,
            ("precepts", "GravshipLaunch") => false,
            ("needs", "ModNeed") => false,
            ("titles", "ModTitle") => false,
            _ => true
        },
        ResolveTagTextFallback = (tag, val) => (tag, val) switch
        {
            ("childhood", "MiliraChild") => "CoreChild",
            ("adulthood", "MiliraAdult") => "CoreAdult",
            ("culture", "ModCulture") => "Astropolitan",
            ("selectedConcept", "ModConcept") => "__NULL__",
            _ => null
        },
        GetSurrogateThingClass = d => d == "VoidMonolith" ? "Verse.Building" : null,
        ShouldNullElementByTag = tag => tag is "mechanitor" or "monolith"
    };

    string outXml = MirrorXmlSanitizer.SanitizeXmlString(xml, ctx, out _);
    var doc = new XmlDocument();
    doc.LoadXml(outXml);

    Assert(doc.SelectNodes("//activeConcepts/li")!.Count == 1 && doc.SelectSingleNode("//activeConcepts/li")!.InnerText == "VanillaConcept", "activeConcepts not pruned");
    Assert(doc.SelectSingleNode("//selectedConcept")!.Attributes!["IsNull"]?.Value == "True", "selectedConcept not nulled");
    Assert(doc.SelectNodes("//scenario/parts/li")!.Count == 1, "Orbit ScenPart_PlanetLayer not pruned");
    Assert(doc.SelectNodes("//hiddenCategories/keys/li")!.Count == 1 && doc.SelectSingleNode("//hiddenCategories/keys/li")!.InnerText == "VanillaCat", "hiddenCategories not pruned");
    Assert(doc.SelectNodes("//researchManager/progress/keys/li")!.Count == 1 && doc.SelectSingleNode("//researchManager/progress/keys/li")!.InnerText == "CoreResearch", "progress not pruned");
    Assert(doc.SelectNodes("//drugs/li")!.Count == 1 && doc.SelectSingleNode("//drugs/li/drug")!.InnerText == "SmokeleafJoint", "drugs not pruned");
    Assert(doc.SelectSingleNode("//ideoManager/ideos/li/culture")!.InnerText == "Astropolitan", "culture not rewritten");
    Assert(doc.SelectNodes("//thingStyleCategories/li")!.Count == 1, "thingStyleCategories not pruned");
    Assert(doc.SelectNodes("//precepts/li")!.Count == 1 && doc.SelectSingleNode("//precepts/li/def")!.InnerText == "VanillaPrecept", "Precept_GravshipLaunch not pruned");
    Assert(doc.SelectSingleNode("//things/li[def='VoidMonolith']")!.Attributes!["Class"]!.Value == "Verse.Building", "VoidMonolith Class not downgraded");
    Assert(doc.SelectSingleNode("//story/childhood")!.InnerText == "CoreChild" && doc.SelectSingleNode("//story/adulthood")!.InnerText == "CoreAdult", "Backstories not rewritten");
    Assert(doc.SelectNodes("//needs/needs/li")!.Count == 1 && doc.SelectSingleNode("//needs/needs/li/def")!.InnerText == "Food", "needs not pruned");
    Assert(doc.SelectNodes("//royalty/titles/li")!.Count == 0, "titles not pruned");
    Assert(doc.SelectNodes("//things/thing")!.Count == 0, "Missing-mod <things><thing> element not removed");
    Assert(doc.SelectSingleNode("//mechanitor")!.Attributes!["IsNull"]?.Value == "True", "mechanitor not nulled");
    Assert(doc.SelectSingleNode("//jobs/curDriver")!.Attributes!["IsNull"]?.Value == "True", "curDriver not nulled");
    Assert(doc.SelectSingleNode("//jobs/curJob")!.Attributes!["IsNull"]?.Value == "True", "sibling curJob not nulled when curDriver nulled");
    Assert(doc.SelectSingleNode("//monolith")!.Attributes!["IsNull"]?.Value == "True", "monolith ref not nulled");
    Assert(doc.SelectNodes("//hediffs/li")!.Count == 1 && doc.SelectSingleNode("//hediffs/li/part/body")!.InnerText == "Human", "Hediff_Injury with missing BodyDef not pruned");
});

RunTest("DefCatalogV2_ClassAncestry_And_ExtendedGridTags_Remap", () =>
{
    var catalog = new DefCatalogPayload(
        HostEpoch: 7777L,
        IsFullSnapshotCatalog: true,
        MissingModNames: new[] { "VFE.Vehicles", "CustomBiomesMod" },
        Entries: Array.Empty<SurrogateDefEntry>(),
        OmittedDefNames: Array.Empty<string>(),
        GridHashTable: new[]
        {
            new GridHashMapping(SurrogateDefKind.Thing, 3001, "DeepUranium"),
            new GridHashMapping(SurrogateDefKind.Road, 4001, "AncientAsphaltHighway"),
            new GridHashMapping(SurrogateDefKind.River, 5001, "Creek"),
            new GridHashMapping(SurrogateDefKind.TileMutator, 6001, "DryLake")
        },
        HostClassAncestry: new[]
        {
            new ClassAncestryEntry("CustomMod.SuperTurret", new[] { "CustomMod.BaseTurret", "RimWorld.Building_TurretGun", "Verse.Building" }),
            new ClassAncestryEntry("Vehicles.VehiclePawn", new[] { "Verse.Pawn", "Verse.ThingWithComps" })
        });

    byte[] wire = DefCatalogCodec.Encode(catalog);
    Assert(DefCatalogCodec.TryDecode(wire, out var dec) && dec != null, "DefCatalogV2 must decode");
    Assert(dec!.GridHashTable.Count == 4 && dec.GridHashTable[1].Kind == SurrogateDefKind.Road, "Road/River/TileMutator grid hashes must survive wire roundtrip");
    Assert(dec.HostClassAncestry != null && dec.HostClassAncestry.Count == 2 &&
           dec.HostClassAncestry[0].TypeFullName == "CustomMod.SuperTurret" &&
           dec.HostClassAncestry[0].AncestorFullNames.Count == 3 &&
           dec.HostClassAncestry[1].AncestorFullNames[0] == "Verse.Pawn",
        "HostClassAncestry must survive wire roundtrip");

    // Verify defGrid, tileRoadDef, tileRiverDef, tileMutatorDefs Base64 ushort grids + ancestry-driven Class rewrite
    static string EncodeUshortBase64(params ushort[] vals)
    {
        byte[] bytes = new byte[vals.Length * 2];
        for (int i = 0; i < vals.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), vals[i]);
        return Convert.ToBase64String(bytes);
    }

    string defB64 = EncodeUshortBase64(3001, 0);
    string roadB64 = EncodeUshortBase64(4001);
    string riverB64 = EncodeUshortBase64(5001);
    string mutB64 = EncodeUshortBase64(6001);

    string xml =
        "<savegame><world>" +
        $"<tileRoadDef>{roadB64}</tileRoadDef>" +
        $"<tileRiverDef>{riverB64}</tileRiverDef>" +
        $"<tileMutatorDefs>{mutB64}</tileMutatorDefs>" +
        "</world><map><deepResourceGrid>" +
        $"<defGrid>{defB64}</defGrid>" +
        "</deepResourceGrid><things>" +
        "<li Class=\"CustomMod.SuperTurret\"><def>SomeTurret</def></li>" +
        "</things></map></savegame>";

    var ancestryLookup = (dec.HostClassAncestry ?? throw new InvalidOperationException("Missing ancestry")).ToDictionary(a => a.TypeFullName, a => a.AncestorFullNames, StringComparer.Ordinal);
    var ctx = new MirrorXmlSanitizerContext
    {
        TypeExists = t => t is "RimWorld.Building_TurretGun" or "Verse.Building" or "Verse.Pawn",
        ResolveMissingClass = (cls, _, _) =>
        {
            if (ancestryLookup.TryGetValue(cls, out var ancs))
            {
                for (int i = 0; i < ancs.Count; i++)
                {
                    if (ancs[i] is "RimWorld.Building_TurretGun" or "Verse.Building" or "Verse.Pawn")
                        return ancs[i];
                }
            }
            return null;
        },
        RemapShortHash = (kind, hash) => (kind, hash) switch
        {
            (SurrogateDefKind.Thing, 3001) => 777,
            (SurrogateDefKind.Road, 4001) => 111,
            (SurrogateDefKind.River, 5001) => 222,
            (SurrogateDefKind.TileMutator, 6001) => 0,
            _ => hash
        }
    };

    string outXml = MirrorXmlSanitizer.SanitizeXmlString(xml, ctx, out var stats);
    var doc = new XmlDocument();
    doc.LoadXml(outXml);

    Assert(stats.GridsRemapped == 4, $"Expected 4 remapped grids (actual={stats.GridsRemapped})");
    Assert(doc.SelectSingleNode("//things/li")!.Attributes!["Class"]!.Value == "RimWorld.Building_TurretGun",
        "Missing mod class must resolve via closest concrete HostClassAncestry ancestor");

    byte[] outDefBytes = Convert.FromBase64String(doc.SelectSingleNode("//defGrid")!.InnerText);
    byte[] outRoadBytes = Convert.FromBase64String(doc.SelectSingleNode("//tileRoadDef")!.InnerText);
    byte[] outRiverBytes = Convert.FromBase64String(doc.SelectSingleNode("//tileRiverDef")!.InnerText);
    byte[] outMutBytes = Convert.FromBase64String(doc.SelectSingleNode("//tileMutatorDefs")!.InnerText);
    Assert(BinaryPrimitives.ReadUInt16LittleEndian(outDefBytes.AsSpan(0, 2)) == 777 &&
           BinaryPrimitives.ReadUInt16LittleEndian(outRoadBytes) == 111 &&
           BinaryPrimitives.ReadUInt16LittleEndian(outRiverBytes) == 222 &&
           BinaryPrimitives.ReadUInt16LittleEndian(outMutBytes) == 0,
        "defGrid / tileRoadDef / tileRiverDef / tileMutatorDefs shortHashes must remap accurately");
});

Console.WriteLine($"MirrorChecks: {passed}/{passed + failed} passed.");
return failed == 0 ? 0 : 1;
