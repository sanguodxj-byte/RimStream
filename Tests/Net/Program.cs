using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RimCoop.Net;

int passed = 0;
void Assert(bool cond, string name)
{
    if (!cond) throw new Exception("FAIL: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

static bool SpinUntil(Func<bool> predicate, Action step, int timeoutMs = 4000)
{
    long deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
        step();
        if (predicate()) return true;
        Thread.Sleep(10);
    }
    step();
    return predicate();
}

ContentChecks.Run(Assert);

// 1. FrameCodec LZ4 round-trip & 16 MiB cap enforcement
{
    byte[] small = "hello-rimcoop-v2"u8.ToArray();
    byte[] wireSmall = FrameCodec.Encode(PacketType.Ping, small, out int smallLen);
    Assert(smallLen == wireSmall.Length && wireSmall[5] == 0, "01 FrameCodec keeps small payload uncompressed");
    byte[] decSmall = FrameCodec.DecodeBody(wireSmall[5], wireSmall.AsSpan(FrameCodec.HeaderSize));
    Assert(decSmall.AsSpan().SequenceEqual(small), "02 FrameCodec small payload round-trip exact");

    byte[] large = new byte[64 * 1024];
    for (int i = 0; i < large.Length; i++) large[i] = (byte)(i % 19);
    byte[] wireLarge = FrameCodec.Encode(PacketType.WorldSnapshotChunk, large, out int largeLen);
    Assert(wireLarge[5] == 1 && largeLen < large.Length, $"03 FrameCodec LZ4 compresses compressible payload ({largeLen} < {large.Length})");
    byte[] decLarge = FrameCodec.DecodeBody(wireLarge[5], wireLarge.AsSpan(FrameCodec.HeaderSize));
    Assert(decLarge.AsSpan().SequenceEqual(large), "04 FrameCodec LZ4 round-trip exact");

    byte[] bomb = new byte[12];
    BinaryPrimitives.WriteInt32LittleEndian(bomb.AsSpan(0, 4), FrameCodec.MaxRawPayloadBytes + 1);
    bool bombRejected = false;
    try { FrameCodec.DecodeBody(1, bomb); } catch (InvalidDataException) { bombRejected = true; }
    Assert(bombRejected, "05 FrameCodec rejects LZ4 header claiming > 16 MiB raw length");
}

// 2. ModManifest comparison & HandshakeCodec round-trip / tamper checks
string HashOf(char c) => new string(c, 64);
var hostMods = new ModManifest("1.7.5028 rev893", [
    new ModEntry("ludeon.rimworld", "Core", HashOf('A')),
    new ModEntry("brrainz.harmony", "Harmony", HashOf('B')),
    new ModEntry("sanguodxj.rimcoop", "RimCoop", HashOf('C'))
]);
{
    var sameUpper = new ModManifest("1.7.5028 rev893", [
        new ModEntry("Ludeon.RimWorld", "Core", HashOf('a')),
        new ModEntry("Brrainz.Harmony", "Harmony", HashOf('b')),
        new ModEntry("Sanguodxj.RimCoop", "RimCoop", HashOf('c'))
    ]);
    Assert(ModManifest.Compare(hostMods, sameUpper, out var r0, out _) && r0 == RejectReason.None,
        "06 ModManifest.Compare accepts identical mod order ignoring PackageId/hash case");

    var sameMinorRev = new ModManifest("1.7.5030 rev900", hostMods.ActiveMods);
    Assert(ModManifest.EvaluateCompatibility(hostMods, sameMinorRev, out var r0b, out _, out var rep0b) &&
           r0b == RejectReason.None && rep0b.IsExactMatch,
        "06b ModManifest.EvaluateCompatibility accepts same Major.Minor with different revision");

    var wrongGameVer = new ModManifest("1.6.4000 rev1", hostMods.ActiveMods);
    Assert(!ModManifest.Compare(hostMods, wrongGameVer, out var r1, out _) && r1 == RejectReason.GameVersionMismatch,
        "07 ModManifest.Compare detects GameVersionMismatch");

    var missingMod = new ModManifest("1.7.5028 rev893", [
        new ModEntry("ludeon.rimworld", "Core", HashOf('A')),
        new ModEntry("brrainz.harmony", "Harmony", HashOf('B'))
    ]);
    Assert(ModManifest.EvaluateCompatibility(hostMods, missingMod, out var r2, out _, out var rep2) &&
           r2 == RejectReason.None && !rep2.IsExactMatch &&
           rep2.MissingOnClient.Count == 1 && rep2.MissingOnClient[0].NormalizedPackageId == "sanguodxj.rimcoop" &&
           rep2.ExtraOnClient.Count == 0 && rep2.OrderDiffers,
        "08 ModManifest.EvaluateCompatibility tolerates missing host mod and records MissingOnClient");

    var wrongOrder = new ModManifest("1.7.5028 rev893", [
        new ModEntry("ludeon.rimworld", "Core", HashOf('A')),
        new ModEntry("sanguodxj.rimcoop", "RimCoop", HashOf('C')),
        new ModEntry("brrainz.harmony", "Harmony", HashOf('B'))
    ]);
    Assert(ModManifest.EvaluateCompatibility(hostMods, wrongOrder, out var r3, out _, out var rep3) &&
           r3 == RejectReason.None && !rep3.IsExactMatch && rep3.OrderDiffers && rep3.MissingOnClient.Count == 0,
        "09 ModManifest.EvaluateCompatibility tolerates mod load order differences and records OrderDiffers");

    var wrongContent = new ModManifest("1.7.5028 rev893", [
        new ModEntry("ludeon.rimworld", "Core", HashOf('A')),
        new ModEntry("brrainz.harmony", "Harmony", HashOf('B')),
        new ModEntry("sanguodxj.rimcoop", "RimCoop", HashOf('F'))
    ]);
    Assert(ModManifest.EvaluateCompatibility(hostMods, wrongContent, out var r4, out _, out var rep4) &&
           r4 == RejectReason.None && !rep4.IsExactMatch &&
           rep4.ContentMismatches.Count == 1 && rep4.ContentMismatches[0] == "sanguodxj.rimcoop",
        "09b ModManifest.EvaluateCompatibility tolerates mod content hash mismatch and records ContentMismatches");

    var hostWithDefs = hostMods.WithDefsHash(HashOf('1'));
    var sameWithDefs = sameUpper.WithDefsHash(HashOf('1').ToLowerInvariant());
    Assert(ModManifest.EvaluateCompatibility(hostWithDefs, sameWithDefs, out var r5, out _, out var rep5) &&
           r5 == RejectReason.None && rep5.IsExactMatch,
        "09c ModManifest.Compare accepts identical DefDatabase hash ignoring hex case");

    var diffDefs = sameUpper.WithDefsHash(HashOf('2'));
    Assert(ModManifest.EvaluateCompatibility(hostWithDefs, diffDefs, out var r6, out _, out var rep6) &&
           r6 == RejectReason.None && !rep6.IsExactMatch && rep6.DefsHashDiffers,
        "09d ModManifest.EvaluateCompatibility tolerates DefDatabase hash difference and records DefsHashDiffers");

    var hello = new HelloPayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), "PlayerA", hostWithDefs, Guid.NewGuid());
    byte[] rawHello = HandshakeCodec.EncodeHello(hello);
    Assert(HandshakeCodec.TryDecodeHello(rawHello, out var decHello) &&
           decHello != null && decHello.ClientNonce == hello.ClientNonce && decHello.ResumeKey == hello.ResumeKey &&
           decHello.Manifest.FingerprintHex == hostWithDefs.FingerprintHex &&
           decHello.Manifest.DefsHash == hostWithDefs.DefsHash,
        "10 HandshakeCodec Hello round-trip exact");

    // Tamper fingerprint byte -> must fail
    byte[] tampered = rawHello.ToArray();
    tampered[2 + 16 + 16 + 2 + "PlayerA".Length + 2 + hostMods.GameVersion.Length] ^= 0xFF;
    Assert(!HandshakeCodec.TryDecodeHello(tampered, out _), "11 HandshakeCodec rejects tampered ModManifest fingerprint");

    // Trailing garbage byte -> must fail
    byte[] trailing = new byte[rawHello.Length + 1];
    Buffer.BlockCopy(rawHello, 0, trailing, 0, rawHello.Length);
    Assert(!HandshakeCodec.TryDecodeHello(trailing, out _), "12 HandshakeCodec rejects Hello with trailing garbage");
}

