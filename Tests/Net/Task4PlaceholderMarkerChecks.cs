using System.Text;
using RimCoop.Net;

internal static class Task4PlaceholderMarkerChecks
{
    private static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException("T4-08C PlaceholderMarker net check failed: " + label);
        Console.WriteLine($"PASS: [T4-08C] {label}");
    }

    public static int RunAll()
    {
        int count = 0;
        void AssertStep(bool ok, string msg) { Check(ok, msg); count++; }

        // 1. PacketType.PlaceholderMarkerSync (49) descriptor contract
        AssertStep((byte)PacketType.PlaceholderMarkerSync == 49,
            "PacketType.PlaceholderMarkerSync wire byte value is 49");
        AssertStep(PacketDescriptor.TryGet(PacketType.PlaceholderMarkerSync, out var meta) &&
                   !meta.IsControl &&
                   meta.Direction == PacketDirection.HostToClient &&
                   meta.DeferDuringSnapshotLoad &&
                   meta.RequiresMirrorReady,
            "PlaceholderMarkerSync PacketDescriptor enforces HostToClient, DeferDuringSnapshotLoad, and RequiresMirrorReady");

        // 2. Mixed Upsert + Remove batch round-trip + UTF-8 multi-byte safe truncation
        string oversizedLabel = new string('龙', 120); // 360 UTF-8 bytes > MaxTextBytes (256)
        var batch = new PlaceholderMarkerBatchPayload(
            HostEpoch: 708L,
            MapId: 9,
            MapGeneration: 2,
            Entries:
            [
                new PlaceholderMarkerWireEntry(
                    PlaceholderMarkerOp.Upsert,
                    ThingId: 4101,
                    Revision: 11UL,
                    PosX: 128,
                    PosZ: 96,
                    Rot4: 2,
                    SizeX: 3,
                    SizeZ: 2,
                    Category: 3,
                    Reason: PlaceholderMarkerReason.MissingPackage,
                    DefName: "ModReactor_Heavy",
                    Label: oversizedLabel,
                    SourcePackageName: "author.heavyreactor"),
                new PlaceholderMarkerWireEntry(
                    PlaceholderMarkerOp.Remove,
                    ThingId: 4102,
                    Revision: 12UL,
                    PosX: 0,
                    PosZ: 0,
                    Rot4: 0,
                    SizeX: 1,
                    SizeZ: 1,
                    Category: 0,
                    Reason: PlaceholderMarkerReason.None,
                    DefName: string.Empty,
                    Label: string.Empty,
                    SourcePackageName: string.Empty)
            ]);

        byte[] encoded = PlaceholderMarkerCodec.Encode(batch);
        AssertStep(PlaceholderMarkerCodec.TryDecode(encoded, out var decoded) && decoded != null &&
                   decoded.HostEpoch == 708L && decoded.MapId == 9 && decoded.MapGeneration == 2 &&
                   decoded.Entries.Count == 2,
            "PlaceholderMarkerCodec mixed Upsert + Remove batch round-trips cleanly");

        var up = decoded!.Entries[0];
        AssertStep(up.Op == PlaceholderMarkerOp.Upsert &&
                   up.ThingId == 4101 && up.Revision == 11UL &&
                   up.PosX == 128 && up.PosZ == 96 && up.Rot4 == 2 &&
                   up.SizeX == 3 && up.SizeZ == 2 &&
                   up.Reason == PlaceholderMarkerReason.MissingPackage &&
                   up.DefName == "ModReactor_Heavy" &&
                   up.SourcePackageName == "author.heavyreactor" &&
                   Encoding.UTF8.GetByteCount(up.Label) <= PlaceholderMarkerCodec.MaxTextBytes &&
                   !up.Label.Contains('\uFFFD'),
            "PlaceholderMarkerCodec preserves footprint/rotation/reason and truncates CJK strings on valid UTF-8 codepoint boundaries");

        var rm = decoded.Entries[1];
        AssertStep(rm.Op == PlaceholderMarkerOp.Remove && rm.ThingId == 4102 && rm.Revision == 12UL,
            "PlaceholderMarkerCodec preserves Remove tombstone revision");

        // 3. Version mismatch, trailing byte, and truncation rejection
        byte[] wrongVersion = (byte[])encoded.Clone();
        wrongVersion[0] = 99;
        AssertStep(!PlaceholderMarkerCodec.TryDecode(wrongVersion, out _),
            "PlaceholderMarkerCodec rejects unknown WireVersion");

        byte[] trailing = new byte[encoded.Length + 1];
        Buffer.BlockCopy(encoded, 0, trailing, 0, encoded.Length);
        trailing[^1] = 0x7F;
        AssertStep(!PlaceholderMarkerCodec.TryDecode(trailing, out _),
            "PlaceholderMarkerCodec rejects trailing bytes");

        AssertStep(!PlaceholderMarkerCodec.TryDecode(encoded.AsSpan(0, encoded.Length - 3), out _),
            "PlaceholderMarkerCodec rejects truncated payload");

        // 4. Coordinate, footprint, rotation, identity, and batch-count boundary enforcement
        static bool ThrowsEncode(Func<byte[]> fn)
        {
            try { _ = fn(); return false; }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException) { return true; }
        }

        var validEntry = batch.Entries[0];
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(0, 1, 0, [validEntry]))),
            "PlaceholderMarkerCodec rejects non-positive HostEpoch");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, -1, 0, [validEntry]))),
            "PlaceholderMarkerCodec rejects negative MapId");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0, []))),
            "PlaceholderMarkerCodec rejects empty batch");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       Enumerable.Range(1, PlaceholderMarkerCodec.MaxEntriesPerBatch + 1)
                           .Select(i => validEntry with { ThingId = i }).ToArray()))),
            "PlaceholderMarkerCodec rejects > MaxEntriesPerBatch entries");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       [validEntry with { PosX = 4097 }]))),
            "PlaceholderMarkerCodec rejects PosX > MaxCoordinate (4096)");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       [validEntry with { Rot4 = 4 }]))),
            "PlaceholderMarkerCodec rejects Rot4 > 3");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       [validEntry with { SizeX = 0 }]))),
            "PlaceholderMarkerCodec rejects zero footprint SizeX");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       [validEntry with { SizeZ = 33 }]))),
            "PlaceholderMarkerCodec rejects SizeZ > MaxFootprintSize (32)");
        AssertStep(ThrowsEncode(() => PlaceholderMarkerCodec.Encode(new PlaceholderMarkerBatchPayload(1, 1, 0,
                       [validEntry with { Revision = 0 }]))),
            "PlaceholderMarkerCodec rejects zero Revision");

        // 5. Stateful LZ4 frame transport round-trip for PacketType.PlaceholderMarkerSync
        using var encoder = new StatefulFrameCodec();
        using var decoder = new StatefulFrameCodec();
        byte[] framed = encoder.Encode(PacketType.PlaceholderMarkerSync, encoded, out int wireLen);
        AssertStep((PacketType)framed[4] == PacketType.PlaceholderMarkerSync && !FrameCodec.IsControlPacket(PacketType.PlaceholderMarkerSync),
            "StatefulFrameCodec frames PlaceholderMarkerSync as data packet 49");
        byte[] unframed = decoder.DecodeBody(framed[5], framed.AsSpan(FrameCodec.HeaderSize, wireLen - FrameCodec.HeaderSize));
        AssertStep(PlaceholderMarkerCodec.TryDecode(unframed, out var fromFrame) && fromFrame != null &&
                   fromFrame.Entries.Count == 2 && fromFrame.Entries[0].ThingId == 4101,
            "StatefulFrameCodec LZ4 round-trips PlaceholderMarkerSync payload losslessly");

        return count;
    }
}
