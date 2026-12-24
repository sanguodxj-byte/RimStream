using System.Net;
using System.Text;
using RimCoop.Net;

internal static class SteamStreamTransportChecks
{
    internal static int RunAll()
    {
        int passed = 0;
        void Assert(bool cond, string name)
        {
            if (!cond) throw new Exception("FAIL: " + name);
            passed++;
            Console.WriteLine("PASS: " + name);
        }

        // 1. Steam-only StreamHostServer (no TCP listener) + StreamClientConnection custom connector round-trip
        {
            using var host = new StreamHostServer(startTcpListener: false);
            Assert(!host.IsListeningTcp && host.Port == 0,
                "SteamHost_NoTcpListenerBound");

            const ulong expectedSteamId = 76561198000000123UL;
            int acceptedId = 0;
            int disconnectedId = 0;
            host.PeerDisconnected += id => disconnectedId = id;

            using var pipe = new DuplexMemoryPipe();
            using var client = new StreamClientConnection("Test Steam Room", ct =>
            {
                acceptedId = host.AcceptExternalStream(pipe.HostEnd, () => true, expectedSteamId);
                return Task.FromResult<(Stream, Func<bool>?, string)>((pipe.ClientEnd, () => true, "Test Steam Room"));
            });

            Assert(WaitUntil(() => client.IsConnected && acceptedId > 0, 3000),
                "SteamCustomConnector_ConnectsAndAccepts");
            Assert(host.TryGetPeerVerifiedSteamId(acceptedId, out ulong actualSteamId) && actualSteamId == expectedSteamId,
                "SteamHost_PreservesVerifiedSteamId");
            Assert(client.IsCustomTransport && client.TargetLabel == "Test Steam Room",
                "SteamClient_ExposesCustomTransportMetadata");

            // Client -> Host ping payload
            byte[] c2h = Encoding.UTF8.GetBytes("steam-c2h-ping");
            Assert(client.TrySend(PacketType.Ping, c2h, dropIfFull: false),
                "SteamClient_TrySend");
            IncomingPacket? hostPkt = null;
            Assert(WaitUntil(() => host.TryDequeue(out hostPkt) && hostPkt != null, 3000),
                "SteamHost_ReceivesPacket");
            Assert(hostPkt!.Type == PacketType.Ping && hostPkt.PeerId == acceptedId &&
                   hostPkt.Payload.AsSpan().SequenceEqual(c2h),
                "SteamHost_PayloadExactMatch");

            // Host -> Client large compressible payload (verifies chained LZ4 framing over generic Stream)
            byte[] h2c = new byte[64 * 1024];
            for (int i = 0; i < h2c.Length; i++) h2c[i] = (byte)(i % 31);
            Assert(host.TrySendToPeer(acceptedId, PacketType.WorldSnapshotChunk, h2c, dropIfFull: false),
                "SteamHost_SendLargeChunk");
            IncomingPacket? clientPkt = null;
            Assert(WaitUntil(() => client.TryDequeue(out clientPkt) && clientPkt != null, 3000),
                "SteamClient_ReceivesLargeChunk");
            Assert(clientPkt!.Type == PacketType.WorldSnapshotChunk &&
                   clientPkt.Payload.AsSpan().SequenceEqual(h2c),
                "SteamClient_LargeChunkPayloadExactMatch");

            // Clean disconnect notifies host lifecycle
            client.StopReconnecting("Stopped");
            Assert(WaitUntil(() => disconnectedId == acceptedId, 3000),
                "SteamDisconnect_NotifiesHost");
            Assert(!host.TryGetPeerVerifiedSteamId(acceptedId, out _),
                "SteamDisconnect_ClearsVerifiedSteamId");
        }

        // 2. Hybrid host (Steam + optional TCP direct fallback) accepts both transports simultaneously
        {
            using var hybrid = new StreamHostServer(startTcpListener: true, port: 0, bindAddress: IPAddress.Loopback);
            Assert(hybrid.IsListeningTcp && hybrid.Port > 0,
                "HybridHost_TcpFallbackListenerActive");

            using var pipe = new DuplexMemoryPipe();
            int steamPeerId = hybrid.AcceptExternalStream(pipe.HostEnd, () => true, 76561198000000456UL);
            using var tcpClient = new StreamClientConnection("127.0.0.1", hybrid.Port);
            Assert(steamPeerId > 0 && WaitUntil(() => tcpClient.IsConnected && hybrid.PeerCount == 2, 3000),
                "HybridHost_ServesSteamAndDirectTcpTogether");
            Assert(hybrid.TryGetPeerVerifiedSteamId(steamPeerId, out ulong sid) && sid == 76561198000000456UL,
                "HybridHost_SteamPeerRetainsVerifiedSteamId");
        }

        return passed;
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return true;
            Thread.Sleep(10);
        }
        return predicate();
    }
}