// 3. End-to-end Loopback TCP Handshake, Business Dispatch & Ping/Pong
{
    using var server = new StreamHostServer(0); // defaults to IPAddress.Loopback
    var serverId = Guid.NewGuid();
    const long hostEpoch = 1001;
    var hostCoord = new HostHandshakeCoordinator(serverId, hostEpoch, hostMods);
    var clientCoord = new ClientHandshakeCoordinator(hostMods, "Guest1", pingIntervalMs: 250);

    AuthenticatedPeer? authedOnHost = null;
    WelcomePayload? welcomeOnClient = null;
    IncomingPacket? cmdOnHost = null;
    IncomingPacket? tickOnClient = null;
    hostCoord.PeerAuthenticated += p => authedOnHost = p;
    hostCoord.PacketReceived += (_, pkt) => cmdOnHost = pkt;
    clientCoord.Authenticated += w => welcomeOnClient = w;
    clientCoord.PacketReceived += (_, pkt) => tickOnClient = pkt;

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    bool handshaked = SpinUntil(
        () => authedOnHost != null && welcomeOnClient != null,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        });
    Assert(handshaked, "13 Loopback TCP Hello -> Welcome handshake completes");
    Assert(welcomeOnClient!.HostEpoch == hostEpoch && welcomeOnClient.ServerId == serverId &&
           welcomeOnClient.AssignedPeerId == authedOnHost!.PeerId,
        "14 Welcome binds exact ServerId, HostEpoch, and AssignedPeerId");

    // Forward business packets both ways
    byte[] fakeTick = [1, 2, 3, 4];
    byte[] fakeCmd = [9, 8, 7];
    Assert(server.TrySendToPeer(authedOnHost!.PeerId, PacketType.TickSync, fakeTick), "15 Host sends TickSync to authenticated peer");
    Assert(client.TrySend(PacketType.ClientCommand, fakeCmd), "16 Client sends ClientCommand to host");

    bool exchanged = SpinUntil(
        () => cmdOnHost != null && tickOnClient != null,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        });
    Assert(exchanged && cmdOnHost!.Payload.SequenceEqual(fakeCmd) && tickOnClient!.Payload.SequenceEqual(fakeTick),
        "17 Authenticated business packets dispatch cleanly on both sides");

    // Wait for Ping/Pong keepalive cycle
    long startPingWindow = Environment.TickCount64;
    bool pinged = SpinUntil(
        () => Environment.TickCount64 - startPingWindow >= 350 && authedOnHost!.LastSeenMs >= startPingWindow + 200,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        });
    Assert(pinged && clientCoord.LastRttMs >= 0 && clientCoord.LastRttMs < 1000,
        $"18 Ping/Pong keepalive updates LastSeenMs and RTT ({clientCoord.LastRttMs} ms)");
}

// 4. Asymmetric mod list succeeds in default compatible mode over loopback TCP
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 2001, hostMods.WithDefsHash(HashOf('1')));
    var asymMods = new ModManifest("1.7.5030 rev900", [
        new ModEntry("ludeon.rimworld", "Core", HashOf('A')),
        new ModEntry("unknown.extra.mod", "ExtraMod", HashOf('D'))
    ]).WithDefsHash(HashOf('2'));
    var clientCoord = new ClientHandshakeCoordinator(asymMods, "AsymModClient");

    AuthenticatedPeer? hostAuthed = null;
    WelcomePayload? clientWelcome = null;
    hostCoord.PeerAuthenticated += p => hostAuthed = p;
    clientCoord.Authenticated += w => clientWelcome = w;

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    bool authed = SpinUntil(
        () => hostAuthed != null && clientWelcome != null,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        });
    Assert(authed && clientCoord.Phase == ClientHandshakePhase.Authenticated && hostCoord.AuthenticatedCount == 1,
        "19 Asymmetric mod list handshake completes cleanly in compatible mode");
    Assert(hostAuthed != null && !hostAuthed.Compatibility.IsExactMatch &&
           hostAuthed.Compatibility.MissingOnClient.Count == 2 &&
           hostAuthed.Compatibility.ExtraOnClient.Count == 1 &&
           hostAuthed.Compatibility.DefsHashDiffers,
        $"20 Host peer compatibility report records missing/extra/defs diff ({hostAuthed?.Compatibility.Summary})");
}

// 4b. Game major.minor mismatch still rejects cleanly and stops client reconnect loop
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 2002, hostMods.WithDefsHash(HashOf('1')));
    var badGameMods = new ModManifest("1.6.4000 rev1", hostMods.ActiveMods).WithDefsHash(HashOf('1'));
    var clientCoord = new ClientHandshakeCoordinator(badGameMods, "OldGameClient");

    RejectPayload? hostSawReject = null;
    RejectPayload? clientSawReject = null;
    hostCoord.PeerRejected += (_, r) => hostSawReject = r;
    clientCoord.Rejected += r => clientSawReject = r;

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    bool hostRejected = SpinUntil(
        () => hostSawReject != null,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            if (hostSawReject == null) clientCoord.Pump(client, now);
        });
    Assert(hostRejected, "20a Host rejected GameVersionMismatch over loopback TCP");
    Assert(SpinUntil(
        () => client.ActiveGeneration != clientCoord.BoundGeneration,
        () => hostCoord.Pump(server, Environment.TickCount64)),
        "20b TCP closes after GameVersionMismatch rejection");
    clientCoord.Pump(client, Environment.TickCount64);
    Assert(clientSawReject != null && clientSawReject.Reason == RejectReason.GameVersionMismatch &&
           clientCoord.Phase == ClientHandshakePhase.Rejected && !client.IsConnected,
        $"20c Client stops cleanly on GameVersionMismatch ({clientSawReject?.Detail})");
}

// 5. Unauthenticated business packet before Hello is rejected and never forwarded
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 3001, hostMods);
    bool leakedBusiness = false;
    RejectPayload? reject = null;
    hostCoord.PacketReceived += (_, _) => leakedBusiness = true;
    hostCoord.PeerRejected += (_, r) => reject = r;

    using var rawTcp = new TcpClient();
    rawTcp.Connect(IPAddress.Loopback, server.Port);
    byte[] frame = FrameCodec.Encode(PacketType.ClientCommand, [1, 2, 3], out _);
    rawTcp.GetStream().Write(frame, 0, frame.Length);

    bool handled = SpinUntil(
        () => reject != null,
        () => hostCoord.Pump(server, Environment.TickCount64));
    Assert(handled && !leakedBusiness && reject!.Reason == RejectReason.UnauthenticatedPacket,
        "21 Host rejects unauthenticated ClientCommand before Hello without leaking to PacketReceived");
}

// 6. Handshake timeout kicks silent client
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 4001, hostMods, handshakeTimeoutMs: 500);
    RejectPayload? timeoutReject = null;
    hostCoord.PeerRejected += (_, r) => timeoutReject = r;

    using var silent = new TcpClient();
    silent.Connect(IPAddress.Loopback, server.Port);
    long t0 = Environment.TickCount64;
    bool accepted = SpinUntil(() => server.PeerCount == 1, () => hostCoord.Pump(server, t0), timeoutMs: 2000);
    Assert(accepted, "22a Silent TCP client accepted into pending handshake state");
    hostCoord.Pump(server, t0);
    hostCoord.Pump(server, t0 + 600);
    Assert(timeoutReject != null && timeoutReject.Reason == RejectReason.HandshakeTimeout,
        "22b Silent TCP client rejected with HandshakeTimeout after 600 ms");
}

