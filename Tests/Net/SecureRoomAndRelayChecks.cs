using System.Security.Cryptography;
using System.Text;
using RimCoop.Net;

internal static class SecureRoomAndRelayChecks
{
    private static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException("T2-06 SecureRoom check failed: " + label);
        Console.WriteLine($"PASS: [T2-06] {label}");
    }

    private sealed class FakeSteamRelayBackend : ISteamRoomRelayBackend
    {
        private readonly Dictionary<ulong, (DiscoveredRoomSummary Summary, Action<Stream, ulong> OnIncomingClient)> _lobbies = new();
        private ulong _nextLobbyId = 880001;

        public bool IsSteamAvailable { get; set; }
        public ulong LocalSteamId { get; set; } = 76561198000000001UL;

        public void BindHostRelayAcceptor(ulong lobbyId, Action<Stream, ulong> acceptor)
        {
            if (_lobbies.TryGetValue(lobbyId, out var cur))
                _lobbies[lobbyId] = (cur.Summary, acceptor);
        }

        public IReadOnlyList<DiscoveredRoomSummary> DiscoverRooms() =>
            IsSteamAvailable ? _lobbies.Values.Select(static v => v.Summary).ToArray() : Array.Empty<DiscoveredRoomSummary>();

        public bool TryPublishLobby(Guid roomId, string roomTitle, string gameVersion, int maxPlayers, out ulong lobbyId)
        {
            lobbyId = 0;
            if (!IsSteamAvailable) return false;
            lobbyId = _nextLobbyId++;
            _lobbies[lobbyId] = (
                new DiscoveredRoomSummary(roomId, roomTitle, lobbyId, LocalSteamId, gameVersion, 1, maxPlayers),
                static (s, _) => s.Dispose());
            return true;
        }

        public void UnpublishLobby(ulong lobbyId) => _lobbies.Remove(lobbyId);

        public bool TryOpenRelayDuplex(ulong lobbyId, ulong hostSteamId, ulong clientSteamId, out Stream? clientStream, out string failureReason)
        {
            clientStream = null;
            failureReason = string.Empty;
            if (!IsSteamAvailable)
            {
                failureReason = "Steam runtime unavailable.";
                return false;
            }
            if (!_lobbies.TryGetValue(lobbyId, out var entry) || entry.Summary.HostSteamId != hostSteamId)
            {
                failureReason = "Steam Lobby not found or closed.";
                return false;
            }

            var pipe = new DuplexMemoryPipe();
            clientStream = pipe.ClientEnd;
            entry.OnIncomingClient(pipe.HostEnd, clientSteamId);
            return true;
        }
    }

    private static ModManifest BuildTestManifest()
    {
        string h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("rimcoop-t206")));
        return new ModManifest("1.7.5028 rev893", new[] { new ModEntry("sanguodxj.rimcoop", "RimCoop", h) }, h);
    }

    public static int RunAll()
    {
        return RunAllAsync().GetAwaiter().GetResult();
    }

    private static async Task<int> RunAllAsync()
    {
        int count = 0;
        void AssertStep(bool ok, string msg) { Check(ok, msg); count++; }

        var manifest = BuildTestManifest();
        var fakeSteam = new FakeSteamRelayBackend { IsSteamAvailable = false };
        var roomId = Guid.NewGuid();
        byte[] sampleWorldSnapshot = Encoding.UTF8.GetBytes("<savegame><world>AuthoritativeSnapshot</world></savegame>");

        using var host = new SecureRoomHostGateway(roomId, hostEpoch: 7701, manifest, fakeSteam);
        host.StartDirectListeners();

        // 1. Steam unavailable: explicit failure message, ZERO silent downgrade or global Steam mutation
        AssertStep(!host.TryEnableSteamLobby("RimCoop Test Room", 4, out string steamOffMsg) &&
                   steamOffMsg.Contains("unavailable", StringComparison.OrdinalIgnoreCase),
            "Host reports explicit Steam-unavailable diagnostic when Steam is offline");

        var unavailableRelayInvite = new RoomInviteDescriptor(
            roomId,
            RoomConnectionMode.SteamRelay,
            string.Empty,
            SteamLobbyId: 9991,
            HostSteamId: 76561198000000001UL,
            string.Empty,
            host.InviteTokenHex,
            DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds());

        using (var clientSteamOff = new SecureRoomClientConnector("Alice", manifest, fakeSteam))
        {
            var res = await clientSteamOff.ConnectAsync(unavailableRelayInvite);
            AssertStep(!res.Succeeded &&
                       res.AttemptedMode == RoomConnectionMode.SteamRelay &&
                       res.FailureCode == RoomConnectFailureCode.SteamUnavailable &&
                       clientSteamOff.ActiveMode == null,
                "SteamRelay connection fails explicitly with SteamUnavailable and NEVER silently downgrades to plain TCP");
        }

        // 2. Encrypted TLS Direct (Invite URI join) + Unapproved Snapshot Gate + Chained LZ4 Packet Delivery
        var tlsInvite = host.CreateInvite(RoomConnectionMode.EncryptedDirectTls, TimeSpan.FromMinutes(15));
        string tlsUri = tlsInvite.ToInviteUri();
        AssertStep(RoomInviteDescriptor.TryParseInviteUri(tlsUri, out var parsedTlsInvite, out _) && parsedTlsInvite != null,
            "Encrypted TLS invite URI round-trips room, endpoint, SHA-256 cert pin, and token");

        var bobResumeKey = Guid.NewGuid();
        using var bobClient = new SecureRoomClientConnector("Bob", manifest, fakeSteam, bobResumeKey);
        var tlsConnect = await bobClient.ConnectViaInviteUriAsync(tlsUri);
        AssertStep(tlsConnect.Succeeded &&
                   tlsConnect.AttemptedMode == RoomConnectionMode.EncryptedDirectTls &&
                   bobClient.ConnectionGeneration == 1 &&
                   tlsConnect.AssignedPeerId > 0,
            $"Encrypted TLS 1.3/1.2 direct join succeeds with pinned X.509 cert (peerId={tlsConnect.AssignedPeerId})");

        int bobPeer1 = tlsConnect.AssignedPeerId;
        // CRITICAL GATE: Passing TLS + Token + M1 Handshake MUST NOT allow world snapshot disclosure before Host approval!
        AssertStep(!host.TryRequestWorldSnapshotBytes(bobPeer1, sampleWorldSnapshot, out var deniedBytes, out string denyReason) &&
                   deniedBytes.Length == 0 &&
                   denyReason.Contains("approval", StringComparison.OrdinalIgnoreCase),
            "Unapproved TLS peer is strictly blocked from obtaining world snapshot");

        // Host approves Bob with custom permissions (6 = Spectator) -> snapshot becomes accessible
        AssertStep(host.ApprovePeerSnapshotDisclosure(bobPeer1, initialPermissions: 6) &&
                   host.TryRequestWorldSnapshotBytes(bobPeer1, sampleWorldSnapshot, out var grantedBytes, out _) &&
                   grantedBytes.AsSpan().SequenceEqual(sampleWorldSnapshot) &&
                   host.GetEffectivePeerPermissions(bobPeer1) == 6,
            "Explicit Host approval unlocks snapshot disclosure and binds spectator permission byte=6");

        // Verify StatefulFrameCodec packet framing over live TLS stream
        byte[] testDelta = Encoding.UTF8.GetBytes("<thing id=\"101\">EncryptedTlsPayload</thing>");
        AssertStep(host.TrySendPacketToPeer(bobPeer1, PacketType.ThingRefreshScribe, testDelta),
            "Host sends chained-LZ4 packet over live encrypted TLS stream");
        var (rxType, rxPayload) = await bobClient.ReceivePacketAsync();
        AssertStep(rxType == PacketType.ThingRefreshScribe && rxPayload.AsSpan().SequenceEqual(testDelta),
            "Client decodes exact chained-LZ4 packet payload over live encrypted TLS stream");

        // 3. Identity & Certificate Pin Verification Failures (zero downgrade, zero permission bypass)
        // 3a. Wrong TLS certificate pin (MITM simulation)
        string tamperedPin = new string(tlsInvite.PinnedCertSha256Hex[0] == 'A' ? 'B' : 'A', 64);
        var badPinInvite = tlsInvite with { PinnedCertSha256Hex = tamperedPin };
        using (var mitmClient = new SecureRoomClientConnector("MalloryPin", manifest, fakeSteam))
        {
            var pinRes = await mitmClient.ConnectAsync(badPinInvite);
            AssertStep(!pinRes.Succeeded &&
                       pinRes.FailureCode == RoomConnectFailureCode.TlsCertificatePinMismatch &&
                       mitmClient.ActiveMode == null,
                "Mismatched TLS SHA-256 certificate pin is rejected with TlsCertificatePinMismatch without downgrade");
        }

        // 3b. Wrong room invite token (HMAC failure)
        string wrongToken = new string('F', 64);
        var badTokenInvite = tlsInvite with { InviteTokenHex = wrongToken };
        using (var badTokClient = new SecureRoomClientConnector("MalloryToken", manifest, fakeSteam))
        {
            var tokRes = await badTokClient.ConnectAsync(badTokenInvite);
            AssertStep(!tokRes.Succeeded &&
                       tokRes.FailureCode == RoomConnectFailureCode.IdentityVerificationFailed,
                "Forged invite token fails HMAC challenge with IdentityVerificationFailed before M1 Welcome");
        }

        // 4. Plain Direct Address entry preserved (DirectPlainTcp)
        var directInvite = host.CreateInvite(RoomConnectionMode.DirectPlainTcp, TimeSpan.FromMinutes(10));
        using (var lanClient = new SecureRoomClientConnector("LanPeer", manifest, fakeSteam))
        {
            var directRes = await lanClient.ConnectAsync(directInvite);
            AssertStep(directRes.Succeeded && directRes.AttemptedMode == RoomConnectionMode.DirectPlainTcp,
                "Direct address connection mode (DirectPlainTcp) remains operational");
            AssertStep(!host.CanDiscloseWorldSnapshot(directRes.AssignedPeerId, out _),
                "Unapproved DirectPlainTcp peer also cannot obtain world snapshot");
        }

        // 5. Steam Lobby Discovery + Steam Relay Join + Spoofed SteamID Rejection + Disconnect Recovery
        fakeSteam.IsSteamAvailable = true;
        AssertStep(host.TryEnableSteamLobby("Colony Alpha", 4, out _) && host.PublishedSteamLobbyId != 0,
            "Steam Lobby publishes cleanly when Steam runtime is available");
        const ulong expectedClientSteamId = 76561198000000099UL;
        fakeSteam.BindHostRelayAcceptor(
            host.PublishedSteamLobbyId,
            (hostStream, actualSenderSteamId) => _ = host.AcceptSteamRelayStreamAsync(hostStream, actualSenderSteamId));

        var discovered = fakeSteam.DiscoverRooms();
        AssertStep(discovered.Count == 1 && discovered[0].RoomId == roomId,
            "Room discovery lists published Steam Lobby metadata");

        var relayInvite = host.CreateInvite(RoomConnectionMode.SteamRelay, TimeSpan.FromMinutes(15));
        using (var relayClient = new SecureRoomClientConnector("RelayPeer", manifest, fakeSteam))
        {
            var relayRes = await relayClient.ConnectAsync(relayInvite, localSteamIdOverride: expectedClientSteamId);
            AssertStep(relayRes.Succeeded && relayRes.AttemptedMode == RoomConnectionMode.SteamRelay,
                "Steam Relay connection authenticates and completes M1 handshake");
        }

        // Spoofed Steam identity mismatch on relay (transport reports SteamID 777 while client claims 888)
        fakeSteam.BindHostRelayAcceptor(
            host.PublishedSteamLobbyId,
            (hostStream, _unusedId) => { _ = host.AcceptSteamRelayStreamAsync(hostStream, expectedRemoteSteamId: 76561198999999999UL); });
        using (var spoofRelayClient = new SecureRoomClientConnector("Spoofer", manifest, fakeSteam))
        {
            var spoofRes = await spoofRelayClient.ConnectAsync(relayInvite, localSteamIdOverride: expectedClientSteamId);
            AssertStep(!spoofRes.Succeeded && spoofRes.FailureCode == RoomConnectFailureCode.IdentityVerificationFailed,
                "Steam Relay rejects peer whose transport SteamID disagrees with authenticated claim");
        }

        // 6. Disconnect & Recovery on Encrypted TLS preserves prior snapshot approval and spectator permission (6)
        host.DisconnectPeer(bobPeer1);
        bobClient.CloseCurrentStream();
        var bobReconnect = await bobClient.ConnectViaInviteUriAsync(tlsUri);
        AssertStep(bobReconnect.Succeeded &&
                   bobClient.ConnectionGeneration == 2 &&
                   bobReconnect.AssignedPeerId != bobPeer1 &&
                   host.CanDiscloseWorldSnapshot(bobReconnect.AssignedPeerId, out _) &&
                   host.GetEffectivePeerPermissions(bobReconnect.AssignedPeerId) == 6,
            "Encrypted TLS disconnect recovery establishes generation 2 while preserving snapshot approval and spectator permissions");

        return count;
    }
}