// 7. Disconnect & reconnect generation isolation (gen 1 -> gen 2 re-authenticates, no cross-talk)
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 5001, hostMods);
    var clientCoord = new ClientHandshakeCoordinator(hostMods, "ReconnectGuest");

    int hostAuthCount = 0;
    int hostDiscCount = 0;
    int clientAuthCount = 0;
    int clientDiscCount = 0;
    hostCoord.PeerAuthenticated += _ => hostAuthCount++;
    hostCoord.PeerDisconnected += _ => hostDiscCount++;
    clientCoord.Authenticated += _ => clientAuthCount++;
    clientCoord.Disconnected += _ => clientDiscCount++;

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    bool firstAuth = SpinUntil(
        () => hostAuthCount == 1 && clientAuthCount == 1,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        });
    Assert(firstAuth && clientCoord.BoundGeneration == 1, "23 Initial connection authenticates on generation 1");

    // Force-disconnect peer 1 on host; client should auto-reconnect on generation 2 and re-handshake
    int firstPeerId = clientCoord.CurrentWelcome!.AssignedPeerId;
    Assert(hostCoord.TryGetAuthenticatedPeer(firstPeerId, out var firstPeer) &&
           !hostCoord.HasResumeApproval(firstPeer!), "23a First connection still requires snapshot approval");
    hostCoord.RememberApproval(firstPeer!, 7);
    hostCoord.UpdatePermissions(firstPeerId, 6);
    server.DisconnectPeer(firstPeerId, flushPending: false);

    bool reAuthed = SpinUntil(
        () => hostDiscCount == 1 && clientDiscCount == 1 && hostAuthCount == 2 && clientAuthCount == 2,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        },
        timeoutMs: 6000);
    Assert(reAuthed && clientCoord.BoundGeneration == 2 && clientCoord.CurrentWelcome!.AssignedPeerId != firstPeerId,
        $"24 Reconnect advances to generation {clientCoord.BoundGeneration} and re-authenticates cleanly");
    Assert(hostCoord.TryGetAuthenticatedPeer(clientCoord.CurrentWelcome!.AssignedPeerId, out var resumedPeer) &&
           hostCoord.HasResumeApproval(resumedPeer!), "25 Approved client retains snapshot approval on a new TCP generation");

    Assert(hostCoord.ApprovedPermissions(resumedPeer!) == 6, "25a Resume restores spectator permissions");
    hostCoord.UpdatePermissions(resumedPeer!.PeerId, 0);
    Assert(hostCoord.ApprovedPermissions(resumedPeer) == 0, "25b Muted and no-control flags persist");
    hostCoord.UpdatePermissions(resumedPeer.PeerId, 7);
    Assert(hostCoord.ApprovedPermissions(resumedPeer) == 7, "25c Host can restore control");

    var otherCoord = new ClientHandshakeCoordinator(hostMods, "ReconnectGuest", firstPeer!.ClientNonce);
    using var otherClient = new StreamClientConnection("127.0.0.1", server.Port);
    Assert(SpinUntil(() => otherCoord.IsAuthenticated, () =>
    {
        long now = Environment.TickCount64;
        hostCoord.Pump(server, now);
        otherCoord.Pump(otherClient, now);
    }), "26 A new connection with the same name and Hello nonce can complete the mod handshake");
    Assert(hostCoord.TryGetAuthenticatedPeer(otherCoord.CurrentWelcome!.AssignedPeerId, out var otherPeer) &&
           !hostCoord.HasResumeApproval(otherPeer!), "27 Matching name, mods and Hello nonce do not grant snapshot approval");

    var newRoom = new HostHandshakeCoordinator(Guid.NewGuid(), 5002, hostMods);
    Assert(!newRoom.HasResumeApproval(resumedPeer!), "28 A new room does not inherit the earlier room's approval");
    hostCoord.RevokeResumeApproval(resumedPeer.PeerId);
    Assert(!hostCoord.ApprovedPermissions(resumedPeer).HasValue, "28a Kick revokes permissions");
    hostCoord.RememberApproval(resumedPeer, 6);
    hostCoord.ClearResumeApprovals();
    Assert(!hostCoord.HasResumeApproval(resumedPeer!), "29 A different world in the same room clears approval");
}
// 8. NET-P2 StatefulFrameCodec 64 KiB chained dictionary compression, incompressible raw-inject sync,
//    >64 KiB snapshot chunk bypass, flag validation, and real TCP reconnect dictionary isolation
{
    using var encoder = new StatefulFrameCodec();
    using var decoder = new StatefulFrameCodec();

    // Control packets (< 10) must always remain stateless so raw handshake tools work without dictionary state
    byte[] ctrlPayload = new byte[256];
    Array.Fill(ctrlPayload, (byte)'H');
    byte[] ctrlWire = encoder.Encode(PacketType.Welcome, ctrlPayload, out _);
    Assert(ctrlWire[5] == FrameCodec.FlagCompressed,
        "30 StatefulFrameCodec keeps control packets (< 10) on stateless FlagCompressed");
    Assert(FrameCodec.DecodeBody(ctrlWire[5], ctrlWire.AsSpan(FrameCodec.HeaderSize)).AsSpan().SequenceEqual(ctrlPayload),
        "31 Stateless FrameCodec.DecodeBody decodes control packets emitted by StatefulFrameCodec");

    // Stream 240 realistic Scribe XML deltas interleaved with incompressible random payloads and a 128 KiB WorldSnapshotChunk
    var rng = new Random(20261211);
    long statelessTotal = 0;
    long statefulTotal = 0;
    int sawChainedCompressed = 0;
    int sawChainedInject = 0;
    int sawBulkStateless = 0;

    for (int i = 0; i < 240; i++)
    {
        PacketType pktType;
        byte[] payload;
        if (i == 80 || i == 160)
        {
            // Bulk >64 KiB chunk: must bypass chained dictionary (FlagCompressed) without evicting XML history
            pktType = PacketType.WorldSnapshotChunk;
            payload = new byte[128 * 1024];
            for (int k = 0; k < payload.Length; k++) payload[k] = (byte)((k + i) % 23);
        }
        else if (i % 15 == 7)
        {
            // Incompressible random bytes: must emit FlagChainedRawInject and keep encoder/decoder rings aligned
            pktType = PacketType.CustomModSync;
            payload = new byte[320];
            rng.NextBytes(payload);
        }
        else
        {
            pktType = PacketType.PawnInspectSync;
            string xml = $"<RimCoopExposable><pawn>Thing_Human{(i % 8) + 1}</pawn><hediffs><li><def>VPE_PsycastAbilities</def><loadID>{500 + (i % 8)}</loadID><severity>{1.0 + i * 0.01:F2}</severity></li></hediffs><comps><comp Class=\"VEF.Abilities.CompAbilities\"><cooldown>{400 - i}</cooldown><autoCast>True</autoCast></comp></comps></RimCoopExposable>";
            payload = System.Text.Encoding.UTF8.GetBytes(xml);
        }

        FrameCodec.Encode(pktType, payload, out int stWireLen);
        byte[] chFrame = encoder.Encode(pktType, payload, out int chWireLen);
        byte flags = chFrame[5];

        if (flags == FrameCodec.FlagChainedCompressed) sawChainedCompressed++;
        else if (flags == FrameCodec.FlagChainedRawInject) sawChainedInject++;
        else if (flags == FrameCodec.FlagCompressed) sawBulkStateless++;

        if (pktType == PacketType.PawnInspectSync)
        {
            statelessTotal += stWireLen;
            statefulTotal += chWireLen;
        }

        byte[] decoded = decoder.DecodeBody(flags, chFrame.AsSpan(FrameCodec.HeaderSize));
        Assert(decoded.AsSpan().SequenceEqual(payload), $"32.{i} Stateful stream packet #{i} round-trip exact");
    }

    Assert(sawChainedCompressed > 200 && sawChainedInject >= 14 && sawBulkStateless == 2,
        $"33 StatefulFrameCodec exercised ChainedCompressed={sawChainedCompressed}, RawInject={sawChainedInject}, BulkStateless={sawBulkStateless}");
    Assert(statefulTotal * 2 < statelessTotal,
        $"34 Chained 64 KiB dictionary cuts XML delta wire bytes by >50% ({statefulTotal} B vs stateless {statelessTotal} B)");

    // Reject invalid multi-bit or unknown flags & >64 KiB chained claim
    bool badFlagRejected = false;
    try { decoder.DecodeBody(0x03, [1, 2, 3, 4]); } catch (InvalidDataException) { badFlagRejected = true; }
    Assert(badFlagRejected, "35 StatefulFrameCodec rejects multi-bit invalid frame flags (0x03)");

    byte[] badChainedLen = new byte[8];
    BinaryPrimitives.WriteInt32LittleEndian(badChainedLen.AsSpan(0, 4), StatefulFrameCodec.ChainedBlockSize + 1);
    bool overBlockRejected = false;
    try { decoder.DecodeBody(FrameCodec.FlagChainedCompressed, badChainedLen); } catch (InvalidDataException) { overBlockRejected = true; }
    Assert(overBlockRejected, "36 StatefulFrameCodec rejects chained block claiming > 64 KiB raw length");

    // End-to-end TCP loopback across reconnect generations with chained dictionary compression
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 6001, hostMods);
    var clientCoord = new ClientHandshakeCoordinator(hostMods, "DictGuest");
    var receivedOnClient = new List<byte[]>();
    var receivedOnHost = new List<byte[]>();
    hostCoord.PacketReceived += (_, pkt) => receivedOnHost.Add(pkt.Payload);
    clientCoord.PacketReceived += (_, pkt) => receivedOnClient.Add(pkt.Payload);

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    Assert(SpinUntil(() => clientCoord.IsAuthenticated && hostCoord.AuthenticatedCount == 1, () =>
    {
        long now = Environment.TickCount64;
        hostCoord.Pump(server, now);
        clientCoord.Pump(client, now);
    }), "37 TCP dictionary test generation 1 handshake");

    int gen1PeerId = clientCoord.CurrentWelcome!.AssignedPeerId;
    for (int i = 0; i < 40; i++)
    {
        byte[] xmlBytes = System.Text.Encoding.UTF8.GetBytes(
            $"<MapSubstate Kind=\"ModComponents\" Tick=\"{1000 + i}\"><Comp Type=\"Milira.MapComponent_SunLightFuel\"><fuel>{85.5 + i * 0.25:F2}</fuel><active>True</active></Comp></MapSubstate>");
        Assert(server.TrySendToPeer(gen1PeerId, PacketType.MapSubstateScribe, xmlBytes), $"gen1 send #{i}");
        Assert(client.TrySend(PacketType.ColonyStateAction, xmlBytes), $"gen1 client send #{i}");
    }

    Assert(SpinUntil(() => receivedOnClient.Count == 40 && receivedOnHost.Count == 40, () =>
    {
        long now = Environment.TickCount64;
        hostCoord.Pump(server, now);
        clientCoord.Pump(client, now);
    }), "38 All 40 bidirectional chained-LZ4 packets delivered over TCP on generation 1");
    Assert(server.Stats.TotalWireBytesSent * 2 < server.Stats.TotalRawBytesSent,
        $"39 Live TCP NetStats confirms >2x wire compression ({server.Stats.TotalWireBytesSent} wire B < {server.Stats.TotalRawBytesSent} raw B)");

    // Force disconnect -> generation 2 must start with fresh encoder/decoder dictionaries and still decode 100% cleanly
    server.DisconnectPeer(gen1PeerId, flushPending: false);
    Assert(SpinUntil(() => clientCoord.BoundGeneration == 2 && clientCoord.IsAuthenticated, () =>
    {
        long now = Environment.TickCount64;
        hostCoord.Pump(server, now);
        clientCoord.Pump(client, now);
    }, timeoutMs: 6000), "40 Reconnect to generation 2 succeeds");

    int gen2PeerId = clientCoord.CurrentWelcome!.AssignedPeerId;
    byte[] postReconnectPayload = System.Text.Encoding.UTF8.GetBytes(
        "<MapSubstate Kind=\"ModComponents\" Tick=\"9999\"><Comp Type=\"FreshDictAfterReconnect\"><ok>True</ok></Comp></MapSubstate>");
    Assert(server.TrySendToPeer(gen2PeerId, PacketType.MapSubstateScribe, postReconnectPayload), "gen2 send");
    Assert(SpinUntil(() => receivedOnClient.Count == 41, () =>
    {
        long now = Environment.TickCount64;
        hostCoord.Pump(server, now);
        clientCoord.Pump(client, now);
    }), "41 Generation 2 decodes chained packet with fresh dictionary without cross-generation corruption");
    Assert(receivedOnClient[40].AsSpan().SequenceEqual(postReconnectPayload),
        "42 Generation 2 payload matches exact bytes");
}

// Application-level backpressure on a real TCP connection. Pause the client pump
// until the final pose no longer fits, then verify generation and inbox isolation.
{
    using var server = new StreamHostServer(0);
    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    var host = new HostHandshakeCoordinator(Guid.NewGuid(), 707, hostMods);
    var guest = new ClientHandshakeCoordinator(hostMods, "slow");
    int stale = 0;
    guest.PacketReceived += (_, _) => stale++;
    void Pump()
    {
        long now = Environment.TickCount64;
        host.Pump(server, now);
        guest.Pump(client, now);
    }
    Assert(SpinUntil(() => guest.IsAuthenticated, Pump), "overflow fixture connected");
    int id = guest.CurrentWelcome!.AssignedPeerId;
    byte[] block = new byte[1024 * 1024];
    for (int i = 0; i < 32; i++)
        if (!server.TrySendToPeer(id, PacketType.ThingRefreshScribe, block)) throw new Exception("send");
    Assert(server.TrySendToPeer(id, PacketType.PawnPoseBatch, new byte[32]), "final pose queued");
    Assert(SpinUntil(() => client.ActiveGeneration != 1, () => {}, 10000), "missing pose retired connection");
    Assert(SpinUntil(() => guest.BoundGeneration > 1 && guest.IsAuthenticated, Pump, 10000) &&
        stale == 0 && !client.InboxOverflowed && client.InboxBytes == 0, "overflow requires a clean new handshake");
    int current = guest.BoundGeneration;
    Assert(!client.TrySendOn(1, PacketType.WorldSnapshotReady, block), "previous connection cannot send Ready");
    for (int i = 0; i < 36; i++)
        if (!server.TrySendToPeer(guest.CurrentWelcome!.AssignedPeerId, PacketType.MapSubstateChunk, block))
            throw new Exception("chunk enqueue failed");
    Assert(SpinUntil(() => client.InboxBytes == StreamClientConnection.MaxClientInboxBytes, () => {}, 10000),
        "large substate stops at inbox limit");
    Assert(SpinUntil(() => stale == 36, Pump, 10000) && guest.BoundGeneration == current && !client.InboxOverflowed,
        "large substate resumes without loss on the same connection");
}

// 9. PacketDescriptor completeness & WireBuf bounds roundtrip
{
    foreach (var pkt in Enum.GetValues<PacketType>())
    {
        Assert(PacketDescriptor.TryGet(pkt, out var meta), $"PacketDescriptor covers {pkt}");
        Assert(FrameCodec.IsControlPacket(pkt) == meta.IsControl, $"FrameCodec.IsControlPacket matches PacketDescriptor for {pkt}");
    }
    Assert(!PacketDescriptor.RequiresMirrorReady(PacketType.WorldSnapshotReady), "WorldSnapshotReady exempt from IsMirrorWorldReady gate");
    Assert(PacketDescriptor.RequiresMirrorReady(PacketType.ColonyStateAction), "ColonyStateAction requires IsMirrorWorldReady");
    Assert(PacketDescriptor.ShouldDeferDuringSnapshotLoad(PacketType.TickSync), "TickSync deferred during snapshot load");

    using var ms = new MemoryStream(128);
    using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
    {
        WireBuf.WriteString(w, "HelloWireBuf");
        WireBuf.WriteUInt16String(w, "Tag");
        WireBuf.WriteBytes(w, new byte[] { 1, 2, 3, 4 }, 16);
    }
    ms.Position = 0;
    using (var r = new BinaryReader(ms, System.Text.Encoding.UTF8))
    {
        Assert(WireBuf.TryReadString(r, out string s1) && s1 == "HelloWireBuf", "WireBuf.TryReadString exact");
        Assert(WireBuf.TryReadUInt16String(r, out string s2) && s2 == "Tag", "WireBuf.TryReadUInt16String exact");
        Assert(WireBuf.TryReadBytes(r, out byte[] b3, 16) && b3.Length == 4 && b3[3] == 4, "WireBuf.TryReadBytes exact");
    }
}

// 10. StreamClientConnection exposes LastConnectError on connection refusal and clears on Dispose
{
    int unusedPort;
    using (var probe = new TcpListener(IPAddress.Loopback, 0))
    {
        probe.Start();
        unusedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
    }
    using var badClient = new StreamClientConnection("127.0.0.1", unusedPort);
    Assert(SpinUntil(() => badClient.LastConnectError != SocketError.Success, () => { }, timeoutMs: 4000),
        $"43 StreamClientConnection captures SocketError ({badClient.LastConnectError})");
    badClient.Dispose();
    Assert(badClient.LastConnectError == SocketError.Success,
        "44 StreamClientConnection clears LastConnectError on Dispose");
}

// 11. CoopProtocol Roster pack/unpack and CoopEventKind.Roster wire round-trip
{
    var roster = new List<RosterPlayerEntry>
    {
        new(0, "房主|Alpha\\One", 0, true, false, true),
        new(1, "玩家B", 42, false, false, true),
        new(2, "SpectatorC", 185, false, true, false),
    };
    string packed = CoopProtocol.PackRoster(roster);
    Assert(CoopProtocol.TryUnpackRoster(packed, out var unpacked) && unpacked.Count == 3,
        "45a CoopProtocol.PackRoster/TryUnpackRoster preserves all 3 entries");
    Assert(unpacked[0].PeerId == 0 && unpacked[0].Name == "房主|Alpha\\One" && unpacked[0].IsHost && !unpacked[0].IsSpectator && unpacked[0].IsReady,
        "45b CoopProtocol roster unescapes pipe/backslash and preserves Host flags");
    Assert(unpacked[1].PeerId == 1 && unpacked[1].Name == "玩家B" && unpacked[1].RttMs == 42 && !unpacked[1].IsHost && unpacked[1].IsReady,
        "45c CoopProtocol roster preserves CJK name and latency");
    Assert(unpacked[2].PeerId == 2 && unpacked[2].RttMs == 185 && unpacked[2].IsSpectator && !unpacked[2].IsReady,
        "45d CoopProtocol roster preserves spectator and syncing flags");

    var wireEvent = new CoopEventPayload(999, CoopEventKind.Roster, 0, -1, 0f, 0f, -1, "Host", packed);
    byte[] wireBytes = CoopProtocol.Encode(wireEvent);
    Assert(CoopProtocol.TryDecode(wireBytes, out var decodedEvent) &&
           decodedEvent.Kind == CoopEventKind.Roster &&
           decodedEvent.Text == packed,
        "45e CoopEventKind.Roster encodes and decodes over CoopProtocol cleanly");
}

// 12. AuthenticatedPeer.TryUpdatePlayerName live rename validation
{
    var peer = new AuthenticatedPeer(1, Guid.NewGuid(), "Administrator", 1000L);
    Assert(!peer.TryUpdatePlayerName(null) && !peer.TryUpdatePlayerName("   ") && peer.PlayerName == "Administrator",
        "46a AuthenticatedPeer.TryUpdatePlayerName ignores empty/whitespace names");
    Assert(!peer.TryUpdatePlayerName("Administrator") && peer.PlayerName == "Administrator",
        "46b AuthenticatedPeer.TryUpdatePlayerName returns false when name is unchanged");
    Assert(peer.TryUpdatePlayerName("  GPT  ") && peer.PlayerName == "GPT",
        "46c AuthenticatedPeer.TryUpdatePlayerName trims and updates custom player name");
    string oversized = new string('喵', 40);
    Assert(peer.TryUpdatePlayerName(oversized) &&
           System.Text.Encoding.UTF8.GetByteCount(peer.PlayerName) <= HandshakeCodec.MaxPlayerNameBytes &&
           peer.PlayerName.Length > 0,
        "46d AuthenticatedPeer.TryUpdatePlayerName enforces UTF-8 MaxPlayerNameBytes cap");
}

// 13. Exact UTF-8 multi-byte boundary preservation in WireBuf & HandshakeCodec
{
    byte[] twoCats = System.Text.Encoding.UTF8.GetBytes("喵喵"); // 6 bytes (3 + 3)
    Assert(System.Text.Encoding.UTF8.GetString(WireBuf.TruncateUtf8Bytes(twoCats, 3)) == "喵" &&
           HandshakeCodec.TruncateUtf8("喵喵", 3) == "喵",
        "47a Exact 3-byte CJK boundary preserves complete first character instead of over-stripping");
    Assert(System.Text.Encoding.UTF8.GetString(WireBuf.TruncateUtf8Bytes(twoCats, 4)) == "喵" &&
           System.Text.Encoding.UTF8.GetString(WireBuf.TruncateUtf8Bytes(twoCats, 5)) == "喵" &&
           HandshakeCodec.TruncateUtf8("喵喵", 5) == "喵",
        "47b Mid-sequence 4/5-byte cut strips only the split trailing multi-byte sequence");
    Assert(System.Text.Encoding.UTF8.GetString(WireBuf.TruncateUtf8Bytes(twoCats, 6)) == "喵喵",
        "47c Exact full-length multi-byte string is preserved without loss");
}

passed += ModSetupAlignmentChecks.RunAll();
passed += SecureRoomAndRelayChecks.RunAll();
passed += SteamStreamTransportChecks.RunAll();
passed += Task4PlaceholderMarkerChecks.RunAll();

// 14. T7-10a..10b Dual-queue ordering, single-slot watermark partial failure, fairness, expiry eviction, raw byte caps, and live TCP recovery
{
    static StreamPeer CreateManualPeer(out TcpListener listener, out TcpClient serverSide, out TcpClient clientSide)
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        clientSide = new TcpClient();
        clientSide.Connect(IPAddress.Loopback, port);
        serverSide = listener.AcceptTcpClient();
        return new StreamPeer(1, serverSide, (_, _) => ValueTask.CompletedTask, _ => { }, new NetStats(), startLoops: false);
    }

    // 14a. Single remaining slot: main packet succeeds, watermark enqueue fails (must not assume both delivered)
    {
        var peer = CreateManualPeer(out var listener, out _, out var clientSide);
        using (listener)
        using (clientSide)
        using (peer)
        {
            byte[] small = new byte[16];
            for (int i = 0; i < StreamPeer.HighQueueCapacity - 1; i++)
                Assert(peer.TryEnqueueAt(PacketType.ThingRefreshScribe, small, 1000, dropIfFull: false), $"T7-10a fill slot {i}");

            Assert(peer.CanEnqueue(packetCount: 1, rawBytes: small.Length, dropIfFull: false), "T7-10a single slot available for main packet");
            Assert(!peer.CanEnqueue(packetCount: 2, rawBytes: small.Length * 2, dropIfFull: false), "T7-10a CanEnqueue(2) rejects paired enqueue when only 1 slot remains");

            byte[] mainPayload = [0xAA, 1];
            byte[] wmPayload = [0xBB, 2];
            bool mainOk = peer.TryEnqueueAt(PacketType.ThingSpawnScribe, mainPayload, 1000, dropIfFull: false);
            bool wmOk = peer.TryEnqueueAt(PacketType.ReplayResumeSync, wmPayload, 1000, dropIfFull: false);
            var m = peer.GetQueueMetrics();
            Assert(mainOk && !wmOk && m.HighCount == StreamPeer.HighQueueCapacity && m.HighRejectedFull == 1,
                "T7-10a partial enqueue reports main=true, watermark=false, HighRejectedFull=1");

            // Drain to verify exact FIFO ordering of all queued high frames
            int drained = 0;
            PacketType lastType = default;
            while (peer.TryDequeueNextFrame(1000, out var frame))
            {
                drained++;
                lastType = frame.Type;
            }
            Assert(drained == StreamPeer.HighQueueCapacity && lastType == PacketType.ThingSpawnScribe,
                "T7-10a high queue preserved strict FIFO order with no dropped main packet");
        }
    }

    // 14b. Fairness under sustained high-priority burst & stale normal frame eviction
    {
        var peer = CreateManualPeer(out var listener, out _, out var clientSide);
        using (listener)
        using (clientSide)
        using (peer)
        {
            peer.HighBurstLimit = 4;
            peer.NormalMaxAgeMs = 100;

            for (int i = 0; i < 10; i++)
                Assert(peer.TryEnqueueAt(PacketType.ThingSpawnScribe, [(byte)i], 1000, dropIfFull: false), $"T7-10b high {i}");

            // 2 stale normal frames + 1 fresh normal frame
            Assert(peer.TryEnqueueAt(PacketType.PawnPoseBatch, [100], 800, dropIfFull: true), "T7-10b stale normal 1");
            Assert(peer.TryEnqueueAt(PacketType.PawnPoseBatch, [101], 850, dropIfFull: true), "T7-10b stale normal 2");
            Assert(peer.TryEnqueueAt(PacketType.PawnPoseBatch, [200], 980, dropIfFull: true), "T7-10b fresh normal");

            var order = new List<(PacketType Type, byte Seq)>();
            while (peer.TryDequeueNextFrame(1000, out var f))
                order.Add((f.Type, f.Payload[0]));

            var m = peer.GetQueueMetrics();
            Assert(m.NormalDroppedExpired == 2 && m.NormalQueuedRawBytes == 0 && m.NormalMaxWaitMs >= 200,
                $"T7-10b stale normal frames evicted (expired={m.NormalDroppedExpired}, maxWaitMs={m.NormalMaxWaitMs})");
            Assert(order.Count == 11 && order[4] == (PacketType.PawnPoseBatch, 200),
                "T7-10b fairness serves fresh normal frame right after HighBurstLimit=4 consecutive high frames");
        }
    }

    // 14c. Hard raw-byte caps for normal (4 MiB) and total (64 MiB) queues
    {
        var peer = CreateManualPeer(out var listener, out _, out var clientSide);
        using (listener)
        using (clientSide)
        using (peer)
        {
            byte[] oneMb = new byte[1024 * 1024];
            for (int i = 0; i < 4; i++)
                Assert(peer.TryEnqueueAt(PacketType.PawnPoseBatch, oneMb, 1000, dropIfFull: true), $"T7-10b normal 1MiB #{i}");
            Assert(!peer.TryEnqueueAt(PacketType.PawnPoseBatch, [1], 1000, dropIfFull: true),
                "T7-10b normal queue enforces 4 MiB MaxNormalQueuedRawBytes cap");
            Assert(peer.GetQueueMetrics().NormalDroppedFull == 1,
                "T7-10b NormalDroppedFull incremented on byte-cap rejection");

            // Fill remaining 60 MiB in high queue (60 * 1 MiB) -> total 64 MiB exact
            for (int i = 0; i < 60; i++)
                Assert(peer.TryEnqueueAt(PacketType.MapSubstateChunk, oneMb, 1000, dropIfFull: false), $"T7-10b high 1MiB #{i}");
            Assert(peer.QueuedRawBytes == StreamPeer.MaxTotalQueuedRawBytes,
                "T7-10b QueuedRawBytes tracks exact 64 MiB raw payload bytes");
            Assert(!peer.TryEnqueueAt(PacketType.ThingRefreshScribe, [1], 1000, dropIfFull: false),
                "T7-10b high queue enforces 64 MiB MaxTotalQueuedRawBytes cap");
            Assert(peer.GetQueueMetrics().HighRejectedFull == 1,
                "T7-10b HighRejectedFull incremented on total byte-cap rejection");
        }
    }

    // 14d. Live TCP loopback: burst reliable spawns + control receipt + continuous poses + recovery + CloseAfterFlush
    {
        using var server = new StreamHostServer(0);
        var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 7101, hostMods);
        var clientCoord = new ClientHandshakeCoordinator(hostMods, "T710Guest");

        var spawnSeqs = new List<int>();
        var poseSeqs = new List<int>();
        bool sawReceipt = false;
        clientCoord.PacketReceived += (_, pkt) =>
        {
            if (pkt.Type == PacketType.ThingSpawnScribe && pkt.Payload.Length >= 4)
                spawnSeqs.Add(BinaryPrimitives.ReadInt32LittleEndian(pkt.Payload));
            else if (pkt.Type == PacketType.PawnPoseBatch && pkt.Payload.Length >= 4)
                poseSeqs.Add(BinaryPrimitives.ReadInt32LittleEndian(pkt.Payload));
            else if (pkt.Type == PacketType.CommandReceipt)
                sawReceipt = true;
        };

        using var client = new StreamClientConnection("127.0.0.1", server.Port);
        Assert(SpinUntil(() => clientCoord.IsAuthenticated && hostCoord.AuthenticatedCount == 1, () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        }), "T7-10d TCP handshake completed");

        int peerId = clientCoord.CurrentWelcome!.AssignedPeerId;
        var hostPeer = server.GetPeersSnapshot().First(p => p.PeerId == peerId);

        // Send 40 reliable ThingSpawnScribe interleaved with CommandReceipt and PawnPoseBatch
        byte[] buf = new byte[256];
        int poseSent = 0;
        for (int i = 0; i < 40; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, i);
            Array.Fill(buf, (byte)'S', 4, buf.Length - 4);
            Assert(server.TrySendToPeer(peerId, PacketType.ThingSpawnScribe, buf, dropIfFull: false), $"T7-10d spawn #{i}");

            if (i == 20)
                Assert(server.TrySendToPeer(peerId, PacketType.CommandReceipt, [42], dropIfFull: false), "T7-10d receipt queued");

            BinaryPrimitives.WriteInt32LittleEndian(buf, ++poseSent);
            Array.Fill(buf, (byte)'P', 4, buf.Length - 4);
            server.TrySendToPeer(peerId, PacketType.PawnPoseBatch, buf, dropIfFull: true);
        }

        // Wait for burst backpressure to clear, then send a fresh recovery pose to verify normal queue resumes service
        Assert(SpinUntil(() => server.CanStreamSnapshot(peerId), () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        }, timeoutMs: 4000), "T7-10d normal queue recovered enqueue capacity after burst");

        int recoveryPoseSeq = ++poseSent;
        BinaryPrimitives.WriteInt32LittleEndian(buf, recoveryPoseSeq);
        Assert(server.TrySendToPeer(peerId, PacketType.PawnPoseBatch, buf, dropIfFull: true), "T7-10d recovery pose queued");

        Assert(SpinUntil(() => spawnSeqs.Count == 40 && sawReceipt && poseSeqs.Contains(recoveryPoseSeq), () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        }, timeoutMs: 6000), $"T7-10d burst & recovery drained (spawns={spawnSeqs.Count}, receipt={sawReceipt}, poses={poseSeqs.Count})");

        bool spawnsOrdered = spawnSeqs.Count == 40;
        for (int i = 0; i < spawnSeqs.Count && spawnsOrdered; i++)
            spawnsOrdered = spawnSeqs[i] == i;
        Assert(spawnsOrdered, "T7-10d reliable ThingSpawnScribe arrived strictly in order 0..39 with zero gaps");

        bool posesMonotonic = poseSeqs.Count > 0;
        for (int i = 1; i < poseSeqs.Count && posesMonotonic; i++)
            posesMonotonic = poseSeqs[i] >= poseSeqs[i - 1];
        Assert(posesMonotonic, "T7-10d PawnPoseBatch sequence strictly non-decreasing (no position rollback)");

        var finalMetrics = hostPeer.GetQueueMetrics();
        Assert(finalMetrics.TotalRawBytesEncoded > finalMetrics.TotalWireBytesEncoded && finalMetrics.TotalWireBytesEncoded > 0,
            $"T7-10d raw vs wire bytes distinguished ({finalMetrics.TotalRawBytesEncoded} raw B > {finalMetrics.TotalWireBytesEncoded} wire B)");
        Assert(finalMetrics.TotalQueuedRawBytes == 0 && finalMetrics.HighCount == 0 && finalMetrics.NormalCount == 0,
            "T7-10d all queues drained and queued raw bytes returned to zero");

        // Flush & close cleanly on host
        Assert(server.DisconnectPeer(peerId, flushPending: true), "T7-10d CloseAfterFlush initiated");
        Assert(SpinUntil(() => !hostPeer.IsConnected, () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        }, timeoutMs: 4000), "T7-10d CloseAfterFlush closed connection cleanly");
    }
}

// 13. R630 Transport-direct Pong reply + ControlInbox bypasses stalled Host main thread & flooded Client inbox
{
    using var server = new StreamHostServer(0);
    var hostCoord = new HostHandshakeCoordinator(Guid.NewGuid(), 9301, hostMods);
    var clientCoord = new ClientHandshakeCoordinator(hostMods, "LatencyProbeGuest", pingIntervalMs: 250);

    AuthenticatedPeer? authedOnHost = null;
    hostCoord.PeerAuthenticated += p => authedOnHost = p;

    using var client = new StreamClientConnection("127.0.0.1", server.Port);
    Assert(SpinUntil(
        () => authedOnHost != null && clientCoord.IsAuthenticated,
        () =>
        {
            long now = Environment.TickCount64;
            hostCoord.Pump(server, now);
            clientCoord.Pump(client, now);
        }), "R630a Handshake completes and enables transport-direct keepalive");

    // Ensure host SyncOnlinePeers marks keepalive authentication
    hostCoord.Pump(server, Environment.TickCount64);

    // Flood Client inbox with 48 heavy business frames and saturate Client outbound normal queue
    int peerId = authedOnHost!.PeerId;
    byte[] heavy = new byte[4096];
    Array.Fill(heavy, (byte)'Q');
    for (int i = 0; i < 48; i++)
        Assert(server.TrySendToPeer(peerId, PacketType.MapSubstateScribe, heavy, dropIfFull: false), $"R630a enqueue heavy #{i}");
    Assert(SpinUntil(() => client.InboxCount >= 48, () => { }, timeoutMs: 3000), "R630a Client inbox holds 48 unread heavy packets");

    for (int i = 0; i < StreamPeer.NormalQueueSoftLimit; i++)
        client.TrySend(PacketType.PawnPoseBatch, [1, 2, 3, 4], dropIfFull: true);

    // Advance past pingIntervalMs, trigger Client Ping send WITHOUT pumping Host main thread at all!
    Thread.Sleep(270);
    clientCoord.Pump(client, Environment.TickCount64, maxPackets: 1);

    // Wait 120ms WITHOUT pumping Host or Client so Pong arrives on socket while Client main thread is "stalled"
    Thread.Sleep(120);
    long pumpAfterStallMs = Environment.TickCount64;
    clientCoord.Pump(client, pumpAfterStallMs, maxPackets: 1);

    Assert(clientCoord.LastRttMs >= 0 && clientCoord.LastRttMs < 90,
        $"R630b Transport-direct Pong measures true wire RTT without Host Pump or Client inbox stall ({clientCoord.LastRttMs} ms)");
    Assert(clientCoord.LastMainThreadLagMs >= 60,
        $"R630c LastMainThreadLagMs captures Client main-thread stall separately from wire RTT ({clientCoord.LastMainThreadLagMs} ms)");

    long touchCheckMs = Environment.TickCount64 + 500;
    hostCoord.Pump(server, touchCheckMs);
    Assert(authedOnHost.LastSeenMs == touchCheckMs,
        "R630d Deferred keepalive touch updates AuthenticatedPeer.LastSeenMs when Host Pump runs");
}

// 15. R629 Interactive/control priority lane preempts queued bulk MapSubstateChunk/MapSubstateScribe frames while preserving chained LZ4 dictionary order
{
    using (var dummyStream = new MemoryStream())
    using (var peer = new StreamPeer(1, dummyStream, null, 0, (_, _) => ValueTask.CompletedTask, _ => { }, new NetStats(), startLoops: false))
    {
        peer.InteractiveBurstLimit = 3;
        for (int i = 0; i < 6; i++)
            Assert(peer.TryEnqueueAt(PacketType.MapSubstateChunk, [(byte)(10 + i)], 1000, dropIfFull: false), $"R629 bulk #{i}");
        for (int i = 0; i < 5; i++)
            Assert(peer.TryEnqueueAt(PacketType.GizmoInvoke, [(byte)(100 + i)], 1005, dropIfFull: false), $"R629 interactive #{i}");

        var mBefore = peer.GetQueueMetrics();
        Assert(mBefore.HighCount == 6 && mBefore.InteractiveCount == 5,
            $"R629 separate interactive & high queues tracked (high={mBefore.HighCount}, interactive={mBefore.InteractiveCount})");

        var dequeued = new List<(PacketType Type, byte Id)>();
        while (peer.TryDequeueNextFrame(1010, out var f))
            dequeued.Add((f.Type, f.Payload[0]));

        // First 3 frames must be interactive (100,101,102), 4th yields fairness to bulk (10), then remaining 2 interactive (103,104), then remaining bulk (11..15)
        Assert(dequeued.Count == 11 &&
               dequeued[0] == (PacketType.GizmoInvoke, 100) &&
               dequeued[1] == (PacketType.GizmoInvoke, 101) &&
               dequeued[2] == (PacketType.GizmoInvoke, 102) &&
               dequeued[3] == (PacketType.MapSubstateChunk, 10) &&
               dequeued[4] == (PacketType.GizmoInvoke, 103) &&
               dequeued[5] == (PacketType.GizmoInvoke, 104) &&
               dequeued[6] == (PacketType.MapSubstateChunk, 11),
            "R629 interactive priority lane preempts queued bulk chunks and yields 1 bulk turn after InteractiveBurstLimit");
    }

    // Live TCP loopback with mixed 2KB compressible XML payloads across interactive & bulk lanes to verify StatefulFrameCodec chained LZ4 dictionary stays 100% synchronized
    using var liveServer = new StreamHostServer(0);
    var liveHost = new HostHandshakeCoordinator(Guid.NewGuid(), 9629, hostMods);
    var liveClient = new ClientHandshakeCoordinator(hostMods, "InteractiveLz4Guest");
    AuthenticatedPeer? livePeer = null;
    liveHost.PeerAuthenticated += p => livePeer = p;

    int receivedInteractive = 0;
    int receivedSubstates = 0;
    bool payloadVerified = true;
    liveClient.PacketReceived += (_, pkt) =>
    {
        if (pkt.Type == PacketType.RemotePromptSync)
        {
            receivedInteractive++;
            if (pkt.Payload.Length != 512 || pkt.Payload[0] != 0x5A) payloadVerified = false;
        }
        else if (pkt.Type == PacketType.MapSubstateScribe)
        {
            receivedSubstates++;
            if (pkt.Payload.Length != 4096 || pkt.Payload[0] != (byte)'<') payloadVerified = false;
        }
    };

    using var liveConn = new StreamClientConnection("127.0.0.1", liveServer.Port);
    Assert(SpinUntil(() => livePeer != null && liveClient.IsAuthenticated, () =>
    {
        long now = Environment.TickCount64;
        liveHost.Pump(liveServer, now);
        liveClient.Pump(liveConn, now);
    }), "R629 live TCP loopback authenticated");

    byte[] subXml = System.Text.Encoding.UTF8.GetBytes("<RimCoopSave>" + new string('X', 4069) + "</RimCoopSave>");
    byte[] promptWire = new byte[512];
    Array.Fill(promptWire, (byte)0x5A);

    for (int i = 0; i < 20; i++)
    {
        Assert(liveServer.TrySendToPeer(livePeer!.PeerId, PacketType.MapSubstateScribe, subXml, dropIfFull: false), $"R629 live sub #{i}");
        if (i % 4 == 0)
            Assert(liveServer.TrySendToPeer(livePeer.PeerId, PacketType.RemotePromptSync, promptWire, dropIfFull: false), $"R629 live prompt #{i}");
    }

    Assert(SpinUntil(() => receivedInteractive == 5 && receivedSubstates == 20, () =>
    {
        long now = NetClock.NowMs;
        liveHost.Pump(liveServer, now);
        liveClient.Pump(liveConn, now);
    }, timeoutMs: 4000) && payloadVerified,
        $"R629 live chained-LZ4 dictionary remained byte-accurate across interleaved interactive preemption (prompts={receivedInteractive}, substates={receivedSubstates})");

    // R630: Hardware Stopwatch (NetClock) sub-millisecond Ping <-> Pong wire RTT without 15.625ms TickCount64 quantization
    double prevPrecise = liveClient.LastRttPreciseMs;
    Assert(liveClient.SendPingNow(liveConn, NetClock.NowMs), "R630 SendPingNow on authenticated live loopback");
    Assert(SpinUntil(() => liveClient.LastRttPreciseMs > 0.0 && liveClient.LastRttPreciseMs != prevPrecise, () =>
    {
        long now = NetClock.NowMs;
        liveHost.Pump(liveServer, now);
        liveClient.Pump(liveConn, now);
    }, timeoutMs: 2000) && liveClient.LastRttPreciseMs < 10.0,
        $"R630 hardware QPC LastRttPreciseMs stays single-digit/sub-ms on localhost ({liveClient.LastRttPreciseMs:F3} ms)");
    Assert(liveClient.LastRttMs >= 1,
        $"R632 sub-ms loopback Client LastRttMs clamps to >= 1 ms so 0 sentinel never sticks UI on measuring ({liveClient.LastRttMs} ms)");

    // R632: HostHandshakeCoordinator actively measures authenticated peer RTT immediately upon handshake (no permanent 0 ms on Host/Roster)
    Assert(SpinUntil(() => livePeer!.LastRttMs >= 1 && livePeer.LastRttPreciseMs > 0.0, () =>
    {
        long now = NetClock.NowMs;
        liveHost.Pump(liveServer, now);
        liveClient.Pump(liveConn, now);
    }, timeoutMs: 2000) && livePeer!.LastRttMs < 50,
        $"R632 HostHandshakeCoordinator measures authenticated peer RTT >= 1 ms ({livePeer!.LastRttMs} ms, precise={livePeer.LastRttPreciseMs:F3} ms)");
}

// 16. R633 Room password lock: SHA-256 wire hash (no plaintext), InvalidPassword rejection on missing/wrong password, success on match, and live unlock
{
    string pwHash = HandshakeCodec.ComputePasswordHashHex("SecretRim77!");
    Assert(pwHash.Length == 64 && HandshakeCodec.ComputePasswordHashHex("   ").Length == 0,
        "R633a ComputePasswordHashHex produces 64-char SHA-256 hex and empty for blank");

    var unlockedHello = new HelloPayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), "OpenUser", hostMods);
    var lockedHello = new HelloPayload(HandshakeCodec.CurrentProtocolVersion, Guid.NewGuid(), "LockUser", hostMods, Guid.NewGuid(), pwHash);
    byte[] rawUnlocked = HandshakeCodec.EncodeHello(unlockedHello);
    byte[] rawLocked = HandshakeCodec.EncodeHello(lockedHello);
    Assert(rawLocked.Length == rawUnlocked.Length + 33 &&
           !System.Text.Encoding.UTF8.GetString(rawLocked).Contains("SecretRim77!", StringComparison.Ordinal),
        "R633b Password-bearing Hello adds 33-byte digest extension and never transmits plaintext password");
    Assert(HandshakeCodec.TryDecodeHello(rawLocked, out var decLocked) && decLocked != null && decLocked.RoomPasswordHash == pwHash,
        "R633c Password-bearing Hello round-trips exact SHA-256 digest");

    using var pwServer = new StreamHostServer(0);
    var pwHost = new HostHandshakeCoordinator(Guid.NewGuid(), 9633, hostMods, roomPassword: "  SecretRim77! ");
    Assert(pwHost.HasRoomPassword, "R633d HostHandshakeCoordinator reports HasRoomPassword == true");

    // (a) Missing password -> Rejected with InvalidPassword
    var noPwClient = new ClientHandshakeCoordinator(hostMods, "NoPwGuest");
    RejectPayload? noPwReject = null;
    noPwClient.Rejected += r => noPwReject = r;
    using (var c1 = new StreamClientConnection("127.0.0.1", pwServer.Port))
    {
        Assert(SpinUntil(() => noPwReject != null, () =>
        {
            long now = NetClock.NowMs;
            pwHost.Pump(pwServer, now);
            noPwClient.Pump(c1, now);
        }, timeoutMs: 3000) && noPwReject!.Reason == RejectReason.InvalidPassword && pwHost.AuthenticatedCount == 0,
            "R633e Locked host rejects client with missing password (RejectReason.InvalidPassword)");
    }

    // (b) Wrong password -> Rejected with InvalidPassword
    var wrongPwClient = new ClientHandshakeCoordinator(hostMods, "WrongPwGuest", roomPassword: "WrongPassword");
    RejectPayload? wrongPwReject = null;
    wrongPwClient.Rejected += r => wrongPwReject = r;
    using (var c2 = new StreamClientConnection("127.0.0.1", pwServer.Port))
    {
        Assert(SpinUntil(() => wrongPwReject != null, () =>
        {
            long now = NetClock.NowMs;
            pwHost.Pump(pwServer, now);
            wrongPwClient.Pump(c2, now);
        }, timeoutMs: 3000) && wrongPwReject!.Reason == RejectReason.InvalidPassword && pwHost.AuthenticatedCount == 0,
            "R633f Locked host rejects client with wrong password (RejectReason.InvalidPassword)");
    }

    // (c) Matching password -> Authenticates cleanly
    var goodPwClient = new ClientHandshakeCoordinator(hostMods, "GoodPwGuest", roomPassword: "SecretRim77!");
    using (var c3 = new StreamClientConnection("127.0.0.1", pwServer.Port))
    {
        Assert(SpinUntil(() => goodPwClient.IsAuthenticated && pwHost.AuthenticatedCount == 1, () =>
        {
            long now = NetClock.NowMs;
            pwHost.Pump(pwServer, now);
            goodPwClient.Pump(c3, now);
        }, timeoutMs: 3000), "R633g Locked host accepts client with matching password");

        // (d) Live unlock via SetRoomPassword("") allows passwordless client to join
        pwHost.SetRoomPassword("");
        Assert(!pwHost.HasRoomPassword, "R633h Live SetRoomPassword('') clears room lock");
        var openClient = new ClientHandshakeCoordinator(hostMods, "AfterUnlockGuest");
        using var c4 = new StreamClientConnection("127.0.0.1", pwServer.Port);
        Assert(SpinUntil(() => openClient.IsAuthenticated && pwHost.AuthenticatedCount == 2, () =>
        {
            long now = NetClock.NowMs;
            pwHost.Pump(pwServer, now);
            openClient.Pump(c4, now);
        }, timeoutMs: 3000), "R633i Unlocked host accepts passwordless client immediately");
    }
}

Console.WriteLine($"ALL {passed} M1 NET CHECKS PASSED.");
